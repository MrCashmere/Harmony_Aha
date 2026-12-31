using System.Text.Json.Serialization;
using HwCommShare.Independent;

namespace CommShare.Mac;

[JsonConverter(typeof(JsonStringEnumConverter<ChannelStep>))]
internal enum ChannelStep
{
    Endpoint, Connect, InitialReply, Signal, Capability, Modem, Availability, Activation, User, Configuration, Route
}

[JsonConverter(typeof(JsonStringEnumConverter<ChannelPath>))]
internal enum ChannelPath { None, Bluetooth, Wifi, Both }

[JsonConverter(typeof(JsonStringEnumConverter<OwnerCheck>))]
internal enum OwnerCheck { None, Waiting, Confirmed, NoAddress, NoReply, Changed }

[JsonConverter(typeof(JsonStringEnumConverter<IncomingOpen>))]
internal enum IncomingOpen { None, Tcp, UnsupportedTcp, UnsupportedBluetooth }

[JsonConverter(typeof(JsonStringEnumConverter<ListenerWait>))]
internal enum ListenerWait { None, Ready, Expired }

[JsonConverter(typeof(JsonStringEnumConverter<RefusalSource>))]
internal enum RefusalSource { DirectOpen, BluetoothOpen, Initial, Activation, Route }

// Only enumerated steps, elapsed time and presence flags may leave the session.
// Do not include device addresses, listener ports, session names or data-call fields.
internal readonly record struct ChannelDetails(ChannelStep Step, long ElapsedMs = 0,
    ChannelPath Reuse = ChannelPath.None, ChannelPath Endpoint = ChannelPath.None,
    IncomingOpen Incoming = IncomingOpen.None, ChannelPath Signal = ChannelPath.None, ChannelPath User = ChannelPath.None,
    bool InitialAccepted = false, bool InitialClosed = false, bool? MobileReady = null, bool ConfigurationReceived = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] RefusalSource? Refusal = null,
    bool InitialDataReceived = false, bool ReusedEndpoint = false,
    ChannelPath Initial = ChannelPath.Wifi, bool BluetoothInner = false, bool BluetoothAdvertised = false,
    bool WifiMacChanged = false, ChannelPath GroupRequest = ChannelPath.None, bool GroupMismatch = false,
    OwnerCheck Owner = OwnerCheck.None, InboundPolicy Firewall = InboundPolicy.Unchecked,
    bool EndpointReuseAdvertised = false, ListenerWait EarlyCallback = ListenerWait.None,
    bool AssociatedClientSelected = false, long? InitialLifetimeMs = null)
{
    internal bool SilentClose => Step == ChannelStep.Signal && InitialClosed && !InitialAccepted && !InitialDataReceived &&
        Incoming == IncomingOpen.None && Signal == ChannelPath.None && Refusal == null;
}

