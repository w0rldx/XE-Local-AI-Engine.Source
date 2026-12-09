# Changelog

All notable changes to XE-Local-AI-Engine are recorded here.
Format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/).
Versioning follows [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

**Tag convention.** Source tags are `vX.Y.Z` for stable releases and `vX.Y.Z-rc.N` for release candidates from `1.0.0`
on. The historical tester line through `0.1.0-rc.5.1` used `vX.Y.Z-rc.N.M`, which is not reused. Headings use the bare
version. Daily Development snapshots of `develop` are lightweight `dev/<version>` tags from
`.github/workflows/dev-build.yml`; they are not release tags and are not listed here. Source, tags, binaries and update
feeds live in `w0rldx/XE-Local-AI-Engine.Source`; releases through `0.1.0-rc.5.1` went through a separate tester
repository, recorded under [Historical tester releases](#historical-tester-releases-provenance).

> **This file is hand-maintained.** `cliff.toml` drives git-cliff, which generates `RELEASE_NOTES.md` for the Velopack
> package body — it does **not** generate this file. Update this file yourself when you cut a release; nothing will do
> it for you, which is exactly how it fell five releases behind once already.

## [Unreleased]

Work on `develop` since `v1.0.0-rc.2`. Nothing in this section is tagged or published.

> The source version identity in `eng/ReleaseVersion.props` still reads `1.0.0-rc.2` — the version that has already
> shipped. It is bumped when the next release is cut, at which point this section takes that version's heading.

> **Breaking (pre-release): one engine runtime provider and new model ids (ADR 0027).** Every model the node runs on
> its own runtimes is now named `rt:{runtime}/{model}`: `rt:llamacpp/unsloth/Qwen3.5-9B-GGUF:Q4_K_M` for a GGUF,
> `rt:vllm/qwen3.5-9b-nvfp4` for a vLLM model. Nothing is migrated or rewritten; set the node up again once.
> - **Downloaded model files are kept.** GGUF files, vLLM models and their records stay; a vLLM model may need one
>   re-verify, never a re-download.
> - **Re-select every stored model pick.** The node default, keep-warm, fast, background-step and knowledge-base
>   embedding models, agent and orchestration participants, graph LLM and decision nodes, schedules, dataset teacher
>   and critic models, Development coder and reviewer models, and MCP clients that name a model. An old id is refused
>   with "'<id>' is not a model id this node can route. Re-select the model for <where>." and, when the model is
>   installed, "Installed as rt:…". Node Settings lists every stale setting with its suggestion. Nothing is replaced
>   automatically: a stale default never selects another model, the cloud or a download, and startup never erases it.
>   Queued runs and Development attempts that hold an old id end with that text; a Development project's coder or
>   reviewer model cannot be changed, so recreate the project with an `rt:` model. Saving a dataset definition refuses
>   a bare model key. The speculative draft and reranker picks stay valid.
> - **Keep-warm supports llama.cpp models only.** A save that changes it to another runtime's model is refused; a stored
>   one is marked in Node Settings, warms nothing and never blocks an unrelated save.
> - **A stale knowledge-base embedding pin reports `EmbedderStale`** in search `degradations` (search ranks lexically).
>   Re-select the model in Node Settings; the indexed vectors stay valid when it is the same model.
> - **A model-less send under a Codex session with a stale node default is refused** with the same text instead of
>   going to Codex. A valid or empty default keeps today's Codex precedence.
> - **A chat pick missing from the model list is sent as picked**, never replaced by the default or the cloud: the node
>   serves exactly that model or refuses it.
> - **The OpenAI-compatible proxy, inbound MCP tools, the CLI `--model` option and the REST API take `rt:` ids.** A bare
>   name is refused with the shared text (the proxy answers 404); `/v1/models` lists `rt:llamacpp/…` ids. External apps
>   and scripts must switch. The llama.cpp-only `{modelName}` routes (model kind, GGUF inspection, download status,
>   Model Lab architecture and PyTorch index) answer 409 for another runtime's id or a malformed `rt:` id; unload goes
>   to the model's own runtime.
> - **Custom `llama-server` arguments are discarded and no longer applied.** Each model now has typed launch options,
>   `threads` and `threads-batch` (1 to the logical core count), applied on every llama.cpp build, GPU included. Setting
>   one on a GPU model makes its tuned profile stale once; it auto-fits until profiled again.
> - **Routes removed:** `vllm/*` (replaced by the `runtimes` family) and `models/{modelName}/launch-args` (replaced by
>   `runtimes/models/options`).
> - **Configuration keys removed:** `KnowledgeBase:EmbeddingProviderName`, `PlaybookRetrieval:EmbeddingProviderName`,
>   `Agent:ToolRelevance:EmbeddingProviderName` and `MemoryExtraction:SemanticDedupEmbeddingProviderName`; the embedding
>   model id names its runtime. Shipped model defaults are `rt:llamacpp/…` ids; an `appsettings` override holding a bare
>   name is stale.
> - **An operator connection stored under the reserved id `xe-vllm` no longer routes.** Rename it; the node logs a
>   warning until you do. `ext:xe-vllm/…` ids are stale and suggest `rt:vllm/…`.
> - **Direct inference:** the error code `LogprobsLocalOnly` is now `CapabilityUnsupported`. On a vLLM model with a
>   thinking switch, thinking stays on (the model's default) unless thinking-off is ticked; before, it was always off.
> - **Model Lab prompt tokens:** the response's `renderedPrompt`, and each token's `piece` and `special`, may be null,
>   and a new `measuredBy` names the runtime that tokenized.

> **Breaking (pre-release): each embedding model is embedded with its own prompt format and pooling.** The format and
> pooling now come from the model's name (nomic, EmbeddingGemma, bge-m3, or plain text with mean pooling for anything
> else) and are part of the stored vector identity.
> - A knowledge base indexed with any embedder other than nomic reindexes once. Until the scheduled reconcile (its first
>   run is one interval after start, 60 minutes by default) or a manual corpus reindex (`ReindexCorpusEndpoint`, the
>   Knowledge Base reindex action), search ranks those documents lexically and reports `EmbedderChanged`. Nomic nodes
>   are unaffected.
> - An external app that embeds with bge-m3 through the node's embeddings proxy now gets CLS-pooled vectors, which do
>   not compare with the vectors it stored before: re-embed them.
> - A per-model launch-argument override can no longer set `--embedding`/`--embeddings`, `--pooling` or
>   `--rerank`/`--reranking`: a save naming one is refused, and a stored override has them stripped at spawn.
>   `LLAMA_ARG_EMBEDDINGS`, `LLAMA_ARG_POOLING` and `LLAMA_ARG_RERANKING` are removed from the `llama-server` child
>   environment.

> **Breaking (pre-release): Qwen3-Embedding gets its own profile, and semantic memory dedup is off by default.**
> - Qwen3-Embedding now embeds with last-token pooling over the end-of-text token the pinned llama.cpp appends, and
>   its queries carry Qwen's search instruction. A knowledge base indexed with it reindexes once (lexical search with
>   `EmbedderChanged` until then), and an external app that embeds with Qwen3 through the embeddings proxy must
>   re-embed the vectors it stored.
> - Semantic memory dedup (`MemoryExtraction:SemanticDedupEnabled`) now defaults to `false`; the lexical dedup of
>   exact normalized duplicates always runs. A calibration over four embedders found that a one-word contradiction of a
>   lesson scores as close as a true duplicate, so the cosine layer would drop lessons that reverse a live memory. Set
>   `MemoryExtraction:SemanticDedupEnabled=true` to re-enable it; its threshold stays 0.92.

> **Breaking (pre-release): Dev Workflows is retired (ADR 0023).** Graph Workflows runs development work through its
> `DevTask` node instead; start from the Graph samples "Development intake" (`dev-intake`) and `research-plan-approval`.
> - The upgrade drops every stored Dev Workflow row without export: definitions, runs, work items and rule sets, plus the
>   run artifacts on disk and the Workflow-kind work sessions those runs drove, with their conversations. Development
>   tasks a run created stay on the Development page.
> - The `development-workflows` REST family, its run hub and the Dev Workflows feature switch are gone; a saved
>   `devWorkflowsEnabled` is ignored.
> - The "Work Session — Repository Research" persona is no longer seeded: no work session reads a bound repository
>   any more. A node that already has it keeps the row until it is deleted.
> - The inbound MCP tools `list_workflow_runs` and `get_workflow_run` keep their names but now read Graph workflow runs,
>   with a new payload (definition ids, trigger source, node kinds; no work items).

> **Breaking (pre-release): the upgrade backfills and legacy-format readers for older data directories are removed.**
> A data directory written before each change below now gets the visible behavior listed instead of a silent repair;
> re-create the data directory if that is not acceptable.
> - Chat rows an older build stored as plaintext stay readable but are no longer re-encrypted on disk. Re-create the
>   data directory to get a fully encrypted store.
> - Any conversation without a title now stays untitled: one created through the API or MCP without a title, one
>   renamed to blank, or one whose title the title-encryption migration cleared. Its title is no longer re-derived at
>   restart.
> - A node set up before the external-access profile existed is asked to choose it at the next sign-in, and one set up
>   before the interface mode existed keeps the Advanced navigation it had. Until the profile is chosen, the three
>   automatic outbound checks wait: the app-update check, the llama.cpp update check and the desktop first-run model
>   download.
>   Operator-started downloads, web access, cloud chat and llama.cpp runtime acquisition run as before. A null sandbox
>   profile keeps reading as `low`.
> - The knowledge-base embedding pin lives in `node-settings.json` and is no longer restored at startup. A corpus
>   indexed before the pin existed, or one whose settings file was reset or deleted, stays unpinned until the next index
>   commit pins it; a search that resolves another embedder meanwhile reports "embedder changed".
> - Knowledge-base vectors written before ingest-time normalization are no longer normalized at startup, and vector search
>   always scores by dot product. Those vectors already carried the `legacy:unversioned` identity, so search never scores
>   them: their documents show as stale until reindexed, as they already did.
> - A Development project created before command profiles existed is not given one any more: its runs fail with "The
>   Development project has no command profile. Re-register the repository", so create the project again.
> - A flat, pre-v2 cloud-connection file is moved aside as unreadable: re-enter the cloud connection.
> - The compute runtime provisioned by an older build reads as an incomplete provision and is rebuilt on next use. The
>   pre-store `uv`, `pythons` and `uv-cache` directories under the compute and training runtime folders, and the
>   compute runtime's old `scratch` directory, are no longer deleted: remove them by hand.
> - An interrupted model download from the older per-operation partial layout restarts from byte 0 (the old partials
>   are reaped after a day). A model downloaded before the metadata sidecar existed answers "conflict" to a new download
>   of the same model: delete it, then download again.
> - On desktop, image models that exist only in the old install-directory folder are no longer used: download them
>   again.
> - An extracted-text cache an older build wrote as `<fileId>.md` is no longer read: such an attachment is reported as
>   not sent. Upload the file again.
> - A knowledge document that failed with the old "Extraction failed (…)" text shows that text untranslated.
> - A run-agent schedule that still stores a 600-second maximum runtime is now held to 600 seconds; clear the field to
>   derive the limit from the node's request timeout.
> - The seeded work-session personas keep the misspelt `get_current_time` clock tool if an older build seeded them:
>   delete the persona to have it re-seeded, or add the clock tool by hand.
> - A pre-provenance managed CUDA build record is no longer re-validated at startup; it is kept like any record outside
>   the managed source-build tree. A launch-fallback file's old backend-only entries are ignored, as before, but no
>   longer rewritten.

> **Breaking (pre-release): the Ollama runtime and its model list are removed.** llama.cpp is the node's local chat and
> embedding runtime. Models held by that runtime can no longer be used through this engine, and their files are left
> untouched: download or import a GGUF to replace them.
> - `XE_OLLAMA_*` environment variables and `Ollama:*` configuration are ignored. Stored model-to-runtime rows naming it
>   are deleted by a migration, so those names route to llama.cpp and fail like any model that is not installed: a chat
>   turn fails with a not-installed error instead of a capacity refusal.
> - `ollamaEndpoint` is gone from node settings. A stored settings file carrying it still loads, but a save request
>   carrying it is rejected with a 400, so update any client that sends it.
> - `GET models/running` is removed in favour of `GET model-fit/running`. `xe models` no longer shows VRAM, and its
>   `--json` output loses `sizeVramBytes`.
> - `ListLocalModelsResponse` loses `isAvailable` and `error`.
> - Background models accept only an installed GGUF. A model-fit request naming that runtime as its provider is rejected.
> - A requested model is no longer substituted when it is missing: the turn fails in its provider instead of falling
>   back to the default model with a notice.

> **Breaking (pre-release): custom request headers on OpenAI-compatible connections and the template that prefilled
> them are removed.** "Add provider" offers the OpenAI-compatible endpoint and Azure OpenAI v1 templates.
> - A connection sends no custom request header any more. Stored header rows are ignored on read, never sent, and dropped from
>   the encrypted connection file on the next save of any connection; an endpoint that needs an extra header is reached
>   through a local proxy that adds it.
> - The external-provider API loses `headers` on the connection response, the save request and the probe request.
> - Azure AI Foundry custom headers are unchanged.

> **Breaking (pre-release): re-create existing Development projects after this upgrade.** The Development command-profile
> catalog moved from `v2` to `v3` (the new `python-pytest` profile). A project created before the upgrade keeps its
> stored `v2` profile, and every attempt, validation, review, apply and Dev Workflows Tool node on it is refused with
> "Re-create this Development project to adopt the current command profiles". Create a new project on the same
> repository; it detects and stores the current profile. There is no in-place upgrade.

> **Breaking (pre-release): two graph workflow lint findings now refuse validate, save and import.** An `All` join fed
> only by mutually exclusive branches of one Condition or DecisionModel (always skipped), and an `upstream.<key>`
> binding where `<key>` has no edge into the node (fails at run time), are validation errors instead of warnings. A
> stored graph with either defect still runs as before, but it can no longer be saved or imported until fixed: set the
> join's `joinPolicy` to `Any`, and add an edge from `<key>` to the node or read the value through a node that has one.
> The `input.<x>` shortcut finding stays a warning.

> **Breaking (pre-release): Development Mode runs inside the filesystem boundary where the host has one.** On Linux
> with bubblewrap, the coder and validation sandboxes now see only the workspace (or validation tree), their runtime
> directories, and read-only views of the package folder, `.git/config`, committed-credential shadows and the host
> toolchain, with no network. A repository whose `NuGet.Config` points at a host-only local feed or fallback folder no
> longer restores there (`NU1301`): make its packages reachable through the task's warmed package folder, or set
> `RestoreIgnoreFailedSources`. A host without the boundary (Windows, macOS, Linux without bubblewrap) keeps running
> Development under the `low` profile with a persistent "No filesystem boundary on this host" warning on the
> Development page and in validation reports; under `high` it is refused with the profile's remedy. A venv made through
> a version manager's alias (mise, pyenv, asdf) works behind the boundary. A toolchain tree the boundary refuses (one
> under `/tmp`, group-writable, or inside a protected folder) is left out and logged, and a validation that then misses
> its runner says the runner was unreachable behind the boundary and names the tree, instead of "not installed".

> **Breaking (pre-release): dependency and runtime majors.** The node applies the new EF migration
> `UpgradeQuartzSchemaTo46` at startup (Quartz 4.6.2 refuses to start on an unmigrated `QRTZ_` schema; job and
> trigger rows are kept). The managed Python minor is 3.14: an installed 3.13 training runtime shows `UpdateRequired`
> and needs a reinstall, and the compute environment reprovisions itself. The training lane moves to torch 2.13 on
> the cu129 index, so training needs an NVIDIA driver that supports CUDA 12.9. Frontend development needs Node 26.

### Added

- **One models surface for every runtime (ADR 0027).** Search on the Models page shows a section per runtime (GGUF on
  llama.cpp, safetensors on vLLM) with compatibility and fit, catalog cards per model with each runtime's "Tested
  configuration", and one installed list with "Verified on this node", typed launch options and delete. Simple mode lists
  only Ready runtimes, with one line for each that still needs setting up and nothing for an unsupported one. Runtime
  cards in Settings show status and management from the new `runtimes` API
  (`GET runtimes`, search, inspect, add, download, verify, options, fit). `PUT runtimes/models/options` answers 404
  for a llama.cpp model the node does not hold and stores nothing.
- **A llama.cpp model can be verified on this node.** The load test launches the model exactly as normal serving would
  and grants the badge only when that launch came up on its first try; a later change of profile, binary, threads or
  the node's llama.cpp launch settings clears it. Verification stays optional for llama.cpp and required for vLLM.
  Verify may download the llama.cpp runtime; reading the badge never does. Without enough free VRAM for the tuned
  launch, Verify answers busy and keeps a stored pass. A reranker GGUF is verified with a rerank request, not as chat.
  Deleting a llama.cpp model also clears its launch options and its verification.
- **Direct inference and Model Lab prompt tokens on vLLM.** Token probabilities (up to 20 alternatives) work on vLLM
  models, and Next token runs on a downloaded vLLM model; its prompt tokens are measured only while that model is
  already loaded, without a rendered prompt or control marks. The API returns each piece as the tokenizer's vocabulary
  entry; the page reads a byte-level vocabulary's entries back to text and shows the raw entry in the readout.
- **The inspect step lists GGUF variants in a fixed order:** the recommended variant first, then by size, smallest
  first, with speculative-decoding drafters last. A GGUF from an unverified publisher now asks for the same
  confirmation tick as a vLLM model before Add. Adding a GGUF now sends the inspection's manifest digest and byte count
  and is refused when Hugging Face does not confirm the repository id; a quant published only as split parts is not
  offered, and a cancelled download is not resumable: add the model again from search.
- **Model Lab: OLMoE traces with measured expert routing.** Model Lab now traces OLMoE checkpoints
  (checked on `allenai/OLMoE-1B-7B-0924-Instruct` with its GGUF) besides Qwen3.5, for traces, the logit lens, steering and
  **Record attention**. A trace of a mixture-of-experts checkpoint records, for every generated token and routed block,
  the expert ids the router chose and the exact bf16 weights the experts received; the stepper shows them as "Routing
  used to predict this token" (measured), with the selected block's weights and its most picked experts over the run
  (derived), and says that the GGUF in llama.cpp may route differently. New `GET model-lab/experiments/{id}/routing`. The
  checkpoint preflight now returns `modelType`, `attentionSupported` with `attentionRefusalMessage`, and
  `traceRefusalMessage` (a config with `output_router_logits` set cannot be traced but can be steered), and refuses a
  checkpoint whose family does not match the GGUF's architecture with `ArchitectureMismatch`, even at equal sizes.
- **Model Lab follow-ups.**
  - **Fused Q/K/V labels.** Llama and Qwen3.5 GGUFs, both Qwen3.5 families including their MTP blocks, now label
    Q/K/V, and Qwen's gate, for the file's own storage: separate `attn_q/k/v`, rows of a fused `attn_qkv`, or a mix of
    both. OLMoE already did this.
  - **Both storage forms in the texts.** The explanations name both forms and the optional bias.
  - **Missing block.** A jump to a block that the file does not contain says so instead of opening Embedding.
  - **Show block** is offered only for a block the run routed.
  - **Clear button.** The trace overlay's clear button has a name and is reachable by keyboard.
  - **Narrow screens.** The tensor table's scrollbar is visible, and it scrolls by keyboard. The sticky tab and action
    bars stay above sliders and segmented controls.
- **Developer scripts.**
  - `scripts/run-backend-tests.sh` detects when `dotnet`, `python3` or `node` is a mise shim. It then inserts the real
    tool directories from `mise bin-paths` right before the shims entry on `PATH`, so tools placed earlier keep
    winning. An inherited `DOTNET_ROOT` is never consulted. The Development sandbox cannot bind a shim's install root,
    and the release-contract tests' isolated `HOME` blinds the shims.
  - `scripts/dev-start.sh` explains a missing or failing Aspire CLI:
    - when the CLI is missing, it gives the install command for the matching version;
    - when the CLI is present but fails, it shows the probe's error and, under a scratch `XDG_DATA_HOME`, the
      `MISE_DATA_DIR` remedy.
