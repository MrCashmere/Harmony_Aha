// SPDX-License-Identifier: LicenseRef-MITNC-1.1
// Rights-Reserved: TDM reserved under EU 2019/790 Art. 4(3), subject to LICENSE
using System.Collections.Concurrent;
using System.Net.Sockets;
using HwCommShare.Independent.Protocol;

internal static class ObservationTests
{
    internal static void Add()
    {
        Test("Trace / a post-ACK reset describes only the initial channel, including conflicting codes", () =>
        {
            static void Verify(object value, LinkEvent kind, int? expected = null)
            {
                var seen = new List<(LinkEvent, int?)>();
                BrProxyApplicationService.ObserveInitialReset(JsonSerializer.SerializeToElement(value), (k, e) => seen.Add((k, e)));
                That(seen.Single() == (kind, expected));
            }
            Verify(new { }, LinkEvent.InitialReset);
            Verify(new { ERR_CODE = 0 }, LinkEvent.InitialResetWithCode, 0);
            Verify(new { ERROR_CODE = -82 }, LinkEvent.InitialResetWithCode, -82);
            Verify(new { ERR_CODE = 5, ERROR_CODE = 5 }, LinkEvent.InitialResetWithCode, 5);
            Verify(new { ERR_CODE = 4, ERROR_CODE = 5 }, LinkEvent.InitialResetInvalidCode);
            Verify(new { ERR_CODE = "untrusted" }, LinkEvent.InitialResetInvalidCode);
            Verify(new { ERROR_CODE = 999999999999L }, LinkEvent.InitialResetInvalidCode);
        });
        Case("Trace / a matching reset with a code does not block late authenticated signal", LateSignal);
        Case("Trace / an incorrect reset identity cannot produce a peer reset observation", () => InitialReset(true));
        Case("Trace / a denied TCP open never produces a handshake reply", () => Direct(false));
        Case("Trace / successful TCP parsing and admission have distinct observations", () => Direct(true));
        Test("Trace / exact source validation is unchanged", () =>
        {
            TcpDirectBusinessService.ValidatePeer(GroupTests.Client, GroupTests.Client);
            Reject<InvalidDataException>(() => TcpDirectBusinessService.ValidatePeer(IPAddress.Loopback, GroupTests.Client));
        });
    }

