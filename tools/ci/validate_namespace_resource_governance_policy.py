#!/usr/bin/env python3
"""Fail-closed namespace resource, object-count, and service-exposure governance contract."""

from __future__ import annotations

import argparse
import json
import re
import sys
from decimal import Decimal
from pathlib import Path
from typing import Any

POLICY_PATH = "deploy/kubernetes/namespace-resource-governance-policy.json"
MANIFEST_PATH = "deploy/kubernetes/namespace-resource-governance.yaml"
KUSTOMIZATION_PATH = "deploy/kubernetes/kustomization.yaml"
PVC_PATH = "deploy/kubernetes/persistent-volume-claims.yaml"
SERVICES_PATH = "deploy/kubernetes/services.yaml"
README_PATH = "README.md"
DEPLOYMENT_DOC_PATH = "docs/production-deployment.md"
RUNBOOK_PATH = "docs/operations-runbook.md"
REFERENCE_PATH = "docs/production-agent-reference-review.md"
WORKFLOWS = (".github/workflows/production-ci.yml", ".github/workflows/release-image.yml")
VALIDATOR_COMMAND = "python3 tools/ci/validate_namespace_resource_governance_policy.py ."
RESOURCE_KEYS = ("cpu", "memory", "ephemeral-storage")

EXPECTED_HARD = {
    "count/pods": "8", "requests.cpu": "4", "requests.memory": "6Gi",
    "requests.ephemeral-storage": "4Gi", "limits.cpu": "12", "limits.memory": "18Gi",
    "limits.ephemeral-storage": "8Gi", "requests.storage": "400Gi",
    "count/persistentvolumeclaims": "2", "count/configmaps": "12", "count/secrets": "32",
    "count/serviceaccounts": "6", "count/services": "6", "count/deployments.apps": "4",
    "count/replicasets.apps": "16", "count/jobs.batch": "4",
    "count/networkpolicies.networking.k8s.io": "12", "count/resourcequotas": "1",
    "count/limitranges": "1", "services.loadbalancers": "0", "services.nodeports": "0",
}
EXPECTED_LIMITS = [
    {
        "type": "Container",
        "defaultRequest": {"cpu": "100m", "memory": "128Mi", "ephemeral-storage": "128Mi"},
        "default": {"cpu": "500m", "memory": "512Mi", "ephemeral-storage": "512Mi"},
        "min": {"cpu": "10m", "memory": "16Mi", "ephemeral-storage": "1Mi"},
        "max": {"cpu": "4", "memory": "8Gi", "ephemeral-storage": "2Gi"},
        "maxLimitRequestRatio": {"cpu": "16", "memory": "4", "ephemeral-storage": "16"},
    },
    {"type": "Pod", "max": {"cpu": "4", "memory": "8Gi", "ephemeral-storage": "2Gi"}},
    {"type": "PersistentVolumeClaim", "min": {"storage": "1Gi"}, "max": {"storage": "200Gi"}},
]
EXPECTED_PEAK_WORKLOADS = [
    {"manifest": "deploy/kubernetes/api-deployment.yaml", "kind": "Deployment", "name": "coding-agent-api", "peakReplicas": 3},
    {"manifest": "deploy/kubernetes/worker-deployment.yaml", "kind": "Deployment", "name": "coding-agent-worker", "peakReplicas": 1},
    {"manifest": "deploy/kubernetes/sql-migration-job.yaml", "kind": "Job", "name": "coding-agent-sql-migration", "peakReplicas": 1},
]
EXPECTED_MANIFEST = '''apiVersion: v1
kind: ResourceQuota
metadata:
  name: coding-agent-namespace-budget
  namespace: coding-agent-system
  labels:
    app.kubernetes.io/name: coding-agent
    app.kubernetes.io/component: namespace-governance
spec:
  hard:
    count/pods: "8"
    requests.cpu: "4"
    requests.memory: 6Gi
    requests.ephemeral-storage: 4Gi
    limits.cpu: "12"
    limits.memory: 18Gi
    limits.ephemeral-storage: 8Gi
    requests.storage: 400Gi
    count/persistentvolumeclaims: "2"
    count/configmaps: "12"
    count/secrets: "32"
    count/serviceaccounts: "6"
    count/services: "6"
    count/deployments.apps: "4"
    count/replicasets.apps: "16"
    count/jobs.batch: "4"
    count/networkpolicies.networking.k8s.io: "12"
    count/resourcequotas: "1"
    count/limitranges: "1"
    services.loadbalancers: "0"
    services.nodeports: "0"
---
apiVersion: v1
kind: LimitRange
metadata:
  name: coding-agent-container-boundaries
  namespace: coding-agent-system
  labels:
    app.kubernetes.io/name: coding-agent
    app.kubernetes.io/component: namespace-governance
spec:
  limits:
    - type: Container
      defaultRequest:
        cpu: 100m
        memory: 128Mi
        ephemeral-storage: 128Mi
      default:
        cpu: 500m
        memory: 512Mi
        ephemeral-storage: 512Mi
      min:
        cpu: 10m
        memory: 16Mi
        ephemeral-storage: 1Mi
      max:
        cpu: "4"
        memory: 8Gi
        ephemeral-storage: 2Gi
      maxLimitRequestRatio:
        cpu: "16"
        memory: "4"
        ephemeral-storage: "16"
    - type: Pod
      max:
        cpu: "4"
        memory: 8Gi
        ephemeral-storage: 2Gi
    - type: PersistentVolumeClaim
      min:
        storage: 1Gi
      max:
        storage: 200Gi
'''