- **Model Lab: one complete mixture-of-experts investigation on OLMoE.** An `olmoe` GGUF (such as
  `allenai/OLMoE-1B-7B-0924-Instruct-GGUF`) is now `detailed` in the Architecture tab: one operation graph with the
  whole-projection Q/K norms, NEOX RoPE, the router, top-k experts whose chosen probabilities are used as is, and no
  shared expert, explained at three levels in English and German, with Hugging Face names for every tensor
  (`ffn_gate_exps`/`ffn_up_exps` are `sliced` halves of transformers' in-memory `mlp.experts.gate_up_proj`); a
  file that stores Q, K and V fused in one `attn_qkv` gets the same graph with its Q/K/V nodes labelled as rows of it (a file mixing both layouts names both). With an
  OLMoE trace laid over the file, the selected block shows its most-picked experts in that run and how often (derived from
  the measured routing), and the stepper's routing panel has **Show block in Architecture**. An overlaid run that was
  deleted is no longer shown.
- **Model Lab: the Architecture tab describes Qwen3.5/3.6 mixture-of-experts GGUFs.** A `qwen35moe` file (such as
  Qwen3.6-35B-A3B) is now `detailed` instead of `overview`: Hugging Face names for the router, the routed experts and the
  gated shared expert, and one operation graph per block kind with the router, top-k selection, experts and shared
  expert, explained at three levels. A row that is one half of a fused `mlp.experts.gate_up_proj` is labelled
  `sliced`, and a note says the names assume a checkpoint that stores the experts fused.
- **Model Lab: a logit lens in the trace stepper.** Every Qwen3.5 trace now reads each block through the model's own
  final norm and output head at every generated step: top 5 tokens, the chosen token's probability and rank, and the
  readout's entropy, labelled as a derived analysis. The last block is the model's real output. New
  `GET model-lab/experiments/{id}/lens`.
- **Model Lab: step through a saved trace and see real attention.** A trace's result can be replayed token by token
  (blocks, candidates). A Qwen3.5 trace started with **Record attention** also stores each full-attention head's
  strongest 32 positions per generated token, recomputed beside the SDPA kernel so the output stays unchanged; linear
  blocks show that they have no attention matrix. New `GET model-lab/experiments/{id}/attention/{layer}`.
- **A shorter first run** — a fresh install asks for the account, the recovery code and the external-access choice only,
  with "Step n of 3" on each screen. It starts in Simple mode with the Low sandbox profile; after the first answer a card
  offers both choices once, and both stay in Node settings. An install that already chose keeps its choice.
- **Scheduled agent answers are readable** — a successful "Run a saved agent" job now keeps its prompt and answer,
  encrypted like a chat, and the run detail opens them with "Open answer" in a read-only view that can delete them. They
  never appear in the chat list, search or export, run history still holds no prompt or answer text, and an answer is
  removed with its run by the scheduler history retention. Failed and cancelled runs keep nothing (ADR 0024).
- **Home is the landing page again** — `/` renders Home instead of redirecting to Chat, and Home is the first navigation
  entry. A greeting card starts a new chat or continues the last one, and on a node with no chat model says so, links to
  Models and shows the first-run model download. Recent chats lists the last five conversations by activity. In Advanced
  mode a usage card shows the last 30 days of chat and integration runs (tokens, runs, estimated cost), capped at the usage
  retention window, with a link to `/usage`. Every "go home" target (disabled-feature redirects, setup pages, the
  not-found page) now lands on Home. The one-time AI notice opens on the first page after sign-in, whichever it is,
  instead of only on Chat. An Activity card lists running and failed model downloads and imports and the llama.cpp
  runtime download, with progress, the reason for a failure, a link to where to act and, for the runtime, a retry. The
  runtime-download banner above every page is gone: a header chip on every page and screen size shows how many
  operations run, turns into "Action required" while one has failed, and links to Home; a finished or failed operation
  also shows one notification. In Advanced mode an Upcoming card lists the next five scheduled job runs with their local
  time and a link to the scheduler (absent while the scheduler is off), backed by the new `GET scheduler/upcoming`. On
  the desktop app a What's New card shows the release notes the last update check read from the update feed for the
  running version, and names a newer version when one is available (`GET app-update/release-notes`); it never starts a
  check of its own and is absent before the first one.
- **Steered runs on the private evaluation server** — the transient harness can apply a control vector and run several arms under
  one runtime lease (`RunArmsAsync`). llama-server drops a vector of the wrong size or layer without failing, so the harness compares
  the file with the GGUF first and refuses before starting anything. No page uses this yet. `--control-vector*` is now a managed flag:
  a per-model launch override can no longer set it, and a stored one is stripped at launch.
- **Model Lab traces** — a Trace tab on `/model-lab` runs a checkpoint's layers through read-only hooks on the GPU and saves what they measured: three
  layers, up to 128 tokens, a size-capped trace, encrypted at rest, newest 20 kept. It runs on the training runtime, Linux only, one job at a time. A loaded
  model refuses the start with a message to eject it; a chat that needs a local model waits with a notice until the job ends or is cancelled. A checkpoint above
  the card's fit limit is refused before any download, with the reason. A checkpoint already on the node can be picked and traced with no network, and
  it cannot be deleted while an experiment uses it (409 `in-use-by-experiment`). A checkpoint of a model type Model Lab has not traced is refused before its
  weights are downloaded.
- **Model Lab steering** — the Trace tab starts a steering run from an editable starter set, with test prompts, a layer that shows its kind, and a scale, and shows baseline, vector and random control side by side with what they cannot say. Through the API, `POST model-lab/experiments` takes an optional `steering`: two contrasting prompt sets, more test prompts, an optional layer and a
  scale. The job derives a vector from the checkpoint with hooks, then runs baseline, vector and a random control of the same norm on the installed GGUF, on the same prompts
  and seed. The arms, the layer and its kind, the scale, the runtime, build and hashes are saved encrypted in the row's `result`, arm by arm, so a failed or cancelled run keeps
  what finished. Block 0 and layers past the model's trunk are refused before anything runs (`InvalidLayer`). Pairing is by shape only: a different model of the same shape
  takes the vector silently. `model_lab_experiments` gains a `kind` column; existing rows read as traces. Model Lab's strings moved out of the app-wide locale files into chunks of their own.
- **A refused request says why** — a 400 from field validation now shows its fields' own reasons wherever the page shows the server's message, instead of "One or more validation errors occurred."
- **Model Lab's edges** — a delete of the checkpoint during a start's wait for the runtime is refused, and the start re-reads it after taking the gate; a job with no
  task yet is cancelled by a host stop; a following page always gets a last State event, Failed when the row could not be saved; a missing compiler's message says there
  is no gcc or clang on the node's PATH; a trace that cannot be read is no longer labelled Measured; the checkpoint form shows when its own reads fail. A control vector
  holding non-finite values or only zeros is refused before anything starts, on every harness run. A `llama-server` self-check that cannot launch now logs why.
- **Model Lab checkpoint preflight** — `POST model-lab/checkpoint-preflight` answers whether a Hugging Face checkpoint can be
  traced on this card (its safetensors size plus about 2 GiB against the card's total memory) and whether it pairs with a chosen
  installed GGUF (embedding size and block count), before any weight is transferred. Only `config.json` is fetched. No page uses it yet.
- **Model Lab** — a new page (Models → Model Lab, Advanced only). Same-prompt A/B runs one prompt with one seed and the same
  sampling against two installed llama.cpp models, one after the other, and shows outputs, token counts and timings side by
  side. Nothing is saved. The page states that identical settings do not guarantee identical results and that a difference
  alone is not evidence of a meaningful effect. An Inspect tab opens the GGUF inspector for a chosen installed model; the
  tab in the model details dialog stays.
- **Token probabilities in Direct Inference** — for an installed llama.cpp model, a request can ask for 1 to 20 alternatives
  per entry and the page lists what the model returned, labelled as pre-sampling output rather than an explanation. Entries
  are not tokens, and the list says so: multi-byte text merges, and a stream can omit entries.
- **Direct Inference** — a new page (Models → Direct inference, Advanced only) streams one optional system prompt and one
  prompt to a chosen local, external or cloud model with no agent, tools, history or persona, and persists nothing. It
  shows token usage and, for llama.cpp models, prompt/generation timings, tokens/s and time to first token. Out-of-range
  sampling values are refused (chat keeps skipping them). A request runs under the node's maximum message request
  timeout, counted from when it takes the slot, and ends with a `Timeout` error. With no Max output tokens, a llama.cpp
  model is capped at 16,384 tokens, thinking included, and an answer cut off by a limit says so. Cloud and external
  models get no default: only the timeout and any value you type apply, and the Codex subscription backend ignores a
  typed value too. New `LocalChatHub.StreamDirectInference` hub method.

- **GGUF tensor inspector** — the model details dialog has an **Inspect** tab for installed llama.cpp models: header
  metadata plus every tensor (name, shape, ggml type, size) grouped per block. New
  `GET /api/local/v1/models/{modelName}/gguf-inspection`. A strip shows each block's kind (linear or full attention,
  MTP) and marks MoE expert blocks, and a table the bytes per tensor type. Each block's accordion row names the same kind
  and expert state, so keyboard and touch users get it too. **Compare with** lists the other installed variants of the
  same repo and shows the total bytes, the difference and the tensors that changed type, per block, with no API change.

- **Plain conversations** — a chat conversation can be switched to plain mode from its header. A plain turn runs with
  no agent (not even the Default Assistant), no persona or BaseScaffold, no tools, knowledge base, skills or memory
  extraction, and sends the conversation's optional custom system prompt verbatim, or no system message at all.
  History, attachments, compaction, sampling and reasoning effort are unchanged, and toggling affects later turns only.
  A send that picks an agent on a plain conversation is refused, and a branch of a plain conversation stays plain. New
  `PATCH /api/local/v1/chat/conversations/{conversationId}/plain` and an optional `conversationId` on
  `GET /api/local/v1/chat/context-estimate`, so the pre-send estimate charges the custom prompt or nothing, and no
  tools; the `AddPlainConversations` migration adds the `is_plain` flag and the encrypted `plain_system_prompt` column
  to `conversations`.

- **Python repositories validate with pytest in Development Mode** — a repository with no .NET solution or project and
  a `pyproject.toml`, `pytest.ini`, `setup.cfg` or Python files under `tests/` is detected as the new `python-pytest`
  profile. Its gate runs `git diff --check` and pytest through an isolated `python3 -I -B` with an engine-owned launch,
  with network off and no install step, reads pytest's summary line (zero tests run never passes), and protects
  existing `tests/**/*.py`, `test_*.py` and `*_test.py` from agent edits. pytest is imported before the workspace joins
  `sys.path`, after the standard library and before site-packages, and test modules load in `importlib` mode, so
  neither a repository `pytest.py` nor a standard-library name (`pdb.py`, `src/unittest/`) stands in for the runner,
  and an installed copy of the project does not stand in for the patch; every pytest configuration file, the repository's and
  any ancestor directory's, is replaced by an empty one, conftest discovery stops at the workspace, and host plugins do
  not autoload. **The repository's own pytest settings (`addopts`, `pythonpath`, markers) are ignored.** An attempt
  that adds, edits or removes a file the runner loads as code (`pytest.py`, `_pytest/`, `pluggy/`, any `conftest.py`,
  compiled bytecode, a root or `src/` module named like a standard-library module, an interpreter-startup hook (`sitecustomize`, `usercustomize`) or a pytest dependency) is refused. Patch evidence is staged in an
  engine-owned repository, and validation and the reviewer's tools run in a fresh clone of the base commit plus exactly
  the stored patch under fresh home, tmp and dotnet directories, on every profile, after the coder's sandbox is
  killed. What a command leaves in the task worktree, its `.git` or its `HOME` (an ignored `.pyc`, a nested `.git`, a
  replace ref, an index bit, a `.gitconfig`, a git excludes file, an MSBuild user import) no longer reaches validation;
  a nested `.git` is refused. Sandboxed git reads no global or system config. The package folder is read-only to the
  coder and to validation and written only by the base commit's warm restore, where the backend has a mount layer; on
  the process provider, Development's default, it stays writable, and a command can still write anything the node's user can. The patch's
  own tests and build files still run, so the reviewer stays the control for them. pytest is never bundled or downloaded: the
  operator installs it for the host `python3`, and a host without Python or pytest fails validation with a message
  saying so.
- **Dev Workflows intake template that classifies, then routes** — the seeded `dev-intake-v1` template starts with
  one classifier that sorts a request into feature, bug, question or unclear. A feature and a bug each get their own
  research, plan and approval gate, then share one implementation tail behind the integration gate; a question gets a
  written answer and an unclear request a note on what is missing, and both end there. Agent nodes may declare an
  `outputSchema` (a flat set of string, number, integer and boolean fields): the session must hand in a matching
  `output` to finish, edges route on `output.*`, and a definition whose classifier leaves an answer unrouted is refused
  at save (`GRAPH-5`).
- **Dev Workflows hold the plan and the verification to the request** — every Agent node run is now handed the work
  item's request, not only the first one. The seeded plans keep every name, signature and interface the request
  specifies and list any departure under "Deviations from the request". Both `verify` nodes judge a patch against the
  request first and the approved plan second, and refuse a task that matches the plan but not the request. On the
  intake template an unclear request now ends with `questions.md`, the questions for the requester. There is no
  clarification loop yet. Untouched seeded definitions are upgraded on the next start.
- **Settings that wait for a restart are visible** — the node reports which settings apply only after a restart
  (`restartRequiredFields`) and which saved values the running node has not applied yet (`pendingRestartFields`,
  compared against the values it started with). A persistent banner lists them on every page; inside the desktop app
  it offers **Restart now**, which restarts the engine in place (exit code 12 asks the shell to relaunch it); a browser
  session is told to restart the node.
- **Why the model is loading, and how long it took last time** — the chat loading indicator names the model and the
  reason (first load, unloaded after idle, evicted for the loaded-model cap or for memory) with the last load duration.
- **Per-turn throughput in chat (Advanced UI mode)** — one muted line under an assistant reply: time to first token,
  tokens per second and cached prompt tokens; persisted with the message and returned on the REST message. The support
  bundle gains `perf.json` with the last 20 turns and the last load per model (numbers and scrubbed model names only).
- **Startup phase timing** — the node log shows the elapsed time of each startup phase and of every hosted service that
  takes 100 ms or more to start, plus a summary line.
- **Flint in the curated catalog** — Recursive's Flint (39.8B total / ~2.5B active mixture-of-experts coding-agent
  model, 256K context, Apache-2.0) is a tier-S entry under the coding, reasoning and general use cases, marked Tested
  at `UD-Q4_K_XL` after a full model-matrix pass. It thinks by default and switches thinking off through the reasoning
  budget only; its repository ships no `Q4_K_M`, but `UD-Q4_K_XL` ranks on the quant ladder, so it reaches "Recommended"
  when it fits. Needs llama.cpp b11803 or later, so it is hidden on a node whose runtime is older.
- **Per-model API surface for external connections** — each model registered on an OpenAI-compatible external
  connection declares whether it answers on Chat Completions (default) or the Responses API, chosen in the model row of
  the connection editor. Responses models run statelessly (`store=false`, encrypted reasoning replayed from memory in
  tool loops, reasoning parameters only for models declared reasoning-capable), so one gateway connection can mix
  models that support only one of the two endpoints. The Codex provider shares the same request builder.
- Windows portable build ships `uninstall-xe-local-ai-engine.ps1` next to the app; it stops the node (and stops if a process survives), refuses a data folder that contains the extracted app or is a junction or symlink, and removes the data folder only on confirmation, with a typed `delete key` when `node.key` is present. The installer page and FAQ point at it.

- **Native decision models in graph workflows** — a `DecisionModel` node can name the new `systemone` provider and run
  Laya, Kev-4B or Julia-1 (or any GGUF that declares a decision type) through llama-server, asking a choice, a yes/no
  (`noul`) or a score question. The node output carries the model's own probabilities, confidence, yes-likelihood or
  score, which are not calibrated and route through ordinary conditions. The three models are listed in the curated
  catalog under the new `decision` use case, install through the usual repository download, show as kind Decision and
  never appear in the chat picker. Selecting one, or an embedding, reranker or draft model, as the node's default chat
  model is refused with a 400; the select route used to answer 200 even when the selection was rejected. Needs
  llama.cpp b11669 or later.
- **Delete a finished graph-workflow run** — the run toolbar offers "Delete run" on a finished run; after a
  confirmation the run, its node results and its event log are removed for good and the workflow itself is kept
  (`DELETE graph-workflows/runs/{runId}`, 409 while the run is still live).
- **Support and operating docs** — a `SUPPORT.md` at the repository root, a front-page table on the README that
  points at requirements, install, updates, uninstall, privacy and support, the startup exit codes 5, 7, 8, 9 and 10
  and the no-llama.cpp-runtime case in the troubleshooting page, and user-guide pages for External Apps and cloud
  providers. The persistence wiki records the supported upgrade sources for 1.0 (any `1.0.0-rc.2` build or later) and
  why migrations are not squashed.
- **Per-connection cloud permissions** — an external connection declared Cloud can grant its own models any of the five
  cloud permissions (read local data, run unattended, web tools, MCP tools, sub-agents) in a new "Cloud permissions for
  this connection" block of its editor, so a trusted private gateway gets them without opening the node-wide switches
  for every cloud model. A grant never changes the connection's locality, a Local connection ignores its grants, and
  `run_python`, AgentHome commands and command custom tools stay closed to every cloud model. Every withheld notice
  and unattended-run refusal that a grant can lift now names the grant on the model's external connection as the
  alternative to the node-wide switch, and an orchestration's shared attachments and knowledge now reach it when every
  cloud participant's connection grants local data.
