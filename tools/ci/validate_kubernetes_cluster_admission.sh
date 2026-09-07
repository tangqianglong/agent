#!/usr/bin/env bash
set -Eeuo pipefail

readonly KIND_VERSION="0.32.0"
readonly KIND_LINUX_AMD64_SHA256="50030de23cf40a18505f20426f6a8506bedf13c6e509244bd1fa9463721b0f54"
readonly KUBECTL_VERSION="1.36.1"
readonly KUBECTL_LINUX_AMD64_SHA256="629d3f410e09bf49b64ae7079f7f0bda1191efed311f7d37fdbab0ad5b0ec2b7"
readonly KIND_NODE_VERSION="1.36.1"
readonly KIND_NODE_IMAGE="kindest/node:v1.36.1@sha256:348951e6430736c9a3f01b6f3c2d16ac6a789559b0fbcc2f7f9f65d11e212d3c"
readonly TLS_PROBE_IMAGE="mcr.microsoft.com/dotnet/aspnet:10.0.11-noble@sha256:a4556ed033fa96f984bb7a8d348851cb2d36b1281dd2420070045f664fbb5f94"
readonly ADMISSION_NAMESPACE="coding-agent-system"
readonly FIELD_MANAGER="coding-agent-cluster-admission-gate"

fail() {
  printf 'Kubernetes cluster admission gate failed: %s\n' "$*" >&2
  exit 1
}

download_verified_binary() {
  local url="$1"
  local expected_sha256="$2"
  local destination="$3"

  curl \
    --fail \
    --location \
    --proto '=https' \
    --tlsv1.2 \
    --retry 3 \
    --retry-all-errors \
    --connect-timeout 15 \
    --max-time 300 \
    --output "${destination}" \
    "${url}"
  printf '%s  %s\n' "${expected_sha256}" "${destination}" \
    | sha256sum --check --status - \
    || fail "binary SHA-256 verification failed: ${url}"
  chmod 0500 "${destination}"
}

if (( $# > 1 )); then
  fail "usage: $0 [REPOSITORY_ROOT]"
fi

[[ "$(uname -s)" == "Linux" ]] || fail "this real-cluster gate requires Linux"
case "$(uname -m)" in
  x86_64|amd64) ;;
  *) fail "this pinned real-cluster gate requires linux-amd64" ;;
esac

for required_command in curl docker python3 sha256sum timeout; do
  command -v "${required_command}" >/dev/null 2>&1 \
    || fail "required command is unavailable: ${required_command}"
done

repository_root="${1:-.}"
repository_root="$(cd -- "${repository_root}" && pwd -P)"
temporary_root="${RUNNER_TEMP:-${TMPDIR:-/tmp}}"
[[ -d "${temporary_root}" ]] || fail "temporary root does not exist: ${temporary_root}"
temporary_root="$(cd -- "${temporary_root}" && pwd -P)"
cluster_name="ca-admission-$$-${RANDOM}"
[[ "${cluster_name}" =~ ^ca-admission-[0-9]+-[0-9]+$ ]] \
  || fail "refusing unsafe generated kind cluster name: ${cluster_name}"

artifact_contract_prepared=false
artifact_contract_terminal=false
artifact_attempt_id=""
gate_body_passed=false
cluster_creation_started=false
work_directory=""
tools_directory=""
kind_binary=""
kubectl_binary=""
kubeconfig=""
artifacts_directory="${repository_root}/artifacts/kubernetes-cluster-admission"

