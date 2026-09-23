#!/usr/bin/env bash
set -Eeuo pipefail

readonly SHELLCHECK_VERSION="0.11.0"
readonly SHELLCHECK_LINUX_X86_64_SHA256="8c3be12b05d5c177a04c29e3c78ce89ac86f1595681cab149b65b97c4e227198"
readonly SHELLCHECK_WINDOWS_X86_64_SHA256="8a4e35ab0b331c85d73567b12f2a444df187f483e5079ceffa6bda1faa2e740e"
readonly VERIFIED_TOOL_ARCHIVE_EXTRACTOR_SHA256="c053fa468ac28351510189022c236e7b25d644f01027b8e76788bec43b9d8485"

fail() {
  printf 'Shell script quality gate failed: %s\n' "$*" >&2
  exit 1
}

if (( $# > 1 )); then
  fail "usage: $0 [REPOSITORY_ROOT]"
fi

repository_root="${1:-.}"
repository_root="$(cd -- "${repository_root}" && pwd -P)"
temporary_root="${RUNNER_TEMP:-${TMPDIR:-/tmp}}"
[[ -d "${temporary_root}" ]] || fail "temporary root does not exist: ${temporary_root}"
work_directory="$(mktemp -d "${temporary_root%/}/coding-agent-shellcheck.XXXXXX")"
trap 'rm -rf -- "${work_directory}"' EXIT

machine_architecture="$(uname -m)"
case "${machine_architecture}" in
  x86_64|amd64) ;;
  *) fail "unsupported ShellCheck machine architecture: ${machine_architecture}" ;;
esac

platform_name="$(uname -s)"
case "${platform_name}" in
  Linux)
    shellcheck_archive="shellcheck-v${SHELLCHECK_VERSION}.linux.x86_64.tar.xz"
    shellcheck_archive_sha256="${SHELLCHECK_LINUX_X86_64_SHA256}"
    shellcheck_binary_relative="shellcheck-v${SHELLCHECK_VERSION}/shellcheck"
    shellcheck_archive_format="tar-xz"
    ;;
  MINGW*|MSYS*|CYGWIN*)
    shellcheck_archive="shellcheck-v${SHELLCHECK_VERSION}.zip"
    shellcheck_archive_sha256="${SHELLCHECK_WINDOWS_X86_64_SHA256}"
    shellcheck_binary_relative="shellcheck.exe"
    shellcheck_archive_format="zip"
    ;;
  *)
    fail "unsupported ShellCheck platform: ${platform_name}"
    ;;
esac
readonly shellcheck_archive shellcheck_archive_sha256 shellcheck_binary_relative shellcheck_archive_format
shellcheck_url="https://github.com/koalaman/shellcheck/releases/download/v${SHELLCHECK_VERSION}/${shellcheck_archive}"
readonly shellcheck_url

python_binary=""
for python_candidate in python3 python; do
  python_candidate_path="$(type -P "${python_candidate}" || true)"
  if [[ -n "${python_candidate_path}" ]] \
    && "${python_candidate_path}" -c 'import sys; raise SystemExit(0 if sys.version_info.major == 3 else 1)' \
      >/dev/null 2>&1; then
    python_binary="${python_candidate_path}"
    break
  fi
done
[[ -n "${python_binary}" ]] || fail "Python 3 is required for verified ShellCheck archive extraction"
verified_tool_archive_extractor="${repository_root}/tools/ci/extract_verified_tool_archive.py"
[[ -f "${verified_tool_archive_extractor}" && ! -L "${verified_tool_archive_extractor}" ]] \
  || fail "verified tool archive extractor must be a regular non-symlink file"
printf '%s  %s\n' "${VERIFIED_TOOL_ARCHIVE_EXTRACTOR_SHA256}" "${verified_tool_archive_extractor}" \
  | sha256sum --check --status - \
  || fail "verified tool archive extractor SHA-256 verification failed"

