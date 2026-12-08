# Try Hostlight

Three ways to look around Hostlight before you install it on a server. All of
them run the released Hostlight server, ClickHouse and PostgreSQL in Docker,
plus a demo agent and a sample log generator, so the dashboard has data from the
first minute.

| | Needs | Command |
|---|---|---|
| **macOS or Linux** | [Docker Desktop](https://www.docker.com/products/docker-desktop/) (or Docker Engine on Linux) | `curl -fsSL https://raw.githubusercontent.com/Somama12/hostlight/main/scripts/try-local.sh \| bash` |
| **Windows** | [Docker Desktop](https://www.docker.com/products/docker-desktop/) | `irm https://raw.githubusercontent.com/Somama12/hostlight/main/scripts/try-local.ps1 \| iex` (in PowerShell) |
| **In the browser** | A GitHub account | [Open in GitHub Codespaces](https://codespaces.new/Somama12/hostlight?devcontainer_path=.devcontainer/try/devcontainer.json) |

None of these is for production: they use plain HTTP, and the demo agent
watches the machine Docker runs on rather than a real server. For a real
install, see the [installation guide](deployment/install.md).

## On your computer

Run the command for your system. It:

1. checks that Docker is installed and running (on macOS it starts Docker
   Desktop if needed, and tells you how to install it if it is missing)
2. downloads one Compose file, generates passwords and a setup code into
   `~/.hostlight-try/.env` (Windows: `%USERPROFILE%\.hostlight-try`)
3. starts the stack on `127.0.0.1:8080`, or the next free port if 8080 is taken
4. connects the demo agent and starts the sample logs
5. opens the setup page in your browser, prints the setup code and copies it to
   the clipboard (releases after v0.1.0 also fill it in on the page for you)

The first run downloads about 1 GB of images. After that it starts in about
15 seconds. Choose a user name and password, and you are in.

**What you see:**

* **Hosts**: one host called `docker-host`, the virtual machine Docker Desktop
  runs (on Linux, your computer itself), with live CPU, memory, disk, network and
  load charts.
* **Logs**: three made-up services writing a line or two per second:
  `checkout` (JSON logs with `info`, `warn` and `error` levels), `nginx` (access
  log) and `worker` (plain text). Try `service:checkout level:error`, or open
  live tail.
* **Alerts**: the default rules (host down, CPU, memory, disk). Stop the demo
  agent with `docker compose stop agent` in the folder below and the "Host not
  reporting" alert fires after five minutes.
* **Everything else**: add users, create alert rules and notification channels,
  create API keys and send your own OpenTelemetry data to
  `http://127.0.0.1:8080` ([how](deployment/opentelemetry.md)).

**Stop, start and remove** (run the same command with a word at the end):

```bash
curl -fsSL https://raw.githubusercontent.com/Somama12/hostlight/main/scripts/try-local.sh | bash -s -- stop
curl -fsSL https://raw.githubusercontent.com/Somama12/hostlight/main/scripts/try-local.sh | bash -s -- start
curl -fsSL https://raw.githubusercontent.com/Somama12/hostlight/main/scripts/try-local.sh | bash -s -- remove   # deletes all data
```

On Windows, set the command first:

```powershell
$env:HOSTLIGHT_TRY_COMMAND = 'remove'; irm https://raw.githubusercontent.com/Somama12/hostlight/main/scripts/try-local.ps1 | iex
```

Other commands: `status`, and `setup-code` to show the setup code again. You
can also use Docker directly: `cd ~/.hostlight-try && docker compose ps`.

**Settings** (environment variables): `HOSTLIGHT_PORT` picks the port,
`HOSTLIGHT_VERSION` the release, `HOSTLIGHT_TRY_DIR` the folder and
`NO_BROWSER=1` skips opening the browser.

To read the script before running it, download it, read it, then run
`bash try-local.sh` (or `.\try-local.ps1`). From a clone of the repository,
`scripts/try-local.sh` uses the Compose file in `deploy/try/`.

## In GitHub Codespaces

[Open in GitHub Codespaces](https://codespaces.new/Somama12/hostlight?devcontainer_path=.devcontainer/try/devcontainer.json),
keep the "Try Hostlight" configuration and create the codespace. It takes a few
minutes to build. The terminal then shows the setup code, and the dashboard
opens in a preview tab (or open the **Ports** tab and the
"Hostlight dashboard" address). Enter the code, choose a user name and
password, and you see the same demo as above.

Codespaces runs in your GitHub account and uses its included free usage
([GitHub's pricing](https://docs.github.com/en/billing/concepts/product-billing/github-codespaces)).
Delete the codespace when you are done.

## If something goes wrong

* **"Docker is not installed" or "not running"**: install or start Docker
  Desktop, wait for it to say it is running, and run the command again.
* **"Docker Compose ... is too old"**: update Docker Desktop. The Compose file
  needs Compose 2.23 or later.
* **The stack does not become healthy**: Docker Desktop needs at least 4 GB of
  memory (Settings > Resources). Look at
  `docker compose --project-directory ~/.hostlight-try logs server clickhouse`.
* **No `docker-host` after a minute**: `docker compose --project-directory
  ~/.hostlight-try logs agent`. The agent is downloaded from the GitHub release
  on first start, so it needs internet access.
* **Wrong setup code**: run the command with `setup-code` to show the right one.

Tested by the [Try locally](../.github/workflows/try-local.yml) workflow on
every change: both scripts (PowerShell 7 on Linux) and the Codespaces
configuration, from the published release. Docker Desktop itself on macOS and
Windows is not covered by CI; please
[open an issue](https://github.com/Somama12/hostlight/issues/new/choose) if a
step fails there.
