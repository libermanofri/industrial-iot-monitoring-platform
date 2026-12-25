import { api, grafanaUrl, type SiteApi, type WindowStats } from "../api";
import { Card, Empty, ErrorBanner, FreshnessPill, Kpi, Loading, Pill, Table, td, th } from "../components/ui";
import { fmtDateTime, fmtNumber } from "../format";
import { usePolling } from "../usePolling";

const ms = (w: WindowStats) => (w.average === null ? "—" : `${fmtNumber(w.average)} / ${fmtNumber(w.max)}`);

export function TelemetryHealthPage({ calls, isAdmin }: { calls: SiteApi; isAdmin: boolean }) {
  const health = usePolling((s) => calls.telemetryHealth(s), 2500);
  if (health.loading && !health.data) return <Loading label="Loading telemetry health…" />;
  const h = health.data;
  if (!h) return <ErrorBanner message={health.error ?? "No data"} />;
  const devices = h.devices;
  const sum = (pick: (c: (typeof devices)[number]["counters"]) => number) => devices.reduce((n, d) => n + pick(d.counters), 0);
  const invalidNow = h.devices.filter((d) => d.invalidMetrics.length > 0).length;
  const missing = sum((c) => c.missingSamples);

  return (
    <div className="space-y-5">
      {health.error && <ErrorBanner message={health.error} />}
      <div className="grid grid-cols-2 gap-3 md:grid-cols-3 xl:grid-cols-6">
        <Kpi label="Message rate" value={fmtNumber(h.messagesPerSecond, 2)} unit="/s" hint="last 60 s, all devices" />
        <Kpi label="Live devices" value={`${h.devicesOnline} / ${h.devicesTotal}`} tone={h.devicesOnline === h.devicesTotal ? "ok" : "warn"} />
        <Kpi label="Invalid now" value={invalidNow} tone={invalidNow > 0 ? "warn" : "ok"} hint="devices with untrusted readings" />
        <Kpi label="Missing samples" value={missing} hint={`${sum((c) => c.sequenceGaps)} gaps · ${sum((c) => c.outOfOrderSamples)} out of order`} />
        <Kpi label="Duplicates" value={sum((c) => c.duplicates)} hint="ignored, stored only once" />
        <Kpi label="Late samples" value={sum((c) => c.late)} hint="history only, never live" />
      </div>

      <Card title="Telemetry per device" actions={isAdmin ? <a href={grafanaUrl()} target="_blank" rel="noreferrer" className="text-sm font-medium text-sky-300 hover:underline">Trends and percentiles in Grafana ↗</a> : undefined}>
        <Table>
          <thead><tr>
            <th className={th}>Device</th><th className={th}>Freshness</th><th className={th}>Validity</th><th className={th}>Rate</th>
            <th className={th}>Modbus poll ms (avg / max)</th><th className={th}>Sample age ms (avg / max)</th>
            <th className={th}>Invalid</th><th className={th}>Gaps (samples)</th><th className={th}>Duplicates</th><th className={th}>Late</th>
          </tr></thead>
          <tbody>
            {h.devices.map((d) => (
              <tr key={d.deviceId}>
                <td className={td}>{d.displayName}<div className="font-mono text-xs text-slate-500">{d.deviceId}</div></td>
                <td className={td}><FreshnessPill freshness={d.freshness} /><div className="num mt-1 text-[11px] text-slate-500">{fmtDateTime(d.lastSeenAt)}</div></td>
                <td className={td}>{d.freshness === "Missing" ? "—" : d.invalidMetrics.length === 0 ? <Pill tone="ok">Good</Pill> : <Pill tone="warn">Invalid: {d.invalidMetrics.join(", ")}</Pill>}</td>
                <td className={`${td} num`}>{fmtNumber(d.messagesPerSecond, 2)} /s</td>
                <td className={`${td} num`}>{ms(d.pollDurationMs)}</td>
                <td className={`${td} num`}>{ms(d.sampleAgeMs)}</td>
                <td className={`${td} num`}>{d.counters.invalidMeasurements}</td>
                <td className={`${td} num`}>{d.counters.sequenceGaps} ({d.counters.missingSamples}){d.counters.lastSequenceGapAt && <div className="text-[11px] text-slate-500">last {fmtDateTime(d.counters.lastSequenceGapAt)}</div>}</td>
                <td className={`${td} num`}>{d.counters.duplicates}</td>
                <td className={`${td} num`}>{d.counters.late}</td>
              </tr>
            ))}
          </tbody>
        </Table>
        <p className="mt-3 text-xs text-slate-500">
          Rates and durations cover the last {h.windowSeconds} s; counters are totals. Sample age is the time from reading the device to receipt by the backend:
          it includes gateway processing, buffering and any clock difference, so it is not pure network latency. A gap is an observation, not proof of permanent loss.
        </p>
      </Card>
      {isAdmin && <Infrastructure />}
    </div>
  );
}

/** Shared by all sites, therefore visible to administrators only. */
function Infrastructure() {
  const status = usePolling((s) => api.infrastructure(s), 2500);
  const events = usePolling((s) => api.infrastructureEvents(s), 5000);
  const i = status.data;
  return (
    <Card title="Shared platform (all sites)">
      {status.error && <div className="mb-3"><ErrorBanner message={status.error} /></div>}
      {i && (
        <dl className="grid grid-cols-2 gap-x-6 gap-y-2 text-sm md:grid-cols-5">
          {([["MQTT connection", <Pill tone={i.mqttConnected ? "ok" : "crit"}>{i.mqttConnected ? "Connected" : "Disconnected"}</Pill>],
            ["Queue depth", i.queueDepth], ["Queue wait ms (avg / max)", ms(i.queueWaitMs)],
            ["Processing ms (avg / max)", ms(i.processingMs)], ["Database write ms (avg / max)", ms(i.databaseWriteMs)]] as const).map(([k, v]) => (
            <div key={k}><dt className="text-xs text-slate-400">{k}</dt><dd className="num mt-0.5 text-slate-100">{v}</dd></div>
          ))}
        </dl>
      )}
      <h3 className="mb-1 mt-5 text-xs font-semibold uppercase tracking-wider text-slate-400">Recent platform events</h3>
      {!events.data || events.data.items.length === 0 ? <Empty>No platform events.</Empty> : (
        <ul className="space-y-1 text-sm">
          {events.data.items.map((e) => <li key={e.id}><span className="num text-slate-500">{fmtDateTime(e.timestamp)}</span> {e.message}</li>)}
        </ul>
      )}
    </Card>
  );
}
