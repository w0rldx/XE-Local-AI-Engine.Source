"""Release checks for deriving one exact wheel per distribution in a signed vLLM profile."""

from __future__ import annotations

import importlib.util
import unittest
from collections.abc import Mapping
from pathlib import Path
from typing import Any

TOOL = Path(__file__).resolve().parents[1] / "vllm" / "qualify_vllm_profile.py"
SPEC = importlib.util.spec_from_file_location("qualify_vllm_profile", TOOL)
if SPEC is None or SPEC.loader is None:
    raise RuntimeError(f"could not load {TOOL}")
MODULE: Any = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(MODULE)

SHA = "a" * 64
BASE = f"https://files.pythonhosted.org/packages/ab/cd/{'e' * 60}/"
WHEEL = "example-1.0-py3-none-any.whl"


def distribution() -> dict[str, Any]:
    return {
        "name": "example",
        "version": "1.0",
        "source": {"registry": "https://pypi.org/simple"},
        "wheels": [{"url": BASE + WHEEL, "hash": "sha256:" + SHA}],
    }


def describe(package: dict[str, Any], sizes: Mapping[str, object]) -> dict[str, Any]:
    wheel = package["wheels"][0]
    source, name = MODULE.wheel_location(wheel["url"], package["name"], package["version"])
    return MODULE.describe_wheel(package, wheel, sizes, source, name)


class ProfileTests(unittest.TestCase):
    def test_requires_a_digest_bound_size(self) -> None:
        package = distribution()
        expected = {
            "name": "example",
            "version": "1.0",
            "filename": WHEEL,
            "source": "abcd" + "e" * 60,
            "sha256": SHA,
            "bytes": 104,
        }
        self.assertEqual(describe(package, {SHA: 104}), expected)
        for sizes in ({}, {"c" * 64: 104}, {SHA: -1}, {SHA: True}, {SHA: 6 << 30}):
            with self.subTest(sizes=sizes), self.assertRaisesRegex(ValueError, "digest or size"):
                describe(package, sizes)

    def test_rejects_untrusted_digests_and_registries(self) -> None:
        package = distribution()
        package["wheels"][0]["hash"] = "md5:" + SHA
        with self.assertRaisesRegex(ValueError, "digest or size"):
            describe(package, {SHA: 104})
        package = distribution()
        package["source"] = {"registry": "https://example.invalid/simple"}
        with self.assertRaisesRegex(ValueError, "registry"):
            describe(package, {SHA: 104})

    def test_sources_are_data_and_cannot_change_the_archive_owner(self) -> None:
        torch = "https://download-r2.pytorch.org/whl/cu132/torch-2.14.0%2Bcu132-cp314-cp314-manylinux_2_28_x86_64.whl"
        self.assertEqual(MODULE.wheel_location(torch, "torch", "2.14.0+cu132")[0], "cu132")
        for url in (
            torch,
            BASE + WHEEL + "?param=1",
            BASE + "%2e%2e%2F" + WHEEL,
            BASE + "file%5C" + WHEEL,
            BASE.replace("https:", "http:") + WHEEL,
            "https://files.pythonhosted.org@example.invalid/" + WHEEL,
            "file:///tmp/" + WHEEL,
        ):
            with self.subTest(url=url), self.assertRaises(ValueError):
                MODULE.wheel_location(url, "example", "1.0")


if __name__ == "__main__":
    unittest.main()
