import { useEffect, useMemo, useState, type ReactNode } from "react";
import { api, ApiError, setSessionLostHandler, siteApi, type CurrentUser, type Site } from "./api";
import { Loading, Pill } from "./components/ui";
import { Alerts } from "./pages/Alerts";
import { AuditLog } from "./pages/AuditLog";
import { Devices } from "./pages/Devices";
import { Fleet } from "./pages/Fleet";
import { Login } from "./pages/Login";
import { Overview } from "./pages/Overview";
import { Simulation } from "./pages/Simulation";
import { TelemetryHealthPage } from "./pages/TelemetryHealth";
import { siteHref, sitePages, useRoute, type Route, type SitePage } from "./route";
import { usePolling } from "./usePolling";

type Session = { state: "checking" } | { state: "anonymous"; notice?: string } | { state: "active"; user: CurrentUser };

/**
 * Session gate. Every page lives below the "active" branch, so signing out (or losing the session)
 * unmounts all of them: their data is dropped and their pending requests are aborted.
 */
export default function App() {
  const [session, setSession] = useState<Session>({ state: "checking" });

  useEffect(() => {
    setSessionLostHandler(() => setSession((s) => (s.state === "active" ? { state: "anonymous", notice: "Your session has ended. Please sign in again." } : s)));
    api.me().then(
      (user) => setSession({ state: "active", user }),
      (e) => setSession({ state: "anonymous", notice: e instanceof ApiError && e.status === 401 ? undefined : "The server is not reachable." }),
    );
  }, []);

  if (session.state === "checking") return <Loading label="Checking session…" />;
  if (session.state === "anonymous")
    return <Login notice={session.notice} onLogin={(user) => { window.location.hash = "#/fleet"; setSession({ state: "active", user }); }} />;
  return <Dashboard key={session.user.userName} user={session.user} onLogout={() => setSession({ state: "anonymous" })} />;
}

function Dashboard({ user, onLogout }: { user: CurrentUser; onLogout: () => void }) {
  const route = useRoute();
  const [logoutError, setLogoutError] = useState<string>();
  const logout = async () => {
    try {
      await api.logout();
      onLogout();
    } catch (e) {
      if (e instanceof ApiError && e.status === 401) onLogout();
      else setLogoutError("Sign out failed. You are still signed in.");
    }
  };
  const frame = { user, route, onLogout: logout, notice: logoutError };

  if (route.view === "audit" && user.isAdmin) return <Shell {...frame}><AuditLog sites={user.sites} /></Shell>;
  const site = route.view === "site" ? user.sites.find((s) => s.siteId === route.siteId) : undefined;
  // The key remounts everything when the site changes, so no value, filter or late response of the
  // previous site can appear under the new one.
  if (site && route.view === "site") return <SiteView key={site.siteId} site={site} page={route.page} frame={frame} />;
  return (
    <Shell {...frame}>
      {route.view !== "fleet" && <p role="alert" className="mb-4 rounded-md border border-amber-400/40 bg-amber-400/10 px-4 py-2.5 text-sm text-amber-200">You do not have access to the requested page. Showing the fleet overview.</p>}
      <Fleet isAdmin={user.isAdmin} />
    </Shell>
  );
}

function SiteView({ site, page, frame }: { site: Site; page: SitePage; frame: FrameProps }) {
  const calls = useMemo(() => siteApi(site.siteId), [site.siteId]);
  const status = usePolling((s) => calls.overview(s), 2500);
  const o = status.data;
  const { user } = frame;
  return (
    <Shell {...frame} openAlerts={o?.alerts} lastUpdated={status.lastUpdated} status={
      <>
        <Pill tone={o && !status.error ? "ok" : status.loading ? "neutral" : "crit"} title="Backend REST API reachable">API</Pill>
        <Pill tone={o?.mqttConnected ? "ok" : o ? "crit" : "neutral"} title="Backend connected to the MQTT broker">MQTT</Pill>
        <Pill tone={o?.gatewayOnline ? "ok" : o?.gatewayOnline === false ? "crit" : "neutral"} title={`Availability of ${site.gatewayId} (MQTT last will)`}>{site.gatewayId}</Pill>
      </>}>
      <h1 className="mb-4 flex flex-wrap items-baseline gap-x-3 text-lg font-semibold text-slate-100">
        {site.name}
        <span className="font-mono text-xs font-normal text-slate-500">{site.siteId}</span>
      </h1>
      {page === "overview" && <Overview calls={calls} overview={status} />}
      {page === "devices" && <Devices calls={calls} canManage={user.isAdmin} />}
      {page === "alerts" && <Alerts calls={calls} gatewayId={site.gatewayId} canOperate={user.canOperate} />}
      {page === "telemetry" && <TelemetryHealthPage calls={calls} isAdmin={user.isAdmin} />}
      {page === "simulation" && <Simulation calls={calls} site={site} canOperate={user.canOperate} isAdmin={user.isAdmin} />}
    </Shell>
  );
}

