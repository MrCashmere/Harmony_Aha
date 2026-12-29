using System.Diagnostics;
using System.Net.Http;
using System.Security.Cryptography;
using Microsoft.Win32;

namespace CommShare.Desktop;

internal static class NpcapSetup
{
    private const string Website = "https://npcap.com/#download";
    private const string Installer = "https://npcap.com/dist/npcap-1.90.exe";
    private const string Sha256 = "682B57E1C05EF375931975C9D6DED40888F4BFDF9F4B11571E654F962F1199B6";

    internal static bool Installed
    {
        get
        {
            string system = Environment.SystemDirectory;
            return File.Exists(Path.Combine(system, "Npcap", "wpcap.dll")) &&
                File.Exists(Path.Combine(system, "Npcap", "Packet.dll")) &&
                Registry.GetValue(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\npcap", "Start", null)
                    is >= 0 and < 4;
        }
    }

    internal static async Task InstallAsync(IWin32Window owner, Action<string> status, CancellationToken token)
    {
        if (Installed) return;
        var download = new TaskDialogButton("下载并安装");
        var website = new TaskDialogButton("查看官网");
        var page = new TaskDialogPage
        {
            Caption = "CommShare",
            Heading = "安装 Npcap 网络驱动",
            Text = "通信共享需要 Npcap 处理 Wi-Fi 直连流量。将从 npcap.com 下载 1.90 版，校验后打开官方安装向导。请按提示确认许可和管理员授权。\n\n免费版有使用数量限制，详情请查看官网。",
            Buttons = { download, website, TaskDialogButton.Cancel },
            DefaultButton = download,
            AllowCancel = true,
            SizeToContent = true
        };
        var answer = TaskDialog.ShowDialog(owner, page);
        if (answer == website)
        {
            Process.Start(new ProcessStartInfo(Website) { UseShellExecute = true })?.Dispose();
            return;
        }
        if (answer != download) return;

        status("正在从官网下载 Npcap…");
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromSeconds(60),
            MaxResponseContentBufferSize = 4 * 1024 * 1024
        };
        byte[] data = await client.GetByteArrayAsync(Installer, token);
        if (Convert.ToHexString(SHA256.HashData(data)) != Sha256)
            throw new InvalidDataException("Npcap 下载校验失败。");
        var folder = Directory.CreateTempSubdirectory("CommShare-Npcap-");
        string path = Path.Combine(folder.FullName, "npcap-1.90.exe");
        try
        {
            await using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                await output.WriteAsync(data, token);
            // Keep the verified file read-locked until Windows has opened it.
            using var locked = File.OpenRead(path);
            if (Convert.ToHexString(await SHA256.HashDataAsync(locked, token)) != Sha256)
                throw new InvalidDataException("Npcap 安装包校验失败。");
            token.ThrowIfCancellationRequested();
            status("请完成 Npcap 安装向导");
            using var setup = await Task.Run(() => Process.Start(new ProcessStartInfo(path)
            {
                UseShellExecute = true, WorkingDirectory = folder.FullName
            }), token) ?? throw new IOException("无法运行 Npcap 安装向导。");
            await setup.WaitForExitAsync(token);
            if (!Installed) status("未检测到 Npcap，请重试或查看官网");
        }
        finally
        {
            try { File.Delete(path); folder.Delete(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}
