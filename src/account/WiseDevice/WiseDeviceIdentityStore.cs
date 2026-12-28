using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace HonorHardware.WiseDevice;

/// <summary>
/// Persists the clean-room device key. The public key is stored as metadata; the stable
/// unique ID and the P-256 private scalar are encrypted with the current user's DPAPI.
/// </summary>
public sealed class WiseDeviceIdentityStore
{
    public const int FormatVersion = 1;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public WiseDeviceIdentityStore(string? filePath = null)
    {
        string effectivePath = string.IsNullOrWhiteSpace(filePath)
            ? DefaultFilePath
            : filePath;
        FilePath = Path.GetFullPath(effectivePath);
    }

    public string FilePath { get; }
    public bool Exists => File.Exists(FilePath);

    public static string DefaultFilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "HonorHardware",
        "WiseDevice",
        "identity.dat");

    public WiseDeviceIdentity GetOrCreate(string? uniqueId = null)
    {
        if (File.Exists(FilePath))
        {
            WiseDeviceIdentity existing = Load();
            if (uniqueId is not null && !string.Equals(existing.UniqueId, uniqueId, StringComparison.Ordinal))
                throw new InvalidOperationException("An existing WiseDevice identity has a different UniqueId.");
            return existing;
        }

        WiseDeviceIdentity identity = WiseDeviceIdentity.CreateNew(uniqueId);
        Save(identity);
        return identity;
    }

    public WiseDeviceIdentity Load()
    {
        byte[] envelopeBytes = File.ReadAllBytes(FilePath);
        Envelope envelope;
        try
        {
            envelope = JsonSerializer.Deserialize<Envelope>(envelopeBytes, JsonOptions)
                ?? throw new InvalidDataException("WiseDevice identity file is empty.");
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("WiseDevice identity envelope is not valid JSON.", exception);
        }

        if (envelope.Version != FormatVersion)
            throw new InvalidDataException($"Unsupported WiseDevice identity format version {envelope.Version}.");

        byte[] publicKey;
        byte[] protectedBytes;
        try
        {
            publicKey = Convert.FromBase64String(envelope.PublicKey);
            protectedBytes = Convert.FromBase64String(envelope.Protected);
        }
        catch (FormatException exception)
        {
            throw new InvalidDataException("WiseDevice identity file contains invalid base64.", exception);
        }

        byte[] secretBytes = DpapiProtector.Unprotect(protectedBytes, 64 * 1024);
        try
        {
            Secret secret;
            try
            {
                secret = JsonSerializer.Deserialize<Secret>(secretBytes, JsonOptions)
                    ?? throw new InvalidDataException("WiseDevice identity secret is empty.");
            }
            catch (JsonException exception)
            {
                throw new InvalidDataException("WiseDevice identity secret is not valid JSON.", exception);
            }

            byte[] privateKey;
            try
            {
                privateKey = Convert.FromBase64String(secret.PrivateKey);
            }
            catch (FormatException exception)
            {
                throw new InvalidDataException("WiseDevice identity private key is not valid base64.", exception);
            }

            if (!DateTimeOffset.TryParse(secret.CreatedUtc, CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind, out DateTimeOffset createdUtc))
                throw new InvalidDataException("WiseDevice identity has an invalid creation time.");

            try
            {
                return WiseDeviceIdentity.FromMaterial(secret.UniqueId, publicKey, privateKey, createdUtc);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(privateKey);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secretBytes);
        }
    }

    public void Save(WiseDeviceIdentity identity)
    {
        ArgumentNullException.ThrowIfNull(identity);
        byte[] privateKey = identity.ExportPrivateKey();
        try
        {
            var secret = new Secret
            {
                UniqueId = identity.UniqueId,
                PrivateKey = Convert.ToBase64String(privateKey),
                CreatedUtc = identity.CreatedUtc.ToString("O", CultureInfo.InvariantCulture)
            };
            byte[] secretBytes = JsonSerializer.SerializeToUtf8Bytes(secret, JsonOptions);
            try
            {
                byte[] protectedBytes = DpapiProtector.Protect(secretBytes, "HonorHardware WiseDevice identity");
                var envelope = new Envelope
                {
                    Version = FormatVersion,
                    PublicKey = Convert.ToBase64String(identity.PublicKey),
                    Protected = Convert.ToBase64String(protectedBytes)
                };
                byte[] envelopeBytes = JsonSerializer.SerializeToUtf8Bytes(envelope, JsonOptions);
                WriteAtomic(envelopeBytes);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(secretBytes);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(privateKey);
        }
    }

    private void WriteAtomic(byte[] contents)
    {
        string? directory = Path.GetDirectoryName(FilePath);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);
        string temporaryPath = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temporaryPath, contents);
            File.Move(temporaryPath, FilePath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath))
                File.Delete(temporaryPath);
        }
    }

    private sealed class Envelope
    {
        public int Version { get; set; }
        public string PublicKey { get; set; } = string.Empty;
        public string Protected { get; set; } = string.Empty;
    }

    private sealed class Secret
    {
        public string UniqueId { get; set; } = string.Empty;
        public string PrivateKey { get; set; } = string.Empty;
        public string CreatedUtc { get; set; } = string.Empty;
    }
}
