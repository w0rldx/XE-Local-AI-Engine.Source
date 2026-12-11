#!/usr/bin/env bash
# run-backend-tests.sh — THE local backend gate: one build, then every enrolled test project.
#
# Layers, top to bottom (each is a section below):
#   lock          re-runs itself through with-build-lock.sh unless the lock is already held
#   build         one Release build of the solution (skipped by NO_BUILD=1)
#   fail-fast     the Architecture namespace is listed here; its run starts with the lanes below, and the
#                 batched lane leaves that namespace to it
#   sizing        lib/test-sizing.sh turns free RAM into JOBS for the batched lane
#   lanes         concurrent: the Architecture run (red stops the other lanes and exits 1)
#                 | XE-Local-AI-Engine.Tests via run-tests-memory-safe.sh (which sources
#                 lib/test-sizing.sh too) | every other enrolled project via dotnet test --no-build
#                 | contracts via run-release-contract-tests.sh when scripts/, publish/ or workflows changed
#   history row   one line appended to <main checkout>/.tmp/gate-history.log, then the exit code
#
# Why not a solution-wide dotnet test
#   `dotnet test XE-Local-AI-Engine.slnx --max-parallel-test-modules 1` serializes the three test modules,
#   needed because MTP's default module width is Environment.ProcessorCount and
#   XE-Local-AI-Engine.Client.Persistence.Tests at TUnit's default in-process width (4 x CPU cores) peaks at
#   11.6 GB RSS. Serializing three modules to survive one unpinned module is the wrong trade: this script pins a
#   per-project width instead and then runs the modules CONCURRENTLY. The `siblings` leg of
#   .github/workflows/build-and-test.yml calls this script rather than carrying a second copy of it.
#
# The two lanes
#   * XE-Local-AI-Engine.Tests goes through scripts/run-tests-memory-safe.sh (namespace batches,
#     JOBS processes, PAR tests per process). It is the tool of record for that module on wall clock
#     and memory; `dotnet test` over it in one process is neither.
#   * Every OTHER test project enrolled from XE-Local-AI-Engine.slnx runs as a plain `dotnet test`
#     --no-build at its pinned width, each with its OWN --results-directory (MTP resolves
#     --coverage-output relative to it, so projects sharing one directory overwrite each other's
#     Cobertura report).
#   Both lanes run at the same time; every PID is waited on individually.
#   * A third lane, release-contract-tests, runs scripts/run-release-contract-tests.sh when the branch
#     touches scripts/, publish/ or .github/workflows/ — see "Release contract tests" below.
#
# Release contract tests
#   The scripts under scripts/, publish/ and .github/workflows/ are pinned by fake-host contract tests
#   that CI's release-contracts job runs, and a script change must not pass this gate and still turn
#   develop red. The gate therefore runs them as one more lane whenever anything under those three
#   directories differs from the merge-base of HEAD with develop (origin/develop when there is no local
#   develop): committed, staged, unstaged, deleted and untracked files all count, and a detached HEAD is
#   just HEAD. When that comparison cannot be made — no develop ref, a shallow clone without the
#   merge-base, not a git checkout — the lane RUNS and says why: not knowing is not a reason to skip.
#   Otherwise one ">> Release contract tests: skipped" line says why they did not run.
#   On a GitHub Actions runner (GITHUB_ACTIONS=true, set for every step) the lane is skipped: that
#   workflow runs them in its own release-contracts job and its `siblings` leg must not pay for them
#   twice. A plain CI variable is NOT enough — a developer shell may export one. The lane is independent of
#   NO_BUILD and --siblings-only (it tests scripts, not assemblies), runs unguarded, and gets an
#   environment scrubbed of this gate's own knobs so the fakes behave as they do in CI.
#   Measured on a 32-core dev box (2026-10-05): about 1.5 min of wall on its own, concurrent with the
#   test lanes, so it rarely lengthens the gate.
#
# Fail-fast: Architecture conventions first
#   After the build and before any lane, the Architecture namespace of XE-Local-AI-Engine.Tests is
#   listed (`--list-tests`): a filter that matches nothing fails here, "long lanes not run". The run
#   itself, under the assembly guard, is one more background process group started with the lanes, so
#   its ~40 s no longer sit between the build and the critical batched lane; it is waited on first and
#   judged in this shell. Red: the failing tests, their classes and one "RULE: <text>" line each (the
#   first sentence of the test's `/// <summary>`, else the class's, else "(no summary)") are printed with
#   "FAIL-FAST: Architecture conventions red; long lanes stopped", the lanes are stopped as a cancel
#   stops them (see "Cancellation"), their results are discarded so the history row has empty lanes as
#   before, and the gate exits 1. Under XE_TEST_PROFILE=low-memory the run stays serial, before any
#   lane ("long lanes not run"). Each test runs once: the batched lane gets the runner argument
#   `--exclude-namespace <Architecture namespace>` (run-tests-memory-safe.sh drops it, and exits 1 if it
#   enumerated no such namespace). That argument is the only exclusion: an XE_EXCLUDE_NAMESPACES a caller
#   exported is removed from the lane's environment, and the runner ignores it anyway. The pre-lane writes its
#   TRX where the batched lane's per-namespace TRX of that namespace went, <results>/XE-Local-AI-Engine.Tests/
#   <ns>/<ns>.trx, and its green pass/fail/skip are added to that lane's totals (the summary row and Tests=)
#   only when that TRX parses as a complete document whose results (each test once) match the run's passes and
#   skips with no failure, so the module's count and its per-test reports are the same as when the batched lane
#   ran the namespace itself. A run that counts a failure is red even when its host exited 0. They are added only to a lane that printed
#   its runner's own TOTAL line and is not a green lane with nothing passed (that one stays HOLLOW); a green
#   lane that gets no counts is red as Tests(no-architecture-counts) (EXIT 92). The pre-lane is not a row of
#   its own. Skipped with --siblings-only (no batched module), with XE_GATE_FAIL_FAST=0, with COVERAGE_DIR (the
#   instrumented runner owns the namespace, so it runs once and its coverage counts) and with TEST_SHARD (the
#   namespace stays in the runner's partition, so the shards together run it once); the batched lane then
#   runs the namespace as one of its batches.
#
# Count guard: every discovered test of the batched module ran
#   Before the lanes, the batched module's test host lists every test row it discovers (`--list-tests json`, no
#   filter, about a second) into a fresh <results root>/discovery.json.XXXXXX (mktemp; the progress line names it); a
#   listing that exits non-zero or holds no readable rows, each with its own UID, fails the gate there.
#   After the lanes, a batched lane that exited 0 with tests passed must have run pass+fail+skip == <n>, the
#   Architecture pre-lane's counts included. Any other total turns the lane red as Tests(count=<ran>/<n>) (EXIT
#   91): a test file whose namespace the runner did not enumerate, or a namespace --exclude-namespace dropped,
#   would otherwise pass unrun. Equal totals are then checked ID by ID against this run's reports (each unit's
#   <unit>/*.trx and TUnit sidecar <unit>/*.tunit-report.json under the lane's results directory, the pre-lane's
#   included; under COVERAGE_DIR only the units this run's runner listed in units.txt and finished, see lane_trx) by scripts/lib/trx_identities.py `check`, the reader CI's shard check
#   uses: the sidecars' raw test IDs must equal discovery's UIDs as a multiset, the TRX must hold as many results
#   under distinct IDs with the sidecars' pass/fail/skip, and those must equal the summary's with no failed or unknown
#   outcome. Otherwise the lane is red (EXIT 94) as Tests(trx=<rows matched>/<n>), or Tests(trx-outcomes=<p>/<f>/<s>)
#   when every row matched: one test run in another's place (twice, or a row of the same method with an ID never
#   discovered), a result without an ID, a failed result under a green summary, or a unit without its TRX or
#   sidecar would otherwise keep the total. A lane that exits 0 without its runner's TOTAL line and green verdict is red as
#   Tests(no-summary) (EXIT 90) before any of this; one whose summary counts a failed test is red as
#   Tests(failed=<f>) (EXIT 93), as is a sibling whose summary does (or says Failed!), whatever the host exited.
#   The runner's per-namespace filters partition the module exactly (no namespace filter matches a parent's or a
#   child's tests), so a surplus is a defect too. The listing and both checks are skipped with --siblings-only (no
#   batched module runs, nor Architecture anywhere) and under TEST_SHARD (a slice of the module by design; each CI
#   shard runs its Architecture share in the runner, uncounted against discovery).
#
# Shadow selector
#   When scripts/select-affected-tests.py exists and XE_GATE_SELECTOR_SHADOW is not 0, the instance that runs
#   the lanes calls it (`python3 -I -B`, so it writes no bytecode) once with --pre after the build, before any
#   test runs, with --repo, --state <this run's lane directory>/selector-shadow.json (a path no earlier run can
#   have left) and --run-id <pid>-<start epoch>. Only when that call exits 0 and the state exists does it call
#   --post after the history line, with the same --repo, --state and --run-id plus --results-root <results root>
#   --failed <every distinct failing test name the gate printed as <lane>:<name> (the lane without its
#   XE-Local-AI-Engine. prefix, or architecture for the pre-lane), comma-joined, the TRX-only ones included (see
#   "Known flakes"); failed= keeps only three, without the lane>, --incomplete <the lanes whose TRX hold fewer failed rows than their
#   summary counts, or none readable, or that left no summary count, or that a red Architecture pre-lane stopped or
#   discarded, comma-joined; omitted when none> and --gate-exit
#   <exit code>.
#   Both calls append to one fresh regular file, <results root>/selector-shadow.log.XXXXXX made by mktemp (none:
#   no shadow observation this run), opened inside `timeout -k 5 30`, so neither a planted FIFO or link nor a
#   hang can hold the gate. It only observes: a missing, failing or hanging selector changes neither the exit
#   code nor the history line.
#
# Gate history
#   Every run that got past argument parsing appends ONE tab-separated line to the MAIN checkout's
#   .tmp/gate-history.log (resolved like the build lock, so all worktrees share one file; never truncated):
#     <ISO time> <worktree real path or -> <tip> Tests=p/f/s Persistence=p/f/s Agent=p/f/s Cli=p/f/s
#     [<short>=p/f/s ...] Contracts=p/f/s|skipped scope=<scope> wall=<seconds> reason=<reason> skips=<slug:n,...>
#     unreported=<n> failed=<name,...|-> flakes=<name,...|-> ratchets=<Name:n,...> lanes=<lane:s,...>
#     red=<entry,...|-> lockwait=<seconds|-> unitsec=<seconds|-> exit=<code>
#   Twenty-one fields, exit= always last (scripts/squash-guard.sh keys on it; it reads the others by name, f[0..2]
#   by position), plus one <short>=p/f/s per enrolled sibling beyond the three canonical ones, after Cli= and sorted;
#   the short name is scripts/lib/gate-row-names.sh's (the last segment before .Tests). Enrolment exits 2 when two
#   enrolled paths share a short name (two of one file name included) or one takes a name that library reserves for a
#   fixed field or lane (Persistence, Agent and Cli only for their own projects). Rows before 2026-12-11 have no
#   such field, and twenty fields: no unitsec=. Rows before 2026-12-09 have eighteen: no red= or lockwait=.
#   Rows before 2026-11-26 have seventeen: no lanes=. Rows before 2026-10-28 have sixteen: no Cli=.
#   Rows before 2026-10-23 have twelve: no
#   unreported=, failed=, flakes= or ratchets=, and skips= carried the unreported count as "unreported:<n>". reason is ok on exit 0;
#   otherwise lock-timeout (69), contaminated (75), killed (130/143), build (Release build red), fail-fast
#   (Architecture pre-lane red), tests (a lane red, hollow or without a summary), setup (anything else).
#   skips groups every skipped test of the finished lanes by reason: a sibling's reason is the TUnit skip
#   text from its TRX, lowercased with non-alphanumerics folded to "-" and cut to 24 characters. Empty when
#   nothing was skipped or no lane finished. unreported counts the skips with no recorded reason, which is
#   every skip of the batched lane (its per-batch TRX are kept but not read for skip reasons).
#   failed holds up to three distinct failing test method names (parameters dropped) that the "FAILED TEST"
#   lines printed, flakes the scripts/known-flakes.txt entries they matched; "-" when none. ratchets counts
#   the entries of the five shrink-only XE-Local-AI-Engine.Tests/Architecture allowlists (DbContextUser,
#   PositionalRecord, Tuple, FilePlacement, CommentBudget; "-" for a missing file) in the tree at exit.
#   lanes holds the wall seconds of every lane that finished (the module name without its XE-Local-AI-Engine.
#   prefix, release-contract-tests, and architecture for the pre-lane), sorted by name; empty when none.
#   red names where a reason=tests run went red: every red lane as the FAILED lines name it, without the
#   XE-Local-AI-Engine. prefix and sorted (Tests(exit=1), Cli.Tests(no-summary), AI.Agent.Tests(hollow),
#   ...(no-result)), then the batched lane's flagged units from its runner's "FAILED namespaces:" line as
#   Tests/<namespace without XE_Local_AI_Engine.Tests.>, their own commas turned into "+" (Tests/Hosting(oom),
#   Tests/Ordinary(no-summary+exit=0)); at most six entries, then "+<n>" for the rest; "-" otherwise. The count
#   guard's reds are Tests(count=<ran>/<discovered>), Tests(trx=<matched>/<discovered>) and
#   Tests(trx-outcomes=<p>/<f>/<s>); a failure under a zero
#   exit is <lane>(failed=<f>). A sibling that exits 0 is green only on a summary with all four counts adding up and
#   its TRX of this run (gate-<run id>.trx, the run id <pid>-<start epoch>) with the same pass/fail/skip under
#   distinct test IDs; else it is red (EXIT 96) as
#   <lane>(incomplete-summary), (summary-mismatch), (trx-reports=0), (trx-outcomes=<p>/<f>/<s>) or
#   (trx-ids=<distinct>/<results>).
#   unitsec sums the batched lane's per-unit dur= seconds as its runner prints them (a unit's retry included), a
#   measure of the work without the lane's scheduling; "-" when that lane did not run, printed no TOTAL line or
#   printed no dur= line for a unit its units.txt lists (one it lost: an oom kill, a missing or unreadable result).
#   No verdict reads it.
#   lockwait is the whole seconds between this gate's start and the build lock being held ("-" with
#   NO_BUILD_LOCK or when the lock-holding instance was not started by this script); a run that never got the
#   lock (69, a cancel while waiting) records all its time there.
#   tip is HEAD when the lock was taken, before the build ("-" outside git), suffixed "+dirty" when the
#   tree had changes (untracked included) then and "+moved" when HEAD differed at exit; a suffixed tip
#   certifies nothing. scope is full only when this invocation built and ran every lane unsharded;
#   otherwise the first of no-build (NO_BUILD, or the build never ran), shard (TEST_SHARD/TEST_GROUPS),
#   siblings-only, contracts-skipped (the release contract lane was needed, by the diff or because it
#   could not be ruled out, but XE_GATE_CONTRACT_TESTS=skip or GITHUB_ACTIONS=true suppressed it;
#   Contracts= says skipped whether the lane was bypassed or simply not needed). The worktree is "-" (with a WARN) when its path holds a tab or newline.
#   A lane that did not run has an empty value (exit 69: all of them). wall counts from this process's
#   start under the lock; for 69 it is the time spent waiting. Ownership of the line: the unlocked
#   instance creates the acknowledgment file with mktemp, passes it as XE_GATE_HISTORY_ACK and is the only
#   process that ever removes it. The locked instance APPENDS "owned <pid>" to it and never removes or
#   truncates it, so an inherited XE_GATE_HISTORY_ACK naming someone else's file loses nothing. On exit,
#   signals included, the unlocked instance writes the line only when the file lacks that token (69, a
#   wrapper setup error, a cancel while waiting for the lock: exit=143 or 130, empty lanes). A locked
#   instance that cannot append the token says WARN and leaves the line to the unlocked one, which then
#   sees no token: one line either way, never two.
#   scripts/squash-guard.sh reads it.
#
# Known flakes
#   For every failing test name a red lane printed ("failed <name> (<duration>)"), the gate prints
#   "FAILED TEST: <name>", plus " [KNOWN FLAKE: <note>]" when scripts/known-flakes.txt lists it
#   (`name|date|note`, parameters ignored). The verdict is unchanged: nothing is skipped or retried.
#   The batched lane's log carries at most three failure lines per namespace (the runner's own cut), and a host may
#   print a header for only some failures, so every failed result in the red lane's TRX of this run (a sibling's
#   one report, the batched lane's per unit, the pre-lane's) whose method no console line named adds a
#   "FAILED TEST: <method>" line too.
#
# Locking — ONE lock for the whole gate, taken here
#   scripts/with-build-lock.sh cannot subdivide a critical section (see its "Re-entrancy" note), and
#   run-tests-memory-safe.sh takes the lock for its ENTIRE run, not just its build. So the siblings
#   could not take it too — they would block behind the runner until it finished and the two lanes
#   would be serial again. This script therefore re-execs ITSELF under the wrapper, exactly once, and
#   everything below runs inside that one lock: the runner sees XE_BUILD_LOCK_HELD and passes
#   through, and the sibling `dotnet test` processes are deliberately unwrapped. The lock's purpose
#   is unchanged — no OTHER shell builds or tests while this gate runs — and the parallelism inside
#   the lock is this script's own, which is the one thing the lock was never meant to police.
#
# Contamination guard
#   Each sibling runs under `scripts/assembly-guard.sh guard --test-bins`, which reports exit 75
#   (CONTAMINATED, result void, re-run) when a foreign build rewrites the assemblies mid-run. The
#   runner self-guards its own output tree, which is why it is invoked with NO_BUILD=1 and is NOT
#   wrapped in an outer guard (its own build would otherwise fall inside that window and trip 75
#   every time).
#   EXCEPTION — coverage mode: Microsoft.Testing.Extensions.CodeCoverage instruments STATICALLY on
#   Linux, rewriting the assemblies in the project's own output tree and restoring them at exit, so
#   the guard would report every coverage run as contaminated. With COVERAGE_DIR set the siblings
#   therefore run unguarded, which is also what CI did before this script existed (CI gives each leg
#   a dedicated runner, so there is no foreign build to catch). The consequence is real and local: in
#   a sibling coverage run an unwrapped concurrent build is NOT detected, so such a run has weaker
#   contamination detection than the plain gate. The build lock still covers every cooperating shell,
#   and the batched module's lane keeps its own guard.
#   The Architecture pre-lane guards only the batched module's own bin (`--root`, the tree the runner
#   snapshots for itself): it runs beside the siblings, which a --test-bins guard would also watch. It never
#   runs in coverage mode.
#
# Cancellation
#   In a terminal, Ctrl-C just works: the signal goes to the whole foreground process group, which is
#   the lock wrapper, this script and everything they have not put in a group of their own.
#   Non-interactively, signal this script's PROCESS GROUP, not its PID:
#
#     kill -TERM -- -"$(ps -o pgid= -p <pid> | tr -d ' ')"
#
#   A TERM to the PID alone hits the unlocked first instance of this script (it waits on the wrapper
#   only to record the line the locked one never owned; its TERM/INT/HUP trap runs only once the
#   foreground wrapper returns) or scripts/with-build-lock.sh, which has no trap: the wrapper dies, the lock
#   is released, and the locked instance and its lanes run on unsupervised. The wrapper is deliberately left
#   that way — it runs its command in the FOREGROUND, and six other scripts depend on that shape;
#   making it asynchronous so it could forward signals would silently set SIGINT and SIGQUIT to
#   ignored in every command it wraps, which is the POSIX rule for asynchronous commands.
#
#   However the signal arrives, the handler here terminates each lane's process GROUP (the Architecture
#   pre-lane's included), waits out a bounded grace period, escalates survivors to KILL and reaps them
#   before this script exits. The lock itself belongs to the wrapper, so it is released when the
#   wrapper exits, which in a group-wide signal is not ordered after the reap. That is accepted: a cancelled run has no verdict
#   to protect, and a dying test host only READS the assemblies a new lock holder might rewrite —
#   except under COVERAGE_DIR, where a killed host never restores the ones its instrumentation
#   rewrote, so a cancelled coverage run leaves that project's output tree to the next build.
#
# Version-manager shims
#   The Development sandbox tests bind the dotnet toolchain they resolve, and a mise shim resolves to the
#   mise binary, whose install root it rightly refuses to bind; the release contract tests run python3 and
#   node under an isolated HOME, where a mise shim cannot find its trust store and refuses. So when
#   `command -v` of dotnet, python3 or node resolves (readlink -f) to a file named mise, the instance that
#   runs the lanes asks that mise, from the repo root, for the real bin directories of every tool it
#   activates for this checkout (`mise bin-paths`), inserts each one that exists, in mise's order, right
#   before that shims directory on PATH (entries compared without trailing slashes; at the front if none matches), for the build and every
#   lane (the contract lane included), and says so in one ">> mise shims on PATH:" line. Before the shims,
#   not at the front: an ordinary tool placed earlier on PATH on purpose still wins. Those three tools, not "the shims directory is on PATH", decide: they are what the gate
#   and its lanes run, and a shim of any other tool alone changes nothing here. An inherited DOTNET_ROOT is
#   never consulted: it may name another SDK. No such shim, a failing `mise bin-paths` or one that lists no
#   existing directory, or an ordinary dotnet (CI's setup-dotnet) leaves PATH as it was. So does a PATH where every
#   listed directory already precedes the shims: run-tests-memory-safe.sh runs the same helper
#   (scripts/lib/mise-path.sh, xe_mise_tool_dirs_first) and stays silent on the PATH this gate hands it.
#
# Usage:
#   scripts/run-backend-tests.sh                     # build Release, then both lanes
#   XE_TEST_PROFILE=low-memory scripts/run-backend-tests.sh # serialize test lanes; width 1 unless overridden
#   NO_BUILD=1 scripts/run-backend-tests.sh          # skip the build (bin must be current)
#   scripts/run-backend-tests.sh --siblings-only     # skip the batched module (the CI `siblings` leg)
#   COVERAGE_DIR=/tmp/cov scripts/run-backend-tests.sh   # + Cobertura/TRX per project, unguarded
#
# Env knobs:
#   XE_TEST_PROFILE   unset: JOBS sized from free RAM (scripts/lib/test-sizing.sh), i.e.
#                     clamp(1, 16, 12 or 10, floor((MemAvailable − 5 − 4) / 1.0)) in GB, printed as a
#                     ">> Sizing:" line and exported to the runner; at JOBS=1 the sibling widths also
#                     drop to 1, but the lanes stay concurrent. low-memory: default JOBS=1, PAR=1
#                     and sibling width 1, and run every project lane sequentially. Explicit JOBS,
#                     PAR and XE_TEST_WIDTH_* values still win.
#   NO_BUILD          skip the Release build
#   NO_BUILD_LOCK     do NOT take the cross-process build lock (escape hatch; detection only)
#   COVERAGE_DIR      per-project Cobertura + TRX land under <COVERAGE_DIR>/<module>/ (a sibling's TRX named
#                     gate-<run id>.trx), and the batched module gets <COVERAGE_DIR>/XE-Local-AI-Engine.Tests/<unit>/
#                     from the runner. The tree is never cleared: each run reads only its own reports. A
#                     relative path is resolved against the directory you ran the script from.
#                     Unset: no coverage anywhere, and TRX under .tmp/backend-test-results/ (cleared
#                     first): <module>/ per sibling, XE-Local-AI-Engine.Tests/<unit>/<unit>.trx per batch
#                     of the batched module (the runner's TRX_DIR). Each lane's full
#                     console output is kept beside its reports as gate.log either way, and printed
#                     only when that lane fails.
#   JOBS, PAR         passed through to scripts/run-tests-memory-safe.sh
#   XE_GATE_CONTRACT_TESTS  run: always run the release contract tests; skip: never run them (one line
#                     says so; history records scope=contracts-skipped when the diff needed them); unset or auto: decide from the diff against develop, skip when GITHUB_ACTIONS=true.
#   XE_GATE_FAIL_FAST  0: skip the Architecture pre-lane (see "Fail-fast"); unset or anything else runs it.
#   XE_GATE_SELECTOR_SHADOW  0: never call the shadow selector (see "Shadow selector"); otherwise it is called
#                     when the script exists.
#   XE_GATE_CANCEL_GRACE  seconds a lane may take to wind down after TERM before it is killed
#                     outright (default 15; a whole number, 0 to skip straight to KILL)
#   XE_TEST_WIDTH_DEFAULT             --maximum-parallel-tests for a sibling (default 8)
#   XE_TEST_WIDTH_<Project>           per-project override; <Project> is the project name without the
#                                     XE-Local-AI-Engine. prefix, with . and - replaced by _
#                                     (XE_TEST_WIDTH_Client_Persistence_Tests, XE_TEST_WIDTH_AI_Agent_Tests).
#                                     Client.Persistence.Tests defaults to 4: measured fastest on a
#                                     32-core box (102 s / 2.7 GB) against a much larger default width.
#                                     Values above 8 are clamped to 8 by each assembly's own
#                                     [ParallelLimiter] (AssemblyParallelLimit.cs), silently.
#
# Exit codes:
#   0    — every project green
#   1    — one or more projects failed (by exit code or by a failed count), produced no MTP run summary, or
#          succeeded nothing (HOLLOW: all skipped), the batched lane failed its count guard, or the Architecture
#          pre-lane was red (FAIL-FAST) or matched nothing
#   2    — usage error / nothing enrolled / two enrolled projects the history row cannot name apart
#   69   — could not acquire the build lock (from with-build-lock.sh); nothing was run
#   75   — CONTAMINATED: assemblies changed under a run; the result is void, re-run it. Never a
#          red and never a green.
#   Precedence when several apply: 75 from any source (a lane or the Architecture guard) > a cancel
#   (130/143) > the Architecture fail-fast red > a lane red, hollow or without a summary.
set -uo pipefail

