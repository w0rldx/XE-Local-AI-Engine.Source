#!/usr/bin/env bash
# Memory-safe runner for the XE-Local-AI-Engine.Tests module.
#
# WHY: WebApplicationFactory<Program> resolves this top-level-statement Program through
# HostFactoryResolver.HostingListener, which runs the entry point on a dedicated background thread that blocks in
# app.Run()/WaitForShutdownAsync. That thread's ExecutionContext holds an AsyncLocal -> HostingListener -> the built
# IHost, so EVERY host a test builds stays GC-rooted for the process lifetime even though TestingWebAppFactory is
# disposed (confirmed via gcroot; framework-level, .NET 10 / Mvc.Testing 10.0.9 — the product app builds exactly one
# host and is unaffected). Running the whole module in ONE process therefore accumulates ~11 MB per host-based test and
# balloons to ~3.5 GB, which thrashes a memory-tight box.
#
# This script runs the module in fresh-process batches, ONE per test namespace, single-threaded WITHIN the
# process; PAR=N widens that. A fresh process per namespace resets the leak
# between batches (bounding peak RSS) and — because namespaces
# are the natural test-tree partition — covers every test exactly once with no source-parsing guesswork.
# Single-threaded execution also removes the cross-test env-mutation races (XE_NODE_SQLITE_KEY set/unset) documented
# in docs/agent-knowledge.md §1. Those races are per-process, so JOBS batch processes run concurrently (see below).
#
# It is the low-risk MITIGATION, not a root-cause fix. CI (7-16 GB runners) can still run the module in one process.
# 2026-08-15 update: the leak IS fixed (TestServerWebAppFactory + shared per-class hosts, docs/agent-knowledge.md §1) and a
# one-process 8-wide run is green (5582/0) — but it measured 305 s wall / 3.9 GB peak RSS against 165 s / ~0.6 GB per
# batch here, so this runner stays the local full-run tool of record on wall time and memory, not on correctness.
#
# Build contamination
#   The batches run the test host against bin/ WITHOUT rebuilding, so a concurrent `dotnet build`
#   from any other shell rewrites the assemblies mid-run and produces phantom failures. This script
#   defends on both sides: it re-execs itself under the cross-process build lock
#   (scripts/with-build-lock.sh), and it snapshots the test output tree before the first batch and
#   re-checks it after the last, reporting exit 75 CONTAMINATED rather than a fail/pass verdict it
#   cannot stand behind. See docs/agent-knowledge.md §1.
#   It SELF-GUARDS, so do not wrap it in an outer `assembly-guard.sh guard --test-bins -- …`: the
#   build this script performs falls inside that outer window and trips exit 75 every time. If you
#   must wrap it, pass NO_BUILD=1.
#
# Coverage instrumentation is in-place — coverage mode needs one output tree PER JOB
#   Microsoft.Testing.Extensions.CodeCoverage uses STATIC instrumentation on Linux: it rewrites the
#   assemblies in the test output directory to add probes and restores them when the process exits.
#   A single process does that invisibly; JOBS processes over ONE directory race and corrupt each
#   other. Measured 2026-08-22 on this repo: 8 concurrent coverage batches over the shared bin/
#   produced 124 phantom failures and left 3 assemblies rewritten (assembly-guard exit 75); the SAME
#   8 batches without coverage were 0 failures with the guard clean.
#
#   Dynamic instrumentation would avoid the rewrite entirely and was tried first — it does NOT work
#   for this test host (measured 2026-08-23, package 18.10.0). A --coverage-settings file with
#   EnableDynamicManagedInstrumentation=True + EnableStaticManagedInstrumentation=False is ACCEPTED
#   and then collects nothing: the report is `<coverage line-rate="1"><packages /></coverage>`,
#   0 packages, versus 247018 valid lines for the identical batch under the static default. Adding
#   the CLR profiler env vars by hand (CORECLR_ENABLE_PROFILING=1, CORECLR_PROFILER=
#   {324F817A-7420-4E6D-B3C1-143FBED6D855}, CORECLR_PROFILER_PATH=<bin>/runtimes/linux-x64/native/
#   libInstrumentationEngine.so) still produced 0 packages. Do not re-try it without new evidence —
#   note that an empty report reads as line-rate="1", so the failure is silent at the report level
#   (merge-cobertura.py does catch it: zero source lines is a hard error there).
#
#   So COVERAGE_DIR gives each concurrent slot its own copy of the output tree, and the real bin/ is
#   never instrumented at all — which is also why the assembly guard stays meaningful in coverage
#   mode: it still watches the un-instrumented bin/ and would still catch a genuine concurrent
#   build. The copies sit under <proj>/bin/Release/cov-slots/<n>/ for two reasons: they must stay
#   INSIDE the repo (a Hosting test walks up from the test binary to find XE-Local-AI-Engine.Client/
#   Program.cs and fails from /tmp), and that path deliberately does not match assembly-guard's
#   --test-bins glob (*.Tests*/bin/*/net*), so a slot cannot be mistaken for contamination.
#   Cost: ~240 MB per job (JOBS copies), made with cp -a in well under a second on a warm cache.
#   Each clone also has to carry the migrated SQLite template every test host is seeded from
#   (TestServerWebAppFactory.BuildMigratedTemplate, sqlite-templates/ next to the binary). A fresh CI
#   tree has none, and without it EVERY slot process built its own (~26 s on a runner, charged to
#   its first 2-3 tests: the 40-78 s first-test outliers in the CI TRX). prewarm_template builds it
#   once in the base tree before the clones — one run of the test that exists for it, a few seconds
#   when the keyed template already exists (the usual local case) because the factory reuses it.
#
#   Coverage hits can be lost while the tests pass. Seen on CI from 2026-10-21 (package 18.12.0): a group
#   reports every test green, but its Cobertura report carries the product assemblies with their line map
#   and zero hits (`<package line-rate="0" … name="XE-Local-AI-Engine.Client.Application">`), so the host
#   ran un-instrumented code. Most runs lost one to four groups, and on a bad day the merged figure dropped
#   under the floor. Cause (found 2026-10-22 from the tracker logs): the slot lock below handed one slot to two
#   batches, so two hosts instrumented the same copies and one restore deleted the other's hit buffers
#   (tracker_<guid>.log: FileNotFoundException on /tmp/CodeCoverage.<guid>). The lock is fixed; the check
#   stays as the net under it. lost_sentinels checks each grouped unit's report for
#   three packages every group of a pack of at most 16 executes (COVERAGE_SENTINELS; a finer pack can
#   isolate a namespace that never touches one). If one is absent or at zero on an attempt whose own
#   summary passed outright and whose TRX agrees with it ("Reports"), run_ns re-clones the slot, deletes the
#   unit's reports, and runs the unit once more; an attempt that failed a test is never retried and keeps its
#   TRX. A second loss is FAILED as <unit>(coverage-lost), and the final summary names every retried unit. Two
#   logs land in
#   <COVERAGE_DIR>/<unit>/coverage-logs/, and a lost attempt's are kept as coverage-logs-attempt1/. The
#   platform's --diagnostic file at Information holds one StaticInstrumenter line per assembly. A
#   --coverage-settings file sets ManagedVanguardLogLevel + CoverageFileLogPath. Those two keys never log
#   the static instrumenter. They are baked into each instrumented module's runtime tracker, which writes
#   tracker_<guid>.log only when it fails to set up its hit buffer, so a healthy unit leaves none.
#   The file restates the static-instrumentation defaults explicitly. Measured 2026-10-22, it yields the
#   same packages as the default, unlike the dynamic attempt below.
#
# Reports
#   With COVERAGE_DIR or TRX_DIR set, each unit's directory is cleared before it runs and then holds one TRX and
#   one TUnit JSON sidecar (XE-Local-AI-Engine.Tests-<os>-<tfm>.tunit-report.json). The sidecar is written only
#   while TUnit's HTML reporter is on, so report mode leaves it on (and deletes the HTML afterwards); it carries
#   each test's raw ID, the `uid` discovery lists, which scripts/lib/trx_identities.py `check` compares with
#   discovery. TUNIT_AGGREGATE_REPORTS=off and TUNIT_DISABLE_ARTIFACT_UPLOAD=1 keep TUnit from merging or
#   uploading reports on a CI runner. Measured 2026-12-11 on a 16-vCPU host, whole module, TRX_DIR, JOBS=12:
#   258 s wall without the sidecar, 259 s with it, all green; the sidecars add ~70 MB (two thirds trace spans)
#   to ~42 MB of TRX.
#   Every attempt's TRX and sidecar are reconciled with its own console summary before any retry or deletion: one
#   of each, the TRX with as many distinct test IDs as the summary's total, both with its total and pass/fail/skip
#   (scripts/lib/trx_identities.py `tally`). Any difference is FAILED as
#   <unit>(trx-mismatch,exit=<rc>), never retried, and its reports stay where the attempt wrote them.
#
# In UNGROUPED coverage mode a namespace that touches no product assembly reports FAILED
#   The per-unit verdict below demands a Cobertura report with content. A batch whose tests exercise
#   only test-side code produces one with none, so an ungrouped local coverage run
#   (COVERAGE_DIR set, TEST_GROUPS unset) exits 1 listing that namespace as
#   <ns>(no-coverage-report) even though every test in it passed — seen 2026-09-13 for Onboarding
#   (4/4 green), Testing (4/4 green) and Diagnostics (0 enrolled). CI never hits it: TEST_GROUPS
#   packs those namespaces into bins alongside product-touching ones and the group's report is
#   non-empty. Read such a red as "this unit covered no product code", not as a test failure, and
#   confirm it against the batch's own pass/fail counts before acting on it.
#
# Batch-level parallelism (JOBS)
#   The normal per-process width of 1 is deliberate, but nothing requires the *processes* to run one
#   after another: every hazard the fresh-process design defends against is process-scoped (env-var
#   mutation, PATH stubs, meter/ActivityListener capture, the HostStartupLock) or already isolated
#   per host (GUID-named temp SQLite/data dirs, port-0 binds). So the batches run JOBS at a time,
#   longest-first, every batch at width 1. PROCESS-level parallelism is what this
#   module responds to; in-process width is contention-bound (measured 2026-08-22, 16-core host:
#   one process 8-wide = 11:00 wall / 10.0 GB, JOBS=4 batches = 6:02, JOBS=10 batches = 2:18 with
#   ~670 MB per batch process).
#   Re-measured 2026-09-14 on a 32-core / 30 GB host, whole module, NO_BUILD, coverage off:
#     JOBS=10 PAR=1   9:08 wall   1433 MB per batch      JOBS=10 PAR=2   8:20   2921 MB
#     JOBS=16 PAR=1   7:02 wall   1369 MB per batch      JOBS=16 PAR=2   6:52   2951 MB
#   All four green at 12132/0. Two things follow. Width 2 buys 2 % of wall for 2.2x the memory, so
#   PAR stays 1, and no namespace gets a width-2 exception on the same evidence: with JOBS=16 the
#   host is saturated, so the family finishing ~20 % sooner only hands its cores to another namespace
#   (GraphWorkflows grew 314 s -> 330 s) and the module's wall did not move (7:02 without an
#   exception, 7:08 with one) while peak RSS per batch rose from 1369 MB to 2064 MB.
#   Second, JOBS is the lever, and its best value tracks the host — hence the measured defaults
#   below rather than one number. Re-measured 2026-11-17 on a 16-vCPU / 32 GB WSL2 host, full gate
#   shape (siblings concurrent), NO_BUILD, 3 interleaved runs per point, median batched-lane wall:
#     JOBS=6 515 s (one run)   JOBS=10 373 s (371-392)   JOBS=12 348 s (345-353)
#   all green, CPU still ~30-50 % idle, MemAvailable never under 12 GB; hence 12 on 16-31 CPUs.
#   Free RAM caps them: with no profile and no explicit JOBS,
#   JOBS = clamp(1, default, floor((MemAvailable − 5 − 4) / 1.0)) in GB, printed as a ">> Sizing:"
#   line (constants and their evidence: scripts/lib/test-sizing.sh).
#   JOBS=1 PAR=1 reproduces the old fully serialized behavior exactly.
#
# peakRSS, SAFETY-KILL and backpressure
#   Every batch runs in Microsoft.Testing.Platform's test-host-controller mode: the PID this script
#   starts is a ~105 MB controller, and the test host that holds the memory is its child
#   (`--internal-testhostcontroller-pid`), which spawns engine processes in turn. So once a second, from
#   one `ps` snapshot (scripts/lib/proc-tree.sh), a batch's sample is the summed RSS of the controller and
#   all its descendants: `peakRSS=` and the summary's peakRSS(any batch) are the largest such tree,
#   not the controller alone. A peakRSS printed before 2026-11-17 sampled only the PID started, which in
#   controller mode is the controller.
#   SAFETY-KILL (MemAvailable under AVAIL_FLOOR): the batch's descendants are listed first, then they and
#   the controller get KILL together, since a dead controller's children are reparented out of reach.
#   The batch stays in this script's process group, so a cancel of the gate's lane still reaches it.
#   Backpressure: sizing reads free RAM once, and other worktrees can take it afterwards. So while a batch
#   is running, the next one is not started until MemAvailable fits one batch allowance
#   (XE_SIZING_BATCH_GB) plus AVAIL_FLOOR or a running batch finishes; a held launch prints one
#   ".. holding the next batch" line. Unknown memory never holds.
#
# Version-manager shims
#   A mise shim for dotnet, python3 or node makes the Development sandbox tests refuse their toolchain, so this runner
#   puts the real tool directories from `mise bin-paths` before the shims on PATH, as the backend gate does (one
#   helper, scripts/lib/mise-path.sh, xe_mise_tool_dirs_first; rules under run-backend-tests.sh "Version-manager
#   shims"). On the PATH the gate already fixed it changes nothing and prints nothing.
#
# Usage:
#   scripts/run-tests-memory-safe.sh                # build (Release) + run every namespace batch
#   XE_TEST_PROFILE=low-memory scripts/run-tests-memory-safe.sh # JOBS=1, PAR=1 unless overridden
#   NO_BUILD=1 scripts/run-tests-memory-safe.sh     # skip the build (bin must be current)
#   JOBS=1 PAR=1 scripts/run-tests-memory-safe.sh   # old behavior: batches and tests fully serialized
#   PAR=4 scripts/run-tests-memory-safe.sh          # allow N parallel tests per batch (faster, may reintroduce flakes)
#   COVERAGE_DIR=/tmp/cov scripts/run-tests-memory-safe.sh   # also emit per-batch Cobertura + TRX
#   TEST_GROUPS=16 TEST_SHARD=2/4 scripts/run-tests-memory-safe.sh   # run only groups 2, 6, 10, 14
#   scripts/run-tests-memory-safe.sh --exclude-namespace <ns>   # leave <ns> to the caller (repeatable)
#
# Arguments:
#   --exclude-namespace <ns>  drop the test namespace <ns> right after enumeration, because the caller runs it
#                   itself (the backend gate's Architecture pre-lane). Each must be one this runner enumerated, or
#                   it exits 1 before running anything: a stale name would let the caller count a namespace that
#                   nothing ran, or one twice. An argument and never the environment: an exclusion exported by
#                   some caller (the former XE_EXCLUDE_NAMESPACES knob, now ignored) would silently drop real tests
#                   from every run that inherits it, a full gate run or a CI shard included.
#
# Env knobs:
#   XE_TEST_PROFILE low-memory defaults JOBS and PAR to 1; explicit JOBS/PAR still win. Unset uses
#                   the measured defaults below, capped by free RAM.
#   JOBS            how many namespace batch PROCESSES run concurrently (1 = sequential). Default 16 on a
#                   host with >= 32 CPUs, 12 on 16-31, 10 below that — the measured points above — lowered to
#                   what MemAvailable fits (see "Batch-level parallelism"). Unknown memory keeps the default.
#   PAR             max parallel tests per batch (default 1 = deterministic + lowest RSS; >1 is faster but can flake)
#   AVAIL_FLOOR     a batch aborts if available RAM drops below this many MB (default 800; with JOBS>1
#                   every batch that observes the breach kills itself — safety over completeness);
#                   also part of the backpressure threshold for starting a further batch
#   TEST_GROUPS     when set to N, pack the namespaces into N processes (LPT by measured weight)
#                   instead of one process per namespace, and filter each with a treenode
#                   alternation. This is the shape CI uses and the one coverage runs want — see
#                   the CPU-seconds table lower down. NOT named GROUPS: bash owns that name.
#                   In grouped mode the zero-enrolled guard is per GROUP, not per namespace, and
#                   COVERAGE_DIR reports land under <COVERAGE_DIR>/<group>/ rather than
#                   <COVERAGE_DIR>/<namespace>/. Either way COVERAGE_DIR/units.txt lists the units scheduled (written
#                   before they run; the per-unit report check + the workflow count cover the rest), and a unit that produced no usable report is reported FAILED.
#   TEST_SHARD      "i/N": run only the groups whose index g satisfies g % N == i (0 <= i < N).
#                   Requires TEST_GROUPS — the per-namespace shape has no group index to slice, and
#                   silently ignoring the knob there would ship a "shard" that ran the whole module.
#                   WHY it exists: CI gives each shard its OWN runner. One 4-vCPU runner covering
#                   the whole batched module grew past the job timeout (2026-09-06), so the workflow
#                   runs TEST_GROUPS=16 four times with TEST_SHARD=0/4 … 3/4. Striding by modulo
#                   rather than slicing a contiguous range spreads the LPT packer's heavy leading
#                   bins across the shards instead of piling them into shard 0. units.txt lists only
#                   this shard's units, so the workflow's one-report-per-unit check still holds per
#                   leg. Unset (the default) changes nothing for any other caller.
#   COVERAGE_DIR    when set, every batch additionally writes
#                   <COVERAGE_DIR>/<namespace>/coverage.cobertura.xml plus a TRX report. The reports
#                   are per-batch by construction (MTP resolves --coverage-output relative to
#                   --results-directory, so batches sharing one directory would overwrite each
#                   other); merge them with scripts/merge-cobertura.py, which unions by
#                   (filename, line) and so takes any number of reports.
#                   COSTS DISK: see "Coverage instrumentation is in-place" below — coverage mode
#                   clones the ~240 MB test output tree once per concurrent job.
#   TRX_DIR         when set (and COVERAGE_DIR is not), every unit writes a TRX report, no coverage, to
#                   <TRX_DIR>/<unit>/<unit>.trx beside its sidecar (see "Reports"). The
#                   backend gate sets it to .tmp/backend-test-results/XE-Local-AI-Engine.Tests so the
#                   per-test durations survive the run. Its only verdict is trx-mismatch ("Reports").
#   NO_BUILD        when set, skip the Release build
#   NO_BUILD_LOCK   when set, do NOT take the cross-process build lock (escape hatch; you are then
#                   relying on the contamination DETECTION alone)
#   NO_GUARD        when set, skip the contamination snapshot/verify. Do not use this to make a
#                   contaminated run look green.
#
# Exit codes:
#   0   — every namespace batch green
#   1   — one or more batches had failures, no summary, or nothing succeeded (HOLLOW: all skipped)
#   2   — usage error; nothing was run
#   69  — could not acquire the build lock (from scripts/with-build-lock.sh); nothing was run
#   75  — CONTAMINATED: the build output changed mid-run; the result is void, re-run it
set -uo pipefail

