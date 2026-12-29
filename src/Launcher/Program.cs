// Built with the .NET Framework compiler included in Windows. The desktop,
// pairing, account and engine processes share the packaged .NET 10 runtime.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows.Forms;

[assembly: AssemblyTitle("CommShare")]
[assembly: AssemblyProduct("CommShare")]
[assembly: AssemblyDescription("手机通信共享")]

internal static class Program
{
    private static readonly Assembly Self = Assembly.GetExecutingAssembly();

    [STAThread]
    private static int Main(string[] args)
    {
        bool check = args.Length == 1 && args[0] == "--check-package";
        bool login = args.Length == 1 && args[0] == "--connect-at-login";
        try
        {
            string root = check ? Path.GetTempPath() :
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (String.IsNullOrEmpty(root)) throw new IOException("无法访问本地应用数据目录。");
            string directory, scriptHash;
            using (var files = Self.GetManifestResourceStream("files.sha256"))
            {
                string id = Digest(files).Substring(0, 24);
                files.Position = 0;
                using (var gate = new Mutex(false, @"Local\CommShare.Unpack." + id))
                {
                    try { gate.WaitOne(); } catch (AbandonedMutexException) { }
                    try
                    {
                        directory = Child(Child(Child(root, "CommShare"), "runtime"), id);
                        scriptHash = EnsurePackage(directory, files);
                    }
                    finally { gate.ReleaseMutex(); }
                }
            }
            var start = new ProcessStartInfo(Path.Combine(directory, "CommShare.exe"))
            {
                WorkingDirectory = directory,
                UseShellExecute = false,
                Arguments = check || login ? args[0] : ""
            };
            start.EnvironmentVariables["COMMSHARE_LAUNCHER"] = Self.Location;
            start.EnvironmentVariables["COMMSHARE_PREPARE_SHA256"] = scriptHash;
            using (var app = Process.Start(start))
            {
                if (app == null) throw new IOException("无法启动通信共享。");
                if (!check) return 0;
                app.WaitForExit();
                return app.ExitCode;
            }
        }
        catch (Exception error)
        {
            if (!check)
                MessageBox.Show("无法启动通信共享。请检查可用空间和文件权限，或从发布页重新下载。\n\n" +
                    error.Message, "CommShare", MessageBoxButtons.OK, MessageBoxIcon.Error);
            else Console.Error.WriteLine(error.Message);
            return 1;
        }
    }

    private static string Child(string parent, string name)
    {
        string path = Path.Combine(parent, name);
        var info = Directory.CreateDirectory(path);
        if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException("组件目录不能是链接。");
        return path;
    }

    private static string Digest(Stream input)
    {
        using (var sha = SHA256.Create())
            return BitConverter.ToString(sha.ComputeHash(input)).Replace("-", "");
    }

    private static bool Matches(string path, string expected)
    {
        if (!File.Exists(path)) return false;
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("组件文件不能是链接。");
        using (var stream = File.OpenRead(path)) return Digest(stream) == expected;
    }

    private static string EnsurePackage(string root, Stream manifest)
    {
        var expected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string scriptHash = null;
        using (var reader = new StreamReader(manifest, Encoding.UTF8))
        using (var archive = new ZipArchive(Self.GetManifestResourceStream("app.zip"), ZipArchiveMode.Read))
        {
            string line;
            while ((line = reader.ReadLine()) != null)
            {
                string hash = line.Substring(0, 64);
                string relative = line.Substring(65);
                if (relative == "Prepare.ps1") scriptHash = hash;
                string[] parts = relative.Split('/');
                string parent = root;
                for (int i = 0; i < parts.Length; i++)
                {
                    string name = parts[i];
                    if (name.Length == 0 || name == "." || name == ".." ||
                        name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                        throw new InvalidDataException("组件路径无效。");
                    if (i < parts.Length - 1) parent = Child(parent, name);
                }
                string path = Path.Combine(parent, parts[parts.Length - 1]);
                if (!expected.Add(path)) throw new InvalidDataException("组件清单重复。");
                if (Matches(path, hash)) continue;
                var entry = archive.GetEntry(relative);
                if (entry == null) throw new InvalidDataException("组件缺失。");
                // A power loss must not leave an unexpected file in a runnable directory.
                string temp = Path.Combine(Path.GetDirectoryName(root), Path.GetRandomFileName());
                try
                {
                    using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write))
                    using (var input = entry.Open()) input.CopyTo(output);
                    if (!Matches(temp, hash)) throw new InvalidDataException("组件校验失败。");
                    if (File.Exists(path)) File.Replace(temp, path, null);
                    else File.Move(temp, path);
                }
                finally { File.Delete(temp); }
            }
        }
        if (scriptHash == null) throw new InvalidDataException("缺少共享准备脚本。");
        RejectExtraFiles(root, expected);
        return scriptHash;
    }

    private static void RejectExtraFiles(string directory, HashSet<string> expected)
    {
        foreach (var item in new DirectoryInfo(directory).EnumerateFileSystemInfos())
        {
            if ((item.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("组件目录包含链接。");
            if (item is DirectoryInfo) RejectExtraFiles(item.FullName, expected);
            else if (!expected.Contains(item.FullName))
                throw new IOException("请关闭应用并清理组件缓存：" + directory);
        }
    }
}
