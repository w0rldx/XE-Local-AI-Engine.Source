#!/usr/bin/env bash

set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd -P)"
PROJECT_ROOT="$(git -C "${SCRIPT_DIR}" rev-parse --show-toplevel)"
APPHOST="${PROJECT_ROOT}/XE-Local-AI-Engine.AppHost/XE-Local-AI-Engine.AppHost.csproj"
TEMP_ROOT="$(mktemp -d)"
trap 'rm -rf -- "${TEMP_ROOT}"' EXIT
mkdir -p "${TEMP_ROOT}/bin"

cat >"${TEMP_ROOT}/bin/aspire" <<'FAKE'
#!/usr/bin/env bash
set -euo pipefail
printf '%q ' "$@" >>"${FAKE_ASPIRE_LOG}"
printf '\n' >>"${FAKE_ASPIRE_LOG}"
[[ "${1:-}" != start ]] || printf '%s\n' "${AspireCliBundlePath:-<unset>}" >"${FAKE_ASPIRE_LOG}.bundle"
case "${1:-}" in
  # Like the real CLI: --version reports ASPIRE_CLI_VERSION when set, the self row the installed build.
  --version) printf '%s\n' "${ASPIRE_CLI_VERSION:-${FAKE_CLI_VERSION}}" ;;
  doctor)
    [[ "${FAKE_VERSION_MODE:-ok}" != "fail" ]] || { echo "simulated: no aspire-cli under this Node" >&2; exit 1; }
    if [[ "${FAKE_VERSION_MODE:-ok}" == "fail-noisy" ]]; then
      printf '\n   %s   \nsecond line\n' "$(printf 'x%.0s' $(seq 1 250))" >&2
      exit 1
    fi
    [[ "${FAKE_VERSION_MODE:-ok}" != "garbage" ]] || { printf '{not-json\n'; exit 0; }
    printf '{"checks":[],"installations":[{"path":"/x/aspire","version":"%s","channel":"stable","status":"%s"}]}\n' \
      "${FAKE_CLI_VERSION}" "${FAKE_SELF_STATUS:-ok}"
    ;;
  ps)
    [[ "${FAKE_PS_MODE:-ok}" != "fail" ]] || exit 1
    [[ ! -f "${FAKE_PS_FAIL_MARKER}" ]] || exit 1
    if [[ "${FAKE_PS_MODE:-ok}" == "malformed" ]]; then printf '{not-json\n'; exit 0; fi
    if [[ -f "${FAKE_ASPIRE_STATE}" ]]; then
      printf '[{"appHostPath":"%s","appHostPid":%s,"status":"running","sdkVersion":"13.4.6","dashboardUrl":"https://localhost:12345/login?t=dashboard-secret"},{"appHostPath":"%s","appHostPid":999999,"status":"running","dashboardUrl":"https://localhost:9999/login?t=other-secret"}]\n' \
        "${FAKE_APPHOST}" "${FAKE_APPHOST_PID}" "${FAKE_OTHER_APPHOST}"
    else
      printf '[]\n'
    fi
    ;;
  start)
    sleep 0.1
    if [[ "${FAKE_START_MODE:-ok}" == "absent" || "${FAKE_START_MODE:-ok}" == "query-fail" ]]; then
      sleep 60 &
      printf '%s\n' "$!" >"${FAKE_LINGERING_PID}"
    fi
    [[ "${FAKE_START_MODE:-ok}" != "absent" ]] && : >"${FAKE_ASPIRE_STATE}"
    [[ "${FAKE_START_MODE:-ok}" != "query-fail" ]] || : >"${FAKE_PS_FAIL_MARKER}"
    [[ "${FAKE_START_MODE:-ok}" != "fail" ]] || exit 1
    printf '{"dashboardUrl":"https://localhost:12345/login?t=start-secret"}\n'
    ;;
  describe)
    [[ "${FAKE_DESCRIBE_MODE:-ok}" != "fail" ]] || exit 1
    if [[ "${FAKE_DESCRIBE_MODE:-ok}" == "malformed" ]]; then printf '{not-json\n'; exit 0; fi
    cat <<'JSON'
{"resources":[{"name":"app-random","displayName":"app","resourceType":"Project","state":"Running","healthStatus":"Healthy","environment":{"XE_NODE_SQLITE_KEY":"environment-secret"},"properties":{"resource.connectionString":"Data Source=secret"},"urls":[{"name":"https","url":"https://localhost:4567/?t=resource-secret"}]}]}
JSON
    ;;
  stop) rm -f -- "${FAKE_ASPIRE_STATE}" ;;
  *) exit 2 ;;
esac
FAKE
chmod 700 "${TEMP_ROOT}/bin/aspire"

export PATH="${TEMP_ROOT}/bin:${PATH}"
export FAKE_ASPIRE_LOG="${TEMP_ROOT}/aspire.log"
export FAKE_ASPIRE_STATE="${TEMP_ROOT}/running"
export FAKE_PS_FAIL_MARKER="${TEMP_ROOT}/ps-fail-after-start"
export FAKE_LINGERING_PID="${TEMP_ROOT}/lingering-pid"
export FAKE_APPHOST="${APPHOST}"
export FAKE_APPHOST_PID="$$"
export FAKE_OTHER_APPHOST="${PROJECT_ROOT}/../other-worktree/XE-Local-AI-Engine.AppHost/XE-Local-AI-Engine.AppHost.csproj"
export XE_ASPIRE_APPHOST="${APPHOST}"
mkdir -p "${TEMP_ROOT}/proc"
export XE_ASPIRE_PROC_ROOT="${TEMP_ROOT}/proc"
# The lab-data scan reads the real main checkout's .tmp; it is exercised on a fake checkout at the end.
export XE_DEV_STATUS_SKIP_LAB_SCAN=1
# The real AppHost path is targeted, so keep the endpoints file out of the real checkout's .tmp/.
export XE_DEV_ENDPOINTS_FILE="${TEMP_ROOT}/endpoints/dev-endpoints.json"

