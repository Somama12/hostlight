<#
.SYNOPSIS
  Try Hostlight on your own Windows computer in one command. Needs Docker Desktop.

.DESCRIPTION
  In PowerShell:

    irm https://raw.githubusercontent.com/Somama12/hostlight/main/scripts/try-local.ps1 | iex

  Starts Hostlight, ClickHouse and PostgreSQL in Docker, plus the real Linux agent
  watching the Docker Desktop virtual machine and a generator of sample logs, then
  opens the dashboard and prints the first-run setup code (releases after 0.1.0
  fill it in on the page). Everything stays on
  127.0.0.1 and lives in %USERPROFILE%\.hostlight-try. Not for production.

  Other commands: download the script and run it with an argument, for example
    .\try-local.ps1 stop        stop the containers, keep the data
    .\try-local.ps1 remove      delete the containers and all their data
    .\try-local.ps1 status      show the containers
    .\try-local.ps1 setup-code  print the first-run setup code
  Or set $env:HOSTLIGHT_TRY_COMMAND = 'stop' before the one-line command.

  Environment: HOSTLIGHT_VERSION, HOSTLIGHT_PORT, HOSTLIGHT_TRY_DIR, HOSTLIGHT_REF,
  NO_BROWSER=1, HOSTLIGHT_SERVER_IMAGE and HOSTLIGHT_DOWNLOAD_URL (mirrors), as in try-local.sh.
#>
param([string]$Command = $(if ($env:HOSTLIGHT_TRY_COMMAND) { $env:HOSTLIGHT_TRY_COMMAND } else { 'start' }))

