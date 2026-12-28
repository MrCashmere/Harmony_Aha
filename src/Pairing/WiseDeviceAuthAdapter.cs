using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HonorHardware.WiseDevice;

namespace HwCommShare.Independent;

public enum AccountPakeV2Mode
{
    Off = 0,
    Auto = 1,
    Only = 2,
    DerivedAuto = 3,
    DerivedOnly = 4
}

public sealed record AccountPakeV2Options(
    AccountPakeV2Mode Mode,
    string? IdentityPath = null,
    string? RegistrationPath = null)
{
    public bool Enabled => Mode != AccountPakeV2Mode.Off;
    public bool AllowFallbackToPaired => Mode is AccountPakeV2Mode.Auto or AccountPakeV2Mode.DerivedAuto;
    public WiseDeviceStaticSharedKeyMode StaticSharedKeyMode =>
        Mode is AccountPakeV2Mode.DerivedAuto or AccountPakeV2Mode.DerivedOnly
            ? WiseDeviceStaticSharedKeyMode.DerivedSecret
            : WiseDeviceStaticSharedKeyMode.ReferenceAliasString;

    public static AccountPakeV2Options Parse(string? text) => (text ?? "off").Trim().ToLowerInvariant() switch
    {
        "" or "off" or "false" or "none" => new(AccountPakeV2Mode.Off),
        "auto" or "true" => new(AccountPakeV2Mode.Auto),
        "only" => new(AccountPakeV2Mode.Only),
        "derived" or "derived-auto" => new(AccountPakeV2Mode.DerivedAuto),
        "derived-only" or "only-derived" => new(AccountPakeV2Mode.DerivedOnly),
        _ => throw new ArgumentException($"Unsupported --account-pake value: {text}")
    };
}

/// <summary>
/// Clean adapter between WiseDevice authForm=1 PAKE v2 and OpenHarmony SoftBus
/// compatible_auth_sub_session framing (NUL-terminated JSON with isDeviceLevel and alternative).
/// </summary>
public static class WiseDeviceAuthAdapter
{
    public const int GroupErrorMsg = 0x8080;

    public static bool TryLoadMaterial(
        AccountPakeV2Options? options,
        string localSoftBusDeviceId,
        out WiseDevicePakeV2Material? material,
        out string? unavailableReason)
    {
        material = null;
        unavailableReason = null;
        if (options is null || !options.Enabled)
        {
            unavailableReason = "disabled";
            return false;
        }
        try
        {
            var idStore = new WiseDeviceIdentityStore(options.IdentityPath);
            var regStore = new WiseDeviceRegistrationStore(options.RegistrationPath);
            if (!idStore.Exists || !regStore.Exists)
            {
                unavailableReason = "store-missing";
                return false;
            }
            WiseDeviceIdentity identity = idStore.Load();
            WiseDeviceRegistration registration = regStore.Load();
            material = registration.CreatePakeV2Material(identity, localSoftBusDeviceId);
            return true;
        }
        catch (Exception ex)
        {
            unavailableReason = ex.GetType().Name;
            return false;
        }
    }

    public static byte[] EncodeTransmitMessage(JsonObject message, bool isDeviceLevel, string? alternativeGroupId = null)
    {
        JsonObject clone = message.DeepClone().AsObject();
        clone["isDeviceLevel"] = isDeviceLevel;
        if (!string.IsNullOrWhiteSpace(alternativeGroupId))
            clone["alternative"] = alternativeGroupId;
        byte[] json = Encoding.UTF8.GetBytes(clone.ToJsonString());
        byte[] nulTerminated = new byte[json.Length + 1];
        json.CopyTo(nulTerminated, 0);
        return nulTerminated;
    }

    public static bool IsAccountPakePeerRejection(JsonElement root, out int? errorCode, out int? step, out int? groupErrorMsg)
    {
        errorCode = null;
        step = null;
        groupErrorMsg = null;
        if (root.ValueKind != JsonValueKind.Object) return false;

        if (root.TryGetProperty("step", out var stepProp) && stepProp.ValueKind == JsonValueKind.Number && stepProp.TryGetInt32(out int s))
            step = s;
        if (root.TryGetProperty("groupErrorMsg", out var gemProp) && gemProp.ValueKind == JsonValueKind.Number && gemProp.TryGetInt32(out int g))
            groupErrorMsg = g;
        if (root.TryGetProperty("errorCode", out var errProp) && errProp.ValueKind == JsonValueKind.Number && errProp.TryGetInt32(out int e))
            errorCode = e;
        else if (root.TryGetProperty("payload", out var payload) && payload.ValueKind == JsonValueKind.Object &&
                 payload.TryGetProperty("errorCode", out var pErr) && pErr.ValueKind == JsonValueKind.Number && pErr.TryGetInt32(out int pe))
            errorCode = pe;
        else if (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object &&
                 data.TryGetProperty("errorCode", out var dErr) && dErr.ValueKind == JsonValueKind.Number && dErr.TryGetInt32(out int de))
            errorCode = de;

        return groupErrorMsg is not null || step == GroupErrorMsg || errorCode is not null;
    }
}
