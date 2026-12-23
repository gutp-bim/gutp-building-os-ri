# Gateway Point List 同期 API（#224）

Integration Gateway（別リポ `nexus-gateway`）が、自分が所有する point list の**正本（Building OS の
twin = OxiGraph `sbco:PointExt`）**に追従するための provisioning API。gateway は native addressing
（BACnet object/instance 等）→ `point_id` をローカル解決するため、twin との不一致は `accepted < sent`
（テレメトリ欠落・制御不能）として顕在化する。本 API でその追従口を提供する。

> 関連: #181（point list 共有）、`docs/architecture/gateway-bridge-ingress-egress-split.md`、
> `docs/operations/oss-gateway-bridge-infra.md`（mTLS ingress）。整合性の計測は E5（#243）。

## エンドポイント

```
GET /gateways/{gatewayId}/pointlist
```

当該 `gatewayId` が所有する（`sbco:gatewayId`）全 point を返す。各 point は twin が保持する範囲で
native addressing / unit / writable / control schema / device を含む（無いものは null）。

### レスポンス（200, `GatewayPointListResponse`）

```jsonc
{
  "gatewayId": "GW001",
  "revision": "\"sha256:...\"",     // = ETag 値（内容ハッシュ）
  "generatedAt": "2026-06-14T00:00:00Z",
  "points": [
    {
      "pointId": "PT001",            // sbco:id（線に載る正準 ID）
      "localId": "LOCAL001",         // sbco:localId（MQTT/Hono の局所キー等、あれば）
      "protocol": "bacnet",           // ゲートウェイ側プロトコル（下記「protocol の解決順序」参照）
      "native": {                     // BACnet native addressing（あれば）
        "protocol": "bacnet",
        "deviceId": "BAC001",        // sbco:deviceIdBacnet
        "objectType": "Analog-Input",// sbco:objectTypeBacnet
        "instanceNo": "1001"          // sbco:instanceNoBacnet
      },
      "unit": "C",                   // sbco:unit
      "writable": true,              // sbco:writable
      "controlSchema": {              // bos:dataType / minValue / maxValue / enumLabels（あれば）
        "dataType": "number", "minValue": "16", "maxValue": "30", "enumLabels": null
      },
      "device": { "dtId": "...", "id": "DEV1", "name": "AC-1" }
    }
  ]
}
```

- 所有 point ゼロ → `200` + `points: []`（404 にしない）。
- `gatewayId` 空 → `400`。

### protocol の解決順序

`native` は BACnet 専用の形（deviceId/objectType/instanceNo）なので、MQTT/OPC-UA/Hono のように
`localId` だけで到達する point には従来プロトコルの手がかりが一切なかった。トップレベルの `protocol`
はそれを解消するため、`ListGatewayPointList`（`GatewayPointProtocolResolver`）が下記の優先順位で
一度だけ解決した最終値（ETag/diff もこの値を見る）:

1. 明示 `bos:protocol` トリプルがあればそれを採用。
2. なければ BACnet フィールド（`deviceIdBacnet`/`objectTypeBacnet`/`instanceNoBacnet`）のいずれかが
   あれば `"bacnet"`。**shape 推測より必ず優先** — `fixtures/e2e/twin.ttl` の実例のとおり、BACnet
   point でも `localId` が OPC-UA nodeId 形（`ns=2;s=...`）を借用しているケースがあるため。
3. なければ `localId` の形から推測（nexus-gateway `internal/pointlist/csv.go` の
   `protocolPatterns` と同じヒューリスティックに揃えている）: `^ns=\d+;[isgb]=` → `"opcua"` /
   `/` を含む → `"mqtt"`。
4. どれにも当たらなければ `null`（gateway 側が `"unknown"` 等の既定値を決める）。

`native.protocol` は**常に `"bacnet"` 固定**で、トップレベルの `protocol` とは一致しないことがある。
`native` は BACnet の object identity（deviceId/objectType/instanceNo）を表すブロックで、それらが
存在するときにしか出力されないため、記述対象は定義上 BACnet アドレッシングである。BACnet アドレスを
持ったまま明示 `bos:protocol` が別値（例 `"bacnet-sim"`）を指す point はありうるが、その場合も
`native.protocol` は `"bacnet"` のまま（`native.protocol == "bacnet"` を検証する既存クライアントを
壊さないため）で、正準値はトップレベルの `protocol` が持つ。この分離により本変更は wire 上
**純粋な追加**になっている。

