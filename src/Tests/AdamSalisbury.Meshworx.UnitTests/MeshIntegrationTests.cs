using System.Buffers.Binary;
using System.Net;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using AdamSalisbury.Meshworx.Messages;
using AdamSalisbury.Meshworx.Transport.InMemory;
using AdamSalisbury.Meshworx.Transport.Tcp;
using AdamSalisbury.Meshworx.UnitTests.Transport.Tcp;
using Microsoft.Extensions.Logging;
using Moq;

namespace AdamSalisbury.Meshworx.UnitTests;

/// <summary>
/// End-to-end tests that exercise the real wire protocol — framing, registration handshake,
/// name lookup correlation, message routing, and graceful disconnect — over loopback TCP using
/// the actual hub, clients, and transports rather than mocks.
/// </summary>
public sealed class MeshIntegrationTests
{
    private static readonly TimeSpan WaitTimeout = TestTimeouts.Wait;

    private static MeshHub CreateHub(TcpTransportListener listener)
    {
        return new MeshHub(new Mock<ILogger<MeshHub>>().Object, listener);
    }

    private static MeshClient CreateClient()
    {
        return new MeshClient(new Mock<ILogger<MeshClient>>().Object);
    }

    /// <summary>
    /// Two clients connect to a hub over TCP; one looks the other up by name and sends it a message,
    /// which is delivered intact with the correct sender identifier.
    /// </summary>
    [Fact(Timeout = 10000)]
    public async Task EndToEnd_MessageRoutedBetweenTwoClientsOverTcp()
    {
        var listener = new TcpTransportListener(new IPEndPoint(IPAddress.Loopback, 0));
        await using var hub = CreateHub(listener);
        await hub.StartAsync(TestContext.Current.CancellationToken);
        int port = ((IPEndPoint)listener.LocalEndPoint!).Port;

        await using var alice = CreateClient();
        await using var bob = CreateClient();

        await bob.ConnectAsync(await TcpTransport.ConnectAsync("127.0.0.1", port, TestContext.Current.CancellationToken), "Bob", cancellationToken: TestContext.Current.CancellationToken);
        await alice.ConnectAsync(await TcpTransport.ConnectAsync("127.0.0.1", port, TestContext.Current.CancellationToken), "Alice", cancellationToken: TestContext.Current.CancellationToken);

        var receivedTcs = new TaskCompletionSource<MessageReceivedEventArgs>();
        bob.MessageReceived += (_, e) => receivedTcs.TrySetResult(e);

        Guid? bobId = await alice.GetClientIdByNameAsync("Bob", TestContext.Current.CancellationToken);
        Assert.Equal(bob.Id, bobId);

        byte[] payload = Encoding.UTF8.GetBytes("hello bob");
        await alice.SendAsync(bobId!.Value, payload, TestContext.Current.CancellationToken);

        MessageReceivedEventArgs received = await receivedTcs.Task.WaitAsync(WaitTimeout, TestContext.Current.CancellationToken);
        Assert.Equal(alice.Id, received.SenderId);
        Assert.Equal(payload, received.Data.ToArray());

        await hub.StopAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// A broadcast from one client is delivered to every other connected client over the real protocol.
    /// </summary>
    [Fact(Timeout = TestTimeouts.Harness)]
    public async Task EndToEnd_BroadcastReachesAllOtherClients()
    {
        var listener = new TcpTransportListener(new IPEndPoint(IPAddress.Loopback, 0));
        await using var hub = CreateHub(listener);
        await hub.StartAsync(TestContext.Current.CancellationToken);
        int port = ((IPEndPoint)listener.LocalEndPoint!).Port;

        await using var sender = CreateClient();
        await using var first = CreateClient();
        await using var second = CreateClient();

        await sender.ConnectAsync(await TcpTransport.ConnectAsync("127.0.0.1", port, TestContext.Current.CancellationToken), "Sender", cancellationToken: TestContext.Current.CancellationToken);
        await first.ConnectAsync(await TcpTransport.ConnectAsync("127.0.0.1", port, TestContext.Current.CancellationToken), "First", cancellationToken: TestContext.Current.CancellationToken);
        await second.ConnectAsync(await TcpTransport.ConnectAsync("127.0.0.1", port, TestContext.Current.CancellationToken), "Second", cancellationToken: TestContext.Current.CancellationToken);

        var firstTcs = new TaskCompletionSource<MessageReceivedEventArgs>();
        first.MessageReceived += (_, e) => firstTcs.TrySetResult(e);
        var secondTcs = new TaskCompletionSource<MessageReceivedEventArgs>();
        second.MessageReceived += (_, e) => secondTcs.TrySetResult(e);

        byte[] payload = Encoding.UTF8.GetBytes("everyone");
        await sender.BroadcastAsync(payload, TestContext.Current.CancellationToken);

        MessageReceivedEventArgs firstReceived = await firstTcs.Task.WaitAsync(WaitTimeout, TestContext.Current.CancellationToken);
        MessageReceivedEventArgs secondReceived = await secondTcs.Task.WaitAsync(WaitTimeout, TestContext.Current.CancellationToken);

        Assert.Equal(sender.Id, firstReceived.SenderId);
        Assert.Equal(payload, firstReceived.Data.ToArray());
        Assert.Equal(sender.Id, secondReceived.SenderId);
        Assert.Equal(payload, secondReceived.Data.ToArray());

        await hub.StopAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// A message sent to a group by one of its members is delivered to the other members over the real
    /// protocol.
    /// </summary>
    [Fact(Timeout = 10000)]
    public async Task EndToEnd_GroupMessageReachesGroupMembers()
    {
        var listener = new TcpTransportListener(new IPEndPoint(IPAddress.Loopback, 0));
        await using var hub = CreateHub(listener);
        await hub.StartAsync(TestContext.Current.CancellationToken);
        int port = ((IPEndPoint)listener.LocalEndPoint!).Port;

        await using var sender = CreateClient();
        await using var member = CreateClient();

        await sender.ConnectAsync(await TcpTransport.ConnectAsync("127.0.0.1", port, TestContext.Current.CancellationToken), "Sender", cancellationToken: TestContext.Current.CancellationToken);
        await member.ConnectAsync(await TcpTransport.ConnectAsync("127.0.0.1", port, TestContext.Current.CancellationToken), "Member", cancellationToken: TestContext.Current.CancellationToken);

        var receivedTcs = new TaskCompletionSource<GroupMessageReceivedEventArgs>();
        member.GroupMessageReceived += (_, e) => receivedTcs.TrySetResult(e);

        await member.JoinGroupAsync("team", TestContext.Current.CancellationToken);
        // A lookup round-trip on the member's connection is a barrier: because the hub processes a
        // client's frames in order, the join is guaranteed applied by the time this returns.
        await member.GetClientIdByNameAsync("Sender", TestContext.Current.CancellationToken);

        // The sender joins too: sending to a group is a member's privilege, so a non-member's message
        // would be dropped by the hub (see EndToEnd_NonMemberCannotSendToGroup).
        await sender.JoinGroupAsync("team", TestContext.Current.CancellationToken);

        byte[] payload = Encoding.UTF8.GetBytes("team update");
        await sender.SendToGroupAsync("team", payload, TestContext.Current.CancellationToken);

        GroupMessageReceivedEventArgs received = await receivedTcs.Task.WaitAsync(WaitTimeout, TestContext.Current.CancellationToken);
        Assert.Equal(sender.Id, received.SenderId);
        Assert.Equal("team", received.GroupName);
        Assert.Equal(payload, received.Data.ToArray());

        await hub.StopAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// A client that has not joined a group cannot inject a message into it over the real protocol: the
    /// hub drops the group message rather than fanning it out to the members.
    /// </summary>
    [Fact(Timeout = 10000)]
    public async Task EndToEnd_NonMemberCannotSendToGroup()
    {
        var listener = new TcpTransportListener(new IPEndPoint(IPAddress.Loopback, 0));
        await using var hub = CreateHub(listener);
        await hub.StartAsync(TestContext.Current.CancellationToken);
        int port = ((IPEndPoint)listener.LocalEndPoint!).Port;

        await using var outsider = CreateClient();
        await using var member = CreateClient();

        await outsider.ConnectAsync(await TcpTransport.ConnectAsync("127.0.0.1", port, TestContext.Current.CancellationToken), "Outsider", cancellationToken: TestContext.Current.CancellationToken);
        await member.ConnectAsync(await TcpTransport.ConnectAsync("127.0.0.1", port, TestContext.Current.CancellationToken), "Member", cancellationToken: TestContext.Current.CancellationToken);

        var directTcs = new TaskCompletionSource<MessageReceivedEventArgs>();
        member.MessageReceived += (_, e) => directTcs.TrySetResult(e);
        var groupTcs = new TaskCompletionSource<GroupMessageReceivedEventArgs>();
        member.GroupMessageReceived += (_, e) => groupTcs.TrySetResult(e);

        await member.JoinGroupAsync("team", TestContext.Current.CancellationToken);
        await member.GetClientIdByNameAsync("Outsider", TestContext.Current.CancellationToken); // barrier: the join is applied

        // The outsider never joined "team". Its group message must be dropped, while the direct message
        // that follows it on the same connection still arrives — the hub processes one client's frames in
        // order, so receiving the direct message proves the group message was never delivered.
        await outsider.SendToGroupAsync("team", Encoding.UTF8.GetBytes("injected"), TestContext.Current.CancellationToken);
        await outsider.SendAsync(member.Id, Encoding.UTF8.GetBytes("direct"), TestContext.Current.CancellationToken);

        MessageReceivedEventArgs received = await directTcs.Task.WaitAsync(WaitTimeout, TestContext.Current.CancellationToken);
        Assert.Equal("direct", Encoding.UTF8.GetString(received.Data.Span));
        Assert.False(groupTcs.Task.IsCompleted, "A non-member's group message was delivered to the group.");

        await hub.StopAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// A hub with a group authoriser makes groups an access-control boundary over the real protocol: an
    /// unauthorised client is refused membership, told so, and receives none of the group's traffic.
    /// </summary>
    [Fact(Timeout = TestTimeouts.Harness)]
    public async Task EndToEnd_UnauthorisedClientIsRefusedGroupMembership()
    {
        var listener = new TcpTransportListener(new IPEndPoint(IPAddress.Loopback, 0));
        await using var hub = new MeshHub(
            new Mock<ILogger<MeshHub>>().Object,
            listener,
            groupAuthoriser: (context, _) => ValueTask.FromResult(context.ClientName == "Insider"));
        await hub.StartAsync(TestContext.Current.CancellationToken);
        int port = ((IPEndPoint)listener.LocalEndPoint!).Port;

        await using var insider = CreateClient();
        await using var outsider = CreateClient();

        await insider.ConnectAsync(await TcpTransport.ConnectAsync("127.0.0.1", port, TestContext.Current.CancellationToken), "Insider", cancellationToken: TestContext.Current.CancellationToken);
        await outsider.ConnectAsync(await TcpTransport.ConnectAsync("127.0.0.1", port, TestContext.Current.CancellationToken), "Outsider", cancellationToken: TestContext.Current.CancellationToken);

        var refusedTcs = new TaskCompletionSource<GroupJoinRefusedEventArgs>();
        outsider.GroupJoinRefused += (_, e) => refusedTcs.TrySetResult(e);
        var directTcs = new TaskCompletionSource<MessageReceivedEventArgs>();
        outsider.MessageReceived += (_, e) => directTcs.TrySetResult(e);
        var groupTcs = new TaskCompletionSource<GroupMessageReceivedEventArgs>();
        outsider.GroupMessageReceived += (_, e) => groupTcs.TrySetResult(e);

        await insider.JoinGroupAsync("secret", TestContext.Current.CancellationToken);
        await outsider.JoinGroupAsync("secret", TestContext.Current.CancellationToken);

        GroupJoinRefusedEventArgs refused = await refusedTcs.Task.WaitAsync(WaitTimeout, TestContext.Current.CancellationToken);
        Assert.Equal("secret", refused.GroupName);
        Assert.DoesNotContain("secret", outsider.JoinedGroups);

        // The insider sends to the group and then directly to the outsider; the direct message arriving
        // proves the refused outsider was not among the group's recipients.
        await insider.GetClientIdByNameAsync("Outsider", TestContext.Current.CancellationToken); // barrier: the insider's join is applied
        await insider.SendToGroupAsync("secret", Encoding.UTF8.GetBytes("classified"), TestContext.Current.CancellationToken);
        await insider.SendAsync(outsider.Id, Encoding.UTF8.GetBytes("direct"), TestContext.Current.CancellationToken);

        await directTcs.Task.WaitAsync(WaitTimeout, TestContext.Current.CancellationToken);
        Assert.False(groupTcs.Task.IsCompleted, "A refused client received the group's traffic.");

        await hub.StopAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// After a client leaves a group, group messages are no longer delivered to it over the real protocol.
    /// </summary>
    [Fact(Timeout = 10000)]
    public async Task EndToEnd_LeftGroupNoLongerReceivesGroupMessages()
    {
        var listener = new TcpTransportListener(new IPEndPoint(IPAddress.Loopback, 0));
        await using var hub = CreateHub(listener);
        await hub.StartAsync(TestContext.Current.CancellationToken);
        int port = ((IPEndPoint)listener.LocalEndPoint!).Port;

        await using var sender = CreateClient();
        await using var member = CreateClient();

        await sender.ConnectAsync(await TcpTransport.ConnectAsync("127.0.0.1", port, TestContext.Current.CancellationToken), "Sender", cancellationToken: TestContext.Current.CancellationToken);
        await member.ConnectAsync(await TcpTransport.ConnectAsync("127.0.0.1", port, TestContext.Current.CancellationToken), "Member", cancellationToken: TestContext.Current.CancellationToken);

        var directTcs = new TaskCompletionSource<MessageReceivedEventArgs>();
        member.MessageReceived += (_, e) => directTcs.TrySetResult(e);
        var groupTcs = new TaskCompletionSource<GroupMessageReceivedEventArgs>();
        member.GroupMessageReceived += (_, e) => groupTcs.TrySetResult(e);

        await member.JoinGroupAsync("team", TestContext.Current.CancellationToken);
        await member.LeaveGroupAsync("team", TestContext.Current.CancellationToken);
        await member.GetClientIdByNameAsync("Sender", TestContext.Current.CancellationToken); // barrier: join and leave both applied

        // The sender joins so that it is entitled to send to the group at all — otherwise the hub would
        // drop the message for want of membership and the test would pass without proving the leave.
        // Its own join and send travel the same connection, so the hub applies them in that order.
        await sender.JoinGroupAsync("team", TestContext.Current.CancellationToken);

        // Send to the group the member has left, then a direct message. The hub processes the sender's frames
        // in order, so any (incorrect) group delivery would be enqueued before the direct message.
        // Receiving the direct message therefore proves the group message was not delivered.
        await sender.SendToGroupAsync("team", Encoding.UTF8.GetBytes("group"), TestContext.Current.CancellationToken);
        await sender.SendAsync(member.Id, Encoding.UTF8.GetBytes("direct"), TestContext.Current.CancellationToken);

        MessageReceivedEventArgs received = await directTcs.Task.WaitAsync(WaitTimeout, TestContext.Current.CancellationToken);
        Assert.Equal("direct", Encoding.UTF8.GetString(received.Data.Span));
        Assert.False(groupTcs.Task.IsCompleted, "Group message was delivered to a client that left the group.");

        await hub.StopAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// A message published to a topic is delivered to every client subscribed to a pattern that matches
    /// it, including a wildcard subscription, over the real protocol.
    /// </summary>
    [Fact(Timeout = 10000)]
    public async Task EndToEnd_TopicMessageReachesWildcardSubscribers()
    {
        var listener = new TcpTransportListener(new IPEndPoint(IPAddress.Loopback, 0));
        await using var hub = CreateHub(listener);
        await hub.StartAsync(TestContext.Current.CancellationToken);
        int port = ((IPEndPoint)listener.LocalEndPoint!).Port;

        await using var publisher = CreateClient();
        await using var subscriber = CreateClient();

        await publisher.ConnectAsync(await TcpTransport.ConnectAsync("127.0.0.1", port, TestContext.Current.CancellationToken), "Publisher", cancellationToken: TestContext.Current.CancellationToken);
        await subscriber.ConnectAsync(await TcpTransport.ConnectAsync("127.0.0.1", port, TestContext.Current.CancellationToken), "Subscriber", cancellationToken: TestContext.Current.CancellationToken);

        var receivedTcs = new TaskCompletionSource<TopicMessageReceivedEventArgs>();
        subscriber.TopicMessageReceived += (_, e) => receivedTcs.TrySetResult(e);

        await subscriber.SubscribeAsync("orders.+.created", TestContext.Current.CancellationToken);
        // A lookup round-trip on the subscriber's connection is a barrier: the hub processes a client's
        // frames in order, so the subscription is guaranteed applied by the time this returns.
        await subscriber.GetClientIdByNameAsync("Publisher", TestContext.Current.CancellationToken);

        byte[] payload = Encoding.UTF8.GetBytes("order 42");
        await publisher.PublishAsync("orders.eu.created", payload, TestContext.Current.CancellationToken);

        TopicMessageReceivedEventArgs received = await receivedTcs.Task.WaitAsync(WaitTimeout, TestContext.Current.CancellationToken);
        Assert.Equal(publisher.Id, received.SenderId);
        Assert.Equal("orders.eu.created", received.Topic);
        Assert.Equal(payload, received.Data.ToArray());

        await hub.StopAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// A publisher need not itself be subscribed to anything to publish, and a topic with no matching
    /// subscribers is simply dropped rather than erroring.
    /// </summary>
    [Fact(Timeout = 10000)]
    public async Task EndToEnd_PublishWithNoMatchingSubscribers_IsANoOp()
    {
        var listener = new TcpTransportListener(new IPEndPoint(IPAddress.Loopback, 0));
        await using var hub = CreateHub(listener);
        await hub.StartAsync(TestContext.Current.CancellationToken);
        int port = ((IPEndPoint)listener.LocalEndPoint!).Port;

        await using var publisher = CreateClient();
        await publisher.ConnectAsync(await TcpTransport.ConnectAsync("127.0.0.1", port, TestContext.Current.CancellationToken), "Publisher", cancellationToken: TestContext.Current.CancellationToken);

        await publisher.PublishAsync("orders.eu.created", Encoding.UTF8.GetBytes("order 42"), TestContext.Current.CancellationToken);

        // Prove the hub is still healthy after a match-less publish: a direct message round trip still
        // works on the same connection.
        await using var other = CreateClient();
        await other.ConnectAsync(await TcpTransport.ConnectAsync("127.0.0.1", port, TestContext.Current.CancellationToken), "Other", cancellationToken: TestContext.Current.CancellationToken);
        Guid? found = await publisher.GetClientIdByNameAsync("Other", TestContext.Current.CancellationToken);
        Assert.Equal(other.Id, found);

        await hub.StopAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// After a client unsubscribes from a topic pattern, it no longer receives messages published to a
    /// topic that pattern used to match, over the real protocol.
    /// </summary>
    [Fact(Timeout = 10000)]
    public async Task EndToEnd_UnsubscribedClientNoLongerReceivesTopicMessages()
    {
        var listener = new TcpTransportListener(new IPEndPoint(IPAddress.Loopback, 0));
        await using var hub = CreateHub(listener);
        await hub.StartAsync(TestContext.Current.CancellationToken);
        int port = ((IPEndPoint)listener.LocalEndPoint!).Port;

        await using var publisher = CreateClient();
        await using var subscriber = CreateClient();

        await publisher.ConnectAsync(await TcpTransport.ConnectAsync("127.0.0.1", port, TestContext.Current.CancellationToken), "Publisher", cancellationToken: TestContext.Current.CancellationToken);
        await subscriber.ConnectAsync(await TcpTransport.ConnectAsync("127.0.0.1", port, TestContext.Current.CancellationToken), "Subscriber", cancellationToken: TestContext.Current.CancellationToken);

        var directTcs = new TaskCompletionSource<MessageReceivedEventArgs>();
        subscriber.MessageReceived += (_, e) => directTcs.TrySetResult(e);
        var topicTcs = new TaskCompletionSource<TopicMessageReceivedEventArgs>();
        subscriber.TopicMessageReceived += (_, e) => topicTcs.TrySetResult(e);

        await subscriber.SubscribeAsync("orders.#", TestContext.Current.CancellationToken);
        await subscriber.UnsubscribeAsync("orders.#", TestContext.Current.CancellationToken);
        await subscriber.GetClientIdByNameAsync("Publisher", TestContext.Current.CancellationToken); // barrier: subscribe and unsubscribe applied

        // Publish to the now-unsubscribed topic, then send a direct message. The hub processes the
        // publisher's frames in order, so receiving the direct message proves the topic message was not.
        await publisher.PublishAsync("orders.eu.created", Encoding.UTF8.GetBytes("stale"), TestContext.Current.CancellationToken);
        await publisher.SendAsync(subscriber.Id, Encoding.UTF8.GetBytes("direct"), TestContext.Current.CancellationToken);

        MessageReceivedEventArgs received = await directTcs.Task.WaitAsync(WaitTimeout, TestContext.Current.CancellationToken);
        Assert.Equal("direct", Encoding.UTF8.GetString(received.Data.Span));
        Assert.False(topicTcs.Task.IsCompleted, "A topic message was delivered after unsubscribing.");

        await hub.StopAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// A client's topic subscriptions are cleaned up when it disconnects: a later publish to a topic it
    /// used to match reaches nobody, and does not resurrect against a reconnecting client of the same
    /// name that never resubscribed.
    /// </summary>
    [Fact(Timeout = 10000)]
    public async Task EndToEnd_TopicSubscriptionsAreClearedOnDisconnect()
    {
        var listener = new TcpTransportListener(new IPEndPoint(IPAddress.Loopback, 0));
        await using var hub = CreateHub(listener);
        await hub.StartAsync(TestContext.Current.CancellationToken);
        int port = ((IPEndPoint)listener.LocalEndPoint!).Port;

        await using var publisher = CreateClient();
        await publisher.ConnectAsync(await TcpTransport.ConnectAsync("127.0.0.1", port, TestContext.Current.CancellationToken), "Publisher", cancellationToken: TestContext.Current.CancellationToken);

        var subscriber = CreateClient();
        await subscriber.ConnectAsync(await TcpTransport.ConnectAsync("127.0.0.1", port, TestContext.Current.CancellationToken), "Subscriber", cancellationToken: TestContext.Current.CancellationToken);
        await subscriber.SubscribeAsync("orders.#", TestContext.Current.CancellationToken);
        await subscriber.GetClientIdByNameAsync("Publisher", TestContext.Current.CancellationToken); // barrier: subscription applied

        // subscriber.DisconnectAsync() returning only proves the client's own side has torn down: the
        // Disconnect frame is one-way, and the hub releases the name on its own handler task. Reconnecting
        // under the same name before that lands is refused as a duplicate, so await the hub's own
        // ClientDisconnected for this client — raised only once the name is out of the registry — as the
        // barrier, exactly as EndToEnd_AttributesAreClearedOnDisconnect does.
        Guid subscriberId = subscriber.Id;
        var disconnectedTcs = new TaskCompletionSource<ClientConnectionEventArgs>();
        hub.ClientDisconnected += (_, e) =>
        {
            if (e.ClientId == subscriberId)
            {
                disconnectedTcs.TrySetResult(e);
            }
        };

        await subscriber.DisconnectAsync(TestContext.Current.CancellationToken);
        await disconnectedTcs.Task.WaitAsync(WaitTimeout, TestContext.Current.CancellationToken);

        await using var reconnected = CreateClient();
        var topicTcs = new TaskCompletionSource<TopicMessageReceivedEventArgs>();
        reconnected.TopicMessageReceived += (_, e) => topicTcs.TrySetResult(e);
        await reconnected.ConnectAsync(await TcpTransport.ConnectAsync("127.0.0.1", port, TestContext.Current.CancellationToken), "Subscriber", cancellationToken: TestContext.Current.CancellationToken);

        await publisher.PublishAsync("orders.eu.created", Encoding.UTF8.GetBytes("order 42"), TestContext.Current.CancellationToken);

        // No subscriber remains for this topic, so nothing arrives. Prove the hub is still healthy with a
        // direct message on the same connection rather than asserting on an absence alone.
        var directTcs = new TaskCompletionSource<MessageReceivedEventArgs>();
        reconnected.MessageReceived += (_, e) => directTcs.TrySetResult(e);
        await publisher.SendAsync(reconnected.Id, Encoding.UTF8.GetBytes("direct"), TestContext.Current.CancellationToken);

        MessageReceivedEventArgs received = await directTcs.Task.WaitAsync(WaitTimeout, TestContext.Current.CancellationToken);
        Assert.Equal("direct", Encoding.UTF8.GetString(received.Data.Span));
        Assert.False(topicTcs.Task.IsCompleted, "A disconnected client's stale subscription still matched.");

        await hub.StopAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// A lookup for a name that is not registered returns null over the real protocol.
    /// </summary>
    [Fact(Timeout = 10000)]
    public async Task EndToEnd_LookupForUnknownName_ReturnsNull()
    {
        var listener = new TcpTransportListener(new IPEndPoint(IPAddress.Loopback, 0));
        await using var hub = CreateHub(listener);
        await hub.StartAsync(TestContext.Current.CancellationToken);
        int port = ((IPEndPoint)listener.LocalEndPoint!).Port;

        await using var client = CreateClient();
        await client.ConnectAsync(await TcpTransport.ConnectAsync("127.0.0.1", port, TestContext.Current.CancellationToken), "Solo", cancellationToken: TestContext.Current.CancellationToken);

        Guid? result = await client.GetClientIdByNameAsync("Nobody", TestContext.Current.CancellationToken);

        Assert.Null(result);

        await hub.StopAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// A client that sets attributes is found by a query matching all of them, and excluded by a query
    /// asking for one it does not hold — proving the "and" semantics over the real protocol.
    /// </summary>
    [Fact(Timeout = 10000)]
    public async Task EndToEnd_FindClientsMatchesOnEveryAttributeAndExcludesPartialMatches()
    {
        var listener = new TcpTransportListener(new IPEndPoint(IPAddress.Loopback, 0));
        await using var hub = CreateHub(listener);
        await hub.StartAsync(TestContext.Current.CancellationToken);
        int port = ((IPEndPoint)listener.LocalEndPoint!).Port;

        await using var worker = CreateClient();
        await using var other = CreateClient();
        await using var seeker = CreateClient();

        await worker.ConnectAsync(await TcpTransport.ConnectAsync("127.0.0.1", port, TestContext.Current.CancellationToken), "Worker", cancellationToken: TestContext.Current.CancellationToken);
        await other.ConnectAsync(await TcpTransport.ConnectAsync("127.0.0.1", port, TestContext.Current.CancellationToken), "Other", cancellationToken: TestContext.Current.CancellationToken);
        await seeker.ConnectAsync(await TcpTransport.ConnectAsync("127.0.0.1", port, TestContext.Current.CancellationToken), "Seeker", cancellationToken: TestContext.Current.CancellationToken);

        await worker.UpdateAttributesAsync(new Dictionary<string, string> { ["role"] = "worker", ["region"] = "eu" }, TestContext.Current.CancellationToken);
        await other.UpdateAttributesAsync(new Dictionary<string, string> { ["role"] = "worker", ["region"] = "us" }, TestContext.Current.CancellationToken);
        // Barrier: the seeker's own round trip only proves its own connection is processed in order, so
        // query the hub for something on the worker's connection instead, forcing this test to wait for
        // that connection's own SetClientAttributes frame to have been applied before continuing.
        await worker.GetClientIdByNameAsync("Other", TestContext.Current.CancellationToken);

        IReadOnlyList<ClientDescriptor> matches = await seeker.FindClientsAsync(new AttributeQuery([new("role", "worker"), new("region", "eu")]), TestContext.Current.CancellationToken);

        Assert.Equal([new ClientDescriptor(worker.Id, "Worker")], matches);

        await hub.StopAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// A later call to UpdateAttributesAsync replaces the whole bag rather than merging into it, over the
    /// real protocol.
    /// </summary>
    [Fact(Timeout = 10000)]
    public async Task EndToEnd_UpdateAttributesReplacesThePreviousBagWholesale()
    {
        var listener = new TcpTransportListener(new IPEndPoint(IPAddress.Loopback, 0));
        await using var hub = CreateHub(listener);
        await hub.StartAsync(TestContext.Current.CancellationToken);
        int port = ((IPEndPoint)listener.LocalEndPoint!).Port;

        await using var client = CreateClient();
        await using var seeker = CreateClient();

        await client.ConnectAsync(await TcpTransport.ConnectAsync("127.0.0.1", port, TestContext.Current.CancellationToken), "Client", cancellationToken: TestContext.Current.CancellationToken);
        await seeker.ConnectAsync(await TcpTransport.ConnectAsync("127.0.0.1", port, TestContext.Current.CancellationToken), "Seeker", cancellationToken: TestContext.Current.CancellationToken);

        await client.UpdateAttributesAsync(new Dictionary<string, string> { ["role"] = "worker" }, TestContext.Current.CancellationToken);
        await client.UpdateAttributesAsync(new Dictionary<string, string> { ["role"] = "leader" }, TestContext.Current.CancellationToken);
        await client.GetClientIdByNameAsync("Seeker", TestContext.Current.CancellationToken);

        IReadOnlyList<ClientDescriptor> stillWorker = await seeker.FindClientsAsync(new AttributeQuery([new("role", "worker")]), TestContext.Current.CancellationToken);
        IReadOnlyList<ClientDescriptor> nowLeader = await seeker.FindClientsAsync(new AttributeQuery([new("role", "leader")]), TestContext.Current.CancellationToken);

        Assert.Empty(stillWorker);
        Assert.Equal([new ClientDescriptor(client.Id, "Client")], nowLeader);

        await hub.StopAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// A disconnected client's attributes are gone: a query that matched it before disconnecting matches
    /// nothing afterwards, over the real protocol.
    /// </summary>
    [Fact(Timeout = 10000)]
    public async Task EndToEnd_AttributesAreClearedOnDisconnect()
    {
        var listener = new TcpTransportListener(new IPEndPoint(IPAddress.Loopback, 0));
        await using var hub = CreateHub(listener);
        await hub.StartAsync(TestContext.Current.CancellationToken);
        int port = ((IPEndPoint)listener.LocalEndPoint!).Port;

        var client = CreateClient();
        await using var seeker = CreateClient();

        await client.ConnectAsync(await TcpTransport.ConnectAsync("127.0.0.1", port, TestContext.Current.CancellationToken), "Client", cancellationToken: TestContext.Current.CancellationToken);
        await seeker.ConnectAsync(await TcpTransport.ConnectAsync("127.0.0.1", port, TestContext.Current.CancellationToken), "Seeker", cancellationToken: TestContext.Current.CancellationToken);

        await client.UpdateAttributesAsync(new Dictionary<string, string> { ["role"] = "worker" }, TestContext.Current.CancellationToken);
        await client.GetClientIdByNameAsync("Seeker", TestContext.Current.CancellationToken);

        // client.DisconnectAsync() returning only proves the client's own side has torn down; the hub
        // processes the closed connection on its own handler task, independently and on its own timing.
        // Await the hub's own ClientDisconnected event — an in-process signal this test can see because
        // it owns the hub — as the barrier that guarantees the hub has actually removed the client (and
        // with it, its attributes) before the query below runs.
        var disconnectedTcs = new TaskCompletionSource<ClientConnectionEventArgs>();
        hub.ClientDisconnected += (_, e) => disconnectedTcs.TrySetResult(e);

        await client.DisconnectAsync(TestContext.Current.CancellationToken);
        await disconnectedTcs.Task.WaitAsync(WaitTimeout, TestContext.Current.CancellationToken);

        IReadOnlyList<ClientDescriptor> matches = await seeker.FindClientsAsync(new AttributeQuery([new("role", "worker")]), TestContext.Current.CancellationToken);

        Assert.Empty(matches);

        await hub.StopAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// An empty query matches every connected client, over the real protocol.
    /// </summary>
    [Fact(Timeout = 10000)]
    public async Task EndToEnd_EmptyQueryMatchesEveryConnectedClient()
    {
        var listener = new TcpTransportListener(new IPEndPoint(IPAddress.Loopback, 0));
        await using var hub = CreateHub(listener);
        await hub.StartAsync(TestContext.Current.CancellationToken);
        int port = ((IPEndPoint)listener.LocalEndPoint!).Port;

        await using var first = CreateClient();
        await using var second = CreateClient();

        await first.ConnectAsync(await TcpTransport.ConnectAsync("127.0.0.1", port, TestContext.Current.CancellationToken), "First", cancellationToken: TestContext.Current.CancellationToken);
        await second.ConnectAsync(await TcpTransport.ConnectAsync("127.0.0.1", port, TestContext.Current.CancellationToken), "Second", cancellationToken: TestContext.Current.CancellationToken);
        await first.GetClientIdByNameAsync("Second", TestContext.Current.CancellationToken);

        IReadOnlyList<ClientDescriptor> matches = await first.FindClientsAsync(new AttributeQuery([]), TestContext.Current.CancellationToken);

        Assert.Equal(2, matches.Count);
        Assert.Contains(new ClientDescriptor(first.Id, "First"), matches);
        Assert.Contains(new ClientDescriptor(second.Id, "Second"), matches);

        await hub.StopAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// GetClientsAsync returns every connected client, equivalent to FindClientsAsync with an empty
    /// query, over the real protocol.
    /// </summary>
    [Fact(Timeout = 10000)]
    public async Task EndToEnd_GetClientsAsyncReturnsEveryConnectedClient()
    {
        var listener = new TcpTransportListener(new IPEndPoint(IPAddress.Loopback, 0));
        await using var hub = CreateHub(listener);
        await hub.StartAsync(TestContext.Current.CancellationToken);
        int port = ((IPEndPoint)listener.LocalEndPoint!).Port;

        await using var first = CreateClient();
        await using var second = CreateClient();

        await first.ConnectAsync(await TcpTransport.ConnectAsync("127.0.0.1", port, TestContext.Current.CancellationToken), "First", cancellationToken: TestContext.Current.CancellationToken);
        await second.ConnectAsync(await TcpTransport.ConnectAsync("127.0.0.1", port, TestContext.Current.CancellationToken), "Second", cancellationToken: TestContext.Current.CancellationToken);
        await first.GetClientIdByNameAsync("Second", TestContext.Current.CancellationToken);

        IReadOnlyList<ClientDescriptor> clients = await first.GetClientsAsync(TestContext.Current.CancellationToken);

        Assert.Equal(2, clients.Count);
        Assert.Contains(new ClientDescriptor(first.Id, "First"), clients);
        Assert.Contains(new ClientDescriptor(second.Id, "Second"), clients);

        await hub.StopAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// A client subscribed to presence on a hub with presence enabled is notified when another client
    /// connects and when it later disconnects, but is never notified about its own connection or
    /// disconnection, over the real protocol.
    /// </summary>
    [Fact(Timeout = 10000)]
    public async Task EndToEnd_PresenceSubscriberIsNotifiedOfOtherClientsJoiningAndLeaving()
    {
        var listener = new TcpTransportListener(new IPEndPoint(IPAddress.Loopback, 0));
        await using var hub = new MeshHub(new Mock<ILogger<MeshHub>>().Object, listener, enablePresence: true);
        await hub.StartAsync(TestContext.Current.CancellationToken);
        int port = ((IPEndPoint)listener.LocalEndPoint!).Port;

        await using var observer = CreateClient();
        await observer.ConnectAsync(await TcpTransport.ConnectAsync("127.0.0.1", port, TestContext.Current.CancellationToken), "Observer", cancellationToken: TestContext.Current.CancellationToken);
        await observer.SubscribePresenceAsync(TestContext.Current.CancellationToken);
        // Barrier: the hub processes one client's own frames in order, so a round trip on the observer's
        // own connection guarantees the SubscribePresence frame above has been applied before the
        // newcomer — a different connection entirely — connects below.
        await observer.GetClientIdByNameAsync("Observer", TestContext.Current.CancellationToken);

        var joinedTcs = new TaskCompletionSource<PresenceChangedEventArgs>();
        var leftTcs = new TaskCompletionSource<PresenceChangedEventArgs>();
        observer.PresenceChanged += (_, e) =>
        {
            if (e.ChangeType == PresenceChangeType.Joined)
            {
                joinedTcs.TrySetResult(e);
            }
            else
            {
                leftTcs.TrySetResult(e);
            }
        };

        var newcomer = CreateClient();
        await newcomer.ConnectAsync(await TcpTransport.ConnectAsync("127.0.0.1", port, TestContext.Current.CancellationToken), "Newcomer", cancellationToken: TestContext.Current.CancellationToken);

        PresenceChangedEventArgs joined = await joinedTcs.Task.WaitAsync(WaitTimeout, TestContext.Current.CancellationToken);
        Assert.Equal(newcomer.Id, joined.ClientId);
        Assert.Equal("Newcomer", joined.ClientName);
        Assert.Equal(PresenceChangeType.Joined, joined.ChangeType);

        // Captured before disconnecting: MeshClient.Id resets once disconnected, but the delta the hub
        // already pushed still needs to be checked against the id the newcomer actually held.
        Guid newcomerId = newcomer.Id;
        await newcomer.DisconnectAsync(TestContext.Current.CancellationToken);

        PresenceChangedEventArgs left = await leftTcs.Task.WaitAsync(WaitTimeout, TestContext.Current.CancellationToken);
        Assert.Equal(newcomerId, left.ClientId);
        Assert.Equal("Newcomer", left.ClientName);
        Assert.Equal(PresenceChangeType.Left, left.ChangeType);

        await hub.StopAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// After unsubscribing, a client is no longer notified of presence changes, over the real protocol.
    /// </summary>
    [Fact(Timeout = 10000)]
    public async Task EndToEnd_UnsubscribedPresenceObserverReceivesNoFurtherNotifications()
    {
        var listener = new TcpTransportListener(new IPEndPoint(IPAddress.Loopback, 0));
        await using var hub = new MeshHub(new Mock<ILogger<MeshHub>>().Object, listener, enablePresence: true);
        await hub.StartAsync(TestContext.Current.CancellationToken);
        int port = ((IPEndPoint)listener.LocalEndPoint!).Port;

        await using var observer = CreateClient();
        await observer.ConnectAsync(await TcpTransport.ConnectAsync("127.0.0.1", port, TestContext.Current.CancellationToken), "Observer", cancellationToken: TestContext.Current.CancellationToken);
        await observer.SubscribePresenceAsync(TestContext.Current.CancellationToken);
        await observer.UnsubscribePresenceAsync(TestContext.Current.CancellationToken);
        await observer.GetClientIdByNameAsync("Observer", TestContext.Current.CancellationToken); // barrier: unsubscribe applied

        var presenceTcs = new TaskCompletionSource<PresenceChangedEventArgs>();
        observer.PresenceChanged += (_, e) => presenceTcs.TrySetResult(e);

        await using var newcomer = CreateClient();
        await newcomer.ConnectAsync(await TcpTransport.ConnectAsync("127.0.0.1", port, TestContext.Current.CancellationToken), "Newcomer", cancellationToken: TestContext.Current.CancellationToken);

        // Prove the hub is otherwise healthy with a direct lookup round trip, rather than asserting on an
        // absence alone.
        Guid? found = await observer.GetClientIdByNameAsync("Newcomer", TestContext.Current.CancellationToken);
        Assert.Equal(newcomer.Id, found);
        Assert.False(presenceTcs.Task.IsCompleted, "An unsubscribed client still received a presence notification.");

        await hub.StopAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// A hub not constructed with presence enabled silently refuses a subscription: no notification is
    /// ever pushed, even though the client sent the request and observed no error, over the real protocol.
    /// </summary>
    [Fact(Timeout = 10000)]
    public async Task EndToEnd_PresenceDisabledOnHub_SubscriptionIsSilentlyRefused()
    {
        var listener = new TcpTransportListener(new IPEndPoint(IPAddress.Loopback, 0));
        await using var hub = CreateHub(listener); // presence not enabled
        await hub.StartAsync(TestContext.Current.CancellationToken);
        int port = ((IPEndPoint)listener.LocalEndPoint!).Port;

        await using var observer = CreateClient();
        await observer.ConnectAsync(await TcpTransport.ConnectAsync("127.0.0.1", port, TestContext.Current.CancellationToken), "Observer", cancellationToken: TestContext.Current.CancellationToken);
        await observer.SubscribePresenceAsync(TestContext.Current.CancellationToken);

        var presenceTcs = new TaskCompletionSource<PresenceChangedEventArgs>();
        observer.PresenceChanged += (_, e) => presenceTcs.TrySetResult(e);

        await using var newcomer = CreateClient();
        await newcomer.ConnectAsync(await TcpTransport.ConnectAsync("127.0.0.1", port, TestContext.Current.CancellationToken), "Newcomer", cancellationToken: TestContext.Current.CancellationToken);

        Guid? found = await observer.GetClientIdByNameAsync("Newcomer", TestContext.Current.CancellationToken);
        Assert.Equal(newcomer.Id, found);
        Assert.False(presenceTcs.Task.IsCompleted, "A presence-disabled hub still pushed a notification.");

        await hub.StopAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// With heartbeats enabled, a responsive client (one that replies to pings) stays connected across
    /// several heartbeat intervals, exercised end-to-end over the in-memory transport.
    /// </summary>
    [Fact(Timeout = 10000)]
    public async Task EndToEnd_ResponsiveClient_SurvivesHeartbeats()
    {
        var listener = new InMemoryTransportListener();
        await using var hub = new MeshHub(
            new Mock<ILogger<MeshHub>>().Object,
            listener,
            heartbeatInterval: TimeSpan.FromMilliseconds(50),
            maxMissedHeartbeats: 3);
        await hub.StartAsync(TestContext.Current.CancellationToken);

        await using var client = CreateClient();
        await client.ConnectAsync(listener.Connect(), "Responsive", cancellationToken: TestContext.Current.CancellationToken);

        // Wait well past the eviction window (3 silent intervals ≈ 150 ms). A real client replies to
        // each ping with a pong, so it must remain connected and registered.
        await Task.Delay(TimeSpan.FromMilliseconds(400), TestContext.Current.CancellationToken);

        Assert.True(client.IsConnected);
        Assert.True(hub.IsClientRegistered(client.Id));

        await hub.StopAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// With heartbeats enabled, a client that registers but never replies to pings is evicted by the
    /// hub, exercised end-to-end over the in-memory transport with a raw, unresponsive endpoint.
    /// </summary>
    [Fact(Timeout = 10000)]
    public async Task EndToEnd_SilentClient_IsEvictedByHeartbeat()
    {
        var listener = new InMemoryTransportListener();
        await using var hub = new MeshHub(
            new Mock<ILogger<MeshHub>>().Object,
            listener,
            heartbeatInterval: TimeSpan.FromMilliseconds(50),
            maxMissedHeartbeats: 2);
        await hub.StartAsync(TestContext.Current.CancellationToken);

        // A raw endpoint that completes registration by hand, then goes silent (never replies to pings).
        // Frame: [type][versionMin][versionMax][name length (2, big-endian)][name][credential].
        var raw = listener.Connect();
        byte[] nameBytes = Encoding.UTF8.GetBytes("Silent");
        var registration = new byte[5 + nameBytes.Length];
        registration[0] = 0x04; // RegistrationRequest
        registration[1] = Protocol.MinSupportedVersion;
        registration[2] = Protocol.MaxSupportedVersion;
        BinaryPrimitives.WriteUInt16BigEndian(registration.AsSpan(3, 2), (ushort)nameBytes.Length);
        nameBytes.CopyTo(registration, 5);
        await raw.SendAsync(registration, TestContext.Current.CancellationToken);

        byte[]? response = await raw.ReceiveAsync(TestContext.Current.CancellationToken).WaitAsync(WaitTimeout, TestContext.Current.CancellationToken);
        Assert.NotNull(response);
        Assert.Equal(0x01, response[0]); // RegistrationComplete
        var clientId = new Guid(response.AsSpan(1, 16));
        Assert.True(hub.IsClientRegistered(clientId));

        // The endpoint never sends another frame, so the hub evicts it after the missed intervals.
        while (hub.IsClientRegistered(clientId))
        {
            await Task.Delay(TimeSpan.FromMilliseconds(10), TestContext.Current.CancellationToken);
        }

        Assert.False(hub.IsClientRegistered(clientId));

        await raw.DisposeAsync();
        await hub.StopAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// The full hub and client stack works over the in-memory transport, confirming the transport
    /// abstraction is pluggable: a message is routed between two clients without any sockets.
    /// </summary>
    [Fact(Timeout = TestTimeouts.Harness)]
    public async Task EndToEnd_MessageRoutedOverInMemoryTransport()
    {
        var listener = new InMemoryTransportListener();
        await using var hub = new MeshHub(new Mock<ILogger<MeshHub>>().Object, listener);
        await hub.StartAsync(TestContext.Current.CancellationToken);

        await using var alice = CreateClient();
        await using var bob = CreateClient();

        await bob.ConnectAsync(listener.Connect(), "Bob", cancellationToken: TestContext.Current.CancellationToken);
        await alice.ConnectAsync(listener.Connect(), "Alice", cancellationToken: TestContext.Current.CancellationToken);

        var receivedTcs = new TaskCompletionSource<MessageReceivedEventArgs>();
        bob.MessageReceived += (_, e) => receivedTcs.TrySetResult(e);

        Guid? bobId = await alice.GetClientIdByNameAsync("Bob", TestContext.Current.CancellationToken);
        Assert.Equal(bob.Id, bobId);

        byte[] payload = Encoding.UTF8.GetBytes("over memory");
        await alice.SendAsync(bobId!.Value, payload, TestContext.Current.CancellationToken);

        MessageReceivedEventArgs received = await receivedTcs.Task.WaitAsync(WaitTimeout, TestContext.Current.CancellationToken);
        Assert.Equal(alice.Id, received.SenderId);
        Assert.Equal(payload, received.Data.ToArray());

        await hub.StopAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// A full request/reply round trip over the real wire protocol and hub routing: the responder's
    /// MessageReceived event carries the requester's correlation id, and answering it via ReplyAsync
    /// resolves the requester's RequestAsync call with the reply payload — proving the two halves of
    /// the RPC helper interoperate through the header envelope rather than only within isolated
    /// unit-level tests of each half.
    /// </summary>
    [Fact(Timeout = 10000)]
    public async Task EndToEnd_RequestReplyRoundTripsOverInMemoryTransport()
    {
        var listener = new InMemoryTransportListener();
        await using var hub = new MeshHub(new Mock<ILogger<MeshHub>>().Object, listener);
        await hub.StartAsync(TestContext.Current.CancellationToken);

        await using var alice = CreateClient();
        await using var bob = CreateClient();

        await bob.ConnectAsync(listener.Connect(), "Bob", cancellationToken: TestContext.Current.CancellationToken);
        await alice.ConnectAsync(listener.Connect(), "Alice", cancellationToken: TestContext.Current.CancellationToken);

        bob.MessageReceived += async (_, e) =>
        {
            Assert.NotNull(e.CorrelationId);
            byte[] reply = Encoding.UTF8.GetBytes($"echo:{Encoding.UTF8.GetString(e.Data.Span)}");
            await bob.ReplyAsync(e, reply);
        };

        Guid? bobId = await alice.GetClientIdByNameAsync("Bob", TestContext.Current.CancellationToken);
        Assert.Equal(bob.Id, bobId);

        byte[] requestPayload = Encoding.UTF8.GetBytes("ping");
        ReadOnlyMemory<byte> reply = await alice.RequestAsync(bobId!.Value, requestPayload, TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.Equal("echo:ping", Encoding.UTF8.GetString(reply.Span));

        await hub.StopAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// A full delivery-acknowledgement round trip over the real wire protocol and hub routing: the
    /// recipient's client automatically acknowledges the message once it has been handed to the
    /// application (raised through MessageReceived, same as any other message), and that resolves the
    /// sender's SendAsync(..., DeliveryOptions.RequireAck) call.
    /// </summary>
    [Fact(Timeout = 10000)]
    public async Task EndToEnd_DeliveryAcknowledgementRoundTripsOverInMemoryTransport()
    {
        var listener = new InMemoryTransportListener();
        await using var hub = new MeshHub(new Mock<ILogger<MeshHub>>().Object, listener);
        await hub.StartAsync(TestContext.Current.CancellationToken);

        await using var alice = CreateClient();
        await using var bob = CreateClient();

        await bob.ConnectAsync(listener.Connect(), "Bob", cancellationToken: TestContext.Current.CancellationToken);
        await alice.ConnectAsync(listener.Connect(), "Alice", cancellationToken: TestContext.Current.CancellationToken);

        var receivedTcs = new TaskCompletionSource<MessageReceivedEventArgs>();
        bob.MessageReceived += (_, e) => receivedTcs.TrySetResult(e);

        Guid? bobId = await alice.GetClientIdByNameAsync("Bob", TestContext.Current.CancellationToken);
        Assert.Equal(bob.Id, bobId);

        byte[] payload = Encoding.UTF8.GetBytes("must arrive");
        await alice.SendAsync(bobId!.Value, payload, DeliveryOptions.RequireAck(TimeSpan.FromSeconds(5)), TestContext.Current.CancellationToken);

        MessageReceivedEventArgs received = await receivedTcs.Task.WaitAsync(WaitTimeout, TestContext.Current.CancellationToken);
        Assert.Equal(payload, received.Data.ToArray());

        await hub.StopAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// A message sent with a time-to-live is delivered normally over the real wire protocol and hub
    /// routing when it has not expired — proving the SendAsync(TimeSpan) overload's protocol-version
    /// negotiation, header building, hub routing and client-side delivery all interoperate end to end.
    /// </summary>
    /// <remarks>
    /// The negative case — an already-expired message being dropped rather than delivered — is proved
    /// deterministically at the unit level instead (see MeshClientTests and MeshHubTests), against a
    /// timestamp crafted to already be in the past. Racing a real elapsed-time expiry against delivery
    /// over the in-memory transport here would not be deterministic: the whole client-to-hub-to-client
    /// round trip typically completes well inside a millisecond, so there is no time-to-live short
    /// enough to reliably still be positive (as the public API requires) yet reliably expire before
    /// delivery completes.
    /// </remarks>
    [Fact(Timeout = 10000)]
    public async Task EndToEnd_MessageWithTimeToLiveIsDelivered()
    {
        var listener = new InMemoryTransportListener();
        await using var hub = new MeshHub(new Mock<ILogger<MeshHub>>().Object, listener);
        await hub.StartAsync(TestContext.Current.CancellationToken);

        await using var alice = CreateClient();
        await using var bob = CreateClient();

        await bob.ConnectAsync(listener.Connect(), "Bob", cancellationToken: TestContext.Current.CancellationToken);
        await alice.ConnectAsync(listener.Connect(), "Alice", cancellationToken: TestContext.Current.CancellationToken);

        var receivedTcs = new TaskCompletionSource<MessageReceivedEventArgs>();
        bob.MessageReceived += (_, e) => receivedTcs.TrySetResult(e);

        Guid? bobId = await alice.GetClientIdByNameAsync("Bob", TestContext.Current.CancellationToken);
        Assert.Equal(bob.Id, bobId);

        byte[] payload = Encoding.UTF8.GetBytes("still fresh");
        await alice.SendAsync(bobId!.Value, payload, TimeSpan.FromMinutes(5), TestContext.Current.CancellationToken);

        MessageReceivedEventArgs received = await receivedTcs.Task.WaitAsync(WaitTimeout, TestContext.Current.CancellationToken);
        Assert.Equal(alice.Id, received.SenderId);
        Assert.Equal(payload, received.Data.ToArray());

        await hub.StopAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// A direct message sent with structured headers is delivered over the real wire protocol with
    /// both the headers and the body intact, and a group message carrying headers reaches every other
    /// member the same way — proving the header envelope round-trips end to end rather than only
    /// within the unit-level frame-building and frame-parsing tests.
    /// </summary>
    [Fact(Timeout = TestTimeouts.Harness)]
    public async Task EndToEnd_HeadersRoundTripForDirectAndGroupMessages()
    {
        var listener = new InMemoryTransportListener();
        await using var hub = new MeshHub(new Mock<ILogger<MeshHub>>().Object, listener);
        await hub.StartAsync(TestContext.Current.CancellationToken);

        await using var alice = CreateClient();
        await using var bob = CreateClient();

        await bob.ConnectAsync(listener.Connect(), "Bob", cancellationToken: TestContext.Current.CancellationToken);
        await alice.ConnectAsync(listener.Connect(), "Alice", cancellationToken: TestContext.Current.CancellationToken);

        var directReceivedTcs = new TaskCompletionSource<MessageReceivedEventArgs>();
        bob.MessageReceived += (_, e) => directReceivedTcs.TrySetResult(e);

        Guid? bobId = await alice.GetClientIdByNameAsync("Bob", TestContext.Current.CancellationToken);
        Assert.Equal(bob.Id, bobId);

        byte[] directPayload = Encoding.UTF8.GetBytes("with headers");
        var directHeaders = new MessageHeaders([new("correlationId", "abc-123")]);
        await alice.SendAsync(bobId!.Value, directPayload, directHeaders, TestContext.Current.CancellationToken);

        MessageReceivedEventArgs directReceived = await directReceivedTcs.Task.WaitAsync(WaitTimeout, TestContext.Current.CancellationToken);
        Assert.Equal(alice.Id, directReceived.SenderId);
        Assert.Equal(directPayload, directReceived.Data.ToArray());
        Assert.Equal("abc-123", directReceived.Headers["correlationId"]);

        var groupReceivedTcs = new TaskCompletionSource<GroupMessageReceivedEventArgs>();
        bob.GroupMessageReceived += (_, e) => groupReceivedTcs.TrySetResult(e);

        await bob.JoinGroupAsync("team", TestContext.Current.CancellationToken);
        await alice.JoinGroupAsync("team", TestContext.Current.CancellationToken);

        // Give the hub's own group-join processing (on Bob's connection) a moment to land before Alice
        // sends, since JoinGroupAsync returns as soon as the request is sent rather than once applied.
        Guid? aliceId = await bob.GetClientIdByNameAsync("Alice", TestContext.Current.CancellationToken);
        Assert.Equal(alice.Id, aliceId);

        byte[] groupPayload = Encoding.UTF8.GetBytes("team update");
        var groupHeaders = new MessageHeaders([new("priority", "high")]);
        await alice.SendToGroupAsync("team", groupPayload, groupHeaders, TestContext.Current.CancellationToken);

        GroupMessageReceivedEventArgs groupReceived = await groupReceivedTcs.Task.WaitAsync(WaitTimeout, TestContext.Current.CancellationToken);
        Assert.Equal(alice.Id, groupReceived.SenderId);
        Assert.Equal("team", groupReceived.GroupName);
        Assert.Equal(groupPayload, groupReceived.Data.ToArray());
        Assert.Equal("high", groupReceived.Headers["priority"]);

        var topicReceivedTcs = new TaskCompletionSource<TopicMessageReceivedEventArgs>();
        bob.TopicMessageReceived += (_, e) => topicReceivedTcs.TrySetResult(e);

        await bob.SubscribeAsync("orders.#", TestContext.Current.CancellationToken);
        await bob.GetClientIdByNameAsync("Alice", TestContext.Current.CancellationToken); // barrier: subscription applied

        byte[] topicPayload = Encoding.UTF8.GetBytes("order 42");
        var topicHeaders = new MessageHeaders([new("priority", "high")]);
        await alice.PublishAsync("orders.eu.created", topicPayload, topicHeaders, TestContext.Current.CancellationToken);

        TopicMessageReceivedEventArgs topicReceived = await topicReceivedTcs.Task.WaitAsync(WaitTimeout, TestContext.Current.CancellationToken);
        Assert.Equal(alice.Id, topicReceived.SenderId);
        Assert.Equal("orders.eu.created", topicReceived.Topic);
        Assert.Equal(topicPayload, topicReceived.Data.ToArray());
        Assert.Equal("high", topicReceived.Headers["priority"]);

        await hub.StopAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// When the hub stops, connected clients receive the disconnect notification and raise
    /// Disconnected with the RemoteDisconnect reason.
    /// </summary>
    [Fact(Timeout = 10000)]
    public async Task EndToEnd_HubStop_RaisesRemoteDisconnectOnClient()
    {
        var listener = new TcpTransportListener(new IPEndPoint(IPAddress.Loopback, 0));
        await using var hub = CreateHub(listener);
        await hub.StartAsync(TestContext.Current.CancellationToken);
        int port = ((IPEndPoint)listener.LocalEndPoint!).Port;

        await using var client = CreateClient();
        await client.ConnectAsync(await TcpTransport.ConnectAsync("127.0.0.1", port, TestContext.Current.CancellationToken), "Leaver", cancellationToken: TestContext.Current.CancellationToken);

        var reasonTcs = new TaskCompletionSource<DisconnectReason>();
        client.Disconnected += (_, e) => reasonTcs.TrySetResult(e.Reason);

        await hub.StopAsync(TestContext.Current.CancellationToken);

        DisconnectReason reason = await reasonTcs.Task.WaitAsync(WaitTimeout, TestContext.Current.CancellationToken);
        Assert.Equal(DisconnectReason.RemoteDisconnect, reason);
    }

    /// <summary>
    /// The whole stack — registration with a credential, name lookup, and routed delivery — runs over a
    /// mutually authenticated TLS connection, with both ends confirming the byte stream is encrypted.
    /// </summary>
    [Fact(Timeout = 20000)]
    public async Task EndToEnd_MessageRoutedBetweenTwoClientsOverMutualTls()
    {
        using X509Certificate2 hubCertificate = TestCertificates.CreateSelfSigned("localhost");
        using X509Certificate2 clientCertificate = TestCertificates.CreateSelfSigned("mesh-client");

        var listener = new TcpTransportListener(
            new IPEndPoint(IPAddress.Loopback, 0),
            new SslServerAuthenticationOptions
            {
                ServerCertificate = hubCertificate,
                ClientCertificateRequired = true,
                RemoteCertificateValidationCallback = TestCertificates.PinnedTo(clientCertificate),
            });

        await using var hub = CreateHub(listener);
        await hub.StartAsync(TestContext.Current.CancellationToken);
        int port = ((IPEndPoint)listener.LocalEndPoint!).Port;

        var clientTlsOptions = new SslClientAuthenticationOptions
        {
            ClientCertificates = [clientCertificate],
            RemoteCertificateValidationCallback = TestCertificates.PinnedTo(hubCertificate),
        };

        await using var alice = CreateClient();
        await using var bob = CreateClient();

        TcpTransport bobTransport = await TcpTransport.ConnectAsync("localhost", port, clientTlsOptions, TestContext.Current.CancellationToken);
        TcpTransport aliceTransport = await TcpTransport.ConnectAsync("localhost", port, clientTlsOptions, TestContext.Current.CancellationToken);

        Assert.True(bobTransport.IsEncrypted);
        Assert.True(aliceTransport.IsEncrypted);

        await bob.ConnectAsync(bobTransport, "Bob", cancellationToken: TestContext.Current.CancellationToken);
        await alice.ConnectAsync(aliceTransport, "Alice", cancellationToken: TestContext.Current.CancellationToken);

        var receivedTcs = new TaskCompletionSource<MessageReceivedEventArgs>();
        bob.MessageReceived += (_, e) => receivedTcs.TrySetResult(e);

        Guid? bobId = await alice.GetClientIdByNameAsync("Bob", TestContext.Current.CancellationToken);
        Assert.Equal(bob.Id, bobId);

        byte[] payload = Encoding.UTF8.GetBytes("hello over tls");
        await alice.SendAsync(bobId!.Value, payload, TestContext.Current.CancellationToken);

        MessageReceivedEventArgs received = await receivedTcs.Task.WaitAsync(WaitTimeout, TestContext.Current.CancellationToken);
        Assert.Equal(alice.Id, received.SenderId);
        Assert.Equal(payload, received.Data.ToArray());
    }

    /// <summary>
    /// End-to-end session resumption (issue #43): a client that reconnects within the hub's resumption
    /// window keeps the id its peers already hold and the group memberships it had, so a peer that cached
    /// the id before the drop goes on reaching it without ever looking it up again — the whole point of
    /// the feature, and the thing a fresh registration cannot give.
    /// </summary>
    [Fact(Timeout = TestTimeouts.ExtendedHarness)]
    public async Task EndToEnd_ClientReconnectsWithinTheWindow_KeepsItsIdentityAndGroups()
    {
        var listener = new TcpTransportListener(new IPEndPoint(IPAddress.Loopback, 0));
        await using var hub = new MeshHub(
            new Mock<ILogger<MeshHub>>().Object, listener, sessionResumptionWindow: TimeSpan.FromMinutes(5));
        await hub.StartAsync(TestContext.Current.CancellationToken);
        int port = ((IPEndPoint)listener.LocalEndPoint!).Port;

        await using var bob = CreateClient();
        await using var alice = CreateClient();

        await bob.ConnectAsync(await TcpTransport.ConnectAsync("127.0.0.1", port, TestContext.Current.CancellationToken), "Bob", cancellationToken: TestContext.Current.CancellationToken);
        await alice.ConnectAsync(await TcpTransport.ConnectAsync("127.0.0.1", port, TestContext.Current.CancellationToken), "Alice", cancellationToken: TestContext.Current.CancellationToken);
        await alice.JoinGroupAsync("news", TestContext.Current.CancellationToken);
        await bob.JoinGroupAsync("news", TestContext.Current.CancellationToken);

        // The id Bob would have cached, and which must survive the reconnect.
        Guid aliceIdBeforeDrop = alice.Id;

        await alice.DisconnectAsync(TestContext.Current.CancellationToken);
        while (hub.IsClientRegistered(aliceIdBeforeDrop))
        {
            await Task.Yield();
        }

        await alice.ConnectAsync(await TcpTransport.ConnectAsync("127.0.0.1", port, TestContext.Current.CancellationToken), "Alice", cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(alice.SessionResumed);
        Assert.Equal(aliceIdBeforeDrop, alice.Id);

        // Bob's cached id still delivers.
        var directTcs = new TaskCompletionSource<MessageReceivedEventArgs>();
        alice.MessageReceived += (_, e) => directTcs.TrySetResult(e);
        await bob.SendAsync(aliceIdBeforeDrop, Encoding.UTF8.GetBytes("still you"), TestContext.Current.CancellationToken);

        MessageReceivedEventArgs direct = await directTcs.Task.WaitAsync(WaitTimeout, TestContext.Current.CancellationToken);
        Assert.Equal(bob.Id, direct.SenderId);
        Assert.Equal("still you", Encoding.UTF8.GetString(direct.Data.Span));

        // And the membership came back with the identity: Alice never re-joined "news" on this
        // connection, and her own JoinedGroups was reset by the disconnect.
        var groupTcs = new TaskCompletionSource<GroupMessageReceivedEventArgs>();
        alice.GroupMessageReceived += (_, e) => groupTcs.TrySetResult(e);
        await bob.SendToGroupAsync("news", Encoding.UTF8.GetBytes("group news"), TestContext.Current.CancellationToken);

        GroupMessageReceivedEventArgs group = await groupTcs.Task.WaitAsync(WaitTimeout, TestContext.Current.CancellationToken);
        Assert.Equal("news", group.GroupName);
        Assert.Equal("group news", Encoding.UTF8.GetString(group.Data.Span));
    }

    /// <summary>
    /// The largest body a broadcast can carry is delivered intact.
    /// </summary>
    /// <remarks>
    /// A broadcast's delivery frame is <c>[type][senderId(16)][body]</c>, so the largest body that fits
    /// in a 1 MiB frame is seventeen bytes short of it. The pair of tests brackets the boundary: this
    /// one proves the limit is not enforced a byte early, and the next proves what happens past it.
    /// </remarks>
    [Fact(Timeout = 30000)]
    public async Task EndToEnd_BroadcastAtTheLargestDeliverableSize_IsDelivered()
    {
        var listener = new TcpTransportListener(new IPEndPoint(IPAddress.Loopback, 0));
        await using var hub = CreateHub(listener);
        await hub.StartAsync(TestContext.Current.CancellationToken);
        int port = ((IPEndPoint)listener.LocalEndPoint!).Port;

        await using var alice = CreateClient();
        await using var bob = CreateClient();

        await bob.ConnectAsync(await TcpTransport.ConnectAsync("127.0.0.1", port, TestContext.Current.CancellationToken), "Bob", cancellationToken: TestContext.Current.CancellationToken);
        await alice.ConnectAsync(await TcpTransport.ConnectAsync("127.0.0.1", port, TestContext.Current.CancellationToken), "Alice", cancellationToken: TestContext.Current.CancellationToken);

        var receivedTcs = new TaskCompletionSource<MessageReceivedEventArgs>();
        bob.MessageReceived += (_, e) => receivedTcs.TrySetResult(e);

        var payload = new byte[(1024 * 1024) - 17];
        payload[^1] = 42;

        await alice.BroadcastAsync(payload, TestContext.Current.CancellationToken);

        MessageReceivedEventArgs received = await receivedTcs.Task.WaitAsync(WaitTimeout, TestContext.Current.CancellationToken);

        Assert.Equal(payload.Length, received.Data.Length);
        Assert.Equal(42, received.Data.Span[^1]);
        Assert.True(bob.IsConnected);
    }

    /// <summary>
    /// A broadcast whose delivery frame would exceed the cap is dropped, and every other client stays
    /// connected.
    /// </summary>
    /// <remarks>
    /// The defect this pins: a fan-out frame is sixteen bytes larger than the inbound frame that
    /// produced it, so a body the sending client's own validation accepted built a frame the recipients'
    /// transports refused. That refusal was treated as a transport fault and cancelled each recipient's
    /// token — one client's single broadcast disconnected every other client on the hub, with no
    /// exception raised to the sender.
    /// <para>
    /// The second, ordinary broadcast is the barrier: it can only arrive if the recipients survived the
    /// first, so the test does not depend on a sleep. That the recipient receives exactly one message is
    /// what proves the oversize one was dropped rather than delivered.
    /// </para>
    /// </remarks>
    [Fact(Timeout = 30000)]
    public async Task EndToEnd_BroadcastTooLargeToDeliver_IsDroppedWithoutDisconnectingRecipients()
    {
        var listener = new TcpTransportListener(new IPEndPoint(IPAddress.Loopback, 0));
        await using var hub = CreateHub(listener);
        await hub.StartAsync(TestContext.Current.CancellationToken);
        int port = ((IPEndPoint)listener.LocalEndPoint!).Port;

        await using var alice = CreateClient();
        await using var bob = CreateClient();
        await using var carol = CreateClient();

        await bob.ConnectAsync(await TcpTransport.ConnectAsync("127.0.0.1", port, TestContext.Current.CancellationToken), "Bob", cancellationToken: TestContext.Current.CancellationToken);
        await carol.ConnectAsync(await TcpTransport.ConnectAsync("127.0.0.1", port, TestContext.Current.CancellationToken), "Carol", cancellationToken: TestContext.Current.CancellationToken);
        await alice.ConnectAsync(await TcpTransport.ConnectAsync("127.0.0.1", port, TestContext.Current.CancellationToken), "Alice", cancellationToken: TestContext.Current.CancellationToken);

        var bobMessages = new List<int>();
        var bobSawSecond = new TaskCompletionSource();
        bob.MessageReceived += (_, e) =>
        {
            lock (bobMessages)
            {
                bobMessages.Add(e.Data.Length);
            }

            if (e.Data.Length == 3)
            {
                bobSawSecond.TrySetResult();
            }
        };

        // One byte past what a delivery frame can carry, and sixteen inside what the sending client
        // itself accepts.
        await alice.BroadcastAsync(new byte[(1024 * 1024) - 16], TestContext.Current.CancellationToken);

        await alice.BroadcastAsync(new byte[] { 1, 2, 3 }, TestContext.Current.CancellationToken);
        await bobSawSecond.Task.WaitAsync(WaitTimeout, TestContext.Current.CancellationToken);

        Assert.True(bob.IsConnected);
        Assert.True(carol.IsConnected);
        Assert.True(alice.IsConnected);
        Assert.Equal(3, hub.ConnectedClientCount);

        lock (bobMessages)
        {
            Assert.Equal([3], bobMessages);
        }
    }

    /// <summary>
    /// The same holds for a group send, which grows by the same sixteen bytes.
    /// </summary>
    [Fact(Timeout = 30000)]
    public async Task EndToEnd_GroupMessageTooLargeToDeliver_IsDroppedWithoutDisconnectingMembers()
    {
        var listener = new TcpTransportListener(new IPEndPoint(IPAddress.Loopback, 0));
        await using var hub = CreateHub(listener);
        await hub.StartAsync(TestContext.Current.CancellationToken);
        int port = ((IPEndPoint)listener.LocalEndPoint!).Port;

        await using var alice = CreateClient();
        await using var bob = CreateClient();

        await bob.ConnectAsync(await TcpTransport.ConnectAsync("127.0.0.1", port, TestContext.Current.CancellationToken), "Bob", cancellationToken: TestContext.Current.CancellationToken);
        await alice.ConnectAsync(await TcpTransport.ConnectAsync("127.0.0.1", port, TestContext.Current.CancellationToken), "Alice", cancellationToken: TestContext.Current.CancellationToken);

        await bob.JoinGroupAsync("news", TestContext.Current.CancellationToken);
        await alice.JoinGroupAsync("news", TestContext.Current.CancellationToken);
        await bob.GetClientIdByNameAsync("Alice", TestContext.Current.CancellationToken); // barrier: Bob's join is applied

        var bobMessages = new List<int>();
        var bobSawSecond = new TaskCompletionSource();
        bob.GroupMessageReceived += (_, e) =>
        {
            lock (bobMessages)
            {
                bobMessages.Add(e.Data.Length);
            }

            if (e.Data.Length == 3)
            {
                bobSawSecond.TrySetResult();
            }
        };

        await alice.SendToGroupAsync("news", new byte[(1024 * 1024) - 16], TestContext.Current.CancellationToken);

        await alice.SendToGroupAsync("news", new byte[] { 1, 2, 3 }, TestContext.Current.CancellationToken);
        await bobSawSecond.Task.WaitAsync(WaitTimeout, TestContext.Current.CancellationToken);

        Assert.True(bob.IsConnected);
        Assert.Equal(2, hub.ConnectedClientCount);

        lock (bobMessages)
        {
            Assert.Equal([3], bobMessages);
        }
    }
}