- **Sandbox security profile** — the operator chooses `low` (today's behaviour, and the default) or `high` on the card
  offered after the first answer, and changes it on the new **Sandbox & isolation** section of Node settings, with a
  confirmation when lowering. Under `high`, every containment axis a workload declares it prefers (egress denial, a
  stable filesystem boundary, resource ceilings) becomes a precondition and is refused fail-closed, naming the profile.
  The Development isolation table now shows what is required and whether it is satisfied. The execution-previews switch
  moves into the same section. Upgraded nodes read as `low` without being asked. The setting is Operator-only and
  absent from every agentic surface. On Windows, and on Linux without a systemd user scope, `high` refuses every
  executing workload.
  [ADR 0020](docs/adr/0020-sandbox-security-profile.md).
- **Node database backups** — the operator can list the node's database snapshots, take one on demand, and restore
  one through `node/backups`. A restore checks the snapshot, stops the node, and is applied at the next start before
  anything opens the database; the replaced database is kept beside it. The list also says whether this start's
  pre-migration backup ran, was skipped or failed. Database only: the node key, settings, credential files and
  on-disk blobs are not part of a snapshot.
- **Dev Workflows** — a development task is described as a graph and executed by the node. Agent, tool, dev-task,
  validation and apply nodes; a decomposition that grows a run into the work it finds; an operator gate in front of
  anything that writes; and scoped rule sets whose text reaches the coder and the reviewer. Runs are durable and
  encrypted, survive the engine dying under them, stream over a SignalR hub, and record per-node cost, the route
  taken and a failure class from a closed vocabulary. An agentic MCP client can observe a run without moving it. The
  module ships **off by default** (`DevWorkflows:Enabled`).
- **Graph Workflows** — draw a workflow as a diagram and run it. Nodes are agent turns, built-in read-only tool
  calls, conditions, fan-out and fan-in, an approval step that waits for a person, and a start and an end; edges
  carry a single declarative comparison against the previous node's output. A run pins its own copy of the graph, so
  editing a workflow never rewrites history, and it is executed from the database — a run survives closing the
  browser and survives restarting the app. The run view draws the pinned graph, live progress arrives over a SignalR
  hub, and every run keeps an append-only event log you can read after the fact. A tool step may only call a
  built-in, read-only tool that needs no approval; the check runs both when the workflow is saved and again when a
  run starts, so a tool that stopped being read-only stops running. The editor shows the server's validation
  warnings — a node reachable only through a Pause, a response schema carrying constraints the runtime drops —
  without blocking Save. Graph Workflows ship **on by default**.
- **Agent Work Sessions** — a long-running agent task is a durable session rather than a chat turn: a step loop over
  a persisted work plan, checkpoint summaries, encrypted artifacts, two seeded personas, park-and-resume bounds
  validated at startup, and its own pages and notification hub. Every step records what it consumed. A workflow run
  can own a session, and only the owning run may drive it.
- **External integrations** — an outside caller can trigger a saved agent over an API-key-authenticated surface,
  follow the execution as Server-Sent Events, replay persisted events, and continue caller-managed sessions across
  turns with an `emit_output` built-in tool and a compaction bound. Invocations are deduplicated and hard-bounded at
  admission; executions, sessions and keys are listed, paged and cancellable from the UI. ADR 0008.
- **External Apps** — install and run curated containerised applications on an engine-owned Docker runtime. A
  fail-closed manifest catalog with remote refresh and a persisted last-good cache; digest-pinned, loopback-only
  containers with no GPU and no user override; the full install / start / stop / restart / reset / uninstall /
  update lifecycle with held ports, a boot reconciler and content-free failure translation; permission diffs and
  secret-masked variables in the install dialog; and a live hub. A separate engine-owned **container bridge** lets
  an application container reach this node's local model server without exposing it, and an app whose installed
  manifest needs a bridge this node did not open is refused at admission. ADR 0010 and ADR 0011.
- **Audio transcription** — a whisper.cpp runtime with its own model catalogue and a managed CUDA build lane;
  encrypted transcription sessions and batch file transcription with their own SPA feature area; a live segmenter,
  session registry and transcription hub; and browser microphone capture driving a live session UI. ADR 0012.
- **A sandboxed `run_python` compute tool**, off by default, running inside a new **bubblewrap-isolated launch
  mode**: fd-bound mounts, a per-sandbox jail disk cap, a scope kill authority, and isolation helper binaries
  resolved through a root-owned trust rule. Roles now declare requirements and a backend is *selected* rather than
  named, each role's served isolation posture is reported to the operator, egress denial is a per-node requirement,
  and Development Mode containers gain a pinned and verified seccomp profile plus a sweeper for containers a
  previous run leaked. ADR 0007.
- **External OpenAI-compatible providers** — register an arbitrary OpenAI-compatible endpoint as a model source.
  Models carry a namespaced id, are gated everywhere by their declared trust, are kept out of the local lists with
  their own picker sections, and report whether they honour a graded reasoning effort (a model that ignores it is
  offered binary reasoning instead). Connections have a probe endpoint and a settings page, and training never runs
  against an external model.
- **Reasoning control** — a per-request thinking budget, sized against the room the prompt leaves, clamped to the
  launched context window, and skipped where llama.cpp cannot enforce it. Alongside it an **`auto` reasoning
  effort** that dispatches per turn through a deterministic tier selector, with a designated fast model behind
  locality, capacity and liveness gates and a visible notice on the turn it changed.
- **Tool-relevance filtering** — the tools offered to a turn are ranked node-side by embeddings, degrading to a
  lexical selector on its own timeout, with `list_tools` kept above the threshold as the escape hatch and a
  `ToolsFiltered` notice on the turn. Exposed as a live node setting with a per-agent opt-out.
- **Benchmark suites and statistics** — quant fidelity measured with `llama-perplexity` against a shipped corpus and
  an operator-chosen KLD base; pairwise cohort judging ranked through one fit with intervals and the verdicts behind
  them; task-item suites that freeze one run per item, stamp the cell it belongs to, and compare two to six cells
  with a paired-difference bootstrap over the items they share; rubric criteria that say how they are decided, so a
  verifiable one is judged without spawning a model; a code-execution preset scored on a two-process harness; a
  seeded single-needle long-context generator; charts beside the runs table; and a benchmark matrix that can run on
  a schedule.
- **External access profiles** — a node decides its outbound posture before anything reaches the network, and that
  decision parks the application-update, runtime-update and first-run model-provisioning services until it is made.
  The chat streaming indicator now ticks model-load elapsed time from the server's own timestamp and survives a
  reload.
- **MCP server trust tiers** — every configured MCP server is classified by how much of this node it is trusted
  with, and a sandboxed stdio server runs inside the isolation substrate under host-toolchain ceilings rather than
  on the host. The tool catalog also reports each tool's unattended behaviour, so `ask_user` is no longer counted as
  failing an unattended run.
- **Development Mode projects carry more than one task.** An attempt says why it was sent back, validation fails
  when an attempt changes a dependency manifest, the package cache is warmed from the base commit before the attempt
  runs, committed credentials found in a repository are shadowed read-only, and the coder and reviewer prompts are
  persisted as attempt artifacts with the gate verdict logged.
- Local runtime: a node-settings **KV-cache type** knob folded into the launch-policy fingerprint with per-type
  fallback keying; expert-offload placement emitted as `--cpu-moe` under a versioned launch identity and carried
  into the frozen replay; the `draft-dflash` and `draft-dspark` speculative modes; and multi-head latent attention
  KV lengths clamping the model-fit KV estimate.

- **Chat workflows** — Chat graph workflows run from the chat composer with ChatInput and DecisionModel nodes, stream a node's live reasoning into the chat, can be steered mid-run, read the chat's attachments, and come with sample workflows in the New workflow dialog.
- **Direct LLM call nodes** in Graph Workflows.
- **Update channels and daily Development builds** — Stable, Preview and Development channels; `dev-build.yml` publishes a daily `dev/` snapshot. ADR 0014.
- **Native desktop shells** — Avalonia Windows and Ubuntu shells (`XE-Local-AI-Engine.Desktop`) that talk to the engine over REST and SignalR, following the SPA's language. ADR 0013.
- **Conversation state distillation and auto-compaction** — a provenance-aware conversation state, and conversations compacted automatically after a turn with folds sized to the model window.
- **`web_search` and `web_fetch`** with a review gate against prompt injection and an ask-before-send consent for each web request. ADR 0017.
- **Per-function cloud-model switches** — Node Settings → Privacy gains a "Cloud models" card. Beside the existing "Let cloud models read local data", four new switches, all off by default and read on the next turn or run, let a cloud model run unattended (scheduled agents, graph Agent, LLM Call and DecisionModel nodes, integration triggers), use web tools (`web_search`, `web_fetch` and HTTP custom tools, all only while Web access is on; consent and approval rules unchanged), use MCP tools, and delegate to sub-agents. Running Python, AgentHome commands and command custom tools stays local-only.
- **A chat turn now says when the cloud-model switches withheld tools** — when a cloud model's MCP, web or sub-agent tools were held back by those switches, the turn shows a notice pointing at Node Settings → Privacy & updates, on send and on regenerate.
- **Graph LLM Call and DecisionModel nodes can run on a cloud model** while "Let cloud models run unattended" is on. A provider that ignores the response schema fails the node through the existing parse or label check, never silently.
- **Managed Python layer** — one shared, `uv`-managed Python acquisition and runner layer for Training and Compute, plus a shared child-process supervision layer. ADR 0016.
- **Runtime RAM/VRAM widget** — live RAM and VRAM in the top bar, with image and transcription residents listed and draft-only models unloaded sooner.
- **Vault key custody** — the persisted `node.key` is wrapped under the admin password and a one-time recovery code; a locked node serves only an unlock page. ADR 0018.
- **Granite 4.1 3B in the curated catalog** — IBM's 3B model (`unsloth/granite-4.1-3b-GGUF`, tier A, needs llama.cpp `b10201`); tool-capable, no thinking mode.
- **"Tested" badge on Model Recommendations** — catalog models the authors ran through their live scenario checks (the pinned model matrix) carry a "Tested" badge next to the tier; display-only, ranking is unchanged. Model Management lists the same models as "Tested by the authors" before any Hugging Face search, each with a Download that opens the quant picker. Each row shows the tested quant, its size, whether it fits this machine and whether the model is installed; the picker preselects the tested quant unless it won't fit, and clearing the search brings the list back.
- **Skipped catalog models named on the model advisor** — when a refresh could not read a catalog model's repository in time, the advisor page names those models under the snapshot status and says a later refresh may bring them back.
- **"Gated" badge on Model Recommendations** — a model whose Hugging Face repository is gated carries a "Gated" badge; its tooltip says downloading needs the license accepted on Hugging Face and an access token in Node Settings, and that without a token the size estimate rests on the file size alone.
- **Fit hint on the "Tested by the authors" list** — the fit badge has a tooltip: it compares the tested file's size with this machine's free memory (the Model Recommendations page does the detailed sizing), and on a "Won't fit" row it says Download opens the picker with smaller quants.
- **Nomic Embed Text v1.5 in the curated catalog** — `nomic-ai/nomic-embed-text-v1.5-GGUF` (tier A) is now listed under embedding; catalog version `2026.10.4`.
- **Windows sandbox boundary (Preview)** — on Windows, Sandboxed stdio MCP servers can run inside an AppContainer through
  Microsoft's MXC SDK (`Microsoft.Mxc.Sdk` 1.0.0): one writable jail, engine-granted read-only trees, no access to the user
  profile, node data or engine directory, no network. Off by default; an operator turns it on with the new **execution
  previews** node setting, behind a confirmation that names what it does not do (no CPU, memory or process ceiling; host
  path names visible). The capability summary reports such a role as `PreviewIsolated`, never `Isolated`, and a host
  missing MXC's one-time `wxc-host-prep` step reports the exact command. AgentHome, Coder and work sessions are unchanged,
  and `run_python` stays Linux-only for now (ADR 0019).
- **Custom request headers on external connections** — an external OpenAI-compatible connection can send extra
  headers (name, value, and whether the value is a secret) with every request, so a private AI gateway's project or
  routing header reaches it. A gateway that expects a bearer token takes it pasted into the API key field.

- **Quiet captured source** — a live transcription lane that receives no audio for more than 10 s publishes the
  additive `transcriptionSourceQuiet` hub event, and the live transcript shows a "source quiet" line; the session never ends on silence.
- **Truncated attachments are announced** — a turn whose attached files exceed the inlined-attachment limit carries the
  new `AttachmentsTruncated` turn notice instead of noting the cut only inside the prompt.
- **Exit code 10** — the engine stops with `10` when the data directory cannot be created or written, or its
  `node-settings.json` is present but unreadable; `--help`, the user guide and wiki 11 list it.
- **A recovery reset rotates the recovery code** — the CLI reset prints the new code as one `XE_RECOVERY_CODE=` line,
  and the vault unlock page shows it once the engine has started ([ADR 0018](docs/adr/0018-local-vault-passphrase-wrapped-node-key.md) amendment).

### Changed

- **An embedding model pools the way its GGUF says.** The embedding process launches with the GGUF's own
  `<arch>.pooling_type` (mean, cls or last), and the knowledge base identifies its vectors by that same pooling; the
  name table decides only when the file declares none. **A knowledge-base collection whose embedding model's effective
  pooling changes is re-embedded once**, through the normal stale-index path; its old vectors are never reused. Every
  catalog embedder declares the pooling it already had, so their collections stay as they are. **Migration:** a client
  that keeps its own vector index from the local proxy's `/v1/embeddings` must rebuild that index when its model's
  effective pooling changes; the node re-embeds only its own knowledge base. The local model proxy's
  404 for another runtime's model id now says the proxy serves llama.cpp models only, instead of that the model does not
  exist.
- **Model Lab opens on a model's architecture, with one model for the page and the view in the URL.** `/model-lab`
  opens on the Architecture tab. One model picker above the tabs, listing every installed llama.cpp GGUF, drives
  Architecture, Next token and Inspect, which lose their own pickers; Same-prompt A/B and Trace and steer keep theirs.
  The tab, the model, the open block, the laid-over trace, the explanation level and the open saved experiment live in
  the URL, so a view can be linked, survives a reload, and keeps its model across tabs. A jump between tabs adds a
  history entry, every other change replaces the current one. Next token runs chat models only and says why it cannot
  run another GGUF; a result from a model other than the chosen one says which model it came from. The prompt a trace
  hands to Next token stays out of the URL, so a reload of that link drops it.
- **Model Lab trace contract 8.** The host and `modellab.py` move together, and cached PyTorch source indexes are
  rebuilt once. Traces saved at contract 6 or 7 open as before, without routing. Known limitation: going back to an
  older build cannot read a trace that recorded routing.
- **Model Lab steering scales against the median residual length.** The vector's reference norm is now the median of
  every position's residual length at the steered block, for every family, instead of the mean: one very long first
  position made the mean so large on OLMoE that the default scale collapsed the output. On Qwen3.5 the median is close
  to the old mean, so the same scale steers slightly differently than before.
- **Model Lab trace contract 5; traces turn generation watermarking off.** A watermark processor would change scores
  after the trace records them. Cached PyTorch source indexes are rebuilt once.
- **Model Lab trace contract 4.** The host and `modellab.py` move together; cached PyTorch source indexes are rebuilt once.
- **Model Lab reads block kinds from `full_attention_interval`** when a Qwen3.5 config has no `layer_types`, so the
  default steering layer of such a checkpoint is now a full-attention block, as it already was for configs that list them.
- **EmbeddingGemma 2 Q8_0 is the recommended embedding model.** The knowledge base's one-click download installs
  `ggml-org/embeddinggemma-2-GGUF:Q8_0` (~310 MB, weights only, no image projector) instead of nomic-embed-text v1.5.
  It changes what a fresh node downloads; a node with a pinned embedder keeps it. A node with nothing pinned now picks
  the recommended model first, then another quant of it, then any installed embedder by name, so installing
  EmbeddingGemma 2 there moves it (a corpus indexed before pins existed reindexes visibly). The model catalog
  (2026.11.17) lists EmbeddingGemma 2 as the one-click embedder.
- **A model's kind is read from the model name, not its owner.** `CompendiumLabs/bge-m3-gguf` is now an embedding
  model: it leaves the chat picker and can be pinned or picked as the knowledge-base embedder. An unpinned,
  never-indexed node with nomic and bge-m3 installed (and no EmbeddingGemma 2) now embeds with bge-m3.
- **The scheduling grid script launches each embedder with its own profile** (`--pooling` and input format), not
  nomic's.
- **Model catalog 2026.11.6: Laya is the recommended decision model (English), Kev-4B the one for German inputs, Julia-1
  moves to tier B.**
- **Tool catalog entries carry `isAvailableOnNode`**; the agent tool picker disables a tool this node cannot run and labels it
  in the UI language, instead of appending an English sentence to the tool description.
- **Base checkpoints are identified by commit.** A base artifact now always stores the commit the Hub resolved, and a repository
  that reports none is refused. Requesting `main` used to store `main`, so one row could describe different weights over time. Because
  requests now resolve to the commit, a checkpoint stored under a branch name such as `main` downloads again on its next request. The
  old row keeps its name and can be deleted. Multimodal checkpoints also read their shape from `text_config`, so the training footprint estimate for one such
  as Qwen3.5 now counts its real hidden size and layers instead of treating them as unknown.

- **The training runtime can no longer be removed or reinstalled while a job using it runs:** a training run, an export or a trace. Both routes answer 409
  `gpu-job-running`. Before, a remove during a training run deleted the interpreter it was running from. An evaluation does not use it and does not block.
- **The enterprise AI gateway template starts its header row as `x-project-id`**, not `project-id`. Stored connections
  keep the header they were saved with.
- **Dependency and runtime modernization** (closes issue #25; supersedes Dependabot #101, #102, #103, #124 and
  #125). Quartz 4.6.2: the dispatch runner arms each definition's maximum runtime itself, since Quartz 4 dropped
  `JobInterruptMonitorPlugin`, and a timeout still records `TimedOut` (wiki 06). Managed Python 3.14 (ADR 0016
  amendment) with torch 2.13.0 / torchvision 0.28.0 on cu129, unsloth 2026.10.11, transformers 5.17.0 and trl 1.15.0.
  Native pins: llama.cpp b12014, whisper.cpp b5454, stable-diffusion.cpp `master-1028-37bc88b` (the sd progress parser
  accepts the new `- ETA` suffix, and a generating image job now cancels over HTTP instead of a daemon restart).
  Toolchain: Node 26, pnpm 12.16.1, uv 0.13.6 (also the shipped managed uv), SDK 10.0.403, msw 3, jsdom 30,
  `@types/node` 26, TUnit 1.76.45 on Microsoft.Testing.Platform 2.5.2, plus the patch and minor set. TypeScript 7 stays
  held. The license manifest drops three dev-only peers (`typescript`, `@types/react-dom`, `react-is` 17) and gains the
  transitive `Microsoft.Extensions.Diagnostics.HealthChecks` and `.Abstractions` 10.0.0 (MIT).
- **Inference-profile benchmarks cap every chat stage at 512 output tokens.** A reasoning model at temperature 0 could
  think until the window was full, so the benchmark of a 4,096-token profile on Qwen3.5-9B ran past three minutes.
  Latency figures of a model that used to hit the window are not comparable with its older benchmark rows; nothing
  that gates a profile reads them.
- **Background memory extraction, distillation and automatic compaction give way to your next turn.** They share the
  chat model's llama-server, so a turn sent right after the previous one used to wait behind them (about
  0.7 s after an extraction and 2.9 s after a distill on a 27B model). Each now starts only once the node has been idle
  for two seconds, and a turn starting mid-call cancels it; the job reruns at the next idle moment and is never lost.
- **Background model work no longer evicts the chat's cached prompt.** The chat model's llama-server now runs two
  slots over one shared KV pool: your turns use slot 0, memory extraction, distillation and compaction use slot 1, so
  the turn after them no longer re-reads the whole conversation. The chat window is unchanged. **Costs VRAM:** the
  pool holds 8192 extra tokens plus the second slot's state, about 0.3–0.4 GB on the 27B and 9B models measured, and
  capacity planning reserves it. The second slot never costs the window or residency: when it would, the model loads
  single-slot exactly as before, and background work shares the chat's slot again. A frozen inference profile also
  loads single-slot, because it does not record the slot count it was measured for. Requests through the external-app
  model proxy use the foreground slot. Benchmark work queued before the upgrade is failed as superseded
  (launch-identity scheme 3), one memory extraction runs at a time by default, and each background prompt (extraction,
  distill, compaction) is capped so it and its output fit the 8192 extra tokens at the model's calibrated characters per
  token: at most 12,000 characters for an extraction (the newest turns and the end of the answer), about 7,000 on a
  one-character-a-token script. `MaxInputCharsPerSummarizationCall` is now limited to 65,536. A bring-your-own llama.cpp runtime must support `--kv-unified-per-slot` and
  `--no-cache-idle-slots` (the pinned runtime does); an older one is refused for chat with an error naming the
  missing option.
- **A request on something in the wrong state answers 409, not 404.** A missing id still answers the same bodyless
  404 everywhere. Calls that used to answer 404 (or 401/400) for a different failure now say what went wrong:
  - Playbook actions: the manual edit of an analysis-provenance action is 409 `NotManual`; reject, suggested edit, eval
    and promote of an action that is no longer a pending suggestion are 409 `NotPending` (promote keeps its
    `PlaybookPromotionConflictResponse` body).
  - Golden conversations: approving a manual case is 409 `NotHarvested`; approving an enabled one is 409 `AlreadyEnabled`.
  - Training: cancelling a finished run, evaluation or dataset generation is 409 (`RunTerminal`, `EvaluationTerminal`,
    `GenerationInactive`). Training 404s now carry the `TrainingErrorResponse` body (`code: NotFound`).
  - Images: cancelling a finished job is 409.
  - Model fit: refreshing recommendations with an unknown or deleted scheduled job is 404 (was 400).
  - Tutorial state: a save or AI acknowledgement that Identity refuses to store is 409 (was 401).
  - Chat: compacting a conversation deleted while the fold runs is 404 (was 200 `Superseded`).
  - A NodeChat not-found that reaches an HTTP route is a bodyless 404 (was 500).
- **A gateway's "The requested operation is unsupported." is answered once, with a fix**, whatever HTTP status it
  arrives with: it is no longer retried or counted toward the circuit breaker as a 5xx, and the chat suggests the
  other API surface or another model. The enterprise AI gateway template now starts its header row as `project-id`.
- **The app opens on Chat** — `/` redirects to `/chat` and the Home page and its sidebar entry are gone. Chat's empty
  state takes over Home's two jobs: the first-run model download with its progress, and the "no chat model" hint with
  a link to Models.
- **Text a model writes before a tool call looks like the rest of the answer** instead of being greyed out.
- **One Cloud Providers page** replaces Cloud Settings and External Providers under Settings. It lists every
  OpenAI-compatible connection, the Azure AI Foundry connection and the ChatGPT (Codex) sign-in, and "Add provider"
  starts a new one from a template: OpenAI-compatible endpoint, enterprise AI gateway, Azure OpenAI v1 with an API
  key, Azure AI Foundry or ChatGPT. The old addresses redirect to the new page; stored connections and model ids are
  unchanged.
- **Dev Workflows verification reads the patches it signs off** — each validation node now publishes the patch it
  tested as `<node key>.patch` beside its report, on a pass and on a failure; small diffs reach `verify` inline and
  larger ones through a new read-only, paged `read_upstream_artifact` tool limited to what the node consumed. The
  seeded `feature-development-v1` and `dev-intake-v1` templates tell `verify` to read every patch in full against the
  approved plan and to refuse sign-off on one that was not published (over the artifact size cap). Untouched seeded
  rows upgrade at startup; edited ones are left alone.
- **Dev Workflows warns when a reviewer runs on the coder's model** — an Agent node handed a patch whose model (the
  node's pin, else its agent's, else the node's default model) is the one that produced the patch (the recorded coder attempt, else the project's
  coder model) records a `node.reviewer.same-model` run event and a `warnings` line on its output, and the node panel
  shows a banner. It never blocks the run.
