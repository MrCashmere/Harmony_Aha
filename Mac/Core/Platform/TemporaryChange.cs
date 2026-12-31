using System.Globalization;

namespace CommShare.Mac;

// A one-shot, two-phase macOS change. The administrator authorizes a fixed
// program, which stays idle until the client rechecks the phone association.
// The shell never reads a file, runs a user program or receives a password.
internal sealed class TemporaryChange : IAdjustment
{
    private readonly IStationPlatform platform;
    private readonly string name, marker;
    private readonly Change? plan;
    private readonly Task<CommandResult> process;
    private readonly CancellationTokenSource stop;
    private int activated, disposed;
    private bool applied;
    private string? signal;
    private TemporaryChange(IStationPlatform platform, string name, Change? plan, string marker,
        Task<CommandResult> process, CancellationTokenSource stop)
        => (this.platform, this.name, this.plan, this.marker, this.process, this.stop) = (platform, name, plan, marker, process, stop);
    public bool Alive => !process.IsCompleted && Volatile.Read(ref disposed) == 0;

    private static void Validate(string name, Change? change)
    {
        if (!WifiFacts.ValidInterface(name) || change != null &&
            (change.Name != name || !WifiFacts.SameSubnet(change.Address, change.Gateway) ||
             change.Address.Equals(change.Gateway) || change.Dns.Length > 3 || change.Dns.Any(a => !InternetCheck.UsableResolver(a))))
            throw new ShareException(Fault.AddressConflict);
    }
    internal static string Shell(Change change, int pid, Guid id) => Shell(change.Name, change, pid, id);
    internal static string Shell(string name, Change? plan, int pid, Guid id)
    {
        Validate(name, plan);
        if (id == Guid.Empty || pid <= 1)
            throw new ShareException(Fault.AddressConflict);
        string held = $"/private/tmp/org.commshare.mac.{id:N}";
        string key = $"State:/Network/Service/CommShare-{id:N}/DNS";
        string setup, undo;
        string ready = "test -d ./go";
        switch (plan?.Kind ?? Adjustment.Address)
        {
            case Adjustment.Address:
                // The early option knows only the Wi-Fi interface. Its entire
                // input is a directory name containing a canonical RFC1918
                // host address. Revalidate it independently in the helper.
                if (plan == null)
                    ready = "set -- ./go-*; test \"$#\" = 1 && test -d \"$1\"";
                string source = plan != null ? $"addr={plan.Address}" : """
                    addr=${1#./go-}
                    case "$addr" in ''|*[!0-9.]*) exit 28;; esac
                    /usr/bin/awk -v ip="$addr" 'BEGIN {
                      if (split(ip, a, "[.]") != 4) exit 1
                      for (i=1;i<=4;i++) if (a[i] !~ /^(0|[1-9][0-9]?[0-9]?)$/ || a[i]+0 > 255) exit 1
                      if (a[4]+0 == 0 || a[4]+0 == 255) exit 1
                      exit !(a[1]+0 == 10 || (a[1]+0 == 192 && a[2]+0 == 168) ||
                             (a[1]+0 == 172 && a[2]+0 >= 16 && a[2]+0 <= 31))
                    }' || exit 28
                    """;
                setup = $$"""
                    {{source}}
                    current=$(/sbin/ifconfig -a) || exit 23
                    if printf '%s\n' "$current" | /usr/bin/awk -v ip="$addr" '$1=="inet" && $2==ip {seen=1} END {exit !seen}'; then exit 22; fi
                    unset current
                    alive || exit 21
                    /sbin/ifconfig {{name}} inet "$addr" netmask 255.255.255.0 alias || exit 23
                    """;
                undo = $$"""
                    current=$(/sbin/ifconfig {{name}}) || exit 32
                    printf '%s\n' "$current" | /usr/bin/awk -v ip="$addr" '
                      $1=="inet" && $2==ip {
                        seen++
                        if ($3!="netmask" || NF<4) bad=1
                        mask=tolower($4)
                      }
                      END {
                        if (bad || seen>1) exit 2
                        if (seen==0 || (mask!="0xffffff00" && mask!="255.255.255.0")) exit 1
                        exit 0
                      }'
                    case "$?" in
                      0) /sbin/ifconfig {{name}} -alias "$addr" || exit 32 ;;
                      1) ;;
                      *) exit 32 ;;
                    esac
                    """;
                break;
            case Adjustment.Gateway when plan != null:
                var gw = plan.Gateway;
                // On Darwin a failed route get/add/delete can exit zero. Only
                // a positive add acknowledgement transfers cleanup ownership.
                // default_state: 0 ours, 1 absent, 2 unknown, 3 someone else's.
                setup = $$"""
                    default_state() {
                      entry=$(/sbin/route -n get default 2>&1)
                      status=$?
                      detail=$(printf '%s\n' "$entry" | /usr/bin/awk 'NF && !($1=="route" && $2=="to:") {print}') || return 2
                      case "$detail" in
                        {{MacRoute.MissingPatterns}}) [ "$status" -le 1 ] || return 2; return 1 ;;
                      esac
                      [ "$status" = 0 ] || return 2
                      printf '%s\n' "$entry" | /usr/bin/awk '
                        $1=="route:" {bad=1}
                        $1=="interface:" {n++; iface=$2; if (NF!=2) bad=1}
                        $1=="gateway:" {m++; gw=$2; if (NF!=2) bad=1}
                        $1=="flags:" {
                          f++
                          if (NF!=2 || $2 !~ /^<[^>]+>$/) bad=1
                          fixed=($2 ~ /[<,]STATIC[,>]/ && $2 ~ /[<,]UP[,>]/ && $2 ~ /[<,]GATEWAY[,>]/ &&
                                 $2 !~ /[<,](DYNAMIC|MODIFIED|REJECT|BLACKHOLE|IFSCOPE)[,>]/)
                        }
                        END {
                          if (bad || n!=1 || !iface || m>1 || f!=1) exit 2
                          if (iface!="{{name}}" || gw!="{{gw}}" || !fixed) exit 3
                          exit 0
                        }'
                    }
                    default_state
                    case "$?" in
                      1) ;;
                      0|3) exit 24 ;;
                      *) exit 30 ;;
                    esac
                    peer=$(/sbin/route -n get {{gw}} 2>&1) || exit 25
                    printf '%s\n' "$peer" | /usr/bin/awk '
                      function link_layer(s, parts, i) {
                        if (s ~ /^link#[0-9]+$/) return 1
                        if (split(s,parts,":") != 6) return 0
                        for (i=1;i<=6;i++) if (parts[i] !~ /^[[:xdigit:]][[:xdigit:]]?$/) return 0
                        return 1
                      }
                      $1=="route:" || /[<,](REJECT|BLACKHOLE)[,>]/ {bad=1}
                      $1=="interface:" {n++; iface=$2; if (NF!=2) bad=1}
                      $1=="gateway:" {m++; gw=$2; if (NF!=2) bad=1}
                      $1=="flags:" {
                        f++
                        if (NF!=2 || $2 !~ /^<[^>]+>$/ || $2 !~ /[<,]UP[,>]/) bad=1
                        via=($2 ~ /[<,]GATEWAY[,>]/)
                      }
                      END {
                        if (bad || n!=1 || iface!="{{name}}" || m>1 || f!=1) exit 1
                        if (via) exit gw!="{{gw}}"
                        exit !(m==0 || gw=="{{gw}}" || link_layer(gw))
                      }' || exit 25
                    alive || exit 21
                    added=$(/sbin/route -n add default {{gw}} 2>&1)
                    status=$?
                    case "$added" in
                      'add net default: gateway {{gw}}') [ "$status" = 0 ] || exit 26 ;;
                      *'File exists') exit 24 ;;
                      *) exit 26 ;;
                    esac
                    """;
                undo = $$"""
                    default_state
                    case "$?" in
                      0)
                        removed=$(/sbin/route -n delete default {{gw}} 2>&1) || exit 33
                        if [ "$removed" != 'delete net default: gateway {{gw}}' ]; then
                          default_state
                          case "$?" in 1|3) ;; *) exit 33 ;; esac
                        fi ;;
                      1|3) ;;
                      *) exit 33 ;;
                    esac
                    """;
                break;
            case Adjustment.Dns when plan != null && plan.Dns.Length != 0:
                string addresses = string.Join(' ', plan.Dns.Select(x => x.ToString()));
                setup = $$"""
                    /usr/sbin/scutil <<'CSSET' || exit 27
                    d.init
                    d.add ServerAddresses * {{addresses}}
                    d.add InterfaceName {{name}}
                    d.add SearchOrder # 1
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
            cd -P '{{held}}' || exit 21
            [ "$(/bin/pwd -P)" = '{{held}}' ] || exit 21
            active=0
            interrupted=0
            alive() { test "$interrupted" = 0 && test -d ./live && kill -0 {{processId}} 2>/dev/null; }
            cleanup() {
              trap - EXIT HUP INT TERM
              if [ "$active" = 1 ]; then
            {{undo}}
              fi
            }
            trap cleanup EXIT
            trap 'interrupted=1' HUP INT TERM
            alive || exit 21
            /bin/rmdir ./pending || exit 21
            ticks=0
            while alive; do
              if {{ready}}; then break; fi
              ticks=$((ticks+1))
              [ "$ticks" -lt 2400 ] || exit 29
              /bin/sleep 0.1
            done
            alive || exit 0
            {{setup}}
            active=1
            /bin/rmdir ./starting || exit 21
            while alive; do /bin/sleep 1; done
            exit 0
            """;
    }
    internal static string AppleScript(string shell)
    {
        string text = shell.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n");
        return "try\nwith timeout of 604800 seconds\ndo shell script \"" + text +
            "\" with administrator privileges\nend timeout\nreturn \"released\"\non error number n\n" +
            "if n is -128 then return \"cancelled\"\nif n is 22 or n is 24 then return \"existing\"\n" +
            "if n is 30 then return \"route-unreadable\"\nif n is 25 then return \"peer-unconfirmed\"\n" +
            "if n is 29 then return \"expired\"\nif n is 32 or n is 33 or n is 34 then return \"restore\"\nreturn \"failed\"\nend try\n";
    }
    private static Fault Reason(Change? change) => change?.Kind switch
    {
        Adjustment.Dns => Fault.Dns,
        Adjustment.Gateway => Fault.RouteSetup,
        _ => Fault.AddressSetup
    };
    internal static Task<IAdjustment> RequestAsync(IStationPlatform platform, string name, Change? plan, CancellationToken token)
    {
        if (!OperatingSystem.IsMacOS())
            throw new PlatformNotSupportedException();
        return BeginAsync(platform, name, plan, "/private/tmp", (_, shell, stop) =>
            MacTool.RunAsync("/usr/bin/osascript", ["-"], stop, AppleScript(shell), 0), token);
    }

    // Tests substitute a local temporary directory and a shell with *all*
    // network utilities replaced. Production always uses the fixed paths above.
    internal static async Task<IAdjustment> BeginAsync(IStationPlatform platform, string name, Change? plan,
        string parent, Func<string, string, CancellationToken, Task<CommandResult>> launch, CancellationToken token)
    {
        if (OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException();
        token.ThrowIfCancellationRequested();
        var id = Guid.NewGuid();
        string shell = Shell(name, plan, Environment.ProcessId, id);
        string dir = Path.Combine(parent, $"org.commshare.mac.{id:N}");
        const UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        Directory.CreateDirectory(dir, mode);
        var stop = new CancellationTokenSource();
        TemporaryChange? lease = null;
        try
        {
            foreach (string part in new[] { "live", "pending", "starting" })
                Directory.CreateDirectory(Path.Combine(dir, part), mode);
            lease = new(platform, name, plan, dir, launch(dir, shell, stop.Token), stop);
            await lease.WaitAsync("pending", 65000, token);
            return lease;
        }
        catch
        {
            if (lease != null)
                await lease.DisposeAsync();
            else
            {
                stop.Dispose();
                RemoveMarkers(dir, null);
            }
            throw;
        }
    }
    private async Task<bool> WaitAsync(string part, int milliseconds, CancellationToken token)
    {
        long deadline = Environment.TickCount64 + milliseconds;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (process.IsCompleted)
            {
                var result = await process;
                var status = result.Output.Trim();
                if (status == "existing" && part == "starting" && plan?.Kind != Adjustment.Dns)
                    return false;
                if (status is "route-unreadable" or "peer-unconfirmed")
                    throw new RouteDetails(status == "route-unreadable" ? RouteTarget.Default : RouteTarget.Phone,
                        RouteState.Unreadable).Failure(Fault.RouteUnreadable);
                throw new ShareException(status switch
                {
                    "cancelled" => Fault.AdminDenied,
                    "expired" => Fault.AdminTimeout,
                    "restore" => Fault.Restore,
                    "released" => Fault.HelperExited,
                    _ => Reason(plan)
                });
            }
            if (!Directory.Exists(Path.Combine(marker, part)))
                return true;
            if (Environment.TickCount64 >= deadline)
                throw new ShareException(part == "pending" ? Fault.AdminTimeout : Reason(plan));
            await Task.Delay(50, token);
        }
    }
    public async Task<bool> ActivateAsync(Change change, CancellationToken token)
    {
        Validate(name, change);
        if (plan == null ? change.Kind != Adjustment.Address || change.Dns.Length != 0 : plan != change)
            throw new ShareException(Fault.AddressConflict);
        token.ThrowIfCancellationRequested();
        if (Interlocked.Exchange(ref activated, 1) != 0 || !Alive)
            throw new ShareException(Fault.HelperExited);
        signal = plan == null ? $"go-{change.Address}" : "go";
        Directory.CreateDirectory(Path.Combine(marker, signal));
        applied = await WaitAsync("starting", 5000, token);
        if (!applied || change.Kind == Adjustment.Address)
            return applied;
        // The helper has acknowledged a successful command. Await System
        // Configuration propagation separately from the administrator prompt.
        for (int i = 0; i <= 24; i++)
        {
            if (i != 0)
                await Task.Delay(125, token);
            if (!Alive)
                throw new ShareException(Fault.HelperExited);
            if (change.Kind == Adjustment.Gateway)
            {
                var current = await platform.RouteAsync(null, token, RouteTarget.Default);
                if (current == null)
                    continue;
                if (!current.Matches(name, change.Gateway))
                    throw current.Conflict(name, RouteTarget.Default);
                return true;
            }
            if (change.Dns.All((await platform.DnsAsync(token)).Contains))
                return true;
        }
        if (change.Kind == Adjustment.Gateway)
            throw new RouteDetails(RouteTarget.Default, RouteState.Missing).Failure(Fault.RouteMissing);
        throw new ShareException(Reason(change));
    }
    private static void Remove(string path)
    {
        if (Directory.Exists(path))
            Directory.Delete(path);
    }
    private static void RemoveMarkers(string dir, string? signal)
    {
        foreach (var part in new[] { "live", signal, "pending", "starting" })
            if (part != null)
                Remove(Path.Combine(dir, part));
        Remove(dir);
    }
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;
        try
        {
            // Revoke first. Even a delayed, successful prompt can no longer
            // perform a write. Only interrupt osascript after revocation.
            Remove(Path.Combine(marker, "live"));
            if (Directory.Exists(Path.Combine(marker, "pending")))
                return;
            var result = await process.WaitAsync(TimeSpan.FromSeconds(4));
            if (result.Output.Trim() == "restore" || applied && (result.ExitCode != 0 || result.Output.Trim() != "released"))
                throw new ShareException(Fault.Restore);
        }
        finally
        {
            stop.Cancel();
            try { await process; }
            catch { }
            stop.Dispose();
            RemoveMarkers(marker, signal);
        }
    }
}
