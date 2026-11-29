param(
    [Parameter(Mandatory)][string]$ScratchRoot
)

$ErrorActionPreference = 'Stop'
$repositoryRoot = Split-Path -Parent $PSScriptRoot
$testRoot = Join-Path ([IO.Path]::GetFullPath($ScratchRoot)) ('source guard ' + [Guid]::NewGuid().ToString('N'))
$main = Join-Path $testRoot 'redcompute'
$packages = Join-Path $testRoot 'redbamboo-packages'
$entries = @('rebuild.ps1', 'deploy-staged.ps1', 'handoff-staged.ps1')
$sourceScripts = $entries + @('scripts/assert-deployment-source.ps1', 'scripts/prepared-stage-source.ps1')

function Invoke-Git {
    param([string[]]$Arguments)
    & git @Arguments
    if ($LASTEXITCODE -ne 0) { throw "Fixture Git failed: $Arguments" }
}

function New-SourceFixture {
    param([string]$Path, [string]$Branch)
    New-Item -ItemType Directory -Path (Join-Path $Path 'scripts') -Force | Out-Null
    foreach ($file in $sourceScripts) {
        Copy-Item -LiteralPath (Join-Path $repositoryRoot $file) -Destination (Join-Path $Path $file)
    }
    Invoke-Git @('-C', $Path, 'init', '--quiet', "--initial-branch=$Branch")
    Invoke-Git @('-C', $Path, 'add', '--all')
    Invoke-Git @('-C', $Path, '-c', 'user.name=Source Guard Fixture', '-c', 'user.email=fixture@example.invalid',
        '-c', 'commit.gpgSign=false', '-c', 'core.hooksPath=./no-hooks', 'commit', '--quiet', '-m', 'Fixture')
}

function Assert-Rejected {
    param([scriptblock]$Action, [string]$Message)
    try {
        & $Action
    } catch {
        if ($_.Exception.Message.Contains($Message)) { return }
        throw
    }
    throw "Expected rejection: $Message"
}

function Assert-EntriesRejected {
    param([string]$Path, [string]$SourceName)
    foreach ($entry in $entries) {
        $entryPath = Join-Path $Path $entry
        $arguments = if ($entry -eq 'rebuild.ps1') { @{} } else { @{ RequestPath = Join-Path $testRoot 'missing.json' } }
        Assert-Rejected { & $entryPath @arguments } "$SourceName deployment source must be its primary Git checkout on main"
    }
    foreach ($mode in @('StageOnly', 'PrepareOnly', 'BootstrapMaintenance')) {
        $options = @{ $mode = $true }
        Assert-Rejected { & (Join-Path $Path 'rebuild.ps1') @options } "$SourceName deployment source must be its primary Git checkout on main"
    }
    if (Test-Path -LiteralPath (Join-Path $Path 'src')) { throw 'Rejected source created release directories.' }
}

New-SourceFixture $main 'main'
New-SourceFixture $packages 'main'
$guard = Join-Path $main 'scripts/assert-deployment-source.ps1'
& $guard -RepositoryRoot ($main + [IO.Path]::DirectorySeparatorChar)

$feature = Join-Path $testRoot 'feature'
New-SourceFixture $feature 'feature'
Assert-EntriesRejected $feature 'RedCompute'

$detached = Join-Path $testRoot 'detached'
New-SourceFixture $detached 'main'
$head = Invoke-Git @('-C', $detached, 'rev-parse', 'HEAD')
Set-Content -LiteralPath (Join-Path $detached '.git/HEAD') -Value $head -Encoding Ascii
Assert-EntriesRejected $detached 'RedCompute'

# Construct linked Git metadata without registering a worktree in any existing checkout.
$linked = Join-Path $testRoot 'linked'
$linkedGit = Join-Path $main '.git/worktrees/fixture'
New-Item -ItemType Directory -Path $linked,$linkedGit | Out-Null
Copy-Item -LiteralPath (Join-Path $main 'scripts') -Destination $linked -Recurse
foreach ($entry in $entries) { Copy-Item -LiteralPath (Join-Path $main $entry) -Destination $linked }
Set-Content -LiteralPath (Join-Path $linked '.git') -Value "gitdir: $linkedGit" -Encoding Ascii
Set-Content -LiteralPath (Join-Path $linkedGit 'commondir') -Value '../..' -Encoding Ascii
Set-Content -LiteralPath (Join-Path $linkedGit 'HEAD') -Value 'ref: refs/heads/main' -Encoding Ascii
Set-Content -LiteralPath (Join-Path $linkedGit 'gitdir') -Value (Join-Path $linked '.git') -Encoding Ascii
if ((Invoke-Git @('-C', $linked, 'symbolic-ref', 'HEAD')) -cne 'refs/heads/main') {
    throw 'Linked fixture must be attached to main.'
}
Assert-EntriesRejected $linked 'RedCompute'

New-Item -ItemType Directory -Path (Join-Path $packages 'dotnet') | Out-Null
$helper = Join-Path $packages 'dotnet/desktop-process.ps1'
Set-Content -LiteralPath $helper -Value "throw 'desktop helper loaded'"
$packagesHead = Join-Path $packages '.git/HEAD'
Set-Content -LiteralPath $packagesHead -Value 'ref: refs/heads/feature' -Encoding Ascii
Invoke-Git @('-C', $packages, 'update-ref', 'refs/heads/feature', 'refs/heads/main')
Assert-EntriesRejected $main 'RedBamboo Packages'
Set-Content -LiteralPath $packagesHead -Value 'ref: refs/heads/main' -Encoding Ascii

# The helper is a canary, so passing the guard cannot start a build or desktop process.
foreach ($entry in $entries) {
    $entryPath = Join-Path $main $entry
    $arguments = if ($entry -eq 'rebuild.ps1') { @{ StageOnly = $true } } else { @{ RequestPath = Join-Path $testRoot 'missing.json' } }
    Assert-Rejected { & $entryPath @arguments } 'desktop helper loaded'
}
Assert-Rejected { & (Join-Path $main 'rebuild.ps1') -PrepareOnly } 'desktop helper loaded'
Set-Content -LiteralPath (Join-Path $main 'dirty.txt') -Value 'changed'
Assert-Rejected { & (Join-Path $main 'rebuild.ps1') -PrepareOnly } 'requires a clean canonical checkout'

Set-Content -LiteralPath $helper -Value '# Offline helper fixture'
function dotnet {
    if ($args -cnotcontains "-p:RedBambooPackagesRoot=$packages") {
        throw 'The build did not select the verified AppHost source.'
    }
    throw 'isolated build reached'
}
$stage = Join-Path $main 'src/RedCompute.App/bin/Release/.rebuild-staging/leaf-test/net9.0-windows'
Assert-Rejected { & (Join-Path $main 'rebuild.ps1') -StageOnly -StageDirectory $stage } 'isolated build reached'

Write-Host 'RedCompute source guard fixture tests passed.'
