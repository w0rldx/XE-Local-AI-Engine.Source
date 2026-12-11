#!/usr/bin/env bash
# Contract test for scripts/run-backend-tests.sh against a fake repository: nothing here builds or
# runs a real test project. `dotnet`, the build lock, the assembly guard and the memory-safe runner
# are all stubs that record their arguments.

set -euo pipefail

# From this file's location, not `git rev-parse`: an exported GIT_DIR would answer for another repository.
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
TMP="$(mktemp -d)"
trap 'rm -rf "$TMP"' EXIT
FAKE="$TMP/repo"
mkdir -p "$FAKE/scripts/lib" "$FAKE/bin"
cp "$ROOT/scripts/run-backend-tests.sh" "$FAKE/scripts/"
cp "$ROOT"/scripts/lib/*.sh "$ROOT"/scripts/lib/*.py "$FAKE/scripts/lib/"
# Test identities of the fake host: "<name> <UID> <TRX test ID>" per line. The UID is what discovery lists and the
# TUnit sidecar records as the test's id; the TRX test ID is the reporter's own. T1-T20 and the Architecture
# pre-lane's A1 A2 can be discovered; U1 never is (a data row of a known method that discovery did not list).
export FAKE_IDS="$TMP/ids"
for name in T{1..20} A1 A2 U1; do
  echo "$name XE_Local_AI_Engine.Tests.Fake.FakeTests.1.1.Rows_RunInTheFakeHost.1.1.$name trx-$name"
done >"$FAKE_IDS"
# A TUnit sidecar of the named tests, all passed: fake_sidecar <file> <name>...
fake_sidecar() {
  local file="$1" name sep=""; shift
  { printf '{"groups": [{"tests": ['
    for name in "$@"; do
      printf '%s{"id": "%s", "displayName": "%s", "status": "passed"}' "$sep" "$(awk -v n="$name" '$1 == n { print $2 }' "$FAKE_IDS")" "$name"
      sep=", "
    done
    printf ']}]}\n'; } >"$file"
}
export -f fake_sidecar
# Pinned free RAM: the default widths asserted below must not depend on how loaded this machine is.
printf 'MemAvailable:   67108864 kB\n' >"$TMP/meminfo-64g"
printf 'MemAvailable:    6291456 kB\n' >"$TMP/meminfo-6g"
export XE_SIZING_MEMINFO="$TMP/meminfo-64g"
# The mise-shim cases below set it themselves; the caller's must never steer which dotnet a case runs.
unset DOTNET_ROOT

write_solution() {
  {
    echo '<Solution>'
    local project
    for project in "$@"; do printf '    <Project Path="%s/%s.csproj"/>\n' "$project" "$project"; done
    echo '</Solution>'
  } >"$FAKE/XE-Local-AI-Engine.slnx"
}

ALL_PROJECTS=(
  XE-Local-AI-Engine.Tests
  XE-Local-AI-Engine.AI.Agent.Tests
  XE-Local-AI-Engine.Client.Persistence.Tests
  XE-Local-AI-Engine.Tests.E2ETests
)
write_solution "${ALL_PROJECTS[@]}"

cat >"$FAKE/scripts/with-build-lock.sh" <<'EOF'
#!/usr/bin/env bash
shift
# FAKE_LOCK_DELAY: seconds before the lock is held (or refused), the wait lockwait= records.
[[ -n "${FAKE_LOCK_DELAY:-}" ]] && sleep "$FAKE_LOCK_DELAY"
[[ -n "${FAKE_LOCK_EXIT:-}" ]] && exit "$FAKE_LOCK_EXIT"
# "Waiting for the lock": register, then block until signalled, as the real wrapper's flock does.
if [[ -n "${FAKE_LOCK_WAIT:-}" ]]; then
  echo "$$" >>"$FAKE_PIDS"
  sleep "$FAKE_LOCK_WAIT"
  exit 69
fi
export XE_BUILD_LOCK_HELD=1
exec "$@"
EOF

# `guard --test-bins -- <cmd>`: runs the command, then reports FAKE_GUARD_EXIT instead of its status.
# FAKE_ARCH_GUARD_EXIT does the same for a `--root` guard only, which is the Architecture pre-lane's.
cat >"$FAKE/scripts/assembly-guard.sh" <<'EOF'
#!/usr/bin/env bash
echo "guard $*" >>"$FAKE_LOG"
root=""; [[ " $* " == *" --root "* ]] && root=1
while (($#)); do [[ "$1" == "--" ]] && { shift; break; }; shift; done
"$@"
status=$?
[[ -n "${FAKE_GUARD_EXIT:-}" ]] && exit "$FAKE_GUARD_EXIT"
[[ -n "$root" && -n "${FAKE_ARCH_GUARD_EXIT:-}" ]] && exit "$FAKE_ARCH_GUARD_EXIT"
exit "$status"
EOF

cat >"$FAKE/scripts/run-tests-memory-safe.sh" <<'EOF'
#!/usr/bin/env bash
echo "runner NO_BUILD=${NO_BUILD:-} COVERAGE_DIR=${COVERAGE_DIR:-} JOBS=${JOBS:-} PAR=${PAR:-} TRX_DIR=${TRX_DIR:-}" >>"$FAKE_LOG"
echo "runner-args=$*" >>"$FAKE_LOG"
echo "runner-exclude-env=${XE_EXCLUDE_NAMESPACES-<unset>}" >>"$FAKE_LOG"
if [[ -n "${FAKE_RECORD_ORDER:-}" ]]; then
  echo runner-start >>"$FAKE_LOG"
  echo runner-end >>"$FAKE_LOG"
fi
# Slow AND deliberately TERM-resistant: only the KILL escalation can end this one. An ignored
# disposition is inherited, so its sleep resists TERM too.
if [[ -n "${FAKE_RUNNER_SLEEP:-}" ]]; then
  trap '' TERM
  echo "$$" >>"$FAKE_PIDS"
  sleep "$FAKE_RUNNER_SLEEP" & echo "$!" >>"$FAKE_PIDS"
  wait
  exit 0
fi
# FAKE_RUNNER_FAILED_NS: a red run whose namespaces failed without a failing test line (OOM, no summary). Each
# flagged unit is scheduled (units.txt, as the real runner lists it); one it finished prints its 1-second line, one
# it lost ((oom), (no-result), (result-unreadable)) none.
if [[ -n "${FAKE_RUNNER_FAILED_NS:-}" ]]; then
  if [[ -n "${COVERAGE_DIR:-${TRX_DIR:-}}" ]]; then
    mkdir -p "${COVERAGE_DIR:-$TRX_DIR}"
    printf '%s\n' $FAKE_RUNNER_FAILED_NS | sed 's/(.*//' >"${COVERAGE_DIR:-$TRX_DIR}/units.txt"
  fi
  for entry in $FAKE_RUNNER_FAILED_NS; do
    [[ "$entry" =~ \((oom|no-result|result-unreadable)\)$ ]] \
      || printf '   %-52s pass=%-4s fail=%-3s skip=%-3s peakRSS=%sMB exit=%s dur=%ss\n' "${entry%%(*}" 0 0 0 1 1 1
  done
  echo "TOTAL: pass=7 fail=0 skip=0 peakRSS(any batch)=1MB"
  echo "FAILED namespaces: $FAKE_RUNNER_FAILED_NS"
  exit 1
fi
# FAKE_RUNNER_SUMMARY: none (exit 0, no TOTAL line), zero (a complete green summary with nothing passed).
case "${FAKE_RUNNER_SUMMARY:-}" in
  none) exit 0 ;;
  zero) echo "TOTAL: pass=0 fail=0 skip=7  peakRSS(any batch)=1MB"; echo "ALL NAMESPACE BATCHES GREEN"; exit 0 ;;
  # A complete green-looking summary that still counts failures, under a zero exit.
  mixed) echo "TOTAL: pass=7 fail=2 skip=0  peakRSS(any batch)=1MB"; echo "ALL NAMESPACE BATCHES GREEN"; exit 0 ;;
