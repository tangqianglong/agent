#!/usr/bin/env bash
set -Eeuo pipefail

readonly KUBERNETES_VERSION="1.36.0"
readonly KUBERNETES_SCHEMA_COMMIT="c8f4e61c63bc529749125ac566bccc6986e08d45"
readonly KUBERNETES_SCHEMA_BUNDLE_MANIFEST_SHA256="550b7bae217330e93e0398fc9ca452b200d3aa906b69038ac005a55256e0eba2"
readonly KUSTOMIZE_VERSION="5.8.1"
readonly KUSTOMIZE_LINUX_AMD64_SHA256="029a7f0f4e1932c52a0476cf02a0fd855c0bb85694b82c338fc648dcb53a819d"
readonly KUBECONFORM_VERSION="0.8.0"
readonly KUBECONFORM_TIMEOUT_SECONDS="180"
readonly KUBECONFORM_LINUX_AMD64_SHA256="9bc2bffbf71f261128533edaf912153948b7ff238f9a531ae6d34466ec287883"
readonly KUBE_LINTER_VERSION="0.8.3"
readonly KUBE_LINTER_LINUX_AMD64_SHA256="1a6d8419b11971372971fdbc22682b684ebfb7cf1c39591662d1b6ca736c41df"

fail() {
  printf 'Kubernetes production manifest gate failed: %s\n' "$*" >&2
  exit 1
}

artifact_contract_prepared="false"
artifact_contract_passed="false"
artifact_attempt_id=""
work_directory=""

cleanup() {
  local exit_code="$?"
  local failure_exit_code="${exit_code}"
  trap - EXIT

  if [[ "${artifact_contract_prepared}" == "true" && "${artifact_contract_passed}" != "true" ]]; then
    if (( failure_exit_code < 1 || failure_exit_code > 255 )); then
      failure_exit_code=1
    fi
    if ! python3 "${repository_root}/tools/ci/kubernetes_artifact_contract.py" fail \
      --repository-root "${repository_root}" \
      --attempt-id "${artifact_attempt_id}" \
      --exit-code "${failure_exit_code}" \
      --reason gate-failed; then
      printf 'Kubernetes artifact failure finalization failed; evidence must not be uploaded.\n' >&2
      exit_code=1
    fi
  fi

  if [[ -n "${work_directory}" && -d "${work_directory}" ]]; then
    rm -rf -- "${work_directory}"
  fi
  exit "${exit_code}"
}

download_verified_archive() {
  local url="$1"
  local expected_sha256="$2"
  local destination="$3"
  local cache_file_name="$4"
  local cache_path="${tool_download_cache}/${expected_sha256}-${cache_file_name}"
  local cache_temporary_path=""

  if [[ -f "${cache_path}" ]] \
    && printf '%s  %s\n' "${expected_sha256}" "${cache_path}" \
      | sha256sum --check --status -; then
    cp -- "${cache_path}" "${destination}"
    printf '%s  %s\n' "${expected_sha256}" "${destination}" \
      | sha256sum --check --status - \
      || fail "copied Kubernetes tool cache entry failed SHA-256 verification: ${cache_file_name}"
    printf 'Using verified Kubernetes tool cache entry: %s\n' "${cache_file_name}"
    return
  fi

  if [[ -e "${cache_path}" ]]; then
    printf 'Ignoring invalid Kubernetes tool cache entry: %s\n' "${cache_file_name}" >&2
  fi

  curl \
    --fail \
    --location \
    --proto '=https' \
    --tlsv1.2 \
    --retry 3 \
    --retry-all-errors \
    --connect-timeout 15 \
    --max-time 180 \
    --output "${destination}" \
    "${url}"
  printf '%s  %s\n' "${expected_sha256}" "${destination}" \
    | sha256sum --check --status - \
    || fail "download SHA-256 verification failed: ${url}"

  cache_temporary_path="$(mktemp "${tool_download_cache}/.${cache_file_name}.XXXXXX")" \
    || fail "could not allocate a Kubernetes tool cache staging file"
  if ! cp -- "${destination}" "${cache_temporary_path}"; then
    rm -f -- "${cache_temporary_path}"
    fail "could not stage Kubernetes tool cache entry: ${cache_file_name}"
  fi
  if ! printf '%s  %s\n' "${expected_sha256}" "${cache_temporary_path}" \
    | sha256sum --check --status -; then
    rm -f -- "${cache_temporary_path}"
    fail "refusing to publish an invalid Kubernetes tool cache entry: ${cache_file_name}"
  fi
  if ! mv -f -- "${cache_temporary_path}" "${cache_path}"; then
    rm -f -- "${cache_temporary_path}"
    fail "could not publish Kubernetes tool cache entry: ${cache_file_name}"
  fi
  printf '%s  %s\n' "${expected_sha256}" "${cache_path}" \
    | sha256sum --check --status - \
    || fail "published Kubernetes tool cache entry failed SHA-256 verification: ${cache_file_name}"
}

