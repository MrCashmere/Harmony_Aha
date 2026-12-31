using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Avalonia.Threading;
using CommShare.Desktop;

namespace CommShare.Mac.App;

internal enum Operation
{
    None, Load, Search, Pair, Share, Save, Forget
}
internal readonly record struct EventStamp(DateTimeOffset Utc, string Phase, string? Fault, int? Result, string? NativeCode,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    AuthDetails? Auth,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    AddressDetails? Address,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    RouteDetails? Route,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    ChannelDetails? Channel);

internal sealed class PanelModel(IMobileClient client)
{
    internal static readonly string ClientName = "Aha " + typeof(PanelModel).Assembly.GetName().Version!.ToString(3);
    private readonly AutoConnectPolicy reconnect = new(AutoConnectMode.Off);
    private readonly List<EventStamp> journal = [];
    private readonly Dictionary<string, Phone> phones = [];
    private CancellationTokenSource? active;
    private TaskCompletionSource<byte[]>? pin;
    private long generation, rateAt, nextPoll;
    private DateTimeOffset lastTick = DateTimeOffset.UtcNow;
    private Traffic? lastTraffic;
    private bool polling, offline, retry;
    internal bool Quitting;
    internal bool Modal;
    internal bool AutoPaused => reconnect.Paused && Saved?.Automatic == true;
    internal event Action? Changed, RatesChanged;
    internal SavedPhone? Saved
    {
        get; private set;
    }
    internal Phone? Selected
    {
        get; private set;
    }
    internal bool Searched
    {
        get; private set;
    }
    internal bool PairedOnly { get; private set; }
    internal bool Canceling
    {
        get; private set;
    }
    internal ProgressInfo State { get; private set; } = new(Phase.Loading);
    internal Phase LastStep { get; private set; } = Phase.Loading;
    private AuthDetails? lastAuth;
    private ChannelDetails? lastChannel;
    internal Operation Running
    {
        get; private set;
    }
    internal Operation Previous
    {
        get; private set;
    }
    internal bool Busy => Running != Operation.None;
    internal bool StartsWithBluetooth { get; private set; }
    internal bool JoiningStarted { get; private set; }
    internal bool PinAllowed => pin != null && State.Phase == Phase.EnterPin && !Canceling;
    internal Task Current { get; private set; } = Task.CompletedTask;
    internal IReadOnlyList<Phone> Phones => phones.Values.OrderByDescending(p => p.Name.Contains("Mate", StringComparison.OrdinalIgnoreCase))
        .ThenByDescending(p => p.SystemPaired).ThenBy(p => p.Name).ToArray();
    internal Traffic Rate { get; private set; } = new(-1, -1);
    internal long ConnectedAt
    {
        get; private set;
    }
    internal IReadOnlyList<EventStamp> Events => journal;
    internal bool Live => Running == Operation.Share && State.Phase is Phase.Online or Phase.LinkOnly;
    internal string Diagnostics() => JsonSerializer.Serialize(new
    {
        format = 11,
        client = ClientName,
        system = Environment.OSVersion.Version.ToString(),
        cpu = RuntimeInformation.ProcessArchitecture.ToString(),
        paired = Saved != null,
        selectedSystemPaired = Selected?.SystemPaired,
        automatic = Saved?.Automatic ?? false,
        lastStep = LastStep.ToString(),
        events = journal.ToArray()
    }, new JsonSerializerOptions { WriteIndented = true });
    private void Publish(ProgressInfo info)
    {
        if (info.Phase is not (Phase.Stopped or Phase.Failed or Phase.Restoring))
        {
            LastStep = info.Phase;
            lastAuth = info.Auth;
            lastChannel = info.Channel;
        }
        if (info != State || journal.Count == 0)
        {
            State = info;
            if (Running == Operation.Share && info.Phase == Phase.Joining)
                JoiningStarted = true;
            if (info.Phase == Phase.Online)
                reconnect.RecordConnected();
            if (info.Phase is Phase.LinkOnly or Phase.Online && ConnectedAt == 0)
                ConnectedAt = Environment.TickCount64;
            if (journal.Count == 96)
                journal.RemoveAt(0);
            journal.Add(new(DateTimeOffset.UtcNow, info.Phase.ToString(), info.Fault == Fault.None ? null : info.Fault.ToString(),
                info.PeerCode, info.NativeCode, info.Auth, info.Address, info.Route, info.Channel));
        }
        Changed?.Invoke();
    }
    private sealed class Feedback(PanelModel model, long id) : IFeedback
    {
        internal void Update(Action action) => Dispatcher.UIThread.Post(() =>
        {
            if (id == model.generation && model.Busy)
                action();
        });
        public void Report(ProgressInfo info) => Update(() =>
        {
            if (model.Canceling && info.Phase != Phase.Restoring)
                return;
            model.Publish(info);
        });
        public void Traffic(Traffic counts)
        {
            long sampled = Environment.TickCount64;
            Update(() => model.CalculateRate(counts, sampled));
        }
        public async Task<byte[]> EnterPinAsync(CancellationToken token)
        {
            var request = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var subscription = token.Register(() => request.TrySetCanceled(token));
            Update(() =>
            {
                if (model.Canceling || request.Task.IsCompleted)
                {
                    request.TrySetCanceled();
                    return;
                }
                model.pin = request;
                model.Publish(new(Phase.EnterPin));
            });
            try
            {
                return await request.Task.ConfigureAwait(false);
            }
            finally { Update(() => { if (ReferenceEquals(model.pin, request)) model.pin = null; }); }
        }
    }
    private void CalculateRate(Traffic current, long now)
    {
        if (lastTraffic is Traffic old && now > rateAt && old.Received >= 0 && old.Sent >= 0 &&
            current.Received >= old.Received && current.Sent >= old.Sent)
            Rate = new((current.Received - old.Received) * 1000 / (now - rateAt), (current.Sent - old.Sent) * 1000 / (now - rateAt));
        else
            Rate = new(-1, -1);
        lastTraffic = current;
        rateAt = now;
        RatesChanged?.Invoke();
    }
    internal bool Enter(string? text)
    {
        if (!PinAllowed || text == null || text.Length != 6 || !text.All(char.IsAsciiDigit))
            return false;
        byte[] input = Encoding.ASCII.GetBytes(text);
        if (!pin!.TrySetResult(input))
        {
            CryptographicOperations.ZeroMemory(input);
            return false;
        }
        pin = null;
        Publish(new(Phase.PairProof));
        return true;
    }
    internal void Load() => Start(Operation.Load, Phase.Loading, async (_, ct) => await client.RecoverAsync(ct));
    internal void Search() => FindDevices(DiscoveryMode.Nearby);
    internal void ListPaired() => FindDevices(DiscoveryMode.SystemPaired);
    private void FindDevices(DiscoveryMode mode)
    {
        if (Busy || Quitting)
            return;
        Searched = true;
        PairedOnly = mode == DiscoveryMode.SystemPaired;
        phones.Clear();
        Selected = null;
        Start(Operation.Search, PairedOnly ? Phase.ListingPaired : Phase.Searching, async (ui, ct) =>
        {
            void Found(Phone d) => ui.Update(() =>
            {
                phones[d.Address] = d;
                if (Selected?.Address == d.Address)
                    Selected = d;
                Changed?.Invoke();
            });
            var results = await client.SearchAsync(mode, Found, ct);
            foreach (var phone in results)
                Found(phone);
        });
    }
    internal void Select(Phone phone)
    {
        if (phones.TryGetValue(phone.Address, out var actual))
        {
            Selected = actual;
            Changed?.Invoke();
        }
    }
    internal void Pair()
    {
        if (Selected is not Phone target || Busy)
            return;
        Start(Operation.Pair, Phase.OpeningRadio, (ui, ct) => client.PairAsync(target, ui, ct));
    }
    internal void Share(bool automatic = false, bool authorizeAhead = false, bool bluetoothStart = false)
    {
        if (Busy || Quitting || Saved == null)
            return;
        if (!automatic)
            reconnect.RecordManualStart();
        reconnect.RecordAttempt(Environment.TickCount64);
        retry = false;
        StartsWithBluetooth = bluetoothStart;
        JoiningStarted = false;
        lastTraffic = null;
        Rate = new(-1, -1);
        ConnectedAt = 0;
        Start(Operation.Share, Phase.Preflight, (ui, ct) => client.ConnectAsync(automatic, ui, ct, authorizeAhead, bluetoothStart),
            pauseOnStartupFailure: bluetoothStart);
    }
    internal void SetAutomatic(bool enabled)
    {
        if (Busy || Quitting || Saved == null)
            return;
        // A failed write must not resume an automatic connection that the
        // user just stopped. Resume only after reading back the saved setting.
        if (!enabled)
            reconnect.RecordManualStop();
        Start(Operation.Save, Phase.Loading, (_, _) => { client.SetAutomatic(enabled); return Task.CompletedTask; });
    }
    internal void Forget()
    {
        if (Busy || Quitting)
            return;
        reconnect.RecordManualStop();
        Start(Operation.Forget, Phase.Loading, (_, _) => { client.Forget(); return Task.CompletedTask; });
    }
    internal void Recheck()
    {
        if (Live)
            client.Recheck();
    }
    internal void UsePhoneDns()
    {
        if (Live && State.CanUsePhoneDns)
            client.Recheck(true);
    }
    internal void Stop()
    {
        if (!Busy || Canceling)
            return;
        if (Running == Operation.Share)
            reconnect.RecordManualStop();
        Canceling = true;
        active?.Cancel();
        pin?.TrySetCanceled();
        pin = null;
        Changed?.Invoke();
    }
    private void Start(Operation kind, Phase first, Func<Feedback, CancellationToken, Task> body,
        bool pauseOnStartupFailure = false)
    {
        if (Busy || Quitting)
            return;
        active = new CancellationTokenSource();
        Canceling = false;
        Running = kind;
        var ui = new Feedback(this, ++generation);
        Publish(new(first));
        Current = RunAsync(kind, body, ui, active, pauseOnStartupFailure);
    }
    private static Fault ByStage(Phase phase) => phase switch
    {
        Phase.Searching or Phase.ListingPaired => Fault.Discovery,
        Phase.WaitingForInquiry => Fault.RadioBusy,
        Phase.LinkingRadio => Fault.RadioLink,
        Phase.QueryingService or Phase.TargetingService => Fault.Service,
        Phase.OpeningRadio or Phase.OpeningRfcomm or Phase.RadioReady => Fault.RadioOpen,
        Phase.ConfirmPhone or Phase.EnterPin or Phase.PairProof => Fault.PairValidation,
        Phase.VerifyPairing or Phase.Authenticate => Fault.Authentication,
        Phase.QueryGroup or Phase.AskGroup => Fault.GroupInvalid,
        Phase.Joining => Fault.Associate,
        Phase.AuthorizeAhead or Phase.AuthorizeAddress or Phase.Addressing or Phase.WaitingAddress or
            Phase.ApplyAddress or Phase.ConfirmAddress => Fault.AddressSetup,
        Phase.LinkAuthentication => Fault.LinkAuthentication,
        Phase.OpenChannel => Fault.DataChannel,
        Phase.RequestMobile => Fault.MobileConfiguration,
        Phase.AuthorizeRoute => Fault.RouteDenied,
        Phase.ConfigureRoute => Fault.RouteSetup,
        Phase.VerifyInternet => Fault.Https,
        Phase.Online or Phase.LinkOnly => Fault.LinkLost,
        _ => Fault.Internal
    };
    private async Task RunAsync(Operation op, Func<Feedback, CancellationToken, Task> body, Feedback ui,
        CancellationTokenSource cancel, bool pauseOnStartupFailure)
    {
        ProgressInfo end = new(Phase.Ready);
        try
        {
            await Task.Run(async () =>
            {
                try
                {
                    await body(ui, cancel.Token).ConfigureAwait(false);
                }
                finally
                {
                    // A fast worker can finish before the UI thread starts
                    // awaiting it. Drain its posted results at the same priority
                    // before invalidating this generation, even on failure.
                    await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Normal);
                }
            });
            if (op is Operation.Load or Operation.Pair or Operation.Save or Operation.Forget)
            {
                Saved = await Task.Run(client.Saved);
                if (op == Operation.Save)
                    reconnect.RecordManualStart();
                reconnect.SetMode(Saved?.Automatic == true ? AutoConnectMode.Offline : AutoConnectMode.Off);
                offline = retry = false;
                nextPoll = Environment.TickCount64 + 6000;
                if (op is Operation.Load or Operation.Pair or Operation.Forget)
                {
                    phones.Clear();
                    Selected = null;
                    Searched = false;
                    PairedOnly = false;
                }
            }
            if (op == Operation.Share)
                end = new(Phase.Stopped);
        }
        catch (Exception e)
        {
            if (cancel.IsCancellationRequested && e is not ShareException { Fault: Fault.Restore })
                end = new(Phase.Stopped);
            else
            {
                var reason = e switch
                {
                    ShareException error => error.Fault,
                    DllNotFoundException or EntryPointNotFoundException or BadImageFormatException => Fault.NativeUnavailable,
                    EndOfStreamException => Fault.RadioLost,
                    SocketException se when se.SocketErrorCode == SocketError.AccessDenied => Fault.LocalNetwork,
                    _ => ByStage(LastStep)
                };
                end = new(Phase.Failed, reason, (e as ShareException)?.PeerCode, NativeStatus: (e as ShareException)?.NativeStatus,
                    Auth: reason is Fault.Restore or Fault.Keychain ? null : lastAuth,
                    Route: (e as ShareException)?.Route, Channel: (e as ShareException)?.Channel ??
                        (reason is Fault.Restore or Fault.Keychain ? null : lastChannel));
            }
        }
        finally
        {
            ++generation;
            pin?.TrySetCanceled();
            pin = null;
            Canceling = false;
            active = null;
            Previous = Running;
            Running = Operation.None;
            cancel.Dispose();
        }
        if (op == Operation.Share)
        {
            // Offline retries use the default Wi-Fi request. Never let the
            // timer silently switch transports after a failed one-time start.
            // A link which already came up keeps its normal reconnect policy.
            // A completed handshake with no sharing confirmation should
            // not trigger another request on the next offline timer tick.
            bool silent = end is { Fault: Fault.SignalTimeout, Channel: { SilentClose: true, Owner: OwnerCheck.Confirmed } };
            if ((pauseOnStartupFailure || silent) && end.Phase == Phase.Failed && ConnectedAt == 0)
                reconnect.RecordManualStop();
            string? tag = end.Fault switch
            {
                Fault.RadioOpen or Fault.RadioLink or Fault.RadioLinkTimeout or Fault.Service or
                    Fault.ServiceTimeout or Fault.ChannelTimeout or Fault.RadioBusy => "bluetooth",
                Fault.RadioLost => "bluetooth-lost",
                Fault.GroupChanged => "group-unavailable",
                Fault.SignalTimeout when end.Channel?.Firewall is InboundPolicy.BlockAll or InboundPolicy.AppBlocked => "firewall",
                Fault.LinkLost or Fault.GroupClosed or Fault.WifiDetached or Fault.AddressLost => "wifi-direct-lost",
                Fault.GroupTimeout => "interface-timeout",
                Fault.NetworkMissing => "phone-join",
                Fault.ChannelOpenTimeout or Fault.SignalTimeout or Fault.UserTimeout or
                    Fault.MobileTimeout or Fault.RouteTimeout => "mobile-timeout",
                Fault.AuthenticationTimeout => "AuthenticationDeadline",
                Fault.MobileDeclined => "mobile-rejected",
                Fault.DataChannel => "data-channel",
                Fault.None => null,
                _ => "trust"
            };
            long now = Environment.TickCount64;
            int? after = reconnect.RecordSessionEnd(tag, false, end.Phase == Phase.Stopped, now);
            retry = after.HasValue;
            nextPoll = now + Math.Max(3000, after ?? 10000);
        }
        Publish(end);
    }
    // A wake or a fresh offline transition can trigger one attempt. There are
    // at most two transient retries. A manual stop pauses further attempts.
    internal async Task TickAsync()
    {
        var now = DateTimeOffset.UtcNow;
        bool wake = (now - lastTick).TotalSeconds > 20;
        lastTick = now;
        if (wake && Live)
            client.Recheck();
        if (wake)
        {
            offline = false;
            nextPoll = Environment.TickCount64 + 6000;
        }
        if (Busy || polling || Quitting || Modal || Environment.TickCount64 < nextPoll ||
            !reconnect.CanAutoConnect(Saved?.Automatic == true, true, Busy, Environment.TickCount64))
            return;
        nextPoll = Environment.TickCount64 + 12000;
        polling = true;
        long id = generation;
        try
        {
            using var check = new CancellationTokenSource(TimeSpan.FromSeconds(9));
            bool idle = await Task.Run(() => client.OfflineAsync(check.Token));
            if (id != generation || Busy || Quitting || Modal)
                return;
            bool attempt = idle && (!offline || retry);
            offline = idle;
            if (attempt)
                Share(true);
        }
        catch (OperationCanceledException) { }
        finally { polling = false; }
    }
}