# Resolved BEFORE the cd below, because $BASH_SOURCE is whatever spelling the caller used: after the
# cd, re-exec'ing a relative one would look for it under the repo root and die there. Every relative
# invocation — `./run-backend-tests.sh` from scripts/, or any path from another directory — depends
# on this line. realpath: through a symlink, "this checkout" is the one the real file lives in.
SELF="$(realpath "${BASH_SOURCE[0]}")"
REPO="$(cd "$(dirname "$SELF")/.." && pwd)"
# This gate decides from, builds and tests THIS checkout; a caller's GIT_DIR, GIT_WORK_TREE or private
# GIT_INDEX_FILE must steer none of it, nor anything it starts (scripts/lib/git-env.sh). Mandatory:
# without it the gate would run unsanitized.
# shellcheck source=scripts/lib/git-env.sh
source "$REPO/scripts/lib/git-env.sh" \
  || { echo "ERROR: cannot load $REPO/scripts/lib/git-env.sh — copy scripts/lib/ along with this script." >&2; exit 2; }
xe_drop_git_repo_env

usage() { sed -n '2,/^set -uo/p' "${BASH_SOURCE[0]}" | sed 's/^# \{0,1\}//; $d'; }

SIBLINGS_ONLY=""
while [[ $# -gt 0 ]]; do
  case "$1" in
    --siblings-only) SIBLINGS_ONLY=1; shift ;;
    --help|-h)       usage; exit 0 ;;
    *) echo "ERROR: unknown argument '$1' (see --help)." >&2; exit 2 ;;
  esac
