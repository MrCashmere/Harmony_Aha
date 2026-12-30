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

// Count only packets forwarded through the phone. Repainting the same sample must
// neither clear activity early nor keep an old indication alive indefinitely.
internal sealed class MobileTraffic
{
    private DateTimeOffset sample;
    private long outbound, inbound;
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
            !root.TryGetProperty("nat", out var nat) || nat.ValueKind != JsonValueKind.Object ||
            !Counter(nat, "Outbound", out long sent) || !Counter(nat, "Inbound", out long received))
        {
            Reset();
            return Traffic.None;
        }
        if (time == sample) return last;
        bool comparable = sample != default && time > sample && time - sample <= TimeSpan.FromSeconds(3)
            && sent >= outbound && received >= inbound;
        last = Traffic.None;
        if (comparable && sent > outbound) last |= Traffic.Upload;
        if (comparable && received > inbound) last |= Traffic.Download;
        (sample, outbound, inbound) = (time, sent, received);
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