cleanup() {
  local original_status="${1}"
  local final_status="${original_status}"
  local failure_reason="gate-failed"
  local cluster_observed_before_cleanup=false
  local export_logs_attempted=false
  local export_logs_succeeded=false
  local delete_attempted=false
  local delete_succeeded=false
  local cluster_absence_verified=false
  local temporary_directory_removed=false
  local pre_cleanup_list_succeeded=false
  local post_cleanup_list_succeeded=false
  trap - EXIT HUP INT TERM
  set +e

  if (( final_status < 0 || final_status > 255 )); then
    final_status=1
  fi

  if [[ "${artifact_contract_prepared}" == "true" \
    && "${cluster_creation_started}" == "true" \
    && -x "${kind_binary}" ]]; then
    if timeout 30s "${kind_binary}" get clusters \
      > "${artifacts_directory}/kind-pre-cleanup-clusters.stdout.txt" \
      2> "${artifacts_directory}/kind-pre-cleanup-clusters.stderr.txt"; then
      pre_cleanup_list_succeeded=true
      if grep --fixed-strings --line-regexp --quiet \
        "${cluster_name}" \
        "${artifacts_directory}/kind-pre-cleanup-clusters.stdout.txt"; then
        cluster_observed_before_cleanup=true
        if mkdir -p "${artifacts_directory}/kind-logs"; then
          export_logs_attempted=true
          if timeout 120s "${kind_binary}" export logs \
            "${artifacts_directory}/kind-logs" \
            --name "${cluster_name}" \
            > "${artifacts_directory}/kind-export-logs.stdout.txt" \
            2> "${artifacts_directory}/kind-export-logs.stderr.txt"; then
            export_logs_succeeded=true
          else
            printf 'Kubernetes cluster admission gate failed to export kind diagnostics: %s\n' \
              "${cluster_name}" >&2
            final_status=1
          fi
        else
          printf 'Kubernetes cluster admission gate failed to create kind diagnostic directory.\n' >&2
          final_status=1
        fi

        delete_attempted=true
        if timeout 120s "${kind_binary}" delete cluster --name "${cluster_name}" \
          > "${artifacts_directory}/kind-delete.stdout.txt" \
          2> "${artifacts_directory}/kind-delete.stderr.txt"; then
          delete_succeeded=true
        else
          printf 'Kubernetes cluster admission gate failed to delete kind cluster: %s\n' \
            "${cluster_name}" >&2
          final_status=1
        fi
      else
        printf 'Kubernetes cluster admission gate could not find its started kind cluster: %s\n' \
          "${cluster_name}" >&2
        final_status=1
      fi
    else
      printf 'Kubernetes cluster admission gate failed to enumerate kind clusters before cleanup.\n' >&2
      final_status=1
    fi

    if timeout 30s "${kind_binary}" get clusters \
      > "${artifacts_directory}/kind-post-cleanup-clusters.stdout.txt" \
      2> "${artifacts_directory}/kind-post-cleanup-clusters.stderr.txt"; then
      post_cleanup_list_succeeded=true
      if ! grep --fixed-strings --line-regexp --quiet \
        "${cluster_name}" \
        "${artifacts_directory}/kind-post-cleanup-clusters.stdout.txt"; then
        cluster_absence_verified=true
      else
        printf 'Kubernetes cluster admission gate left a kind cluster behind: %s\n' \
          "${cluster_name}" >&2
        final_status=1
      fi
    else
      printf 'Kubernetes cluster admission gate failed to enumerate kind clusters after cleanup.\n' >&2
      final_status=1
    fi
  fi

  if [[ -n "${work_directory}" ]]; then
    case "${work_directory}" in
      "${temporary_root}"/coding-agent-kubernetes-cluster-admission.*)
        if [[ -d "${work_directory}" && ! -L "${work_directory}" ]] \
          && rm -rf -- "${work_directory}" \
          && [[ ! -e "${work_directory}" && ! -L "${work_directory}" ]]; then
          temporary_directory_removed=true
        else
          printf 'Kubernetes cluster admission gate failed to remove temporary directory: %s\n' \
            "${work_directory}" >&2
          final_status=1
        fi
        ;;
      *)
        printf 'Kubernetes cluster admission gate cleanup refused unsafe temporary directory: %s\n' \
          "${work_directory}" >&2
        final_status=1
        ;;
    esac
  fi

  if [[ "${artifact_contract_prepared}" == "true" ]]; then
    if ! GATE_ARTIFACT_ATTEMPT_ID="${artifact_attempt_id}" \
      GATE_CLUSTER_NAME="${cluster_name}" \
      GATE_ORIGINAL_EXIT_CODE="${original_status}" \
      GATE_BODY_PASSED="${gate_body_passed}" \
      GATE_CLUSTER_CREATION_STARTED="${cluster_creation_started}" \
      GATE_CLUSTER_OBSERVED="${cluster_observed_before_cleanup}" \
      GATE_PRE_CLEANUP_LIST_SUCCEEDED="${pre_cleanup_list_succeeded}" \
      GATE_EXPORT_ATTEMPTED="${export_logs_attempted}" \
      GATE_EXPORT_SUCCEEDED="${export_logs_succeeded}" \
      GATE_DELETE_ATTEMPTED="${delete_attempted}" \
      GATE_DELETE_SUCCEEDED="${delete_succeeded}" \
      GATE_POST_CLEANUP_LIST_SUCCEEDED="${post_cleanup_list_succeeded}" \
      GATE_ABSENCE_VERIFIED="${cluster_absence_verified}" \
      GATE_TEMPORARY_DIRECTORY_REMOVED="${temporary_directory_removed}" \
      python3 - "${artifacts_directory}/cluster-cleanup-evidence.json" <<'PY'
import json
import os
import pathlib
import sys
import uuid

output = pathlib.Path(sys.argv[1])

def boolean(name: str) -> bool:
    value = os.environ[name]
    if value not in {"true", "false"}:
        raise SystemExit(f"invalid cleanup boolean {name}: {value!r}")
    return value == "true"