REPO="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"

# Parsed before the lock, so a usage error never waits for it; the lock re-exec below passes them on unchanged.
EXCLUDE_NAMESPACES=()
args=("$@")
while (( ${#args[@]} )); do
  case "${args[0]}" in
    --exclude-namespace)
      [[ -n "${args[1]:-}" ]] || { echo "ERROR: --exclude-namespace needs a namespace." >&2; exit 2; }
      EXCLUDE_NAMESPACES+=("${args[1]}"); args=("${args[@]:2}") ;;
    *) echo "ERROR: unknown argument '${args[0]}' (see the header of $0)." >&2; exit 2 ;;
  esac
done

# Serialize against any other build/test that goes through the wrapper. Re-exec rather than lock
# inline: the wrapper closes the lock fd in this child, so the MSBuild daemons the build below
# leaves behind cannot inherit the lock and starve everyone else (see with-build-lock.sh).
if [[ -z "${XE_BUILD_LOCK_HELD:-}" && -z "${NO_BUILD_LOCK:-}" ]]; then
  exec "$REPO/scripts/with-build-lock.sh" -- "${BASH_SOURCE[0]}" "$@"
fi
PROJ="$REPO/XE-Local-AI-Engine.Tests"
EXE="$PROJ/bin/Release/net10.0/XE-Local-AI-Engine.Tests"
# shellcheck source=scripts/lib/test-sizing.sh
source "$REPO/scripts/lib/test-sizing.sh"
# shellcheck source=scripts/lib/proc-tree.sh
source "$REPO/scripts/lib/proc-tree.sh"
# shellcheck source=scripts/lib/mise-path.sh
source "$REPO/scripts/lib/mise-path.sh"
# Before the build and every batch; under the lock, so it logs once.
xe_mise_tool_dirs_first "$REPO"
# Telemetry is overhead in every batch process and no verdict reads it (the gate sets the same pair).
export TESTINGPLATFORM_TELEMETRY_OPTOUT=1 DOTNET_CLI_TELEMETRY_OPTOUT=1
SIZING_LINE=""
case "${XE_TEST_PROFILE:-}" in
  "") DEFAULT_JOBS="$(xe_sizing_default_jobs)" ;;
  low-memory) DEFAULT_JOBS=1 ;;
  *) echo "ERROR: XE_TEST_PROFILE must be 'low-memory' or unset, got '${XE_TEST_PROFILE}'." >&2; exit 2 ;;
