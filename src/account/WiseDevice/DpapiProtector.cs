using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace HonorHardware.WiseDevice;

/// <summary>Current-user DPAPI protection with no UI prompt.</summary>
internal static class DpapiProtector
{
    private const uint UiForbidden = 1;

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int Length;
        public IntPtr Data;
    }

    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(
        ref DataBlob input,
        [MarshalAs(UnmanagedType.LPWStr)] string? description,
        IntPtr optionalEntropy,
        IntPtr reserved,
        IntPtr prompt,
        uint flags,
        out DataBlob output);

    [DllImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(
        ref DataBlob input,
        IntPtr description,
        IntPtr optionalEntropy,
        IntPtr reserved,
        IntPtr prompt,
        uint flags,
        out DataBlob output);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr memory);

    public static byte[] Protect(byte[] plaintext, string description)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("WiseDevice secret storage requires Windows DPAPI.");
        ArgumentNullException.ThrowIfNull(plaintext);
        return Transform(plaintext, protect: true, description, maximumOutputBytes: 16 * 1024 * 1024);
    }

    public static byte[] Unprotect(byte[] ciphertext, int maximumPlaintextBytes)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("WiseDevice secret storage requires Windows DPAPI.");
        ArgumentNullException.ThrowIfNull(ciphertext);
        return Transform(ciphertext, protect: false, description: null, maximumOutputBytes: maximumPlaintextBytes);
    }

    private static byte[] Transform(byte[] input, bool protect, string? description, int maximumOutputBytes)
    {
        GCHandle pinned = GCHandle.Alloc(input, GCHandleType.Pinned);
        var output = new DataBlob();
        try
        {
            var blob = new DataBlob { Length = input.Length, Data = pinned.AddrOfPinnedObject() };
            bool succeeded = protect
                ? CryptProtectData(ref blob, description, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, UiForbidden, out output)
                : CryptUnprotectData(ref blob, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, UiForbidden, out output);
            if (!succeeded)
                throw new CryptographicException("Windows user data protection failed.",
                    new Win32Exception(Marshal.GetLastWin32Error()));
            if (output.Length <= 0 || output.Length > maximumOutputBytes || output.Data == IntPtr.Zero)
                throw new InvalidDataException("Protected secret output length is invalid.");

            byte[] result = new byte[output.Length];
            Marshal.Copy(output.Data, result, 0, output.Length);
            return result;
        }
        finally
        {
            if (output.Data != IntPtr.Zero)
                LocalFree(output.Data);
            pinned.Free();
        }
    }
}
