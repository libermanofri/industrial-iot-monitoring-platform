import { useState } from "react";
import { api, grafanaUrl } from "../api";
import { Button, Card, ErrorBanner, Loading, Pill } from "../components/ui";
import { fmtDateTime, fmtNumber } from "../format";
import { usePolling } from "../usePolling";

const DEVICES = ["sensor01", "ups01", "generator01", "hvac01", "panel01", "camera01"];

const titles: Record<string, string> = {
  "power-failure": "Mains power failure",
  "generator-start-failure": "Generator start failure",
  "hvac-failure": "HVAC failure",
  "device-communication-loss": "Device communication loss",
  "low-ups-battery": "Low UPS battery",
  "low-generator-fuel": "Low generator fuel",
  "camera-offline": "Camera offline",
  "electrical-overload": "Electrical overload",
};

type Feedback = { tone: "ok" | "err"; text: string };

export function Simulation() {
  const scenarios = usePolling((s) => api.scenarios(s), 60_000);
  const overview = usePolling((s) => api.overview(s), 2000);
  const [device, setDevice] = useState("sensor01");
  const [busy, setBusy] = useState<string>();
  const [feedback, setFeedback] = useState<Feedback>();

  const trigger = async (scenario: string) => {
    setBusy(scenario);
    setFeedback(undefined);
    try {
      const r = await api.trigger(scenario, scenario === "device-communication-loss" ? device : undefined);
      setFeedback({ tone: "ok", text: `“${scenario}”${r.deviceId ? ` (${r.deviceId})` : ""} sent to the simulator over MQTT at ${fmtDateTime(r.issuedAt)}. ${r.message}.` });
      overview.refresh();
    } catch (e) {
      setFeedback({ tone: "err", text: `Command failed: ${e instanceof Error ? e.message : String(e)}` });
    } finally {
      setBusy(undefined);
    }
  };

  const sim = overview.data?.simulation;
  const active = sim?.activeScenarios ?? [];

  return (
    <div className="space-y-5">
      <div className="rounded-md border border-slate-700 bg-slate-900/60 px-4 py-2.5 text-sm text-slate-300">
        Scenarios change the <strong>simulated</strong> devices only. The backend publishes a command over MQTT; the simulator changes its
        physical model, and the effect travels back through Modbus TCP → gateway → MQTT → backend. No values or alerts are injected.
      </div>

      <div className="grid gap-5 xl:grid-cols-3">
        <Card title="Current simulation state" actions={
          active.length ? <Pill tone="crit">{active.length} fault{active.length > 1 ? "s" : ""} active</Pill> : <Pill tone="ok">Normal operation</Pill>}>
          {!sim ? (overview.error ? <ErrorBanner message={overview.error} /> : <Loading label="Waiting for simulator state…" />) : (
            <div className="space-y-4 text-sm">
              <div className="flex flex-wrap gap-1.5">
                {active.length === 0 ? <span className="text-slate-400">No active scenarios</span> :
                  active.map((s) => <Pill key={s} tone="crit">{s}{s === "device-communication-loss" ? `: ${sim.communicationLossDevices.join(", ")}` : ""}</Pill>)}
              </div>
              <dl className="grid grid-cols-2 gap-y-2">
                <dt className="text-slate-400">Utility mains</dt><dd><Pill tone={sim.mainsAvailable ? "ok" : "crit"}>{sim.mainsAvailable ? "Available" : "Failed"}</Pill></dd>
                <dt className="text-slate-400">Generator</dt><dd className="capitalize">{sim.generatorState}</dd>
                <dt className="text-slate-400">UPS battery (model)</dt><dd className="num">{fmtNumber(sim.upsBatteryPercentage)} %</dd>
                <dt className="text-slate-400">Room temp (model)</dt><dd className="num">{fmtNumber(sim.roomTemperature)} °C</dd>
                <dt className="text-slate-400">Time acceleration</dt><dd className="num">×{sim.speed}</dd>
                <dt className="text-slate-400">Last command</dt>
                <dd>{sim.lastCommand ? <span>{sim.lastCommand.scenario} · <Pill tone={sim.lastCommand.result === "applied" ? "ok" : "warn"}>{sim.lastCommand.result}</Pill></span> : "—"}</dd>
              </dl>
              <div className="flex flex-wrap gap-2 border-t border-edge pt-4">
                <Button variant="primary" onClick={() => trigger("reset")} disabled={busy !== undefined}>
                  {busy === "reset" ? "Resetting…" : "Reset to normal operation"}
                </Button>
                <a href={grafanaUrl()} target="_blank" rel="noreferrer"
                  className="inline-flex items-center rounded-md px-3 py-1.5 text-sm font-medium text-sky-300 ring-1 ring-inset ring-sky-500/40 hover:bg-sky-500/10">
                  Open Grafana ↗
                </a>
              </div>
            </div>
          )}
        </Card>

        <div className="xl:col-span-2">
          {feedback && (
            <div role="status" className={`mb-4 rounded-md border px-4 py-2.5 text-sm ${feedback.tone === "ok" ? "border-emerald-500/40 bg-emerald-500/10 text-emerald-200" : "border-red-500/40 bg-red-500/10 text-red-200"}`}>
              {feedback.text}
            </div>
          )}
          {scenarios.error && <ErrorBanner message={scenarios.error} />}
          <div className="grid gap-3 md:grid-cols-2">
            {(scenarios.data ?? []).filter((s) => s.name !== "reset").map((s) => {
              const isActive = active.includes(s.name);
              return (
                <div key={s.name} className={`flex flex-col rounded-lg border bg-panel p-4 ${isActive ? "border-red-500/50" : "border-edge"}`}>
                  <div className="flex items-start justify-between gap-2">
                    <h3 className="font-semibold text-slate-100">{titles[s.name] ?? s.name}</h3>
                    {isActive && <Pill tone="crit">Active</Pill>}
                  </div>
                  <p className="mt-1 flex-1 text-sm text-slate-400">{s.description}</p>
                  <div className="mt-3 flex items-center gap-2">
                    {s.acceptsDeviceId && (
                      <select aria-label="Device" value={device} onChange={(e) => setDevice(e.target.value)}
                        className="rounded-md border border-edge bg-panel-2 px-2 py-1.5 text-sm text-slate-200">
                        {DEVICES.map((d) => <option key={d}>{d}</option>)}
                      </select>
                    )}
                    <Button variant="danger" onClick={() => trigger(s.name)} disabled={busy !== undefined}>
                      {busy === s.name ? "Sending…" : "Trigger"}
                    </Button>
                    <code className="ml-auto hidden text-xs text-slate-500 sm:block">POST /api/simulation/{s.name}</code>
                  </div>
                </div>
              );
            })}
          </div>
        </div>
      </div>
    </div>
  );
}
