# CI and release

Scope: CI legs, shard packing, coverage, docs-inventory, GPU smoke, Velopack packaging/release, git/review traps.
Read when: editing `.github/workflows/**`, `HEAVY`/sharding, coverage merge, `publish/**`, `scripts/release/**`,
`cliff.toml` or Velopack bootstrap code, or committing/reviewing in a shared worktree.

## CI and gates

### A NuGet bump of a package with a curated upstream license needs a new exact mapping

**Rule:** when a dependency bump moves a package listed in `UPSTREAM_PACKAGE_LICENSE_TEXTS` (`scripts/compliance/generate_backend_license_corpus.py`: FastEndpoints, Scalar.AspNetCore, Scrutor, TimeZoneConverter), add a mapping for the new version in the same change. Fetch `LICENSE` at the nuspec's repository commit, store it with its `.source.txt` provenance under `third-party/nuget/upstream/`, drop the old pair and update the test fixtures. These packages ship MIT with no copyright line, so the generator refuses them without an exact mapping. **Prevents:** a green `build-and-test` followed by a red `dev-build` or release package job, because only `package-velopack.yml` runs the generator. **Authority:** `license_mapping` in `generate_backend_license_corpus.py`; `scripts/compliance/tests/generate_backend_license_corpus.test.py`.

### The GPU smoke is the only gate that proves the GPU did the work — and its exit codes are a taxonomy, not a scale

