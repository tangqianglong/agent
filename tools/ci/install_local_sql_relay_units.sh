#!/usr/bin/env bash
set -Eeuo pipefail
export LC_ALL=C

readonly EXPECTED_RENDERER_SHA256="b1d7e5e93d519568afc6930da6a52e264bf40ebb41604e835250535a26634eb2"
readonly EXPECTED_API_UNIT_SHA256="c61baabb30bb64a5100805421bf65a9d71178562e54ecf7d8109174b645e246c"
readonly EXPECTED_WORKER_UNIT_SHA256="bae05b431d30de4f828bbe384bb6e29ddbcbd4b733e649f5a734ad182e9c4488"
readonly EXPECTED_NETWORK_LIFECYCLE_UNIT_SHA256="e5c176dcd3eae8cff905cefe01d961a2836254aab382fadbdb211b515343737b"
readonly UNIT_DIRECTORY="/etc/systemd/system"
readonly CONFIG_DIRECTORY="/etc/coding-agent"
readonly TOPOLOGY_CONFIG="/etc/coding-agent/network-topology.json"
readonly PROXY_MANIFEST_TARGET="/etc/coding-agent/sql-relay-proxyd.sha256"
readonly SOCKET_PROXYD="/usr/lib/systemd/systemd-socket-proxyd"
readonly MAX_INPUT_BYTES="32768"
readonly MAX_RENDER_RECEIPT_BYTES="4096"

fail() {
  printf 'Local SQL relay installation failed: %s\n' "$*" >&2
  exit 1
}

