using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using HwCommShare.Independent;

namespace CommShare.Mac;

internal interface ITrustProtocol
{
    Task<IndependentBinding> PairAsync(IRfcommTransport transport, LocalIdentity identity, IFeedback ui, CancellationToken token);
    Task VerifyAsync(IRfcommTransport transport, PairProfile profile,
        Func<AuthenticatedSessionContext, CancellationToken, Task>? next, CancellationToken token, IFeedback? feedback = null,
        ClientAdvertisement? client = null);
}
internal sealed class PairedProtocol : ITrustProtocol
{
    public async Task<IndependentBinding> PairAsync(IRfcommTransport transport, LocalIdentity identity, IFeedback ui, CancellationToken token)
    {
        void Stage(string stage)
        {
            Phase? phase = stage switch
            {
                "ProxyHandshakePending" or "PinNegotiationPending" or "PhoneConfirmationPending" or "RenewalConfirmationPending" => Phase.ConfirmPhone,
                "WaitingForPin" => Phase.EnterPin,
                "GroupChannelHandshakePending" or "PakeServerResponsePending" or "PakeServerProofPending" or
                "BindingSignaturePending" or "PhoneTrustPending" => Phase.PairProof,
                _ => null
            };
            if (phase.HasValue)
                ui.Report(new(phase.Value));
        }
        async Task<byte[]> Ask(CancellationToken ct)
        {
            using var pinDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            pinDeadline.CancelAfter(TimeSpan.FromSeconds(100));
            byte[] pin = await ui.EnterPinAsync(pinDeadline.Token);
            if (pin.Length == 6 && pin.All(x => x is >= 48 and <= 57))
                return pin;
            CryptographicOperations.ZeroMemory(pin);
            throw new ShareException(Fault.PairValidation);
        }
        try
        {
            return await DeviceManagerPairing.RunAsync(transport, identity, Ask, Stage, token);
        }
        catch (PairingDeclinedException e)
        {
            throw new ShareException(e.Stage switch
            {
                "PhoneConfirmationRejectedOrMismatched" or "ProxyRejected" => Fault.PairRefused,
                "UnsupportedAuthenticationVersion" or "UnsupportedPinNegotiationResponse" => Fault.AdditionalProof,
                _ => Fault.PairValidation
            }, e.PeerCode);
        }
        catch (TimeoutException) { throw new ShareException(Fault.PairExpired); }
        catch (Exception e) when (e is CryptographicException or InvalidDataException or JsonException or KeyNotFoundException or FormatException)
        {
            throw new ShareException(Fault.PairValidation);
        }
    }

