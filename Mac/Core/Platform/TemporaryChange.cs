using System.Globalization;
using System.Net;

namespace CommShare.Mac;

// Each administrator-authorized command owns a single, temporary change. The
// shell can only observe a random directory's existence and its parent's PID.
// It never executes a file supplied by the app or reads commands from disk.
internal sealed class TemporaryChange : IAdjustment
{
    private readonly string marker;
    private readonly Task<CommandResult> process;
    private readonly CancellationTokenSource stop;
    private int disposed;
    private TemporaryChange(string marker, Task<CommandResult> process, CancellationTokenSource stop)
        => (this.marker, this.process, this.stop) = (marker, process, stop);
    public bool Alive => !process.IsCompleted && Volatile.Read(ref disposed) == 0;
    private static string Marker(Guid id) => "/private/tmp/org.commshare.mac." + id.ToString("N");
    internal static string Shell(Change change, int pid, Guid id)
    {
        var name = change.Name;
        var source = change.Address;
        var gw = change.Gateway;
        if (id == Guid.Empty || pid <= 1 || !WifiFacts.ValidInterface(name) || !WifiFacts.SameSubnet(source, gw) ||
            source.Equals(gw) || change.Dns.Length > 3 || change.Dns.Any(a => !InternetCheck.UsableResolver(a)))
            throw new ShareException(Fault.AddressConflict);
        string held = $"/private/tmp/org.commshare.mac.{id:N}";
        string key = $"State:/Network/Service/CommShare-{id:N}/DNS";
        string setup, undo;
        switch (change.Kind)
        {
            case Adjustment.Address:
                setup = $$"""
                    if /sbin/ifconfig -a | /usr/bin/awk '$1=="inet" && $2=="{{source}}" {seen=1} END {exit !seen}'; then exit 22; fi
                    /sbin/ifconfig {{name}} inet {{source}} netmask 255.255.255.0 alias || exit 23
                    """;
                undo = $$"""
                    if /sbin/ifconfig {{name}} | /usr/bin/awk '$1=="inet" && $2=="{{source}}" {seen=1} END {exit !seen}'; then
                      /sbin/ifconfig {{name}} -alias {{source}} || exit 32
                    fi
                    """;
                break;
            case Adjustment.Gateway:
                setup = $$"""
                    if /sbin/route -n get default >/dev/null 2>&1; then exit 24; fi
                    /sbin/route -n get {{gw}} | /usr/bin/awk '$1=="interface:" && $2=="{{name}}" {ok=1} END {exit !ok}' || exit 25
                    /sbin/route -n add default {{gw}} || exit 26
                    """;
                undo = $$"""
                    if /sbin/route -n get default 2>/dev/null | /usr/bin/awk '$1=="gateway:" && $2=="{{gw}}" {a=1} $1=="interface:" && $2=="{{name}}" {b=1} END {exit !(a && b)}'; then
                      /sbin/route -n delete default {{gw}} || exit 33
                    fi
                    """;
                break;
            case Adjustment.Dns when change.Dns.Length != 0:
                string addresses = string.Join(' ', change.Dns.Select(x => x.ToString()));
                setup = $$"""
                    /usr/sbin/scutil <<'CSSET' || exit 27
                    d.init
                    d.add ServerAddresses * {{addresses}}
                    d.add SupplementalMatchDomains * ""
                    d.add SupplementalMatchOrders * # 1
                    set {{key}}
                    quit
                    CSSET
                    """;
                undo = $$"""
                    /usr/sbin/scutil <<'CSDEL' || exit 34
                    remove {{key}}
                    quit
                    CSDEL
                    """;
                break;
            default:
                throw new ShareException(Fault.RouteSetup);
        }
        string processId = pid.ToString(CultureInfo.InvariantCulture);
        return $$"""
            set -u
            export PATH=/usr/bin:/bin:/usr/sbin:/sbin
            export LC_ALL=C
            umask 077
            active=0
            alive() { test -d '{{held}}' && kill -0 {{processId}} 2>/dev/null; }
            cleanup() {
              trap - EXIT HUP INT TERM
              if [ "$active" = 1 ]; then
            {{undo}}
              fi
            }
            trap cleanup EXIT
            trap 'exit 0' HUP INT TERM
            alive || exit 21
            {{setup}}
            active=1
            while alive; do /bin/sleep 1; done
            exit 0
            """;
    }
    internal static string AppleScript(string shell)
    {
        string text = shell.Replace("\\", "\\\\").Replace("\"", "\\\"");
        return "try\nwith timeout of 604800 seconds\ndo shell script \"" + text +
            "\" with administrator privileges\nend timeout\nreturn \"released\"\non error number n\n" +
            "if n is -128 then return \"cancelled\"\nreturn \"failed\"\nend try\n";
    }
    private static Fault Reason(Change change) => change.Kind switch
    {
        Adjustment.Address => Fault.AddressSetup,
        Adjustment.Dns => Fault.Dns,
        _ => Fault.RouteSetup
    };
    internal static async Task<IAdjustment> StartAsync(IStationPlatform platform, Change change, Func<bool> ownsLink, CancellationToken token)
    {
        if (!OperatingSystem.IsMacOS())
            throw new PlatformNotSupportedException();
        token.ThrowIfCancellationRequested();
        var id = Guid.NewGuid();
        string dir = Marker(id);
        string script = AppleScript(Shell(change, Environment.ProcessId, id));
        if (!ownsLink())
            throw new ShareException(Fault.LinkLost);
        Directory.CreateDirectory(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var stop = new CancellationTokenSource();
        var running = MacTool.RunAsync("/usr/bin/osascript", ["-"], stop.Token, script, 0);
        var lease = new TemporaryChange(dir, running, stop);
        try
        {
            long until = Environment.TickCount64 + 65000;
            while (Environment.TickCount64 < until)
            {
                token.ThrowIfCancellationRequested();
                if (running.IsCompleted)
                {
                    var output = await running;
                    throw new ShareException(output.Output.Trim() == "cancelled" ? Fault.AdminDenied : Reason(change));
                }
                if (!ownsLink())
                    throw new ShareException(Fault.LinkLost);
                bool ready = change.Kind switch
                {
                    Adjustment.Address => platform.Assigned(change.Name).Contains(change.Address),
                    Adjustment.Gateway => (await platform.RouteAsync(null, token))?.Matches(change.Name, change.Gateway) == true,
                    Adjustment.Dns => change.Dns.All((await platform.DnsAsync(token)).Contains),
                    _ => false
                };
                if (ready)
                {
                    await Task.Delay(150, token);
                    if (!running.IsCompleted)
                        return lease;
                }
                await Task.Delay(350, token);
            }
            throw new ShareException(Reason(change));
        }
        catch
        {
            try
            {
                await lease.DisposeAsync();
            }
            catch { }
            throw;
        }
    }
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;
        try
        {
            if (Directory.Exists(marker))
                Directory.Delete(marker);
            var result = await process.WaitAsync(TimeSpan.FromSeconds(4));
            if (result.ExitCode != 0 || result.Output.Trim() != "released")
                throw new ShareException(Fault.Restore);
        }
        finally
        {
            stop.Cancel();
            try
            {
                await process;
            }
            catch { }
            stop.Dispose();
        }
    }
}