### release 点と `releaseOf`（#600）

BACnet の commandable object は、`WriteProperty` で書いた値が**同じ priority に Null を書く
（release / relinquish）まで残る**。RI の制御経路（API / proto）には取り消しの種類を増やさず、
**release を「専用の点」としてツインにモデリング**する。release 点に `1` を書くと「対象の点の書込を
取り消す」意味になる。

```turtle
<…/fcu_oveTSup_release> a sbco:PointExt ;
  sbco:id "fcu_oveTSup_release" ;
  sbco:gatewayId "gw-boptest" ;
  sbco:writable "true" ;
  bos:dataType "enum" ;
  bos:enumLabels "{\"1\":\"release\"}" ;   # 許容コードは 1 だけ(0 は ControlValueValidator が拒否)
  bos:releaseOf <…/fcu_oveTSup_u> .          # 取り消す対象の点(IRI)
```

point list では各点に `releaseOf` を追加する（**追加のみ・後方互換**）。

- 値は対象の **`pointId`（`sbco:id`）**。ツインの IRI ではない（gateway と共有している鍵は `pointId`）。
  release 点でなければ `null`。
- release 点は BACnet アドレス（`native`）を**持たない**。書込先は対象の点の `native` を、gateway が
  `releaseOf` で引いて使う。
- release 点の `protocol` は**対象の点から継承**する（アドレスを持たないため、そのままでは `null` に
  なってしまう）。明示の `bos:protocol` が release 点にあっても、`releaseOf` が解決でき、かつ対象の protocol が決まっていれば対象の値が勝つ（対象が protocol を持たないときは release 点自身の値を残す）。
- 対象は**同じ gateway の点**でなければならない（gateway の点集合の中で解決する）。解決できない
  `releaseOf` は `null` のまま出力され、その twin は取り込み時の検査（`bos:releaseOf` 検査）で拒否される。
- **取り込み時の検査**（admin import の preview / apply と起動時シードで共通）。次のどれかに当たる
  release 点があると preview は `valid: false`・`releaseOfIssueCount > 0` になり、**apply は
  `allowOrphans` でも通らない**（`idCollisions` と同じ扱い）。起動時シードは ERROR ログのみで
  起動は止めない（稼働中の twin を落とさないため）。

  | reason | 内容 |
  |---|---|
  | `multiple_targets` | `bos:releaseOf` が複数の点を指す |
  | `self_reference` | 自分自身を指す |
  | `target_missing` | 対象が `sbco:PointExt` として twin に無い |
  | `target_not_writable` | 対象が `sbco:writable "true"` でない（取り消すものが無い） |
  | `target_is_release` | 対象自身が release 点（release の release） |
  | `release_no_gateway` | release 点に `sbco:gatewayId` が無い（どの gateway にも配られない） |
  | `target_other_gateway` | 対象が別 gateway（gateway が解決できない） |
  | `release_not_writable` | release 点が writable でない（`1` を送れない） |
  | `schema_not_release_only` | ControlSchema が `enum` で許容コード `{1}` だけ、になっていない（`boolean` は `0` を受けるので不可） |

  append は**取り込む release 点だけ**を判定する（既に twin にある点を取り込みの責任にしない）が、
  対象の検索は staging と既存 twin の両方にまたがる。
- **制御経路は変えない**。`POST /api/v1/points/{release点のpointId}/control` に `{ "value": 1 }` を送る
  通常の制御で、認可・writable 確認・ControlSchema 検査・`point_control_audit`（`controlId` /
  `actorSub` 付き）はすべて release 点自身に対して動く。`ControlCommand` も release 点の
  `point_id` のまま gateway に届き、`releaseOf` を見て対象への Null 書込に変換するのは gateway 側。
  `0` / `2` など `1` 以外は 400 で拒否され、publish も audit 行の作成もされない（`0` を「何もしない」
  として受けると、誤った呼び出しを黙って成功扱いにしてしまうため）。
  対象の点の audit に「release された」ことを見せる関連づけは、受け入れ条件では任意とされており未実装。
- ETag: `releaseOf` は `null` のときシリアライズ自体を省略する。release 点を持たない point list の
  正準 JSON は従来と**バイト単位で同一**なので、upgrade で ETag は変わらず、gateway の再取得も起きない。

