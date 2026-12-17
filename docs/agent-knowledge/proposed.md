# Proposed entries

Pending rules awaiting operator approval. Not required reading: nothing here is an active rule yet.
Add an entry in the normal format (`### <heading>`, then `**Rule:** … **Prevents:** … **Authority:** …`).
Once the operator approves it, move the entry to its topic file and delete it here; a rejected entry is deleted.

### An internal invocation can enter chat resume

**Rule:** Set `RuntimePackage.ExcludeFromChatStreaming` when a private turn has its own authorized streaming and replay path.
**Prevents:** A chat with a matching request ID exposing a private workspace answer outside its owner check.
**Authority:** `InvocationResumeRegistry.OnInvocationStateChanged`, `ChatStreamEventForwarder.OnInvocationStateChanged` and `SwarmTurnRunner.PackageAsync`.

### Grouping the generated client can break startup

**Rule:** Keep the generated SDK and its authentication runtime in their default chunks. After changing chunk groups, open a signed-out route on the built app origin and verify that login renders.
**Prevents:** A circular import calling the client configuration function before it is initialized, leaving a blank page even when the size gate and development server pass.
**Authority:** `vite.config.ts` (`codeSplitting`), `Generated.runtime.ts` (`createClientConfig`) and `NodeAuthApi.ts` (`refreshNodeAuthToken`).

### A pinned thinking budget overwrote the thinking-off zero budget on the llama wire

**Rule:** Write the thinking-budget marker only when thinking is on (`think` is not `false`); a user or benchmark pin never applies under reasoning off. **Prevents:** `ApplyReasoningBudget` patching the pin over the `reasoning_budget_tokens: 0` that `ApplyThinkingSwitch` sends, which re-enables thinking on a template that honours only the zero budget (LFM2.5) and lets a pinned run think while the user chose Off. **Authority:** `InvocationAgentFactory` (the `think is not false` gate) and its reasoning-budget tests; Direct Inference applies the same rule in `DirectInferenceService`.

### A vLLM path reap would kill training and run_python

