using BuildingOS.Shared.Entities;
using BuildingOS.Shared.Infrastructure.OxiGraph;
using Microsoft.Extensions.Caching.Memory;

namespace BuildingOS.Shared.Infrastructure;

using static OxiGraphOntology;

/// <summary>
/// IDigitalTwinDatabase implementation backed by OxiGraph SPARQL endpoint.
/// Queries use SBCO vocabulary (https://www.sbco.or.jp/ont/); the node URI serves as DtId.
/// Note: SBCO TTL may not include Space (SpaceExt) nodes or sbco:locatedIn relationships.
/// In that case, space-filtered queries return empty and space fields in detail responses are empty.
/// Equipment is placed by topology only (sbco:locatedIn a Room or Level); the sbco:floor literal is metadata.
/// </summary>
public class OxiGraphDigitalTwinDatabase : IDigitalTwinDatabase
{
    private readonly OxiGraphClient _client;
    private readonly IMemoryCache _cache;
    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(5);

    public OxiGraphDigitalTwinDatabase(OxiGraphClient client, IMemoryCache cache)
    {
        _client = client;
        _cache = cache;
    }

    // ── dtId guard (#446) ─────────────────────────────────────────────────────
    //
    // Every caller-supplied dtId below lands in a SPARQL IRI reference (<{dtId}>), which has no
    // escape mechanism the way a string literal has EscapeStringLiteral — a ">" in the value ends
    // the token and the remainder is parsed as query syntax, and a merely malformed value makes
    // OxiGraph answer 400, which EnsureSuccessStatusCode turns into a 500 for the client. A
    // relative reference is worse than either: it is legal SPARQL and silently resolves against the
    // query's base IRI, so it answers about a resource the caller never named.
    //
    // AuthorizedTwinView already refuses such a value before it gets here, and that stays the
    // primary gate (it can answer 404 without the twin being touched at all). This is the second
    // layer, and it is not hypothetical: PointDetailController.List and DeviceDetailController.List
    // pass ?buildingDtId straight to ListPointDetails/ListDeviceDetails, and
    // ResourceMetadataController.PatchAsync calls the Get* probes and UpdateResourceMetadataAsync
    // directly — three user-reachable paths that never pass through the authorization view.
    //
    // Reads answer as if the resource were absent, matching the 404 the authorization layer gives,
    // so neither layer becomes an oracle for which ids were rejected. Only the metadata write
    // throws: returning quietly there would tell the caller a change succeeded that never happened.
    private static bool IsUsableDtId(string? dtId) => SparqlIriValidator.IsValidAbsoluteIri(dtId);

    public async Task<Building[]> ListBuildings()
        => await CachedQueryAsync("buildings", () => QueryEntitiesAsync(
            $"{Prefixes} SELECT ?dt ?id ?name WHERE {{ ?dt a <{Cls_Building}> ; <{Prop_Id}> ?id ; <{Prop_Name}> ?name . }}",
            r => new Building { DtId = r["dt"], Id = r["id"], Name = r["name"] }));

    public async Task<Building?> GetBuilding(string dtId)
    {
        if (!IsUsableDtId(dtId)) return null;
        var sparql = $@"{Prefixes}
SELECT ?id ?name ?identKey ?identVal ?tagKey ?tagBoolVal WHERE {{
  <{dtId}> a <{Cls_Building}> ; <{Prop_Id}> ?id ; <{Prop_Name}> ?name .
  OPTIONAL {{
    <{dtId}> <{Prop_Identifiers}> ?identEntry .
    ?identEntry a <{Cls_KeyStringMapEntry}> ; <{Prop_Key}> ?identKey ; <{Prop_Value}> ?identVal .
  }}
  OPTIONAL {{
    <{dtId}> <{Prop_CustomTags}> ?tagEntry .
    ?tagEntry a <{Cls_KeyBoolMapEntry}> ; <{Prop_Key}> ?tagKey ; <{Prop_Value}> ?tagBoolVal .
  }}
}}";
        var rows = await _client.QueryAsync(sparql);
        if (rows.Count == 0) return null;
        return MapWithMetadata(rows, r => new Building
        {
            DtId = dtId,
            Id = r.GetValueOrDefault("id", ""),
            Name = r.GetValueOrDefault("name", ""),
        });
    }

    public async Task<Floor[]> ListFloors(string? buildingDtId)
    {
        if (string.IsNullOrEmpty(buildingDtId))
            return await CachedQueryAsync("floors_all", () => QueryEntitiesAsync(
                $"{Prefixes} SELECT ?dt ?id ?name WHERE {{ ?dt a <{Cls_Level}> ; <{Prop_Id}> ?id ; <{Prop_Name}> ?name . }}",
                r => new Floor { DtId = r["dt"], Id = r.GetValueOrDefault("id", ""), Name = r.GetValueOrDefault("name", "") }));

        if (!IsUsableDtId(buildingDtId)) return [];
        return await QueryEntitiesAsync(
            $"{Prefixes} SELECT ?dt ?id ?name WHERE {{ <{buildingDtId}> <{Prop_HasPart}> ?dt . ?dt a <{Cls_Level}> ; <{Prop_Id}> ?id ; <{Prop_Name}> ?name . }}",
            r => new Floor { DtId = r["dt"], Id = r.GetValueOrDefault("id", ""), Name = r.GetValueOrDefault("name", "") });
    }

    public async Task<Floor?> GetFloor(string dtId)
    {
        if (!IsUsableDtId(dtId)) return null;
        var sparql = $@"{Prefixes}
SELECT ?id ?name ?identKey ?identVal ?tagKey ?tagBoolVal WHERE {{
  <{dtId}> a <{Cls_Level}> ; <{Prop_Id}> ?id ; <{Prop_Name}> ?name .
  OPTIONAL {{
    <{dtId}> <{Prop_Identifiers}> ?identEntry .
    ?identEntry a <{Cls_KeyStringMapEntry}> ; <{Prop_Key}> ?identKey ; <{Prop_Value}> ?identVal .
  }}
  OPTIONAL {{
    <{dtId}> <{Prop_CustomTags}> ?tagEntry .
    ?tagEntry a <{Cls_KeyBoolMapEntry}> ; <{Prop_Key}> ?tagKey ; <{Prop_Value}> ?tagBoolVal .
  }}
}}";
        var rows = await _client.QueryAsync(sparql);
        if (rows.Count == 0) return null;
        return MapWithMetadata(rows, r => new Floor
        {
            DtId = dtId,
            Id = r.GetValueOrDefault("id", ""),
            Name = r.GetValueOrDefault("name", ""),
        });
    }

    public async Task<Space[]> ListSpaces(string? floorDtId)
    {
        if (string.IsNullOrEmpty(floorDtId))
            return await QueryEntitiesAsync(
                $"{Prefixes} SELECT ?dt ?id ?name WHERE {{ ?dt a <{Cls_Space}> ; <{Prop_Id}> ?id ; <{Prop_Name}> ?name . }}",
                r => new Space { DtId = r["dt"], Id = r.GetValueOrDefault("id", ""), Name = r.GetValueOrDefault("name", "") });

        if (!IsUsableDtId(floorDtId)) return [];
        return await QueryEntitiesAsync(
            $"{Prefixes} SELECT ?dt ?id ?name WHERE {{ <{floorDtId}> <{Prop_HasPart}> ?dt . ?dt a <{Cls_Space}> ; <{Prop_Id}> ?id ; <{Prop_Name}> ?name . }}",
            r => new Space { DtId = r["dt"], Id = r.GetValueOrDefault("id", ""), Name = r.GetValueOrDefault("name", "") });
    }

