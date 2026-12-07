# libdatachannel (native binary of the VoicePipeline plugin)

`datachannel.dll` is **not versioned** (see `../.gitignore`) and **nothing ships it yet**: `pwsh scripts/fetch-native.ps1` fetches it into this
folder, and the plugin project copies it to its own output (so to the tests). How it reaches an installed RedCompute (pinned
download in CI, or a separate package) is an open question for the maintainers; until then the provider, built without it,
reports status `Error` with the reason and nothing else changes.

| | |
|---|---|
| Project | libdatachannel, <https://github.com/paullouisageneau/libdatachannel> |
| Version | v0.25.0 (official release) |
| Asset | `libdatachannel-v0.25.0-windows-x64.zip` (2.9 MB), `bin/datachannel.dll` |
| SHA-256 of the zip | `9b7b0bc1446af329290adccde2bc17034991b09ec23321e64115ac8fd9330e52` |
| SHA-256 of `datachannel.dll` | `2c80edaf1900e09d62a8cc71c5495f91c2a2b4606565a49b4c0c248ddf5bf2bc` (7,004,160 bytes) |
| Content | libdatachannel with libjuice (ICE), usrsctp (data channel), libsrtp, OpenSSL 3.6.5 linked statically |
| Licence | MPL-2.0 (the zip carries `LICENSE`); the bundled libraries have their own, listed in the zip's `share/` |
| Platform | Windows x64 only. Linux needs its own build of the same version (not provided yet). |

Both hashes were checked on 2026-12-07 (the zip downloaded again by the script, the DLL identical to the prototype's).
The C API used (`rtc*`) is declared in `Interop/Rtc.cs`; the library's life (`rtcInitLogger` and `rtcCleanup`, once per
process) is in `Interop/NativeRuntime.cs`.
