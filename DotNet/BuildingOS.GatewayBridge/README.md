# BuildingOS.GatewayBridge

gRPC ⇄ NATS **egress** bridge for the external (building-edge) BOWS connector: a stateless device-control
plane hosting the `GatewayEgress` service. Telemetry **ingress** (`GatewayIngress`) is hosted by
BuildingOS.ConnectorWorker alongside the MQTT/AMQP ingress workers (gated on `GRPC_INGRESS_PORT`) — see
`docs/architecture/gateway-bridge-ingress-egress-split.md`. Background: `docs/project/oss-egress-gateway-bridge-plan.md` §3.

## Scaling & replica routing (stateless)

The bridge holds **no persistent state** of its own. A replica only subscribes to the NATS per-gateway subject
`building-os.control.request.gw.{gatewayId}` for the gateways whose egress stream it currently holds.
Because routing to the holding replica is done by NATS (per-gateway subject fan-in), the gRPC L7 LB
may place a BOWS connection on any replica — a command published to a gateway's subject always reaches
the replica holding that gateway's stream.

Failover: if a replica dies, its subscriptions vanish with it; BOWS reconnects (to any replica) and
that replica re-subscribes. There is nothing to drain or migrate — the durable spine is NATS.

## Results are accepted only from the gateway that got the command

The `control_id` of a `ControlResult` is chosen by the peer, so the bridge records which gateway each command was sent
to and drops (with a warning) a result from any other gateway, for an unknown command, or more than an hour after the
command. The record is kept in memory and in the NATS KV bucket `control-owner`, so a gateway that reconnects to
another replica can still report. If JetStream is unavailable, commands and results on the same replica keep working;
only results reported through another replica are dropped (the caller sees the result timeout).

## Multi-connection policy: supersede (last-writer-wins)

A gateway may reconnect while its previous stream is still half-open (a dead TCP the server hasn't
noticed yet). Rather than reject the new `Hello` with `AlreadyExists` — which would lock the gateway
out until keepalive timed the old stream out or the pod restarted — the bridge **supersedes**: the new
connection is always accepted and the previous connection for the same `gateway_id` on that replica is
cancelled and torn down (`GatewayConnectionRegistry.Register` signals the old `GatewayConnection`'s
`SupersededToken`). Exactly one active egress stream per gateway per replica is preserved, so control
commands are never fanned out to a stale duplicate (no double-write on the control plane). The old
stream logs `disconnected (egress) — superseded by a newer connection`. Registry teardown is
epoch-guarded so the superseded stream's late cleanup cannot evict the newer connection.

> Cross-replica, at most one replica holds a gateway at a time via NATS subject fan-in; supersede
> resolves the **same-replica** reconnect race. Operators must still run one process per `gateway_id`
> (two live processes sharing an id would supersede each other in a loop).

## Connection health

| Concern | Where | Mechanism |
|---|---|---|
| Detect dead BOWS connections fast | **bridge (server)** | HTTP/2 keepalive pings (Kestrel `Http2.KeepAlivePingDelay`/`KeepAlivePingTimeout`). A dead connection is closed and its per-gateway subscription torn down. |
| Even connection distribution / avoid thundering herd | **BOWS (client)** | periodic reconnect with **jitter** (long-lived streams are recycled at randomized intervals so they rebalance across replicas). |

## Environment variables

| Variable | Description | Default |
|----------|-------------|---------|
| `NATS_URL` | NATS connection URL | `nats://localhost:4222` |
| `GRPC_PORT` | gRPC (HTTP/2 h2c) listen port; TLS/mTLS terminates at Envoy (see #161) | `8080` |
| `GRPC_KEEPALIVE_PING_DELAY_SEC` | HTTP/2 keepalive ping delay (idle before a ping); must be > 0, else default | `20` |
| `GRPC_KEEPALIVE_PING_TIMEOUT_SEC` | HTTP/2 keepalive ping ack timeout before closing the connection; must be > 0, else default | `10` |
| `GRPC_EGRESS_REQUIRE_GATEWAY_IDENTITY` | Refuse a `Hello` (`PERMISSION_DENIED`) whose `gateway_id` differs from the identity the mTLS ingress verified. Set `true` in production: otherwise any certified gateway can supersede another one and receive its commands. Behind Traefik also set the header below, or the check trusts a client-sent `X-Gateway-Id`. Logged at startup | `false` |
| `GRPC_EGRESS_GATEWAY_ID_HEADER` | Trusted header with that identity. `X-Forwarded-Tls-Client-Cert-Info` reads the CN from Traefik's `passTLSClientCert`; any other name holds the id itself | `X-Gateway-Id` |
| `OTEL_EXPORTER_OTLP_ENDPOINT` | OTLP endpoint (traces+metrics+logs). No-op when unset. | — |
| `OTEL_SERVICE_NAME` | OTLP `service.name` | `building-os-gateway-bridge` |

> BOWS reconnect + jitter is a **client-side** responsibility (the bbc-sim BOWS connector); the bridge
> cannot force it. Recommended: recycle each gateway stream every N minutes ± random jitter.
