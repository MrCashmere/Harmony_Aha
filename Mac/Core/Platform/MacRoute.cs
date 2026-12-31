using System.ComponentModel;
using System.Net;
using System.Net.Sockets;

namespace CommShare.Mac;

// Darwin's route(8) may exit 0 after an unsuccessful RTM_GET. In particular,
// when a static address is still pending the only output can be a warning on
// stderr. Absence is expected then. An unreadable table is never permission
// to install a default route. All callers, including the helper, use LC_ALL=C.
internal static class MacRoute
{
    private static readonly string[] NoEntry =
    [
        "route: writing to routing socket: not in table",
        "route: writing to routing socket: No such process",
        "route: writing to routing socket: Network is unreachable",
        "route: message indicates error 3: No such process",
        "route: message indicates error 51: Network is unreachable"
    ];
    // No command output or phone input is interpolated into the shell.
    internal static string MissingPatterns => string.Join('|', NoEntry.Select(message => $"'{message}'"));

    internal static Task<PathInfo?> QueryAsync(IPAddress? destination, RouteTarget target, CancellationToken token) =>
        ResolveAsync(target, ct => MacTool.RunAsync("/sbin/route", ["-n", "get", destination?.ToString() ?? "default"],
            ct, timeoutSeconds: 2, captureError: true), token);

    internal static async Task<PathInfo?> ResolveAsync(RouteTarget target, Func<CancellationToken, Task<CommandResult>> read,
        CancellationToken token)
    {
        for (int attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var result = await read(token);
                token.ThrowIfCancellationRequested();
                return Parse(result, target);
            }
            catch (ShareException e) when (e.Route?.State == RouteState.NoInterface && attempt < 2)
            {
                // During association the kernel may briefly omit RTA_IFP.
                await Task.Delay(80, token);
            }
            catch (TimeoutException)
            {
                throw new RouteDetails(target, RouteState.Timeout).Failure(Fault.RouteUnreadable);
            }
            catch (Exception e) when (e is Win32Exception or IOException or UnauthorizedAccessException)
            {
                throw new RouteDetails(target, e is UnauthorizedAccessException ? RouteState.Denied :
                    RouteState.Unreadable).Failure(Fault.RouteUnreadable);
            }
        }
    }

    internal static PathInfo? Parse(CommandResult result, RouteTarget target)
    {
        ShareException Unknown(RouteState reason = RouteState.Unreadable) =>
            new RouteDetails(target, reason).Failure(Fault.RouteUnreadable);

        string output = result.Output.Trim();
        string error = result.Error.Trim();
        bool headingOnly = output.StartsWith("route to:", StringComparison.Ordinal) &&
            !output.Contains('\n') && !output.Contains('\r');
        if (result.ExitCode is 0 or 1 && ((output.Length == 0 || headingOnly) && NoEntry.Contains(error) ||
            error.Length == 0 && NoEntry.Contains(output)))
            return null;
        if (error.Contains("Operation not permitted", StringComparison.Ordinal) ||
            error.Contains("Permission denied", StringComparison.Ordinal))
            throw Unknown(RouteState.Denied);
        if (result.ExitCode != 0 || error.Length != 0)
            throw Unknown();

        string? name = null, nextHop = null, flags = null;
        foreach (var line in output.Split('\n', StringSplitOptions.TrimEntries))
        {
            if (line.StartsWith("interface:", StringComparison.Ordinal))
                name = name == null ? line[10..].Trim() : throw Unknown();
            else if (line.StartsWith("gateway:", StringComparison.Ordinal))
                nextHop = nextHop == null ? line[8..].Trim() : throw Unknown();
            else if (line.StartsWith("flags:", StringComparison.Ordinal))
                flags = flags == null ? line[6..].Trim() : throw Unknown();
        }
        // route(8) prints flags after the interface. A partial write that
        // stopped at the interface cannot establish a usable route.
        if (flags == null)
            throw Unknown(string.IsNullOrEmpty(name) ? RouteState.NoInterface : RouteState.Unreadable);
        if (!flags.StartsWith('<') || !flags.EndsWith('>'))
            throw Unknown();
        string[] bits = flags[1..^1].Split(',', StringSplitOptions.TrimEntries);
        if (bits.Contains("REJECT") || bits.Contains("BLACKHOLE"))
            throw new RouteDetails(target, RouteState.Blocked).Failure(Fault.RouteBlocked);
        if (string.IsNullOrEmpty(name))
            throw Unknown(RouteState.NoInterface);
        if (name.Length > 31 || name.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-' or '.')) ||
            !bits.Contains("UP"))
            throw Unknown();

        // On-link entries can omit the gateway, or name the link layer.
        // Never silently treat an unrecognised gateway as a direct path.
        IPAddress? gateway = null;
        if (nextHop != null && !LinkLayer(nextHop))
        {
            if (!IPAddress.TryParse(nextHop, out gateway) || gateway.AddressFamily != AddressFamily.InterNetwork ||
                gateway.ToString() != nextHop || gateway.Equals(IPAddress.Any))
                throw Unknown();
        }
        if (bits.Contains("GATEWAY") && gateway == null)
            throw Unknown();
        return new(name, gateway);
    }

    private static bool LinkLayer(string value) =>
        value.StartsWith("link#", StringComparison.Ordinal) && value.Length > 5 && value[5..].All(char.IsAsciiDigit) ||
        value.Split(':') is { Length: 6 } bytes && bytes.All(p => p.Length is 1 or 2 && p.All(char.IsAsciiHexDigit));
}
