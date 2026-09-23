#!/usr/bin/env bash
set -Eeuo pipefail
export LC_ALL=C

readonly EXPECTED_API_UNIT_SHA256="c61baabb30bb64a5100805421bf65a9d71178562e54ecf7d8109174b645e246c"
readonly EXPECTED_WORKER_UNIT_SHA256="bae05b431d30de4f828bbe384bb6e29ddbcbd4b733e649f5a734ad182e9c4488"
readonly API_USER="coding-agent-api"
readonly API_GROUP="coding-agent-api"
readonly WORKER_USER="coding-agent-worker"
readonly WORKER_GROUP="coding-agent-worker"
readonly APP_PARENT="/opt/coding-agent"
readonly CONFIG_ROOT="/etc/coding-agent"
readonly API_CONFIG="/etc/coding-agent/api"
readonly WORKER_CONFIG="/etc/coding-agent/worker"
readonly STATE_ROOT="/var/lib/coding-agent"
readonly WORKSPACE_ROOT="/var/lib/coding-agent/workspaces"
readonly API_HOME="/var/lib/coding-agent/api"
readonly WORKER_HOME="/var/lib/coding-agent/worker"

fail() {
  printf 'Local service prerequisite installation failed: %s\n' "$*" >&2
  exit 1
}

[[ "$#" == "0" ]] || fail "this first-install entrypoint accepts no arguments"
[[ "$(/usr/bin/id -u)" == "0" ]] || fail "root is required for first-install prerequisites"
umask 0077

