using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Reflection;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using AdamSalisbury.Meshworx.Transport;
using AdamSalisbury.Meshworx.Transport.WebSocket;
using AdamSalisbury.Meshworx.UnitTests.Transport.Tcp;

namespace AdamSalisbury.Meshworx.UnitTests.Transport.WebSocket;

public sealed class WebSocketTransportLoopbackTests
{
    /// <summary>
    /// When a client connects to a listener over ws:// and sends a message, the accepted transport
    /// receives the same payload, and vice versa — confirming bidirectional communication over the
    /// real WebSocket handshake and framing.
    /// </summary>
    [Fact(Timeout = 10000)]
    public async Task ConnectAndAccept_SendBothWays_PayloadsRoundTrip()
    {
        var listener = new WebSocketTransportListener(new IPEndPoint(IPAddress.Loopback, 0));
        await listener.StartAsync(TestContext.Current.CancellationToken).ConfigureAwait(false);
        int port = ((IPEndPoint)listener.LocalEndPoint!).Port;

        try
        {
            var connectTask = WebSocketTransport.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/"), cancellationToken: TestContext.Current.CancellationToken);
            var acceptTask = listener.AcceptAsync(TestContext.Current.CancellationToken);

            await using WebSocketTransport clientTransport = await connectTask.ConfigureAwait(false);
            await using var serverTransport = await acceptTask.ConfigureAwait(false);

            Assert.False(clientTransport.IsEncrypted);

            var fromClient = new byte[] { 10, 20, 30 };
            await clientTransport.SendAsync(fromClient, TestContext.Current.CancellationToken).ConfigureAwait(false);
            Assert.Equal(fromClient, await serverTransport.ReceiveAsync(TestContext.Current.CancellationToken).ConfigureAwait(false));

            var fromServer = new byte[] { 40, 50, 60 };
            await serverTransport.SendAsync(fromServer, TestContext.Current.CancellationToken).ConfigureAwait(false);
            Assert.Equal(fromServer, await clientTransport.ReceiveAsync(TestContext.Current.CancellationToken).ConfigureAwait(false));
        }
        finally
        {
            await listener.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// StartAsync must not strand the negotiation pump's first continuation on whatever
    /// <see cref="SynchronizationContext"/> happens to be installed on the calling thread (issue #118) —
    /// a WPF or WinForms host calling <c>hub.StartAsync()</c> on its UI thread is not forbidden, and a UI
    /// thread's message pump is not guaranteed to be running at that exact instant. Pinned with a
    /// <see cref="SynchronizationContext"/> that captures every posted callback and never invokes it,
    /// simulating exactly that: if the pump were still relying on yielding back through this context, the
    /// connect-and-accept below would never complete.
    /// </summary>
    [Fact(Timeout = 10000)]
    public async Task StartAsync_CalledUnderANeverPumpingSynchronizationContext_StillAcceptsConnections()
    {
        var listener = new WebSocketTransportListener(new IPEndPoint(IPAddress.Loopback, 0));

        SynchronizationContext? previous = SynchronizationContext.Current;
        try
        {
            SynchronizationContext.SetSynchronizationContext(new NeverPumpingSynchronizationContext());
            await listener.StartAsync(TestContext.Current.CancellationToken).ConfigureAwait(false);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }

        int port = ((IPEndPoint)listener.LocalEndPoint!).Port;

        try
        {
            var connectTask = WebSocketTransport.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/"), cancellationToken: TestContext.Current.CancellationToken);
            var acceptTask = listener.AcceptAsync(TestContext.Current.CancellationToken);

            await using WebSocketTransport clientTransport = await connectTask.ConfigureAwait(false);
            await using var serverTransport = await acceptTask.ConfigureAwait(false);

            var payload = new byte[] { 1, 2, 3 };
            await clientTransport.SendAsync(payload, TestContext.Current.CancellationToken).ConfigureAwait(false);
            Assert.Equal(payload, await serverTransport.ReceiveAsync(TestContext.Current.CancellationToken).ConfigureAwait(false));
        }
        finally
        {
            await listener.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Captures every posted callback without ever invoking it, standing in for a UI thread whose message
    /// loop is not currently pumping — exactly the condition under which a <c>Task.Yield()</c>-based
    /// continuation would never run.
    /// </summary>
    private sealed class NeverPumpingSynchronizationContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state)
        {
            // Deliberately does nothing with the callback.
        }
    }

    /// <summary>
    /// A client is not required by RFC 6455 to wait for the <c>101 Switching Protocols</c> response
    /// before sending its first WebSocket frame. When the buffered header reader's single read happens
    /// to capture the start of that frame along with the terminating blank line, those bytes must reach
    /// the accepted transport rather than being silently dropped.
    /// </summary>
    [Fact(Timeout = 10000)]
    public async Task ConnectAndAccept_ClientPipelinesFirstFrameAheadOfUpgradeResponse_LeftoverBytesAreNotLost()
    {
        var listener = new WebSocketTransportListener(new IPEndPoint(IPAddress.Loopback, 0));
        await listener.StartAsync(TestContext.Current.CancellationToken).ConfigureAwait(false);
        int port = ((IPEndPoint)listener.LocalEndPoint!).Port;

        try
        {
            using var rawClient = new TcpClient();
            await rawClient.ConnectAsync(IPAddress.Loopback, port, TestContext.Current.CancellationToken).ConfigureAwait(false);
            NetworkStream rawStream = rawClient.GetStream();

            var payload = new byte[] { 1, 2, 3, 4, 5 };

            // Write the upgrade request and a masked WebSocket binary frame (RFC 6455 requires every
            // client-to-server frame to be masked) back to back in a single write, so both are available
            // to the listener's buffered header read in one go — exactly the pipelined case the
            // LeftoverPrefixedStream wrapper exists to handle.
            byte[] request = Encoding.ASCII.GetBytes(
                "GET / HTTP/1.1\r\n"
                    + "Host: localhost\r\n"
                    + "Upgrade: websocket\r\n"
                    + "Connection: Upgrade\r\n"
                    + "Sec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\n"
                    + "Sec-WebSocket-Version: 13\r\n"
                    + "\r\n");
            byte[] frame = BuildMaskedBinaryFrame(payload);

            var pipelined = new byte[request.Length + frame.Length];
            request.CopyTo(pipelined, 0);
            frame.CopyTo(pipelined, request.Length);

            await rawStream.WriteAsync(pipelined, TestContext.Current.CancellationToken).ConfigureAwait(false);
            await rawStream.FlushAsync(TestContext.Current.CancellationToken).ConfigureAwait(false);

            await using var serverTransport = await listener.AcceptAsync(TestContext.Current.CancellationToken).ConfigureAwait(false);

            byte[]? received = await serverTransport.ReceiveAsync(TestContext.Current.CancellationToken).ConfigureAwait(false);
            Assert.Equal(payload, received);
        }
        finally
        {
            await listener.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Builds a single-frame, masked WebSocket binary frame carrying the given payload, as a
    /// conforming client is required to send.
    /// </summary>
    private static byte[] BuildMaskedBinaryFrame(byte[] payload)
    {
        if (payload.Length > 125)
        {
            throw new ArgumentException("This helper only supports the short-length frame encoding.", nameof(payload));
        }

        byte[] mask = [0x12, 0x34, 0x56, 0x78];
        var frame = new byte[2 + mask.Length + payload.Length];

        frame[0] = 0x82; // FIN + opcode 0x2 (binary).
        frame[1] = (byte)(0x80 | payload.Length); // MASK bit set + payload length.
        mask.CopyTo(frame, 2);

        for (int i = 0; i < payload.Length; i++)
        {
            frame[2 + mask.Length + i] = (byte)(payload[i] ^ mask[i % mask.Length]);
        }

        return frame;
    }

    /// <summary>
    /// A message spanning several WebSocket frames (larger than the internal receive chunk size) is
    /// reassembled into a single payload.
    /// </summary>
    [Fact(Timeout = 10000)]
    public async Task ConnectAndAccept_MultiFrameMessage_ReassemblesWholePayload()
    {
        var listener = new WebSocketTransportListener(new IPEndPoint(IPAddress.Loopback, 0));
        await listener.StartAsync(TestContext.Current.CancellationToken).ConfigureAwait(false);
        int port = ((IPEndPoint)listener.LocalEndPoint!).Port;

        try
        {
            var connectTask = WebSocketTransport.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/"), cancellationToken: TestContext.Current.CancellationToken);
            var acceptTask = listener.AcceptAsync(TestContext.Current.CancellationToken);

            await using WebSocketTransport clientTransport = await connectTask.ConfigureAwait(false);
            await using var serverTransport = await acceptTask.ConfigureAwait(false);

            var payload = new byte[200_000];
            Random.Shared.NextBytes(payload);

            await clientTransport.SendAsync(payload, TestContext.Current.CancellationToken).ConfigureAwait(false);
            byte[]? received = await serverTransport.ReceiveAsync(TestContext.Current.CancellationToken).ConfigureAwait(false);

            Assert.Equal(payload, received);
        }
        finally
        {
            await listener.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The batched SendAsync (IBatchSendTransport) delivers each payload as its own message, in order,
    /// exactly as a sequence of individual SendAsync calls would.
    /// </summary>
    [Fact(Timeout = 10000)]
    public async Task SendAsync_Batch_DeliversEachPayloadAsIndividualMessageInOrder()
    {
        var listener = new WebSocketTransportListener(new IPEndPoint(IPAddress.Loopback, 0));
        await listener.StartAsync(TestContext.Current.CancellationToken).ConfigureAwait(false);
        int port = ((IPEndPoint)listener.LocalEndPoint!).Port;

        try
        {
            var connectTask = WebSocketTransport.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/"), cancellationToken: TestContext.Current.CancellationToken);
            var acceptTask = listener.AcceptAsync(TestContext.Current.CancellationToken);

            await using WebSocketTransport clientTransport = await connectTask.ConfigureAwait(false);
            await using var serverTransport = await acceptTask.ConfigureAwait(false);

            var batchTransport = Assert.IsAssignableFrom<IBatchSendTransport>(clientTransport);

            byte[][] payloads = [[1, 2], [3], [4, 5, 6]];
            ReadOnlyMemory<byte>[] batch = [payloads[0], payloads[1], payloads[2]];
            await batchTransport.SendAsync(batch, TestContext.Current.CancellationToken);

            foreach (byte[] expected in payloads)
            {
                Assert.Equal(expected, await serverTransport.ReceiveAsync(TestContext.Current.CancellationToken).ConfigureAwait(false));
            }
        }
        finally
        {
            await listener.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// When a batch contains a valid payload ahead of an oversize one, the valid payload is still
    /// delivered before the batched send throws — matching the single-send path's deliver-then-fault
    /// behaviour rather than discarding the whole batch.
    /// </summary>
    [Fact(Timeout = 10000)]
    public async Task SendAsync_Batch_OversizePayloadAfterValid_SendsValidPrefixThenThrows()
    {
        var listener = new WebSocketTransportListener(new IPEndPoint(IPAddress.Loopback, 0));
        await listener.StartAsync(TestContext.Current.CancellationToken).ConfigureAwait(false);
        int port = ((IPEndPoint)listener.LocalEndPoint!).Port;

        try
        {
            var connectTask = WebSocketTransport.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/"), cancellationToken: TestContext.Current.CancellationToken);
            var acceptTask = listener.AcceptAsync(TestContext.Current.CancellationToken);

            await using WebSocketTransport clientTransport = await connectTask.ConfigureAwait(false);
            await using var serverTransport = await acceptTask.ConfigureAwait(false);

            var batchTransport = Assert.IsAssignableFrom<IBatchSendTransport>(clientTransport);

            var valid = new byte[] { 1, 2, 3 };
            var oversize = new byte[(1024 * 1024) + 1];
            ReadOnlyMemory<byte>[] batch = [valid, oversize];

            await Assert.ThrowsAsync<ArgumentException>(async () => await batchTransport.SendAsync(batch, TestContext.Current.CancellationToken));

            Assert.Equal(valid, await serverTransport.ReceiveAsync(TestContext.Current.CancellationToken).ConfigureAwait(false));
        }
        finally
        {
            await listener.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// When SendAsync is called with a payload larger than the maximum frame size, an ArgumentException
    /// is thrown up front rather than emitting a message the peer would reject.
    /// </summary>
    [Fact(Timeout = 10000)]
    public async Task SendAsync_PayloadExceedsMaxSize_ThrowsArgumentException()
    {
        var listener = new WebSocketTransportListener(new IPEndPoint(IPAddress.Loopback, 0));
        await listener.StartAsync(TestContext.Current.CancellationToken).ConfigureAwait(false);
        int port = ((IPEndPoint)listener.LocalEndPoint!).Port;

        try
        {
            var connectTask = WebSocketTransport.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/"), cancellationToken: TestContext.Current.CancellationToken);
            var acceptTask = listener.AcceptAsync(TestContext.Current.CancellationToken);

            await using WebSocketTransport clientTransport = await connectTask.ConfigureAwait(false);
            await using var serverTransport = await acceptTask.ConfigureAwait(false);

            var oversized = new byte[(1024 * 1024) + 1];
            await Assert.ThrowsAsync<ArgumentException>(() => clientTransport.SendAsync(oversized, TestContext.Current.CancellationToken));
        }
        finally
        {
            await listener.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// When the remote peer closes the WebSocket gracefully, ReceiveAsync returns null to signal
    /// disconnection, matching the TCP transport's contract for a cleanly closed connection.
    /// </summary>
    [Fact(Timeout = 10000)]
    public async Task ReceiveAsync_RemoteClosesGracefully_ReturnsNull()
    {
        var listener = new WebSocketTransportListener(new IPEndPoint(IPAddress.Loopback, 0));
        await listener.StartAsync(TestContext.Current.CancellationToken).ConfigureAwait(false);
        int port = ((IPEndPoint)listener.LocalEndPoint!).Port;

        try
        {
            var connectTask = WebSocketTransport.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/"), cancellationToken: TestContext.Current.CancellationToken);
            var acceptTask = listener.AcceptAsync(TestContext.Current.CancellationToken);

            WebSocketTransport clientTransport = await connectTask.ConfigureAwait(false);
            await using var serverTransport = await acceptTask.ConfigureAwait(false);

            await clientTransport.DisposeAsync().ConfigureAwait(false);

            byte[]? received = await serverTransport.ReceiveAsync(TestContext.Current.CancellationToken).ConfigureAwait(false);
            Assert.Null(received);
        }
        finally
        {
            await listener.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Acknowledging a peer's close frame is a write, exactly like SendAsync, so it must serialise
    /// against a concurrent SendAsync on the same write lock (issue #116) rather than transmitting an
    /// overlapping close frame while another send is still in flight. Pinned by holding the write lock
    /// to simulate a send in progress, triggering a peer close, and requiring ReceiveAsync to stay
    /// pending until the lock is released rather than acknowledging immediately regardless of it.
    /// </summary>
    [Fact(Timeout = 10000)]
    public async Task ReceiveAsync_PeerClosesWhileWriteLockHeld_WaitsForTheLockBeforeAcknowledging()
    {
        var listener = new WebSocketTransportListener(new IPEndPoint(IPAddress.Loopback, 0));
        await listener.StartAsync(TestContext.Current.CancellationToken).ConfigureAwait(false);
        int port = ((IPEndPoint)listener.LocalEndPoint!).Port;

        try
        {
            var connectTask = WebSocketTransport.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/"), cancellationToken: TestContext.Current.CancellationToken);
            var acceptTask = listener.AcceptAsync(TestContext.Current.CancellationToken);

            WebSocketTransport clientTransport = await connectTask.ConfigureAwait(false);
            await using var serverTransport = await acceptTask.ConfigureAwait(false);

            FieldInfo writeLockField = typeof(WebSocketTransport).GetField(
                "_writeLock", BindingFlags.NonPublic | BindingFlags.Instance)!;
            var serverWriteLock = (SemaphoreSlim)writeLockField.GetValue(serverTransport)!;

            // Simulates SendLoopAsync mid-send on the server's transport.
            await serverWriteLock.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(false);

            Task<byte[]?> receiveTask = serverTransport.ReceiveAsync(TestContext.Current.CancellationToken);

            // The client closes gracefully; the server's ReceiveAsync observes the close frame and must
            // try to acknowledge it with a close-output write of its own.
            await clientTransport.DisposeAsync().ConfigureAwait(false);

            Task settled = await Task.WhenAny(receiveTask, Task.Delay(TimeSpan.FromMilliseconds(300), TestContext.Current.CancellationToken))
                .ConfigureAwait(false);
            Assert.NotSame(receiveTask, settled);

            serverWriteLock.Release();

            byte[]? result = await receiveTask.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken).ConfigureAwait(false);
            Assert.Null(result);
        }
        finally
        {
            await listener.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// A connection attempt for a path the listener is not configured to upgrade on is refused rather
    /// than accepted.
    /// </summary>
    [Fact(Timeout = 10000)]
    public async Task ConnectAsync_WrongPath_ThrowsWebSocketException()
    {
        var listener = new WebSocketTransportListener(new IPEndPoint(IPAddress.Loopback, 0), path: "/mesh");
        await listener.StartAsync(TestContext.Current.CancellationToken).ConfigureAwait(false);
        int port = ((IPEndPoint)listener.LocalEndPoint!).Port;

        try
        {
            await Assert.ThrowsAsync<WebSocketException>(
                () => WebSocketTransport.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/wrong-path"), cancellationToken: TestContext.Current.CancellationToken));
        }
        finally
        {
            await listener.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// When a listener is configured with TLS options, a client that trusts the certificate connects
    /// over wss:// and exchanges payloads normally in both directions, and both ends report the
    /// connection as encrypted.
    /// </summary>
    [Fact(Timeout = 10000)]
    public async Task ServerTls_ClientTrustsCertificate_ExchangesPayloadsOverWss()
    {
        using X509Certificate2 serverCertificate = TestCertificates.CreateSelfSigned();

        var listener = new WebSocketTransportListener(
            new IPEndPoint(IPAddress.Loopback, 0),
            tlsOptions: new SslServerAuthenticationOptions { ServerCertificate = serverCertificate });

        await listener.StartAsync(TestContext.Current.CancellationToken).ConfigureAwait(false);
        int port = ((IPEndPoint)listener.LocalEndPoint!).Port;

        try
        {
            var connectTask = WebSocketTransport.ConnectAsync(new Uri($"wss://localhost:{port}/"), options => options.RemoteCertificateValidationCallback = TestCertificates.PinnedTo(serverCertificate), TestContext.Current.CancellationToken);
            var acceptTask = listener.AcceptAsync(TestContext.Current.CancellationToken);

            await using WebSocketTransport clientTransport = await connectTask.ConfigureAwait(false);
            await using var serverTransport = await acceptTask.ConfigureAwait(false);

            Assert.True(clientTransport.IsEncrypted);
            Assert.True(Assert.IsType<WebSocketTransport>(serverTransport).IsEncrypted);

            var payload = new byte[] { 1, 2, 3 };
            await clientTransport.SendAsync(payload, TestContext.Current.CancellationToken).ConfigureAwait(false);
            Assert.Equal(payload, await serverTransport.ReceiveAsync(TestContext.Current.CancellationToken).ConfigureAwait(false));
        }
        finally
        {
            await listener.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// When far more peers connect and stay silent than there are negotiation slots, a genuine client
    /// still connects promptly. Silent peers must not be able to hold the negotiation budget, or a
    /// trivial flood would stop the listener admitting anyone — mirroring
    /// TcpTransportListener's equivalent guarantee for its TLS handshake pump.
    /// </summary>
    [Fact(Timeout = 30000)]
    public async Task ServerTls_SilentPeersOutnumberNegotiationSlots_GenuineClientStillConnects()
    {
        using X509Certificate2 serverCertificate = TestCertificates.CreateSelfSigned();

        const int negotiationSlots = 2;
        const int silentPeerCount = 12;

        var listener = new WebSocketTransportListener(
            new IPEndPoint(IPAddress.Loopback, 0),
            tlsOptions: new SslServerAuthenticationOptions { ServerCertificate = serverCertificate },
            // Generous relative to the test's own deadline: if a silent peer could hold a negotiation
            // slot, the genuine client below would not get one before the assertion times out.
            handshakeTimeout: TimeSpan.FromSeconds(20),
            maxConcurrentHandshakes: negotiationSlots);

        await listener.StartAsync(TestContext.Current.CancellationToken).ConfigureAwait(false);
        int port = ((IPEndPoint)listener.LocalEndPoint!).Port;

        var silentPeers = new List<System.Net.Sockets.TcpClient>();
        try
        {
            for (int i = 0; i < silentPeerCount; i++)
            {
                var silent = new System.Net.Sockets.TcpClient();
                silentPeers.Add(silent);
                await silent.ConnectAsync(IPAddress.Loopback, port, TestContext.Current.CancellationToken).ConfigureAwait(false);
            }

            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));

            await using WebSocketTransport clientTransport = await WebSocketTransport.ConnectAsync(
                new Uri($"wss://localhost:{port}/"),
                options => options.RemoteCertificateValidationCallback = TestCertificates.PinnedTo(serverCertificate),
                deadline.Token).ConfigureAwait(false);

            await using var serverTransport = await listener.AcceptAsync(deadline.Token).ConfigureAwait(false);

            var payload = new byte[] { 9, 9, 9 };
            await clientTransport.SendAsync(payload, deadline.Token).ConfigureAwait(false);
            Assert.Equal(payload, await serverTransport.ReceiveAsync(deadline.Token).ConfigureAwait(false));
        }
        finally
        {
            foreach (System.Net.Sockets.TcpClient silent in silentPeers)
            {
                silent.Dispose();
            }

            await listener.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// When the client rejects the server's certificate, the TLS handshake fails — surfaced by
    /// <see cref="ClientWebSocket"/> as a WebSocketException wrapping the underlying
    /// AuthenticationException — and the connection never reaches the hub.
    /// </summary>
    [Fact(Timeout = 10000)]
    public async Task ServerTls_ClientRejectsCertificate_ConnectThrowsWebSocketException()
    {
        using X509Certificate2 serverCertificate = TestCertificates.CreateSelfSigned();

        var listener = new WebSocketTransportListener(
            new IPEndPoint(IPAddress.Loopback, 0),
            tlsOptions: new SslServerAuthenticationOptions { ServerCertificate = serverCertificate });

        await listener.StartAsync(TestContext.Current.CancellationToken).ConfigureAwait(false);
        int port = ((IPEndPoint)listener.LocalEndPoint!).Port;

        try
        {
            await AssertCertificateRejectedAsync(port);
        }
        finally
        {
            await listener.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// A failed TLS handshake against one peer does not stop the listener negotiating a subsequent
    /// genuine connection — the failed negotiation's slot and stream are released rather than stuck or
    /// leaked.
    /// </summary>
    [Fact(Timeout = 10000)]
    public async Task ServerTls_HandshakeFailure_ListenerRemainsUsableForNextClient()
    {
        using X509Certificate2 serverCertificate = TestCertificates.CreateSelfSigned();

        var listener = new WebSocketTransportListener(
            new IPEndPoint(IPAddress.Loopback, 0),
            tlsOptions: new SslServerAuthenticationOptions { ServerCertificate = serverCertificate });

        await listener.StartAsync(TestContext.Current.CancellationToken).ConfigureAwait(false);
        int port = ((IPEndPoint)listener.LocalEndPoint!).Port;

        try
        {
            await AssertCertificateRejectedAsync(port);

            await using WebSocketTransport clientTransport = await WebSocketTransport.ConnectAsync(new Uri($"wss://localhost:{port}/"), options => options.RemoteCertificateValidationCallback = TestCertificates.PinnedTo(serverCertificate), TestContext.Current.CancellationToken);
            await using var serverTransport = await listener.AcceptAsync(TestContext.Current.CancellationToken).ConfigureAwait(false);

            var payload = new byte[] { 5, 5, 5 };
            await clientTransport.SendAsync(payload, TestContext.Current.CancellationToken).ConfigureAwait(false);
            Assert.Equal(payload, await serverTransport.ReceiveAsync(TestContext.Current.CancellationToken).ConfigureAwait(false));
        }
        finally
        {
            await listener.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// When ReceiveAsync would need to buffer a message larger than the maximum frame payload, an
    /// IOException is thrown so receive loops treat it as a transport failure, matching the send-side
    /// cap enforced by SendAsync.
    /// </summary>
    [Fact(Timeout = 10000)]
    public async Task ReceiveAsync_PayloadExceedsMaxSize_ThrowsIOException()
    {
        var listener = new WebSocketTransportListener(new IPEndPoint(IPAddress.Loopback, 0));
        await listener.StartAsync(TestContext.Current.CancellationToken).ConfigureAwait(false);
        int port = ((IPEndPoint)listener.LocalEndPoint!).Port;

        try
        {
            var connectTask = WebSocketTransport.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/"), cancellationToken: TestContext.Current.CancellationToken);
            var acceptTask = listener.AcceptAsync(TestContext.Current.CancellationToken);

            await using WebSocketTransport clientTransport = await connectTask.ConfigureAwait(false);
            await using var serverTransport = await acceptTask.ConfigureAwait(false);

            // The client transport itself would reject this at SendAsync, so drive the raw WebSocket
            // directly to prove the receiver's own accumulation cap — not merely the sender's check —
            // rejects an oversized message.
            System.Net.WebSockets.WebSocket rawClientSocket =
                (System.Net.WebSockets.WebSocket)typeof(WebSocketTransport)
                    .GetField("_webSocket", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
                    .GetValue(clientTransport)!;

            var oversized = new byte[(1024 * 1024) + 1];
            await rawClientSocket.SendAsync(
                oversized, WebSocketMessageType.Binary, endOfMessage: true, CancellationToken.None)
                .ConfigureAwait(false);

            await Assert.ThrowsAsync<IOException>(() => serverTransport.ReceiveAsync(TestContext.Current.CancellationToken));
        }
        finally
        {
            await listener.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// A cleartext ws:// client cannot complete the handshake against a listener configured for wss://
    /// only.
    /// </summary>
    [Fact(Timeout = 10000)]
    public async Task ServerTls_CleartextClient_IsNotAccepted()
    {
        using X509Certificate2 serverCertificate = TestCertificates.CreateSelfSigned();

        var listener = new WebSocketTransportListener(
            new IPEndPoint(IPAddress.Loopback, 0),
            tlsOptions: new SslServerAuthenticationOptions { ServerCertificate = serverCertificate });

        await listener.StartAsync(TestContext.Current.CancellationToken).ConfigureAwait(false);
        int port = ((IPEndPoint)listener.LocalEndPoint!).Port;

        try
        {
            await Assert.ThrowsAnyAsync<Exception>(
                () => WebSocketTransport.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/"), cancellationToken: TestContext.Current.CancellationToken));
        }
        finally
        {
            await listener.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Connects with a certificate validation callback that rejects everything, and asserts the failure
    /// is the WebSocketException that ClientWebSocket wraps a rejected-certificate AuthenticationException
    /// in, rather than any other connection failure.
    /// </summary>
    private static async Task AssertCertificateRejectedAsync(int port)
    {
        WebSocketException thrown = await Assert.ThrowsAsync<WebSocketException>(
            () => WebSocketTransport.ConnectAsync(
                new Uri($"wss://localhost:{port}/"),
                options => options.RemoteCertificateValidationCallback = (_, _, _, _) => false));

        Exception? innermost = thrown;
        while (innermost.InnerException is not null)
        {
            innermost = innermost.InnerException;
        }

        Assert.IsType<AuthenticationException>(innermost);
    }
}
