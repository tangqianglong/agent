#!/usr/bin/env bash
set -euo pipefail
umask 077

readonly TRIVY_VERSION="0.72.0"
readonly TRIVY_ARCHIVE="trivy_${TRIVY_VERSION}_Linux-64bit.tar.gz"
readonly TRIVY_ARCHIVE_SHA256="bbb64b9695866ce4a7a8f5c9592002c5961cab378577fa3f8a040df362b9b2ea"
readonly TRIVY_BINARY_SHA256="0e69edd134a3c338baa1a6806920773615d682b18cbc6a0cba2a3b658ef9b63e"
readonly TRIVY_BINARY_SIZE="168431778"
readonly VERIFIED_TOOL_ARCHIVE_EXTRACTOR_SHA256="c053fa468ac28351510189022c236e7b25d644f01027b8e76788bec43b9d8485"

fail() {
  printf 'Verified Trivy installation failed: %s\n' "$1" >&2
  exit 1
}

[[ $# -eq 0 ]] || fail "arguments are not accepted"

for command_name in curl install mktemp rm sha256sum stat; do
  command -v "${command_name}" >/dev/null 2>&1 || fail "required command is unavailable: ${command_name}"
done

script_path="${BASH_SOURCE[0]}"
[[ -f "${script_path}" && ! -L "${script_path}" ]] || fail "installer must be a regular non-symlink file"
[[ "$(stat --format='%h' -- "${script_path}")" == "1" ]] || fail "installer must not be hardlinked"
script_directory="$(cd -- "$(dirname -- "${script_path}")" && pwd -P)"
extractor="${script_directory}/extract_verified_tool_archive.py"
[[ -f "${extractor}" && ! -L "${extractor}" ]] || fail "archive extractor must be a regular non-symlink file"
[[ "$(stat --format='%h' -- "${extractor}")" == "1" ]] || fail "archive extractor must not be hardlinked"
printf '%s  %s\n' "${VERIFIED_TOOL_ARCHIVE_EXTRACTOR_SHA256}" "${extractor}" | sha256sum --check --strict --status - \
  || fail "archive extractor digest mismatch"

python_binary=""
for python_candidate in python3 python; do
  if command -v "${python_candidate}" >/dev/null 2>&1 \
    && "${python_candidate}" -c 'import sys; raise SystemExit(0 if sys.version_info.major == 3 else 1)'; then
    python_binary="$(command -v "${python_candidate}")"
    break
  fi
done
[[ -n "${python_binary}" ]] || fail "Python 3 is required"

work_parent="${RUNNER_TEMP:-${TMPDIR:-/tmp}}"
[[ -d "${work_parent}" && ! -L "${work_parent}" ]] || fail "temporary parent must be a real directory"
work_directory="$(mktemp --directory "${work_parent%/}/coding-agent-trivy.XXXXXXXXXX")"
cleanup() {
  rm -rf -- "${work_directory}"
}
trap cleanup EXIT HUP INT TERM

archive_path="${work_directory}/${TRIVY_ARCHIVE}"
extract_directory="${work_directory}/extracted"
curl \
  --fail \
  --silent \
  --show-error \
  --location \
  --proto '=https' \
  --proto-redir '=https' \
  --tlsv1.2 \
  --max-redirs 5 \
  --retry 3 \
  --retry-all-errors \
  --connect-timeout 20 \
  --max-time 300 \
  "https://github.com/aquasecurity/trivy/releases/download/v${TRIVY_VERSION}/${TRIVY_ARCHIVE}" \
  --output "${archive_path}"
printf '%s  %s\n' "${TRIVY_ARCHIVE_SHA256}" "${archive_path}" | sha256sum --check --strict --status - \
  || fail "archive digest mismatch"

"${python_binary}" "${extractor}" \
  --format tar-gzip \
  --archive "${archive_path}" \
  --destination "${extract_directory}" \
  --expected-member trivy \
  --expected-member-size "${TRIVY_BINARY_SIZE}"

extracted_binary="${extract_directory}/trivy"
[[ -f "${extracted_binary}" && ! -L "${extracted_binary}" ]] || fail "extracted Trivy must be a regular non-symlink file"
[[ "$(stat --format='%h' -- "${extracted_binary}")" == "1" ]] || fail "extracted Trivy must not be hardlinked"
[[ "$(stat --format='%s' -- "${extracted_binary}")" == "${TRIVY_BINARY_SIZE}" ]] || fail "extracted Trivy size mismatch"
printf '%s  %s\n' "${TRIVY_BINARY_SHA256}" "${extracted_binary}" | sha256sum --check --strict --status - \
  || fail "extracted Trivy digest mismatch"

[[ "${GITHUB_RUN_ID:-}" =~ ^[1-9][0-9]{0,19}$ ]] || fail "GITHUB_RUN_ID is not canonical"
[[ "${GITHUB_RUN_ATTEMPT:-}" =~ ^[1-9][0-9]{0,9}$ ]] || fail "GITHUB_RUN_ATTEMPT is not canonical"
[[ "${GITHUB_JOB:-}" =~ ^[A-Za-z0-9_-]{1,100}$ ]] || fail "GITHUB_JOB is not canonical"
[[ -n "${GITHUB_PATH:-}" ]] || fail "GITHUB_PATH is required"
github_path_parent="$(dirname -- "${GITHUB_PATH}")"
[[ -d "${github_path_parent}" && ! -L "${github_path_parent}" ]] || fail "GITHUB_PATH parent must be a real directory"
if [[ -e "${GITHUB_PATH}" || -L "${GITHUB_PATH}" ]]; then
  [[ -f "${GITHUB_PATH}" && ! -L "${GITHUB_PATH}" ]] || fail "GITHUB_PATH must be a regular non-symlink file"
  [[ "$(stat --format='%h' -- "${GITHUB_PATH}")" == "1" ]] || fail "GITHUB_PATH must not be hardlinked"
fi

install_root="${RUNNER_TEMP%/}/coding-agent-trivy-${GITHUB_RUN_ID}-${GITHUB_RUN_ATTEMPT}-${GITHUB_JOB}"
install_bin="${install_root}/bin"
install_target="${install_bin}/trivy"
[[ ! -e "${install_root}" && ! -L "${install_root}" ]] || fail "isolated installation root already exists"
install -d -m 0700 -- "${install_root}"
install -d -m 0700 -- "${install_bin}"
install --mode=0755 -- "${extracted_binary}" "${install_target}"
[[ -f "${install_target}" && ! -L "${install_target}" ]] || fail "installed Trivy must be a regular non-symlink file"
[[ "$(stat --format='%h' -- "${install_target}")" == "1" ]] || fail "installed Trivy must not be hardlinked"
[[ "$(stat --format='%a:%s' -- "${install_target}")" == "755:${TRIVY_BINARY_SIZE}" ]] \
  || fail "installed Trivy mode or size mismatch"
printf '%s  %s\n' "${TRIVY_BINARY_SHA256}" "${install_target}" | sha256sum --check --strict --status - \
  || fail "installed Trivy digest mismatch"
version_output="$("${install_target}" --version)"
[[ "${version_output%%$'\n'*}" == "Version: ${TRIVY_VERSION}" ]] || fail "installed Trivy version mismatch"
printf '%s\n' "${install_bin}" >> "${GITHUB_PATH}"
printf 'Verified Trivy %s installed at %s\n' "${TRIVY_VERSION}" "${install_target}"
