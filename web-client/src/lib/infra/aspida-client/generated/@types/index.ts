/* eslint-disable */
export type AccessibleResourcesResponse = {
  userId?: string | undefined;
  role?: string | undefined;
  isAdmin?: boolean | undefined;
  resourceType?: string | undefined;
  action?: string | undefined;
  accessibleResourceIds?: string[] | undefined;
  /** `idFormat=original` のときだけ: 元 ID が分からない権限のハッシュ。既定では null（#504）。 */
  unresolvedResourceIds?: string[] | null | undefined;
}

/** API レスポンス DTO。監査ドメイン型をそのまま露出せず、result 文字列化して返す。 */
export type AdminAuditResponse = {
  id?: string | undefined;
  subjectType?: string | undefined;
  action?: string | undefined;
  targetId?: string | null | undefined;
  actorSub?: string | undefined;
  actorName?: string | null | undefined;
  result?: string | undefined;
  detail?: string | null | undefined;
  createdAt?: string | undefined;
}

export type AlarmBound = 'AlarmHigh' | 'AlarmLow' | 'WarnHigh' | 'WarnLow'

export type AlarmStatus = 'Normal' | 'Warn' | 'Critical' | 'Unknown' | 'Suppressed'

export type AssistantChatRequest = {
  messages?: ChatMessage[] | undefined;
  context?: AssistantHelpContext | undefined;
}

export type AssistantContextTerm = {
  term?: string | undefined;
  definition?: string | undefined;
}

export type AssistantControllerAssistantChatResponse = {
  reply?: string | undefined;
}

export type AssistantHelpContext = {
  title?: string | null | undefined;
  body?: string[] | undefined;
  terms?: AssistantContextTerm[] | undefined;
}

export type BacnetClockNative = {
  gatewayId?: string | undefined;
  connectorId?: string | undefined;
  deviceInstance?: number | undefined;
  objectType?: string | undefined;
  objectInstance?: number | undefined;
  property?: string | undefined;
  unit?: string | undefined;
  protocol?: string | undefined;
}

/** Request body for `POST /api/v1/telemetries/query/batch-latest` (#182). */
export type BatchLatestRequest = {
  pointIds?: string[] | undefined;
}

/** Request body for `POST /api/v1/telemetries/query/batch` (#510). */
export type BatchQueryRequest = {
  /** Points to read; duplicates and blanks are ignored. At most 500. */
  pointIds?: string[] | undefined;
  /** Range start (inclusive). Required. */
  start?: string | null | undefined;
  /** Range end. Required, and not before Start. */
  end?: string | null | undefined;
  granularity?: TelemetryGranularity | undefined;
}

export type Building = {
  dtId: string;
  id: string;
  name: string;

  identifiers?: {
    [key: string]: string;
  } | undefined;

  customTags?: {
    [key: string]: boolean;
  } | undefined;
}

export type ChatMessage = {
  role?: string | undefined;
  content?: string | undefined;
}

export type ConfigEntry = {
  key?: string | undefined;
  isSecret?: boolean | undefined;
  isSet?: boolean | undefined;
  value?: string | null | undefined;
}

export type ControlSchema = {
  dataType?: string | undefined;
  enumLabels?: string | null | undefined;
  minValue?: number | null | undefined;
  maxValue?: number | null | undefined;
}

export type ControlSchemaDto = {
  dataType?: string | null | undefined;
  minValue?: string | null | undefined;
  maxValue?: string | null | undefined;
  enumLabels?: string | null | undefined;
}

export type Device = {
  dtId: string;
  id: string;
  name: string;
  buildingName?: string | null | undefined;
  owner?: string | null | undefined;
  site?: string | null | undefined;
  supplier?: string | null | undefined;
  gatewayId?: string | null | undefined;
  deviceType?: string | null | undefined;

  identifiers?: {
    [key: string]: string;
  } | undefined;

  customTags?: {
    [key: string]: boolean;
  } | undefined;
}

export type DeviceDetail = {
  device: Device;
  floor?: Floor | undefined;
  space?: Space | undefined;
}

export type DeviceRefDto = {
  dtId?: string | null | undefined;
  id?: string | null | undefined;
  name?: string | null | undefined;
}

export type EffectiveConfig = {
  entries?: ConfigEntry[] | undefined;
}

export type EquipmentClockBinding = {
  equipmentId?: string | undefined;
  clockId?: string | undefined;
}

export type FacetValueCount = {
  value: string;
  count?: number | undefined;
}

