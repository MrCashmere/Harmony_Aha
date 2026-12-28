namespace HonorHardware.WiseDevice;

/// <summary>
/// Complete input set for the authForm=1 PAKE v2 client after mapping a successful
/// WiseDevice activation response to the local P-256 identity.
/// </summary>
public sealed record WiseDevicePakeV2Material(
    WiseDeviceIdentity Identity,
    string UserId,
    string DeviceIdSelf,
    string DevIdSelf,
    string PkInfoJson,
    byte[] PkInfoSignature,
    byte[] ServerPk,
    int CredentialType = HiChainAccountPakeV2Client.CredentialTypeAsymmetric);
