using System.ComponentModel;
using System.Text.Json.Serialization;

namespace CommShare.Mac;

[JsonConverter(typeof(JsonStringEnumConverter<InboundPolicy>))]
internal enum InboundPolicy { Unchecked, Unknown, Off, BlockAll, AppBlocked, NoBlockReported }

// A rule is evidence of a setting, not of a specific connection being
// dropped. Never enumerate other apps, elevate, or change firewall policy.
internal static class MacInboundPolicy
{
    private const string Tool = "/usr/libexec/ApplicationFirewall/socketfilterfw";
    private const string Executable = "/Contents/MacOS/CommShareMac";

    internal static async Task<InboundPolicy> CurrentAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsMacOS()) return InboundPolicy.Unchecked;
        try
        {
            if (Environment.ProcessPath is not { } path) return InboundPolicy.Unknown;
            return await InspectAsync(path, (args, ct) =>
                MacTool.RunAsync(Tool, args, ct, timeoutSeconds: 1, captureError: true), token);
        }
        catch (Exception e) when (e is Win32Exception or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            token.ThrowIfCancellationRequested();
            return InboundPolicy.Unknown;
        }
    }

    internal static async Task<InboundPolicy> InspectAsync(string path,
        Func<string[], CancellationToken, Task<CommandResult>> read, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!Path.IsPathFullyQualified(path) || !path.EndsWith(".app" + Executable, StringComparison.Ordinal) ||
            path.Any(char.IsControl))
            return InboundPolicy.Unknown;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(2));
        async Task<string> Get(params string[] args)
        {
            var output = await read(args, limit.Token);
            limit.Token.ThrowIfCancellationRequested();
            if (output.ExitCode != 0 || output.Error.Trim().Length != 0 || output.Output.Length > 4096)
                return "";
            var line = output.Output.Trim();
            return line.Any(char.IsControl) ? "" : line;
        }

        try
        {
            var global = await Get("--getglobalstate");
            if (global == "Firewall is disabled. (State = 0)")
                return InboundPolicy.Off;
            if (global is "Firewall is blocking all non-essential incoming connections. (State = 2)" or
                "Firewall is enabled and is blocking all non-essential incoming connections. (State = 2)" or
                "Firewall is set to block all non-essential incoming connections. (State = 2)" || BlocksAll(global))
                return InboundPolicy.BlockAll;
            if (global != "Firewall is enabled. (State = 1)")
                return InboundPolicy.Unknown;
            var all = await Get("--getblockall");
            if (BlocksAll(all)) return InboundPolicy.BlockAll;
            // A rule for the app and a rule for its executable can differ.
            bool bothReported = true;
            foreach (string target in new[] { path, path[..^Executable.Length] })
            {
                var line = (await Get("--getappblocked", target)).TrimEnd('.');
                if (line == $"Incoming connection to {target} is blocked" ||
                    line == $"The application {target} is blocked from incoming connections" ||
                    line == "Incoming connection to the application is blocked")
                    return InboundPolicy.AppBlocked;
                bothReported &= line == $"Incoming connection to {target} is permitted" ||
                    line == $"The application {target} is permitted to receive incoming connections" ||
                    line == "Incoming connection to the application is permitted";
            }
            return bothReported && all.TrimEnd('.') is ("Block all DISABLED!" or "Firewall has block all state set to disabled" or
                "Firewall is not blocking all non-essential incoming connections" or "Firewall is set to allow all incoming connections")
                ? InboundPolicy.NoBlockReported : InboundPolicy.Unknown;
        }
        catch (Exception e) when (e is TimeoutException or OperationCanceledException or Win32Exception or
            IOException or UnauthorizedAccessException or ShareException or InvalidOperationException or NotSupportedException)
        {
            token.ThrowIfCancellationRequested();
            return InboundPolicy.Unknown;
        }
    }

    private static bool BlocksAll(string line) => line.TrimEnd('.') is "Block all ENABLED!" or
        "Firewall is blocking all non-essential incoming connections" or
        "Firewall is set to block all non-essential incoming connections";
}
