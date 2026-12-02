#!/usr/bin/env pwsh
<#
.SYNOPSIS
    Checks the eval cases themselves, without agents (ADR-0016, T-026).

.DESCRIPTION
    For every case, in a fresh copy of its project:
      - the hidden tests fail on the project as it is (the case asks for something the code does not do yet);
      - with the reference solution, the hidden tests and all the project's tests pass;
      - every mutant passes the project's own tests but makes the solution's tests fail (for "tests" cases: the
        expected tests catch real mistakes the existing ones miss).
    Cases that must end in a STOP only have their project built and tested.

.EXAMPLE
    ./evals/verify.ps1
    ./evals/verify.ps1 -Case bugfix-*
#>
[CmdletBinding()]
param(
    [string] $Version = 'v1',
    [string] $Case = '*'
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$dataset = Join-Path $PSScriptRoot $Version
$work = Join-Path ([IO.Path]::GetTempPath()) "factory-evals-$([Guid]::NewGuid().ToString('N').Substring(0, 8))"
$failures = [System.Collections.Generic.List[string]]::new()

function Copy-Overlay([string] $From, [string] $To) {
    if (-not (Test-Path -LiteralPath $From -PathType Container)) {
        return
    }
    Get-ChildItem -LiteralPath $From -Recurse -File | ForEach-Object {
        $relative = [IO.Path]::GetRelativePath($From, $_.FullName)
        $target = Join-Path $To $relative
        New-Item -ItemType Directory -Force -Path (Split-Path $target) | Out-Null
        Copy-Item -LiteralPath $_.FullName -Destination $target -Force
    }
}

# A fresh copy of the project with the given overlays laid over it, in order.
function New-Copy([string] $Project, [string[]] $Overlays) {
    $target = Join-Path $work ([Guid]::NewGuid().ToString('N').Substring(0, 8))
    $source = Join-Path $dataset "projects/$Project"
    Get-ChildItem -LiteralPath $source -Recurse -File -Force |
        Where-Object { $_.FullName -notmatch '[\\/](bin|obj)[\\/]' } |
        ForEach-Object {
            $relative = [IO.Path]::GetRelativePath($source, $_.FullName)
            $destination = Join-Path $target $relative
            New-Item -ItemType Directory -Force -Path (Split-Path $destination) | Out-Null
            Copy-Item -LiteralPath $_.FullName -Destination $destination
        }
    foreach ($overlay in $Overlays) {
        Copy-Overlay $overlay $target
    }
    return $target
}

# Exit code of `dotnet test` in the folder; the output goes to a log next to it. A run that hangs (a mutant looping
# forever) is cut off by the platform's timeout and ends with its own exit code, which counts as broken, not failed.
function Invoke-Tests([string] $Folder, [string[]] $Filter = @()) {
    Push-Location -LiteralPath $Folder
    try {
        $arguments = @('test', '--', '--timeout', '5m') + $Filter
        & dotnet @arguments *> (Join-Path $Folder 'verify.log')
        return $LASTEXITCODE
    }
    finally {
        Pop-Location
    }
}

# Tests failed (2), as opposed to no tests found (8), a timeout or a runner problem: those are a broken check.
function Test-Failed([int] $Code) {
    return $Code -eq 2
}

# Hidden tests fail on the project as it is: they ran and failed, or they do not compile because the API they test is
# not there yet. Any other build error (in the project itself, a restore failure) is a broken check.
function Test-HiddenFailed([int] $Code, [string] $Folder) {
    if ($Code -eq 2) {
        return $true
    }
    if ($Code -ne 1) {
        return $false
    }
    $errors = @(Select-String -LiteralPath (Join-Path $Folder 'verify.log') -Pattern ': error ' | ForEach-Object { $_.Line })
    return $errors.Count -gt 0 -and @($errors | Where-Object { $_ -notmatch '[\\/]Hidden[\\/][^\\/(]+\.cs\(' }).Count -eq 0
}

function Assert-Case([string] $Id, [bool] $Condition, [string] $Message, [string] $Folder) {
    if ($Condition) {
        Write-Host "  ok    $Message"
    }
    else {
        Write-Host "  FAIL  $Message (log: $Folder/verify.log)" -ForegroundColor Red
        $failures.Add("${Id}: $Message")
    }
}

function Test-Folder([string] $Path) {
    return (Test-Path -LiteralPath $Path -PathType Container) -and @(Get-ChildItem -LiteralPath $Path -Recurse -File).Count -gt 0
}

New-Item -ItemType Directory -Force -Path $work | Out-Null
$cases = @(Get-ChildItem -LiteralPath (Join-Path $dataset 'cases') -Directory | Where-Object { $_.Name -like $Case } | Sort-Object Name)
if ($cases.Count -eq 0) {
    Write-Host "No case matches '$Case'." -ForegroundColor Red
    exit 1
}

foreach ($folder in $cases) {
    $id = $folder.Name
    $yaml = Get-Content -Raw -LiteralPath (Join-Path $folder.FullName 'case.yaml')
    $project = [regex]::Match($yaml, '(?m)^project:\s*["'']?([a-z0-9-]+)').Groups[1].Value
    $outcome = [regex]::Match($yaml, '(?m)^expected_outcome:\s*["'']?([a-z]+)').Groups[1].Value
    $hidden = Join-Path $folder.FullName 'hidden'
    $solution = Join-Path $folder.FullName 'solution'
    $mutants = Join-Path $folder.FullName 'mutants'
    $hasHidden = Test-Folder $hidden
    $hasMutants = Test-Folder $mutants
    Write-Host "$id ($project, $outcome)"

    if ($outcome -eq 'stop') {
        $copy = New-Copy $project @()
        Assert-Case $id ((Invoke-Tests $copy) -eq 0) 'the project builds and its tests pass' $copy
        continue
    }

    if (-not ($hasHidden -or $hasMutants) -or -not (Test-Folder $solution)) {
        Assert-Case $id $false 'a case that ends in a PR has a solution and hidden tests or mutants' $folder.FullName
        continue
    }

    if ($hasHidden) {
        $copy = New-Copy $project @($hidden)
        Assert-Case $id (Test-HiddenFailed (Invoke-Tests $copy @('--filter-namespace', '*.Hidden')) $copy) 'hidden tests fail on the project as it is' $copy
    }

    $copy = New-Copy $project @($solution, $hidden)
    Assert-Case $id ((Invoke-Tests $copy) -eq 0) 'with the solution all tests pass' $copy

    if ($hasMutants) {
        foreach ($mutant in Get-ChildItem -LiteralPath $mutants -Directory) {
            # The project's own tests miss the mutant, so catching it is the task's tests' doing.
            $copy = New-Copy $project @($mutant.FullName)
            Assert-Case $id ((Invoke-Tests $copy) -eq 0) "mutant $($mutant.Name) passes the project's own tests" $copy
            $copy = New-Copy $project @($solution, $hidden, $mutant.FullName)
            Assert-Case $id (Test-Failed (Invoke-Tests $copy)) "mutant $($mutant.Name) is caught" $copy
        }
    }
}

if ($failures.Count -gt 0) {
    Write-Host "`n$($failures.Count) problems; copies are kept in $work" -ForegroundColor Red
    $failures | ForEach-Object { Write-Host "  $_" }
    exit 1
}

Remove-Item -Recurse -Force -LiteralPath $work
Write-Host "`nAll $($cases.Count) cases hold."