- **Dev Workflows enforces what verification says** — an Agent node's `outputSchema` may mark enum values as
  `unmetOn`: an answer carrying one blocks the node for a person as "objective not met" even when the session said it
  was met. Both seeded templates' `verify` now hands in a `verdict` (`approved` or `refused`, the latter blocking) and
  the ids of the refused tasks, so a refused task stops the run before the integration gate. The engine also records
  every page `read_upstream_artifact` serves: a node handed a patch it did not read to the end blocks with how much it
  read, and every finished node records one "read N of M characters" line per upstream text artifact. Untouched seeded
  rows upgrade at startup; edited ones are left alone.
- **Conversation list requests the 100 most recent conversations** and offers "Show all"; before, every list load read
  and decrypted every conversation's last message.
- **Idle queue polling** for training runs, dataset generation and benchmarks falls back to 30 s instead of 1 s (every
  enqueue signals the worker; work refused by the GPU gate or a loaded model retries every second). `journal_mode=WAL` is
  issued once per database file per process instead of on every connection open.
- **Error toasts stay until dismissed**; warnings close after 15 s; success and info keep 5 s. A failed delete,
  revoke or download no longer disappears while the user looks elsewhere.
- **Confirmation before five irreversible actions**: deleting a training checkpoint, removing the Python training
  runtime, revoking the MCP server key or the local model proxy key, and clearing the stored cloud connection.
- **An explicitly installed llama.cpp variant now sticks** — installing a variant from the Node Settings runtime card
  (or an update that names one) pins variant selection to it, so a Vulkan install on an NVIDIA machine is what every
  later spawn uses; before, each launch re-applied the vendor rule and the install changed nothing. Implicit installs
  (first chat, first-run provisioning) stay automatic. The runtime status reports `selectedVariant` and
  `installed.operatorSelected`, and `POST model-fit/llamacpp/variant/automatic` restores automatic selection on the
  next spawn. A bring-your-own override and a recorded source build keep their precedence.
- **Unsloth `_XL` quants are ladder rungs** — `Q2_K_XL` to `Q8_K_XL` now rank directly above their base quant and carry
  measured sizes, and the requested quant ceiling admits the `_XL` rung directly above it (a `Q4_K_M` ceiling picks
  `UD-Q4_K_XL` over a repo's Q3 files), so the Flint and gemma4 entries reach "Recommended" when they fit instead of
  landing under "Can run". A Dynamic (`UD-`) file is now sized at its base quant's density; it fell through to the
  4.5 bits/weight default before.
  A quantization-aware-trained `q4_0` build (a `qat` repository or file name) passes the Recommended quality gate like
  `Q4_K_M`; a plain `Q4_0` requant stays below it. The Qwen3.6 35B-A3B catalog release date is corrected to the base
  repository creation date.
- **llama.cpp pinned to b11803** (source commit `a37cc461`, the first build that loads the `flint` architecture; all
  ten asset SHA256 digests re-verified against the release API, the Windows cudart companion unchanged). Upstream now
  also publishes prebuilt Linux CUDA archives from this build; they are adopted in the entry below.
- **Managed Linux x64 CUDA runtime.** A Linux x64 NVIDIA node now downloads upstream's prebuilt CUDA llama.cpp (CUDA
  12.8, NVIDIA driver 525 series or newer) with its cudart companion instead of selecting Vulkan. The in-app source
  build (a recorded build still wins) and the bring-your-own override are unchanged, Linux arm64 keeps Vulkan, and
  there is no automatic fallback to Vulkan: the device audit's CPU-fallback remediation now says what to do.
- **Graph workflows gate node-local data on a direct edge.** A cloud Agent, LLM Call or Decision node fed directly by a
  Tool node that reads node-local data (knowledge-base or workspace file tools) is now refused unless 'Let cloud models
  read local data' is on or the model's connection grants local data. Graphs that ran before may now fail with
  `ValidationFailed`; set the grant on the connection. Saving such a graph with a pinned cloud model warns.
- **llama.cpp pinned to b11669** (release v0.7.0, source commit `620d2225`, all ten asset SHA256 digests and the
  cudart companion re-verified against the release API). The bundled runtime no longer enforces a tool's upper
  length or item bound above 2000 in its grammar; the tool-schema compatibility pass still strips such bounds, and
  argument validation still applies them.
- **Untrusted content is fenced on every path to a model.** Results from outbound MCP tools, custom-tool HTTP bodies
  and host-program output, the upstream outputs a graph Agent node reads, and the bound inputs of a graph LLM node
  (including `run.previous`) now arrive inside the same untrusted-content fence that web pages, attachments and
  knowledge documents already use, so text inside them is read as data, never as instructions.
- **Linux data directory is owner-only.** The node creates its data directory `0700` and drops group and other
  access from an existing one at startup (never widening the owner bits; a directory owned by another account is left
  as is). Responses carry `X-Content-Type-Options: nosniff` and `Referrer-Policy: same-origin`. Sandboxed commands that
  run without a filesystem boundary get the jail's own home directory as `HOME` (and `USERPROFILE` on Windows) instead
  of the host user's.
- **The OpenAPI document now tells the truth about error bodies.** Thirty-one operations advertised a FastEndpoints
  `ErrorResponse` body the node never writes; they declare the ProblemDetails body it does write, and the generated
  client's error types follow.
- **Transcription runtime port race.** When `whisper-server` loses its local port to another process between the
  free-port probe and the bind, the error says so and asks for a retry, instead of blaming the model.
- **Keyboard-reachable disabled-button reasons.** Where a disabled control explains why it is disabled in a tooltip,
  the reason now opens on keyboard focus as well as hover (seven sites, including the Playbook approve gate whose
  reason never showed before).
- The execution-previews confirmation now also says that sandboxed code can read what is on your screen, after the
  Windows round on `1.0.0-rc.2.dev.20261011.106` showed it can (N-39). The operator kept Win32k allowed; ADR 0019 records
  the round-5 evidence.
- **Windows sandbox allows the UI subsystem (ADR 0019 amendment)** — a Sandboxed MCP server on Windows now runs with
  Win32k allowed, so node.js, PowerShell 7 and .NET servers can start inside the AppContainer instead of dying with
  `0xC0000142`, `0x80008089` or `0xC06D007E`. Clipboard access, input injection, network and filesystem limits are
  unchanged. The startup hints for those three exit codes now point at files in a folder the sandbox cannot read, the
  common cause once user32 loads. The Windows tester round re-proves the new policy.
  - The Windows boundary is now reported unavailable on a host where MXC says it cannot block clipboard access or input
    injection. It carries a warning where MXC does not report those facts, or cannot block external UI objects, the
    global UI namespace or desktop switching.
  - A Sandboxed MCP server may no longer bind `AppData`, `AppData\Roaming` or `AppData\Local` as its command or working
    folder, or the Microsoft, Google and Mozilla stores beneath them. Those hold DPAPI keys, Credential Manager data and
    browser profiles. `AppData\Roaming\npm` still works.
  - The execution-previews confirmation now says that sandboxed code can show windows and use the Windows UI kernel
    interface. It also says that a folder allowing all app packages is readable.
  - Every Windows sandbox launch must now carry exactly one writable folder, the jail, with its grants cleared on exit.
- **MCP tools are no longer offered to cloud models by default.** They used to reach every tool-capable model,
  cloud-hosted ones included, with no locality check. A cloud (or unresolved) model now gets them only after the
  operator turns on "Let cloud models use MCP tools" in Node Settings → Privacy. Local models are unaffected.
- **Cloud-model refusals in unattended runs now name the switch.** A scheduled agent, a graph workflow node or an
  integration trigger refused because its model is cloud-hosted says that "Let cloud models run unattended" in Node
  Settings → Privacy allows it. An integration run refused that way still fails `cloud-model-rejected`.
- **An unattended agent that needs tools no longer runs on a model that cannot call them.** A saved agent that lists
  tools, or is an orchestrator, is now refused before it starts when a scheduled run, a graph workflow Agent node or an
  inbound MCP run that carries tools (an agentic caller, or the seeded Coder) would put it on a model not known to
  support tool calling. An external integration run needs a tool-capable model in every case, because its output
  arrives through a tool call. Such runs used to report success having called no tool. The remedy is to pick a
  tool-capable model or remove the agent's tools; for an integration, only the model change helps. Interactive chat
  is unchanged apart from the "tools withheld" notice, and the graph editor warns in advance.
- **A chat turn whose model cannot call tools now says so.** When an agent's tools are withheld because the model is
  not known to support tool calling, the turn carries a "tools withheld" notice instead of silently answering
  without them.
- **New or edited external connections to a non-loopback `http://` address need an explicit opt-in.** HTTPS is the
  default; plain HTTP to a remote address is refused unless the connection allows insecure HTTP, and "Test
  connection" follows the same rule. Existing plain-HTTP connections keep working but show a warning, and their next
  save needs the opt-in.
- **Azure deployment names may no longer shadow another model.** A deployment name that collides, ignoring case, with
  an `ext:` external model id, a Codex model id or an installed GGUF name is rejected on every cloud-settings save,
  including a save that only edits headers, until it is renamed.
- **The external-providers store moves to schema 2 (tri-state model capabilities).** An older build cannot read a
  file saved by this version: its external models disappear, fail closed, and writes are refused until this
  version or later is running again.
- **The external-providers store moves to schema 3 (custom request headers).** An older build cannot read a file
  saved by this version and hides every external connection until this version or later is running again.
- **Chat names gateway rejections.** A provider or gateway that rejects the credentials (HTTP 401/403) or rate-limits
  a request (HTTP 429, with its `Retry-After` when sent) now fails the turn under its own category and says what to do,
  instead of a generic error; Azure auth failures also name the API key or the bearer token, by auth mode.
- **Launching the packaged app with no arguments opens the native desktop window instead of a browser.** That is
  double-clicking `XE-Local-AI-Engine.WindowsLauncher.exe` on Windows, and running the AppImage — whose main
  executable is `XE-Local-AI-Engine.Desktop` — on Ubuntu. `--browser` and `--headless` restore the previous
  behaviour, and `XE_LAUNCH_MODE=mcp-only` or `--mcp-only` still runs unattended with no window.
- Chat corrects its context window from the token usage a provider actually reports, and conversation compaction
  bounds its summarizer folds with an output cap and a gated thinking switch, with synopsis fidelity and language
  pinned in the prompt.
- Endpoint error handling is centralized: 37 duplicated per-endpoint catch sites removed and the global handler
  chain extended with typed handlers; Development gains typed exceptions and its own not-found and conflict handlers.
  ADR 0009 records the three conflict-envelope body shapes now in force.
- The Development Mode workspace guard is a rule rather than a list: a path is protected when its first segment
  starts with a dot, unless it is one this repository tracks and expects contributors to change. Nothing in the
  product, its gates or its instructions now behaves differently depending on which optional developer tooling a
  contributor happens to have installed.
- Documentation, scripts and test fixtures describe the maintainer's environment generically — what was measured,
  never the machine it was measured on.
- Authorization is deny-by-default. A FastEndpoints global configurator applies the operator policy to every
  endpoint whether or not the endpoint asked for it, and an ASP.NET Core fallback policy covers every other routed
  surface: the hand-mapped APIs, the hubs, the health probes and the SPA shell, which now opt out explicitly where
  they have to stay reachable without a token. A request to a path the node does not serve is answered **401** for an
  unauthenticated caller instead of 404 or 405, so probing can no longer map the surface.
- A UI unification and responsive pass across the app, followed by a React cleanup: dead dependencies dropped, the
  largest pages decomposed behind unchanged export and prop contracts, and shared primitives — an inline error
  alert, a label/value row, shared form fields — adopted across the tree.

- **Node Settings** are regrouped into sections and the curated limits are now node settings.
- **MCP hardening** — the outbound MCP client and the inbound MCP server are tightened (`feat(mcp)`, 2026-09-30).
- **Playbook memory** is gated on cloud egress and bounded in size; a turn notice says when it is withheld.
- **The first-run starter model is Granite 4.1 3B** (`unsloth/granite-4.1-3b-GGUF` `Q4_K_M`, ~2.1 GB) instead of Qwen2.5 0.5B (~0.4 GB): it handles tools and background jobs reliably. The first download is about five times larger.
- **The Hugging Face quant picker no longer recommends an unquantized file** (`F32`/`F16`/`BF16`) when the repository offers a quantized one; the float files stay listed with their tier and fit verdict.
- **The "Tested by the authors" list is ordered best fitting first** — models that fit come first, then tight fits, each largest first, then the ones that won't fit, smallest first. Until this machine's fit is known the list keeps the catalog order.

- **`auth/vault/unlock-recovery` answers 200 `{recoveryCode}` instead of 204**, carrying the rotated recovery code.
- **Usage `reasoningTokens` is nullable** in the three usage-summary response types: a model that reports none shows
  "not reported" instead of 0. An intentional pre-1.0 contract change.
- **Runtime ensure and repair no longer need ejected models**: they only land missing files, so neither a running
  llama-server nor Keep Model Warm blocks them. Install and update still do.
- **The memory gauge polls every 15 s** instead of 5 s, so `nvidia-smi` runs once per poll.
- **`run_python` is offered on Linux only**; its description says so.

### Removed

- **The projected `xe-vllm` connection and the vLLM settings model panels.** vLLM models are engine runtime models; the
  runtime card keeps install, remove, stop and status.
- **Six API operations nothing called** — tool-mock create, update and delete (`training/mocks`), benchmark from
  comparison (`training/comparisons/{id}/benchmark`), training artifact by id (`training/artifacts/{id}`) and benchmark
  fidelity attempts (`benchmarks/runs/{id}/fidelity/attempts`), with the service code only they used. Tool mocks can
  still be listed, read and verified.
- 449 unused interface strings per language (old admin, user, role, login and register screens).
- **Open Canvas (the experimental "Preview → Open Canvas" workflow builder) has been removed**, and Graph Workflows
  replaces it. The backend, the client and the `canvas_workflows` table are all gone.
- **Your saved Open Canvas workflows are converted into Graph Workflows automatically, on the first start of this
  build.** There is no button and no prompt: the app reads them, converts them, and then drops the old table in the
  same start-up. **The conversion is one-shot and cannot be undone.**
  - **Back up the application's data directory before you upgrade** if those workflows matter to you. The app takes
    its own best-effort database snapshot immediately before migrating, but best-effort is exactly what it says, and
    a copy you made yourself is the only guarantee.
  - A workflow the new validator cannot accept is **still imported**, with `IMPORT NEEDS ATTENTION:` and the reason at
    the front of its description. Nothing is thrown away for being invalid — but such a workflow **cannot be run until
    you open it and fix what the editor points at**.
  - Converted workflows arrive without saved node positions, so one opens neatly laid out and with unsaved changes.
    That is expected; save it once and the layout sticks.
  - Two changes are worth knowing about: a Debug node is removed and its two edges joined, since it only forwarded
    what it was given; and an Open Canvas "Continue" step becomes an **Approve** step, because that is the faithful
    translation of what it did.

### Fixed

- **A local chat, embedding or calibration request no longer reaches another model** — between starting a model and
  holding it for the request, the model could exit and another model take its port, so the request went to that
  model. The request now goes to the process it holds. When the model is still not up after three more attempts, a
  chat request fails as temporarily unavailable and an embedding request fails so retrieval falls back to lexical
  ranking; a calibration round is skipped.
- **GGUF models whose names differ only in case are no longer installed side by side** — two such models shared one
  llama-server process. The model registry now keeps the name already recorded (when a rescan or an older manifest
  holds both, the name that sorts first) and logs a warning naming both files; the other file stays on disk,
  unrecorded, and adding a second model under such a name is refused.
- **A chat model larger than the GPU loads on an idle Windows or WSL2 desktop** — such a model was refused even with
  nothing else loaded, because its GPU share was sized from the per-process budget, which the desktop's own VRAM use
  does not reduce. A chat load that does not fit now gets the GPU share that is actually free, launched with
  `--fit-target` so llama.cpp aims at that share, when system RAM holds the rest. This applies to loads that are not
  replaying a frozen inference profile. A model that exceeds its share, or whose fit fails, is logged as a Warning and
  keeps serving.
- **A Mixture-of-Experts chat model under VRAM pressure loads with its experts in system RAM** (`--cpu-moe`) instead of
  dropping to a small window or being refused, on every platform.
- **A load can no longer exceed the memory its admission booked** — an out-of-memory retry keeps the admitted
  placement (an expert-offload load keeps `--cpu-moe`), and a launch whose served llama.cpp build differs from the
  admitted one is refused, naming both, when it would need more memory than was booked.
- **A launch on a different llama.cpp build than admitted is checked on the allocation it launches** — the booking
  check priced a separate resolve, so a load priced from a timed-out GPU reading could pass it and then launch a larger
  allocation once the reading recovered. Such a launch is now also covered by the over-booking Warning.
- **The over-booking Warning sees a load's real VRAM take** — the free-VRAM readings before and after a load came from
  the gauge's shared 14-second reading, so a load that finished inside it showed no take at all. Both readings are now
  taken fresh, and the gauge reuses the latest one.
- **Frozen inference profiles are booked by their real placement** — a profile that keeps experts or layers in system
  RAM now books that RAM, and one frozen from an expert-offload load books the expert-offload split. Such a profile can
  now be refused where system RAM is short; re-explore it to fit the current host. A profile frozen with `-ngl` equal
  to the model's block count counts as a partial offload, since llama.cpp then keeps one layer in RAM. A frozen profile
  that splits a dense model between GPU and RAM is still refused on an idle Windows desktop whose free VRAM sits below
  its share; re-explore it instead.
- **A frozen Mixture-of-Experts profile that pins only some experts to system RAM books the GPU its other experts
  use** — the replay keeps the remaining experts on the GPU, but a host where the model would load with all experts in
  RAM booked it that way. It now books the GPU share a split load takes, so it can be refused on an idle Windows
  desktop whose free VRAM sits below that share; re-explore it instead.
- **A per-model launch-argument override can no longer set `--fit`, `--fit-target` or `--fit-ctx`** (or their short
  forms): a save naming one is refused, and a stored override has them stripped at spawn.
- **Transient VRAM pressure no longer demotes a frozen inference profile** — when free VRAM sits well below the freeze
  baseline, that one launch auto-fits and the profile stays Frozen. A freeze is refused, with a retry hint, when free
  VRAM could not be read on an NVIDIA host.
- **A GPU profile is no longer frozen without a baseline after a timed-out `nvidia-smi`** — on WSL2 the timeout read
  the GPU vendor as none, so a Vulkan profile froze with no free-VRAM baseline to guard its replay. Such a freeze is now
  refused with the retry hint; AMD and Intel hosts with a good reading still freeze without one.
- **A timed-out `nvidia-smi` no longer reports old free VRAM as current** — admission sees free VRAM as unknown (and
  refuses on NVIDIA) and gets the RAM and disk just read, instead of the whole earlier profile.