### 版管理（ETag / 304）

レスポンスは内容ハッシュ ETag（`"sha256:..."`）を返す。pointId 安定ソートで正準化してから SHA-256
を取るため**順序非依存**で、内容が変わった時だけ ETag が変わる。

- `Cache-Control: no-cache`（常に ETag で再検証）。
- gateway は `If-None-Match: "sha256:..."` を付けて安価にポーリングし、**一致なら 304**、変化時のみ
  全体取得する。
- 通常の200応答で計算したETagは NATS KV `pointlist-revision` にGateway単位で保存する。次の条件付き取得は
  共有ETagだけを読み、合致すればOxiGraph全Point検索とレスポンス再構築を行わず304を返す。

#### キャッシュ失効と複数APIインスタンスの整合性

- リビジョンはper-replicaメモリではなくNATS KVに保存するため、どのApiServer replicaが200を生成しても
  他replicaが同じETagを304判定に利用できる。
- Twin Adminのappend/replaceは、OxiGraph変更前に共有世代を`updating`へ変更し、変更完了後に新しい
  `stable`世代へ切り替える。各GatewayのETagは生成時の世代を持ち、現行`stable`世代と一致するものだけを
  信頼する。変更中、NATS障害時、世代不一致時はキャッシュを使わずOxiGraphから200応答を再構築する。
- 世代変更はNATS KV revisionのCASと更新トークンで排他制御し、複数APIからの同時importは拒否する。
- 変更前の世代更新に失敗した場合、Twin Admin import自体を中止する。変更後の世代確定に失敗した場合は
  `updating`のままなので304を返さず、安全側へフォールバックする。
- 起動時はseed処理の後に共有世代を更新するため、以前のプロセスが保存したETagは再利用しない。
- サポートされる更新経路はTwin Admin importと起動時seedである。OxiGraphを外部から直接更新した場合は
  整合性契約の対象外なので、全ApiServerを再起動して共有世代を失効させる。

#### 200 応答のマテリアライズドキャッシュ（Phase B、point-list-projection計画）

上記のETag/世代機構は**304を安価にする**ためのものであり、200応答（新規/変更後の初回取得）は
従来どおり毎回OxiGraphへのライブクエリを払っていた。10k→50kで170.5ms→2,745.0msと非線形に悪化する
問題（`docs/reference/performance-evaluation-report.md` §7）に対応するため、PostgreSQL
（`gateway_pointlist_cache`テーブル、`IGatewayPointListCacheStore`/`GatewayPointListCacheStore`）に
Gateway単位のフルPoint List（`GatewayPointEntry[]`のJSON）を事前計算して保持する。

- **正しさの根拠にはしない**: このテーブルは200応答を速くするための**ベストエフォートのアクセラレータ**
  でしかない。`GatewayProvisioningController`は既存の`IPointListRevisionCoordinator.GetCurrentEtagAsync`
  （fail-closed）で得たETagとキャッシュ行のETagが一致した場合**のみ**キャッシュを信頼する。ミス・不一致・
  ストア例外はすべて既存のライブOxiGraphクエリへフォールバックするため、キャッシュの障害は「今日と同じ
  速度に戻るだけ」であり、誤った応答にはなり得ない。
- **書き込み**: `IPointListMaterializer`（`PointListMaterializer`）が`ListGatewayPointList` +
  `PointListEtag.Compute`をそのまま使って1 Gateway分を再構築する（`RebuildGatewayAsync`）か、
  `IDigitalTwinDatabase.ListGatewayIds()`で全Gatewayを列挙して並列度を絞って再構築する
  （`RebuildAllAsync`）。
- **トリガー**（ハイブリッド）:
  - `TwinAdminController.ApplyImport`成功後、`IPointListMaterializerSweepTrigger.RequestSweep()`で
    非同期・合流済みのフルスイープをキューイングする（管理者リクエストの応答はブロックしない）。
  - `ResourceMetadataController.PatchPoint`は対象Gateway（`Point.GatewayName`——名前に反して
    `sbco:gatewayId`の値そのもの）だけを同期的に再構築する（#259/#260実測で約91msと軽量なため）。
  - building/floor/space/deviceのPATCHは対象Gatewayを安価に絞り込む手段が今はないため、同じく
    `RequestSweep()`にフォールバックする。
  - `PointListMaterializerSweepService`（`BackgroundService`）が20分間隔の安全網としても
    `RebuildAllAsync`を実行し、上記トリガーが取りこぼした変更を自己修復する。