done

# Gate history (see the header). The lock library resolves the MAIN checkout's .tmp from any worktree.
# shellcheck source=scripts/lib/build-lock-common.sh
source "$REPO/scripts/lib/build-lock-common.sh" || exit 2
# The row's field names, shared with scripts/squash-guard.sh.
# shellcheck source=scripts/lib/gate-row-names.sh
source "$REPO/scripts/lib/gate-row-names.sh" || exit 2
GATE_T0=$EPOCHSECONDS
# Cleared while the locked child instance owns the line; set again when the child never acknowledged it.
GATE_HISTORY_OWNER=1
# Initialised before the trap: an inherited LANE_DIR must never be the directory the trap deletes. Only
# the mktemp below sets it. GATE_TIP and GATE_BUILT are set by the locked instance; GATE_ACK by the
# unlocked one while it waits on the wrapper.
LANE_DIR=""
GATE_TIP=""
GATE_BUILT=""
GATE_ACK=""
CONTRACT_BYPASSED=""
# Failing test method names, and the known-flakes entries they matched (print_failed_tests).
GATE_FAILED=()
GATE_FLAKES=()
# The same names as <lane>:<name>, so the shadow selector places each among its own lane's tests.
GATE_FAILED_AT=()
# The lanes whose failure names may be incomplete (print_failed_tests), for the shadow selector only.
GATE_INCOMPLETE=()
# The red lanes as the summary names them, plus the batched lane's flagged units (red=; see "Gate history").
GATE_RED=()
# Seconds this run waited for the build lock; "-" when it took none or cannot tell (lockwait=).
GATE_LOCKWAIT=-
# The shadow selector's state file once THIS run's --pre published it, and its fresh log (see "Shadow selector").
SELECTOR_STATE=""
SELECTOR_LOG=""
# This run's id: the shadow selector's --run-id and the name of each sibling's TRX (run_sibling).
GATE_RUN_ID="$$-$GATE_T0"
# The sibling test projects by module name, filled once enrolment passed; the row writes one field per entry.
declare -A MODULE_PROJECTS=()
# "p/f/s" of a finished lane, empty when it did not run. CONTRACT_* exist only once the locked instance
# has reached them, hence the defaults.
history_lane() {
  local p f rc dur s
  [[ -n "${LANE_DIR:-}" && -f "$LANE_DIR/$1.result" ]] || return 0
  read -r p f rc dur s <"$LANE_DIR/$1.result"
  printf '%s/%s/%s' "$p" "$f" "$s"
}
# "<slug>:<count>,..." over every finished lane, from each sibling's TRX (run_sibling).
history_skips() {
  [[ -n "${LANE_DIR:-}" && -d "$LANE_DIR" ]] || return 0
  cat "$LANE_DIR"/*.skips 2>/dev/null | sort | uniq -c | awk '{ printf "%s%s:%s", (NR > 1 ? "," : ""), $2, $1 }'
}
# The skips of every finished lane that no TRX names a reason for (the batched lane's TRX are not read).
history_unreported() {
  local r s n=0
  [[ -n "${LANE_DIR:-}" && -d "$LANE_DIR" ]] || { echo 0; return 0; }
  for r in "$LANE_DIR"/*.result; do
    [[ -f "$r" ]] || continue
    read -r _ _ _ _ s <"$r"
    s="${s:-0}"
    [[ -f "${r%.result}.skips" ]] && s=$((s - $(wc -l <"${r%.result}.skips")))
    (( s > 0 )) && n=$((n + s))
  done
  echo "$n"
}
# "\t<short name>=p/f/s" per enrolled sibling beyond the canonical Persistence, Agent and Cli, sorted by name.
history_more_siblings() {
  local module short
  for module in "${!MODULE_PROJECTS[@]}"; do
    short="$(xe_gate_short_name "$module")"
    case "$short" in Persistence|Agent|Cli) continue ;; esac
    printf '\t%s=%s\n' "$short" "$(history_lane "$module")"
  done | LC_ALL=C sort | tr -d '\n'
}
# Up to <max> (0: every one) distinct names from the other arguments, comma-joined; "-" when there are none.
history_names() {
  local max="$1" names; shift
  names="$(printf '%s\n' "$@" | tr '\t,' '  ' | awk -v max="$max" 'NF && !seen[$0]++ && (!max || ++n <= max)' | paste -sd, -)"
  echo "${names:--}"
}
# "<Name>:<entries>,..." for the shrink-only Architecture allowlists: non-blank lines not starting with "#",
# as their tests count them; "-" for a missing file.
history_ratchets() {
  local name file n out=""
  for name in DbContextUser PositionalRecord Tuple FilePlacement CommentBudget; do
    file="$REPO/XE-Local-AI-Engine.Tests/Architecture/${name}Allowlist.txt"
    n=-
    [[ -f "$file" ]] && n="$(grep -cvE '^[[:space:]]*(#|$)' "$file")"
    out+="${out:+,}$name:$n"
  done
  echo "$out"
}
# "<lane>:<seconds>,..." for every finished lane (see "Gate history").
history_walls() {
  local r dur out=""
  [[ -n "${LANE_DIR:-}" && -d "$LANE_DIR" ]] || return 0
  for r in "$LANE_DIR"/*.result; do
    [[ -f "$r" ]] || continue
    read -r _ _ _ dur _ <"$r"
    r="$(basename "$r" .result)"
    out+="${out:+,}${r#XE-Local-AI-Engine.}:$dur"
  done
  [[ -f "$LANE_DIR/architecture.wall" ]] && out+="${out:+,}architecture:$(<"$LANE_DIR/architecture.wall")"
  printf '%s' "$out" | tr ',' '\n' | LC_ALL=C sort | paste -sd, -
}
# The batched lane's unit seconds (run_batched_module), "-" when it did not run or left no runner summary.
history_unitsec() {
  [[ -n "${LANE_DIR:-}" && -f "$LANE_DIR/${BATCHED_MODULE:-}.unitsec" ]] || { echo -; return 0; }
  cat "$LANE_DIR/$BATCHED_MODULE.unitsec"
}
# Up to six red= entries, comma-joined, then "+<n>" for the rest; "-" when there are none.
history_red() {
  local out
  (( $# )) || { echo -; return 0; }
  out="$(printf '%s\n' "${@:1:6}" | tr '\t,' ' +' | paste -sd, -)"
  (( $# <= 6 )) || out+=",+$(( $# - 6 ))"
  echo "$out"
}
# Best effort and silent: its output goes to SELECTOR_LOG, opened inside the timed process so not even the open can
# outlast the 30 s; a hang is killed. The caller decides what its status means; it never reaches the exit or the row.
selector_shadow() {
  # shellcheck disable=SC2016 # expanded by the inner bash, which opens the log
  timeout -k 5 30 bash -c 'exec >>"$1" 2>&1 </dev/null || exit 3; shift; exec "$@"' selector-shadow "$SELECTOR_LOG" \
    python3 -I -B "$REPO/scripts/select-affected-tests.py" --repo "$REPO" "$@"
}
# Set just before the exits that a bare exit code cannot tell apart (all three are 1); see "Gate history".
GATE_REASON=""
gate_history_on_exit() {
  local rc=$? file sha now contracts scope reason failed lockwait="$GATE_LOCKWAIT" worktree="$REPO"
  # The unlocked instance owns the line unless the locked one appended its token (see "Gate history").
  if [[ -n "$GATE_ACK" ]] && ! grep -q '^owned ' "$GATE_ACK" 2>/dev/null; then GATE_HISTORY_OWNER=1; fi
  if [[ -n "$GATE_HISTORY_OWNER" ]]; then
    file="$(dirname "$(build_lock_shared_path "$REPO/scripts")")/gate-history.log"
    now="$(git -C "$REPO" rev-parse HEAD 2>/dev/null)" || now=""
    # The unlocked instance never captured a tip (nothing ran under it): HEAD now, for information only.
    sha="${GATE_TIP:-${now:--}}"
    [[ -n "$GATE_TIP" && "${GATE_TIP%%+*}" != - && "${GATE_TIP%%+*}" != "$now" ]] && sha+="+moved"
    if [[ -n "${NO_BUILD:-}" || -z "$GATE_BUILT" ]]; then scope=no-build
    elif [[ -n "${TEST_SHARD:-}${TEST_GROUPS:-}" ]]; then scope=shard
    elif [[ -n "$SIBLINGS_ONLY" ]]; then scope=siblings-only
    elif [[ -n "$CONTRACT_BYPASSED" ]]; then scope="contracts-skipped"
    else scope=full; fi
    if [[ "$worktree" == *[$'\t\n']* ]]; then
      echo "WARN: worktree path holds a tab or newline; gate history records it as '-'." >&2
      worktree="-"
    fi
    contracts="$(history_lane release-contract-tests)"
    [[ -n "${CONTRACT_WHY:-}" && -z "${CONTRACT_LANE:-}" ]] && contracts=skipped
    case "$rc" in
      0)       reason=ok ;;
      69)      reason=lock-timeout ;;
      75)      reason=contaminated ;;
      130|143) reason=killed ;;
      *)       reason="${GATE_REASON:-setup}" ;;
    esac
    # The unlocked instance writes only for a run the locked one never started: all its time went to the lock.
    [[ -z "$GATE_ACK" ]] || lockwait=$((EPOCHSECONDS - GATE_T0))
    failed="$(history_names 3 ${GATE_FAILED[@]+"${GATE_FAILED[@]}"})"
    mkdir -p "$(dirname "$file")" && printf '%s\t%s\t%s\tTests=%s\tPersistence=%s\tAgent=%s\tCli=%s%s\tContracts=%s\tscope=%s\twall=%s\treason=%s\tskips=%s\tunreported=%s\tfailed=%s\tflakes=%s\tratchets=%s\tlanes=%s\tred=%s\tlockwait=%s\tunitsec=%s\texit=%s\n' \
      "$(date -Iseconds)" "$worktree" "$sha" "$(history_lane XE-Local-AI-Engine.Tests)" \
      "$(history_lane XE-Local-AI-Engine.Client.Persistence.Tests)" "$(history_lane XE-Local-AI-Engine.AI.Agent.Tests)" \
      "$(history_lane XE-Local-AI-Engine.Cli.Tests)" "$(history_more_siblings)" "$contracts" "$scope" "$((EPOCHSECONDS - GATE_T0))" "$reason" "$(history_skips)" "$(history_unreported)" \
      "$failed" "$(history_names 3 ${GATE_FLAKES[@]+"${GATE_FLAKES[@]}"})" \
      "$(history_ratchets)" "$(history_walls)" "$(history_red ${GATE_RED[@]+"${GATE_RED[@]}"})" "$lockwait" "$(history_unitsec)" "$rc" >>"$file" \
      || echo "WARN: could not append to $file" >&2
  fi
  # Every failing name, not the row's three: the hook judges coverage from all of them.
  [[ -z "$SELECTOR_STATE" ]] \
    || selector_shadow --post --state "$SELECTOR_STATE" --run-id "$GATE_RUN_ID" --results-root "$RESULTS_ROOT" \
      --failed "$(history_names 0 ${GATE_FAILED_AT[@]+"${GATE_FAILED_AT[@]}"})" \
      ${GATE_INCOMPLETE[@]+--incomplete "$(printf '%s\n' "${GATE_INCOMPLETE[@]}" | LC_ALL=C sort -u | paste -sd, -)"} \
      --gate-exit "$rc" || true
  [[ -z "$LANE_DIR" ]] || rm -rf "$LANE_DIR"
  [[ -z "$GATE_ACK" ]] || rm -f "$GATE_ACK"
}
trap gate_history_on_exit EXIT
# A signal must run the EXIT trap, or a cancel while waiting for the lock records nothing. The locked
# instance replaces these with its lane-cancelling handlers once it has lanes (see "Cancellation").
trap 'exit 130' INT
trap 'exit 143' TERM HUP
# The locked instance owns the line from here on: acknowledge it to the unlocked one by APPENDING a
# token, never by removing the file (it may be inherited), and keep the variable from what it starts.
if [[ -n "${XE_BACKEND_GATE_LOCKED:-}" && -n "${XE_GATE_HISTORY_ACK:-}" ]]; then
  if [[ -f "$XE_GATE_HISTORY_ACK" && -w "$XE_GATE_HISTORY_ACK" ]] \
    && printf 'owned %s\n' "$$" >>"$XE_GATE_HISTORY_ACK" 2>/dev/null; then :
  else
    echo "WARN: cannot write the gate-history acknowledgment $XE_GATE_HISTORY_ACK; the unlocked instance records this run." >&2
    GATE_HISTORY_OWNER=""
  fi
fi
unset XE_GATE_HISTORY_ACK
# The unlocked instance's start, so the locked one can record how long the lock took (lockwait=).
if [[ -n "${XE_BACKEND_GATE_LOCKED:-}" && "${XE_GATE_LOCK_REQUESTED:-}" =~ ^[0-9]+$ ]] \
  && (( XE_GATE_LOCK_REQUESTED <= GATE_T0 )); then
  GATE_LOCKWAIT=$((GATE_T0 - XE_GATE_LOCK_REQUESTED))
fi
unset XE_GATE_LOCK_REQUESTED

# Resolve a caller-relative COVERAGE_DIR while the caller's directory is still current, then work
# from THIS checkout: `dotnet test` is handed a solution-relative project path and assembly-guard
# derives its roots from the current directory, so running this script from another checkout would
# otherwise build here and test there — and report that mixture as green.
if [[ -n "${COVERAGE_DIR:-}" && "$COVERAGE_DIR" != /* ]]; then
  COVERAGE_DIR="$PWD/$COVERAGE_DIR"
  export COVERAGE_DIR
fi
cd "$REPO" || { echo "ERROR: cannot enter the repository root $REPO." >&2; exit 2; }

LOW_MEMORY=""
case "${XE_TEST_PROFILE:-}" in
  "") ;;
  low-memory)
    LOW_MEMORY=1
    export JOBS="${JOBS:-1}"
    export PAR="${PAR:-1}"
    export XE_TEST_WIDTH_DEFAULT="${XE_TEST_WIDTH_DEFAULT:-1}"
    ;;
  *) echo "ERROR: XE_TEST_PROFILE must be 'low-memory' or unset, got '${XE_TEST_PROFILE}'." >&2; exit 2 ;;
esac

# Take the lock once, for the whole gate — see "Locking" above. Re-exec rather than lock inline so
# the wrapper can close the lock fd in this child: MSBuild's node-reuse daemons would otherwise
# inherit it and hold it idle for ~15 minutes (with-build-lock.sh, "THE FD-INHERITANCE TRAP").
# The guard is OUR OWN marker, not XE_BUILD_LOCK_HELD: that variable names one specific lock file,
# and deciding whether it is the lock we want is the wrapper's job — it exec's straight through for
# the same file and acquires properly for a different one. Reading it here would skip a lock the
# wrapper would have taken, and a marker inherited from a dead holder would skip locking entirely.
# Run, not exec: only this instance can record a run the locked one never started (69, or a wrapper
# setup error), which it knows from the acknowledgment file still being there.
if [[ -z "${XE_BACKEND_GATE_LOCKED:-}" && -z "${NO_BUILD_LOCK:-}" ]]; then
  GATE_ACK="$(mktemp)" || { echo "ERROR: cannot create the gate-history acknowledgment file." >&2; exit 2; }
  export XE_BACKEND_GATE_LOCKED=1 XE_GATE_HISTORY_ACK="$GATE_ACK" XE_GATE_LOCK_REQUESTED="$GATE_T0"
  GATE_HISTORY_OWNER=""
  "$REPO/scripts/with-build-lock.sh" -- "$SELF" ${SIBLINGS_ONLY:+--siblings-only}
  exit
fi

# The tip this run certifies: taken under the lock, before the build. See "Gate history". A status that
# fails (corrupt index, unreadable tree) proves nothing clean, so it marks the tip dirty.
if GATE_TIP="$(git -C "$REPO" rev-parse HEAD 2>/dev/null)"; then
  if ! gate_status="$(git -C "$REPO" status --porcelain --untracked-files=all 2>/dev/null)"; then
    echo "WARN: git status failed; gate history records the tip as +dirty." >&2
    GATE_TIP+="+dirty"
  elif [[ -n "$gate_status" ]]; then
    GATE_TIP+="+dirty"
  fi
else
  GATE_TIP="-"
fi

SLN="$REPO/XE-Local-AI-Engine.slnx"
BATCHED_MODULE="XE-Local-AI-Engine.Tests"
RESULTS_ROOT="${COVERAGE_DIR:-$REPO/.tmp/backend-test-results}"

# The Development sandbox refuses a toolchain it cannot bind, and a mise shim canonicalizes to mise's own
# binary (see "Version-manager shims"). Here, under the lock, so it logs once.
# shellcheck source=scripts/lib/mise-path.sh
source "$REPO/scripts/lib/mise-path.sh"
xe_mise_tool_dirs_first "$REPO"

# Stale MSBuild worker nodes carry a deleted NUGET_PACKAGES across worktrees (NU5037 / CS0006 on a
# branch that is fine) — AGENTS.md "Validation". Exported for the build AND for every `dotnet test`,
# which still evaluates the project.
export MSBUILDDISABLENODEREUSE=1
export NUGET_PACKAGES="${NUGET_PACKAGES:-$HOME/.nuget/packages}"
# Telemetry is overhead in every test process and no verdict reads it. The runner sets the same pair for
# callers that start it directly.
export TESTINGPLATFORM_TELEMETRY_OPTOUT=1 DOTNET_CLI_TELEMETRY_OPTOUT=1

# Auto-enrolment from the solution, same rule as the workflow: every *.Tests[.X] project except the
# E2E suite (Playwright browsers + an SPA build; it has its own opt-in runner). Separators normalized to "/", so a
# Windows-written path keys MODULE_PROJECTS (and so width_for) by its file name.
mapfile -t TEST_PROJECTS < <(
  grep -oE 'Project Path="[^"]*"' "$SLN" \
    | sed -E 's/Project Path="([^"]*)"/\1/; s#\\#/#g' \
    | grep -E '\.Tests(\.[A-Za-z0-9]+)*\.csproj$' \
    | grep -v 'E2ETests' \
    | sort)
if [[ "${#TEST_PROJECTS[@]}" -eq 0 ]]; then
  echo "ERROR: zero test projects discovered in $SLN." >&2
  exit 2
fi

# Checked on the enrolled paths before they are keyed by file name below, where a second path of one name would vanish.
if ! name_conflicts="$(xe_gate_row_name_conflicts "${TEST_PROJECTS[@]}")"; then
  echo "ERROR: the gate-history row cannot name every enrolled test project apart (scripts/lib/gate-row-names.sh);" \
       "rename the project:" >&2
  echo "  ${name_conflicts//$'\n'/$'\n'  }" >&2
  exit 2
fi
for project in "${TEST_PROJECTS[@]}"; do
  MODULE_PROJECTS["$(basename "$project" .csproj)"]="$project"
done
# The batched module is this gate's first lane, so its disappearance from the solution must be loud:
# otherwise it would silently become one more plain `dotnet test` in the sibling loop.
if [[ -z "${MODULE_PROJECTS[$BATCHED_MODULE]:-}" ]]; then
  echo "ERROR: $BATCHED_MODULE is not enrolled from $SLN." >&2
  exit 2
fi
unset 'MODULE_PROJECTS[$BATCHED_MODULE]'
if [[ "${#MODULE_PROJECTS[@]}" -eq 0 ]]; then
  echo "ERROR: no sibling test projects left after excluding $BATCHED_MODULE." >&2
  exit 2
fi
printf 'Enrolled test project: %s\n' "${TEST_PROJECTS[@]}"

# Per-project in-process width. The default is deliberately NOT TUnit's (4 x CPU cores, over a hundred on a
# many-core machine): Client.Persistence.Tests at that width measured 6:08 wall / 11.6 GB RSS, against
# 102 s / 2.7 GB at width 4. The Tests and Client.Persistence.Tests assemblies also carry an assembly-level
# [ParallelLimiter] of 8 (AssemblyParallelLimit.cs) so a bare host run without this flag cannot exceed
# it; the width here is the narrower of the two.
width_for() {
  local module="$1" key var value
  key="${module#XE-Local-AI-Engine.}"; key="${key//[.-]/_}"
  var="XE_TEST_WIDTH_${key}"
  value="${!var:-}"
  if [[ -z "$value" ]]; then
    case "$module" in
      *.Client.Persistence.Tests) value="${XE_TEST_WIDTH_DEFAULT:-4}" ;;
      *)                          value="${XE_TEST_WIDTH_DEFAULT:-8}" ;;
    esac
  fi
  if [[ ! "$value" =~ ^[1-9][0-9]*$ ]]; then
    echo "ERROR: width for $module must be a positive integer, got '$value' (from \$$var or \$XE_TEST_WIDTH_DEFAULT)." >&2
    return 2
  fi
  printf '%s' "$value"
}

# Own directory, so clearing it cannot touch a caller's coverage tree. Cleared BEFORE the build so the
# gate's own progress lines have a home from the first one on.
[[ -n "${COVERAGE_DIR:-}" ]] || rm -rf "$RESULTS_ROOT"
mkdir -p "$RESULTS_ROOT"

# Phase lines go to the console AND $RESULTS_ROOT/gate.log, which scripts/build-lock-status.sh reads so
# a shell waiting on the lock can see which phase this gate is in.
progress() { echo "$*"; echo "$*" >>"$RESULTS_ROOT/gate.log"; }

# Decided BEFORE the build, so a bad override fails without spending one. Sets CONTRACT_LANE to the
# lane name when the release contract tests run — see "Release contract tests" in the header.
CONTRACT_LANE=""
# Removed from the contract lane's environment. The contract tests drive fake copies of this gate, its
# runner and the guard scripts, which read the same knobs: inherited, a JOBS exported by the sizing
# step, a COVERAGE_DIR, a TEST_SHARD or a guard override would change what they select and assert.
# Every knob this gate, scripts/run-tests-memory-safe.sh, scripts/lib/test-sizing.sh and the lock
# wrapper's timeout document, this gate's and scripts/openapi-live-check.sh's lock markers, and (by prefix) the per-project widths,
# the sizing inputs and scripts/openapi-live-check.sh's overrides. XE_BUILD_LOCK_HELD and
# BUILD_LOCK_FILE stay, as a pair: a fake that falls back to the default lock file must pass through
# the lock this gate holds rather than wait on it. MSBUILDDISABLENODEREUSE and NUGET_PACKAGES stay
# too: the fakes never build. CI and GITHUB_ACTIONS stay: the release-contracts job runs these same tests
# with both set, so each test must already be immune to them (and is validated that way); scrubbing them
# here would hide a test that is not. scripts/tests/run-backend-tests.test.sh reads both lists from here.
CONTRACT_LANE_SCRUB=(
  JOBS PAR AVAIL_FLOOR TEST_GROUPS TEST_SHARD XE_TEST_PROFILE NO_BUILD NO_BUILD_LOCK NO_GUARD COVERAGE_DIR TRX_DIR
  BUILD_LOCK_TIMEOUT XE_GATE_CANCEL_GRACE XE_GATE_CONTRACT_TESTS XE_GATE_FAIL_FAST XE_BACKEND_GATE_LOCKED
  XE_OPENAPI_LIVE_LOCKED XE_GATE_SELECTOR_SHADOW
)
CONTRACT_LANE_SCRUB_PREFIXES=(XE_TEST_WIDTH_ XE_SIZING_ OPENAPI_LIVE_)
# Reads THIS checkout: the repository-selection variables were dropped at the top, and the gate has
# already cd'd to its repository root.
contract_paths_touched() {
  local full ref base changed untracked
  local -a contract_dirs=(scripts publish .github/workflows)
  # Full refnames: a bare `develop` resolves a TAG named develop before the branch.
  for full in refs/heads/develop refs/remotes/origin/develop; do
    git rev-parse --verify -q "$full^{commit}" >/dev/null 2>&1 || continue
    ref="${full#refs/heads/}"; ref="${ref#refs/remotes/}"
    if ! base="$(git merge-base HEAD "$full" 2>/dev/null)"; then
      CONTRACT_WHY="no merge-base of HEAD with $ref (shallow clone?), so a script change cannot be ruled out"
      return 0
    fi
    # Against the working tree, not HEAD: uncommitted edits count. --no-renames lists both sides of a
    # rename, so a script moved OUT of scripts/ still counts. git does the matching through the
    # pathspec: its output quotes unusual names ("scripts/caf\303\251.sh"), so it is only ever
    # tested for emptiness and shown, never parsed.
    if ! changed="$(git diff --name-only --no-renames "$base" -- "${contract_dirs[@]}" 2>/dev/null)" \
        || ! untracked="$(git ls-files --others --exclude-standard -- "${contract_dirs[@]}" 2>/dev/null)"; then
      CONTRACT_WHY="git could not list the changes since $ref, so a script change cannot be ruled out"
      return 0
    fi
    CONTRACT_WHY="${changed:-$untracked}"
    CONTRACT_WHY="${CONTRACT_WHY%%$'\n'*}"
    [[ -n "$CONTRACT_WHY" ]] && { CONTRACT_WHY="$CONTRACT_WHY changed since the merge-base with $ref"; return 0; }
    CONTRACT_WHY="nothing under scripts/, publish/ or .github/workflows/ changed since the merge-base with $ref"
    return 1
  done
  CONTRACT_WHY="no develop or origin/develop ref, so a script change cannot be ruled out"
  return 0
}
# A skip that the diff (or not knowing it) says was needed is a bypass: history records it as
# scope=contracts-skipped, so the squash guard cannot read it as full.
case "${XE_GATE_CONTRACT_TESTS:-auto}" in
  run)  CONTRACT_LANE=release-contract-tests; CONTRACT_WHY="forced by XE_GATE_CONTRACT_TESTS=run" ;;
  skip)
    contract_paths_touched && CONTRACT_BYPASSED=1
    CONTRACT_WHY="XE_GATE_CONTRACT_TESTS=skip" ;;
  auto)
    if [[ "${GITHUB_ACTIONS:-}" == "true" ]]; then
      contract_paths_touched && CONTRACT_BYPASSED=1
      CONTRACT_WHY="GITHUB_ACTIONS=true; that workflow runs them in its own release-contracts job"
    elif contract_paths_touched; then
      CONTRACT_LANE=release-contract-tests
    fi ;;
  *) echo "ERROR: XE_GATE_CONTRACT_TESTS must be run, skip or auto, got '${XE_GATE_CONTRACT_TESTS}'." >&2; exit 2 ;;
esac
if [[ -n "$CONTRACT_LANE" ]]; then
  progress ">> Release contract tests: will run ($CONTRACT_WHY)"
else
  progress ">> Release contract tests: skipped ($CONTRACT_WHY; XE_GATE_CONTRACT_TESTS=run forces them)"
  [[ -z "$CONTRACT_BYPASSED" ]] \
    || progress ">> Release contract tests were needed by this diff: history records scope=contracts-skipped"
fi

if [[ -z "${NO_BUILD:-}" ]]; then
  progress ">> Building the solution (Release)…"
  dotnet build-server shutdown >/dev/null 2>&1 || true
  if ! dotnet build "$SLN" --configuration Release; then
    echo "BUILD FAILED — nothing was run." >&2
    GATE_REASON=build
    exit 1
  fi
  # Again after the build: idle compiler and MSBuild nodes hold RAM that the sizing below would otherwise
  # give to batches.
  dotnet build-server shutdown >/dev/null 2>&1 || true
  GATE_BUILT=1
fi

# "FAILED TEST: <name>" per MTP failure line in <log>, annotated from scripts/known-flakes.txt. Report
# only: the caller's verdict stands. The method names land in GATE_FAILED / GATE_FLAKES for failed= and flakes=.
FLAKES_FILE="$REPO/scripts/known-flakes.txt"
# Then every failed method in the lane's TRX files (the further arguments) that no console line named: the console
# prints a header for only some failures (the runner keeps three per namespace). Arguments: <lane> <log> <the lane's
# failed count, "?" when no summary gave one> [TRX...]. A lane whose TRX hold fewer failed ROWS than that count (none,
# or none readable), or whose count is unknown, has failures nobody can name: it lands in GATE_INCOMPLETE, so the
# shadow selector never credits the names it did get.
print_failed_tests() {
  local lane="$1" log="$2" want="$3" name line entry note names trx_names="" tally="" tf=""
  shift 3
  names="$(sed -nE 's/^(.*\] )?[[:space:]]*failed (.+) \([0-9][^()]*\)[[:space:]]*$/\2/p' "$log" | sort -u)"
  if (( $# )) && ! trx_names="$(trx_identities failed "$@")"; then
    echo "WARN: could not read the failed tests from $*; FAILED TEST lines come from the console alone." >&2
  fi
  # Rows, not the names above: two failed data rows of one method are two failures.
  (( $# )) && tally="$(trx_identities tally "$@" 2>/dev/null)" && read -r _ _ _ tf _ <<<"$tally"
  # The contract lane counts script files, which no TRX records and the selector does not place.
  if [[ "$lane" != "${CONTRACT_LANE:-}" ]] && { [[ "$want" == "?" ]] || (( want > ${tf:-0} )); }; then
    echo "WARN: $lane counts $want failed test(s), its TRX ${tf:-no readable} failed row(s): names may be missing." >&2
    GATE_INCOMPLETE+=("${lane#XE-Local-AI-Engine.}")
  fi
  # The console's methods, parameters dropped, one per line between newlines, so a TRX name matches whole.
  local named=$'\n'
  while IFS= read -r name; do named+="${name%%(*}"$'\n'; done <<<"$names"
  while IFS= read -r name; do
    [[ -z "$name" || "$named" == *$'\n'"$name"$'\n'* ]] || names+="${names:+$'\n'}$name"
  done <<<"$trx_names"
  while IFS= read -r name; do
    [[ -n "$name" ]] || continue
    line="FAILED TEST: $name"
    GATE_FAILED+=("${name%%(*}")
    GATE_FAILED_AT+=("${lane#XE-Local-AI-Engine.}:${name%%(*}")
    if [[ -r "$FLAKES_FILE" ]]; then
      while IFS='|' read -r entry _ note; do
        [[ -n "$entry" && "$entry" != \#* && "${name%%(*}" == "$entry" ]] || continue
        line+=" [KNOWN FLAKE: $note]"
        GATE_FLAKES+=("$entry")
        break
      done <"$FLAKES_FILE"
    fi
    echo "$line" >&2
  done <<<"$names"
}

# The rule a failing Architecture test enforces: the first sentence of the `/// <summary>` above <method>'s
# declaration in <file>, else above the class named like the file, else "(no summary)". Plain text, tags dropped.
summary_rule() {
  local rule=""
  [[ -f "$1" ]] && rule="$(awk -v m="$2" -v c="$(basename "$1" .cs)" '
    function sentence(s) {
      gsub(/[[:space:]]*\/\/\/[[:space:]]?/, " ", s)
      if (!match(s, /<summary>.*<\/summary>/)) return ""
      s = substr(s, RSTART + 9, RLENGTH - 19)
      gsub(/<[a-z]+[[:space:]]+[a-z]+="([A-Z]:)?/, "", s); gsub(/"[[:space:]]*\/>/, "", s); gsub(/<[^>]*>/, "", s)
      gsub(/&lt;/, "<", s); gsub(/&gt;/, ">", s); gsub(/&amp;/, "\\&", s)
      gsub(/[[:space:]]+/, " ", s); sub(/^ /, "", s)
      if (match(s, /[.!?]( |$)/)) s = substr(s, 1, RSTART)
      sub(/ $/, "", s)
      return s
    }
    /^[[:space:]]*\/\/\// { doc = doc " " $0; next }
    /^[[:space:]]*\[/ { next }
    !msum && $0 ~ ("[[:space:]]" m "[[:space:]]*[(<]") { msum = sentence(doc) }
    !csum && $0 ~ ("class[[:space:]]+" c "([^A-Za-z0-9_]|$)") { csum = sentence(doc) }
    { doc = "" }
    END { print (msum != "" ? msum : csum) }
  ' "$1")"
  echo "${rule:-(no summary)}"
}

# The Architecture pre-lane — see "Fail-fast" in the header. The filter is the batched runner's own
# per-namespace form, so it selects exactly the tests of that namespace's batch.
ARCH_NS="XE_Local_AI_Engine.Tests.Architecture"
ARCH_FILTER="/*/$ARCH_NS/*/*"
ARCH_EXE="$REPO/$BATCHED_MODULE/bin/Release/net10.0/$BATCHED_MODULE"
ARCH_LOG="$RESULTS_ROOT/architecture-fail-fast.log"
# Where the batched lane's per-namespace TRX of this namespace went (TRX_DIR/<unit>/<unit>.trx; see "Fail-fast").
ARCH_TRX_DIR="$RESULTS_ROOT/$BATCHED_MODULE/$ARCH_NS"
list_architecture() {
  local rc
  progress ">> Fail-fast: Architecture conventions ($ARCH_FILTER; XE_GATE_FAIL_FAST=0 skips)"
  [[ -x "$ARCH_EXE" ]] || { echo "ERROR: test host not found at $ARCH_EXE (build first)." >&2; exit 1; }
  TUNIT_DISABLE_HTML_REPORTER=1 "$ARCH_EXE" --list-tests --treenode-filter "$ARCH_FILTER" >"$ARCH_LOG" 2>&1
  rc=$?
  if (( rc != 0 )); then
    sed 's/^/[architecture] /' "$ARCH_LOG" >&2
    echo "ERROR: --list-tests for $ARCH_FILTER exited $rc (8 = the filter matched no test)." >&2
    echo "FAIL-FAST: Architecture conventions red; long lanes not run" >&2
    GATE_REASON=fail-fast
    exit 1
  fi
}
# Guarded by the batched module's own bin only: see "Contamination guard" in the header.
run_architecture() {
  local rc t0=$EPOCHSECONDS
  # The HTML reporter stays on for its JSON sidecar, the count guard's test IDs (run-tests-memory-safe.sh, "Reports").
  env -u XE_BUILD_LOCK_HELD -u TUNIT_DISABLE_HTML_REPORTER -u TUNIT_DISABLE_JSON_REPORT TUNIT_AGGREGATE_REPORTS=off \
    TUNIT_DISABLE_ARTIFACT_UPLOAD=1 "$REPO/scripts/assembly-guard.sh" guard \
    --root "$(dirname "$ARCH_EXE")" -- "$ARCH_EXE" --treenode-filter "$ARCH_FILTER" \
    --maximum-parallel-tests "${PAR:-1}" --report-trx --report-trx-filename "$ARCH_NS.trx" \
    --results-directory "$ARCH_TRX_DIR" >>"$ARCH_LOG" 2>&1
  rc=$?
  # finish_cancel reads the rc, so a void that lands before the verdict outranks a cancel.
  echo "$rc" >"$LANE_DIR/architecture.rc"; echo "$((EPOCHSECONDS - t0))" >"$LANE_DIR/architecture.wall"
  return "$rc"
}
# The one TRX reader the gate and CI share (scripts/lib/trx_identities.py, its header): tally, failed, check, discovered.
trx_identities() { python3 -I -B "$REPO/scripts/lib/trx_identities.py" "$@"; }
# The batched runner's line for a unit it finished, "   <unit> pass=... dur=<seconds>s": \1 the unit, \2 its seconds.
UNIT_LINE='^   ([^ ]+) +pass=.* dur=([0-9]+)s$'
# A sibling's one TRX of this run, named for it (a COVERAGE_DIR tree is never cleared, so an earlier run's stays).
SIBLING_TRX="gate-$GATE_RUN_ID.trx"
# This run's TRX of <module> (or its reports named <glob>, the batched lane's TUnit sidecars), one per line: a sibling's
# own file, the batched lane's one per unit a level deeper. Without COVERAGE_DIR that tree was cleared before the
# build; with it, only the units this run's runner listed (units.txt, removed before it started) and finished (its
# line for the unit in this run's log; run_ns clears a unit's directory before running it) count, so neither a retired
# unit's directory nor one this attempt never reached adds a report.
lane_trx() {
  local dir="$RESULTS_ROOT/$1" unit
  if [[ "$1" != "$BATCHED_MODULE" ]]; then
    [[ ! -f "$dir/$SIBLING_TRX" ]] || printf '%s\n' "$dir/$SIBLING_TRX"
  elif [[ -z "${COVERAGE_DIR:-}" ]]; then
    find "$dir" -mindepth 2 -maxdepth 2 -name "${2:-*.trx}" 2>/dev/null | LC_ALL=C sort
  else
    sed -nE "s/$UNIT_LINE/\\1/p" "$dir/gate.log" 2>/dev/null | grep -Fx -f - "$dir/units.txt" 2>/dev/null \
      | while IFS= read -r unit; do find "$dir/$unit" -mindepth 1 -maxdepth 1 -name "${2:-*.trx}" 2>/dev/null; done \
      | LC_ALL=C sort
  fi
}
# Judges the run that exited <rc>: 0 green, 75 void, 1 red (with FAILED TEST, FAILED CLASS and RULE lines).
# <lanes> ends the FAIL-FAST line: "not run" or "stopped".
architecture_verdict() {
  local rc="$1" lanes="$2" p f s name class tally n u tp tf ts
  if (( rc == 75 )); then
    sed 's/^/[architecture] /' "$ARCH_LOG" >&2
    echo "RESULT VOID: assemblies changed under the Architecture pre-lane (assembly-guard exit 75). Re-run the gate." >&2
    return 75
  fi
  p="$(grep -oE 'succeeded: *[0-9]+' "$ARCH_LOG" | grep -oE '[0-9]+' | tail -1)"
  f="$(grep -oE 'failed: *[0-9]+' "$ARCH_LOG" | grep -oE '[0-9]+' | tail -1)"
  s="$(grep -oE 'skipped: *[0-9]+' "$ARCH_LOG" | grep -oE '[0-9]+' | tail -1)"
  # A failed test is red whatever the host exited (MTP can be told to ignore failures).
  if (( rc == 0 && ${p:-0} > 0 && ${f:-0} == 0 )) && grep -qE 'Passed!' "$ARCH_LOG" && ! grep -qE 'Failed!' "$ARCH_LOG"; then
    progress ">> Fail-fast: Architecture green ($p passed)"
    # The batched lane excluded this namespace: its totals take these (see "Fail-fast"), but only when its parsed
    # per-test report agrees: complete, each test once, the same passes and skips, no failure. Without them the
    # batched lane is red as Tests(no-architecture-counts).
    if tally="$(trx_identities tally "$ARCH_TRX_DIR/$ARCH_NS.trx")" && read -r n u tp tf ts <<<"$tally" \
      && (( n == u && tp == p && tf == 0 && ts == ${s:-0} )); then
      echo "$p 0 ${s:-0}" >"$LANE_DIR/architecture.counts"
    else
      echo "ERROR: the Architecture TRX $ARCH_TRX_DIR/$ARCH_NS.trx does not reconcile with the run's $p/0/${s:-0}" \
           "pass/fail/skip (TRX results/distinct/passed/failed/skipped: ${tally:-unreadable}); its counts are not folded." >&2
    fi
    return 0
  fi
  sed 's/^/[architecture] /' "$ARCH_LOG" >&2
  local -a arch_trx=()
  [[ ! -f "$ARCH_TRX_DIR/$ARCH_NS.trx" ]] || arch_trx=("$ARCH_TRX_DIR/$ARCH_NS.trx")
  print_failed_tests architecture "$ARCH_LOG" "${f:-?}" ${arch_trx[@]+"${arch_trx[@]}"}
  while IFS= read -r name; do
    class="$(grep -rlw -- "${name%%(*}" "$REPO/$BATCHED_MODULE/Architecture" --include='*.cs' 2>/dev/null | head -1)"
    if [[ -n "$class" ]]; then echo "FAILED CLASS: $(basename "$class" .cs)" >&2
    else echo "FAILED CLASS: ? (no source matched $name)" >&2; fi
    echo "RULE: $(summary_rule "$class" "${name%%(*}")" >&2
  done < <(sed -nE 's/^[[:space:]]*failed (.+) \([0-9][^()]*\)[[:space:]]*$/\1/p' "$ARCH_LOG" | sort -u)
  echo "FAIL-FAST: Architecture conventions red; long lanes $lanes" >&2
  GATE_REASON=fail-fast
  return 1
}
# The count guard's denominator — see "Count guard" in the header. Empty when the guard does not apply.
DISCOVERED=""
DISCOVERY_JSON=""
list_discovered() {
  local rc
  [[ -x "$ARCH_EXE" ]] || { echo "ERROR: test host not found at $ARCH_EXE (build first)." >&2; exit 1; }
  # This run's own file (mktemp creates it exclusively): a FIFO or link left at a fixed name in a retained
  # COVERAGE_DIR can neither block the listing nor redirect it.
  DISCOVERY_JSON="$(mktemp "$RESULTS_ROOT/discovery.json.XXXXXX")" \
    || { echo "ERROR: cannot create the discovery listing under $RESULTS_ROOT." >&2; exit 1; }
  TUNIT_DISABLE_HTML_REPORTER=1 "$ARCH_EXE" --list-tests json >"$DISCOVERY_JSON"
  rc=$?
  if (( rc != 0 )) || ! DISCOVERED="$(trx_identities discovered "$DISCOVERY_JSON")"; then
    DISCOVERED=""
    echo "ERROR: --list-tests json of $BATCHED_MODULE exited $rc or listed no readable test rows; the count guard has" \
         "no total. Listing: $DISCOVERY_JSON" >&2
    exit 1
  fi
  progress ">> $BATCHED_MODULE discovers $DISCOVERED tests (count guard; listing: $DISCOVERY_JSON)"
}
[[ -n "$SIBLINGS_ONLY" || -n "${TEST_SHARD:-}" ]] || list_discovered

# Lanes are background processes, so results travel through files, not shell globals. Removed by
# gate_history_on_exit, after the history line has read the results. Made before the pre-lane, whose wall and
# counts land here too.
LANE_DIR="$(mktemp -d)"

# Before any test runs: the shadow selector freezes its selection against this diff ("Shadow selector"). Its state
# lives in this run's LANE_DIR, so no earlier run's can be posted; no fresh log file means no observation.
if [[ -f "$REPO/scripts/select-affected-tests.py" && "${XE_GATE_SELECTOR_SHADOW:-1}" != 0 ]] \
  && SELECTOR_LOG="$(mktemp "$RESULTS_ROOT/selector-shadow.log.XXXXXX" 2>/dev/null)"; then
  selector_shadow --pre --state "$LANE_DIR/selector-shadow.json" --run-id "$GATE_RUN_ID" \
    && [[ -f "$LANE_DIR/selector-shadow.json" ]] \
    && SELECTOR_STATE="$LANE_DIR/selector-shadow.json"
fi

ARCH_CONCURRENT=""
# The namespace the batched lane leaves to the pre-lane, as the runner's --exclude-namespace argument; empty
# when the pre-lane does not run. Coverage mode and a shard leave the namespace to the runner (see "Fail-fast").
ARCH_EXCLUDE=""
if [[ -z "$SIBLINGS_ONLY" && "${XE_GATE_FAIL_FAST:-1}" != 0 && -z "${COVERAGE_DIR:-}" && -z "${TEST_SHARD:-}" ]]; then
  ARCH_EXCLUDE="$ARCH_NS"
  list_architecture
  # low-memory runs every lane alone, so the pre-lane keeps its serial place before them.
  if [[ -n "$LOW_MEMORY" ]]; then
    run_architecture
    architecture_verdict $? "not run" || exit
  else
    ARCH_CONCURRENT=1
  fi
fi

declare -A LANE_PIDS=()
LANES=()
# Non-zero once a signal has asked for cancellation; 1 while a lane launch is mid-flight.
CANCEL_STATUS=0
LAUNCHING=0
# How long a lane may take to wind down after TERM before it is killed outright. Validated HERE,
# not where it is used: a non-integer would otherwise abort the shell inside the arithmetic in
# cancel_lanes — after the TERM but before the KILL and the reap, which is the one moment this
# script must not die in.
CANCEL_GRACE_SECONDS="${XE_GATE_CANCEL_GRACE:-15}"
if [[ ! "$CANCEL_GRACE_SECONDS" =~ ^(0|[1-9][0-9]*)$ ]]; then
  echo "ERROR: XE_GATE_CANCEL_GRACE must be a whole number of seconds, got '$CANCEL_GRACE_SECONDS'." >&2
  exit 2
fi

# Cancellation, by PID and PGID only — a pattern kill crosses worktree boundaries and takes out
# another checkout's run (AGENTS.md "Local runtime"). Each lane is its own process GROUP (see the
# `set -m` at the launch loop), so one signal reaches the lane subshell, the assembly guard, the test
# host it spawned and anything the host spawned in turn, including processes created after the
# signal was decided on — which a walk over a PID tree cannot promise.
cancel_lanes() {
  local pid deadline
  (( ${#LANE_PIDS[@]} )) || return 0
  # Group first, lane PID as the floor: if job control were ever lost the group would not exist, and
  # a cancellation that signalled nothing would hang this function in the reap below instead of
  # ending the run.
  for pid in "${LANE_PIDS[@]}"; do
    kill -TERM -- "-$pid" 2>/dev/null || kill -TERM "$pid" 2>/dev/null
  done
  # Bounded grace: a test host that flushes reports on TERM deserves the chance, a host that ignores
  # it does not get to outlive the gate.
  deadline=$((EPOCHSECONDS + CANCEL_GRACE_SECONDS))
  for pid in "${LANE_PIDS[@]}"; do
    while kill -0 "$pid" 2>/dev/null && (( EPOCHSECONDS < deadline )); do sleep 0.5; done
  done
  for pid in "${LANE_PIDS[@]}"; do
    kill -KILL -- "-$pid" 2>/dev/null || kill -KILL "$pid" 2>/dev/null
  done
  # Reap before returning: nothing this script reports may be written by a process it no longer
  # waits for, and the result files read below are only complete once the lanes are gone.
  for pid in "${LANE_PIDS[@]}"; do wait "$pid" 2>/dev/null; done
}

# Cancellation is requested by a signal and COMPLETED here, so that a lane started microseconds
# before the signal is still cancelled: see LAUNCHING below. A red or void Architecture pre-lane stops
# the lanes through here too, with CANCEL_STATUS 1 or 75.
finish_cancel() {
  local module rc status="$CANCEL_STATUS"
  cancel_lanes
  # A lane that had already finished CONTAMINATED outranks the cancellation status. The assemblies
  # moved under that lane, and "re-run me" is the only honest verdict — losing it behind a 130 would
  # let the next run be judged against a tree that had changed.
  for module in "${LANES[@]}"; do
    [[ -f "$LANE_DIR/$module.result" ]] || continue
    read -r _ _ rc _ <"$LANE_DIR/$module.result"
    [[ "$rc" == 75 ]] && status=75
  done
  [[ -f "$LANE_DIR/architecture.rc" && "$(<"$LANE_DIR/architecture.rc")" == 75 ]] && status=75
  # 1 is only ever the fail-fast stop: its row records no lane, as when fail-fast ran before the lanes. Every
  # launched lane was cancelled or has its result discarded here, so the shadow selector credits none of them.
  if (( status == 1 )); then
    rm -f "${LANE_DIR:?}"/*.result "${LANE_DIR:?}"/*.skips "${LANE_DIR:?}"/*.unitsec
    for module in "${LANES[@]}"; do GATE_INCOMPLETE+=("${module#XE-Local-AI-Engine.}"); done
  fi
  exit "$status"
}

# A signal that lands between `lane &` and the `$!` that records its PID would otherwise leave that
# lane unregistered — and so uncancelled, running on with nothing waiting for it. The handler
# therefore only RECORDS the request while a launch is in flight; the launch loop completes the
# registration and then cancels.
request_cancel() {
  CANCEL_STATUS="$1"
  (( LAUNCHING )) && return 0
  finish_cancel
}
# Every variable these handlers read — CANCEL_STATUS, LAUNCHING, LANES, LANE_PIDS, LANE_DIR,
# CANCEL_GRACE_SECONDS — is initialised above, before the first trap can fire. Under `set -u` an
# uninitialised one would turn any cancellation into an "unbound variable" error instead.
trap 'request_cancel 130' INT
trap 'request_cancel 143' TERM HUP

# "<pass> <fail> <exit> <seconds>" per lane. exit 75 = contaminated, 90 = no MTP run summary, 96 = unreconciled.
run_sibling() {
  local module="$1" project="$2" width="$3"
  local log="$RESULTS_ROOT/$module/gate.log" t0=$EPOCHSECONDS
  local -a report_args=(--report-trx --report-trx-filename "$SIBLING_TRX" --results-directory "$RESULTS_ROOT/$module")
  local -a guard=("$REPO/scripts/assembly-guard.sh" guard --test-bins --)
  if [[ -n "${COVERAGE_DIR:-}" ]]; then
    report_args=(--coverage --coverage-output coverage.cobertura.xml --coverage-output-format cobertura
                 "${report_args[@]}")
    guard=()  # static instrumentation rewrites this project's own bin — see the header.
  fi
  mkdir -p "$RESULTS_ROOT/$module"
  # env -u: the lock marker is for the nested memory-safe runner, which must not re-take the lock we
  # already hold. A leaf `dotnet test` has no such re-entry to suppress, and leaving the marker in
  # its environment would let anything it spawns believe it holds a lock that it does not.
  env -u XE_BUILD_LOCK_HELD "${guard[@]}" dotnet test "$project" --configuration Release --no-build \
    --maximum-parallel-tests "$width" "${report_args[@]}" >"$log" 2>&1
  local rc=$? n p f s tally tn tu tp tf ts verdict=""
  n="$(grep -oE 'total: *[0-9]+' "$log" | grep -oE '[0-9]+' | tail -1)"
  p="$(grep -oE 'succeeded: *[0-9]+' "$log" | grep -oE '[0-9]+' | tail -1)"
  f="$(grep -oE 'failed: *[0-9]+' "$log" | grep -oE '[0-9]+' | tail -1)"
  s="$(grep -oE 'skipped: *[0-9]+' "$log" | grep -oE '[0-9]+' | tail -1)"
  # Hollow-gate guard: MTP always prints a "Passed!"/"Failed!" run summary for a suite that actually
  # ran. A suite that enrolled nothing prints none and still exits 0 — never count that as green.
  if [[ "$rc" != 75 ]] && ! grep -qE 'Passed!|Failed!' "$log"; then
    echo "ERROR: $module produced no test-suite summary — nothing ran." \
         "Check project names or IsTestingPlatformApplication." >&2
    rc=90
  fi
  # A failed test is red whatever the host exited (MTP can be told to ignore failures): 93.
  if (( rc == 0 )) && { (( ${f:-0} > 0 )) || grep -q 'Failed!' "$log"; }; then rc=93; fi
  local -a trx=()
  mapfile -t trx < <(lane_trx "$module")
  # A green lane is certified by its complete summary and by the one TRX this run wrote agreeing with it, outcome by
  # outcome under distinct test IDs (96, the verdict in <module>.verdict): a missing count is unknown, never zero. A
  # hollow lane is red as is. <module>.summary marks a known failed count (print_failed_tests).
  [[ -z "$f" ]] || : >"$LANE_DIR/$module.summary"
  if (( rc == 0 )); then
    if [[ -z "$n" || -z "$p" || -z "$f" || -z "$s" ]]; then verdict=incomplete-summary
    elif (( n != p + f + s )); then verdict=summary-mismatch
    elif (( p == 0 )); then :
    elif (( ${#trx[@]} != 1 )); then verdict="trx-reports=${#trx[@]}"
    elif ! tally="$(trx_identities tally "${trx[0]}")" || ! read -r tn tu tp tf ts <<<"$tally" \
      || [[ "$tp/$tf/$ts" != "$p/$f/$s" ]]; then verdict="trx-outcomes=${tp:-?}/${tf:-?}/${ts:-?}"
    elif (( tn != tu )); then verdict="trx-ids=$tu/$tn"
    fi
    if [[ -n "$verdict" ]]; then
      echo "ERROR: $module's evidence does not reconcile ($verdict): its summary counts ${n:-?} total," \
           "${p:-?}/${f:-?}/${s:-?} pass/fail/skip; this run's TRX: ${trx[*]:-none}." >&2
      echo "$verdict" >"$LANE_DIR/$module.verdict"
      rc=96
    fi
  fi
  # One slug per skipped test for the history's skips= field: TUnit writes "Skipped: <reason>" as the
  # result's DebugTrace in the TRX. Lowercased, non-alphanumerics folded to "-", cut to 24 characters.
  (( ${#trx[@]} == 0 )) || grep -oE '<DebugTrace>Skipped: [^<]*' "${trx[0]}" \
    | sed -E 's/^<DebugTrace>Skipped: //' | tr '[:upper:]' '[:lower:]' \
    | sed -E 's/[^a-z0-9]+/-/g; s/^-+//; s/^(.{24}).*/\1/; s/-+$//; s/^$/no-reason/' >"$LANE_DIR/$module.skips"
  echo "${p:-0} ${f:-0} $rc $((EPOCHSECONDS-t0)) ${s:-0}" >"$LANE_DIR/$module.result"
}

