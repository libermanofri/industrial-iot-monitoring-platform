// Typed client for the backend REST API (served through the nginx reverse proxy at /api).

export type Severity = "Information" | "Warning" | "Critical";
export type AlertStatus = "Active" | "Acknowledged" | "Resolved";
export type MetricValue = number | boolean | string;

export interface Device {
  id: string;
  deviceType: string;
  displayName: string;
  location: string | null;
  siteId: string;
  status: "online" | "offline" | "unknown";
  online: boolean;
  communicationStatus: string | null;
  lastSeenAt: string | null;
  secondsSinceLastSeen: number | null;
  firstSeenAt: string;
  messageCount: number;
  openAlerts: number;
  highestOpenSeverity: Severity | null;
  metricsAreLive: boolean;
  metrics: Record<string, MetricValue>;
  units: Record<string, string>;
}

export interface Alert {
  id: string;
  deviceId: string;
  deviceName: string;
  alertType: string;
  severity: Severity;
  peakSeverity: Severity;
  status: AlertStatus;
  description: string;
  value: number | null;
  triggeredAt: string;
  acknowledgedAt: string | null;
  acknowledgedBy: string | null;
  resolvedAt: string | null;
  durationSeconds: number;
  incidentId: string | null;
}

export interface Incident {
  id: string;
  title: string;
  severity: Severity;
  status: "Open" | "Resolved";
  startedAt: string;
  resolvedAt: string | null;
  durationSeconds: number;
  alertCount: number;
  openAlertCount: number;
  devices: string[];
  alerts: Alert[];
}

export interface Paged<T> {
  items: T[];
  page: number;
  pageSize: number;
  totalCount: number;
}

export interface SimulationState {
  activeScenarios: string[];
  communicationLossDevices: string[];
  mainsAvailable: boolean;
  generatorState: string;
  upsBatteryPercentage: number;
  roomTemperature: number;
  speed: number;
  timestamp: string;
  lastCommand: { commandId: string; scenario: string; deviceId: string | null; result: string; at: string } | null;
}

export interface Overview {
  siteId: string;
  generatedAt: string;
  mqttConnected: boolean;
  gatewayOnline: boolean | null;
  devices: { total: number; online: number; offline: number };
  alerts: { open: number; active: number; acknowledged: number; critical: number; warning: number; information: number };
  power: {
    source: "mains" | "generator" | "ups-battery" | "none" | "unknown";
    mainsAvailable: boolean | null;
    upsBatteryPercentage: number | null;
    upsOnBattery: boolean | null;
    upsRuntimeMinutes: number | null;
    upsLoadPercentage: number | null;
    generatorState: string | null;
    generatorFuelPercentage: number | null;
    powerConsumptionWatts: number | null;
    panelVoltage: number | null;
  };
  environment: {
    roomTemperature: number | null;
    coldAisleTemperature: number | null;
    humidity: number | null;
    coolingActive: boolean | null;
    setpoint: number | null;
  };
  simulation: SimulationState | null;
  recentIncidents: Incident[];
}

export interface TelemetryHistory {
  deviceId: string;
  count: number;
  points: { timestamp: string; sequence: number; metrics: Record<string, MetricValue> }[];
}

export interface EventEntry {
  id: number;
  timestamp: string;
  category: string;
  eventType: string;
  deviceId: string | null;
  severity: Severity | null;
  message: string;
}

export interface Scenario {
  name: string;
  description: string;
  acceptsDeviceId: boolean;
}

export interface CommandResponse {
  commandId: string;
  scenario: string;
  deviceId: string | null;
  issuedAt: string;
  message: string;
}

export class ApiError extends Error {
  constructor(message: string, public status: number) {
    super(message);
  }
}

async function request<T>(path: string, init?: RequestInit): Promise<T> {
  const res = await fetch(path, { ...init, headers: { Accept: "application/json", ...(init?.body ? { "Content-Type": "application/json" } : {}) } });
  if (!res.ok) {
    let detail = res.statusText;
    try {
      const body = await res.json();
      detail = body.detail ?? body.title ?? detail;
    } catch {
      /* non-JSON error body */
    }
    throw new ApiError(detail || `HTTP ${res.status}`, res.status);
  }
  return (await res.json()) as T;
}

const qs = (params: Record<string, string | number | undefined>) => {
  const p = new URLSearchParams();
  Object.entries(params).forEach(([k, v]) => v !== undefined && v !== "" && p.set(k, String(v)));
  const s = p.toString();
  return s ? `?${s}` : "";
};

export const api = {
  overview: (signal?: AbortSignal) => request<Overview>("/api/overview", { signal }),
  devices: (signal?: AbortSignal) => request<Device[]>("/api/devices", { signal }),
  telemetry: (id: string, minutes = 10, limit = 400, signal?: AbortSignal) =>
    request<TelemetryHistory>(`/api/devices/${encodeURIComponent(id)}/telemetry${qs({ minutes, limit })}`, { signal }),
  activeAlerts: (severity?: string, deviceId?: string, signal?: AbortSignal) =>
    request<Alert[]>(`/api/alerts/active${qs({ severity, deviceId })}`, { signal }),
  alertHistory: (severity?: string, deviceId?: string, page = 1, signal?: AbortSignal) =>
    request<Paged<Alert>>(`/api/alerts/history${qs({ severity, deviceId, page, pageSize: 25 })}`, { signal }),
  incidents: (page = 1, signal?: AbortSignal) => request<Paged<Incident>>(`/api/incidents${qs({ page, pageSize: 10 })}`, { signal }),
  events: (signal?: AbortSignal) => request<Paged<EventEntry>>("/api/events?pageSize=50", { signal }),
  acknowledge: (id: string) =>
    request<Alert>(`/api/alerts/${id}/acknowledge`, { method: "POST", body: JSON.stringify({ acknowledgedBy: "dashboard operator" }) }),
  scenarios: (signal?: AbortSignal) => request<Scenario[]>("/api/simulation/scenarios", { signal }),
  trigger: (scenario: string, deviceId?: string) =>
    request<CommandResponse>(`/api/simulation/${scenario}${qs({ deviceId })}`, { method: "POST" }),
};

declare global {
  interface Window {
    __APP_CONFIG__?: { grafanaUrl?: string };
  }
}

export const grafanaUrl = () => window.__APP_CONFIG__?.grafanaUrl ?? "http://localhost:3101";
