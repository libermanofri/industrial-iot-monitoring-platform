import { useState } from "react";
import type { Alert, SiteApi } from "../api";
import { Button, Card, Empty, ErrorBanner, Loading, Pill, SeverityBadge, Table, td, th, severityTone } from "../components/ui";
import { fmtDateTime, fmtDuration } from "../format";
import { usePolling } from "../usePolling";

type Tab = "active" | "history" | "incidents" | "events";
const DEVICES = ["ups01", "generator01", "hvac01", "panel01", "camera01", "sensor01"];

function StatusPill({ a }: { a: Alert }) {
  return <Pill tone={a.status === "Active" ? severityTone(a.severity) : a.status === "Acknowledged" ? "info" : "ok"}>{a.status}</Pill>;
}

export function Alerts({ calls, gatewayId, canOperate }: { calls: SiteApi; gatewayId: string; canOperate: boolean }) {
  const [tab, setTab] = useState<Tab>("active");
  const [severity, setSeverity] = useState("");
  const [deviceId, setDeviceId] = useState("");

  const tabs: { id: Tab; label: string }[] = [
    { id: "active", label: "Active alerts" },
    { id: "history", label: "Alert history" },
    { id: "incidents", label: "Incidents" },
    { id: "events", label: "Event log" },
  ];

  return (
    <div className="space-y-4">
      <div className="flex flex-wrap items-center justify-between gap-3">
        <div role="tablist" className="flex gap-1 rounded-lg border border-edge bg-panel p-1">
          {tabs.map((t) => (
            <button key={t.id} role="tab" aria-selected={tab === t.id} onClick={() => setTab(t.id)}
              className={`rounded-md px-3 py-1.5 text-sm font-medium ${tab === t.id ? "bg-slate-700 text-white" : "text-slate-400 hover:text-slate-200"}`}>
              {t.label}
            </button>
          ))}
        </div>
        {(tab === "active" || tab === "history") && (
          <div className="flex gap-2 text-sm">
            <label className="flex items-center gap-2 text-slate-400">Severity
              <select value={severity} onChange={(e) => setSeverity(e.target.value)} className="rounded-md border border-edge bg-panel px-2 py-1 text-slate-200">
                <option value="">All</option><option>Critical</option><option>Warning</option><option>Information</option>
              </select>
            </label>
            <label className="flex items-center gap-2 text-slate-400">Device
              <select value={deviceId} onChange={(e) => setDeviceId(e.target.value)} className="rounded-md border border-edge bg-panel px-2 py-1 text-slate-200">
                <option value="">All</option>{[...DEVICES, gatewayId].map((d) => <option key={d}>{d}</option>)}
              </select>
            </label>
          </div>
        )}
      </div>
      {tab === "active" && <ActiveAlerts calls={calls} canOperate={canOperate} severity={severity} deviceId={deviceId} />}
      {tab === "history" && <AlertHistory key={`${severity}/${deviceId}`} calls={calls} severity={severity} deviceId={deviceId} />}
      {tab === "incidents" && <Incidents calls={calls} />}
      {tab === "events" && <Events calls={calls} />}
    </div>
  );
}

