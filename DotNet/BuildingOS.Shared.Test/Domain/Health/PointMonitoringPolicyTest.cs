using BuildingOS.Shared.Domain.Health;

namespace BuildingOS.Shared.Test.Domain.Health;

/// <summary>#635 / #720: which points data health judges at all.</summary>
public class PointMonitoringPolicyTest
{
    [Theory]
    [InlineData(false, null, true, null)]
    [InlineData(false, true, true, null)]
    [InlineData(false, false, false, NotMonitoredReason.DeclaredNoTelemetry)]
    [InlineData(true, null, false, NotMonitoredReason.ReleasePoint)]
    // A release point is a release point whatever else it declares.
    [InlineData(true, true, false, NotMonitoredReason.ReleasePoint)]
    [InlineData(true, false, false, NotMonitoredReason.ReleasePoint)]
    public void Resolve(bool isRelease, bool? reports, bool monitored, NotMonitoredReason? reason)
    {
        var m = PointMonitoringPolicy.Resolve(isRelease, reports);

        Assert.Equal(monitored, m.Monitored);
        Assert.Equal(reason, m.Reason);
    }

    [Theory]
    // #720: an explicit 0 (the twin's "0" or "-") is "no periodic interval".
    [InlineData(0f, false)]
    [InlineData(-0f, false)]
    // Undeclared and every other unusable value keep the system default threshold — they stay judged.
    [InlineData(null, true)]
    [InlineData(-1f, true)]
    [InlineData(float.NaN, true)]
    [InlineData(60f, true)]
    public void Resolve_Interval(float? interval, bool monitored)
    {
        var m = PointMonitoringPolicy.Resolve(isReleasePoint: false, reportsTelemetry: null, interval);

        Assert.Equal(monitored, m.Monitored);
        Assert.Equal(monitored ? null : NotMonitoredReason.NoPeriodicInterval, m.Reason);
    }

    [Theory]
    // The structural reasons win over the interval: a release point or a declared non-reporting point keeps its reason.
    [InlineData(true, null, NotMonitoredReason.ReleasePoint)]
    [InlineData(false, false, NotMonitoredReason.DeclaredNoTelemetry)]
    public void Resolve_IntervalZero_DoesNotHideAStructuralReason(bool isRelease, bool? reports, NotMonitoredReason reason)
    {
        Assert.Equal(reason, PointMonitoringPolicy.Resolve(isRelease, reports, 0f).Reason);
    }

    [Fact]
    public void Resolve_Point_ReadsItsInterval()
    {
        var point = new Point { DtId = "d", Id = "P", Name = "SP", Writable = true, Interval = 0f };

        Assert.Equal(new PointMonitoring(false, NotMonitoredReason.NoPeriodicInterval), PointMonitoringPolicy.Resolve(point));
    }

    [Fact]
    public void Writable_AloneDoesNotMatter()
    {
        var point = new Point { DtId = "d", Id = "P", Name = "AO", Writable = true };

        Assert.Equal(PointMonitoring.Yes, PointMonitoringPolicy.Resolve(point));
    }
}
