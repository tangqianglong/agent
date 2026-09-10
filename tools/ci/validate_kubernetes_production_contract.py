#!/usr/bin/env python3
"""Fail-closed repository contract for the production Kubernetes deployment boundary."""

from __future__ import annotations

import argparse
import hashlib
import importlib.util
import re
import sys
from pathlib import Path

KUBERNETES_VERSION = "1.36.0"
POD_SECURITY_VERSION = "v1.36"
KUBERNETES_SCHEMA_COMMIT = "c8f4e61c63bc529749125ac566bccc6986e08d45"
KUBERNETES_SCHEMA_BUNDLE_MANIFEST_SHA256 = "550b7bae217330e93e0398fc9ca452b200d3aa906b69038ac005a55256e0eba2"
KUBERNETES_SCHEMA_BUNDLE_README_SHA256 = "b89216e3d08b624ae29206b737525d43a1f37c6704c35e14d800b792f70269d3"
API_PRIORITY_CLASS = "coding-agent-api-critical"
WORKER_PRIORITY_CLASS = "coding-agent-worker-critical"
API_PRIORITY_VALUE = 100000
WORKER_PRIORITY_VALUE = 90000
KUSTOMIZE_VERSION = "5.8.1"
KUSTOMIZE_LINUX_AMD64_SHA256 = "029a7f0f4e1932c52a0476cf02a0fd855c0bb85694b82c338fc648dcb53a819d"
KUSTOMIZE_WINDOWS_AMD64_SHA256 = "8ec7f5e815e526d4622c06df0a7793d8cfb6eb1c74f816b46166097fef8b26c6"
KUBECONFORM_VERSION = "0.8.0"
KUBECONFORM_TIMEOUT_SECONDS = "180"
KUBECONFORM_LINUX_AMD64_SHA256 = "9bc2bffbf71f261128533edaf912153948b7ff238f9a531ae6d34466ec287883"
KUBECONFORM_WINDOWS_AMD64_SHA256 = "e3f56102bcf4f50b034a567e2482a1c5330799983ddd655952310211aef73d93"
KUBE_LINTER_VERSION = "0.8.3"
KUBE_LINTER_LINUX_AMD64_SHA256 = "1a6d8419b11971372971fdbc22682b684ebfb7cf1c39591662d1b6ca736c41df"
KUBE_LINTER_WINDOWS_AMD64_SHA256 = "8b0ccf51f18ab786fdcdede55046afc701a75c75122e046a2f0d3244bc91274a"
KIND_VERSION = "0.32.0"
KIND_LINUX_AMD64_SHA256 = "50030de23cf40a18505f20426f6a8506bedf13c6e509244bd1fa9463721b0f54"
KUBECTL_VERSION = "1.36.1"
KUBECTL_LINUX_AMD64_SHA256 = "629d3f410e09bf49b64ae7079f7f0bda1191efed311f7d37fdbab0ad5b0ec2b7"
KIND_NODE_VERSION = "1.36.1"
KIND_NODE_IMAGE = "kindest/node:v1.36.1@sha256:348951e6430736c9a3f01b6f3c2d16ac6a789559b0fbcc2f7f9f65d11e212d3c"
TLS_PROBE_IMAGE = "mcr.microsoft.com/dotnet/aspnet:10.0.11-noble@sha256:a4556ed033fa96f984bb7a8d348851cb2d36b1281dd2420070045f664fbb5f94"
KUBERNETES_GATE = "tools/ci/validate_kubernetes_manifests.sh"
KUBERNETES_WINDOWS_GATE = "tools/ci/validate_kubernetes_manifests.ps1"
AZURE_KEY_VAULT_OVERLAY_VALIDATOR = "tools/ci/validate_azure_key_vault_overlay.py"
AZURE_KEY_VAULT_OVERLAY_VALIDATOR_TEST = "tools/ci/tests/test_azure_key_vault_overlay.py"
AZURE_KEY_VAULT_RELEASE_MANIFEST_VALIDATOR = (
    "tools/ci/validate_azure_key_vault_release_manifest.py"
)
AZURE_KEY_VAULT_RELEASE_MANIFEST_VALIDATOR_TEST = (
    "tools/ci/tests/test_azure_key_vault_release_manifest.py"
)
KUBERNETES_SCHEMA_BUNDLE_VERIFIER = "tools/ci/verify_kubernetes_schema_bundle.py"
KUBERNETES_ARTIFACT_CONTRACT = "tools/ci/kubernetes_artifact_contract.py"
KUBERNETES_ARTIFACT_CONTRACT_TEST = "tools/ci/tests/test_kubernetes_artifact_contract.py"
KUBERNETES_CLUSTER_ARTIFACT_CONTRACT = "tools/ci/kubernetes_cluster_admission_artifact_contract.py"
KUBERNETES_CLUSTER_ARTIFACT_CONTRACT_TEST = "tools/ci/tests/test_kubernetes_cluster_admission_artifact_contract.py"
BOUNDED_PROCESS_RUNNER = "tools/ci/run_bounded_process.py"
BOUNDED_PROCESS_CAPTURE = "tools/ci/bounded_verifier_process.py"
KUBERNETES_CLUSTER_GATE = "tools/ci/validate_kubernetes_cluster_admission.sh"
KUBERNETES_TARGET_ACCEPTANCE_RUNNER = "tools/ci/run_kubernetes_target_acceptance.py"
KUBERNETES_TARGET_ACCEPTANCE_REAPER = "tools/ci/reap_kubernetes_target_acceptance_runtimes.py"
KUBERNETES_TARGET_ACCEPTANCE_REAPER_TEST = "tools/ci/tests/test_kubernetes_target_acceptance_runtime_reaper_contract.py"
KUBERNETES_TARGET_ACCEPTANCE_VALIDATOR = "tools/ci/validate_kubernetes_target_acceptance.py"
KUBERNETES_TARGET_ACCEPTANCE_TEST = "tools/ci/tests/test_kubernetes_target_acceptance_contract.py"
KUBERNETES_TARGET_ACCEPTANCE_IDENTITY_MANAGER = "tools/ci/manage_kubernetes_target_acceptance_identity.py"
KUBERNETES_TARGET_ACCEPTANCE_IDENTITY_TEST = "tools/ci/tests/test_kubernetes_target_acceptance_identity_contract.py"
KUBERNETES_TARGET_ACCEPTANCE_RBAC = "deploy/kubernetes/operations/target-acceptance-rbac.yaml"
KUBERNETES_WORKSPACE_CSI_LIFECYCLE_RUNNER = "tools/ci/run_kubernetes_workspace_csi_lifecycle_acceptance.py"
KUBERNETES_WORKSPACE_CSI_LIFECYCLE_VALIDATOR = "tools/ci/validate_kubernetes_workspace_csi_lifecycle_acceptance.py"
KUBERNETES_WORKSPACE_CSI_LIFECYCLE_TEST = "tools/ci/tests/test_kubernetes_workspace_csi_lifecycle_acceptance.py"
KUBERNETES_WORKSPACE_CSI_LIFECYCLE_CONTRACT_TEST = "tools/ci/tests/test_kubernetes_workspace_csi_lifecycle_contract.py"
KUBERNETES_WORKSPACE_CSI_LIFECYCLE_RBAC = "deploy/kubernetes/operations/workspace-csi-lifecycle-acceptance-rbac.yaml"
CSI_PROBE_DOCKERFILE = "Dockerfile.csi-probe"
EXPECTED_DOCKERFILE_SYNTAX = "# syntax=docker/dockerfile:1.7.1@sha256:a57df69d0ea827fb7266491f2813635de6f17269be881f696fbfdf2d83dda33e"
CSI_PROBE_PROJECT = "tools/CodingAgent.CsiProbe/CodingAgent.CsiProbe.csproj"
CSI_PROBE_OFFLINE_PUBLISH = (
    "RUN --network=none dotnet publish tools/CodingAgent.CsiProbe/CodingAgent.CsiProbe.csproj "
    "    --configuration Release     --no-restore     --output /out     --nologo     "
    "/p:UseAppHost=false     /p:PublishReadyToRun=false"
)
CSI_PROBE_OFFLINE_FINALIZATION = (
    "RUN --network=none find /app -type d -exec chmod 0555 {} +     "
    "&& find /app -type f -exec chmod 0444 {} +"
)
CSI_PROBE_COMMAND = "tools/CodingAgent.CsiProbe/CsiProbeCommand.cs"
CSI_PROBE_TEST = "tests/CodingAgent.UnitTests/CsiProbeCommandTests.cs"
CSI_PROBE_RELEASE_WORKFLOW = ".github/workflows/release-csi-probe-image.yml"
CSI_PROBE_RELEASE_INVENTORY = "tools/ci/csi_probe_release_inventory.py"
CSI_PROBE_RELEASE_INVENTORY_TEST = "tools/ci/tests/test_csi_probe_release_inventory.py"
CHECKOUT_ACTION = "actions/checkout@3d3c42e5aac5ba805825da76410c181273ba90b1"
SETUP_BUILDX_ACTION = "docker/setup-buildx-action@8d2750c68a42422c14e847fe6c8ac0403b4cbd6f"
REMOTE_BUILDKIT_HELPER = "tools/ci/remote_buildkit_boundary.py"
LOGIN_ACTION = "docker/login-action@c94ce9fb468520275223c153574b00df6fe4bcc9"
BUILD_PUSH_ACTION = "docker/build-push-action@10e90e3645eae34f1e60eeb005ba3a3d33f178e8"
DOWNLOAD_ARTIFACT_ACTION = "actions/download-artifact@3e5f45b2cfb9172054b4087a40e8e0b5a5461e7c"
ATTEST_ACTION = "actions/attest@1e69f48acb82d1966a394da916b4c1698aa569d6"
KUBERNETES_TARGET_CONFIG_DIGEST_TOOL = "tools/ci/calculate_kubernetes_target_config_digests.py"
KUBERNETES_TARGET_CONFIG_DIGEST_TEST = "tools/ci/tests/test_kubernetes_target_config_digests.py"
KUBERNETES_NETWORK_POLICY_CONTRACT = "tools/ci/kubernetes_network_policy_contract.py"
KUBERNETES_TARGET_NETWORK_POLICY_DIGEST_TOOL = "tools/ci/calculate_kubernetes_target_network_policy_digest.py"
KUBERNETES_TARGET_NETWORK_POLICY_DIGEST_TEST = "tools/ci/tests/test_kubernetes_target_network_policy_digest.py"
TARGET_ACCEPTANCE_OPERATIONS_DOCUMENT = "docs/operations-runbook.md"
TARGET_ACCEPTANCE_DEPLOYMENT_DOCUMENT = "docs/production-deployment.md"
TARGET_ACCEPTANCE_REFERENCE_DOCUMENT = "docs/production-agent-reference-review.md"
TARGET_ACCEPTANCE_COMPARISON_DOCUMENT = "docs/github-agent-comparison.md"
TARGET_ACCEPTANCE_README_DOCUMENT = "README.md"
MANAGEMENT_LISTENER_PRODUCTION_SETTINGS = (
    ("AgentManagementListener__Enabled", "true"),
    ("AgentManagementListener__PublicPort", "8080"),
    ("AgentManagementListener__Port", "8081"),
)
HTTP_TRANSPORT_PRODUCTION_SETTINGS = (
    ("AgentHttpTransport__AllowResponseHeaderCompression", "false"),
    ("AgentHttpTransport__AllowSynchronousIo", "false"),
    ("AgentHttpTransport__AllowHostHeaderOverride", "false"),
    ("AgentHttpTransport__AllowAlternateSchemes", "false"),
    ("AgentHttpTransport__MaxRequestBodyBytes", "131072"),
    ("AgentHttpTransport__MaxRequestBufferBytes", "131072"),
    ("AgentHttpTransport__MaxResponseBufferBytes", "65536"),
    ("AgentHttpTransport__MaxRequestLineSize", "8192"),
    ("AgentHttpTransport__MaxRequestHeadersTotalSize", "16384"),
    ("AgentHttpTransport__MaxRequestHeaderCount", "64"),
    ("AgentHttpTransport__Http2MaxRequestHeaderFieldSize", "16384"),
    ("AgentHttpTransport__RequestHeadersTimeoutSeconds", "15"),
    ("AgentHttpTransport__KeepAliveTimeoutSeconds", "75"),
    ("AgentHttpTransport__MinRequestBodyDataRateBytesPerSecond", "1024"),
    ("AgentHttpTransport__MinRequestBodyDataRateGracePeriodSeconds", "10"),
    ("AgentHttpTransport__MinResponseDataRateBytesPerSecond", "1024"),
    ("AgentHttpTransport__MinResponseDataRateGracePeriodSeconds", "10"),
    ("AgentHttpTransport__MaxConcurrentConnections", "256"),
    ("AgentHttpTransport__ManagementMaxConcurrentConnections", "8"),
    ("AgentHttpTransport__OperatorMaxConcurrentConnections", "32"),
    ("AgentHttpTransport__MaxConcurrentUpgradedConnections", "0"),
    ("AgentHttpTransport__Http2MaxStreamsPerConnection", "32"),
    ("AgentHttpTransport__Http2HeaderTableSize", "0"),
    ("AgentHttpTransport__Http2MaxFrameSize", "16384"),
    ("AgentHttpTransport__Http2KeepAlivePingDelaySeconds", "30"),
    ("AgentHttpTransport__Http2KeepAlivePingTimeoutSeconds", "20"),
    ("AgentHttpTransport__Http2InitialConnectionWindowSize", "262144"),
    ("AgentHttpTransport__Http2InitialStreamWindowSize", "131072"),
    ("AgentHttpTransport__SocketBacklog", "128"),
    ("AgentHttpTransport__SocketMaxReadBufferBytes", "131072"),
    ("AgentHttpTransport__SocketMaxWriteBufferBytes", "65536"),
    ("AgentHttpTransport__SocketWaitForDataBeforeAllocatingBuffer", "true"),
    ("AgentHttpTransport__SocketNoDelay", "true"),
    ("AgentHttpTransport__SocketUnsafePreferInlineScheduling", "false"),
)
KUBERNETES_GATE_COMMAND = f"run: bash {KUBERNETES_GATE} ."
KUBERNETES_TOOL_CACHE_ACTION = "actions/cache@27d5ce7f107fe9357f9df03efb73ab90386fccae"
UPLOAD_ARTIFACT_ACTION = "actions/upload-artifact@043fb46d1a93c77aae656e7c1c64a875d1fc6a0a"
KUBERNETES_TOOL_CACHE_ENV = "CODING_AGENT_KUBERNETES_TOOL_CACHE"
KUBERNETES_ARTIFACT_ATTEMPT_ENV = "CODING_AGENT_KUBERNETES_ARTIFACT_ATTEMPT_ID"
KUBERNETES_ARTIFACT_FINALIZE_COMMAND = "python3 tools/ci/kubernetes_artifact_contract.py finalize"
KUBERNETES_CLUSTER_ARTIFACT_ATTEMPT_ENV = "CODING_AGENT_KUBERNETES_CLUSTER_ADMISSION_ARTIFACT_ATTEMPT_ID"
KUBERNETES_CLUSTER_ARTIFACT_FINALIZE_COMMAND = (
    "python3 tools/ci/kubernetes_cluster_admission_artifact_contract.py finalize"
)
KUBERNETES_CLUSTER_ARTIFACT_UPLOAD_CONDITION = (
    "if: always() && "
    "steps.kubernetes_cluster_admission_artifact_upload_contract.outcome == 'success'"
)
KUBERNETES_CLUSTER_GATE_COMMAND = f"run: bash {KUBERNETES_CLUSTER_GATE} ."
SHELL_LINT_COMMAND = "run: bash tools/ci/lint_shell_scripts.sh ."
FULL_DOTNET_TEST_STEP = "Run all tests with mandatory SQL integration"
DIGEST_IMAGE = re.compile(r"^[^\s@]+@sha256:[0-9a-f]{64}$", re.ASCII)
ROUTE_ARTIFACT_VOLUME = "deployment-route-artifacts"
ROUTE_ARTIFACT_SECRET = "coding-agent-deployment-route-v0000"
ROUTE_ARTIFACT_ROOT = "/opt/coding-agent/deployment-route"
ROUTE_ARTIFACTS = (
    ("evidence.json", "AgentDeploymentRoute__EvidencePath"),
    ("signature.json", "AgentDeploymentRoute__SignaturePath"),
    ("trust-bundle.json", "AgentDeploymentRoute__TrustBundlePath"),
    ("replay-manifest.json", "AgentDeploymentRoute__ReplayManifestPath"),
)
DOCKER_TLS_SECRET = "coding-agent-docker-client-tls-v0000"
DOCKER_TLS_SOURCE_VOLUME = "docker-client-tls-source"
DOCKER_TLS_MATERIAL_VOLUME = "docker-client-tls-material"
DOCKER_TLS_SOURCE_ROOT = "/var/run/coding-agent/docker-client-source"
DOCKER_TLS_MATERIALIZATION_ROOT = "/var/run/coding-agent/docker-client"
DOCKER_TLS_APPLICATION_ROOT = "/var/run/secrets/coding-agent/docker-client"
OTLP_TLS_SOURCE_VOLUME = "otlp-client-tls-source"
OTLP_TLS_MATERIAL_VOLUME = "otlp-client-tls-material"
OTLP_TLS_SOURCE_ROOT = "/var/run/coding-agent/otlp-client-source"
OTLP_TLS_MATERIALIZATION_ROOT = "/var/run/coding-agent/otlp-client"
OTLP_TLS_APPLICATION_ROOT = "/var/run/secrets/coding-agent/otlp-client"
OTLP_TLS_ROLE_SECRETS = {
    "API": "coding-agent-api-otlp-client-tls-v0000",
    "Worker": "coding-agent-worker-otlp-client-tls-v0000",
}
OPERATOR_TLS_SECRET = "coding-agent-operator-server-tls"
OPERATOR_TLS_MATERIALIZER = "tools/runtime/materialize-operator-tls.sh"
OPERATOR_TLS_MATERIALIZER_TEST = "tools/ci/tests/test_operator_tls_materializer.py"
OPERATOR_TLS_SOURCE_VOLUME = "operator-server-tls-source"
OPERATOR_TLS_MATERIAL_VOLUME = "operator-server-tls-material"
OPERATOR_TLS_SOURCE_ROOT = "/var/run/coding-agent/operator-server-source"
OPERATOR_TLS_MATERIALIZATION_ROOT = "/var/run/coding-agent/operator-server"
OPERATOR_TLS_APPLICATION_ROOT = "/var/run/secrets/coding-agent/operator-server"
OPERATOR_TLS_SERVER_DNS_NAME = "coding-agent-operator.coding-agent-system.svc"
DEVELOPER_RECEIPT_SIGNING_SECRET = "coding-agent-developer-receipt-signing-v0000"
DEVELOPER_RECEIPT_TRUST_SECRET = "coding-agent-developer-receipt-trust-v0000"
DEVELOPER_RECEIPT_SIGNING_SOURCE_VOLUME = "developer-receipt-signing-source"
DEVELOPER_RECEIPT_SIGNING_MATERIAL_VOLUME = "developer-receipt-signing-material"
DEVELOPER_RECEIPT_TRUST_VOLUME = "developer-receipt-trust"
DEVELOPER_RECEIPT_SIGNING_SOURCE_ROOT = (
    "/var/run/coding-agent/developer-receipt-signing-source"
)
DEVELOPER_RECEIPT_SIGNING_MATERIALIZATION_ROOT = (
    "/var/run/coding-agent/developer-receipt-signing"
)
DEVELOPER_RECEIPT_SIGNING_APPLICATION_ROOT = (
    "/opt/coding-agent/developer-receipt-signing"
)
DEVELOPER_RECEIPT_SIGNING_APPLICATION_PATH = (
    f"{DEVELOPER_RECEIPT_SIGNING_APPLICATION_ROOT}/signing-key.pem"
)
DEVELOPER_RECEIPT_TRUST_APPLICATION_ROOT = "/opt/coding-agent/developer-receipt-trust"
DEVELOPER_RECEIPT_TRUST_APPLICATION_PATH = (
    f"{DEVELOPER_RECEIPT_TRUST_APPLICATION_ROOT}/trust-bundle.json"
)
SUBMISSION_ADMISSION_DEADLINE_SECONDS = 5
APPLICATION_READINESS_DEADLINE_SECONDS = 6
WORKSPACE_PVC_NAME = "coding-agent-workspace"
WORKSPACE_MOUNT_PATH = "/workspace"
WORKSPACE_ACCESS_MODE = "ReadWriteOncePod"
WORKSPACE_STORAGE_CLASS_NAME = "coding-agent-workspace-rwop"
READINESS_PERIOD_SECONDS = 10
READINESS_TIMEOUT_SECONDS = 7
ZERO_SHA256 = "0" * 64
COMMAND_APPROVAL_PROJECT_SCOPE_PLACEHOLDER = (
    "REPLACE_WITH_CANONICAL_LOWERCASE_PROJECT_SCOPE_SHA256"
)
DOTNET_ALLOWED_VERBS = "restore,build,test,format,--info,--version"
GIT_ALLOWED_VERBS = (
    "status,diff,rev-parse,symbolic-ref,log,check-attr,grep,ls-tree,read-tree,write-tree,"
    "commit-tree,update-ref,show-ref,add,commit,worktree,branch,cherry-pick"
)
DOTNET_DENIED_ARGUMENT_PREFIXES = (
    "--interactive",
    "--source",
    "--configfile",
    "--packages",
)
GIT_DENIED_ARGUMENT_PREFIXES = (
    "--no-index",
    "--ext-diff",
    "--textconv",
    "--open-files-in-pager",
    "--upload-pack",
    "--receive-pack",
    "--strategy",
    "--strategy-option",
    "--gpg-sign",
    "--show-signature",
    "--exec",
    "--git-dir",
    "--work-tree",
    "--namespace",
    "--config-env",
    "-S",
)


EXPECTED_API_HPA = """apiVersion: autoscaling/v2
kind: HorizontalPodAutoscaler
metadata:
  name: coding-agent-api
  namespace: coding-agent-system
  labels:
    app.kubernetes.io/name: coding-agent
    app.kubernetes.io/component: api
spec:
  scaleTargetRef:
    apiVersion: apps/v1
    kind: Deployment
    name: coding-agent-api
  minReplicas: 2
  maxReplicas: 8
  metrics:
    - type: Resource
      resource:
        name: cpu
        target:
          type: Utilization
          averageUtilization: 65
  behavior:
    scaleUp:
      stabilizationWindowSeconds: 0
      selectPolicy: Max
      policies:
        - type: Percent
          value: 100
          periodSeconds: 60
        - type: Pods
          value: 2
          periodSeconds: 60
    scaleDown:
      stabilizationWindowSeconds: 600
      selectPolicy: Min
      policies:
        - type: Percent
          value: 25
          periodSeconds: 60
        - type: Pods
          value: 1
          periodSeconds: 60
"""


def ordered_kubernetes_yaml_paths(deployment_root: Path) -> list[Path]:
    return sorted(
        deployment_root.rglob("*.yaml"),
        key=lambda path: path.relative_to(deployment_root).as_posix(),
    )


def validate_api_autoscaling(api: str, worker: str, hpa: str, deployment_root: Path) -> None:
    if hpa != EXPECTED_API_HPA:
        fail(
            "API HorizontalPodAutoscaler must match the exact autoscaling/v2 CPU, replica, "
            "stabilization, and rate-limit contract."
        )
    api_replicas = re.findall(r"(?m)^  replicas:\s+([^\s#]+)\s*$", api)
    if api_replicas:
        fail(
            "API Deployment must omit spec.replicas so declarative re-apply cannot reset "
            f"HPA-owned scale state; observed {api_replicas}."
        )
    yaml_documents = [
        (path.relative_to(deployment_root).as_posix(), path.read_text(encoding="utf-8"))
        for path in ordered_kubernetes_yaml_paths(deployment_root)
    ]
    worker_hpa_targets = re.findall(
        r"(?ms)^kind: HorizontalPodAutoscaler\s*$.*?^    name: coding-agent-worker\s*$",
        "\n---\n".join(source for _, source in yaml_documents),
    )
    if worker_hpa_targets:
        fail("Worker HorizontalPodAutoscaler is forbidden while cleanup custody remains Worker-local.")
    hpa_paths = [
        relative_path
        for relative_path, source in yaml_documents
        if re.search(r"(?m)^kind: HorizontalPodAutoscaler\s*$", source)
    ]
    if hpa_paths != ["horizontal-pod-autoscaler.yaml"]:
        fail(f"Exactly one reviewed API HorizontalPodAutoscaler manifest is allowed; observed {hpa_paths}.")


def validate_priority_classes(priority_classes: str, api: str, worker: str) -> None:
    context = "Kubernetes PriorityClass manifest"
    documents = split_yaml_documents(priority_classes)
    if len(documents) != 2:
        fail(f"{context} must contain exactly two reviewed documents; observed {len(documents)}.")

    reviewed = (
        (API_PRIORITY_CLASS, API_PRIORITY_VALUE),
        (WORKER_PRIORITY_CLASS, WORKER_PRIORITY_VALUE),
    )
    observed_values: dict[str, int] = {}
    for name, expected_value in reviewed:
        document = document_named_kind(priority_classes, name, "PriorityClass", context)
        require_count(document, "apiVersion: scheduling.k8s.io/v1", 1, context)
        require_count(document, "kind: PriorityClass", 1, context)
        require_count(document, f"  name: {name}", 1, context)
        if re.search(r"(?m)^  namespace:\s*", document):
            fail(f"{context} {name} is cluster-scoped and must not declare metadata.namespace.")

        values = re.findall(r"(?m)^value:\s+([^\s#]+)\s*$", document)
        if values != [str(expected_value)]:
            fail(
                f"{context} {name} must declare value {expected_value} exactly once; "
                f"observed {values}."
            )
        global_defaults = re.findall(r"(?m)^globalDefault:\s+([^\s#]+)\s*$", document)
        if global_defaults != ["false"]:
            fail(
                f"{context} {name} must declare globalDefault: false exactly once; "
                f"observed {global_defaults}."
            )
        preemption_policies = re.findall(r"(?m)^preemptionPolicy:\s+([^\s#]+)\s*$", document)
        if preemption_policies != ["Never"]:
            fail(
                f"{context} {name} must declare preemptionPolicy: Never exactly once; "
                f"observed {preemption_policies}."
            )
        observed_values[name] = int(values[0])

    if observed_values[API_PRIORITY_CLASS] <= observed_values[WORKER_PRIORITY_CLASS]:
        fail("API PriorityClass value must be greater than the Worker PriorityClass value.")

    for workload, expected_name, workload_context in (
        (api, API_PRIORITY_CLASS, "API Deployment"),
        (worker, WORKER_PRIORITY_CLASS, "Worker Deployment"),
    ):
        references = re.findall(
            r"(?m)^      priorityClassName:\s+([^\s#]+)\s*$",
            workload,
        )
        if references != [expected_name]:
            fail(
                f"{workload_context} must reference PriorityClass {expected_name} exactly once; "
                f"observed {references}."
            )


def fail(message: str) -> None:
    raise ValueError(message)


def require(source: str, fragment: str, context: str) -> None:
    if fragment not in source:
        fail(f"{context} is missing required fragment: {fragment}")


def reject(source: str, fragment: str, context: str) -> None:
    if fragment in source:
        fail(f"{context} contains forbidden fragment: {fragment}")


def require_count(source: str, fragment: str, expected: int, context: str) -> None:
    observed = source.count(fragment)
    if observed != expected:
        fail(f"{context} must contain {expected} occurrence(s) of {fragment!r}; observed {observed}.")


def require_job_permissions(job: str, expected: dict[str, str], context: str) -> None:
    lines = job.splitlines()
    headers = [index for index, line in enumerate(lines) if line == "    permissions:"]
    if len(headers) != 1:
        fail(f"{context} must contain exactly one explicit permissions mapping; observed {len(headers)}.")

    permissions: dict[str, str] = {}
    for line in lines[headers[0] + 1 :]:
        if line.startswith("    ") and not line.startswith("      "):
            break
        match = re.fullmatch(
            r"      ([a-z-]+):\s*(read|write|none)(?:\s+#\s+\S.*)?\s*",
            line,
        )
        if not match:
            fail(f"{context} has an invalid permission entry: {line.strip()!r}.")
        name, value = match.groups()
        if name in permissions:
            fail(f"{context} contains duplicate permission {name!r}.")
        permissions[name] = value

    if permissions != expected:
        fail(f"{context} permissions must be exactly {expected}; observed {permissions}.")


def require_before(source: str, first: str, second: str, context: str) -> None:
    first_index = source.find(first)
    second_index = source.find(second)
    if first_index < 0:
        fail(f"{context} is missing required fragment: {first}")
    if second_index < 0:
        fail(f"{context} is missing required fragment: {second}")
    if first_index >= second_index:
        fail(f"{context} must place {first!r} before {second!r}.")


def workflow_job_named(source: str, job_name: str, context: str) -> str:
    lines = source.splitlines(keepends=True)
    try:
        jobs_index = lines.index("jobs:\n")
    except ValueError:
        fail(f"{context} is missing the top-level jobs mapping.")

    header = f"  {job_name}:\n"
    matches = [index for index in range(jobs_index + 1, len(lines)) if lines[index] == header]
    if len(matches) != 1:
        fail(f"{context} must contain exactly one {job_name!r} job; observed {len(matches)}.")

    start = matches[0]
    end = len(lines)
    for index in range(start + 1, len(lines)):
        line = lines[index]
        if re.fullmatch(r"  [A-Za-z0-9_-]+:\n", line):
            end = index
            break
    return "".join(lines[start:end])


def workflow_step_named(job: str, step_name: str, context: str) -> str:
    lines = job.splitlines(keepends=True)
    header = f"      - name: {step_name}\n"
    matches = [index for index, line in enumerate(lines) if line == header]
    if len(matches) != 1:
        fail(f"{context} must contain exactly one {step_name!r} step; observed {len(matches)}.")

    start = matches[0]
    end = len(lines)
    for index in range(start + 1, len(lines)):
        if lines[index].startswith("      - "):
            end = index
            break
    return "".join(lines[start:end])


def workflow_run_script(step: str, context: str) -> str:
    matches = list(re.finditer(r"(?m)^        run:[^\n]*$", step))
    if len(matches) != 1:
        fail(f"{context} must contain exactly one step-level run block; observed {len(matches)}.")
    return step[matches[0].end() :]


def require_pinned_action_references(
    source: str, action: str, expected_reference: str, context: str
) -> None:
    references = re.findall(
        rf"(?m)^\s+uses:\s+({re.escape(action)}@[^\s#]+)",
        source,
    )
    if not references:
        fail(f"{context} must use {action}.")
    invalid = sorted(reference for reference in references if reference != expected_reference)
    if invalid:
        fail(
            f"{context} must pin every {action} use to {expected_reference}; "
            f"observed invalid references: {invalid}."
        )


def split_yaml_documents(source: str) -> list[str]:
    return [document.strip() + "\n" for document in re.split(r"(?m)^---\s*$", source) if document.strip()]


def document_named(source: str, name: str, context: str) -> str:
    matches = [
        document
        for document in split_yaml_documents(source)
        if re.search(rf"(?m)^  name: {re.escape(name)}\s*$", document)
    ]
    if len(matches) != 1:
        fail(f"{context} must contain exactly one document named {name}; observed {len(matches)}.")
    return matches[0]


def document_named_kind(source: str, name: str, kind: str, context: str) -> str:
    matches = [
        document
        for document in split_yaml_documents(source)
        if re.search(rf"(?m)^kind: {re.escape(kind)}\s*$", document)
        and re.search(rf"(?m)^  name: {re.escape(name)}\s*$", document)
    ]
    if len(matches) != 1:
        fail(
            f"{context} must contain exactly one {kind} document named {name}; "
            f"observed {len(matches)}."
        )
    return matches[0]


def validate_digest_images(source: str, context: str) -> None:
    images = re.findall(r"(?m)^\s+image:\s+(\S+)\s*$", source)
    if not images:
        fail(f"{context} must declare at least one image.")
    invalid = [image for image in images if not DIGEST_IMAGE.fullmatch(image)]
    if invalid:
        fail(f"{context} contains non-digest image references: {invalid}")


def pod_container_blocks(
    source: str,
    section_name: str,
    next_section_name: str,
    context: str,
) -> dict[str, str]:
    section_match = re.search(
        rf"(?ms)^      {re.escape(section_name)}:\n"
        rf"(?P<body>.*?)^      {re.escape(next_section_name)}:\n",
        source,
    )
    if section_match is None:
        fail(
            f"{context} must declare a {section_name} block before "
            f"{next_section_name}."
        )

    body = section_match.group("body")
    matches = list(
        re.finditer(
            r"(?ms)^        - name: (?P<name>[a-z0-9-]+)\s*\n"
            r"(?P<body>.*?)(?=^        - name: |\Z)",
            body,
        )
    )
    if not matches:
        fail(f"{context} {section_name} block must contain at least one named container.")

    blocks: dict[str, str] = {}
    for match in matches:
        name = match.group("name")
        if name in blocks:
            fail(f"{context} {section_name} block contains duplicate container {name!r}.")
        blocks[name] = match.group(0)
    return blocks


