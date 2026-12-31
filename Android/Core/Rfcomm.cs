global using WindowsRfcommTransport = HwCommShare.Independent.StreamRfcomm;
global using WindowsDeviceInfo = HwCommShare.Independent.ReceiverName;

using System.Security.Cryptography;

namespace HwCommShare.Independent;

public sealed record RfcommWriteStatistics(long CompletedFrames, long CompletedFrameBytes,
    long NativeSendCalls, long NativeSendBytes);

public interface ISessionProbeTransport
{
    Task WriteFrameAsync(ConnectionFrame frame, TimeSpan timeout, CancellationToken cancellationToken = default);
    Task<ConnectionFrame> ReadFrameAsync(TimeSpan timeout, CancellationToken cancellationToken = default);
    RfcommWriteStatistics GetWriteStatistics();
}

/// <summary>One Android BluetoothSocket. Close is the only reliable way to cancel a blocking Android stream read.</summary>
public sealed class StreamRfcomm(Stream input, Stream output, Action close, ulong? radio = null)
    : ISessionProbeTransport, IDisposable
{
    private readonly SemaphoreSlim writes = new(1, 1);
    private int reading, closed;
    private long frames, bytes;
    public ulong? LocalBluetoothAddress { get; } = radio;
    public RfcommWriteStatistics GetWriteStatistics() =>
        new(Interlocked.Read(ref frames), Interlocked.Read(ref bytes), Interlocked.Read(ref frames), Interlocked.Read(ref bytes));

    public Task<ConnectionFrame> ReadFrameAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
        => ReadAsync(false, timeout, cancellationToken);

    internal Task<ConnectionFrame> ReadSessionFrameAsync(TimeSpan timeout, CancellationToken ct)
        => ReadAsync(true, timeout, ct);

    private async Task<ConnectionFrame> ReadAsync(bool allowIdle, TimeSpan timeout, CancellationToken ct)
    {
        if (Interlocked.CompareExchange(ref reading, 1, 0) != 0)
            throw new InvalidOperationException("RFCOMM already has a reader");
        try
        {
            return await RunAsync(deadline =>
            {
                byte[] header = new byte[SoftBusFrames.HeaderLength];
                // During an established link the peer can be idle indefinitely.
                // Once a frame starts it must finish within the operation timeout.
                input.ReadExactly(header, 0, 1);
                if (allowIdle) deadline.CancelAfter(timeout);
                input.ReadExactly(header, 1, header.Length - 1);
                int length = SoftBusFrames.ReadConnectionLength(header);
                var packet = new byte[header.Length + length];
                try
                {
                    header.CopyTo(packet, 0);
                    input.ReadExactly(packet, header.Length, length);
                    return SoftBusFrames.DecodeConnection(packet);
                }
                finally { CryptographicOperations.ZeroMemory(packet); }
            }, allowIdle ? Timeout.InfiniteTimeSpan : timeout, ct).ConfigureAwait(false);
        }
        finally { Volatile.Write(ref reading, 0); }
    }

    public async Task WriteFrameAsync(ConnectionFrame frame, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        if (!await writes.WaitAsync(timeout, cancellationToken).ConfigureAwait(false)) throw new TimeoutException();
        try
        {
            await RunAsync(_ =>
            {
                byte[] packet = SoftBusFrames.Encode(frame);
                try
                {
                    output.Write(packet, 0, packet.Length);
                    output.Flush();
                    Interlocked.Add(ref bytes, packet.Length);
                    return Interlocked.Increment(ref frames);
                }
                finally { CryptographicOperations.ZeroMemory(packet); }
            }, timeout, cancellationToken).ConfigureAwait(false);
        }
        finally { writes.Release(); }
    }

    private async Task<T> RunAsync<T>(Func<CancellationTokenSource, T> io, TimeSpan timeout, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref closed) != 0, this);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout);
        using var stop = deadline.Token.Register(Dispose);
        try
        {
            var result = await Task.Run(() => io(deadline), deadline.Token).ConfigureAwait(false);
            deadline.Token.ThrowIfCancellationRequested();
            return result;
        }
        catch
        {
            Dispose(); // Never resume a partial frame.
            ct.ThrowIfCancellationRequested();
            if (deadline.IsCancellationRequested) throw new TimeoutException("RFCOMM");
            throw;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref closed, 1) != 0) return;
        try { close(); } catch (Exception) { /* the Bluetooth service may already be down */ }
    }
}
