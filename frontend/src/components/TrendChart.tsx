import { CartesianGrid, Legend, Line, LineChart, ReferenceLine, ResponsiveContainer, Tooltip, XAxis, YAxis } from "recharts";
import { fmtTime } from "../format";

export interface Series {
  key: string;
  label: string;
  color: string;
}

export interface TrendPoint {
  t: number;
  [key: string]: number | null;
}

/** Time-series line chart. Gaps (null) are not bridged, so outages remain visible. */
export function TrendChart({ data, series, unit, domain, thresholds = [], height = 220 }: {
  data: TrendPoint[]; series: Series[]; unit: string; domain?: [number | "auto", number | "auto"];
  thresholds?: { value: number; color: string; label: string }[]; height?: number;
}) {
  return (
    <div style={{ height }}>
      <ResponsiveContainer width="100%" height="100%">
        <LineChart data={data} margin={{ top: 8, right: 12, bottom: 0, left: -8 }}>
          <CartesianGrid stroke="#1f2a44" strokeDasharray="3 3" />
          <XAxis dataKey="t" type="number" scale="time" domain={["dataMin", "dataMax"]} tickFormatter={(t) => fmtTime(new Date(t).toISOString())}
            stroke="#64748b" fontSize={11} tickMargin={6} minTickGap={40} />
          <YAxis stroke="#64748b" fontSize={11} domain={domain ?? ["auto", "auto"]} width={52}
            tickFormatter={(v: number) => `${Math.round(v * 10) / 10}`} />
          <Tooltip
            contentStyle={{ background: "#0d1526", border: "1px solid #1f2a44", borderRadius: 6, fontSize: 12 }}
            labelFormatter={(t) => fmtTime(new Date(Number(t)).toISOString())}
            formatter={(v, name) => [`${typeof v === "number" ? v.toFixed(1) : v} ${unit}`, name]}
          />
          <Legend wrapperStyle={{ fontSize: 12 }} iconType="plainline" />
          {thresholds.map((th) => (
            <ReferenceLine key={th.label} y={th.value} stroke={th.color} strokeDasharray="4 4"
              label={{ value: th.label, fill: th.color, fontSize: 10, position: "insideTopRight" }} />
          ))}
          {series.map((s) => (
            <Line key={s.key} dataKey={s.key} name={s.label} stroke={s.color} dot={false} strokeWidth={2} isAnimationActive={false} connectNulls={false} />
          ))}
        </LineChart>
      </ResponsiveContainer>
    </div>
  );
}

/** Merge telemetry histories into chart points keyed by timestamp (rounded to the poll interval). */
export function toPoints(histories: { points: { timestamp: string; metrics: Record<string, unknown> }[] }[], pick: ((m: Record<string, unknown>) => Record<string, number | null>)[]): TrendPoint[] {
  const byTime = new Map<number, TrendPoint>();
  histories.forEach((h, i) => {
    h.points.forEach((p) => {
      const t = Math.round(new Date(p.timestamp).getTime() / 2000) * 2000;
      const row = byTime.get(t) ?? { t };
      Object.assign(row, pick[i](p.metrics));
      byTime.set(t, row);
    });
  });
  const rows = [...byTime.values()].sort((a, b) => a.t - b.t);
  // Insert an empty row into gaps > 6 s so the line breaks instead of interpolating over an outage.
  const out: TrendPoint[] = [];
  rows.forEach((row, i) => {
    if (i > 0 && row.t - rows[i - 1].t > 6000) out.push({ t: rows[i - 1].t + 2000 });
    out.push(row);
  });
  return out;
}

export const num = (v: unknown): number | null => (typeof v === "number" ? v : null);