def validate_workload(
    source: str,
    context: str,
    service_account: str,
    secret_name: str,
    forbidden_secrets: tuple[str, ...],
) -> None:
    require_count(source, f"serviceAccountName: {service_account}", 1, context)
    require_count(source, "automountServiceAccountToken: false", 1, context)
    require_count(source, "enableServiceLinks: false", 1, context)
    require(source, "runAsNonRoot: true", context)
    require(source, "seccompProfile:\n          type: RuntimeDefault", context)
    require(source, f"name: {secret_name}", context)
    for forbidden_secret in forbidden_secrets:
        reject(source, forbidden_secret, context)
    reject(source, "serviceAccountName: default", context)
    reject(source, "hostNetwork: true", context)
    reject(source, "hostPID: true", context)
    reject(source, "hostIPC: true", context)
    reject(source, "hostPath:", context)
    reject(source, "privileged: true", context)
    reject(source, "allowPrivilegeEscalation: true", context)
    reject(source, "readOnlyRootFilesystem: false", context)
    reject(source, "procMount: Unmasked", context)
    reject(source, "capabilities:\n              add:", context)
    require(source, "allowPrivilegeEscalation: false", context)
    require(source, "readOnlyRootFilesystem: true", context)
    require(source, 'drop: ["ALL"]', context)
    validate_digest_images(source, context)


def yaml_named_list_item(source: str, indent: int, name: str, context: str) -> str:
    lines = source.splitlines(keepends=True)
    prefix = " " * indent
    header = f"{prefix}- name: {name}\n"
    matches = [index for index, line in enumerate(lines) if line == header]
    if len(matches) != 1:
        fail(f"{context} must contain exactly one named list item {name!r}; observed {len(matches)}.")
    start = matches[0]
    end = len(lines)
    for index in range(start + 1, len(lines)):
        line = lines[index]
        if not line.strip():
            continue
        line_indent = len(line) - len(line.lstrip(" "))
        if line_indent < indent or (
            line_indent == indent
            and (line.startswith(f"{prefix}- ") or line.startswith(f"{prefix}#"))
        ):
            end = index
            break
    return "".join(lines[start:end])


def validate_workspace_custody(
    persistent_volume_claims: str,
    worker: str,
    cleanup_rollback_preflight: str,
) -> None:
    pvc_context = "workspace PVC"
    documents = split_yaml_documents(persistent_volume_claims)
    if len(documents) != 1:
        fail(f"{pvc_context} manifest must contain exactly one document; observed {len(documents)}.")
    pvc = document_named(persistent_volume_claims, WORKSPACE_PVC_NAME, pvc_context)
    require_count(pvc, "apiVersion: v1\n", 1, pvc_context)
    require_count(pvc, "kind: PersistentVolumeClaim\n", 1, pvc_context)
    require_count(pvc, f"  name: {WORKSPACE_PVC_NAME}\n", 1, pvc_context)
    require_count(pvc, "  namespace: coding-agent-system\n", 1, pvc_context)

    access_modes = re.search(
        r"(?ms)^  accessModes:\n(?P<items>(?:    - [^\n]+\n)+)",
        pvc,
    )
    observed_access_modes = (
        re.findall(r"(?m)^    - ([^\s#]+)\s*$", access_modes.group("items"))
        if access_modes is not None
        else []
    )
    if observed_access_modes != [WORKSPACE_ACCESS_MODE]:
        fail(
            f"{pvc_context} accessModes must be exactly [{WORKSPACE_ACCESS_MODE!r}]; "
            f"observed {observed_access_modes}."
        )
    storage_classes = re.findall(r"(?m)^  storageClassName:\s+([^\s#]+)\s*$", pvc)
    if storage_classes != [WORKSPACE_STORAGE_CLASS_NAME]:
        fail(
            f"{pvc_context} storageClassName must be exactly {WORKSPACE_STORAGE_CLASS_NAME}; "
            f"observed {storage_classes}."
        )
    volume_modes = re.findall(r"(?m)^  volumeMode:\s+([^\s#]+)\s*$", pvc)
    if volume_modes != ["Filesystem"]:
        fail(f"{pvc_context} volumeMode must be exactly Filesystem; observed {volume_modes}.")

    worker_context = "Worker Deployment workspace custody"
    worker_replicas = re.findall(r"(?m)^  replicas:\s+([^\s#]+)\s*$", worker)
    if worker_replicas != ["1"]:
        fail(
            f"{worker_context} requires exactly one replica until distributed cleanup custody exists; "
            f"observed {worker_replicas}."
        )
    strategy = re.search(r"(?ms)^  strategy:\n(?P<body>.*?)(?=^  [A-Za-z])", worker)
    if strategy is None or strategy.group("body") != "    type: Recreate\n":
        fail(f"{worker_context} strategy must be exactly Recreate.")
    expected_worker_mount = (
        f"            - name: workspace\n"
        f"              mountPath: {WORKSPACE_MOUNT_PATH}\n"
    )
    if yaml_named_list_item(worker, 12, "workspace", worker_context) != expected_worker_mount:
        fail(f"{worker_context} mount must bind workspace exactly at {WORKSPACE_MOUNT_PATH}.")
    expected_worker_volume = (
        "        - name: workspace\n"
        "          persistentVolumeClaim:\n"
        f"            claimName: {WORKSPACE_PVC_NAME}\n"
    )
    if yaml_named_list_item(worker, 8, "workspace", worker_context) != expected_worker_volume:
        fail(f"{worker_context} volume must bind exact claim {WORKSPACE_PVC_NAME}.")

    rollback_context = "cleanup rollback preflight workspace custody"
    expected_rollback_mount = (
        "            - name: workspace\n"
        f"              mountPath: {WORKSPACE_MOUNT_PATH}\n"
        "              readOnly: true\n"
    )
    if yaml_named_list_item(cleanup_rollback_preflight, 12, "workspace", rollback_context) != expected_rollback_mount:
        fail(f"{rollback_context} mount must bind workspace read-only at {WORKSPACE_MOUNT_PATH}.")
    expected_rollback_volume = (
        "        - name: workspace\n"
        "          persistentVolumeClaim:\n"
        f"            claimName: {WORKSPACE_PVC_NAME}\n"
        "            readOnly: true\n"
    )
    if yaml_named_list_item(cleanup_rollback_preflight, 8, "workspace", rollback_context) != expected_rollback_volume:
        fail(f"{rollback_context} volume must bind exact claim {WORKSPACE_PVC_NAME} read-only.")


def validate_readiness_probe(source: str, context: str) -> None:
    probe_headers = list(re.finditer(r"(?m)^          readinessProbe:\s*$", source))
    if len(probe_headers) != 1:
        fail(f"{context} must declare exactly one readinessProbe; observed {len(probe_headers)}.")

    tail = source[probe_headers[0].end():]
    next_sibling = re.search(r"(?m)^          [A-Za-z][A-Za-z0-9]*:\s*$", tail)
    block = tail if next_sibling is None else tail[:next_sibling.start()]

    def probe_value(key: str) -> str:
        values = re.findall(rf"(?m)^\s+{re.escape(key)}:\s+([^\s#]+)\s*$", block)
        if len(values) != 1:
            fail(
                f"{context} readinessProbe must declare exactly one {key}; "
                f"observed {len(values)}."
            )
        return values[0]

    observed = {
        "path": probe_value("path"),
        "port": probe_value("port"),
        "periodSeconds": probe_value("periodSeconds"),
        "timeoutSeconds": probe_value("timeoutSeconds"),
        "failureThreshold": probe_value("failureThreshold"),
        "successThreshold": probe_value("successThreshold"),
    }
    try:
        period_seconds = int(observed["periodSeconds"])
        timeout_seconds = int(observed["timeoutSeconds"])
    except ValueError as exception:
        fail(f"{context} readinessProbe periodSeconds and timeoutSeconds must be decimal integers.")
        raise AssertionError("unreachable") from exception

    if timeout_seconds <= APPLICATION_READINESS_DEADLINE_SECONDS:
        fail(
            f"{context} readinessProbe timeoutSeconds must exceed the "
            f"{APPLICATION_READINESS_DEADLINE_SECONDS}-second application readiness deadline."
        )
    if timeout_seconds >= period_seconds:
        fail(f"{context} readinessProbe timeoutSeconds must remain below periodSeconds.")

    expected = {
        "path": "/health/ready",
        "port": "management-http",
        "periodSeconds": str(READINESS_PERIOD_SECONDS),
        "timeoutSeconds": str(READINESS_TIMEOUT_SECONDS),
        "failureThreshold": "3",
        "successThreshold": "1",
    }
    for key, expected_value in expected.items():
        actual = observed[key]
        if actual != expected_value:
            fail(
                f"{context} readinessProbe {key} must be exactly {expected_value!r}; "
                f"observed {actual!r}."
            )



def required_scalar(source: str, key: str, context: str) -> str:
    match = re.search(rf"(?m)^  {re.escape(key)}:\s+\"?([^\s\"]+)\"?\s*$", source)
    if match is None:
        fail(f"{context} is missing exactly formatted scalar {key}.")
    if len(re.findall(rf"(?m)^  {re.escape(key)}:", source)) != 1:
        fail(f"{context} must contain exactly one {key} setting.")
    return match.group(1)


def validate_deployment_route_workload(source: str, context: str) -> None:
    reject(source, "AgentDeploymentRoute__", context)
    for file_name, _ in ROUTE_ARTIFACTS:
        mount_path = f"{ROUTE_ARTIFACT_ROOT}/{file_name}"
        block = (
            f"            - name: {ROUTE_ARTIFACT_VOLUME}\n"
            f"              mountPath: {mount_path}\n"
            f"              subPath: {file_name}\n"
            "              readOnly: true"
        )
        require_count(source, block, 1, context)
    require_count(source, f"- name: {ROUTE_ARTIFACT_VOLUME}", len(ROUTE_ARTIFACTS) + 1, context)
    volume = (
        f"        - name: {ROUTE_ARTIFACT_VOLUME}\n"
        "          secret:\n"
        f"            secretName: {ROUTE_ARTIFACT_SECRET}\n"
        "            optional: false\n"
        "            defaultMode: 292"
    )
    require_count(source, volume, 1, context)
    reject(source, f"mountPath: {ROUTE_ARTIFACT_ROOT}\n", context)


def parse_command_policy_tokens(source: str, key: str, context: str) -> tuple[str, ...]:
    value = required_scalar(source, key, context)
    tokens = tuple(value.split(","))
    normalized = {token.casefold() for token in tokens}
    if any(not token or token != token.strip() for token in tokens) or len(normalized) != len(tokens):
        fail(f"{context} {key} must be a non-empty, duplicate-free comma-separated token list.")
    return tokens



def validate_agent_api_credential_configuration(
    configmaps: str,
    api_deployment: str,
    worker_deployment: str,
    secret_example: str,
) -> None:
    context = "scoped Agent API credential contract"
    shared = document_named(configmaps, "coding-agent-config", "Kubernetes ConfigMap manifest")
    api = document_named(configmaps, "coding-agent-api-config", "Kubernetes ConfigMap manifest")
    worker = document_named(configmaps, "coding-agent-worker-config", "Kubernetes ConfigMap manifest")
    api_secret = document_named(secret_example, "coding-agent-api-secrets", "Kubernetes Secret example")
    worker_secret = document_named(
        secret_example,
        "coding-agent-worker-secrets",
        "Kubernetes Secret example",
    )

    for source, role in (
        (shared, "shared ConfigMap"),
        (worker, "Worker role ConfigMap"),
        (worker_deployment, "Worker Deployment"),
    ):
        reject(source, "AgentApi__Credentials__", f"{context} {role}")

    for source, source_context in (
        (configmaps, "Kubernetes ConfigMap manifest"),
        (api_deployment, "API Deployment"),
        (worker_deployment, "Worker Deployment"),
    ):
        reject(source, "AgentApi__ApiKey:", f"{context} {source_context}")
        reject(source, "AgentApi__ApiKeys__", f"{context} {source_context}")

    reviewed_scopes = (
        "JobsSubmit",
        "JobsRead",
        "JobsControl",
        "ConversationsRead",
        "ConversationsWrite",
    )
    for credential_index in range(2):
        for scope_index, scope in enumerate(reviewed_scopes):
            key = (
                f"AgentApi__Credentials__{credential_index}__Scopes__{scope_index}"
            )
            actual = required_scalar(api, key, context)
            if actual != scope:
                fail(
                    f"{context} {key} must be exactly {scope!r}; observed {actual!r}."
                )

    secret_properties = {
        "ApiKey": "api-key",
        "CredentialIdSha256": "credential-id-sha256",
        "TenantIdSha256": "tenant-id-sha256",
        "PrincipalIdSha256": "principal-id-sha256",
    }
    for credential_index in range(2):
        for property_name, secret_suffix in secret_properties.items():
            secret_key = f"agent-api-credential-{credential_index}-{secret_suffix}"
            credential_env = (
                f"            - name: AgentApi__Credentials__{credential_index}__{property_name}\n"
                "              valueFrom:\n"
                "                secretKeyRef:\n"
                "                  name: coding-agent-api-secrets\n"
                f"                  key: {secret_key}"
            )
            require_count(api_deployment, credential_env, 1, context)
            require_count(api_secret, f"  {secret_key}:", 1, context)

    require_count(
        api_deployment,
        "            - name: AgentApi__Credentials__",
        len(secret_properties) * 2,
        context,
    )
    reject(api_secret, "  agent-api-key:", context)
    reject(api_secret, "  agent-api-key-next:", context)
    reject(worker_secret, "agent-api-credential-", context)


def validate_sql_migration_legacy_owner_context(
    migration: str,
    secret_example: str,
) -> None:
    context = "SQL migration legacy owner same-session contract"
    migration_secret = document_named(
        secret_example,
        "coding-agent-migration-secrets",
        "Kubernetes Secret example",
    )
    api_secret = document_named(
        secret_example,
        "coding-agent-api-secrets",
        "Kubernetes Secret example",
    )
    worker_secret = document_named(
        secret_example,
        "coding-agent-worker-secrets",
        "Kubernetes Secret example",
    )

    owner_bindings = {
        "AGENT_LEGACY_OWNER_TENANT_ID_SHA256": "agent-legacy-owner-tenant-id-sha256",
        "AGENT_LEGACY_OWNER_PRINCIPAL_ID_SHA256": "agent-legacy-owner-principal-id-sha256",
    }
    for environment_name, secret_key in owner_bindings.items():
        environment_block = (
            f"            - name: {environment_name}\n"
            "              valueFrom:\n"
            "                secretKeyRef:\n"
            "                  name: coding-agent-migration-secrets\n"
            f"                  key: {secret_key}\n"
            "                  optional: true"
        )
        require_count(migration, environment_block, 1, context)
        require_count(migration_secret, f"  {secret_key}:", 1, context)
        reject(api_secret, f"  {secret_key}:", context)
        reject(worker_secret, f"  {secret_key}:", context)

    required_fragments = (
        'legacy_owner_tenant="${AGENT_LEGACY_OWNER_TENANT_ID_SHA256:-}"',
        'legacy_owner_principal="${AGENT_LEGACY_OWNER_PRINCIPAL_ID_SHA256:-}"',
        '[[ -n "${legacy_owner_tenant}" && -z "${legacy_owner_principal}" ]]',
        '[[ -z "${legacy_owner_tenant}" && -n "${legacy_owner_principal}" ]]',
        '[[ ! "${legacy_owner_tenant}" =~ ^[0-9a-f]{64}$ ]]',
        '[[ ! "${legacy_owner_principal}" =~ ^[0-9a-f]{64}$ ]]',
        "umask 077",
        'MIGRATION_WRAPPER="$(mktemp /tmp/coding-agent-sql-migration.XXXXXX.sql)"',
        "trap 'rm -f -- \"${MIGRATION_WRAPPER}\"' EXIT HUP INT TERM",
        "EXEC sys.sp_set_session_context",
        "@key = N'AgentLegacyOwnerTenantIdSha256'",
        "@key = N'AgentLegacyOwnerPrincipalIdSha256'",
        "@value = N'${legacy_owner_tenant}'",
        "@value = N'${legacy_owner_principal}'",
        "printf '%s\\n' ':r /migration/sql-server-schema.sql'",
        'chmod 0400 "${MIGRATION_WRAPPER}"',
        "exec /opt/mssql-tools18/bin/sqlcmd",
        '-i "${MIGRATION_WRAPPER}"',
    )
    for fragment in required_fragments:
        require(migration, fragment, context)

    require_count(migration, "exit 64", 2, context)
    require_count(migration, "EXEC sys.sp_set_session_context", 2, context)
    require_count(migration, "@read_only = 1;", 2, context)
    require_count(migration, "exec /opt/mssql-tools18/bin/sqlcmd", 1, context)
    require_count(migration, ":r /migration/sql-server-schema.sql", 1, context)
    reject(migration, "-i /migration/sql-server-schema.sql", context)
    reject(migration, "set -x", context)
    reject(migration, 'echo "${legacy_owner_', context)

    require_before(
        migration,
        '[[ ! "${legacy_owner_tenant}" =~ ^[0-9a-f]{64}$ ]]',
        'MIGRATION_WRAPPER="$(mktemp /tmp/coding-agent-sql-migration.XXXXXX.sql)"',
        context,
    )
    require_before(
        migration,
        "EXEC sys.sp_set_session_context",
        ":r /migration/sql-server-schema.sql",
        context,
    )
    require_before(
        migration,
        ":r /migration/sql-server-schema.sql",
        "exec /opt/mssql-tools18/bin/sqlcmd",
        context,
    )


def validate_cleanup_rollback_preflight_pod_failure_policy(operation: str) -> None:
    context = "cleanup rollback preflight pod failure policy contract"
    expected_policy = (
        "  podFailurePolicy:\n"
        "    rules:\n"
        "      - action: FailJob\n"
        "        onExitCodes:\n"
        "          containerName: preflight\n"
        "          operator: In\n"
        "          values: [2]\n"
        "      - action: Ignore\n"
        "        onPodConditions:\n"
        "          - type: DisruptionTarget\n"
        "  podReplacementPolicy: Failed\n"
    )
    require_count(operation, expected_policy, 1, context)
    for fragment, expected in (
        ("  backoffLimit: 0\n", 1),
        ("  activeDeadlineSeconds: 900\n", 1),
        ("  ttlSecondsAfterFinished: 86400\n", 1),
        ("  podFailurePolicy:\n", 1),
        ("      - action:", 2),
        ("      - action: FailJob\n", 1),
        ("        onExitCodes:\n", 1),
        ("          containerName: preflight\n", 1),
        ("          operator: In\n", 1),
        ("          values: [2]\n", 1),
        ("      - action: Ignore\n", 1),
        ("        onPodConditions:\n", 1),
        ("          - type: DisruptionTarget\n", 1),
        ("  podReplacementPolicy: Failed\n", 1),
        ("      restartPolicy: Never\n", 1),
    ):
        require_count(operation, fragment, expected, context)
    require_before(operation, "      - action: FailJob", "      - action: Ignore", context)
    require_before(operation, "  ttlSecondsAfterFinished:", "  podFailurePolicy:", context)
    require_before(operation, "  podFailurePolicy:", "  template:", context)
    reject(operation, "      - action: Count", context)
    reject(operation, "      - action: FailIndex", context)
    reject(operation, "  podReplacementPolicy: TerminatingOrFailed", context)


def validate_sql_migration_pod_failure_policy(migration: str) -> None:
    context = "SQL migration pod failure policy contract"
    expected_policy = (
        "  podFailurePolicy:\n"
        "    rules:\n"
        "      - action: FailJob\n"
        "        onExitCodes:\n"
        "          containerName: sqlcmd\n"
        "          operator: In\n"
        "          values: [64]\n"
        "      - action: Ignore\n"
        "        onPodConditions:\n"
        "          - type: DisruptionTarget\n"
        "  podReplacementPolicy: Failed\n"
    )
    require_count(migration, expected_policy, 1, context)
    for fragment, expected in (
        ("  backoffLimit: 2\n", 1),
        ("  activeDeadlineSeconds: 1800\n", 1),
        ("  ttlSecondsAfterFinished: 86400\n", 1),
        ("  podFailurePolicy:\n", 1),
        ("      - action:", 2),
        ("      - action: FailJob\n", 1),
        ("        onExitCodes:\n", 1),
        ("          containerName: sqlcmd\n", 1),
        ("          operator: In\n", 1),
        ("          values: [64]\n", 1),
        ("      - action: Ignore\n", 1),
        ("        onPodConditions:\n", 1),
        ("          - type: DisruptionTarget\n", 1),
        ("  podReplacementPolicy: Failed\n", 1),
        ("      restartPolicy: Never\n", 1),
    ):
        require_count(migration, fragment, expected, context)

    require_before(migration, "      - action: FailJob", "      - action: Ignore", context)
    require_before(migration, "  podFailurePolicy:", "  template:", context)
    reject(migration, "      - action: Count", context)
    reject(migration, "      - action: FailIndex", context)


def validate_submission_operation_pod_failure_policy(operation: str) -> None:
    context = "submission admission operation pod failure policy contract"
    expected_policy = (
        "  podFailurePolicy:\n"
        "    rules:\n"
        "      - action: FailJob\n"
        "        onExitCodes:\n"
        "          containerName: sqlcmd\n"
        "          operator: In\n"
        "          values: [64]\n"
        "      - action: Ignore\n"
        "        onPodConditions:\n"
        "          - type: DisruptionTarget\n"
        "  podReplacementPolicy: Failed\n"
    )
    require_count(operation, expected_policy, 1, context)
    for fragment, expected in (
        ("  backoffLimit: 0\n", 1),
        ("  activeDeadlineSeconds: 300\n", 1),
        ("  ttlSecondsAfterFinished: 86400\n", 1),
        ("  podFailurePolicy:\n", 1),
        ("      - action:", 2),
        ("      - action: FailJob\n", 1),
        ("        onExitCodes:\n", 1),
        ("          containerName: sqlcmd\n", 1),
        ("          operator: In\n", 1),
        ("          values: [64]\n", 1),
        ("      - action: Ignore\n", 1),
        ("        onPodConditions:\n", 1),
        ("          - type: DisruptionTarget\n", 1),
        ("  podReplacementPolicy: Failed\n", 1),
        ("      restartPolicy: Never\n", 1),
    ):
        require_count(operation, fragment, expected, context)

    require_before(operation, "      - action: FailJob", "      - action: Ignore", context)
    require_before(operation, "  ttlSecondsAfterFinished:", "  podFailurePolicy:", context)
    require_before(operation, "  podFailurePolicy:", "  template:", context)
    reject(operation, "      - action: Count", context)
    reject(operation, "      - action: FailIndex", context)
    reject(operation, "  podReplacementPolicy: TerminatingOrFailed", context)

    static_validation_exit_codes = re.findall(r"(?m)^\s+exit ([0-9]+)\s*$", operation)
    if static_validation_exit_codes != ["64", "64", "64"]:
        fail(
            f"{context} requires exactly three static operator-validation exits as 64; "
            f"observed {static_validation_exit_codes}."
        )


def validate_command_approval_operator_configuration(
    configmaps: str,
    api_deployment: str,
    worker_deployment: str,
    secret_example: str,
) -> None:
    context = "scoped command-approval operator contract"
    shared = document_named(configmaps, "coding-agent-config", "Kubernetes ConfigMap manifest")
    api = document_named(configmaps, "coding-agent-api-config", "Kubernetes ConfigMap manifest")
    worker = document_named(configmaps, "coding-agent-worker-config", "Kubernetes ConfigMap manifest")
    api_secret = document_named(secret_example, "coding-agent-api-secrets", "Kubernetes Secret example")
    worker_secret = document_named(
        secret_example,
        "coding-agent-worker-secrets",
        "Kubernetes Secret example",
    )

    prefix = "AgentCommandApprovalOperator__"
    for source, role in (
        (shared, "shared ConfigMap"),
        (worker, "Worker role ConfigMap"),
        (worker_deployment, "Worker Deployment"),
    ):
        reject(source, prefix, f"{context} {role}")

    expected = {
        "AgentCommandApprovalOperator__Enabled": "true",
        "AgentCommandApprovalOperator__ApiKeyHeaderName": (
            "X-Agent-Command-Approval-Operator-Key"
        ),
        "AgentCommandApprovalOperator__Credentials__0__Role": "Approver",
        "AgentCommandApprovalOperator__Credentials__0__ProjectScopeSha256": (
            COMMAND_APPROVAL_PROJECT_SCOPE_PLACEHOLDER
        ),
        "AgentCommandApprovalOperator__TicketHeaderName": (
            "X-Agent-Command-Approval-Ticket"
        ),
        "AgentCommandApprovalOperator__CredentialRevocationMode": "SqlServer",
        "AgentCommandApprovalOperator__CredentialExpiryWarningSeconds": "900",
    }
    for key, reviewed_value in expected.items():
        actual = required_scalar(api, key, context)
        if actual != reviewed_value:
            fail(
                f"{context} {key} must be exactly {reviewed_value!r}; "
                f"observed {actual!r}."
            )

    for source, source_context in (
        (configmaps, "Kubernetes ConfigMap manifest"),
        (api_deployment, "API Deployment"),
        (worker_deployment, "Worker Deployment"),
    ):
        reject(source, "AgentCommandApprovalOperator__ApiKey:", f"{context} {source_context}")
        reject(source, "AgentCommandApprovalOperator__ApiKeys__", f"{context} {source_context}")

    for source, source_context in (
        (api_deployment, "API Deployment"),
        (worker_deployment, "Worker Deployment"),
        (secret_example, "Kubernetes Secret example"),
    ):
        reject(
            source,
            "AgentCommandApprovalOperator__CredentialRevocationMode",
            f"{context} {source_context}",
        )

    credential_secret_keys = {
        "ApiKey": "command-approval-operator-credential-0-api-key",
        "CredentialIdSha256": "command-approval-operator-credential-0-credential-id-sha256",
        "ActorSha256": "command-approval-operator-credential-0-actor-sha256",
        "NotBeforeUtc": "command-approval-operator-credential-0-not-before-utc",
        "ExpiresAtUtc": "command-approval-operator-credential-0-expires-at-utc",
    }
    for property_name, secret_key in credential_secret_keys.items():
        credential_env = (
            f"            - name: AgentCommandApprovalOperator__Credentials__0__{property_name}\n"
            "              valueFrom:\n"
            "                secretKeyRef:\n"
            "                  name: coding-agent-api-secrets\n"
            f"                  key: {secret_key}"
        )
        require_count(api_deployment, credential_env, 1, context)
        require_count(api_secret, f"  {secret_key}:", 1, context)

    revoked_at_env = (
        "            - name: AgentCommandApprovalOperator__Credentials__0__RevokedAtUtc\n"
        "              valueFrom:\n"
        "                secretKeyRef:\n"
        "                  name: coding-agent-api-secrets\n"
        "                  key: command-approval-operator-credential-0-revoked-at-utc\n"
        "                  optional: true"
    )
    require_count(api_deployment, revoked_at_env, 1, context)
    require_count(api_deployment, prefix, len(credential_secret_keys) + 1, context)
    reject(api_secret, "command-approval-operator-api-key:", context)
    reject(worker_secret, "command-approval-operator", context)


def validate_command_capability_configuration(configmaps: str) -> None:
    context = "Worker command capability policy"
    shared = document_named(configmaps, "coding-agent-config", "Kubernetes ConfigMap manifest")
    api = document_named(configmaps, "coding-agent-api-config", "Kubernetes ConfigMap manifest")
    worker = document_named(configmaps, "coding-agent-worker-config", "Kubernetes ConfigMap manifest")

    for source, role in ((shared, "shared ConfigMap"), (api, "API role ConfigMap")):
        reject(source, "AgentSecurity__AllowedExecutables", role)
        reject(source, "AgentSecurity__CommandCapabilities", role)
        reject(source, "AgentExecution__HostExecutablePaths", role)

    git_path = required_scalar(
        worker,
        "AgentExecution__HostExecutablePaths__git",
        context,
    )
    if git_path != "/usr/bin/git":
        fail(
            f"{context} must pin AgentExecution__HostExecutablePaths__git "
            f"to canonical /usr/bin/git; observed {git_path!r}."
        )

    executable_entries = re.findall(
        r"(?m)^  AgentSecurity__AllowedExecutables__(\d+):\s+\"?([^\s\"]+)\"?\s*$",
        worker,
    )
    if executable_entries != [("0", "dotnet"), ("1", "git")]:
        fail(f"{context} must authorize exactly indexed executables 0=dotnet and 1=git.")

    capability_names = set(
        re.findall(
            r"(?m)^  AgentSecurity__CommandCapabilities__([A-Za-z0-9._-]+)__[A-Za-z0-9._-]+:",
            worker,
        )
    )
    if capability_names != {"dotnet", "git"}:
        fail(f"{context} must declare exactly dotnet and git capabilities; observed {sorted(capability_names)}.")

    workspace_roots = re.findall(
        r"(?m)^  AgentSecurity__AllowedWorkspaceRoots__(\d+):\s+\"?([^\s\"]+)\"?\s*$",
        worker,
    )
    if workspace_roots != [("0", "/workspace")]:
        fail(f"{context} must contain exactly one trusted workspace root at /workspace.")

    expected_scalars = {
        "AgentSecurity__CommandCapabilities__dotnet__AllowedVerbs": DOTNET_ALLOWED_VERBS,
        "AgentSecurity__CommandCapabilities__dotnet__RequireIsolation": "true",
        "AgentSecurity__CommandCapabilities__dotnet__RequireWorkspaceContainment": "true",
        "AgentSecurity__CommandCapabilities__dotnet__EnvironmentPolicy": "none",
        "AgentSecurity__CommandCapabilities__git__AllowedVerbs": GIT_ALLOWED_VERBS,
        "AgentSecurity__CommandCapabilities__git__RequireIsolation": "false",
        "AgentSecurity__CommandCapabilities__git__RequireWorkspaceContainment": "true",
        "AgentSecurity__CommandCapabilities__git__EnvironmentPolicy": "git-hardened/v1",
    }
    for key, expected in expected_scalars.items():
        actual = required_scalar(worker, key, context)
        if actual != expected:
            fail(f"{context} {key} must be exactly {expected!r}; observed {actual!r}.")

    required_denies = {
        "AgentSecurity__CommandCapabilities__dotnet__DeniedArgumentPrefixes":
            DOTNET_DENIED_ARGUMENT_PREFIXES,
        "AgentSecurity__CommandCapabilities__git__DeniedArgumentPrefixes":
            GIT_DENIED_ARGUMENT_PREFIXES,
    }
    for key, required_tokens in required_denies.items():
        configured = {
            token.casefold() for token in parse_command_policy_tokens(worker, key, context)
        }
        missing = [token for token in required_tokens if token.casefold() not in configured]
        if missing:
            fail(f"{context} {key} is missing required deny prefix(es): {missing}.")



def validate_docker_client_configuration(configmaps: str, dockerfile: str) -> None:
    context = "Production Docker client profile"
    shared = document_named(configmaps, "coding-agent-config", "Kubernetes ConfigMap manifest")
    api = document_named(configmaps, "coding-agent-api-config", "Kubernetes ConfigMap manifest")
    worker = document_named(configmaps, "coding-agent-worker-config", "Kubernetes ConfigMap manifest")

    for source, role in ((shared, "shared ConfigMap"), (api, "API role ConfigMap")):
        reject(source, "AgentExecution__Docker", role)

    expected = {
        "AgentExecution__DockerExecutable": "/usr/local/bin/docker",
        "AgentExecution__DockerHost":
            "tcp://coding-agent-docker-sandbox.coding-agent-system.svc.cluster.local:2376",
        "AgentExecution__DockerTlsCaCertificatePath":
            "/var/run/secrets/coding-agent/docker-client/ca.pem",
        "AgentExecution__DockerTlsClientCertificatePath":
            "/var/run/secrets/coding-agent/docker-client/cert.pem",
        "AgentExecution__DockerTlsClientKeyPath":
            "/var/run/secrets/coding-agent/docker-client/key.pem",
        "AgentExecution__DockerCliConfigDirectory": "/opt/coding-agent/docker-cli-empty",
    }
    for setting, expected_value in expected.items():
        observed = required_scalar(worker, setting, context)
        if observed != expected_value:
            fail(f"{context} must pin {setting} to {expected_value!r}; observed {observed!r}.")

    for inherited_setting in (
        "DOCKER_HOST",
        "DOCKER_TLS_VERIFY",
        "DOCKER_CERT_PATH",
        "DOCKER_CONTEXT",
        "DOCKER_CONFIG",
        "HTTP_PROXY",
        "HTTPS_PROXY",
        "ALL_PROXY",
        "NO_PROXY",
    ):
        reject(configmaps, f"  {inherited_setting}:", context)

    require_count(
        dockerfile,
        "      /opt/coding-agent/docker-cli-empty \\\n",
        1,
        "application Dockerfile explicit Docker CLI config directory",
    )
    require_count(
        dockerfile,
        "find /opt/coding-agent -type d -exec chmod 0555 {} +",
        1,
        "application Dockerfile immutable tool directories",
    )


