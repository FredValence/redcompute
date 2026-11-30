# RedCompute Release-mode component input

RedCompute produces deterministic component bytes and an unsigned generic RedLeaf candidate for central release assembly. The candidate and signature-input bytes come from RedLeaf's authoritative `ReleaseTool` at the RedLeaf commit the build resolved; RedCompute never copies that contract or signs it. Central RedLeaf alone signs and publishes Stable/Nightly metadata.

## Output boundary

The pinned workflow `.github/workflows/release-redcompute-component.yml` builds one version-stamped, self-contained `win-x64` runtime ZIP and one strict `redcompute-component-input` version 1 descriptor. The descriptor schema is `schemas/redcompute-component-input.v1.schema.json`; objects reject unknown properties and the release tool also performs content and cross-field validation. It then invokes `candidate ingest-redcompute` twice against the two already-proved production paths and requires identical unsigned candidate and signature-input bytes. Candidate ingestion never rebuilds RedCompute.

The component input is channel-neutral. It contains no Stable/Nightly value, GitHub run ID, wall-clock build/publication time, artifact URL, candidate ID, signer input, or signature. Compatibility remains explicit: `requiresKernelApi` and `compatibleProductVersion` use RedLeaf's Phase 1 range grammar, while `providesComputeApi` is one exact SemVer. ZIP entries use the fixed DOS epoch. The generic candidate binds that tested ZIP to the fixed RedCompute producer prerelease with the safe immutable filename `redcompute-win-x64-<artifact-sha256>.zip`; Nightly and later Stable promotion reuse that candidate and those ZIP bytes.

`artifact.installPath` in the producer descriptor is the component-relative path `redcompute`. Candidate ingestion places it under the component-owned, versioned root `releases/redcompute-<version>-win-x64/redcompute`. The workflow derives that root from the component version; it accepts no suite release ID, so the exact candidate bytes remain independently reusable across channel publication and promotion.

The installed ZIP includes the self-contained RedCompute engine and .NET runtime for `win-x64`, capability JSON files, all ten provider/plugin assemblies, and the compact build-evidence JSON. There is no RedCompute web shell: the dashboard is a RedLeaf extension. An installed component needs none of Git, .NET, Node, or pnpm.

SBOM generation is not a producer input, component contract field, workflow gate, or RedLeaf promotion prerequisite. A developer may generate an SBOM manually for diagnostics, but it is deliberately outside the release candidate contract and this workflow carries no mandatory CycloneDX tool or action.

## Compact reproduction evidence

The embedded evidence contains only:

