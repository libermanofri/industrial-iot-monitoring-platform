import type { MetricValue, Severity } from "./api";

export const fmtNumber = (v: number | null | undefined, digits = 1) =>
  v === null || v === undefined || Number.isNaN(v) ? "—" : v.toLocaleString("en-US", { minimumFractionDigits: digits, maximumFractionDigits: digits });

export const fmtTime = (iso: string | null | undefined) =>
  iso ? new Date(iso).toLocaleTimeString("en-GB", { hour12: false }) : "—";

export const fmtDateTime = (iso: string | null | undefined) =>
  iso ? new Date(iso).toLocaleString("en-GB", { hour12: false, day: "2-digit", month: "short", hour: "2-digit", minute: "2-digit", second: "2-digit" }) : "—";

export function fmtDuration(seconds: number | null | undefined) {
  if (seconds === null || seconds === undefined) return "—";
  const s = Math.max(0, Math.round(seconds));
  if (s < 60) return `${s}s`;
  if (s < 3600) return `${Math.floor(s / 60)}m ${s % 60}s`;
  return `${Math.floor(s / 3600)}h ${Math.floor((s % 3600) / 60)}m`;
}

export function fmtAgo(seconds: number | null | undefined) {
  if (seconds === null || seconds === undefined) return "never";
  return `${fmtDuration(seconds)} ago`;
}

export function fmtMetric(value: MetricValue | undefined, unit?: string) {
  if (value === undefined || value === null) return "—";
  if (typeof value === "boolean") return value ? "Yes" : "No";
  if (typeof value === "number") {
    const digits = Number.isInteger(value) ? 0 : unit === "Hz" ? 2 : 1;
    return `${value.toLocaleString("en-US", { minimumFractionDigits: digits, maximumFractionDigits: digits })}${unit ? ` ${unit}` : ""}`;
  }
  return value.replaceAll("_", " ");
}

/** "batteryPercentage" -> "Battery percentage" */
export const humanize = (key: string) =>
  key.replace(/([a-z])([A-Z])/g, "$1 $2").replace(/^./, (c) => c.toUpperCase()).replace(/ ([A-Z])/g, (_, c: string) => ` ${c.toLowerCase()}`);

export const deviceTypeLabel: Record<string, string> = {
  ups: "UPS",
  generator: "Generator",
  hvac: "HVAC",
  electrical_panel: "Electrical panel",
  ip_camera: "IP camera",
  environmental_sensor: "Environmental sensor",
};

export const severityRank: Record<Severity, number> = { Information: 0, Warning: 1, Critical: 2 };
