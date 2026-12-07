import type { SeriesResult, TimeseriesResponse } from '../api/types';

/** Chart palette from ui-design.md section 2.3 (validated for the dark surface). */
export const CHART_COLORS = ['#338ced', '#e76624', '#00a888', '#d28e05', '#e24d8b', '#0aac23', '#9887ef'] as const;

export interface ChartLine {
  key: string;
  label: string;
  color: string;
  dashed: boolean;
  values: (number | null)[];
}

/**
 * Assigns colors by entity, never by rank: keys listed in `order` always get the
 * same slot, other keys follow in sorted order. Beyond the palette, colors repeat
 * with dashed lines (ui-design.md section 2.3).
 */
export function assignColors(keys: string[], order: readonly string[] = []): Map<string, { color: string; dashed: boolean }> {
  const known = order.filter((k) => keys.includes(k));
  const rest = keys.filter((k) => !order.includes(k)).sort((a, b) => a.localeCompare(b));
  const all = [...known, ...rest];
  const slots = new Map<string, { color: string; dashed: boolean }>();
  // Slots are fixed for known keys even when some are absent, so a missing series does not repaint the others.
  all.forEach((k) => {
    const fixed = order.indexOf(k);
    const index = fixed >= 0 ? fixed : order.length + rest.indexOf(k);
    slots.set(k, { color: CHART_COLORS[index % CHART_COLORS.length]!, dashed: index >= CHART_COLORS.length });
  });
  return slots;
}

export interface LineSpec {
  /** Builds the identity of a series (used for color and legend). */
  key: (s: SeriesResult) => string;
  /** Human label for the legend and tooltip. */
  label?: (key: string, s: SeriesResult) => string;
  /** Drop series that should not be drawn (e.g. CPU idle). */
  include?: (s: SeriesResult) => boolean;
  /** Fixed color order for known keys. */
  order?: readonly string[];
  /** Transform values (e.g. negate). */
  map?: (v: number) => number;
}

/** Converts an API response into chart lines with stable colors. */
export function toLines(resp: TimeseriesResponse | undefined, spec: LineSpec): ChartLine[] {
  if (!resp) return [];
  const series = resp.series.filter((s) => spec.include?.(s) ?? true);
  const keys = series.map(spec.key);
  const colors = assignColors(keys, spec.order);
  const lines = series.map((s, i) => {
    const key = keys[i]!;
    const c = colors.get(key)!;
    return {
      key,
      label: spec.label ? spec.label(key, s) : key,
      color: c.color,
      dashed: c.dashed,
      values: spec.map ? s.values.map((v) => (v == null ? null : spec.map!(v))) : s.values,
    };
  });
  const rank = (k: string) => {
    const i = spec.order?.indexOf(k) ?? -1;
    return i >= 0 ? i : Number.MAX_SAFE_INTEGER;
  };
  return lines.sort((a, b) => rank(a.key) - rank(b.key) || a.key.localeCompare(b.key));
}

/** Last non-null value of a line, for the legend. */
export function lastValue(values: (number | null)[]): number | null {
  for (let i = values.length - 1; i >= 0; i--) {
    const v = values[i];
    if (v != null) return v;
  }
  return null;
}

/** True when there is at least one point to draw. */
export function hasData(lines: ChartLine[]): boolean {
  return lines.some((l) => l.values.some((v) => v != null));
}
