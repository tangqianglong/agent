#!/usr/bin/env bash
set -Eeuo pipefail

readonly ACTIONLINT_VERSION="1.7.12"
readonly ACTIONLINT_LINUX_X86_64_SHA256="8aca8db96f1b94770f1b0d72b6dddcb1ebb8123cb3712530b08cc387b349a3d8"
readonly ACTIONLINT_WINDOWS_X86_64_SHA256="6e7241b51e6817ea6a047693d8e6fed13b31819c9a0dd6c5a726e1592d22f6e9"
readonly ZIZMOR_VERSION="1.29.0"
readonly ZIZMOR_LINUX_X86_64_SHA256="dd96df044a6e8538d5f423790f453bdd03d49e5b2bcc38214acc41a2f1297839"
readonly ZIZMOR_WINDOWS_X86_64_SHA256="68a6bc6888f10bf0d53658c75885e7c1b7a0588d4c1fbc3f0ca280ad7324bf06"

fail() {
  printf 'GitHub Actions workflow quality gate failed: %s\n' "$*" >&2
  exit 1
}

if (( $# > 1 )); then
  fail "usage: $0 [REPOSITORY_ROOT]"
fi

repository_root="${1:-.}"
repository_root="$(cd -- "${repository_root}" && pwd -P)"
temporary_root="${RUNNER_TEMP:-${TMPDIR:-/tmp}}"
[[ -d "${temporary_root}" ]] || fail "temporary root does not exist: ${temporary_root}"
work_directory="$(mktemp -d "${temporary_root%/}/coding-agent-workflow-lint.XXXXXX")"
trap 'rm -rf -- "${work_directory}"' EXIT

machine_architecture="$(uname -m)"
case "${machine_architecture}" in
  x86_64|amd64) ;;
  *) fail "unsupported workflow-linter machine architecture: ${machine_architecture}" ;;
esac

platform_name="$(uname -s)"
case "${platform_name}" in
  Linux)
    actionlint_archive="actionlint_${ACTIONLINT_VERSION}_linux_amd64.tar.gz"
    actionlint_archive_sha256="${ACTIONLINT_LINUX_X86_64_SHA256}"
    actionlint_binary_relative="actionlint"
    actionlint_archive_format="tar-gzip"
    zizmor_archive="zizmor-x86_64-unknown-linux-gnu.tar.gz"
    zizmor_archive_sha256="${ZIZMOR_LINUX_X86_64_SHA256}"
    zizmor_binary_relative="zizmor"
    zizmor_archive_format="tar-gzip"
    ;;
  MINGW*|MSYS*|CYGWIN*)
    actionlint_archive="actionlint_${ACTIONLINT_VERSION}_windows_amd64.zip"
    actionlint_archive_sha256="${ACTIONLINT_WINDOWS_X86_64_SHA256}"
    actionlint_binary_relative="actionlint.exe"
    actionlint_archive_format="zip"
    zizmor_archive="zizmor-x86_64-pc-windows-msvc.zip"
    zizmor_archive_sha256="${ZIZMOR_WINDOWS_X86_64_SHA256}"
    zizmor_binary_relative="zizmor.exe"
    zizmor_archive_format="zip"
    ;;
  *)
    fail "unsupported workflow-linter platform: ${platform_name}"
    ;;
esac
readonly \
  actionlint_archive \
  actionlint_archive_sha256 \
  actionlint_binary_relative \
  actionlint_archive_format \
  zizmor_archive \
  zizmor_archive_sha256 \
  zizmor_binary_relative \
  zizmor_archive_format
actionlint_url="https://github.com/rhysd/actionlint/releases/download/v${ACTIONLINT_VERSION}/${actionlint_archive}"
zizmor_url="https://github.com/zizmorcore/zizmor/releases/download/v${ZIZMOR_VERSION}/${zizmor_archive}"
readonly actionlint_url zizmor_url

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
[[ -n "${python_binary}" ]] || fail "Python 3 is required for verified workflow-tool extraction and contract validation"
verified_tool_archive_extractor="${repository_root}/tools/ci/extract_verified_tool_archive.py"
[[ -f "${verified_tool_archive_extractor}" && ! -L "${verified_tool_archive_extractor}" ]] \
  || fail "verified workflow-tool archive extractor must be a regular non-symlink file"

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
    || fail "workflow-linter archive SHA-256 verification failed: ${archive_path##*/}"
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
    || fail "verified workflow-linter archive extraction failed: ${archive_path##*/}"
}

