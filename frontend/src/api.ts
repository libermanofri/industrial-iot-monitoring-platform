// Typed client for the backend REST API (served through the nginx reverse proxy at /api).

export type Severity = "Information" | "Warning" | "Critical";
export type AlertStatus = "Active" | "Acknowledged" | "Resolved";
export type MetricValue = number | boolean | string;

export interface Site {
  siteId: string;
  name: string;
  gatewayId: string;
}

export interface CurrentUser {
  userName: string;
  role: "Admin" | "Operator" | "Viewer";
  canOperate: boolean;
  isAdmin: boolean;
  sites: Site[];
}

export type SiteHealth = "Unknown" | "Healthy" | "Warning" | "Critical" | "Offline";
export type PowerSource = "mains" | "generator" | "ups-battery" | "none" | "unknown";
export interface DeviceCounts { total: number; online: number; offline: number; inMaintenance: number; withInvalidReadings: number }

export interface SiteCard extends Site {
  health: SiteHealth;
  healthReason: string;
  gatewayOnline: boolean | null;
  devices: DeviceCounts;
  powerSource: PowerSource;
  upsBatteryPercentage: number | null;
  roomTemperature: number | null;
  openAlerts: number;
  criticalAlerts: number;
  lastTelemetryAt: string | null;
}

export interface FleetOverview {
  generatedAt: string;
  totals: {
    sites: number; healthySites: number; warningSites: number; criticalSites: number; offlineSites: number; unknownSites: number;
    devices: number; onlineDevices: number; offlineDevices: number; openAlerts: number; criticalAlerts: number;
  };
  sites: SiteCard[];
}

/** Quality answers "is the value valid?"; freshness answers "is it recent?". They are independent. */
export interface MetricQuality {
  validity: "Good" | "Invalid" | "Missing";
  reason: string | null;
  lastGoodAt: string | null;
  rejectedValue: MetricValue | null;
  rejectedAt: string | null;
  /** The last value received was invalid; stays true while newer samples omit the metric. */
  unresolved: boolean;
}
export type Freshness = "Live" | "Stale" | "Missing";

export interface Maintenance {
  id: string;
  deviceId: string;
  startedAt: string;
  expiresAt: string;
  remainingSeconds: number;
  reason: string;
  startedBy: string;
}

