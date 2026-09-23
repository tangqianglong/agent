#!/usr/bin/env bash
set -Eeuo pipefail
export LC_ALL=C
export LANG=C

readonly API_NAMESPACE="agent-api"
readonly WORKER_NAMESPACE="agent-worker"
readonly NETNS_ROOT="/run/netns"
readonly MANAGER="/usr/local/libexec/coding-agent/network-namespaces"
readonly LIFECYCLE_UNIT="/etc/systemd/system/coding-agent-network-namespaces.service"
readonly VALIDATION_ANCHOR="coding-agent-netns-validation-anchor.service"
readonly EXPECTED_MANAGER_SHA256="7e8098f0c3ee89adf4f8a8c7d139dac5c2de8471538a26b8d35ebc7b968a0479"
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
  /usr/bin/readlink \
  /usr/bin/sha256sum \
  /usr/bin/stat \
  /usr/bin/systemctl \
  /usr/sbin/ip; do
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
  local links
  local routes
  local pids
  [[ -e "${path}" && ! -L "${path}" ]] || fail "namespace path ${name} is missing or linked"
  /usr/bin/mountpoint --quiet -- "${path}" || fail "namespace path ${name} is not a mountpoint"
  pids="$(/usr/sbin/ip netns pids "${name}")" || fail "cannot enumerate processes in ${name}"
  [[ -z "${pids}" ]] || fail "namespace ${name} contains processes"
  links="$(/usr/sbin/ip -n "${name}" -o link show)" || fail "cannot enumerate links in ${name}"
  link_count=0
  while IFS= read -r link_line; do
    [[ -n "${link_line}" ]] || continue
    link_name="${link_line#*: }"
    link_name="${link_name%%:*}"
    [[ "${link_name}" == "lo" ]] || fail "namespace ${name} contains a non-loopback interface"
    ((link_count += 1))
  done <<< "${links}"
  [[ ${link_count} == 1 ]] || fail "namespace ${name} must contain exactly one interface"
  [[ "${links}" == *'<LOOPBACK,UP,'* || "${links}" == *'<LOOPBACK,UP>'* ]] \
    || fail "namespace ${name} loopback is not up"
  routes="$(/usr/sbin/ip -n "${name}" route show table all)" || fail "cannot enumerate routes in ${name}"
  while IFS= read -r route_line; do
    [[ -n "${route_line}" ]] || continue
    [[ "${route_line}" != default* ]] || fail "namespace ${name} unexpectedly has a default route"
    [[ "${route_line}" == *' dev lo '* || "${route_line}" == *' dev lo' ]] \
      || fail "namespace ${name} has a non-loopback route"
  done <<< "${routes}"
}

require_installed_file "${MANAGER}" 755 "${EXPECTED_MANAGER_SHA256}" "network namespace manager"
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
read -r -a required_by_units <<< "${required_by}"
for required_by_unit in "${required_by_units[@]}"; do
  case "${required_by_unit}" in
    coding-agent-api.service) ((found_api_required_by += 1)) ;;
    coding-agent-worker.service) ((found_worker_required_by += 1)) ;;
    *) fail "lifecycle unit has an unreviewed RequiredBy relationship" ;;
  esac
done
[[ ${#required_by_units[@]} == 2 && ${found_api_required_by} == 1 && ${found_worker_required_by} == 1 ]] \
  || fail "lifecycle RequiredBy relationships differ from the admitted role pair"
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
  printf '%s\n' '{"schema":"coding-agent-local-network-namespace-runtime-verification/v1","status":"passed","expectedState":"started","validationAnchor":"transient-upholds","namespaceCount":2,"lifecycleUnitFileState":"enabled","bootTargetWanted":false,"apiLoopbackOnly":true,"workerLoopbackOnly":true,"identitiesDistinct":true,"residentProcesses":0,"defaultRoutes":0,"egressConfigured":false,"serviceMutation":"none","liveProductionAcceptance":"pending"}'
else
  [[ ${#namespaces[@]} == 0 ]] || fail "named namespaces remain after lifecycle stop"
  [[ ! -e "${NETNS_ROOT}/${API_NAMESPACE}" && ! -L "${NETNS_ROOT}/${API_NAMESPACE}" ]] \
    || fail "API namespace path remains after lifecycle stop"
  [[ ! -e "${NETNS_ROOT}/${WORKER_NAMESPACE}" && ! -L "${NETNS_ROOT}/${WORKER_NAMESPACE}" ]] \
    || fail "Worker namespace path remains after lifecycle stop"
  require_unit_state coding-agent-network-namespaces.service inactive dead
  printf '%s\n' '{"schema":"coding-agent-local-network-namespace-runtime-verification/v1","status":"passed","expectedState":"stopped","validationAnchorAbsent":true,"namespaceCount":0,"lifecycleUnitFileState":"enabled","bootTargetWanted":false,"temporaryNamespacePathsAbsent":true,"serviceMutation":"none","liveProductionAcceptance":"pending"}'
fi
