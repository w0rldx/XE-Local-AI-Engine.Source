# Training runtime

The pinned Python runtime for fine-tuning and GGUF conversion. The pins and the reasons behind them live in the header of
`pyproject.toml`; the runtime's behaviour is in `docs/wiki/18-training.md`. Never `uv sync` in this folder.

## Re-check schedule

The pins (torch 2.13.0 on cu129, torchvision 0.28.0, unsloth 2026.11.12, transformers 5.17.0, bitsandbytes 0.50.2,
Python 3.14) move together. unsloth core caps `transformers<=5.17.0`, `torch<2.15.0` and `datasets<5.0.0`; unsloth_zoo
2026.11.12 alone would allow `transformers<=5.18.0`, `torch<2.16.0` and `datasets<=5.2.0`, so core is the binding cap,
and the cu129 index ships no torch newer than 2.13, so the held-back dependency alerts listed in `pyproject.toml` cannot
be taken until unsloth moves. Python 3.15 is blocked by unsloth_zoo's `requires-python <3.15`. Re-check on every unsloth
release: read its and unsloth_zoo's `requires_dist` on PyPI, then follow the bump recipe at the end of the
`pyproject.toml` header.
