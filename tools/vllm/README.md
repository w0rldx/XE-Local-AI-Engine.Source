# Managed vLLM runtime

The pinned Python runtime the managed vLLM server runs in (ADR 0025; the ADR 0016 amendment allows this second torch
stack as its own feature environment). The pins and the reasons behind them live in the header of `pyproject.toml`.
Never `uv sync` in this folder: the engine syncs a staged copy of these two files into its own runtime directory.

## What the lock holds

vllm 0.34.0 with torch 2.14.0, torchvision 0.29.0 and torchaudio 2.11.0 from the PyTorch cu130 index, and FlashInfer
0.7.3 with its precompiled kernels (`flashinfer-cubin`, and `flashinfer-jit-cache` with one provider wheel per GPU
architecture family) from FlashInfer's own indexes. The kernels are part of the lock, so the runtime never runs
`vllm download-kernels` and FlashInfer never downloads a cubin at run time. Linux x86_64 only; the installed environment
is about 19 GB.

## Bumping vllm

Read the new vllm's `Requires-Dist` for torch, torchvision, torchaudio and flashinfer-python. Move every pin in
`pyproject.toml` together, including the FlashInfer kernel wheels and the `[[tool.uv.dependency-metadata]]` block
(re-copy it from the x86_64 `flashinfer-jit-cache` wheel's own metadata). Then `uv lock` with the engine's pinned uv
(`ManagedPythonPins.UvVersion`), and run the per-model load test on a GPU node before merging. A changed lockfile flags
every installed runtime `UpdateRequired`.

## Regenerating the support snapshot

The pre-download check of operator-added models (ADR 0026) reads
`XE-Local-AI-Engine.Client.Application/Services/Vllm/Catalog/VllmSupportSnapshot.json`: the architectures, model types and
parser names the locked vLLM and transformers register. `VllmSupportSnapshotTests` binds it to the `vllm` and
`transformers` versions in `uv.lock`, so a bump of either is red until the snapshot is regenerated; a bump of any
other package leaves it alone. After installing the bumped runtime through the engine, run the generator with that
runtime's own interpreter (never a dev venv) and commit the result:

```bash
<runtime venv>/bin/python -I scripts/vllm/generate-vllm-support-snapshot.py \
    --out XE-Local-AI-Engine.Client.Application/Services/Vllm/Catalog/VllmSupportSnapshot.json
```

The runtime venv is `venv/` under the machine-global `vllm-runtime/` directory. The script's header documents its
flags and exit codes; it refuses (exit 2) when the imported versions differ from `uv.lock`. A re-run without a version
change is byte-identical. Review the diff: an architecture that left the text-generation kind, or a parser name that
disappeared, refuses models that passed before.