export type Floor = {
  dtId: string;
  id: string;
  name: string;

  identifiers?: {
    [key: string]: string;
  } | undefined;

  customTags?: {
    [key: string]: boolean;
  } | undefined;
}

export type FreshnessStatus = 'Fresh' | 'Stale' | 'Missing' | 'Unknown' | 'NotMonitored'

/**
 * Admin view of one gateway: binding + masked settings + pointlist sync status (#323), a derived
 * BuildingOs.ApiServer.Controllers.GatewayAdminView.LastTelemetryAt last-seen signal (#181 Phase 2), the live egress
 * BuildingOs.ApiServer.Controllers.GatewayAdminView.Connected state (#230 Phase 2②), and the pointlist BuildingOs.ApiServer.Controllers.GatewayAdminView.PointlistSynced state
 * (#230 Phase 2b). `LastTelemetryAt` is the most recent telemetry timestamp across the gateway's
 * points (ISO-8601), or `null` when none have reported — it is the ingress last-seen, distinct
 * from `Connected`. `Connected` is the cross-replica egress heartbeat (ADR-0004): `true`
 * when a bridge replica is holding a live egress stream for this gateway right now, `false` when
 * none is observed (TTL-expired/absent), `null` when the heartbeat could not be read at all
 * (#463 — 不明; distinct from 未接続, and deliberately the same tri-state shape as
 * BuildingOs.ApiServer.Controllers.GatewayAdminView.PointlistSynced below). `PointlistSynced` compares the ETag the gateway reports
 * as applied against the twin-authoritative BuildingOs.ApiServer.Controllers.GatewayAdminView.Revision: `true` = in sync, `false`
 * = drifted (a resync is warranted), `null` = the gateway has not reported one (unknown — e.g. not
 * connected, or a gateway build that predates the report).
 */
export type GatewayAdminView = {
  gatewayId?: string | undefined;
  bindingType?: string | undefined;

  settings?: {
    [key: string]: string;
  } | undefined;

  pointCount?: number | undefined;
  revision?: string | undefined;
  certTrustAnchor?: string | undefined;
  lastTelemetryAt?: string | null | undefined;
  connected?: boolean | null | undefined;
  pointlistSynced?: boolean | null | undefined;
}

export type GatewayClockSource = {
  clockId?: string | undefined;
  clockDomain?: string | undefined;
  unit?: string | undefined;
  readOnly?: boolean | undefined;
  acquisitionMode?: string | undefined;
  native?: BacnetClockNative | undefined;
}

export type GatewayCollision = {
  gatewayId?: string | undefined;
  buildingCount?: number | undefined;
}

/** The opt-in static clock contract. The legacy pointlist endpoint is unchanged. */
export type GatewayConfigurationResponse = {
  schemaVersion?: string | undefined;
  gatewayId: string;
  revision?: string | undefined;
  generatedAt?: string | undefined;
  points: GatewayPointDto[];
  clockSources: GatewayClockSource[];
  clockBindings: EquipmentClockBinding[];
}

export type GatewayPointDto = {
  pointId?: string | undefined;
  localId?: string | null | undefined;
  protocol?: string | null | undefined;
  native?: NativeAddressingDto | undefined;
  unit?: string | null | undefined;
  writable?: boolean | null | undefined;
  controlSchema?: ControlSchemaDto | undefined;
  device?: DeviceRefDto | undefined;
  /**
   * #600: pointId of the point this one releases (relinquishes), or null for an ordinary point.
   * A write of 1 to a release point withdraws the gateway's write on the target point. Additive —
   * clients that ignore it keep treating the point as an ordinary enum point.
   */
  releaseOf?: string | null | undefined;
}

/** Gateway point-list export response (#224). BuildingOs.ApiServer.GatewayProvisioning.GatewayPointListResponse.Revision equals the ETag. */
export type GatewayPointListResponse = {
  gatewayId?: string | undefined;
  revision?: string | undefined;
  generatedAt?: string | undefined;
  points?: GatewayPointDto[] | undefined;
}

export type GroupsControllerAddResourceRequest = {
  resourceType?: string | undefined;
  resourceId?: string | undefined;
}

export type GroupsControllerBulkAddResourceRequest = {
  items?: GroupsControllerAddResourceRequest[] | undefined;
}

export type GroupsControllerBulkAddResourceResponse = {
  added?: GroupsControllerResourceItemResponse[] | undefined;
  failed?: string[] | undefined;
}

export type GroupsControllerCreateGroupRequest = {
  id?: string | undefined;
  name?: string | undefined;
  description?: string | null | undefined;
}