def validate_developer_receipt_authentication(
    configmaps: str,
    api_deployment: str,
    worker_deployment: str,
    secret_example: str,
) -> None:
    context = "authenticated Developer receipt production contract"
    shared = document_named(configmaps, "coding-agent-config", "Kubernetes ConfigMap manifest")
    api = document_named(configmaps, "coding-agent-api-config", "Kubernetes ConfigMap manifest")
    worker = document_named(configmaps, "coding-agent-worker-config", "Kubernetes ConfigMap manifest")
    expected_settings = {
        "Agent__RequireFreshDeveloperVerificationBeforeFinish": "true",
        "Agent__RequireAuthenticatedDeveloperVerificationBeforeFinish": "true",
        "DeveloperReceiptAuthentication__Enabled": "true",
        "DeveloperReceiptAuthentication__Provider": "local-pem",
        "DeveloperReceiptAuthentication__SigningKeyPath": (
            DEVELOPER_RECEIPT_SIGNING_APPLICATION_PATH
        ),
        "DeveloperReceiptAuthentication__TrustBundlePath": (
            DEVELOPER_RECEIPT_TRUST_APPLICATION_PATH
        ),
        "DeveloperReceiptAuthentication__TrustBundleSha256": ZERO_SHA256,
        "DeveloperReceiptAuthentication__MinimumTrustBundleSequence": "1",
        "DeveloperReceiptAuthentication__ExpirationWarningSeconds": "604800",
        "DeveloperReceiptAuthentication__SignTimeoutSeconds": "10",
        "DeveloperReceiptAuthentication__SignCancellationGraceSeconds": "2",
        "DeveloperReceiptAuthentication__MaxConcurrentSignOperations": "2",
        "DeveloperReceiptAuthentication__SignCapacityRecoveryStabilitySeconds": "30",
        "DeveloperReceiptAuthentication__ProviderProbeIntervalSeconds": "30",
    }
    configured_keys = re.findall(
        r"(?m)^  ((?:Agent__Require(?:Fresh|Authenticated)DeveloperVerificationBeforeFinish|"
        r"DeveloperReceiptAuthentication__[A-Za-z0-9_]+)):",
        worker,
    )
    if len(configured_keys) != len(expected_settings) or set(configured_keys) != set(
        expected_settings
    ):
        fail(
            f"{context} Worker ConfigMap must declare exactly the reviewed settings "
            f"{sorted(expected_settings)}; observed {sorted(configured_keys)}."
        )
    for key, expected_value in expected_settings.items():
        observed = required_scalar(worker, key, context)
        if observed != expected_value:
            fail(
                f"{context} {key} must be exactly {expected_value!r}; observed {observed!r}."
            )
    for source, source_context in (
        (shared, "shared ConfigMap"),
        (api, "API role ConfigMap"),
    ):
        reject(source, "DeveloperReceiptAuthentication__", f"{context} {source_context}")
        reject(
            source,
            "Agent__RequireAuthenticatedDeveloperVerificationBeforeFinish",
            f"{context} {source_context}",
        )

    init_blocks = pod_container_blocks(
        worker_deployment,
        "initContainers",
        "containers",
        context,
    )
    expected_init_names = [
        "materialize-docker-client-tls",
        "materialize-developer-receipt-signing",
        "materialize-otlp-client-tls",
    ]
    if list(init_blocks) != expected_init_names:
        fail(
            f"{context} must declare exactly the reviewed materializers in order; "
            f"observed {list(init_blocks)}."
        )
    application_blocks = pod_container_blocks(
        worker_deployment,
        "containers",
        "volumes",
        context,
    )
    if list(application_blocks) != ["coding-agent"]:
        fail(
            f"{context} must declare exactly the coding-agent application container; "
            f"observed {list(application_blocks)}."
        )
    images = re.findall(r"(?m)^\s+image:\s+(\S+)\s*$", worker_deployment)
    if len(images) != 4 or len(set(images)) != 1:
        fail(
            f"{context} materializers and Worker container must use the same exact "
            "digest-pinned image."
        )

    init_container = init_blocks["materialize-developer-receipt-signing"]
    application_container = application_blocks["coding-agent"]
    init_command = f'''          command:
            - /bin/sh
            - -ceu
            - |
              source_directory={DEVELOPER_RECEIPT_SIGNING_SOURCE_ROOT}
              destination_directory={DEVELOPER_RECEIPT_SIGNING_MATERIALIZATION_ROOT}
              source_path="${{source_directory}}/signing-key.pem"
              destination_path="${{destination_directory}}/signing-key.pem"
              umask 077
              test -d "${{source_directory}}"
              test -d "${{destination_directory}}"
              test -z "$(find "${{destination_directory}}" -mindepth 1 -maxdepth 1 -print -quit)"
              test -f "${{source_path}}"
              test -s "${{source_path}}"
              install -m 0400 -- "${{source_path}}" "${{destination_path}}"
              test -f "${{destination_path}}"
              test ! -L "${{destination_path}}"
              test "$(stat -c '%u:%g:%a' "${{destination_path}}")" = "1654:1654:400"
'''
    require_count(init_container, init_command, 1, context)
    init_security = '''          securityContext:
            runAsNonRoot: true
            runAsUser: 1654
            runAsGroup: 1654
            allowPrivilegeEscalation: false
            readOnlyRootFilesystem: true
            capabilities:
              drop: ["ALL"]
'''
    require_count(init_container, init_security, 1, context)
    init_mounts = f'''          volumeMounts:
            - name: {DEVELOPER_RECEIPT_SIGNING_SOURCE_VOLUME}
              mountPath: {DEVELOPER_RECEIPT_SIGNING_SOURCE_ROOT}
              readOnly: true
            - name: {DEVELOPER_RECEIPT_SIGNING_MATERIAL_VOLUME}
              mountPath: {DEVELOPER_RECEIPT_SIGNING_MATERIALIZATION_ROOT}
'''
    require_count(init_container, init_mounts, 1, context)

    application_signing_mount = f'''            - name: {DEVELOPER_RECEIPT_SIGNING_MATERIAL_VOLUME}
              mountPath: {DEVELOPER_RECEIPT_SIGNING_APPLICATION_ROOT}
              readOnly: true
'''
    require_count(application_container, application_signing_mount, 1, context)
    application_trust_mount = f'''            - name: {DEVELOPER_RECEIPT_TRUST_VOLUME}
              mountPath: {DEVELOPER_RECEIPT_TRUST_APPLICATION_PATH}
              subPath: trust-bundle.json
              readOnly: true
'''
    require_count(application_container, application_trust_mount, 1, context)
    reject(application_container, DEVELOPER_RECEIPT_SIGNING_SOURCE_VOLUME, context)
    reject(application_container, DEVELOPER_RECEIPT_SIGNING_SOURCE_ROOT, context)
    reject(application_container, DEVELOPER_RECEIPT_SIGNING_MATERIALIZATION_ROOT, context)
    reject(application_container, DEVELOPER_RECEIPT_SIGNING_SECRET, context)

    signing_source_volume = f'''        - name: {DEVELOPER_RECEIPT_SIGNING_SOURCE_VOLUME}
          secret:
            secretName: {DEVELOPER_RECEIPT_SIGNING_SECRET}
            optional: false
            defaultMode: 288
            items:
              - key: signing-key.pem
                path: signing-key.pem
                mode: 288
'''
    require_count(worker_deployment, signing_source_volume, 1, context)
    signing_material_volume = f'''        - name: {DEVELOPER_RECEIPT_SIGNING_MATERIAL_VOLUME}
          emptyDir:
            medium: Memory
            sizeLimit: 1Mi
'''
    require_count(worker_deployment, signing_material_volume, 1, context)
    trust_volume = f'''        - name: {DEVELOPER_RECEIPT_TRUST_VOLUME}
          secret:
            secretName: {DEVELOPER_RECEIPT_TRUST_SECRET}
            optional: false
            defaultMode: 292
            items:
              - key: trust-bundle.json
                path: trust-bundle.json
                mode: 292
'''
    require_count(worker_deployment, trust_volume, 1, context)
    require_count(
        worker_deployment,
        f"- name: {DEVELOPER_RECEIPT_SIGNING_SOURCE_VOLUME}",
        2,
        context,
    )
    require_count(
        worker_deployment,
        f"- name: {DEVELOPER_RECEIPT_SIGNING_MATERIAL_VOLUME}",
        3,
        context,
    )
    require_count(worker_deployment, f"- name: {DEVELOPER_RECEIPT_TRUST_VOLUME}", 2, context)
    require_count(worker_deployment, f"secretName: {DEVELOPER_RECEIPT_SIGNING_SECRET}", 1, context)
    require_count(worker_deployment, f"secretName: {DEVELOPER_RECEIPT_TRUST_SECRET}", 1, context)
    reject(worker_deployment, "subPath: signing-key.pem", context)

    for forbidden in (
        DEVELOPER_RECEIPT_SIGNING_SECRET,
        DEVELOPER_RECEIPT_TRUST_SECRET,
        DEVELOPER_RECEIPT_SIGNING_SOURCE_VOLUME,
        DEVELOPER_RECEIPT_SIGNING_MATERIAL_VOLUME,
        DEVELOPER_RECEIPT_TRUST_VOLUME,
        DEVELOPER_RECEIPT_SIGNING_SOURCE_ROOT,
        DEVELOPER_RECEIPT_SIGNING_APPLICATION_ROOT,
        DEVELOPER_RECEIPT_TRUST_APPLICATION_ROOT,
    ):
        reject(api_deployment, forbidden, f"{context} API Deployment")

    signing_secret = document_named(
        secret_example,
        DEVELOPER_RECEIPT_SIGNING_SECRET,
        "Kubernetes Secret example",
    )
    require_count(signing_secret, "immutable: true", 1, context)
    require_count(signing_secret, "  signing-key.pem: |", 1, context)
    require_count(signing_secret, "-----BEGIN PRIVATE KEY-----", 1, context)
    require_count(signing_secret, "-----END PRIVATE KEY-----", 1, context)
    require(
        signing_secret,
        "REPLACE_WITH_PKCS8_P256_DEVELOPER_RECEIPT_SIGNING_KEY",
        context,
    )
    reject(signing_secret, "trust-bundle.json", context)

    trust_secret = document_named(
        secret_example,
        DEVELOPER_RECEIPT_TRUST_SECRET,
        "Kubernetes Secret example",
    )
    require_count(trust_secret, "immutable: true", 1, context)
    require_count(trust_secret, "  trust-bundle.json: |", 1, context)
    require(trust_secret, "public trust-bundle bytes", context)
    for private_fragment in (
        "-----BEGIN PRIVATE KEY-----",
        "-----BEGIN EC PRIVATE KEY-----",
        "privateKey",
        "signing-key.pem",
    ):
        reject(trust_secret, private_fragment, context)

    for secret_name in (
        "coding-agent-api-secrets",
        "coding-agent-worker-secrets",
        "coding-agent-migration-secrets",
        "coding-agent-submission-admission-operator-secrets",
        ROUTE_ARTIFACT_SECRET,
    ):
        secret = document_named(secret_example, secret_name, "Kubernetes Secret example")
        reject(secret, "signing-key.pem", f"{context} {secret_name}")
        reject(secret, "DEVELOPER_RECEIPT_SIGNING_KEY", f"{context} {secret_name}")

    if re.search(
        r"(?m)^  name: coding-agent-developer-receipt-(?:signing|trust)\s*$",
        secret_example,
    ):
        fail(f"{context} must not retain mutable, unversioned receipt Secret names.")

def validate_docker_client_tls_workload(worker: str, secret_example: str) -> None:
    context = "Worker Docker client TLS materialization contract"
    init_blocks = pod_container_blocks(
        worker,
        "initContainers",
        "containers",
        context,
    )
    expected_init_names = [
        "materialize-docker-client-tls",
        "materialize-developer-receipt-signing",
        "materialize-otlp-client-tls",
    ]
    if list(init_blocks) != expected_init_names:
        fail(
            f"{context} must declare exactly the reviewed materializers in order; "
            f"observed {list(init_blocks)}."
        )
    application_blocks = pod_container_blocks(worker, "containers", "volumes", context)
    if list(application_blocks) != ["coding-agent"]:
        fail(
            f"{context} must declare exactly the coding-agent application container; "
            f"observed {list(application_blocks)}."
        )

    images = re.findall(r"(?m)^\s+image:\s+(\S+)\s*$", worker)
    if len(images) != 4 or len(set(images)) != 1:
        fail(
            f"{context} init and Worker containers must use the same exact "
            "digest-pinned image."
        )

    require_count(worker, "        supplementalGroupsPolicy: Strict", 1, context)
    init_container = init_blocks["materialize-docker-client-tls"]
    application_container = application_blocks["coding-agent"]
    init_command = f'''          command:
            - /bin/sh
            - -ceu
            - |
              source_directory={DOCKER_TLS_SOURCE_ROOT}
              destination_directory={DOCKER_TLS_MATERIALIZATION_ROOT}
              umask 077
              test -d "${{source_directory}}"
              test -d "${{destination_directory}}"
              test -z "$(find "${{destination_directory}}" -mindepth 1 -maxdepth 1 -print -quit)"
              for name in ca.pem cert.pem key.pem; do
                source_path="${{source_directory}}/${{name}}"
                destination_path="${{destination_directory}}/${{name}}"
                test -f "${{source_path}}"
                test -s "${{source_path}}"
                install -m 0400 -- "${{source_path}}" "${{destination_path}}"
                test -f "${{destination_path}}"
                test ! -L "${{destination_path}}"
                test "$(stat -c '%u:%g:%a' "${{destination_path}}")" = "1654:1654:400"
              done
'''
    require_count(init_container, init_command, 1, context)

    init_security = '''          securityContext:
            runAsNonRoot: true
            runAsUser: 1654
            runAsGroup: 1654
            allowPrivilegeEscalation: false
            readOnlyRootFilesystem: true
            capabilities:
              drop: ["ALL"]
'''
    require_count(init_container, init_security, 1, context)
    init_mounts = f'''          volumeMounts:
            - name: {DOCKER_TLS_SOURCE_VOLUME}
              mountPath: {DOCKER_TLS_SOURCE_ROOT}
              readOnly: true
            - name: {DOCKER_TLS_MATERIAL_VOLUME}
              mountPath: {DOCKER_TLS_MATERIALIZATION_ROOT}
'''
    require_count(init_container, init_mounts, 1, context)
    application_mount = f'''            - name: {DOCKER_TLS_MATERIAL_VOLUME}
              mountPath: {DOCKER_TLS_APPLICATION_ROOT}
              readOnly: true
'''
    require_count(application_container, application_mount, 1, context)
    reject(application_container, DOCKER_TLS_SOURCE_VOLUME, context)
    reject(application_container, DOCKER_TLS_SOURCE_ROOT, context)
    require_count(worker, f"              mountPath: {DOCKER_TLS_SOURCE_ROOT}\n", 1, context)
    require_count(worker, f"              mountPath: {DOCKER_TLS_MATERIALIZATION_ROOT}\n", 1, context)
    require_count(worker, f"              mountPath: {DOCKER_TLS_APPLICATION_ROOT}\n", 1, context)

    source_volume = f'''        - name: {DOCKER_TLS_SOURCE_VOLUME}
          secret:
            secretName: {DOCKER_TLS_SECRET}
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
'''
    require_count(worker, source_volume, 1, context)
    material_volume = f'''        - name: {DOCKER_TLS_MATERIAL_VOLUME}
          emptyDir:
            medium: Memory
            sizeLimit: 4Mi
'''
    require_count(worker, material_volume, 1, context)
    require_count(worker, f"- name: {DOCKER_TLS_SOURCE_VOLUME}", 2, context)
    require_count(worker, f"- name: {DOCKER_TLS_MATERIAL_VOLUME}", 3, context)
    reject(worker, "subPath: ca.pem", context)
    reject(worker, "subPath: cert.pem", context)
    reject(worker, "subPath: key.pem", context)

    tls_secret = document_named(secret_example, DOCKER_TLS_SECRET, "Kubernetes Secret example")
    require_count(tls_secret, "immutable: true", 1, context)
    for key in ("ca.pem", "cert.pem", "key.pem"):
        require_count(tls_secret, f"  {key}: |", 1, context)
    if re.search(r"(?m)^  name: coding-agent-docker-client-tls\s*$", secret_example):
        fail(f"{context} must not retain the mutable, unversioned Docker TLS Secret name.")


def validate_otlp_client_tls_workloads(
    workloads: tuple[tuple[str, str], ...],
    configmaps: str,
    secret_example: str,
) -> None:
    context = "OTLP client mTLS materialization contract"
    if tuple(role for _, role in workloads) != ("API", "Worker"):
        fail(f"{context} validator must receive the reviewed API and Worker role order.")
    if len(set(OTLP_TLS_ROLE_SECRETS.values())) != len(OTLP_TLS_ROLE_SECRETS):
        fail(f"{context} role identities must use distinct Secret names.")

    shared = document_named(configmaps, "coding-agent-config", "Kubernetes ConfigMap manifest")
    api_config = document_named(configmaps, "coding-agent-api-config", "Kubernetes ConfigMap manifest")
    worker_config = document_named(configmaps, "coding-agent-worker-config", "Kubernetes ConfigMap manifest")
    settings = {
        "OpenTelemetry__RequireMutualTlsInProduction": "true",
        "OpenTelemetry__Otlp__TlsCaCertificatePath": f"{OTLP_TLS_APPLICATION_ROOT}/ca.pem",
        "OpenTelemetry__Otlp__TlsClientCertificatePath": f"{OTLP_TLS_APPLICATION_ROOT}/cert.pem",
        "OpenTelemetry__Otlp__TlsClientKeyPath": f"{OTLP_TLS_APPLICATION_ROOT}/key.pem",
    }
    for setting, expected in settings.items():
        observed = required_scalar(shared, setting, context)
        if observed != expected:
            fail(
                f"{context} must pin {setting} to {expected!r}; observed {observed!r}."
            )
        reject(api_config, setting, "API role ConfigMap")
        reject(worker_config, setting, "Worker role ConfigMap")

    for workload, role in workloads:
        role_context = f"{role} {context}"
        for setting in settings:
            reject(workload, setting, role_context)

        init_blocks = pod_container_blocks(
            workload,
            "initContainers",
            "containers",
            role_context,
        )
        expected_init_names = (
            ["materialize-otlp-client-tls", "materialize-operator-server-tls"]
            if role == "API"
            else [
                "materialize-docker-client-tls",
                "materialize-developer-receipt-signing",
                "materialize-otlp-client-tls",
            ]
        )
        if list(init_blocks) != expected_init_names:
            fail(
                f"{role_context} must declare exactly the reviewed materializers in order; "
                f"observed {list(init_blocks)}."
            )
        application_blocks = pod_container_blocks(
            workload,
            "containers",
            "volumes",
            role_context,
        )
        if list(application_blocks) != ["coding-agent"]:
            fail(
                f"{role_context} must declare exactly the coding-agent application container; "
                f"observed {list(application_blocks)}."
            )

        images = re.findall(r"(?m)^\s+image:\s+(\S+)\s*$", workload)
        expected_image_count = 3 if role == "API" else 4
        if len(images) != expected_image_count or len(set(images)) != 1:
            fail(
                f"{role_context} materializers and application container must use the same "
                "exact digest-pinned image."
            )
        require_count(workload, "        supplementalGroupsPolicy: Strict", 1, role_context)

        init_container = init_blocks["materialize-otlp-client-tls"]
        application_container = application_blocks["coding-agent"]
        init_command = f'''          command:
            - /bin/sh
            - -ceu
            - |
              source_directory={OTLP_TLS_SOURCE_ROOT}
              destination_directory={OTLP_TLS_MATERIALIZATION_ROOT}
              umask 077
              test -d "${{source_directory}}"
              test -d "${{destination_directory}}"
              test -z "$(find "${{destination_directory}}" -mindepth 1 -maxdepth 1 -print -quit)"
              for name in ca.pem cert.pem key.pem; do
                source_path="${{source_directory}}/${{name}}"
                destination_path="${{destination_directory}}/${{name}}"
                test -f "${{source_path}}"
                test -s "${{source_path}}"
                install -m 0400 -- "${{source_path}}" "${{destination_path}}"
                test -f "${{destination_path}}"
                test ! -L "${{destination_path}}"
                test "$(stat -c '%u:%g:%a' "${{destination_path}}")" = "1654:1654:400"
              done
'''
        require_count(init_container, init_command, 1, role_context)
        init_security = '''          securityContext:
            runAsNonRoot: true
            runAsUser: 1654
            runAsGroup: 1654
            allowPrivilegeEscalation: false
            readOnlyRootFilesystem: true
            capabilities:
              drop: ["ALL"]
'''
        require_count(init_container, init_security, 1, role_context)
        init_mounts = f'''          volumeMounts:
            - name: {OTLP_TLS_SOURCE_VOLUME}
              mountPath: {OTLP_TLS_SOURCE_ROOT}
              readOnly: true
            - name: {OTLP_TLS_MATERIAL_VOLUME}
              mountPath: {OTLP_TLS_MATERIALIZATION_ROOT}
'''
        require_count(init_container, init_mounts, 1, role_context)
        application_mount = f'''            - name: {OTLP_TLS_MATERIAL_VOLUME}
              mountPath: {OTLP_TLS_APPLICATION_ROOT}
              readOnly: true
'''
        require_count(application_container, application_mount, 1, role_context)
        reject(application_container, OTLP_TLS_SOURCE_VOLUME, role_context)
        reject(application_container, OTLP_TLS_SOURCE_ROOT, role_context)
        reject(application_container, OTLP_TLS_MATERIALIZATION_ROOT, role_context)

        secret_name = OTLP_TLS_ROLE_SECRETS[role]
        other_secret_names = set(OTLP_TLS_ROLE_SECRETS.values()) - {secret_name}
        source_volume = f'''        - name: {OTLP_TLS_SOURCE_VOLUME}
          secret:
            secretName: {secret_name}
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
'''
        require_count(workload, source_volume, 1, role_context)
        material_volume = f'''        - name: {OTLP_TLS_MATERIAL_VOLUME}
          emptyDir:
            medium: Memory
            sizeLimit: 4Mi
'''
        require_count(workload, material_volume, 1, role_context)
        require_count(workload, f"- name: {OTLP_TLS_SOURCE_VOLUME}", 2, role_context)
        require_count(workload, f"- name: {OTLP_TLS_MATERIAL_VOLUME}", 3, role_context)
        require_count(workload, f"              mountPath: {OTLP_TLS_SOURCE_ROOT}\n", 1, role_context)
        require_count(
            workload,
            f"              mountPath: {OTLP_TLS_MATERIALIZATION_ROOT}\n",
            1,
            role_context,
        )
        require_count(
            workload,
            f"              mountPath: {OTLP_TLS_APPLICATION_ROOT}\n",
            1,
            role_context,
        )
        for other_secret_name in other_secret_names:
            reject(workload, other_secret_name, role_context)
        reject(workload, "subPath: ca.pem", role_context)
        reject(workload, "subPath: cert.pem", role_context)
        reject(workload, "subPath: key.pem", role_context)

        tls_secret = document_named(secret_example, secret_name, "Kubernetes Secret example")
        require_count(tls_secret, "immutable: true", 1, role_context)
        for key in ("ca.pem", "cert.pem", "key.pem"):
            require_count(tls_secret, f"  {key}: |", 1, role_context)
        require(tls_secret, f"REPLACE_WITH_{role.upper()}_OTLP_CLIENT_CERTIFICATE", role_context)
        require(tls_secret, f"REPLACE_WITH_{role.upper()}_OTLP_CLIENT_PRIVATE_KEY", role_context)

    if re.search(r"(?m)^  name: coding-agent-(?:api-|worker-)?otlp-client-tls\s*$", secret_example):
        fail(f"{context} must not retain a mutable, unversioned OTLP TLS Secret name.")

def validate_operator_listener_kubernetes_contract(
    configmaps: str,
    api: str,
    services: str,
    secret_example: str,
    dockerfile: str,
    materializer: str,
    materializer_test: str,
) -> None:
    context = "dedicated operator mTLS listener Kubernetes contract"
    shared_config = document_named(
        configmaps,
        "coding-agent-config",
        "Kubernetes ConfigMap manifest",
    )
    api_config = document_named(
        configmaps,
        "coding-agent-api-config",
        "Kubernetes ConfigMap manifest",
    )
    worker_config = document_named(
        configmaps,
        "coding-agent-worker-config",
        "Kubernetes ConfigMap manifest",
    )
    settings = {
        "AgentOperatorListener__Enabled": "true",
        "AgentOperatorListener__PublicPort": "8080",
        "AgentOperatorListener__Port": "8443",
        "AgentOperatorListener__TlsHandshakeTimeoutSeconds": "5",
        "AgentOperatorListener__ServerCertificatePath": (
            f"{OPERATOR_TLS_APPLICATION_ROOT}/current/cert.pem"
        ),
        "AgentOperatorListener__ServerPrivateKeyPath": (
            f"{OPERATOR_TLS_APPLICATION_ROOT}/current/key.pem"
        ),
        "AgentOperatorListener__ClientCertificateAuthorityPath": (
            f"{OPERATOR_TLS_APPLICATION_ROOT}/current/ca.pem"
        ),
        "AgentOperatorListener__MaterialGenerationPath": (
            f"{OPERATOR_TLS_APPLICATION_ROOT}/current/generation"
        ),
        "AgentOperatorListener__ServerCertificateDnsName": OPERATOR_TLS_SERVER_DNS_NAME,
        "AgentOperatorListener__ReloadIntervalSeconds": "5",
        "AgentOperatorListener__MaximumStaleDurationSeconds": "120",
        "AgentOperatorListener__ExpiryWarningSeconds": "900",
    }
    for setting, expected in settings.items():
        observed = required_scalar(api_config, setting, context)
        if observed != expected:
            fail(f"{context} must pin {setting} to {expected!r}; observed {observed!r}.")
        reject(shared_config, setting, "shared ConfigMap operator listener isolation")
        reject(worker_config, setting, "Worker role ConfigMap operator listener isolation")

    if required_scalar(shared_config, "ASPNETCORE_HTTP_PORTS", context) != "8080":
        fail(f"{context} must keep the framework HTTP fallback pinned to public port 8080.")
    allowed_hosts = [
        entry.strip()
        for entry in required_scalar(shared_config, "AllowedHosts", context).split(";")
        if entry.strip()
    ]
    if not allowed_hosts:
        fail(f"{context} AllowedHosts must contain a non-empty explicit allowlist.")
    forbidden_top_level_wildcards = {"*", "0.0.0.0", "[::]"}
    if any(entry.casefold() in forbidden_top_level_wildcards for entry in allowed_hosts):
        fail(f"{context} AllowedHosts must not contain a top-level wildcard.")
    for expected_host in ("coding-agent-operator", OPERATOR_TLS_SERVER_DNS_NAME):
        if allowed_hosts.count(expected_host) != 1:
            fail(f"{context} AllowedHosts must contain exactly one {expected_host!r} entry.")

    init_blocks = pod_container_blocks(api, "initContainers", "containers", context)
    expected_init_names = ["materialize-otlp-client-tls", "materialize-operator-server-tls"]
    if list(init_blocks) != expected_init_names:
        fail(
            f"{context} must declare exactly the reviewed API materializers in order; "
            f"observed {list(init_blocks)}."
        )
    application_blocks = pod_container_blocks(api, "containers", "volumes", context)
    if list(application_blocks) != ["coding-agent"]:
        fail(
            f"{context} must declare exactly the coding-agent application container; "
            f"observed {list(application_blocks)}."
        )
    images = re.findall(r"(?m)^\s+image:\s+(\S+)\s*$", api)
    if len(images) != 3 or len(set(images)) != 1:
        fail(
            f"{context} materializers and application container must use the same exact "
            "digest-pinned image."
        )
    if not DIGEST_IMAGE.fullmatch(images[0]):
        fail(f"{context} native sidecar image must be digest pinned.")

    sidecar = init_blocks["materialize-operator-server-tls"]
    application_container = application_blocks["coding-agent"]
    require_count(sidecar, "          restartPolicy: Always\n", 1, context)
    require_count(api, "          restartPolicy: Always\n", 1, context)
    command = '''          command:
            - /usr/local/libexec/materialize-operator-tls
'''
    require_count(sidecar, command, 1, context)
    if len(re.findall(r"(?m)^          command:$", sidecar)) != 1:
        fail(f"{context} native sidecar must declare exactly one top-level command.")
    reject(sidecar, "          args:\n", context)
    reject(sidecar, "          env:\n", context)
    reject(sidecar, "          envFrom:\n", context)

    startup_probe = f'''          startupProbe:
            exec:
              command:
                - /bin/sh
                - -ec
                - |
                  test -L {OPERATOR_TLS_MATERIALIZATION_ROOT}/current
                  test -f {OPERATOR_TLS_MATERIALIZATION_ROOT}/current/cert.pem
                  test -f {OPERATOR_TLS_MATERIALIZATION_ROOT}/current/key.pem
                  test -f {OPERATOR_TLS_MATERIALIZATION_ROOT}/current/ca.pem
                  test -f {OPERATOR_TLS_MATERIALIZATION_ROOT}/current/generation
                  test "$(wc -c < {OPERATOR_TLS_MATERIALIZATION_ROOT}/current/generation)" -eq 65
                  grep -Eq '^[0-9a-f]{{64}}$' {OPERATOR_TLS_MATERIALIZATION_ROOT}/current/generation
            periodSeconds: 1
            timeoutSeconds: 1
            failureThreshold: 60
'''
    require_count(sidecar, startup_probe, 1, context)

    sidecar_resources = '''          resources:
            requests:
              cpu: 10m
              memory: 16Mi
              ephemeral-storage: 1Mi
            limits:
              cpu: 100m
              memory: 64Mi
              ephemeral-storage: 16Mi
'''
    require_count(sidecar, sidecar_resources, 1, context)
    sidecar_security = '''          securityContext:
            runAsNonRoot: true
            runAsUser: 1654
            runAsGroup: 1654
            allowPrivilegeEscalation: false
            readOnlyRootFilesystem: true
            capabilities:
              drop: ["ALL"]
            seccompProfile:
              type: RuntimeDefault
'''
    require_count(sidecar, sidecar_security, 1, context)
    sidecar_mounts = f'''          volumeMounts:
            - name: {OPERATOR_TLS_SOURCE_VOLUME}
              mountPath: {OPERATOR_TLS_SOURCE_ROOT}
              readOnly: true
            - name: {OPERATOR_TLS_MATERIAL_VOLUME}
              mountPath: {OPERATOR_TLS_MATERIALIZATION_ROOT}
'''
    require_count(sidecar, sidecar_mounts, 1, context)
    if len(re.findall(r"(?m)^            - name: ", sidecar)) != 2:
        fail(f"{context} native sidecar must mount exactly its source and private tmpfs volumes.")
    for forbidden_volume in (
        "api-secret-files",
        "api-otlp-client-tls",
        "otlp-client-tls-source",
        "otlp-client-tls-material",
        "deployment-route-artifacts",
        "sql",
    ):
        reject(sidecar, forbidden_volume, f"{context} least-privilege native sidecar")

    application_mount = f'''            - name: {OPERATOR_TLS_MATERIAL_VOLUME}
              mountPath: {OPERATOR_TLS_APPLICATION_ROOT}
              readOnly: true
'''
    require_count(application_container, application_mount, 1, context)
    reject(application_container, OPERATOR_TLS_SOURCE_VOLUME, context)
    reject(application_container, OPERATOR_TLS_SOURCE_ROOT, context)
    reject(application_container, OPERATOR_TLS_MATERIALIZATION_ROOT, context)

    source_volume = f'''        - name: {OPERATOR_TLS_SOURCE_VOLUME}
          secret:
            secretName: {OPERATOR_TLS_SECRET}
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
'''
    material_volume = f'''        - name: {OPERATOR_TLS_MATERIAL_VOLUME}
          emptyDir:
            medium: Memory
            sizeLimit: 4Mi
'''
    require_count(api, source_volume, 1, context)
    require_count(api, material_volume, 1, context)
    require_count(api, f"- name: {OPERATOR_TLS_SOURCE_VOLUME}", 2, context)
    require_count(api, f"- name: {OPERATOR_TLS_MATERIAL_VOLUME}", 3, context)
    require_count(api, f"              mountPath: {OPERATOR_TLS_SOURCE_ROOT}\n", 1, context)
    require_count(
        api,
        f"              mountPath: {OPERATOR_TLS_MATERIALIZATION_ROOT}\n",
        1,
        context,
    )
    require_count(
        api,
        f"              mountPath: {OPERATOR_TLS_APPLICATION_ROOT}\n",
        1,
        context,
    )
    if OPERATOR_TLS_SECRET in {
        "coding-agent-api-secrets",
        *OTLP_TLS_ROLE_SECRETS.values(),
        DOCKER_TLS_SECRET,
    }:
        fail(f"{context} operator identity must use an independent Secret name.")
    reject(api, "subPath: ca.pem", context)
    reject(api, "subPath: cert.pem", context)
    reject(api, "subPath: key.pem", context)

    expected_ports = '''          ports:
            - name: http
              containerPort: 8080
              protocol: TCP
            - name: management-http
              containerPort: 8081
              protocol: TCP
            - name: operator-https
              containerPort: 8443
              protocol: TCP
'''
    require_count(application_container, expected_ports, 1, context)
    require_count(application_container, "              containerPort: ", 3, context)
    require_count(application_container, "              port: management-http\n", 3, context)
    reject(application_container, "              port: http\n", context)
    reject(application_container, "              port: operator-https\n", context)

    public_service = document_named_kind(
        services,
        "coding-agent",
        "Service",
        "Kubernetes Service manifest",
    )
    operator_service = document_named_kind(
        services,
        "coding-agent-operator",
        "Service",
        "Kubernetes Service manifest",
    )
    expected_selector = '''  selector:
    app.kubernetes.io/name: coding-agent
    app.kubernetes.io/component: api
'''
    require_count(public_service, expected_selector, 1, f"{context} public Service")
    require_count(operator_service, expected_selector, 1, f"{context} operator Service")
    public_ports = '''  ports:
    - name: http
      port: 80
      targetPort: http
      protocol: TCP
      appProtocol: http
'''
    operator_ports = '''  ports:
    - name: operator-https
      port: 8443
      targetPort: operator-https
      protocol: TCP
      appProtocol: https
'''
    require_count(public_service, public_ports, 1, f"{context} public Service")
    require_count(operator_service, operator_ports, 1, f"{context} operator Service")
    require_count(public_service, "      port: ", 1, f"{context} public Service")
    require_count(operator_service, "      port: ", 1, f"{context} operator Service")
    reject(public_service, "operator-https", f"{context} public Service")
    reject(public_service, "8443", f"{context} public Service")
    reject(public_service, "8081", f"{context} public Service")
    reject(public_service, "management-http", f"{context} public Service")
    reject(operator_service, "targetPort: http", f"{context} operator Service")
    reject(operator_service, "port: 8080", f"{context} operator Service")
    reject(operator_service, "8081", f"{context} operator Service")
    reject(operator_service, "management-http", f"{context} operator Service")
    reject(operator_service, "appProtocol: http\n", f"{context} operator Service")

    tls_secret = document_named(secret_example, OPERATOR_TLS_SECRET, "Kubernetes Secret example")
    reject(tls_secret, "immutable: true", f"{context} mutable rotation Secret")
    for key in ("ca.pem", "cert.pem", "key.pem"):
        require_count(tls_secret, f"  {key}: |", 1, context)
    require(tls_secret, "REPLACE_WITH_OPERATOR_CLIENT_CA_CERTIFICATE", context)
    require(tls_secret, "REPLACE_WITH_OPERATOR_SERVER_CERTIFICATE", context)
    require(tls_secret, "REPLACE_WITH_OPERATOR_SERVER_PRIVATE_KEY", context)
    if re.search(r"(?m)^  name: coding-agent-operator-server-tls-v[0-9]+\s*$", secret_example):
        fail(f"{context} must use the fixed mutable operator TLS Secret name for online rotation.")
    require_count(secret_example, f"  name: {OPERATOR_TLS_SECRET}\n", 1, context)
    for other_secret_name in (
        "coding-agent-api-secrets",
        *OTLP_TLS_ROLE_SECRETS.values(),
        DOCKER_TLS_SECRET,
    ):
        other_secret = document_named(secret_example, other_secret_name, "Kubernetes Secret example")
        reject(other_secret, "REPLACE_WITH_OPERATOR_", f"{context} {other_secret_name}")

    materializer_requirements = (
        "#!/bin/sh\nset -eu\n",
        "MAX_FILE_BYTES=${OPERATOR_TLS_MAX_FILE_BYTES:-1048576}",
        "POLL_SECONDS=${OPERATOR_TLS_POLL_SECONDS:-2}",
        "MAX_BACKOFF_SECONDS=${OPERATOR_TLS_MAX_BACKOFF_SECONDS:-30}",
        "RETAINED_OLD_GENERATIONS=${OPERATOR_TLS_RETAINED_OLD_GENERATIONS:-2}",
        "MATERIALIZER_UID=$(id -u) || exit 1",
        "MATERIALIZER_GID=$(id -g) || exit 1",
        '[ "${MATERIALIZER_UID}" -gt 0 ] || exit 1',
        'EXPECTED_FILE_IDENTITY="${MATERIALIZER_UID}:${MATERIALIZER_GID}:400"',
        "trap cleanup_staging EXIT",
        "trap terminate HUP INT TERM",
        "verify_materialized_file() {",
        'observed_digest=$(file_sha256 "${path}")',
        '[ "${observed_digest}" = "${expected_digest}" ] || return 1',
        'projected_generation=$(readlink "${SOURCE_DIRECTORY}/..data")',
        'source_generation_directory="${SOURCE_DIRECTORY}/${projected_generation}"',
        '[ ! -L "${source_generation_directory}" ] || return 1',
        '[ ! -L "${path}" ] || return 1',
        '[ "${size}" -le "${MAX_FILE_BYTES}" ] || return 1',
        'sha256sum -- "$1"',
        "manifest=$(printf 'ca.pem:%s\\ncert.pem:%s\\nkey.pem:%s\\n'",
        "manifest_hash_output=$(printf '%s' \"${manifest}\" | sha256sum)",
        'install -m 0400 --',
        '"${source_generation_directory}/${name}"',
        '"${STAGING_PATH}/${name}"',
        'stat -c \'%u:%g:%a\' -- "${path}"',
        '= "${EXPECTED_FILE_IDENTITY}" ] || return 1',
        'printf \'%s\\n\' "${generation}" > "${STAGING_PATH}/generation"',
        'chmod 0400 -- "${STAGING_PATH}/generation"',
        'verify_destination_file "${STAGING_PATH}/generation"',
        '[ "$(wc -c < "${STAGING_PATH}/generation")" -eq 65 ]',
        'verify_destination_file "${generation_directory}/generation"',
        '[ "$(wc -c < "${generation_directory}/generation")" -eq 65 ]',
        'mv -- "${STAGING_PATH}" "${generation_directory}"',
        'ln -s "generations/${generation}" "${temporary_link}"',
        'mv -Tf -- "${temporary_link}" "${DESTINATION_DIRECTORY}/current"',
        'cleanup_old_generations "${generation}"',
        '| awk -v retained="${RETAINED_OLD_GENERATIONS}" \'NR > retained { print $2 }\'',
        'if is_lower_sha256 "${old_generation}"; then',
        'failure_count=$((failure_count + 1))',
        'if [ "${backoff}" -gt "${MAX_BACKOFF_SECONDS}" ]; then',
        'retaining the last-known-good generation and retrying in ${backoff}s',
    )
    for fragment in materializer_requirements:
        require(materializer, fragment, f"{context} atomic TLS materializer")
    require_count(
        materializer,
        '[ "${size}" -le "${MAX_FILE_BYTES}" ] || return 1',
        2,
        f"{context} atomic TLS materializer size limits",
    )
    require_count(
        materializer,
        'verify_materialized_file "',
        2,
        f"{context} atomic TLS materializer copied-content verification",
    )
    for forbidden in (
        "curl ",
        "wget ",
        "eval ",
        'rm -rf -- "${DESTINATION_DIRECTORY}"',
        'cp "${SOURCE_DIRECTORY}/',
        'cat "${source_generation_directory}/',
    ):
        reject(materializer, forbidden, f"{context} atomic TLS materializer")
    require_before(
        materializer,
        'projected_generation=$(readlink "${SOURCE_DIRECTORY}/..data")',
        'for name in ca.pem cert.pem key.pem; do',
        f"{context} projected Secret generation pinning",
    )
    require_before(
        materializer,
        'mv -- "${STAGING_PATH}" "${generation_directory}"',
        'mv -Tf -- "${temporary_link}" "${DESTINATION_DIRECTORY}/current"',
        f"{context} generation publication ordering",
    )
    require_before(
        materializer,
        'mv -Tf -- "${temporary_link}" "${DESTINATION_DIRECTORY}/current"',
        'cleanup_old_generations "${generation}"',
        f"{context} generation retirement ordering",
    )

    for fragment in (
        "class OperatorTlsMaterializerTests(unittest.TestCase):",
        "MISSING_COMMANDS = tuple(",
        '@unittest.skipUnless(os.name == "posix"',
        'self.fail(f"missing required POSIX command(s):',
        r'manifest = "\n".join(',
        "return hashlib.sha256(manifest).hexdigest()",
        "test_rotates_atomically_retains_last_known_good_and_bounds_history",
        "subprocess.Popen(",
        "shell=False",
        "stdin=subprocess.DEVNULL",
        "start_new_session=True",
        "publication attempt failed",
        "assert_current_generation",
        "self.assertLessEqual(len(generation_names), 3)",
        "return self.log_path.read_bytes()",
        "self.assertEqual(os.getuid(), path.stat().st_uid)",
        "self.assertNotIn(b\"private-marker\", self.read_log())",
    ):
        require(materializer_test, fragment, f"{context} behavioral regression test")

    docker_copy = (
        "COPY --chown=0:0 tools/runtime/materialize-operator-tls.sh "
        "/usr/local/libexec/materialize-operator-tls\n"
    )
    require_count(dockerfile, docker_copy, 1, f"{context} materializer image packaging")
    require_count(
        dockerfile,
        "RUN --network=none chmod 0555 /usr/local/libexec/materialize-operator-tls \\\n",
        1,
        f"{context} materializer image packaging",
    )
    require_before(
        dockerfile,
        docker_copy.rstrip("\n"),
        "USER 1654:1654",
        f"{context} materializer image packaging",
    )
    require_count(dockerfile, "EXPOSE 8080\n", 1, context)
    require_count(dockerfile, "EXPOSE 8081\n", 1, context)
    require_count(dockerfile, "EXPOSE 8443\n", 1, context)

