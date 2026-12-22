import { FreshnessBadge } from "@/components/telemetry/freshness-badge";
import { Button } from "@/components/ui/button";
import type { LatestValueStatus } from "@/lib/infra/grpc-client/use-latest-value";
import {
  DEFAULT_STALE_THRESHOLD_SECONDS,
  classifyPointFreshness,
} from "@/lib/telemetry/freshness";
import {
  hasNoPeriodicInterval,
  resolveStaleThresholdSeconds,
} from "@/lib/telemetry/freshness-threshold";
import type { TelemetryLatestSample } from "@/lib/telemetry/types";
import { formatResolvedValue } from "@/lib/telemetry/value";
import { resolveUnitLabel } from "@/lib/utils/helper/telemetry-helper";
import { ArrowPathIcon } from "@heroicons/react/24/outline";
import { useMemo } from "react";

const LIVE_LABEL: Record<Exclude<LatestValueStatus, "unavailable">, string> = {
  connecting: "自動更新に接続中…",
  live: "自動更新中",
  reconnecting: "自動更新が途切れています（再接続中）",
};

export function TelemetryHotData({
  hotData,
  hotLoading,
  onRefresh,
  onDownloadClick,
  scale = 1,
  unit,
  expectedIntervalSeconds,
  staleThresholdSeconds = DEFAULT_STALE_THRESHOLD_SECONDS,
  staleIntervalMultiplier,
  liveStatus,
}: {
  hotData: TelemetryLatestSample | null;
  /** #636: state of the latest-value push stream; omitted = no live indicator. */
  liveStatus?: LatestValueStatus;
  hotLoading: boolean;
  onRefresh: () => void;
  onDownloadClick: () => void;
  scale?: number;
  unit?: string;
  /** Expected telemetry interval (seconds, sbco:interval) driving this point's stale threshold (#183). */
  expectedIntervalSeconds?: number | null;
  /** Effective system-default stale threshold + multiplier (#183), from GET /api/telemetry/config. */
  staleThresholdSeconds?: number;
  staleIntervalMultiplier?: number;
}) {
  const displayHotData = useMemo(() => {
    if (!hotData) return "-";

    // #152: a string/boolean latest reading is shown as text (charts stay numeric-only). Scale, unit
    // and the enum-label mapping apply only to the numeric path. The value arrives already resolved
    // (the façade decodes the wire's discriminated shape), so there is nothing to re-derive here.
    const resolved = hotData.value;
    if (resolved.kind === "string" || resolved.kind === "boolean")
      return formatResolvedValue(resolved) ?? "-";
    if (resolved.kind === "none") return "-";

    // 単位ラベルの解決は resolveUnitLabel に一本化する。ここだけ IRI 表を直接引いていたため、
    // 同じページの健全性パネルが "°C" と出す値を最新値カードは "degC" と出していた（#460 レビュー）。
    return `${resolved.value * scale} ${resolveUnitLabel(unit) ?? ""}`;
  }, [hotData, scale, unit]);

  // Freshness of the latest sample, evaluated against the current time on each render. The stale
  // threshold is derived from this point's expected interval (`interval × N`, #183) with N a fixed
  // default (3), falling back to the default 300s when the twin has no expected interval. Making N /
  // the default threshold live per-role runtime settings is a follow-up (needs a non-admin read
  // surface). (Not wrapped in useMemo: `new Date()` is impure, so memoizing it is neither safe nor
  // worthwhile — the classify call is a single cheap comparison.)
  const thresholdSeconds = resolveStaleThresholdSeconds({
    expected: { point: expectedIntervalSeconds },
    multiplier: staleIntervalMultiplier,
    systemDefaultThresholdSeconds: staleThresholdSeconds,
  });
  const freshness = hotData?.t
    ? classifyPointFreshness(
        [
          {
            pointId: "",
            lastSeen: hotData.t,
            // #720: no periodic interval → shown as 判定対象外, never as stale.
            notMonitored: hasNoPeriodicInterval(expectedIntervalSeconds),
          },
        ],
        new Date(),
        thresholdSeconds,
      )[0]
    : null;

  return (
    <div className={"flex flex-col gap-2 grow-4"}>
      <div className={"flex justify-center"}>
        <div className="w-[300px] bg-white rounded-lg shadow relative flex items-center justify-center py-12">
          <div className="absolute top-2 right-4">
            <button
              onClick={onRefresh}
              disabled={hotLoading}
              className="text-gray-600 hover:text-gray-900 disabled:opacity-50"
            >
              <ArrowPathIcon
                className={`h-5 w-5 ${hotLoading ? "animate-spin" : ""}`}
              />
            </button>
          </div>
          <div className="text-center">
            <div className="text-4xl font-bold mb-2">{displayHotData}</div>
            <div className="text-gray-600">
              {hotData?.t && new Date(hotData.t).toLocaleString("ja-JP")}
            </div>
            {freshness && (
              <div className="mt-2 flex justify-center">
                <FreshnessBadge freshness={freshness} />
              </div>
            )}
            {liveStatus && liveStatus !== "unavailable" && (
              <div
                data-testid="hot-live-status"
                className="mt-2 flex items-center justify-center gap-1 text-xs text-gray-500"
              >
                <span
                  aria-hidden
                  className={`inline-block h-2 w-2 rounded-full ${
                    liveStatus === "live" ? "bg-green-500" : "bg-gray-300"
                  }`}
                />
                {LIVE_LABEL[liveStatus]}
              </div>
            )}
          </div>
        </div>
      </div>
      <div className="mt-4 flex justify-end">
        <Button onClick={onDownloadClick}>ダウンロード</Button>
      </div>
    </div>
  );
}
