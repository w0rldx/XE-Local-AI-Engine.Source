# ADR 0005: Training runs in a uv-managed Python runtime, holds the node exclusively, and lands in a thin provider project

- **Status:** Accepted
- **Date:** 2026-08-15
- **Scope:** The Training group (dataset generation, fine-tuning runs, export, evaluation). Nothing else.
- **Authority:** Three decisions of 2026-08-15. Python exclusivity was decided by the maintainer on that date; whole-node GPU exclusivity and the project placement were closed by review evidence and confirmed by the maintainer. This record states them precisely enough to be enforced and to be revisited; it does not reopen them.
- **Relates to:** [ADR 0004](0004-development-mode-container-execution-docker-stopgap.md) — unchanged and unamended by this record. See "Relationship to ADR 0004" below.
- **Amended by:** [ADR 0016](0016-managed-python-shared-uv-layer.md) (2026-09-27) — Decision §3 only: the generic uv mechanics (uv acquisition and pin, the uv environment allowlist, the scrubbed runner) move to a shared `Providers.Python` that `Providers.Training` references. The text below is unchanged.
- **Amended:** 2026-11-17 — Decision §2: an idle Model Lab worker may keep the exclusive admission as a preemptible holder. See [the amendment](#amendment-2026-11-17-an-idle-model-lab-worker-holds-the-node-as-a-preemptible-holder).
- **Amended:** 2026-11-25 — Decision §2: two engine-authored CPU jobs on the training runtime run beside any GPU holder, and a runtime install or remove waits for them. See [the amendment](#amendment-2026-11-25-engine-authored-cpu-jobs-on-the-training-runtime).
- **Amended:** 2026-11-28 (Proposed, with [ADR 0025](0025-managed-vllm-runtime.md)) — Decision §2: a managed vLLM server is a GPU device tenant that explicit waits reach and bare demand never does. See [the amendment](#amendment-2026-11-28-gpu-device-tenants).

## Context

Fine-tuning is a Python problem. The tooling that performs it — Unsloth, PEFT, `transformers`, `bitsandbytes`, and the llama.cpp conversion scripts — exists only as Python, has no maintained .NET equivalent, and changes shape release to release. Nothing about that is negotiable by architecture; the only open question was where the boundary between Python and C# falls, and what the rest of the node is allowed to do while a run is in flight.

Three facts about this repository constrain the answer.

**The host is not a training machine that happens to serve inference.** It is an inference node. A single GPU carries chat, embeddings, image generation, benchmarks and model-fit probing, and every one of those paths already contends for it. The supervisor's runtime-mutation lease (`ILlamaServerProcessSupervisor.AcquireRuntimeMutationLeaseOrNullAsync`) and the GPU load admission semaphore (`IGpuModelLoadAdmission`) exist because that contention is real and was paid for. A training run is not another consumer of that budget — it is a multi-hour, whole-GPU tenant, which is a different kind of thing.

**The host's Python is not usable.** The host's system Python is newer than Unsloth's supported floor at the pin (3.13), and the torch wheels the Blackwell (sm_120) path needs come from the cu128/cu129 index. Depending on whatever interpreter the operator happens to have installed reproduces the toolchain problem ADR 0004 solved for Development Mode, in a feature where the failure mode is a run that trains for two hours and then cannot export.

**Project layering is enforced, not advisory.** `LayerDependencyTests` holds exact-match `ApprovedProjectReferences` and `ApprovedInternalAssemblyReferences` lists, and an unregistered project reference fails the build on the first commit that introduces it. So "where does this code live" is a decision with a test behind it, not a preference.

## Decision

### 1. The training runtime is a uv-managed Python venv, and all training semantics live in Python

`uv` provisions its own Python interpreter (3.13 at this decision; 3.14 since the [ADR 0016](0016-managed-python-shared-uv-layer.md) amendment of 2026-10-30, read `ManagedPythonPins.PythonMinor`) and resolves a repo-committed lockfile (`tools/training/pyproject.toml` + `uv.lock`): torch from the cu128/cu129 index (cu130 is excluded — bitsandbytes ABI), the Apache-2.0 `unsloth` package and its closure, and the llama.cpp conversion dependency set (vendored `gguf-py` at the inference pin, numpy, sentencepiece, protobuf). The system interpreter is never used. No floating resolves; an upgrade is a deliberate lockfile bump behind the live gate.

**Licensing, stated because the closure is not uniformly Apache-2.0.** `unsloth`'s core is Apache-2.0, but its hard dependency `unsloth_zoo` is **LGPL-3.0-or-later** (live-verified 2026-08-15) — a separate matter from the AGPL Studio and `unsloth_cli` components this decision already excludes, which stay excluded. We consume `unsloth_zoo` unmodified, as a runtime pip dependency resolved into a venv the user provisions on their own machine: it is not vendored, not statically linked, and not distributed with the application, which is what LGPL obligations turn on. Modifying it, or shipping it inside a package, would be a new decision rather than an implementation detail.

`uv` itself is acquired as a managed binary with a pinned version and verified SHA-256 digest, following the existing runtime-acquisition precedent (`LlamaCppBinaryManager`, and the digest-from-the-Releases-API rule in `docs/agent-knowledge.md`).

**C# never expresses training semantics.** No optimizer math, no tokenization, no chat-template rendering, no quantization arithmetic in managed code. C# owns process lifetime, phase and progress, artifact identity, persistence and policy. The entire interface between the two is a structured stdio protocol — line-delimited JSON events out, a frozen configuration document in. Neither Unsloth Studio nor `unsloth_cli` is used; the scripts are ours and are pinned with the rest of the lockfile.

The corollary that matters for review: a pull request that adds a training concept to a C# type is out of contract, even when it would be convenient. The Python side is where fine-tuning knowledge is allowed to accumulate.

### 2. A training run holds the node exclusively

A run acquires two things for its whole duration:

- a process-wide training-activity hold — referred to below as the `ITrainingActivity` marker, which is a conceptual name in this ADR and not a C# type: the mechanism is `IGpuWorkGate.TryBeginExclusive(GpuWorkKind.TrainingRun)`, whose exclusive/shared admission makes this marker and every other queue's converse check one atomic decision under one lock — and
- the existing supervisor runtime-mutation lease (`AcquireRuntimeMutationLeaseOrNullAsync`), which already refuses while any model is loaded.

That second acquisition gives training the same eject-first user experience the llama.cpp source build already has: a run cannot start while a model is resident, and the refusal surfaces as the established `runtime-busy` outcome rather than as a new failure vocabulary. Dataset generation, benchmark runs and image jobs take a shared admission on the same gate before starting (`IGpuWorkGate.TryBeginShared` with `GpuWorkKind.DatasetGeneration`, `GpuWorkKind.Benchmark`, `GpuWorkKind.ImageJob`), which is refused while an exclusive holder owns the node, and conversely a run start refuses while any of them is active.

**`IGpuModelLoadAdmission` is held only for brief load windows** — the staged-artifact smoke gate, and nothing else. It is never held across a run. This is the sharpest edge in the decision and it is deliberate: that semaphore serializes every model load node-wide, so holding it for hours would not merely queue other work, it would convert every waiting chat and image load into a `GpuModelLoadAdmissionTimeoutException`. Exclusivity is expressed by the training marker plus the mutation lease; the load-admission semaphore keeps meaning what it already means.

### 3. Training lands in a thin `XE-Local-AI-Engine.Providers.Training` project

A new project owns **only** uv/venv/subprocess mechanics — provisioning the environment, launching the trainer, framing the stdio protocol, watchdog and process-receipt handling. Its contracts live in `Providers.Training/Contracts/` and reference `Providers.Abstractions` only, which is where `INodeDataDirectory` and `IGpuModelLoadAdmission` already live, so the reference is layering-legal by construction.

Everything else — the durable queue, EF entities and migrations, capacity accounting, orchestration, endpoints — lives in `Client.Application/Services/Training/`, alongside the benchmark module it structurally mirrors.

Registering the new project in both `LayerDependencyTests` exact-match lists is part of the first commit that references it, not a follow-up.

## Consequences

Stated honestly, including the ones that are costs.

- **Training is unavailable without a successful uv provision, and there is no fallback.** No degraded CPU path, no "use whatever Python is on the host". A failed environment install means no Training feature, and it must fail with an actionable message naming the failing step rather than a generic error. This is the same posture ADR 0004 took for Development Mode, for the same reason: an isolation-or-toolchain guarantee that silently degrades is one nobody can reason about from the outside.

- **First use is a large, slow, network-dependent download.** The torch/CUDA wheel closure is multi-gigabyte. It is one explicit, user-initiated step — the only network step in the feature besides the base-checkpoint download — and it must be resumable and honestly reported, not hidden behind a spinner.

- **The lockfile is a maintenance obligation with a hardware coupling.** Pinning torch to the cu128/cu129 index ties the feature to a CUDA generation. When the host's GPU or driver moves, the pin is a deliberate bump with a live re-verification, not a resolver's choice. Excluding cu130 for a bitsandbytes ABI reason is exactly the kind of fact that is invisible in the diff and expensive to rediscover.

- **Exclusivity is a real product limitation, not an implementation detail.** While a run is active the node does no chat, no embeddings, no image generation, no benchmarks. Runs are hours long. This must be visible in the UI before the run starts, and the refusals in both directions must say which activity is holding the node.

- **Debugging crosses a language boundary.** A failure inside `train.py` reaches the operator only through whatever the stdio protocol carries. That makes the protocol's error and log surface load-bearing: an unstructured traceback that never reaches persistence is an unsupportable feature. The subprocess precedent (`StreamingProcessRunner`) supplies the launch shape but has no stall detection and persists no recoverable process identity, so the training lane adds an inactivity watchdog driven by protocol heartbeats and persisted launch receipts.

- **Two projects means a boundary that will be pushed on.** The pressure to put "just one" queue concern into `Providers.Training`, or one subprocess detail into `Client.Application`, is constant and each individual instance looks harmless. The `LayerDependencyTests` lists catch illegal *references*; they do not catch a misplaced class within a legal reference. That one is a review responsibility.

- **Revisiting this is expected.** If a maintained .NET fine-tuning path appears, or if the node grows a second GPU that makes whole-node exclusivity unnecessary, the Python-exclusivity and whole-node-exclusivity decisions respectively should be superseded rather than quietly widened.

## Amendment 2026-11-17: an idle Model Lab worker holds the node as a preemptible holder

Decision §2 assumed that whoever holds the exclusive admission is working. A Model Lab worker that keeps its
checkpoint loaded between jobs breaks that assumption: between jobs it holds the exclusive `IGpuWorkGate` admission,
the runtime-mutation lease and its ledger reservation with nothing running. That is now allowed, for this holder only,
on these terms:

- **The idle holder is preemptible.** It registers with `GpuIdleHolderBroker` (`IGpuIdleHolderPreemption`) before it
  takes the gate. Any GPU demand (a refused gate request, a model ensure through the lease gate, a whisper GPU load, a
  training runtime install or remove, an eject) evicts it while it is idle. A running job is never preempted: demand
  during a job is latched and served when the job ends.
- **The holds pass, they are not retaken.** One owner, `ModelLabGpuSession`, keeps the gate, the lease and the
  reservation from the cold start until the eviction; a job borrows them. Releasing and reacquiring between jobs would
  hand the gap to a queued ensure, and the lease gate is not reentrant.
- **An eviction gives the GPU back only once the process is seen to exit.** An exit not seen keeps the reservation and
  the worker's receipt file, so the ledger still counts the memory and Model Lab refuses new starts until a reap proves
  the process gone.
- **The operator bounds it.** The idle time is the node setting `ModelLabWarmIdleSeconds` (at most one hour); 0 restores
  one process per job.

Rejected alternatives:

- **Hold until the idle time runs out, refusing other work meanwhile.** Every chat, image or training start would wait
  out or fail on a worker that is doing nothing, which turns a convenience into the "multi-hour tenant" §2 reserves for
  training.
- **Release every hold between jobs and keep only a ledger reservation.** The model would still sit in VRAM, but the
  gate and the lease would say the node is free: a chat could load beside it and fail for memory, and the next Model Lab
  start would have to win the gate and the lease again against whatever arrived in the gap.

Consequences: every GPU demand path must raise demand (the gate does it on refusal, the lease gate on entry, whisper
explicitly), and a path that refuses at once retries once after the idle holder released (`GpuWorkAdmission`). A refusal
is now a side effect, so a poller must look for work before it asks the gate, or an empty poll evicts the worker. Reads
that show the exclusive holder as busy must tell an idle holder apart (`IsIdlePreemptible`). A first request after a
warm period can wait up to 30 s for the eviction. The text of §2 above is unchanged.

## Amendment 2026-11-25: engine-authored CPU jobs on the training runtime

Decision §2 assumed that everything running from the training runtime is a GPU tenant. Two Model Lab jobs are not, and
this amendment, which touches §2 only, states how they relate to it:

- the **PyTorch source-index job** (`ModelLabPyTorchSourceService`), which builds a model's module tree with
  `torch.export` on the meta device and loads no weights, and
- the **training stepper** (`ModelLabPlaygroundService`, `tools/training/nnplayground.py`), which hides CUDA before
  torch loads, uses one thread, trains one fixed engine-authored template inside the bounds of its knobs under a
  two-minute watchdog, and produces no model artifact.

**The GPU.** Both jobs hold nothing on the GPU. They are not training runs under §2: they take no `IGpuWorkGate`
admission, no runtime-mutation lease, no ledger reservation and no idle-holder registration, and they raise no GPU
demand. Either may run beside any GPU holder, a training run, an export or a Model Lab worker included, and a loaded
model neither refuses nor queues them.

**The venv.** Holding no GPU admission, they are invisible to the check that keeps a runtime install or remove away from
a running GPU job (`TrainingRuntimeOrchestrationService.IsGpuJobRunning`), yet both run from the venv that an install or
remove swaps. They therefore register as runtime users (`TrainingRuntimeUsers`): each is registered from before its
readiness recheck until its script run returns, and the install and remove admission refuses (`GpuJobRunning`) while
any user is registered. A job that meets a mutation already in progress is refused instead. Both sides cross a lock, so
one of them always sees the other. The invariant this buys: **no saved result comes from a swapped venv.** A job saves
only after a registered script run ended cleanly, and only the host saves.

**Accepted ceiling: host death mid-run.** Neither job writes a launch receipt. After a host death a restarted host may
install or remove beside the orphaned script, which saves nothing: only the host saves, and the startup reaper deletes
the Model Lab work root.

Rejected alternatives:

- **Take the GPU admission.** A job that holds no GPU memory would evict a warm Model Lab worker and be refused whenever
  a model is loaded.
- **Accept the race.** A saved index or run could come from a half-swapped runtime.
- **A durable receipt for CPU jobs.** It would cover host death, but a receipt that cannot be proven gone can block every
  Model Lab start, while the invariant above already holds without one.

Decision §1 holds: the stepper's template and its training meaning live in Python, and C# holds lifecycle, persistence
and the bounds of the knobs. **User-authored code is not covered.** Running code an operator writes on the training runtime
is a different trust question and needs its own decision. The text of §2 above is unchanged.

## Amendment 2026-11-28: GPU device tenants

**Status:** Proposed, with [ADR 0025](0025-managed-vllm-runtime.md).

Decision §2 and the 2026-11-17 amendment know two kinds of GPU holder: shared work that runs beside other shared work,
and exclusive holders (a training run, an evaluation, an export, a Model Lab worker, idle or busy). A managed vLLM
server (ADR 0025) is neither. It allocates most of the card at start and keeps it while idle, it must coexist with the
llama.cpp embedder, reranker and chat models a turn needs, and it must not be stopped by them. This amendment, which
touches §2 only, adds a third class.

- **A new shared kind.** `GpuWorkKind.VllmServer` is shared-only. A server holds this shared `IGpuWorkGate` admission
  from the start of its launch until a verified stop, so it runs beside other shared work and is refused while an
  exclusive holder owns the node, and every exclusive start meets it.
- **The tenant registry.** `GpuIdleHolderBroker` gains a second registry, `RegisterTenant` and `DeregisterTenant`, for
  holders of the same `IGpuIdleHolder` interface. The server registers only after its shared admission is granted:
  that admission's one retry may evict an idle Model Lab worker, and a holder not yet registered can never wait on
  itself.
- **Bare demand reaches lease holders only; explicit waits reach tenants.** `RequestPreemption()` and
  `IsIdlePreemptible` are unchanged and see only the idle holder of the 2026-11-17 amendment. The paths that raise bare
  demand, the runtime-mutation lease gate on entry (every llama ensure) and gate refusals, therefore never stop vLLM.
  The readers of `IsIdlePreemptible` (`GpuWorkHolderNotice.ForModelLoad`, the app-update busy probe and
  `TrainingRuntimeOrchestrationService.IsGpuJobRunning`) keep their exclusive-holder meaning. `WaitForReleaseAsync`
  also asks tenants: an idle tenant stops and is awaited within the caller's bound; a starting or busy tenant answers
  "no" at once.
- **Tenants never latch.** The 2026-11-17 amendment latches demand on a busy Model Lab job and serves it when the job
  ends. A tenant keeps nothing pending: a demander that meets a busy tenant is refused, naming vLLM, or retries on its
  own schedule, and the server never stops later for a demander that has given up.
- **Three paths gain an explicit wait.** The training and evaluation queue moves from `TryBeginExclusive` to
  `BeginExclusiveOrNullAsync`, keeping its look-for-work-first order; the Model Lab start waits once, before its GPU
  session registers, when the gate's holders include `VllmServer`; and an image job, whose shared admission the gate
  refuses beside the server (`ImageJob` and `VllmServer` refuse each other under the gate lock, in both orders), waits
  once through `BeginSharedOrNullAsync` and retries. A vLLM start beside an image job refuses, naming it.
  Export already waited and retried through `BeginExclusiveOrNullAsync`, so it reaches the tenant unchanged; its
  refusal and Model Lab's name vLLM.
- **The load-admission rule holds.** `IGpuModelLoadAdmission` is held by vLLM only from the ticket that precedes its
  fit check to readiness, a load window as §2 intends. vLLM never holds the runtime-mutation lease: that lease holds
  every new llama ensure off, so a server holding it for its lifetime would block the embedder a knowledge-base turn on
  that server needs.
- **One tenant per server generation.** The coordinator registers each generation as its own tenant object, so a
  release or wait reaching an old generation never touches its successor.
- **An unverified exit keeps the hold.** When the server's process group cannot be seen gone, the shared admission and
  the tenant registration stay, so exclusive work keeps refusing, naming vLLM as stopping, until a forced stop verifies
  the group empty.

How each GPU path meets the tenant:

| Path | vLLM idle | vLLM starting or busy |
|---|---|---|
| llama ensure (embedder, reranker, decision, chat) | coexists; never evicts it | coexists; a chat that does not fit refuses on memory |
| Export | yields; export admitted | export refuses, naming vLLM |
| Training and evaluation queue | yields; run admitted | run stays queued; the next poll asks again |
| Model Lab start | yields; start admitted | start refuses, naming vLLM |
| Image job | yields | job refuses as busy (`ChatModelBusy`) |
| Whisper GPU load | yields | whisper loads beside it, as today |
| Training runtime install or remove | yields | unaffected |
| Dataset generation, Direct Inference | unaffected: they wait only on an exclusive holder, and vLLM's shared hold excludes those | unaffected |

The refusals of export, Model Lab and the image job share one message, `GpuWorkHolderNotice.VllmBusyMessage`. A whisper
load that fails beside a busy server reports whisper's existing load error; its footprint is small, so it is not made
to wait.

Rejected alternatives:

- **vLLM as a second idle holder of the 2026-11-17 kind.** Every llama ensure raises bare demand, so the first embedding
  of a knowledge-base turn would stop the server that turn is talking to.
- **An exclusive admission for vLLM.** It would refuse every image job, benchmark and dataset run beside an idle server.
- **Latching demand on a busy tenant.** The server would stop at its next idle point for a demander that had already
  given up, and the next turn would pay a cold start of about a minute for nothing.
- **Automatic eviction between llama.cpp and vLLM.** Either direction can stop a model a user is talking to; both
  refuse on memory with the needed and free numbers instead.

Consequences: a GPU path that should be able to move vLLM must call `WaitForReleaseAsync` itself; raising demand is no
longer enough. A busy server delays exclusive work rather than being preempted, which is visible as a named refusal or
a queued run. §1 and §3 are untouched, and training's cu130 exclusion stays a training fact: vLLM runs from its own
environment under the ADR 0016 amendment of 2026-11-28. The text of §2 above is unchanged.

## Relationship to ADR 0004

ADR 0004 is unchanged. It permits Docker for Development Mode build/test/lint execution only, and its second boundary — **no Docker on the inference path** — stands in full.

This record does not touch that boundary. The training runtime is a **host process**, exactly like `llama-server`: a uv-managed venv and a supervised Python subprocess, with no daemon, no container, and no image. Training therefore neither exercises ADR 0004's permission nor tests its prohibition.

The two records share one piece of reasoning, which is why the relationship is worth stating rather than leaving implicit: ADR 0004 concluded that confinement does not supply a toolchain, and reached for a container because Development Mode must run *arbitrary user repositories* against SDKs the host may not have. Training's toolchain problem is narrower — one pinned Python closure that we author and lock — so it is solved with a pinned interpreter and a lockfile instead of an image, at a fraction of the operational cost and without adding a daemon requirement to a feature on the GPU path.
