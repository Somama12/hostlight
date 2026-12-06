import { queryOptions, type QueryClient } from '@tanstack/react-query';
import { api } from '../api/client';
import type { CurrentUser, SessionResponse } from '../api/types';

export const PASSWORD_MIN_LENGTH = 12;

/** The current session. Kept fresh by sign-in, sign-out and 401 answers rather than by polling. */
export const sessionQuery = queryOptions({
  queryKey: ['session'],
  queryFn: ({ signal }) => api.session(signal),
  staleTime: Infinity,
  retry: false,
});

export function signedOut(): SessionResponse {
  return { setup_required: false, user: null };
}

/** After sign-in or setup: remember the user and drop anything cached for someone else. */
export function rememberSession(queryClient: QueryClient, session: SessionResponse) {
  queryClient.removeQueries({ predicate: (q) => q.queryKey[0] !== 'session' });
  queryClient.setQueryData(sessionQuery.queryKey, session);
}

/** After sign-out or a 401: forget the user and all their data. */
export function forgetSession(queryClient: QueryClient) {
  queryClient.removeQueries({ predicate: (q) => q.queryKey[0] !== 'session' });
  queryClient.setQueryData(sessionQuery.queryKey, signedOut());
}

export function isAdmin(user: CurrentUser | null | undefined): boolean {
  return user?.role === 'admin';
}

/** Only same-app paths are followed after sign-in, never another origin. */
export function safeRedirect(target: unknown): string {
  return typeof target === 'string' && target.startsWith('/') && !target.startsWith('//') && !target.startsWith('/\\') ? target : '/hosts';
}

/** Client-side check matching the server's policy, so mistakes show before submitting. */
export function passwordProblem(password: string, userName: string): string | null {
  if (password.length < PASSWORD_MIN_LENGTH) return `Use at least ${PASSWORD_MIN_LENGTH} characters.`;
  if (password.trim() === '') return 'The password cannot be only spaces.';
  if (userName && password.trim().toLowerCase() === userName.trim().toLowerCase()) return 'The password cannot be the user name.';
  return null;
}