- 上記のETag/世代機構とは意図的に別関心事として分離している。世代コーディネータは「クライアントの
  ETagが最新か」を、このキャッシュは「今のフルPoint Listは何か」を答えるだけで、CASや世代トークンを
  持たない——鮮度の最終権威は常にETag/世代機構側にある。

## 認証（マシン認証・本番品質の肝）

ユーザー RBAC ではなく **gateway のマシン認証**。gateway は既に gRPC（GatewayEgress）を
**per-gateway mTLS** で接続している（`docs/operations/oss-gateway-bridge-infra.md`）。同じ仕組みを REST にも適用する。

- mTLS 終端の ingress（Traefik）が、検証済みクライアント証明書の identity を**信頼ヘッダ**
  （既定 `X-Gateway-Id`）に注入する。
- エンドポイントは `X-Gateway-Id == {gatewayId}` を要求する（`IGatewayIdentityResolver`）。
- ops 診断用に **admin JWT はバイパス**（admin role。client credentials のトークン `idtyp=app` も、`building_os_role=admin` を明示したときだけ admin になる — #667）。
- 本ルートは `[AuthorizeFilter]` を付けない（gateway は user JWT を持たないため）。束縛不一致かつ
  非 admin は **403**。

### トラスト境界（必須）

`X-Gateway-Id` は**信頼ヘッダ**である。安全性は以下に依存する:

1. 当該ルートは **mTLS を強制する ingress 経由のみ**到達可能にする。
2. ingress は**クライアント証明書から** `X-Gateway-Id` を設定し、**外部から来た同名ヘッダは必ず除去**する
   （ヘッダ・スプーフィング防止）。
3. ApiServer を ingress を介さず直接公開しない。
4. **mTLS 以外のすべての ingress 経路で `X-Gateway-Id` を除去する（必須、#521）。** 2. は mTLS 経路の
   話だが、API Server を独立ホスト（例 `api.example.com`）で公開すると `/gateways/…` を含む**どのパスも
   一般ルートで Kestrel に届く**。URL の置き場所（#507 で `/api/v1` に載せなかったこと）では守れないため、
   一般ルート側でヘッダを落とす。

#### Helm の既定（#521）

- umbrella チャート `kubernetes/helm/building-os`: 一般 IngressRoute `building-os` の**全ルート**
  （`/api`・`/grpc`・web-client の catch-all）に Middleware `strip-gateway-id` を付与する。
- per-service チャート `kubernetes/helm/api-server`: `ingress.enabled: true`（Argo CD リファレンスの
  `api.example.com`）で API Server ホストの IngressRoute を描画し、Middleware
  `<release>-api-server-strip-gateway-id` を付与する。
- どちらも Traefik の `headers.customRequestHeaders` で値を `""` にする（Traefik は空値のリクエスト
  ヘッダを削除する）。ヘッダ名は `ingress.gatewayIdHeader`（既定 `X-Gateway-Id`）。API Server の
  resolver（`GatewayIdentityDefaults.TrustedHeaderName`、変更不可）と一致させる必要があるので、**変えないこと**。
  gRPC 側の `GRPC_{INGRESS,EGRESS}_GATEWAY_ID_HEADER` とは独立。
- 除去は無効化できない。gateway 向けの経路は、`passTLSClientCert` でヘッダを注入する**別の mTLS
  IngressRoute** に置く（下の設定例）。一般ルートの Middleware を外して回避しないこと。
- チャートの外で Ingress / IngressRoute / 別の L7 プロキシを足す場合も同じ除去が必須。
- 検証: `bash scripts/verify-helm-gateway-id-strip.sh`（`helm template` で全一般ルートへの付与を
  検査。oss-ci の helm-lint ジョブと helm-chart-install-test で実行）。

### Traefik 設定例（HITL: on-cluster 検証は人手）

