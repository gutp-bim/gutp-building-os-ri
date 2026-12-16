using System.Text;
using BuildingOs.ApiServer.Protos;
using BuildingOs.ApiServer.Services;
using BuildingOS.Shared.Domain.PointControl;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NATS.Client.Core;
using System.Threading.Channels;

namespace BuildingOS.ApiServer.Test;

public class NatsControlResultBusTest
{
    [Fact]
    public async Task PrepareAsync_WaitsForNatsPingFence()
    {
        var messages = Channel.CreateUnbounded<NatsMsg<byte[]>>();
        var subscription = new Mock<INatsSub<byte[]>>();
        subscription.SetupGet(s => s.Msgs).Returns(messages.Reader);
        subscription.Setup(s => s.UnsubscribeAsync()).Returns(ValueTask.CompletedTask);

        var pingCompleted = new TaskCompletionSource<TimeSpan>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var nats = new Mock<INatsConnection>();
        nats.Setup(n => n.SubscribeCoreAsync<byte[]>(
                It.IsAny<string>(), null, null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(subscription.Object);
        nats.Setup(n => n.PingAsync(It.IsAny<CancellationToken>()))
            .Returns(() => new ValueTask<TimeSpan>(pingCompleted.Task));

        await using var bus = new NatsControlResultBus(
            nats.Object,
            NullLogger<NatsControlResultBus>.Instance,
            TimeSpan.FromMinutes(1));

        var prepareTask = bus.PrepareAsync("control-1", CancellationToken.None);
        await Task.Yield();

        Assert.False(prepareTask.IsCompleted);
        pingCompleted.SetResult(TimeSpan.Zero);
        await prepareTask;
    }

    [Fact]
    public async Task PreparedResultSubscription_Expires_WhenNoGrpcWaiterSubscribes()
    {
        var messages = Channel.CreateUnbounded<NatsMsg<byte[]>>();
        var unsubscribed = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var subscription = new Mock<INatsSub<byte[]>>();
        subscription.SetupGet(s => s.Msgs).Returns(messages.Reader);
        subscription.Setup(s => s.UnsubscribeAsync())
            .Callback(() => unsubscribed.TrySetResult())
            .Returns(ValueTask.CompletedTask);

        // #637: the bus also subscribes to the feedback subject; that subscription is released too.
        var feedback = new Mock<INatsSub<byte[]>>();
        feedback.SetupGet(s => s.Msgs).Returns(Channel.CreateUnbounded<NatsMsg<byte[]>>().Reader);
        feedback.Setup(s => s.UnsubscribeAsync()).Returns(ValueTask.CompletedTask);

        var nats = new Mock<INatsConnection>();
        nats.Setup(n => n.SubscribeCoreAsync<byte[]>(
                "building-os.control.result.control-1", null, null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(subscription.Object);
        nats.Setup(n => n.SubscribeCoreAsync<byte[]>(
                "building-os.control.feedback.control-1", null, null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(feedback.Object);
        nats.Setup(n => n.PingAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(TimeSpan.Zero);

        await using var bus = new NatsControlResultBus(
            nats.Object,
            NullLogger<NatsControlResultBus>.Instance,
            TimeSpan.FromMilliseconds(20));

        await bus.PrepareAsync("control-1", CancellationToken.None);
        await unsubscribed.Task.WaitAsync(TimeSpan.FromSeconds(1));
        subscription.Verify(s => s.UnsubscribeAsync(), Times.Once);
        feedback.Verify(s => s.UnsubscribeAsync(), Times.Once);
    }

    // ---- #693: a WaitForResult called again is sent the same events ----

    /// <summary>The two subjects of one control as channels the test publishes into, plus unsubscribe counts.</summary>
    private sealed class FakeNats
    {
        public Mock<INatsConnection> Connection { get; } = new();
        public Channel<NatsMsg<byte[]>> Results { get; private set; } = Channel.CreateUnbounded<NatsMsg<byte[]>>();
        public Channel<NatsMsg<byte[]>> Feedback { get; private set; } = Channel.CreateUnbounded<NatsMsg<byte[]>>();
        public int Subscriptions;
        public int Unsubscribed;

        public FakeNats(string controlId)
        {
            Connection.Setup(n => n.SubscribeCoreAsync<byte[]>(
                    $"building-os.control.result.{controlId}", null, null, null, It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => Sub(Results.Reader));
            Connection.Setup(n => n.SubscribeCoreAsync<byte[]>(
                    $"building-os.control.feedback.{controlId}", null, null, null, It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => Sub(Feedback.Reader));
            Connection.Setup(n => n.PingAsync(It.IsAny<CancellationToken>())).ReturnsAsync(TimeSpan.Zero);
        }

        private INatsSub<byte[]> Sub(ChannelReader<NatsMsg<byte[]>> reader)
        {
            Interlocked.Increment(ref Subscriptions);
            var sub = new Mock<INatsSub<byte[]>>();
            sub.SetupGet(s => s.Msgs).Returns(reader);
            sub.Setup(s => s.UnsubscribeAsync())
                .Callback(() => Interlocked.Increment(ref Unsubscribed))
                .Returns(ValueTask.CompletedTask);
            return sub.Object;
        }

        public void PublishResult(bool success) => Results.Writer.TryWrite(Msg($"{{\"success\":{(success ? "true" : "false")},\"response\":\"ok\"}}"));

        public void PublishFeedback(string status, string? value) =>
            Feedback.Writer.TryWrite(Msg($"{{\"status\":\"{status}\",\"value\":{(value is null ? "null" : $"\"{value}\"")}}}"));

        private static NatsMsg<byte[]> Msg(string json) => new("s", null, 0, null, Encoding.UTF8.GetBytes(json), null);
    }

    private sealed class FakeLookup(params ControlOutcomeSnapshot?[] answers) : IControlOutcomeLookup
    {
        public int Calls;

        public Task<ControlOutcomeSnapshot?> FindAsync(string controlId, CancellationToken cancellationToken)
        {
            var i = Interlocked.Increment(ref Calls) - 1;
            return Task.FromResult(answers.Length == 0 ? null : answers[Math.Min(i, answers.Length - 1)]);
        }
    }

    private static NatsControlResultBus Bus(FakeNats nats, IControlOutcomeLookup? lookup = null) =>
        new(nats.Connection.Object, NullLogger<NatsControlResultBus>.Instance, TimeSpan.FromMinutes(1),
            lookup, [TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10)]);

    private static async Task<List<ControlResult>> ReadAllAsync(ChannelReader<ControlResultEvent> reader)
    {
        var results = new List<ControlResult>();
        await foreach (var evt in reader.ReadAllAsync().WithCancellation(new CancellationTokenSource(TimeSpan.FromSeconds(5)).Token))
            results.Add(evt.Result);
        return results;
    }

    private static ControlResultEvent Event(ControlResult result, string feedbackValue = "") =>
        new() { ControlId = "c1", Result = result, FeedbackValue = feedbackValue };

    [Fact]
    public async Task Prepared_ACallAfterTheFirstWaiterLeft_IsSentTheSuccessAndThenTheConfirmation()
    {
        // The reported case: the client's first call ends right after SUCCESS (its own deadline); the confirmation is
        // decided later. Calling again must still deliver it — and the SUCCESS before it.
        var nats = new FakeNats("c1");
        await using var bus = Bus(nats);
        await bus.PrepareAsync("c1", CancellationToken.None);

        var first = await bus.SubscribeAsync("c1", CancellationToken.None);
        nats.PublishResult(success: true);
        Assert.Equal(ControlResult.Success, (await first.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5))).Result);
        await bus.LeaveAsync("c1", first);

        nats.PublishFeedback("matched", "3");
        var again = await bus.SubscribeAsync("c1", CancellationToken.None);

        Assert.Equal([ControlResult.Success, ControlResult.FeedbackMatched], await ReadAllAsync(again));
    }

    [Fact]
    public async Task Prepared_TheLastWaiterLeaving_KeepsTheSubscriptionsUntilTheOutcomeIsComplete()
    {
        var nats = new FakeNats("c1");
        await using var bus = Bus(nats);
        await bus.PrepareAsync("c1", CancellationToken.None);

        var reader = await bus.SubscribeAsync("c1", CancellationToken.None);
        await bus.LeaveAsync("c1", reader);

        Assert.Equal(0, nats.Unsubscribed);
    }

    [Fact]
    public async Task AConfirmationReadBeforeTheSuccess_IsHeldAndSentAfterIt()
    {
        var nats = new FakeNats("c1");
        await using var bus = Bus(nats);
        await bus.PrepareAsync("c1", CancellationToken.None);

        nats.PublishFeedback("timeout", null);
        await Task.Delay(50);
        nats.PublishResult(success: true);

        var reader = await bus.SubscribeAsync("c1", CancellationToken.None);
        Assert.Equal([ControlResult.Success, ControlResult.FeedbackTimeout], await ReadAllAsync(reader));
    }

    [Fact]
    public async Task AFailure_IsFinal_AndReleasesTheSubscriptions()
    {
        var nats = new FakeNats("c1");
        await using var bus = Bus(nats);
        await bus.PrepareAsync("c1", CancellationToken.None);
        var reader = await bus.SubscribeAsync("c1", CancellationToken.None);

        nats.PublishResult(success: false);

        Assert.Equal([ControlResult.Failed], await ReadAllAsync(reader));
        await WaitUntil(() => nats.Unsubscribed == 2);
    }

    [Fact]
    public async Task NotPrepared_WhatTheAuditDecided_IsSent_AndTheStateIsReleasedWhenTheWaiterLeaves()
    {
        // Another replica served the POST (or this one's copy expired): the outcome comes from the audit.
        var nats = new FakeNats("c1");
        var lookup = new FakeLookup(new ControlOutcomeSnapshot(
            Event(ControlResult.Success), Event(ControlResult.FeedbackMismatch, "21")));
        await using var bus = Bus(nats, lookup);

        var reader = await bus.SubscribeAsync("c1", CancellationToken.None);
        Assert.Equal([ControlResult.Success, ControlResult.FeedbackMismatch], await ReadAllAsync(reader));

        await bus.LeaveAsync("c1", reader);
        await WaitUntil(() => nats.Unsubscribed == 2);

        // A later call reads the audit again rather than finding a stale copy.
        var again = await bus.SubscribeAsync("c1", CancellationToken.None);
        Assert.Equal([ControlResult.Success, ControlResult.FeedbackMismatch], await ReadAllAsync(again));
        Assert.True(lookup.Calls >= 2);
    }

    [Fact]
    public async Task NotPrepared_ASuccessInTheAudit_IsFollowedByTheConfirmationFromTheSubject()
    {
        var nats = new FakeNats("c1");
        await using var bus = Bus(nats, new FakeLookup(new ControlOutcomeSnapshot(Event(ControlResult.Success), null)));

        var reader = await bus.SubscribeAsync("c1", CancellationToken.None);
        Assert.Equal(ControlResult.Success, (await reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5))).Result);

        nats.PublishFeedback("unavailable", "no_feedback_point");
        Assert.Equal([ControlResult.FeedbackUnavailable], await ReadAllAsync(reader));
    }

    [Fact]
    public async Task NotPrepared_AnAnswerNotYetAudited_IsReadAgain()
    {
        // The gateway's answer is published before the audit subscriber writes it: missed on the subject (this
        // replica subscribed too late) and not yet in the audit. A later read finds it.
        var nats = new FakeNats("c1");
        var lookup = new FakeLookup(
            new ControlOutcomeSnapshot(null, null),
            new ControlOutcomeSnapshot(Event(ControlResult.Failed), null));
        await using var bus = Bus(nats, lookup);

        var reader = await bus.SubscribeAsync("c1", CancellationToken.None);

        Assert.Equal([ControlResult.Failed], await ReadAllAsync(reader));
        Assert.Equal(2, lookup.Calls);
    }

    [Fact]
    public async Task Unsubscribe_DiscardsAPreparedOutcome()
    {
        // The POST failed before the command went out: nothing will come, so nothing is kept.
        var nats = new FakeNats("c1");
        await using var bus = Bus(nats);
        await bus.PrepareAsync("c1", CancellationToken.None);

        await bus.UnsubscribeAsync("c1");

        Assert.Equal(2, nats.Unsubscribed);
    }

    // ---- #693: the audit row as the events the stream sends ----

    [Fact]
    public void Snapshot_OfASuccessWithADecidedConfirmation_CarriesBoth()
    {
        var entry = new PointControlAuditEntry
        {
            Result = "{\"status\":\"success\",\"response\":\"written\"}",
            FeedbackStatus = "matched",
            FeedbackValue = "3",
        };

        var snapshot = AuditControlOutcomeLookup.ToSnapshot("c1", entry);

        Assert.Equal(ControlResult.Success, snapshot.Result!.Result);
        Assert.Equal("written", snapshot.Result.Response);
        Assert.Equal(ControlResult.FeedbackMatched, snapshot.Feedback!.Result);
        Assert.Equal("3", snapshot.Feedback.FeedbackValue);
    }

    [Theory]
    [InlineData(null, null)]                                       // no answer yet
    [InlineData("{\"status\":\"success\"}", "pending")]          // confirmation still running
    [InlineData("{\"status\":\"failed\"}", "matched")]           // a failure is never confirmed
    public void Snapshot_LeavesUndecidedEventsOut(string? result, string? feedbackStatus)
    {
        var snapshot = AuditControlOutcomeLookup.ToSnapshot(
            "c1", new PointControlAuditEntry { Result = result, FeedbackStatus = feedbackStatus });

        Assert.Null(snapshot.Feedback);
        Assert.Equal(result is null, snapshot.Result is null);
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) Assert.Fail("condition not reached");
            await Task.Delay(10);
        }
    }
}
