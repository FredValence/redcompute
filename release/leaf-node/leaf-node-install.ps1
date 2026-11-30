# Leaf Node for Windows. Use the PowerShell command in Leaf under Compute > Nodes > Add a node.
# That command verifies this script against the signed release and passes the verified archive details.
# This installer checks the archive before invoking Leaf Node's per-user installation.
# Pairing is a separate step. Get-LeafNode finds the installed executable.
# LEAF_NODE_HOME can isolate a test installation from the user's normal Leaf Node data and startup.

function Get-LeafNode {
    <# The installed leaf-node.exe (from current.json), or $null when none is installed. #>
    $programs = if ($env:LEAF_NODE_HOME) { Join-Path $env:LEAF_NODE_HOME 'programs' }
                else { Join-Path $env:LOCALAPPDATA 'Programs\LeafNode' }
    $current = Join-Path $programs 'current.json'
    if (-not (Test-Path -LiteralPath $current -PathType Leaf)) { return $null }
    $path = (Get-Content -LiteralPath $current -Raw | ConvertFrom-Json).path
    $exe = Join-Path $path 'leaf-node.exe'
    if (Test-Path -LiteralPath $exe -PathType Leaf) { return $exe }
    return $null
}

function Install-LeafNode {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][uri] $ArchiveUrl,
        [Parameter(Mandatory)][ValidatePattern('^[0-9a-f]{64}$')][string] $ArchiveSha256,
        [Parameter(Mandatory)][ValidateRange(1, [long]::MaxValue)][long] $ArchiveSizeBytes
    )
    $saved = $ProgressPreference
    $ProgressPreference = 'SilentlyContinue'
    $work = Join-Path ([IO.Path]::GetTempPath()) ('leaf-node-install-' + [Guid]::NewGuid().ToString('N'))
    try {
        Assert-LeafNodeUser
        New-Item -ItemType Directory -Path $work | Out-Null
        Write-LeafNode 'downloading Leaf Node...'
        $zip = Join-Path $work 'leaf-node-win-x64.zip'
        Save-LeafNodeUrl $ArchiveUrl $zip
        if ((Get-Item -LiteralPath $zip).Length -ne $ArchiveSizeBytes -or (Get-LeafNodeHash $zip) -cne $ArchiveSha256) {
            throw 'the download does not match the release manifest; nothing was installed.'
        }
        $folder = Join-Path $work 'leaf-node'
        Expand-Archive -LiteralPath $zip -DestinationPath $folder
        $exe = Join-Path $folder 'leaf-node.exe'
        if (-not (Test-Path -LiteralPath $exe -PathType Leaf)) { throw 'the archive has no leaf-node.exe.' }
        Write-LeafNode 'installing (an installed leaf-node is stopped and upgraded)...'
        Invoke-LeafNodeExe $exe @('install')
        $installed = Get-LeafNode
        Write-LeafNode "done. Pair this machine with the code from Leaf (Compute > Nodes > Add a node):"
        Write-LeafNode "  & `"$installed`" pair --server https://<leaf address> --code <code>"
    }
    finally {
        $ProgressPreference = $saved
        if (Test-Path -LiteralPath $work) { Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue }
    }
}

function Uninstall-LeafNode {
    <# Unpairs (best effort), deletes the node's key, autostart, the Apps entry, data and program files. #>
    [CmdletBinding()]
    param()
    Assert-LeafNodeUser
    $exe = Get-LeafNode
    if (-not $exe) { Write-LeafNode 'leaf-node is not installed.'; return }
    # Run from a copy, so the installed folder holds no running program and goes at once.
    $work = Join-Path ([IO.Path]::GetTempPath()) ('leaf-node-uninstall-' + [Guid]::NewGuid().ToString('N'))
    try {
        Copy-Item -LiteralPath (Split-Path -Parent $exe) -Destination $work -Recurse
        $copy = Join-Path $work 'leaf-node.exe'
        Invoke-LeafNodeExe $copy @('uninstall')
    }
    finally {
        if (Test-Path -LiteralPath $work) { Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue }
    }
}

function Write-LeafNode([string] $Message) { Write-Host "leaf-node installer: $Message" }

function Assert-LeafNodeUser {
    if (-not [Environment]::Is64BitOperatingSystem) { throw 'leaf-node needs 64-bit Windows.' }
    $identity = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
    if ($identity.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw 'run this in a normal PowerShell, not as administrator: leaf-node installs for your user only.'
    }
}

function Save-LeafNodeUrl([string] $Url, [string] $Path) {
    $uri = [Uri]$Url
    if ($uri.Scheme -cne 'https') { throw "refusing to download from $Url (https only)." }
    [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
    try { Invoke-WebRequest -Uri $Url -OutFile $Path -UseBasicParsing -ErrorAction Stop }
    catch { throw "could not download $Url ($($_.Exception.Message))" }
}

function Get-LeafNodeHash([string] $Path) { (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant() }

function Invoke-LeafNodeExe([string] $Exe, [string[]] $Arguments) {
    # leaf-node.exe is a Windows (no console) program: PowerShell would not wait for it, so it runs as a
    # process whose output is read here. The agent it starts holds none of these pipes.
    $start = New-Object Diagnostics.ProcessStartInfo
    $start.FileName = $Exe
    $start.Arguments = ($Arguments | ForEach-Object { '"' + $_ + '"' }) -join ' '
    $start.UseShellExecute = $false
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $start.CreateNoWindow = $true
    $process = [Diagnostics.Process]::Start($start)
    $stderr = $process.StandardError.ReadToEndAsync()
    $stdout = $process.StandardOutput.ReadToEnd()
    $process.WaitForExit()
    foreach ($line in (($stdout + $stderr.Result) -split "`r?`n")) { if ($line) { Write-Host "  $line" } }
    if ($process.ExitCode -ne 0) { throw "leaf-node $($Arguments -join ' ') failed ($($process.ExitCode))." }
}