export type GroupsControllerGroupDetailResponse = {
  id?: string | undefined;
  name?: string | undefined;
  description?: string | null | undefined;
  /** Subject that created the Group (#506); null for Groups created before it was recorded. */
  createdBy?: string | null | undefined;
  createdAt?: string | undefined;
  updatedAt?: string | undefined;
  resourceItems?: GroupsControllerResourceItemResponse[] | undefined;
}

export type GroupsControllerGroupResponse = {
  id?: string | undefined;
  name?: string | undefined;
  description?: string | null | undefined;
  /** Subject that created the Group (#506); null for Groups created before it was recorded. */
  createdBy?: string | null | undefined;
  createdAt?: string | undefined;
  updatedAt?: string | undefined;
}

export type GroupsControllerResourceItemResponse = {
  id?: string | undefined;
  resourceType?: string | undefined;
  resourceId?: string | undefined;
  createdAt?: string | undefined;
}

export type GroupsControllerUpdateGroupRequest = {
  name?: string | null | undefined;
  description?: string | null | undefined;
}

/**
 * 発生時のスナップショット。どの欄が入るかは種別による（stale: 経過秒・閾値・最終受信 / missing: 理由・閾値 /
 * alarm: 値・破られた境界 / gateway_offline: 配下の Point 数）。該当しない欄は null。
 */
export type HealthEventDetail = {
  /** stale: 最終受信からの経過秒 */
  ageSeconds?: number | null | undefined;
  /** stale / missing: 鮮度切れの判定閾値（秒） */
  thresholdSeconds?: number | null | undefined;
  /** stale: 最終受信の時刻 */
  lastSeen?: string | null | undefined;
  /** missing: 欠測の理由（NeverReceived / GatewayDisconnected / Unknown） */
  reason?: string | null | undefined;
  /** alarm: 発生時の値（工学単位） */
  value?: number | null | undefined;
  /** alarm: 破られた境界（AlarmHigh / AlarmLow / WarnHigh / WarnLow） */
  violated?: string | null | undefined;
  /** gateway_offline: 配下の Point 数 */
  pointCount?: number | null | undefined;
}

/** ヘルスイベント一覧の応答。`Total` はページング前の該当件数。 */
export type HealthEventListResponse = {
  items?: HealthEventResponse[] | undefined;
  total?: number | undefined;
  limit?: number | undefined;
  offset?: number | undefined;
}

/** ヘルスイベント 1 件（#455）。lifecycle（`ClearedAt`）と確認応答（`AcknowledgedAt`）は独立した軸。 */
export type HealthEventResponse = {
  /** イベント ID */
  id?: string | undefined;
  /** point | gateway */
  subjectType?: string | undefined;
  /** pointId または gatewayId */
  subjectId?: string | undefined;
  /** Point の名前（Gateway は ID と同じ。台帳から引けなければ null） */
  subjectName?: string | null | undefined;
  /** 所属建物の名前（引けなければ null） */
  buildingName?: string | null | undefined;
  /** stale | missing | alarm | gateway_offline */
  kind?: string | undefined;
  /** warn | critical */
  severity?: string | undefined;
  /** 発生時刻（UTC） */
  raisedAt?: string | undefined;
  /** 解消時刻（UTC）。null の間は open */
  clearedAt?: string | null | undefined;
  /** 解消の理由。条件が解消した通常の clear は null、監視対象外になった Point は `not_monitored`（#635） */
  clearReason?: string | null | undefined;
  /** 未解消か */
  isOpen?: boolean | undefined;
  /** 確認応答の時刻（UTC）。未確認なら null。解消後の確認応答もありうる */
  acknowledgedAt?: string | null | undefined;
  /** 確認した人の表示名（無ければ sub） */
  acknowledgedBy?: string | null | undefined;
  detail?: HealthEventDetail | undefined;
}

export type HealthStatus = 'Critical' | 'Warn' | 'Missing' | 'Stale' | 'Unknown' | 'Fresh' | 'NotMonitored'

export type IngressRejectionCount = {
  reason?: string | undefined;
  count?: number | undefined;
}

export type IngressRejectionStats = {
  rejections?: IngressRejectionCount[] | undefined;
  metricsAvailable?: boolean | undefined;
}

export type KpiBreakdownItem = {
  label?: string | undefined;
  value?: number | undefined;
}

