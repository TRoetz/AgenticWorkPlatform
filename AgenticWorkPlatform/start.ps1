<#
.SYNOPSIS
    Starts the AgenticWorkPlatform control plane (portal + REST + MCP at one URL).

.DESCRIPTION
    Builds the portal bundle into the API's wwwroot and launches the Control Plane API,
    which serves the portal, /api/v1, and the /mcp streamable-HTTP endpoint from a single port.

    Optional extras:
      -Demo      also launches AgentTeamDemo (needs OPENAI_API_KEY and a reachable model endpoint)
      -Frontend  also launches the Vite dev server for UI work (proxies /api, /mcp, /stepflow to the API)

.EXAMPLE
    .\start.ps1                    # build + run API/portal on http://localhost:5080
    .\start.ps1 -SkipBuild         # reuse existing binaries
    .\start.ps1 -Demo -Frontend    # full stack incl. demo agents and hot-reload UI
#>
[CmdletBinding()]
param(
    [switch]$SkipBuild,
    [switch]$Demo,
    [switch]$Frontend,
    [string]$Url = "http://localhost:5080"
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
        Invoke-WebRequest -Uri $Url -UseBasicParsing -TimeoutSec 2 | Out-Null
        $ready = $true
        break
    }
    catch { Start-Sleep -Milliseconds 500 }
}
if (-not $ready) { throw "API did not become ready at $Url within 90s; see $apiLog" }

Write-Host ""
Write-Host "Portal:      $Url/" -ForegroundColor Green
Write-Host "OpenAPI:     $Url/openapi/v1.json" -ForegroundColor Green
Write-Host "MCP:         $Url/mcp (streamable HTTP)" -ForegroundColor Green
if ($Frontend) { Write-Host "UI dev:      http://localhost:5173 (Vite, hot reload)" -ForegroundColor Green }
Write-Host "Logs:        $logDir" -ForegroundColor DarkGray
Write-Host "Press Ctrl+C to stop everything." -ForegroundColor DarkGray

Wait-Process -Id $api.Id
Stop-Children