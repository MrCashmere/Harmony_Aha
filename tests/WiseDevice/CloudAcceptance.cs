using System.Net.Http;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Nodes;
using HonorHardware.WiseDevice;

namespace WiseDeviceChecks;

internal static class CloudAcceptance
{
    public static async Task<int> RunAsync(string[] args)
    {
        try
        {
            if (args.Length == 0)
            {
                Console.Error.WriteLine("usage: cloud prepare <output-dir> | cloud register <token-file> <credential-file|local>");
                return 2;
            }

            switch (args[0].ToLowerInvariant())
            {
                case "prepare":
                    return Prepare(args.Skip(1).ToArray());
                case "register":
                    return await RegisterAsync(args.Skip(1).ToArray());
                case "verify":
                    return VerifyRegistration();
                default:
                    Console.Error.WriteLine($"Unknown cloud command: {args[0]}");
                    return 2;
            }
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"{exception.GetType().Name}: {exception.Message}");
            return 1;
        }
    }

    private static int Prepare(string[] args)
    {
        if (args.Length != 1)
            throw new ArgumentException("usage: cloud prepare <output-dir>");
        string outputDirectory = Path.GetFullPath(args[0]);
        string huid = RequireHuid();
        var identityStore = new WiseDeviceIdentityStore();
        WiseDeviceIdentity identity = identityStore.GetOrCreate();
        byte[] signData = UcsSignData.AssemblePubKey(huid, identity.PublicKeyHex);
        Directory.CreateDirectory(outputDirectory);
        string signDataPath = Path.Combine(outputDirectory, "sign-data.bin");
        File.WriteAllBytes(signDataPath, signData);
        var info = new JsonObject
        {
            ["uniqueId"] = identity.UniqueId,
            ["publicKeyHex"] = identity.PublicKeyHex,
            ["signDataLength"] = signData.Length,
            ["signDataPath"] = signDataPath,
            ["identityPath"] = identityStore.FilePath,
            ["registrationPath"] = new WiseDeviceRegistrationStore().FilePath
        };
        string infoJson = info.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(Path.Combine(outputDirectory, "identity-info.json"), infoJson);
        Console.WriteLine(infoJson);
        return 0;
    }

    private static async Task<int> RegisterAsync(string[] args)
    {
        if (args.Length != 2)
            throw new ArgumentException("usage: cloud register <token-file> <credential-file|local>");
        string token = File.ReadAllText(args[0]).Trim();
        if (string.IsNullOrWhiteSpace(token))
            throw new InvalidDataException("The token file is empty.");
        string huid = RequireHuid();
        string? bleMac = Environment.GetEnvironmentVariable("WISE_BLE_MAC");
        if (string.IsNullOrWhiteSpace(bleMac))
            throw new InvalidOperationException(
                "Set WISE_BLE_MAC to the Bluetooth address used by the clean-room device profile.");
        IUcsCredentialBroker broker;
        if (string.Equals(args[1], "local", StringComparison.OrdinalIgnoreCase))
        {
            broker = new UcsCredentialBroker(new LocalUcsSigningAuthority());
        }
        else
        {
            JsonObject? credential = JsonNode.Parse(File.ReadAllText(args[1])) as JsonObject;
            if (credential is null)
                throw new InvalidDataException("The credential file must be a JSON object.");
            broker = new FixedCredentialBroker(credential);
        }

        Func<CancellationToken, Task<WiseDeviceAccountToken>> tokenProvider =
            _ => Task.FromResult(new WiseDeviceAccountToken(huid, token));

        using var http = new HttpClient(new LoggingHandler(new HttpClientHandler()))
        {
            Timeout = TimeSpan.FromSeconds(60)
        };
        var client = new WiseDeviceClient(http, tokenProvider);
        var identityStore = new WiseDeviceIdentityStore();
        var registrationStore = new WiseDeviceRegistrationStore();
        var orchestrator = new WiseDeviceActivationOrchestrator(
            client, tokenProvider, identityStore, registrationStore, broker);
        try
        {
            WiseDeviceRegistration registration = await orchestrator.RegisterAsync(
                new WiseDeviceActivationOptions(
                    Model: "VGHH-XX",
                    ManufacturerId: "001",
                    BleMac: bleMac));
            var summary = new JsonObject
            {
                ["ok"] = true,
                ["uniqueId"] = registration.UniqueId,
                ["devId"] = registration.DevId,
                ["credentialInfoKeys"] = new JsonArray(registration.CredentialInfo
                    .Select(pair => (JsonNode?)pair.Key).ToArray()),
                ["pkInfoPresent"] = registration.PkInfo is not null,
                ["pkInfoSignaturePresent"] = registration.PkInfoSignature is not null,
                ["serverPkPresent"] = registration.ServerPk is not null,
                ["serverPkSignaturePresent"] = registration.ServerPkSignature is not null,
                ["serverPkSigningCertPresent"] = registration.ServerPkSigningCert is not null,
                ["submittedCredentialPresent"] = registration.Credential is not null,
                ["registrationPath"] = registrationStore.FilePath
            };
            Console.WriteLine(summary.ToJsonString());
            return 0;
        }
        catch (WiseDeviceException exception)
        {
            Console.Error.WriteLine($"WiseDeviceException HTTP {exception.StatusCode}: {exception.ResponseBody}");
            return 1;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"{exception.GetType().Name}: {exception.Message}");
            return 1;
        }
    }

    private static string RequireHuid()
    {
        string? huid = Environment.GetEnvironmentVariable("WISE_HUID");
        if (string.IsNullOrWhiteSpace(huid))
            throw new InvalidOperationException("Set WISE_HUID to the Huawei account HUID for this acceptance run.");
        return huid.Trim();
    }

    private static int VerifyRegistration()
    {
        var registrationStore = new WiseDeviceRegistrationStore();
        if (!registrationStore.Exists)
            throw new FileNotFoundException("No persisted WiseDevice registration was found.", registrationStore.FilePath);
        WiseDeviceRegistration registration = registrationStore.Load();
        WiseDeviceIdentity identity = new WiseDeviceIdentityStore().Load();
        string pkInfoJson = WiseDevicePkInfo.ToCompactJson(registration.PkInfo);
        byte[] pkInfoSignature = Convert.FromHexString(RequireString(registration.PkInfoSignature, "pkInfoSignature"));
        byte[] devicePk = WiseDevicePkInfo.ReadDevicePk(pkInfoJson);
        bool devicePkMatches = devicePk.AsSpan().SequenceEqual(identity.PublicKey);
        string? serverPkJson = ReadStringNode(registration.ServerPk);
        string? certification = ReadStringNode(registration.ServerPkSigningCert);
        byte[]? serverPkSignature = TryHex(ReadStringNode(registration.ServerPkSignature));
        var candidateResults = new List<string>();
        if (serverPkJson is not null)
        {
            using JsonDocument serverPk = JsonDocument.Parse(serverPkJson);
            foreach (string circle in new[] { "reeCirclePk", "teeCirclePk" })
            {
                if (!serverPk.RootElement.TryGetProperty(circle, out JsonElement keys) ||
                    keys.ValueKind != JsonValueKind.Array)
                    continue;
                int index = 0;
                foreach (JsonElement item in keys.EnumerateArray())
                {
                    string? keyHex = item.ValueKind == JsonValueKind.Object &&
                                     item.TryGetProperty("pubKey", out JsonElement pubKey) &&
                                     pubKey.ValueKind == JsonValueKind.String
                        ? pubKey.GetString()
                        : null;
                    byte[]? key = TryHex(keyHex);
                    if (key is null)
                    {
                        index++;
                        continue;
                    }
                    if (WiseDevicePkInfo.VerifySignature(pkInfoJson, pkInfoSignature, key))
                        candidateResults.Add($"{circle}[{index}]");
                    index++;
                }
            }
        }

        WiseDeviceCertVerificationResult? certResult = registration.VerifyServerPkCertificate();
        string? serverPkSignatureMatch = certResult?.SignatureMode;
        string? certificateSubject = certResult?.LeafSubject;

        bool materialMapped = false;
        string? materialError = null;
        try
        {
            WiseDevicePakeV2Material material = registration.CreatePakeV2Material(identity, identity.UniqueId);
            using HiChainAccountPakeV2Client pake = HiChainAccountPakeV2Client.FromMaterial(material);
            materialMapped = true;
        }
        catch (Exception exception)
        {
            materialError = exception.GetType().Name;
        }
        var summary = new JsonObject
        {
            ["ok"] = devicePkMatches && materialMapped,
            ["uniqueId"] = registration.UniqueId,
            ["devId"] = registration.DevId,
            ["pkInfo"] = new JsonObject
            {
                ["containsDevicePubKey"] = devicePkMatches,
                ["pkInfoLength"] = pkInfoJson.Length,
                ["pkInfoSignatureLength"] = pkInfoSignature.Length,
                ["signatureCandidates"] = candidateResults.Count == 0
                    ? "none"
                    : string.Join(",", candidateResults)
            },
            ["serverPk"] = new JsonObject
            {
                ["present"] = serverPkJson is not null,
                ["signatureLength"] = serverPkSignature?.Length ?? 0,
                ["signatureVerifiedByCert"] = serverPkSignatureMatch ?? "none",
                ["signingCertSubject"] = certificateSubject,
                ["signingCertIssuer"] = certResult?.LeafIssuer,
                ["withinValidityWindow"] = certResult?.WithinValidityWindow ?? false,
                ["digitalSignatureAllowed"] = certResult?.DigitalSignatureAllowed ?? false,
                ["matchesExpectedSignerIdentity"] = certResult?.MatchesExpectedSignerIdentity ?? false,
                ["chainSelfConsistent"] = certResult?.ChainSelfConsistent ?? false,
                ["certificateCount"] = certResult?.CertificateCount ?? 0
            },
            ["pakeV2ClientInitialized"] = materialMapped,
            ["pakeV2MaterialError"] = materialError
        };
        Console.WriteLine(summary.ToJsonString());
        return devicePkMatches ? 0 : 1;
    }

    private static string RequireString(JsonNode? node, string name)
    {
        if (node is JsonValue value && value.TryGetValue<string>(out string? text) &&
            !string.IsNullOrWhiteSpace(text))
            return text;
        throw new InvalidDataException($"The registration has no usable {name}.");
    }

    private static string? ReadStringNode(JsonNode? node)
    {
        if (node is JsonValue value && value.TryGetValue<string>(out string? text) &&
            !string.IsNullOrWhiteSpace(text))
            return text;
        return null;
    }

    private static byte[]? TryHex(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        try
        {
            return Convert.FromHexString(text);
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private sealed class FixedCredentialBroker : IUcsCredentialBroker
    {
        private readonly JsonObject credential;

        public FixedCredentialBroker(JsonObject credential)
        {
            this.credential = credential.DeepClone().AsObject();
        }

        public Task<JsonObject> CreateCredentialAsync(UcsCredentialRequest request, CancellationToken cancellationToken)
        {
            string? publicKey = credential["pubKey"]?.GetValue<string>();
            string? signingScope = credential["signingScope"]?.GetValue<string>();
            string? ucsAppName = credential["ucsAppName"]?.GetValue<string>();
            if (!string.Equals(publicKey, request.PublicKey, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The official credential was issued for a different P-256 public key.");
            if (!string.Equals(signingScope, request.SigningScope, StringComparison.Ordinal))
                throw new InvalidOperationException("The official credential has a different signing scope.");
            if (!string.Equals(ucsAppName, request.UcsAppName, StringComparison.Ordinal))
                throw new InvalidOperationException("The official credential has a different ucsAppName.");
            return Task.FromResult(credential.DeepClone().AsObject());
        }
    }

    private sealed class LoggingHandler : DelegatingHandler
    {
        public LoggingHandler(HttpMessageHandler innerHandler) : base(innerHandler)
        {
        }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            HttpResponseMessage response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            Console.WriteLine($"HTTP {(int)response.StatusCode} {request.RequestUri?.AbsolutePath}");
            return response;
        }
    }
}
