import { api, grafanaUrl, type SiteCard } from "../api";
import { Card, Empty, ErrorBanner, HealthPill, Kpi, Loading, Pill, powerSources } from "../components/ui";
import { fmtAgo, fmtNumber } from "../format";
import { siteHref } from "../route";
import { usePolling } from "../usePolling";

export function Fleet({ isAdmin }: { isAdmin: boolean }) {
  const fleet = usePolling((s) => api.fleet(s), 2500);
  if (fleet.loading && !fleet.data) return <Loading label="Loading fleet overview…" />;
  const f = fleet.data;
  if (!f) return <ErrorBanner message={fleet.error ?? "No data"} />;
  const t = f.totals;

  return (
    <div className="space-y-5">
      <div className="flex flex-wrap items-center justify-between gap-3">
        <h1 className="text-lg font-semibold text-slate-100">Fleet overview</h1>
        {isAdmin && <a href={grafanaUrl()} target="_blank" rel="noreferrer" className="text-sm font-medium text-sky-300 hover:underline">Open Grafana ↗</a>}
      </div>
      {fleet.error && <ErrorBanner message={fleet.error} />}

      <div className="grid grid-cols-2 gap-3 md:grid-cols-5">
        <Kpi label="Sites" value={t.sites} hint={t.unknownSites > 0 ? `${t.unknownSites} in unknown state` : "you have access to"} />
        <Kpi label="Healthy" value={t.healthySites} tone={t.healthySites === t.sites ? "ok" : "neutral"} />
        <Kpi label="With warnings" value={t.warningSites} tone={t.warningSites > 0 ? "warn" : "ok"} />
        <Kpi label="Critical sites" value={t.criticalSites} tone={t.criticalSites > 0 ? "crit" : "ok"} />
        <Kpi label="Offline sites" value={t.offlineSites} tone={t.offlineSites > 0 ? "crit" : "ok"} />
        <Kpi label="Devices" value={t.devices} />
        <Kpi label="Online devices" value={t.onlineDevices} tone={t.onlineDevices === t.devices ? "ok" : "warn"} />
        <Kpi label="Offline devices" value={t.offlineDevices} tone={t.offlineDevices > 0 ? "crit" : "ok"} />
        <Kpi label="Active alerts" value={t.openAlerts} tone={t.criticalAlerts > 0 ? "crit" : t.openAlerts > 0 ? "warn" : "ok"} hint="open, including acknowledged" />
        <Kpi label="Critical alerts" value={t.criticalAlerts} tone={t.criticalAlerts > 0 ? "crit" : "ok"} />
      </div>

      {f.sites.length === 0 ? <Card><Empty>No site is assigned to your account.</Empty></Card> : (
        <div className="grid gap-4 lg:grid-cols-2 xl:grid-cols-3">
          {f.sites.map((s) => <SiteSummary key={s.siteId} site={s} now={f.generatedAt} />)}
        </div>
      )}
    </div>
  );
}

const borders = { Healthy: "border-edge", Warning: "border-amber-400/50", Critical: "border-red-500/60", Offline: "border-red-500/60", Unknown: "border-slate-600" };

function SiteSummary({ site: s, now }: { site: SiteCard; now: string }) {
  const source = powerSources[s.powerSource];
  const age = s.lastTelemetryAt ? (new Date(now).getTime() - new Date(s.lastTelemetryAt).getTime()) / 1000 : null;
  return (
    <section aria-label={s.name} className={`flex flex-col rounded-lg border bg-panel ${borders[s.health]}`}>
      <header className="flex items-start justify-between gap-3 border-b border-edge px-4 py-3">
        <div>
          <h2 className="font-semibold text-slate-100">{s.name}</h2>
          <div className="font-mono text-xs text-slate-500">{s.siteId}</div>
        </div>
        <HealthPill health={s.health} />
      </header>
      <div className="flex-1 space-y-3 p-4 text-sm">
        <p className="text-slate-400">{s.healthReason}</p>
        {s.health !== "Critical" && s.criticalAlerts > 0 && (
          <p role="alert" className="rounded-md border border-red-500/40 bg-red-500/10 px-3 py-1.5 text-red-200">{s.criticalAlerts} critical alert{s.criticalAlerts > 1 ? "s" : ""} still open</p>
        )}
        <dl className="grid grid-cols-2 gap-x-4 gap-y-2.5">
          <dt className="text-slate-400">Gateway</dt>
          <dd><Pill tone={s.gatewayOnline ? "ok" : s.gatewayOnline === false ? "crit" : "neutral"}>{s.gatewayOnline ? "Online" : s.gatewayOnline === false ? "Offline" : "Unknown"}</Pill></dd>
          <dt className="text-slate-400">Devices online</dt>
          <dd className="num">{s.devices.online} / {s.devices.total}{s.devices.inMaintenance > 0 && <span className="text-slate-400"> · {s.devices.inMaintenance} in maintenance</span>}</dd>
          <dt className="text-slate-400">Power source</dt>
          <dd><Pill tone={source.tone}>{source.text}</Pill></dd>
          <dt className="text-slate-400">UPS battery</dt>
          <dd className="num">{s.upsBatteryPercentage === null ? "—" : `${fmtNumber(s.upsBatteryPercentage)} %`}</dd>
          <dt className="text-slate-400">Room temperature</dt>
          <dd className="num">{s.roomTemperature === null ? "—" : `${fmtNumber(s.roomTemperature)} °C`}</dd>
          <dt className="text-slate-400">Open alerts</dt>
          <dd className="num">{s.openAlerts}{s.criticalAlerts > 0 && <span className="text-red-300"> · {s.criticalAlerts} critical</span>}</dd>
          <dt className="text-slate-400">Last telemetry</dt>
          <dd className={`num ${age !== null && age > 10 ? "text-red-300" : ""}`}>{fmtAgo(age)}</dd>
        </dl>
      </div>
      <a href={siteHref(s.siteId)} className="border-t border-edge px-4 py-2.5 text-center text-sm font-medium text-sky-300 hover:bg-slate-800/50">View site<span className="sr-only"> {s.name}</span> →</a>
    </section>
  );
}
