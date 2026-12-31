using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;

namespace CommShare.Mac;

internal readonly record struct CommandResult(int ExitCode, string Output, string Error = "")
{
    public override string ToString() => nameof(CommandResult);
}
internal static class MacTool
{
    // Arguments are not interpolated into command lines. osascript gets a
    // separate fixed script on stdin. Never return stderr to diagnostics.
    internal static async Task<CommandResult> RunAsync(string executable, string[] args,
        CancellationToken token, string? stdin = null, int timeoutSeconds = 7, bool captureError = false)
    {
        token.ThrowIfCancellationRequested();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        if (timeoutSeconds > 0)
            limit.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = stdin != null,
            StandardOutputEncoding = Encoding.UTF8,
            WorkingDirectory = "/"
        };
        start.Environment["LC_ALL"] = "C";
        foreach (var item in args)
            start.ArgumentList.Add(item);
        using var process = Process.Start(start) ?? throw new ShareException(Fault.NativeUnavailable);
        var output = process.StandardOutput.ReadToEndAsync(limit.Token);
        async Task<string> ReadErrorAsync()
        {
            if (captureError)
                return await process.StandardError.ReadToEndAsync(limit.Token);
            await process.StandardError.BaseStream.CopyToAsync(Stream.Null, limit.Token);
            return "";
        }
        var errors = ReadErrorAsync();
        try
        {
            if (stdin != null)
            {
                await process.StandardInput.WriteAsync(stdin.AsMemory(), limit.Token);
                process.StandardInput.Close();
            }
            await process.WaitForExitAsync(limit.Token);
            return new(process.ExitCode, await output, await errors);
        }
        catch
        {
            try
            {
                if (!process.HasExited)
                    process.Kill();
            }
            catch { }
            try
            {
                await Task.WhenAll(output, errors);
            }
            catch { }
            if (limit.IsCancellationRequested && !token.IsCancellationRequested)
                throw new TimeoutException();
            throw;
        }
    }
}
internal sealed class MacStation : IStationPlatform
{
    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct NativeStation
    {
        public int Power, Associated, Frequency, Index;
        public fixed byte Name[32], Mac[18], Bssid[18], Ssid[33];
    }
    [DllImport(Darwin.Lib)] private static extern int cs_bridge_size();
    internal static bool BridgeAvailable() => cs_bridge_size() == Marshal.SizeOf<NativeStation>();
    [DllImport(Darwin.Lib)] internal static extern int cs_login(int enabled);
    [DllImport(Darwin.Lib)] private static extern int cs_wifi_info(out NativeStation info);
    [DllImport(Darwin.Lib, CharSet = CharSet.Ansi)]
    private static extern int cs_wifi_join(
        string iface, string previous, string oldBssid, string ssid, string bssid, int frequency, string password, IntPtr cancelled);
    [DllImport(Darwin.Lib, CharSet = CharSet.Ansi)] private static extern int cs_wifi_leave(string iface, string ssid, string bssid);
    public Task AuthorizeAsync(bool prompt, CancellationToken token) => Darwin.AuthorizeAsync(false, token, prompt);
    public unsafe Station Snapshot()
    {
        if (cs_wifi_info(out var info) != 0)
            throw new ShareException(Fault.WifiIdentity);
        static string Read(byte* s) => Marshal.PtrToStringUTF8((IntPtr)s) ?? "";
        return new(Read(info.Name), info.Index, Read(info.Mac).ToLowerInvariant(), info.Power != 0, info.Associated != 0,
            Read(info.Ssid), Read(info.Bssid).ToLowerInvariant(), info.Frequency);
    }
    private static int Join(Station original, Offer offer, CancellationToken token)
    {
        var flag = Marshal.AllocHGlobal(sizeof(int));
        try
        {
            Marshal.WriteInt32(flag, 0);
            using var registration = token.Register(() => Marshal.WriteInt32(flag, 1));
            token.ThrowIfCancellationRequested();
            return cs_wifi_join(original.Name, original.Ssid, original.Bssid, offer.Ssid, offer.Bssid, offer.Frequency, offer.Password, flag);
        }
        finally { Marshal.FreeHGlobal(flag); }
    }
    public async Task AssociateAsync(Station original, Offer offer, CancellationToken token)
    {
        // CoreWLAN methods are blocking. Await the actual completion even on
        // cancellation, so an in-flight associate cannot undo our restoration.
        for (int attempt = 0; attempt < 3; attempt++)
        {
            token.ThrowIfCancellationRequested();
            int status = await Task.Run(() => Join(original, offer, token), token);
            token.ThrowIfCancellationRequested();
            if (status == 0 || status == 7 && Snapshot().Is(original.Name, offer.Ssid, offer.Bssid))
                return;
            if (status is 2 or 3 && attempt < 2)
            {
                await Task.Delay(850, token);
                continue;
            }
            throw new ShareException(status switch
            {
                1 => Fault.WifiOff,
                2 => Fault.Scan,
                3 => Fault.NetworkMissing,
                4 => Fault.NetworkMismatch,
                5 => Fault.WrongNetwork,
                7 => Fault.Associate,
                _ => Fault.NativeUnavailable
            });
        }
    }
    public void Leave(StationRecovery record)
    {
        int result = cs_wifi_leave(record.Iface, record.Target, record.Bssid);
        if (result != 0 && result != 5)
            throw new ShareException(Fault.Restore);
    }
    public async Task RejoinAsync(StationRecovery record, CancellationToken token)
    {
        record.Validate();
        // Give Auto-Join priority. Supply no secrets; macOS knows previously
        // saved networks and handles their authentication.
        await Task.Delay(700, token);
        var radio = Snapshot();
        if (radio.Associated || radio.Name != record.Iface || !radio.Powered)
            return;
        if (record.Original.Length == 0 || record.Original[0] == '-')
            throw new ShareException(Fault.Restore);
        await MacTool.RunAsync("/usr/sbin/networksetup", ["-setairportnetwork", record.Iface, record.Original], token, timeoutSeconds: 12);
    }
    private static NetworkInterface? Find(string name) => NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(x => x.Name == name);
    public IReadOnlyList<IPAddress> Assigned(string name) => Find(name)?.GetIPProperties().UnicastAddresses
        .Where(x => x.Address.AddressFamily == AddressFamily.InterNetwork).Select(x => x.Address).ToArray() ?? [];
    public bool SubnetInUseElsewhere(string name, IPAddress target) =>
        NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.Name != name && n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .Any(a => WifiFacts.SameSubnet(a.Address, target));