/**
 * One point's latest sample; `Datetime`/`Value` are null when it has no data (#182).
 * 
 * `Value` is the union-typed reading (#344) — a number, string, or boolean — described in the
 * OpenAPI document as `oneOf` by `TelemetryValueSchemaFilter`. `State` carries the
 * reading's non-numeric half, and `ValueType` describes `Value`; the legacy
 * `ValueText`/`ValueBool` pair left the wire in #359. Kept in step with
 * BuildingOs.ApiServer.Telemetry.TelemetryReading, whose docs carry the full rationale
 * — the client's value decoder is satisfied structurally by both, so a divergence here surfaces only
 * as a type error in the generated client.
 * Response-only: `object?` deserializes as a `JsonElement`, so do not reuse this for input.
 */
export type LatestSample = {
  /** The point this sample belongs to. */
  pointId?: string | undefined;
  /** ISO-8601 timestamp of the reading; `null` when the point has no data. */
  datetime?: string | null | undefined;

  /**
   * The reading, as a System.Double, System.String, System.Boolean, or `null`.
   * Widened to `oneOf: [number, string, boolean]` in the OpenAPI document by
   * `TelemetryValueSchemaFilter`, which is what makes generated clients see a real union rather
   * than an untyped hole.
   */
  value?: number | null | string | boolean | undefined;

  /**
   * `"number"` | `"string"` | `"boolean"` — the kind of Value,
   *             derived from the value actually shipped rather than copied from the stored tag, so it cannot
   *             contradict it. A descriptor, not a lookup key.
   */
  valueType?: string | null | undefined;

  /**
   * The reading's <b>non-numeric half</b> — a System.String, a System.Boolean, or
   * `null` — independent of any number in Value (#359). Replaced the legacy
   * `ValueText`/`ValueBool` pair. A non-numeric reading is repeated here rather than left
   * null, so a client reads the state half with a single lookup instead of falling back to
   * Value. Batch-latest returns raw samples only, so unlike
   * BuildingOs.ApiServer.Telemetry.TelemetryReading.State this never carries a state
   * alongside a numeric average — see that type's docs for why the field exists at all.
   */
  state?: string | null | boolean | undefined;

  /** Additional telemetry metadata as a JSON string, matching single-point latest; null when absent. */
  data?: string | null | undefined;
}

export type MissingReason = 'NeverReceived' | 'GatewayDisconnected' | 'Unknown'

export type MyResourcesResponse = {
  isAdmin?: boolean | undefined;

  resources?: {
    [key: string]: string[];
  } | null | undefined;

  /**
   * `idFormat=original` のときだけ: 元の業務 ID が分からない権限（直接付与され、ID 対応表にも
   *             無いもの）の種別ごとのハッシュ。既定では null（#504）。
   */
  unresolved?: {
    [key: string]: string[];
  } | null | undefined;
}

export type NativeAddressingDto = {
  protocol?: string | undefined;
  deviceId?: string | null | undefined;
  objectType?: string | null | undefined;
  instanceNo?: string | null | undefined;
}

/** A v1 read response was refused because its native bounds cannot be represented. */
export type NativeBoundsV1Error = {
  error?: string | undefined;
  message?: string | undefined;
}

export type NotMonitoredReason = 'ReleasePoint' | 'DeclaredNoTelemetry' | 'NoPeriodicInterval'

export type OidcClientDetail = {
  id?: string | undefined;
  clientId?: string | undefined;
  enabled?: boolean | undefined;
  serviceAccountsEnabled?: boolean | undefined;
  publicClient?: boolean | undefined;
  description?: string | null | undefined;
  redirectUris?: string[] | undefined;
}

export type OidcClientSummary = {
  id?: string | undefined;
  clientId?: string | undefined;
  enabled?: boolean | undefined;
  serviceAccountsEnabled?: boolean | undefined;
  description?: string | null | undefined;
}

export type OidcClientsControllerCreateOidcClientRequest = {
  clientId?: string | undefined;
  description?: string | null | undefined;
  serviceAccountsEnabled?: boolean | undefined;
  redirectUris?: string[] | null | undefined;
}

/** Create response — carries the one-time plaintext secret (never returned again). */
export type OidcClientsControllerCreatedOidcClientResponse = {
  client?: OidcClientDetail | undefined;
  secret?: string | undefined;
}

export type OidcClientsControllerRotatedSecretResponse = {
  secret?: string | undefined;
}

export type OidcClientsControllerSetEnabledRequest = {
  enabled?: boolean | undefined;
}

/**
 * データ流量（Platform 由来、Prometheus 集計）の応答（#451 Phase 1）。Point 母数 / Fresh 率は
 * `telemetry/health/summary`（#452, domain 側）の責務で、ここには含めない。
 */