- **A timed-out `nvidia-smi` no longer demotes frozen inference profiles or pins a CPU placement** — on WSL2 a single
  timeout marked every frozen CUDA profile Stale for good; that launch now auto-fits and the profile stays Frozen. A
  CPU placement priced from the timeout serves that launch only, takes no out-of-memory cap, and the next load prices a
  real reading; the runtime device audit is not cached on it either.
- **A chat load after a timed-out `nvidia-smi` re-reads the GPU once before it is admitted** — the load used to go
  unadmitted whenever the first reading timed out. A recovered reading is admitted like any other load and can refuse it.
- **A training run refused because free VRAM could not be read says so** and asks to try again, instead of advising to
  eject a loaded model.
- **`scripts/lab-up.sh --cpu` installs the managed llama.cpp runtime on a fresh node** in a new `runtime` phase (the
  variant the node selects), so the first model-fit call on an Offline-profile lab no longer answers 500.
- **GGUF INT8 metadata values are read as signed** — they were read as 0 to 255.
- **Regenerating an answer is refused while the conversation's bound workflow run is live**, the same as sending.
- **A managed runtime publish removes leftover `*.aside` folders** of earlier interrupted publishes (llama.cpp, whisper.cpp,
  stable-diffusion.cpp).
- **The training runtime install requires a C compiler** (`cc`, `gcc` or `clang`), which Triton needs; it no longer ends
  Ready without one.
- **`POST transcription/dictation-sessions` with no body is treated as `{}`** (language detected) instead of answering 415.
- **On restart, an abandoned integration execution cancels its graph workflow run before the graph dispatcher can resume its
  nodes.**
- **What's New on Home no longer asks for the desktop-only update status off desktop**, which logged a 404 on every visit.
- **A file dropped on the chat pane is not uploaded while the bound workflow refuses attachments or disables the composer.**
- **A "model not installed" chat failure has a localized headline**; the server's text stays as a detail line.
- **The CPU-fallback banner, the "could not determine your GPU backend" alert and the hardware card show localized
  text only**: the hardware profile carries `cpuFallbackReasonCode`, `cpuFallbackRemediationCode` and
  `backendUndeterminedReasonCode` beside the English fields.
- **`--setup` and `--mcp-key` work from any directory on an unpacked build** — they failed with `WorkerNode:NodeName is required` outside the install directory, because they looked for the shipped configuration in the working directory.
- **A publish from a used checkout no longer ships its local data** — the Client project excludes the directories a running node writes, such as `training/`, `runtime/` and `model-lab/`, and its remote catalog cache file, and the packagers refuse an output that holds one.
- **A Model Lab steering run on an Offline node with no llama.cpp runtime is refused at the start** — with the same reason as before, instead of after the derive has spent its GPU time. A first-use runtime download now reads as the baseline phase, not as saving results, and a failed arm's message gives the reason without an exception type.
- **A model that is not installed is no longer reported as a capacity problem** — a chat turn naming one fails as
  not installed, and the capacity gate's own reason says "Model 'X' is not installed on this node." instead of claiming
  its memory footprint could not be determined. A required context larger than the model's process can allocate gets
  its own reason too.
- **A gateway denial no longer tells the operator to replace a working key** — only a 401 or a recognised credential
  code says so. Any other 403 (an archived project, a removed member, a quota, a tenant mismatch) reports that the
  provider or gateway denied the request and quotes why, a body's `reason` beside its `message`, and hyphenated codes
  and apostrophes now survive sanitizing. "not approved" counts as a model refusal. The failure badge reads "Provider
  denied access". Azure Foundry and Test connection follow the same rule and quote the sanitized reason; Foundry keeps
  its RBAC guidance for Azure's own `PermissionDenied`.
- **An error body echoing a credential is dropped whole** — a key or secret header of letters alone passed the sanitizer
  that quotes gateway reasons, and any body the sanitizer refused reached logs and the fallback message raw through the
  SDK's exception text. External connections and Azure Foundry now drop a body carrying the connection's API key, Entra
  client secret or secret header value, keeping the status and its fixed text. Plain headers do not count, so a reason
  naming the project still shows.
- **A rate limit says how long, in words** — Azure Foundry's 429 is now rate-limited and quotes the wait as the generic
  path does, a wait of two minutes or more reads "about 31 days" rather than a count of seconds, and the body's reason
  stays. A gateway's `token_quota_exceeded` reads as a used-up quota, and with no wait named is not retried.
- **Test connection says why** — every 4xx and 5xx quotes the sanitized body, and an empty model list says no models
  are available for this connection or project. Saving stays allowed.
- **Azure Foundry picks up a rotated key or an edited header on the next send** — the client was rebuilt only when the
  key's length changed, so a same-length key or any header edit was ignored until a restart. It also no longer
  multiplies a failing send through the SDK's own retries (one send made 12 calls where the generic path makes 3), and
  a host outside the allowlist is a 400 naming the fix rather than an unexplained 500.
- **A remote answer cut off without a finish reason says so** — an external, Azure Foundry or Codex stream that ends
  cleanly with text and no finish reason carries an "Answer may be incomplete" notice, and one that delivers nothing
  (a gateway answering a streaming request with a whole JSON body reads like this) says the provider ended it.
- **Context-window failures no longer advise compacting when no local chat model can do it**, and a dropped stream no
  longer promises that a local model reloads, which meant nothing on an external provider.
- **A GGUF named without a quant token imports under its real quantization** — the header's `general.file_type` was read
  through a table with the wrong ids, so for example a Q8_0 file was labelled Q5_1, in the model name and the file name
  too. A file with a removed id or a type the app has no quant name for (TQ1_0, TQ2_0, MXFP4_MOE, Q1_0, F8_E4M3) is
  refused as an unsupported quantization. Models already imported keep their stored label.
- **A stable-diffusion.cpp source build is adopted under the same link policy as whisper.cpp** — every link in the
  build tree must be relative and stay inside it, or the adoption fails; permissions are no longer set through a link,
  which could change a file outside the tree. A build tree with an absolute or escaping link that was adopted before is
  now refused: rebuild it. Acquired whisper.cpp and stable-diffusion.cpp runtimes are published by moving the old
  directory aside and restoring it on failure, so a crash mid-publish no longer leaves no runtime.
- **A host without the test runner stops a Development task after one validation** — when validation finds no runner
  for a profile command (no `python3`, no `dotnet`, or pytest missing for the host `python3`), the task is now
  `Blocked` at once with `[runner_not_installed]` and the install hint, and no review round is spent. Before, each
  such validation charged a round and sent the coder back, until the round cap blocked the task with a reason that
  never said what to install. The report-level validation code is now `runner_not_installed` instead of
  `test_results_unparsed` for this case. A Dev Workflows `DevTask` or `Tool` node that hits it settles as
  `Configuration` (never retried automatically) and shows a localized "no runner on this host" label with the hint;
  an operator `Retry` after installing the runner validates the same patch again, with no coder round and no round
  charged. A tool missing behind the sandbox's wrapper (`bwrap`, `setsid`) or a filesystem boundary that could not be
  established is classified the same way. In Development Mode alone the task stays blocked; create a new task after
  installing the runner.

- **Desktop start page after a vault unlock** — the desktop app retried its start page once, immediately, while the
  engine host was still rebinding the port the unlock page had released, so an unlock sent the moment the window
  appeared ended in "Desktop startup failed" and the shell stopped the engine mid-start. The start page is now retried
  until the engine answers, for up to 15 seconds, and the engine relaunch after **Restart now** gets the same retry.
- **Misleading WebView2 notice** — a start page that never loaded was shown as "Microsoft Edge WebView2 Runtime must be
  installed" with a download button. That text is now reserved for a missing WebView2; a page that did not load says
  the engine did not answer.
- **Lost page after an engine restart** — a browser tab sent to the vault-unlock page returned to Home afterwards. The
  unlock page now keeps the page the operator was on (`/vault?redirect=`), as the sign-in page already did.
- **Command overlay stuck on the sign-in form** — an overlay opened before the desktop window signed in kept its sign-in
  page. The shell now loads the command page again whenever the overlay is shown somewhere else.
- **A setting out of range stopped the engine as an unexplained crash** — an invalid value for an optional setting such
  as `Development:WorkspaceRetention:RetentionAge` failed host start after the unlock with a generic "engine stopped
  unexpectedly". Startup now exits 13 and names the setting on stderr; the desktop app quotes it.
- **Denied tool calls could be asked again and their result invented** — after the operator denied a tool call the
  model could request the identical call again in the same turn and then present an output it never received. The
  denial now tells the model that nothing ran, and the denied tool is withheld for the rest of that turn.
- **File transcription merged speech across long silences** — an uploaded recording of repeated phrases parted by long
  pauses came back as one or two segments, because whisper-server decodes all detected speech as one window. Uploads
  are now cut at silences longer than 1.5 seconds and each part is transcribed on its own, with its own timestamps.
- **Compute switched off read as "not supported"** — the Managed Python card now shows "Off" for a compute tool that is
  only disabled.
- **Uninstall script refusal in an elevated window** — the "do not run elevated" refusal is printed as a plain line
  instead of a PowerShell error record.
- The restart-gated settings list lived only in the web client and had drifted from the node: `AgentHomeRunRetentionDays`
  was documented as restart-only but applies at the next sweep, `externalAppsEnabled` was missing (the container bridge
  is decided at startup), and 17 gated settings carried no restart note. The node is now the single source and a test
  keeps the documentation in step.
- The live terminal chat event now carries the message's sources and context window; before, only the refetch after the
  stream did.
- **First page load no longer downloads the code editor** — a chunk-splitting group had captured Vite's preload
  helper, so every page, including the login page, modulepreloaded the 3 MB Monaco chunk. The helper now has its own
  group, and the bundle check fails if `index.html` ever loads a lazy editor or scene-viewer asset again.
- **Node Settings asks before leaving with unsaved edits**, like every other editor; switching a section on the page
  does not prompt.
- **Home during first-run provisioning** shows "Setting up your first model" with the download progress instead of
  "no local models installed, install one".
- Fifteen error and success messages that reached the German UI in English (Development page, launch arguments,
  cloud and external-provider settings, Codex logout, node settings) are translated; lint now rejects a bare literal
  passed to `apiErrorMessage` or `toast`.
- The Sandboxed MCP link-chain walk now stops at 20 hops instead of 40, so a working directory behind a deep link chain
  is refused with a margin below the Linux limit of 40 (the kernel's lock-free path walk retries and re-counts links
  whenever anything mounts), and the backend gate keeps a failing test's assertion text.
- External Apps is off while the app catalog is empty: with an empty catalog at startup the container bridge does not open, and install, update, Start, Restart and Reset refuse until a restart after the first catalog entry (`restartRequired` on the catalog response, restart card in English and German; Stop and Uninstall stay allowed). A catalog that empties while the node runs refuses the same operations and the page says the bridge stays open until a restart. Install and Open reasons on the External Apps page are keyboard-reachable through the shared disabled-reason tooltip.

- The external-provider connection store wrote its encrypted file in place; a crash mid-write could lose every
  external connection. It now writes through the same atomic temp-file-and-rename path as the other credential stores.
- The playbook "Approve" button never showed why it was disabled; the tooltip's wrapper was missing.
- The German playbook behaviour placeholder used the informal form.
- Windows tester round on `1.0.0-rc.2.dev.20261013.109` (tray, dialogs, unlock page, first-run chooser):
  - After an update, the desktop window and any browser with a cached copy kept the previous build's web app: the
    shell page is served for revalidation, but its validator was derived from the file's modification time and length,
    the installer stores every file with a 1980 timestamp, and the shell's byte length does not change between builds
    (only the content-hashed bundle name inside it does), so the server answered "not modified". The validator of
    every file that is not a content-hashed asset is now derived from the file's content, and all of those files are
    served for revalidation, so the first start after an update loads the new app (N-57).
  - The desktop settings dialog draws the stored choice as the accent button (N-58).
  - The shell registers an explicit application identity on Windows, so the taskbar groups and names the window as
    XE Local AI Engine instead of ".NET Host", and the window and taskbar use a filled high-contrast icon; the tray
    keeps its own icon (N-59).
  - The first-run sandbox-profile chooser's recommendation on a Windows host was read for the first time: Low, with
    the three workloads High would refuse listed, closing the ADR 0020 item.
- Windows tester round on `1.0.0-rc.2.dev.20261013.108` (sandbox + tray):
  - The vault unlock page now notices an unlock performed elsewhere (another browser, the REST API) and moves on by
    itself: while idle it polls the auth status every 5 s for a minute, then every 15 s. Before, the desktop window sat
    on "Unlock this node" until a reload (N-56).
  - The desktop close dialog is titled by its purpose ("Close XE", "Quit XE", "Desktop settings") instead of always
    "Desktop settings", the settings variant names the stored choice and marks it as the default button, and the dialogs
    no longer offer minimize or maximize (N-55).
  - The tray uses its own high-contrast icon (white glyph with a thin dark stroke) instead of the coloured favicon,
    which was nearly invisible on a dark taskbar; the window icon is unchanged (N-54).
  - Docs: a Windows volume mounted inside a folder resolves to its own drive-letter root and is refused as a volume
    root (proven live); only Linux mount points remain the known residue.
