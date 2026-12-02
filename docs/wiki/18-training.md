# Training (QLoRA fine-tuning)

**What this page covers.** QLoRA fine-tuning on the node: a teacher model generates a dataset, a run trains an adapter
on a Hugging Face base checkpoint, and the result is exported to GGUF, smoke-loaded, evaluated and promoted. Two
decisions shape it (ADR 0005): all training semantics live in Python under `tools/training/` in a uv-managed venv, and
a run holds the node exclusively through `IGpuWorkGate`. The C# side lives in `Providers.Training` and
`Client.Application/Services/Training/`.

**Read this if you are** changing the training pipeline, the Python runtime or its pins, or debugging a run that will
not start or finish. **Skip to** [§1](#1-the-python-runtime-uv-pinned-machine-global) for the runtime and
[§4](#4-training-runs) for runs; **reference tables** are in [Where the code lives](#where-the-code-lives) and
[§7](#7-endpoints-hubs-and-background-services); **related pages:** [Benchmarks](20-benchmarks.md), [Compute
Tools](19-compute-tools.md), [Model Fit](07-model-fit.md).

**Tier: experimental.** Training and Model Lab carry no 1.0 stability or API promise and may change or be cut
([feature tiers](../user-guide/docs/for-experienced-users.md#feature-tiers)).

## Contents

- [Where the code lives](#where-the-code-lives)
- [Architecture at a glance](#architecture-at-a-glance)
- [1. The Python runtime (uv, pinned, machine-global)](#1-the-python-runtime-uv-pinned-machine-global)
- [2. Dataset generation](#2-dataset-generation)
- [3. Base checkpoints and the license gate](#3-base-checkpoints-and-the-license-gate)
- [4. Training runs](#4-training-runs)
- [5. Export, smoke and promotion](#5-export-smoke-and-promotion)
- [6. Evaluation and comparison](#6-evaluation-and-comparison)
- [7. Endpoints, hubs and background services](#7-endpoints-hubs-and-background-services)
- [8. Persistence](#8-persistence)
- [9. React feature](#9-react-feature)
- [10. Tests and validation](#10-tests-and-validation)
- [Constraints and traps a maintainer must respect](#constraints-and-traps-a-maintainer-must-respect)
- [Related pages](#related-pages)

The Training group lets an operator turn the node's own tool-calling behaviour into a **fine-tuned local model**, entirely on the host: a teacher model generates a supervised dataset, a QLoRA run trains an adapter against a downloaded Hugging Face base checkpoint, and the result is exported to GGUF, smoke-loaded, evaluated from staging, compared against its installed base, quality-decided, and only then explicitly promoted into the local model registry. Nothing leaves the node except the two explicit downloads (the Python wheel closure and the base checkpoint).

Two decisions shape everything on this page, both recorded in [ADR 0005](../adr/0005-training-runtime-python-exclusivity-and-project-placement.md):

1. **All training semantics live in Python**, inside a `uv`-managed, lockfile-pinned venv. C# owns process lifetime, phase/progress, artifact identity, persistence and policy — never optimizer math, tokenization, chat-template rendering or quantization arithmetic. The whole interface is a line-delimited JSON stdio protocol.
2. **A run holds the node exclusively.** While a training run, evaluation run or export is admitted, the node does no chat, no embeddings, no image generation and no benchmarks. That exclusivity is one lock — `IGpuWorkGate` — and taking it *is* the check.

---

## Where the code lives

| Concern | Project / path |
|---|---|
| Training runtime mechanics (ADR 0005 §3, amended by ADR 0016) | `XE-Local-AI-Engine.Providers.Training/` — `Contracts/ITrainingRuntimeService.cs`, `Implementation/TrainingRuntimeService.cs`, `Implementation/TrainingRuntimeLayout.cs`, `Implementation/TrainingRuntimeEnvironment.cs`, `TrainingRuntimePins.cs` (probe contract) |
| Shared uv mechanics Training consumes (ADR 0016) | `XE-Local-AI-Engine.Providers.Python/` — `ManagedPythonToolchain` (the shared store), `UvBinaryAcquirer`, `ManagedPythonPins`, `ManagedPythonEnvironment`, `IPythonToolRunner` / `LinuxPythonToolRunner` (tree-kills through the shared `LinuxProcessGroupHandle` in `Providers.ProcessSupervision`) / `WindowsPythonToolRunner` (picked by `PythonToolRunner.ForCurrentPlatform()`), `ManagedPythonException` |
| Linux training process spawn / kill / inspect | `…/Providers.Training/Implementation/LinuxTrainingProcessSpawner.cs`, `…/LinuxTrainingProcessHandle.cs`, `…/LinuxTrainingProcessInspector.cs` |
| Runtime endpoints' door onto the provider (endpoint-dependency rule) | `…/Services/Training/Runtime/TrainingRuntimeOrchestrationService.cs` — pass-through over `ITrainingRuntimeService` + `ITrainingRuntimePrerequisiteProbe`; the four `Endpoints/Training/Runtime/` endpoints inject it, never the provider contracts |
| The node's single GPU admission point | `XE-Local-AI-Engine.Client.Application/Services/Capacity/IGpuWorkGate.cs`, implemented by `Capacity/Implementation/GpuWorkGate.cs` |
| Idle GPU holders and the demand that evicts them | `IGpuIdleHolderPreemption` (`Providers.Abstractions/Capabilities/`), `…/Services/Capacity/IGpuIdleHolder.cs`, `Capacity/Implementation/GpuIdleHolderBroker.cs`, `Capacity/GpuWorkAdmission.cs`; the one holder is `…/Services/ModelLab/ModelLabGpuSession.cs` |
| Dataset definitions, generation, review, export | `…/Services/Training/Datasets/` — `DatasetDefinitionService.cs`, `DatasetGenerationService.cs`, `DatasetGenerationExecutor.cs`, `StructuredAgentRunner.cs`, `SampleValidationPipeline.cs`, `ToolMockService.cs`, `DatasetExportService.cs` |
| Base checkpoint acquisition + licensing | `…/Services/Training/BaseArtifacts/` (`BaseArtifactService.cs`, `BaseArtifactDownloadCoordinator.cs`), `…/Services/Training/Runs/LicenseGateService.cs` |
| Run queue, executor, capacity, defaults | `…/Services/Training/Runs/` — `TrainingRunQueueHostedService.cs`, `TrainingRunExecutor.cs`, `TrainingScriptWatchdog.cs`, `TrainingCapacityGate.cs`, `TrainingFootprintEstimator.cs`, `TrainingOptionDefaultsCalculator.cs`, `InstalledBaseModelLinker.cs`, `TrainingRunStartupReaper.cs`, `TrainingRunWorkspace.cs` |
| Export → smoke → promote | `…/Services/Training/Export/` — `TrainingExportService.cs`, `TrainedModelSmokeGate.cs`, `ArtifactPromotionService.cs` |
| Evaluation + comparison | `…/Services/Training/Evaluation/` (`EvaluationRunService.cs`, `EvaluationRunExecutor.cs`, `EvaluationScorer.cs`), `…/Services/Training/Comparison/ComparisonReportService.cs` |
| Python runtime (the shipped manifest) | `tools/training/` — `pyproject.toml`, `uv.lock`, `probe.py`, `train.py`, `export.py`, `modellab.py`, `nnplayground.py`, `trainlib.py`, `exportlib.py`, `modellablib.py`; its `test_*.py` files never ship (the Client project excludes them and the packagers refuse a payload that carries one) |
| Gate-free CPU jobs on the venv: the runtime-users guard | `…/Services/Training/Runtime/TrainingRuntimeUsers.cs` (read by `TrainingRuntimeOrchestrationService`'s admission), `…/Services/ModelLab/ModelLabRuntimeJob.cs` (enter, recheck, release); users: `ModelLabPyTorchSourceService`, `ModelLabPlaygroundService` |
| SignalR hubs + relays | `XE-Local-AI-Engine.Client/Hubs/` — `DatasetGenerationHub.cs`, `TrainingRunHub.cs`, `TrainingRuntimeHub.cs`, plus `*HubEventRelay.cs` / `TrainingRuntimeEventPublisher.cs` |
| Local endpoints | `XE-Local-AI-Engine.Client/Endpoints/Training/` (`Definitions/`, `Datasets/`, `Mocks/`, `Runtime/`, `BaseArtifacts/`, `Runs/`, `Evaluations/`, `Comparisons/`, `Exports/`) |
| React feature | `XE-Local-AI-Engine.Client.React/src/features/training/` |

`Providers.Training/Contracts/` references `Providers.Abstractions` only — which is where `INodeDataDirectory` and `IGpuModelLoadAdmission` already live — so the reference is layering-legal by construction and is registered in the exact-match lists in `XE-Local-AI-Engine.Tests/Architecture/LayerDependencyTests.cs`.

---

## Architecture at a glance

```
Operator (React /training, /training/datasets, /training/comparisons)
        │  REST /api/local/v1/training/*        SignalR: DatasetGenerationHub · TrainingRunHub · TrainingRuntimeHub
        ▼
 ┌──────────────────────────── Client.Application/Services/Training ────────────────────────────┐
 │  DatasetGenerationHostedService ──┐                                                          │
 │  TrainingRunQueueHostedService  ──┴──▶  IGpuWorkGate  (one lock: exclusive vs shared)         │
 │                                          exclusive: training run · evaluation run · export   │
 │                                          shared:    benchmark · dataset generation · image   │
 │  TrainingRunExecutor / TrainingExportService  ── also take the llama.cpp                      │
 │                                                  runtime-mutation lease (eject-first)         │
 └───────────────────────────────────────────────┬──────────────────────────────────────────────┘
                                                 │ ITrainingProcessSpawner (Providers.Training)
                                                 ▼
                     uv-managed venv  ──spawn──▶  python train.py / export.py / probe.py
                     (Linux x64 only)             line-delimited JSON events on stdout
                                                 │
                     staged artifacts ──▶ convert_hf_to_gguf.py / convert_lora_to_gguf.py / llama-quantize
                                                 │
                     smoke/evaluation harnesses ──load──▶ transient llama-server (harness-owned load admission)
                                                 │
                     ArtifactPromotionService ──▶ the same GGUF acquisition preflight + importer every local import uses
```

---

## 1. The Python runtime (uv, pinned, machine-global)

`ITrainingRuntimeService` (`TrainingRuntimeService`) provisions the venv single-flight. It is **Linux-x64-only by gate** (`TrainingRuntimePrerequisiteKeys.Platform`), and the committed lockfile narrows resolution to the same platform via `tool.uv.environments`. The shared uv layer underneath is Windows-capable (ADR 0016 §5); Training stays Linux-only by profile and reports `Unsupported` on Windows.

- `UvBinaryAcquirer` (`Providers.Python`) downloads the pinned `uv` release and verifies its SHA-256. Both live in `ManagedPythonPins` (`UvVersion` plus one `ManagedPythonUvAsset` per RID, `linux-x64` and `win-x64`; `Current` resolves this host's) — uv publishes a `.sha256` per asset, unlike llama.cpp, so a version bump re-fetches it rather than reading the Releases API.
- Install phases are `TrainingRuntimePhase`: `Idle → AcquiringUv → ProvisioningPython → InstallingPackages → Verifying → Ready` (plus `Failed`, `Removing`). A refusal to start is a `TrainingRuntimeInstallOutcome` (`AlreadyRunning`, `InsufficientDisk`, `MissingPrerequisites`), not an exception.
- `Verifying` runs `probe.py` inside the fresh venv and reads its one-line JSON handshake (`TrainingRuntimeProbeReport`). A probe whose `contractVersion` differs from `TrainingRuntimePins.ProbeContractVersion` is **rejected rather than adopted** — the scripts and the managed side are versioned together.
- Adoption is **one rollback boundary** spanning both the directory swap and the `InstalledTrainingRuntimeStore` write (`TrainingRuntimeLayout` names `active` / `.staging` / `.backup` under `{LocalApplicationData}/XE-Local-AI-Engine/training-runtime`). The backup is consumed only after both steps succeed.
- A failed reprovision that left the previous runtime intact terminalizes **`Ready`** carrying the reason in `SanitizedError`; only a failure with no surviving runtime ends `Failed`. `TrainingRunExecutor` and `TrainingExportService` gate on `Phase == Ready`.

**The shipped manifest is `tools/training/pyproject.toml` + `uv.lock` and nothing else.** The app copies exactly those two files into staging and runs `uv sync --locked` (no `--no-dev`), so a dev dependency group added there would install linters into every user's training venv. Repo-wide Python tooling lives in the **root** `pyproject.toml` instead (see §7).

### The scrubbed environments, and the uv pipeline the compute tool shares

`TrainingRuntimeEnvironment` builds the environments every training subprocess runs under, on top of the shared
**allow-list** in `ManagedPythonEnvironment` (`Providers.Python`):
only `PATH`, `LANG`, `LC_ALL`, `CUDA_HOME` and `CUDA_PATH` pass through. Everything else — `LD_PRELOAD`,
`LD_LIBRARY_PATH`, proxy and credential variables, every node secret — is dropped by construction, and
the runner clears the inherited environment before applying the result. On Windows the list adds `SystemRoot`,
`SystemDrive`, `windir` and `PATHEXT`, and the uv environment maps its isolated home and temp onto `USERPROFILE`,
`TEMP` and `TMP` (ADR 0016 §5).

- **The uv environment** (`ManagedPythonEnvironment.BuildUvEnvironment`) points uv at an isolated `HOME`/`TMPDIR` under
  the training work directory and at the shared toolchain store's cache and interpreter directories, so an install
  neither reads the operator's `~/.config/uv` — which could redirect an index — nor scatters gigabytes into the
  user's home.
- **The train environment** redirects every default cache this stack writes to (`~/.cache/huggingface`,
  `/tmp/torchinductor_<user>`, a CWD-relative `unsloth_compiled_cache`), none of which is writable or wanted
  under a scrubbed environment. The split is deliberate: run-scoped state — `HOME`, `TMPDIR`, the HF cache —
  lives under the run's work directory and dies with its `work/` sweep, while compiled Triton and Inductor
  kernels live under the machine-global cache root so the second run on a box does not pay the compile cost
  again. `CUDA_CACHE_PATH` puts the CUDA driver's kernel cache there too, at its documented 4 GiB maximum
  (`CUDA_CACHE_MAXSIZE`): under the per-run `HOME` it starts empty, and every first kernel use costs seconds.
  The three **offline flags are what actually guarantee no network call**, because several
  `huggingface_hub` paths inside unsloth never thread `local_files_only` through.
- **The export environment** is the train environment plus the vendored `gguf-py` on `PYTHONPATH`, because the
  conversion scripts resolve that package relative to the llama.cpp repository they normally live in, which
  the provisioned script tree deliberately is not.

The uv pipeline is **not training-specific**, so it lives in `Providers.Python`
([ADR 0016](../adr/0016-managed-python-shared-uv-layer.md)) rather than here. `UvBinaryAcquirer` is the shared
uv acquisition for every uv-managed venv the engine provisions — the sandboxed compute tool provisions its
numpy/scipy/sympy closure through the same pipeline — so a second digest-pinned downloader would duplicate this
one rather than add a capability. Its pipeline is download → SHA-256 verify → atomic extract into a version-keyed
directory, mirroring `LlamaCppBinaryManager`, including the extract-to-sibling-then-move step that stops a partial
extract masquerading as a warm cache. The digest is checked **before** anything is unpacked, never after, and a
cache hit short-circuits the whole thing so a re-install performs no network I/O. Every uv-managed venv runs its
`uv sync` through the one scrubbed, tree-killed spawn, `IPythonToolRunner`, under
`ManagedPythonEnvironment.BuildUvEnvironment`.

### The shared toolchain store, and the migration off the per-feature one

`ManagedPythonToolchain` names one machine-global store under `RuntimeCacheDirectory.Resolve()` that Training and
the compute tool both provision against; only the **environments** stay in their feature roots:

| Path under the runtime cache | Holds | Owner |
|---|---|---|
| `python/uv/<version>/…` | the pinned uv | shared |
| `python/pythons/` | managed CPython installs (`UV_PYTHON_INSTALL_DIR`) | shared |
| `python/cache/` | the uv cache (`UV_CACHE_DIR`) | shared |
| `training-runtime/venv/{active,.staging,.backup}`, `.work/`, `installed-training-runtime.json` | the training venv and its state | Training |

- **Nothing deletes under `python/`.** Several hosts and checkouts share the store and a venv's `pyvenv.cfg` `home`
  points into it; removal is uv's own business (`uv python uninstall`, `uv cache clean`), never a directory delete.
- **Concurrency.** uv locks its cache and its install directory (`python/pythons/.lock`). `UvBinaryAcquirer` runs
  its check, download, rename-aside and move under an exclusive file lock (`python/uv/.acquire.lock`) and re-checks
  inside it, so a second acquirer adopts the first one's tree; outside the lock (an older build on the same store) a
  complete `uv/<version>` is still adopted, never replaced, and only a tree without the executable is renamed aside
  and deleted. Replacing a complete tree was the root cause of the compute live suite's cold-start failures (ADR 0016).
- **Legacy toolchain.** Before the store, `training-runtime/` held its own `uv/`, `pythons/` and `uv-cache/`. An
  installed runtime built then keeps running against them; the next **install** provisions against the store. Nothing
  deletes those three directories any more (the sweep was removed before rc.3): after a reinstall they are dead weight
  an operator may delete by hand. **Remove** deletes `VenvRoot` and `.work`; it provisions nothing and never touches
  the store.
- **The Managed Python status row.** `GET python/status` ([API](09-api-and-hubs.md), ADR 0016 §4) reports Training as
  the `training` environment, derived from `GetStatus()` without any format change to `installed-training-runtime.json`:
  a running install or remove is `Provisioning`, phase `Failed` is `Failed` with the sanitized error, nothing installed
  is `NotProvisioned`, a missing interpreter (`ResolveInterpreterPath()` null) is `RepairRequired`, and an installed
  record whose lockfile digest (against `TrainingRuntimeStatus.ShippedLockfileSha256`, hashed once per process),
  Python minor or probe contract version (against `TrainingRuntimePins.ProbeContractVersion`) differs is
  `UpdateRequired`; otherwise `Ready`, carrying the sanitized error when a reinstall failed and the old runtime stayed.
  The uv version is informational, off Linux the row is `Unsupported`, and the status offers no Training action — the
  install flow stays on the Training page.

`TrainingRuntimeException` — and `ManagedPythonException` from the shared layer, which Training's catch sites
accept alongside it — carries a message that is user-safe **by contract**: every construction site
phrases it for an operator and names no path, URL, token or environment value. The phase machine surfaces
these verbatim as the sanitized error and collapses every other exception to a generic reason, so widening
that guarantee silently widens what leaks to the UI.

---

## 2. Dataset generation

A **dataset definition** (`TrainingDatasetDefinition`) describes what to generate; `POST training/definitions/{definitionId}/generate` creates a `TrainingDataset` and enqueues its single `DatasetGenerationWorkItem`. `DatasetGenerationHostedService` is a single-consumer durable FIFO; `DatasetGenerationExecutor` runs one dataset to a terminal state and owns durable terminalization. Every terminal outcome, an operator cancel included (stored as dataset `Failed`, work status `Cancelled`; its event's `state` is `Cancelled`, never `Failed`), is committed and then published as a `State` event on `training/datasets/hub` (a failure whose commit throws still publishes its `Failed` event, so its reason is not lost): the cancel route returns once the cancel is signalled, so a client that re-reads right away can still see `Running`, and the push is what tells it, and the app-wide operations feed, that the build ended.

- `StructuredAgentRunner` drives a local teacher model with a **JSON-schema-constrained** turn and per-turn deadline (`StructuredAgentRunner.TurnTimeout`); `HeadlessToolExecutor` + `ToolMockService` supply the mocked tool surface (`ToolMockDefinition`, verify verb at `training/mocks/{mockId}/verify`). `HeadlessToolExecutor` composes the **teacher's offer** and the mock envelope itself — those are what dataset generation adds on top of a plain in-process call — but delegates the **real-execution** leg whole to `IToolInvocationService.InvokeAsync`: executable resolution across both registries, the structural approval floor, argument validation, the call and its classification. A refusal from that seam (approval required, or the wrong risk class) maps back onto a mocked outcome rather than being unwrapped.
- `SampleValidationPipeline` validates each record against the **original** schema. v1 samples demonstrate **exactly one** tool call (`TeacherSampleRecordV1`), so a trajectory with more than one tool part is rejected.
- **Grounded post-tool answers.** For a tool sample whose call executed or was mocked with a non-blank result, the pipeline makes a second teacher turn (same model, temperature and seed) that sees the user message, the call and the stored result fenced with `UntrustedContentFraming.WrapDocument`; its answer is the stored `text` part, and the first-turn `assistantText` is discarded. A failed or blank answer turn, one that is only reasoning, or one with repeated answer fields rejects the sample (`answer` layer; repeated critic verdict fields count as an unreadable verdict); so does an executed or mocked call with a blank result, and a tool prompt whose label key is already taken. One reasoning rule (`EvaluationScorer.AfterReasoning`: leading `<think>` blocks and any text before an orphan `</think>`) applies to teacher records, answers and critic verdicts alike. Generated and evaluated arguments are validated against the schema exactly as the evaluation client sends it (`ToolSchemaWireCheck.WireSchema`), so a schema with `required` but no `properties` fails even a call that supplies the required key (the client sends no properties and forbids extra keys). Evaluation scores the argument text the model actually sent, so repeated keys or unparseable arguments fail the sample. Teacher records bind their fields case-sensitively, and a record that repeats a field under another spelling is rejected; generated arguments with an unreadable string (a lone surrogate escape) fail the sample before mock dispatch, and a tool schema containing one is refused. The shared `ToolArgumentValidator` (also used for live tool calls) treats `patternProperties` keys as declared, matching patterns with ECMA-262 semantics (its `\s` whitespace class, `$` as the end of input only, `.` matching no line terminator), and rejects undeclared keys on a closed object even without a property map. Training generation and evaluation parse argument text with distinct keys, so repeated keys fail there (a live tool call keeps the last of them); malformed teacher output (repeated keys, a lone surrogate escape) rejects that sample rather than the dataset. Bad-target samples and failed or validation-only executions skip the turn, so a tool sample costs two teacher calls. The LLM critic judges the stored parts with fenced results, never the discarded first answer.
- **Tool schemas.** `ToolSchemaWireCheck` refuses a tool schema the evaluation client cannot send or the model cannot satisfy (a non-object root, a non-string or non-`object` root `type`, a malformed `required` or `properties`, unreadable text, a number past the double range, which llama-server's parser refuses), at definition snapshot (`DatasetDefinitionService.SnapshotToolsAsync`) and again at generation, freeze, training and evaluation start for definitions stored earlier; the trainer's `tools_from_config` refuses the same numbers. The accepted shapes and the client's normalization are pinned in `EvaluationToolSchemaShapeWireTests`; `trainlib._wire_parameters` mirrors that normalization.
- Samples are staged inert: `TrainingSampleReviewState` is `Pending` until an operator approves or rejects (`training/datasets/{datasetId}/samples/{sampleId}`), and provenance is `Generated` or `Manual`.
- **A dataset pins its definition body.** `training_datasets.definition_json` carries the body copied in the same transaction that read `DefinitionVersion`; the executors read that pin (`DatasetDefinitionService.ReadPinnedBody`), never the live definition row, which an operator can edit in between. The column is nullable on purpose, and a null pin is refused (`DatasetDefinitionService.UnpinnedDatasetReason`) rather than falling back.
- `DatasetExportService` writes canonical, **template-agnostic** JSONL (or a Hermes-style form) — the base model's chat template is applied inside the trainer, never at export. Rejected samples are excluded. Argument text that does not read (unparseable, a repeated key, a lone surrogate escape) stays raw text in JSONL and becomes an empty arguments object in the Hermes form.

Generation takes a **shared** `IGpuWorkGate` admission. `DatasetGenerationService.StartAsync` refuses with a `TrainingBusy` conflict while something holds the gate exclusively, but that refusal is UX only: the queue's claim is what actually enforces exclusivity.

---

## 3. Base checkpoints and the license gate

GGUF files are **not trainable** — a run needs a Hugging Face checkpoint. `BaseArtifactService` resolves the operator-selected repository to the commit the Hub reports (`IBaseCheckpointStore.ResolveAsync` refuses when it reports none, so a branch name never becomes an artifact's identity), preflights free disk with a fixed `DiskHeadroomBytes` margin on top of the manifest size (the frozen dataset copy, the run workspace and the export all land on the same volume immediately afterwards), records a `TrainingBaseArtifact` and hands the transfer to `BaseArtifactDownloadCoordinator` (`training/base-artifacts`, `.../cancel`).

`LicenseGateService` surfaces the checkpoint's licensing for the run wizard and hashes the canonical English text of what the operator confirmed, so a later reword cannot be mistaken for consent to the same terms. Model Lab's form shows that confirmation in the page's language, built from the same facts (`ModelLabCheckpointPreflightResponse.MetadataPresent` beside the repository, license and gated flag), and keeps the English text one tap away; the English text is what `ModelLabExperimentService.CreateRowAsync` records. **A repository that declares no license is not a pass** — the confirmation still happens and records that no license metadata was found.

`IInstalledBaseModelLinker` resolves the run's `LinkedInstalledModelName` from the wizard's explicit choice, else the official `<base>-GGUF` repo or the same repo id — never a display-name guess. Without that link an adapter export has no base to be smoke-tested against with `--lora`, cannot be promoted, and a comparison has no base side.

---

## 4. Training runs

`POST training/runs` only **enqueues** — `TrainingRunQueueHostedService` is a single-consumer durable FIFO whose work items pin `attempt = 1` (a CHECK constraint on `training_work_items`), so there is no retry to fall back on.

- **Everything exclusive is acquired before the claim.** Two gates, in order: an exclusive `IGpuWorkGate` hold, then the llama.cpp runtime-mutation lease (`AcquireRuntimeMutationLeaseOrNullAsync`), which refuses while any model is loaded. A refusal simply leaves the item `Queued`; nothing signals when the gate frees or the model unloads, so the queue retries a refused head every second while the idle poll behind the enqueue signal is 30 s (the dataset generation and benchmark queues retry a refused shared admission the same way). The queue **peeks the head's kind** before acquiring (`PeekNextKindAsync`) because an attempt-pinned claim can never be handed back.
- **An evaluation run takes the first gate and does not directly take the second.** Both installed-base and staged-tuned evaluations use `ITransientLlamaServerEvaluationHarness`, which owns the runtime-mutation lease and model-load admission in the correct order. Installed models additionally hold a coordinated read snapshot through teardown, binding the composite registry identity and verified weight SHA-256/size while the harness loads the path.
- **Model Lab runs on this runtime.** Its trace and steering jobs run in a `modellab.py --serve` worker that holds the GPU through `ModelLabGpuSession`, and its PyTorch source index and training stepper run as gate-free CPU jobs counted by `TrainingRuntimeUsers`; [Model Lab](25-model-lab.md) describes the worker, its GPU session, what a trace records and both CPU jobs.
- `TrainingRunExecutor` drives one claimed run from `Preparing` to terminal: reserve capacity (`TrainingCapacityGate`), verify the runtime, decrypt the frozen dataset into owner-only scratch (`TrainingRunWorkspace`), spawn `train.py`, and follow its stdio protocol. `TrainingRunStatus` is `Queued → Preparing → Training → Exporting → Smoke →` (`Succeeded` | `Failed` | `Cancelled`).
- The **launch receipt is persisted immediately after spawn, before any output is read** — that is the only window in which a host crash could otherwise strand a trainer holding the whole GPU with nothing on disk to identify it by. Only `TrainingRunStartupReaper` clears a receipt, and only after a successful kill or a proven non-match; a receipt whose inspect or kill threw is left in place and retried next startup. The store refuses to delete a run that still holds a receipt (`ProcessNotConfirmedStopped`); no route deletes a run today. A receipt also records the boot it was written in (`LinuxBootId`; still schema 1). A receipt of another boot is cleared as gone with no probe and no signal, since no process outlives its boot. One that records no boot (written before the field existed, or when the id could not be read at spawn) keeps the checks above. One that records a boot while this boot's id cannot be read is kept and nothing is signalled, so the next startup retries it. Model Lab rows and warm receipt files reap through the same `TrainingProcessReaper`, so the same holds for them.
- Two independent bounds sit over the stream: an **inactivity watchdog** reset by every protocol line, and a max-duration backstop. A heartbeat thread (`trainlib.Heartbeat`) covers the silent phases — loading, tokenizing, the wait for the first optimizer step, and saving — but falls silent once the first step begins (`trainlib.StepLiveness.on_step_begin`). From then until the next phase change only the training loop itself shows life: a `heartbeat` after every micro-batch (`on_substep_end`) and every optimizer update (`on_step_end`), plus the `progress` lines. A step wedged on a CUDA call therefore prints nothing and trips the watchdog instead of being masked by the thread.
- **The rows render the pinned tool offer.** The job carries the dataset's pinned tool schemas (`tools`: name, description, parameter schema as a JSON string, in render order), and `trainlib.tools_from_config` hands them to the chat template exactly as evaluation sends them to llama-server: `DeclaredOnlyAIFunction` turns a null, blank or unparseable schema (NaN and Infinity included, which .NET's parser rejects) into `{"type":"object"}` and a null description into an empty string, then the OpenAI chat adapter fills in a missing `type`, `required`, `properties` and `additionalProperties` (`"object"`, `[]`, `{}`, `false`), puts those four first and every other keyword after them, and writes the function's keys as description, name, parameters (`trainlib._wire_parameters`). The template renders these as JSON, so key order is part of the prompt; `EvaluationToolOfferWireTests` captures the real evaluation request and `test_trainlib.py` asserts the same literals. Nothing is reconstructed from the observed calls any more. A run that offers tools first probes the base template (`trainlib.tool_template_problem`) with one training-shaped transcript (system, user, tool call, tool result, answer, rendered as a real row is): it must show both the call and a declared-only parameter of the offer, or the run fails with category `template`. A template that shows the offer only on a prompt ending with the user turn fails it. With tools offered, every render (`trainlib.render`: rows, probe and delimiters) selects a named-template dict's `tool_use` entry explicitly, as llama-server does at evaluation: a tokenizer picks it on its own, but the pinned `ProcessorMixin` always takes `default`. The loss-masking delimiters are read with the job's tools (`trainlib.turn_delimiters`), from a second exchange, since some templates write the tool block into the first user turn. The response delimiter is the header every assistant turn shares, read from an earlier turn and from a final turn carrying reasoning: Qwen3.x writes a `<think>` block, empty without reasoning, only after the last user turn, so a marker that included it would mask every answer rendered with reasoning or before the last user turn. A think block carrying reasoning is therefore supervised; the empty one the template inserts before an answer without reasoning (`trainlib.empty_reasoning_scaffold`) is masked again through unsloth's `mask_out_tokens`, so the model is not trained to emit it. Delimiters are read from text answers, and a template can open a tool call under a header of its own (gpt-oss writes `<|start|>assistant to=functions.x` while its answers sit on the final channel), which would leave every call without loss while the answer keeps the row trainable. So a run that offers tools builds the trainer's own masking function (`train_on_responses_only` with `return_function=True` and the arguments the trainer gets) and applies it to the probe transcript tokenized as a row is: the call's name and arguments must fall inside one supervised span (`trainlib.tool_call_supervision_problem`), or the run fails with category `template`. Before training, `train.py` refuses a dataset with rows longer than the max sequence length (`trainlib.check_dataset_lengths` raises a `DatasetError`, reported as category `dataset`): unsloth truncates such a row and `train_on_responses_only` drops one whose answer truncation cut off entirely, without a word. Rows are counted the way the trainer tokenizes them (`trainlib.token_lengths`): through a multimodal processor's inner text tokenizer, unpadded, and with no second BOS when the rendered text or the chat template already carries one, so a row that fits exactly passes.
- **The freeze excludes Bad samples from both sides.** A sample labelled `Bad` demonstrates behaviour to avoid, so it is in neither the train ids nor the hold-out ids frozen for the run; `trainlib.filter_samples` still drops it from training as a second line.
- **Cancellation is cooperative.** The operator's cancel signals the process *group* with SIGTERM, `train.py` latches `should_training_stop`, finishes its step and exits with a distinct status, and the run records `Cancelled`. Only the watchdog escalates to SIGKILL.
- `TrainingFootprintEstimator` sizes one QLoRA run against the host (4-bit frozen base ≈0.6 bytes/param, bf16 LoRA weights + two 8-bit Adam moment buffers ≈4 bytes per *trainable* param, activations as a headroom term), with `TrainingOptionDefaultsCalculator` computing the wizard's hyper-parameters. `GET training/runs/defaults` returns both plus the licensing text.

### The stdio protocol (training contract version 2)

`train.py` emits one JSON object per line on stdout; **every other line is ignored**, because importing unsloth and torch prints banner text the script does not control. Each line goes out in a single locked write (`trainlib.emit`), so the heartbeat thread and the main thread never interleave inside a line.

`handshake` · `phase` (`loading` | `tokenizing` | `training` | `saving`) · `progress` (step/totalSteps/epoch/loss/lr/vramBytes) · `heartbeat` · `artifact` · `done` · `error`. Exit status is `0` success, `3` cooperative SIGTERM stop (recorded `Cancelled`, not `Failed`), `1` any error. Version 2 added the job's `tools` list; `train.py` refuses any other version. `export.py` uses the same protocol with phases `loading` | `merging` under its own job contract, still version 1 (`exportlib.CONTRACT_VERSION`).

---

## 5. Export, smoke and promotion

An export takes the **same hold a run does** — exclusive `IGpuWorkGate` plus the mutation lease — acquired before anything is written, so a refusal is an immediate, harmless 409.

- `TrainingArtifactKind` is `AdapterGguf`, `MergedGguf` or `HfAdapterDir`; all are staged under the run's own directory until promotion.
- The **adapter** path has no Python step: the host runs llama.cpp's `convert_lora_to_gguf.py` straight against the trainer's adapter directory. The **merged** path runs `export.py` to produce a 16-bit HF checkpoint, then the host runs `convert_hf_to_gguf.py` and `llama-quantize` **at the pinned llama.cpp commit**, so the file a model is served from comes from the same source tree as the server that loads it (`save_pretrained_gguf` is deliberately never called).
- **The run's status is never moved by an export.** Training already terminalized the run; the export's outcome lives entirely on the artifact row (digest, smoke state, reason), with live progress on the run hub. A run that succeeded stays succeeded.
- `TrainedModelSmokeGate` is the loadability/tool-syntax gate. It answers two questions a digest cannot — does `llama-server` actually load this file, and does the model still emit a syntactically valid tool call — because fine-tuning can destroy tool-calling while leaving a file that loads perfectly. `TrainingArtifactSmokeState` is `Pending`/`Passed`/`Failed`/`Skipped`, and `Skipped` is a deliberate operator choice, not a silent pass. Smoke and evaluation each take model-load admission through their owning transient-runtime component; callers do not hold a second admission ticket.
- Promotion additionally requires a versioned quality decision over a complete base+tuned comparison with identical frozen membership and exact model/artifact identities. Aggregate and per-kind accuracy may not regress; benchmark deltas are advisory. Revalidation first replaces the promotable decision with `Pending`, then requires a fresh comparison and fresh base+tuned evaluation ids before a new decision can replace it. An Operator can override only a complete regression failure and must record an audited reason. `ArtifactPromotionService` rechecks the installed base, staged digest, and the importer's prepared SHA-256/size before committing through the same acquisition path every local GGUF import uses. Partial commits and failed persistence commits are compensated with the importer's rollback receipt.
- Ordinary deletion still goes through `ITrainingExportService.DeleteArtifactAsync`, never the store's row-only delete. Once quality evidence references an artifact/comparison, the explicit quality-discard route atomically releases the live comparison reference while retaining the encrypted decision and discard reason/time on the artifact row as an immutable audit tombstone. Staged-byte removal is idempotent: a failed cleanup leaves `DiscardCleanupPending` set so the same route can retry without rewriting the audit decision, and stale-artifact cleanup and comparison suggestions ignore tombstones.

---

## 6. Evaluation and comparison

An evaluation run (`training/evaluations`) scores a model against the **hold-out membership frozen by a training run**, one question per sample.

- **Both sides of a comparison take the hold-out sample ids from the same training run's freeze**, so the base and tuned models answer exactly the same questions. Deriving a fresh split per side would make the two accuracies incomparable while looking like they compared something.
- **The freeze's split keeps a prompt on one side.** `TrainingRunService.Split` groups the eligible samples (not Bad, not rejected) by normalized user prompt across kinds (a blank prompt is its own group; content that cannot be read, including duplicate keys or unreadable text, refuses the freeze), stratifies groups by the kind of their earliest sample, holds out `floor(groups x fraction)` per stratum, at least one when a stratum has two or more groups and never all of them, and records per-kind coverage and warnings on the freeze (`SplitCoverage`, `SplitWarnings`). Paraphrases are not grouped.
- `EvaluationScorer` is deterministic — no model is consulted, so every verdict is reproducible from the persisted sample and the persisted response. Whether a sample is a no-tool sample is decided **structurally** (the frozen trajectory carries no tool part), not from its kind label; a no-tool sample also needs non-empty answer text once the leading reasoning is removed (every leading `<think>` block, and the text before a `</think>` that has no opener, as templates that open the block in the prompt produce). A reply cut off by its output budget is judged on the call or answer it did produce; only one cut off with neither fails, with its own reason. `ScoredBy` is `deterministic` in v1; `judge` is reserved. Every verdict carries `ScorerVersion` (`EvaluationScorer.Version`, 3 since provider errors are recorded apart; absent reads as 1); `ComparisonReportService` and `ArtifactQualityService` (`ScorerVersionMismatch`) refuse evidence that mixes versions, and a new quality decision needs both evaluations under the current version (`StaleScorerVersion`, not overridable), so a scorer change means re-running the evaluation, never backfilling. The score measures tool-call agreement, not answer quality.
- **Provider errors are not model mistakes.** A timeout or provider exception yields an `Errored` entry (`EvaluationScorer.Error`): attempted, never passed, counted per kind in the tally. Comparison accuracy and deltas use only sample ids judged on both sides (`JudgedCount`; unavailable when none) and report each side's errored count. `ArtifactQualityService` refuses a decision while either side has errors (`BaseEvaluationErrored`, `TunedEvaluationErrored`, not overridable) or when no sample was judged on both sides (`NothingJudged`, not overridable); quality policy version 2 retired earlier passes and overrides. The comparison card shows "X of Y matched (Z errored)".
- **Evaluation replays the run-owned immutable corpus, never live sample rows.** The encrypted frozen JSONL records its schema version and stable sample id on every row; the freeze binds its SHA-256 digest and hold-out ids. `EvaluationRunExecutor.LoadAsync` validates the freeze id, dataset-version fingerprint, digest and complete hold-out membership before constructing a model client. A later approve/reject/relabel operation can therefore change the live dataset without changing or preventing evaluation of the already-frozen run. Legacy v1 corpora remain readable through the freeze's sequence-to-id mapping. Row versions (`FrozenTrainingCorpus.LineSchemaVersion`) are independent of the freeze record's version (`TrainingRunFreezeV1.CurrentSchemaVersion`, 3 since it records the pinned `Tools`); a run whose freeze predates `ToolsSchemaVersion` cannot train and must be re-frozen, but its evaluation stays readable. A Bad-labelled row in an old freeze's hold-out is refused at load rather than scored. The footprint estimator reads the checkpoint's `dtype`, then `torch_dtype`; an undeclared dtype counts 1 byte per parameter (over-counts parameters for whole-byte storage, does not bound packed sub-byte weights).
- `TrainingEvaluationStatus` is flatter than a run's: `Queued → Running →` (`Succeeded` | `Failed` | `Cancelled`). Evaluations ride the same single-consumer queue. The transient harness binds encrypted execution provenance after validating its launch receipt and before the first verdict is persisted; `training/evaluations/{evaluationId}/resume` may continue a partial run only when the new attempt presents byte-identical provenance, so results from different runtime identities can never be merged. A partial run whose stored results decode to a different count than its `ScoredCount` (an unreadable blob reads as empty) is refused before the model launches, rather than re-scored from the start.
- `ComparisonReportService.CreateAsync` **refuses unless both evaluation records and both `TrainingEvaluationMembershipV1` documents belong to the same training run**, and the memberships agree on `DatasetId`, `DatasetContentFingerprint` and the hold-out id set (order-insensitive); an unreadable membership is refused too. The report's run id is derived from that validated lineage rather than caller input. `training/comparisons/suggest` pre-fills a create dialog from one training run's lineage, and optional benchmark-run ids can be bound alongside the two evaluations.

---

## 7. Endpoints, hubs and background services

Routes are the `LocalApiRoutes.Training` nested class in `XE-Local-AI-Engine.Client/Endpoints/Common/LocalApiRoutes.Training.cs` — read it for the current, complete list. The families are: `training/definitions(/{id}/generate)`, `training/datasets(/{id}/samples|export|cancel)`, `training/mocks(/{id}/verify)`, `training/runtime/{status|prerequisites|install|remove}`, `training/base-artifacts(/{id}/cancel|license)`, `training/runs(/{id}/cancel)` + `training/runs/defaults`, `training/evaluations(/{id}/resume|cancel)`, `training/comparisons(/{id})` + `training/comparisons/suggest`, and the export/artifact set `training/runs/{runId}/exports|artifacts` + `training/artifacts/{artifactId}(/smoke|/promote|/quality|/quality/revalidation|/quality/override|/quality/discard)`. All are Operator-gated and loopback-only like the rest of `/api/local/v1` — see [API & Hubs](09-api-and-hubs.md) and [Security & Privacy](12-security-and-privacy.md).

Three hubs, all `[Authorize(… Policy = Operator)]` and mapped unconditionally in `Program.cs`:

| Hub | Path constant | Shape |
|---|---|---|
| `DatasetGenerationHub` | `Training.DatasetGenerationHub` | `Subscribe(datasetId, afterSeq)` joins the group **then** replays, closing the subscribe-after-publish race; events `datasetGeneration.event` / `datasetGeneration.replayReset` |
| `TrainingRunHub` | `Training.RunHub` | Same join-then-replay shape per run; events `trainingRun.event` / `trainingRun.replayReset`. Evaluation progress rides this hub too, and so does a Model Lab experiment, under its own id |
| `TrainingRuntimeHub` | `Training.RuntimeHub` | Deliberately empty class — one machine-global runtime, so there is nothing to subscribe to. Event `trainingRuntime.statusChanged` (`TrainingRuntimeHubEvents`), carrying only the lines appended since the last push plus their start sequence |

Hosted services (`AddNodeTrainingDatasetExtensions` / `AddNodeTrainingRunExtensions`, plus the relays in `ConfigureServices`): `DatasetGenerationHostedService`, `TrainingRunQueueHostedService`, `TrainingRunStartupReaper`, `DatasetGenerationHubEventRelay`, `TrainingRunHubEventRelay`. See [Hosting & Deployment](11-hosting-and-deployment.md).

---

## 8. Persistence

Entities are in `Client.Persistence/Entities/`, mapped by the matching `Configurations/*Configuration.cs`, and reached only through stores:

`TrainingDatasetDefinition` (`training_dataset_definitions`) · `TrainingDataset` (`training_datasets`) · `TrainingDatasetSample` (`training_dataset_samples`) · `ToolMockDefinition` (`tool_mock_definitions`) · `DatasetGenerationWorkItem` (`dataset_generation_work_items`) · `TrainingBaseArtifact` (`training_base_artifacts`) · `TrainingRun` (`training_runs`) · `TrainingWorkItem` (`training_work_items`) · `TrainingArtifact` (`training_artifacts`) · `TrainingEvaluationRun` (`training_evaluation_runs`) · `TrainingComparisonReport` (`training_comparison_reports`).

Training artifact paths, digests, smoke state and discard metadata are structural/operator-facing plaintext. The artifact's quality-decision document is separately registered with the encryption interceptors, alongside definition bodies, dataset/sample payloads, mock configuration, run configuration, evaluation results and comparison reports. These documents are **encrypted at rest** with column-specific AAD; dataset samples take the skill-resource treatment (the owning dataset id is the AAD's record component). Migrations are the `AddTraining*` set in `Client.Persistence/Migrations/` — see [Data & Persistence](08-data-and-persistence.md) for the schema conventions and the migration inventory.

---

## 9. React feature

`src/features/training/` (`components/`, `hooks/`, `models/`, `pages/`, `queries/`) renders three pages — `TrainingPage`, `DatasetsPage`, `ComparisonsPage` — behind three **sibling** routes in `src/routes/_layout/`: `training.index.tsx`, `training.datasets.tsx`, `training.comparisons.tsx`. TanStack file routes nest by filename, so these are deliberately siblings rather than children of a `training.tsx` parent, and **each carries its own `beforeLoad` capability gate**.

The nav flag is `training` in `src/capabilities/NodeCapabilities.ts` — compile-time, and currently **`true`**. Endpoints ship registered and Operator-gated regardless of the flag; while it is off, direct URLs redirect home. `NodeCapabilities.test.ts` pins the whole route map, so a new route must be added there too.

The three hooks (`useDatasetGenerationHub`, `useTrainingRunHub`, `useTrainingRuntimeHub`) follow the standard client conventions in [React Client](10-react-client.md). Strings live under the `training` top-level section of `src/locales/en.json` (and `de.json`), pinned by `src/features/training/I18nParity.test.ts` — see [Translating](../translating.md).

---

## 10. Tests and validation

- **Backend integration** (`XE-Local-AI-Engine.Tests/`): `Training/` (dataset generation, queue, cancel, headless tool executor, `Evaluation/`, `Export/`), `Capacity/GpuWorkGateTests` and `GpuWorkGateCompositionTests`, `Endpoints/Training/V1/`, `Providers/Training/` (runtime service, prerequisite probe, probe parser, base-artifact/checkpoint stores), `Providers/Python/` (`UvBinaryAcquirerTests` incl. the extract race and the Windows zip's zip-slip refusal; `ManagedPythonPlatformTests`; Windows-only opt-in `ManagedPythonWindowsLiveTests`; opt-in `ManagedPythonToolchainLiveTests`: two real `uv sync` processes on one empty store under `XE_COMPUTE_LIVE=1`).
- **Persistence** (`XE-Local-AI-Engine.Client.Persistence.Tests/Training/`): the five `AddTraining*MigrationTests`, the store tests, and the encryption tests (`TrainingEncryptionTests`, `TrainingRunEncryptionTests`, `TrainingEvaluationEncryptionTests`, `TrainingStoreNullBlobTests`).
- **Frontend** (Vitest): `features/training/**/*.test.ts(x)` — model parsers, the definition-editor dialog, and `I18nParity.test.ts`.
- **Model Lab**: the trace and training-stepper contract fixtures and their tests are listed in [Model Lab §7](25-model-lab.md#7-tests).
- **Python**: `tools/training/test_trainlib.py`, `test_exportlib.py`, `test_modellablib.py`, `test_modellab_lens.py` (the logit lens on real CPU torch; it skips where torch is absent), `test_modellab_routing.py` and `test_modellab_attention.py` (routing hooks and attention capture on CPU torch with stubbed transformers modules), `test_nnplayground_contract_fixture.py` (a fresh run of the C# contract fixture's job against its committed trace and summary and the React copy, numbers within a tolerance; it lives here, not in `scripts/tests`, because it needs CPU torch), with `scripts/tests/test_nnplayground_bounds.py` (the knob bounds and dataset list in the OpenAPI start request equal the script's), and `test_nnplayground.py` (the training stepper on real CPU torch: an independent functional reference for every variant, per-visit gradients and a swapped-visits control, both divergence cases and one after updates, every job refusal, and a subprocess run; it skips only off Linux x86_64, so a missing torch fails where the root `pyproject.toml` pins CPU torch), run by `scripts/python-validation.sh` and the CI `python-quality` job (ruff / pyrefly / pytest / bandit) from the **root** `pyproject.toml`.
- **Tracked E2E** (`XE-Local-AI-Engine.Tests.E2ETests/Tests/TrainingLifecycleE2ETests.cs`): the opt-in E2E host drives authenticated lifecycle routes and the production training executor, export pipeline, evaluation service/executor, comparison/quality policies and promotion guards over the real immutable freeze writer and encrypted SQLite stores. Deterministic seams replace only external Python/llama.cpp execution, installed-model lookup and final registry I/O; launch evidence uses the production invariant that executable and manifest SHA-256 identities match. A nine-stage verdict ledger and negative control refuse a skipped lifecycle phase. This proves orchestration and durable evidence, **not real GPU execution** — the manual live GPU gate remains load-bearing for that outcome. See [Testing & Validation](13-testing-and-validation.md).

---

## Constraints and traps a maintainer must respect

1. **A GGUF is not trainable.** Training needs an HF checkpoint; that is what `training/base-artifacts` exists for.
2. **The gate is one lock, and taking it IS the check.** Never read `IGpuWorkGate.ExclusiveKind` and then act on the answer — that property is for UX refusals only. Queued-but-unclaimed work does not block a run; only work that *holds* the gate does.
3. **Training is unavailable without a successful uv provision, and there is no fallback** — no degraded CPU path, no system interpreter. A failed install must name the failing step.
4. **Never add a dev dependency group to `tools/training/pyproject.toml`.** That file plus `uv.lock` is the shipped runtime manifest; repo tooling belongs in the root `pyproject.toml`.
5. **A run must be linked to its installed base GGUF**, or adapters are dead ends (no smoke, no promotion, no base side for a comparison).
6. **Merged export on a prebuilt runtime stops at the quantizer, by design.** Upstream ships no `llama-quantize` in release archives; only an in-app source build has one. The refusal says "build the runtime from source, or export at F16" — F16 merged export needs no quantizer.
7. **Any llama.cpp pin bump must re-check the convert scripts' top-level imports.** At the current pin `convert_hf_to_gguf.py`/`convert_lora_to_gguf.py` import a `conversion/` package, so provisioning only the two scripts plus `gguf-py` fails with `ModuleNotFoundError`.
8. **A route-bound id in a body DTO can never be `required`.** FastEndpoints deserializes the body before binding route values, so a `required` route id turns every generated-client delete into a 400.
9. **"placed all N layers on the GPU" is the fit-plan, not the audit.** For any live GPU gate use the CUDA `llama-server` override; `IRuntimeDeviceAudit` is the authority on what actually ran on the GPU.
10. **A queued run behind a warm model waits on the eject-first rule.** Dataset generation leaves its teacher resident; `POST model-fit/running/eject` starts the queued run immediately, and the queue logs the waiting→admitted transition once.
11. **An idle Model Lab worker holds the gate exclusively, and every refusal is demand.** A read that shows the exclusive holder as busy must also check `IGpuIdleHolderPreemption.IsIdlePreemptible`, and a poller must peek for work before it touches the gate, or each empty poll evicts the worker.

---

## Related pages

- [Local Runtime & Providers](03-local-runtime-and-providers.md) — the llama.cpp supervisor, the mutation lease, and in-app source builds (which own `llama-quantize`).
- [Model Fit](07-model-fit.md) — the GGUF catalog, import and acquisition path a promoted artifact lands in.
- [Data & Persistence](08-data-and-persistence.md) — encryption interceptor, AAD conventions, migration inventory.
- [API & Hubs](09-api-and-hubs.md) — `/api/local/v1` mapping, hub inventory, OpenAPI → hey-api regen.
- [React Client](10-react-client.md) — TanStack Query + SignalR conventions used by this feature.
- [Hosting & Deployment](11-hosting-and-deployment.md) — hosted-service inventory and process reaping.
- [Security & Privacy](12-security-and-privacy.md) — Operator gating, loopback-only surface, encryption at rest.
- [Testing & Validation](13-testing-and-validation.md) · [ADR 0005](../adr/0005-training-runtime-python-exclusivity-and-project-placement.md)

### Queued runs and live progress

`TrainingRunList` polls while any run is queued or executing, but subscribes to the executing run rather than a newer
queued row. Only that run receives its streamed counters; an export on a finished run can keep its subscription while
other runs wait. `useTrainingRunHub` binds its returned progress to the subscription id, including the render before
a changed subscription's effect runs. Queued rows show guidance linking to Loaded models: training waits for other
work and resident models to release the runtime. This is guidance, not a claim that a particular model is the current
blocker; ejection remains an explicit operator action.
