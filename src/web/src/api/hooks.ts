import { keepPreviousData, useInfiniteQuery, useQuery } from '@tanstack/react-query';
import { api, ApiError, type TimeseriesQuery } from './client';

/** Retries only failures that can heal by themselves (network, 5xx); at most twice. */
export function retry(failureCount: number, error: unknown): boolean {
  return error instanceof ApiError && error.retryable && failureCount < 2;
}

export function useHosts(refetchInterval: number) {
  return useInfiniteQuery({
    queryKey: ['hosts'],
    queryFn: ({ pageParam, signal }) => api.hosts(pageParam, 100, signal),
    initialPageParam: null as string | null,
    getNextPageParam: (last) => last.next_cursor,
    refetchInterval: refetchInterval || false,
    retry,
  });
}

export function useHost(id: string, refetchInterval: number) {
  return useQuery({
    queryKey: ['host', id],
    queryFn: ({ signal }) => api.host(id, signal),
    refetchInterval: refetchInterval || false,
    placeholderData: keepPreviousData,
    retry,
  });
}

export function useTimeseries(id: string, query: TimeseriesQuery, refetchInterval: number) {
  return useQuery({
    queryKey: ['timeseries', id, query],
    queryFn: ({ signal }) => api.timeseries(id, query, signal),
    refetchInterval: refetchInterval || false,
    // Charts keep the previous data while refreshing (ui-design.md section 8).
    placeholderData: keepPreviousData,
    retry,
  });
}
