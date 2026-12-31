using BuildingOS.IntegrationTest.Common;
using BuildingOS.IntegrationTest.Common.Fixtures;
using BuildingOS.Shared.Domain.TwinAdmin;
using BuildingOS.Shared.Infrastructure.OxiGraph;
using Xunit;

namespace BuildingOS.IntegrationTest.Tests;

/// <summary>
/// Integration tests for the import preview's hierarchy-completeness check (#291). The check is one
/// SPARQL pattern spanning the staging graph and (for an append) the default graph, so only a real
/// OxiGraph can tell a correct pattern from one that silently orphans every import. Covers both
/// reachable paths (spatial chain / sbco:floor literal), the append-vs-replace scope, and the case
/// that motivated the feature: a TTL with no Site/Building/Level/Room at all (nexus-gateway#118).
/// </summary>
public class TwinAdminOrphanPreviewTest(OxiGraphFixture oxiGraph)
    : IntegrationTestBase, IClassFixture<OxiGraphFixture>, IAsyncLifetime
{
    // The twin as it already stands in the default graph: Building →hasPart→ Level →hasPart→ Room.
    private const string ExistingHierarchyTtl = """
        @prefix sbco: <https://www.sbco.or.jp/ont/> .

        <urn:test:bldg-1> a sbco:Building ; sbco:id "bldg-1" ; sbco:name "Building 1" ;
          sbco:hasPart <urn:test:floor-1> .
        <urn:test:floor-1> a sbco:Level ; sbco:id "floor-1" ; sbco:name "floor-1" ;
          sbco:hasPart <urn:test:room-1> .
        <urn:test:room-1> a sbco:Room ; sbco:id "room-1" ; sbco:name "Room 1" .
        """;

    // The central use case: new equipment + points hung off a Room that is already in the twin.
    private const string NewEquipmentUnderExistingRoomTtl = """
        @prefix sbco: <https://www.sbco.or.jp/ont/> .

        <urn:test:eq-new> a sbco:EquipmentExt ; sbco:id "EQ-NEW" ; sbco:name "New AHU" ;
          sbco:locatedIn <urn:test:room-1> ;
          sbco:hasPoint <urn:test:pt-new> .
        <urn:test:pt-new> a sbco:PointExt ; sbco:id "PT-NEW" ; sbco:name "New Point" .
        """;

    // Equipment that names its Level only through the sbco:floor literal — no sbco:locatedIn. The twin
    // is traversed by topology alone, so this is unplaced; building the topology is the builder's job
    // and the import says so with its own reason.
    private const string FloorLiteralTtl = """
        @prefix sbco: <https://www.sbco.or.jp/ont/> .

        <urn:test:bldg-2> a sbco:Building ; sbco:id "bldg-2" ; sbco:name "Building 2" ;
          sbco:hasPart <urn:test:floor-2> .
        <urn:test:floor-2> a sbco:Level ; sbco:id "floor-2" ; sbco:name "floor-2" .
        <urn:test:eq-2> a sbco:EquipmentExt ; sbco:id "EQ-2" ; sbco:floor "floor-2" ;
          sbco:hasPoint <urn:test:pt-2> .
        <urn:test:pt-2> a sbco:PointExt ; sbco:id "PT-2" ; sbco:name "Floor Literal Point" .
        """;

    // nexus-gateway#118: equipment and points only, with no spatial hierarchy of any kind.
    private const string NoHierarchyTtl = """
        @prefix sbco: <https://www.sbco.or.jp/ont/> .

        <urn:test:example-eq> a sbco:EquipmentExt ; sbco:id "EXAMPLE-EQ" ; sbco:name "EXAMPLE" ;
          sbco:hasPoint <urn:test:example-pt> .
        <urn:test:example-pt> a sbco:PointExt ; sbco:id "EXAMPLE-PT" ; sbco:name "Example Point" .
        """;

    // Standard upstream input: hierarchy and containment use REC, while Building OS-specific
    // equipment/point fields remain SBCO. Preview must judge the graph that ApplyImport will
    // materialize, otherwise it incorrectly reports the point as having no device.
    private const string RecHierarchyTtl = """
        @prefix rec: <https://w3id.org/rec/> .
        @prefix sbco: <https://www.sbco.or.jp/ont/> .

        <urn:test:rec-building> a rec:Building ; sbco:id "REC-BLDG" ; rec:name "REC Building" ;
          rec:hasPart <urn:test:rec-level> .
        <urn:test:rec-level> a rec:Level ; sbco:id "REC-LVL" ; rec:name "REC Level" ;
          rec:hasPart <urn:test:rec-room> .
        <urn:test:rec-room> a rec:Room ; sbco:id "REC-ROOM" ; rec:name "REC Room" .
        <urn:test:rec-equipment> a sbco:EquipmentExt ; sbco:id "REC-EQ" ; sbco:name "REC AHU" ;
          rec:locatedIn <urn:test:rec-room> ; rec:hasPoint <urn:test:rec-point> .
        <urn:test:rec-point> a sbco:PointExt ; sbco:id "REC-PT" ; sbco:name "REC Point" .
        """;

    private OxiGraphTwinAdminService Service() => new(oxiGraph.Client, new OxiGraphIngestMaterializer(oxiGraph.Client));

    public Task InitializeAsync() => oxiGraph.ClearAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task PreviewImport_Append_NewEquipmentUnderAnExistingRoom_IsNotOrphaned()
    {
        // The chain straddles both graphs — EquipmentExt/PointExt staged, Room/Level/Building already
        // in the default graph the append merges into — so nothing may be reported.
        await oxiGraph.Client.ReplaceDefaultGraphAsync(ExistingHierarchyTtl);

        var preview = await Service().PreviewImportAsync(
            NewEquipmentUnderExistingRoomTtl, TwinImportMode.Append);

        Assert.Equal(0, preview.OrphanCount);
        Assert.Empty(preview.Orphans);
        Assert.True(preview.Valid);
    }

    [Theory]
    [InlineData(TwinImportMode.Append)]
    [InlineData(TwinImportMode.Replace)]
    public async Task PreviewImport_ReportsAWritablePointWithoutSchema_HoweverItsWritableIsTyped(TwinImportMode mode)
    {
        // #734: "true" (xsd:string) and true (xsd:boolean) are different RDF terms; both allow a write.
        const string ttl = """
            @prefix sbco: <https://www.sbco.or.jp/ont/> .
            @prefix bos: <http://buildingos.gutp.jp/ontology#> .

            <urn:test:w-string> a sbco:PointExt ; sbco:id "W1" ; sbco:writable "true" .
            <urn:test:w-boolean> a sbco:PointExt ; sbco:id "W2" ; sbco:writable true .
            <urn:test:w-schema> a sbco:PointExt ; sbco:id "W3" ; sbco:writable true ; bos:dataType "number" .
            <urn:test:r-string> a sbco:PointExt ; sbco:id "R1" ; sbco:writable "false" .
            <urn:test:r-boolean> a sbco:PointExt ; sbco:id "R2" ; sbco:writable false .
            <urn:test:unset> a sbco:PointExt ; sbco:id "U1" .
            """;

        var preview = await Service().PreviewImportAsync(ttl, mode);

        Assert.Equal(["urn:test:w-boolean", "urn:test:w-string"], preview.ControlSchemaIssues.Select(i => i.PointId).Order());
        Assert.Equal(2, preview.ControlSchemaIssueCount);
    }

    [Fact]
    public async Task PreviewImport_Replace_JudgesTheStagedTriplesAlone()
    {
        // The same Turtle as a replace: the default graph is dropped on apply, so the Room it points
        // at would be gone and the point really would be unreachable.
        await oxiGraph.Client.ReplaceDefaultGraphAsync(ExistingHierarchyTtl);

        var preview = await Service().PreviewImportAsync(
            NewEquipmentUnderExistingRoomTtl, TwinImportMode.Replace);

        Assert.Equal(1, preview.OrphanCount);
        var orphan = Assert.Single(preview.Orphans);
        Assert.Equal("urn:test:pt-new", orphan.ResourceId);
        Assert.Equal(TwinOrphanReasons.NoRoom, orphan.Reason);
    }

    [Fact]
    public async Task PreviewImport_EquipmentPlacedOnlyByTheFloorLiteral_IsOrphaned_WithItsOwnReason()
    {
        // sbco:floor is metadata, not a relationship: without sbco:locatedIn the equipment is placed
        // nowhere. The reason tells the twin's author exactly what the builder must emit.
        var preview = await Service().PreviewImportAsync(FloorLiteralTtl, TwinImportMode.Replace);

        var orphan = Assert.Single(preview.Orphans);
        Assert.Equal("urn:test:pt-2", orphan.ResourceId);
        Assert.Equal(TwinOrphanReasons.FloorLiteralOnly, orphan.Reason);
        Assert.False(preview.Valid);
    }

    [Fact]
    public async Task PreviewImport_LocatedInAnUntypedNode_IsNoRoom_NotFloorLiteralOnly()
    {
        // The equipment does carry sbco:locatedIn — to a node that is not typed Room/Level. The defect is
        // the target, so "floor_literal_only" (which tells the author to add sbco:locatedIn) would mislead.
        const string ttl = """
            @prefix sbco: <https://www.sbco.or.jp/ont/> .
            <urn:test:bldg-3> a sbco:Building ; sbco:id "bldg-3" ; sbco:hasPart <urn:test:floor-3> .
            <urn:test:floor-3> a sbco:Level ; sbco:id "floor-3" ; sbco:name "3F" .
            <urn:test:eq-3> a sbco:EquipmentExt ; sbco:id "EQ-3" ; sbco:floor "3F" ;
              sbco:locatedIn <urn:test:untyped-room> ; sbco:hasPoint <urn:test:pt-3> .
            <urn:test:pt-3> a sbco:PointExt ; sbco:id "PT-3" .
            """;

        var preview = await Service().PreviewImportAsync(ttl, TwinImportMode.Replace);

        Assert.Equal(TwinOrphanReasons.NoRoom, Assert.Single(preview.Orphans).Reason);
    }

    [Fact]
    public async Task PreviewImport_EquipmentWithNoHierarchyAtAll_IsStillOrphaned()
    {
        // The motivating case must survive the widened reachability: an unrelated hierarchy in the
        // default graph does not connect equipment that links to none of it.
        await oxiGraph.Client.ReplaceDefaultGraphAsync(ExistingHierarchyTtl);

        var preview = await Service().PreviewImportAsync(NoHierarchyTtl, TwinImportMode.Append);

        Assert.Equal(1, preview.OrphanCount);
        var orphan = Assert.Single(preview.Orphans);
        Assert.Equal("urn:test:example-pt", orphan.ResourceId);
        Assert.Equal(TwinOrphanReasons.NoRoom, orphan.Reason);
        Assert.False(preview.Valid);
    }

    [Fact]
    public async Task PreviewImport_Replace_RecRoomHierarchy_IsNotOrphaned()
    {
        var preview = await Service().PreviewImportAsync(RecHierarchyTtl, TwinImportMode.Replace);

        Assert.Equal(0, preview.OrphanCount);
        Assert.Empty(preview.Orphans);
        Assert.True(preview.Valid);
    }

    [Fact]
    public async Task PreviewImport_ClassifiesEachUnreachablePointOnce()
    {
        // One point per break: no device at all / a device with no spatial anchor / a device placed only
        // by the sbco:floor literal. The branches are mutually exclusive, so each point appears exactly
        // once and the count matches the sample.
        const string mixedTtl = """
            @prefix sbco: <https://www.sbco.or.jp/ont/> .

            <urn:test:pt-loose> a sbco:PointExt ; sbco:id "PT-LOOSE" .

            <urn:test:eq-anchorless> a sbco:EquipmentExt ; sbco:id "EQ-ANCHORLESS" ;
              sbco:hasPoint <urn:test:pt-anchorless> .
            <urn:test:pt-anchorless> a sbco:PointExt ; sbco:id "PT-ANCHORLESS" .

            <urn:test:eq-unknown-floor> a sbco:EquipmentExt ; sbco:id "EQ-UNKNOWN-FLOOR" ;
              sbco:floor "no-such-floor" ; sbco:hasPoint <urn:test:pt-unknown-floor> .
            <urn:test:pt-unknown-floor> a sbco:PointExt ; sbco:id "PT-UNKNOWN-FLOOR" .
            """;
        await oxiGraph.Client.ReplaceDefaultGraphAsync(ExistingHierarchyTtl);

        var preview = await Service().PreviewImportAsync(mixedTtl, TwinImportMode.Append);

        Assert.Equal(3, preview.OrphanCount);
        Assert.Equal(3, preview.Orphans.Count);
        var reasons = preview.Orphans.ToDictionary(o => o.ResourceId, o => o.Reason);
        Assert.Equal(TwinOrphanReasons.NoDevice, reasons["urn:test:pt-loose"]);
        Assert.Equal(TwinOrphanReasons.NoRoom, reasons["urn:test:pt-anchorless"]);
        Assert.Equal(TwinOrphanReasons.FloorLiteralOnly, reasons["urn:test:pt-unknown-floor"]);
    }

    /// <summary>
    /// Characterization test for #440, added after the feature was green — NOT a TDD RED. The orphan
    /// check starts from PointExt and walks the containment chain, so a new room-to-room predicate
    /// should be invisible to it; this pins that expectation rather than having driven the design.
    /// The two TTLs differ only by the bot:adjacentZone triple, so any difference in the verdict is
    /// the new vocabulary leaking into the hierarchy judgement.
    /// </summary>
    [Fact]
    public async Task PreviewImport_BotAdjacentZoneTriples_DoNotChangeTheOrphanVerdict()
    {
        const string withoutAdjacencyTtl = """
            @prefix sbco: <https://www.sbco.or.jp/ont/> .

            <urn:test:bldg-adj> a sbco:Building ; sbco:id "bldg-adj" ; sbco:name "Adjacency Building" ;
              sbco:hasPart <urn:test:floor-adj> .
            <urn:test:floor-adj> a sbco:Level ; sbco:id "floor-adj" ; sbco:name "floor-adj" ;
              sbco:hasPart <urn:test:room-adj-a> , <urn:test:room-adj-b> .
            <urn:test:room-adj-a> a sbco:Room ; sbco:id "room-adj-a" ; sbco:name "Room A" .
            <urn:test:room-adj-b> a sbco:Room ; sbco:id "room-adj-b" ; sbco:name "Room B" .
            <urn:test:eq-adj> a sbco:EquipmentExt ; sbco:id "EQ-ADJ" ; sbco:name "AHU" ;
              sbco:locatedIn <urn:test:room-adj-a> ; sbco:hasPoint <urn:test:pt-adj> .
            <urn:test:pt-adj> a sbco:PointExt ; sbco:id "PT-ADJ" ; sbco:name "Adjacency Point" .
            """;
        const string withAdjacencyTtl = """
            @prefix bot: <https://w3id.org/bot#> .
            """ + "\n" + withoutAdjacencyTtl + """

            <urn:test:room-adj-a> bot:adjacentZone <urn:test:room-adj-b> .
            """;

        var baseline = await Service().PreviewImportAsync(withoutAdjacencyTtl, TwinImportMode.Replace);
        await oxiGraph.ClearAsync();
        var withAdjacency = await Service().PreviewImportAsync(withAdjacencyTtl, TwinImportMode.Replace);

        Assert.Equal(0, baseline.OrphanCount);
        Assert.Equal(baseline.OrphanCount, withAdjacency.OrphanCount);
        Assert.Equal(baseline.Valid, withAdjacency.Valid);
        Assert.Equal(baseline.ControlSchemaIssues.Count, withAdjacency.ControlSchemaIssues.Count);
    }
}
