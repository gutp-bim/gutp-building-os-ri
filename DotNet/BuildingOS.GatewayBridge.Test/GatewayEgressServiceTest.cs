using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using BuildingOS.GatewayBridge.Infrastructure;
using BuildingOS.GatewayBridge.Protos;
using BuildingOS.GatewayBridge.Services;
using BuildingOS.Shared.Domain;
using BuildingOS.Shared.Infrastructure.Gateway;
using BuildingOS.Shared.Infrastructure.Oss;
using Google.Protobuf;
using Grpc.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace BuildingOS.GatewayBridge.Test;

public class GatewayEgressServiceTest
{
    [Fact]
    public async Task Connect_DeliversCommandDownAndPublishesResultUp_RoundTrip()
    {
        var bus = new FakeEgressCommandBus();
        var registry = new GatewayConnectionRegistry();
        var service = new GatewayEgressService(bus, registry, NullLogger<GatewayEgressService>.Instance);

        var reader = new FakeStreamReader<EgressUp>();
        var writer = new FakeStreamWriter<EgressDown>();

        // 1. gateway says hello
        reader.Push(new EgressUp { Hello = new Hello { GatewayId = "gw-1" } });

        var run = service.RunAsync(reader, writer, CancellationToken.None);

        // 2. bridge subscribes for gw-1
        await bus.WaitForSubscription("gw-1");
        Assert.True(registry.IsConnected("gw-1"));

        // 3. a command published to gw-1 is forwarded down the stream
        var controlId = Guid.NewGuid();
        var body = JsonSerializer.Serialize(new { value = 23.0 });
        await bus.Deliver("gw-1", JsonSerializer.Serialize(new PointControlInfo
        {
            id = controlId, PointId = "PT001", Type = DeviceControlType.BacnetSim, Body = body,
        }));

        var down = await writer.ReadAsync();
        Assert.Equal(controlId.ToString(), down.Command.ControlId);
        Assert.Equal("PT001", down.Command.PointId);
        Assert.Equal(23.0, down.Command.PresentValue);

        // 4. gateway returns a result up the stream → published to result subject
        reader.Push(new EgressUp { Result = new ControlResult { ControlId = controlId.ToString(), Success = true, Response = "ack" } });

        var published = await bus.WaitForResult();
        Assert.Equal(controlId.ToString(), published.ControlId);
        using (var doc = JsonDocument.Parse(published.Json))
        {
            Assert.True(doc.RootElement.GetProperty("success").GetBoolean());
            Assert.Equal("ack", doc.RootElement.GetProperty("response").GetString());
        }

        // 5. stream ends → registry torn down (stateless)
        reader.Complete();
        await run;
        Assert.False(registry.IsConnected("gw-1"));
    }

    [Fact]
    public async Task Connect_ForwardsPointListUpdate_DownStream()
    {
        var bus = new FakeEgressCommandBus();
        var service = new GatewayEgressService(bus, new GatewayConnectionRegistry(),
            NullLogger<GatewayEgressService>.Instance);
        var reader = new FakeStreamReader<EgressUp>();
        var writer = new FakeStreamWriter<EgressDown>();

        reader.Push(new EgressUp { Hello = new Hello { GatewayId = "gw-1" } });
        var run = service.RunAsync(reader, writer, CancellationToken.None);

        await bus.WaitForPointListSubscription("gw-1");
        await bus.DeliverPointListUpdate("gw-1", "\"sha256:abc\"");

        var down = await writer.ReadAsync();
        Assert.Equal(EgressDown.MOneofCase.PointListUpdate, down.MCase);
        Assert.Equal("gw-1", down.PointListUpdate.GatewayId);
        Assert.Equal("\"sha256:abc\"", down.PointListUpdate.Revision);

        reader.Complete();
        await run;
    }

    private static async Task<StatusCode?> HelloAsync(
        GatewayConnectionRegistry registry, GatewayIdentityOptions? identity, string gatewayId, params (string Key, string Value)[] headers)
    {
        var service = new GatewayEgressService(new FakeEgressCommandBus(), registry,
            NullLogger<GatewayEgressService>.Instance, identity: identity);
        var reader = new FakeStreamReader<EgressUp>();
        reader.Push(new EgressUp { Hello = new Hello { GatewayId = gatewayId } });
        reader.Complete();
        var metadata = new Metadata();
        foreach (var (key, value) in headers) metadata.Add(key, value);
        try
        {
            await service.RunAsync(reader, new FakeStreamWriter<EgressDown>(), CancellationToken.None, metadata);
            return null;
        }
        catch (RpcException e) { return e.StatusCode; }
    }

