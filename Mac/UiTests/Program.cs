using System.Security.Cryptography;
using System.Text;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommShare.Mac;
using CommShare.Mac.App;

internal sealed class OfflineClient : IMobileClient
{
    internal static readonly Phone Phone = new("02:22:88:99:AB:CD", "HUAWEI Mate 90 Pro Max", true);
    internal SavedPhone? Profile;
    internal int Shares, Restores;
    internal int NearbySearches, PairedLists;
    internal bool PairedEmpty, HoldSearch, FailSearch;
    internal Action<Phone>? LateResult;
    internal TaskCompletionSource? ChannelGate;
    internal Fault? RadioFailure, AuthFailure;
    internal TaskCompletionSource? ProofGate;
    internal bool Refuse, Idle, Drop, SuggestDns, ChangedDns, GroupEnds;
    internal bool RejectUpdate, OmitChannel;
    internal TaskCompletionSource? ApprovalGate;
    internal int EarlyRequests;
    internal bool LastBluetoothStart;
    internal RouteDetails? RouteProblem;
    internal (Fault Fault, ChannelDetails Channel)? ChannelProblem;
    internal TaskCompletionSource? CallbackGate;
    private TaskCompletionSource? check;
    public Task RecoverAsync(CancellationToken token) => Task.CompletedTask;
    public SavedPhone? Saved() => Profile;
    public async Task<IReadOnlyList<Phone>> SearchAsync(DiscoveryMode mode, Action<Phone> found, CancellationToken token)
    {
        if (mode == DiscoveryMode.SystemPaired)
        {
            PairedLists++;
            return PairedEmpty ? [] : [Phone];
        }
        NearbySearches++;
        if (FailSearch)
            throw new ShareException(Fault.Discovery);
        var other = new Phone("02:00:11:22:33:44", "附近的设备");
        found(other);
        found(Phone);
        if (HoldSearch)
        {
            LateResult = found;
            await Task.Delay(Timeout.Infinite, token);
        }
        await Task.Delay(75, token);
        return [other, Phone];
    }
    public async Task PairAsync(Phone phone, IFeedback ui, CancellationToken token)
    {
        Program.Expect(phone == Phone);
        ui.Report(new(Phase.WaitingForInquiry));
        ui.Report(new(Phase.LinkingRadio));
        ui.Report(new(Phase.QueryingService));
        ui.Report(new(Phase.OpeningRfcomm));
        if (ChannelGate != null)
            await ChannelGate.Task.WaitAsync(token);
        if (RadioFailure is Fault reason)
            throw new ShareException(reason, nativeStatus: reason == Fault.RadioOpen ? unchecked((int)0xE00002BC) : null);
        ui.Report(new(Phase.RadioReady));
        ui.Report(new(Phase.ConfirmPhone));
        var pin = await ui.EnterPinAsync(token);
        try
        {
            Program.Expect(pin.SequenceEqual("012345"u8.ToArray()));
        }
        finally { CryptographicOperations.ZeroMemory(pin); }
        ui.Report(new(Phase.VerifyPairing));
        var status = new AuthDetails(AuthLink.Bluetooth, AuthStep.Capabilities,
            AuthFailure == Fault.PeerAuthVersion ? 4 : 3, 100, true, true);
        ui.Report(new(Phase.VerifyPairing, Auth: status));
        if (AuthFailure == Fault.PeerAuthVersion)
            throw new ShareException(Fault.PeerAuthVersion);
        ui.Report(new(Phase.VerifyPairing, Auth: status with { Step = AuthStep.Challenge }));
        if (ProofGate != null)
            await ProofGate.Task.WaitAsync(token);
        if (AuthFailure == Fault.PeerRejected)
            throw new ShareException(Fault.PeerRejected, 16387);
        ui.Report(new(Phase.VerifyPairing, Auth: status with { Step = AuthStep.Verified, NodeCompressed = true }));
        await Task.Delay(40, token);
        Profile = new(phone, false);
    }
    public async Task ConnectAsync(bool automatic, IFeedback ui, CancellationToken token, bool authorizeAhead = false, bool bluetoothStart = false)
    {
        if (automatic && bluetoothStart)
            throw new InvalidOperationException("Automatic connection selected the manual Bluetooth option");
        LastBluetoothStart = bluetoothStart;
        Shares++;
        if (RouteProblem is { Target: RouteTarget.Internet } preflight)
        {
            await Task.Delay(70, token);
            throw preflight.Failure(Fault.OtherRoute);
        }
        if (authorizeAhead)
        {
            if (automatic)
                throw new InvalidOperationException("Unexpected automatic prompt");
            EarlyRequests++;
            ui.Report(new(Phase.AuthorizeAhead));
            if (ApprovalGate != null)
                await ApprovalGate.Task.WaitAsync(token);
        }
        ui.Report(new(Phase.Authenticate));
        await Task.Delay(50, token);
        ui.Report(new(Phase.AskGroup));
        if (Refuse)
            throw new ShareException(Fault.GroupRejected, -11);
        try
        {
            check = new(TaskCreationOptions.RunContinuationsAsynchronously);
            ui.Report(new(Phase.Joining));
            var address = new AddressDetails(false, true, authorizeAhead, 30);
            ui.Report(new(Phase.Addressing, Address: address));
            if (RouteProblem is { State: RouteState.NoInterface } problem)
            {
                await Task.Delay(70, token);
                throw problem.Failure(Fault.RouteUnreadable);
            }
            if (GroupEnds)
            {
                ui.Report(new(Phase.AuthorizeAddress, Address: address));
                await Task.Delay(65, token);
                throw new ShareException(Fault.GroupClosed);
            }
            if (authorizeAhead)
                ui.Report(new(Phase.ApplyAddress, Address: address, Route: new(RouteTarget.Phone, RouteState.Missing)));
            ui.Report(new(Phase.ConfirmAddress, Address: address with { Source = authorizeAhead ? AddressSource.Temporary : AddressSource.Proposed }));
            if (RouteProblem is { State: RouteState.Missing } missing)
            {
                await Task.Delay(70, token);
                throw missing.Failure(Fault.RouteMissing);
            }
            if (RouteProblem is { State: RouteState.HostUnreachable or RouteState.NetworkUnreachable } unreachable)
            {
                ui.Report(new(Phase.LinkAuthentication, Route: unreachable));
                await Task.Delay(70, token);
                throw unreachable.Failure(Fault.TcpUnreachable);
            }
            if (ChannelProblem is { } failure)
            {
                ui.Report(new(Phase.LinkAuthentication));
                if (failure.Channel.Initial != (bluetoothStart ? ChannelPath.Bluetooth : ChannelPath.Wifi))
                    throw new InvalidOperationException("Wrong initial transport");
                ui.Report(new(Phase.OpenChannel, Channel: new(ChannelStep.Endpoint, Initial: failure.Channel.Initial)));
                ui.Report(new(Phase.OpenChannel, Channel: failure.Channel with { ElapsedMs = 500,
                    Owner = failure.Fault == Fault.GroupChanged ? OwnerCheck.Waiting : failure.Channel.Owner }));
                if (CallbackGate != null)
                    await CallbackGate.Task.WaitAsync(token);
                await Task.Delay(70, token);
                int? code = failure.Fault != Fault.MobileDeclined ? null :
                    failure.Channel.Refusal == RefusalSource.Initial ? 2 : 9;
                throw new ShareException(failure.Fault, code, channel: OmitChannel ? null : failure.Channel);
            }
            ui.Report(new(Phase.RequestMobile));
            if (Drop)
                throw new ShareException(Fault.LinkLost);
            ui.Report(new(Phase.LinkOnly, Fault.Dns, CanUsePhoneDns: SuggestDns));
            await check.Task.WaitAsync(token);
            if (Drop)
                throw new ShareException(Fault.LinkLost);
            ui.Report(new(Phase.Online));
            ui.Traffic(new(10000, 2300));
            await Task.Delay(50, token);
            ui.Traffic(new(14780, 2900));
            await Task.Delay(-1, token);
        }
        finally { ui.Report(new(Phase.Restoring)); Restores++; }
    }
    public Task<bool> OfflineAsync(CancellationToken token) => Task.FromResult(Idle);
    public void SetAutomatic(bool enabled)
    {
        if (RejectUpdate)
            throw new ShareException(Fault.Keychain);
        Profile = Profile! with { Automatic = enabled };
    }
    public void Forget()
    {
        if (RejectUpdate)
            throw new ShareException(Fault.Keychain);
        Profile = null;
    }
    public void Recheck(bool phoneDns = false)
    {
        ChangedDns = phoneDns;
        check?.TrySetResult();
    }
}

