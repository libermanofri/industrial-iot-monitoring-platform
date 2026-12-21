import { useState } from "react";
import { api, type Device } from "../api";
import { Card, DeviceStatus, Empty, ErrorBanner, Loading, Pill, SeverityBadge, Table, td, th } from "../components/ui";
import { deviceTypeLabel, fmtAgo, fmtDateTime, fmtMetric, humanize } from "../format";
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

export function Devices() {
  const devices = usePolling((s) => api.devices(s), 2000);
  const [selectedId, setSelectedId] = useState<string>();

  if (devices.loading && !devices.data) return <Loading label="Loading devices…" />;
  const list = devices.data ?? [];
  const selected = list.find((d) => d.id === (selectedId ?? list[0]?.id));

  return (
    <div className="space-y-5">
      {devices.error && <ErrorBanner message={devices.error} />}
      <Card title={`Field devices (${list.length})`}>
        {list.length === 0 ? <Empty>No devices have reported telemetry yet.</Empty> : (
          <Table>
            <thead>
              <tr><th className={th}>Device</th><th className={th}>Type</th><th className={th}>Location</th><th className={th}>Connection</th><th className={th}>Last communication</th><th className={th}>Key value</th><th className={th}>Alerts</th></tr>
            </thead>
            <tbody>
              {list.map((d) => {
                const [metric, unit] = keyMetric[d.deviceType] ?? ["", ""];
                const isSelected = d.id === selected?.id;
                return (
                  <tr key={d.id} onClick={() => setSelectedId(d.id)} aria-selected={isSelected}
                    className={`cursor-pointer ${isSelected ? "bg-slate-800/60" : "hover:bg-slate-800/30"}`}>
                    <td className={td}>
                      <button className="text-left font-medium text-slate-100 hover:underline" onClick={() => setSelectedId(d.id)}>{d.displayName}</button>
                      <div className="font-mono text-xs text-slate-500">{d.id}</div>
                    </td>
                    <td className={td}>{deviceTypeLabel[d.deviceType] ?? d.deviceType}</td>
                    <td className={`${td} text-slate-300`}>{d.location ?? "—"}</td>
                    <td className={td}><DeviceStatus status={d.status} /></td>
                    <td className={`${td} num ${d.online ? "text-slate-300" : "text-red-300"}`}>{fmtAgo(d.secondsSinceLastSeen)}</td>
                    <td className={`${td} num ${d.metricsAreLive ? "text-slate-100" : "text-slate-500 line-through decoration-slate-600"}`}
                      title={d.metricsAreLive ? undefined : "Last known value: device offline"}>
                      {metric ? fmtMetric(d.metrics[metric], unit) : "—"}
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
    </div>
  );
}

function DeviceDetails({ device: d }: { device: Device }) {
  const metrics = Object.entries(d.metrics).filter(([k]) => !hidden.has(k));
  return (
    <Card title={`${d.displayName} · live telemetry`} actions={<DeviceStatus status={d.status} />}>
      {!d.metricsAreLive && (
        <div role="alert" className="mb-4 rounded-md border border-amber-400/40 bg-amber-400/10 px-3 py-2 text-sm text-amber-200">
          Device is not delivering telemetry. Values below are the <strong>last known values</strong> from {fmtDateTime(d.lastSeenAt)} and are not current.
        </div>
      )}
      <div className="grid gap-6 lg:grid-cols-3">
        <dl className="space-y-2 text-sm">
          {[
            ["Device ID", <span className="font-mono">{d.id}</span>],
            ["Type", deviceTypeLabel[d.deviceType] ?? d.deviceType],
            ["Location", d.location ?? "—"],
            ["Communication", d.communicationStatus ?? "—"],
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
          <div className="grid grid-cols-2 gap-2 sm:grid-cols-3">
            {metrics.map(([k, v]) => (
              <div key={k} className={`rounded-md border border-edge bg-panel-2 px-3 py-2 ${d.metricsAreLive ? "" : "opacity-50"}`}>
                <div className="text-[11px] uppercase tracking-wider text-slate-400">{humanize(k)}</div>
                <div className="num mt-0.5 text-lg font-semibold text-slate-100">
                  {typeof v === "boolean" ? <Pill tone={boolTone(k, v)}>{v ? "Yes" : "No"}</Pill> : fmtMetric(v, d.units[k])}
                </div>
              </div>
            ))}
          </div>
        </div>
      </div>
    </Card>
  );
}
