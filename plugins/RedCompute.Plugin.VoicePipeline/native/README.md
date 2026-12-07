# libdatachannel (native binary of the VoicePipeline plugin)

`datachannel.dll` and its licence texts are **not versioned** (see `../.gitignore`). `pwsh scripts/fetch-native.ps1` downloads
the pinned official release over HTTPS, checks the SHA-256 of the zip and of the DLL, and puts `datachannel.dll` in this folder
and the licence texts in `licenses/`. The plugin project copies the DLL to its own output (so to the tests).

**How it ships.** The release workflow runs the script before restoring, and publishes with `RequireVoicePipelineNative=true`.
The App's build (`ResolveVoicePipelineNative` in `RedCompute.App.csproj`) checks the DLL's SHA-256 again and copies it to
`plugins/datachannel.dll`, beside the plugin DLL, with `SOURCE.txt` and the licences in `plugins/licenses/libdatachannel/`, in the build output
and in the published runtime. A DLL with another hash fails the build. Only a Windows x64 output gets it (a `linux-x64` publish does not). Without the file (a developer build that did not run the
script) the build goes on and the provider reports status `Error` with the reason; with the flag set the build fails.

The Windows release also carries `MSVCP140.dll`, `VCRUNTIME140.dll`, and `VCRUNTIME140_1.dll` beside `RedCompute.exe`.
The upstream libdatachannel binary imports these Visual C++ libraries. The release takes the x64 redistributable files
from the runner's Visual Studio installation so a fresh Windows machine can load the plugin without a system-wide install.

| | |
|---|---|
| Project | libdatachannel, <https://github.com/paullouisageneau/libdatachannel> |
| Version | v0.25.0 (official release) |
| Asset | `libdatachannel-v0.25.0-windows-x64.zip` (2.9 MB), `bin/datachannel.dll` |
| SHA-256 of the zip | `9b7b0bc1446af329290adccde2bc17034991b09ec23321e64115ac8fd9330e52` |
| SHA-256 of `datachannel.dll` | `2c80edaf1900e09d62a8cc71c5495f91c2a2b4606565a49b4c0c248ddf5bf2bc` (7,004,160 bytes) |
| Content | libdatachannel with libjuice (ICE), usrsctp (data channel), libsrtp, OpenSSL 3.6.5 linked statically |
| Licence | MPL-2.0. The script copies the licence texts of libdatachannel and of the libraries linked in (libjuice, usrsctp, libsrtp, OpenSSL) to `licenses/`; `SOURCE.txt` (versioned) gives the source location required by MPL-2.0 and the plog (MIT) licence, which the release does not carry |
| Platform | Windows x64 only. Linux needs its own build of the same version (not provided yet). |

Both hashes were checked on 2026-12-07 (the zip downloaded again by the script, the DLL identical to the prototype's). To change
version, update the script, this table and `VoicePipelineNativeSha256` in `RedCompute.App.csproj` together.
The C API used (`rtc*`) is declared in `Interop/Rtc.cs`; the library's life (`rtcInitLogger` and `rtcCleanup`, once per
process) is in `Interop/NativeRuntime.cs`.
