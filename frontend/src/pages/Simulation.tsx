import { useEffect, useState } from "react";
import { grafanaUrl, type CommandResponse, type Scenario, type Site, type SiteApi } from "../api";
import { awaitConfirmation, type Outcome } from "../confirmation";
import { Button, Card, ErrorBanner, Loading, Pill, type Tone } from "../components/ui";
import { fmtNumber, fmtTime } from "../format";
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
  "sensor-out-of-range": "Sensor out of range",
  "duplicate-telemetry": "Duplicate telemetry",
  "delayed-telemetry": "Delayed telemetry",
  "missing-samples": "Missing samples",
};

type Progress = { command?: CommandResponse; state: "sending" | "Submitted" | "Applied" | "Rejected" | "Unconfirmed" | "failed"; cause?: Outcome["cause"]; error?: string };

const progressText: Record<Progress["state"], { tone: Tone; text: string }> = {
  sending: { tone: "neutral", text: "Sending…" },
  Submitted: { tone: "info", text: "Sent. Waiting for the site to confirm…" },
  Applied: { tone: "ok", text: "Applied: the site confirmed the command." },
  Rejected: { tone: "crit", text: "Rejected by the site." },
  Unconfirmed: { tone: "warn", text: "No confirmation within 15 s. The site may be offline; the command expires after 60 s." },
  failed: { tone: "crit", text: "Not sent" },
};
const forgottenText = "The server no longer knows this command, probably because it restarted. The site may still have applied it: check the current simulation state before you send it again.";

