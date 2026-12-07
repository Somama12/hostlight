import type { VersionInfo } from '../api/types';

export const REPOSITORY = 'Somama12/hostlight';

/**
 * Git ref the install scripts are fetched from: the tag of a release build, so the
 * script and the packages it downloads match the server; main for development builds.
 */
export function scriptRef(version: VersionInfo | undefined): string {
  return version?.release ? `v${version.version}` : 'main';
}

/** Single-quotes a value for a POSIX shell command line. */
export function shellQuote(value: string): string {
  return /^[A-Za-z0-9_./:@=+-]+$/.test(value) ? value : `'${value.replace(/'/g, `'\\''`)}'`;
}

/** The command an admin copies to a new host: downloads install-agent.sh, which verifies, installs and enrolls the agent. */
export function agentInstallCommand(opts: { version: VersionInfo | undefined; serverUrl: string; token: string }): string {
  const url = `https://raw.githubusercontent.com/${REPOSITORY}/${scriptRef(opts.version)}/scripts/install-agent.sh`;
  const insecure = opts.serverUrl.startsWith('http://') ? ' --insecure' : '';
  return `curl -fsSL ${url} | \\\n  sudo sh -s -- --server ${shellQuote(opts.serverUrl)} --token ${shellQuote(opts.token)}${insecure}`;
}

/** Agents need HTTPS, except to a server on the same machine during a trial. */
export function serverUrlProblem(url: string): string | null {
  let u: URL;
  try {
    u = new URL(url);
  } catch {
    return 'Enter the full URL agents use to reach this server, e.g. https://hostlight.example.com.';
  }
  if (u.protocol !== 'https:' && u.protocol !== 'http:') return 'The URL must start with https://.';
  if (u.pathname !== '/' || u.search || u.hash) return 'Use the server’s base URL, without a path.';
  return null;
}

export function isPlainHttp(url: string): boolean {
  return url.startsWith('http://');
}

/** Base URL without the trailing slash URL() adds. */
export function normalizeServerUrl(url: string): string {
  return url.trim().replace(/\/+$/, '');
}