# Continue, not Stop: Windows PowerShell 5.1 turns anything a native command writes to
# stderr (Docker's progress output) into a terminating error under Stop. Failures are
# checked with $LASTEXITCODE instead.
$ErrorActionPreference = 'Continue'
if ($PSVersionTable.PSVersion.Major -lt 6) {
    [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
}
$Version = if ($env:HOSTLIGHT_VERSION) { $env:HOSTLIGHT_VERSION } else { '0.1.0' }
$Repo = 'Somama12/hostlight'
$Ref = if ($env:HOSTLIGHT_REF) { $env:HOSTLIGHT_REF } else { 'main' }
$HomeDir = if ($env:USERPROFILE) { $env:USERPROFILE } else { $HOME }
$Dir = if ($env:HOSTLIGHT_TRY_DIR) { $env:HOSTLIGHT_TRY_DIR } else { Join-Path $HomeDir '.hostlight-try' }
$EnvFile = Join-Path $Dir '.env'
$ComposeFile = Join-Path $Dir 'compose.yaml'

function Info($m) { Write-Host "==> $m" -ForegroundColor Cyan }
function Ok($m) { Write-Host " + $m" -ForegroundColor Green }
# throw, not exit: with "irm ... | iex" the script runs in the caller's window, which exit would close.
function Fail($m) { Write-Host "error: $m" -ForegroundColor Red; throw 'Hostlight try-local stopped.' }

function Dc {
    & docker compose --project-directory $Dir -f $ComposeFile @args
}

function Test-Docker {
    if (-not (Get-Command docker -ErrorAction SilentlyContinue)) {
        Fail "Docker is not installed. Install Docker Desktop (free for personal use and small companies):
    https://www.docker.com/products/docker-desktop/
  or: winget install Docker.DockerDesktop
Then start Docker Desktop once and run this command again."
    }
    & docker info *> $null
    if ($LASTEXITCODE -ne 0) {
        $desktop = Join-Path $env:ProgramFiles 'Docker\Docker\Docker Desktop.exe'
        if ($env:ProgramFiles -and (Test-Path $desktop)) {
            Info 'Starting Docker Desktop (this can take a minute the first time)'
            Start-Process $desktop
            for ($i = 0; $i -lt 90; $i++) {
                Start-Sleep -Seconds 2
                & docker info *> $null
                if ($LASTEXITCODE -eq 0) { break }
            }
        }
        & docker info *> $null
        if ($LASTEXITCODE -ne 0) { Fail 'Docker is installed but not running. Start Docker Desktop and run this again.' }
    }
    $v = (& docker compose version --short 2>$null)
    if (-not $v) { Fail 'Docker Compose v2 is missing. Update Docker Desktop.' }
    $parts = ($v.TrimStart('v') -split '[.-]')
    if ([int]$parts[0] -lt 2 -or ([int]$parts[0] -eq 2 -and [int]$parts[1] -lt 23)) {
        Fail "Docker Compose $v is too old: 2.23 or later is needed. Update Docker Desktop."
    }
    Ok "Docker with Compose $($v.TrimStart('v'))"
}

function New-Random([int]$n, [string]$alphabet) {
    $bytes = [byte[]]::new($n)
    [System.Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($bytes)
    -join ($bytes | ForEach-Object { $alphabet[$_ % $alphabet.Length] })
}

function Get-EnvValue([string]$key) {
    if (-not (Test-Path $EnvFile)) { return '' }
    $line = Get-Content $EnvFile | Where-Object { $_ -like "$key=*" } | Select-Object -Last 1
    if ($line) { return $line.Substring($key.Length + 1) } else { return '' }
}

function Set-EnvValue([string]$key, [string]$value) {
    $lines = @()
    if (Test-Path $EnvFile) { $lines = @(Get-Content $EnvFile | Where-Object { $_ -notlike "$key=*" }) }
    $lines += "$key=$value"
    # No byte order mark: Docker Compose reads .env as plain UTF-8.
    [System.IO.File]::WriteAllLines($EnvFile, [string[]]$lines, [System.Text.UTF8Encoding]::new($false))
}

function Test-PortBusy([int]$port) {
    $client = [System.Net.Sockets.TcpClient]::new()
    try { $client.ConnectAsync('127.0.0.1', $port).Wait(300) -and $client.Connected } catch { $false } finally { $client.Dispose() }
}

function Get-Compose {
    New-Item -ItemType Directory -Force -Path $Dir | Out-Null
    # A clone's own copy when run as a file (or HOSTLIGHT_TRY_COMPOSE in tests), else the one on GitHub.
    $local = if ($env:HOSTLIGHT_TRY_COMPOSE) { $env:HOSTLIGHT_TRY_COMPOSE } elseif ($PSScriptRoot) { Join-Path $PSScriptRoot '..\deploy\try\compose.yaml' } else { $null }
    if ($local -and (Test-Path $local)) {
        Copy-Item $local $ComposeFile -Force
    } else {
        try {
            Invoke-WebRequest -UseBasicParsing -Uri "https://raw.githubusercontent.com/$Repo/$Ref/deploy/try/compose.yaml" -OutFile "$ComposeFile.new" -ErrorAction Stop
        } catch { Fail 'could not download the Compose file from GitHub. Check your internet connection.' }
        Move-Item "$ComposeFile.new" $ComposeFile -Force
    }
}

function Initialize-Env {
    if (-not (Test-Path $EnvFile)) {
        # New passwords would not match a database left by an earlier try-out.
        if (& docker volume ls -q --filter name=hostlight-try_postgres-data) {
            Fail "data from an earlier try-out is still in Docker, but its settings ($EnvFile) are gone, so its database passwords are lost. Delete that data with:
    docker compose -p hostlight-try down --volumes
  then run this command again."
        }
        $alnum = 'ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789'
        $code = '0123456789ABCDEFGHJKMNPQRSTVWXYZ'
        Set-EnvValue POSTGRES_PASSWORD (New-Random 32 $alnum)
        Set-EnvValue CLICKHOUSE_PASSWORD (New-Random 32 $alnum)
        Set-EnvValue HOSTLIGHT_SECRET_KEY (New-Random 48 '0123456789abcdef')
        Set-EnvValue HOSTLIGHT_SETUP_CODE ("{0}-{1}-{2}" -f (New-Random 4 $code), (New-Random 4 $code), (New-Random 4 $code))
    }
    Set-EnvValue HOSTLIGHT_VERSION $Version
    if ($env:HOSTLIGHT_SERVER_IMAGE) { Set-EnvValue HOSTLIGHT_SERVER_IMAGE $env:HOSTLIGHT_SERVER_IMAGE }
    if ($env:HOSTLIGHT_DOWNLOAD_URL) { Set-EnvValue HOSTLIGHT_DOWNLOAD_URL $env:HOSTLIGHT_DOWNLOAD_URL }
    $port = $env:HOSTLIGHT_PORT
    if (-not $port) {
        $port = Get-EnvValue HOSTLIGHT_PORT
        $ours = (Dc ps -q server 2>$null)
        if (-not $port -or ((Test-PortBusy ([int]$port)) -and -not $ours)) {
            $port = 8080
            while ((Test-PortBusy $port) -and $port -lt 8100) { $port++ }
            if (Test-PortBusy $port) { Fail 'ports 8080 to 8100 are all in use. Pick one with $env:HOSTLIGHT_PORT = 9000.' }
        }
    }
    Set-EnvValue HOSTLIGHT_PORT "$port"
    # ClickHouse asks for 262144 open files; some Docker setups allow fewer.
    $nofile = "$(& docker run --rm alpine:3.22 sh -c 'ulimit -Hn' 2>$null)".Trim()
    if ($nofile -match '^[0-9]+$' -and [long]$nofile -lt 262144) { Set-EnvValue HOSTLIGHT_CLICKHOUSE_NOFILE $nofile }
}

function Open-Url([string]$url) {
    if ($env:NO_BROWSER -eq '1') { return }
    try {
        if ($IsLinux) { & xdg-open $url *> $null } elseif ($IsMacOS) { & open $url } else { Start-Process $url -ErrorAction Stop }
    } catch { }
}

function Test-SetupRequired([string]$port) {
    try {
        $s = Invoke-RestMethod -Uri "http://127.0.0.1:$port/api/v1/auth/session" -Headers @{ 'X-Hostlight-Client' = 'try-local' } -TimeoutSec 5 -ErrorAction Stop
        return [bool]$s.setup_required
    } catch { return $false }
}

function Start-Hostlight {
    Write-Host "Hostlight ${Version}: try it locally" -ForegroundColor White
    Test-Docker
    Get-Compose
    Initialize-Env
    $port = Get-EnvValue HOSTLIGHT_PORT
    $code = Get-EnvValue HOSTLIGHT_SETUP_CODE

    Info 'Starting Hostlight, ClickHouse and PostgreSQL (the first run downloads about 1 GB of images)'
    Dc up -d --wait --wait-timeout 300 server demo-logs
    if ($LASTEXITCODE -ne 0) {
        Write-Host '--- last lines of the server log ---'
        Dc logs --no-log-prefix --tail 40 server
        Fail "the stack did not become healthy. More: docker compose --project-directory `"$Dir`" logs server clickhouse postgres"
    }
    Ok "dashboard ready on http://127.0.0.1:$port"

    if (-not (Dc ps -a -q agent 2>$null)) {
        Info 'Connecting the demo agent'
        $out = (Dc exec -T server /app/hostlight-server enrollment-token create --description 'try-local demo agent' 2>$null) -join "`n"
        $token = [regex]::Match($out, 'hlet_[A-Za-z0-9_-]+').Value
        if (-not $token) { Fail "could not create an enrollment token. Look at: docker compose --project-directory `"$Dir`" logs server" }
        Set-EnvValue HOSTLIGHT_ENROLLMENT_TOKEN $token
    }
    Dc up -d agent 2>$null | Out-Null
    if ($LASTEXITCODE -ne 0) { Dc up -d agent }
    Ok 'demo agent started: host "docker-host" appears within a minute'

    $url = "http://127.0.0.1:$port"
    Write-Host ''
    Write-Host 'Hostlight is running.' -ForegroundColor Green
    Write-Host ''
    if (Test-SetupRequired $port) {
        Write-Host "  Open $url and create your administrator account with this setup code:"
        Write-Host ''
        Write-Host "      $code" -ForegroundColor White
        try { Set-Clipboard -Value $code -ErrorAction Stop; Write-Host '      (copied to the clipboard)' } catch { }
        Write-Host ''
        Open-Url "$url/setup#code=$code"
    } else {
        Write-Host "  Open $url and sign in."
        Open-Url $url
    }
    Write-Host '  What you get: live charts for the machine Docker runs on, sample logs from three'
    Write-Host '  services (checkout, nginx, worker) with search and live tail, and the default alert rules.'
    Write-Host ''
    Write-Host "  Stop:    `$env:HOSTLIGHT_TRY_COMMAND='stop';   irm https://raw.githubusercontent.com/$Repo/$Ref/scripts/try-local.ps1 | iex"
    Write-Host "  Remove:  `$env:HOSTLIGHT_TRY_COMMAND='remove'; irm https://raw.githubusercontent.com/$Repo/$Ref/scripts/try-local.ps1 | iex"
    Write-Host "  Or with Docker directly: cd `"$Dir`"; docker compose stop"
    Write-Host ''
    Write-Host "  Ready for real servers? https://github.com/$Repo#quick-start"
}

function Assert-Started { if (-not (Test-Path $ComposeFile)) { Fail "nothing to do: Hostlight was not started from $Dir" } }

switch ($Command) {
    'start' { Start-Hostlight }
    'stop' { Assert-Started; Dc stop; Ok 'stopped; data kept. Start again with the same command.' }
    { $_ -in 'remove', 'down', 'uninstall' } {
        Assert-Started
        Dc down --volumes --remove-orphans
        Remove-Item -Force $ComposeFile, $EnvFile -ErrorAction SilentlyContinue
        Remove-Item $Dir -ErrorAction SilentlyContinue
        Ok 'removed Hostlight and its data'
    }
    'status' { Assert-Started; Dc ps }
    'setup-code' { Assert-Started; Get-EnvValue HOSTLIGHT_SETUP_CODE }
    default { Fail "unknown command ${Command}: use start, stop, remove, status or setup-code" }
}
# The one-line form runs in the caller's session: leave the variable unset for next time.
Remove-Item Env:HOSTLIGHT_TRY_COMMAND -ErrorAction SilentlyContinue
