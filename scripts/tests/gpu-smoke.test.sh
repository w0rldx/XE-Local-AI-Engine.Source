#!/usr/bin/env bash
#
# Behavioural tests for scripts/run-gpu-smoke-local.sh.
#
# The point of the GPU smoke is that it REFUSES to report a vacuous pass. A smoke script whose
# failure paths are untested is exactly the kind of thing that reports a green nobody earned, so
# this suite drives those paths directly — and needs no GPU, no models and no running node.
#
# Two layers:
#   1. The script is sourced with XE_GPU_SMOKE_LIB_ONLY=1, which defines its assertion functions
#      and runs nothing. Each assertion is then fed synthetic driver records and checked for the
#      right verdict. This is where the "never let nothing look green" rules are proven.
#   2. End-to-end runs with fakes on PATH (nvidia-smi, aspire) prove the preflight and
#      refuse-to-start gates really exit non-zero before anything is launched.

set -uo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd -P)"
PROJECT_ROOT="$(cd "${SCRIPT_DIR}/.." && pwd -P)"
SMOKE="${SCRIPT_DIR}/run-gpu-smoke-local.sh"
TEMP_ROOT="$(mktemp -d)"
trap 'rm -rf -- "${TEMP_ROOT}"' EXIT

FAILED=0
CHECKS=0

check() {
  local label="$1" expected="$2" actual="$3"
  CHECKS=$((CHECKS + 1))
  if [[ "${expected}" == "${actual}" ]]; then
    return 0
  fi
  echo "  FAIL: ${label}: expected '${expected}', got '${actual}'" >&2
  FAILED=$((FAILED + 1))
}

check_contains() {
  local label="$1" needle="$2" haystack="$3"
  CHECKS=$((CHECKS + 1))
  if [[ "${haystack}" == *"${needle}"* ]]; then
    return 0
  fi
  echo "  FAIL: ${label}: output did not contain '${needle}'" >&2
  echo "        got: ${haystack}" >&2
  FAILED=$((FAILED + 1))
}

# A tab-separated driver record block, written the way the driver emits it.
records() { printf '%b' "$*"; }

# Layer 1 — assertion functions, sourced without running anything.
# Deliberately NOT followed by the linter: run-gpu-smoke-local.sh ends in a top-level `exit`, and
# following it here makes shellcheck believe every line below is unreachable (it cannot evaluate
# the XE_GPU_SMOKE_LIB_ONLY guard that returns first). The script is linted as its own target.
# shellcheck source=/dev/null
XE_GPU_SMOKE_LIB_ONLY=1 source "${SMOKE}"

echo "== device audit =="

# The headline case: a GPU runtime that silently runs on the CPU must FAIL, and must surface the
# node's own reason/remediation rather than a bare "failed".
audit_fallback="$(records 'inferenceBackend\tcpu\ngpuExpected\ttrue\ncpuFallback\ttrue\ncpuFallbackReason\tno Vulkan ICD\ncpuFallbackRemediation\tbuild CUDA from source\n')"
out="$(assert_device_audit "${audit_fallback}" 2>&1)"; status=$?
check "cpuFallback=true fails" "1" "${status}"
check_contains "cpuFallback failure names CPU FALLBACK" "CPU FALLBACK" "${out}"
check_contains "cpuFallback failure surfaces the reason" "no Vulkan ICD" "${out}"
check_contains "cpuFallback failure surfaces the remediation" "build CUDA from source" "${out}"

audit_cpu="$(records 'inferenceBackend\tcpu\ngpuExpected\ttrue\ncpuFallback\tfalse\ncpuFallbackReason\t\ncpuFallbackRemediation\t\n')"
assert_device_audit "${audit_cpu}" >/dev/null 2>&1
check "inferenceBackend=cpu fails" "1" "$?"

# An indeterminate probe must never read as a pass — "unknown" is not "no GPU" and it is not "GPU".
audit_unknown="$(records 'inferenceBackend\tunknown\ngpuExpected\ttrue\ncpuFallback\tfalse\n')"
out="$(assert_device_audit "${audit_unknown}" 2>&1)"; status=$?
check "inferenceBackend=unknown fails" "1" "${status}"
check_contains "unknown probe is called out as not-a-pass" "not a pass" "${out}"

# An empty record block means the request failed; it must not fall through to a pass.
assert_device_audit "" >/dev/null 2>&1
check "empty audit records fail" "1" "$?"

audit_gpu_unexpected="$(records 'inferenceBackend\tcuda\ngpuExpected\tfalse\ncpuFallback\tfalse\n')"
assert_device_audit "${audit_gpu_unexpected}" >/dev/null 2>&1
check "gpuExpected=false fails" "1" "$?"

audit_ok="$(records 'inferenceBackend\tcuda\ngpuExpected\ttrue\ncpuFallback\tfalse\ngpuVendor\tnvidia\n')"
assert_device_audit "${audit_ok}" >/dev/null 2>&1
check "cuda + gpuExpected + no fallback passes" "0" "$?"

audit_vulkan_ok="$(records 'inferenceBackend\tvulkan\ngpuExpected\ttrue\ncpuFallback\tfalse\n')"
assert_device_audit "${audit_vulkan_ok}" >/dev/null 2>&1
check "a working vulkan backend passes" "0" "$?"

echo "== device audit deferral =="

# A fake driver that answers each `audit` call from a queue and counts the calls. The script's own
# functions call `drive` and read TOKEN, so defining both here exercises the real step-2 logic.
AUDIT_CALLS_FILE="${TEMP_ROOT}/audit-calls"
audit_unknown_rec='inferenceBackend\tunknown\ngpuExpected\ttrue\ncpuFallback\tfalse\n'
audit_cuda_rec='inferenceBackend\tcuda\ngpuExpected\ttrue\ncpuFallback\tfalse\n'
# shellcheck disable=SC2034 # read by the sourced script functions
TOKEN=t
# shellcheck disable=SC2329  # test double, called by the sourced script functions
drive() {
  local n
  n="$(cat "${AUDIT_CALLS_FILE}")"; n=$((n + 1)); printf '%s' "${n}" >"${AUDIT_CALLS_FILE}"
  if [[ "${n}" -eq 1 ]]; then records "${FIRST_AUDIT}"; else records "${SECOND_AUDIT}"; fi
}
# shellcheck disable=SC2034 # AUDIT_DEFERRED and the ledger arrays belong to the sourced script
run_audit_step() {
  FIRST_AUDIT="$1"; SECOND_AUDIT="$2"; printf '0' >"${AUDIT_CALLS_FILE}"
  LEDGER_EXPECTED=(); LEDGER_PASSED=(); LEDGER_SKIPPED=(); LEDGER_FAILED=(); FAILURES=(); AUDIT_DEFERRED=false
  ledger_expect "2-device-audit"
  device_audit_first_read
  device_audit_reread
}

