using BuildingOS.Shared;
using BuildingOS.Shared.Domain.GatewayPointListCache;
using BuildingOS.Shared.Infrastructure;
using BuildingOs.ApiServer.GatewayProvisioning;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace BuildingOS.ApiServer.Test.GatewayProvisioning;

public class PointListMaterializerTest
{
    private static GatewayPointEntry Pt(string id) => new() { PointId = id, Unit = "C", Writable = false };

    private static (PointListMaterializer materializer, Mock<IDigitalTwinDatabase> db, Mock<IGatewayPointListCacheStore> cache)
        Build()
    {
        var db = new Mock<IDigitalTwinDatabase>();
        var cache = new Mock<IGatewayPointListCacheStore>();
        return (Materializer(db.Object, _ => cache.Object), db, cache);
    }

    /// <summary>Wired as in Startup: the store is scoped, like the DbContext it wraps.</summary>
    private static PointListMaterializer Materializer(
        IDigitalTwinDatabase db, Func<IServiceProvider, IGatewayPointListCacheStore> store)
    {
        var services = new ServiceCollection().AddLogging();
        services.AddSingleton(db);
        services.AddScoped(store);
        services.AddScoped<PointListMaterializer>();
        return services.BuildServiceProvider().CreateScope().ServiceProvider.GetRequiredService<PointListMaterializer>();
    }

    /// <summary>Refuses a second operation while one is running, as a DbContext does.</summary>
    private sealed class OneAtATimeStore(System.Collections.Concurrent.ConcurrentBag<string> saved) : IGatewayPointListCacheStore
    {
        private int _busy;

        public async Task UpsertAsync(
            string gatewayId, string etag, IReadOnlyList<GatewayPointEntry> entries, CancellationToken ct = default)
        {
            if (Interlocked.Exchange(ref _busy, 1) == 1)
                throw new InvalidOperationException("A second operation was started on this context instance");
            await Task.Delay(20, ct);
            saved.Add(gatewayId);
            Volatile.Write(ref _busy, 0);
        }

        public Task<GatewayPointListCacheEntry?> GetAsync(string gatewayId, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<bool> DeleteAsync(string gatewayId, CancellationToken ct = default) => throw new NotSupportedException();
    }

    [Fact]
    public async Task RebuildAllAsync_NeverSharesAStoreBetweenConcurrentRebuilds()
    {
        // #736: the store wraps a DbContext, which cannot run two operations at once.
        var gateways = Enumerable.Range(1, 20).Select(i => $"GW{i:000}").ToArray();
        var db = new Mock<IDigitalTwinDatabase>();
        db.Setup(d => d.ListGatewayIds()).ReturnsAsync(gateways);
        db.Setup(d => d.ListGatewayPointList(It.IsAny<string>())).ReturnsAsync([Pt("PT001")]);
        var saved = new System.Collections.Concurrent.ConcurrentBag<string>();

        await Materializer(db.Object, _ => new OneAtATimeStore(saved)).RebuildAllAsync(default);

        Assert.Equal(gateways, saved.Order());
    }

    [Fact]
    public async Task RebuildGatewayAsync_UpsertsTheLiveEntriesUnderTheirComputedEtag()
    {
        var (materializer, db, cache) = Build();
        var entries = new[] { Pt("PT001"), Pt("PT002") };
        db.Setup(d => d.ListGatewayPointList("GW001")).ReturnsAsync(entries);
        var expectedEtag = PointListEtag.Compute(entries);

        await materializer.RebuildGatewayAsync("GW001", default);

        cache.Verify(c => c.UpsertAsync(
            "GW001", expectedEtag,
            It.Is<IReadOnlyList<GatewayPointEntry>>(e => e.Select(x => x.PointId).SequenceEqual(new[] { "PT001", "PT002" })),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task RebuildAllAsync_RebuildsEveryGatewayTheTwinReports()
    {
        var (materializer, db, cache) = Build();
        db.Setup(d => d.ListGatewayIds()).ReturnsAsync(["GW001", "GW002"]);
        db.Setup(d => d.ListGatewayPointList("GW001")).ReturnsAsync([Pt("PT001")]);
        db.Setup(d => d.ListGatewayPointList("GW002")).ReturnsAsync([Pt("PT101"), Pt("PT102")]);

        await materializer.RebuildAllAsync(default);

        cache.Verify(c => c.UpsertAsync(
            "GW001", It.IsAny<string>(), It.IsAny<IReadOnlyList<GatewayPointEntry>>(), It.IsAny<CancellationToken>()),
            Times.Once);
        cache.Verify(c => c.UpsertAsync(
            "GW002", It.IsAny<string>(), It.IsAny<IReadOnlyList<GatewayPointEntry>>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task RebuildAllAsync_ContinuesPastOneGatewaysFailure()
    {
        var (materializer, db, cache) = Build();
        db.Setup(d => d.ListGatewayIds()).ReturnsAsync(["GW001", "GW002"]);
        db.Setup(d => d.ListGatewayPointList("GW001")).ThrowsAsync(new InvalidOperationException("twin unreachable"));
        db.Setup(d => d.ListGatewayPointList("GW002")).ReturnsAsync([Pt("PT101")]);

        // Must not throw — a single gateway's failure is logged and swallowed, not propagated to the
        // caller (a background sweep or an inline PATCH-triggered rebuild), and every other gateway
        // still gets rebuilt.
        await materializer.RebuildAllAsync(default);

        cache.Verify(c => c.UpsertAsync(
            "GW002", It.IsAny<string>(), It.IsAny<IReadOnlyList<GatewayPointEntry>>(), It.IsAny<CancellationToken>()),
            Times.Once);
        cache.Verify(c => c.UpsertAsync(
            "GW001", It.IsAny<string>(), It.IsAny<IReadOnlyList<GatewayPointEntry>>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }
}
