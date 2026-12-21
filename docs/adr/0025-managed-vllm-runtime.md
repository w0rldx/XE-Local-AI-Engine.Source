# ADR 0025: A managed vLLM runtime serves catalog models through a projected external registration on a node-private socket

- **Status:** Proposed — operator decisions of 2026-11-28 (the projected registration and socket transport, the GPU
  device-tenant class, and three scope questions: a Blackwell-only catalog, the Gemma NVFP4 entry ships under its
  listed Apache-2.0 terms, and "configured offline" wording with OS enforcement deferred). The implementation has
  landed and this record describes it as built; the operator accepts it at review.
- **Date:** 2026-11-28
- **Scope:** How the node installs, identifies, supervises and offers an opt-in vLLM server: the runtime environment,
  the model catalog and downloads, the per-node load test, the transport, the process lifetime, how vLLM shares the GPU
  with every other GPU path, and its security and licensing posture. Linux x64 with exactly one NVIDIA GPU only. It
  changes nothing about llama.cpp, which stays the default runtime, or about plain external connections beyond the
  shared per-model request options named under "Relates to".
- **Authority:** The operator decisions above. Installing the runtime and downloading and verifying a model are the
  operator's acts; the node never installs or downloads anything on its own, and starts a server only for a turn or a
  load test on a verified model.
- **Amends:** [ADR 0016](0016-managed-python-shared-uv-layer.md) (a second torch stack as a separate feature
  environment) and [ADR 0005](0005-training-runtime-python-exclusivity-and-project-placement.md) Decision §2 (GPU device
  tenants), each through a dated amendment section in that record. ADR 0004, ADR 0007 and ADR 0012 are unchanged.
- **Relates to:** the per-model request options for external Chat Completions models (a thinking switch, a budget
  clamped to half the declared context window, default sampling), applied in one seam, `ExternalRequestOptions`. They
  serve plain external connections and managed models alike; a managed model takes its values from the catalog and its
  load test, never from the operator store.
