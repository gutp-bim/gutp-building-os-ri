using BuildingOS.IntegrationTest.Collections;
using BuildingOS.IntegrationTest.Common;
using BuildingOS.IntegrationTest.Common.Fixtures;
using BuildingOS.Shared;
using BuildingOS.Shared.Domain.GatewayPointListCache;
using BuildingOS.Shared.Domain.Grouping;
using BuildingOS.Shared.Infrastructure;
using BuildingOs.ApiServer.GatewayProvisioning;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace BuildingOS.IntegrationTest.Tests;

/// <summary>#736: the sweep saves several gateways at once through real, scoped DbContexts.</summary>
[Collection(Names.Postgres)]
public class PointListMaterializerPostgresTest(PostgresFixture postgres) : IntegrationTestBase
{
    [Fact]
    public async Task RebuildAll_SavesEveryGateway_OnTheFirstSweepAndOnTheNext()
    {
        var suffix = Guid.NewGuid().ToString("N");
        var gateways = Enumerable.Range(1, 20).Select(i => $"GW{i:000}-{suffix}").ToArray();
        var unit = "C";
        var twin = new Mock<IDigitalTwinDatabase>();
        twin.Setup(t => t.ListGatewayIds()).ReturnsAsync(gateways);
        twin.Setup(t => t.ListGatewayPointList(It.IsAny<string>()))
            .ReturnsAsync((string gw) => [new GatewayPointEntry { PointId = "PT-" + gw, Unit = unit, Writable = false }]);

        var services = new ServiceCollection().AddLogging();
        services.AddDbContext<RelationalDbContext>(options => options.UseNpgsql(postgres.ConnectionString));
        services.AddScoped<IGatewayPointListCacheStore, GatewayPointListCacheStore>();
        services.AddSingleton(twin.Object);
        services.AddScoped<IPointListMaterializer, PointListMaterializer>();
        await using var provider = services.BuildServiceProvider();
        await using (var scope = provider.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<RelationalDbContext>().Database.MigrateAsync();

        await SweepAsync(provider);
        var inserted = await EtagsAsync(provider, suffix);
        Assert.Equal(gateways, inserted.Keys.Order());

        unit = "F"; // the twin changed: every row must be updated, none left behind
        await SweepAsync(provider);
        var updated = await EtagsAsync(provider, suffix);
        Assert.Equal(gateways, updated.Keys.Order());
        Assert.All(gateways, gw => Assert.NotEqual(inserted[gw], updated[gw]));
    }

    private static async Task SweepAsync(ServiceProvider provider)
    {
        await using var scope = provider.CreateAsyncScope(); // one scope per sweep, as PointListMaterializerSweepService does
        await scope.ServiceProvider.GetRequiredService<IPointListMaterializer>().RebuildAllAsync();
    }

    private static async Task<Dictionary<string, string>> EtagsAsync(ServiceProvider provider, string suffix)
    {
        await using var scope = provider.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<RelationalDbContext>().GatewayPointListCacheEntries
            .AsNoTracking().Where(e => e.GatewayId.EndsWith(suffix)).ToDictionaryAsync(e => e.GatewayId, e => e.Etag);
    }
}