actionlint_archive_path="${work_directory}/${actionlint_archive}"
actionlint_directory="${work_directory}/actionlint"
download_and_verify "${actionlint_url}" "${actionlint_archive_path}" "${actionlint_archive_sha256}"
extract_verified_archive "${actionlint_archive_format}" "${actionlint_archive_path}" "${actionlint_directory}" "${actionlint_binary_relative}"
actionlint_binary="${actionlint_directory}/${actionlint_binary_relative}"
[[ -f "${actionlint_binary}" && ! -L "${actionlint_binary}" && -x "${actionlint_binary}" ]] \
  || fail "verified actionlint binary is missing or unsafe: ${actionlint_binary}"

zizmor_archive_path="${work_directory}/${zizmor_archive}"
zizmor_directory="${work_directory}/zizmor"
download_and_verify "${zizmor_url}" "${zizmor_archive_path}" "${zizmor_archive_sha256}"
extract_verified_archive "${zizmor_archive_format}" "${zizmor_archive_path}" "${zizmor_directory}" "${zizmor_binary_relative}"
zizmor_binary="${zizmor_directory}/${zizmor_binary_relative}"
[[ -f "${zizmor_binary}" && ! -L "${zizmor_binary}" && -x "${zizmor_binary}" ]] \
  || fail "verified zizmor binary is missing or unsafe: ${zizmor_binary}"

workflow_directory="${repository_root}/.github/workflows"
[[ -d "${workflow_directory}" && ! -L "${workflow_directory}" ]] \
  || fail "workflow directory must be a real non-symlink directory"
for config_path in \
  "${repository_root}/.github/actionlint.yaml" \
  "${repository_root}/.github/actionlint.yml" \
  "${repository_root}/.github/zizmor.yml" \
  "${repository_root}/zizmor.yml"; do
  [[ ! -e "${config_path}" && ! -L "${config_path}" ]] \
    || fail "repository-local workflow-linter configuration is forbidden: ${config_path#"${repository_root}/"}"
done

raw_entries="${work_directory}/workflow-entries.raw"
sorted_entries="${work_directory}/workflow-entries.sorted"
find -P "${workflow_directory}" -mindepth 1 -maxdepth 1 -print0 > "${raw_entries}" \
  || fail "workflow directory could not be enumerated completely"
LC_ALL=C sort -z "${raw_entries}" > "${sorted_entries}" \
  || fail "workflow entries could not be sorted deterministically"