run_batched_module() {
  local module="$BATCHED_MODULE" log="$RESULTS_ROOT/$BATCHED_MODULE/gate.log" t0=$EPOCHSECONDS
  mkdir -p "$RESULTS_ROOT/$module"
  # NO_BUILD: this script already built. The runner self-locks (pass-through here) and self-guards,
  # so it must not be wrapped in an outer guard.
  local -a lane_env=(NO_BUILD=1) lane_args=()
  [[ -z "$ARCH_EXCLUDE" ]] || lane_args=(--exclude-namespace "$ARCH_EXCLUDE")
  if [[ -n "${COVERAGE_DIR:-}" ]]; then
    lane_env+=("COVERAGE_DIR=$COVERAGE_DIR/$module")
    # The runner writes its unit list before any unit runs: one left from an earlier run must not name this run's.
    rm -f "$COVERAGE_DIR/$module/units.txt"
  else
    lane_env+=("TRX_DIR=$RESULTS_ROOT/$module")
  fi
  # -u: the runner ignores the former exclusion knob; a caller's export must not reach anything it starts either.
  env -u XE_EXCLUDE_NAMESPACES "${lane_env[@]}" "$REPO/scripts/run-tests-memory-safe.sh" \
    ${lane_args[@]+"${lane_args[@]}"} >"$log" 2>&1
  local rc=$? p=0 f=0 s=0 total
  # The runner's own complete summary line, never a batch line's numbers.
  total="$(grep -E '^TOTAL: pass=[0-9]+ fail=[0-9]+ skip=[0-9]+( |$)' "$log" | tail -1)"
  if [[ -n "$total" ]]; then
    read -r p f s < <(sed -E 's/^TOTAL: pass=([0-9]+) fail=([0-9]+) skip=([0-9]+).*/\1 \2 \3/' <<<"$total")
    : >"$LANE_DIR/$module.summary"
    # unitsec=: the runner's per-unit wall seconds (each unit's dur=, its retry included), summed. Record only, and
    # only when every unit it scheduled (its units.txt) printed a dur= line: one it lost (an oom kill, a missing or
    # unreadable result) printed none, so the sum would be short: no file, and the row says "-".
    if [[ -s "$RESULTS_ROOT/$module/units.txt" ]] \
        && ! sed -nE "s/$UNIT_LINE/\\1/p" "$log" | grep -Fxv -f - "$RESULTS_ROOT/$module/units.txt" >/dev/null; then
      sed -nE "s/$UNIT_LINE/\\2/p" "$log" | awk '{ n += $1 } END { print n + 0 }' >"$LANE_DIR/$module.unitsec"
    fi
  fi
  # A green exit needs that summary and the runner's green verdict; otherwise nothing it ran can be counted.
  if (( rc == 0 )) && { [[ -z "$total" ]] || ! grep -Fxq 'ALL NAMESPACE BATCHES GREEN' "$log"; }; then
    echo "ERROR: $module exited 0 without its runner's TOTAL line and green verdict — nothing it ran is counted." >&2
    rc=90
  fi
  (( rc != 0 || f == 0 )) || rc=93
  echo "$p $f $rc $((EPOCHSECONDS-t0)) $s" >"$LANE_DIR/$module.result"
}