export function Simulation({ calls, site, canOperate, isAdmin }: { calls: SiteApi; site: Site; canOperate: boolean; isAdmin: boolean }) {
  const scenarios = usePolling((s) => calls.scenarios(s), 60_000);
  const state = usePolling((s) => calls.simulationState(s), 1500);
  const [progress, setProgress] = useState<Progress>();

  const trigger = async (scenario: string, deviceId?: string) => {
    setProgress({ state: "sending" });
    try {
      setProgress({ state: "Submitted", command: await calls.trigger(scenario, deviceId) });
    } catch (e) {
      setProgress({ state: "failed", error: e instanceof Error ? e.message : String(e) });
    }
  };

  // Follow a submitted command until the site has confirmed or refused it, or did not answer in time.
  const pendingId = progress?.state === "Submitted" ? progress.command?.commandId : undefined;
  useEffect(() => {
    if (!pendingId) return;
    // Aborted when another command is sent, the page or site changes, or the session ends (all of them unmount this effect).
    const controller = new AbortController();
    void awaitConfirmation((s) => calls.commandStatus(pendingId, s), controller.signal).then((outcome) => {
      if (outcome) setProgress((p) => (p?.command?.commandId === pendingId ? { ...p, ...outcome } : p));
    });
    return () => controller.abort();
  }, [pendingId, calls]);

  const sim = state.data?.simulator;
  const faults = state.data?.gateway?.faults ?? [];
  const list = scenarios.data ?? [];
  const activeDevices = (name: string): string[] | undefined => {
    if (name === "device-communication-loss" && sim?.communicationLossDevices.length) return sim.communicationLossDevices;
    if (name === "sensor-out-of-range" && sim?.sensorFaultDevices.length) return sim.sensorFaultDevices;
    const devices = faults.filter((f) => f.scenario === name).map((f) => f.deviceId);
    return devices.length ? devices : sim?.activeScenarios.includes(name) ? [] : undefined;
  };
  const activeNames = list.map((s) => s.name).filter((n) => activeDevices(n) !== undefined);
  const busy = progress?.state === "sending";
  const section = (category: Scenario["category"]) => (
    <div className="grid gap-3 md:grid-cols-2">
      {list.filter((s) => s.category === category).map((s) =>
        <ScenarioCard key={s.name} scenario={s} active={activeDevices(s.name)} disabled={busy || !canOperate} hideTrigger={!canOperate} onTrigger={trigger} />)}
    </div>
  );

  return (
    <div className="space-y-5">
      <div className="rounded-md border border-slate-700 bg-slate-900/60 px-4 py-2.5 text-sm text-slate-300">
        Scenarios affect the <strong>simulated</strong> devices of <strong>{site.name}</strong> only. No values, alerts or counters are injected into the backend:
        every effect has to travel through Modbus TCP → gateway → MQTT → backend and be detected there.
        {!canOperate && <span className="mt-1 block text-amber-200">Your role is read-only: you can watch scenarios but not start them.</span>}
      </div>

      <div className="grid gap-5 xl:grid-cols-3">
        <Card className="self-start" title="Current simulation state" actions={
          activeNames.length ? <Pill tone="crit">{activeNames.length} fault{activeNames.length > 1 ? "s" : ""} active</Pill> : sim ? <Pill tone="ok">Normal operation</Pill> : undefined}>
          {state.error && <div className="mb-3"><ErrorBanner message={state.error} /></div>}
          {!sim ? <Loading label="Waiting for simulator state…" /> : (
            <div className="space-y-4 text-sm">
              <div className="flex flex-wrap gap-1.5">
                {activeNames.length === 0 ? <span className="text-slate-400">No active scenarios</span> :
                  activeNames.map((n) => <Pill key={n} tone="crit">{titles[n] ?? n}{activeDevices(n)?.length ? `: ${activeDevices(n)!.join(", ")}` : ""}</Pill>)}
              </div>
              {faults.map((f) => <p key={f.scenario + f.deviceId} className="text-xs text-slate-400">{titles[f.scenario]} on {f.deviceId} ends at {fmtTime(f.expiresAt)}</p>)}
              <dl className="grid grid-cols-2 gap-y-2">
                <dt className="text-slate-400">Utility mains</dt><dd><Pill tone={sim.mainsAvailable ? "ok" : "crit"}>{sim.mainsAvailable ? "Available" : "Failed"}</Pill></dd>
                <dt className="text-slate-400">Generator</dt><dd className="capitalize">{sim.generatorState}</dd>
                <dt className="text-slate-400">UPS battery (model)</dt><dd className="num">{fmtNumber(sim.upsBatteryPercentage)} %</dd>
                <dt className="text-slate-400">Room temp (model)</dt><dd className="num">{fmtNumber(sim.roomTemperature)} °C</dd>
                <dt className="text-slate-400">Time acceleration</dt><dd className="num">×{sim.speed}</dd>
                <dt className="text-slate-400">Reported</dt><dd className="num">{fmtTime(state.data?.simulatorReportedAt)}</dd>
              </dl>
              <div className="flex flex-wrap gap-2 border-t border-edge pt-4">
                {canOperate && <Button variant="primary" onClick={() => trigger("reset")} disabled={busy}>Reset {site.siteId} to normal</Button>}
                {isAdmin && <a href={grafanaUrl()} target="_blank" rel="noreferrer"
                  className="inline-flex items-center rounded-md px-3 py-1.5 text-sm font-medium text-sky-300 ring-1 ring-inset ring-sky-500/40 hover:bg-sky-500/10">
                  Open Grafana ↗
                </a>}
              </div>
            </div>
          )}
        </Card>

        <div className="space-y-5 xl:col-span-2">
          {progress && (
            <div role="status" className="flex flex-wrap items-center gap-3 rounded-md border border-edge bg-panel px-4 py-2.5 text-sm">
              <Pill tone={progressText[progress.state].tone}>{progress.state === "failed" ? "Failed" : progress.state === "sending" ? "Sending" : progress.state}</Pill>
              <span>{progress.command && <strong>{titles[progress.command.scenario] ?? progress.command.scenario}{progress.command.deviceId ? ` (${progress.command.deviceId})` : ""}: </strong>}
                {progress.cause === "forgotten" ? forgottenText : progressText[progress.state].text}{progress.error ? `: ${progress.error}` : ""}</span>
              {progress.command && <code className="ml-auto text-xs text-slate-500" title="Command ID, also in the audit log">{progress.command.commandId.slice(0, 8)}</code>}
            </div>
          )}
          {scenarios.error && <ErrorBanner message={scenarios.error} />}
          <section>
            <h2 className="mb-2 text-xs font-semibold uppercase tracking-wider text-slate-400">Physical failures</h2>
            {section("Physical")}
          </section>
          <section>
            <h2 className="mb-1 text-xs font-semibold uppercase tracking-wider text-slate-400">Telemetry & Communication Faults</h2>
            <p className="mb-2 text-sm text-slate-400">The equipment is healthy, but its data is wrong, repeated, late or incomplete. Each fault acts on one device and ends by itself.</p>
            {section("Telemetry")}
          </section>
        </div>
      </div>
    </div>
  );
}

function ScenarioCard({ scenario: s, active, disabled, hideTrigger, onTrigger }: {
  scenario: Scenario; active: string[] | undefined; disabled: boolean; hideTrigger: boolean; onTrigger: (name: string, deviceId?: string) => void;
}) {
  const [device, setDevice] = useState(DEVICES[0]);
  return (
    <div className={`flex flex-col rounded-lg border bg-panel p-4 ${active ? "border-red-500/50" : "border-edge"}`}>
      <div className="flex items-start justify-between gap-2">
        <h3 className="font-semibold text-slate-100">{titles[s.name] ?? s.name}</h3>
        {active && <Pill tone="crit">Active{active.length ? `: ${active.join(", ")}` : ""}</Pill>}
      </div>
      <p className="mt-1 flex-1 text-sm text-slate-400">{s.description}</p>
      {!hideTrigger && (
        <div className="mt-3 flex items-center gap-2">
          {s.acceptsDeviceId && (
            <select aria-label={`Device for ${titles[s.name] ?? s.name}`} value={device} onChange={(e) => setDevice(e.target.value)}
              className="rounded-md border border-edge bg-panel-2 px-2 py-1.5 text-sm text-slate-200">
              {DEVICES.map((d) => <option key={d}>{d}</option>)}
            </select>
          )}
          <Button variant="danger" onClick={() => onTrigger(s.name, s.acceptsDeviceId ? device : undefined)} disabled={disabled}>Trigger</Button>
        </div>
      )}
    </div>
  );
}