# One Aspire home per Aspire.Hosting.AppHost version: loading the helpers exports it unless ASPIRE_HOME is set, and the
# AppHost build (XeResolveAspireHome) and the CI bundle cache use the same layout, so none of the three prunes another
# version's runtime or misses the bundle another one extracted.
aspire_pin="$(sed -n 's/.*Include="Aspire\.Hosting\.AppHost" Version="\([^"]*\)".*/\1/p' "${PROJECT_ROOT}/Directory.Packages.props")"
[[ -n "${aspire_pin}" ]] || { echo "FAIL: no Aspire.Hosting.AppHost pin in Directory.Packages.props" >&2; exit 1; }
# shellcheck disable=SC2016  # expanded by the inner shell
home_of='source "$1/dev-aspire-common.sh"; printf "%s" "${ASPIRE_HOME}"'
default_home="$(env -u ASPIRE_HOME bash -c "${home_of}" _ "${SCRIPT_DIR}")"
[[ "${default_home}" == "${HOME}/.aspire-versions/${aspire_pin}" ]] \
  || { echo "FAIL: default Aspire home is ${default_home}, not ${HOME}/.aspire-versions/${aspire_pin}" >&2; exit 1; }
explicit_home="$(ASPIRE_HOME="${TEMP_ROOT}/explicit-home" bash -c "${home_of}" _ "${SCRIPT_DIR}")"
[[ "${explicit_home}" == "${TEMP_ROOT}/explicit-home" ]] \
  || { echo "FAIL: an explicit ASPIRE_HOME was replaced by ${explicit_home}" >&2; exit 1; }
# shellcheck disable=SC2016  # literal MSBuild and workflow expressions
grep -Fq '/.aspire-versions/$(_AspireAppHostPackageVersion)</_XeAspireHome>' "${APPHOST}" \
  || { echo "FAIL: the AppHost build no longer defaults to ~/.aspire-versions/<version>" >&2; exit 1; }
# shellcheck disable=SC2016  # literal workflow expression
for cached in bundle .aspire-bundle-version 'versions/${{ steps.aspire-apphost.outputs.version }}_*'; do
  grep -Fxq "            ~/.aspire-versions/\${{ steps.aspire-apphost.outputs.version }}/${cached}" \
    "${PROJECT_ROOT}/.github/workflows/build-and-test.yml" \
    || { echo "FAIL: the CI bundle cache misses the per-version Aspire home's ${cached}" >&2; exit 1; }
done

assert_not_contains() {
  local value="$1" forbidden="$2"
  [[ "${value}" != *"${forbidden}"* ]] || {
    echo "FAIL: output contained forbidden text: ${forbidden}" >&2
    exit 1
  }
}

assert_process_gone() {
  local pid="$1"
  for _ in $(seq 1 30); do
    [[ ! -e "/proc/${pid}" ]] && return 0
    [[ "$(awk '{ print $3 }' "/proc/${pid}/stat" 2>/dev/null || true)" == "Z" ]] && return 0
    sleep 0.1
  done
  echo "FAIL: lingering startup-session PID ${pid} survived cleanup" >&2
  return 1
}

# An aspire that does not run, or none at all: dev-start prints one line on stderr (led by the failed probe's first
# error line, when there was a probe), nothing on stdout, exits 2 and launches nothing (the only aspire call is the
# probe, or none). Arguments after the expected lead, hint and aspire log are env assignments for dev-start alone;
# XDG_DATA_HOME and MISE_DATA_DIR start unset.
sdk_version="$(sed -n 's/.*Include="Aspire\.Hosting\.AppHost" Version="\([^"]*\)".*/\1/p' "${PROJECT_ROOT}/Directory.Packages.props")"
[[ -n "${sdk_version}" ]] || { echo "FAIL: no Aspire.Hosting.AppHost pin in ${PROJECT_ROOT}/Directory.Packages.props" >&2; exit 1; }
# The fake reports the paired CLI, in the real CLI's `<version>+<commit>` form, unless a case overrides it.
export FAKE_CLI_VERSION="${sdk_version}+0123456789abcdef"
run_refused_start() {
  local expected_log="$1" status
  shift
  : >"${FAKE_ASPIRE_LOG}"
  set +e
  env -u XDG_DATA_HOME -u MISE_DATA_DIR "$@" "${SCRIPT_DIR}/dev-start.sh" >"${TEMP_ROOT}/hint.out" 2>"${TEMP_ROOT}/hint.err"
  status=$?
  set -e
  [[ "${status}" -eq 2 ]] || { echo "FAIL: dev-start exited ${status}, not 2, without a runnable aspire ($*)" >&2; exit 1; }
  [[ ! -s "${TEMP_ROOT}/hint.out" ]] || { echo "FAIL: dev-start wrote stdout: $(cat "${TEMP_ROOT}/hint.out")" >&2; exit 1; }
  [[ "$(wc -l <"${TEMP_ROOT}/hint.err")" -eq 1 ]] \
    || { echo "FAIL: wanted one stderr line ($*), got: $(cat "${TEMP_ROOT}/hint.err")" >&2; exit 1; }
  [[ "$(cat "${FAKE_ASPIRE_LOG}")" == "${expected_log}" ]] \
    || { echo "FAIL: aspire ran more than the probe ($*): $(cat "${FAKE_ASPIRE_LOG}")" >&2; exit 1; }
}
assert_cli_hint() {
  local lead="$1" expected="$2" expected_log="$3"
  shift 3
  run_refused_start "${expected_log}" "$@"
  [[ "$(cat "${TEMP_ROOT}/hint.err")" == "[dev-aspire] ${lead}The Aspire CLI is missing, does not run or does not match the AppHost pin. "*"${expected}, then mise reshim." ]] \
    || { echo "FAIL: wanted the hint led by '${lead}' naming ${expected} ($*), got: $(cat "${TEMP_ROOT}/hint.err")" >&2; exit 1; }
}
probe_lead="aspire doctor --self failed: simulated: no aspire-cli under this Node. "
assert_cli_hint "${probe_lead}" "npm install -g @microsoft/aspire-cli@${sdk_version}" "doctor --self --format json --nologo --non-interactive " FAKE_VERSION_MODE=fail
# A scratch XDG_DATA_HOME without MISE_DATA_DIR: the probe's error, the MISE_DATA_DIR remedy, then the install hint.
scratch_lead="${probe_lead}If this is a scratch XDG_DATA_HOME, it hides mise's tool store: export MISE_DATA_DIR=${HOME}/.local/share/mise. Otherwise: "
assert_cli_hint "${scratch_lead}" "npm install -g @microsoft/aspire-cli@${sdk_version}" "doctor --self --format json --nologo --non-interactive " FAKE_VERSION_MODE=fail \
  XDG_DATA_HOME="${TEMP_ROOT}/xdg"
# XDG_DATA_HOME set to the default (through a symlink, in a fake HOME) hides nothing: the install hint alone.
mkdir -p "${TEMP_ROOT}/home/.local/share"
ln -s "${TEMP_ROOT}/home/.local/share" "${TEMP_ROOT}/share-link"
assert_cli_hint "${probe_lead}" "npm install -g @microsoft/aspire-cli@${sdk_version}" "doctor --self --format json --nologo --non-interactive " FAKE_VERSION_MODE=fail \
  HOME="${TEMP_ROOT}/home" XDG_DATA_HOME="${TEMP_ROOT}/home/.local/share"
assert_cli_hint "${probe_lead}" "npm install -g @microsoft/aspire-cli@${sdk_version}" "doctor --self --format json --nologo --non-interactive " FAKE_VERSION_MODE=fail \
  HOME="${TEMP_ROOT}/home" XDG_DATA_HOME="${TEMP_ROOT}/share-link"
# Both set: the tool store is reachable, so the failure is the CLI's own and the install hint stays.
assert_cli_hint "${probe_lead}" "npm install -g @microsoft/aspire-cli@${sdk_version}" "doctor --self --format json --nologo --non-interactive " FAKE_VERSION_MODE=fail \
  XDG_DATA_HOME="${TEMP_ROOT}/xdg" MISE_DATA_DIR="${TEMP_ROOT}/mise"
# Only the first non-blank error line leads, trimmed and capped at 200 characters.
assert_cli_hint "aspire doctor --self failed: $(printf 'x%.0s' $(seq 1 200)). " "npm install -g @microsoft/aspire-cli@${sdk_version}" \
  "doctor --self --format json --nologo --non-interactive " FAKE_VERSION_MODE=fail-noisy
# A CLI that runs but is not the AppHost pin's release (the 13.x CLI against a 17.x AppHost) is refused the same way,
# led by both versions; an unreadable version, a self row that is not ok and no self row are refused too.
assert_cli_hint "aspire doctor --self reports 13.6.5, but the AppHost pins Aspire ${sdk_version}. " \
  "npm install -g @microsoft/aspire-cli@${sdk_version}" "doctor --self --format json --nologo --non-interactive " FAKE_CLI_VERSION=13.6.5+b33d222049f1ecc3
assert_cli_hint "aspire doctor --self reports ${sdk_version}-preview.1, but the AppHost pins Aspire ${sdk_version}. " \
  "npm install -g @microsoft/aspire-cli@${sdk_version}" "doctor --self --format json --nologo --non-interactive " FAKE_CLI_VERSION="${sdk_version}-preview.1"
assert_cli_hint "aspire doctor --self reports no version, but the AppHost pins Aspire ${sdk_version}. " \
  "npm install -g @microsoft/aspire-cli@${sdk_version}" "doctor --self --format json --nologo --non-interactive " FAKE_CLI_VERSION="update available"
assert_cli_hint "aspire doctor --self reports no version, but the AppHost pins Aspire ${sdk_version}. " \
  "npm install -g @microsoft/aspire-cli@${sdk_version}" "doctor --self --format json --nologo --non-interactive " FAKE_SELF_STATUS=failed
assert_cli_hint "aspire doctor --self reports no version, but the AppHost pins Aspire ${sdk_version}. " \
  "npm install -g @microsoft/aspire-cli@${sdk_version}" "doctor --self --format json --nologo --non-interactive " FAKE_VERSION_MODE=garbage
# ASPIRE_CLI_VERSION in the caller's environment changes what `aspire --version` reports, not the release the probe
# reads: an installed 13.6.5 emulating the pin is still refused, and the paired CLI emulating 13.6.5 is still accepted.
assert_cli_hint "aspire doctor --self reports 13.6.5, but the AppHost pins Aspire ${sdk_version}. " \
  "npm install -g @microsoft/aspire-cli@${sdk_version}" "doctor --self --format json --nologo --non-interactive " FAKE_CLI_VERSION=13.6.5+b33d222049f1ecc3 \
  ASPIRE_CLI_VERSION="${sdk_version}"
# shellcheck disable=SC2016  # expanded by the inner shell
ASPIRE_CLI_VERSION=13.6.5 bash -c 'source "$1/dev-aspire-common.sh"; dev_require_runnable_aspire' _ "${SCRIPT_DIR}" \
  || { echo "FAIL: the paired CLI was refused under ASPIRE_CLI_VERSION=13.6.5" >&2; exit 1; }
# shellcheck disable=SC2016  # expanded by the inner shell
bash -c 'source "$1/dev-aspire-common.sh"; dev_require_runnable_aspire' _ "${SCRIPT_DIR}" \
  || { echo "FAIL: the paired CLI was refused" >&2; exit 1; }
# A fake AppHost whose checkout pins no Aspire.Hosting.AppHost: the hint drops the version.
mkdir -p "${TEMP_ROOT}/nopin/AppHost"
printf '<Project Sdk="Microsoft.NET.Sdk"/>\n' >"${TEMP_ROOT}/nopin/AppHost/AppHost.csproj"
printf '<Project><ItemGroup><PackageVersion Include="Other" Version="1.0.0" /></ItemGroup></Project>\n' \
  >"${TEMP_ROOT}/nopin/Directory.Packages.props"
assert_cli_hint "${probe_lead}" "npm install -g @microsoft/aspire-cli" "doctor --self --format json --nologo --non-interactive " FAKE_VERSION_MODE=fail \
  XE_ASPIRE_APPHOST="${TEMP_ROOT}/nopin/AppHost/AppHost.csproj"
# No aspire on PATH: only the tools dev-start needs before the check, linked into a bare directory.
mkdir -p "${TEMP_ROOT}/no-aspire"
for tool in bash dirname basename realpath sed head; do
  ln -s "$(command -v "${tool}")" "${TEMP_ROOT}/no-aspire/${tool}"
done
[[ -z "$(PATH="${TEMP_ROOT}/no-aspire" command -v aspire)" ]] || { echo "FAIL: aspire still on the bare PATH" >&2; exit 1; }
assert_cli_hint "" "npm install -g @microsoft/aspire-cli@${sdk_version}" "" PATH="${TEMP_ROOT}/no-aspire"
# ...even with a scratch XDG_DATA_HOME: a missing CLI is installed, not looked up elsewhere.
assert_cli_hint "" "npm install -g @microsoft/aspire-cli@${sdk_version}" "" PATH="${TEMP_ROOT}/no-aspire" \
  XDG_DATA_HOME="${TEMP_ROOT}/xdg"
# ...and an AppHost path that does not exist: the hint still prints (the failed read is no exit), without a version.
assert_cli_hint "" "npm install -g @microsoft/aspire-cli" "" PATH="${TEMP_ROOT}/no-aspire" \
  XE_ASPIRE_APPHOST="${TEMP_ROOT}/missing/XE-Local-AI-Engine.AppHost.csproj"
: >"${FAKE_ASPIRE_LOG}"

set +e
stopped_output="$("${SCRIPT_DIR}/dev-status.sh" --json 2>&1)"
stopped_status=$?
set -e
[[ "${stopped_status}" -eq 3 && "${stopped_output}" == *'"status":"stopped"'* ]]

start_output="$("${SCRIPT_DIR}/dev-start.sh")"
assert_not_contains "${start_output}" "start-secret"
# The build stamps the Aspire home's stable bundle link, not the CLI's prunable versions/<fingerprint> layout.
[[ "$(cat "${FAKE_ASPIRE_LOG}.bundle")" == "${ASPIRE_HOME:-${default_home}}/bundle" ]] \
  || { echo "FAIL: dev-start passed AspireCliBundlePath=$(cat "${FAKE_ASPIRE_LOG}.bundle")" >&2; exit 1; }
grep -q -- '--isolated' "${FAKE_ASPIRE_LOG}"
grep -Fq -- "--apphost ${APPHOST}" "${FAKE_ASPIRE_LOG}"

status_output="$("${SCRIPT_DIR}/dev-status.sh" --json)"
[[ "${status_output}" == *'"health": "Healthy"'* ]]
assert_not_contains "${status_output}" "dashboard-secret"
assert_not_contains "${status_output}" "resource-secret"
assert_not_contains "${status_output}" "environment-secret"
assert_not_contains "${status_output}" "connectionString"
assert_not_contains "${status_output}" "other-worktree"
assert_not_contains "${status_output}" "other-secret"

# dev-start.sh leaves the current loopback URLs in the endpoints file, token-free; dev-status reports it as live.
endpoints="$(cat "${XE_DEV_ENDPOINTS_FILE}")"
assert_not_contains "${endpoints}" "secret"
python3 -c '
import json, sys
doc = json.loads(sys.argv[1])
assert sorted(doc) == ["appUrl", "dashboardUrl", "pid", "startedAt", "worktree"], doc
assert doc["appUrl"] == "https://localhost:4567/", doc
assert doc["dashboardUrl"] == "https://localhost:12345/login", doc
assert doc["pid"] == int(sys.argv[2]), doc
assert doc["worktree"] == sys.argv[3], doc
assert doc["startedAt"].endswith("Z"), doc
' "${endpoints}" "$$" "${PROJECT_ROOT}" || { echo "FAIL: endpoints file: ${endpoints}" >&2; exit 1; }
endpoints_state() { python3 -c 'import json, sys; print(json.dumps(json.load(sys.stdin)["endpointsFile"], sort_keys=True))'; }
[[ "$(endpoints_state <<<"${status_output}")" == "{\"path\": \"${XE_DEV_ENDPOINTS_FILE}\", \"pid\": $$, \"stale\": false}" ]] \
  || { echo "FAIL: dev-status --json endpointsFile: ${status_output}" >&2; exit 1; }
grep -Fxq "[dev-status] endpoints=${XE_DEV_ENDPOINTS_FILE}" <<<"$("${SCRIPT_DIR}/dev-status.sh")" \
  || { echo "FAIL: dev-status table lacks the live endpoints line" >&2; exit 1; }

"${SCRIPT_DIR}/dev-stop.sh" --dry-run >/dev/null
[[ -f "${FAKE_ASPIRE_STATE}" && -f "${XE_DEV_ENDPOINTS_FILE}" ]]
"${SCRIPT_DIR}/dev-stop.sh" >/dev/null
[[ ! -f "${FAKE_ASPIRE_STATE}" ]]
[[ ! -e "${XE_DEV_ENDPOINTS_FILE}" ]] || { echo "FAIL: dev-stop.sh left the endpoints file" >&2; exit 1; }

# A file whose PID is gone (a crashed host) is reported STALE in both formats; dev-stop.sh with nothing running clears it.
printf '{"appUrl":"https://localhost:1/","pid":999999999}\n' >"${XE_DEV_ENDPOINTS_FILE}"
stale_table="$("${SCRIPT_DIR}/dev-status.sh" || true)"
[[ "${stale_table}" == *"[dev-status] endpoints=${XE_DEV_ENDPOINTS_FILE} STALE (pid 999999999 is not running)"* ]] \
  || { echo "FAIL: stale endpoints file not flagged: ${stale_table}" >&2; exit 1; }
[[ "$( ("${SCRIPT_DIR}/dev-status.sh" --json || true) | endpoints_state)" \
  == "{\"path\": \"${XE_DEV_ENDPOINTS_FILE}\", \"pid\": 999999999, \"stale\": true}" ]] \
  || { echo "FAIL: stopped --json lacks the stale endpointsFile" >&2; exit 1; }
[[ "$("${SCRIPT_DIR}/dev-stop.sh" --dry-run)" == *"--dry-run: would remove ${XE_DEV_ENDPOINTS_FILE}."* ]] \
  || { echo "FAIL: stopped-host dry run did not name the endpoints file" >&2; exit 1; }
[[ -f "${XE_DEV_ENDPOINTS_FILE}" ]] || { echo "FAIL: dev-stop.sh --dry-run removed the endpoints file" >&2; exit 1; }
"${SCRIPT_DIR}/dev-stop.sh" >/dev/null
[[ ! -e "${XE_DEV_ENDPOINTS_FILE}" ]] || { echo "FAIL: dev-stop.sh kept a stale endpoints file" >&2; exit 1; }

# Only loopback URLs are written: a non-loopback app URL writes nothing.
set +e
bash -c 'source "$1/dev-aspire-common.sh"; dev_write_endpoints' _ "${SCRIPT_DIR}" \
  <<<'{"pid":4242,"dashboardUrl":"","resources":[{"name":"app","urls":[{"url":"https://192.0.2.7:4567/"}]}]}'
remote_status=$?
set -e
[[ "${remote_status}" -eq 1 && ! -e "${XE_DEV_ENDPOINTS_FILE}" ]] \
  || { echo "FAIL: a non-loopback app URL was written (status ${remote_status})" >&2; exit 1; }
grep -Fq -- "stop --apphost ${APPHOST} --non-interactive --nologo" "${FAKE_ASPIRE_LOG}"

# Survivor grace: the fake /proc anchors the AppHost PID (this shell) and links each survivor's stat and
# cmdline to its real /proc entry, so a survivor drops out of the snapshot's identity check once it exits.
mkdir -p "${XE_ASPIRE_PROC_ROOT}/$$"
printf '%s (bash) S 1 %s %s 0 0 0 0 0 0 0 0 0 0 0 0 0 0 0 1000\n' "$$" "$$" "$$" >"${XE_ASPIRE_PROC_ROOT}/$$/stat"
printf 'bash' >"${XE_ASPIRE_PROC_ROOT}/$$/cmdline"
link_survivor() {
  local pid="$1"
  for _ in $(seq 1 50); do
    [[ "$(cat "/proc/${pid}/cmdline" 2>/dev/null | tr '\0' ' ')" == sleep* ]] && break
    sleep 0.1
  done
  mkdir -p "${XE_ASPIRE_PROC_ROOT}/${pid}"
  ln -s "/proc/${pid}/stat" "${XE_ASPIRE_PROC_ROOT}/${pid}/stat"
  ln -s "/proc/${pid}/cmdline" "${XE_ASPIRE_PROC_ROOT}/${pid}/cmdline"
}
# Bash's own clock: uutils `date +%s%3N` drops the leading zeros of %N, so in the first 100 ms of a second it reads up
# to 0.9 s late, and a start stamped there shrinks a 1.5 s run below 1000 ms.
now_ms() { echo "$(( ${EPOCHREALTIME//[!0-9]/} / 1000 ))"; }

# A scoped process that exits on its own inside the settle budget (DCP after `aspire stop`) is never signalled,
# and its exit ends the wait early. The zero-padded budget is read as base 10, not as an invalid octal number.
sleep 1 &
settling_pid=$!
link_survivor "${settling_pid}"
: >"${FAKE_ASPIRE_STATE}"
started_ms="$(now_ms)"
settle_output="$(XE_DEV_STOP_SETTLE_SECONDS=08 "${SCRIPT_DIR}/dev-stop.sh")"
elapsed_ms=$(( $(now_ms) - started_ms ))
assert_not_contains "${settle_output}" "SIGTERM"
[[ "${settle_output}" == *"[dev-stop] Stopped." ]] || { echo "FAIL: settled stop output: ${settle_output}" >&2; exit 1; }
(( elapsed_ms < 6000 )) || { echo "FAIL: settle wait did not exit early (${elapsed_ms} ms)" >&2; exit 1; }
assert_process_gone "${settling_pid}"
rm -rf -- "${XE_ASPIRE_PROC_ROOT:?}/${settling_pid}"

sleep 60 &
draining_pid=$!
link_survivor "${draining_pid}"
: >"${FAKE_ASPIRE_STATE}"
started_ms="$(now_ms)"
grace_output="$(XE_DEV_STOP_SETTLE_SECONDS=01 XE_DEV_STOP_GRACE_SECONDS=09 "${SCRIPT_DIR}/dev-stop.sh")"
elapsed_ms=$(( $(now_ms) - started_ms ))
[[ "${grace_output}" == *"Still alive after a 1s settle: SIGTERM scoped survivors: ${draining_pid}"* ]] \
  || { echo "FAIL: survivor ${draining_pid} was not SIGTERMed after the settle: ${grace_output}" >&2; exit 1; }
assert_not_contains "${grace_output}" "SIGKILL"
# SIGTERM comes only after the settle budget, and a survivor that exits on it ends the grace wait early, well
# inside the 9 s budget.
(( elapsed_ms >= 1000 && elapsed_ms < 5000 )) || { echo "FAIL: settle then grace took ${elapsed_ms} ms" >&2; exit 1; }
assert_process_gone "${draining_pid}"
rm -rf -- "${XE_ASPIRE_PROC_ROOT:?}/${draining_pid}"

( trap '' TERM; exec sleep 60 ) &
stubborn_pid=$!
link_survivor "${stubborn_pid}"
: >"${FAKE_ASPIRE_STATE}"
started_ms="$(now_ms)"
grace_output="$(XE_DEV_STOP_SETTLE_SECONDS=0 XE_DEV_STOP_GRACE_SECONDS=1 "${SCRIPT_DIR}/dev-stop.sh")"
elapsed_ms=$(( $(now_ms) - started_ms ))
[[ "${grace_output}" == *"Grace period of 1s elapsed; SIGKILL scoped survivors: ${stubborn_pid}"* ]] \
  || { echo "FAIL: survivor ${stubborn_pid} was not SIGKILLed after the grace: ${grace_output}" >&2; exit 1; }
(( elapsed_ms >= 1000 )) || { echo "FAIL: SIGKILL came before the grace budget (${elapsed_ms} ms)" >&2; exit 1; }
assert_process_gone "${stubborn_pid}"
rm -rf -- "${XE_ASPIRE_PROC_ROOT:?}/${stubborn_pid}" "${XE_ASPIRE_PROC_ROOT:?}/$$"

export FAKE_PS_MODE=fail
start_count_before="$(grep -c '^start ' "${FAKE_ASPIRE_LOG}" || true)"
set +e
query_failure="$("${SCRIPT_DIR}/dev-start.sh" 2>&1)"
query_failure_status=$?
set -e
[[ "${query_failure_status}" -eq 4 ]]
[[ "${query_failure}" == *"refusing to launch"* ]]
[[ "$(grep -c '^start ' "${FAKE_ASPIRE_LOG}" || true)" -eq "${start_count_before}" ]]

set +e
smoke_failure="$("${SCRIPT_DIR}/aspire-readiness-smoke.sh" 2>&1)"
smoke_failure_status=$?
set -e
[[ "${smoke_failure_status}" -eq 4 ]]
[[ "${smoke_failure}" == *"refusing to start"* ]]
unset FAKE_PS_MODE

: >"${FAKE_ASPIRE_STATE}"
export FAKE_DESCRIBE_MODE=malformed
set +e
describe_failure="$("${SCRIPT_DIR}/dev-status.sh" --json 2>&1)"
describe_failure_status=$?
set -e
[[ "${describe_failure_status}" -eq 4 ]]
[[ "${describe_failure}" == *"malformed JSON"* ]]
assert_not_contains "${describe_failure}" '"resources": []'
unset FAKE_DESCRIBE_MODE
"${SCRIPT_DIR}/dev-stop.sh" >/dev/null

export FAKE_START_MODE=fail
set +e
partial_failure="$("${SCRIPT_DIR}/dev-start.sh" 2>&1)"
partial_failure_status=$?
set -e
[[ "${partial_failure_status}" -eq 1 ]]
[[ "${partial_failure}" == *"Aspire failed to start"* ]]
assert_not_contains "${partial_failure}" "dashboard-token-secret"
[[ ! -f "${FAKE_ASPIRE_STATE}" ]]
unset FAKE_START_MODE

export FAKE_START_MODE=absent
set +e
absent_failure="$("${SCRIPT_DIR}/dev-start.sh" 2>&1)"
absent_failure_status=$?
set -e
[[ "${absent_failure_status}" -eq 1 ]]
[[ "${absent_failure}" == *"was not registered"* ]]
assert_process_gone "$(cat "${FAKE_LINGERING_PID}")"
unset FAKE_START_MODE

export FAKE_START_MODE=query-fail
set +e
unreadable_failure="$("${SCRIPT_DIR}/dev-start.sh" 2>&1)"
unreadable_failure_status=$?
set -e
[[ "${unreadable_failure_status}" -eq 4 ]]
[[ "${unreadable_failure}" == *"state became unreadable"* ]]
assert_process_gone "$(cat "${FAKE_LINGERING_PID}")"
rm -f "${FAKE_ASPIRE_STATE}" "${FAKE_PS_FAIL_MARKER}"
unset FAKE_START_MODE

# The SPA bundle the app origin serves is the one last built into the Client's wwwroot. dev-status derives both
# paths from the AppHost it reports on, so a fake checkout with dated files drives the staleness warning: a JSON
# field (the output stays valid JSON) and one table line, never a failure.
SPA_ROOT="${TEMP_ROOT}/spa-root"
SPA_APPHOST="${SPA_ROOT}/XE-Local-AI-Engine.AppHost/XE-Local-AI-Engine.AppHost.csproj"
SPA_BUNDLE="${SPA_ROOT}/XE-Local-AI-Engine.Client/wwwroot/index.html"
SPA_SRC="${SPA_ROOT}/XE-Local-AI-Engine.Client.React/src"
mkdir -p "$(dirname "${SPA_APPHOST}")" "$(dirname "${SPA_BUNDLE}")" "${SPA_SRC}/test"
: >"${SPA_APPHOST}"
printf 'app\n' >"${SPA_SRC}/App.tsx"
touch -d '2026-01-02' "${SPA_SRC}/App.tsx"
printf 'bundle\n' >"${SPA_BUNDLE}"
touch -d '2026-01-01' "${SPA_BUNDLE}"
: >"${FAKE_ASPIRE_STATE}"
spa_status() { FAKE_APPHOST="${SPA_APPHOST}" XE_ASPIRE_APPHOST="${SPA_APPHOST}" "${SCRIPT_DIR}/dev-status.sh" "$@"; }
spa_warning() { python3 -c 'import json, sys; print(json.load(sys.stdin)["spaBundleWarning"] or "")' <<<"$1"; }

stale_json="$(spa_status --json)"
[[ "$(spa_warning "${stale_json}")" == "the app origin serves a SPA bundle built before src/App.tsx changed; use the client-react (Vite) origin, or run pnpm run build"* ]]
[[ "$(spa_status)" == *"[dev-status] WARNING: the app origin serves a SPA bundle built before src/App.tsx changed"* ]]

touch -d '2026-01-03' "${SPA_BUNDLE}"
[[ -z "$(spa_warning "$(spa_status --json)")" ]]
[[ "$(spa_status)" != *"WARNING"* ]]

# Tests are not in the bundle: editing one does not make it stale.
printf 'test\n' >"${SPA_SRC}/App.test.tsx"
printf 'setup\n' >"${SPA_SRC}/test/Setup.ts"
touch -d '2026-01-05' "${SPA_SRC}/App.test.tsx" "${SPA_SRC}/test/Setup.ts"
[[ -z "$(spa_warning "$(spa_status --json)")" ]]

rm -f "${SPA_BUNDLE}"
[[ "$(spa_warning "$(spa_status --json)")" == "the app origin has no built SPA bundle (${SPA_BUNDLE} is missing);"* ]]

# The check is advisory: with no frontend src/ at all (an AppHost in a checkout without one) the status is
# still printed, the exit code is the plain one, and the JSON stays valid.
rm -rf "${SPA_SRC}"
for format in --json ""; do
  set +e
  no_src_output="$(spa_status ${format:+"${format}"} 2>&1)"
  no_src_status=$?
  set -e
  [[ "${no_src_status}" -eq 0 ]] || { echo "FAIL: dev-status ${format} exited ${no_src_status} without src/: ${no_src_output}" >&2; exit 1; }
done
[[ -z "$(spa_warning "$(spa_status --json)")" ]]
[[ "$(spa_status)" == *"health=Healthy"* ]]
rm -f "${FAKE_ASPIRE_STATE}"

# Lab data under the MAIN checkout's .tmp/: a fake checkout with a linked worktree under .tmp/worktrees runs the
# worktree's copy of dev-status, which must still list the main checkout's .tmp and every linked worktree's
# .tmp/lab. A fake du reports each directory's
# size and newest date from marker files; a `.hang` marker makes it hang until the scan timeout.
LAB_MAIN="${TEMP_ROOT}/lab-main"
LAB_WT="${LAB_MAIN}/.tmp/worktrees/wt"
git init -q "${LAB_MAIN}"
git -C "${LAB_MAIN}" worktree add -q --orphan -b lab-wt "${LAB_WT}" 2>/dev/null
mkdir -p "${LAB_WT}/scripts/lib" "${LAB_WT}/XE-Local-AI-Engine.AppHost" "${TEMP_ROOT}/du-bin"
cp "${SCRIPT_DIR}/dev-status.sh" "${SCRIPT_DIR}/dev-aspire-common.sh" "${LAB_WT}/scripts/"
cp "${SCRIPT_DIR}/lib/"*.sh "${LAB_WT}/scripts/lib/"
LAB_APPHOST="${LAB_WT}/XE-Local-AI-Engine.AppHost/XE-Local-AI-Engine.AppHost.csproj"
: >"${LAB_APPHOST}"
cat >"${TEMP_ROOT}/du-bin/du" <<'FAKE'
#!/usr/bin/env bash
dir="${*: -1}"
[[ ! -f "${dir}/.hang" ]] || exec sleep 30  # real-timer: stands in for a walk the scan timeout must cut short
printf '%s\t%s\t%s\n' "$(cat "${dir}/.gb" 2>/dev/null || echo 1)" "$(cat "${dir}/.newest" 2>/dev/null || echo 2026-01-01)" "${dir}"
FAKE
chmod 700 "${TEMP_ROOT}/du-bin/du"
lab_dir() {  # [LAB_IN=checkout] lab_dir NAME GB [OWNER-lines]
  local tmp="${LAB_IN:-${LAB_MAIN}}/.tmp"
  mkdir -p "${tmp}/$1"
  echo "$2" >"${tmp}/$1/.gb"
  echo 2026-10-01 >"${tmp}/$1/.newest"
  [[ -z "${3:-}" ]] || printf '%b' "$3" >"${tmp}/$1/OWNER"
}
# lab-up.sh creates a lab under the checkout it runs from: a second linked worktree outside the main .tmp holds labs.
LAB_WT2="${TEMP_ROOT}/lab-wt2"
git -C "${LAB_MAIN}" worktree add -q --orphan -b lab-wt2 "${LAB_WT2}" 2>/dev/null
LAB_IN="${LAB_WT2}" lab_dir lab/wt-owned 6 'plan=plan-c\ndelete_after=2999-01-01\n'
LAB_IN="${LAB_WT2}" lab_dir lab/wt-unowned 7
LAB_IN="${LAB_WT2}" lab_dir lab/wt-small 1
lab_dir owned-lab 5 'plan=plan-a\ncreated=2026-10-01T00:00:00Z\ndelete_after=2999-01-01\n'
lab_dir unowned-data 3
lab_dir expired-lab 2 'plan=old-plan\ndelete_after=2000-01-01\n'
lab_dir small-dir 1 'plan=plan-s\ndelete_after=2999-01-01\n'
lab_dir lab/default 4 'plan=plan-b\ndelete_after=2999-01-01\n'
lab_dir logs 9
lab_dir slow-dir 1
: >"${LAB_MAIN}/.tmp/slow-dir/.hang"
lab_status() {
  env XE_DEV_STATUS_SKIP_LAB_SCAN="${LAB_SKIP:-0}" PATH="${TEMP_ROOT}/du-bin:${PATH}" XE_DEV_STATUS_LAB_SCAN_TIMEOUT_SECONDS=1 \
    FAKE_APPHOST="${LAB_APPHOST}" XE_ASPIRE_APPHOST="${LAB_APPHOST}" "${LAB_WT}/scripts/dev-status.sh" "$@"
}
set +e
lab_table="$(lab_status)"
lab_table_status=$?
lab_json="$(lab_status --json)"
set -e
[[ "${lab_table_status}" -eq 3 ]] || { echo "FAIL: stopped dev-status with lab scan exited ${lab_table_status}" >&2; exit 1; }
expect_line() {
  grep -Eq -- "$1" <<<"${lab_table}" || { echo "FAIL: lab table lacks /$1/:" >&2; echo "${lab_table}" >&2; exit 1; }
}
expect_line "^\[dev-status\] Lab data under ${LAB_MAIN}/\.tmp/ and linked worktrees' \.tmp/lab/ \(over 1 GB\):$"
expect_line '^  owned-lab +5G  newest=2026-10-01  plan=plan-a delete_after=2999-01-01$'
expect_line '^  unowned-data +3G  newest=2026-10-01  UNOWNED$'
expect_line '^  expired-lab +2G  newest=2026-10-01  plan=old-plan delete_after=2000-01-01 EXPIRED$'
expect_line '^  lab/default +4G  newest=2026-10-01  plan=plan-b delete_after=2999-01-01$'
expect_line '^  slow-dir +\?G  newest=\?  UNOWNED$'
expect_line '^  lab-wt2/lab/wt-owned +6G  newest=2026-10-01  plan=plan-c delete_after=2999-01-01$'
expect_line '^  lab-wt2/lab/wt-unowned +7G  newest=2026-10-01  UNOWNED$'
lab_table_rows="$(grep '^  ' <<<"${lab_table}")"
assert_not_contains "${lab_table_rows}" "small-dir"
assert_not_contains "${lab_table_rows}" "wt-small"
assert_not_contains "${lab_table_rows}" "logs"
assert_not_contains "${lab_table_rows}" "worktrees"
[[ "$(grep -c '^  ' <<<"${lab_table}")" -eq 7 ]] || { echo "FAIL: expected 7 lab rows: ${lab_table}" >&2; exit 1; }
lab_rows() {
  python3 -c '
import json, sys
for row in json.load(sys.stdin)["labData"]:
    print(row["checkout"], row["name"], row["sizeGb"], row["newest"], row["plan"], row["deleteAfter"], row["status"])
' | sort
}
expected_rows="$(printf '%s\n' 'main expired-lab 2 2026-10-01 old-plan 2000-01-01 expired' \
  'main lab/default 4 2026-10-01 plan-b 2999-01-01 owned' 'main owned-lab 5 2026-10-01 plan-a 2999-01-01 owned' \
  'main slow-dir None None None None unowned' 'main unowned-data 3 2026-10-01 None None unowned' \
  'lab-wt2 lab/wt-owned 6 2026-10-01 plan-c 2999-01-01 owned' \
  'lab-wt2 lab/wt-unowned 7 2026-10-01 None None unowned' | sort)"
[[ "$(lab_rows <<<"${lab_json}")" == "${expected_rows}" ]] \
  || { echo "FAIL: stopped --json labData: ${lab_json}" >&2; exit 1; }
: >"${FAKE_ASPIRE_STATE}"
[[ "$(lab_status --json | lab_rows)" == "${expected_rows}" ]] \
  || { echo "FAIL: running --json lacks the labData rows" >&2; exit 1; }
[[ "$(lab_status)" == *"health=Healthy"*"  unowned-data "* ]] || { echo "FAIL: running table lacks the lab section" >&2; exit 1; }
rm -f "${FAKE_ASPIRE_STATE}"
skipped_json="$(LAB_SKIP=1 lab_status --json || true)"
[[ "${skipped_json}" == *'"labData":null'* ]] || { echo "FAIL: skip variable did not skip: ${skipped_json}" >&2; exit 1; }
assert_not_contains "$(LAB_SKIP=1 lab_status || true)" "Lab data"
# Porcelain output quotes a worktree path holding a tab; the scan names that worktree on stderr, never hides it.
LAB_WT_TAB="${TEMP_ROOT}/lab"$'\t'"tab"
git -C "${LAB_MAIN}" worktree add -q --orphan -b lab-wt-tab "${LAB_WT_TAB}" 2>/dev/null
LAB_IN="${LAB_WT_TAB}" lab_dir lab/tab-lab 8
tab_stderr="$(lab_status --json 2>&1 >"${TEMP_ROOT}/tab-lab.json" || true)"
[[ "${tab_stderr}" == *"WARN: worktree path needs quoting, skipped: "*"lab"*"tab"* ]] \
  || { echo "FAIL: a tab-holding worktree path was skipped silently: ${tab_stderr}" >&2; exit 1; }
[[ "$(lab_rows <"${TEMP_ROOT}/tab-lab.json")" == "${expected_rows}" ]] \
  || { echo "FAIL: the tab-holding worktree changed the other lab rows" >&2; exit 1; }
git -C "${LAB_MAIN}" worktree remove --force "${LAB_WT_TAB}"

grep -Fq "trap 'exit 130' INT TERM" "${SCRIPT_DIR}/dev-start.sh"
grep -Fq "trap 'exit 130' INT TERM" "${SCRIPT_DIR}/aspire-readiness-smoke.sh"
grep -Fq "Startup session anchor identity changed; refusing to signal that session." "${SCRIPT_DIR}/dev-start.sh"
grep -Fq "chmod 700 \"\${private_dir}\"" "${SCRIPT_DIR}/dev-start.sh"
grep -Fq "rm -rf -- \"\${private_dir}\"" "${SCRIPT_DIR}/dev-start.sh"

# The AppHost belongs to the checkout the helper lives in, whatever git-selecting variables the caller inherited:
# `git -C` honours GIT_DIR/GIT_WORK_TREE, so a helper that asked git for the top level would hand dev-stop.sh
# ANOTHER checkout's AppHost.
FOREIGN="${TEMP_ROOT}/other-checkout"
mkdir -p "${FOREIGN}/scripts" "${FOREIGN}/XE-Local-AI-Engine.AppHost"
cp "${SCRIPT_DIR}/dev-aspire-common.sh" "${FOREIGN}/scripts/"
git -C "${FOREIGN}" init -q
# shellcheck disable=SC2016 # the body expands in the child shell
resolved="$(env -u XE_ASPIRE_APPHOST GIT_DIR="${PROJECT_ROOT}/.git" GIT_WORK_TREE="${PROJECT_ROOT}" bash -c \
  'source "$1/scripts/dev-aspire-common.sh"; printf "%s" "${DEV_APPHOST}"' _ "${FOREIGN}")"
expected="$(cd "${FOREIGN}" && pwd -P)/XE-Local-AI-Engine.AppHost/XE-Local-AI-Engine.AppHost.csproj"
[[ "${resolved}" == "${expected}" ]] || { echo "FAIL: DEV_APPHOST followed the inherited git variables: ${resolved}" >&2; exit 1; }

# `aspire ps` JSON that is valid but not a list of application objects is a FAILED query (4), never absence (3):
# dev-stop.sh exits 0 on 3 believing nothing runs, and confirms a teardown on 3 during cleanup.
shape_status() {
  local status=0
  bash -c 'shape="$2"; source "$1/dev-aspire-common.sh"; dev_aspire_ps_json() { printf "%s" "${shape}"; }; dev_matching_app_json >/dev/null' \
    _ "${SCRIPT_DIR}" "$1" || status=$?
  echo "${status}"
}
for shape in '{}' 'null' '"x"' '[1, "x"]' '[{}, 2]' 'not json'; do
  [[ "$(shape_status "${shape}")" -eq 4 ]] || { echo "FAIL: aspire ps answer ${shape} must be status 4, got $(shape_status "${shape}")" >&2; exit 1; }
done
[[ "$(shape_status '[]')" -eq 3 ]] || { echo "FAIL: an empty list must be status 3" >&2; exit 1; }
[[ "$(shape_status '[{"appHostPath":"/elsewhere/Other.csproj","appHostPid":7}]')" -eq 3 ]] \
  || { echo "FAIL: a list without this AppHost must be status 3" >&2; exit 1; }

echo "dev-aspire-helpers.test.sh: PASS"