def fail(message: str) -> None:
    raise ValueError(message)


def read(root: Path, relative: str) -> str:
    return (root / relative).read_text(encoding="utf-8")


def require_equal(actual: Any, expected: Any, context: str) -> None:
    if actual != expected:
        fail(f"{context} must equal {expected!r}; found {actual!r}.")


def require_exact_keys(value: dict[str, Any], expected: set[str], context: str) -> None:
    if set(value) != expected:
        fail(f"{context} keys must equal {sorted(expected)!r}; found {sorted(value)!r}.")


def require_object(value: Any, context: str) -> dict[str, Any]:
    if not isinstance(value, dict):
        fail(f"{context} must be an object.")
    return value


def require_list(value: Any, context: str) -> list[Any]:
    if not isinstance(value, list):
        fail(f"{context} must be a list.")
    return value


def reject_duplicate_pairs(pairs: list[tuple[str, Any]]) -> dict[str, Any]:
    result: dict[str, Any] = {}
    for key, value in pairs:
        if key in result:
            fail(f"policy contains duplicate property {key!r}.")
        result[key] = value
    return result


def parse_policy(text: str) -> dict[str, Any]:
    try:
        value = json.loads(text, object_pairs_hook=reject_duplicate_pairs)
    except json.JSONDecodeError as error:
        fail(f"policy must be strict JSON: {error}")
    return require_object(value, "policy")


def unquote(value: str) -> str:
    value = value.strip()
    if len(value) >= 2 and value[0] == value[-1] and value[0] in ('"', "'"):
        return value[1:-1]
    return value


def parse_quantity(value: str, resource: str) -> Decimal:
    value = unquote(value)
    if resource == "cpu":
        match = re.fullmatch(r"([0-9]+(?:\.[0-9]+)?)(m)?", value)
        if not match:
            fail(f"unsupported CPU quantity {value!r}.")
        amount = Decimal(match.group(1))
        return amount / Decimal(1000) if match.group(2) else amount
    match = re.fullmatch(r"([0-9]+(?:\.[0-9]+)?)(Ki|Mi|Gi|Ti)?", value)
    if not match:
        fail(f"unsupported storage quantity {value!r}.")
    amount = Decimal(match.group(1))
    scale = {None: 1, "Ki": 1024, "Mi": 1024**2, "Gi": 1024**3, "Ti": 1024**4}[match.group(2)]
    return amount * Decimal(scale)


