#!/usr/bin/env bash
set -Eeuo pipefail
export LC_ALL=C
export LANG=C

readonly API_NAMESPACE="agent-api"
readonly WORKER_NAMESPACE="agent-worker"
readonly NETNS_ROOT="/run/netns"
readonly MANAGER="/usr/local/libexec/coding-agent/network-namespaces"
readonly TOPOLOGY_MANAGER="/usr/local/libexec/coding-agent/network-topology"
readonly TOPOLOGY_CONFIG="/etc/coding-agent/network-topology.json"
readonly INPUT_MANIFEST="/etc/coding-agent/network-namespace-inputs.sha256"
readonly LIFECYCLE_UNIT="/etc/systemd/system/coding-agent-network-namespaces.service"
readonly VALIDATION_ANCHOR="coding-agent-netns-validation-anchor.service"
readonly EXPECTED_MANAGER_SHA256="69a1a138c0cb8efe50d186bda000b60d69c12ca822fd3f22761932a850efaaf7"
readonly EXPECTED_TOPOLOGY_MANAGER_SHA256="d10f35d155dfe14c4cc056774cc64572962959f4086afb6c2ab3b707229b0d37"
readonly EXPECTED_TOPOLOGY_POLICY_SHA256="64d1116215d1ae89c7f30bf32c79f2db49e040a92a05e463bac1fe7b169821a6"
readonly EXPECTED_SERVICE_SHA256="e5c176dcd3eae8cff905cefe01d961a2836254aab382fadbdb211b515343737b"

fail() {
  printf 'Local network namespace runtime verification failed: %s\n' "$*" >&2
  exit 1
}