def validate_source_mutation_lock_configuration(configmaps: str) -> None:
    context = "bounded SQL source mutation lock production contract"
    shared = document_named(configmaps, "coding-agent-config", "Kubernetes ConfigMap manifest")
    api = document_named(configmaps, "coding-agent-api-config", "Kubernetes ConfigMap manifest")
    worker = document_named(configmaps, "coding-agent-worker-config", "Kubernetes ConfigMap manifest")

    shared_settings = {
        "SourceMutationLock__IdentityMode": "Explicit",
        "SourceMutationLock__SqlAcquireTimeoutSeconds": "30",
        "SourceMutationLock__SqlCleanupTimeoutSeconds": "15",
    }
    for setting, expected in shared_settings.items():
        observed = required_scalar(shared, setting, context)
        if observed != expected:
            fail(
                f"{context} {setting} must use the reviewed production value "
                f"{expected!r}; observed {observed!r}."
            )
        reject(api, setting, f"{context} API role override")
        reject(worker, setting, f"{context} Worker role override")

    api_settings = {
        "SourceMutationLock__RequireSignedBindings": "true",
    }
    for setting, expected in api_settings.items():
        observed = required_scalar(api, setting, context)
        if observed != expected:
            fail(
                f"{context} {setting} must use the reviewed API value "
                f"{expected!r}; observed {observed!r}."
            )
        reject(shared, setting, f"{context} shared ConfigMap")
        reject(worker, setting, f"{context} Worker role ConfigMap")

    worker_settings = {
        "SourceMutationLock__RequireGitWorktreeCustody": "true",
        "SourceMutationLock__GitWorktreeCustodyAcquireTimeoutSeconds": "10",
    }
    for setting, expected in worker_settings.items():
        observed = required_scalar(worker, setting, context)
        if observed != expected:
            fail(
                f"{context} {setting} must use the reviewed Worker value "
                f"{expected!r}; observed {observed!r}."
            )
        reject(shared, setting, f"{context} shared ConfigMap")
        reject(api, setting, f"{context} API role ConfigMap")


def validate_submission_admission_configuration(
    configmaps: str,
    workloads: tuple[tuple[str, str], ...],
) -> None:
    context = "API submission admission production contract"
    shared = document_named(configmaps, "coding-agent-config", "Kubernetes ConfigMap manifest")
    api = document_named(configmaps, "coding-agent-api-config", "Kubernetes ConfigMap manifest")
    worker = document_named(configmaps, "coding-agent-worker-config", "Kubernetes ConfigMap manifest")
    expected = {
        "AgentSubmissionAdmission__Provider": "SqlServer",
        "AgentSubmissionAdmission__Mode": "Frozen",
        "AgentSubmissionAdmission__CacheTtlMilliseconds": "2000",
        "AgentSubmissionAdmission__RefreshJitterRatio": "0.2",
        "AgentSubmissionAdmission__QueryTimeoutSeconds": "3",
        "AgentSubmissionAdmission__RefreshTimeoutSeconds": str(
            SUBMISSION_ADMISSION_DEADLINE_SECONDS
        ),
        "AgentSubmissionAdmission__RetryAfterSeconds": "30",
        "AgentSubmissionAdmission__MaxFutureClockSkewSeconds": "30",
    }

    configured_keys = re.findall(r"(?m)^  (AgentSubmissionAdmission__[A-Za-z0-9_]+):", api)
    if len(configured_keys) != len(expected) or set(configured_keys) != set(expected):
        fail(
            f"{context} must declare exactly the reviewed settings {sorted(expected)}; "
            f"observed {sorted(configured_keys)}."
        )
    for key, expected_value in expected.items():
        actual = required_scalar(api, key, context)
        if actual != expected_value:
            fail(f"{context} {key} must be exactly {expected_value!r}; observed {actual!r}.")

    for source, role in ((shared, "shared ConfigMap"), (worker, "Worker role ConfigMap")):
        reject(source, "AgentSubmissionAdmission__", role)
    for source, workload_context in workloads:
        reject(source, "AgentSubmissionAdmission__", workload_context)

def validate_readiness_configuration(
    configmaps: str,
    workloads: tuple[tuple[str, str], ...],
) -> None:
    shared = document_named(configmaps, "coding-agent-config", "Kubernetes ConfigMap manifest")
    api = document_named(configmaps, "coding-agent-api-config", "Kubernetes ConfigMap manifest")
    worker = document_named(configmaps, "coding-agent-worker-config", "Kubernetes ConfigMap manifest")
    expected_settings = {
        "AgentReadiness__HardDeadlineSeconds": str(APPLICATION_READINESS_DEADLINE_SECONDS),
        "AgentReadiness__MaximumConcurrentWaiters": "64",
    }
    configured_keys = re.findall(r"(?m)^  (AgentReadiness__[A-Za-z0-9_]+):", shared)
    if len(configured_keys) != len(expected_settings) or set(configured_keys) != set(expected_settings):
        fail(
            "shared ConfigMap must declare exactly the reviewed AgentReadiness settings "
            f"{sorted(expected_settings)}; observed {sorted(configured_keys)}."
        )
    for setting, expected in expected_settings.items():
        observed = required_scalar(shared, setting, "shared ConfigMap")
        if observed != expected:
            fail(
                f"shared ConfigMap must set {setting} to the reviewed production value "
                f"{expected}; observed {observed}."
            )

    for source, context in ((api, "API role ConfigMap"), (worker, "Worker role ConfigMap")):
        reject(source, "AgentReadiness__", context)
    for source, context in workloads:
        reject(source, "AgentReadiness__", context)

    if not (
        SUBMISSION_ADMISSION_DEADLINE_SECONDS
        < APPLICATION_READINESS_DEADLINE_SECONDS
        < READINESS_TIMEOUT_SECONDS
        < READINESS_PERIOD_SECONDS
    ):
        fail(
            "Production readiness budgets must satisfy submission deadline < application "
            "readiness deadline < kubelet timeout < probe period."
        )


def validate_http_transport_configuration(
    configmaps: str,
    workloads: tuple[tuple[str, str], ...],
) -> None:
    context = "HTTP transport production contract"
    shared = document_named(configmaps, "coding-agent-config", "Kubernetes ConfigMap manifest")
    api = document_named(configmaps, "coding-agent-api-config", "Kubernetes ConfigMap manifest")
    worker = document_named(configmaps, "coding-agent-worker-config", "Kubernetes ConfigMap manifest")
    expected_keys = tuple(setting for setting, _ in HTTP_TRANSPORT_PRODUCTION_SETTINGS)

    configured_keys = tuple(
        re.findall(r"(?m)^  (AgentHttpTransport__[A-Za-z0-9_]+):", shared)
    )
    if configured_keys != expected_keys:
        fail(
            f"{context} must declare exactly the reviewed ordered shared settings "
            f"{expected_keys}; observed {configured_keys}."
        )
    for setting, expected in HTTP_TRANSPORT_PRODUCTION_SETTINGS:
        observed = required_scalar(shared, setting, "shared ConfigMap")
        if observed != expected:
            fail(
                f"shared ConfigMap must set {setting} to the reviewed production value "
                f"{expected}; observed {observed}."
            )

    for source, role_context in ((api, "API role ConfigMap"), (worker, "Worker role ConfigMap")):
        reject(source, "AgentHttpTransport__", role_context)
    for source, workload_context in workloads:
        reject(source, "AgentHttpTransport__", workload_context)




def validate_forwarded_headers_ambient_configuration(
    configmaps: str,
    workloads: tuple[tuple[str, str], ...],
) -> None:
    environment_variables = (
        "ASPNETCORE_FORWARDEDHEADERS_ENABLED",
        "DOTNET_FORWARDEDHEADERS_ENABLED",
        "ForwardedHeaders_Enabled",
    )
    for variable_name in environment_variables:
        reject(configmaps, variable_name, "Kubernetes ConfigMap manifest")
        for source, context in workloads:
            reject(source, variable_name, context)


def validate_management_listener_configuration(
    configmaps: str,
    api_deployment: str,
    worker_deployment: str,
) -> None:
    context = "dedicated management listener production contract"
    shared = document_named(configmaps, "coding-agent-config", "Kubernetes ConfigMap manifest")
    api = document_named(configmaps, "coding-agent-api-config", "Kubernetes ConfigMap manifest")
    worker = document_named(configmaps, "coding-agent-worker-config", "Kubernetes ConfigMap manifest")
    for setting, expected in MANAGEMENT_LISTENER_PRODUCTION_SETTINGS:
        observed = required_scalar(shared, setting, context)
        if observed != expected:
            fail(f"{context} must pin {setting} to {expected!r}; observed {observed!r}.")
        reject(api, setting, f"{context} API role override")
        reject(worker, setting, f"{context} Worker role override")
        reject(api_deployment, setting, f"{context} API workload override")
        reject(worker_deployment, setting, f"{context} Worker workload override")

    worker_container = pod_container_blocks(
        worker_deployment, "containers", "volumes", context
    ).get("coding-agent")
    if worker_container is None:
        fail(f"{context} Worker Deployment is missing the coding-agent container.")
    expected_worker_ports = '''          ports:
            - name: http
              containerPort: 8080
              protocol: TCP
            - name: management-http
              containerPort: 8081
              protocol: TCP
'''
    require_count(worker_container, expected_worker_ports, 1, context)
    require_count(worker_container, "              containerPort: ", 2, context)
    require_count(worker_container, "              port: management-http\n", 3, context)
    reject(worker_container, "              port: http\n", context)
    reject(worker_container, "operator-https", context)


def validate_observability_configuration(
    configmaps: str,
    workloads: tuple[tuple[str, str], ...],
) -> None:
    settings = (
        (
            "OpenTelemetry__Otlp__Endpoint",
            "https://otel-collector.observability.svc.cluster.local:4317",
        ),
        ("OpenTelemetry__Otlp__AllowInsecureEndpoint", "false"),
        ("OpenTelemetry__Otlp__Compression", "None"),
        ("OpenTelemetry__Otlp__MetricTemporalityPreference", "Cumulative"),
        (
            "OpenTelemetry__Otlp__MetricDefaultHistogramAggregation",
            "ExplicitBucketHistogram",
        ),
    )
    environment_overrides = (
        "OTEL_EXPORTER_OTLP_ENDPOINT",
        "OTEL_EXPORTER_OTLP_HEADERS",
        "OTEL_EXPORTER_OTLP_PROTOCOL",
        "OTEL_EXPORTER_OTLP_TIMEOUT",
        "OTEL_EXPORTER_OTLP_INSECURE",
        "OTEL_EXPORTER_OTLP_COMPRESSION",
        "OTEL_EXPORTER_OTLP_CERTIFICATE",
        "OTEL_EXPORTER_OTLP_CLIENT_CERTIFICATE",
        "OTEL_EXPORTER_OTLP_CLIENT_KEY",
        "OTEL_EXPORTER_OTLP_TRACES_ENDPOINT",
        "OTEL_EXPORTER_OTLP_TRACES_HEADERS",
        "OTEL_EXPORTER_OTLP_TRACES_PROTOCOL",
        "OTEL_EXPORTER_OTLP_TRACES_TIMEOUT",
        "OTEL_EXPORTER_OTLP_TRACES_INSECURE",
        "OTEL_EXPORTER_OTLP_TRACES_COMPRESSION",
        "OTEL_EXPORTER_OTLP_TRACES_CERTIFICATE",
        "OTEL_EXPORTER_OTLP_TRACES_CLIENT_CERTIFICATE",
        "OTEL_EXPORTER_OTLP_TRACES_CLIENT_KEY",
        "OTEL_EXPORTER_OTLP_METRICS_ENDPOINT",
        "OTEL_EXPORTER_OTLP_METRICS_HEADERS",
        "OTEL_EXPORTER_OTLP_METRICS_PROTOCOL",
        "OTEL_EXPORTER_OTLP_METRICS_TIMEOUT",
        "OTEL_EXPORTER_OTLP_METRICS_INSECURE",
        "OTEL_EXPORTER_OTLP_METRICS_COMPRESSION",
        "OTEL_EXPORTER_OTLP_METRICS_CERTIFICATE",
        "OTEL_EXPORTER_OTLP_METRICS_CLIENT_CERTIFICATE",
        "OTEL_EXPORTER_OTLP_METRICS_CLIENT_KEY",
        "OTEL_EXPORTER_OTLP_LOGS_ENDPOINT",
        "OTEL_EXPORTER_OTLP_LOGS_HEADERS",
        "OTEL_EXPORTER_OTLP_LOGS_PROTOCOL",
        "OTEL_EXPORTER_OTLP_LOGS_TIMEOUT",
        "OTEL_EXPORTER_OTLP_LOGS_INSECURE",
        "OTEL_EXPORTER_OTLP_LOGS_COMPRESSION",
        "OTEL_EXPORTER_OTLP_LOGS_CERTIFICATE",
        "OTEL_EXPORTER_OTLP_LOGS_CLIENT_CERTIFICATE",
        "OTEL_EXPORTER_OTLP_LOGS_CLIENT_KEY",
        "OTEL_EXPORTER_OTLP_METRICS_TEMPORALITY_PREFERENCE",
        "OTEL_EXPORTER_OTLP_METRICS_DEFAULT_HISTOGRAM_AGGREGATION",
        "CORECLR_ENABLE_PROFILING",
        "CORECLR_PROFILER",
        "CORECLR_PROFILER_PATH",
        "CORECLR_PROFILER_PATH_32",
        "CORECLR_PROFILER_PATH_64",
        "COR_ENABLE_PROFILING",
        "COR_PROFILER",
        "COR_PROFILER_PATH",
        "COR_PROFILER_PATH_32",
        "COR_PROFILER_PATH_64",
        "DOTNET_ADDITIONAL_DEPS",
        "DOTNET_SHARED_STORE",
        "DOTNET_STARTUP_HOOKS",
        "OTEL_CONFIG_FILE",
        "OTEL_EXPERIMENTAL_FILE_BASED_CONFIGURATION_ENABLED",
        "OTEL_LOGS_EXPORTER",
        "OTEL_METRICS_EXPORTER",
        "OTEL_TRACES_EXPORTER",
    )
    runtime_instrumentation_prefixes = (
        "OTEL_DOTNET_AUTO_",
        "OTEL_DOTNET_EXPERIMENTAL_",
    )
    shared = document_named(configmaps, "coding-agent-config", "Kubernetes ConfigMap manifest")
    api = document_named(configmaps, "coding-agent-api-config", "Kubernetes ConfigMap manifest")
    worker = document_named(configmaps, "coding-agent-worker-config", "Kubernetes ConfigMap manifest")

    for setting, expected in settings:
        observed = required_scalar(shared, setting, "shared ConfigMap")
        if observed != expected:
            fail(
                f"shared ConfigMap must set {setting} to the reviewed production value "
                f"{expected}; observed {observed}."
            )

        for source, context in ((api, "API role ConfigMap"), (worker, "Worker role ConfigMap")):
            reject(source, setting, context)
        for source, context in workloads:
            reject(source, setting, context)

    # Check longer names first so a forbidden exact variable is reported instead of a
    # shorter forbidden name that happens to be its prefix (for example,
    # CORECLR_PROFILER_PATH before CORECLR_PROFILER). The underlying rejection stays
    # fail-closed because every reviewed name is still checked against every source.
    for environment_override in sorted(
        environment_overrides,
        key=lambda item: (-len(item), item),
    ):
        reject(configmaps, environment_override, "Kubernetes ConfigMap manifest")
        for source, context in workloads:
            reject(source, environment_override, context)

    for prefix in runtime_instrumentation_prefixes:
        if re.search(rf"(?m)^  {re.escape(prefix)}[A-Z0-9_]*:", configmaps):
            fail(
                "Kubernetes ConfigMap manifest must not contain a forbidden runtime "
                f"instrumentation environment variable with prefix {prefix}."
            )
        for source, context in workloads:
            if re.search(
                rf"(?m)^\s+- name: {re.escape(prefix)}[A-Z0-9_]*\s*$",
                source,
            ):
                fail(
                    f"{context} must not contain a forbidden runtime instrumentation "
                    f"environment variable with prefix {prefix}."
                )


def validate_configmap_immutability(configmaps: str) -> None:
    for name in (
        "coding-agent-config",
        "coding-agent-api-config",
        "coding-agent-worker-config",
    ):
        context = f"{name} envFrom ConfigMap immutability contract"
        configmap = document_named(configmaps, name, context)
        require_count(configmap, "immutable: true\n", 1, context)


def validate_worker_retry_configuration(
    configmaps: str,
    workloads: tuple[tuple[str, str], ...],
) -> None:
    settings = {
        "AgentJobs__WorkerAdmissionRetryJitterRatio": "0.2",
        "AgentJobs__WorkerAdmissionCheckTimeoutSeconds": "10",
        "AgentJobs__WorkerAdmissionRefreshJitterRatio": "0.2",
    }
    shared = document_named(configmaps, "coding-agent-config", "Kubernetes ConfigMap manifest")
    api = document_named(configmaps, "coding-agent-api-config", "Kubernetes ConfigMap manifest")
    worker = document_named(configmaps, "coding-agent-worker-config", "Kubernetes ConfigMap manifest")

    for setting, reviewed_value in settings.items():
        if required_scalar(shared, setting, "shared ConfigMap") != reviewed_value:
            fail(
                f"shared ConfigMap must set {setting} to the reviewed production value "
                f"{reviewed_value}."
            )
        reject(api, setting, "API role ConfigMap")
        reject(worker, setting, "Worker role ConfigMap")
        for source, context in workloads:
            reject(source, setting, context)

def validate_durable_token_budget_configuration(
    configmaps: str,
    workloads: tuple[tuple[str, str], ...],
) -> None:
    shared = document_named(configmaps, "coding-agent-config", "Kubernetes ConfigMap manifest")
    api = document_named(configmaps, "coding-agent-api-config", "Kubernetes ConfigMap manifest")
    worker = document_named(configmaps, "coding-agent-worker-config", "Kubernetes ConfigMap manifest")
    context = "Worker role ConfigMap durable token budget"
    reviewed = {
        "Agent__MaxInputTokensPerRun": 32_000_000,
        "Agent__MaxOutputTokensPerRun": 1_048_576,
        "Agent__MaxTotalTokensPerRun": 33_048_576,
        "OpenAI__MaxInputTokensPerCall": 1_000_000,
        "OpenAI__MaxOutputTokensPerCall": 32_768,
    }

    values: dict[str, int] = {}
    for setting in reviewed:
        raw = required_scalar(worker, setting, "Worker role ConfigMap")
        if not re.fullmatch(r"[1-9][0-9]*", raw):
            fail(f"{context} {setting} must be a positive integer.")
        value = int(raw)
        if value > 9_223_372_036_854_775_807:
            fail(f"{context} {setting} exceeds the signed 64-bit accounting range.")
        values[setting] = value

    maximum_run_dimension_sum = (
        values["Agent__MaxInputTokensPerRun"] + values["Agent__MaxOutputTokensPerRun"]
    )
    if maximum_run_dimension_sum > 9_223_372_036_854_775_807:
        fail(f"{context} per-run input plus output ceilings overflow signed 64-bit accounting.")
    if values["Agent__MaxTotalTokensPerRun"] > maximum_run_dimension_sum:
        fail(f"{context} total ceiling cannot exceed the sum of input and output ceilings.")

    maximum_per_call_total = (
        values["OpenAI__MaxInputTokensPerCall"] + values["OpenAI__MaxOutputTokensPerCall"]
    )
    if maximum_per_call_total > 9_223_372_036_854_775_807:
        fail(f"{context} per-call input plus output ceilings overflow signed 64-bit accounting.")
    if (
        values["OpenAI__MaxInputTokensPerCall"] > values["Agent__MaxInputTokensPerRun"]
        or values["OpenAI__MaxOutputTokensPerCall"] > values["Agent__MaxOutputTokensPerRun"]
        or maximum_per_call_total > values["Agent__MaxTotalTokensPerRun"]
    ):
        fail(f"{context} per-call reservations must fit every corresponding per-run ceiling.")

    for setting, expected in reviewed.items():
        if values[setting] != expected:
            fail(f"{context} {setting} must equal reviewed production value {expected}.")
        reject(shared, setting, "shared role ConfigMap")
        reject(api, setting, "API role ConfigMap")
        for workload, workload_context in workloads:
            reject(workload, setting, workload_context)

def validate_deployment_route_configuration(
    configmaps: str,
    replay_manifest_bytes: bytes,
) -> None:
    context = "shared deployment-route ConfigMap"
    shared = document_named(configmaps, "coding-agent-config", "Kubernetes ConfigMap manifest")
    api = document_named(configmaps, "coding-agent-api-config", "Kubernetes ConfigMap manifest")
    worker = document_named(configmaps, "coding-agent-worker-config", "Kubernetes ConfigMap manifest")

    proxy_endpoint = required_scalar(worker, "OpenAI__EgressProxyEndpoint", "Worker role ConfigMap")
    if proxy_endpoint != "http://coding-agent-egress-proxy.coding-agent-egress.svc.cluster.local:3128":
        fail("Worker role ConfigMap must pin the reviewed coding-agent egress proxy Service authority.")
    if required_scalar(worker, "OpenAI__RequireEgressProxy", "Worker role ConfigMap") != "true":
        fail("Worker role ConfigMap must require explicit OpenAI egress proxying.")
    if required_scalar(worker, "OpenAI__MaxCachedModelClients", "Worker role ConfigMap") != "32":
        fail(
            "Worker role ConfigMap must pin OpenAI__MaxCachedModelClients to the "
            "reviewed production value 32."
        )
    reject(shared, "OpenAI__EgressProxyEndpoint", "shared role ConfigMap")
    reject(api, "OpenAI__EgressProxyEndpoint", "API role ConfigMap")
    reject(shared, "OpenAI__RequireEgressProxy", "shared role ConfigMap")
    reject(api, "OpenAI__RequireEgressProxy", "API role ConfigMap")
    reject(shared, "OpenAI__MaxCachedModelClients", "shared role ConfigMap")
    reject(api, "OpenAI__MaxCachedModelClients", "API role ConfigMap")

    reject(configmaps, "AgentDeploymentRoute__DevelopmentRouteSha256", context)
    reject(api, "AgentDeploymentRoute__", "API role ConfigMap")
    reject(worker, "AgentDeploymentRoute__", "Worker role ConfigMap")
    for file_name, setting in ROUTE_ARTIFACTS:
        expected = f"{ROUTE_ARTIFACT_ROOT}/{file_name}"
        if required_scalar(shared, setting, context) != expected:
            fail(f"{context} must set {setting} to {expected}.")

    evidence_digest = required_scalar(shared, "AgentDeploymentRoute__EvidenceSha256", context)
    trust_digest = required_scalar(shared, "AgentDeploymentRoute__TrustBundleSha256", context)
    if evidence_digest != ZERO_SHA256 or trust_digest != ZERO_SHA256:
        fail(f"{context} repository base must retain fail-closed zero evidence/trust digest placeholders.")

    route_target_image = required_scalar(shared, "AgentDeploymentRoute__TargetImageDigest", context)
    worker_image = required_scalar(worker, "AgentExecution__DockerImage", "Worker role ConfigMap")
    if "@" not in worker_image or route_target_image != worker_image.rsplit("@", 1)[1]:
        fail("shared deployment-route target image must exactly match the Worker sandbox image digest.")

    for setting in (
        "AgentDeploymentRoute__MinimumAttestationSequence",
        "AgentDeploymentRoute__MinimumTrustBundleSequence",
    ):
        value = required_scalar(shared, setting, context)
        if not value.isdigit() or int(value) <= 0:
            fail(f"{context} {setting} must be a positive integer.")

    configured_manifest_digest = required_scalar(
        shared,
        "AgentDeploymentRoute__ReplayManifestSha256",
        context,
    )
    actual_manifest_digest = hashlib.sha256(replay_manifest_bytes).hexdigest()
    if configured_manifest_digest != actual_manifest_digest:
        fail("shared deployment-route replay manifest digest does not match repository manifest bytes.")


def validate_deployment_route_example_secret(source: str) -> None:
    context = "deployment-route example Secret"
    route_secret = document_named(source, ROUTE_ARTIFACT_SECRET, context)
    require(route_secret, "kind: Secret", context)
    require_count(route_secret, "immutable: true", 1, context)
    for file_name, _ in ROUTE_ARTIFACTS:
        require_count(route_secret, f"  {file_name}: |", 1, context)
    reject(route_secret, "-----BEGIN PRIVATE KEY-----", context)
    reject(route_secret, "privateKey", context)


