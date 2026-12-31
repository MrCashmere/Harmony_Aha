using System.Buffers.Binary;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using HwCommShare.Independent;

namespace CommShare.Mac;

internal interface IInternetTransport
{
    Task<IPAddress[]> QueryAsync(string host, IPAddress resolver, IPAddress expectedSource, CancellationToken token);
    Task<IPAddress[]> LookupAsync(string host, IPAddress resolver, IPAddress expectedSource, CancellationToken token,
        LinkTrace? trace = null);
    Task<bool> HttpsAsync(string host, IPAddress remote, IPAddress expectedSource, CancellationToken token);
}
internal sealed class DirectInternet : IInternetTransport
{
    private static void CheckSource(Socket socket, IPAddress expected, RouteTarget target)
    {
        if (socket.LocalEndPoint is not IPEndPoint point || !expected.Equals(point.Address))
            throw new RouteDetails(target, RouteState.OtherSource).Failure(Fault.OtherRoute);
    }
    public async Task<IPAddress[]> QueryAsync(string host, IPAddress resolver, IPAddress source, CancellationToken token)
    {
        using var udp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        await udp.ConnectAsync(resolver, 53, token);
        CheckSource(udp, source, RouteTarget.Dns);
        ushort id = BinaryPrimitives.ReadUInt16BigEndian(RandomNumberGenerator.GetBytes(2));
        byte[] query = DnsWire.CreateDnsQuery(host, id);
        await udp.SendAsync(query, SocketFlags.None, token);
        byte[] reply = new byte[4096];
        int n = await udp.ReceiveAsync(reply, SocketFlags.None, token);
        if (n < query.Length || !query.AsSpan(12).SequenceEqual(reply.AsSpan(12, query.Length - 12)))
            throw new InvalidDataException("DNS response does not echo this question.");
        var fresh = DnsWire.ParseDns(reply.AsSpan(0, n), id).Addresses;
        if (!fresh.Any(InternetCheck.PublicDestination))
            throw new InvalidDataException("No public DNS answer.");
        return fresh.Where(InternetCheck.PublicDestination).ToArray();
    }
    public async Task<IPAddress[]> LookupAsync(string host, IPAddress resolver, IPAddress source, CancellationToken token,
        LinkTrace? trace = null)
    {
        _ = await QueryAsync(host, resolver, source, token);
        trace?.Invoke(LinkEvent.ResolverAnswered);
        // Also exercise the resolver ordinary applications will use. CDN answers
        // can differ, so each TLS connection verifies the hostname independently.
        var system = await Dns.GetHostAddressesAsync(host, AddressFamily.InterNetwork, token);
        return system.Where(InternetCheck.PublicDestination).ToArray();
    }
    internal static bool ValidStatus(string line)
    {
        var parts = line.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 2 && parts[0] is "HTTP/1.0" or "HTTP/1.1" && parts[1].Length == 3 &&
            parts[1].All(char.IsAsciiDigit) && parts[1][0] is '2' or '3';
    }
    public async Task<bool> HttpsAsync(string host, IPAddress remote, IPAddress source, CancellationToken token)
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await socket.ConnectAsync(remote, 443, token);
        CheckSource(socket, source, RouteTarget.Website);
        using var stream = new NetworkStream(socket);
        using var tls = new SslStream(stream);
        await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = host,
            ApplicationProtocols = [SslApplicationProtocol.Http11]
        }, token);
        if (!tls.IsAuthenticated || !tls.IsEncrypted)
            return false;
        await tls.WriteAsync(Encoding.ASCII.GetBytes($"HEAD / HTTP/1.1\r\nHost: {host}\r\nConnection: close\r\n\r\n"), token);
        byte[] header = new byte[2048];
        int used = 0;
        while (used < header.Length)
        {
            int n = await tls.ReadAsync(header.AsMemory(used), token);
            if (n == 0)
                break;
            used += n;
            int end = header.AsSpan(0, used).IndexOf("\r\n"u8);
            if (end >= 0)
                return ValidStatus(Encoding.ASCII.GetString(header, 0, end));
        }
        return false;
    }
}

