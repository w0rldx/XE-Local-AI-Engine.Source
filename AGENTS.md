# AGENTS.md

<!-- bmad:context -->
<!-- Verified 2026-12-19 against d2c40bac0a009d8c6908dce35dc45daa5ada5dca. Refresh replaces this block. Keep manual additions outside the markers. -->

## XE Local AI Engine

One ASP.NET Core node (.NET 10) serves the React 19 SPA, loopback `/api/local/v1` API and SignalR hubs.
It encrypts selected SQLite columns and supervises llama-server, sd-server and whisper-server.
Use Aspire for dev hosts, Vite and pnpm for the SPA, and uv for training.
See `docs/wiki/Home.md` for architecture, `docs/adr/` for decisions and `docs/roadmaps/` for status.

## Policy

### Working rules

- Get operator approval for a plan before edits, mutating commands or cleanup. Read-only investigation,
  files in ignored plan folders and directly requested edits are exempt.
- On failure, stop and report the command and output before attempting a fix.
- Put parallel tasks in separate worktrees under `.tmp/worktrees/`. Assign each file to one task.
- Never `git add` to a shared index. In shared worktrees use a private index per wiki 13, “Committing in a shared worktree”.
- Branch from and target `develop`. Never merge into, reset or repair it mid-task. Update the feature branch
  from `develop`. Get explicit operator approval before landing anything on `develop`.
- After squash approval, absorb `develop` once. On that clean tip run `scripts/run-gate-lane.sh frontend`,
  `scripts/run-gate-lane.sh openapi` and the backend gate once each. From the main checkout run
  `scripts/squash-guard.sh <branch>` and squash only on its `OK` line.
- Use Conventional Commits (`fix(scope): …`), body only. Omit session, co-author and AI trailers.
  Inherit Git identity. Never set `git -c user.*`, `git config user.*`, `GIT_AUTHOR_*` or `GIT_COMMITTER_*`.
- Keep secrets and runtime state out of Git (`node.key`, `*.sqlite`, `.env`, `dp-keys/`, `*.enc`).
  Report vulnerabilities privately per `SECURITY.md`.
- Keep optional personal agent and editor tools out of product code, gates, tests and instructions.
  State the rule directly. Exempt `.gitignore`. Treat shipped installers and MCP client runbooks as product.
- Cite file and symbol, never `file:line`. Describe environments generically. Keep private plan references out
  of tracked docs. `scripts/docs-inventory-check.py` checks these rules and tracked secrets.
- Never hand-edit generated files. Regenerate and commit React’s `src/routeTree.gen.ts`, EF migration designers
  and the agent template seed when affected. Commit the regenerated OpenAPI spec and hey-api client together.
- Keep one home per rule. Propose traps in `docs/agent-knowledge/proposed.md` per the index’s Maintenance
  section. Get operator approval for promotion. Quote current counts and timings only from script output.

## Where things are

- Before non-trivial changes read `docs/agent-knowledge.md` section 0 and its routing table, then the
  relevant topics including their stale-beliefs tables.
- Trace `XE-Local-AI-Engine.Client` through `Client.Application` services to `Client.Persistence` (EF Core).
  See `XE-Local-AI-Engine.slnx` and `docs/wiki/02-project-layout.md` for projects, workflows and dependency
  exceptions. Build `tools/AgentTemplateGenerator/` separately.
- For SPA work read [the React guide](XE-Local-AI-Engine.Client.React/AGENTS.md) even when starting at the root.
- Edit site content in `docs/`. For `website/` or published pages follow `docs/wiki/reference/13-docs-site.md`
  and check `website/src/lib/scope.mjs` for what ships.
- Keep Python dev tooling at the root. `tools/compute/`, `tools/training/` and `tools/vllm/` ship separate
  environments. Never run `uv sync` inside `tools/training/`.
- Follow `CONTRIBUTING.md` and `.github/PULL_REQUEST_TEMPLATE.md` for PRs.

## Running and verifying

### Validation

- Use `global.json` (SDK 10.0.405, latest patch) and `mise.toml` (Node 26, pnpm 12.16.1, uv 0.13.6).
  Read `scripts/` headers for flags and exit codes, `docs/wiki/13-testing-and-validation.md` (wiki 13) for CI.
  Preserve the required `build-and-test` job in `.github/workflows/build-and-test.yml`.
- Check `scripts/build-lock-status.sh` and wait for writers to finish before queueing. Never overlap builds
  and `--no-build` tests. Exit 69 means no lock and no run. Discard and rerun contaminated results (75).
- Require the backend gate to pass. From root run `dotnet tool restore --tool-manifest dotnet-tools.json`
  then `scripts/run-backend-tests.sh` for one Release build and all enrolled test projects.
  Finish with `--configuration Release`. Local Debug usually skips build-time analyzers.
- For direct `dotnet build` or `dotnet test` only, run `dotnet build-server shutdown` and set
  `MSBUILDDISABLENODEREUSE=1` and `NUGET_PACKAGES=$HOME/.nuget/packages`. Keep build and test in one
  `scripts/with-build-lock.sh` call. The gate handles this and honors an existing package path.
