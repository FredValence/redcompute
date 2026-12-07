# Fetches the official libdatachannel v0.25.0 binary (Windows x64, OpenSSL 3.6.5 linked statically) into ..\native\,
# with its licence texts into ..\native\licenses\. Used by developers and by the release workflow; needs only HTTPS.
# The zip and the DLL are both checked against the SHA-256 recorded in native\README.md before anything is copied.
# The App's build checks the DLL's hash again when it copies it beside the plugin.
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$pluginRoot = Split-Path $PSScriptRoot -Parent
$version = 'v0.25.0'
$asset = "libdatachannel-$version-windows-x64.zip"
$url = "https://github.com/paullouisageneau/libdatachannel/releases/download/$version/$asset"
$expectedZip = '9b7b0bc1446af329290adccde2bc17034991b09ec23321e64115ac8fd9330e52'
$expectedDll = '2c80edaf1900e09d62a8cc71c5495f91c2a2b4606565a49b4c0c248ddf5bf2bc'
$tmp = Join-Path ([System.IO.Path]::GetTempPath()) 'dl-libdatachannel'
if (Test-Path $tmp) { Remove-Item -Recurse -Force $tmp }
New-Item -ItemType Directory -Force $tmp | Out-Null
$zip = Join-Path $tmp $asset
Invoke-WebRequest -Uri $url -OutFile $zip -UseBasicParsing -MaximumRetryCount 3 -RetryIntervalSec 5
$hash = (Get-FileHash $zip -Algorithm SHA256).Hash.ToLowerInvariant()
if ($hash -ne $expectedZip) { throw "Unexpected SHA-256 for ${asset}: $hash" }
$x = Join-Path $tmp 'x'
Add-Type -AssemblyName System.IO.Compression.FileSystem
[System.IO.Compression.ZipFile]::ExtractToDirectory($zip, $x)
$root = Join-Path $x "libdatachannel-$version-windows-x64"
$dll = Join-Path $root 'bin\datachannel.dll'
$dllHash = (Get-FileHash $dll -Algorithm SHA256).Hash.ToLowerInvariant()
if ($dllHash -ne $expectedDll) { throw "Unexpected SHA-256 for datachannel.dll: $dllHash" }
$native = Join-Path $pluginRoot 'native'
$licenses = Join-Path $native 'licenses'
New-Item -ItemType Directory -Force $licenses | Out-Null
Copy-Item $dll (Join-Path $native 'datachannel.dll') -Force
Copy-Item (Join-Path $root 'LICENSE') (Join-Path $licenses 'libdatachannel.txt') -Force
foreach ($name in 'libjuice', 'usrsctp', 'libsrtp', 'OpenSSL') {
    Copy-Item (Join-Path $root "share\licenses\$name.txt") (Join-Path $licenses "$name.txt") -Force
}
Write-Host "native\datachannel.dll and native\licenses\ installed ($version)."