if [[ $# == 1 && "$1" == "stopped" ]]; then
  readonly EXPECTED_STATE="stopped"
  readonly EXPECT_VALIDATION_ANCHOR=0
elif [[ $# == 2 && "$1" == "started" && "$2" == "--validation-anchor" ]]; then
  readonly EXPECTED_STATE="started"
  readonly EXPECT_VALIDATION_ANCHOR=1
else
  fail "usage: $0 stopped | $0 started --validation-anchor"
fi
[[ "$(/usr/bin/id -u)" == "0" ]] || fail "root is required for read-only runtime verification"

mode_is_private() {
  local mode="$1"
  (( (8#${mode} & 0022) == 0 ))
}

require_tool() {
  local path="$1"
  local resolved
  local mode
  [[ -e "${path}" && -x "${path}" ]] || fail "required verifier tool is unavailable: ${path}"
  resolved="$(/usr/bin/readlink -e -- "${path}")" || fail "required verifier tool cannot be resolved: ${path}"
  [[ -f "${resolved}" && ! -L "${resolved}" && -x "${resolved}" ]] \
    || fail "required verifier tool target is unsafe: ${path}"
  [[ "$(/usr/bin/stat --format='%u' -- "${resolved}")" == "0" ]] \
    || fail "required verifier tool is not root-owned: ${path}"
  mode="$(/usr/bin/stat --format='%a' -- "${resolved}")"
  [[ "${mode}" =~ ^[0-7]{3,4}$ ]] && mode_is_private "${mode}" \
    || fail "required verifier tool is group/world writable: ${path}"
}

for tool in \
  /usr/bin/cut \
  /usr/bin/id \
  /usr/bin/mountpoint \
  /usr/bin/python3 \
  /usr/bin/readlink \
  /usr/bin/sha256sum \
  /usr/bin/stat \
  /usr/bin/systemctl \
  /usr/sbin/ip \
  /usr/sbin/nft; do
  require_tool "${tool}"
done

require_installed_file() {
  local path="$1"
  local mode="$2"
  local expected_sha256="$3"
  local label="$4"
  local observed_sha256
  [[ -f "${path}" && ! -L "${path}" ]] || fail "${label} is missing or linked"
  [[ "$(/usr/bin/stat --format='%u:%g:%a:%h' -- "${path}")" == "0:0:${mode}:1" ]] \
    || fail "${label} metadata differs from the admitted contract"
  observed_sha256="$(/usr/bin/sha256sum --binary -- "${path}" | /usr/bin/cut --delimiter=' ' --fields=1)"
  [[ "${observed_sha256}" == "${expected_sha256}" ]] || fail "${label} SHA-256 differs"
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

require_unit_state() {
  local unit="$1"
  local expected_active="$2"
  local expected_sub="$3"
  [[ "$(systemctl_value "${unit}" LoadState)" == "loaded" ]] || fail "${unit} is not loaded"
  [[ "$(systemctl_value "${unit}" ActiveState)" == "${expected_active}" ]] || fail "${unit} ActiveState differs"
  [[ "$(systemctl_value "${unit}" SubState)" == "${expected_sub}" ]] || fail "${unit} SubState differs"
}

namespace_inventory() {
  local output
  local line
  local name
  output="$(/usr/sbin/ip netns list)" || fail "cannot enumerate named network namespaces"
  while IFS= read -r line; do
    [[ -n "${line}" ]] || continue
    name="${line%% *}"
    [[ "${name}" =~ ^[A-Za-z0-9_.-]+$ ]] || fail "named namespace inventory is malformed"
    printf '%s\n' "${name}"
  done <<< "${output}"
}

namespace_identity() {
  /usr/bin/stat --dereference --format='%d:%i' -- "$1"
}

require_started_namespace() {
  local name="$1"
  local path="${NETNS_ROOT}/${name}"
  local pids
  [[ -e "${path}" && ! -L "${path}" ]] || fail "namespace path ${name} is missing or linked"
  /usr/bin/mountpoint --quiet -- "${path}" || fail "namespace path ${name} is not a mountpoint"
  pids="$(/usr/sbin/ip netns pids "${name}")" || fail "cannot enumerate processes in ${name}"
  [[ -z "${pids}" ]] || fail "namespace ${name} contains processes"
}

sha256_file() {
  /usr/bin/sha256sum --binary -- "$1" | /usr/bin/cut --delimiter=' ' --fields=1
}

require_input_manifest() {
  local expected_paths=(
    "/etc/netns/agent-api/resolv.conf"
    "/etc/netns/agent-api/hosts"
    "/etc/netns/agent-worker/resolv.conf"
    "/etc/netns/agent-worker/hosts"
    "${TOPOLOGY_CONFIG}"
  )
  local lines=()
  local index
  local digest
  local observed_path
  local size
  [[ -f "${INPUT_MANIFEST}" && ! -L "${INPUT_MANIFEST}" ]] \
    || fail "network namespace input manifest is missing or linked"
  [[ "$(/usr/bin/stat --format='%u:%g:%a:%h' -- "${INPUT_MANIFEST}")" == "0:0:600:1" ]] \
    || fail "network namespace input manifest metadata differs"
  size="$(/usr/bin/stat --format='%s' -- "${INPUT_MANIFEST}")"
  (( size > 0 && size <= 512 )) || fail "network namespace input manifest size differs"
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
    || fail "network namespace admitted inputs differ"
}

run_topology_verification() {
  local action="$1"
  local config_sha256
  local expected
  local output
  config_sha256="$(sha256_file "${TOPOLOGY_CONFIG}")"
  output="$(/usr/bin/python3 -B "${TOPOLOGY_MANAGER}" "${action}")" \
    || fail "network topology ${action} failed"
  [[ -n "${output}" && "${output}" != *$'
'* && ${#output} -le 2048 ]] \
    || fail "network topology ${action} receipt is not a bounded single line"
  case "${action}" in
    verify)
      expected="{\"action\":\"verify\",\"configSha256\":\"${config_sha256}\",\"defaultRoutes\":0,\"egressConfigured\":false,\"forwarding\":false,\"liveProductionAcceptance\":\"pending\",\"natConfigured\":false,\"networkPolicyConfigured\":true,\"policySha256\":\"${EXPECTED_TOPOLOGY_POLICY_SHA256}\",\"relayConfigured\":false,\"roleLinks\":2,\"schema\":\"coding-agent-local-network-topology-runtime/v1\",\"status\":\"passed\"}"
      ;;
    verify-absent)
      expected="{\"action\":\"verify-absent\",\"configSha256\":\"${config_sha256}\",\"defaultRoutes\":0,\"egressConfigured\":false,\"forwarding\":false,\"liveProductionAcceptance\":\"pending\",\"natConfigured\":false,\"networkPolicyConfigured\":false,\"policySha256\":\"${EXPECTED_TOPOLOGY_POLICY_SHA256}\",\"relayConfigured\":false,\"roleLinks\":0,\"schema\":\"coding-agent-local-network-topology-runtime/v1\",\"status\":\"passed\"}"
      ;;
    *) fail "unreviewed topology verification action" ;;
  esac
  [[ "${output}" == "${expected}" ]] || fail "network topology ${action} receipt differs"
}

require_installed_file "${MANAGER}" 755 "${EXPECTED_MANAGER_SHA256}" "network namespace manager"
require_installed_file "${TOPOLOGY_MANAGER}" 644 "${EXPECTED_TOPOLOGY_MANAGER_SHA256}" "network topology manager"
require_input_manifest
require_installed_file "${TOPOLOGY_CONFIG}" 600 "$(sha256_file "${TOPOLOGY_CONFIG}")" "network topology input"
require_installed_file "${LIFECYCLE_UNIT}" 644 "${EXPECTED_SERVICE_SHA256}" "network namespace lifecycle unit"
[[ "$(systemctl_value coding-agent-network-namespaces.service FragmentPath)" == "${LIFECYCLE_UNIT}" ]] \
  || fail "lifecycle FragmentPath differs"
[[ "$(systemctl_value coding-agent-network-namespaces.service UnitFileState)" == "enabled" ]] \
  || fail "lifecycle unit must be enabled only by the admitted role requirements"
[[ -z "$(systemctl_value coding-agent-network-namespaces.service WantedBy)" ]] \
  || fail "lifecycle unit must not be wanted by a boot target"
required_by="$(systemctl_value coding-agent-network-namespaces.service RequiredBy)"
found_api_required_by=0
found_worker_required_by=0
found_api_sql_relay_required_by=0
found_worker_sql_relay_required_by=0
read -r -a required_by_units <<< "${required_by}"
for required_by_unit in "${required_by_units[@]}"; do
  case "${required_by_unit}" in
    coding-agent-api.service) ((found_api_required_by += 1)) ;;
    coding-agent-worker.service) ((found_worker_required_by += 1)) ;;
    coding-agent-api-sql-relay.socket) ((found_api_sql_relay_required_by += 1)) ;;
    coding-agent-worker-sql-relay.socket) ((found_worker_sql_relay_required_by += 1)) ;;
    *) fail "lifecycle unit has an unreviewed RequiredBy relationship" ;;
  esac
done
if [[ ${#required_by_units[@]} == 2 \
   && ${found_api_required_by} == 1 && ${found_worker_required_by} == 1 \
   && ${found_api_sql_relay_required_by} == 0 && ${found_worker_sql_relay_required_by} == 0 ]]; then
  : # Exact pre-relay first-install state.
elif [[ ${#required_by_units[@]} == 4 \
     && ${found_api_required_by} == 1 && ${found_worker_required_by} == 1 \
     && ${found_api_sql_relay_required_by} == 1 && ${found_worker_sql_relay_required_by} == 1 ]]; then
  : # Exact relay-bound state after the reviewed role relay installation.
else
  fail "lifecycle RequiredBy relationships differ from the admitted pre-relay or relay-bound sets"
fi
upheld_by="$(systemctl_value coding-agent-network-namespaces.service UpheldBy)"
if [[ ${EXPECT_VALIDATION_ANCHOR} == 1 ]]; then
  [[ "${upheld_by}" == "${VALIDATION_ANCHOR}" ]] \
    || fail "lifecycle UpheldBy relation must contain only the admitted transient validation anchor"
  require_unit_state "${VALIDATION_ANCHOR}" active exited
  [[ "$(systemctl_value "${VALIDATION_ANCHOR}" Transient)" == "yes" ]] \
    || fail "validation anchor must be transient"
  [[ "$(systemctl_value "${VALIDATION_ANCHOR}" UnitFileState)" == "transient" ]] \
    || fail "validation anchor UnitFileState differs"
  [[ "$(systemctl_value "${VALIDATION_ANCHOR}" FragmentPath)" == "/run/systemd/transient/${VALIDATION_ANCHOR}" ]] \
    || fail "validation anchor FragmentPath differs"
  [[ "$(systemctl_value "${VALIDATION_ANCHOR}" Upholds)" == "coding-agent-network-namespaces.service" ]] \
    || fail "validation anchor Upholds relation differs"
else
  [[ -z "${upheld_by}" ]] || fail "lifecycle has an unreviewed UpheldBy relationship"
  [[ "$(systemctl_value "${VALIDATION_ANCHOR}" LoadState)" == "not-found" ]] \
    || fail "transient validation anchor remains loaded"
fi
[[ "$(systemctl_value coding-agent-api.service ActiveState)" == "inactive" ]] \
  || fail "API unit must remain inactive during namespace verification"
[[ "$(systemctl_value coding-agent-worker.service ActiveState)" == "inactive" ]] \
  || fail "Worker unit must remain inactive during namespace verification"

mapfile -t namespaces < <(namespace_inventory)
if [[ "${EXPECTED_STATE}" == "started" ]]; then
  found_api=0
  found_worker=0
  for namespace in "${namespaces[@]}"; do
    case "${namespace}" in
      "${API_NAMESPACE}") ((found_api += 1)) ;;
      "${WORKER_NAMESPACE}") ((found_worker += 1)) ;;
      *) fail "unreviewed named namespace is present: ${namespace}" ;;
    esac
  done
  [[ ${#namespaces[@]} == 2 && ${found_api} == 1 && ${found_worker} == 1 ]] \
    || fail "named namespace inventory must contain exactly agent-api and agent-worker"
  require_unit_state coding-agent-network-namespaces.service active exited
  require_started_namespace "${API_NAMESPACE}"
  require_started_namespace "${WORKER_NAMESPACE}"
  host_identity="$(namespace_identity /proc/1/ns/net)"
  api_identity="$(namespace_identity "${NETNS_ROOT}/${API_NAMESPACE}")"
  worker_identity="$(namespace_identity "${NETNS_ROOT}/${WORKER_NAMESPACE}")"
  [[ "${api_identity}" != "${worker_identity}" && "${api_identity}" != "${host_identity}" \
    && "${worker_identity}" != "${host_identity}" ]] || fail "network namespace identities are not isolated"
  run_topology_verification verify
  printf '%s\n' '{"schema":"coding-agent-local-network-namespace-runtime-verification/v1","status":"passed","expectedState":"started","validationAnchor":"transient-upholds","namespaceCount":2,"lifecycleUnitFileState":"enabled","bootTargetWanted":false,"roleLinks":2,"networkPolicyConfigured":true,"relayConfigured":false,"identitiesDistinct":true,"residentProcesses":0,"defaultRoutes":0,"egressConfigured":false,"serviceMutation":"none","liveProductionAcceptance":"pending"}'
else
  [[ ${#namespaces[@]} == 0 ]] || fail "named namespaces remain after lifecycle stop"
  [[ ! -e "${NETNS_ROOT}/${API_NAMESPACE}" && ! -L "${NETNS_ROOT}/${API_NAMESPACE}" ]] \
    || fail "API namespace path remains after lifecycle stop"
  [[ ! -e "${NETNS_ROOT}/${WORKER_NAMESPACE}" && ! -L "${NETNS_ROOT}/${WORKER_NAMESPACE}" ]] \
    || fail "Worker namespace path remains after lifecycle stop"
  require_unit_state coding-agent-network-namespaces.service inactive dead
  run_topology_verification verify-absent
  printf '%s\n' '{"schema":"coding-agent-local-network-namespace-runtime-verification/v1","status":"passed","expectedState":"stopped","validationAnchorAbsent":true,"namespaceCount":0,"roleLinks":0,"networkPolicyConfigured":false,"relayConfigured":false,"lifecycleUnitFileState":"enabled","bootTargetWanted":false,"temporaryNamespacePathsAbsent":true,"egressConfigured":false,"serviceMutation":"none","liveProductionAcceptance":"pending"}'
fi