# PASS counts contract test FILES. The runner stops at the first failing file, so FAIL is 0 or 1.
run_contract_tests() {
  local module="$CONTRACT_LANE" log="$RESULTS_ROOT/$CONTRACT_LANE/gate.log" t0=$EPOCHSECONDS
  local -a unset_args=()
  local var prefix
  mkdir -p "$RESULTS_ROOT/$module"
  for var in "${CONTRACT_LANE_SCRUB[@]}"; do unset_args+=(-u "$var"); done
  for prefix in "${CONTRACT_LANE_SCRUB_PREFIXES[@]}"; do
    for var in $(compgen -v "$prefix"); do unset_args+=(-u "$var"); done
  done
  env "${unset_args[@]}" "$REPO/scripts/run-release-contract-tests.sh" >"$log" 2>&1
  local rc=$? p f=0
  p="$(grep -oE '^\[release-contract\] [0-9]+/' "$log" | grep -oE '[0-9]+' | tail -1)"; p="${p:-0}"
  (( rc == 0 )) || f=1
  if [[ "$rc" == 0 ]] && ! grep -Fxq 'run-release-contract-tests.sh: PASS' "$log"; then
    echo "ERROR: $module printed no PASS line — nothing ran." >&2
    rc=90
  fi
  echo "$p $f $rc $((EPOCHSECONDS-t0)) 0" >"$LANE_DIR/$module.result"
}