export type OperationsSummaryResponse = {
  msgRate1m?: number | null | undefined;
  msgRate1hAvg?: number | null | undefined;
  metricsAvailable?: boolean | undefined;
}

export type PermissionsControllerResolvedPermissionInfo = {
  originalId?: string | undefined;
  resourceType?: string | undefined;
  displayName?: string | null | undefined;
}

export type PipelineKpiThresholds = {
  rejectedPercentWarn?: number | undefined;
  eventLagP95WarnSeconds?: number | undefined;
  consumerLagP95WarnSeconds?: number | undefined;
  parquetFreshnessWarnSeconds?: number | undefined;
  natsPendingWarn?: number | undefined;
}

export type Point = {
  dtId: string;
  id: string;
  name: string;
  specification?: string | null | undefined;
  type?: string | null | undefined;
  writable?: boolean | null | undefined;
  gatewayName?: string | null | undefined;
  minPresValue?: number | null | undefined;
  maxPresValue?: number | null | undefined;
  targetArea?: string | null | undefined;
  scale?: number | null | undefined;
  installationArea?: string | null | undefined;
  unit?: string | null | undefined;
  interval?: number | null | undefined;
  localId?: string | null | undefined;
  protocol?: string | null | undefined;
  alarmHigh?: number | null | undefined;
  alarmLow?: number | null | undefined;
  warnHigh?: number | null | undefined;
  warnLow?: number | null | undefined;
  instanceNoBacnet?: number | null | undefined;
  objectTypeBacnet?: string | null | undefined;
  deviceIdBacnet?: string | null | undefined;
  isReleasePoint?: boolean | undefined;
  reportsTelemetry?: boolean | null | undefined;

  identifiers?: {
    [key: string]: string;
  } | undefined;

  customTags?: {
    [key: string]: boolean;
  } | undefined;
}

export type PointAlarmResult = {
  status?: AlarmStatus | undefined;
  value?: number | null | undefined;
  violated?: AlarmBound | undefined;
}

/**
 * 制御監査履歴の API レスポンス DTO（#162）。`Result` の生 JSON はそのまま露出せず、`Status`
 * （"success" / "failed" / "pending"）に正規化して返す。`Request` は送信時のコマンド JSON。
 * `ActorSub` / `ActorName` は制御を実行した principal（#461）で、`admin_audit` と同じ形。
 */
export type PointControlAuditResponse = {
  /** 制御コマンドの id。 */
  controlId?: string | undefined;
  /** 制御対象ポイント。 */
  pointId?: string | null | undefined;
  /** 送信時のコマンド JSON。 */
  request?: string | undefined;
  /** "success" / "failed" / "pending"。 */
  status?: string | undefined;
  /** 監査行を開いた時刻。 */
  createdAt?: string | undefined;
  /** 結果が確定した時刻（未確定なら null）。 */
  completedAt?: string | null | undefined;
  /** 制御を実行した principal の識別子（JWT sub）。 */
  actorSub?: string | undefined;
  /** principal の表示名（無ければ null）。 */
  actorName?: string | null | undefined;
  /** #637: 値が実際に変わったかの照合結果。"pending" / "matched" / "mismatch" / "timeout" / "unavailable"。照合しなかった制御は null */
  feedbackStatus?: string | null | undefined;
  /** #637: 判定に使った確認用ポイントの値。unavailable のときはその理由 */
  feedbackValue?: string | null | undefined;
  /** #637: 照合が確定した時刻 */
  feedbackCompletedAt?: string | null | undefined;
}

export type PointControllerControlAcceptedResponse = {
  controlId: string;
}

export type PointControllerPointControlRequest = {
  value?: number | null | undefined;
}

export type PointDetail = {
  point: Point;
  building?: Building | undefined;
  floor?: Floor | undefined;
  space?: Space | undefined;
  device?: Device | undefined;
  controlSchema?: ControlSchema | undefined;
}

export type PointFreshnessResult = {
  status?: FreshnessStatus | undefined;
  lastSeen?: string | null | undefined;
  ageSeconds?: number | null | undefined;
  expectedIntervalSeconds?: number | null | undefined;
  thresholdSeconds?: number | undefined;
  thresholdSource?: ThresholdSource | undefined;
  reason?: MissingReason | undefined;
}

export type PointGatewayInfo = {
  id?: string | null | undefined;
  connected?: boolean | null | undefined;
}