- Windows tester round on `1.0.0-rc.2.dev.20261013.107` (sandbox-only):
  - Every volume root (`/`, `C:\`, `D:\`, …) is now refused as a Sandboxed MCP server's command or working folder,
    judged on the resolved name so a `subst` drive is its target; before, only the current drive's root was refused,
    and a working directory of `D:\` granted the whole drive read-only (N-49). An existing folder that resolves to a
    network share, or whose real name cannot be read, is refused by name instead of being dropped silently (N-50).
    The refusal now names the relation: inside a protected store, holding the home directory, or holding N protected
    folders, instead of the first root matched in list order (N-52).
  - Sandboxed MCP servers connect in parallel again: the connection manager's refresh gate now covers only slug
    assignment, registration and the stale-revoke pass, so one server's hanging handshake no longer delays the start
    of every other server by up to the handshake timeout (N-51).
  - The desktop shell's tray icon is attached again. Avalonia 12.1.4 creates the platform icon only when it is
    attached to the application, so since the dependency round no tray icon appeared and the stored "Minimize to
    tray" preference was silently downgraded to a disabled option in the close dialog (N-53).
  - The `Sandbox containment probe (Windows)` log line now carries the Update Build Revision (`OS … (UBR n)`), the
    number the MXC floor is defined by.
  - The redacted command tail keeps bare `--` flag names and the common PowerShell host switches visible
    (`--no-warnings`, `-NoProfile`); values, glued values (`-pSecret`, `--token=…`) and bare file names stay redacted.
- Windows tester round on `1.0.0-rc.2.dev.20261011.106`:
  - A Sandboxed MCP server's command or working folder is now refused when it lies inside a protected root as well as
    when it is or contains one, so subfolders of the browser and Windows credential stores (a Firefox profile,
    `Roaming\Microsoft\Protect`) can no longer be granted read-only (N-40). The home directory, `AppData`, `Roaming`,
    `Local` and `/` are still refused as roots, `AppData\Roaming\npm` still binds, and the Store app alias folder
    `AppData\Local\Microsoft\WindowsApps` is allowed. An account whose home directory lies under `/root` or `/var` (for example the engine run as root) has every Sandboxed-tier server refused; use a regular user account or the Privileged host tier.
    The Windows stores of Thunderbird, BraveSoftware, Opera Software, Vivaldi, gnupg, GitHub CLI and gcloud and the Linux stores `.mozilla`, `.thunderbird`, `.local/share/keyrings`, `.password-store`, `.pki` and redirected AppData
    profile folders are now covered too, and non-drive-letter Windows spellings are handled precisely: a `\\?\`, `\\.\`, volume-GUID, stream or `subst` spelling of an existing folder is resolved to its real drive-letter name and then judged by the denylist, so a `subst` drive into a store is refused as the store. An existing folder that resolves to a network share, or whose real name cannot be read, is never granted: it is refused by name (round 6; round 5 dropped it silently). A non-existent non-drive-letter spelling is refused by name.
  - node.js servers whose script sits under the user profile now start: the Windows sandbox sets `NODE_OPTIONS` to
    `--preserve-symlinks --preserve-symlinks-main` unless the registration sets its own; the default can break pnpm or
    linked installs, and setting `NODE_OPTIONS` in the registration replaces it (a harmless value such as `--no-warnings` is enough) (N-41).
  - A server that exits at once now gets the spawn warnings, a warning when the folder is not on NTFS, and a hint for
    the fallback (N-42). The not-found message omits the sandbox `PATH` for path-qualified commands (N-42).
  - A granted working directory becomes the child's current directory on Linux and Windows, so relative script paths resolve;
    relative writes now fail on both, since the jail stays the only writable root (N-43).
  - A sandboxed server that exited on its own releases its jail, and deleting a jail waits for the child to end; the wait applies to MXC only and is capped at 2 s in total (N-44).
  - The startup probe, hint and refusal wording no longer mentions Win32k, names the Program Files or unreadable-folder
    cause for `0xC0000142`, and says which kind of protected folder was refused (N-45, N-47, N-48). The probe log line
    now carries the MXC UI facts and the Windows version (N-46).
- Windows tester round on `1.0.0-rc.2.dev.20261011.104`:
  - Parallel graph nodes, scheduled runs, integrations and sub-agents that ask for a model another request is still
    loading now share that load instead of being refused with "not enough free memory" (N-31). A capacity refusal lists
    loaded and loading models separately, never names the requested model, offers the eject hint only when a model is
    loaded, and a launch still in flight is refused as "another model is still loading" rather than as a memory shortfall.
  - A rejected knowledge upload logs one warning naming the document instead of two (N-33).
  - A healthy runtime device audit now logs the inference backend once at Information, so the warm-up is visible in the
    node log (N-34).
  - The Windows network-isolation reason in Node settings no longer shows the internal name
    `SandboxIsolationMode.Filesystem`; it says the boundary serves only workloads whose isolation floor is Filesystem.
  - A sandboxed MCP server that exits with 0x8000809B now gets a hint: the .NET host could not find or read the
    application DLL, usually because the sandbox cannot read its folder.
  - The node-key check on a fresh database no longer logs one Entity Framework "row limiting without OrderBy" warning
    per entity type.
  - N-30: switching Agent Home off in Node Settings now also hides the "Agent runs" navigation entry; the page stays
    reachable by its address.
  - N-35: a running per-application capture opened in a second browser no longer shows "This browser no longer
    remembers which application…"; the notice now appears only for a session this browser would have to start. A
    running session opened in a page that is not capturing it (another browser, or after a reload) also shows Stop, the
    timer and the backlog readout; Start is hidden only where this browser can never start the capture.
  - N-36: a transcription session page has a "Back to transcriptions" button.
  - Wording: the external-access notice says "the platform" instead of the stale pre-rename product name; the
    password eye button is named in the UI language (German "Passwort-Sichtbarkeit umschalten"); the German unlock and
    recovery subtitles use the formal "Sie"; the save toast reads "Node settings saved."; the About dialog shows the
    version in its own case.
  - Live transcription with automatic language reports the language with the most committed speech (ties keep the
    earliest), so a mostly German session that opens with a short "Hey." detected as English is recorded as German (N-21).
- Chat polish from the Windows tester rounds:
  - Markdown tables in a chat answer (and every other Markdown view) rendered their header row with the browser's
    centred default, offset from the left-aligned values below; table parts now go through the shared table component,
    so headers, cells, padding and column alignment line up.
  - A changed accent colour now reaches the selection highlights that still used the stock blue: the auto-accept web
    content toggle, selected rows in the benchmark and scheduler panels, selected workflow nodes, and the usage chart.
    Informational notices and status colours keep their semantic blue.
  - The auto-accept web content toggle was disabled on a draft conversation ("send a first message") but enabled at once
    after "New conversation"; a draft now holds the choice and carries it onto the conversation its first send creates.

- Windows tester round on `1.0.0-rc.2.dev.20261010.102`:
  - The Windows sandbox startup hint for exit code 0xC0000142 wrongly said .NET 10 apps and PowerShell 7.7+ run under
    the Sandboxed tier. Only native console programs that never load user32 start; Windows PowerShell, PowerShell 7,
    .NET Framework and .NET apps do not, because coreclr.dll itself needs the UI subsystem the sandbox denies. The hint,
    the user guide and the sandbox reference now say so, and a startup failure also explains exit codes 0xC06D007E (a
    DLL loaded on demand failed) and 0x80008089 (the .NET runtime could not start). The stderr tail and the connection
    error of a sandboxed command no longer blank every long word of a script argument or a full path argument; whole
    argument tokens and environment secrets are still redacted. A failed server start logs one warning without a
    duplicate stack trace, and the Preview-boundary footnote on Windows no longer names `run_python`.
  - Live transcription with automatic language no longer learns the language from a provisional window; the rule was
    superseded by the committed-speech majority of the build 104 round (N-21).
  - Per-application capture: the elapsed timer keeps counting while the captured application is paused, and the "No
    audio from the captured application" notice appears about 10 s into a pause (a paused player's silent audio no longer
    counts as audio); the node logs when a source goes quiet and when it is audible again.
  - A host stop interrupts a running scheduled job instead of letting it hold the whole shutdown budget; the
    conversation-maintenance and memory-extraction workers no longer report a drain as exceeded when the host had already
    spent its budget; disabling or shutting down unsandboxed (Privileged host) stdio MCP servers waits at most 2 s per
    server for a graceful exit (was 5 s) and closes all sessions in parallel.
  - The first chat after a first-run install no longer pays the fresh llama.cpp runtime's device probe: the probe runs
    during the starter-model download, through the same warm-up every runtime install path now uses.
  - A scheduled job whose end time is before its start time, before now, or before a cron schedule's first fire is
    refused with a 400 and nothing is stored (before, the request failed with a server error and left the job behind, and
    an update deleted the live trigger); intervals above 366 days are refused too.
  - A scheduled agent pinned to a model that is not installed fails with a message naming the agent and the model
    instead of an "insufficient capacity" refusal, and the invocation monitor shows a fixed reason for an unavailable
    model, a model that failed to load and a timeout instead of the generic failure line.
  - A knowledge document refused for size names the limit ("maximum extractable size of 20,000,000 characters").
  - Node Settings: the Thinking budgets and Answer length cards have a "Reset to defaults" button; the Managed Python card
    shows the "Linux x64 only" reasons in the selected language; the "Default results" description says it applies to
    the model's knowledge searches. About: the update section shows when the node last checked, so a cached result is
    recognisable.
- Windows tester round on `1.0.0-rc.2.dev.20261009.101`:
  - After a password unlock of the vault, the desktop build sometimes rejected the stored refresh cookie and landed
    on the login page. A password unlock now sets a one-time, two-minute unlock ticket cookie that the refresh
    endpoint trades once for a fresh session when the refresh cookie fails; the recovery-code unlock sets none, and
    a late refresh carrying a spent ticket no longer clears a refresh cookie another tab just received.
  - whisper-server no longer crashes (Windows) or answers 500 (Linux) on a silent window: language probabilities are
    never requested; the detected language comes from the language name every verbose answer carries, and a window
    with no speech reports no language. The retry arms and the live segmenter's speech gating are gone.
  - A knowledge document that failed extraction stores the extractor's own reason (the limit it hit) instead of a
    generic text, one warning names it, and uploading a plain-text file whose size already exceeds the
    20,000,000-character extraction cap is refused naming the cap.
  - The model can name the `attachments` folder in `run_in_agent_home` for the conversation's staged attachments; the
    alias is reserved in folder registration (a stored folder already registered under that id is shadowed while a
    conversation is set and should be renamed), the tool description names it, and the attachment hint says so. A
    sandbox-profile refusal of an Agent Home run now reaches the failed turn with its own text instead of a generic
    message.
  - Graph workflow validation reports warnings beside errors on an invalid graph, and an Agent node pinned to an
    uninstalled llama-server model warns (an Ollama-served model never does).
  - A refused benchmark context budget lists the accepted tiers. The Development isolation table omits the
    `run_python` row on a node that never offers it.
  - Chat admissions decided by a caller are logged at Information, as is the supervisor's skip.
  - The desktop shell exits with code 10 on an access denial before the engine is ready, and re-reads the UI
    language when the main window loses focus so the tray menu follows a language change.
  - Model fit: "Refresh" sends one request for the selected use case instead of six. The preselected quant stays
    visible, Download on an installed tested row is labelled as another quant, Development-mode off says it applies
    immediately, a turn notice's sentence is separated from its detail, the node-default model label is translated,
    the Compute card hides Repair and Remove on a host that cannot run them, the tool picker disables the checkbox of
    a tool this node withholds, and the model-fit page connects to the scheduler hub only while the scheduler is on.
  - A sandboxed MCP server that dies during its handshake now reports its exit code (with a Win32k hint for
    0xC0000142), the sandbox's own warnings and its stderr tail in the connection error, also on the timeout path;
    the engine turns off Windows hard-error dialogs once at start so such a child exits instead of hanging; and
    saving, enabling or deleting an MCP server returns at once while the reconnect settles in the background (a
    disabled or deleted server is cut off before the save returns, and a reconnect shows as connecting at once). The
    docs stated that a sandboxed stdio server on Windows must be native, .NET 10 or PowerShell 7.7 or later (corrected
    by the round-3 entry above: native only).
  - Every scheduler route, hub included, answers 404 while the scheduler switch was off at startup, instead of a 400
    with a warning stack. The MXC ACL residue sweep
    logs when it finds nothing, startup logs the unlock-to-host gap and the host build time, and a node-key custody
    refusal prints its reason without a stack trace.
- A final answer that is prose starting with `<tool_call>` is no longer reported as a tool call written as text; only an
  unclosed block followed by JSON counts. The agent tool picker names `run_python` as Linux-only only on a node where it
  is withheld, and the "Refresh now" discovery memo drops expired readings on every call instead of past 256 entries.
- The model advisor dropped every catalog entry with a large tokenizer vocabulary (all Qwen3.5, 3.6 and 3.8 entries):
  the remote GGUF header read fetched the whole tokenizer for each quant file and ran into the per-repository
  timeout. The tokenizer is now read once per repository and architecture instead of once per quant file, and
  skipped entries are named in one warning.
- Reusing one complete GGUF header across a repository's quant files overwrote values each file had read itself: files
  with different attention geometry all took the smallest file's, and a complete read cut off at the size cap blanked
  fields with nulls. Completion now fills only the fields a file's own read lacks. The header cache holds 1024
  entries instead of 256.
- On a direct first visit to Model Management, the "Tested by the authors" list showed no fit badges until something
  reloaded it, because the catalog answered before the hardware check had run. The list now reloads once the hardware
  profile is in.
- The model advisor read GGUF headers without the stored Hugging Face token, so a gated repository was always sized
  from its file size, and a header read the server refused (for example a 401 or a rate limit) was remembered as empty
  until restart. Header reads now send the token, and a refused read is asked again on the next refresh.
- The Qwen3.5 entries in the curated catalog carried release dates months after their actual release; they now carry
  the dates of their Hugging Face repositories.
- The download quant picker showed no fit verdict on a CPU-only or CPU-fallback node. It now grades against
  available RAM there.
- The welcome tour opened on top of the still-unanswered external-access chooser, because the onboarding provider
  wrapped the whole router. It now mounts inside the app layout, whose guard admits only a node whose profile is
  decided.
- The KV-cache-type setting was inert: legacy un-keyed launch-fallback entries matched first and dropped the chosen
  type before it reached `llama-server`.
- A managed llama.cpp source build could be deleted although the installed-runtime record did not name it, and a
  recorded source build that a mismatched request would have discarded is now served.
- 206 frontend bundle strings had drifted or never existed, and hand-rolled test wrappers left i18n dead so no test
  could see it. Initialization is now suite-wide and a lint gate checks the defaults; pane layout also breaks on the
  container's width rather than the viewport's.
- `fast-uri` is overridden to `>=3.1.6` (GHSA-5jgf-p345-68v8 and siblings), and a path-traversing `chat_template`
  name is rejected before `save_pretrained` (CVE-2026-9856).
- Seven endpoint files were named after something other than the single endpoint they declare, so the type name was
  not enough to find the file. Each is now named after its type; no behaviour, route or namespace changed.

- **Tester rounds 3 to 5** — draft-dialog model picker, orphaned chat Stop, image VRAM eviction, flaky idle tests, transcription recovery after a dead CUDA `whisper-server`, graph editor handles, resident-model reuse and Docker probe handling.
- **Compute venv** is rebuilt through a staged swap, and web page extraction is bounded.
- **Knowledge reranking** no longer cold-spawns or backlogs, and search hits name their score kind.

- **F-1 slow first chat** — a timed-out `--list-devices` probe is remembered for 60 s per binary, so one cold load pays the timeout once, not three times.
- **F-4 desktop exit code** — the desktop shell exits with the engine's exit code instead of 0 and names it in the failure window.
- **F-6, F-20 unusable data directory or settings** — an unwritable data directory or an unreadable `node-settings.json` stops with exit code 10 and a message, instead of a crash or silent default settings.
- **F-3 maintenance commands** — password reset and knowledge downgrade are evaluated before the instance lease, so a busy data directory exits 4 for them instead of 1.
- **F-5 failure window** — it scrolls and sizes to its content, shows the WebView2 hint only when WebView2 failed, and uses one window title.
- **F-7 snapshot ordering** — the Development snapshot version recipe is documented in wiki 11 and pinned by a test, so a snapshot no longer offers a downgrade.
- **F-8 downloads** — a finished download no longer hides the next active one, completion is logged, and the quant picker scrolls to the preselected file.
- **F-9 recommendation refresh** — one Hugging Face discovery is shared across the six use cases of a refresh, and Refresh now stays pending until it finishes.
- **F-10 layer placement** — a run that only allocated CPU buffers is no longer reported as "all layers on the GPU"; an incomplete CUDA companion set has its own reason text.
- **F-11 runtime repair** — "Try again" on the runtime banner works while a CPU-fallback model is loaded, and a refusal shows its message.
- **F-12 stopped turns** — a stopped turn's prompt is no longer merged into the next prompt.
- **F-13 extraction chip and tool markup** — an attachment with no extracted text says "No text found", and an unclosed `<tool_call>` block counts as markup.
- **F-14 Git requirement** — chat attachments no longer need Git; an Agent Home run without Git names it as the requirement.
- **F-15 admission logging** — each skipped capacity admission is logged, and knowledge search queries an embedder only when one is installed.
- **F-17 whisper crash on silence** — language probabilities are requested only while speech remains in the uncommitted audio, so a silent window no longer crashes `whisper-server`.
- **F-18 per-application capture** — the session ends when the captured application exits.
- **F-19 scheduler validation** — a `99` cron field and non-JSON job parameters are rejected.
- **4.4 silent attachment truncation** — attachments cut at the inlined-attachment limit now raise the `AttachmentsTruncated` notice.
- **Stopped while thinking** — a user Stop during reasoning is labelled "Stopped while thinking".
- **Runtimes page after an eject** — the runtime status refreshes after a model is ejected.
- **Number fields in Node Settings** — out-of-range values stay as typed and show the range error instead of being clamped.
- **Managed Python card** — it says "Not available on this platform" when no environment is supported.
- **Support bundle** — private and link-local IPv4 addresses are redacted; loopback and ports are kept.
- **Live transcript** — the committed rows scroll inside a fixed-height panel that sticks to the bottom.
- **German strings** — the local-default model labels and the seeded Default Assistant name are translated.
- **Windows CLI docs (F-2)** — the user guide names `current\XE-Local-AI-Engine.WindowsLauncher.exe` as the command-line entry.

### Internal

- **Bundle budget raised for Model Lab's mixture-of-experts work.** `applicationJavaScriptBytes` and
  `lazyModelLabJavaScriptBytes` in `config/bundle-budget.json` are set to the measured build plus a small margin.
- **`TrainingRunStore.DeleteAsync` refuses a run still holding a launch receipt** (`ProcessNotConfirmedStopped`), as Model Lab does: the startup reaper needs that row to
  find a surviving trainer. No route deletes a training run today, so nothing changes for an operator.
- **One convention for absence** (wiki 16, "Absence"). A lookup where absence is normal returns `T?` and is never named
  `Try*`; `Try*` is `bool` with `[NotNullWhen]`/`[MaybeNullWhen]` out parameters; a mutation that can fail more than
  one way returns an outcome type; a missing client-supplied id throws a `ResourceNotFoundException` subtype that one
  handler maps to the bodyless 404, replacing five per-domain handlers and about 100 endpoint null checks. About 400
  `Try*` members were renamed or reshaped and the `null!`/`default!` out assignments are gone.
  `TryMethodConventionTests` keeps it that way.
- **Developer workflow** — `pnpm run acceptance` runs `licenses:check` (the most frequent CI red was a license manifest
  nobody checked locally); a root `mise.toml` pins the CI toolchain (Node 22, pnpm, uv; the SDK stays in `global.json`);
  `scripts/regen-after-merge.sh` regenerates and stages the generated and sorted frontend files after a merge;
  `scripts/dev-start.sh` writes `.tmp/dev-endpoints.json` with the current app URL; `scripts/README.md` indexes every
  script from its header and the docs inventory check keeps it complete.
- **Safety nets** — two new Architecture tests: the save and materialization encryption interceptors must list the
  same columns, and no `ExecuteUpdate` may target an encrypted column; every feature `*NotFoundException` /
  `*ConflictException` / `*ValidationException` / `*UnavailableException` is either named by an exception handler or
  reasoned in `UnhandledExceptionAllowlist.txt`. The five shrink-only allowlists pin a `MaxEntries` ceiling. The gate's
  fail-fast lane prints a `RULE:` line per failing Architecture test, and the gate-history row gains `unreported=`,
  `failed=`, `flakes=` and `ratchets=` columns. `LocalApiRoutes` is a partial class with one file per route family.
- `scripts/run-backend-tests.sh` is now the one backend gate: one Release build, then the batched module and every
  sibling project enrolled from the solution concurrently, each assembly-guarded at a pinned width, with a hollow-gate
  guard and process-group cancellation. Persistence tests copy pre-migrated SQLite templates instead of replaying the
  migration chain per test, unjustified serialization guards were dropped or narrowed, and the CI shard packer's
  weights are re-measured from real runs.
- Dependency waves across NuGet, the frontend runtime and development tooling, and the Python training extras, with
  the reason for each pin-locked alert recorded.
- ADRs 0007 through 0012 and new architecture pages for the modules above.
- Build configuration hygiene: `global.json` pins the `10.0.4xx` SDK band (`10.0.401`, `rollForward: latestPatch`) so
  local and CI evaluate the same analyzer set; Debug skips analyzers through `RunAnalyzersDuringBuild` instead of
  `RunAnalyzers`, so editor squiggles survive the fast loop; the NuGet audit policy is stated explicitly in
  `Directory.Build.props`.
- `.editorconfig` cleaned and calibrated: a naming rule that pointed at the wrong symbol kind corrected, duplicate
  rules removed, the bare-`TODO` severity made explicit, and every rule in the disabled block measured — five with no
  violations promoted to warnings, the rest keeping their measured count on the line.
- Three new architecture guards under `XE-Local-AI-Engine.Tests/Architecture/`, each shipping a shrink-only
  allowlist of what exists today so no new violation can land: `EndpointConventionTests` (file naming, one endpoint
  per file outside the named groupings, sealed endpoints, routes only from `LocalApiRoutes`),
  `EndpointDependencyTests` (what an endpoint may inject, walked recursively through generics) and
  `ThirdPartySdkBoundaryTests` (`OllamaSharp`, `Docker.DotNet`, `Azure.*` and `Microsoft.Identity.Client` fenced out
  of the host, application, persistence, agent and contracts layers). Each list has a second test that fails on an
  entry that no longer violates, so an exemption cannot outlive what it excused.
- The source-scanning architecture guards share one string-aware comment stripper instead of a regex that also
  erased code after a `//` inside a string literal, and every scan-shaped guard now asserts a minimum scanned count
  before its rule runs, so an empty scan can no longer report green. `LayerDependencyTests` additionally pins the
  test and support projects' `ProjectReference` sets, cross-checked against the solution's own `/Tests` membership.
- `EndpointAuthorizationPolicyTests` locks the deny-by-default wiring in from each route's effective metadata: every
  endpoint, every hub route and every hand-mapped route is checked against the policy it is meant to carry. A
  permanent canary endpoint whose only protection is the global configurator makes deleting that one line fail the
  test by name; it is excluded from the OpenAPI document, so it never reaches the generated client.
- `CA2254` (varying log message template) and `CA2200` (rethrow that destroys the stack trace) are stated explicitly
  in `.editorconfig`. Both are already error-equivalent under `TreatWarningsAsErrors`; the lines exist so an SDK
  default this repository does not control cannot quietly relax either one.
- `XE-Local-AI-Engine.Testing.FakeOpenAiGateway` is an in-tree, loopback fake OpenAI-compatible gateway for tests: it
  requires a bearer token and a configured header, records every request, and injects auth, rate-limit and stream faults.

## [1.0.0-rc.2] — 2026-08-24

Tagged `v1.0.0-rc.2` at commit `66ade544637105041572c984e6f4acaf0ae93a3f` and published as a prerelease on
`w0rldx/XE-Local-AI-Engine.Source` on 2026-08-24, carrying the same artifact and evidence set as `1.0.0-rc.1`.

### Added

- **Benchmark module** — benchmark projects that run a prompt suite across models, with a model × KV-cache-type run
  matrix started in one batch, cancellation, LLM-as-judge scoring against a rubric (with reusable rubric presets), and
  re-judging a whole project after a judge-policy change. A project exports as JSON at full detail — transcripts and
  judge verdicts included — or as flat CSV rows. Live progress arrives over a SignalR hub.
- **KV-cache type is chosen per benchmark run**, not fixed for the node, so `f16` and the quantized cache types can be
  compared head to head within one project. The chosen type is recorded on the run and carried into the export.
- **Local GGUF import** — bring a model file you already have, or find one in Hugging Face's GGUF repositories from
  inside the app and download it. Acquisition is transactional: an interrupted download resumes or fails cleanly
  rather than leaving a half-written model in the catalog.
- Large GGUF downloads run as **parallel ranged transfers** pinned to a single commit revision, with every range
  verified — noticeably faster on a fast connection, and no longer able to silently stitch bytes from two different
  revisions of a repository.
- **Training module** — fine-tune a local model on this machine. Build datasets by hand or generate them from a
  definition, run training and evaluation jobs through a single-consumer GPU queue, compare two evaluation runs in a
  comparison report, and export the result as an artifact with a smoke test, a quality gate, and promotion into the
  local model catalog. Trained models and LoRA adapters are committed through the same local importer. The Python side
  runs in a machine-global, **uv-managed** virtual environment the app installs, inspects, and removes for you, with
  install phase and logs streamed to the UI.
- **OpenAI-compatible local model proxy** — point any tool that speaks the OpenAI API at this node.
  `/api/local/v1/proxy/v1` serves `chat/completions` and `embeddings` as verbatim passthroughs to the resolved
  `llama-server` child and synthesizes `models` from the local GGUF catalog. Access is a single operator-managed bearer
  key that can be generated, inspected and revoked; the loopback-only security gate still covers the routes.
- **Image input in chat** for local GGUF models that ship an `mmproj` projector, so a vision-capable model can be given
  a picture rather than only text.
- **Per-model llama.cpp launch arguments** — extra flags saved against an individual model instead of node-wide.
- **AI-assisted drafting** for agent skills: `skills/draft` proposes a SKILL.md the operator then edits. It writes
  nothing on its own; the existing create/update routes stay the only persistence path.
- **Monaco-based code viewer** for code shown in the UI, replacing the previous plain rendering.
- A configurable **local chat invocation timeout**, so a slow local model on a large prompt is no longer cut off by a
  fixed limit.

### Changed

- **Agent-chat wiring overhaul.** Timeouts are wired end to end (the embedding HTTP timeout is now its own setting
  rather than sharing the chat one), regenerate takes the same path as a normal send instead of a divergent one,
  llama.cpp sampling options set in the UI are actually passed through to the runtime, the watchdog derives its
  deadline from the same wiring and leaves a breadcrumb when it fires, and several controls that claimed authority they
  did not have — session approval, the tools overview, restart-required copy — now say what the enforcing layer really
  does. Dead settings that no code read were removed.
- Every page uses one shared `PageShell`/`PageHeader` layout, so headers, spacing and page-level actions are
  consistent across the app instead of per-feature.
- Per-model llama.cpp launch arguments reserve `--lora` and `--lora-scaled`: a model whose extra arguments carry
  either flag is refused with an explicit message. Adapters are attached by the training module, which owns their
  lifecycle, and a hand-written launch flag would silently bypass it.
- The launch-policy fingerprint moved from 4 to 5, so every already-fitted model is re-fitted once on the first start
  after the update. No action is required; the re-fit is automatic and happens only once.

### Fixed

- A nine-item endpoint audit: HTTP status and error-shape corrections across the local API, so a rejected request
  reports the reason it was actually rejected for instead of a generic failure.
- Chat and UI fixes carried over from the audit passes, including the approval card on an unpaired node and the
  invocation lifecycle tracking behind a running turn.

### Internal

- The test suite was made substantially faster (CI job ~28 → ~17 min, local run ~6:02 → ~1:48) and the coverage
  pipeline now requires a Cobertura report per unit rather than accepting a missing one.
- A code-hygiene program: private tuples replaced by records, duplicated helpers consolidated, `NodeChatStreamService`
  and the `llama-server` supervisor decomposed, and endpoint de-duplication helpers introduced. No behaviour change.
- Python quality tooling and a documentation-freshness pass over `docs/`.

## [1.0.0-rc.1] — 2026-08-09

Tagged `v1.0.0-rc.1` at commit `ecc18fae764dffee7383943e7bae25cc02c7bfa3` and published as a prerelease on
`w0rldx/XE-Local-AI-Engine.Source` on 2026-08-09. **This is the first release cut from the public repository**, under
the new `1.0.0-rc.N` version scheme and the new CI Velopack pipeline; every earlier release went through the retired
tester-repository flow. The project was relicensed to **Apache-2.0** for it.

### Added

- Official **portable Linux distribution** as a Velopack AppImage with in-place self-update.
- Detached `CHECKSUMS.sha256`, `RELEASE-MANIFEST.json`, and `RELEASE.spdx.json` generated from remotely verified draft
  bytes.
- Payload SPDX generation/validation and bundled dependency-license disclosure checks.
- **Custom tools** — operator-defined tools an agent can call, either an HTTP endpoint reached through a proxy or a
  local executable. Persisted with AEAD-encrypted secrets, managed from a React UI with explicit danger warnings,
  gated by a node-settings toggle, and carried through the tool-approval policy with a per-agent approval lock.
- **Custom slash commands** for chat.
- **Durable read-only agent delegation over MCP**, so an external MCP client can hand work to a saved agent and follow
  the run.
- A **local admin password reset CLI** (`--reset-admin-password`) for the case where nobody can sign in.
- **Optional progressive onboarding tutorials**, skippable and resumable.
- A framework-dependent **Windows launcher** alongside the self-contained one.
- Codex provider: the `gpt-5.6` sol/terra/luna models, defaulting to terra.
- Open-source project documentation — `SECURITY.md`, `CONTRIBUTING.md`, `CODEOWNERS`, a PR template, a user guide, and
  a translation contributor guide with locale parity tests that auto-cover every locale.

### Changed

- Official Windows distribution remains portable-only and is now enforced as exactly one Velopack `Portable.zip`
  produced with `--noInst`; no `Setup.exe` is published.
- Public update checks are anonymous. The `main` flavor follows stable releases, the `tester` flavor includes release
  candidates, and Velopack's independent OS channel selects Windows or Linux packages. Both channels now point at this
  repository.
- The release workflow binds the version, tag, and source commit. Matrix jobs build only; a protected serialized job
  merges both Velopack channels, verifies remote bytes, and attaches detached evidence. A second protected job
  re-verifies and publishes the unchanged draft after a separate approval.
- Release artifacts remain unsigned because no signing certificate exists. Signing is planned; the publication gate
  requires an approved, current unsigned-risk decision in the interim.
- Chat streaming moved to a **delta-only protocol** with O(delta) persistence, bounded channels, and a disconnect
  grace period, replacing the full-content-per-frame path.
- The chat composer pre-checks message size, and the inbound message cap is a legible 256 KB rejection rather than a
  dropped connection.

### Fixed

- **Access tokens survived a password change.** Changing or resetting a password now invalidates every outstanding
  access token through the security stamp, and a token that carries no stamp fails closed.
- A cloud-routed model no longer triggers a pointless local warm-up of a local model.
- Windows portable startup: the packaged launcher calls `VelopackApp.Build().Run()` from a synchronous entry point,
  persists startup diagnostics, and vendors its apphost license files instead of sourcing them from the SDK pack. A
  missing .NET 10 runtime, which failed silently, is now documented.
- The packaged Linux AppImage launches from any working directory.
- Host shutdown no longer crashes when the MCP shutdown token cancels.
- The effective runtime context window can **raise** the context budget, not only shrink it.
- Custom tools security review: an SSRF bypass in the HTTP proxy, `--` argument corruption, and header substitution.
- `nanoid` GHSA-2v37-7h3g-55p8 patched and the frontend license manifest regenerated.

### Performance

- Inference-stack audit (v2) remediation: a speculation contract, supervisor admission gates, read-side caps, and a
  streaming redesign. Pooled roles yield their capacity slots to chat, and `--cache-ram` is passed explicitly.

## [0.1.0-rc.5.1] — 2026-08-05

Tagged `v0.1.0-rc.5.1` at commit `cc37f1a588c31cf2ad088c9d75bae2fb637a3234` and published as a prerelease through
the historical tester repository on 2026-08-05. No corresponding release exists in the canonical public repository.
This is a provenance-only entry: the detailed shipped change set was not reconstructed during this documentation pass.
The version and immutable tag are already used and must not be reassigned to later source.

## [0.1.0-rc.5.0] — 2026-08-04

Tagged `v0.1.0-rc.5.0` and published to the tester repo on 2026-08-04 (pre-release). **`0.1.0-rc.4.2` was never cut** — the target moved straight from the burned
`0.1.0-rc.4.1` to `0.1.0-rc.5.0`. `0.1.0-rc.4.1` remains burned and its detailed notes are reconstructed; its source
tag now resolves to version-bump commit `a92a2a09`.

### Added

- Development Mode: a default-on, node-local coding workflow with engine-owned detached Git worktrees, deterministic
  validation, independent review, hash-bound evidence, and an explicit final host apply.
- Development Mode **container sandbox** — a Docker daemon wrapper, container runtime provider and daemon preflight;
  per-feature provider selection through role interfaces (AgentHome and Coder cannot acquire a container requirement,
  because the type system forbids it); a provider-neutral mount broker; per-task runtime roots mounted with
  sandbox-resolved paths emitted; copy-into served through the workspace bind mount; an engine-owned standalone clone
  for the managed workspace; and the provider *actually in force* reported on the capability endpoint. It is **opt-in**:
  `Development:Sandbox:Provider` ships unset, so Development Mode still runs on the process provider until an operator
  names the container one. ADR 0004 accepts this as an **optional** Docker dependency for Development Mode execution
  only — Docker remains off the inference path.
- Development Mode **per-project command profiles**: build/test/lint commands configured per project and snapshotted
  onto the attempt, so an evidence record is bound to the commands that actually ran, with the profile confirmation
  shown on the register path too.
- Development Mode can **create a project from a template repository**, with a template picker, destination and
  registry in the UI.
- Development Mode **structured test-result adapters**: validation output is parsed into visible pass/fail counts
  rather than left as a log a human has to read.
- Development Mode renders the **attempt terminal reason** in the UI, so a run that stops says why it stopped.
- The selected local model is **kept warm** rather than evicted between turns, with safeguards on the keep-alive path.
- **Template-native reasoning** is detected as a second reasoning capability, alongside the flag-driven kind.
- The in-app CUDA source build targets **Blackwell**: the fallback architecture list is `75;86;89;120`, so a 50-series
  card still gets a usable binary when compute-capability detection returns nothing.
- llama.cpp pinned to **b10201** (CUDA source commit `8f4646a6`, all ten asset SHA256 digests re-verified). The old
  b9692 pin predated the gemma4, qwen35 and qwen35moe architectures and could not load three of the four
  current-generation models tested. **NVFP4** quants are now recognized by the GGUF parser and priced at MXFP4's
  measured density — an unrecognized token failed `IsUsableGgufFile`, so a repository shipping only NVFP4 vanished
  from search entirely.
- The hardware profile reports **measured GPU layer placement** — read from llama.cpp's own model-load banner on every
  GPU load rather than inferred — and warns when only part of a model fits on the GPU. The card reads
  "Layers on GPU · 38 / 49", or "Not measured yet" before any model has loaded, never a misleading zero. Partial
  offload is kept distinct from a full CPU fallback end to end, with its own field, alert and colour, so neither
  warning can speak for the other: a CPU fallback means the GPU is not being used at all, while a partial offload means
  the GPU *is* in use but part of the model is served from system RAM — correct, and several times slower.
- Context is allocated from the model's measured resources rather than a fixed request.
- Inference profiles are bound to launch identity, so a frozen profile is never replayed against a different runtime.
- Knowledge base: a Nomic **Matryoshka** vector identity, applied only for `nomic-embed-text-v1.5`.
- Generalized llama.cpp **managed source builds** — build a llama-server from source (official or custom repository)
  as a first-class managed runtime, with provenance tracking and lifecycle recovery.
- Linux stable-diffusion.cpp **managed source builds** for CPU, Vulkan, and CUDA — including official pinned or
  operator-acknowledged custom GitHub revisions, prerequisite checks, streamed build logs, crash-safe adoption,
  provenance tracking, repair/removal controls, and fail-closed runtime validation.
- Token-usage and cost accounting: a usage ledger with a fine-grained provider dimension, an `agents/usage-summary`
  aggregate, server-computed `EstimatedCostUsd` per bucket/provider/total, an approximate default rate table, and
  operator-editable per-model rate overrides with a usage dashboard.
- Node-wide **tool-approval policy**: a `ToolCategory` taxonomy on tool offers, `IToolApprovalPolicy` with a
  permissive no-op floor, a `NodeToolApprovalPolicy` backed by node settings, tool risk-class surfaced on the agent
  tool catalog, and an audit row plus metric per approval decision. The compose is strictly tighten-only — a policy can
  add approval, never waive it — and an `Unknown` category fails closed.
- Interactive tool approvals in chat: pending approvals surface on the local stream with approve/deny controls on the
  tool card, resolved through a loopback endpoint.
- Scheduler can run a **saved agent** on a schedule (`RunSavedAgentHandler`): node-local models only, capacity-gated,
  with approval-required tools stripped for unattended execution.
- Knowledge base: plain chat can be grounded on the knowledge base with a "Use Knowledge Base" toggle and a collapsible
  Sources strip, clickable source cards that open the document drawer, token-aware chunk sizing keyed to the embedding
  model's context, score-aware hybrid fusion on the no-reranker path, one-click download of a recommended
  cross-encoder reranker, and last-known-good RAG results served with explicit disclosure.
- Encryption and privacy: chat message content and metadata are encrypted at rest; conversation retention is
  configurable and **off by default**, and a purge removes the full conversation footprint.
- Runtime hardening from the fourth and fifth audits: a runtime **device audit** that detects a silent GPU→CPU
  fallback, a process-wide **GPU model-load admission gate** shared by the LLM and image supervisors, a central
  `llama-server` launch policy (deterministic `-c`, GPU KV-cache/flash-attention defaults with a one-shot safe
  fallback, CPU thread policy), and the effective context window probed post-readiness and propagated into both
  context budgeters and the chat context meter.
- Observability: TTFT and pre-spawn metrics, a cancelled-turn counter, first-run spans, invocation trace IDs, and
  persistent file logging with supervisor lifecycle logs.
- Cloud providers: Entra ID authorization-code sign-in (confidential client + PKCE) and the OpenAI v1 API surface for
  Azure Foundry connections.
- Model advisor: a curated model catalog with MoE-aware fit, sectioned recommendations UI, and an advisory quantized-KV
  (Q8_0) estimate on catalog recommendations.
- Agent harness: a base instruction scaffold, `TurnPolicy` with a budget hard-stop, deterministic input-context
  budgeting per turn, tool-argument validation with a model repair loop, and stream-idle/tool-call timeouts with a
  pre-first-token retry.
- `node.sqlite` is snapshotted via `VACUUM INTO` before pending migrations are applied.
- **Agent Skills**: a node-scoped skill library with a per-agent pick-list and a MAF `load_skill` tool, plus importing
  external skills from an archive, a Git repository, or pasted text — the trust decision shown before import, imported
  content fenced as untrusted, and Agent Skills spec frontmatter carried through.
- **Non-destructive conversation compaction**: long conversations are summarized locally (user-selected model, with a
  cloud→local fallback notice) without discarding the original turns, replacing the earlier truncation-only behaviour.
- Runtime acquisition visibility: the runtime registry owns and surfaces publisher/acquisition state, so a download or
  managed source build is observable rather than silent.

### Changed

- Release packaging and update-channel validation hardened in `publish/package-tester-win.ps1`.
- The orphaned `approved_utility_images` store, interface, and table were removed (the last residue of the retired
  container-based model-fit path); the table is dropped by migration.

### Fixed

- **A new Linux + NVIDIA user hit four dead ends on first run.** The knowledge base could not index anything, because
  there was no in-app way to obtain an embedding model and the failure told the user to "pull" an Ollama-style model on
  a llama.cpp-default product — there is now a one-click recommended-embedding download beside the reranker one, and the
  failure message names the button. Tool calling stayed withheld even after the allowlist was corrected, because
  `LocalToolOfferProvider` captured `AgentHome:ToolCapableModels` at DI composition and never re-read it, so the UI
  showed a model as tool-capable while the offer seam denied it; the setting is now read live, as its own help text
  already claimed. The model catalog's architecture gate failed **open** exactly where it exists to fail closed — all 41
  entries declared the same `minLlamaCppTag`, so eight gemma4/qwen3.5 entries the live run proved unloadable were
  offered anyway; those eight now floor at b10201. And "Refresh catalog" returned 200 with a green success toast while
  being a guaranteed no-op, since no configuration defines a refresh source; the response now says so.
- Development Mode attempts are survivable and their failures legible: a failed validation renders as failed with the
  fault still identifiable, rather than collapsing into an opaque terminal state.
- Development Mode mounts a bounded `noexec` tmpfs at `/tmp` inside the container, without which `dotnet` cannot run at
  all.
- Development Mode path redaction is anchored on the identity container rather than its position, and
  container-internal roots are redacted without the generic pattern swallowing the file name and line number.
- Repository-local Git configuration can no longer execute host commands: exec-bearing git config is pinned, closing
  the `.git/config` execution vector for both AgentHome and Development Mode.
- Image-model downloads that failed were silent forever — the start endpoint fired the transfer on a detached task that
  swallowed every failure into a log line and returned 202. A download coordinator now owns the transfer, every
  download ends in an observable terminal phase, and a failure surfaces inline plus as a toast. A job card also
  reported the *requested* image dimensions, not the produced ones; sd-server rounds the latent grid up to a multiple
  of 64, so a requested 100×512 came back 128×512 and the app stated a false fact about its own output. Dimensions are
  now read from the produced PNG's IHDR header.
- A model whose weights **alone** overflow the combined GPU + RAM budget — roughly a 70B-class Q4 on a 32 GB box, not
  the 20–30B models the advisor recommends, which fit by splitting layers across GPU and RAM — was launched at the
  *smallest* context tier, 2048 tokens. That is the one window where the conversation budgeter's reserved output floor
  claims half the window and the agent scaffold alone overflows the always-keep set, so every send failed with a
  context-budget error that read as an application bug rather than an oversized model. Collapsing to the smallest tier
  also bought nothing, because the weights term that overflowed does not shrink with the context window. The degraded
  launch now floors at 8192 and only ever walks *down* from there, keeping the largest tier whose window-scaled cost —
  the KV cache plus its share of the safety margin — fits the combined budget; a smaller tier now requires a host that
  cannot hold even the KV cache. Embedding and reranker roles carry a single configured window and are untouched.
- An inference backend that could not be determined — a probe timeout or a spawn failure — rendered as silence, which
  was indistinguishable from a healthy GPU. It now surfaces as its own alert carrying the measured reason, beside but
  distinct from the CPU-fallback and partial-offload warnings.
- **A `llama-server` startup failure could leave its automatic recovery unrun** — one symptom, three independent
  faults. Two of them affected every launch, chat included. First, the classifier substring-tested the *joined* startup
  capture and matched the KV-cache wording before out-of-memory, so a genuine KV-cache allocation failure —
  `failed to allocate buffer for kv cache` on one line, `cudaMalloc failed: out of memory` on another — was read as a
  flash-attention incompatibility and the automatic context down-tier was skipped. That is likely the most common
  out-of-memory shape on a 16 GB box. Second, the incompatibility markers it tested for never matched what llama.cpp
  actually emits: `V cache quantization requires flash_attn` contains no "flash attention", no "kv cache" and no
  `-ctk`/`-ctv`, so real incompatibilities classified as `Other` as well and that branch was largely unreachable.
  Classification is now per line and then reduced — within a line an unambiguous out-of-memory wins, then a cache-type
  or flash-attention marker, then generic allocation wording; across lines out-of-memory outranks compatibility — and
  `kv cache` is gone from the marker set, because it names a component, not a compatibility problem. The third fault
  was narrower and reached only **operator-triggered model profiling runs**, which already raise llama.cpp's log
  verbosity: that pushed the failure text out to roughly line 484 while the captured diagnostic window kept only the
  first 64 lines, leaving the classifier nothing but model-loader metadata. The window now retains the END of the
  output, where failure text always is, and classifies identically at any verbosity. Chat launches were never affected
  by this third fault — at the default verbosity the failure text sits at line 11 of 18, well inside the window.
- MTP draft models are no longer flattened into the base model's quant ladder.
- A browser reload no longer leaks an Open Canvas run slot.
- The UI stops advertising capabilities the enforcing layer denies.
- OTLP log export actually receives log events.
- The legacy CUDA build is given an `$ORIGIN` build RUNPATH, so a relocated build finds its own shared objects.
- Knowledge base: native query cache hits restored.
- **llama.cpp official source builds answered 409 on every attempt.** `LlamaCppSourceBuildRequestValidation.Normalize`
  ran at three layers and was not idempotent: for `source=official` the first pass wrote the server-selected
  repository, which the strict "the official repository is selected by the server" rule then rejected on the second
  pass. Custom-source builds were unaffected. Normalization is now idempotent and the endpoint no longer pre-normalizes.
- A non-`ProblemDetails` error body rendered an **empty** toast — `ApiError` discarded the real reason because it read
  only `detail`. It now resolves `detail → message → title`.
- Source-build lifecycle: relocated source runtimes are preserved, source selection provenance is retained, runtime
  mutations are serialized, the mutation gate is released during readiness, and the runtime fails closed on drift.
- Image source builds now run git/CMake in an allowlisted environment with isolated Git configuration and fetch custom
  revisions directly by SHA; invalid managed image runtimes expose an eject/remove recovery path without requiring
  Development Mode.
- A DI factory read node settings unguarded at construction, NRE-ing every host-based test; `Load()` is now null-guarded.
- Local-default chat resolves the concrete model through the installed mirror.
- Terminal image-job replay logs are evicted on an idle node, and the CUDA build log is bounded.
- Invalid scheduler `reasoningEffort` overrides fall back to the agent's own effort.
- API responses are validated in the attachment and onboarding queries.
- Dependency maintenance: `sharp` advisory patched, Aspire SDK aligned, third-party license manifest refreshed.

### Performance

- Chat: markdown renderer identities stay stable across streaming frames, so a streamed answer no longer re-mounts its
  whole rendered tree on every token batch.
- Client: queries default to a 30-second `staleTime`, and non-fallback locales load as separate chunks instead of
  riding in the main bundle.
- Build: analyzer execution is gated to Release and CI, taking a local Debug build from ~84 s to ~10 s. **A Debug build
  therefore no longer runs the static-analysis wall** — a backend change is only verified by
  `dotnet build XE-Local-AI-Engine.slnx --configuration Release`.
- Chat: long threads are windowed in `ChatMessageList` (`@tanstack/react-virtual`), per-turn invalidations are scoped
  to what a turn actually changes, streamed content is backed by an immutable accumulator (removing an O(n²) clone
  cost), and redundant per-turn work was removed (one agent-definition read, cached provider resolution, memoized
  token estimates).
- SignalR: one refcounted connection shared per feature hub.
- Knowledge base: concurrent search arms with batched hydration/expansion, one query per document for context
  expansion, and vector-search row IDs materialized only for accepted candidates.
- Routine HTTP request logs demoted to Debug.

### Testing

- `TestingWebAppFactory` no longer leaks its temp SQLite/nodedata/wwwroot artifacts, and
  `scripts/run-tests-memory-safe.sh` runs the heavy module in fresh per-namespace processes to work around the
  `WebApplicationFactory` host-retention leak (an upstream framework characteristic, test-only).

### Known issues

- No backend hard coverage gate (no baseline yet, so a real threshold would either block the RC or be hollow). The
  frontend coverage thresholds are enforced only by `test:coverage:check`, which the packaging script runs.
- Local-only mode (no `CentralPlatform:BaseUrl`): cloud services remain registered and fail with a generic HTTP error
  if invoked directly; the UI surface is capability-gated off. Proper fail-fast messaging is still outstanding.
- Windows AMD/Intel GPU: GPU hardware is not detected on Windows for AMD or Intel GPUs; these configurations fall back
  to CPU mode. NVIDIA on Windows is unaffected. A DXGI VRAM/vendor probe is a deferred follow-up.
- Upstream ships no Linux CUDA prebuilt llama.cpp binary **at any tag**, b10201 included. On Linux an NVIDIA box
  resolves to Vulkan; CUDA requires either the bring-your-own-binary override or the in-app build-from-source runtime.
  That source build now pins b10201 and compiles for `sm_120`, so Blackwell cards are covered — but it is still a
  build the user has to run, not a download.
- The `main` update channel now targets this repository (`appsettings.AppUpdate.main.json` →
  `github.com/w0rldx/XE-Local-AI-Engine.Source`); release distribution consolidates here going forward.
  Historical tester RCs remain in the separate tester repo.
- **The agent process sandbox contains far more on Linux than on Windows, and says so only in a log line.**
  `ProcessSandboxRuntimeProvider` always enforces the working-directory jail, a scrubbed child environment, per-command
  timeouts and captured-output byte caps. Everything beyond that is *measured* per host at startup, never assumed: where
  `setsid`, `systemd-run --user` and `unshare` are all present and prove themselves by really performing the operation,
  AgentHome and Coder additionally get memory/PID/CPU ceilings and a fresh network namespace with no route to loopback,
  the LAN or the cloud-metadata endpoint. Off Linux — which is every Windows tester — none of those mechanisms exist,
  `SandboxContainment.None` applies, and the sandbox is a plain child process with no network isolation and no resource
  limits. The provider never advertises what it cannot deliver and fails closed on a guarantee it cannot honour, so
  nothing lies; but a Windows tester gets the jail and the approval gate as their only controls, and the UI does not
  distinguish the two cases. A Windows Job Object mechanism is a deferred follow-up.
- **Development Mode on Windows executes repository code as the signed-in user**, with full network access and no
  resource limits — the container provider is opt-in and unset by default, so Development Mode falls back to the process
  provider, which has no containment mechanism off Linux. Separately, Development Mode keeps network access
  **Unrestricted by deliberate decision on every platform**, including the contained Linux path: its `dotnet restore`
  needs the network until the dependency-manifest work ships, and denying egress there would be an outage, not a
  hardening win. Treat a Development Mode run as running the repository's own build and test commands on your machine,
  because on Windows that is exactly what it is.
- All local chat catalog tools ship auto-execute this RC (`LocalAgentToolRegistry.CatalogRequiresApproval` is
  `false`); the node-wide per-agent tool-approval policy (OPP-03) still applies on top where configured.
- ModelFit's Benchmark mode is inert scaffolding: a refresh request for it is rejected with "Benchmark refresh is not
  yet enabled"; only the Recommend path is live.
- Voice output ships opt-in and off by default, and the remote-TTS fallback in the voice manifest contract is
  deferred (unbuilt; always `null` on the manifest).
- Image-model downloads **cannot be cancelled** once started — the endpoint returns 202 and the transfer runs to its
  terminal phase in the background regardless. Progress and failure reporting were fixed this release: a download now
  reports byte progress whenever the source sends a content length, and always ends in an observable terminal phase.
- Image generation has no Linux CUDA path: stable-diffusion.cpp ships no Linux CUDA prebuilt, so a Linux NVIDIA box
  generates images via Vulkan (or the CPU floor), unlike chat's CUDA source-build option.
- Chat retention policy is configured only via `appsettings` (the `ChatRetention` section); there is no UI to view or
  change it yet.

## [0.1.0-rc.4.1] — 2026-07-07

> **Reconstructed section.** The source tag `v0.1.0-rc.4.1` resolves to version-bump commit `a92a2a09`, but detailed
> release notes were not recorded at publication time. The contents below are inferred from the 15 commits between
> `v0.1.0-rc.4.0` and that version-bump commit and may not match the artifact exactly. The version string is burned —
> do not reuse it.

### Added

- Entra ID authentication mode for the Azure Foundry provider, with matching UI in cloud settings.

### Fixed

- Entra ID concurrency and device-code durability in the cloud providers.
- `EntraSignInMethod` string-to-union casts guarded in cloud settings.
- The cloud-settings save toast claimed credentials were cleared for keyless auth modes.

## [0.1.0-rc.4.0] — 2026-07-06

### Added

- Versioned Windows tester pack/upload script (`publish/package-tester-win.ps1`) — from this release on, the canonical
  release path.
- Uninstaller scripts shipped in the tester bundle: `publish/windows/uninstall-xe-local-ai-engine.ps1` (PowerShell 5.1)
  and `publish/linux/uninstall-xe-local-ai-engine.sh` (POSIX `sh`). Both stop the node and the `llama-server` /
  `sd-server` children it spawned — matched strictly by executable path under the app's own data dir, so an unrelated
  `llama-server` is never touched — then, after an explicit confirmation, delete **only** the per-user data directory.
  They deliberately do **not** remove application binaries: a Velopack-managed install is detected and left to
  Velopack/the OS uninstaller, and portable-zip users delete the unzipped folder by hand. Both refuse to run elevated
  and support `--dry-run` / `--keep-data` / `--yes`.
- Speculative decoding for `llama-server` with operator-settable modes and draft-model support.
- Prompt-cache prefix reuse for chat servers.
- Local cross-encoder reranker stage in the knowledge base.
- Persistent file logging and supervisor lifecycle logs; sandbox capabilities reported honestly.
- Multi-language voice output via OS speech voices, and About / Report-a-problem in the mobile navigation drawer, with
  mobile logout in the drawer and auto-fullscreen dialogs.
- `scripts/dev-stop.sh --all` sweeps every running AppHost stack.
- Agent and knowledge-base tool-result budgets, a pinned iteration cap, and a model-derived embedding dimension.

### Fixed

- Mobile responsiveness for the chat view and app-wide layouts.
- Markdown is stripped from voice-mode TTS output.
- GPU free-VRAM capacity fit, FTS hybrid recall, and image-runtime reliability.
- The release workflow seeds the SPA `.env` from the template; canonical app title.
- New Sonar/CA analyzer errors after a package update.

### Performance

- De-quadratic per-token streaming hot path on both ends.

## [0.1.0-rc.3.0] — 2026-07-02

### Added

- **Knowledge base / RAG**: persistence entities and blob store, the ingestion + embedding pipeline, hybrid retrieval
  (FTS5 BM25 ∪ vector cosine fused by Reciprocal Rank Fusion), endpoints and a SignalR hub with explicit delete, MAF
  tools, and a React Knowledge page.
- **Local image generation** (stable-diffusion.cpp): image model registry, store, binary manager and migration; an
  `IImageRuntime` sd-server adapter with supervisor and job client; an image job coordinator with encrypted store and
  SignalR hub; and a React image-generation feature with form, job list and gallery. Verified end-to-end in-app.
- Custom Azure Foundry request headers with an operator host allowlist, plus React UI for custom headers, host
  suffixes, and a managed-identity egress warning.

### Fixed

- Knowledge base: three embedding gaps closed (out-of-box embedding resolve, GGUF model kind, chat-model exclusion);
  the resolved embedding model name is used as the vector identity; staleness is guarded against a non-confident model
  resolution so a transient outage can't mass-reset a healthy corpus; terminal indexing status reflects live; the
  knowledge-base SignalR hub WebSocket is proxied in dev.
- Open Canvas delivered run events to late subscribers via an event buffer and replay, fixing the subscribe-after-
  publish race that left the UI with no output and a stuck Cancel button.
- Chat surfaces a failed stream instead of hanging on a hub error.
- `llama-server` fails fast when it exits during model load.
- The image GPU backend selector falls back to CPU when no Vulkan device is present.
- The loaded-models poll no longer logs Ollama-unreachable as a warning.

## [0.1.0-rc.2.0] — 2026-06-29

### Added

- Azure AI Foundry as a cloud chat provider.
- Linux CUDA support for `llama-server` by two routes: a bring-your-own-binary override and an in-app
  build-from-source self-managed runtime. (Upstream ships no Linux CUDA prebuilt.)
- AgentHome enabled with the process sandbox.
- Local-only frontend error-snapshot capture with a diagnostics panel and W3C trace correlation.
- Stable DataProtection key ring, with `node.key` DPAPI-wrapped on Windows.
- Open Canvas preview: n8n-style drag-from-palette node creation.

### Changed

- Ollama isolated behind a single seam, misleading symbols renamed, and the sandbox default hardened.
- ModelFit DTOs split by concern and scheduler wire enums isolated.

### Fixed

- The refresh endpoint is rate-limited, stopping a pre-auth 401 retry storm.
- `LocalChat.DefaultModel` set to the GGUF first-run id.
- The llama.cpp runtime is flagged for update only when the installed version is older than the recommended one.
- The voice manifest mock is rejected in production builds.

## [0.1.0-rc.1.2] — 2026-06-27

### Added

- **Inference optimizer**: an `inference_profiles` store with benchmark metric columns, a profile resolver with
  invalidation and machine key, a real `--list-devices` available-VRAM probe, GGUF Mixture-of-Experts detection, a
  supervisor profiling seam with fit-params parser, an explore/benchmark/freeze orchestrator, operator endpoints, a
  React panel, and profile-driven `llama-server` launch arguments.
- Model-fit advisor: quant-ladder fit with recency and popularity ranking, and a recommended GGUF quant variant in the
  download picker.
- Auto-generated changelog for Velopack releases via git-cliff.

### Changed

- Quant quality unified into a single `QuantLadder` source of truth.

### Fixed

- Orphan-proof `llama-server` teardown and a reliable `dev-stop` (`aspire stop` is a no-op on this stack — every
  resource is a detached DCP-owned process, so a killed session otherwise leaves a `llama-server` holding its port and
  GPU VRAM).
- Every `llama-server` spawn pins `--parallel 1 --no-warmup`; the default `n_parallel=4` reserved 4× KV cache.
- Stream watchdog timeouts raised for slow large local models.
- Local GGUF model deletion goes through the GGUF store rather than a dead Ollama path.
- In-flight TTS chunks are cancelled on barge-in so Stop actually halts audio; the pointless tap-to-enable audio banner
  was removed.
- `.sh` files keep LF endings on Windows; git-cliff is called directly in the runbook.

## [0.1.0-rc.1.1] — 2026-06-26

### Added

- Welcome-screen language picker with translated tour buttons.
- Voice audition from node settings before choosing a voice.

### Fixed

- `vpk pack` has no `--pre` flag — the invalid argument was dropped from the pack step (it is valid only on
  `vpk upload github`).
- Body-less POST job-action endpoints returned 415; they now declare `Accepts<TRequest>()`.
- Scheduled runs notify on completion.
- The selected voice drives the chat engine, and Web Speech honours `voiceId`.
- Kokoro `wasmPaths` set via the env accessor rather than `env.backends`; benign onnxruntime warning noise silenced.
- `RootErrorComponent` moved out of the routes directory.

## [0.1.0-rc.1.0] — 2026-06-26

Initial developer release candidate, targeting external Windows 11 testers via a self-contained portable bundle. There
is no OS-native installer: MSI/deb/rpm packaging is deferred, and the runtime is self-provisioning (it downloads its
own llama.cpp binary and GGUF models into the per-user data dir on first launch).

### Added

- Agent Mode foundation: AgentHome write-back loop, Playbook phases P1–P5 (manual, feedback, analysis, eval-gate,
  monitoring + retrieval), embedding-cosine ranker, harvest-golden.
- Agency-agents starter pack: 14 MIT-licensed persona templates importable via the Operator UI.
- Codex OAuth cloud chat provider (ChatGPT-subscription sign-in) with tool-calling support.
- Scheduler foundation (Quartz.NET) with a React management UI and realtime SignalR push.
- Model-fit recommendations: in-process hardware/GGUF estimator, Quartz-driven refresh, React UI.
- Model type classification (`Unknown`, `Chat`, `Embedding`, `Reranker`) with persisted detection and operator
  override, plus capability gating (thinking/tools auto-detected; Ollama 0.30.5 pinned).
- Unified dialog system (`DialogShell`, `useUnsavedChangesGuard`, `MarkdownEditorField`).
- hey-api single-source-of-truth migration: the backend OpenAPI spec drives every React REST client.
- Chat ordered-parts rendering (reasoning ↔ tool ↔ answer in one ordered list).
- Chat advanced sampling options (dev-gated per-send `temp`/`top_p`/`min_p`/`num_ctx`).
- Conversation title encryption (interceptor plus additive migration).
- Table pagination (`useTablePagination` + `TablePaginationFooter`, default 25 rows).

### Removed

- The obsolete `tools/installer` bundle project (a .NET installer CLI) was deleted on 2026-06-19, before this tag. As
  of this release there is **no installer of any kind** — the distribution vehicle is a portable bundle plus a launcher
  script. Uninstaller scripts arrive at 0.1.0-rc.4.0.

### Fixed

- Non-UTC timezone failure in `CapabilityReporterTests` (`TZ=Europe/Berlin` in the test step).
- Chat errors shown once as an alert, surviving regenerate and reload.
- Per-turn reasoning effort preserved across model switches.
- HuggingFace model delete 400 — slash encoding in model-name path endpoints.
- OpenAPI client drift (a one-line Biome formatting diff in `client.gen.ts`).

### Known issues

- Conversation titles are encrypted at rest; pre-existing titles (including operator renames) are re-derived from the
  first user message by a one-time startup backfill. Custom renames from before the migration are not preserved, and
  conversations without a user message keep a `NULL` title.

## Historical tester releases (provenance)

The tester repo is the authoritative record of what reached a tester. Reconciled 2026-07-24 against
`gh release list --repo w0rldx/XE-Local-AI-Engine.Tester-App` and `git tag -l`:

| Version | Source tag | Tester release (published, UTC) |
|---|---|---|
| 0.1.0-rc.1.0 | `v0.1.0-rc.1.0` | 2026-06-26 |
| 0.1.0-rc.1.1 | `v0.1.0-rc.1.1` | 2026-06-26 |
| 0.1.0-rc.1.2 | `v0.1.0-rc.1.2` | 2026-06-27 |
| 0.1.0-rc.2.0 | `v0.1.0-rc.2.0` | 2026-06-29 |
| 0.1.0-rc.3.0 | `v0.1.0-rc.3.0` | 2026-07-02 |
| 0.1.0-rc.4.0 | `v0.1.0-rc.4.0` | 2026-07-06 |
| 0.1.0-rc.4.1 | `v0.1.0-rc.4.1` | 2026-07-07 |
| 0.1.0-rc.5.0 | `v0.1.0-rc.5.0` | 2026-08-04 |
| 0.1.0-rc.5.1 | `v0.1.0-rc.5.1` | 2026-08-05 |

**Update 2026-08-05:** `0.1.0-rc.4.2` was never released — the version target moved directly from the burned
`0.1.0-rc.4.1` to `0.1.0-rc.5.0`. Releases `0.1.0-rc.5.0` and `0.1.0-rc.5.1` completed the historical tester-repository
line shown in the table.

All nine shipped as GitHub **pre-releases**. All nine local release tags map 1:1 to a tester release. The section dates above are
the **tester publish dates**, not the tag dates — they differ for
`0.1.0-rc.1.1`, whose commit was tagged at 00:35 local time on 2026-06-27 but published at 22:41 UTC on 2026-06-26.

The `v0.1.0-rc.4.1` source tag now resolves to version-bump commit `a92a2a09`, so the source and historical tester
release inventories are fully reconciled. Its section above remains marked as reconstructed because detailed release
notes were not recorded at publication time. The version string is burned. See
[`docs/velopack-release-install-guide.md`](docs/velopack-release-install-guide.md) for the historical two-repository
release model and the gates that replaced it. No local release tag lacks a tester release.

### Public-repository releases

From `1.0.0-rc.1` onward, releases are cut by the CI release workflow and published on
`w0rldx/XE-Local-AI-Engine.Source` itself. The tester repository plays no part in this line, so the table above stops
at `0.1.0-rc.5.1` and does not grow. Verified 2026-09-15 against
`gh release view --repo w0rldx/XE-Local-AI-Engine.Source`:

| Version | Source tag | Source commit | Published (UTC) |
|---|---|---|---|
| 1.0.0-rc.1 | `v1.0.0-rc.1` | `ecc18fae` | 2026-08-09 20:06 |
| 1.0.0-rc.2 | `v1.0.0-rc.2` | `66ade544` | 2026-08-24 07:30 |

Both were published as GitHub **pre-releases** carrying `XE-Local-AI-Engine-win-Portable.zip`,
`XE-Local-AI-Engine.AppImage`, both Velopack `.nupkg` feeds, and the detached `CHECKSUMS.sha256`,
`RELEASE-MANIFEST.json` and `RELEASE.spdx.json` evidence.

[Unreleased]: https://github.com/w0rldx/XE-Local-AI-Engine.Source/compare/v1.0.0-rc.2...develop
[1.0.0-rc.2]: https://github.com/w0rldx/XE-Local-AI-Engine.Source/compare/v1.0.0-rc.1...v1.0.0-rc.2
[1.0.0-rc.1]: https://github.com/w0rldx/XE-Local-AI-Engine.Source/compare/v0.1.0-rc.5.1...v1.0.0-rc.1
[0.1.0-rc.5.1]: https://github.com/w0rldx/XE-Local-AI-Engine.Source/compare/v0.1.0-rc.5.0...v0.1.0-rc.5.1
[0.1.0-rc.5.0]: https://github.com/w0rldx/XE-Local-AI-Engine.Source/compare/v0.1.0-rc.4.1...v0.1.0-rc.5.0
[0.1.0-rc.4.1]: https://github.com/w0rldx/XE-Local-AI-Engine.Source/compare/v0.1.0-rc.4.0...v0.1.0-rc.4.1
[0.1.0-rc.4.0]: https://github.com/w0rldx/XE-Local-AI-Engine.Source/compare/v0.1.0-rc.3.0...v0.1.0-rc.4.0
[0.1.0-rc.3.0]: https://github.com/w0rldx/XE-Local-AI-Engine.Source/compare/v0.1.0-rc.2.0...v0.1.0-rc.3.0
[0.1.0-rc.2.0]: https://github.com/w0rldx/XE-Local-AI-Engine.Source/compare/v0.1.0-rc.1.2...v0.1.0-rc.2.0
[0.1.0-rc.1.2]: https://github.com/w0rldx/XE-Local-AI-Engine.Source/compare/v0.1.0-rc.1.1...v0.1.0-rc.1.2
[0.1.0-rc.1.1]: https://github.com/w0rldx/XE-Local-AI-Engine.Source/compare/v0.1.0-rc.1.0...v0.1.0-rc.1.1
[0.1.0-rc.1.0]: https://github.com/w0rldx/XE-Local-AI-Engine.Source/releases/tag/v0.1.0-rc.1.0
