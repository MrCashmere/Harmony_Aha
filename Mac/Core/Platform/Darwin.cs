using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace CommShare.Mac;

internal static class Darwin
{
    internal const string Lib = "libCommShareNative.dylib";
    [DllImport(Lib)] private static extern int cs_permission(int kind, int request);
    [DllImport("/usr/lib/libSystem.B.dylib")] internal static extern uint geteuid();
    internal static async Task AuthorizeAsync(bool bluetooth, CancellationToken token, bool prompt = true)
    {
        var until = Environment.TickCount64 + 55000;
        bool request = prompt;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            int result = cs_permission(bluetooth ? 1 : 2, request ? 1 : 0);
            request = false;
            if (result == 1)
                return;
            if (result == 3)
                throw new ShareException(Fault.RadioOff);
            if (result != 0 || !prompt || Environment.TickCount64 >= until)
                throw new ShareException(bluetooth ? Fault.RadioPermission : Fault.Location);
            await Task.Delay(300, token);
        }
    }
}

internal sealed class Keychain : ISecretStore
{
    [DllImport(Darwin.Lib)] private static extern int cs_secret_read(Slot slot, [Out] byte[] buffer, int capacity, out int length);
    [DllImport(Darwin.Lib)] private static extern int cs_secret_save(Slot slot, byte[] data, int length);
    [DllImport(Darwin.Lib)] private static extern int cs_secret_delete(Slot slot);
    public byte[]? Read(Slot slot)
    {
        byte[] buffer = new byte[16384];
        try
        {
            int code = cs_secret_read(slot, buffer, buffer.Length, out int length);
            if (code == -25300)
                return null;
            if (code != 0 || length <= 0 || length > buffer.Length)
                throw new ShareException(Fault.Keychain);
            return buffer.AsSpan(0, length).ToArray();
        }
        finally { CryptographicOperations.ZeroMemory(buffer); }
    }
    public void Save(Slot slot, byte[] bytes)
    {
        if (cs_secret_save(slot, bytes, bytes.Length) != 0)
            throw new ShareException(Fault.Keychain);
    }
    public void Delete(Slot slot)
    {
        if (cs_secret_delete(slot) != 0)
            throw new ShareException(Fault.Keychain);
    }
}
