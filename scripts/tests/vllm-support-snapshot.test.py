#!/usr/bin/env python3
"""Contract tests for scripts/vllm/generate-vllm-support-snapshot.py.

The generator runs against a stub `vllm`/`transformers` module tree put on PYTHONPATH, never the real runtime: the
tests pin the output shape, the sorting, byte-identical re-runs and the exit codes. `unittest` so the release
contract runner can execute this file as `python3 <file>`.
"""

from __future__ import annotations

import importlib.util
import json
import os
import subprocess
import sys
import tempfile
import textwrap
import unittest
from pathlib import Path
from typing import Any

REPO_ROOT = Path(__file__).resolve().parents[2]
GENERATOR = REPO_ROOT / "scripts" / "vllm" / "generate-vllm-support-snapshot.py"
SPEC = importlib.util.spec_from_file_location("generate_vllm_support_snapshot", GENERATOR)
if SPEC is None or SPEC.loader is None:
    raise RuntimeError(f"could not load {GENERATOR}")
MODULE: Any = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(MODULE)

# Deliberately unsorted, with a duplicate model type across the two config registries.
STUB_FILES = {
    "vllm/__init__.py": """
        __version__ = "9.1.0"

        class _Registry:
            def get_supported_archs(self):
                return {"ZetaForCausalLM": 1, "AlphaVLForConditionalGeneration": 1, "BetaForEmbedding": 1}.keys()

        ModelRegistry = _Registry()
    """,
    "vllm/model_executor/__init__.py": "",
    "vllm/model_executor/models/__init__.py": "",
    "vllm/model_executor/models/registry.py": """
        _TEXT_GENERATION_MODELS = {"ZetaForCausalLM": ("zeta", "Zeta")}
        _MULTIMODAL_MODELS = {"AlphaVLForConditionalGeneration": ("alpha", "AlphaVL")}
    """,
    "vllm/transformers_utils/__init__.py": "",
    "vllm/transformers_utils/config.py": """
        class _Lazy(dict):
            pass

        _CONFIG_REGISTRY = _Lazy(zeta="ZetaConfig", alpha="AlphaConfig")
    """,
    "vllm/tool_parsers/__init__.py": """
        class ToolParserManager:
            @classmethod
            def list_registered(cls):
                return ["xml_b", "hermes", "xml_b"]
    """,
    "vllm/reasoning/__init__.py": """
        class ReasoningParserManager:
            @classmethod
            def list_registered(cls):
                return ["zz", "qwen3"]
    """,
    "transformers/__init__.py": '__version__ = "8.2.0"\n',
    "transformers/models/__init__.py": "",
    "transformers/models/auto/__init__.py": "",
    "transformers/models/auto/configuration_auto.py": """
        CONFIG_MAPPING_NAMES = {"llama": "LlamaConfig", "alpha": "AlphaConfig", "bert": "BertConfig"}
    """,
}

EXPECTED = {
    "architectures": {
        "AlphaVLForConditionalGeneration": "multimodal",
        "BetaForEmbedding": "other",
        "ZetaForCausalLM": "text-generation",
    },
    "modelTypes": ["alpha", "bert", "llama", "zeta"],
    "reasoningParsers": ["qwen3", "zz"],
    "toolParsers": ["hermes", "xml_b"],
    "transformersVersion": "8.2.0",
    "vllmVersion": "9.1.0",
}


def lock_text(vllm: str = "9.1.0", transformers: str = "8.2.0") -> str:
    return (
        "version = 1\n\n"
        f'[[package]]\nname = "transformers"\nversion = "{transformers}"\n\n'
        f'[[package]]\nname = "vllm"\nversion = "{vllm}"\n\n'
        '[[package]]\nname = "torch"\nversion = "1.0.0"\n'
    )


class VllmSupportSnapshotTests(unittest.TestCase):
    def setUp(self) -> None:
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name)
        self.stubs = self.root / "stubs"
        for relative, body in STUB_FILES.items():
            path = self.stubs / relative
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_text(textwrap.dedent(body), encoding="utf-8")
        self.lock = self.root / "uv.lock"
        self.lock.write_text(lock_text(), encoding="utf-8")
        self.out = self.root / "snapshot.json"

    def generate(self, stubs: Path | None = None) -> subprocess.CompletedProcess[str]:
        env = {key: value for key, value in os.environ.items() if not key.startswith("PYTHON")}
        env["PYTHONPATH"] = str(stubs or self.stubs)
        env["PYTHONSAFEPATH"] = "1"
        return subprocess.run(
            [sys.executable, str(GENERATOR), "--out", str(self.out), "--lock", str(self.lock)],
            env=env,
            capture_output=True,
            text=True,
            timeout=60,
            check=False,
        )

    def test_writes_sorted_snapshot_with_kinds_versions_and_deduplicated_names(self) -> None:
        result = self.generate()

        self.assertEqual(0, result.returncode, result.stderr)
        text = self.out.read_text(encoding="utf-8")
        self.assertEqual(EXPECTED, json.loads(text))
        self.assertEqual(json.dumps(EXPECTED, indent=2, sort_keys=True) + "\n", text)

    def test_rerun_is_byte_identical(self) -> None:
        self.assertEqual(0, self.generate().returncode)
        first = self.out.read_bytes()
        self.assertEqual(0, self.generate().returncode)

        self.assertEqual(first, self.out.read_bytes())

    def test_version_mismatch_with_lock_exits_2_and_writes_nothing(self) -> None:
        self.lock.write_text(lock_text(vllm="9.0.0"), encoding="utf-8")

        result = self.generate()

        self.assertEqual(2, result.returncode)
        self.assertIn("differ from", result.stderr)
        self.assertFalse(self.out.exists())

    def test_interpreter_without_vllm_exits_2(self) -> None:
        only_transformers = self.root / "no-vllm"
        for relative, body in STUB_FILES.items():
            if relative.startswith("transformers/"):
                path = only_transformers / relative
                path.parent.mkdir(parents=True, exist_ok=True)
                path.write_text(textwrap.dedent(body), encoding="utf-8")

        result = self.generate(only_transformers)

        self.assertEqual(2, result.returncode)
        self.assertIn("managed vLLM runtime's interpreter", result.stderr)
        self.assertFalse(self.out.exists())

    def test_lock_without_a_pinned_package_exits_1(self) -> None:
        self.lock.write_text('version = 1\n\n[[package]]\nname = "vllm"\nversion = "9.1.0"\n', encoding="utf-8")

        result = self.generate()

        self.assertEqual(1, result.returncode)
        self.assertIn("exactly one transformers version", result.stderr)

    def test_reads_both_pins_from_the_real_runtime_lock(self) -> None:
        versions = MODULE.lock_versions(MODULE.DEFAULT_LOCK)

        self.assertEqual({"transformers", "vllm"}, set(versions))
        self.assertTrue(all(versions.values()))


if __name__ == "__main__":
    unittest.main()