esac
# Sized after the lock is ours, so the reading is the RAM free when the batches actually start. An
# exported JOBS (the gate sized it already, or the caller chose) is taken as-is.
if [[ -z "${XE_TEST_PROFILE:-}" && -z "${JOBS:-}" ]]; then
  SIZING_MEM="$(xe_sizing_mem_available_gb)"
  JOBS="$(xe_sizing_compute_jobs "$DEFAULT_JOBS" "$SIZING_MEM")"
  SIZING_LINE="$(xe_sizing_describe "$DEFAULT_JOBS" "$SIZING_MEM")"
fi
PAR="${PAR:-1}"
JOBS="${JOBS:-$DEFAULT_JOBS}"
AVAIL_FLOOR="${AVAIL_FLOOR:-800}"

# Parsed here rather than next to the packer so a malformed value fails before the Release build
# instead of after it. SHARD_COUNT stays empty when the knob is unset, and that emptiness is what
# every later shard check keys on.
SHARD_INDEX=""
SHARD_COUNT=""
if [[ -n "${TEST_SHARD:-}" ]]; then
  if [[ -z "${TEST_GROUPS:-}" ]]; then
    echo "ERROR: TEST_SHARD='${TEST_SHARD}' needs TEST_GROUPS — without groups there is nothing to shard." >&2
    exit 1
  fi
  if [[ ! "$TEST_SHARD" =~ ^(0|[1-9][0-9]*)/[1-9][0-9]*$ ]]; then
    echo "ERROR: TEST_SHARD must be 'i/N' (N >= 1, 0 <= i < N), got '$TEST_SHARD'." >&2
    exit 1
  fi
  SHARD_INDEX="${TEST_SHARD%%/*}"
  SHARD_COUNT="${TEST_SHARD##*/}"
  if (( SHARD_INDEX >= SHARD_COUNT )); then
    echo "ERROR: TEST_SHARD index must be below the shard count, got '$TEST_SHARD'." >&2
    exit 1
  fi
fi

# The module has a CONFLICTING env premise (docs/agent-knowledge.md §1): some tests require XE_NODE_SQLITE_KEY UNSET,
# one requires it SET. Never export it here — host tests inject it via in-memory config, and namespace batching keeps
# the conflicting classes (DesktopBootstrapTests in .Hosting vs the Playbook ones in .Agents) in separate processes.
unset XE_NODE_SQLITE_KEY

if [[ -z "${NO_BUILD:-}" ]]; then
  echo ">> Building $PROJ (Release)…"
  dotnet build "$PROJ/XE-Local-AI-Engine.Tests.csproj" -c Release -v q || { echo "BUILD FAILED"; exit 1; }
fi
[[ -x "$EXE" ]] || { echo "test host not found at $EXE (build first)"; exit 1; }

echo ">> Enumerating test namespaces…"
# A UTF-8 BOM may precede `namespace` (a file with one once hid its whole namespace); the name stops at `;`, `{`, CR.
# Paths travel NUL-separated: a source path holding a space or newline is still one file.
mapfile -t NAMESPACES < <(grep -rlZE '\[Test' "$PROJ" 2>/dev/null | grep -zv '/bin/\|/obj/' | grep -z '\.cs$' \
  | xargs -0 -r sed -nE $'s/^(\xEF\xBB\xBF)?namespace +([A-Za-z_][A-Za-z0-9_.]*).*/\\2/p' 2>/dev/null | sort -u)
