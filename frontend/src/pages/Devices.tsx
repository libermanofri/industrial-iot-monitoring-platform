import { useState } from "react";
import type { Device, SiteApi } from "../api";
import { Button, Card, DeviceStatus, Empty, ErrorBanner, FreshnessPill, Loading, Pill, SeverityBadge, Table, td, th } from "../components/ui";
import { deviceTypeLabel, fmtAgo, fmtDateTime, fmtDuration, fmtMetric, humanize } from "../format";
import { usePolling } from "../usePolling";

const keyMetric: Record<string, [string, string]> = {
  ups: ["batteryPercentage", "%"],
  generator: ["state", ""],
  hvac: ["ambientTemperature", "°C"],
  electrical_panel: ["powerWatts", "W"],
  ip_camera: ["fps", "fps"],
  environmental_sensor: ["temperature", "°C"],
};

// Raw enum codes are shown via their decoded labels instead.
const hidden = new Set(["statusCode", "stateCode", "faultCode"]);
const badWhenTrue = new Set(["onBattery", "overload", "startFailure"]);
const badWhenFalse = new Set(["mainsAvailable", "coolingActive", "online", "streamActive", "available"]);
const boolTone = (k: string, v: boolean) =>
  badWhenTrue.has(k) ? (v ? "crit" : "ok") : badWhenFalse.has(k) ? (v ? "ok" : "crit") : v ? "info" : "neutral";

export function Devices({ calls, canManage }: { calls: SiteApi; canManage: boolean }) {
  const devices = usePolling((s) => calls.devices(s), 2000);
  const [selectedId, setSelectedId] = useState<string>();

  if (devices.loading && !devices.data) return <Loading label="Loading devices…" />;
  const list = devices.data ?? [];
  const selected = list.find((d) => d.deviceId === (selectedId ?? list[0]?.deviceId));

  return (
    <div className="space-y-5">
      {devices.error && <ErrorBanner message={devices.error} />}
      <Card title={`Field devices (${list.length})`}>
        {list.length === 0 ? <Empty>No devices are configured.</Empty> : (
          <Table>
            <thead>
              <tr><th className={th}>Device</th><th className={th}>Type</th><th className={th}>Location</th><th className={th}>Connection</th><th className={th}>Last communication</th><th className={th}>Key value</th><th className={th}>Alerts</th></tr>
            </thead>
            <tbody>
              {list.map((d) => {
                const [metric, unit] = keyMetric[d.deviceType] ?? ["", ""];
                const quality = d.quality[metric];
                const trusted = d.metricsAreLive && quality?.validity === "Good";
                const hasValue = d.metrics[metric] !== undefined;
                const isSelected = d.deviceId === selected?.deviceId;
                return (
                  <tr key={d.deviceId} onClick={() => setSelectedId(d.deviceId)} aria-selected={isSelected}
                    className={`cursor-pointer ${isSelected ? "bg-slate-800/60" : "hover:bg-slate-800/30"}`}>
                    <td className={td}>
                      <button className="text-left font-medium text-slate-100 hover:underline" onClick={() => setSelectedId(d.deviceId)}>{d.displayName}</button>
                      <div className="font-mono text-xs text-slate-500">{d.deviceId}</div>
                    </td>
                    <td className={td}>{deviceTypeLabel[d.deviceType] ?? d.deviceType}</td>
                    <td className={`${td} text-slate-300`}>{d.location ?? "—"}</td>
                    <td className={td}>
                      <DeviceStatus status={d.status} />
                      {d.maintenance && <div className="mt-1"><Pill tone="info" title={d.maintenance.reason}>Maintenance · {fmtDuration(d.maintenance.remainingSeconds)} left</Pill></div>}
                    </td>
                    <td className={`${td} num ${d.online ? "text-slate-300" : "text-red-300"}`}>{fmtAgo(d.secondsSinceLastSeen)}</td>
                    <td className={`${td} num ${trusted ? "text-slate-100" : "text-slate-500"}`}
                      title={trusted ? undefined : !hasValue ? "No valid value received yet" : d.metricsAreLive ? "Last good value: there is no valid current reading" : "Last known value: no current reading"}>
                      <span className={trusted || !hasValue ? "" : "line-through decoration-slate-600"}>{metric ? fmtMetric(d.metrics[metric], unit) : "—"}</span>
                      {quality?.unresolved && <div className="mt-1"><Pill tone="warn">Invalid reading</Pill></div>}
                    </td>
                    <td className={td}>{d.openAlerts > 0 && d.highestOpenSeverity ? <span className="inline-flex items-center gap-2"><SeverityBadge severity={d.highestOpenSeverity} /><span className="num text-slate-300">{d.openAlerts}</span></span> : <span className="text-slate-500">None</span>}</td>
                  </tr>
                );
              })}
            </tbody>
          </Table>
        )}
      </Card>
      {selected && <DeviceDetails device={selected} />}
      {selected && (canManage || selected.maintenance) && <MaintenancePanel key={selected.deviceId} calls={calls} device={selected} canManage={canManage} onChange={devices.refresh} />}
    </div>
  );
}