def parse_container_list(text: str, relative: str, section_name: str) -> list[dict[str, Any]]:
    lines = text.splitlines()
    headers = [index for index, line in enumerate(lines) if re.fullmatch(rf"(\s*){section_name}:", line)]
    if len(headers) != 1:
        fail(f"{relative} must contain exactly one {section_name} section; found {len(headers)}.")
    header = headers[0]
    header_indent = len(lines[header]) - len(lines[header].lstrip())
    item_indent = header_indent + 2
    boundaries: list[int] = []
    end = len(lines)
    for index in range(header + 1, len(lines)):
        stripped = lines[index].strip()
        if not stripped or stripped.startswith("#"):
            continue
        indent = len(lines[index]) - len(lines[index].lstrip())
        if indent <= header_indent:
            end = index
            break
        if indent == item_indent and re.match(r"- name:\s*", stripped):
            boundaries.append(index)
    if not boundaries:
        fail(f"{relative} {section_name} must not be empty.")
    containers: list[dict[str, Any]] = []
    for position, start in enumerate(boundaries):
        stop = boundaries[position + 1] if position + 1 < len(boundaries) else end
        name_match = re.fullmatch(r"\s*- name:\s*(\S+)\s*", lines[start])
        if name_match is None:
            fail(f"{relative} has malformed {section_name} container name at line {start + 1}.")
        name = unquote(name_match.group(1))
        block = lines[start:stop]
        child_indent = item_indent + 2
        restart = None
        resources_index = None
        for offset, line in enumerate(block):
            indent = len(line) - len(line.lstrip())
            stripped = line.strip()
            if indent == child_indent and stripped.startswith("restartPolicy:"):
                restart = unquote(stripped.split(":", 1)[1])
            if indent == child_indent and stripped == "resources:":
                if resources_index is not None:
                    fail(f"{relative} {section_name}/{name} has duplicate resources blocks.")
                resources_index = offset
        if resources_index is None:
            fail(f"{relative} {section_name}/{name} must declare explicit requests and limits.")
        resources_indent = child_indent
        parsed: dict[str, dict[str, str]] = {}
        for category in ("requests", "limits"):
            category_indexes = [
                i for i, line in enumerate(block)
                if i > resources_index
                and len(line) - len(line.lstrip()) == resources_indent + 2
                and line.strip() == f"{category}:"
            ]
            if len(category_indexes) != 1:
                fail(f"{relative} {section_name}/{name} must declare exactly one resources.{category} map.")
            category_index = category_indexes[0]
            values: dict[str, str] = {}
            for line in block[category_index + 1:]:
                stripped = line.strip()
                if not stripped or stripped.startswith("#"):
                    continue
                indent = len(line) - len(line.lstrip())
                if indent <= resources_indent + 2:
                    break
                if indent == resources_indent + 4:
                    key, separator, scalar = stripped.partition(":")
                    if not separator or not scalar.strip() or key in values:
                        fail(f"{relative} {section_name}/{name} has malformed resources.{category}.")
                    values[key] = unquote(scalar)
            if set(values) != set(RESOURCE_KEYS):
                fail(
                    f"{relative} {section_name}/{name} resources.{category} keys must equal "
                    f"{list(RESOURCE_KEYS)!r}; found {sorted(values)!r}."
                )
            for resource, scalar in values.items():
                if parse_quantity(scalar, resource) <= 0:
                    fail(f"{relative} {section_name}/{name} resources.{category}.{resource} must be positive.")
            parsed[category] = values
        containers.append({"name": name, "restartable": restart == "Always", **parsed})
    return containers


def add_profiles(left: dict[str, Decimal], right: dict[str, Decimal]) -> dict[str, Decimal]:
    return {key: left[key] + right[key] for key in RESOURCE_KEYS}


def max_profiles(left: dict[str, Decimal], right: dict[str, Decimal]) -> dict[str, Decimal]:
    return {key: max(left[key], right[key]) for key in RESOURCE_KEYS}


def container_profile(container: dict[str, Any], category: str) -> dict[str, Decimal]:
    return {key: parse_quantity(container[category][key], key) for key in RESOURCE_KEYS}