internal sealed class ChannelProgress(IFeedback ui, bool bluetoothStart = false, bool bluetoothAdvertised = false,
    bool wifiMacChanged = false)
{
    // A macOS firewall prompt or a transport switch may outlive the original
    // five-second grace. The first close must not restart the total budget.
    internal static readonly TimeSpan SignalLimit = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan AfterClose = TimeSpan.FromSeconds(25);
    private readonly object gate = new();
    private readonly long start = Environment.TickCount64;
    private long? openedAt;
    private ChannelDetails current = new(ChannelStep.Endpoint, Initial: bluetoothStart ? ChannelPath.Bluetooth : ChannelPath.Wifi,
        BluetoothAdvertised: bluetoothAdvertised, WifiMacChanged: wifiMacChanged);
    private bool stopped;
    private ChannelDetails Snapshot => current with { ElapsedMs = Environment.TickCount64 - start };

    internal void Start()
    {
        lock (gate)
            ui.Report(new(Phase.OpenChannel, Channel: Snapshot));
    }

    internal void StationJoined(bool changed)
    {
        lock (gate) current = current with { WifiMacChanged = changed };
    }

    private static ChannelPath Include(ChannelPath first, ChannelPath next) =>
        first == ChannelPath.None || first == next ? next : ChannelPath.Both;

    internal void Record(SharingEvent change)
    {
        lock (gate)
        {
            if (stopped)
                return;
            if (change == SharingEvent.ActivationAccepted)
                ui.Trace?.Invoke(LinkEvent.ActivationApproved);
            if (change == SharingEvent.InitialVerified)
                openedAt ??= Environment.TickCount64;
            ChannelDetails Advance(ChannelStep step) => step > current.Step ? current with { Step = step } : current;
            var next = change switch
            {
                SharingEvent.ReuseAdvertised => current with { EndpointReuseAdvertised = true },
                SharingEvent.EarlyCallback => current with { EarlyCallback = ListenerWait.Ready },
                SharingEvent.EarlyCallbackExpired => current with { EarlyCallback = ListenerWait.Expired },
                SharingEvent.AssociatedClientSelected => current with { AssociatedClientSelected = true },
                SharingEvent.EndpointAgreed => Advance(ChannelStep.Connect),
                SharingEvent.InitialConnected => Advance(ChannelStep.InitialReply),
                SharingEvent.InitialVerified => Advance(ChannelStep.Signal),
                SharingEvent.InitialData => current with { InitialDataReceived = true },
                SharingEvent.InitialAccepted => current with { InitialAccepted = true, InitialDataReceived = true },
                SharingEvent.InitialClosed when !current.InitialClosed => current with
                    { InitialClosed = true, InitialLifetimeMs = Environment.TickCount64 - openedAt },
                SharingEvent.BluetoothInner => current with { BluetoothInner = true },
                SharingEvent.BluetoothGroup => current with { GroupRequest = Include(current.GroupRequest, ChannelPath.Bluetooth) },
                SharingEvent.WifiGroup => current with { GroupRequest = Include(current.GroupRequest, ChannelPath.Wifi) },
                SharingEvent.GroupMismatch => current with { GroupMismatch = true },
                SharingEvent.CheckingOwner => current with { Owner = OwnerCheck.Waiting },
                SharingEvent.OwnerConfirmed when current.Owner != OwnerCheck.Changed => current with { Owner = OwnerCheck.Confirmed },
                SharingEvent.OwnerNoAddress when current.Owner is OwnerCheck.Waiting or OwnerCheck.NoReply =>
                    current with { Owner = OwnerCheck.NoAddress },
                SharingEvent.OwnerNoReply when current.Owner == OwnerCheck.Waiting => current with { Owner = OwnerCheck.NoReply },
                SharingEvent.OwnerChanged => current with { Owner = OwnerCheck.Changed },
                SharingEvent.EndpointReused => current with { ReusedEndpoint = true },
                SharingEvent.WifiReuse => current with { Reuse = Include(current.Reuse, ChannelPath.Wifi) },
                SharingEvent.BluetoothReuse => current with { Reuse = Include(current.Reuse, ChannelPath.Bluetooth) },
                SharingEvent.WifiEndpoint => current with { Endpoint = Include(current.Endpoint, ChannelPath.Wifi) },
                SharingEvent.BluetoothEndpoint => current with { Endpoint = Include(current.Endpoint, ChannelPath.Bluetooth) },
                SharingEvent.IncomingTcp when current.Incoming == IncomingOpen.None => current with { Incoming = IncomingOpen.Tcp },
                SharingEvent.UnsupportedDirect when current.Incoming is IncomingOpen.None or IncomingOpen.Tcp => current with { Incoming = IncomingOpen.UnsupportedTcp },
                SharingEvent.UnsupportedProxy when current.Incoming is IncomingOpen.None or IncomingOpen.Tcp => current with { Incoming = IncomingOpen.UnsupportedBluetooth },
                SharingEvent.SignalTcp or SharingEvent.SignalBluetooth => Advance(ChannelStep.Capability) with
                    { Signal = change == SharingEvent.SignalTcp ? ChannelPath.Wifi : ChannelPath.Bluetooth },
                SharingEvent.Capability => Advance(ChannelStep.Modem),
                SharingEvent.ModemReady => Advance(ChannelStep.Availability),
                SharingEvent.MobileAvailable or SharingEvent.MobileUnavailable =>
                    current with { MobileReady = change == SharingEvent.MobileAvailable },
                SharingEvent.ActivationSent => Advance(ChannelStep.Activation),
                SharingEvent.ActivationAccepted => Advance(ChannelStep.User),
                SharingEvent.ConfigurationReceived => current with { ConfigurationReceived = true },
                SharingEvent.UserTcp or SharingEvent.UserBluetooth => Advance(ChannelStep.Configuration) with
                    { User = change == SharingEvent.UserTcp ? ChannelPath.Wifi : ChannelPath.Bluetooth },
                _ => current
            };
            if (current == next)
                return;
            current = next;
            // Once the user application is admitted, CellularSession owns
            // presentation. A late EOF on the initial stream must not overwrite it.
            if (current.Step < ChannelStep.Configuration)
                ui.Report(new(Phase.OpenChannel, Channel: Snapshot));
        }
    }

    internal void Mobile(Phase phase)
    {
        lock (gate)
        {
            if (stopped)
                return;
            current = current with { Step = phase == Phase.RequestMobile ? ChannelStep.Configuration : ChannelStep.Route };
            ui.Report(new(phase, Channel: Snapshot));
        }
    }

    internal ShareException Failure(Fault fault, int? result = null, RefusalSource? refusal = null)
    {
        lock (gate)
        {
            stopped = true;
            if (fault is Fault.DataChannel or Fault.LinkLost && current.Owner == OwnerCheck.Changed)
                fault = Fault.GroupChanged;
            if (fault == Fault.MobileConfiguration)
                current = current with { Step = ChannelStep.Configuration };
            return new(fault, result, channel: Snapshot with { Refusal = refusal });
        }
    }

    internal ShareException Timeout()
    {
        lock (gate)
        {
            stopped = true;
            var fault = current.Owner == OwnerCheck.Changed ? Fault.GroupChanged : current.Step switch
            {
                <= ChannelStep.InitialReply => Fault.ChannelOpenTimeout,
                ChannelStep.Signal when current.Incoming is IncomingOpen.UnsupportedBluetooth or IncomingOpen.UnsupportedTcp =>
                    Fault.SignalProfile,
                ChannelStep.Signal => Fault.SignalTimeout,
                ChannelStep.Availability when current.MobileReady == false => Fault.MobileUnavailable,
                ChannelStep.User => Fault.UserTimeout,
                ChannelStep.Route => Fault.RouteTimeout,
                _ => Fault.MobileTimeout
            };
            return new(fault, channel: Snapshot);
        }
    }
}
