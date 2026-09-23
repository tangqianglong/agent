#!/usr/bin/env bash
set -Eeuo pipefail
export LC_ALL=C

readonly EXPECTED_MANAGER_SHA256="15fe1299f8f57ce1abbbc5adf66dc85abda72ca844589a91304e8d4cebbb9f00"
readonly EXPECTED_TOPOLOGY_MANAGER_SHA256="9f32b0b08b6c58fcd853e3548f066b8aac294cffb28a2ac284adee665f37960b"
readonly EXPECTED_SERVICE_SHA256="e5c176dcd3eae8cff905cefe01d961a2836254aab382fadbdb211b515343737b"
readonly EXPECTED_API_UNIT_SHA256="c61baabb30bb64a5100805421bf65a9d71178562e54ecf7d8109174b645e246c"
readonly EXPECTED_WORKER_UNIT_SHA256="bae05b431d30de4f828bbe384bb6e29ddbcbd4b733e649f5a734ad182e9c4488"
readonly UNIT_DIRECTORY="/etc/systemd/system"
readonly EXEC_PARENT="/usr/local/libexec"
readonly EXEC_DIRECTORY="/usr/local/libexec/coding-agent"
readonly MANAGER_TARGET="/usr/local/libexec/coding-agent/network-namespaces"
readonly TOPOLOGY_MANAGER_TARGET="/usr/local/libexec/coding-agent/network-topology"
readonly CONFIG_ROOT="/etc/coding-agent"
readonly INPUT_MANIFEST="/etc/coding-agent/network-namespace-inputs.sha256"
readonly TOPOLOGY_CONFIG_TARGET="/etc/coding-agent/network-topology.json"
readonly NETNS_CONFIG_ROOT="/etc/netns"
readonly API_CONFIG_ROOT="/etc/netns/agent-api"
readonly WORKER_CONFIG_ROOT="/etc/netns/agent-worker"
readonly LIFECYCLE_UNIT="coding-agent-network-namespaces.service"
readonly MAX_INPUT_BYTES="32768"

fail() {
  printf 'Local network namespace lifecycle installation failed: %s\n' "$*" >&2
  exit 1
}