function DeviceDetails({ device: d }: { device: Device }) {
  // Trusted values AND everything whose quality is known: a metric that never had a valid reading has no value, but must be visible.
  const metrics = [...new Set([...Object.keys(d.metrics), ...Object.keys(d.quality)])].filter((k) => !hidden.has(k) || d.quality[k]?.unresolved);
  return (
    <Card title={`${d.displayName} · live telemetry`} actions={<DeviceStatus status={d.status} />}>
      {!d.metricsAreLive && (
        <div role="alert" className="mb-4 rounded-md border border-amber-400/40 bg-amber-400/10 px-3 py-2 text-sm text-amber-200">
          {d.online ? "The latest sample arrived late." : "Device is not delivering telemetry."} Values below are the <strong>last known values</strong> from {fmtDateTime(d.lastSeenAt)} and are not current.
        </div>
      )}
      <div className="grid gap-6 lg:grid-cols-3">
        <dl className="space-y-2 text-sm">
          {[
            ["Device ID", <span className="font-mono">{d.deviceId}</span>],
            ["Type", deviceTypeLabel[d.deviceType] ?? d.deviceType],
            ["Location", d.location ?? "—"],
            ["Communication", d.communicationStatus ?? "—"],
            ["Freshness", <FreshnessPill freshness={d.freshness} />],
            ["Last telemetry", `${fmtDateTime(d.lastSeenAt)} (${fmtAgo(d.secondsSinceLastSeen)})`],
            ["First seen", fmtDateTime(d.firstSeenAt)],
            ["Messages received", d.messageCount.toLocaleString("en-US")],
          ].map(([k, v]) => (
            <div key={String(k)} className="flex justify-between gap-4 border-b border-edge/60 pb-1.5">
              <dt className="text-slate-400">{k}</dt>
              <dd className="num text-right text-slate-200">{v}</dd>
            </div>
          ))}
        </dl>
        <div className="lg:col-span-2">
          {metrics.length === 0 && <Empty>No measurement has been received from this device yet.</Empty>}
          <div className="grid grid-cols-2 gap-2 sm:grid-cols-3">
            {metrics.map((k) => <MetricTile key={k} name={k} device={d} />)}
          </div>
        </div>
      </div>
    </Card>
  );
}

