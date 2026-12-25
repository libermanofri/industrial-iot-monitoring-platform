import { useState } from "react";
import { api, type Site } from "../api";
import { Button, Card, Empty, ErrorBanner, Loading, Pill, Table, td, th, type Tone } from "../components/ui";
import { fmtDateTime } from "../format";
import { usePolling } from "../usePolling";

const actions = ["Login", "Logout", "AccessDenied", "AlertAcknowledge", "SimulationTrigger", "SimulationReset", "MaintenanceStart", "MaintenanceEnd", "MaintenanceExpired"];
const outcomes: Record<string, Tone> = { Success: "ok", Confirmed: "ok", Submitted: "info", Failure: "warn", Rejected: "warn", Denied: "crit" };
const field = "rounded-md border border-edge bg-panel px-2 py-1 text-slate-200";

export function AuditLog({ sites }: { sites: Site[] }) {
  const [filter, setFilter] = useState({ userName: "", action: "", outcome: "", siteId: "" });
  const [page, setPage] = useState(1);
  const audit = usePolling((s) => api.audit(filter, page, s), 5000, [filter, page]);
  const set = (key: keyof typeof filter) => (value: string) => { setFilter({ ...filter, [key]: value }); setPage(1); };
  const data = audit.data;
  const pages = data ? Math.max(1, Math.ceil(data.totalCount / data.pageSize)) : 1;

  const select = (label: string, key: keyof typeof filter, options: string[]) => (
    <label className="flex items-center gap-2 text-slate-400">{label}
      <select className={field} value={filter[key]} onChange={(e) => set(key)(e.target.value)}>
        <option value="">All</option>{options.map((o) => <option key={o}>{o}</option>)}
      </select>
    </label>
  );

  return (
    <div className="space-y-4">
      <div className="flex flex-wrap items-center gap-4 text-sm">
        <h1 className="mr-auto text-lg font-semibold text-slate-100">Audit log</h1>
        {select("User", "userName", ["admin", "operator", "viewer", "system", "(unknown user)"])}
        {select("Action", "action", actions)}
        {select("Outcome", "outcome", Object.keys(outcomes))}
        {select("Site", "siteId", sites.map((s) => s.siteId))}
      </div>
      <Card title={`Security and operator actions (${data?.totalCount ?? 0})`} actions={
        <div className="flex items-center gap-2 text-sm text-slate-400">
          <Button variant="ghost" disabled={page <= 1} onClick={() => setPage(page - 1)}>Previous</Button>
          <span className="num">Page {page} / {pages}</span>
          <Button variant="ghost" disabled={page >= pages} onClick={() => setPage(page + 1)}>Next</Button>
        </div>}>
        {audit.error && <div className="mb-3"><ErrorBanner message={audit.error} /></div>}
        {audit.loading && !data ? <Loading /> : !data || data.items.length === 0 ? <Empty>No matching entries.</Empty> : (
          <Table>
            <thead><tr><th className={th}>Time</th><th className={th}>User</th><th className={th}>Action</th><th className={th}>Outcome</th><th className={th}>Site</th><th className={th}>Resource</th><th className={th}>Command</th></tr></thead>
            <tbody>
              {data.items.map((a) => (
                <tr key={a.id}>
                  <td className={`${td} num whitespace-nowrap text-slate-300`}>{fmtDateTime(a.timestamp)}</td>
                  <td className={td}>{a.userName}{a.role && <span className="text-xs text-slate-500"> · {a.role}</span>}</td>
                  <td className={td}>{a.action}</td>
                  <td className={td}><Pill tone={outcomes[a.outcome] ?? "neutral"}>{a.outcome}</Pill></td>
                  <td className={`${td} font-mono text-xs`}>{a.siteId ?? "—"}</td>
                  <td className={`${td} break-all text-slate-300`}>{a.resource ?? "—"}</td>
                  <td className={`${td} font-mono text-xs text-slate-500`} title={a.commandId ?? undefined}>{a.commandId?.slice(0, 8) ?? "—"}</td>
                </tr>
              ))}
            </tbody>
          </Table>
        )}
      </Card>
      <p className="text-xs text-slate-500">Submitted means a simulation command was sent; Confirmed means the site reported that it applied it. Both entries share the command ID.</p>
    </div>
  );
}
