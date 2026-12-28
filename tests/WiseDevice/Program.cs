using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using HonorHardware.WiseDevice;

namespace WiseDeviceChecks;

internal static class Program
{
    private static int checks;

    private static async Task<int> Main(string[] args)
    {
        if (args.Length > 0 && args[0].Equals("cloud", StringComparison.OrdinalIgnoreCase))
            return await CloudAcceptance.RunAsync(args.Skip(1).ToArray());
        string root = Path.Combine(Path.GetTempPath(), "WiseDeviceChecks-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            TestIdentity(root);
            await TestSignDataAndBroker(root);
            await TestLocalAuthority(root);
            await TestOrchestrator(root);
            PakeV2Checks.Run();
            Console.WriteLine($"{checks} checks passed");
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(exception);
            return 1;
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    internal static void Check(bool condition, string message)
    {
        checks++;
        if (!condition)
            throw new Exception("CHECK FAILED: " + message);
    }

    private static void TestIdentity(string root)
    {
        var store = new WiseDeviceIdentityStore(Path.Combine(root, "identity.dat"));
        Check(!store.Exists, "identity store should start empty");
        WiseDeviceIdentity first = store.GetOrCreate();
        Check(first.UniqueId.Length == 32, "uniqueId should be 32 hex characters");
        Check(first.PublicKey.Length == 64, "P-256 X||Y public key should be 64 bytes");
        Check(first.PublicKeyHex.Length == 128, "public key hex should be 128 characters");
        Check(first.PublicKeyHex == Convert.ToHexString(first.PublicKey), "public key hex should be upper-case");
        Check(store.Exists, "identity store should persist after create");

        WiseDeviceIdentity second = store.Load();
        Check(second.UniqueId == first.UniqueId, "uniqueId should round-trip");
        Check(second.PublicKeyHex == first.PublicKeyHex, "public key should round-trip");
        Check(second.CreatedUtc == first.CreatedUtc, "creation time should round-trip");
        Check(ReferenceEquals(store.GetOrCreate(), store.GetOrCreate()) is false, "each load should return a new object");

        bool mismatch = false;
        try { store.GetOrCreate("different-unique-id"); }
        catch (InvalidOperationException) { mismatch = true; }
        Check(mismatch, "an existing identity must reject a different requested uniqueId");

        var explicitStore = new WiseDeviceIdentityStore(Path.Combine(root, "explicit.dat"));
        WiseDeviceIdentity explicitId = explicitStore.GetOrCreate("test-device-unique-id");
        Check(explicitId.UniqueId == "test-device-unique-id", "explicit uniqueId should be used for new identities");
    }

    private static async Task TestSignDataAndBroker(string root)
    {
        const string userId = "123456789012345678";
        byte[] publicKey = Enumerable.Range(0, 64).Select(i => (byte)i).ToArray();
        string publicKeyHex = Convert.ToHexString(publicKey);
        byte[] signData = UcsSignData.AssemblePubKey(userId, publicKeyHex.ToLowerInvariant());
        var expected = new List<byte> { (byte)'1', 0 };
        expected.AddRange(Encoding.UTF8.GetBytes(userId));
        expected.Add(0);
        expected.Add((byte)'0');
        expected.Add(0);
        expected.AddRange(Encoding.ASCII.GetBytes(publicKeyHex));
        Check(signData.SequenceEqual(expected), "pubKey sign-data byte layout should match the observed form");
        Check(signData.Length == 151, "an 18-character HUID should produce a 151-byte pubKey sign-data block");

        bool invalidKey = false;
        try { UcsSignData.AssemblePubKey(userId, "00"); }
        catch (ArgumentException) { invalidKey = true; }
        Check(invalidKey, "invalid public-key length should be rejected");

        var authority = new FakeSigningAuthority();
        var broker = new UcsCredentialBroker(authority, uppercaseSignatureHex: true);
        JsonObject credential = await broker.CreateCredentialAsync(new UcsCredentialRequest(
            userId, "dev-A", "device-A", publicKeyHex.ToLowerInvariant()), CancellationToken.None);

        Check(credential["algType"]!.GetValue<int>() == 0, "algType should be 0");
        Check(credential["approveType"]!.GetValue<string>() == "UCS_SELF_APPROVE", "approveType should be UCS_SELF_APPROVE");
        Check(credential["pubKey"]!.GetValue<string>() == publicKeyHex, "pubKey should be normalized upper-case hex");
        Check(credential["signingScope"]!.GetValue<string>() == "pubKey", "signingScope should be pubKey");
        Check(credential["ucsAK"]!.GetValue<string>() == "test-ak", "ucsAK should come from the authority");
        Check(credential["ucsAppName"]!.GetValue<string>() == "com.huawei.hichain", "ucsAppName should use the protocol default");
        Check(credential["ucsSignature"]!.GetValue<string>() == string.Concat(Enumerable.Repeat("AB", 32)),
            "signature should be upper-case hex");
        Check(authority.LastSignData.SequenceEqual(signData), "broker should sign exactly the assembled pubKey sign data");

        var lowerBroker = new UcsCredentialBroker(authority, uppercaseSignatureHex: false);
        JsonObject lowerCredential = await lowerBroker.CreateCredentialAsync(new UcsCredentialRequest(
            userId, "dev-A", "device-A", publicKeyHex), CancellationToken.None);
        Check(lowerCredential["ucsSignature"]!.GetValue<string>() == string.Concat(Enumerable.Repeat("ab", 32)),
            "signature hex case should be configurable");

        bool unsupportedScope = false;
        try
        {
            await broker.CreateCredentialAsync(new UcsCredentialRequest(
                userId, "dev-A", "device-A", publicKeyHex, "default"), CancellationToken.None);
        }
        catch (NotSupportedException) { unsupportedScope = true; }
        Check(unsupportedScope, "unsupported signing scopes should be rejected");
    }

    private static async Task TestLocalAuthority(string root)
    {
        string statePath = Path.Combine(root, "ucs-local-authority.dat");
        var authority = new LocalUcsSigningAuthority(statePath, "HonorHardware.Tests");
        UcsApplicationCredential application = await authority.GetApplicationCredentialAsync();
        byte[] akJson = Convert.FromBase64String(application.UcsAk);
        JsonObject ak = JsonNode.Parse(akJson)!.AsObject();
        Check(ak["akskVersion"]!.GetValue<int>() == 1, "local AK should carry akskVersion=1");
        Check(ak["cty"]!.GetValue<string>() == "wucs", "local AK should carry cty=wucs");
        Check(Encoding.Unicode.GetString(Convert.FromBase64String(ak["appPkgName"]!.GetValue<string>())) == "HonorHardware.Tests",
            "local AK appPkgName should be UTF-16LE base64");
        Check(!string.IsNullOrWhiteSpace(ak["appCertFP"]!.GetValue<string>()), "local AK should have an app certificate fingerprint");
        Check(!string.IsNullOrWhiteSpace(ak["key"]!.GetValue<string>()), "local AK should carry an AK key");
        Check(ak["version"]!.GetValue<int>() == 0, "local AK should carry version=0");
        Check(File.Exists(statePath), "local authority state should be persisted");

        byte[] payload = Encoding.UTF8.GetBytes("local-authority-test");
        byte[] signature1 = await authority.SignAsync(payload);
        byte[] signature2 = await authority.SignAsync(payload);
        Check(signature1.Length == 32, "local authority signature should be 32 bytes");
        Check(signature1.SequenceEqual(signature2), "local HMAC signature should be deterministic");

        var reopened = new LocalUcsSigningAuthority(statePath, "ignored-after-persist");
        JsonObject reopenedAk = JsonNode.Parse(Convert.FromBase64String(
            (await reopened.GetApplicationCredentialAsync()).UcsAk))!.AsObject();
        Check(reopenedAk["appCertFP"]!.GetValue<string>() == ak["appCertFP"]!.GetValue<string>(),
            "reopened local authority should keep its app certificate fingerprint");
        Check((await reopened.SignAsync(payload)).SequenceEqual(signature1),
            "reopened local authority should keep the same signing key");
        Check(reopened.AppPackageName == "HonorHardware.Tests", "reopened local authority should keep its package name");
    }

    private static async Task TestOrchestrator(string root)
    {
        const string userId = "123456789012345678";
        const string tokenValue = "test-account-token";
        const string expectedAuthId =
            "A1B2C3D4A1B2C3D4A1B2C3D4A1B2C3D4A1B2C3D4A1B2C3D4A1B2C3D4A1B2C3D4";
        var identityStore = new WiseDeviceIdentityStore(Path.Combine(root, "orchestrator-identity.dat"));
        WiseDeviceIdentity identity = identityStore.GetOrCreate();
        using ECDsa serverSigner = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        string pkInfoJson = PakeV2Checks.BuildPkInfo(identity.PublicKeyHex, userId, expectedAuthId);
        byte[] pkInfoSign = PakeV2Checks.SignPkInfo(serverSigner, pkInfoJson);
        byte[] serverPk = PakeV2Checks.ExportPublicKey(serverSigner);
        string pkInfoSignHex = Convert.ToHexString(pkInfoSign).ToLowerInvariant();
        string serverPkHex = Convert.ToHexString(serverPk).ToLowerInvariant();
        var handler = new RecordingHandler(JsonNode.Parse(pkInfoJson)!, pkInfoSignHex, serverPkHex);
        using var http = new HttpClient(handler);
        Func<CancellationToken, Task<WiseDeviceAccountToken>> tokenProvider =
            _ => Task.FromResult(new WiseDeviceAccountToken(userId, tokenValue));
        var client = new WiseDeviceClient(http, tokenProvider, origin: "https://wisedevice.test");
        var registrationStore = new WiseDeviceRegistrationStore(Path.Combine(root, "registration.dat"));
        var authority = new FakeSigningAuthority();
        var broker = new UcsCredentialBroker(authority);
        var orchestrator = new WiseDeviceActivationOrchestrator(
            client, tokenProvider, identityStore, registrationStore, broker);

        WiseDeviceRegistration result = await orchestrator.RegisterAsync(
            new WiseDeviceActivationOptions(
                Model: "VGHH-XX",
                ManufacturerId: "001",
                BleMac: "AA:BB:CC:DD:EE:FF"),
            CancellationToken.None);

        Check(result.UniqueId == identity.UniqueId, "registration should be tied to the persisted identity");
        Check(result.DevId == "dev-A", "registration should use the activate devId");
        Check(result.CredentialInfo["credential"]!.GetValue<string>() == "cloud-credential",
            "registration should expose credentialInfo.credential");
        Check(result.Secret!.GetValue<string>() == "super-secret", "registration should expose the activate secret");
        Check(result.PkInfo!.ToJsonString() == JsonNode.Parse(pkInfoJson)!.ToJsonString(),
            "registration should expose the parsed pkInfo object");
        Check(result.PkInfoSignature!.GetValue<string>() == pkInfoSignHex,
            "registration should expose pkInfoSignature");
        Check(result.ServerPk!.GetValue<string>() == serverPkHex,
            "registration should expose serverPk");
        Check(result.Credential["ucsSignature"]!.GetValue<string>() == string.Concat(Enumerable.Repeat("AB", 32)),
            "registration should retain the credential sent to activate");
        Check(registrationStore.Exists, "registration should be persisted");

        WiseDeviceRegistration loaded = registrationStore.Load();
        Check(loaded.UniqueId == result.UniqueId, "registration uniqueId should round-trip through DPAPI");
        Check(loaded.DevId == result.DevId, "registration devId should round-trip through DPAPI");
        Check(loaded.CredentialInfo["credential"]!.GetValue<string>() == "cloud-credential",
            "credentialInfo should round-trip through DPAPI");

        Check(handler.Requests.Count == 3, "orchestrator should issue product, verify-code and activate requests");
        JsonObject productRequest = handler.Requests[0].Body;
        Check(handler.Requests[0].Path.EndsWith("/wisedevice/user-service/v2/devices/product", StringComparison.Ordinal),
            "first request should be product lookup");
        Check(productRequest["manuId"]!.GetValue<string>() == "001" && productRequest["model"]!.GetValue<string>() == "VGHH-XX",
            "product lookup should use the MateBook X Pro profile");

        JsonObject verifyRequest = handler.Requests[1].Body;
        Check(handler.Requests[1].Path.EndsWith("/wisedevice/device-registry/v3/devices/verify-code", StringComparison.Ordinal),
            "second request should be verify-code");
        Check(verifyRequest["unique"]!.GetValue<bool>() && verifyRequest["uniqueId"]!.GetValue<string>() == identity.UniqueId &&
              verifyRequest["prodId"]!.GetValue<string>() == "T1BI",
            "verify-code should use the persisted unique ID and T1BI product ID");

        JsonObject activateRequest = handler.Requests[2].Body;
        Check(handler.Requests[2].Path.EndsWith("/wisedevice/device-registry/v3/devices/activate", StringComparison.Ordinal),
            "third request should be activate");
        Check(activateRequest["verifyCode"]!.GetValue<string>() == "verify-code-value", "activate should carry verifyCode");
        Check(activateRequest["hichainEnable"]!.GetValue<bool>(), "activate should enable HiChain");
        JsonObject activateCredential = activateRequest["credential"]!.AsObject();
        Check(activateCredential["pubKey"]!.GetValue<string>() == identity.PublicKeyHex,
            "activate credential should carry the persisted device public key");
        JsonObject devInfo = activateRequest["devInfo"]!.AsObject();
        Check(devInfo["udid"]!.GetValue<string>() == identity.UniqueId &&
              devInfo["manu"]!.GetValue<string>() == "001" &&
              devInfo["prodId"]!.GetValue<string>() == "T1BI" &&
              devInfo["model"]!.GetValue<string>() == "VGHH-XX" &&
              devInfo["hiv"]!.GetValue<string>() == WiseDeviceDefaults.HiLinkVersion &&
              devInfo["swv"]!.GetValue<string>() == WiseDeviceDefaults.SoftwareVersion &&
              devInfo["protType"]!.GetValue<int>() == WiseDeviceDefaults.ProtocolType &&
              devInfo["bleMac"]!.GetValue<string>() == "AA:BB:CC:DD:EE:FF" &&
              devInfo["setupType"]!.GetValue<int>() == WiseDeviceDefaults.SetupType &&
              devInfo["devType"]!.GetValue<string>() == WiseDeviceDefaults.DeviceType,
            "default devInfo should match the WiseDevice device info contract");

        Check(handler.Requests.All(r => r.Authorization == "Bearer " + tokenValue), "all requests should carry the caller-supplied bearer token");
        Check(handler.Requests.All(r => r.Huid == userId), "all requests should carry the caller-supplied HUID");
        Check(handler.Requests.All(r => r.AppId == "100800075"), "all requests should carry x-appid 100800075");

        WiseDevicePakeV2Material material = result.CreatePakeV2Material(identity, "test-device-id");
        Check(material.UserId == userId &&
              material.DeviceIdSelf == "test-device-id" &&
              material.DevIdSelf == expectedAuthId &&
              material.PkInfoJson == pkInfoJson &&
              material.PkInfoSignature.SequenceEqual(pkInfoSign) &&
              material.ServerPk.SequenceEqual(serverPk),
            "registration should map to complete PAKE v2 material");
        using HiChainAccountPakeV2Client pake = HiChainAccountPakeV2Client.FromMaterial(material);
        Check(pake.CreateInitialMessage()["authForm"]!.GetValue<int>() == 1,
            "PAKE v2 client built from registration should start an authForm=1 exchange");
        const string expectedServerDeviceId =
            "1122334455667788112233445566778811223344556677881122334455667788";
        const string expectedServerDevId =
            "8877665544332211887766554433221188776655443322118877665544332211";
        PakeV2Checks.RunHandshakeFromMaterial(material, serverSigner, expectedServerDeviceId, expectedServerDevId);

        JsonObject cloudPkInfo = JsonNode.Parse(pkInfoJson)!.AsObject();
        cloudPkInfo.Remove("devicePk");
        cloudPkInfo["pubKey"] = identity.PublicKeyHex;
        Check(WiseDevicePkInfo.ReadDevicePk(cloudPkInfo.ToJsonString()).SequenceEqual(identity.PublicKey),
            "pkInfo reader should support the cloud pubKey field");

        const string cloudServerPk = "{\"reeCirclePk\":[],\"teeCirclePk\":[],\"version\":1}";
        var cloudStyleResponse = new JsonObject
        {
            ["devId"] = "dev-B",
            ["secret"] = "cloud-secret",
            ["credentialInfo"] = new JsonObject
            {
                ["pkInfo"] = pkInfoJson,
                ["pkInfoSignature"] = pkInfoSignHex,
                ["serverPk"] = cloudServerPk,
                ["serverPkSignature"] = "00",
                ["serverPkSigningCert"] = "cert"
            }
        };
        WiseDeviceRegistration cloudStyle = WiseDeviceRegistration.FromActivationResponse(
            cloudStyleResponse,
            identity.UniqueId,
            "fallback",
            new JsonObject { ["algType"] = 0 });
        Check(cloudStyle.PkInfo is JsonValue &&
              cloudStyle.PkInfo.GetValue<string>() == pkInfoJson,
            "registration should preserve stringified credentialInfo.pkInfo");
        Check(cloudStyle.PkInfoSignature!.GetValue<string>() == pkInfoSignHex,
            "registration should read credentialInfo.pkInfoSignature");
        Check(cloudStyle.ServerPk!.GetValue<string>() == cloudServerPk,
            "registration should preserve stringified credentialInfo.serverPk");
        Check(cloudStyle.ServerPkSignature!.GetValue<string>() == "00" &&
              cloudStyle.ServerPkSigningCert!.GetValue<string>() == "cert",
            "registration should expose serverPk signature material");
        Check(cloudStyle.Secret!.GetValue<string>() == "cloud-secret",
            "registration should expose the top-level cloud secret");

        string cloudPkInfoJson = cloudPkInfo.ToJsonString();
        byte[] cloudPkInfoSign = PakeV2Checks.SignPkInfo(serverSigner, cloudPkInfoJson);
        string cloudPkInfoSignHex = Convert.ToHexString(cloudPkInfoSign).ToLowerInvariant();
        var serverPkEnvelope = new JsonObject
        {
            ["reeCirclePk"] = new JsonArray(new JsonObject
            {
                ["algType"] = 0,
                ["version"] = 1,
                ["pubKey"] = serverPkHex
            }),
            ["teeCirclePk"] = new JsonArray(new JsonObject
            {
                ["algType"] = 0,
                ["version"] = 1,
                ["pubKey"] = serverPkHex
            }),
            ["version"] = 1
        };
        var envelopeResponse = new JsonObject
        {
            ["devId"] = "dev-C",
            ["secret"] = "cloud-secret",
            ["credentialInfo"] = new JsonObject
            {
                ["pkInfo"] = cloudPkInfoJson,
                ["pkInfoSignature"] = cloudPkInfoSignHex,
                ["serverPk"] = serverPkEnvelope.ToJsonString()
            }
        };
        WiseDeviceRegistration envelopeRegistration = WiseDeviceRegistration.FromActivationResponse(
            envelopeResponse,
            identity.UniqueId,
            "fallback",
            new JsonObject { ["algType"] = 0 });
        WiseDevicePakeV2Material envelopeMaterial =
            envelopeRegistration.CreatePakeV2Material(identity, "test-device-id");
        Check(envelopeMaterial.PkInfoJson == cloudPkInfoJson &&
              envelopeMaterial.PkInfoSignature.SequenceEqual(cloudPkInfoSign) &&
              envelopeMaterial.ServerPk.SequenceEqual(serverPk) &&
              envelopeMaterial.DevIdSelf == expectedAuthId,
            "registration should resolve a serverPk envelope into PAKE v2 material");
        using HiChainAccountPakeV2Client envelopeClient =
            HiChainAccountPakeV2Client.FromMaterial(envelopeMaterial);
        Check(envelopeClient.CreateInitialMessage()["authForm"]!.GetValue<int>() == 1,
            "resolved serverPk envelope should initialize the PAKE v2 client");

        bool rejectedMismatch = false;
        try
        {
            _ = result.CreatePakeV2Material(WiseDeviceIdentity.CreateNew(), "test-device-id");
        }
        catch (InvalidDataException)
        {
            rejectedMismatch = true;
        }
        Check(rejectedMismatch, "registration material mapping should reject a different local identity");
    }

    private sealed class FakeSigningAuthority : IUcsSigningAuthority
    {
        public byte[] LastSignData { get; private set; } = [];
        public Task<UcsApplicationCredential> GetApplicationCredentialAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new UcsApplicationCredential("test-ak"));
        public Task<byte[]> SignAsync(ReadOnlyMemory<byte> signData, CancellationToken cancellationToken = default)
        {
            LastSignData = signData.ToArray();
            return Task.FromResult(Enumerable.Repeat((byte)0xAB, 32).ToArray());
        }
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        private readonly JsonNode pkInfo;
        private readonly string pkInfoSignature;
        private readonly string serverPk;

        public RecordingHandler(JsonNode pkInfo, string pkInfoSignature, string serverPk)
        {
            this.pkInfo = pkInfo.DeepClone();
            this.pkInfoSignature = pkInfoSignature;
            this.serverPk = serverPk;
        }

        public List<RecordedRequest> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string raw = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            JsonObject body = JsonNode.Parse(raw)?.AsObject() ?? throw new InvalidDataException("request body was not a JSON object");
            string path = request.RequestUri?.AbsolutePath ?? string.Empty;
            Requests.Add(new RecordedRequest(
                path,
                body,
                request.Headers.Authorization?.ToString() ?? string.Empty,
                request.Headers.TryGetValues("x-huid", out IEnumerable<string>? huid) ? huid.Single() : string.Empty,
                request.Headers.TryGetValues("x-appid", out IEnumerable<string>? appid) ? appid.Single() : string.Empty));

            JsonObject response = path switch
            {
                var p when p.EndsWith("/devices/product", StringComparison.Ordinal)
                    => new JsonObject { ["prodId"] = "T1BI" },
                var p when p.EndsWith("/devices/verify-code", StringComparison.Ordinal)
                    => new JsonObject
                    {
                        ["devId"] = "dev-A",
                        ["verifyCode"] = "verify-code-value",
                        ["psk"] = "one-time-psk"
                    },
                var p when p.EndsWith("/devices/activate", StringComparison.Ordinal)
                    => new JsonObject
                    {
                        ["devId"] = "dev-A",
                        ["secret"] = "super-secret",
                        ["credentialInfo"] = new JsonObject
                        {
                            ["credential"] = "cloud-credential",
                            ["bleMac"] = "mac",
                            ["productId"] = "T1BI"
                        },
                        ["pkInfo"] = pkInfo.DeepClone(),
                        ["pkInfoSignature"] = pkInfoSignature,
                        ["serverPk"] = serverPk
                    },
                _ => throw new InvalidDataException("unexpected request path: " + path)
            };
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(response.ToJsonString(), Encoding.UTF8, "application/json")
            };
        }
    }

    private sealed record RecordedRequest(string Path, JsonObject Body, string Authorization, string Huid, string AppId);
}
