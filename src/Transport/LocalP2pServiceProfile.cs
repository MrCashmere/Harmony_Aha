using System.Net;
using System.Net.Sockets;
namespace HwCommShare.Independent;

/// <summary>Keep support for a P2P lane separate from ownership of a live group.</summary>
public sealed class LocalP2pServiceProfile
{
    private enum LinkRole { GroupOwner=2,GroupClient=3 }
    // P2P_ROLE follows WifiDirectApiRole in the OH 7 ledger. The V1
    // negotiation fields KEY_ROLE / KEY_EXPECTED_ROLE use WifiDirectRole.
    private enum ClientLedgerRole { None=0,GroupClient=8 }
    private readonly Socket auth;private readonly TcpListener business;private readonly string mac;private readonly LinkRole role;
    private LocalP2pServiceProfile(Socket auth,TcpListener business,string mac,LinkRole role)
    {
        if(mac.Length!=17||!mac.Split(':').All(x=>x.Length==2&&x.All(char.IsAsciiHexDigit))||mac=="00:00:00:00:00:00")throw new ArgumentException("Actual local P2P MAC required.");
        this.auth=auth;this.business=business;this.mac=mac.ToLowerInvariant();this.role=role;Validate();
    }
    public static LocalP2pServiceProfile FromBoundListeners(TcpListener auth,TcpListener business,string actualGoMac)=>new(auth.Server,business,actualGoMac,LinkRole.GroupOwner);
    public static LocalP2pServiceProfile FromClientConnection(TcpClient connectedAuth,TcpListener business,string actualClientMac)=>new(connectedAuth.Client,business,actualClientMac,LinkRole.GroupClient);
    private void Validate()
    {
        if(!business.Server.IsBound||Convert.ToInt32(business.Server.GetSocketOption(SocketOptionLevel.Socket,SocketOptionName.AcceptConnection))!=1)throw new InvalidOperationException("P2P business service must actually be listening.");
        if(role==LinkRole.GroupOwner)
        {if(!auth.IsBound||Convert.ToInt32(auth.GetSocketOption(SocketOptionLevel.Socket,SocketOptionName.AcceptConnection))!=1)throw new InvalidOperationException("GO authentication service must actually be listening.");}
        else if(!auth.Connected||auth.RemoteEndPoint is not IPEndPoint remote||remote.AddressFamily!=AddressFamily.InterNetwork)throw new InvalidOperationException("GC authentication connection must actually be connected.");
        if(auth.LocalEndPoint is not IPEndPoint a||business.LocalEndpoint is not IPEndPoint b||!a.Address.Equals(b.Address)||a.Port==b.Port||a.Address.AddressFamily!=AddressFamily.InterNetwork)throw new InvalidOperationException("Expected real distinct authentication and business endpoints on one IPv4 address.");
        byte first=a.Address.GetAddressBytes()[0];if(first is 0 or 127||first>=224)throw new InvalidOperationException("A real local P2P address is required.");
    }
    private static void AddLane(Dictionary<string,object> fields)
    {
        // BIT_WIFI_P2P and STATIC_CAP_BIT_P2P are both bit 3.
        foreach (string field in new[] { "CONN_CAP", "NEW_CONN_CAP", "STATIC_NET_CAP" })
            fields[field] = (int)fields[field] | (1 << 3);
        fields["TRANSPORT_PROTOCOL"] = (int)fields["TRANSPORT_PROTOCOL"] | 4; // LNN_PROTOCOL_IP
    }
    internal static void ApplyClientSupport(Dictionary<string,object> fields, string preparedMac, LocalP2pServiceProfile? live)
    {
        // The phone selects return lanes from the original BR ledger. A later
        // AUTH_LINK_TYPE_P2P verification does not notify LNN. Advertise only
        // the prepared GC's capabilities and the same base MAC used for
        // V1 negotiation. Never advertise an unbound service.
        if (live != null)
        {
            live.Validate();
            if (live.role != LinkRole.GroupClient || !string.Equals(live.mac, preparedMac, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Live client does not match the prepared P2P interface.");
        }
        AddLane(fields);
        fields["FEATURE"] = (int)fields["FEATURE"] | (1 << 1); // BIT_WIFI_P2P_REUSE
        fields["P2P_ROLE"] = (int)(live == null ? ClientLedgerRole.None : ClientLedgerRole.GroupClient);
        fields["P2P_MAC_ADDR"] = preparedMac.ToLowerInvariant();
    }
    internal void Apply(Dictionary<string,object> fields)
    {
        Validate();
        AddLane(fields);
        fields["P2P_ROLE"] = (int)role;
        fields["P2P_MAC_ADDR"] = mac;
        // These are P2P endpoints, never ordinary STA AUTH_PORT/SESSION_PORT advertisements.
    }
    public object Metadata(){Validate();return new{p2pLaneConfigured=true,p2pRole=(int)role,authListenerBound=role==LinkRole.GroupOwner,authClientConnected=role==LinkRole.GroupClient,businessListenerBound=true,unsupportedStaOrHmlAdvertised=false};}
}
