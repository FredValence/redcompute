[CmdletBinding()]
param(
    [string] $ArtifactsPath = 'artifacts/locked-restore-gate',
    [string] $RedBambooPackagesRoot
)

$ErrorActionPreference = 'Stop'
$repoRoot = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
if (-not [System.IO.Path]::IsPathRooted($ArtifactsPath)) {
    $ArtifactsPath = Join-Path $repoRoot $ArtifactsPath
}
$ArtifactsPath = [System.IO.Path]::GetFullPath($ArtifactsPath)

if ([string]::IsNullOrWhiteSpace($RedBambooPackagesRoot)) {
    $RedBambooPackagesRoot = Join-Path $repoRoot '..\redbamboo-packages'
} elseif (-not [System.IO.Path]::IsPathRooted($RedBambooPackagesRoot)) {
    $RedBambooPackagesRoot = Join-Path $repoRoot $RedBambooPackagesRoot
}
$RedBambooPackagesRoot = [System.IO.Path]::GetFullPath($RedBambooPackagesRoot)

$appHostProject = Join-Path $RedBambooPackagesRoot 'dotnet\RedBamboo.AppHost\RedBamboo.AppHost.csproj'
if (-not (Test-Path -LiteralPath $appHostProject -PathType Leaf)) {
    throw "AppHost source project was not found at '$appHostProject'."
}

function Get-LockSnapshot {
    Get-ChildItem -LiteralPath $repoRoot -Recurse -Filter 'packages*.lock.json' -File |
        Where-Object { $_.FullName -notmatch '[\\/](?:\.git|bin|obj|artifacts|\.release-deps)[\\/]' } |
        Sort-Object FullName |
        ForEach-Object {
            $relativePath = $_.FullName.Substring($repoRoot.Length).TrimStart('\', '/')
            [pscustomobject]@{
                Path = $relativePath.Replace('\', '/')
                Hash = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash
            }
        }
}

function Assert-LocksUnchanged([object[]] $Before) {
    $after = @(Get-LockSnapshot)
    $beforeText = $Before | ConvertTo-Json -Compress
    $afterText = $after | ConvertTo-Json -Compress
    if ($beforeText -cne $afterText) {
        throw 'A committed NuGet lock file was added, removed, or changed during the locked restore gate.'
    }
}

function Invoke-LockedRestore([string] $Mode, [string[]] $ExtraArguments) {
    $modeArtifacts = Join-Path $ArtifactsPath $Mode
    New-Item -ItemType Directory -Path $modeArtifacts -Force | Out-Null
    $arguments = @(
        'restore', (Join-Path $repoRoot 'RedCompute.sln'),
        '--locked-mode',
        '--artifacts-path', $modeArtifacts,
        '--maxcpucount:1',
        '--nologo',
        "-p:RedBambooPackagesRoot=$RedBambooPackagesRoot"
    ) + $ExtraArguments

    & dotnet @arguments
    if ($LASTEXITCODE -ne 0) {
        throw "The $Mode locked restore failed with exit code $LASTEXITCODE."
    }
}

function Invoke-LockedRestoreGate {
    $locksBefore = @(Get-LockSnapshot)
    if ($locksBefore.Count -eq 0) {
        throw 'No committed NuGet lock files were found.'
    }
    $siblingStatusBefore = @(git -C $RedBambooPackagesRoot status --porcelain=v1 --untracked-files=all)
    if ($LASTEXITCODE -ne 0) {
        throw "Unable to inspect the AppHost source checkout at '$RedBambooPackagesRoot'."
    }

    $restoreFailure = $null
    try {
        # One graph per host OS (LeafTargetOs, see Directory.Build.props), RID-neutral and
        # runtime-specific. The linux graphs restore from any build machine.
        Invoke-LockedRestore -Mode 'windows-neutral' -ExtraArguments @('-p:LeafTargetOs=windows')
        Invoke-LockedRestore -Mode 'win-x64' -ExtraArguments @('--runtime', 'win-x64')
        Invoke-LockedRestore -Mode 'linux-neutral' -ExtraArguments @('-p:LeafTargetOs=linux')
        Invoke-LockedRestore -Mode 'linux-x64' -ExtraArguments @('--runtime', 'linux-x64')
    } catch {
        $restoreFailure = $_
    }

    Assert-LocksUnchanged -Before $locksBefore
    $siblingStatusAfter = @(git -C $RedBambooPackagesRoot status --porcelain=v1 --untracked-files=all)
    if ($LASTEXITCODE -ne 0) {
        throw "Unable to re-inspect the AppHost source checkout at '$RedBambooPackagesRoot'."
    }
    if (($siblingStatusBefore -join "`n") -cne ($siblingStatusAfter -join "`n")) {
        throw 'The locked restore changed the AppHost source checkout.'
    }
    if ($null -ne $restoreFailure) {
        throw $restoreFailure
    }

    Write-Host "Locked restore gate passed for the windows, win-x64, linux and linux-x64 graphs; $($locksBefore.Count) lock files were unchanged."
}

# CI and local callers each get a private directory for NuGet and MSBuild's temporary files.
# The explicit artifacts path is the gate's evidence and follows the caller's existing policy.
$tempParent = if ($env:REDLEAF_SCRATCH_DIR) { $env:REDLEAF_SCRATCH_DIR }
    elseif ($env:RUNNER_TEMP) { $env:RUNNER_TEMP }
    else { [IO.Path]::GetTempPath() }
$tempParent = (Resolve-Path -LiteralPath $tempParent).ProviderPath
$runTemp = Join-Path $tempParent ('redcompute-locked-restore-' + [Guid]::NewGuid().ToString('N'))
$previous = @{}
$runEnvironment = @{
    TEMP = $runTemp
    TMP = $runTemp
    TMPDIR = $runTemp
    MSBUILDDISABLENODEREUSE = '1'
    DOTNET_CLI_USE_MSBUILD_SERVER = '0'
}
foreach ($name in $runEnvironment.Keys) { $previous[$name] = [Environment]::GetEnvironmentVariable($name) }
$ownsTemp = $false
try {
    New-Item -ItemType Directory -Path $runTemp | Out-Null
    $ownsTemp = $true
    foreach ($name in $runEnvironment.Keys) { [Environment]::SetEnvironmentVariable($name, $runEnvironment[$name]) }
    Invoke-LockedRestoreGate
} finally {
    foreach ($name in $previous.Keys) { [Environment]::SetEnvironmentVariable($name, $previous[$name]) }
    if ($ownsTemp) {
        foreach ($attempt in 0..6) {
            try {
                $directory = [IO.DirectoryInfo]::new($runTemp)
                if ($directory.Exists -and ($directory.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
                    throw "Refusing to clean a redirected locked restore directory: $runTemp"
                }
                [IO.Directory]::Delete($directory.FullName, $true)
                break
            } catch {
                $cause = $_.Exception.GetBaseException()
                if ($cause -is [IO.DirectoryNotFoundException]) { break }
                if ($cause -isnot [IO.IOException] -and $cause -isnot [UnauthorizedAccessException]) { throw }
                if ($attempt -eq 6) {
                    [Console]::Error.WriteLine("Could not remove locked restore TEMP '$runTemp': $($cause.Message)")
                } else {
                    [Threading.Thread]::Sleep(250)
                }
            }
        }
    }
}