function ActiveAlerts({ calls, canOperate, severity, deviceId }: { calls: SiteApi; canOperate: boolean; severity: string; deviceId: string }) {
  const alerts = usePolling((s) => calls.activeAlerts(severity, deviceId, s), 2000, [severity, deviceId]);
  const [busy, setBusy] = useState<string>();
  const [message, setMessage] = useState<string>();

  const acknowledge = async (a: Alert) => {
    setBusy(a.id);
    try {
      await calls.acknowledge(a.id);
      setMessage(`Acknowledged ${a.alertType} on ${a.deviceId}. It stays open until the condition clears.`);
      alerts.refresh();
    } catch (e) {
      setMessage(`Acknowledge failed: ${e instanceof Error ? e.message : e}`);
    } finally {
      setBusy(undefined);
    }
  };

  if (alerts.loading && !alerts.data) return <Loading />;
  const list = alerts.data ?? [];
  return (
    <Card title={`Open alerts (${list.length})`}>
      {alerts.error && <div className="mb-3"><ErrorBanner message={alerts.error} /></div>}
      {message && <div role="status" className="mb-3 rounded-md border border-sky-500/30 bg-sky-500/10 px-3 py-2 text-sm text-sky-200">{message}</div>}
      {list.length === 0 ? <Empty>No open alerts. All monitored conditions are normal.</Empty> : (
        <Table>
          <thead><tr><th className={th}>Severity</th><th className={th}>Alert</th><th className={th}>Device</th><th className={th}>Status</th><th className={th}>Triggered</th><th className={th}>Duration</th><th className={th}></th></tr></thead>
          <tbody>
            {list.map((a) => (
              <tr key={a.id}>
                <td className={td}><SeverityBadge severity={a.severity} />{a.peakSeverity !== a.severity && <div className="mt-1 text-[11px] text-slate-500">peak {a.peakSeverity}</div>}</td>
                <td className={td}><div className="font-medium text-slate-100">{a.alertType}</div><div className="text-xs text-slate-400">{a.description}</div></td>
                <td className={td}>{a.deviceName}<div className="font-mono text-xs text-slate-500">{a.deviceId}</div></td>
                <td className={td}><StatusPill a={a} />{a.acknowledgedAt && <div className="mt-1 text-[11px] text-slate-500">by {a.acknowledgedBy} · {fmtDateTime(a.acknowledgedAt)}</div>}</td>
                <td className={`${td} num text-slate-300`}>{fmtDateTime(a.triggeredAt)}</td>
                <td className={`${td} num`}>{fmtDuration(a.durationSeconds)}</td>
                <td className={`${td} text-right`}>
                  {canOperate && a.status === "Active" && <Button onClick={() => acknowledge(a)} disabled={busy === a.id}>{busy === a.id ? "…" : "Acknowledge"}</Button>}
                </td>
              </tr>
            ))}
          </tbody>
        </Table>
      )}
    </Card>
  );
}

function AlertHistory({ calls, severity, deviceId }: { calls: SiteApi; severity: string; deviceId: string }) {
  const [page, setPage] = useState(1);
  const history = usePolling((s) => calls.alertHistory(severity, deviceId, page, s), 5000, [severity, deviceId, page]);
  if (history.loading && !history.data) return <Loading />;
  const data = history.data;
  const pages = data ? Math.max(1, Math.ceil(data.totalCount / data.pageSize)) : 1;
  return (
    <Card title={`Resolved alerts (${data?.totalCount ?? 0})`} actions={
      <div className="flex items-center gap-2 text-sm text-slate-400">
        <Button variant="ghost" disabled={page <= 1} onClick={() => setPage(page - 1)}>Previous</Button>
        <span className="num">Page {page} / {pages}</span>
        <Button variant="ghost" disabled={page >= pages} onClick={() => setPage(page + 1)}>Next</Button>
      </div>}>
      {history.error && <div className="mb-3"><ErrorBanner message={history.error} /></div>}
      {!data || data.items.length === 0 ? <Empty>No resolved alerts yet.</Empty> : (
        <Table>
          <thead><tr><th className={th}>Peak severity</th><th className={th}>Alert</th><th className={th}>Device</th><th className={th}>Started</th><th className={th}>Acknowledged</th><th className={th}>Resolved</th><th className={th}>Duration</th></tr></thead>
          <tbody>
            {data.items.map((a) => (
              <tr key={a.id}>
                <td className={td}><SeverityBadge severity={a.peakSeverity} /></td>
                <td className={td}><div className="font-medium text-slate-100">{a.alertType}</div><div className="text-xs text-slate-400">{a.description}</div></td>
                <td className={`${td} font-mono text-xs`}>{a.deviceId}</td>
                <td className={`${td} num text-slate-300`}>{fmtDateTime(a.triggeredAt)}</td>
                <td className={`${td} num text-slate-400`}>{a.acknowledgedAt ? fmtDateTime(a.acknowledgedAt) : "—"}</td>
                <td className={`${td} num text-slate-300`}>{fmtDateTime(a.resolvedAt)}</td>
                <td className={`${td} num`}>{fmtDuration(a.durationSeconds)}</td>
              </tr>
            ))}
          </tbody>
        </Table>
      )}
    </Card>
  );
}

