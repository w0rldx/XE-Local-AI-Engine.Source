# Proposed entries

Pending rules awaiting operator approval. Not required reading: nothing here is an active rule yet.
Add an entry in the normal format (`### <heading>`, then `**Rule:** … **Prevents:** … **Authority:** …`).
Once the operator approves it, move the entry to its topic file and delete it here; a rejected entry is deleted.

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

### ClearClientCache aborts turns; Invalidate does not

**Rule:** A refresh that only changes what is projected (the engine-managed models) invalidates the registry cache and reconciles, and never calls `ClearClientCache`. **Prevents:** aborting unrelated in-flight turns: `ModelRoutingLocalChatClient.ClearClientCache` disposes every cached chat client, while `IExternalProviderRegistryCache.Invalidate` alone leaves them, and a pinned turn survives the generation bump. **Authority:** `ExternalProviderAdministrationService.RefreshManagedAsync`, `ExternalProviderReconciler` (its managed-only change tracking) and `ExternalProviderReconcilerTests.ReconcileAsync_WritesAndKeepsTheManagedModelsRows_WithoutClearingTheChatClientCache`.

### The engine syncs tools/vllm frozen, never locked

**Rule:** Install the vLLM profile with `uv sync --frozen`; never `--locked`. **Prevents:** a refused install: the engine's uv environment sets `UV_NO_CONFIG`, under which uv ignores the profile's `tool.uv.dependency-metadata` table, so a `--locked` re-resolution disagrees with the lock written with it. **Authority:** `VllmRuntimeService` (the sync step), the `tools/vllm/pyproject.toml` header, and `VllmRuntimeServiceTests.Install_SyncsTheShippedLockFrozenVerifiesThenRecordsTheIdentity`.

### A new member in the vLLM records file needs a schema bump

**Rule:** A member added to `vllm-models.json` that an older build must not lose bumps `VllmModelRecordsDocument.CurrentSchemaVersion`, and the reader (`VllmModelRecordsFile.ReadOrNullAsync`) keeps accepting the earlier versions. **Prevents:** an older build erasing the new data: its reader uses `System.Text.Json` web defaults, which drop unknown members, and its next record write rewrites the file without them (custom-model definitions would vanish while their files stay). A bumped version makes the older reader treat the file as unreadable instead, offering and deleting nothing. **Authority:** `VllmModelRecordsFile.ReadOrNullAsync`; `VllmCustomModelRecordsTests.ASchema1File_IsRead_AndTheNextWriteRewritesItAsSchema2`; ADR 0026 §8.

### A vllm or transformers bump in tools/vllm/uv.lock needs the support snapshot regenerated

**Rule:** When `tools/vllm/uv.lock` changes the `vllm` or `transformers` version, regenerate `VllmSupportSnapshot.json` with the installed runtime's interpreter (`scripts/vllm/generate-vllm-support-snapshot.py`, recipe in `tools/vllm/README.md`) in the same change. **Prevents:** a red backend gate on a Dependabot or manual bump, and, if the binding were bypassed, a pre-check that admits architectures or parsers the new runtime dropped or refuses ones it added. **Authority:** `VllmSupportSnapshotTests.TheSnapshot_IsBoundToTheVllmAndTransformersVersionsOfTheLock`; the generator's header (exit 2 on a version mismatch).

### NVFP4 vLLM models need the FlashInfer autotune off

**Rule:** A catalog entry for an NVFP4 model sets `VllmServeSwitches.DisableFlashInferAutotune`, so the server starts with `--disable-flashinfer-autotune`. **Prevents:** a server that never becomes ready: with the autotune on, NVFP4 models did not reach readiness and the process ignored SIGTERM during the autotune (spike, vLLM 0.34.0, 2026-11-28). **Authority:** `VllmCatalog.Entries`, `VllmServerArgumentBuilder.Build` and `VllmServerArgumentBuilderTests`.