esac
# Test identities T1-T7, plus the Architecture namespace's A1 A2 unless the gate excluded it by argument; under
# TEST_SHARD=i/N the ones at positions k with k % N == i, as the real runner's group stride partitions them.
ids=(T1 T2 T3 T4 T5 T6 T7)
[[ " $* " == *" --exclude-namespace XE_Local_AI_Engine.Tests.Architecture "* ]] || ids+=(A1 A2)
if [[ -n "${TEST_SHARD:-}" ]]; then
  kept=()
  for k in "${!ids[@]}"; do (( k % ${TEST_SHARD#*/} == ${TEST_SHARD%/*} )) && kept+=("${ids[k]}"); done
  ids=(${kept[@]+"${kept[@]}"})
fi
echo "runner-ran ${ids[*]}" >>"$FAKE_LOG"
# One TRX per unit (one test each) where the gate asked for reports; the last unit's report is the one these change.
# FAKE_RUNNER_DUP runs the first test twice in its place (an equal-count substitution), FAKE_RUNNER_UNSEEN runs a
# data row of the same method that discovery never listed, FAKE_RUNNER_NO_ID writes its result without a test ID,
# FAKE_RUNNER_TRX_FAILED records it Failed under the green summary; FAKE_RUNNER_NO_TRX writes no report at all,
# FAKE_RUNNER_NO_SIDECAR no TUnit sidecar for that unit. Each unit's sidecar names the test its TRX ran.
trx_ids=("${ids[@]}")
last=$(( ${#trx_ids[@]} - 1 ))
[[ -z "${FAKE_RUNNER_DUP:-}" ]] || trx_ids[last]="${trx_ids[0]}"
[[ -z "${FAKE_RUNNER_UNSEEN:-}" ]] || trx_ids[last]=U1
trx_root="${COVERAGE_DIR:-${TRX_DIR:-}}"
# Report mode lists the units first, as the real runner's units.txt does before any of them runs.
if [[ -n "$trx_root" ]]; then
  mkdir -p "$trx_root"
  printf 'unit%s\n' "${!trx_ids[@]}" >"$trx_root/units.txt"
fi
if [[ -n "$trx_root" && -z "${FAKE_RUNNER_NO_TRX:-}" ]]; then
  for k in "${!trx_ids[@]}"; do
    mkdir -p "$trx_root/unit$k"
    id="$(awk -v n="${trx_ids[k]}" '$1 == n { print $3 }' "$FAKE_IDS")" outcome=Passed
    if (( k == last )); then
      [[ -z "${FAKE_RUNNER_NO_ID:-}" ]] || id=""
      [[ -z "${FAKE_RUNNER_TRX_FAILED:-}" ]] || outcome=Failed
    fi
    printf '<?xml version="1.0"?>\n<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010"><TestDefinitions><UnitTest id="%s"><TestMethod className="Fake.FakeTests" name="Rows_RunInTheFakeHost" /></UnitTest></TestDefinitions><Results>\n<UnitTestResult testId="%s" testName="%s" outcome="%s" />\n</Results></TestRun>\n' \
      "$id" "$id" "${trx_ids[k]}" "$outcome" >"$trx_root/unit$k/unit$k.trx"
    (( k == last )) && [[ -n "${FAKE_RUNNER_NO_SIDECAR:-}" ]] \
      || fake_sidecar "$trx_root/unit$k/XE-Local-AI-Engine.Tests-linux-net10.0.tunit-report.json" "${trx_ids[k]}"
  done
fi
# FAKE_RUNNER_TRUNCATED_RESULT: the batched lane's result file in the gate's lane directory (TMPDIR pinned) cut to
# "12 0 0" and left unwritable, as a crash mid-write leaves it, under this green run.
if [[ -n "${FAKE_RUNNER_TRUNCATED_RESULT:-}" ]]; then
  for dir in "$TMPDIR"/*/; do
    printf '12 0 0' >"${dir}XE-Local-AI-Engine.Tests.result" && chmod a-w "${dir}XE-Local-AI-Engine.Tests.result"
  done
fi
# The runner's per-unit line, padded as it prints it; unit k took k+1 seconds (seven units: 28 in all).
for k in "${!ids[@]}"; do
  printf '   %-52s pass=%-4s fail=%-3s skip=%-3s peakRSS=%sMB exit=%s dur=%ss\n' "unit$k" 1 0 0 1 0 "$((k + 1))"
done
echo "TOTAL: pass=${#ids[@]} fail=0 skip=0  peakRSS(any batch)=1MB"
echo "ALL NAMESPACE BATCHES GREEN"
exit "${FAKE_RUNNER_EXIT:-0}"
EOF

# Stands in for the whole `dotnet` CLI: only `test` is interesting, the rest just has to succeed.
cat >"$FAKE/bin/dotnet" <<'EOF'
#!/usr/bin/env bash
[[ "$1" == "build-server" ]] && { echo "build-server $2" >>"$FAKE_LOG"; exit 0; }
if [[ "$1" == "build" ]]; then
  echo "build $2" >>"$FAKE_LOG"
  exit "${FAKE_BUILD_EXIT:-0}"
fi
[[ "$1" == "test" ]] || exit 0
project="$2"; max=""; results=""; coverage=""; trx_name=fake.trx
while (($#)); do
  case "$1" in
    --maximum-parallel-tests) max="$2"; shift 2 ;;
    --results-directory) results="$2"; shift 2 ;;
    --report-trx-filename) trx_name="$2"; shift 2 ;;
    --coverage) coverage=1; shift ;;
    *) shift ;;
  esac
done
echo "test project=$project max=$max results=$results coverage=$coverage" >>"$FAKE_LOG"
# Lands a commit mid-run in a real-git fixture: one lane only, so two lanes never race on its index.
if [[ -n "${FAKE_COMMIT_IN:-}" && "$project" == *AI.Agent.Tests* ]]; then
  git -C "$FAKE_COMMIT_IN" commit -q --allow-empty -m "moved during the gate"
fi
if [[ -n "${FAKE_RECORD_ORDER:-}" ]]; then
  echo "test-start $project" >>"$FAKE_LOG"
  echo "test-end $project" >>"$FAKE_LOG"
fi
# Slow mode for the cancellation case: register this process AND a grandchild, then block. The
# grandchild is the point — it proves the signal reached the whole process group, not just the lane.
if [[ -n "${FAKE_SLEEP:-}" ]]; then
  echo "$$" >>"$FAKE_PIDS"
  sleep "$FAKE_SLEEP" & echo "$!" >>"$FAKE_PIDS"
  wait
  exit 0
fi
[[ -n "${FAKE_NO_SUMMARY:-}" ]] && exit 1
# FAKE_TRUNCATED_RESULT: this lane's result file in the gate's lane directory (TMPDIR pinned) left empty and
# unwritable, as a crash mid-write leaves it.
if [[ -n "${FAKE_TRUNCATED_RESULT:-}" ]]; then
  for dir in "$TMPDIR"/*/; do
    : >"${dir}${results##*/}.result" && chmod a-w "${dir}${results##*/}.result"
  done
fi
# FAKE_FAILED_TRX: the failed methods this host's TRX records, as MTP writes them (definition, then result).
if [[ -n "${FAKE_FAILED_TRX:-}" ]]; then
  { echo '<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010"><TestDefinitions>'
    for name in $FAKE_FAILED_TRX; do echo "<UnitTest id=\"id-$name\"><TestMethod className=\"Fake.SiblingTests\" name=\"$name\" /></UnitTest>"; done
    echo '</TestDefinitions><Results>'
    for name in $FAKE_FAILED_TRX; do echo "<UnitTestResult testId=\"id-$name\" testName=\"$name(1)\" outcome=\"Failed\" />"; done
    echo '</Results></TestRun>'; } >"$results/$trx_name"
fi
if [[ -n "${FAKE_ALL_SKIPPED:-}" ]]; then
  # TUnit's TRX shape for a skip: the reason is the result's DebugTrace. Two of the three carry one.
  [[ -z "${FAKE_SKIP_TRX:-}" ]] || printf '%s\n' '<UnitTestResult outcome="NotExecuted"><Output>' \
    '<DebugTrace>Skipped: Live retrieval eval: set XE_RETRIEVAL_EVAL_SERVER first.</DebugTrace>' \
    '</Output></UnitTestResult><UnitTestResult outcome="NotExecuted"><Output>' \
    '<DebugTrace>Skipped: Needs a GPU &amp; CUDA</DebugTrace></Output></UnitTestResult>' >"$results/$trx_name"
  printf 'Test run summary: Passed!\n  total: 3\n  failed: 0\n  succeeded: 0\n  skipped: 3\n'
  exit 0
fi
# MTP's failure line shape: "failed <display name> (<duration>)".
# FAKE_FAILED_EXIT: the host's exit status with that failure (MTP can be told to ignore failures: 0);
# FAKE_FAILED_COUNT: the summary's failed count (default 1), of the three.
if [[ -n "${FAKE_FAILED_TEST:-}" ]]; then
  printf 'failed %s (1s 20ms)\n  boom\nTest run summary: Failed!\n  total: 3\n  failed: %s\n  succeeded: %s\n  skipped: 0\n' \
    "$FAKE_FAILED_TEST" "${FAKE_FAILED_COUNT:-1}" "$((3 - ${FAKE_FAILED_COUNT:-1}))"
  exit "${FAKE_FAILED_EXIT:-2}"
fi
# The green run's TRX: three passed rows, unless FAKE_FAILED_TRX wrote its own or FAKE_SIBLING_NO_TRX wants none;
# FAKE_SIBLING_DUP_TRX gives all three one test ID.
if [[ -n "$results" && -z "${FAKE_FAILED_TRX:-}${FAKE_SIBLING_NO_TRX:-}" ]]; then
  { echo '<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010"><TestDefinitions>'
    for k in 1 2 3; do echo "<UnitTest id=\"id-row${FAKE_SIBLING_DUP_TRX:-$k}\"><TestMethod className=\"Fake.SiblingTests\" name=\"Row$k\" /></UnitTest>"; done
    echo '</TestDefinitions><Results>'
    for k in 1 2 3; do echo "<UnitTestResult testId=\"id-row${FAKE_SIBLING_DUP_TRX:-$k}\" testName=\"Row$k\" outcome=\"Passed\" />"; done
    echo '</Results></TestRun>'; } >"$results/$trx_name"
  # FAKE_TRX_SAME_TICK: the TRX carries the mtime of the gate's lane directory (TMPDIR pinned), last changed when the
  # lane started, as a host that writes it within one timestamp tick of that leaves it.
  if [[ -n "${FAKE_TRX_SAME_TICK:-}" ]]; then
    for dir in "$TMPDIR"/*/; do touch -r "$dir" "$results/$trx_name"; done
  fi
fi
# FAKE_STALE_SAME_TICK: every report already in the results directory (an earlier run's, in a retained COVERAGE_DIR)
# gets that same mtime, as if it had been written within this lane's first tick.
if [[ -n "${FAKE_STALE_SAME_TICK:-}" ]]; then
  for dir in "$TMPDIR"/*/; do find "$results" -maxdepth 1 -name '*.trx' -exec touch -r "$dir" {} +; done
fi
# FAKE_SUMMARY_DROP: a count line the summary lacks; FAKE_SUMMARY_TOTAL: a total that is not the sum of the counts.
printf 'Test run summary: Passed!\n  total: %s\n  failed: 0\n  succeeded: 3\n  skipped: 0\n' "${FAKE_SUMMARY_TOTAL:-3}" \
  | grep -v "^  ${FAKE_SUMMARY_DROP:-none}:"
exit "${FAKE_TEST_EXIT:-0}"
EOF
# Records the environment it inherited, so the scrub of the gate's own knobs is observable.
cat >"$FAKE/scripts/run-release-contract-tests.sh" <<'EOF'
#!/usr/bin/env bash
env >"${FAKE_LOG}.contract-env"
echo "contract JOBS=${JOBS:-} COVERAGE_DIR=${COVERAGE_DIR:-} XE_TEST_WIDTH_DEFAULT=${XE_TEST_WIDTH_DEFAULT:-} TEST_GROUPS=${TEST_GROUPS:-} TEST_SHARD=${TEST_SHARD:-}" >>"$FAKE_LOG"
echo "[release-contract] scripts/tests/fake.test.sh"
if [[ -n "${FAKE_CONTRACT_EXIT:-}" ]]; then
  echo "ERROR: fake contract failure" >&2
  exit "$FAKE_CONTRACT_EXIT"
fi
echo "[release-contract] 5/5 test files passed"
echo "run-release-contract-tests.sh: PASS"
EOF

# The gate's four diff questions are answered from FAKE_GIT_*: FAKE_GIT_REF names the one ref that
# exists (default develop; "none" for neither), FAKE_GIT_NO_MERGE_BASE stands in for a shallow clone,
# FAKE_GIT_DIFF / FAKE_GIT_UNTRACKED are the changed and untracked paths, filtered by any pathspec
# after `--` the way git filters them. Anything else — the lock wrapper's `git -C … rev-parse` — goes
# to the real git. Path quoting is NOT faked: the real-git case below covers it.
export REAL_GIT
REAL_GIT="$(command -v git)"
REAL_PATH="$PATH"
cat >"$FAKE/bin/git" <<'EOF'
#!/usr/bin/env bash
list_paths() {
  local list="$1" line spec; shift
  local -a specs=()
  while (($#)); do [[ "$1" == "--" ]] && { shift; specs=("$@"); break; }; shift; done
  while IFS= read -r line; do
    [[ -n "$line" ]] || continue
    (( ${#specs[@]} )) || { printf '%s\n' "$line"; continue; }
    for spec in "${specs[@]}"; do [[ "$line" == "$spec"/* ]] && { printf '%s\n' "$line"; break; }; done
  done <<<"$list"
}
case "$1" in
  rev-parse)  [[ "$2 $3" == "--verify -q" ]] || exec "$REAL_GIT" "$@"
              case "${FAKE_GIT_REF:-develop}" in
                develop)        [[ "$4" == "refs/heads/develop^{commit}" ]] ;;
                origin/develop) [[ "$4" == "refs/remotes/origin/develop^{commit}" ]] ;;
                *)              false ;;
              esac ;;
  merge-base) [[ -z "${FAKE_GIT_NO_MERGE_BASE:-}" ]] && echo 0123abc ;;
  diff)       list_paths "${FAKE_GIT_DIFF:-}" "$@" ;;
  ls-files)   list_paths "${FAKE_GIT_UNTRACKED:-}" "$@" ;;
  *)          exec "$REAL_GIT" "$@" ;;
esac
EOF
# The batched module's test host, as the Architecture fail-fast pre-lane calls it: `--list-tests` then the
# run. FAKE_ARCH_NO_MATCH makes the listing exit 8 (MTP's zero-match), FAKE_ARCH_FAIL fails one test
# whose method lives in a fake Architecture source file, so the class lookup has something to find.
# The run is concurrent with the lanes: FAKE_ARCH_AWAIT is a condition it waits for (bounded) before it
# answers, so a case can order its verdict after a lane event; FAKE_ARCH_SLEEP blocks it like FAKE_SLEEP.
ARCH_HOST="$FAKE/XE-Local-AI-Engine.Tests/bin/Release/net10.0/XE-Local-AI-Engine.Tests"
mkdir -p "$(dirname "$ARCH_HOST")" "$FAKE/XE-Local-AI-Engine.Tests/Architecture"
cat >"$ARCH_HOST" <<'EOF'
#!/usr/bin/env bash
# Unfiltered, the JSON listing is the count guard's: FAKE_DISCOVERED test rows (default 9: the pre-lane's A1 A2, then
# T1-T7 that the fake runner runs, then T8 on), FAKE_DISCOVERED=none for a listing without rows.
if [[ "$*" == "--list-tests json" ]]; then
  echo "discovery-list" >>"$FAKE_LOG"
  [[ "${FAKE_DISCOVERED:-}" == none ]] && { echo '{"schemaVersion": 1, "tests": []}'; exit 0; }
  awk -v n="${FAKE_DISCOVERED:-9}" 'BEGIN { printf "{\"schemaVersion\": 1, \"tests\": [" }
    $1 ~ /^[AT]/ { row[$1 ~ /^A/ ? a++ : 2 + t++] = $2 }
    END { for (i = 0; i < n; i++) printf "%s{\"uid\": \"%s\", \"displayName\": \"Row%d\", \"type\": {\"namespace\": \"Fake\", \"typeName\": \"FakeTests\", \"methodName\": \"Rows_RunInTheFakeHost\"}}", (i ? ", " : ""), row[i], i
          print "]}" }' "$FAKE_IDS"
  exit 0
fi
if [[ " $* " == *" --list-tests "* ]]; then
  echo "arch-list $*" >>"$FAKE_LOG"
  [[ -n "${FAKE_ARCH_NO_MATCH:-}" ]] && exit 8
  echo "Layers_NeverReferenceUp"
  exit 0
fi
echo "arch-run $*" >>"$FAKE_LOG"
echo "arch-ran A1 A2" >>"$FAKE_LOG"
# MTP's TRX: one UnitTestResult per test (FAKE_ARCH_TRX_RESULTS overrides the 2), at <results dir>/<trx file name>.
# FAKE_ARCH_TRX=truncated stops after the last result; FAKE_ARCH_TRX=failed records the first result as Failed, as
# FAKE_ARCH_FAIL does under the first failing name it prints.
trx_dir="" trx_name=""
args=("$@")
for ((i = 0; i < ${#args[@]}; i++)); do
  case "${args[i]}" in
    --results-directory) trx_dir="${args[i + 1]}" ;;
    --report-trx-filename) trx_name="${args[i + 1]}" ;;
  esac
done
if [[ " $* " == *" --report-trx "* && -n "$trx_dir" && -n "$trx_name" ]]; then
  mkdir -p "$trx_dir"
  { echo '<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010"><TestDefinitions>'
    for ((i = 1; i <= ${FAKE_ARCH_TRX_RESULTS:-2}; i++)); do
      method="A$i"; [[ -n "${FAKE_ARCH_FAIL:-}" && i -eq 1 ]] && read -r method _ <<<"${FAKE_ARCH_FAIL_NAME:-Layers_NeverReferenceUp}"
      echo "<UnitTest id=\"$(awk -v n="A$i" '$1 == n { print $3 }' "$FAKE_IDS")\"><TestMethod className=\"Fake.ArchTests\" name=\"$method\" /></UnitTest>"
    done
    echo '</TestDefinitions><Results>'
    for ((i = 1; i <= ${FAKE_ARCH_TRX_RESULTS:-2}; i++)); do
      outcome=Passed; [[ ( "${FAKE_ARCH_TRX:-}" == failed || -n "${FAKE_ARCH_FAIL:-}" ) && i -eq 1 ]] && outcome=Failed
      echo "<UnitTestResult testId=\"$(awk -v n="A$i" '$1 == n { print $3 }' "$FAKE_IDS")\" testName=\"A$i\" outcome=\"$outcome\" />"
    done
    [[ "${FAKE_ARCH_TRX:-}" == truncated ]] || echo '</Results></TestRun>'; } >"$trx_dir/$trx_name"
  # TUnit writes its sidecar only while the HTML reporter is on.
  [[ -n "${TUNIT_DISABLE_HTML_REPORTER:-}${TUNIT_DISABLE_JSON_REPORT:-}" ]] \
    || fake_sidecar "$trx_dir/XE-Local-AI-Engine.Tests-linux-net10.0.tunit-report.json" A1 A2
fi
if [[ -n "${FAKE_ARCH_AWAIT:-}" ]]; then
  deadline=$((SECONDS + 30))
  # real-timer: the awaited event is another real process (a lane) registering or finishing.
  until eval "$FAKE_ARCH_AWAIT"; do (( SECONDS <= deadline )) || { echo arch-await-timeout >>"$FAKE_LOG"; break; }; sleep 0.1; done
fi
if [[ -n "${FAKE_ARCH_SLEEP:-}" ]]; then
  echo "$$" >>"$FAKE_PIDS"
  sleep "$FAKE_ARCH_SLEEP" & echo "$!" >>"$FAKE_PIDS"
  wait
fi
if [[ -n "${FAKE_ARCH_FAIL:-}" ]]; then
  for name in ${FAKE_ARCH_FAIL_NAME:-Layers_NeverReferenceUp}; do printf 'failed %s (12ms)\n  boom\n' "$name"; done
  printf 'Test run summary: Failed!\n  total: 2\n  failed: 1\n  succeeded: 1\n  skipped: 0\n'
  exit "${FAKE_ARCH_FAIL_EXIT:-2}"
fi
printf 'Test run summary: Passed!\n  total: 2\n  failed: 0\n  succeeded: 2\n  skipped: 0\n'
EOF
# The RULE line's sources: a method summary (preferred over the class's), a class summary alone, none.
printf '%s\n' '/// <summary>Freezes the layers.</summary>' 'public sealed class LayerDependencyTests' '{' \
  '    /// <summary>' '    ///     A leaf never references <see cref="T:Host"/> up. Second sentence.' '    /// </summary>' \
  '    [Test]' '    public void Layers_NeverReferenceUp() { }' '    public void Layers_Undocumented() { }' '}' \
  >"$FAKE/XE-Local-AI-Engine.Tests/Architecture/LayerDependencyTests.cs"
printf '%s\n' 'public sealed class BareTests { public void Bare_Rule() { } }' \
  >"$FAKE/XE-Local-AI-Engine.Tests/Architecture/BareTests.cs"
# Ratchet fixtures: comments, indented comments and blank lines are not entries; a missing file reads "-".
printf '# header\n\nA|reason\n  # indented\nB|reason\n' >"$FAKE/XE-Local-AI-Engine.Tests/Architecture/DbContextUserAllowlist.txt"
printf 'x.cs|1\n' >"$FAKE/XE-Local-AI-Engine.Tests/Architecture/TupleAllowlist.txt"
printf '# only comments\n' >"$FAKE/XE-Local-AI-Engine.Tests/Architecture/CommentBudgetAllowlist.txt"
RATCHETS='DbContextUser:2,PositionalRecord:-,Tuple:1,FilePlacement:-,CommentBudget:0'
# A fixture list, so the annotation cases do not depend on what the shipped list currently names.
printf '# comment|x|y\nFlaky_Method|2026-10-08|fixture flake note\n' >"$FAKE/scripts/known-flakes.txt"
HISTORY="$FAKE/.tmp/gate-history.log"
FAKE_REAL="$(cd "$FAKE" && pwd -P)"
chmod +x "$FAKE/scripts/with-build-lock.sh" "$FAKE/scripts/assembly-guard.sh" \
  "$FAKE/scripts/run-tests-memory-safe.sh" "$FAKE/scripts/run-release-contract-tests.sh" \
  "$FAKE/bin/dotnet" "$FAKE/bin/git" "$ARCH_HOST"
export PATH="$FAKE/bin:$PATH"

# Runs the gate with NO_BUILD=1 (the stub dotnet builds nothing) and captures output + status.
# Arguments after the case name are env assignments; GATE_ARGS carries the script's own flags.
# GITHUB_ACTIONS, CI and XE_GATE_CONTRACT_TESTS are blanked so the contract-lane decision does not
# depend on where this file runs (a runner sets GITHUB_ACTIONS=true and CI=true); a case that wants
# them passes them after `env`.
GATE_ARGS=()
run_gate() {
  local name="$1"; shift
  : >"$TMP/$name.log"
  set +e
  output="$(FAKE_LOG="$TMP/$name.log" NO_BUILD=1 GITHUB_ACTIONS='' CI='' XE_GATE_CONTRACT_TESTS='' "$@" \
    "$FAKE/scripts/run-backend-tests.sh" ${GATE_ARGS[@]+"${GATE_ARGS[@]}"} 2>&1)"
  status=$?
  set -e
}

# `! grep` would silently skip errexit, so a miss has to be reported explicitly.
refute_grep() {
  if grep "$@" >/dev/null; then
    echo "unexpected match: grep $*" >&2
    exit 1
  fi
}

# --- enrolment: E2E excluded, the batched module goes to the runner, the rest to `dotnet test` ---
run_gate enrol env
# With a message, because a bare `[[ ]]` under `set -e` fails this file silently — and the gate's
# own output is the only thing that says why.
[[ "$status" -eq 0 ]] || { echo "enrolment run exited $status" >&2; printf '%s\n' "$output" >&2; exit 1; }
grep -Fq 'BACKEND GATE GREEN' <<<"$output"
grep -Fq 'Enrolled test project: XE-Local-AI-Engine.AI.Agent.Tests/' <<<"$output"
refute_grep -F 'E2ETests' <<<"$output"
refute_grep -F 'E2ETests' "$TMP/enrol.log"
grep -Fq 'runner NO_BUILD=1 COVERAGE_DIR=' "$TMP/enrol.log"
# The batched module keeps its per-batch TRX beside the siblings' reports.
grep -q '^runner .* TRX_DIR=.*/\.tmp/backend-test-results/XE-Local-AI-Engine\.Tests$' "$TMP/enrol.log"
# One `dotnet test` per sibling, none for the batched module.
[[ "$(grep -c '^test project=' "$TMP/enrol.log")" -eq 2 ]]
refute_grep '^test project=XE-Local-AI-Engine.Tests/' "$TMP/enrol.log"
# Siblings are guarded and each gets its own results directory. The Architecture pre-lane guards only the
# batched module's own bin: it runs beside the siblings (see the coverage case).
[[ "$(grep -c '^guard guard --test-bins --' "$TMP/enrol.log")" -eq 2 ]]
ARCH_BIN="$FAKE_REAL/XE-Local-AI-Engine.Tests/bin/Release/net10.0"
grep -Fxq "guard guard --root $ARCH_BIN -- $ARCH_BIN/XE-Local-AI-Engine.Tests --treenode-filter /*/XE_Local_AI_Engine.Tests.Architecture/*/* --maximum-parallel-tests 1 --report-trx --report-trx-filename XE_Local_AI_Engine.Tests.Architecture.trx --results-directory $FAKE_REAL/.tmp/backend-test-results/XE-Local-AI-Engine.Tests/XE_Local_AI_Engine.Tests.Architecture" \
  "$TMP/enrol.log" || { echo "no --root guard for the pre-lane:" >&2; cat "$TMP/enrol.log" >&2; exit 1; }
grep -q 'results=.*/XE-Local-AI-Engine.AI.Agent.Tests ' "$TMP/enrol.log"
grep -q 'results=.*/XE-Local-AI-Engine.Client.Persistence.Tests ' "$TMP/enrol.log"

# --- the normal exit path is clean: exit 0, GREEN last, and no shell diagnostics ---
# `set -u` plus a variable the exit path reads before it is initialised would print "unbound
# variable" AFTER the green line and exit 1 — a gate that reports success and then fails.
run_gate clean-exit env
[[ "$status" -eq 0 ]] || { echo "clean exit path returned $status" >&2; printf '%s\n' "$output" >&2; exit 1; }
last_line="$(printf '%s\n' "$output" | grep -v '^[[:space:]]*$' | tail -1)"
[[ "$last_line" == "BACKEND GATE GREEN" ]] || { echo "last line was '$last_line'" >&2; exit 1; }
refute_grep -E 'unbound variable|command not found|: line [0-9]+:' <<<"$output"

# --- mise shims: the directories `mise bin-paths` lists go first on PATH, logged once; otherwise PATH is untouched ---
# The dotnet and python3 shims are symlinks to a file named mise (as `command -v` finds them under mise), which still
# works as the tool and answers `bin-paths` with two fake real tool dirs plus one that does not exist
# (FAKE_MISE_BIN_PATHS=fail makes that fail). An inherited DOTNET_ROOT names a third dotnet the gate must never pick.
# Each executable records which of them ran.
mkdir -p "$TMP/shim" "$TMP/mise-bin" "$TMP/mise-dotnet" "$TMP/mise-python" "$TMP/dotnet-root"
cat >"$TMP/mise-bin/mise" <<MISE
#!/usr/bin/env bash
if [[ "\$1" == bin-paths ]]; then
  [[ "\${FAKE_MISE_BIN_PATHS:-}" != fail ]] || exit 1
  printf '%s\\n' "$TMP/mise-dotnet" "$TMP/mise-missing" "$TMP/mise-python"
  exit
fi
# As python3 it is a working interpreter for the gate's TRX parsing (first argument -I), as a real shim would be.
[[ "\$(basename "\$0")" == python3 && "\$1" == -I ]] && exec "$(command -v python3)" "\$@"
echo "via-mise \$1" >>"\$FAKE_LOG"
exec "$FAKE/bin/dotnet" "\$@"
MISE
printf '#!/usr/bin/env bash\necho "via-real $1" >>"$FAKE_LOG"\nexec "%s" "$@"\n' "$FAKE/bin/dotnet" >"$TMP/mise-dotnet/dotnet"
# The real python3 behind it: the gate parses TRX with it (its first argument is then -I, not "contract").
printf '#!/usr/bin/env bash\necho "via-real-python $1" >>"$FAKE_LOG"\n[[ "$1" == contract ]] || exec "%s" "$@"\n' \
  "$(command -v python3)" >"$TMP/mise-python/python3"
printf '#!/usr/bin/env bash\necho "via-root $1" >>"$FAKE_LOG"\nexec "%s" "$@"\n' "$FAKE/bin/dotnet" >"$TMP/dotnet-root/dotnet"
chmod +x "$TMP/mise-bin/mise" "$TMP/mise-dotnet/dotnet" "$TMP/mise-python/python3" "$TMP/dotnet-root/dotnet"
ln -s "$TMP/mise-bin/mise" "$TMP/shim/dotnet"
ln -s "$TMP/mise-bin/mise" "$TMP/shim/python3"
# Runs python3 on the PATH the contract lane inherited (its fake dumps its env), proving the lane sees the real one.
contract_python() {
  local contract_path
  contract_path="$(sed -n 's/^PATH=//p' "$TMP/$1.log.contract-env")"
  FAKE_LOG="$TMP/$1.log" PATH="$contract_path" python3 contract
}
run_gate mise-shim env PATH="$TMP/shim:$PATH" DOTNET_ROOT="$TMP/dotnet-root" XE_GATE_CONTRACT_TESTS=run
[[ "$status" -eq 0 ]] || { echo "mise-shim run exited $status" >&2; printf '%s\n' "$output" >&2; exit 1; }
[[ "$(grep -c '^>> mise shims on PATH' <<<"$output")" -eq 1 ]] \
  || { echo "the mise line was not printed exactly once:" >&2; printf '%s\n' "$output" >&2; exit 1; }
grep -Fxq ">> mise shims on PATH: using the real tool directories from 'mise bin-paths' first (2 dirs)" <<<"$output"
[[ "$(grep -c '^via-real test' "$TMP/mise-shim.log")" -eq 2 ]] \
  || { echo "the lanes did not run the real dotnet:" >&2; cat "$TMP/mise-shim.log" >&2; exit 1; }
grep -Fxq "PATH=$TMP/mise-dotnet:$TMP/mise-python:$TMP/shim:$PATH" "$TMP/mise-shim.log.contract-env" \
  || { echo "the contract lane did not inherit the bin-paths dirs, in order, before the shims:" >&2
       grep '^PATH=' "$TMP/mise-shim.log.contract-env" >&2; exit 1; }
contract_python mise-shim
grep -Fxq 'via-real-python contract' "$TMP/mise-shim.log"
refute_grep -E '^via-(mise|root)' "$TMP/mise-shim.log"
# Only python3 is a shim, behind an ordinary dotnet: the dirs go right before the shims, so that dotnet still runs.
mkdir -p "$TMP/py-shim"
ln -s "$TMP/mise-bin/mise" "$TMP/py-shim/python3"
run_gate mise-py-shim env PATH="$FAKE/bin:$TMP/py-shim:$PATH" XE_GATE_CONTRACT_TESTS=run
[[ "$status" -eq 0 ]] || { echo "mise-py-shim run exited $status" >&2; printf '%s\n' "$output" >&2; exit 1; }
[[ "$(grep -c '^>> mise shims on PATH' <<<"$output")" -eq 1 ]] \
  || { echo "the mise line was not printed exactly once:" >&2; printf '%s\n' "$output" >&2; exit 1; }
grep -Fxq "PATH=$FAKE/bin:$TMP/mise-dotnet:$TMP/mise-python:$TMP/py-shim:$PATH" "$TMP/mise-py-shim.log.contract-env" \
  || { echo "the bin-paths dirs were not inserted right before the shims:" >&2
       grep '^PATH=' "$TMP/mise-py-shim.log.contract-env" >&2; exit 1; }
[[ "$(grep -c '^test project=' "$TMP/mise-py-shim.log")" -eq 2 ]] \
  || { echo "the lanes did not run the ordinary dotnet:" >&2; cat "$TMP/mise-py-shim.log" >&2; exit 1; }
contract_python mise-py-shim
grep -Fxq 'via-real-python contract' "$TMP/mise-py-shim.log"
refute_grep -E '^via-(mise|real |root)' "$TMP/mise-py-shim.log"
# The same with the shims entry written with a trailing slash: it still matches, so that dotnet still runs and the
# entry keeps its slash.
run_gate mise-slash-shim env PATH="$FAKE/bin:$TMP/py-shim/:$PATH" XE_GATE_CONTRACT_TESTS=run
[[ "$status" -eq 0 ]] || { echo "mise-slash-shim run exited $status" >&2; printf '%s\n' "$output" >&2; exit 1; }
grep -Fxq "PATH=$FAKE/bin:$TMP/mise-dotnet:$TMP/mise-python:$TMP/py-shim/:$PATH" "$TMP/mise-slash-shim.log.contract-env" \
  || { echo "the bin-paths dirs were not inserted right before the slash-terminated shims entry:" >&2
       grep '^PATH=' "$TMP/mise-slash-shim.log.contract-env" >&2; exit 1; }
[[ "$(grep -c '^test project=' "$TMP/mise-slash-shim.log")" -eq 2 ]] \
  || { echo "the lanes did not run the ordinary dotnet:" >&2; cat "$TMP/mise-slash-shim.log" >&2; exit 1; }
refute_grep -E '^via-(mise|real |root)' "$TMP/mise-slash-shim.log"
# `mise bin-paths` fails: the shims stay first and nothing is said.
run_gate mise-bin-paths-fails env PATH="$TMP/shim:$PATH" DOTNET_ROOT="$TMP/dotnet-root" FAKE_MISE_BIN_PATHS=fail \
  XE_GATE_CONTRACT_TESTS=run
[[ "$status" -eq 0 ]] || { echo "mise-bin-paths-fails run exited $status" >&2; printf '%s\n' "$output" >&2; exit 1; }
refute_grep -F '>> mise shims' <<<"$output"
[[ "$(grep -c '^via-mise test' "$TMP/mise-bin-paths-fails.log")" -eq 2 ]] \
  || { echo "the lanes did not run the shim:" >&2; cat "$TMP/mise-bin-paths-fails.log" >&2; exit 1; }
contract_python mise-bin-paths-fails
grep -Fxq 'via-mise contract' "$TMP/mise-bin-paths-fails.log"
refute_grep -E '^via-(real|root)' "$TMP/mise-bin-paths-fails.log"
# CI: an ordinary dotnet first (setup-dotnet's) wins even with a different one under DOTNET_ROOT. No mise on the
# runner, so none here either: a developer box's own python3/node shims must not trigger the mise path.
run_gate ci-dotnet env GITHUB_ACTIONS=true DOTNET_ROOT="$TMP/dotnet-root" PATH="$FAKE/bin:/usr/bin:/bin"
[[ "$status" -eq 0 ]] || { echo "ci-dotnet run exited $status" >&2; printf '%s\n' "$output" >&2; exit 1; }
refute_grep -F '>> mise shims' <<<"$output"
[[ "$(grep -c '^test project=' "$TMP/ci-dotnet.log")" -eq 2 ]] \
  || { echo "the lanes did not run the ordinary dotnet:" >&2; cat "$TMP/ci-dotnet.log" >&2; exit 1; }
refute_grep '^via-' "$TMP/ci-dotnet.log"

# --- Architecture fail-fast pre-lane ---
# Green: listed before any lane starts, then run beside the lanes with the batched runner's own filter.
grep -Fq 'arch-list --list-tests --treenode-filter /*/XE_Local_AI_Engine.Tests.Architecture/*/*' "$TMP/enrol.log"
grep -Fq 'arch-run --treenode-filter /*/XE_Local_AI_Engine.Tests.Architecture/*/* --maximum-parallel-tests 1' "$TMP/enrol.log"
grep -Fq '>> Fail-fast: Architecture green (2 passed)' <<<"$output"
first_lane="$(grep -nE '^(runner |test project=)' "$TMP/enrol.log" | head -1 | cut -d: -f1)"
arch_line="$(grep -n '^arch-list ' "$TMP/enrol.log" | cut -d: -f1)"
(( arch_line < first_lane )) || { echo "the listing ran after a lane started" >&2; cat "$TMP/enrol.log" >&2; exit 1; }
# Not a row of the summary table: the totals are the lanes' alone.
refute_grep -iE '^architecture' <<<"$output"

# Red: exit 1 with the marker and the failing class; the lanes are stopped (see "fail-fast stops").
run_gate arch-red env FAKE_ARCH_FAIL=1
[[ "$status" -eq 1 ]] || { echo "arch-red exited $status" >&2; printf '%s\n' "$output" >&2; exit 1; }
grep -Fxq 'FAIL-FAST: Architecture conventions red; long lanes stopped' <<<"$output"
grep -Fxq 'FAILED CLASS: LayerDependencyTests' <<<"$output" \
  || { echo "arch-red printed no exact class line:" >&2; printf '%s\n' "$output" >&2; exit 1; }
grep -Fq 'FAILED TEST: Layers_NeverReferenceUp' <<<"$output"
grep -Fxq 'RULE: A leaf never references Host up.' <<<"$output" \
  || { echo "arch-red printed no method RULE line:" >&2; printf '%s\n' "$output" >&2; exit 1; }
run_gate arch-red-class-rule env FAKE_ARCH_FAIL=1 FAKE_ARCH_FAIL_NAME=Layers_Undocumented
grep -Fxq 'RULE: Freezes the layers.' <<<"$output" \
  || { echo "no class-summary RULE fallback:" >&2; printf '%s\n' "$output" >&2; exit 1; }
run_gate arch-red-no-rule env FAKE_ARCH_FAIL=1 FAKE_ARCH_FAIL_NAME=Bare_Rule
grep -Fxq 'FAILED CLASS: BareTests' <<<"$output"
grep -Fxq 'RULE: (no summary)' <<<"$output" \
  || { echo "no '(no summary)' RULE fallback:" >&2; printf '%s\n' "$output" >&2; exit 1; }
run_gate arch-red-no-source env FAKE_ARCH_FAIL=1 FAKE_ARCH_FAIL_NAME=Nowhere_Declared
grep -Fxq 'FAILED CLASS: ? (no source matched Nowhere_Declared)' <<<"$output"
grep -Fxq 'RULE: (no summary)' <<<"$output"
refute_grep -F 'BACKEND GATE GREEN' <<<"$output"

# A filter that matches nothing is a failure, never a pass, and nothing runs after the listing.
run_gate arch-no-match env FAKE_ARCH_NO_MATCH=1
[[ "$status" -eq 1 ]] || { echo "arch-no-match exited $status" >&2; printf '%s\n' "$output" >&2; exit 1; }
grep -Fq '(8 = the filter matched no test)' <<<"$output"
grep -Fq 'FAIL-FAST: Architecture conventions red; long lanes not run' <<<"$output"
refute_grep -E '^(arch-run |runner |test project=)' "$TMP/arch-no-match.log"

# Contaminated pre-lane: void (75) although every lane is green.
run_gate arch-contaminated env FAKE_ARCH_GUARD_EXIT=75
[[ "$status" -eq 75 ]] || { echo "arch-contaminated exited $status" >&2; printf '%s\n' "$output" >&2; exit 1; }
grep -Fq 'RESULT VOID: assemblies changed under the Architecture pre-lane' <<<"$output"
refute_grep -F 'BACKEND GATE GREEN' <<<"$output"

# The escape hatch skips the pre-lane; a red Architecture host is then never even called.
run_gate arch-off env XE_GATE_FAIL_FAST=0 FAKE_ARCH_FAIL=1
[[ "$status" -eq 0 ]] || { echo "arch-off exited $status" >&2; printf '%s\n' "$output" >&2; exit 1; }
refute_grep '^arch-' "$TMP/arch-off.log"
grep -Fq 'BACKEND GATE GREEN' <<<"$output"
# Without the pre-lane the batched lane runs the namespace itself (fake runner 7 + its own 2), totals its own.
grep -Fxq 'runner-args=' "$TMP/arch-off.log" || { echo "arch-off excluded a namespace:" >&2; cat "$TMP/arch-off.log" >&2; exit 1; }
[[ "$(tail -1 "$HISTORY" | cut -f4)" == Tests=9/0/0 ]] || { echo "arch-off row: $(tail -1 "$HISTORY")" >&2; exit 1; }
# An exclusion inherited from the caller never reaches the runner: the exclusion is the gate's own argument.
run_gate arch-off-inherited env XE_GATE_FAIL_FAST=0 XE_EXCLUDE_NAMESPACES=XE_Local_AI_Engine.Tests.Architecture
[[ "$status" -eq 0 ]] || { echo "arch-off-inherited exited $status" >&2; printf '%s\n' "$output" >&2; exit 1; }
if ! grep -Fxq 'runner-args=' "$TMP/arch-off-inherited.log" \
  || ! grep -Fxq 'runner-exclude-env=<unset>' "$TMP/arch-off-inherited.log"; then
  echo "an inherited exclusion reached the runner:" >&2; cat "$TMP/arch-off-inherited.log" >&2; exit 1
fi
grep -Fxq 'runner-ran T1 T2 T3 T4 T5 T6 T7 A1 A2' "$TMP/arch-off-inherited.log"
row="$(tail -1 "$HISTORY")"
for want in Tests=9/0/0 scope=no-build exit=0; do
  grep -Fq "$(printf '\t%s' "$want")" <<<"$row" || { echo "arch-off-inherited row lacks $want: $row" >&2; exit 1; }
done

# Each Architecture test runs once: the batched lane leaves the namespace to the pre-lane, whose green
# pass/fail/skip are added to that lane's totals (fake runner 7 + pre-lane 2), in the table and in Tests=.
run_gate arch-once env XE_EXCLUDE_NAMESPACES=XE_Local_AI_Engine.Tests.Gone
[[ "$status" -eq 0 ]] || { echo "arch-once exited $status" >&2; printf '%s\n' "$output" >&2; exit 1; }
if ! grep -Fxq 'runner-args=--exclude-namespace XE_Local_AI_Engine.Tests.Architecture' "$TMP/arch-once.log" \
  || ! grep -Fxq 'runner-exclude-env=<unset>' "$TMP/arch-once.log"; then
  echo "the batched lane was not told (only) by argument to exclude the namespace:" >&2; cat "$TMP/arch-once.log" >&2; exit 1
fi
grep -Fxq '>> XE-Local-AI-Engine.Tests totals include the Architecture pre-lane (2/0/0 pass/fail/skip)' <<<"$output"
grep -Eq '^XE-Local-AI-Engine\.Tests +9 +0 +0 ' <<<"$output" || { echo "summary row not folded:" >&2; printf '%s\n' "$output" >&2; exit 1; }
[[ "$(tail -1 "$HISTORY" | cut -f4)" == Tests=9/0/0 ]] || { echo "arch-once row: $(tail -1 "$HISTORY")" >&2; exit 1; }
# The pre-lane's per-test report sits where the batched lane's per-namespace TRX of Architecture used to.
ARCH_TRX="$FAKE_REAL/.tmp/backend-test-results/XE-Local-AI-Engine.Tests/XE_Local_AI_Engine.Tests.Architecture/XE_Local_AI_Engine.Tests.Architecture.trx"
[[ "$(grep -c '<UnitTestResult ' "$ARCH_TRX" 2>/dev/null)" == 2 ]] \
  || { echo "no Architecture TRX with 2 results at $ARCH_TRX:" >&2; cat "$TMP/arch-once.log" >&2; exit 1; }
# --- count guard: a green batched lane ran exactly what its host discovers, the pre-lane's counts included ---
grep -Fxq ">> Count guard: XE-Local-AI-Engine.Tests ran all 9 discovered tests, each once in this run's reports" <<<"$output" \
  || { echo "arch-once: no count-guard line:" >&2; printf '%s\n' "$output" >&2; exit 1; }
# A namespace the runner never enumerated: the lane ran 9 of 15. Red, named in red=, and no test name to blame.
run_gate count-short env FAKE_DISCOVERED=15
[[ "$status" -eq 1 ]] || { echo "count-short exited $status" >&2; printf '%s\n' "$output" >&2; exit 1; }
grep -Fq 'COUNT GUARD: XE-Local-AI-Engine.Tests ran 9 tests, its host discovers 15.' <<<"$output"
refute_grep -F 'BACKEND GATE GREEN' <<<"$output"
row="$(tail -1 "$HISTORY")"
for want in reason=tests red=Tests\(count=9/15\) failed=- exit=1; do
  grep -Fq "$(printf '\t%s' "$want")" <<<"$row" || { echo "count-short row lacks $want: $row" >&2; exit 1; }
done
# A surplus is a defect too: the runner's namespace filters partition the module.
run_gate count-surplus env FAKE_DISCOVERED=5
[[ "$status" -eq 1 ]] || { echo "count-surplus exited $status" >&2; printf '%s\n' "$output" >&2; exit 1; }
grep -Fq 'COUNT GUARD: XE-Local-AI-Engine.Tests ran 9 tests, its host discovers 5.' <<<"$output"
# A listing without its summary leaves the guard no total: setup error before any lane.
run_gate count-no-summary env FAKE_DISCOVERED=none
[[ "$status" -eq 1 ]] || { echo "count-no-summary exited $status" >&2; printf '%s\n' "$output" >&2; exit 1; }
grep -Fq 'listed no readable test rows' <<<"$output"
refute_grep '^runner ' "$TMP/count-no-summary.log"
# An already red lane keeps its own verdict; a shard and --siblings-only never list.
run_gate count-red-lane env FAKE_DISCOVERED=15 FAKE_RUNNER_EXIT=1
[[ "$status" -eq 1 ]] || { echo "count-red-lane exited $status" >&2; printf '%s\n' "$output" >&2; exit 1; }
grep -Fq "$(printf '\tred=Tests(exit=1)\t')" <(tail -1 "$HISTORY")
refute_grep -F 'COUNT GUARD' <<<"$output"
run_gate count-shard env FAKE_DISCOVERED=15 TEST_SHARD=1/4
[[ "$status" -eq 0 ]] || { echo "count-shard exited $status" >&2; printf '%s\n' "$output" >&2; exit 1; }
refute_grep '^discovery-list' "$TMP/count-shard.log"
GATE_ARGS=(--siblings-only)
run_gate count-siblings env FAKE_DISCOVERED=15
GATE_ARGS=()
[[ "$status" -eq 0 ]] || { echo "count-siblings exited $status" >&2; printf '%s\n' "$output" >&2; exit 1; }
refute_grep '^discovery-list' "$TMP/count-siblings.log"

# --- the batched lane's own evidence: summary, Architecture report, coverage and shard ownership ---
# A TRX that disagrees with the folded counts leaves the batched lane uncertified.
run_gate arch-trx-short env FAKE_ARCH_TRX_RESULTS=1
[[ "$status" -eq 1 ]] || { echo "arch-trx-short exited $status" >&2; printf '%s\n' "$output" >&2; exit 1; }
grep -Fq "does not reconcile with the run's 2/0/0 pass/fail/skip (TRX results/distinct/passed/failed/skipped: 1 1 1 0 0)" <<<"$output" \
  || { echo "arch-trx-short output:" >&2; printf '%s\n' "$output" >&2; exit 1; }
grep -Fq "$(printf '\tred=Tests(no-architecture-counts)\t')" <(tail -1 "$HISTORY") \
  || { echo "arch-trx-short row: $(tail -1 "$HISTORY")" >&2; exit 1; }
# The TRX is parsed, not counted by its tags: a document cut after its last result, and one whose result says Failed
# while the run's summary says passed, fold nothing either.
for mode in truncated failed; do
  run_gate "arch-trx-$mode" env FAKE_ARCH_TRX="$mode"
  [[ "$status" -eq 1 ]] || { echo "arch-trx-$mode exited $status" >&2; printf '%s\n' "$output" >&2; exit 1; }
  grep -Fq "$(printf '\tred=Tests(no-architecture-counts)\t')" <(tail -1 "$HISTORY") \
    || { echo "arch-trx-$mode row: $(tail -1 "$HISTORY")" >&2; exit 1; }
done
grep -Fq "TRX results/distinct/passed/failed/skipped: 2 2 1 1 0" <<<"$output" \
  || { echo "arch-trx-failed output:" >&2; printf '%s\n' "$output" >&2; exit 1; }

# --- a failed test is red whatever its host exited, in every lane ---
# A sibling whose summary says Failed! with a zero exit (MTP's exit-code-ignore setting).
run_gate sibling-failed-exit0 env FAKE_FAILED_TEST=Mixed_Failure FAKE_FAILED_EXIT=0
[[ "$status" -eq 1 ]] || { echo "sibling-failed-exit0 exited $status" >&2; printf '%s\n' "$output" >&2; exit 1; }
row="$(tail -1 "$HISTORY")"
for want in reason=tests 'red=AI.Agent.Tests(failed=1),Client.Persistence.Tests(failed=1)' failed=Mixed_Failure exit=1; do
  grep -Fq "$(printf '\t%s' "$want")" <<<"$row" || { echo "sibling-failed-exit0 row lacks $want: $row" >&2; exit 1; }
done
# A green sibling needs one current TRX whose pass/fail/skip is its complete summary's: a green console beside a
# failed TRX row, no TRX, one test ID under all three results, a summary missing a count, and a total that is not the
# sum of its counts are each red.
for spec in 'trx-failed FAKE_FAILED_TRX=Hidden_Failure trx-outcomes=0/1/0' 'no-trx FAKE_SIBLING_NO_TRX=1 trx-reports=0' \
  'dup-trx FAKE_SIBLING_DUP_TRX=1 trx-ids=1/3' \
  'no-skipped FAKE_SUMMARY_DROP=skipped incomplete-summary' 'bad-total FAKE_SUMMARY_TOTAL=4 summary-mismatch'; do
  read -r name knob verdict <<<"$spec"
  run_gate "sibling-$name" env "$knob"
  row="$(tail -1 "$HISTORY")"
  if [[ "$status" -ne 1 ]] || ! grep -Fq "$(printf '\tred=AI.Agent.Tests(%s),Client.Persistence.Tests(%s)\t' "$verdict" "$verdict")" <<<"$row"; then
    echo "sibling-$name: $status $row" >&2; printf '%s\n' "$output" >&2; exit 1
  fi
  # The failed row no console line printed is still named.
  [[ "$name" != trx-failed ]] || grep -Fq "$(printf '\tfailed=Hidden_Failure\t')" <<<"$row" \
    || { echo "sibling-trx-failed named no failure: $row" >&2; exit 1; }
done
# A TRX written within the marker's own timestamp tick is this run's: the coarse file clock stamps both alike.
mkdir -p "$TMP/same-tick-tmp"
run_gate sibling-same-tick env FAKE_TRX_SAME_TICK=1 TMPDIR="$TMP/same-tick-tmp"
[[ "$status" -eq 0 ]] || { echo "sibling-same-tick exited $status" >&2; printf '%s\n' "$output" >&2; exit 1; }
# The batched runner's complete, green-worded summary that still counts failures.
run_gate runner-failed-exit0 env FAKE_RUNNER_SUMMARY=mixed
[[ "$status" -eq 1 ]] || { echo "runner-failed-exit0 exited $status" >&2; printf '%s\n' "$output" >&2; exit 1; }
grep -Fq "$(printf '\tred=Tests(failed=2)\t')" <(tail -1 "$HISTORY") \
  || { echo "runner-failed-exit0 row: $(tail -1 "$HISTORY")" >&2; exit 1; }
# The Architecture pre-lane: a failure under a zero exit is the fail-fast red.
run_gate arch-failed-exit0 env FAKE_ARCH_FAIL=1 FAKE_ARCH_FAIL_EXIT=0
[[ "$status" -eq 1 ]] || { echo "arch-failed-exit0 exited $status" >&2; printf '%s\n' "$output" >&2; exit 1; }
grep -Fxq 'FAIL-FAST: Architecture conventions red; long lanes stopped' <<<"$output"

# --- the count guard reads this run's TRX row by row: every discovered test once, by test ID, as the summary says ---
# One test run twice in place of another keeps the total at 9: 7 rows have one result, T1 two and T7 none.
run_gate trx-substitution env FAKE_RUNNER_DUP=1
[[ "$status" -eq 1 ]] || { echo "trx-substitution exited $status" >&2; printf '%s\n' "$output" >&2; exit 1; }
grep -Fq 'COUNT GUARD: the 8 TRX and 8 sidecar(s) of this run hold 9 results, 7 of the 9 discovered test IDs matched, 9/0/0 pass/fail/skip against the summary'"'"'s 9/0/0.' <<<"$output" \
  || { echo "trx-substitution output:" >&2; printf '%s\n' "$output" >&2; exit 1; }
grep -Fq "$(printf '\tred=Tests(trx=7/9)\t')" <(tail -1 "$HISTORY") \
  || { echo "trx-substitution row: $(tail -1 "$HISTORY")" >&2; exit 1; }
# A row of the same method that discovery never listed, in T7's place: every ID distinct, every total equal.
run_gate trx-unseen env FAKE_RUNNER_UNSEEN=1
[[ "$status" -eq 1 ]] || { echo "trx-unseen exited $status" >&2; printf '%s\n' "$output" >&2; exit 1; }
grep -Fq '1 result(s) of a test ID discovery does not list' <<<"$output" \
  || { echo "trx-unseen output:" >&2; printf '%s\n' "$output" >&2; exit 1; }
grep -Fq "$(printf '\tred=Tests(trx=8/9)\t')" <(tail -1 "$HISTORY") \
  || { echo "trx-unseen row: $(tail -1 "$HISTORY")" >&2; exit 1; }
# A result without a test ID is unreadable evidence, not one more distinct test.
run_gate trx-no-id env FAKE_RUNNER_NO_ID=1
[[ "$status" -eq 1 ]] || { echo "trx-no-id exited $status" >&2; printf '%s\n' "$output" >&2; exit 1; }
grep -Fq "result 'T7' has no testId" <<<"$output" || { echo "trx-no-id output:" >&2; printf '%s\n' "$output" >&2; exit 1; }
grep -Fq "$(printf '\tred=Tests(trx=0/9)\t')" <(tail -1 "$HISTORY") \
  || { echo "trx-no-id row: $(tail -1 "$HISTORY")" >&2; exit 1; }
# A result the TRX records as Failed while the runner's summary passed it: the rows all match, the outcomes do not.
run_gate trx-failed-outcome env FAKE_RUNNER_TRX_FAILED=1
[[ "$status" -eq 1 ]] || { echo "trx-failed-outcome exited $status" >&2; printf '%s\n' "$output" >&2; exit 1; }
grep -Fq "$(printf '\tred=Tests(trx-outcomes=8/1/0)\t')" <(tail -1 "$HISTORY") \
  || { echo "trx-failed-outcome row: $(tail -1 "$HISTORY")" >&2; printf '%s\n' "$output" >&2; exit 1; }
# Totals without the per-unit reports behind them certify nothing.
run_gate trx-missing env FAKE_RUNNER_NO_TRX=1
[[ "$status" -eq 1 ]] || { echo "trx-missing exited $status" >&2; printf '%s\n' "$output" >&2; exit 1; }
grep -Fq "$(printf '\tred=Tests(trx=2/9)\t')" <(tail -1 "$HISTORY") \
  || { echo "trx-missing row: $(tail -1 "$HISTORY")" >&2; exit 1; }
# The test IDs come from the TUnit sidecars: a unit whose TRX is complete but whose sidecar is missing leaves its
# test unmatched, and the TRX's 9 results against the sidecars' 8 disagree.
run_gate trx-no-sidecar env FAKE_RUNNER_NO_SIDECAR=1
[[ "$status" -eq 1 ]] || { echo "trx-no-sidecar exited $status" >&2; printf '%s\n' "$output" >&2; exit 1; }
grep -Fq '9 TRX result(s) against 8 sidecar result(s)' <<<"$output" \
  || { echo "trx-no-sidecar output:" >&2; printf '%s\n' "$output" >&2; exit 1; }
grep -Fq "$(printf '\tred=Tests(trx=8/9)\t')" <(tail -1 "$HISTORY") \
  || { echo "trx-no-sidecar row: $(tail -1 "$HISTORY")" >&2; exit 1; }
# An inherited switch that would drop the sidecar is cleared for the Architecture pre-lane, so its IDs still count.
run_gate trx-html-off env TUNIT_DISABLE_HTML_REPORTER=1 TUNIT_DISABLE_JSON_REPORT=1
[[ "$status" -eq 0 ]] || { echo "trx-html-off exited $status" >&2; printf '%s\n' "$output" >&2; exit 1; }
# Coverage mode keeps its tree: only this run's TRX count, so an earlier run's stale report is not a duplicate.
run_gate trx-coverage-1 env COVERAGE_DIR="$TMP/trx-cov"
mkdir -p "$TMP/trx-cov/XE-Local-AI-Engine.Tests/stale"
cp "$TMP/trx-cov/XE-Local-AI-Engine.Tests/unit0/unit0.trx" "$TMP/trx-cov/XE-Local-AI-Engine.Tests/stale/old.trx"
touch -d '2000-01-01' "$TMP/trx-cov/XE-Local-AI-Engine.Tests/stale/old.trx"
run_gate trx-coverage-2 env COVERAGE_DIR="$TMP/trx-cov"
[[ "$status" -eq 0 ]] || { echo "trx-coverage-2 exited $status" >&2; printf '%s\n' "$output" >&2; exit 1; }
# A retired unit's directory (a namespace since renamed) keeps its report and sidecar, whatever their date: this run's
# units.txt does not list it, so it adds nothing to a green run's reconciliation.
mkdir -p "$TMP/trx-cov/XE-Local-AI-Engine.Tests/retired"
cp "$TMP/trx-cov/XE-Local-AI-Engine.Tests/unit0/"* "$TMP/trx-cov/XE-Local-AI-Engine.Tests/retired/"
touch -d '+1 day' "$TMP/trx-cov/XE-Local-AI-Engine.Tests/retired/"*
run_gate trx-coverage-retired env COVERAGE_DIR="$TMP/trx-cov"
[[ "$status" -eq 0 ]] || { echo "trx-coverage-retired exited $status" >&2; printf '%s\n' "$output" >&2; exit 1; }

# --- a sibling's report is the one file this run named: an earlier run's never stands in, whatever its date ---
# Two runs over one retained COVERAGE_DIR, the second writing no report: the first run's, future-dated or stamped
# within the second's first tick, leave it red for its missing report. A fresh report beside them is green.
for stale in future same-tick; do
  run_gate "stale-sibling-$stale-1" env COVERAGE_DIR="$TMP/stale-$stale"
  [[ "$status" -eq 0 ]] || { echo "stale-sibling-$stale-1 exited $status" >&2; printf '%s\n' "$output" >&2; exit 1; }
  knobs=(FAKE_SIBLING_NO_TRX=1)
  if [[ "$stale" == future ]]; then
    find "$TMP/stale-$stale" -mindepth 2 -maxdepth 2 -name '*.trx' -exec touch -d '+1 day' {} +
  else
    mkdir -p "$TMP/stale-$stale-tmp"
    knobs+=(FAKE_STALE_SAME_TICK=1 TMPDIR="$TMP/stale-$stale-tmp")
  fi
  run_gate "stale-sibling-$stale-2" env COVERAGE_DIR="$TMP/stale-$stale" "${knobs[@]}"
  if [[ "$status" -ne 1 ]] \
    || ! grep -Fq "$(printf '\tred=AI.Agent.Tests(trx-reports=0),Client.Persistence.Tests(trx-reports=0)\t')" <(tail -1 "$HISTORY") \
    || ! grep -Fq "this run's TRX: none" <<<"$output"; then
    echo "stale-sibling-$stale-2 exited $status: $(tail -1 "$HISTORY")" >&2; printf '%s\n' "$output" >&2; exit 1
  fi
done
run_gate stale-sibling-fresh env COVERAGE_DIR="$TMP/stale-future"
[[ "$status" -eq 0 ]] || { echo "stale-sibling-fresh exited $status" >&2; printf '%s\n' "$output" >&2; exit 1; }

# --- the discovery listing goes to a fresh file of this run's own, which it names ---
# A FIFO or a link planted at the former fixed name in a retained COVERAGE_DIR neither blocks nor redirects it.
mkdir -p "$TMP/disc-cov"
mkfifo "$TMP/disc-cov/discovery.json"
run_gate discovery-fifo env COVERAGE_DIR="$TMP/disc-cov" timeout -k 5 60
[[ "$status" -eq 0 ]] || { echo "discovery-fifo exited $status" >&2; printf '%s\n' "$output" >&2; exit 1; }
disc_log="$(sed -nE 's/^>> XE-Local-AI-Engine\.Tests discovers 9 tests \(count guard; listing: (.*)\)$/\1/p' <<<"$output")"
[[ "$disc_log" == "$TMP/disc-cov/discovery.json."* && -f "$disc_log" && ! -L "$disc_log" ]] \
  || { echo "discovery-fifo listing at '$disc_log':" >&2; printf '%s\n' "$output" >&2; exit 1; }
[[ "$(grep -o '"uid"' "$disc_log" | wc -l)" -eq 9 ]]
rm -f "$TMP/disc-cov/discovery.json"
: >"$TMP/disc-outside"
ln -s "$TMP/disc-outside" "$TMP/disc-cov/discovery.json"
run_gate discovery-link env COVERAGE_DIR="$TMP/disc-cov"
[[ "$status" -eq 0 && ! -s "$TMP/disc-outside" ]] \
  || { echo "discovery-link: $status, outside: $(cat "$TMP/disc-outside")" >&2; printf '%s\n' "$output" >&2; exit 1; }

# A batched runner that exits 0 without its own summary is red, whatever the green pre-lane passed.
run_gate runner-no-summary env FAKE_RUNNER_SUMMARY=none
[[ "$status" -eq 1 ]] || { echo "runner-no-summary exited $status" >&2; printf '%s\n' "$output" >&2; exit 1; }
grep -Fq "$(printf '\tred=Tests(no-summary)\t')" <(tail -1 "$HISTORY") \
  || { echo "runner-no-summary row: $(tail -1 "$HISTORY")" >&2; exit 1; }
# Without its runner's TOTAL line the lane's unit seconds are incomplete: "-".
grep -Fq "$(printf '\tunitsec=-\texit=1')" <(tail -1 "$HISTORY") || { echo "runner-no-summary unitsec: $(tail -1 "$HISTORY")" >&2; exit 1; }
refute_grep -F 'totals include the Architecture pre-lane' <<<"$output"
# A complete summary with nothing passed stays hollow: the pre-lane's passes are not folded into it.
run_gate runner-zero-pass env FAKE_RUNNER_SUMMARY=zero
[[ "$status" -eq 1 ]] || { echo "runner-zero-pass exited $status" >&2; printf '%s\n' "$output" >&2; exit 1; }
grep -Fq "$(printf '\tred=Tests(hollow)\t')" <(tail -1 "$HISTORY") \
  || { echo "runner-zero-pass row: $(tail -1 "$HISTORY")" >&2; exit 1; }

# Coverage mode: the instrumented runner owns the namespace, once; no pre-lane, nothing folded.
run_gate arch-coverage env COVERAGE_DIR="$TMP/arch-cov"
[[ "$status" -eq 0 ]] || { echo "arch-coverage exited $status" >&2; printf '%s\n' "$output" >&2; exit 1; }
refute_grep '^arch-' "$TMP/arch-coverage.log"
grep -Fxq 'runner-args=' "$TMP/arch-coverage.log"
[[ "$(tail -1 "$HISTORY" | cut -f4)" == Tests=9/0/0 ]] || { echo "arch-coverage row: $(tail -1 "$HISTORY")" >&2; exit 1; }

# Shards: Architecture stays in the runner's partition, so the shards' union is the unsharded run, once each.
unsharded="$(sed -nE 's/^(runner|arch)-ran //p' "$TMP/arch-once.log" | tr ' ' '\n' | sort)"
sharded=""
shard_pass=0
for i in 0 1 2 3; do
  run_gate "arch-shard-$i" env TEST_GROUPS=4 TEST_SHARD="$i/4"
  [[ "$status" -eq 0 ]] || { echo "arch-shard-$i exited $status" >&2; printf '%s\n' "$output" >&2; exit 1; }
  sharded+="$(sed -nE 's/^(runner|arch)-ran //p' "$TMP/arch-shard-$i.log")"$'\n'
  shard_pass=$((shard_pass + $(tail -1 "$HISTORY" | cut -f4 | sed -E 's/^Tests=([0-9]+).*/\1/')))
done
[[ "$(tr ' ' '\n' <<<"$sharded" | grep . | sort)" == "$unsharded" && "$shard_pass" -eq 9 ]] \
  || { echo "shards ran $(tr '\n' ' ' <<<"$sharded") ($shard_pass passed), unsharded $(tr '\n' ' ' <<<"$unsharded")" >&2; exit 1; }

# --- gate history: one tab-separated line per run, appended, on every exit path ---
# Arguments: the line count expected now, then fields 0-9 and the exit field (always the last; the count varies with
# the enrolled siblings);
# "*" skips a field, "~re" is a regex. reason= and skips= are checked by assert_reason.
# HISTORY_FILE overrides the log read (the real-git fixture keeps its own).
assert_history() {
  local want_lines="$1" i want got file="${HISTORY_FILE:-$HISTORY}"; shift
  [[ "$(wc -l <"$file")" -eq "$want_lines" ]] \
    || { echo "history has $(wc -l <"$file") lines, wanted $want_lines" >&2; cat "$file" >&2; exit 1; }
  local -a f
  IFS=$'\t' read -r -a f < <(tail -1 "$file")
  for ((i = 0; i < 11; i++)); do
    want="${*:i+1:1}"; got="${f[i]:-}"
    (( i == 10 )) && got="${f[-1]:-}"
    [[ "$want" == "*" ]] && continue
    if [[ "$want" == ~* ]]; then [[ "$got" =~ ${want#\~} ]] && continue
    elif [[ "$got" == "$want" ]]; then continue; fi
    echo "history field $i is '$got', wanted '$want': $(tail -1 "$file")" >&2; exit 1
  done
}
# The last line's reason= and skips= fields (11 and 12), exactly.
assert_reason() {
  local -a f
  IFS=$'\t' read -r -a f < <(tail -1 "${HISTORY_FILE:-$HISTORY}")
  [[ "${f[10]:-} ${f[11]:-}" == "reason=$1 skips=$2" ]] \
    || { echo "history has '${f[10]:-} ${f[11]:-}', wanted 'reason=$1 skips=$2'" >&2; exit 1; }
}
# The last line's unreported=, failed=, flakes= and ratchets= fields (13 to 16), exactly.
assert_extra() {
  local -a f
  IFS=$'\t' read -r -a f < <(tail -1 "${HISTORY_FILE:-$HISTORY}")
  [[ "${f[12]:-} ${f[13]:-} ${f[14]:-} ${f[15]:-}" == "$*" ]] \
    || { echo "history has '${f[12]:-} ${f[13]:-} ${f[14]:-} ${f[15]:-}', wanted '$*'" >&2; exit 1; }
}
# The last line's lanes= field (17) against a regex.
assert_lanes() {
  local -a f
  IFS=$'\t' read -r -a f < <(tail -1 "${HISTORY_FILE:-$HISTORY}")
  [[ "${f[16]:-}" =~ $1 ]] || { echo "history has '${f[16]:-}', wanted /$1/" >&2; exit 1; }
}
history_lines() { if [[ -f "$HISTORY" ]]; then wc -l <"$HISTORY"; else echo 0; fi; }
n="$(history_lines)"
run_gate history-green env
[[ "$status" -eq 0 ]]
# Exactly one line although two instances ran (the unlocked one and the one under the lock). The fake
# repository is not a git checkout, so the tip is "-"; NO_BUILD makes the scope no-build.
assert_history $((n + 1)) '~^20[0-9]{2}-[0-9]{2}-[0-9]{2}T' "$FAKE_REAL" - Tests=9/0/0 Persistence=3/0/0 \
  Agent=3/0/0 Cli= Contracts=skipped scope=no-build '~^wall=[0-9]+$' exit=0
assert_reason ok ''
assert_extra unreported=0 failed=- flakes=- "ratchets=$RATCHETS"
# Every finished lane's wall, sorted by name, the pre-lane included.
assert_lanes '^lanes=AI\.Agent\.Tests:[0-9]+,Client\.Persistence\.Tests:[0-9]+,Tests:[0-9]+,architecture:[0-9]+$'
run_gate history-fail-fast env FAKE_ARCH_FAIL=1
[[ "$status" -eq 1 ]]
assert_history $((n + 2)) '*' "$FAKE_REAL" '*' Tests= Persistence= Agent= Cli= Contracts=skipped '*' '*' exit=1
assert_reason fail-fast ''
assert_extra unreported=0 failed=Layers_NeverReferenceUp flakes=- "ratchets=$RATCHETS"
# The stopped lanes' results are discarded; the pre-lane's wall stays.
assert_lanes '^lanes=architecture:[0-9]+$'
run_gate history-lock env FAKE_LOCK_EXIT=69
[[ "$status" -eq 69 ]] || { echo "history-lock exited $status" >&2; exit 1; }
assert_history $((n + 3)) '*' "$FAKE_REAL" '*' Tests= Persistence= Agent= Cli= Contracts= scope=no-build '*' exit=69
assert_reason lock-timeout ''
assert_lanes '^lanes=$'
run_gate history-contract env FAKE_GIT_DIFF=$'scripts/dev-start.sh\n'
assert_history $((n + 4)) '*' '*' '*' Tests=9/0/0 '*' '*' '*' Contracts=5/0/0 '*' '*' exit=0
assert_lanes '^lanes=AI\.Agent\.Tests:[0-9]+,Client\.Persistence\.Tests:[0-9]+,Tests:[0-9]+,architecture:[0-9]+,release-contract-tests:[0-9]+$'
run_gate history-void env XE_GATE_FAIL_FAST=0 FAKE_GUARD_EXIT=75
[[ "$status" -eq 75 ]]
assert_history $((n + 5)) '*' '*' '*' Tests=9/0/0 Persistence=3/0/0 Agent=3/0/0 Cli= '*' '*' '*' exit=75
assert_reason contaminated ''
# A wrapper that fails before it runs the gate (a usage error, exit 2) still leaves exactly one line.
run_gate history-wrapper-usage env FAKE_LOCK_EXIT=2
[[ "$status" -eq 2 ]] || { echo "history-wrapper-usage exited $status" >&2; exit 1; }
assert_history $((n + 6)) '*' "$FAKE_REAL" '*' Tests= Persistence= Agent= Cli= Contracts= '*' '*' exit=2
assert_reason setup ''
# scope: full only for a run that built and ran every lane unsharded; otherwise the first that applies.
run_gate history-scope-full env NO_BUILD=
[[ "$status" -eq 0 ]] || { echo "history-scope-full exited $status" >&2; printf '%s\n' "$output" >&2; exit 1; }
assert_history $((n + 7)) '*' '*' '*' Tests=9/0/0 '*' '*' '*' '*' scope=full '*' exit=0
run_gate history-scope-coverage env NO_BUILD= COVERAGE_DIR="$TMP/scope-cov" XE_GATE_FAIL_FAST=0
assert_history $((n + 8)) '*' '*' '*' '*' '*' '*' '*' '*' scope=full '*' exit=0
run_gate history-scope-shard env NO_BUILD= TEST_SHARD=1/4
assert_history $((n + 9)) '*' '*' '*' '*' '*' '*' '*' '*' scope=shard '*' exit=0
run_gate history-scope-groups env NO_BUILD= TEST_GROUPS=16
assert_history $((n + 10)) '*' '*' '*' '*' '*' '*' '*' '*' scope=shard '*' exit=0
GATE_ARGS=(--siblings-only)
run_gate history-scope-siblings env NO_BUILD=
assert_history $((n + 11)) '*' '*' '*' Tests= '*' '*' '*' '*' scope=siblings-only '*' exit=0
grep -Fq "$(printf '\tunitsec=-\texit=0')" <(tail -1 "$HISTORY") || { echo "siblings-only unitsec: $(tail -1 "$HISTORY")" >&2; exit 1; }
# The compiler servers are shut down before the build and again after it, before the first lane.
build_steps="$(grep -E '^build' "$TMP/history-scope-siblings.log" | sed -E 's/^build .*\.slnx$/build/' | paste -sd' ')"
[[ "$build_steps" == "build-server shutdown build build-server shutdown" ]] \
  || { echo "build steps were '$build_steps'" >&2; exit 1; }
(( $(grep -n '^build-server' "$TMP/history-scope-siblings.log" | tail -1 | cut -d: -f1) \
   < $(grep -n '^test project=' "$TMP/history-scope-siblings.log" | head -1 | cut -d: -f1) )) \
  || { echo "a lane started before the post-build shutdown" >&2; cat "$TMP/history-scope-siblings.log" >&2; exit 1; }
run_gate history-scope-siblings-nobuild env
GATE_ARGS=()
assert_history $((n + 12)) '*' '*' '*' '*' '*' '*' '*' '*' scope=no-build '*' exit=0
# A build that failed never ran: no-build, whatever was asked for.
run_gate history-scope-build-red env NO_BUILD= FAKE_BUILD_EXIT=1
assert_history $((n + 13)) '*' '*' '*' '*' '*' '*' '*' '*' scope=no-build '*' exit=1
assert_reason build ''
# A contract lane the diff needed but an override or a runner suppressed is a bypass, not a full run;
# Contracts= reads skipped either way, so only scope tells them apart.
run_gate history-scope-contracts-skip env NO_BUILD= XE_GATE_CONTRACT_TESTS=skip FAKE_GIT_DIFF=$'scripts/dev-start.sh\n'
[[ "$status" -eq 0 ]] || { echo "history-scope-contracts-skip exited $status" >&2; printf '%s\n' "$output" >&2; exit 1; }
assert_history $((n + 14)) '*' '*' '*' Tests=9/0/0 '*' '*' '*' Contracts=skipped scope=contracts-skipped '*' exit=0
grep -Fq 'history records scope=contracts-skipped' <<<"$output"
run_gate history-scope-contracts-gha env NO_BUILD= GITHUB_ACTIONS=true FAKE_GIT_DIFF=$'scripts/dev-start.sh\n'
assert_history $((n + 15)) '*' '*' '*' '*' '*' '*' '*' Contracts=skipped scope=contracts-skipped '*' exit=0
run_gate history-scope-contracts-run env NO_BUILD= XE_GATE_CONTRACT_TESTS=run FAKE_GIT_DIFF=$'scripts/dev-start.sh\n'
assert_history $((n + 16)) '*' '*' '*' '*' '*' '*' '*' Contracts=5/0/0 scope=full '*' exit=0
run_gate history-scope-contracts-auto env NO_BUILD= FAKE_GIT_DIFF=$'scripts/dev-start.sh\n'
assert_history $((n + 17)) '*' '*' '*' '*' '*' '*' '*' Contracts=5/0/0 scope=full '*' exit=0
# Nothing relevant changed: skipping the lane bypassed nothing, by override or not.
run_gate history-scope-contracts-unneeded env NO_BUILD= FAKE_GIT_DIFF=$'README.md\n'
assert_history $((n + 18)) '*' '*' '*' '*' '*' '*' '*' Contracts=skipped scope=full '*' exit=0
run_gate history-scope-contracts-skip-unneeded env NO_BUILD= XE_GATE_CONTRACT_TESTS=skip FAKE_GIT_DIFF=$'README.md\n'
assert_history $((n + 19)) '*' '*' '*' '*' '*' '*' '*' Contracts=skipped scope=full '*' exit=0
refute_grep -F 'contracts-skipped' <<<"$output"
# Precedence: an earlier partial scope still wins over contracts-skipped.
GATE_ARGS=(--siblings-only)
run_gate history-scope-contracts-siblings env NO_BUILD= XE_GATE_CONTRACT_TESTS=skip FAKE_GIT_DIFF=$'scripts/dev-start.sh\n'
GATE_ARGS=()
assert_history $((n + 20)) '*' '*' '*' '*' '*' '*' '*' Contracts=skipped scope=siblings-only '*' exit=0
# failed= stops at three distinct names (the FAILED TEST lines' sorted order), and one RULE line per test.
run_gate history-failed-cap env FAKE_ARCH_FAIL=1 FAKE_ARCH_FAIL_NAME='D_Four C_Three(1) C_Three(2) B_Two A_One'
[[ "$(grep -c '^RULE: ' <<<"$output")" -eq 5 ]] || { echo "wanted 5 RULE lines:" >&2; printf '%s\n' "$output" >&2; exit 1; }
assert_history $((n + 21)) '*' '*' '*' Tests= '*' '*' '*' '*' '*' '*' exit=1
assert_extra unreported=0 failed=A_One,B_Two,C_Three flakes=- "ratchets=$RATCHETS"
# Cli= is the XE-Local-AI-Engine.Cli.Tests lane, empty above because the fixture solution does not enrol it.
write_solution "${ALL_PROJECTS[@]}" XE-Local-AI-Engine.Cli.Tests
run_gate history-cli env
write_solution "${ALL_PROJECTS[@]}"
[[ "$status" -eq 0 ]] || { echo "history-cli exited $status" >&2; printf '%s\n' "$output" >&2; exit 1; }
assert_history $((n + 22)) '*' '*' '*' Tests=9/0/0 Persistence=3/0/0 Agent=3/0/0 Cli=3/0/0 Contracts=skipped '*' '*' exit=0
# A fourth sibling is recorded under its short name, after the three canonical fields, which keep their places.
write_solution "${ALL_PROJECTS[@]}" XE-Local-AI-Engine.Cli.Tests XE-Local-AI-Engine.Extra.Tests
run_gate history-fourth env
write_solution "${ALL_PROJECTS[@]}"
[[ "$status" -eq 0 ]] || { echo "history-fourth exited $status" >&2; printf '%s\n' "$output" >&2; exit 1; }
assert_history $((n + 23)) '*' '*' '*' Tests=9/0/0 Persistence=3/0/0 Agent=3/0/0 Cli=3/0/0 Extra=3/0/0 Contracts=skipped '*' exit=0
# Enrolment refuses (exit 2, nothing run, the row still written) a solution whose projects the row cannot tell apart:
# two paths of one file name (either separator), two distinct names with one short name, and a short name the row
# reserves for a fixed field or lane (scripts/lib/gate-row-names.sh; spelled out here so a dropped one fails).
write_solution_paths() {
  { echo '<Solution>'; printf '    <Project Path="%s"/>\n' "$@"; echo '</Solution>'; } >"$FAKE/XE-Local-AI-Engine.slnx"
}
RESERVED_ROW_NAMES=(Tests Persistence Agent Cli Contracts scope wall reason skips unreported failed flakes ratchets lanes
  red lockwait unitsec exit lane lane-exit frontend openapi architecture release-contract-tests)
refusals=('same-file a/XE-Local-AI-Engine.Extra.Tests.csproj b\XE-Local-AI-Engine.Extra.Tests.csproj'
  'two-cli XE-Local-AI-Engine.Cli.Tests/XE-Local-AI-Engine.Cli.Tests.csproj XE-Local-AI-Engine.Foo.Cli.Tests/XE-Local-AI-Engine.Foo.Cli.Tests.csproj')
for name in "${RESERVED_ROW_NAMES[@]}"; do refusals+=("reserved-$name XE-Local-AI-Engine.Other.$name.Tests/XE-Local-AI-Engine.Other.$name.Tests.csproj"); done
for spec in "${refusals[@]}"; do
  read -r -a paths <<<"$spec"
  write_solution_paths XE-Local-AI-Engine.Tests/XE-Local-AI-Engine.Tests.csproj \
    XE-Local-AI-Engine.AI.Agent.Tests/XE-Local-AI-Engine.AI.Agent.Tests.csproj "${paths[@]:1}"
  n="$(history_lines)"
  run_gate "names-${paths[0]}" env
  if [[ "$status" -ne 2 ]] || ! grep -Fq 'the gate-history row cannot name every enrolled test project' <<<"$output" \
    || grep -q '^test project=' "$TMP/names-${paths[0]}.log"; then
    echo "names-${paths[0]} exited $status" >&2; printf '%s\n' "$output" >&2; exit 1
  fi
  assert_history $((n + 1)) '*' "$FAKE_REAL" '*' Tests= Persistence= Agent= Cli= Contracts= '*' '*' exit=2
  assert_reason setup ''
done
# A solution written with Windows separators enrols the same modules: the batched one is found, and a sibling's
# width override (keyed by its file name) still applies.
write_solution_paths 'XE-Local-AI-Engine.Tests\XE-Local-AI-Engine.Tests.csproj' \
  'XE-Local-AI-Engine.AI.Agent.Tests\XE-Local-AI-Engine.AI.Agent.Tests.csproj' \
  'XE-Local-AI-Engine.Client.Persistence.Tests\XE-Local-AI-Engine.Client.Persistence.Tests.csproj'
run_gate backslash-paths env XE_TEST_WIDTH_AI_Agent_Tests=3
write_solution "${ALL_PROJECTS[@]}"
[[ "$status" -eq 0 ]] || { echo "backslash-paths exited $status" >&2; printf '%s\n' "$output" >&2; exit 1; }
if ! grep -q '^test project=XE-Local-AI-Engine.AI.Agent.Tests/.* max=3 ' "$TMP/backslash-paths.log" \
  || ! grep -q '^test project=XE-Local-AI-Engine.Client.Persistence.Tests/.* max=4 ' "$TMP/backslash-paths.log"; then
  echo "backslash-paths widths:" >&2; cat "$TMP/backslash-paths.log" >&2; exit 1
fi

# --- fail-fast stops: the Architecture run is concurrent with the lanes, and its verdict outranks theirs ---
# No process a lane started may outlive the gate: bounded, because a KILLed grandchild can linger for a moment.
await_no_survivors() {
  local label="$1" pid deadline=$((SECONDS + 60)) survivors
  while :; do
    survivors=()
    while read -r pid; do kill -0 "$pid" 2>/dev/null && survivors+=("$pid"); done <"$PIDS_FILE"
    (( ${#survivors[@]} == 0 )) && return 0
    (( SECONDS <= deadline )) || { echo "$label: processes survived: ${survivors[*]}" >&2; exit 1; }
    # real-timer: the assertion waits for real OS processes to disappear after KILL escalation.
    sleep 0.5
  done
}
PIDS_FILE="$TMP/lane-pids"
# Red while every lane is still running (the TERM-resistant runner needs the KILL): exit 1, reason fail-fast,
# the failing name recorded, the lane fields empty as when fail-fast ran before them, and nothing left running.
: >"$PIDS_FILE"
n="$(history_lines)"
# shellcheck disable=SC2016 # FAKE_ARCH_AWAIT is expanded by the fake host's eval, not here.
run_gate arch-red-running env FAKE_ARCH_FAIL=1 FAKE_PIDS="$PIDS_FILE" FAKE_SLEEP=120 FAKE_RUNNER_SLEEP=120 \
  XE_GATE_CANCEL_GRACE=1 FAKE_ARCH_AWAIT='[[ $(wc -l <"$FAKE_PIDS") -ge 6 ]]'
[[ "$status" -eq 1 ]] || { echo "arch-red-running exited $status" >&2; printf '%s\n' "$output" >&2; exit 1; }
refute_grep -F arch-await-timeout "$TMP/arch-red-running.log"
grep -Fxq 'FAIL-FAST: Architecture conventions red; long lanes stopped' <<<"$output"
assert_history $((n + 1)) '*' "$FAKE_REAL" '*' Tests= Persistence= Agent= Cli= Contracts=skipped '*' '*' exit=1
assert_reason fail-fast ''
assert_extra unreported=0 failed=Layers_NeverReferenceUp flakes=- "ratchets=$RATCHETS"
await_no_survivors arch-red-running
# Green: the lanes decide the verdict.
run_gate arch-green-lane-red env FAKE_TEST_EXIT=1
[[ "$status" -eq 1 ]] || { echo "arch-green-lane-red exited $status" >&2; printf '%s\n' "$output" >&2; exit 1; }
grep -Fq '>> Fail-fast: Architecture green (2 passed)' <<<"$output"
assert_reason tests ''
refute_grep -F 'FAIL-FAST' <<<"$output"
# A lane's void outranks a green pre-lane, and a red one: here the red verdict waits for the void lane's result.
run_gate lane-void env FAKE_RUNNER_EXIT=75
[[ "$status" -eq 75 ]] || { echo "lane-void exited $status" >&2; printf '%s\n' "$output" >&2; exit 1; }
grep -Fq 'RESULT VOID: assemblies changed under a run' <<<"$output"
assert_reason contaminated ''
mkdir -p "$TMP/void-red-tmp"
run_gate lane-void-arch-red env FAKE_ARCH_FAIL=1 FAKE_RUNNER_EXIT=75 TMPDIR="$TMP/void-red-tmp" \
  FAKE_ARCH_AWAIT="compgen -G '$TMP/void-red-tmp/*/XE-Local-AI-Engine.Tests.result' >/dev/null"
[[ "$status" -eq 75 ]] || { echo "lane-void-arch-red exited $status" >&2; printf '%s\n' "$output" >&2; exit 1; }
refute_grep -F arch-await-timeout "$TMP/lane-void-arch-red.log"
assert_reason contaminated ''

# --- the acknowledgment file: nothing ever removes or rewrites an inherited one ---
printf 'keep me\n' >"$TMP/inherited-ack"
n="$(history_lines)"
run_gate ack-inherited env XE_BACKEND_GATE_LOCKED=1 XE_GATE_HISTORY_ACK="$TMP/inherited-ack"
[[ "$status" -eq 0 ]] || { echo "ack-inherited exited $status" >&2; printf '%s\n' "$output" >&2; exit 1; }
[[ -f "$TMP/inherited-ack" && "$(head -1 "$TMP/inherited-ack")" == "keep me" ]] \
  || { echo "the locked instance removed or rewrote an inherited acknowledgment file" >&2; exit 1; }
assert_history $((n + 1)) '*' "$FAKE_REAL" '*' Tests=9/0/0 '*' '*' '*' '*' '*' '*' exit=0
# One it cannot write: a WARN, nothing created, and the line left to the unlocked instance (absent here).
run_gate ack-unwritable env XE_BACKEND_GATE_LOCKED=1 XE_GATE_HISTORY_ACK="$TMP/no-such-dir/ack"
[[ "$status" -eq 0 ]] || { echo "ack-unwritable exited $status" >&2; printf '%s\n' "$output" >&2; exit 1; }
grep -Fq 'WARN: cannot write the gate-history acknowledgment' <<<"$output" \
  || { echo "ack-unwritable printed no WARN:" >&2; printf '%s\n' "$output" >&2; exit 1; }
[[ ! -e "$TMP/no-such-dir" ]] || { echo "ack-unwritable created the acknowledgment path" >&2; exit 1; }
assert_history $((n + 1)) '*' "$FAKE_REAL" '*' Tests=9/0/0 '*' '*' '*' '*' '*' '*' exit=0

# --- a cancel while waiting for the lock still records exactly one line, exit=143, no lanes ---
: >"$TMP/lock-wait-pids"
n="$(history_lines)"
set -m
FAKE_LOCK_WAIT=120 FAKE_PIDS="$TMP/lock-wait-pids" NO_BUILD=1 GITHUB_ACTIONS='' CI='' XE_GATE_CONTRACT_TESTS='' \
  "$FAKE/scripts/run-backend-tests.sh" >"$TMP/lock-wait.out" 2>&1 &
WAITING=$!
set +m
deadline=$((SECONDS + 60))
until [[ -s "$TMP/lock-wait-pids" ]]; do
  (( SECONDS <= deadline )) || { echo "fake lock wait never started" >&2; kill -KILL -- "-$WAITING" 2>/dev/null || true; exit 1; }
  # real-timer: the subject is a real process group reaching the fake wrapper's wait.
  sleep 0.2
done
kill -TERM -- "-$WAITING"
set +e
wait "$WAITING"
wait_status=$?
set -e
[[ "$wait_status" -eq 143 ]] || { echo "cancel while waiting exited $wait_status" >&2; cat "$TMP/lock-wait.out" >&2; exit 1; }
assert_history $((n + 1)) '*' "$FAKE_REAL" '*' Tests= Persistence= Agent= Cli= Contracts= '*' '*' exit=143
assert_reason killed ''

# --- an inherited LANE_DIR is never the directory the exit trap deletes ---
mkdir -p "$TMP/inherited-lane-dir"
: >"$TMP/inherited-lane-dir/keep"
# Unlocked instance, usage error before the lock; then the locked instance, usage error before mktemp.
run_gate lane-dir-parent env LANE_DIR="$TMP/inherited-lane-dir" XE_TEST_PROFILE=small
[[ "$status" -eq 2 && -f "$TMP/inherited-lane-dir/keep" ]] \
  || { echo "lane-dir-parent (exit $status) deleted the inherited LANE_DIR" >&2; exit 1; }
run_gate lane-dir-child env LANE_DIR="$TMP/inherited-lane-dir" XE_GATE_CONTRACT_TESTS=yes
[[ "$status" -eq 2 && -f "$TMP/inherited-lane-dir/keep" ]] \
  || { echo "lane-dir-child (exit $status) deleted the inherited LANE_DIR" >&2; exit 1; }

# --- a worktree path holding a tab is recorded as "-", with a warning ---
TABBED="$TMP/tab"$'\t'"repo"
cp -r "$FAKE" "$TABBED"
: >"$TMP/tabbed.log"
set +e
output="$(FAKE_LOG="$TMP/tabbed.log" NO_BUILD=1 GITHUB_ACTIONS='' CI='' XE_GATE_CONTRACT_TESTS='' \
  "$TABBED/scripts/run-backend-tests.sh" 2>&1)"
status=$?
set -e
[[ "$status" -eq 0 ]] || { echo "tabbed run exited $status" >&2; printf '%s\n' "$output" >&2; exit 1; }
grep -Fq 'WARN: worktree path holds a tab or newline' <<<"$output"
HISTORY_FILE="$TABBED/.tmp/gate-history.log" assert_history "$(wc -l <"$TABBED/.tmp/gate-history.log")" \
  '*' - '*' '*' '*' '*' '*' '*' '*' '*' exit=0
rm -rf "$TABBED"

# --- red=: where a run went red, also when no failing test was named; lockwait=: the wait for the lock ---
# The last line's field <index> (0-based), exactly.
assert_field() {
  local -a f
  IFS=$'\t' read -r -a f < <(tail -1 "$HISTORY")
  [[ "${f[$1]:-}" == "$2" ]] || { echo "history field $1 is '${f[$1]:-}', wanted '$2': $(tail -1 "$HISTORY")" >&2; exit 1; }
}
run_gate red-green env
assert_field 17 red=-
# unitsec= sums the batched lane's per-unit dur= lines: the fake runner's seven units took 1 to 7 seconds.
assert_field 19 unitsec=28
[[ "$(tail -1 "$HISTORY" | cut -f19)" =~ ^lockwait=[0-9]+$ ]] || { echo "lockwait not numeric: $(tail -1 "$HISTORY")" >&2; exit 1; }
# The batched lane went red with no failing test line: its flagged namespaces say where, commas turned into "+".
run_gate red-runner-ns env FAKE_RUNNER_FAILED_NS='XE_Local_AI_Engine.Tests.Hosting(oom) XE_Local_AI_Engine.Tests.Ordinary(no-summary,exit=0) group0[Ordinary+0](exit=2)'
[[ "$status" -eq 1 ]] || { echo "red-runner-ns exited $status" >&2; printf '%s\n' "$output" >&2; exit 1; }
assert_reason tests ''
assert_extra unreported=0 failed=- flakes=- "ratchets=$RATCHETS"
assert_field 3 Tests=9/0/0
assert_field 17 'red=Tests(exit=1),Tests/Hosting(oom),Tests/Ordinary(no-summary+exit=0),Tests/group0[Ordinary+0](exit=2)'
# An oom or no-result unit printed no dur= line, so the lane's unit seconds are incomplete under its TOTAL: "-".
assert_field 19 unitsec=-
run_gate unitsec-no-result env FAKE_RUNNER_FAILED_NS='XE_Local_AI_Engine.Tests.Hosting(no-result)'
assert_field 19 unitsec=-
# So did one whose truncated result the runner could not read: no flag word decides it, every scheduled unit needs
# its dur= line.
run_gate unitsec-result-unreadable env FAKE_RUNNER_FAILED_NS='group0[Ordinary+0](exit=2) XE_Local_AI_Engine.Tests.Hosting(result-unreadable)'
assert_field 19 unitsec=-
# Any other flagged unit printed its line, so the sum stands (one unit, one second).
run_gate unitsec-red-complete env FAKE_RUNNER_FAILED_NS='group0[Ordinary+0](exit=2)'
assert_field 19 unitsec=1
# At most six entries, then the count of the rest.
run_gate red-cap env FAKE_RUNNER_FAILED_NS='A(oom) B(oom) C(oom) D(oom) E(oom) F(oom) G(oom) H(oom)'
assert_field 17 'red=Tests(exit=1),Tests/A(oom),Tests/B(oom),Tests/C(oom),Tests/D(oom),Tests/E(oom),+3'
run_gate red-no-summary env FAKE_NO_SUMMARY=1
assert_field 17 'red=AI.Agent.Tests(no-summary),Client.Persistence.Tests(no-summary)'
run_gate red-hollow env FAKE_ALL_SKIPPED=1
assert_field 17 'red=AI.Agent.Tests(hollow),Client.Persistence.Tests(hollow)'
run_gate red-contracts env FAKE_GIT_DIFF=$'scripts/dev-start.sh\n' FAKE_CONTRACT_EXIT=1
assert_field 17 'red=release-contract-tests(exit=1)'
# lockwait counts the wait before the lock was held, which wall= leaves out; a run that never got it records
# all its time there; no lock taken (NO_BUILD_LOCK), or a locked instance not started by this script: "-".
run_gate lockwait-delay env FAKE_LOCK_DELAY=2
[[ "$status" -eq 0 ]] || { echo "lockwait-delay exited $status" >&2; printf '%s\n' "$output" >&2; exit 1; }
[[ "$(tail -1 "$HISTORY")" =~ $'\t'wall=([0-9]+)$'\t'.*$'\t'lockwait=([0-9]+)$'\t'unitsec=28$'\t'exit=0$ ]] \
  && (( BASH_REMATCH[2] >= 2 && BASH_REMATCH[1] < 2 )) || { echo "lockwait-delay row: $(tail -1 "$HISTORY")" >&2; exit 1; }
run_gate lockwait-timeout env FAKE_LOCK_DELAY=2 FAKE_LOCK_EXIT=69
[[ "$(tail -1 "$HISTORY")" =~ $'\t'lockwait=([0-9]+)$'\t'unitsec=-$'\t'exit=69$ ]] && (( BASH_REMATCH[1] >= 2 )) \
  || { echo "lockwait-timeout row: $(tail -1 "$HISTORY")" >&2; exit 1; }
run_gate lockwait-unlocked env NO_BUILD_LOCK=1 XE_GATE_LOCK_REQUESTED=1
assert_field 18 lockwait=-
run_gate lockwait-inherited-lock env XE_BACKEND_GATE_LOCKED=1
assert_field 18 lockwait=-

# --- known flakes: annotated, still red; an unknown failure is not annotated ---
run_gate flake-known env FAKE_FAILED_TEST='Flaky_Method(True)'
[[ "$status" -eq 1 ]] || { echo "flake-known exited $status" >&2; printf '%s\n' "$output" >&2; exit 1; }
grep -Fxq 'FAILED TEST: Flaky_Method(True) [KNOWN FLAKE: fixture flake note]' <<<"$output" \
  || { echo "known flake not annotated:" >&2; printf '%s\n' "$output" >&2; exit 1; }
refute_grep -F 'BACKEND GATE GREEN' <<<"$output"
assert_reason tests ''
# The whole row, exactly, with only the clock fields (time, wall) normalised: parameters are dropped from
# failed=, the two red siblings' identical name is listed once, and flakes= names the matched entry.
want_row="$(printf '%s\t' T "$FAKE_REAL" - Tests=9/0/0 Persistence=2/1/0 Agent=2/1/0 Cli= \
  Contracts=skipped scope=no-build wall=W reason=tests skips= unreported=0 failed=Flaky_Method flakes=Flaky_Method \
  "ratchets=$RATCHETS" lanes=L "red=AI.Agent.Tests(exit=2),Client.Persistence.Tests(exit=2)" lockwait=L unitsec=28)exit=1"
got_row="$(tail -1 "$HISTORY" | awk -F'\t' -v OFS='\t' '{ $1 = "T"; $10 = "wall=W"; $17 = "lanes=L"; $19 = "lockwait=L"; print }')"
[[ "$got_row" == "$want_row" ]] \
  || { printf 'flake-known history row\n got: %s\nwant: %s\n' "$got_row" "$want_row" >&2; exit 1; }
run_gate flake-unknown env FAKE_FAILED_TEST=Real_Failure
[[ "$status" -eq 1 ]]
grep -Fxq 'FAILED TEST: Real_Failure' <<<"$output"
refute_grep -F 'KNOWN FLAKE' <<<"$output"
assert_extra unreported=0 failed=Real_Failure flakes=- "ratchets=$RATCHETS"
# A prefix of a listed name is a different test.
run_gate flake-prefix env FAKE_FAILED_TEST=Flaky_Method_Other
grep -Fxq 'FAILED TEST: Flaky_Method_Other' <<<"$output"
refute_grep -F 'KNOWN FLAKE' <<<"$output"
# The shipped list parses: every entry is "<method name>|<YYYY-MM-DD>|<note>".
while IFS= read -r line; do
  [[ -z "$line" || "$line" == \#* ]] && continue
  [[ "$line" =~ ^[A-Za-z_][A-Za-z0-9_]*\|[0-9]{4}-[0-9]{2}-[0-9]{2}\|[^|]+$ ]] \
    || { echo "malformed scripts/known-flakes.txt line: $line" >&2; exit 1; }
done <"$ROOT/scripts/known-flakes.txt"

# --- width map: defaults, then per-project and global overrides ---
grep -q '^test project=XE-Local-AI-Engine.Client.Persistence.Tests/.* max=4 ' "$TMP/enrol.log"
grep -q '^test project=XE-Local-AI-Engine.AI.Agent.Tests/.* max=8 ' "$TMP/enrol.log"

run_gate widths env XE_TEST_WIDTH_Client_Persistence_Tests=2 XE_TEST_WIDTH_AI_Agent_Tests=3
[[ "$status" -eq 0 ]]
grep -q '^test project=XE-Local-AI-Engine.Client.Persistence.Tests/.* max=2 ' "$TMP/widths.log"
grep -q '^test project=XE-Local-AI-Engine.AI.Agent.Tests/.* max=3 ' "$TMP/widths.log"

run_gate width-default env XE_TEST_WIDTH_DEFAULT=2
[[ "$status" -eq 0 ]]
[[ "$(grep -c 'max=2 ' "$TMP/width-default.log")" -eq 2 ]]

run_gate width-invalid env XE_TEST_WIDTH_DEFAULT=nope
[[ "$status" -eq 2 ]]
grep -Fq 'must be a positive integer' <<<"$output"

# --- low-memory profile: conservative defaults and no overlap across any project lane ---
run_gate low-memory env XE_TEST_PROFILE=low-memory FAKE_RECORD_ORDER=1
[[ "$status" -eq 0 ]]
grep -Fq 'runner NO_BUILD=1 COVERAGE_DIR= JOBS=1 PAR=1' "$TMP/low-memory.log"
[[ "$(grep -c ' max=1 ' "$TMP/low-memory.log")" -eq 2 ]]
mapfile -t lane_receipts < <(grep -E '^(runner|test)-(start|end)' "$TMP/low-memory.log")
[[ "${#lane_receipts[@]}" -eq 6 ]]
for ((i = 0; i < 6; i += 2)); do
  [[ "${lane_receipts[i]}" == *-start* && "${lane_receipts[i+1]}" == *-end* ]]
done
# The pre-lane keeps its serial place: run before any lane starts, and a red one starts none.
first_lane="$(grep -nE '^(runner |test project=)' "$TMP/low-memory.log" | head -1 | cut -d: -f1)"
arch_line="$(grep -n '^arch-run ' "$TMP/low-memory.log" | cut -d: -f1)"
(( arch_line < first_lane )) || { echo "low-memory pre-lane ran after a lane started" >&2; cat "$TMP/low-memory.log" >&2; exit 1; }
# The serial pre-lane ran green, so the batched lane excludes the namespace and takes its counts here too.
grep -Fxq 'runner-args=--exclude-namespace XE_Local_AI_Engine.Tests.Architecture' "$TMP/low-memory.log"
[[ "$(tail -1 "$HISTORY" | cut -f4,17)" =~ ^Tests=9/0/0$'\t'lanes=.*architecture:[0-9]+$ ]] \
  || { echo "low-memory row: $(tail -1 "$HISTORY")" >&2; exit 1; }
run_gate low-memory-arch-red env XE_TEST_PROFILE=low-memory FAKE_ARCH_FAIL=1
[[ "$status" -eq 1 ]] || { echo "low-memory-arch-red exited $status" >&2; printf '%s\n' "$output" >&2; exit 1; }
grep -Fxq 'FAIL-FAST: Architecture conventions red; long lanes not run' <<<"$output"
refute_grep -E '^(runner |test project=)' "$TMP/low-memory-arch-red.log"

# Explicit tuning still wins inside the profile.
run_gate low-memory-overrides env XE_TEST_PROFILE=low-memory JOBS=2 PAR=3 XE_TEST_WIDTH_DEFAULT=4
[[ "$status" -eq 0 ]]
grep -Fq 'runner NO_BUILD=1 COVERAGE_DIR= JOBS=2 PAR=3' "$TMP/low-memory-overrides.log"
[[ "$(grep -c ' max=4 ' "$TMP/low-memory-overrides.log")" -eq 2 ]]

run_gate low-memory-project-override env XE_TEST_PROFILE=low-memory XE_TEST_WIDTH_AI_Agent_Tests=3
[[ "$status" -eq 0 ]]
grep -q '^test project=XE-Local-AI-Engine.AI.Agent.Tests/.* max=3 ' "$TMP/low-memory-project-override.log"
grep -q '^test project=XE-Local-AI-Engine.Client.Persistence.Tests/.* max=1 ' "$TMP/low-memory-project-override.log"

# A red lane is recorded, but does not prevent the remaining project lanes from running.
run_gate low-memory-red env XE_TEST_PROFILE=low-memory FAKE_RUNNER_EXIT=1
[[ "$status" -eq 1 ]]
[[ "$(grep -c '^test project=' "$TMP/low-memory-red.log")" -eq 2 ]]

# --- RAM sizing (no profile): JOBS computed once and exported; at JOBS=1 widths drop, lanes stay concurrent ---
run_gate sizing-line env
grep -Fq '>> Sizing: MemAvailable=64.0 GB' <<<"$output"

run_gate sizing-low env XE_SIZING_MEMINFO="$TMP/meminfo-6g" FAKE_RECORD_ORDER=1
[[ "$status" -eq 0 ]] || { echo "sizing-low exited $status" >&2; printf '%s\n' "$output" >&2; exit 1; }
grep -Fq '>> Sizing: MemAvailable=6.0 GB → JOBS=1' <<<"$output"
grep -Fq 'runner NO_BUILD=1 COVERAGE_DIR= JOBS=1 PAR=' "$TMP/sizing-low.log"
[[ "$(grep -c ' max=1 ' "$TMP/sizing-low.log")" -eq 2 ]]

run_gate sizing-explicit env XE_SIZING_MEMINFO="$TMP/meminfo-6g" JOBS=3
[[ "$status" -eq 0 ]]
refute_grep -F '>> Sizing:' <<<"$output"
grep -Fq 'runner NO_BUILD=1 COVERAGE_DIR= JOBS=3 PAR=' "$TMP/sizing-explicit.log"
grep -q '^test project=XE-Local-AI-Engine.AI.Agent.Tests/.* max=8 ' "$TMP/sizing-explicit.log"

run_gate profile-invalid env XE_TEST_PROFILE=small
[[ "$status" -eq 2 ]]
grep -Fq "XE_TEST_PROFILE must be 'low-memory' or unset" <<<"$output"

# --- coverage mode: reports per project, and the siblings run UNguarded (static instrumentation) ---
run_gate coverage env COVERAGE_DIR="$TMP/cov"
[[ "$status" -eq 0 ]]
grep -q 'results=.*/cov/XE-Local-AI-Engine.AI.Agent.Tests coverage=1' "$TMP/coverage.log"
grep -Fq 'COVERAGE_DIR=' "$TMP/coverage.log"
grep -Fq "COVERAGE_DIR=$TMP/cov/XE-Local-AI-Engine.Tests" "$TMP/coverage.log"
# Coverage mode already writes TRX per unit, so no TRX_DIR on top.
grep -q '^runner .* TRX_DIR=$' "$TMP/coverage.log"
refute_grep '^guard .* -- dotnet test ' "$TMP/coverage.log"
# No pre-lane (the instrumented runner owns Architecture; see the arch-coverage case), and no guard at all.
refute_grep -- '^guard ' "$TMP/coverage.log"

# --- --siblings-only: the CI leg shape, no runner lane ---
GATE_ARGS=(--siblings-only)
run_gate siblings-only env
GATE_ARGS=()
[[ "$status" -eq 0 ]]
refute_grep '^runner ' "$TMP/siblings-only.log"
# No batched module, so no Architecture pre-lane either.
refute_grep '^arch-' "$TMP/siblings-only.log"
[[ "$(grep -c '^test project=' "$TMP/siblings-only.log")" -eq 2 ]]

# --- release contract tests: a lane when scripts/, publish/ or .github/workflows/ changed ---
# Nothing changed: one line says why, and the runner is never called.
run_gate contract-untouched env FAKE_GIT_DIFF=$'README.md\nXE-Local-AI-Engine.Client/Program.cs\n.github/dependabot.yml\nscriptsx/a.sh\n'
[[ "$status" -eq 0 ]] || { echo "contract-untouched exited $status" >&2; printf '%s\n' "$output" >&2; exit 1; }
grep -Fq '>> Release contract tests: skipped (nothing under scripts/, publish/ or .github/workflows/ changed since the merge-base with develop; XE_GATE_CONTRACT_TESTS=run forces them)' <<<"$output"
refute_grep '^contract ' "$TMP/contract-untouched.log"

# An untracked script counts, and the lane runs with the gate's own knobs scrubbed from its env.
# TEST_GROUPS/TEST_SHARD are the batched runner's knobs: inherited, they make fixture-based contract
# tests select nothing.
run_gate contract-untracked env FAKE_GIT_UNTRACKED=$'scripts/new.sh\n' XE_TEST_WIDTH_DEFAULT=2 \
  TEST_GROUPS=16 TEST_SHARD=1/4
[[ "$status" -eq 0 ]] || { echo "contract-untracked exited $status" >&2; printf '%s\n' "$output" >&2; exit 1; }
grep -Fq '>> Release contract tests: will run (scripts/new.sh changed since the merge-base with develop)' <<<"$output"
grep -Fxq 'contract JOBS= COVERAGE_DIR= XE_TEST_WIDTH_DEFAULT= TEST_GROUPS= TEST_SHARD=' "$TMP/contract-untracked.log" \
  || { echo "contract lane env not scrubbed: $(grep '^contract ' "$TMP/contract-untracked.log")" >&2; exit 1; }
grep -Eq '^release-contract-tests +5 +0 +0 +[0-9]+s +0$' <<<"$output"
grep -Fq 'BACKEND GATE GREEN' <<<"$output"

# The WHOLE scrub list, read from the gate itself so the list and this assertion cannot drift: every
# named knob and one probe per prefix is exported (with a value the gate accepts) and none may reach
# the lane.
gate_source="$ROOT/scripts/run-backend-tests.sh"
read -r -a SCRUB_NAMES <<<"$(sed -n '/^CONTRACT_LANE_SCRUB=(/,/^)/p' "$gate_source" | sed '1d;$d' | tr '\n' ' ')"
read -r -a SCRUB_PREFIXES <<<"$(sed -n 's/^CONTRACT_LANE_SCRUB_PREFIXES=(\(.*\))$/\1/p' "$gate_source")"
(( ${#SCRUB_NAMES[@]} >= 10 && ${#SCRUB_PREFIXES[@]} >= 3 )) \
  || { echo "scrub lists not found in $gate_source: ${SCRUB_NAMES[*]} / ${SCRUB_PREFIXES[*]}" >&2; exit 1; }
declare -A scrub_value=([XE_TEST_PROFILE]=low-memory [XE_GATE_CANCEL_GRACE]=5 [XE_GATE_CONTRACT_TESTS]=run
  [COVERAGE_DIR]="$TMP/scrub-cov" [JOBS]=2 [TEST_GROUPS]=16 [TEST_SHARD]=1/4)
scrub_env=()
scrub_check=()
for name in "${SCRUB_NAMES[@]}"; do scrub_env+=("$name=${scrub_value[$name]:-1}"); scrub_check+=("$name"); done
for prefix in "${SCRUB_PREFIXES[@]}"; do scrub_env+=("${prefix}SCRUB_PROBE=1"); scrub_check+=("${prefix}SCRUB_PROBE"); done
run_gate contract-scrub env "${scrub_env[@]}"
[[ "$status" -eq 0 ]] || { echo "contract-scrub exited $status" >&2; printf '%s\n' "$output" >&2; exit 1; }
grep -q '^FAKE_LOG=' "$TMP/contract-scrub.log.contract-env"
for name in "${scrub_check[@]}"; do
  if grep -q "^$name=" "$TMP/contract-scrub.log.contract-env"; then
    echo "contract lane inherited $name" >&2; exit 1
  fi
done
# ...and the list is COMPLETE against what the gate and its runner document as knobs: every name on a
# knob line of either usage text ("#   NAME  description", or "#   JOBS, PAR  ...") must be listed or
# covered by a prefix.
documented_knobs=()
knob_line='^#   ([A-Z][A-Z0-9_]*(, [A-Z][A-Z0-9_]*)*)  '
for documented in "$ROOT/scripts/run-backend-tests.sh" "$ROOT/scripts/run-tests-memory-safe.sh"; do
  while IFS= read -r line; do
    [[ "$line" =~ $knob_line ]] || continue
    IFS=', ' read -r -a names <<<"${BASH_REMATCH[1]}"
    documented_knobs+=("${names[@]}")
  done < <(sed -n '1,/^set -uo/p' "$documented")
done
(( ${#documented_knobs[@]} >= 15 )) || { echo "documented knobs not found: ${documented_knobs[*]}" >&2; exit 1; }
for knob in "${documented_knobs[@]}"; do
  covered=""
  for name in "${SCRUB_NAMES[@]}"; do [[ "$knob" == "$name" ]] && covered=1; done
  for prefix in "${SCRUB_PREFIXES[@]}"; do [[ "$knob" == "$prefix"* ]] && covered=1; done
  [[ -n "$covered" ]] || { echo "documented knob $knob is missing from CONTRACT_LANE_SCRUB" >&2; exit 1; }
done

# A committed or uncommitted change under publish/ or .github/workflows/ counts too.
run_gate contract-publish env FAKE_GIT_DIFF=$'README.md\npublish/package-rc.sh\n'
[[ "$status" -eq 0 ]]
grep -Fq 'will run (publish/package-rc.sh changed' <<<"$output"
run_gate contract-workflow env FAKE_GIT_DIFF=$'.github/workflows/e2e.yml\n'
grep -Fq 'will run (.github/workflows/e2e.yml changed' <<<"$output"

# A failing contract run fails the gate, appears in the table and prints its log.
run_gate contract-red env FAKE_GIT_DIFF=$'scripts/dev-start.sh\n' FAKE_CONTRACT_EXIT=1
[[ "$status" -eq 1 ]] || { echo "contract-red exited $status" >&2; printf '%s\n' "$output" >&2; exit 1; }
grep -Fq 'FAILED: release-contract-tests(exit=1)' <<<"$output"
grep -Fq '[release-contract-tests] ERROR: fake contract failure' <<<"$output"
refute_grep -F 'BACKEND GATE GREEN' <<<"$output"

# Cannot tell = run, and say why: no develop ref, or no merge-base (a shallow clone).
run_gate contract-no-ref env FAKE_GIT_REF=none
grep -Fq 'will run (no develop or origin/develop ref' <<<"$output"
grep -q '^contract ' "$TMP/contract-no-ref.log"
run_gate contract-shallow env FAKE_GIT_NO_MERGE_BASE=1
grep -Fq 'will run (no merge-base of HEAD with develop (shallow clone?)' <<<"$output"
run_gate contract-origin env FAKE_GIT_REF=origin/develop
grep -Fq 'changed since the merge-base with origin/develop;' <<<"$output"

# The override forces either way; anything else is a usage error before any build.
run_gate contract-force env XE_GATE_CONTRACT_TESTS=run
grep -Fq 'will run (forced by XE_GATE_CONTRACT_TESTS=run)' <<<"$output"
grep -q '^contract ' "$TMP/contract-force.log"
run_gate contract-skip env XE_GATE_CONTRACT_TESTS=skip FAKE_GIT_DIFF=$'scripts/dev-start.sh\n'
grep -Fq 'skipped (XE_GATE_CONTRACT_TESTS=skip;' <<<"$output"
refute_grep '^contract ' "$TMP/contract-skip.log"
run_gate contract-invalid env XE_GATE_CONTRACT_TESTS=yes NO_BUILD=
[[ "$status" -eq 2 ]]
grep -Fq "XE_GATE_CONTRACT_TESTS must be run, skip or auto, got 'yes'" <<<"$output"
refute_grep '^build ' "$TMP/contract-invalid.log"

# The CI `siblings` leg shape is unchanged: a GitHub Actions runner has its own release-contracts job.
GATE_ARGS=(--siblings-only)
run_gate contract-ci env GITHUB_ACTIONS=true CI=true COVERAGE_DIR="$TMP/ci-cov" XE_TEST_WIDTH_DEFAULT=2 \
  FAKE_GIT_DIFF=$'scripts/dev-start.sh\n'
GATE_ARGS=()
[[ "$status" -eq 0 ]]
grep -Fq 'skipped (GITHUB_ACTIONS=true; that workflow runs them in its own release-contracts job;' <<<"$output"
refute_grep '^contract ' "$TMP/contract-ci.log"
[[ "$(grep -c '^test project=' "$TMP/contract-ci.log")" -eq 2 ]]
# A developer shell that merely exports CI (any value) is not that runner: the lane still runs.
for ci_value in true false 1; do
  run_gate "contract-ci-$ci_value" env CI="$ci_value" FAKE_GIT_DIFF=$'scripts/dev-start.sh\n'
  grep -Fq '>> Release contract tests: will run (scripts/dev-start.sh changed' <<<"$output" \
    || { echo "CI=$ci_value skipped the contract lane:" >&2; printf '%s\n' "$output" >&2; exit 1; }
  grep -q '^contract ' "$TMP/contract-ci-$ci_value.log"
done
run_gate contract-gha-false env GITHUB_ACTIONS=false FAKE_GIT_DIFF=$'scripts/dev-start.sh\n'
grep -q '^contract ' "$TMP/contract-gha-false.log"

# --- release contract tests against REAL git: git quotes unusual paths ("scripts/caf\303\251.sh") ---
# A throwaway repository whose develop holds the fake gate as committed, then a feature branch. The
# fixture-local identity is the repository's own throwaway one, as in
# scripts/performance/tests/test_capture_inference_evidence.py.
#
# Isolation: git picks the repository from the environment BEFORE -C, so an exported GIT_DIR,
# GIT_WORK_TREE or GIT_INDEX_FILE (agents commit through a private GIT_INDEX_FILE) would send the
# fixture's init, config, add and commit into that repository. Every fixture git and gate call runs
# with all GIT_* variables removed and no global or system config, and nothing is written before git
# has been shown to resolve to the temporary directory.
GITFAKE="$TMP/gitrepo"
mkdir -p "$GITFAKE/bin"
cp -r "$FAKE/scripts" "$GITFAKE/"
cp "$FAKE/XE-Local-AI-Engine.slnx" "$GITFAKE/"
cp -r "$FAKE/XE-Local-AI-Engine.Tests" "$GITFAKE/"
cp "$FAKE/bin/dotnet" "$GITFAKE/bin/"
printf '.tmp/\n' >"$GITFAKE/.gitignore"
# The REAL contract runner here, and one contract test that records which checkout it ran from: proof
# of whose tests the lane ran comes from the test itself, not from a stub that prints success.
cp "$ROOT/scripts/run-release-contract-tests.sh" "$GITFAKE/scripts/"
mkdir -p "$GITFAKE/scripts/tests"
cat >"$GITFAKE/scripts/tests/marker.test.sh" <<'EOF'
#!/usr/bin/env bash
echo "contract-marker $(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd -P)" >>"$FAKE_LOG"
echo "marker.test.sh: PASS"
EOF
chmod +x "$GITFAKE/scripts/tests/marker.test.sh"
GIT_ENV_SCRUB=()
for var in $(compgen -v GIT_); do GIT_ENV_SCRUB+=(-u "$var"); done
GIT_ENV_SCRUB+=(GIT_CONFIG_GLOBAL=/dev/null GIT_CONFIG_NOSYSTEM=1 GIT_CEILING_DIRECTORIES="$TMP")
fixture_git() { env "${GIT_ENV_SCRUB[@]}" "$REAL_GIT" -C "$GITFAKE" "$@"; }
fixture_git init -q -b develop
gitfake_real="$(cd "$GITFAKE" && pwd -P)"
fixture_git_dir="$(fixture_git rev-parse --absolute-git-dir)"
fixture_top="$(fixture_git rev-parse --show-toplevel)"
if [[ "$fixture_git_dir" != "$gitfake_real/.git" || "$fixture_top" != "$gitfake_real" ]]; then
  echo "REFUSING: fixture git resolves to git-dir '$fixture_git_dir', top '$fixture_top', not $gitfake_real" >&2
  exit 1
fi
fixture_git config user.email fixture@example.invalid
fixture_git config user.name "Contract Fixture"
fixture_git add -A
fixture_git commit -q -m fixture
fixture_git checkout -q -b feature
# A clean clone: the repository an inherited GIT_DIR/GIT_WORK_TREE points the gate at below. Its own
# marker test would record the decoy's path.
env "${GIT_ENV_SCRUB[@]}" "$REAL_GIT" clone -q "$GITFAKE" "$TMP/decoy"
decoy_real="$(cd "$TMP/decoy" && pwd -P)"
# Arguments are extra env assignments, applied after the scrub so a case can export git variables on purpose.
real_git_gate() {
  local name="$1"; shift
  : >"$TMP/$name.log"
  set +e
  output="$(env "${GIT_ENV_SCRUB[@]}" FAKE_LOG="$TMP/$name.log" NO_BUILD=1 GITHUB_ACTIONS='' CI='' \
    XE_GATE_CONTRACT_TESTS='' PATH="$GITFAKE/bin:$REAL_PATH" "$@" "$GITFAKE/scripts/run-backend-tests.sh" 2>&1)"
  status=$?
  set -e
}
real_git_gate real-git-clean
[[ "$status" -eq 0 ]] || { echo "real-git-clean exited $status" >&2; printf '%s\n' "$output" >&2; exit 1; }
grep -Fq '>> Release contract tests: skipped (nothing under scripts/' <<<"$output"
# History tip: HEAD as the lock was taken, bare on a clean tree.
GIT_HISTORY="$GITFAKE/.tmp/gate-history.log"
HISTORY_FILE="$GIT_HISTORY" assert_history "$(wc -l <"$GIT_HISTORY")" '*' "$gitfake_real" \
  "$(fixture_git rev-parse HEAD)" '*' '*' '*' '*' '*' '*' '*' exit=0
# A commit landing while the lanes run: the start tip is recorded, marked +moved.
tip_before="$(fixture_git rev-parse HEAD)"
real_git_gate real-git-moved FAKE_COMMIT_IN="$GITFAKE"
[[ "$status" -eq 0 ]] || { echo "real-git-moved exited $status" >&2; printf '%s\n' "$output" >&2; exit 1; }
[[ "$(fixture_git rev-parse HEAD)" != "$tip_before" ]] || { echo "real-git-moved: the hook landed no commit" >&2; exit 1; }
HISTORY_FILE="$GIT_HISTORY" assert_history "$(wc -l <"$GIT_HISTORY")" '*' '*' "$tip_before+moved" '*' '*' '*' '*' '*' '*' '*' exit=0
printf 'echo\n' >"$GITFAKE/scripts/"$'caf\xc3\xa9.sh'
real_git_gate real-git-quoted
[[ "$status" -eq 0 ]] || { echo "real-git-quoted exited $status" >&2; printf '%s\n' "$output" >&2; exit 1; }
# An untracked file at the start: +dirty.
HISTORY_FILE="$GIT_HISTORY" assert_history "$(wc -l <"$GIT_HISTORY")" '*' '*' "$(fixture_git rev-parse HEAD)+dirty" \
  '*' '*' '*' '*' '*' '*' '*' exit=0
grep -Fq '>> Release contract tests: will run (' <<<"$output" \
  || { echo "untracked non-ASCII script did not run the lane:" >&2; printf '%s\n' "$output" >&2; exit 1; }
grep -Fxq "contract-marker $gitfake_real" "$TMP/real-git-quoted.log"
# Staged, so it is in `git diff` rather than in the untracked list.
fixture_git add -A
real_git_gate real-git-staged
[[ "$status" -eq 0 ]] || { echo "real-git-staged exited $status" >&2; printf '%s\n' "$output" >&2; exit 1; }
grep -Fq '>> Release contract tests: will run (' <<<"$output"
grep -Fxq "contract-marker $gitfake_real" "$TMP/real-git-staged.log"
grep -Eq '^release-contract-tests +1 +0 +0 +[0-9]+s +0$' <<<"$output"
grep -Fq 'BACKEND GATE GREEN' <<<"$output"
# The gate decides from, AND runs the contract tests of, ITS OWN checkout: a caller's GIT_DIR,
# GIT_WORK_TREE and GIT_INDEX_FILE naming a clean sibling checkout must neither turn the staged change
# into "nothing changed" nor make the runner run the sibling's tests and report their PASS.
real_git_gate real-git-inherited GIT_DIR="$TMP/decoy/.git" GIT_WORK_TREE="$TMP/decoy" \
  GIT_INDEX_FILE="$TMP/decoy/.git/index"
grep -Fq '>> Release contract tests: will run (' <<<"$output" \
  || { echo "inherited git variables redirected the gate's diff:" >&2; printf '%s\n' "$output" >&2; exit 1; }
grep -Fxq "contract-marker $gitfake_real" "$TMP/real-git-inherited.log" \
  || { echo "the lane ran another checkout's contract tests: $(grep contract-marker "$TMP/real-git-inherited.log")" >&2; exit 1; }
refute_grep -F "contract-marker $decoy_real" "$TMP/real-git-inherited.log"
# A git status that fails proves nothing clean: +dirty with a WARN. Control first, on a committed tree.
fixture_git commit -q -m staged
real_git_gate real-git-committed
HISTORY_FILE="$GIT_HISTORY" assert_history "$(wc -l <"$GIT_HISTORY")" '*' '*' "$(fixture_git rev-parse HEAD)" \
  '*' '*' '*' '*' '*' '*' '*' '*'
mkdir -p "$TMP/failing-status-bin"
cat >"$TMP/failing-status-bin/git" <<'EOF'
#!/usr/bin/env bash
for a; do [[ "$a" == status ]] && exit 128; done
exec "$REAL_GIT" "$@"
EOF
chmod +x "$TMP/failing-status-bin/git"
real_git_gate real-git-status-fails PATH="$TMP/failing-status-bin:$GITFAKE/bin:$REAL_PATH"
grep -Fq 'WARN: git status failed' <<<"$output" \
  || { echo "a failing git status printed no WARN:" >&2; printf '%s\n' "$output" >&2; exit 1; }
HISTORY_FILE="$GIT_HISTORY" assert_history "$(wc -l <"$GIT_HISTORY")" '*' '*' "$(fixture_git rev-parse HEAD)+dirty" \
  '*' '*' '*' '*' '*' '*' '*' '*'
# A TAG named develop at HEAD: a bare `develop` resolves the tag before the branch, the diff comes back
# empty and a committed scripts/ change would skip the lane. The branch is what the gate compares against.
fixture_git tag develop HEAD
real_git_gate real-git-develop-tag
fixture_git tag -d develop >/dev/null
grep -Fq '>> Release contract tests: will run (' <<<"$output" \
  || { echo "a tag named develop hid the scripts/ change:" >&2; printf '%s\n' "$output" >&2; exit 1; }
grep -Fxq "contract-marker $gitfake_real" "$TMP/real-git-develop-tag.log"

# --- hollow-gate guard: a suite that prints no MTP summary is never green ---
run_gate hollow env FAKE_NO_SUMMARY=1
[[ "$status" -eq 1 ]]
grep -Fq 'produced no test-suite summary' <<<"$output"
grep -Fq 'no-summary' <<<"$output"

# --- hollow-gate guard: a suite whose tests all skipped (succeeded 0) is never green ---
run_gate all-skipped env FAKE_ALL_SKIPPED=1
[[ "$status" -eq 1 ]] || { echo "all-skipped run exited $status" >&2; printf '%s\n' "$output" >&2; exit 1; }
grep -Fq 'HOLLOW: all 3 tests skipped in XE-Local-AI-Engine.AI.Agent.Tests' <<<"$output"
grep -Fq 'FAILED: XE-Local-AI-Engine.Client.Persistence.Tests(hollow)' <<<"$output"
grep -Fq 'Skipped (all lanes): 6' <<<"$output"
# A red lane is reason=tests; skips without a TRX reason are counted by unreported=, not named in skips=.
assert_reason tests ''
assert_extra unreported=6 failed=- flakes=- "ratchets=$RATCHETS"
# With TUnit's TRX the reasons are slugged and grouped across lanes; the third skip of each lane has none.
run_gate all-skipped-trx env FAKE_ALL_SKIPPED=1 FAKE_SKIP_TRX=1
[[ "$status" -eq 1 ]] || { echo "all-skipped-trx run exited $status" >&2; printf '%s\n' "$output" >&2; exit 1; }
assert_reason tests 'live-retrieval-eval-set:2,needs-a-gpu-amp-cuda:2'
assert_extra unreported=2 failed=- flakes=- "ratchets=$RATCHETS"
refute_grep -F 'BACKEND GATE GREEN' <<<"$output"

# --- a failed Release build exits before any lane starts ---
run_gate build-fails env NO_BUILD= FAKE_BUILD_EXIT=1
[[ "$status" -eq 1 ]] || { echo "build-failure run exited $status" >&2; printf '%s\n' "$output" >&2; exit 1; }
grep -Fq 'BUILD FAILED' <<<"$output"
grep -q '^build .*XE-Local-AI-Engine.slnx$' "$TMP/build-fails.log"
refute_grep -E '^(test project=|runner |arch-)' "$TMP/build-fails.log"
refute_grep -F 'BACKEND GATE GREEN' <<<"$output"

# --- exit codes: a failing suite is red, contamination (75) outranks it and is neither ---
run_gate failing env FAKE_TEST_EXIT=1
[[ "$status" -eq 1 ]]
grep -Fq 'FAILED: XE-Local-AI-Engine.AI.Agent.Tests(exit=1)' <<<"$output"

# XE_GATE_FAIL_FAST=0: the fake guard would void the pre-lane first, and these cases are about the lanes.
run_gate contaminated env XE_GATE_FAIL_FAST=0 FAKE_GUARD_EXIT=75
[[ "$status" -eq 75 ]]
grep -Fq 'RESULT VOID: assemblies changed under a run' <<<"$output"
refute_grep -F 'BACKEND GATE GREEN' <<<"$output"

# Contamination outranks a red in the same run.
run_gate contaminated-and-red env XE_GATE_FAIL_FAST=0 FAKE_GUARD_EXIT=75 FAKE_RUNNER_EXIT=1
[[ "$status" -eq 75 ]]

# --- the batched module must be enrolled, or the gate refuses to run ---
write_solution XE-Local-AI-Engine.AI.Agent.Tests XE-Local-AI-Engine.Client.Persistence.Tests
run_gate no-batched env
[[ "$status" -eq 2 ]]
grep -Fq 'is not enrolled' <<<"$output"

write_solution XE-Local-AI-Engine.Tests
run_gate no-siblings env
[[ "$status" -eq 2 ]]
grep -Fq 'no sibling test projects left' <<<"$output"

write_solution XE-Local-AI-Engine.Tests.E2ETests
run_gate only-e2e env
[[ "$status" -eq 2 ]]
grep -Fq 'zero test projects discovered' <<<"$output"

# --- invocation by a relative path from a subdirectory ---
# The script cds to its own repository root, so it must resolve its own path to an absolute one
# BEFORE that: re-exec'ing the caller's spelling through the lock wrapper would otherwise look for
# `./run-backend-tests.sh` under the repo root and die there. This is still the stubbed wrapper.
write_solution "${ALL_PROJECTS[@]}"
: >"$TMP/relative.log"
set +e
output="$(cd "$FAKE/scripts" && FAKE_LOG="$TMP/relative.log" NO_BUILD=1 ./run-backend-tests.sh 2>&1)"
status=$?
set -e
[[ "$status" -eq 0 ]] || { echo "relative invocation exited $status" >&2; printf '%s\n' "$output" >&2; exit 1; }
grep -Fq 'BACKEND GATE GREEN' <<<"$output"
[[ "$(grep -c '^test project=' "$TMP/relative.log")" -eq 2 ]]

# A relative COVERAGE_DIR is resolved against the caller's directory, not the repository root.
: >"$TMP/relative-cov.log"
( cd "$TMP" && FAKE_LOG="$TMP/relative-cov.log" NO_BUILD=1 COVERAGE_DIR=relcov \
    "$FAKE/scripts/run-backend-tests.sh" --siblings-only >/dev/null 2>&1 )
grep -q "results=$TMP/relcov/XE-Local-AI-Engine.AI.Agent.Tests " "$TMP/relative-cov.log"

# --- cancellation: signalling the gate's PROCESS GROUP must leave nothing running ---
# This case uses the REAL scripts/with-build-lock.sh. The wrapper runs its command in the foreground
# and has no traps, so a signal aimed at its PID alone would kill it and orphan the gate: the
# documented way to cancel a non-interactive run is to signal the process group, which is what a
# terminal's Ctrl-C does natively. `set -m` here is what gives the gate a group of its own to signal.
write_solution "${ALL_PROJECTS[@]}"
cp "$ROOT/scripts/with-build-lock.sh" "$FAKE/scripts/with-build-lock.sh"
LOCK="$TMP/build.lock"
PIDS_FILE="$TMP/lane-pids"
: >"$PIDS_FILE"
: >"$TMP/cancel.log"

# Kills anything this case leaves behind, on every exit path, before the temp dir goes away.
# Always succeeds: it is called on the success path too, and every kill in it is expected to find
# nothing once the gate has cleaned up after itself.
cancel_case_cleanup() {
  local pid
  # `|| true` on every kill: under `set -e` a kill that finds nothing already gone would end the
  # whole test file here, which is the one place it must not.
  while read -r pid; do kill -KILL "$pid" 2>/dev/null || true; done <"$PIDS_FILE"
  kill -KILL -- "-$PUBLIC" 2>/dev/null || true
  return 0
}

# Exactly one history line per cancelled run, the locked instance's: its exit trap may still be
# writing after the unlocked one has returned, so wait for the line (bounded), then require it alone.
await_cancel_history_line() {
  local before="$1" deadline=$((SECONDS + 30))
  until [[ "$(history_lines)" -gt "$before" ]]; do
    (( SECONDS <= deadline )) || { echo "cancelled run wrote no history line" >&2; exit 1; }
    # real-timer: the writer is the locked instance's exit trap, a separate real process.
    sleep 0.2
  done
  assert_history $((before + 1)) '*' "$FAKE_REAL" '*' '*' '*' '*' '*' '*' '*' '*' exit=143
}

# The serialized profile waits inside the launch loop. Cancellation must terminate that active
# lane and exit without launching either later sibling.
: >"$PIDS_FILE"
: >"$TMP/low-cancel.log"
n="$(history_lines)"
set -m
FAKE_LOG="$TMP/low-cancel.log" FAKE_PIDS="$PIDS_FILE" FAKE_RUNNER_SLEEP=120 NO_BUILD=1 \
  XE_TEST_PROFILE=low-memory BUILD_LOCK_FILE="$LOCK" XE_GATE_CANCEL_GRACE=2 \
  "$FAKE/scripts/run-backend-tests.sh" >"$TMP/low-cancel.out" 2>&1 &
PUBLIC=$!
set +m
deadline=$((SECONDS + 60))
while [[ "$(wc -l <"$PIDS_FILE")" -lt 2 ]]; do
  (( SECONDS <= deadline )) || { echo "serialized lane never started" >&2; cancel_case_cleanup; exit 1; }
  # real-timer: the subject is a real OS process group registering its child PIDs.
  sleep 0.2
done
mapfile -t LOW_LANE_PROCS <"$PIDS_FILE"
kill -TERM -- "-$PUBLIC"
set +e
wait "$PUBLIC"
low_cancel_status=$?
set -e
[[ "$low_cancel_status" -eq 143 ]] || { echo "low-memory cancel status was $low_cancel_status" >&2; cancel_case_cleanup; exit 1; }
refute_grep '^test project=' "$TMP/low-cancel.log"
deadline=$((SECONDS + 60))
while :; do
  survivors=()
  for pid in "${LOW_LANE_PROCS[@]}"; do kill -0 "$pid" 2>/dev/null && survivors+=("$pid"); done
  [[ "${#survivors[@]}" -eq 0 ]] && break
  (( SECONDS <= deadline )) || { echo "serialized lane survived cancellation: ${survivors[*]}" >&2; cancel_case_cleanup; exit 1; }
  # real-timer: the assertion waits for real OS processes to disappear after KILL escalation.
  sleep 0.5
done
await_cancel_history_line "$n"

# The parallel case below owns a fresh receipt set. Keeping the serialized case's two dead PIDs
# would let its eight-PID readiness check pass after only six of the eight new processes registered.
: >"$PIDS_FILE"
n="$(history_lines)"

set -m
FAKE_LOG="$TMP/cancel.log" FAKE_PIDS="$PIDS_FILE" FAKE_SLEEP=120 FAKE_RUNNER_SLEEP=120 FAKE_ARCH_SLEEP=120 \
  NO_BUILD=1 BUILD_LOCK_FILE="$LOCK" XE_GATE_CANCEL_GRACE=2 \
  "$FAKE/scripts/run-backend-tests.sh" >"$TMP/cancel.out" 2>&1 &
PUBLIC=$!
set +m

# Three lanes and the Architecture pre-lane, each registering itself and a grandchild. The gate is
# waiting on the pre-lane, which a cancel must stop like a lane.
deadline=$((SECONDS + 60))
while [[ "$(wc -l <"$PIDS_FILE")" -lt 8 ]]; do
  if (( SECONDS > deadline )); then
    echo "lanes never started: $(cat "$PIDS_FILE")" >&2
    cancel_case_cleanup
    exit 1
  fi
  sleep 0.2
done
mapfile -t LANE_PROCS <"$PIDS_FILE"

kill -TERM -- "-$PUBLIC"
set +e
wait "$PUBLIC"
cancel_status=$?
set -e
[[ "$cancel_status" -eq 143 ]] || {
  echo "cancel status was $cancel_status, wanted 143" >&2; cancel_case_cleanup; exit 1; }
refute_grep -F 'BACKEND GATE GREEN' "$TMP/cancel.out"
refute_grep -E 'unbound variable|command not found|: line [0-9]+:' "$TMP/cancel.out"

# The gate is still winding its lanes down when the wrapper's status arrives, and one lane ignores
# TERM outright, so give the grace period and the KILL escalation time to land — bounded, then fail.
deadline=$((SECONDS + 60))
while :; do
  survivors=()
  for pid in "${LANE_PROCS[@]}"; do
    kill -0 "$pid" 2>/dev/null && survivors+=("$pid")
  done
  [[ "${#survivors[@]}" -eq 0 ]] && break
  if (( SECONDS > deadline )); then
    echo "lane processes survived cancellation: ${survivors[*]}" >&2
    cancel_case_cleanup
    exit 1
  fi
  sleep 0.5
done
# Nothing may still hold the lock once the run is over.
flock -n "$LOCK" -c true || { echo "build lock still held after cancellation" >&2; exit 1; }
await_cancel_history_line "$n"

# --- a lane that had already finished CONTAMINATED outranks the cancellation status ---
# NO_BUILD_LOCK=1 so the gate itself is the process we signal: through the wrapper, a group signal
# kills that trapless foreground process first and we would read ITS 143, never the gate's verdict.
# The batched lane exits 75 immediately (it does no work at all). Under load its result file can
# land after the sibling lanes register, so this case waits for both: the gate's TMPDIR is pinned
# so the lane result directory it makes with mktemp is visible here.
write_solution "${ALL_PROJECTS[@]}"
: >"$PIDS_FILE"
: >"$TMP/promote.log"
PROMOTE_TMP="$TMP/promote-tmp"
mkdir -p "$PROMOTE_TMP"
set -m
FAKE_LOG="$TMP/promote.log" FAKE_PIDS="$PIDS_FILE" FAKE_SLEEP=120 FAKE_RUNNER_EXIT=75 \
  NO_BUILD=1 NO_BUILD_LOCK=1 XE_GATE_CANCEL_GRACE=2 TMPDIR="$PROMOTE_TMP" \
  "$FAKE/scripts/run-backend-tests.sh" >"$TMP/promote.out" 2>&1 &
PUBLIC=$!
set +m

deadline=$((SECONDS + 60))
while [[ "$(wc -l <"$PIDS_FILE")" -lt 4 ]] \
  || ! grep -qsE '^[^ ]+ [^ ]+ 75 ' "$PROMOTE_TMP"/*/*.result; do
  if (( SECONDS > deadline )); then
    echo "sibling lanes or the contaminated lane result never appeared: $(cat "$PIDS_FILE")" >&2
    cancel_case_cleanup
    exit 1
  fi
  sleep 0.2
done

kill -TERM -- "-$PUBLIC"
set +e
wait "$PUBLIC"
promote_status=$?
set -e
# 75, not 143: the assemblies moved under a lane, and "re-run me" outranks "you cancelled me".
[[ "$promote_status" -eq 75 ]] || {
  echo "cancelled run with a contaminated lane exited $promote_status, wanted 75" >&2
  cat "$TMP/promote.out" >&2
  cancel_case_cleanup
  exit 1
}
cancel_case_cleanup

# NOT tested, by construction: the LAUNCHING branch of request_cancel, which covers a signal landing
# between `lane &` and the `$!` that records it. That window is microseconds wide and cannot be hit
# deterministically from outside the script, so it is correctness by construction, not by test.

# --- shadow selector: called before the lanes and after the row, and never changes the exit or the row ---
# The row with its clock fields normalised, so two runs of the same case compare equal.
norm_row() { tail -1 "$HISTORY" | awk -F'\t' -v OFS='\t' '{ $1 = "T"; $10 = "wall=W"; $17 = "lanes=L"; $19 = "lockwait=L"; print }'; }
RESULTS="$FAKE_REAL/.tmp/backend-test-results"
run_gate selector-missing env
if [[ "$status" -ne 0 ]] || compgen -G "$RESULTS/selector-shadow*" >/dev/null; then
  echo "selector-missing: $status, $(ls "$RESULTS")" >&2; exit 1
fi
row_without="$(norm_row)"
run_gate selector-missing-red env FAKE_FAILED_TEST=Real_Failure
[[ "$status" -eq 1 ]]
red_row_without="$(norm_row)"
# Records its arguments and interpreter flags; FAKE_SELECTOR=fail exits 3 on both calls, fail-pre on --pre only,
# skip-state exits 0 from --pre without writing the state, hang ignores TERM and sleeps in --pre. A --pre that
# succeeds writes the state file it was given, as the real one does.
cat >"$FAKE/scripts/select-affected-tests.py" <<'SELECTOR'
import os, signal, sys, time
with open(os.environ["FAKE_LOG"] + ".selector", "a", encoding="utf-8") as log:
    log.write(" ".join(sys.argv[1:]) + "\n")
with open(os.environ["FAKE_LOG"] + ".selector-flags", "a", encoding="utf-8") as log:
    log.write(f"isolated={sys.flags.isolated} dont_write_bytecode={sys.flags.dont_write_bytecode}\n")
print("selector output", sys.argv[1:])
mode = os.environ.get("FAKE_SELECTOR", "ok")
pre = "--pre" in sys.argv
if mode == "fail" or (mode == "fail-pre" and pre):
    sys.exit(3)
if mode == "hang" and pre:
    with open(os.environ["FAKE_LOG"] + ".selector-pid", "w", encoding="utf-8") as pid:
        pid.write(str(os.getpid()))
    signal.signal(signal.SIGTERM, signal.SIG_IGN)
    time.sleep(300)
if pre and mode != "skip-state":
    with open(sys.argv[sys.argv.index("--state") + 1], "w", encoding="utf-8") as state:
        state.write("{}")
SELECTOR
# "<mode> <state>" per call, the state path replaced by its role: the same one on both calls of a run, fresh per run.
selector_calls() {
  awk -v repo="$FAKE_REAL" -v results="$RESULTS" '{
    for (i = 1; i <= NF; i++) {
      if ($i == "--state") { state = $(i + 1); $(i + 1) = (state in seen ? seen[state] : (seen[state] = "STATE" ++n)) }
      if ($i == "--repo" && $(i + 1) == repo) $(i + 1) = "REPO"
      if ($i == "--results-root" && $(i + 1) == results) $(i + 1) = "RESULTS"
      if ($i == "--run-id") { id = $(i + 1); $(i + 1) = (("id:" id) in seen ? seen["id:" id] : (seen["id:" id] = "RUN" ++r)) }
    }
    print }' "$1"
}
run_gate selector-ok env
[[ "$status" -eq 0 && "$(norm_row)" == "$row_without" ]] || { echo "selector-ok changed the run: $status $(norm_row)" >&2; exit 1; }
[[ "$(selector_calls "$TMP/selector-ok.log.selector")" == "--repo REPO --pre --state STATE1 --run-id RUN1"$'\n'"--repo REPO --post --state STATE1 --run-id RUN1 --results-root RESULTS --failed - --gate-exit 0" ]] \
  || { echo "selector-ok calls:" >&2; cat "$TMP/selector-ok.log.selector" >&2; exit 1; }
# -I -B: isolated, and no bytecode written beside scripts/lib.
[[ "$(sort -u "$TMP/selector-ok.log.selector-flags")" == 'isolated=1 dont_write_bytecode=1' ]] \
  || { echo "selector flags: $(cat "$TMP/selector-ok.log.selector-flags")" >&2; exit 1; }
# The output goes to one fresh regular file of the gate's own making, never to the console.
mapfile -t selector_logs < <(compgen -G "$RESULTS/selector-shadow.log.*")
[[ "${#selector_logs[@]}" -eq 1 && -f "${selector_logs[0]}" && ! -L "${selector_logs[0]}" ]] \
  || { echo "selector logs: ${selector_logs[*]}" >&2; exit 1; }
grep -Fq 'selector output' "${selector_logs[0]}"
refute_grep -F 'selector output' <<<"$output"
# The state is per run: removed with the run, never left in the reports tree.
selector_state="$(awk '{ for (i = 1; i < NF; i++) if ($i == "--state") print $(i + 1) }' "$TMP/selector-ok.log.selector" | head -1)"
[[ ! -e "$selector_state" && "$selector_state" != "$RESULTS"/* ]] || { echo "selector state left at $selector_state" >&2; exit 1; }
run_gate selector-red env FAKE_FAILED_TEST=Real_Failure
[[ "$status" -eq 1 && "$(norm_row)" == "$red_row_without" ]] || { echo "selector-red changed the run: $status $(norm_row)" >&2; exit 1; }
# Each name carries the lane that failed it. Its siblings wrote no TRX for their failure: their names may be
# incomplete, which the hook is told.
grep -Fxq -- "--repo REPO --post --state STATE1 --run-id RUN1 --results-root RESULTS --failed Client.Persistence.Tests:Real_Failure,AI.Agent.Tests:Real_Failure --incomplete AI.Agent.Tests,Client.Persistence.Tests --gate-exit 1" \
  <(selector_calls "$TMP/selector-red.log.selector") \
  || { echo "selector-red calls:" >&2; cat "$TMP/selector-red.log.selector" >&2; exit 1; }
# The row keeps three names; the hook judges coverage from every failing test, so it gets all four.
run_gate selector-four env FAKE_ARCH_FAIL=1 FAKE_ARCH_FAIL_NAME='Four_A Four_B Four_C Four_D'
if [[ "$status" -ne 1 ]] || ! grep -Fq "$(printf '\tfailed=Four_A,Four_B,Four_C\t')" <(tail -1 "$HISTORY"); then
  echo "selector-four: $status $(tail -1 "$HISTORY")" >&2; exit 1
fi
grep -Fxq -- "--repo REPO --post --state STATE1 --run-id RUN1 --results-root RESULTS --failed architecture:Four_A,architecture:Four_B,architecture:Four_C,architecture:Four_D --incomplete AI.Agent.Tests,Client.Persistence.Tests,Tests --gate-exit 1" \
  <(selector_calls "$TMP/selector-four.log.selector") \
  || { echo "selector-four calls:" >&2; cat "$TMP/selector-four.log.selector" >&2; exit 1; }
# A fail-fast red discards the lanes' results: a sibling that had already finished red (Architecture answers only
# once the Agent lane's result exists), or a lane still running and cancelled, is incomplete for the hook, never
# credited by the Architecture names alone.
mkdir -p "$TMP/selector-arch-after-red-tmp"
run_gate selector-arch-after-red env FAKE_ARCH_FAIL=1 FAKE_FAILED_TEST=Real_Failure TMPDIR="$TMP/selector-arch-after-red-tmp" \
  FAKE_ARCH_AWAIT="compgen -G '$TMP/selector-arch-after-red-tmp/*/XE-Local-AI-Engine.AI.Agent.Tests.result' >/dev/null"
[[ "$status" -eq 1 ]] || { echo "selector-arch-after-red exited $status" >&2; printf '%s\n' "$output" >&2; exit 1; }
refute_grep -F arch-await-timeout "$TMP/selector-arch-after-red.log"
grep -Fxq -- "--repo REPO --post --state STATE1 --run-id RUN1 --results-root RESULTS --failed architecture:Layers_NeverReferenceUp --incomplete AI.Agent.Tests,Client.Persistence.Tests,Tests --gate-exit 1" \
  <(selector_calls "$TMP/selector-arch-after-red.log.selector") \
  || { echo "selector-arch-after-red calls:" >&2; cat "$TMP/selector-arch-after-red.log.selector" >&2; exit 1; }
: >"$PIDS_FILE"
# shellcheck disable=SC2016 # FAKE_ARCH_AWAIT is expanded by the fake host's eval, not here.
run_gate selector-arch-cancels env FAKE_ARCH_FAIL=1 FAKE_PIDS="$PIDS_FILE" FAKE_RUNNER_SLEEP=120 XE_GATE_CANCEL_GRACE=1 \
  FAKE_ARCH_AWAIT='[[ $(wc -l <"$FAKE_PIDS") -ge 2 ]]'
[[ "$status" -eq 1 ]] || { echo "selector-arch-cancels exited $status" >&2; printf '%s\n' "$output" >&2; exit 1; }
refute_grep -F arch-await-timeout "$TMP/selector-arch-cancels.log"
grep -Eq -- ' --incomplete ([^ ]*,)?Tests(,| |$)' <(selector_calls "$TMP/selector-arch-cancels.log.selector") \
  || { echo "selector-arch-cancels calls:" >&2; cat "$TMP/selector-arch-cancels.log.selector" >&2; exit 1; }
await_no_survivors selector-arch-cancels
# Architecture and the siblings red while the batched lane voids: the hook gets the void exit, which it never credits
# (scripts/select-affected-tests.py, verdict), whatever --failed and --incomplete name.
mkdir -p "$TMP/selector-mixed-void-tmp"
run_gate selector-mixed-void env FAKE_ARCH_FAIL=1 FAKE_FAILED_TEST=Real_Failure FAKE_RUNNER_EXIT=75 \
  TMPDIR="$TMP/selector-mixed-void-tmp" \
  FAKE_ARCH_AWAIT="compgen -G '$TMP/selector-mixed-void-tmp/*/XE-Local-AI-Engine.Tests.result' >/dev/null"
[[ "$status" -eq 75 ]] || { echo "selector-mixed-void exited $status" >&2; printf '%s\n' "$output" >&2; exit 1; }
refute_grep -F arch-await-timeout "$TMP/selector-mixed-void.log"
grep -Eq -- '^--repo REPO --post .* --gate-exit 75$' <(selector_calls "$TMP/selector-mixed-void.log.selector") \
  || { echo "selector-mixed-void calls:" >&2; cat "$TMP/selector-mixed-void.log.selector" >&2; exit 1; }
# A sibling whose console names one of its two failures: the other comes from its TRX, for the row and the hook.
run_gate selector-trx-names env FAKE_FAILED_TEST='Two_A(1)' FAKE_FAILED_TRX='Two_A Two_B'
if [[ "$status" -ne 1 ]] || ! grep -Fq "$(printf '\tfailed=Two_A,Two_B\t')" <(tail -1 "$HISTORY"); then
  echo "selector-trx-names: $status $(tail -1 "$HISTORY")" >&2; printf '%s\n' "$output" >&2; exit 1
fi
grep -Fxq 'FAILED TEST: Two_B' <<<"$output"
grep -Fxq -- "--repo REPO --post --state STATE1 --run-id RUN1 --results-root RESULTS --failed Client.Persistence.Tests:Two_A,Client.Persistence.Tests:Two_B,AI.Agent.Tests:Two_A,AI.Agent.Tests:Two_B --gate-exit 1" \
  <(selector_calls "$TMP/selector-trx-names.log.selector") \
  || { echo "selector-trx-names calls:" >&2; cat "$TMP/selector-trx-names.log.selector" >&2; exit 1; }
# Failed TRX rows are counted before their method names merge: two failed data rows of one method cover the summary's
# two failures, while a valid report with one failed row of the two leaves the hook told the names are incomplete.
for spec in 'rows Two_A,Two_A' 'short Two_A'; do
  read -r name trx <<<"$spec"
  run_gate "selector-trx-$name" env FAKE_FAILED_TEST='Two_A(1)' FAKE_FAILED_COUNT=2 FAKE_FAILED_TRX="${trx//,/ }"
  want="--failed Client.Persistence.Tests:Two_A,AI.Agent.Tests:Two_A --gate-exit 1"
  [[ "$name" == rows ]] || want="--failed Client.Persistence.Tests:Two_A,AI.Agent.Tests:Two_A --incomplete AI.Agent.Tests,Client.Persistence.Tests --gate-exit 1"
  grep -Fxq -- "--repo REPO --post --state STATE1 --run-id RUN1 --results-root RESULTS $want" \
    <(selector_calls "$TMP/selector-trx-$name.log.selector") \
    || { echo "selector-trx-$name calls:" >&2; cat "$TMP/selector-trx-$name.log.selector" >&2; exit 1; }
done
# Siblings that died before writing a summary or a TRX: their failed count is unknown, never zero, so the hook is
# told their names may be incomplete.
run_gate selector-crash env FAKE_NO_SUMMARY=1
grep -Fxq -- "--repo REPO --post --state STATE1 --run-id RUN1 --results-root RESULTS --failed - --incomplete AI.Agent.Tests,Client.Persistence.Tests --gate-exit 1" \
  <(selector_calls "$TMP/selector-crash.log.selector") \
  || { echo "selector-crash calls:" >&2; cat "$TMP/selector-crash.log.selector" >&2; exit 1; }
# A truncated result beside a summary is no failed count either: its TRX naming the one failure earns no full credit.
if (( EUID == 0 )); then echo "SKIP selector-truncated: root writes through the read-only result file" >&2
else
  mkdir -p "$TMP/truncated-tmp"
  run_gate selector-truncated env TMPDIR="$TMP/truncated-tmp" FAKE_TRUNCATED_RESULT=1 FAKE_FAILED_TEST=Real_Failure \
    FAKE_FAILED_TRX=Real_Failure
  grep -Fxq -- "--repo REPO --post --state STATE1 --run-id RUN1 --results-root RESULTS --failed Client.Persistence.Tests:Real_Failure,AI.Agent.Tests:Real_Failure --incomplete AI.Agent.Tests,Client.Persistence.Tests --gate-exit 1" \
    <(selector_calls "$TMP/selector-truncated.log.selector") \
    || { echo "selector-truncated calls:" >&2; cat "$TMP/selector-truncated.log.selector" >&2; printf '%s\n' "$output" >&2; exit 1; }
fi
# A truncated batched result under a green, zero-exit run is no pass: red and named, its failed count unknown.
if (( EUID == 0 )); then echo "SKIP batched-truncated: root writes through the read-only result file" >&2
else
  mkdir -p "$TMP/batched-truncated-tmp"
  run_gate batched-truncated env TMPDIR="$TMP/batched-truncated-tmp" FAKE_RUNNER_TRUNCATED_RESULT=1
  if [[ "$status" -ne 1 ]] || ! grep -Fxq 'FAILED: XE-Local-AI-Engine.Tests(result-unreadable)' <<<"$output"; then
    echo "batched-truncated exited $status" >&2; printf '%s\n' "$output" >&2; exit 1
  fi
  refute_grep -F 'BACKEND GATE GREEN' <<<"$output"
  grep -Eq -- ' --incomplete ([^ ]*,)?Tests(,| |$)' <(selector_calls "$TMP/batched-truncated.log.selector") \
    || { echo "batched-truncated calls:" >&2; cat "$TMP/batched-truncated.log.selector" >&2; exit 1; }
fi
# A --pre that fails, or succeeds without a state, is never followed by a --post.
for mode in fail skip-state; do
  run_gate "selector-$mode" env FAKE_SELECTOR="$mode"
  [[ "$status" -eq 0 && "$(norm_row)" == "$row_without" ]] || { echo "selector-$mode changed the run: $status $(norm_row)" >&2; exit 1; }
  [[ "$(selector_calls "$TMP/selector-$mode.log.selector")" == "--repo REPO --pre --state STATE1 --run-id RUN1" ]] \
    || { echo "selector-$mode calls:" >&2; cat "$TMP/selector-$mode.log.selector" >&2; exit 1; }
done
run_gate selector-fail-red env FAKE_SELECTOR=fail FAKE_FAILED_TEST=Real_Failure
[[ "$status" -eq 1 && "$(norm_row)" == "$red_row_without" ]] || { echo "selector-fail-red changed the run: $status $(norm_row)" >&2; exit 1; }
# Two runs over one retained COVERAGE_DIR: the second's failed --pre must not hand its --post the first run's state.
run_gate selector-reuse-1 env COVERAGE_DIR="$TMP/selector-cov"
run_gate selector-reuse-2 env COVERAGE_DIR="$TMP/selector-cov" FAKE_SELECTOR=fail-pre
[[ "$status" -eq 0 ]] || { echo "selector-reuse-2 exited $status" >&2; printf '%s\n' "$output" >&2; exit 1; }
[[ "$(wc -l <"$TMP/selector-reuse-1.log.selector")" -eq 2 && "$(wc -l <"$TMP/selector-reuse-2.log.selector")" -eq 1 ]] \
  || { echo "selector-reuse calls:" >&2; cat "$TMP/selector-reuse-1.log.selector" "$TMP/selector-reuse-2.log.selector" >&2; exit 1; }
# A FIFO or a link planted in a retained reports tree at the old fixed log name is never opened.
mkfifo "$TMP/selector-cov/selector-shadow.log"
run_gate selector-fifo env COVERAGE_DIR="$TMP/selector-cov" timeout -k 5 60
[[ "$status" -eq 0 ]] || { echo "selector-fifo exited $status" >&2; printf '%s\n' "$output" >&2; exit 1; }
rm -f "$TMP/selector-cov/selector-shadow.log"
: >"$TMP/selector-outside"
ln -s "$TMP/selector-outside" "$TMP/selector-cov/selector-shadow.log"
run_gate selector-link env COVERAGE_DIR="$TMP/selector-cov"
[[ "$status" -eq 0 && ! -s "$TMP/selector-outside" ]] || { echo "selector-link: $status, outside: $(cat "$TMP/selector-outside")" >&2; exit 1; }
# A hang is cut off (TERM, then KILL 5 s later) and the gate goes on: same exit, same row, nothing left running,
# and no --post for the state it never published.
run_gate selector-hang env FAKE_SELECTOR=hang
[[ "$status" -eq 0 && "$(norm_row)" == "$row_without" ]] || { echo "selector-hang changed the run: $status $(norm_row)" >&2; exit 1; }
if kill -0 "$(cat "$TMP/selector-hang.log.selector-pid")" 2>/dev/null; then echo "the hanging selector survived" >&2; exit 1; fi
[[ "$(wc -l <"$TMP/selector-hang.log.selector")" -eq 1 ]]
run_gate selector-off env XE_GATE_SELECTOR_SHADOW=0
[[ "$status" -eq 0 && ! -e "$TMP/selector-off.log.selector" ]] || { echo "XE_GATE_SELECTOR_SHADOW=0 still called it" >&2; exit 1; }
# A retained COVERAGE_DIR's earlier failed reports, future-dated, name no failure of a later run that wrote none: not a
# sibling's (only this run's own file counts) and not the batched lane's after an early stop (only the units this
# run's runner listed and finished count). The row and the selector see no name, and the batched lane stays incomplete.
run_gate stale-failed-1 env COVERAGE_DIR="$TMP/stale-failed" FAKE_FAILED_TRX=Stale_Sibling_Failure \
  FAKE_FAILED_TEST=Stale_Sibling_Failure FAKE_RUNNER_TRX_FAILED=1
grep -Fq "$(printf '\tfailed=Rows_RunInTheFakeHost,Stale_Sibling_Failure\t')" <(tail -1 "$HISTORY") \
  || { echo "stale-failed-1 named: $(tail -1 "$HISTORY")" >&2; printf '%s\n' "$output" >&2; exit 1; }
find "$TMP/stale-failed" -name '*.trx' -exec touch -d '+1 day' {} +
run_gate stale-failed-2 env COVERAGE_DIR="$TMP/stale-failed" FAKE_SIBLING_NO_TRX=1 FAKE_RUNNER_SUMMARY=none
if [[ "$status" -ne 1 ]] || ! grep -Fq "$(printf '\tfailed=-\t')" <(tail -1 "$HISTORY") \
  || grep -Eq 'Stale_Sibling_Failure|Rows_RunInTheFakeHost' "$TMP/stale-failed-2.log.selector" \
  || ! grep -Eq -- ' --incomplete ([^ ]*,)?Tests( |$)' "$TMP/stale-failed-2.log.selector"; then
  echo "stale-failed-2 exited $status: $(tail -1 "$HISTORY")" >&2; cat "$TMP/stale-failed-2.log.selector" >&2
  printf '%s\n' "$output" >&2; exit 1
fi
rm -f "$FAKE/scripts/select-affected-tests.py"

echo "run-backend-tests.test.sh: PASS"
