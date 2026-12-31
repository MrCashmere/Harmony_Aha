using static GroupTests;
using static TestStation;

internal static class TemporaryChangeTests
{
    private static string TempRoot => OperatingSystem.IsMacOS() ? "/private/tmp" : Path.GetTempPath();
    // Run the production POSIX program unprivileged in a disposable directory
    // with every network tool replaced. Never touch the real interface.
    private static string Sandbox(string dir, string shell, string mode)
    {
        That(!dir.Contains("'"));
        const string prefix = """
            exec 3>&1
            permit=1
            tick() {
              permit=0
              if [ "$mode" = signal ]; then kill -TERM "$$"; fi
            }
            fake_ifconfig() {
              if [ "$1" = -a ]; then
                if [ "$mode" = unreadable ]; then return 1; fi
                if [ "$mode" = existing ]; then echo 'inet 192.168.49.2 netmask 0xffffff00'; fi
              elif [ "$#" = 1 ]; then
                case "$mode" in
                  replaced) ;;
                  differentmask) echo 'inet 192.168.49.2 netmask 0xffff0000 broadcast 192.168.255.255' ;;
                  dotted) echo 'inet 192.168.49.2 netmask 255.255.255.0 broadcast 192.168.49.255' ;;
                  incomplete) echo 'inet 192.168.49.2' ;;
                  ambiguous) echo 'inet 192.168.49.2 netmask 0xffffff00'; echo 'inet 192.168.49.2 netmask 0xff000000' ;;
                  *) echo 'inet 192.168.49.2 netmask 0xffffff00' ;;
                esac
              else
                echo "interface $*" >&3
                if [ "$mode" = failure ]; then return 1; fi
              fi
            }
            fake_route() {
              if [ "$2" = get ] && [ "$3" = default ]; then
                if [ "$active" != 1 ] && [ "$mode" != existing ]; then
                  case "$mode" in
                    silent) return 0 ;;
                    denied) echo 'route: writing to routing socket: Operation not permitted' >&2; return 0 ;;
                    nonzero) echo 'route: writing to routing socket: not in table' >&2; return 1 ;;
                    network) echo 'route: writing to routing socket: Network is unreachable' >&2; return 0 ;;
                    header) echo 'route: message indicates error 3: No such process' >&2; echo '   route to: default'; return 0 ;;
                    *) echo 'route: writing to routing socket: not in table' >&2; return 0 ;;
                  esac
                fi
                if [ "$mode" = vanished ]; then echo 'route: writing to routing socket: not in table' >&2; return 0; fi
                if [ "$mode" = replaced ]; then echo 'gateway: 10.1.1.1'; else echo 'gateway: 192.168.49.1'; fi
                if [ "$mode" = swapped ]; then echo 'interface: utun1'; else echo 'interface: en0'; fi
                case "$mode" in
                  dynamic) echo 'flags: <UP,GATEWAY,DONE>' ;;
                  modified) echo 'flags: <UP,GATEWAY,DONE,STATIC,MODIFIED>' ;;
                  scoped) echo 'flags: <UP,GATEWAY,DONE,STATIC,IFSCOPE>' ;;
                  blackhole) echo 'flags: <UP,GATEWAY,DONE,STATIC,BLACKHOLE>' ;;
                  *) echo 'flags: <UP,GATEWAY,DONE,STATIC>' ;;
                esac
              elif [ "$2" = get ]; then
                if [ "$mode" = elsewhere ]; then echo 'interface: en3'; else echo 'interface: en0'; fi
                case "$mode" in
                  blocked) echo 'flags: <UP,REJECT,DONE>' ;;
                  truncated) ;;
                  missinggw) echo 'flags: <UP,GATEWAY,DONE>' ;;
                  via) echo 'flags: <UP,GATEWAY,DONE>'; echo 'gateway: 192.168.49.1' ;;
                  *) echo 'flags: <UP,DONE,CLONING,STATIC>' ;;
                esac
                case "$mode" in
                  wronggw) echo 'gateway: 10.2.1.1' ;;
                  badlink) echo 'gateway: link#five' ;;
                  link) echo 'gateway: link#5' ;;
                  mac) echo 'gateway: a:ff:34:0:c:89' ;;
                  duplicateif) echo 'interface: en0' ;;
                esac
              else
                echo "route $*" >&3
                if [ "$mode" = failure ]; then return 1; fi
                if [ "$mode" = duplicate ]; then
                  echo 'route: writing to routing socket: File exists' >&2
                  echo 'add net default: gateway 192.168.49.1: File exists'
                  return 0
                fi
                if [ "$mode" = addError ] || { [ "$mode" = deleteError ] && [ "$2" = delete ]; }; then
                  echo 'route: writing to routing socket: Operation not permitted' >&2
                  echo "$2 net default: gateway $4: Operation not permitted"
                  return 0
                fi
                echo "$2 net default: gateway $4"
              fi
            }
            fake_scutil() {
              /bin/cat >&3
              if [ "$mode" = failure ]; then return 1; fi
            }
            """;
        shell = shell.Replace("/private/tmp/" + Path.GetFileName(dir), dir)
            .Replace("/sbin/route", "fake_route").Replace("/sbin/ifconfig", "fake_ifconfig")
            .Replace("/usr/sbin/scutil", "fake_scutil");
        if (mode.StartsWith("interactive") || mode == "existing-race")
            shell = shell.Replace("/bin/sleep 1", "/bin/sleep 0.02");
        else
            shell = shell.Replace("test -d ./live", "test \"$permit\" = 1 && test -d ./live")
                .Replace("/bin/sleep 1", "tick");
        That(!shell.Contains("/sbin/") && shell.Contains(dir));
        return prefix + "\nmode=" + (mode == "existing-race" ? "existing" : mode.Replace("interactive-", "")) + "\n" + shell;
    }
    private static async Task<CommandResult> Run(Adjustment kind, string mode = "normal", string? early = null)
    {
        var id = Guid.NewGuid();
        string dir = Path.Combine(TempRoot, $"org.commshare.mac.{id:N}");
        var change = new Change(kind, "en0", Client, Sample.OwnerIp, [Resolver]);
        string shell = TemporaryChange.Shell("en0", early == null ? change : null, Environment.ProcessId, id);
        try
        {
            foreach (var part in new[] { "live", "pending", "starting", early == null ? "go" : "go-" + early })
                Directory.CreateDirectory(Path.Combine(dir, part));
            return await MacTool.RunAsync("/bin/sh", ["-s"], default, Sandbox(dir, shell, mode), 3);
        }
        finally { Directory.Delete(dir, true); }
    }
    internal static void Add()
    {
        Case("Approval / restricted early helper accepts only canonical private unicast IPv4", async () =>
        {
            foreach (string address in new[] { "192.168.49.2", "172.16.0.1", "172.31.255.254", "10.0.0.2" })
            {
                var result = await Run(Adjustment.Address, early: address);
                That(result.ExitCode == 0 && result.Output.Contains("inet " + address + " netmask"));
            }
            foreach (string address in new[] { "192.168.0.0", "10.2.1.255", "10.2.3.4.", ".10.2.3.4", "192.168.00.2",
                "10.2.999.1", "172.32.1.2", "172.15.1.2", "1.1.1.1", "127.0.0.1", "10.1.2", "10.1.2.3 extra", "::1" })
            {
                var result = await Run(Adjustment.Address, early: address);
                That(result.ExitCode == 28 && result.Output == "");
            }
        });
        Case("Approval / real helper waits, commits once, rolls back or respects a late lease", async () =>
        {
            foreach (string mode in new[] { "unused", "fixed", "early", "existing-race" })
            {
                var wifi = new TestStation();
                var change = new Change(Adjustment.Address, "en0", Client, Sample.OwnerIp, []);
                string? marker = null, trace = null;
                var approve = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                async Task<CommandResult> Launch(string dir, string shell, CancellationToken token)
                {
                    marker = dir;
                    await approve.Task.WaitAsync(token);
                    var result = await MacTool.RunAsync("/bin/sh", ["-s"], token,
                        Sandbox(dir, shell, mode == "existing-race" ? mode : "interactive"), 5);
                    trace = result.Output;
                    return new(0, result.ExitCode switch { 0 => "released", 22 => "existing", _ => "failed" });
                }
                var pending = TemporaryChange.BeginAsync(wifi, "en0", mode == "fixed" ? change : null,
                    TempRoot, Launch, default);
                // Inspect the pending state before granting permission. The
                // test runner may be descheduled for longer than a short delay.
                bool waiting = !pending.IsCompleted && marker != null && Directory.Exists(Path.Combine(marker, "pending"));
                approve.SetResult();
                await using (var lease = await pending)
                {
                    That(waiting);
                    await Task.Delay(140);
                    That(lease.Alive && trace == null && Directory.Exists(Path.Combine(marker!, "starting")));
                    foreach (var other in new[] { change with { Name = "en1" }, change with { Kind = Adjustment.Gateway },
                        change with { Kind = Adjustment.Dns, Dns = [Resolver] }, change with { Address = Resolver } })
                        await RejectAsync<ShareException>(() => lease.ActivateAsync(other, default));
                    if (mode != "unused")
                    {
                        That(await lease.ActivateAsync(change, default) == (mode != "existing-race"));
                        await RejectAsync<ShareException>(() => lease.ActivateAsync(change, default));
                    }
                }
                That(!Directory.Exists(marker) && trace != null);
                if (mode is "unused" or "existing-race")
                    That(trace == "");
                else
                    That(trace!.Split('\n', StringSplitOptions.RemoveEmptyEntries).SequenceEqual(new[] {
                        "interface en0 inet 192.168.49.2 netmask 255.255.255.0 alias", "interface en0 -alias 192.168.49.2" }));
            }
        });
        Case("Approval / cancel or refuse during password prompt leaves no signal or marker", async () =>
        {
            foreach (bool cancel in new[] { true, false })
            {
                using var stop = new CancellationTokenSource();
                string? marker = null;
                async Task<CommandResult> Launch(string dir, string shell, CancellationToken token)
                {
                    marker = dir;
                    if (cancel)
                    {
                        stop.Cancel();
                        await Task.Delay(-1, token);
                    }
                    return new(0, "cancelled");
                }
                var pending = TemporaryChange.BeginAsync(new TestStation(), "en0", null, TempRoot, Launch, stop.Token);
                if (cancel)
                    await RejectAsync<OperationCanceledException>(() => pending);
                else
                    That((await RejectAsync<ShareException>(() => pending)).Fault == Fault.AdminDenied);
                That(marker != null && !Directory.Exists(marker));
            }
        });
        Case("Rollback / marker removal and termination signal each undo only the owned change", async () =>
        {
            foreach (string mode in new[] { "normal", "signal" })
            {
                var alias = await Run(Adjustment.Address, mode);
                That(alias.ExitCode == 0 && alias.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries).SequenceEqual(new[]{
                    "interface en0 inet 192.168.49.2 netmask 255.255.255.0 alias","interface en0 -alias 192.168.49.2"}));
                var route = await Run(Adjustment.Gateway, mode);
                That(route.ExitCode == 0 && route.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries).SequenceEqual(new[]{
                    "route -n add default 192.168.49.1","route -n delete default 192.168.49.1"}));
                var dns = await Run(Adjustment.Dns, mode);
                var keys = dns.Output.Split('\n').Where(x => x.StartsWith("set ") || x.StartsWith("remove ")).ToArray();
                That(dns.ExitCode == 0 && dns.Output.Contains("d.add ServerAddresses * 223.5.5.5"));
                That(dns.Output.Contains("d.add InterfaceName en0") && dns.Output.Contains("d.add SearchOrder # 1"));
                That(dns.Output.Contains("d.add SupplementalMatchDomains * \"\"") &&
                    dns.Output.Contains("d.add SupplementalMatchOrders * # 1"));
                That(keys.Length == 2 && keys[0].StartsWith("set State:/Network/Service/CommShare-") && keys[1] == "remove " + keys[0][4..]);
            }
        });
        Case("Route / two-phase gateway approval, late default, unreadable peer and a takeover after add", async () =>
        {
            foreach (string mode in new[] { "normal", "existing", "duplicate", "denied", "elsewhere", "swapped" })
            {
                var wifi = new TestStation();
                if (mode == "swapped")
                    wifi.Route = new("utun1", null);
                var change = new Change(Adjustment.Gateway, "en0", Client, Sample.OwnerIp, []);
                string? marker = null, trace = null;
                async Task<CommandResult> Launch(string dir, string shell, CancellationToken token)
                {
                    marker = dir;
                    var result = await MacTool.RunAsync("/bin/sh", ["-s"], token,
                        Sandbox(dir, shell, "interactive-" + mode), 6);
                    trace = result.Output;
                    return new(0, result.ExitCode switch
                    {
                        0 => "released", 24 => "existing", 25 => "peer-unconfirmed", 30 => "route-unreadable", _ => "failed"
                    });
                }
                await using (var lease = await TemporaryChange.BeginAsync(wifi, "en0", change, TempRoot, Launch, default))
                {
                    That(lease.Alive && trace == null && Directory.Exists(Path.Combine(marker!, "starting")));
                    if (mode is "denied" or "elsewhere" or "swapped")
                    {
                        var e = await RejectAsync<ShareException>(() => lease.ActivateAsync(change, default));
                        That(e.Fault == (mode == "swapped" ? Fault.OtherRoute : Fault.RouteUnreadable));
                        That(e.Route?.Target == (mode == "elsewhere" ? RouteTarget.Phone : RouteTarget.Default));
                    }
                    else
                        That(await lease.ActivateAsync(change, default) == (mode == "normal"));
                }
                That(!Directory.Exists(marker) && trace != null);
                That(trace == (mode switch
                {
                    "normal" => "route -n add default 192.168.49.1\nroute -n delete default 192.168.49.1\n",
                    "swapped" or "duplicate" => "route -n add default 192.168.49.1\n",
                    _ => ""
                }));
            }
        });
        Case("Route / Darwin zero-exit missing default allows an acknowledged add and exact undo", async () =>
        {
            foreach (string mode in new[] { "normal", "nonzero", "network", "header", "link", "mac", "via" })
            {
                var result = await Run(Adjustment.Gateway, mode);
                That(result.ExitCode == 0 && result.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries).SequenceEqual(new[]{
                    "route -n add default 192.168.49.1", "route -n delete default 192.168.49.1" }));
            }
        });
        Case("Route / unreadable, denied or conflicting lookups never authorize a gateway", async () =>
        {
            foreach (string mode in new[] { "silent", "denied", "blocked", "elsewhere", "wronggw", "existing",
                         "badlink", "missinggw", "duplicateif", "truncated" })
            {
                var result = await Run(Adjustment.Gateway, mode);
                That(result.ExitCode is 24 or 25 or 30 && result.Output.Length == 0);
            }
        });
        Case("Route / zero-exit write failures, concurrent DHCP and replaced entries retain ownership", async () =>
        {
            foreach (var (mode, status) in new[] { ("duplicate", 24), ("addError", 26), ("vanished", 0),
                         ("dynamic", 0), ("modified", 0), ("blackhole", 0), ("replaced", 0), ("swapped", 0), ("deleteError", 33) })
            {
                var result = await Run(Adjustment.Gateway, mode);
                That(result.ExitCode == status && result.Output.StartsWith("route -n add default"));
                That(result.Output.Contains("delete") == (mode == "deleteError"));
            }
        });
        Case("Rollback / never remove a replacement address with a different netmask or unclear ownership", async () =>
        {
            foreach (var (mode, status) in new[] { ("differentmask", 0), ("incomplete", 32), ("ambiguous", 32), ("dotted", 0) })
            {
                var result = await Run(Adjustment.Address, mode);
                That(result.ExitCode == status && result.Output.StartsWith("interface en0 inet 192.168.49.2"));
                That(result.Output.Contains("-alias") == (mode == "dotted"));
            }
        });
        Case("Rollback / an interface-scoped replacement is not our unscoped default", async () =>
        {
            var result = await Run(Adjustment.Gateway, "scoped");
            That(result.ExitCode == 0 && result.Output.StartsWith("route -n add default") && !result.Output.Contains("delete"));
        });
        Case("Rollback / existing, failed and replaced routes or aliases remain untouched", async () =>
        {
            foreach (var kind in new[] { Adjustment.Address, Adjustment.Gateway })
            {
                var existing = await Run(kind, "existing");
                That(existing.ExitCode == (kind == Adjustment.Address ? 22 : 24) && existing.Output.Length == 0);
                var replaced = await Run(kind, "replaced");
                That(replaced.ExitCode == 0 && !replaced.Output.Contains("-alias") && !replaced.Output.Contains("delete"));
            }
            var unreadable = await Run(Adjustment.Address, "unreadable");
            That(unreadable.ExitCode == 23 && unreadable.Output == "");
            var elsewhere = await Run(Adjustment.Gateway, "elsewhere");
            That(elsewhere.ExitCode == 25 && elsewhere.Output.Length == 0);
            foreach (var kind in Enum.GetValues<Adjustment>())
            {
                var failure = await Run(kind, "failure");
                That(failure.ExitCode != 0 && !failure.Output.Contains("delete") && !failure.Output.Contains("-alias") && !failure.Output.Contains("remove"));
            }
        });
    }
}
