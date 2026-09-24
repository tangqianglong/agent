#!/usr/bin/env bash
set -Eeuo pipefail
export LC_ALL=C
export LANG=C

readonly ANCHOR="coding-agent-netns-validation-anchor.service"
readonly LIFECYCLE="coding-agent-network-namespaces.service"
readonly API="coding-agent-api.service"
readonly WORKER="coding-agent-worker.service"
readonly EXPECTED_VERIFIER_SHA256="c7595b735aa5e70cb5ce6a563bfda72f70d0a0f08ba4ef47664f8d8aec1bd366"
readonly EXPECTED_TRAFFIC_VALIDATOR_SHA256="855517fa2ca8e29267171496eb82713115305c513b36e35d886db3228e1142b3"

fail() {
  printf 'Local network namespace runtime cycle failed: %s\n' "$*" >&2
  exit 1
}

(( $# == 0 )) || fail "this bounded validation cycle accepts no arguments"
[[ "$(/usr/bin/id -u)" == "0" ]] || fail "root is required for the bounded runtime cycle"

mode_is_private() {
  local mode="$1"
  (( (8#${mode} & 0022) == 0 ))
}

require_tool() {
  local path="$1"
  local resolved
  local mode
  [[ -e "${path}" && -x "${path}" ]] || fail "required cycle tool is unavailable: ${path}"
  resolved="$(/usr/bin/readlink -e -- "${path}")" || fail "required cycle tool cannot be resolved: ${path}"
  [[ -f "${resolved}" && ! -L "${resolved}" && -x "${resolved}" ]] \
    || fail "required cycle tool target is unsafe: ${path}"
  [[ "$(/usr/bin/stat --format='%u' -- "${resolved}")" == "0" ]] \
    || fail "required cycle tool is not root-owned: ${path}"
  mode="$(/usr/bin/stat --format='%a' -- "${resolved}")"
  [[ "${mode}" =~ ^[0-7]{3,4}$ ]] && mode_is_private "${mode}" \
    || fail "required cycle tool is group/world writable: ${path}"
}

for tool in \
  /bin/bash \
  /usr/bin/cut \
  /usr/bin/dirname \
  /usr/bin/id \
  /usr/bin/python3 \
  /usr/bin/readlink \
  /usr/bin/sha256sum \
  /usr/bin/sleep \
  /usr/bin/stat \
  /usr/bin/systemctl \
  /usr/bin/systemd-run \
  /usr/bin/true; do
  require_tool "${tool}"
done

SCRIPT_PATH="$(/usr/bin/readlink -e -- "${BASH_SOURCE[0]}")" || fail "cannot resolve validation cycle path"
readonly SCRIPT_PATH
SCRIPT_DIRECTORY="$(/usr/bin/dirname -- "${SCRIPT_PATH}")" || fail "cannot resolve validation cycle directory"
readonly SCRIPT_DIRECTORY
readonly VERIFIER="${SCRIPT_DIRECTORY}/verify_local_network_namespace_runtime.sh"
readonly TRAFFIC_VALIDATOR="${SCRIPT_DIRECTORY}/validate_local_network_topology_traffic.py"

require_verifier_source() {
  local mode
  local observed_sha256
  [[ -f "${VERIFIER}" && ! -L "${VERIFIER}" ]] || fail "runtime verifier is missing or linked"
  [[ "$(/usr/bin/stat --format='%h' -- "${VERIFIER}")" == "1" ]] \
    || fail "runtime verifier must have one hard link"
  [[ "$(/usr/bin/stat --format='%s' -- "${VERIFIER}")" -gt 0 \
     && "$(/usr/bin/stat --format='%s' -- "${VERIFIER}")" -le 65536 ]] \
    || fail "runtime verifier size is outside the admitted bound"
  mode="$(/usr/bin/stat --format='%a' -- "${VERIFIER}")"
  [[ "${mode}" =~ ^[0-7]{3,4}$ ]] && mode_is_private "${mode}" \
    || fail "runtime verifier is group/world writable"
  observed_sha256="$(/usr/bin/sha256sum --binary -- "${VERIFIER}" | /usr/bin/cut --delimiter=' ' --fields=1)"
  [[ "${observed_sha256}" == "${EXPECTED_VERIFIER_SHA256}" ]] \
    || fail "runtime verifier SHA-256 differs"
}

require_traffic_validator_source() {
  local mode
  local observed_sha256
  [[ -f "${TRAFFIC_VALIDATOR}" && ! -L "${TRAFFIC_VALIDATOR}" ]] \
    || fail "traffic validator is missing or linked"
  [[ "$(/usr/bin/stat --format='%h' -- "${TRAFFIC_VALIDATOR}")" == "1" ]] \
    || fail "traffic validator must have one hard link"
  [[ "$(/usr/bin/stat --format='%s' -- "${TRAFFIC_VALIDATOR}")" -gt 0 \
     && "$(/usr/bin/stat --format='%s' -- "${TRAFFIC_VALIDATOR}")" -le 65536 ]] \
    || fail "traffic validator size is outside the admitted bound"
  mode="$(/usr/bin/stat --format='%a' -- "${TRAFFIC_VALIDATOR}")"
  [[ "${mode}" =~ ^[0-7]{3,4}$ ]] && mode_is_private "${mode}" \
    || fail "traffic validator is group/world writable"
  observed_sha256="$(/usr/bin/sha256sum --binary -- "${TRAFFIC_VALIDATOR}" | /usr/bin/cut --delimiter=' ' --fields=1)"
  [[ "${observed_sha256}" == "${EXPECTED_TRAFFIC_VALIDATOR_SHA256}" ]] \
    || fail "traffic validator SHA-256 differs"
}

systemctl_value() {
  local unit="$1"
  local property="$2"
  local value
  value="$(/usr/bin/systemctl show --no-pager --property="${property}" --value -- "${unit}")" \
    || fail "cannot read ${property} for ${unit}"
  [[ "${value}" != *$'\n'* && "${value}" != *$'\r'* ]] || fail "${unit} ${property} is not canonical"
  printf '%s' "${value}"
}

wait_state() {
  local unit="$1"
  local expected_active="$2"
  local expected_sub="$3"
  for _ in {1..100}; do
    if [[ "$(systemctl_value "${unit}" ActiveState)" == "${expected_active}" \
       && "$(systemctl_value "${unit}" SubState)" == "${expected_sub}" ]]; then
      return 0
    fi
    /usr/bin/sleep 0.05
  done
  fail "${unit} did not reach ${expected_active}/${expected_sub}"
}

wait_load_state() {
  local unit="$1"
  local expected="$2"
  for _ in {1..100}; do
    if [[ "$(systemctl_value "${unit}" LoadState)" == "${expected}" ]]; then
      return 0
    fi
    /usr/bin/sleep 0.05
  done
  fail "${unit} did not reach LoadState=${expected}"
}

cleanup_on_exit() {
  local status=$?
  local cleanup_failed=0
  trap - EXIT HUP INT TERM
  set +e
  /usr/bin/systemctl stop -- "${ANCHOR}" >/dev/null 2>&1
  if [[ "$(systemctl_value "${ANCHOR}" LoadState 2>/dev/null)" != "not-found" \
     && "$(systemctl_value "${ANCHOR}" ActiveState 2>/dev/null)" != "inactive" ]]; then
    cleanup_failed=1
  fi
  /usr/bin/systemctl stop -- "${LIFECYCLE}" >/dev/null 2>&1 || cleanup_failed=1
  /usr/bin/systemctl reset-failed -- "${ANCHOR}" "${LIFECYCLE}" >/dev/null 2>&1
  if [[ "$(systemctl_value "${LIFECYCLE}" ActiveState 2>/dev/null)" != "inactive" ]]; then
    cleanup_failed=1
  fi
  if [[ ${cleanup_failed} != 0 ]]; then
    printf 'Local network namespace runtime cycle cleanup did not restore the inert unit state.\n' >&2
    status=1
  fi
  exit "${status}"
}

require_verifier_source
require_traffic_validator_source
[[ "$(systemctl_value "${LIFECYCLE}" LoadState)" == "loaded" ]] || fail "lifecycle is not loaded"
[[ "$(systemctl_value "${LIFECYCLE}" ActiveState)" == "inactive" ]] || fail "lifecycle must be inactive before validation"
[[ "$(systemctl_value "${API}" ActiveState)" == "inactive" ]] || fail "API must be inactive before validation"
[[ "$(systemctl_value "${WORKER}" ActiveState)" == "inactive" ]] || fail "Worker must be inactive before validation"
[[ "$(systemctl_value "${ANCHOR}" LoadState)" == "not-found" ]] || fail "validation anchor already exists"
/bin/bash "${VERIFIER}" stopped

trap cleanup_on_exit EXIT
trap 'exit 1' HUP INT TERM
/usr/bin/systemd-run \
  --quiet \
  --collect \
  --unit="${ANCHOR}" \
  --property="Description=Coding Agent network namespace validation anchor" \
  --property=Type=oneshot \
  --property=RemainAfterExit=yes \
  --property=RuntimeMaxSec=30s \
  --property="Upholds=${LIFECYCLE}" \
  /usr/bin/true

wait_state "${ANCHOR}" active exited
wait_state "${LIFECYCLE}" active exited
/bin/bash "${VERIFIER}" started --validation-anchor
/usr/bin/python3 -B "${TRAFFIC_VALIDATOR}"

/usr/bin/systemctl stop -- "${ANCHOR}"
wait_state "${LIFECYCLE}" inactive dead
/usr/bin/systemctl reset-failed -- "${ANCHOR}" >/dev/null 2>&1 || true
wait_load_state "${ANCHOR}" not-found
/bin/bash "${VERIFIER}" stopped
printf '%s\n' '{"schema":"coding-agent-local-network-namespace-runtime-cycle/v1","status":"passed","anchorUnit":"coding-agent-netns-validation-anchor.service","anchorTransient":true,"anchorRuntimeLimitSeconds":30,"trafficValidation":"passed","trafficCases":10,"allowedTrafficCases":4,"deniedTrafficCases":6,"apiWorkerMutation":"none","lifecycleStopWhenUnneededPreserved":true,"cleanupVerified":true,"rollbackOnFailure":true,"liveProductionAcceptance":"pending"}'
trap - EXIT HUP INT TERM