out="$(run_audit_step "${audit_unknown_rec}" "${audit_cuda_rec}" 2>&1; ledger_finalize 2>&1; echo "finalize=$?")"
check_contains "unknown first read defers" "backend=unknown before the first spawn; step 2 re-reads after step 3" "${out}"
check_contains "re-read is logged" "audit re-read after the first spawn: backend=cuda cpuFallback=false" "${out}"
check_contains "unknown then cuda passes step 2" "PASS  2-device-audit" "${out}"
check_contains "unknown then cuda finalizes green" "finalize=0" "${out}"
CHECKS=$((CHECKS + 1))
[[ "${out}" != *"FAIL"* ]] || { echo "  FAIL: unknown then cuda must not fail: ${out}" >&2; FAILED=$((FAILED + 1)); }

run_audit_step "${audit_unknown_rec}" "${audit_unknown_rec}" >/dev/null 2>&1
check "unknown then unknown fails step 2" "2-device-audit" "${LEDGER_FAILED[*]:-}"
check "unknown then unknown records no pass" "0" "${#LEDGER_PASSED[@]}"
out="$(ledger_finalize 2>&1)"; status=$?
check "unknown then unknown cannot reach RESULT PASS" "1" "${status}"

run_audit_step "${audit_cuda_rec}" "${audit_unknown_rec}" >/dev/null 2>&1
check "cuda first read is never re-read" "1" "$(cat "${AUDIT_CALLS_FILE}")"
check "cuda first read passes step 2 once" "2-device-audit" "${LEDGER_PASSED[*]:-}"

echo "== runtime identity =="

# `installed` is nullable and null does NOT mean "no runtime" — a fresh node running the
# pinned-floor binary reports null while working perfectly. Failing here would be a false red.
runtime_absent="$(records 'installed\tfalse\n')"
assert_runtime_identity "${runtime_absent}" "cuda" >/dev/null 2>&1
check "absent install record does not fail" "0" "$?"

# A CPU-only variant on a GPU box is fatal...
runtime_cpu="$(records 'installed\ttrue\ntag\tb9692\nvariant\tcpu\n')"
out="$(assert_runtime_identity "${runtime_cpu}" "cpu" 2>&1)"; status=$?
check "cpu variant with cpu backend fails" "1" "${status}"
check_contains "cpu variant failure is actionable" "XE_LLAMACPP_SERVER_PATH" "${out}"

# ...unless an override is genuinely supplying a GPU binary, which the audit can see and the
# installed record cannot. This is the bring-your-own-runtime case.
assert_runtime_identity "${runtime_cpu}" "cuda" >/dev/null 2>&1
check "cpu variant + cuda backend does not fail" "0" "$?"

runtime_no_tag="$(records 'installed\ttrue\nvariant\tvulkan\n')"
assert_runtime_identity "${runtime_no_tag}" "cuda" >/dev/null 2>&1
check "install record without a tag fails" "1" "$?"

runtime_vulkan="$(records 'installed\ttrue\ntag\tb9692\nvariant\tvulkan\nisSourceBuild\tfalse\n')"
assert_runtime_identity "${runtime_vulkan}" "cuda" >/dev/null 2>&1
check "vulkan variant passes" "0" "$?"

echo "== chat =="

assert_chat_reply "$(records 'contentLength\t0\nerror\t\nevents\tassistant-completed:1\n')" >/dev/null 2>&1
check "empty content fails" "1" "$?"

out="$(assert_chat_reply "$(records 'contentLength\t0\nerror\t\nevents\t\n')" 2>&1)"
check_contains "empty completed turn is called out" "not a pass" "${out}"

assert_chat_reply "$(records 'contentLength\t12\nerror\tmodel exploded\nevents\t\n')" >/dev/null 2>&1
check "an errored turn fails even with content" "1" "$?"

assert_chat_reply "$(records 'contentLength\t\nerror\t\nevents\t\n')" >/dev/null 2>&1
check "missing contentLength fails" "1" "$?"

assert_chat_reply "$(records 'contentLength\t42\nerror\t\ncontent\thi\nevents\tassistant-completed:1\n')" >/dev/null 2>&1
check "non-empty content passes" "0" "$?"

echo "== gpu actually used =="

# THE load-bearing assertion. Both halves must be able to fail independently.
# Read by assert_gpu_was_used, which lives in the sourced script the linter is told not to follow.
# shellcheck disable=SC2034  # read by assert_gpu_was_used in the sourced script
MIN_UTIL_PERCENT=15
# shellcheck disable=SC2034  # read by assert_gpu_was_used in the sourced script
MIN_VRAM_RISE_MIB=150

out="$(assert_gpu_was_used 3 3400 3300 3310 2>&1)"; status=$?
check "low utilisation fails" "1" "${status}"
check_contains "low utilisation names the CPU-fallback signature" "silent-CPU-fallback signature" "${out}"

out="$(assert_gpu_was_used 90 3400 3300 3310 2>&1)"; status=$?
check "high utilisation but no VRAM rise fails" "1" "${status}"
check_contains "no VRAM rise is explained" "No model weights appear to be resident" "${out}"

assert_gpu_was_used 0 0 3300 0 >/dev/null 2>&1
check "all-zero samples fail (no samples collected)" "1" "$?"

# nvidia-smi can emit non-numeric fields such as "[N/A]" on a degraded driver. Bash arithmetic
# would treat those as VARIABLE NAMES and abort the whole run under `set -u`, killing the ledger
# instead of producing a verdict. They must coerce to 0 and fail the floors.
check "as_int passes integers through" "4552" "$(as_int 4552)"
check "as_int coerces junk to 0" "0" "$(as_int '[N/A]')"
check "as_int coerces empty to 0" "0" "$(as_int '')"

assert_gpu_was_used "[N/A]" "[N/A]" 3300 "[N/A]" >/dev/null 2>&1
check "non-numeric samples fail rather than aborting" "1" "$?"

assert_gpu_was_used "" "" 3300 "" >/dev/null 2>&1
check "empty samples fail rather than aborting" "1" "$?"

assert_gpu_was_used 72 4552 3353 4552 >/dev/null 2>&1
check "real GPU numbers pass" "0" "$?"

echo "== tool calling =="

# Asserting configuration would have passed while the feature was broken; only the turn's own
# tool-call events count.
out="$(assert_tool_call "$(records 'toolsRequested\t\ntoolsCompleted\t\n')" 2>&1)"; status=$?
check "no tool offered fails" "1" "${status}"
check_contains "no-tool failure mentions the restart gate" "restarts" "${out}"

assert_tool_call "$(records 'toolsRequested\tCalculate\ntoolsCompleted\t\n')" >/dev/null 2>&1
check "requested but never completed fails" "1" "$?"

assert_tool_call "$(records 'toolsRequested\tCalculate\ntoolsCompleted\tCalculate\n')" >/dev/null 2>&1
check "names alone are insufficient" "1" "$?"