def validate_network_policies(source: str) -> None:
    context = "Kubernetes NetworkPolicy manifest"
    default_deny = document_named(source, "default-deny", context)
    require(default_deny, "podSelector: {}", "default-deny NetworkPolicy")
    require(default_deny, "- Ingress", "default-deny NetworkPolicy")
    require(default_deny, "- Egress", "default-deny NetworkPolicy")
    reject(default_deny, "ingress:", "default-deny NetworkPolicy")
    reject(default_deny, "egress:", "default-deny NetworkPolicy")

    api_ingress = document_named(source, "allow-api-ingress", context)
    require(api_ingress, "kubernetes.io/metadata.name: ingress-nginx", "API ingress NetworkPolicy")
    require(api_ingress, "app.kubernetes.io/name: ingress-nginx", "API ingress NetworkPolicy")
    require(api_ingress, "app.kubernetes.io/component: controller", "API ingress NetworkPolicy")
    require(api_ingress, "port: 8080", "API ingress NetworkPolicy")
    require_count(api_ingress, "    - from:", 1, "API ingress NetworkPolicy")
    require_count(api_ingress, "        - namespaceSelector:", 1, "API ingress NetworkPolicy")
    require_count(api_ingress, "          podSelector:", 1, "API ingress NetworkPolicy")
    reject(api_ingress, "podSelector: {}", "API ingress NetworkPolicy")
    reject(api_ingress, "        - podSelector:", "API ingress NetworkPolicy")
    reject(api_ingress, "ipBlock:", "API ingress NetworkPolicy")
    reject(api_ingress, "port: 8443", "API ingress NetworkPolicy")
    reject(api_ingress, "port: 8081", "API ingress NetworkPolicy")

    operator_ingress = document_named(source, "allow-operator-ingress", context)
    operator_peer = """        - namespaceSelector:
            matchLabels:
              kubernetes.io/metadata.name: coding-agent-operator-gateway
          podSelector:
            matchLabels:
              app.kubernetes.io/name: coding-agent-operator-gateway
              app.kubernetes.io/component: gateway
      ports:
        - protocol: TCP
          port: 8443"""
    require(operator_ingress, operator_peer, "Operator ingress NetworkPolicy")
    require_count(operator_ingress, "    - from:", 1, "Operator ingress NetworkPolicy")
    require_count(
        operator_ingress,
        "        - namespaceSelector:",
        1,
        "Operator ingress NetworkPolicy",
    )
    require_count(
        operator_ingress,
        "          podSelector:",
        1,
        "Operator ingress NetworkPolicy",
    )
    require_count(operator_ingress, "          port: 8443", 1, "Operator ingress NetworkPolicy")
    reject(operator_ingress, "podSelector: {}", "Operator ingress NetworkPolicy")
    reject(operator_ingress, "namespaceSelector: {}", "Operator ingress NetworkPolicy")
    reject(operator_ingress, "        - podSelector:", "Operator ingress NetworkPolicy")
    reject(operator_ingress, "ipBlock:", "Operator ingress NetworkPolicy")
    reject(operator_ingress, "port: 8080", "Operator ingress NetworkPolicy")
    reject(operator_ingress, "port: 8081", "Operator ingress NetworkPolicy")

    api = document_named(source, "allow-api-egress", context)
    require(api, "port: 53", "API egress NetworkPolicy")
    require(api, "port: 4317", "API egress NetworkPolicy")
    require(api, "port: 1433", "API egress NetworkPolicy")
    reject(api, "port: 2376", "API egress NetworkPolicy")
    reject(api, "port: 443", "API egress NetworkPolicy")
    reject(api, "cidr: 0.0.0.0/0", "API egress NetworkPolicy")

    worker = document_named(source, "allow-worker-egress", context)
    for fragment in ("port: 53", "port: 2376", "port: 4317", "port: 3128", "port: 1433"):
        require(worker, fragment, "Worker egress NetworkPolicy")
    require_count(worker, "    - to:", 5, "Worker egress NetworkPolicy")
    require_count(worker, "      ports:", 5, "Worker egress NetworkPolicy")
    require_count(worker, "          port:", 6, "Worker egress NetworkPolicy")
    proxy_peer = """        - namespaceSelector:
            matchLabels:
              kubernetes.io/metadata.name: coding-agent-egress
          podSelector:
            matchLabels:
              app.kubernetes.io/name: coding-agent-egress-proxy
              app.kubernetes.io/component: proxy
      ports:
        - protocol: TCP
          port: 3128"""
    require(worker, proxy_peer, "Worker egress NetworkPolicy")
    reject(worker, "port: 443", "Worker egress NetworkPolicy")
    reject(worker, "cidr: 0.0.0.0/0", "Worker egress NetworkPolicy")
    reject(worker, "cidr: ::/0", "Worker egress NetworkPolicy")
    reject(worker, "podSelector: {}", "Worker egress NetworkPolicy")
    reject(worker, "    - {}", "Worker egress NetworkPolicy")

    migration = document_named(source, "allow-sql-migration-egress", context)
    require(migration, "port: 53", "Migration egress NetworkPolicy")
    require(migration, "port: 1433", "Migration egress NetworkPolicy")
    reject(migration, "port: 2376", "Migration egress NetworkPolicy")
    reject(migration, "port: 443", "Migration egress NetworkPolicy")
    reject(migration, "cidr: 0.0.0.0/0", "Migration egress NetworkPolicy")

    sandbox_ingress = document_named(source, "allow-docker-sandbox-ingress", context)
    require(sandbox_ingress, "app.kubernetes.io/component: worker", "Docker sandbox ingress NetworkPolicy")
    require(sandbox_ingress, "port: 2376", "Docker sandbox ingress NetworkPolicy")
    reject(source, "cidr: 0.0.0.0/0", context)
    reject(source, "cidr: ::/0", context)
    require_count(source, "cidr: 192.0.2.0/24", 3, context)
    require_count(source, "kind: NetworkPolicy", 7, context)



def validate_workspace_csi_lifecycle_contract(sources: dict[str, str]) -> None:
    runner = sources["workspace_csi_lifecycle_runner"]
    for fragment in (
        'secure.require_production_platform()',
        '"--ignore-not-found=true", "--output=json"',
        'def observe_attached_volume(',
        'if target_attachment_uid == source_attachment_uid:',
        'if target_probe["canarySha256"] != source_probe["canarySha256"]:',
        '"pvcRetainedForCustody": True',
        '"manualCleanupRequired": True',
        '"pvcRetainedForCustody": retained',
        '"manualCleanupRequired": retained',
        'value.add_argument("--acknowledge-retained-volume-custody", required=True, choices=("yes",))',
        'if document is None:',
        'best_effort_cleanup_pods(client, expected, state)',
        'runtime_image_digest(container.get("imageID"), category) != expected_digest',
    ):
        require(runner, fragment, "workspace CSI lifecycle acceptance runner")
    require_before(
        runner,
        'timeline.record("source-detached")',
        'name=state.target_pod_name',
        "workspace CSI lifecycle source detach and target create ordering",
    )
    require_before(
        runner,
        'if target_attachment_uid == source_attachment_uid:',
        'target_probe = parse_probe_result',
        "workspace CSI lifecycle attachment identity validation ordering",
    )
    for forbidden in (
        'allowed_return_codes=frozenset({0, 1})',
        'if str(error) in {',
        'delete_persistentvolumeclaim',
        'delete_persistentvolume',
    ):
        reject(runner, forbidden, "workspace CSI lifecycle acceptance runner")

    validator = sources["workspace_csi_lifecycle_validator"]
    for fragment in (
        'SCHEMA = "coding-agent-kubernetes-workspace-csi-lifecycle/v1"',
        'parser.add_argument("--expected-workspace-storage-class-uid", required=True)',
        'parser.add_argument("--expected-csi-driver-uid", required=True)',
        'parser.add_argument("--expected-source-node-uid", required=True)',
        'parser.add_argument("--expected-target-node-uid", required=True)',
        'def validate_no_raw_inputs(',
        'if target["targetAttachmentUidToken"] == source["sourceAttachmentUidToken"]:',
        'if target["canarySha256"] != source_digest:',
        'manual_cleanup = custody["manualCleanupRequired"]',
        'pvc_retained = custody["pvcRetainedForCustody"]',
        'if manual_cleanup != pvc_retained:',
    ):
        require(validator, fragment, "workspace CSI lifecycle evidence validator")

    lifecycle_test = sources["workspace_csi_lifecycle_test"]
    for fragment in (
        'test_same_attachment_uid_fails_closed',
        'test_canary_storage_class_driver_and_node_drift_fail_closed',
        'test_raw_identity_and_forbidden_field_names_are_rejected',
        'test_failure_custody_distinguishes_pre_create_and_retained_pvc',
        'test_source_detach_precedes_target_create_in_orchestrator',
        'test_rbac_has_required_access_and_no_secret_exec_or_control_mutation',
        'test_runtime_image_digest_is_normalized_and_compared_exactly',
        'test_runner_does_not_treat_kubectl_errors_as_not_found_or_match_exception_text',
    ):
        require(lifecycle_test, fragment, "workspace CSI lifecycle negative tests")

    lifecycle_contract_test = sources["workspace_csi_lifecycle_contract_test"]
    for fragment in (
        'test_lifecycle_runner_exists_and_requires_protected_storage_and_node_identity',
        'test_lifecycle_evidence_validator_binds_cross_node_detach_and_reattach',
        'test_lifecycle_identity_is_separate_and_cannot_mutate_cluster_control_objects',
        'test_dedicated_probe_is_digest_pinned_nonroot_and_has_durable_canary_protocol',
        'test_production_docs_require_live_lifecycle_gate_without_claiming_node_failure',
    ):
        require(lifecycle_contract_test, fragment, "workspace CSI lifecycle repository contract tests")

    rbac = sources["workspace_csi_lifecycle_rbac"]
    for fragment in (
        'name: coding-agent-workspace-csi-lifecycle-acceptance',
        'resources: ["storageclasses"]',
        'resources: ["csidrivers"]',
        'resources: ["nodes"]',
        'resources: ["persistentvolumes"]',
        'resources: ["volumeattachments"]',
        'resources: ["pods", "persistentvolumeclaims"]',
        'resources: ["pods/log"]',
    ):
        require(rbac, fragment, "workspace CSI lifecycle acceptance RBAC")
    for forbidden in (
        'resources: ["secrets"]',
        'resources: ["pods/exec"]',
        'verbs: ["patch", "update"]',
        'verbs: ["delete", "patch"]',
        'resources: ["nodes"]\n    verbs: ["get", "list", "watch", "delete"]',
        'resources: ["persistentvolumes"]\n    verbs: ["get", "list", "watch", "delete"]',
        'resources: ["volumeattachments"]\n    verbs: ["get", "list", "watch", "delete"]',
    ):
        reject(rbac, forbidden, "workspace CSI lifecycle acceptance RBAC")

    probe_dockerfile = sources["csi_probe_dockerfile"]
    probe_syntax_lines = [
        line
        for line in probe_dockerfile.splitlines()
        if re.match(r"(?i)^#\s*syntax\s*=", line.strip())
    ]
    if not probe_dockerfile.startswith(EXPECTED_DOCKERFILE_SYNTAX + "\n") or probe_syntax_lines != [
        EXPECTED_DOCKERFILE_SYNTAX
    ]:
        fail(
            "CSI probe image Dockerfile frontend must be the sole first-line parser directive "
            f"{EXPECTED_DOCKERFILE_SYNTAX!r}; got {probe_syntax_lines!r}"
        )
    for forbidden in (
        "ARG BUILDKIT_SYNTAX",
        "ARG DOTNET_SDK_IMAGE",
        "ARG DOTNET_RUNTIME_IMAGE",
        "FROM ${",
        "FROM $",
    ):
        reject(probe_dockerfile, forbidden, "CSI probe image Dockerfile")
    for fragment in (
        'FROM mcr.microsoft.com/dotnet/sdk:10.0.400-noble@sha256:e1ffd2a92ae84c1291bc1b6887501f8af98e6331e7af6d4c8d37168c5e87a64c AS build',
        'FROM mcr.microsoft.com/dotnet/aspnet:10.0.11-noble@sha256:a4556ed033fa96f984bb7a8d348851cb2d36b1281dd2420070045f664fbb5f94 AS runtime',
        '--locked-mode',
        CSI_PROBE_OFFLINE_PUBLISH,
        CSI_PROBE_OFFLINE_FINALIZATION,
        'COPY --from=build --chown=1654:1654 /out/ ./',
        'USER 1654:1654',
        'ENTRYPOINT ["dotnet", "CodingAgent.CsiProbe.dll"]',
    ):
        require(probe_dockerfile, fragment, "CSI probe image Dockerfile")
    require_count(probe_dockerfile, "dotnet publish ", 1, "CSI probe image Dockerfile")
    require_count(probe_dockerfile, "--network=none", 2, "CSI probe image Dockerfile")
    for forbidden in (
        "RUN --network=default",
        "RUN --network=host",
        "RUN --network=none test ! -e /tmp/coding-agent-nuget",
    ):
        reject(probe_dockerfile, forbidden, "CSI probe image Dockerfile network boundary")

    probe_project = sources["csi_probe_project"]
    require(probe_project, "<TargetFramework>net10.0</TargetFramework>", "CSI probe project")
    require(probe_project, "<AllowUnsafeBlocks>true</AllowUnsafeBlocks>", "CSI probe project")

    probe_command = sources["csi_probe_command"]
    for fragment in (
        'Flush(flushToDisk: true)',
        'new ProbeResult("write", attemptId, digest, CanaryBytes, "file-flush-and-directory-fsync")',
        'workspace != "/workspace"',
        'FileOptions.WriteThrough',
        'O_NOFOLLOW',
    ):
        require(probe_command, fragment, "CSI probe durable canary command")

    probe_test = sources["csi_probe_test"]
    for fragment in (
        'Parse_accepts_the_exact_reviewed_protocol_without_touching_the_runtime_filesystem',
        'Parse_rejects_any_protocol_drift',
        'RunAsync_reports_bounded_failure_for_invalid_arguments',
    ):
        require(probe_test, fragment, "CSI probe command tests")

    for key in (
        "target_acceptance_readme_document",
        "target_acceptance_deployment_document",
        "target_acceptance_operations_document",
        "target_acceptance_reference_document",
        "target_acceptance_comparison_document",
    ):
        document = sources[key]
        require(document, "workspace CSI lifecycle acceptance", f"{key} CSI lifecycle documentation")
        require(document, "non-graceful node failure", f"{key} CSI lifecycle documentation")
        require(document, "operator cleanup workflow", f"{key} CSI lifecycle documentation")
        require(document, "禁止先读取本次 live 对象的 UID", f"{key} CSI lifecycle documentation")
        require(document, "不构成 live CSI 结果", f"{key} CSI lifecycle documentation")
        require(document, "release-csi-probe-image.yml", f"{key} CSI probe release documentation")
        require(document, "不发布 mutable tag", f"{key} CSI probe release documentation")
        require(document, "--expected-probe-image", f"{key} CSI probe release documentation")
        require(document, "禁止从 live Pod 的 `imageID` 反推", f"{key} CSI probe release documentation")
        require(document, "provenance/SBOM attestation bundle", f"{key} CSI probe release documentation")


def validate_remote_buildkit_boundary(
    source: str, helper: str, expected_count: int, context: str, *, collector: str
) -> None:
    for forbidden in (
        "driver: docker-container",
        "driver-opts:",
        "buildkitd-flags:",
        "buildkitd-config:",
        "buildkitd-config-inline:",
        "config-inline:",
        "append:",
        "allow:",
        "allow-insecure-entitlement",
        "network.host",
        "security.insecure",
    ):
        reject(source, forbidden, context)
    for fragment in (
        "driver: remote",
        "endpoint: docker-container://",
        "use: false",
        "install: false",
        "cache-binary: false",
        "cleanup: true",
        f"python3 {REMOTE_BUILDKIT_HELPER} start",
        f"python3 {REMOTE_BUILDKIT_HELPER} verify",
        f"python3 {REMOTE_BUILDKIT_HELPER} capture",
        f"python3 {REMOTE_BUILDKIT_HELPER} cleanup",
    ):
        require_count(source, fragment, expected_count, context)
    reject(source, "cache-binary: true", context)
    reject(source, "cleanup: false", context)
    require_count(source, '--container "${BUILDKIT_CONTAINER}"', expected_count * 4, context)
    reject(source, '--container "${{ env.BUILDKIT_CONTAINER }}"', context)
    require_count(source, "if: always()", expected_count * 2 + 3, context)
    require_count(source, '--workspace "${GITHUB_WORKSPACE}"', expected_count * 2, context)
    helper_context = "remote BuildKit boundary helper"
    for fragment in (
        'BUILDKIT_COMMAND = ("--log-format=text",)',
        '"run",\n            "--detach",\n            "--pull=always"',
        '"--privileged"',
        '"--network",\n            "bridge"',
        '"--restart=no"',
        '"Config.Cmd": list(BUILDKIT_COMMAND)',
        '"HostConfig.NetworkMode": "bridge"',
        '"HostConfig.Privileged": True',
        're.search(r"(?m)^Driver:\\s+remote\\s*$", inspect_text)',
        'run(("docker", "buildx", "rm", builder))',
        'run(("docker", "container", "rm", "--force", container))',
        'sys.platform != "linux"',
        'workspace.anchor != "/"',
        'os.O_DIRECTORY | os.O_NOFOLLOW | os.O_CLOEXEC',
        'os.O_WRONLY | os.O_CREAT | os.O_EXCL | os.O_NOFOLLOW | os.O_CLOEXEC',
        'dir_fd=current_fd',
        'follow_symlinks=False',
        'value.st_nlink != 1',
        'os.fsync(file_fd)',
        'os.fsync(directory_fd)',
        'Refusing to replace pre-existing BuildKit evidence',
        'result = run_bounded(',
        'MAX_COMMAND_OUTPUT_BYTES = 4 * 1024 * 1024',
        'COMMAND_TIMEOUT_SECONDS = 300',
        'timeout=COMMAND_TIMEOUT_SECONDS, maximum=MAX_COMMAND_OUTPUT_BYTES',
        'result = run(BUILDER_INVENTORY if builder else CONTAINER_INVENTORY, check=False)',
        'return name in inventory_names(result.stdout, builder=builder)',
    ):
        require(helper, fragment, helper_context)
    cleanup = helper.partition("def cleanup(")[2].partition("\ndef parse_args(")[0]
    for fragment in (
        'failures: list[str] = []',
        'failures.append("builder cleanup")',
        'failures.append("container cleanup")',
        'failures.append("builder absence verification")',
        'failures.append("container absence verification")',
        'failures.append(f"Remote Buildx builder survived explicit cleanup: {builder}")',
        'failures.append(f"Explicit BuildKit container survived cleanup: {container}")',
        'if failures:',
        'raise BoundaryError("Remote BuildKit cleanup failed: " + "; ".join(failures)) from None',
    ):
        require(cleanup, fragment, helper_context)
    require_count(cleanup, 'except (BoundaryError, OSError, subprocess.SubprocessError):\n        failures.append(', 4, helper_context)
    require_count(cleanup, 'if resource_exists(("docker", "buildx", "inspect", builder)):', 2, helper_context)
    require_count(cleanup, 'if resource_exists(("docker", "container", "inspect", container)):', 2, helper_context)
    require_count(cleanup, 'raise BoundaryError(', 1, helper_context)
    require_before(cleanup, 'failures.append("container absence verification")', 'if failures:', helper_context)
    reject(cleanup, 'return', helper_context)
    reject(helper, "--allow-insecure-entitlement=", helper_context)
    reject(helper, "subprocess.run(", helper_context)
    for fragment in (
        "shell=False", "stdin=subprocess.DEVNULL", "close_fds=True",
        "if len(data) > self.maximum - len(self.buffers[fd]):",
        "raise BoundedProcessError(capture.reason)",
        "deadline = loop.time() + timeout", "if loop.time() >= deadline:",
        "transport.close()",
        "cleanup_deadline = loop.time() + CLEANUP_TIMEOUT_SECONDS",
        "max(0, cleanup_deadline - loop.time())",
        "if loop.time() >= cleanup_deadline:\n                    raise BoundedProcessError(FailureReason.CLEANUP) from None",
    ):
        require(collector, fragment, "remote BuildKit bounded subprocess collector")


def validate_csi_probe_release_supply_chain_contract(sources: dict[str, str]) -> None:
    workflow = sources["csi_probe_release_workflow"]
    context = "CSI probe release workflow"
    require(
        workflow,
        'on:\n  push:\n    tags:\n      - "v*"\n\npermissions: {}',
        context,
    )
    for forbidden in ("\n  pull_request:", "\n  workflow_dispatch:"):
        reject(workflow, forbidden, context)
    require_count(workflow, "permissions: {}", 1, context)
    require(workflow, 'if [[ "${GITHUB_REF_PROTECTED}" != "true" ]]; then', context)
    require(workflow, 'BUILDX_NO_DEFAULT_ATTESTATIONS: "1"', context)

    for action, expected in (
        ("actions/checkout", CHECKOUT_ACTION),
        ("docker/setup-buildx-action", SETUP_BUILDX_ACTION),
        ("docker/login-action", LOGIN_ACTION),
        ("docker/build-push-action", BUILD_PUSH_ACTION),
        ("actions/upload-artifact", UPLOAD_ARTIFACT_ACTION),
        ("actions/download-artifact", DOWNLOAD_ARTIFACT_ACTION),
        ("actions/attest", ATTEST_ACTION),
    ):
        require_pinned_action_references(workflow, action, expected, context)

    build = workflow_job_named(workflow, "build_scan", context)
    attest = workflow_job_named(workflow, "attest_inventory", context)
    require_job_permissions(
        build,
        {"contents": "read", "packages": "write"},
        "CSI probe build/scan job",
    )
    require_count(build, SETUP_BUILDX_ACTION, 2, "CSI probe independent builders")
    validate_remote_buildkit_boundary(
        build,
        sources["remote_buildkit_helper"],
        2,
        "CSI probe independent builders",
        collector=sources["bounded_process_capture"],
    )
    require_count(build, BUILD_PUSH_ACTION, 2, "CSI probe independent builds")
    for fragment in (
        "id: buildx-primary",
        "id: buildx-verification",
        "builder: ${{ steps.buildx-primary.outputs.name }}",
        "builder: ${{ steps.buildx-verification.outputs.name }}",
        "name: csi-probe-primary-${{ github.run_id }}-${{ github.run_attempt }}",
        "name: csi-probe-verification-${{ github.run_id }}-${{ github.run_attempt }}",
        "endpoint: docker-container://${{ steps.buildkit-primary.outputs.container }}",
        "endpoint: docker-container://${{ steps.buildkit-verification.outputs.container }}",
        "Verify primary CSI probe remote BuildKit entitlement boundary",
        "Verify independent CSI probe verification remote BuildKit entitlement boundary",
        "Capture primary CSI probe remote BuildKit evidence",
        "Remove primary CSI probe remote Buildx and BuildKit resources",
    ):
        require(build, fragment, "CSI probe independent builders")
    for title, buildkit_step, buildx_step in (
        (
            "Verify primary CSI probe remote BuildKit entitlement boundary",
            "buildkit-primary",
            "buildx-primary",
        ),
        (
            "Verify independent CSI probe verification remote BuildKit entitlement boundary",
            "buildkit-verification",
            "buildx-verification",
        ),
    ):
        verify_step = workflow_step_named(build, title, context)
        require(
            verify_step,
            "        env:\n"
            f"          BUILDKIT_CONTAINER: ${{{{ steps.{buildkit_step}.outputs.container }}}}\n"
            f"          BUILDX_BUILDER: ${{{{ steps.{buildx_step}.outputs.name }}}}\n"
            "        run:",
            f"{title} trusted environment binding",
        )
        verify_script = workflow_run_script(verify_step, title)
        require(verify_script, '--container "${BUILDKIT_CONTAINER}"', title)
        require(verify_script, '--builder "${BUILDX_BUILDER}"', title)
        reject(verify_script, "${{", f"{title} shell script")

    for fragment in (
        "outputs: type=image,name=${{ steps.image.outputs.repository }},push-by-digest=true,name-canonical=true,push=true,rewrite-timestamp=true,oci-mediatypes=true,compatibility-version=30",
        "platforms: linux/amd64",
        "pull: true",
        "no-cache: true",
        "provenance: false",
        "sbom: false",
        "SOURCE_DATE_EPOCH=${{ steps.source.outputs.source-date-epoch }}",
    ):
        require_count(build, fragment, 2, "CSI probe reproducible digest-only builds")
    for fragment in (
        "PRIMARY_DIGEST: ${{ steps.build-primary.outputs.digest }}",
        "VERIFICATION_DIGEST: ${{ steps.build-verification.outputs.digest }}",
        'if [[ "${VERIFICATION_DIGEST}" != "${PRIMARY_DIGEST}" ]]; then',
    ):
        require(build, fragment, "CSI probe exact digest reproducibility gate")

    if re.search(r"(?m)^\s{10}tags:\s*", workflow):
        fail("CSI probe release workflow contains forbidden mutable image tag publication.")
    for forbidden in (":latest", "docker tag ", "docker push ", "imagetools create --tag"):
        reject(workflow, forbidden, "CSI probe digest-only release workflow")

    scan = workflow_step_named(
        build,
        "Scan exact CSI probe digest for HIGH and CRITICAL vulnerabilities",
        context,
    )
    for fragment in (
        "continue-on-error: true",
        "--scanners vuln",
        "--severity HIGH,CRITICAL",
        "--exit-code 1",
        "--format json",
        '"${CSI_PROBE_IMAGE}@${CSI_PROBE_DIGEST}"',
    ):
        require(scan, fragment, "CSI probe exact-digest vulnerability scan")
    sbom = workflow_step_named(
        build,
        "Generate CycloneDX SBOM for exact CSI probe digest",
        context,
    )
    for fragment in (
        "--format cyclonedx",
        "artifacts/csi-probe-release/sbom.cdx.json",
        '"${CSI_PROBE_IMAGE}@${CSI_PROBE_DIGEST}"',
        '"platform": "linux/amd64"',
        "artifacts/csi-probe-release/vulnerability-report.json",
    ):
        require(sbom, fragment, "CSI probe exact-digest SBOM evidence")
    upload = workflow_step_named(build, "Upload immutable CSI probe scan and SBOM evidence", context)
    for fragment in (
        "id: upload",
        "if: always()",
        UPLOAD_ARTIFACT_ACTION,
        "if-no-files-found: error",
        "include-hidden-files: false",
    ):
        require(upload, fragment, "CSI probe candidate evidence upload")
    enforce = workflow_step_named(
        build,
        "Enforce CSI probe vulnerability scan result after evidence upload",
        context,
    )
    for fragment in (
        "if: always()",
        "SCAN_OUTCOME: ${{ steps.vulnerability-scan.outcome }}",
        "UPLOAD_OUTCOME: ${{ steps.upload.outcome }}",
        'if [[ "${UPLOAD_OUTCOME}" != "success" ]]; then',
        'if [[ "${SCAN_OUTCOME}" != "success" ]]; then',
    ):
        require(enforce, fragment, "CSI probe fail-closed scan enforcement")
    require_before(build, "Install hash-pinned safely extracted Trivy", "Scan exact CSI probe digest", context)
    require_before(build, "Scan exact CSI probe digest", "Upload immutable CSI probe scan", context)
    require_before(build, "Upload immutable CSI probe scan", "Enforce CSI probe vulnerability", context)

    require(attest, "needs: build_scan", "CSI probe attestation job dependency")
    require_job_permissions(
        attest,
        {
            "contents": "read",
            "packages": "write",
            "id-token": "write",
            "attestations": "write",
        },
        "CSI probe attestation job",
    )
    for fragment in (
        "CSI_PROBE_DIGEST: ${{ needs.build_scan.outputs.digest }}",
        "SOURCE_COMMIT: ${{ needs.build_scan.outputs.source_commit }}",
        "SOURCE_REF: ${{ needs.build_scan.outputs.source_ref }}",
    ):
        require(attest, fragment, "CSI probe attestation job")
    download = workflow_step_named(
        attest,
        "Download CSI probe candidate evidence by immutable artifact ID",
        context,
    )
    for fragment in (
        DOWNLOAD_ARTIFACT_ACTION,
        "artifact-ids: ${{ needs.build_scan.outputs.evidence_artifact_id }}",
        "path: artifacts/csi-probe-attested",
        "digest-mismatch: error",
    ):
        require(download, fragment, "CSI probe immutable candidate download")
    require_count(attest, ATTEST_ACTION, 2, "CSI probe exact-subject attestations")
    require_count(attest, "subject-name: ${{ env.CSI_PROBE_IMAGE }}", 2, "CSI probe exact-subject attestations")
    require_count(attest, "subject-digest: ${{ env.CSI_PROBE_DIGEST }}", 2, "CSI probe exact-subject attestations")
    require_count(attest, "push-to-registry: true", 2, "CSI probe registry attestations")
    require(attest, "sbom-path: ${{ github.workspace }}/artifacts/csi-probe-attested/sbom.cdx.json", "CSI probe SBOM attestation")
    for fragment in (
        "--bundle-from-oci",
        'verify provenance "https://slsa.dev/provenance/v1" "${PROVENANCE_BUNDLE}"',
        'verify sbom "https://cyclonedx.org/bom" "${SBOM_BUNDLE}"',
        '--signer-workflow "${signer_workflow}"',
        '--source-ref "${SOURCE_REF}"',
        '--source-digest "${SOURCE_COMMIT}"',
        "--deny-self-hosted-runners",
    ):
        require(attest, fragment, "CSI probe current and registry attestation verification")

    inventory_step = workflow_step_named(
        attest,
        "Create and validate protected CSI probe digest inventory",
        context,
    )
    for fragment in (
        "python3 tools/ci/csi_probe_release_inventory.py create",
        '--image-repository "${CSI_PROBE_IMAGE}"',
        '--image-digest "${CSI_PROBE_DIGEST}"',
        '--source-commit "${SOURCE_COMMIT}"',
        '--source-ref "${SOURCE_REF}"',
        "python3 tools/ci/csi_probe_release_inventory.py validate",
        '--expected-image-reference "${CSI_PROBE_IMAGE}@${CSI_PROBE_DIGEST}"',
        '--expected-source-commit "${SOURCE_COMMIT}"',
        '--expected-source-ref "${SOURCE_REF}"',
    ):
        require(inventory_step, fragment, "CSI probe protected release inventory binding")
    require_before(attest, "Revalidate downloaded CSI probe subject", "Attest exact CSI probe build provenance", context)
    require_before(attest, "Verify current and registry-published CSI probe attestations", "Create and validate protected CSI probe digest inventory", context)
    require_before(attest, "Create and validate protected CSI probe digest inventory", "Upload attested CSI probe digest inventory", context)

    dockerfile = sources["csi_probe_dockerfile"]
    require(dockerfile, "ARG SOURCE_DATE_EPOCH", "CSI probe reproducible image Dockerfile")

    inventory = sources["csi_probe_release_inventory"]
    for fragment in (
        'SCHEMA = "coding-agent-csi-probe-release-inventory/v1"',
        'SIGNER_WORKFLOW = ".github/workflows/release-csi-probe-image.yml"',
        'PROVENANCE_PREDICATE = "https://slsa.dev/provenance/v1"',
        'SBOM_PREDICATE = "https://cyclonedx.org/bom"',
        'if path != path.resolve(strict=False):',
        'flags |= os.O_NOFOLLOW',
        'opened = os.fstat(descriptor)',
        'flags = os.O_WRONLY | os.O_CREAT | os.O_EXCL',
        'validate.add_argument("--expected-image-reference", required=True)',
        'validate.add_argument("--expected-source-commit", required=True)',
        'validate.add_argument("--expected-source-ref", required=True)',
    ):
        require(inventory, fragment, "CSI probe release inventory tool")
    inventory_test = sources["csi_probe_release_inventory_test"]
    for fragment in (
        "test_create_and_validate_round_trip_binds_exact_digest_and_evidence",
        "test_digest_source_and_attestation_metadata_drift_fail_closed",
        "test_evidence_hashing_rejects_relative_symlink_and_hardlink_paths",
    ):
        require(inventory_test, fragment, "CSI probe release inventory tests")


def validate_azure_key_vault_release_documentation(sources: dict[str, str]) -> None:
    requirements = (
        (
            "azure_overlay_readme",
            "Azure Key Vault overlay release documentation",
            (
                "## Two distinct validation boundaries",
                "validate_azure_key_vault_overlay.py",
                "validate_azure_key_vault_release_manifest.py",
                "coding-agent-azure-key-vault-release-expectations/v1",
                "coding-agent-azure-key-vault-release-toolchain/v1",
                "--expected-expectations-sha256",
                "--expected-toolchain-manifest-sha256",
                "protected launcher or pinned",
                "--expected-source-commit",
                "--expected-change-id",
                "This validator covers the Azure signer release boundary only.",
            ),
        ),
        (
            "target_acceptance_deployment_document",
            "Azure Key Vault production deployment documentation",
            (
                "### 环境绑定 Azure release manifest Gate（增量复核日期：2026-08-27）",
                "coding-agent-azure-key-vault-release-expectations/v1",
                "coding-agent-azure-key-vault-release-toolchain/v1",
                "Azure release verifier toolchain 绑定",
                "固定 verifier image",
                "validate_azure_key_vault_overlay.py",
                "validate_azure_key_vault_release_manifest.py",
                "不替代 application/sandbox image digest、deployment route、TLS Secret、SQL、NetworkPolicy、storage class",
            ),
        ),
        (
            "target_acceptance_operations_document",
            "Azure Key Vault operations documentation",
            (
                "#### 12.13.2 环境绑定 release manifest 批准",
                "不得把 manifest Gate 的 placeholder",
                "coding-agent-azure-key-vault-release-toolchain/v1",
                "source commit 与 change ID 也必须从受保护 release context 注入",
                "受保护 launcher 或固定 verifier image",
                "validate_azure_key_vault_release_manifest.py",
                "失败后禁止原地编辑已批准 JSON",
                "不得用 Azure validator green 代替整套 production acceptance",
            ),
        ),
        (
            "target_acceptance_reference_document",
            "Azure Key Vault reference review",
            (
                "### 2.117 环境绑定 Azure release expectation 与外部批准绑定",
                "### 2.118 Azure release verifier toolchain provenance 绑定",
                "外部批准根",
                "环境 exact binding",
                "执行字节绑定",
                "外部信任根边界",
                "文件 custody",
                "test_azure_key_vault_release_manifest.py",
                "不能据此宣称整体 Agent 已正式 production accepted",
            ),
        ),
    )
    for source_name, context, fragments in requirements:
        source = sources[source_name]
        for fragment in fragments:
            require(source, fragment, context)


