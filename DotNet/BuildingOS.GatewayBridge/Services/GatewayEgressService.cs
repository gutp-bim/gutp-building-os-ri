using BuildingOS.GatewayBridge.Infrastructure;
using BuildingOS.GatewayBridge.Mapping;
using BuildingOS.GatewayBridge.Protos;
using BuildingOS.Shared.Infrastructure.Gateway;
using BuildingOS.Shared.Infrastructure.Oss;
using Grpc.Core;

namespace BuildingOS.GatewayBridge.Services;

/// <summary>
/// gRPC <c>GatewayEgress</c>: one bidirectional stream per gateway. On Hello the bridge subscribes
/// to the gateway's per-gateway request subject and forwards each command down the stream; results
/// returned up the stream are published to the result subject for WaitForResult. State is in-memory
/// only — disconnect tears the subscription down (plan §3-3).
///
/// #230/ADR-0004: while the stream is up, the replica also refreshes a cross-replica connection
/// heartbeat (<paramref name="status"/>) on <paramref name="heartbeat"/>'s cadence so the admin UI can
/// show true connected/disconnected. Both are optional (null in unit tests) and best-effort — a KV
/// hiccup never affects command routing.
///
/// <paramref name="identity"/> (GRPC_EGRESS_REQUIRE_GATEWAY_IDENTITY) binds the Hello's gateway id to the client
/// certificate the mTLS ingress verified. Without it any peer trusted by the ingress can name another gateway:
/// the supersede policy then closes that gateway's stream and hands its device-control commands to the caller.
///
/// <paramref name="ownership"/>: a result is published only for a command sent to the same gateway.
/// </summary>
public sealed class GatewayEgressService(
    IEgressCommandBus bus,
    GatewayConnectionRegistry registry,
    ILogger<GatewayEgressService> logger,
    IGatewayConnectionStatusStore? status = null,
    GatewayHeartbeatOptions? heartbeat = null,
    GatewayIdentityOptions? identity = null,
    ControlOwnership? ownership = null) : Protos.GatewayEgress.GatewayEgressBase
{
    /// <summary>Per stream: a peer sending unknown control ids waits instead of flooding the store.</summary>
    private const int MaxConcurrentLookups = 16;

    private static readonly TimeSpan PublishTimeout = TimeSpan.FromSeconds(3);

    private readonly ControlOwnership _ownership = ownership ?? new ControlOwnership();

    public override Task Connect(
        IAsyncStreamReader<EgressUp> requestStream,
        IServerStreamWriter<EgressDown> responseStream,
        ServerCallContext context)
        => RunAsync(requestStream, responseStream, context.CancellationToken, context.RequestHeaders);

    /// <summary>Transport-agnostic core (testable without a live gRPC channel / NATS).</summary>
    internal async Task RunAsync(
        IAsyncStreamReader<EgressUp> requestStream,
        IServerStreamWriter<EgressDown> responseStream,
        CancellationToken ct,
        Metadata? headers = null)
    {
        if (!await requestStream.MoveNext(ct).ConfigureAwait(false)) return;
        var first = requestStream.Current;
        if (first.MCase != EgressUp.MOneofCase.Hello || string.IsNullOrEmpty(first.Hello.GatewayId))
            throw new RpcException(new Status(StatusCode.InvalidArgument, "first frame must be Hello with gateway_id"));

        var gatewayId = first.Hello.GatewayId;

        // The id becomes a token of the NATS subjects subscribed below: a wildcard would receive the control
        // commands of every gateway.
        if (gatewayId.Any(c => c is '*' or '>' || char.IsWhiteSpace(c) || char.IsControl(c)))
            throw new RpcException(new Status(StatusCode.InvalidArgument, "gateway_id must not contain wildcards or whitespace"));

        // Before Register: a refused peer must not supersede the real gateway's stream.
        if (identity is { Enforce: true })
        {
            var trusted = TrustedGatewayIdentity.Resolve(
                (headers ?? []).Where(e => !e.IsBinary && string.Equals(e.Key, identity.HeaderName, StringComparison.OrdinalIgnoreCase)).Select(e => e.Value),
                identity.HeaderName);
            var decision = GatewayIdentityPolicy.Check(identity.Enforce, trusted, gatewayId);
            if (decision != GatewayIdentityDecision.Allow)
            {
                logger.LogWarning(
                    "Egress: gateway identity check failed ({Reason}) — Hello gateway '{Gateway}' vs trusted '{Trusted}', refusing the stream",
                    decision == GatewayIdentityDecision.RejectMissingIdentity ? "identity_missing" : "identity_mismatch",
                    gatewayId, trusted ?? "(none)");
                throw new RpcException(new Status(StatusCode.PermissionDenied, "gateway_id does not match the client certificate"));
            }
        }

        // Supersede policy: always accept the connection. If the gateway already had a stream on this
        // replica (a reconnect over a still-half-open stream), Register cancels the old one's
        // SupersededToken so it tears down — no AlreadyExists lock-out on reconnect (plan §3-3).
        var connection = registry.Register(gatewayId);

        // Fold "the newer connection superseded me" into the same cancellation the transport uses, so
        // both the request loop and the two subscription writers stop on either signal.
        var streamCts = CancellationTokenSource.CreateLinkedTokenSource(ct, connection.SupersededToken);
        var streamCt = streamCts.Token;

        // Everything after Register runs under try/finally so the gateway is always unregistered —
        // including when bus.SubscribeAsync itself throws (e.g. a transient NATS drop). Otherwise a
        // failed subscribe would leave the gateway registered and unreachable until the pod restarts.
        // #230/ADR-0004: refresh a cross-replica connection heartbeat while the stream is up. Best-effort
        // (the store swallows its own errors); folded into streamCt so it stops on disconnect/supersede.
        var replicaId = heartbeat?.ReplicaId ?? Environment.MachineName;
        // #230 Phase 2b: the last applied point-list ETag the gateway reported via EgressUp.Status,
        // shared between the request loop (writer) and the heartbeat loop (reader) so every heartbeat
        // carries the current value. Null until the gateway reports one (→ sync state "unknown").
        var revisionBox = new RevisionBox();
        Task? heartbeatLoop = null;
        var lookups = new List<Task>();
        var lookupSlots = new SemaphoreSlim(MaxConcurrentLookups);
        try
        {
            logger.LogInformation("Gateway {GatewayId} connected (egress)", gatewayId);

            if (status is not null)
            {
                await status.MarkConnectedAsync(gatewayId, replicaId, revisionBox.Value, streamCt).ConfigureAwait(false);
                var interval = heartbeat?.Interval is { } iv && iv > TimeSpan.Zero ? iv : TimeSpan.FromSeconds(10);
                heartbeatLoop = HeartbeatLoopAsync(status, gatewayId, replicaId, interval, revisionBox, streamCt);
            }

            // Two subscription loops (commands + point-list updates) write to responseStream, so
            // serialize writes — gRPC does not allow concurrent WriteAsync on one stream.
            var writeGate = new SemaphoreSlim(1, 1);
            async Task WriteDownAsync(EgressDown down)
            {
                await writeGate.WaitAsync(streamCt).ConfigureAwait(false);
                try { await responseStream.WriteAsync(down).ConfigureAwait(false); }
                finally { writeGate.Release(); }
            }

            await using var subscription = await bus.SubscribeAsync(gatewayId, async commandJson =>
            {
                var command = ControlCommandMapper.ToControlCommand(commandJson);
                if (command is null)
                {
                    logger.LogWarning("Dropping unmappable command for gateway {GatewayId}", gatewayId);
                    return;
                }
                _ownership.Record(Guid.Parse(command.ControlId), gatewayId);
                await WriteDownAsync(new EgressDown { Command = command }).ConfigureAwait(false);
            }, streamCt).ConfigureAwait(false);

            // #224/push: forward point-list-changed signals so the gateway revalidates its shared list.
            await using var pointListSub = await bus.SubscribePointListUpdatesAsync(gatewayId, async revision =>
            {
                await WriteDownAsync(new EgressDown
                {
                    PointListUpdate = new PointListUpdate { GatewayId = gatewayId, Revision = revision ?? string.Empty },
                }).ConfigureAwait(false);
            }, streamCt).ConfigureAwait(false);

            while (await requestStream.MoveNext(streamCt).ConfigureAwait(false))
            {
                var up = requestStream.Current;
                switch (up.MCase)
                {
                    case EgressUp.MOneofCase.Status:
                        // #230 Phase 2b: cache the gateway's applied point-list ETag (heartbeat carries it
                        // every tick) and refresh the entry now so the admin UI reflects sync state
                        // promptly. Best-effort — the store swallows its own errors.
                        var applied = up.Status.AppliedRevision ?? string.Empty;
                        revisionBox.Value = applied;
                        if (status is not null)
                            await status.MarkConnectedAsync(gatewayId, replicaId, applied, streamCt).ConfigureAwait(false);
                        break;

                    case EgressUp.MOneofCase.Result:
                        var result = up.Result;
                        // The peer chose this id. Without the check it could report the outcome of another gateway's command.
                        if (!Guid.TryParse(result.ControlId, out var controlId))
                        {
                            logger.LogWarning("Dropping a result from gateway {GatewayId}: its control_id is not a GUID", gatewayId);
                            break;
                        }
                        switch (_ownership.IsOwnedHere(controlId, gatewayId))
                        {
                            case true:
                                await PublishResultAsync(controlId, result, streamCt).ConfigureAwait(false);
                                break;
                            case false:
                                LogNotOwned(gatewayId, controlId);
                                break;
                            default:
                                // Off this loop, so a slow store holds up neither other results nor status frames.
                                await lookupSlots.WaitAsync(streamCt).ConfigureAwait(false);
                                lookups.RemoveAll(t => t.IsCompleted);
                                lookups.Add(PublishIfOwnedElsewhereAsync(gatewayId, controlId, result, lookupSlots));
                                break;
                        }
                        break;

                    default:
                        // Hello mid-stream or an unset/unknown oneof case — ignore.
                        break;
                }
            }
        }
        catch (OperationCanceledException) { /* client/stream cancelled or superseded — fall through to cleanup */ }
        finally
        {
            // Cancel first so the heartbeat loop's Task.Delay unblocks (a normal stream close does not
            // cancel streamCt on its own — only supersede/transport-cancel do), then await it and dispose.
            streamCts.Cancel();
            registry.Unregister(connection); // epoch-guarded: a no-op if a newer connection already took over
            // #230: stop the heartbeat, then clear the connection entry — but only if this connection was
            // not superseded here (the newer owner now holds the heartbeat; the store also epoch-guards by
            // replicaId). Uses a fresh token since streamCt is now cancelled. Best-effort.
            if (heartbeatLoop is not null)
            {
                try { await heartbeatLoop.ConfigureAwait(false); } catch { /* best-effort */ }
            }
            if (status is not null && !connection.IsSuperseded)
            {
                await status.MarkDisconnectedAsync(gatewayId, replicaId, CancellationToken.None).ConfigureAwait(false);
            }
            streamCts.Dispose();
            connection.Dispose();
            logger.LogInformation(
                "Gateway {GatewayId} disconnected (egress){Reason}",
                gatewayId,
                connection.IsSuperseded ? " — superseded by a newer connection" : string.Empty);
            // Results already received are still published after a disconnect; each lookup is bounded and never throws.
            await Task.WhenAll(lookups).ConfigureAwait(false);
        }
    }

    private Task PublishResultAsync(Guid controlId, ControlResult result, CancellationToken ct)
        => bus.PublishResultAsync(controlId.ToString(), ControlCommandMapper.ToResultJson(result), ct);

    private void LogNotOwned(string gatewayId, Guid controlId) => logger.LogWarning(
        "Dropping a result from gateway {GatewayId} for control {ControlId}: no such command was sent to it",
        gatewayId, controlId);

    /// <summary>For a command this replica did not send. Not tied to the stream, which may end meanwhile.</summary>
    private async Task PublishIfOwnedElsewhereAsync(string gatewayId, Guid controlId, ControlResult result, SemaphoreSlim slot)
    {
        try
        {
            if (!await _ownership.IsOwnedElsewhereAsync(controlId, gatewayId).ConfigureAwait(false))
            {
                LogNotOwned(gatewayId, controlId);
                return;
            }
            using var timeout = new CancellationTokenSource(PublishTimeout);
            await PublishResultAsync(controlId, result, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Result of control {ControlId} from gateway {GatewayId} could not be published", controlId, gatewayId);
        }
        finally
        {
            slot.Release();
        }
    }

    /// <summary>
    /// Refreshes the connection heartbeat every <paramref name="interval"/> until the stream ends,
    /// carrying the current applied point-list revision (#230 Phase 2b) so a heartbeat write never
    /// clobbers the value reported by the request loop.
    /// </summary>
    private static async Task HeartbeatLoopAsync(
        IGatewayConnectionStatusStore status, string gatewayId, string replicaId, TimeSpan interval,
        RevisionBox revision, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(interval, ct).ConfigureAwait(false);
                await status.MarkConnectedAsync(gatewayId, replicaId, revision.Value, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { /* stream ended — expected */ }
    }

    /// <summary>
    /// Thread-safe holder for the last applied point-list ETag the gateway reported via EgressUp.Status.
    /// Written by the request loop, read by the heartbeat loop; a <c>volatile</c> reference is enough for
    /// the single-writer/single-reader visibility this needs (#230 Phase 2b).
    /// </summary>
    private sealed class RevisionBox
    {
        private volatile string? _value;
        public string? Value { get => _value; set => _value = value; }
    }
}
