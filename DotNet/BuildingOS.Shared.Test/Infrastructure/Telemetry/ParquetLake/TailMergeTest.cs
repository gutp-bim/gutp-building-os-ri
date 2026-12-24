using BuildingOS.Shared.Infrastructure.Telemetry;
using BuildingOS.Shared.Infrastructure.Telemetry.ParquetLake;

namespace BuildingOS.Shared.Test.Infrastructure.Telemetry.ParquetLake;

/// <summary>Tests for TailMergePolicy (pure) and TailMergedTelemetryStore (#220).</summary>
public class TailMergeTest
{
    // ── TailMergePolicy ────────────────────────────────────────────────────

    [Fact]
    public void ShouldMergeTail_WhenEndWithinLookback_ReturnsTrue()
    {
        var now = new DateTime(2026, 6, 13, 10, 0, 0, DateTimeKind.Utc);
        var end = now.AddSeconds(-100);
        Assert.True(TailMergePolicy.ShouldMergeTail(end, now, lookbackSec: 900));
    }

    [Fact]
    public void ShouldMergeTail_WhenEndOutsideLookback_ReturnsFalse()
    {
        var now = new DateTime(2026, 6, 13, 10, 0, 0, DateTimeKind.Utc);
        var end = now.AddSeconds(-1000); // > 900s
        Assert.False(TailMergePolicy.ShouldMergeTail(end, now, lookbackSec: 900));
    }

    [Fact]
    public void ShouldMergeTail_WhenEndInFuture_ReturnsTrue()
    {
        var now = new DateTime(2026, 6, 13, 10, 0, 0, DateTimeKind.Utc);
        var end = now.AddSeconds(10);
        Assert.True(TailMergePolicy.ShouldMergeTail(end, now, lookbackSec: 900));
    }

    [Fact]
    public void ShouldMergeTail_WhenLookbackZeroOrNegative_ReturnsFalse()
    {
        var now = new DateTime(2026, 6, 13, 10, 0, 0, DateTimeKind.Utc);
        Assert.False(TailMergePolicy.ShouldMergeTail(now.AddSeconds(-1), now, lookbackSec: 0));
        Assert.False(TailMergePolicy.ShouldMergeTail(now.AddSeconds(-1), now, lookbackSec: -1));
    }

    // ── TailMergedTelemetryStore ────────────────────────────────────────────

    private static ValidTelemetryData Row(string id, double v, DateTime t) => new()
    {
        Id = id, PointId = "p1", Building = "B", DeviceId = "D", Name = "temp",
        Value = v, Datetime = t.ToString("O"),
    };

    [Fact]
    public async Task QueryAsync_WhenEndFarInPast_SkipsTailMerge()
    {
        var lakeRows = new[] { Row("a", 1.0, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)) };
        var inner = new FixedStore(lakeRows);
        var tailReader = new CountingTailReader(Array.Empty<ValidTelemetryData>());
        var store = new TailMergedTelemetryStore(inner, tailReader, new TailMergeOptions { LookbackSec = 900 });

        var end = DateTime.UtcNow.AddDays(-1); // far past
        await store.QueryAsync("p1", end.AddHours(-1), end);