    public async Task<Space?> GetSpace(string dtId)
    {
        if (!IsUsableDtId(dtId)) return null;
        var sparql = $@"{Prefixes}
SELECT ?id ?name ?identKey ?identVal ?tagKey ?tagBoolVal WHERE {{
  <{dtId}> a <{Cls_Space}> ; <{Prop_Id}> ?id ; <{Prop_Name}> ?name .
  OPTIONAL {{
    <{dtId}> <{Prop_Identifiers}> ?identEntry .
    ?identEntry a <{Cls_KeyStringMapEntry}> ; <{Prop_Key}> ?identKey ; <{Prop_Value}> ?identVal .
  }}
  OPTIONAL {{
    <{dtId}> <{Prop_CustomTags}> ?tagEntry .
    ?tagEntry a <{Cls_KeyBoolMapEntry}> ; <{Prop_Key}> ?tagKey ; <{Prop_Value}> ?tagBoolVal .
  }}
}}";
        var rows = await _client.QueryAsync(sparql);
        if (rows.Count == 0) return null;
        return MapWithMetadata(rows, r => new Space
        {
            DtId = dtId,
            Id = r.GetValueOrDefault("id", ""),
            Name = r.GetValueOrDefault("name", ""),
        });
    }

    /// <summary>
    /// #440. Deliberately its own small query rather than a variant of ListSpaces: adjacency has no
    /// hasPart parent to hang off, and the point/device shared projections (PointVars /
    /// DeviceAttrOptionals) have nothing to do with rooms. Uncached — the cache key would be the
    /// subject room, so an unbounded number of keys for a query this cheap.
    /// The reverse edge is materialized at ingest (OxiGraphIngestMaterializer's symmetric rule), so
    /// matching only <c>subject bos:adjacentZone ?dt</c> already finds neighbours declared the other
    /// way round.
    /// </summary>
    public async Task<Space[]> ListAdjacentSpaces(string spaceDtId)
    {
        if (!IsUsableDtId(spaceDtId)) return [];
        return await QueryEntitiesAsync(
            $@"{Prefixes}
SELECT ?dt ?id ?name WHERE {{
  <{spaceDtId}> <{Prop_AdjacentZone}> ?dt .
  ?dt a <{Cls_Space}> ; <{Prop_Id}> ?id ; <{Prop_Name}> ?name .
}}
ORDER BY ?id",
            r => new Space { DtId = r["dt"], Id = r.GetValueOrDefault("id", ""), Name = r.GetValueOrDefault("name", "") });
    }

