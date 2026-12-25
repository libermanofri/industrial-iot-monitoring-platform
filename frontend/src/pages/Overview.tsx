import type { Overview as OverviewData, SiteApi } from "../api";
import { Card, Empty, ErrorBanner, HealthPill, Kpi, Loading, Pill, powerSources, SeverityBadge, Table, td, th, type Tone } from "../components/ui";
import { num, toPoints, TrendChart } from "../components/TrendChart";
import { fmtDateTime, fmtDuration, fmtNumber } from "../format";
import { usePolling, type PollState } from "../usePolling";

export function Overview({ calls, overview }: { calls: SiteApi; overview: PollState<OverviewData> }) {
  const trends = usePolling(
    (s) => Promise.all(["ups01", "panel01", "hvac01", "sensor01"].map((id) => calls.telemetry(id, 10, 400, s))),
    5000,
  );

  if (overview.loading && !overview.data) return <Loading label="Loading site overview…" />;
  const o = overview.data;
  if (!o) return <ErrorBanner message={overview.error ?? "No data"} />;

  const p = o.power;
  const e = o.environment;
  const battTone: Tone = p.upsBatteryPercentage === null ? "neutral" : p.upsBatteryPercentage < 15 ? "crit" : p.upsBatteryPercentage < 30 ? "warn" : "ok";
  const tempTone: Tone = e.roomTemperature === null ? "neutral" : e.roomTemperature > 35 ? "crit" : e.roomTemperature > 30 ? "warn" : "ok";
  const genTone: Tone = p.generatorState === null ? "neutral" : p.generatorState === "failed" ? "crit" : p.generatorState === "standby" ? "ok" : "warn";

  const [ups, panel, hvac, sensor] = trends.data ?? [];
  const powerData = ups && panel ? toPoints([ups, panel], [(m) => ({ battery: num(m.batteryPercentage), upsIn: num(m.inputVoltage) }), (m) => ({ kw: num(m.powerWatts) === null ? null : (m.powerWatts as number) / 1000 })]) : [];
  const tempData = hvac && sensor ? toPoints([hvac, sensor], [(m) => ({ room: num(m.ambientTemperature) }), (m) => ({ aisle: num(m.temperature) })]) : [];

  return (
    <div className="space-y-5">
      {overview.error && <ErrorBanner message={overview.error} />}
      <div className="flex flex-wrap items-center gap-3 text-sm text-slate-400">
        <HealthPill health={o.health} /> {o.healthReason}
        {o.health !== "Critical" && o.alerts.critical > 0 && <Pill tone="crit">{o.alerts.critical} critical alert{o.alerts.critical > 1 ? "s" : ""} still open</Pill>}
        {o.devices.inMaintenance > 0 && <Pill tone="info">{o.devices.inMaintenance} in maintenance</Pill>}
      </div>
      {o.devices.withInvalidReadings > 0 && (
        <div role="alert" className="rounded-md border border-amber-400/40 bg-amber-400/10 px-4 py-2.5 text-sm text-amber-200">
          {o.devices.withInvalidReadings} device(s) report invalid readings. Untrusted values are shown as “—” here; the Devices page shows the last good value and the reason.
        </div>
      )}

      <div className="grid grid-cols-2 gap-3 md:grid-cols-4 xl:grid-cols-8">
        <Kpi label="Devices" value={o.devices.total} hint={`${o.devices.online} online · ${o.devices.offline} offline`} />
        <Kpi label="Online" value={o.devices.online} tone={o.devices.online === o.devices.total ? "ok" : "warn"} />
        <Kpi label="Offline" value={o.devices.offline} tone={o.devices.offline > 0 ? "crit" : "ok"} />
        <Kpi label="Open alerts" value={o.alerts.open} tone={o.alerts.critical > 0 ? "crit" : o.alerts.warning > 0 ? "warn" : "ok"} hint={`${o.alerts.acknowledged} acknowledged`} />
        <Kpi label="Critical" value={o.alerts.critical} tone={o.alerts.critical > 0 ? "crit" : "ok"} hint={`${o.alerts.warning} warning · ${o.alerts.information} info`} />
        <Kpi label="Power source" value={<span className="text-xl">{powerSources[p.source].text}</span>} tone={powerSources[p.source].tone}
          hint={p.mainsAvailable === false ? "Utility mains FAILED" : p.mainsAvailable ? "Utility mains available" : "Mains status unknown"} />
        <Kpi label="UPS battery" value={fmtNumber(p.upsBatteryPercentage)} unit={p.upsBatteryPercentage === null ? undefined : "%"} tone={battTone}
          hint={p.upsBatteryPercentage === null ? "No live, valid reading" : `${p.upsOnBattery ? "On battery" : "On mains"} · ${fmtNumber(p.upsRuntimeMinutes, 0)} min runtime`} />
        <Kpi label="Room temp" value={fmtNumber(e.roomTemperature)} unit={e.roomTemperature === null ? undefined : "°C"} tone={tempTone}
          hint={e.coolingActive === null ? "No live, valid reading" : e.coolingActive ? `Cooling active · setpoint ${fmtNumber(e.setpoint)} °C` : "COOLING STOPPED"} />
      </div>

      <div className="grid gap-5 xl:grid-cols-3">
        <Card title="Power path">
          <dl className="grid grid-cols-2 gap-x-4 gap-y-3 text-sm">
            <dt className="text-slate-400">Utility mains</dt>
            <dd>{p.mainsAvailable === null ? <Pill tone="neutral">Unknown</Pill> : <Pill tone={p.mainsAvailable ? "ok" : "crit"}>{p.mainsAvailable ? "Available" : "Failed"}</Pill>}</dd>
            <dt className="text-slate-400">Generator</dt>
            <dd><Pill tone={genTone}>{p.generatorState ? p.generatorState.charAt(0).toUpperCase() + p.generatorState.slice(1) : "Unknown"}</Pill></dd>
            <dt className="text-slate-400">Generator fuel</dt>
            <dd className="num">{fmtNumber(p.generatorFuelPercentage)} %</dd>
            <dt className="text-slate-400">UPS load</dt>
            <dd className="num">{fmtNumber(p.upsLoadPercentage)} %</dd>
            <dt className="text-slate-400">Panel voltage</dt>
            <dd className="num">{fmtNumber(p.panelVoltage)} V</dd>
            <dt className="text-slate-400">Site consumption</dt>
            <dd className="num">{p.powerConsumptionWatts === null ? "—" : `${fmtNumber(p.powerConsumptionWatts / 1000, 2)} kW`}</dd>
            <dt className="text-slate-400">MQTT / Gateway</dt>
            <dd className="flex gap-1.5">
              <Pill tone={o.mqttConnected ? "ok" : "crit"}>MQTT</Pill>
              <Pill tone={o.gatewayOnline ? "ok" : o.gatewayOnline === false ? "crit" : "neutral"}>{o.gatewayId}</Pill>
            </dd>
          </dl>
        </Card>
        <Card title="UPS battery & input voltage · last 10 min" className="xl:col-span-2">
          {powerData.length ? (
            <TrendChart data={powerData} unit="" domain={[0, 250]}
              series={[{ key: "battery", label: "Battery %", color: "#34d399" }, { key: "upsIn", label: "UPS input V", color: "#60a5fa" }]}
              thresholds={[{ value: 30, color: "#fbbf24", label: "30 %" }, { value: 15, color: "#f87171", label: "15 %" }]} />
          ) : <Loading label="Loading trend…" />}
        </Card>
      </div>

      <div className="grid gap-5 xl:grid-cols-2">
        <Card title="Temperature · last 10 min">
          {tempData.length ? (
            <TrendChart data={tempData} unit="°C" domain={[15, 40]}
              series={[{ key: "room", label: "Server room (HVAC)", color: "#f59e0b" }, { key: "aisle", label: "Cold aisle sensor", color: "#a78bfa" }]}
              thresholds={[{ value: 30, color: "#fbbf24", label: "Warning 30 °C" }, { value: 35, color: "#f87171", label: "Critical 35 °C" }]} />
          ) : <Loading label="Loading trend…" />}
        </Card>
        <Card title="Site power consumption · last 10 min">
          {powerData.length ? (
            <TrendChart data={powerData} unit="kW" domain={[0, 30]}
              series={[{ key: "kw", label: "Main panel kW", color: "#38bdf8" }]}
              thresholds={[{ value: 20, color: "#f87171", label: "Rating 20 kW" }]} />
          ) : <Loading label="Loading trend…" />}
        </Card>
      </div>

      <Card title="Recent incidents">
        {o.recentIncidents.length === 0 ? <Empty>No incidents recorded yet. Trigger a scenario from Simulation Control.</Empty> : (
          <Table>
            <thead><tr><th className={th}>Severity</th><th className={th}>Incident</th><th className={th}>Status</th><th className={th}>Devices</th><th className={th}>Started</th><th className={th}>Duration</th><th className={th}>Alerts</th></tr></thead>
            <tbody>
              {o.recentIncidents.map((i) => (
                <tr key={i.id}>
                  <td className={td}><SeverityBadge severity={i.severity} /></td>
                  <td className={`${td} font-medium text-slate-100`}>{i.title}</td>
                  <td className={td}><Pill tone={i.status === "Open" ? "crit" : "ok"}>{i.status}</Pill></td>
                  <td className={`${td} text-slate-300`}>{i.devices.join(", ")}</td>
                  <td className={`${td} num text-slate-300`}>{fmtDateTime(i.startedAt)}</td>
                  <td className={`${td} num`}>{fmtDuration(i.durationSeconds)}</td>
                  <td className={`${td} num`}>{i.openAlertCount}/{i.alertCount} open</td>
                </tr>
              ))}
            </tbody>
          </Table>
        )}
      </Card>
    </div>
  );
}
