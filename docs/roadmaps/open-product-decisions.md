# Open product decisions and parked design items

- **Decision:** none filed. Each question below waits on an operator ruling.
- **Status authority:** this living page
- **Last verified against the tree:** 2026-12-01
- **Overall state:** sections 1-6 are the six questions raised by the 2026-08-13 agent-harness architecture audit, none
  ruled. Sections 7-13 and the parked-improvements list are design items the operator parked on 2026-12-01: each
  stays as it ships until its **Revisit when** trigger fires. The code state under each is what ships today.

The repository cannot answer these: each is a product choice that decides how much complexity a change is allowed to
add. When one is ruled, record the ruling in an ADR or the owning wiki page and delete its section here. When a parked
item's trigger fires, re-check its code state first, then decide.

## 1. Adaptive memory: on by default, or opt-in

**Question.** Should post-run memory extraction stay on for every Playbook-enabled agent, or become opt-in or
event-triggered (an explicit "remember")? The trade is recall lost against model calls saved.

**Code state.** `AgentDefinition.MemoryExtractionEnabled` (`Client.Persistence/Entities/AgentDefinition.cs`) defaults to
`true`; `AgentDefinition.PlaybookEnabled` defaults to `false` and gates it, so extraction runs only for an agent the
operator opted into Playbooks, and that agent can switch extraction off (retrieval-only).
`MemoryExtractionOptions.MaxConcurrentExtractions` defaults to 1.

## 2. Crash-resume promise for long workflows

**Question.** Is restart-durable continuation a product requirement for long workflows, or is safe terminalization
enough? Mid-step checkpointing is justified only by the former.

**Code state.** Graph Workflows runs resume after a host restart: `GraphWorkflowStartupReconciler` judges the node runs
left in flight before the dispatcher starts, and a restart loses at most the in-flight node's work
([wiki 21](../wiki/21-graph-workflows.md)). The preview workflows the audit named are gone. Open: whether an in-flight
node (an Agent turn, a `DevTask` step) needs its own checkpoint.

## 3. MCP scale target before tool discovery

**Question.** How many enabled MCP servers and tools should the Default Assistant support before a discovery step (a
tool search instead of the whole catalog) is required: tens, hundreds, or operator-curated only?

**Code state.** `LocalToolOfferProvider` appends every live MCP descriptor from `IMcpToolRegistry.GetDescriptors` to
the tool-capable offer; a model that leaves the node gets them only by grant or the `AllowCloudModelMcpTools` setting.
A discovery step exists but is off by default: with the `ToolRelevanceEnabled` node setting on, `ToolRelevanceChatClient`
narrows an offer of more than `ToolRelevanceOptions.Threshold` (12) resolved tools to an always-on core plus a
relevance-ranked fill, and appends the `list_tools` function (`ListToolsFunction`) so the model can discover the rest.
There is no deferred-schema mechanism: every offered tool carries its full schema.

## 4. Retention of large tool results

**Question.** If large tool results become artifacts the model can page through, should they live for the invocation,
the conversation, or an operator-defined window? Security, disk quota and resume behavior differ.

**Code state.** No artifact store. `ToolResultBudget.Apply` (`AI.Agent/Tools/Implementation/ToolResultBudget.cs`) cuts
an oversized result to its head and tail with an explicit marker in the omitted middle; the cap is
`AgentToolPipelineOptions.MaxToolResultCharacters` (65,536), overridable through the
`StoredNodeSettings.ToolPipelineMaxToolResultChars` node setting. The cut text is not retained.

## 5. Hardware acceptance floor for harness work

**Question.** Which machines and models are the release floor for harness changes (CPU-only 16 GB, 8 GB GPU, 12/16 GB
GPU, 24 GB GPU)? Adaptive routing or concurrency defaults need at least two materially different local configurations.

