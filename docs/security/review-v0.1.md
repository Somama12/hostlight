# Security review for v0.1

Reviewed 2026-12-06 against the threat model in
[`context/system-design.md`](../../context/system-design.md) section 12, by reading
the code and with the tests named below. This is a self-review by the project,
not an independent audit or a penetration test.

## Follow-up review, 2026-12-07

Done as part of the pre-release end-to-end validation, again by reading the code
and testing; still a self-review, not an independent audit.

| Issue | Fix | Test |
|---|---|---|
| Password hashes used ASP.NET Core's default of 100,000 PBKDF2-HMAC-SHA512 iterations, below the current OWASP recommendation | 210,000 iterations; existing hashes are upgraded at the next successful sign-in | `PasswordHashingTests` (integration) |
| Alert rule label filters and metric names were passed to ClickHouse as HTTP query parameters without TSV escaping, so a value containing a tab, backslash or escape sequence (such as a mount point with `\040`) silently never matched | Values are escaped before sending. They never reached the SQL text, so this was a correctness bug, not an injection | `MetricFilterEscapingTests` (integration) |
| During a PostgreSQL outage agents received HTTP 500 and dropped data, and the sign-in page showed a bare error | Last-known-good key cache (24 h, used only while PostgreSQL is unreachable, dropped on revocation); 503 with `Retry-After`; clear message in the UI | `PostgresOutageTests` (integration, real outage through a TCP proxy) |
| Compose: the server container kept Docker's default Linux capabilities; the session cookie's `Secure` flag had to be set by hand behind TLS | `cap_drop: [ALL]` (the server needs none); `Auth__SecureCookie` empty by default, so the flag follows the request scheme reported by a trusted proxy, and `HOSTLIGHT_SECURE_COOKIE=true` still forces it | Compose stack and e2e suite run with these settings |

Re-checked with no change needed: authorization of every endpoint, probed live
as a viewer and without a session (every admin-only route answers 403 to a
viewer and 401 without a session; viewers can read hosts, logs, rules, silences
and the channel list, which shows names, types, the URL's host and email
recipients but never URLs, paths or secrets), the SSRF policy, CSRF header,
session expiry, audit events for sign-ins and changes, and that no secret
values appear in logs or API responses.

## Fixed in the first review (2026-12-06)

| Issue | Fix | Test |
|---|---|---|
| Server-side request forgery: an admin (or a stolen admin session) could point a Slack, Teams or webhook channel at `http://169.254.169.254/` (cloud metadata), `localhost` or any internal service, and the **Test** button would send a request there and show part of the answer | Public addresses only, unless allowed with `HOSTLIGHT_ALLOWED_PRIVATE_TARGETS`. Checked when a channel is saved and on every connection against the resolved address (so DNS rebinding and names that resolve to private addresses are refused), including IPv4-mapped, NAT64, 6to4 and decimal/hex IPv4 forms. No redirects, no outbound proxy for notifications | `OutboundTargetPolicyTests` (unit, including a real connection), `Channels_to_private_and_metadata_addresses_are_refused_unless_the_operator_allows_them` (integration) |
| No Content-Security-Policy or other hardening headers | CSP (`script-src 'self'`, no `eval`, `frame-ancestors 'none'`), `X-Content-Type-Options`, `X-Frame-Options`, `Referrer-Policy`, `Permissions-Policy`, `Cross-Origin-Opener-Policy` on every response | `Responses_carry_security_headers` (integration); every Playwright test fails on a CSP violation in the browser |
| Behind a reverse proxy all clients shared the proxy's address, so one client could use up the sign-in rate limit for everyone | `X-Forwarded-For` honored only from `HOSTLIGHT_TRUSTED_PROXIES`; ignored otherwise, so clients cannot fake their address | Configuration is validated at start |

## Checked, no change needed

| Threat | Status |
|---|---|
| Stolen agent key | Keys are per agent, stored hashed (SHA-256), ingest-only, revocable (`agents revoke`, effective within the cache TTL). The server stamps the authenticated agent id on every series, so a key cannot write into another host's data. |
| Malicious OTLP payloads | Request size (8 MiB), decompressed size (gzip bombs), points per request, labels per series (64), name and value lengths, timestamp age and skew are limited; bad points are refused with partial success. |
| Query abuse | No SQL accepted; names are restricted to `[A-Za-z0-9_.-:/]` and every value is a ClickHouse server-side parameter; result caps (series, points, rows), 15 s timeouts, read-only ClickHouse settings. |
| Credential stuffing | 20 sign-in attempts per minute per address, 5 failures lock an account for 15 minutes, PBKDF2 hashes, server-side sessions (12 h idle, 7 d absolute). |
| CSRF | Required `X-Hostlight-Client` header on state-changing API calls plus `SameSite=Strict` cookies (ADR-016). |
| XSS through log bodies | Rendered as React text; no `dangerouslySetInnerHTML` or `innerHTML` anywhere in `src/web/src` (checked). CSP now blocks injected scripts as a second layer. |
| Secret leakage | Channel URLs and secrets are AES-256-GCM encrypted at rest and never returned by the API (only `scheme://host/…`); agent keys and tokens are logged by prefix only; passwords are read from stdin by the CLI. |
| Supply chain | CI: Dependabot, `dotnet list package --vulnerable`, `govulncheck`, `npm audit` (runtime dependencies), gitleaks; release artifacts have SHA-256 checksums that the installer verifies. |

## Open (not fixed in v0.1)

| Gap | Risk | Mitigation today |
|---|---|---|
| No per-tenant cardinality budget | A stolen agent key can create very many series and slow queries or fill the disk | Revoke the key; series per request are bounded by request limits |
| No per-user query rate limit | A signed-in user can load ClickHouse heavily | Viewers are trusted users; queries have caps and timeouts |
| Release artifacts are checksummed, not signed; no SBOM | A compromised release page could serve a matching checksum | Planned (M7) |
| Setup code is the only guard before the first admin exists | Someone who can read the server log, or reach the port first, could create the admin | Ports bind to `127.0.0.1`; the install guide says to finish setup before exposing the server |
| `style-src 'unsafe-inline'` in the CSP | Allows injected inline styles (no script execution) | React escapes all text |