document = {
    "schema": "coding-agent-kubernetes-cluster-cleanup/v1",
    "artifactAttemptId": os.environ["GATE_ARTIFACT_ATTEMPT_ID"],
    "ephemeralClusterName": os.environ["GATE_CLUSTER_NAME"],
    "originalExitCode": int(os.environ["GATE_ORIGINAL_EXIT_CODE"]),
    "gateBodyPassed": boolean("GATE_BODY_PASSED"),
    "clusterCreationStarted": boolean("GATE_CLUSTER_CREATION_STARTED"),
    "clusterObservedBeforeCleanup": boolean("GATE_CLUSTER_OBSERVED"),
    "preCleanupEnumerationSucceeded": boolean("GATE_PRE_CLEANUP_LIST_SUCCEEDED"),
    "exportLogsAttempted": boolean("GATE_EXPORT_ATTEMPTED"),
    "exportLogsSucceeded": boolean("GATE_EXPORT_SUCCEEDED"),
    "deleteAttempted": boolean("GATE_DELETE_ATTEMPTED"),
    "deleteSucceeded": boolean("GATE_DELETE_SUCCEEDED"),
    "postCleanupEnumerationSucceeded": boolean("GATE_POST_CLEANUP_LIST_SUCCEEDED"),
    "clusterAbsenceVerified": boolean("GATE_ABSENCE_VERIFIED"),
    "temporaryDirectoryRemoved": boolean("GATE_TEMPORARY_DIRECTORY_REMOVED"),
}
temporary = output.parent.parent / f".cluster-cleanup-evidence.{uuid.uuid4().hex}.tmp"
try:
    temporary.write_text(
        json.dumps(document, indent=2, sort_keys=True) + "\n",
        encoding="utf-8",
        newline="\n",
    )
    temporary.replace(output)
finally:
    temporary.unlink(missing_ok=True)
PY
    then
      printf 'Kubernetes cluster admission gate failed to publish cleanup evidence.\n' >&2
      final_status=1
    fi

    if [[ "${gate_body_passed}" == "true" && "${final_status}" -eq 0 ]]; then
      if python3 "${repository_root}/tools/ci/kubernetes_cluster_admission_artifact_contract.py" complete \
        --repository-root "${repository_root}" \
        --attempt-id "${artifact_attempt_id}"; then
        artifact_contract_terminal=true
      else
        printf 'Kubernetes cluster admission passed, but evidence completion failed.\n' >&2
        final_status=1
        failure_reason="evidence-finalization"
      fi
    elif [[ "${gate_body_passed}" == "true" ]]; then
      failure_reason="cleanup-failed"
    fi

    if [[ "${artifact_contract_terminal}" != "true" ]]; then
      if (( final_status < 1 || final_status > 255 )); then
        final_status=1
      fi
      if ! python3 "${repository_root}/tools/ci/kubernetes_cluster_admission_artifact_contract.py" fail \
        --repository-root "${repository_root}" \
        --attempt-id "${artifact_attempt_id}" \
        --exit-code "${final_status}" \
        --reason "${failure_reason}"; then
        printf 'Kubernetes cluster admission artifact failure finalization failed; evidence must not be uploaded.\n' >&2
        final_status=1
      else
        artifact_contract_terminal=true
      fi
    fi
  fi

  if [[ "${gate_body_passed}" == "true" && "${final_status}" -eq 0 ]]; then
    printf 'Kubernetes v%s real API server admission and Docker TLS materialization runtime gate passed with kind v%s.\n' \
      "${KIND_NODE_VERSION}" "${KIND_VERSION}"
  fi
  exit "${final_status}"
}

handle_signal() {
  local exit_code="${1}"
  trap - HUP INT TERM
  exit "${exit_code}"
}

artifact_prepare_arguments=(
  prepare
  --repository-root "${repository_root}"
)
if [[ -n "${CODING_AGENT_KUBERNETES_CLUSTER_ADMISSION_ARTIFACT_ATTEMPT_ID:-}" ]]; then
  artifact_prepare_arguments+=(
    --attempt-id "${CODING_AGENT_KUBERNETES_CLUSTER_ADMISSION_ARTIFACT_ATTEMPT_ID}"
  )
fi
artifact_attempt_id="$(
  python3 "${repository_root}/tools/ci/kubernetes_cluster_admission_artifact_contract.py" \
    "${artifact_prepare_arguments[@]}"
)"
[[ -n "${artifact_attempt_id}" ]] || fail "cluster-admission artifact contract did not return an attempt ID"
artifact_contract_prepared=true

trap 'cleanup "$?"' EXIT
trap 'handle_signal 129' HUP
trap 'handle_signal 130' INT
trap 'handle_signal 143' TERM

