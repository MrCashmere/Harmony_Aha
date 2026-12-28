using System.Security.Cryptography;
using System.Text;

namespace HonorHardware.WiseDevice;

/// <summary>
/// A clean-room P-256 device identity. The public key is the 64-byte X||Y value used by
/// the WiseDevice/OpenHarmony identity fields; the 32-byte private scalar never leaves
/// the DPAPI-backed store in plaintext on disk.
/// </summary>
public sealed class WiseDeviceIdentity
{
    public const int PublicKeySize = 64;
    public const int PrivateKeySize = 32;

    private readonly byte[] publicKey;
    private readonly byte[] privateKey;

    private WiseDeviceIdentity(string uniqueId, byte[] publicKey, byte[] privateKey, DateTimeOffset createdUtc)
    {
        UniqueId = uniqueId;
        this.publicKey = publicKey;
        this.privateKey = privateKey;
        CreatedUtc = createdUtc;
    }

    public string UniqueId { get; }
    public DateTimeOffset CreatedUtc { get; }
    public string PublicKeyHex => Convert.ToHexString(publicKey);
    public byte[] PublicKey => (byte[])publicKey.Clone();

    public static WiseDeviceIdentity CreateNew(string? uniqueId = null)
    {
        if (uniqueId is not null)
        {
            if (string.IsNullOrWhiteSpace(uniqueId) || uniqueId.Contains('\0'))
                throw new ArgumentException("UniqueId must be a non-empty string without NUL.", nameof(uniqueId));
        }
        else
        {
            uniqueId = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        }

        using ECDsa ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        ECParameters parameters = ecdsa.ExportParameters(includePrivateParameters: true);
        byte[] x = Pad(parameters.Q.X, 32, "X");
        byte[] y = Pad(parameters.Q.Y, 32, "Y");
        byte[] d = Pad(parameters.D, PrivateKeySize, "D");
        var publicKey = new byte[PublicKeySize];
        x.CopyTo(publicKey.AsSpan(0, 32));
        y.CopyTo(publicKey.AsSpan(32, 32));
        return new WiseDeviceIdentity(uniqueId, publicKey, d, DateTimeOffset.UtcNow);
    }

    internal byte[] ExportPrivateKey() => (byte[])privateKey.Clone();

    internal byte[] DeriveSharedSecretX(ReadOnlySpan<byte> peerPublicKey)
    {
        byte[] privateScalar = ExportPrivateKey();
        try
        {
            return WiseDeviceP256.AgreeX(privateScalar, peerPublicKey);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(privateScalar);
        }
    }

    internal static WiseDeviceIdentity FromMaterial(
        string uniqueId,
        byte[] publicKey,
        byte[] privateKey,
        DateTimeOffset createdUtc)
    {
        if (string.IsNullOrWhiteSpace(uniqueId) || uniqueId.Contains('\0'))
            throw new ArgumentException("UniqueId must be a non-empty string without NUL.", nameof(uniqueId));
        if (publicKey is null || publicKey.Length != PublicKeySize)
            throw new ArgumentException("P-256 public key must be 64 bytes of X||Y.", nameof(publicKey));
        if (privateKey is null || privateKey.Length != PrivateKeySize)
            throw new ArgumentException("P-256 private scalar must be 32 bytes.", nameof(privateKey));

        ValidatePair(publicKey, privateKey);
        return new WiseDeviceIdentity(uniqueId,
            (byte[])publicKey.Clone(),
            (byte[])privateKey.Clone(),
            createdUtc);
    }

    private static void ValidatePair(byte[] publicKey, byte[] privateKey)
    {
        ECParameters parameters = new()
        {
            Curve = ECCurve.NamedCurves.nistP256,
            D = privateKey,
            Q = new ECPoint
            {
                X = publicKey.AsSpan(0, 32).ToArray(),
                Y = publicKey.AsSpan(32, 32).ToArray()
            }
        };

        using ECDsa privateEcdsa = ECDsa.Create(parameters);
        using ECDsa publicEcdsa = ECDsa.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = parameters.Q
        });

        byte[] probe = Encoding.UTF8.GetBytes("HonorHardware.WiseDevice key-pair validation");
        byte[] signature = privateEcdsa.SignData(probe, HashAlgorithmName.SHA256);
        if (!publicEcdsa.VerifyData(probe, signature, HashAlgorithmName.SHA256))
            throw new CryptographicException("The stored P-256 private key does not match the public key.");
    }

    private static byte[] Pad(byte[]? value, int size, string name)
    {
        if (value is null)
            throw new CryptographicException($"P-256 {name} is missing.");
        if (value.Length == size)
            return (byte[])value.Clone();
        if (value.Length > size)
            throw new CryptographicException($"P-256 {name} is longer than {size} bytes.");
        var padded = new byte[size];
        value.CopyTo(padded.AsSpan(size - value.Length));
        return padded;
    }
}