mode_is_private() {
  local mode="$1"
  (( (8#${mode} & 0022) == 0 ))
}

require_command() {
  local path="$1"
  local label="$2"
  [[ -f "${path}" && ! -L "${path}" && -x "${path}" ]] || fail "${label} is missing or unsafe"
  [[ "$(/usr/bin/stat --format='%u' -- "${path}")" == "0" ]] || fail "${label} must be root-owned"
  mode_is_private "$(/usr/bin/stat --format='%a' -- "${path}")" || fail "${label} must not be group/world writable"
}

require_exact_directory() {
  local path="$1"
  local uid="$2"
  local gid="$3"
  local mode="$4"
  local label="$5"
  [[ -d "${path}" && ! -L "${path}" ]] || fail "${label} must be a real directory"
  [[ "$(/usr/bin/stat --format='%u' -- "${path}")" == "${uid}" ]] || fail "${label} owner differs from the reviewed contract"
  [[ "$(/usr/bin/stat --format='%g' -- "${path}")" == "${gid}" ]] || fail "${label} group differs from the reviewed contract"
  [[ "$(/usr/bin/stat --format='%a' -- "${path}")" == "${mode}" ]] || fail "${label} mode differs from the reviewed contract"
}

sha256_file() {
  /usr/bin/sha256sum --binary -- "$1" | /usr/bin/cut --delimiter=' ' --fields=1
}

require_installed_unit() {
  local unit_name="$1"
  local expected_sha256="$2"
  local path="/etc/systemd/system/${unit_name}"
  [[ -f "${path}" && ! -L "${path}" ]] || fail "installed ${unit_name} must be a regular non-symlink file"
  [[ "$(/usr/bin/stat --format='%u:%g:%a:%h' -- "${path}")" == "0:0:644:1" ]] \
    || fail "installed ${unit_name} metadata differs from the reviewed contract"
  [[ "$(sha256_file "${path}")" == "${expected_sha256}" ]] \
    || fail "installed ${unit_name} SHA-256 differs from the reviewed contract"
}

require_unit_inert() {
  local unit_name="$1"
  local load_state
  local fragment_path
  local drop_in_paths
  local enabled_state
  local active_state
  load_state="$(/usr/bin/systemctl show --property=LoadState --value "${unit_name}")"
  fragment_path="$(/usr/bin/systemctl show --property=FragmentPath --value "${unit_name}")"
  drop_in_paths="$(/usr/bin/systemctl show --property=DropInPaths --value "${unit_name}")"
  enabled_state="$(/usr/bin/systemctl is-enabled "${unit_name}" 2>/dev/null || true)"
  active_state="$(/usr/bin/systemctl is-active "${unit_name}" 2>/dev/null || true)"
  [[ "${load_state}" == "loaded" ]] || fail "${unit_name} is not loaded"
  [[ "${fragment_path}" == "/etc/systemd/system/${unit_name}" ]] || fail "${unit_name} fragment path drifted"
  [[ -z "${drop_in_paths}" ]] || fail "${unit_name} has an effective drop-in"
  [[ "${enabled_state}" == "disabled" ]] || fail "${unit_name} must remain disabled"
  [[ "${active_state}" == "inactive" ]] || fail "${unit_name} must remain inactive"
}

require_identity_absent() {
  local name="$1"
  ! /usr/bin/getent passwd "${name}" >/dev/null || fail "user ${name} already exists; automatic adoption is forbidden"
  ! /usr/bin/getent group "${name}" >/dev/null || fail "group ${name} already exists; automatic adoption is forbidden"
}

require_path_absent() {
  local path="$1"
  [[ ! -e "${path}" && ! -L "${path}" ]] || fail "path ${path} already exists; replacement or merge is forbidden"
}

require_local_user() {
  local user="$1"
  local group="$2"
  local home="$3"
  local expected_comment="$4"
  local passwd_entry
  local group_entry
  local passwd_by_name
  local group_by_name
  local passwd_by_uid
  local group_by_gid
  local observed_name
  local passwd_marker
  local uid
  local gid
  local gecos
  local observed_home
  local shell
  local passwd_extra
  local group_name
  local group_marker
  local group_gid
  local members
  local group_extra
  local status_name
  local status_state
  local status_details
  passwd_entry="$(/usr/bin/getent -s files passwd "${user}")" || fail "local user ${user} is missing"
  group_entry="$(/usr/bin/getent -s files group "${group}")" || fail "local group ${group} is missing"
  [[ "${passwd_entry}" != *$'\n'* && "${group_entry}" != *$'\n'* ]] \
    || fail "local identity files contain duplicate names"
  IFS=: read -r observed_name passwd_marker uid gid gecos observed_home shell passwd_extra <<<"${passwd_entry}"
  IFS=: read -r group_name group_marker group_gid members group_extra <<<"${group_entry}"
  [[ "${observed_name}" == "${user}" && "${group_name}" == "${group}" ]] || fail "local identity name drifted"
  [[ "${passwd_marker}" == "x" && "${group_marker}" == "x" && -z "${passwd_extra}" && -z "${group_extra}" ]] \
    || fail "local identity files have unexpected fields"
  [[ "${uid}" =~ ^[1-9][0-9]*$ && "${gid}" =~ ^[1-9][0-9]*$ && "${group_gid}" == "${gid}" ]] \
    || fail "local identity numeric values are invalid"
  [[ "${gecos}" == "${expected_comment}" && "${observed_home}" == "${home}" && "${shell}" == "/usr/sbin/nologin" ]] \
    || fail "local user comment, home or shell differs from the reviewed contract"
  [[ -z "${members}" ]] || fail "local role group must not contain supplementary members"
  passwd_by_name="$(/usr/bin/getent passwd "${user}")" || fail "NSS user ${user} is missing"
  group_by_name="$(/usr/bin/getent group "${group}")" || fail "NSS group ${group} is missing"
  passwd_by_uid="$(/usr/bin/getent passwd "${uid}")" || fail "numeric UID ${uid} is not resolvable"
  group_by_gid="$(/usr/bin/getent group "${gid}")" || fail "numeric GID ${gid} is not resolvable"
  [[ "${passwd_by_name}" == "${passwd_entry}" && "${passwd_by_uid}" == "${passwd_entry}" ]] \
    || fail "NSS user lookup is ambiguous or differs from the local identity"
  [[ "${group_by_name}" == "${group_entry}" && "${group_by_gid}" == "${group_entry}" ]] \
    || fail "NSS group lookup is ambiguous or differs from the local identity"
  [[ "$(/usr/bin/id -u "${user}")" == "${uid}" && "$(/usr/bin/id -g "${user}")" == "${gid}" ]] \
    || fail "NSS identity differs from the local files identity"
  [[ "$(/usr/bin/id -G "${user}")" == "${gid}" ]] || fail "local service identity has supplementary groups"
  read -r status_name status_state status_details <<<"$(/usr/bin/passwd --status "${user}")"
  [[ "${status_name}" == "${user}" && "${status_state}" == "L" && -n "${status_details}" ]] \
    || fail "local service identity is not password-locked"
  [[ ! -e "${home}" && ! -L "${home}" ]] || fail "service home must remain absent until systemd StateDirectory admission"
}

for command_path in \
  /usr/sbin/groupadd /usr/sbin/useradd /usr/sbin/nologin \
  /usr/bin/passwd /usr/bin/getent /usr/bin/id /usr/bin/stat \
  /usr/bin/sha256sum /usr/bin/cut /usr/bin/systemctl /usr/bin/mkdir /usr/bin/chown; do
  require_command "${command_path}" "required prerequisite command"
done

require_exact_directory /opt 0 0 755 "application parent ancestor"
require_exact_directory /etc 0 0 755 "configuration ancestor"
require_exact_directory /var/lib 0 0 755 "state ancestor"
require_installed_unit "coding-agent-api.service" "${EXPECTED_API_UNIT_SHA256}"
require_installed_unit "coding-agent-worker.service" "${EXPECTED_WORKER_UNIT_SHA256}"
require_unit_inert "coding-agent-api.service"
require_unit_inert "coding-agent-worker.service"
require_identity_absent "${API_USER}"
require_identity_absent "${WORKER_USER}"
require_path_absent "${APP_PARENT}"
require_path_absent "${CONFIG_ROOT}"
require_path_absent "${STATE_ROOT}"

/usr/sbin/groupadd --system -- "${API_GROUP}"
/usr/sbin/groupadd --system -- "${WORKER_GROUP}"
/usr/sbin/useradd --system --gid "${API_GROUP}" --home-dir "${API_HOME}" --no-create-home --shell /usr/sbin/nologin --comment "Coding Agent local API" -- "${API_USER}"
/usr/sbin/useradd --system --gid "${WORKER_GROUP}" --home-dir "${WORKER_HOME}" --no-create-home --shell /usr/sbin/nologin --comment "Coding Agent local Worker" -- "${WORKER_USER}"
/usr/bin/passwd --lock "${API_USER}" >/dev/null
/usr/bin/passwd --lock "${WORKER_USER}" >/dev/null

/usr/bin/mkdir --mode=0755 -- "${APP_PARENT}"
/usr/bin/mkdir --mode=0755 -- "${CONFIG_ROOT}"
/usr/bin/mkdir --mode=0700 -- "${API_CONFIG}"
/usr/bin/mkdir --mode=0700 -- "${WORKER_CONFIG}"
/usr/bin/mkdir --mode=0755 -- "${STATE_ROOT}"
/usr/bin/mkdir --mode=0700 -- "${WORKSPACE_ROOT}"

require_local_user "${API_USER}" "${API_GROUP}" "${API_HOME}" "Coding Agent local API"
require_local_user "${WORKER_USER}" "${WORKER_GROUP}" "${WORKER_HOME}" "Coding Agent local Worker"
api_uid="$(/usr/bin/id -u "${API_USER}")"
api_gid="$(/usr/bin/id -g "${API_USER}")"
worker_uid="$(/usr/bin/id -u "${WORKER_USER}")"
worker_gid="$(/usr/bin/id -g "${WORKER_USER}")"
[[ "${api_uid}" != "${worker_uid}" && "${api_gid}" != "${worker_gid}" ]] \
  || fail "API and Worker identities must remain numerically distinct"

/usr/bin/chown -- "${worker_uid}:${worker_gid}" "${WORKSPACE_ROOT}"
require_exact_directory "${APP_PARENT}" 0 0 755 "application parent"
require_exact_directory "${CONFIG_ROOT}" 0 0 755 "configuration root"
require_exact_directory "${API_CONFIG}" 0 0 700 "API configuration root"
require_exact_directory "${WORKER_CONFIG}" 0 0 700 "Worker configuration root"
require_exact_directory "${STATE_ROOT}" 0 0 755 "state root"
require_exact_directory "${WORKSPACE_ROOT}" "${worker_uid}" "${worker_gid}" 700 "Worker workspace root"
require_unit_inert "coding-agent-api.service"
require_unit_inert "coding-agent-worker.service"

printf '{"schema":"coding-agent-local-service-prerequisites/v1","status":"installed-inert-prerequisites","apiUid":%s,"apiGid":%s,"workerUid":%s,"workerGid":%s,"serviceMutation":"none","namespaceMutation":"none","credentialMutation":"none","liveProductionAcceptance":"pending"}\n' \
  "${api_uid}" "${api_gid}" "${worker_uid}" "${worker_gid}"
