using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Platform;
using Avalonia.Threading;
using HwCommShare.Independent;

namespace CommShare.Mac.App;

internal static class Program
{
    private static FileStream? instance;
    private static readonly Lazy<IntPtr> Bridge = new(() => NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, Darwin.Lib)));
    private static readonly string AvaloniaLibrary = Path.Combine(AppContext.BaseDirectory, "libAvaloniaNative.dylib");
    // Share the original single-instance lock with older installations.
    internal static readonly string Data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        "Library", "Application Support", "CommShare Mac");
    internal static readonly string Reopen = Path.Combine(Data, "show");
    [STAThread]
    public static int Main(string[] args)
    {
        if (!OperatingSystem.IsMacOSVersionAtLeast(15) || RuntimeInformation.ProcessArchitecture != Architecture.Arm64)
        {
            Console.Error.WriteLine("Aha requires an Apple Silicon Mac with macOS 15 or newer.");
            return 2;
        }
        // Finder need not launch us from the executable directory. Resolve
        // our bridge and windowing library from the signed application.
        NativeLibrary.SetDllImportResolver(typeof(Darwin).Assembly, (name, _, _) => name == Darwin.Lib ? Bridge.Value : IntPtr.Zero);
        if (args.Contains("--self-check"))
        {
            CapabilityNegotiation.SelfTest();
            if (!MacStation.BridgeAvailable())
                return 3;
            foreach (string export in new[]{"permission","login","secret_read","secret_save","secret_delete",
                "bt_start","bt_paired","bt_stop","bt_write","wifi_info","wifi_join","wifi_leave"})
                _ = NativeLibrary.GetExport(Bridge.Value, "cs_" + export);
            var windowing = NativeLibrary.Load(AvaloniaLibrary);
            _ = NativeLibrary.GetExport(windowing, "CreateAvaloniaNative");
            foreach (string lib in new[] { "libSkiaSharp.dylib", "libHarfBuzzSharp.dylib" })
                _ = NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, lib));
            Console.WriteLine("Aha arm64: native libraries loaded. ABI and protocol checks passed.");
            return 0;
        }
        Directory.CreateDirectory(Data, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        try
        {
            instance = new FileStream(Path.Combine(Data, "instance"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException)
        {
            File.WriteAllText(Reopen, "1");
            return 0;
        }
        try
        {
            return AppBuilder.Configure<DesktopApp>().UseAvaloniaNative().UseSkia()
                .With(new AvaloniaNativePlatformOptions { AvaloniaNativeLibraryPath = AvaloniaLibrary, AppSandboxEnabled = false })
                .StartWithClassicDesktopLifetime(args, ShutdownMode.OnExplicitShutdown);
        }
        finally { instance.Dispose(); }
    }
}

public sealed partial class DesktopApp : Application
{
    private MainWindow? panel;
    private PanelModel? model;
    private IClassicDesktopStyleApplicationLifetime? lifetime;
    private TrayIcon? tray;
    private DispatcherTimer? clock;
    private bool terminating, allowExit;
    public override void Initialize() => AvaloniaXamlLoader.Load(this);
    internal static WindowIcon Icon(string name)
    {
        using var stream = AssetLoader.Open(new Uri("avares://Aha/Assets/" + name + ".png"));
        return new WindowIcon(stream);
    }
    public override void OnFrameworkInitializationCompleted()
    {
        Name = "Aha";
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            lifetime = desktop;
            model = new PanelModel(MobileClient.Create());
            panel = new MainWindow(model, Quit);
            desktop.MainWindow = panel;
            panel.Closing += (_, e) =>
            {
                if (allowExit)
                    return;
                e.Cancel = true;
                if (model.Running == Operation.Pair)
                    model.Stop();
                panel.Hide();
            };
            desktop.ShutdownRequested += (_, e) =>
            {
                if (!allowExit)
                {
                    e.Cancel = true;
                    Quit();
                }
            };
            desktop.Exit += (_, _) => { clock?.Stop(); tray?.Dispose(); };
            if (this.TryGetFeature<IActivatableLifetime>() is { } activation)
                activation.Activated += (_, e) => { if (e.Kind == ActivationKind.Reopen) Show(); };
            SetupTray();
            clock = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            clock.Tick += (_, _) => Tick();
            clock.Start();
            model.Load();
        }
        base.OnFrameworkInitializationCompleted();
    }
    private void Tick()
    {
        if (terminating || model == null)
            return;
        if (File.Exists(Program.Reopen))
        {
            try
            {
                File.Delete(Program.Reopen);
            }
            catch (IOException) { }
            Show();
        }
        _ = model.TickAsync();
    }
    private void Show()
    {
        if (terminating || panel == null)
            return;
        if (!panel.IsVisible)
            panel.Show();
        if (panel.WindowState == WindowState.Minimized)
            panel.WindowState = WindowState.Normal;
        panel.Activate();
    }
    private void SetupTray()
    {
        var open = new NativeMenuItem("打开 Aha");
        open.Click += (_, _) => Show();
        var action = new NativeMenuItem("开始共享");
        action.Click += (_, _) =>
        {
            if (model!.Running == Operation.Share)
                model.Stop();
            else
            {
                Show();
                panel!.ConfirmConnection();
            }
        };
        var quit = new NativeMenuItem("退出 Aha");
        quit.Click += (_, _) => Quit();
        var menu = new NativeMenu();
        menu.Add(open);
        menu.Add(action);
        menu.Add(new NativeMenuItemSeparator());
        menu.Add(quit);
        tray = new TrayIcon { Icon = Icon("Tray"), Menu = menu, IsVisible = true, ToolTipText = "Aha" };
        MacOSProperties.SetIsTemplateIcon(tray, true);
        tray.Clicked += (_, _) => Show();
        TrayIcon.SetIcons(this, new TrayIcons { tray });
        void Update()
        {
            tray.ToolTipText = "Aha · " + Words.Step(model!.State.Phase);
            action.Header = model.Running == Operation.Share ? "停止共享" : "开始共享";
            action.IsEnabled = (!model.Busy && model.Saved != null || model.Running == Operation.Share) && !model.Canceling;
        }
        model!.Changed += Update;
        Update();
    }
    private async void Quit()
    {
        if (terminating || model == null || panel == null)
            return;
        terminating = true;
        model.Quitting = true;
        clock?.Stop();
        model.Stop();
        await model.Current;
        allowExit = true;
        lifetime?.Shutdown();
    }
}