calculation="$(records 'toolsRequested\tCalculate\ntoolsCompleted\tCalculate\ncalculationResults\t391\ncontentLength\t3\nerror\t\nevents\ttool-call-requested:1,tool-call-completed:1,assistant-completed:1\n')"
assert_tool_call "${calculation}" >/dev/null 2>&1
check "matched calculation and completed turn pass" "0" "$?"
for invalid in "${calculation/391/390}" "${calculation/391/}" "${calculation/Calculate/Other}" \
  "${calculation/assistant-completed/assistant-cancelled}" "${calculation/assistant-completed/assistant-interrupted}" \
  "${calculation},assistant-failed:1" "${calculation},approval-requested:1" "${calculation/contentLength$'\t'3/contentLength$'\t'0}"; do
  assert_tool_call "${invalid}" >/dev/null 2>&1
  check "invalid tool evidence fails" "1" "$?"
done

echo "== image =="

assert_image_result "$(records 'status\tSucceeded\npng\tfalse\nbytes\t0\nerror\t\n')" >/dev/null 2>&1
check "succeeded but no PNG bytes fails" "1" "$?"

assert_image_result "$(records 'status\tFailed\npng\tfalse\nbytes\t0\nerror\tsd-server died\n')" >/dev/null 2>&1
check "a failed job fails" "1" "$?"

assert_image_result "$(records 'status\tSucceeded\npng\ttrue\nbytes\t78102\nerror\t\n')" >/dev/null 2>&1
check "a real PNG passes" "0" "$?"

echo "== image edit =="

edit_ok='status\tSucceeded\npng\ttrue\nbytes\t91234\nerror\t\neditMode\timg2img\nsourceImageId\tup-1\nsubmitMs\t12\nsha256\taaa111\n'
assert_image_edit_result "$(records "${edit_ok}")" "img2img" "up-1" "ccc333" >/dev/null 2>&1
check "a succeeded img2img edit that differs from its control passes" "0" "$?"

# A provider that drops the source pixels runs plain text-to-image under the edit's job metadata.
out="$(assert_image_edit_result "$(records "${edit_ok}")" "img2img" "up-1" "aaa111" 2>&1)"; status=$?
check "an edit byte-identical to its text-to-image control fails" "1" "${status}"
check_contains "identical hashes say the source was not used" "the source image was not used" "${out}"

out="$(assert_image_edit_result "$(records "${edit_ok}")" "img2img" "up-1" "" 2>&1)"; status=$?
check "an edit with no control hash fails" "1" "${status}"
check_contains "missing control hash is called out" "not proven" "${out}"

out="$(assert_image_edit_result "$(records 'status\tSucceeded\npng\ttrue\nbytes\t91234\nerror\t\neditMode\timg2img\nsourceImageId\tup-1\n')" "img2img" "up-1" "ccc333" 2>&1)"; status=$?
check "an edit with no hash of its own fails" "1" "${status}"
check_contains "missing edit hash is called out" "not proven" "${out}"

out="$(assert_image_edit_result "$(records 'status\tFailed\npng\tfalse\nbytes\t0\nerror\tsd-server died\neditMode\timg2img\nsourceImageId\tup-1\n')" "img2img" "up-1" 2>&1)"; status=$?
check "a failed edit job fails" "1" "${status}"
check_contains "a failed edit names the step" "7-image-edit" "${out}"

assert_image_edit_result "$(records 'status\tFailed\npng\tfalse\nbytes\t0\nerror\t\neditMode\timg2img\nsourceImageId\tup-1\n')" "img2img" "up-1" >/dev/null 2>&1
check "a non-succeeded status without an error text still fails" "1" "$?"

out="$(assert_image_edit_result "$(records 'status\tSucceeded\npng\ttrue\nbytes\t91234\nerror\t\neditMode\timg2img\nsourceImageId\tother\n')" "img2img" "up-1" 2>&1)"; status=$?
check "an edit on the wrong source id fails" "1" "${status}"
check_contains "wrong source names the uploaded id" "up-1" "${out}"

assert_image_edit_result "$(records 'status\tSucceeded\npng\tfalse\nbytes\t512\nerror\t\neditMode\timg2img\nsourceImageId\tup-1\n')" "img2img" "up-1" >/dev/null 2>&1
check "an edit whose bytes are not a PNG fails" "1" "$?"

# A node that dropped the edit fields would run plain text-to-image and pass everything else.
assert_image_edit_result "$(records 'status\tSucceeded\npng\ttrue\nbytes\t91234\nerror\t\neditMode\t\nsourceImageId\t\n')" "img2img" "up-1" >/dev/null 2>&1
check "an edit with no editMode on the job fails" "1" "$?"

# Two-source oracle: a dropped init image can still differ from the text-to-image control, so the
# load-bearing check is that two different sources give different bytes.
assert_edit_depends_on_source "img2img" "aaa111" "bbb222" >/dev/null 2>&1
check "edits from two different sources that differ pass" "0" "$?"

out="$(assert_edit_depends_on_source "img2img" "aaa111" "aaa111" 2>&1)"; status=$?
check "edits byte-identical across two sources fail" "1" "${status}"
check_contains "identical across sources says the source was not used" "does not depend on the source image" "${out}"

out="$(assert_edit_depends_on_source "reference" "aaa111" "" 2>&1)"; status=$?
check "a missing second-source hash fails" "1" "${status}"
check_contains "missing second-source hash is called out" "not proven" "${out}"

assert_edit_depends_on_source "img2img" "" "" >/dev/null 2>&1
check "no hashes at all fail" "1" "$?"

neg_ref='negative\trefused\nhttpStatus\t400\nmessage\t{"errors":[{"reason":"The selected model does not support this edit mode."}]}\n'
assert_image_edit_negative "$(records "${neg_ref}")" "does not support this edit mode" "reference" >/dev/null 2>&1
check "a 400 with the fixed message is a negative-control pass" "0" "$?"

out="$(assert_image_edit_negative "" "does not support this edit mode" "reference" 2>&1)"; status=$?
check "a missing negative control fails" "1" "${status}"
check_contains "missing negative control is called out" "not a pass" "${out}"

assert_image_edit_negative "$(records 'negative\taccepted\nhttpStatus\t201\nmessage\t{}\n')" "does not support this edit mode" "reference" >/dev/null 2>&1
check "an accepted unsupported mode fails" "1" "$?"

assert_image_edit_negative "$(records 'negative\terror\nhttpStatus\t\nmessage\tHTTP 500\n')" "The edit mode must be" "bogus" >/dev/null 2>&1
check "a 5xx negative control fails" "1" "$?"

assert_image_edit_negative "$(records 'negative\trefused\nhttpStatus\t400\nmessage\t{"errors":[{"reason":"Prompt is required."}]}\n')" "The edit mode must be" "bogus" >/dev/null 2>&1
check "a 400 for an unrelated reason fails" "1" "$?"

modes_records="$(records 'imageModel\tsd-1.5\nimageModelEditModes\tsd-1.5|img2img\nimageModelEditModes\tqwen-image|img2img,reference\n')"
check "edit modes are read per model" "img2img,reference" "$(image_model_edit_modes "${modes_records}" "qwen-image")"
image_model_edit_modes "${modes_records}" "absent" >/dev/null 2>&1
check "an unknown model has no edit modes" "1" "$?"

