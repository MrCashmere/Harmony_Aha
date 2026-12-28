namespace CommShare.Desktop;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        bool atLogin = args is [LoginConnection.Argument];
        if (atLogin && !LoginConnection.Enabled) return;
        using var instance = new Mutex(true, @"Local\CommShare.Desktop", out bool first);
        if (!first) return;
        ApplicationConfiguration.Initialize();
        Application.Run(new TrayApplication(atLogin));
    }
}
