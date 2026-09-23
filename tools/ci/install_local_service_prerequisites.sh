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

capture_local_group_binding() {
  local group="$1"
  local output_variable="$2"
  local group_entry
  group_entry="$(/usr/bin/getent -s files group "${group}")" || fail "local group ${group} binding could not be captured"
  [[ "${group_entry}" != *$'\n'* ]] || fail "local group ${group} binding is ambiguous"
  printf -v "${output_variable}" '%s' "${group_entry}"
}

capture_local_user_binding() {
  local user="$1"
  local passwd_variable="$2"
  local shadow_variable="$3"
  local gid_variable="$4"
  local passwd_entry
  local shadow_entry
  local primary_gid
  passwd_entry="$(/usr/bin/getent -s files passwd "${user}")" || fail "local user ${user} passwd binding could not be captured"
  shadow_entry="$(/usr/bin/getent -s files shadow "${user}")" || fail "local user ${user} shadow binding could not be captured"
  primary_gid="$(/usr/bin/id -g "${user}")" || fail "local user ${user} primary group could not be captured"
  [[ "${passwd_entry}" != *$'\n'* && "${shadow_entry}" != *$'\n'* && "${primary_gid}" =~ ^[1-9][0-9]*$ ]] \
    || fail "local user ${user} binding is ambiguous or invalid"
  printf -v "${passwd_variable}" '%s' "${passwd_entry}"
  printf -v "${shadow_variable}" '%s' "${shadow_entry}"
  printf -v "${gid_variable}" '%s' "${primary_gid}"
}

rollback_created_directory() {
  local admitted="$1"
  local path="$2"
  local expected_identity="$3"
  local label="$4"
  local observed_identity
  (( admitted == 1 )) || return 0
  if [[ ! -e "${path}" && ! -L "${path}" ]]; then
    return 0
  fi
  if [[ -z "${expected_identity}" || ! -d "${path}" || -L "${path}" ]]; then
    printf 'Local service prerequisite rollback refused %s type drift; manual recovery is required.\n' "${label}" >&2
    return 1
  fi
  observed_identity="$(/usr/bin/stat --format='%d:%i' -- "${path}")" || {
    printf 'Local service prerequisite rollback could not inspect %s; manual recovery is required.\n' "${label}" >&2
    return 1
  }
  [[ "${observed_identity}" == "${expected_identity}" ]] || {
    printf 'Local service prerequisite rollback refused %s identity drift; manual recovery is required.\n' "${label}" >&2
    return 1
  }
  /usr/bin/rmdir -- "${path}" || {
    printf 'Local service prerequisite rollback could not remove empty %s; manual recovery is required.\n' "${label}" >&2
    return 1
  }
}

rollback_created_user() {
  local admitted="$1"
  local user="$2"
  local expected_passwd="$3"
  local expected_shadow="$4"
  local expected_gid="$5"
  local label="$6"
  local observed_passwd
  local observed_shadow
  local observed_groups
  local passwd_exit=0
  local shadow_exit=0
  (( admitted == 1 )) || return 0

  observed_passwd="$(/usr/bin/getent -s files passwd "${user}")" || passwd_exit=$?
  if (( passwd_exit == 2 )); then
    observed_shadow="$(/usr/bin/getent -s files shadow "${user}")" || shadow_exit=$?
    if (( shadow_exit == 2 )); then
      return 0
    fi
    printf 'Local service prerequisite rollback refused orphaned %s identity state; manual recovery is required.\n' "${label}" >&2
    return 1
  fi
  if (( passwd_exit != 0 )) || [[ -z "${expected_passwd}" || -z "${expected_shadow}" || ! "${expected_gid}" =~ ^[1-9][0-9]*$ ]]; then
    printf 'Local service prerequisite rollback could not bind %s; manual recovery is required.\n' "${label}" >&2
    return 1
  fi
  observed_shadow="$(/usr/bin/getent -s files shadow "${user}")" || {
    printf 'Local service prerequisite rollback could not inspect %s shadow state; manual recovery is required.\n' "${label}" >&2
    return 1
  }
  observed_groups="$(/usr/bin/id -G "${user}")" || {
    printf 'Local service prerequisite rollback could not inspect %s group membership; manual recovery is required.\n' "${label}" >&2
    return 1
  }
  [[ "${observed_passwd}" == "${expected_passwd}" && "${observed_shadow}" == "${expected_shadow}" ]] || {
    printf 'Local service prerequisite rollback refused %s identity drift; manual recovery is required.\n' "${label}" >&2
    return 1
  }
  [[ "${observed_groups}" == "${expected_gid}" ]] || {
    printf 'Local service prerequisite rollback refused %s supplementary-group drift; manual recovery is required.\n' "${label}" >&2
    return 1
  }
  /usr/sbin/userdel -- "${user}" || {
    printf 'Local service prerequisite rollback could not remove %s; manual recovery is required.\n' "${label}" >&2
    return 1
  }
  passwd_exit=0
  shadow_exit=0
  /usr/bin/getent -s files passwd "${user}" >/dev/null || passwd_exit=$?
  /usr/bin/getent -s files shadow "${user}" >/dev/null || shadow_exit=$?
  [[ ${passwd_exit} == 2 && ${shadow_exit} == 2 ]] || {
    printf 'Local service prerequisite rollback could not verify %s removal; manual recovery is required.\n' "${label}" >&2
    return 1
  }
}

