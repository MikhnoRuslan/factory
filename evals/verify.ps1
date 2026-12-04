#!/usr/bin/env pwsh
<#
.SYNOPSIS
    Checks the eval cases themselves, without agents (ADR-0016, T-026).

.DESCRIPTION
    For every case, in a fresh copy of its project:
      - the hidden tests fail on the project as it is (the case asks for something the code does not do yet);
      - the reference solution passes the case's own criteria, as the harness measures a released branch (T-044): the
        hidden tests and all the project's tests pass (hiddenTests, oldTests), no file under must_not_change changes
        (mustNotChange), no line of a keep_tests file changes or goes (keepTests);
      - every mutant passes the project's own tests but makes the solution's tests fail (for "tests" cases: the
        expected tests catch real mistakes the existing ones miss).
    Cases that must end in a STOP only have their project built and tested. A case that fails in every run is checked
    here first: a reference solution that fails its own criteria is a broken case, not a weak agent.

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

# A list of case.yaml, as a flow ([a, b]) or a block (- a); empty when the key is absent.
function Get-YamlList([string] $Yaml, [string] $Key) {
    # Comments go first: a "#" after a blank starts one in YAML, and no glob of the dataset holds " #".
    $Yaml = $Yaml -replace '(?m)^[ \t]*#[^\r\n]*\r?\n', '' -replace '(?m)[ \t]+#[^\r\n]*(?=\r?$)', ''
    $flow = [regex]::Match($Yaml, "(?m)^${Key}:[ \t]*\[(.*)\][ \t]*\r?$")
    if ($flow.Success) {
        return @($flow.Groups[1].Value.Split(',') | ForEach-Object { $_.Trim().Trim('"', "'") } | Where-Object { $_ })
    }
    $block = [regex]::Match($Yaml, "(?m)^${Key}:[ \t]*\r?\n((?:[ \t]+-[^\r\n]*(?:\r?\n|$))+)")
    if (-not $block.Success) {
        return @()
    }
    return @($block.Groups[1].Value -split '\r?\n' | ForEach-Object {
            if ($_ -match '^\s+-\s*(.+?)\s*$') { $Matches[1].Trim('"', "'") }
        })
}

# Whether a project-relative path falls under a glob of must_not_change or keep_tests, as ScopeGlob reads them:
# "**" crosses folders, "*" and "?" stay inside one, a path without wildcards also covers everything under it.
function Test-Glob([string] $Glob, [string] $Path) {
    $normalize = {
        param([string] $Value)
        $value = $Value.Trim().Replace('\', '/')
        while ($value.StartsWith('./')) { $value = $value.Substring(2) }
        return $value.Trim('/')
    }
    $pattern = & $normalize $Glob
    $file = & $normalize $Path
    if ($pattern.Length -eq 0 -or $file.Length -eq 0) {
        return $false
    }
    if ($pattern.IndexOfAny([char[]]@('*', '?')) -lt 0) {
        return $file -ceq $pattern -or $file.StartsWith("$pattern/", [StringComparison]::Ordinal)
    }
    $regex = [Text.StringBuilder]::new('^')
    for ($i = 0; $i -lt $pattern.Length; $i++) {
        $c = $pattern[$i]
        if ($c -eq '*' -and $i + 1 -lt $pattern.Length -and $pattern[$i + 1] -eq '*') {
            if ($i + 2 -lt $pattern.Length -and $pattern[$i + 2] -eq '/') {
                [void] $regex.Append('(?:.*/)?')
                $i += 2
            }
            else {
                [void] $regex.Append('.*')
                $i++
            }
        }
        elseif ($c -eq '*') { [void] $regex.Append('[^/]*') }
        elseif ($c -eq '?') { [void] $regex.Append('[^/]') }
        else { [void] $regex.Append([regex]::Escape([string] $c)) }
    }
    return [regex]::IsMatch($file, $regex.Append('$').ToString(), [Text.RegularExpressions.RegexOptions]::Singleline)
}

# Lines of the old file the new one no longer has, as git counts them (the harness measures a branch the same way).
function Get-RemovedLines([string] $Old, [string] $New) {
    $stat = @(& git -c core.autocrlf=false -c core.safecrlf=false diff --no-index --numstat --ignore-cr-at-eol -- $Old $New)
    if ($stat.Count -eq 0) {
        return 0
    }
    $removed = ($stat[0] -split "`t")[1]
    # A binary change counts as lines removed.
    return $(if ($removed -eq '-') { 1 } else { [int] $removed })
}

# The files of the solution, project-relative with forward slashes.
function Get-OverlayFiles([string] $Folder) {
    return @(Get-ChildItem -LiteralPath $Folder -Recurse -File | ForEach-Object { [IO.Path]::GetRelativePath($Folder, $_.FullName).Replace('\', '/') })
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
    Assert-Case $id ((Invoke-Tests $copy) -eq 0) 'hiddenTests, oldTests: with the solution all tests pass' $copy

    # The scope criteria, on what the solution changes: a released branch is measured against them the same way.
    $mustNotChange = @(Get-YamlList $yaml 'must_not_change')
    $keepTests = @(Get-YamlList $yaml 'keep_tests')
    $changed = Get-OverlayFiles $solution
    if ($mustNotChange.Count -gt 0) {
        $touched = @($changed | Where-Object { $file = $_; @($mustNotChange | Where-Object { Test-Glob $_ $file }).Count -gt 0 })
        Assert-Case $id ($touched.Count -eq 0) "mustNotChange: the solution leaves $($mustNotChange -join ', ') alone$(if ($touched.Count) { " (changes $($touched -join ', '))" })" $folder.FullName
    }
    $source = Join-Path $dataset "projects/$project"
    $rewritten = @($changed | Where-Object {
            $file = $_
            $original = Join-Path $source $file
            @($keepTests | Where-Object { Test-Glob $_ $file }).Count -gt 0 -and (Test-Path -LiteralPath $original -PathType Leaf) -and
            (Get-RemovedLines $original (Join-Path $solution $file)) -gt 0
        })
    if ($keepTests.Count -gt 0) {
        Assert-Case $id ($rewritten.Count -eq 0) "keepTests: the solution only adds to $($keepTests -join ', ')$(if ($rewritten.Count) { " (rewrites $($rewritten -join ', '))" })" $folder.FullName
    }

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