/** The large value is always a trusted one. A rejected value appears only in the note below it, with its reason and time. */
function MetricTile({ name, device: d }: { name: string; device: Device }) {
  const value = d.metrics[name];
  const q = d.quality[name];
  const suspect = q?.unresolved ?? false;
  return (
    <div data-metric={name} className={`rounded-md border bg-panel-2 px-3 py-2 ${suspect ? "border-amber-400/60" : "border-edge"} ${d.metricsAreLive ? "" : "opacity-50"}`}>
      <div className="text-[11px] uppercase tracking-wider text-slate-400">{humanize(name)}</div>
      <div className={`num mt-0.5 text-lg font-semibold ${q && q.validity !== "Good" ? "text-slate-400" : "text-slate-100"}`}>
        {value === undefined ? <span className="text-base font-normal">No valid value</span>
          : typeof value === "boolean" ? <Pill tone={boolTone(name, value)}>{value ? "Yes" : "No"}</Pill> : fmtMetric(value, d.units[name])}
      </div>
      {q && q.validity !== "Good" && (
        <div className={`mt-1 text-xs ${suspect ? "text-amber-200" : "text-slate-400"}`}>
          {q.validity === "Missing" && <div>{q.lastGoodAt || q.rejectedAt ? "Not in the latest sample" : "Not reported by this device"}</div>}
          {suspect && <div>{q.validity === "Invalid" ? "Invalid" : "Last reading invalid"}: {String(q.rejectedValue)}{q.validity === "Invalid" && q.reason ? ` (${q.reason.replaceAll("_", " ")})` : ""} at {fmtDateTime(q.rejectedAt)}</div>}
          {(q.lastGoodAt || suspect) && <div className="text-slate-400">Last good: {q.lastGoodAt ? fmtDateTime(q.lastGoodAt) : "never"}</div>}
        </div>
      )}
    </div>
  );
}

function MaintenancePanel({ calls, device: d, canManage, onChange }: { calls: SiteApi; device: Device; canManage: boolean; onChange: () => void }) {
  const [minutes, setMinutes] = useState(5);
  const [reason, setReason] = useState("");
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string>();
  const run = async (action: () => Promise<unknown>) => {
    setBusy(true);
    setError(undefined);
    try {
      await action();
      setReason("");
      onChange();
    } catch (e) {
      setError(e instanceof Error ? e.message : "Request failed");
    } finally {
      setBusy(false);
    }
  };
  const m = d.maintenance;
  return (
    <Card title={`${d.displayName} · maintenance`}>
      {error && <p role="alert" className="mb-3 rounded-md border border-red-500/40 bg-red-500/10 px-3 py-2 text-sm text-red-200">{error}</p>}
      {m ? (
        <div className="flex flex-wrap items-center gap-x-6 gap-y-3 text-sm">
          <Pill tone="info">In maintenance</Pill>
          <span className="num">{fmtDuration(m.remainingSeconds)} left · ends {fmtDateTime(m.expiresAt)}</span>
          <span className="text-slate-300">“{m.reason}” · started by {m.startedBy}</span>
          {canManage && <Button onClick={() => run(() => calls.endMaintenance(d.deviceId))} disabled={busy}>End maintenance</Button>}
        </div>
      ) : (
        <form className="flex flex-wrap items-end gap-3 text-sm" onSubmit={(e) => { e.preventDefault(); void run(() => calls.startMaintenance(d.deviceId, minutes, reason)); }}>
          <label className="text-slate-400">Duration
            <select value={minutes} onChange={(e) => setMinutes(Number(e.target.value))} className="mt-1 block rounded-md border border-edge bg-panel-2 px-2 py-1.5 text-slate-200">
              {[1, 5, 15, 30].map((n) => <option key={n} value={n}>{n} minute{n > 1 ? "s" : ""}</option>)}
            </select>
          </label>
          <label className="flex-1 text-slate-400">Reason
            <input value={reason} onChange={(e) => setReason(e.target.value)} required minLength={3} maxLength={200} placeholder="e.g. Replace temperature probe"
              className="mt-1 block w-full min-w-56 rounded-md border border-edge bg-panel-2 px-3 py-1.5 text-slate-200" />
          </label>
          <Button type="submit" variant="primary" disabled={busy || reason.trim().length < 3}>Start maintenance</Button>
        </form>
      )}
      <p className="mt-3 text-xs text-slate-500">
        Only the expected “no telemetry” alert of this device is withheld. Measurements, equipment alerts and alerts that are already open are not affected.
      </p>
    </Card>
  );
}
