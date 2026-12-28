using System.Text;
using System.Text.Json.Nodes;

namespace HonorHardware.WiseDevice;

/// <summary>
/// Input for a clean-room credential authority. DeviceId and DevId are carried for
/// authForm=1 and future signing scopes; the observed pubKey scope does not include
/// them in its sign-data byte string.
/// </summary>
public sealed record UcsCredentialRequest(
    string UserId,
    string DevId,
    string DeviceId,
    string PublicKey,
    string SigningScope = "pubKey",
    string UcsAppName = WiseDeviceDefaults.UcsAppName);

public interface IUcsCredentialBroker
{
    /// <summary>
    /// Returns the credential object shaped as:
    /// { algType, approveType, pubKey, signingScope, ucsAK, ucsAppName, ucsSignature }.
    /// Implementations must be clean-room components; no Huawei runtime is required.
    /// </summary>
    Task<JsonObject> CreateCredentialAsync(UcsCredentialRequest request, CancellationToken cancellationToken);
}

/// <summary>An application credential produced by a clean-room signing authority.</summary>
public sealed record UcsApplicationCredential(string UcsAk);

/// <summary>
/// Supplies the application credential and signs the exact sign-data byte string.
/// A production implementation must be backed by a signing key that the target cloud
/// accepts; the local implementation in this project is intentionally self-signed and
/// is for end-to-end protocol verification only.
/// </summary>
public interface IUcsSigningAuthority
{
    Task<UcsApplicationCredential> GetApplicationCredentialAsync(CancellationToken cancellationToken = default);

    /// <summary>Returns the raw 32-byte ucsSignature value for the supplied sign data.</summary>
    Task<byte[]> SignAsync(ReadOnlyMemory<byte> signData, CancellationToken cancellationToken = default);
}

/// <summary>
/// Clean-room credential broker. It assembles the sign data for the observed
/// signingScope=pubKey form and converts the raw signature and UcsAK into the credential
/// object submitted by /devices/activate.
/// </summary>
public sealed class UcsCredentialBroker : IUcsCredentialBroker
{
    public const string ApproveType = "UCS_SELF_APPROVE";
    public const int AlgType = 0;
    public const int SignatureLength = 32;
    public const string PubKeyScope = "pubKey";

    private readonly IUcsSigningAuthority authority;
    private readonly bool uppercaseSignatureHex;

    public UcsCredentialBroker(IUcsSigningAuthority authority, bool uppercaseSignatureHex = true)
    {
        this.authority = authority ?? throw new ArgumentNullException(nameof(authority));
        this.uppercaseSignatureHex = uppercaseSignatureHex;
    }

    public async Task<JsonObject> CreateCredentialAsync(
        UcsCredentialRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.UserId))
            throw new ArgumentException("UserId is required.", nameof(request));
        if (!string.Equals(request.SigningScope, PubKeyScope, StringComparison.Ordinal))
            throw new NotSupportedException("Only signingScope=pubKey is implemented by this clean-room broker.");
        if (string.IsNullOrWhiteSpace(request.UcsAppName))
            throw new ArgumentException("UcsAppName is required.", nameof(request));

        string publicKeyHex = UcsSignData.NormalizePublicKeyHex(request.PublicKey);
        byte[] signData = UcsSignData.AssemblePubKey(request.UserId, publicKeyHex);
        UcsApplicationCredential application =
            await authority.GetApplicationCredentialAsync(cancellationToken).ConfigureAwait(false);
        if (application is null || string.IsNullOrWhiteSpace(application.UcsAk))
            throw new InvalidOperationException("The signing authority returned an empty UcsAK.");

        byte[] signature = await authority.SignAsync(signData, cancellationToken).ConfigureAwait(false);
        if (signature is null || signature.Length != SignatureLength)
            throw new InvalidOperationException($"The signing authority must return {SignatureLength} signature bytes.");

        string signatureHex = Convert.ToHexString(signature);
        if (!uppercaseSignatureHex)
            signatureHex = signatureHex.ToLowerInvariant();

        return new JsonObject
        {
            ["algType"] = AlgType,
            ["approveType"] = ApproveType,
            ["pubKey"] = publicKeyHex,
            ["signingScope"] = PubKeyScope,
            ["ucsAK"] = application.UcsAk,
            ["ucsAppName"] = request.UcsAppName,
            ["ucsSignature"] = signatureHex
        };
    }
}

/// <summary>
/// The byte string observed for signingScope=pubKey:
/// ASCII "1" 0 userId 0 ASCII "0" 0 publicKeyHex.
/// The public key is X||Y as 64 bytes encoded as 128 upper-case hex characters.
/// </summary>
public static class UcsSignData
{
    public const int PublicKeyBytes = 64;
    public const int PublicKeyHexLength = 128;

    public static string NormalizePublicKeyHex(string publicKey)
    {
        if (string.IsNullOrWhiteSpace(publicKey))
            throw new ArgumentException("PublicKey is required.", nameof(publicKey));
        if (publicKey.Length != PublicKeyHexLength)
            throw new ArgumentException("PublicKey must be 64 bytes of X||Y encoded as 128 hex characters.", nameof(publicKey));

        byte[] bytes;
        try
        {
            bytes = Convert.FromHexString(publicKey);
        }
        catch (FormatException exception)
        {
            throw new ArgumentException("PublicKey must contain only hexadecimal characters.", nameof(publicKey), exception);
        }

        if (bytes.Length != PublicKeyBytes)
            throw new ArgumentException("PublicKey must be 64 bytes of X||Y.", nameof(publicKey));
        return Convert.ToHexString(bytes);
    }

    public static byte[] AssemblePubKey(string userId, string publicKeyHex)
    {
        if (string.IsNullOrWhiteSpace(userId))
            throw new ArgumentException("UserId is required.", nameof(userId));
        if (userId.Contains('\0'))
            throw new ArgumentException("UserId must not contain NUL.", nameof(userId));

        string normalizedPublicKey = NormalizePublicKeyHex(publicKeyHex);
        byte[] userBytes = Encoding.UTF8.GetBytes(userId);
        byte[] publicKeyBytes = Encoding.ASCII.GetBytes(normalizedPublicKey);
        var result = new byte[1 + 1 + userBytes.Length + 1 + 1 + 1 + publicKeyBytes.Length];
        int offset = 0;
        result[offset++] = (byte)'1';
        result[offset++] = 0;
        userBytes.CopyTo(result.AsSpan(offset));
        offset += userBytes.Length;
        result[offset++] = 0;
        result[offset++] = (byte)'0';
        result[offset++] = 0;
        publicKeyBytes.CopyTo(result.AsSpan(offset));
        return result;
    }
}
