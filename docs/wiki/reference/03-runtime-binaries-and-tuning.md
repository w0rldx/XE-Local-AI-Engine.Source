# Runtime Binaries and Tuning

> Reference page for [Local Runtime & Providers](../03-local-runtime-and-providers.md) §2.

It lists GPU vendor detection, the llama.cpp binary manager and updater, runtime-acquisition status, inference profiles and the in-app source build.

### Vendor detection: probe order, the Windows adapter list and the single timeout model

`ProcessGpuVendorProbe` prefers a non-shelling driver-presence signal and shells out only when that misses; any detection failure degrades to `DetectedGpuVendor.None`, the CPU floor, and never throws. A detected vendor is kept for the process lifetime and concurrent first calls probe once; `None` is re-probed on the next call so a transient timeout never pins the CPU floor. In order:

1. **NVML driver presence, no process spawned.** The NVML runtime library — `nvml.dll` on Windows, `libnvidia-ml.so` / `libnvidia-ml.so.1` on Linux — ships with the NVIDIA *display driver*, not the CUDA toolkit, so finding it is a valid "an NVIDIA driver is installed" signal and the probe returns immediately. Its ABSENCE is not proof of the opposite: newer Windows drivers may place `nvml.dll` only under `Program Files\NVIDIA\NVSMI` rather than `System32`.
2. **`nvidia-smi`**, which is the confirmation that inconclusive absence needs.
3. **A platform adapter list** for AMD and Intel: `lspci` on Linux; on Windows a `Win32_VideoController` CIM query, with `wmic` only as a last resort.

**Why the Windows branch is not just `wmic`.** `wmic` is a deprecated Feature-on-Demand that is NOT installed by default on current Windows 11, and its absence was swallowed into "no adapter list", collapsing the vendor to `None` and selecting `GpuVariant.Cpu` — so a perfectly Vulkan-capable AMD or Intel box ran inference on the CPU at a fraction of the speed and said nothing about it. That failure was silent in both places it could have been noticed: the probe treats a missing tool as a legitimate "not detected", and the CPU-fallback alert needs a positive VRAM figure this class does not produce. The CIM query is what Microsoft's own `wmic` deprecation notice points at, and Windows PowerShell 5.1 is in-box on every Windows 11 install. It is preferred BY ABSOLUTE PATH, so a `powershell.exe` planted earlier on `PATH` cannot answer for it, with the bare name behind that for a host whose layout differs. `wmic` stays LAST rather than being deleted: it still exists where the Feature-on-Demand is installed and costs nothing where it is not, because a missing executable fails to start immediately instead of burning the per-tool timeout. The PowerShell candidates run `-NoProfile`, so a user profile script cannot slow the probe or change its output, and `-NonInteractive`, so nothing can prompt on a headless start; a cmdlet failure against a broken WMI repository leaves stdout empty, which reads as "this source has no answer" and falls through. NVIDIA never reaches this path — NVML and `nvidia-smi` answer first — so nothing here can change what an NVIDIA box selects.

**One timeout, one reaping point.** The only timeout the probe itself enforces is the per-tool cap of **8 s**, which exists because `nvidia-smi` can stall indefinitely under some Windows driver/WMI states and a CIM query against a wedged WMI repository can too; without it a hung tool would block until the caller's token fired and freeze first-run model provisioning. The caller bounds the WHOLE probe by passing a cancellation token — `FirstRunModelProvisioningService`'s own ceiling is 25 s — and there is no second, redundant wall-clock race. Worst case is one timeout, not one per candidate: only a tool that STARTS can overrun, and a host with both PowerShell and `wmic` gets its answer from the first. Every child the probe spawns is killed (whole tree) and disposed before `RunOrNullAsync` returns — on the happy path, on the per-tool overrun and on caller cancellation — so no orphan survives and the caller never has to abandon a live process.

**A variant disagreement at serve time is evidence about the CALLER's selection, never about the build.** The selector reads a per-process cached signal that is empty until the startup seed runs and that no other process can set, so a spawn beating startup — or one running while a second checkout adopts a build — asks for Vulkan while a valid CUDA source build is recorded. The record is authoritative there, so `LlamaCppBinaryManager.EnsureBinaryAsync` seeds the signal from it and serves the recorded build; every later selection then agrees. Discarding the record instead is what let the next acquisition write a prebuilt over the operator's source build, whereupon the following start's reconcile deleted the tree.

## Choose a runtime version

Open **Runtime versions** on **Models**, or open the version manager on the relevant card under **Node Settings**.
The selection applies to every cooperating XE node using the same runtime cache. Downloaded models, their routing IDs
and per-model launch settings stay in place. Keep a separate cache for any older XE host that lacks these locks.

1. Check the active, recommended and previous entries. Expand **Components and identifier** to compare targets.
   A newer stable release can still be pending qualification. Read the date and source before treating it as current.
2. Stop the model and wait for active requests to finish. For llama.cpp, eject loaded models and turn off keep-warm.
   A custom path or installed source build takes precedence. Remove the override or use the existing source controls
   before choosing a managed prebuilt.
3. Choose the exact build. Select **Use local files only** to refuse downloads for this change.
   Check the size and free space, then confirm. A selection can fail if another node starts a server or changes
   the selection. Refresh the list and review the new state before trying again.
4. Wait for verification and the **Active** badge. A successful request can mean installation has started.
   Cancel from the dialog during preparation. A failed transfer leaves the prior selection in place.
   **Stop waiting** ends the browser request. XE may already have applied the action. Refresh and check the active
   version and policy before trying again. A browser offline warning still allows requests to the local node.
5. Check the model before serving it. Both vLLM and Strata require a proof that matches the selected environment.
   Use **Roll back** on a verified predecessor to switch back. Restore a verified baseline before downgrading XE.
   Never roll back revocations by copying an old state file over the current policy.

For llama.cpp, check GitHub from the dialog or use the existing exact-build updater. The stable pointer resolves to
a concrete build. The variant pin and the exact tag are independent. An old cached tree without a verified receipt
needs a checked installation before XE offers it as a verified offline rollback target. Retained builds include the
required companion libraries. Changing or removing a managed version does not delete GGUF weights.