work_directory="$(mktemp -d "${temporary_root%/}/coding-agent-kubernetes-cluster-admission.XXXXXX")"
tools_directory="${work_directory}/tools"
kind_binary="${tools_directory}/kind"
kubectl_binary="${tools_directory}/kubectl"
kubeconfig="${work_directory}/kubeconfig"

mkdir -p "${tools_directory}"

run_captured() {
  local label="$1"
  shift
  local stdout_path="${artifacts_directory}/${label}.stdout.txt"
  local stderr_path="${artifacts_directory}/${label}.stderr.txt"
  local status

  if "$@" > "${stdout_path}" 2> "${stderr_path}"; then
    cat "${stdout_path}"
    if [[ -s "${stderr_path}" ]]; then
      cat "${stderr_path}" >&2
    fi
    return 0
  else
    status=$?
  fi

  cat "${stdout_path}" >&2 || true
  cat "${stderr_path}" >&2 || true
  fail "${label} failed with exit code ${status}; see ${artifacts_directory}"
}

run_server_side_admission() {
  local label="$1"
  local manifest="$2"

  [[ -s "${manifest}" ]] || fail "admission input is missing or empty: ${manifest}"
  run_captured \
    "${label}-admission" \
    timeout 90s \
    "${kubectl_binary}" \
    --kubeconfig "${kubeconfig}" \
    --request-timeout=30s \
    apply \
    --server-side \
    --dry-run=server \
    --field-manager "${FIELD_MANAGER}" \
    --filename "${manifest}"
}

rendered_base="${repository_root}/artifacts/kubernetes/rendered-base.yaml"
namespace_manifest="${repository_root}/deploy/kubernetes/namespace.yaml"
sql_migration_manifest="${repository_root}/deploy/kubernetes/sql-migration-job.yaml"
cleanup_preflight_manifest="${repository_root}/deploy/kubernetes/operations/developer-session-cleanup-rollback-preflight-job.yaml"
submission_admission_manifest="${repository_root}/deploy/kubernetes/operations/submission-admission-control-job.yaml"
for required_input in \
  "${rendered_base}" \
  "${namespace_manifest}" \
  "${sql_migration_manifest}" \
  "${cleanup_preflight_manifest}" \
  "${submission_admission_manifest}"; do
  [[ -s "${required_input}" ]] || fail "required admission input is missing or empty: ${required_input}"
done

download_verified_binary \
  "https://github.com/kubernetes-sigs/kind/releases/download/v${KIND_VERSION}/kind-linux-amd64" \
  "${KIND_LINUX_AMD64_SHA256}" \
  "${kind_binary}"
download_verified_binary \
  "https://dl.k8s.io/release/v${KUBECTL_VERSION}/bin/linux/amd64/kubectl" \
  "${KUBECTL_LINUX_AMD64_SHA256}" \
  "${kubectl_binary}"

timeout 30s "${kind_binary}" version > "${artifacts_directory}/kind-version.txt"
grep --extended-regexp --quiet "^kind v${KIND_VERSION}([[:space:]]|$)" \
  "${artifacts_directory}/kind-version.txt" \
  || fail "unexpected kind version"
timeout 30s "${kubectl_binary}" version --client --output=json \
  > "${artifacts_directory}/kubectl-client-version.json"
python3 - "${artifacts_directory}/kubectl-client-version.json" "v${KUBECTL_VERSION}" <<'PY'
import json
import sys

path, expected = sys.argv[1:]
document = json.loads(open(path, encoding="utf-8").read())
observed = document.get("clientVersion", {}).get("gitVersion")
if observed != expected:
    raise SystemExit(f"unexpected kubectl client version: {observed!r}; expected {expected!r}")
PY

timeout 30s docker info --format '{{json .ServerVersion}}' \
  > "${artifacts_directory}/docker-server-version.json" \
  2> "${artifacts_directory}/docker-info.stderr.txt" \
  || fail "Docker daemon is unavailable; kind admission cannot be verified"

(
  cd -- "${repository_root}"
  sha256sum \
    "artifacts/kubernetes/rendered-base.yaml" \
    "deploy/kubernetes/namespace.yaml" \
    "deploy/kubernetes/sql-migration-job.yaml" \
    "deploy/kubernetes/operations/developer-session-cleanup-rollback-preflight-job.yaml" \
    "deploy/kubernetes/operations/submission-admission-control-job.yaml"
) > "${artifacts_directory}/input-sha256.txt"
sha256sum "${kind_binary}" "${kubectl_binary}" \
  > "${artifacts_directory}/downloaded-tool-sha256.txt"

cluster_creation_started=true
run_captured \
  "kind-create" \
  timeout 600s \
  "${kind_binary}" create cluster \
  --name "${cluster_name}" \
  --image "${KIND_NODE_IMAGE}" \
  --wait 180s \
  --kubeconfig "${kubeconfig}"