def validate_target_acceptance_lifecycle_documentation(sources: dict[str, str]) -> None:
    operations = sources["target_acceptance_operations_document"]
    operations_context = "target acceptance operations documentation"
    for fragment in (
        "`run-id` 每次唯一且不得复用",
        "`receipt` 不含 token",
        "bootstrap/cleanup privileged kubeconfig 与 acceptance kubeconfig 必须分离",
        "python tools/ci/manage_kubernetes_target_acceptance_identity.py bootstrap",
        '--kubectl-sha256 "$PINNED_KUBECTL_SHA256"',
        '--bootstrap-kubeconfig "$PINNED_BOOTSTRAP_KUBECONFIG"',
        '--bootstrap-kubeconfig-sha256 "$PINNED_BOOTSTRAP_KUBECONFIG_SHA256"',
        '--run-id "$UNIQUE_ACCEPTANCE_RUN_ID"',
        '--receipt "$ACCEPTANCE_IDENTITY_RECEIPT"',
        '--acceptance-kubeconfig "$SHORT_LIVED_ACCEPTANCE_KUBECONFIG"',
        '--rbac-manifest-sha256 "$PINNED_TARGET_ACCEPTANCE_RBAC_SHA256"',
        '--token-audience "$PINNED_ACCEPTANCE_AUDIENCE"',
        "python tools/ci/manage_kubernetes_target_acceptance_identity.py cleanup",
        "删除本地 acceptance kubeconfig 不是 token revoke",
        "ServiceAccount 删除不是即时单 token revoke",
        "不执行 promotion、rollback 或业务资源 mutation",
        "SIGKILL 后 cleanup 的最终保证依赖",
        "ServiceAccount/RBAC 的最终 cleanup 仍依赖外部 release orchestrator",
        "python tools/ci/reap_kubernetes_target_acceptance_runtimes.py",
        '--runtime-parent "$ACCEPTANCE_EVIDENCE_PARENT"',
        "--minimum-age-seconds 7200",
        "--maximum-elapsed-seconds 30",
        "coding-agent-target-acceptance-runtime-owner/v1",
        "owner.json",
        "PID start ticks",
        "Linux boot ID",
        "exclusive `flock`",
        "retained candidate 会原样保留并使 CLI 非零退出",
        "runtime-owner-clock-invalid",
        "最多扫描 parent 4096 项",
        "接受 256 个候选",
        "reap 16 个 runtime",
        "删除 1 GiB",
        "每个 cache 最多 4096 项、128 MiB、深度 16",
        "deadline 只在 filesystem syscall 之间检查",
        "owner marker 最后删除",
        "same-UID hostile process 不在当前保证内",
        "发布 Gate 会读取目标 Namespace 的全部 NetworkPolicy live spec",
        "拒绝任何额外 additive policy",
        "API、Worker 与 migration 的 SQL egress 必须各有一个相同的 canonical bounded CIDR",
        "coding-agent-kubernetes-target-acceptance/v10",
        "coding-agent-workspace-rwop",
        "WaitForFirstConsumer",
        "reclaimPolicy=Retain",
        "allowVolumeExpansion=true",
        "--expected-workspace-csi-provisioner",
        "--expected-workspace-storage-class-uid",
        "不得先读取 live UID",
        "不证明真实 CSI enforcement 或 failover",
        "calculate_kubernetes_target_network_policy_digest.py",
        "`v1/List` JSON",
        '--expected-network-policy-specs-sha256 "$REVIEWED_NETWORK_POLICY_SPECS_SHA256"',
        "受保护的 release-rendered expectation",
        "不得从 live cluster 反算",
        "`requiredPresent`/`observedCount`/`specsSha256`",
        "不包含完整 live spec 或 SQL CIDR",
        "不是签名、认证或 provenance",
        "SQL CIDR 同时改成另一个 bounded 值",
        "真实 proxy/CNI/Ingress/provider TLS 端到端验收尚未执行",
        "真实 SIGKILL、断电、reboot、共享 volume、跨版本演练",
        "禁止无边界递归盲删",
    ):
        require(operations, fragment, operations_context)
    require_count(
        operations,
        "独立 `finally`/post-job",
        2,
        operations_context,
    )
    require_before(
        operations,
        "python tools/ci/manage_kubernetes_target_acceptance_identity.py bootstrap",
        "python tools/ci/run_kubernetes_target_acceptance.py",
        operations_context,
    )
    require_before(
        operations,
        "python tools/ci/validate_kubernetes_target_acceptance.py",
        "python tools/ci/manage_kubernetes_target_acceptance_identity.py cleanup",
        operations_context,
    )
    require_before(
        operations,
        "owner marker 最后删除",
        "marker 被删除后到 root `rmdir`",
        operations_context,
    )
    for forbidden in (
        "删除本地 acceptance kubeconfig 即完成 token revoke",
        "Gate 后撤销",
        "安全 stale-runtime reaper 尚未实现",
        "安全 stale-runtime reaper仍是外部运维边界",
    ):
        reject(operations, forbidden, operations_context)

    deployment = sources["target_acceptance_deployment_document"]
    deployment_context = "target acceptance deployment documentation"
    for fragment in (
        "run_bounded_process.py",
        "限定为 180 秒",
        "超时返回 124",
        "不能无限占用 CI runner",
        "manage_kubernetes_target_acceptance_identity.py bootstrap",
        "独立 finally/post-job cleanup",
        "删除本地 kubeconfig不是 token revoke",
        "ServiceAccount/RBAC 的最终 cleanup 仍依赖独立 release orchestrator",
        "coding-agent-target-acceptance-runtime-owner/v1",
        "runtime 顶层 exact 四项",
        "PID start ticks",
        "Linux boot ID",
        "exclusive `flock`",
        "reap_kubernetes_target_acceptance_runtimes.py",
        "retained candidate 会保留并使 CLI 非零退出",
        "runtime-owner-clock-invalid",
        "owner marker 最后删除",
        "same-UID hostile process 不在保证内",
        "逐对象读取并严格比较 live NetworkPolicy spec",
        "任何额外 additive policy",
        "API、Worker 与 migration 的 SQL CIDR 必须相同",
        "coding-agent-kubernetes-target-acceptance/v10",
        "coding-agent-workspace-rwop",
        "WaitForFirstConsumer",
        "reclaimPolicy=Retain",
        "allowVolumeExpansion=true",
        "--expected-workspace-csi-provisioner",
        "--expected-workspace-storage-class-uid",
        "不得先读取 live UID",
        "不证明真实 CSI enforcement 或 failover",
        "calculate_kubernetes_target_network_policy_digest.py",
        "`v1/List` release-rendered JSON",
        "--expected-network-policy-specs-sha256 <protected-release-digest>",
        "独立发布期 NetworkPolicy digest expectation",
        "禁止从 live cluster 反算",
        "`requiredPresent`、`observedCount` 与 `specsSha256`",
        "不包含完整 live spec 或 SQL CIDR",
        "不是签名、认证或 provenance",
        "三个 SQL CIDR 同时改成另一个 bounded 值",
        "真实 proxy/CNI/Ingress/provider TLS 端到端",
        "真实 SIGKILL、断电、reboot、共享 volume、跨版本演练",
    ):
        require(deployment, fragment, deployment_context)
    reject(deployment, "Gate 后撤销", deployment_context)
    reject(deployment, "安全 stale-runtime reaper 尚未实现", deployment_context)

    readme = sources["target_acceptance_readme_document"]
    readme_context = "target acceptance README documentation"
    for fragment in (
        "manage_kubernetes_target_acceptance_identity.py bootstrap",
        "独立 `finally`/post-job",
        "删除本地 kubeconfig 不是 token revoke",
        "ServiceAccount/RBAC cleanup 的最终保证仍依赖",
        "coding-agent-target-acceptance-runtime-owner/v1",
        "private runtime 顶层 exact 四项",
        "PID start ticks",
        "Linux boot ID",
        "exclusive `flock`",
        "reap_kubernetes_target_acceptance_runtimes.py",
        "retained candidate 非零退出",
        "runtime-owner-clock-invalid",
        "`owner.json` 最后删除",
        "same-UID hostile process 不在当前保证内",
        "读取 Namespace 内全部六个 NetworkPolicy live object",
        "拒绝任何额外 additive policy",
        "coding-agent-kubernetes-target-acceptance/v10",
        "coding-agent-workspace-rwop",
        "WaitForFirstConsumer",
        "reclaimPolicy=Retain",
        "allowVolumeExpansion=true",
        "--expected-workspace-csi-provisioner",
        "--expected-workspace-storage-class-uid",
        "不得先读取 live UID",
        "不证明真实 CSI enforcement 或 failover",
        "calculate_kubernetes_target_network_policy_digest.py",
        "strict Kubernetes `v1/List` JSON",
        "--expected-network-policy-specs-sha256",
        "禁止从 live cluster 反算",
        "`requiredPresent`/`observedCount`/`specsSha256`",
        "不包含完整 live spec 或 SQL CIDR",
        "不是签名、认证或 provenance",
        "SQL CIDR 即使同时改成另一个 bounded 值",
        "真实 CNI、代理、Ingress 与 provider TLS 端到端验收尚未执行",
        "真实 SIGKILL、断电、reboot、共享 volume、跨版本运维仍须验收",
    ):
        require(readme, fragment, readme_context)

    reference = sources["target_acceptance_reference_document"]
    reference_context = "target acceptance reference review"
    for fragment in (
        "manage_kubernetes_target_acceptance_identity.py",
        "UID precondition",
        "Argo Workflows exit handler",
        "ServiceAccount 删除是 eventual invalidation",
        "ServiceAccount/RBAC 的最终 cleanup 仍依赖",
        "coding-agent-target-acceptance-runtime-owner/v1",
        "PID start ticks",
        "Linux boot ID",
        "exclusive `flock`",
        "reap_kubernetes_target_acceptance_runtimes.py",
        "runtime-owner-clock-invalid",
        "owner marker 最后删除",
        "same-UID hostile process 不在当前保证内",
        "逐对象读取并规范化比较 live NetworkPolicy spec",
        "拒绝额外 additive policy",
        "coding-agent-kubernetes-target-acceptance/v10",
        "coding-agent-workspace-rwop",
        "WaitForFirstConsumer",
        "reclaimPolicy=Retain",
        "allowVolumeExpansion=true",
        "--expected-workspace-csi-provisioner",
        "--expected-workspace-storage-class-uid",
        "不得先读取 live UID",
        "不证明真实 CSI enforcement 或 failover",
        "calculate_kubernetes_target_network_policy_digest.py",
        "strict UTF-8 Kubernetes `v1/List` JSON",
        "--expected-network-policy-specs-sha256",
        "禁止从 live cluster 反算",
        "独立发布期 NetworkPolicy digest expectation",
        "`requiredPresent`/`observedCount`/`specsSha256`",
        "不携带完整 spec 或 SQL CIDR",
        "不是签名、认证或 provenance",
        "三个 SQL CIDR 同时改成另一个 bounded 值",
        "真实 proxy/CNI/Ingress/provider TLS 端到端验收尚未执行",
        "真实 SIGKILL、断电、reboot、共享 volume、跨版本运维尚未验收",
    ):
        require(reference, fragment, reference_context)

    comparison = sources["target_acceptance_comparison_document"]
    comparison_context = "target acceptance GitHub comparison"
    for fragment in (
        "Argo Workflows exit handlers",
        "独立 finally/post-job",
        "删除本地 kubeconfig不是 token revoke",
        "ServiceAccount/RBAC 的最终 cleanup 仍依赖外部 release orchestrator",
        "coding-agent-target-acceptance-runtime-owner/v1",
        "PID start ticks",
        "Linux boot ID",
        "exclusive `flock`",
        "reap_kubernetes_target_acceptance_runtimes.py",
        "owner marker 最后删除",
        "same-UID hostile process 不在当前保证内",
        "读取目标 Namespace 的全部六个 live NetworkPolicy",
        "拒绝额外 additive policy",
        "coding-agent-kubernetes-target-acceptance/v10",
        "coding-agent-workspace-rwop",
        "WaitForFirstConsumer",
        "reclaimPolicy=Retain",
        "allowVolumeExpansion=true",
        "--expected-workspace-csi-provisioner",
        "--expected-workspace-storage-class-uid",
        "不得先读取 live UID",
        "不证明真实 CSI enforcement 或 failover",
        "absolute strict Kubernetes `v1/List` JSON",
        "--expected-network-policy-specs-sha256",
        "独立发布期 NetworkPolicy digest expectation",
        "不能从本次 kubeconfig、`config view` 或 live target 反算",
        "`requiredPresent`/`observedCount`/`specsSha256`",
        "不暴露完整 spec 或 SQL CIDR",
        "不是签名、认证或 provenance",
        "三个 SQL CIDR 即使同时改成另一个 bounded 值",
        "真实 proxy/CNI/Ingress/provider TLS 端到端验收尚未执行",
        "sigstore/policy-controller",
        "fluxcd/source-controller",
        "kyverno/kyverno",
        "真实 SIGKILL、断电、reboot、共享 volume、跨版本演练",
    ):
        require(comparison, fragment, comparison_context)

def validate_kubernetes_schema_bundle(root: Path, verifier_path: Path) -> dict[str, object]:
    module_name = "_coding_agent_kubernetes_schema_bundle_verifier"
    spec = importlib.util.spec_from_file_location(module_name, verifier_path)
    if spec is None or spec.loader is None:
        fail("Kubernetes schema bundle verifier could not be loaded.")
    module = importlib.util.module_from_spec(spec)
    try:
        spec.loader.exec_module(module)
        evidence = module.validate_bundle(root)
    except Exception as error:
        fail(f"Kubernetes schema bundle verification failed: {error}")
    if not isinstance(evidence, dict):
        fail("Kubernetes schema bundle verifier returned an invalid evidence object.")
    if evidence.get("manifestSha256") != KUBERNETES_SCHEMA_BUNDLE_MANIFEST_SHA256:
        fail("Kubernetes schema bundle evidence does not bind the reviewed manifest SHA-256.")
    if evidence.get("sourceCommit") != KUBERNETES_SCHEMA_COMMIT:
        fail("Kubernetes schema bundle evidence does not bind the reviewed upstream commit.")
    if evidence.get("kubernetesVersion") != KUBERNETES_VERSION:
        fail("Kubernetes schema bundle evidence does not bind the reviewed Kubernetes version.")
    return evidence


def validate_azure_key_vault_overlay_source(root: Path, validator_path: Path) -> None:
    module_name = "_coding_agent_azure_key_vault_overlay_validator"
    spec = importlib.util.spec_from_file_location(module_name, validator_path)
    if spec is None or spec.loader is None:
        fail("Azure Key Vault overlay validator could not be loaded.")
    module = importlib.util.module_from_spec(spec)
    try:
        spec.loader.exec_module(module)
        tenant, client, data = module.validate_source(root)
    except Exception as error:
        fail(f"Azure Key Vault overlay source verification failed: {error}")
    if not isinstance(tenant, str) or not isinstance(client, str) or not isinstance(data, dict):
        fail("Azure Key Vault overlay source validator returned an invalid contract result.")


def validate_bounded_native_process_contract(runner: str, capture: str) -> None:
    """Bind the native admission adapter to the real bounded transport boundary.

    Source guards supplement (not replace) real subprocess and mutation tests.
    Preserve the owned-child/pipe close guarantee, not process-tree containment.
    """
    for fragment in (
        "MAX_TIMEOUT_SECONDS = 3600.0",
        "MAX_OUTPUT_BYTES = 4 * 1024 * 1024",
        "CAPTURE_FAILURE_EXIT_CODE = 125",
        "TIMEOUT_EXIT_CODE = 124",
        "NOT_FOUND_EXIT_CODE = 127",
        "UNSAFE_EXECUTABLE_EXIT_CODE = 126",
        "from .bounded_verifier_process import BoundedProcessError, FailureReason, run_bounded",
        "from bounded_verifier_process import BoundedProcessError, FailureReason, run_bounded",
        "if not 0 < timeout_seconds <= MAX_TIMEOUT_SECONDS:",
        "resolved = shutil.which(command)",
        "executable = Path(resolved).resolve(strict=True)",
        'if executable.suffix.casefold() not in (".exe", ".com"):',
        "raise UnsafeNativeExecutableError",
        "completed = run_bounded(\n            command,\n            cwd=Path.cwd(),\n            env=dict(os.environ),\n            executable=resolve_native_executable(command[0]),\n            timeout=timeout_seconds,\n            maximum=MAX_OUTPUT_BYTES,\n        )",
        "except BoundedProcessError as exc:",
        "if exc.reason is FailureReason.TIMEOUT:",
        "return TIMEOUT_EXIT_CODE",
        "return CAPTURE_FAILURE_EXIT_CODE",
        "return UNSAFE_EXECUTABLE_EXIT_CODE",
        "return NOT_FOUND_EXIT_CODE",
        "write_captured(completed.stdout, completed.stderr)",
        "return completed.returncode if completed.returncode >= 0 else 128 + abs(completed.returncode)",
    ):
        require(runner, fragment, "bounded native process adapter")
    for fragment in (
        "CLEANUP_TIMEOUT_SECONDS = 5.0",
        "self.buffers = {1: bytearray(), 2: bytearray()}",
        "self.open_pipes = {1, 2}",
        "self.failed = True\n        self.reason = reason\n        for buffer in self.buffers.values():\n            buffer.clear()",
        "if self.failed:\n            return",
        "if len(data) > self.maximum - len(self.buffers[fd]):\n            self.reject(FailureReason.OUTPUT_LIMIT)\n            return\n        self.buffers[fd].extend(data)",
        "if self.exited.done() and not self.open_pipes and not self.done.done():",
        "deadline = loop.time() + timeout",
        "await asyncio.wait_for(loop.subprocess_exec(",
        "lambda: capture, *command, cwd=cwd, env=env,",
        "stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, stderr=subprocess.PIPE,",
        "close_fds=True, creationflags=flags, shell=False, executable=executable), timeout)",
        "await asyncio.wait_for(asyncio.shield(capture.done), max(0, deadline - loop.time()))",
        "if capture.failed or capture.transport.get_returncode() is None:\n            raise BoundedProcessError(capture.reason) from None",
        "bytes(capture.buffers[1]), bytes(capture.buffers[2])",
        "completed = subprocess.CompletedProcess(",
        "if loop.time() >= deadline:\n            raise BoundedProcessError(FailureReason.TIMEOUT) from None\n        return completed",
        "raise BoundedProcessError(FailureReason.TIMEOUT) from None",
        "cleanup_deadline = loop.time() + CLEANUP_TIMEOUT_SECONDS\n            try:\n                try:\n                    transport.close()\n                finally:\n                    await asyncio.wait_for(asyncio.shield(capture.exited),\n                                           max(0, cleanup_deadline - loop.time()))",
        "if loop.time() >= cleanup_deadline:\n                    raise BoundedProcessError(FailureReason.CLEANUP) from None",
        "raise BoundedProcessError(FailureReason.CLEANUP) from None",
        "asyncio.ProactorEventLoop if os.name == \"nt\" else asyncio.new_event_loop",
        "return runner.run(_run(command, cwd=cwd, env=env, timeout=timeout, maximum=maximum, executable=executable))",
        "except BoundedProcessError:\n        raise",
    ):
        require(capture, fragment, "bounded native process capture")
    for source in (runner, capture):
        if "communicate(" in source or "subprocess.Popen(" in source:
            raise ValueError("bounded native process must not bypass bounded transport capture")


