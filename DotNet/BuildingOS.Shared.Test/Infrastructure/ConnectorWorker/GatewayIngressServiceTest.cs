using BuildingOS.Shared.Infrastructure.Gateway;
using Google.Protobuf;
using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Text.Json;
using BuildingOS.ConnectorWorker.Connectors;
using BuildingOS.ConnectorWorker.Protos;
using BuildingOS.Shared.Entities;
using BuildingOS.Shared.Infrastructure.Telemetry;
using BuildingOS.Shared.Module;
using BuildingOS.Shared.Test.Infrastructure.ConnectorWorker.Fakes;
using Corvus.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace BuildingOS.Shared.Test.Infrastructure.ConnectorWorker;

public class GatewayIngressServiceTest
{
    private const string Validated = "building-os.validated.telemetry";
    private const string IngressInstrumentName = "building_os.ingress.messages";

    private static GatewayIngressService NewService(
        FakeIngressTelemetryBus bus,
        FakePointMetadataCache cache,
        GatewayIdentityOptions? identity = null,
        IngressHierarchyOptions? hierarchy = null,
        int? window = null,
        IngressMissingValueOptions? missingValue = null)
        => new(
            bus,
            cache,
            identity ?? new GatewayIdentityOptions(),
            hierarchy ?? new IngressHierarchyOptions(),
            NullLogger<GatewayIngressService>.Instance,
            publish: window is { } w ? new IngressPublishOptions { Window = w } : null,
            missingValue: missingValue);

