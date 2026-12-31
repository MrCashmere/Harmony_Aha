namespace HwCommShare.Independent;

public sealed record RfcommReadStatistics(long Invocations, int OutstandingRequests, int MaximumOutstandingRequests);

public sealed record RfcommWriteStatistics(long CompletedFrames, long CompletedFrameBytes,
    long NativeSendCalls, long NativeSendBytes);

/// <summary>Frame IO contract; routed readers must not cancel or dispose their physical owner.</summary>
public interface ISessionProbeTransport
{
    Task WriteFrameAsync(ConnectionFrame frame, TimeSpan timeout, CancellationToken cancellationToken = default);
    Task<ConnectionFrame> ReadFrameAsync(TimeSpan timeout, CancellationToken cancellationToken = default);
    RfcommWriteStatistics GetWriteStatistics();
}

public interface IRfcommTransport : ISessionProbeTransport, IDisposable
{
    ulong? LocalBluetoothAddress
    {
        get;
    }
}

internal static class SessionProbe
{
    public const string AutoSession = "com.huawei.boosterd.autohandshake";
    public const string SignalSession = "com.huawei.boosterd.signal";
    public const string UserSession = "com.huawei.boosterd.user";
}