    public async Task<Device[]> ListDevices(string? spaceDtId)
    {
        // SBCO TTL may not have sbco:locatedIn; space-filtered queries return empty in that case.
        // SAMPLE aggregates gatewayId across all points of a device for deterministic selection.
        if (string.IsNullOrEmpty(spaceDtId))
        {
            var rows = await _client.QueryAsync($@"{Prefixes}
SELECT ?devDt ?devId ?devName (SAMPLE(?gwRaw) AS ?devGw) {DeviceAttrAggregates}
WHERE {{
  ?dev a <{Cls_Equipment}> ; <{Prop_Id}> ?devId ; <{Prop_Name}> ?devName .
  BIND(?dev AS ?devDt)
  OPTIONAL {{ ?dev <{Prop_HasPoint}> ?pt . ?pt <{Prop_GatewayId}> ?gwRaw . }}{DeviceAttrOptionals()}
}}
GROUP BY ?devDt ?devId ?devName");
            return rows.Select(MapDevice).ToArray();
        }

        if (!IsUsableDtId(spaceDtId)) return [];
        var spaceRows = await _client.QueryAsync($@"{Prefixes}
SELECT ?devDt ?devId ?devName (SAMPLE(?gwRaw) AS ?devGw) {DeviceAttrAggregates}
WHERE {{
  ?dev a <{Cls_Equipment}> ; <{Prop_Id}> ?devId ; <{Prop_Name}> ?devName ; <{Prop_LocatedIn}> <{spaceDtId}> .
  BIND(?dev AS ?devDt)
  OPTIONAL {{ ?dev <{Prop_HasPoint}> ?pt . ?pt <{Prop_GatewayId}> ?gwRaw . }}{DeviceAttrOptionals()}
}}
GROUP BY ?devDt ?devId ?devName");
        return spaceRows.Select(MapDevice).ToArray();
    }

    public async Task<Device[]> ListFloorDevices(string floorDtId, CancellationToken ct = default)
    {
        if (!IsUsableDtId(floorDtId)) return [];
        var rows = await _client.QueryAsync($@"{Prefixes}
SELECT ?devDt ?devId ?devName (SAMPLE(?gwRaw) AS ?devGw) {DeviceAttrAggregates}
WHERE {{
  <{floorDtId}> a <{Cls_Level}> .
  ?dev a <{Cls_Equipment}> ; <{Prop_Id}> ?devId ; <{Prop_Name}> ?devName ; <{Prop_LocatedIn}> <{floorDtId}> .
  # Also placed in a Room of this same Level: that room already lists it (as ListPointDetails keeps a
  # same-Level dual placement to one row), so it is not repeated here.
  FILTER NOT EXISTS {{
    ?dev <{Prop_LocatedIn}> ?room .
    ?room a <{Cls_Space}> .
    <{floorDtId}> <{Prop_HasPart}> ?room .
  }}
  BIND(?dev AS ?devDt)
  OPTIONAL {{ ?dev <{Prop_HasPoint}> ?pt . ?pt <{Prop_GatewayId}> ?gwRaw . }}{DeviceAttrOptionals()}
}}
GROUP BY ?devDt ?devId ?devName", ct).ConfigureAwait(false);
        return rows.Select(MapDevice).ToArray();
    }

    public async Task<Device?> GetDevice(string dtId)
    {
        if (!IsUsableDtId(dtId)) return null;
        // Single-resource query; SAMPLE not needed — DistinctBy handles any cross-product from OPTIONALs
        // and FirstBound picks the descriptive attributes the same way SAMPLE does for the list queries.
        var sparql = $@"{Prefixes}
SELECT ?devId ?devName ?devGw {DeviceAttrRawVars} ?identKey ?identVal ?tagKey ?tagBoolVal WHERE {{
  BIND(<{dtId}> AS ?dev)
  ?dev a <{Cls_Equipment}> ; <{Prop_Id}> ?devId ; <{Prop_Name}> ?devName .
  OPTIONAL {{ ?dev <{Prop_HasPoint}> ?gwPt . ?gwPt <{Prop_GatewayId}> ?devGw . }}{DeviceAttrOptionals(dtId)}
  OPTIONAL {{
    ?dev <{Prop_Identifiers}> ?identEntry .
    ?identEntry a <{Cls_KeyStringMapEntry}> ; <{Prop_Key}> ?identKey ; <{Prop_Value}> ?identVal .
  }}
  OPTIONAL {{
    ?dev <{Prop_CustomTags}> ?tagEntry .
    ?tagEntry a <{Cls_KeyBoolMapEntry}> ; <{Prop_Key}> ?tagKey ; <{Prop_Value}> ?tagBoolVal .
  }}
}}";
        var rows = await _client.QueryAsync(sparql);
        if (rows.Count == 0) return null;
        var device = new Device
        {
            DtId = dtId,
            Id = rows[0].GetValueOrDefault("devId", ""),
            Name = rows[0].GetValueOrDefault("devName", ""),
            GatewayId = FirstBound(rows, "devGw"),
            DeviceType = FirstBound(rows, "devTypeRaw"),
            Supplier = FirstBound(rows, "supplierRaw"),
            Owner = FirstBound(rows, "ownerRaw"),
            Site = FirstBound(rows, "siteRaw"),
        };
        device.Identifiers = rows
            .Where(r => r.ContainsKey("identKey") && r.ContainsKey("identVal"))
            .DistinctBy(r => r["identKey"])
            .ToDictionary(r => r["identKey"], r => r["identVal"]);
        device.CustomTags = rows
            .Where(r => r.ContainsKey("tagKey") && r.ContainsKey("tagBoolVal"))
            .DistinctBy(r => r["tagKey"])
            .ToDictionary(r => r["tagKey"], r => r["tagBoolVal"] == "true");
        return device;
    }

    public async Task<BuildingOS.Shared.Point[]> ListPoints(string? deviceDtId)
    {
        if (string.IsNullOrEmpty(deviceDtId))
            return await QueryEntitiesAsync(BuildPointSelect(null), r => MapPoint(r));

        // BuildPointSelect scopes on VALUES ?dev { <deviceDtId> } — an IRI reference like the rest.
        if (!IsUsableDtId(deviceDtId)) return [];
        return await QueryEntitiesAsync(BuildPointSelect(deviceDtId), r => MapPoint(r));
    }

    public async Task<BuildingOS.Shared.Point?> GetPoint(string pointId)
    {
        // Keep the projected point fields a superset of BuildPointSelect's: a single-point lookup
        // returning less than the list it belongs to is the defect in #294 (?ptSpec / ?ptType /
        // ?ptGw and the thresholds were absent here, so MapPoint's GetValueOrDefault silently
        // yielded null and the detail screen showed "-" for metadata the twin actually held).
        // Sharing PointVars/PointOptionals makes that a structural guarantee rather than a habit.
        var sparql = $@"{Prefixes}
SELECT {PointVars} ?identKey ?identVal ?tagKey ?tagBoolVal WHERE {{
  ?pt a <{Cls_Point}> ; <{Prop_Id}> ?ptId ; <{Prop_Name}> ?ptName .{PointOptionals}
  FILTER(?ptId = ""{EscapeStringLiteral(pointId)}"")
  BIND(?pt AS ?ptDt)
  OPTIONAL {{
    ?pt <{Prop_Identifiers}> ?identEntry .
    ?identEntry a <{Cls_KeyStringMapEntry}> ; <{Prop_Key}> ?identKey ; <{Prop_Value}> ?identVal .
  }}
  OPTIONAL {{
    ?pt <{Prop_CustomTags}> ?tagEntry .
    ?tagEntry a <{Cls_KeyBoolMapEntry}> ; <{Prop_Key}> ?tagKey ; <{Prop_Value}> ?tagBoolVal .
  }}
}}";
        var rows = await _client.QueryAsync(sparql);
        if (rows.Count == 0) return null;
        var point = MapPoint(rows[0]);
        point.Identifiers = rows
            .Where(r => r.ContainsKey("identKey") && r.ContainsKey("identVal"))
            .DistinctBy(r => r["identKey"])
            .ToDictionary(r => r["identKey"], r => r["identVal"]);
        point.CustomTags = rows
            .Where(r => r.ContainsKey("tagKey") && r.ContainsKey("tagBoolVal"))
            .DistinctBy(r => r["tagKey"])
            .ToDictionary(r => r["tagKey"], r => r["tagBoolVal"] == "true");
        return point;
    }

    public async Task<PointDetail?> GetPointDetailByPointId(string pointId)
    {
        var point = await GetPoint(pointId);
        if (point == null) return null;

        var pointUri = point.DtId;
        // The building is resolved through the Room or direct Level path — topology only, matching the
        // orphan-reachability definition in #291 (the sbco:floor literal places nothing) — and from the
        // row's own ?floor, so it always agrees with the floor/space reported. The aggregates are
        // per (floor, space, device) group, in which a Level has exactly one Building.
        var sparql = $@"{Prefixes}
SELECT ?floorDt ?floorId ?floorName ?spaceDt ?spaceId ?spaceName ?devDt ?devId ?devName
       (SAMPLE(?gwRaw) AS ?devGw) (SAMPLE(?bldgNameRaw) AS ?devBuilding)
       (SAMPLE(?bldg) AS ?bldgDt) (SAMPLE(?bldgIdRaw) AS ?bldgId) {DeviceAttrAggregates}
WHERE {{
  ?dev <{Prop_HasPoint}> <{pointUri}> ;
       a <{Cls_Equipment}> ; <{Prop_Id}> ?devId ; <{Prop_Name}> ?devName .
  BIND(?dev AS ?devDt)
  OPTIONAL {{ ?dev <{Prop_HasPoint}> ?gwPt . ?gwPt <{Prop_GatewayId}> ?gwRaw . }}{DeviceAttrOptionals()}
  OPTIONAL {{
    {{
      ?dev <{Prop_LocatedIn}> ?space .
      BIND(?space AS ?spaceDt)
      ?space a <{Cls_Space}> ; <{Prop_Id}> ?spaceId ; <{Prop_Name}> ?spaceName .
      ?floor <{Prop_HasPart}> ?space .
      ?floor a <{Cls_Level}> ; <{Prop_Id}> ?floorId ; <{Prop_Name}> ?floorName .
    }} UNION {{
      ?dev <{Prop_LocatedIn}> ?floor .
      ?floor a <{Cls_Level}> ; <{Prop_Id}> ?floorId ; <{Prop_Name}> ?floorName .
    }}
    BIND(?floor AS ?floorDt)
    # The building is the one THIS row's Level belongs to (#547). Resolving it through a separate
    # traversal of the device would cross-join every placement's building with every row, so a
    # device placed in two buildings could report a floor from one and a building from the other.
    # Name and id are OPTIONAL: a nameless Building still places the point, as in ListPointDetails.
    OPTIONAL {{
      ?bldg <{Prop_HasPart}> ?floor .
      ?bldg a <{Cls_Building}> .
      OPTIONAL {{ ?bldg <{Prop_Name}> ?bldgNameRaw . }}
      OPTIONAL {{ ?bldg <{Prop_Id}> ?bldgIdRaw . }}
    }}
  }}
}}
GROUP BY ?floorDt ?floorId ?floorName ?spaceDt ?spaceId ?spaceName ?devDt ?devId ?devName
ORDER BY DESC(BOUND(?spaceId)) ?floorId ?spaceId ?devId";

        // A device placed more than once (in a Room and directly on another Level) yields a row per
        // placement; the ORDER BY makes the one reported deterministic — a Room placement first.
        var rows = await _client.QueryAsync(sparql);
        if (rows.Count == 0) return null;
        var r = rows[0];
        var buildingDt = r.GetValueOrDefault("bldgDt", "");
        return new PointDetail
        {
            Point = point,
            // ?bldgDt / ?bldgId / ?devBuilding are SAMPLEd within one (floor, space, device) group and
            // derive from that group's ?floor, so they describe the same Building as Floor/Space.
            Building = string.IsNullOrEmpty(buildingDt)
                ? null
                : new Building
                {
                    DtId = buildingDt,
                    Id = r.GetValueOrDefault("bldgId", ""),
                    Name = r.GetValueOrDefault("devBuilding", ""),
                },
            Floor = new Floor { DtId = r.GetValueOrDefault("floorDt", ""), Id = r.GetValueOrDefault("floorId", ""), Name = r.GetValueOrDefault("floorName", "") },
            Space = new Space { DtId = r.GetValueOrDefault("spaceDt", ""), Id = r.GetValueOrDefault("spaceId", ""), Name = r.GetValueOrDefault("spaceName", "") },
            Device = MapDevice(r),
        };
    }

    public async Task<PointDetail[]> ListPointDetails(string buildingDtId)
    {
        if (!IsUsableDtId(buildingDtId)) return [];
        // A device belongs to the selected Building through its topology: a Room under the Level, or
        // direct sbco:locatedIn Level (the sbco:floor literal places nothing). FILTER EXISTS keeps a
        // device declaring both placements on the SAME Level to one row; a device placed on two Levels
        // of the building is listed once per Level (?floor is part of the row).
        // SAMPLE aggregates gatewayId across all points of a device for deterministic selection.
        //
        // ?devBuilding is the building's own name — this query is already scoped BY building, so there
        // is no reason for the list to disagree with the single-point detail about which building a
        // point is in (#294). Its triple is OPTIONAL: the building is the query's input, and a nameless
        // one must not silently collapse the whole result the way a required triple would.
        var sparql = $@"{Prefixes}
SELECT {PointVars} ?devBuilding ?bldgId
       ?floorDt ?floorId ?floorName ?spaceDt ?spaceId ?spaceName ?devDt ?devId ?devName
       (SAMPLE(?gwRaw) AS ?devGw) {DeviceAttrAggregates}
WHERE {{
  OPTIONAL {{ <{buildingDtId}> <{Prop_Name}> ?devBuilding . }}
  OPTIONAL {{ <{buildingDtId}> <{Prop_Id}> ?bldgId . }}
  <{buildingDtId}> <{Prop_HasPart}> ?floor .
  ?floor a <{Cls_Level}> ; <{Prop_Id}> ?floorId ; <{Prop_Name}> ?floorName .
  BIND(?floor AS ?floorDt)
  ?dev a <{Cls_Equipment}> ; <{Prop_Id}> ?devId ; <{Prop_Name}> ?devName .
  BIND(?dev AS ?devDt)
  FILTER EXISTS {{
    {{
      ?dev <{Prop_LocatedIn}> ?room .
      ?room a <{Cls_Space}> .
      ?floor <{Prop_HasPart}> ?room .
    }} UNION {{
      ?dev <{Prop_LocatedIn}> ?floor .
    }}
  }}
  OPTIONAL {{ ?dev <{Prop_HasPoint}> ?gwPt . ?gwPt <{Prop_GatewayId}> ?gwRaw . }}
  OPTIONAL {{
    ?dev <{Prop_LocatedIn}> ?space .
    ?space a <{Cls_Space}> .
    ?floor <{Prop_HasPart}> ?space .
    BIND(?space AS ?spaceDt)
    ?space <{Prop_Id}> ?spaceId ; <{Prop_Name}> ?spaceName .
  }}{DeviceAttrOptionals()}
  ?dev <{Prop_HasPoint}> ?pt .
  ?pt a <{Cls_Point}> ; <{Prop_Id}> ?ptId ; <{Prop_Name}> ?ptName .
  BIND(?pt AS ?ptDt){PointOptionals}
}}
GROUP BY {PointVars} ?devBuilding ?bldgId
         ?floorDt ?floorId ?floorName ?spaceDt ?spaceId ?spaceName ?devDt ?devId ?devName";

        var rows = await _client.QueryAsync(sparql);
        return rows.Select(r => new PointDetail
        {
            Point = MapPoint(r),
            Building = new Building
            {
                DtId = buildingDtId,
                Id = r.GetValueOrDefault("bldgId", ""),
                Name = r.GetValueOrDefault("devBuilding", ""),
            },
            Floor = new Floor { DtId = r.GetValueOrDefault("floorDt", ""), Id = r.GetValueOrDefault("floorId", ""), Name = r.GetValueOrDefault("floorName", "") },
            Space = new Space { DtId = r.GetValueOrDefault("spaceDt", ""), Id = r.GetValueOrDefault("spaceId", ""), Name = r.GetValueOrDefault("spaceName", "") },
            Device = MapDevice(r),
        }).ToArray();
    }

    public async Task<DeviceDetail[]> ListDeviceDetails(string buildingDtId)
    {
        if (!IsUsableDtId(buildingDtId)) return [];
        // A device belongs to the selected Building through its topology: a Room under the Level, or
        // direct sbco:locatedIn Level (the sbco:floor literal places nothing). FILTER EXISTS keeps a
        // device declaring both placements on the SAME Level to one row; a device placed on two Levels
        // of the building is listed once per Level (?floor is part of the row).
        var sparql = $@"{Prefixes}
SELECT ?devDt ?devId ?devName (SAMPLE(?gwRaw) AS ?devGw) {DeviceAttrAggregates}
       ?floorDt ?floorId ?floorName ?spaceDt ?spaceId ?spaceName
WHERE {{
  <{buildingDtId}> <{Prop_HasPart}> ?floor .
  ?floor a <{Cls_Level}> ; <{Prop_Id}> ?floorId ; <{Prop_Name}> ?floorName .
  BIND(?floor AS ?floorDt)
  ?dev a <{Cls_Equipment}> ; <{Prop_Id}> ?devId ; <{Prop_Name}> ?devName .
  BIND(?dev AS ?devDt)
  FILTER EXISTS {{
    {{
      ?dev <{Prop_LocatedIn}> ?room .
      ?room a <{Cls_Space}> .
      ?floor <{Prop_HasPart}> ?room .
    }} UNION {{
      ?dev <{Prop_LocatedIn}> ?floor .
    }}
  }}
  OPTIONAL {{ ?dev <{Prop_HasPoint}> ?pt . ?pt <{Prop_GatewayId}> ?gwRaw . }}
  OPTIONAL {{
    ?dev <{Prop_LocatedIn}> ?space .
    ?space a <{Cls_Space}> .
    ?floor <{Prop_HasPart}> ?space .
    BIND(?space AS ?spaceDt)
    ?space <{Prop_Id}> ?spaceId ; <{Prop_Name}> ?spaceName .
  }}{DeviceAttrOptionals()}
}}
GROUP BY ?devDt ?devId ?devName ?floorDt ?floorId ?floorName ?spaceDt ?spaceId ?spaceName";

        var rows = await _client.QueryAsync(sparql);
        return rows.Select(r => new DeviceDetail
        {
            Device = MapDevice(r),
            Floor = new Floor { DtId = r.GetValueOrDefault("floorDt", ""), Id = r.GetValueOrDefault("floorId", ""), Name = r.GetValueOrDefault("floorName", "") },
            Space = new Space { DtId = r.GetValueOrDefault("spaceDt", ""), Id = r.GetValueOrDefault("spaceId", ""), Name = r.GetValueOrDefault("spaceName", "") },
        }).ToArray();
    }

    public async Task<GatewayPointEntry[]> ListGatewayPointList(string gatewayId)
    {
        // Resolve the gateway-owned point set before expanding optional attributes. A single query
        // with all OPTIONAL joins lets OxiGraph consider every Point/Equipment pair in a large Twin,
        // so attributes and devices are fetched by two separate queries. Both are scoped by the same
        // gatewayId triple as this one rather than by a VALUES list of the point IRIs: a VALUES list
        // costs a few ms per point in OxiGraph and timed out at 30,000 points (#704). The attribute
        // query then only touches this gateway's points; the device query also joins Equipment,
        // so its cost still depends on OxiGraph's join order.
        var pointRows = await _client.QueryAsync($@"{Prefixes}
SELECT ?pt ?ptId
WHERE {{
  ?pt a <{Cls_Point}> ; <{Prop_Id}> ?ptId ; <{Prop_GatewayId}> ""{EscapeStringLiteral(gatewayId)}"" .
}}
ORDER BY ?ptId").ConfigureAwait(false);
        if (pointRows.Count == 0) return [];

        pointRows = pointRows.DistinctBy(row => row["pt"]).ToArray();
        var attributeTask = QueryGatewayPointAttributes(gatewayId);
        var deviceTask = QueryGatewayPointDevices(gatewayId);
        await Task.WhenAll(attributeTask, deviceTask).ConfigureAwait(false);

        var attributesByPoint = attributeTask.Result
            .Where(row => row.ContainsKey("pt") && row.ContainsKey("prop"))
            .GroupBy(row => row["pt"], StringComparer.Ordinal)
            .ToDictionary(
                group => group.Key,
                group => group
                    .GroupBy(row => row["prop"], StringComparer.Ordinal)
                    .ToDictionary(values => values.Key, values => values.First().GetValueOrDefault("value"), StringComparer.Ordinal),
                StringComparer.Ordinal);
        var devicesByPoint = deviceTask.Result
            .Where(row => row.ContainsKey("pt"))
            .GroupBy(row => row["pt"], StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);

        // #600: bos:releaseOf is an IRI; the wire carries point ids. A target is always a point of this
        // same gateway (checked at ingest), so the gateway's own point set is enough to resolve it.
        var pointIdByUri = pointRows.ToDictionary(
            row => row["pt"], row => row.GetValueOrDefault("ptId", ""), StringComparer.Ordinal);

        var entries = pointRows.Select(point =>
        {
            attributesByPoint.TryGetValue(point["pt"], out var attributes);
            attributes ??= EmptyAttributes;
            devicesByPoint.TryGetValue(point["pt"], out var device);
            device ??= EmptyBinding;

            var localId = attributes.GetValueOrDefault(Prop_LocalId);
            var bacnetDeviceId = attributes.GetValueOrDefault(Prop_DeviceIdBacnet);
            var bacnetObjectType = attributes.GetValueOrDefault(Prop_ObjectTypeBacnet);
            var bacnetInstanceNo = attributes.GetValueOrDefault(Prop_InstanceNoBacnet);

            return new GatewayPointEntry
            {
                PointId = point.GetValueOrDefault("ptId", ""),
                LocalId = localId,
                BacnetDeviceId = bacnetDeviceId,
                BacnetObjectType = bacnetObjectType,
                BacnetInstanceNo = bacnetInstanceNo,
                Unit = attributes.GetValueOrDefault(Prop_Unit),
                Writable = attributes.TryGetValue(Prop_Writable, out var writable) ? writable == "true" : null,
                DataType = attributes.GetValueOrDefault(Prop_DataType),
                MinValue = attributes.GetValueOrDefault(Prop_MinValue),
                MaxValue = attributes.GetValueOrDefault(Prop_MaxValue),
                EnumLabels = attributes.GetValueOrDefault(Prop_EnumLabels),
                Protocol = GatewayPointProtocolResolver.Resolve(
                    attributes.GetValueOrDefault(Prop_Protocol), bacnetDeviceId, bacnetObjectType, bacnetInstanceNo, localId),
                ReleaseOf = attributes.GetValueOrDefault(Prop_ReleaseOf) is { } releaseOfUri
                            && pointIdByUri.TryGetValue(releaseOfUri, out var releaseOfId)
                    ? releaseOfId
                    : null,
                DeviceDtId = device.GetValueOrDefault("devDt"),
                DeviceId = device.GetValueOrDefault("devId"),
                DeviceName = device.GetValueOrDefault("devName"),
            };
        }).ToArray();

        // #600: a release point has no native addressing of its own — the write lands on its target's
        // BACnet object — so it takes the target's protocol rather than resolving to null. An
        // unresolvable target (ReleaseOf null) is left as-is; the ingest check rejects that twin.
        var entryByPointId = entries
            .GroupBy(e => e.PointId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            if (entry.ReleaseOf is { } target
                && entryByPointId.TryGetValue(target, out var targetEntry)
                && targetEntry.Protocol is { } targetProtocol)
                entry.Protocol = targetProtocol; // a target with no protocol must not erase this point's own
        }

        return entries;
    }

    private static readonly IReadOnlyDictionary<string, string> EmptyBinding =
        new Dictionary<string, string>();
    private static readonly Dictionary<string, string?> EmptyAttributes = new();

    private async Task<IReadOnlyList<IReadOnlyDictionary<string, string>>> QueryGatewayPointAttributes(
        string gatewayId)
    {
        var sparql = $@"{Prefixes}
SELECT ?pt ?prop ?value
WHERE {{
  ?pt a <{Cls_Point}> ; <{Prop_GatewayId}> ""{EscapeStringLiteral(gatewayId)}"" .
  VALUES ?prop {{
    <{Prop_LocalId}> <{Prop_DeviceIdBacnet}> <{Prop_ObjectTypeBacnet}>
    <{Prop_InstanceNoBacnet}> <{Prop_Unit}> <{Prop_Writable}> <{Prop_DataType}>
    <{Prop_MinValue}> <{Prop_MaxValue}> <{Prop_EnumLabels}> <{Prop_Protocol}> <{Prop_ReleaseOf}>
  }}
  ?pt ?prop ?value .
}}";
        return await _client.QueryAsync(sparql).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<IReadOnlyDictionary<string, string>>> QueryGatewayPointDevices(
        string gatewayId)
    {
        var sparql = $@"{Prefixes}
SELECT ?pt ?devDt ?devId ?devName
WHERE {{
  ?pt a <{Cls_Point}> ; <{Prop_GatewayId}> ""{EscapeStringLiteral(gatewayId)}"" .
  ?dev a <{Cls_Equipment}> ; <{Prop_HasPoint}> ?pt ; <{Prop_Id}> ?devId .
  BIND(?dev AS ?devDt)
  OPTIONAL {{ ?dev <{Prop_Name}> ?devName . }}
}}
ORDER BY ?pt ?devDt";
        return await _client.QueryAsync(sparql).ConfigureAwait(false);
    }

    public async Task<string[]> ListGatewayIds()
    {
        var sparql = $@"{Prefixes}
SELECT DISTINCT ?gw WHERE {{ ?pt a <{Cls_Point}> ; <{Prop_GatewayId}> ?gw . }}
ORDER BY ?gw";

        var rows = await _client.QueryAsync(sparql);
        return rows
            .Select(r => r.GetValueOrDefault("gw", ""))
            .Where(g => !string.IsNullOrEmpty(g))
            .ToArray();
    }

    public async Task<ResourceSearchHit[]> SearchResources(string? q, string? type, string? buildingDtId, IReadOnlyList<string> tags, int limit, int offset)
    {
        // The builder is pure and interpolates the scope into an IRI reference in every UNION
        // branch, so an unusable scope is refused before it is handed over.
        if (!string.IsNullOrEmpty(buildingDtId) && !IsUsableDtId(buildingDtId)) return [];

        var sparql = ResourceSearchQueryBuilder.Build(q, type, buildingDtId, tags, limit, offset);
        var rows = await _client.QueryAsync(sparql);
        return rows.Select(r => new ResourceSearchHit
        {
            Type = r.GetValueOrDefault("type", ""),
            DtId = r.GetValueOrDefault("dt", ""),
            Id = r.GetValueOrDefault("id", ""),
            Name = r.GetValueOrDefault("name", ""),
            // When the search was building-scoped the owning building is known; otherwise leave null.
            BuildingDtId = string.IsNullOrEmpty(buildingDtId) ? null : buildingDtId,
        }).ToArray();
    }

    public async Task<ResourceSearchHit[]> SearchResourcesFiltered(
        string? q, string? type, string? buildingDtId, IReadOnlyList<string> tags,
        ResourceAttributeFilter attrs, int limit, int offset, CancellationToken ct = default)
    {
        if (!string.IsNullOrEmpty(buildingDtId) && !IsUsableDtId(buildingDtId)) return [];

        var sparql = ResourceSearchQueryBuilder.Build(q, type, buildingDtId, tags, limit, offset, attrs);
        var rows = await _client.QueryAsync(sparql, ct).ConfigureAwait(false);
        return rows.Select(r => new ResourceSearchHit
        {
            Type = r.GetValueOrDefault("type", ""),
            DtId = r.GetValueOrDefault("dt", ""),
            Id = r.GetValueOrDefault("id", ""),
            Name = r.GetValueOrDefault("name", ""),
            BuildingDtId = string.IsNullOrEmpty(buildingDtId) ? null : buildingDtId,
        }).ToArray();
    }

    public async Task<ResourceFacetRow[]> ListFacetRows(
        string? q, string? buildingDtId, IReadOnlyList<string> tags, int rowCap, CancellationToken ct = default)
    {
        if (!string.IsNullOrEmpty(buildingDtId) && !IsUsableDtId(buildingDtId)) return [];

        var sparql = ResourceSearchQueryBuilder.BuildFacetRows(q, buildingDtId, tags, rowCap);
        var rows = await _client.QueryAsync(sparql, ct).ConfigureAwait(false);
        return rows.Select(r => new ResourceFacetRow
        {
            Type = r.GetValueOrDefault("type", ""),
            DtId = r.GetValueOrDefault("dt", ""),
            Id = r.GetValueOrDefault("id", ""),
            DeviceType = r.GetValueOrDefault("deviceType"),
            PointType = r.GetValueOrDefault("pointType"),
            Unit = r.GetValueOrDefault("unit"),
            GatewayId = r.GetValueOrDefault("gatewayId"),
        }).ToArray();
    }

    public async Task<ResourceTagUsage[]> ListTagUsage(string? prefix, CancellationToken ct = default)
    {
        var rows = await _client.QueryAsync(ResourceSearchQueryBuilder.BuildTagUsage(prefix), ct).ConfigureAwait(false);
        return rows.Select(r => new ResourceTagUsage
        {
            Type = r.GetValueOrDefault("type", ""),
            DtId = r.GetValueOrDefault("dt", ""),
            Id = r.GetValueOrDefault("id", ""),
            Tag = r.GetValueOrDefault("tagKey", ""),
        }).ToArray();
    }

    // ── helpers ──────────────────────────────────────────────────────────────

    private async Task<T[]> QueryEntitiesAsync<T>(string sparql, Func<IReadOnlyDictionary<string, string>, T> map)
    {
        var rows = await _client.QueryAsync(sparql);
        return rows.Select(map).ToArray();
    }

    private async Task<T[]> CachedQueryAsync<T>(string cacheKey, Func<Task<T[]>> factory)
        => await _cache.GetOrCreateAsync(cacheKey, async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = CacheTtl;
            return await factory();
        }) ?? Array.Empty<T>();

    // ── shared point / device projections ────────────────────────────────────
    //
    // #294 and #298 are the same defect twice: the point SELECT was hand-copied into three query
    // builders, they drifted, and a point carried different metadata depending on which endpoint
    // returned it. These are the one definition every point read path composes, so wiring a new
    // predicate reaches ListPoints, GetPoint and ListPointDetails together. Keep MapPoint's reads
    // aligned with PointVars.
    private const string PointVars =
        "?ptDt ?ptId ?ptName ?ptWritable ?ptSpec ?ptType ?ptGw ?devIdBac ?objType ?instNo ?ptInterval ?ptLocalId ?ptProtocol " +
        "?ptAlarmHigh ?ptAlarmLow ?ptWarnHigh ?ptWarnLow " +
        "?ptUnit ?ptScale ?ptTargetArea ?ptInstallArea ?ptMinPres ?ptMaxPres ?ptIsRelease ?ptNoTelemetry";

    private static readonly string PointOptionals = $@"
  OPTIONAL {{ ?pt <{Prop_Writable}> ?ptWritable . }}
  OPTIONAL {{ ?pt <{Prop_PointSpec}> ?ptSpec . }}
  OPTIONAL {{ ?pt <{Prop_PointType}> ?ptType . }}
  OPTIONAL {{ ?pt <{Prop_GatewayId}> ?ptGw . }}
  OPTIONAL {{ ?pt <{Prop_DeviceIdBacnet}> ?devIdBac . }}
  OPTIONAL {{ ?pt <{Prop_ObjectTypeBacnet}> ?objType . }}
  OPTIONAL {{ ?pt <{Prop_InstanceNoBacnet}> ?instNo . }}
  OPTIONAL {{ ?pt <{Prop_Interval}> ?ptInterval . }}
  OPTIONAL {{ ?pt <{Prop_LocalId}> ?ptLocalId . }}
  OPTIONAL {{ ?pt <{Prop_Protocol}> ?ptProtocol . }}
  OPTIONAL {{ ?pt <{Prop_AlarmHigh}> ?ptAlarmHigh . }}
  OPTIONAL {{ ?pt <{Prop_AlarmLow}> ?ptAlarmLow . }}
  OPTIONAL {{ ?pt <{Prop_WarnHigh}> ?ptWarnHigh . }}
  OPTIONAL {{ ?pt <{Prop_WarnLow}> ?ptWarnLow . }}
  OPTIONAL {{ ?pt <{Prop_Unit}> ?ptUnit . }}
  OPTIONAL {{ ?pt <{Prop_Scale}> ?ptScale . }}
  OPTIONAL {{ ?pt <{Prop_TargetArea}> ?ptTargetArea . }}
  OPTIONAL {{ ?pt <{Prop_InstallationArea}> ?ptInstallArea . }}
  OPTIONAL {{ ?pt <{Prop_MinPresValue}> ?ptMinPres . }}
  OPTIONAL {{ ?pt <{Prop_MaxPresValue}> ?ptMaxPres . }}
  BIND(EXISTS {{ ?pt <{Prop_ReleaseOf}> ?ptReleaseTarget . }} AS ?ptIsRelease)
  BIND(EXISTS {{ ?pt <{Prop_ReportsTelemetry}> ?ptReports . FILTER(LCASE(STR(?ptReports)) IN (""false"", ""0"")) }} AS ?ptNoTelemetry)";

    /// <summary>
    /// Binds ?devTypeRaw / ?supplierRaw / ?ownerRaw / ?siteRaw for an already-bound ?dev (#298).
    /// </summary>
    /// <remarks>
    /// sbco:deviceType / supplier / owner / site describe the equipment, but a CSV-derived twin
    /// repeats them on every PointExt row because the point list is the import unit (see
    /// Fixtures/SeedData/sbco-sample.ttl, where only deviceType also reaches the EquipmentExt).
    /// So the equipment's own triple is read first and falls back to one of its points.
    ///
    /// The point-level lookup is an aggregating subquery rather than a plain join: the callers that
    /// need this already walk ?dev→?gwPt (and, in ListPointDetails, ?dev→?pt), so a third
    /// equipment→point join would multiply rather than add. The subquery collapses to one row per
    /// device before the join, keeping the fan-out unchanged.
    /// </remarks>
    /// <param name="deviceUri">
    /// Scopes the subquery when the caller already knows the equipment; otherwise it aggregates
    /// once across the twin and joins on ?dev.
    /// </param>
    private static string DeviceAttrOptionals(string? deviceUri = null)
    {
        var scope = deviceUri is null ? "" : $"        VALUES ?dev {{ <{deviceUri}> }}\n";
        return $@"
  OPTIONAL {{ ?dev <{Prop_DeviceType}> ?devTypeOwn . }}
  OPTIONAL {{ ?dev <{Prop_Supplier}> ?supplierOwn . }}
  OPTIONAL {{ ?dev <{Prop_Owner}> ?ownerOwn . }}
  OPTIONAL {{ ?dev <{Prop_Site}> ?siteOwn . }}
  OPTIONAL {{
    {{
      SELECT ?dev (SAMPLE(?attrDevType) AS ?devTypePt) (SAMPLE(?attrSupplier) AS ?supplierPt)
                  (SAMPLE(?attrOwner) AS ?ownerPt) (SAMPLE(?attrSite) AS ?sitePt)
      WHERE {{
{scope}        ?dev a <{Cls_Equipment}> ; <{Prop_HasPoint}> ?attrPt .
        OPTIONAL {{ ?attrPt <{Prop_DeviceType}> ?attrDevType . }}
        OPTIONAL {{ ?attrPt <{Prop_Supplier}> ?attrSupplier . }}
        OPTIONAL {{ ?attrPt <{Prop_Owner}> ?attrOwner . }}
        OPTIONAL {{ ?attrPt <{Prop_Site}> ?attrSite . }}
      }}
      GROUP BY ?dev
    }}
  }}
  BIND(COALESCE(?devTypeOwn, ?devTypePt) AS ?devTypeRaw)
  BIND(COALESCE(?supplierOwn, ?supplierPt) AS ?supplierRaw)
  BIND(COALESCE(?ownerOwn, ?ownerPt) AS ?ownerRaw)
  BIND(COALESCE(?siteOwn, ?sitePt) AS ?siteRaw)";
    }

    // Aggregate form for the GROUP BY queries; the ungrouped GetDevice projects the ?*Raw variables
    // directly and picks the first bound row instead.
    private const string DeviceAttrAggregates =
        "(SAMPLE(?devTypeRaw) AS ?devType) (SAMPLE(?supplierRaw) AS ?devSupplier) " +
        "(SAMPLE(?ownerRaw) AS ?devOwner) (SAMPLE(?siteRaw) AS ?devSite)";

    private const string DeviceAttrRawVars = "?devTypeRaw ?supplierRaw ?ownerRaw ?siteRaw";

    private static string BuildPointSelect(string? deviceUri) => deviceUri is null
        ? $@"{Prefixes}
SELECT {PointVars}
WHERE {{
  ?pt a <{Cls_Point}> ; <{Prop_Id}> ?ptId ; <{Prop_Name}> ?ptName .
  BIND(?pt AS ?ptDt){PointOptionals}
}}"
        : $@"{Prefixes}
SELECT {PointVars}
WHERE {{
  <{deviceUri}> <{Prop_HasPoint}> ?pt .
  ?pt a <{Cls_Point}> ; <{Prop_Id}> ?ptId ; <{Prop_Name}> ?ptName .
  BIND(?pt AS ?ptDt){PointOptionals}
}}";

    private static BuildingOS.Shared.Point MapPoint(IReadOnlyDictionary<string, string> r)
    {
        var minRaw = r.GetValueOrDefault("ptMinPres");
        var maxRaw = r.GetValueOrDefault("ptMaxPres");
        var min = NativeBoundInt32.Parse(minRaw);
        var max = NativeBoundInt32.Parse(maxRaw);
        return new()
        {
            DtId = r.GetValueOrDefault("ptDt", ""),
            Id = r.GetValueOrDefault("ptId", ""),
            Name = r.GetValueOrDefault("ptName", ""),
            Writable = r.TryGetValue("ptWritable", out var w) ? w == "true" : null,
            Specification = r.GetValueOrDefault("ptSpec"),
            Type = r.GetValueOrDefault("ptType"),
            GatewayName = r.GetValueOrDefault("ptGw"),
            DeviceIdBacnet = r.GetValueOrDefault("devIdBac"),
            ObjectTypeBacnet = r.GetValueOrDefault("objType"),
            InstanceNoBacnet = TryParseNullableInt(r.GetValueOrDefault("instNo")),
            Interval = ParseInterval(r.GetValueOrDefault("ptInterval")),
            LocalId = r.GetValueOrDefault("ptLocalId"),
            Protocol = GatewayPointProtocolResolver.Resolve(
                r.GetValueOrDefault("ptProtocol"),
                r.GetValueOrDefault("devIdBac"),
                r.GetValueOrDefault("objType"),
                r.GetValueOrDefault("instNo"),
                r.GetValueOrDefault("ptLocalId")),
            // #158 Phase 2a: opt-in alarm thresholds.
            AlarmHigh = TryParseNullableFloat(r.GetValueOrDefault("ptAlarmHigh")),
            AlarmLow = TryParseNullableFloat(r.GetValueOrDefault("ptAlarmLow")),
            WarnHigh = TryParseNullableFloat(r.GetValueOrDefault("ptWarnHigh")),
            WarnLow = TryParseNullableFloat(r.GetValueOrDefault("ptWarnLow")),
            // #298: descriptive metadata the seeds always carried but no query SELECTed, so every
            // consumer read null — the chart dropped the unit and scale, the point tables showed an
            // empty 対象エリア column, and the analog-control modal silently fell back to 0–100.
            // Min/MaxPresValue are the BACnet raw span; the control-write range is ControlSchema
            // (bos:minValue/maxValue) and stays authoritative — these are only its display fallback.
            Unit = r.GetValueOrDefault("ptUnit"),
            Scale = TryParseNullableFloat(r.GetValueOrDefault("ptScale")),
            TargetArea = r.GetValueOrDefault("ptTargetArea"),
            InstallationArea = r.GetValueOrDefault("ptInstallArea"),
            MinPresValue = min,
            MaxPresValue = max,
            HasUnrepresentableNativeBounds = (minRaw is not null && min is null) || (maxRaw is not null && max is null),
            // #635: EXISTS rather than OPTIONAL so a (malformed) multi-valued bos:releaseOf cannot
            // multiply the point's row. Both feed PointMonitoringPolicy.
            IsReleasePoint = IsTrue(r.GetValueOrDefault("ptIsRelease")),
            ReportsTelemetry = IsTrue(r.GetValueOrDefault("ptNoTelemetry")) ? false : null,
        };
    }

    private static Device MapDevice(IReadOnlyDictionary<string, string> r) =>
        new()
        {
            DtId = r.GetValueOrDefault("devDt", ""),
            Id = r.GetValueOrDefault("devId", ""),
            Name = r.GetValueOrDefault("devName", ""),
            GatewayId = r.GetValueOrDefault("devGw"),
            // Device.BuildingName had no assignment anywhere in the repository, so the point-detail
            // screen — which reads exactly this field — showed "-" no matter how complete the twin
            // was (#294). Populated by the two point-detail paths; still null for callers that do
            // not project ?devBuilding (ListDevices / GetDevice), where the building is not in scope.
            BuildingName = r.GetValueOrDefault("devBuilding"),
            // #298: sourced from DeviceAttrOptionals — the equipment's own triple, else one of its
            // points. Unassigned before, so the device screen printed "Owner : " with nothing after it.
            DeviceType = r.GetValueOrDefault("devType"),
            Supplier = r.GetValueOrDefault("devSupplier"),
            Owner = r.GetValueOrDefault("devOwner"),
            Site = r.GetValueOrDefault("devSite"),
        };

    /// <summary>First non-empty binding of <paramref name="key"/> across rows — the ungrouped
    /// equivalent of the SAMPLE() the GROUP BY queries use.</summary>
    private static string? FirstBound(IReadOnlyList<IReadOnlyDictionary<string, string>> rows, string key)
        => rows.Select(r => r.GetValueOrDefault(key)).FirstOrDefault(v => !string.IsNullOrEmpty(v));

    private static string EscapeStringLiteral(string s) => s.Replace("\\", "\\\\").Replace("\"", "\\\"");

    private static bool IsTrue(string? value) => value is "true" or "1";

    private static int? TryParseNullableInt(string? value)
        => int.TryParse(value, out var parsed) ? parsed : null;

    // #720: "-" declares "no periodic interval" exactly like "0", so it reads as 0 (not as an unparseable null,
    // which would mean "undeclared" and fall back to the system default threshold).
    internal static float? ParseInterval(string? value)
        => value?.Trim() == "-" ? 0f : TryParseNullableFloat(value);

    // sbco:interval literals are culture-independent (e.g. "60"); parse with the invariant culture so
    // a comma-decimal locale can't misread them.
    private static float? TryParseNullableFloat(string? value)
        => float.TryParse(value, System.Globalization.NumberStyles.Float,
               System.Globalization.CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : null;

    // ── Metadata helpers ──────────────────────────────────────────────────────

    /// <summary>
    /// Maps one entity from the first row and attaches identifiers/customTags from all rows.
    /// Uses DistinctBy to collapse any cross-product rows produced by independent OPTIONAL joins.
    /// </summary>
    private static T MapWithMetadata<T>(
        IReadOnlyList<IReadOnlyDictionary<string, string>> rows,
        Func<IReadOnlyDictionary<string, string>, T> mapEntity)
        where T : class
    {
        var entity = mapEntity(rows[0]);
        if (entity is Building b)
        {
            b.Identifiers = ExtractIdentifiers(rows);
            b.CustomTags   = ExtractCustomTags(rows);
        }
        else if (entity is Floor f)
        {
            f.Identifiers = ExtractIdentifiers(rows);
            f.CustomTags   = ExtractCustomTags(rows);
        }
        else if (entity is Space s)
        {
            s.Identifiers = ExtractIdentifiers(rows);
            s.CustomTags   = ExtractCustomTags(rows);
        }
        return entity;
    }

    private static Dictionary<string, string> ExtractIdentifiers(
        IReadOnlyList<IReadOnlyDictionary<string, string>> rows) =>
        rows.Where(r => r.ContainsKey("identKey") && r.ContainsKey("identVal"))
            .DistinctBy(r => r["identKey"])
            .ToDictionary(r => r["identKey"], r => r["identVal"]);

    private static Dictionary<string, bool> ExtractCustomTags(
        IReadOnlyList<IReadOnlyDictionary<string, string>> rows) =>
        rows.Where(r => r.ContainsKey("tagKey") && r.ContainsKey("tagBoolVal"))
            .DistinctBy(r => r["tagKey"])
            .ToDictionary(r => r["tagKey"], r => r["tagBoolVal"] == "true");

    // ── UpdateResourceMetadataAsync ───────────────────────────────────────────

    public async Task UpdateResourceMetadataAsync(
        string dtId,
        Dictionary<string, string?>? identifiers,
        Dictionary<string, bool?>? customTags,
        CancellationToken ct)
    {
        // The one write on this class, and the only guard here that throws: the dtId is the subject
        // of a DELETE/INSERT, so an injected value could rewrite triples the caller does not own,
        // and a silent no-op would report a 204 for a change that never happened. Callers reach this
        // only after an existence probe that already refuses an unusable dtId, so a throw here is an
        // assertion about a caller that skipped it, not an error path the API can produce.
        if (!IsUsableDtId(dtId))
            throw new ArgumentException(
                "dtId must be a well-formed absolute IRI; it is interpolated into a SPARQL IRI reference.",
                nameof(dtId));

        var sb = new System.Text.StringBuilder();
        var nodeIdx = 0;

        if (identifiers != null)
        {
            foreach (var (key, value) in identifiers)
            {
                var escapedKey = EscapeStringLiteral(key);
                // Always delete the existing entry for this key first.
                sb.Append($@"DELETE {{
  <{dtId}> <{Prop_Identifiers}> ?entry .
  ?entry ?p ?v .
}} WHERE {{
  <{dtId}> <{Prop_Identifiers}> ?entry .
  ?entry a <{Cls_KeyStringMapEntry}> ; <{Prop_Key}> ""{escapedKey}"" .
  ?entry ?p ?v .
}} ;
");
                if (value != null)
                {
                    var escapedVal = EscapeStringLiteral(value);
                    var label = SafeBlankNodeLabel(key, nodeIdx++);
                    sb.Append($@"INSERT DATA {{
  <{dtId}> <{Prop_Identifiers}> _:{label} .
  _:{label} a <{Cls_KeyStringMapEntry}> ; <{Prop_Key}> ""{escapedKey}"" ; <{Prop_Value}> ""{escapedVal}"" .
}} ;
");
                }
            }
        }

        if (customTags != null)
        {
            foreach (var (key, value) in customTags)
            {
                var escapedKey = EscapeStringLiteral(key);
                sb.Append($@"DELETE {{
  <{dtId}> <{Prop_CustomTags}> ?entry .
  ?entry ?p ?v .
}} WHERE {{
  <{dtId}> <{Prop_CustomTags}> ?entry .
  ?entry a <{Cls_KeyBoolMapEntry}> ; <{Prop_Key}> ""{escapedKey}"" .
  ?entry ?p ?v .
}} ;
");
                if (value != null)
                {
                    var boolLiteral = value.Value ? "true" : "false";
                    var label = SafeBlankNodeLabel(key, nodeIdx++);
                    sb.Append($@"INSERT DATA {{
  <{dtId}> <{Prop_CustomTags}> _:{label} .
  _:{label} a <{Cls_KeyBoolMapEntry}> ; <{Prop_Key}> ""{escapedKey}"" ; <{Prop_Value}> ""{boolLiteral}""^^xsd:boolean .
}} ;
");
                }
            }
        }

        if (sb.Length == 0) return;

        var sparqlUpdate = $"{Prefixes}{sb.ToString().TrimEnd().TrimEnd(';').TrimEnd()}";
        await _client.UpdateAsync(sparqlUpdate, ct).ConfigureAwait(false);
    }

    // ── helpers ──────────────────────────────────────────────────────────────
    private static string SafeBlankNodeLabel(string key, int idx) =>
        // SPARQL PN_CHARS forbids spaces, slashes, colons, etc. — use a counter-based label instead.
        $"n{idx}";
}
