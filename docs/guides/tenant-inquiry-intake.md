# テナントの問い合わせを「受付の Point」として受け取る

- 状態: **案**（#703 / tenant-portal#369 で合意を取る。契約の版は `inquiry-intake/1-draft`）
- 対象: Tenant Portal（受付の窓口）、ワークオーダーシステム（[gutp-bim/workorder-impl](https://github.com/gutp-bim/workorder-impl)）、BSSP の試験
- BOS のコードの変更: **無し**。ツインの登録・Keycloak の権限・運用の手順だけで成り立つ

## 1. 役割の分担

| 役 | 責務 | 持たないもの |
|---|---|---|
| Tenant Portal | 入居者からの受付、受付番号の採番、受付のログ、本文と連絡先（メールアドレス）の保持、配送先の選択（BOS 経由のワークオーダーシステム・メールなど） | チケット化以降の状態 |
| Building OS | 受付を **Point の値** として受け取り、ほかのテレメトリと同じく保存・配信する | 要求の状態・受付番号の採番・本文・個人情報 |
| ワークオーダーシステム | チケット化・実行・報告（申請者へのメール）・クローズ・記録 | 受付の窓口 |

BOS は原則ステートレスなので、要求ごとの ID も状態も持たない。BOS が返すのは gRPC の
`StreamAck.accepted`（JetStream に永続化した件数）だけで、これが HTTP の 202 にあたる。受付番号は Portal が
採番し、Portal は `accepted` を見て「受け付けました（B1-0042）」と表示する。その先の進み具合は Portal の責務ではない。

## 2. データの流れ

```
入居者 → Portal（受付番号を採番・ログに残す）
          │ gRPC GatewayIngress.StreamTelemetry
          │   value = ビルごとの通し番号, data = 受付の要約（個人情報なし）
          ▼
         BOS（ConnectorWorker → building-os.validated.telemetry → Hot KV / Parquet lake）
          │ REST / gRPC-web（Point ID 指定、client credentials）
          ▼
   ワークオーダーシステム
     1. WatchLatest で通し番号の変化を知る
     2. GET /api/v1/telemetries/query?latest=true で data を読む
     3. 番号が飛んでいれば、期間指定（raw）で取り直す
     4. 本文・メールアドレスは Portal に受付番号で照会する
     5. チケット化 → 実行 → 報告 → クローズ
```

## 3. ツインへの登録（ひな形）

ビルごとに、仮想の機器「テナント問合せ受付」と受付の Point を 1 つずつ置く。

```turtle
@prefix sbco: <https://www.sbco.or.jp/ont/> .
@prefix bos:  <http://buildingos.gutp.jp/ontology#> .

<urn:bldg:B1:device:inquiry-intake> a sbco:EquipmentExt ;
    sbco:id "B1-INQUIRY-INTAKE" ;
    sbco:name "テナント問合せ受付" ;
    sbco:deviceType "TenantInquiryIntake" ;
    sbco:locatedIn <urn:bldg:B1:floor:1F> ;          # 管理室のある階など。Building まで辿れる場所に置く
    sbco:hasPoint <urn:bldg:B1:point:inquiry> .

<urn:bldg:B1:point:inquiry> a sbco:PointExt ;
    sbco:id "B1-INQUIRY" ;
    sbco:name "テナント問合せ（受付）" ;
    sbco:pointType "Alarm" ;                          # brick:Alarm 相当
    sbco:gatewayId "tenant-portal-B1" ;               # ビルごとに別の gateway id
    sbco:writable "false" ;
    sbco:interval "0" .                               # 周期なし → データ健全性の判定から外す（§3.2、#720）
```

### 3.1 gateway id はビルごとに分ける

Portal はこの Point の送り手として、ツイン上はゲートウェイとして扱う。gateway id は全体で一意で、1 つの
gateway id が複数のビルにまたがるとシードの取り込みが失敗する（`OxiGraphSeedHostedService`）。そのため
`tenant-portal-B1` のように、ビルごとに分ける。

### 3.2 データ健全性とヘルスイベント

受付は不定期にしか来ない。そのため、ふつうの Point と同じに扱うと、データ健全性が stale / missing を出し続ける。
`sbco:interval` を `0`（または `-`）にして、周期なしの点として判定から外す（#720 / #721）。ポイントリストでは
`interval` 列を `0` か `-` にする。

判定から外すと、Portal が送れなくなっても BOS では気づけない。気づく必要があれば、Portal が最新の通し番号を
一定の間隔で送り直し、`interval` に正の数を書く（読む側は `receiptNo` で重複を除くので、処理は変わらない）。

### 3.3 しきい値の警報は付けない

value は通し番号なので、数値のしきい値（ADR-0005）には意味が無い。「未解決が何件」という警報が要るなら、
状態を持つワークオーダーシステムが、別の Point として出す。

## 4. 送る側（Portal）の契約

| 項目 | 内容 |
|---|---|
| 経路 | `GatewayIngress.StreamTelemetry`（`proto/gateway_ingress.proto`）。`GRPC_INGRESS_REQUIRE_GATEWAY_IDENTITY=true` の配備では、フレームの `gateway_id` が mTLS の信頼ヘッダと一致する必要があるので、gateway id（＝ビル）ごとにストリームを分ける |
| `point_id` | そのビルの受付の Point（例 `B1-INQUIRY`） |
| `value_num` | **ビルごとの受付の通し番号**。単調に増やし、巻き戻さない（DB の復元後も、前の値より大きくする） |
| `timestamp` | Portal が受け付けた時刻（RFC 3339、UTC）。**同じ Point で同じ時刻を出さない**（§4.1） |
| `attributes` | 受付の要約（§4.2）。そのまま validated telemetry の `data` に入る |

### 4.1 時刻と送り直し

テレメトリの id は `{pointId}.{timestamp の unix µs}` で、Parquet lake はこの id で重複を除く
（`GatewayIngressService.TelemetryId`）。そのため、次の 2 つが成り立つ。

- 同じビルで同じ µs の受付が 2 件あると、lake で 1 件にまとまる。Portal は時刻の µs の桁を受付ごとにずらす
  などして、同じ Point の時刻を一意にする。
- 送り直すときは、**最初と同じ timestamp** で送る。そうすれば、送り直しで重複しない。

`accepted` が増えるまで（JetStream に永続化されるまで）は、受け付けたと表示しない。

### 4.2 `data` のキー（`inquiry-intake/1-draft`）

すべて文字列（`attributes` は `map<string, string>`）。

| キー | 必須 | 内容 |
|---|---|---|
| `schema` | ○ | `inquiry-intake/1` |
| `receiptNo` | ○ | Portal の受付番号（例 `B1-0042`）。読む側はこれで重複を除く |
| `category` | ○ | 分類のコード（例 `aircon`） |
| `severity` | ○ | 重大度 `1`〜`3` |
| `locationId` | ○ | 場所の業務 ID（`sbco:id`、例 `R501`） |
| `status` | ○ | `received`（受付）。その先の状態はワークオーダーシステムが持つ |

- **本文・申請者・メールアドレスなどの個人情報は入れない。** `data` は Hot KV と Parquet lake に残る。保持期間は
  `LAKE_RETENTION_DAYS` で、既定は無期限。また、その Point を読める人なら誰でも読める。個人情報は Portal に
  残し、ワークオーダーシステムが受付番号で照会する。
- `gatewayId` は予約済みのキーで、送っても無視される。
- 1 件の上限は 16 KiB（取り込みのレコードの上限）。

## 5. 読む側（ワークオーダーシステム）の手順

1. **権限:** client credentials のトークンに、受付の Point の read 権限を付ける（#667 以降、アプリのトークンは
   持っている権限の分しか許されない。`docs/operations/keycloak-permission-mapping.md`）。
2. **変化を知る:** `TelemetryNotificationService.WatchLatest(point_ids)` で通し番号を受け取る（1 本のストリームで
   1〜100 Point）。`LatestValueEvent` には `data` が無いので、これは合図として使う。ストリームは 5 分か、
   トークンの期限で閉じるので、閉じたら張り直す。
3. **要約を読む:** `GET /api/v1/telemetries/query?pointId=B1-INQUIRY&latest=true` で、最新の `data`
   （JSON 文字列）を読む。
4. **取りこぼしを埋める:** 前に処理した番号と比べて飛んでいれば、
   `GET /api/v1/telemetries/query?pointId=B1-INQUIRY&start=…&end=…`（`granularity=raw`）で、間の受付を取り直す。
   - 最新値の置き場は `HOT_STORE_COALESCE_MS`（既定 100 ms）のうちの値を 1 つにまとめる。`WatchLatest` も、
     読む側が遅れると間の値を飛ばす。そのため、番号が飛ぶことは正常に起こる。
   - 期間指定は Parquet lake から読むので、書き出し（`PARQUET_FLUSH_INTERVAL`、分単位）までは現れない。
     見つからない番号は、少し待ってから取り直す。
   - 応答に `X-Partial-Result: true` が付いたら、期間を分けて取り直す。
5. **重複を除く:** `receiptNo` で除く。同じ受付が 2 回届いても、1 件として処理する。
6. **詳細を得る:** 本文と申請者のメールアドレスは、Portal に `receiptNo` で照会する（Portal 側の API。この
   文書の範囲外）。

## 6. BSSP の試験との分離

試験の受付は、試験用のツイン（試験の名前空間のビルと受付の Point）に送る。本番のワークオーダーシステムは
本番の Point しか読まないので、試験の要求が実際の作業員に届くことは構造上ない。BSSP の業務モデル
（IF-BSSP-010 の CS-OPS-WORKORDER）は、試験用の Point を同じ手順（§5）で読む。

gRPC の取り込みで run context の検証（ADR-0012）を有効にしている配備では、フレームに run の claim を付けられる。

## 7. 来訪について

来訪の予約・入館許可は別のシステムの責務とし、この文書の範囲外とする（IF-BSSP-026）。

## 8. 未決事項

- 受付の gateway id（`tenant-portal-B1` など）が GatewayBridge の接続状態（ADR-0004）やヘルスイベントの
  `gateway_offline` にどう見えるか。egress を張らない gateway として扱えるかを、配備で確かめる。
- クラウドの Portal から、ConnectorWorker の gRPC 取り込み口（mTLS の ingress）に届く配備にすること。
- Portal とワークオーダーシステムの間の詳細の照会 API（tenant-portal と workorder-impl で決める）。

## 関連

- #703（gutp-building-os-ri）、tenant-portal#369、BSSP ADR-002・IF-BSSP-014-SERVICE / 010
- tenant-portal ADR-0017 と BOS-12 草案（Redis Streams 経由の案。この文書の方式で置き換える）
- ADR-0005（警報モデル）、ADR-0006（非数値の値）、ADR-0012（run context）、#720（周期なしの点を判定から外す）
- `docs/guides/gateway-onboarding-checklist.md`（gateway の登録の手順）
