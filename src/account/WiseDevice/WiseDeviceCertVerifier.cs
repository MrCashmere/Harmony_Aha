using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace HonorHardware.WiseDevice;

public sealed record WiseDeviceCertVerificationResult(
    bool SignatureValid,
    string SignatureMode,
    bool WithinValidityWindow,
    bool DigitalSignatureAllowed,
    bool MatchesExpectedSignerIdentity,
    bool ChainSelfConsistent,
    int CertificateCount,
    string LeafSubject,
    string LeafIssuer,
    string LeafThumbprintSha256,
    DateTimeOffset NotBeforeUtc,
    DateTimeOffset NotAfterUtc,
    string[] ChainSubjects);

/// <summary>
/// Validates the WiseDevice serverPkSigningCert PEM chain and RSA-SHA256 signature over serverPk.
/// </summary>
public static class WiseDeviceCertVerifier
{
    private const string ExpectedSignerOu = "Huawei CBG Cloud Security Signer";
    private const string ExpectedSignerCn = "CN=TCIS";

    public static WiseDeviceCertVerificationResult Verify(
        string serverPkText,
        ReadOnlySpan<byte> serverPkSignature,
        string certificatePem,
        DateTimeOffset? utcNow = null,
        IReadOnlyCollection<string>? pinnedRootSha256Thumbprints = null)
    {
        if (string.IsNullOrWhiteSpace(serverPkText))
            throw new ArgumentException("serverPkText is required.", nameof(serverPkText));
        if (serverPkSignature.IsEmpty)
            throw new ArgumentException("serverPkSignature is required.", nameof(serverPkSignature));
        if (string.IsNullOrWhiteSpace(certificatePem))
            throw new ArgumentException("certificatePem is required.", nameof(certificatePem));

        var collection = new X509Certificate2Collection();
        collection.ImportFromPem(certificatePem);
        if (collection.Count == 0)
            throw new InvalidDataException("serverPkSigningCert PEM contained no certificates.");

        try
        {
            X509Certificate2 leaf = collection[0];
            DateTimeOffset now = utcNow ?? DateTimeOffset.UtcNow;
            DateTimeOffset notBefore = new(leaf.NotBefore.ToUniversalTime(), TimeSpan.Zero);
            DateTimeOffset notAfter = new(leaf.NotAfter.ToUniversalTime(), TimeSpan.Zero);
            bool withinWindow = now >= notBefore && now <= notAfter;

            bool digitalSignatureAllowed = true;
            foreach (X509Extension ext in leaf.Extensions)
            {
                if (ext is X509KeyUsageExtension ku)
                {
                    digitalSignatureAllowed = (ku.KeyUsages & X509KeyUsageFlags.DigitalSignature) != 0;
                    break;
                }
            }

            string signatureMode = "none";
            bool signatureValid = false;
            using (RSA? rsa = leaf.GetRSAPublicKey())
            {
                if (rsa is not null)
                {
                    byte[] rawBytes = Encoding.UTF8.GetBytes(serverPkText);
                    if (rsa.VerifyData(rawBytes, serverPkSignature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))
                    {
                        signatureValid = true;
                        signatureMode = "raw";
                    }
                    else
                    {
                        byte[] withNul = new byte[rawBytes.Length + 1];
                        rawBytes.CopyTo(withNul, 0);
                        if (rsa.VerifyData(withNul, serverPkSignature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))
                        {
                            signatureValid = true;
                            signatureMode = "withNul";
                        }
                    }
                }
            }

            bool chainSelfConsistent = true;
            if (collection.Count > 1)
            {
                using var chain = new X509Chain();
                chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
                chain.ChainPolicy.VerificationFlags = X509VerificationFlags.AllowUnknownCertificateAuthority;
                chain.ChainPolicy.VerificationTime = now.UtcDateTime;
                for (int i = 1; i < collection.Count; i++)
                    chain.ChainPolicy.ExtraStore.Add(collection[i]);
                chainSelfConsistent = chain.Build(leaf);
                if (chainSelfConsistent && pinnedRootSha256Thumbprints is { Count: > 0 })
                {
                    X509Certificate2 top = chain.ChainElements[^1].Certificate;
                    string topThumb = top.GetCertHashString(HashAlgorithmName.SHA256);
                    chainSelfConsistent = pinnedRootSha256Thumbprints.Any(
                        p => string.Equals(p.Replace(":", "", StringComparison.Ordinal), topThumb, StringComparison.OrdinalIgnoreCase));
                }
            }
            else if (pinnedRootSha256Thumbprints is { Count: > 0 })
            {
                string leafThumb = leaf.GetCertHashString(HashAlgorithmName.SHA256);
                chainSelfConsistent = pinnedRootSha256Thumbprints.Any(
                    p => string.Equals(p.Replace(":", "", StringComparison.Ordinal), leafThumb, StringComparison.OrdinalIgnoreCase));
            }

            bool matchesExpected =
                leaf.Subject.Contains(ExpectedSignerCn, StringComparison.OrdinalIgnoreCase) &&
                leaf.Subject.Contains(ExpectedSignerOu, StringComparison.OrdinalIgnoreCase);

            string[] subjects = collection.Cast<X509Certificate2>().Select(c => c.Subject).ToArray();
            return new WiseDeviceCertVerificationResult(
                SignatureValid: signatureValid,
                SignatureMode: signatureMode,
                WithinValidityWindow: withinWindow,
                DigitalSignatureAllowed: digitalSignatureAllowed,
                MatchesExpectedSignerIdentity: matchesExpected,
                ChainSelfConsistent: chainSelfConsistent,
                CertificateCount: collection.Count,
                LeafSubject: leaf.Subject,
                LeafIssuer: leaf.Issuer,
                LeafThumbprintSha256: leaf.GetCertHashString(HashAlgorithmName.SHA256),
                NotBeforeUtc: notBefore,
                NotAfterUtc: notAfter,
                ChainSubjects: subjects);
        }
        finally
        {
            foreach (X509Certificate2 cert in collection)
                cert.Dispose();
        }
    }
}
