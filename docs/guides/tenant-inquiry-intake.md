# テナントの問い合わせを「受付の Point」として受け取る

- 状態: **確定**（契約の版は `inquiry-intake/1`。決定の経緯は #703 / tenant-portal#369）
- 対象: Tenant Portal（受付の窓口）、ワークオーダーシステム（[gutp-bim/workorder-impl](https://github.com/gutp-bim/workorder-impl)）、BSSP の試験
- BOS のコードの変更: **無し**。ツインの登録・Keycloak の権限・運用の手順だけで成り立つ

## 1. 役割の分担

| 役 | 責務 | 持たないもの |
|---|---|---|
| Tenant Portal | 入居者からの受付、受付番号の採番、受付のログ、本文と連絡先（メールアドレス）の保持、配送先の選択（BOS 経由のワークオーダーシステム・メールなど） | チケット化以降の状態 |
| Building OS | 受付を **Point の値** として受け取り、ほかのテレメトリと同じく保存・配信する | 要求の状態・受付番号の採番・本文・個人情報 |
| ワークオーダーシステム | チケット化・実行・報告（申請者へのメール）・クローズ・記録 | 受付の窓口 |

BOS は原則ステートレスなので、要求ごとの ID も状態も持たない。BOS が返すのは gRPC の
`StreamAck.accepted`（JetStream に永続化した件数）だけで、これが HTTP の 202 にあたる。

受付の責務は Portal にある。Portal は受付番号を採番し、受付と配送の予定（outbox）を自分の DB に残した時点で
「受け付けました（000042）」と表示する。BOS が止まっていても受付は止めず、届くまで裏で送り直す。その先の
進み具合は Portal の責務ではない。

## 2. データの流れ

Portal の BFF に組み込んだ簡易アダプタ（以下、BOS アダプタ）が、BOS に対して**受付専用のゲートウェイ**として
振る舞う。テレメトリはゲートウェイから入る、という形を崩さず、BOS に例外の経路（REST の取り込み口など）を
作らない。専用のゲートウェイのプロセスも増やさない。

```mermaid
sequenceDiagram
    autonumber
    actor T as 入居者
    box Tenant Portal（BFF のプロセス内）
        participant P as 受付処理
        participant A as BOS アダプタ
    end
    participant B as Building OS
    participant W as ワークオーダーシステム

    A->>B: GatewayEgress.Connect（Hello、ビルごとに 1 本を保つ）
    W->>B: WatchLatest（受付の Point を購読）

    Note over T,B: 受付
    T->>P: 問合せを送信
    P->>P: 受付番号・通し番号・時刻を決め、受付と outbox を保存
    P-->>T: 「受け付けました（000042）」
    P->>A: 配送ジョブ
    A->>B: StreamTelemetry（value = 通し番号, data = 要約）
    B-->>A: StreamAck（accepted = 1）
    opt 失敗・accepted = 0
        A->>B: 同じ timestamp で送り直す
    end

    Note over B,W: 検知と取得
    B-->>W: 通し番号の変化（data は含まない）
    W->>B: GET /api/v1/telemetries/query?latest=true
    B-->>W: value と data
    opt 欠番がある
        W->>B: 期間指定（granularity=raw）で取り直す
        B-->>W: 間の受付
    end
    W->>P: ビルの業務 ID と受付番号で本文・メールアドレスを照会
    P-->>W: 詳細

    Note over T,W: 対応
    W->>W: チケット化 → 実行 → クローズ・記録
    W-->>T: 完了の報告（メール）
```

## 3. ツインへの登録（ひな形）

ビルごとに、仮想の機器「テナント問合せ受付」と**既定の受付の Point** を 1 つ置く。フロアやテナントで分けたい
ときは、受付の Point を足す（§3.4）。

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

使える文字は英数字と `.` `_` `:` `-` で、長さは 64 文字まで（Portal の制約）。

### 3.2 データ健全性とヘルスイベント

受付は不定期にしか来ない。そのため、ふつうの Point と同じに扱うと、データ健全性が stale / missing を出し続ける。
`sbco:interval` を `0`（または `-`）にして、周期なしの点として判定から外す（#720 / #721）。ポイントリストでは
`interval` 列を `0` か `-` にする。

`interval` は Point の判定だけに効き、ゲートウェイの接続の判定（`gateway_offline`、ADR-0004）には効かない。
接続（`GatewayEgress.Connect`）を張らない gateway id は、重大度 critical の `gateway_offline` が起票されたまま
解消しない（§8 の検証）。そのため BOS アダプタは接続を張り続ける（§4.3）。これで `gateway_offline` は「Portal と
BOS の間が切れている」という正しい警報になる。接続は保ったまま送信だけが失敗している場合は BOS からは
見えないので、Portal の配送の失敗の通知で気づく。

### 3.3 しきい値の警報は付けない

value は通し番号なので、数値のしきい値（ADR-0005）には意味が無い。「未解決が何件」という警報が要るなら、
状態を持つワークオーダーシステムが、別の Point として出す。

### 3.4 受付の Point を分ける（フロアごと・テナントごと）

受付の Point はビルに 1 つでなくてよい。1 つの gateway id の下に何個でも置け、接続（§4.3）は増えない。
**管理の単位**（担当の窓口、管理会社、履歴や件数を見る単位、受付を始める・止める単位）に合わせて分ける。
一時的に場所や分類で絞るだけなら、`data` の `locationId` と `category` で足りる。

フロアごと・テナントごとの振り分けは、契約が認める選択肢である。Portal の今の実装が送るのは、ビルの既定の
Point だけである。

| 分け方 | 向いている場合 | 注意点 |
|---|---|---|
| ビルに 1 つ（既定） | ビル全体を 1 つの窓口で管理する | フロアやテナントごとの件数は、`data` から数える |
| フロアごと | フロアで管理会社や担当が違う | 共用部やフロアの分からない受付は、既定の Point に送る |
| テナントごと | テナントごとに担当や契約が違う、テナント単位で履歴を管理する | 入退去のたびにツインと振り分け表を直す。複数のビルに入るテナントは、ビルごとに Point を置く |

守ること:

- **既定の Point は必ず置く。** どの分け方にも当てはまらない受付の行き先にする。
- **1 件の受付は 1 つの Point だけに送る。** フロア用とテナント用の両方に送ると、二重にチケット化されうる。
- **通し番号は Point ごとに振る（§4）。** ビルで共通の番号にすると、読む側が欠番を見分けられない。

補足: 分けるのは管理のためで、アクセス制御の仕組みではない。read 権限は祖先から引き継がれるので
（`DefaultAuthorizationService.CanAccessAsync`）、ビルやフロアの read 権限があれば、その下の受付の Point は
すべて読める。`data` に個人情報を入れない（§4.2）のは、このためでもある。

## 4. 送る側（Portal）の契約

| 項目 | 内容 |
|---|---|
| 送り手 | Portal の BFF に組み込んだ BOS アダプタ。既存の問合せの配送（outbox・再試行・失敗の通知）の、送り先の 1 つとして置く |
| 経路 | `GatewayIngress.StreamTelemetry`（`proto/gateway_ingress.proto`）。`StreamAck` はストリームを閉じたときに 1 回だけ返るので、1 件ごとに短いストリームを開き、送って閉じ、`accepted` を確かめる。送り手の認証（§4.4）では、フレームの `gateway_id` が mTLS の信頼ヘッダと一致する必要があるので、gateway id（＝ビル）ごとにストリームを分ける |
| `point_id` | 受付の Point（例 `B1-INQUIRY`）。フロア・テナントごとに分ける場合（§3.4）は、Portal の振り分け表で「テナント → フロア → ビルの既定」の順に、最初に当てはまったものを選ぶ（Portal の今の実装は、ビルの既定の Point だけに送る）。**受付時に決めて保存**し、後で振り分けを変えても、その受付の送り先は変えない |
| `value_num` | **受付の Point ごとの通し番号**。受付番号（`receiptNo`、ビル単位）とは別に持つ。単調に増やし、巻き戻さない（DB の復元後も、前の値より大きくする） |
| `timestamp` | Portal が受け付けた時刻。通し番号と一緒に受付時に決めて保存する（RFC 3339、UTC）。**同じ Point で同じ時刻を出さない**（§4.1） |
| `attributes` | 受付の要約（§4.2）。そのまま validated telemetry の `data` に入る |

### 4.1 時刻と送り直し

テレメトリの id は `{pointId}.{timestamp の unix µs}` で、Parquet lake はこの id で重複を除く
（`GatewayIngressService.TelemetryId`）。そのため、次の 2 つが成り立つ。

- 同じ Point で同じ µs の受付が 2 件あると、lake で 1 件にまとまる。Portal は時刻の µs の桁を受付ごとにずらす
  などして、同じ Point の時刻を一意にする。
- 送り直すときは、**最初と同じ Point・通し番号・timestamp** で送る。そうすれば、lake に
  書き出した後は 1 件になる。書き出しの前は、期間指定の読み取りに同じ id の行が 2 件出ることがある
  （`TailMergedTelemetryStore` は、書き出し前の行どうしの重複は除かない）。読む側は必ず、Point と `receiptNo` の組で除く（§5）。

`accepted` が 1 になるまで（JetStream に永続化されるまで）は、配送済みにしないで送り直す。`accepted` が 0 の
ときは、一時的な失敗と、ツインに Point が無い・gateway id が合わないという設定の誤りを、応答だけでは区別
できない。上限まで送り直しても 0 なら、失敗として運用に通知する。

送る側は、**受付から 7 日以内は送り直すことがある**。読む側は、欠番をそれより長く探す（§5）。

送り直しで、後の番号が前の番号より先に届くことがある。読む側は順序を前提にしない（§5）。

### 4.2 `data` のキー（`inquiry-intake/1`）

すべて文字列（`attributes` は `map<string, string>`）。

| キー | 必須 | 内容 |
|---|---|---|
| `schema` | ○ | `inquiry-intake/1` |
| `receiptNo` | ○ | Portal の受付番号（例 `000042`。ビルごとの番号）。読む側は、Point との組で重複を除く |
| `category` | ○ | 分類のコード（例 `hvac`） |
| `severity` | ○ | 重大度 `1`〜`3` |
| `locationId` | ○ | 場所の業務 ID（`sbco:id`、例 `R501`）。場所を選ばない受付では、ビルの業務 ID が入る |
| `status` | ○ | `received`（受付）。その先の状態はワークオーダーシステムが持つ |

- **本文・申請者・メールアドレスなどの個人情報は入れない。** `data` は Hot KV と Parquet lake に残る。保持期間は
  `LAKE_RETENTION_DAYS` で、既定は無期限。また、その Point を読める人なら誰でも読める。個人情報は Portal に
  残し、ワークオーダーシステムがビルの業務 ID と受付番号の組で照会する（§5）。
- `gatewayId` は予約済みのキーで、送っても無視される。
- 1 件の上限は 16 KiB（取り込みのレコードの上限）。

版の決まり:

- `data` のキーの追加・削除・意味の変更は、新しい版（`inquiry-intake/2`）にする。
- `category` のコードの追加では、版を変えない。読む側は、知らないコードの受付も捨てない。

### 4.3 ゲートウェイとしての接続

- ビルごとの gateway id で `GatewayEgress.Connect`（`proto/gateway_egress.proto`、GatewayBridge）を開き、最初の
  フレームで `Hello` を送って、開いたままにする。切れたら間隔を空けて張り直す。1 つのプロセスで複数のビルの
  接続を持てる。
- **1 つの gateway id の接続を持つのは、Portal の全レプリカのうち 1 つだけにする。** BOS は同じ gateway id の
  新しい接続を優先し、前の接続を閉じる。2 つのレプリカが同時に張ると、奪い合いになる。Redis のロックなどで
  担当を決め、担当が止まったら別のレプリカが引き継ぐ。テレメトリの送信（ingress）は、どのレプリカからでもよい。
- 受付の Point は書き込み不可（`sbco:writable "false"`）なので、制御は扱わない。`ControlCommand` が届いたら
  失敗の `ControlResult` を返す。`PointListUpdate` は使わない。

### 4.4 送り手の認証

受付の Point を置く配備では、次の 2 つを**必須**とする。例外は、手元の検証用のスタックだけである。

- gateway id ごとのクライアント証明書（CN = gateway id）で接続する。
- BOS 側で、`GRPC_INGRESS_REQUIRE_GATEWAY_IDENTITY=true`（ConnectorWorker）と
  `GRPC_EGRESS_REQUIRE_GATEWAY_IDENTITY=true`（GatewayBridge）を設定する。どちらも既定は無効。

設定の手順は [oss-gateway-security-ops.md](../operations/oss-gateway-security-ops.md) に従う。

## 5. 読む側（ワークオーダーシステム）の手順

1. **権限:** client credentials のトークンに、受付の Point の read 権限を付ける（#667 以降、アプリのトークンは
   持っている権限の分しか許されない。`docs/operations/keycloak-permission-mapping.md`）。読む Point の一覧は
   設定で持つ。
2. **変化を知る:** `TelemetryNotificationService.WatchLatest(point_ids)` で通し番号を受け取る（1 本のストリームで
   1〜100 Point。超えるならストリームを分ける）。`LatestValueEvent` には `data` が無いので、これは合図として使う。平文の
   HTTP の口では gRPC-web で呼ぶ（通常の gRPC クライアントでは接続できなかった、§8）。ストリームは 5 分か、
   トークンの期限で閉じるので、閉じたら張り直す。
3. **要約を読む:** `GET /api/v1/telemetries/query?pointId=B1-INQUIRY&latest=true` で、最新の `data`
   （JSON 文字列）を読む。
4. **取りこぼしを埋める:** 最大の番号だけでなく、まだ受け取っていない番号（欠番）を **Point ごとに**覚えておく。欠番があれば、
   `GET /api/v1/telemetries/query?pointId=B1-INQUIRY&start=…&end=…`（`granularity=raw`）で、間の受付を取り直す。
   - 最新値の置き場は `HOT_STORE_COALESCE_MS`（既定 100 ms）のうちの値を 1 つにまとめる。`WatchLatest` も、
     読む側が遅れると間の値を飛ばす。そのため、番号が飛ぶことは正常に起こる。
   - 期間指定は、Parquet lake と、まだ書き出していない直近の分を合わせて返す。直近の分の読み取りに失敗すると
     lake の分だけが返るので、見つからない番号は、少し待ってから取り直す。Portal がまだ送り直している途中の
     こともある。
   - 送る側は受付から 7 日以内は送り直すことがある（§4.1）ので、欠番はそれより長く（目安 8 日）探す。
   - **`end` には現在時刻を指定する。** #722 の修正を含まない版では、現在より先にすると、まだ書き出していない直近の受付が、エラーも印もなく欠ける
     ことがある。15 分以上先なら、直近の受付は 1 件も返らない（既定の設定の場合）。
   - 同じく #722 の修正を含まない版では、`end` を過去 15 分以内にすると、`end` より後の受付が混ざることがある。範囲外の受付も `receiptNo` で除けば
     害は無い。
   - 応答に `X-Partial-Result: true` が付いたら、期間を分けて取り直す。
5. **重複を除く:** 受付の Point と `receiptNo` の組で除く。受付番号はビルごとの番号なので、`receiptNo` だけでは別のビルの
   受付と取り違える。同じ受付が 2 回届いても、1 件として処理する。
6. **詳細を得る:** 本文と申請者の連絡先（メールアドレス）は、Portal の API に、ビルの業務 ID と受付番号（`receiptNo`）の
   組で照会する。返るのは、Portal が許可したクライアントで、かつそのビルを読めるときだけである。API の仕様は
   Portal 側を正とし、ここには写さない。

## 6. BSSP の試験との分離

試験の受付は、試験用のツイン（試験の名前空間のビルと受付の Point）に送る。本番のワークオーダーシステムは
本番の Point しか読まないので、試験の要求が実際の作業員に届くことは構造上ない。試験でも、
受付の Point を §5 の手順で読むのはワークオーダーシステムで、シミュレータは読まない（#703 の決定）。

gRPC の取り込みで run context の検証（ADR-0012）を有効にしている配備では、フレームに run の claim を付けられる。

## 7. 来訪について

来訪の予約・入館許可は別のシステムの責務とし、この文書の範囲外とする（IF-BSSP-026）。

## 8. 検証の記録（2026-12-22）

`docker-compose.oss.yaml` のスタックを #721 のブランチで立ち上げ、§3 のひな形に沿った受付の Point を置いて、
grpcurl を送り手にして確かめた。以下は当時の結果である。当時は、Portal の BOS アダプタとワークオーダーシステムの
実装がまだ無かった（その後、どちらも実装された）。

| 確かめたこと | 結果 |
|---|---|
| 受付の Point に 2 件送り、`/telemetries/query` で `data` 付きで読み返す | 2 件とも読めた。`latest=true` は後の 1 件を返した |
| `sbco:interval "0"` の Point の判定 | `NotMonitored`。Point のヘルスイベントは出ない。画面は「判定対象外」 |
| 1 つの gateway id の下の、フロア用・テナント用の受付の Point に別々の通し番号で送る | 混ざらずに読めた |
| 番号 1 → 3 → 2 の順に送る | `latest=true` は 3 のまま戻らない。期間指定では 1・2・3 がそろい、欠番を回収できる |
| 同じ Point・番号・timestamp で送り直す | 書き出しの前は 2 件、書き出した後は 1 件 |
| 書き出し前の値を、`end` を現在より先にして読む（送信から 77 秒後） | 13 分先までは読めた。14 分先と 16 分先では欠けた（#722 の修正前） |
| 所有しない gateway id、ツインに無い Point で送る | `accepted` は 0 |
| `WatchLatest` で 3 つの受付の Point を同時に読む | gRPC-web で最初の値を 3 件とも受け取れた。変化の通知は未確認 |
| 接続を張らない gateway id | `gateway_offline`（critical）が起票され、解消しない |
| `Connect` を開いて `Hello` を送り、開いたままにした gateway id | 「接続中」になり、開いていた `gateway_offline` は約 4 分で解消した |

## 9. 残る確認

- Kubernetes の配備で、gateway id ごとのクライアント証明書（§4.4）を Portal に配る手順の動作確認。配る方法は Portal の Helm chart に用意済みで、実際のクラスタではまだ確かめていない。

## 関連

- #703（gutp-building-os-ri）、tenant-portal#369、BSSP ADR-002・IF-BSSP-014-SERVICE / 010
- tenant-portal ADR-0017 と BOS-12 草案（Redis Streams 経由の案。この文書の方式で置き換える）
- ADR-0004（ゲートウェイの接続状態）、ADR-0005（警報モデル）、ADR-0006（非数値の値）、ADR-0012（run context）、#720（周期なしの点を判定から外す）
- `docs/guides/gateway-onboarding-checklist.md`（gateway の登録の手順）