```yaml
# TLSOption: クライアント証明書を必須・検証
apiVersion: traefik.io/v1alpha1
kind: TLSOption
metadata: { name: gateway-mtls }
spec:
  clientAuth:
    clientAuthType: RequireAndVerifyClientCert
    secretNames: [gateway-client-ca]
---
# Middleware: 証明書 subject(CN) を信頼ヘッダへ。外部からの X-Gateway-Id は通さない経路に限定。
apiVersion: traefik.io/v1alpha1
kind: Middleware
metadata: { name: gateway-id-from-cert }
spec:
  passTLSClientCert:
    info:
      subject: { commonName: true }
# 注意: これだけでは pointlist は守れない。クライアントが送った X-Gateway-Id は除去されず、そのまま ApiServer に届く。
# passTLSClientCert は X-Forwarded-Tls-Client-Cert-Info を付与する。CN→X-Gateway-Id への単純化は
# 軽量プラグイン/サイドカー、または CN をそのまま gateway_id とする運用で対応（要 infra レビュー）。
```

## on-cluster 検証チェックリスト（HITL）

1. gateway 用クライアント CA / 証明書を発行（cert-manager 可）。CN = gateway_id。
2. ApiServer の `/gateways/*/pointlist` ルートに mTLS TLSOption + passTLSClientCert Middleware を適用。
3. 証明書なしのアクセスが拒否されること、別 gateway 証明書で 403 になることを確認。
4. `If-None-Match` で 304 が返ること、twin 更新後に ETag が変わり 200 で差分が反映されることを確認。
5. 一般ルート（mTLS なし、例 `https://api.example.com/gateways/gw-1/pointlist`）に `X-Gateway-Id: gw-1`
   を付けて送り、**403** になること（ヘッダが除去されている）を確認（#521）。

## 差分配布（`?since=`、#224/diff）

```
GET /gateways/{gatewayId}/pointlist?since={etag}
```

大規模サイトの全取得を回避するため、クライアントの最後に取得した ETag からの差分を返す。

- `since == 現在の ETag` → **304**（変化なし）。
- `since` のスナップショットを保持していれば → **200** `GatewayPointListDiffResponse`
  （`full:false` / `added[]` / `removed[](pointId)` / `changed[]`）。
- スナップショット未保持（退避・replica 再起動）→ **200** `full:true` + `points[]`（全件、クライアントは置換）。

ETag は内容ハッシュで履歴を持たないため、直近のスナップショットを **ETag でキャッシュ**
（`IGatewayPointListSnapshotStore`、既定 IMemoryCache・TTL 1h・per-replica・ベストエフォート）し、
現在の point list と pure な `PointListDiffer` で差分（identity=pointId、changed=内容差）を計算する。
差分は最適化であり、未保持時の full フォールバックが安全な既定動作。

## push 通知（`#224/push`）

twin の point list 更新を、接続中の gateway に **GatewayEgress ストリーム経由で近リアルタイム配信**する。
ポーリング間隔を待たずに再同期できる。

- proto: `EgressDown` は `oneof { ControlCommand command=1; PointListUpdate point_list_update=2; }`。
  field 1 を維持しているので ControlCommand のみの旧 BOWS と後方互換。`PointListUpdate{gateway_id, revision}`。
- subject: `building-os.pointlist.updated.gw.{gatewayId}`（`EgressSubjects.PointListUpdate`）。
  当該 gateway を持つ GatewayBridge replica が購読し `EgressDown{PointListUpdate}` を下流へ流す。
- publisher: `IPointListUpdatePublisher`（`NatsPointListUpdatePublisher`, Shared）。
- trigger: `OxiGraphSeedHostedService` が seed 成功後に所有 gateway へ per-gateway 発行（best-effort・
  publisher 未注入なら skip）。revision は空で、gateway は最後の ETag で `GET .../pointlist` を再検証する
  （push は最適化、信頼性は ETag ポーリングが担保。取りこぼしても次ポーリングで収束）。

## スコープ外（後続）

- gateway 側の受信処理（別リポ `nexus-gateway`）。
- `PointListUpdate.revision` に実 ETag を載せる（現状は空シグナル + gateway 側 ETag 再検証）。

## ClockSourceの付随配布（#606）

静的clock定義・設備参照を使うGatewayは、別のdraft API
[`/gateways/{gatewayId}/provisioning/v1`](oss-gateway-clock-provisioning.md)から
pointsとclock設定を一括取得する。本書の既存Point List API・ETag・diffは維持し、時計をpoints配列へ追加しない。
