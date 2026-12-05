import { CircleX, LineChart } from 'lucide-react';
import type { TimeseriesQuery } from '../api/client';
import { useTimeseries } from '../api/hooks';
import { hasData, toLines, type LineSpec } from '../lib/series';
import { errorText, Skeleton } from './States';
import { TimeSeriesChart } from './TimeSeriesChart';

interface Props {
  title: string;
  hostId: string;
  query: TimeseriesQuery;
  spec: LineSpec;
  /** Unit for display; defaults to the unit of the first series returned. */
  unit?: string;
  unitLabel?: string;
  yRange?: [number, number];
  refetchInterval: number;
  emptyText?: string;
  className?: string;
}

/** A chart panel with its own query and loading, empty and error states. */
export function ChartPanel({ title, hostId, query, spec, unit, unitLabel, yRange, refetchInterval, emptyText, className }: Props) {
  const q = useTimeseries(hostId, query, refetchInterval);
  const lines = toLines(q.data, spec);
  const effectiveUnit = unit ?? q.data?.series[0]?.unit ?? '';
  const slug = title.toLowerCase().replace(/[^a-z0-9]+/g, '-');

  let body;
  if (q.isPending) {
    body = <Skeleton height={200} />;
  } else if (q.isError && !q.data) {
    const e = errorText(q.error);
    body = (
      <div className="chart-state error" role="alert">
        <CircleX size={20} aria-hidden />
        <div>{e.title}</div>
        {e.detail && <div>{e.detail}</div>}
        <button className="button" onClick={() => q.refetch()}>
          Retry
        </button>
      </div>
    );
  } else if (!hasData(lines)) {
    body = (
      <div className="chart-state">
        <LineChart size={20} aria-hidden />
        <div>No data in this time range</div>
        {emptyText && <div>{emptyText}</div>}
      </div>
    );
  } else {
    body = (
      <TimeSeriesChart
        timestamps={q.data!.timestamps}
        lines={lines}
        unit={effectiveUnit}
        yRange={yRange}
        syncKey={`host-${hostId}`}
        label={`${title} over the selected time range`}
      />
    );
  }

  return (
    <section className={`panel ${className ?? 'span-6'}`} aria-labelledby={`panel-${slug}`} data-testid={`panel-${slug}`}>
      {q.isFetching && !q.isPending && <div className="panel-progress" aria-hidden />}
      <header className="panel-header">
        <h3 className="panel-title" id={`panel-${slug}`}>
          {title}
        </h3>
        <span className="panel-unit">
          {q.isError && q.data ? <span style={{ color: 'var(--color-error)' }}>Refresh failed; showing last data · </span> : null}
          {unitLabel}
          {q.data?.truncated ? ' · showing first 50 series' : ''}
        </span>
      </header>
      <div className="panel-body">{body}</div>
    </section>
  );
}
