using System.Security.Cryptography;
using Android.Content;
using HwCommShare.Independent;

namespace CommShare.Receiver;

internal enum Mode { Offline, Inspect, Pair, Verify, Share }

internal sealed record Snapshot(string Stage, bool Busy = false, bool Error = false, int? Code = null,
    ulong Sent = 0, ulong Received = 0);

/// <summary>One user-initiated operation shared by the activity and foreground service in the same process.</summary>
internal sealed class Session(Mode mode, string peer, bool fiveGhz)
{
    private static readonly object Sync = new();
    private static Session? current;
    private static Snapshot state = new("idle");
    internal static event Action? Changed;
    internal static Snapshot State { get { lock (Sync) return state; } }
    internal static Session? Current { get { lock (Sync) return current; } }

    private readonly CancellationTokenSource stop = new();
    private TaskCompletionSource<byte[]>? prompt;
    private int started;

    internal static void ResetIdle()
    {
        lock (Sync)
            if (current == null) state = new("idle");
    }

    internal static void Launch(Context context, Mode mode, string peer, bool fiveGhz)
    {
        var job = new Session(mode, peer, fiveGhz);
        lock (Sync)
        {
            if (current != null) return;
            current = job;
            state = new("starting", true);
        }
        Changed?.Invoke();
        if (mode == Mode.Offline)
        {
            _ = Task.Run(job.TestOffline);
            return;
        }
        try
        {
            using var intent = new Intent(context, typeof(SharingService));
            context.StartForegroundService(intent);
        }
        catch (Exception) { job.Finish(new("service", Error:true)); }
    }

    private void TestOffline()
    {
        // Independent of the selected device. No root, phone, VPN or radio access.
        string stage = "offline-crypto";
        try
        {
            Publish(stage);
            CapabilityNegotiation.SelfTest();
            byte[] key = RandomNumberGenerator.GetBytes(32);
            byte[] data = "CommShare local test"u8.ToArray();
            try
            {
                var packet = SoftBusSessionCipher.Encrypt(key, 7, data);
                if (!data.AsSpan().SequenceEqual(SoftBusSessionCipher.Decrypt(key, 7, packet)))
                    throw new CryptographicException();
            }
            finally { CryptographicOperations.ZeroMemory(key); }
            stop.Token.ThrowIfCancellationRequested();
            stage = "offline-keystore";
            Publish(stage);
            var vault = new KeyVault("offline-self-test");
            try
            {
                if (!data.AsSpan().SequenceEqual(vault.Open(vault.Seal(data)))) throw new CryptographicException();
            }
            finally { vault.Delete(); }
            stop.Token.ThrowIfCancellationRequested();
            stage = "offline-native";
            Publish(stage);
            int code = Tunnel.CSCheck();
            stop.Token.ThrowIfCancellationRequested();
            Finish(code == 0 ? new("offline-ok") : new(stage, Error:true, Code:code));
        }
        catch (Exception) when (stop.IsCancellationRequested) { Finish(new("stopped")); }
        catch (Exception) { Finish(new(stage, Error:true)); }
    }

    internal void Stop()
    {
        if (!stop.IsCancellationRequested)
        {
            Publish("stopping");
            stop.Cancel();
        }
    }

    internal bool Submit(byte[] pin)
    {
        lock (Sync)
        {
            if (current == this && state.Stage == "pin" && prompt?.TrySetResult(pin) == true) return true;
        }
        CryptographicOperations.ZeroMemory(pin);
        return false;
    }

    private async Task<byte[]> GetPinAsync(CancellationToken ct)
    {
        var ask = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (Sync) prompt = ask;
        using var reg = ct.Register(() => ask.TrySetCanceled(ct));
        Publish("pin");
        try { return await ask.Task; }
        finally { lock (Sync) prompt = null; }
    }

    private void Publish(string stage, ulong sent = 0, ulong received = 0)
    {
        lock (Sync)
        {
            if (current != this || stop.IsCancellationRequested) return;
            state = new(stage, true, Sent:sent, Received:received);
        }
        Changed?.Invoke();
    }

