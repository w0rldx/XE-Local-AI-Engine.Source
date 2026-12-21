# ADR 0027: One engine provider serves every node-run model through a runtime contract, addressed by `rt:` routing ids

- **Status:** Proposed — operator decisions of 2026-11-29: one new provider kind replaces the `llamacpp` provider and
  the projected `xe-vllm` registration, with new model ids; a typed launch-option schema per runtime replaces raw
  llama-server arguments; a per-node load test for every runtime (optional badge for llama.cpp, gating for vLLM); the
  contract with llama.cpp and vLLM, one models surface, runtime cards as status and management, and Direct inference on
  capability flags; no migration of any kind, with downloaded model files always kept; Simple mode shows Ready runtimes
  only; vLLM token probabilities and prompt tokens this round; per-model `threads` / `threads-batch` as launch-policy
  inputs on every llama.cpp build. The implementation has landed and this record describes it as built; the operator
  accepts it at review.
- **Date:** 2026-11-30
- **Scope:** How the node names, routes, trusts, lists, adds, configures, verifies and serves the models it runs on its
  own inference runtimes (llama.cpp and the managed vLLM runtime), what happens to references stored under the old
  ids, and the contract a later runtime implements. Operator OpenAI-compatible connections (`ext:` ids) and cloud
  providers keep their behaviour except where §4 reserves the `rt:` prefix against them. sd-server, whisper-server and
  Model Lab's PyTorch worker are out of scope (see "Later adopters").
- **Authority:** The operator decisions above. Adding, downloading, verifying, configuring and deleting a model, and
  installing a runtime, stay the operator's acts; the node never rewrites a stored reference, never picks a substitute
  model and never downloads because of a stale value.