**Code state.** [Wiki 13 "RC evidence requirements"](../wiki/13-testing-and-validation.md#rc-evidence-requirements)
requires the GPU smoke and the `--tier rc` model matrix on "a GPU box", with models pinned in
`scripts/model-matrix/models.json`. No hardware floor (RAM, VRAM, CPU-only) is defined.

## 6. External agent interoperability

**Question.** Is invoking or resuming external agents through MCP Tasks or A2A an intended near-term feature? If not,
monitor the protocols rather than add a layer.

**Code state.** Neither exists: no MCP Tasks client or server support and no A2A package or code. The node is an MCP
client (`IMcpToolRegistry`) and an inbound MCP server ([wiki 09](../wiki/09-api-and-hubs.md)).

## 7. One invocation slot node-wide

**Question.** Should every model invocation keep sharing one slot, or should some work (interactive chat, cloud-only
turns) get its own lane?

**Code state.** `WorkerEventDispatcher._invocationQueue` is a `SemaphoreSlim` of 1/1. `ReportInvocationAssignedAsync`
waits on it, and every runner takes it there: chat (`InvocationSlotAdmission`), graph workflows
(`GraphWorkflowInvocationExecutor`), saved agents (`RunSavedAgentHandler`), integrations
(`IntegrationExecutionCoordinator`) and benchmarks (`BenchmarkRunExecutor`, `BenchmarkJudgeExecutor`,
`BenchmarkComparisonExecutor`). A parked invocation gives the slot back (`ReleaseSlotForPark`) and waits for it again
on resume (`ReacquireSlotAsync`). A turn that only calls a cloud model still queues behind a local one.

**Revisit when** measured queue delay hurts interactive turns, or cloud-only turns need their own lane.

## 8. Development Mode orchestration outside the invocation runner

**Question.** Should the Development coder run through `IInvocationRunner`, or keep its own loop?

**Code state.** `DevelopmentCoderModel.RunAsync` builds its own messages and tool set (the workspace tools and the
`submit_implementation` gateway), opens its own `ProviderCallBudget.BeginScope`, and streams through the shared
decorated `IChatClient` pipeline, which runs the tool calls. It does not use `IInvocationRunner`, so a policy fixed in
the runner does not reach it.

**Revisit when** the same policy fix is needed in both places again.

## 9. Whole-node GPU exclusivity

**Question.** Should the node keep treating the GPU as one exclusive resource, or schedule several GPU tenants?

**Code state.** [ADR 0005](../adr/0005-training-runtime-python-exclusivity-and-project-placement.md): `GpuWorkGate` is
one lock, held exclusively by training, evaluation, export and Model Lab and shared by the rest. vLLM's shared
`GpuWorkKind.VllmServer` hold refuses `GpuWorkKind.ImageJob` and the reverse (`GpuWorkGate.ConflictsShared`), because
both preallocate VRAM.

**Revisit when** a second GPU or a measured need for concurrent GPU work appears.

## 10. Whisper loads beside exclusive GPU work

**Question.** Should a whisper GPU load wait for an exclusive holder, or keep loading beside it?

**Code state.** `WhisperServerProcessSupervisor.AdmitGpuLoadAsync` asks an idle holder to leave, discards the result of
that bounded wait, and then takes only the model-load admission ticket; it takes no `IGpuWorkGate` hold. So whisper can
load beside a training run or a busy vLLM server. ADR 0005's vLLM table records this ("whisper loads beside it").

**Revisit when** an out-of-memory incident occurs while training and transcription run together.

## 11. Model Lab GGUF pairing checks shape, not lineage

**Question.** Should pairing a checkpoint with an installed GGUF prove they are the same weights?

**Code state.** `ModelLabCheckpointPreflightService.CheckPairingAsync` compares the model type with the GGUF
architecture, then hidden size and block count. Two different fine-tunes of one base pass, so a steering vector derived
from one checkpoint can be applied to other weights.

**Revisit when** steering is used across different weights (for example a vector from a base applied to its fine-tune).

## 12. Model Lab tracing reach

**Question.** Should tracing reach smaller cards and other model families?

**Code state.** `modellab.py load_model` refuses without CUDA and loads BF16 onto the GPU only; no quantized or CPU
path. The traced families are `qwen3_5`, `qwen3_5_text` and `olmoe` (`ModelLabCheckpointPreflightService.TracedModelTypes`,
`modellablib.ATTENTION_FAMILIES`).

**Revisit when** 8-16 GB cards must trace the main chat model.

## 13. Tool-result media reaches the chat, not the model

**Question.** Should a model see the images and audio a tool returns?

**Code state.** `McpToolResultProjectionAIFunction` hands the model the result's text with a placeholder per image or
audio block; the bytes ride `ToolResultMedia` so the chat UI can persist and render them. The model never sees the
media.

**Revisit when** vision tool workflows are promised.

## Parked improvements

Small items, each kept as it ships until its trigger fires.

- vLLM models never get token-estimator calibration: only `DeferredLlamaServerChatClient` schedules it. Revisit when
  context-window estimates for a vLLM model are measured to be off.
- `ProviderCallBudgeter` reduces in O(messages x units), negligible at today's history sizes. Revisit when a profile
  shows it in a send.
- `LlamaCppDirectInference.FindControlTokensAsync` retokenizes every distinct listed id with no cache across calls.
  Revisit when Direct Inference latency is measured on long token lists.
- `modellab.py _Tracer._hook` syncs with the host on every hook call (`.item()`, `.tolist()`). Revisit when trace
  throughput matters.
- Model Lab preflight sizes a checkpoint from its weight file sizes, so an FP32 checkpoint (loaded as BF16) is
  over-estimated about two-fold. Revisit when an FP32 checkpoint is refused that would fit.
- Memory fields named `vramBytes` mean reserved bytes in `train.py` and allocated bytes in `modellab.py`. Revisit when
  a UI compares the two.
- The hold-out split (`TrainingRunService.Split`) is stratified by sample kind but not grouped by related prompts, so
  near-duplicates can land on both sides. Revisit when hold-out scores look inflated.
- Known gap, not a future trigger: a generated answer after a tool call is written in the same teacher turn as the
  call, before the mocked tool result exists, and the critic never sees the result. `SampleValidationPipeline.ValidateAsync`
  stores that answer after the tool result and `train.py main` supervises every assistant turn, so training already
  teaches answers that never read the result they follow. Fixing it means a second teacher turn that sees the real
  result and writes the answer, or training the call only and masking the post-tool answer.
- Evaluation counts a provider error as a failed sample in the same denominator as a wrong call. Revisit when flaky
  runtimes skew a comparison.
- `tools/training/export.py` still has the always-on heartbeat thread `train.py` had (`_Heartbeat`), so a wedged merge
  is caught only by max duration. Revisit when an export wedges.
