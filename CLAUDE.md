# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## Project Overview

Building OS is an open-source IoT platform for smart building management. Built with .NET 10 backend and Next.js 16 frontend. Collects data from building equipment (HVAC, power meters, environmental sensors) via MQTT / NATS, stores telemetry in a Parquet lake on MinIO, and provides REST + gRPC APIs with a Next.js dashboard.

## Architecture

```
IoT Devices (MQTT / Azure IoT Hub)
        │
        ▼
  Mosquitto / Hono        ← MQTT broker (extensible connector layer)
  Azure IoT Hub           ← optional: for bridging existing building systems
        │
        ▼
      NATS JetStream      ← core message bus
        │
   ┌────┴────┐
   │         │
ConnectorWorker × N       ← per-protocol workers (BACnet, HVAC, …)
   │
   ▼
 NATS (building-os.validated.telemetry)
   │
   ▼
ParquetLakeWriterWorker   ← flushes validated telemetry to Parquet lake (MinIO)
   │
   ▼
MinIO (Parquet lake)      ← telemetry store (warm/cold)
   │
   ▼
API Server (ASP.NET Core) ← REST + gRPC
   │
   ▼
Web Client (Next.js)      ← real-time dashboard + (admin) workspace (user/permission management)
```

**Digital twin:** OxiGraph (SPARQL) manages the building → floor → space → device hierarchy.  
**Blob storage:** MinIO (S3-compatible), cold data exported as Parquet.  
**Authentication:** Keycloak (OIDC / JWT).  
**Observability:** OpenTelemetry → Prometheus + Grafana + Loki + Tempo.

## Build and Run Commands

### Backend (.NET) — from `DotNet/` directory
```bash
dotnet restore
dotnet build
dotnet test --filter "FullyQualifiedName!~IntegrationTest"   # unit tests only
dotnet test BuildingOS.IntegrationTest                        # integration tests (Docker required)
#   PostgreSQL tests use plain postgres:16 (POSTGRES_TEST_IMAGE overrides); pgBouncer is pinned to
#   edoburu/pgbouncer:v1.26.1-p0 (PGBOUNCER_TEST_IMAGE overrides, e.g. a mirror). TimescaleDB is an optional warm store, so
#   its tests ([TimescaleFact], collection "Timescale") skip unless INTEGRATION_TIMESCALE=true.
dotnet test --filter "FullyQualifiedName~TestName"            # run a specific test

# API Server
cd BuildingOS.ApiServer
dotnet run --launch-profile WithLocal     # uses local Docker services

# ConnectorWorker
cd BuildingOS.ConnectorWorker
NATS_URL=nats://localhost:4222 dotnet run
```

### Frontend (Next.js) — from `web-client/` directory
```bash
yarn install
yarn dev                    # dev server with Turbopack
yarn build
yarn lint
yarn format:check
yarn format:write
yarn typecheck
yarn generate               # regenerate TypeScript types from proto files via Buf
```

> User/permission management (the former `admin-console` app) now lives in the web-client `(admin)`
> workspace under `/admin` — there is no separate admin app.

