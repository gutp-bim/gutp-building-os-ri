using BuildingOs.ApiServer.Controllers;
using BuildingOs.ApiServer.GatewayProvisioning;
using BuildingOS.Shared;
using BuildingOS.Shared.Domain.AdminAudit;
using BuildingOS.Shared.Domain.Authorization;
using BuildingOS.Shared.Infrastructure;
using BuildingOS.Shared.Infrastructure.ControlRouting;
using BuildingOS.Shared.Infrastructure.Oss;
using BuildingOS.Shared.Infrastructure.Telemetry;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace BuildingOS.ApiServer.Test;

public class GatewaysControllerTest
{
    private static AuthorizationContext Auth(string role) =>
        new() { UserId = "actor", Role = role, Permissions = [] };

    private static (GatewaysController c, Mock<IDigitalTwinDatabase> twin,
        Mock<IPointListUpdatePublisher> pub, Mock<IAdminAuditRecorder> audit,
        Mock<ITelemetryQueryRouter> telemetry, Mock<IGatewayConnectionStatusStore> connStatus)
        Build(AuthorizationContext auth, string[]? gatewayIds = null, FakeIndex? index = null)
    {
        var twin = new Mock<IDigitalTwinDatabase>();
        twin.Setup(t => t.ListGatewayIds()).ReturnsAsync(gatewayIds ?? []);
        twin.Setup(t => t.ListGatewayPointList(It.IsAny<string>())).ReturnsAsync([]);

        var registry = new Mock<IGatewayConnectionRegistry>();
        registry.Setup(r => r.Resolve(It.IsAny<string>()))
            .Returns<string?>(id => new GatewayConnection(
                id ?? "", "hono",
                new Dictionary<string, string> { ["host"] = "h", ["password"] = "p" }));

        var pub = new Mock<IPointListUpdatePublisher>();
        var audit = new Mock<IAdminAuditRecorder>();

        var telemetry = new Mock<ITelemetryQueryRouter>();
        // Default: no telemetry for any point (→ LastTelemetryAt null).
        telemetry.Setup(t => t.QueryAsync(It.IsAny<TelemetryQueryRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var connStatus = new Mock<IGatewayConnectionStatusStore>();
        // Default: no heartbeat for any gateway (→ Connected false, #230).
        connStatus.Setup(s => s.GetAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(GatewayConnectionLookup.Disconnected);

        var controller = new GatewaysController(
            twin.Object, registry.Object, pub.Object, audit.Object, telemetry.Object,
            connStatus.Object, index ?? new FakeIndex(), NullLogger<GatewaysController>.Instance)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { Items = { ["AuthorizationContext"] = auth } },
            },
        };
        return (controller, twin, pub, audit, telemetry, connStatus);
    }

    [Fact]
    public async Task List_NonAdmin_IsForbidden()
    {
        var (c, _, _, _, _, _) = Build(Auth("operator"));
        Assert.IsType<ForbidResult>(await c.List(default));
    }

    [Fact]
    public async Task List_MasksSecretSettings()
    {
        var (c, _, _, _, _, _) = Build(Auth("admin"), ["GW001"]);
        var ok = Assert.IsType<OkObjectResult>(await c.List(default));
        var views = Assert.IsAssignableFrom<IReadOnlyList<GatewayAdminView>>(ok.Value);
        var gw = Assert.Single(views);
        Assert.Equal("GW001", gw.GatewayId);
        Assert.Equal("hono", gw.BindingType);
        Assert.Equal("h", gw.Settings["host"]);
        Assert.Equal("***", gw.Settings["password"]);
    }

    [Fact]
    public async Task Get_UnknownGateway_Returns404()
    {
        var (c, _, _, _, _, _) = Build(Auth("admin"), ["GW001"]);
        Assert.IsType<NotFoundResult>(await c.Get("GHOST", default));
    }

    [Fact]
    public async Task ResyncPointList_UnknownGateway_Returns404()
    {
        var (c, _, pub, _, _, _) = Build(Auth("admin"), ["GW001"]);
        Assert.IsType<NotFoundResult>(await c.ResyncPointList("GHOST", default));
        pub.Verify(p => p.PublishAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ResyncPointList_Publishes_AndAudits()
    {
        var (c, _, pub, audit, _, _) = Build(Auth("admin"), ["GW001"]);

        var result = await c.ResyncPointList("GW001", default);

        Assert.IsType<AcceptedResult>(result);
        pub.Verify(p => p.PublishAsync("GW001", It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
        audit.Verify(a => a.RecordAsync(
            It.Is<AdminAuditRecord>(r =>
                r.SubjectType == "gateway" && r.Action == "resync-pointlist" && r.Result == AdminAuditResult.Success),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>
    /// Last-seen index double (#684). Hand-written rather than Moq because of the out parameter.
    /// Ready by default: an absent point has never reported.
    /// </summary>
    private sealed class FakeIndex : IPointLastSeenIndex
    {
        private readonly Dictionary<string, PointLastSeenEntry> _entries = new(StringComparer.Ordinal);

        public PointLastSeenIndexState State { get; set; } = PointLastSeenIndexState.Ready;
        public DateTimeOffset? LastSyncAt { get; set; }
        public int Count => _entries.Count;

        public FakeIndex Set(string pointId, string? lastSeen)
        {
            _entries[pointId] = new PointLastSeenEntry(
                pointId, lastSeen is null ? null : DateTimeOffset.Parse(lastSeen), 1, "number");
            return this;
        }

        public bool TryGet(string pointId, out PointLastSeenEntry entry)
        {
            if (_entries.TryGetValue(pointId, out var found))
            {
                entry = found;
                return true;
            }
            entry = null!;
            return false;
        }
    }

    private static GatewayPointEntry[] Points(params string[] ids) =>
        ids.Select(id => new GatewayPointEntry { PointId = id }).ToArray();

    private static async Task<GatewayAdminView> GetView(GatewaysController c, string id = "GW001")
    {
        var ok = Assert.IsType<OkObjectResult>(await c.Get(id, default));
        return Assert.IsType<GatewayAdminView>(ok.Value);
    }

    [Fact]
    public async Task List_LastTelemetryAt_IsNull_WhenNoPointsHaveReported()
    {
        // Ready index with no entry for either point → derived last-seen is null (#181 Phase 2).
        var (c, twin, _, _, _, _) = Build(Auth("admin"), ["GW001"]);
        twin.Setup(t => t.ListGatewayPointList("GW001")).ReturnsAsync(Points("p1", "p2"));

        var ok = Assert.IsType<OkObjectResult>(await c.List(default));
        var gw = Assert.Single(Assert.IsAssignableFrom<IReadOnlyList<GatewayAdminView>>(ok.Value));
        Assert.Null(gw.LastTelemetryAt);
    }

    [Fact]
    public async Task List_LastTelemetryAt_IsTheMaxTimestampAcrossThePoints()
    {
        // p1 reported at 00:00, p2 at 00:05 → last-seen is the newer of the two.
        var index = new FakeIndex()
            .Set("p1", "2026-07-18T00:00:00Z")
            .Set("p2", "2026-07-18T00:05:00Z");
        var (c, twin, _, _, _, _) = Build(Auth("admin"), ["GW001"], index);
        twin.Setup(t => t.ListGatewayPointList("GW001")).ReturnsAsync(Points("p1", "p2"));

        var ok = Assert.IsType<OkObjectResult>(await c.List(default));
        var gw = Assert.Single(Assert.IsAssignableFrom<IReadOnlyList<GatewayAdminView>>(ok.Value));
        Assert.NotNull(gw.LastTelemetryAt);
        Assert.Equal(
            DateTimeOffset.Parse("2026-07-18T00:05:00Z"),
            DateTimeOffset.Parse(gw.LastTelemetryAt!));
    }

    [Theory]
    [InlineData(PointLastSeenIndexState.Ready)]
    [InlineData(PointLastSeenIndexState.Degraded)]
    public async Task Get_LastTelemetryAt_ComesFromTheIndexAlone_OnceItHasReplayed(PointLastSeenIndexState state)
    {
        // #684: the reported point is answered from memory, and the silent ones (never reported — e.g. a
        // release point) are NOT asked through the latest query, whose Hot-KV miss scans the Parquet lake.
        var index = new FakeIndex { State = state }.Set("p1", "2026-12-01T10:00:00Z");
        var (c, twin, _, _, telemetry, _) = Build(Auth("admin"), ["GW001"], index);
        twin.Setup(t => t.ListGatewayPointList("GW001")).ReturnsAsync(Points("p1", "silent-1", "silent-2"));

        var gw = await GetView(c);

        Assert.Equal(DateTimeOffset.Parse("2026-12-01T10:00:00Z"), DateTimeOffset.Parse(gw.LastTelemetryAt!));
        telemetry.Verify(t => t.QueryAsync(It.IsAny<TelemetryQueryRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Get_LastTelemetryAt_IgnoresAnEntryWithoutATimestamp()
    {
        var index = new FakeIndex().Set("p1", null).Set("p2", "2026-12-01T10:00:00Z");
        var (c, twin, _, _, _, _) = Build(Auth("admin"), ["GW001"], index);
        twin.Setup(t => t.ListGatewayPointList("GW001")).ReturnsAsync(Points("p1", "p2"));

        var gw = await GetView(c);

        Assert.Equal(DateTimeOffset.Parse("2026-12-01T10:00:00Z"), DateTimeOffset.Parse(gw.LastTelemetryAt!));
    }

    [Fact]
    public async Task Get_LastTelemetryAt_WhileWarming_AsksOnlyThePointsTheIndexHasNotSeen()
    {
        // Warming: an absence may only mean "not replayed yet", so those points still go through the
        // latest query; a point the index already holds does not.
        var index = new FakeIndex { State = PointLastSeenIndexState.Warming }.Set("p1", "2026-12-01T10:00:00Z");
        var (c, twin, _, _, telemetry, _) = Build(Auth("admin"), ["GW001"], index);
        twin.Setup(t => t.ListGatewayPointList("GW001")).ReturnsAsync(Points("p1", "p2"));
        telemetry.Setup(t => t.QueryAsync(
                It.Is<TelemetryQueryRequest>(r => r.PointId == "p2" && r.Latest), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new ValidTelemetryData { Datetime = "2026-12-01T10:05:00Z", Value = 2 }]);

        var gw = await GetView(c);

        Assert.Equal(DateTimeOffset.Parse("2026-12-01T10:05:00Z"), DateTimeOffset.Parse(gw.LastTelemetryAt!));
        telemetry.Verify(t => t.QueryAsync(
            It.Is<TelemetryQueryRequest>(r => r.PointId == "p1"), It.IsAny<CancellationToken>()), Times.Never);
        telemetry.Verify(t => t.QueryAsync(
            It.Is<TelemetryQueryRequest>(r => r.PointId == "p2"), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task List_Connected_IsFalse_WhenNoHeartbeat()
    {
        // Default status mock returns no heartbeat → not observably connected (#230/ADR-0004).
        var (c, _, _, _, _, _) = Build(Auth("admin"), ["GW001"]);
        var ok = Assert.IsType<OkObjectResult>(await c.List(default));
        var gw = Assert.Single(Assert.IsAssignableFrom<IReadOnlyList<GatewayAdminView>>(ok.Value));
        Assert.False(gw.Connected);
    }

    [Fact]
    public async Task List_Connected_IsTrue_WhenHeartbeatPresent()
    {
        // A live heartbeat entry for the gateway → Connected true, independent of last-seen telemetry.
        var (c, _, _, _, _, connStatus) = Build(Auth("admin"), ["GW001"]);
        connStatus.Setup(s => s.GetAsync("GW001", It.IsAny<CancellationToken>()))
            .ReturnsAsync(GatewayConnectionLookup.Live(new GatewayConnectionStatus("replica-a", DateTimeOffset.UtcNow)));

        var ok = Assert.IsType<OkObjectResult>(await c.List(default));
        var gw = Assert.Single(Assert.IsAssignableFrom<IReadOnlyList<GatewayAdminView>>(ok.Value));
        Assert.True(gw.Connected);
    }

    /// <summary>
    /// #463: 接続状態を読めなかったときは「未接続」と言い切らない。KV の不調で全ゲートウェイが
    /// 一斉に未接続バッジになると、運用者は存在しない障害を追いかける。
    /// </summary>
    [Fact]
    public async Task List_Connected_IsNull_WhenTheHeartbeatCannotBeRead()
    {
        var (c, _, _, _, _, connStatus) = Build(Auth("admin"), ["GW001"]);
        connStatus.Setup(s => s.GetAsync("GW001", It.IsAny<CancellationToken>()))
            .ReturnsAsync(GatewayConnectionLookup.Unknown);

        var ok = Assert.IsType<OkObjectResult>(await c.List(default));
        var gw = Assert.Single(Assert.IsAssignableFrom<IReadOnlyList<GatewayAdminView>>(ok.Value));
        Assert.Null(gw.Connected);
    }

    // ── PointlistSynced tri-state (#230 Phase 2b) ───────────────────────────────

    private static readonly GatewayPointEntry[] TwoPoints =
    [
        new GatewayPointEntry { PointId = "p1" },
        new GatewayPointEntry { PointId = "p2" },
    ];

    [Fact]
    public async Task List_PointlistSynced_IsNull_WhenGatewayReportsNoAppliedRevision()
    {
        // Connected but no applied revision reported (old gateway / not yet reported) → unknown (null).
        var (c, twin, _, _, _, connStatus) = Build(Auth("admin"), ["GW001"]);
        twin.Setup(t => t.ListGatewayPointList("GW001")).ReturnsAsync(TwoPoints);
        connStatus.Setup(s => s.GetAsync("GW001", It.IsAny<CancellationToken>()))
            .ReturnsAsync(GatewayConnectionLookup.Live(
                new GatewayConnectionStatus("replica-a", DateTimeOffset.UtcNow, AppliedRevision: null)));

        var ok = Assert.IsType<OkObjectResult>(await c.List(default));
        var gw = Assert.Single(Assert.IsAssignableFrom<IReadOnlyList<GatewayAdminView>>(ok.Value));
        Assert.Null(gw.PointlistSynced);
    }

    [Fact]
    public async Task List_PointlistSynced_IsTrue_WhenAppliedRevisionMatchesTwin()
    {
        var (c, twin, _, _, _, connStatus) = Build(Auth("admin"), ["GW001"]);
        twin.Setup(t => t.ListGatewayPointList("GW001")).ReturnsAsync(TwoPoints);
        var authoritative = PointListEtag.Compute(TwoPoints);
        connStatus.Setup(s => s.GetAsync("GW001", It.IsAny<CancellationToken>()))
            .ReturnsAsync(GatewayConnectionLookup.Live(
                new GatewayConnectionStatus("replica-a", DateTimeOffset.UtcNow, authoritative)));

        var ok = Assert.IsType<OkObjectResult>(await c.List(default));
        var gw = Assert.Single(Assert.IsAssignableFrom<IReadOnlyList<GatewayAdminView>>(ok.Value));
        Assert.Equal(authoritative, gw.Revision);
        Assert.True(gw.PointlistSynced);
    }

    [Fact]
    public async Task List_PointlistSynced_IsFalse_WhenAppliedRevisionDiffersFromTwin()
    {
        var (c, twin, _, _, _, connStatus) = Build(Auth("admin"), ["GW001"]);
        twin.Setup(t => t.ListGatewayPointList("GW001")).ReturnsAsync(TwoPoints);
        connStatus.Setup(s => s.GetAsync("GW001", It.IsAny<CancellationToken>()))
            .ReturnsAsync(GatewayConnectionLookup.Live(
                new GatewayConnectionStatus("replica-a", DateTimeOffset.UtcNow, "\"sha256:stale\"")));

        var ok = Assert.IsType<OkObjectResult>(await c.List(default));
        var gw = Assert.Single(Assert.IsAssignableFrom<IReadOnlyList<GatewayAdminView>>(ok.Value));
        Assert.False(gw.PointlistSynced);
    }
}