def validate(root: Path) -> None:
    deployment_root = root / "deploy/kubernetes"
    paths = {
        "namespace": deployment_root / "namespace.yaml",
        "serviceaccounts": deployment_root / "serviceaccounts.yaml",
        "priority_classes": deployment_root / "priority-classes.yaml",
        "configmap": deployment_root / "configmap.yaml",
        "dockerfile": root / "Dockerfile",
        "operator_tls_materializer": root / OPERATOR_TLS_MATERIALIZER,
        "operator_tls_materializer_test": root / OPERATOR_TLS_MATERIALIZER_TEST,
        "secret_example": deployment_root / "secret.example.yaml",
        "api": deployment_root / "api-deployment.yaml",
        "api_hpa": deployment_root / "horizontal-pod-autoscaler.yaml",
        "worker": deployment_root / "worker-deployment.yaml",
        "persistent_volume_claims": deployment_root / "persistent-volume-claims.yaml",
        "cleanup_rollback_preflight": deployment_root / "operations/developer-session-cleanup-rollback-preflight-job.yaml",
        "migration": deployment_root / "sql-migration-job.yaml",
        "submission_operation": deployment_root / "operations/submission-admission-control-job.yaml",
        "network": deployment_root / "network-policies.yaml",
        "services": deployment_root / "services.yaml",
        "kustomization": deployment_root / "kustomization.yaml",
        "gate": root / KUBERNETES_GATE,
        "windows_gate": root / KUBERNETES_WINDOWS_GATE,
        "azure_overlay_kustomization": root / "deploy/kubernetes-overlays/azure-key-vault/kustomization.yaml",
        "azure_overlay_configmap": root / "deploy/kubernetes-overlays/azure-key-vault/configmap.patch.yaml",
        "azure_overlay_serviceaccount": root / "deploy/kubernetes-overlays/azure-key-vault/serviceaccount.patch.yaml",
        "azure_overlay_worker": root / "deploy/kubernetes-overlays/azure-key-vault/worker-deployment.patch.yaml",
        "azure_overlay_readme": root / "deploy/kubernetes-overlays/azure-key-vault/README.md",
        "azure_overlay_validator": root / AZURE_KEY_VAULT_OVERLAY_VALIDATOR,
        "azure_overlay_validator_test": root / AZURE_KEY_VAULT_OVERLAY_VALIDATOR_TEST,
        "azure_release_manifest_validator": root / AZURE_KEY_VAULT_RELEASE_MANIFEST_VALIDATOR,
        "azure_release_manifest_validator_test": (
            root / AZURE_KEY_VAULT_RELEASE_MANIFEST_VALIDATOR_TEST
        ),
        "schema_bundle_verifier": root / KUBERNETES_SCHEMA_BUNDLE_VERIFIER,
        "artifact_contract": root / KUBERNETES_ARTIFACT_CONTRACT,
        "artifact_contract_test": root / KUBERNETES_ARTIFACT_CONTRACT_TEST,
        "cluster_artifact_contract": root / KUBERNETES_CLUSTER_ARTIFACT_CONTRACT,
        "cluster_artifact_contract_test": root / KUBERNETES_CLUSTER_ARTIFACT_CONTRACT_TEST,
        "bounded_process_runner": root / BOUNDED_PROCESS_RUNNER,
        "bounded_process_capture": root / BOUNDED_PROCESS_CAPTURE,
        "cluster_gate": root / KUBERNETES_CLUSTER_GATE,
        "target_acceptance_runner": root / KUBERNETES_TARGET_ACCEPTANCE_RUNNER,
        "target_acceptance_reaper": root / KUBERNETES_TARGET_ACCEPTANCE_REAPER,
        "target_acceptance_reaper_test": root / KUBERNETES_TARGET_ACCEPTANCE_REAPER_TEST,
        "target_acceptance_validator": root / KUBERNETES_TARGET_ACCEPTANCE_VALIDATOR,
        "target_acceptance_test": root / KUBERNETES_TARGET_ACCEPTANCE_TEST,
        "target_acceptance_identity_manager": root / KUBERNETES_TARGET_ACCEPTANCE_IDENTITY_MANAGER,
        "target_acceptance_identity_test": root / KUBERNETES_TARGET_ACCEPTANCE_IDENTITY_TEST,
        "target_acceptance_rbac": root / KUBERNETES_TARGET_ACCEPTANCE_RBAC,
        "workspace_csi_lifecycle_runner": root / KUBERNETES_WORKSPACE_CSI_LIFECYCLE_RUNNER,
        "workspace_csi_lifecycle_validator": root / KUBERNETES_WORKSPACE_CSI_LIFECYCLE_VALIDATOR,
        "workspace_csi_lifecycle_test": root / KUBERNETES_WORKSPACE_CSI_LIFECYCLE_TEST,
        "workspace_csi_lifecycle_contract_test": root / KUBERNETES_WORKSPACE_CSI_LIFECYCLE_CONTRACT_TEST,
        "workspace_csi_lifecycle_rbac": root / KUBERNETES_WORKSPACE_CSI_LIFECYCLE_RBAC,
        "csi_probe_dockerfile": root / CSI_PROBE_DOCKERFILE,
        "csi_probe_project": root / CSI_PROBE_PROJECT,
        "csi_probe_command": root / CSI_PROBE_COMMAND,
        "csi_probe_test": root / CSI_PROBE_TEST,
        "csi_probe_release_workflow": root / CSI_PROBE_RELEASE_WORKFLOW,
        "remote_buildkit_helper": root / REMOTE_BUILDKIT_HELPER,
        "csi_probe_release_inventory": root / CSI_PROBE_RELEASE_INVENTORY,
        "csi_probe_release_inventory_test": root / CSI_PROBE_RELEASE_INVENTORY_TEST,
        "target_config_digest_tool": root / KUBERNETES_TARGET_CONFIG_DIGEST_TOOL,
        "target_config_digest_test": root / KUBERNETES_TARGET_CONFIG_DIGEST_TEST,
        "network_policy_contract": root / KUBERNETES_NETWORK_POLICY_CONTRACT,
        "target_network_policy_digest_tool": root / KUBERNETES_TARGET_NETWORK_POLICY_DIGEST_TOOL,
        "target_network_policy_digest_test": root / KUBERNETES_TARGET_NETWORK_POLICY_DIGEST_TEST,
        "shell_lint": root / "tools/ci/lint_shell_scripts.sh",
        "production_workflow": root / ".github/workflows/production-ci.yml",
        "release_workflow": root / ".github/workflows/release-image.yml",
        "attributes": root / ".gitattributes",
        "target_acceptance_operations_document": root / TARGET_ACCEPTANCE_OPERATIONS_DOCUMENT,
        "target_acceptance_deployment_document": root / TARGET_ACCEPTANCE_DEPLOYMENT_DOCUMENT,
        "target_acceptance_reference_document": root / TARGET_ACCEPTANCE_REFERENCE_DOCUMENT,
        "target_acceptance_comparison_document": root / TARGET_ACCEPTANCE_COMPARISON_DOCUMENT,
        "target_acceptance_readme_document": root / TARGET_ACCEPTANCE_README_DOCUMENT,
    }
    replay_manifest_path = root / "deploy/replay-contract-manifests/coding-agent-worker-v1.json"
    missing = [str(path.relative_to(root)) for path in paths.values() if not path.is_file()]
    if not replay_manifest_path.is_file():
        missing.append(str(replay_manifest_path.relative_to(root)))
    if missing:
        fail(f"Required Kubernetes production contract files are missing: {missing}")

    replay_manifest_bytes = replay_manifest_path.read_bytes()
    byte_sources = {name: path.read_bytes() for name, path in paths.items()}
    for name, content in byte_sources.items():
        if b"\r" in content:
            fail(f"{name} must be LF-only and contain no carriage-return bytes.")
    sources = {name: content.decode("utf-8") for name, content in byte_sources.items()}
    validate_kubernetes_schema_bundle(root, paths["schema_bundle_verifier"])
    validate_priority_classes(sources["priority_classes"], sources["api"], sources["worker"])
    validate_azure_key_vault_overlay_source(root, paths["azure_overlay_validator"])

    namespace = sources["namespace"]
    for mode in ("enforce", "audit", "warn"):
        require(
            namespace,
            f"pod-security.kubernetes.io/{mode}: restricted",
            "Kubernetes Namespace",
        )
        require(
            namespace,
            f"pod-security.kubernetes.io/{mode}-version: {POD_SECURITY_VERSION}",
            "Kubernetes Namespace",
        )
    reject(namespace, "pod-security.kubernetes.io/enforce-version: latest", "Kubernetes Namespace")

    service_accounts = sources["serviceaccounts"]
    for name in ("coding-agent-api", "coding-agent-worker", "coding-agent-migration"):
        document = document_named(service_accounts, name, "ServiceAccount manifest")
        require_count(document, "automountServiceAccountToken: false", 1, f"ServiceAccount {name}")
    require_count(service_accounts, "kind: ServiceAccount", 3, "ServiceAccount manifest")
    reject(service_accounts, "name: coding-agent\n", "ServiceAccount manifest")

    validate_workload(
        sources["api"],
        "API Deployment",
        "coding-agent-api",
        "coding-agent-api-secrets",
        (
            "coding-agent-worker-secrets",
            "coding-agent-migration-secrets",
            DEVELOPER_RECEIPT_SIGNING_SECRET,
            DEVELOPER_RECEIPT_TRUST_SECRET,
        ),
    )
    validate_workload(
        sources["worker"],
        "Worker Deployment",
        "coding-agent-worker",
        "coding-agent-worker-secrets",
        ("coding-agent-api-secrets", "coding-agent-migration-secrets"),
    )
    validate_workspace_custody(
        sources["persistent_volume_claims"],
        sources["worker"],
        sources["cleanup_rollback_preflight"],
    )
    validate_api_autoscaling(
        sources["api"],
        sources["worker"],
        sources["api_hpa"],
        deployment_root,
    )
    validate_readiness_probe(sources["api"], "API Deployment")
    validate_readiness_probe(sources["worker"], "Worker Deployment")
    validate_workload(
        sources["migration"],
        "SQL migration Job",
        "coding-agent-migration",
        "coding-agent-migration-secrets",
        (
            "coding-agent-api-secrets",
            "coding-agent-worker-secrets",
            DEVELOPER_RECEIPT_SIGNING_SECRET,
            DEVELOPER_RECEIPT_TRUST_SECRET,
        ),
    )
    validate_deployment_route_workload(sources["api"], "API Deployment")
    validate_deployment_route_workload(sources["worker"], "Worker Deployment")
    validate_cleanup_rollback_preflight_pod_failure_policy(sources["cleanup_rollback_preflight"])
    validate_sql_migration_pod_failure_policy(sources["migration"])
    validate_submission_operation_pod_failure_policy(sources["submission_operation"])
    validate_sql_migration_legacy_owner_context(
        sources["migration"],
        sources["secret_example"],
    )
    validate_agent_api_credential_configuration(
        sources["configmap"],
        sources["api"],
        sources["worker"],
        sources["secret_example"],
    )
    validate_command_approval_operator_configuration(
        sources["configmap"],
        sources["api"],
        sources["worker"],
        sources["secret_example"],
    )
    validate_command_capability_configuration(sources["configmap"])
    validate_source_mutation_lock_configuration(sources["configmap"])
    validate_developer_receipt_authentication(
        sources["configmap"],
        sources["api"],
        sources["worker"],
        sources["secret_example"],
    )
    validate_docker_client_configuration(sources["configmap"], sources["dockerfile"])
    validate_docker_client_tls_workload(sources["worker"], sources["secret_example"])
    validate_otlp_client_tls_workloads(
        ((sources["api"], "API"), (sources["worker"], "Worker")),
        sources["configmap"],
        sources["secret_example"],
    )
    validate_operator_listener_kubernetes_contract(
        sources["configmap"],
        sources["api"],
        sources["services"],
        sources["secret_example"],
        sources["dockerfile"],
        sources["operator_tls_materializer"],
        sources["operator_tls_materializer_test"],
    )
    validate_submission_admission_configuration(
        sources["configmap"],
        (
            (sources["api"], "API Deployment"),
            (sources["worker"], "Worker Deployment"),
            (sources["migration"], "SQL migration Job"),
            (sources["submission_operation"], "submission admission control Job"),
        ),
    )
    validate_readiness_configuration(
        sources["configmap"],
        (
            (sources["api"], "API Deployment"),
            (sources["worker"], "Worker Deployment"),
            (sources["migration"], "SQL migration Job"),
            (sources["submission_operation"], "submission admission control Job"),
        ),
    )
    validate_http_transport_configuration(
        sources["configmap"],
        (
            (sources["api"], "API Deployment"),
            (sources["worker"], "Worker Deployment"),
            (sources["migration"], "SQL migration Job"),
            (sources["submission_operation"], "submission admission control Job"),
        ),
    )
    validate_forwarded_headers_ambient_configuration(
        sources["configmap"],
        (
            (sources["api"], "API Deployment"),
            (sources["worker"], "Worker Deployment"),
            (sources["migration"], "SQL migration Job"),
            (sources["submission_operation"], "submission admission control Job"),
        ),
    )
    validate_management_listener_configuration(
        sources["configmap"], sources["api"], sources["worker"]
    )
    validate_configmap_immutability(sources["configmap"])
    validate_observability_configuration(
        sources["configmap"],
        (
            (sources["api"], "API Deployment"),
            (sources["worker"], "Worker Deployment"),
            (sources["migration"], "SQL migration Job"),
            (sources["submission_operation"], "submission admission control Job"),
        ),
    )
    validate_worker_retry_configuration(
        sources["configmap"],
        (
            (sources["api"], "API Deployment"),
            (sources["worker"], "Worker Deployment"),
            (sources["migration"], "SQL migration Job"),
        ),
    )
    validate_durable_token_budget_configuration(
        sources["configmap"],
        (
            (sources["api"], "API Deployment"),
            (sources["worker"], "Worker Deployment"),
            (sources["migration"], "SQL migration Job"),
            (sources["submission_operation"], "submission admission control Job"),
        ),
    )
    validate_deployment_route_configuration(
        sources["configmap"],
        replay_manifest_bytes,
    )
    validate_deployment_route_example_secret(sources["secret_example"])
    require_count(sources["worker"], "strategy:\n    type: Recreate", 1, "Worker Deployment")
    require_count(
        sources["worker"],
        'coding-agent.openai.com/developer-session-cleanup-custody-schema: "2"',
        1,
        "Worker Deployment cleanup custody schema annotation",
    )
    reject(sources["worker"], "maxSurge", "Worker Deployment")
    if "preStop:" in sources["worker"]:
        fail(
            "Worker Deployment must not delay SIGTERM with a preStop hook; "
            "the durable claim loop must start draining as soon as Pod termination begins."
        )
    require_count(sources["api"], "readOnlyRootFilesystem: true", 3, "API Deployment")
    require_count(sources["worker"], "readOnlyRootFilesystem: true", 4, "Worker Deployment")
    require_count(sources["migration"], "readOnlyRootFilesystem: true", 2, "SQL migration Job")
    require_count(sources["migration"], 'drop: ["ALL"]', 2, "SQL migration Job")

    validate_network_policies(sources["network"])
    require(
        sources["services"],
        "operator supplies a separately hardened, mTLS-enabled Docker daemon",
        "Kubernetes Service manifest",
    )
    reject(sources["services"], "port: 2375", "Kubernetes Service manifest")

    kustomization = sources["kustomization"]
    for resource in (
        "namespace.yaml",
        "priority-classes.yaml",
        "serviceaccounts.yaml",
        "configmap.yaml",
        "persistent-volume-claims.yaml",
        "services.yaml",
        "api-deployment.yaml",
        "horizontal-pod-autoscaler.yaml",
        "worker-deployment.yaml",
        "pod-disruption-budgets.yaml",
        "network-policies.yaml",
    ):
        require_count(kustomization, f"  - {resource}", 1, "Kustomization")
    reject(kustomization, "  - secret.example.yaml", "Kustomization")
    reject(kustomization, "  - sql-migration-job.yaml", "Kustomization")

    for yaml_path in deployment_root.rglob("*.yaml"):
        yaml = yaml_path.read_text(encoding="utf-8")
        reject(yaml, "hostPath:", str(yaml_path.relative_to(root)))
        reject(yaml, "privileged: true", str(yaml_path.relative_to(root)))
        reject(yaml, "allowPrivilegeEscalation: true", str(yaml_path.relative_to(root)))
        reject(yaml, "procMount: Unmasked", str(yaml_path.relative_to(root)))

    gate = sources["gate"]
    constants = {
        "KUBERNETES_VERSION": KUBERNETES_VERSION,
        "KUBERNETES_SCHEMA_COMMIT": KUBERNETES_SCHEMA_COMMIT,
        "KUBERNETES_SCHEMA_BUNDLE_MANIFEST_SHA256": KUBERNETES_SCHEMA_BUNDLE_MANIFEST_SHA256,
        "KUSTOMIZE_VERSION": KUSTOMIZE_VERSION,
        "KUSTOMIZE_LINUX_AMD64_SHA256": KUSTOMIZE_LINUX_AMD64_SHA256,
        "KUBECONFORM_VERSION": KUBECONFORM_VERSION,
        "KUBECONFORM_TIMEOUT_SECONDS": KUBECONFORM_TIMEOUT_SECONDS,
        "KUBECONFORM_LINUX_AMD64_SHA256": KUBECONFORM_LINUX_AMD64_SHA256,
        "KUBE_LINTER_VERSION": KUBE_LINTER_VERSION,
        "KUBE_LINTER_LINUX_AMD64_SHA256": KUBE_LINTER_LINUX_AMD64_SHA256,
    }
    for name, value in constants.items():
        require(gate, f'readonly {name}="{value}"', "Kubernetes manifest gate")
    for fragment in (
        "validate_kubernetes_manifests.ps1",
        "MINGW*|MSYS*|CYGWIN*",
        "--proto '=https'",
        "--tlsv1.2",
        "sha256sum --check --status -",
        "CODING_AGENT_KUBERNETES_TOOL_CACHE",
        'if [[ -n "${CODING_AGENT_KUBERNETES_TOOL_CACHE:-}" ]]; then',
        "Using verified Kubernetes tool cache entry",
        "published Kubernetes tool cache entry failed SHA-256 verification",
        "--load-restrictor LoadRestrictionsRootOnly",
        "-exit-on-error",
        "-strict",
        "-kubernetes-version \"${KUBERNETES_VERSION}\"",
        "${KUBERNETES_SCHEMA_COMMIT}",
        "verify_kubernetes_schema_bundle.py",
        "kubernetes-schema-bundle.json",
        "kubernetes-json-schema/v1.36.0-standalone-strict/{{.ResourceKind}}{{.KindSuffix}}.json",
        "--do-not-auto-add-defaults",
        "--fail-if-no-objects-found",
        "default-service-account",
        "no-read-only-root-fs",
        "non-isolated-pod",
        "privilege-escalation-container",
        "run-as-non-root",
        "unsafe-proc-mount",
        "writable-host-mount",
        "validate_kubernetes_production_contract.py",
        "validate_azure_key_vault_overlay.py",
        "deploy/kubernetes-overlays/azure-key-vault",
        "rendered-azure-key-vault-overlay.yaml",
        '"${validation_input}" "${rendered_azure_key_vault_overlay}"',
        'sha256sum "${rendered_base}" "${rendered_azure_key_vault_overlay}" "${validation_input}"',
        "run_bounded_process.py",
        '--timeout-seconds "${KUBECONFORM_TIMEOUT_SECONDS}"',
        "kubernetes_artifact_contract.py",
        "artifact_prepare_arguments=(\n  prepare",
        "artifact_contract_prepared",
        'artifact_contract_passed="true"',
        "--reason gate-failed",
        "artifacts/kubernetes",
    ):
        require(gate, fragment, "Kubernetes manifest gate")
    reject(gate, "raw.githubusercontent.com/yannh/kubernetes-json-schema", "Kubernetes manifest gate")
    require(gate, "{{.KindSuffix}}", "Kubernetes manifest gate")

    windows_gate = sources["windows_gate"]
    windows_constants = {
        "KUBERNETES_VERSION": KUBERNETES_VERSION,
        "KUBERNETES_SCHEMA_COMMIT": KUBERNETES_SCHEMA_COMMIT,
        "KUBERNETES_SCHEMA_BUNDLE_MANIFEST_SHA256": KUBERNETES_SCHEMA_BUNDLE_MANIFEST_SHA256,
        "KUSTOMIZE_VERSION": KUSTOMIZE_VERSION,
        "KUSTOMIZE_WINDOWS_AMD64_SHA256": KUSTOMIZE_WINDOWS_AMD64_SHA256,
        "KUBECONFORM_VERSION": KUBECONFORM_VERSION,
        "KUBECONFORM_TIMEOUT_SECONDS": KUBECONFORM_TIMEOUT_SECONDS,
        "KUBECONFORM_WINDOWS_AMD64_SHA256": KUBECONFORM_WINDOWS_AMD64_SHA256,
        "KUBE_LINTER_VERSION": KUBE_LINTER_VERSION,
        "KUBE_LINTER_WINDOWS_AMD64_SHA256": KUBE_LINTER_WINDOWS_AMD64_SHA256,
    }
    for name, value in windows_constants.items():
        require(windows_gate, f'${name} = "{value}"', "Windows Kubernetes manifest gate")
    for fragment in (
        '"--proto", "=https"',
        "Get-FileHash",
        "CODING_AGENT_KUBERNETES_TOOL_CACHE",
        "Using verified Kubernetes tool cache entry",
        "published Kubernetes tool cache entry failed SHA-256 verification",
        "$cacheDirectory = Split-Path -Parent $CachePath",
        '$cacheTemporaryPath = Join-Path $cacheDirectory ("." + [guid]::NewGuid().ToString("N") + ".tmp")',
        "Kubernetes tool cache directory does not exist",
        "Expand-Archive",
        '"LoadRestrictionsRootOnly"',
        '"-exit-on-error"',
        '"-strict"',
        "KUBERNETES_SCHEMA_COMMIT",
        "verify_kubernetes_schema_bundle.py",
        "kubernetes-schema-bundle.json",
        "kubernetes-json-schema/v1.36.0-standalone-strict",
        "{{.ResourceKind}}{{.KindSuffix}}.json",
        '"--do-not-auto-add-defaults"',
        '"--fail-if-no-objects-found"',
        '"no-read-only-root-fs"',
        '"non-isolated-pod"',
        "validate_kubernetes_production_contract.py",
        "validate_azure_key_vault_overlay.py",
        "deploy/kubernetes-overlays/azure-key-vault",
        "rendered-azure-key-vault-overlay.yaml",
        '@($validationInputPath, $renderedAzureKeyVaultOverlayPath)',
        'artifacts/kubernetes/rendered-azure-key-vault-overlay.yaml',
        "run_bounded_process.py",
        '"--timeout-seconds", $KUBECONFORM_TIMEOUT_SECONDS',
        "bounded kubeconform strict schema validation",
        "kubernetes_artifact_contract.py",
        "$artifactPrepareArguments = @(\n",
        "artifactContractPrepared",
        "$artifactContractPassed = $true",
        '"--reason", "gate-failed"',
        "artifacts/kubernetes",
        "refusing unsafe temporary directory",
    ):
        require(windows_gate, fragment, "Windows Kubernetes manifest gate")
    reject(windows_gate, '$cacheTemporaryPath = $CachePath + "."', "Windows Kubernetes manifest gate")
    reject(windows_gate, "raw.githubusercontent.com/yannh/kubernetes-json-schema", "Windows Kubernetes manifest gate")
    require(windows_gate, "{{.KindSuffix}}", "Windows Kubernetes manifest gate")

    azure_overlay_validator = sources["azure_overlay_validator"]
    for fragment in (
        'OVERLAY_DIRECTORY = Path("deploy/kubernetes-overlays/azure-key-vault")',
        'DEFAULT_RENDERED_PATH = Path("artifacts/kubernetes/rendered-azure-key-vault-overlay.yaml")',
        'PROVIDER = "azure-key-vault"',
        'TOKEN_AUDIENCE = "api://AzureADTokenExchange"',
        'TOKEN_EXPIRATION_SECONDS = "3600"',
        'FORBIDDEN_AMBIENT_PROXY_NAMES',
        'FORBIDDEN_IDENTITY_SECRETS',
        'FORBIDDEN_LOCAL_SIGNING_FRAGMENTS',
        'def validate_source(',
        'def validate_rendered(',
        'must atomically delete SigningKeyPath',
        'must not inject a client secret or private-key Secret',
        '- mountPath: /opt/coding-agent/developer-receipt-signing',
        'Rendered Worker Deployment retained forbidden local signing material',
        'Rendered Worker ServiceAccount annotations must exactly match',
        'Rendered Worker ConfigMap must retain public trust setting',
    ):
        require(azure_overlay_validator, fragment, "Azure Key Vault overlay validator")

    azure_overlay_validator_test = sources["azure_overlay_validator_test"]
    for fragment in (
        "test_accepts_reviewed_source_and_rendered_contract",
        "test_rejects_incomplete_atomic_provider_switch",
        "test_rejects_source_signing_path_that_is_not_deleted",
        "test_rejects_volume_mount_deletion_by_name_regression",
        "test_rejects_wrong_token_audience",
        "test_rejects_wrong_token_expiration",
        "test_rejects_wrong_token_path",
        "test_rejects_rendered_identity_annotation_mismatch",
        "test_rejects_ambient_proxy_configuration",
        "test_rejects_client_secret_injection",
        "test_rejects_missing_public_trust_mount",
    ):
        require(azure_overlay_validator_test, fragment, "Azure Key Vault overlay negative tests")

    azure_release_manifest_validator = sources["azure_release_manifest_validator"]
    for fragment in (
        'SCHEMA = "coding-agent-azure-key-vault-release-expectations/v1"',
        'TOOLCHAIN_SCHEMA = "coding-agent-azure-key-vault-release-toolchain/v1"',
        'VALIDATOR_RELATIVE_PATH = "tools/ci/validate_azure_key_vault_release_manifest.py"',
        'OVERLAY_HELPER_RELATIVE_PATH = "tools/ci/validate_azure_key_vault_overlay.py"',
        '"renderedManifestSha256"',
        '"federatedIdentitySubject"',
        "def stable_read_regular_file(",
        "before.st_nlink != 1",
        "def verify_unchanged(",
        'if b"\\r" in payload:',
        "expected_expectations_sha256",
        "expected_toolchain_manifest_sha256",
        'parser.add_argument("--toolchain-manifest", required=True, type=Path)',
        'parser.add_argument("--expected-toolchain-manifest-sha256", required=True)',
        "def validate_release_toolchain(",
        "overlay_module=load_overlay_module(overlay_helper_snapshot)",
        "toolchain.validator_snapshot",
        "toolchain.overlay_helper_snapshot",
        "expected_source_commit",
        "expected_change_id",
        "hmac.compare_digest",
        "must not use the all-zero placeholder",
        "must completely remove SigningKeyPath",
        "DeveloperReceiptAuthentication key set differs",
        "FORBIDDEN_DEPLOYMENT_FRAGMENTS",
        "overlay.reject_fragments(text, FORBIDDEN_DEPLOYMENT_FRAGMENTS, context)",
        '"          defaultMode: 292\\n"',
        "except ValueError as error:",
    ):
        require(
            azure_release_manifest_validator,
            fragment,
            "environment-bound Azure Key Vault release manifest validator",
        )

    azure_release_manifest_validator_test = sources[
        "azure_release_manifest_validator_test"
    ]
    for fragment in (
        "test_accepts_approved_environment_bound_manifest",
        "test_rejects_expectations_digest_mismatch",
        "test_rejects_toolchain_manifest_digest_mismatch",
        "test_rejects_zero_external_toolchain_manifest_digest",
        "test_rejects_duplicate_toolchain_property",
        "test_rejects_unreviewed_toolchain_property",
        "test_rejects_toolchain_source_commit_drift",
        "test_rejects_toolchain_expectations_schema_drift",
        "test_rejects_toolchain_validator_path_drift",
        "test_rejects_toolchain_overlay_helper_path_drift",
        "test_rejects_executing_validator_digest_drift",
        "test_rejects_overlay_helper_digest_drift",
        "test_rejects_rendered_manifest_digest_mismatch",
        "test_rejects_duplicate_expectation_property",
        "test_rejects_placeholder_tenant",
        "test_rejects_placeholder_vault",
        "test_rejects_zero_key_version",
        "test_rejects_proxy_credentials",
        "test_rejects_federated_subject_drift",
        "test_rejects_external_source_commit_mismatch",
        "test_rejects_all_zero_external_source_commit",
        "test_rejects_external_change_id_mismatch",
        "test_rejects_rendered_signing_path_residue",
        "test_rejects_unreviewed_developer_receipt_setting",
        "test_rejects_wrong_projected_token_audience",
        "test_rejects_projected_token_default_mode_drift",
        "test_rejects_local_private_key_material",
        "test_rejects_local_private_key_secret_outside_deployment",
        "test_rejects_ambient_proxy_injection",
        "test_rejects_client_secret_injection",
        "test_rejects_crlf_manifest",
        "test_rejects_symlinked_expectations_when_supported",
        "test_rejects_symlinked_toolchain_manifest_when_supported",
        "test_rejects_toolchain_manifest_change_after_semantic_validation",
        "test_rejects_manifest_change_after_semantic_validation",
    ):
        require(
            azure_release_manifest_validator_test,
            fragment,
            "environment-bound Azure Key Vault release manifest mutation tests",
        )

    schema_bundle_verifier = sources["schema_bundle_verifier"]
    for fragment in (
        'BUNDLE_SCHEMA = "coding-agent-kubernetes-json-schema-bundle/v1"',
        'EVIDENCE_SCHEMA = "coding-agent-kubernetes-json-schema-bundle-verification/v1"',
        f'SOURCE_COMMIT = "{KUBERNETES_SCHEMA_COMMIT}"',
        f'KUBERNETES_VERSION = "{KUBERNETES_VERSION}"',
        f'MANIFEST_SHA256 = "{KUBERNETES_SCHEMA_BUNDLE_MANIFEST_SHA256}"',
        f'README_SHA256 = "{KUBERNETES_SCHEMA_BUNDLE_README_SHA256}"',
        'read_strict_utf8(readme_path, "Kubernetes schema bundle README", MAX_MANIFEST_BYTES)',
        'fail("Kubernetes schema bundle README identity does not match the reviewed contract.")',
        "SCHEMA_FILES: tuple[tuple[str, int, str], ...]",
        "reject_duplicate_pairs",
        "has_reparse_point",
        "observed_root_entries != expected_root_entries",
        "observed_names != expected_names",
        "additionalProperties",
        "os.replace(temporary, output)",
    ):
        require(schema_bundle_verifier, fragment, "Kubernetes schema bundle verifier")

    artifact_contract = sources["artifact_contract"]
    for fragment in (
        'EVIDENCE_SCHEMA = "coding-agent-kubernetes-gate-artifacts/v1"',
        'ARTIFACT_DIRECTORY = Path("artifacts/kubernetes")',
        'STATUS_FILE_NAME = "gate-status.json"',
        'TERMINAL_STATES = frozenset({"failed", "passed"})',
        '"kube-linter.json": ArtifactSpec',
        '"kubeconform.json": ArtifactSpec',
        '"kubernetes-schema-bundle.json": ArtifactSpec',
        '"rendered-azure-key-vault-overlay.yaml": ArtifactSpec',
        '"rendered-base.yaml": ArtifactSpec',
        '"toolchain-and-input-sha256.txt": ArtifactSpec',
        '"validation-input.yaml": ArtifactSpec',
        "def metadata_has_reparse_point(",
        "metadata.st_nlink != 1",
        "TEMPORARY_STATUS_PATTERN",
        "reject_duplicate_pairs",
        "parse_constant",
        "os.replace(temporary, output)",
        '"state": "running"',
        '"state": "passed"',
        '"state": "failed"',
        "collect_records",
        "hashlib.sha256(payload).hexdigest()",
        "length and SHA-256 bindings",
        "changed during verification",
        "only a running Kubernetes artifact attempt can transition to passed",
        "a passed Kubernetes artifact attempt cannot be downgraded to failed",
        '"workflow-finalization"',
        'subparsers.add_parser("prepare"',
        'subparsers.add_parser("complete"',
        'subparsers.add_parser("fail"',
        'finalize_parser = subparsers.add_parser(',
        'subparsers.add_parser("verify"',
    ):
        require(artifact_contract, fragment, "Kubernetes artifact lifecycle contract")

    for fragment in (
        'default=os.environ.get("CODING_AGENT_KUBERNETES_ARTIFACT_ROOT")',
        'external.is_relative_to(root) or root.is_relative_to(external)',
        'require_physical_directory(ancestor, "external Kubernetes artifact root ancestor")',
        'external Kubernetes artifact attempt directory already exists; use a fresh dedicated root.',
        'generate=artifact_root is None',
        'artifact_root=args.artifact_root',
    ):
        require(artifact_contract, fragment, "classified Kubernetes artifact lifecycle contract")
    require(windows_gate, '$artifactsDirectory = Join-Path $artifactRootPath "kubernetes"',
            "classified Windows Kubernetes artifact output")
    require(windows_gate, '$artifactRootPath = $env:CODING_AGENT_KUBERNETES_ARTIFACT_ROOT',
            "classified Windows Kubernetes artifact ingress")
    require(gate, '${CODING_AGENT_KUBERNETES_ARTIFACT_ROOT}/kubernetes',
            "classified Bash Kubernetes artifact output")

    artifact_contract_test = sources["artifact_contract_test"]
    for fragment in (
        "test_prepare_replaces_reviewed_stale_evidence_with_running_status",
        "test_prepare_rejects_unknown_stale_entry",
        "test_prepare_rejects_symlinked_artifact_parent_when_supported",
        "test_complete_commits_exact_hash_bound_passed_evidence",
        "test_complete_rejects_hardlinked_artifact",
        "test_complete_rejects_symlinked_artifact_when_supported",
        "test_verify_rejects_attempt_mismatch_content_drift_and_unbound_entry",
        "test_failure_state_binds_valid_partial_files_and_removes_malformed_partial",
        "test_finalize_turns_interrupted_running_attempt_into_failed_evidence",
        "test_running_or_stale_attempt_is_not_uploadable",
        "test_external_lifecycle_binds_exact_files_without_repository_outputs",
        "test_external_prepare_never_deletes_or_reuses_existing_attempt",
        "test_external_wrong_attempt_cannot_complete_or_verify",
        "test_external_modified_file_cannot_verify",
        "test_cli_empty_override_does_not_fall_back_to_repository",
    ):
        require(artifact_contract_test, fragment, "Kubernetes artifact lifecycle negative tests")

    cluster_artifact_contract = sources["cluster_artifact_contract"]
    for fragment in (
        'EVIDENCE_SCHEMA = "coding-agent-kubernetes-cluster-admission-artifacts/v1"',
        'ARTIFACT_DIRECTORY = Path("artifacts/kubernetes-cluster-admission")',
        'STATUS_FILE_NAME = "gate-status.json"',
        'KIND_LOG_DIRECTORY_NAME = "kind-logs"',
        'MAX_EVIDENCE_FILES = 2048',
        'MAX_EVIDENCE_DIRECTORIES = 1024',
        'MAX_EVIDENCE_DEPTH = 12',
        'MAX_TOTAL_EVIDENCE_BYTES = 512 * 1024 * 1024',
        'MAX_KIND_LOG_FILE_BYTES = 64 * 1024 * 1024',
        'TERMINAL_STATES = frozenset({"failed", "passed"})',
        'TOP_LEVEL_ARTIFACT_SPECS: dict[str, ArtifactSpec]',
        '"cluster-cleanup-evidence.json": json_document',
        '"kind-pre-cleanup-clusters.stdout.txt": text',
        '"kind-post-cleanup-clusters.stdout.txt": text',
        'def metadata_has_reparse_point(',
        'metadata.st_nlink != 1',
        'reject_duplicate_pairs',
        'parse_constant=lambda value: fail(',
        'contains a hidden or unsafe path component',
        'def scan_evidence(',
        'def collect_records(',
        'hashlib.sha256(payload).hexdigest()',
        'gate-status.json length and ',
        'SHA-256 bindings.',
        'changed during verification',
        'requires the exact reviewed top-level file set',
        'requires at least one kind diagnostic log file',
        'a passed cluster-admission artifact attempt cannot be downgraded to failed',
        '"workflow-finalization"',
        'subparsers.add_parser("prepare"',
        'subparsers.add_parser("complete"',
        'subparsers.add_parser("fail"',
        'finalize_parser = subparsers.add_parser(',
        'subparsers.add_parser("verify"',
    ):
        require(
            cluster_artifact_contract,
            fragment,
            "Kubernetes cluster-admission artifact lifecycle contract",
        )

    require_count(
        cluster_artifact_contract,
        "metadata.st_nlink != 1",
        2,
        "Kubernetes cluster-admission artifact lifecycle contract",
    )

    cluster_artifact_contract_test = sources["cluster_artifact_contract_test"]
    for fragment in (
        "test_prepare_replaces_reviewed_stale_nested_evidence",
        "test_prepare_generates_valid_attempt_id_and_rejects_invalid_id",
        "test_prepare_rejects_unknown_or_hidden_stale_entries",
        "test_prepare_rejects_symlinked_parent_or_gate_directory_when_supported",
        "test_complete_commits_exact_hash_bound_nested_evidence",
        "test_complete_requires_every_top_level_file_and_kind_logs",
        "test_verify_rejects_mutation_unbound_file_and_hidden_nested_file",
        "test_failure_binds_valid_partial_nested_files_and_removes_malformed_files",
        "test_failure_rejects_symlink_and_hardlink_partial_files",
        "test_finalize_turns_interrupted_running_attempt_into_failed_evidence",
        "test_running_or_stale_attempt_is_not_uploadable_and_passed_cannot_downgrade",
        "test_status_rejects_duplicate_properties_nonfinite_bom_cr_nul_and_invalid_utf8",
    ):
        require(
            cluster_artifact_contract_test,
            fragment,
            "Kubernetes cluster-admission artifact lifecycle negative tests",
        )

    validate_bounded_native_process_contract(
        sources["bounded_process_runner"], sources["bounded_process_capture"]
    )

    cluster_gate = sources["cluster_gate"]
    cluster_constants = {
        "KIND_VERSION": KIND_VERSION,
        "KIND_LINUX_AMD64_SHA256": KIND_LINUX_AMD64_SHA256,
        "KUBECTL_VERSION": KUBECTL_VERSION,
        "KUBECTL_LINUX_AMD64_SHA256": KUBECTL_LINUX_AMD64_SHA256,
        "KIND_NODE_VERSION": KIND_NODE_VERSION,
        "KIND_NODE_IMAGE": KIND_NODE_IMAGE,
        "TLS_PROBE_IMAGE": TLS_PROBE_IMAGE,
    }
    for name, value in cluster_constants.items():
        require(cluster_gate, f'readonly {name}="{value}"', "Kubernetes cluster admission gate")
    for fragment in (
        'readonly ADMISSION_NAMESPACE="coding-agent-system"',
        'readonly FIELD_MANAGER="coding-agent-cluster-admission-gate"',
        "--proto '=https'",
        "--tlsv1.2",
        "sha256sum --check --status -",
        "for required_command in curl docker python3 sha256sum timeout",
        'cluster_name="ca-admission-$$-${RANDOM}"',
        "^ca-admission-[0-9]+-[0-9]+$",
        '"${temporary_root}"/coding-agent-kubernetes-cluster-admission.*)',
        "kubernetes_cluster_admission_artifact_contract.py",
        "artifact_prepare_arguments=(\n  prepare",
        "artifact_contract_prepared=false",
        "artifact_contract_terminal=false",
        "gate_body_passed=false",
        "cluster_creation_started=false",
        "trap 'cleanup \"$?\"' EXIT",
        "trap 'handle_signal 129' HUP",
        "trap 'handle_signal 130' INT",
        "trap 'handle_signal 143' TERM",
        '"${kind_binary}" create cluster',
        "timeout 600s",
        '--image "${KIND_NODE_IMAGE}"',
        "--wait 180s",
        '--kubeconfig "${kubeconfig}"',
        "--request-timeout=30s",
        "docker info",
        "kind-node-container-identity.json",
        "kind-node-image-identity.json",
        "kubernetes-version.json",
        '"namespace-apply"',
        "get namespace \"${ADMISSION_NAMESPACE}\"",
        "namespace-live.json",
        "--server-side",
        "--dry-run=server",
        'run_server_side_admission "rendered-base" "${rendered_base}"',
        'run_server_side_admission "sql-migration" "${sql_migration_manifest}"',
        'run_server_side_admission "cleanup-rollback-preflight" "${cleanup_preflight_manifest}"',
        'run_server_side_admission "submission-admission-control" "${submission_admission_manifest}"',
        "deploy/kubernetes/operations/submission-admission-control-job.yaml",
        "submission-admission-control-admission.stdout.txt",
        "submission-admission-control-admission.stderr.txt",
        "artifacts/kubernetes-cluster-admission",
        'tls_probe_manifest="${artifacts_directory}/docker-tls-materialization-probe.yaml"',
        "coding-agent-docker-client-tls-probe-v0000",
        "coding-agent-docker-tls-materialization-probe",
        "supplementalGroupsPolicy: Strict",
        r'install -m 0400 -- "\${source_path}" "\${destination_path}"',
        r"stat -c '%u:%g:%a'",
        r'''test "\$(stat -c '%u:%g:%a' "\${destination_path}")" = "1654:1654:400"''',
        r'test "\${observed}" = "1654:1654:400"',
        "medium: Memory",
        "sizeLimit: 4Mi",
        'run_captured \\\n  "docker-tls-materialization-probe-apply"',
        'run_captured \\\n  "docker-tls-materialization-probe-wait"',
        "docker-tls-materialization-probe-job-live.json",
        "docker-tls-materialization-probe-pods-live.json",
        "docker-tls-materialization-probe-verify-logs.stdout.txt",
        "docker TLS materialization probe passed",
        "kind-pre-cleanup-clusters.stdout.txt",
        "kind-pre-cleanup-clusters.stderr.txt",
        '"${kind_binary}" export logs',
        '"${kind_binary}" delete cluster --name "${cluster_name}"',
        "kind-post-cleanup-clusters.stdout.txt",
        "kind-post-cleanup-clusters.stderr.txt",
        "cluster-cleanup-evidence.json",
        "coding-agent-kubernetes-cluster-cleanup/v1",
        '"clusterAbsenceVerified":',
        '"temporaryDirectoryRemoved":',
        'kubernetes_cluster_admission_artifact_contract.py" complete',
        'kubernetes_cluster_admission_artifact_contract.py" fail',
        '--reason "${failure_reason}"',
        "coding-agent-kubernetes-cluster-admission/v3",
        '"artifactAttemptId": os.environ["GATE_ARTIFACT_ATTEMPT_ID"]',
        '"githubJob": os.environ["GATE_GITHUB_JOB"] or None',
        '"namespacePersistedBeforeAdmission": True',
        '"serverSideDryRun": True',
        '"runtimeTlsMaterializationProbe": True',
    ):
        require(cluster_gate, fragment, "Kubernetes cluster admission gate")
    require_count(
        cluster_gate,
        "--request-timeout=30s",
        10,
        "Kubernetes cluster admission gate",
    )
    require_before(
        cluster_gate,
        '"namespace-apply"',
        'run_server_side_admission "rendered-base"',
        "Kubernetes cluster admission gate",
    )
    require_before(
        cluster_gate,
        'run_server_side_admission "rendered-base"',
        'run_server_side_admission "sql-migration"',
        "Kubernetes cluster admission gate",
    )
    require_before(
        cluster_gate,
        'run_server_side_admission "sql-migration"',
        'run_server_side_admission "cleanup-rollback-preflight"',
        "Kubernetes cluster admission gate",
    )
    require_before(
        cluster_gate,
        'run_server_side_admission "cleanup-rollback-preflight"',
        'run_server_side_admission "submission-admission-control"',
        "Kubernetes cluster admission gate",
    )
    require_before(
        cluster_gate,
        'run_server_side_admission "submission-admission-control"',
        'tls_probe_manifest="${artifacts_directory}/docker-tls-materialization-probe.yaml"',
        "Kubernetes cluster admission gate",
    )
    require_before(
        cluster_gate,
        'run_captured \\\n  "docker-tls-materialization-probe-wait"',
        'GATE_TLS_PROBE_IMAGE="${TLS_PROBE_IMAGE}"',
        "Kubernetes cluster admission gate",
    )
    for forbidden in (
        "--dry-run=client",
        "--validate=false",
        "--insecure-skip-tls-verify",
        "--insecure",
        ":latest",
    ):
        reject(cluster_gate, forbidden, "Kubernetes cluster admission gate")

    target_rbac = sources["target_acceptance_rbac"]
    for fragment in (
        "kind: ServiceAccount",
        "name: coding-agent-target-acceptance",
        "automountServiceAccountToken: false",
        "kind: ClusterRole",
        'resourceNames: ["kube-system", "coding-agent-system"]',
        'resources: ["namespaces"]',
        'apiGroups: ["storage.k8s.io"]',
        'resources: ["storageclasses"]',
        'resourceNames: ["coding-agent-workspace-rwop"]',
        'verbs: ["get"]',
        "kind: ClusterRoleBinding",
        "kind: Role",
        'resources: ["pods/proxy"]',
        'resources: ["endpointslices"]',
        'resources: ["poddisruptionbudgets"]',
        'resources: ["networkpolicies"]',
        'resources: ["events"]',
        'resources: ["persistentvolumeclaims"]',
        'resourceNames: ["coding-agent-workspace"]',
        'resources: ["configmaps"]',
        "coding-agent-config",
        "coding-agent-api-config",
        "coding-agent-worker-config",
        "kind: RoleBinding",
    ):
        require(target_rbac, fragment, "target Kubernetes acceptance RBAC")
    storage_class_reader = document_named_kind(
        target_rbac,
        "coding-agent-target-acceptance-namespace-reader",
        "ClusterRole",
        "target Kubernetes acceptance ClusterRole",
    )
    expected_storage_class_rule = (
        '  - apiGroups: ["storage.k8s.io"]\n'
        '    resources: ["storageclasses"]\n'
        '    resourceNames: ["coding-agent-workspace-rwop"]\n'
        '    verbs: ["get"]\n'
    )
    require_count(
        storage_class_reader,
        expected_storage_class_rule,
        1,
        "target Kubernetes acceptance ClusterRole named StorageClass read",
    )
    namespaced_reader = document_named_kind(
        target_rbac,
        "coding-agent-target-acceptance",
        "Role",
        "target Kubernetes acceptance Role",
    )
    reject(
        namespaced_reader,
        'resources: ["storageclasses"]',
        "target Kubernetes acceptance Role",
    )

    for kind in ("ServiceAccount", "ClusterRole", "ClusterRoleBinding", "Role", "RoleBinding"):
        observed = len(re.findall(rf"(?m)^kind: {kind}$", target_rbac))
        if observed != 1:
            fail(
                "target Kubernetes acceptance RBAC must contain exactly one "
                f"{kind} document; observed {observed}."
            )
    for forbidden in (
        'resources: ["secrets"]',
        'resources: ["pods/exec"]',
        'resources: ["pods/attach"]',
        'resources: ["pods/portforward"]',
        'resources: ["pods/log"]',
        '"create"',
        '"patch"',
        '"update"',
        '"delete"',
        '"deletecollection"',
    ):
        reject(target_rbac, forbidden, "target Kubernetes acceptance RBAC")

    target_validator = sources["target_acceptance_validator"]
    for fragment in (
        'SCHEMA = "coding-agent-kubernetes-target-acceptance/v10"',
        'EVIDENCE_NAME = "target-acceptance-evidence.json"',
        'SIDECAR_NAME = f"{EVIDENCE_NAME}.sha256"',
        'EXPECTED_ACCEPTANCE_SUBJECT = (',
        'system:serviceaccount:coding-agent-system:coding-agent-target-acceptance',
        'SERVICE_ACCOUNT_CREDENTIAL_ID_KEY = "authentication.kubernetes.io/credential-id"',
        'CONFIG_MAP_DIGEST_DOMAIN = "coding-agent-kubernetes-configmap-data/v1"',
        'WORKSPACE_STORAGE_CLASS_NAME = "coding-agent-workspace-rwop"',
        'CSI_PROVISIONER = re.compile(',
        'workspace_csi_provisioner: str',
        'workspace_storage_class_uid: str',
        'CSI_PROVISIONER.fullmatch(value.workspace_csi_provisioner)',
        'def config_map_data_sha256(',
        'PermissionCheck("get", "pods", subresource="proxy")',
        'PermissionCheck("get", "persistentvolumeclaims", "coding-agent-workspace")',
        '"storageclasses.storage.k8s.io",',
        'WORKSPACE_STORAGE_CLASS_NAME,',
        'namespaced=False,',
        'PermissionCheck("get", "persistentvolumeclaims")',
        'PermissionCheck("list", "persistentvolumeclaims")',
        'PermissionCheck("watch", "persistentvolumeclaims")',
        'PermissionCheck(verb, "storageclasses.storage.k8s.io", namespaced=False)',
        'PermissionCheck("get", "secrets")',
        'PermissionCheck("list", "secrets")',
        'PermissionCheck("watch", "secrets")',
        'PermissionCheck("create", "serviceaccounts", subresource="token")',
        'PermissionCheck("impersonate", "users", namespaced=False)',
        'if require_positive_int(policies["observedCount"], "observed NetworkPolicy count") != len(REQUIRED_NETWORK_POLICIES):',
        'Observed NetworkPolicy count must equal the reviewed additive policy set.',
        '{"requiredPresent", "observedCount", "specsSha256"}',
        'policies["specsSha256"] != expected.network_policy_specs_sha256',
        '"networkPolicySpecsSha256": value.network_policy_specs_sha256',
        '"workspaceCsiProvisionerToken": pseudonym(',
        '"workspaceStorageClassUidToken": pseudonym(',
        '"publicListenerPort", "managementListenerPort",',
        '"publicHealthRouteRejected", "publicHealthProbeElapsedMilliseconds",',
        'item["publicListenerPort"] != 8080',
        'item["managementListenerPort"] != 8081',
        'item["publicHealthRouteRejected"] is not True',
        'Public health rejection probe elapsedMilliseconds is invalid.',
        '"endpointslices.discovery.k8s.io"',
        '"events"',
        '"namespaces", namespaced=False',
        'value.namespace != "coding-agent-system"',
        'if value.worker_replicas != 1:',
        'Expected Worker replicas must be exactly 1 while workspace cleanup custody is Worker-local.',
        'workspace = require_mapping(document["workspaceVolume"], "workspaceVolume")',
        '"storageClassName": WORKSPACE_STORAGE_CLASS_NAME',
        '"accessMode": "ReadWriteOncePod"',
        '"volumeBindingMode": "WaitForFirstConsumer"',
        '"reclaimPolicy": "Retain"',
        '"allowVolumeExpansion": True',
        '"exclusivePodCustodyVerified": True',
        'It verifies the live PVC and StorageClass API objects but does not prove CSI enforcement, attach, detach/reattach, failover',
        'parser.add_argument("--expected-shared-config-sha256", required=True)',
        'parser.add_argument("--expected-api-config-sha256", required=True)',
        'parser.add_argument("--expected-worker-config-sha256", required=True)',
        'parser.add_argument("--expected-network-policy-specs-sha256", required=True)',
        'parser.add_argument("--expected-workspace-csi-provisioner", required=True)',
        'parser.add_argument("--expected-workspace-storage-class-uid", required=True)',
        'parser.add_argument("--expected-api-server", required=True)',
        'parser.add_argument("--expected-cluster-ca-sha256", required=True)',
        '"apiServerToken": pseudonym("api-server", value.api_server)',
        '"clusterCaSha256": value.cluster_ca_sha256',
        "object_pairs_hook=reject_duplicate_keys",
        "stable_read_regular_file(evidence_path, MAX_EVIDENCE_BYTES)",
        "final_evidence_bytes != evidence_bytes",
        "stable_node_identity(final_directory_metadata)",
        "def require_production_platform()",
        "validate_evidence_directory(args.evidence_dir, expected)",
        "reject_raw_sensitive_values(document, expected)",
        "The SHA-256 sidecar detects accidental drift only",
        "It does not replace destructive staging tests",
    ):
        require(target_validator, fragment, "target Kubernetes acceptance evidence validator")

    target_runner = sources["target_acceptance_runner"]
    for fragment in (
        '"shell": False,',
        '"--kubeconfig", self._kubeconfig_argument',
        '"--context", self.context',
        '["config", "view", "--raw", "--minify", "--output=json"]',
        'require_exact_keys(user, {"token"}',
        'stable_read_regular_file(kubectl, "kubectl", MAX_KUBECTL_BYTES)',
        'create_private_runtime(args.output_dir.parent, snapshot)',
        'client = KubectlClient(',
        'runtime.cache,',
        '"--cache-dir", self._cache_argument',
        "self.environment = {",
        'self.environment["HOME"] = runtime_argument',
        'self.environment["TMPDIR"] = cache_argument',
        '"env": self.environment,',
        '"close_fds": True,',
        '"pass_fds": self._descriptors,',
        'f"/proc/self/fd/{descriptor}"',
        "self._verify_runtime_binding()",
        'MAX_PRIVATE_CACHE_ENTRIES = 4096',
        'PRIVATE_RUNTIME_OWNER_SCHEMA = "coding-agent-target-acceptance-runtime-owner/v1"',
        'PRIVATE_RUNTIME_OWNER_NAME = "owner.json"',
        'MIN_STALE_RUNTIME_AGE_SECONDS = 3600',
        'MAX_STALE_RUNTIME_SCAN_ENTRIES = 4096',
        'MAX_STALE_RUNTIME_CANDIDATES = 256',
        'MAX_STALE_RUNTIME_FUTURE_SKEW_SECONDS = 300',
        'MAX_STALE_RUNTIME_REAPS = 16',
        'MAX_STALE_RUNTIME_TOTAL_BYTES = 1024 * 1024 * 1024',
        '"bootId": owner.boot_id',
        '"ownerStartTicks": owner.owner_start_ticks',
        'def read_linux_boot_id()',
        'def parse_process_stat(',
        'def stale_runtime_identity_age_seconds(',
        'youngest_identity_time - now_unix_seconds > MAX_STALE_RUNTIME_FUTURE_SKEW_SECONDS',
        '"runtime-owner-clock-invalid"',
        'def runtime_owner_is_dead(',
        'if owner.boot_id != current_boot_id:',
        'return incarnation.start_ticks != owner.owner_start_ticks',
        'def reap_stale_private_runtimes(',
        'fcntl.flock(descriptor, operation)',
        'runtime_lock_attempted = True',
        'lock_private_runtime_descriptor(runtime_descriptor, nonblocking=True)',
        'runtime.owner_lock_fd = owned_runtime_descriptor',
        'elif parent_descriptor is not None and not runtime_lock_attempted:',
        'owner_lock_fd=runtime_descriptor',
        'maximum_total_bytes=remaining_bytes',
        'allow_partial=True',
        'reap_summary = reap_stale_private_runtimes(',
        'if reap_summary.retained:',
        'MAX_TOKEN_LIFETIME_SECONDS = 3600',
        'MAX_TOKEN_AGE_AT_AUDIT_SECONDS = 300',
        'MIN_TOKEN_REMAINING_SECONDS = (2 * ROLLOUT_TIMEOUT_SECONDS) + 600',
        'ALLOWED_TOKEN_ALGORITHMS = frozenset({"RS256", "ES256", "ES384", "ES512"})',
        'def decode_jwt_json_segment(',
        'def audit_static_jwt(',
        'if header_keys not in ({"alg", "kid"}, {"alg", "kid", "typ"}):',
        'if "typ" in header and header["typ"] != "JWT":',
        'if algorithm not in ALLOWED_TOKEN_ALGORITHMS:',
        '{"aud", "exp", "iat", "iss", "jti", "kubernetes.io", "nbf", "sub"}',
        'if audiences != [expected_audience]:',
        'if lifetime <= 0 or lifetime > MAX_TOKEN_LIFETIME_SECONDS:',
        'if expires_at - now_seconds < MIN_TOKEN_REMAINING_SECONDS:',
        '{"namespace", "serviceaccount"}',
        'def inspect_private_cache(',
        'cleanup_private_cache(cache_files, cache_directories)',
        'def inspect_private_cache_dirfd(',
        'def cleanup_private_runtime_dirfd(',
        'os.stat(entry.name, dir_fd=descriptor, follow_symlinks=False)',
        'os.open(name, private_directory_open_flags(), dir_fd=parent_descriptor)',
        'require_exact_dirfd_entries(runtime_descriptor, observed, runtime_metadata)',
        'os.unlink(parts[-1], dir_fd=parent_descriptor)',
        'os.fstat(file_descriptor).st_nlink != 0',
        'os.rmdir(parts[-1], dir_fd=parent_descriptor)',
        'os.fstat(child_descriptor).st_nlink != 0',
        'os.rmdir(runtime.directory.name, dir_fd=parent_descriptor)',
        'os.fstat(runtime_descriptor).st_nlink != 0',
        'cleanup_private_runtime_dirfd(',
        'value.add_argument("--expected-token-audience", required=True)',
        'token_audit = audit_resolved_kubeconfig(expected, client, args.expected_token_audience)',
        'document = run_acceptance(expected, client, token_audit.credential_id)',
        'cleanup_private_runtime(runtime)',
        'self.environment["KUBECTL_KUBERC"] = "false"',
        'self.environment["KUBERC"] = "off"',
        "def require_production_platform()",
        "os.scandir not in os.supports_fd",
        "os.stat not in os.supports_follow_symlinks",
        'required_open_flags = ("O_CLOEXEC", "O_DIRECTORY", "O_NOFOLLOW")',
        "def rename_directory_no_replace(",
        "def cleanup_evidence_staging(",
        "publish_evidence(args.output_dir, document, expected, require_passed=True)",
        "publish_evidence(directory, document, expected, require_passed=False)",
        'stable_file_identity(current) != stable_file_identity(metadata)',
        'server != expected.api_server',
        'hashlib.sha256(ca_bytes).hexdigest() != expected.cluster_ca_sha256',
        '"rollout", "status"',
        'require_generation=False',
        'service_port.get("targetPort") != target_port',
        'def validate_workspace_storage_class(',
        'if uid != expected_uid:',
        'same-name replacement is blocked',
        'def validate_workspace_pvc(',
        'def validate_workspace_mounts(',
        'validate_workspace_mounts(spec, container, role)',
        '"storageclass.storage.k8s.io",',
        'contract.WORKSPACE_STORAGE_CLASS_NAME,',
        'expected.workspace_csi_provisioner',
        'expected.workspace_storage_class_uid',
        '"persistentvolumeclaim",',
        '"coding-agent-workspace",',
        '"workspaceVolume": workspace_volume',
        'expected.application_image',
        'expected.sandbox_image',
        'expected.route_secret',
        'EXPECTED_MANAGEMENT_LISTENER_CONFIGURATION = {',
        '**EXPECTED_MANAGEMENT_LISTENER_CONFIGURATION,',
        '*EXPECTED_MANAGEMENT_LISTENER_CONFIGURATION,',
        '["auth", "whoami", "--output=json"]',
        'validate_identity(client.whoami(), expected_credential_id)',
        'Authenticated service-account credential ID differs from the audited static token.',
        'credentialIdVerified',
        'import kubernetes_network_policy_contract as network_policy_contract',
        'def reviewed_network_policy_specs(sql_cidr: str)',
        'network_policy_contract.normalize_network_policy_items(',
        'rendered=False',
        'network_policy_contract.network_policy_specs_sha256(',
        'observed_specs_sha256 != expected_specs_sha256',
        '"networkpolicy-digest-mismatch"',
        '"specsSha256": observed_specs_sha256',
        'policies = validate_network_policies(',
        'client.list_objects("networkpolicies.networking.k8s.io")',
        'expected.network_policy_specs_sha256',
        'contract.config_map_data_sha256("coding-agent-config", shared_data)',
        '"configuration-digest-mismatch"',
        'client.list_objects("endpointslices.discovery.k8s.io"',
        'client.expect_raw_rejected(public_path)',
        'client.get_raw(management_path)',
        '"publicHealthRouteRejected": True',
        '"publicHealthProbeElapsedMilliseconds": public_elapsed_ms',
        '"bodySha256": hashlib.sha256(body).hexdigest()',
        '"failureCategory": category',
    ):
        require(target_runner, fragment, "target Kubernetes acceptance runner")
    require(
        target_runner,
        """def private_directory_open_flags() -> int:
    flags = os.O_RDONLY | getattr(os, "O_DIRECTORY", 0) | getattr(os, "O_CLOEXEC", 0)
    if hasattr(os, "O_NOFOLLOW"):
        flags |= os.O_NOFOLLOW
    return flags
""",
        "target Kubernetes acceptance runner POSIX no-follow cleanup handles",
    )
    require(
        target_runner,
        """    if os.name == "posix":
        removed = cleanup_private_runtime_dirfd(
            runtime,
            allow_partial=allow_partial,
            maximum_total_bytes=maximum_total_bytes,
            deadline=deadline,
        )
""",
        "target Kubernetes acceptance POSIX dirfd cleanup dispatch",
    )
    for forbidden in (
        "shell=True",
        "--insecure-skip-tls-verify",
        "--validate=false",
        "os.environ.copy()",
        "dict(os.environ)",
    ):
        reject(target_runner, forbidden, "target Kubernetes acceptance runner")

    require(
        target_runner,
        """        os.fchmod(descriptor, mode)
        os.fsync(descriptor)
        metadata = os.fstat(descriptor)
""",
        "target Kubernetes acceptance durable private file writer",
    )
    require_before(
        target_runner,
        "runtime.owner_marker.name,\n            runtime_owner_bytes(owner)",
        "runtime.kubeconfig.name,\n            snapshot.kubeconfig_bytes",
        "target Kubernetes acceptance durable owner marker ordering",
    )
    require_before(
        target_runner,
        "os.fsync(owned_runtime_descriptor)",
        "runtime.kubeconfig.name,\n            snapshot.kubeconfig_bytes",
        "target Kubernetes acceptance durable owner marker directory ordering",
    )
    require_before(
        target_runner,
        "reap_summary = reap_stale_private_runtimes(",
        "runtime = create_private_runtime(args.output_dir.parent, snapshot)",
        "target Kubernetes acceptance stale-runtime preflight ordering",
    )
    require_before(
        target_runner,
        "for name in (runtime.kubeconfig.name, runtime.kubectl.name):",
        "if runtime.owner_marker.name in top_files:",
        "target Kubernetes acceptance owner-marker-last cleanup ordering",
    )

    require_before(
        target_runner,
        'if not lock_private_runtime_descriptor(runtime_descriptor, nonblocking=True):',
        'runtime.owner_lock_fd = owned_runtime_descriptor',
        "target Kubernetes acceptance runtime ownership lock ordering",
    )
    require_before(
        target_runner,
        '"runtime-owner-clock-invalid"',
        "too_young += 1",
        "target Kubernetes acceptance stale-runtime clock ordering",
    )

    target_reaper = sources["target_acceptance_reaper"]
    for fragment in (
        'value.add_argument("--runtime-parent", required=True, type=Path)',
        '"--minimum-age-seconds"',
        '"--maximum-elapsed-seconds"',
        'summary = runner.reap_stale_private_runtimes(',
        '"retainedReasons": dict(summary.retained_reasons)',
        'return 1 if summary.retained else 0',
    ):
        require(target_reaper, fragment, "target Kubernetes acceptance stale-runtime reaper CLI")
    for forbidden in ("shell=True", "shutil.rmtree", "os.walk("):
        reject(target_reaper, forbidden, "target Kubernetes acceptance stale-runtime reaper CLI")

    target_reaper_test = sources["target_acceptance_reaper_test"]
    for fragment in (
        '"Linux flock/procfs reaper contract"',
        "test_future_runtime_identity_clock_anomaly_is_fail_closed",
        "test_active_runtime_is_retained_without_parsing_or_deletion",
        "test_dead_owner_runtime_is_reaped_under_reacquired_lock",
        "test_future_owner_timestamp_is_retained_as_clock_anomaly",
        "test_live_owner_without_lock_is_ambiguous_and_retained",
        "test_corrupt_marker_is_retained_and_never_recursively_deleted",
    ):
        require(target_reaper_test, fragment, "target Kubernetes acceptance stale-runtime reaper tests")

    validate_workspace_csi_lifecycle_contract(sources)
    validate_csi_probe_release_supply_chain_contract(sources)
    validate_target_acceptance_lifecycle_documentation(sources)
    validate_azure_key_vault_release_documentation(sources)

    target_identity_manager = sources["target_acceptance_identity_manager"]
    for fragment in (
        'RECEIPT_SCHEMA = "coding-agent-kubernetes-target-acceptance-identity/v1"',
        'CLEANUP_SCHEMA = "coding-agent-kubernetes-target-acceptance-cleanup/v1"',
        'RUN_ANNOTATION = "coding-agent.openai.com/target-acceptance-run-id"',
        'TOKEN_DURATION = "1h"',
        'def require_production_platform()',
        'def stable_pinned_file(',
        'def validate_bootstrap_kubeconfig(',
        'exact_keys(user, {"token"}, category, "bootstrap user")',
        '["create", "--dry-run=client", "--filename=-", "--output=json"]',
        'metadata["annotations"] = {RUN_ANNOTATION: run_id}',
        'def ensure_fixed_objects_absent(',
        '["create", "--filename=-", "--output=name"]',
        'write_state_file(args.receipt, receipt_bytes, "identity receipt")',
        'f"--audience={args.token_audience}"',
        'f"--duration={TOKEN_DURATION}"',
        'acceptance.audit_static_jwt(token, args.token_audience)',
        'write_state_file(',
        'def cleanup_resources(',
        '"kind": "DeleteOptions"',
        '"preconditions": {"uid": uid}',
        '"propagationPolicy": "Background"',
        '["delete", f"--raw={spec.raw_path}", "--filename=-"]',
        'safe_unlink_state_file(args.acceptance_kubeconfig, "acceptance kubeconfig")',
        'parser.add_argument("--run-id", required=True)',
        'bootstrap.add_argument("--token-audience", required=True)',
    ):
        require(target_identity_manager, fragment, "target Kubernetes acceptance identity manager")
    require_before(
        target_identity_manager,
        'write_state_file(args.receipt, receipt_bytes, "identity receipt")',
        'token_content = kubectl_run(',
        "target Kubernetes acceptance identity manager",
    )
    for forbidden in (
        "shell=True",
        "--insecure-skip-tls-verify",
        "os.environ.copy()",
        "dict(os.environ)",
        '"apply"',
    ):
        reject(target_identity_manager, forbidden, "target Kubernetes acceptance identity manager")

    target_identity_test = sources["target_acceptance_identity_test"]
    for fragment in (
        "test_rendered_manifest_requires_exact_objects_and_injects_only_run_annotation",
        "test_bootstrap_creates_receipt_before_exact_token_request_and_never_overwrites",
        "test_bootstrap_fails_closed_when_fixed_name_is_preoccupied",
        "test_token_failure_rolls_back_all_created_resources_and_state",
        "test_partial_create_failure_cleans_only_objects_bound_to_this_run",
        "test_cleanup_uses_uid_precondition_and_service_account_first",
        "test_cleanup_receipt_uid_mismatch_deletes_nothing",
        "test_receiptless_cleanup_deletes_only_this_run_annotation",
        "test_cleanup_with_receipt_removes_cluster_resources_kubeconfig_and_receipt",
        "test_runner_stdin_is_bounded_and_never_enables_a_shell",
        "test_production_entry_rejects_unsupported_platform",
    ):
        require(target_identity_test, fragment, "target Kubernetes acceptance identity lifecycle tests")
    target_config_digest_tool = sources["target_config_digest_tool"]
    for fragment in (
        'OUTPUT_SCHEMA = "coding-agent-kubernetes-target-config-digests/v1"',
        "Inputs must come from the protected release-rendering path",
        "already-deployed target cluster would be circular",
        "object_pairs_hook=reject_duplicate_keys",
        "path.is_symlink()",
        'document.get("apiVersion") != "v1"',
        'document.get("kind") != "ConfigMap"',
        'metadata.get("namespace") != "coding-agent-system"',
        'if "binaryData" in document',
        "contract.config_map_data_sha256(",
    ):
        require(target_config_digest_tool, fragment, "target Kubernetes ConfigMap digest tool")

    network_policy_contract = sources["network_policy_contract"]
    for fragment in (
        'NETWORK_POLICY_SPEC_DIGEST_DOMAIN = "coding-agent-kubernetes-network-policy-specs/v1"',
        'REQUIRED_NETWORK_POLICIES = frozenset({',
        'def normalize_selector(',
        'def normalize_port(',
        'def normalize_peer(',
        'def normalize_rule(',
        'def normalize_network_policy_spec(',
        'def reviewed_network_policy_specs(',
        'def validate_reviewed_specs(',
        'def normalize_network_policy_items(',
        'def normalize_rendered_network_policy_document(',
        'def canonical_specs_bytes(',
        'def network_policy_specs_sha256(',
        'NETWORK_POLICY_SPEC_DIGEST_DOMAIN.encode("ascii") + b"\\0" + canonical',
        'if len(items) != len(REQUIRED_NETWORK_POLICIES):',
        'NetworkPolicy set contains missing or unreviewed additive policies.',
        'if metadata.get("namespace") != namespace or metadata.get("deletionTimestamp") is not None:',
        '"matchLabels": {"kubernetes.io/metadata.name": "coding-agent-egress"}',
        '"app.kubernetes.io/name": "coding-agent-egress-proxy"',
        '"app.kubernetes.io/component": "proxy"',
        '"ports": [{"protocol": "TCP", "port": 3128}]',
        'if len(sql_cidrs) != 1:',
        'API, Worker, and migration SQL egress CIDRs must be identical.',
        'reviewed = reviewed_network_policy_specs(next(iter(sql_cidrs)))',
        'if normalized != reviewed:',
        'path.is_absolute()',
        'before.st_nlink != 1',
        'object_pairs_hook=reject_duplicate_keys',
        'content.startswith(b"\\xef\\xbb\\xbf")',
    ):
        require(network_policy_contract, fragment, "shared Kubernetes NetworkPolicy contract")

    target_network_policy_digest_tool = sources["target_network_policy_digest_tool"]
    for fragment in (
        'OUTPUT_SCHEMA = "coding-agent-kubernetes-target-network-policy-digest/v1"',
        'protected release-rendering path',
        'already-deployed target cluster would be circular',
        'read_rendered_network_policy_json(path, namespace)',
        'network_policy_specs_sha256(namespace, normalized)',
        'value.add_argument("--network-policies-json", required=True, type=Path)',
        'value.add_argument("--namespace", required=True)',
        '"specsSha256": digest',
    ):
        require(
            target_network_policy_digest_tool,
            fragment,
            "target Kubernetes NetworkPolicy digest tool",
        )

    target_test = sources["target_acceptance_test"]
    for fragment in (
        "test_happy_path_validates_and_omits_live_generations_where_kubernetes_does",
        "test_effective_subject_or_group_drift_fails_closed",
        "test_missing_required_and_unexpected_forbidden_permissions_fail_closed",
        "test_worker_replica_expectation_is_exclusive_single_pod",
        "test_required_permissions_include_named_workspace_pvc_get",
        "test_workspace_pvc_identity_access_mode_binding_and_phase_fail_closed",
        "test_worker_workspace_mount_and_claim_drift_fail_closed",
        "test_workspace_volume_evidence_is_mandatory_and_exact",
        "test_endpoint_event_namespace_token_and_rbac_mutations_fail_closed",
        "test_unreviewed_config_key_or_binary_data_fails_closed",
        "test_endpoint_slice_old_uid_missing_pod_and_missing_sandbox_endpoint_fail_closed",
        "test_live_network_policy_specs_and_additive_set_fail_closed",
        "test_network_policy_rule_and_peer_reordering_is_semantically_stable",
        "test_offline_evidence_rejects_additional_network_policy_count",
        "test_consistent_bounded_but_unapproved_sql_cidr_fails_release_digest_binding",
        "test_expected_network_policy_digest_drift_fails_closed",
        "test_offline_evidence_rejects_network_policy_digest_tamper",
        "test_evidence_sidecar_tamper_binding_mismatch_and_exact_sensitive_scan",
        "test_evidence_duplicate_json_property_is_rejected",
        "test_evidence_stable_read_rejects_identity_drift_and_reparse_directory",
        "test_evidence_validation_rereads_files_after_semantic_checks",
        "test_evidence_publication_is_atomic_no_replace_and_cleans_partial_staging",
        "test_failure_evidence_contains_only_stable_low_sensitivity_fields",
        "test_resolved_kubeconfig_requires_static_token_and_exact_tls_target",
        "test_resolved_kubeconfig_enforces_static_token_audience_freshness_and_unbound_identity",
        "test_resolved_kubeconfig_rejects_dynamic_credentials_and_transport_overrides",
        "test_private_snapshot_survives_source_replacement_and_cleans_exactly",
        "test_main_audits_private_snapshot_before_network_acceptance",
        "test_production_entrypoints_reject_windows_until_acl_and_handle_guards_exist",
        "test_production_entrypoint_requires_posix_fd_primitives",
        "test_validator_cli_preserves_raw_path_for_alias_and_reparse_rejection",
        "test_kubectl_uses_open_runtime_handles_and_detects_input_drift",
        "test_stable_read_detects_file_identity_drift",
        "test_private_runtime_cleanup_rejects_unknown_entries",
        "test_private_runtime_cleanup_rechecks_identity_before_unlink",
        "test_private_runtime_cleans_bounded_cache_and_rejects_hardlinks",
        "test_private_runtime_cleanup_uses_verified_dirfds_and_detects_name_replacement",
        "test_private_runtime_dirfd_cleanup_accepts_only_reviewed_partial_layouts",
        "test_subprocess_is_invoked_without_a_shell",
        "test_kubectl_environment_disables_user_preferences_and_transport_overrides",
    ):
        require(target_test, fragment, "target Kubernetes acceptance negative tests")

    target_config_digest_test = sources["target_config_digest_test"]
    for fragment in (
        "test_calculates_all_three_domain_separated_digests",
        "test_rejects_relative_path_wrong_identity_and_binary_data",
        "test_rejects_duplicate_properties_bom_and_non_string_data",
        "test_rejects_missing_or_extra_config_map_input",
    ):
        require(target_config_digest_test, fragment, "target Kubernetes ConfigMap digest tests")

    target_network_policy_digest_test = sources["target_network_policy_digest_test"]
    for fragment in (
        "test_calculates_domain_separated_digest_and_ignores_semantic_order",
        "test_consistent_reviewed_cidr_change_produces_a_distinct_release_expectation",
        "test_rejects_missing_extra_duplicate_and_wrong_identity_objects",
        "test_rejects_unreviewed_spec_and_inconsistent_sql_cidr",
        "test_rejects_relative_symlink_hardlink_bom_and_duplicate_json_property",
        "test_rejects_non_list_top_level_and_wrong_requested_namespace",
    ):
        require(
            target_network_policy_digest_test,
            fragment,
            "target Kubernetes NetworkPolicy digest tests",
        )

    shell_lint = sources["shell_lint"]
    require(shell_lint, f'"{KUBERNETES_GATE}"', "shell script quality gate")
    require(shell_lint, f'"{KUBERNETES_CLUSTER_GATE}"', "shell script quality gate")
    require(shell_lint, f'"{OPERATOR_TLS_MATERIALIZER}"', "shell script quality gate")
    require(shell_lint, '"${bash_script_paths[@]}"', "shell script quality gate")
    require(shell_lint, '"${posix_script_paths[@]}"', "shell script quality gate")
    require(shell_lint, '--shell=sh', "shell script quality gate")

    for workflow_name, job_name, cluster_artifact_name, expected_tool_cache_actions in (
        (
            "production_workflow",
            "test-build-scan",
            "production-ci-kubernetes-cluster-admission-evidence-${{ github.run_id }}-${{ github.run_attempt }}",
            1,
        ),
        (
            "release_workflow",
            "quality-gate",
            "release-quality-kubernetes-cluster-admission-evidence-${{ github.run_id }}-${{ github.run_attempt }}",
            0,
        ),
    ):
        full_workflow = sources[workflow_name]
        context = workflow_name.replace("_", " ")
        require_pinned_action_references(
            full_workflow,
            "actions/upload-artifact",
            UPLOAD_ARTIFACT_ACTION,
            context,
        )
        workflow = workflow_job_named(full_workflow, job_name, context)
        manifest_upload = workflow_step_named(
            workflow, "Upload verified Kubernetes manifest evidence", context
        )
        cluster_upload = workflow_step_named(
            workflow, "Upload verified Kubernetes cluster admission evidence", context
        )

        require_count(workflow, KUBERNETES_GATE_COMMAND, 1, context)
        require_count(workflow, KUBERNETES_CLUSTER_GATE_COMMAND, 1, context)
        require_count(workflow, KUBERNETES_TOOL_CACHE_ACTION, expected_tool_cache_actions, context)
        require_count(workflow, KUBERNETES_TOOL_CACHE_ENV, 1, context)
        require_count(workflow, KUBERNETES_ARTIFACT_ATTEMPT_ENV, 3, context)
        require_count(workflow, KUBERNETES_ARTIFACT_FINALIZE_COMMAND, 1, context)
        require_count(workflow, KUBERNETES_CLUSTER_ARTIFACT_ATTEMPT_ENV, 3, context)
        require_count(workflow, KUBERNETES_CLUSTER_ARTIFACT_FINALIZE_COMMAND, 1, context)
        if expected_tool_cache_actions:
            require(workflow, "continue-on-error: true", context)
        else:
            reject(workflow, "actions/cache@", context)
        require(workflow, "id: kubernetes_artifact_upload_contract", context)
        require(
            manifest_upload,
            "if: always() && steps.kubernetes_artifact_upload_contract.outcome == 'success'",
            context,
        )
        require(
            workflow,
            "id: kubernetes_cluster_admission_artifact_upload_contract",
            context,
        )
        require(cluster_upload, KUBERNETES_CLUSTER_ARTIFACT_UPLOAD_CONDITION, context)
        require_count(
            workflow,
            "${{ github.run_id }}-${{ github.run_attempt }}-${{ github.job }}-cluster-admission",
            2,
            context,
        )
        require(cluster_upload, cluster_artifact_name, context)
        for upload_step, artifact_path in (
            (manifest_upload, "artifacts/kubernetes/"),
            (cluster_upload, "artifacts/kubernetes-cluster-admission/"),
        ):
            require_count(upload_step, UPLOAD_ARTIFACT_ACTION, 1, context)
            require_count(upload_step, "if-no-files-found: error", 1, context)
            require_count(upload_step, "include-hidden-files: false", 1, context)
            require_count(upload_step, artifact_path, 1, context)

        if expected_tool_cache_actions:
            require_before(workflow, SHELL_LINT_COMMAND, KUBERNETES_TOOL_CACHE_ACTION, context)
            require_before(workflow, KUBERNETES_TOOL_CACHE_ACTION, KUBERNETES_GATE_COMMAND, context)
            require_before(workflow, KUBERNETES_GATE_COMMAND, FULL_DOTNET_TEST_STEP, context)
        require_before(workflow, KUBERNETES_TOOL_CACHE_ENV, KUBERNETES_GATE_COMMAND, context)
        require_before(workflow, KUBERNETES_GATE_COMMAND, KUBERNETES_ARTIFACT_FINALIZE_COMMAND, context)
        require_before(workflow, KUBERNETES_ARTIFACT_FINALIZE_COMMAND, KUBERNETES_CLUSTER_GATE_COMMAND, context)
        require_before(
            workflow,
            KUBERNETES_CLUSTER_GATE_COMMAND,
            KUBERNETES_CLUSTER_ARTIFACT_FINALIZE_COMMAND,
            context,
        )
        require_before(
            workflow,
            KUBERNETES_CLUSTER_ARTIFACT_FINALIZE_COMMAND,
            "Upload verified Kubernetes cluster admission evidence",
            context,
        )
        require_before(
            workflow,
            KUBERNETES_ARTIFACT_FINALIZE_COMMAND,
            "Upload verified Kubernetes manifest evidence",
            context,
        )

    attributes = sources["attributes"]
    require(attributes, "*.sh text eol=lf", ".gitattributes")
    require(attributes, "*.ps1 text eol=lf", ".gitattributes")
    require(attributes, "*.yml text eol=lf", ".gitattributes")
    require(attributes, "*.yaml text eol=lf", ".gitattributes")


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("repository_root", type=Path, nargs="?", default=Path("."))
    args = parser.parse_args()
    try:
        validate(args.repository_root.resolve())
    except (OSError, UnicodeError, ValueError) as exc:
        print(f"Kubernetes production contract failed: {exc}", file=sys.stderr)
        return 1
    print("Kubernetes production security and deployment contract passed.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
