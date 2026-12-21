# ADR 0026: The operator adds Hugging Face safetensors models to the managed vLLM runtime behind a pre-download check, and each is offered only after the per-node load test

- **Status:** Proposed — operator decisions of 2026-11-28: operator-added repos by search or pasted id with the commit
  pinned at add; formats and GPUs widened to what vLLM runs on the node's GPU, with FP8 from compute capability 8.9
  (Ada) up; a soft publisher badge as for GGUF; parsers picked by family with an operator override; never
  `trust_remote_code`; text generation only; and downgrading to a build from before this record unsupported. GPUs
  below Blackwell are covered by unit tests with simulated GPUs and the per-node load test; a real run on an Ada or
  Ampere node is required before the next tester release candidate.
- **Date:** 2026-11-28
- **Scope:** How an operator-added model is found, checked, pinned, sized, persisted, downloaded, owned and removed.
  The runtime, transport, supervision, GPU tenancy and load test of [ADR 0025](0025-managed-vllm-runtime.md) are
  reused unchanged; the two catalog entries keep working as they did.
- **Authority:** The operator decisions above. Searching, inspecting, adding, editing, downloading, verifying and
  deleting are the operator's acts; the node fetches nothing on its own.
- **Amends:** [ADR 0025](0025-managed-vllm-runtime.md) §3, §4, Consequences and Non-goals, through its
  [dated amendment section](0025-managed-vllm-runtime.md#amendment-2026-11-28-operator-added-models-adr-0026).
- **Amended:** 2026-11-30 (Proposed, with [ADR 0027](0027-unified-model-runtimes.md)) — §8 ids and ownership: models
  are `rt:vllm/<id>`, and nothing is projected, so ownership by the id pattern no longer protects map rows or
  allow-list entries. See [the amendment](#amendment-2026-11-30-runtime-routing-ids-adr-0027).

## Context

ADR 0025 shipped two pinned NVFP4 catalog entries and left operator-entered repositories as a later decision: a
free-form repo needs its own answer to remote code, pickles, unknown parsers, unknown footprints and formats other than
NVFP4. Most safetensors repos an operator wants are plain BF16 or a common quantization (FP8, AWQ, GPTQ,
compressed-tensors), on GPUs older than Blackwell.

Three facts of vLLM 0.34.0 shape the design (read from the installed locked runtime on 2026-11-29):

- `ModelRegistry.get_supported_archs()` answers from static tables, and its text-generation and multimodal tables do
  not overlap. Both catalog architectures (`Qwen3_5ForConditionalGeneration`, `Gemma4ForConditionalGeneration`) are in
  the multimodal table only.
- At startup the engine checks that **one** sequence at `--max-model-len` fits its KV memory; `--max-num-seqs` does not
  enter that check. The node always passes `--max-model-len`, so the check is hard.
- With no sampling in the request, the server applies the repo's `generation_config.json` defaults. A repo
  `max_new_tokens` therefore becomes a server-wide `max_tokens` cap.

## Decision

### 1. A committed support snapshot answers "does vLLM run this", bound to two versions

`VllmSupportSnapshot.json` (`Client.Application/Services/Vllm/Catalog/`, embedded) records what the locked runtime registers:
the vLLM and transformers versions, every architecture with its kind (`text-generation`, `multimodal`, `other`), the
model types transformers and vLLM know, and the registered tool and reasoning parser names.
`scripts/vllm/generate-vllm-support-snapshot.py` writes it under the runtime's own interpreter, with fixed imports, no
network and sorted output, so a re-run without a version change is byte-identical. `VllmSupportSnapshot` reads it.

`VllmSupportSnapshotTests` fails when the `vllm` or `transformers` version in `tools/vllm/uv.lock` differs from the
snapshot's, when an enum parser the engine can emit is not registered, or when a family-table architecture is not
`text-generation`. A transitive lockfile bump stays green; a vLLM or transformers bump is red until the snapshot is
regenerated, which that bump's live round already requires.

Only `text-generation` architectures are accepted. A multimodal one is refused "Multimodal models are not supported
yet", so custom fine-tunes of the two catalog families are refused in this record.

Rejected alternatives:

- **A runtime query at inspect time.** It needs the 19 GB runtime installed, imports torch on every inspect, runs code
  from the environment on an operator request, and cannot run in CI.
- **Binding to the whole lockfile hash.** Every Dependabot bump of a transitive package would turn the binding red
  for a change that cannot alter the registry.
- **The Transformers-backend fallback** (`model_impl=auto`). The snapshot cannot see it, and it is the path least
  covered by vLLM's own kernels; architectures of kind `other` are refused.

### 2. A pre-check pins the commit and builds the hashed manifest before any weight byte

`VllmCustomModelInspector.InspectAsync(repoId, revision?, ct)` returns a `VllmCustomModelReport`. It reads metadata
and the small root files only, never writes under the models root, and stops at the first refusal, so a refused report
carries exactly one refusal code and its user-safe message. In order:

1. **Repo and pin.** The repo grammar (`VllmCustomModelDefinition.IsValidRepo`: Hugging Face `org/name`, each segment
   at most 96 characters, no `--`, which would let `a--b/c` and `a/b--c` flatten to one directory). With no revision,
   the default branch is resolved past the Hub metadata cache to its 40-hex commit
   (`ISafetensorsRepoDiscovery.ResolveDefaultBranchAsync`); a given revision must already be 40-hex. The repo at that
   commit must answer with its own canonical id, at that commit, and explicitly `private: false`. A catalog repo is
   refused "this model is in the catalog; use its row".
2. **File list.** More than 10,000 files; root `configuration_*.py`, `modeling_*.py`, `tokenization_*.py` or
   `processing_*.py` (remote code); root pickles (`.bin`, `.pt`, `.pth`, `.pkl`, `.ckpt`); safetensors or pickle weights
   in any subfolder, even beside usable root weights.
3. **Gated repos.** Without a stored token, refused with the instruction to add one and accept the license. With one,
   it is sent only on the first request of a read and only to an `https` `huggingface.co` origin; a redirect target
   never sees it, and a 401 or 403 refuses "your token has no access yet". Public reads are anonymous.
4. **Manifest.** `IBaseCheckpointStore.ResolveAsync(repo, sha, includeServingFiles: true)`, the classifier catalog
   downloads already use, so inspect and download cannot disagree on the file set.
5. **Every non-weight file is read and hashed**, in memory, one at a time, through
   `ISafetensorsRepoDiscovery.ReadFileAsync`: the declared size is checked against its cap before the request, the
   read stops at the declared size and refuses an overrun or a short body, and a Hub-published SHA-256 must match.
   Caps (`VllmCustomModelInspector`): 4 MiB for the parsed configs (`config.json`, `tokenizer_config.json`,
   `hf_quant_config.json`, `chat_template.json`), 1 MiB for `chat_template.jinja`, 8 MiB for
   `model.safetensors.index.json`, 64 MiB for any other file, 256 MiB of non-weight bytes in all. Every other JSON
   file, up to its size cap, is refused if it declares `auto_map` at any depth, and the download refuses the same in
   every staged JSON.
6. **Config refusals** (`VllmModelConfigReader`): `auto_map` at any depth of any parsed config; a `model_type` or
   architecture the snapshot does not list, not exactly one architecture, or one that is not `text-generation`; multi-head
   latent attention (`kv_lora_rank`); layer types the estimate cannot size; no tokenizer (`tokenizer.json`,
   `tokenizer.model`, or `vocab.json` with `merges.txt`); no well-formed chat template (§7). Numbers are range-checked,
   kept non-template strings are length-limited and JSON nests at most 64 levels.
7. **Quantization** against the table of §4, then the node's GPU: a GPU below the row's minimum is refused with both
   capabilities named.
8. **Weights.** With an index, exactly its distinct `weight_map` values, each a root `*.safetensors` manifest file with
   a size and a published SHA-256; without one, every root safetensors file under the same rule. Any other root
   safetensors file is dropped from the manifest.
9. **Estimate and defaults** (§5), refused at the hard floor; **parsers and capabilities** (§6).
10. **Publisher and license.** `GgufPublisherTrust.IsTrustedPublisher`, computed on every inspect and never stored; its
    list gains the safetensors publishers `RedHatAI`, `nvidia`, `neuralmagic` and `ibm-granite`. An unknown publisher
    is a warning that needs an extra confirmation. A license outside `apache-2.0`, `mit`, `bsd-2-clause`,
    `bsd-3-clause`, `cc-by-4.0` and `cc0-1.0`, or none, is a review warning with the repo link built from the
    validated id. Every report also carries the untrusted-content warning (§8).

The **manifest digest** (`VllmCustomModelDefinition.ComputeManifestDigest`) is SHA-256 over the ordinally sorted
`name:size:sha256` lines. The report carries the definition with the manifest, its digest and the exact byte count.

### 3. Add is bound to one repo, one commit and one manifest, and every byte is bounded

- **Add binding.** Add carries the repo, the 40-hex commit, the manifest digest and byte count the operator confirmed,
  the publisher confirmation and optional overrides. `VllmCustomModelFacade.AddAsync` inspects again **at that commit**
  (no branch resolve, every non-weight file read and hashed again) and refuses, in this order, when a refusal remains,
  when the digest differs, when the byte count differs, and when the publisher is not on the trusted list and the
  confirmation is absent; a trusted publisher needs none. Only then does `VllmModelStore.AddCustomAsync` (§8) take the
  definition and the overrides. The stored definition holds that manifest; retries and resumes download from it and
  never resolve the repo again.
- **Two refusal reasons.** The endpoints answer a refusal as the typed `409` `VllmBlockedResponse`. The facade's own
  checks above, and a `PATCH vllm/models/{id}` on a catalog id, are `refused`; the store's refusals (already added, in
  the catalog, an id collision, overrides that break a limit or do not fit, an `Invalid` row) are `failed`, beside the
  store's `unsupported`, `busy` and `disk`. The card shows the message either way.
- **Small files first.** A download fetches and hash-checks the non-weight files before any weight request, so the
  staged configs and template are byte-identical to the inspected ones; `VllmModelArtifacts.RefuseRemoteCodeAsync`
  still runs on them, and every file is hashed against the manifest after transfer.
- **Byte bounds.** Weights are bounded by the hard floor (§5); non-weight files by the caps of §2; every file by its
  declared size, which `HfDownloadClient` enforces before each write (`HfDeclaredSize`: an announced total above it is
  refused before the body, a chunk that would pass it is refused, an over-long resume part is discarded). A custom
  manifest requires a positive size for every file, so every file is bounded. Hub JSON is read headers-first and
  capped at 32 MiB (`HfHubClient.MaxJsonBytes`). The free-disk check adds the downloader's disk margin when bytes
  remain.

Rejected alternative: **a fixed absolute size cap.** It would refuse a large model that fits a large card and admit a
small card's overflow; the hard floor ties the bound to the GPU that has to load it.

### 4. GPU scope: an 8.0 runtime floor and an explicit quantization table

The prerequisite probe refuses a GPU below compute capability 8.0 (ADR 0025 amendment). Above it,
`VllmQuantizationSupport.Classify` decides from `config.json` `quantization_config`, `hf_quant_config.json` and the
dtype; a `quantization_config` and an `hf_quant_config.json` that disagree are refused, and **every combination not
listed is refused**:

| Row (`VllmQuantizationRow`) | Required fields | Min compute capability | Serve switch |
| --- | --- | --- | --- |
| `Bf16`, `Fp16` | no quantization; dtype `bfloat16` or `float16` | 8.0 | — |
| `Fp8PerTensor` | `quant_method: fp8`, no `weight_block_size`, activations `dynamic` or `static` | 8.9 | — |
| `Fp8BlockWise` | `quant_method: fp8`, `weight_block_size [128, 128]`, activations `dynamic` | 8.9 | — |
| `ModelOptFp8` | ModelOpt `quant_algo: FP8` | 8.9 | — |
| `ModelOptNvfp4` | ModelOpt `quant_algo: NVFP4` | 10.0 | `DisableFlashInferAutotune` |
| `Awq` | `quant_method: awq`, `bits: 4`, version `gemm` or absent | 8.0 | — |
| `Gptq` | `quant_method: gptq`, `bits` 4 or 8, `sym: true` | 8.0 | — |
| `CompressedTensorsW4A16`, `CompressedTensorsW8A16` | `pack-quantized`, int weights of 4 or 8 bits by group or channel, no input activations | 8.0 | — |
| `CompressedTensorsFp8` | `float-quantized` or `naive-quantized`, 8-bit float weights and input activations | 8.9 | — |
| `CompressedTensorsNvfp4` | `nvfp4-pack-quantized`, 4-bit float weights in groups of 16 and 4-bit float input activations | 10.0 | `DisableFlashInferAutotune` |

Compressed-tensors groups must all fall into one row and carry no `sparsity_config`. A `kv_cache_scheme` is allowed
only absent or as 8-bit float, which halves the KV element size in the estimate. float32 or dtype-less unquantized
checkpoints, `mxfp4`, bitsandbytes, GGUF, W4A8, int8 W8A8, sparse and mixed-group configs are refused. vLLM 0.34.0
accepts a float32 checkpoint and downcasts it; the engine refuses it because the estimate sizes weights from file
bytes, which would be twice the served bytes.

FP8 starts at 8.9 by operator decision. vLLM 0.34.0 also runs FP8 as weight-only Marlin from 7.5, with scheme limits a
Blackwell node cannot test; Ampere keeps BF16, FP16, AWQ, GPTQ and the compressed-tensors W4A16 and W8A16 rows. The
table is a gate, not a speed promise: the load test decides.

### 5. A calibrated estimate, a hard floor, auto-fit defaults and server-checked overrides

`VllmFootprintEstimator`:

- **Need (GiB)** = the manifest's weight bytes + `OverheadGiB` (1.0) + KV, rounded up to a tenth. It becomes the
  entry's `GpuMemoryGiB` and so `--gpu-memory-utilization`; an over-estimate would take VRAM from llama.cpp, so it is
  calibrated, not padded. The 1 GiB CUDA context stays the capacity service's, as for catalog entries.
- **KV per token** = `2 × layers × num_key_value_heads × head_dim × KV bytes`, with `head_dim` from the config or
  `hidden_size / num_attention_heads`. With `layer_types`, full-attention layers count the whole context, sliding
  layers at most `sliding_window` tokens, and linear-attention, Mamba and recurrent layers nothing (their state is
  fixed per sequence, a caveat of the screen).
- **Calibration.** `VllmFootprintEstimatorTests` builds synthetic configs from four text-only models measured live on
  vLLM 0.34.0 and asserts each estimate at or above its measured need and within +15 % of it; both catalog models'
  public shapes stay within 15 % of their measured 13.4 and 21.6 GiB. `OverheadGiB` is the smallest tenth that keeps
  every text-only row at or above its measurement (multimodal models need more for vision activations).
- **Hard floor.** Weights + overhead + KV of one sequence at 512 tokens must fit the card's 0.95 share
  (`VllmGpuMemoryUtilization.Maximum`), the corner no override can go below; otherwise the inspect refuses with the
  need and the card's maximum.
- **Auto-fit.** The context starts at the native maximum (the smallest of the config's position limits) capped at
  16384; four, two and one sequences are tried at it, then the context halves at one sequence down to 512.
- **Overrides**, checked server-side at add and edit (`VllmModelStore.CustomOverrides`): context 512 to the native
  maximum, 1 to 64 sequences, an explicit GPU share between weights + overhead and the card's maximum. Without an
  explicit share the estimate at the submitted settings must fit; an explicit share below the estimate is accepted with
  the warning "the load test decides". The definition records whether the share is explicit
  (`VllmCustomModelDefinition.GpuMemoryExplicit`, absent in an older record and then false): the edit form pre-fills only
  an explicit share, so an estimated one is estimated again at the edited settings. The schema stays 2: an older build that
  drops the member only makes the next edit estimate the share again.
- **Host memory** is a constant 8 GiB (`VllmFootprintEstimator.HostRamGiB`): both catalog models were measured within
  it.

### 6. Parsers and capabilities by family, kept only where the template carries the format

`VllmModelFamilies` maps `architectures[0]`, then `model_type`:

| Family | Tool parser (template marker) | Reasoning parser (template marker) |
| --- | --- | --- |
| `Qwen2ForCausalLM` | `hermes` (`<tool_call>`) | none |
| `Qwen3ForCausalLM`, `Qwen3MoeForCausalLM` | `hermes` (`<tool_call>`) | `qwen3` (`<think>`) |
| `LlamaForCausalLM` | `llama3_json` (`<\|start_header_id\|>`) | none |
| anything else | none | none |

A parser applies only when its marker is in the template, so a Llama 2 or ChatML fine-tune under `LlamaForCausalLM`
starts chat-only instead of failing Verify. Tools also need the template to read `tools`. Reasoning, the thinking
switch and the budget candidacy are claimed together and only when the template reads `enable_thinking`, because the
load test's switch step already requires parsed reasoning with the switch on and none with it off. Vision is never
claimed. `VllmToolParser` gains `Hermes` and `Llama3Json` for these rows; the reasoning parsers are unchanged. The
operator may override parsers and capabilities within the same rules (tools need a tool parser, reasoning needs a
reasoning parser and the switch). Each effective value is a definition field, so it enters the verification key and an
edit re-verifies.

### 7. The repo's own chat template, validated, with no override

Accepted: `tokenizer_config.json` `chat_template` as a non-empty string or a list of named templates containing
`default`; a non-empty UTF-8 `chat_template.jinja`; a `chat_template.json` with a non-empty `chat_template`. Markers
are searched in the full template text. A repo without one is refused. vLLM resolves the template itself, and no
override flag is emitted.

### 8. Persistence, ids, ownership and lifecycle

- **The definition lives on the record.** `VllmModelRecord.Custom` holds a `VllmCustomModelDefinition`: repo, commit,
  license seen, manifest and digest, architecture, model type, quantization row, minimum capability, native context,
  KV shape, the effective launch settings, parsers, capabilities and switches. Enum-valued fields are stored as
  member names, so an unknown name never fails the whole document. `ToEntry` builds the entry the store, launch and
  load test serve, with no engine sampling, so the server applies the repo's own generation defaults.
- **Records schema 2.** `VllmModelRecordsDocument.CurrentSchemaVersion` is 2 and is always written; schema 1 is still
  read (`VllmModelRecordsFile.ReadOrNullAsync`). Two failure classes:
  - **Structural, the whole file unreadable** (nothing offered, nothing deleted): a definition in a schema-1 file; a
    custom-pattern id without a definition, or a definition on another id; record and definition id, repo or commit
    differing, or the id not derived from the repo; an invalid repo, a non-40-hex commit, a manifest name that is not a
    safe root-level name or appears twice; a custom record without an owner token; two records with the same model
    directory in any letter case (`VllmCustomModelDefinition.ValidateStructure`, `VllmModelRecordsFile`).
  - **Row-level, state `Invalid`**: sizes, hashes, digest, facts, limits, parser, capability or switch names this build
    does not accept (`VllmCustomModelDefinition.ValidateRow`), and a repo this build's catalog serves, since a later
    catalog may adopt an added repo (the store's `InvalidRowsOf`; a catalog row naming the same directory does not
    download until the added one is deleted). The row is listed with its reason, never offered or
    launched, cannot be edited, and deletes like any row.
- **Ids.** `custom-<slug>-<8 hex>` (`VllmCustomModelDefinition.DeriveId`): the slug is the lowercased repo name with
  every run of other characters turned into one `-`, cut to 40; the hex is the head of SHA-256 over the lowercased
  repo id. The pattern `^custom-[a-z0-9]+(?:-[a-z0-9]+)*-[0-9a-f]{8}$`, at most 56 characters
  (`VllmCustomModelDefinition.IdPattern`), fits the served-model-name grammar. Ids are derived server-side, one
  definition per repo; an id already held by another repo (a 32-bit collision on one node) is refused at add.
- **Ownership is the exact pattern.** `IManagedExternalRegistrations.OwnsWireId(string)` is true for a catalog id or an
  exact `IdPattern` match, recorded or not, so a custom model's map row, allow-list entry and default survive an
  unreadable records file like a catalog model's. `custom-demo` is not owned. A stored connection that holds the
  reserved `xe-vllm` id still keeps the operator's rows (ADR 0025 §1).
- **Add** (`VllmModelStore.AddCustomAsync`) validates again, checks the overrides against this GPU, and takes the model
  lock with the candidate's own entry (the cross-process lock at its repo/commit path, since no record names it yet);
  under it the records must be readable, the id free and the repo neither recorded nor in the catalog. The first
  `Downloading` record carries the definition.
- **Edit** (`VllmModelStore.UpdateCustomOverridesAsync`) runs under the model lock and is refused while a transfer
  runs, while deleting, while a turn holds the server, and for an `Invalid` row. A change stops the idle server and
  writes the new definition with the verification cleared in one record write, so changing a setting and changing it
  back never revives the old pass; an unchanged edit keeps it.
- **Remove** is ADR 0025's delete; dropping the record drops the definition in the same write.
- **Recovery.** A `Downloading` record whose published tree carries its owner marker (a crash between publish and the
  `Downloaded` write) is kept, and the next download hashes that tree against the manifest and records it without a
  transfer, catalog models included; a mismatch refuses and changes nothing. A custom `Downloading` record facing a
  tree that is not this node's is kept with that failure instead of being dropped, so its definition is not lost.

Rejected alternatives:

- **A sibling definitions file.** It needs its own write ordering against the records, two orphan kinds and recovery
  for each; on the record, the definition lives exactly as long as the record, `Deleting` included.
- **Writing schema 1 while no custom model exists.** An older reader drops unknown members and rewrites the file on its
  next action, which would erase definitions; it only narrows when that happens. Downgrade stays unsupported (§9).
- **Opaque ids** (a hash only). The picker, allow-lists, defaults and external apps show the id; a readable slug costs
  nothing once ownership is the exact pattern.
- **A prefix as ownership** (`custom-`). It would claim ids the node never minted.

### 9. Downgrade below this record is unsupported

An older build reads a schema-2 records file as unreadable, and its reconciler owns only the two catalog ids, so it can
prune a custom model's map row, allow-list entry and node default. This build already owns the exact custom pattern,
so later builds do not repeat it. Going back to an older build is unsupported, and the release notes say so.

## Consequences

- **Coverage follows the operator, not the catalog.** Any public text-generation safetensors repo that passes the
  check can be added on Ampere or newer; the catalog stays the reviewed, pre-measured set.
- **A failed first verify can be the price of the estimate.** Hybrid or unusual layouts may need a context, sequence or
  share override; KV-cache start failures are classified as insufficient GPU memory.
- **Formats below Blackwell are gated by tests, not yet by hardware.** The table is conservative and the load test
  fails closed; a gate may be stricter than vLLM until a real Ada or Ampere run.
- **A vLLM or transformers bump needs a snapshot regeneration** (`tools/vllm/README.md`), on top of the live round ADR
  0025 requires.
- **A repo's generation defaults apply.** No sampling travels for a custom model, so the server uses the repo's
  `generation_config.json`, including a `max_new_tokens` that caps every answer.
- **Untrusted content runs in the serving process.** Any publisher's chat template (Jinja), tokenizer files and
  safetensors headers are parsed and rendered by vLLM, in a server that is configured offline, not OS-enforced. A
  poisoned template can steer what the model reads and which tools it calls on a model that holds engine tools.
  Mitigations: the warning every report carries, the publisher badge and its confirmation, tools only where family and
  template agree, and the engine's tool-approval rules. A trusted-looking repo can still carry a hostile template.
- **A lost custom record leaves routing.** A pattern id whose record was removed by hand is never pruned
  automatically: an allow-list entry that is never offered, and a turn on it fails `ModelUnavailable`.
- **Host memory is a constant.** Custom models above about 20 GB of weights are untested against the 8 GiB booking.

## Non-goals

`trust_remote_code` and the Transformers-backend fallback; multimodal architectures (vision, audio, speech), which a
later record adds with its own live evidence; multi-head latent attention; pickle-shipping repos and weights in
subfolders; float32 or dtype-less checkpoints; `mxfp4`, bitsandbytes and GGUF through vLLM; parsers without a family
row or live evidence; free-form flags, a chat-template override, `--tokenizer-mode`, `--dtype`, CPU offload and LoRA;
in-place update to a newer commit (delete and add again); private repos and non-Hugging-Face sources; showing the
repo's generation defaults; a per-node limit on custom models; downgrade below this record.

## Relationship to other records

- **ADR 0025.** Amended (2026-11-28): operator-added models join the catalog in §4, the runtime floor of 8.0 joins §3,
  and its Non-goals and Consequences no longer exclude them. Transport, supervision, GPU tenancy, the load test and the
  verification key are unchanged.
- **ADR 0016.** Unchanged: the snapshot generator runs under the existing `vllm` profile's interpreter, and no agent
  tool runs it.
- **ADR 0027.** Amends §8 as below: model ids are routing ids `rt:vllm/<id>`.

## Amendment 2026-11-30: runtime routing ids (ADR 0027)

**Status:** Proposed, with [ADR 0027](0027-unified-model-runtimes.md).

ADR 0027 serves vLLM models through the engine runtime provider instead of a projected external connection. This
amendment changes §8 accordingly.

- **Ids.** A model's record id (a catalog id, or `custom-<slug>-<8 hex>` derived by `VllmCustomModelDefinition.DeriveId`)
  is its artifact key; outside the runtime it is the routing id `rt:vllm/<record id>`. The record id stays the
  served-model-name on the wire. `ext:xe-vllm/<id>` is a stale reference, refused with the suggestion `rt:vllm/<id>`.
- **Ownership by the id pattern no longer protects routing rows.** Nothing projects a managed model, so there are no
  managed map rows to keep. The tool allow-list holds `rt:vllm/` entries synced as a whole set from the offered listing,
  and a delete clears a node default or keep-warm pick equal to the model's routing id. `IdPattern` still bounds what
  the store derives and accepts.
- **Add.** The add runs from the inspect step of the one Models search (ADR 0027 §11): it shows the pre-check report and
  one variant at its download size, and sends no launch overrides, so a model starts at the settings the pre-check
  derived. The add still carries the commit, manifest digest, exact byte count and the unverified-publisher
  confirmation, and the node re-inspects before any weight byte moves.
- **Edit.** A custom model's settings are the vLLM typed launch options (ADR 0027 §10) over the same locked override
  path: a change clears the verification in the same record write, as before; catalog models are read-only.
- **Consequence "A lost custom record leaves routing"** now reads: an `rt:vllm/` id whose record was removed by hand is
  not offered; an allow-list entry for it is removed by the next sync, and a send naming it is refused.

The pre-download check, records schema 2, the per-row `Invalid` state and §9 (downgrade unsupported) stand.

## Amendment 2026-12-20. Inspect and verify against the selected environment

Use the embedded support snapshot for the bundled environment. For a signed profile, use its authenticated
snapshot and check its vLLM and transformers versions against the exact wheel set. Keep the existing architecture,
parser, quantization and remote-code restrictions. Both inspection and confirmation use the selected profile.
Repeat the inspection if the execution identity changes before confirmation.

A model can stay on disk while the selected environment cannot serve it. Report the reason, preserve its files
and settings, and withhold the offer until the selected setup passes verification. Bind a successful proof to
the runtime, support data, GPU and driver as well as the existing artifact and launch inputs. A transient probe
failure hides the offer while preserving the previous proof. [ADR 0025](0025-managed-vllm-runtime.md) describes
selection and recovery.
