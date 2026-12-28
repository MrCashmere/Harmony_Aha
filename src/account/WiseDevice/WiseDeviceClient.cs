using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using HonorHardware.Identity;

namespace HonorHardware.WiseDevice;

/// <summary>
/// An account access token for x-appid 100800075. It is supplied by the caller so this
/// library has no dependency on any Huawei login or account runtime component.
/// </summary>
public sealed record WiseDeviceAccountToken(string Huid, string AccessToken);

public sealed record WiseDeviceProduct(string ProdId, JsonObject Root);

public sealed record WiseDeviceVerifyCode(string DevId, string VerifyCode, string Psk, JsonObject Root);

public static class WiseDeviceDefaults
{
    public const string ManufacturerId = "001";
    public const string Model = "VGHH-XX";
    public const string ProdId = "T1BI";
    public const string DeviceType = "00C";
    public const string UcsAppName = "com.huawei.hichain";
    public const string HiLinkVersion = "1.1.0.30";
    public const string SoftwareVersion = "14.0.3.500(C233)";
    public const int ProtocolType = 1;
    public const int SetupType = 0;
}

public sealed class WiseDeviceException : Exception
{
    public WiseDeviceException(int statusCode, string responseBody)
        : base($"WiseDevice request failed (HTTP {statusCode}).")
    {
        StatusCode = statusCode;
        ResponseBody = responseBody;
    }

    public int StatusCode { get; }
    public string ResponseBody { get; }
}

/// <summary>
/// Clean-room WiseDevice client for /devices/product, /devices/verify-code and
/// /devices/activate. The account token is supplied by the caller; credential signing is
/// supplied through IUcsCredentialBroker or directly as an activate body.
/// </summary>
public sealed class WiseDeviceClient
{
    public const string DefaultOrigin = "https://wisedevice-drcn.things.dbankcloud.cn";
    public const string DefaultAppId = "100800075";
    public const string DefaultAppVersion = WiseDeviceDefaults.SoftwareVersion;
    public const string ServiceChain = "MatebookManager";

    private readonly HttpClient http;
    private readonly Func<CancellationToken, Task<WiseDeviceAccountToken>> tokenProvider;
    private readonly string appId;
    private readonly string appVersion;
    private readonly string origin;

    public WiseDeviceClient(
        HttpClient http,
        Func<CancellationToken, Task<WiseDeviceAccountToken>> tokenProvider,
        string appId = DefaultAppId,
        string appVersion = DefaultAppVersion,
        string origin = DefaultOrigin)
    {
        this.http = http ?? throw new ArgumentNullException(nameof(http));
        this.tokenProvider = tokenProvider ?? throw new ArgumentNullException(nameof(tokenProvider));
        this.appId = appId;
        this.appVersion = appVersion;
        this.origin = origin.TrimEnd('/');
    }

    /// <summary>
    /// POST /wisedevice/user-service/v2/devices/product.
    /// Requires an account bearer token issued for the configured x-appid.
    /// </summary>
    public async Task<WiseDeviceProduct> QueryProductAsync(
        string? model = null,
        string manufacturerId = WiseDeviceDefaults.ManufacturerId,
        CancellationToken cancellationToken = default)
    {
        string effectiveModel = model ?? DeviceIdentityProfile.Load()?.Model ?? WiseDeviceDefaults.Model;
        var body = new JsonObject
        {
            ["manuId"] = manufacturerId,
            ["model"] = effectiveModel
        };
        JsonObject root = await PostAsync("/wisedevice/user-service/v2/devices/product", body, cancellationToken);
        string prodId = ReadString(root, "prodId");
        return new WiseDeviceProduct(prodId, root);
    }

    /// <summary>
    /// POST /wisedevice/device-registry/v3/devices/verify-code.
    /// Returns one-time values; never write them to logs.
    /// </summary>
    public async Task<WiseDeviceVerifyCode> RequestVerifyCodeAsync(
        string uniqueId,
        string prodId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(uniqueId)) throw new ArgumentException("uniqueId is required.", nameof(uniqueId));
        if (string.IsNullOrWhiteSpace(prodId)) throw new ArgumentException("prodId is required.", nameof(prodId));
        var body = new JsonObject
        {
            ["unique"] = true,
            ["uniqueId"] = uniqueId,
            ["prodId"] = prodId
        };
        JsonObject root = await PostAsync("/wisedevice/device-registry/v3/devices/verify-code", body, cancellationToken);
        return new WiseDeviceVerifyCode(
            ReadString(root, "devId"),
            ReadString(root, "verifyCode"),
            ReadString(root, "psk"),
            root);
    }

    /// <summary>
    /// POST /wisedevice/device-registry/v3/devices/activate with a caller-supplied
    /// body, including the credential object produced by the chosen clean-room
    /// credential broker.
    /// </summary>
    public Task<JsonObject> ActivateAsync(JsonObject activateBody, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(activateBody);
        return PostAsync("/wisedevice/device-registry/v3/devices/activate", activateBody, cancellationToken);
    }

    private async Task<JsonObject> PostAsync(string path, JsonObject body, CancellationToken cancellationToken)
    {
        WiseDeviceAccountToken token = await tokenProvider(cancellationToken).ConfigureAwait(false);
        if (token is null || string.IsNullOrWhiteSpace(token.Huid) || string.IsNullOrWhiteSpace(token.AccessToken))
            throw new InvalidOperationException("An account huid and access token are required.");

        using var request = new HttpRequestMessage(HttpMethod.Post, origin + path)
        {
            Content = JsonContent.Create(body)
        };
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token.AccessToken);
        request.Headers.TryAddWithoutValidation("x-huid", token.Huid);
        request.Headers.TryAddWithoutValidation("x-appid", appId);
        request.Headers.TryAddWithoutValidation("x-version", appVersion);
        request.Headers.TryAddWithoutValidation("x-service-chain", ServiceChain);

        using HttpResponseMessage response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        string raw = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new WiseDeviceException((int)response.StatusCode, raw);

        try
        {
            return JsonNode.Parse(raw) as JsonObject
                ?? throw new InvalidDataException("WiseDevice response was not a JSON object.");
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("WiseDevice response was not valid JSON.", exception);
        }
    }

    private static string ReadString(JsonObject root, string field)
    {
        if (root[field] is JsonValue value && value.TryGetValue<string>(out string? text) &&
            !string.IsNullOrWhiteSpace(text))
            return text;
        throw new InvalidDataException($"WiseDevice response did not contain '{field}'.");
    }
}
