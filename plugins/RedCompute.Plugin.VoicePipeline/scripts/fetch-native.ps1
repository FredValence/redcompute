# Fetches the official libdatachannel v0.25.0 binary (Windows x64, OpenSSL 3.6.5 linked statically) into ..\native\.
# Needs the GitHub CLI (gh). The zip is checked against the SHA-256 recorded in native\README.md before anything is copied.
$ErrorActionPreference = 'Stop'
$pluginRoot = Split-Path $PSScriptRoot -Parent
$version = 'v0.25.0'
$asset = "libdatachannel-$version-windows-x64.zip"
$expectedZip = '9b7b0bc1446af329290adccde2bc17034991b09ec23321e64115ac8fd9330e52'
$scratch = if ($env:REDLEAF_SCRATCH_DIR) { $env:REDLEAF_SCRATCH_DIR } else { [System.IO.Path]::GetTempPath() }
$tmp = Join-Path $scratch 'dl-libdatachannel'
New-Item -ItemType Directory -Force $tmp | Out-Null
$zip = Join-Path $tmp $asset
gh release download $version -R paullouisageneau/libdatachannel -p $asset -D $tmp --clobber
$hash = (Get-FileHash $zip -Algorithm SHA256).Hash.ToLower()
if ($hash -ne $expectedZip) { throw "Unexpected SHA-256 for ${asset}: $hash" }
$x = Join-Path $tmp "x"; if (Test-Path $x) { Remove-Item -Recurse -Force $x }
Add-Type -AssemblyName System.IO.Compression.FileSystem
[System.IO.Compression.ZipFile]::ExtractToDirectory($zip, $x)
New-Item -ItemType Directory -Force (Join-Path $pluginRoot 'native') | Out-Null
Copy-Item (Join-Path $tmp "x\libdatachannel-$version-windows-x64\bin\datachannel.dll") (Join-Path $pluginRoot 'native\datachannel.dll') -Force
Write-Host 'native\datachannel.dll installed.'