download_and_verify() {
  local url="$1"
  local archive_path="$2"
  local expected_sha256="$3"
  curl \
    --fail \
    --location \
    --proto '=https' \
    --proto-redir '=https' \
    --tlsv1.2 \
    --retry 3 \
    --retry-all-errors \
    --output "${archive_path}" \
    "${url}"
  printf '%s  %s\n' "${expected_sha256}" "${archive_path}" \
    | sha256sum --check --status - \
    || fail "ShellCheck archive SHA-256 verification failed"
}

extract_verified_archive() {
  local archive_format="$1"
  local archive_path="$2"
  local destination="$3"
  local expected_member="$4"
  "${python_binary}" "${verified_tool_archive_extractor}" \
    --format "${archive_format}" \
    --archive "${archive_path}" \
    --destination "${destination}" \
    --expected-member "${expected_member}" \
    || fail "verified ShellCheck archive extraction failed"
}

archive_path="${work_directory}/${shellcheck_archive}"
shellcheck_directory="${work_directory}/shellcheck"
download_and_verify "${shellcheck_url}" "${archive_path}" "${shellcheck_archive_sha256}"
extract_verified_archive \
  "${shellcheck_archive_format}" \
  "${archive_path}" \
  "${shellcheck_directory}" \
  "${shellcheck_binary_relative}"
shellcheck_binary="${shellcheck_directory}/${shellcheck_binary_relative}"
[[ -f "${shellcheck_binary}" && ! -L "${shellcheck_binary}" && -x "${shellcheck_binary}" ]] \
  || fail "verified ShellCheck binary is missing or unsafe: ${shellcheck_binary}"

bash_script_paths=(
  "tools/ci/lint_github_actions.sh"
  "tools/ci/lint_shell_scripts.sh"
  "tools/ci/verify_local_systemd_guest.sh"
  "tools/ci/install_local_systemd_units.sh"
  "tools/ci/install_local_sql_relay_units.sh"
  "tools/ci/install_local_service_prerequisites.sh"
  "tools/ci/manage_local_network_namespaces.sh"
  "tools/ci/install_local_network_namespace_lifecycle.sh"
  "tools/ci/verify_local_network_namespace_runtime.sh"
  "tools/ci/validate_local_network_namespace_runtime_cycle.sh"
  "tools/ci/validate_kubernetes_manifests.sh"
  "tools/ci/validate_kubernetes_cluster_admission.sh"
  "tools/container/install-ubuntu-snapshot-packages.sh"
)
posix_script_paths=(
  "tools/runtime/materialize-operator-tls.sh"
)
absolute_bash_script_paths=()
absolute_posix_script_paths=()
for relative_path in "${bash_script_paths[@]}"; do
  absolute_path="${repository_root}/${relative_path}"
  [[ -f "${absolute_path}" ]] || fail "required shell script is missing: ${relative_path}"
  if LC_ALL=C grep --line-number $'\r' "${absolute_path}"; then
    fail "shell script contains carriage-return bytes: ${relative_path}"
  fi
  bash -n "${absolute_path}" || fail "Bash syntax validation failed: ${relative_path}"
  absolute_bash_script_paths+=("${absolute_path}")
done
for relative_path in "${posix_script_paths[@]}"; do
  absolute_path="${repository_root}/${relative_path}"
  [[ -f "${absolute_path}" ]] || fail "required shell script is missing: ${relative_path}"
  if LC_ALL=C grep --line-number $'\r' "${absolute_path}"; then
    fail "shell script contains carriage-return bytes: ${relative_path}"
  fi
  sh -n "${absolute_path}" || fail "POSIX shell syntax validation failed: ${relative_path}"
  absolute_posix_script_paths+=("${absolute_path}")
done

"${shellcheck_binary}" \
  --check-sourced \
  --external-sources \
  --severity=warning \
  --shell=bash \
  "${absolute_bash_script_paths[@]}"
"${shellcheck_binary}" \
  --check-sourced \
  --external-sources \
  --severity=warning \
  --shell=sh \
  "${absolute_posix_script_paths[@]}"
printf 'Shell script quality gate passed with ShellCheck %s.\n' "${SHELLCHECK_VERSION}"
