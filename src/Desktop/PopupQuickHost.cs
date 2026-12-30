namespace CommShare.Desktop;

// Observe only the foreground flyout. No shell extension, process injection,
// OS build list or global input hook is needed by the portable version.
internal sealed class QuickSettingsHost : IDisposable
{
    private readonly Func<QuickPanelState> snapshot;
    private readonly Action<QuickAction> execute;
    private readonly string positionFile;
    private const int IdleInterval = 150;
    private readonly System.Windows.Forms.Timer poll = new() { Interval = IdleInterval };
    private QuickSettingsPanel? view;
    private nint current;
    private bool verified;
    private QuickPanelLayout? previous;

    internal QuickSettingsHost(string directory, Func<QuickPanelState> read, Action<QuickAction> request)
    {
        snapshot = read;
        execute = request;
        positionFile = Path.Combine(directory, "quick-tile.position");
        poll.Tick += (_, _) => Refresh();
    }

    internal void Start()
    {
        Refresh();
        poll.Start();
    }
    internal QuickSettingsPanel? Panel => view;

    private QuickDock ReadPosition()
    {
        try
        {
            if (File.Exists(positionFile) && Enum.TryParse<QuickDock>(File.ReadAllText(positionFile), out var saved) &&
                Enum.IsDefined(saved)) return saved;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return QuickDock.AboveRight;
    }

    private void Remember(QuickDock dock)
    {
        try { File.WriteAllText(positionFile, dock.ToString()); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    internal void Refresh()
    {
        var active = ShellLayout.ActivePanel();
        if (current != active)
        {
            view?.Dismiss();
            current = active;
            previous = null;
            verified = active != 0 && ShellLayout.IsQuickSettingsHost(active);
            poll.Interval = verified ? 55 : IdleInterval;
        }
        if (!verified || view?.Moving == true) return;
        var measured = ShellLayout.MeasureQuickSettings(active);
        // Wait for the shell entrance/resize to settle before placing a tile.
        if (measured == null || measured != previous)
        {
            previous = measured;
            if (measured == null) view?.Dismiss();
            return;
        }
        view ??= new QuickSettingsPanel(ReadPosition(), Remember, execute);
        view.Present(measured.Value, snapshot());
    }

    public void Dispose()
    {
        poll.Dispose();
        view?.Dispose();
    }
}
