# Threat model and security architecture

What Hostlight defends against and how. For what was reviewed and the open
risks, see the [security review](review-v0.1.md); to report a vulnerability,
see [SECURITY.md](../../SECURITY.md).

## Trust boundaries

* **Browsers** reach the dashboard and REST API with a session cookie. Every
  endpoint except sign-in, first-run setup and health checks needs a signed-in
  user; viewers are read-only, enforced by the server
  ([ADR-016](../architecture/decisions.md#adr-016-local-accounts-with-server-side-sessions-in-postgresql)).
* **Agents** write telemetry with their own per-agent key; **OpenTelemetry SDKs
  and Collectors** use API keys. Both are write-only, stored as hashes and
  revocable. An agent key can only write its own host's metrics and logs.
* **Outbound**: the server sends notifications to email, Slack, Teams and
  webhook targets chosen by admins.
* Compose binds every port to `127.0.0.1`; a TLS reverse proxy you run is the
  only way in from other machines.

## Threats and mitigations

| Threat | Mitigation |
|---|---|
| Stolen agent or API key | Ingest-only scope, per agent or per sender, revocable at once; ingestion overwrites the agent id with the authenticated one |
| Malicious payloads | Request size, protobuf depth, attribute count and length limits on every OTLP request; partial success for rejected points |
| Query abuse | No raw SQL: names in query parameters are restricted to `[A-Za-z0-9_.-:/]` and every value is a ClickHouse server-side parameter; result caps and query timeouts |
| Credential stuffing | Sign-in rate limit and account lockout; passwords hashed with PBKDF2-HMAC-SHA512 (210,000 iterations) |
| Session theft and CSRF | Server-side sessions (revocable), HTTP-only `SameSite=Strict` cookies, `Secure` behind HTTPS, a required `X-Hostlight-Client` header on state-changing requests |
| XSS | React escaping, no raw HTML for log bodies, a strict Content-Security-Policy (scripts from the same origin only, no `eval`, `frame-ancestors 'none'`); browser tests fail on any CSP violation |
| SSRF through notification channels | Only admins set Slack, Teams and webhook URLs, and they may only reach public addresses. Loopback, private, link-local (including cloud metadata such as `169.254.169.254`), carrier-grade NAT, multicast and reserved ranges, and IPv6 forms that embed them, are refused when a channel is saved and again on every connection against the resolved address, which also defeats DNS rebinding. Redirects are not followed. Internal targets must be allowed with `HOSTLIGHT_ALLOWED_PRIVATE_TARGETS` |
| Spoofed client addresses | `X-Forwarded-For` is honored only from `HOSTLIGHT_TRUSTED_PROXIES`, so the sign-in rate limit works behind a proxy |
| Secret leakage | No secrets in logs or API responses; channel settings are AES-256-GCM encrypted under `HOSTLIGHT_SECRET_KEY`; the API shows only the scheme and host of webhook URLs |
| Unclaimed new install | Until the first admin exists, the one-time setup code in the server log is the only guard: finish setup before exposing the server |
| Container escape impact | The server runs as non-root with a read-only root file system and no Linux capabilities |

Other hardening headers: `X-Content-Type-Options`, `X-Frame-Options`,
`Referrer-Policy` and `Permissions-Policy`.

## Accountability

The audit log records sign-ins (including failures and lockouts), sign-outs,
password changes, user, API key, enrollment token and agent changes, and alert
rule, channel and silence changes, with actor, client address and target, never
secrets. It is shown under **Administration > Audit log** and
`GET /api/v1/audit-events`, and kept 365 days by default
(`Audit:RetentionDays`).

## Supply chain

Dependabot, `dotnet list package --vulnerable`, `govulncheck`, `npm audit` and a
secret scan run in CI. Release artifacts are checksummed (`SHA256SUMS`); signed
releases and an SBOM are planned.

## Not covered yet

Per-user query rate limits, OIDC single sign-on, finer-grained roles and
ingestion rate limits or quotas. See the [security review](review-v0.1.md) for
the full list of open risks.