if (( $# > 1 )); then
  fail "usage: $0 [REPOSITORY_ROOT]"
fi

repository_root="${1:-.}"
repository_root="$(cd -- "${repository_root}" && pwd -P)"
case "$(uname -s)" in
  MINGW*|MSYS*|CYGWIN*)
    command -v cygpath >/dev/null 2>&1 || fail "cygpath is required for the Windows gate"
    powershell_binary="$(command -v pwsh.exe || command -v powershell.exe || true)"
    [[ -n "${powershell_binary}" ]] || fail "PowerShell is required for the Windows gate"
    windows_repository_root="$(cygpath -w -- "${repository_root}")"
    windows_gate="$(cygpath -w -- "${repository_root}/tools/ci/validate_kubernetes_manifests.ps1")"
    "${powershell_binary}" \
      -NoLogo \
      -NoProfile \
      -NonInteractive \
      -ExecutionPolicy Bypass \
      -File "${windows_gate}" \
      -RepositoryRoot "${windows_repository_root}"
    exit $?
    ;;
esac
temporary_root="${RUNNER_TEMP:-${TMPDIR:-/tmp}}"
[[ -d "${temporary_root}" ]] || fail "temporary root does not exist: ${temporary_root}"
if [[ -n "${CODING_AGENT_KUBERNETES_TOOL_CACHE:-}" ]]; then
  tool_cache_root="${CODING_AGENT_KUBERNETES_TOOL_CACHE}"
else
  tool_cache_root="${XDG_CACHE_HOME:-${HOME:-${temporary_root}}/.cache}/coding-agent/kubernetes-manifest-tools"
fi
tool_download_cache="${tool_cache_root}/downloads/linux-amd64"
mkdir -p "${tool_download_cache}"
tool_download_cache="$(cd -- "${tool_download_cache}" && pwd -P)"
work_directory="$(mktemp -d "${temporary_root%/}/coding-agent-kubernetes-gate.XXXXXX")"
trap cleanup EXIT

artifact_prepare_arguments=(
  prepare
  --repository-root "${repository_root}"
)
if [[ -n "${CODING_AGENT_KUBERNETES_ARTIFACT_ATTEMPT_ID:-}" ]]; then
  artifact_prepare_arguments+=(--attempt-id "${CODING_AGENT_KUBERNETES_ARTIFACT_ATTEMPT_ID}")
fi
artifact_attempt_id="$(
  python3 "${repository_root}/tools/ci/kubernetes_artifact_contract.py" \
    "${artifact_prepare_arguments[@]}"
)"
[[ -n "${artifact_attempt_id}" ]] || fail "artifact contract did not return an attempt ID"
artifact_contract_prepared="true"

tools_directory="${work_directory}/tools"
mkdir -p "${tools_directory}"

kustomize_archive="${work_directory}/kustomize.tar.gz"
kubeconform_archive="${work_directory}/kubeconform.tar.gz"
kube_linter_archive="${work_directory}/kube-linter.tar.gz"

