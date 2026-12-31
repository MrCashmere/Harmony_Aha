using System.Security.Cryptography;
using System.Text;
using Android.Security.Keystore;
using HwCommShare.Independent;
using Java.Security;
using Javax.Crypto;
using Javax.Crypto.Spec;
using Cipher = Javax.Crypto.Cipher;
using CipherMode = Javax.Crypto.CipherMode;

namespace CommShare.Receiver;

/// <summary>Separate, non-exportable AndroidKeyStore AES key for each pairing.</summary>
internal sealed class KeyVault(string address) : IPrivateStore
{
    private const string Provider = "AndroidKeyStore";
    private readonly string alias = "dev.commshare.receiver.v1." +
        Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(address.ToUpperInvariant())));

    private static KeyStore Store()
    {
        var storage = KeyStore.GetInstance(Provider)!;
        storage.Load(null);
        return storage;
    }

    private IKey Key(bool create)
    {
        using var storage = Store();
        if (storage.GetKey(alias, null) is { } existing) return existing;
        if (!create) throw new ShareError("keystore");
        using var generator = KeyGenerator.GetInstance("AES", Provider)!;
        using var builder = new KeyGenParameterSpec.Builder(alias, KeyStorePurpose.Encrypt | KeyStorePurpose.Decrypt);
        builder.SetBlockModes("GCM");
        builder.SetEncryptionPaddings("NoPadding");
        builder.SetKeySize(256);
        using var spec = builder.Build();
        generator.Init(spec);
        return generator.GenerateKey()!;
    }

    public void Delete()
    {
        using var storage = Store();
        if (storage.ContainsAlias(alias)) storage.DeleteEntry(alias);
    }

    public byte[] Seal(byte[] clear)
    {
        using var cipher = Cipher.GetInstance("AES/GCM/NoPadding")!;
        using var key = Key(true);
        cipher.Init(CipherMode.EncryptMode, key);
        byte[] nonce = cipher.GetIV()!;
        if (nonce.Length != 12) throw new ShareError("keystore");
        byte[] sealedBytes = cipher.DoFinal(clear)!;
        return [.. nonce, .. sealedBytes];
    }

    public byte[] Open(byte[] sealedBytes)
    {
        if (sealedBytes.Length <= 28) throw new InvalidDataException();
        using var cipher = Cipher.GetInstance("AES/GCM/NoPadding")!;
        using var key = Key(false);
        using var spec = new GCMParameterSpec(128, sealedBytes, 0, 12);
        cipher.Init(CipherMode.DecryptMode, key, spec);
        return cipher.DoFinal(sealedBytes, 12, sealedBytes.Length - 12)!;
    }
}
