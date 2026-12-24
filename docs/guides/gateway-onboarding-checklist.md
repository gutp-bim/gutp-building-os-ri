# ゲートウェイ・オンボーディング・チェックリスト

*[新規ゲートウェイを Building OS に接続する最短手順。詳細は各リンク先を参照。]*

新規ゲートウェイを「認識させる」導線は現状 UI 上の単一ボタンではなく、以下の暗黙の設定
(twin へのポイント登録 + 制御 binding)が揃うことで成立します(#127)。このチェックリストは
[gateway-integration.md](gateway-integration.md)・[onboarding-e2e-gateway.md](onboarding-e2e-gateway.md)・
[oss-gateway-pointlist-sync.md](../architecture/oss-gateway-pointlist-sync.md) に散在する手順を1枚に集約したもので、
新しい仕組みを導入するものではありません。

## チェックリスト

- [ ] **1. デジタルツインに `sbco:gatewayId` を持つ Point を登録する**
  ゲートウェイが所有する Point(SBCO の `sbco:PointExt`)に `sbco:gatewayId` を設定し、twin に
  投入します(`/admin/twin` からのアップロード、または起動時シード `OXIGRAPH_SEED_TTL_PATH`)。
  **制約: 1つの `gateway_id` は1つの building にのみ所属できます** — 違反すると起動時シードは
  fail-fast、`/admin/twin` 経由は 409 を返します。
  詳細: [onboarding-e2e-gateway.md](onboarding-e2e-gateway.md)の「A-3. デジタルツインに設備を入れる」節、
  Turtle の最小構成例は [getting-started.md](getting-started.md)の §4。
  **実際のポイントリスト CSV から変換する場合**は同ドキュメントの A-3-1〜A-3-3
  (CSV 準備 → RDF 変換 → インポート)を参照。

- [ ] **2. 制御 binding を設定する(制御を使う場合)**
  `GatewayConnectionTypes__Map__{gatewayId}` env に `hono` / `kandt` / `bacnet-sim` のいずれかを
  設定します(既定 compose は `gw-001: bacnet-sim` の1件のみ — 新しい `gatewayId` を追加する場合は
  この env を自分で追記してください)。ホスト/資格情報が既定と異なる場合は
  `Gateways__{gatewayId}__Settings__{key}` で個別上書きできます(`host`/`port`/`tenant`/`user`/
  `password`/`tls` など、binding ごとに異なるキー)。
  詳細: [CLAUDE.md](../../CLAUDE.md) の Gateway connection registry の節、
  [gateway-integration.md](gateway-integration.md)の「5. ローカルで試す」節。

- [ ] **3. Ingress(テレメトリ)/ Egress(制御)の到達性を確認する**
  Ingress は `GatewayIngress`(ConnectorWorker、`GRPC_INGRESS_PORT` 既定 5051、**未設定だと
  リスナーなし**)、Egress は `GatewayEgress`(GatewayBridge、常時 :5052 待受)— 別サービス・
  別ポートです。ゲートウェイ側の設定で ingress/egress を取り違えると、テレメトリは正常に
  流れるのに制御だけが無言で届かない、という気づきにくい失敗になります。
  詳細: [gateway-integration.md](gateway-integration.md)(ポート表・mTLS 境界)、
  [onboarding-e2e-gateway.md](onboarding-e2e-gateway.md)の「Step D — nexus-gateway を Building OS に
  つなぐ」節。

- [ ] **3-1. 値は毎回 `TelemetryFrame` の `value` の oneof に入れて送る（#663）**
  0.0 や `false`、空文字も含めて、`value_num` / `value_str` / `value_bool` のどれかを必ず設定します。
  oneof が空の frame は欠測とみなされ、`result=no_value` として捨てられます（`accepted` に数えません）。
  以前は数値 0.0 として保存していたため、欠測と本当の 0 を区別できませんでした。値が取れなかった読み取りは、
  0 や前回値で埋めずに送らないでください。データ健全性（stale / missing）が欠測として扱います。
  oneof 以前（#152 より前）の数値専用の gateway は 0.0 を wire に載せられないため、ConnectorWorker に
  `GRPC_INGRESS_MISSING_VALUE_POLICY=zero` を設定して、従来どおり 0.0 として受けてください。

- [ ] **4. ゲートウェイ側で Point List 同期を配線する**
  `GET /gateways/{gatewayId}/pointlist` を `If-None-Match` 付きでポーリングします(twin が
  正本、content-hash ETag、`?since={etag}` で差分取得も可)。twin 更新時は
  `building-os.pointlist.updated.gw.{id}` → GatewayBridge の `EgressDown{PointListUpdate}` で
  push 通知も届きますが、これは最適化であり ETag ポーリングが正のリライアビリティです。
  詳細: [oss-gateway-pointlist-sync.md](../architecture/oss-gateway-pointlist-sync.md)(API 仕様・mTLS 信頼ヘッダ・
  検証チェックリスト)。

- [ ] **5. mTLS 以外のすべての Ingress 経路で `X-Gateway-Id` を除去する(必須、#521)**
  point list は信頼ヘッダ `X-Gateway-Id` で gateway を認証します。このヘッダを設定してよいのは
  クライアント証明書を検証する mTLS Ingress だけです。一般の経路(`PathPrefix(/api)`、
  API Server 専用ホスト `api.example.com` など)が外部から来た `X-Gateway-Id` をそのまま通すと、
  誰でも他 gateway の point list(BACnet アドレス・書込可否・制御スキーマ)を読めてしまいます。
  Helm チャートは既定でこれを満たします(umbrella `building-os` の一般 IngressRoute と
  `api-server` チャートの IngressRoute の全ルートに `strip-gateway-id` Middleware を付与)。
  **独自の Ingress / IngressRoute / 別の L7 プロキシを足す場合は、同じ除去を必ず入れてください。**
  Helm の `ingress.gatewayIdHeader` は `X-Gateway-Id` のまま変えません(ApiServer が読む唯一のヘッダ。
  gRPC 側の `GRPC_{INGRESS,EGRESS}_GATEWAY_ID_HEADER` を変えても連動させない)。
  詳細: [oss-gateway-pointlist-sync.md](../architecture/oss-gateway-pointlist-sync.md)の「トラスト境界」節。

## スループットと stream 分割（#625）

- **1 本の gRPC `StreamTelemetry` stream は 1 つの ConnectorWorker（`ingest`）レプリカで処理される。**
  レプリカを増やしても既存の stream は移らない（再接続時にのみ分散する）ので、1 gateway の上限は
  「1 stream の上限 × その gateway が張る stream 数」で決まる。
- **1 stream の目安:** 既定設定（`GRPC_INGRESS_PUBLISH_WINDOW=128`・`HOT_STORE_COALESCE_MS=100`）で
  **12,000 frame/s 以上**（同一ホストの直列実装は約 700/s。共有ホストでの S22 再計測、
  [ingest-throughput-sweep.md](../reference/ingest-throughput-sweep.md) §9）。#625 以前の直列処理
  （`GRPC_INGRESS_PUBLISH_WINDOW=1`・`HOT_STORE_COALESCE_MS=0`）では約 1.5k frame/s。
  運用は上限の **50% 以下**を目安にし、それを超える gateway は **複数 stream に分割**する
  （例: 1 stream あたり目標の 50% 以下になる本数。Point を stream に固定して割り当てると順序が保たれる）。
- **再送とウィンドウ N:** `StreamAck.accepted` は JetStream に永続化済みの件数で、ack はウィンドウ内で
  非同期に待つ。stream が途中で切れると「永続化済みだが `StreamAck` に数えられなかった」frame が
  **最大 N 件**（既定 128。#625 以前は最大 1 件）残りうる。**未 ack 分はそのまま再送してよい。**
  gRPC ingress の `id` は `{pointId}.{frame の timestamp（unix µs）}` で読み取り自体を表す（#625 で受信時刻
  ベースから変更）ため、再送された frame は元の frame と同じ `id` になり、Lake の `id` 重複排除
  （writer の flush 内・compaction の時間パーティション内・読み取り時。読み取り時は timescale mode の cold tier
  も含む、#657）で 1 行に潰れる。前提は
  **再送時に元の `timestamp` を変えないこと**。送り直す時点の時刻を付け直すと別の読み取りとして残る。
  逆に、同じ point に同じ `timestamp` で別の値を送ると 1 件（後勝ち）として扱われる。
  N を大きくしても得られるのはレイテンシ×帯域の積ぶんだけで、既定 128 で十分飽和する。
- **オートスケール（KEDA、#631）:** `kubernetes/keda/connector-worker-scaledobject.yaml` は `ingest` ロールだけを
  増減させる。gRPC ingest は raw の stream を通らないので、consumer lag ではなく **CPU**（代わりに受理レートの
  Prometheus トリガも書いてある）で増やす。レプリカを増やしても、すでに開いている stream は移らない。
  増やしたレプリカに負荷が移るのは gateway が再接続したときだけなので、gateway 側に**接続の最大寿命**
  （一定時間ごとの再接続）を設けることを推奨する。
- **Hot KV の鮮度:** 最新値は `HOT_STORE_COALESCE_MS`（既定 100 ms）ぶん遅れうる。stale 判定（秒〜分）には影響しない。

## 既知の制約

- **GatewayBridge に HTTP ヘルスエンドポイントがありません**(gRPC h2c のみ)。オンボード後の
  死活監視は現状 gRPC 接続そのものの成否でしか判断できません — HTTP `/health` の追加は別途の
  実装課題です(未着手)。
- **UI からの「ゲートウェイを登録する」ボタンはありません**(`/admin/gateways` は read-only +
  `resync-pointlist` のみ — binding/twin の正本は GitOps/twin 側にあるという設計方針のため)。
  本チェックリストはその代替として、必要な設定変更点を手順化したものです。