    public Traffic Counters(string name)
    {
        try
        {
            var stats = Find(name)?.GetIPStatistics();
            if (stats != null)
                return new(stats.BytesReceived, stats.BytesSent);
        }
        catch (Exception e) when (e is NetworkInformationException or PlatformNotSupportedException) { }
        return new(-1, -1);
    }
    public IPAddress? SourceTo(IPAddress destination)
    {
        try
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            socket.Connect(destination, 53); // no datagrams
            return (socket.LocalEndPoint as IPEndPoint)?.Address;
        }
        catch (SocketException) { return null; }
    }
    public Task<PathInfo?> RouteAsync(IPAddress? destination, CancellationToken token, RouteTarget target)
        => MacRoute.QueryAsync(destination, target, token);
    public async Task<IPAddress?> PrimaryAddressAsync(string name, CancellationToken token)
    {
        if (!WifiFacts.ValidInterface(name)) throw new ShareException(Fault.WifiIdentity);
        var reply = await MacTool.RunAsync("/usr/sbin/ipconfig", ["getifaddr", name], token, timeoutSeconds: 2);
        return ReadPrimaryAddress(reply);
    }
    internal static IPAddress? ReadPrimaryAddress(CommandResult reply)
    {
        var text = reply.Output.Trim();
        if (text.Length == 0 && reply.ExitCode is 0 or 1) return null;
        if (reply.ExitCode != 0 || !IPAddress.TryParse(text, out var address) || address.ToString() != text)
            throw new RouteDetails(RouteTarget.Internet, RouteState.Unreadable).Failure(Fault.RouteUnreadable);
        // A self-assigned link-local address isn't a DHCP lease.
        var b = address.GetAddressBytes();
        if (b.Length != 4)
            throw new RouteDetails(RouteTarget.Internet, RouteState.Unreadable).Failure(Fault.RouteUnreadable);
        return b[0] == 169 && b[1] == 254 ? null : address;
    }
    internal static IPAddress[] ParseDns(string text)
    {
        // Only global resolvers. Per-domain and interface-scoped records are
        // not the system's default path for arbitrary Internet names.
        List<IPAddress> result = [];
        List<IPAddress> group = [];
        bool include = false;
        void Flush()
        {
            if (include)
                result.AddRange(group);
            group.Clear();
        }
        foreach (var line in text.Split('\n', StringSplitOptions.TrimEntries))
        {
            if (line.Contains("(for scoped queries)", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("(for service-specific queries)", StringComparison.OrdinalIgnoreCase))
                break;
            if (line.StartsWith("resolver #", StringComparison.Ordinal))
            {
                Flush();
                include = true;
                continue;
            }
            var parts = line.Split(':', 2, StringSplitOptions.TrimEntries);
            if (!include || parts.Length != 2)
                continue;
            if (parts[0] == "domain" && parts[1] is not ("" or ".") ||
                parts[0] == "flags" && parts[1].Contains("Scoped", StringComparison.OrdinalIgnoreCase))
                include = false;
            if (parts[0].StartsWith("nameserver[", StringComparison.Ordinal) &&
                IPAddress.TryParse(parts[1], out var a) && InternetCheck.UsableResolver(a))
                group.Add(a);
        }
        Flush();
        return result.Distinct().Take(6).ToArray();
    }
    public async Task<IReadOnlyList<IPAddress>> DnsAsync(CancellationToken token)
    {
        var result = await MacTool.RunAsync("/usr/sbin/scutil", ["--dns"], token);
        if (result.ExitCode != 0)
            throw new ShareException(Fault.Dns);
        return ParseDns(result.Output);
    }
    public Task<IAdjustment> RequestChangeAsync(string name, Change? plan, CancellationToken token)
        => TemporaryChange.RequestAsync(this, name, plan, token);
}
