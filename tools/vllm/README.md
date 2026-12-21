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
an installation from the previous bundled lock `UpdateRequired`. A separately selected signed environment carries its own lock.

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

The bundled virtual environment is `venv/.venv/` under the machine-global `vllm-runtime/` directory. The script's header documents its
flags and exit codes; it refuses (exit 2) when the imported versions differ from `uv.lock`. A re-run without a version
change is byte-identical. Review the diff: an architecture that left the text-generation kind, or a parser name that
disappeared, refuses models that passed before.

## Qualify an independent version

Prepare a candidate outside this folder. Use a disposable Linux x64 host with the target GPU and driver. Keep
the exact project, lock, resolver version, license review and measured results together for release review.

Keep the project's Linux x64 resolution scope. The qualifier checks the source of every wheel in the lock
before ranking target tags. A wheel for another platform can be skipped only from an approved source.
Adapter 1 accepts CUDA 13.0 and 13.2 torch builds. Both use the matching FlashInfer release's `+cu130`
JIT cache and provider set. Check the [FlashInfer wheel indexes](https://flashinfer.ai/whl/) during qualification.
A different cache family needs adapter review and a new kernel and serving check.

1. Copy the project and lock. Follow the pin review above, including the dependency override and **every**
   FlashInfer provider. Resolve for the supported Python minor. Review all source and lock changes.
2. Install the candidate with the pinned managed Python and uv. Use a clean cache, binary wheels only and
   `uv sync --frozen --no-build`. Run `uv pip check` and the CUDA and model tests on the target.
3. Record missing wheel sizes in a JSON object mapping lowercase SHA-256 digests to integer byte lengths.
   Use `{}` when the lock already supplies all sizes. Verify the wheel bytes before release.
4. Generate the support snapshot and unsigned profile in the candidate environment. Set the variables below
   to the reviewed candidate paths and measured target values. Run these commands from the repository root.

```bash
python_bin="$candidate/.venv/bin/python"
"$python_bin" -I -B scripts/vllm/generate-vllm-support-snapshot.py \
    --lock "$candidate/uv.lock" --out "$candidate/support.json"
"$python_bin" -I -B scripts/vllm/qualify_vllm_profile.py \
    --project "$candidate" --snapshot "$candidate/support.json" \
    --sizes "$candidate/sizes.json" --uv "$managed_uv" \
    --uv-version "$uv_version" --cuda "$cuda_version" \
    --min-driver "$minimum_tested_driver" --compute "$compute_capability" \
    --revision "$revision" --out "$candidate/profile.json"
```

Review the complete distribution list, target, tool hashes, project and lock hashes, support data and byte
bounds. The profile ID is the lowercase SHA-256 digest of the exact output file. Changing a dependency or
target creates a distinct ID. Keep the approved compute capability exact and the driver minimum conservative.
An upstream release alone supplies no execution approval.

XE derives a frozen local project from this target-specific wheel set. The original resolver inputs stay with
the release evidence. No supplied project, URL, build instruction or flag runs as an installer command. XE
checks the installed distribution set, Python, torch, CUDA, FlashInfer, vLLM and a GPU operation before selection.
See the [uv CLI reference](https://docs.astral.sh/uv/reference/cli/) for the frozen, offline and Python download controls.

## Sign and distribute a catalog

The release owner keeps the signing key outside XE, build artifacts and the repository. Provision only the public
key in the host's `RuntimeProfileTrust` registration, indexed by a stable key ID. Encode SubjectPublicKeyInfo DER
as standard base64. This release has no production verifier key. The shipping host disables import until a release
owner supplies one. No environment variable or import file enables a verifier.

Use the following UTF-8 JSON fields for the signed payload. Reject duplicate or unknown fields. Dates use the
ISO 8601 UTC format.

| Field | Value |
| --- | --- |
| `schema`, `runtimeId` | `1` and `"vllm"` |
| `sequence` | Strictly increasing positive integer for this runtime, including key transitions |
| `issuedAtUtc`, `expiresAtUtc` | Start and end of the acceptance window |
| `latestStable` | Numeric dotted upstream version for display |
| `recommendedId` | Included, eligible profile ID or `null` for the built-in default |
| `revokedIds` | Array of up to 1,024 IDs. Include the `xe-` prefix for a bundled ID |
| `profiles` | Array of up to eight base64 strings, each encoding the exact unsigned profile bytes |

Sign the exact payload bytes with ECDSA P-256 and SHA-256. Use the fixed 64-byte
[IEEE P1363 format](https://learn.microsoft.com/en-us/dotnet/api/system.security.cryptography.dsasignatureformat?view=net-10.0) accepted by
[`ECDsa.VerifyData`](https://learn.microsoft.com/en-us/dotnet/api/system.security.cryptography.ecdsa.verifydata?view=net-10.0). Encode the resulting signature and payload separately
as standard base64. Deliver one JSON object with `keyId`, `payload` and `signature`. Keep the complete file
within 2 MiB. Never include a key, credential or local path. Test the final bytes in an isolated host before distribution.

Rotate keys by shipping an overlapping set of public keys first. Publish a higher sequence signed by the new
key. Migrate installations that still need the old verifier before retiring it. Keep the old public key available
for retained receipts until those installations are replaced. Removing a verifier can require recovery of the
saved catalog. Import preserves cumulative revocations across runtime removal. An offline node learns new
revocations only on its next import.

## Exercise a signed profile offline

Use a disposable test root. This test exercises a local verifier in the test process. Production code has no
path for loading these files. Place a test-only public key map in `verification.json` and a single-profile
signed catalog in `catalog.json`. Populate `python/` with the matching managed toolchain. Leave `cold/` empty.
Put the exact wheel set in `prepared/vllm-runtime/versions/<profile_id>/wheels/`. Keep the fixture separate
from the operating node.

Set `XE_VLLM_PROFILE_LIVE_ROOT` to that absolute scratch root and run
`VllmRuntimeLiveInstallTests.OfflineSelection_RefusesColdCache_ThenVerifiesExactWheelsAndRestarts`
with external networking denied. Observe the child processes for connection attempts. Confirm cold refusal,
verified offline installation, reopened selection and a local repair after the test adds an unexpected file
to the disposable environment. Keep room for the temporary uv cache as well as installed bytes.
Check the real server, model, tools and rollback separately.

## Check serving and shutdown

With the GPU idle, set `XE_VLLM_LIVE_PYTHON` to the verified venv interpreter and `XE_VLLM_LIVE_MODEL_DIR`
to the local checkpoint directory. Run `VllmServerLiveTests` alone. It uses the catalog's device budget
for an exact repository directory and revision, or the original 6 GiB budget for a small test model.
The supervisor starts the real server, sends a chat over its Unix socket and checks TCP bindings and
release of the socket, process group, reservation and spawn receipt. Keep `XE_VLLM_LIVE_ROOT` unset or
use a disposable cache exclusively for this run. The separate install test removes the runtime in its
test cache. Never use a production cache for these checks.

Repeat through the actual node to verify admission, signed selection, execution identity, cancellation,
model proofs and UI behavior. The supervisor test supplies the executable directly and cannot verify
those decisions.