for ex in ${EXCLUDE_NAMESPACES[@]+"${EXCLUDE_NAMESPACES[@]}"}; do
  kept=()
  for ns in "${NAMESPACES[@]}"; do [[ "$ns" == "$ex" ]] || kept+=("$ns"); done
  (( ${#kept[@]} < ${#NAMESPACES[@]} )) \
    || { echo "ERROR: --exclude-namespace names $ex, which no test file of $PROJ declares." >&2; exit 1; }
  NAMESPACES=(${kept[@]+"${kept[@]}"})
  echo "   excluded $ex (--exclude-namespace: the caller runs it)"
done
echo "   ${#NAMESPACES[@]} namespaces; PAR=$PAR"
[[ -z "$SIZING_LINE" ]] || echo "$SIZING_LINE"

# Batches run as background subshells, so results go through files, not shell globals.
RESULTS_DIR="$(mktemp -d)" || exit 1

# Slot pool for coverage mode (see "Coverage instrumentation is in-place" above). A slot is claimed
# by creating its lock file under noclobber, which bash opens with O_CREAT|O_EXCL: the kernel admits
# exactly one creator, whatever coreutils the box ships. (`mkdir` is NOT that guarantee: the uutils
# coreutils on ubuntu-26.04 check-then-create, and two batches claiming one slot a few milliseconds
# apart both got it, instrumented the same DLL copies, and one host's restore deleted the other's hit
# buffers: the sentinel loss above.) At most JOBS batches run at once, so a free slot always exists
# and the wait loop never actually spins.
SLOT_ROOT=""
SLOT_LOCKS=""
# A failed replacement can leave a runnable but incomplete tree. Only a successful copy publishes readiness.
clone_slot() {
  local target="${SLOT_ROOT:?}/$1" ready="${SLOT_LOCKS:?}/$1.ready"
  rm -f "$ready" && rm -rf "$target" && cp -a "${EXE%/*}" "$target" && : >"$ready"
}
acquire_slot() {
  local i
  while :; do
    for ((i = 0; i < JOBS; i++)); do
      if (set -o noclobber; : >"$SLOT_LOCKS/$i") 2>/dev/null; then printf '%s' "$i"; return; fi
    done
    sleep 0.2
  done
}
release_slot() { [[ -n "${1:-}" ]] && rm -f "$SLOT_LOCKS/$1" 2>/dev/null; return 0; }

# Coverage mode only: build the migrated SQLite template (TestServerWebAppFactory.BuildMigratedTemplate) ONCE in the
# base output tree, so every slot clone carries it — see "Coverage instrumentation is in-place" above. Runs the one
# test that exists to build it; a renamed test makes MTP exit 8 (no match) and fails the script here, loudly.
PREWARM_FILTER="/*/XE_Local_AI_Engine.Tests.Testing/TestServerWebAppFactoryTemplateSweepTests/EnsureMigratedTemplate_PublishesTheTemplateUnderThisBuildsOutputDirectory"
prewarm_template() {
  echo ">> Coverage mode: pre-warming the migrated SQLite template in the base output tree…"
  local rc=0 t0=$EPOCHSECONDS bin; bin="$(dirname "$EXE")"
  TUNIT_DISABLE_HTML_REPORTER=1 "$EXE" --treenode-filter "$PREWARM_FILTER" \
    --results-directory "$RESULTS_DIR/prewarm" >"$RESULTS_DIR/prewarm.log" 2>&1 || rc=$?
  # The test itself proves the keyed template: it asserts the file exists under this output tree. No timestamp
  # check here — a deterministic rebuild of unchanged sources renews the assemblies' mtimes but not their MVIDs,
  # so the factory reuses the existing (older) template and an mtime test would wrongly abort the run.
  if (( rc != 0 )) || ! find "$bin/sqlite-templates" -maxdepth 1 -name '*.sqlite' 2>/dev/null | grep -q .; then
    echo "ERROR: template pre-warm failed (exit $rc; 8 = the filter matched no test, was it renamed?)." >&2
    echo "       filter: $PREWARM_FILTER" >&2
    tail -n 20 "$RESULTS_DIR/prewarm.log" >&2
    exit 1
  fi
  echo "   template ready in $((EPOCHSECONDS - t0))s"
}

# Coverage mode only: the sentinel packages of a report that lost its hits — see "Coverage hits can be lost while
# the tests pass" in the header. Every group executes all three, so one that is absent or at line-rate="0" means the
# host ran un-instrumented code. Prints the lost names space-separated; nothing for a healthy report.
COVERAGE_SENTINELS=(XE-Local-AI-Engine.Client.Application XE-Local-AI-Engine.Client.Persistence XE-Local-AI-Engine.Client)
lost_sentinels() {
  local s rate names=()
  for s in "${COVERAGE_SENTINELS[@]}"; do
    rate="$(grep -o '<package [^>]*>' "$1" 2>/dev/null | grep -F "name=\"$s\"" | grep -o 'line-rate="[^"]*"' | head -1)"
    [[ -z "$rate" || "$rate" == 'line-rate="0"' ]] && names+=("$s")
  done
  printf '%s' "${names[*]}"
}

# MemAvailable in MB, empty when unknown; the same file and seam the sizing reads (lib/test-sizing.sh).
mem_available_mb() {
  awk '/^MemAvailable:/ { print int($2 / 1024); exit }' "${XE_SIZING_MEMINFO:-/proc/meminfo}" 2>/dev/null
}

# One count of an MTP run summary ("  failed: 2"): the last such line in the log, empty when there is none.
summary_count() { sed -nE "s/^[[:space:]]*$1: *([0-9]+)[[:space:]]*\$/\\1/p" "$2" | tail -1; }

run_ns() {
  local ns="$1" filter="$2" out; out="$(mktemp)"; local t0=$EPOCHSECONDS
  # Coverage/TRX is opt-in: one results directory per batch, because MTP resolves --coverage-output
  # relative to --results-directory and batches sharing one would overwrite each other's report.
  local exe="$EXE" slot="" lost="" attempt rc verdict red_verdict total p f s sum rdir="" tally side
  # With reports on, TUnit's HTML reporter stays on: its JSON sidecar beside the TRX carries each test's raw ID
  # (header, "Reports"). Inherited switches that would drop it are cleared; aggregation and upload stay off.
  local -a report_args=() report_env=(TUNIT_DISABLE_HTML_REPORTER=1) trx=() sidecar=()
  if [[ -n "${COVERAGE_DIR:-}" || -n "${TRX_DIR:-}" ]]; then
    rdir="${COVERAGE_DIR:-$TRX_DIR}/$ns"
    # Cleared, so every report in it is this run's: a retained tree's older TRX or sidecar cannot stand in.
    rm -rf "${rdir:?}"
    report_env=(TUNIT_AGGREGATE_REPORTS=off TUNIT_DISABLE_ARTIFACT_UPLOAD=1)
  fi
  if [[ -n "${COVERAGE_DIR:-}" ]]; then
    # Per unit, so both logs land beside this unit's report (header, "Coverage hits can be lost"). The settings
    # file's two log keys are baked into every instrumented module's runtime tracker, which writes
    # tracker_<guid>.log there only when it cannot set up its hit buffer. --diagnostic at Information carries the
    # StaticInstrumenter lines (succeeded / skipped / failed / copied from cache) from the platform logger.
    # The instrumentation switches restate the Linux defaults explicitly.
    local settings="$RESULTS_DIR/$ns.coverage-settings.xml"
    cat >"$settings" <<SETTINGS
<?xml version="1.0" encoding="utf-8"?>
<Configuration>
  <ManagedVanguardLogLevel>Verbose</ManagedVanguardLogLevel>
  <CoverageFileLogPath>$COVERAGE_DIR/$ns/coverage-logs/</CoverageFileLogPath>
  <CodeCoverage>
    <EnableStaticManagedInstrumentation>True</EnableStaticManagedInstrumentation>
    <EnableStaticManagedInstrumentationRestore>True</EnableStaticManagedInstrumentationRestore>
    <EnableDynamicManagedInstrumentation>False</EnableDynamicManagedInstrumentation>
  </CodeCoverage>
</Configuration>
SETTINGS
    report_args=(--coverage --coverage-output coverage.cobertura.xml --coverage-output-format cobertura
                 --coverage-settings "$settings" --report-trx --results-directory "$COVERAGE_DIR/$ns"
                 --diagnostic --diagnostic-verbosity Information
                 --diagnostic-output-directory "$COVERAGE_DIR/$ns/coverage-logs")
    if [[ -n "$SLOT_ROOT" ]]; then
      slot="$(acquire_slot)"; exe="$SLOT_ROOT/$slot/$(basename "$EXE")"
    fi
  elif [[ -n "${TRX_DIR:-}" ]]; then
    # TRX only (per-test durations), one directory per unit as in coverage mode.
    report_args=(--report-trx --report-trx-filename "$ns.trx" --results-directory "$TRX_DIR/$ns")
  fi
  local peak=0
  for attempt in 1 2; do
    if [[ -n "$slot" && ( "$attempt" == 2 || ! -f "$SLOT_LOCKS/$slot.ready" ) ]]; then
      clone_slot "$slot" || { rc=$?; sum="slot-copy-failed"; break; }
    fi
    if [[ "$attempt" == 2 ]]; then
      # Keep the first reports until the replacement is ready, and its extension logs even after a retry.
      : >"$RESULTS_DIR/$ns.retried"
      find "$COVERAGE_DIR/$ns" -mindepth 1 -maxdepth 1 ! -name 'coverage-logs*' -exec rm -rf {} +
      mv "$COVERAGE_DIR/$ns/coverage-logs" "$COVERAGE_DIR/$ns/coverage-logs-attempt1"
    fi
    [[ -n "${COVERAGE_DIR:-}" ]] && mkdir -p "$COVERAGE_DIR/$ns/coverage-logs"
    # --ansi off: in CI (GITHUB_ACTIONS=true) MTP colours the summary even into a file ("\e[m  total: 6"), which
    # the anchored count and failure-header parsers below cannot read; plain text everywhere keeps them honest.
    env -u TUNIT_DISABLE_HTML_REPORTER -u TUNIT_DISABLE_JSON_REPORT "${report_env[@]}" \
      "$exe" --treenode-filter "$filter" --maximum-parallel-tests "$PAR" --ansi off "${report_args[@]}" >"$out" 2>&1 &
    local pid=$!
    while kill -0 "$pid" 2>/dev/null; do
      local rss avail tree
      avail="$(mem_available_mb)"
      # $pid is the MTP controller; the host and its engines are its descendants (header, "peakRSS"). Read after
      # avail, so a breach kills every descendant that existed when it was seen.
      read -r rss tree <<<"$(xe_proc_tree "$pid")"
      (( rss > peak )) && peak="$rss"
      if [[ "${avail:-9999}" -lt "$AVAIL_FLOOR" ]]; then
        echo "   !! SAFETY-KILL $ns: avail ${avail}MB < ${AVAIL_FLOOR}MB (rss ${rss}KB)"
        # Descendants with the controller: once it dies they are reparented out of reach.
        # shellcheck disable=SC2086 # word splitting is the point: tree is a PID list
        kill -9 $tree "$pid" 2>/dev/null; wait "$pid" 2>/dev/null
        echo "0 1 $peak oom $((EPOCHSECONDS-t0)) 0 0 0" >"$RESULTS_DIR/$ns.result"; rm -f "$out"
        release_slot "$slot"; return
      fi
      sleep 1
    done
    wait "$pid"; rc=$?
    # This attempt's verdict, read before any retry decision. Hollow-gate guard, same semantics as the CI loop:
    # MTP always prints a "Passed!"/"Failed!" run summary for a batch that actually ran. A batch that enrolled
    # nothing — or died before the summary — prints none (sum=0), and must never be counted as green just
    # because pass=0 fail=0. A summary missing any of its four counts is incomplete; one whose verdict
    # disagrees with its failure count, or whose total is not succeeded + failed + skipped, is a mismatch.
    # It fires per UNIT, so under TEST_GROUPS that is per group and not per namespace. An all-SKIPPED
    # unit does print "Passed!", so the verdict below separately requires succeeded > 0 (HOLLOW).
    verdict="$(grep -oE 'Test run summary: (Passed|Failed)!' "$out" | tail -1)"
    total="$(summary_count total "$out")"; p="$(summary_count succeeded "$out")"
    f="$(summary_count failed "$out")"; s="$(summary_count skipped "$out")"
    red_verdict=0; [[ "$verdict" == *Failed! ]] && red_verdict=1
    if [[ -z "$verdict" ]]; then sum=0
    elif [[ -z "$total" || -z "$p" || -z "$f" || -z "$s" ]]; then sum=incomplete-summary
    elif (( total != p + f + s || red_verdict != (f > 0) )); then sum=summary-mismatch
    else sum=1
    fi
    # The attempt's own TRX and sidecar must say what its summary says, before anything is retried or deleted: one
    # of each, the TRX one result per distinct ID, both the summary's total, passes, failures and skips (a sidecar
    # may repeat an ID discovery lists twice). A disagreement (a Failed or NotExecuted row the summary counted as
    # passed, say) is red as trx-mismatch, runs no retry, and keeps its reports.
    if [[ -n "$rdir" && "$sum" == 1 ]]; then
      mapfile -t trx < <(find "$rdir" -mindepth 1 -maxdepth 1 -name '*.trx')
      mapfile -t sidecar < <(find "$rdir" -mindepth 1 -maxdepth 1 -name '*.tunit-report.json')
      tally="" side=""
      if (( ${#trx[@]} != 1 || ${#sidecar[@]} != 1 )) \
          || ! tally="$(python3 -I -B "$REPO/scripts/lib/trx_identities.py" tally "${trx[0]}")" \
          || ! side="$(python3 -I -B "$REPO/scripts/lib/trx_identities.py" tally "${sidecar[0]}")" \
          || [[ "$tally" != "$total $total $p $f $s" || "${side%% *} ${side#* * }" != "$total $p $f $s" ]]; then
        echo "   !! $ns: ${#trx[@]} TRX and ${#sidecar[@]} sidecar (results/distinct/passed/failed/skipped:" \
             "${tally:-unread} and ${side:-unread}) disagree with the summary's total $total, $p/$f/$s" \
             "pass/fail/skip; kept in $rdir"
        sum="trx-mismatch"
      fi
    fi
    # Only an attempt that passed outright (clean exit, complete summary, succeeded > 0, nothing failed) with a
    # non-empty report is checked for lost hits: a red attempt runs once and stays red on its own verdict and
    # evidence (a passing retry would erase a failure), and an empty report keeps its no-coverage-report verdict.
    # Packs of at most 16 groups only: every group of the 16-group CI pack executes all three sentinels
    # (verified on 48 CI reports), but a finer pack can isolate a namespace that touches no persistence code
    # (Caching, say), and that healthy report would be rejected as coverage-lost.
    lost=""
    if [[ -n "${COVERAGE_DIR:-}" && -n "${TEST_GROUPS:-}" && "$sum" == 1 ]] \
        && (( TEST_GROUPS <= 16 && rc == 0 && p > 0 && f == 0 )) \
        && grep -q '<class' "$COVERAGE_DIR/$ns/coverage.cobertura.xml" 2>/dev/null; then
      lost="$(lost_sentinels "$COVERAGE_DIR/$ns/coverage.cobertura.xml")"
    fi
    [[ -z "$lost" || "$attempt" == 2 ]] && break
    echo "   !! coverage lost in $ns: $lost; retrying once in a re-cloned slot"
  done
  # An absent count is 0 for the totals only: sum already holds this unit red.
  p="${p:-0}" f="${f:-0}" s="${s:-0}"
  printf "   %-52s pass=%-4s fail=%-3s skip=%-3s peakRSS=%sMB exit=%s dur=%ss\n" "$ns" "$p" "$f" "$s" "$((peak/1024))" "$rc" "$((EPOCHSECONDS-t0))"
  if [[ "$f" -gt 0 ]]; then
    # Each "failed <Test> (<ms>)" header keeps its exact line plus the block under it (the assertion line and the first
    # frames, 12 lines per failure, 60 in all): the gate's FAILED TEST parser reads only the header lines. A host that
    # printed no such header falls back to the first three failed|error lines.
    awk '/^[[:space:]]*failed .+ \([0-9][^()]*\)[[:space:]]*$/ { keep = 12 }
         keep > 0 && n < 60 { print; keep--; n++ }
         /^[[:space:]]*$/ { keep = 0 }' "$out" >"$RESULTS_DIR/$ns.fails"
    [[ -s "$RESULTS_DIR/$ns.fails" ]] \
      || grep -E 'failed|error' "$out" | grep -viE 'failed: 0' | head -3 >"$RESULTS_DIR/$ns.fails"
  fi
  rm -f "$out"
  # A unit whose collector wrote no report (or an empty one) would otherwise be merged as silently
  # incomplete coverage: the tests pass, the percentage quietly drops. The marker is `<class`, NOT
  # `<package`: an empty report is `<packages />`, which contains `<package` as a substring and
  # would pass (measured — that is exactly what dynamic instrumentation emits, see the header).
  local cov=1
  if [[ -n "${COVERAGE_DIR:-}" ]]; then
    grep -q '<class' "$COVERAGE_DIR/$ns/coverage.cobertura.xml" 2>/dev/null || cov=0
    [[ -n "$lost" ]] && cov=lost
    # --report-trx copies coverage.cobertura.xml into the TRX attachment tree byte for byte. At
    # ~40 MB a unit that is GBs of pure duplication across the module — and it is the copy that
    # makes a recursive report search count every report twice (the miscount that kept develop red
    # once).
    rm -f "$COVERAGE_DIR/$ns"/_*/In/*/coverage.cobertura.xml
  fi
  # The HTML report only came along for its sidecar; it and its attachment copy go.
  [[ -z "$rdir" ]] || rm -f "$rdir"/*-report.html "$rdir"/_*/In/*/*-report.html
  echo "$p $f $peak $rc $((EPOCHSECONDS-t0)) $sum $cov $s" >"$RESULTS_DIR/$ns.result"
  release_slot "$slot"
}

# Contamination snapshot goes HERE — after our own build, before the first batch — so the build
# this script just performed is outside the window and cannot be mistaken for interference.
GUARD_STATE=""
trap 'rm -rf "$RESULTS_DIR" ${GUARD_STATE:+"$GUARD_STATE"} ${SLOT_ROOT:+"$SLOT_ROOT"} ${SLOT_LOCKS:+"$SLOT_LOCKS"}' EXIT
if [[ -z "${NO_GUARD:-}" ]]; then
  mkdir -p "$REPO/.tmp"
  GUARD_STATE="$(mktemp "$REPO/.tmp/assembly-guard-memsafe-XXXXXX.state")"
  "$REPO/scripts/assembly-guard.sh" snapshot "$GUARD_STATE" --root "$(dirname "$EXE")"
fi

# One instrumentable copy of the output tree per concurrent job — see the header. Copies only, so
# the guarded bin/ itself is never handed to an instrumenting process.
if [[ -n "${COVERAGE_DIR:-}" ]]; then
  [[ "$JOBS" =~ ^[1-9][0-9]*$ ]] || { echo "ERROR: coverage needs a positive integer JOBS value." >&2; exit 2; }
  SLOT_ROOT="$(dirname "$(dirname "$EXE")")/cov-slots"
  SLOT_LOCKS="$(mktemp -d)" || exit 1
  prewarm_template
  rm -rf "$SLOT_ROOT" || exit 1
  mkdir -p "$SLOT_ROOT" || exit 1
  echo ">> Coverage mode: cloning the test output tree into $JOBS slot(s) under $SLOT_ROOT…"
  copy_pids=()
  for ((i = 0; i < JOBS; i++)); do
    clone_slot "$i" &
    copy_pids+=("$!")
  done
  copy_failed=0
  for i in "${!copy_pids[@]}"; do
    wait "${copy_pids[i]}" || {
      echo "ERROR: coverage slot $i copy failed (exit=$?)" >&2
      copy_failed=1
    }
  done
  (( copy_failed == 0 )) || exit 1
fi

# Longest-first (LPT) so the parallel schedule doesn't end on a 90s batch started last. Every
# namespace that took >= 10s is listed, descending; the trailing comment is that measurement.
# Weights are the mean of THREE green CI runs on develop (2026-10-13/14, runs 38394862353, 38468328160,
# 38643238144; coverage ON, JOBS=4, in-process width 1, the TEST_GROUPS=16 pack split across four shards):
# `scripts/test-durations.py --heavy --runs 3` over their tests-0..3 TRX artifacts. Exception: ModelLab,
# Endpoints.ModelLab, Endpoints.Runtimes.V1, Integration, Proxy, Providers.Vllm, Vllm, Memory,
# Providers.HuggingFace, Endpoints.Integrations.V1 and Endpoints.Vllm.V1 grew past 10s after that table and
# were added 2026-12-09 with the same recipe over green develop runs 46968154704, 46793279300, 46311783285;
# the other entries were not re-weighted unless their own comment names a source. Unlisted, ModelLab
# (130s locally) launched 125th of 137 and ended the local JOBS=12 lane ~90s late. The 2026-09-25 single-run
# table had drifted past the 2x bar (NodeSettings 158s -> 325s, Hosting 73s -> 197s, both in one bin), so that
# bin ran 635-749s against <= 405s for every bin of shard 2. Scored on held-out run 38323666969 by replaying
# this pack on its measured seconds: slowest bin per shard 521/674/394/607s before, 474/465/451/460s after.
# Weight from a mean of runs, not one, because the mean is the lowest-variance estimate of a
# namespace's expected seconds — NOT because it balances the legs better. A single run's weights
# overfit its own noise (one run's table alone scored a 1.05 shard max/min on the run it
# came from and 1.43 on the next), but on a held-out run the single-run table scored
# 1.14 and the two-run mean 1.53, versus that mean's own 1.14 and 1.12 in sample. Realised balance is dominated by per-leg RUNNER
# SPEED, which varied 0.77-1.17x within that one run and which no table can compensate. So this is
# not a balance-tuning knob: re-weight when the namespace set changes (one added, split or gone) or
# when a weight is off by more than the run-to-run noise (>2x). Score any re-weight on a run that did
# not build it, to catch a gross error like the 8x one below — not to chase a ratio, since ~1.5 is
# the noise level.
# NOT harmless if stale: an older table carried DevWorkflows at a local 196s while CI spent 1651s on
# it, the packer gave that one unsplittable namespace a bin to itself, and shard 0 hit the 45-minute
# job timeout — an 8x error, far past the 2x bar above.
# The recipe is `scripts/test-durations.py --heavy --runs N` over the tests-{0..3} TRX artifacts of N
# green runs — never the siblings artifact, which is a different set of projects. Those artifacts are
# the only source that reflects coverage on and width 1, and they work under the sharded TEST_GROUPS
# shape; a local run's `dur=` column is the fallback, and is per-namespace only when TEST_GROUPS is
# unset.
# Unlisted namespaces weigh 1 and follow alphabetically. These weights are also what the TEST_GROUPS
# packer bins on, and the packer cannot split a namespace: a namespace that outgrows a whole bin has
# to be split into sub-namespaces in the test project.
# The cut-off is 10s and not 20s because everything unlisted weighs 1 regardless of its real cost.
# Measured once, on one CI run under TEST_GROUPS=4: a 15s cut-off left 71 namespaces hiding
# 248s from the packer and packed worse than the stale table it replaced (486s vs 479s of true load
# on the fullest bin); 10s brought that to 439s, and below 10s bought ~13s for 11 more entries.
# The seconds move with every re-measure — on the 2026-09-25 run the 67 unlisted namespaces total
# ~114s of real work, ~47s more than the 67s their weight-1 stubs give the packer — the cut-off
# does not.
HEAVY=(
  XE_Local_AI_Engine.Tests.Endpoints.ExternalApps.V1   # 357s
  XE_Local_AI_Engine.Tests.Hosting.EngineCliProcess    # 346s, its class seconds in the 2026-12-09 runs, split out of Hosting
  XE_Local_AI_Engine.Tests.NodeSettings                # 325s
  XE_Local_AI_Engine.Tests.GraphWorkflows              # 314s
  XE_Local_AI_Engine.Tests.Endpoints.Benchmarks.V1     # 290s
  XE_Local_AI_Engine.Tests.Auth                        # 262s
  XE_Local_AI_Engine.Tests.ModelLab                    # 209s
  XE_Local_AI_Engine.Tests.Endpoints.WorkSessions.V1   # 206s
  XE_Local_AI_Engine.Tests.Endpoints.ModelFit.V1       # 176s
  XE_Local_AI_Engine.Tests.Endpoints.Transcription     # 172s
  XE_Local_AI_Engine.Tests.ApiFoundation               # 166s
  XE_Local_AI_Engine.Tests.Endpoints.Development.V1    # 163s
  XE_Local_AI_Engine.Tests.Chat                        # 162s
  XE_Local_AI_Engine.Tests.Endpoints.Images            # 153s
  XE_Local_AI_Engine.Tests.Endpoints.LocalModels       # 152s
  XE_Local_AI_Engine.Tests.Endpoints.Training.V1       # 150s
  XE_Local_AI_Engine.Tests.Endpoints.AgentHome.V1      # 140s
  XE_Local_AI_Engine.Tests.Endpoints.Knowledge         # 133s
  XE_Local_AI_Engine.Tests.Endpoints.ModelLab          # 124s
  XE_Local_AI_Engine.Tests.Development                 # 122s
  XE_Local_AI_Engine.Tests.Endpoints.GraphWorkflows.V1 # 121s
  XE_Local_AI_Engine.Tests.Endpoints.Agents            # 112s
  XE_Local_AI_Engine.Tests.Endpoints.Common            # 98s
  XE_Local_AI_Engine.Tests.Transcription               # 98s
  XE_Local_AI_Engine.Tests.Endpoints.Development       # 95s
  XE_Local_AI_Engine.Tests.Endpoints.ExternalProviders # 95s
  XE_Local_AI_Engine.Tests.WorkSessions                # 89s
  XE_Local_AI_Engine.Tests.CloudSettings               # 88s
  XE_Local_AI_Engine.Tests.Architecture                # 78s
  XE_Local_AI_Engine.Tests.Mcp                         # 72s
  XE_Local_AI_Engine.Tests.Endpoints.Drafting          # 68s
  XE_Local_AI_Engine.Tests.Endpoints.Runtimes.V1       # 67s
  XE_Local_AI_Engine.Tests.Integration                 # 63s
  XE_Local_AI_Engine.Tests.Integrations                # 60s
  XE_Local_AI_Engine.Tests.Agents                      # 59s
  XE_Local_AI_Engine.Tests.Providers.LlamaServer       # 52s
  XE_Local_AI_Engine.Tests.Endpoints.LocalChat         # 52s
  XE_Local_AI_Engine.Tests.Automation                  # 52s
  XE_Local_AI_Engine.Tests.Auth.Integration            # 41s
  XE_Local_AI_Engine.Tests.Providers.StableDiffusionCpp # 38s
  XE_Local_AI_Engine.Tests.Hosting                     # 32s, its classes minus EngineCliProcess in the 2026-12-09 runs
  XE_Local_AI_Engine.Tests.ExternalApps                # 25s
  XE_Local_AI_Engine.Tests.Sandbox                     # 24s
  XE_Local_AI_Engine.Tests.Benchmarks                  # 22s
  XE_Local_AI_Engine.Tests.Proxy                       # 22s
  XE_Local_AI_Engine.Tests.Endpoints.Workspaces        # 21s
  XE_Local_AI_Engine.Tests.Endpoints.CustomTools.V1    # 21s
  XE_Local_AI_Engine.Tests.Endpoints.Proxy.V1          # 20s
  XE_Local_AI_Engine.Tests.Endpoints.Invocations       # 18s
  XE_Local_AI_Engine.Tests.Endpoints.Diagnostics.V1    # 18s
  XE_Local_AI_Engine.Tests.Coder                       # 17s
  XE_Local_AI_Engine.Tests.Endpoints.TutorialState     # 17s
  XE_Local_AI_Engine.Tests.Providers.Vllm              # 17s
  XE_Local_AI_Engine.Tests.Invocation                  # 16s
  XE_Local_AI_Engine.Tests.Endpoints.NodeBackups.V1    # 15s
  XE_Local_AI_Engine.Tests.Vllm                        # 15s
  XE_Local_AI_Engine.Tests.AgentHome                   # 13s
  XE_Local_AI_Engine.Tests.Hubs                        # 13s
  XE_Local_AI_Engine.Tests.BackgroundServices          # 13s
  XE_Local_AI_Engine.Tests.RateLimiting                # 12s
  XE_Local_AI_Engine.Tests.ExternalProviders           # 11s
  XE_Local_AI_Engine.Tests.Memory                      # 11s
  XE_Local_AI_Engine.Tests.Providers.HuggingFace       # 11s
  XE_Local_AI_Engine.Tests.Endpoints.Integrations.V1   # 10s
  XE_Local_AI_Engine.Tests.Endpoints.Vllm.V1           # 10s
)
# A namespace listed twice would be scheduled, and run, twice.
dup_heavy="$(printf '%s\n' "${HEAVY[@]}" | sort | uniq -d | paste -sd' ' -)"
if [[ -n "$dup_heavy" ]]; then
  echo "ERROR: HEAVY lists $dup_heavy more than once; each namespace must run once." >&2
  exit 1
fi
declare -A IS_HEAVY=()
ORDERED=()
for h in "${HEAVY[@]}"; do
  for ns in "${NAMESPACES[@]}"; do [[ "$ns" == "$h" ]] && { ORDERED+=("$h"); IS_HEAVY[$h]=1; }; done
done
for ns in "${NAMESPACES[@]}"; do [[ -z "${IS_HEAVY[$ns]:-}" ]] && ORDERED+=("$ns"); done

# TEST_GROUPS: pack the namespaces into N processes instead of one per namespace. WHY it exists:
# with coverage on, per-namespace batching pays the static-instrumentation start-up cost ~98 times,
# and that cost dominates on a slow runner. Measured 2026-08-23 on the 16-core box, coverage on,
# JOBS=4:
#   98 batches            1991 CPU-s   7:07 wall   868 MB/proc
#   TEST_GROUPS=8          830 CPU-s   3:12 wall  1557 MB/proc
#   TEST_GROUPS=4          684 CPU-s   2:43 wall  1532 MB/proc   <- four groups per CI leg:
#                                                                    TEST_GROUPS=16 over TEST_SHARD=i/4
#   one process, width 4   677 CPU-s   7:44 wall  7719 MB (one)
# TEST_GROUPS=4 costs the same CPU as a single process (the floor) while actually using the cores:
# 4.2x parallelism against 1.46x, because per-test host builds serialize behind the static
# HostStartupLock and width inside one process cannot escape it.
#
# The knob is TEST_GROUPS and NOT `GROUPS`: bash pre-populates GROUPS with the caller's group ids,
# so `${GROUPS:-}` is never empty (it reads 1000 here) and a `-n` test on it is always true. That
# bug made the per-namespace default unreachable on every machine, and as root — gid 0 — it built
# ZERO units and still reported "ALL NAMESPACE BATCHES GREEN". Hence the empty-unit guard below.
UNITS=()
if [[ -n "${TEST_GROUPS:-}" ]]; then
  # Validate before the packer: under `set -u` a non-numeric or zero value otherwise dies with an
  # unbound-variable trace instead of saying what is wrong.
  if [[ ! "$TEST_GROUPS" =~ ^[1-9][0-9]*$ ]]; then
    echo "ERROR: TEST_GROUPS must be a positive integer, got '$TEST_GROUPS'." >&2
    exit 1
  fi
  # Weights come from the `# NNs` comments on the HEAVY entries above — the same measurements that
  # order the list. Anything unlisted is short by construction, so it weighs 1.
  declare -A WEIGHT=()
  while read -r wns wsec; do WEIGHT[$wns]="$wsec"; done < <(
    sed -nE 's/^  ([A-Za-z0-9_.]+) +# *([0-9]+)s.*/\1 \2/p' "${BASH_SOURCE[0]}")
  (( ${#WEIGHT[@]} )) || echo "WARN: no weights parsed from the HEAVY list — packing degenerates to round-robin" >&2
  declare -a BIN_NS=() BIN_LOAD=() BIN_COUNT=() BIN_HEAD=()
  for ((g = 0; g < TEST_GROUPS; g++)); do BIN_NS[g]=""; BIN_LOAD[g]=0; BIN_COUNT[g]=0; BIN_HEAD[g]=""; done
  # LPT: ORDERED is already longest-first, so appending each to the lightest bin is the greedy pack.
  for ns in "${ORDERED[@]}"; do
    light=0
    for ((g = 1; g < TEST_GROUPS; g++)); do (( BIN_LOAD[g] < BIN_LOAD[light] )) && light=$g; done
    BIN_NS[light]="${BIN_NS[light]:+${BIN_NS[light]}|}$ns"
    BIN_LOAD[light]=$(( BIN_LOAD[light] + ${WEIGHT[$ns]:-1} ))
    BIN_COUNT[light]=$(( BIN_COUNT[light] + 1 ))
    # First in wins: ORDERED is longest-first, so the first namespace a bin gets is its heaviest.
    [[ -z "${BIN_HEAD[light]}" ]] && BIN_HEAD[light]="${ns#XE_Local_AI_Engine.Tests.}"
  done
  # Every shard packs the SAME bins from the same weights — the pack is deterministic — and then
  # keeps only its own stride. That is why the shards partition the module exactly once with no
  # cross-runner coordination.
  shard_groups=()
  for ((g = 0; g < TEST_GROUPS; g++)); do
    [[ -z "${BIN_NS[g]}" ]] && continue
    mark="  "
    if [[ -n "$SHARD_COUNT" ]] && (( g % SHARD_COUNT != SHARD_INDEX )); then
      mark="  skip"
    else
      if [[ -n "$SHARD_COUNT" ]]; then shard_groups+=("$g"); fi
      # Name the unit after its heaviest member so a FAILED line says something on its own.
      UNITS+=("group${g}[${BIN_HEAD[g]}+$(( BIN_COUNT[g] - 1 ))]"$'\t'"/*/(${BIN_NS[g]})/*/*")
    fi
    # Log EVERY bin with its members, including the ones this shard skips. The strides only
    # partition the module if all legs packed identically, and a leg that printed only its own bins
    # could not show a divergent pack at all — the difference is in the members, not the indices.
    echo "$mark group$g: weight=${BIN_LOAD[g]}s count=${BIN_COUNT[g]} => ${BIN_NS[g]//|/ }"
  done
  if [[ -n "$SHARD_COUNT" ]]; then
    echo ">> Shard $SHARD_INDEX/$SHARD_COUNT: running groups ${shard_groups[*]:-none} of $TEST_GROUPS."
  fi
  echo ">> Running ${#UNITS[@]} namespace groups (JOBS=$JOBS${COVERAGE_DIR:+, coverage+TRX -> $COVERAGE_DIR/<group>})…"
else
  for ns in "${ORDERED[@]}"; do UNITS+=("$ns"$'\t'"/*/${ns}/*/*"); done
  echo ">> Running namespace batches (JOBS=$JOBS${COVERAGE_DIR:+, coverage+TRX -> $COVERAGE_DIR/<namespace>})…"
fi
# A run that enrolled nothing must never reach the green summary — see the TEST_GROUPS note above.
if [[ ${#UNITS[@]} -eq 0 ]]; then
  echo "ERROR: no test units to run (TEST_GROUPS=${TEST_GROUPS:-unset}" \
       "TEST_SHARD=${TEST_SHARD:-unset} selected no groups)." >&2
  exit 1
fi

# The unit list is the authoritative count for anything downstream that has to check "one report
# per unit" — the workflow cannot infer it from nproc, since a group can be dropped when empty.
if [[ -n "${COVERAGE_DIR:-}" ]]; then
  mkdir -p "$COVERAGE_DIR"
  printf '%s\n' "${UNITS[@]%%$'\t'*}" >"$COVERAGE_DIR/units.txt"
fi

# Backpressure (header, "Backpressure"): room for one more batch is one batch allowance plus the kill floor.
LAUNCH_ROOM_MB="$(awk -v b="$XE_SIZING_BATCH_GB" -v f="$AVAIL_FLOOR" 'BEGIN { print int(b * 1024 + f) }')"
launch_room() { local mb; mb="$(mem_available_mb)"; [[ -z "$mb" ]] || (( mb >= LAUNCH_ROOM_MB )); }
running=0
for unit in "${UNITS[@]}"; do
  live="$(jobs -pr | wc -l)"
  if (( live > 0 )) && ! launch_room; then
    echo "   .. holding the next batch: MemAvailable $(mem_available_mb)MB < ${LAUNCH_ROOM_MB}MB" \
         "(one batch ${XE_SIZING_BATCH_GB} GB + AVAIL_FLOOR ${AVAIL_FLOOR}MB); waiting for memory or a batch to finish"
    while (( $(jobs -pr | wc -l) >= live )) && ! launch_room; do sleep 1; done
  fi
  run_ns "${unit%%$'\t'*}" "${unit#*$'\t'}" &
  running=$((running+1))
  if (( running >= JOBS )); then wait -n; running=$((running-1)); fi
done
wait

TOTAL_PASS=0; TOTAL_FAIL=0; TOTAL_SKIP=0; FAILED=(); RETRIED=(); PEAK_ALL=0
for unit in "${UNITS[@]}"; do
  ns="${unit%%$'\t'*}"
  rfile="$RESULTS_DIR/$ns.result"
  if [[ ! -f "$rfile" ]]; then FAILED+=("$ns(no-result)"); continue; fi
  # All eight fields run_ns writes and the newline, or the unit is red: a cut-short line totals nothing as zero.
  if ! read -r p f peak rc _dur sum cov s <"$rfile" \
      || ! [[ "$p $f $peak $rc $_dur $sum $cov $s" =~ ^[0-9]+\ [0-9]+\ [0-9]+\ ([0-9]+|oom)\ [0-9]+\ [a-z0-9-]+\ (0|1|lost)\ [0-9]+$ ]]; then
    FAILED+=("$ns(result-unreadable)"); continue
  fi
  TOTAL_PASS=$((TOTAL_PASS+p)); TOTAL_FAIL=$((TOTAL_FAIL+f)); TOTAL_SKIP=$((TOTAL_SKIP+s))
  [[ "$peak" -gt "$PEAK_ALL" ]] && PEAK_ALL="$peak"
  if [[ "$rc" == "oom" ]]; then
    FAILED+=("$ns(oom)")
  elif [[ "$f" -gt 0 ]]; then
    FAILED+=("$ns")
    [[ -f "$RESULTS_DIR/$ns.fails" ]] && sed "s/^/   [$ns] /" "$RESULTS_DIR/$ns.fails"
  elif [[ "$sum" == 0 ]]; then
    # No MTP run summary: the batch enrolled nothing or died before reporting. Never green.
    FAILED+=("$ns(no-summary,exit=$rc)")
  elif [[ "$sum" != 1 ]]; then
    # A summary missing a count, or one whose verdict and counts disagree (run_ns). Never green.
    FAILED+=("$ns($sum,exit=$rc)")
  elif [[ "$rc" != 0 ]]; then
    # A reporter/process error after partial successes must not read as green.
    FAILED+=("$ns(exit=$rc)")
  elif [[ "$p" -eq 0 ]]; then
    # A summary with nothing succeeded: every test skipped (a broken capability probe, say). Never green.
    echo "HOLLOW: all $s tests skipped in $ns (succeeded 0)" >&2
    FAILED+=("$ns(hollow)")
  elif [[ "$cov" == lost ]]; then
    FAILED+=("$ns(coverage-lost)")
  elif [[ "$cov" != 1 ]]; then
    FAILED+=("$ns(no-coverage-report)")
  fi
  [[ -f "$RESULTS_DIR/$ns.retried" ]] && RETRIED+=("$ns")
done

# Verify BEFORE the verdict: if the assemblies moved, there is no verdict to report.
if [[ -n "$GUARD_STATE" ]]; then
  if ! "$REPO/scripts/assembly-guard.sh" verify "$GUARD_STATE"; then
    echo "======================================================================"
    echo "RESULT VOID (pass=$TOTAL_PASS fail=$TOTAL_FAIL skip=$TOTAL_SKIP was measured against assemblies that changed)"
    exit 75
  fi
fi

echo "======================================================================"
echo "TOTAL: pass=$TOTAL_PASS fail=$TOTAL_FAIL skip=$TOTAL_SKIP  peakRSS(any batch)=$((PEAK_ALL/1024))MB"
(( ${#EXCLUDE_NAMESPACES[@]} == 0 )) || echo "(excluded, run by the caller: ${EXCLUDE_NAMESPACES[*]})"
# Printed on green runs too: how often the coverage loss strikes is the input for fixing it.
[[ ${#RETRIED[@]} -eq 0 ]] || echo "Coverage retried (lost hits on the first attempt): ${RETRIED[*]}"
if [[ ${#FAILED[@]} -gt 0 ]]; then echo "FAILED namespaces: ${FAILED[*]}"; exit 1; fi
echo "ALL NAMESPACE BATCHES GREEN"