- Use a `--no-incremental` Release build with `0 Error(s)` for reported comparisons or deliberate breaks.
  Restore break scaffolding in an exit trap.
- Expect Architecture alongside the long lanes by default. A failure stops them (exit 1).
  `XE_GATE_FAIL_FAST=0` disables only the separate check. `XE_TEST_PROFILE=low-memory` serializes lanes.
  With `COVERAGE_DIR`, sibling runs lack contamination detection.
- Read gate rows in the main checkout’s `.tmp/gate-history.log`. The backend annotates failures listed
  in `scripts/known-flakes.txt` without skipping or excusing them.
- Use the built test host’s `--list-tests` per class, then `--treenode-filter '/*/*/(ClassA|ClassB)/*'`.
  Never pass `--filter` to Microsoft.Testing.Platform. Reject no matches (8) and zero-test runs.
- Before handoff run each changed test project in full and Architecture alone (`--treenode-filter '/*/*.Architecture/*/*'`).
  Run all Integration tests for startup, DI or `Program.cs` changes, `SettingsReview_CoversEveryStoredField_ExactlyOnce`
  for new or renamed stored node settings, and all `Client.Persistence.Tests` for its fixture changes.
- In `XE-Local-AI-Engine.Client.React/` run `pnpm install --frozen-lockfile` then `../scripts/run-gate-lane.sh frontend`.
  Require locked acceptance and its history row. `scripts/CheckNodeMajor.mjs` rejects Node major drift first.
- After backend contract changes run `OPENAPI_LIVE_SCRIPT=openapi scripts/openapi-live-check.sh` from root,
  then `pnpm run openapi:check` in React against the updated index. The latter reads the on-disk spec.
- Run `scripts/python-validation.sh --scope changed` for Python (training, scripts, catalog and benchmark harness).
  Run `scripts/lint-release-scripts.sh` for `publish/**` or `scripts/release/**`.
- Update the matching wiki with behavior or contract changes. When adding a SignalR hub, `LocalApiRoutes` family,
  React `features/` directory, wiki page or project, update its inventory and run `python3 scripts/docs-inventory-check.py`.

### Local runtime

- Use this checkout’s `scripts/dev-start.sh` and `scripts/dev-status.sh`. Read fresh ports from
  `.tmp/dev-endpoints.json` after each restart. Stop only with `scripts/dev-stop.sh` (see `scripts/README-dev-stop.md`).
- Run one instance per data directory. Never use `aspire stop --all` or `pkill -f <substring>`.
  Track background PIDs or a `setsid` group, kill only those in `trap … EXIT` and verify with `ps` before returning.
- Reuse one shared model store across worktrees. Download missing models there once.
  Only one host at a time may install, import or delete models in that store.
- Give scratch and fresh-DB hosts a private `XDG_DATA_HOME` even with a custom GPU server.
  Keep databases, keys and runtime state private. For direct starts with a different data root,
  point `HuggingFace__ModelsDirectory` and `HuggingFaceImageModels__ModelsDirectory` at shared storage.
- For live rounds run `scripts/lab-up.sh --plan <plan-name>` with `XE_LLAMACPP_SERVER_PATH` or `--cpu`
  (managed runtime). Use `XE_LAB_MODEL_SOURCE_DIR` or the default store. Keep the lab’s `modelsDir` separate
  on the same filesystem for hard links to weights and projectors. Keep lab indexes and sidecars private.
  Check the handoff manifest, logged `scripts/lab-api.sh` HTTP status and `dev-status.sh` for large unowned
  or expired labs by OWNER (wiki 13).
- Validate UI changes on the `client-react` Vite origin or run `pnpm run build` in React before starting the host.
  Record the origin. The app serves the last built bundle.

## Conventions that differ from defaults

- Follow `docs/wiki/16-code-conventions.md` and its Release analyzer and Architecture checks.
- Use TUnit on Microsoft.Testing.Platform for backend tests. Follow `docs/wiki/17-writing-tests.md`.
  Make each test independent and self-validating. Skip visibly with a reason. Never return silently or sleep
  to await or exclude an event.
- Prefer the real thing, then a repo fake, `Substitute.For<T>()` or `vi.fn()`, then a handwritten fake.
  Never mock the gate, cipher or migration under test.

## Known pitfalls

- Ask before live runs unless the task targets the check. The operator selects tester RC runs (wiki 13).
  In `scripts/` these are `run-e2e-local.sh` (Playwright), `run-gpu-smoke-local.sh`, `run-tool-grammar-smoke-local.sh`,
  `run-retrieval-eval-local.sh`, `run-docker-smoke-local.sh` and `run-model-matrix-local.sh`.
- Accept only GPU smoke with utilization and VRAM checks as proof of GPU work.
- After tool schema or llama.cpp pin changes run grammar smoke and require its failing negative control.
- Run the slow model matrix once, last, only for inference, thinking, tool offering, window budgeting or model fit.
  Never run it during iteration.

<!-- /bmad:context -->
