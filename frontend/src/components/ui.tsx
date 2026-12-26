import type { ReactNode } from "react";
import type { Freshness, PowerSource, Severity, SiteHealth } from "../api";

export function Card({ title, actions, children, className = "" }: { title?: ReactNode; actions?: ReactNode; children: ReactNode; className?: string }) {
  return (
    <section className={`rounded-lg border border-edge bg-panel ${className}`}>
      {(title || actions) && (
        <header className="flex items-center justify-between gap-3 border-b border-edge px-4 py-2.5">
          <h2 className="text-xs font-semibold uppercase tracking-wider text-slate-400">{title}</h2>
          {actions}
        </header>
      )}
      <div className="p-4">{children}</div>
    </section>
  );
}

export type Tone = "ok" | "warn" | "crit" | "info" | "neutral";

const toneClasses: Record<Tone, string> = {
  ok: "bg-emerald-500/15 text-emerald-300 ring-emerald-500/30",
  warn: "bg-amber-400/15 text-amber-300 ring-amber-400/30",
  crit: "bg-red-500/15 text-red-300 ring-red-500/40",
  info: "bg-sky-500/15 text-sky-300 ring-sky-500/30",
  neutral: "bg-slate-500/15 text-slate-300 ring-slate-500/30",
};
const dotClasses: Record<Tone, string> = {
  ok: "bg-emerald-400", warn: "bg-amber-400", crit: "bg-red-400", info: "bg-sky-400", neutral: "bg-slate-400",
};

/** Status label: always text + colour, never colour alone (accessibility). */
export function Pill({ tone, children, title }: { tone: Tone; children: ReactNode; title?: string }) {
  return (
    <span title={title} className={`inline-flex items-center gap-1.5 whitespace-nowrap rounded px-2 py-0.5 text-xs font-medium ring-1 ring-inset ${toneClasses[tone]}`}>
      <span aria-hidden className={`h-1.5 w-1.5 rounded-full ${dotClasses[tone]}`} />
      {children}
    </span>
  );
}

export const severityTone = (s: Severity | null | undefined): Tone =>
  s === "Critical" ? "crit" : s === "Warning" ? "warn" : s === "Information" ? "info" : "neutral";

export function SeverityBadge({ severity }: { severity: Severity }) {
  return <Pill tone={severityTone(severity)}>{severity}</Pill>;
}

export function DeviceStatus({ status }: { status: "online" | "offline" | "unknown" }) {
  return <Pill tone={status === "online" ? "ok" : status === "offline" ? "crit" : "neutral"}>{status === "online" ? "Online" : status === "offline" ? "Offline" : "Unknown"}</Pill>;
}

const healthTones: Record<SiteHealth, Tone> = { Healthy: "ok", Warning: "warn", Critical: "crit", Offline: "crit", Unknown: "neutral" };

export function HealthPill({ health }: { health: SiteHealth }) {
  return <Pill tone={healthTones[health]}>{health}</Pill>;
}

export function FreshnessPill({ freshness }: { freshness: Freshness }) {
  return <Pill tone={freshness === "Live" ? "ok" : freshness === "Stale" ? "crit" : "neutral"}>{freshness}</Pill>;
}

export const powerSources: Record<PowerSource, { text: string; tone: Tone }> = {
  mains: { text: "Utility mains", tone: "ok" },
  generator: { text: "Generator", tone: "warn" },
  "ups-battery": { text: "UPS battery", tone: "crit" },
  none: { text: "No supply", tone: "crit" },
  unknown: { text: "Unknown", tone: "neutral" },
};

export function Kpi({ label, value, unit, tone = "neutral", hint }: { label: string; value: ReactNode; unit?: string; tone?: Tone; hint?: ReactNode }) {
  const accent: Record<Tone, string> = {
    ok: "border-l-emerald-400", warn: "border-l-amber-400", crit: "border-l-red-400", info: "border-l-sky-400", neutral: "border-l-slate-600",
  };
  const text: Record<Tone, string> = {
    ok: "text-slate-50", warn: "text-amber-200", crit: "text-red-200", info: "text-slate-50", neutral: "text-slate-50",
  };
  return (
    <div className={`rounded-lg border border-edge border-l-4 bg-panel px-4 py-3 ${accent[tone]}`}>
      <div className="text-[11px] font-semibold uppercase tracking-wider text-slate-400">{label}</div>
      <div className={`num mt-1 text-2xl font-semibold ${text[tone]}`}>
        {value}
        {unit && <span className="ml-1 text-sm font-normal text-slate-400">{unit}</span>}
      </div>
      {hint && <div className="mt-0.5 truncate text-xs text-slate-400">{hint}</div>}
    </div>
  );
}

export function ErrorBanner({ message }: { message: string }) {
  return (
    <div role="alert" className="rounded-md border border-red-500/40 bg-red-500/10 px-4 py-2.5 text-sm text-red-200">
      <span className="font-semibold">Data unavailable:</span> {message}. Values shown may be outdated.
    </div>
  );
}

export function Loading({ label = "Loading…" }: { label?: string }) {
  return <div className="py-8 text-center text-sm text-slate-400" role="status">{label}</div>;
}

export function Empty({ children }: { children: ReactNode }) {
  return <div className="py-6 text-center text-sm text-slate-400">{children}</div>;
}

export function Button({ children, onClick, variant = "default", disabled, title, type = "button" }: {
  children: ReactNode; onClick?: () => void; variant?: "default" | "danger" | "primary" | "ghost"; disabled?: boolean; title?: string; type?: "button" | "submit";
}) {
  const styles = {
    default: "bg-slate-800 text-slate-100 hover:bg-slate-700 ring-slate-600",
    primary: "bg-emerald-600 text-white hover:bg-emerald-500 ring-emerald-500",
    danger: "bg-red-600/90 text-white hover:bg-red-500 ring-red-500",
    ghost: "bg-transparent text-slate-300 hover:bg-slate-800 ring-slate-700",
  }[variant];
  return (
    <button type={type} title={title} onClick={onClick} disabled={disabled}
      className={`inline-flex items-center justify-center gap-2 rounded-md px-3 py-1.5 text-sm font-medium ring-1 ring-inset transition-colors disabled:cursor-not-allowed disabled:opacity-50 ${styles}`}>
      {children}
    </button>
  );
}

export function Table({ children }: { children: ReactNode }) {
  return (
    <div className="overflow-x-auto">
      <table className="w-full min-w-[640px] border-collapse text-left text-sm">{children}</table>
    </div>
  );
}

export const th = "border-b border-edge px-3 py-2 text-[11px] font-semibold uppercase tracking-wider text-slate-400";
export const td = "border-b border-edge/60 px-3 py-2 align-top";