# Sized here — inside the lock and after the build — so the reading is the RAM free when the lanes
# start. JOBS is exported so the runner takes it as-is instead of re-reading a changed MemAvailable.
# At JOBS=1 the host cannot spare the siblings' default widths either; the lanes stay concurrent.
if [[ -z "$LOW_MEMORY" && -z "${JOBS:-}" ]]; then
  # shellcheck source=scripts/lib/test-sizing.sh
  source "$REPO/scripts/lib/test-sizing.sh"
  SIZING_DEFAULT="$(xe_sizing_default_jobs)"
  SIZING_MEM="$(xe_sizing_mem_available_gb)"
  JOBS="$(xe_sizing_compute_jobs "$SIZING_DEFAULT" "$SIZING_MEM")"
  export JOBS
  (( JOBS > 1 )) || export XE_TEST_WIDTH_DEFAULT="${XE_TEST_WIDTH_DEFAULT:-1}"
  progress "$(xe_sizing_describe "$SIZING_DEFAULT" "$SIZING_MEM")"
fi

# Widths are resolved BEFORE any lane starts: a bad value must fail the gate without first spending
# a test run on the other lane.
declare -A MODULE_WIDTHS=()
for module in "${!MODULE_PROJECTS[@]}"; do
  MODULE_WIDTHS["$module"]="$(width_for "$module")" || exit 2