if (( $# != 7 )); then
  fail "usage: $0 ASSET_STAGING_DIRECTORY CONFIG_STAGING_DIRECTORY API_RESOLV_SHA256 API_HOSTS_SHA256 WORKER_RESOLV_SHA256 WORKER_HOSTS_SHA256 TOPOLOGY_CONFIG_SHA256"
fi

[[ "$(/usr/bin/id -u)" == "0" ]] || fail "root is required for first-install network namespace lifecycle admission"
umask 0077

sha256_file() {
  /usr/bin/sha256sum --binary -- "$1" | /usr/bin/cut --delimiter=' ' --fields=1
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

require_safe_directory() {
  local path="$1"
  local label="$2"
  [[ -d "${path}" && ! -L "${path}" ]] || fail "${label} must be a real directory"
  [[ "$(/usr/bin/stat --format='%u' -- "${path}")" == "0" ]] || fail "${label} must be root-owned"
  mode_is_private "$(/usr/bin/stat --format='%a' -- "${path}")" || fail "${label} must not be group/world writable"
}

require_exact_directory() {
  local path="$1"
  local mode="$2"
  local label="$3"
  [[ -d "${path}" && ! -L "${path}" ]] || fail "${label} must be a real directory"
  [[ "$(/usr/bin/stat --format='%u:%g:%a' -- "${path}")" == "0:0:${mode}" ]] \
    || fail "${label} metadata differs from the reviewed contract"
}

ensure_exact_directory() {
  local path="$1"
  local mode="$2"
  local label="$3"
  if [[ ! -e "${path}" && ! -L "${path}" ]]; then
    /usr/bin/mkdir --mode="${mode}" -- "${path}" || fail "cannot create ${label}"
  fi
  require_exact_directory "${path}" "${mode}" "${label}"
}

require_safe_file() {
  local path="$1"
  local label="$2"
  local size
  [[ -f "${path}" && ! -L "${path}" ]] || fail "${label} must be a regular non-symlink file"
  [[ "$(/usr/bin/stat --format='%u' -- "${path}")" == "0" ]] || fail "${label} must be root-owned"
  [[ "$(/usr/bin/stat --format='%h' -- "${path}")" == "1" ]] || fail "${label} must not be hard-linked"
  mode_is_private "$(/usr/bin/stat --format='%a' -- "${path}")" || fail "${label} must not be group/world writable"
  size="$(/usr/bin/stat --format='%s' -- "${path}")"
  (( size > 0 && size <= MAX_INPUT_BYTES )) || fail "${label} size is outside the reviewed bound"
}

require_bounded_config_file() {
  local path="$1"
  local label="$2"
  local size
  require_safe_file "${path}" "${label}"
  size="$(/usr/bin/stat --format='%s' -- "${path}")"
  (( size <= 4096 )) || fail "${label} exceeds the runtime configuration bound"
}

require_exact_file() {
  local path="$1"
  local mode="$2"
  local expected_sha256="$3"
  local label="$4"
  [[ -f "${path}" && ! -L "${path}" ]] || fail "${label} must be a regular non-symlink file"
  [[ "$(/usr/bin/stat --format='%u:%g:%a:%h' -- "${path}")" == "0:0:${mode}:1" ]] \
    || fail "${label} metadata differs from the reviewed contract"
  [[ "$(sha256_file "${path}")" == "${expected_sha256}" ]] || fail "${label} SHA-256 drifted"
}

require_sha256() {
  [[ "$1" =~ ^[0-9a-f]{64}$ ]] || fail "$2 must be a lowercase SHA-256"
}

require_path_absent() {
  [[ ! -e "$1" && ! -L "$1" ]] || fail "$2 already exists"
}

require_installed_unit() {
  local name="$1"
  local expected_sha256="$2"
  local path="${UNIT_DIRECTORY}/${name}"
  [[ -f "${path}" && ! -L "${path}" ]] || fail "installed unit ${name} is missing or unsafe"
  [[ "$(/usr/bin/stat --format='%u:%g:%a:%h' -- "${path}")" == "0:0:644:1" ]] \
    || fail "installed unit ${name} metadata differs from the reviewed contract"
  [[ "$(sha256_file "${path}")" == "${expected_sha256}" ]] || fail "installed unit ${name} differs from the reviewed SHA-256"
}

require_unit_inert() {
  local name="$1"
  local enabled_exit=0
  local active_exit=0
  local enabled_state
  local active_state
  enabled_state="$(/usr/bin/systemctl is-enabled "${name}" 2>/dev/null)" || enabled_exit=$?
  [[ ${enabled_exit} == 1 && "${enabled_state}" == "disabled" ]] || fail "${name} must remain disabled"
  active_state="$(/usr/bin/systemctl is-active "${name}" 2>/dev/null)" || active_exit=$?
  [[ ${active_exit} == 3 && "${active_state}" == "inactive" ]] || fail "${name} must remain inactive"
}

require_dependency() {
  local name="$1"
  local property="$2"
  local expected="$3"
  local value
  value="$(/usr/bin/systemctl show --property="${property}" --value "${name}")" \
    || fail "cannot inspect ${name} ${property}"
  [[ " ${value} " == *" ${expected} "* ]] || fail "${name} lacks ${property}=${expected}"
}

for command_path in \
  /usr/bin/chmod /usr/bin/cut /usr/bin/id /usr/bin/install /usr/bin/ln /usr/bin/mkdir \
  /usr/bin/mktemp /usr/bin/readlink /usr/bin/realpath /usr/bin/rm /usr/bin/sha256sum \
  /usr/bin/stat /usr/bin/systemctl /usr/bin/systemd-analyze /usr/bin/python3 /usr/sbin/ip /usr/sbin/nft; do
  require_command "${command_path}" "required installation command"
done

asset_staging="$(/usr/bin/realpath --canonicalize-existing -- "$1")" || fail "cannot resolve asset staging directory"
config_staging="$(/usr/bin/realpath --canonicalize-existing -- "$2")" || fail "cannot resolve configuration staging directory"
api_resolv_sha256="$3"
api_hosts_sha256="$4"
worker_resolv_sha256="$5"
worker_hosts_sha256="$6"
topology_config_sha256="$7"
for digest_and_label in \
  "${api_resolv_sha256}:API resolv.conf SHA-256" \
  "${api_hosts_sha256}:API hosts SHA-256" \
  "${worker_resolv_sha256}:Worker resolv.conf SHA-256" \
  "${worker_hosts_sha256}:Worker hosts SHA-256" \
  "${topology_config_sha256}:network topology input SHA-256"; do
  require_sha256 "${digest_and_label%%:*}" "${digest_and_label#*:}"
done
require_safe_directory "${asset_staging}" "asset staging directory"
require_safe_directory "${config_staging}" "configuration staging directory"

shopt -s dotglob nullglob
asset_entries=("${asset_staging}"/*)
(( ${#asset_entries[@]} == 3 )) || fail "asset staging directory must contain only the reviewed managers and lifecycle unit"
manager_source="${asset_staging}/network-namespaces"
topology_manager_source="${asset_staging}/network-topology"
service_source="${asset_staging}/${LIFECYCLE_UNIT}"
require_safe_file "${manager_source}" "network namespace manager"
require_safe_file "${topology_manager_source}" "network topology manager"
require_safe_file "${service_source}" "network namespace lifecycle unit"
[[ "$(sha256_file "${manager_source}")" == "${EXPECTED_MANAGER_SHA256}" ]] || fail "network namespace manager SHA-256 mismatch"
[[ "$(sha256_file "${topology_manager_source}")" == "${EXPECTED_TOPOLOGY_MANAGER_SHA256}" ]] || fail "network topology manager SHA-256 mismatch"
[[ "$(sha256_file "${service_source}")" == "${EXPECTED_SERVICE_SHA256}" ]] || fail "network namespace lifecycle unit SHA-256 mismatch"

config_entries=("${config_staging}"/*)
(( ${#config_entries[@]} == 3 )) || fail "configuration staging directory must contain only agent-api, agent-worker and network-topology.json"
api_staging="${config_staging}/agent-api"
worker_staging="${config_staging}/agent-worker"
require_safe_directory "${api_staging}" "API configuration staging directory"
require_safe_directory "${worker_staging}" "Worker configuration staging directory"
for role_staging in "${api_staging}" "${worker_staging}"; do
  role_entries=("${role_staging}"/*)
  (( ${#role_entries[@]} == 2 )) || fail "role configuration staging must contain only resolv.conf and hosts"
done
api_resolv_source="${api_staging}/resolv.conf"
api_hosts_source="${api_staging}/hosts"
worker_resolv_source="${worker_staging}/resolv.conf"
worker_hosts_source="${worker_staging}/hosts"
topology_config_source="${config_staging}/network-topology.json"
require_bounded_config_file "${api_resolv_source}" "API resolver input"
require_bounded_config_file "${api_hosts_source}" "API hosts input"
require_bounded_config_file "${worker_resolv_source}" "Worker resolver input"
require_bounded_config_file "${worker_hosts_source}" "Worker hosts input"
require_bounded_config_file "${topology_config_source}" "network topology input"
[[ "$(sha256_file "${api_resolv_source}")" == "${api_resolv_sha256}" ]] || fail "API resolver input SHA-256 mismatch"
[[ "$(sha256_file "${api_hosts_source}")" == "${api_hosts_sha256}" ]] || fail "API hosts input SHA-256 mismatch"
[[ "$(sha256_file "${worker_resolv_source}")" == "${worker_resolv_sha256}" ]] || fail "Worker resolver input SHA-256 mismatch"
[[ "$(sha256_file "${worker_hosts_source}")" == "${worker_hosts_sha256}" ]] || fail "Worker hosts input SHA-256 mismatch"
[[ "$(sha256_file "${topology_config_source}")" == "${topology_config_sha256}" ]] || fail "network topology input SHA-256 mismatch"

require_safe_directory /etc "configuration ancestor"
require_safe_directory /usr/local "local installation ancestor"
require_safe_directory "${UNIT_DIRECTORY}" "systemd installation directory"
require_exact_directory "${CONFIG_ROOT}" 755 "Coding Agent configuration root"
require_installed_unit "coding-agent-api.service" "${EXPECTED_API_UNIT_SHA256}"
require_installed_unit "coding-agent-worker.service" "${EXPECTED_WORKER_UNIT_SHA256}"
require_unit_inert "coding-agent-api.service"
require_unit_inert "coding-agent-worker.service"

unit_roots=("/etc/systemd/system.control" "/run/systemd/system.control" "/run/systemd/transient" "/run/systemd/generator.early" "/etc/systemd/system" "/etc/systemd/system.attached" "/run/systemd/system" "/run/systemd/system.attached" "/run/systemd/generator" "/usr/local/lib/systemd/system" "/usr/lib/systemd/system" "/run/systemd/generator.late")
for unit_root in "${unit_roots[@]}"; do
  if [[ ! -e "${unit_root}" && ! -L "${unit_root}" ]]; then
    continue
  fi
  require_safe_directory "${unit_root}" "systemd unit search root"
  require_path_absent "${unit_root}/${LIFECYCLE_UNIT}" "network namespace lifecycle unit"
  require_path_absent "${unit_root}/${LIFECYCLE_UNIT}.d" "network namespace lifecycle drop-in"
  require_path_absent "${unit_root}/coding-agent-api.service.requires" "API requirement directory"
  require_path_absent "${unit_root}/coding-agent-worker.service.requires" "Worker requirement directory"
done
load_state="$(/usr/bin/systemctl show --property=LoadState --value "${LIFECYCLE_UNIT}")" \
  || fail "cannot establish current lifecycle unit load state"
[[ "${load_state}" == "not-found" ]] || fail "network namespace lifecycle unit is already known to systemd"

service_target="${UNIT_DIRECTORY}/${LIFECYCLE_UNIT}"
api_requires="${UNIT_DIRECTORY}/coding-agent-api.service.requires"
worker_requires="${UNIT_DIRECTORY}/coding-agent-worker.service.requires"
api_requirement="${api_requires}/${LIFECYCLE_UNIT}"
worker_requirement="${worker_requires}/${LIFECYCLE_UNIT}"
require_path_absent "${service_target}" "network namespace lifecycle unit target"
require_path_absent "${EXEC_DIRECTORY}" "network namespace executable directory"
require_path_absent "${INPUT_MANIFEST}" "network namespace input manifest"
require_path_absent "${TOPOLOGY_CONFIG_TARGET}" "network topology input target"
require_path_absent "${API_CONFIG_ROOT}" "API network namespace configuration directory"
require_path_absent "${WORKER_CONFIG_ROOT}" "Worker network namespace configuration directory"
require_path_absent "${api_requires}" "API requirement directory"
require_path_absent "${worker_requires}" "Worker requirement directory"
namespace_inventory="$(/usr/sbin/ip netns list)" || fail "cannot enumerate pre-existing named network namespaces"
for namespace in agent-api agent-worker; do
  require_path_absent "/run/netns/${namespace}" "pre-existing ${namespace} namespace path"
  while IFS=' ' read -r observed _; do
    [[ "${observed}" != "${namespace}" ]] || fail "pre-existing ${namespace} named namespace is not admissible"
  done <<< "${namespace_inventory}"
done

ensure_exact_directory "${EXEC_PARENT}" 755 "local libexec root"
ensure_exact_directory "${NETNS_CONFIG_ROOT}" 755 "network namespace configuration root"
/usr/bin/mkdir --mode=0755 -- "${EXEC_DIRECTORY}"
/usr/bin/mkdir --mode=0755 -- "${API_CONFIG_ROOT}"
/usr/bin/mkdir --mode=0755 -- "${WORKER_CONFIG_ROOT}"
/usr/bin/mkdir --mode=0755 -- "${api_requires}"
/usr/bin/mkdir --mode=0755 -- "${worker_requires}"
require_exact_directory "${EXEC_DIRECTORY}" 755 "network namespace executable directory"
require_exact_directory "${API_CONFIG_ROOT}" 755 "API network namespace configuration directory"
require_exact_directory "${WORKER_CONFIG_ROOT}" 755 "Worker network namespace configuration directory"
require_exact_directory "${api_requires}" 755 "API requirement directory"
require_exact_directory "${worker_requires}" 755 "Worker requirement directory"

stage_paths=()
cleanup() {
  local stage_path
  for stage_path in "${stage_paths[@]}"; do
    /usr/bin/rm --force -- "${stage_path}" 2>/dev/null || true
  done
}
trap cleanup EXIT
service_stage="$(/usr/bin/mktemp "${UNIT_DIRECTORY}/.coding-agent-netns-unit.XXXXXX")" || fail "cannot stage lifecycle unit"
stage_paths+=("${service_stage}")
manager_stage="$(/usr/bin/mktemp "${EXEC_DIRECTORY}/.network-namespaces.XXXXXX")" || fail "cannot stage namespace manager"
stage_paths+=("${manager_stage}")
topology_manager_stage="$(/usr/bin/mktemp "${EXEC_DIRECTORY}/.network-topology.XXXXXX")" || fail "cannot stage topology manager"
stage_paths+=("${topology_manager_stage}")
manifest_stage="$(/usr/bin/mktemp "${CONFIG_ROOT}/.network-namespace-inputs.XXXXXX")" || fail "cannot stage input manifest"
stage_paths+=("${manifest_stage}")
api_resolv_stage="$(/usr/bin/mktemp "${API_CONFIG_ROOT}/.resolv.conf.XXXXXX")" || fail "cannot stage API resolver input"
stage_paths+=("${api_resolv_stage}")
api_hosts_stage="$(/usr/bin/mktemp "${API_CONFIG_ROOT}/.hosts.XXXXXX")" || fail "cannot stage API hosts input"
stage_paths+=("${api_hosts_stage}")
worker_resolv_stage="$(/usr/bin/mktemp "${WORKER_CONFIG_ROOT}/.resolv.conf.XXXXXX")" || fail "cannot stage Worker resolver input"
stage_paths+=("${worker_resolv_stage}")
worker_hosts_stage="$(/usr/bin/mktemp "${WORKER_CONFIG_ROOT}/.hosts.XXXXXX")" || fail "cannot stage Worker hosts input"
stage_paths+=("${worker_hosts_stage}")
topology_config_stage="$(/usr/bin/mktemp "${CONFIG_ROOT}/.network-topology.XXXXXX")" || fail "cannot stage network topology input"
stage_paths+=("${topology_config_stage}")

/usr/bin/install --owner=root --group=root --mode=0644 --no-target-directory -- "${service_source}" "${service_stage}"
/usr/bin/install --owner=root --group=root --mode=0755 --no-target-directory -- "${manager_source}" "${manager_stage}"
/usr/bin/install --owner=root --group=root --mode=0644 --no-target-directory -- "${topology_manager_source}" "${topology_manager_stage}"
/usr/bin/install --owner=root --group=root --mode=0644 --no-target-directory -- "${api_resolv_source}" "${api_resolv_stage}"
/usr/bin/install --owner=root --group=root --mode=0644 --no-target-directory -- "${api_hosts_source}" "${api_hosts_stage}"
/usr/bin/install --owner=root --group=root --mode=0644 --no-target-directory -- "${worker_resolv_source}" "${worker_resolv_stage}"
/usr/bin/install --owner=root --group=root --mode=0644 --no-target-directory -- "${worker_hosts_source}" "${worker_hosts_stage}"
/usr/bin/install --owner=root --group=root --mode=0600 --no-target-directory -- "${topology_config_source}" "${topology_config_stage}"
printf '%s  %s\n%s  %s\n%s  %s\n%s  %s\n%s  %s\n' \
  "${api_resolv_sha256}" "${API_CONFIG_ROOT}/resolv.conf" \
  "${api_hosts_sha256}" "${API_CONFIG_ROOT}/hosts" \
  "${worker_resolv_sha256}" "${WORKER_CONFIG_ROOT}/resolv.conf" \
  "${worker_hosts_sha256}" "${WORKER_CONFIG_ROOT}/hosts" \
  "${topology_config_sha256}" "${TOPOLOGY_CONFIG_TARGET}" > "${manifest_stage}"
/usr/bin/chmod 0600 "${manifest_stage}"
expected_manifest_sha256="$(sha256_file "${manifest_stage}")"

[[ "$(sha256_file "${service_stage}")" == "${EXPECTED_SERVICE_SHA256}" ]] || fail "staged lifecycle unit drifted"
[[ "$(sha256_file "${manager_stage}")" == "${EXPECTED_MANAGER_SHA256}" ]] || fail "staged namespace manager drifted"
[[ "$(sha256_file "${topology_manager_stage}")" == "${EXPECTED_TOPOLOGY_MANAGER_SHA256}" ]] || fail "staged topology manager drifted"
/usr/bin/ln --no-target-directory -- "${service_stage}" "${service_target}" || fail "cannot admit lifecycle unit without replacement"
/usr/bin/ln --no-target-directory -- "${manager_stage}" "${MANAGER_TARGET}" || fail "cannot admit namespace manager without replacement"
/usr/bin/ln --no-target-directory -- "${topology_manager_stage}" "${TOPOLOGY_MANAGER_TARGET}" || fail "cannot admit topology manager without replacement"
/usr/bin/ln --no-target-directory -- "${api_resolv_stage}" "${API_CONFIG_ROOT}/resolv.conf" || fail "cannot admit API resolver input without replacement"
/usr/bin/ln --no-target-directory -- "${api_hosts_stage}" "${API_CONFIG_ROOT}/hosts" || fail "cannot admit API hosts input without replacement"
/usr/bin/ln --no-target-directory -- "${worker_resolv_stage}" "${WORKER_CONFIG_ROOT}/resolv.conf" || fail "cannot admit Worker resolver input without replacement"
/usr/bin/ln --no-target-directory -- "${worker_hosts_stage}" "${WORKER_CONFIG_ROOT}/hosts" || fail "cannot admit Worker hosts input without replacement"
/usr/bin/ln --no-target-directory -- "${topology_config_stage}" "${TOPOLOGY_CONFIG_TARGET}" || fail "cannot admit network topology input without replacement"
/usr/bin/ln --no-target-directory -- "${manifest_stage}" "${INPUT_MANIFEST}" || fail "cannot admit input manifest without replacement"
/usr/bin/ln --symbolic --no-target-directory -- "../${LIFECYCLE_UNIT}" "${api_requirement}" || fail "cannot bind API unit to namespace lifecycle"
/usr/bin/ln --symbolic --no-target-directory -- "../${LIFECYCLE_UNIT}" "${worker_requirement}" || fail "cannot bind Worker unit to namespace lifecycle"
cleanup
trap - EXIT

require_exact_file "${service_target}" 644 "${EXPECTED_SERVICE_SHA256}" "installed lifecycle unit"
require_exact_file "${MANAGER_TARGET}" 755 "${EXPECTED_MANAGER_SHA256}" "installed namespace manager"
require_exact_file "${TOPOLOGY_MANAGER_TARGET}" 644 "${EXPECTED_TOPOLOGY_MANAGER_SHA256}" "installed topology manager"
require_exact_file "${API_CONFIG_ROOT}/resolv.conf" 644 "${api_resolv_sha256}" "installed API resolver input"
require_exact_file "${API_CONFIG_ROOT}/hosts" 644 "${api_hosts_sha256}" "installed API hosts input"
require_exact_file "${WORKER_CONFIG_ROOT}/resolv.conf" 644 "${worker_resolv_sha256}" "installed Worker resolver input"
require_exact_file "${WORKER_CONFIG_ROOT}/hosts" 644 "${worker_hosts_sha256}" "installed Worker hosts input"
require_exact_file "${TOPOLOGY_CONFIG_TARGET}" 600 "${topology_config_sha256}" "installed network topology input"
require_exact_file "${INPUT_MANIFEST}" 600 "${expected_manifest_sha256}" "installed network namespace input manifest"
/usr/bin/sha256sum --check --strict --status -- "${INPUT_MANIFEST}" || fail "installed network namespace input manifest does not verify"
[[ "$(/usr/bin/readlink -- "${api_requirement}")" == "../${LIFECYCLE_UNIT}" ]] || fail "API requirement link drifted"
[[ "$(/usr/bin/readlink -- "${worker_requirement}")" == "../${LIFECYCLE_UNIT}" ]] || fail "Worker requirement link drifted"

/usr/bin/systemctl daemon-reload || fail "systemd daemon-reload failed"
verify_output="$(/usr/bin/systemd-analyze verify "${service_target}" "${UNIT_DIRECTORY}/coding-agent-api.service" "${UNIT_DIRECTORY}/coding-agent-worker.service" 2>&1)" \
  || fail "systemd rejected the installed namespace lifecycle contract"
[[ -z "${verify_output}" ]] || fail "systemd verification emitted diagnostics"
require_unit_inert "coding-agent-api.service"
require_unit_inert "coding-agent-worker.service"
lifecycle_enabled_exit=0
lifecycle_enabled_state="$(/usr/bin/systemctl is-enabled "${LIFECYCLE_UNIT}" 2>/dev/null)" || lifecycle_enabled_exit=$?
[[ ${lifecycle_enabled_exit} == 0 && "${lifecycle_enabled_state}" == "enabled" ]]   || fail "lifecycle unit must be enabled only by the admitted role requirements"
lifecycle_wanted_by="$(/usr/bin/systemctl show --property=WantedBy --value "${LIFECYCLE_UNIT}")"   || fail "cannot inspect lifecycle WantedBy relationships"
[[ -z "${lifecycle_wanted_by}" ]] || fail "lifecycle unit must not be wanted by a boot target"
lifecycle_required_by="$(/usr/bin/systemctl show --property=RequiredBy --value "${LIFECYCLE_UNIT}")"   || fail "cannot inspect lifecycle RequiredBy relationships"
read -r -a lifecycle_required_by_units <<< "${lifecycle_required_by}"
found_api_required_by=0
found_worker_required_by=0
for required_by_unit in "${lifecycle_required_by_units[@]}"; do
  case "${required_by_unit}" in
    coding-agent-api.service) ((found_api_required_by += 1)) ;;
    coding-agent-worker.service) ((found_worker_required_by += 1)) ;;
    *) fail "lifecycle unit has an unreviewed RequiredBy relationship" ;;
  esac
done
[[ ${#lifecycle_required_by_units[@]} == 2 && ${found_api_required_by} == 1 && ${found_worker_required_by} == 1 ]]   || fail "lifecycle RequiredBy relationships differ from the admitted role pair"
lifecycle_active_exit=0
lifecycle_active_state="$(/usr/bin/systemctl is-active "${LIFECYCLE_UNIT}" 2>/dev/null)" || lifecycle_active_exit=$?
[[ ${lifecycle_active_exit} == 3 && "${lifecycle_active_state}" == "inactive" ]] || fail "lifecycle unit must remain inactive"
require_dependency "coding-agent-api.service" Requires "${LIFECYCLE_UNIT}"
require_dependency "coding-agent-worker.service" Requires "${LIFECYCLE_UNIT}"
require_dependency "coding-agent-api.service" After "${LIFECYCLE_UNIT}"
require_dependency "coding-agent-worker.service" After "${LIFECYCLE_UNIT}"

printf '{"schema":"coding-agent-local-network-namespace-installation/v1","status":"installed-inert-lifecycle","managerSha256":"%s","topologyManagerSha256":"%s","serviceSha256":"%s","apiResolvSha256":"%s","apiHostsSha256":"%s","workerResolvSha256":"%s","workerHostsSha256":"%s","topologyConfigSha256":"%s","apiRequired":true,"workerRequired":true,"unitFileState":"enabled","bootTargetWanted":false,"active":false,"namespaceMutation":"none","networkPolicyConfigured":false,"egressConfigured":false,"liveProductionAcceptance":"pending"}\n' \
  "${EXPECTED_MANAGER_SHA256}" "${EXPECTED_TOPOLOGY_MANAGER_SHA256}" "${EXPECTED_SERVICE_SHA256}" "${api_resolv_sha256}" "${api_hosts_sha256}" "${worker_resolv_sha256}" "${worker_hosts_sha256}" "${topology_config_sha256}"