export type PointHealthItem = {
  pointId?: string | undefined;
  pointDtId?: string | null | undefined;
  name?: string | null | undefined;
  unit?: string | null | undefined;
  freshness?: PointFreshnessResult | undefined;
  alarm?: PointAlarmResult | undefined;
  gateway?: PointGatewayInfo | undefined;
  healthStatus?: HealthStatus | undefined;
  monitoring?: PointMonitoring | undefined;
  deviceDtId?: string | null | undefined;
  deviceName?: string | null | undefined;
  spaceDtId?: string | null | undefined;
  spaceName?: string | null | undefined;
  floorDtId?: string | null | undefined;
  floorName?: string | null | undefined;
  buildingDtId?: string | null | undefined;
  buildingName?: string | null | undefined;
  tags?: string[] | undefined;
}

/** データ健全性一覧の応答。`Total` はページング前の該当件数。 */
export type PointHealthListResponse = {
  /** この頁ぶんの行 */
  items?: PointHealthItem[] | undefined;
  /** 絞り込み後・ページング前の件数 */
  total?: number | undefined;
  /** 実際に適用した最大件数（1..500 に丸めた後の値） */
  limit?: number | undefined;
  /** 実際に適用したオフセット */
  offset?: number | undefined;
  /** 最終受信インデックスが Ready で、全 Point ぶんの判定材料が揃っていたか */
  dataComplete?: boolean | undefined;
  indexState?: PointLastSeenIndexState | undefined;
}

/**
 * データ健全性の軸別集計。`Suppressed` な警報は警報件数に数えない。`TotalPoints` 以下の件数は
 * 判定対象の Point だけを数え、判定対象外（#635 / #720: リリース点・`bos:reportsTelemetry false`・`sbco:interval` が `0` か `-`）は
 * `NotMonitored` に別に数える。
 */
export type PointHealthSummaryResponse = {
  totalPoints?: number | undefined;
  fresh?: number | undefined;
  stale?: number | undefined;
  missing?: number | undefined;
  unknown?: number | undefined;
  alarmWarn?: number | undefined;
  alarmCritical?: number | undefined;
  dataComplete?: boolean | undefined;
  indexState?: PointLastSeenIndexState | undefined;
  notMonitored?: number | undefined;
}

export type PointLastSeenIndexState = 'Warming' | 'Ready' | 'Degraded'

export type PointMonitoring = {
  monitored?: boolean | undefined;
  reason?: NotMonitoredReason | undefined;
}

export type ProblemDetails = {
  type?: string | null | undefined;
  title?: string | null | undefined;
  status?: number | null | undefined;
  detail?: string | null | undefined;
  instance?: string | null | undefined;
}

export type ResourceFacets = {
  total?: number | undefined;
  truncated?: boolean | undefined;
  types: FacetValueCount[];
  deviceTypes: FacetValueCount[];
  pointTypes: FacetValueCount[];
  units: FacetValueCount[];
  gateways: FacetValueCount[];
}

export type ResourceMetadataPatchRequest = {
  identifiers?: {
    [key: string]: string | null;
  } | null | undefined;

  customTags?: {
    [key: string]: boolean | null;
  } | null | undefined;
}

export type ResourceMetadataResponse = {
  identifiers?: {
    [key: string]: string;
  } | undefined;

  customTags?: {
    [key: string]: boolean;
  } | undefined;
}

export type ResourceSearchHit = {
  type: string;
  dtId: string;
  id: string;
  name: string;
  buildingDtId?: string | null | undefined;
}

export type ResourceTagCount = {
  tag: string;
  count?: number | undefined;
}

export type RoleCatalogEntry = {
  role?: string | undefined;
  isAdmin?: boolean | undefined;
  workspaces?: string[] | undefined;
  description?: string | undefined;
}

export type ServiceStatus = {
  name?: string | undefined;
  status?: string | undefined;
}

export type SettingSource = 'Default' | 'Ui'

export type SettingType = 'Boolean' | 'Number' | 'String'

export type SettingView = {
  key?: string | undefined;
  type?: SettingType | undefined;
  description?: string | undefined;
  category?: string | undefined;
  value?: string | undefined;
  defaultValue?: string | undefined;
  isOverridden?: boolean | undefined;
  source?: SettingSource | undefined;
  updatedAt?: string | null | undefined;
  updatedBy?: string | null | undefined;
}

export type Space = {
  dtId: string;
  id: string;
  name: string;

  identifiers?: {
    [key: string]: string;
  } | undefined;

  customTags?: {
    [key: string]: boolean;
  } | undefined;
}

export type SparqlQueryResult = {
  columns?: string[] | undefined;
  rows?: {
    [key: string]: string;
  }[] | undefined;
  rowCount?: number | undefined;
  truncated?: boolean | undefined;
  elapsedMs?: number | undefined;
}

