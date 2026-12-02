#!/usr/bin/env pwsh
<#
.SYNOPSIS
    Starts and stops the Dark Factory locally.

.DESCRIPTION
    up      Start Factory DB (compose.yml), wait until it is healthy, then run the Factory API in the foreground.
            -InfraOnly starts the database only. The API also serves the UI built with `npm run build:api`.
    down    Stop Factory DB. Data stays in the factory-db volume; -Purge deletes it too.
    status  Show the factory's containers.
    check   Check git, the container engine, the agent CLIs and the database connection, change nothing.
    login   Sign the factory's own agent profiles in to the subscriptions, once: -Agent claude or codex.
            The factory never uses your personal profile (ADR-0004): its Claude Code profile is
            Factory:Claude:ConfigDir or <DataDirectory>/claude, its Codex home Factory:Codex:Home or
            <DataDirectory>/codex, resolved by the API exactly as the agent worker resolves them.

    The container engine is podman unless FACTORY_CONTAINER_ENGINE says docker.

.EXAMPLE
    ./factory.ps1 up
    ./factory.ps1 down -Purge
    ./factory.ps1 login -Agent claude
#>
[CmdletBinding()]
param(
    [Parameter(Position = 0)]
    [ValidateSet('up', 'down', 'status', 'check', 'login')]
    [string] $Command = 'up',

    [ValidateSet('claude', 'codex')]
    [string] $Agent = 'claude',

    [switch] $InfraOnly,

    [switch] $Purge
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$root = $PSScriptRoot
$composeFile = Join-Path $root 'compose.yml'
$apiProject = Join-Path $root 'src/Factory.Api'
$engine = if ($env:FACTORY_CONTAINER_ENGINE) { $env:FACTORY_CONTAINER_ENGINE } else { 'podman' }
$dbPort = if ($env:FACTORY_DB_PORT) { $env:FACTORY_DB_PORT } else { '55433' }
$dbPassword = if ($env:FACTORY_DB_PASSWORD) { $env:FACTORY_DB_PASSWORD } else { 'factory' }
$dbLabel = 'io.dark-factory.component=db'
$dbVolume = 'factory_factory-db'

# The API gets the same engine and database compose uses, unless they are set for it explicitly.
if (-not $env:Factory__ContainerEngine__Command) {
    $env:Factory__ContainerEngine__Command = $engine
}
if (-not $env:ConnectionStrings__FactoryDb) {
    $env:ConnectionStrings__FactoryDb = "Host=localhost;Port=$dbPort;Database=factory;Username=factory;Password=$dbPassword"
}

# Locally the SCM gateway uses the GitHub CLI's login, unless a token is set explicitly (T-010).
if (-not $env:Factory__Scm__GitHub__Token -and (Get-Command gh -ErrorAction SilentlyContinue)) {
    $ghToken = & gh auth token 2>$null
    if ($LASTEXITCODE -eq 0 -and $ghToken) {
        $env:Factory__Scm__GitHub__Token = "$ghToken".Trim()
    }
}

# The API serves the UI built with `npm run build:api` on its own port (T-022); without a build use `npm run dev:api`.
# Only a default: Factory:WebRoot from the configuration still wins.
$env:Factory__DefaultWebRoot = Join-Path $root 'src/Factory.Web/dist-api'
# The eval dataset of this repository (T-027), unless the environment names another.
if (-not $env:Factory__Evals__Root) { $env:Factory__Evals__Root = Join-Path $root 'evals' }
$webRoot = if ($env:Factory__WebRoot) { $env:Factory__WebRoot } else { $env:Factory__DefaultWebRoot }

function Assert-Engine {
    if (-not (Get-Command $engine -ErrorAction SilentlyContinue)) {
        throw "'$engine' is not on PATH. Install Podman, or set FACTORY_CONTAINER_ENGINE=docker."
    }
    & $engine info *> $null
    if ($LASTEXITCODE -ne 0) {
        $hint = if ($engine -eq 'podman') { 'podman machine start' } else { 'start the Docker daemon' }
        throw "'$engine' is installed but not running: $hint."
    }
}

function Invoke-Compose([string[]] $Arguments) {
    & $engine compose -f $composeFile @Arguments
    # podman-compose returns 0 even when a service fails (PoC-2), so callers check the containers themselves.
    if ($LASTEXITCODE -ne 0) {
        throw "$engine compose $($Arguments -join ' ') failed with exit code $LASTEXITCODE."
    }
}

function Wait-Database([int] $TimeoutSeconds = 90) {
    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    while ((Get-Date) -lt $deadline) {
        $status = & $engine ps --filter "label=$dbLabel" --format '{{.Status}}'
        if ($status -match '\(healthy\)') {
            Write-Host "Factory DB is ready on 127.0.0.1:$dbPort."
            return
        }
        Start-Sleep -Seconds 2
    }
    $logs = & $engine ps -a --filter "label=$dbLabel" --format '{{.Names}}' | Select-Object -First 1
    throw "Factory DB did not become healthy in $TimeoutSeconds s. Look at: $engine logs $logs"
}

switch ($Command) {
    'up' {
        Assert-Engine
        Invoke-Compose @('up', '-d')
        Wait-Database
        if ($InfraOnly) {
            return
        }
        Write-Host 'Starting the Factory API (Ctrl+C stops it; ./factory.ps1 down stops the database).'
        if (Test-Path -LiteralPath "$webRoot/index.html" -PathType Leaf) {
            Write-Host "The UI is served at http://127.0.0.1:5180 from $webRoot."
        }
        else {
            Write-Host 'No built UI: run `npm run build:api` in src/Factory.Web, or `npm run dev:api` for the dev server.'
        }
        dotnet run --project $apiProject --launch-profile http
        exit $LASTEXITCODE
    }
    'down' {
        Assert-Engine
        if ($Purge) {
            Invoke-Compose @('down', '-v')
        }
        else {
            Invoke-Compose @('down')
        }
        # podman-compose can report success and leave things behind; check what is actually left.
        $left = & $engine ps -aq --filter "label=$dbLabel"
        if ($left) {
            throw "Factory DB container is still there: $engine rm -f -v $left"
        }
        if ($Purge -and (& $engine volume ls -q | Where-Object { $_ -eq $dbVolume })) {
            throw "Volume $dbVolume is still there: $engine volume rm $dbVolume"
        }
    }
    'status' {
        Assert-Engine
        & $engine ps -a --filter 'label=io.dark-factory.component' --format 'table {{.Names}}\t{{.Status}}\t{{.Ports}}'
        exit $LASTEXITCODE
    }
    'check' {
        dotnet run --project $apiProject --launch-profile http -- --check
        exit $LASTEXITCODE
    }
    'login' {
        # The host resolves the profile folders and CLI commands from the same configuration the agent worker uses.
        dotnet run --project $apiProject --launch-profile http -- --login $Agent
        exit $LASTEXITCODE
    }
}
