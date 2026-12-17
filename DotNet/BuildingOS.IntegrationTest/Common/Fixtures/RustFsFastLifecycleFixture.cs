namespace BuildingOS.IntegrationTest.Common.Fixtures;

/// <summary>
/// A RustFS instance whose lifecycle clock is accelerated, so a <c>Days</c>-based expiry rule actually deletes
/// objects within seconds (#492). The knobs are RustFS's own TEST/DEBUG overrides — the same set its e2e suite uses:
/// <list type="bullet">
/// <item><c>RUSTFS_ILM_DEBUG_DAY_SECS</c>: one lifecycle "day" lasts this many seconds (only <c>Days</c> rules).</item>
/// <item><c>RUSTFS_SCANNER_CYCLE</c> / <c>RUSTFS_SCANNER_START_DELAY_SECS</c>: scan every second, starting at once.</item>
/// <item><c>RUSTFS_ILM_PROCESS_TIME</c>: run the expiry pass every second.</item>
/// </list>
/// Never set these on a real deployment: they accelerate deletion.
/// </summary>
public sealed class RustFsFastLifecycleFixture : MinioFixture
{
    /// <summary>Seconds per lifecycle "day" in this container.</summary>
    public const int DaySeconds = 2;

    public RustFsFastLifecycleFixture() : base(new Dictionary<string, string>
    {
        ["RUSTFS_ILM_DEBUG_DAY_SECS"] = DaySeconds.ToString(),
        ["RUSTFS_SCANNER_CYCLE"] = "1",
        ["RUSTFS_SCANNER_START_DELAY_SECS"] = "0",
        ["RUSTFS_ILM_PROCESS_TIME"] = "1",
    })
    { }
}