- **Amended:** 2026-11-28 (Proposed, with [ADR 0026](0026-operator-added-vllm-models.md)) — §3, §4, Consequences
  and Non-goals: operator-added Hugging Face safetensors models beside the catalog, and a compute capability 8.0
  runtime floor. See [the amendment](#amendment-2026-11-28-operator-added-models-adr-0026).
- **Amended:** 2026-11-30 (Proposed, with [ADR 0027](0027-unified-model-runtimes.md)) — §1 is superseded: managed
  models are served by the engine runtime provider as `rt:vllm/<id>`, not through a projected external registration;
  a serving lease requires the verification match at grant time. See
  [the amendment](#amendment-2026-11-30-engine-runtime-provider-adr-0027).

## Context

llama.cpp runs GGUF. A growing share of models is released only as safetensors: NVFP4, AWQ and GPTQ quantizations,
architectures llama.cpp has not ported yet, and vision stacks that arrive in GGUF late or not at all. The reason to add
a second inference runtime is **coverage, not speed**: the node should be able to run such a model at all. The operator
asked for the smallest opt-in shape that does that, on Linux with NVIDIA only, with Windows reporting "unsupported".

vLLM is the runtime that covers those formats, and it is heavy. A spike measured it on 2026-11-28 (vLLM 0.34.0, one
32 GB Blackwell GPU, Linux x64):

- **Install.** vLLM 0.34.0 needs torch 2.14.0 from the cu130 index and FlashInfer 0.7.3, so a CUDA-13 driver. The
  environment is 9.2 GB plus about 5 GB of kernels, about 19 GB in all. It needs a uv-managed CPython (it compiles
  against `Python.h`) and cannot share the training environment, which pins torch 2.13 on cu129.
- **Start.** NVFP4 needs `--disable-flashinfer-autotune`. The server was ready in 50–64 s warm and 118–131 s on a first
  compile, and ignored SIGTERM during autotune.
- **Footprints.** Qwen3.5-9B NVFP4 took 13.4 GiB at a 16k context; Gemma-4-26B-A4B NVFP4 took 22.3 GiB (a later measurement
  serving at 16k took 21.6 GiB, the catalog value). The hybrid Qwen
  architecture needs a lower `--max-num-seqs`.
- **Through today's external provider** both models worked: chat, streaming, tools and sub-agents for Qwen; chat,
  images as data URIs and tools for Gemma.
- **Defaults differ.** Qwen thinks by default and Gemma does not. With no sampling sent, the server uses temperature
  1.0.

Reading the vLLM 0.34.0 source settled the rest:

- `--uds <path>` serves on a Unix socket and ignores host and port. The socket is bound before engine setup.
- `thinking_token_budget` without an enabled reasoning configuration is a 400; `--reasoning-parser` enables it from the
  parser's start and end strings. Budget support is therefore a per-model fact, not a server fact.
- With an empty `allowed_media_domains`, the media loader fetches any `http(s)` URL; `data:` URIs decode locally, and
  `file:` needs `--allowed-local-media-path`.
- On one GPU the executor rendezvous through a **file** in the temp directory, and engine IPC sockets live under the
  temp directory too. The temp directory must therefore be private and short.
- `CUDA_VISIBLE_DEVICES` accepts GPU UUIDs, and the CLI runs as a module under `python -m`.

The node already supervises three runtimes (`llama-server`, `sd-server`, `whisper-server`) and one GPU shared by chat,
embeddings, images, transcription, training, export, evaluation and Model Lab. vLLM differs from all of them in two ways
that drive this record: it allocates almost all of its memory up front and keeps it while idle, and it speaks the
OpenAI Chat Completions API the external provider already speaks.

## Decision

### 1. Managed models are a projected, engine-owned registration of the existing external provider

The `external` provider serves vLLM models. Their registration is **projected** into the external registry and
reconciler from the vLLM model records at read time. It is never written to the encrypted operator store.

- The projected connection has the id `xe-vllm`, the display name "vLLM (this node)", `Locality = Local` and no cloud
  grants; its models are `ext:xe-vllm/<catalog-id>`. Its base address is the placeholder `http://xe-vllm.invalid/v1/`:
  `.invalid` never resolves, so a misrouted request fails closed instead of reaching a listener.
- `ExternalProviderConnectionDescriptor.EngineManaged` marks it. It is init-only and never stored.
- `ExternalProviderConfigProjection` appends `IManagedExternalRegistrations.Current` (empty by default; the vLLM model
  store implements it) for both the registry snapshot and `ExternalProviderReconciler`, so the reconciler writes the
  managed models' map rows and allow-list entries.
- The reconciler never removes an `ext:xe-vllm/<catalog-id>` id, offered or not: a model is unoffered for transient
  reasons too (unreadable records, files missing from an offline models directory, a failed GPU probe, an unverified
  key), and a removed default could not be rebuilt. The kept ids are the ones the runtime owns
  (`IManagedExternalRegistrations.OwnsWireId`); an `xe-vllm` id outside them, such as a model of a deleted legacy
  `xe-vllm` connection, is reconciled as any operator id. The registry builds its snapshot from the typed store read: it
  projects managed models only after `Loaded` or `Missing`, so an unreadable or newer-schema store, which cannot say
  whether a stored connection holds `xe-vllm`, binds no managed model and is not cached. The store opens its file
  directly: only a genuinely absent path (the file or a parent not found) reads `Missing`; a directory at the store path,
  a denied open or any other I/O failure reads `Unreadable`, so the reconciler changes nothing. Only the operator's delete of a model removes exactly its map row, allow-list entry and node default
  (`IExternalProviderAdministrationService.ForgetManagedModelAsync`, once the `Deleting` record is written); nothing is
  removed while a stored connection holds `xe-vllm`. The forget reports `ManagedModelForgetOutcome`: `Completed`,
  `NotOurs` (a stored connection holds `xe-vllm`) or `Failed` (the connection store is unreadable, or the map removal or
  the settings write failed). The node's one `ExternalProviderReconciliationGate` (a singleton the scoped reconciler is
  given) serializes a full reconciliation, from its snapshot through its settings write, with a forget, so a pass that
  captured a model before its delete cannot write it back. A turn on a managed model that is not offered now, the
  default included, fails as `ModelUnavailable` with that reason and never falls back to another model.
- A model is projected only while the runtime is `Ready` with the shipped lockfile identity, its record is
  `Downloaded`, and its verification key matches the current key (§4). A runtime remove or `UpdateRequired` therefore
  unregisters every managed model.
- The slug `xe-vllm` (`ExternalProviderConfigProjection.ManagedConnectionId`) is reserved: `ExternalProviderStore`
  refuses it for a new connection, while a connection stored under it before the reservation stays editable. Such a
  connection wins, keeps its key, and suppresses the projection (`Projection.ManagedSuppressed`); the reconciler logs a
  warning asking the operator to rename it.
- A managed change (verify, delete, a runtime install, update or remove, which `IVllmRuntimeService.StateChanged`
  reports) refreshes through `IExternalProviderAdministrationService.RefreshManagedAsync`: invalidate the registry
  cache and reconcile. It never clears the chat client cache, which disposes every cached client and could abort
  unrelated turns, and the reconciler itself clears that cache only when a pass changed an operator's model, never for
  a change confined to `ext:xe-vllm/*` ids. A pinned turn survives the refresh because the binding pin accepts a
  generation bump while locality and base address are unchanged, and both are constant here. A removed model fails
  closed at its next send.
- The model store reconciles its records at startup ahead of the external startup reconciler, so the first pass
  already sees the verified models and writes their rows. While `vllm-models.json` cannot be read (a stub without
  `schemaVersion` and `models`, or a directory at its path, counts as unreadable), or any listing of its startup
  recovery fails (a volume not mounted, an unreadable repo directory), the store reports an error and offers nothing;
  it reads as healthy only once the whole recovery succeeded.
- A failed GPU query (`VllmRuntimePrerequisiteReport.GpuQueryFailed`: `nvidia-smi` could not run or be read) is no
  answer: the node is not marked `Unsupported`, the GPU row says the query failed, and the store keeps the last
  confirmed GPU. The vLLM status probes through the store, so a model a failed startup
  probe hid comes back on the next status poll, verify or start, and any probe that changes what is offered re-projects.
  A start whose own probe fails is refused `VllmServerStartFailure.Busy`, so a verify records it as not run and keeps
  an earlier pass.
- Everything else is reused unchanged: the external chat client (tools, vision, reasoning rewrite, binding pins), trust
  resolution (`Local` gets local tools), the model picker and capacity's external allowance. The external-providers
  settings list reads the store, so the projected connection never appears there; health checks skip `EngineManaged`
  connections, and the probe service resolves stored connections only.

Rejected alternatives:

- **A new `ILocalModelProvider` with `vllm:` ids.** It would duplicate the OpenAI-compatible client the external
  provider already has (tool loop, vision, reasoning rewrite, binding pins) for a server that speaks that exact API.
- **A stored, ownership-flagged connection.** It needs slug-collision and downgrade handling, consumes one of the
  store's 32 connection slots, sends every write through the operator store's side effects, and an older build would
  see it and could edit or widen it. A projection costs none of that: a downgrade only drops derived map rows, and the
  next reconcile restores them.

### 2. The transport is a Unix socket in a verified node-private directory; no port, no API key

- vLLM starts with `--uds <dir>/<generation>.sock`. No TCP API listener exists; the engine core's loopback-only
  gloo listeners are covered in §7.
- The directory is `<short-root>/xe-vllm-<node-hash>/`. The short root is `$XDG_RUNTIME_DIR` when it is set, owned by
  the user and mode 0700, and `/tmp` otherwise; a node data path can exceed the 107-byte `sun_path` limit. The
  directory is created 0700 and re-verified before each spawn (not a symlink, owned by the user, mode 0700); stale
  socket files in it are removed only after that check, and a generation's own socket after its verified stop. An
  over-long path is refused.
- The client side is a `SocketsHttpHandler` (no proxy, no redirect) whose `ConnectCallback` calls
  `IManagedExternalEndpoint.ConnectAsync` for one server generation. It connects to that generation's socket, or
  throws the external provider's model-unavailable exception when the generation is no longer current. The endpoint
  identity carries the generation, so a new server rebuilds the HTTP stack and a pooled connection to a dead socket is
  never reused. The existing endpoint and secret-echo guard handlers stay in the stack.
- There is no API key. Only processes of the same user can enter the 0700 directory, and they can already read the
  child's environment; the server's `/health` is unauthenticated regardless.

Only the process this engine spawned can be bound at a fresh per-generation path inside the verified directory, and no
prompt is sent before the lease for that generation is ready. A stale or foreign listener cannot hold the path, there is
no port race, and the probe service cannot reach the server.

Rejected alternatives:

- **A per-install loopback port plus an API key.** The node does not own a loopback port: a stale or foreign process
  can hold it between start attempts, the key would be sent to whatever listens there, and `/health` answers anyone.
- **Abstract sockets.** Any process in the network namespace can reach them; a filesystem socket inherits the
  directory's permissions.

### 3. The runtime is a locked, separate environment, installed by staged swap under a cross-process lock

- **Profile.** `tools/vllm/pyproject.toml` and `uv.lock`, shipped as content like `tools/compute`. It requires the
  shared CPython minor (`ManagedPythonPins.PythonMinor`), pins `vllm==0.34.0` with torch from the cu130 index, and
  locks FlashInfer's prebuilt kernel wheels (`flashinfer-cubin`, `flashinfer-jit-cache`) from FlashInfer's own index,
  for Linux x86_64 only. **Kernels are locked or the install is unsupported**: there is no fallback to vLLM's
  unpinned kernel download.
- **Layout.** The environment is machine-global under `RuntimeCacheDirectory.Resolve()/vllm-runtime/`: `venv/`, the
  redirected caches `cache/{vllm,torchinductor,triton,flashinfer,cuda,hf,xdg}`, and `installed-vllm-runtime.json`. The lock
  file `vllm-runtime.lock` is its sibling, outside the tree that remove deletes, and is never deleted while hosts run.
- **Lock.** Install, update and remove take the lock exclusively with a short bound and refuse while it is held ("a
  vLLM server on this machine is using the runtime"). Every running server, and so every load test, holds it shared
  from before spawn to a verified exit (`IVllmRuntimeService.AcquireUseLockOrNull`), so no host can swap the
  environment under a live server. That lock is the install's only admission: an install takes no GPU admission,
  because nothing can run from the environment while it is held.
- **Staged swap**, the compute precedent of ADR 0016 §3: `uv sync --frozen` into `venv.staging/`; verify by running the
  staged interpreter with a fixed `-I -c` string (vLLM and CUDA versions, CUDA availability, `import flashinfer`);
  write the record into the staged tree, rename `venv/` to `venv.backup/` and `venv.staging/` to `venv/`; replace the
  record atomically (the commit point); delete the backup. Recovery under the lock keeps a live tree only when the
  record names it, and otherwise renames the backup back; a failure before the swap keeps the old environment in
  service. The next install runs that recovery before its prerequisite check: restoring takes renames only, so it runs
  even when free disk refuses a new install (the install then reports done without installing), and the card keeps
  Install enabled for `RepairRequired`. Until it runs, a live tree whose own record is not the committed one, or
  exists and cannot be read, reads `RepairRequired`, and no server or load test starts from it; only a tree with no
  record at all and no parked backup counts as one from before the tree record existed.
- **Identity and status** follow ADR 0016 §4: Python minor, lockfile SHA-256 and RID; a differing shipped lockfile
  reads `UpdateRequired`; reading status never provisions but re-reads the record, since another host may have changed
  the machine-global runtime. Update is a reinstall against the new lockfile. Remove
  deletes `vllm-runtime/` only: downloaded models stay, and the shared uv store is never pruned.
- **Prerequisites** (`VllmRuntimePrerequisiteProbe`): Linux x64, exactly one NVIDIA GPU (two or more read
  `Unsupported`, "multi-GPU nodes") and a driver at or above the CUDA-13 floor (major 580) decide support; free disk
  (24 GiB, the measured environment plus update headroom), the shipped lockfile and a C compiler (vLLM compiles against
  `Python.h`) are further install prerequisites. The probe records the GPU UUID that the server is later bound to. The
  disk need is shown before install: about 19 GB, up to about 29 GB when the uv cache sits on another filesystem and
  files are copied rather than linked.
- **Placement.** A new `Providers.Vllm` project owns install, the probe, the argument builder (the only place vLLM flag
  names appear), the serve environment, the socket directory and the supervisor (`IVllmServerSupervisor`: start a
  generation with an exit callback, stop a generation, and `DescribeLaunch`, the launch with node paths replaced by
  placeholders). `VllmGpuMemoryUtilization` is the one formula for the memory share, read by both the builder and the
  coordinator's footprint. It references `Providers.Abstractions`,
  `Providers.ProcessSupervision` and `Providers.Python`, two new reviewed sibling edges registered in
  `LayerDependencyTests`. `Client.Application` owns the catalog, model store, downloads, load test, coordinator and
  managed registrations.

Rejected alternatives:

- **Share the training environment.** Training pins torch 2.13 on cu129 and excludes cu130 for a bitsandbytes ABI
  reason (ADR 0005 §1); vLLM 0.34.0 needs torch 2.14 on cu130. One environment cannot hold both.
- **An unpinned kernel download at first start.** It is an unreviewed network fetch on the serving path and makes two
  nodes with the same lockfile run different kernels.
- **Sync in place, or serialize with an in-process semaphore.** An in-place failure leaves no working environment, and
  a semaphore cannot see a second host or checkout sharing the machine-global store.

### 4. Models come from a static catalog, download staged and hashed, and are offered only after a per-node load test

- **Catalog.** `VllmCatalog.Entries` is a static table with two entries, both NVFP4 and therefore Blackwell-only:
  `RedHatAI/Qwen3.5-9B-NVFP4` and `nvidia/Gemma-4-26B-A4B-NVFP4` (vision), each pinned to a 40-hex revision with its
  license, download size, GPU and host memory need, minimum compute capability, context length, sequence limit, parsers,
  flags, declared capabilities and sampling defaults. A test asserts the repo grammar, the revision, a non-empty
  license, known parsers and that the argument builder never emits `--trust-remote-code` for any entry. The card shows each
  entry's license before download.
- **Download.** The node reuses the Hugging Face base-checkpoint store with an opt-in flag that adds the serving files
  (processor, chat-template and quantization configs); Training's download stays byte-identical. A repo whose
  `config.json` declares `auto_map`, or that holds any weight file other than safetensors, is refused. Files land in
  `<models>/vllm/<org>--<repo>/<revision>.partial/`; every file is hashed against the manifest's LFS SHA-256 (which also
  covers the length-only reuse of a resumed file), the directory is renamed to `<revision>/`, and the record is written
  atomically with an artifact digest (SHA-256 over the sorted `path:sha256` list) and each file's size and modification
  time.
- **Containment.** Paths derive from catalog constants, never from input, and must resolve under `<models>/vllm/`. Any
  symlinked directory component or file is refused on create, reuse, start and delete. Before a start, every file's size
  and modification time must equal the record, or the start refuses with "The model's files changed since they were
  downloaded. Delete and download it again, then verify."
- **Records.** `vllm-models.json` in node data, written atomically: state (`Downloading`, `Downloaded`, `Deleting`),
  the artifact digest and files, the verification (key, time, whether a thinking budget is supported) and the last
  failure. The **verification key** (`VllmLaunchIdentity.ComputeVerificationKey`) is a SHA-256 over the catalog's launch values
  (pin, served name, limits, GPU share, parsers, switches) and capabilities (which pick the load-test steps), the launch spec (`IVllmServerSupervisor.DescribeLaunch`: the builder's arguments
  with node paths replaced by placeholders, and the serve environment's names), the artifact digest, the runtime
  lockfile digest and the GPU UUID. Any change resets verification. Sampling defaults are deliberately left out: they
  travel per request, so a sampling change keeps existing passes.
- **Concurrency and recovery.** A per-model lock serializes download, verify, start and delete, and none of them waits
  for it: each refuses at once while it is held ("a download, verification or delete of this model is running"). It
  includes a cross-process lock at the shared repo/revision path (`<models>/vllm/<org>--<repo>@<revision>.lock`), since
  nodes with their own records may share one models directory; the download check runs under it. The
  start check runs under it; the load test takes its server lease first and the lock only to record its outcome.
  Delete works on any platform, so an operator can reclaim the disk on a node that cannot serve; the card lists every
  recorded model with its Delete on an unsupported node, and offers Download and Verify only on a supported one; a
  `Deleting` row offers Retry delete, which calls the same idempotent delete.
  Delete stops a serving model (refusing while it is busy), marks the record `Deleting` with the one directory it owned
  (published or staging), unprojects it and forgets its map row, allow-list entry and default (§1), renames that
  directory aside and deletes it, then drops the record only once the forget completed (or was `NotOurs`) and the files
  are gone; a failed forget keeps the `Deleting` record and fails the delete, so a repeated Delete or the next start
  retries it, and the startup replay forgets before it drops the record. A sibling it does not name survives. Only a
  download into a store with no records creates the models root; with records, a download while the root is missing is
  refused as offline, the downloaded model included, and a lock never creates it, since a root created on an unmounted
  volume's mount point would vanish under the remount. A start while the root is missing is refused as
  offline (`VllmServerStartFailure.Busy`, so a verify keeps its pass) after the missing-files rescan, so the registry
  stops offering the model at once; a delete of a recorded model is refused as offline too; the records stay. A first
  delete of a downloaded record whose tree lacks the record's owner marker (restored without `.xe-owner`, say) is
  refused before it records `Deleting` or forgets anything, so the record, routing and files stay. Startup finishes a `Deleting` record only at the tombstone name the
  engine generates inside the repo directory and keeps a `.partial` for resume. It never drops a `Downloaded` record or
  its verification because its files are absent: a listing cannot tell a deleted directory from an unmounted volume,
  a missing root or an empty mount point. A record counts as present only while every recorded file exists (an
  existence check of the recorded list, never a hash), so an empty or partly restored directory is absent too; files
  that are present but changed keep the start check's changed-content refusal. Such a record reads `Missing`
  (`VllmModelRowState.Missing`, computed at startup, on every status poll, start and record write, never stored): it is
  not offered, a start is refused `Busy` so a verify keeps its pass, and the card shows "Files missing" with Delete. Any
  change in that missing set, whichever of those triggers found it, refreshes the registry and runs the managed
  reconcile (`RefreshManagedAsync`), so chat and the card agree. Once the files return, the next poll, start or record
  write offers it again under its intact verification key. Only the operator's Delete removes the record. A record whose
  repo or revision differs from the catalog's current pin (a release that bumped the pin under the same id) reads
  `Superseded`: it is not offered, Download refuses it ("delete it first"), and Delete removes the recorded revision. It
  checks the recorded pin (the catalog's repo grammar and a 40-hex revision, containment under the models root, no link,
  the generated tombstone name) before it records `Deleting` or forgets anything, takes the model lock at the recorded
  pin, and moves only a tree carrying the record's owner token; then the new pin downloads. A
  `Downloading` record is dropped only when a directory at its recorded pin proves a crash or another owner (a published
  tree, or a staging it did not mark) and its own marked staging is not there, whatever the current pin holds;
  otherwise it stays `Interrupted` (`Superseded` after a pin bump). A root or repo directory that cannot be listed keeps every
  record and offers nothing until a restart finds it again. Every model action and the status probe wait out a store
  reconcile in flight, which reads as errored until its recovery finishes. A download resumes only a `.partial` its `Downloading` record
  owns: the record's owner token is written into the staging, carried through publish into the published tree and its
  record, and startup drops a `Downloading` record whose staging another record marked. A delete replayed at startup
  moves its directory only when that directory carries the record's token, so a tree another node published at the
  freed path survives; a record from before the token moves nothing on replay. A delete retried through the API on a
  record already `Deleting` is a replay too: only the transition into `Deleting` is a first pass. A directory with no record is
  **reported** on the card, never removed; a recorded pin's repo directory, a renamed repo's included, is checked child
  by child, so an owned revision is never reported. The list is re-read (a listing, no hashing) on every status poll and
  record write, so a directory this node has since recorded leaves it without a restart. An unreadable records file projects nothing, shows an error, and deletes
  nothing.
- **Load test.** A model is offered only after a load test on this node passes. Under a coordinator lease (§6) it sends
  direct requests over the socket: a short non-streamed chat with non-empty content; a required tool call when the entry
  declares tools; a data-URI image when it declares vision; the thinking switch both ways when it declares one. When an
  entry is a budget candidate, a turn with a small `thinking_token_budget` must succeed and stay within the bound
  against a control without one, read from the server's reported reasoning-token count; a 400, a missed bound, no
  reported count, or a budget request that times out or answers unreadably records "budget unsupported" and is **not** a
  load-test failure (the caller's own cancellation still ends the run). Only a supported budget is projected
  as the model's `ThinkingBudget` declaration. A pass records the verification and refreshes the projection; a failure
  records the step and a sanitized stderr tail. Verify answers the typed 409 `busy` while the server starts another
  model or serves one for a turn; a run that meets that server anyway records why on the row and keeps an earlier
  verification. So does a run whose start other work refuses before anything is spawned
  (`VllmServerStartFailure.Busy`: the GPU gate, the load admission, the free GPU memory, the runtime or the model lock):
  no request ran, so the model stays verified and offered, and the node default it backs stays.
- **Projected values.** A managed model's descriptor carries the catalog's context length, tools, vision, reasoning,
  thinking switch and sampling defaults; it never reads the operator store.

Rejected alternatives:

- **Operator-entered repositories.** Free-form repos need a trust and compatibility story of their own (remote code,
  pickles, unknown parsers and footprints); they are a later decision.
- **A remote catalog.** It would let a network answer change what the node offers; a catalog change is a reviewed
  source change, like a lockfile bump.
- **Trusting a repo's declared capabilities.** Budget support depends on the reasoning parser, and a model card does not
  prove a tool parser or vision path works on this node, driver and lockfile. The load test proves it.
- **Deleting unrecorded directories at startup.** Without a record the node cannot tell an interrupted publish from
  data it does not own, another node's sharing the models directory included; reporting asks the operator to use that
  node's Delete or a separate models directory, and a hand delete only when no other node uses it. Deleting could cost
  them data.

### 5. One server, supervised from the shared process-supervision primitives

- **Launch.** `<venv>/bin/python -I -m vllm.entrypoints.cli.main serve <dir> …` in its own process group with a pidfd
  (group TERM, grace, group KILL). The interpreter is launched directly so the receipt's executable path resolves to the
  same file as the process's `/proc/<pid>/exe`.
- **The launch receipt is required.** A start whose receipt cannot be recorded kills the group and fails ("could not
  record the vLLM process"). The vLLM startup reaper is receipt-only (no binaries root): it kills the group of a
  process its receipt still identifies (pid, start ticks, boot id and executable realpath) and never reaps by binary
  path.
- **Readiness** races `GET /health` over the socket against process exit with a five-minute budget, below the GPU
  load-admission wait of ten minutes. Compile caches persist under `vllm-runtime/cache`, so a timed-out first compile
  says "first start timed out; compile caches are kept; retry".
- **Failure tail.** The stderr tail is sanitized and classified as "insufficient GPU memory" (known substrings) or
  "failed to start".
- **Exit.** When the leader exits, the supervisor kills the group and waits until the group is seen empty. Only that
  counts as a **verified** stop. Exit callbacks carry the server generation, and a stale generation's callback is
  ignored. Host shutdown tree-kills.
- **Environment, built from empty.** `PATH` names the venv and the system binary directories only; `HOME` and `TMPDIR`
  are private 0700 directories beside the socket (short, for the IPC and rendezvous paths); every cache variable,
  `XDG_CACHE_HOME` included, points under `vllm-runtime/cache/`; Hugging Face and transformers are offline;
  telemetry and usage statistics are off; user site-packages are ignored; `CUDA_VISIBLE_DEVICES` is the probed GPU
  UUID, so probe and launch see the same device. `LD_LIBRARY_PATH` is set only to the WSL driver directory, and only
  when that directory exists and holds `libcuda.so.1`. No other variable passes, so `PYTHONPATH`, `HF_ENDPOINT` and
  vLLM's development and runtime-LoRA switches cannot reach the server, and no secret exists to leak into a tail.
- **Flags.** The builder always emits the socket, the served model name, the context length, the sequence limit, a
  computed GPU memory utilization, `--allowed-media-domains xe-media.invalid` and the entry's parsers and switches
  (`--enable-auto-tool-choice` with a tool parser; `--disable-flashinfer-autotune` for both NVFP4 entries). It never
  emits `--trust-remote-code`, `--host`, `--port`, `--api-key`, `--allowed-local-media-path` or a LoRA flag.

Rejected alternatives:

- **Launch the `vllm` console script.** It is a shebang script, so the recorded executable would not be the process's
  executable and a receipt could never be matched.
- **Reap by binary path.** The interpreter is the shared uv CPython, which training and `run_python` also run; a path
  reap would kill them.
- **A best-effort receipt.** An orphan left by a host death would hold GPU memory with nothing able to find it.
- **Inherit the host environment and strip known variables.** A denylist misses the next variable vLLM or a library
  starts reading; an allowlist from empty cannot.

### 6. vLLM is a GPU device tenant, reserves its footprint only after winning the load ticket, and never latches demand

- **Coordinator.** One `VllmServerCoordinator` owns the server: `Stopped`, `Starting`, `Ready` with a lease count,
  `Draining`, and `StopUnverified`, with every transition under one lock that is never held across an await. A lease
  counts from the moment it joins, so a caller waiting on a `Starting` server holds one; the start runs detached from
  every caller's token and is cancelled only when its last waiter leaves; from that moment no caller joins it, and a
  new one waits it out and starts afresh. A lease for a different model while the
  server is starting, or ready with a lease held, fails at once with `ManagedModelBusyException`, so a nested sub-agent
  on another managed model cannot deadlock its parent; a different model on an idle server drains it and starts fresh.
  An idle server stops after 15 minutes (`VllmServerCoordinator.DefaultIdleTimeout`); the operator's Stop is refused
  while leases are held, during a start too, unless forced. A cold start's preflight counts as a lease: status reads
  it as `Starting` with one lease, so a plain Stop during it answers busy. A Stop that acts refuses every request
  already waiting on a preflight, a drain or a winding-down start ("The vLLM server was stopped before it became
  ready."). A process that comes up after a Stop (or the last waiter's departure) decided to end its start is
  drained, never published, and the Stop awaits that verified teardown. At most one server runs.
- **The turn lease.** `LocalRuntimeWarmer` acquires the lease for an engine-managed model before the stream-idle
  watchdog arms (a cold start takes minutes), and `InvocationRunner` opens `ManagedExternalLeaseScope` with it, an
  `AsyncLocal` keyed by model id that owns the lease to the end of the turn: tools, retries and stream disposal. A send
  inside the scope uses that lease's generation and never acquires, so a server gone mid-turn fails the send at connect
  instead of restarting under the watchdog; a same-model sub-agent shares it; the fast-model retry gives it back
  before taking its own. A send outside any turn (a draft, an evaluation, a direct inference) takes a request-scoped
  lease from `IManagedExternalEndpoint.AcquireAsync` for that send.
- **The tenant class.** The server holds a shared `IGpuWorkGate` admission of the new kind `GpuWorkKind.VllmServer`
  from start to a verified stop, and registers with `GpuIdleHolderBroker` as a **device tenant**. Each server generation
  is its own tenant object, so a demand reaching an old generation can never stop its successor. Bare demand
  (`RequestPreemption`, raised by every llama ensure through the runtime-mutation lease gate and by gate refusals) never
  reaches a tenant, so an embedder, reranker or chat ensure never evicts vLLM. Explicit waits (`WaitForReleaseAsync`)
  do: an idle tenant stops and is awaited; a starting or busy tenant answers "no" at once. A tenant never latches a
  demand. The ADR 0005 amendment of 2026-11-28 states this for every GPU path.
- **Start order.** Take the shared runtime lock (§3) and confirm the runtime is ready; run the start check under the
  model lock (§4); take the shared gate admission while the tenant is **not yet registered**, so its one retry can
  evict an idle Model Lab worker and can never wait on itself; register the tenant; acquire the GPU load-admission
  ticket; **then** check and reserve the footprint against a forced-fresh raw hardware profile under the
  pending-footprint ledger's decision lock (`ICapacityService.TryReserveFixedFootprintAsync`, whose default interface
  member refuses, so only `CapacityService`, which can measure the GPU, reserves). The check refuses when the GPU probe
  is indeterminate, the vendor is not NVIDIA, or free VRAM is unknown, and refuses with the needed and free bytes
  when the footprint does not fit; it never evicts and never waits under the lock. Spawn and readiness follow; at ready the ticket and the reservation are released and live free VRAM nets vLLM out from then
  on. A failure at any step kills verifiably and releases everything in reverse order.
- **Footprint.** The memory utilization passed to vLLM (`VllmGpuMemoryUtilization`) is the entry's GPU need over the
  card's total, rounded up to a hundredth and refused above 0.95; the reservation is that share of the card plus 1 GiB
  of CUDA context, and the entry's host memory need. A model above 0.95 of the bound card is not offered, and Verify
  refuses it as unsupported.
- **Unverified exit.** When the group cannot be seen empty, the coordinator moves to `StopUnverified`: the receipt
  stays (so the startup reaper finds it after a crash), the gate admission and the tenant registration stay (so
  exclusive work refuses, naming vLLM as stopping), and new starts are refused. A start that fails with an unverified
  kill ends there too. A Stop retries the group kill and moves to `Stopped` once it is verified.
- **llama.cpp's fit.** llama's `--fit on` sizes against physical free VRAM at its spawn and can exceed its ledger
  booking. That is safe against vLLM: vLLM reserves only while holding the load ticket, so no llama spawn overlaps its
  allocation, and a llama decision taken during vLLM's load sees vLLM's reservation in the ledger. A llama fit after
  vLLM is ready may leave less headroom than its booking, which is the existing over-booking warning.

Rejected alternatives:

- **vLLM as an ordinary idle holder.** Every llama ensure raises bare demand; the first embedding of a knowledge-base
  turn would stop the server that turn is talking to.
- **Register as a tenant only at ready.** A demand during the one-to-two-minute start would find nothing to ask and
  then collide with an allocation already under way.
- **Latch demand, as a busy Model Lab job does.** The server would stop at its next idle point for a demander that had
  already given up, and the next turn would pay a cold start for nothing.
- **Reserve before the ticket.** The fit would be computed against memory that the load in front of it is about to
  take, and the caller's own bytes would be counted twice.
- **Read the effective device profile.** llama's CPU fallback erases the GPU from it, so vLLM would see no GPU.
- **Automatic eviction between llama and vLLM.** Either direction can stop a model a user is talking to, for a model
  they asked for second. Both runtimes refuse on memory with numbers instead, and the operator ejects or stops.
- **An exclusive admission for vLLM.** It would refuse every image job, benchmark and dataset run beside an idle server.

### 7. Security, network and licensing

- **Transport.** The socket of §2; no TCP API listener exists. The engine core still listens over TCP: torch's gloo
  CPU process groups, which vLLM creates even for one GPU, each bind a listener, and gloo has no Unix-socket
  transport. Unpinned they bind the hostname's address (often `127.0.1.1`, on some hosts a LAN address), so the serve
  environment sets `GLOO_SOCKET_IFNAME=lo` and they bind `127.0.0.1` only. Loopback is not a uid boundary, so another
  local user can reach them. The opt-in live test asserts that no listener of the server's process group is bound
  anywhere but loopback.
- **No remote code.** The catalog schema cannot express it, the argument builder never emits it (tested per entry),
  and download refuses `auto_map` and pickled weights.
- **Offline is configured, not OS-enforced.** The server keeps normal network access. The configured guards are:
  Hugging Face and transformers offline; telemetry and usage statistics off; kernels locked in the environment; and
  remote media refused by the server itself: vLLM checks an `http(s)` media host only against a non-empty allowlist,
  so naming one unresolvable domain (`--allowed-media-domains xe-media.invalid`) refuses every remote fetch while
  `data:` URIs still decode locally, and `file:` is never enabled. The client also refuses a managed request carrying
  any other media URI before it leases the server (`ExternalProviderRequestRejectedException`), so nothing is sent.
  A live round samples the server's connections during
  start and chat. Network-namespace denial is deferred,
  and docs say "configured offline", never "enforced".
- **Licensing.** vLLM and FlashInfer are Apache-2.0, PyTorch is BSD-3-Clause, and the NVIDIA CUDA wheels are under
  NVIDIA's terms. All are fetched by the user's machine from the locked indexes and never redistributed; `NOTICE` §3
  gains one line. Model weights are the user's download under each entry's license (`NOTICE` §5); both v1 entries list
  Apache-2.0, shown on the card before download.
- **Dependency updates.** The `tools/vllm` lockfile gets a grouped Dependabot entry like training's; a bump is a
  reviewed lockfile change that resets every model's verification through the key of §4.

Rejected alternatives:

- **OS-level network denial now.** A network namespace needs loopback handling for the server's own IPC and is
  untested on the supported Linux environments; shipping it unproven would turn "configured" into an unverified
  "enforced".
- **`--trust-remote-code` for models that need it.** It runs Python from the model repository inside the node's user
  account; such models are out of scope.

## Consequences

- **A second inference runtime with a large, slow first install.** About 19 GB and several minutes of download, one
  explicit operator step after seeing the disk need. A first server start compiled for about two minutes and later
  starts took about a minute (spike, 2026-11-28); an idle server stops after 15 minutes, so a cold turn waits that long
  behind a loading phase.
- **The catalog is the product's coverage.** Two Blackwell-only entries in v1. Every addition is a reviewed source
  change with a pinned revision, a measured footprint and a live verification; the card says "needs Blackwell" on
  older cards.
- **Qwen3.5 samples with its card's precise thinking preset** (temperature 0.6, top_p 0.95, top_k 20, presence
  penalty 0): the general preset's presence penalty turned long answers into word salad. Long outputs on this model can
  still rarely fall into a repetition loop, about 1 in 40 long essays in measurement.
- **No automatic eviction between llama.cpp and vLLM.** On a card that cannot hold both, switching runtimes needs a
  manual Stop or eject; the refusal states the needed and free memory, and a llama refusal names the vLLM server.
- **A busy vLLM makes exclusive GPU work wait or refuse.** Export and Model Lab refuse naming vLLM, queued training and
  evaluation stay queued, an image job refuses as busy, and whisper loads beside it. An idle vLLM yields to all of them,
  and a training runtime install evicts an idle server as a side effect.
- **One more lockfile with a hardware coupling.** vLLM, torch, the CUDA index and FlashInfer move together; a bump is
  deliberate, re-verifies every model and needs a live round, like the training lockfile under ADR 0005.
- **Offline is a configuration claim.** Until namespace denial lands, a compromised or misbehaving server process can
  reach the network like any process of the user.
- **The external provider grows a managed path.** `EngineManaged`, the generation-bound connect callback and the turn
  lease are new branches in a shared client; non-managed requests must stay byte-identical, and tests pin that.
- **Managed failures carry their own words.** The invocation failure classifier maps a busy server
  (`ManagedModelBusyException`) to `InsufficientCapacity` and a failed or refused start to `ModelLoadFailed`, each with
  its user-safe message; a `spawn_subagent` call returns either as a tool error the parent model can read. A
  reserved-slug collision is logged and flagged on the Node Settings card.

## Non-goals

Operator-entered models; an unpinned kernel download; audio input; SGLang or another serving runtime; a registry or
model hub; MoE-specialized runtimes; multi-GPU nodes; Windows, macOS and arm64; automatic eviction between llama.cpp and
vLLM; two managed models at once, or a nested sub-agent on a different managed model; a managed model as an evaluation
judge while an exclusive evaluation run holds the GPU (refused, naming the run); vLLM in the Loaded Models view;
free-form flags; LoRA; a remote catalog; an idle-time node setting; restart loops; OS-enforced network denial.

## Relationship to other records

- **ADR 0004.** Unchanged. vLLM is a host process with a uv-managed environment, like `llama-server` and the training
  runtime; no container and no daemon is on the inference path.
- **ADR 0005.** Decision §2 is amended (2026-11-28) to add the device-tenant class beside the exclusive holders and the
  idle Model Lab holder. §1 and §3 are untouched; training's cu130 exclusion stays a training fact.
- **ADR 0012.** The supervised-runtime pattern is copied, not extracted: vLLM takes the shared load admission for its
  start window, as whisper does, and no existing supervisor is refactored.
- **ADR 0016.** Amended (2026-11-28) to allow a second torch stack as a separate feature environment. §6 holds: no agent
  tool installs packages or names the `vllm` profile.
- **ADR 0026.** Adds operator-added models and amends this record as below.
- **ADR 0027.** Supersedes §1: the engine runtime provider serves managed models as `rt:vllm/<id>`, as amended below.

## Amendment 2026-11-28: operator-added models (ADR 0026)

**Status:** Proposed, with [ADR 0026](0026-operator-added-vllm-models.md).

The operator decided to let the node serve Hugging Face safetensors repos beyond the catalog, on any GPU vLLM runs
them on. ADR 0026 records how; this amendment changes the parts of this record that excluded it.

- **§3 Prerequisites.** `VllmRuntimePrerequisiteProbe` also reads the GPU's compute capability and refuses one below
  8.0 (`MinimumComputeCapability`): bf16 needs Ampere, and no model the runtime serves runs below it, so an install
  that could never serve is refused up front. A capability that is not `major.minor` is a failed query, not
  `Unsupported`. A model's own minimum stays per entry; `VllmLaunchIdentity.UnsupportedReason` names it generically
  ("needs compute capability X.Y or newer; this GPU reports A.B"), no longer as Blackwell.
- **§4 Catalog.** The static catalog stays, unchanged, at 12.0. Beside it the store serves operator-added models whose
  definitions live on their records (`VllmModelRecord.Custom`); every place that enumerated the catalog enumerates
  catalog and added models together. The records file is schema 2 (always written; schema 1 still read), with
  structural rules whose violation makes the whole file unreadable and a per-row `Invalid` state (ADR 0026 §8).
- **§4 Download.** For every model, catalog entries included, the non-weight files are downloaded and hash-checked
  before any weight request, every file is held to its declared size before each write, and the free-disk check
  includes the downloader's margin. A `Downloading` record whose published tree carries its owner marker (a crash
  after publish) is kept, and its next download hashes that tree against the manifest and records it without a
  transfer.
- **§1 and §4 ownership.** `IManagedExternalRegistrations.OwnsWireId(string)` replaces the catalog id set: a catalog
  id or an exact custom-id pattern match (ADR 0026 §8), recorded or not.
- **§4 rejected alternative "Operator-entered repositories"** is withdrawn. Its trust and compatibility story is ADR
  0026: a pre-download check against a committed support snapshot, an explicit quantization table, a calibrated
  estimate, family parsers and the same per-node load test.
- **Non-goals** no longer list operator-entered models.
- **Consequences, "The catalog is the product's coverage"**, now reads: the catalog is the reviewed, pre-measured set
  (two Blackwell-only entries), and operator-added models extend coverage to what passes ADR 0026's check on this
  node's GPU, Ampere or newer.

§2, §5, §6 and §7 are unchanged; ADR 0026 adds its own untrusted-content residual to §7's posture.

## Amendment 2026-11-30: engine runtime provider (ADR 0027)

**Status:** Proposed, with [ADR 0027](0027-unified-model-runtimes.md).

The operator decided that one engine provider serves every model the node runs on its own runtimes, with one id
scheme, one runtime contract and one models surface. ADR 0027 records how; this amendment changes the parts of this
record that it replaces.

- **§1 is superseded.** Managed models are served by `EngineRuntimeModelProvider` through `VllmServing` as
  `rt:vllm/<id>` (`provider` `engine`, `runtimeId` `vllm`), offered while the runtime is ready, the record is
  `Downloaded` and its verification matches the current launch key. The projected connection, `EngineManaged`,
  `IManagedExternalRegistrations`, the reconciler's managed rows and `ForgetManagedModelAsync` are gone; nothing is
  projected into the external provider, and its health, probe and settings paths have no managed branch. The managed
  half of the external chat client moved into `ManagedSocketChatClient` with the same socket dial, image guard,
  generation pinning, lease and request options.
- **Allow-list and defaults.** The `rt:vllm/` entries of the tool allow-list are a serialized whole-set sync from the
  offered listing (`ToolCapableModelRegistrar.SyncRuntimeAsync`) on the store's change hook. A delete clears a node
  default or keep-warm pick equal to the model's routing id (`ModelReferenceCleaner`).
- **The reserved slug.** `xe-vllm` stays reserved for new connections. An id `ext:xe-vllm/<id>` is a stale reference:
  refused with the shared re-select text and the suggestion `rt:vllm/<id>`, never routed. A legacy connection stored
  under the slug no longer routes; the reconciler keeps `ext:xe-vllm/…` ids while no stored connection holds the slug
  and logs a rename warning while one does.
- **Admission at the grant (§4 and §5).** `VllmServerCoordinator.AcquireAsync` grants a serving lease only on a
  generation whose launch key equals the model's stored passed verification at the moment of the grant, for the
  initiator and every joiner; a target preflight outside the coordinator lock refuses the model's own reasons (not
  verified, busy, runtime not ready, start refused) before any other model's idle server is drained. Only the load
  test acquires without the match. `TryAcquireReady` grants a lease on an already Ready, verified generation of the
  model without starting or draining anything (prompt tokens).
- **Routes.** The `vllm/*` routes are replaced by the runtimes family (ADR 0027 §11); the runtime card in Settings shows
  status and management, and models are added on the Models page.
- **Rejected alternative "A new `ILocalModelProvider` with `vllm:` ids"** is withdrawn: ADR 0027 adds one engine
  provider for every runtime, and the OpenAI-compatible client is kept as `ManagedSocketChatClient`, not duplicated.

§2, §3, §5, §6 and §7 are unchanged: the node-private socket, the locked environment, one supervised server, the GPU
device-tenant class and the security posture stand.

## Amendment 2026-12-20. Retain complete vLLM environments

Section 3 still governs the shipped environment and its recovery. The [runtime selection contract](0027-unified-model-runtimes.md)
also permits exact, signed environment profiles. Replacing only the vLLM wheel would leave torch, CUDA, FlashInfer,
the generated support data and the serving contract out of sync.

- Import bounded metadata offline. The release owner signs the catalog. Only a public verifier already trusted by the
  host can authorize it. A production host without keys continues to offer the bundled lock and refuses imports.
  Never accept a key from the document or a request. Keep the highest sequence and cumulative revocations outside
  the removable environment directory. A binary rollback must preserve that policy.
- Derive a local frozen project from the exact signed wheel set. Check the managed interpreter and uv, approved
  origins, wheel hashes, expansion limits and target platform. Resolve no dependencies at launch. Validate the installed
  distributions, imports and GPU before publishing. Retain verified wheels for offline repair and account for their
  disk use. The operator instructions cover [profile qualification and trust](../../tools/vllm/README.md).
- Each imported digest owns its own virtual environment at the final path. Moving it can break interpreter references.
  Keep a separate installer lock during preparation. Require exclusive use for activation and removal. Writers take
  installer, runtime and catalog locks in that order. Catalog import needs only its own lock. Check the current
  generation, profile eligibility and revocations under that lock before replacing the active record.
- Store the original signed evidence beside each verified environment. Expiry or omission from a newer catalog
  prevents new installations from that evidence. Existing verified installations remain usable unless revoked.
  Revocation blocks new grants and stops an affected server on the importing node. Other nodes reread policy at
  admission and every ten seconds while idle. They allow in-flight leases to finish before draining. An interrupted
  replacement cannot use the old receipt while its installation marker exists. Offline nodes learn revocations only
  when the operator imports them.
- Full content checks protect installation and switching. Linux metadata stamps reduce repeated checks on cold
  starts. Rehash changed files as a complete environment before use. A local attacker who can rewrite the host,
  receipts and policy together is outside this boundary.

The one-GPU rule, private serving socket, model store and operator-initiated downloads still apply. The adapter
supports only the declared wheel formats, GPU targets and managed toolchain. A new ABI can require an XE update.