echo "== eject =="

# Read by assert_vram_released in the sourced script.
# shellcheck disable=SC2034  # read by assert_vram_released in the sourced script
EJECT_TOLERANCE_MIB=600
out="$(assert_vram_released 3300 9000 2>&1)"; status=$?
check "VRAM still held after eject fails" "1" "${status}"
check_contains "held VRAM names the orphan signature" "orphaned-llama-server signature" "${out}"
check_contains "held VRAM names a late companion" "late companion" "${out}"

assert_vram_released 3353 3385 >/dev/null 2>&1
check "VRAM returned to baseline passes" "0" "$?"

# Step 7 compares an UPPER bound, so coercing an unreadable value to 0 would read as "all VRAM
# was released" and PASS while a process still held the device. It must fail instead — the
# opposite of step 4, where coercing to 0 fails safe. An earlier version of this test asserted a
# PASS here and locked that fail-open in.
assert_vram_released 3353 "[N/A]" >/dev/null 2>&1
check "non-numeric post-eject reading FAILS (upper bound must not fail open)" "1" "$?"

assert_vram_released 3353 "" >/dev/null 2>&1
check "empty post-eject reading fails" "1" "$?"

# A reading BELOW baseline is legitimate — another process can free memory during the run (a live
# run measured -482 MiB) — so it must still pass. That is exactly why a phantom 0 cannot be
# detected from the value alone, and why the real guard is gpu_vram_now's EXIT STATUS, tested
# below, rather than a range check here.
assert_vram_released 3353 2900 >/dev/null 2>&1
check "a legitimate below-baseline reading still passes" "0" "$?"

# gpu_vram_now must distinguish "nvidia-smi failed" from "0 MiB used". Returning 0 with a success
# status is the fail-open that let a broken read certify VRAM as released.
# These test doubles replace the sourced gpu_sample_once; gpu_vram_now calls them indirectly.
# shellcheck disable=SC2329  # test double, called indirectly by gpu_vram_now
gpu_sample_once() { return 1; }
gpu_vram_now >/dev/null 2>&1
check "gpu_vram_now fails when nvidia-smi produces nothing" "1" "$?"
# shellcheck disable=SC2329  # test double, called indirectly by gpu_vram_now
gpu_sample_once() { printf '%s\n' "7, [N/A]"; }
gpu_vram_now >/dev/null 2>&1
check "gpu_vram_now fails on a non-numeric memory field" "1" "$?"
# shellcheck disable=SC2329  # test double, called indirectly by gpu_vram_now
gpu_sample_once() { printf '%s\n' "7, 4552"; }
check "gpu_vram_now returns the reading when valid" "4552" "$(gpu_vram_now)"
gpu_vram_now >/dev/null 2>&1
check "gpu_vram_now succeeds when valid" "0" "$?"

echo "== eject re-poll =="

# A fake node for eject_until_settled. Like the real supervisor, it lists a process only once it is
# ready: a loading one holds device memory unlisted until its registration poll. State lives in
# files because the code under test runs in a command substitution.
NODE="${TEMP_ROOT}/fake-node"
mkdir -p "${NODE}"
fake_node() {
  local listed="$1"
  : >"${NODE}/ejects"
  printf '0' >"${NODE}/polls"
  rm -f "${NODE}/loading"
  : >"${NODE}/listed"
  [[ -z "${listed}" ]] || printf '%s\n' "${listed}" >"${NODE}/listed"
  LOADING_ENTRY=""; LOADING_AT=0; STUCK=""; LISTING_FAILS="false"; VRAM_FAILS="false"; ORPHAN_MIB=0
  EJECT_OUTCOME_DOUBLE="ejected"
}
fake_node_loading() {
  LOADING_ENTRY="$1"; LOADING_AT="$2"
  : >"${NODE}/loading"
}
# shellcheck disable=SC2329  # test double, called by the sourced script functions
drive() {
  local command="$1" polls entry
  if [[ "${command}" == "running" ]]; then
    polls="$(cat "${NODE}/polls")"; polls=$((polls + 1)); printf '%s' "${polls}" >"${NODE}/polls"
    [[ "${LISTING_FAILS}" != "true" ]] || return 1
    if [[ -e "${NODE}/loading" && "${polls}" -ge "${LOADING_AT}" ]]; then
      printf '%s\n' "${LOADING_ENTRY}" >>"${NODE}/listed"
      rm -f "${NODE}/loading"
    fi
    printf 'count\t%s\n' "$(wc -l <"${NODE}/listed")"
    while IFS= read -r entry; do printf 'running\t%s\n' "${entry}"; done <"${NODE}/listed"
    return 0
  fi
  entry="$5|$7"
  printf '%s\n' "${entry}" >>"${NODE}/ejects"
  if [[ "${entry}" != "${STUCK}" ]]; then
    grep -vxF -- "${entry}" "${NODE}/listed" >"${NODE}/listed.next"
    mv "${NODE}/listed.next" "${NODE}/listed"
  fi
  printf 'modelName\t%s\noutcome\t%s\n' "$5" "${EJECT_OUTCOME_DOUBLE}"
}
# shellcheck disable=SC2329  # test double, called by the sourced script functions
gpu_vram_now() {
  [[ "${VRAM_FAILS}" != "true" ]] || return 1
  local residents; residents="$(wc -l <"${NODE}/listed")"
  [[ ! -e "${NODE}/loading" ]] || residents=$((residents + 1))
  printf '%s\n' "$((1000 + residents * 805 + ORPHAN_MIB))"
}
# shellcheck disable=SC2329  # test double, the bounded poll needs no real wait here
sleep() { :; }
settle() { eject_until_settled "chat-model" 1000 2>&1; }

# The original defect: the embedder is loading, so the first listing is EMPTY while it holds VRAM.
# Stopping on that empty listing would leave it resident and fail the VRAM check by ~805 MiB.
fake_node ""
fake_node_loading "embed-model|embedding" 3
out="$(settle)"; status=$?
check "an embedder that registers late is ejected and the step passes" "0" "${status}"
check_contains "the late embedder was ejected" "embed-model|embedding" "$(cat "${NODE}/ejects")"
check "an empty listing with VRAM still held does not end the polling" "4" "$(cat "${NODE}/polls")"

# The warm starts the reranker first and the embedder after it, so ejecting one uncovers the next.
fake_node "rerank-model|reranker"
fake_node_loading "embed-model|embedding" 2
out="$(settle)"; status=$?
check "companions that appear one after the other are all ejected" "0" "${status}"
check "both companions were ejected, once each" "rerank-model|reranker embed-model|embedding" "$(paste -sd ' ' - <"${NODE}/ejects")"

