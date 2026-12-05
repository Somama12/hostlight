import { describe, expect, it } from 'vitest';
import type { TimeseriesResponse } from '../api/types';
import { CHART_COLORS, assignColors, hasData, lastValue, toLines } from './series';

const resp = (series: TimeseriesResponse['series']): TimeseriesResponse => ({
  host_id: 'h',
  from: '',
  to: '',
  step_seconds: 30,
  timestamps: [1, 2, 3],
  series,
  truncated: false,
});

describe('series', () => {
  it('keeps colors attached to the entity, not to its rank', () => {
    const order = ['user', 'system', 'iowait'];
    const all = assignColors(['user', 'system', 'iowait'], order);
    const withoutSystem = assignColors(['user', 'iowait'], order);
    expect(withoutSystem.get('iowait')).toEqual(all.get('iowait'));
    expect(all.get('user')!.color).toBe(CHART_COLORS[0]);
  });

  it('dashes lines beyond the palette instead of inventing colors', () => {
    const keys = Array.from({ length: 9 }, (_, i) => `k${i}`);
    const c = assignColors(keys);
    expect(c.get('k7')).toEqual({ color: CHART_COLORS[0], dashed: true });
    expect(c.get('k6')!.dashed).toBe(false);
  });

  it('builds lines with include, label and order', () => {
    const lines = toLines(
      resp([
        { metric: 'system.cpu.utilization', unit: '1', kind: 'gauge', labels: { 'cpu.mode': 'system' }, values: [0.1, null, 0.2] },
        { metric: 'system.cpu.utilization', unit: '1', kind: 'gauge', labels: { 'cpu.mode': 'idle' }, values: [0.8, null, 0.7] },
        { metric: 'system.cpu.utilization', unit: '1', kind: 'gauge', labels: { 'cpu.mode': 'user' }, values: [0.1, null, 0.1] },
      ]),
      {
        key: (s) => s.labels['cpu.mode']!,
        label: (k) => k.toUpperCase(),
        include: (s) => s.labels['cpu.mode'] !== 'idle',
        order: ['user', 'system'],
      },
    );
    expect(lines.map((l) => l.label)).toEqual(['USER', 'SYSTEM']);
    expect(lines[1]!.values).toEqual([0.1, null, 0.2]);
  });

  it('distinguishes no data from zero', () => {
    expect(lastValue([1, 2, null])).toBe(2);
    expect(lastValue([null, null])).toBeNull();
    expect(hasData([{ key: 'a', label: 'a', color: '', dashed: false, values: [null, 0] }])).toBe(true);
    expect(hasData([{ key: 'a', label: 'a', color: '', dashed: false, values: [null, null] }])).toBe(false);
    expect(toLines(undefined, { key: () => 'x' })).toEqual([]);
  });
});
