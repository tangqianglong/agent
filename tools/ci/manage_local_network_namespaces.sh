#!/usr/bin/env bash
set -Eeuo pipefail
export LC_ALL=C

readonly API_NAMESPACE="agent-api"
readonly WORKER_NAMESPACE="agent-worker"
readonly NETNS_ROOT="/run/netns"
readonly API_RESOLVER_ROOT="/etc/netns/agent-api"
readonly WORKER_RESOLVER_ROOT="/etc/netns/agent-worker"
readonly INPUT_MANIFEST="/etc/coding-agent/network-namespace-inputs.sha256"
CREATED_API=0
CREATED_WORKER=0

fail() {
  printf 'Local network namespace lifecycle failed: %s\n' "$*" >&2
  exit 1
}

mode_is_private() {
  local mode="$1"
  (( (8#${mode} & 0022) == 0 ))
}

require_command() {
  local path="$1"
  local label="$2"
  local resolved
  [[ -e "${path}" && -x "${path}" ]] || fail "${label} is missing or not executable"
  resolved="$(/usr/bin/readlink --canonicalize-existing -- "${path}")"     || fail "${label} cannot be resolved"
  [[ -f "${resolved}" && ! -L "${resolved}" && -x "${resolved}" ]]     || fail "${label} target is missing or unsafe"
  [[ "$(/usr/bin/stat --format='%u' -- "${resolved}")" == "0" ]] || fail "${label} target must be root-owned"
  mode_is_private "$(/usr/bin/stat --format='%a' -- "${resolved}")"     || fail "${label} target must not be group/world writable"
}

require_config_file() {
  local path="$1"
  local label="$2"
  local size
  [[ -f "${path}" && ! -L "${path}" ]] || fail "${label} must be a regular non-symlink file"
  [[ "$(/usr/bin/stat --format='%u:%g:%a:%h' -- "${path}")" == "0:0:644:1" ]] \
    || fail "${label} metadata differs from the reviewed contract"
  size="$(/usr/bin/stat --format='%s' -- "${path}")"
  (( size > 0 && size <= 4096 )) || fail "${label} size is outside the reviewed bound"
}

require_input_manifest() {
  local size
  local digest
  local observed_path
  local index
  local -a lines
  local -a expected_paths=(
    "${API_RESOLVER_ROOT}/resolv.conf"
    "${API_RESOLVER_ROOT}/hosts"
    "${WORKER_RESOLVER_ROOT}/resolv.conf"
    "${WORKER_RESOLVER_ROOT}/hosts"
  )
  [[ -f "${INPUT_MANIFEST}" && ! -L "${INPUT_MANIFEST}" ]] \
    || fail "network namespace input manifest must be a regular non-symlink file"
  [[ "$(/usr/bin/stat --format='%u:%g:%a:%h' -- "${INPUT_MANIFEST}")" == "0:0:600:1" ]] \
    || fail "network namespace input manifest metadata differs from the reviewed contract"
  size="$(/usr/bin/stat --format='%s' -- "${INPUT_MANIFEST}")"
  (( size > 0 && size <= 512 )) || fail "network namespace input manifest size is outside the reviewed bound"
  mapfile -t lines < "${INPUT_MANIFEST}"
  (( ${#lines[@]} == ${#expected_paths[@]} )) || fail "network namespace input manifest inventory differs"
  for index in "${!expected_paths[@]}"; do
    digest="${lines[index]%%  *}"
    observed_path="${lines[index]#*  }"
    [[ "${digest}" =~ ^[0-9a-f]{64}$ && "${observed_path}" == "${expected_paths[index]}" \
        && "${lines[index]}" == "${digest}  ${observed_path}" ]] \
      || fail "network namespace input manifest entry differs"
  done
  /usr/bin/sha256sum --check --strict --status -- "${INPUT_MANIFEST}" \
    || fail "network namespace resolver inputs differ from their admitted SHA-256"
}

named_namespace_present() {
  local expected="$1"
  local inventory
  local observed
  inventory="$(/usr/sbin/ip netns list)" || fail "cannot enumerate named network namespaces"
  while IFS=' ' read -r observed _; do
    [[ "${observed}" == "${expected}" ]] && return 0
  done <<< "${inventory}"
  return 1
}

require_namespace_absent() {
  local name="$1"
  local path="${NETNS_ROOT}/${name}"
  [[ ! -e "${path}" && ! -L "${path}" ]] || fail "namespace path ${name} already exists"
  ! named_namespace_present "${name}" || fail "named namespace ${name} already exists"
}

namespace_identity() {
  /usr/bin/stat --dereference --format='%d:%i' -- "$1"
}

namespace_link_name() {
  local line="$1"
  local remainder
  remainder="${line#*: }"
  printf '%s\n' "${remainder%%:*}"
}

require_created_namespace() {
  local name="$1"
  local path="${NETNS_ROOT}/${name}"
  local inventory
  local up_inventory
  [[ -e "${path}" && ! -L "${path}" ]] || fail "namespace path ${name} is missing or linked"
  /usr/bin/mountpoint --quiet -- "${path}" || fail "namespace path ${name} is not a mount point"
  named_namespace_present "${name}" || fail "named namespace ${name} is not registered"
  inventory="$(/usr/sbin/ip -n "${name}" -o link show)" || fail "cannot read namespace ${name} interface inventory"
  up_inventory="$(/usr/sbin/ip -n "${name}" -o link show up)" || fail "cannot read namespace ${name} active interfaces"
  [[ -n "${inventory}" && "${inventory}" != *$'\n'* \
      && "$(namespace_link_name "${inventory}")" == "lo" ]] \
    || fail "namespace ${name} has an unexpected interface inventory"
  [[ -n "${up_inventory}" && "${up_inventory}" != *$'\n'* \
      && "$(namespace_link_name "${up_inventory}")" == "lo" ]] \
    || fail "namespace ${name} loopback is not the sole active interface"
}

require_namespace_without_processes() {
  local name="$1"
  local pids
  pids="$(/usr/sbin/ip netns pids "${name}")" || fail "cannot inspect namespace ${name} processes"
  [[ -z "${pids}" ]] || fail "namespace ${name} still contains processes"
}

cleanup_created_on_exit() {
  local status=$?
  trap - EXIT INT TERM
  if (( CREATED_WORKER == 1 )); then
    /usr/sbin/ip netns delete "${WORKER_NAMESPACE}" >/dev/null 2>&1 || true
  fi
  if (( CREATED_API == 1 )); then
    /usr/sbin/ip netns delete "${API_NAMESPACE}" >/dev/null 2>&1 || true
  fi
  exit "${status}"
}

start_namespaces() {
  local host_identity
  local api_identity
  local worker_identity
  require_config_file "${API_RESOLVER_ROOT}/resolv.conf" "API resolver configuration"
  require_config_file "${API_RESOLVER_ROOT}/hosts" "API hosts configuration"
  require_config_file "${WORKER_RESOLVER_ROOT}/resolv.conf" "Worker resolver configuration"
  require_config_file "${WORKER_RESOLVER_ROOT}/hosts" "Worker hosts configuration"
  require_input_manifest
  if [[ ! -e "${NETNS_ROOT}" && ! -L "${NETNS_ROOT}" ]]; then
    /usr/bin/install --directory --owner=root --group=root --mode=0755 -- "${NETNS_ROOT}"
  fi
  [[ -d "${NETNS_ROOT}" && ! -L "${NETNS_ROOT}" ]] || fail "network namespace root is unsafe"
  [[ "$(/usr/bin/stat --format='%u:%g:%a' -- "${NETNS_ROOT}")" == "0:0:755" ]] \
    || fail "network namespace root metadata differs from the reviewed contract"
  require_namespace_absent "${API_NAMESPACE}"
  require_namespace_absent "${WORKER_NAMESPACE}"
  trap cleanup_created_on_exit EXIT
  trap 'exit 1' INT TERM
  /usr/sbin/ip netns add "${API_NAMESPACE}"
  CREATED_API=1
  /usr/sbin/ip -n "${API_NAMESPACE}" link set dev lo up
  /usr/sbin/ip netns add "${WORKER_NAMESPACE}"
  CREATED_WORKER=1
  /usr/sbin/ip -n "${WORKER_NAMESPACE}" link set dev lo up
  require_created_namespace "${API_NAMESPACE}"
  require_created_namespace "${WORKER_NAMESPACE}"
  host_identity="$(namespace_identity /proc/self/ns/net)"
  api_identity="$(namespace_identity "${NETNS_ROOT}/${API_NAMESPACE}")"
  worker_identity="$(namespace_identity "${NETNS_ROOT}/${WORKER_NAMESPACE}")"
  [[ "${api_identity}" != "${worker_identity}" && "${api_identity}" != "${host_identity}" \
      && "${worker_identity}" != "${host_identity}" ]] \
    || fail "network namespace identities are not isolated"
  trap - EXIT INT TERM
  printf '{"schema":"coding-agent-local-network-namespace-lifecycle/v1","status":"started-isolated-loopback-only","apiNamespace":"agent-api","workerNamespace":"agent-worker","egressConfigured":false,"liveProductionAcceptance":"pending"}\n'
}

stop_namespaces() {
  local api_present=0
  local worker_present=0
  [[ ! -L "${NETNS_ROOT}/${API_NAMESPACE}" ]] || fail "refusing linked namespace path ${API_NAMESPACE}"
  [[ ! -L "${NETNS_ROOT}/${WORKER_NAMESPACE}" ]] || fail "refusing linked namespace path ${WORKER_NAMESPACE}"
  named_namespace_present "${API_NAMESPACE}" && api_present=1
  named_namespace_present "${WORKER_NAMESPACE}" && worker_present=1
  if (( api_present == 0 && worker_present == 0 )); then
    require_namespace_absent "${API_NAMESPACE}"
    require_namespace_absent "${WORKER_NAMESPACE}"
  else
    (( api_present == 1 && worker_present == 1 )) || fail "network namespace pair is incomplete"
    require_created_namespace "${API_NAMESPACE}"
    require_created_namespace "${WORKER_NAMESPACE}"
    require_namespace_without_processes "${API_NAMESPACE}"
    require_namespace_without_processes "${WORKER_NAMESPACE}"
    /usr/sbin/ip netns delete "${WORKER_NAMESPACE}"
    /usr/sbin/ip netns delete "${API_NAMESPACE}"
    require_namespace_absent "${API_NAMESPACE}"
    require_namespace_absent "${WORKER_NAMESPACE}"
  fi
  printf '{"schema":"coding-agent-local-network-namespace-lifecycle/v1","status":"stopped","apiNamespace":"agent-api","workerNamespace":"agent-worker","liveProductionAcceptance":"pending"}\n'
}

[[ "$#" == "1" ]] || fail "usage: $0 start|stop"
[[ "$(/usr/bin/id -u)" == "0" ]] || fail "root is required for network namespace lifecycle"
require_command /usr/sbin/ip "iproute2"
require_command /usr/bin/id "id"
require_command /usr/bin/install "install"
require_command /usr/bin/mountpoint "mountpoint"
require_command /usr/bin/sha256sum "sha256sum"
require_command /usr/bin/stat "stat"

case "$1" in
  start) start_namespaces ;;
  stop) stop_namespaces ;;
  *) fail "usage: $0 start|stop" ;;
esac