if (( $# != 5 )); then
  fail "usage: $0 RELAY_STAGING_DIRECTORY RELAY_INPUT RELAY_INPUT_SHA256 TOPOLOGY_SHA256 RENDERER"
fi

[[ "$(/usr/bin/id -u)" == "0" ]] || fail "root is required for first-install SQL relay admission"
umask 0077

sha256_file() {
  /usr/bin/sha256sum --binary -- "$1" | /usr/bin/cut --delimiter=' ' --fields=1
}

require_sha256() {
  local value="$1"
  local label="$2"
  [[ "${value}" =~ ^[0-9a-f]{64}$ ]] || fail "${label} must be a lowercase SHA-256"
}

mode_is_private() {
  local mode="$1"
  (( (8#${mode} & 0022) == 0 ))
}

require_safe_directory() {
  local path="$1"
  local label="$2"
  [[ -d "${path}" && ! -L "${path}" ]] || fail "${label} must be a real directory"
  [[ "$(/usr/bin/stat --format='%u:%g' -- "${path}")" == "0:0" ]] || fail "${label} must be root-owned"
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

require_safe_file() {
  local path="$1"
  local label="$2"
  local expected_mode="${3:-}"
  local size
  [[ -f "${path}" && ! -L "${path}" ]] || fail "${label} must be a regular non-symlink file"
  [[ "$(/usr/bin/stat --format='%u:%g' -- "${path}")" == "0:0" ]] || fail "${label} must be root-owned"
  [[ "$(/usr/bin/stat --format='%h' -- "${path}")" == "1" ]] || fail "${label} must not be hard-linked"
  if [[ -n "${expected_mode}" ]]; then
    [[ "$(/usr/bin/stat --format='%a' -- "${path}")" == "${expected_mode}" ]] \
      || fail "${label} mode differs from the reviewed contract"
  else
    mode_is_private "$(/usr/bin/stat --format='%a' -- "${path}")" \
      || fail "${label} must not be group/world writable"
  fi
  size="$(/usr/bin/stat --format='%s' -- "${path}")"
  (( size > 0 && size <= MAX_INPUT_BYTES )) || fail "${label} size is outside the reviewed bound"
}

require_exact_file() {
  local path="$1"
  local mode="$2"
  local expected_sha256="$3"
  local label="$4"
  require_safe_file "${path}" "${label}" "${mode}"
  [[ "$(sha256_file "${path}")" == "${expected_sha256}" ]] || fail "${label} SHA-256 mismatch"
}

require_safe_command() {
  local path="$1"
  local label="$2"
  local resolved
  [[ -e "${path}" && -x "${path}" ]] || fail "${label} is missing or not executable"
  resolved="$(/usr/bin/readlink --canonicalize-existing -- "${path}")" || fail "${label} cannot be resolved"
  [[ -f "${resolved}" && ! -L "${resolved}" && -x "${resolved}" ]] || fail "${label} target is unsafe"
  [[ "$(/usr/bin/stat --format='%u:%g' -- "${resolved}")" == "0:0" ]] || fail "${label} target must be root-owned"
  mode_is_private "$(/usr/bin/stat --format='%a' -- "${resolved}")" || fail "${label} target must not be group/world writable"
}

require_exact_executable() {
  local path="$1"
  local label="$2"
  local resolved
  require_safe_command "${path}" "${label}"
  resolved="$(/usr/bin/readlink --canonicalize-existing -- "${path}")" || fail "${label} cannot be resolved"
  [[ "${resolved}" == "${path}" && ! -L "${path}" ]] || fail "${label} must be the exact non-symlink path"
}

require_path_absent() {
  local path="$1"
  local label="$2"
  [[ ! -e "${path}" && ! -L "${path}" ]] || fail "refusing to replace ${label}"
}

require_unit_inactive() {
  local unit_name="$1"
  local active_exit=0
  local active_state
  active_state="$(/usr/bin/systemctl is-active "${unit_name}" 2>/dev/null)" || active_exit=$?
  [[ ${active_exit} == 3 && "${active_state}" == "inactive" ]] || fail "${unit_name} must remain inactive"
}

require_unit_static() {
  local unit_name="$1"
  local enabled_exit=0
  local enabled_state
  local unit_file_state
  enabled_state="$(/usr/bin/systemctl is-enabled "${unit_name}" 2>/dev/null)" || enabled_exit=$?
  [[ ( ${enabled_exit} == 0 || ${enabled_exit} == 1 ) && "${enabled_state}" == "static" ]] \
    || fail "${unit_name} must remain static and non-enabled"
  unit_file_state="$(/usr/bin/systemctl show --property=UnitFileState --value "${unit_name}")" \
    || fail "cannot inspect ${unit_name} UnitFileState"
  [[ "${unit_file_state}" == "static" ]] || fail "${unit_name} UnitFileState must be static"
}

require_dependency() {
  local unit_name="$1"
  local property="$2"
  local expected="$3"
  local values
  local value
  values="$(/usr/bin/systemctl show --property="${property}" --value "${unit_name}")" \
    || fail "cannot inspect ${unit_name} ${property}"
  for value in ${values}; do
    [[ "${value}" != "${expected}" ]] || return 0
  done
  fail "${unit_name} ${property} does not contain ${expected}"
}

staging="$(/usr/bin/realpath --canonicalize-existing -- "$1")" || fail "cannot resolve SQL relay staging directory"
relay_input="$(/usr/bin/realpath --canonicalize-existing -- "$2")" || fail "cannot resolve SQL relay input"
relay_input_sha256="$3"
topology_sha256="$4"
renderer="$(/usr/bin/realpath --canonicalize-existing -- "$5")" || fail "cannot resolve SQL relay renderer"
require_sha256 "${relay_input_sha256}" "SQL relay input SHA-256"
require_sha256 "${topology_sha256}" "network topology SHA-256"
require_safe_directory "${staging}" "SQL relay staging directory"
require_safe_file "${relay_input}" "SQL relay input" 600
require_safe_file "${renderer}" "SQL relay renderer"
[[ "$(sha256_file "${relay_input}")" == "${relay_input_sha256}" ]] || fail "SQL relay input SHA-256 mismatch"
[[ "$(sha256_file "${renderer}")" == "${EXPECTED_RENDERER_SHA256}" ]] || fail "SQL relay renderer differs from the reviewed SHA-256"

require_safe_directory "${UNIT_DIRECTORY}" "systemd installation directory"
require_safe_directory "${CONFIG_DIRECTORY}" "coding-agent configuration directory"
require_exact_file "${TOPOLOGY_CONFIG}" 600 "${topology_sha256}" "installed network topology input"
require_exact_file "${UNIT_DIRECTORY}/coding-agent-api.service" 644 "${EXPECTED_API_UNIT_SHA256}" "installed API unit"
require_exact_file "${UNIT_DIRECTORY}/coding-agent-worker.service" 644 "${EXPECTED_WORKER_UNIT_SHA256}" "installed Worker unit"
require_exact_file "${UNIT_DIRECTORY}/coding-agent-network-namespaces.service" 644 "${EXPECTED_NETWORK_LIFECYCLE_UNIT_SHA256}" "installed network namespace lifecycle unit"
require_unit_inactive "coding-agent-api.service"
require_unit_inactive "coding-agent-worker.service"
require_unit_inactive "coding-agent-network-namespaces.service"
require_safe_command "/usr/bin/python3" "Python 3"
require_exact_executable "${SOCKET_PROXYD}" "systemd-socket-proxyd"

readonly -a ARTIFACT_NAMES=(
  "coding-agent-api-sql-relay.socket"
  "coding-agent-api-sql-relay.service"
  "coding-agent-worker-sql-relay.socket"
  "coding-agent-worker-sql-relay.service"
  "sql-relay-proxyd.sha256"
)
shopt -s dotglob nullglob
entries=("${staging}"/*)
(( ${#entries[@]} == ${#ARTIFACT_NAMES[@]} )) || fail "SQL relay staging directory must contain only the five reviewed artifacts"
for artifact_name in "${ARTIFACT_NAMES[@]}"; do
  require_safe_file "${staging}/${artifact_name}" "staged ${artifact_name}"
done
for entry in "${entries[@]}"; do
  entry_name="$(/usr/bin/basename -- "${entry}")"
  found=0
  for artifact_name in "${ARTIFACT_NAMES[@]}"; do
    if [[ "${entry_name}" == "${artifact_name}" ]]; then
      found=1
      break
    fi
  done
  (( found == 1 )) || fail "SQL relay staging directory contains an unreviewed artifact"
done

render_directory=""
rendered_paths=()
cleanup_render() {
  local rendered_path
  local cleanup_failed=0
  for rendered_path in "${rendered_paths[@]}"; do
    if [[ ! -e "${rendered_path}" && ! -L "${rendered_path}" ]]; then
      continue
    fi
    if ! /usr/bin/rm --force -- "${rendered_path}"; then
      printf 'Local SQL relay installation could not remove render staging path %s; manual recovery is required.\n' \
        "${rendered_path}" >&2
      cleanup_failed=1
    fi
  done
  if [[ -n "${render_directory}" && ( -e "${render_directory}" || -L "${render_directory}" ) ]]; then
    if ! /usr/bin/rmdir -- "${render_directory}"; then
      printf 'Local SQL relay installation could not remove render staging directory %s; manual recovery is required.\n' \
        "${render_directory}" >&2
      cleanup_failed=1
    fi
  fi
  return "${cleanup_failed}"
}
cleanup_render_on_exit() {
  local exit_code=$?
  trap - EXIT HUP INT TERM
  cleanup_render || true
  exit "${exit_code}"
}
trap cleanup_render_on_exit EXIT
trap 'exit 1' HUP INT TERM
render_directory="$(/usr/bin/mktemp --directory /run/coding-agent-sql-relay-render.XXXXXX)" \
  || fail "cannot create private SQL relay render staging"
for artifact_name in "${ARTIFACT_NAMES[@]}"; do
  rendered_path="${render_directory}/${artifact_name}"
  rendered_paths+=("${rendered_path}")
  /usr/bin/python3 -B "${renderer}" \
    --topology "${TOPOLOGY_CONFIG}" \
    --relay-input "${relay_input}" \
    --artifact "${artifact_name}" > "${rendered_path}" \
    || fail "reviewed renderer rejected ${artifact_name}"
  /usr/bin/cmp --silent -- "${rendered_path}" "${staging}/${artifact_name}" \
    || fail "staged ${artifact_name} differs from the reviewed renderer output"
done
render_receipt="$(/usr/bin/python3 -B "${renderer}" --topology "${TOPOLOGY_CONFIG}" --relay-input "${relay_input}")" \
  || fail "reviewed renderer rejected the deployment inputs"
(( ${#render_receipt} > 0 && ${#render_receipt} <= MAX_RENDER_RECEIPT_BYTES )) \
  || fail "SQL relay render receipt size is outside the reviewed bound"
[[ "${render_receipt}" != *$'\n'* && "${render_receipt}" != *$'\r'* ]] \
  || fail "SQL relay render receipt must be one canonical line"
[[ "${render_receipt}" == '{"artifactSha256":'* && "${render_receipt}" == *'"schema":"coding-agent-local-sql-relay-render/v1","socketProxydSha256":'* ]] \
  || fail "SQL relay render receipt is not the reviewed success schema"
/usr/bin/sha256sum --check --strict --status -- "${staging}/sql-relay-proxyd.sha256" \
  || fail "staged proxy manifest does not verify the installed systemd-socket-proxyd"

unit_names=(
  "coding-agent-api-sql-relay.socket"
  "coding-agent-api-sql-relay.service"
  "coding-agent-worker-sql-relay.socket"
  "coding-agent-worker-sql-relay.service"
)
unit_roots=("/etc/systemd/system.control" "/run/systemd/system.control" "/run/systemd/transient" "/run/systemd/generator.early" "/etc/systemd/system" "/etc/systemd/system.attached" "/run/systemd/system" "/run/systemd/system.attached" "/run/systemd/generator" "/usr/local/lib/systemd/system" "/usr/lib/systemd/system" "/run/systemd/generator.late")
for unit_name in "${unit_names[@]}"; do
  unit_type="${unit_name##*.}"
  role="${unit_name#coding-agent-}"
  role="${role%%-sql-relay.*}"
  dropin_directories=(
    "${unit_name}.d"
    "coding-agent-${role}-sql-.${unit_type}.d"
    "coding-agent-${role}-.${unit_type}.d"
    "coding-agent-.${unit_type}.d"
    "coding-.${unit_type}.d"
    "${unit_type}.d"
  )
  for unit_root in "${unit_roots[@]}"; do
    if [[ ! -e "${unit_root}" && ! -L "${unit_root}" ]]; then
      continue
    fi
    require_safe_directory "${unit_root}" "systemd unit search root"
    require_path_absent "${unit_root}/${unit_name}" "pre-existing SQL relay unit"
    for dropin_directory in "${dropin_directories[@]}"; do
      require_path_absent "${unit_root}/${dropin_directory}" "applicable SQL relay unit drop-in"
    done
    [[ -z "$(/usr/bin/find "${unit_root}" -mindepth 2 -maxdepth 2 -name "${unit_name}" -print -quit)" ]] \
      || fail "refusing a pre-existing SQL relay alias or dependency link"
  done
  load_state="$(/usr/bin/systemctl show --property=LoadState --value "${unit_name}")" \
    || fail "cannot establish current SQL relay unit load state"
  [[ "${load_state}" == "not-found" ]] || fail "SQL relay unit name is already known to systemd"
done

for role in api worker; do
  role_dropin_name="coding-agent-${role}.service.d"
  for unit_root in "${unit_roots[@]}"; do
    if [[ ! -e "${unit_root}" && ! -L "${unit_root}" ]]; then
      continue
    fi
    require_path_absent "${unit_root}/${role_dropin_name}" "pre-existing ${role} role service drop-in directory"
  done
done
require_path_absent "${PROXY_MANIFEST_TARGET}" "SQL relay proxy manifest"

install_directory=""
install_paths=()
admitted_hard_link_sources=()
admitted_hard_link_targets=()
admitted_hard_link_labels=()
created_directory_paths=()
created_directory_identities=()
created_directory_labels=()
daemon_reload_attempted=0
install_committed=0

cleanup_install() {
  local install_path
  local cleanup_failed=0
  for install_path in "${install_paths[@]}"; do
    if [[ ! -e "${install_path}" && ! -L "${install_path}" ]]; then
      continue
    fi
    if ! /usr/bin/rm --force -- "${install_path}"; then
      printf 'Local SQL relay installation could not remove install staging path %s; manual recovery is required.\n' \
        "${install_path}" >&2
      cleanup_failed=1
    fi
  done
  if [[ -n "${install_directory}" && ( -e "${install_directory}" || -L "${install_directory}" ) ]]; then
    if ! /usr/bin/rmdir -- "${install_directory}"; then
      printf 'Local SQL relay installation could not remove install staging directory %s; manual recovery is required.\n' \
        "${install_directory}" >&2
      cleanup_failed=1
    fi
  fi
  return "${cleanup_failed}"
}

create_tracked_exact_directory() {
  local path="$1"
  local mode="$2"
  local label="$3"
  local identity
  local index

  /usr/bin/mkdir --mode="${mode}" -- "${path}" || fail "cannot create ${label}"
  created_directory_paths+=("${path}")
  created_directory_identities+=("")
  created_directory_labels+=("${label}")
  index=$((${#created_directory_paths[@]} - 1))
  identity="$(/usr/bin/stat --format='%d:%i' -- "${path}")" || fail "cannot record ${label} identity"
  created_directory_identities[${index}]="${identity}"
  require_exact_directory "${path}" "${mode}" "${label}"
}

admit_hard_link() {
  local source="$1"
  local target="$2"
  local label="$3"

  /usr/bin/ln --no-target-directory -- "${source}" "${target}" \
    || fail "cannot admit ${label} without replacement"
  admitted_hard_link_sources+=("${source}")
  admitted_hard_link_targets+=("${target}")
  admitted_hard_link_labels+=("${label}")
  [[ -f "${target}" && ! -L "${target}" && "${target}" -ef "${source}" ]] \
    || fail "admitted ${label} identity drifted"
}

rollback_admitted_hard_link() {
  local source="$1"
  local target="$2"
  local label="$3"

  if [[ ! -e "${target}" && ! -L "${target}" ]]; then
    return 0
  fi
  if [[ ! -f "${target}" || -L "${target}" || ! "${target}" -ef "${source}" ]]; then
    printf 'Local SQL relay installation rollback refused %s identity drift; manual recovery is required.\n' \
      "${label}" >&2
    return 1
  fi
  if ! /usr/bin/rm --force -- "${target}"; then
    printf 'Local SQL relay installation rollback could not remove admitted %s; manual recovery is required.\n' \
      "${label}" >&2
    return 1
  fi
}

rollback_created_directory() {
  local path="$1"
  local identity="$2"
  local label="$3"

  if [[ ! -e "${path}" && ! -L "${path}" ]]; then
    return 0
  fi
  if [[ ! -d "${path}" || -L "${path}" || -z "${identity}" ]]; then
    printf 'Local SQL relay installation rollback refused %s identity drift; manual recovery is required.\n' \
      "${label}" >&2
    return 1
  fi
  if [[ "$(/usr/bin/stat --format='%d:%i' -- "${path}")" != "${identity}" ]]; then
    printf 'Local SQL relay installation rollback refused %s inode drift; manual recovery is required.\n' \
      "${label}" >&2
    return 1
  fi
  if ! /usr/bin/rmdir -- "${path}"; then
    printf 'Local SQL relay installation rollback could not remove empty %s; manual recovery is required.\n' \
      "${label}" >&2
    return 1
  fi
}

cleanup_on_exit() {
  local exit_code=$?
  local rollback_failed=0
  local index
  trap - EXIT HUP INT TERM

  if (( exit_code != 0 && install_committed == 0 )); then
    for ((index=${#admitted_hard_link_targets[@]} - 1; index >= 0; index--)); do
      rollback_admitted_hard_link \
        "${admitted_hard_link_sources[${index}]}" \
        "${admitted_hard_link_targets[${index}]}" \
        "${admitted_hard_link_labels[${index}]}" || rollback_failed=1
    done
    if (( rollback_failed == 0 )); then
      cleanup_install || rollback_failed=1
    fi
    if (( rollback_failed == 0 )); then
      for ((index=${#created_directory_paths[@]} - 1; index >= 0; index--)); do
        rollback_created_directory \
          "${created_directory_paths[${index}]}" \
          "${created_directory_identities[${index}]}" \
          "${created_directory_labels[${index}]}" || rollback_failed=1
      done
    fi
    if (( daemon_reload_attempted == 1 && rollback_failed == 0 )); then
      if ! /usr/bin/systemctl daemon-reload; then
        printf 'Local SQL relay installation rollback could not reload systemd; manual recovery is required.\n' >&2
        rollback_failed=1
      fi
    fi
    if (( rollback_failed == 0 )); then
      cleanup_render || rollback_failed=1
    fi
  fi

  if (( rollback_failed == 1 )); then
    printf 'Local SQL relay installation failed closed with incomplete automatic rollback.\n' >&2
  fi
  exit "${exit_code}"
}
trap cleanup_on_exit EXIT

install_directory="$(/usr/bin/mktemp --directory "${UNIT_DIRECTORY}/.coding-agent-sql-relay-install.XXXXXX")" \
  || fail "cannot create private SQL relay installation staging"
for artifact_name in "${ARTIFACT_NAMES[@]:0:4}"; do
  install_path="${install_directory}/${artifact_name}"
  install_paths+=("${install_path}")
  /usr/bin/install --owner=root --group=root --mode=0644 --no-target-directory -- \
    "${staging}/${artifact_name}" "${install_path}" \
    || fail "cannot stage ${artifact_name} for installation"
  /usr/bin/cmp --silent -- "${install_path}" "${staging}/${artifact_name}" \
    || fail "installation staging drifted for ${artifact_name}"
done
manifest_stage="$(/usr/bin/mktemp "${CONFIG_DIRECTORY}/.sql-relay-proxyd.XXXXXX")" \
  || fail "cannot stage SQL relay proxy manifest"
install_paths+=("${manifest_stage}")
/usr/bin/install --owner=root --group=root --mode=0644 --no-target-directory -- \
  "${staging}/sql-relay-proxyd.sha256" "${manifest_stage}" \
  || fail "cannot stage SQL relay proxy manifest for installation"
/usr/bin/cmp --silent -- "${manifest_stage}" "${staging}/sql-relay-proxyd.sha256" \
  || fail "installation staging drifted for SQL relay proxy manifest"

api_dropin_directory="${UNIT_DIRECTORY}/coding-agent-api.service.d"
worker_dropin_directory="${UNIT_DIRECTORY}/coding-agent-worker.service.d"
create_tracked_exact_directory "${api_dropin_directory}" 755 "API SQL relay dependency drop-in directory"
create_tracked_exact_directory "${worker_dropin_directory}" 755 "Worker SQL relay dependency drop-in directory"
api_dropin_stage="${install_directory}/50-sql-relay-api.conf"
worker_dropin_stage="${install_directory}/50-sql-relay-worker.conf"
install_paths+=("${api_dropin_stage}" "${worker_dropin_stage}")
printf '[Unit]\nRequires=coding-agent-api-sql-relay.socket\nAfter=coding-agent-api-sql-relay.socket\n' > "${api_dropin_stage}"
printf '[Unit]\nRequires=coding-agent-worker-sql-relay.socket\nAfter=coding-agent-worker-sql-relay.socket\n' > "${worker_dropin_stage}"
/usr/bin/chown root:root "${api_dropin_stage}" "${worker_dropin_stage}"
/usr/bin/chmod 0644 "${api_dropin_stage}" "${worker_dropin_stage}"

admit_hard_link "${manifest_stage}" "${PROXY_MANIFEST_TARGET}" "SQL relay proxy manifest"
for artifact_name in "${ARTIFACT_NAMES[@]:0:4}"; do
  admit_hard_link \
    "${install_directory}/${artifact_name}" \
    "${UNIT_DIRECTORY}/${artifact_name}" \
    "${artifact_name}"
done
admit_hard_link \
  "${api_dropin_stage}" \
  "${api_dropin_directory}/50-sql-relay.conf" \
  "API SQL relay dependency drop-in"
admit_hard_link \
  "${worker_dropin_stage}" \
  "${worker_dropin_directory}/50-sql-relay.conf" \
  "Worker SQL relay dependency drop-in"

for artifact_name in "${ARTIFACT_NAMES[@]:0:4}"; do
  /usr/bin/cmp --silent -- "${UNIT_DIRECTORY}/${artifact_name}" "${staging}/${artifact_name}" \
    || fail "installed ${artifact_name} drifted"
done
/usr/bin/cmp --silent -- "${PROXY_MANIFEST_TARGET}" "${staging}/sql-relay-proxyd.sha256" \
  || fail "installed SQL relay proxy manifest drifted"

daemon_reload_attempted=1
/usr/bin/systemctl daemon-reload || fail "systemd daemon-reload failed"
verify_output="$(/usr/bin/systemd-analyze --recursive-errors=yes verify \
  "${UNIT_DIRECTORY}/coding-agent-api.service" \
  "${UNIT_DIRECTORY}/coding-agent-worker.service" \
  "${UNIT_DIRECTORY}/coding-agent-network-namespaces.service" \
  "${UNIT_DIRECTORY}/coding-agent-api-sql-relay.socket" \
  "${UNIT_DIRECTORY}/coding-agent-api-sql-relay.service" \
  "${UNIT_DIRECTORY}/coding-agent-worker-sql-relay.socket" \
  "${UNIT_DIRECTORY}/coding-agent-worker-sql-relay.service" 2>&1)" \
  || fail "systemd rejected the installed SQL relay contract"
[[ -z "${verify_output}" ]] || fail "systemd SQL relay verification emitted diagnostics"

require_unit_inactive "coding-agent-api.service"
require_unit_inactive "coding-agent-worker.service"
require_unit_inactive "coding-agent-network-namespaces.service"
for unit_name in "${unit_names[@]}"; do
  require_unit_static "${unit_name}"
  require_unit_inactive "${unit_name}"
done
require_dependency "coding-agent-api.service" Requires "coding-agent-api-sql-relay.socket"
require_dependency "coding-agent-api.service" After "coding-agent-api-sql-relay.socket"
require_dependency "coding-agent-worker.service" Requires "coding-agent-worker-sql-relay.socket"
require_dependency "coding-agent-worker.service" After "coding-agent-worker-sql-relay.socket"
require_dependency "coding-agent-api-sql-relay.socket" PartOf "coding-agent-api.service"
require_dependency "coding-agent-worker-sql-relay.socket" PartOf "coding-agent-worker.service"
require_dependency "coding-agent-api-sql-relay.service" PartOf "coding-agent-api.service"
require_dependency "coding-agent-worker-sql-relay.service" PartOf "coding-agent-worker.service"
/usr/bin/sha256sum --check --strict --status -- "${PROXY_MANIFEST_TARGET}" \
  || fail "installed SQL relay proxy manifest does not verify"

printf '{"schema":"coding-agent-local-sql-relay-installation/v1","status":"installed-inert-relays","relayInputSha256":"%s","topologySha256":"%s","apiSocketSha256":"%s","apiServiceSha256":"%s","workerSocketSha256":"%s","workerServiceSha256":"%s","proxyManifestSha256":"%s","roleDependencyDropIns":true,"unitFileState":"static","active":false,"startStopMutation":"none","rollbackOnFailure":true,"sqlConnectivity":"unverified","sqlTlsIdentity":"application-contract-pending","liveProductionAcceptance":"pending"}\n' \
  "${relay_input_sha256}" \
  "${topology_sha256}" \
  "$(sha256_file "${UNIT_DIRECTORY}/coding-agent-api-sql-relay.socket")" \
  "$(sha256_file "${UNIT_DIRECTORY}/coding-agent-api-sql-relay.service")" \
  "$(sha256_file "${UNIT_DIRECTORY}/coding-agent-worker-sql-relay.socket")" \
  "$(sha256_file "${UNIT_DIRECTORY}/coding-agent-worker-sql-relay.service")" \
  "$(sha256_file "${PROXY_MANIFEST_TARGET}")"
install_committed=1
trap - EXIT HUP INT TERM
cleanup_install || true
cleanup_render || true
