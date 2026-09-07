#!/usr/bin/env python3
"""Fail-closed static production contract for submission admission control operations."""

from __future__ import annotations

import argparse
import re
import sys
from pathlib import Path

CONFIGMAP = "deploy/kubernetes/configmap.yaml"
SECRET_EXAMPLE = "deploy/kubernetes/secret.example.yaml"
OPERATION_JOB = "deploy/kubernetes/operations/submission-admission-control-job.yaml"
KUSTOMIZATION = "deploy/kubernetes/kustomization.yaml"
PRODUCTION_WORKFLOW = ".github/workflows/production-ci.yml"
RELEASE_VALIDATOR = "tools/ci/validate_release_production_gate.py"
OPERATOR_SECRET = "coding-agent-submission-admission-operator-secrets"
DOCKER_TLS_SECRET = "coding-agent-docker-client-tls-v0000"
LEGACY_DOCKER_TLS_SECRET = "coding-agent-docker-client-tls"
SQL_TOOLING_IMAGE = (
    "mcr.microsoft.com/mssql/server:2022-CU26-ubuntu-22.04@"
    "sha256:ba4c8329f48fb8f02e1416be6a930ebfd71268caee78aa985f3af4315e457c89"
)
EXPECTED_VERSION_PLACEHOLDER = "REPLACE_WITH_CURRENT_POSITIVE_VERSION"
TICKET_HASH_PLACEHOLDER = "REPLACE_WITH_64_LOWERCASE_HEX_CHANGE_TICKET"
ACTOR_HASH_PLACEHOLDER = "REPLACE_WITH_64_LOWERCASE_HEX_ACTOR"
HASH64 = re.compile(r"[0-9a-f]{64}", re.ASCII)
POSITIVE_VERSION = re.compile(r"[1-9][0-9]{0,17}", re.ASCII)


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
        fail(
            f"{context} must contain {expected} occurrence(s) of {fragment!r}; "
            f"observed {observed}."
        )


def require_before(source: str, first: str, second: str, context: str) -> None:
    first_index = source.find(first)
    second_index = source.find(second)
    if first_index < 0 or second_index < 0:
        fail(f"{context} is missing required ordering fragments.")
    if first_index >= second_index:
        fail(f"{context} must place {first!r} before {second!r}.")


def read(root: Path, relative: str) -> str:
    path = root / relative
    if not path.is_file():
        fail(f"required submission-admission production-contract file is missing: {relative}")
    return path.read_text(encoding="utf-8")


def document_named(source: str, name: str, context: str) -> str:
    documents = re.split(r"(?m)^---\s*$", source)
    matches = [
        document
        for document in documents
        if re.search(rf"(?m)^  name:\s*{re.escape(name)}\s*$", document)
    ]
    if len(matches) != 1:
        fail(f"{context} must contain exactly one document named {name!r}; observed {len(matches)}.")
    return matches[0]


def validate_configmap(source: str) -> None:
    context = "submission admission API ConfigMap"
    api = document_named(source, "coding-agent-api-config", context)
    expected = {
        "AgentSubmissionAdmission__Provider": "SqlServer",
        "AgentSubmissionAdmission__Mode": "Frozen",
        "AgentSubmissionAdmission__CacheTtlMilliseconds": '"2000"',
        "AgentSubmissionAdmission__QueryTimeoutSeconds": '"3"',
        "AgentSubmissionAdmission__RetryAfterSeconds": '"30"',
        "AgentSubmissionAdmission__MaxFutureClockSkewSeconds": '"30"',
    }
    for key, value in expected.items():
        require_count(source, f"  {key}: {value}", 1, context)
        require(api, f"  {key}: {value}", context)

    reject(api, "AgentSubmissionAdmission__Provider: Configuration", context)
    reject(api, "AgentSubmissionAdmission__Mode: Open", context)


def validate_operator_secret(source: str) -> None:
    context = "submission admission operator Secret example"
    operator = document_named(source, OPERATOR_SECRET, context)
    require(operator, "apiVersion: v1", context)
    require(operator, "kind: Secret", context)
    require(operator, "type: Opaque", context)
    require(operator, "stringData:", context)
    require(
        operator,
        "  sqlserver-submission-operator-user: coding_agent_submission_operator_user",
        context,
    )
    require(
        operator,
        "  sqlserver-submission-operator-password: REPLACE_WITH_SUBMISSION_OPERATOR_PASSWORD",
        context,
    )

    string_data = operator.split("stringData:\n", 1)[1]
    observed_keys = set(re.findall(r"(?m)^  ([a-z0-9-]+):", string_data))
    expected_keys = {
        "sqlserver-submission-operator-user",
        "sqlserver-submission-operator-password",
    }
    if observed_keys != expected_keys:
        fail(
            f"{context} must contain exactly the dedicated operator username/password keys; "
            f"observed {sorted(observed_keys)}."
        )

    for forbidden in (
        "coding-agent-api-secrets",
        "coding-agent-worker-secrets",
        "coding-agent-migration-secrets",
        "agent-api-key",
        "openai-api-key",
        "sqlserver-api-connection-string",
        "sqlserver-worker-connection-string",
        "sqlserver-migration-user",
        "sqlserver-migration-password",
    ):
        reject(operator, forbidden, context)