For vLLM, the list reads local catalog information. **Import signed catalog** is available only in a host with
a pinned verifier. The shipping host currently has no production key. A catalog import can revoke a running
installation and stop a stream. It never downloads packages. The [runtime reference](03-satellite-and-cloud-providers.md#managed-vllm-runtime)
covers repair, signed environments and rollback.

Strata uses the same signed offline catalog policy. Its built-in profile pins a release of Control, its own
interpreter, and two CUDA executables. The release label and component versions can differ. The install action
downloads the exact official archives, checks their size and SHA-256, verifies the extracted trees and activates
the whole set. A newer stable release can appear as pending qualification. It cannot replace the active set.
Without a release key the node uses only the built-in profile. Catalog import never fetches a package.

### Runtime version API

Use the Operator policy for these routes under `/api/local/v1/runtimes/{runtimeId}/versions`.
Read `hasVersions` from `GET runtimes` before offering them. Treat each choice ID as opaque.

| Method and suffix | Request | Outcome |
| --- | --- | --- |
| `GET` | No body | Read the local inventory, generation, choices, previous selection, recommendation and known stable release |
| `POST /import` | `document` contains the signed JSON file as a string, up to 2 MiB | Verify and persist policy locally, then return the inventory. No package install |
| `POST /select` | `versionId`, `expectedGeneration` and optional `allowDownload` (default `false`) | Select or start preparing the target and return the inventory |

A 200 response can precede activation. Observe `GET runtimes` for progress and terminal errors, then read the
inventory again. For rollback, select `previousId` against the latest generation. The server checks its eligibility
again. A missing runtime returns 404. Unsupported, stale, busy or refused actions return 409 with the existing
problem outcome. Refresh on a generation conflict. Never silently retry a local-only choice with downloads enabled.

### Validate a runtime version change

Run `VllmRuntimeLiveInstallTests` against disposable directories. Its bundled install and removal test uses
`XE_VLLM_LIVE_ROOT` and deletes the test runtime tree. Keep that path separate from your serving cache.
The [offline profile test](../../../tools/vllm/README.md#exercise-a-signed-profile-offline) uses
`XE_VLLM_PROFILE_LIVE_ROOT` with an empty and a prepared cache. Both controls are opt-in.

Exercise the previous and candidate versions one at a time. Record actual process identity, progress,
generation, model proof, usage, output and GPU activity. Test selection with a live lease, cancellation, a
failed install, offline rollback and a cold restart. Keep the model owner and manifest unchanged. Check
the signed catalog on an isolated verifier host and check refusal on a host without a pinned public key.

## Managed Strata runtime

Strata is an optional engine for two specific mixture-of-experts GGUFs. It can reduce the time to read a long Qwen4 prompt at the cost of a cold load, prepared files and exclusive GPU use. It does not change the default runtime or move any existing conversations.

1. In **Node Settings → Runtimes**, check the hardware status and install Strata. The supported target is Linux x64 with AVX2, bubblewrap, private namespaces and one 32 GB NVIDIA GPU with compute capability 12.0 and a CUDA 13 driver. The node also checks the Linux devices or WSL GPU interface. Windows is unavailable.
2. In **Models**, choose **Prepare for Strata** on a matching local Qwen3.6 or merged Qwen4 35B A3B UD-Q4_K_M file. Check the original digest and disk allowance. If another node already prepared that input, choose **Reuse prepared files**.
3. **Verify** runs a real load and inference check. After it passes, select the Strata entry in chat, an agent or Direct inference. Changing context in **Launch options** clears the previous result. Verify again when the configuration changes.
4. Use **Stop** on the runtime card to release an idle generation. Let active turns finish first. Removing the runtime preserves the model files. Deleting the Strata entry unregisters the model on this node and removes prepared files when no registration remains. Deleting the last source GGUF also requires confirmation of its linked preparation.

### Inputs and disk space

`StrataRecipe` checks the exact byte length and SHA-256 of each installed chat GGUF. A similar name, a shard or a
different quantization cannot establish compatibility. The original stays in the GGUF store. The preparation
runs in a private namespace without GPU access. XE checks disk and available RAM before work and verifies the
complete derived tree before publishing the shared manifest. These figures are admission requirements.

| Input | Prepared files | Free disk for preparation | Available RAM for preparation | Supported context in tokens |
| --- | ---: | ---: | ---: | --- |
| Qwen3.6 35B A3B UD-Q4_K_M | 9,843,846 bytes | 2 GiB | 4 GiB | 4,096 / 16,384 / 32,768 |
| Merged Qwen4 35B A3B UD-Q4_K_M | 23,890,270,764 bytes | 54 GiB | 8 GiB | Same plus 65,536 / 131,072 |

Both default to 16,384. A large context still has to fit in memory. The configured message and transport
limits apply independently to a single prompt. Qwen3.6 uses the original weights and a derived tokenizer.
Qwen4 uses the original for the PLE tensors together with a generated trunk, expert pack and profile. Large
preparations benefit from fast local storage. Cancelling leaves a retryable record.

`StrataModelFiles` keeps publications in `.strata` under the model store, keyed by source hash, expected output
hash and recipe ABI. It keeps registration, options and verification under `strata-models` in the node data
directory. Each consumer registers separately. The shared writer lock excludes active readers during preparation
and deletion. Source deletion records the affected slot in the existing deletion journal. A surviving source
alias keeps the prepared files. Commit precedes reclamation. Unknown directories are reported separately.

### Model API

Read `localPreparations` from `GET runtimes/models`. Display the matching source, digest, derived bytes and
required free space before asking for confirmation. To accept an offer, send `runtimeId`, `sourceArtifactKey`,
`manifestDigest` and the offered `derivedBytes` as `confirmedDerivedBytes` to `POST runtimes/models`.
A changed source, preparation or runtime can invalidate the offer. Refresh it and ask again.
Use `POST runtimes/models/cancel` to interrupt preparation and `POST runtimes/models/verify` to test a prepared model.

When a deletion affects a preparation, show the current registration count and reclaimable bytes. After the
operator confirms, pass its `removalConfirmation` as the `confirmedPreparation` query parameter to
`DELETE models/{modelName}`. Use the routing ID for the entry the operator selected. Removing the Strata entry
keeps the original. Deleting the original can invalidate other nodes' registrations.

### Execution and recovery

- `StrataCoordinator` acquires the selected verified installation and the checked GGUF snapshot. Verification binds
  the runtime, GPU and driver, source identity, recipe, registration, prepared slot and context. Each new server must
  demonstrate the expected model, correct text completion, NVIDIA allocation and GPU activity before accepting a turn.
- The GPU work gate, idle broker, llama.cpp mutation lease, speech and image activity holds prevent a competing
  XE allocation. An unrelated application can still consume VRAM. Admission checks 10,500 MiB available RAM and
  27,392 MiB free VRAM for Qwen3.6 or 25,088 MiB for Qwen4. The running guard also checks host memory.
- Use `rt:strata/<artifact key>`. Streaming text, tool calls, a thinking switch and direct generation with usage
  are available. XE retains its tool approval policy. The adapter does not offer a reasoning token budget, vision,
  embeddings, log probabilities, prompt tokenization or server timings. The proxy and llama.cpp fit profiles
  keep their existing routes.
- A server can yield when idle and expires after 15 idle minutes. If exit is unconfirmed, XE retains the resources.
  Check the runtime card and retry **Stop**. A restart checks this node's process receipts before cleaning up its
  private sockets. See [process isolation](../12-security-and-privacy.md) and
  [version management](#runtime-version-api).

## Binary manager + dynamic updater

`ILlamaCppBinaryManager` → `LlamaCppBinaryManager` (a partial class split across `LlamaCppBinaryManager.cs`, `.Override.cs`, `.ManagedCuda.cs`) resolves the `llama-server` executable for the selected `GpuVariant`. **Three acquisition sources exist**, checked in this order by `EnsureBinaryAsync` (`LlamaCppBinaryManager.cs`):

| # | Source | When it wins | Verification |
|---|---|---|---|
| 1 | **Operator BYO override** | `LlamaServerRuntimeOverrideOptions.IsActive` — i.e. `XE_LLAMACPP_SERVER_PATH` is set in the process environment | Path/perms/exec/ownership + smoke test + GPU-device check at acquisition; **no** SHA256 pin (there is no publisher digest for a local binary) |
| 2 | **Adopted source build** | `installed-runtime.json` carries a non-empty `SourceBuildPath` | Full path-chain perms walk + recompare of the SHA256 recorded at adoption, **on every serve** |
| 3 | **Verified prebuilt asset** | neither of the above | SHA256 verified against the pin table or the publisher digest before extraction |

Sources 1 and 2 short-circuit acquisition completely — no download, no cache write, no `installed-runtime.json` mutation. Both are constrained by a **no-silent-CPU invariant**: a configured-but-broken override, or a recorded source build that is missing/invalid/variant-mismatched, throws a sanitized failure (`ManagedSourceBuildUnavailableMessage`) rather than falling through to a CPU binary that would then be launched with GPU placement flags. For a recorded-but-invalid source build the record and the cached signal are cleared first, so the node self-heals to the normal path on the next serve.

**The BYO override** (`Options/LlamaServerRuntimeOverrideOptions.cs`) is built **only** from process environment variables — `XE_LLAMACPP_SERVER_PATH` (absolute path) and `XE_LLAMACPP_VARIANT` (`cpu`/`cuda`/`vulkan`, default `cuda`) — via `FromEnvironment()`. It is never bound from `IConfiguration`, the node-settings store, or any request DTO: a lower-trust write to that path would be arbitrary-binary execution at app privilege, and skipping the SHA256 pin is sound *only* under that containment. A set-but-unparseable variant fails fast at startup. The binary is served as the override's **own** declared variant, never the caller-passed one. The runtime-status response (`GET model-fit/llamacpp/runtime`) carries that variant as `overrideVariant` (never the path) so the Node Settings runtime card can say the override, not the installed build, is serving.

**The operator variant pin.** `AcquireBinaryAsync` (the explicit operator install) records the variant it served with `OperatorSelected` true: it flips the flag on a record that already names that tag and variant, or writes a pinned-floor record, and seeds `ICudaManagedBuildSignal` so the selector answers the pin at once; `CudaBuildStartupService.RecordedPinnedVariant` seeds it again after a restart. The seed keys off the flag alone, not the binary's presence: a pinned binary that went missing is re-acquired by the next serve, and that re-acquire keeps the pin, because an implicit `EnsureBinaryAsync` never rewrites a pinned record. `InstallTagAsync` pins when the caller named a variant and otherwise keeps the previous record's flag. One case pins this process only: an explicit acquire that lands on a non-floor tag whose record names another variant has no truthful asset or digest to record, so only the signal carries the pin until restart. `ClearVariantPinAsync` (behind `POST model-fit/llamacpp/variant/automatic`) rewrites a flagged record with the flag false and clears the signal, which also drops a process-only pin, and is a no-op for a source-build record.

**Exact selection.** An explicit version takes precedence over automatic tag selection, even below the bundled
floor. XE rejects a damaged or mismatched selection instead of silently substituting a different build.
The installed record keeps a generation, previous ID and per-build receipts. A corrupt inventory blocks writes.
Version selection preserves an automatic variant unless you explicitly change it. Other cooperating nodes check
the stored variant again before choosing a server. A stable GitHub release can identify a nightly build. XE
requires the checked pointer and the matching commit before listing that target.

**Automatic tag resolution** for the prebuilt path (`ResolveActiveTagAsync`, `LlamaCppBinaryManager.cs`). A recorded installed tag that is not older than the pin and whose variant directory still holds a server binary wins outright, online or not, so a newer runtime the user installed is never replaced by the pin, while one older than the pin (the minimum tested version) keeps the live → installed → floor order; the live catalog only chooses a tag to acquire when nothing valid is installed, and the BYO override and a recorded source build keep their precedence above all three:

1. **Live** — `GitHubLlamaCppReleaseCatalog` (`ILlamaCppReleaseCatalog`) queries the `ggml-org/llama.cpp` GitHub Releases API for the recommended tag. Best-effort: any network failure (DNS/connect/timeout/rate-limit) is treated as "offline" and falls through; acquisition never depends on the network.
2. **Installed** — `IInstalledRuntimeStore` / `InstalledRuntimeStore` reads `installed-runtime.json` (the tag actually on disk, written only after a verified, smoke-tested install). Atomic temp-file write, owner-only `0600` on non-Windows, tolerant deserialize (corrupt → null). `InstalledRuntimeState` (`Contracts/IInstalledRuntimeStore.cs`) is `(Tag, Asset, Sha256, Variant, InstalledAtUtc)` plus six **optional trailing** source-provenance fields — `SourceBuildPath`, `SourceRepository`, `SourceCommit`, `SourceRevisionMode`, `SourceRequestedCommit`, `SourceSelection`. They are optional positionals precisely so an older file deserializes with nulls and needs no migration step. **`SourceBuildPath` presence is the single signal that the record describes a source build**; readers must key off it (or the wire `isSourceBuild` flag) and never parse the sentinel `Asset` value `(source-build:cuda)`.
3. **Pinned floor** — `LlamaCppReleasePins` (`LlamaCppReleasePins.PinnedTag`; **read the constant, do not trust a tag quoted in prose** — this page has already gone stale against it once). The pin table keys `(OS, arch, GpuVariant)` → `(AssetName, Sha256, ServerRelativePath)`; SHA256 digests come from the GitHub release-assets `digest` field (llama.cpp publishes no `.sha256` sidecars). The offline last-resort and the asset-name template source. The same file also pins `PinnedSourceCommitSha` — the exact upstream commit `PinnedTag` resolves to — which is what the source build verifies its clone against; **re-pin both together**, along with `StoredNodeSettings.DefaultRecommendedLlamaCppTag`, which is an independent literal in a layer that may not reference this one and is the value the UI shows as "Recommended".

Prebuilt acquisition: resolve tag → resolve pin → reuse cached binary if present → else download, **verify SHA256**, extract under `{cacheRoot}/llama.cpp/{tag}/{variantSlug}`. A **GPU** variant must resolve a genuine `(os, arch, variant)` row via `ResolveExactOrNull`; plain `Resolve()` would substitute the CPU floor, and serving a CPU archive as a GPU `LlamaBinary` would make the supervisor emit GPU placement flags against a CPU build. A missing GPU prebuilt therefore **throws** the sanitized "no prebuilt for this OS and CPU architecture" — only the CPU variant uses `Resolve` (its exact pin *is* the floor). Windows CUDA additionally pairs a `cudart-…` companion archive (`EnsureCudartRuntimeAsync`) into the extraction staging dir, and only the complete tree is moved to the variant dir (`StagedDirectoryPublish.PublishAsync`, shared with whisper.cpp and stable-diffusion.cpp, which retries each rename a few times because a virus scanner or indexer can briefly hold the freshly extracted files on Windows); a CUDA build without it silently degrades to CPU-only, so a cudart failure discards the staging dir and throws, and a half-CUDA dir is never visible to a resolve.

**The Offline profile does not download a runtime implicitly.** `EnsureBinaryAsync` asks `ILlamaCppImplicitAcquisitionPolicy` before it would download a runtime that is not on disk; the node's `OfflineProfileLlamaCppAcquisitionPolicy` refuses under the `offline` external-access profile, and the launch fails with `LlamaRuntimeNotInstalledException`, whose reason the chat bubble shows. A bring-your-own override, a recorded source build and a cached runtime are served as before. The explicit operator installs (the ensure endpoint and the runtime acquisition start) call `AcquireBinaryAsync`, which skips the policy, and installing a tag or building from source never consults it. When a llama.cpp turn runs while the device audit reports a CPU fallback, the turn carries a `CpuFallback` notice with the audit's reason and remediation. A refused launch still serves a runtime already on disk, the installed tag first, then the pinned floor, and does not ask the live release catalog, so a pin bump never strands an Offline node and an Offline launch makes no request. The refusal is not retried by the supervisor. `GetImplicitAcquisitionRefusalAsync` answers the same question without a launch, for a caller with work to spend first: a Model Lab steering start asks it and refuses with no job and no row. The policy reads the stored `offline` label, and the node-settings save derives that label from the three automatic switches: all three off is `offline`, whichever way the operator got there.

### The read-only installed-binary query

**Read-only lookup** makes no network requests and creates no directories. It reads `installed-runtime.json` without
writing it. A stale source record reads as unresolved until the next ensure. Legacy prebuilt installations still use
file and directory probes. For an installation with a receipt, XE checks the entire bundle identity during resolution
and again when it takes the use lease. Linux includes the kernel change time in the file identity. Other systems
require a full hash on first use in a process. A change to metadata triggers another full check. XE can remember
that result for later probes without writing the selection. Explicit switches always hash the complete local bundle.

A Windows CUDA installation needs `cudart64_*.dll`, `cublas64_*.dll` and `cublasLt64_*.dll`
(`LlamaCppBinaryManager.CudaCompanionFamilies`). An incomplete set reads as missing so the device probe cannot
cache a false CPU result against an unchanged executable. Automatic acquisition can repair the pinned tag.
`TryRepairCudaCompanionSetAsync` verifies the companion in temporary storage before changing any installed file.
It keeps files of the verified length and publishes missing or different-length files by a temporary copy and rename,
with cudart last. This avoids renaming a directory Windows may have open. A failed transfer preserves the original
directory. A failed publish may leave some complete replacements. Check the acquisition error and close programs
using the files before retrying.

Legacy installations without receipts can still serve without CUDA after an unsuccessful repair. A build with a
receipt must match its recorded bytes before use. If repair fails, the external access policy blocks it, or a
different tag needs its own companion, reinstall that exact build from **Runtime versions**. An explicit selection
never silently falls back to another build.

**It is not process-free.** When an operator bring-your-own override is configured, the override is validated exactly as an ensure validates it, which spawns the binary twice under bounded, tree-killed timeouts: a `--version` smoke test and, for a GPU variant, a `--list-devices` GPU-presence check. A configured-but-broken override still THROWS rather than reporting "nothing installed" — that refusal is the operator-actionable answer, not a glitch, and the probe surfaces it as the undetermined-backend reason.

**It deliberately skips the live-catalog tier** of the 3-tier resolve, that tier being a network call which can only choose a tag to ACQUIRE and cannot make a binary appear on disk. So it reports what is installed NOW, which may lag the tag a later explicit `EnsureBinaryAsync` would resolve and acquire.

**First-run acquisition visibility.** `FirstRunModelProvisioningService` publishes `DetectingGpu` before its hardware
probe; `LlamaCppBinaryManager` then publishes `Downloading → Verifying → Extracting → Completed | Failed` through
`IRuntimeAcquisitionStatusRegistry` only when real cache-miss/install work occurs. Cache hits and operator/source
overrides stay silent. The registry owns one monotonic, sanitized snapshot and throttles
byte-progress pushes through `RuntimeAcquisitionEventPublisher` / `RuntimeAcquisitionHub`; the read-only
`GetRuntimeAcquisitionStatusEndpoint` provides the late-join hydrate because acquisition can begin before the browser
authenticates. React's `useRuntimeAcquisitionHub` merges hydrate and hub push by `sequence` and refetches after a
reconnect; the app-wide operations feed shows it as a Home Activity row (multi-archive step progress for Windows CUDA,
retry only after a sanitized failure) and in the header indicator on every page. The hub
is one of the unconditional local hubs in the `MapHub` block of `Client/Program.cs` (see
[01-architecture-overview.md](../01-architecture-overview.md#the-local-surface-browser--node) for the full list);
route and DTO details are in
[API & Hubs](../09-api-and-hubs.md), and the UI placement is in [React Client](../10-react-client.md).

### The acquisition throttle rule

`RuntimeAcquisitionStatusRegistry` keeps one sequenced snapshot behind a lock and broadcasts through `IRuntimeAcquisitionEventPublisher`. It throttles ONLY repeated byte updates within the same `(Phase, StepIndex)` pair; any phase change, any step change and every terminal status pushes immediately. It is deliberately not a port of `GgufDownloadCoordinator.SetStatus`, which bypasses the throttle for the initial and terminal pushes alone — sufficient there, because a GGUF download has exactly one non-terminal phase. This lifecycle has several (Downloading → Verifying → Extracting), so porting that rule literally would swallow every transition landing inside the throttle interval after a byte update, and connected clients would sit on `Downloading` until completion: the precise staleness this channel exists to remove. Throttling the byte case is still mandatory, because the download loop uses an 81 920-byte buffer, so an unthrottled callback fires roughly every 80 KB and would flood the socket.

`Report` is called from the download byte loop and from the startup path, so it never blocks: the publish is fire-and-forget with its failure swallowed to a debug log, exactly as `GgufDownloadCoordinator.BroadcastStatus` does, and the hydrate endpoint stays authoritative either way.

`InstallTagAsync` (the operator updater path) gates the live asset name against a strict allow-list (no path/URL metacharacters) since it is interpolated into a temp path and download URL, verifies the 64-hex digest, and enforces a disk-space guard. It **refuses outright** while a source build is recorded ("Remove the installed source-built llama.cpp runtime before installing a prebuilt runtime") — prebuilt install and source build are mutually exclusive, serialized by the manager's `_sourceMutationGate`. `ILlamaCppUpdateState` / `LlamaCppUpdateState` is the shared "is a newer runtime available?" snapshot, written by the startup check and surfaced by a read-only runtime-status endpoint — decoupled from any app-package update channel.

> Pin note, documented in `LlamaCppReleasePins`: the table carries the Linux x64 CUDA asset (CUDA 12.8, NVIDIA driver 525 series or newer) with its tag-prefixed cudart companion, so a Linux x64 NVIDIA node selects it by default. Linux arm64 keeps Vulkan with no CUDA pin. There is no automatic fallback to Vulkan when the CUDA runtime enumerates no device: the device audit reports the CPU fallback and its remediation. The BYO override and §2.6 remain the alternatives.

## 2.5 Inference profiles / per-machine tuning

**The resolver seam.** `IInferenceProfileResolver` (`Providers.LlamaServer/Contracts/IInferenceProfileResolver.cs`) is the dependency-inversion boundary the supervisor calls on the cold-spawn path. It is **defined in `Providers.LlamaServer`** so the supervisor never depends on `Client.Application` (the one-way `Application → Providers` arrow is preserved). Two implementations:

- **`DefaultInferenceProfileResolver`** (ships in the provider, `internal`) always returns `ResolvedLaunchArguments.Explore()` — a node with no profile store self-satisfies and launches under llama.cpp auto-fit. Registered with `TryAddSingleton`.
- **`InferenceProfileResolver`** (`Client.Application/Services/Inference/Implementation/InferenceProfileResolver.cs`) is the real DB-backed resolver, registered **last** so it wins. It keys a lookup by `(machineKey, model, role, backend)`, then: an **Explored** or non-stale **Frozen** profile replays its persisted args; a Frozen profile is first re-checked through `IInferenceInvalidationEvaluator.EvaluateAsync`: a lasting drift (build, launch policy, hardware, placement) demotes it to **Stale** (→ explore), while free-VRAM pressure, or a GPU row's timed-out `nvidia-smi` probe, explores that one launch and leaves it Frozen ([07-model-fit.md](../07-model-fit.md), "Frozen replay"); CPU spawns and any missing/Stale/corrupt row fall back to explore. This path **never throws** — a bad persisted arg combo degrades to auto-fit rather than escaping the supervisor's spawn. `IInferenceProfileStore` is scoped, so the singleton resolver opens a fresh DI scope per call.

**Machine key.** `IMachineKeyProvider` → `MachineKeyProvider` (`Services/Inference/Implementation/MachineKeyProvider.cs`) reads/mints a per-machine GUID (`"N"` format) persisted in node settings (generate-once is gated so two concurrent first-callers can't mint two keys). Profiles are keyed to this machine key and are **local-only** — the key is never emitted in telemetry, aggregates, logs, or the transport view (`InferenceProfileView` deliberately omits it). This is what lets a profile re-explore when the machine or build changes, and auto-fit under free-VRAM pressure, rather than blindly replaying stale args.

**Process VRAM-budget probe.** `IProcessVramBudgetProbe` → `LlamaListDevicesProcessVramBudgetProbe` (`Providers.LlamaServer/Implementation/LlamaListDevicesProcessVramBudgetProbe.cs`) runs a short-lived `llama-server --list-devices` (30 s cap, tree-killed on overrun), parses the per-device `"<total> MiB, <free> MiB free"` column and returns the **largest free** figure in bytes. It is vendor-agnostic — it reads llama.cpp's own device report (CUDA / Vulkan / SYCL), never `nvidia-smi`, so one code path serves every GPU backend. **Degrade, never throw:** a CPU/unknown/blank backend (no process is even spawned), an empty device list, a timeout, or any failure degrades to `null` ("unknown"). A `TryAddSingleton` floor (`UnknownProcessVramBudgetProbe`) reports "unknown" wherever the real probe is not registered.

> **The rename is the documentation.** This is *not* system-wide free VRAM. On WDDM (Windows and WSL2) `--list-devices` is built on `cudaMemGetInfo`, which reports the **calling process's residency budget** and can ignore VRAM held by games or other model processes — a measured divergence of **492 MiB versus 29697 MiB** against `nvidia-smi` while another process held memory. So the two readers legitimately disagree, and the split is deliberate: consumers needing *global* admission or invalidation semantics read `HardwareProfile.AvailableVramBytes` (→ `nvidia-smi`, §3) instead. `InferenceInvalidationEvaluator` does exactly that — **profile invalidation no longer uses this figure at all**. What it does feed is the GGUF variant recommender ([07-model-fit.md](../07-model-fit.md)), `InferenceProfileService`, `InferenceBenchmarkHarness`, and `ProcessContextAllocationResolver`.

**Device audit (AUD4-03).** A sibling probe, `ILlamaDeviceInventoryProbe` → `LlamaDeviceInventoryProbe`, runs the same `--list-devices` (via the shared `LlamaListDevicesProcessRunner`) but returns the **structured device list** `{variant, devices[], probeSucceeded, runtimeMissing}` cached per binary (path+mtime). **It never ACQUIRES a runtime.** It resolves an already-available binary through `ILlamaCppBinaryManager.FindInstalledBinaryAsync` — the read-only resolve (operator override → recorded source build → extracted prebuilt on disk; no network, no directory creation, no `installed-runtime.json` write) — and when none is resolvable it answers `runtimeMissing` ("unknown"), because the SPA's app shell fires `GET model-fit/hardware-profile` on every authenticated page and a read-only diagnostic must not download hundreds of megabytes on any external-access profile. Acquisition stays with the explicit paths: the `POST model-fit/llamacpp/version` ensure (Node Settings install/switch and the retry on a failed acquisition's Home Activity row), a chat / benchmark / training spawn, and first-run provisioning on the Recommended profile. Neither indeterminate answer is cached at the probe or memoized by the audit, so the first audit after an install sees the new runtime without a forced refresh. The Application-layer `IRuntimeDeviceAudit` → `RuntimeDeviceAuditService` composes it with the hardware profile + the selected variant into `RuntimeDeviceAuditState {inferenceBackend, gpuExpected, cpuFallback, reason, remediation}`: a GPU box whose selected runtime enumerates **zero** devices (or a CPU variant on a GPU box) is a **silent CPU fallback** — the audited WSL2-Vulkan-no-ICD case. An indeterminate probe is "unknown", never a false alarm. `GetEffectiveProfileAsync` degrades the profile to CPU-mode on fallback so the advisor ([07-model-fit.md](../07-model-fit.md)) and `CapacityService` size against RAM; the `GET model-fit/hardware-profile` endpoint returns the raw profile PLUS this audit block; a `device_fallback` metric + a Warning fire once per binary. The node's `ICudaDeviceProbe`, `RuntimeAuditCudaDeviceProbe` (`Client.Application`, `Services/Capacity`, registered ahead of the whisper and sd-server providers' `TryAdd` default), reads this audit through `IRuntimeDeviceAudit.PeekCached` — the memoized determinate state only, never a probe, because the backend selectors call it synchronously on the spawn path. When the CUDA variant ran with a GPU expected and fell back to CPU (zero enumerated devices) it answers "no CUDA device", with one Warning per process, so the transcription and image runtimes skip their CUDA builds; otherwise it defers to `DefaultCudaDeviceProbe`, which only checks that `nvcuda.dll` exists. With no audit cached yet the default answer stands, so the first CUDA daemon on such a box can still die ([Audio Transcription](../24-audio-transcription.md#the-runtime-in-brief)).

**GPU-load admission (AUD4-06).** `IGpuModelLoadAdmission` (Abstractions interface + `NoOp` floor; real `GpuModelLoadAdmission` in Application, one singleton) is a process-wide `SemaphoreSlim(1,1)` that serializes the **spawn-through-readiness** window of GPU-backed loads across BOTH this supervisor and the image supervisor ([14-image-generation.md](../14-image-generation.md)), so two `--fit` loads never race the same free-VRAM read. It is acquired inside `SpawnCoreAsync` after variant selection, **GPU variants only** (CPU bypasses; reuse never touches it), released on ready/failure via `using`, and the acquire runs under the detached-spawn token so a cancelled caller never holds it. A bounded max-wait surfaces a typed `GpuModelLoadAdmissionTimeoutException` (non-retryable) rather than hanging. Lock ordering: the capacity ledger decision gate is released before the load gate is acquired (they never nest). The ticket ends at readiness or failure, never at the end of a benchmark: `RunExclusiveProfilingAsync` / `RunExclusiveBenchmarkAsync` may hold the per-key ensure gate across their body, never the GPU-load gate.

**MoE detection.** `IGgufMetadataReader` surfaces `IsMoe` / `ExpertCount` from the GGUF header (a positive declared expert count ⇒ MoE), carried onto the persisted profile so the operator orchestrator and UI can reason about expert placement (`-ot` override-tensor) for mixture-of-experts models.

**The operator orchestrator.** `IInferenceProfileService` → `InferenceProfileService` (`Services/Inference/Implementation/InferenceProfileService.cs`, **scoped**) is the explore → benchmark → freeze lifecycle, exposed over the `model-fit/profiles/*` endpoints (see [07-model-fit.md](../07-model-fit.md#inference-optimizer-operator-surface) and [09-api-and-hubs.md](../09-api-and-hubs.md)):

- **`ExploreAsync`** spawns one auto-fit `llama-server` (via the supervisor's exclusive profiling path `RunExclusiveProfilingAsync`), parses the fitted args from the captured `llama-fit-params` output through `IFittedArgsParser.TryParseFittedArgs` (the startup banner only proves full offload for an `-ngl -1` answer). A GPU explore with no complete replayable draft fails and saves no profile; only a CPU explore, where `llama-fit-params` does not run, falls back to the GGUF native context. Managed source builds therefore keep `llama-fit-params` beside `llama-server`. A successful explore upserts the single **Explored** profile for the key. Only node-local GGUF models are eligible — a cloud or missing model is rejected without spawning.
- **`BenchmarkAsync`** replays the drafted profile under a metrics-enabled spawn, runs the fixed golden transcript, and persists a benchmark snapshot + metric row (marked Succeeded/Failed). It does **not** freeze.
- **`FreezeAsync`** promotes an Explored profile to **Frozen** — **gated on a most-recent successful benchmark** (returns a failed result, never throws, when no justifying benchmark exists).
- **`InvalidateAsync`** is the operator-triggered manual demotion to **Stale** (forces a re-explore on the next spawn).

The persisted store + benchmark metrics are migration `20260626234754_AddInferenceProfilesAndBenchmarkMetrics` ([08-data-and-persistence.md](../08-data-and-persistence.md)).

## 2.6 In-app source builds (Linux)

The pinned Linux x64 CUDA prebuilt is the default; for a custom fork or a specific commit the node can **compile `llama-server` from source in-app** and adopt the result as a managed runtime. This is a real, tested subsystem — not a plan — and the code lives in `Providers.LlamaServer/Implementation/` (`LlamaCppSourceBuildService.cs`, `LlamaCppSourceBuildActivity.cs`, `LlamaCppSourceBuildPrerequisiteProbe.cs`, `CudaBuildStartupService.cs`, `CudaManagedBuildSignal.cs`, `LlamaCppBinaryManager.ManagedCuda.cs`), with the operator surface at `LocalApiRoutes.ModelFit.SourceBuild*` and `LlamaCppSourceBuildHub` ([09-api-and-hubs.md](../09-api-and-hubs.md)).

**Prebuilt download remains the default and only automatic path.** A source build never happens implicitly: it is always an explicit, Operator-gated POST. Once a build is adopted it becomes authoritative (§ binary manager, source 2) over the prebuilt until it is explicitly removed.

**One contract.** `ILlamaCppSourceBuildService` is the whole surface — `StartAsync` / `GetStatus` / `Cancel` / `RecoverAsync` / `ShutdownAsync`. A build record without provenance fields (a `source-cuda/{tag}` path) is not special-cased at startup: reconciliation treats it like any record that does not name the managed `active` tree and leaves it as it is. **The one llama.cpp build surface in the SPA** is `SourceBuildCard.tsx` (`features/node-settings/`), which calls the generalized `sourceBuild*` operations exclusively — `CudaBuildLogView.tsx`, despite its name, is a generic phase/log renderer that card and the image runtime's `ImageRuntimeSourceBuildCard.tsx` both reuse.

**The endpoints' door onto the provider (endpoint-dependency rule).** `XE-Local-AI-Engine.Client.Application/Services/ModelFit/LlamaCppRuntimeOrchestrationService.cs` is a pass-through over `IInstalledRuntimeStore`, `ILlamaCppBinaryManager`, `ILlamaCppSourceBuildActivity`, `ILlamaCppSourceBuildPrerequisiteProbe`, `ILlamaCppSourceBuildService`, `ILlamaCppUpdateState` and `ILlamaServerProcessSupervisor`; the source-build, eject and running-models endpoints inject it, never the provider contracts. It also owns the shared remove gate the remove endpoint delegates to (`TryRemoveAsync` — eject-first, with the build-active check repeated under the runtime mutation lease).

Two members sit on that door for a reason unrelated to the endpoints. The supervisor's ensure-running, inference-lease and external-attachment reads (`IsExternallyAttached`) are there because `Services/Proxy/LocalModelProxyForwarder` needs all three and stays in the host — it owns the `HttpContext` an application service may not — and it is the only caller of them. The first-run provisioning trio (GPU-variant probe, binary ensure, acquisition-status report) is there because `Services/ModelFit/Implementation/FirstRunModelProvisioningService` needs all three and took them through the door while it lived in the host. It now lives in `Client.Application`, since the desktop-launch decision it gates on arrives as the host-registered `NodeLaunchContext` rather than from process args. As an application service it could take the three contracts directly, so for it the door is merely kept, not needed; it is still the only caller of those three.

**What is deliberately off that surface**, because nothing in the host asks for it — each stays on the contract that owns it:

- `ILlamaCppBinaryManager.InstallTagAsync` and the adopt verbs (`AdoptCudaSourceBuildAsync`, `AdoptSourceBuildAsync`).
- `ILlamaCppSourceBuildService.RecoverAsync` and `ShutdownAsync` (host-start recovery and the shutdown drain).
- `ILlamaCppBinaryManager.RemoveSourceBuildAsync` is not a pass-through either: it is reachable only as the delegate the shared remove gate runs under the runtime mutation lease, never as a verb a caller can invoke directly.
- `IInstalledRuntimeStore.AcquireAsync`, `WriteAsync` and `DeleteAsync` — only `ReadAsync` is re-exposed.
- `ILlamaCppUpdateState.Store` — only the `Current` snapshot is re-exposed.
- `ILlamaCppSourceBuildActivity.TryReserve` and `TryRelease` — only `ActiveBuildId` is read, inside the remove gate.
- The supervisor's eviction (`EvictAsync` / `EvictAllRolesAsync`), profiling (`RunExclusiveProfilingAsync`) and benchmark (`RunExclusiveBenchmarkAsync`) surface, plus `AcquireRuntimeMutationLeaseOrNullAsync` and `IsKeepWarmSuppressed`, which the remove gate uses internally. `EjectAsync` is the one lifecycle verb that IS re-exposed.

**Request model** (`Contracts/ILlamaCppSourceBuildService.cs`, `LlamaCppSourceBuildRequestValidation.cs`):

- `Backend` ∈ `{Cpu, Vulkan, Cuda}` → `GpuVariant`.
- `Source` ∈ `{Official, Custom}`. **Official** means the server-selected `https://github.com/ggml-org/llama.cpp` at the engine-pinned revision (`RevisionMode = EnginePinned`, resolved commit = `LlamaCppReleasePins.PinnedSourceCommitSha`); a client-supplied repository or commit is rejected. **Custom** requires `AcknowledgeCustomSourceRisk = true` (the repository's code executes with the app user's privileges), a canonical public GitHub HTTPS URL (scheme/host/default-port/no userinfo/query/fragment, exactly `owner/repo`), and an optional full 40-hex commit SHA.
- `Normalize` is **idempotent by contract**, and that contract is load-bearing: it runs both at the FluentValidation edge and again inside `StartAsync`. When the endpoint *also* pre-normalized, the first pass wrote the canonical official repository and the strict "the official repository is selected by the server" rule then rejected its own output — every official-source build answered `409 {"reason":"prerequisites"}` while custom-source builds worked (fixed in `2cab52ec`; the endpoint's redundant pass was dropped and `Normalize` now admits the canonical value it selects itself).

**Start is a serialized transaction** (`LlamaCppSourceBuildService.StartAsync`), under `_startGate`, in this order: Linux-only guard → normalize → already-running check → `RecoverAsync` → prerequisite probe → **runtime mutation lease** → activity reservation → detached build task. Failure modes are typed, not exceptions: `AlreadyRunning`, `InsufficientDisk`, `MissingPrerequisites`, `ProcessesRunning` (carrying the running-process count), `RuntimeBusy`. The endpoint maps each to a `409` with a machine-readable `reason` (`already-building` / `disk` / `prerequisites` / `processes-running` / `runtime-busy`) — this is the **eject-first gate**: a build cannot start while any `llama-server` process is alive, because adoption swaps the binary tree underneath it.

`ILlamaCppSourceBuildActivity` is the process-wide reservation that keeps builds and model spawns mutually exclusive; release is **identity-scoped by `BuildId`** so cleanup from an older build cannot clear a newer build's reservation.

**Prerequisites** (`LlamaCppSourceBuildPrerequisiteProbe.ProbeAsync`) is an itemized checklist, each item `(Key, Satisfied, Detail)`; `canBuild` is true only when **every** item is satisfied. The base set is `os-is-linux`, `cmake`, `gcc`, `g++`, `make-or-ninja` (satisfied by either), `git`, `free-disk` (against the cache root's drive). Backend-specific items are inserted near the front: CUDA adds `nvidia-gpu`, `nvcc` and `nvidia-smi`; Vulkan adds `glslc` and `vulkaninfo`. A non-Linux host short-circuits to a **single** unsatisfied `os-is-linux` item — the endpoint is deliberately callable from any OS so the UI can render the checklist and explain why the build is unavailable. `free-disk` is the one item the start path re-reads, to answer `InsufficientDisk` rather than the generic `MissingPrerequisites`.

Every tool item spawns the tool by **bare name**, which .NET resolves against the host process PATH — except `nvcc`. A CUDA toolkit installed where NVIDIA's Linux installer puts it is typically *not* on the node's PATH, while the build it gates finds it anyway (CMake's `FindCUDAToolkit` falls back to `/usr/local/cuda`), so a PATH-only probe was stricter than the build and reported "Missing" on a host that builds fine. `CudaToolkitLocator.FindNvccOutsidePath` (shared by the llama.cpp, image and transcription source-build probes) answers this: when PATH resolves no `nvcc`, it offers `{root}/bin/nvcc` for `$CUDA_HOME`, then `$CUDA_PATH`, and — only when neither variable is set — `/usr/local/cuda`, taking a root only when it is fully qualified and the file is really there. A variable that *is* set is authoritative even when it resolves to nothing, which is deliberately stricter than CMake (which would still fall back to `/usr/local/cuda`): the two can only disagree in the direction of the checklist refusing a build CMake might have managed, never the reverse. The probe then spawns that absolute path while the checklist key and detail stay the bare tool name, and the **build child process** (never the host) gets `CUDACXX` set to the same binary, so a green checklist and the toolkit CMake picks can never disagree.

**Build phases** (`LlamaCppSourceBuildPhase`, each pushed over the hub with the appended log lines): `Cloning → Verifying → Configuring → Building → Adopting → Completed | Cancelled | Failed`.

1. **Clone** the selected repository/revision, no submodules, 20-minute cap (`SourceBuildPolicy.CloneTimeout`, shared with the image and whisper source builds).
2. **Verify** `git rev-parse HEAD` equals the expected commit **before any cmake runs** — the pinned SHA for `EnginePinned`, the requested SHA for `ExplicitCommit`, unconstrained for `DefaultBranch`. A mismatch aborts.
3. **Resolve compute architectures** (CUDA only) from `nvidia-smi`'s `compute_cap`, validated, falling back to `75;86;89;120` (`SourceBuildPolicy.DefaultCudaArchitectures`, shared with the whisper source build).
4. **cmake configure** (15-minute cap), then **cmake build** of the `llama-server` target with `-j min(nproc, 8)` (120-minute cap).
5. **Adopt** — stage, validate, swap, record.

Everything runs under a **scrubbed, allowlisted environment** with an isolated `HOME` and `TMPDIR`, in an owner-only (0700) work directory **inside the cache root — never `/tmp`**.

**The adopt swap is the part worth reading twice** (`LlamaCppSourceBuildService.cs`). The built tree is moved to a sibling `.staging` dir (same filesystem ⇒ atomic moves), symlink-validated and permission-hardened there, and given a `.source-build-manifest.json`. Only then, under a freshly acquired runtime-mutation lease: any previous runtime is moved to `.backup`, the staged tree is moved to `active`, and `LlamaCppBinaryManager.AdoptSourceBuildAsync` validates the **final** binary (device smoke check + SHA256 record) and writes the provenance into `installed-runtime.json`. On any failure the staged and half-swapped trees are deleted and the backup is moved back — **a failed rebuild never loses a working runtime** (`6dec9feb`, `64a1bf2d`). The layout is:

```
{cacheRoot}/llama.cpp/source-build/
  active/build/bin/llama-server     # the adopted runtime (SourceBuildPath points here)
  .staging/                         # validated-then-swapped; deleted on success/failure
  .backup/                          # previous runtime, kept until the new one adopts
  .work/                            # clone + cmake tree, 0700, deleted on terminal
```

**Crash recovery.** `CudaBuildStartupService` (an `IHostedService`) runs `RecoverAsync` at startup and seeds the cached active-source signal from the installed record; **reconciliation failure is fatal to startup**, so readiness is never reported against ambiguous runtime state. `RecoverAsync` deletes `.work` and `.staging`, then `LlamaCppSourceBuildReconciler.ReconcileAsync` decides between `active` and `.backup` by re-validating each tree against the recorded provenance (`TreeMatchesRecordAsync`): the matching tree wins and is moved into `active` with the record rewritten; if neither matches, both are deleted and the source record is cleared so the node falls back to the prebuilt path.

**Cancel / remove.** `Cancel()` signals the build token — the partial `.work`/`.staging` trees are dropped and `active` is untouched. `RemoveSourceBuildAsync` deletes the adopted tree, clears the record and the cached signal, and returns resolution to the prebuilt 3-tier path.

It recognizes **two** on-disk layouts, because a node upgraded across the generalization still has the older one: `source-build/active` (every build since) and `source-cuda/{PinnedTag}` (what the original CUDA-only adopt path wrote). The recorded `SourceBuildPath` is canonicalized and compared for exact Ordinal equality against the bin directory of each location the manager computes **itself** from the cache root; a match deletes that location's tree, and **any other recorded path is never deleted** — a tampered, traversing or merely similar-looking record takes the unrecognised-path branch, which still clears the record and versions the signal so no caller reports a successful removal over stale state. Recognizing only `active` was a real defect: it orphaned a legacy tree of hundreds of MB to GBs on disk with the record cleared and, once the CUDA-only remove route was retired, nothing left that could delete it.

**Test coverage** lives in `XE-Local-AI-Engine.Tests/Providers/LlamaServer/`: `LlamaCppSourceBuildCoreTests.cs`, `LlamaCppSourceBuildServiceTests.cs`, `LlamaCppSourceBuildTransportTests.cs`, `LlamaCppSourceBuildPrerequisiteTests.cs`, `SourceBuildRecoveryTests.cs`, `ManagedSourceBuildSafetyTests.cs`, `CudaManagedRuntimeTests.cs`.
