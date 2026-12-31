using System.Security.Cryptography;
using System.Threading.Channels;
using HwCommShare.Independent;

namespace CommShare.Mac;

// Exactly one physical reader and one serialized writer. No native buffer is
// retained across delegate calls. Back pressure is bounded by bytes and chunks.
internal sealed class RadioStream : IRfcommTransport
{
    private readonly Channel<byte[]> incoming = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(4096)
    {
        SingleWriter = false,
        SingleReader = false,
        AllowSynchronousContinuations = false,
        FullMode = BoundedChannelFullMode.Wait
    });
    private readonly Func<byte[], CancellationToken, Task> send;
    private readonly Action close;
    private readonly int mtu;
    private readonly SemaphoreSlim writing = new(1, 1);
    private readonly CancellationTokenSource stopped = new();
    private int reader, disposed, pending, offset, readAbandoned;
    private long completed, completedBytes, sends, sentBytes;
    private byte[] chunk = [];
    public ulong? LocalBluetoothAddress
    {
        get;
    }
    internal RadioStream(ulong? address, int mtu, Func<byte[], CancellationToken, Task> send, Action close)
    {
        if (mtu is <= 0 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(mtu));
        this.mtu = mtu;
        this.send = send;
        this.close = close;
        LocalBluetoothAddress = address;
    }
    internal bool Post(byte[] payload)
    {
        if (Volatile.Read(ref readAbandoned) != 0)
        {
            CryptographicOperations.ZeroMemory(payload);
            return Volatile.Read(ref disposed) == 0;
        }
        if (payload.Length == 0)
            return true;
        if (Interlocked.Add(ref pending, payload.Length) <= 2 * 1024 * 1024 && incoming.Writer.TryWrite(payload))
            return true;
        Interlocked.Add(ref pending, -payload.Length);
        CryptographicOperations.ZeroMemory(payload);
        End();
        return Volatile.Read(ref readAbandoned) != 0 && Volatile.Read(ref disposed) == 0;
    }
    internal void End() => incoming.Writer.TryComplete();
    private static CancellationTokenSource Limit(TimeSpan timeout, CancellationToken caller, CancellationToken end)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(caller, end);
        cts.CancelAfter(timeout);
        return cts;
    }
    private async ValueTask ReceiveAsync(Memory<byte> target, CancellationToken token)
    {
        while (!target.IsEmpty)
        {
            token.ThrowIfCancellationRequested();
            if (offset == chunk.Length)
            {
                try
                {
                    chunk = await incoming.Reader.ReadAsync(token);
                }
                catch (ChannelClosedException e) { throw new EndOfStreamException("Bluetooth closed.", e); }
                offset = 0;
            }
            int count = Math.Min(target.Length, chunk.Length - offset);
            chunk.AsMemory(offset, count).CopyTo(target);
            CryptographicOperations.ZeroMemory(chunk.AsSpan(offset, count));
            Interlocked.Add(ref pending, -count);
            target = target[count..];
            offset += count;
        }
    }
    public async Task<ConnectionFrame> ReadFrameAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        if (Interlocked.Exchange(ref reader, 1) != 0)
            throw new InvalidOperationException("An RFCOMM reader is already active.");
        byte[] header = new byte[SoftBusFrames.HeaderLength];
        byte[]? bytes = null;
        try
        {
            if (Volatile.Read(ref readAbandoned) != 0)
                throw new EndOfStreamException("Bluetooth reader stopped.");
            using var limit = Limit(timeout, cancellationToken, stopped.Token);
            await ReceiveAsync(header, limit.Token);
            int length = SoftBusFrames.ReadConnectionLength(header);
            bytes = new byte[checked(length + header.Length)];
            header.CopyTo(bytes, 0);
            await ReceiveAsync(bytes.AsMemory(header.Length), limit.Token);
            return SoftBusFrames.DecodeConnection(bytes);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && !stopped.IsCancellationRequested)
        {
            Dispose();
            throw new TimeoutException("Bluetooth read timed out.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // We may be in the middle of a frame. Discard late data but keep
            // RFCOMM open long enough to send the final group disconnect.
            Volatile.Write(ref readAbandoned, 1);
            End();
            CryptographicOperations.ZeroMemory(chunk);
            while (incoming.Reader.TryRead(out var block))
                CryptographicOperations.ZeroMemory(block);
            throw;
        }
        catch { End(); throw; }
        finally
        {
            CryptographicOperations.ZeroMemory(header);
            if (bytes != null)
                CryptographicOperations.ZeroMemory(bytes);
            Volatile.Write(ref reader, 0);
            if (Volatile.Read(ref disposed) != 0)
                CryptographicOperations.ZeroMemory(chunk);
        }
    }
    public async Task WriteFrameAsync(ConnectionFrame frame, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        using var limit = Limit(timeout, cancellationToken, stopped.Token);
        bool held = false;
        byte[] bytes = SoftBusFrames.Encode(frame);
        try
        {
            await writing.WaitAsync(limit.Token);
            held = true;
            for (int i = 0; i < bytes.Length; i += mtu)
            {
                byte[] part = bytes.AsSpan(i, Math.Min(mtu, bytes.Length - i)).ToArray();
                try
                {
                    limit.Token.ThrowIfCancellationRequested();
                    await send(part, limit.Token);
                    Interlocked.Increment(ref sends);
                    Interlocked.Add(ref sentBytes, part.Length);
                }
                finally { CryptographicOperations.ZeroMemory(part); }
            }
            Interlocked.Increment(ref completed);
            Interlocked.Add(ref completedBytes, bytes.Length);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && !stopped.IsCancellationRequested)
        {
            if (held)
                Dispose();
            throw new TimeoutException("Bluetooth write timed out.");
        }
        catch { if (held) Dispose(); throw; }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
            if (held)
                writing.Release();
        }
    }
    public RfcommWriteStatistics GetWriteStatistics() => new(Interlocked.Read(ref completed), Interlocked.Read(ref completedBytes), Interlocked.Read(ref sends), Interlocked.Read(ref sentBytes));
    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;
        stopped.Cancel();
        End();
        close();
        while (incoming.Reader.TryRead(out var block))
            CryptographicOperations.ZeroMemory(block);
        if (Volatile.Read(ref reader) == 0)
            CryptographicOperations.ZeroMemory(chunk);
    }
}
