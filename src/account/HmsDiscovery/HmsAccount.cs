using Microsoft.Win32;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace HmsDiscovery;

// Read-only local HMS session. No authorization code, stored account payload,
// cloud request or long-lived identifier is required for nearby discovery.
internal sealed class HmsAccount
{
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate uint LoginStatus();
    [UnmanagedFunctionPointer(CallingConvention.Winapi, CharSet = CharSet.Ansi)]
    private delegate uint AccountChanged(string uid);

    private readonly LoginStatus loggedIn;
    private readonly AccountChanged changed;
    internal string Version { get; }
    private static readonly Lazy<HmsAccount> Instance = new(() => new HmsAccount());

    private HmsAccount()
    {
        string installed = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Huawei", "HMS Core");
        string? local = ResolveKit();
        string core = local == null ? installed : Path.GetFullPath(local);
        string kit = local == null ? Path.Combine(installed, "kits", "com.huawei.account") : core;
        // For the developer package outside Program Files, pin only the three
        // Authenticode-verified dependencies. Do not search the other SDK DLLs.
        nint Load(string path, params string[] digests)
        {
            using var file = File.OpenRead(path);
            if (local != null)
            {
                string actual = Convert.ToHexString(SHA256.HashData(file));
                if (!digests.Contains(actual, StringComparer.OrdinalIgnoreCase))
                    throw new InvalidDataException("本地账号 SDK 文件与已验证的华为签名版本不匹配。");
            }
            return NativeLibrary.Load(path, typeof(HmsAccount).Assembly, DllImportSearchPath.System32);
        }
        Load(Path.Combine(core, "hmscore_ipcmessage.dll"),
            "28A8D8BEF9EABF45147BE07DB9EFF98E979AB0B39A5591AE1BDC77BE51405F80",
            "A2A8D9BF119E3A929589280E33F6B1D6C90104ADED1C901F52C53E1F183B5B80",
            "9643A6BE4FABDFB347FBB7571F885A071480EBCA649D0D782D560328561795F0");
        Load(Path.Combine(core, "hmscore_base.dll"),
            "8F7726ABF8B4C8BEE6FA6196FDF138B6D0A04799F7EB43AD4081229FA4549C93",
            "050D8A7D395A558FAF91386B2113EF9E714E5E734B9985A6DC3B6F44E49807A8",
            "7A72161CD506CC6A1241212CABE46797F39F4030EF66663B4109EBD788A8FF87");
        string sdk = Path.Combine(kit, "HWAccountSdk.dll");
        nint handle = Load(sdk,
            "9BF65DF436CDD80C182A0F86407AF18A924F84698C57733C85C9C8BFF27CC9E9",
            "92780145B11F007403957D79277FF9356D9E853CA4D17E54F65357C27FE4A0B1",
            "3502B6CA5AAA5C8B0E2E840D8C6D8B66B10B6293E3C571BC30EEC85A6871D61F");
        loggedIn = Marshal.GetDelegateForFunctionPointer<LoginStatus>(NativeLibrary.GetExport(handle, "IsAccountLoggedIn"));
        changed = Marshal.GetDelegateForFunctionPointer<AccountChanged>(NativeLibrary.GetExport(handle, "HasAccountChanged"));
        Version = FileVersionInfo.GetVersionInfo(sdk).FileVersion ?? "unknown";
    }

    internal static HmsAccount Current => Instance.Value;

    private static string? ResolveKit()
    {
        string? configured = Environment.GetEnvironmentVariable("HUAWEI_ACCOUNT_SDK_DIR");
        if (!string.IsNullOrWhiteSpace(configured))
        {
            if (!Path.IsPathFullyQualified(configured)) throw new IOException("HMS SDK 目录需要绝对路径。");
            return configured;
        }
        // Only accept the exact reviewed SDK build. Never copy another app's
        // configuration, search PATH or load arbitrary DLLs from the working directory.
        foreach (var root in new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86 })
        {
            string baseDir = Environment.GetFolderPath(root);
            if (string.IsNullOrWhiteSpace(baseDir)) continue;
            string pcManager = Path.Combine(baseDir, "Huawei", "PCManager");
            if (IsSupportedKit(pcManager)) return pcManager;
            string versionsDir = Path.Combine(baseDir, "OpenMagicHub", "versions");
            if (Directory.Exists(versionsDir))
            {
                try
                {
                    foreach (var version in Directory.EnumerateDirectories(versionsDir)
                        .OrderByDescending(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
                    {
                        string candidate = Path.Combine(version, "runtime", "remote-share", "account-sdk");
                        if (IsSupportedKit(candidate)) return candidate;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        // In-repo development builds (including self-contained outputs under CommShare\out)
        // can locate the reviewed repository SDK when the repository marker exists.
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            string path = Path.Combine(dir.FullName, "analysis", "packages", "huawei");
            if ((File.Exists(Path.Combine(dir.FullName, "src", "account", "HmsDiscovery", "HmsDiscovery.csproj")) ||
                 File.Exists(Path.Combine(dir.FullName, "src", "HmsDiscovery", "HmsDiscovery.csproj"))) &&
                IsSupportedKit(path)) return path;
        }
        return null;
    }

    private static bool IsSupportedKit(string path)
    {
        string sdk = Path.Combine(path, "HWAccountSdk.dll");
        return File.Exists(sdk) && FileVersionInfo.GetVersionInfo(sdk).FileVersion == "6.4.0.300" &&
            File.Exists(Path.Combine(path, "HMSCoreConfig.json")) &&
            File.Exists(Path.Combine(path, "hmscore_base.dll")) &&
            File.Exists(Path.Combine(path, "hmscore_ipcmessage.dll"));
    }

    internal static string? SelectAccount(IEnumerable<string> names, uint status, Func<string, uint> check)
    {
        if (status != 0) return null;
        var accounts = names.Where(n => n.Length is >= 6 and <= 32 && n.All(char.IsAsciiDigit))
            .Where(n => check(n) == 0).Take(2).ToArray();
        if (accounts.Length != 1) return null;
        if (check("9999999999999999999") != 11 || check(accounts[0]) != 0) return null;
        return accounts[0];
    }

    internal byte[] ReadDigest()
    {
        uint status = loggedIn();
        if (status == 9)
            throw new IOException($"HMS 官方 SDK {Version} 返回 9，无法核验登录。请检查本机是否有兼容的官方账号 SDK。已关闭账号筛选，可使用普通 discover。");
        if (status != 0) throw new IOException($"HMS 官方 SDK {Version} 返回 {status}，请检查登录状态。");
        using var key = Registry.CurrentUser.OpenSubKey(@"SOFTWARE\Huawei\HMS Core\HWID");
        var account = SelectAccount(key?.GetValueNames() ?? [], status, n => changed(n))
            ?? throw new IOException("HMS 找不到唯一可用的账号记录，已停止账号匹配。");
        Span<byte> uid = stackalloc byte[32];
        try { return SHA256.HashData(uid[..Encoding.ASCII.GetBytes(account, uid)]); }
        finally { CryptographicOperations.ZeroMemory(uid); }
    }

    internal static string Error(Exception error) => error switch
    {
        InvalidDataException => "HMS 账号 SDK 文件与已验证的华为签名版本不匹配。",
        IOException when error.Message.StartsWith("HMS ", StringComparison.Ordinal) => error.Message,
        _ => $"HMS 账号 SDK 不可用（{error.GetType().Name}）。"
    };
}