download_verified_archive \
  "https://github.com/kubernetes-sigs/kustomize/releases/download/kustomize/v${KUSTOMIZE_VERSION}/kustomize_v${KUSTOMIZE_VERSION}_linux_amd64.tar.gz" \
  "${KUSTOMIZE_LINUX_AMD64_SHA256}" \
  "${kustomize_archive}" \
  "kustomize-v${KUSTOMIZE_VERSION}-linux-amd64.tar.gz"
download_verified_archive \
  "https://github.com/yannh/kubeconform/releases/download/v${KUBECONFORM_VERSION}/kubeconform-linux-amd64.tar.gz" \
  "${KUBECONFORM_LINUX_AMD64_SHA256}" \
  "${kubeconform_archive}" \
  "kubeconform-v${KUBECONFORM_VERSION}-linux-amd64.tar.gz"
download_verified_archive \
  "https://github.com/stackrox/kube-linter/releases/download/v${KUBE_LINTER_VERSION}/kube-linter-linux.tar.gz" \
  "${KUBE_LINTER_LINUX_AMD64_SHA256}" \
  "${kube_linter_archive}" \
  "kube-linter-v${KUBE_LINTER_VERSION}-linux-amd64.tar.gz"

tar --extract --gzip --file "${kustomize_archive}" --directory "${tools_directory}"
tar --extract --gzip --file "${kubeconform_archive}" --directory "${tools_directory}"
tar --extract --gzip --file "${kube_linter_archive}" --directory "${tools_directory}"

kustomize_binary="${tools_directory}/kustomize"
kubeconform_binary="${tools_directory}/kubeconform"
kube_linter_binary="${tools_directory}/kube-linter"
for binary in "${kustomize_binary}" "${kubeconform_binary}" "${kube_linter_binary}"; do
  [[ -x "${binary}" ]] || fail "verified tool binary is missing: ${binary}"
done

[[ "$("${kustomize_binary}" version)" == "v${KUSTOMIZE_VERSION}" ]] \
  || fail "unexpected kustomize version"
[[ "$("${kubeconform_binary}" -v)" == "v${KUBECONFORM_VERSION}" ]] \
  || fail "unexpected kubeconform version"
[[ "$("${kube_linter_binary}" version)" == "${KUBE_LINTER_VERSION}" ]] \
  || fail "unexpected kube-linter version"

python3 "${repository_root}/tools/ci/validate_kubernetes_production_contract.py" "${repository_root}"

# The contract CLI validates the same environment value before any artifact write.
artifacts_directory="${repository_root}/artifacts/kubernetes"
if [[ "${CODING_AGENT_KUBERNETES_ARTIFACT_ROOT+x}" == "x" ]]; then
  artifacts_directory="${CODING_AGENT_KUBERNETES_ARTIFACT_ROOT}/kubernetes"
fi
rendered_base="${artifacts_directory}/rendered-base.yaml"
rendered_azure_key_vault_overlay="${artifacts_directory}/rendered-azure-key-vault-overlay.yaml"
validation_input="${artifacts_directory}/validation-input.yaml"
schema_bundle_evidence="${artifacts_directory}/kubernetes-schema-bundle.json"

python3 "${repository_root}/tools/ci/verify_kubernetes_schema_bundle.py" \
  --repository-root "${repository_root}" \
  --evidence-output "${schema_bundle_evidence}"

"${kustomize_binary}" build \
  --load-restrictor LoadRestrictionsRootOnly \
  "${repository_root}/deploy/kubernetes" \
  > "${rendered_base}"
[[ -s "${rendered_base}" ]] || fail "kustomize produced an empty deployment manifest"

"${kustomize_binary}" build \
  --load-restrictor LoadRestrictionsRootOnly \
  "${repository_root}/deploy/kubernetes-overlays/azure-key-vault" \
  > "${rendered_azure_key_vault_overlay}"
[[ -s "${rendered_azure_key_vault_overlay}" ]] \
  || fail "kustomize produced an empty Azure Key Vault overlay manifest"