    [Fact]
    public async Task Connect_IdentityEnforced_AcceptsOnlyTheCertifiedGateway()
    {
        var enforced = new GatewayIdentityOptions { Enforce = true };
        Assert.Null(await HelloAsync(new(), enforced, "gw-1", ("X-Gateway-Id", "gw-1")));
        Assert.Equal(StatusCode.PermissionDenied, await HelloAsync(new(), enforced, "gw-1", ("X-Gateway-Id", "gw-2")));
        Assert.Equal(StatusCode.PermissionDenied, await HelloAsync(new(), enforced, "gw-1"));
        Assert.Equal(StatusCode.PermissionDenied, await HelloAsync(new(), enforced, "gw-1", ("X-Gateway-Id", "gw-1"), ("X-Gateway-Id", "gw-2")));

        var traefik = new GatewayIdentityOptions { Enforce = true, HeaderName = TrustedGatewayIdentity.TraefikCertInfoHeader };
        Assert.Null(await HelloAsync(new(), traefik, "gw-1", (traefik.HeaderName, "Subject%3D%22CN%3Dgw-1%22")));
        // The plain header is not a fallback once the certificate info header is the trusted one.
        Assert.Equal(StatusCode.PermissionDenied, await HelloAsync(new(), traefik, "gw-1", ("X-Gateway-Id", "gw-1")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Connect_IdentityNotEnforced_AcceptsAnyHello(bool configured)
        => Assert.Null(await HelloAsync(new(), configured ? new GatewayIdentityOptions() : null, "gw-1", ("X-Gateway-Id", "gw-2")));

    [Theory]
    [InlineData("*")]
    [InlineData(">")]
    [InlineData("gw.*")]
    [InlineData("gw 1")]
    public async Task Connect_RejectsGatewayIdsThatAreNotALiteralSubject(string gatewayId)
        => Assert.Equal(StatusCode.InvalidArgument, await HelloAsync(new(), null, gatewayId));

    /// <summary>Through a real gRPC server, which folds repeated headers into one metadata value.</summary>
    [Theory]
    [InlineData("0", "gw-1")]
    [InlineData("7", "gw-2")]
    [InlineData("7", "gw-1", "gw-2")]
    [InlineData("7", "gw-2", "gw-1")]
    public async Task Connect_OverHttp2_RefusesRepeatedCertificateHeaders(string expectedStatus, params string[] certifiedNames)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(o => o.Listen(System.Net.IPAddress.Loopback, 0, l => l.Protocols = HttpProtocols.Http2));
        builder.Services.AddSingleton<IEgressCommandBus, FakeEgressCommandBus>();
        builder.Services.AddSingleton<GatewayConnectionRegistry>();
        builder.Services.AddSingleton(new GatewayIdentityOptions { Enforce = true, HeaderName = TrustedGatewayIdentity.TraefikCertInfoHeader });
        builder.Services.AddGrpc();
        await using var app = builder.Build();
        // As Kestrel presents repeated header lines. HttpClient cannot send them: it folds them itself.
        app.Use((context, next) =>
        {
            context.Request.Headers[TrustedGatewayIdentity.TraefikCertInfoHeader] =
                certifiedNames.Select(name => $"Subject%3D%22CN%3D{name}%22").ToArray();
            return next(context);
        });
        app.MapGrpcService<GatewayEgressService>();
        await app.StartAsync();

        var message = new EgressUp { Hello = new Hello { GatewayId = "gw-1" } }.ToByteArray();
        using var client = new HttpClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, app.Urls.Single() + "/gatewaybridge.GatewayEgress/Connect")
        {
            Version = System.Net.HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            Content = new ByteArrayContent([0, 0, 0, 0, (byte)message.Length, .. message]),
        };
        request.Content.Headers.ContentType = new("application/grpc");
        request.Headers.TryAddWithoutValidation("te", "trailers");

        using var response = await client.SendAsync(request);
        await response.Content.ReadAsByteArrayAsync();
        var status = response.TrailingHeaders.TryGetValues("grpc-status", out var trailer) ? trailer : response.Headers.GetValues("grpc-status");
        Assert.Equal(expectedStatus, status.Single());
    }

    [Fact]
    public async Task Connect_RefusedImpersonator_DoesNotSupersedeTheRealGateway()
    {
        var registry = new GatewayConnectionRegistry();
        var real = registry.Register("gw-1");

        Assert.Equal(StatusCode.PermissionDenied,
            await HelloAsync(registry, new GatewayIdentityOptions { Enforce = true }, "gw-1", ("X-Gateway-Id", "gw-2")));

        Assert.False(real.IsSuperseded);
        Assert.True(registry.IsConnected("gw-1"));
    }

    /// <summary>Sends <paramref name="controlId"/>'s result as <paramref name="gatewayId"/> and returns what was published.</summary>
    private static async Task<List<string>> ReportAsync(ControlOwnership? ownership, string gatewayId, params string[] controlIds)
    {
        var bus = new FakeEgressCommandBus();
        var service = new GatewayEgressService(bus, new GatewayConnectionRegistry(),
            NullLogger<GatewayEgressService>.Instance, ownership: ownership);
        var reader = new FakeStreamReader<EgressUp>();
        reader.Push(new EgressUp { Hello = new Hello { GatewayId = gatewayId } });
        foreach (var id in controlIds)
            reader.Push(new EgressUp { Result = new ControlResult { ControlId = id, Success = true } });
        reader.Complete();
        await service.RunAsync(reader, new FakeStreamWriter<EgressDown>(), CancellationToken.None);
        return bus.PublishedControlIds();
    }

    [Fact]
    public async Task Connect_PublishesOnlyResultsOfCommandsSentToThatGateway()
    {
        var (own, other) = (Guid.NewGuid(), Guid.NewGuid());
        var ownership = new ControlOwnership();
        ownership.Record(own, "gw-1");
        ownership.Record(other, "gw-2");

        // Another gateway's command, an unknown one and an id that is no GUID are dropped; the stream goes on.
        Assert.Equal([own.ToString()],
            await ReportAsync(ownership, "gw-1", other.ToString(), Guid.NewGuid().ToString(), "x.y", "", own.ToString()));
        Assert.Empty(await ReportAsync(null, "gw-1", own.ToString()));
    }

    [Fact]
    public async Task Connect_AcceptsTheResultAfterReconnectingToAnotherReplica()
    {
        var control = Guid.NewGuid();
        var shared = new FakeControlOwnerStore();
        new ControlOwnership(shared).Record(control, "gw-1"); // the replica that sent the command

        Assert.Empty(await ReportAsync(new ControlOwnership(shared), "gw-2", control.ToString()));
        Assert.Equal([control.ToString()], await ReportAsync(new ControlOwnership(shared), "gw-1", control.ToString()));
    }

    [Fact]
    public async Task Connect_SharedOwnerStoreDown_KeepsThisReplicasResultsAndDropsTheRest()
    {
        var (sentHere, sentElsewhere) = (Guid.NewGuid(), Guid.NewGuid());
        var ownership = new ControlOwnership(new FakeControlOwnerStore { Down = true });
        ownership.Record(sentHere, "gw-1");

        Assert.Equal([sentHere.ToString()],
            await ReportAsync(ownership, "gw-1", sentElsewhere.ToString(), sentHere.ToString()));
    }

    [Fact]
    public async Task Connect_SlowSharedStore_DelaysNoOtherResult_AndSurvivesTheDisconnect()
    {
        var (sentHere, sentElsewhere) = (Guid.NewGuid(), Guid.NewGuid());
        var gate = new TaskCompletionSource();
        var shared = new FakeControlOwnerStore();
        await shared.PutAsync(sentElsewhere, "gw-1", CancellationToken.None);
        shared.ReadGate = gate.Task;
        var ownership = new ControlOwnership(shared);
        ownership.Record(sentHere, "gw-1");

        var bus = new FakeEgressCommandBus();
        var service = new GatewayEgressService(bus, new GatewayConnectionRegistry(),
            NullLogger<GatewayEgressService>.Instance, ownership: ownership);
        var reader = new FakeStreamReader<EgressUp>();
        reader.Push(new EgressUp { Hello = new Hello { GatewayId = "gw-1" } });
        foreach (var id in new[] { sentElsewhere, sentHere })
            reader.Push(new EgressUp { Result = new ControlResult { ControlId = id.ToString(), Success = true } });
        using var disconnect = new CancellationTokenSource();
        var run = service.RunAsync(reader, new FakeStreamWriter<EgressDown>(), disconnect.Token);

        Assert.Equal(sentHere.ToString(), (await bus.WaitForResult()).ControlId);
        disconnect.Cancel();
        gate.SetResult();
        Assert.Equal(sentElsewhere.ToString(), (await bus.WaitForResult()).ControlId);
        await run;
    }

    [Fact]
    public async Task ControlOwnership_WaitsForAnEntryStillBeingWritten_AndRetriesAFailedWrite()
    {
        var control = Guid.NewGuid();
        var shared = new FakeControlOwnerStore { FailingPuts = 1 };
        var asked = new ControlOwnership(shared).IsOwnedElsewhereAsync(control, "gw-1"); // before anything is stored

        await using (var sender = new ControlOwnership(shared)) sender.Record(control, "gw-1"); // dispose = shutdown

        Assert.True(await asked);
    }

    private sealed class FakeControlOwnerStore : IControlOwnerStore
    {
        private readonly ConcurrentDictionary<Guid, string> _owners = new();
        public bool Down { get; init; }
        public int FailingPuts { get; set; }
        public Task ReadGate { get; set; } = Task.CompletedTask;

        public Task PutAsync(Guid controlId, string gatewayId, CancellationToken cancellationToken)
        {
            if (Down || FailingPuts-- > 0) throw new InvalidOperationException("nats down");
            _owners[controlId] = gatewayId;
            return Task.CompletedTask;
        }

        public async Task<string?> GetAsync(Guid controlId, CancellationToken cancellationToken)
        {
            await ReadGate;
            return Down ? throw new InvalidOperationException("nats down") : _owners.GetValueOrDefault(controlId);
        }
    }

    [Fact]
    public async Task Connect_RejectsFirstFrameThatIsNotHello()
    {
        var service = new GatewayEgressService(new FakeEgressCommandBus(), new GatewayConnectionRegistry(),
            NullLogger<GatewayEgressService>.Instance);
        var reader = new FakeStreamReader<EgressUp>();
        reader.Push(new EgressUp { Result = new ControlResult { ControlId = "x" } });
        reader.Complete();

        await Assert.ThrowsAsync<RpcException>(() =>
            service.RunAsync(reader, new FakeStreamWriter<EgressDown>(), CancellationToken.None));
    }

    [Fact]
    public async Task Connect_DoesNotForwardCommandsForOtherGateways()
    {
        var bus = new FakeEgressCommandBus();
        var service = new GatewayEgressService(bus, new GatewayConnectionRegistry(),
            NullLogger<GatewayEgressService>.Instance);
        var reader = new FakeStreamReader<EgressUp>();
        var writer = new FakeStreamWriter<EgressDown>();
        reader.Push(new EgressUp { Hello = new Hello { GatewayId = "gw-1" } });
        var run = service.RunAsync(reader, writer, CancellationToken.None);
        await bus.WaitForSubscription("gw-1");

        // No subscriber exists for gw-2 on this replica → nothing is delivered/written.
        var delivered = await bus.TryDeliver("gw-2", "{}");
        Assert.False(delivered);
        Assert.False(writer.TryReadImmediately(out _));

        reader.Complete();
        await run;
    }

    [Fact]
    public async Task Connect_MarksConnected_OnOpen_AndDisconnected_OnClose()
    {
        // #230/ADR-0004: while the stream is up the replica refreshes a cross-replica heartbeat; on a
        // graceful close it clears the entry (epoch-guarded by replicaId).
        var bus = new FakeEgressCommandBus();
        var status = new FakeConnectionStatusStore();
        // Long interval so the periodic loop never fires during the test — only the initial mark counts.
        var options = new GatewayHeartbeatOptions(TimeSpan.FromMinutes(5), "replica-1");
        var service = new GatewayEgressService(bus, new GatewayConnectionRegistry(),
            NullLogger<GatewayEgressService>.Instance, status, options);
        var reader = new FakeStreamReader<EgressUp>();
        var writer = new FakeStreamWriter<EgressDown>();

        reader.Push(new EgressUp { Hello = new Hello { GatewayId = "gw-1" } });
        var run = service.RunAsync(reader, writer, CancellationToken.None);

        await bus.WaitForSubscription("gw-1");
        // Initial mark carries no applied revision yet (the gateway reports it via EgressUp.Status, #230 Phase 2b).
        Assert.Equal(("gw-1", "replica-1", (string?)null), Assert.Single(status.Connected));

        reader.Complete();
        await run;
        Assert.Equal(("gw-1", "replica-1"), Assert.Single(status.Disconnected));
    }

    [Fact]
    public async Task Connect_Status_UpdatesAppliedRevision()
    {
        // #230 Phase 2b: a gateway status frame carries the applied point-list ETag; the bridge records
        // it on the connection heartbeat so the admin read side can derive pointlist sync state.
        var bus = new FakeEgressCommandBus();
        var status = new FakeConnectionStatusStore();
        var options = new GatewayHeartbeatOptions(TimeSpan.FromMinutes(5), "replica-1");
        var service = new GatewayEgressService(bus, new GatewayConnectionRegistry(),
            NullLogger<GatewayEgressService>.Instance, status, options);
        var reader = new FakeStreamReader<EgressUp>();
        var writer = new FakeStreamWriter<EgressDown>();

        reader.Push(new EgressUp { Hello = new Hello { GatewayId = "gw-1" } });
        var run = service.RunAsync(reader, writer, CancellationToken.None);
        await bus.WaitForSubscription("gw-1");

        reader.Push(new EgressUp { Status = new GatewayStatus { AppliedRevision = "\"sha256:abc\"" } });

        // Spin until the status frame has been processed (the request loop is async).
        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (status.LatestApplied("gw-1") is null && DateTime.UtcNow < deadline)
            await Task.Delay(10);

        Assert.Equal("\"sha256:abc\"", status.LatestApplied("gw-1"));

        reader.Complete();
        await run;
    }

    [Fact]
    public async Task Connect_WithoutStatusStore_StillRoundTrips()
    {
        // The heartbeat is optional (null in the pre-#230 wiring / unit tests) — routing is unaffected.
        var bus = new FakeEgressCommandBus();
        var service = new GatewayEgressService(bus, new GatewayConnectionRegistry(),
            NullLogger<GatewayEgressService>.Instance);
        var reader = new FakeStreamReader<EgressUp>();
        reader.Push(new EgressUp { Hello = new Hello { GatewayId = "gw-1" } });
        var run = service.RunAsync(reader, new FakeStreamWriter<EgressDown>(), CancellationToken.None);
        await bus.WaitForSubscription("gw-1");
        reader.Complete();
        await run; // no throw
    }

    [Fact]
    public async Task Connect_UnregistersGateway_WhenSubscribeFails()
    {
        // A transient failure in SubscribeAsync must not leave the gateway registered (which would
        // lock it out with AlreadyExists on every reconnect until pod restart).
        var registry = new GatewayConnectionRegistry();
        var service = new GatewayEgressService(new ThrowingSubscribeBus(), registry,
            NullLogger<GatewayEgressService>.Instance);
        var reader = new FakeStreamReader<EgressUp>();
        reader.Push(new EgressUp { Hello = new Hello { GatewayId = "gw-1" } });

        await Assert.ThrowsAnyAsync<Exception>(() =>
            service.RunAsync(reader, new FakeStreamWriter<EgressDown>(), CancellationToken.None));

        Assert.False(registry.IsConnected("gw-1"));
    }

    // ── Fakes ────────────────────────────────────────────────────────────────

    private sealed class FakeConnectionStatusStore : IGatewayConnectionStatusStore
    {
        public ConcurrentBag<(string GatewayId, string ReplicaId, string? AppliedRevision)> Connected { get; } = new();
        public ConcurrentBag<(string GatewayId, string ReplicaId)> Disconnected { get; } = new();

        /// <summary>The most recent applied revision written for a gateway (#230 Phase 2b), or null.</summary>
        public string? LatestApplied(string gatewayId) => Connected
            .Where(c => c.GatewayId == gatewayId)
            .Select(c => c.AppliedRevision)
            .LastOrDefault(r => r is not null);

        public Task MarkConnectedAsync(
            string gatewayId, string replicaId, string? appliedRevision = null, CancellationToken ct = default)
        {
            Connected.Add((gatewayId, replicaId, appliedRevision));
            return Task.CompletedTask;
        }

        public Task MarkDisconnectedAsync(string gatewayId, string replicaId, CancellationToken ct = default)
        {
            Disconnected.Add((gatewayId, replicaId));
            return Task.CompletedTask;
        }

        // The bridge only writes heartbeats; the read side is the ApiServer's. Answering
        // "disconnected" (not "unknown") keeps that explicit — this fake is not failing, it has
        // nothing recorded.
        public Task<GatewayConnectionLookup> GetAsync(string gatewayId, CancellationToken ct = default)
            => Task.FromResult(GatewayConnectionLookup.Disconnected);
    }

    private sealed class ThrowingSubscribeBus : IEgressCommandBus
    {
        public Task<IAsyncDisposable> SubscribeAsync(string gatewayId, Func<string, Task> onCommand, CancellationToken cancellationToken)
            => throw new InvalidOperationException("nats down");
        public Task PublishResultAsync(string controlId, string resultJson, CancellationToken cancellationToken)
            => Task.CompletedTask;
        public Task<IAsyncDisposable> SubscribePointListUpdatesAsync(string gatewayId, Func<string, Task> onUpdate, CancellationToken cancellationToken)
            => throw new InvalidOperationException("nats down");
    }

    private sealed class FakeEgressCommandBus : IEgressCommandBus
    {
        private readonly ConcurrentDictionary<string, Func<string, Task>> _handlers = new();
        private readonly ConcurrentDictionary<string, Func<string, Task>> _plHandlers = new();
        private readonly Channel<(string ControlId, string Json)> _results = Channel.CreateUnbounded<(string, string)>();
        private readonly ConcurrentDictionary<string, TaskCompletionSource> _subscribed = new();
        private readonly ConcurrentDictionary<string, TaskCompletionSource> _plSubscribed = new();

        public Task<IAsyncDisposable> SubscribeAsync(string gatewayId, Func<string, Task> onCommand, CancellationToken cancellationToken)
        {
            _handlers[gatewayId] = onCommand;
            Signal(gatewayId).TrySetResult();
            return Task.FromResult<IAsyncDisposable>(new Unsub(() => _handlers.TryRemove(gatewayId, out _)));
        }

        public Task<IAsyncDisposable> SubscribePointListUpdatesAsync(string gatewayId, Func<string, Task> onUpdate, CancellationToken cancellationToken)
        {
            _plHandlers[gatewayId] = onUpdate;
            PlSignal(gatewayId).TrySetResult();
            return Task.FromResult<IAsyncDisposable>(new Unsub(() => _plHandlers.TryRemove(gatewayId, out _)));
        }

        public async Task DeliverPointListUpdate(string gatewayId, string revision)
        {
            Assert.True(_plHandlers.TryGetValue(gatewayId, out var handler), $"no point-list subscriber for {gatewayId}");
            await handler!(revision);
        }

        public Task WaitForPointListSubscription(string gatewayId) => PlSignal(gatewayId).Task;

        public async Task PublishResultAsync(string controlId, string resultJson, CancellationToken cancellationToken)
            => await _results.Writer.WriteAsync((controlId, resultJson), cancellationToken);

        public async Task Deliver(string gatewayId, string commandJson)
            => Assert.True(await TryDeliver(gatewayId, commandJson), $"no subscriber for {gatewayId}");

        public async Task<bool> TryDeliver(string gatewayId, string commandJson)
        {
            if (!_handlers.TryGetValue(gatewayId, out var handler)) return false;
            await handler(commandJson);
            return true;
        }

        public Task WaitForSubscription(string gatewayId) => Signal(gatewayId).Task;

        public List<string> PublishedControlIds()
        {
            var ids = new List<string>();
            while (_results.Reader.TryRead(out var r)) ids.Add(r.ControlId);
            return ids;
        }

        public async Task<(string ControlId, string Json)> WaitForResult()
            => await _results.Reader.ReadAsync();

        private TaskCompletionSource Signal(string gatewayId)
            => _subscribed.GetOrAdd(gatewayId, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));

        private TaskCompletionSource PlSignal(string gatewayId)
            => _plSubscribed.GetOrAdd(gatewayId, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));

        private sealed class Unsub(Action onDispose) : IAsyncDisposable
        {
            public ValueTask DisposeAsync() { onDispose(); return ValueTask.CompletedTask; }
        }
    }
}
