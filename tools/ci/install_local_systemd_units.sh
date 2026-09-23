#!/usr/bin/env bash
set -Eeuo pipefail

readonly EXPECTED_GUEST_VERIFIER_SHA256="c756ccbeabeba27a022fe3a737da53533941d87c28dc5ab3f808633a8a1f3067"
readonly EXPECTED_API_SHA256="c61baabb30bb64a5100805421bf65a9d71178562e54ecf7d8109174b645e246c"
readonly EXPECTED_WORKER_SHA256="bae05b431d30de4f828bbe384bb6e29ddbcbd4b733e649f5a734ad182e9c4488"
readonly INSTALL_DIRECTORY="/etc/systemd/system"
readonly MAX_INPUT_BYTES="32768"
readonly MAX_VERIFIER_RECEIPT_BYTES="2048"

fail() {
  printf 'Local systemd unit installation failed: %s\n' "$*" >&2
  exit 1
}

if (( $# != 2 )); then
  fail "usage: $0 UNIT_STAGING_DIRECTORY GUEST_VERIFIER"
fi

[[ "$(/usr/bin/id -u)" == "0" ]] || fail "root is required for first-install unit admission"
umask 0077

sha256_file() {
  /usr/bin/sha256sum --binary -- "$1" | /usr/bin/cut --delimiter=' ' --fields=1
}

mode_is_private() {
  local mode="$1"
  (( (8#${mode} & 0022) == 0 ))
}

require_safe_directory() {
  local path="$1"
  local label="$2"
  [[ -d "${path}" && ! -L "${path}" ]] || fail "${label} must be a real directory"
  [[ "$(/usr/bin/stat --format='%u' -- "${path}")" == "0" ]] || fail "${label} must be root-owned"
  mode_is_private "$(/usr/bin/stat --format='%a' -- "${path}")" || fail "${label} must not be group/world writable"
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

staging="$(/usr/bin/realpath --canonicalize-existing -- "$1")" || fail "cannot resolve unit staging directory"
verifier="$(/usr/bin/realpath --canonicalize-existing -- "$2")" || fail "cannot resolve guest verifier"
require_safe_directory "${staging}" "unit staging directory"
require_safe_file "${verifier}" "guest verifier"
[[ "$(sha256_file "${verifier}")" == "${EXPECTED_GUEST_VERIFIER_SHA256}" ]] \
  || fail "guest verifier differs from the reviewed SHA-256"

shopt -s dotglob nullglob
entries=("${staging}"/*)
(( ${#entries[@]} == 2 )) || fail "unit staging directory must contain only the two reviewed units"
api_unit="${staging}/coding-agent-api.service"
worker_unit="${staging}/coding-agent-worker.service"
require_safe_file "${api_unit}" "API unit"
require_safe_file "${worker_unit}" "Worker unit"
[[ "$(sha256_file "${api_unit}")" == "${EXPECTED_API_SHA256}" ]] || fail "API unit SHA-256 mismatch"
[[ "$(sha256_file "${worker_unit}")" == "${EXPECTED_WORKER_SHA256}" ]] || fail "Worker unit SHA-256 mismatch"

verification_receipt="$(/usr/bin/bash "${verifier}" "${staging}")" || fail "guest verifier rejected the staged units"
(( ${#verification_receipt} > 0 && ${#verification_receipt} <= MAX_VERIFIER_RECEIPT_BYTES )) \
  || fail "guest verifier receipt size is outside the reviewed bound"
[[ "${verification_receipt}" != *$'\n'* && "${verification_receipt}" != *$'\r'* ]] \
  || fail "guest verifier receipt must be one canonical line"
[[ "${verification_receipt}" == '{"schema":"coding-agent-local-systemd-guest-verification/v1","status":"passed",'* ]] \
  || fail "guest verifier receipt is not the reviewed success schema"

require_safe_directory "${INSTALL_DIRECTORY}" "systemd installation directory"
unit_names=("coding-agent-api.service" "coding-agent-worker.service")
unit_roots=("/etc/systemd/system.control" "/run/systemd/system.control" "/run/systemd/transient" "/run/systemd/generator.early" "/etc/systemd/system" "/etc/systemd/system.attached" "/run/systemd/system" "/run/systemd/system.attached" "/run/systemd/generator" "/usr/local/lib/systemd/system" "/usr/lib/systemd/system" "/run/systemd/generator.late")
for unit_name in "${unit_names[@]}"; do
  dropin_directories=("${unit_name}.d" "coding-agent-.service.d" "coding-.service.d" "service.d")
  for unit_root in "${unit_roots[@]}"; do
    if [[ ! -e "${unit_root}" && ! -L "${unit_root}" ]]; then
      continue
    fi
    require_safe_directory "${unit_root}" "systemd unit search root"
    [[ ! -e "${unit_root}/${unit_name}" && ! -L "${unit_root}/${unit_name}" ]] \
      || fail "refusing to replace a pre-existing unit"
    for dropin_directory in "${dropin_directories[@]}"; do
      [[ ! -e "${unit_root}/${dropin_directory}" && ! -L "${unit_root}/${dropin_directory}" ]] \
        || fail "refusing a pre-existing applicable unit drop-in"
    done
    [[ -z "$(/usr/bin/find "${unit_root}" -mindepth 2 -maxdepth 2 -name "${unit_name}" -print -quit)" ]] \
      || fail "refusing a pre-existing unit alias or target dependency"
  done
  load_state="$(/usr/bin/systemctl show --property=LoadState --value "${unit_name}")" \
    || fail "cannot establish current systemd load state"
  [[ "${load_state}" == "not-found" ]] || fail "unit name is already known to systemd"
done

work_directory="$(/usr/bin/mktemp --directory "${INSTALL_DIRECTORY}/.coding-agent-unit-install.XXXXXX")" \
  || fail "cannot create private unit installation staging"
staged_api="${work_directory}/coding-agent-api.service"
staged_worker="${work_directory}/coding-agent-worker.service"
target_api="${INSTALL_DIRECTORY}/coding-agent-api.service"
target_worker="${INSTALL_DIRECTORY}/coding-agent-worker.service"
api_admitted=0
worker_admitted=0
daemon_reload_attempted=0
install_committed=0

cleanup_staging() {
  /usr/bin/rm --force -- "${staged_api}" "${staged_worker}" 2>/dev/null || true
  /usr/bin/rmdir -- "${work_directory}" 2>/dev/null || true
}

rollback_admitted_target() {
  local admitted="$1"
  local source="$2"
  local target="$3"
  local label="$4"

  (( admitted == 1 )) || return 0
  if [[ ! -f "${target}" || -L "${target}" || ! "${target}" -ef "${source}" ]]; then
    printf 'Local systemd unit installation rollback refused %s identity drift; manual recovery is required.\n' \
      "${label}" >&2
    return 1
  fi
  /usr/bin/rm --force -- "${target}" || {
    printf 'Local systemd unit installation rollback could not remove the admitted %s; manual recovery is required.\n' \
      "${label}" >&2
    return 1
  }
}

cleanup_on_exit() {
  local exit_code=$?
  local rollback_failed=0
  trap - EXIT HUP INT TERM

  if (( exit_code != 0 && install_committed == 0 )); then
    rollback_admitted_target "${worker_admitted}" "${staged_worker}" "${target_worker}" "Worker unit" \
      || rollback_failed=1
    rollback_admitted_target "${api_admitted}" "${staged_api}" "${target_api}" "API unit" \
      || rollback_failed=1
    if (( daemon_reload_attempted == 1 && rollback_failed == 0 )); then
      if ! /usr/bin/systemctl daemon-reload; then
        printf 'Local systemd unit installation rollback could not reload systemd; manual recovery is required.\n' >&2
        rollback_failed=1
      fi
    fi
  fi

  cleanup_staging
  if (( rollback_failed == 1 )); then
    printf 'Local systemd unit installation failed closed with incomplete automatic rollback.\n' >&2
  fi
  exit "${exit_code}"
}
trap cleanup_on_exit EXIT
trap 'exit 1' HUP INT TERM

/usr/bin/install --owner=root --group=root --mode=0644 --no-target-directory -- "${api_unit}" "${staged_api}" \
  || fail "cannot stage the API unit"
/usr/bin/install --owner=root --group=root --mode=0644 --no-target-directory -- "${worker_unit}" "${staged_worker}" \
  || fail "cannot stage the Worker unit"
[[ "$(sha256_file "${staged_api}")" == "${EXPECTED_API_SHA256}" ]] || fail "staged API unit drifted"
[[ "$(sha256_file "${staged_worker}")" == "${EXPECTED_WORKER_SHA256}" ]] || fail "staged Worker unit drifted"

/usr/bin/ln --no-target-directory -- "${staged_api}" "${target_api}" \
  || fail "cannot atomically admit the API unit without replacement"
api_admitted=1
/usr/bin/ln --no-target-directory -- "${staged_worker}" "${target_worker}" \
  || fail "first installation is incomplete and must be rolled back"
worker_admitted=1
[[ "$(sha256_file "${target_api}")" == "${EXPECTED_API_SHA256}" ]] || fail "installed API unit drifted"
[[ "$(sha256_file "${target_worker}")" == "${EXPECTED_WORKER_SHA256}" ]] || fail "installed Worker unit drifted"

daemon_reload_attempted=1
/usr/bin/systemctl daemon-reload || fail "systemd daemon-reload failed"
for unit_name in "${unit_names[@]}"; do
  enabled_exit=0
  enabled_state="$(/usr/bin/systemctl is-enabled "${unit_name}" 2>/dev/null)" || enabled_exit=$?
  [[ ${enabled_exit} == 1 && "${enabled_state}" == "disabled" ]] \
    || fail "new unit must remain disabled"
  active_exit=0
  active_state="$(/usr/bin/systemctl is-active "${unit_name}" 2>/dev/null)" || active_exit=$?
  [[ ${active_exit} == 3 && "${active_state}" == "inactive" ]] \
    || fail "new unit must remain inactive"
done

printf '{"schema":"coding-agent-local-systemd-unit-installation/v1","status":"installed-frozen-units","apiUnitSha256":"%s","workerUnitSha256":"%s","enabled":false,"active":false,"daemonReloadExitCode":0,"rollbackOnFailure":true,"liveProductionAcceptance":"pending"}\n' \
  "${EXPECTED_API_SHA256}" "${EXPECTED_WORKER_SHA256}"
install_committed=1
trap - EXIT HUP INT TERM
cleanup_staging
