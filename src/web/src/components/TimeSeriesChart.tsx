import { useEffect, useMemo, useRef, useState } from 'react';
import uPlot from 'uplot';
import 'uplot/dist/uPlot.min.css';
import { formatAxis, formatUnit } from '../lib/format';
import { hasData, lastValue, type ChartLine } from '../lib/series';

interface Props {
  timestamps: number[];
  lines: ChartLine[];
  unit: string;
  /** Fixed y-range, e.g. [0, 1] for utilization; otherwise from 0 to the data maximum. */
  yRange?: [number, number];
  /** Charts with the same key share a crosshair. */
  syncKey?: string;
  height?: number;
  /** Accessible summary of what the chart shows. */
  label: string;
}

interface Hover {
  left: number;
  top: number;
  idx: number;
  width: number;
}

const AXIS = '#858e9c';
const GRID = '#262c36';

export function TimeSeriesChart({ timestamps, lines, unit, yRange, syncKey, height = 200, label }: Props) {
  const ref = useRef<HTMLDivElement>(null);
  const plot = useRef<uPlot | null>(null);
  const [hover, setHover] = useState<Hover | null>(null);
  const data = useMemo(() => [timestamps, ...lines.map((l) => l.values)] as uPlot.AlignedData, [timestamps, lines]);
  const shape = lines.map((l) => `${l.key}|${l.color}|${l.dashed}`).join(',') + `|${unit}|${yRange?.join(',')}`;

  // (Re)create the plot when the set of lines or the unit changes; otherwise only update data.
  useEffect(() => {
    const el = ref.current;
    if (!el) return;
    const opts: uPlot.Options = {
      width: Math.max(el.clientWidth, 100),
      height,
      legend: { show: false },
      cursor: {
        sync: syncKey ? { key: syncKey } : undefined,
        points: { size: 6 },
        drag: { x: false, y: false },
      },
      scales: {
        x: { time: true },
        y: {
          range: (_u, _min, max) => (yRange ? yRange : [0, max > 0 ? max * 1.1 : 1]),
        },
      },
      axes: [
        {
          stroke: AXIS,
          grid: { show: false },
          ticks: { show: false },
          font: '11px Inter, system-ui, sans-serif',
        },
        {
          stroke: AXIS,
          grid: { stroke: GRID, width: 1 },
          ticks: { show: false },
          font: '11px Inter, system-ui, sans-serif',
          size: 64,
          values: (_u, splits) => splits.map((v) => formatAxis(v, unit)),
        },
      ],
      series: [
        {},
        ...lines.map((l) => ({
          label: l.label,
          stroke: l.color,
          width: 1.5,
          dash: l.dashed ? [4, 4] : undefined,
          spanGaps: false,
          points: { show: false },
        })),
      ],
      hooks: {
        setCursor: [
          (u) => {
            const { left, top, idx } = u.cursor;
            if (idx == null || left == null || top == null || left < 0) {
              setHover(null);
            } else {
              setHover({ left, top, idx, width: u.over.clientWidth });
            }
          },
        ],
      },
    };
    const u = new uPlot(opts, data, el);
    plot.current = u;
    const ro = new ResizeObserver(() => u.setSize({ width: Math.max(el.clientWidth, 100), height }));
    ro.observe(el);
    return () => {
      ro.disconnect();
      u.destroy();
      plot.current = null;
    };
    // data is applied by the effect below; recreating on every refresh would reset the cursor.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [shape, height, syncKey]);

  useEffect(() => {
    plot.current?.setData(data);
  }, [data]);

  const tooltip = hover && hasData(lines) ? (
    <div
      className="chart-tooltip"
      style={{
        left: Math.max(0, Math.min(hover.left + 76, hover.width + 64 - 170)),
        top: Math.max(hover.top - 10, 0),
      }}
      role="presentation"
    >
      <div className="chart-tooltip-time">{new Date((timestamps[hover.idx] ?? 0) * 1000).toLocaleString()}</div>
      {lines
        .map((l) => ({ l, v: l.values[hover.idx] ?? null }))
        .sort((a, b) => (b.v ?? -Infinity) - (a.v ?? -Infinity))
        .map(({ l, v }) => (
          <div className="chart-tooltip-row" key={l.key}>
            <span className="legend-swatch" style={{ background: l.color }} />
            <span className="name">{l.label}</span>
            <span className="value">{v == null ? 'No data' : formatUnit(v, unit)}</span>
          </div>
        ))}
    </div>
  ) : null;

  return (
    <div>
      <div className="chart" ref={ref} role="img" aria-label={label} onMouseLeave={() => setHover(null)}>
        {tooltip}
      </div>
      {lines.length > 1 && (
        <div className="legend" aria-label="Legend">
          {lines.map((l) => (
            <span className="legend-item" key={l.key}>
              <span
                className="legend-swatch"
                style={{ background: l.dashed ? `repeating-linear-gradient(90deg, ${l.color} 0 3px, transparent 3px 5px)` : l.color }}
              />
              {l.label}
              <span className="legend-value">{formatUnit(lastValue(l.values), unit)}</span>
            </span>
          ))}
        </div>
      )}
      <table className="sr-only">
        <caption>{label}: latest values</caption>
        <tbody>
          {lines.map((l) => (
            <tr key={l.key}>
              <th scope="row">{l.label}</th>
              <td>{formatUnit(lastValue(l.values), unit)}</td>
            </tr>
          ))}
        </tbody>
      </table>
    </div>
  );
}