- the RedCompute repository URL, exact commit, and repository source path;
- the in-repository `RedCompute.PluginSdk` source path tied to that same repository and commit;
- the RedBamboo AppHost repository URL, the exact commit the build used (`--redbamboo-commit`, checked against the `--redbamboo` checkout's HEAD), and source path;
- the path and SHA-256 of every real `packages.lock.json` used by the locked restores and build;
- the pinned .NET SDK, self-contained .NET runtime, MSBuild, and NuGet versions; and
- the version, configuration, RID, deterministic/self-contained flags, and no-web-shell fact needed to cross-check the artifact contract.

The descriptor records the real ZIP file name, byte size, SHA-256, install path, RID, runtime shape, and compatibility/API fields. It derives the artifact hash and size from the produced bytes rather than accepting caller-supplied values.

There are no repository-tree or source-tree identities, source-to-lock mappings, aggregate lock identities, release-tool provenance chains, provider/file hashes, or every-runtime-file inventory. The provider graph remains an internal build input only: the producer checks source-declared provider identities and the exact published plugin DLL set before creating evidence, but does not serialize or upload that graph as provenance.

## Reproduction and safety

The workflow pins every GitHub Action by full commit SHA, checks out and verifies RedCompute at the called workflow's own `github.workflow_sha`, records its repository as exactly `https://github.com/RedBamboo-Interactive/redcompute`, checks out redbamboo-packages (AppHost) and RedLeaf (the ReleaseTool) at `main` once, at dispatch, and records both resolved commits in the step summary; RedCompute commits neither. It uses .NET SDK 9.0.303 and runtime 9.0.7 with roll-forward disabled, runs locked NuGet restores, runs the complete test solution with one MSBuild node, and publishes with deterministic CI properties. Compiler path mapping gives the RedCompute and AppHost roots stable virtual names, so source checkout locations do not leak into source-built DLL/PDB bytes. Both release tools are locked-restored and explicitly built once into runner-temporary locations. Dispatch values enter PowerShell only through environment variables and are validated as data before use.

The workflow produces the publish tree twice at the release boundary: deterministic archive creation is repeated and byte-compared, and the component descriptor, generic candidate, and signature input are each repeated and byte-compared. CI uploads unsigned inputs only. It has no key, sign command, signing job, registry, or server. Production signing remains fail-closed in RedLeaf.

Useful local verification commands (they do not launch or restart RedCompute):

```powershell
./release/Test-LockedRestoreModes.ps1 -ArtifactsPath artifacts/locked-restore-gate -RedBambooPackagesRoot=<exact-redbamboo-packages-checkout>
dotnet restore RedCompute.sln --locked-mode --artifacts-path artifacts/neutral -p:RedBambooPackagesRoot=<exact-redbamboo-packages-checkout>
dotnet test RedCompute.sln --configuration Release --no-restore --artifacts-path artifacts/neutral --maxcpucount:1 -p:RedBambooPackagesRoot=<exact-redbamboo-packages-checkout>
dotnet restore RedCompute.sln --locked-mode --runtime win-x64 --artifacts-path artifacts/win-x64 -p:RedBambooPackagesRoot=<exact-redbamboo-packages-checkout>
dotnet publish src/RedCompute.App/RedCompute.App.csproj --configuration Release --runtime win-x64 --self-contained true --no-restore --artifacts-path artifacts/win-x64 --output artifacts/publish -p:RedBambooPackagesRoot=<exact-redbamboo-packages-checkout>
```

The sibling AppHost project uses the consumer-owned lock at `release/locks/redbamboo-apphost/packages.lock.json`. The App project-reference restore metadata routes AppHost to that lock and declares the neutral plus `win-x64` restore graph; the lock is never copied into or generated inside the sibling checkout. The locked-restore gate compares every lock hash before and after its restore modes and verifies that the AppHost checkout did not change.

The Linux preview (`LeafTargetOs=linux`) has its own graph: each project keeps a `packages.linux.lock.json` beside its `packages.lock.json` (AppHost: `release/locks/redbamboo-apphost/packages.linux.lock.json`) with the neutral plus `linux-x64` graph, and the gate also restores `-p:LeafTargetOs=linux` and `--runtime linux-x64`. This component input and its evidence still describe only the win-x64 release, so they list only the `packages.lock.json` files.

## RedLeaf acquisition boundary

`release/redleaf-release-tool-input.v1.json` is the smallest producer-owned filename contract: the RedLeaf repository and the central artifact filename template. It commits no RedLeaf commit. The builder supplies the ReleaseTool: Release Manager builds it at the RedLeaf commit it resolved for the Nightly, and the fallback workflow at RedLeaf `main` at dispatch. That `ReleaseTool` accepts this compact descriptor without SBOM, rich provenance, or suite-release inputs and derives `compute/redcompute/<version>` itself. `release/Resolve-RedLeafReleaseToolInput.ps1` rejects a malformed input, or one that commits a `commit`, before SDK setup, dependency restore, or build.

After the build job, the isolated bridge job has only `actions: read` and `contents: write`. It retains the per-run Actions artifact, verifies exactly one ZIP against the unsigned candidate's size and SHA-256, and appends these two raw assets to the `redcompute-unsigned-candidates` prerelease:

- `<candidate-id>.candidate.json`
- `redcompute-win-x64-<artifact-sha256>.zip`

An existing asset name is reused only when a fresh download hashes to the same bytes; a collision fails and nothing is replaced. A reviewed one-component publication can therefore acquire the two direct URLs below, while the candidate already names its producer artifact URL:

```text
https://github.com/RedBamboo-Interactive/redcompute/releases/download/redcompute-unsigned-candidates/<candidate-id>.candidate.json
https://github.com/RedBamboo-Interactive/redcompute/releases/download/redcompute-unsigned-candidates/redcompute-win-x64-<artifact-sha256>.zip
```

These producer assets remain unsigned and convey no trust. Central RedLeaf alone checks the reviewed source URLs and hashes and signs metadata that continues to reference the exact RedCompute bytes. It does not copy the ZIP into a RedLeaf release. No SBOM, CycloneDX input, provenance graph, package registry, or live service is part of this boundary.

## Leaf Node

Leaf Node runs ComfyUI image workflows for a paired Leaf server. Run coding sessions on the server.

Open **Compute > Nodes > Add a node** on that server. Pick Windows x64 or Linux x64, then copy the
install and pairing commands to the other machine. Use a regular PowerShell or terminal.
Compare both key fingerprints with the ones Leaf shows, then confirm the node. Revoke it from the
Nodes page to remove its authorization and clear its local pairing when it receives the verdict.

### Using the same Windows PC for Leaf and Leaf Node

Leaf Node installs per user in `%LOCALAPPDATA%\Programs\LeafNode` and keeps its state in
`%LOCALAPPDATA%\LeafNode`. It connects out to the paired server over HTTPS and uses a local
Leaf Node control pipe. To run ComfyUI for both Leaves, give Leaf Node a separate ComfyUI
installation and Python environment with its own free loopback port. Full Leaf's ComfyUI
defaults to 8188. For example, with a separate ComfyUI folder on Windows:

```powershell
& (Get-LeafNode) runtime add comfyui --path C:\LeafNodeRuntimes\ComfyUI --venv C:\LeafNodeRuntimes\venv --port 8189 --accept-graphs-run-installed-nodes
```

Start the registered runtime and select it as the remote ComfyUI provider in the paired Leaf.
Register a runtime only if you trust the paired Leaf to submit workflows to the nodes installed
in that ComfyUI instance.

### Distribution

The RedCompute candidate recipe builds Leaf Node from the same commit and produces a Windows ZIP,
a Linux tarball, an installer per platform and `leaf-node-signed-manifest.v1.json`. The manifest
identifies the source commit and version and binds each installer and archive by SHA-256. The
archive size is also recorded. Release Manager signs the manifest with the regular release key
in rehearsal, carries the signed bytes into public publication, and checks all published downloads.

The kernel starts from its configured release feed and verifies the signed RedCompute Nightly
pointer and record. It verifies the manifest signature with the same trust store and matches
its version and source commit to the RedCompute record. The kernel offers a platform only when
both of its digests are present. The command first verifies the installer, and the installer
checks the archive digest and size before installing. Pairing is separate from installation.
