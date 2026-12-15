using BuildingOs.ApiServer.Protos;
using NATS.Client.Core;
using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace BuildingOs.ApiServer.Services;

/// <summary>
/// OSS result bus: subscribes to <c>building-os.control.result.{controlId}</c> and
/// <c>building-os.control.feedback.{controlId}</c> on NATS and delivers the outcome to the waiting gRPC streams.
///
/// <para><b>Replay (#693).</b> Both subjects are core NATS: an event nobody is subscribed to when it is published is
/// gone. So the bus keeps each control's outcome as a small log — the gateway's answer, then (after a success) the
/// confirmation — and every <see cref="SubscribeAsync"/> gets its own reader that replays the log before following
/// it. A waiter that leaves (its own deadline, a dropped connection) no longer discards anything:</para>
/// <list type="bullet">
///   <item>A control <b>prepared</b> here (the replica that served the POST) keeps its log for the retention period,
///   so <c>WaitForResult</c> can be called again and still gets SUCCESS and the FEEDBACK_* that follows it.</item>
///   <item>A control this replica did not prepare (the call landed on another replica, or after the log expired or a
///   restart) is <b>seeded from the audit</b> (<see cref="IControlOutcomeLookup"/>): what is already decided is
///   sent first, and what is not is awaited on the subjects. Subscribing happens before the audit is read, so a
///   confirmation — audited before it is published — cannot fall between the two. A gateway answer is audited
///   <i>after</i> it is published, so while none is in the audit it is read again a few times. Such a log has no
///   value of its own once its last reader leaves (the audit is the durable copy), so it is released then.</item>
/// </list>
/// </summary>
public sealed class NatsControlResultBus : IControlResultBus, IAsyncDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    // Covers the gateway's answer and, after it, the confirmation window (#637, at most
    // ControlFeedbackConfig.MaxWindow) — and, since #693, a client calling WaitForResult again within it.
    private static readonly TimeSpan DefaultRetention = TimeSpan.FromMinutes(6);

    /// <summary>
    /// #693: when a seeded control's gateway answer is not in the audit yet, read it again after these delays — it
    /// may have been published (and so missed on the subject) but not yet written by the audit subscriber.
    /// </summary>
    private static readonly TimeSpan[] DefaultAuditRetryDelays = [TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(2)];

    private readonly INatsConnection _nats;
    private readonly ILogger<NatsControlResultBus> _logger;
    private readonly TimeSpan _retention;
    private readonly IControlOutcomeLookup? _lookup;
    private readonly IReadOnlyList<TimeSpan> _auditRetryDelays;
    private readonly ConcurrentDictionary<string, SubscriptionState> _subscriptions = new();

    /// <param name="lookup">The audit read behind a re-call on a replica that did not prepare the control (#693);
    /// without it such a call only sees what is published after it subscribed.</param>
    public NatsControlResultBus(
        INatsConnection nats, ILogger<NatsControlResultBus> logger, IControlOutcomeLookup? lookup = null)
        : this(nats, logger, DefaultRetention, lookup)
    {
    }

    internal NatsControlResultBus(
        INatsConnection nats,
        ILogger<NatsControlResultBus> logger,
        TimeSpan retention,
        IControlOutcomeLookup? lookup = null,
        IReadOnlyList<TimeSpan>? auditRetryDelays = null)
    {
        _nats = nats;
        _logger = logger;
        _retention = retention;
        _lookup = lookup;
        _auditRetryDelays = auditRetryDelays ?? DefaultAuditRetryDelays;
    }

    public async Task PrepareAsync(string controlId, CancellationToken cancellationToken)
    {
        var state = _subscriptions.GetOrAdd(controlId, _ => new SubscriptionState());
        state.Prepared = true;
        await EnsureStartedAsync(controlId, state, seed: false, cancellationToken).ConfigureAwait(false);
    }

    public async Task<ChannelReader<ControlResultEvent>> SubscribeAsync(
        string controlId,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            var candidate = new SubscriptionState();
            var state = _subscriptions.GetOrAdd(controlId, candidate);
            if (!ReferenceEquals(candidate, state))
                candidate.Dispose();

            // A state this replica did not prepare learns what is already decided from the audit.
            await EnsureStartedAsync(controlId, state, seed: !state.Prepared, cancellationToken).ConfigureAwait(false);

            var reader = state.AddReader();
            if (reader is not null) return reader;
            // The state was being released as its last reader left: take (or make) the next one.
            await RemoveAsync(controlId, state).ConfigureAwait(false);
        }
    }

    public bool Publish(string controlId, ControlResultEvent evt)
    {
        if (!_subscriptions.TryGetValue(controlId, out var state)) return false;
        var completed = IsFeedback(evt.Result) ? state.OfferFeedback(evt) : state.OfferResult(evt);
        if (completed) _ = ReleaseNatsAsync(state);
        return true;
    }

    public async Task LeaveAsync(string controlId, ChannelReader<ControlResultEvent> reader)
    {
        if (!_subscriptions.TryGetValue(controlId, out var state)) return;
        // A prepared outcome stays for the retention period (#693); an audit-seeded one is only a cache of the audit.
        if (state.RemoveReader(reader, releaseWhenEmpty: !state.Prepared))
            await RemoveAsync(controlId, state).ConfigureAwait(false);
    }

    public async Task UnsubscribeAsync(string controlId)
    {
        if (_subscriptions.TryRemove(controlId, out var state))
            await StopAsync(state).ConfigureAwait(false);
    }

    private async Task EnsureStartedAsync(
        string controlId, SubscriptionState state, bool seed, CancellationToken cancellationToken)
    {
        Task startTask;
        lock (state.Gate)
        {
            state.StartTask ??= StartAsync(controlId, state, seed);
            startTask = state.StartTask;
        }

        try
        {
            await startTask.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await RemoveAsync(controlId, state).ConfigureAwait(false);
            throw;
        }
    }

    private async Task StartAsync(string controlId, SubscriptionState state, bool seed)
    {
        var subject = $"building-os.control.result.{controlId}";
        state.Subscription = await _nats.SubscribeCoreAsync<byte[]>(
            subject,
            cancellationToken: state.Cancellation.Token).ConfigureAwait(false);
        // #637: subscribed before the command is published too, so a confirmation decided quickly is not missed.
        state.FeedbackSubscription = await _nats.SubscribeCoreAsync<byte[]>(
            BuildingOS.Shared.Infrastructure.ControlRouting.EgressSubjects.Feedback(controlId),
            cancellationToken: state.Cancellation.Token).ConfigureAwait(false);

        // Fence the SUB command before the control request is published. A PONG confirms
        // the server processed all commands sent on this connection before the PING.
        await _nats.PingAsync(state.Cancellation.Token).ConfigureAwait(false);

        state.ConsumeTask = Task.WhenAll(
            ConsumeResultAsync(controlId, state),
            ConsumeFeedbackAsync(controlId, state),
            seed && _lookup is not null ? SeedFromAuditAsync(controlId, state) : Task.CompletedTask);
        state.ExpiryTask = ExpireAsync(controlId, state);
    }

    private async Task ConsumeResultAsync(string controlId, SubscriptionState state)
    {
        try
        {
            await foreach (var msg in state.Subscription!.Msgs.ReadAllAsync(state.Cancellation.Token))
            {
                if (msg.Data == null) continue;
                var json = Encoding.UTF8.GetString(msg.Data);
                var dto = JsonSerializer.Deserialize<ControlResultDto>(json, JsonOptions);
                if (dto == null) continue;

                Offer(state, new ControlResultEvent
                {
                    ControlId = controlId,
                    Result = dto.Success ? ControlResult.Success : ControlResult.Failed,
                    Response = dto.Response ?? string.Empty,
                }, feedback: false);
                break;
            }
        }
        catch (OperationCanceledException) when (state.Cancellation.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "NATS result subscription error for {ControlId}", controlId);
        }
    }

    private async Task ConsumeFeedbackAsync(string controlId, SubscriptionState state)
    {
        try
        {
            await foreach (var msg in state.FeedbackSubscription!.Msgs.ReadAllAsync(state.Cancellation.Token))
            {
                if (msg.Data == null) continue;
                ControlFeedbackMessage? dto;
                try
                {
                    dto = JsonSerializer.Deserialize<ControlFeedbackMessage>(Encoding.UTF8.GetString(msg.Data), JsonOptions);
                }
                catch (JsonException ex)
                {
                    _logger.LogWarning(ex, "Malformed control feedback for {ControlId}", controlId);
                    continue;
                }
                if (dto is null) continue;
                // #637: one confirmation follows a success; held until the success is known (the two subjects are
                // read independently, so the confirmation can be read first).
                Offer(state, new ControlResultEvent
                {
                    ControlId = controlId,
                    Result = ControlFeedbackMessage.ToResult(dto.Status),
                    FeedbackValue = dto.Value ?? string.Empty,
                }, feedback: true);
                break;
            }
        }
        catch (OperationCanceledException) when (state.Cancellation.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "NATS feedback subscription error for {ControlId}", controlId);
        }
    }

    /// <summary>#693: sends what the audit already decided; re-reads a missing gateway answer a few times.</summary>
    private async Task SeedFromAuditAsync(string controlId, SubscriptionState state)
    {
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                var snapshot = await _lookup!.FindAsync(controlId, state.Cancellation.Token).ConfigureAwait(false);
                if (snapshot?.Result is { } result) Offer(state, result, feedback: false);
                if (snapshot?.Feedback is { } feedback) Offer(state, feedback, feedback: true);

                if (state.ResultKnown || attempt >= _auditRetryDelays.Count) return;
                await Task.Delay(_auditRetryDelays[attempt], state.Cancellation.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (state.Cancellation.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Seeding control {ControlId} from the audit failed", controlId);
        }
    }

    private void Offer(SubscriptionState state, ControlResultEvent evt, bool feedback)
    {
        var completed = feedback ? state.OfferFeedback(evt) : state.OfferResult(evt);
        // The outcome is final: the subjects have nothing more to say. The log stays for the readers.
        if (completed) _ = ReleaseNatsAsync(state);
    }

    private async Task ReleaseNatsAsync(SubscriptionState state)
    {
        try
        {
            await UnsubscribeFromNatsAsync(state).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Releasing a completed control's NATS subscriptions failed");
        }
    }

    private static bool IsFeedback(ControlResult result) => result is ControlResult.FeedbackMatched
        or ControlResult.FeedbackMismatch or ControlResult.FeedbackTimeout or ControlResult.FeedbackUnavailable;

    private async Task ExpireAsync(string controlId, SubscriptionState state)
    {
        try
        {
            await Task.Delay(_retention, state.Cancellation.Token).ConfigureAwait(false);
            await RemoveAsync(controlId, state).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (state.Cancellation.IsCancellationRequested)
        {
        }
    }

    private async Task RemoveAsync(string controlId, SubscriptionState state)
    {
        if (_subscriptions.TryRemove(new KeyValuePair<string, SubscriptionState>(controlId, state)))
            await StopAsync(state).ConfigureAwait(false);
    }

    private async Task StopAsync(SubscriptionState state)
    {
        if (Interlocked.Exchange(ref state.Stopped, 1) != 0)
            return;

        state.Cancellation.Cancel();
        await UnsubscribeFromNatsAsync(state).ConfigureAwait(false);

        if (state.StartTask is not null)
        {
            try
            {
                await state.StartTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (state.Cancellation.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "NATS result subscription stopped during startup");
            }
        }

        if (state.ConsumeTask is not null)
            await state.ConsumeTask.ConfigureAwait(false);

        state.Close();
        state.Dispose();
    }

    private async Task UnsubscribeFromNatsAsync(SubscriptionState state)
    {
        if (state.Subscription is null
            || Interlocked.Exchange(ref state.NatsUnsubscribed, 1) != 0)
            return;

        try
        {
            await state.Subscription.UnsubscribeAsync().ConfigureAwait(false);
            if (state.FeedbackSubscription is not null)
                await state.FeedbackSubscription.UnsubscribeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "NATS result subscription was already closed");
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var controlId in _subscriptions.Keys)
            await UnsubscribeAsync(controlId).ConfigureAwait(false);
    }

    /// <summary>
    /// One control's outcome: the log every reader replays (the gateway's answer, then at most one confirmation)
    /// and the readers following it. All log/reader state is guarded by <see cref="Gate"/>.
    /// </summary>
    private sealed class SubscriptionState : IDisposable
    {
        private readonly List<ControlResultEvent> _log = [];
        private readonly List<Channel<ControlResultEvent>> _readers = [];
        private ControlResultEvent? _heldFeedback;
        private bool _complete;
        private bool _closed;

        public object Gate { get; } = new();
        public CancellationTokenSource Cancellation { get; } = new();
        public INatsSub<byte[]>? Subscription { get; set; }
        public INatsSub<byte[]>? FeedbackSubscription { get; set; }
        public Task? StartTask { get; set; }
        public Task? ConsumeTask { get; set; }
        public Task? ExpiryTask { get; set; }
        public volatile bool Prepared;
        public int NatsUnsubscribed;
        public int Stopped;

        public bool ResultKnown
        {
            get { lock (Gate) return _log.Count > 0; }
        }

        /// <summary>A new reader that replays the log; null when the state is closing (its last reader left).</summary>
        public ChannelReader<ControlResultEvent>? AddReader()
        {
            lock (Gate)
            {
                if (_closed) return null;
                var channel = Channel.CreateUnbounded<ControlResultEvent>();
                foreach (var evt in _log) channel.Writer.TryWrite(evt);
                if (_complete) channel.Writer.TryComplete();
                else _readers.Add(channel);
                return channel.Reader;
            }
        }

        /// <summary>
        /// Removes a reader. With <paramref name="releaseWhenEmpty"/>, the last one leaving closes the state to new
        /// readers and returns true — the caller then discards it.
        /// </summary>
        public bool RemoveReader(ChannelReader<ControlResultEvent> reader, bool releaseWhenEmpty)
        {
            lock (Gate)
            {
                _readers.RemoveAll(c => ReferenceEquals(c.Reader, reader));
                if (!releaseWhenEmpty || _readers.Count > 0) return false;
                _closed = true;
                return true;
            }
        }

        /// <summary>The gateway's answer (first one wins). True when the outcome is now complete.</summary>
        public bool OfferResult(ControlResultEvent evt)
        {
            lock (Gate)
            {
                if (_log.Count > 0 || _complete) return false;
                Append(evt);
                if (evt.Result != ControlResult.Success)
                    return Complete(); // a failure is final; it is never confirmed
                if (_heldFeedback is { } held)
                {
                    Append(held);
                    return Complete();
                }
                return false;
            }
        }

        /// <summary>The confirmation — after a success only. True when the outcome is now complete.</summary>
        public bool OfferFeedback(ControlResultEvent evt)
        {
            lock (Gate)
            {
                if (_complete) return false;
                if (_log.Count == 0)
                {
                    _heldFeedback ??= evt;
                    return false;
                }
                if (_log[0].Result != ControlResult.Success) return false;
                Append(evt);
                return Complete();
            }
        }

        /// <summary>Ends every reader (expiry / discard). Events already written stay readable.</summary>
        public void Close()
        {
            lock (Gate)
            {
                _closed = true;
                _complete = true;
                foreach (var reader in _readers) reader.Writer.TryComplete();
                _readers.Clear();
            }
        }

        private void Append(ControlResultEvent evt)
        {
            _log.Add(evt);
            foreach (var reader in _readers) reader.Writer.TryWrite(evt);
        }

        private bool Complete()
        {
            _complete = true;
            foreach (var reader in _readers) reader.Writer.TryComplete();
            _readers.Clear();
            return true;
        }

        public void Dispose() => Cancellation.Dispose();
    }

    private record ControlResultDto(bool Success, string? Response);
}
