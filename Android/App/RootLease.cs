using System.Net;
using System.Text;
using HwCommShare.Independent;

namespace CommShare.Receiver;

/// <summary>The su command is constant. Validated link metadata travels over the child process's stdin.</summary>
internal sealed class RootLease : IAsyncDisposable
{
    private const string Command = "exec /system/bin/sh /data/adb/modules/commshare_receiver/lease.sh 2>/dev/null";
    private readonly Java.Lang.Process process;
    private readonly StreamReader replies;
    private readonly StreamWriter requests;
    private readonly SemaphoreSlim gate = new(1, 1);
    private volatile bool failed;

    private RootLease()
    {
        using var builder = new Java.Lang.ProcessBuilder("su", "-c", Command);
        process = builder.Start()!;
        replies = new StreamReader(process.InputStream!, Encoding.ASCII, false);
        requests = new StreamWriter(process.OutputStream!, Encoding.ASCII) { AutoFlush = true, NewLine = "\n" };
    }

    internal static async Task<RootLease> OpenAsync(CancellationToken ct)
    {
        RootLease? lease = null;
        try
        {
            lease = new RootLease();
            await lease.Exchange(null, "READY 1", ct, 35);
            return lease;
        }
        catch (ShareError e) when (e.Code is "module-disabled" or "module-flock" or "module-ip")
        {
            lease?.Close();
            throw;
        }
        catch
        {
            lease?.Close();
            ct.ThrowIfCancellationRequested();
            throw new ShareError("module");
        }
    }

    internal async Task<GoLink> AcquireAsync(int uid, GroupInfo g, Func<bool> alive, CancellationToken ct)
    {
        if (uid < 10000 || !GoLink.IsInterface(g.Device)) throw new ShareError("group-config");
        var response = await Exchange($"LINK {uid} {g.Device} {g.Address}", "LINK", ct);
        string[] parts = response.Split(' ');
        if (parts.Length != 4 || !int.TryParse(parts[1], out var idx) || !int.TryParse(parts[3], out var mask))
            throw new ShareError("module-format");
        return new GoLink(g.Device, idx, g.Address, mask, parts[2], g.Ssid, g.Password, g.Frequency, alive);
    }

    internal Task ActivateAsync(MobilePath path, CancellationToken ct) =>
        Exchange("VIA " + path.Phone, "ROUTED", ct);
    internal Task CheckAsync(CancellationToken ct) => Exchange("PING", "OK", ct);

    private async Task<string> Exchange(string? command, string expected, CancellationToken ct, int seconds = 8)
    {
        await gate.WaitAsync(ct);
        try
        {
            if (failed) throw new ShareError("module-ended");
            // Once a command has been issued, finish reading its matching reply
            // even during normal cancellation so END can still be acknowledged.
            var operation = Task.Run(() =>
            {
                if (command != null) requests.WriteLine(command);
                return replies.ReadLine();
            });
            var response = await operation.WaitAsync(TimeSpan.FromSeconds(seconds), command is null ? ct : CancellationToken.None);
            if (response == expected || (expected == "LINK" && response?.StartsWith("LINK ", StringComparison.Ordinal) == true))
                return response;
            failed = true;
            if (response?.StartsWith("ERR ", StringComparison.Ordinal) is true)
                throw new ShareError("module-" + response[4..]);
            throw new ShareError("module-ended");
        }
        catch (Exception e) when (e is not ShareError)
        {
            failed = true;
            ct.ThrowIfCancellationRequested();
            throw new ShareError("module-ended");
        }
        finally { gate.Release(); }
    }

    private void Close()
    {
        try { requests.Dispose(); } catch (Exception) { }
        try
        {
            if (!process.WaitFor(2, Java.Util.Concurrent.TimeUnit.Seconds))
                process.Destroy();
        }
        catch (Exception) { }
        try { replies.Dispose(); } catch (Exception) { }
        process.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (!failed) await Exchange("END", "DONE", CancellationToken.None);
        }
        finally { Close(); }
    }
}