def validate_operation_manifest(source: str) -> None:
    operation_context = "submission admission operation Job"
    network_context = "submission admission SQL egress NetworkPolicy"
    job = document_named(source, "coding-agent-submission-admission-control", operation_context)
    network = document_named(
        source,
        "allow-submission-admission-control-sql-egress",
        network_context,
    )

    require(job, "apiVersion: batch/v1", operation_context)
    require(job, "kind: Job", operation_context)

    expected_failure_policy = (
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
    require_count(job, expected_failure_policy, 1, operation_context)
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
        require_count(job, fragment, expected, operation_context)
    require_before(job, "      - action: FailJob", "      - action: Ignore", operation_context)
    require_before(job, "  ttlSecondsAfterFinished:", "  podFailurePolicy:", operation_context)
    require_before(job, "  podFailurePolicy:", "  template:", operation_context)
    for forbidden_action in ("Count", "FailIndex"):
        reject(job, f"      - action: {forbidden_action}", operation_context)
    reject(job, "  podReplacementPolicy: TerminatingOrFailed", operation_context)

    static_validation_exit_codes = re.findall(r"(?m)^\s+exit ([0-9]+)\s*$", job)
    if static_validation_exit_codes != ["64", "64", "64"]:
        fail(
            f"{operation_context} must expose exactly three static operator-validation exits as 64; "
            f"observed {static_validation_exit_codes}."
        )

    require_count(job, "          image: ", 1, operation_context)
    require(job, f"          image: {SQL_TOOLING_IMAGE}", operation_context)
    reject(job, ":latest", operation_context)
    reject(job, "imagePullPolicy: Always", operation_context)

    for fragment in (
        "      serviceAccountName: default",
        "      automountServiceAccountToken: false",
        "      enableServiceLinks: false",
        "      restartPolicy: Never",
        "        runAsNonRoot: true",
        "        runAsUser: 10001",
        "        runAsGroup: 10001",
        "        seccompProfile:\n          type: RuntimeDefault",
        "            allowPrivilegeEscalation: false",
        "            readOnlyRootFilesystem: true",
        '              drop: ["ALL"]',
    ):
        require(job, fragment, operation_context)

    for forbidden in (
        "automountServiceAccountToken: true",
        "runAsNonRoot: false",
        "allowPrivilegeEscalation: true",
        "readOnlyRootFilesystem: false",
        "privileged: true",
        "hostNetwork: true",
        "hostPID: true",
        "hostIPC: true",
        "hostPath:",
        "procMount: Unmasked",
        "seccompProfile:\n          type: Unconfined",
        "coding-agent-api-secrets",
        "coding-agent-worker-secrets",
        "coding-agent-migration-secrets",
        DOCKER_TLS_SECRET,
        LEGACY_DOCKER_TLS_SECRET,
    ):
        reject(job, forbidden, operation_context)

    defaults = (
        ("ADMISSION_MODE", "Frozen"),
        ("EXPECTED_VERSION", EXPECTED_VERSION_PLACEHOLDER),
        ("CHANGE_TICKET_SHA256", TICKET_HASH_PLACEHOLDER),
        ("ACTOR_SHA256", ACTOR_HASH_PLACEHOLDER),
    )
    for name, value in defaults:
        require_count(job, f"            - name: {name}\n              value: {value}", 1, operation_context)

    if POSITIVE_VERSION.fullmatch(EXPECTED_VERSION_PLACEHOLDER):
        fail("EXPECTED_VERSION placeholder must remain invalid until an operator customizes it.")
    for placeholder in (TICKET_HASH_PLACEHOLDER, ACTOR_HASH_PLACEHOLDER):
        if HASH64.fullmatch(placeholder):
            fail("operator hash placeholders must remain invalid until an operator customizes them.")

    for fragment in (
        'case "${ADMISSION_MODE}" in',
        "Frozen) new_mode=1 ;;",
        "Open) new_mode=0 ;;",
        '[[ ! "${EXPECTED_VERSION}" =~ ^[1-9][0-9]{0,17}$ ]]',
        "for variable_name in CHANGE_TICKET_SHA256 ACTOR_SHA256; do",
        '[[ ! "${value}" =~ ^[0-9a-f]{64}$ ]]',
        "EXEC agent.SetAgentSubmissionAdmissionMode",
        "@ExpectedVersion = ${EXPECTED_VERSION}",
        "@NewMode = ${new_mode}",
        "@ChangeTicketSha256 = '${CHANGE_TICKET_SHA256}'",
        "@ActorSha256 = '${ACTOR_SHA256}'",
        "-N \\",
        "-l 15 \\",
        "-t 30 \\",
        "-b \\",
        "-V 16 \\",
    ):
        require(job, fragment, operation_context)

    require_count(job, f"                  name: {OPERATOR_SECRET}", 2, operation_context)
    require(job, "                  key: sqlserver-submission-operator-user", operation_context)
    require(job, "                  key: sqlserver-submission-operator-password", operation_context)
    if re.search(r"(?i)\b(?:insert|update|delete|merge|truncate)\b", job):
        fail(f"{operation_context} must call the CAS procedure and must not contain direct DML.")

    require(network, "apiVersion: networking.k8s.io/v1", network_context)
    require(network, "kind: NetworkPolicy", network_context)
    require(network, "      app.kubernetes.io/name: coding-agent-submission-admission-control", network_context)
    require(network, "      app.kubernetes.io/component: operations", network_context)
    require(network, "    - Egress", network_context)
    require_count(network, "    - to:", 2, network_context)
    require_count(network, "          port: 53", 2, network_context)
    require_count(network, "          port: 1433", 1, network_context)
    require_count(network, "            cidr: 192.0.2.0/24", 1, network_context)

    observed_ports = re.findall(r"(?m)^\s+port:\s*([0-9]+)\s*$", network)
    if observed_ports != ["53", "53", "1433"]:
        fail(f"{network_context} must expose only DNS and SQL Server ports; observed {observed_ports}.")
    for forbidden in (
        "cidr: 0.0.0.0/0",
        "except:",
        "port: 443",
        "port: 2376",
        "port: 8080",
        "ingress:",
    ):
        reject(network, forbidden, network_context)


def validate_gate_integration(workflow: str, release_validator: str) -> None:
    workflow_context = "production CI submission admission contract"
    step_name = "Validate submission admission control production contract"
    command = "run: python3 tools/ci/validate_submission_admission_control.py ."
    require_count(workflow, f"      - name: {step_name}", 1, workflow_context)
    require_count(workflow, f"        {command}", 1, workflow_context)
    require_before(
        workflow,
        'run: python3 -m unittest discover -s tools/ci/tests -p "test_*.py"',
        f"      - name: {step_name}",
        workflow_context,
    )
    require_before(
        workflow,
        f"      - name: {step_name}",
        "      - name: Validate release pushed-digest production-gate contract",
        workflow_context,
    )

    release_context = "release production-gate submission admission integration"
    for fragment in (
        'SUBMISSION_ADMISSION_VALIDATOR = "validate_submission_admission_control.py"',
        "def validate_submission_admission_control_contract(root: Path) -> None:",
        "validator.validate(root)",
        "validate_submission_admission_control_contract(args.workflow.resolve().parents[2])",
    ):
        require(release_validator, fragment, release_context)
    require_before(
        release_validator,
        "validate(workflow)",
        "validate_submission_admission_control_contract(args.workflow.resolve().parents[2])",
        release_context,
    )


def validate(root: Path) -> None:
    configmap = read(root, CONFIGMAP)
    secret_example = read(root, SECRET_EXAMPLE)
    operation = read(root, OPERATION_JOB)
    kustomization = read(root, KUSTOMIZATION)
    workflow = read(root, PRODUCTION_WORKFLOW)
    release_validator = read(root, RELEASE_VALIDATOR)

    validate_configmap(configmap)
    validate_operator_secret(secret_example)
    validate_operation_manifest(operation)

    reject(kustomization, OPERATION_JOB, "base kustomization")
    reject(
        kustomization,
        "operations/submission-admission-control-job.yaml",
        "base kustomization",
    )
    validate_gate_integration(workflow, release_validator)


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("root", nargs="?", type=Path, default=Path("."))
    args = parser.parse_args()
    try:
        validate(args.root.resolve())
        print("Submission admission control production contract passed.")
        return 0
    except (OSError, ValueError) as error:
        print(f"Submission admission control production contract failed: {error}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