**Rule:** The vLLM `StaleProcessReaper` is receipt-only (`binariesRoot: null`); a vLLM start whose receipt is not recorded kills its group and fails. **Prevents:** a path reap matching the venv interpreter, whose realpath is the shared uv CPython that training and `run_python` also run, so a startup reap would kill them; and an orphan server nobody can find after a host death. **Authority:** `VllmServiceCollectionExtensions.AddVllmRuntime` (the reaper's construction) and `VllmServerSupervisor.StartAsync` (`ReceiptNotRecorded`).

### vLLM never takes the llama runtime-mutation lease

**Rule:** The managed vLLM server holds the shared GPU work gate, a tenant registration and the load ticket for its start window, never `AcquireRuntimeMutationLeaseOrNullAsync`. **Prevents:** a deadlock: that lease holds every new llama-server ensure off for as long as it is held, so a server holding it for its lifetime would block the embedder or reranker a knowledge-base turn on that same server needs. **Authority:** `VllmServerCoordinator.RunStartAsync` (its start order) and ADR 0005, amendment 2026-11-28.

### Every llama ensure raises bare GPU demand

**Rule:** A long-lived GPU holder that must survive llama ensures registers as a device tenant (`GpuIdleHolderBroker.RegisterTenant`), never as an idle lease holder. **Prevents:** eviction by an embedding: `LlamaServerRuntimeMutationGate.EnterSharedAsync` calls `RequestPreemption()` on every ensure, so an idle lease holder is stopped by the first embedder or reranker spawn of the turn that is talking to it. Tenants hear only explicit `WaitForReleaseAsync`. **Authority:** `LlamaServerRuntimeMutationGate.EnterSharedAsync`; `GpuIdleHolderBrokerTests.ATenant_IsReachedByExplicitWaitsOnly_AndNeverCountsForTheIdlePreemptibleReading`.

### A shared admission beside a shared holder raises no demand

**Rule:** Shared GPU work that needs memory a shared holder keeps (the vLLM server) calls `WaitForReleaseAsync` itself before it loads. **Prevents:** assuming the gate moves the holder: `GpuWorkGate.TryBeginShared` succeeds beside another shared holder and raises demand only on a refusal, so the work is admitted at once and its load fails on memory instead. **Authority:** `GpuWorkGate.TryBeginShared`; `ImageJobCoordinator.RunJobAsync` (the wait when the gate's holders include `VllmServer`) and `ImageJobCoordinatorTests.RunJob_BesideTheVllmServer_YieldsAnIdleOne_AndRefusesBehindABusyOne`.

### ClearClientCache aborts turns; a runtime change never calls it

**Rule:** `ClearClientCache` takes a model-id prefix and disposes only matching clients: llama administration passes `rt:llamacpp/`, external-provider administration `ext:`; a vLLM change (verify, edit, delete, runtime install or remove) only re-syncs the allow-list (`VllmModelStore.RefreshManagedAsync`) and never clears the cache. **Prevents:** aborting unrelated in-flight turns: a clear disposes every matching cached chat client mid-stream. **Authority:** `ModelRoutingLocalChatClient.ClearClientCache`; `ModelRoutingLocalChatClientTests.ClearClientCache_ForTheLlamaPrefix_LeavesAnotherRuntimesCachedClientUndisposed`; `ExternalProviderAdministrationServiceTests`.

### The engine syncs tools/vllm frozen, never locked

**Rule:** Install the vLLM profile with `uv sync --frozen`; never `--locked`. **Prevents:** a refused install: the engine's uv environment sets `UV_NO_CONFIG`, under which uv ignores the profile's `tool.uv.dependency-metadata` table, so a `--locked` re-resolution disagrees with the lock written with it. **Authority:** `VllmRuntimeService` (the sync step), the `tools/vllm/pyproject.toml` header, and `VllmRuntimeServiceTests.Install_SyncsTheShippedLockFrozenVerifiesThenRecordsTheIdentity`.

### A new member in the vLLM records file needs a schema bump

**Rule:** A member added to `vllm-models.json` that an older build must not lose bumps `VllmModelRecordsDocument.CurrentSchemaVersion`, and the reader (`VllmModelRecordsFile.ReadOrNullAsync`) keeps accepting the earlier versions. **Prevents:** an older build erasing the new data: its reader uses `System.Text.Json` web defaults, which drop unknown members, and its next record write rewrites the file without them (custom-model definitions would vanish while their files stay). A bumped version makes the older reader treat the file as unreadable instead, offering and deleting nothing. **Authority:** `VllmModelRecordsFile.ReadOrNullAsync`; `VllmCustomModelRecordsTests.ASchema1File_IsRead_AndTheNextWriteRewritesItAsSchema2`; ADR 0026 §8.

### A vllm or transformers bump in tools/vllm/uv.lock needs the support snapshot regenerated

**Rule:** When `tools/vllm/uv.lock` changes the `vllm` or `transformers` version, regenerate `VllmSupportSnapshot.json` with the installed runtime's interpreter (`scripts/vllm/generate-vllm-support-snapshot.py`, recipe in `tools/vllm/README.md`) in the same change. **Prevents:** a red backend gate on a Dependabot or manual bump, and, if the binding were bypassed, a pre-check that admits architectures or parsers the new runtime dropped or refuses ones it added. **Authority:** `VllmSupportSnapshotTests.TheSnapshot_IsBoundToTheVllmAndTransformersVersionsOfTheLock`; the generator's header (exit 2 on a version mismatch).

### NVFP4 vLLM models need the FlashInfer autotune off

**Rule:** A catalog entry for an NVFP4 model sets `VllmServeSwitches.DisableFlashInferAutotune`, so the server starts with `--disable-flashinfer-autotune`. **Prevents:** a server that never becomes ready: with the autotune on, NVFP4 models did not reach readiness and the process ignored SIGTERM during the autotune (spike, vLLM 0.34.0, 2026-11-28). **Authority:** `VllmCatalog.Entries`, `VllmServerArgumentBuilder.Build` and `VllmServerArgumentBuilderTests`.

### A model id leaves a runtime adapter only as an `rt:` routing id

**Rule:** Outside an adapter (settings, agents, workflows, chat, routing, API, UI) a node-run model is `rt:{runtimeId}/{artifactKey}`; artifact keys stay inside it (GGUF store, supervisor, profiles, fit, vector identity, benchmarks, training, Model Lab). The llama companion settings (draft, reranker) are artifact keys by design. Convert through `InferenceRuntimeRegistry.TryFindForModel`, never by slicing. **Prevents:** a routing id reaching an artifact seam (the capability resolver, `CapacityRequest`, `FindRunningEndpoint`), which reads "not installed" and silently drops a capability, or a bare key stored as a routing setting, which is stale at the next read. **Authority:** ADR 0027 §2; `HuggingFaceGgufStore` (throws on a complete routing id); `RoutingIdChatClient`.

### The knowledge-base vector identity is the artifact key

**Rule:** Compare and stamp stored vectors with `EmbeddingModelResolution.ArtifactKey`; pass `RoutingModelId` only to the generator and the context-window read; pin the routing id. **Prevents:** a full reindex when the same model is re-pinned under its `rt:` id, and a knowledge base that stops embedding because a pin was stored as a bare key and read back as stale. **Authority:** `KnowledgeEmbeddingVectorPolicy`; `EmbeddingModelResolverTests.ResolveAsync_RePinningTheConfiguredModel_KeepsTheVectorIdentity`; `KnowledgeChunkEmbedder`.

### `rt:` is reserved against Azure deployment names at the policy and at the match

**Rule:** `CloudSettingsPolicy` refuses a deployment name starting with `rt:` in any case, and the Azure match in `ActiveCloudChatClientFactory` never matches such a candidate. **Prevents:** a retained or new deployment named like a runtime id turning a local pick or default into a cloud send. **Authority:** `CloudSettingsPolicy`, `ActiveCloudChatClientFactory.BuildSelection`; ADR 0027 §4.

### A breaking round never rewrites ids, never erases a stale value and never deletes model files

**Rule:** A clean break refuses old references with `StaleModelReference.Describe` (and a suggestion when the model is installed); it never rewrites or substitutes them, no hosted service, reconciler or first-run step clears one at startup, and downloaded model files and their records always stay. **Prevents:** a silent switch to another model, the cloud or a download, and re-downloading tens of gigabytes. **Authority:** operator decisions of 2026-11-29 (ADR 0027 §5); `EngineRuntimeKeptDataTests`, `EngineRuntimeEndToEndTests`.

### The vLLM coordinator checks verification at the lease grant, never on a caller's key

**Rule:** A serving lease is granted only on a generation whose launch key equals the stored passed verification at grant time (`MayServe`, for the initiator and every joiner); never compare a key the caller read earlier. **Prevents:** an edit racing a send, or an A → B → A edit joining a verification run, serving an unverified launch. **Authority:** `VllmServerCoordinator.AcquireAsync`; `VllmServerCoordinatorTests.ASendJoiningAVerificationStart_AfterAnEditClearedThePass_IsRefusedAtReady`, `APassClearedWhileAServingStartLoads_RefusesTheInitiatorAndTheJoinerAtReady`.

### Check a model id for staleness before any trust or locality gate, and on a queued row's accepted id

**Rule:** Every reader that gates on trust, locality, unattended grants or capacity runs `StaleModelReference.IsStale` first; a queued MCP run or Development attempt is checked on the id it was accepted with, not one rebuilt from its agent. **Prevents:** a stale value surfacing as a cloud refusal, "not node-local" or "agent config changed" instead of the re-select text, and a terminal reason that names no fix. **Authority:** ADR 0027 §5; `McpAgentRunExecutor.ExecuteAsync`, `DevelopmentCoderAttemptRunner`, `NodeSettingsAdministrationService.ValidateAndSaveAsync`.

### `RuntimeModelId` parses structurally; acceptance stays per surface

**Rule:** Never add a character or length rule to `RuntimeModelId.TryParse`, and never raise a surface's bound for an `rt:` id: `ModelNameValidator` checks the key against the bare-name rule, `ModelNameRules` measures the key after the runtime separator, the proxy checks registry membership. **Prevents:** a registry key (a space, a slashless import, base `rt`) losing its only route, or a key a surface refuses today becoming accepted under its routing id. **Authority:** `RuntimeModelId`; `ModelNameRules`; ADR 0027 §1 (invariant I3).

### A llama verification spawns through the serving launch inputs

**Rule:** The llama load test captures one `LlamaLaunchSnapshot` (variant, executable SHA-256, resolved arguments with thread values, KV verdict, fingerprint) and spawns exactly those arguments with the launch policy applied (`RunExclusiveServingLaunchAsync`); never key on a second resolver read or probe with a policy-free explore launch. **Prevents:** a badge for a launch normal serving never uses. **Authority:** `LlamaCppLoadTest`, `LlamaVerificationKey`; `LlamaCppLoadTestTests`, `SupervisorServingLaunchProbeTests`.

### Per-model llama launch inputs enter only through `ResolvedLaunchArguments` and `LlamaServerThreadResolution`

**Rule:** A per-model llama value is read once by `InferenceProfileResolver` (validated by `LlamaCppLaunchOptions.GetEffectiveThreadsAsync`), stamped on `ResolvedLaunchArguments`, and resolved only by `LlamaServerThreadResolution.Resolve` for both the launch policy and the fingerprint. **Prevents:** the argv, the recorded plan, the fingerprint and the verification key disagreeing about the threads a model launched with. **Authority:** `InferenceProfileResolver`, `LaunchPolicyFingerprintProvider`, `LlamaServerLaunchPolicy`; `LlamaThreadOptionsVerificationTests`.

### A runtime-reserved id never becomes a cloud selection, and the browser never replaces a concrete pick

**Rule:** Classify `rt:` (any case) and the retired `ext:xe-vllm/` slug before any cloud-name match (`StaleModelReference.IsRuntimeReserved` first in `BuildSelection` and `ModelTrustResolver`); in the client, `resolveRequestModel` sends a concrete pick unchanged even when the loaded list lacks it. **Prevents:** a malformed or unlisted runtime pick going to Codex or Azure, or a partial listing turning a local pick into a model-less cloud send. **Authority:** `ActiveCloudChatClientFactory.BuildSelection`; `EngineRuntimeCodexSessionTests`; `ChatTurnResolution.test.ts` ("sends a runtime pick that no loaded list contains").

### A llama badge needs the first launch candidate on the expected binary

**Rule:** Store a llama verification key only when `LlamaServerLoadObservation.ServedFirstCandidate` is true, the served variant and executable SHA-256 match the snapshot and the argv projection and the `--mmproj` companion match it. **Prevents:** a badge after a safe retry, an out-of-memory down-tier or a substituted binary, none of which normal serving would choose. **Authority:** `LlamaCppLoadTest`; `LlamaServerProcessSupervisor` (`SpawnCoreAsync`); `LlamaCppLoadTestTests`.

### A llama badge read compares stamps only

**Rule:** A llama badge read compares the stored launch stamp with a fresh one and nothing else, from one non-repairing manifest read (`IGgufModelRegistry.ReadManifestAsync`) and one verification-document read per listing (`GgufInstalledListingScope.ShareAsync`); never resolve, select a variant, look up a runtime in the release catalog, hash a file or repair the registry on it. **Prevents:** a model list that waits on Verify-time work (a profile resolve, a GPU vendor probe, a runtime lookup or a whole-file hash), or that rescans, adopts a sidecar or rewrites the manifest, for every row it shows. **Authority:** `LlamaCppLoadTest.IsPassCurrentAsync`, `LaunchStampAsync`; `LlamaVerificationBadgeReadTests`.

### A vLLM request that cannot be served never changes process state

**Rule:** Run the target preflight (`PrepareStartAsync`: readiness, entry, model lock, GPU start request, verification) before any drain or start; tokenize takes `TryAcquireReady`, which never starts or drains. **Prevents:** a refused request (not verified, busy, runtime not ready) stopping another model's idle server for nothing. **Authority:** `VllmServerCoordinator.AcquireAsync`, `VllmServerCoordinator.TryAcquireReady`; `VllmServerCoordinatorTests.ARefusalOfTheTargetsOwn_NeverDrainsAnotherModelsIdleServer`.


### Shell timing reads Bash's clock, never `date +%N`

**Rule:** Millisecond timing in shell scripts and their tests reads `$EPOCHREALTIME`; never `date +%s%3N` or any `%N` format. **Prevents:** an elapsed-time assertion failing at random where `date` is the Rust coreutils rewrite, whose `%3N` drops the leading zeros of `%N` (0.006 s prints as `632`), so a timer started in the first 100 ms of a second reads up to 0.9 s late. **Authority:** `scripts/tests/dev-aspire-helpers.test.sh` (`now_ms`).

### Release shared runtime access before pooled admission

**Rule:** Release `LlamaServerRuntimeMutationGate` SHARED before any role can await `IPendingFootprintLedger.EnterDecisionAsync`. Recheck reuse and eject marks under SHARED before registering a spawn. **Prevents:** a deadlock when a queued writer blocks the chat eviction callback from re-entering the writer-preferring gate while another reader waits for admission. **Authority:** `LlamaServerProcessSupervisor.TryDecideEnsureUnderGateAsync` and `SupervisorPooledAdmissionTests.PooledAdmission_EmbeddingWaitingOnChatLedger_DoesNotBlockExclusiveThenEviction`.

### Commit the synopsis before restoring the chat model

**Rule:** Await `SetCompactionSummaryAsync` with the caller token before `CompactionSwap.DisposeAsync` starts restoring the model. **Prevents:** cancellation during restore losing a completed synopsis or extending the optimistic write window through a model reload. **Authority:** `ConversationCompactionService.CompactAsync` and `ConversationCompactionServiceTests.CompactAsync_CancellationDuringRestore_LeavesTheSynopsisCommitted`.