### Local Development Services
> **`building-os.minio` runs RustFS, not MinIO (#489):** MinIO deleted `minio/minio` from Docker
> Hub on 2026-09-11, and the `quay.io/minio/minio` fallback some projects used is also unauthorized
> as of 2026-09-25 (both verified dead across every tag, not just one). RustFS
> ([rustfs/rustfs](https://github.com/rustfs/rustfs), Apache-2.0, S3-API-compatible) is the only
> still-published option and has been verified as a drop-in for this codebase's `AmazonS3Client`
> usage (`MinioBlobStorage`, `LakeRetentionHostedService`'s ILM). Only
> `docker-compose.oss.yaml`'s `building-os.minio` image/healthcheck changed — service name, ports,
> and `MINIO_*` env var names are untouched. Production IaC (`opentofu/modules/minio`) is unaffected;
> RustFS as a cold-tier archive sink is tracked separately in #489.
> **Already running the old MinIO-backed stack and want to keep its data?** MinIO's and RustFS's
> on-disk formats are not interchangeable — mounting the existing `minio_data` volume straight into
> RustFS makes its contents unreadable rather than migrating them. Run
> `scripts/migrate-minio-to-rustfs.sh <existing building-os.minio container>` (S3-API-level copy,
> verified end-to-end) before `docker compose -f docker-compose.oss.yaml up -d`. A fresh clone has no prior volume and needs
> none of this.
```bash
docker compose -f docker-compose.oss.yaml up -d   # NATS, PostgreSQL 16, OxiGraph, MinIO(RustFS), Keycloak, ConnectorWorker, GatewayBridge
docker compose -f docker-compose.oss.yaml down
docker compose up -d   # Redis (legacy helper service)

# Gateway gRPC endpoints (distinct services/ports by the ingress/egress split, #178):
#   ConnectorWorker GatewayIngress (telemetry ingest)  → enable with GRPC_INGRESS_PORT (e.g. 5051)
#   GatewayBridge   GatewayEgress  (control plane)     → host port 5052 (always in the oss stack)
# External BOWS / nexus-gateway egress agent: E2E_BOS_EGRESS_ADDR=localhost:5052 (NOT 5051).

# Observability (Prometheus/Grafana/Loki/Tempo/otel-collector/postgres-exporter/nats-exporter) is OPTIONAL and NOT
# in the base stack (A-7, cost optimization). Apps degrade gracefully without it — PROMETHEUS_URL and
# OTEL_EXPORTER_OTLP_ENDPOINT are no-ops when the targets are unreachable. Opt in with:
docker compose -f docker-compose.oss.yaml --profile observability up -d

# MQTT broker is OPTIONAL and NOT in the base stack (#25). Scenario A (Mosquitto) is opt-in:
MQTT_HOST=building-os.mosquitto docker compose -f docker-compose.oss.yaml --profile mqtt up -d

# Warm-tier mode (#216): default is parquet (telemetry → Parquet lake on MinIO; the Python
# telemetry-consumer is gated behind the `timescale` profile and does NOT start by default).
# To run the legacy TimescaleDB warm path instead:
WARM_STORE=timescale docker compose -f docker-compose.oss.yaml --profile timescale up -d
```

> **Breaking change (#216 + #234):** Warm tier defaults to `parquet`; **TimescaleDB is dropped from the
> default stack and kept as a selectable opt-in** (default DB image is `postgres:16`). Telemetry and
> `point_control_audit` use the unified Parquet lake (MinIO) and shared PostgreSQL respectively by
> default. Select the legacy warm store with `WARM_STORE=timescale` (bring your own TimescaleDB + set
> `TIMESCALE_CONNECTION_STRING`). See `docs/architecture/oss-warm-parquet-lake.md` and `docs/architecture/oss-tier-architecture.md`.

### Code Generation — from `Tools/` directory
```bash
./generate-dotnet-entities-from-schema.bash   # C# entities from JSON Schema
./generate_swagger.bash                        # OpenAPI definition (API Server must be running)
./sync-type.bash                               # sync frontend Aspida types from Swagger
./build-and-push-api-server.bash               # build and push API Server Docker image
./add-migration-file.bash                      # add EF Core migration
```

## Project Structure

```
DotNet/
├── BuildingOS.ApiServer/        # ASP.NET Core REST + gRPC API
│   ├── Controllers/             # API endpoints
│   └── Startup/                 # DI configuration
├── BuildingOS.ConnectorWorker/  # NATS connector worker host (+ optional gRPC GatewayIngress on GRPC_INGRESS_PORT)
│   ├── Connectors/              # per-protocol workers (BACnet, HVAC, …) + GatewayIngress (gRPC telemetry ingest)
│   └── Infrastructure/          # KandtDeviceControlHandler (IoT Hub direct method)
├── BuildingOS.GatewayBridge/    # gRPC ⇄ NATS egress bridge for the external BOWS connector (control plane)
│   ├── Services/                # GatewayEgress (bidi, per-gateway)
│   ├── Infrastructure/          # core-NATS egress bus / connection registry
│   └── Mapping/                 # ControlCommand mapper
├── BuildingOS.Shared/           # domain layer, infrastructure, shared libraries
│   ├── Defines/Schemas/         # JSON Schema definitions (source of truth for entities)
│   ├── Defines/Entities/        # auto-generated entity classes — do NOT edit manually
│   ├── Domain/                  # domain entities and business logic
│   ├── Infrastructure/          # repositories, OxiGraph, MinIO, NATS, Keycloak
│   └── Migrations/              # EF Core migrations (PostgreSQL, user/group/authorization tables)
├── BuildingOS.IntegrationTest/  # Testcontainers integration tests
└── BuildingOS.Shared.Test/      # xUnit unit tests

web-client/src/
├── app/                         # Next.js App Router
│   ├── (auth)/                  # auth pages (sign-in)
│   └── (protected)/             # routes requiring authentication
├── components/                  # shared React components
├── lib/
│   ├── auth/                    # Keycloak OIDC config
│   ├── infra/aspida-client/     # auto-generated Aspida types — do NOT edit manually
│   ├── infra/grpc-client/       # gRPC-web client for device control streaming
│   └── gen/                     # auto-generated gRPC TypeScript from proto files
├── middleware.ts                # auth middleware
└── app/(protected)/(admin)/     # (admin) workspace — user/group/permission management
                                 #   (formerly the standalone admin-console app)

proto/
├── greet.proto                  # Greeter service + server-streaming notifications
├── point_control.proto          # PointControlService for device control streaming
├── telemetry_notification.proto # TelemetryNotificationService — latest-value push to the browser (#636)
├── gateway_egress.proto         # GatewayEgress (bidi) — BOWS control plane (GatewayBridge)
└── gateway_ingress.proto        # GatewayIngress (client-stream telemetry) — hosted in ConnectorWorker

Tools/
├── auth-proxy-server/           # Python proxy to bypass Keycloak in local dev
├── development-edge-device/     # IoT device simulator (MQTT / IoT Hub)
└── workload-test-project/       # load testing

kubernetes/                      # Helm charts
opentofu/                        # OpenTofu (Terraform) IaC
argocd/                          # ArgoCD GitOps manifests
observability/                   # Prometheus / Grafana / Loki / Tempo config
```

## Key Development Patterns

### .NET Coding Conventions
```csharp
// Always pass CancellationToken in async methods
public async Task<IActionResult> GetAsync(CancellationToken ct)
{
    var data = await _service.GetDataAsync(ct).ConfigureAwait(false);
    return Ok(data);
}

// Structured logging — never use string interpolation
_logger.LogInformation("Processing device {DeviceId} with {PointCount} points", deviceId, pointCount);

// AsNoTracking() for read-only queries
var entities = await _context.Buildings.AsNoTracking().ToListAsync(ct);
```

### Adding New Connectors

Connectors are long-running `BackgroundService` workers that subscribe to a NATS `building-os.raw.*` subject, normalise the payload, and republish to `building-os.validated.telemetry`.

1. Create JSON Schema in `BuildingOS.Shared/Defines/Schemas/`
2. Run `./generate-dotnet-entities-from-schema.bash` to generate entity classes
3. Implement the worker in `BuildingOS.ConnectorWorker/Connectors/` extending `ConnectorWorkerBase`
4. Register it in `BuildingOS.ConnectorWorker/Program.cs`
5. Add unit tests in `BuildingOS.Shared.Test/`

NATS subject → worker mapping:

| Subject | Worker |
|---------|--------|
| `building-os.raw.hvac` | HvacConnectorWorker |
| `building-os.raw.bacnet` | BacnetConnectorWorker |
| `building-os.raw.environmental` | EnvironmentalConnectorWorker |
| `building-os.raw.electric` | ElectricConnectorWorker |
| `building-os.raw.behavior` | BehaviorConnectorWorker |
| `building-os.raw.mqtt` | MqttConnectorWorker (Mosquitto 経由デバイス — Scenario A) |
| `building-os.raw.hono` | HonoConnectorWorker (Hono AMQP Northbound 経由デバイス — Scenario B) |
| `building-os.control.request` | NatsPointControlWorker (in-process handlers: Hono / Kandt) |
| `building-os.control.request.gw.{gatewayId}` | GatewayBridge (per-gateway egress; BacnetSim/BOWS) |

gRPC ingress (telemetry ingest 正本): the **GatewayIngress** gRPC service is hosted by ConnectorWorker
(enabled only when `GRPC_INGRESS_PORT` is set; otherwise no listener). The contract is **point-id
based** — BuildingOS and the gateway share the point list, so the gateway resolves protocol-native
addressing to a `point_id` locally and a `TelemetryFrame` carries only `gateway_id` + `point_id` +
`value` + `timestamp` (+ optional `attributes`). The service enriches static metadata
(building/device/name) from the digital twin by `point_id` via `IPointMetadataCache` (a process-local
TTL cache over OxiGraph, so no per-frame graph query) and publishes straight to
`building-os.validated.telemetry` (no raw.{protocol} hop, no per-protocol connector for this path).
A frame with an unknown `point_id`, or whose `gateway_id` does not own that point in the twin, is
skipped (logged + metered). `gateway_id` global uniqueness is enforced at seed import
(`OxiGraphSeedHostedService` throws if a gateway_id spans multiple buildings). The egress half
(`GatewayEgress`) lives in GatewayBridge. (The MQTT/Hono connectors are unchanged — they serve devices
that do **not** share the point list and still resolve localId→pointId via `IPointIdFactory`.)

**Gateway point-list sync (#224):** the twin is the **source of truth** for the shared point list, and
gateways follow it via `GET /gateways/{gatewayId}/pointlist` (`GatewayProvisioningController`). It returns
the gateway-owned points with native addressing (`sbco:localId` / `deviceIdBacnet` / `objectTypeBacnet` /
`instanceNoBacnet`), unit, writable, control schema (`bos:*`) and device grouping, via
`IDigitalTwinDatabase.ListGatewayPointList`. Versioning is a **content-hash ETag** (`"sha256:..."`,
order-independent) with `If-None-Match`→`304` so gateways poll cheaply and refetch only on change. Auth is
**machine auth, not user RBAC**: the mTLS-terminating ingress injects the verified gateway id as a trusted
header (`IGatewayIdentityResolver`, default `X-Gateway-Id`); the endpoint requires it to match the path
(admin JWT bypasses for ops). The route has no `[AuthorizeFilter]`. Trust boundary + Traefik
`passTLSClientCert` wiring: `docs/architecture/oss-gateway-pointlist-sync.md`. Incremental diff is `?since={etag}`
(snapshot-cached, falls back to full). Push: the twin seed signals each gateway via
`building-os.pointlist.updated.gw.{id}` (`IPointListUpdatePublisher`) → GatewayBridge forwards
`EgressDown{PointListUpdate}` down the egress stream (`gateway_egress.proto` `EgressDown` is now a
oneof); the gateway revalidates via ETag (push is an optimization, ETag polling is the reliability
backstop).

> **Release (relinquish) points (#600):** a BACnet write stays in its priority slot until a Null is written
> to the same priority. RI models release as a **point**, not an API/proto change: a release point is an
> ordinary writable `PointExt` with `bos:dataType "enum"` + `bos:enumLabels {"1":"release"}` and
> `bos:releaseOf <target point IRI>`. `POST …/control` with `{ "value": 1 }` to it travels the normal control
> path (authz, ControlSchema — `0` is a 400 —, `point_control_audit`); the gateway turns it into a Null write
> on the target. The point list carries `releaseOf` (the target's **pointId**, `null` for ordinary points;
> the ETag is unchanged for a list with no release point) and the release point's `protocol` is inherited
> from the target (it has no native addressing of its own). `ReleaseOfIssueDetection` checks the
> declarations at import (preview `releaseOfIssues`; apply refuses, `allowOrphans` does not waive it) and logs
> an ERROR at startup seed. See `docs/architecture/oss-gateway-pointlist-sync.md`.

> **Onboarding a new gateway (#127):** the steps above (twin seed, control binding, ingress/egress
> ports, point-list polling) are consolidated into one checklist:
> `docs/guides/gateway-onboarding-checklist.md`.

### Device Control Flow

`ControlTypeResolver` resolves the egress ControlType + Body from the point's gateway **binding type**
(`IGatewayConnectionRegistry`, config-driven), replacing the old hard-coded Hono. Two transports:

1. **In-process handlers** — API Server → NATS (`building-os.control.request`) → NatsPointControlWorker → handler.
   The worker does **not** trust the wire-supplied `Type`: it re-resolves the gateway's
   `GatewayConnection` (`{ BindingType, Settings }`) from `IGatewayConnectionRegistry` by `GatewayId`,
   dispatches to the handler matching `BindingType`, and passes the resolved connection in
   (`ExecuteControlAsync(info, connection, ct)`). Adapters read **no env directly** — per-gateway
   host/credentials come from `connection.Settings`, so two same-binding gateways can target different
   hosts (#154 Phase 2).
   - **KandtDeviceControlHandler** — Azure IoT Hub direct method to the Kandt gateway (`Microsoft.Azure.Devices`); the gateway speaks BACnet downstream
   - **HonoDeviceControlHandler** — Eclipse Hono AMQP Northbound (`/command/{tenant}/{localId}`)
2. **GatewayBridge (BacnetSim / external BOWS)** — API Server → NATS per-gateway subject
   (`building-os.control.request.gw.{gatewayId}`) → GatewayBridge `GatewayEgress` bidi stream → BOWS →
   BACnet WriteProperty. The `ControlCommand` is **point-id canonical** (#181): it carries
   `control_id` + `point_id` + `present_value` + `priority`; the gateway resolves `point_id` → BACnet
   object/instance from the shared point list (the BACnet identity fields were removed from the proto).
   Results return on `building-os.control.result.{controlId}` → existing `WaitForResult`. GatewayBridge
   is a stateless/horizontally scalable egress control plane (per-gateway NATS routing). **Multi-connection
   (supersede):** a gateway reconnecting on the same replica while its prior stream is still half-open is
   accepted and the older stream is torn down (`GatewayConnectionRegistry.Register` cancels the previous
   `GatewayConnection.SupersededToken`), so exactly one active egress stream per gateway is kept without the
   old `AlreadyExists` reconnect lock-out — control commands are never fanned out to a stale duplicate.
   **Offline detection (#186):** the per-gateway command is sent as a NATS *request* — the bridge replica acks
   after forwarding it down the stream, so an offline gateway (no subscriber) surfaces as NATS
   no-responders and `PointController.Control` returns **503** immediately (metric
   `control.requests{result=gateway_offline}`) instead of letting the client wait out the result
   timeout. An ack timeout (replica present but slow) is treated as delivered; the result timeout
   remains the backstop. Telemetry
   **ingress** (`GatewayIngress`, client-stream) is hosted by ConnectorWorker, not GatewayBridge (gated
   on `GRPC_INGRESS_PORT`). See
   `docs/project/oss-egress-gateway-bridge-plan.md`, `docs/architecture/gateway-bridge-ingress-egress-split.md` and
   `DotNet/BuildingOS.GatewayBridge/README.md`.

> **Control confirmation (#637):** a gateway's SUCCESS only says the write was accepted. The twin can declare
> `bos:feedbackPoint` on a writable point (the point whose value shows the write took effect — itself when it reports
> its own present value), with optional `bos:feedbackWindowSec` (default 60, max 300) and `bos:feedbackTolerance`
> (numbers only). `PointController.Control` calls `ControlFeedbackCoordinator.BeginAsync` **before** publishing the
> command; after the gateway's SUCCESS it watches the feedback point through `LatestValueFeed` (#636) and decides
> `matched` (a value equal to the expected one in the window; readings timestamped before the command are ignored) /
> `mismatch` (decided only at the window's end, on the last reading) / `timeout` (none arrived) / `unavailable`
> (no feedback point, a release point, no expected value, interrupted). The expected value comes from the ControlSchema
> (`ControlExpectedValueResolver`). The outcome goes to `point_control_audit.feedback_*` and to
> `building-os.control.feedback.{controlId}` (its own subject, so the audit subscriber never reads it as a gateway
> outcome); `WaitForResult` sends it as a second event (`CONTROL_RESULT_FEEDBACK_*`, `feedback_value`) after SUCCESS,
> so a client reading only the first event is unaffected. **`WaitForResult` can be called again (#693):** leaving the
> stream (the client's deadline, a dropped connection) no longer discards anything — `NatsControlResultBus` keeps each
> control's outcome as a log that every call replays (a prepared one for its 6-minute retention), and a call on a replica
> that did not serve the POST, or after the log expired, is seeded from `point_control_audit` (`IControlOutcomeLookup`)
> and then follows the subjects. A FAILED control is not confirmed. The actual value is
> recorded and sent **only when the point confirms itself** — a separate feedback point's value is another point's
> telemetry, and reading this control's history (a read of the controlled point) does not imply reading that point,
> so only the outcome is kept. Correlation reads every value the hot store keeps (`LatestValueFeed.SubscribeEveryValue`),
> from dispatch — at `HOT_STORE_COALESCE_MS` (#625, default 100 ms) granularity: a value that is replaced within one
> coalescing interval is never seen, so a device that touches the setpoint and leaves it within 100 ms reads as a
> mismatch. Set `HOT_STORE_COALESCE_MS=0` if that matters more than ingest throughput. `ControlFeedbackSweeper`
> closes confirmations a stopped replica left `pending` as unavailable / `interrupted`. The import refuses an ill-formed
> `bos:feedbackPoint` (`FeedbackPointIssueDetection`: several targets, missing / id-less target, another gateway).
> Metrics: `building_os.control.feedback{result}`, `building_os.control.feedback_duration`.

### REST API versioning (#507, ADR-0008)

Every REST controller is mounted under **`/api/v1/…`** (`ApiRoutes.V1`); OpenAPI lists only `/api/v1` paths.
Path literals are **lower-kebab** (`/api/v1/my-resources`, `/api/v1/groups`) — never `[controller]`; a route test enforces it.
The pre-versioning paths (`/buildings`, `/telemetries/…`, `/api/Groups`, `/api/admin/…`, …) still work: `LegacyApiPathRewriter` rewrites them to `/api/v1` before routing and marks the
response `Deprecation` + `Link: rel="successor-version"`. New code and docs use `/api/v1`. Breaking changes ship
only as a new version (`/api/v2`) served alongside v1 for ≥ 6 months — see `docs/adr/0008-api-versioning.md`
for what counts as breaking; check a change with `make openapi-breaking` (oasdiff vs `origin/main`, after
`Tools/sync-type.bash`). Excluded: `/health`, gRPC/gRPC-web, `/swagger`, `/api-docs`, and — for security —
the gateway point list `GET /gateways/{gatewayId}/pointlist` (trusted-header machine auth that must stay off
the `/api` ingress route). Legacy hits: `building_os.api.legacy_requests{root}`. Deploy the API server before
the web client (the web client calls only `/api/v1`).

### Frontend API Integration (web-client)

| Client | When to use |
|--------|-------------|
| Aspida client (`src/lib/infra/aspida-client/`) | standard REST endpoints (type-safe, generated from Swagger) — the only generated REST client |
| gRPC client via `useControlExecution()` (`src/lib/infra/grpc-client/`) | device control streaming (point_control) |
| gRPC client via `useLatestValue(pointId)` (`src/lib/infra/grpc-client/`) | latest-value push on the point page (#636, `telemetry_notification`) |
| bespoke authenticated fetch (`src/lib/admin/http.ts`) | the few endpoints still outside the Aspida schema — resource-metadata writes and telemetry/control-audit reads that need custom response handling |
| resource/telemetry façade (`src/lib/resources/`, `src/lib/telemetry/`) | resource hierarchy + telemetry reads — **UI calls these, not aspida directly** |

The admin API (`/api/v1/users`, `/api/v1/groups`, `/api/v1/permissions`) is now in Swagger and the `(admin)` workspace modules (`src/lib/admin/fetch-{users,groups,permissions,hierarchy}.ts`) call the generated Aspida client via `apiClient().api.v1.users…` (#38 / #143, B-8). The bespoke `src/lib/admin/http.ts` helpers (Keycloak bearer token from the `oidc.access_token` cookie) now only back the resource/telemetry/control-audit repositories.

Aspida client is auto-generated from Swagger. After API changes, run `./sync-type.bash` to update frontend types.

> **Resource/telemetry access façade:** UI/components do **not** import aspida `@types` directly for
> resources or telemetry. `src/lib/resources/` (domain types + `repository.ts` + pure `mapping.ts`/
> `search.ts`/`keys.ts` + injectable `tree-loaders.ts`) and `src/lib/telemetry/` (`repository.ts` +
> pure `mapping.ts`) wrap `apiClient()` so an API/Swagger change is absorbed in one place. Telemetry
> reads route through the unified `GET /api/v1/telemetries/query` (tier auto-selection + granularity +
> latest), not the per-tier hot/warm/cold endpoints. The resource explorer at `/resources`
> (`components/resources/`: tree view + detail + search) is the operator landing page; the old
> `/buildings` list redirects there while the per-resource detail deep links
> (`/buildings/[id]`, `/floors/[id]`, …) are unchanged. Cross-resource search is `GET /api/v1/resources/search`
> (OxiGraph SPARQL via `ResourceSearchQueryBuilder`, authorized by `AuthorizedTwinView.SearchAsync`).

> **Health events (#455):** `/health` has a second tab (`?view=events`) for the persisted events behind the
> `HEALTH_EVALUATOR_*` rows above: `GET /api/v1/health/events` (lifecycle `open|cleared` and ack
> `acked|unacked` are **separate** query params — never a combined state) and `POST …/{id}/ack` (admin /
> operator; idempotent; the first acknowledger stays; audited once as `health-event` in `admin_audit`). An
> event is listed only to a caller who can read its point (or a point behind its gateway); one they cannot
> read is a 404 on ack, not a 403. UI: `lib/health/events.ts` (+ `components/health/health-events-view.tsx`,
> and "この Point の直近イベント" on the point page). Design: ADR-0005 "Phase 2b 設計".
> **Not-monitored points (#635, #720):** release points (`bos:releaseOf`), points the twin declares
> `bos:reportsTelemetry false`, and points whose `sbco:interval` is `0` or `-` (no periodic interval — an unpolled
> command/setpoint or an event-type point; `-` reads as `0` in the API) are not classified (`healthStatus: NotMonitored`, hidden unless
> `includeUnmonitored=true`, counted apart as `summary.notMonitored`); the evaluator raises nothing for them and
> closes an event already open on one at once with `clearReason: "not_monitored"`. `writable` alone never excludes a point.

> **`/resources` facets (#454):** the explorer's search box filters by q / type / customTags and by
> structured attributes — `deviceType` / `pointType` / `unit` / `gatewayId` (values within a group are
> ORed, groups ANDed) — through `GET /api/v1/resources/search` (attribute params take
> `AuthorizedTwinView.SearchFilteredAsync`; without them the original path is untouched). Counts come from
> `GET /api/v1/resources/facets` (a group's counts exclude its own selection so the alternatives stay
> visible; authorization is applied per row before counting; empty for group-manager) and tag
> autocomplete from `GET /api/v1/resources/tags`. **Data health (Freshness / Alarm, Points only) is
> answered by `GET /api/v1/telemetry/health`, not by these** — `lib/resources/search-dispatch.ts` routes a
> health condition to the health API alone (the two are never joined in the UI), so choosing health clears
> the asset attributes and vice versa. The whole form is mirrored to the URL (`search-filters.ts`).

> **Latest-value push (#636):** the point page follows its latest value over the gRPC-web server stream
> `TelemetryNotificationService.WatchLatest(point_ids)` instead of reading it once. The API server keeps its **one**
> `telemetry-latest` KV watch (`NatsKvPointLastSeenIndexWorker`, the same one behind data health) and fans it out in
> process (`LatestValueFeed`: a snapshot first, then the newest value per point — a slow reader skips to the newest
> rather than working through a backlog); each replica serves its own streams. Unlike the control-result stream it is
> **authorized**: `authenticatedGrpcTransport` sends the `oidc.access_token` bearer, and the service refuses the call
> (`Unauthenticated` / `PermissionDenied`, without naming the point) unless the caller can read every requested point
> (`IAuthorizedTwinView.GetPointAsync`); 1..100 points per stream. A stream ends cleanly after 5 minutes, or at the
> token's `exp` if sooner, and the client reconnects silently — so a revoked permission or expired token stops it
> within that bound. The REST read stays the first paint and the manual
> refresh; a pushed sample replaces it only when newer. `useLatestValue` reconnects with 1s→30s backoff and stops on
> Unauthenticated/PermissionDenied/InvalidArgument/Unimplemented. Metrics: `building_os.telemetry_feed.{subscribers,
> events_sent{kind},dropped,delivery_latency}`. Latency is the KV write (≤ `HOT_STORE_COALESCE_MS`, #625) plus the push.

### Help content (content-as-code, #149)

In-app help is **content-as-code** in `web-client/src/lib/help/` (typed TS, i18n = ja): `content.ts`
holds the glossary + help entries (the single source of truth, also intended as future LLM prompt
material), `resolve.ts` has the pure resolution logic (`resolveHelp` / `resolveTerm` / `relatedTerms`).
UI: `HelpButton` (binds a screen to its `helpKey`, opens `HelpDrawer`) and `GlossaryTooltip`
(`src/components/help/`). Add help by extending the arrays in `content.ts` — no RAG/runtime fetch.

### Onboarding tour (#150)

First-login guided tour in `web-client/src/lib/onboarding/` (content reuses D-1 help by `helpKey`)
+ `src/components/onboarding/`. `select.ts` is pure (role-filter + resolve), `storage.ts` persists
skip/replay in localStorage (versioned key). `OnboardingTour` (mounted in `AppShell`, role-filtered,
auto-opens once) and `ReplayTourButton` (in the header, re-opens via a `REPLAY_EVENT`). Steps are
role-scoped (`admin`/`operator`/`viewer`).

### Help assistant (experimental/optional, #151)

Optional local-LLM help Q&A. **Off by default.** Backend: `POST /api/v1/assistant/chat` (JWT-gated, no
backdoor) returns 503 unless `ASSISTANT_LLM_URL` points at an OpenAI-compatible base (the local Ollama
optional profile: `docker compose --profile assistant up`, `ASSISTANT_LLM_URL=http://building-os.ollama:11434/v1`).
`AssistantPromptBuilder` (pure) injects the client-sent D-1 context + read-only guardrails and drops
any client "system" message; `AssistantService` proxies to `IAssistantLlmClient` (Ollama). **No control
actions, no RAG/vector DB.** Frontend: `src/lib/assistant/` (pure `buildAssistantContext`/`helpKeyForPath`)
+ `src/components/assistant/` (`AssistantChat` mounted in `AppShell`, shown only when
`NEXT_PUBLIC_ASSISTANT_ENABLED=true`).

### gRPC / Proto Workflow
1. Edit `.proto` files in `proto/`
2. Run `yarn generate` from `web-client/` to regenerate TypeScript types via Buf
3. Generated files land in `web-client/src/lib/gen/`
4. Backend `.csproj` files auto-compile protos at build time

### Twin traversal is topology only

Every read path that walks the twin — authorization ancestors (`OxiGraphHierarchyResolver`, the
**union** of every placement, never just the first SPARQL row), building/floor-scoped reads, search
scope, the #291 orphan check, the #292 ingress reachability and descendant expansion — follows only
`sbco:hasPart` / `sbco:locatedIn` / `sbco:hasPoint`. Literals such as `sbco:floor` and
`sbco:building` are metadata and never place anything; building the topology is the twin builder's
job. Equipment that names a Level only through `sbco:floor` is reported at import as the orphan reason
`floor_literal_only` (and by a seed-time warning) instead of being joined by name.

### Twin read paths (`OxiGraphDigitalTwinDatabase`)

Point and device metadata is only as complete as the SPARQL that asks for it, and `MapPoint` /
`MapDevice` turn an un-SELECTed predicate into a silent `null` rather than an error — that is
exactly how #294 and #298 happened. So the point projection is **one shared definition**
(`PointVars` + `PointOptionals`) composed by `BuildPointSelect` / `GetPoint` / `ListPointDetails`,
and the equipment attributes are one shared `DeviceAttrOptionals(...)` used by `ListDevices` /
`GetDevice` / `ListDeviceDetails` / the two point-detail paths. **Wire a new predicate there, not in
one query** — `OxiGraphDigitalTwinDatabaseTest` asserts by predicate that every read path requests
the full set.

**dtId は SPARQL の IRI 参照に入る（#444 / #446）。** `<{dtId}>` にはエスケープ機構が無いので、
`SparqlIriValidator.IsValidAbsoluteIri` を通らない値は**弾く**しかない。検証は二層:
`AuthorizedTwinView`（正本 — twin にも認可サービスにも触れる前に fail closed。単体取得は 404、
一覧は空配列で、拒否した ID と twin に無い ID を区別させない）と `OxiGraphDigitalTwinDatabase`
（多層防御 — `PointDetailController` / `DeviceDetailController` / `ResourceMetadataController` の
PATCH は認可層を通さず `IDigitalTwinDatabase` を直接呼ぶ）。読み取りは「無かった」ことにし、
`UpdateResourceMetadataAsync`（唯一の書き込み）だけは throw する。**空文字は「絞り込み無し」で
不正値ではない** — `ListFloors("")` などの非スコープ分岐は検証前に返る。ポイントの業務 ID は IRI
ではなく文字列リテラル照合（`EscapeStringLiteral`）なので対象外。

Room adjacency (`ListAdjacentSpaces`, #440) is the one read path deliberately *outside* those shared
projections — it is its own two-pattern query over `bos:adjacentZone`, uncached, and needs no `UNION`
because the symmetry is materialized at ingest (`OxiGraphIngestMaterializer`).

`sbco:deviceType` / `supplier` / `owner` / `site` are read from the `EquipmentExt` first and fall
back to one of its `PointExt` rows (an aggregating subquery, so the join stays 1:1): CSV-derived
twins repeat them on every point row because the point list is the import unit.

**Control range:** `bos:minValue` / `bos:maxValue` (ControlSchema) is the only authority for the
control-write range — `ControlValueValidator` validates against it. `sbco:minPresValue` /
`maxPresValue` are the BACnet raw span and are a **display-only fallback** in the UI. See
`docs/architecture/oss-control-safety.md` §2.5 and `resolve-control-range.ts`.

### Authorization Model

The `AuthorizationContext` (populated from the Keycloak JWT) carries `IsAdmin`, the user's role, and a list of permission strings. Permission strings follow the format `{resourceType}:{resourceId}:{actions}`. Resource IDs that are not group IDs are hashed (SHA-256 prefix) before storage. The `resourceId` is the node's **business id** (`sbco:id`, e.g. `R501`, `P-501-KWH`) — the id Group items, telemetry and the ancestor chain use — not the dtId (IRI) the hierarchy routes are addressed by; `AuthorizedTwinView` authorizes a dtId-addressed node by its business id (#504). A grant recorded against a dtId still matches directly (migration), but gets no ancestor/group resolution. **Assumption: `sbco:id` is unique per resource type across the whole twin** — authorization identifies a node by it, so two buildings each holding a room `sbco:id "501"` would share a `space:501` grant. The admin import preview reports per-type duplicates (`idCollisions`, including ones an append would create against the existing twin) and apply refuses them — `allowOrphans` does not waive it; the startup seed logs them as an ERROR but does not stop startup (#517). Keep ids globally unique (e.g. prefix with the building).

Authorization checks: controllers call `HttpContext.GetAuthorizationContext()` then either check `IsAdmin` directly or delegate to `IAuthorizationService.CanAccessAsync()`. **`group-manager` role (#506):** client-credentials only (a user token carrying it gets nothing) — an application service account that keeps Groups in sync — `CanManageGroups` opens `/api/v1/groups/**` (a group-manager only for the Groups it created, `ResourceGroup.CreatedBy`, ids under `gm-<hash(sub)>-`; audited), `ReadsWholeTwinStructure` opens the twin's structure reads in `AuthorizedTwinView` as names/ids only (not a single point, control history, telemetry, data health or any write); its `Permissions` are always empty. It is honoured only on a service-account token (Keycloak's `client_id` claim, or Azure AD `idtyp=app`) that carries a `sub`. **Client-credentials tokens are not admin by default (#667):** an `idtyp=app` token gets only the `building_os_role` / `permissions` it carries (no role → nothing); `CLIENT_CREDENTIALS_ROLE_POLICY=legacy-admin` restores the old admin default for migration. See `docs/operations/keycloak-permission-mapping.md`.

**Navigable ancestors (#548):** the hierarchy *lists* (`ListBuildings/Floors/Spaces/DevicesAsync`) also include the ancestors of every floor/space/device/point the user can read (`NavigableAncestorResolver`, batched via `IResourceHierarchyResolver.GetAncestorUnionAsync`, cached 30 s per user + permission set across requests), so a `space:R501`-only user can walk building → floor → room and pick the building on `/home` / `/health`. Listing an ancestor reveals only its name and position — a navigation-only entry is redacted to `dtId` / `id` / `name` (no owner, supplier, gateway, identifiers or tags): reading it (`GET /buildings/{id}`) stays Forbidden, and its other children stay hidden. A hash-only direct grant is placed through the id-mapping table; one with no mapping is skipped.

The `resourceType` values (`building`, `floor`, `space`, `device`, `point`) correspond to SBCO ontology classes (`sbco:Building`, `sbco:Level`, `sbco:Room`, `sbco:EquipmentExt`, `sbco:PointExt`); `bos:` is retained only for the `ControlSchema` extension. See `docs/architecture/standard-mapping.md` for the mapping between SBCO / `bos:` vocabulary and Brick / REC / IFC / DTDL standards.

## Technology Stack

| Layer | Technology |
|-------|-----------|
| Backend | .NET 10, ASP.NET Core |
| Workers | .NET 10, `BackgroundService` (ConnectorWorker) |
| Frontend | Next.js 16, React 19, TypeScript 5, Tailwind CSS 4 (web-client; `(admin)` workspace at `/admin`) |
| UI Components | Radix UI, Recharts, React Hook Form |
| Authentication | Keycloak (OIDC / JWT), `JwtBearerDefaults` in ASP.NET Core |
| Message Bus | NATS JetStream |
| Telemetry Lake | MinIO (Parquet files — warm + cold unified lake) |
| Relational DB | PostgreSQL 16 via EF Core (user/group/point_control_audit) |
| Digital Twin | OxiGraph (SPARQL / RDF) |
| Blob Storage | MinIO (S3-compatible) |
| Streaming API | gRPC-web (ConnectRPC) |
| Observability | OpenTelemetry → Prometheus + Grafana + Loki + Tempo |
| IaC | OpenTofu (Terraform), Helm, ArgoCD |
| CI/CD | GitHub Actions (test workflows are **manual-trigger only** — see note below) |
| IoT connectivity | MQTT (Mosquitto), Hono bridge, Azure IoT Hub (optional connector) |

> **CI is manual-trigger only (credit conservation):** the test/validation workflows
> (`oss-ci`, `integration-tests`, `helm-chart-install-test`, `parity-harness`,
> `demo-smoke`) run on `workflow_dispatch` only — they do **not** fire on push/PR. Run them from the
> Actions tab when needed. A few also carry a **low-frequency schedule** so unattended regressions are
> caught: `integration-tests` weekly and `demo-smoke` (#180, full `make demo` bring-up + smoke)
> monthly; scheduled failures file an issue. **Local verification is the primary gate** (`dotnet test`,
> `yarn test`/`typecheck`/`lint`, `yarn build`). The release/deploy chain (`harbor-push` →
> `argocd-image-update`) still runs on `main` merges.
>
> **`swagger.yaml` は自動生成されない（#354）。** `generate-swagger` ワークフローは「main への push で
> 再生成して自動コミット」する設計だったが、main へのマージ直後に必ず入る `argocd-image-update` の
> コミットと push が競合して常に失敗していたため削除した。代わりに `pr-check` の `.NET Build & Test`
> が **PR 時点で** 再生成し、差分があれば落とす。API を変えたら `./Tools/sync-type.bash` を実行し、
> `docs/schema/swagger.yaml` と `web-client/src/lib/infra/aspida-client/generated/` を一緒に
> コミットすること。**CI は両方を検査する**（#354 で swagger、#357 で aspida 生成物）。
> `generate_swagger.bash` 単体は aspida 側を更新しないため、これだけを実行して swagger.yaml だけを
> コミットすると aspida 側の検査が落ちる。`sync-type.bash` は `generate_swagger.bash` に委譲した
> うえで aspida も再生成するので、常にこちらを使うこと。

## Environment Variables

### API Server

| Variable | Description | Default |
|----------|-------------|---------|
| `NATS_URL` | NATS connection URL | `nats://localhost:4222` |
| `POSTGRES_CONNECTION_STRING` | PostgreSQL (user/group/authorization, shared OSS instance) | — |
| `KEYCLOAK_AUTHORITY` | Keycloak issuer URL | — |
| `KEYCLOAK_CLIENT_ID` | JWT audience | — |
| `KEYCLOAK_REALM` | Keycloak realm | — |
| `KEYCLOAK_ADMIN_CLIENT_ID` | Admin API client ID | — |
| `KEYCLOAK_ADMIN_CLIENT_SECRET` | Admin API client secret | — |
| `DISABLE_AUTH` | skip auth (local dev) | `false` |
| `CLIENT_CREDENTIALS_ROLE_POLICY` | #667: how a client-credentials token (`idtyp=app`) is authorized. `explicit` gives it only the `building_os_role` / `permissions` it carries (like a user token — no role → nothing, admin only with `building_os_role=admin`); `legacy-admin` restores the pre-#667 "every app token is admin unless `group-manager`" as a migration aid (WARNING at startup). Unknown values → `explicit`. Env-only (not in `/platform/settings`); shown in `/platform/config`. See `docs/operations/keycloak-permission-mapping.md`. | `explicit` |
| `CONTROL_SCHEMA_FAILURE_POLICY` | #481: `deny` refuses (400 + `reason`) a control write whose point ControlSchema cannot constrain the value (no schema / no or unknown `dataType` / unusable `enumLabels`); `allow` sends it unvalidated (fail-open). Either way counted in `building_os.control.schema_unresolved{reason,policy}`; effective value logged at startup. Under `deny` an OxiGraph outage also refuses control. See `docs/architecture/oss-control-safety.md` §2.5. | `allow` |
| `CONTROL_RESULT_TIMEOUT_SEC` | Online point-control result wait (`WaitForResult`) timeout in seconds; offline gateways already fail fast with 503 (#186), so this only bounds the "connected but slow" round-trip. | `10` |
| `WARM_STORE` | Warm-tier storage mode (#216): `parquet` reads the unified Parquet lake (MinIO) for warm+cold+aggregate so TimescaleDB is not required for telemetry; `timescale` opts back into the TimescaleDB warm/aggregate stores (+ MinIO cold reader). **Default `parquet`** (any value except `timescale` → parquet). | `parquet` |
| `MINIO_ENDPOINT` / `MINIO_ACCESS_KEY` / `MINIO_SECRET_KEY` | MinIO/S3 for the Parquet lake (read path). Required in parquet mode; the cold-tier reader in timescale mode. | — / `buildingos` / `buildingos123` |
| `PARQUET_LATEST_LOOKBACK_HOURS` | parquet mode: hours the latest-value fallback scans back from now (Hot KV stays primary). | `24` |
| `PARQUET_QUERY_MAX_FILES` | parquet mode: per-query object cap; over it → partial result (most-recent partitions) + warning, marked on `GET /api/v1/telemetries/query` by `X-Partial-Result: true` + `X-Covered-From` (#499). `0` = unlimited. | `0` |
| `HEALTH_INVENTORY_TTL_SEC` | #452 データ健全性: `GET /api/v1/telemetry/health` は 1 リクエストで建物 1 棟ぶんの Point 台帳を読むため、**認可前**の twin スナップショット (`PointDetailInventoryCache`) をこの秒数だけ保持して OxiGraph への全件 SPARQL 連打を防ぐ。キャッシュされるのは認可前データだけで、読み取り認可の絞り込みは `AuthorizedTwinView.ListPointDetailsAsync` がリクエストごとに必ず再適用する。`0` 以下・数値以外は既定値に落ちる。 | `60` |
| `HEALTH_EVALUATOR_ENABLED` | #455 永続ヘルスイベント: API Server 内の常駐評価器（`HealthEvaluatorHostedService`）。分類器（`GET /api/v1/telemetry/health` と同じ `PointHealthLedger`）を周期スキャンし、stale / missing / alarm / gateway_offline を `health_event` テーブルに raise / clear する。`false`/`0`/`no`/`off` のときだけ止まる。複数 replica で動かしても、open は subject × kind に 1 件の部分 unique index が収束させる（ロック無し）。**最終受信インデックスが Ready でない間はスキャンごと飛ばす**（Unknown を「解消」と読んで実イベントを消さないため）。gateway 切断中は配下 Point に stale/missing を出さず `gateway_offline` 1 件に集約し、配下の既存イベントは保持する。解消済みの保持日数は設定 `health.eventRetentionDays`（既定 90、`/platform/settings`）。メトリクス `building_os.health_events{action,kind}`。設計は ADR-0005 の「Phase 2b 設計」。 | `true` |
| `HEALTH_EVALUATOR_INTERVAL_SEC` | 評価スキャンの周期（秒）。非数値・0 以下は既定。 | `60` |
| `HEALTH_EVALUATOR_RAISE_AFTER_SCANS` / `HEALTH_EVALUATOR_CLEAR_AFTER_SCANS` | 条件が**連続**して成立 / 不成立になって初めて raise / clear するスキャン回数（ADR-0005 D3 の deadband）。カウンタはプロセス内。 | `2` / `3` |
| `PROMETHEUS_URL` | Prometheus query API for KPIs in the built-in simple-monitoring endpoint (`GET /api/v1/system/status`). Unset → KPIs degrade to null, Grafana not required. | — |
| `SYSTEM_STATUS_HEALTH_TARGETS` | Per-service up/down for `GET /api/v1/system/status` via `/health` fan-out (Prometheus-independent). Comma-separated `name=healthUrl`. Unset → only the API server is reported. | — |
| `OXIGRAPH_STARTUP_TIMEOUT_SEC` | #321: how long `OxiGraphSeedHostedService` waits for OxiGraph to start answering queries before failing startup. Applies when `OXIGRAPH_SEED_TTL_PATH` **or** `OXIGRAPH_DEVICE_TEMPLATE_PATH` is set — both paths query the store (the seed import + gateway-uniqueness check, and `DeviceTemplateValidator` respectively), and the wait runs once before whichever comes first. With neither set nothing is asked of the store and startup never blocks on it. OxiGraph's distroless image can carry no healthcheck, so Compose/K8s cannot express "wait until ready"; this retry is what actually covers the race. Raise it if the store legitimately takes longer to bind. Also honoured by the ConnectorWorker, which runs the same hosted service. | `60` |

> **Effective-config view (#147):** `GET /api/v1/system/config` (admin-only) returns the API server's effective configuration for a **read-only** allowlist (`ConfigAllowlist.ApiServer`); secrets report presence only (no value). IaC/ArgoCD stays the source of truth — this is observability, not editing. Wired into the web-client `(platform)` workspace at `/platform/config`.

> **App settings store (#148):** `GET/PUT/DELETE /api/v1/system/settings[/{key}]` (admin-only) is the **editable** counterpart for app/domain settings that do not conflict with GitOps (feature flags / thresholds). Only keys in `SettingsRegistry` are writable and values are type-validated; the override is persisted in the `system_config` table (PostgreSQL, EF Core) with provenance, and `DELETE` resets to the registry default. Wired into `(platform)` at `/platform/settings`.
| `OTEL_EXPORTER_OTLP_ENDPOINT` | OTLP endpoint (traces+metrics+logs → otel-collector). No-op when unset. | — |
| `OTEL_SERVICE_NAME` | OTLP `service.name` → Prometheus `job` label | `building-os-api` |
| `Logging__LogLevel__Default` | Min log level; per-category override via `Logging__LogLevel__<Category>` (e.g. `Logging__LogLevel__BuildingOs.ApiServer=Debug`) | `Information` |

> `LOG_LEVEL` is **deprecated** (no effect) — use `Logging__LogLevel__*` instead.

### ConnectorWorker

| Variable | Description |
|----------|-------------|
| `WORKER_ROLE` | Which capability group this process registers (#400) — it selects which of the rows below apply. `all`\|`ingest`\|`lake`\|`control`; unset/blank/`all` = every capability in one process (the OSS RI default, behaviour unchanged from before #400). `ingest` = gRPC GatewayIngress + MQTT/Hono ingress + the `raw.*` normalizers; `lake` = Parquet writer + compaction + retention (or `ColdExportWorker` in timescale mode); `control` = `NatsPointControlWorker` + its binding handlers. **Unknown values fail fast at startup** (unlike `WARM_STORE`, which folds anything but `timescale` into parquet) — a typo silently meaning "all" would start the twin seed and compactor on every replica of a split deployment. **Replicas:** `ingest` and `control` are horizontally scalable — for `ingest` with one caveat (#625/#626): a gRPC `StreamTelemetry` stream is long-lived and stays on the replica it connected to, so adding replicas raises the *aggregate* ceiling only across streams (and only at reconnect under a load balancer); a single high-rate gateway must open several streams, and its per-stream ceiling is set by `GRPC_INGRESS_PUBLISH_WINDOW` / `HOT_STORE_COALESCE_MS` (below) and the load generator or gateway client, not by replica count. #626 (provisional, one core-pinned host, `docs/reference/ingest-throughput-sweep.md` §10): aggregate ingest grows linearly with replicas **as long as JetStream's writes keep up** — with the NATS store on tmpfs 4 replicas took ~10k/s each; on that host's virtual disk the file-store `pwrite` latency capped the total at ~2 replicas' worth, and past that the single `lake` writer becomes the next ceiling (backlog in JetStream, no loss). Size NATS storage before adding ingest replicas; dedicated-host numbers are still pending. `lake` and `all` are deployed single-replica — **by preference, not because a second replica corrupts anything (#447)**. There is no leader lock and none is needed: `ParquetLakeWriterWorker` consumes a shared durable consumer, `LakeRetentionHostedService` PUTs an ILM rule derived from `LAKE_RETENTION_DAYS` alone under a fixed rule id (so concurrent applies converge on one rule), and `CompactionWorker` writes a *deterministic* compact key from a union of the hour's objects — two passes over the same listing produce the same content, and a pass whose planned sources were deleted underneath it (the one interleaving that would overwrite a complete object with a subset, in the limit an empty one) abandons the target and re-plans next cycle, counted as `building_os.compaction.skipped`. `all` additionally runs `OxiGraphSeedHostedService`, whose clear-and-rebuild is one transactional SPARQL UPDATE, so a concurrent seed of the same file converges too and never exposes a half-cleared twin (two replicas pointed at *different* seed files would overwrite each other — a misconfiguration, not a race). What a second `lake`/`all` replica actually buys is nothing: it re-reads and re-writes the same building-hours and throws one result away, so a steady non-zero `compaction.skipped` is the signal that someone scaled a role that does not benefit from it (#401 found no throughput win from splitting either). `docker-compose.roles.yaml` is the worked split example. **Readiness (#399):** `/health/ready` reports on the dependencies the selected capability set actually needs — NATS always, the twin (OxiGraph) when the role runs the twin client (`all`/`ingest`/`control`), the object store (MinIO/S3) when the role runs the lake (`all`/`lake`, and only in a mode that has one). Only a dependency whose loss stops the role's *only* job **gates** readiness (Unhealthy → 503): NATS everywhere, and the object store on `lake`. Everything else **signals** (Degraded → 200, so a plain `curl -sf` still passes): the object store on `all` (that process is also ingest+control), and the twin on every role — ingest/control read the twin through TTL caches (`PointMetadataCache` serves stale-while-revalidate) and keep working across an OxiGraph blip, so a 503 would evict every ingest replica at once for a degradation the caches already absorb. **A Degraded worker still reads as `up` in `GET /api/v1/system/status`** (the fan-out collapses any 2xx to up) — read the `oxigraph` / `minio` rows next to it, or the worker's `/health/ready` body. |
| `NATS_URL` | NATS connection URL |
| `WARM_STORE` | Warm-tier storage mode (#216). **Default `parquet`** (any value except `timescale`): the `ParquetLakeWriterWorker` persists `building-os.validated.telemetry` straight to the Parquet lake (MinIO) and the TimescaleDB `ColdExportWorker` is disabled (mutually exclusive). `timescale` restores the cold-export path (+ Python `telemetry-consumer`). Parquet mode requires `MINIO_ENDPOINT` (fail-fast if unset). |
| `PARQUET_FLUSH_INTERVAL` | parquet mode: writer flush cadence in **minutes** (also the idle wake-up). AckWait floor is derived from it. | 
| `PARQUET_FLUSH_MAX_ROWS` | parquet mode: flush when this many rows have buffered (default `50000`). |
| `PARQUET_STREAM_MAX_BYTES` | parquet mode: optional `BUILDING_OS_VALIDATED` stream MaxBytes cap (0 = unbounded). MaxAge is set to 24h. |
| `LAKE_COMPACTION_INTERVAL` | parquet mode: `CompactionWorker` scan cadence in **minutes** (default `15`). Merges per-flush `part-*.parquet` into one `compact-*.parquet` per settled building-hour. |
| `LAKE_COMPACTION_SETTLE_MINUTES` | parquet mode: grace after an hour ends before it is compacted (default `30`). |
| `LAKE_COMPACTION_MIN_PARTS` | parquet mode: minimum parts in a settled hour before compaction (default `2`, min `2`). |
| `LAKE_RETENTION_DAYS` | parquet mode: applies an S3/MinIO ILM rule expiring lake objects after N days (the `drop_chunks` replacement). Unset/`0` → unlimited, and a restart with `0` removes a rule a previous value applied. **Compose defaults to `0`: retention is the operator's choice** — set it per `docs/operations/oss-lake-retention-runbook.md` (back up first: objects older than N days become due at once). Needs RustFS ≥ 1.0.1 (#492; compose pins 1.0.7) — 1.0.0 returns a malformed `x-amz-expiration` on a bucket with any rule. `RustFsLifecycleTest` / `RustFsLifecycleExpiryTest` pin the header and the actual deletion. |
| `OTEL_EXPORTER_OTLP_ENDPOINT` | OTLP endpoint (traces+metrics+logs → otel-collector). No-op when unset. |
| `OTEL_SERVICE_NAME` | OTLP `service.name` → Prometheus `job` label (default: `building-os-connector-worker`) |
| `Logging__LogLevel__Default` | Min log level; per-category override via `Logging__LogLevel__<Category>` (default: `Information`) |
| `HEALTH_PORT` | Internal HTTP/1.1 health surface port (default `8081`). Always on (the worker is always a WebApplication): `/health/live` (liveness = process serves HTTP, no checks), `/health/ready` + `/health` (readiness, **role-dependent since #399** — see the `WORKER_ROLE` row). Consumed by the system-status fan-out (#144) and orchestrator/compose probes. Does **not** open the external gRPC ingest surface. |
| `GRPC_INGRESS_PORT` | Enables the gRPC GatewayIngress telemetry ingest on a Kestrel h2c listener (separate from `HEALTH_PORT`). **Unset → no gRPC listener** (health-only). The canonical ingest path; set in deployed/Helm, unset in OSS/local/CI. |
| `GRPC_INGRESS_REQUIRE_GATEWAY_IDENTITY` | #296 identity binding: truthy (`true`/`1`/`yes`/`on`) rejects any ingress frame whose `gateway_id` does not match the mTLS-ingress trusted header (a duplicate/ambiguous trusted header also fails closed); the effective state is logged at startup. (skip + metric `result=identity_mismatch`/`identity_missing`). **Default off** (frame `gateway_id` trusted as provenance, twin ownership still checked) so local/CI without trusted-header injection keep working; set `true` in production behind an mTLS ingress. Only used when `GRPC_INGRESS_PORT` is set. |
| `GRPC_INGRESS_GATEWAY_ID_HEADER` | Trusted header carrying the ingress-verified gateway id for the binding above (default `X-Gateway-Id`, matches the #224 pointlist resolver). `X-Forwarded-Tls-Client-Cert-Info` instead reads the client certificate CN straight from Traefik's `passTLSClientCert` (`info.subject.commonName` only; any other shape fails closed). The route must be reachable only via the mTLS ingress and the header stripped on every untrusted path. |
| `GRPC_INGRESS_REQUIRE_HIERARCHY` | #292 hierarchy policy: truthy (`true`/`1`/`yes`/`on`) rejects any ingress frame whose point the twin does not place under a building/device (skip + metric `result=no_building_path`/`no_device_link`); the effective state is logged at startup. **"Under a building" means the same thing here as in the #291 import-time orphan check: reachable from the owning `EquipmentExt` by topology — `locatedIn`→`Room`→`Level`→`Building` *or* `locatedIn`→`Level`→`Building`, either counts. The `sbco:floor` literal places nothing (metadata, not a relationship).** It is deliberately *not* the denormalized `sbco:building` literal on the point: nothing joins that string, so it can be absent from a point a building contains (a Room-less twin, which is valid here) and present on a point no building contains. The telemetry `building` field (= the Parquet lake partition key) is the `sbco:id` of the Building this same traversal reaches (#527); the literal is only its fallback for a point the topology does not place, and a placed point whose literal disagrees is counted in a load-time warning. Reachability is resolved in the same bulk metadata load that backs the TTL cache (`IPointMetadataCache`), so the check costs no extra query on the hot path. **Default off** — a twin is routinely seeded before its hierarchy is complete (#118) and strict-by-default would drop every unplaced point; turn it on once the twin is fully modelled. Only used when `GRPC_INGRESS_PORT` is set. |
| `GRPC_INGRESS_PUBLISH_WINDOW` | #625 slice B: how many JetStream publish-acks one gRPC ingress stream may have in flight. `GatewayIngressService` issues frame *i+1*'s publish without waiting for frame *i*'s ack, up to this many outstanding; past it the stream read blocks (backpressure, memory bounded by window × 16 KiB record limit). `accepted` still counts **only acked frames** (#187 unchanged — only *where* the wait happens moved). `1` restores the pre-#625 serial loop (≈1.5k frame/s per stream). Trade-off: on a stream drop up to *window* frames may be persisted but unacknowledged to the gateway (previously at most 1), which is safe to re-send: the gRPC telemetry `id` is `{pointId}.{frame timestamp in unix µs}` (it was receive-time ms, which collapsed distinct readings of one point received in the same millisecond), so a re-sent frame with its original timestamp collapses under the lake's id de-dup instead of duplicating (`docs/guides/gateway-onboarding-checklist.md`). Non-numeric / < 1 → default. Only used when `GRPC_INGRESS_PORT` is set. Default `128`. |
| `GRPC_INGRESS_MISSING_VALUE_POLICY` | #663: what the gRPC ingress does with a `TelemetryFrame` whose `value` oneof is unset. `skip` (default) drops it as a missing reading, counted as `building_os.ingress.messages{result=no_value}` and not in `accepted` — publishing 0.0 made a missing reading indistinguishable from a real 0 (a room temperature of "0 ℃"); the absence of a row is what data health reads as missing. `zero` restores the pre-#663 numeric 0.0, for a legacy pre-oneof (#152) gateway whose 0.0 reading proto3 left off the wire. Unknown values → `skip`; the effective value is logged at startup. Current gateways set the oneof for every reading, 0.0 included. Only used when `GRPC_INGRESS_PORT` is set. |
| `HOT_STORE_COALESCE_MS` | #625 slice A: the Hot KV (`telemetry-latest`) put is no longer awaited per frame. `CoalescingHotTelemetryStore` (decorating `NatsKvLatestStore` for **both** validated-telemetry producers — the connectors' `NatsKvPublisher` and the gRPC ingress bus) keeps the newest value per point (by `datetime`) in a table and flushes it every this many ms with bounded concurrency (32). Failures stay per point and are counted under the producer's `source` in `building_os.telemetry.hot_write_failures`; the remainder is flushed at shutdown. The latest value therefore lags by up to this interval (`building_os.hot_store.coalesce_flush_latency`), which the stale thresholds (seconds–minutes) do not notice. `0` = the previous synchronous put. Default `100`. |
| `HOT_STORE_COALESCE_MAX_POINTS` | #625 slice A: pending points that trigger a flush before the interval elapses (`building_os.hot_store.coalesced_points` records the points per flush). Non-numeric / ≤ 0 → default. Default `5000`. |
| `OXIGRAPH_ENDPOINT` | Digital twin (OxiGraph) SPARQL base URL. **Required by the gRPC GatewayIngress path** — `IPointMetadataCache` resolves `point_id` → building/device/name/gatewayId. Default `http://localhost:7878` (wrong inside a container; the OSS compose sets the service DNS). |
| `GRPC_KEEPALIVE_PING_DELAY_SEC` | HTTP/2 keepalive ping delay for the ingress listener; must be > 0, else default `20`. Only used when `GRPC_INGRESS_PORT` is set. |
| `GRPC_KEEPALIVE_PING_TIMEOUT_SEC` | HTTP/2 keepalive ping ack timeout before closing; must be > 0, else default `10`. Only used when `GRPC_INGRESS_PORT` is set. |
| `ENABLE_SIM_CONTROL` | register only the simulated device-control handler (OSS/local; skips the Kandt IoT Hub handler) |
| `IOT_HUB_CONNECTION_STRING` | Azure IoT Hub (Kandt gateway control) |
| `IOT_EDGE_MODULE_ID` | IoT Edge module ID |
| `MQTT_HOST` | Mosquitto host (enables MqttIngressWorker when set) |
| `MQTT_PORT` | MQTT port (default: 1883) |
| `MQTT_USERNAME` / `MQTT_PASSWORD` | MQTT credentials |
| `MQTT_TOPIC_FILTER` | MQTT subscribe filter (default: `telemetry/#`) |
| `HONO_AMQP_HOST` | Hono AMQP Northbound host (enables AmqpIngressWorker + HonoConnectorWorker) |
| `HONO_AMQP_PORT` | AMQP port (default: 5672, TLS: 5671) |
| `HONO_AMQP_TLS` | `true` → TLS (`amqps`); default plaintext (`amqp`). Set `true` for a TLS Northbound on 5671 |
| `HONO_AMQP_TENANT` | Hono tenant ID (default: `building-os`) |
| `HONO_AMQP_USER` / `HONO_AMQP_PASSWORD` | SASL Plain credentials for AMQP connection |

### GatewayBridge

| Variable | Description | Default |
|----------|-------------|---------|
| `NATS_URL` | NATS connection URL | `nats://localhost:4222` |
| `GRPC_PORT` | gRPC (HTTP/2 h2c) listen port; TLS/mTLS terminates at the ingress (Traefik/Envoy) | `8080` |
| `GRPC_KEEPALIVE_PING_DELAY_SEC` | HTTP/2 keepalive ping delay; must be > 0, else default | `20` |
| `GRPC_KEEPALIVE_PING_TIMEOUT_SEC` | HTTP/2 keepalive ping ack timeout before closing the connection; must be > 0, else default | `10` |
| `GRPC_EGRESS_REQUIRE_GATEWAY_IDENTITY` | Egress counterpart of `GRPC_INGRESS_REQUIRE_GATEWAY_IDENTITY`: truthy refuses (`PERMISSION_DENIED`, before superseding the live stream) a `Hello` whose `gateway_id` does not match the mTLS-ingress trusted header. Effective state logged at startup. Set `true` in production behind an mTLS ingress. | off |
| `GRPC_EGRESS_GATEWAY_ID_HEADER` | Trusted header for the binding above; same formats as `GRPC_INGRESS_GATEWAY_ID_HEADER` (`TrustedGatewayIdentity`). | `X-Gateway-Id` |
| `GATEWAY_HEARTBEAT_INTERVAL_SEC` | #230/ADR-0004: how often a live egress stream refreshes its per-gateway connection heartbeat in the shared NATS KV bucket `gateway-connection` (the ApiServer reads it for true connected/disconnected). Must be > 0, else default. | `10` |
| `GATEWAY_HEARTBEAT_TTL_SEC` | #230/ADR-0004: bucket-level `MaxAge` TTL for the heartbeat — a crashed replica's entry expires after this, flipping the gateway to disconnected. **Must match the ApiServer's reader** (both default to `NatsKvGatewayConnectionStore.DefaultTtlSeconds`; override in lockstep). Should be ≥ 2–3× the interval. | `30` |
| `OTEL_EXPORTER_OTLP_ENDPOINT` | OTLP endpoint (traces+metrics+logs). No-op when unset. | — |
| `OTEL_SERVICE_NAME` | OTLP `service.name` | `building-os-gateway-bridge` |

> **Gateway connection registry** (`IGatewayConnectionRegistry`, both ApiServer + ConnectorWorker via
> the shared `GatewayConnectionRegistryFactory`). Binding per gateway: `GatewayConnectionTypes:Default`
> / `GatewayConnectionTypes:Map:{gatewayId}` (env: `GatewayConnectionTypes__Default` /
> `GatewayConnectionTypes__Map__<gatewayId>`) → `hono` / `kandt` / `bacnet-sim`; default `hono`
> preserves prior behaviour (the ConnectorWorker falls back to `simulated` when
> `ENABLE_SIM_CONTROL=true` and no default is set, matching its only registered handler). Per-gateway connection settings: `Gateways:{gatewayId}:Settings:{key}`
> (env: `Gateways__<gatewayId>__Settings__<key>`), e.g. `host` / `port` / `tenant` / `user` /
> `password` / `tls` for Hono, `iotHubConnectionString` / `moduleId` for Kandt. Per-gateway settings
> are **merged on top of** the binding's defaults (synthesised from the existing single-instance env
> `HONO_AMQP_*` / `IOT_HUB_*`), so a partial override (e.g. only `host`) inherits the rest and
> single-gateway deployments keep working unchanged. Gateway-id and settings-key lookups are
> case-insensitive. The reserved `credentialsRef` (external secret-store resolution) is out of scope
> for this slice.

## Agent skills

### Issue tracker

Issues and PRDs are tracked in GitHub Issues for `gutp-bim/gutp-building-os-ri`. See `docs/agents/issue-tracker.md`.

### Triage labels

Use the repository's canonical triage labels. See `docs/agents/triage-labels.md`.

### Domain docs

This is a single-context repository. Read the root domain documentation and relevant ADRs. See `docs/agents/domain.md`.

## Environment Requirements

- .NET SDK 10.0+ (`DotNet/global.json` pins 10.0.100, `rollForward: latestFeature`)
- Node.js 22.22.2+ (or 24.15.0+) minimum (`web-client/.node-version` + `package.json` `engines`; Node 20 is EOL and `@testing-library/jest-dom` 7 requires 22, #407; jsdom 30.1.3 requires `^22.22.2 || ^24.15.0`, #618); CI and the web Docker image run 22.x
- Docker Desktop (for local development)
- Buf CLI (for proto → TypeScript generation)