python3 "${repository_root}/tools/ci/validate_azure_key_vault_overlay.py" \
  "${repository_root}" \
  --rendered "${rendered_azure_key_vault_overlay}"

cat "${rendered_base}" > "${validation_input}"
printf '\n---\n' >> "${validation_input}"
cat "${repository_root}/deploy/kubernetes/sql-migration-job.yaml" >> "${validation_input}"
printf '\n---\n' >> "${validation_input}"
cat "${repository_root}/deploy/kubernetes/operations/developer-session-cleanup-rollback-preflight-job.yaml" >> "${validation_input}"

schema_location="${repository_root}/tools/ci/kubernetes-json-schema/v1.36.0-standalone-strict/{{.ResourceKind}}{{.KindSuffix}}.json"
python3 "${repository_root}/tools/ci/run_bounded_process.py" \
  --timeout-seconds "${KUBECONFORM_TIMEOUT_SECONDS}" \
  -- \
  "${kubeconform_binary}" \
  -exit-on-error \
  -strict \
  -summary \
  -output json \
  -kubernetes-version "${KUBERNETES_VERSION}" \
  -schema-location "${schema_location}" \
  "${validation_input}" \
  "${rendered_azure_key_vault_overlay}" \
  > "${artifacts_directory}/kubeconform.json"

kube_linter_checks=(
  default-service-account
  deprecated-service-account-field
  docker-sock
  drop-net-raw-capability
  duplicate-env-var
  env-var-secret
  exposed-services
  host-ipc
  host-network
  host-pid
  invalid-target-ports
  job-ttl-seconds-after-finished
  latest-tag
  liveness-port
  mismatching-selector
  no-anti-affinity
  no-extensions-v1beta
  no-read-only-root-fs
  non-existent-service-account
  non-isolated-pod
  pdb-max-unavailable
  pdb-min-available
  pdb-unhealthy-pod-eviction-policy
  privilege-escalation-container
  privileged-container
  readiness-port
  run-as-non-root
  sensitive-host-mounts
  ssh-port
  startup-port
  unsafe-proc-mount
  unsafe-sysctls
  unset-cpu-requirements
  unset-memory-requirements
  use-namespace
  writable-host-mount
)
kube_linter_arguments=(
  lint
  --do-not-auto-add-defaults
  --fail-if-no-objects-found
  --format json
  --output "${artifacts_directory}/kube-linter.json"
)
for check in "${kube_linter_checks[@]}"; do
  kube_linter_arguments+=(--include "${check}")
done
"${kube_linter_binary}" "${kube_linter_arguments[@]}" \
  "${validation_input}" "${rendered_azure_key_vault_overlay}"

{
  printf 'kubernetes=%s\n' "${KUBERNETES_VERSION}"
  printf 'kubernetes-schema-commit=%s\n' "${KUBERNETES_SCHEMA_COMMIT}"
  printf 'kubernetes-schema-bundle-manifest-sha256=%s\n' "${KUBERNETES_SCHEMA_BUNDLE_MANIFEST_SHA256}"
  printf 'kustomize=%s sha256=%s\n' "${KUSTOMIZE_VERSION}" "${KUSTOMIZE_LINUX_AMD64_SHA256}"
  printf 'kubeconform=%s sha256=%s\n' "${KUBECONFORM_VERSION}" "${KUBECONFORM_LINUX_AMD64_SHA256}"
  printf 'kube-linter=%s sha256=%s\n' "${KUBE_LINTER_VERSION}" "${KUBE_LINTER_LINUX_AMD64_SHA256}"
  sha256sum "${rendered_base}" "${rendered_azure_key_vault_overlay}" "${validation_input}"
} > "${artifacts_directory}/toolchain-and-input-sha256.txt"

python3 "${repository_root}/tools/ci/kubernetes_artifact_contract.py" complete \
  --repository-root "${repository_root}" \
  --attempt-id "${artifact_attempt_id}"
artifact_contract_passed="true"

printf 'Kubernetes v%s base and Azure Key Vault overlay render, strict schema and security lint gate passed.\n' "${KUBERNETES_VERSION}"