def effective_pod_profile(text: str, relative: str, category: str) -> dict[str, Decimal]:
    init_containers = parse_container_list(text, relative, "initContainers")
    app_containers = parse_container_list(text, relative, "containers")
    zero = {key: Decimal(0) for key in RESOURCE_KEYS}
    sidecars = zero.copy()
    effective_init = zero.copy()
    for container in init_containers:
        current = container_profile(container, category)
        if container["restartable"]:
            sidecars = add_profiles(sidecars, current)
            candidate = sidecars
        else:
            candidate = add_profiles(sidecars, current)
        effective_init = max_profiles(effective_init, candidate)
    steady = sidecars.copy()
    for container in app_containers:
        steady = add_profiles(steady, container_profile(container, category))
    return max_profiles(effective_init, steady)


def validate_workload_boundaries(text: str, relative: str) -> None:
    container_rule = EXPECTED_LIMITS[0]
    pod_rule = EXPECTED_LIMITS[1]
    for section_name in ("initContainers", "containers"):
        for container in parse_container_list(text, relative, section_name):
            for resource in RESOURCE_KEYS:
                request = parse_quantity(container["requests"][resource], resource)
                limit = parse_quantity(container["limits"][resource], resource)
                minimum = parse_quantity(container_rule["min"][resource], resource)
                maximum = parse_quantity(container_rule["max"][resource], resource)
                ratio = Decimal(container_rule["maxLimitRequestRatio"][resource])
                if request < minimum:
                    fail(f"{relative} {section_name}/{container['name']} request for {resource} is below LimitRange min.")
                if limit > maximum:
                    fail(f"{relative} {section_name}/{container['name']} limit for {resource} exceeds LimitRange max.")
                if limit < request:
                    fail(f"{relative} {section_name}/{container['name']} limit for {resource} is below its request.")
                if limit / request > ratio:
                    fail(f"{relative} {section_name}/{container['name']} {resource} limit/request ratio exceeds LimitRange max.")
    for category in ("requests", "limits"):
        profile = effective_pod_profile(text, relative, category)
        for resource in RESOURCE_KEYS:
            maximum = parse_quantity(pod_rule["max"][resource], resource)
            if profile[resource] > maximum:
                fail(f"{relative} effective Pod {category}.{resource} exceeds LimitRange Pod max.")