export type SystemConfigControllerUpdateSettingRequest = {
  value?: string | null | undefined;
}

export type SystemKpis = {
  msgRate1m?: number | null | undefined;
  controlReq5m?: number | null | undefined;
  ingressRate1m?: number | null | undefined;
  ingressBySource?: KpiBreakdownItem[] | null | undefined;
  validatedRate1m?: number | null | undefined;
  rejectedRate1m?: number | null | undefined;
  rejectedPercent?: number | null | undefined;
  rejectedByResult?: KpiBreakdownItem[] | null | undefined;
  eventLagP95Seconds?: number | null | undefined;
  consumerLagP95Seconds?: number | null | undefined;
  parquetFreshnessP95Seconds?: number | null | undefined;
  parquetDropped15m?: number | null | undefined;
  natsPending?: number | null | undefined;
  parquetFlushStalled?: boolean | null | undefined;
}

export type SystemStatus = {
  services?: ServiceStatus[] | undefined;
  kpis?: SystemKpis | undefined;
  metricsAvailable?: boolean | undefined;
  thresholds?: PipelineKpiThresholds | undefined;
}

/**
 * 24 h receive counts per 15-minute bucket for one point (#551) — the server-side half of the Point
 * detail's 24 h coverage bar (#457). The web client used to download the raw readings and count them
 * itself, which it skips for points whose 24 h would exceed ~2,000 rows (interval ≲ 43 s); a 5-second
 * point has ~17,000. Counting here keeps the wire to 96 integers whatever the rate.
 *             
 * 
 * Buckets are oldest first, aligned to BuildingOs.ApiServer.Telemetry.TelemetryCoverage.WindowEnd (not the wall clock) and
 * half-open `[start, start + 15 min)` — the same layout as `bucketCoverage` in
 * `web-client/src/lib/telemetry/coverage.ts`, which turns them into a coverage ratio using the
 * point's expected interval.
 */
export type TelemetryCoverage = {
  pointId?: string | undefined;
  windowStart?: string | undefined;
  windowEnd?: string | undefined;
  bucketSeconds?: number | undefined;
  counts?: number[] | undefined;
}

export type TelemetryGranularity = 0 | 1 | 2

/**
 * Response-only wire DTO for telemetry reads (#344).
 *             
 * 
 * Until now the controllers returned BuildingOS.Shared.ValidTelemetryData directly, so the storage
 * layer's discriminated split (`value`/`valueType`/`valueText`/`valueBool`,
 * #152) leaked into the HTTP contract and every API consumer had to reassemble it. That split is a
 * Parquet/EF concern — BuildingOS.Shared.ValidTelemetryData is an EF entity and binds the lake's column
 * model, so it cannot be retyped in place — while the canonical schema
 * (`Defines/Schemas/valid-message.json`) and the NATS bus have always carried one polymorphic
 * `value`. This DTO restores that shape at the boundary.
 * <b>#359 removed the legacy payload fields.</b>`valueText`/`valueBool` are gone; the
 * non-numeric half of a reading now travels in BuildingOs.ApiServer.Telemetry.TelemetryReading.State. BuildingOs.ApiServer.Telemetry.TelemetryReading.ValueType stays,
 * because it never duplicated the payload the way those two did — it describes BuildingOs.ApiServer.Telemetry.TelemetryReading.Value,
 * derived from the value actually shipped rather than copied from the stored tag. (Copying the
 * stored tag is what made the wire say `{ value: 42, valueType: "string" }` for a mixed
 * aggregate bucket, where the stored tag classifies the bucket's last-in-bucket reading.)
 */
export type TelemetryReading = {
  pointId?: string | null | undefined;
  datetime?: string | null | undefined;

  /**
   * The reading, as a System.Double, System.String, System.Boolean, or `null`.
   * Declared `object?` so System.Text.Json writes it by its runtime type; the OpenAPI schema is
   * widened to `oneOf: [number, string, boolean]` by `TelemetryValueSchemaFilter`, which is
   * what makes the generated clients see a real union rather than an untyped hole.
   * 
   * <b>Response-only.</b> Round-tripping this record through a request body would deserialize
   * `Value` as a `JsonElement`, not the original primitive. Do not reuse it for input or as
   * a NATS payload without adding a converter.
   */
  value?: number | null | string | boolean | undefined;

  building?: string | null | undefined;
  deviceId?: string | null | undefined;
  name?: string | null | undefined;
  data?: string | null | undefined;
  id?: string | null | undefined;
  valueType?: string | null | undefined;

  /**
   * The reading's <b>non-numeric half</b> — a System.String, a System.Boolean, or
   * `null` — independent of any number in Value (#359).
   * 
   * It exists for the one row shape that carries two readings at once: an aggregate bucket sets
   * Value to the average unconditionally (the continuous-aggregate contract), so a
   * mixed hour ships the number while its last-in-bucket state has nowhere else to live. That is what
   * the state timeline reads at Hour/Day granularity.
   * A raw non-numeric row <b>repeats</b> its reading here rather than leaving this null. The
   * duplication is deliberate: it makes this field mean one thing unconditionally, so a client reads
   * it with a single lookup instead of falling back to Value — the fallback chain
   * #359 exists to delete. Widened to `oneOf: [string, boolean]` by
   * `TelemetryValueSchemaFilter`, for the same reason Value is.
   */
  state?: string | null | boolean | undefined;
}

