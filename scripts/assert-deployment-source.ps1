param(
    [Parameter(Mandatory)][string]$RepositoryRoot
)

$ErrorActionPreference = 'Stop'

function Assert-PrimaryMainCheckout {
    param([string]$Path, [string]$Name)

    $root = [IO.Path]::GetFullPath($Path)
    $gitDirectory = Join-Path $root '.git'
    $message = "$Name deployment source must be its primary Git checkout on main ($root)."
    # Git uses a gitfile and separate metadata for linked worktrees.
    if (-not (Test-Path -LiteralPath $gitDirectory -PathType Container)) {
        throw $message
    }

    $source = @(git --no-optional-locks -C ($root.Replace('\', '/')) rev-parse --path-format=absolute `
        --show-toplevel --git-dir --git-common-dir --symbolic-full-name HEAD)
    if ($LASTEXITCODE -ne 0 -or $source.Count -ne 4 -or $source[3] -cne 'refs/heads/main') {
        throw $message
    }
    if ([IO.Path]::GetFullPath($source[0]).TrimEnd([IO.Path]::DirectorySeparatorChar) -ne
        $root.TrimEnd([IO.Path]::DirectorySeparatorChar) -or
        [IO.Path]::GetFullPath($source[1]) -ne $gitDirectory -or
        [IO.Path]::GetFullPath($source[2]) -ne $gitDirectory) {
        throw $message
    }
}

Assert-PrimaryMainCheckout -Path $RepositoryRoot -Name 'RedCompute'
Assert-PrimaryMainCheckout -Path (Join-Path $RepositoryRoot '..\redbamboo-packages') -Name 'RedBamboo Packages'
