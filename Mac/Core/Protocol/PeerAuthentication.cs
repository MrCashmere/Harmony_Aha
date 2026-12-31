using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using CommShare.Mac;

namespace HwCommShare.Independent;

/// <summary>Ordinary independently paired SoftBus sessions, shared by BR and P2P.</summary>
internal sealed class PeerAuthentication(AuthLink link, Action<AuthDetails>? observed)
{
    private AuthDetails details = new(link, AuthStep.Identity);
    private string? deviceHash, accountHash;
    private int? user;
    internal AuthStep Step => details.Step;
    internal string Uuid { get; private set; } = "";
    internal bool Compress => details.SupportsCompression == true;

    internal void Report(AuthStep step)
    {
        details = details with { Step = step };
        observed?.Invoke(details);
    }

    private static int? Number(JsonElement root, string key)
    {
        if (!root.TryGetProperty(key, out var value))
            return null;
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var result))
            throw new InvalidDataException("Invalid authentication parameter.");
        return result;
    }

    private static bool Compression(JsonElement root)
    {
        if (!root.TryGetProperty("supportInfoCompress", out var value))
            return false;
        return value.ValueKind switch
        {
            JsonValueKind.String when value.GetString() == "true" => true,
            JsonValueKind.String when value.GetString() == "false" => false,
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw new ShareException(Fault.NodeCompression)
        };
    }

    internal void AcceptIdentity(JsonElement root, string boundDevice, string? boundUuid = null)
    {
        if (Step != AuthStep.Identity || root.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Unexpected identity message.");
        CheckRejection(root);
        if (root.GetProperty("TECmd").GetString() != "retAuthInfo")
            throw new InvalidDataException("Unexpected identity command.");
        if (!string.Equals(root.GetProperty("TEDeviceId").GetString(), boundDevice, StringComparison.OrdinalIgnoreCase))
            throw new ShareException(Fault.PeerIdentity);
        string? uuid = root.GetProperty("TEData").GetString();
        if (uuid is not { Length: 64 } || !uuid.All(char.IsAsciiHexDigit) ||
            boundUuid != null && uuid != boundUuid)
            throw new ShareException(Fault.PeerIdentity);

        int version = Number(root, "authVersion") ?? 0;
        int? softBus = Number(root, "softbusVersion");
        bool requested = root.TryGetProperty("IS_NEED_PACK_CERT", out var pack) && pack.GetBoolean();
        details = details with { PeerVersion = version, SoftBusVersion = softBus, CertificateRequested = requested };
        try { details = details with { SupportsCompression = Compression(root) }; }
        finally { Report(AuthStep.Capabilities); }
        if (version is < 0 or > 3)
            throw new ShareException(Fault.PeerAuthVersion);

        // OpenHarmony 7, auth_session_json.c, PackUDIDAbatementFlag, PackCertificateInfo and
        // UnpackCertificateInfo: this flag asks the sender to pack its OWN hardware attestation
        // when available. It isn't a certificate sent by the peer. A Mac cannot attest as a
        // Huawei device. Limit this extension to the documented modern, hash-bound profile.
        // The phone still has to accept our ordinary (unattested) node and return its CloseAck.
        RejectUnverifiableChain(root);
        deviceHash = root.TryGetProperty("UDID_SHORT_HASH", out var h) ? h.GetString() : null;
        accountHash = root.TryGetProperty("accountHash", out var a) ? a.GetString() : null;
        user = Number(root, "USERID");
        if (requested && (version < 2 || softBus is not (100 or 101) ||
            deviceHash is not { Length: 16 } || accountHash is not { Length: 64 }))
            throw new ShareException(Fault.Certificate);
        if (version >= 2 && (deviceHash is not { Length: 16 } || accountHash is not { Length: 64 } ||
            !deviceHash.All(char.IsAsciiHexDigitLower) || !accountHash.All(char.IsAsciiHexDigitLower)))
            throw new ShareException(Fault.NodeValidation);
        Uuid = uuid;
    }

    private static void RejectUnverifiableChain(JsonElement root)
    {
        if (root.TryGetProperty("ATTEST_CERTS", out _) || root.TryGetProperty("DEVICE_CERTS", out _) ||
            root.TryGetProperty("MANUFACTURE_CERTS", out _) || root.TryGetProperty("ROOT_CERTS", out _))
            throw new ShareException(Fault.Certificate);
    }

    internal static void CheckRejection(JsonElement root)
    {
        int? code = Number(root, "errorCode");
        if (root.TryGetProperty("payload", out var payload) && payload.ValueKind == JsonValueKind.Object)
            code ??= Number(payload, "errorCode");
        if (code.HasValue)
            throw new ShareException(Fault.PeerRejected, code);
    }

    internal byte[] EncryptNode(ReadOnlySpan<byte> key, long sequence, ReadOnlySpan<byte> plaintext)
    {
        if (!Compress)
            return SoftBusSessionCipher.Encrypt(key, sequence, plaintext);
        if (plaintext.Length is <= 0 or > SoftBusSessionCipher.MaximumPlaintextLength)
            throw new InvalidDataException("Invalid local NodeInfo size.");
        using var output = new MemoryStream();
        try
        {
            using (var gzip = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true))
                gzip.Write(plaintext);
            return SoftBusSessionCipher.Encrypt(key, sequence, output.GetBuffer().AsSpan(0, checked((int)output.Length)));
        }
        finally { CryptographicOperations.ZeroMemory(output.GetBuffer()); }
    }

    internal string? VerifyNode(ReadOnlySpan<byte> key, AuthenticationFrame frame, string boundDevice)
    {
        if (Step != AuthStep.NodeInfo || details.PeerVersion is not int version)
            throw new InvalidDataException("Out-of-order NodeInfo.");
        details = details with { NodeCompressed = frame.Flag == 1 };
        Report(AuthStep.NodeInfo);
        if (frame.Flag is not (0 or 1) || frame.Flag == 1 && !Compress)
            throw new ShareException(Fault.NodeCompression);
        // Verify the session tag before interpreting or expanding any data.
        byte[] decrypted = SoftBusSessionCipher.Decrypt(key, frame.Sequence, frame.Payload);
        byte[] plaintext = decrypted;
        try
        {
            if (frame.Flag == 1)
                plaintext = Expand(decrypted);
            var bytes = plaintext.AsMemory();
            if (bytes.Span[^1] == 0)
                bytes = bytes[..^1];
            using var json = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 32, AllowDuplicateProperties = false });
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("Malformed NodeInfo.");
            RejectUnverifiableChain(root);
            CheckRejection(root);
            // Device, user, version, UDID and account commitments must all match.
            BrNodeInfoCodec.ValidatePeerNodeInfo(plaintext, boundDevice, version, user,
                expectedUdidHash: deviceHash, expectedAccountHash: accountHash);
            if (details.CertificateRequested == true && !root.TryGetProperty("authVersion", out _))
                throw new ShareException(Fault.NodeValidation);
            return root.TryGetProperty("NETWORK_ID", out var net) ? net.GetString() : null;
        }
        catch (Exception e) when (e is InvalidDataException or JsonException or InvalidOperationException)
        {
            throw new ShareException(Fault.NodeValidation);
        }
        finally
        {
            if (!ReferenceEquals(plaintext, decrypted))
                CryptographicOperations.ZeroMemory(plaintext);
            CryptographicOperations.ZeroMemory(decrypted);
        }
    }

    private static byte[] Expand(byte[] compressed)
    {
        if (compressed.Length < 18 || !compressed.AsSpan(0, 3).SequenceEqual<byte>([0x1f, 0x8b, 0x08]))
            throw new ShareException(Fault.NodeCompression);
        uint size = BinaryPrimitives.ReadUInt32LittleEndian(compressed.AsSpan(compressed.Length - 4));
        if (size is 0 or > SoftBusSessionCipher.MaximumPlaintextLength)
            throw new ShareException(Fault.NodeCompression);
        try
        {
            byte[] data = BrNodeInfoCodec.DecodePlaintext(compressed, compressed: true);
            if (data.Length == size)
                return data;
            CryptographicOperations.ZeroMemory(data);
            throw new ShareException(Fault.NodeCompression);
        }
        catch (InvalidDataException) { throw new ShareException(Fault.NodeCompression); }
    }
}