function Clock() {
  const [now, setNow] = useState(new Date());
  useEffect(() => {
    const t = setInterval(() => setNow(new Date()), 1000);
    return () => clearInterval(t);
  }, []);
  return <span className="num">{now.toISOString().slice(11, 19)} UTC</span>;
}

interface FrameProps { user: CurrentUser; route: Route; onLogout: () => void; notice?: string }

function NavLink({ href, active, children }: { href: string; active: boolean; children: ReactNode }) {
  return (
    <a href={href} aria-current={active ? "page" : undefined}
      className={`rounded-md px-3 py-1.5 text-sm font-medium ${active ? "bg-slate-800 text-white" : "text-slate-400 hover:bg-slate-800/50 hover:text-slate-200"}`}>
      {children}
    </a>
  );
}

function Shell({ user, route, onLogout, notice, status, openAlerts, lastUpdated, children }: FrameProps & {
  status?: ReactNode; openAlerts?: { open: number; critical: number }; lastUpdated?: Date; children: ReactNode;
}) {
  const siteId = route.view === "site" && user.sites.some((s) => s.siteId === route.siteId) ? route.siteId : "";
  const page = route.view === "site" ? route.page : "overview";
  return (
    <div className="flex min-h-full flex-col">
      <header className="sticky top-0 z-10 border-b border-edge bg-slate-950/95 backdrop-blur">
        <div className="mx-auto flex max-w-[1600px] flex-wrap items-center gap-x-6 gap-y-2 px-5 py-3">
          <a href="#/fleet" className="flex items-center gap-3">
            <svg aria-hidden viewBox="0 0 32 32" className="h-7 w-7"><rect width="32" height="32" rx="6" fill="#111a2e" /><path d="M17 4 8 18h7l-1 10 9-14h-7z" fill="#34d399" /></svg>
            <div>
              <div className="text-sm font-semibold text-slate-100">Industrial Monitoring Platform</div>
              <div className="text-xs text-slate-400">Critical infrastructure (simulated devices)</div>
            </div>
          </a>
          <label className="flex items-center gap-2 text-xs text-slate-400">Site
            <select value={siteId} onChange={(e) => { window.location.hash = e.target.value ? siteHref(e.target.value, page) : "#/fleet"; }}
              className="rounded-md border border-edge bg-panel px-2 py-1.5 text-sm font-medium text-slate-100">
              <option value="">All sites (fleet)</option>
              {user.sites.map((s) => <option key={s.siteId} value={s.siteId}>{s.name}</option>)}
            </select>
          </label>
          <nav aria-label="Main" className="flex flex-wrap gap-1">
            <NavLink href="#/fleet" active={!siteId && route.view !== "audit"}>Fleet</NavLink>
            {siteId && sitePages.map((p) => (
              <NavLink key={p.id} href={siteHref(siteId, p.id)} active={page === p.id}>
                {p.label}
                {p.id === "alerts" && openAlerts && openAlerts.open > 0 && (
                  <span className={`num ml-2 rounded px-1.5 py-0.5 text-[11px] font-semibold ${openAlerts.critical > 0 ? "bg-red-500 text-white" : "bg-amber-400 text-slate-900"}`}>{openAlerts.open}</span>
                )}
              </NavLink>
            ))}
            {user.isAdmin && <NavLink href="#/audit" active={route.view === "audit"}>Audit Log</NavLink>}
          </nav>
          <div className="ml-auto flex flex-wrap items-center gap-2 text-xs text-slate-400">
            {status}
            <span className="ml-2"><Clock /></span>
            <span className="ml-2 border-l border-edge pl-3 text-slate-300">{user.userName} · {user.role}</span>
            <button type="button" onClick={onLogout} className="rounded-md px-2 py-1 text-slate-300 ring-1 ring-inset ring-slate-700 hover:bg-slate-800">Sign out</button>
          </div>
        </div>
      </header>
      <main className="mx-auto w-full max-w-[1600px] flex-1 px-5 py-5">
        {notice && <p role="alert" className="mb-4 rounded-md border border-red-500/40 bg-red-500/10 px-4 py-2.5 text-sm text-red-200">{notice}</p>}
        {children}
      </main>
      <footer className="border-t border-edge px-5 py-2 text-center text-xs text-slate-500">
        Data refreshes every 2–5 s from the backend API{lastUpdated && ` · last update ${lastUpdated.toISOString().slice(11, 19)} UTC`}
      </footer>
    </div>
  );
}