    internal void Finish(Snapshot final)
    {
        lock (Sync)
        {
            if (current != this) return;
            current = null;
            state = final;
        }
        Changed?.Invoke();
    }

    internal static Profile ProfileFor(Context c, string mac) =>
        new(c.NoBackupFilesDir!.AbsolutePath, mac, new KeyVault(mac));

    internal bool Begin() => Interlocked.Exchange(ref started, 1) == 0;

    internal async Task<Snapshot> RunAsync(SharingService service)
    {
        try
        {
            var ct = stop.Token;
            ct.ThrowIfCancellationRequested();
            if (mode == Mode.Pair)
            {
                Publish("bluetooth");
                using var br = await Radio.ConnectAsync(service, peer, ct);
                var result = await ProfileFor(service, peer).PairAsync(br, new PairingUi(stage =>
                {
                    if (stage == "WaitingForPin") return;
                    Publish(stage switch
                    {
                        "PinNegotiationPending" or "PhoneConfirmationPending" or "RenewalConfirmationPending" => "confirm",
                        "ProxyHandshakePending" => "softbus",
                        _ => "pairing"
                    });
                }, GetPinAsync), ct);
                return result == "BoundLocally" ? new("paired") : new(result, Error:true);
            }
            await RunGroupAsync(service, ct);
            ct.ThrowIfCancellationRequested();
            return new(mode == Mode.Inspect ? "inspected" : "verified");
        }
        catch (ShareError e) when (e.Code is "group-cleanup" or "module-cleanup" or "tun-cleanup")
        {
            return new(e.Code, Error:true);
        }
        catch (Exception) when (stop.IsCancellationRequested) { return new("stopped"); }
        catch (ShareError e) { return new(e.Code, Error:true, Code:e.PhoneCode); }
        catch (Java.Lang.SecurityException) { return new("permission", Error:true); }
        catch (TimeoutException) { return new("timeout", Error:true); }
        catch (CryptographicException) { return new("keystore", Error:true); }
        catch (Java.Security.GeneralSecurityException) { return new("keystore", Error:true); }
        catch (Exception)
        {
            // Do not forward exception messages, protocol contents or peer identifiers to logcat or UI.
            return new("failed-" + State.Stage, Error:true);
        }
    }

    private async Task RunGroupAsync(SharingService service, CancellationToken ct)
    {
        int uid = Android.OS.Process.MyUid();
        Publish("root");
        await using var owner = new GroupOwner(service);
        // Routes must be released while the owned interface still exists.
        await using var lease = await RootLease.OpenAsync(ct);
        Publish("group");
        GroupInfo group = await owner.CreateAsync(fiveGhz, ct);
        Publish("link-check");
        var link = await lease.AcquireAsync(uid, group, () => owner.Alive, ct);
        await lease.CheckAsync(ct);
        if (mode == Mode.Inspect) return;

        using var running = CancellationTokenSource.CreateLinkedTokenSource(ct);
        async Task WatchAsync()
        {
            while (true)
            {
                await Task.Delay(5000, running.Token);
                await lease.CheckAsync(running.Token);
                await owner.ValidateAsync(running.Token);
            }
        }
        async Task ConnectAsync()
        {
            Publish("bluetooth");
            using var radio = await Radio.ConnectAsync(service, peer, running.Token);
            var sharing = new SharingSession(link, uid, stage => Publish(stage), async (path, token) =>
            {
                Publish("route");
                await lease.ActivateAsync(path, token);
                Publish("check");
                await Tunnel.VerifyAsync(path, token);
                if (mode != Mode.Share) return;
                Publish("vpn");
                await Tunnel.RunAsync(service, path, (outbound, inbound) => Publish("online", outbound, inbound), token);
            });
            await sharing.RunAsync(ProfileFor(service, peer), radio, running.Token);
        }
        var monitor = WatchAsync();
        var main = ConnectAsync();
        try { await await Task.WhenAny(main, monitor); }
        finally
        {
            running.Cancel();
            try { await Task.WhenAll(main, monitor); }
            catch (Exception) when (running.IsCancellationRequested)
            {
                if (main.Exception?.GetBaseException() is ShareError { Code: "tun-cleanup" } error)
                    throw error;
            }
        }
    }
}