export interface Device {
  siteId: string;
  deviceId: string;
  deviceType: string;
  displayName: string;
  location: string | null;
  status: "online" | "offline" | "unknown";
  online: boolean;
  freshness: Freshness;
  communicationStatus: string | null;
  lastSeenAt: string | null;
  secondsSinceLastSeen: number | null;
  firstSeenAt: string | null;
  messageCount: number;
  openAlerts: number;
  highestOpenSeverity: Severity | null;
  metricsAreLive: boolean;
  metrics: Record<string, MetricValue>;
  quality: Record<string, MetricQuality>;
  units: Record<string, string>;
  maintenance: Maintenance | null;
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

export interface CommandResult { commandId: string; scenario: string; deviceId: string | null; result: string; at: string }

export interface SimulationState {
  simulator: {
    activeScenarios: string[];
    communicationLossDevices: string[];
    sensorFaultDevices: string[];
    mainsAvailable: boolean;
    generatorState: string;
    upsBatteryPercentage: number;
    roomTemperature: number;
    speed: number;
    lastCommand: CommandResult | null;
  } | null;
  simulatorReportedAt: string | null;
  gateway: { faults: { scenario: string; deviceId: string; expiresAt: string }[]; lastCommand: CommandResult | null } | null;
  gatewayReportedAt: string | null;
}

export interface Overview {
  siteId: string;
  siteName: string;
  health: SiteHealth;
  healthReason: string;
  generatedAt: string;
  mqttConnected: boolean;
  gatewayId: string;
  gatewayOnline: boolean | null;
  lastTelemetryAt: string | null;
  devices: DeviceCounts;
  alerts: { open: number; active: number; acknowledged: number; critical: number; warning: number; information: number };
  power: {
    source: PowerSource;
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
  category: "Physical" | "Telemetry" | "Reset";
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

export interface CommandStatus { commandId: string; status: "Submitted" | "Applied" | "Rejected" | "Unconfirmed" }

/** Average and maximum over the last 60 s; null when nothing was measured. */
export interface WindowStats { count: number; average: number | null; max: number | null }

export interface TelemetryHealth {
  siteId: string;
  windowSeconds: number;
  messagesPerSecond: number;
  gatewayOnline: boolean | null;
  devicesOnline: number;
  devicesTotal: number;
  devices: {
    deviceId: string; displayName: string; online: boolean; freshness: Freshness; lastSeenAt: string | null; messagesPerSecond: number;
    pollDurationMs: WindowStats; sampleAgeMs: WindowStats; invalidMetrics: string[]; messageCount: number;
    counters: { duplicates: number; late: number; invalidMeasurements: number; sequenceGaps: number; missingSamples: number; outOfOrderSamples: number; lastSequenceGapAt: string | null };
  }[];
}

export interface InfrastructureStatus {
  mqttConnected: boolean; mqttConnectedSince: string | null; queueDepth: number; windowSeconds: number;
  queueWaitMs: WindowStats; processingMs: WindowStats; databaseWriteMs: WindowStats;
}

export interface AuditEntry {
  id: number; timestamp: string; userName: string; role: string | null; siteId: string | null;
  action: string; resource: string | null; outcome: string; commandId: string | null;
}

export class ApiError extends Error {
  constructor(message: string, public status: number) {
    super(message);
  }
}

/** Called when the server no longer accepts the session (expired, or ended in another tab). */
let onSessionLost: () => void = () => {};
export const setSessionLostHandler = (handler: () => void) => { onSessionLost = handler; };

async function request<T>(path: string, init: RequestInit = {}): Promise<T> {
  const headers = new Headers(init.headers);
  headers.set("Accept", "application/json");
  if (init.body) headers.set("Content-Type", "application/json");
  if (init.method && init.method !== "GET") {
    // The token belongs to the current user, so it is fetched for every change instead of being cached across logins.
    const antiforgery = await request<{ token: string; headerName: string }>("/api/auth/antiforgery");
    headers.set(antiforgery.headerName, antiforgery.token);
  }
  const res = await fetch(path, { ...init, headers, credentials: "same-origin" });
  if (!res.ok) {
    if (res.status === 401 && !path.startsWith("/api/auth/")) onSessionLost();
    let detail = res.statusText;
    try {
      const body = await res.json();
      detail = body.detail ?? body.title ?? detail;
    } catch {
      /* non-JSON error body */
    }
    throw new ApiError(detail || `HTTP ${res.status}`, res.status);
  }
  return (res.status === 204 ? undefined : await res.json()) as T;
}

const qs = (params: Record<string, string | number | undefined>) => {
  const p = new URLSearchParams();
  Object.entries(params).forEach(([k, v]) => v !== undefined && v !== "" && p.set(k, String(v)));
  const s = p.toString();
  return s ? `?${s}` : "";
};

const post = <T>(path: string, body?: unknown) => request<T>(path, { method: "POST", body: body === undefined ? undefined : JSON.stringify(body) });

/** Calls that are not tied to one site. */
export const api = {
  me: (signal?: AbortSignal) => request<CurrentUser>("/api/auth/me", { signal }),
  login: (userName: string, password: string) => post<CurrentUser>("/api/auth/login", { userName, password }),
  logout: () => post<void>("/api/auth/logout"),
  fleet: (signal?: AbortSignal) => request<FleetOverview>("/api/fleet/overview", { signal }),
  audit: (filter: { userName?: string; action?: string; outcome?: string; siteId?: string }, page: number, signal?: AbortSignal) =>
    request<Paged<AuditEntry>>(`/api/audit${qs({ ...filter, page, pageSize: 25 })}`, { signal }),
  infrastructure: (signal?: AbortSignal) => request<InfrastructureStatus>("/api/infrastructure/status", { signal }),
  infrastructureEvents: (signal?: AbortSignal) => request<Paged<EventEntry>>("/api/infrastructure/events?pageSize=10", { signal }),
};

/** All calls of one site. A page receives this object, so it cannot mix up site IDs. */
export const siteApi = (siteId: string) => {
  const base = `/api/sites/${encodeURIComponent(siteId)}`;
  const device = (id: string) => `${base}/devices/${encodeURIComponent(id)}`;
  return {
    siteId,
    overview: (signal?: AbortSignal) => request<Overview>(`${base}/overview`, { signal }),
    devices: (signal?: AbortSignal) => request<Device[]>(`${base}/devices`, { signal }),
    telemetry: (id: string, minutes = 10, limit = 400, signal?: AbortSignal) =>
      request<TelemetryHistory>(`${device(id)}/telemetry${qs({ minutes, limit })}`, { signal }),
    telemetryHealth: (signal?: AbortSignal) => request<TelemetryHealth>(`${base}/telemetry-health`, { signal }),
    activeAlerts: (severity?: string, deviceId?: string, signal?: AbortSignal) =>
      request<Alert[]>(`${base}/alerts/active${qs({ severity, deviceId })}`, { signal }),
    alertHistory: (severity?: string, deviceId?: string, page = 1, signal?: AbortSignal) =>
      request<Paged<Alert>>(`${base}/alerts/history${qs({ severity, deviceId, page, pageSize: 25 })}`, { signal }),
    incidents: (page = 1, signal?: AbortSignal) => request<Paged<Incident>>(`${base}/incidents${qs({ page, pageSize: 10 })}`, { signal }),
    events: (signal?: AbortSignal) => request<Paged<EventEntry>>(`${base}/events?pageSize=50`, { signal }),
    acknowledge: (id: string) => post<Alert>(`${base}/alerts/${id}/acknowledge`),
    scenarios: (signal?: AbortSignal) => request<Scenario[]>(`${base}/simulation/scenarios`, { signal }),
    simulationState: (signal?: AbortSignal) => request<SimulationState>(`${base}/simulation/state`, { signal }),
    trigger: (scenario: string, deviceId?: string) => post<CommandResponse>(`${base}/simulation/${scenario}${qs({ deviceId })}`),
    commandStatus: (commandId: string, signal?: AbortSignal) => request<CommandStatus>(`${base}/simulation/commands/${commandId}`, { signal }),
    startMaintenance: (id: string, durationMinutes: number, reason: string) =>
      post<Maintenance>(`${device(id)}/maintenance`, { durationMinutes, reason }),
    endMaintenance: (id: string) => request<void>(`${device(id)}/maintenance`, { method: "DELETE" }),
  };
};
export type SiteApi = ReturnType<typeof siteApi>;

declare global {
  interface Window {
    __APP_CONFIG__?: { grafanaUrl?: string };
  }
}

export const grafanaUrl = () => window.__APP_CONFIG__?.grafanaUrl ?? "https://localhost:3444";