    private static TelemetryFrame Frame(string gateway, string point, double value)
        => new() { GatewayId = gateway, PointId = point, ValueNum = value, Timestamp = "2026-11-07T00:00:00Z" };

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("condition not met");
            await Task.Delay(10);
        }
    }

    // ── Telemetry id = the reading, not its arrival (#625 S26) ────────────────

    [Fact]
    public async Task Id_TwoReadingsOfOnePointMicrosecondsApart_GetDistinctIds()
    {
        // Received back-to-back (same millisecond on the server) they used to share
        // {pointId}.{receive ms} and the lake's id de-dup dropped one of them.
        var bus = new FakeIngressTelemetryBus();
        var cache = new FakePointMetadataCache(new PointMetadata("PT001", "bldg-1", "Temp", "DEV001", "GW-ID"));
        var reader = new FakeStreamReader<TelemetryFrame>();
        reader.Push(new TelemetryFrame { GatewayId = "GW-ID", PointId = "PT001", ValueNum = 1, Timestamp = "2026-11-07T00:00:00.000001Z" });
        reader.Push(new TelemetryFrame { GatewayId = "GW-ID", PointId = "PT001", ValueNum = 2, Timestamp = "2026-11-07T00:00:00.000002Z" });
        reader.Complete();

        await NewService(bus, cache).RunAsync(reader, CancellationToken.None);

        var ids = bus.Published.Select(p => JsonDocument.Parse(p.Message).RootElement.GetProperty("telemetries")[0].GetProperty("id").GetString()).ToArray();
        Assert.Equal(2, ids.Distinct().Count());
        Assert.Equal("PT001.1794009600000001", ids[0]);
    }

    [Fact]
    public async Task Id_ReSentFrame_GetsTheSameId()
    {
        // A frame persisted but not counted in StreamAck (stream dropped mid-window) and re-sent by
        // the gateway must collapse in the lake instead of duplicating.
        var bus = new FakeIngressTelemetryBus();
        var cache = new FakePointMetadataCache(new PointMetadata("PT001", "bldg-1", "Temp", "DEV001", "GW-ID2"));
        var reader = new FakeStreamReader<TelemetryFrame>();
        for (var i = 0; i < 2; i++)
            reader.Push(new TelemetryFrame { GatewayId = "GW-ID2", PointId = "PT001", ValueNum = 5, Timestamp = "2026-11-07T09:00:00+09:00" });
        reader.Complete();

        await NewService(bus, cache).RunAsync(reader, CancellationToken.None);

        var ids = bus.Published.Select(p => JsonDocument.Parse(p.Message).RootElement.GetProperty("telemetries")[0].GetProperty("id").GetString()).ToArray();
        Assert.Equal(ids[0], ids[1]);
        Assert.Equal(GatewayIngressService.TelemetryId("PT001", DateTimeOffset.Parse("2026-11-07T00:00:00Z")), ids[0]);
    }

    // ── Publish window (#625 slice B) ────────────────────────────────────────

    [Fact]
    public async Task Window_AcceptsOnlyAckedFrames_FailureMidWindowDoesNotAffectOthers()
    {
        var bus = new FakeIngressTelemetryBus { HoldAcks = true };
        var cache = new FakePointMetadataCache(new PointMetadata("PT001", "bldg-1", "Temp", "DEV001", "GW-WIN"));
        var reader = new FakeStreamReader<TelemetryFrame>();
        for (var i = 0; i < 5; i++) reader.Push(Frame("GW-WIN", "PT001", i));
        reader.Complete();

        var (acceptedTask, results) = await RunCapturingResultsAsync("GW-WIN", async () =>
        {
            var run = NewService(bus, cache, window: 8).RunAsync(reader, CancellationToken.None);
            await WaitUntilAsync(() => bus.HeldCount == 5);
            bus.ReleaseNext();
            bus.ReleaseNext(new InvalidOperationException("ack failed"));
            bus.ReleaseNext();
            bus.ReleaseNext(new InvalidOperationException("ack failed"));
            bus.ReleaseNext();
            return await run;
        });

        Assert.Equal(3L, acceptedTask);
        Assert.Equal(3, results.Count(r => r == "published"));
        Assert.Equal(2, results.Count(r => r == "publish_failed"));
        Assert.Equal(5, bus.Published.Count);
    }

    [Fact]
    public async Task Window_FullWindowBlocksReading_UntilAnAckResolves()
    {
        var bus = new FakeIngressTelemetryBus { HoldAcks = true };
        var cache = new FakePointMetadataCache(new PointMetadata("PT001", "bldg-1", "Temp", "DEV001", "GW-BP"));
        var reader = new FakeStreamReader<TelemetryFrame>();
        for (var i = 0; i < 5; i++) reader.Push(Frame("GW-BP", "PT001", i));
        reader.Complete();

        var run = NewService(bus, cache, window: 2).RunAsync(reader, CancellationToken.None);

        await WaitUntilAsync(() => bus.Begun == 2);
        await Task.Delay(100);
        Assert.Equal(2, bus.Begun); // backpressure: the third publish waits for a slot

        Assert.True(bus.ReleaseNext());
        await WaitUntilAsync(() => bus.Begun == 3);
        Assert.Equal(3, bus.Begun);

        while (bus.ReleaseNext() || bus.Begun < 5) await Task.Delay(10);
        Assert.Equal(5L, await run);
    }

    [Fact]
    public async Task Window1_IsTheSerialLoop()
    {
        var bus = new FakeIngressTelemetryBus { HoldAcks = true };
        var cache = new FakePointMetadataCache(new PointMetadata("PT001", "bldg-1", "Temp", "DEV001", "GW-SER"));
        var reader = new FakeStreamReader<TelemetryFrame>();
        for (var i = 0; i < 3; i++) reader.Push(Frame("GW-SER", "PT001", i));
        reader.Complete();

        var run = NewService(bus, cache, window: 1).RunAsync(reader, CancellationToken.None);

        await WaitUntilAsync(() => bus.Begun == 1);
        await Task.Delay(100);
        Assert.Equal(1, bus.Begun);
        bus.ReleaseNext();
        await WaitUntilAsync(() => bus.Begun == 2);
        bus.ReleaseNext();
        await WaitUntilAsync(() => bus.Begun == 3);
        bus.ReleaseNext();
        Assert.Equal(3L, await run);
    }

    [Fact]
    public async Task Window_Cancellation_DoesNotCountUnresolvedAcks()
    {
        var bus = new FakeIngressTelemetryBus { HoldAcks = true };
        var cache = new FakePointMetadataCache(new PointMetadata("PT001", "bldg-1", "Temp", "DEV001", "GW-CXL"));
        var reader = new FakeStreamReader<TelemetryFrame>();
        for (var i = 0; i < 3; i++) reader.Push(Frame("GW-CXL", "PT001", i));
        using var cts = new CancellationTokenSource();

        var (_, results) = await RunCapturingResultsAsync("GW-CXL", async () =>
        {
            var run = NewService(bus, cache, window: 8).RunAsync(reader, cts.Token);
            await WaitUntilAsync(() => bus.HeldCount == 3);
            bus.ReleaseNext(); // one ack lands before the cut
            await WaitUntilAsync(() => bus.HeldCount == 2);
            await Task.Delay(50);
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
            // Late outcomes after the stream is gone must neither count nor crash.
            bus.ReleaseNext(new InvalidOperationException("late failure"));
            bus.ReleaseNext();
            return 0L;
        });

        Assert.Equal(1, results.Count(r => r == "published"));
        Assert.DoesNotContain("publish_failed", results);
    }

    [Fact]
    public async Task Window_CompletesInPublishOrder_EvenWhenAcksArriveOutOfOrder()
    {
        // Codex review on #629: the hot-store put used to run inside each ack task, so with
        // coalescing off an older frame could overwrite a newer latest value.
        var bus = new FakeIngressTelemetryBus { HoldAcks = true };
        var cache = new FakePointMetadataCache(new PointMetadata("PT001", "bldg-1", "Temp", "DEV001", "GW-ORD"));
        var reader = new FakeStreamReader<TelemetryFrame>();
        for (var i = 0; i < 4; i++) reader.Push(Frame("GW-ORD", "PT001", i));
        reader.Complete();

        var run = NewService(bus, cache, window: 8).RunAsync(reader, CancellationToken.None);
        await WaitUntilAsync(() => bus.HeldCount == 4);
        while (bus.ReleaseNewest()) { } // acks resolve 3, 2, 1, 0

        Assert.Equal(4L, await run);
        var values = bus.Completed.Select(m => JsonDocument.Parse(m).RootElement.GetProperty("telemetries")[0].GetProperty("value").GetDouble()).ToArray();
        Assert.Equal(new[] { 0d, 1d, 2d, 3d }, values);
    }

    [Fact]
    public async Task Window_UnserializableFrame_IsNotAccepted_AndTheStreamContinues()
    {
        // Codex review on #629: NaN cannot be written as JSON; the frame must be counted as
        // publish_failed (as before #625), not end the stream.
        var bus = new FakeIngressTelemetryBus();
        var cache = new FakePointMetadataCache(new PointMetadata("PT001", "bldg-1", "Temp", "DEV001", "GW-NAN"));
        var reader = new FakeStreamReader<TelemetryFrame>();
        reader.Push(new TelemetryFrame { GatewayId = "GW-NAN", PointId = "PT001", ValueNum = double.NaN, Timestamp = "2026-11-07T00:00:00Z" });
        reader.Push(Frame("GW-NAN", "PT001", 1));
        reader.Complete();

        var (accepted, results) = await RunCapturingResultsAsync("GW-NAN", () => NewService(bus, cache, window: 8).RunAsync(reader, CancellationToken.None));

        Assert.Equal(1L, accepted);
        Assert.Equal(new[] { "publish_failed", "published" }, results);
    }

    [Fact]
    public async Task Window_SerialTransportStaysCorrect_ThroughTheDefaultBeginPublish()
    {
        // A bus that only implements PublishAsync (the interface default wraps it) still works under
        // a windowed caller: every frame is acked by the time BeginPublishAsync returns.
        var bus = new FakeIngressTelemetryBus();
        var cache = new FakePointMetadataCache(new PointMetadata("PT001", "bldg-1", "Temp", "DEV001", "GW-DEF"));
        var reader = new FakeStreamReader<TelemetryFrame>();
        for (var i = 0; i < 50; i++) reader.Push(Frame("GW-DEF", "PT001", i));
        reader.Complete();

        Assert.Equal(50L, await NewService(bus, cache, window: 16).RunAsync(reader, CancellationToken.None));
        Assert.Equal(50, bus.Published.Count);
    }

    [Theory]
    [InlineData(null, 128)]
    [InlineData("1", 1)]
    [InlineData("64", 64)]
    [InlineData("0", 128)]
    [InlineData("-3", 128)]
    [InlineData("abc", 128)]
    public void PublishOptions_Parse(string? raw, int expected)
        => Assert.Equal(expected, IngressPublishOptions.Parse(raw).Window);

    [Fact]
    public async Task StreamTelemetry_SizeRejectionIsNotAccepted_AndNextFrameContinues()
    {
        var bus = new FakeIngressTelemetryBus { NextFailure = new TelemetrySizeLimitException("data", 1025, 1024) };
        var cache = new FakePointMetadataCache(new PointMetadata("PT001", "bldg-1", "Temp", "DEV001", "GW-SIZE"));
        var reader = new FakeStreamReader<TelemetryFrame>();
        for (var i = 0; i < 2; i++)
            reader.Push(new TelemetryFrame { GatewayId = "GW-SIZE", PointId = "PT001", ValueNum = i, Timestamp = "2026-10-24T00:00:00Z" });
        reader.Complete();
        var (accepted, results) = await RunCapturingResultsAsync("GW-SIZE", () => NewService(bus, cache).RunAsync(reader, CancellationToken.None));
        Assert.Equal(1, accepted);
        Assert.Equal(new[] { "size_exceeded", "published" }, results);
        Assert.Single(bus.Published);
    }

    [Fact]
    public async Task StreamTelemetry_KnownPoint_PublishesEnrichedValidatedTelemetry()
    {
        var bus = new FakeIngressTelemetryBus();
        var cache = new FakePointMetadataCache(
            new PointMetadata("PT001", Building: "bldg-1", Name: "Room Temp", DeviceId: "DEV001", GatewayId: "GW001"));
        var reader = new FakeStreamReader<TelemetryFrame>();
        reader.Push(new TelemetryFrame { GatewayId = "GW001", PointId = "PT001", ValueNum = 23.5, Timestamp = "2025-01-15T12:00:00Z" });
        reader.Complete();

        var accepted = await NewService(bus, cache).RunAsync(reader, CancellationToken.None);

        Assert.Equal(1L, accepted);
        var published = Assert.Single(bus.Published);
        Assert.Equal(Validated, published.Subject);
        Assert.True(ValidMessage.Parse(published.Message).IsValid());

        using var doc = JsonDocument.Parse(published.Message);
        var entity = doc.RootElement.GetProperty("telemetries")[0];
        Assert.Equal("PT001", entity.GetProperty("point_id").GetString());
        Assert.Equal(23.5, entity.GetProperty("value").GetDouble(), precision: 4);
        Assert.Equal("bldg-1", entity.GetProperty("building").GetString());
        Assert.Equal("GW001", entity.GetProperty("data").GetProperty("gatewayId").GetString());
    }

    [Fact]
    public async Task StreamTelemetry_StringValue_PublishesStringTelemetry()
    {
        // #152: a string/status reading rides the oneof value_str and lands as a JSON string `value`.
        var bus = new FakeIngressTelemetryBus();
        var cache = new FakePointMetadataCache(
            new PointMetadata("PT001", Building: "bldg-1", Name: "Fan Mode", DeviceId: "DEV001", GatewayId: "GW001"));
        var reader = new FakeStreamReader<TelemetryFrame>();
        reader.Push(new TelemetryFrame { GatewayId = "GW001", PointId = "PT001", ValueStr = "auto", Timestamp = "2025-01-15T12:00:00Z" });
        reader.Complete();

        var accepted = await NewService(bus, cache).RunAsync(reader, CancellationToken.None);

        Assert.Equal(1L, accepted);
        var published = Assert.Single(bus.Published);
        Assert.True(ValidMessage.Parse(published.Message).IsValid());
        using var doc = JsonDocument.Parse(published.Message);
        var value = doc.RootElement.GetProperty("telemetries")[0].GetProperty("value");
        Assert.Equal(JsonValueKind.String, value.ValueKind);
        Assert.Equal("auto", value.GetString());
    }

    [Fact]
    public async Task StreamTelemetry_BoolValue_PublishesBooleanTelemetry()
    {
        // #152: a boolean state reading rides the oneof value_bool and lands as a JSON boolean `value`.
        var bus = new FakeIngressTelemetryBus();
        var cache = new FakePointMetadataCache(
            new PointMetadata("PT001", Building: "bldg-1", Name: "Fan Run", DeviceId: "DEV001", GatewayId: "GW001"));
        var reader = new FakeStreamReader<TelemetryFrame>();
        reader.Push(new TelemetryFrame { GatewayId = "GW001", PointId = "PT001", ValueBool = true, Timestamp = "2025-01-15T12:00:00Z" });
        reader.Complete();

        var accepted = await NewService(bus, cache).RunAsync(reader, CancellationToken.None);

        Assert.Equal(1L, accepted);
        var published = Assert.Single(bus.Published);
        Assert.True(ValidMessage.Parse(published.Message).IsValid());
        using var doc = JsonDocument.Parse(published.Message);
        var value = doc.RootElement.GetProperty("telemetries")[0].GetProperty("value");
        Assert.Equal(JsonValueKind.True, value.ValueKind);
        Assert.True(value.GetBoolean());
    }

    [Fact]
    public async Task StreamTelemetry_NoValueCase_IsSkippedAsMissing_ByDefault()
    {
        // #663: a frame with no value case set is a missing reading, not a 0.0 — storing 0.0 makes a
        // missing room temperature read as 0 ℃ in history and the latest value. The default drops it
        // and counts it as no_value; the stream continues with the next frame.
        var bus = new FakeIngressTelemetryBus();
        var cache = new FakePointMetadataCache(
            new PointMetadata("PT001", "bldg-1", "Room Temp", "DEV001", "GW-NOVAL"));
        var reader = new FakeStreamReader<TelemetryFrame>();
        reader.Push(new TelemetryFrame { GatewayId = "GW-NOVAL", PointId = "PT001", Timestamp = "2026-11-07T00:00:00Z" }); // no value case set
        reader.Push(Frame("GW-NOVAL", "PT001", 21.5));
        reader.Complete();

        var (accepted, results) = await RunCapturingResultsAsync("GW-NOVAL",
            () => NewService(bus, cache).RunAsync(reader, CancellationToken.None));

        Assert.Equal(1L, accepted);
        Assert.Contains("no_value", results);
        using var doc = JsonDocument.Parse(Assert.Single(bus.Published).Message);
        Assert.Equal(21.5, doc.RootElement.GetProperty("telemetries")[0].GetProperty("value").GetDouble(), precision: 6);
    }

    [Fact]
    public async Task StreamTelemetry_NoValueCase_IsSkippedBeforeTheTwinLookup()
    {
        // The value check needs nothing from the twin, so a value-less frame for an unknown point is
        // counted as no_value (the cheaper, more specific reason), not unknown_point.
        var bus = new FakeIngressTelemetryBus();
        var cache = new FakePointMetadataCache();
        var reader = new FakeStreamReader<TelemetryFrame>();
        reader.Push(new TelemetryFrame { GatewayId = "GW-NOVAL-ORDER", PointId = "PT-UNKNOWN" });
        reader.Complete();

        var (accepted, results) = await RunCapturingResultsAsync("GW-NOVAL-ORDER",
            () => NewService(bus, cache).RunAsync(reader, CancellationToken.None));

        Assert.Equal(0L, accepted);
        Assert.Equal(["no_value"], results);
        Assert.Empty(bus.Published);
    }

    [Fact]
    public async Task StreamTelemetry_NoValueCase_PublishesZero_UnderTheLegacyZeroPolicy()
    {
        // GRPC_INGRESS_MISSING_VALUE_POLICY=zero keeps the pre-#663 behaviour for a legacy numeric
        // gateway (pre-#152, no oneof) whose 0.0 reading proto3 left off the wire.
        var bus = new FakeIngressTelemetryBus();
        var cache = new FakePointMetadataCache(
            new PointMetadata("PT001", "bldg-1", "Room Temp", "DEV001", "GW001"));
        var reader = new FakeStreamReader<TelemetryFrame>();
        reader.Push(new TelemetryFrame { GatewayId = "GW001", PointId = "PT001" }); // no value case set
        reader.Complete();

        var accepted = await NewService(bus, cache,
            missingValue: new IngressMissingValueOptions { Policy = IngressMissingValuePolicy.Zero })
            .RunAsync(reader, CancellationToken.None);

        Assert.Equal(1L, accepted);
        using var doc = JsonDocument.Parse(Assert.Single(bus.Published).Message);
        var value = doc.RootElement.GetProperty("telemetries")[0].GetProperty("value");
        Assert.Equal(JsonValueKind.Number, value.ValueKind);
        Assert.Equal(0.0, value.GetDouble(), precision: 6);
    }

    [Fact]
    public async Task StreamTelemetry_ExplicitZero_IsAccepted()
    {
        // A real 0.0 set in the oneof (what current gateways send) is a reading, never a missing one.
        var bus = new FakeIngressTelemetryBus();
        var cache = new FakePointMetadataCache(
            new PointMetadata("PT001", "bldg-1", "Valve", "DEV001", "GW001"));
        var reader = new FakeStreamReader<TelemetryFrame>();
        reader.Push(Frame("GW001", "PT001", 0.0));
        reader.Complete();

        var accepted = await NewService(bus, cache).RunAsync(reader, CancellationToken.None);

        Assert.Equal(1L, accepted);
        using var doc = JsonDocument.Parse(Assert.Single(bus.Published).Message);
        Assert.Equal(0.0, doc.RootElement.GetProperty("telemetries")[0].GetProperty("value").GetDouble(), precision: 6);
    }

    [Fact]
    public void TelemetryFrame_ExplicitDefaultValues_SurviveTheWire_AnUnsetOneofDoesNot()
    {
        // #663 relies on the oneof's presence: a set 0.0 / false / "" must still be set after the
        // protobuf round trip (oneof members are always serialized), while an unset value stays None.
        static TelemetryFrame RoundTrip(TelemetryFrame f) => TelemetryFrame.Parser.ParseFrom(f.ToByteArray());

        Assert.Equal(TelemetryFrame.ValueOneofCase.ValueNum,
            RoundTrip(new TelemetryFrame { GatewayId = "GW", PointId = "P", ValueNum = 0.0 }).ValueCase);
        Assert.Equal(TelemetryFrame.ValueOneofCase.ValueBool,
            RoundTrip(new TelemetryFrame { GatewayId = "GW", PointId = "P", ValueBool = false }).ValueCase);
        Assert.Equal(TelemetryFrame.ValueOneofCase.ValueStr,
            RoundTrip(new TelemetryFrame { GatewayId = "GW", PointId = "P", ValueStr = "" }).ValueCase);
        Assert.Equal(TelemetryFrame.ValueOneofCase.None,
            RoundTrip(new TelemetryFrame { GatewayId = "GW", PointId = "P" }).ValueCase);
    }

    [Fact]
    public async Task StreamTelemetry_ExplicitFalseAndEmptyString_AreAccepted()
    {
        var bus = new FakeIngressTelemetryBus();
        var cache = new FakePointMetadataCache(
            new PointMetadata("PT001", "bldg-1", "Run", "DEV001", "GW001"),
            new PointMetadata("PT002", "bldg-1", "Mode", "DEV001", "GW001"));
        var reader = new FakeStreamReader<TelemetryFrame>();
        reader.Push(new TelemetryFrame { GatewayId = "GW001", PointId = "PT001", ValueBool = false });
        reader.Push(new TelemetryFrame { GatewayId = "GW001", PointId = "PT002", ValueStr = "" });
        reader.Complete();

        var accepted = await NewService(bus, cache).RunAsync(reader, CancellationToken.None);

        Assert.Equal(2L, accepted);
        Assert.Equal(2, bus.Published.Count);
    }

    [Theory]
    [InlineData(null, IngressMissingValuePolicy.Skip)]
    [InlineData("", IngressMissingValuePolicy.Skip)]
    [InlineData("skip", IngressMissingValuePolicy.Skip)]
    [InlineData("zero", IngressMissingValuePolicy.Zero)]
    [InlineData(" ZERO ", IngressMissingValuePolicy.Zero)]
    [InlineData("0", IngressMissingValuePolicy.Skip)] // unknown → the safe default
    [InlineData("null", IngressMissingValuePolicy.Skip)]
    public void IngressMissingValueOptions_Parse(string? raw, IngressMissingValuePolicy expected)
        => Assert.Equal(expected, IngressMissingValueOptions.Parse(raw).Policy);

    [Fact]
    public async Task StreamTelemetry_Attributes_MergedIntoData()
    {
        var bus = new FakeIngressTelemetryBus();
        var cache = new FakePointMetadataCache(
            new PointMetadata("PT001", "bldg-1", "Room Temp", "DEV001", "GW001"));
        var reader = new FakeStreamReader<TelemetryFrame>();
        var frame = new TelemetryFrame { GatewayId = "GW001", PointId = "PT001", ValueNum = 1.0 };
        frame.Attributes.Add("rawValue", "151.2");
        reader.Push(frame);
        reader.Complete();

        await NewService(bus, cache).RunAsync(reader, CancellationToken.None);

        using var doc = JsonDocument.Parse(Assert.Single(bus.Published).Message);
        var data = doc.RootElement.GetProperty("telemetries")[0].GetProperty("data");
        Assert.Equal("151.2", data.GetProperty("rawValue").GetString());
        Assert.Equal("GW001", data.GetProperty("gatewayId").GetString());
    }

    [Fact]
    public async Task StreamTelemetry_AttributeNamedGatewayId_DoesNotShadowProvenance()
    {
        var bus = new FakeIngressTelemetryBus();
        var cache = new FakePointMetadataCache(
            new PointMetadata("PT001", "bldg-1", "Room Temp", "DEV001", "GW001"));
        var reader = new FakeStreamReader<TelemetryFrame>();
        var frame = new TelemetryFrame { GatewayId = "GW001", PointId = "PT001", ValueNum = 1.0 };
        frame.Attributes.Add("gatewayId", "SPOOFED"); // reserved key must not override provenance
        reader.Push(frame);
        reader.Complete();

        await NewService(bus, cache).RunAsync(reader, CancellationToken.None);

        using var doc = JsonDocument.Parse(Assert.Single(bus.Published).Message);
        var data = doc.RootElement.GetProperty("telemetries")[0].GetProperty("data");
        Assert.Equal("GW001", data.GetProperty("gatewayId").GetString());
    }

    [Fact]
    public async Task StreamTelemetry_UnknownPoint_Skipped()
    {
        var bus = new FakeIngressTelemetryBus();
        var cache = new FakePointMetadataCache(); // empty
        var reader = new FakeStreamReader<TelemetryFrame>();
        reader.Push(new TelemetryFrame { GatewayId = "GW001", PointId = "PT-NOPE", ValueNum = 1.0 });
        reader.Complete();

        var accepted = await NewService(bus, cache).RunAsync(reader, CancellationToken.None);

        Assert.Equal(0L, accepted);
        Assert.Empty(bus.Published);
    }

    [Fact]
    public async Task StreamTelemetry_GatewayDoesNotOwnPoint_Skipped()
    {
        var bus = new FakeIngressTelemetryBus();
        var cache = new FakePointMetadataCache(
            new PointMetadata("PT001", "bldg-1", "Room Temp", "DEV001", GatewayId: "GW001"));
        var reader = new FakeStreamReader<TelemetryFrame>();
        reader.Push(new TelemetryFrame { GatewayId = "GW-OTHER", PointId = "PT001", ValueNum = 1.0 });
        reader.Complete();

        var accepted = await NewService(bus, cache).RunAsync(reader, CancellationToken.None);

        Assert.Equal(0L, accepted);
        Assert.Empty(bus.Published);
    }

    [Fact]
    public async Task StreamTelemetry_TwinHasNoOwner_AllowedAsProvenanceOnly()
    {
        var bus = new FakeIngressTelemetryBus();
        var cache = new FakePointMetadataCache(
            new PointMetadata("PT001", "bldg-1", "Room Temp", "DEV001", GatewayId: ""));
        var reader = new FakeStreamReader<TelemetryFrame>();
        reader.Push(new TelemetryFrame { GatewayId = "GW-ANY", PointId = "PT001", ValueNum = 1.0 });
        reader.Complete();

        var accepted = await NewService(bus, cache).RunAsync(reader, CancellationToken.None);

        Assert.Equal(1L, accepted);
        Assert.Single(bus.Published);
    }

    [Fact]
    public async Task StreamTelemetry_MissingIds_Skipped()
    {
        var bus = new FakeIngressTelemetryBus();
        var cache = new FakePointMetadataCache(
            new PointMetadata("PT001", "bldg-1", "Room Temp", "DEV001", "GW001"));
        var reader = new FakeStreamReader<TelemetryFrame>();
        reader.Push(new TelemetryFrame { GatewayId = "", PointId = "PT001", ValueNum = 1.0 });       // no gateway
        reader.Push(new TelemetryFrame { GatewayId = "GW001", PointId = "", ValueNum = 1.0 });        // no point
        reader.Complete();

        var accepted = await NewService(bus, cache).RunAsync(reader, CancellationToken.None);

        Assert.Equal(0L, accepted);
        Assert.Empty(bus.Published);
    }

    [Fact]
    public async Task StreamTelemetry_MixValidAndInvalid_CountsOnlyPublished()
    {
        var bus = new FakeIngressTelemetryBus();
        var cache = new FakePointMetadataCache(
            new PointMetadata("PT001", "bldg-1", "Room Temp", "DEV001", "GW001"));
        var reader = new FakeStreamReader<TelemetryFrame>();
        reader.Push(new TelemetryFrame { GatewayId = "GW001", PointId = "PT-NOPE", ValueNum = 1.0 }); // unknown → skip
        reader.Push(new TelemetryFrame { GatewayId = "GW001", PointId = "PT001", ValueNum = 2.0 });   // ok → publish
        reader.Complete();

        var accepted = await NewService(bus, cache).RunAsync(reader, CancellationToken.None);

        Assert.Equal(1L, accepted);
        Assert.Single(bus.Published);
    }

    [Fact]
    public async Task StreamTelemetry_PublishFails_NotAccepted_StreamContinues()
    {
        // #187: a JetStream publish-ack failure throws from the bus → the frame is not counted as
        // accepted, but the stream continues and a later good frame still publishes.
        var bus = new FakeIngressTelemetryBus { FailOnce = true };
        var cache = new FakePointMetadataCache(
            new PointMetadata("PT001", "bldg-1", "Room Temp", "DEV001", "GW001"));
        var reader = new FakeStreamReader<TelemetryFrame>();
        reader.Push(new TelemetryFrame { GatewayId = "GW001", PointId = "PT001", ValueNum = 1.0 }); // publish throws
        reader.Push(new TelemetryFrame { GatewayId = "GW001", PointId = "PT001", ValueNum = 2.0 }); // succeeds
        reader.Complete();

        var accepted = await NewService(bus, cache).RunAsync(reader, CancellationToken.None);

        Assert.Equal(1L, accepted);
        Assert.Single(bus.Published);
    }

    [Fact]
    public async Task StreamTelemetry_ReturnsZero_ForEmptyStream()
    {
        var bus = new FakeIngressTelemetryBus();
        var cache = new FakePointMetadataCache();
        var reader = new FakeStreamReader<TelemetryFrame>();
        reader.Complete();

        Assert.Equal(0L, await NewService(bus, cache).RunAsync(reader, CancellationToken.None));
        Assert.Empty(bus.Published);
    }

    // ── Multi-gateway concurrency (#114) ──────────────────────────────────────
    // GatewayIngress pods are stateless (CLAUDE.md), so concurrent client streams from distinct
    // gateways are expected to be served by concurrent service instances sharing the singleton
    // bus/cache. These tests assert that concurrency does not leak/mix telemetry between gateways.

    [Fact]
    public async Task StreamTelemetry_TwoGatewaysConcurrently_NoCrossContamination()
    {
        var bus = new FakeIngressTelemetryBus();
        var cache = new FakePointMetadataCache(
            new PointMetadata("PT001", "bldg-1", "Room Temp", "DEV001", "GW001"),
            new PointMetadata("PT002", "bldg-2", "Damper Pos", "DEV002", "GW002"));
        const int framesPerGateway = 20;

        var readerA = new FakeStreamReader<TelemetryFrame>();
        var readerB = new FakeStreamReader<TelemetryFrame>();
        for (var i = 0; i < framesPerGateway; i++)
        {
            readerA.Push(new TelemetryFrame { GatewayId = "GW001", PointId = "PT001", ValueNum = i });
            readerB.Push(new TelemetryFrame { GatewayId = "GW002", PointId = "PT002", ValueNum = i });
        }
        readerA.Complete();
        readerB.Complete();

        // Two independent service instances (as gRPC would construct per-call) sharing the bus/cache.
        // Every fake dependency here (Channel-backed reader, ConcurrentQueue-backed bus, dictionary
        // cache) completes synchronously, so RunAsync would never yield the calling thread if awaited
        // directly — Task.Run forces each onto its own thread-pool thread so the two streams genuinely
        // race on the shared bus/cache instead of the test merely proving sequential-call correctness.
        var taskA = Task.Run(() => NewService(bus, cache).RunAsync(readerA, CancellationToken.None, trustedGatewayId: "GW001"));
        var taskB = Task.Run(() => NewService(bus, cache).RunAsync(readerB, CancellationToken.None, trustedGatewayId: "GW002"));
        var accepted = await Task.WhenAll(taskA, taskB);

        Assert.Equal(framesPerGateway, accepted[0]);
        Assert.Equal(framesPerGateway, accepted[1]);
        Assert.Equal(framesPerGateway * 2, bus.Published.Count);

        var gatewayIdsByPublishedPoint = bus.Published
            .Select(p =>
            {
                using var doc = JsonDocument.Parse(p.Message);
                var entity = doc.RootElement.GetProperty("telemetries")[0];
                return (PointId: entity.GetProperty("point_id").GetString(),
                    GatewayId: entity.GetProperty("data").GetProperty("gatewayId").GetString());
            })
            .ToArray();

        // Every frame attributed to GW001 must carry PT001 (its own point) and never PT002, and vice versa.
        Assert.All(gatewayIdsByPublishedPoint, e => Assert.Equal(e.GatewayId == "GW001" ? "PT001" : "PT002", e.PointId));
        Assert.Equal(framesPerGateway, gatewayIdsByPublishedPoint.Count(e => e.GatewayId == "GW001"));
        Assert.Equal(framesPerGateway, gatewayIdsByPublishedPoint.Count(e => e.GatewayId == "GW002"));
    }

    [Fact]
    public async Task StreamTelemetry_TwoGatewaysConcurrently_IdentityEnforced_SpoofAttemptIsolatedFromLegitStream()
    {
        // A concurrently-connected legitimate GW002 stream must keep publishing while a separate
        // connection attempts to spoof frames as GW001 without the matching trusted identity.
        var bus = new FakeIngressTelemetryBus();
        var cache = new FakePointMetadataCache(
            new PointMetadata("PT001", "bldg-1", "Room Temp", "DEV001", "GW001"),
            new PointMetadata("PT002", "bldg-2", "Damper Pos", "DEV002", "GW002"));

        var legitReader = new FakeStreamReader<TelemetryFrame>();
        legitReader.Push(new TelemetryFrame { GatewayId = "GW002", PointId = "PT002", ValueNum = 1.0 });
        legitReader.Complete();

        var spoofReader = new FakeStreamReader<TelemetryFrame>();
        spoofReader.Push(new TelemetryFrame { GatewayId = "GW001", PointId = "PT001", ValueNum = 1.0 }); // claims GW001
        spoofReader.Complete();

        var identity = new GatewayIdentityOptions { Enforce = true };
        // See the Task.Run rationale on the sibling concurrency test above.
        var legitTask = Task.Run(() => NewService(bus, cache, identity).RunAsync(legitReader, CancellationToken.None, trustedGatewayId: "GW002"));
        var spoofTask = Task.Run(() => NewService(bus, cache, identity).RunAsync(spoofReader, CancellationToken.None, trustedGatewayId: "GW-ATTACKER"));
        var accepted = await Task.WhenAll(legitTask, spoofTask);

        Assert.Equal(1L, accepted[0]);
        Assert.Equal(0L, accepted[1]);
        var published = Assert.Single(bus.Published);
        using var doc = JsonDocument.Parse(published.Message);
        Assert.Equal("GW002", doc.RootElement.GetProperty("telemetries")[0].GetProperty("data").GetProperty("gatewayId").GetString());
    }

    [Fact]
    public async Task StreamTelemetry_ThreeGatewaysConcurrently_NoCrossContamination()
    {
        // Extends the two-gateway concurrency test above to three simultaneous streams, matching the
        // depth of GatewayEgress's Command_RoutesCorrectly_WithThreeConcurrentGateways (#114) — the
        // original issue's own gap analysis called out Ingress as having zero multi-gateway coverage,
        // and the fix landed with only two; this brings it to parity with Egress's three.
        var bus = new FakeIngressTelemetryBus();
        var gatewayIds = new[] { "GW001", "GW002", "GW003" };
        var pointIds = new[] { "PT001", "PT002", "PT003" };
        var cache = new FakePointMetadataCache(
            new PointMetadata(pointIds[0], "bldg-1", "Room Temp", "DEV001", gatewayIds[0]),
            new PointMetadata(pointIds[1], "bldg-2", "Damper Pos", "DEV002", gatewayIds[1]),
            new PointMetadata(pointIds[2], "bldg-3", "CO2 Level", "DEV003", gatewayIds[2]));
        const int framesPerGateway = 15;

        var readers = gatewayIds.Select(_ => new FakeStreamReader<TelemetryFrame>()).ToArray();
        for (var g = 0; g < gatewayIds.Length; g++)
        {
            for (var i = 0; i < framesPerGateway; i++)
                readers[g].Push(new TelemetryFrame { GatewayId = gatewayIds[g], PointId = pointIds[g], ValueNum = i });
            readers[g].Complete();
        }

        // See the Task.Run rationale on the two-gateway concurrency test above.
        var tasks = new Task<long>[gatewayIds.Length];
        for (var g = 0; g < gatewayIds.Length; g++)
        {
            var idx = g;
            tasks[g] = Task.Run(() => NewService(bus, cache).RunAsync(readers[idx], CancellationToken.None, trustedGatewayId: gatewayIds[idx]));
        }
        var accepted = await Task.WhenAll(tasks);

        Assert.All(accepted, a => Assert.Equal(framesPerGateway, a));
        Assert.Equal(framesPerGateway * gatewayIds.Length, bus.Published.Count);

        var byGateway = bus.Published
            .Select(p =>
            {
                using var doc = JsonDocument.Parse(p.Message);
                var entity = doc.RootElement.GetProperty("telemetries")[0];
                return (PointId: entity.GetProperty("point_id").GetString(),
                    GatewayId: entity.GetProperty("data").GetProperty("gatewayId").GetString());
            })
            .ToArray();

        for (var g = 0; g < gatewayIds.Length; g++)
        {
            var forThisGateway = byGateway.Where(e => e.GatewayId == gatewayIds[g]).ToArray();
            Assert.Equal(framesPerGateway, forThisGateway.Length);
            Assert.All(forThisGateway, e => Assert.Equal(pointIds[g], e.PointId));
        }
    }

    // ── Identity binding (#296) ───────────────────────────────────────────────

    [Fact]
    public async Task IdentityEnforced_TrustedMatches_Publishes()
    {
        var bus = new FakeIngressTelemetryBus();
        var cache = new FakePointMetadataCache(
            new PointMetadata("PT001", "bldg-1", "Room Temp", "DEV001", "GW001"));
        var reader = new FakeStreamReader<TelemetryFrame>();
        reader.Push(new TelemetryFrame { GatewayId = "GW001", PointId = "PT001", ValueNum = 1.0 });
        reader.Complete();

        var svc = NewService(bus, cache, new GatewayIdentityOptions { Enforce = true });
        var accepted = await svc.RunAsync(reader, CancellationToken.None, trustedGatewayId: "GW001");

        Assert.Equal(1L, accepted);
        Assert.Single(bus.Published);
    }

    [Fact]
    public async Task IdentityEnforced_TrustedMismatch_Skipped()
    {
        var bus = new FakeIngressTelemetryBus();
        var cache = new FakePointMetadataCache(
            new PointMetadata("PT001", "bldg-1", "Room Temp", "DEV001", "GW001"));
        var reader = new FakeStreamReader<TelemetryFrame>();
        // Frame claims GW001 (which owns PT001) but the mTLS-verified identity is a different gateway.
        reader.Push(new TelemetryFrame { GatewayId = "GW001", PointId = "PT001", ValueNum = 1.0 });
        reader.Complete();

        var svc = NewService(bus, cache, new GatewayIdentityOptions { Enforce = true });
        var accepted = await svc.RunAsync(reader, CancellationToken.None, trustedGatewayId: "GW-ATTACKER");

        Assert.Equal(0L, accepted);
        Assert.Empty(bus.Published);
    }

    [Fact]
    public async Task IdentityEnforced_TrustedMissing_Skipped()
    {
        var bus = new FakeIngressTelemetryBus();
        var cache = new FakePointMetadataCache(
            new PointMetadata("PT001", "bldg-1", "Room Temp", "DEV001", "GW001"));
        var reader = new FakeStreamReader<TelemetryFrame>();
        reader.Push(new TelemetryFrame { GatewayId = "GW001", PointId = "PT001", ValueNum = 1.0 });
        reader.Complete();

        var svc = NewService(bus, cache, new GatewayIdentityOptions { Enforce = true });
        var accepted = await svc.RunAsync(reader, CancellationToken.None, trustedGatewayId: null);

        Assert.Equal(0L, accepted);
        Assert.Empty(bus.Published);
    }

    [Fact]
    public async Task IdentityNotEnforced_TrustedMismatch_StillPublishes()
    {
        // Back-compat: enforcement off → the trusted header is ignored (provenance-only).
        var bus = new FakeIngressTelemetryBus();
        var cache = new FakePointMetadataCache(
            new PointMetadata("PT001", "bldg-1", "Room Temp", "DEV001", "GW001"));
        var reader = new FakeStreamReader<TelemetryFrame>();
        reader.Push(new TelemetryFrame { GatewayId = "GW001", PointId = "PT001", ValueNum = 1.0 });
        reader.Complete();

        var svc = NewService(bus, cache, new GatewayIdentityOptions { Enforce = false });
        var accepted = await svc.RunAsync(reader, CancellationToken.None, trustedGatewayId: "GW-ANY");

        Assert.Equal(1L, accepted);
        Assert.Single(bus.Published);
    }

    [Theory]
    [InlineData("x-gateway-id", "GW001", "X-Gateway-Id", "GW001")]   // gRPC lower-cases keys; match is case-insensitive
    [InlineData("X-Gateway-Id", "  GW001 ", "X-Gateway-Id", "GW001")] // trimmed
    [InlineData("other", "GW001", "X-Gateway-Id", null)]               // header absent
    [InlineData("x-gateway-id", "   ", "X-Gateway-Id", null)]          // blank → null
    public void ResolveTrustedGatewayId_ReadsTrustedHeader(string key, string value, string headerName, string? expected)
    {
        var headers = new Grpc.Core.Metadata { { key, value } };
        Assert.Equal(expected, GatewayIngressService.ResolveTrustedGatewayId(headers, headerName));
    }

    [Fact]
    public void ResolveTrustedGatewayId_DuplicateDistinctValues_FailsClosed()
    {
        // A second X-Gateway-Id (ingress appended instead of strip+set, or a client smuggled one)
        // must not be trusted first-wins → return null so the frame is rejected under enforcement.
        var headers = new Grpc.Core.Metadata { { "x-gateway-id", "GW-ATTACKER" }, { "x-gateway-id", "GW-REAL" } };
        Assert.Null(GatewayIngressService.ResolveTrustedGatewayId(headers, "X-Gateway-Id"));
    }

    [Fact]
    public void ResolveTrustedGatewayId_DuplicateSameValue_Resolves()
    {
        var headers = new Grpc.Core.Metadata { { "x-gateway-id", "GW001" }, { "x-gateway-id", "GW001" } };
        Assert.Equal("GW001", GatewayIngressService.ResolveTrustedGatewayId(headers, "X-Gateway-Id"));
    }

    // ── Hierarchy completeness (#292) ─────────────────────────────────────────

    [Fact]
    public async Task HierarchyNotEnforced_MissingBuilding_StillPublishes()
    {
        // Default off: a twin whose hierarchy is not finished yet (#118) must keep flowing, otherwise
        // a deployment mid-modelling would lose every reading of every unplaced point.
        var bus = new FakeIngressTelemetryBus();
        var cache = new FakePointMetadataCache(
            new PointMetadata("PT001", Building: "", "Room Temp", "DEV001", "GW-HIER-OFF"));
        var reader = new FakeStreamReader<TelemetryFrame>();
        reader.Push(new TelemetryFrame { GatewayId = "GW-HIER-OFF", PointId = "PT001", ValueNum = 1.0 });
        reader.Complete();

        var (accepted, results) = await RunCapturingResultsAsync("GW-HIER-OFF",
            () => NewService(bus, cache).RunAsync(reader, CancellationToken.None));

        Assert.Equal(1L, accepted);
        Assert.Single(bus.Published);
        Assert.Equal(new[] { "published" }, results);
    }

    [Fact]
    public async Task HierarchyEnforced_MissingBuilding_Skipped()
    {
        var bus = new FakeIngressTelemetryBus();
        var cache = new FakePointMetadataCache(
            new PointMetadata("PT001", Building: "", "Room Temp", "DEV001", "GW-HIER-BUILDING"));
        var reader = new FakeStreamReader<TelemetryFrame>();
        reader.Push(new TelemetryFrame { GatewayId = "GW-HIER-BUILDING", PointId = "PT001", ValueNum = 1.0 });
        reader.Complete();

        var svc = NewService(bus, cache, hierarchy: new IngressHierarchyOptions { Enforce = true });
        var (accepted, results) = await RunCapturingResultsAsync("GW-HIER-BUILDING",
            () => svc.RunAsync(reader, CancellationToken.None));

        Assert.Equal(0L, accepted);
        Assert.Empty(bus.Published);
        Assert.Equal(new[] { "no_building_path" }, results);
    }

    [Fact]
    public async Task HierarchyEnforced_MissingDevice_Skipped()
    {
        var bus = new FakeIngressTelemetryBus();
        var cache = new FakePointMetadataCache(
            new PointMetadata("PT001", "bldg-1", "Room Temp", DeviceId: "", "GW-HIER-DEVICE",
                HasBuildingPath: true));
        var reader = new FakeStreamReader<TelemetryFrame>();
        reader.Push(new TelemetryFrame { GatewayId = "GW-HIER-DEVICE", PointId = "PT001", ValueNum = 1.0 });
        reader.Complete();

        var svc = NewService(bus, cache, hierarchy: new IngressHierarchyOptions { Enforce = true });
        var (accepted, results) = await RunCapturingResultsAsync("GW-HIER-DEVICE",
            () => svc.RunAsync(reader, CancellationToken.None));

        Assert.Equal(0L, accepted);
        Assert.Empty(bus.Published);
        Assert.Equal(new[] { "no_device_link" }, results);
    }

    [Fact]
    public async Task HierarchyEnforced_FullyConnectedPoint_Publishes()
    {
        var bus = new FakeIngressTelemetryBus();
        var cache = new FakePointMetadataCache(
            new PointMetadata("PT001", "bldg-1", "Room Temp", "DEV001", "GW-HIER-OK",
                HasBuildingPath: true));
        var reader = new FakeStreamReader<TelemetryFrame>();
        reader.Push(new TelemetryFrame { GatewayId = "GW-HIER-OK", PointId = "PT001", ValueNum = 1.0 });
        reader.Complete();

        var svc = NewService(bus, cache, hierarchy: new IngressHierarchyOptions { Enforce = true });
        var (accepted, results) = await RunCapturingResultsAsync("GW-HIER-OK",
            () => svc.RunAsync(reader, CancellationToken.None));

        Assert.Equal(1L, accepted);
        Assert.Single(bus.Published);
        Assert.Equal(new[] { "published" }, results);
    }

    // The two cases that gating on the denormalized sbco:building literal got wrong. The literal is
    // a string nobody joins: it can be absent from a point a building plainly contains, and present
    // on a point no building does.

    [Fact]
    public async Task HierarchyEnforced_ReachableWithoutTheBuildingLiteral_Publishes()
    {
        // A twin with no Rooms, joined building→equipment through sbco:floor — valid here, and the
        // shape that motivated this work. Such a point carries no sbco:building literal, so the old
        // check rejected every reading from it while the import-time orphan check called it fine.
        var bus = new FakeIngressTelemetryBus();
        var cache = new FakePointMetadataCache(
            new PointMetadata("PT001", Building: "", "On/Off Status", "DEV001", "GW-HIER-FLOORJOIN",
                HasBuildingPath: true));
        var reader = new FakeStreamReader<TelemetryFrame>();
        reader.Push(new TelemetryFrame { GatewayId = "GW-HIER-FLOORJOIN", PointId = "PT001", ValueNum = 1.0 });
        reader.Complete();

        var svc = NewService(bus, cache, hierarchy: new IngressHierarchyOptions { Enforce = true });
        var (accepted, results) = await RunCapturingResultsAsync("GW-HIER-FLOORJOIN",
            () => svc.RunAsync(reader, CancellationToken.None));

        Assert.Equal(1L, accepted);
        Assert.Single(bus.Published);
        Assert.Equal(new[] { "published" }, results);
    }

    [Fact]
    public async Task HierarchyEnforced_UnreachableDespiteTheBuildingLiteral_Skipped()
    {
        // A stale or mistyped sbco:building naming a building that does not contain this point —
        // nothing joins the literal, so the old check waved it through.
        var bus = new FakeIngressTelemetryBus();
        var cache = new FakePointMetadataCache(
            new PointMetadata("PT001", Building: "bldg-typo", "Room Temp", "DEV001", "GW-HIER-STALE",
                HasBuildingPath: false));
        var reader = new FakeStreamReader<TelemetryFrame>();
        reader.Push(new TelemetryFrame { GatewayId = "GW-HIER-STALE", PointId = "PT001", ValueNum = 1.0 });
        reader.Complete();

        var svc = NewService(bus, cache, hierarchy: new IngressHierarchyOptions { Enforce = true });
        var (accepted, results) = await RunCapturingResultsAsync("GW-HIER-STALE",
            () => svc.RunAsync(reader, CancellationToken.None));

        Assert.Equal(0L, accepted);
        Assert.Empty(bus.Published);
        Assert.Equal(new[] { "no_building_path" }, results);
    }

    [Fact]
    public async Task HierarchyEnforced_PublishesTheBuildingLiteralNotTheResolvedPath()
    {
        // The literal remains the enrichment value and the lake's partition key; only the *gate*
        // moved to real reachability.
        var bus = new FakeIngressTelemetryBus();
        var cache = new FakePointMetadataCache(
            new PointMetadata("PT001", Building: "bldg-1", "Room Temp", "DEV001", "GW-HIER-PAYLOAD",
                HasBuildingPath: true));
        var reader = new FakeStreamReader<TelemetryFrame>();
        reader.Push(new TelemetryFrame { GatewayId = "GW-HIER-PAYLOAD", PointId = "PT001", ValueNum = 1.0 });
        reader.Complete();

        var svc = NewService(bus, cache, hierarchy: new IngressHierarchyOptions { Enforce = true });
        await svc.RunAsync(reader, CancellationToken.None);

        using var doc = JsonDocument.Parse(Assert.Single(bus.Published).Message);
        Assert.Equal("bldg-1",
            doc.RootElement.GetProperty("telemetries")[0].GetProperty("building").GetString());
    }

    /// <summary>
    /// Runs a stream and collects the ingress counter's <c>result</c> tags emitted while it does. The
    /// meter is process-wide and xUnit runs test classes in parallel, so measurements are filtered by
    /// the <c>gateway</c> tag — each case above uses a gateway id unique to itself.
    /// </summary>
    private static async Task<(long Accepted, List<string> Results)> RunCapturingResultsAsync(
        string gatewayId, Func<Task<long>> run)
    {
        var results = new List<string>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter.Name == OtelSetup.MeterName && instrument.Name == IngressInstrumentName)
                l.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            string? gateway = null, result = null;
            foreach (var tag in tags)
            {
                if (tag.Key == "gateway") gateway = tag.Value?.ToString();
                else if (tag.Key == "result") result = tag.Value?.ToString();
            }
            // The drain (#625) counts on another thread than the read loop: serialise the adds.
            if (result is not null && gateway == gatewayId) lock (results) results.Add(result);
        });
        listener.Start();

        var accepted = await run();
        return (accepted, results);
    }

    // ── Timestamp fallback observability (#418) ───────────────────────────────
    // A missing/empty/unparsable gateway timestamp silently falls back to real-clock (receive) time,
    // mixing clock semantics with zero signal that it happened. This must be observable: a warning log
    // (asserted via a capturing ILogger) plus a dedicated counter distinct from IngressMessages'
    // `result` tag (a fallback is not a rejection outcome).

    private const string TimestampFallbackInstrumentName = "building_os.ingress.timestamp_fallbacks";

    [Fact]
    public async Task StreamTelemetry_MissingTimestamp_IncrementsFallbackMetricAndLogsWarning()
    {
        var bus = new FakeIngressTelemetryBus();
        var cache = new FakePointMetadataCache(
            new PointMetadata("PT001", "bldg-1", "Room Temp", "DEV001", "GW-TS-MISSING"));
        var reader = new FakeStreamReader<TelemetryFrame>();
        reader.Push(new TelemetryFrame { GatewayId = "GW-TS-MISSING", PointId = "PT001", ValueNum = 1.0 }); // no Timestamp set
        reader.Complete();

        var recordingLogger = new RecordingLogger<GatewayIngressService>();
        var svc = new GatewayIngressService(
            bus, cache, new GatewayIdentityOptions(), new IngressHierarchyOptions(), recordingLogger);

        var fallbackCount = await RunCapturingFallbackCountAsync("GW-TS-MISSING",
            () => svc.RunAsync(reader, CancellationToken.None));

        Assert.Equal(1, fallbackCount);
        Assert.Contains(recordingLogger.Warnings, w => w.Contains("GW-TS-MISSING", StringComparison.Ordinal));
    }

    [Fact]
    public async Task StreamTelemetry_UnparsableTimestamp_IncrementsFallbackMetric()
    {
        var bus = new FakeIngressTelemetryBus();
        var cache = new FakePointMetadataCache(
            new PointMetadata("PT001", "bldg-1", "Room Temp", "DEV001", "GW-TS-BAD"));
        var reader = new FakeStreamReader<TelemetryFrame>();
        reader.Push(new TelemetryFrame { GatewayId = "GW-TS-BAD", PointId = "PT001", ValueNum = 1.0, Timestamp = "not-a-timestamp" });
        reader.Complete();

        var fallbackCount = await RunCapturingFallbackCountAsync("GW-TS-BAD",
            () => NewService(bus, cache).RunAsync(reader, CancellationToken.None));

        Assert.Equal(1, fallbackCount);
    }

    [Fact]
    public async Task StreamTelemetry_ValidTimestamp_DoesNotIncrementFallbackMetric()
    {
        var bus = new FakeIngressTelemetryBus();
        var cache = new FakePointMetadataCache(
            new PointMetadata("PT001", "bldg-1", "Room Temp", "DEV001", "GW-TS-OK"));
        var reader = new FakeStreamReader<TelemetryFrame>();
        reader.Push(new TelemetryFrame { GatewayId = "GW-TS-OK", PointId = "PT001", ValueNum = 1.0, Timestamp = "2025-01-15T12:00:00Z" });
        reader.Complete();

        var fallbackCount = await RunCapturingFallbackCountAsync("GW-TS-OK",
            () => NewService(bus, cache).RunAsync(reader, CancellationToken.None));

        Assert.Equal(0, fallbackCount);
    }

    private static async Task<int> RunCapturingFallbackCountAsync(string gatewayId, Func<Task<long>> run)
    {
        var count = 0;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter.Name == OtelSetup.MeterName && instrument.Name == TimestampFallbackInstrumentName)
                l.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, measurement, tags, _) =>
        {
            string? gateway = null;
            foreach (var tag in tags)
            {
                if (tag.Key == "gateway") gateway = tag.Value?.ToString();
            }
            if (gateway == gatewayId) count += (int)measurement;
        });
        listener.Start();

        await run();
        return count;
    }

    /// <summary>Minimal ILogger capturing Warning-level messages for assertion, without a mocking lib.</summary>
    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public List<string> Warnings { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning) Warnings.Add(formatter(state, exception));
        }
    }

    private sealed class FakeIngressTelemetryBus : IIngressTelemetryBus
    {
        private readonly ConcurrentQueue<(string Subject, string Message)> _published = new();
        private readonly List<TaskCompletionSource> _heldAcks = new();
        private readonly ConcurrentQueue<string> _completed = new();
        /// <summary>Messages passed to CompletePublishAsync, in call order.</summary>
        public IReadOnlyList<string> Completed => _completed.ToArray();
        public IReadOnlyList<(string Subject, string Message)> Published => _published.ToArray();

        /// <summary>When true, the next publish throws (simulates a JetStream publish-ack failure).</summary>
        public bool FailOnce { get; set; }
        public Exception? NextFailure { get; set; }

        /// <summary>#625: when true, every publish is handed back as an unresolved ack the test
        /// settles with <see cref="ReleaseNext"/> — the pipelined transport's shape.</summary>
        public bool HoldAcks { get; set; }
        /// <summary>Publishes issued so far (including held ones).</summary>
        public int Begun => _published.Count;
        public int HeldCount { get { lock (_heldAcks) return _heldAcks.Count; } }

        public bool ReleaseNext(Exception? failure = null) => Release(newest: false, failure);

        /// <summary>Resolves the most recently issued held ack first (acks completing out of order).</summary>
        public bool ReleaseNewest(Exception? failure = null) => Release(newest: true, failure);

        private bool Release(bool newest, Exception? failure)
        {
            TaskCompletionSource tcs;
            lock (_heldAcks)
            {
                if (_heldAcks.Count == 0) return false;
                var i = newest ? _heldAcks.Count - 1 : 0;
                tcs = _heldAcks[i];
                _heldAcks.RemoveAt(i);
            }
            if (failure is null) tcs.SetResult(); else tcs.SetException(failure);
            return true;
        }

        public Task CompletePublishAsync(string subject, string message, CancellationToken cancellationToken)
        {
            _completed.Enqueue(message);
            return Task.CompletedTask;
        }

        public Task PublishAsync(string subject, string message, CancellationToken cancellationToken)
        {
            if (NextFailure is { } error)
            {
                NextFailure = null;
                throw error;
            }
            if (FailOnce)
            {
                FailOnce = false;
                throw new InvalidOperationException("simulated publish-ack failure");
            }
            _published.Enqueue((subject, message));
            return Task.CompletedTask;
        }

        public Task<Task> BeginPublishAsync(string subject, string message, CancellationToken cancellationToken)
        {
            if (!HoldAcks) return Task.FromResult(PublishAsync(subject, message, cancellationToken));
            _published.Enqueue((subject, message));
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_heldAcks) _heldAcks.Add(tcs);
            return Task.FromResult(tcs.Task);
        }
    }

    private sealed class FakePointMetadataCache(params PointMetadata[] points) : IPointMetadataCache
    {
        private readonly Dictionary<string, PointMetadata> _byPointId =
            points.ToDictionary(p => p.PointId, StringComparer.Ordinal);

        public Task<PointMetadata?> GetAsync(string pointId, CancellationToken cancellationToken = default)
            => Task.FromResult(_byPointId.TryGetValue(pointId, out var m) ? m : null);
    }
}
