"""Describe the exact installed Linux wheel set for release review. This tool neither signs nor installs."""

from __future__ import annotations

import argparse
import base64
import hashlib
import importlib.metadata
import json
import platform
import re
import sys
import tomllib
from pathlib import Path
from urllib.parse import unquote, urlsplit


def digest(path: Path) -> str:
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def wheel_location(url: str, package: str, version: str) -> tuple[str, str]:
    parts = urlsplit(url)
    name = unquote(parts.path.split("/")[-1])
    if parts.scheme != "https" or parts.query or parts.fragment or not re.fullmatch(r"[a-zA-Z0-9._+-]+\.whl", name):
        raise ValueError(f"Unexpected wheel location for {package}")
    if parts.netloc == "files.pythonhosted.org":
        match = re.fullmatch(r"/packages/([a-f0-9]{2})/([a-f0-9]{2})/([a-f0-9]{60})/[^/]+", parts.path)
        if match:
            return "".join(match.groups()), name
    if parts.netloc == "download-r2.pytorch.org" and package in {"torch", "torchvision", "torchaudio"}:
        match = re.fullmatch(r"/whl/(cu[0-9]{3})/[^/]+", parts.path)
        if match:
            return match[1], name
    if parts.netloc == "github.com" and package.startswith("flashinfer-"):
        release = version.split("+")[0]
        if unquote(parts.path) == f"/flashinfer-ai/flashinfer/releases/download/v{release}/{name}":
            return "flashinfer", name
    raise ValueError(f"Unapproved wheel location for {package}")


def select_wheel(package: dict, sizes: dict[str, int], ranks: dict) -> dict:
    from packaging.utils import parse_wheel_filename

    name, version = package["name"], package["version"]
    candidates = []
    for item in package["wheels"]:
        location, filename = wheel_location(item["url"], name, version)
        parsed_name, parsed_version, _, tags = parse_wheel_filename(filename)
        if parsed_name != name or str(parsed_version) != version:
            raise ValueError(f"Wrong wheel for {name}")
        rank = min((ranks[tag] for tag in tags if tag in ranks), default=None)
        if rank is not None:
            candidates.append((rank, filename, location, item))
    if not candidates:
        raise ValueError(f"No binary wheel for {name}")
    _, filename, location, selected = min(candidates)
    return describe_wheel(package, selected, sizes, location, filename)


def describe_wheel(package: dict, selected: dict, sizes: dict[str, int], location: str, filename: str) -> dict:
    name, version = package["name"], package["version"]
    sha = selected["hash"].removeprefix("sha256:")
    size = selected.get("size") or sizes.get(sha)
    if type(size) is not int or not 0 < size <= 5 << 30 or not re.fullmatch("sha256:[a-f0-9]{64}", selected["hash"]):
        raise ValueError(f"Missing digest or size for {filename}")
    registry = "https://pypi.org/simple"
    if location == "flashinfer":
        suffix = version.partition("+")[2]
        registry = "https://flashinfer.ai/whl" + (f"/{suffix}" if suffix else "")
    elif location.startswith("cu"):
        registry = f"https://download.pytorch.org/whl/{location}"
    if package["source"] != {"registry": registry}:
        raise ValueError(f"Unexpected registry for {name}")
    return {"name": name, "version": version, "filename": filename, "source": location, "sha256": sha, "bytes": size}


def qualify(args: argparse.Namespace) -> dict:
    from packaging.tags import sys_tags
    from packaging.utils import canonicalize_name

    if sys.platform != "linux" or platform.machine() != "x86_64" or sys.version_info[:2] != (3, 14):
        raise ValueError("Run from the target Linux x64 CPython 3.14 environment")
    if Path(sys.prefix).resolve() != (args.project / ".venv").resolve() or not sys.flags.isolated:
        raise ValueError("Use the candidate project's .venv interpreter with -I")
    if args.revision < 1:
        raise ValueError("The profile revision must be positive")
    project = args.project / "pyproject.toml"
    lock = args.project / "uv.lock"
    source = tomllib.loads(project.read_text(encoding="utf-8"))
    packages = tomllib.loads(lock.read_text(encoding="utf-8"))["package"]
    roots = [p for p in packages if p["name"] == "xe-vllm-runtime"]
    if (
        "build-system" in source
        or source["project"]["name"] != "xe-vllm-runtime"
        or len(roots) != 1
        or roots[0]["source"] != {"virtual": "."}
    ):
        raise ValueError("Expected one virtual xe-vllm-runtime project")
    distributions = list(importlib.metadata.distributions())
    installed = {canonicalize_name(p.name): p.version for p in distributions}
    if len(installed) != len(distributions):
        raise ValueError("Duplicate installed distributions")
    sizes = json.loads(args.sizes.read_bytes())
    ranks = {tag: index for index, tag in enumerate(sys_tags())}
    wheels = []
    for package in packages:
        if package["name"] == "xe-vllm-runtime":
            continue
        if set(package["source"]) != {"registry"}:
            raise ValueError(f"Unexpected source for {package['name']}")
        if installed.get(package["name"]) != package["version"]:
            raise ValueError(f"Installed environment differs from the lock for {package['name']}")
        wheels.append(select_wheel(package, sizes, ranks))
    if len(wheels) != len(installed) or {wheel["name"] for wheel in wheels} != set(installed):
        raise ValueError("Unexpected distributions in this environment")
    snapshot = args.snapshot.read_bytes()
    support = json.loads(snapshot)
    for dependency in ("vllm", "transformers"):
        if support[f"{dependency}Version"] != installed[canonicalize_name(dependency)]:
            raise ValueError("Regenerate the support snapshot in the target environment")
    installed_bytes = sum(f.stat().st_size for f in Path(sys.prefix).rglob("*") if f.is_file() and not f.is_symlink())
    return {
        "adapter": 1,
        "revision": args.revision,
        "rid": "linux-x64",
        "python": platform.python_version(),
        "uv": args.uv_version,
        "uvSha256": digest(args.uv),
        "pythonSha256": digest(Path(sys.executable)),
        "originalProjectSha256": digest(project),
        "originalLockSha256": digest(lock),
        "cuda": args.cuda,
        "minDriver": args.min_driver,
        "compute": args.compute,
        "installedBytes": installed_bytes,
        "snapshot": base64.b64encode(snapshot).decode("ascii"),
        "wheels": sorted(wheels, key=lambda wheel: wheel["name"]),
    }


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    for name in ("project", "snapshot", "sizes", "uv", "out"):
        parser.add_argument(f"--{name}", type=Path, required=True)
    for name in ("cuda", "uv-version", "min-driver", "compute"):
        parser.add_argument(f"--{name}", required=True)
    parser.add_argument("--revision", type=int, required=True)
    args = parser.parse_args()
    payload = json.dumps(qualify(args), separators=(",", ":"), sort_keys=True).encode("utf-8")
    args.out.write_bytes(payload)
    print(f"Unsigned profile {hashlib.sha256(payload).hexdigest()} ({len(payload)} bytes)")


if __name__ == "__main__":
    main()