internal sealed class InternetCheck(IInternetTransport transport)
{
    private static readonly string[] Hosts = ["www.baidu.com", "www.apple.com", "www.microsoft.com"];
    internal static bool UsableResolver(IPAddress ip)
    {
        var bytes = ip.GetAddressBytes();
        return bytes.Length == 4 && bytes[0] is not (0 or 127 or >= 224) && !(bytes[0] == 169 && bytes[1] == 254);
    }
    internal static bool PublicDestination(IPAddress ip)
    {
        if (!UsableResolver(ip))
            return false;
        var b = ip.GetAddressBytes();
        return !(b[0] == 10 || b[0] == 172 && b[1] is >= 16 and <= 31 || b[0] == 192 && b[1] == 168 ||
            b[0] == 100 && b[1] is >= 64 and <= 127 || b[0] == 198 && b[1] is 18 or 19 ||
            b[0] == 192 && b[1] == 0 && b[2] is 0 or 2 || b[0] == 198 && b[1] == 51 && b[2] == 100 ||
            b[0] == 203 && b[1] == 0 && b[2] == 113);
    }
    private static bool Retryable(Exception e, CancellationToken token) => !token.IsCancellationRequested &&
        (e is SocketException or AuthenticationException or InvalidDataException or TimeoutException or OperationCanceledException ||
         e is IOException && e is not ShareException);

    // A direct reply from a carrier resolver is only a candidate for a
    // temporary change. Require valid HTTPS via that answer on the owned
    // route. Only VerifyAsync, including the system resolver, can report Online.
    internal async Task<IPAddress?> CheckPhoneDnsAsync(StationLink link, IReadOnlyList<IPAddress> candidates,
        CancellationToken token, LinkTrace? trace = null)
    {
        IPAddress source = link.DataSource ?? throw new ShareException(Fault.AddressLost);
        foreach (var server in candidates)
        {
            if (!UsableResolver(server)) continue;
            foreach (string host in Hosts.Take(2))
            {
                try
                {
                    await link.ConfirmPathAsync(StationLink.Sentinel, token);
                    await link.ConfirmPathAsync(server, token, RouteTarget.Dns);
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                    deadline.CancelAfter(TimeSpan.FromSeconds(4));
                    var addresses = await transport.QueryAsync(host, server, source, deadline.Token);
                    trace?.Invoke(LinkEvent.PhoneResolverAnswered);
                    foreach (var address in addresses.Where(PublicDestination).Distinct().Take(2))
                    {
                        await link.ConfirmPathAsync(address, deadline.Token, RouteTarget.Website);
                        if (!await transport.HttpsAsync(host, address, source, deadline.Token)) continue;
                        await link.ConfirmPathAsync(address, token, RouteTarget.Website);
                        trace?.Invoke(LinkEvent.PhoneResolverVerified);
                        return server;
                    }
                }
                catch (Exception e) when (Retryable(e, token))
                {
                    trace?.Invoke(LinkEvent.PhoneResolverFailed);
                }
            }
        }
        token.ThrowIfCancellationRequested();
        return null;
    }
    internal async Task<Fault> VerifyAsync(StationLink link, CancellationToken token, LinkTrace? trace = null)
    {
        IPAddress source = link.DataSource ?? throw new ShareException(Fault.AddressConflict);
        var dns = (await link.DnsAsync(token)).Where(UsableResolver).Distinct().Take(2).ToArray();
        bool resolved = false;
        HashSet<IPAddress> verified = [];
        foreach (string host in Hosts)
        {
            token.ThrowIfCancellationRequested();
            IPAddress[] addresses = [];
            foreach (var server in dns)
            {
                try
                {
                    await link.ConfirmPathAsync(server, token, RouteTarget.Dns);
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                    deadline.CancelAfter(TimeSpan.FromSeconds(4));
                    addresses = await transport.LookupAsync(host, server, source, deadline.Token, trace);
                    if (addresses.Any(PublicDestination))
                    {
                        resolved = true;
                        trace?.Invoke(LinkEvent.DnsVerified);
                        break;
                    }
                }
                catch (Exception e) when (Retryable(e, token))
                {
                    trace?.Invoke(e switch
                    {
                        OperationCanceledException or TimeoutException => LinkEvent.DnsTimeout,
                        SocketException => LinkEvent.DnsSocketError,
                        _ => LinkEvent.DnsReplyInvalid
                    }, (e as SocketException)?.NativeErrorCode);
                }
            }
            foreach (var address in addresses.Where(PublicDestination).Distinct().Except(verified).Take(2))
            {
                try
                {
                    await link.ConfirmPathAsync(address, token, RouteTarget.Website);
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                    deadline.CancelAfter(TimeSpan.FromSeconds(6));
                    if (!await transport.HttpsAsync(host, address, source, deadline.Token))
                        continue;
                    await link.ConfirmPathAsync(address, token, RouteTarget.Website);
                    verified.Add(address);
                    trace?.Invoke(LinkEvent.HttpsVerified);
                    break;
                }
                catch (Exception e) when (Retryable(e, token)) { }
            }
            if (verified.Count >= 2)
            {
                await link.ConfirmPathAsync(IPAddress.Parse("1.1.1.1"), token);
                return Fault.None;
            }
        }
        token.ThrowIfCancellationRequested();
        return resolved ? Fault.Https : Fault.Dns;
    }
}