function Incidents({ calls }: { calls: SiteApi }) {
  const incidents = usePolling((s) => calls.incidents(1, s), 3000);
  const [open, setOpen] = useState<string>();
  if (incidents.loading && !incidents.data) return <Loading />;
  const list = incidents.data?.items ?? [];
  return (
    <Card title="Incidents (correlated alerts)">
      {incidents.error && <div className="mb-3"><ErrorBanner message={incidents.error} /></div>}
      {list.length === 0 ? <Empty>No incidents recorded.</Empty> : (
        <ul className="divide-y divide-edge">
          {list.map((i) => (
            <li key={i.id} className="py-3">
              <button onClick={() => setOpen(open === i.id ? undefined : i.id)} aria-expanded={open === i.id}
                className="flex w-full flex-wrap items-center gap-3 text-left">
                <SeverityBadge severity={i.severity} />
                <span className="font-medium text-slate-100">{i.title}</span>
                <Pill tone={i.status === "Open" ? "crit" : "ok"}>{i.status}</Pill>
                <span className="num text-sm text-slate-400">{fmtDateTime(i.startedAt)} → {i.resolvedAt ? fmtDateTime(i.resolvedAt) : "ongoing"} · {fmtDuration(i.durationSeconds)}</span>
                <span className="num ml-auto text-sm text-slate-400">{i.alertCount} alerts · {i.devices.join(", ")}</span>
              </button>
              {open === i.id && (
                <div className="mt-3">
                  <Table>
                    <thead><tr><th className={th}>Severity</th><th className={th}>Alert</th><th className={th}>Device</th><th className={th}>Status</th><th className={th}>Triggered</th><th className={th}>Resolved</th><th className={th}>Duration</th></tr></thead>
                    <tbody>
                      {i.alerts.map((a) => (
                        <tr key={a.id}>
                          <td className={td}><SeverityBadge severity={a.peakSeverity} /></td>
                          <td className={td}>{a.alertType}<div className="text-xs text-slate-400">{a.description}</div></td>
                          <td className={`${td} font-mono text-xs`}>{a.deviceId}</td>
                          <td className={td}><StatusPill a={a} /></td>
                          <td className={`${td} num`}>{fmtDateTime(a.triggeredAt)}</td>
                          <td className={`${td} num`}>{a.resolvedAt ? fmtDateTime(a.resolvedAt) : "—"}</td>
                          <td className={`${td} num`}>{fmtDuration(a.durationSeconds)}</td>
                        </tr>
                      ))}
                    </tbody>
                  </Table>
                </div>
              )}
            </li>
          ))}
        </ul>
      )}
    </Card>
  );
}

function Events({ calls }: { calls: SiteApi }) {
  const events = usePolling((s) => calls.events(s), 3000);
  if (events.loading && !events.data) return <Loading />;
  const list = events.data?.items ?? [];
  return (
    <Card title="Event log (latest 50)">
      {events.error && <div className="mb-3"><ErrorBanner message={events.error} /></div>}
      {list.length === 0 ? <Empty>No events yet.</Empty> : (
        <Table>
          <thead><tr><th className={th}>Time</th><th className={th}>Category</th><th className={th}>Event</th><th className={th}>Device</th><th className={th}>Message</th></tr></thead>
          <tbody>
            {list.map((e) => (
              <tr key={e.id}>
                <td className={`${td} num whitespace-nowrap text-slate-300`}>{fmtDateTime(e.timestamp)}</td>
                <td className={`${td} text-slate-400`}>{e.category}</td>
                <td className={td}><Pill tone={e.eventType.includes("Resolved") || e.eventType === "DeviceOnline" ? "ok" : severityTone(e.severity)}>{e.eventType}</Pill></td>
                <td className={`${td} font-mono text-xs`}>{e.deviceId ?? "—"}</td>
                <td className={`${td} text-slate-300`}>{e.message}</td>
              </tr>
            ))}
          </tbody>
        </Table>
      )}
    </Card>
  );
}