/**
 * One point's history in a `POST /api/v1/telemetries/query/batch` response (#510).
 * `Readings` is empty when the point has no data in the range. Existence in the twin is not
 * checked (as in batch-latest), so a point removed from the twin still returns the history it left.
 */
export type TelemetrySeries = {
  pointId?: string | undefined;
  readings?: TelemetryReading[] | undefined;
}

export type TelemetryThresholds = {
  staleThresholdSeconds?: number | undefined;
  staleIntervalMultiplier?: number | undefined;
}

export type ThresholdSource = 'Point' | 'Device' | 'Gateway' | 'System'

export type TwinAdminControllerSparqlQueryRequest = {
  query?: string | undefined;
  maxRows?: number | null | undefined;
}

export type TwinAdminControllerTwinImportRequest = {
  turtle?: string | undefined;
  /** "append" (default) or "replace". プレビューでも使う（階層未接続の判定範囲、#291）。 */
  mode?: string | null | undefined;
  /**
   * 階層未接続リソース（#291）があっても適用する明示的な上書き。既定 false（拒否）。
   * gateway_id 一意性違反は上書きできない。
   */
  allowOrphans?: boolean | undefined;
}

export type TwinClockIssue = {
  resourceId?: string | undefined;
  reason?: string | undefined;
}

export type TwinControlSchemaIssue = {
  pointId?: string | undefined;
  reason?: string | undefined;
}

export type TwinFeedbackPointIssue = {
  pointId?: string | undefined;
  reason?: string | undefined;
}

export type TwinIdCollision = {
  resourceType?: string | undefined;
  id?: string | undefined;
  nodeCount?: number | undefined;
}

export type TwinImportPreview = {
  tripleCount?: number | undefined;
  gatewayCount?: number | undefined;
  collisions?: GatewayCollision[] | undefined;
  orphanCount?: number | undefined;
  orphans?: TwinOrphanResource[] | undefined;
  controlSchemaIssueCount?: number | undefined;
  controlSchemaIssues?: TwinControlSchemaIssue[] | undefined;
  idCollisionCount?: number | undefined;
  releaseOfIssueCount?: number | undefined;
  clockIssueCount?: number | undefined;
  notMonitoredPointCount?: number | undefined;
  feedbackPointIssueCount?: number | undefined;
  feedbackPointIssues?: TwinFeedbackPointIssue[] | undefined;
  idCollisions?: TwinIdCollision[] | undefined;
  releaseOfIssues?: TwinReleaseOfIssue[] | undefined;
  clockIssues?: TwinClockIssue[] | undefined;
  valid?: boolean | undefined;
}

export type TwinOrphanResource = {
  resourceId?: string | undefined;
  reason?: string | undefined;
}

export type TwinReleaseOfIssue = {
  pointId?: string | undefined;
  reason?: string | undefined;
}

export type UsersControllerAddPermissionRequest = {
  permission?: string | undefined;
}

export type UsersControllerRemovePermissionRequest = {
  permission?: string | undefined;
}

export type UsersControllerSetEnabledRequest = {
  enabled?: boolean | undefined;
}

export type UsersControllerUpdateUserAttributesApiRequest = {
  role?: string | null | undefined;
  permissions?: string[] | null | undefined;

  /** リソースIDに対応する表示名のマップ（キー: 元のリソースID、値: 表示名） */
  resourceDisplayNames?: {
    [key: string]: string;
  } | null | undefined;
}

export type UsersControllerUserResponse = {
  id?: string | undefined;
  displayName?: string | undefined;
  email?: string | null | undefined;
  userPrincipalName?: string | null | undefined;
  role?: string | null | undefined;
  permissions?: string[] | undefined;
  enabled?: boolean | undefined;
}
