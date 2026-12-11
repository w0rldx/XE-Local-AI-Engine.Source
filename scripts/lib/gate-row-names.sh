# shellcheck shell=bash
# gate-row-names.sh — the field names of a gate-history row, sourced by scripts/run-backend-tests.sh, which writes one
# <short name>=p/f/s field per enrolled test project, and by scripts/squash-guard.sh, which reads those fields by name.
#
# A test project's short name: its file name without .csproj and a trailing .Tests, then the last dot-separated
# segment (XE-Local-AI-Engine.Client.Persistence.Tests: Persistence); the batched module XE-Local-AI-Engine.Tests is
# Tests. Two projects with one short name would write one field twice, and a project named like a fixed field
# (scope=, exit=) or a lane (lane=, architecture) would be read as that field, so both refuse such a solution.

# Every fixed field of a backend row, of a scripts/run-gate-lane.sh lane row, and every lane name either writes.
XE_GATE_ROW_RESERVED=(
  Tests Persistence Agent Cli Contracts scope wall reason skips unreported failed flakes ratchets lanes red lockwait
  unitsec exit lane lane-exit frontend openapi architecture release-contract-tests
)

# The one project allowed to carry a reserved short name; fails for any other name.
xe_gate_row_owner() {
  case "$1" in
    Tests)       echo XE-Local-AI-Engine.Tests ;;
    Persistence) echo XE-Local-AI-Engine.Client.Persistence.Tests ;;
    Agent)       echo XE-Local-AI-Engine.AI.Agent.Tests ;;
    Cli)         echo XE-Local-AI-Engine.Cli.Tests ;;
    *)           return 1 ;;
  esac
}

# The short name of a project path or name, either separator.
xe_gate_short_name() {
  local module="${1//\\//}"
  module="${module##*/}"; module="${module%.csproj}"
  [[ "$module" != XE-Local-AI-Engine.Tests ]] || { echo Tests; return 0; }
  module="${module%.Tests}"
  echo "${module##*.}"
}

# One line per project path among the arguments (the enrolled sequence, before anything is keyed by name) whose short
# name an earlier one already took or the row reserves for another project; fails when there is any.
xe_gate_row_name_conflicts() {
  local path module short rc=0
  local -A seen=()
  for path in "$@"; do
    path="${path//\\//}"
    module="${path##*/}"; module="${module%.csproj}"
    short="$(xe_gate_short_name "$path")"
    if [[ -n "${seen[$short]:-}" ]]; then
      echo "$path and ${seen[$short]} would both write $short="
      rc=1
    elif [[ " ${XE_GATE_ROW_RESERVED[*]} " == *" $short "* ]] && [[ "$(xe_gate_row_owner "$short")" != "$module" ]]; then
      echo "$path would write $short=, a name the gate-history row reserves"
      rc=1
    fi
    seen[$short]="$path"
  done
  return "$rc"
}
