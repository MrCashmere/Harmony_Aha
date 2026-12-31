using System.Buffers.Binary;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using static GroupTests;

internal static class IsolatedInternet
{
    internal static void RequireLocalOnly()
    {
        var networks = NetworkInterface.GetAllNetworkInterfaces();
        That(networks.Length == 1 && networks[0].NetworkInterfaceType == NetworkInterfaceType.Loopback);
        var addresses = networks[0].GetIPProperties().UnicastAddresses.Select(x => x.Address).ToArray();
        That(addresses.Contains(Sample.ClientIp) && addresses.Contains(Sample.OwnerIp));
    }

    internal static async Task Dns()
    {
        RequireLocalOnly();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var token = timeout.Token;
        using var server = new UdpClient(new IPEndPoint(Sample.OwnerIp, 53));
        foreach (var mode in new[] { "valid", "transaction", "question", "private", "source" })
        {
            var source = mode == "source" ? Sample.OwnerIp : Sample.ClientIp;
            var client = new DirectInternet().LookupAsync("localhost", Sample.OwnerIp, source, token);
            if (mode == "source")
            {
                That((await RejectAsync<ShareException>(() => client)).Fault == Fault.OtherRoute);
                continue;
            }
            var received = await server.ReceiveAsync(token);
            That(received.RemoteEndPoint.Address.Equals(Sample.ClientIp));
            var req = received.Buffer;
            That(req.SequenceEqual(DnsWire.CreateDnsQuery("localhost", BinaryPrimitives.ReadUInt16BigEndian(req))));
            byte[] reply = [.. req, 0xc0, 12, 0, 1, 0, 1, 0, 0, 0, 60, 0, 4, 8, 8, 8, 8];
            reply[2] = 0x81;
            reply[3] = 0x80;
            reply[7] = 1;
            if (mode == "transaction")
                reply[0] ^= 1;
            if (mode == "question")
                reply[13] = (byte)'x';
            if (mode == "private")
                reply[^4] = 10;
            await server.SendAsync(reply, received.RemoteEndPoint, token);
            if (mode == "valid")
            {
                // The OS must resolve localhost locally. Its private/system
                // answer cannot be replaced by the raw probe's public answer.
                That((await client).Length == 0);
            }
            else
                await RejectAsync<InvalidDataException>(() => client);
        }
    }

    internal static async Task Https()
    {
        RequireLocalOnly();
        // This process is in a separate network namespace. Use an ephemeral
        // localhost-only certificate, with no change to any system trust store.
        using var signingKey = ECDsa.Create();
        var issuer = new CertificateRequest("CN=CommShare local test CA", signingKey, HashAlgorithmName.SHA256);
        issuer.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        issuer.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
        var now = DateTimeOffset.UtcNow;
        using var root = issuer.CreateSelfSigned(now.AddMinutes(-5), now.AddHours(1));
        using var serverKey = ECDsa.Create();
        var request = new CertificateRequest("CN=localhost", serverKey, HashAlgorithmName.SHA256);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("localhost");
        request.CertificateExtensions.Add(san.Build());
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.1") }, true));
        using var publicOnly = request.Create(root, now.AddMinutes(-1), now.AddMinutes(15), RandomNumberGenerator.GetBytes(16));
        using var certificate = publicOnly.CopyWithPrivateKey(serverKey);
        string trust = Environment.GetEnvironmentVariable("SSL_CERT_FILE") ?? throw new Exception("Use Build/test-isolated.sh");
        That(Path.GetFileName(trust) == "public-ca.crt");
        using (var target = new FileStream(trust, FileMode.CreateNew, FileAccess.Write))
            target.Write(Encoding.ASCII.GetBytes(root.ExportCertificatePem()));
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var token = timeout.Token;
            using var server = new TcpListener(Sample.OwnerIp, 443);
            server.Start(1);
            foreach (var mode in new[] { "valid", "bad-status", "wrong-name" })
            {
                var host = mode == "wrong-name" ? "unrelated.invalid" : "localhost";
                var probe = new DirectInternet().HttpsAsync(host, Sample.OwnerIp, Sample.ClientIp, token);
                using var socket = await server.AcceptTcpClientAsync(token);
                That(((IPEndPoint)socket.Client.RemoteEndPoint!).Address.Equals(Sample.ClientIp));
                using var tls = new SslStream(socket.GetStream());
                await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = certificate,
                    ApplicationProtocols = [SslApplicationProtocol.Http11]
                }, token);
                if (mode == "wrong-name")
                {
                    await RejectAsync<AuthenticationException>(() => probe);
                    continue;
                }
                using var input = new StreamReader(tls, Encoding.ASCII, leaveOpen: true);
                try
                {
                    That(await input.ReadLineAsync(token) == "HEAD / HTTP/1.1");
                    That(await input.ReadLineAsync(token) == "Host: localhost");
                    That(await input.ReadLineAsync(token) == "Connection: close");
                    That(await input.ReadLineAsync(token) == "");
                }
                catch (IOException) { await probe; throw; }
                await tls.WriteAsync("HTTP/1.1 "u8.ToArray(), token);
                var response = mode == "valid" ? "204 No Content" : "503 Service Unavailable";
                await tls.WriteAsync(Encoding.ASCII.GetBytes(response + "\r\nContent-Length: 0\r\n\r\n"), token);
                That(await probe == (mode == "valid"));
            }
        }
        finally
        {
            File.Delete(trust);
        }
    }
}
