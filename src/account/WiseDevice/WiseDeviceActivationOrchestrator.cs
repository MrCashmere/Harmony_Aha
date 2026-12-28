using HonorHardware.Identity;
using System.Text.Json.Nodes;

namespace HonorHardware.WiseDevice;

/// <summary>
/// Optional overrides for the clean-room device-registration flow. DevInfo is normally
/// taken from the verify-code response when present; if neither the options nor the
/// response provides one, the WiseDevice devInfo contract is built from the profile,
/// activation options and BLE MAC.
/// </summary>
public sealed record WiseDeviceActivationOptions(
    string? Model = null,
    string ManufacturerId = WiseDeviceDefaults.ManufacturerId,
    string? UniqueId = null,
    JsonNode? DevInfo = null,
    bool HichainEnable = true,
    string UcsAppName = WiseDeviceDefaults.UcsAppName,
    string? BleMac = null,
    string? HiLinkVersion = null,
    string? SoftwareVersion = null);

/// <summary>
/// Runs the self-developed registration sequence:
/// product lookup -> verify-code -> clean-room UCS credential -> activate -> DPAPI
/// persistence. It never invokes a Huawei component.
/// </summary>
public sealed class WiseDeviceActivationOrchestrator
{
    private readonly WiseDeviceClient client;
    private readonly Func<CancellationToken, Task<WiseDeviceAccountToken>> tokenProvider;
    private readonly WiseDeviceIdentityStore identityStore;
    private readonly WiseDeviceRegistrationStore registrationStore;
    private readonly IUcsCredentialBroker credentialBroker;

    public WiseDeviceActivationOrchestrator(
        WiseDeviceClient client,
        Func<CancellationToken, Task<WiseDeviceAccountToken>> tokenProvider,
        WiseDeviceIdentityStore identityStore,
        WiseDeviceRegistrationStore registrationStore,
        IUcsCredentialBroker credentialBroker)
    {
        this.client = client ?? throw new ArgumentNullException(nameof(client));
        this.tokenProvider = tokenProvider ?? throw new ArgumentNullException(nameof(tokenProvider));
        this.identityStore = identityStore ?? throw new ArgumentNullException(nameof(identityStore));
        this.registrationStore = registrationStore ?? throw new ArgumentNullException(nameof(registrationStore));
        this.credentialBroker = credentialBroker ?? throw new ArgumentNullException(nameof(credentialBroker));
    }

    public async Task<WiseDeviceRegistration> RegisterAsync(
        WiseDeviceActivationOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        options ??= new WiseDeviceActivationOptions();
        if (string.IsNullOrWhiteSpace(options.ManufacturerId))
            throw new ArgumentException("ManufacturerId is required.", nameof(options));
        if (string.IsNullOrWhiteSpace(options.UcsAppName))
            throw new ArgumentException("UcsAppName is required.", nameof(options));

        WiseDeviceIdentity identity = identityStore.GetOrCreate(options.UniqueId);
        WiseDeviceAccountToken account = await tokenProvider(cancellationToken).ConfigureAwait(false);
        if (account is null || string.IsNullOrWhiteSpace(account.Huid) ||
            string.IsNullOrWhiteSpace(account.AccessToken))
            throw new InvalidOperationException("An account Huid and access token are required.");

        string model = string.IsNullOrWhiteSpace(options.Model)
            ? DeviceIdentityProfile.Load()?.Model ?? WiseDeviceDefaults.Model
            : options.Model;
        WiseDeviceProduct product = await client.QueryProductAsync(
            model,
            options.ManufacturerId,
            cancellationToken).ConfigureAwait(false);
        WiseDeviceVerifyCode verify = await client.RequestVerifyCodeAsync(
            identity.UniqueId,
            product.ProdId,
            cancellationToken).ConfigureAwait(false);

        JsonObject credential = await credentialBroker.CreateCredentialAsync(
            new UcsCredentialRequest(
                UserId: account.Huid,
                DevId: verify.DevId,
                DeviceId: identity.UniqueId,
                PublicKey: identity.PublicKeyHex,
                SigningScope: UcsCredentialBroker.PubKeyScope,
                UcsAppName: options.UcsAppName),
            cancellationToken).ConfigureAwait(false);

        JsonNode devInfo = options.DevInfo?.DeepClone()
            ?? verify.Root["devInfo"]?.DeepClone()
            ?? product.Root["devInfo"]?.DeepClone()
            ?? BuildDefaultDevInfo(identity, product.ProdId, model, options);

        var activateBody = new JsonObject
        {
            ["credential"] = credential,
            ["devInfo"] = devInfo,
            ["hichainEnable"] = options.HichainEnable,
            ["verifyCode"] = verify.VerifyCode
        };
        JsonObject response = await client.ActivateAsync(activateBody, cancellationToken).ConfigureAwait(false);
        WiseDeviceRegistration registration = WiseDeviceRegistration.FromActivationResponse(
            response,
            identity.UniqueId,
            verify.DevId,
            credential);
        registrationStore.Save(registration);
        return registration;
    }

    private static JsonObject BuildDefaultDevInfo(
        WiseDeviceIdentity identity,
        string prodId,
        string model,
        WiseDeviceActivationOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.BleMac))
            throw new InvalidOperationException(
                "A BLE MAC is required to build the default WiseDevice devInfo.");
        string hiLinkVersion = string.IsNullOrWhiteSpace(options.HiLinkVersion)
            ? WiseDeviceDefaults.HiLinkVersion
            : options.HiLinkVersion;
        string softwareVersion = string.IsNullOrWhiteSpace(options.SoftwareVersion)
            ? WiseDeviceDefaults.SoftwareVersion
            : options.SoftwareVersion;
        return new JsonObject
        {
            ["udid"] = identity.UniqueId,
            ["manu"] = options.ManufacturerId,
            ["prodId"] = prodId,
            ["model"] = model,
            ["hiv"] = hiLinkVersion,
            ["swv"] = softwareVersion,
            ["protType"] = WiseDeviceDefaults.ProtocolType,
            ["bleMac"] = options.BleMac.Trim(),
            ["setupType"] = WiseDeviceDefaults.SetupType,
            ["devType"] = WiseDeviceDefaults.DeviceType
        };
    }
}
