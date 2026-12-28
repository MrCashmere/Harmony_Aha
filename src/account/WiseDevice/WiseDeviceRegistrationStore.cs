using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace HonorHardware.WiseDevice;

/// <summary>DPAPI-backed persistence for the activate response and its credentialInfo.</summary>
public sealed class WiseDeviceRegistrationStore
{
    public const int FormatVersion = 1;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public WiseDeviceRegistrationStore(string? filePath = null)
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
        "registration.dat");

    public void Save(WiseDeviceRegistration registration)
    {
        ArgumentNullException.ThrowIfNull(registration);
        var document = new RegistrationDocument
        {
            Version = FormatVersion,
            UniqueId = registration.UniqueId,
            DevId = registration.DevId,
            Credential = registration.Credential,
            Root = registration.Root
        };
        byte[] plaintext = JsonSerializer.SerializeToUtf8Bytes(document, JsonOptions);
        try
        {
            byte[] ciphertext = DpapiProtector.Protect(plaintext, "HonorHardware WiseDevice registration");
            WriteAtomic(ciphertext);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    public WiseDeviceRegistration Load()
    {
        byte[] ciphertext = File.ReadAllBytes(FilePath);
        byte[] plaintext = DpapiProtector.Unprotect(ciphertext, 4 * 1024 * 1024);
        try
        {
            RegistrationDocument document;
            try
            {
                document = JsonSerializer.Deserialize<RegistrationDocument>(plaintext, JsonOptions)
                    ?? throw new InvalidDataException("WiseDevice registration file is empty.");
            }
            catch (JsonException exception)
            {
                throw new InvalidDataException("WiseDevice registration file is not valid JSON.", exception);
            }

            if (document.Version != FormatVersion)
                throw new InvalidDataException($"Unsupported WiseDevice registration format version {document.Version}.");
            if (document.Credential is null || document.Root is null)
                throw new InvalidDataException("WiseDevice registration is incomplete.");

            return WiseDeviceRegistration.FromActivationResponse(
                document.Root,
                document.UniqueId,
                document.DevId,
                document.Credential);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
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

    private sealed class RegistrationDocument
    {
        public int Version { get; set; }
        public string UniqueId { get; set; } = string.Empty;
        public string DevId { get; set; } = string.Empty;
        public JsonObject? Credential { get; set; }
        public JsonObject? Root { get; set; }
    }
}
