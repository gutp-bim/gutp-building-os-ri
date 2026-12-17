# アップグレード Runbook（#163）

Building OS OSS を**バージョン間でアップグレード**する手順。スキーマ（EF Core / Parquet レイク /
proto）互換の考え方、無停止アップグレードの順序、ロールバックを1ページに集約する。

> **検証状況**: 1.0.0-rc.3 の準備で、Docker Compose の OSS スタックを使い **rc.2 ↔ rc.3 のアップグレード /
> ロールバックを実機で通しました**（2026-10-03、結果は [§3.5](#35-docker-compose-rc2--rc3-のドリル結果)）。
> 範囲は**アプリ層（API / worker / bridge / web と EF マイグレーション）**です。**未検証**: オブジェクト
> ストア（MinIO → RustFS）の巻き戻し、本番規模のデータ量、Kubernetes / ArgoCD での実施。本番採用前に
> ステージングで一度ドライラン（旧→新→ロールバック）してください。

関連: [oss-backup-restore-runbook.md](oss-backup-restore-runbook.md)（前段のバックアップ）,
[oss-production-deployment.md](oss-production-deployment.md), [argocd-gitops-guide.md](argocd-gitops-guide.md),
[oss-tier-architecture.md](../architecture/oss-tier-architecture.md)。

---

## 0. 大原則

1. **アップグレード前に必ずバックアップ**（[oss-backup-restore-runbook.md](oss-backup-restore-runbook.md)）。
   特に PostgreSQL は EF Core マイグレーションで**前進的に変更**されるため、切り戻しにはダンプが要る。
2. **スキーマ変更は expand → migrate → contract の2段階**で入れる（下記 §2）。1リリースで「追加」、
   数リリース後に「削除」。これで新旧アプリが同一 DB を共有する無停止ロールアウトが安全になる。
3. **データストアは後方互換を保つ**：Parquet レイクは immutable append（既存オブジェクトは書き換え
   ない）、proto は additive-only（フィールド番号の再利用・削除をしない）。

---

## 1. マイグレーションの適用点

- **PostgreSQL / EF Core**: API Server 起動時に `dbContext.Database.Migrate()` を実行
  （`DotNet/BuildingOS.ApiServer/Startup/Startup.cs`）。**新イメージの API が起動した時点で保留
  マイグレーションが自動適用**される。マイグレーション定義は
  `DotNet/BuildingOS.Shared/Migrations/`。
  - 適用は API のセッションプール経由ではなく `POSTGRES_MIGRATION_CONNECTION_STRING`
    （`building-os.pgbouncer-session`、セッションプール）を使う。
- **Parquet レイク**: スキーマ移行の仕組みは持たない。**append-only**（`part-*.parquet` /
  `compact-*.parquet` は決定的命名で上書き、既存は不変）。列を増やす変更は「読み手が旧オブジェクトの
  欠損列を許容できる」形（nullable 追加）に限る。破壊的なレイクスキーマ変更が必要なら別途バック
  フィル（[oss-lake-backfill-runbook.md](oss-lake-backfill-runbook.md) と同型の CLI 移行）。
- **proto（gRPC / NATS 契約）**: `.csproj` がビルド時にコンパイル。互換は**運用規約**で担保
  （フィールド番号を再利用/削除しない、必須化しない）。破壊的変更検出ゲート（`buf breaking`）は
  nexus-gateway 側に先行例があり、BOS へ導入するのは #163 のフォロー項目。

---

## 2. スキーマ変更の expand-contract（無停止の要）

破壊的に見える変更も2段階に割れば無停止で入る:

| 変更 | Expand（今回のリリース） | Contract（数リリース後） |
|---|---|---|
| 列追加 | nullable で追加。新コードのみ書き込む | （不要） |
| 列削除 | まず新コードが**読まなくする** | 実際に drop するマイグレーション |
| 列リネーム | 新列を追加し二重書き込み | 旧列を drop |
| NOT NULL 化 | まず全行を埋めるバックフィル + デフォルト | 制約を付与 |

原則: **ある1マイグレーションは、その時点で動いている旧アプリを壊してはならない**（ロールアウト中は
新旧が混在するため）。

---

## 3. アップグレード手順（GitOps / Kubernetes）

配信は ArgoCD。イメージタグは `argocd/values/<env>.yaml` に短 SHA で書かれ、Git にコミットバックすると
Argo が検知して同期します（`.github/workflows/argocd-image-update.yml`、`docs/operations/argocd-gitops-guide.md`）。

1. **バックアップ**（§0-1）。
2. リリースノート/マイグレーション差分を確認（`DotNet/BuildingOS.Shared/Migrations/` の新規、proto 差分、
   レイクスキーマ差分）。expand-contract 規約（§2）に反していないか。
3. 新イメージをレジストリへ push（`harbor-push` → `argocd-image-update` が values を更新）。
4. Argo 同期。**API Server の起動で EF マイグレーションが自動適用**される。
   - ローリング更新中は新旧 Pod が同一 DB を共有 → §2 の expand 段階なら安全。
5. `GET /health`（API）/ `GET /health/ready`（connector-worker、NATS 接続）で readiness を確認。
6. 検証（§5）。

### REST API の版とデプロイ順（ADR-0008、#507）

web-client は **`/api/v1` だけ**を呼ぶ。`/api/v1` を持たない API Server（#507 より前）と組み合わさると、UI の
API 呼び出しがすべて 404 になる。したがって:

- **API Server を先に**更新し、ready になってから web-client を更新する。`argocd-image-update` は両方のタグを
  同じコミットで更新するため、同期直後のロールアウト中だけ新 web-client が旧 API Server に当たる時間が
  生じうる（数分。ADR-0008 で許容と判断）。停止を避けたい環境では、web-client の Application の同期を
  一時的に止め（Argo CD の手動同期）、API Server が ready になってから同期する。
- 旧パス（`/buildings`、`/api/Groups` など）は API Server 側で `/api/v1` に書き換えられるので、外部
  アプリ・スクリプトは更新しなくても動く（応答に `Deprecation` が付く）。旧パスの利用状況は
  `building_os.api.legacy_requests{root}` で確認する。

### テレメトリの建物キーがトポロジー由来になる（#527）

ConnectorWorker の gRPC ingress は、テレメトリの `building`（Parquet レイクのパーティションキー
`building_id=…`）を、Point の `sbco:building` リテラルではなく **トポロジー（`hasPart` / `locatedIn` /
`hasPoint`）で到達した Building の `sbco:id`** から決めるようになった。トポロジーで建物に届かない Point
だけが従来どおりリテラルを使う。

- リテラルとトポロジーが食い違う Point（古い値が残っている等）は、更新後のテレメトリから**別の
  `building_id=` パーティション**に入る。食い違う Point の件数とサンプルは、ConnectorWorker が
  メタデータを読み込むたびに `placed point(s) whose sbco:building literal names a different building`
  の警告ログで出す。更新前にこのログ（または twin の `sbco:building` と所属建物の比較）で件数を確認する。
- **読み取り側（API Server）。** レイクの読み取りは Point の建物を学習して走査する建物を絞る（#273）。
  これは「Point の建物は変わらない」前提なので、**「パーティションキーが変わった時刻」**を記録し、
  その時刻（+1 時間の猶予：ingress のメタデータキャッシュと flush が追いつくまで）より前から始まる
  期間の読み取りは、絞り込まず、学習にも使わない。記録はレイクのバケット（`cold/_meta/partition-keys-changed-at`）
  にあるので、すべてのレプリカと再起動後にも効き、保持期間（`LAKE_RETENTION_DAYS`）で古いデータと一緒に消える。
  - **記録のしかた：** `POST /api/v1/system/lake/point-buildings/reset`（管理者）。twin の取り込みを適用した
    とき、API Server が空の OxiGraph に seed を入れたときは自動で記録される（建物が実際に変わったかは
    見ないので、取り込みのたびに、その時刻より前から始まる読み取りは 1 時間以上の間、絞り込まれない）。また、記録後の期間の読み取りが 1 つの Point を 2 つの建物（建物の無い行は
    `unknown` として数える）で見つけたら、警告ログ（`has telemetry under more than one building partition`）と
    `building_os.lake.point_building_conflicts` を出し、その時点を自動で記録する。
  - **#527 への更新手順：** 食い違う Point がある（上の ConnectorWorker の警告が出る）場合は、ConnectorWorker を
    更新した後に上の API を 1 回実行する。
  - **費用：** 記録した時刻より前から始まる読み取りは全建物を走査する（#273 以前の挙動）。それ以降だけの
    読み取りは従来どおり絞り込まれる。
  - **残る制約：** 記録せずにキーが変わった場合（twin を API・seed 以外の経路で変えた等）、検出されるまでの
    間は、変更をまたぐ読み取りが片側の建物の行を落としうる。最新値（Hot KV が取れないときの予備の経路）も、
    その間は古い建物の最後の値を返しうる。
- compaction / ロールアップ / バックフィルの単位は建物ごとなので、食い違う Point の切り替え前後の
  データは別々の建物単位で処理される（データは失われない）。建物単位の保持やバックフィルを運用している
  場合は、切り替え前の期間を旧建物 ID で扱うこと。

### compose（単一ホスト）での等価

```bash
# 1) バックアップ  2) 新イメージ pull  3) 再作成（API 起動でマイグレーション適用）
docker compose -f docker-compose.oss.yaml pull
docker compose -f docker-compose.oss.yaml up -d
docker compose -f docker-compose.oss.yaml logs -f building-os.api   # マイグレーション適用ログを確認
```

---

## 3.5 Docker Compose: rc.2 → rc.3 のドリル結果

2026-10-03、同じボリューム（PostgreSQL / OxiGraph / オブジェクトストア）の上で、アプリのイメージだけを
入れ替えて実施した（rc.2 は `v1.0.0-rc.2` のソースからビルド、rc.3 は候補 `main`）。インフラ（NATS /
PostgreSQL / OxiGraph / Keycloak / オブジェクトストア）は**全段階で rc.3 の compose**（オブジェクトストアは RustFS）で、
rc.2 の MinIO は使っていない（下記）。各段階で、API の
`/health`、web の応答、`buildings` 一覧、テレメトリの最新値、点制御（`POST …/points/{id}/control` → worker が
`completed: Success`）を確認した。

| 段階 | 構成 | 結果 |
|---|---|---|
| 1 | rc.2（api / worker / bridge / web） | 全項目 OK。EF マイグレーション 4 件 |
| 2 | **バックエンドだけ rc.3**（web は rc.2 のまま） | 全項目 OK。**EF マイグレーション 8 件に自動適用**。旧 web が呼ぶ旧パスは `Deprecation` ヘッダ付きで応答 |
| 3 | web も rc.3（フル rc.3） | 全項目 OK |
| 4 | **rc.2 へロールバック**（rc.3 のスキーマに対して rc.2 のアプリ） | 全項目 OK（expand のみなので旧アプリは新スキーマで動く） |
| 5 | 再び rc.3 | 全項目 OK |

分かったこと:

- **API を先、web を後**（段階 2 → 3）でアップグレードしても途切れない。逆順（API のロールバックを先にしない）は
  [§4](#4-ロールバック)のとおり。
- rc.3 の API は旧パス（`/buildings`、`/api/Groups` など）を `/api/v1` に書き換えて受け付ける。8 本の代表パス
  （`/buildings`、`/floors`、`/points/{id}`、`/telemetries/query`、`/resources/search`、`/api/Groups`、
  `/api/system/status`、`/api/MyResources`）がすべて 200 + `Deprecation` ヘッダだった。
- 旧バージョンが書いた Parquet は新バージョンから読め、**rc.3 の compaction が rc.2 の worker の part も
  まとめられた**（`hour=02` の 25 part → `compact-*.parquet`、compaction 後の query も整合。
  [リリースチェックリスト](release-checklist.md)の実施記録）。

**rc.2 の compose はもう丸ごとは再現できない**: rc.2 の `docker-compose.oss.yaml` が使う
`minio/minio:RELEASE.2025-09-07…` は Docker Hub から削除済みで、`quay.io/minio/minio` でも取得できない。
rc.3 のオブジェクトストアは RustFS で、**ディスク上の形式は MinIO と互換がない**。したがって:

- rc.2 の MinIO データを残したまま上げるなら、先に `scripts/migrate-minio-to-rustfs.sh` で移行する
  （CLAUDE.md の「Local Development Services」参照）。`minio_data` をそのまま RustFS に載せ替えても読めない。
- 移行後に rc.2 の compose へ戻すことはできない。戻すのは**アプリのイメージだけ**（上の段階 4）で、
  オブジェクトストアは RustFS のまま。**移行前に必ずバックアップ**（[oss-backup-restore-runbook.md](oss-backup-restore-runbook.md)）。
- RustFS 1.0.0 では `LAKE_RETENTION_DAYS` を 0 に保つ。1.0.1 以降（compose は 1.0.7）なら保持期間を設定できる（[oss-lake-retention-runbook.md](oss-lake-retention-runbook.md)）。

---

## 3.6 Docker Compose: RustFS 1.0.0 → 1.0.7（#492）

`building-os.minio` のイメージを `rustfs/rustfs:1.0.0` から `1.0.7` に上げます。既存の `rustfs_data` ボリュームは
そのまま使えます。

1. **バックアップ**を取ります。オブジェクトストアを止めてボリュームを丸ごと固めるのが確実です:
   ```bash
   docker compose -f docker-compose.oss.yaml stop building-os.connector-worker building-os.minio
   docker run --rm -v <project>_rustfs_data:/data:ro -v "$PWD":/backup alpine:3.20 \
     sh -c 'cd /data && tar czf /backup/rustfs_data-1.0.0.tgz .'
   ```
2. 新しい compose で `docker compose -f docker-compose.oss.yaml up -d` します。
3. `mc ls --recursive --summarize bos-oss/cold` のオブジェクト数と、`GET /api/v1/telemetries/query` で更新前の期間が
   読めることを確かめます。
4. 保持期間を使う場合は、ここで `LAKE_RETENTION_DAYS` を設定します（[oss-lake-retention-runbook.md](oss-lake-retention-runbook.md)）。

**ドリル結果（2026-12-17、単一ノード）**: 1.0.0 で書いたレイク（19 オブジェクト）を 1.0.7 で開くと、全オブジェクトの
SHA-256 が一致した。1.0.7 で `LAKE_RETENTION_DAYS=365` を設定し、nexus-gateway から取り込んだところ、書き込み・
compaction（1.0.0 で書いた 12 parts の統合を含む）・前日と当日のクエリが通った。

**ロールバック**: 同じボリュームを 1.0.0 で開き直せること（1.0.7 で書いたオブジェクトも含めて SHA-256 一致）を
確認済み。ただし 1.0.0 はルールのあるバケットで不正な `x-amz-expiration` を返すため、**先に
`LAKE_RETENTION_DAYS=0` にして ConnectorWorker を再起動し、ルールを外してから**イメージを戻してください。
開けない場合は、手順 1 のバックアップを空のボリュームに展開して戻します（展開して読めることも確認済み）。

## 4. ロールバック

- **REST API の版（ADR-0008）**: ロールバックは**デプロイと逆順**。web-client を先に戻し、その後で
  API Server を戻す。**API Server だけを #507 より前へ戻さない**こと（新 web-client の呼び出しがすべて
  404 になる）。
- **アプリ（コード）**: ArgoCD は Git が正本。`argocd/values/<env>.yaml` のイメージタグを**前のタグへ
  revert してコミット**すれば Argo が旧バージョンへ同期する。compose なら旧タグで `up -d`。
- **DB マイグレーション**: EF の前進的変更は**自動では戻らない**。
  - expand 段階の変更（nullable 追加等）は旧コードでも無害なので、**アプリだけ戻せばよい**（DB は前進の
    まま放置して安全）。これが expand-contract を守る最大の理由。
  - contract（drop 等）まで進めた後に戻す必要が出たら、**バックアップからのリストア**
    （[oss-backup-restore-runbook.md](oss-backup-restore-runbook.md) §3）が唯一確実。だから contract は
    「新バージョンが十分安定してから」入れる。
- **Parquet レイク / proto**: append-only / additive-only を守っていれば、旧バージョンは新オブジェクト・
  新フィールドを無視して動き続けられる（ロールバック不要）。

---

## 5. 検証チェックリスト

- [ ] API 起動ログに保留マイグレーションの適用完了が出て、例外がない。
- [ ] `GET /health`（API 200）/ `GET /health/ready`（connector-worker 200 = NATS Open）。
- [ ] 主要フロー: `/resources` 表示、`GET /api/v1/telemetries/query?...&latest=true`、制御 1 件が成功。
- [ ] web-client のブラウザ開発者ツールで、API 呼び出しが `/api/v1/…` へ飛び 404 が出ていない。
- [ ] ローリング更新中にエラー率・レイテンシが跳ねていない（Prometheus/Grafana を使う場合）。
- [ ] `point_control_audit` に新規行が記録される（制御の end-to-end 生存確認）。

---

## 6. 既知の制約 / 未検証

- 実機ドリルは **Compose のアプリ層（rc.2 ↔ rc.3）まで**（[§3.5](#35-docker-compose-rc2--rc3-のドリル結果)）。
  オブジェクトストア（MinIO → RustFS）の巻き戻し、本番規模のデータ、Kubernetes / ArgoCD での実施は未検証。
  手順はマイグレーション適用点（`Startup.cs`）・ストリーム契約・ArgoCD 配信（`argocd/values`）に基づく。
  **本番採用前にステージングでドライラン**してください。
- proto の破壊的変更検出（`buf breaking`）ゲートは BOS 未導入（nexus-gateway に先行例）。導入までは
  proto 互換はレビューで担保。#163 のフォロー項目。
- 大規模データでのマイグレーション所要時間（長時間ロック等）は本 Runbook の対象外（大規模評価 #163）。
