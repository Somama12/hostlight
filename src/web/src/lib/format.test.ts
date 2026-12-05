import { describe, expect, it } from 'vitest';
import { formatAgo, formatAxis, formatBytes, formatDuration, formatNumber, formatPercent, formatUnit } from './format';

describe('format', () => {
  it('formats bytes in IEC units', () => {
    expect(formatBytes(0)).toBe('0 B');
    expect(formatBytes(1023)).toBe('1,023 B');
    expect(formatBytes(1536)).toBe('1.5 KiB');
    expect(formatBytes(16868786176)).toBe('15.7 GiB');
    expect(formatBytes(null)).toBe('—');
  });

  it('formats percentages from fractions, keeping small values visible', () => {
    expect(formatPercent(0.123)).toBe('12.3%');
    expect(formatPercent(0.0003)).toBe('0.03%');
    expect(formatPercent(0)).toBe('0%');
    expect(formatPercent(undefined)).toBe('—');
  });

  it('formats durations compactly', () => {
    expect(formatDuration(42)).toBe('42s');
    expect(formatDuration(3 * 60 + 5)).toBe('3m');
    expect(formatDuration(5 * 3600 + 12 * 60)).toBe('5h 12m');
    expect(formatDuration(3 * 86400 + 4 * 3600)).toBe('3d 4h');
    expect(formatDuration(-1)).toBe('—');
  });

  it('formats relative times', () => {
    const now = Date.parse('2026-12-05T10:00:00Z');
    expect(formatAgo('2026-12-05T09:59:48Z', now)).toBe('12s ago');
    expect(formatAgo('2026-12-05T09:55:00Z', now)).toBe('5m ago');
    expect(formatAgo('2026-12-03T10:00:00Z', now)).toBe('2d ago');
    expect(formatAgo(null, now)).toBe('never');
  });

  it('formats by OpenTelemetry unit', () => {
    expect(formatUnit(0.5, '1')).toBe('50%');
    expect(formatUnit(2048, 'By/s')).toBe('2 KiB/s');
    expect(formatUnit(3.2, '{operation}/s')).toBe('3.2 operation/s');
    expect(formatUnit(1.5, '{thread}')).toBe('1.5');
    expect(formatUnit(12345, '{packet}/s')).toBe('12.3k packet/s');
    expect(formatUnit(null, 'By')).toBe('—');
    expect(formatNumber(2_500_000)).toBe('2.5M');
  });

  it('keeps axis labels short', () => {
    expect(formatAxis(1500, '{operation}/s')).toBe('1,500');
    expect(formatAxis(1024 * 1024, 'By/s')).toBe('1 MiB/s');
  });
});
