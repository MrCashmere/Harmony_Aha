using System.Buffers.Binary;
using System.Text;
using HwCommShare.Independent;

internal static partial class Lab
{
    private static void Put(byte[] packet, int offset, int value) =>
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(offset), value);

    private static byte[] Message(int length, int endpoint, ushort id = 0)
    {
        var packet = new byte[length];
        Put(packet, 12, endpoint);
        Put(packet, 16, length - 20);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(22), id);
        return packet;
    }

    private static byte[] Capabilities()
    {
        var b = Message(84, 1);
        b[21] = 0x3e; b[22] = 1; b[23] = 0x3c;
        Put(b, 28, 14); Put(b, 40, 1); Put(b, 52, 1);
        Put(b, 72, 3); Put(b, 76, 1); Put(b, 80, 3);
        return b;
    }

    private static void Sent(ModemControlState phone, PreparedModemSend effect, ModemSendPurpose expected)
    {
        using (effect)
        {
            Check(effect.Purpose == expected && phone.MarkWritten(effect).Count == 0);
            Expect<InvalidOperationException>(() => phone.MarkWritten(effect));
        }
    }

    private static byte[] MakeSetup(int token)
    {
        var packet = Message(816, 3, 12001);
        packet[20] = 2;
        Encoding.ASCII.GetBytes(Local).CopyTo(packet, 32);
        Encoding.ASCII.GetBytes(Phone).CopyTo(packet, 160);
        Put(packet, 292, 520);
        const int body = 296;
        Put(packet, body + 16, 1);
        Put(packet, body + 20, 2);
        Encoding.ASCII.GetBytes("IPV4V6").CopyTo(packet, body + 24);
        Encoding.ASCII.GetBytes("rmnet0").CopyTo(packet, body + 104);
        Encoding.ASCII.GetBytes("10.99.77.55/24").CopyTo(packet, body + 184);
        Encoding.ASCII.GetBytes("1.1.1.1").CopyTo(packet, body + 264);
        Put(packet, body + 512, token);
        return packet;
    }

    private static void TestModem()
    {
        using var m = new ModemControlState(Local, Phone, true, Ledger);
        Expect<InvalidOperationException>(() => m.PreparePeerRoute(Link.Source()));
        Sent(m, m.HandleControl(Capabilities()).Single(), ModemSendPurpose.Capability);
        var handshake = new byte[72];
        handshake[66] = 201; handshake[67] = 201;
        byte[] Init() => RilEnvelope.CreateInitialization(4, handshake, Phone, Local, 0);
        var status = Message(324, 3, 14005);
        Put(status, 288, 32); Put(status, 292, 1); Put(status, 296, 1); Put(status, 316, 1);
        Check(m.HandleControl(status).Count == 0);
        Sent(m, m.HandleControl(RilEnvelope.CreateInitialization(14023, [0], Phone, Local, 0)).Single(),
            ModemSendPurpose.RilSupport);
        Sent(m, m.HandleControl(Init()).Single(), ModemSendPurpose.RilHandshake);
        Check(!m.CanAdmitUser && !m.RilHandshakeConfirmed);
        handshake[65] = 1;
        var activate = m.HandleControl(Init()).Single();
        Check(!m.CanAdmitUser && m.RilHandshakeConfirmed);
        var accepted = Message(300, 3, 14026);
        Put(accepted, 288, 12); Put(accepted, 292, 1);
        Expect<InvalidDataException>(() => m.HandleControl(accepted));
        Sent(m, activate, ModemSendPurpose.ActivateNetwork);
        var setup = m.HandleControl(accepted).Single();
        int token = BinaryPrimitives.ReadInt32LittleEndian(setup.Payload.Span[288..]);
        Check(m.CanAdmitUser && setup.Payload.Length == 296 && token > 0);
        Sent(m, setup, ModemSendPurpose.SetupDataCall);
        Expect<InvalidDataException>(() => m.HandleControl(MakeSetup(token ^ 1)));
        Check(m.Configuration == null);
        Check(m.HandleControl(MakeSetup(token)).Count == 0 && m.Configuration?.ConfigurationCandidate == true);
        var route = m.PreparePeerRoute(Link.Source());
        Check(route.Payload.Length == 344 && BinaryPrimitives.ReadUInt16LittleEndian(route.Payload.Span[22..]) == 5502);
        string actual = Encoding.ASCII.GetString(route.Payload.Span.Slice(312, 30)).TrimEnd('\0');
        Check(actual == Link.Address.ToString() && actual != "10.99.77.55");
        var confirmation = Message(94, 3);
        confirmation[20] = 1;
        Encoding.ASCII.GetBytes(Ledger[..63]).CopyTo(confirmation, 22);
        Expect<InvalidDataException>(() => m.HandleControl(confirmation));
        Sent(m, route, ModemSendPurpose.ConfigurePeerRoute);
        confirmation[22] ^= 1;
        Expect<InvalidDataException>(() => m.HandleControl(confirmation));
        confirmation[22] ^= 1;
        Check(m.HandleControl(confirmation).Count == 0 && m.PeerRouteReply?.Accepted == true);
        Sent(m, m.PrepareCleanup()!, ModemSendPurpose.DeactivateNetwork);
        Check(!m.CanAdmitUser && m.NetworkDeactivationWritten && m.PrepareCleanup() == null);
        Console.WriteLine("PASS · capability, RIL v201, activation, data token, 5502 source, ledger ACK and deactivation");
    }
}
