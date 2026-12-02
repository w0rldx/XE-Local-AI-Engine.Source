#!/usr/bin/env python3
"""Write VllmSupportSnapshot.json: what the installed vLLM runtime registers, for the engine's pre-download check.

The engine refuses an operator-added Hugging Face repo before any weight byte is fetched when vLLM would not run it.
It cannot import vLLM to ask (19 GB runtime, torch import, no CI), so this script records the answer once from the
installed locked runtime and the result is committed. A test binds the snapshot to the `vllm` and `transformers`
versions in tools/vllm/uv.lock: bumping either is red until this is re-run.

Usage (with the managed runtime's interpreter, never a dev venv):
  <runtime venv>/bin/python -I scripts/vllm/generate-vllm-support-snapshot.py \
      --out XE-Local-AI-Engine.Client.Application/Services/Vllm/Catalog/VllmSupportSnapshot.json

Flags:
  --out PATH    Where to write the snapshot (required).
  --lock PATH   The uv lockfile the imported versions must match (default: tools/vllm/uv.lock of this checkout).

Output (sorted keys, sorted lists, two-space indent, trailing newline; a re-run without a version change is
byte-identical): vllmVersion, transformersVersion; architectures {name: text-generation | multimodal | other} from
ModelRegistry.get_supported_archs(); modelTypes (transformers CONFIG_MAPPING_NAMES keys plus vLLM's own config
registry); toolParsers and reasoningParsers (every name registered with the two parser managers). Fixed imports, no
network, no model load.

Exit codes: 0 written; 1 failure (unreadable lock, a version missing from it); 2 usage error, wrong interpreter
(vllm or transformers not importable) or the imported versions differ from the lock. Nothing is written unless 0.
"""

from __future__ import annotations

import argparse
import importlib
import json
import sys
import tomllib
from pathlib import Path

DEFAULT_LOCK = Path(__file__).resolve().parents[2] / "tools" / "vllm" / "uv.lock"
PINNED = ("transformers", "vllm")


class SnapshotError(Exception):
    def __init__(self, code: int, message: str) -> None:
        super().__init__(message)
        self.code = code


def lock_versions(lock: Path) -> dict[str, str]:
    """The locked version of each PINNED package; a package listed twice with different versions is a failure."""
    try:
        packages = tomllib.loads(lock.read_text(encoding="utf-8")).get("package", [])
    except (OSError, tomllib.TOMLDecodeError) as error:
        raise SnapshotError(1, f"cannot read {lock}: {error}") from error
    found: dict[str, set[str]] = {}
    for package in packages:
        if package.get("name") in PINNED:
            found.setdefault(package["name"], set()).add(package["version"])
    versions: dict[str, str] = {}
    for name in PINNED:
        listed = found.get(name, set())
        if len(listed) != 1:
            raise SnapshotError(1, f"{lock} must list exactly one {name} version, found {sorted(listed) or 'none'}")
        versions[name] = listed.pop()
    return versions


def collect() -> dict[str, object]:
    try:
        vllm = importlib.import_module("vllm")
        transformers = importlib.import_module("transformers")
        registry = importlib.import_module("vllm.model_executor.models.registry")
        config_auto = importlib.import_module("transformers.models.auto.configuration_auto")
        vllm_config = importlib.import_module("vllm.transformers_utils.config")
        tool_parsers = importlib.import_module("vllm.tool_parsers")
        reasoning = importlib.import_module("vllm.reasoning")
    except ImportError as error:
        raise SnapshotError(2, f"{error}; run this with the managed vLLM runtime's interpreter") from error

    text_generation = registry._TEXT_GENERATION_MODELS
    multimodal = registry._MULTIMODAL_MODELS

    def kind(name: str) -> str:
        if name in text_generation:
            return "text-generation"
        return "multimodal" if name in multimodal else "other"

    return {
        "architectures": {name: kind(name) for name in sorted(vllm.ModelRegistry.get_supported_archs())},
        "modelTypes": sorted(set(config_auto.CONFIG_MAPPING_NAMES) | set(vllm_config._CONFIG_REGISTRY.keys())),
        "reasoningParsers": sorted(set(reasoning.ReasoningParserManager.list_registered())),
        "toolParsers": sorted(set(tool_parsers.ToolParserManager.list_registered())),
        "transformersVersion": transformers.__version__,
        "vllmVersion": vllm.__version__,
    }


def render(snapshot: dict[str, object]) -> str:
    return json.dumps(snapshot, indent=2, sort_keys=True) + "\n"


def run(out: Path, lock: Path) -> None:
    locked = lock_versions(lock)
    snapshot = collect()
    imported = {"transformers": snapshot["transformersVersion"], "vllm": snapshot["vllmVersion"]}
    if imported != locked:
        raise SnapshotError(2, f"imported versions {imported} differ from {lock} {locked}; use the runtime it locks")
    out.write_bytes(render(snapshot).encode("utf-8"))


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(prog="generate-vllm-support-snapshot", description=__doc__.splitlines()[0])
    parser.add_argument("--out", type=Path, required=True)
    parser.add_argument("--lock", type=Path, default=DEFAULT_LOCK)
    args = parser.parse_args(argv)
    try:
        run(args.out, args.lock)
    except SnapshotError as error:
        print(f"generate-vllm-support-snapshot: {error}", file=sys.stderr)
        return error.code
    print(f"generate-vllm-support-snapshot: wrote {args.out}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