**Rule:** run `scripts/run-gpu-smoke-local.sh` before a tester RC or after inference/runtime changes; a correct answer
does not prove GPU execution, so require utilization plus a VRAM rise from a pre-start baseline.
Exit codes: `1` a product step failed (every step records a verdict; `=== Summary ===` names them), `5` infra abort (nothing judged), `2` missing prerequisite, `3` another instance running, `4` state undetermined, `75`
contaminated (void), `130` interrupted. Effective GPU/CPU execution comes from `IRuntimeDeviceAudit` (binary +
hardware + `--list-devices`), never the installed variant record; a failed/timed-out audit is unknown, never a CPU-fallback
alarm. **Prevents:** a CPU-fallback run passing as GPU. **Authority:** `scripts/run-gpu-smoke-local.sh`,
`scripts/tests/gpu-smoke.test.sh`, `IRuntimeDeviceAudit`. [evidence](../agent-knowledge-evidence.md#gpu-smoke-evidence)

### `release.yml` is the intended release path — GitHub Actions must be enabled to run it

**Rule:** Actions enablement is external state: check `gh workflow list --all` / `gh run list`, never quote an old
result. Never lower the shellcheck pin (0.11.0) or lint severity: `ubuntu-latest`'s 0.9.0 false positives fail
`--severity=style`. Never re-add `docker pull` or `XE_REQUIRE_DOCKER_TESTS=1` to `build-and-test.yml`: the wire shape
runs against `Testing.FakeDocker`, the daemon half in `scripts/run-docker-smoke-local.sh`. `python-quality` uses the root
tooling manifest: never add dev tools to `tools/training/pyproject.toml`. Its CPU torch comes from a second registry,
`download.pytorch.org`; bump it by hand with the training lock. **Prevents:** registry blips reddening PRs.
**Authority:** `build-and-test.yml`, `scripts/lint-release-scripts.sh`.
[evidence](../agent-knowledge-evidence.md#packaging-and-repository-consolidation)

### Coverage and summary checks can pass hollow

**Rule:** coverage rewrites assemblies in place, so concurrent covered processes need separate cloned output trees. An
empty report can claim `line-rate="1"`, so `scripts/merge-cobertura.py` fails on zero source lines; keep the report-count
checks beside `scripts/backend-coverage-baseline.txt` and raise that baseline only when coverage improves. The
`Passed!|Failed!` grep proves only that MTP printed a summary: a unit where every test skipped still prints `Passed!`.
**Prevents:** hollow coverage and a green gate that ran nothing. **Authority:** `scripts/merge-cobertura.py`,
`build-and-test.yml` (`--minimum-file scripts/backend-coverage-baseline.txt`).

### The packer's weights are load-bearing, and it cannot split a namespace

**Rule:** re-measure the `HEAVY` table in `scripts/run-tests-memory-safe.sh` from a green CI run's TRX artifacts
(`scripts/test-durations.py --heavy --runs N`) whenever a namespace grows; an unlisted namespace weighs 1. When one
namespace alone outweighs a bin, split it into sub-namespaces (folder = namespace, IDE0130) instead of re-tuning
`TEST_GROUPS`. **Prevents:** a solo namespace flooring its shard's wall time past the job timeout. **Authority:** the
`HEAVY` list and its weight-parse `sed` in `scripts/run-tests-memory-safe.sh`; the source named in its header comment.
[evidence](../agent-knowledge-evidence.md#the-packers-weights-are-load-bearing-and-it-cannot-split-a-namespace)

### A HEAVY weight from one CI run is noise, and no table can balance the legs better than runner speed allows

**Rule:** weight `HEAVY` from the mean of the available green runs (`--runs N`); re-weight only when the namespace set
changes or a weight is off by more than ~2x, never to chase shard balance, and score a re-weight on a run that did not
build it (max/min ~1.5 is noise). Only splitting the solo namespace in the heaviest bin moves the slowest leg.
**Prevents:** re-weighting that balances its own run and no other. **Authority:** `scripts/test-durations.py` `--runs`
and `scripts/tests/test_test_durations.py`. [evidence](../agent-knowledge-evidence.md#heavy-re-weight-convergence-2026-09-14)

### Add a hub, a route family, a React feature or a project — and name it in the wiki, or `python-quality` goes red

**Rule:** the checker parses canonical definitions, not comments, so keep examples out of production enum/route declarations; `--verbose` exits 2 when an inventory cannot run and
every inventory must be non-empty. Its tests stay `unittest`: `scripts/run-release-contract-tests.sh` runs each
`scripts/tests/test_*.py` directly and expects `Ran N tests`/`OK`, so bare pytest functions do nothing there.
**Prevents:** a vacuous inventory or test pass. **Authority:** `scripts/docs-inventory-check.py`,
`scripts/run-release-contract-tests.sh`.

### Keep a job literally named `build-and-test`, however the backend gate is split

**Rule:** branch protection requires `build-and-test` (shape: `docs/wiki/13-testing-and-validation.md`, "What
`build-and-test.yml` and `e2e.yml` describe"). It keeps `needs: [backend-tests, windows-sandbox, python-quality, ratchet-baseline]` and
`if: always()`, and one first step per dependency fails unless that result is `success`. `TEST_SHARD` without `TEST_GROUPS` is refused by
`scripts/run-tests-memory-safe.sh`. **Prevents:** a failed leg leaving the required check skipped, which never resolves.
**Authority:** `.github/workflows/build-and-test.yml` (`build-and-test` job).

### A stale credential helper hangs the GitHub CLI

**Rule:** run `gh` alone and under `timeout`, never inside a chained evidence command. The GitHub CLI can hang indefinitely on a stale credential helper, and a chain containing it then never returns. A hang is never a pass. **Prevents:** a stuck `gh` call read as a hung gate, or a chain that never finished reported as evidence. **Authority:** operator experience in two rounds, 2026-10-07 and 2026-10-09.

### `python-validation.sh --scope changed` is blind to workflow, `publish/` and package-pin edits

**Rule:** the changed scope maps only Python sources, the catalog inputs and the Python tooling files to a run; an edit under `.github/workflows/`, `publish/`, `scripts/release/` or a pin the release contracts mirror (`Directory.Packages.props`, `eng/ReleaseVersion.props`) prints "No Python validation needed" and proves nothing. After such an edit run `scripts/run-release-contract-tests.sh`, which is what the CI `release-contracts` job executes. **Prevents:** a green local Python gate followed by a red `release-contracts` leg (the vpk pin lockstep and Aspire version-tuple tests, 2026-10-18). **Authority:** the `case` arms in `scope_changed` of `scripts/python-validation.sh`; the `release-contracts` job in `.github/workflows/build-and-test.yml`.

### A dependency round is done only after a dispatched `dev-build` packs

**Rule:** after a NuGet or packaging dependency round lands on `develop`, dispatch `dev-build` on `develop` and wait for its `package / build-pack` jobs on linux-x64 and win-x64; `build-and-test` never packs. **Prevents:** a green `build-and-test` hiding a package job that fails on the backend license corpus, the bundle-input evidence merge across the single-file publishes, or the `vpk` pin (both package jobs red after the Velopack 1.2.161 round, 2026-10-18). **Authority:** `.github/workflows/dev-build.yml`, `package-velopack.yml`; "A NuGet bump of a package with a curated upstream license needs a new exact mapping" above.

### Size a bundle budget raise for the Windows pack

**Rule:** when a budget in `XE-Local-AI-Engine.Client.React/config/bundle-budget.json` must rise, take the suggested limit `bundle:check` prints (measured + `headroomPercent`), never the bare Linux measurement. The Windows `package / build-pack (win-x64)` job measures the main `index` chunk a few hundred bytes larger than the Linux build of the same commit, and only the nightly `dev-build` and `release` run it. What `index.html` loads or modulepreloads has its own `eagerJavaScriptBytes` budget. **Prevents:** a budget raise that is green on every push (Linux only) failing the nightly Windows pack. **Authority:** `XE-Local-AI-Engine.Client.React/scripts/CheckBundleBudget.mjs`, the `build-pack` job in `.github/workflows/package-velopack.yml`.

## Packaging and release

### Packaging (Velopack)

**Rule:** package on a quiet machine after `dotnet build-server shutdown`. `.github/workflows/package-velopack.yml` is the
only packaging job (`release.yml`/`dev-build.yml` differ by inputs); never copy a step into a caller. A `dev/`
tag must never steer official notes: keep `generate-release-notes.sh`'s HEAD probe `--match 'v*'` and `cliff.toml`'s
`tag_pattern` anchored (`^v[0-9]`, an unanchored REGEX, not a glob) plus `ignore_tags = "^dev/"` (folds, unlike
`skip_tags`). Packagers validate the update-policy file and refuse a wrong channel (`CopyToPublishDirectory="Always"` can leave it
missing until the source timestamp changes).
**Prevents:** drifting packaging copies; Development snapshots truncating release notes. **Authority:**
`scripts/tests/release-workflow-contract.test.py`, `scripts/tests/test_generate_release_notes.py` (`CliffTagBoundaryTests`).

### Velopack version pins move together

**Rule:** bump Velopack in one commit across `VPK_VERSION` in `release.yml` and `dev-build.yml`, the `vpk-version` input
default in `package-velopack.yml`, and the `Velopack` pin in `Directory.Packages.props`. **Prevents:** packing with one vpk
while the app bootstraps another. **Authority:** `scripts/tests/release-workflow-contract.test.py`
(`test_vpk_version_pin_is_consistent_across_every_release_surface`,
`test_both_release_paths_call_the_shared_packaging_workflow`).

### A Development build's version extends the anchor with DOTS ONLY — never a second hyphen

**Rule:** extend the anchor's prerelease label with dots (`1.0.0-rc.2` -> `1.0.0-rc.2.dev.<yyyymmdd>.<n>`); after 1.0.0
bump the patch (`1.0.1-dev.<yyyymmdd>.<n>`). The anchor is the newest `v*` tag reachable from the commit, never
`eng/ReleaseVersion.props`. **Prevents:** Velopack's `SemanticVersion` splitting at the first hyphen and ranking
`1.0.0-rc.2-dev.1` above `1.0.0-rc.9` (stranding Development testers), or `1.0.0-dev.*` sorting below the RCs.
**Authority:** `scripts/release/dev-build-identity.py` `compose_dev_version`; `scripts/tests/test_dev_build_identity.py`
`test_no_composed_version_ever_contains_two_hyphens`; Velopack 1.2.0 `SemanticVersion`.

### Development releases are capped at 30 because the stock GitHub source reads only the 10 newest releases

**Rule:** one GitHub release per Development snapshot, pruned by `dev-build.yml`'s `prune` job to the newest 30; never an
uncapped stream, never merged into a `win`/`linux` release. **Prevents:** Velopack's `GithubSource.GetReleases`
(`per_page=10`, prerelease filter applied after truncation) evicting every stable/RC release so `CheckForUpdatesAsync`
silently returns `null`. The cap is damage control; the fix is the app's paginating source. **Authority:**
`XE-Local-AI-Engine.Client/Services/AppUpdate/PaginatingGithubSource.cs`; `scripts/release/dev-build-identity.py`
(`DEFAULT_KEEP`, `select_prune`); ADR 0014 D2/D3.

### Deleting a superseded Development release is safe; deleting its tag is not

**Rule:** prune with `gh release delete --yes`, never `--cleanup-tag`; a `dev/<version>` tag outlives its release forever.
**Prevents:** a reported Development version with no commit behind it, and a broken previous-Development lookup that
rebuilds the same commit or misnumbers the counter (a delta-chain gap is harmless: Velopack falls back to a full package).
**Authority:** `.github/workflows/dev-build.yml` `prune` and its three non-`dev/` guards (`jq` filter, `case` guard,
`select_prune`); `scripts/tests/release-workflow-contract.test.py` `test_dev_build_prune_never_deletes_tags_or_official_releases`.

### Only the packaged main executable calls `VelopackApp.Build().Run()` — a second process of the same install must not

**Rule:** inside an installed app `Run()` deletes superseded `.nupkg`s and, with a staged newer package, spawns
`Update.exe apply --waitPid <this pid>` and exits. From a secondary process that pid is wrong, the update rewrites the
install under the live main executable, and the once-only guard is per-process. On Windows only
`WindowsLauncher` (the packed `--mainExe`) calls it; on Linux the Desktop shell is the main executable
and calls it (behind `OperatingSystem.IsLinux()`) first in a synchronous `Main`, outside every `try`. A supervised engine points Velopack at its supervisor instead.
**Prevents:** two processes racing one update. **Authority:** `XE-Local-AI-Engine.Desktop/Program.cs`,
`XE-Local-AI-Engine.WindowsLauncher/Program.cs`, `FrameworkDependentVelopackBootstrap.CreateSupervisedProcess`, the
`main-exe` matrix in `.github/workflows/package-velopack.yml`.

### A new project's publish profile is untracked until `.gitignore` un-ignores its folder

**Rule:** `.gitignore` ignores `*.pubxml`; after adding `Properties/PublishProfiles/*.pubxml` to a new project, add `!/<project>/Properties/PublishProfiles/*.pubxml` beside the existing un-ignore lines and confirm with `git ls-files <project>/Properties` before any packaging step or test names the profile. **Prevents:** a profile that passes `RuntimeLicensePackagingTests` and local publishes but is in no commit, so CI and a clean checkout publish without its RID, self-contained and single-file settings (the `xe` client, 2026-10-17; caught by review, not by a gate). **Authority:** the `*.pubxml` rule and its per-project exceptions in `.gitignore`.

## Git and review

### Review tooling that auto-detects the default branch fails here — pass the base explicitly

**Rule:** pass the review base explicitly (`--base develop` or the tool's equivalent), using the remotes discovered in §0
when a remote-qualified ref is needed. Do not add a remote alias to satisfy auto-detection. **Prevents:** a missing or
incorrect review base when checkout remote names differ. **Authority:** `AGENTS.md` branch policy.

### a path-scoped `git commit -- <paths>` silently skips an UNTRACKED file among those paths

**Rule:** `git commit -- <path>...` commits only tracked changes and ignores a named untracked file without warning. In a
shared worktree commit new files through the private-index recipe (wiki 13, "Committing in a shared worktree"), or check `git status --short -- <paths>` for `??` before and after. **Prevents:** a "complete" commit missing
its new test or source file, and the fix-up commit that follows. **Authority:** `git help commit` ("only from the named
paths ... already known to Git").

### A worker never rewrites a shared ledger file; rows are edited in place

**Rule:** a findings or status ledger that several agents update (a findings file, a plan's checklist) is edited row by row with targeted replacements; no agent writes the whole file, and a coordinator re-counts the rows after every worker hand-off. **Prevents:** one worker's full-file write silently discarding every other lane's rows (the 2026-10-16 live-QA ledger lost 36 of 40 rows once and was rebuilt from the per-round files). **Authority:** `AGENTS.md` ("never let two tasks claim the same file"); the header rule of the round's findings ledger.

## Stale beliefs

Superseded claims; the entries above are the active rules.

| Stale belief | Current correction |
|---|---|
| CI runs test projects sequentially. | Projects run concurrently with separate result directories; the main Tests module uses grouped batch runner (§1). |
| Coverage should use one process per namespace. | Coverage instrumentation makes that prohibitively expensive; group instead (`TEST_GROUPS`; CI splits the groups across `TEST_SHARD` legs) (§1). |
| Both build-and-test and E2E are blocking PR gates. | Main CI targets develop; E2E is manual/label-triggered (§1). |
| `release.yml` passes `--pre` to `vpk pack`. | `--pre` is only for upload; packing uses SemVer suffix (§1). |