fake_node "embed-model|embedding"
STUCK="embed-model|embedding"
out="$(settle)"; status=$?
check "a process that never leaves fails" "1" "${status}"
check_contains "the stuck process is named" "embed-model|embedding" "${out}"
check_contains "the stuck process failure mentions a late companion" "late companion" "${out}"
check "the polling stops at its bound" "${EJECT_SETTLE_POLLS}" "$(cat "${NODE}/polls")"

fake_node "chat-model|chat"
STUCK="chat-model|chat"
out="$(settle)"; status=$?
check "the chat model still listed fails" "1" "${status}"
check_contains "the chat model failure names it" "the chat model chat-model is still listed" "${out}"

# A model whose name only STARTS with the chat model's is another process, not the chat model.
fake_node "chat-model-2|embedding"
STUCK="chat-model-2|embedding"
out="$(settle)"; status=$?
check "a similarly named process still fails" "1" "${status}"
check_contains "a similarly named process is not called the chat model" "late companion" "${out}"

# A failed listing must never read as an empty one: VRAM is at baseline here, so it would pass.
fake_node ""
LISTING_FAILS="true"
out="$(settle)"; status=$?
check "an unreadable listing fails" "1" "${status}"
check_contains "the unreadable listing is called out" "could not be read" "${out}"

fake_node ""
ORPHAN_MIB=805
out="$(settle)"; status=$?
check "an empty listing with VRAM held to the bound fails" "1" "${status}"
check_contains "the held VRAM failure names the orphan signature" "orphaned-llama-server signature" "${out}"

fake_node ""
VRAM_FAILS="true"
out="$(settle)"; status=$?
check "an unreadable VRAM sample fails" "1" "${status}"
check_contains "the unreadable sample is called out" "no usable VRAM reading" "${out}"

fake_node "chat-model|chat"
out="$(settle)"; status=$?
check "a chat model that ejects cleanly passes" "0" "${status}"
check_contains "the release is judged against the baseline" "baselineVram=1000MiB" "${out}"

# Each outcome is still checked: a refused eject must not count as one that took effect.
fake_node ""
EJECT_OUTCOME_DOUBLE="timed_out_still_busy"
out="$(EJECTED_ANY="false"; eject_listed "$(records 'count\t1\nrunning\tchat-model|chat\n')" 2>&1; echo "ejectedAny=${EJECTED_ANY}")"
check_contains "a refused eject warns" "the process was left running" "${out}"
check_contains "a refused eject does not count" "ejectedAny=false" "${out}"
EJECT_OUTCOME_DOUBLE="ejected"
out="$(EJECTED_ANY="false"; eject_listed "$(records 'count\t1\nrunning\tchat-model|chat\n')" 2>&1; echo "ejectedAny=${EJECTED_ANY}")"
check_contains "a completed eject counts" "ejectedAny=true" "${out}"
unset -f sleep

echo "== model selection =="

# Picking a cloud model would produce a green chat step that never touched the GPU, so only
# kind=Chat rows are eligible and an empty list must fail rather than silently pick nothing.
pick_chat_model "$(records 'count\t0\n')" "" >/dev/null 2>&1
check "no models fails model selection" "1" "$?"

embedding_only="$(records 'model\trt:llamacpp/nomic-embed|Embedding|false|engine|100|llamacpp\nmodel\trt:llamacpp/draft-model|Draft|false|engine|100|llamacpp\n')"
pick_chat_model "${embedding_only}" "" >/dev/null 2>&1
check "embedding/draft-only list fails model selection" "1" "$?"

mixed="$(records 'model\trt:llamacpp/nomic-embed|Embedding|false|engine|100|llamacpp\nmodel\trt:llamacpp/qwen-chat|Chat|true|engine|400|llamacpp\n')"
check "picks the chat model by its routing id" "rt:llamacpp/qwen-chat" "$(pick_chat_model "${mixed}" "")"
# The node refuses a bare GGUF name as stale, so a forced artifact key is sent as its llama.cpp routing id.
check "an explicit --model wins as its routing id" "rt:llamacpp/org/Forced-GGUF:Q4_K_M" \
  "$(pick_chat_model "${mixed}" "org/Forced-GGUF:Q4_K_M")"
check "an explicit --model routing id is sent as given" "rt:llamacpp/forced-model" \
  "$(pick_chat_model "${mixed}" "rt:llamacpp/forced-model")"

model_is_tool_capable "${mixed}" "rt:llamacpp/qwen-chat"
check "tool-capable model detected" "0" "$?"
model_is_tool_capable "${mixed}" "rt:llamacpp/nomic-embed"
check "non-tool-capable model detected" "1" "$?"

# "smallest" must mean smallest by sizeBytes, not "whatever the API listed first" — otherwise the
# smoke's runtime depends on API ordering, and a 27B gets picked where a 0.5B would do.
by_size="$(records 'model\tbig-27b|Chat|true|engine|17000000000|llamacpp\nmodel\tsmall-05b|Chat|true|engine|400000000|llamacpp\nmodel\tmid-9b|Chat|true|engine|6500000000|llamacpp\n')"
check "picks the smallest by size, not the first listed" "small-05b" "$(pick_chat_model "${by_size}" "")"

# A missing/zero size must not win the comparison and become "smallest" by accident.
zero_size="$(records 'model\tunknown-size|Chat|true|engine|0|llamacpp\nmodel\tknown-small|Chat|true|engine|400|llamacpp\n')"
check "a zero size does not masquerade as smallest" "known-small" "$(pick_chat_model "${zero_size}" "")"

# /models merges providers into ONE list. Picking a cloud model would run the chat turn on a runtime
# steps 1-2 never audited, and steps 3-4 could still pass — certifying "the GPU did the work" without
# touching the llama.cpp runtime under test.
cloud_first="$(records 'model\tgpt-5-codex|Chat|true|CodexOAuth|100|\nmodel\tqwen-chat|Chat|true|engine|400|llamacpp\n')"
check "skips a smaller cloud model listed first" "qwen-chat" "$(pick_chat_model "${cloud_first}" "")"

# Every engine runtime shares provider "engine": a smaller vLLM model must not stand in for llama.cpp.
vllm_first="$(records 'model\trt:vllm/org/Tiny|Chat|true|engine|100|vllm\nmodel\trt:llamacpp/qwen-chat|Chat|true|engine|400|llamacpp\n')"
check "skips a smaller model of another engine runtime" "rt:llamacpp/qwen-chat" "$(pick_chat_model "${vllm_first}" "")"

# The provider name the node used before routing ids is no longer a local provider.
legacy_provider="$(records 'model\tqwen-chat|Chat|true|llamacpp|400|\n')"
pick_chat_model "${legacy_provider}" "" >/dev/null 2>&1
check "a row with the retired llamacpp provider is not selected" "1" "$?"

cloud_only="$(records 'model\tgpt-5-codex|Chat|true|CodexOAuth|100|\nmodel\tfoundry-model|Chat|true|AzureFoundry|100|\n')"
pick_chat_model "${cloud_only}" "" >/dev/null 2>&1
check "a cloud-only list fails model selection" "1" "$?"