- **Supersedes:** [ADR 0025](0025-managed-vllm-runtime.md) §1 (managed models as a projected external registration).
  ADR 0025 §2–§7 stand, amended by this record's §6 through a
  [dated amendment](0025-managed-vllm-runtime.md#amendment-2026-11-30-engine-runtime-provider-adr-0027).
- **Amends:** [ADR 0026](0026-operator-added-vllm-models.md) §8 (ids and ownership), through its
  [dated amendment](0026-operator-added-vllm-models.md#amendment-2026-11-30-runtime-routing-ids-adr-0027).

## Context

Before this record the node served its own models through two unrelated shapes. llama.cpp was an
`ILocalModelProvider` named `llamacpp` whose models carried bare names (`unsloth/Qwen3.5-9B-GGUF:Q4_K_M`); an
unmapped name fell through `model_provider_map` to it. vLLM models reached chat as `ext:xe-vllm/<id>`, a connection
projected into the external provider (ADR 0025 §1), with its own settings card, routes, allow-list rules and a managed
branch inside the shared external chat client. Each runtime had its own search, add, verification and option story:
llama.cpp took free-form per-model `llama-server` arguments, vLLM took a closed set of overrides; vLLM verified every
model, llama.cpp never did; Direct inference was llama-only through `NodeLocalModelGate`.

The operator wants the engine to be the platform that sets up and serves models through several runtimes (llama.cpp
and vLLM now; later SGLang or a MoE runtime), with one place to find and add a model, runtime cards that show status
and management, and a contract a new runtime implements instead of a new silo. The product is pre-release: a one-time
clean break is acceptable, a migration path is not worth its cost, and downloaded model files (tens of gigabytes) are
never thrown away.

## Invariants

The five rules below are the ones a naive implementation breaks. Each has one choke point and a regression test that
fails without it.

| # | Invariant | Choke point |
|---|---|---|
| I1 | A vLLM serving lease is granted only on a server generation whose launch key equals the model's stored passed verification key **at the moment of the grant**, and a request refused for a reason of the requested model's own never drains, stops or starts a server | `VllmServerCoordinator.AcquireAsync`: the target preflight `PrepareStartAsync` runs outside the coordinator lock before any drain or start; `MayServe` compares keys under the lock on the Ready fast path, at the start and for every waiter when Ready completes; `TryAcquireReady` never starts or drains (§6) |
| I2 | The llama.cpp badge says "verified" only while the launch stamp stored with the pass equals a fresh stamp of the launch inputs normal serving would use now | `LlamaCppLoadTest.CaptureAsync` reads each launch input once into a `LlamaLaunchSnapshot`; the probe spawns the snapshot's arguments through the serving launch policy, and the key is stored only when the first launch candidate on the expected binary became ready with an argument vector matching the snapshot (§9); `LlamaCppLoadTest.IsPassCurrentAsync` compares the stamps, and `LaunchStampAsync` covers the certified key, the in-memory active variant, the executable serving would select (`ILlamaCppBinaryManager.FindSelectedServerPathAsync`), the model's manifest row and live weight (and an adapter's base and an external draft) and both launch option objects whole (`NodeConfigurationIdentity`), read from one non-repairing manifest read; an unreadable manifest, a missing row or file, a selection the filesystem cannot tell or a row short of a complete pass reads not verified |
| I3 | Every key the GGUF registry holds has exactly one routing id `rt:llamacpp/<key>`, and every surface accepts that id under exactly the rule it applies to the bare key | `RuntimeModelId.TryParse` is structural only; acceptance stays per surface (`ModelNameValidator` with its 150-character bound, the 100-character bounds of `LocalModelEndpointValidators` measured on the key, registry membership in the proxy) (§1) |
| I4 | A stale persisted default never selects a provider, a model, a seed substitute or a download | `StaleModelReference.IsStale` classifies the reserved prefix before any cloud-name match; it is evaluated in `ActiveCloudChatClientFactory.BuildSelection` (model-less branch), `FirstRunModelProvisioningService.MayAutoSelectDefaultModel` and `NodeRuntimeSettings.ResolveNodeLocalDefaultModelNameAsync` (§5) |
| I5 | A request or pick that names a runtime model (`rt:` in any case, or the retired `ext:xe-vllm/…` slug) is served by exactly that model or refused; it never becomes a cloud selection, the default or another model | Server: the first statement of `ActiveCloudChatClientFactory.BuildSelection` (`StaleModelReference.IsRuntimeReserved`). Browser: `ChatTurnResolution.ts` `resolveRequestModel` sends a concrete pick unchanged (§4) |

## Decision

### 1. Model ids are `rt:{runtimeId}/{artifactKey}`

- `RuntimeModelId` (Abstractions) owns the grammar: the scheme `rt:`, a runtime id matching `[a-z0-9-]{1,32}`
  lower-case exact, `/`, and an artifact key that is everything after the first `/`. Examples:
  `rt:llamacpp/unsloth/Qwen3.5-9B-GGUF:Q4_K_M`, `rt:llamacpp/my-model:Q4_K_M`, `rt:vllm/qwen3.5-9b-nvfp4`,
  `rt:vllm/custom-<slug>-<8 hex>`. `RuntimeIds` holds `llamacpp` and `vllm`.
- **The parse is structural.** The key must be non-empty and the whole id at most `MaxParsedLength` (1024); there is no
  character rule, so a rescanned key with a space, a slashless import key and the import base `rt` (key `rt:Q4_K_M`)
  all have a routing id (I3). `MaxArtifactKeyLength` is the bare-name bound (150) and `MaxLength` (186) is the longest
  id a validated surface can accept; every holder of a whole id allows at least that.
- **Acceptance stays where it is.** `ModelNameValidator` has an `rt:` branch: parse, then the key passes the bare-name
  rule with its bound unchanged. The four local-model endpoints keep their 100-character bound on the key, measured
  after the runtime separator (`ModelNameRules`). The OpenAI-compatible proxy never ran the validator and still accepts
  a model by registry membership. No bound was raised, so a key a surface refused before is refused under its routing
  id, and a key reachable before stays reachable.
- **Case.** The scheme and runtime id are lower-case exact; `RT:llamacpp/x` and `rt:LlamaCpp/x` are malformed. Keys
  compare exactly as their store compares them; the routing layer folds no case. Only the stale suggestion (text) may
  match a key ignoring case.

Why a scheme: routing and trust decide by inspection without a store read, a stale id is recognisable, and `ext:`
keeps its meaning (operator connections whose locality the registry decides).

### 2. Two id domains, translated at the adapter boundary

- Outside an adapter (settings, agents, workflows, chat, routing, the API and the UI) a model is a routing id. Inside
  (GGUF registry, supervisor process keys, inference profiles, fit records, `llama-launch-fallback.json`,
  `vllm-models.json`, the knowledge-base vector identity, benchmark inputs and judge policies, training links, Model
  Lab experiments) it is an artifact key. The engine parses once (`InferenceRuntimeRegistry.TryFindForModel`) and
  hands each facet the artifact key; nothing slices strings.
- **llama.cpp companion settings are artifact keys.** `SpeculativeDraftModelName` and `RerankerModelName` stay valid
  across the break, are never flagged stale, and their pickers send the listing's `artifactKey`.
- **Safety net.** `HuggingFaceGgufStore` throws when a lookup receives a string that parses as a complete routing id: a
  routing id reaching an artifact store is a bug, never "not installed".
- **Listings** carry the routing id as the model name plus `runtimeId` and `artifactKey`, so the client matches stored
  artifact keys without slicing; a vLLM row carries its catalog name as `displayLabel`.
- **Chat.** `RoutingIdChatClient` wraps every runtime chat client: it clones the options, sends the runtime's wire id
  (llama: the artifact key; vLLM: the record id) and rewrites response and update `ModelId` back to the routing id.
- **Proxy.** `LocalModelProxyForwarder` stays llama-only: it lists every available key as `rt:llamacpp/<key>`, accepts
  such an id by registry membership, rewrites the request's `model` to the artifact key and passes every response
  through untouched (the response names the child's alias, the artifact key). A bare name is a 404 with the shared
  stale text. A request goes to the endpoint on its granted inference lease, not the one the ensure returned; a
  supervised child gone before the grant is re-ensured up to three times (`MaxReEnsures`), then answered with the
  retryable 503 ("The local model runtime is temporarily unavailable. Try again shortly."); a configured external
  attachment, which no lease covers (`ILlamaServerProcessSupervisor.IsExternallyAttached`), is forwarded leaseless.
- **Knowledge base.** `EmbeddingModelResolution` carries `RoutingModelId` (generator calls) and `ArtifactKey` (the
  stored vector identity), so stored vectors stay valid and re-pinning the same model under its routing id never
  reindexes.

### 3. A runtime contract in two waves, and a registry

The contract lives in `Providers.Abstractions/Runtimes/`. Every facet is an `IRuntimeFacet` keyed by `RuntimeId`.

- **Wave 1 (routing).** `IInferenceRuntime` (a `RuntimeDescriptor`: display name, artifact formats, residency class
  `FitEstimatedPool` or `FixedFootprintTenant`, `RequiresTurnLease`, verification policy `OptionalBadge` or
  `RequiredBeforeOffer`) and `IRuntimeServing` (open a chat client or embedding generator for an artifact key, the
  per-model behaviour, the offerable listing, health, warm, unload, delete, runtime info, the turn lease).
- **Wave 2 (setup and lifecycle).** `IRuntimeSetup` (status: state, reason, prerequisites, GPU, install progress,
  installed components, server phase), `IRuntimeManagement` (optional: install, remove, cancel, stop),
  `IRuntimeArtifacts` (search, inspect, add, download, cancel, list), `IRuntimeFit`, `IRuntimeLaunchOptions` (a typed
  schema, get, set, reset), `IRuntimeVerification` (status, start) and `IRuntimeDirectInference` (optional). Results
  that report an action use one `RuntimeActionResult` with a `RuntimeActionOutcome`.
- `InferenceRuntimeRegistry` is a sealed class built from every registered facet, grouped by runtime id; it throws at
  construction on a duplicate facet or a facet naming no registered runtime. `RuntimeHandle.Get<T>()` requires a facet
  and `TryGet<T>()` reads an optional one.
- **Completeness** is an Integration test on the real host, `InferenceRuntimeCompletenessTests`, with two explicit
  lists: the expected runtime ids (`llamacpp`, `vllm`) and the mandatory facets (descriptor, serving, setup, artifacts,
  fit, launch options, verification). Management and direct inference are optional.
- Facet members that create clients are named `Open*`, so a facet call is never counted as a background create site
  by the provider-telemetry guard; the router decorates once.

### 4. Routing, trust and the cloud reservation

- **One local provider.** `EngineRuntimeModelProvider` (`ProviderName` `engine`) is the default `ILocalModelProvider`
  and serves every `rt:` id through the registry; `ExternalOpenAiModelProvider` keeps `ext:` ids. The `llamacpp`
  provider registration and the projected `xe-vllm` connection are gone.
- **Routing by inspection.** `LocalModelProviderResolver`: an `ext:` id goes to the external provider, except one on
  the retired slug `xe-vllm`; every other value goes to the engine, which serves a well-formed `rt:` id and refuses
  anything else with the shared stale text (§5). `model_provider_map` is not read for routing; its rows stay, inert.
  The engine lists each runtime in isolation (a failing runtime contributes nothing and logs one warning) and refuses
  a pull by name ("Add models on the Models page.").
- **Trust.** `ModelTrustResolver`: a well-formed `rt:` id of a registered runtime is `Local`; an unknown runtime, a
  malformed id, a case variant and a bare non-cloud name are `Unresolved`.
- **Cloud reservation.** `CloudSettingsPolicy` refuses an Azure deployment name starting with `rt:` in any case, and
  the Azure match in `ActiveCloudChatClientFactory` never matches such a candidate. Because an older deployment may
  still carry such a name, every rule classifies the reserved prefix before any cloud-name match. The first statement
  of `BuildSelection` returns no cloud selection for an explicit runtime-reserved id (I5); its model-less branch
  returns none when the persisted default is stale (I4). A valid or blank default keeps the Codex session's
  precedence for a model-less send.
- **Client cache.** `ClearClientCache(modelIdPrefix)` disposes only matching entries: llama administration passes
  `rt:llamacpp/`, external-provider administration passes `ext:`; a vLLM change never clears it.
- **Usage.** `engine` is the free local usage bucket; historical rows labelled `llamacpp` present as the same bucket.

### 5. Clean break: one stale-reference rule, no rewrite, no migration

- `StaleModelReference` is the one predicate and the one text. `IsStale` returns false for a blank value; a
  runtime-reserved value is stale unless it is a well-formed `rt:` id (the retired slug is always stale), without
  consulting the cloud-name test; an `ext:` id is not stale; any other value is stale unless it is a cloud name. The
  text is "'{value}' is not a model id this node can route. Re-select the model for {surface}." plus "Installed as
  {suggestion}." when the engine lists a model whose artifact key equals the value ignoring case, or, for the retired
  slug, the vLLM model with that record id. A suggestion is text only; nothing applies it.
- `StaleModelReferenceException` maps to the ADR 0009 conflict envelope with `conflictType` `ModelStaleReference`;
  the chat hub surfaces the text unprefixed.
- **Order.** Every reader that gates on trust, locality, unattended grants or capacity runs the stale check first, so a
  stale value always gets the shared text: saved-agent and scheduled runs, graph LLM, agent and native-decision nodes
  (pinned run snapshots included), MCP bindings and queued MCP runs (checked on the accepted id), dataset generation,
  Development coder and reviewer attempts (a queued attempt fails terminally with the text, saying that a project's
  coder model cannot be changed and the project must be recreated with an `rt:` model), and the settings save of a changed field.
- **No fallback around a stale value.** `LocalDefaultChatModelResolver` throws instead of picking another GGUF; a
  background step inheriting a stale default logs once and skips, never running on the seed; first run replaces a
  stored default only when it is blank or a well-formed `rt:` id equal ordinally to the configured default, so a stale
  value never triggers a download.
- **Startup never erases.** No hosted service, reconciler or first-run step clears or rewrites a stale value; each
  logs once and skips. The reconciler keeps `ext:xe-vllm/…` ids while no stored connection holds the slug.
- **Visible.** `GET node-settings` lists each stale routing setting (`staleModelSettings`: field, value, suggestion);
  the tool allow-list is never flagged (it may hold cloud names) and stale entries stay inert. Shipped configuration
  (`Agent:LocalChat:DefaultModel`, the tool-capable seeds, the background model defaults) uses `rt:llamacpp/…` ids.
- **Model files are kept.** The GGUF registry and vLLM records stay keyed by artifact key; only references to old
  routing ids break. A vLLM model may need one re-verify, never a re-download.

### 6. vLLM leaves the external projection and keeps its transport

- `VllmServing` serves `rt:vllm/<record id>` and offers a model only while it is downloaded, its verification matches
  its current launch key and the runtime is ready. `ManagedSocketChatClient` (`Providers.OpenAICompat`) is the former
  managed branch of the external chat client as its own type: the Unix-socket dial of the leased generation, the
  `data:`-only image guard, the per-request or turn lease, generation pinning, the wire-id rewrite and the per-model
  request options, read per send after the lease is held.
- **Admission at the grant (I1).** `VllmServerCoordinator.AcquireAsync` runs one target preflight
  (`PrepareStartAsync`: runtime readiness, catalog entry, model lock, the GPU start request with its launch key, the
  verification match) outside its lock, one preparation at a time, before any drain or start, and holds the model and
  runtime locks until the start begins. Under the lock only in-memory checks run: `MayServe` compares the launch key
  with the stored verification on the Ready fast path, at the start and for every waiter when Ready completes. A
  refusal of the requested model's own (not verified, busy, runtime not ready, start refused) changes no process
  state. The load test alone acquires without the key match. A model without a pass is refused before the preflight.
- The tool allow-list for `rt:vllm/` ids is a serialized whole-set sync (`ToolCapableModelRegistrar.SyncRuntimeAsync`)
  from the runtime's offered listing, run on the store's change hook; other entries keep their spelling and position.
  A vLLM delete clears a node default or keep-warm pick equal to its routing id (`ModelReferenceCleaner`) and never
  touches a stale `ext:xe-vllm/…` value.
- **The retired slug.** `xe-vllm` (`StaleModelReference.RetiredVllmConnectionId`) stays reserved, recognised by its
  connection segment alone (the scheme in any case, whatever its wire id): a new connection under it is refused, a
  legacy stored connection under it no longer routes, and the reconciler logs on each pass that it should be renamed.
- ADR 0025's socket, supervision, GPU tenancy, catalog, download and load test are unchanged.

### 7. A typed behaviour query replaces `ext:`-keyed behaviour

`IRuntimeServing.GetBehaviourAsync` (`RuntimeModelBehaviour`: context, tools, vision, reasoning, native reasoning,
thinking switch, budget enforceability, embeddings, offerable and why not) plus the descriptor facts replace every
decision that used to test for `ext:`: capability resolution, capacity (`FixedFootprintTenant` is allowed unbudgeted;
`FitEstimatedPool` takes the byte budget by artifact key), the runtime warmer (`RequiresTurnLease` takes the turn
lease), keep-warm (llama.cpp only: a settings save that changes it to another runtime's model is refused with
"Keep-warm supports llama.cpp models only.", a stored one is marked on the settings page and never blocks an unrelated
save, and a vLLM warm is a no-op), the external reasoning-effort marker (for `ext:` ids and the runtimes in an
explicit list, `vllm`), training eligibility (llama.cpp only) and model details. Role eligibility stays per model.
Background steps, graph LLM and decision nodes and the fast model stay on llama.cpp GGUFs; `NodeLocalModelGate` is
that locality gate, keyed on `rt:llamacpp/` ids.

### 8. The catalog merges per model at query time

The GGUF seed catalog and `VllmCatalog` stay separate data. `VllmCatalogEntry.CatalogModelId` names the seed model a
vLLM entry serves (a test requires every entry to name one), and the runtimes search merges them per seed model at
query time: one card with a GGUF row and a vLLM row. "Tested configuration" (the catalog row) and "Verified on this
node" (the load test) stay two badges. The seed schema is unchanged.

### 9. Verification on every runtime

- Storage is per adapter. vLLM keeps its record field and `VllmLaunchIdentity.ComputeVerificationKey`. llama.cpp
  stores passes in `llama-verifications.json` in node data (schema 1, owner-only atomic writes, keyed by artifact key;
  a pass also stores its launch stamp and served executable path, and a pass without a stamp reads as not verified;
  a missing or malformed file reads as empty; a file that cannot be read shows no badge but fails an update, so no
  stored pass is erased).
- **The llama load test certifies the serving launch (I2).** `LlamaCppLoadTest` captures one immutable launch-input
  snapshot (served variant and executable SHA-256, the resolved arguments with their per-model thread values, the
  GPU-explore KV-cache verdict, the launch-policy fingerprint captured with the same thread values) and keys on it
  (`LlamaVerificationKey`). The probe spawns those arguments through the serving launch policy on an exclusive spawn
  (`RunExclusiveServingLaunchAsync`), then runs the role probe (chat: capabilities read from the GGUF header the child
  serves, which for an adapter is its installed base's (`HuggingFaceGgufStore.ServedHeaderEntry`: all header facts, so
  a missing base lists no capability; vision still comes from the adapter's own projector), an answer, a tool call
  when tool-capable, the thinking switch off and on when reasoning-capable; embedding: one finite vector of the
  expected length; a reranker, known by its name: one finite score for each of two documents, each reply carrying its
  index and score). A chat model whose header cannot be read now fails ("Chat: the model's capabilities could not be
  read. Verify again."); the store does not cache an unread header (`GgufHeaderReader.FindHeaderFromFileAsync`,
  `HuggingFaceGgufStore.ResolveHeaderFactsAsync`), so the next read tries again. It stores the key and a launch stamp
  only when the first launch candidate on the expected binary reached readiness
  (`LlamaServerLoadObservation.ServedFirstCandidate`) with an argument vector matching the snapshot, including its
  vision projector, and a fresh snapshot and a fresh stamp at the end match. Verify captures the installation, its
  live weight (path, length, last write) and its role when it starts (`LlamaCppLoadTest.StartAsync`, `RoleOf`) and
  checks them before it launches and again under the store's terminal-write gate (`HoldsInstallationAsync`), so the
  worker never launches or adopts a model deleted or replaced after Start, even in place: such a run keeps no row and
  reports Failed ("The launch changed during verification. Verify again."), not passed. A safe retry, a down-tier or a
  substituted binary grants no badge; a stored pass of the same key stands only after an out-of-memory down-tier or
  when free-VRAM pressure explains the failure, and any other failed or fallback Verify revokes it. A Verify while
  serving would bypass the tuned launch for free-VRAM pressure answers busy without spawning and keeps the pass;
  normal use is unaffected. Verify fetches the llama.cpp runtime the way serving does; a badge read never fetches it.
- `LlamaCppVerification` reports verified while the stored launch stamp equals a fresh one
  (`LlamaCppLoadTest.LaunchStampAsync`, labelled `llama-launch-stamp-v3`, so a pass stored under an earlier label
  reads not verified once): the certified key, the active variant an operator pin or a source build sets in memory
  (`IActiveSourceBuildSignal.ActiveVariant`, left out while an override is active, since the override wins), the
  installed-runtime record and override, the runtime bundle beside the served executable, the executable serving would
  select now (`ILlamaCppBinaryManager.FindSelectedServerPathAsync`: the executable path serving uses for the override
  or a recorded source build, or the cached prebuilt, from the record and file probes; where only the release catalog
  decides, what the last ensure in this process served from the same installed-runtime record, and null before one, so
  after a node restart such a badge reads not verified until a model on that variant is served once), the GGUF, an
  adapter's base, the vision projector and an external draft model (each by path, length and last-write time), the
  emitted thread pair, the profile row (id and last update), the GPU KV verdict and the node launch configuration
  (`LlamaCppLoadTest.NodeConfigurationIdentity`: `LlamaServerLaunchPolicyOptions` and `LlamaServerSupervisorOptions`
  whole, except the CPU thread policy, which enters as the emitted thread counts, plus the fingerprint version and its
  versioned context-allocation constants, `LaunchPolicyFingerprintProvider.ContextAllocationIdentity`). Whole objects
  over-clear on purpose: a node-settings save that changes the process cap or idle TTL, which applies live, clears
  every llama badge, and any other supervisor or launch-policy setting does so once a restart applies it. The read
  takes one non-repairing registry manifest read (`IGgufModelRegistry.ReadManifestAsync`: no rescan, sidecar sweep,
  hash or manifest write), one installed-runtime record read, one selection read per variant and one
  verification-document read per model listing (`GgufInstalledListingScope.ShareAsync`); an unreadable manifest, a
  model without a manifest row, a missing weight, adapter base or external draft, or a null selection or one naming
  another file than the pass's executable path reads not
  verified (a Verify that cannot compute the stamp fails as not prepared), and so does a row short of a complete pass
  (key, verification time, variant, executable path, stamp, and the executable SHA-256 and launch projection digest as
  64 hex digits). It never resolves, probes the GPU vendor, looks up a runtime in the release catalog or acquires one,
  hashes a file whole or demotes a profile, so the model list never waits on Verify-time work; running means a Verify
  is running. Free-VRAM pressure is a per-launch fallback rather than a launch input, so a resident model does not
  clear a badge. Accepted limits: a GPU vendor change across a restart keeps the badge, and so does a frozen profile's
  hardware drift until serving demotes the profile.
- **Normal serving.** `PrepareLaunchInputsAsync` re-resolves on the admitted path and refuses an admission ticket
  whose arguments differ from a fresh resolve ("The local model's launch settings changed after admission. Send
  again."), so nothing launches with a value the operator already changed; a free-VRAM pressure flip between the two
  resolves is no change, and the admitted arguments launch, but only while the pressure-free resolve recorded on the
  admission (`ProcessLaunchAdmission.PressureFreeArguments`) equals the fresh one, so a replaced, re-explored or newly
  frozen profile refuses. The recorded pressure-free resolve comes from the same profile read as the admitted
  arguments (`IInferenceProfileResolver.ResolveForAdmissionAsync`), and an admitted explore is checked against it even
  when the fresh serving resolve is the same explore.
- llama.cpp models stay usable right after download (`OptionalBadge`); vLLM models are offered only after a pass
  (`RequiredBeforeOffer`).

### 10. Typed launch options replace raw arguments

- Each runtime declares a schema (`LaunchOptionSchema`: whole number, decimal, enum, enum set or boolean fields with
  ranges and choices); `SetAsync` replaces the whole set, refuses unknown keys and out-of-range values and stores
  nothing on any error. No option maps to a reachability, placement or serving-mode flag.
- **llama.cpp v1:** per-model `threads` and `threads-batch`, each automatic or 1 to the logical core count, stored in
  `model_launch_options`. One range-checked reader feeds `InferenceProfileResolver`, which reads the pair once and
  stamps it on `ResolvedLaunchArguments`; `LlamaServerThreadResolution.Resolve` is the one thread resolution for the
  launch policy and the fingerprint. A set value is emitted as `-t` / `-tb` on every build, CPU and GPU. The
  fingerprint appends the values only when one is set, so setting a value makes that model's frozen profile stale once
  (it auto-fits until profiled again) and a model without a value launches byte-identically to before. Benchmark and
  profiling spawns ignore the per-model values.
- Raw per-model `llama-server` arguments are discarded: the reader was disconnected when the ids switched, and the
  migration `ReplaceModelLaunchArgumentsWithLaunchOptions` drops `model_launch_arguments` and creates
  `model_launch_options` without converting a row. The options read carries a fixed notice that earlier arguments
  were not carried over.
- **vLLM** wraps the existing locked override path: `max-model-len`, `max-num-seqs`, `gpu-memory-gib`, `tool-parser`,
  `reasoning-parser`, `capabilities`; a change clears the verification as before; catalog models are read-only.

### 11. One runtimes API

`LocalApiRoutes.Runtimes` (loopback `/api/local/v1`, operator only): `GET runtimes`; `POST runtimes/{runtimeId}/{action}`
(`install`, `remove`, `cancel`, `stop` with `?force=true`); `GET runtimes/search` (one section per runtime and the
merged catalog cards); `POST runtimes/inspect`; `GET` and `POST runtimes/models` (list every runtime's models with
verification and direct-inference capabilities joined; add); `POST runtimes/models/download`, `…/cancel`,
`…/verify`; `GET`, `PUT` and `DELETE runtimes/models/options`; `POST runtimes/fit`. Models travel as routing ids in
bodies and queries; a model is deleted through `DELETE models/{modelName}`.

- **Add is a closed request:** a curated catalog id (vLLM), or a searched repo with its pinned revision, variant, the
  inspection's manifest digest and byte count, and the publisher confirmation. The runtime re-inspects server-side and
  refuses a changed revision, digest or size, or a Hub answer that does not confirm the repository id, before any
  weight byte moves; add starts the download. A GGUF quant published only as split parts is not offered.
- **Retry by key** exists only where the runtime holds the complete confirmed request: vLLM from its record; llama.cpp
  from the failed download operation's own request with its approved weight and projector
  (`IGgufDownloadCoordinator.RetryAsync`), re-run only while that operation is still the model's newest
  (`GgufAcquisitionOperationRegistry.StartAfter`; when the model is already installed, its completion is recorded
  under the same check, `RecordTerminalAfter`, so a superseded retry records and broadcasts nothing); a download
  already running is joined ("Started"). It is refused after a restart or a cancel ("Add the model again from
  search."), and once that operation's status has expired or it carries no approved request ("This download is no
  longer tracked. Add the model again from search."). Deleting a llama.cpp model also clears its launch options and
  its verification; the options row is keyed ignoring case, so it stays while an installed model whose name differs
  only in case owns it.
- A refusal answers 409 with one `ConflictProblemDetails` schema: the stale envelope or a refusal carrying `outcome`.
  An unreachable Hub empties only its search section or answers an inspection with the refusal `unreachable`; no raw
  error text reaches the wire. The existing `{modelName}` routes accept routing ids. The llama.cpp-only ones (model
  kind, GGUF inspection, download status, Model Lab architecture and PyTorch index (the index build answers its own
  blocked body)) answer 409 for another runtime's id or a malformed reserved id; unload goes to the model's own
  runtime. The `vllm/*` routes and the `launch-args` routes are removed.

### 12. Direct inference by runtime capability

- `DirectInferenceService` resolves the model's runtime and asks its `IRuntimeDirectInference` facet for
  `DirectInferenceCapabilities` (usage, timings, logprobs and their maximum, thinking switch, reasoning budget, default
  output cap, tokenize, special-token marks); it shapes the request and reads signals through the facet.
  `NodeLocalModelGate` no longer gates it. A request beyond what the runtime declares fails `CapabilityUnsupported`.
- **llama.cpp** keeps everything it had: pre-sampling logprobs up to 20, timings, the thinking switch, the budget
  where the template enforces it, the 16,384-token default output cap, tokenization with control marks. Tokenizing
  holds a transient inference lease on the running process for all its calls (`LlamaCppDirectInference.TokenizeAsync`,
  never an ensure), so an ordinary eject waits for it up to `EjectDrainTimeout`. The answer is checked against the
  granted process itself (`ILlamaServerProcessSupervisor.IsGrantedProcessServing`): an ordinary eject's drain keeps a
  finished answer, and a process force-ejected, crashed or replaced meanwhile reads as not loaded. The supervisor's
  process identity folds case (`LlamaServerProcessSupervisor.ProcessKey`), because GGUF model names are unique
  ignoring case in the registry: a sidecar adoption keeps the entry already recorded
  (`GgufModelRegistry.ReconcileWithSidecarsAsync`), a rescan or a manifest written before that rule keeps the
  ordinal-first name (`GgufModelRegistry.DropCaseTwins`); either logs a warning naming both files, the other file
  stays on disk unrecorded, and a registry write of a case-only twin is refused (`UpsertAsync`, `InsertIfAbsentAsync`).
- **vLLM** gains token probabilities (OpenAI `logprobs` / `top_logprobs`, up to 20) and prompt tokens over the Unix
  socket, checked against the pinned vLLM 0.34.0 source. `/tokenize` runs only on an already Ready, verified generation
  of that model (`VllmServerCoordinator.TryAcquireReady`, never a start or a drain); otherwise the endpoint answers 409
  `ModelNotLoaded`. vLLM returns no rendered prompt and no special-token marks, and its pieces are the tokenizer's
  vocabulary entries; the Model Lab page reads a byte-level vocabulary's entries back to text and shows the raw entry
  in the readout. The result names the measuring runtime (`measuredBy`).
- With a thinking switch, a vLLM request sends the switch explicitly: thinking stays on (the model's default) unless
  thinking-off is ticked.

## Capability matrix

| Facet | llama.cpp | vLLM | A later serving runtime (SGLang, a MoE runtime) |
|---|---|---|---|
| Descriptor | GGUF, `FitEstimatedPool`, no turn lease, `OptionalBadge` | safetensors, `FixedFootprintTenant`, turn lease, `RequiredBeforeOffer` | copies the vLLM shape |
| Serving | supervised `llama-server` pool, multi-role processes, companions | one server on a node-private socket, `ManagedSocketChatClient`, grant-time admission | own locked environment, socket lease, `ManagedSocketChatClient`, grant-time admission |
| Setup | status of the implicit acquisition, BYO and source build (llama panels stay) | locked uv environment status, prerequisites, server phase | its support snapshot and environment |
| Management | none (the updater and source-build panels stay) | install, remove, cancel, stop | as vLLM |
| Artifacts | HF GGUF search and inspect, add by repo and file; local import stays a llama action | catalog and searched safetensors, pre-download check; no download cancel (a download resumes) | its own pre-check |
| Fit | GGUF memory estimate against the cached device profile | launched share at the launched context | its footprint estimate |
| Launch options | `threads`, `threads-batch` | the locked override set | its schema |
| Verification | optional badge, serving-launch probe | required, records the probed generation's key | required |
| Direct inference | full (logprobs, timings, thinking, budget, tokenize with marks) | logprobs, thinking, budget, tokenize on a loaded model | flags for what it wires and proves |

## Rejected alternatives

- **Keep ADR 0025's projection and add a llama facet beside it.** Two serving shapes would stay: every new runtime
  would choose between a provider and a projected connection, and every behaviour would keep testing for `ext:`.
- **One provider per runtime (`llamacpp`, `vllm`, …).** Routing, trust and the cloud reservation would grow per
  runtime; one engine provider with a registry keeps those decisions in one place and makes a new runtime a set of
  facets.
- **Rewrite stored ids at startup, or keep bare names as aliases.** A rewrite needs a migration runner the operator
  declined for a pre-release, and an alias keeps the ambiguity the scheme removes (a bare name that is also a cloud
  name). A visible refusal with a suggestion costs one re-selection.
- **An opaque routing component for keys the validator refuses.** Those keys are refused on validated surfaces today;
  a new id form would only make unusable models look usable. The proxy keeps serving them by membership (I3).
- **Convert stored raw arguments to typed options.** The operator chose to discard them; a converter would keep the
  free-form parser alive for one release.
- **Check vLLM verification when the request arrives.** A key read before the server generation is chosen lets an
  edit racing a send, or an A → B → A edit joining a verification run, serve an unverified launch; only the grant
  sees the generation actually served.

## Consequences

- **New ids everywhere.** Settings, agents, workflows, schedules, datasets, Development projects, MCP clients, the
  CLI, scripts and external apps name models as `rt:` ids. Every stored reference under an old id must be re-selected
  once; until then it is refused with the shared text, listed in node settings, and never replaced. A queued run or
  attempt holding an old id ends terminally with that text.
- **Clean break, no downgrade.** Nothing migrates and nothing converts. An older build reads the new ids as stale or
  unknown; going back is unsupported.
- **Removed:** the `llamacpp` provider registration, the `xe-vllm` projection and `EngineManaged`, the `vllm/*` and
  `launch-args` routes, the raw-arguments store and table, the `*EmbeddingProviderName` configuration keys (the
  embedding routing id names its runtime), and the `LogprobsLocalOnly` error code (now `CapabilityUnsupported`).
- **Model files are kept, as a standing rule.** This and every later breaking round keep downloaded model files and
  their records; only references break.
- **Behaviour kept on purpose.** Background steps (memory extraction, playbook analysis and evaluation) refuse vLLM and
  operator connections; graph LLM and decision nodes run on llama.cpp GGUFs only; a stored keep-warm on a vLLM model
  starts nothing and a new one is refused; vLLM add starts the download; every GGUF the registry holds keeps its proxy route.
- **One visible behaviour change in Direct inference.** A vLLM model with a thinking switch now thinks unless
  thinking-off is ticked; before, the switch was always sent off.
- **A threads value retunes once.** Setting `threads` or `threads-batch` on a GPU model makes its frozen profile stale;
  it auto-fits until the operator profiles it again.
- **A runtime that fails to list hides its models from one listing,** never the others; a browser pick missing from a
  partial listing is still sent as picked and served or refused by the node.

## Later adopters (not built)

- **SGLang, a MoE runtime and other serving runtimes** implement every facet and copy the vLLM shape: an
  operator-installed locked environment, `FixedFootprintTenant`, required verification, a socket lease,
  `ManagedSocketChatClient` and grant-time admission. Each adds its support snapshot, its option schema, its id in the
  reasoning-marker list if it reads that marker, and a GPU work kind with coverage tests if it holds the GPU
  exclusively. Routing needs no change. The SPA names llama.cpp and vLLM in a few places, so a runtime also adds there:
  its row in the merged catalog card (`RuntimeModelSearch.tsx`, one `RuntimeCatalogModelResponse` property per
  runtime), its runtime-card texts (`RuntimeCard.tsx`), its option labels (`pages.models.options.fields.*`), its
  display-name fallback (`LocalModelProviders.ts`) and, if it returns vocabulary entries, the prompt-token read-back
  (`NextTokenPromptTokens.tsx`).
- **sd-server and whisper-server** adopt `IInferenceRuntime`, setup and artifacts; serving stays `IImageRuntime` and
  `IWhisperTranscriber`. The completeness test's lists name which facets they must have.
- **Model Lab's PyTorch worker** adopts setup (its managed Python environment) and a later introspection facet; its
  exclusive GPU hold stays.
- **A direct-inference path on another engine** implements `IRuntimeServing` and `IRuntimeDirectInference` with the
  flags it supports; `DirectInferenceService` reads flags, not runtime names.

## Non-goals

A third runtime; multi-GPU; vLLM on Windows or macOS; vLLM embeddings, rerank or vision; routing the OpenAI-compatible
proxy to vLLM; rewriting proxy responses; background steps, graph nodes or training on vLLM; a generic GPU-arbitration
layer; dropping `model_provider_map` (its rows are inert); renaming the `IManagedExternal*` transport types; a runtimes
SignalR hub; a catalog seed schema change; vLLM token probabilities or tokenize beyond chat completions and Model Lab
prompt tokens; per-model threads in measurement spawns; a llama option beyond `threads` / `threads-batch`; any id
rewrite, alias or downgrade path.

## Relationship to other records

- **ADR 0025.** §1 is superseded by §4 and §6. §2–§7 stand; the dated amendment records that the projection, its
  reconciler ownership and `EngineManaged` are gone and that a serving lease requires the verification match at grant
  time.
- **ADR 0026.** §8 is amended: model ids are `rt:vllm/<record id>`; ownership of map rows and allow-list entries by the
  custom-id pattern no longer applies, because nothing projects them. The pre-download check, records schema 2 and the
  downgrade rule stand.
- **ADR 0009.** A stale reference is a thrown domain exception and answers with the conflict envelope; a runtime
  refusal returned by a facet answers 409 with the same schema and an `outcome`.
- **ADR 0005.** Unchanged: vLLM stays a GPU device tenant; the llama verification probe takes the existing exclusive
  profiling admission.

## Amendment 2026-12-20. Select a runtime version independently of a model

A runtime version changes how the node executes a model. Keep the routing ID, artifact key, ownership and
per-model settings stable. Use the existing optional facet mechanism for `IRuntimeVersions`. Both runtimes expose it
alongside setup or management. The registry still rejects duplicate facets. A future adapter can opt in without
adding version methods to every runtime.

- The operator reads a local inventory and selects an exact ID with the observed generation. The request names
  whether XE may download missing files. A recommendation and a stable upstream announcement are separate fields.
  Neither one changes the selection. An announcement alone cannot authorize an install.
- Each provider owns its installer and verifies the unit it will run. For llama.cpp that unit includes the exact tag,
  variant and required companion libraries. Preserve the existing source, custom path and automatic variant rules.
  For vLLM the unit is [a complete locked environment](0025-managed-vllm-runtime.md). A common package installer
  would lose these checks.
- Use the existing installed record as the only active pointer. Stage separately, recheck the generation and use
  leases before publication, and keep the verified predecessor for explicit rollback. Recheck the execution identity
  on a new grant. Metadata refresh alone does not grant or invalidate a model proof.
- Use OS locks on one machine with a local filesystem. Changes apply to every cooperating host sharing that cache.
  A live process or ambiguous ownership can prevent a switch after the parent dies. Give older hosts a separate
  runtime cache. An old binary cannot safely interpret an independent selection or coordinate with these locks.

The operator controls version changes from Models or Node Settings. The
[runtime endpoints](../wiki/reference/09-endpoint-inventory.md) use the existing management authorization and
problem responses. The added facet supplies no new inference route, execution policy, model store or plugin loader.

## Amendment 2026-12-21. Opt-in Strata for local mixture-of-experts GGUFs

Strata is the third adopter of the runtime contract. This amends the original scope and capability matrix.
It can accelerate warm prompt processing for a qualified Qwen4 workload. Cold loading, the disk cost of preparation
and exclusive GPU use make that benefit workload dependent. No default, automatic fallback, speed cutoff or new
provider kind follows from that result.

- Keep `rt:strata/<artifact key>` stable. `StrataArtifacts` offers only qualified local GGUFs for explicit preparation.
  The source remains a GGUF registry member. `StrataRecipe` identifies exact inputs and expected derived trees.
  The storage key includes the preparation ABI. Register users of a shared publication separately. Release a
  registration under an exclusive hold. Confirm linked files before deleting the last source. Use the existing
  deletion journal to reclaim only the committed slot, never a later replacement.
- `Providers.Strata` validates and stages one set of Control, its interpreter and both engines. Keep a qualified
  built-in profile. Independent releases use the same signed offline catalog boundary as vLLM and need a pinned
  release verifier. Upstream announcements do not change executable policy. Installation, selection and removal
  do not own any model bytes. A new compatibility contract requires adapter qualification.
- Use the existing engine registry, managed chat transport and turn lease. `StrataCoordinator` grants one model
  at a time after a real GPU-backed inference check. Keep proof local to the node, profile, device, model inputs
  and launch settings. A context change requires re-verification. Support text chat, tools, visible reasoning,
  a thinking switch and basic direct generation. Keep enforcement of tool consent in XE.
- Bind Control's TCP listener to a private Linux network namespace. The only host entry point is a per-generation
  Unix socket. Require an owned peer, a matching native executable, exact arguments and a process receipt.
  The engine can rename its main thread. Verify the executable by device and inode under the correct parent.
  Reconcile after parent death and keep all holds when exit cannot be verified.
- The adaptive expert cache has no proven fixed memory ceiling. Use exclusive GPU admission for Strata. Retain
  the established llama.cpp and vLLM policies for all other requests. Do not treat an idle llama.cpp process
  as free VRAM. Acquire the existing activity and mutation holds as well as the GPU gate. Never interrupt a
  leased turn to admit a different model. Windows needs equivalent isolation and device validation.

See [operator instructions and limits](../wiki/reference/03-runtime-binaries-and-tuning.md#managed-strata-runtime).
