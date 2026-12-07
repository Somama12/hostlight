import { describe, expect, it } from 'vitest';
import { agentInstallCommand, scriptRef, serverUrlProblem, shellQuote } from './install';

describe('agent install command', () => {
  const release = { version: '0.1.0', commit: 'abc', release: true };
  const dev = { version: '0.0.0-dev', commit: null, release: false };

  it('pins the script to the release tag, and uses main for development builds', () => {
    expect(scriptRef(release)).toBe('v0.1.0');
    expect(scriptRef(dev)).toBe('main');
    expect(scriptRef(undefined)).toBe('main');
  });

  it('builds the command with the server URL and token', () => {
    const cmd = agentInstallCommand({ version: release, serverUrl: 'https://hl.example.com', token: 'hlet_abc' });
    expect(cmd).toBe(
      'curl -fsSL https://raw.githubusercontent.com/Somama12/hostlight/v0.1.0/scripts/install-agent.sh | \\\n' +
        '  sudo sh -s -- --server https://hl.example.com --token hlet_abc',
    );
  });

  it('adds --insecure only for plain http', () => {
    expect(agentInstallCommand({ version: dev, serverUrl: 'http://10.0.0.5:8080', token: 'hlet_x' })).toContain('--insecure');
    expect(agentInstallCommand({ version: dev, serverUrl: 'https://a.example', token: 'hlet_x' })).not.toContain('--insecure');
  });

  it('quotes values a shell would split or expand', () => {
    expect(shellQuote('hlet_abc-123')).toBe('hlet_abc-123');
    expect(shellQuote("a b'c")).toBe(`'a b'\\''c'`);
    expect(shellQuote('$(rm)')).toBe(`'$(rm)'`);
  });

  it('accepts base URLs only', () => {
    expect(serverUrlProblem('https://hl.example.com')).toBeNull();
    expect(serverUrlProblem('https://hl.example.com/')).toBeNull();
    expect(serverUrlProblem('hl.example.com')).not.toBeNull();
    expect(serverUrlProblem('ftp://hl.example.com')).not.toBeNull();
    expect(serverUrlProblem('https://hl.example.com/app')).not.toBeNull();
  });
});
