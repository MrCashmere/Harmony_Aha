namespace CommShare.Desktop;

// Animation is for the app's own indicators only. The system slot follows the actual route.
internal readonly record struct SignalFrame(int? Bars, string? Radio, string? Network, bool Connecting)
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
