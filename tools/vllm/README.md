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
