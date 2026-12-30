using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace CommShare.Desktop;

// A same-user ShellHost may poll the presentation byte or request one of the two
// explicit actions. This channel never reaches the privileged engine or pairing files.
internal sealed class QuickTileChannel(Func<bool, byte> state, Action<bool> request) : IDisposable
{
    private readonly CancellationTokenSource lifetime = new();
    private NamedPipeServerStream? server;

    internal async Task RunAsync()
    {
        using var self = Process.GetCurrentProcess();
        using var identity = WindowsIdentity.GetCurrent();
        string userSid = identity.User!.Value;
        string name = $"CommShare.MobileData.v1.{self.SessionId}";
        var token = lifetime.Token;
        var data = new byte[1];
        while (!token.IsCancellationRequested)
        {
            try
            {
                using var pipe = CreateSameUserPipe(name, userSid);
                server = pipe;
                await pipe.WaitForConnectionAsync(token);
                if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out int pid)) continue;
                using var peer = Process.GetProcessById(pid);
                if (peer.SessionId != self.SessionId || !string.Equals(peer.MainModule?.FileName,
                        Path.Combine(Environment.SystemDirectory, "ShellHost.exe"), StringComparison.OrdinalIgnoreCase)) continue;
                bool extended = false;
                while (await pipe.ReadAsync(data, token) == 1)
                {
                    if (data[0] > 3 || token.IsCancellationRequested) break;
                    // Only an explicit extended poll opts this connection into the two activity bits.
                    if (data[0] == 3) extended = true;
                    if (data[0] is 1 or 2 && ShellLayout.ActivePanel() is var panel && panel != 0 &&
                        GetWindowThreadProcessId(panel, out int owner) != 0 && owner == pid && !peer.HasExited)
                        request(data[0] == 1);
                    data[0] = state(extended);
                    await pipe.WriteAsync(data, token);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception
                or ArgumentException or InvalidOperationException)
            {
                if (!token.IsCancellationRequested) await Task.Delay(750);
            }
            finally { server = null; }
        }
    }

    public void Dispose()
    {
        lifetime.Cancel();
        server?.Dispose();
        lifetime.Dispose();
    }

    private static NamedPipeServerStream CreateSameUserPipe(string pipeName, string userSid)
    {
        string sddl = $"D:P(A;;GA;;;SY)(A;;GA;;;BA)(A;;GA;;;{userSid})S:(ML;;NW;;;ME)";
        if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(sddl, 1, out nint sd, out _))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            var sa = new SecurityAttributes
            {
                nLength = Marshal.SizeOf<SecurityAttributes>(),
                lpSecurityDescriptor = sd,
                bInheritHandle = 0
            };
            // PIPE_ACCESS_DUPLEX(3) | FILE_FLAG_FIRST_PIPE_INSTANCE(0x00080000) | FILE_FLAG_OVERLAPPED(0x40000000)
            // PIPE_TYPE_BYTE(0) | PIPE_READMODE_BYTE(0) | PIPE_WAIT(0) | PIPE_REJECT_REMOTE_CLIENTS(8)
            SafePipeHandle handle = CreateNamedPipeW(@"\\.\pipe\" + pipeName, 0x40080003U, 0x00000008U, 1, 64, 64, 0, ref sa);
            if (handle.IsInvalid)
            {
                int err = Marshal.GetLastWin32Error();
                handle.Dispose();
                throw new Win32Exception(err);
            }
            return new NamedPipeServerStream(PipeDirection.InOut, isAsync: true, isConnected: false, handle);
        }
        finally { LocalFree(sd); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        public int nLength;
        public nint lpSecurityDescriptor;
        public int bInheritHandle;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafePipeHandle CreateNamedPipeW(
        string lpName, uint dwOpenMode, uint dwPipeMode, uint nMaxInstances,
        uint nOutBufferSize, uint nInBufferSize, uint nDefaultTimeOut, ref SecurityAttributes lpSecurityAttributes);
    [DllImport("kernel32.dll")] private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out int pid);
    [DllImport("kernel32.dll")] private static extern nint LocalFree(nint memory);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(string sddl, uint revision, out nint sd, out uint size);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out int pid);
}
