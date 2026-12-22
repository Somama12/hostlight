# Users, roles and API access

## Accounts

The first administrator is created at first start with the one-time setup code
from the server log ([install guide](../deployment/install.md#2-create-the-administrator)).
After that, admins add people under **Administration > Users**, or from the
command line:

```bash
printf '%s\n' "$PASSWORD" | docker compose -f deploy/compose/compose.yaml exec -T server \
  /app/hostlight-server users create alice --role viewer --display-name "Alice Example"
```

The password is read from standard input so it stays out of your shell history.

- User names: 2 to 64 characters of lower-case letters, digits and `. _ @ + -`
  (case-insensitive).
- Passwords: 12 to 128 characters, not the user name. No composition rules.
- Each person changes their own password under **Account**; that ends their
  other sessions.
- Forgotten password or locked account: an admin runs
  `users reset-password <name>` (reads the new password from standard input; ends
  that user's sessions and clears the lockout).
- Under **Administration > Users**, choose **Change role** next to another user and confirm.
  They keep their account and audit history and must sign in again. The audit log records the new role.
  Admins cannot demote or delete themselves or the last administrator. The public demo account stays a viewer when demo mode is enabled.

## Roles

| | Viewer | Admin |
|---|---|---|
| Hosts, charts, logs, live tail | ✓ | ✓ |
| Active alerts, history, rules, silences, channel list (without URLs) | ✓ | ✓ |
| Create, change, delete alert rules; create and end silences | | ✓ |
| Channels: add, change, delete, test; delivery log | | ✓ |
| Users, API keys, audit log, data retention | | ✓ |

The server enforces these on every API call (a viewer gets 403); the UI only
hides what you cannot use.

## Sessions

- Signing in sets an HTTP-only, `SameSite=Strict` cookie holding a random
  256-bit token; the server stores only its SHA-256 hash.
- A session ends on sign-out, after 12 hours without activity, or 7 days after
  sign-in, whichever comes first.
- Five wrong passwords in a row lock the account for 15 minutes; sign-in and
  setup are limited to 20 attempts per minute per client address. Unknown user
  names and wrong passwords get the same answer and take the same time.
- Passwords are hashed with PBKDF2-HMAC-SHA512, 210,000 iterations and a
  random salt (ASP.NET Core Identity format). Hashes from earlier versions are
  upgraded at the next sign-in.
- Every state-changing API request must carry the `X-Hostlight-Client` header
  (any value); together with `SameSite=Strict` this blocks cross-site request
  forgery.
- If PostgreSQL is down, the session cannot be checked: pages say so and offer
  a retry, and the API answers 503, never "signed out".

## Agents

Agents enroll with a one-time **enrollment token** (`hlet_...`, from
`enrollment-token create`; expires, and has a maximum number of uses). Each
agent then gets its own **agent key** (`hlak_...`), stored on the host in
`/var/lib/hostlight/credentials.json` (mode 0600) and on the server only as a
SHA-256 hash. An agent key can only send that host's metrics, logs and
heartbeats: the server stamps every series with the authenticated agent's id.

Revoke an agent with `agents revoke <agent-id>` (ids from `agents list`); its key
stops working within 60 seconds. Enrolling the same machine again replaces its
key.

## API keys (OpenTelemetry senders)

Applications and OpenTelemetry Collectors send data with an **API key**
(`hlik_...`): admins create them under **Administration > API keys** or with
`ingest-keys create <name>`. A key is shown once, can only send metrics and logs,
and is revoked at once. See [OpenTelemetry](../deployment/opentelemetry.md).

## Audit log

**Administration > Audit log** (admins) records sign-ins (including failures and
lockouts), sign-outs, password changes and resets, user, API key, enrollment
token, agent, alert rule, channel, silence and retention changes, with who did
it, from which address and when. Entries are kept for 365 days by default
(`HOSTLIGHT_AUDIT_RETENTION_DAYS`).

## Using the REST API

The dashboard's API is documented in the [API reference](../api/README.md). It
uses the same session cookie, so scripts sign in first:

```bash
H='-H Content-Type:application/json -H X-Hostlight-Client:script'
curl -s -c cookies.txt $H -X POST http://127.0.0.1:8080/api/v1/auth/login \
  -d '{"user_name":"alice","password":"..."}'
curl -s -b cookies.txt "http://127.0.0.1:8080/api/v1/hosts" | jq '.hosts[] | {host_name, status}'
curl -s -b cookies.txt "http://127.0.0.1:8080/api/v1/logs?q=level:error&range=1h&limit=20" | jq '.records[].body'
```

Long-lived API tokens for reading data are not available in v0.1.
