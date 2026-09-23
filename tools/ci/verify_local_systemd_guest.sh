#!/usr/bin/env bash
set -Eeuo pipefail

readonly EXPECTED_SDK_VERSION="10.0.400"
readonly EXPECTED_RUNTIME_VERSION="10.0.11"
readonly MINIMUM_SYSTEMD_MAJOR="255"
readonly MAX_SECURITY_EXPOSURE_PERCENT="35"
readonly EXPECTED_API_SHA256="c61baabb30bb64a5100805421bf65a9d71178562e54ecf7d8109174b645e246c"
readonly EXPECTED_WORKER_SHA256="bae05b431d30de4f828bbe384bb6e29ddbcbd4b733e649f5a734ad182e9c4488"

fail() {
  printf 'Local systemd guest verification failed: %s\n' "$*" >&2
  exit 1
}

if (( $# != 1 )); then
  fail "usage: $0 ABSOLUTE_STAGING_DIRECTORY"
fi

export LC_ALL=C
export LANG=C

staging_directory="$1"
[[ "${staging_directory}" =~ ^/[A-Za-z0-9._/-]+$ ]] \
  || fail "staging directory must be an absolute restricted-character path"
[[ "${staging_directory}" != *'//'* && "${staging_directory}" != */../* \
  && "${staging_directory}" != */./* && "${staging_directory}" != */.. \
  && "${staging_directory}" != */. && "${staging_directory}" != '/' ]] \
  || fail "staging directory must be canonical and dedicated"

readonly_tools=(
  /usr/bin/dotnet
  /usr/bin/find
  /usr/bin/grep
  /usr/bin/readlink
  /usr/bin/sha256sum
  /usr/bin/stat
  /usr/bin/systemd-analyze
  /usr/bin/uname
)
for tool in "${readonly_tools[@]}"; do
  [[ -e "${tool}" && -x "${tool}" ]] || fail "required verifier tool is unavailable: ${tool}"
  resolved_tool="$(/usr/bin/readlink -e -- "${tool}")" \
    || fail "required verifier tool cannot be resolved: ${tool}"
  [[ -f "${resolved_tool}" && -x "${resolved_tool}" ]] \
    || fail "required verifier tool target is unsafe: ${tool}"
  tool_owner="$(/usr/bin/stat --format='%u' -- "${resolved_tool}")"
  tool_mode="$(/usr/bin/stat --format='%a' -- "${resolved_tool}")"
  [[ "${tool_owner}" == '0' && "${tool_mode}" =~ ^[0-7]{3,4}$ ]] \
    || fail "required verifier tool ownership is unsafe: ${tool}"
  (( (8#${tool_mode} & 8#0022) == 0 )) \
    || fail "required verifier tool is group/world writable: ${tool}"
done

[[ -d "${staging_directory}" && ! -L "${staging_directory}" ]] \
  || fail "staging directory must be a regular directory, not a link"
canonical_staging="$(/usr/bin/readlink -e -- "${staging_directory}")" \
  || fail "staging directory cannot be resolved"
[[ "${canonical_staging}" == "${staging_directory}" ]] \
  || fail "staging directory path is not canonical"
staging_owner="$(/usr/bin/stat --format='%u' -- "${staging_directory}")"
staging_mode="$(/usr/bin/stat --format='%a' -- "${staging_directory}")"
[[ "${staging_owner}" == '0' && "${staging_mode}" =~ ^[0-7]{3,4}$ ]] \
  || fail "staging directory must be root-owned with a conventional mode"
(( (8#${staging_mode} & 8#0022) == 0 )) \
  || fail "staging directory must not be group/world writable"

staged_entry_count=0
found_api=0
found_worker=0
while IFS= read -r -d '' staged_entry; do
  ((staged_entry_count += 1))
  case "${staged_entry}" in
    coding-agent-api.service) ((found_api += 1)) ;;
    coding-agent-worker.service) ((found_worker += 1)) ;;
    *) fail "staging directory contains an unreviewed entry" ;;
  esac
done < <(/usr/bin/find "${staging_directory}" -mindepth 1 -maxdepth 1 -printf '%f\0')
[[ ${staged_entry_count} -eq 2 && ${found_api} -eq 1 && ${found_worker} -eq 1 ]] \
  || fail "staging directory must contain only the two reviewed service units"

api_unit="${staging_directory}/coding-agent-api.service"
worker_unit="${staging_directory}/coding-agent-worker.service"
for unit in "${api_unit}" "${worker_unit}"; do
  [[ -f "${unit}" && ! -L "${unit}" ]] || fail "unit must be a regular non-link file"
  unit_owner="$(/usr/bin/stat --format='%u' -- "${unit}")"
  unit_mode="$(/usr/bin/stat --format='%a' -- "${unit}")"
  unit_size="$(/usr/bin/stat --format='%s' -- "${unit}")"
  [[ "${unit_owner}" == '0' && "${unit_mode}" =~ ^[0-7]{3,4}$ \
    && "${unit_size}" =~ ^[0-9]+$ ]] || fail "unit metadata is unsafe"
  (( unit_size > 0 && unit_size <= 32768 )) || fail "unit size is outside the reviewed bound"
  (( (8#${unit_mode} & 8#0022) == 0 )) || fail "unit must not be group/world writable"
done

sha256_file() {
  local file_path="$1"
  local output
  output="$(/usr/bin/sha256sum --binary -- "${file_path}")" || fail "unit hashing failed"
  [[ "${output}" =~ ^([0-9a-f]{64})[[:space:]]+\* ]] || fail "unit hash output is malformed"
  printf '%s' "${BASH_REMATCH[1]}"
}

api_sha_before="$(sha256_file "${api_unit}")"
worker_sha_before="$(sha256_file "${worker_unit}")"
[[ "${api_sha_before}" == "${EXPECTED_API_SHA256}" ]] || fail "API unit SHA-256 differs"
[[ "${worker_sha_before}" == "${EXPECTED_WORKER_SHA256}" ]] || fail "Worker unit SHA-256 differs"

[[ "$(/usr/bin/uname -m)" == 'x86_64' ]] || fail "guest architecture must be x86_64"
/usr/bin/grep --fixed-strings --line-regexp --quiet 'ID=ubuntu' /etc/os-release \
  || fail "guest operating system must be Ubuntu"
if ! /usr/bin/grep --extended-regexp --line-regexp --quiet 'VERSION_ID=("24\.04"|24\.04)' /etc/os-release; then
  fail "guest operating system version must be Ubuntu 24.04"
fi

dotnet_version="$(/usr/bin/dotnet --version)" || fail "dotnet --version failed"
[[ "${dotnet_version}" == "${EXPECTED_SDK_VERSION}" ]] \
  || fail "active .NET SDK is not the fixed reviewed version"
dotnet_sdks="$(/usr/bin/dotnet --list-sdks)" || fail "dotnet --list-sdks failed"
[[ "$(/usr/bin/grep --extended-regexp --count \
  "^${EXPECTED_SDK_VERSION//./\\.} \\[[^]]+\\]$" <<<"${dotnet_sdks}" || true)" == '1' ]] \
  || fail "fixed .NET SDK is missing or duplicated"
dotnet_runtimes="$(/usr/bin/dotnet --list-runtimes)" || fail "dotnet --list-runtimes failed"
for runtime_name in Microsoft.NETCore.App Microsoft.AspNetCore.App; do
  [[ "$(/usr/bin/grep --extended-regexp --count \
    "^${runtime_name//./\\.} ${EXPECTED_RUNTIME_VERSION//./\\.} \\[[^]]+\\]$" \
    <<<"${dotnet_runtimes}" || true)" == '1' ]] \
    || fail "fixed ${runtime_name} runtime is missing or duplicated"
done
dotnet_info="$(/usr/bin/dotnet --info)" || fail "dotnet --info failed"
(( ${#dotnet_info} <= 32768 )) || fail "dotnet --info output exceeded the reviewed bound"
/usr/bin/grep --extended-regexp --quiet '^[[:space:]]*RID:[[:space:]]+linux-x64[[:space:]]*$' \
  <<<"${dotnet_info}" || fail ".NET runtime identifier must be linux-x64"

systemd_version_output="$(/usr/bin/systemd-analyze --version)" \
  || fail "systemd-analyze --version failed"
(( ${#systemd_version_output} <= 4096 )) || fail "systemd version output exceeded the reviewed bound"
[[ "${systemd_version_output}" =~ ^systemd[[:space:]]+([0-9]+)([[:space:]]|$) ]] \
  || fail "systemd version output is malformed"
systemd_major="${BASH_REMATCH[1]}"
(( 10#${systemd_major} >= 10#${MINIMUM_SYSTEMD_MAJOR} )) \
  || fail "systemd is older than the reviewed minimum"

verify_output=''
verify_exit=0
verify_output="$(/usr/bin/systemd-analyze --recursive-errors=yes verify "${api_unit}" "${worker_unit}" 2>&1)" \
  || verify_exit=$?
(( ${#verify_output} <= 32768 )) || fail "systemd-analyze verify output exceeded the reviewed bound"
(( verify_exit == 0 )) || fail "systemd-analyze verify rejected the reviewed units"
[[ -z "${verify_output}" ]] || fail "systemd-analyze verify emitted diagnostics"

security_exit=0
/usr/bin/systemd-analyze --offline=yes --threshold="${MAX_SECURITY_EXPOSURE_PERCENT}" --no-pager security "${api_unit}" "${worker_unit}" >/dev/null 2>&1 \
  || security_exit=$?
(( security_exit == 0 )) || fail "systemd-analyze security exposure exceeded the reviewed threshold"

api_sha_after="$(sha256_file "${api_unit}")"
worker_sha_after="$(sha256_file "${worker_unit}")"
[[ "${api_sha_after}" == "${api_sha_before}" \
  && "${worker_sha_after}" == "${worker_sha_before}" ]] \
  || fail "unit content changed during verification"

printf '{"schema":"coding-agent-local-systemd-guest-verification/v1","status":"passed","os":"ubuntu-24.04","architecture":"x86_64","dotnetSdk":"%s","dotnetRuntime":"%s","aspnetRuntime":"%s","systemdMajor":%d,"apiUnitSha256":"%s","workerUnitSha256":"%s","verifyExitCode":0,"securityThresholdPercent":%d,"securityExitCode":0}\n' \
  "${EXPECTED_SDK_VERSION}" \
  "${EXPECTED_RUNTIME_VERSION}" \
  "${EXPECTED_RUNTIME_VERSION}" \
  "${systemd_major}" \
  "${api_sha_after}" \
  "${worker_sha_after}" \
  "${MAX_SECURITY_EXPOSURE_PERCENT}"
