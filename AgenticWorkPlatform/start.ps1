<#
.SYNOPSIS
    Starts the AgenticWorkPlatform control plane (portal + REST + MCP at one URL).

.DESCRIPTION
    Builds the portal bundle into the API's wwwroot and launches the Control Plane API,
    which serves the portal, /api/v1, and the /mcp streamable-HTTP endpoint from a single port.

    Optional extras:
      -Network   expose on every interface (0.0.0.0) at -Port (default 5080); adds a Windows firewall rule
      -Demo      also launches AgentTeamDemo (needs OPENAI_API_KEY and a reachable model endpoint)
      -Frontend  also launches the Vite dev server for UI work (proxies /api, /mcp, /stepflow to the API)
      -WindshiftEnvFile  .env holding the Windshift service PAT (default: the sibling windshift repo's .env)

.EXAMPLE
    .\start.ps1                    # build + run API/portal on http://localhost:5080
    .\start.ps1 -Network           # expose on the LAN at http://<this-machine-ip>:5080
    .\start.ps1 -Network -Port 6000 -SkipBuild
    .\start.ps1 -SkipBuild         # reuse existing binaries
    .\start.ps1 -Demo -Frontend    # full stack incl. demo agents and hot-reload UI
#>
[CmdletBinding()]
param(
    [switch]$SkipBuild,
    [switch]$Demo,
    [switch]$Frontend,
    [switch]$Network,
    [int]$Port = 5080,
    [string]$Url = "http://localhost:5080",
    [string]$WindshiftEnvFile = ""
)

$ErrorActionPreference = "Stop"
Set-Location $PSScriptRoot

$logDir = Join-Path $env:TEMP "awp-logs"
New-Item -ItemType Directory -Path $logDir -Force | Out-Null
$children = @()

function Stop-Children {
    foreach ($proc in $children) {
        if ($proc -and -not $proc.HasExited) {
            # /T kills the whole tree so no grandchild (e.g. a demo) outlives the script.
            try { taskkill /PID $proc.Id /T /F | Out-Null } catch { }
        }
    }
}
trap { Stop-Children; break }

if ($Network) {
    $Url = "http://0.0.0.0:$Port"
    Write-Warning "-Network exposes the control plane on every interface (port $Port). Auth:DevHeaders is enabled in Development: anyone reachable can act as ANY actor via the X-Actor-Id header. Only expose to networks you trust, or set Auth__DevHeaders=false and configure Entra/Windshift auth."
    $ruleName = "AgenticWorkPlatform Control Plane (TCP $Port)"
    try {
        if (-not (Get-NetFirewallRule -DisplayName $ruleName -ErrorAction SilentlyContinue)) {
            New-NetFirewallRule -DisplayName $ruleName -Direction Inbound -Protocol TCP -LocalPort $Port -Action Allow -Profile Any | Out-Null
            Write-Host "Firewall: allowed inbound TCP $Port ($ruleName)" -ForegroundColor DarkGray
        }
    }
    catch {
        Write-Warning "Could not manage the firewall (needs Administrator). If inbound connections fail, add the rule manually:`n  New-NetFirewallRule -DisplayName '$ruleName' -Direction Inbound -Protocol TCP -LocalPort $Port -Action Allow"
    }
}

if (-not $SkipBuild) {
    Write-Host "== Building portal bundle ==" -ForegroundColor Cyan
    Push-Location frontend
    try {
        npm install --no-audit --no-fund
        npm run build
    }
    finally { Pop-Location }

    Write-Host "== Building solution ==" -ForegroundColor Cyan
    dotnet build AgenticWorkPlatform.slnx -c Release --nologo
    if ($LASTEXITCODE -ne 0) { throw "dotnet build failed." }
}

if ($Demo -and -not $env:OPENAI_API_KEY) {
    Write-Warning "-Demo requested but OPENAI_API_KEY is not set; the demo will fail to reach the model."
}

$env:ASPNETCORE_ENVIRONMENT = "Development"
$env:ASPNETCORE_URLS = $Url
# Work items and projects live in App_Data/platform/agent-platform.db; the appsettings InMemory
# default would drop all work on every restart. EnsureCreated seeds the schema on a fresh checkout.
$env:Persistence__Provider = "Sqlite"
$env:Persistence__EnsureCreated = "true"
$dbPath = Join-Path $PSScriptRoot "src/Hosts/AgentPlatform.ControlPlane.Api/App_Data/platform/agent-platform.db"
$env:ConnectionStrings__Platform = "Data Source=$dbPath"

# Crew mode: edition.json stores only the NAME of the environment variable carrying the Windshift
# service PAT; the secret comes from the process environment. Load it from the Windshift repo's
# .env when the variable is not already set, so crewConnected deployments survive restarts.
$editionFile = Join-Path $PSScriptRoot "src/Hosts/AgentPlatform.ControlPlane.Api/App_Data/platform/edition.json"
$tokenVar = "CREW_WINDSHIFT_TOKEN"
$editionIsCrew = $false
if (Test-Path $editionFile) {
    try {
        $stored = Get-Content $editionFile -Raw | ConvertFrom-Json
        if ($stored.edition -eq "crewConnected") { $editionIsCrew = $true }
        if ($stored.windshift.serviceTokenEnvironmentVariable) { $tokenVar = $stored.windshift.serviceTokenEnvironmentVariable }
    } catch { }
}
if ([string]::IsNullOrWhiteSpace([Environment]::GetEnvironmentVariable($tokenVar))) {
    $envFiles = @($WindshiftEnvFile, (Join-Path $PSScriptRoot "..\..\windshift\core\.env")) | Where-Object { $_ }
    foreach ($envFile in $envFiles) {
        if (-not (Test-Path $envFile)) { continue }
        $match = Select-String -Path $envFile -Pattern ("^\s*" + [regex]::Escape($tokenVar) + "\s*=\s*(.+?)\s*$") | Select-Object -First 1
        if (-not $match) { continue }
        $value = $match.Matches[0].Groups[1].Value.Trim("'", '"')
        if ($value) {
            Set-Item "env:$tokenVar" $value
            Write-Host "Loaded Windshift service token ($tokenVar) from $envFile" -ForegroundColor DarkGray
            break
        }
    }
}
if ($editionIsCrew -and [string]::IsNullOrWhiteSpace([Environment]::GetEnvironmentVariable($tokenVar))) {
    Write-Warning "Edition is crewConnected but $tokenVar is not set; planning projects fall back to the AWP registry. Pass -WindshiftEnvFile or export the token."
}

if ($Frontend) {
    Write-Host "== Starting Vite dev server ==" -ForegroundColor Cyan
    $children += Start-Process -PassThru -FilePath "npm" -ArgumentList @("run", "dev") -WorkingDirectory (Join-Path $PSScriptRoot "frontend") `
        -RedirectStandardOutput (Join-Path $logDir "frontend.log") -RedirectStandardError (Join-Path $logDir "frontend.err.log")
}

if ($Demo) {
    Write-Host "== Starting AgentTeamDemo ==" -ForegroundColor Cyan
    $children += Start-Process -PassThru -FilePath "dotnet" -ArgumentList @("run", "--configuration", "Release", "--project", "Demo/AgentTeamDemo/AgentTeamDemo.csproj") `
        -RedirectStandardOutput (Join-Path $logDir "demo.log") -RedirectStandardError (Join-Path $logDir "demo.err.log")
}

Write-Host "== Starting Control Plane API at $Url ==" -ForegroundColor Cyan
$port = [int]([regex]::Match($Url, ':(\d+)').Captures[0].Groups[1].Value)
$holder = Get-NetTCPConnection -LocalPort $port -State Listen -ErrorAction SilentlyContinue | Select-Object -First 1
if ($holder) { throw "Port $port is already in use by PID $($holder.OwningProcess); stop it first." }
# Probe the IPv4 loopback explicitly. `localhost` resolves to ::1 first, and when the IPv6
# attempt is black-holed (no v6 listener, dropped SYN instead of refuse) it burns the whole
# request timeout, so the deadline expires against a perfectly healthy IPv4 listener.
$probeUrl = if ($Url -match '^http://(localhost|0\.0\.0\.0)(:\d+)?') { "http://127.0.0.1:$port/" } else { $Url }
$apiExe = Join-Path $PSScriptRoot "src/Hosts/AgentPlatform.ControlPlane.Api/bin/Release/net10.0/AgentPlatform.ControlPlane.Api.exe"
if (-not (Test-Path $apiExe)) { throw "Built app not found: $apiExe. Run once without -SkipBuild." }
$apiLog = Join-Path $logDir "api.log"
# Launch the built app directly: `dotnet run` would wrap it in a muxer process whose
# lifetime diverges from the server's, orphaning the real listener on teardown.
$api = Start-Process -PassThru -FilePath $apiExe -WorkingDirectory (Join-Path $PSScriptRoot "src/Hosts/AgentPlatform.ControlPlane.Api") `
    -RedirectStandardOutput $apiLog -RedirectStandardError (Join-Path $logDir "api.err.log")
$children += $api

$deadline = (Get-Date).AddSeconds(90)
$ready = $false
while ((Get-Date) -lt $deadline) {
    if ($api.HasExited) { throw "API process exited early; see $apiLog" }
    try {
        Invoke-WebRequest -Uri $probeUrl -UseBasicParsing -TimeoutSec 5 | Out-Null
        $ready = $true
        break
    }
    catch { Start-Sleep -Milliseconds 500 }
}
if (-not $ready) { throw "API did not become ready at $Url within 90s; see $apiLog" }

# Network mode: show the address other machines can actually use, not the 0.0.0.0 bind.
$displayUrl = $Url
if ($Network) {
    $lanIp = $null
    try {
        $route = Get-NetRoute -DestinationPrefix "0.0.0.0/0" -ErrorAction SilentlyContinue | Sort-Object RouteMetric | Select-Object -First 1
        if ($route) {
            $lanIp = (Get-NetIPAddress -InterfaceIndex $route.ifIndex -AddressFamily IPv4 -ErrorAction SilentlyContinue |
                Where-Object { $_.IPAddress -notlike "169.254*" } | Select-Object -First 1).IPAddress
        }
        if (-not $lanIp) {
            $lanIp = (Get-NetIPAddress -AddressFamily IPv4 -ErrorAction SilentlyContinue |
                Where-Object { $_.IPAddress -ne "127.0.0.1" -and $_.IPAddress -notlike "169.254*" } |
                Select-Object -First 1).IPAddress
        }
    } catch { }
    if ($lanIp) { $displayUrl = "http://${lanIp}:$Port" }
}

Write-Host ""
Write-Host "Portal:      $displayUrl/" -ForegroundColor Green
Write-Host "OpenAPI:     $displayUrl/openapi/v1.json" -ForegroundColor Green
Write-Host "MCP:         $displayUrl/mcp (streamable HTTP)" -ForegroundColor Green
if ($Network) { Write-Host "Listening on:  0.0.0.0:$Port (all interfaces)" -ForegroundColor DarkGray }
if ($Frontend) { Write-Host "UI dev:      http://localhost:5173 (Vite, hot reload)" -ForegroundColor Green }
Write-Host "Logs:        $logDir" -ForegroundColor DarkGray
Write-Host "Press Ctrl+C to stop everything." -ForegroundColor DarkGray

Wait-Process -Id $api.Id
Stop-Children