def validate(root: Path) -> None:
    policy = parse_policy(read(root, POLICY_PATH))
    require_exact_keys(policy, {
        "schema", "policyId", "reviewedAsOf", "namespace", "resourceQuota", "limitRange",
        "capacityModel", "exposureControls", "liveAcceptance", "interpretationConstraints",
    }, "policy")
    require_equal(policy["schema"], "coding-agent-kubernetes-namespace-resource-governance-policy/v1", "policy schema")
    require_equal(policy["policyId"], "namespace-bounded-capacity-and-exposure-fail-closed", "policy id")
    require_equal(policy["reviewedAsOf"], "2026-09-01", "policy review date")
    require_equal(policy["namespace"], "coding-agent-system", "policy namespace")

    quota = require_object(policy["resourceQuota"], "resource quota")
    require_exact_keys(quota, {"apiVersion", "kind", "name", "hard"}, "resource quota")
    require_equal({key: quota[key] for key in ("apiVersion", "kind", "name")}, {
        "apiVersion": "v1", "kind": "ResourceQuota", "name": "coding-agent-namespace-budget",
    }, "resource quota identity")
    require_equal(require_object(quota["hard"], "resource quota hard"), EXPECTED_HARD, "resource quota hard")

    limit_range = require_object(policy["limitRange"], "limit range")
    require_exact_keys(limit_range, {"apiVersion", "kind", "name", "limits"}, "limit range")
    require_equal({key: limit_range[key] for key in ("apiVersion", "kind", "name")}, {
        "apiVersion": "v1", "kind": "LimitRange", "name": "coding-agent-container-boundaries",
    }, "limit range identity")
    require_equal(require_list(limit_range["limits"], "limit range limits"), EXPECTED_LIMITS, "limit range limits")

    capacity = require_object(policy["capacityModel"], "capacity model")
    require_exact_keys(capacity, {
        "minimumAggregateHeadroomPercent", "minimumPodHeadroom", "requiredResourceKeys",
        "peakWorkloads", "workspaceClaim",
    }, "capacity model")
    require_equal(capacity["minimumAggregateHeadroomPercent"], 10, "capacity minimum headroom")
    require_equal(capacity["minimumPodHeadroom"], 3, "capacity minimum pod headroom")
    require_equal(capacity["requiredResourceKeys"], list(RESOURCE_KEYS), "capacity resource keys")
    workloads = require_list(capacity["peakWorkloads"], "capacity peak workloads")
    require_equal(workloads, EXPECTED_PEAK_WORKLOADS, "capacity peak workloads")
    claim = require_object(capacity["workspaceClaim"], "workspace claim")
    require_equal(claim, {
        "manifest": PVC_PATH, "name": "coding-agent-workspace", "request": "200Gi", "maximumConcurrentClaims": 2,
    }, "workspace claim")

    exposure = require_object(policy["exposureControls"], "exposure controls")
    require_equal(exposure, {
        "forbiddenServiceTypes": ["LoadBalancer", "NodePort"], "reviewedServiceType": "ClusterIP",
        "quotaKeys": ["services.loadbalancers", "services.nodeports"],
    }, "exposure controls")

    live = require_object(policy["liveAcceptance"], "live acceptance")
    require_exact_keys(live, {"required", "syntheticOrRepositoryEvidenceIsProductionAcceptance", "requiredScenarios", "requiredEvidence"}, "live acceptance")
    require_equal(live["required"], True, "live acceptance required")
    require_equal(live["syntheticOrRepositoryEvidenceIsProductionAcceptance"], False, "repository evidence authority")
    required_scenarios = {
        "resourcequota-and-limitrange-admission-enforced-by-real-apiserver",
        "api-three-pod-rolling-surge-admitted-with-reviewed-headroom",
        "worker-and-migration-concurrent-peak-admitted",
        "workspace-pvc-replacement-with-two-claims-admitted",
        "secret-two-generation-rotation-admitted",
        "nodeport-and-loadbalancer-service-creation-denied",
        "quota-exhaustion-denies-new-object-without-quota-bypass",
        "platform-injected-quota-or-limitrange-conflict-detected",
    }
    scenarios = require_list(live["requiredScenarios"], "live scenarios")
    if len(scenarios) != len(set(scenarios)) or set(scenarios) != required_scenarios:
        fail("live scenarios must equal the reviewed namespace-governance acceptance set.")
    evidence = require_list(live["requiredEvidence"], "live evidence")
    required_evidence = {
        "cluster-uid-and-kubernetes-version", "namespace-uid-and-resourcequota-status-hard-used",
        "limitrange-admission-observed-object", "deployment-revision-pod-uid-node-zone-and-image-digest",
        "scheduler-and-apiserver-admission-events", "pvc-uid-storageclass-capacity-and-access-mode",
        "secret-generation-count-with-values-redacted", "denied-service-and-quota-exhaustion-api-responses",
    }
    if len(evidence) != len(set(evidence)) or set(evidence) != required_evidence:
        fail("live evidence must equal the reviewed namespace-governance evidence set.")

    constraints = require_list(policy["interpretationConstraints"], "interpretation constraints")
    required_constraint_fragments = (
        "does not prove node", "must keep explicit requests and limits", "must fail closed",
        "must be detected", "not live production acceptance",
        "repository/local contract passed; live production acceptance pending",
    )
    for fragment in required_constraint_fragments:
        if not any(isinstance(item, str) and fragment in item for item in constraints):
            fail(f"interpretation constraints must retain {fragment!r}.")

    manifest = read(root, MANIFEST_PATH)
    require_equal(manifest, EXPECTED_MANIFEST, "namespace resource governance manifest")
    kustomization = read(root, KUSTOMIZATION_PATH)
    inclusion = "  - namespace.yaml\n  - namespace-resource-governance.yaml\n"
    if kustomization.count("  - namespace-resource-governance.yaml\n") != 1 or inclusion not in kustomization:
        fail("kustomization must include namespace-resource-governance.yaml exactly once immediately after namespace.yaml.")

    totals = {
        category: {key: Decimal(0) for key in RESOURCE_KEYS}
        for category in ("requests", "limits")
    }
    peak_pods = 0
    for workload in workloads:
        relative = workload["manifest"]
        workload_text = read(root, relative)
        for identity in (f"kind: {workload['kind']}", f"  name: {workload['name']}"):
            if identity not in workload_text:
                fail(f"{relative} must retain workload identity {identity!r}.")
        replicas = workload["peakReplicas"]
        peak_pods += replicas
        validate_workload_boundaries(workload_text, relative)
        for category in ("requests", "limits"):
            profile = effective_pod_profile(workload_text, relative, category)
            for key in RESOURCE_KEYS:
                totals[category][key] += profile[key] * Decimal(replicas)

    headroom_multiplier = Decimal(100 + capacity["minimumAggregateHeadroomPercent"]) / Decimal(100)
    for category in ("requests", "limits"):
        for resource in RESOURCE_KEYS:
            quota_key = f"{category}.{resource}"
            available = parse_quantity(EXPECTED_HARD[quota_key], resource)
            required = totals[category][resource] * headroom_multiplier
            if available < required:
                fail(
                    f"resource quota {quota_key} lacks the required {capacity['minimumAggregateHeadroomPercent']}% "
                    f"headroom: available={available} required={required}."
                )
    if int(EXPECTED_HARD["count/pods"]) < peak_pods + capacity["minimumPodHeadroom"]:
        fail("resource quota count/pods lacks reviewed peak plus emergency headroom.")

    pvc = read(root, PVC_PATH)
    if pvc.count("      storage: 200Gi\n") != 1 or "  name: coding-agent-workspace\n" not in pvc:
        fail("workspace PVC must retain one explicit 200Gi request.")
    claim_request = parse_quantity(claim["request"], "storage")
    pvc_rule = EXPECTED_LIMITS[2]
    if claim_request < parse_quantity(pvc_rule["min"]["storage"], "storage") or claim_request > parse_quantity(pvc_rule["max"]["storage"], "storage"):
        fail("workspace PVC request must remain within the reviewed LimitRange bounds.")
    requested_storage = claim_request * Decimal(claim["maximumConcurrentClaims"])
    if parse_quantity(EXPECTED_HARD["requests.storage"], "storage") < requested_storage:
        fail("resource quota requests.storage cannot admit the reviewed two-claim replacement window.")
    if int(EXPECTED_HARD["count/persistentvolumeclaims"]) < claim["maximumConcurrentClaims"]:
        fail("resource quota PVC count cannot admit the reviewed replacement window.")

    services = read(root, SERVICES_PATH)
    for forbidden in exposure["forbiddenServiceTypes"]:
        if re.search(rf"^\s*type:\s*{re.escape(forbidden)}\s*$", services, re.MULTILINE):
            fail(f"services manifest must not create a {forbidden} Service.")
    service_documents = [document for document in services.split("\n---\n") if "kind: Service\n" in document]
    if not service_documents or any("  type: ClusterIP\n" not in document for document in service_documents):
        fail("every reviewed Service must explicitly use type ClusterIP.")

    documentation = {
        README_PATH: "## Round 240: Namespace resource governance contract（2026-09-01）",
        DEPLOYMENT_DOC_PATH: "### Round 240：Namespace resource governance contract（2026-09-01）",
        RUNBOOK_PATH: "## 56 Namespace resource quota and limit response",
        REFERENCE_PATH: "### 2.240 Namespace resource governance（Round 240，2026-09-01，星期二）",
    }
    for relative, marker in documentation.items():
        content = read(root, relative)
        if marker not in content:
            fail(f"{relative} must contain {marker!r}.")
        for required in (
            "repository/local contract passed; live production acceptance pending",
            "services.nodeports", "services.loadbalancers", "LimitRange", "ResourceQuota",
        ):
            if required not in content[content.index(marker):]:
                fail(f"{relative} namespace-governance section must contain {required!r}.")

    for workflow in WORKFLOWS:
        content = read(root, workflow)
        if content.count(VALIDATOR_COMMAND) != 1:
            fail(f"workflow {workflow} must run the namespace resource governance validator exactly once.")


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("repository_root", nargs="?", default=".")
    args = parser.parse_args()
    try:
        validate(Path(args.repository_root).resolve())
    except (OSError, ValueError, json.JSONDecodeError) as error:
        print(f"namespace resource governance policy validation failed: {error}", file=sys.stderr)
        return 1
    print("Namespace resource governance policy contract passed.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