        Assert.Equal(0, tailReader.CallCount);
    }

    [Fact]
    public async Task QueryAsync_WhenEndRecent_MergesTailRows()
    {
        var now = DateTime.UtcNow;
        var lakeRow = Row("a", 1.0, now.AddMinutes(-10));
        var tailRow = Row("b", 2.0, now.AddSeconds(-30));
        var inner = new FixedStore(new[] { lakeRow });
        var tailReader = new CountingTailReader(new[] { tailRow });
        var store = new TailMergedTelemetryStore(inner, tailReader, new TailMergeOptions { LookbackSec = 900 });

        var result = await store.QueryAsync("p1", now.AddHours(-1), now);

        Assert.Equal(1, tailReader.CallCount);
        Assert.Equal(2, result.Length);
    }

    [Fact]
    public async Task QueryAsync_TailDuplicatesLake_DeduplicatedById()
    {
        var now = DateTime.UtcNow;
        var t = now.AddMinutes(-5);
        var lakeRow = Row("dup-id", 1.0, t);
        var tailRow = Row("dup-id", 1.0, t); // same id — tail duplicate
        var inner = new FixedStore(new[] { lakeRow });
        var tailReader = new CountingTailReader(new[] { tailRow });
        var store = new TailMergedTelemetryStore(inner, tailReader, new TailMergeOptions { LookbackSec = 900 });

        var result = await store.QueryAsync("p1", now.AddHours(-1), now);

        Assert.Single(result);
    }

    [Fact]
    public async Task QueryAsync_WhenTailFails_DegradeToLakeOnlyResult()
    {
        var now = DateTime.UtcNow;
        var lakeRow = Row("a", 1.0, now.AddMinutes(-10));
        var inner = new FixedStore(new[] { lakeRow });
        var tailReader = new FailingTailReader();
        var store = new TailMergedTelemetryStore(inner, tailReader, new TailMergeOptions { LookbackSec = 900 });

        var result = await store.QueryAsync("p1", now.AddHours(-1), now);

        Assert.Single(result);
        Assert.Equal("a", result[0].Id);
    }

    [Fact]
    public async Task QueryLatestAsync_DelegatesDirectlyToInner()
    {
        var latest = Row("x", 42.0, DateTime.UtcNow);
        var inner = new FixedStore(Array.Empty<ValidTelemetryData>(), latest);
        var tailReader = new CountingTailReader(Array.Empty<ValidTelemetryData>());
        var store = new TailMergedTelemetryStore(inner, tailReader, new TailMergeOptions { LookbackSec = 900 });

        var result = await store.QueryLatestAsync("p1");

        Assert.Equal("x", result!.Id);
        Assert.Equal(0, tailReader.CallCount); // tail not involved in latest
    }

    /// <summary>#510: the lake half of a multi-point read is one scan; the tail is merged per point.</summary>
    [Fact]
    public async Task QueryMultiAsync_ReadsTheLakeOnce_AndMergesTheTailPerPoint()
    {
        var now = DateTime.UtcNow;
        var inner = new MultiStore(new Dictionary<string, ValidTelemetryData[]>
        {
            ["p1"] = [Row("a", 1.0, now.AddMinutes(-10))],
        });
        var tailP2 = Row("c", 3.0, now.AddSeconds(-20));
        tailP2.PointId = "p2";
        var tailReader = new CountingTailReader([Row("b", 2.0, now.AddSeconds(-30)), tailP2]);
        var store = new TailMergedTelemetryStore(inner, tailReader, new TailMergeOptions { LookbackSec = 900 });

        var result = await store.QueryMultiAsync(["p1", "p2"], now.AddHours(-1), now);

        Assert.Equal(1, inner.MultiCalls);
        Assert.Equal(0, inner.SingleCalls);
        Assert.Equal(1, tailReader.CallCount); // one stream scan for the whole batch
        Assert.Equal(2, result["p1"].Length);
        Assert.Equal("c", Assert.Single(result["p2"]).Id);
    }

    /// <summary>
    /// The tail decision is taken when the request arrives: a lake scan slow enough to age `end` out
    /// of the lookback must not drop the unflushed rows (Codex on #510).
    /// </summary>
    [Fact]
    public async Task QueryMultiAsync_DecidesTailEligibilityBeforeTheLakeScan()
    {
        var now = DateTime.UtcNow;
        var inner = new SlowMultiStore(TimeSpan.FromMilliseconds(1500));
        var tailReader = new CountingTailReader([Row("b", 2.0, now)]);
        var store = new TailMergedTelemetryStore(inner, tailReader, new TailMergeOptions { LookbackSec = 1 });

        var result = await store.QueryMultiAsync(["p1"], now.AddMinutes(-5), now);

        Assert.Equal(1, tailReader.CallCount);
        Assert.Single(result["p1"]);
    }

    [Fact]
    public async Task QueryMultiAsync_InnerWithoutMultiSupport_ReadsPerPoint()
    {
        var inner = new FixedStore([Row("a", 1.0, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc))]);
        var store = new TailMergedTelemetryStore(inner, new CountingTailReader([]), new TailMergeOptions { LookbackSec = 900 });

        var end = DateTime.UtcNow.AddDays(-1);
        var result = await store.QueryMultiAsync(["p1", "p2"], end.AddHours(-1), end);

        Assert.Single(result["p1"]);
        Assert.Single(result["p2"]);
    }

    /// <summary>
    /// #722: the tail holds what arrived recently, so its start is counted back from now when `end` is
    /// in the future. Counting from `end` skipped the unflushed rows without an error.
    /// </summary>
    [Theory]
    [InlineData(false, 14)]
    [InlineData(false, 24 * 60)]
    [InlineData(true, 14)]
    [InlineData(true, 24 * 60)]
    public async Task Query_WhenEndInFuture_ReadsTheTailFromNowMinusLookback(bool multi, int minutesAhead)
    {
        var before = DateTime.UtcNow;
        var tailReader = new CountingTailReader([Row("b", 2.0, before.AddMinutes(-5))]);
        var store = new TailMergedTelemetryStore(
            new FixedStore([]), tailReader, new TailMergeOptions { LookbackSec = 900 });

        var result = await QueryOne(store, multi, before.AddHours(-1), before.AddMinutes(minutesAhead));

        Assert.InRange(tailReader.LastSince!.Value, before.AddSeconds(-900), DateTime.UtcNow.AddSeconds(-900));
        Assert.Equal("b", Assert.Single(result).Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Query_WhenEndInPast_ReadsTheTailFromEndMinusLookback(bool multi)
    {
        var end = DateTime.UtcNow.AddMinutes(-5);
        var tailReader = new CountingTailReader([]);
        var store = new TailMergedTelemetryStore(
            new FixedStore([]), tailReader, new TailMergeOptions { LookbackSec = 900 });

        await QueryOne(store, multi, end.AddHours(-1), end);

        Assert.Equal(end.AddSeconds(-900), tailReader.LastSince);
    }

    /// <summary>#722: tail rows obey the same inclusive [start, end] range as the lake scan.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Query_DropsTailRowsOutsideTheRange(bool multi)
    {
        var end = DateTime.UtcNow.AddMinutes(-2);
        var start = end.AddMinutes(-5);
        var noTime = Row("no-time", 9.0, end);
        noTime.Datetime = "not a timestamp";
        var tailReader = new CountingTailReader(
        [
            Row("before", 1.0, start.AddTicks(-1)),
            Row("at-start", 2.0, start),
            Row("at-end", 3.0, end),
            Row("after", 4.0, end.AddTicks(1)),
            noTime,
        ]);
        var store = new TailMergedTelemetryStore(
            new FixedStore([]), tailReader, new TailMergeOptions { LookbackSec = 900 });

        var result = await QueryOne(store, multi, start, end);

        Assert.Equal(["at-start", "at-end"], result.Select(r => r.Id));
    }

    private static async Task<ValidTelemetryData[]> QueryOne(
        TailMergedTelemetryStore store, bool multi, DateTime start, DateTime end)
        => multi
            ? (await store.QueryMultiAsync(["p1"], start, end))["p1"]
            : await store.QueryAsync("p1", start, end);

    // ── Helpers ─────────────────────────────────────────────────────────────

    private sealed class FixedStore : IWarmTelemetryStore
    {
        private readonly ValidTelemetryData[] _rows;
        private readonly ValidTelemetryData? _latest;
        public FixedStore(ValidTelemetryData[] rows, ValidTelemetryData? latest = null) { _rows = rows; _latest = latest; }
        public Task<ValidTelemetryData[]> QueryAsync(string pid, DateTime start, DateTime end, CancellationToken ct = default) => Task.FromResult(_rows);
        public Task<ValidTelemetryData?> QueryLatestAsync(string pid, CancellationToken ct = default) => Task.FromResult(_latest);
    }

    private sealed class MultiStore(Dictionary<string, ValidTelemetryData[]> rows) : IWarmTelemetryStore, IMultiPointTelemetryStore
    {
        public int MultiCalls { get; private set; }
        public int SingleCalls { get; private set; }
        public Task<ValidTelemetryData[]> QueryAsync(string pid, DateTime start, DateTime end, CancellationToken ct = default)
        {
            SingleCalls++;
            return Task.FromResult(rows.GetValueOrDefault(pid, []));
        }
        public Task<ValidTelemetryData?> QueryLatestAsync(string pid, CancellationToken ct = default) => Task.FromResult<ValidTelemetryData?>(null);
        public Task<Dictionary<string, ValidTelemetryData[]>> QueryMultiAsync(string[] ids, DateTime start, DateTime end, CancellationToken ct = default)
        {
            MultiCalls++;
            return Task.FromResult(ids.Where(rows.ContainsKey).ToDictionary(id => id, id => rows[id]));
        }
    }

    private sealed class SlowMultiStore(TimeSpan delay) : IWarmTelemetryStore, IMultiPointTelemetryStore
    {
        public Task<ValidTelemetryData[]> QueryAsync(string pid, DateTime start, DateTime end, CancellationToken ct = default) => Task.FromResult(Array.Empty<ValidTelemetryData>());
        public Task<ValidTelemetryData?> QueryLatestAsync(string pid, CancellationToken ct = default) => Task.FromResult<ValidTelemetryData?>(null);
        public async Task<Dictionary<string, ValidTelemetryData[]>> QueryMultiAsync(string[] ids, DateTime start, DateTime end, CancellationToken ct = default)
        {
            await Task.Delay(delay, ct);
            return [];
        }
    }

    private sealed class CountingTailReader : IJetStreamTailReader
    {
        private readonly ValidTelemetryData[] _rows;
        public int CallCount { get; private set; }
        public DateTime? LastSince { get; private set; }
        public CountingTailReader(ValidTelemetryData[] rows) => _rows = rows;
        public Task<ValidTelemetryData[]> ReadSinceAsync(DateTime since, IReadOnlySet<string> pointIds, int maxMsgs, TimeSpan timeout, CancellationToken ct)
        {
            CallCount++;
            LastSince = since;
            return Task.FromResult(_rows.Where(r => r.PointId is not null && pointIds.Contains(r.PointId)).ToArray());
        }
    }

    private sealed class FailingTailReader : IJetStreamTailReader
    {
        public Task<ValidTelemetryData[]> ReadSinceAsync(DateTime since, IReadOnlySet<string> pointIds, int maxMsgs, TimeSpan timeout, CancellationToken ct)
            => throw new InvalidOperationException("NATS unavailable (simulated)");
    }
}