no_provider="$(records 'model\tmystery|Chat|true||100|\n')"
pick_chat_model "${no_provider}" "" >/dev/null 2>&1
check "a row with no provider is not selected" "1" "$?"

# The driver's own `models` records, from a listing shaped like GET models, feed the same picker.
driver_records="$(python3 -c '
import importlib.util, sys, types
spec = importlib.util.spec_from_file_location("gpu_smoke_driver", sys.argv[1])
driver = importlib.util.module_from_spec(spec)
spec.loader.exec_module(driver)
listing = {"items": [
    {"modelName": "rt:vllm/org/Tiny", "kind": "Chat", "provider": "engine", "runtimeId": "vllm", "sizeBytes": 1},
    {"modelName": "rt:llamacpp/org/Small-GGUF:Q4_K_M", "kind": "Chat", "provider": "engine",
     "runtimeId": "llamacpp", "artifactKey": "org/Small-GGUF:Q4_K_M", "sizeBytes": 2},
]}
driver.NodeClient.get_json = lambda self, path: listing
driver.command_models(types.SimpleNamespace(base_url="http://127.0.0.1:1", token="t", timeout=1.0))
' "${SCRIPT_DIR}/gpu-smoke-driver.py" 2>&1)"
check "the driver's records pick the llama.cpp routing id" "rt:llamacpp/org/Small-GGUF:Q4_K_M" \
  "$(pick_chat_model "${driver_records}" "")"

echo "== sample-file peak extraction =="

printf '5, 3300\n72, 4552\n11, 3400\n' >"${TEMP_ROOT}/samples"
check "peaks are the maxima, with sample counts" "72 4552 3 3" "$(gpu_sampler_peaks "${TEMP_ROOT}/samples")"
: >"${TEMP_ROOT}/empty-samples"
# An empty sample file must yield zeros, which then FAIL the step-4 floors. A sampler that
# collected nothing must never be mistaken for a GPU that did nothing wrong.
check "an empty sample file yields zeros" "0 0 0 0" "$(gpu_sampler_peaks "${TEMP_ROOT}/empty-samples")"
check "a missing sample file yields zeros" "0 0 0 0" "$(gpu_sampler_peaks "${TEMP_ROOT}/does-not-exist")"

# nvidia-smi can report ONE field as "[N/A]" while the other is good. Gating the memory field on
# the utilisation field being numeric threw away valid VRAM samples and printed peakVram=0 for a
# GPU holding gigabytes. The fields must be filtered independently.
printf '[N/A], 4552\n[N/A], 4560\n' >"${TEMP_ROOT}/na-util"
check "an [N/A] utilisation row keeps the VRAM sample" "0 4560 0 2" "$(gpu_sampler_peaks "${TEMP_ROOT}/na-util")"
printf '72, [N/A]\n65, [N/A]\n' >"${TEMP_ROOT}/na-vram"
check "an [N/A] memory row keeps the utilisation sample" "72 0 2 0" "$(gpu_sampler_peaks "${TEMP_ROOT}/na-vram")"

# "unmeasurable" and "zero" are different diagnoses and must not share a message — but BOTH fail,
# because an absence of evidence is never a pass.
out="$(assert_gpu_was_used 0 4552 3300 4552 0 2>&1)"; status=$?
check "unmeasurable utilisation fails" "1" "${status}"
check_contains "unmeasurable utilisation says so" "UNMEASURABLE" "${out}"
check_contains "unmeasurable utilisation is not called idle" "absence of evidence" "${out}"

out="$(assert_gpu_was_used 0 4552 3300 4552 5 2>&1)"; status=$?
check "measured-zero utilisation fails" "1" "${status}"
check_contains "measured zero keeps the CPU-fallback diagnosis" "silent-CPU-fallback signature" "${out}"

echo "== ledger (the anti-vacuous-pass gate) =="

# All five arrays are the sourced ledger's own state.
# shellcheck disable=SC2034  # the arrays are the sourced ledger's state
ledger_reset() { LEDGER_EXPECTED=(); LEDGER_PASSED=(); LEDGER_SKIPPED=(); LEDGER_FAILED=(); FAILURES=(); }

# Nothing ran at all — the vacuous run. This is the single most important case here.
ledger_reset
out="$(ledger_finalize 2>&1)"; status=$?
check "an empty ledger fails" "1" "${status}"
check_contains "empty ledger says nothing ran" "nothing ran" "${out}"

# A step that was expected but recorded no verdict must fail, not be quietly dropped.
ledger_reset
ledger_expect "a"; ledger_expect "b"; ledger_pass "a" >/dev/null
out="$(ledger_finalize 2>&1)"; status=$?
check "a step with no verdict fails the run" "1" "${status}"
check_contains "no-verdict step is reported as such" "NO VERDICT b" "${out}"

# A step that ran and FAILED must be reported as FAILED, not as "no verdict" — they mean
# different things to whoever reads the summary.
ledger_reset
ledger_expect "a"; step_fail "a" "boom" >/dev/null 2>&1
out="$(ledger_finalize 2>&1)"; status=$?
check "a failed step fails the run" "1" "${status}"
check_contains "failed step is labelled FAILED" "FAILED     a" "${out}"
check_contains "failed step keeps its message" "a: boom" "${out}"

# Skipping an expected step is not a pass.
ledger_reset
ledger_expect "a"; ledger_skip "a"
out="$(ledger_finalize 2>&1)"; status=$?
check "skipping an expected step fails" "1" "${status}"
check_contains "skip is called out as not a pass" "NOT a pass" "${out}"

# The only green path: every expected step passed.
ledger_reset
ledger_expect "a"; ledger_expect "b"; ledger_pass "a" >/dev/null; ledger_pass "b" >/dev/null
ledger_finalize >/dev/null 2>&1
check "all expected steps passed => pass" "0" "$?"

# A step skipped by flags (never expected) must not fail the run.
ledger_reset
ledger_expect "a"; ledger_pass "a" >/dev/null; ledger_skip "6-image"
ledger_finalize >/dev/null 2>&1
check "an unexpected-but-skipped step does not fail" "0" "$?"

# ...but an opt-IN step nobody asked for and a normally-REQUIRED step the operator switched off
# are different things, and the summary must not describe them identically. Tool calling silently
# not being verified is precisely the state this smoke exists to make visible.
ledger_reset
ledger_expect "a"; ledger_pass "a" >/dev/null; ledger_skip "6-image"
out="$(ledger_finalize 2>&1)"
check_contains "an un-requested opt-in step reads as routine" "opt-in; not requested" "${out}"

# Without --images the edit step is skipped as opt-in, labelled by name, and never counted.
ledger_reset
ledger_expect "a"; ledger_pass "a" >/dev/null; ledger_skip "6-image"; ledger_skip "7-image-edit"
out="$(ledger_finalize 2>&1)"; status=$?
check "an un-requested image edit does not fail the run" "0" "${status}"
check_contains "the image-edit skip is labelled opt-in" "7-image-edit  (opt-in; not requested)" "${out}"

