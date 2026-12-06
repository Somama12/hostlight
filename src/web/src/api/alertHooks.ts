import { useQuery } from '@tanstack/react-query';
import { api } from './client';
import { retry } from './hooks';

/** Firing alerts refresh every 30 s, like the evaluator's tick. */
export const ALERTS_REFRESH_MS = 30_000;

export function useActiveAlerts(hostId?: string) {
  return useQuery({
    queryKey: ['alerts', 'active', hostId ?? null],
    queryFn: ({ signal }) => api.activeAlerts(hostId, signal),
    refetchInterval: ALERTS_REFRESH_MS,
    retry,
  });
}

export function useSignals() {
  return useQuery({ queryKey: ['alerts', 'signals'], queryFn: ({ signal }) => api.signals(signal), staleTime: Infinity, retry });
}

export function useAlertRules() {
  return useQuery({ queryKey: ['alerts', 'rules'], queryFn: ({ signal }) => api.alertRules(signal), refetchInterval: ALERTS_REFRESH_MS, retry });
}

export function useChannels() {
  return useQuery({ queryKey: ['alerts', 'channels'], queryFn: ({ signal }) => api.channels(signal), retry });
}

export function useSilences() {
  return useQuery({ queryKey: ['alerts', 'silences'], queryFn: ({ signal }) => api.silences(signal), refetchInterval: ALERTS_REFRESH_MS, retry });
}