rollback_created_group() {
  local admitted="$1"
  local group="$2"
  local expected_group="$3"
  local label="$4"
  local observed_group
  local group_exit=0
  (( admitted == 1 )) || return 0
  observed_group="$(/usr/bin/getent -s files group "${group}")" || group_exit=$?
  if (( group_exit == 2 )); then
    return 0
  fi
  if (( group_exit != 0 )) || [[ -z "${expected_group}" ]]; then
    printf 'Local service prerequisite rollback could not bind %s; manual recovery is required.\n' "${label}" >&2
    return 1
  fi
  [[ "${observed_group}" == "${expected_group}" ]] || {
    printf 'Local service prerequisite rollback refused %s identity drift; manual recovery is required.\n' "${label}" >&2
    return 1
  }
  /usr/sbin/groupdel -- "${group}" || {
    printf 'Local service prerequisite rollback could not remove %s; manual recovery is required.\n' "${label}" >&2
    return 1
  }
  group_exit=0
  /usr/bin/getent -s files group "${group}" >/dev/null || group_exit=$?
  [[ ${group_exit} == 2 ]] || {
    printf 'Local service prerequisite rollback could not verify %s removal; manual recovery is required.\n' "${label}" >&2
    return 1
  }
}

cleanup_on_exit() {
  local exit_code=$?
  local rollback_failed=0
  trap - EXIT HUP INT TERM
  if (( install_committed == 0 )); then
    if (( exit_code == 0 )); then
      exit_code=1
      printf 'Local service prerequisite installation exited before commit; rollback is required.\n' >&2
    fi
    rollback_created_directory "${workspace_root_admitted}" "${WORKSPACE_ROOT}" "${workspace_root_identity}" "Worker workspace root" || rollback_failed=1
    rollback_created_directory "${state_root_admitted}" "${STATE_ROOT}" "${state_root_identity}" "state root" || rollback_failed=1
    rollback_created_directory "${worker_config_admitted}" "${WORKER_CONFIG}" "${worker_config_identity}" "Worker configuration root" || rollback_failed=1
    rollback_created_directory "${api_config_admitted}" "${API_CONFIG}" "${api_config_identity}" "API configuration root" || rollback_failed=1
    rollback_created_directory "${config_root_admitted}" "${CONFIG_ROOT}" "${config_root_identity}" "configuration root" || rollback_failed=1
    rollback_created_directory "${app_parent_admitted}" "${APP_PARENT}" "${app_parent_identity}" "application parent" || rollback_failed=1
    rollback_created_user "${worker_user_admitted}" "${WORKER_USER}" "${worker_passwd_binding}" "${worker_shadow_binding}" "${worker_gid_binding}" "Worker user" || rollback_failed=1
    rollback_created_user "${api_user_admitted}" "${API_USER}" "${api_passwd_binding}" "${api_shadow_binding}" "${api_gid_binding}" "API user" || rollback_failed=1
    rollback_created_group "${worker_group_admitted}" "${WORKER_GROUP}" "${worker_group_binding}" "Worker group" || rollback_failed=1
    rollback_created_group "${api_group_admitted}" "${API_GROUP}" "${api_group_binding}" "API group" || rollback_failed=1
  fi
  if (( rollback_failed == 1 )); then
    printf 'Local service prerequisite installation failed closed with incomplete automatic rollback.\n' >&2
  fi
  exit "${exit_code}"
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
  /usr/sbin/groupadd /usr/sbin/groupdel /usr/sbin/useradd /usr/sbin/userdel /usr/sbin/nologin \
  /usr/bin/passwd /usr/bin/getent /usr/bin/id /usr/bin/stat \
  /usr/bin/sha256sum /usr/bin/cut /usr/bin/systemctl /usr/bin/mkdir /usr/bin/rmdir /usr/bin/chown; do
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

install_committed=0
api_group_admitted=0
worker_group_admitted=0
api_user_admitted=0
worker_user_admitted=0
app_parent_admitted=0
config_root_admitted=0
api_config_admitted=0
worker_config_admitted=0
state_root_admitted=0
workspace_root_admitted=0
api_group_binding=""
worker_group_binding=""
api_passwd_binding=""
api_shadow_binding=""
api_gid_binding=""
worker_passwd_binding=""
worker_shadow_binding=""
worker_gid_binding=""
app_parent_identity=""
config_root_identity=""
api_config_identity=""
worker_config_identity=""
state_root_identity=""
workspace_root_identity=""
trap cleanup_on_exit EXIT
trap 'exit 1' HUP INT TERM

/usr/sbin/groupadd --system -- "${API_GROUP}"
api_group_admitted=1
capture_local_group_binding "${API_GROUP}" api_group_binding
/usr/sbin/groupadd --system -- "${WORKER_GROUP}"
worker_group_admitted=1
capture_local_group_binding "${WORKER_GROUP}" worker_group_binding
/usr/sbin/useradd --system --gid "${API_GROUP}" --home-dir "${API_HOME}" --no-create-home --shell /usr/sbin/nologin --comment "Coding Agent local API" -- "${API_USER}"
api_user_admitted=1
capture_local_user_binding "${API_USER}" api_passwd_binding api_shadow_binding api_gid_binding
/usr/sbin/useradd --system --gid "${WORKER_GROUP}" --home-dir "${WORKER_HOME}" --no-create-home --shell /usr/sbin/nologin --comment "Coding Agent local Worker" -- "${WORKER_USER}"
worker_user_admitted=1
capture_local_user_binding "${WORKER_USER}" worker_passwd_binding worker_shadow_binding worker_gid_binding
/usr/bin/passwd --lock "${API_USER}" >/dev/null
capture_local_user_binding "${API_USER}" api_passwd_binding api_shadow_binding api_gid_binding
/usr/bin/passwd --lock "${WORKER_USER}" >/dev/null
capture_local_user_binding "${WORKER_USER}" worker_passwd_binding worker_shadow_binding worker_gid_binding

/usr/bin/mkdir --mode=0755 -- "${APP_PARENT}"
app_parent_admitted=1
app_parent_identity="$(/usr/bin/stat --format='%d:%i' -- "${APP_PARENT}")" || fail "application parent identity could not be captured"
/usr/bin/mkdir --mode=0755 -- "${CONFIG_ROOT}"
config_root_admitted=1
config_root_identity="$(/usr/bin/stat --format='%d:%i' -- "${CONFIG_ROOT}")" || fail "configuration root identity could not be captured"
/usr/bin/mkdir --mode=0700 -- "${API_CONFIG}"
api_config_admitted=1
api_config_identity="$(/usr/bin/stat --format='%d:%i' -- "${API_CONFIG}")" || fail "API configuration root identity could not be captured"
/usr/bin/mkdir --mode=0700 -- "${WORKER_CONFIG}"
worker_config_admitted=1
worker_config_identity="$(/usr/bin/stat --format='%d:%i' -- "${WORKER_CONFIG}")" || fail "Worker configuration root identity could not be captured"
/usr/bin/mkdir --mode=0755 -- "${STATE_ROOT}"
state_root_admitted=1
state_root_identity="$(/usr/bin/stat --format='%d:%i' -- "${STATE_ROOT}")" || fail "state root identity could not be captured"
/usr/bin/mkdir --mode=0700 -- "${WORKSPACE_ROOT}"
workspace_root_admitted=1
workspace_root_identity="$(/usr/bin/stat --format='%d:%i' -- "${WORKSPACE_ROOT}")" || fail "Worker workspace root identity could not be captured"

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

printf '{"schema":"coding-agent-local-service-prerequisites/v1","status":"installed-inert-prerequisites","apiUid":%s,"apiGid":%s,"workerUid":%s,"workerGid":%s,"rollbackOnFailure":true,"serviceMutation":"none","namespaceMutation":"none","credentialMutation":"none","liveProductionAcceptance":"pending"}\n' \
  "${api_uid}" "${api_gid}" "${worker_uid}" "${worker_gid}"
install_committed=1
trap - EXIT HUP INT TERM