done

# Job control ON for the launches: it puts every background lane in its own process group, which is
# what makes cancellation reach the whole lane instead of only its subshell. It is switched off again
# straight after — `wait` and the summary want the plain non-interactive behaviour.
#
# Every lane therefore takes `</dev/null` explicitly. Job control restores what bash otherwise
# removes — an async command's stdin is /dev/null only while job control is OFF — and a background
# process group that reads the controlling terminal is stopped with SIGTTIN. A stopped child never
# satisfies `wait`, so the gate would hang there, holding the build lock, until someone killed it by
# hand. Job control also un-ignores SIGINT and SIGQUIT for these lanes, which bash sets to ignored in
# an asynchronous command: without it a lane could not be interrupted at all.
set -m
# The Architecture pre-lane: cancellable like a lane (LANE_PIDS), but not a row (LANES). See "Fail-fast".
if [[ -n "$ARCH_CONCURRENT" ]]; then
  LAUNCHING=1
  run_architecture </dev/null &
  LANE_PIDS[architecture]=$!
  LAUNCHING=0
  (( CANCEL_STATUS )) && finish_cancel
fi
if [[ -z "$SIBLINGS_ONLY" ]]; then
  progress ">> Lane: $BATCHED_MODULE through scripts/run-tests-memory-safe.sh"
  LANES+=("$BATCHED_MODULE")
  LAUNCHING=1
  run_batched_module </dev/null &
  LANE_PIDS["$BATCHED_MODULE"]=$!
  LAUNCHING=0
  (( CANCEL_STATUS )) && finish_cancel
  [[ -z "$LOW_MEMORY" ]] || wait "${LANE_PIDS[$BATCHED_MODULE]}"