    public async Task VerifyAsync(IRfcommTransport transport, PairProfile profile,
        Func<AuthenticatedSessionContext, CancellationToken, Task>? next, CancellationToken token, IFeedback? feedback = null,
        ClientAdvertisement? client = null)
    {
        bool continued = false;
        async Task Continue(AuthenticatedSessionContext context, CancellationToken ct)
        {
            continued = true;
            await next!(context, ct);
        }
        try
        {
            var phase = next == null ? Phase.VerifyPairing : Phase.Authenticate;
            bool verified = await IndependentAuthentication.RunAsync(transport, profile.Identity, profile.Binding, token,
                next == null ? null : Continue, details => feedback?.Report(new(phase, Auth: details)), client);
            token.ThrowIfCancellationRequested();
            if (!verified || next != null && !continued)
                throw new ShareException(Fault.Authentication);
        }
        catch (TimeoutException) when (!continued) { throw new ShareException(Fault.AuthenticationTimeout); }
        catch (NotSupportedException) when (!continued) { throw new ShareException(Fault.AuthRuntime); }
        catch (Exception e) when (!continued && e is InvalidDataException or CryptographicException or JsonException or KeyNotFoundException or FormatException or InvalidOperationException)
        {
            throw new ShareException(Fault.Authentication);
        }
    }
}
internal sealed record SavedPhone(Phone Device, bool Automatic);
internal interface IMobileClient
{
    Task RecoverAsync(CancellationToken token);
    SavedPhone? Saved();
    Task<IReadOnlyList<Phone>> SearchAsync(DiscoveryMode mode, Action<Phone> found, CancellationToken token);
    Task PairAsync(Phone device, IFeedback ui, CancellationToken token);
    Task ConnectAsync(bool automatic, IFeedback ui, CancellationToken token, bool authorizeAhead = false, bool bluetoothStart = false);
    Task<bool> OfflineAsync(CancellationToken token);
    void SetAutomatic(bool enabled);
    void Forget();
    void Recheck(bool phoneDns = false);
}
internal sealed class MobileClient(Registry registry, IRadio radio, ITrustProtocol protocol,
    IStationPlatform platform, InternetCheck check, int uid, int settleMs = 1300,
    Func<CancellationToken, Task<InboundPolicy>>? readInboundPolicy = null, bool phoneNegotiates = true) : IMobileClient
{
    private readonly StationManager stations = new(platform, registry);
    private CellularSession? live;
    internal static MobileClient Create() => new(new(new Keychain()), new Bluetooth(), new PairedProtocol(),
        new MacStation(), new(new DirectInternet()), checked((int)Darwin.geteuid()));
    public Task RecoverAsync(CancellationToken token) => stations.RecoverAsync(token);
    public SavedPhone? Saved()
    {
        using var profile = registry.ReadProfile();
        return profile == null ? null : new(profile.Device, profile.Automatic);
    }
    public void SetAutomatic(bool enabled)
    {
        using var profile = registry.ReadProfile() ?? throw new ShareException(Fault.BadProfile);
        registry.SaveProfile(profile with
        {
            Automatic = enabled
        });
    }
    public void Forget() => registry.Forget();
    public Task<IReadOnlyList<Phone>> SearchAsync(DiscoveryMode mode, Action<Phone> found, CancellationToken token) => radio.DiscoverAsync(mode, found, token);
    public void Recheck(bool phoneDns = false) => Volatile.Read(ref live)?.Recheck(phoneDns);
    public async Task PairAsync(Phone device, IFeedback ui, CancellationToken token)
    {
        if (Phone.Normalize(device.Address) != device.Address)
            throw new ShareException(Fault.BadProfile);
        var identity = new LocalIdentity(1, Convert.ToHexString(RandomNumberGenerator.GetBytes(32)), Guid.NewGuid().ToString("D"), DateTimeOffset.UtcNow);
        ui.Report(new(Phase.OpeningRadio));
        IndependentBinding bound;
        using (var pairing = await radio.ConnectAsync(device, token, ui))
            bound = await protocol.PairAsync(pairing, identity, ui, token);
        using var candidate = new PairProfile(device, identity, bound);
        candidate.Validate();
        ui.Report(new(Phase.VerifyPairing));
        await Task.Delay(settleMs, token);
        // A PIN exchange alone never promotes a candidate to saved credentials.
        using var verification = await radio.ConnectAsync(device, token, ui);
        ui.Report(new(Phase.VerifyPairing));
        await protocol.VerifyAsync(verification, candidate, null, token, ui);
        token.ThrowIfCancellationRequested();
        registry.SaveProfile(candidate);
    }
    private async Task RequireIdle(CancellationToken token)
    {
        if (platform.Snapshot().Associated || await platform.RouteAsync(null, token, RouteTarget.Default) != null ||
            platform.SourceTo(IPAddress.Parse("1.1.1.1")) != null)
            throw new ShareException(Fault.AutomaticSuspended);
    }
    public async Task<bool> OfflineAsync(CancellationToken token)
    {
        try
        {
            await RequireIdle(token);
            await platform.WaitAsync(2000, token);
            await RequireIdle(token);
            return true;
        }
        catch (Exception e) when (e is not OperationCanceledException) { return false; }
    }
    public async Task ConnectAsync(bool automatic, IFeedback ui, CancellationToken token, bool authorizeAhead = false, bool bluetoothStart = false)
    {
        try
        {
            await ConnectCoreAsync(automatic, ui, token, authorizeAhead, bluetoothStart);
        }
        catch (ShareException error) when (error.Fault == Fault.SignalTimeout &&
            error.Channel is { Incoming: IncomingOpen.None } channel)
        {
            // Finish network restoration and release the radio, authorization
            // and pairing material before starting the optional lookup.
            var policy = await (readInboundPolicy ?? MacInboundPolicy.CurrentAsync)(token);
            throw new ShareException(error.Fault, channel: channel with { Firewall = policy });
        }
    }

    private async Task ConnectCoreAsync(bool automatic, IFeedback ui, CancellationToken token, bool authorizeAhead, bool bluetoothStart)
    {
        using var profile = registry.ReadProfile() ?? throw new ShareException(Fault.BadProfile);
        ui.Report(new(Phase.Preflight));
        if (automatic && (!profile.Automatic || authorizeAhead || bluetoothStart))
            throw new ShareException(Fault.AutomaticSuspended);
        if (automatic)
            await RequireIdle(token);
        await stations.RecoverAsync(token);
        var station = await stations.PrepareAsync(automatic, token);
        // Manual opt-in only. Ask before even opening Bluetooth, so entering
        // the administrator password cannot consume the phone's join window.
        if (authorizeAhead)
            ui.Report(new(Phase.AuthorizeAhead));
        await using var early = authorizeAhead ? await platform.RequestChangeAsync(station.Name, null, token) : null;
        token.ThrowIfCancellationRequested();
        if (early != null)
            await stations.ConfirmOriginalAsync(station, token);
        ui.Report(new(Phase.OpeningRadio));
        using var connection = await radio.ConnectAsync(profile.Device, token, ui);
        // The radio may have taken long enough for the user to change Wi-Fi.
        // Never introduce a stale interface to the paired phone.
        await stations.ConfirmOriginalAsync(station, token);
        ui.Report(new(Phase.Authenticate));
        using var cell = new CellularSession(check, ui, checkPhoneDns: !automatic);
        Volatile.Write(ref live, cell);
        ShareException? cleanup = null;
        try
        {
            await protocol.VerifyAsync(connection, profile, async (context, ct) =>
            {
                var group = new PhoneGroup(context, ui, bluetoothStart && phoneNegotiates ? uid : null);
                int frequency = station.Frequency > 5885 ? 0 : station.Frequency;
                await group.RunAsync(station.Mac, frequency, async (offer, inbox, life) =>
                {
                    if (automatic)
                        await RequireIdle(life);
                    try
                    {
                        await stations.UseAsync(station, offer, automatic, ui, (link, active) =>
                            new LinkSession(uid, cell, ui, group, bluetoothStart).RunAsync(profile, context, inbox, link, active), life, early);
                    }
                    catch (ShareException error) when (error.Fault == Fault.Restore) { cleanup = error; throw; }
                }, ct);
            }, token, ui, new(station.Mac, EndpointReuse: !bluetoothStart));
        }
        finally
        {
            Interlocked.Exchange(ref live, null);
            if (cleanup != null)
                throw cleanup;
        }
    }
}
