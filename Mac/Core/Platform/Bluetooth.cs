using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.InteropServices;
using HwCommShare.Independent;

namespace CommShare.Mac;

internal sealed class Bluetooth : IRadio
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void Report(long owner, int kind, int status, IntPtr bytes, int length, IntPtr label);
    [DllImport(Darwin.Lib)]
    private static extern void cs_bt_start(long owner,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? address, byte[]? service, Report report);
    [DllImport(Darwin.Lib)] private static extern void cs_bt_paired(long owner, Report report);
    [DllImport(Darwin.Lib)] private static extern void cs_bt_stop(long owner);
    [DllImport(Darwin.Lib)] private static extern void cs_bt_write(long owner, byte[] data, int length);
    private static readonly ConcurrentDictionary<long, Operation> Active = new();
    private static readonly Report Callback = Route;
    private static long nextId;
    private static void Route(long id, int kind, int status, IntPtr bytes, int length, IntPtr label)
    {
        if (!Active.TryGetValue(id, out var operation))
            return;
        try
        {
            operation.Handle(kind, status, bytes, length, label);
        }
        catch { operation.Fail(Fault.RadioLost); }
    }

    private sealed class Operation(Action<Phone>? found, IFeedback? feedback = null) : IDisposable
    {
        private readonly long id = Interlocked.Increment(ref nextId);
        private readonly ConcurrentDictionary<string, Phone> devices = new();
        private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private RadioStream? stream;
        private TaskCompletionSource? write;
        private int ended, step;
        internal async Task Start(string? address, CancellationToken token, DiscoveryMode mode = DiscoveryMode.Nearby)
        {
            token.ThrowIfCancellationRequested();
            if (!Active.TryAdd(id, this))
                throw new ShareException(Fault.RadioBusy);
            if (address is null && mode == DiscoveryMode.SystemPaired)
                cs_bt_paired(id, Callback);
            else
                cs_bt_start(id, address, address is null ? null : SoftBusFrames.ServiceId.ToByteArray(bigEndian: true), Callback);
            try
            {
                // Native deadlines cover the link, service lookup and channel
                // separately. This guard also handles a stalled system queue.
                await ready.Task.WaitAsync(TimeSpan.FromSeconds(address is null ? 19 : 43), token);
            }
            catch (TimeoutException) when (address is null && !devices.IsEmpty) { }
            catch (TimeoutException)
            {
                throw new ShareException(address is null ? Fault.Discovery : Volatile.Read(ref step) switch
                {
                    1 => Fault.RadioBusy,
                    2 => Fault.RadioLinkTimeout,
                    3 or 4 => Fault.ServiceTimeout,
                    5 => Fault.ChannelTimeout,
                    _ => Fault.RadioOpen
                });
            }
            token.ThrowIfCancellationRequested();
        }
        internal RadioStream Stream => stream ?? throw new ShareException(Fault.RadioOpen);
        internal IReadOnlyList<Phone> Results => devices.Values.OrderByDescending(x => x.SystemPaired).ThenBy(x => x.Name).ToArray();
        private async Task Send(byte[] part, CancellationToken token)
        {
            var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (Interlocked.CompareExchange(ref write, pending, null) != null)
                throw new ShareException(Fault.RadioBusy);
            try
            {
                if (Volatile.Read(ref ended) != 0)
                    throw new ShareException(Fault.RadioLost);
                cs_bt_write(id, part, part.Length);
                await pending.Task.WaitAsync(token);
            }
            finally { Interlocked.CompareExchange(ref write, null, pending); }
        }
        internal void Handle(int kind, int status, IntPtr bytes, int length, IntPtr label)
        {
            if (Volatile.Read(ref ended) != 0)
                return;
            switch (kind)
            {
                case 1:
                    string? address = Phone.Normalize(Marshal.PtrToStringUTF8(bytes));
                    if (address == null || devices.Count >= 256 && !devices.ContainsKey(address))
                        return;
                    string name = Phone.SafeName(Marshal.PtrToStringUTF8(label));
                    Phone d = devices.AddOrUpdate(address, new Phone(address, name, status != 0), (_, old) => new Phone(
                        address, label == IntPtr.Zero ? old.Name : name, old.SystemPaired || status != 0));
                    found?.Invoke(d);
                    break;
                case 2:
                    if (status != 0 && devices.IsEmpty)
                        Fail(Fault.Discovery);
                    else
                        ready.TrySetResult();
                    break;
                case 3:
                    var local = Phone.Normalize(Marshal.PtrToStringUTF8(label));
                    ulong? radio = local == null ? null : ulong.Parse(local.Replace(":", ""), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                    stream = new RadioStream(radio, status, Send, Dispose);
                    feedback?.Report(new(Phase.RadioReady));
                    if (!ready.TrySetResult())
                        stream.Dispose();
                    break;
                case 4:
                    if (stream is null || bytes == IntPtr.Zero || length <= 0 || length > 1048600)
                    {
                        Fail(Fault.RadioLost);
                        break;
                    }
                    byte[] block = new byte[length];
                    Marshal.Copy(bytes, block, 0, length);
                    if (!stream.Post(block))
                        Fail(Fault.RadioLost);
                    break;
                case 5:
                    Interlocked.Exchange(ref write, null)?.TrySetResult();
                    break;
                case 6:
                    if (status == 2 && !devices.IsEmpty)
                        ready.TrySetResult();
                    else
                        Fail(status switch
                        {
                            1 => Fault.RadioOff,
                            2 => Fault.Discovery,
                            3 or 4 => Fault.Service,
                            5 => Fault.RadioOpen,
                            9 => Fault.RadioBusy,
                            10 => Fault.RadioLink,
                            11 => Fault.RadioLinkTimeout,
                            12 => Fault.ServiceTimeout,
                            13 => Fault.ChannelTimeout,
                            _ => Fault.RadioLost
                        }, length);
                    break;
                case 7:
                    // Stage and Ended carry only numeric IOReturn values in
                    // the length slot. Never turn device-supplied text into a log.
                    Volatile.Write(ref step, status);
                    Phase phase = status switch
                    {
                        1 => Phase.WaitingForInquiry,
                        2 => Phase.LinkingRadio,
                        3 => Phase.QueryingService,
                        4 => Phase.TargetingService,
                        5 => Phase.OpeningRfcomm,
                        _ => Phase.OpeningRadio
                    };
                    feedback?.Report(new(phase, NativeStatus: length == 0 ? null : length));
                    break;
            }
        }
        internal void Fail(Fault error, int nativeStatus = 0)
        {
            ready.TrySetException(new ShareException(error, nativeStatus: nativeStatus == 0 ? null : nativeStatus));
            Interlocked.Exchange(ref write, null)?.TrySetException(new ShareException(error));
            stream?.End();
            Dispose();
        }
        public void Dispose()
        {
            if (Interlocked.Exchange(ref ended, 1) != 0)
                return;
            ready.TrySetCanceled();
            Interlocked.Exchange(ref write, null)?.TrySetCanceled();
            if (Active.TryRemove(id, out _))
                cs_bt_stop(id);
        }
    }
    public async Task<IReadOnlyList<Phone>> DiscoverAsync(DiscoveryMode mode, Action<Phone> found, CancellationToken token)
    {
        await Darwin.AuthorizeAsync(true, token);
        using var op = new Operation(found);
        await op.Start(null, token, mode);
        return op.Results;
    }
    public async Task<IRfcommTransport> ConnectAsync(Phone phone, CancellationToken token, IFeedback? feedback = null)
    {
        await Darwin.AuthorizeAsync(true, token);
        if (Phone.Normalize(phone.Address) != phone.Address)
            throw new ShareException(Fault.BadProfile);
        var op = new Operation(null, feedback);
        try
        {
            await op.Start(phone.Address, token);
            return op.Stream;
        }
        catch { op.Dispose(); throw; }
    }
}
