import { useEffect, useState } from "react";
import { api } from "./api";
import { Pill } from "./components/ui";
import { Alerts } from "./pages/Alerts";
import { Devices } from "./pages/Devices";
import { Overview } from "./pages/Overview";
import { Simulation } from "./pages/Simulation";
import { usePolling } from "./usePolling";

type Page = "overview" | "devices" | "alerts" | "simulation";
const pages: { id: Page; label: string }[] = [
  { id: "overview", label: "Overview" },
  { id: "devices", label: "Devices" },
  { id: "alerts", label: "Alerts & Incidents" },
  { id: "simulation", label: "Simulation Control" },
];

const fromHash = (): Page => {
  const h = window.location.hash.replace("#/", "") as Page;
  return pages.some((p) => p.id === h) ? h : "overview";
};

function Clock() {
  const [now, setNow] = useState(new Date());
  useEffect(() => {
    const t = setInterval(() => setNow(new Date()), 1000);
    return () => clearInterval(t);
  }, []);
  return <span className="num">{now.toISOString().slice(11, 19)} UTC</span>;
}

export default function App() {
  const [page, setPage] = useState<Page>(fromHash);
  const status = usePolling((s) => api.overview(s), 3000);

  useEffect(() => {
    const onHash = () => setPage(fromHash());
    window.addEventListener("hashchange", onHash);
    return () => window.removeEventListener("hashchange", onHash);
  }, []);

  const o = status.data;
  const apiOk = !status.error && !!o;
  const alerts = o?.alerts;

  return (
    <div className="flex min-h-full flex-col">
      <header className="sticky top-0 z-10 border-b border-edge bg-slate-950/95 backdrop-blur">
        <div className="mx-auto flex max-w-[1600px] flex-wrap items-center gap-x-6 gap-y-2 px-5 py-3">
          <div className="flex items-center gap-3">
            <svg aria-hidden viewBox="0 0 32 32" className="h-7 w-7"><rect width="32" height="32" rx="6" fill="#111a2e" /><path d="M17 4 8 18h7l-1 10 9-14h-7z" fill="#34d399" /></svg>
            <div>
              <div className="text-sm font-semibold text-slate-100">Industrial Monitoring Platform</div>
              <div className="text-xs text-slate-400">Site {o?.siteId ?? "site01"} · Critical infrastructure (simulated devices)</div>
            </div>
          </div>
          <nav aria-label="Main" className="flex flex-wrap gap-1">
            {pages.map((p) => (
              <a key={p.id} href={`#/${p.id}`} aria-current={page === p.id ? "page" : undefined}
                className={`rounded-md px-3 py-1.5 text-sm font-medium ${page === p.id ? "bg-slate-800 text-white" : "text-slate-400 hover:bg-slate-800/50 hover:text-slate-200"}`}>
                {p.label}
                {p.id === "alerts" && alerts && alerts.open > 0 && (
                  <span className={`num ml-2 rounded px-1.5 py-0.5 text-[11px] font-semibold ${alerts.critical > 0 ? "bg-red-500 text-white" : "bg-amber-400 text-slate-900"}`}>{alerts.open}</span>
                )}
              </a>
            ))}
          </nav>
          <div className="ml-auto flex flex-wrap items-center gap-2 text-xs text-slate-400">
            <Pill tone={apiOk ? "ok" : "crit"} title="Backend REST API reachable">API</Pill>
            <Pill tone={o?.mqttConnected ? "ok" : o ? "crit" : "neutral"} title="Backend connected to the MQTT broker">MQTT</Pill>
            <Pill tone={o?.gatewayOnline ? "ok" : o?.gatewayOnline === false ? "crit" : "neutral"} title="IoT gateway availability (MQTT last will)">Gateway</Pill>
            <span className="ml-2"><Clock /></span>
          </div>
        </div>
      </header>
      <main className="mx-auto w-full max-w-[1600px] flex-1 px-5 py-5">
        {page === "overview" && <Overview />}
        {page === "devices" && <Devices />}
        {page === "alerts" && <Alerts />}
        {page === "simulation" && <Simulation />}
      </main>
      <footer className="border-t border-edge px-5 py-2 text-center text-xs text-slate-500">
        Data refreshes every 2–5 s from the backend API · last update {status.lastUpdated ? status.lastUpdated.toISOString().slice(11, 19) + " UTC" : "—"}
      </footer>
    </div>
  );
}
