using static GroupTests;
using static TestStation;

internal static class TemporaryChangeTests
{
    // Execute the same POSIX-shell control flow with shell functions in place
    // of every network utility. No marker, privilege prompt or network changes.
    private static async Task<CommandResult> Run(Adjustment kind, string mode = "normal")
    {
        var change = new Change(kind, "en0", Sample.ClientIp, Sample.OwnerIp, [Resolver]);
        string shell = TemporaryChange.Shell(change, 321, Guid.NewGuid());
        string alive = shell.Split('\n').Single(x => x.StartsWith("alive()", StringComparison.Ordinal));
        const string prefix = """
            exec 3>&1
            permit=1
            tick() {
              permit=0
              if [ "$mode" = signal ]; then kill -TERM "$$"; fi
            }
            fake_ifconfig() {
              if [ "$1" = -a ]; then
                if [ "$mode" = existing ]; then echo 'inet 192.168.49.2 netmask 0xffffff00'; fi
              elif [ "$#" = 1 ]; then
                if [ "$mode" != replaced ]; then echo 'inet 192.168.49.2 netmask 0xffffff00'; fi
              else
                echo "interface $*" >&3
                if [ "$mode" = failure ]; then return 1; fi
              fi
            }
            fake_route() {
              if [ "$2" = get ] && [ "$3" = default ]; then
                if [ "$active" != 1 ] && [ "$mode" != existing ]; then return 1; fi
                if [ "$mode" = replaced ]; then echo 'gateway: 10.1.1.1'; else echo 'gateway: 192.168.49.1'; fi
                echo 'interface: en0'
              elif [ "$2" = get ]; then
                if [ "$mode" = elsewhere ]; then echo 'interface: en3'; else echo 'interface: en0'; fi
              else
                echo "route $*" >&3
                if [ "$mode" = failure ]; then return 1; fi
              fi
            }
            fake_scutil() {
              /bin/cat >&3
              if [ "$mode" = failure ]; then return 1; fi
            }
            """;
        shell = shell.Replace(alive, "alive() { test \"$permit\" = 1; }")
            .Replace("/sbin/route", "fake_route").Replace("/sbin/ifconfig", "fake_ifconfig")
            .Replace("/usr/sbin/scutil", "fake_scutil").Replace("/bin/sleep 1", "tick");
        That(!shell.Contains("/sbin/") && !shell.Contains("kill -0") && !shell.Contains("sleep"));
        return await MacTool.RunAsync("/bin/sh", ["-s"], default, prefix + "\nmode=" + mode + "\n" + shell, 3);
    }
    internal static void Add()
    {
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
                That(keys.Length == 2 && keys[0].StartsWith("set State:/Network/Service/CommShare-") && keys[1] == "remove " + keys[0][4..]);
            }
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
