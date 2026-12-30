namespace CommShare.Desktop;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        // This instance performs only the approved preparation. It must not
        // activate the tray instance or subscribe to any desktop UI events.
        if (args is [SharingPreparation.Argument, ..]) return SharingPreparation.Run(args);
        if (args is ["--check-package"])
        {
            // Build but never dispatch the approval request in package checks.
            using var script = File.OpenRead(SharingPreparation.Script);
            var request = SharingPreparation.Request(Guid.NewGuid(), script);
            if (!request.UseShellExecute || request.Verb != "runas" ||
                !string.Equals(request.FileName, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase)) return 1;
            ApplicationConfiguration.Initialize();
            using var icon = SignalArtwork.TrayIcon(SystemInformation.SmallIconSize);
            using var panel = new SharingWindow(new WifiRadio().EnsureAsync);
            return icon.Handle != 0 && panel.Handle != 0 ? 0 : 1;
        }
        bool atLogin = args is [LoginConnection.Argument];
        if (atLogin && !LoginConnection.Enabled) return 0;
        using var activate = new EventWaitHandle(false, EventResetMode.AutoReset,
            @"Local\CommShare.Desktop.Show", out bool created);
        if (!created)
        {
            if (!atLogin) activate.Set();
            return 0;
        }
        // Older builds only have the mutex and cannot receive a show request.
        using var instance = new Mutex(true, @"Local\CommShare.Desktop", out bool first);
        if (!first)
        {
            if (!atLogin) MessageBox.Show("旧版通信共享正在运行。请先从托盘退出旧版，再打开此版本。",
                "CommShare", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return 0;
        }
        ApplicationConfiguration.Initialize();
        Application.Run(new TrayApplication(atLogin, activate));
        return 0;
    }
}
