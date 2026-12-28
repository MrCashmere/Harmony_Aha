using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace HonorHardware.WiseDevice;

/// <summary>
/// A self-contained, local UCS-style signing authority for protocol tests. It creates
/// its own self-signed application identity and uses HMAC-SHA256 for the 32-byte
/// ucsSignature. It does not use or call any Huawei component. A credential produced by
/// this class is not a Huawei-issued AK; a deployment that needs cloud acceptance must
/// supply an authority whose application identity/signing key the cloud recognizes.
/// </summary>
public sealed class LocalUcsSigningAuthority : IUcsSigningAuthority
{
    public const int FormatVersion = 1;
    private const int KeySize = 32;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public LocalUcsSigningAuthority(string? statePath = null, string appPackageName = "HonorHardware.WiseDevice")
    {
        if (string.IsNullOrWhiteSpace(appPackageName) || appPackageName.Contains('\0'))
            throw new ArgumentException("A non-empty application package name without NUL is required.", nameof(appPackageName));
        string effectivePath = string.IsNullOrWhiteSpace(statePath)
            ? DefaultStatePath
            : statePath;
        StatePath = Path.GetFullPath(effectivePath);
        this.appPackageName = appPackageName;
    }

    public string StatePath { get; }
    public string AppPackageName => GetOrCreateState().AppPackageName;

    private readonly string appPackageName;

    public static string DefaultStatePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "HonorHardware",
        "WiseDevice",
        "ucs-local-authority.dat");

    public Task<UcsApplicationCredential> GetApplicationCredentialAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        AuthorityState state = GetOrCreateState();
        string appPkgName = Convert.ToBase64String(Encoding.Unicode.GetBytes(state.AppPackageName));
        var ak = new JsonObject
        {
            ["akskVersion"] = 1,
            ["appCertFP"] = state.AppCertFingerprint,
            ["appPkgName"] = appPkgName,
            ["cty"] = "wucs",
            ["key"] = state.AkKeyBase64,
            ["timestamp"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            ["version"] = 0
        };
        string ucsAk = Convert.ToBase64String(Encoding.UTF8.GetBytes(ak.ToJsonString()));
        return Task.FromResult(new UcsApplicationCredential(ucsAk));
    }

    public Task<byte[]> SignAsync(ReadOnlyMemory<byte> signData, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        AuthorityState state = GetOrCreateState();
        byte[] key = Convert.FromBase64String(state.AppKeyBase64);
        try
        {
            using var hmac = new HMACSHA256(key);
            return Task.FromResult(hmac.ComputeHash(signData.ToArray()));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    private AuthorityState GetOrCreateState()
    {
        if (File.Exists(StatePath))
        {
            byte[] ciphertext = File.ReadAllBytes(StatePath);
            byte[] plaintext = DpapiProtector.Unprotect(ciphertext, 64 * 1024);
            try
            {
                AuthorityState state;
                try
                {
                    state = JsonSerializer.Deserialize<AuthorityState>(plaintext, JsonOptions)
                        ?? throw new InvalidDataException("Local UCS authority state is empty.");
                }
                catch (JsonException exception)
                {
                    throw new InvalidDataException("Local UCS authority state is not valid JSON.", exception);
                }

                ValidateState(state);
                return state;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plaintext);
            }
        }

        var created = new AuthorityState
        {
            Version = FormatVersion,
            AppPackageName = appPackageName,
            AppCertFingerprint = CreateSelfSignedFingerprint(),
            AppKeyBase64 = Convert.ToBase64String(RandomNumberGenerator.GetBytes(KeySize)),
            AkKeyBase64 = Convert.ToBase64String(RandomNumberGenerator.GetBytes(KeySize))
        };
        ValidateState(created);
        byte[] serialized = JsonSerializer.SerializeToUtf8Bytes(created, JsonOptions);
        try
        {
            byte[] ciphertext = DpapiProtector.Protect(serialized, "HonorHardware local UCS authority");
            WriteAtomic(ciphertext);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(serialized);
        }
        return created;
    }

    private static void ValidateState(AuthorityState state)
    {
        if (state.Version != FormatVersion)
            throw new InvalidDataException($"Unsupported local UCS authority version {state.Version}.");
        if (string.IsNullOrWhiteSpace(state.AppPackageName))
            throw new InvalidDataException("Local UCS authority has no application package name.");
        if (string.IsNullOrWhiteSpace(state.AppCertFingerprint))
            throw new InvalidDataException("Local UCS authority has no certificate fingerprint.");
        if (!IsValidKey(state.AppKeyBase64) || !IsValidKey(state.AkKeyBase64))
            throw new InvalidDataException("Local UCS authority key material is invalid.");
    }

    private static bool IsValidKey(string value)
    {
        try
        {
            byte[] key = Convert.FromBase64String(value);
            try
            {
                return key.Length == KeySize;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(key);
            }
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static string CreateSelfSignedFingerprint()
    {
        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest(
            "CN=HonorHardware WiseDevice",
            key,
            HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        using X509Certificate2 certificate = request.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddDays(-1),
            DateTimeOffset.UtcNow.AddYears(10));
        byte[] der = certificate.Export(X509ContentType.Cert);
        return Convert.ToBase64String(SHA256.HashData(der));
    }

    private void WriteAtomic(byte[] contents)
    {
        string? directory = Path.GetDirectoryName(StatePath);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);
        string temporaryPath = StatePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temporaryPath, contents);
            File.Move(temporaryPath, StatePath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath))
                File.Delete(temporaryPath);
        }
    }

    private sealed class AuthorityState
    {
        public int Version { get; set; }
        public string AppPackageName { get; set; } = string.Empty;
        public string AppCertFingerprint { get; set; } = string.Empty;
        public string AppKeyBase64 { get; set; } = string.Empty;
        public string AkKeyBase64 { get; set; } = string.Empty;
    }
}
