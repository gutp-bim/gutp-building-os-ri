# Parquet レイクの保持運用（RustFS / #492）

`LAKE_RETENTION_DAYS` の既定は **`0`（無期限）** です。Parquet レイク（MinIO 互換ストア上のバケット
`cold`）は、設定しない限り自動では失効せず、**ディスク使用量は取り込みに比例して増え続けます**。
保持期間は運用者が決めて設定してください。方法は次の 2 つです。

- **自動失効（推奨）**: `LAKE_RETENTION_DAYS=N` を設定し、ストアの lifecycle（ILM）で N 日より古い
  オブジェクトを消す（下記「保持期間を設定する」）。
- **手動削除**: 既定の `0` のまま容量を監視し、古いデータを手で消す（下記「容量の監視」「古いデータの手動削除」）。

## 保持期間を設定する

**前提**: RustFS **1.0.1 以降**（OSS の compose は `rustfs/rustfs:1.0.7` に固定）。RustFS 1.0.0 は
lifecycle ルールのあるバケットで `x-amz-expiration` ヘッダを不正な形式（RFC 3339）で返し、AWS SDK の版に
よっては `PutObject` / `GetObject` / `HeadObject` が例外になりました（#492、upstream 修正は rustfs/rustfs#8057）。
1.0.0 のままなら `0` を保ってください。本番 IaC の MinIO（`opentofu/modules/minio`）は RustFS ではないため
この前提の対象外です。

1. **先にバックアップ**を取ります（[oss-backup-restore-runbook.md](oss-backup-restore-runbook.md)）。
   ルールを付けた時点で、**N 日より古いオブジェクトはすぐに削除の対象になります（取り消し不可）**。
   どのくらい消えるかは `mc rm --recursive --force --older-than <N>d --dry-run bos-oss/cold` で事前に確認できます。
2. ConnectorWorker（`lake` ロール、または `all`）の環境に設定します。例: `.env` に `LAKE_RETENTION_DAYS=365`。
   ロールを分けている場合（`docker-compose.roles.yaml`）は `lake` に設定します。
3. ConnectorWorker を再起動します。`LakeRetentionHostedService` が起動時に、固定の rule id
   `building-os-lake-retention` でバケット全体のルールを置き換えます（ログ:
   `Applied lake retention ILM: objects in 'cold' expire after 365d`）。
4. 確認します。
   ```bash
   mc ilm rule ls bos-oss/cold
   # 個々のオブジェクトの失効予定（expiry-date は HTTP-date、翌日 0:00 UTC に切り上げ）
   aws s3api head-object --endpoint-url http://localhost:9000 --bucket cold --key <key> --query Expiration
   ```

- **削除は RustFS のバックグラウンドのスキャナーが行います**。失効予定を過ぎてから実際に消えるまで、
  スキャンの周期ぶん遅れることがあります。実測（2026-12-19、RustFS 1.0.7 の既定設定、単一ノード、#492）では、
  失効予定（00:00 UTC）から長くても約 20 分後に削除され、ルールの無いバケットのオブジェクトは残りました。
- `LAKE_RETENTION_DAYS` を `0`（または未設定）に戻して再起動すると、ルールは削除され、以後は失効しません
  （すでに消えたオブジェクトは戻りません）。
- 複数のレプリカで同じ値を設定するのは安全です（同じルールに収束します）。異なる値を設定しないでください。
- RustFS のテスト用の設定 `RUSTFS_ILM_DEBUG_DAY_SECS`（1 日の長さを短縮する）は、**本番では絶対に設定しない**
  でください。統合テスト（`RustFsLifecycleExpiryTest`）が実削除の確認にだけ使います。

## 容量の監視

```bash
mc alias set bos-oss http://localhost:9000 \
  "${MINIO_ROOT_USER:-buildingos}" "${MINIO_ROOT_PASSWORD:-buildingos123}"   # 初回のみ
mc du bos-oss/cold                      # 合計サイズ
mc ls --recursive --summarize bos-oss/cold | tail -3   # オブジェクト数と合計
```

ホスト側のボリューム使用率（`minio_data`）も併せて監視し、**空きが 20% を切る前**に下記を実施します。
目安は [oss-warm-parquet-kpi.md](oss-warm-parquet-kpi.md) の bytes/row から見積もります。

## 古いデータの手動削除

保持日数 N（例: 365）より古いオブジェクトを削除します。**削除は不可逆**です。先に
[バックアップ](oss-backup-restore-runbook.md)（`mc mirror`）を取り、必ず `--dry-run` で対象を確認します。

```bash
# 1. 対象の確認（削除しない）
mc rm --recursive --force --older-than 365d --dry-run bos-oss/cold

# 2. 実行
mc rm --recursive --force --older-than 365d bos-oss/cold
```

- `--older-than` はオブジェクトの更新時刻（≒ 書き込み・compaction 時刻）で判定します。パーティション
  （`building_id=…/year=…/month=…/day=…/hour=…/`）の時刻と最大で compaction の遅延ぶん（settle 30 分 +
  周期）ずれますが、保持の用途では無視できます。
- 削除は compaction と競合しません（settle 済みの hour だけが対象。直近の hour は残ります）。
- 実行頻度は月 1 回程度で十分です。cron 化する場合も `--dry-run` の結果をログに残してください。
- 削除後も API は削除済み期間の `GET /api/v1/telemetries/query` を空で返します（エラーにはなりません）。

> 手順は mc の仕様に基づきます。初回は RustFS 上で `--dry-run` の出力を確認してから実行してください
> （mc 依存ツールが RustFS で別の不具合を起こす例: #491）。`mc` が使えない場合は、AWS CLI の
> `aws s3 rm --recursive --endpoint-url …` とパーティションのプレフィックス指定で同等のことができます。

## RustFS 1.0.0 で `LAKE_RETENTION_DAYS` を設定してしまった場合

1. ConnectorWorker を止め、`LAKE_RETENTION_DAYS=0`（または未設定）に戻すか、RustFS を 1.0.1 以降に上げます。
2. 1.0.0 のまま戻す場合は、バケットの lifecycle ルールを削除します（`LakeRetentionHostedService` の rule id は固定）:
   ```bash
   mc ilm rule ls bos-oss/cold
   mc ilm rule rm --all --force bos-oss/cold
   ```
3. ConnectorWorker を再起動し、`mc ls bos-oss/cold` と `GET /api/v1/telemetries/query` で読み書きが
   戻ったことを確認します。
