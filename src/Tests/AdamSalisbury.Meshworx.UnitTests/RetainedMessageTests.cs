using System.Text;
using AdamSalisbury.Meshworx.Messages;
using AdamSalisbury.Meshworx.Transport.InMemory;
using Microsoft.Extensions.Logging;
using Moq;

namespace AdamSalisbury.Meshworx.UnitTests;

/// <summary>
/// End-to-end tests for retained (last-value) group and topic messages (issue #42): a client that joins
/// a group, or subscribes to a topic, after a retained send receives it immediately, exactly as though it
/// had arrived the moment membership or subscription took effect.
/// </summary>
public sealed class RetainedMessageTests
{
    private static readonly TimeSpan WaitTimeout = TestTimeouts.Wait;

    private static MeshClient CreateClient()
    {
        return new MeshClient(new Mock<ILogger<MeshClient>>().Object);
    }

    /// <summary>
    /// A group member sends a retained message before anyone else has joined; a client that joins the
    /// group afterwards receives it immediately, without any further send.
    /// </summary>
    [Fact(Timeout = 10000)]
    public async Task EndToEnd_RetainedGroupMessage_IsReplayedToLateJoiner()
    {
        var listener = new InMemoryTransportListener();
        await using var hub = new MeshHub(new Mock<ILogger<MeshHub>>().Object, listener);
        await hub.StartAsync(TestContext.Current.CancellationToken);

        await using var sender = CreateClient();
        await sender.ConnectAsync(listener.Connect(), "Sender", cancellationToken: TestContext.Current.CancellationToken);
        await sender.JoinGroupAsync("team", TestContext.Current.CancellationToken);

        byte[] payload = Encoding.UTF8.GetBytes("last known status");
        await sender.SendToGroupAsync("team", payload, retain: true, cancellationToken: TestContext.Current.CancellationToken);

        // Barrier: the hub processes the sender's own frames in order, so a lookup round trip on the
        // same connection proves the retained send has already been applied before the joiner connects.
        await sender.GetClientIdByNameAsync("Sender", TestContext.Current.CancellationToken);

        await using var joiner = CreateClient();
        await joiner.ConnectAsync(listener.Connect(), "Joiner", cancellationToken: TestContext.Current.CancellationToken);

        var receivedTcs = new TaskCompletionSource<GroupMessageReceivedEventArgs>();
        joiner.GroupMessageReceived += (_, e) => receivedTcs.TrySetResult(e);

        await joiner.JoinGroupAsync("team", TestContext.Current.CancellationToken);

        GroupMessageReceivedEventArgs received = await receivedTcs.Task.WaitAsync(WaitTimeout, TestContext.Current.CancellationToken);
        Assert.Equal(sender.Id, received.SenderId);
        Assert.Equal("team", received.GroupName);
        Assert.Equal(payload, received.Data.ToArray());
        Assert.Equal("1", received.Headers[RetainHeaderKeys.Retain]);

        await hub.StopAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// A retained group send with an empty body clears the group's retained value: a client joining
    /// afterwards receives nothing replayed.
    /// </summary>
    [Fact(Timeout = 10000)]
    public async Task EndToEnd_EmptyRetainedGroupMessage_ClearsRetainedValue()
    {
        var listener = new InMemoryTransportListener();
        await using var hub = new MeshHub(new Mock<ILogger<MeshHub>>().Object, listener);
        await hub.StartAsync(TestContext.Current.CancellationToken);

        await using var sender = CreateClient();
        await sender.ConnectAsync(listener.Connect(), "Sender", cancellationToken: TestContext.Current.CancellationToken);
        await sender.JoinGroupAsync("team", TestContext.Current.CancellationToken);

        await sender.SendToGroupAsync("team", Encoding.UTF8.GetBytes("status"), retain: true, cancellationToken: TestContext.Current.CancellationToken);
        await sender.SendToGroupAsync("team", ReadOnlyMemory<byte>.Empty, retain: true, cancellationToken: TestContext.Current.CancellationToken);
        await sender.GetClientIdByNameAsync("Sender", TestContext.Current.CancellationToken); // barrier

        await using var joiner = CreateClient();
        await joiner.ConnectAsync(listener.Connect(), "Joiner", cancellationToken: TestContext.Current.CancellationToken);

        var receivedTcs = new TaskCompletionSource<GroupMessageReceivedEventArgs>();
        joiner.GroupMessageReceived += (_, e) => receivedTcs.TrySetResult(e);

        await joiner.JoinGroupAsync("team", TestContext.Current.CancellationToken);
        await joiner.GetClientIdByNameAsync("Sender", TestContext.Current.CancellationToken); // barrier: join applied

        // Prove the group is still healthy and nothing was replayed: a fresh live send still arrives.
        await sender.SendToGroupAsync("team", Encoding.UTF8.GetBytes("live"), retain: false, cancellationToken: TestContext.Current.CancellationToken);
        GroupMessageReceivedEventArgs received = await receivedTcs.Task.WaitAsync(WaitTimeout, TestContext.Current.CancellationToken);
        Assert.Equal("live", Encoding.UTF8.GetString(received.Data.Span));

        await hub.StopAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// A later retained group send replaces the earlier retained value rather than accumulating: a
    /// joiner sees only the most recent one.
    /// </summary>
    [Fact(Timeout = 10000)]
    public async Task EndToEnd_LaterRetainedGroupMessage_ReplacesEarlierOne()
    {
        var listener = new InMemoryTransportListener();
        await using var hub = new MeshHub(new Mock<ILogger<MeshHub>>().Object, listener);
        await hub.StartAsync(TestContext.Current.CancellationToken);

        await using var sender = CreateClient();
        await sender.ConnectAsync(listener.Connect(), "Sender", cancellationToken: TestContext.Current.CancellationToken);
        await sender.JoinGroupAsync("team", TestContext.Current.CancellationToken);

        await sender.SendToGroupAsync("team", Encoding.UTF8.GetBytes("first"), retain: true, cancellationToken: TestContext.Current.CancellationToken);
        await sender.SendToGroupAsync("team", Encoding.UTF8.GetBytes("second"), retain: true, cancellationToken: TestContext.Current.CancellationToken);
        await sender.GetClientIdByNameAsync("Sender", TestContext.Current.CancellationToken); // barrier

        await using var joiner = CreateClient();
        await joiner.ConnectAsync(listener.Connect(), "Joiner", cancellationToken: TestContext.Current.CancellationToken);

        var receivedTcs = new TaskCompletionSource<GroupMessageReceivedEventArgs>();
        joiner.GroupMessageReceived += (_, e) => receivedTcs.TrySetResult(e);

        await joiner.JoinGroupAsync("team", TestContext.Current.CancellationToken);

        GroupMessageReceivedEventArgs received = await receivedTcs.Task.WaitAsync(WaitTimeout, TestContext.Current.CancellationToken);
        Assert.Equal("second", Encoding.UTF8.GetString(received.Data.Span));

        await hub.StopAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// A publish retained on a topic before anyone has subscribed is replayed to a client that
    /// subscribes to a matching wildcard pattern afterwards.
    /// </summary>
    [Fact(Timeout = 10000)]
    public async Task EndToEnd_RetainedTopicMessage_IsReplayedToLateSubscriberViaWildcard()
    {
        var listener = new InMemoryTransportListener();
        await using var hub = new MeshHub(new Mock<ILogger<MeshHub>>().Object, listener);
        await hub.StartAsync(TestContext.Current.CancellationToken);

        await using var publisher = CreateClient();
        await publisher.ConnectAsync(listener.Connect(), "Publisher", cancellationToken: TestContext.Current.CancellationToken);

        byte[] payload = Encoding.UTF8.GetBytes("order 42");
        await publisher.PublishAsync("orders.eu.created", payload, retain: true, cancellationToken: TestContext.Current.CancellationToken);
        await publisher.GetClientIdByNameAsync("Publisher", TestContext.Current.CancellationToken); // barrier

        await using var subscriber = CreateClient();
        await subscriber.ConnectAsync(listener.Connect(), "Subscriber", cancellationToken: TestContext.Current.CancellationToken);

        var receivedTcs = new TaskCompletionSource<TopicMessageReceivedEventArgs>();
        subscriber.TopicMessageReceived += (_, e) => receivedTcs.TrySetResult(e);

        await subscriber.SubscribeAsync("orders.+.created", TestContext.Current.CancellationToken);

        TopicMessageReceivedEventArgs received = await receivedTcs.Task.WaitAsync(WaitTimeout, TestContext.Current.CancellationToken);
        Assert.Equal(publisher.Id, received.SenderId);
        Assert.Equal("orders.eu.created", received.Topic);
        Assert.Equal(payload, received.Data.ToArray());
        Assert.Equal("1", received.Headers[RetainHeaderKeys.Retain]);

        await hub.StopAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// Subscribing to a pattern replays every retained topic it matches, not just one — a single
    /// subscription can pick up several independently retained topics at once.
    /// </summary>
    [Fact(Timeout = 10000)]
    public async Task EndToEnd_SubscribePattern_ReplaysEveryMatchingRetainedTopic()
    {
        var listener = new InMemoryTransportListener();
        await using var hub = new MeshHub(new Mock<ILogger<MeshHub>>().Object, listener);
        await hub.StartAsync(TestContext.Current.CancellationToken);

        await using var publisher = CreateClient();
        await publisher.ConnectAsync(listener.Connect(), "Publisher", cancellationToken: TestContext.Current.CancellationToken);

        await publisher.PublishAsync("orders.eu.created", Encoding.UTF8.GetBytes("eu"), retain: true, cancellationToken: TestContext.Current.CancellationToken);
        await publisher.PublishAsync("orders.us.created", Encoding.UTF8.GetBytes("us"), retain: true, cancellationToken: TestContext.Current.CancellationToken);
        await publisher.GetClientIdByNameAsync("Publisher", TestContext.Current.CancellationToken); // barrier

        await using var subscriber = CreateClient();
        await subscriber.ConnectAsync(listener.Connect(), "Subscriber", cancellationToken: TestContext.Current.CancellationToken);

        var received = new List<string>();
        var bothReceivedTcs = new TaskCompletionSource();
        subscriber.TopicMessageReceived += (_, e) =>
        {
            lock (received)
            {
                received.Add(Encoding.UTF8.GetString(e.Data.Span));
                if (received.Count == 2)
                {
                    bothReceivedTcs.TrySetResult();
                }
            }
        };

        await subscriber.SubscribeAsync("orders.#", TestContext.Current.CancellationToken);

        await bothReceivedTcs.Task.WaitAsync(WaitTimeout, TestContext.Current.CancellationToken);
        Assert.Contains("eu", received);
        Assert.Contains("us", received);

        await hub.StopAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// A retained publish with an empty body clears the topic's retained value: a client subscribing
    /// afterwards receives nothing replayed for it.
    /// </summary>
    [Fact(Timeout = 10000)]
    public async Task EndToEnd_EmptyRetainedTopicMessage_ClearsRetainedValue()
    {
        var listener = new InMemoryTransportListener();
        await using var hub = new MeshHub(new Mock<ILogger<MeshHub>>().Object, listener);
        await hub.StartAsync(TestContext.Current.CancellationToken);

        await using var publisher = CreateClient();
        await publisher.ConnectAsync(listener.Connect(), "Publisher", cancellationToken: TestContext.Current.CancellationToken);

        await publisher.PublishAsync("orders.eu.created", Encoding.UTF8.GetBytes("eu"), retain: true, cancellationToken: TestContext.Current.CancellationToken);
        await publisher.PublishAsync("orders.eu.created", ReadOnlyMemory<byte>.Empty, retain: true, cancellationToken: TestContext.Current.CancellationToken);
        await publisher.GetClientIdByNameAsync("Publisher", TestContext.Current.CancellationToken); // barrier

        await using var subscriber = CreateClient();
        await subscriber.ConnectAsync(listener.Connect(), "Subscriber", cancellationToken: TestContext.Current.CancellationToken);

        var receivedTcs = new TaskCompletionSource<TopicMessageReceivedEventArgs>();
        subscriber.TopicMessageReceived += (_, e) => receivedTcs.TrySetResult(e);

        await subscriber.SubscribeAsync("orders.eu.created", TestContext.Current.CancellationToken);
        await subscriber.GetClientIdByNameAsync("Publisher", TestContext.Current.CancellationToken); // barrier: subscription applied

        // Prove nothing was replayed and the subscription is still healthy: a fresh live publish arrives.
        await publisher.PublishAsync("orders.eu.created", Encoding.UTF8.GetBytes("live"), TestContext.Current.CancellationToken);
        TopicMessageReceivedEventArgs received = await receivedTcs.Task.WaitAsync(WaitTimeout, TestContext.Current.CancellationToken);
        Assert.Equal("live", Encoding.UTF8.GetString(received.Data.Span));

        await hub.StopAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// A retained body over <see cref="Protocol.MaxRetainedMessageBytes"/> is refused rather than stored,
    /// but the live fan-out to already-connected members still happens — only the retention itself is
    /// dropped.
    /// </summary>
    [Fact(Timeout = 10000)]
    public async Task EndToEnd_OversizeRetainedGroupMessage_IsNotStoredButStillFansOutLive()
    {
        var listener = new InMemoryTransportListener();
        await using var hub = new MeshHub(new Mock<ILogger<MeshHub>>().Object, listener);
        await hub.StartAsync(TestContext.Current.CancellationToken);

        await using var sender = CreateClient();
        await using var member = CreateClient();

        await sender.ConnectAsync(listener.Connect(), "Sender", cancellationToken: TestContext.Current.CancellationToken);
        await member.ConnectAsync(listener.Connect(), "Member", cancellationToken: TestContext.Current.CancellationToken);

        await member.JoinGroupAsync("team", TestContext.Current.CancellationToken);
        await member.GetClientIdByNameAsync("Sender", TestContext.Current.CancellationToken); // barrier
        await sender.JoinGroupAsync("team", TestContext.Current.CancellationToken);

        var receivedTcs = new TaskCompletionSource<GroupMessageReceivedEventArgs>();
        member.GroupMessageReceived += (_, e) => receivedTcs.TrySetResult(e);

        byte[] oversizePayload = new byte[Protocol.MaxRetainedMessageBytes + 1];
        await sender.SendToGroupAsync("team", oversizePayload, retain: true, cancellationToken: TestContext.Current.CancellationToken);

        GroupMessageReceivedEventArgs received = await receivedTcs.Task.WaitAsync(WaitTimeout, TestContext.Current.CancellationToken);
        Assert.Equal(oversizePayload.Length, received.Data.Length);

        // Confirm nothing was retained: a late joiner receives no replay, proven by a live send arriving
        // as the very next group message it sees.
        await using var joiner = CreateClient();
        await joiner.ConnectAsync(listener.Connect(), "Joiner", cancellationToken: TestContext.Current.CancellationToken);

        var joinerReceivedTcs = new TaskCompletionSource<GroupMessageReceivedEventArgs>();
        joiner.GroupMessageReceived += (_, e) => joinerReceivedTcs.TrySetResult(e);

        await joiner.JoinGroupAsync("team", TestContext.Current.CancellationToken);
        await joiner.GetClientIdByNameAsync("Sender", TestContext.Current.CancellationToken); // barrier: join applied, no replay arrived

        Assert.False(joinerReceivedTcs.Task.IsCompleted, "An oversize retained message was replayed.");

        await sender.SendToGroupAsync("team", Encoding.UTF8.GetBytes("live"), TestContext.Current.CancellationToken);
        GroupMessageReceivedEventArgs joinerReceived = await joinerReceivedTcs.Task.WaitAsync(WaitTimeout, TestContext.Current.CancellationToken);
        Assert.Equal("live", Encoding.UTF8.GetString(joinerReceived.Data.Span));

        await hub.StopAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// A single subscribe matching several retained topics at once is bounded by the same fan-out
    /// delivery-volume budget an equivalent live publish would be — a wildcard pattern cannot force the
    /// hub into unlimited replay just because it originates from one small inbound frame.
    /// </summary>
    [Fact(Timeout = 10000)]
    public async Task EndToEnd_SubscribeMatchingManyRetainedTopics_IsBoundedByDeliveryVolumeBudget()
    {
        var listener = new InMemoryTransportListener();
        await using var hub = new MeshHub(
            new Mock<ILogger<MeshHub>>().Object,
            listener,
            maxFanOutMessagesPerSecond: 100,
            maxFanOutDeliveriesPerSecond: 3);
        await hub.StartAsync(TestContext.Current.CancellationToken);

        await using var publisher = CreateClient();
        await publisher.ConnectAsync(listener.Connect(), "Publisher", cancellationToken: TestContext.Current.CancellationToken);

        // Five retained topics, all matching the wildcard pattern the subscriber below uses. Published
        // before anyone subscribes, so none of this spends the publisher's own delivery-volume budget —
        // that budget is only charged for an actual recipient, and there are none yet.
        for (int i = 0; i < 5; i++)
        {
            await publisher.PublishAsync($"orders.region{i}.created", Encoding.UTF8.GetBytes($"order {i}"), retain: true, cancellationToken: TestContext.Current.CancellationToken);
        }

        await publisher.GetClientIdByNameAsync("Publisher", TestContext.Current.CancellationToken); // barrier: all five retained

        await using var subscriber = CreateClient();
        await subscriber.ConnectAsync(listener.Connect(), "Subscriber", cancellationToken: TestContext.Current.CancellationToken);

        var received = new List<string>();
        subscriber.TopicMessageReceived += (_, e) =>
        {
            lock (received)
            {
                received.Add(e.Topic);
            }
        };

        var barrierTcs = new TaskCompletionSource<MessageReceivedEventArgs>();
        subscriber.MessageReceived += (_, e) => barrierTcs.TrySetResult(e);

        await subscriber.SubscribeAsync("orders.#", TestContext.Current.CancellationToken);
        // Replay runs synchronously within the hub's own handling of the subscribe frame, on the
        // subscriber's own connection, so a round trip on that same connection guarantees replay —
        // whatever the budget allowed of it — has already been queued by the time this returns. Queued,
        // not delivered: the lookup reply is written straight to the transport, while replayed frames
        // wait in the subscriber's outbound queue for its send loop, so the reply can overtake them.
        await subscriber.GetClientIdByNameAsync("Publisher", TestContext.Current.CancellationToken);

        // Barrier on the delivery side: a direct message is queued on the same normal-priority lane as
        // the replay, after it, and that lane drains in order — so once it arrives, every replayed frame
        // the budget admitted has arrived too, and the count below is final rather than a snapshot.
        await publisher.SendAsync(subscriber.Id, Encoding.UTF8.GetBytes("barrier"), TestContext.Current.CancellationToken);
        await barrierTcs.Task.WaitAsync(WaitTimeout, TestContext.Current.CancellationToken);

        lock (received)
        {
            // A budget of 3 admits exactly three of the five matching retained topics; the rest are
            // dropped rather than built and enqueued regardless.
            Assert.Equal(3, received.Count);
        }

        await hub.StopAsync(TestContext.Current.CancellationToken);
    }
}