fi
for module in "${!MODULE_PROJECTS[@]}"; do
  progress ">> Lane: $module at --maximum-parallel-tests ${MODULE_WIDTHS[$module]}"
  LANES+=("$module")
  LAUNCHING=1
  run_sibling "$module" "${MODULE_PROJECTS[$module]}" "${MODULE_WIDTHS[$module]}" </dev/null &
  LANE_PIDS["$module"]=$!
  LAUNCHING=0
  (( CANCEL_STATUS )) && finish_cancel
  [[ -z "$LOW_MEMORY" ]] || wait "${LANE_PIDS[$module]}"
done
if [[ -n "$CONTRACT_LANE" ]]; then
  progress ">> Lane: $CONTRACT_LANE through scripts/run-release-contract-tests.sh"
  LANES+=("$CONTRACT_LANE")
  LAUNCHING=1
  run_contract_tests </dev/null &
  LANE_PIDS["$CONTRACT_LANE"]=$!
  LAUNCHING=0
  (( CANCEL_STATUS )) && finish_cancel
  [[ -z "$LOW_MEMORY" ]] || wait "${LANE_PIDS[$CONTRACT_LANE]}"
fi
set +m

# Judged before any lane is waited on, in this shell, so GATE_REASON, GATE_FAILED and GATE_FLAKES land here.
if [[ -n "$ARCH_CONCURRENT" ]]; then
  wait "${LANE_PIDS[architecture]}"
  arch_rc=$?
  # Reaped: a later cancel must not signal a process group id the kernel may already have reused.
  unset 'LANE_PIDS[architecture]'
  architecture_verdict "$arch_rc" stopped || { CANCEL_STATUS=$?; finish_cancel; }
fi

for module in "${LANES[@]}"; do wait "${LANE_PIDS[$module]}"; done

# The batched lane skipped the Architecture namespace, which the pre-lane ran green: one count per test. Only a
# lane with its runner's own TOTAL line takes them, and never a hollow green one (exit 0, nothing passed): a
# summary-less or hollow lane keeps its own numbers, so the pre-lane's passes can never make it look green. A red
# lane keeps its exit code. A green one without the pre-lane's counts did not run that namespace: red.
# "p f rc dur s" of a lane's result file into those variables; false unless all five are counts. A crash can truncate
# the file, and its missing failed count is unknown, never zero: such a file is neither rewritten nor credited. Every
# writer ends the line, so a line without its newline is cut too.
read_result() { read -r p f rc dur s <"$1" && [[ "$p $f $rc $dur $s" =~ ^[0-9]+( [0-9]+){4}$ ]]; }
if [[ -n "$ARCH_EXCLUDE" && -f "$LANE_DIR/$BATCHED_MODULE.result" && -f "$LANE_DIR/$BATCHED_MODULE.summary" ]] \
  && read_result "$LANE_DIR/$BATCHED_MODULE.result"; then
  if (( rc != 0 || p > 0 )) && [[ -f "$LANE_DIR/architecture.counts" ]]; then
    read -r ap af as <"$LANE_DIR/architecture.counts"
    echo "$((p + ap)) $((f + af)) $rc $dur $((s + as))" >"$LANE_DIR/$BATCHED_MODULE.result"
    progress ">> $BATCHED_MODULE totals include the Architecture pre-lane ($ap/$af/$as pass/fail/skip)"
  elif (( rc == 0 && p > 0 )); then
    echo "ERROR: the Architecture pre-lane left no counts to fold; $BATCHED_MODULE did not run that namespace." >&2
    echo "$p $f 92 $dur $s" >"$LANE_DIR/$BATCHED_MODULE.result"
  fi
fi
# Count guard: a green batched lane ran every discovered test exactly once (see "Count guard").
if [[ -n "$DISCOVERED" && -f "$LANE_DIR/$BATCHED_MODULE.result" ]] && read_result "$LANE_DIR/$BATCHED_MODULE.result"; then
  if (( rc == 0 && p > 0 && p + f + s != DISCOVERED )); then
    echo "COUNT GUARD: $BATCHED_MODULE ran $((p + f + s)) tests, its host discovers $DISCOVERED." \
         "A test file whose namespace scripts/run-tests-memory-safe.sh did not enumerate, or one" \
         "--exclude-namespace dropped, ran nothing. Discovery: $DISCOVERY_JSON" >&2
    echo "$p $f 91 $dur $s" >"$LANE_DIR/$BATCHED_MODULE.result"
  elif (( rc == 0 && p > 0 )); then
    # Equal totals can hide one test run in place of another: this run's sidecars must hold discovery's test IDs, and
    # its TRX one result per ID with the summary's outcomes.
    mapfile -t trx_files < <(lane_trx "$BATCHED_MODULE")
    mapfile -t sidecars < <(lane_trx "$BATCHED_MODULE" '*.tunit-report.json')
    tally="$(trx_identities check "$DISCOVERY_JSON" ${trx_files[@]+"${trx_files[@]}"} ${sidecars[@]+"${sidecars[@]}"})"
    check_rc=$?
    read -r trx_n trx_matched tp tf ts <<<"${tally%%$'\n'*}"
    if (( check_rc == 0 )) && [[ "$trx_n $trx_matched $tp $tf $ts" == "$DISCOVERED $DISCOVERED $p 0 $s" ]]; then
      progress ">> Count guard: $BATCHED_MODULE ran all $DISCOVERED discovered tests, each once in this run's reports"
    else
      TRX_VERDICT="trx=${trx_matched:-0}/$DISCOVERED"
      [[ "${trx_matched:-}" != "$DISCOVERED" ]] || TRX_VERDICT="trx-outcomes=${tp:-?}/${tf:-?}/${ts:-?}"
      echo "COUNT GUARD: the ${#trx_files[@]} TRX and ${#sidecars[@]} sidecar(s) of this run hold ${trx_n:-?} results," \
           "${trx_matched:-?} of the $DISCOVERED discovered test IDs matched, ${tp:-?}/${tf:-?}/${ts:-?} pass/fail/skip" \
           "against the summary's $p/$f/$s. A test ran in another's place, a result has no ID, failed, or a unit wrote" \
           "no complete report." >&2
      echo "$p $f 94 $dur $s" >"$LANE_DIR/$BATCHED_MODULE.result"
    fi
  fi
fi

CONTAMINATED=0
FAILED=()
TOTAL_SKIP=0
echo "======================================================================"
printf '%-46s %7s %7s %7s %8s %6s\n' "PROJECT" "PASS" "FAIL" "SKIP" "WALL" "EXIT"
for module in "${LANES[@]}"; do
  rfile="$LANE_DIR/$module.result"
  if [[ ! -f "$rfile" ]]; then
    printf '%-46s %7s %7s %7s %8s %6s\n' "$module" "?" "?" "?" "?" "no-result"
    FAILED+=("$module(no-result)")
    continue
  fi
  if ! read_result "$rfile"; then
    printf '%-46s %7s %7s %7s %8s %6s\n' "$module" "?" "?" "?" "?" "unreadable"
    FAILED+=("$module(result-unreadable)")
    continue
  fi
  TOTAL_SKIP=$((TOTAL_SKIP+s))
  printf '%-46s %7s %7s %7s %7ss %6s\n' "$module" "$p" "$f" "$s" "$dur" "$rc"
  case "$rc" in
    # A summary with nothing succeeded: every test skipped. Never green.
    0)  if [[ "$p" -eq 0 ]]; then
          echo "HOLLOW: all $s tests skipped in $module (succeeded 0)" >&2
          FAILED+=("$module(hollow)")
        fi ;;
    75) CONTAMINATED=1 ;;
    96) FAILED+=("$module($(<"$LANE_DIR/$module.verdict"))") ;;
    90) FAILED+=("$module(no-summary)") ;;
    91) FAILED+=("$module(count=$((p + f + s))/$DISCOVERED)") ;;
    92) FAILED+=("$module(no-architecture-counts)") ;;
    93) FAILED+=("$module(failed=$f)") ;;
    94) FAILED+=("$module($TRX_VERDICT)") ;;
    *)  FAILED+=("$module(exit=$rc)") ;;
  esac
done
echo "----------------------------------------------------------------------"
echo "Skipped (all lanes): $TOTAL_SKIP"
echo "Reports: $RESULTS_ROOT"

if [[ "$CONTAMINATED" == 1 ]]; then
  echo "RESULT VOID: assemblies changed under a run (assembly-guard exit 75). Re-run the gate;" \
       "this is neither a pass nor a failure." >&2
  exit 75
fi
if [[ "${#FAILED[@]}" -gt 0 ]]; then
  # red=: the red lanes as named above, sorted, then the batched lane's flagged units from its runner's
  # "FAILED namespaces:" line, so a red with no failed test name still says where it went red.
  mapfile -t GATE_RED < <(printf '%s\n' "${FAILED[@]#XE-Local-AI-Engine.}" | LC_ALL=C sort)
  if [[ " ${FAILED[*]} " == *" $BATCHED_MODULE("* ]]; then
    read -r -a units < <(sed -n 's/^FAILED namespaces: //p' "$RESULTS_ROOT/$BATCHED_MODULE/gate.log" 2>/dev/null | tail -1)
    for unit in ${units[@]+"${units[@]}"}; do GATE_RED+=("Tests/${unit#XE_Local_AI_Engine.Tests.}"); done
  fi
  # The whole log, not a tail: a lane's output is the only evidence of WHICH test failed, and it is
  # buffered rather than streamed because two lanes writing to one terminal interleave unreadably.
  for module in "${FAILED[@]}"; do
    echo "FAILED: $module" >&2
    lane_log="$RESULTS_ROOT/${module%%(*}/gate.log"
    [[ -f "$lane_log" ]] && sed "s/^/[${module%%(*}] /" "$lane_log" >&2
  done
  for module in "${FAILED[@]}"; do
    # A lane that died before its summary (or its result) has an unknown failed count, never zero.
    lane="${module%%(*}" lane_failed="?"
    lane_log="$RESULTS_ROOT/$lane/gate.log"
    [[ -f "$lane_log" ]] || lane_log=/dev/null
    mapfile -t lane_reports < <(lane_trx "$lane")
    [[ ! -f "$LANE_DIR/$lane.result" || ! -f "$LANE_DIR/$lane.summary" ]] || ! read_result "$LANE_DIR/$lane.result" \
      || lane_failed="$f"
    print_failed_tests "$lane" "$lane_log" "$lane_failed" ${lane_reports[@]+"${lane_reports[@]}"}
  done
  GATE_REASON=tests
  exit 1
fi
echo "BACKEND GATE GREEN"
