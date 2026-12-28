using System.Security.Cryptography;
using Org.BouncyCastle.Asn1.X9;
using Org.BouncyCastle.Crypto.EC;
using Org.BouncyCastle.Math;
using Org.BouncyCastle.Math.EC;
using ECPoint = Org.BouncyCastle.Math.EC.ECPoint;

namespace HonorHardware.WiseDevice;

/// <summary>
/// Clean-room P-256 arithmetic used by the WiseDevice account-auth PAKE v2 port.
/// The hash-to-point generator and its two fixed points match the standard
/// OpenHarmony key-management adapter (secp256r1).
/// </summary>
public static class WiseDeviceP256
{
    public const int CoordinateSize = 32;
    public const int PublicKeySize = CoordinateSize * 2;
    private const string CurveName = "secp256r1";
    private const string PointAHex =
        "0453f9e4f4bc3ab59d44784521138b49baa31ce2a8dbbdb8d67331463a6953f1" +
        "edef961edb42be3a2443c40823fb58ee61248b5964652dbc6ba51d6e042253ae" +
        "27";
    private const string PointBHex =
        "04034d1111a63f5f724359738b46c3fd7058b0b611d34ff349a0d286d73533c5" +
        "36e499cc1347e4abde8f3ad6651a770bc482d5ac4b5de4cc48b0546c9b76761a" +
        "ba";

    private static readonly X9ECParameters Curve = CustomNamedCurves.GetByName(CurveName);
    private static readonly ECPoint PointA = Decode(Convert.FromHexString(PointAHex));
    private static readonly ECPoint PointB = Decode(Convert.FromHexString(PointBHex));

    /// <summary>Hash-to-point for P-256: POINT_A + SHA256(secret) * POINT_B.</summary>
    public static byte[] HashToPoint(ReadOnlySpan<byte> secret)
    {
        if (secret.Length != 32)
            throw new ArgumentException("HashToPoint input must be 32 bytes.", nameof(secret));
        byte[] digest = SHA256.HashData(secret);
        try
        {
            BigInteger scalar = new(1, digest);
            ECPoint result = PointA.Add(PointB.Multiply(scalar)).Normalize();
            if (result.IsInfinity)
                throw new CryptographicException("P-256 hash-to-point produced the point at infinity.");
            return Encode(result);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(digest);
        }
    }

    /// <summary>Generates a uniformly nonzero P-256 private scalar in [1, n-1].</summary>
    public static byte[] GeneratePrivateScalar()
    {
        while (true)
        {
            byte[] bytes = RandomNumberGenerator.GetBytes(CoordinateSize);
            BigInteger scalar = new(1, bytes);
            if (scalar.SignValue > 0 && scalar.CompareTo(Curve.N) < 0)
                return bytes;
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    public static byte[] MultiplyBase(ReadOnlySpan<byte> privateScalar)
    {
        BigInteger scalar = ReadScalar(privateScalar);
        ECPoint point = Curve.G.Multiply(scalar).Normalize();
        if (point.IsInfinity)
            throw new CryptographicException("P-256 private scalar produced the point at infinity.");
        return Encode(point);
    }

    /// <summary>Returns the 32-byte X coordinate of privateScalar * peerPublicKey.</summary>
    public static byte[] AgreeX(ReadOnlySpan<byte> privateScalar, ReadOnlySpan<byte> peerPublicKey)
    {
        BigInteger scalar = ReadScalar(privateScalar);
        ECPoint peer = Decode(peerPublicKey);
        ECPoint shared = peer.Multiply(scalar).Normalize();
        if (shared.IsInfinity)
            throw new CryptographicException("P-256 ECDH produced the point at infinity.");
        byte[] encoded = shared.GetEncoded(false);
        if (encoded.Length != 65 || encoded[0] != 0x04)
            throw new CryptographicException("Unexpected P-256 point encoding.");
        return encoded.AsSpan(1, CoordinateSize).ToArray();
    }

    public static bool IsValidPublicKey(ReadOnlySpan<byte> publicKey)
    {
        try
        {
            Decode(publicKey);
            return true;
        }
        catch (Exception exception) when (exception is ArgumentException or CryptographicException)
        {
            return false;
        }
    }

    /// <summary>
    /// Verifies a SHA-256 P-256 ECDSA signature over message. Both the DER sequence
    /// form used by common Windows/HUKS implementations and the raw 64-byte IEEE
    /// P1363 form are accepted.
    /// </summary>
    public static bool VerifySignature(
        ReadOnlySpan<byte> publicKey,
        ReadOnlySpan<byte> message,
        ReadOnlySpan<byte> signature)
    {
        if (signature.Length == 0)
            return false;
        byte[] key = publicKey.ToArray();
        if (key.Length == 65 && key[0] == 0x04)
            key = key.AsSpan(1).ToArray();
        if (key.Length != PublicKeySize || !IsValidPublicKey(key))
            return false;

        var parameters = new ECParameters
        {
            Curve = System.Security.Cryptography.ECCurve.NamedCurves.nistP256,
            Q = new System.Security.Cryptography.ECPoint
            {
                X = key.AsSpan(0, CoordinateSize).ToArray(),
                Y = key.AsSpan(CoordinateSize, CoordinateSize).ToArray()
            }
        };
        using ECDsa ecdsa = ECDsa.Create(parameters);
        try
        {
            if (ecdsa.VerifyData(message, signature, HashAlgorithmName.SHA256,
                    DSASignatureFormat.Rfc3279DerSequence))
                return true;
        }
        catch (Exception exception) when (exception is CryptographicException or ArgumentException)
        {
        }

        if (signature.Length == 64)
        {
            try
            {
                return ecdsa.VerifyData(message, signature, HashAlgorithmName.SHA256,
                    DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
            }
            catch (Exception exception) when (exception is CryptographicException or ArgumentException)
            {
            }
        }

        return false;
    }

    private static BigInteger ReadScalar(ReadOnlySpan<byte> privateScalar)
    {
        if (privateScalar.Length != CoordinateSize)
            throw new ArgumentException("P-256 private scalar must be 32 bytes.", nameof(privateScalar));
        BigInteger scalar = new(1, privateScalar);
        if (scalar.SignValue <= 0 || scalar.CompareTo(Curve.N) >= 0)
            throw new CryptographicException("Invalid P-256 private scalar.");
        return scalar;
    }

    private static ECPoint Decode(ReadOnlySpan<byte> publicKey)
    {
        byte[] encoded;
        if (publicKey.Length == CoordinateSize * 2)
        {
            encoded = new byte[65];
            encoded[0] = 0x04;
            publicKey.CopyTo(encoded.AsSpan(1));
        }
        else if (publicKey.Length == 65 && publicKey[0] == 0x04)
        {
            encoded = publicKey.ToArray();
        }
        else
        {
            throw new ArgumentException("P-256 public key must be 64-byte X||Y or 65-byte uncompressed.", nameof(publicKey));
        }

        ECPoint point = Curve.Curve.DecodePoint(encoded);
        if (point.IsInfinity)
            throw new CryptographicException("P-256 public key is the point at infinity.");
        return point;
    }

    private static byte[] Encode(ECPoint point)
    {
        byte[] encoded = point.Normalize().GetEncoded(false);
        if (encoded.Length != 65 || encoded[0] != 0x04)
            throw new CryptographicException("Unexpected P-256 point encoding.");
        return encoded.AsSpan(1, PublicKeySize).ToArray();
    }
}