# With --images, an image-edit step whose negative control never ran must not end green.
ledger_reset
ledger_expect "7-image-edit"
assert_image_edit_negative "" "does not support this edit mode" "reference" >/dev/null 2>&1
out="$(ledger_finalize 2>&1)"; status=$?
check "an image edit without a negative-control verdict fails the run" "1" "${status}"
check_contains "the missing control is reported FAILED" "FAILED     7-image-edit" "${out}"

ledger_reset
ledger_expect "a"; ledger_pass "a" >/dev/null; ledger_skip "5-tool-calling"
out="$(ledger_finalize 2>&1)"
check_contains "--no-tools says the feature was NOT verified" "NOT verified" "${out}"
check_contains "--no-tools names the flag that caused it" "--no-tools" "${out}"

# The smoke owns one build lock for the whole run. It builds the AppHost itself and starts it with --no-build, which
# skips only the AppHost build: Aspire still builds the Client into its bin/Debug while the app starts. So the
# assembly snapshot follows a healthy app, and an empty one fails the run instead of silently guarding nothing.
echo "== build/guard/start source contract =="
smoke_source="$(cat "${SMOKE}")"
# These are literal source fragments; expansion would defeat the contract check.
# shellcheck disable=SC2016  # literal source fragment, must not expand
check_contains "the exact configured AppHost is selected" \
  'ASPIRE_APPHOST="${XE_ASPIRE_APPHOST:-${GPU_SMOKE_PROJECT_ROOT}/XE-Local-AI-Engine.AppHost/XE-Local-AI-Engine.AppHost.csproj}"' \
  "${smoke_source}"
# shellcheck disable=SC2016  # literal source fragment, must not expand
check_contains "the exact AppHost is built in Debug" \
  'dotnet build "${ASPIRE_APPHOST}" --configuration Debug' "${smoke_source}"
# shellcheck disable=SC2016  # literal source fragment, must not expand
check_contains "dev-start does not rebuild the AppHost" \
  '"${GPU_SMOKE_SCRIPT_DIR}/dev-start.sh" --no-build' "${smoke_source}"
# shellcheck disable=SC2016  # literal source fragment, must not expand
check_contains "the guard snapshot is the Client's Debug output" \
  'snapshot "${guard_snapshot}" --root "${CLIENT_DEBUG_ROOT}"' "${smoke_source}"
check_contains "an empty snapshot fails the run" "grep -qv '^#' \"\${guard_snapshot}\" || {" "${smoke_source}"
# shellcheck disable=SC2016  # literal source fragment, must not expand
check "the snapshot is never skipped for a missing output tree" "0" \
  "$(grep -cF '&& -d "${CLIENT_DEBUG_ROOT}"' "${SMOKE}")"

# shellcheck disable=SC2016  # literal source fragment, must not expand
build_match="$(grep -nF 'dotnet build "${ASPIRE_APPHOST}" --configuration Debug' "${SMOKE}")"
start_match="$(grep -nF 'dev-start.sh" --no-build' "${SMOKE}")"
ready_match="$(grep -nF 's" aspire wait app' "${SMOKE}")"
snapshot_match="$(grep -nF 'assembly-guard.sh" snapshot' "${SMOKE}")"
build_line="${build_match%%:*}"
start_line="${start_match%%:*}"
ready_line="${ready_match%%:*}"
snapshot_line="${snapshot_match%%:*}"
CHECKS=$((CHECKS + 1))
if [[ ! "${build_line}" =~ ^[0-9]+$ || ! "${start_line}" =~ ^[0-9]+$ || ! "${ready_line}" =~ ^[0-9]+$ \
  || ! "${snapshot_line}" =~ ^[0-9]+$ || "${build_line}" -ge "${start_line}" || "${start_line}" -ge "${ready_line}" \
  || "${ready_line}" -ge "${snapshot_line}" ]]; then
  echo "  FAIL: expected AppHost build -> dev-start --no-build -> aspire wait app -> assembly snapshot; got lines ${build_line}, ${start_line}, ${ready_line}, ${snapshot_line}" >&2
  FAILED=$((FAILED + 1))
fi

# Layer 2 — end-to-end preflight gates, with fakes on PATH.
echo "== preflight gates (end to end) =="

mkdir -p "${TEMP_ROOT}/bin"

# Runs that get past GPU/instance preflight must never invoke the real SDK from this unit suite.
cat >"${TEMP_ROOT}/bin/dotnet" <<'FAKE_DOTNET'
#!/usr/bin/env bash
if [[ "${1:-}" == "--version" ]]; then
  printf '10.0.100-test\n'
fi
exit 0
FAKE_DOTNET
chmod 700 "${TEMP_ROOT}/bin/dotnet"

# A box with no GPU: the central assertion is unmeasurable, so the run must refuse (exit 2)
# rather than "pass" by never testing anything.
cat >"${TEMP_ROOT}/bin/nvidia-smi" <<'FAKE_NO_GPU'
#!/usr/bin/env bash
exit 1
FAKE_NO_GPU
chmod 700 "${TEMP_ROOT}/bin/nvidia-smi"

# The preflight tool-loop also requires `aspire` on PATH before it reaches the no-GPU check.
# A CI runner has no `aspire` global tool installed, so without this stub the run would fail on
# "aspire is not on PATH" (also exit 2) and never print the no-GPU message under test. The later
# gates overwrite this with behavior-specific fakes.
cat >"${TEMP_ROOT}/bin/aspire" <<'FAKE_ASPIRE_STUB'
#!/usr/bin/env bash
exit 0
FAKE_ASPIRE_STUB
chmod 700 "${TEMP_ROOT}/bin/aspire"

out="$(PATH="${TEMP_ROOT}/bin:${PATH}" NO_BUILD_LOCK=1 "${SMOKE}" 2>&1)"; status=$?
check "no GPU => exit 2" "2" "${status}"
check_contains "no-GPU message explains why a pass would be meaningless" "nothing to prove" "${out}"

# From here on the GPU exists, so the instance-state gates are what is under test.
cat >"${TEMP_ROOT}/bin/nvidia-smi" <<'FAKE_GPU'
#!/usr/bin/env bash
for arg in "$@"; do
  case "${arg}" in
    --query-gpu=name) printf 'FakeGPU 9000\n'; exit 0 ;;
  esac
done
printf '7, 3300\n'
FAKE_GPU
chmod 700 "${TEMP_ROOT}/bin/nvidia-smi"

# `aspire ps` reporting THIS worktree's apphost as running => dev-status exits 0 => the smoke
# must refuse to reuse or stop it (exit 3), because the VRAM baseline would be meaningless.
APPHOST="${PROJECT_ROOT}/XE-Local-AI-Engine.AppHost/XE-Local-AI-Engine.AppHost.csproj"
cat >"${TEMP_ROOT}/bin/aspire" <<FAKE_ASPIRE_RUNNING
#!/usr/bin/env bash
if [[ "\$1" == "ps" ]]; then
  printf '[{"appHostPath":"%s","appHostPid":424242,"status":"running","dashboardUrl":"https://localhost:1/login?t=x"}]\n' "${APPHOST}"
  exit 0