mapfile -d '' workflow_entries < "${sorted_entries}"
(( ${#workflow_entries[@]} > 0 )) || fail "workflow directory contains no files"

attestation_cli_validator="${repository_root}/tools/ci/validate_github_attestation_cli_contract.py"
[[ -f "${attestation_cli_validator}" && ! -L "${attestation_cli_validator}" ]] \
  || fail "GitHub attestation CLI validator must be a regular non-symlink file"
artifact_upload_validator="${repository_root}/tools/ci/validate_github_artifact_upload_contract.py"
[[ -f "${artifact_upload_validator}" && ! -L "${artifact_upload_validator}" ]] \
  || fail "GitHub artifact upload validator must be a regular non-symlink file"
artifact_download_validator="${repository_root}/tools/ci/validate_github_artifact_download_contract.py"
[[ -f "${artifact_download_validator}" && ! -L "${artifact_download_validator}" ]] \
  || fail "GitHub artifact download validator must be a regular non-symlink file"
artifact_cleanup_validator="${repository_root}/tools/ci/validate_github_artifact_cleanup_contract.py"
[[ -f "${artifact_cleanup_validator}" && ! -L "${artifact_cleanup_validator}" ]] \
  || fail "GitHub artifact cleanup validator must be a regular non-symlink file"
dependency_review_validator="${repository_root}/tools/ci/validate_github_dependency_review_contract.py"
[[ -f "${dependency_review_validator}" && ! -L "${dependency_review_validator}" ]] \
  || fail "GitHub dependency review validator must be a regular non-symlink file"
codeql_validator="${repository_root}/tools/ci/validate_github_codeql_contract.py"
[[ -f "${codeql_validator}" && ! -L "${codeql_validator}" ]] \
  || fail "GitHub CodeQL validator must be a regular non-symlink file"
dependabot_validator="${repository_root}/tools/ci/validate_github_dependabot_contract.py"
[[ -f "${dependabot_validator}" && ! -L "${dependabot_validator}" ]] \
  || fail "GitHub Dependabot validator must be a regular non-symlink file"
merge_queue_validator="${repository_root}/tools/ci/validate_github_merge_queue_contract.py"
[[ -f "${merge_queue_validator}" && ! -L "${merge_queue_validator}" ]] \
  || fail "GitHub merge queue validator must be a regular non-symlink file"
production_validation_shell_validator="${repository_root}/tools/ci/validate_production_validation_job_shell_contract.py"
[[ -f "${production_validation_shell_validator}" && ! -L "${production_validation_shell_validator}" ]] \
  || fail "production validation job shell validator must be a regular non-symlink file"
release_workflow_shell_validator="${repository_root}/tools/ci/validate_release_workflow_shell_contract.py"
[[ -f "${release_workflow_shell_validator}" && ! -L "${release_workflow_shell_validator}" ]] \
  || fail "release workflow shell validator must be a regular non-symlink file"
runtime_state_exclusion_validator="${repository_root}/tools/ci/validate_runtime_state_exclusion.py"
[[ -f "${runtime_state_exclusion_validator}" && ! -L "${runtime_state_exclusion_validator}" ]] \
  || fail "runtime-state exclusion validator must be a regular non-symlink file"
admission_gate_construction_validator="${repository_root}/tools/ci/validate_admission_gate_construction.py"
[[ -f "${admission_gate_construction_validator}" && ! -L "${admission_gate_construction_validator}" ]] \
  || fail "admission-gate construction validator must be a regular non-symlink file"
workflow_paths=()
for workflow_path in "${workflow_entries[@]}"; do
  relative_path="${workflow_path#"${repository_root}/"}"
  [[ -f "${workflow_path}" && ! -L "${workflow_path}" ]] \
    || fail "workflow entry must be a regular non-symlink file: ${relative_path}"
  case "${workflow_path}" in
    *.yml|*.yaml) ;;
    *) fail "workflow directory contains an unexpected non-YAML file: ${relative_path}" ;;
  esac
  [[ -s "${workflow_path}" ]] || fail "workflow file is empty: ${relative_path}"
  if LC_ALL=C grep --line-number $'\r' "${workflow_path}"; then
    fail "workflow file contains carriage-return bytes: ${relative_path}"
  fi
  workflow_paths+=("${workflow_path}")
done

"${python_binary}" "${attestation_cli_validator}" "${repository_root}" \
  || fail "GitHub attestation verifier CLI contract rejected the workflows"
"${python_binary}" "${artifact_upload_validator}" "${repository_root}" \
  || fail "GitHub artifact upload contract rejected the workflows"
"${python_binary}" "${artifact_download_validator}" "${repository_root}" \
  || fail "GitHub artifact download contract rejected the workflows"
"${python_binary}" "${artifact_cleanup_validator}" "${repository_root}" \
  || fail "GitHub artifact cleanup contract rejected the workflows"
"${python_binary}" "${dependency_review_validator}" "${repository_root}" \
  || fail "GitHub dependency review contract rejected the workflows"
"${python_binary}" "${production_validation_shell_validator}" "${repository_root}" \
  || fail "production validation job Bash startup contract rejected the workflows"
"${python_binary}" "${release_workflow_shell_validator}" "${repository_root}" \
  || fail "release workflow Bash startup contract rejected the workflows"
"${python_binary}" "${codeql_validator}" "${repository_root}" \
  || fail "GitHub CodeQL contract rejected the workflows"
"${python_binary}" "${dependabot_validator}" "${repository_root}" \
  || fail "GitHub Dependabot contract rejected the repository configuration"
"${python_binary}" "${merge_queue_validator}" "${repository_root}" \
  || fail "GitHub merge queue contract rejected the workflows"
"${python_binary}" "${runtime_state_exclusion_validator}" "${repository_root}" \
  || fail "runtime-state exclusion contract rejected the repository"
"${python_binary}" "${admission_gate_construction_validator}" "${repository_root}" \
  || fail "admission-gate construction contract rejected the repository"

"${actionlint_binary}" \
  -no-color \
  -shellcheck= \
  -pyflakes= \
  "${workflow_paths[@]}"
printf 'GitHub Actions syntax gate passed with actionlint %s across %d workflow file(s).\n' \
  "${ACTIONLINT_VERSION}" "${#workflow_paths[@]}"

"${zizmor_binary}" \
  --offline \
  --no-config \
  --no-ignores \
  --collect workflows \
  --strict-collection \
  --persona auditor \
  --min-severity low \
  --min-confidence high \
  --format plain \
  --color never \
  --render-links never \
  --show-audit-urls never \
  --no-progress \
  "${workflow_paths[@]}"
printf 'GitHub Actions security gate passed with zizmor %s across %d workflow file(s).\n' \
  "${ZIZMOR_VERSION}" "${#workflow_paths[@]}"