internal static class Program
{
    private static string directory = "";
    private static MainWindow window = null!;
    private static PanelModel model = null!;
    private static int passes;
    internal static void Expect(bool ok, [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(ok))] string? expr = null)
    {
        if (!ok)
            throw new Exception("UI check failed: " + expr);
    }
    private static T Find<T>(string id) where T : Control => window.GetVisualDescendants().OfType<T>()
        .FirstOrDefault(c => AutomationProperties.GetAutomationId(c) == id) ?? throw new Exception("No control " + id + " at " + model.State);
    private static async Task Click(string id)
    {
        await Task.Delay(40);
        var b = Find<Button>(id);
        Expect(b.IsEffectivelyEnabled && b.IsVisible && b.Bounds.Width > 1);
        b.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Task.Delay(40);
    }
    private static void ExpectInWindow(string id)
    {
        var button = Find<Button>(id);
        var origin = button.TranslatePoint(default, window) ?? throw new Exception("Missing button " + id);
        Expect(origin.X >= 0 && origin.Y >= 0 && origin.X + button.Bounds.Width <= window.ClientSize.Width &&
            origin.Y + button.Bounds.Height <= window.ClientSize.Height);
    }
    private static async Task Until(Func<bool> condition)
    {
        long deadline = Environment.TickCount64 + 8000;
        while (!condition() && Environment.TickCount64 < deadline)
            await Task.Delay(20);
        if (!condition())
            throw new Exception($"Timed out at {model.State}, rate {model.Rate}");
    }
    private static async Task Capture(string name)
    {
        await Task.Delay(130);
        var frame = window.CaptureRenderedFrame() ?? throw new InvalidOperationException("Skia headless rendering unavailable.");
        using (frame)
            frame.Save(Path.Combine(directory, name + ".png"));
        // An indeterminate progress bar has a percentage label inside a
        // hidden template parent. Only check labels visible through the tree.
        foreach (var label in window.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible && !string.IsNullOrEmpty(t.Text)))
        {
            if (label.Bounds.Width < 1 && label.Text!.Trim().Length > 0)
                throw new Exception("Invisible label " + label.Text);
        }
        Console.WriteLine("PASS  UI / " + name);
        passes++;
    }
    private static async Task Exercise()
    {
        Application.Current!.RequestedThemeVariant = ThemeVariant.Light;
        var client = new OfflineClient();
        model = new(client);
        window = new(model, () => { });
        window.Show();
        model.Load();
        await model.Current;
        Expect(window.Title == "「Harmony」" && PanelModel.ClientName.StartsWith("Aha ", StringComparison.Ordinal));
        Expect(window.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "「Harmony」"));
        Expect(window.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Aha  ·  Mac"));
        await Capture("01-home");
        await Click("help");
        await Capture("02-help");
        await Click("home");
        client.PairedEmpty = true;
        await Click("system-paired");
        await model.Current;
        Expect(client.NearbySearches == 0 && client.PairedLists == 1 && model.PairedOnly && !model.Phones.Any());
        Expect(!Find<Button>("pair").IsEnabled);
        await Capture("14-paired-empty");
        client.PairedEmpty = false;
        await Click("refresh-paired");
        await model.Current;
        Expect(client.NearbySearches == 0 && client.PairedLists == 2 && model.Phones.Single() == OfflineClient.Phone);
        await Click("device-0");
        await Capture("15-paired-only");
        client.HoldSearch = true;
        await Click("search");
        await Until(() => model.Phones.Count == 2);
        Expect(model.Selected == null && !model.PairedOnly && client.NearbySearches == 1);
        await Click("device-0");
        await Click("stop-scan");
        await model.Current;
        Expect(!model.Busy && model.Selected == OfflineClient.Phone && Find<Button>("pair").IsEnabled);
        client.HoldSearch = false;
        client.FailSearch = true;
        await Click("rescan");
        await model.Current;
        Expect(model.State.Fault == Fault.Discovery && !model.Phones.Any() && model.Selected == null);
        await Capture("16-scan-error");
        await Click("system-paired");
        await model.Current;
        client.LateResult!(new Phone("02:00:11:22:33:44", "旧搜索结果"));
        await Task.Delay(50);
        Expect(client.NearbySearches == 2 && client.PairedLists == 3 && model.Phones.Single() == OfflineClient.Phone);
        client.FailSearch = false;
        await Click("search");
        await model.Current;
        await Click("device-0");
        await Capture("03-device");
        int searches = client.NearbySearches;
        client.RadioFailure = Fault.ChannelTimeout;
        client.ChannelGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await Click("pair");
        await Until(() => model.State.Phase == Phase.OpeningRfcomm);
        await Capture("18-opening-channel");
        client.ChannelGate.TrySetResult();
        await model.Current;
        Expect(model.State.Fault == Fault.ChannelTimeout && model.Selected == OfflineClient.Phone && !model.PinAllowed);
        Expect(model.LastStep == Phase.OpeningRfcomm && model.Saved == null);
        await Capture("19-channel-timeout");
        client.RadioFailure = Fault.RadioOpen;
        client.ChannelGate = null;
        window.Width = 575;
        window.Height = 605;
        await Click("retry-pair");
        await model.Current;
        Expect(model.State.NativeCode == "0xE00002BC" && model.State.PeerCode == null);
        using (var report = System.Text.Json.JsonDocument.Parse(model.Diagnostics()))
        {
            var root = report.RootElement;
            Expect(root.GetProperty("format").GetInt32() == 11 && root.GetProperty("selectedSystemPaired").GetBoolean() &&
                !root.GetProperty("paired").GetBoolean());
            Expect(root.GetProperty("events").EnumerateArray().Last().GetProperty("NativeCode").GetString() == "0xE00002BC");
        }
        await Capture("20-channel-status");
        ExpectInWindow("retry-pair");
        ExpectInWindow("system-paired");
        ExpectInWindow("rescan");
        window.Width = 684;
        window.Height = 660;
        client.RadioFailure = null;
        await Click("retry-pair");
        await Until(() => model.PinAllowed);
        Expect(client.NearbySearches == searches);
        await Capture("04-pin");
        var entry = Find<TextBox>("pin");
        entry.Text = "0123x4";
        await Task.Delay(50);
        Expect(!Find<Button>("submit-pin").IsEnabled);
        entry.Text = "012345";
        await Task.Delay(50);
        client.AuthFailure = Fault.PeerRejected;
        client.ProofGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await Click("submit-pin");
        await Until(() => model.State.Auth?.Step == AuthStep.Challenge);
        await Capture("21-verifying");
        client.ProofGate.TrySetResult();
        await model.Current;
        Expect(entry.Text == "" && model.Saved == null && model.State.Fault == Fault.PeerRejected &&
            model.LastStep == Phase.VerifyPairing && model.State.PeerCode == 16387 && model.State.NativeCode == null);
        await Capture("22-auth-refused");
        ExpectInWindow("retry-pair");
        ExpectInWindow("auth-log");
        await Click("auth-log");
        await Capture("23-auth-journal");
        using (var report = System.Text.Json.JsonDocument.Parse(model.Diagnostics()))
        {
            var last = report.RootElement.GetProperty("events").EnumerateArray().Last();
            var auth = last.GetProperty("Auth");
            Expect(last.GetProperty("Result").GetInt32() == 16387 && last.GetProperty("Fault").GetString() == "PeerRejected");
            Expect(auth.GetProperty("Link").GetString() == "Bluetooth" && auth.GetProperty("Step").GetString() == "Challenge" &&
                auth.GetProperty("PeerVersion").GetInt32() == 3 && auth.GetProperty("SoftBusVersion").GetInt32() == 100 &&
                auth.GetProperty("CertificateRequested").GetBoolean() && auth.GetProperty("SupportsCompression").GetBoolean());
            Expect(auth.EnumerateObject().Select(p => p.Name).Order().SequenceEqual(new[] { "CertificateRequested", "Link",
                "NodeCompressed", "PeerVersion", "SoftBusVersion", "Step", "SupportsCompression" }.Order()));
        }
        await Click("home");
        client.ProofGate = null;
        client.AuthFailure = Fault.PeerAuthVersion;
        window.Width = 575;
        window.Height = 605;
        await Click("retry-pair");
        await Until(() => model.PinAllowed);
        Expect(model.Enter("012345"));
        await model.Current;
        Expect(model.State.Fault == Fault.PeerAuthVersion && model.State.Auth is { PeerVersion: 4, Step: AuthStep.Capabilities });
        await Capture("24-auth-version");
        ExpectInWindow("auth-log");
        ExpectInWindow("system-paired");
        Expect(client.NearbySearches == searches && model.Saved == null);
        client.AuthFailure = null;
        await Click("system-paired");
        await model.Current;
        await Click("device-0");
        await Click("pair");
        await Until(() => model.PinAllowed);
        Expect(model.Enter("012345"));
        await model.Current;
        Expect(model.Saved != null && model.State.Auth == null);
        window.Width = 684;
        window.Height = 660;
        await Capture("05-saved");
        await Click("connect");
        await Capture("06-confirm");
        var manual = Find<ToggleSwitch>("bluetooth-start");
        Expect(manual.IsChecked == true && manual.IsEffectivelyEnabled);
        manual.IsChecked = false;
        await Capture("47-wifi-start");
        Expect(Find<Button>("confirm-early").Classes.Contains("main") && !Find<Button>("confirm-connect").Classes.Contains("main"));
        Expect(client.EarlyRequests == 0 && client.Shares == 0);
        await Click("back");
        Expect(client.Shares == 0);
        await Click("connect");
        Expect(Find<ToggleSwitch>("bluetooth-start").IsChecked == true);
        await Click("confirm-connect");
        await Until(() => model.State.Phase == Phase.LinkOnly);
        Expect(client.LastBluetoothStart && model.StartsWithBluetooth && model.JoiningStarted);
        await Capture("07-no-dns");
        await Click("check");
        await Until(() => model.State.Phase == Phase.Online && model.Rate.Received >= 0);
        await Capture("08-online");
        await Click("disconnect");
        await model.Current;
        Expect(model.State.Phase == Phase.Stopped && client.Restores == 1);
        client.Refuse = true;
        await Click("connect");
        await Click("confirm-connect");
        await model.Current;
        Expect(model.State.Fault == Fault.GroupRejected && model.State.PeerCode == -11);
        await Capture("09-refused");
        await Click("journal");
        await Capture("10-journal");
        string diagnostic = model.Diagnostics();
        Expect(diagnostic.Contains(PanelModel.ClientName) && diagnostic.Contains("ListingPaired") &&
            !diagnostic.Contains("012345") && !diagnostic.Contains("AB:CD") && !diagnostic.Contains("Mate") &&
            !diagnostic.Contains("HUAWEI") && !diagnostic.Contains("02:22:88") && diagnostic.Contains("GroupRejected"));
        await Click("home");
        await Click("settings");
        await Capture("11-settings");
        await Click("forget");
        await Click("cancel-forget");
        Expect(model.Saved != null);
        await Click("forget");
        await Click("confirm-forget");
        await model.Current;
        Expect(model.Saved == null);
        window.Width = 575;
        window.Height = 605;
        Application.Current.RequestedThemeVariant = ThemeVariant.Dark;
        await Capture("17-compact-home");
        ExpectInWindow("system-paired");
        ExpectInWindow("search");
        await Click("system-paired");
        await model.Current;
        Expect(model.PairedOnly && model.Phones.Single() == OfflineClient.Phone);
        await Click("device-0");
        await Click("pair");
        await Until(() => model.PinAllowed);
        await Click("cancel");
        await model.Current;
        Expect(!model.Busy && !model.PinAllowed && model.Saved == null);
        client.Profile = new(OfflineClient.Phone, true);
        client.Idle = true;
        client.Refuse = false;
        client.Drop = true;
        model.Load();
        await model.Current;
        await Click("connect");
        await Click("confirm-connect");
        await model.Current;
        Expect(model.State.Fault == Fault.LinkLost && client.Restores == 2);
        client.Drop = false;
        await Click("retry");
        await Click("confirm-connect");
        await Until(() => model.Live);
        await Click("disconnect");
        await model.Current;
        Expect(model.AutoPaused);
        model.SetAutomatic(false);
        await model.Current;
        Expect(client.Profile?.Automatic == false);
        window.Width = 580;
        window.Height = 620;
        Application.Current.RequestedThemeVariant = ThemeVariant.Dark;
        await Capture("12-compact-dark");
        Expect(!client.ChangedDns);
        client.SuggestDns = true;
        await Click("connect");
        await Click("confirm-connect");
        await Until(() => model.Live);
        await Capture("13-dns-option");
        Expect(!client.ChangedDns);
        await Click("phone-dns");
        await Until(() => model.State.Phase == Phase.Online);
        Expect(client.ChangedDns);
        await Click("disconnect");
        await model.Current;
        Expect(client.Restores == 4 && !model.Busy && client.EarlyRequests == 0);
        await Click("connect");
        await Capture("25-confirm-compact");
        foreach (string id in new[] { "confirm-early", "confirm-connect", "back", "bluetooth-start" })
            ExpectInWindow(id);
        client.GroupEnds = true;
        await Click("confirm-connect");
        await model.Current;
        Expect(model.LastStep == Phase.AuthorizeAddress && model.State.Fault == Fault.GroupClosed && model.Saved != null);
        await Capture("26-phone-closed");
        client.GroupEnds = false;
        await Click("retry");
        client.ApprovalGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await Click("confirm-early");
        await Until(() => model.State.Phase == Phase.AuthorizeAhead);
        await Capture("27-authorize-ahead");
        ExpectInWindow("cancel");
        Expect(client.EarlyRequests == 1 && model.Busy);
        await Click("cancel");
        await model.Current;
        Expect(model.State.Phase == Phase.Stopped && !model.Busy && client.Restores == 5);
        Application.Current.RequestedThemeVariant = ThemeVariant.Light;
        await Click("connect");
        await Click("confirm-early");
        await Until(() => model.State.Phase == Phase.AuthorizeAhead);
        client.ApprovalGate.SetResult();
        await Until(() => model.Live);
        Expect(client.EarlyRequests == 2);
        await Click("disconnect");
        await model.Current;
        Expect(client.Restores == 6 && !model.Busy);
        using (var log = System.Text.Json.JsonDocument.Parse(model.Diagnostics()))
        {
            var events = log.RootElement.GetProperty("events").EnumerateArray().ToArray();
            var labels = events.Select(e => e.GetProperty("Phase").GetString()).ToList();
            Expect(labels.Contains("AuthorizeAddress") && labels.LastIndexOf("AuthorizeAhead") < labels.LastIndexOf("Authenticate"));
            var details = events.Last(e => e.GetProperty("Phase").GetString() == "ConfirmAddress").GetProperty("Address");
            Expect(details.GetProperty("Preauthorized").GetBoolean() && details.GetProperty("Source").GetString() == "Temporary");
            Expect(details.EnumerateObject().Count() == 5 && !model.Diagnostics().Contains("192.168.") && !model.Diagnostics().Contains("HUAWEI"));
        }
        foreach (var target in Enum.GetValues<RouteTarget>())
        {
            foreach (var state in Enum.GetValues<RouteState>())
            {
                var progress = new ProgressInfo(Phase.Failed, Fault.AddressConflict, Route: new(target, state));
                Expect(Words.Failure(progress).Contains("VPN") == (state == RouteState.Tunnel));
            }
        }
        Expect(!Words.Error(Fault.AddressConflict, null).Contains("VPN"));
        foreach (var (target, state, last, fault, screen) in new[] {
            (RouteTarget.Phone, RouteState.NoInterface, Phase.Addressing, Fault.RouteUnreadable, "28-route-unknown"),
            (RouteTarget.Internet, RouteState.Tunnel, Phase.Preflight, Fault.OtherRoute, "29-route-tunnel"),
            (RouteTarget.Phone, RouteState.HostUnreachable, Phase.LinkAuthentication, Fault.TcpUnreachable, "52-unreachable-host"),
            (RouteTarget.Phone, RouteState.NetworkUnreachable, Phase.LinkAuthentication, Fault.TcpUnreachable, "53-unreachable-network"),
            (RouteTarget.Phone, RouteState.Missing, Phase.ConfirmAddress, Fault.RouteMissing, "30-route-missing") })
        {
            client.RouteProblem = new(target, state);
            await Click(state == RouteState.NoInterface ? "connect" : "retry");
            await Click("confirm-early");
            await model.Current;
            Expect(model.LastStep == last && model.State.Route == client.RouteProblem);
            Expect(model.State.Fault == fault);
            Expect(Words.Failure(model.State).Contains("VPN") == (state == RouteState.Tunnel));
            await Capture(screen);
            ExpectInWindow("retry");
            using var json = System.Text.Json.JsonDocument.Parse(model.Diagnostics());
            var events = json.RootElement.GetProperty("events").EnumerateArray().ToArray();
            var route = events.Last().GetProperty("Route");
            Expect(route.GetProperty("Target").GetString() == target.ToString() && route.GetProperty("State").GetString() == state.ToString());
            Expect(route.EnumerateObject().Count() == 2 && !model.Diagnostics().Contains("utun"));
            if (state == RouteState.Missing)
            {
                var apply = events.Last(e => e.GetProperty("Phase").GetString() == "ApplyAddress");
                Expect(apply.GetProperty("Address").GetProperty("Preauthorized").GetBoolean());
                Expect(apply.GetProperty("Route").GetProperty("State").GetString() == "Missing");
            }
        }
        await Click("journal");
        await Capture("31-route-journal");
        ExpectInWindow("export");
        await Click("home");
        client.RouteProblem = null;
        client.CallbackGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        for (int code = 1; code <= 3; code++)
        {
            var refusal = new ProgressInfo(Phase.Failed, Fault.MobileDeclined, code, Channel: new(ChannelStep.Signal));
            Expect(Words.Failure(refusal).Contains(code == 1 ? "授权" : code == 2 ? "个人热点" : "其他设备"));
            Expect(!Words.Failure(refusal with { Channel = new(ChannelStep.Activation) }).Contains("热点"));
        }
        var waiting = new ChannelDetails(ChannelStep.Signal, 25500, ChannelPath.Bluetooth, ChannelPath.Bluetooth,
            InitialAccepted: true, InitialClosed: true, InitialDataReceived: true);
        var silent = new ChannelDetails(ChannelStep.Signal, 25949, InitialClosed: true);
        var verified = silent with { Owner = OwnerCheck.Confirmed, Firewall = InboundPolicy.Off,
            WifiMacChanged = true, EndpointReuseAdvertised = true, InitialLifetimeMs = 719 };
        var proposed = new ProgressInfo(Phase.Failed, Fault.SignalTimeout, Channel: silent);
        Expect(Words.SuggestBluetooth(proposed));
        foreach (var skip in new[] { silent with { Initial = ChannelPath.Bluetooth }, silent with { InitialClosed = false },
            silent with { Incoming = IncomingOpen.UnsupportedBluetooth }, silent with { InitialDataReceived = true },
            silent with { InitialAccepted = true }, silent with { Reuse = ChannelPath.Wifi },
            silent with { Firewall = InboundPolicy.AppBlocked }, silent with { Firewall = InboundPolicy.BlockAll },
            silent with { GroupMismatch = true }, silent with { GroupRequest = ChannelPath.Bluetooth },
            silent with { Owner = OwnerCheck.Changed }, verified, silent with { EarlyCallback = ListenerWait.Expired },
            silent with { Endpoint = ChannelPath.Bluetooth }, silent with { Signal = ChannelPath.Wifi } })
            Expect(!Words.SuggestBluetooth(proposed with { Channel = skip }));
        foreach (var policy in new[] { InboundPolicy.Off, InboundPolicy.Unknown, InboundPolicy.NoBlockReported })
            Expect(Words.SuggestBluetooth(proposed with { Channel = silent with { Firewall = policy } }));
        Expect(!Words.SuggestBluetooth(proposed with { Fault = Fault.MobileDeclined }));
        var br = new ChannelDetails(ChannelStep.InitialReply, 10001, Initial: ChannelPath.Bluetooth);
        Expect(Words.Failure(new(Phase.Failed, Fault.DataChannel, Channel: br)).Contains("验证蓝牙共享通道"));
        Expect(!Words.Failure(new(Phase.Failed, Fault.LocalNetwork)).Contains("防火墙"));
        foreach (var (fault, details, screen) in new[]
        {
            (Fault.SignalTimeout, silent, "44-silent-close"),
            (Fault.ChannelOpenTimeout, br, "49-bluetooth-timeout"),
            (Fault.SignalTimeout, silent with { Initial = ChannelPath.Bluetooth, BluetoothInner = true }, "50-bluetooth-no-return"),
            (Fault.SignalTimeout, silent with { InitialDataReceived = true }, "45-unrecognized-data"),
            (Fault.SignalTimeout, silent with { Incoming = IncomingOpen.Tcp }, "46-incoming-signal"),
            (Fault.SignalTimeout, silent with { Firewall = InboundPolicy.BlockAll }, "55-firewall-all"),
            (Fault.SignalTimeout, silent with { Initial = ChannelPath.Bluetooth, Firewall = InboundPolicy.AppBlocked }, "56-firewall-app"),
            (Fault.SignalTimeout, silent with { GroupRequest = ChannelPath.Both, GroupMismatch = true,
                Owner = OwnerCheck.NoReply, Firewall = InboundPolicy.Unknown }, "57-group-replied"),
            (Fault.SignalTimeout, silent with { GroupMismatch = true, Owner = OwnerCheck.NoAddress }, "58-group-mismatch"),
            (Fault.GroupChanged, new ChannelDetails(ChannelStep.Endpoint, 93, Owner: OwnerCheck.Changed), "59-owner-changed"),
            (Fault.SignalTimeout, silent with { Initial = ChannelPath.Bluetooth, WifiMacChanged = true,
                Owner = OwnerCheck.Confirmed, Firewall = InboundPolicy.NoBlockReported }, "60-bluetooth-checked"),
            (Fault.SignalTimeout, verified, "62-verified-silent"),
            (Fault.SignalTimeout, verified with { Initial = ChannelPath.Bluetooth, EndpointReuseAdvertised = false }, "63-verified-br"),
            (Fault.SignalTimeout, verified with { EarlyCallback = ListenerWait.Expired }, "64-early-callback"),
            (Fault.SignalTimeout, waiting, "33-signal-timeout"),
            (Fault.SignalProfile, waiting with { Incoming = IncomingOpen.UnsupportedTcp }, "34-signal-profile"),
            (Fault.MobileDeclined, new ChannelDetails(ChannelStep.Activation, 1320, Signal: ChannelPath.Bluetooth,
                MobileReady: true), "35-mobile-denied"),
            (Fault.UserTimeout, new ChannelDetails(ChannelStep.User, 60000, ChannelPath.Wifi, ChannelPath.Bluetooth,
                IncomingOpen.Tcp, Signal: ChannelPath.Wifi, MobileReady: true, ConfigurationReceived: true, ReusedEndpoint: true), "36-user-timeout")
        })
        {
            client.ChannelProblem = (fault, details);
            int before = client.Shares;
            bool suggested = Words.SuggestBluetooth(model.State);
            await Click("retry");
            var mode = Find<ToggleSwitch>("bluetooth-start");
            Expect(mode.IsChecked == true && client.Shares == before);
            if (suggested)
            {
                Expect(details == br);
                client.CallbackGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            }
            if (fault == Fault.GroupChanged)
                client.CallbackGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            mode.IsChecked = details.Initial == ChannelPath.Bluetooth;
            await Click("confirm-early");
            if (client.CallbackGate != null)
            {
                await Until(() => model.State.Channel?.Step == details.Step);
                Expect(model.StartsWithBluetooth == (details.Initial == ChannelPath.Bluetooth));
                if (model.StartsWithBluetooth)
                    Expect(window.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "共享授权与直连协商"));
                await Capture(fault == Fault.GroupChanged ? "61-check-owner" : suggested ? "48-wait-bluetooth" : "32-wait-signal");
                ExpectInWindow("cancel");
                client.CallbackGate.SetResult();
                client.CallbackGate = null;
            }
            await model.Current;
            Expect(client.Shares == before + 1 && client.LastBluetoothStart == (details.Initial == ChannelPath.Bluetooth));
            Expect(model.LastStep == Phase.OpenChannel && model.State.Channel == details && model.State.Fault == fault);
            Expect(model.Saved != null && !Words.Failure(model.State).Contains("VPN"));
            await Capture(screen);
            ExpectInWindow("retry");
            if (fault is Fault.SignalTimeout or Fault.SignalProfile or Fault.GroupChanged)
                ExpectInWindow("signal-log");
            if (details == silent)
            {
                Expect(Words.Failure(model.State).Contains("未收到手机确认或回连") &&
                    Words.Failure(model.State).Contains("蓝牙") &&
                    !Words.Failure(model.State).Contains("权限") && !Words.ChannelHint(details).Contains("防火墙"));
                await Click("signal-log");
                ExpectInWindow("export");
                await Click("home");
                Expect(model.State.Fault == Fault.SignalTimeout && !model.Busy);
            }
            if (details.Initial == ChannelPath.Bluetooth)
                Expect(!Words.SuggestBluetooth(model.State) && Words.ChannelLabel(details).Contains("蓝牙发起"));
            if (details.EarlyCallback == ListenerWait.Expired)
                Expect(Words.Failure(model.State).Contains("监听端口") && !Words.SuggestBluetooth(model.State));
            else if (details.InitialLifetimeMs == 719)
                Expect(Words.ChannelLabel(details).Contains("719 毫秒") && Words.Failure(model.State).Contains("已确认直连地址") &&
                    !Words.SuggestBluetooth(model.State) && !Words.Failure(model.State).Contains("权限"));
            if (details.Firewall is InboundPolicy.BlockAll or InboundPolicy.AppBlocked)
                Expect(!Words.SuggestBluetooth(model.State) && Words.Failure(model.State).Contains("防火墙"));
            else if (details.Initial == ChannelPath.Bluetooth)
                Expect(Words.Failure(model.State).Contains("蓝牙") && !Words.Failure(model.State).Contains("防火墙"));
            if (details.GroupRequest != ChannelPath.None)
                Expect(Words.Failure(model.State).Contains("已回应") && !Words.Failure(model.State).Contains("防火墙"));
            else if (details.GroupMismatch || details.Owner == OwnerCheck.Changed)
                Expect(Words.Failure(model.State).Contains("不符"));
            if (screen == "45-unrecognized-data")
                Expect(Words.Failure(model.State).Contains("未识别"));
            if (screen == "46-incoming-signal")
                Expect(Words.Failure(model.State).Contains("已收到手机的连接"));
            var report = model.Diagnostics();
            using var json = System.Text.Json.JsonDocument.Parse(report);
            var root = json.RootElement;
            var last = root.GetProperty("events").EnumerateArray().Last();
            var channel = last.GetProperty("Channel");
            Expect(root.GetProperty("format").GetInt32() == 11 && root.GetProperty("lastStep").GetString() == "OpenChannel");
            Expect(last.GetProperty("Fault").GetString() == fault.ToString());
            Expect(channel.EnumerateObject().Count() == 25 && channel.GetProperty("Step").GetString() == details.Step.ToString() &&
                channel.GetProperty("ElapsedMs").GetInt64() == details.ElapsedMs &&
                channel.GetProperty("EndpointReuseAdvertised").GetBoolean() == details.EndpointReuseAdvertised &&
                channel.GetProperty("EarlyCallback").GetString() == details.EarlyCallback.ToString() &&
                channel.GetProperty("AssociatedClientSelected").GetBoolean() == details.AssociatedClientSelected &&
                channel.GetProperty("InitialLifetimeMs").ToString() == details.InitialLifetimeMs.ToString() &&
                channel.GetProperty("Firewall").GetString() == details.Firewall.ToString() &&
                channel.GetProperty("Owner").GetString() == details.Owner.ToString() &&
                channel.GetProperty("WifiMacChanged").GetBoolean() == details.WifiMacChanged &&
                channel.GetProperty("GroupRequest").GetString() == details.GroupRequest.ToString() &&
                channel.GetProperty("GroupMismatch").GetBoolean() == details.GroupMismatch &&
                channel.GetProperty("InitialDataReceived").GetBoolean() == details.InitialDataReceived &&
                channel.GetProperty("Initial").GetString() == details.Initial.ToString() &&
                channel.GetProperty("BluetoothInner").GetBoolean() == details.BluetoothInner &&
                channel.GetProperty("BluetoothAdvertised").GetBoolean() == details.BluetoothAdvertised &&
                channel.GetProperty("ReusedEndpoint").GetBoolean() == details.ReusedEndpoint &&
                channel.GetProperty("Endpoint").GetString() == details.Endpoint.ToString() &&
                channel.GetProperty("Signal").GetString() == details.Signal.ToString() &&
                channel.GetProperty("InitialClosed").GetBoolean() == details.InitialClosed);
            Expect(!report.Contains("Mate 90") && !report.Contains("02:22:88") && !report.Contains("KEY_") &&
                !report.Contains("192.168.") && !report.Contains("P2P_PORT"));
        }
        await Click("journal");
        await Capture("37-channel-journal");
        ExpectInWindow("export");
        await Click("home");
        client.ChannelProblem = (Fault.MobileDeclined, br with { Refusal = RefusalSource.BluetoothOpen, ElapsedMs = 140 });
        await Click("retry");
        var selection = Find<ToggleSwitch>("bluetooth-start");
        Expect(selection.IsChecked == true);
        selection.IsChecked = true;
        int grants = client.EarlyRequests;
        await Click("confirm-connect");
        await model.Current;
        Expect(client.EarlyRequests == grants && client.LastBluetoothStart && !Words.SuggestBluetooth(model.State));
        Expect(model.State.Fault == Fault.MobileDeclined && Words.Failure(model.State).Contains("蓝牙共享请求"));
        await Capture("51-bluetooth-denied");
        await Click("retry");
        Expect(Find<ToggleSwitch>("bluetooth-start").IsChecked == true);
        await Click("back");
        foreach (var state in new[] { RouteState.HostUnreachable, RouteState.NetworkUnreachable })
        {
            var info = new ProgressInfo(Phase.Failed, Fault.TcpUnreachable, Route: new(RouteTarget.Phone, state));
            Expect(Words.Failure(info).Contains("Wi‑Fi") && !Words.Failure(info).Contains("VPN"));
        }
        window.Close();
    }
    private static async Task ExerciseInterruptions()
    {
        // The paired list can already be cached. A synchronous result must
        // reach the model before the search generation is retired.
        var cached = new OfflineClient();
        var listing = new PanelModel(cached);
        for (int i = 0; i < 256; i++)
        {
            cached.PairedEmpty = i % 3 == 0;
            listing.ListPaired();
            await listing.Current;
            Expect(!listing.Busy && listing.State.Phase == Phase.Ready);
            Expect(cached.PairedEmpty ? listing.Phones.Count == 0 : listing.Phones.Single() == OfflineClient.Phone);
        }
        Expect(cached.PairedLists == 256 && cached.NearbySearches == 0);
        var client = new OfflineClient { Profile = new(OfflineClient.Phone, true), Idle = true };
        model = new(client);
        window = new(model, () => { }) { Width = 580, Height = 620 };
        window.Show();
        model.Load();
        await model.Current;
        List<string> failures = [];
        void Verify(bool ok, string message)
        {
            if (!ok) failures.Add(message);
        }
        foreach (var id in new[] { "settings", "journal", "connect" })
        {
            await Click(id);
            Expect(model.Modal);
            window.Hide();
            Verify(!model.Modal, "hidden " + id + " blocks background checks");
            window.Show();
            await Task.Delay(60);
            if (model.Modal) await Click("home");
            Expect(client.Shares == 0 && !model.Busy);
        }
        await Capture("38-return-from-menu");
        client.ChannelProblem = (Fault.SignalTimeout, new(ChannelStep.Signal, 25654,
            InitialClosed: true, Initial: ChannelPath.Bluetooth));
        await Click("connect");
        Find<ToggleSwitch>("bluetooth-start").IsChecked = true;
        await Click("confirm-early");
        await model.Current;
        Expect(client.LastBluetoothStart && client.Shares == 1 && model.State.Fault == Fault.SignalTimeout);
        await Capture("54-bluetooth-retry-paused");
        window.Hide();
        // With offline auto-connect enabled, the normal retry timer used to
        // start a second request on Wi-Fi after a manual Bluetooth failure.
        await Task.Delay(3300);
        await model.TickAsync();
        await model.Current;
        Expect(model.AutoPaused && !model.Busy && client.Shares == 1 && client.LastBluetoothStart);
        window.Show();
        foreach (var sample in new[] {
            (Fault.GroupChanged, new ChannelDetails(ChannelStep.Endpoint, 100, Owner: OwnerCheck.Changed)),
            (Fault.SignalTimeout, new ChannelDetails(ChannelStep.Signal, 25100, Owner: OwnerCheck.Confirmed,
                InitialClosed: true, InitialLifetimeMs: 719, Firewall: InboundPolicy.Off)),
            (Fault.SignalTimeout, new ChannelDetails(ChannelStep.Signal, 25100, Firewall: InboundPolicy.AppBlocked)),
            (Fault.SignalTimeout, new ChannelDetails(ChannelStep.Signal, 25100, Firewall: InboundPolicy.BlockAll)) })
        {
            client.ChannelProblem = sample;
            model.Share();
            await model.Current;
            Expect(model.AutoPaused && !model.Busy && model.State.Fault == sample.Item1);
        }
        client.ChannelProblem = null;
        model.Share(bluetoothStart: true);
        await Until(() => model.Live);
        client.Drop = true;
        model.Recheck();
        await model.Current;
        Expect(model.State.Fault == Fault.LinkLost && !model.AutoPaused && client.LastBluetoothStart);
        client.Drop = false;
        var progress = new ChannelDetails(ChannelStep.Modem, 500, Signal: ChannelPath.Bluetooth);
        client.ChannelProblem = (Fault.GroupClosed, progress);
        client.OmitChannel = true;
        model.Share();
        await model.Current;
        Expect(model.State.Fault == Fault.GroupClosed && model.LastStep == Phase.OpenChannel &&
            !model.AutoPaused && !client.LastBluetoothStart);
        Verify(model.State.Channel == progress && model.Events[^1].Channel == progress, "missing channel on disconnect");
        await Capture("39-interrupted-channel");
        client.OmitChannel = false;
        var late = progress with { Step = ChannelStep.Activation, Refusal = RefusalSource.Initial };
        client.ChannelProblem = (Fault.MobileDeclined, late);
        model.Share();
        await model.Current;
        Expect(model.State.PeerCode == 2 && model.AutoPaused && Words.Failure(model.State).Contains("个人热点"));
        foreach (var source in new[] { RefusalSource.Activation, RefusalSource.DirectOpen, RefusalSource.Route })
            Expect(!Words.Failure(model.State with { Channel = late with { Refusal = source } }).Contains("个人热点"));
        using (var parsed = System.Text.Json.JsonDocument.Parse(model.Diagnostics()))
        {
            var last = parsed.RootElement.GetProperty("events").EnumerateArray().Last().GetProperty("Channel");
            Expect(last.EnumerateObject().Count() == 26 && last.GetProperty("Step").GetString() == "Activation" &&
                last.GetProperty("Refusal").GetString() == "Initial");
        }
        await Capture("42-late-refusal");
        ExpectInWindow("retry");
        client.ChannelProblem = null;
        client.RouteProblem = new(RouteTarget.Internet, RouteState.OtherInterface);
        model.Share();
        await model.Current;
        Expect(model.State.Fault == Fault.OtherRoute && model.State.Channel == null && model.LastStep == Phase.Preflight);
        client.RouteProblem = null;
        model.Share();
        await Until(() => model.Live);
        await Click("journal");
        window.Hide();
        Expect(model.Live && !model.Canceling);
        window.Show();
        if (model.Modal) await Click("home");
        await Click("disconnect");
        await model.Current;
        Expect(model.AutoPaused);
        client.RejectUpdate = true;
        await Click("settings");
        model.SetAutomatic(false);
        await model.Current;
        Verify(model.AutoPaused && model.Saved?.Automatic == true && model.State.Fault == Fault.Keychain,
            "failed disable clears a manual stop");
        Verify(window.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text?.Contains("未能保存") == true),
            "missing save error in settings");
        await Capture("40-save-failed");
        await Click("home");
        client.RejectUpdate = false;
        model.SetAutomatic(true);
        await model.Current;
        Expect(!model.AutoPaused && model.Saved?.Automatic == true);
        client.RejectUpdate = true;
        model.Forget();
        await model.Current;
        Verify(model.AutoPaused && model.Saved?.Automatic == true && model.State.Fault == Fault.Keychain,
            "failed forget permits automatic reconnect");
        await Capture("41-forget-failed");
        client.RejectUpdate = false;
        model.Forget();
        await model.Current;
        Expect(model.Saved == null && !model.AutoPaused);
        window.Close();
        if (failures.Count != 0)
            throw new Exception(string.Join(", ", failures));

        // Exercise the actual launch delay and the visibility transition,
        // including return from a hidden menu-bar connection, without hardware.
        Application.Current!.RequestedThemeVariant = ThemeVariant.Dark;
        client = new OfflineClient { Profile = new(OfflineClient.Phone, true), Idle = true };
        model = new(client);
        window = new(model, () => { }) { Width = 575, Height = 605 };
        window.Show();
        model.Load();
        await model.Current;
        await Click("settings");
        await Task.Delay(6100);
        await model.TickAsync();
        Expect(model.Modal && client.Shares == 0);
        window.Hide();
        await model.TickAsync();
        await Until(() => model.Live);
        Expect(!window.IsVisible && client.Shares == 1 && client.EarlyRequests == 0 && !client.LastBluetoothStart);
        window.Show();
        await Capture("43-menu-reconnect");
        ExpectInWindow("disconnect");
        await Click("disconnect");
        await model.Current;
        Expect(model.AutoPaused && client.Restores == 1);
        window.Close();
    }
    [STAThread]
    public static int Main(string[] args)
    {
        directory = Path.GetFullPath(args.FirstOrDefault() ?? "out/screens");
        Directory.CreateDirectory(directory);
        AppBuilder.Configure<DesktopApp>().UseSkia()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).SetupWithoutStarting();
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(100));
        int code = 1;
        Dispatcher.UIThread.Post(async () =>
        {
            try
            {
                if (!args.Contains("--interruptions"))
                    await Exercise();
                await ExerciseInterruptions();
                Console.WriteLine($"UI  {passes} rendered states and interactions passed");
                code = 0;
            }
            catch (Exception e) { Console.Error.WriteLine(e); }
            finally { lifetime.Cancel(); }
        });
        Dispatcher.UIThread.MainLoop(lifetime.Token);
        return code;
    }
}