fi
if [[ "\$1" == "describe" ]]; then
  printf '{"resources":[{"displayName":"app","resourceType":"Project","state":"Running","healthStatus":"Healthy","urls":[]}]}\n'
  exit 0
fi
exit 0
FAKE_ASPIRE_RUNNING
chmod 700 "${TEMP_ROOT}/bin/aspire"

out="$(PATH="${TEMP_ROOT}/bin:${PATH}" NO_BUILD_LOCK=1 XE_ASPIRE_APPHOST="${APPHOST}" "${SMOKE}" 2>&1)"; status=$?
check "an already-running instance => exit 3" "3" "${status}"
check_contains "refusal explains the baseline requirement" "clean box" "${out}"

# `aspire ps` emitting garbage => dev-status cannot tell (exit 4) => the smoke must refuse to
# start rather than guess. Ambiguity must never resolve to green.
cat >"${TEMP_ROOT}/bin/aspire" <<'FAKE_ASPIRE_BROKEN'
#!/usr/bin/env bash
if [[ "$1" == "ps" ]]; then
  printf 'not json at all\n'
  exit 0
fi
exit 0
FAKE_ASPIRE_BROKEN
chmod 700 "${TEMP_ROOT}/bin/aspire"

out="$(PATH="${TEMP_ROOT}/bin:${PATH}" NO_BUILD_LOCK=1 XE_ASPIRE_APPHOST="${APPHOST}" "${SMOKE}" 2>&1)"; status=$?
check "an unreadable instance state => exit 4" "4" "${status}"
check_contains "unreadable state refuses to start" "refusing to start" "${out}"

# A bad flag must not launch anything.
out="$(PATH="${TEMP_ROOT}/bin:${PATH}" NO_BUILD_LOCK=1 "${SMOKE}" --not-a-flag 2>&1)"; status=$?
check "an unknown option => exit 2" "2" "${status}"

# --model with no value is a usage error, not a silent default.
out="$(PATH="${TEMP_ROOT}/bin:${PATH}" NO_BUILD_LOCK=1 "${SMOKE}" --model 2>&1)"; status=$?
check "--model without a value => exit 2" "2" "${status}"

# Another checkout's AppHost is refused before anything is built or started: the smoke guards only its own Client
# output, so a foreign AppHost would launch binaries the guard never sees.
out="$(PATH="${TEMP_ROOT}/bin:${PATH}" NO_BUILD_LOCK=1 \
  XE_ASPIRE_APPHOST="${TEMP_ROOT}/other-checkout/XE-Local-AI-Engine.AppHost/XE-Local-AI-Engine.AppHost.csproj" \
  "${SMOKE}" 2>&1)"; status=$?
check "another checkout's AppHost => exit 2" "2" "${status}"
check_contains "the foreign AppHost is named" "is another checkout's AppHost" "${out}"
CHECKS=$((CHECKS + 1))
if [[ "${out}" == *"Building this worktree's AppHost"* ]]; then
  echo "  FAIL: a foreign AppHost must be refused before the build" >&2
  FAILED=$((FAILED + 1))
fi

# The same refusal holds when inherited Git settings point at that other checkout: the smoke's own root comes from its
# script directory, never from `git rev-parse`.
git init -q "${TEMP_ROOT}/other-checkout"
out="$(PATH="${TEMP_ROOT}/bin:${PATH}" NO_BUILD_LOCK=1 \
  GIT_DIR="${TEMP_ROOT}/other-checkout/.git" GIT_WORK_TREE="${TEMP_ROOT}/other-checkout" \
  XE_ASPIRE_APPHOST="${TEMP_ROOT}/other-checkout/XE-Local-AI-Engine.AppHost/XE-Local-AI-Engine.AppHost.csproj" \
  "${SMOKE}" 2>&1)"; status=$?
check "another checkout's AppHost under its inherited GIT_DIR => exit 2" "2" "${status}"
check_contains "the foreign AppHost under inherited Git is named" "is another checkout's AppHost" "${out}"

# An infrastructure abort must NOT be exit 1. This script is what a pre-RC checklist keys on, and
# "the GPU did not do the work" (a product defect that blocks an RC) must be distinguishable from
# "the AppHost never came up on this laptop" (local, blocks nothing). Here dev-status reports
# stopped so the run proceeds, then `aspire start` fails => dev-start.sh fails => exit 5, and
# crucially NO summary block is printed because nothing was ever judged.
# dev-start.sh refuses an aspire whose `doctor --self` row is not the Aspire.Hosting.AppHost pin, so the fake reports the pin.
FAKE_ASPIRE_VERSION="$(sed -n 's/.*Include="Aspire\.Hosting\.AppHost" Version="\([^"]*\)".*/\1/p' "${PROJECT_ROOT}/Directory.Packages.props")"
export FAKE_ASPIRE_VERSION
cat >"${TEMP_ROOT}/bin/aspire" <<'FAKE_ASPIRE_START_FAILS'
#!/usr/bin/env bash
case "$1" in
  doctor) printf '{"installations":[{"version":"%s","status":"ok"}]}\n' "${FAKE_ASPIRE_VERSION}"; exit 0 ;;
  ps)    printf '[]\n'; exit 0 ;;   # nothing running -> dev-status exits 3 -> the smoke proceeds
  start) echo "simulated aspire start failure" >&2; exit 1 ;;
esac
exit 0
FAKE_ASPIRE_START_FAILS
chmod 700 "${TEMP_ROOT}/bin/aspire"

out="$(PATH="${TEMP_ROOT}/bin:${PATH}" NO_BUILD_LOCK=1 NO_GUARD=1 XE_ASPIRE_APPHOST="${APPHOST}" "${SMOKE}" 2>&1)"; status=$?
check "a failed AppHost start => exit 5, not 1" "5" "${status}"
check_contains "the infrastructure abort names the instance lock" "instance.lock" "${out}"
check_contains "dev-start got as far as aspire start" "Aspire failed to start" "${out}"
CHECKS=$((CHECKS + 1))
if [[ "${out}" == *"=== Summary ==="* ]]; then
  echo "  FAIL: an infrastructure abort must not print a summary — nothing was judged" >&2
  FAILED=$((FAILED + 1))
fi

echo
if [[ "${FAILED}" -ne 0 ]]; then
  echo "gpu-smoke.test.sh: ${FAILED} of ${CHECKS} checks FAILED" >&2
  exit 1
fi
if [[ "${CHECKS}" -eq 0 ]]; then
  echo "gpu-smoke.test.sh: ZERO checks ran — this is not a pass." >&2
  exit 1
fi
echo "gpu-smoke.test.sh: ${CHECKS} checks passed"
echo "gpu-smoke.test.sh: PASS"
