using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Security.Principal;

namespace CommShare.Desktop;

internal sealed class SharingGrant : IDisposable
{
    private NamedPipeServerStream? pipe;
    private Process? setup;
    internal bool Ready => pipe?.IsConnected == true && setup is { HasExited: false } && !Preparing;
    internal bool Preparing { get; private set; }

    internal async Task PrepareAsync()
    {
        if (Ready || Preparing) return;
        Dispose();
        Preparing = true;
        Guid ticket = Guid.NewGuid();
        pipe = new NamedPipeServerStream("CommShare-" + ticket.ToString("N"), PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            string script = Path.Combine(AppContext.BaseDirectory, "Prepare.ps1");
            // Recheck the packaged script immediately before elevation and lock it
            // until the engine handshake completes, even if the tray has been open for hours.
            using var scriptFile = File.OpenRead(script);
            if (Environment.GetEnvironmentVariable("COMMSHARE_PREPARE_SHA256") is { } expected &&
                Convert.ToHexString(SHA256.HashData(scriptFile)) != expected)
                throw new InvalidDataException("共享组件已更改，请退出后重新打开 CommShare。");
            var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell/v1.0/powershell.exe"))
            { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden, WorkingDirectory = Environment.SystemDirectory };
            foreach (string arg in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File",
                script, "-Ticket", ticket.ToString("N"), "-OwnerPid",
                Environment.ProcessId.ToString(), "-OwnerSid", identity.User!.Value, "-QuickSettings" }) start.ArgumentList.Add(arg);
            var launched = await Task.Run(() => Process.Start(start)) ?? throw new IOException("无法启动授权程序。");
            if (pipe is null) { launched.Dispose(); throw new ObjectDisposedException(nameof(SharingGrant)); }
            setup = launched;
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            var connected = pipe.WaitForConnectionAsync(timeout.Token);
            var exit = setup.WaitForExitAsync(timeout.Token);
            if (await Task.WhenAny(connected, exit) == exit) throw new IOException("共享组件准备失败，请使用当前 Windows 账户授权。");
            await connected;
            byte[] ready = new byte[1];
            await pipe.ReadExactlyAsync(ready, timeout.Token);
            if (ready[0] != 1) throw new IOException("共享组件未就绪。");
        }
        catch { Dispose(); throw; }
        finally { Preparing = false; }
    }

    internal void Start(Guid id, bool requireAccountProof = false)
    {
        if (!Ready) throw new InvalidOperationException("请先准备共享。");
        Span<byte> request = stackalloc byte[17];
        request[0] = requireAccountProof ? (byte)3 : (byte)1;
        id.TryWriteBytes(request[1..]);
        pipe!.Write(request);
    }

    internal void Stop() { if (Ready) pipe!.WriteByte(2); }
    internal void SetRoutePreference(string mode)
    {
        if (!Ready) return;
        byte cmd = mode switch { "wifi" => 5, "phone" => 6, _ => 4 };
        pipe!.WriteByte(cmd);
    }
    public void Dispose()
    {
        pipe?.Dispose();
        pipe = null;
        setup?.Dispose();
        setup = null;
    }
}