timeout 30s "${kind_binary}" get nodes --name "${cluster_name}" \
  > "${artifacts_directory}/kind-nodes.txt"
mapfile -t kind_nodes < "${artifacts_directory}/kind-nodes.txt"
(( ${#kind_nodes[@]} == 1 )) || fail "expected exactly one kind control-plane node"
node_name="${kind_nodes[0]}"
[[ "${node_name}" == "${cluster_name}-control-plane" ]] \
  || fail "unexpected kind node name: ${node_name}"
observed_node_image="$(timeout 30s docker inspect --format '{{.Config.Image}}' "${node_name}")"
[[ "${observed_node_image}" == "${KIND_NODE_IMAGE}" ]] \
  || fail "kind node uses unexpected image: ${observed_node_image}"
timeout 30s docker inspect "${node_name}" > "${work_directory}/kind-node-container-inspect.json"
python3 - \
  "${work_directory}/kind-node-container-inspect.json" \
  "${artifacts_directory}/kind-node-container-identity.json" <<'PY'
import json
import pathlib
import sys

source, destination = map(pathlib.Path, sys.argv[1:])
items = json.loads(source.read_text(encoding="utf-8"))
if len(items) != 1:
    raise SystemExit(f"unexpected node inspect result count: {len(items)}")
item = items[0]
document = {
    "containerId": item.get("Id"),
    "containerName": item.get("Name"),
    "configuredImage": item.get("Config", {}).get("Image"),
    "imageId": item.get("Image"),
    "status": item.get("State", {}).get("Status"),
}
destination.write_text(
    json.dumps(document, indent=2, sort_keys=True) + "\n",
    encoding="utf-8",
    newline="\n",
)
PY
timeout 30s docker image inspect "${KIND_NODE_IMAGE}" \
  > "${artifacts_directory}/kind-node-image-identity.json"

timeout 60s "${kubectl_binary}" --kubeconfig "${kubeconfig}" --request-timeout=30s version --output=json \
  > "${artifacts_directory}/kubernetes-version.json"
python3 - "${artifacts_directory}/kubernetes-version.json" "v${KIND_NODE_VERSION}" <<'PY'
import json
import sys

path, expected = sys.argv[1:]
document = json.loads(open(path, encoding="utf-8").read())
client = document.get("clientVersion", {}).get("gitVersion")
server = document.get("serverVersion", {}).get("gitVersion")
if client != expected or server != expected:
    raise SystemExit(
        f"unexpected Kubernetes versions: client={client!r}, server={server!r}, expected={expected!r}"
    )
PY

# Persist the restricted Namespace first. A dry-run-only Namespace would not make its
# Pod Security labels part of admission for the Deployment and Job requests below.
run_captured \
  "namespace-apply" \
  timeout 90s \
  "${kubectl_binary}" \
  --kubeconfig "${kubeconfig}" \
  --request-timeout=30s \
  apply \
  --server-side \
  --field-manager "${FIELD_MANAGER}" \
  --filename "${namespace_manifest}"
timeout 60s "${kubectl_binary}" \
  --kubeconfig "${kubeconfig}" \
  --request-timeout=30s \
  get namespace "${ADMISSION_NAMESPACE}" \
  --output=json \
  > "${artifacts_directory}/namespace-live.json"
python3 - "${artifacts_directory}/namespace-live.json" <<'PY'
import json
import sys

document = json.loads(open(sys.argv[1], encoding="utf-8").read())
labels = document.get("metadata", {}).get("labels", {})
expected = {
    "pod-security.kubernetes.io/enforce": "restricted",
    "pod-security.kubernetes.io/enforce-version": "v1.36",
    "pod-security.kubernetes.io/audit": "restricted",
    "pod-security.kubernetes.io/audit-version": "v1.36",
    "pod-security.kubernetes.io/warn": "restricted",
    "pod-security.kubernetes.io/warn-version": "v1.36",
}
observed = {key: labels.get(key) for key in expected}
if observed != expected:
    raise SystemExit(f"live Namespace Pod Security labels differ: {observed!r}")
PY

run_server_side_admission "rendered-base" "${rendered_base}"
run_server_side_admission "sql-migration" "${sql_migration_manifest}"
run_server_side_admission "cleanup-rollback-preflight" "${cleanup_preflight_manifest}"
run_server_side_admission "submission-admission-control" "${submission_admission_manifest}"

# Exercise the exact Secret -> non-root init container -> private tmpfs materialization pattern
# against a real kubelet. This closes the ownership/mode gap that schema and admission checks
# cannot prove: the application-facing key must be a UID/GID 1654 regular file with mode 0400.
tls_probe_manifest="${artifacts_directory}/docker-tls-materialization-probe.yaml"
cat > "${tls_probe_manifest}" <<EOF
apiVersion: v1
kind: Secret
metadata:
  name: coding-agent-docker-client-tls-probe-v0000
  namespace: ${ADMISSION_NAMESPACE}
type: Opaque
immutable: true
stringData:
  ca.pem: probe-ca
  cert.pem: probe-cert
  key.pem: probe-key
---
apiVersion: batch/v1
kind: Job
metadata:
  name: coding-agent-docker-tls-materialization-probe
  namespace: ${ADMISSION_NAMESPACE}
  labels:
    app.kubernetes.io/name: coding-agent
    app.kubernetes.io/component: docker-tls-materialization-probe
spec:
  backoffLimit: 0
  template:
    metadata:
      labels:
        app.kubernetes.io/name: coding-agent
        app.kubernetes.io/component: docker-tls-materialization-probe
    spec:
      automountServiceAccountToken: false
      enableServiceLinks: false
      restartPolicy: Never
      securityContext:
        runAsNonRoot: true
        runAsUser: 1654
        runAsGroup: 1654
        fsGroup: 1654
        fsGroupChangePolicy: OnRootMismatch
        supplementalGroupsPolicy: Strict
        seccompProfile:
          type: RuntimeDefault
      initContainers:
        - name: materialize-docker-client-tls
          image: ${TLS_PROBE_IMAGE}
          imagePullPolicy: IfNotPresent
          command:
            - /bin/sh
            - -ceu
            - |
              source_directory=/var/run/coding-agent/docker-client-source
              destination_directory=/var/run/coding-agent/docker-client
              umask 077
              test -d "\${source_directory}"
              test -d "\${destination_directory}"
              test -z "\$(find "\${destination_directory}" -mindepth 1 -maxdepth 1 -print -quit)"
              for name in ca.pem cert.pem key.pem; do
                source_path="\${source_directory}/\${name}"
                destination_path="\${destination_directory}/\${name}"
                test -f "\${source_path}"
                test -s "\${source_path}"
                install -m 0400 -- "\${source_path}" "\${destination_path}"
                test -f "\${destination_path}"
                test ! -L "\${destination_path}"
                test "\$(stat -c '%u:%g:%a' "\${destination_path}")" = "1654:1654:400"
              done
          resources:
            requests:
              cpu: 10m
              memory: 16Mi
            limits:
              cpu: 100m
              memory: 64Mi
          securityContext:
            runAsNonRoot: true
            runAsUser: 1654
            runAsGroup: 1654
            allowPrivilegeEscalation: false
            readOnlyRootFilesystem: true
            capabilities:
              drop: ["ALL"]
          volumeMounts:
            - name: docker-client-tls-source
              mountPath: /var/run/coding-agent/docker-client-source
              readOnly: true
            - name: docker-client-tls-material
              mountPath: /var/run/coding-agent/docker-client
      containers:
        - name: verify-docker-client-tls
          image: ${TLS_PROBE_IMAGE}
          imagePullPolicy: IfNotPresent
          command:
            - /bin/sh
            - -ceu
            - |
              destination_directory=/var/run/secrets/coding-agent/docker-client
              for name in ca.pem cert.pem key.pem; do
                path="\${destination_directory}/\${name}"
                test -f "\${path}"
                test ! -L "\${path}"
                observed="\$(stat -c '%u:%g:%a' "\${path}")"
                test "\${observed}" = "1654:1654:400"
                printf '%s %s\\n' "\${name}" "\${observed}"
              done
              test "\$(cat "\${destination_directory}/ca.pem")" = probe-ca
              test "\$(cat "\${destination_directory}/cert.pem")" = probe-cert
              test "\$(cat "\${destination_directory}/key.pem")" = probe-key
              printf 'docker TLS materialization probe passed\\n'
          resources:
            requests:
              cpu: 10m
              memory: 16Mi
            limits:
              cpu: 100m
              memory: 64Mi
          securityContext:
            runAsNonRoot: true
            runAsUser: 1654
            runAsGroup: 1654
            allowPrivilegeEscalation: false
            readOnlyRootFilesystem: true
            capabilities:
              drop: ["ALL"]
          volumeMounts:
            - name: docker-client-tls-material
              mountPath: /var/run/secrets/coding-agent/docker-client
              readOnly: true
      volumes:
        - name: docker-client-tls-source
          secret:
            secretName: coding-agent-docker-client-tls-probe-v0000
            optional: false
            defaultMode: 288
            items:
              - key: ca.pem
                path: ca.pem
                mode: 288
              - key: cert.pem
                path: cert.pem
                mode: 288
              - key: key.pem
                path: key.pem
                mode: 288
        - name: docker-client-tls-material
          emptyDir:
            medium: Memory
            sizeLimit: 4Mi
EOF

run_captured \
  "docker-tls-materialization-probe-apply" \
  timeout 90s \
  "${kubectl_binary}" \
  --kubeconfig "${kubeconfig}" \
  --request-timeout=30s \
  apply \
  --server-side \
  --field-manager "${FIELD_MANAGER}" \
  --filename "${tls_probe_manifest}"
run_captured \
  "docker-tls-materialization-probe-wait" \
  timeout 300s \
  "${kubectl_binary}" \
  --kubeconfig "${kubeconfig}" \
  --request-timeout=30s \
  wait \
  --for=condition=complete \
  --timeout=240s \
  job/coding-agent-docker-tls-materialization-probe \
  --namespace "${ADMISSION_NAMESPACE}"

"${kubectl_binary}" \
  --kubeconfig "${kubeconfig}" \
  --request-timeout=30s \
  get job coding-agent-docker-tls-materialization-probe \
  --namespace "${ADMISSION_NAMESPACE}" \
  --output=json \
  > "${artifacts_directory}/docker-tls-materialization-probe-job-live.json"
"${kubectl_binary}" \
  --kubeconfig "${kubeconfig}" \
  --request-timeout=30s \
  get pods \
  --namespace "${ADMISSION_NAMESPACE}" \
  --selector app.kubernetes.io/component=docker-tls-materialization-probe \
  --output=json \
  > "${artifacts_directory}/docker-tls-materialization-probe-pods-live.json"

probe_pod_name="$(python3 - "${artifacts_directory}/docker-tls-materialization-probe-pods-live.json" <<'PY'
import json
import sys

document = json.loads(open(sys.argv[1], encoding="utf-8").read())
items = document.get("items", [])
if len(items) != 1:
    raise SystemExit(f"expected exactly one TLS materialization probe Pod; observed {len(items)}")
pod = items[0]
if pod.get("status", {}).get("phase") != "Succeeded":
    raise SystemExit(f"TLS materialization probe Pod did not succeed: {pod.get('status', {}).get('phase')!r}")
for field, expected in (("initContainerStatuses", "materialize-docker-client-tls"), ("containerStatuses", "verify-docker-client-tls")):
    statuses = pod.get("status", {}).get(field, [])
    if len(statuses) != 1 or statuses[0].get("name") != expected:
        raise SystemExit(f"unexpected {field}: {statuses!r}")
    terminated = statuses[0].get("state", {}).get("terminated", {})
    if terminated.get("exitCode") != 0 or terminated.get("reason") != "Completed":
        raise SystemExit(f"unsuccessful {field}: {terminated!r}")
name = pod.get("metadata", {}).get("name")
if not isinstance(name, str) or not name.startswith("coding-agent-docker-tls-materialization-probe-"):
    raise SystemExit(f"unexpected TLS materialization probe Pod name: {name!r}")
print(name)
PY
)"
[[ "${probe_pod_name}" =~ ^coding-agent-docker-tls-materialization-probe-[a-z0-9]+$ ]] \
  || fail "unsafe TLS materialization probe Pod name: ${probe_pod_name}"
run_captured \
  "docker-tls-materialization-probe-init-logs" \
  timeout 60s \
  "${kubectl_binary}" \
  --kubeconfig "${kubeconfig}" \
  --request-timeout=30s \
  logs "${probe_pod_name}" \
  --namespace "${ADMISSION_NAMESPACE}" \
  --container materialize-docker-client-tls
run_captured \
  "docker-tls-materialization-probe-verify-logs" \
  timeout 60s \
  "${kubectl_binary}" \
  --kubeconfig "${kubeconfig}" \
  --request-timeout=30s \
  logs "${probe_pod_name}" \
  --namespace "${ADMISSION_NAMESPACE}" \
  --container verify-docker-client-tls
python3 - "${artifacts_directory}/docker-tls-materialization-probe-verify-logs.stdout.txt" <<'PY'
import pathlib
import sys

observed = pathlib.Path(sys.argv[1]).read_text(encoding="utf-8").splitlines()
expected = [
    "ca.pem 1654:1654:400",
    "cert.pem 1654:1654:400",
    "key.pem 1654:1654:400",
    "docker TLS materialization probe passed",
]
if observed != expected:
    raise SystemExit(f"unexpected TLS materialization runtime evidence: {observed!r}")
PY

GATE_KIND_VERSION="${KIND_VERSION}" \
GATE_KUBECTL_VERSION="${KUBECTL_VERSION}" \
GATE_NODE_IMAGE="${KIND_NODE_IMAGE}" \
GATE_TLS_PROBE_IMAGE="${TLS_PROBE_IMAGE}" \
GATE_CLUSTER_NAME="${cluster_name}" \
GATE_ARTIFACT_ATTEMPT_ID="${artifact_attempt_id}" \
GATE_GITHUB_SHA="${GITHUB_SHA:-}" \
GATE_GITHUB_RUN_ID="${GITHUB_RUN_ID:-}" \
GATE_GITHUB_RUN_ATTEMPT="${GITHUB_RUN_ATTEMPT:-}" \
GATE_GITHUB_JOB="${GITHUB_JOB:-}" \
python3 - "${artifacts_directory}/admission-evidence.json" <<'PY'
import datetime
import hashlib
import json
import os
import pathlib
import sys
import uuid

output = pathlib.Path(sys.argv[1])
evidence_dir = output.parent
evidence_files = (
    "input-sha256.txt",
    "downloaded-tool-sha256.txt",
    "kind-version.txt",
    "kubectl-client-version.json",
    "docker-server-version.json",
    "kind-create.stdout.txt",
    "kind-create.stderr.txt",
    "kind-nodes.txt",
    "kind-node-container-identity.json",
    "kind-node-image-identity.json",
    "kubernetes-version.json",
    "namespace-apply.stdout.txt",
    "namespace-apply.stderr.txt",
    "namespace-live.json",
    "rendered-base-admission.stdout.txt",
    "rendered-base-admission.stderr.txt",
    "sql-migration-admission.stdout.txt",
    "sql-migration-admission.stderr.txt",
    "cleanup-rollback-preflight-admission.stdout.txt",
    "cleanup-rollback-preflight-admission.stderr.txt",
    "submission-admission-control-admission.stdout.txt",
    "submission-admission-control-admission.stderr.txt",
    "docker-tls-materialization-probe.yaml",
    "docker-tls-materialization-probe-apply.stdout.txt",
    "docker-tls-materialization-probe-apply.stderr.txt",
    "docker-tls-materialization-probe-wait.stdout.txt",
    "docker-tls-materialization-probe-wait.stderr.txt",
    "docker-tls-materialization-probe-job-live.json",
    "docker-tls-materialization-probe-pods-live.json",
    "docker-tls-materialization-probe-init-logs.stdout.txt",
    "docker-tls-materialization-probe-init-logs.stderr.txt",
    "docker-tls-materialization-probe-verify-logs.stdout.txt",
    "docker-tls-materialization-probe-verify-logs.stderr.txt",
)
hashes = {}
for name in evidence_files:
    path = evidence_dir / name
    if not path.is_file():
        raise SystemExit(f"required admission evidence is missing: {path}")
    hashes[name] = hashlib.sha256(path.read_bytes()).hexdigest()

document = {
    "schema": "coding-agent-kubernetes-cluster-admission/v3",
    "result": "passed",
    "artifactAttemptId": os.environ["GATE_ARTIFACT_ATTEMPT_ID"],
    "verifiedAtUtc": datetime.datetime.now(datetime.timezone.utc).isoformat(),
    "kindVersion": os.environ["GATE_KIND_VERSION"],
    "kubectlVersion": os.environ["GATE_KUBECTL_VERSION"],
    "nodeImage": os.environ["GATE_NODE_IMAGE"],
    "tlsMaterializationProbeImage": os.environ["GATE_TLS_PROBE_IMAGE"],
    "ephemeralClusterName": os.environ["GATE_CLUSTER_NAME"],
    "sourceCommit": os.environ["GATE_GITHUB_SHA"] or None,
    "githubRunId": os.environ["GATE_GITHUB_RUN_ID"] or None,
    "githubRunAttempt": os.environ["GATE_GITHUB_RUN_ATTEMPT"] or None,
    "githubJob": os.environ["GATE_GITHUB_JOB"] or None,
    "namespacePersistedBeforeAdmission": True,
    "serverSideDryRun": True,
    "runtimeTlsMaterializationProbe": True,
    "admissionInputs": [
        "artifacts/kubernetes/rendered-base.yaml",
        "deploy/kubernetes/sql-migration-job.yaml",
        "deploy/kubernetes/operations/developer-session-cleanup-rollback-preflight-job.yaml",
        "deploy/kubernetes/operations/submission-admission-control-job.yaml",
    ],
    "evidenceSha256": hashes,
    "limitations": [
        "The single-node ephemeral kind cluster verifies API admission plus one isolated Secret/fsGroup/init/emptyDir runtime probe.",
        "It does not start production workloads, validate certificate semantics, verify storage classes, or exercise a production CNI/CSI/ingress stack.",
    ],
}
temporary = output.parent.parent / f".cluster-admission-evidence.{uuid.uuid4().hex}.tmp"
try:
    temporary.write_text(
        json.dumps(document, indent=2, sort_keys=True) + "\n",
        encoding="utf-8",
        newline="\n",
    )
    temporary.replace(output)
finally:
    temporary.unlink(missing_ok=True)
PY

gate_body_passed=true