    private static Task LateSignal() => InitialReset(false);
    private static async Task InitialReset(bool mismatch)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        var token = timeout.Token;
        using var radio = new TestRadio();
        using var inbox = new BrSessionInbox(radio);
        var own = Fixture.Identity();
        var peer = Fixture.Identity();
        byte[] key = RandomNumberGenerator.GetBytes(32);
        var observations = new ConcurrentQueue<(LinkEvent, int?)>();
        var incoming = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int opens = 0;
        void Post(byte[] body) => inbox.Post(new(13, 1, 3, body));
        radio.Sent = frame =>
        {
            var request = DeviceManagerProtocol.Parse(frame.Payload);
            if (request.Type != 1) return;
            opens++;
            using var json = AuthenticatedProxyProtocol.DecryptControl(request, key, 12);
            var open = AuthenticatedProxyProtocol.ParseIncomingHandshake(request, json.RootElement,
                own.SoftBusUuid, SessionProbe.AutoSession);
            Post(AuthenticatedProxyProtocol.CreateHandshakeAck(24, open, peer.SoftBusUuid, "fixture", 1, key, 12, 1));
            var reset = AuthenticatedProxyProtocol.CreateControl(3, 24, open.PeerChannelId, open.Identity, key, 12);
            var fields = new { IDENTITY = mismatch ? Guid.NewGuid().ToString("N") : open.Identity, ERR_CODE = -42 };
            Post([.. reset[..8], .. SoftBusSessionCipher.Encrypt(key, 12, [.. JsonSerializer.SerializeToUtf8Bytes(fields), 0])]);
            CryptographicOperations.ZeroMemory(open.SessionKey32);
        };
        await using var modem = new SharedModemRuntime(own.DeviceId, peer.DeviceId, true, (_, _, _) => Task.CompletedTask);
        await using var proxy = new BrProxyApplicationService(inbox, key, 12, own.SoftBusUuid, peer.SoftBusUuid,
            17, 19, modem.CanAdmit, (session, _) =>
            {
                That(session.SessionName == SessionProbe.SignalSession && modem.Handshake.AdmitSignal());
                incoming.TrySetResult();
                return Task.CompletedTask;
            }, token, progress: change => { if (change == SharingEvent.InitialClosed) closed.TrySetResult(); },
            initialModem: modem, trace: (k, e) => observations.Enqueue((k, e)));
        await proxy.InitialOpen.WaitAsync(token);
        if (mismatch)
        {
            await RejectAsync<InvalidDataException>(() => proxy.Completion.WaitAsync(token));
            That(!closed.Task.IsCompleted && !observations.Any(x => x.Item1 == LinkEvent.InitialResetWithCode));
            return;
        }
        await closed.Task.WaitAsync(token);
        That(observations.Contains((LinkEvent.InitialResetWithCode, -42)));
        That(modem.Handshake.Pending && modem.Handshake.Result == null);
        var waiting = modem.Handshake.WaitAsync(token);
        // Invalid unrelated and off-profile requests must not consume a valid admission.
        Post([0]);
        byte[] Open(string target, byte[] auth) => AuthenticatedProxyProtocol.CreateHandshake(29,
            Guid.NewGuid().ToString("N"), peer.SoftBusUuid, "fixture", target, target,
            RandomNumberGenerator.GetBytes(32), auth, 12, 1, 1, AuthenticatedProxyProtocol.ByteBusinessType);
        Post(Open(SessionProbe.SignalSession, RandomNumberGenerator.GetBytes(32)));
        Post(Open("unrelated.fixture", key));
        Post(Open(SessionProbe.UserSession, key));
        Post(Open(SessionProbe.SignalSession, key));
        await incoming.Task.WaitAsync(token);
        That(await waiting == null && opens == 1 && !modem.IsControlInitialized);
        That(observations.Any(x => x.Item1 == LinkEvent.ProxyMalformed));
        That(observations.Any(x => x.Item1 == LinkEvent.ProxyAuthenticationFailed));
        That(observations.Any(x => x.Item1 == LinkEvent.ProxyOtherSession));
        That(observations.Any(x => x.Item1 == LinkEvent.ProxyAdmissionDenied));
        That(observations.Count(x => x.Item1 == LinkEvent.ProxyReplySent) == 1);
    }

    private static async Task Direct(bool allow)
    {
        byte[] key = RandomNumberGenerator.GetBytes(32);
        string peer = Fixture.Identity().SoftBusUuid;
        var request = TcpDirectProtocol.CreateOpenRequest(peer, SessionProbe.SignalSession, SessionProbe.SignalSession,
            RandomNumberGenerator.GetBytes(32), 10, 10);
        var frame = TcpDirectProtocol.CreateOpenFrame(key, 12, P2pAuthRole.Server, 3, request);
        using var stream = new MemoryStream();
        await stream.WriteAsync(SoftBusFrames.Encode(frame));
        long original = stream.Length;
        stream.Position = 0;
        List<LinkEvent> events = [];
        bool handled = false;
        var task = TcpDirectBusinessService.RunAcceptedStreamAsync(stream, key, 12, P2pAuthRole.Client,
            Fixture.Identity().SoftBusUuid, peer, 21, 22, _ => allow,
            (_, _) => { handled = true; return Task.CompletedTask; }, default, trace: (k, _) => events.Add(k));
        if (allow) await task;
        else await RejectAsync<InvalidOperationException>(() => task);
        That(handled == allow && (stream.Length > original) == allow);
        That(events.SequenceEqual(new[] { LinkEvent.TcpHeader, LinkEvent.TcpSignalDecoded,
            allow ? LinkEvent.TcpReplySent : LinkEvent.TcpAdmissionDenied }));
    }
}
