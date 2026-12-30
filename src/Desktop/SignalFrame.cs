using System.Text.Json;

namespace CommShare.Desktop;

// Animation is for the app's own indicators only. The system slot follows the actual route.
internal readonly record struct SignalFrame(int? Bars, string? Radio, string? Network, bool Connecting, Traffic Activity = Traffic.None)
{
    internal bool ShowOnTaskbar => !Connecting && Network == "phone";
    internal bool Connected => !Connecting && Network is not null;
    internal byte TileState => (byte)(((Connecting ? 1 : Network switch
    {
        "wifi" => 2, "phone" => 3, null => 0, _ => 4
    }) << 4) | (Bars ?? 0));

    internal static SignalFrame ForSession(bool ready, bool stopping, string? network,
        SignalReading reading, int step, bool animate)
    {
        if (stopping) return default;
        if (ready) return new(reading.Bars, reading.Radio, network ?? "unknown", false);
        return new(animate ? Math.Min(step % 7, 5) : null, null, null, true);
    }
}

[Flags]
internal enum Traffic : byte { None = 0, Upload = 0x80, Download = 0x08 }

// Use payload deltas so that a TCP ACK on a download doesn't light the upload
// arrow. A desktop update can briefly coexist with an older packet-only engine.
internal sealed class MobileTraffic
{
    private DateTimeOffset sample;
    private long outbound, inbound;
    private bool payload;
    private Traffic last;

    internal void Reset()
    {
        sample = default;
        last = Traffic.None;
    }

    internal Traffic Observe(JsonElement? status, DateTimeOffset now)
    {
        if (status is not { ValueKind: JsonValueKind.Object } root ||
            !root.TryGetProperty("timeUtc", out var timestamp) || timestamp.ValueKind != JsonValueKind.String ||
            !timestamp.TryGetDateTimeOffset(out var time) || time > now || now - time > TimeSpan.FromSeconds(2.5) ||
            !root.TryGetProperty("nat", out var nat) || nat.ValueKind != JsonValueKind.Object)
        {
            Reset();
            return Traffic.None;
        }
        bool bytes = nat.TryGetProperty("OutboundPayloadBytes", out _) || nat.TryGetProperty("InboundPayloadBytes", out _);
        if (!Counter(nat, bytes ? "OutboundPayloadBytes" : "Outbound", out long sent) ||
            !Counter(nat, bytes ? "InboundPayloadBytes" : "Inbound", out long received))
        {
            Reset();
            return Traffic.None;
        }
        if (time == sample) return last;
        bool comparable = sample != default && bytes == payload && time > sample && time - sample <= TimeSpan.FromSeconds(3)
            && sent >= outbound && received >= inbound;
        last = Traffic.None;
        if (comparable && sent > outbound) last |= Traffic.Upload;
        if (comparable && received > inbound) last |= Traffic.Download;
        (sample, outbound, inbound, payload) = (time, sent, received, bytes);
        return last;
    }

    private static bool Counter(JsonElement nat, string key, out long count)
    {
        count = 0;
        return nat.TryGetProperty(key, out var field) && field.ValueKind == JsonValueKind.Number &&
            field.TryGetInt64(out count) && count >= 0;
    }

    internal static byte Encode(byte state, Traffic flags) =>
        state >> 4 == 3 ? (byte)(state | (byte)flags) : state;
}
