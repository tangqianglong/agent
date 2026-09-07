from __future__ import annotations

import base64
import copy
import datetime as dt
import dataclasses
import hashlib
import importlib.util
import json
import os
import sys
import tempfile
import unittest
from pathlib import Path
from unittest import mock


REPOSITORY_ROOT = Path(__file__).resolve().parents[3]
TOOLS_DIRECTORY = REPOSITORY_ROOT / "tools/ci"
if str(TOOLS_DIRECTORY) not in sys.path:
    sys.path.insert(0, str(TOOLS_DIRECTORY))

VALIDATOR_PATH = TOOLS_DIRECTORY / "validate_kubernetes_target_acceptance.py"
RUNNER_PATH = TOOLS_DIRECTORY / "run_kubernetes_target_acceptance.py"

import kubernetes_network_policy_contract as network_policy_contract

VALIDATOR_SPEC = importlib.util.spec_from_file_location("validate_kubernetes_target_acceptance", VALIDATOR_PATH)
assert VALIDATOR_SPEC is not None and VALIDATOR_SPEC.loader is not None
validator = importlib.util.module_from_spec(VALIDATOR_SPEC)
sys.modules[VALIDATOR_SPEC.name] = validator
VALIDATOR_SPEC.loader.exec_module(validator)

RUNNER_SPEC = importlib.util.spec_from_file_location("run_kubernetes_target_acceptance", RUNNER_PATH)
assert RUNNER_SPEC is not None and RUNNER_SPEC.loader is not None
runner = importlib.util.module_from_spec(RUNNER_SPEC)
sys.modules[RUNNER_SPEC.name] = runner
RUNNER_SPEC.loader.exec_module(runner)


def uid(number: int) -> str:
    return f"00000000-0000-4000-8000-{number:012d}"


TOKEN_NOW = dt.datetime.fromtimestamp(1_900_000_000, tz=dt.timezone.utc)
TOKEN_AUDIENCE = "https://kubernetes.default.svc"
TOKEN_CREDENTIAL_ID = uid(99)


def base64url_json(value: dict[str, object]) -> str:
    content = json.dumps(value, ensure_ascii=False, separators=(",", ":"), sort_keys=True).encode("utf-8")
    return base64.urlsafe_b64encode(content).rstrip(b"=").decode("ascii")


def static_service_account_token(
    *,
    audience: object = TOKEN_AUDIENCE,
    issued_at: int | None = None,
    expires_at: int | None = None,
    credential_id: str = TOKEN_CREDENTIAL_ID,
    subject: str = validator.EXPECTED_ACCEPTANCE_SUBJECT,
    private_claims: dict[str, object] | None = None,
    extra_claims: dict[str, object] | None = None,
    algorithm: str = "RS256",
    token_type: str | None = None,
    extra_header: dict[str, object] | None = None,
) -> str:
    issued_at = int(TOKEN_NOW.timestamp()) if issued_at is None else issued_at
    expires_at = issued_at + runner.MAX_TOKEN_LIFETIME_SECONDS if expires_at is None else expires_at
    payload: dict[str, object] = {
        "aud": audience,
        "exp": expires_at,
        "iat": issued_at,
        "iss": "https://issuer.example.invalid",
        "jti": credential_id,
        "kubernetes.io": private_claims if private_claims is not None else {
            "namespace": "coding-agent-system",
            "serviceaccount": {
                "name": "coding-agent-target-acceptance",
                "uid": uid(98),
            },
        },
        "nbf": issued_at,
        "sub": subject,
    }
    if extra_claims:
        payload.update(extra_claims)
    protected_header: dict[str, object] = {"alg": algorithm, "kid": "reviewed-key-id"}
    if token_type is not None:
        protected_header["typ"] = token_type
    if extra_header:
        protected_header.update(extra_header)
    header = base64url_json(protected_header)
    signature = base64.urlsafe_b64encode(b"reviewed-signature").rstrip(b"=").decode("ascii")
    return f"{header}.{base64url_json(payload)}.{signature}"


def metadata(name: str, object_uid: str, namespace: str | None = None, *, generation: int | None = None) -> dict[str, object]:
    value: dict[str, object] = {"name": name, "uid": object_uid}
    if namespace is not None:
        value["namespace"] = namespace
    if generation is not None:
        value["generation"] = generation
    return value


def probe(path: str, host: str, period: int, timeout: int, failure: int) -> dict[str, object]:
    return {
        "httpGet": {
            "path": path,
            "port": "management-http",
            "scheme": "HTTP",
            "httpHeaders": [{"name": "Host", "value": host}],
        },
        "periodSeconds": period,
        "timeoutSeconds": timeout,
        "failureThreshold": failure,
        "successThreshold": 1,
        "initialDelaySeconds": 0,
    }


def worker_configuration(sandbox_image: str) -> dict[str, str]:
    return {
        "AgentExecution__Backend": "Docker",
        "AgentExecution__DockerImage": sandbox_image,
        "AgentExecution__PullPolicy": "never",
        "AgentExecution__NetworkMode": "none",
        "AgentExecution__DockerExpectedDaemonId": "daemon-identity",
    }


def resolved_kubeconfig(
    expected: validator.EvidenceExpectations,
    ca_bytes: bytes,
    token: str | None = None,
) -> dict[str, object]:
    cluster_name = "reviewed-cluster"
    user_name = "reviewed-acceptance-user"
    return {
        "apiVersion": "v1",
        "kind": "Config",
        "preferences": {},
        "clusters": [{
            "name": cluster_name,
            "cluster": {
                "server": expected.api_server,
                "certificate-authority-data": base64.b64encode(ca_bytes).decode("ascii"),
            },
        }],
        "contexts": [{
            "name": expected.context,
            "context": {
                "cluster": cluster_name,
                "namespace": expected.namespace,
                "user": user_name,
            },
        }],
        "current-context": expected.context,
        "users": [{
            "name": user_name,
            "user": {"token": token or static_service_account_token()},
        }],
    }


class FakeKubectlClient:
    def __init__(self, expected: validator.EvidenceExpectations):
        self.expected = expected
        self.current_context = expected.context
        self.versions = {
            "clientVersion": {"gitVersion": expected.client_version},
            "serverVersion": {"gitVersion": expected.server_version},
        }
        self.identity = {
            "apiVersion": "authentication.k8s.io/v1",
            "kind": "SelfSubjectReview",
            "status": {
                "userInfo": {
                    "username": validator.EXPECTED_ACCEPTANCE_SUBJECT,
                    "groups": sorted(validator.EXPECTED_ACCEPTANCE_GROUPS),
                    "extra": {
                        validator.SERVICE_ACCOUNT_CREDENTIAL_ID_KEY: [
                            "JTI=00000000-0000-4000-8000-000000000099"
                        ],
                    },
                },
            },
        }
        self.permission_overrides: dict[validator.PermissionCheck, bool] = {}
        self.rollouts: list[str] = []
        self.objects: dict[tuple[str, str], dict[str, object]] = {}
        self.lists: dict[tuple[str, str | None], dict[str, object]] = {}
        self.health_overrides: dict[tuple[str, str], dict[str, object]] = {}
        self.public_health_exposed = False
        self._build_fixture()

    def _role_spec(self, role: str) -> dict[str, object]:
        role_name = "Api" if role == "api" else "Worker"
        service_account = f"coding-agent-{role}"
        role_config = f"coding-agent-{role}-config"
        host = (
            f"coding-agent.{self.expected.namespace}.svc"
            if role == "api"
            else f"coding-agent-worker.{self.expected.namespace}.svc"
        )
        role_spec = runner.RoleSpec(
            role=role,
            deployment=f"coding-agent-{role}",
            component=role,
            service_account=service_account,
            config_map=role_config,
            replicas=(self.expected.api_replicas if role == "api" else self.expected.worker_replicas),
            strategy=("RollingUpdate" if role == "api" else "Recreate"),
            health_host=host,
            readiness_checks=frozenset(),
        )
        materializers = runner.tls_materializers_for_role(role_spec, self.expected)
        init_containers: list[dict[str, object]] = []
        volumes: list[dict[str, object]] = [{
            "name": "deployment-route-artifacts",
            "secret": {"secretName": self.expected.route_secret},
        }]
        application_mounts: list[dict[str, object]] = []
        for materializer in materializers:
            init_containers.append({
                "name": materializer.name,
                "image": self.expected.application_image,
                "imagePullPolicy": "IfNotPresent",
                "command": runner.tls_materializer_command(materializer),
                "resources": copy.deepcopy(runner.TLS_INIT_RESOURCES),
                "securityContext": copy.deepcopy(runner.TLS_INIT_SECURITY_CONTEXT),
                "volumeMounts": [
                    {
                        "name": materializer.source_volume,
                        "mountPath": materializer.source_root,
                        "readOnly": True,
                    },
                    {
                        "name": materializer.material_volume,
                        "mountPath": materializer.materialization_root,
                    },
                ],
            })
            volumes.extend([
                {
                    "name": materializer.source_volume,
                    "secret": {
                        "secretName": materializer.secret_name,
                        "optional": False,
                        "defaultMode": 288,
                        "items": copy.deepcopy(runner.TLS_FILE_ITEMS),
                    },
                },
                {
                    "name": materializer.material_volume,
                    "emptyDir": {"medium": "Memory", "sizeLimit": "4Mi"},
                },
            ])
            application_mounts.append({
                "name": materializer.material_volume,
                "mountPath": materializer.application_root,
                "readOnly": True,
            })
        if role == "worker":
            application_mounts.append({"name": "workspace", "mountPath": "/workspace"})
            volumes.append({
                "name": "workspace",
                "persistentVolumeClaim": {"claimName": "coding-agent-workspace"},
            })

        return {
            "serviceAccountName": service_account,
            "automountServiceAccountToken": False,
            "securityContext": {"supplementalGroupsPolicy": "Strict"},
            "initContainers": init_containers,
            "containers": [{
                "name": "coding-agent",
                "image": self.expected.application_image,
                "envFrom": [
                    {"configMapRef": {"name": "coding-agent-config"}},
                    {"configMapRef": {"name": role_config}},
                ],
                "env": [{"name": "AgentHost__Role", "value": role_name}],
                "startupProbe": probe("/health/live", host, 5, 3, 30),
                "readinessProbe": probe("/health/ready", host, 10, 7, 3),
                "livenessProbe": probe("/health/live", host, 15, 3, 3),
                "volumeMounts": application_mounts,
            }],
            "volumes": volumes,
        }

    def _deployment(self, role: str, number: int) -> dict[str, object]:
        replicas = self.expected.api_replicas if role == "api" else self.expected.worker_replicas
        name = f"coding-agent-{role}"
        labels = runner.exact_label_selector(role)
        strategy: dict[str, object] = {"type": "RollingUpdate" if role == "api" else "Recreate"}
        if role == "api":
            strategy["rollingUpdate"] = {"maxSurge": 1, "maxUnavailable": 0}
        object_metadata = metadata(name, uid(number), self.expected.namespace, generation=3)
        object_metadata["labels"] = copy.deepcopy(labels)
        object_metadata["annotations"] = {"coding-agent.openai.com/process-role": role}
        return {
            "kind": "Deployment",
            "metadata": object_metadata,
            "spec": {
                "replicas": replicas,
                "selector": {"matchLabels": copy.deepcopy(labels)},
                "strategy": strategy,
                "template": {
                    "metadata": {"labels": copy.deepcopy(labels)},
                    "spec": self._role_spec(role),
                },
            },
            "status": {
                "observedGeneration": 3,
                "replicas": replicas,
                "updatedReplicas": replicas,
                "readyReplicas": replicas,
                "availableReplicas": replicas,
                "unavailableReplicas": 0,
                "conditions": [
                    {"type": "Available", "status": "True"},
                    {"type": "Progressing", "status": "True"},
                ],
            },
        }

    def _replicaset(self, role: str, deployment_uid: str, number: int, pod_hash: str) -> dict[str, object]:
        replicas = self.expected.api_replicas if role == "api" else self.expected.worker_replicas
        name = f"coding-agent-{role}-{pod_hash}"
        object_metadata = metadata(name, uid(number), self.expected.namespace, generation=2)
        object_metadata["labels"] = {
            **runner.exact_label_selector(role),
            "pod-template-hash": pod_hash,
        }
        object_metadata["ownerReferences"] = [{
            "kind": "Deployment",
            "name": f"coding-agent-{role}",
            "uid": deployment_uid,
            "controller": True,
        }]
        return {
            "kind": "ReplicaSet",
            "metadata": object_metadata,
            "spec": {
                "replicas": replicas,
                "template": {"spec": self._role_spec(role)},
            },
            "status": {
                "observedGeneration": 2,
                "replicas": replicas,
                "readyReplicas": replicas,
                "availableReplicas": replicas,
            },
        }

    def _pod(self, role: str, replicaset_uid: str, pod_hash: str, number: int, node: str) -> dict[str, object]:
        name = f"coding-agent-{role}-{pod_hash}-{number}"
        object_metadata = metadata(name, uid(number), self.expected.namespace)
        object_metadata["labels"] = {
            **runner.exact_label_selector(role),
            "pod-template-hash": pod_hash,
        }
        object_metadata["ownerReferences"] = [{
            "kind": "ReplicaSet",
            "name": f"coding-agent-{role}-{pod_hash}",
            "uid": replicaset_uid,
            "controller": True,
        }]
        spec = self._role_spec(role)
        spec["nodeName"] = node
        return {
            "kind": "Pod",
            "metadata": object_metadata,
            "spec": spec,
            "status": {
                "phase": "Running",
                "conditions": [
                    {"type": name, "status": "True"}
                    for name in ("PodScheduled", "Initialized", "ContainersReady", "Ready")
                ],
                "initContainerStatuses": [
                    {
                        "name": init_container["name"],
                        "ready": True,
                        "started": False,
                        "restartCount": 0,
                        "state": {
                            "terminated": {
                                "exitCode": 0,
                                "reason": "Completed",
                                "signal": 0,
                                "startedAt": "2026-08-22T00:00:00Z",
                                "finishedAt": "2026-08-22T00:00:01Z",
                                "containerID": "containerd://" + f"{number + index + 1:064x}"[-64:],
                            }
                        },
                        "lastState": {},
                        "image": self.expected.application_image,
                        "imageID": "containerd://sha256:" + f"{number + index + 1:064x}"[-64:],
                    }
                    for index, init_container in enumerate(spec["initContainers"])
                ],
                "containerStatuses": [{
                    "name": "coding-agent",
                    "ready": True,
                    "started": True,
                    "restartCount": 0,
                    "state": {"running": {"startedAt": "2026-08-22T00:00:00Z"}},
                    "image": self.expected.application_image,
                    "imageID": "containerd://sha256:" + f"{number:064x}"[-64:],
                }],
            },
        }

    def _service(self, name: str, number: int, selector: dict[str, str], port_name: str, port: int) -> dict[str, object]:
        return {
            "kind": "Service",
            "metadata": metadata(name, uid(number), self.expected.namespace),
            "spec": {
                "type": "ClusterIP",
                "clusterIP": f"10.0.0.{number}",
                "selector": selector,
                "ports": [{
                    "name": port_name,
                    "port": port,
                    "targetPort": port_name,
                    "protocol": "TCP",
                }],
            },
        }

    def _pdb(self, role: str, number: int) -> dict[str, object]:
        replicas = self.expected.api_replicas if role == "api" else self.expected.worker_replicas
        spec = (
            {"minAvailable": 1, "selector": {"matchLabels": runner.exact_label_selector(role)}}
            if role == "api"
            else {"maxUnavailable": 0, "selector": {"matchLabels": runner.exact_label_selector(role)}}
        )
        return {
            "kind": "PodDisruptionBudget",
            "metadata": metadata(f"coding-agent-{role}", uid(number), self.expected.namespace, generation=2),
            "spec": spec,
            "status": {
                "observedGeneration": 2,
                "currentHealthy": replicas,
                "desiredHealthy": 1 if role == "api" else replicas,
                "expectedPods": replicas,
                "disruptionsAllowed": replicas - 1 if role == "api" else 0,
                "disruptedPods": {},
            },
        }

    def _build_fixture(self) -> None:
        kube_system_metadata = metadata("kube-system", self.expected.kube_system_uid)
        target_metadata = metadata(self.expected.namespace, self.expected.namespace_uid)
        target_metadata["labels"] = copy.deepcopy(runner.EXPECTED_POD_SECURITY_LABELS)
        self.objects[("namespace", "kube-system")] = {"kind": "Namespace", "metadata": kube_system_metadata}
        self.objects[("namespace", self.expected.namespace)] = {"kind": "Namespace", "metadata": target_metadata}

        self.objects[("configmap", "coding-agent-config")] = {
            "kind": "ConfigMap",
            "immutable": True,
            "metadata": metadata("coding-agent-config", uid(20), self.expected.namespace),
            "data": copy.deepcopy(runner.EXPECTED_SHARED_CONFIGURATION),
        }
        self.objects[("configmap", "coding-agent-api-config")] = {
            "kind": "ConfigMap",
            "immutable": True,
            "metadata": metadata("coding-agent-api-config", uid(21), self.expected.namespace),
            "data": copy.deepcopy(runner.EXPECTED_API_CONFIGURATION),
        }
        self.objects[("configmap", "coding-agent-worker-config")] = {
            "kind": "ConfigMap",
            "immutable": True,
            "metadata": metadata("coding-agent-worker-config", uid(22), self.expected.namespace),
            "data": worker_configuration(self.expected.sandbox_image),
        }

        self.objects[("storageclass.storage.k8s.io", validator.WORKSPACE_STORAGE_CLASS_NAME)] = {
            "apiVersion": "storage.k8s.io/v1",
            "kind": "StorageClass",
            "metadata": metadata(
                validator.WORKSPACE_STORAGE_CLASS_NAME,
                self.expected.workspace_storage_class_uid,
            ),
            "provisioner": self.expected.workspace_csi_provisioner,
            "volumeBindingMode": "WaitForFirstConsumer",
            "reclaimPolicy": "Retain",
            "allowVolumeExpansion": True,
        }
        self.objects[("persistentvolumeclaim", "coding-agent-workspace")] = {
            "apiVersion": "v1",
            "kind": "PersistentVolumeClaim",
            "metadata": metadata("coding-agent-workspace", uid(24), self.expected.namespace),
            "spec": {
                "storageClassName": validator.WORKSPACE_STORAGE_CLASS_NAME,
                "accessModes": ["ReadWriteOncePod"],
                "volumeMode": "Filesystem",
                "volumeName": "pvc-reviewed-volume",
            },
            "status": {"phase": "Bound"},
        }

        api_deployment = self._deployment("api", 30)
        worker_deployment = self._deployment("worker", 31)
        self.objects[("deployment.apps", "coding-agent-api")] = api_deployment
        self.objects[("deployment.apps", "coding-agent-worker")] = worker_deployment

        api_hash = "api123"
        worker_hash = "worker123"
        api_rs = self._replicaset("api", uid(30), 40, api_hash)
        worker_rs = self._replicaset("worker", uid(31), 41, worker_hash)
        api_selector = "app.kubernetes.io/name=coding-agent,app.kubernetes.io/component=api"
        worker_selector = "app.kubernetes.io/name=coding-agent,app.kubernetes.io/component=worker"
        self.lists[("replicasets.apps", api_selector)] = {"items": [api_rs]}
        self.lists[("replicasets.apps", worker_selector)] = {"items": [worker_rs]}

        api_pods = [
            self._pod("api", uid(40), api_hash, 50, "node-a"),
            self._pod("api", uid(40), api_hash, 51, "node-b"),
        ]
        worker_pods = [self._pod("worker", uid(41), worker_hash, 52, "node-c")]
        self.lists[("pods", api_selector)] = {"items": api_pods}
        self.lists[("pods", worker_selector)] = {"items": worker_pods}

        self.objects[("service", "coding-agent")] = self._service(
            "coding-agent", 60, runner.exact_label_selector("api"), "http", 80
        )
        self.objects[("service", "coding-agent-docker-sandbox")] = self._service(
            "coding-agent-docker-sandbox",
            61,
            {"app.kubernetes.io/name": "coding-agent-docker-sandbox"},
            "docker-tls",
            2376,
        )
        api_endpoints = [
            {
                "conditions": {"ready": True, "serving": True, "terminating": False},
                "targetRef": {
                    "kind": "Pod",
                    "namespace": self.expected.namespace,
                    "name": pod["metadata"]["name"],
                    "uid": pod["metadata"]["uid"],
                },
            }
            for pod in api_pods
        ]
        self.lists[("endpointslices.discovery.k8s.io", "kubernetes.io/service-name=coding-agent")] = {
            "items": [{
                "kind": "EndpointSlice",
                "metadata": {
                    "name": "coding-agent-a",
                    "namespace": self.expected.namespace,
                    "labels": {"kubernetes.io/service-name": "coding-agent"},
                },
                "ports": [{"name": "http", "protocol": "TCP", "port": 8080}],
                "endpoints": api_endpoints,
            }],
        }
        self.lists[("endpointslices.discovery.k8s.io", "kubernetes.io/service-name=coding-agent-docker-sandbox")] = {
            "items": [{
                "kind": "EndpointSlice",
                "metadata": {
                    "name": "coding-agent-docker-sandbox-a",
                    "namespace": self.expected.namespace,
                    "labels": {"kubernetes.io/service-name": "coding-agent-docker-sandbox"},
                },
                "ports": [{"name": "docker-tls", "protocol": "TCP", "port": 2376}],
                "endpoints": [{"conditions": {"ready": True, "serving": True, "terminating": False}}],
            }],
        }

        self.objects[("horizontalpodautoscaler.autoscaling", "coding-agent-api")] = {
            "apiVersion": "autoscaling/v2",
            "kind": "HorizontalPodAutoscaler",
            "metadata": metadata("coding-agent-api", uid(72), self.expected.namespace, generation=3),
            "spec": {
                "scaleTargetRef": {"apiVersion": "apps/v1", "kind": "Deployment", "name": "coding-agent-api"},
                "minReplicas": 2,
                "maxReplicas": 8,
                "metrics": [{
                    "type": "Resource",
                    "resource": {
                        "name": "cpu",
                        "target": {"type": "Utilization", "averageUtilization": 65},
                    },
                }],
                "behavior": {
                    "scaleUp": {
                        "stabilizationWindowSeconds": 0,
                        "selectPolicy": "Max",
                        "policies": [
                            {"type": "Percent", "value": 100, "periodSeconds": 60},
                            {"type": "Pods", "value": 2, "periodSeconds": 60},
                        ],
                    },
                    "scaleDown": {
                        "stabilizationWindowSeconds": 600,
                        "selectPolicy": "Min",
                        "policies": [
                            {"type": "Percent", "value": 25, "periodSeconds": 60},
                            {"type": "Pods", "value": 1, "periodSeconds": 60},
                        ],
                    },
                },
            },
            "status": {
                "observedGeneration": 3,
                "currentReplicas": self.expected.api_replicas,
                "desiredReplicas": self.expected.api_replicas,
                "currentMetrics": [{
                    "type": "Resource",
                    "resource": {"name": "cpu", "current": {"averageUtilization": 31}},
                }],
                "conditions": [
                    {"type": "AbleToScale", "status": "True"},
                    {"type": "ScalingActive", "status": "True"},
                    {"type": "ScalingLimited", "status": "False"},
                ],
            },
        }
        self.objects[("poddisruptionbudget.policy", "coding-agent-api")] = self._pdb("api", 70)
        self.objects[("poddisruptionbudget.policy", "coding-agent-worker")] = self._pdb("worker", 71)
        network_policy_specs = runner.reviewed_network_policy_specs("192.0.2.0/24")
        self.lists[("networkpolicies.networking.k8s.io", None)] = {
            "items": [
                {
                    "apiVersion": "networking.k8s.io/v1",
                    "kind": "NetworkPolicy",
                    "metadata": {"name": name, "namespace": self.expected.namespace},
                    "spec": copy.deepcopy(network_policy_specs[name]),
                }
                for name in sorted(network_policy_specs)
            ]
        }
        self.lists[("events", None)] = {"items": []}

    def text(self, arguments: list[str], *, category: str) -> str:
        del arguments, category
        return self.current_context

    def json(self, arguments: list[str], *, category: str) -> dict[str, object]:
        del arguments, category
        return copy.deepcopy(self.versions)

    def whoami(self) -> dict[str, object]:
        return copy.deepcopy(self.identity)

    def can_i(self, check: validator.PermissionCheck, target_namespace: str) -> bool:
        if target_namespace != self.expected.namespace:
            raise AssertionError("unexpected namespace")
        if check in self.permission_overrides:
            return self.permission_overrides[check]
        return check in validator.REQUIRED_PERMISSIONS

    def rollout_status(self, deployment: str) -> None:
        self.rollouts.append(deployment)

    def get_object(self, resource: str, name: str, *, namespace: str | None = None) -> dict[str, object]:
        if namespace is not None and namespace != self.expected.namespace:
            raise AssertionError("unexpected namespace")
        return copy.deepcopy(self.objects[(resource, name)])

    def list_objects(self, resource: str, *, selector: str | None = None) -> dict[str, object]:
        return copy.deepcopy(self.lists[(resource, selector)])

    def expect_raw_rejected(self, path: str) -> float:
        prefix = f"/api/v1/namespaces/{self.expected.namespace}/pods/"
        if not path.startswith(prefix) or ":8080/proxy/health/" not in path:
            raise AssertionError(f"unexpected rejected raw path: {path}")
        if self.public_health_exposed:
            raise runner.AcceptanceError(
                "public-health-exposed",
                "Public application listener unexpectedly served a health route.",
            )
        return 1.5

    def get_raw(self, path: str) -> tuple[bytes, float]:
        prefix = f"/api/v1/namespaces/{self.expected.namespace}/pods/"
        if not path.startswith(prefix) or ":8081/proxy" not in path:
            raise AssertionError(f"unexpected raw path: {path}")
        remainder = path[len(prefix):]
        pod_name, health_path = remainder.split(":8081/proxy", 1)
        role = "worker" if "-worker-" in pod_name else "api"
        override = self.health_overrides.get((pod_name, health_path))
        if override is not None:
            document = override
        else:
            checks = (
                validator.LIVENESS_CHECKS
                if health_path == "/health/live"
                else validator.API_CHECKS if role == "api" else validator.WORKER_CHECKS
            )
            document = {
                "status": "Healthy",
                "durationMilliseconds": 1.25,
                "correlationId": "sensitive-correlation-id",
                "checks": {
                    name: {
                        "status": "Healthy",
                        "description": "sensitive health description",
                        "durationMilliseconds": 0.25,
                    }
                    for name in sorted(checks)
                },
            }
        return json.dumps(document, sort_keys=True).encode("utf-8"), 2.5


class KubernetesTargetAcceptanceContractTests(unittest.TestCase):
    def setUp(self) -> None:
        application_image = "registry.example.com/coding-agent-system/coding-agent@sha256:" + "a" * 64
        sandbox_image = "registry.example.com/sandbox@sha256:" + "b" * 64
        shared_data = copy.deepcopy(runner.EXPECTED_SHARED_CONFIGURATION)
        api_data = copy.deepcopy(runner.EXPECTED_API_CONFIGURATION)
        worker_data = worker_configuration(sandbox_image)
        self.cluster_ca = b"reviewed production cluster certificate authority\n"
        self.expected = validator.EvidenceExpectations(
            context="arn:aws:eks:us-east-1:123456789012:cluster/prod",
            namespace="coding-agent-system",
            kube_system_uid=uid(1),
            namespace_uid=uid(2),
            application_image=application_image,
            sandbox_image=sandbox_image,
            route_secret="coding-agent-deployment-route-v20260822-1",
            docker_client_tls_secret="coding-agent-docker-client-tls-v20260826-1",
            api_otlp_client_tls_secret="coding-agent-api-otlp-client-tls-v20260826-1",
            worker_otlp_client_tls_secret="coding-agent-worker-otlp-client-tls-v20260826-1",
            source_commit="c" * 40,
            change_id="release-20260822-001",
            api_replicas=2,
            worker_replicas=1,
            kubectl_sha256="d" * 64,
            api_server="https://api.prod.example.com:6443",
            cluster_ca_sha256=hashlib.sha256(self.cluster_ca).hexdigest(),
            client_version="v1.36.1",
            server_version="v1.36.2",
            shared_config_sha256=validator.config_map_data_sha256("coding-agent-config", shared_data),
            api_config_sha256=validator.config_map_data_sha256("coding-agent-api-config", api_data),
            worker_config_sha256=validator.config_map_data_sha256("coding-agent-worker-config", worker_data),
            network_policy_specs_sha256=network_policy_contract.network_policy_specs_sha256(
                "coding-agent-system",
                network_policy_contract.reviewed_network_policy_specs("192.0.2.0/24"),
            ),
            workspace_csi_provisioner="ebs.csi.aws.com",
            workspace_storage_class_uid=uid(23),
        )
        self.token_audience = TOKEN_AUDIENCE
        self.token_now = TOKEN_NOW
        self.token_credential_id = TOKEN_CREDENTIAL_ID
        self.client = FakeKubectlClient(self.expected)

    def assert_category(self, category: str, action) -> None:
        with self.assertRaises(runner.AcceptanceError) as raised:
            action()
        self.assertEqual(category, raised.exception.category)

    def audit_kubeconfig(self, client: object) -> runner.StaticTokenAudit:
        return runner.audit_resolved_kubeconfig(
            self.expected,
            client,
            self.token_audience,
            now_utc=self.token_now,
        )

    def run_acceptance(self) -> dict[str, object]:
        return runner.run_acceptance(self.expected, self.client, self.token_credential_id)

    def workload_spec(self, role: str) -> dict[str, object]:
        deployment = self.client.objects[("deployment.apps", f"coding-agent-{role}")]
        return deployment["spec"]["template"]["spec"]

    @staticmethod
    def named_item(items: list[dict[str, object]], name: str) -> dict[str, object]:
        matching = [item for item in items if item.get("name") == name]
        if len(matching) != 1:
            raise AssertionError(f"fixture must contain exactly one {name!r} item")
        return matching[0]

    def test_forbidden_otlp_environment_set_covers_all_shadow_configuration(self) -> None:
        common_suffixes = {
            "ENDPOINT",
            "HEADERS",
            "PROTOCOL",
            "TIMEOUT",
            "INSECURE",
            "COMPRESSION",
            "CERTIFICATE",
            "CLIENT_CERTIFICATE",
            "CLIENT_KEY",
        }
        expected = {f"OTEL_EXPORTER_OTLP_{suffix}" for suffix in common_suffixes}
        expected.update(
            f"OTEL_EXPORTER_OTLP_{signal}_{suffix}"
            for signal in ("TRACES", "METRICS", "LOGS")
            for suffix in common_suffixes
        )
        expected.update(
            {
                "OTEL_EXPORTER_OTLP_METRICS_TEMPORALITY_PREFERENCE",
                "OTEL_EXPORTER_OTLP_METRICS_DEFAULT_HISTOGRAM_AGGREGATION",
            }
        )

        self.assertEqual(expected, runner.FORBIDDEN_OTLP_TRANSPORT_ENVIRONMENT_VARIABLES)

    def test_forbidden_runtime_instrumentation_environment_set_is_exact(self) -> None:
        expected = {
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
        }
        self.assertEqual(
            expected,
            runner.FORBIDDEN_RUNTIME_INSTRUMENTATION_ENVIRONMENT_VARIABLES,
        )
        self.assertEqual(
            ("OTEL_DOTNET_AUTO_", "OTEL_DOTNET_EXPERIMENTAL_"),
            runner.FORBIDDEN_RUNTIME_INSTRUMENTATION_ENVIRONMENT_PREFIXES,
        )

    def test_happy_path_validates_and_omits_live_generations_where_kubernetes_does(self) -> None:
        document = self.run_acceptance()
        validator.validate_passed_document(document, self.expected)
        self.assertEqual(["coding-agent-api", "coding-agent-worker"], self.client.rollouts)
        serialized = json.dumps(document, sort_keys=True)
        self.assertNotIn("sensitive-correlation-id", serialized)
        self.assertNotIn("sensitive health description", serialized)
        self.assertNotIn(self.expected.route_secret, serialized)
        self.assertNotIn(self.expected.docker_client_tls_secret, serialized)
        self.assertNotIn(self.expected.api_otlp_client_tls_secret, serialized)
        self.assertNotIn(self.expected.worker_otlp_client_tls_secret, serialized)
        self.assertNotIn(self.expected.context, serialized)
        self.assertNotIn(self.expected.api_server, serialized)
        self.assertNotIn(self.expected.workspace_storage_class_uid, serialized)
        self.assertNotIn(f'"{self.expected.namespace}"', serialized)
        self.assertIn("coding-agent-system/coding-agent@sha256", serialized)

    def test_target_acceptance_schema_is_hpa_v10(self) -> None:
        self.assertEqual(
            "coding-agent-kubernetes-target-acceptance/v10",
            validator.SCHEMA,
        )

    def test_runner_requires_expected_workspace_csi_provisioner(self) -> None:
        destinations = {action.dest for action in runner.parser()._actions}
        self.assertIn("expected_workspace_csi_provisioner", destinations)

    def test_runner_requires_expected_workspace_storage_class_uid(self) -> None:
        destinations = {action.dest for action in runner.parser()._actions}
        self.assertIn("expected_workspace_storage_class_uid", destinations)

    def test_expectations_define_workspace_storage_class_uid(self) -> None:
        fields = {field.name for field in dataclasses.fields(validator.EvidenceExpectations)}
        self.assertIn("workspace_storage_class_uid", fields)

    def test_required_permissions_include_named_api_hpa_get(self) -> None:
        self.assertIn(
            validator.PermissionCheck(
                "get",
                "horizontalpodautoscalers.autoscaling",
                "coding-agent-api",
            ),
            validator.REQUIRED_PERMISSIONS,
        )

    def test_api_replica_expectation_cannot_exceed_hpa_maximum(self) -> None:
        wrong = dataclasses.replace(self.expected, api_replicas=9)
        with self.assertRaisesRegex(ValueError, "HPA range"):
            validator.validate_expectations(wrong)

    def test_hpa_missing_current_metrics_fails_closed(self) -> None:
        del self.client.objects[("horizontalpodautoscaler.autoscaling", "coding-agent-api")]["status"]["currentMetrics"]
        self.assert_category("hpa-invalid", self.run_acceptance)

    def test_hpa_inactive_scaling_condition_fails_closed(self) -> None:
        conditions = self.client.objects[("horizontalpodautoscaler.autoscaling", "coding-agent-api")]["status"]["conditions"]
        next(item for item in conditions if item["type"] == "ScalingActive")["status"] = "False"
        self.assert_category("hpa-invalid", self.run_acceptance)

    def test_hpa_stale_status_fails_closed(self) -> None:
        self.client.objects[("horizontalpodautoscaler.autoscaling", "coding-agent-api")]["status"]["observedGeneration"] = 2
        self.assert_category("hpa-invalid", self.run_acceptance)

    def test_hpa_behavior_drift_fails_closed(self) -> None:
        self.client.objects[("horizontalpodautoscaler.autoscaling", "coding-agent-api")]["spec"]["behavior"]["scaleDown"]["stabilizationWindowSeconds"] = 0
        self.assert_category("hpa-invalid", self.run_acceptance)

    def test_worker_replica_expectation_is_exclusive_single_pod(self) -> None:
        wrong = dataclasses.replace(self.expected, worker_replicas=2)
        with self.assertRaisesRegex(ValueError, "exactly 1"):
            validator.validate_expectations(wrong)

    def test_required_permissions_include_named_workspace_pvc_get(self) -> None:
        self.assertIn(
            validator.PermissionCheck(
                "get",
                "persistentvolumeclaims",
                "coding-agent-workspace",
            ),
            validator.REQUIRED_PERMISSIONS,
        )

    def test_required_permissions_include_named_workspace_storage_class_get(self) -> None:
        self.assertIn(
            validator.PermissionCheck(
                "get",
                "storageclasses.storage.k8s.io",
                "coding-agent-workspace-rwop",
                namespaced=False,
            ),
            validator.REQUIRED_PERMISSIONS,
        )

    def test_generic_workspace_storage_class_reads_are_forbidden(self) -> None:
        for verb in ("get", "list", "watch"):
            with self.subTest(verb=verb):
                self.assertIn(
                    validator.PermissionCheck(
                        verb,
                        "storageclasses.storage.k8s.io",
                        namespaced=False,
                    ),
                    validator.FORBIDDEN_PERMISSIONS,
                )

    def test_workspace_storage_class_mutations_are_forbidden(self) -> None:
        for verb in ("create", "patch", "update", "delete", "deletecollection"):
            with self.subTest(verb=verb):
                self.assertIn(
                    validator.PermissionCheck(
                        verb,
                        "storageclasses.storage.k8s.io",
                        namespaced=False,
                    ),
                    validator.FORBIDDEN_PERMISSIONS,
                )

    def test_workspace_pvc_storage_class_drift_fails_closed(self) -> None:
        pvc = self.client.objects[("persistentvolumeclaim", "coding-agent-workspace")]
        pvc["spec"]["storageClassName"] = "unreviewed-workspace-class"
        self.assert_category("workspace-volume-mismatch", self.run_acceptance)

    def test_workspace_storage_class_live_contract_fails_closed(self) -> None:
        mutations = (
            ("api-version", lambda value: value.__setitem__("apiVersion", "storage.k8s.io/v1beta1")),
            ("kind", lambda value: value.__setitem__("kind", "ConfigMap")),
            ("name", lambda value: value["metadata"].__setitem__("name", "unreviewed-class")),
            ("namespace", lambda value: value["metadata"].__setitem__("namespace", self.expected.namespace)),
            ("uid", lambda value: value["metadata"].__setitem__("uid", "not-a-uuid")),
            ("provisioner", lambda value: value.__setitem__("provisioner", "other.csi.example.com")),
            ("binding-mode", lambda value: value.__setitem__("volumeBindingMode", "Immediate")),
            ("reclaim-policy", lambda value: value.__setitem__("reclaimPolicy", "Delete")),
            ("expansion", lambda value: value.__setitem__("allowVolumeExpansion", False)),
        )
        for label, mutate in mutations:
            with self.subTest(label=label):
                self.client = FakeKubectlClient(self.expected)
                storage_class = self.client.objects[(
                    "storageclass.storage.k8s.io",
                    validator.WORKSPACE_STORAGE_CLASS_NAME,
                )]
                mutate(storage_class)
                self.assert_category("workspace-volume-mismatch", self.run_acceptance)

    def test_workspace_storage_class_same_name_recreation_fails_closed(self) -> None:
        storage_class = self.client.objects[(
            "storageclass.storage.k8s.io",
            validator.WORKSPACE_STORAGE_CLASS_NAME,
        )]
        storage_class["metadata"]["uid"] = uid(99)
        self.assert_category("workspace-volume-mismatch", self.run_acceptance)

    def test_workspace_pvc_identity_access_mode_binding_and_phase_fail_closed(self) -> None:
        mutations = (
            ("storage-class", lambda pvc: pvc["spec"].__setitem__("storageClassName", "other-class")),
            ("access-mode-rwx", lambda pvc: pvc["spec"].__setitem__("accessModes", ["ReadWriteMany"])),
            ("access-mode-rwo", lambda pvc: pvc["spec"].__setitem__("accessModes", ["ReadWriteOnce"])),
            ("volume-mode", lambda pvc: pvc["spec"].__setitem__("volumeMode", "Block")),
            ("phase", lambda pvc: pvc["status"].__setitem__("phase", "Pending")),
            ("volume-name", lambda pvc: pvc["spec"].__setitem__("volumeName", "")),
            ("name", lambda pvc: pvc["metadata"].__setitem__("name", "coding-agent-workspace-other")),
            ("namespace", lambda pvc: pvc["metadata"].__setitem__("namespace", "other-system")),
            ("uid", lambda pvc: pvc["metadata"].__setitem__("uid", "not-a-uuid")),
        )
        for label, mutate in mutations:
            with self.subTest(label=label):
                self.client = FakeKubectlClient(self.expected)
                pvc = self.client.objects[("persistentvolumeclaim", "coding-agent-workspace")]
                mutate(pvc)
                self.assert_category("workspace-volume-mismatch", self.run_acceptance)

    def test_worker_workspace_mount_and_claim_drift_fail_closed(self) -> None:
        mutations = (
            (
                "mount-path",
                lambda spec: self.named_item(spec["containers"][0]["volumeMounts"], "workspace").__setitem__(
                    "mountPath", "/workspace-other"
                ),
            ),
            (
                "claim-name",
                lambda spec: self.named_item(spec["volumes"], "workspace")["persistentVolumeClaim"].__setitem__(
                    "claimName", "coding-agent-workspace-other"
                ),
            ),
        )
        for label, mutate in mutations:
            with self.subTest(label=label):
                self.client = FakeKubectlClient(self.expected)
                mutate(self.workload_spec("worker"))
                self.assert_category("workspace-volume-mismatch", self.run_acceptance)

    def test_workspace_volume_evidence_is_mandatory_and_exact(self) -> None:
        document = self.run_acceptance()
        workspace = document.get("workspaceVolume")
        self.assertIsInstance(workspace, dict)

        missing = copy.deepcopy(document)
        missing.pop("workspaceVolume")
        with self.assertRaisesRegex(ValueError, "workspaceVolume"):
            validator.validate_passed_document(missing, self.expected)

        for required_key in (
            "storageClassName",
            "storageClassUidToken",
            "provisionerToken",
            "volumeBindingMode",
            "reclaimPolicy",
            "allowVolumeExpansion",
        ):
            with self.subTest(required_key=required_key):
                self.assertIn(required_key, workspace)

        approved_uid_token_drift = copy.deepcopy(document)
        approved_uid_token_drift["workspaceVolume"]["storageClassUidToken"] = validator.pseudonym(
            "workspace-storage-class-uid",
            uid(99),
        )
        with self.assertRaisesRegex(ValueError, "approved release input"):
            validator.validate_passed_document(approved_uid_token_drift, self.expected)

        binding = document["binding"]
        self.assertIn("workspaceStorageClassUidToken", binding)

        for key, value in (
            ("storageClassName", "unreviewed-workspace-class"),
            ("storageClassUidToken", "not-a-token"),
            ("provisionerToken", "sha256:" + "0" * 64),
            ("accessMode", "ReadWriteMany"),
            ("volumeMode", "Block"),
            ("phase", "Pending"),
            ("volumeBindingMode", "Immediate"),
            ("reclaimPolicy", "Delete"),
            ("allowVolumeExpansion", False),
            ("exclusivePodCustodyVerified", False),
        ):
            with self.subTest(key=key):
                drifted = copy.deepcopy(document)
                drifted["workspaceVolume"][key] = value
                with self.assertRaisesRegex(ValueError, "workspace"):
                    validator.validate_passed_document(drifted, self.expected)

    def test_expectations_accept_common_cloud_context_and_reject_other_namespace(self) -> None:
        validator.validate_expectations(self.expected)
        wrong = copy.copy(self.expected)
        object.__setattr__(wrong, "namespace", "other-system")
        with self.assertRaisesRegex(ValueError, "exactly coding-agent-system"):
            validator.validate_expectations(wrong)

        for api_server in (
            "http://api.prod.example.com:6443",
            "https://API.prod.example.com:6443",
            "https://api.prod.example.com:6443/",
            "https://user@api.prod.example.com:6443",
        ):
            with self.subTest(api_server=api_server):
                wrong = copy.copy(self.expected)
                object.__setattr__(wrong, "api_server", api_server)
                with self.assertRaisesRegex(ValueError, "API server"):
                    validator.validate_expectations(wrong)

        for provisioner in (
            "",
            "EBS.CSI.AWS.COM",
            "ebs",
            "ebs..csi.aws.com",
            "-ebs.csi.aws.com",
            "kubernetes.io/no-provisioner",
        ):
            with self.subTest(provisioner=provisioner):
                wrong = dataclasses.replace(
                    self.expected,
                    workspace_csi_provisioner=provisioner,
                )
                with self.assertRaisesRegex(ValueError, "CSI provisioner"):
                    validator.validate_expectations(wrong)

        for workspace_storage_class_uid in (
            "not-a-uuid",
            "12345678-1234-4ABC-8DEF-1234567890AB",
        ):
            with self.subTest(workspace_storage_class_uid=workspace_storage_class_uid):
                wrong = dataclasses.replace(
                    self.expected,
                    workspace_storage_class_uid=workspace_storage_class_uid,
                )
                with self.assertRaisesRegex(ValueError, "workspace StorageClass UID"):
                    validator.validate_expectations(wrong)

        invalid_tls_expectations = (
            ("docker-placeholder", "docker_client_tls_secret", "coding-agent-docker-client-tls-v0000", "Docker client TLS"),
            ("docker-unversioned", "docker_client_tls_secret", "coding-agent-docker-client-tls", "Docker client TLS"),
            ("api-worker-identity", "api_otlp_client_tls_secret", self.expected.worker_otlp_client_tls_secret, "API OTLP"),
            ("worker-api-identity", "worker_otlp_client_tls_secret", self.expected.api_otlp_client_tls_secret, "WORKER OTLP"),
            ("api-placeholder", "api_otlp_client_tls_secret", "coding-agent-api-otlp-client-tls-v0000", "API OTLP"),
        )
        for label, field, value, message in invalid_tls_expectations:
            with self.subTest(label=label):
                wrong = dataclasses.replace(self.expected, **{field: value})
                with self.assertRaisesRegex(ValueError, message):
                    validator.validate_expectations(wrong)

    def test_resolved_kubeconfig_requires_static_token_and_exact_tls_target(self) -> None:
        document = resolved_kubeconfig(self.expected, self.cluster_ca)
        client = mock.Mock()
        client.resolved_kubeconfig.return_value = document
        self.audit_kubeconfig(client)

        mutations = (
            ("server", lambda value: value["clusters"][0]["cluster"].update({"server": "https://other.example.com:6443"})),
            ("ca", lambda value: value["clusters"][0]["cluster"].update({
                "certificate-authority-data": base64.b64encode(b"other ca").decode("ascii"),
            })),
            ("namespace", lambda value: value["contexts"][0]["context"].update({"namespace": "other-system"})),
            ("context", lambda value: value.update({"current-context": "other-context"})),
            ("multiple-clusters", lambda value: value["clusters"].append(copy.deepcopy(value["clusters"][0]))),
            ("non-jwt-token", lambda value: value["users"][0]["user"].update({"token": "opaque-token"})),
        )
        for label, mutate in mutations:
            with self.subTest(label=label):
                changed = copy.deepcopy(document)
                mutate(changed)
                client.resolved_kubeconfig.return_value = changed
                self.assert_category(
                    "kubeconfig-policy-mismatch",
                    lambda: self.audit_kubeconfig(client),
                )

    def test_resolved_kubeconfig_enforces_static_token_audience_freshness_and_unbound_identity(self) -> None:
        now_seconds = int(self.token_now.timestamp())
        private_claims = {
            "namespace": "coding-agent-system",
            "serviceaccount": {
                "name": "coding-agent-target-acceptance",
                "uid": uid(98),
            },
        }
        mutations = {
            "wrong-audience": static_service_account_token(audience="https://other.example.invalid"),
            "multiple-audiences": static_service_account_token(
                audience=[self.token_audience, "https://other.example.invalid"]
            ),
            "old-token": static_service_account_token(
                issued_at=now_seconds - runner.MAX_TOKEN_AGE_AT_AUDIT_SECONDS - 1,
                expires_at=now_seconds + runner.MIN_TOKEN_REMAINING_SECONDS + 1,
            ),
            "future-token": static_service_account_token(
                issued_at=now_seconds + runner.TOKEN_CLOCK_SKEW_SECONDS + 1,
                expires_at=now_seconds + runner.MAX_TOKEN_LIFETIME_SECONDS,
            ),
            "long-lived-token": static_service_account_token(
                expires_at=now_seconds + runner.MAX_TOKEN_LIFETIME_SECONDS + 1
            ),
            "insufficient-remaining-lifetime": static_service_account_token(
                expires_at=now_seconds + runner.MIN_TOKEN_REMAINING_SECONDS - 1
            ),
            "wrong-subject": static_service_account_token(
                subject="system:serviceaccount:coding-agent-system:other"
            ),
            "pod-bound-private-claim": static_service_account_token(
                private_claims={**private_claims, "pod": {"name": "pod", "uid": uid(97)}}
            ),
            "unexpected-claim": static_service_account_token(extra_claims={"unexpected": True}),
            "unexpected-header": static_service_account_token(extra_header={"cty": "JWT"}),
            "wrong-header-type": static_service_account_token(token_type="at+jwt"),
            "unsupported-eddsa": static_service_account_token(algorithm="EdDSA"),
        }
        client = mock.Mock()
        client.resolved_kubeconfig.return_value = resolved_kubeconfig(
            self.expected,
            self.cluster_ca,
            static_service_account_token(token_type="JWT", algorithm="ES384"),
        )
        audit = self.audit_kubeconfig(client)
        self.assertEqual(self.token_credential_id, audit.credential_id)

        for label, token in mutations.items():
            with self.subTest(label=label):
                client.resolved_kubeconfig.return_value = resolved_kubeconfig(
                    self.expected,
                    self.cluster_ca,
                    token,
                )
                self.assert_category(
                    "kubeconfig-policy-mismatch",
                    lambda: self.audit_kubeconfig(client),
                )

        header = base64url_json({"alg": "RS256", "kid": "reviewed-key-id"})
        duplicate_payload = base64.urlsafe_b64encode(
            b'{"aud":"https://kubernetes.default.svc","aud":"https://kubernetes.default.svc"}'
        ).rstrip(b"=").decode("ascii")
        signature = base64.urlsafe_b64encode(b"reviewed-signature").rstrip(b"=").decode("ascii")
        client.resolved_kubeconfig.return_value = resolved_kubeconfig(
            self.expected,
            self.cluster_ca,
            f"{header}.{duplicate_payload}.{signature}",
        )
        self.assert_category(
            "kubeconfig-policy-mismatch",
            lambda: self.audit_kubeconfig(client),
        )

    def test_resolved_kubeconfig_rejects_dynamic_credentials_and_transport_overrides(self) -> None:
        document = resolved_kubeconfig(self.expected, self.cluster_ca)
        client = mock.Mock()
        dynamic_user_fields: dict[str, object] = {
            "exec": {"command": "credential-plugin"},
            "auth-provider": {"name": "oidc"},
            "tokenFile": "token.txt",
            "client-certificate-data": "Y2VydA==",
            "client-key-data": "a2V5",
            "username": "user",
            "password": "password",
        }
        for field, value in dynamic_user_fields.items():
            with self.subTest(user_field=field):
                changed = copy.deepcopy(document)
                changed["users"][0]["user"][field] = value
                client.resolved_kubeconfig.return_value = changed
                self.assert_category(
                    "kubeconfig-policy-mismatch",
                    lambda: self.audit_kubeconfig(client),
                )

        transport_fields: dict[str, object] = {
            "insecure-skip-tls-verify": True,
            "proxy-url": "https://proxy.example.com",
            "certificate-authority": "ca.pem",
            "tls-server-name": "other.example.com",
            "disable-compression": True,
        }
        for field, value in transport_fields.items():
            with self.subTest(cluster_field=field):
                changed = copy.deepcopy(document)
                changed["clusters"][0]["cluster"][field] = value
                client.resolved_kubeconfig.return_value = changed
                self.assert_category(
                    "kubeconfig-policy-mismatch",
                    lambda: self.audit_kubeconfig(client),
                )

    def test_resolved_kubeconfig_duplicate_json_is_rejected_without_echoing_token(self) -> None:
        client = runner.KubectlClient(
            Path("C:/kubectl.exe"),
            Path("C:/kubeconfig"),
            Path("C:/cache"),
            self.expected.context,
            self.expected.namespace,
        )
        sensitive = b"sensitive.header.signature"
        completed = mock.Mock(
            returncode=0,
            stdout=b'{"apiVersion":"v1","apiVersion":"v1","token":"' + sensitive + b'"}',
            stderr=b"",
        )
        with mock.patch.object(runner.subprocess, "run", return_value=completed):
            with self.assertRaises(runner.AcceptanceError) as raised:
                client.resolved_kubeconfig()
        self.assertEqual("kubeconfig-policy-mismatch", raised.exception.category)
        self.assertNotIn(sensitive.decode("ascii"), str(raised.exception))

    def test_context_version_and_namespace_uid_mismatches_fail_closed(self) -> None:
        self.client.current_context = "other"
        self.assert_category("context-mismatch", self.run_acceptance)
        self.client = FakeKubectlClient(self.expected)
        self.client.versions["serverVersion"]["gitVersion"] = "v1.36.3"
        self.assert_category("version-mismatch", self.run_acceptance)
        self.client = FakeKubectlClient(self.expected)
        self.client.objects[("namespace", self.expected.namespace)]["metadata"]["uid"] = uid(999)
        self.assert_category("namespace-identity-mismatch", self.run_acceptance)

    def test_effective_subject_or_group_drift_fails_closed(self) -> None:
        self.client.identity["status"]["userInfo"]["username"] = "system:serviceaccount:coding-agent-system:other"
        self.assert_category("authorization-identity-mismatch", self.run_acceptance)
        self.client = FakeKubectlClient(self.expected)
        self.client.identity["status"]["userInfo"]["groups"].append("system:masters")
        self.assert_category("authorization-identity-mismatch", self.run_acceptance)
        self.client = FakeKubectlClient(self.expected)
        self.client.identity["status"]["userInfo"]["extra"]["authentication.kubernetes.io/pod-name"] = ["pod"]
        self.assert_category("authorization-identity-mismatch", self.run_acceptance)
        self.client = FakeKubectlClient(self.expected)
        self.client.identity["status"]["userInfo"]["extra"][
            validator.SERVICE_ACCOUNT_CREDENTIAL_ID_KEY
        ] = [f"JTI={uid(100)}"]
        self.assert_category("authorization-identity-mismatch", self.run_acceptance)

    def test_pod_security_drift_fails_closed(self) -> None:
        labels = self.client.objects[("namespace", self.expected.namespace)]["metadata"]["labels"]
        labels["pod-security.kubernetes.io/enforce"] = "baseline"
        self.assert_category("namespace-security-mismatch", self.run_acceptance)

    def test_missing_required_and_unexpected_forbidden_permissions_fail_closed(self) -> None:
        self.client.permission_overrides[validator.REQUIRED_PERMISSIONS[0]] = False
        self.assert_category("authorization-mismatch", self.run_acceptance)
        self.client = FakeKubectlClient(self.expected)
        secret_read = next(check for check in validator.FORBIDDEN_PERMISSIONS if check.resource == "secrets" and check.verb == "get")
        self.client.permission_overrides[secret_read] = True
        self.assert_category("authorization-mismatch", self.run_acceptance)
        self.client = FakeKubectlClient(self.expected)
        mutation = next(check for check in validator.FORBIDDEN_PERMISSIONS if check.resource == "deployments.apps" and check.verb == "patch")
        self.client.permission_overrides[mutation] = True
        self.assert_category("authorization-mismatch", self.run_acceptance)

    def test_endpoint_event_namespace_token_and_rbac_mutations_fail_closed(self) -> None:
        checks = (
            ("endpointslices.discovery.k8s.io", "patch", None),
            ("events", "delete", None),
            ("namespaces", "patch", None),
            ("serviceaccounts", "create", "token"),
            ("rolebindings.rbac.authorization.k8s.io", "create", None),
            ("users", "impersonate", None),
        )
        for resource, verb, subresource in checks:
            with self.subTest(resource=resource, verb=verb, subresource=subresource):
                self.client = FakeKubectlClient(self.expected)
                permission = next(
                    check
                    for check in validator.FORBIDDEN_PERMISSIONS
                    if check.resource == resource
                    and check.verb == verb
                    and check.subresource == subresource
                )
                self.client.permission_overrides[permission] = True
                self.assert_category("authorization-mismatch", self.run_acceptance)

    def test_deployment_stale_or_unavailable_fails_closed(self) -> None:
        deployment = self.client.objects[("deployment.apps", "coding-agent-api")]
        deployment["status"]["observedGeneration"] = 2
        self.assert_category("deployment-invalid", self.run_acceptance)
        self.client = FakeKubectlClient(self.expected)
        deployment = self.client.objects[("deployment.apps", "coding-agent-api")]
        deployment["status"]["availableReplicas"] = 1
        self.assert_category("deployment-invalid", self.run_acceptance)

    def test_application_and_sandbox_image_drift_fail_closed(self) -> None:
        deployment = self.client.objects[("deployment.apps", "coding-agent-api")]
        deployment["spec"]["template"]["spec"]["containers"][0]["image"] = "registry.example.com/other@sha256:" + "e" * 64
        self.assert_category("application-image-mismatch", self.run_acceptance)
        self.client = FakeKubectlClient(self.expected)
        config = self.client.objects[("configmap", "coding-agent-worker-config")]
        config["data"]["AgentExecution__DockerImage"] = "registry.example.com/other@sha256:" + "e" * 64
        self.assert_category("sandbox-image-mismatch", self.run_acceptance)

    def test_operator_listener_setting_missing_or_drifted_fails_closed_with_reviewed_digest(self) -> None:
        for setting, reviewed in runner.EXPECTED_OPERATOR_LISTENER_CONFIGURATION.items():
            with self.subTest(setting=setting, mutation="missing"):
                self.setUp()
                config = self.client.objects[("configmap", "coding-agent-api-config")]
                del config["data"][setting]
                self.expected = dataclasses.replace(
                    self.expected,
                    api_config_sha256=validator.config_map_data_sha256(
                        "coding-agent-api-config",
                        config["data"],
                    ),
                )
                self.client.expected = self.expected
                self.assert_category("configuration-invalid", self.run_acceptance)

            with self.subTest(setting=setting, mutation="drift"):
                self.setUp()
                config = self.client.objects[("configmap", "coding-agent-api-config")]
                config["data"][setting] = "1" if reviewed != "1" else "2"
                self.expected = dataclasses.replace(
                    self.expected,
                    api_config_sha256=validator.config_map_data_sha256(
                        "coding-agent-api-config",
                        config["data"],
                    ),
                )
                self.client.expected = self.expected
                self.assert_category("configuration-invalid", self.run_acceptance)

    def test_operator_listener_setting_wrong_configmap_fails_closed_with_reviewed_digest(self) -> None:
        for setting in runner.EXPECTED_OPERATOR_LISTENER_CONFIGURATION:
            for config_name, digest_field in (
                ("coding-agent-config", "shared_config_sha256"),
                ("coding-agent-worker-config", "worker_config_sha256"),
            ):
                with self.subTest(setting=setting, config_map=config_name):
                    self.setUp()
                    config = self.client.objects[("configmap", config_name)]
                    config["data"][setting] = "1"
                    self.expected = dataclasses.replace(
                        self.expected,
                        **{
                            digest_field: validator.config_map_data_sha256(
                                config_name,
                                config["data"],
                            )
                        },
                    )
                    self.client.expected = self.expected
                    self.assert_category("configuration-invalid", self.run_acceptance)

    def test_operator_listener_setting_workload_override_fails_closed(self) -> None:
        for setting in runner.EXPECTED_OPERATOR_LISTENER_CONFIGURATION:
            for role in ("api", "worker"):
                with self.subTest(setting=setting, workload=role):
                    self.setUp()
                    deployment = self.client.objects[("deployment.apps", f"coding-agent-{role}")]
                    deployment["spec"]["template"]["spec"]["containers"][0]["env"].append(
                        {"name": setting, "value": "1"}
                    )
                    self.assert_category("configuration-invalid", self.run_acceptance)

    def test_missing_http_transport_setting_fails_closed_even_with_reviewed_digest(self) -> None:
        for setting in runner.EXPECTED_HTTP_TRANSPORT_CONFIGURATION:
            with self.subTest(setting=setting):
                self.setUp()
                config = self.client.objects[("configmap", "coding-agent-config")]
                del config["data"][setting]
                self.expected = dataclasses.replace(
                    self.expected,
                    shared_config_sha256=validator.config_map_data_sha256(
                        "coding-agent-config",
                        config["data"],
                    ),
                )
                self.client.expected = self.expected

                self.assert_category("configuration-invalid", self.run_acceptance)

    def test_http_transport_setting_drift_fails_closed_even_with_reviewed_digest(self) -> None:
        for setting, reviewed in runner.EXPECTED_HTTP_TRANSPORT_CONFIGURATION.items():
            with self.subTest(setting=setting):
                self.setUp()
                config = self.client.objects[("configmap", "coding-agent-config")]
                config["data"][setting] = "1" if reviewed != "1" else "2"
                self.expected = dataclasses.replace(
                    self.expected,
                    shared_config_sha256=validator.config_map_data_sha256(
                        "coding-agent-config",
                        config["data"],
                    ),
                )
                self.client.expected = self.expected

                self.assert_category("configuration-invalid", self.run_acceptance)

    def test_http_transport_setting_role_override_fails_with_reviewed_digest(self) -> None:
        roles = (
            ("coding-agent-api-config", "api_config_sha256"),
            ("coding-agent-worker-config", "worker_config_sha256"),
        )
        for setting in runner.EXPECTED_HTTP_TRANSPORT_CONFIGURATION:
            for config_name, digest_field in roles:
                with self.subTest(setting=setting, config_map=config_name):
                    self.setUp()
                    config = self.client.objects[("configmap", config_name)]
                    config["data"][setting] = "1"
                    self.expected = dataclasses.replace(
                        self.expected,
                        **{
                            digest_field: validator.config_map_data_sha256(
                                config_name,
                                config["data"],
                            )
                        },
                    )
                    self.client.expected = self.expected

                    self.assert_category("configuration-invalid", self.run_acceptance)

    def test_http_transport_setting_workload_override_fails_closed(self) -> None:
        for setting in runner.EXPECTED_HTTP_TRANSPORT_CONFIGURATION:
            for role in ("api", "worker"):
                with self.subTest(setting=setting, workload=role):
                    self.setUp()
                    deployment = self.client.objects[("deployment.apps", f"coding-agent-{role}")]
                    deployment["spec"]["template"]["spec"]["containers"][0]["env"].append(
                        {
                            "name": setting,
                            "value": "1",
                        }
                    )

                    self.assert_category("configuration-invalid", self.run_acceptance)

    def test_missing_management_listener_setting_fails_closed_even_with_reviewed_digest(self) -> None:
        for setting in runner.EXPECTED_MANAGEMENT_LISTENER_CONFIGURATION:
            with self.subTest(setting=setting):
                self.setUp()
                config = self.client.objects[("configmap", "coding-agent-config")]
                del config["data"][setting]
                self.expected = dataclasses.replace(
                    self.expected,
                    shared_config_sha256=validator.config_map_data_sha256(
                        "coding-agent-config",
                        config["data"],
                    ),
                )
                self.client.expected = self.expected

                self.assert_category("configuration-invalid", self.run_acceptance)

    def test_management_listener_setting_drift_fails_closed_even_with_reviewed_digest(self) -> None:
        for setting, reviewed in runner.EXPECTED_MANAGEMENT_LISTENER_CONFIGURATION.items():
            with self.subTest(setting=setting):
                self.setUp()
                config = self.client.objects[("configmap", "coding-agent-config")]
                config["data"][setting] = "false" if reviewed == "true" else "8082"
                self.expected = dataclasses.replace(
                    self.expected,
                    shared_config_sha256=validator.config_map_data_sha256(
                        "coding-agent-config",
                        config["data"],
                    ),
                )
                self.client.expected = self.expected

                self.assert_category("configuration-invalid", self.run_acceptance)

    def test_management_listener_setting_role_override_fails_with_reviewed_digest(self) -> None:
        roles = (
            ("coding-agent-api-config", "api_config_sha256"),
            ("coding-agent-worker-config", "worker_config_sha256"),
        )
        for setting in runner.EXPECTED_MANAGEMENT_LISTENER_CONFIGURATION:
            for config_name, digest_field in roles:
                with self.subTest(setting=setting, config_map=config_name):
                    self.setUp()
                    config = self.client.objects[("configmap", config_name)]
                    config["data"][setting] = "8082"
                    self.expected = dataclasses.replace(
                        self.expected,
                        **{
                            digest_field: validator.config_map_data_sha256(
                                config_name,
                                config["data"],
                            )
                        },
                    )
                    self.client.expected = self.expected

                    self.assert_category("configuration-invalid", self.run_acceptance)

    def test_management_listener_setting_workload_override_fails_closed(self) -> None:
        for setting in runner.EXPECTED_MANAGEMENT_LISTENER_CONFIGURATION:
            for role in ("api", "worker"):
                with self.subTest(setting=setting, workload=role):
                    self.setUp()
                    deployment = self.client.objects[("deployment.apps", f"coding-agent-{role}")]
                    deployment["spec"]["template"]["spec"]["containers"][0]["env"].append(
                        {
                            "name": setting,
                            "value": "8082",
                        }
                    )

                    self.assert_category("configuration-invalid", self.run_acceptance)

    def test_otlp_endpoint_tls_drift_fails_closed_even_with_reviewed_digest(self) -> None:
        config = self.client.objects[("configmap", "coding-agent-config")]
        config["data"][
            "OpenTelemetry__Otlp__Endpoint"
        ] = "http://otel-collector.observability.svc.cluster.local:4317"
        self.expected = dataclasses.replace(
            self.expected,
            shared_config_sha256=validator.config_map_data_sha256(
                "coding-agent-config",
                config["data"],
            ),
        )
        self.client.expected = self.expected

        self.assert_category("configuration-invalid", self.run_acceptance)

    def test_otlp_insecure_opt_in_drift_fails_closed_even_with_reviewed_digest(self) -> None:
        config = self.client.objects[("configmap", "coding-agent-config")]
        config["data"]["OpenTelemetry__Otlp__AllowInsecureEndpoint"] = "true"
        self.expected = dataclasses.replace(
            self.expected,
            shared_config_sha256=validator.config_map_data_sha256(
                "coding-agent-config",
                config["data"],
            ),
        )
        self.client.expected = self.expected

        self.assert_category("configuration-invalid", self.run_acceptance)

    def test_otlp_compression_drift_fails_closed_even_with_reviewed_digest(self) -> None:
        config = self.client.objects[("configmap", "coding-agent-config")]
        config["data"]["OpenTelemetry__Otlp__Compression"] = "Gzip"
        self.expected = dataclasses.replace(
            self.expected,
            shared_config_sha256=validator.config_map_data_sha256(
                "coding-agent-config",
                config["data"],
            ),
        )
        self.client.expected = self.expected

        self.assert_category("configuration-invalid", self.run_acceptance)

    def test_mutable_env_from_configmap_fails_closed(self) -> None:
        config = self.client.objects[("configmap", "coding-agent-config")]
        config["immutable"] = False

        self.assert_category("configuration-invalid", self.run_acceptance)

    def test_runtime_profiler_environment_fails_even_with_reviewed_digest(self) -> None:
        config = self.client.objects[("configmap", "coding-agent-config")]
        config["data"]["CORECLR_PROFILER_PATH"] = "/private/tenant-profiler.so"
        self.expected = dataclasses.replace(
            self.expected,
            shared_config_sha256=validator.config_map_data_sha256(
                "coding-agent-config",
                config["data"],
            ),
        )
        self.client.expected = self.expected

        self.assert_category("configuration-invalid", self.run_acceptance)

    def test_runtime_auto_instrumentation_prefix_fails_even_with_reviewed_digest(self) -> None:
        config = self.client.objects[("configmap", "coding-agent-worker-config")]
        config["data"]["OTEL_DOTNET_AUTO_HOME"] = "/private/otel-auto"
        self.expected = dataclasses.replace(
            self.expected,
            worker_config_sha256=validator.config_map_data_sha256(
                "coding-agent-worker-config",
                config["data"],
            ),
        )
        self.client.expected = self.expected

        self.assert_category("configuration-invalid", self.run_acceptance)

    def test_workload_runtime_instrumentation_environment_fails_closed(self) -> None:
        cases = (
            ("DOTNET_STARTUP_HOOKS", "/private/tenant-hook.dll"),
            ("OTEL_DOTNET_EXPERIMENTAL_HTTPCLIENT_ENABLE_TRACE_CONTEXT_PROPAGATION", "true"),
        )
        for name, value in cases:
            with self.subTest(name=name):
                self.client = FakeKubectlClient(self.expected)
                deployment = self.client.objects[("deployment.apps", "coding-agent-worker")]
                deployment["spec"]["template"]["spec"]["containers"][0]["env"].append(
                    {"name": name, "value": value}
                )

                self.assert_category("configuration-invalid", self.run_acceptance)

    def test_shared_otlp_headers_environment_fails_even_with_reviewed_digest(self) -> None:
        config = self.client.objects[("configmap", "coding-agent-config")]
        config["data"]["OTEL_EXPORTER_OTLP_HEADERS"] = "Authorization=Bearer%20tenant-secret"
        self.expected = dataclasses.replace(
            self.expected,
            shared_config_sha256=validator.config_map_data_sha256(
                "coding-agent-config",
                config["data"],
            ),
        )
        self.client.expected = self.expected

        self.assert_category("configuration-invalid", self.run_acceptance)

    def test_role_otlp_timeout_environment_fails_even_with_reviewed_digest(self) -> None:
        config = self.client.objects[("configmap", "coding-agent-api-config")]
        config["data"]["OTEL_EXPORTER_OTLP_TIMEOUT"] = "1"
        self.expected = dataclasses.replace(
            self.expected,
            api_config_sha256=validator.config_map_data_sha256(
                "coding-agent-api-config",
                config["data"],
            ),
        )
        self.client.expected = self.expected

        self.assert_category("configuration-invalid", self.run_acceptance)

    def test_workload_signal_otlp_protocol_environment_fails_closed(self) -> None:
        deployment = self.client.objects[("deployment.apps", "coding-agent-worker")]
        deployment["spec"]["template"]["spec"]["containers"][0]["env"].append(
            {
                "name": "OTEL_EXPORTER_OTLP_TRACES_PROTOCOL",
                "value": "http/protobuf",
            }
        )

        self.assert_category("configuration-invalid", self.run_acceptance)

    def test_role_otlp_client_certificate_environment_fails_even_with_reviewed_digest(self) -> None:
        config = self.client.objects[("configmap", "coding-agent-api-config")]
        config["data"][
            "OTEL_EXPORTER_OTLP_CLIENT_CERTIFICATE"
        ] = "/private/tenant-a/client.pem"
        self.expected = dataclasses.replace(
            self.expected,
            api_config_sha256=validator.config_map_data_sha256(
                "coding-agent-api-config",
                config["data"],
            ),
        )
        self.client.expected = self.expected

        self.assert_category("configuration-invalid", self.run_acceptance)

    def test_workload_otlp_client_key_environment_fails_closed(self) -> None:
        deployment = self.client.objects[("deployment.apps", "coding-agent-worker")]
        deployment["spec"]["template"]["spec"]["containers"][0]["env"].append(
            {
                "name": "OTEL_EXPORTER_OTLP_CLIENT_KEY",
                "value": "/private/tenant-a/client.key",
            }
        )

        self.assert_category("configuration-invalid", self.run_acceptance)

    def test_metric_temporality_drift_fails_closed_even_with_reviewed_digest(self) -> None:
        config = self.client.objects[("configmap", "coding-agent-config")]
        config["data"]["OpenTelemetry__Otlp__MetricTemporalityPreference"] = "Delta"
        self.expected = dataclasses.replace(
            self.expected,
            shared_config_sha256=validator.config_map_data_sha256(
                "coding-agent-config",
                config["data"],
            ),
        )
        self.client.expected = self.expected

        self.assert_category("configuration-invalid", self.run_acceptance)

    def test_default_histogram_aggregation_drift_fails_closed_even_with_reviewed_digest(self) -> None:
        config = self.client.objects[("configmap", "coding-agent-config")]
        config["data"][
            "OpenTelemetry__Otlp__MetricDefaultHistogramAggregation"
        ] = "Base2ExponentialBucketHistogram"
        self.expected = dataclasses.replace(
            self.expected,
            shared_config_sha256=validator.config_map_data_sha256(
                "coding-agent-config",
                config["data"],
            ),
        )
        self.client.expected = self.expected

        self.assert_category("configuration-invalid", self.run_acceptance)

    def test_unreviewed_config_key_or_binary_data_fails_closed(self) -> None:
        config = self.client.objects[("configmap", "coding-agent-api-config")]
        config["data"]["AgentApi__UnexpectedOverride"] = "true"
        self.assert_category("configuration-digest-mismatch", self.run_acceptance)
        self.client = FakeKubectlClient(self.expected)
        config = self.client.objects[("configmap", "coding-agent-worker-config")]
        config["binaryData"] = {"payload": "AA=="}
        self.assert_category("configuration-invalid", self.run_acceptance)

    def test_route_secret_probe_budget_and_service_target_port_drift_fail_closed(self) -> None:
        deployment = self.client.objects[("deployment.apps", "coding-agent-worker")]
        deployment["spec"]["template"]["spec"]["volumes"][0]["secret"]["secretName"] = "coding-agent-deployment-route-v20260822-2"
        self.assert_category("route-secret-mismatch", self.run_acceptance)
        self.client = FakeKubectlClient(self.expected)
        deployment = self.client.objects[("deployment.apps", "coding-agent-api")]
        deployment["spec"]["template"]["spec"]["containers"][0]["readinessProbe"]["timeoutSeconds"] = 6
        self.assert_category("deployment-invalid", self.run_acceptance)
        self.client = FakeKubectlClient(self.expected)
        service = self.client.objects[("service", "coding-agent")]
        service["spec"]["ports"][0]["targetPort"] = 8080
        self.assert_category("service-invalid", self.run_acceptance)

    def test_tls_secret_role_identity_and_materializer_contract_fail_closed(self) -> None:
        cases = (
            (
                "api-worker-otlp-identity",
                "api",
                lambda spec: self.named_item(spec["volumes"], "otlp-client-tls-source")["secret"].update(
                    {"secretName": self.expected.worker_otlp_client_tls_secret}
                ),
                "deployment-invalid",
            ),
            (
                "worker-api-otlp-identity",
                "worker",
                lambda spec: self.named_item(spec["volumes"], "otlp-client-tls-source")["secret"].update(
                    {"secretName": self.expected.api_otlp_client_tls_secret}
                ),
                "deployment-invalid",
            ),
            (
                "docker-secret-mismatch",
                "worker",
                lambda spec: self.named_item(spec["volumes"], "docker-client-tls-source")["secret"].update(
                    {"secretName": "coding-agent-docker-client-tls-v20260826-2"}
                ),
                "deployment-invalid",
            ),
            (
                "init-command-drift",
                "api",
                lambda spec: self.named_item(spec["initContainers"], "materialize-otlp-client-tls")["command"].__setitem__(
                    2,
                    self.named_item(spec["initContainers"], "materialize-otlp-client-tls")["command"][2] + "exit 0\n",
                ),
                "deployment-invalid",
            ),
            (
                "init-image-drift",
                "worker",
                lambda spec: self.named_item(spec["initContainers"], "materialize-otlp-client-tls").update(
                    {"image": "registry.example.com/coding-agent-system/coding-agent@sha256:" + "e" * 64}
                ),
                "application-image-mismatch",
            ),
            (
                "source-mounted-by-application",
                "api",
                lambda spec: spec["containers"][0]["volumeMounts"].append({
                    "name": "otlp-client-tls-source",
                    "mountPath": "/var/run/coding-agent/otlp-client-source",
                    "readOnly": True,
                }),
                "deployment-invalid",
            ),
            (
                "disk-backed-material",
                "worker",
                lambda spec: self.named_item(spec["volumes"], "docker-client-tls-material")["emptyDir"].pop("medium"),
                "deployment-invalid",
            ),
            (
                "writable-material-mount",
                "worker",
                lambda spec: self.named_item(spec["containers"][0]["volumeMounts"], "otlp-client-tls-material").update(
                    {"readOnly": False}
                ),
                "deployment-invalid",
            ),
            (
                "private-key-projection-mode",
                "api",
                lambda spec: self.named_item(spec["volumes"], "otlp-client-tls-source")["secret"]["items"][2].update(
                    {"mode": 292}
                ),
                "deployment-invalid",
            ),
            (
                "missing-supplemental-groups-policy",
                "api",
                lambda spec: spec["securityContext"].pop("supplementalGroupsPolicy"),
                "deployment-invalid",
            ),
        )
        for label, role, mutate, category in cases:
            with self.subTest(label=label):
                self.client = FakeKubectlClient(self.expected)
                mutate(self.workload_spec(role))
                self.assert_category(category, self.run_acceptance)

    def test_unexpected_init_or_ephemeral_container_fails_closed(self) -> None:
        spec = self.workload_spec("api")
        unexpected = copy.deepcopy(spec["initContainers"][0])
        unexpected["name"] = "unexpected-materializer"
        spec["initContainers"].append(unexpected)
        self.assert_category("deployment-invalid", self.run_acceptance)

        self.client = FakeKubectlClient(self.expected)
        spec = self.workload_spec("worker")
        spec["ephemeralContainers"] = [{"name": "debugger", "image": self.expected.application_image}]
        self.assert_category("deployment-invalid", self.run_acceptance)

    def test_old_replicaset_restart_not_ready_and_terminating_pods_fail_closed(self) -> None:
        selector = "app.kubernetes.io/name=coding-agent,app.kubernetes.io/component=api"
        pod = self.client.lists[("pods", selector)]["items"][0]
        pod["metadata"]["ownerReferences"][0]["uid"] = uid(999)
        self.assert_category("pod-invalid", self.run_acceptance)
        self.client = FakeKubectlClient(self.expected)
        pod = self.client.lists[("pods", selector)]["items"][0]
        pod["status"]["containerStatuses"][0]["restartCount"] = 1
        self.assert_category("pod-invalid", self.run_acceptance)
        self.client = FakeKubectlClient(self.expected)
        pod = self.client.lists[("pods", selector)]["items"][0]
        next(item for item in pod["status"]["conditions"] if item["type"] == "Ready")["status"] = "False"
        self.assert_category("pod-invalid", self.run_acceptance)
        self.client = FakeKubectlClient(self.expected)
        pod = self.client.lists[("pods", selector)]["items"][0]
        pod["metadata"]["deletionTimestamp"] = "2026-08-22T01:00:00Z"
        self.assert_category("pod-invalid", self.run_acceptance)

    def test_tls_materializer_runtime_status_fails_closed(self) -> None:
        selector = "app.kubernetes.io/name=coding-agent,app.kubernetes.io/component=worker"
        cases = (
            (
                "missing-statuses",
                lambda status: status.pop("initContainerStatuses"),
                "pod-invalid",
            ),
            (
                "reordered-statuses",
                lambda status: status["initContainerStatuses"].reverse(),
                "pod-invalid",
            ),
            (
                "unexpected-status",
                lambda status: status["initContainerStatuses"].append(
                    copy.deepcopy(status["initContainerStatuses"][0])
                ),
                "pod-invalid",
            ),
            (
                "restart",
                lambda status: status["initContainerStatuses"][0].update({"restartCount": 1}),
                "pod-invalid",
            ),
            (
                "prior-state",
                lambda status: status["initContainerStatuses"][0].update({
                    "lastState": {"terminated": {"exitCode": 1, "reason": "Error"}}
                }),
                "pod-invalid",
            ),
            (
                "still-running",
                lambda status: status["initContainerStatuses"][0].update({
                    "state": {"running": {"startedAt": "2026-08-22T00:00:00Z"}}
                }),
                "pod-invalid",
            ),
            (
                "waiting",
                lambda status: status["initContainerStatuses"][0].update({
                    "state": {"waiting": {"reason": "CrashLoopBackOff"}}
                }),
                "pod-invalid",
            ),
            (
                "nonzero-exit",
                lambda status: status["initContainerStatuses"][0]["state"]["terminated"].update(
                    {"exitCode": 1}
                ),
                "pod-invalid",
            ),
            (
                "wrong-reason",
                lambda status: status["initContainerStatuses"][0]["state"]["terminated"].update(
                    {"reason": "Error"}
                ),
                "pod-invalid",
            ),
            (
                "signal",
                lambda status: status["initContainerStatuses"][0]["state"]["terminated"].update(
                    {"signal": 9}
                ),
                "pod-invalid",
            ),
            (
                "runtime-image-drift",
                lambda status: status["initContainerStatuses"][0].update({
                    "image": "registry.example.com/coding-agent-system/coding-agent@sha256:" + "e" * 64
                }),
                "application-image-mismatch",
            ),
            (
                "non-digest-image-id",
                lambda status: status["initContainerStatuses"][0].update({"imageID": "containerd://latest"}),
                "pod-invalid",
            ),
        )
        for label, mutate, category in cases:
            with self.subTest(label=label):
                self.client = FakeKubectlClient(self.expected)
                pod = self.client.lists[("pods", selector)]["items"][0]
                mutate(pod["status"])
                self.assert_category(category, self.run_acceptance)

    def test_api_pods_must_span_two_nodes(self) -> None:
        selector = "app.kubernetes.io/name=coding-agent,app.kubernetes.io/component=api"
        pods = self.client.lists[("pods", selector)]["items"]
        pods[1]["spec"]["nodeName"] = pods[0]["spec"]["nodeName"]
        self.assert_category("pod-invalid", self.run_acceptance)

    def test_endpoint_slice_old_uid_missing_pod_and_missing_sandbox_endpoint_fail_closed(self) -> None:
        selector = "kubernetes.io/service-name=coding-agent"
        endpoint_slice = self.client.lists[("endpointslices.discovery.k8s.io", selector)]["items"][0]
        endpoint_slice["endpoints"][0]["targetRef"]["uid"] = uid(999)
        self.assert_category("endpoints-invalid", self.run_acceptance)
        self.client = FakeKubectlClient(self.expected)
        endpoint_slice = self.client.lists[("endpointslices.discovery.k8s.io", selector)]["items"][0]
        endpoint_slice["endpoints"].pop()
        self.assert_category("endpoints-invalid", self.run_acceptance)
        self.client = FakeKubectlClient(self.expected)
        selector = "kubernetes.io/service-name=coding-agent-docker-sandbox"
        endpoint_slice = self.client.lists[("endpointslices.discovery.k8s.io", selector)]["items"][0]
        endpoint_slice["endpoints"][0]["conditions"]["ready"] = False
        self.assert_category("endpoints-invalid", self.run_acceptance)

    def test_api_and_worker_pdb_contracts_fail_closed(self) -> None:
        api = self.client.objects[("poddisruptionbudget.policy", "coding-agent-api")]
        api["status"]["disruptionsAllowed"] = 0
        self.assert_category("pdb-invalid", self.run_acceptance)
        self.client = FakeKubectlClient(self.expected)
        worker = self.client.objects[("poddisruptionbudget.policy", "coding-agent-worker")]
        worker["status"]["disruptionsAllowed"] = 1
        self.assert_category("pdb-invalid", self.run_acceptance)

    def test_live_network_policy_specs_and_additive_set_fail_closed(self) -> None:
        key = ("networkpolicies.networking.k8s.io", None)

        def policy(name: str) -> dict[str, object]:
            return next(
                item
                for item in self.client.lists[key]["items"]
                if item["metadata"]["name"] == name
            )

        mutations = (
            ("extra-policy", lambda: self.client.lists[key]["items"].append(copy.deepcopy(policy("default-deny")))),
            ("wrong-api-version", lambda: policy("default-deny").update({"apiVersion": "networking.k8s.io/v1beta1"})),
            ("wrong-namespace", lambda: policy("default-deny")["metadata"].update({"namespace": "other-system"})),
            ("terminating", lambda: policy("default-deny")["metadata"].update({"deletionTimestamp": "2026-08-22T01:00:00Z"})),
            ("default-deny-drift", lambda: policy("default-deny")["spec"].update({"policyTypes": ["Ingress"]})),
            ("api-ingress-wildcard-peer", lambda: policy("allow-api-ingress")["spec"]["ingress"][0]["from"].append({"podSelector": {"matchLabels": {"app": "other"}}})),
            ("api-ingress-selector-split", lambda: policy("allow-api-ingress")["spec"]["ingress"][0].update({
                "from": [
                    {"namespaceSelector": {"matchLabels": {"kubernetes.io/metadata.name": "ingress-nginx"}}, "podSelector": {"matchLabels": {"app": "placeholder"}}},
                    {"podSelector": {"matchLabels": {"app.kubernetes.io/name": "ingress-nginx", "app.kubernetes.io/component": "controller"}}},
                ]
            })),
            ("worker-provider-443", lambda: policy("allow-worker-egress")["spec"]["egress"].append({
                "to": [{"ipBlock": {"cidr": "203.0.113.0/24"}}],
                "ports": [{"protocol": "TCP", "port": 443}],
            })),
            ("worker-proxy-label-drift", lambda: next(
                rule for rule in policy("allow-worker-egress")["spec"]["egress"]
                if rule["ports"] == [{"protocol": "TCP", "port": 3128}]
            )["to"][0]["podSelector"]["matchLabels"].pop("app.kubernetes.io/component")),
            ("wildcard-sql", lambda: next(
                rule for rule in policy("allow-api-egress")["spec"]["egress"]
                if "ipBlock" in rule["to"][0]
            )["to"][0]["ipBlock"].update({"cidr": "0.0.0.0/0"})),
            ("sql-cidr-mismatch", lambda: next(
                rule for rule in policy("allow-sql-migration-egress")["spec"]["egress"]
                if "ipBlock" in rule["to"][0]
            )["to"][0]["ipBlock"].update({"cidr": "198.51.100.0/24"})),
            ("extra-spec-field", lambda: policy("allow-api-egress")["spec"].update({"ingress": []})),
        )
        for label, mutate in mutations:
            with self.subTest(label=label):
                self.client = FakeKubectlClient(self.expected)
                mutate()
                self.assert_category("networkpolicy-invalid", self.run_acceptance)

    def test_network_policy_rule_and_peer_reordering_is_semantically_stable(self) -> None:
        key = ("networkpolicies.networking.k8s.io", None)
        worker = next(
            item
            for item in self.client.lists[key]["items"]
            if item["metadata"]["name"] == "allow-worker-egress"
        )
        worker["spec"]["egress"].reverse()
        dns_rule = next(rule for rule in worker["spec"]["egress"] if len(rule["ports"]) == 2)
        dns_rule["ports"].reverse()

        document = self.run_acceptance()

        validator.validate_passed_document(document, self.expected)
        self.assertEqual(len(validator.REQUIRED_NETWORK_POLICIES), document["networkPolicies"]["observedCount"])
        self.assertEqual(self.expected.network_policy_specs_sha256, document["networkPolicies"]["specsSha256"])

    def test_offline_evidence_rejects_additional_network_policy_count(self) -> None:
        document = self.run_acceptance()
        document["networkPolicies"]["observedCount"] += 1

        with self.assertRaisesRegex(ValueError, "additive policy set"):
            validator.validate_passed_document(document, self.expected)

    def test_consistent_bounded_but_unapproved_sql_cidr_fails_release_digest_binding(self) -> None:
        key = ("networkpolicies.networking.k8s.io", None)
        for item in self.client.lists[key]["items"]:
            if item["metadata"]["name"] not in network_policy_contract.SQL_POLICY_NAMES:
                continue
            for rule in item["spec"]["egress"]:
                peer = rule["to"][0]
                if "ipBlock" in peer:
                    peer["ipBlock"]["cidr"] = "198.51.100.0/24"

        self.assert_category("networkpolicy-digest-mismatch", self.run_acceptance)

    def test_expected_network_policy_digest_drift_fails_closed(self) -> None:
        wrong = copy.copy(self.expected)
        replacement = "e" * 64
        if replacement == self.expected.network_policy_specs_sha256:
            replacement = "f" * 64
        object.__setattr__(wrong, "network_policy_specs_sha256", replacement)

        self.assert_category(
            "networkpolicy-digest-mismatch",
            lambda: runner.run_acceptance(wrong, self.client, self.token_credential_id),
        )

    def test_offline_evidence_rejects_network_policy_digest_tamper(self) -> None:
        document = self.run_acceptance()
        document["networkPolicies"]["specsSha256"] = "e" * 64

        with self.assertRaisesRegex(ValueError, "protected release expectation"):
            validator.validate_passed_document(document, self.expected)

    def test_current_pod_warning_event_fails_closed(self) -> None:
        selector = "app.kubernetes.io/name=coding-agent,app.kubernetes.io/component=api"
        pod_uid = self.client.lists[("pods", selector)]["items"][0]["metadata"]["uid"]
        self.client.lists[("events", None)]["items"] = [{
            "type": "Warning",
            "involvedObject": {"uid": pod_uid},
            "message": "sensitive cluster message",
        }]
        self.assert_category("warning-events", self.run_acceptance)

    def test_public_health_route_exposure_fails_closed(self) -> None:
        self.client.public_health_exposed = True

        self.assert_category("public-health-exposed", self.run_acceptance)

    def test_offline_evidence_rejects_public_health_isolation_tamper(self) -> None:
        document = self.run_acceptance()
        document["health"][0]["publicHealthRouteRejected"] = False

        with self.assertRaisesRegex(ValueError, "public-listener rejection"):
            validator.validate_passed_document(document, self.expected)

    def test_health_missing_extra_and_degraded_checks_fail_closed(self) -> None:
        selector = "app.kubernetes.io/name=coding-agent,app.kubernetes.io/component=api"
        pod_name = self.client.lists[("pods", selector)]["items"][0]["metadata"]["name"]
        base_checks = {
            name: {"status": "Healthy", "description": None, "durationMilliseconds": 0.1}
            for name in validator.API_CHECKS
        }
        missing = dict(base_checks)
        missing.pop(next(iter(missing)))
        self.client.health_overrides[(pod_name, "/health/ready")] = {
            "status": "Healthy",
            "durationMilliseconds": 1,
            "correlationId": "hidden",
            "checks": missing,
        }
        self.assert_category("health-invalid", self.run_acceptance)
        self.client = FakeKubectlClient(self.expected)
        extra = dict(base_checks)
        extra["unexpected"] = {"status": "Healthy", "description": None, "durationMilliseconds": 0.1}
        self.client.health_overrides[(pod_name, "/health/ready")] = {
            "status": "Healthy",
            "durationMilliseconds": 1,
            "correlationId": "hidden",
            "checks": extra,
        }
        self.assert_category("health-invalid", self.run_acceptance)
        self.client = FakeKubectlClient(self.expected)
        degraded = copy.deepcopy(base_checks)
        degraded[next(iter(degraded))]["status"] = "Degraded"
        self.client.health_overrides[(pod_name, "/health/ready")] = {
            "status": "Healthy",
            "durationMilliseconds": 1,
            "correlationId": "hidden",
            "checks": degraded,
        }
        self.assert_category("health-invalid", self.run_acceptance)

    def test_image_id_contract_accepts_common_runtime_forms_only(self) -> None:
        digest = "a" * 64
        for value in (
            f"docker-pullable://repo/image@sha256:{digest}",
            f"containerd://sha256:{digest}",
            f"repo/image@sha256:{digest}",
            f"sha256:{digest}",
        ):
            self.assertIsNotNone(runner.IMAGE_ID.fullmatch(value), value)
        self.assertIsNone(runner.IMAGE_ID.fullmatch("docker://repo/image:latest"))

    def test_existing_or_symlink_output_directory_is_rejected(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            root = Path(raw)
            kubectl = root / "kubectl"
            kubeconfig = root / "kubeconfig"
            kubectl.write_bytes(b"kubectl")
            kubeconfig.write_text("config", encoding="utf-8", newline="\n")
            if os.name != "nt":
                kubeconfig.chmod(0o600)
            digest = hashlib.sha256(kubectl.read_bytes()).hexdigest()
            existing = root / "existing"
            existing.mkdir()
            self.assert_category(
                "output-unsafe",
                lambda: runner.validate_local_paths(kubectl, kubeconfig, existing, digest),
            )
            candidate = root / "candidate"
            with mock.patch.object(runner.os.path, "lexists", return_value=True):
                self.assert_category(
                    "output-unsafe",
                    lambda: runner.validate_local_paths(kubectl, kubeconfig, candidate, digest),
                )

    def test_private_snapshot_survives_source_replacement_and_cleans_exactly(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            root = Path(raw)
            kubectl = root / "kubectl"
            kubeconfig = root / "kubeconfig"
            original_kubectl = b"reviewed-kubectl"
            original_kubeconfig = b"reviewed-kubeconfig"
            kubectl.write_bytes(original_kubectl)
            kubeconfig.write_bytes(original_kubeconfig)
            if os.name != "nt":
                kubeconfig.chmod(0o600)
            snapshot = runner.validate_local_paths(
                kubectl,
                kubeconfig,
                root / "evidence",
                hashlib.sha256(original_kubectl).hexdigest(),
            )
            kubectl.write_bytes(b"replaced-kubectl")
            kubeconfig.write_bytes(b"replaced-kubeconfig")
            runtime = runner.create_private_runtime(root, snapshot)
            self.assertEqual(original_kubectl, runtime.kubectl.read_bytes())
            self.assertEqual(original_kubeconfig, runtime.kubeconfig.read_bytes())
            self.assertTrue(runtime.cache.is_dir())
            runner.cleanup_private_runtime(runtime)
            self.assertFalse(runtime.directory.exists())

    def test_main_audits_private_snapshot_before_network_acceptance(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            root = Path(raw)
            kubectl = root / "kubectl"
            kubeconfig = root / "kubeconfig"
            output = root / "evidence"
            kubectl.write_bytes(b"reviewed-kubectl")
            kubeconfig.write_bytes(b"reviewed-kubeconfig")
            if os.name != "nt":
                kubeconfig.chmod(0o600)
            arguments = [
                "run_kubernetes_target_acceptance.py",
                "--kubectl", str(kubectl),
                "--kubeconfig", str(kubeconfig),
                "--output-dir", str(output),
                "--context", self.expected.context,
                "--namespace", self.expected.namespace,
                "--expected-kube-system-uid", self.expected.kube_system_uid,
                "--expected-namespace-uid", self.expected.namespace_uid,
                "--expected-application-image", self.expected.application_image,
                "--expected-sandbox-image", self.expected.sandbox_image,
                "--expected-route-secret", self.expected.route_secret,
                "--expected-docker-client-tls-secret", self.expected.docker_client_tls_secret,
                "--expected-api-otlp-client-tls-secret", self.expected.api_otlp_client_tls_secret,
                "--expected-worker-otlp-client-tls-secret", self.expected.worker_otlp_client_tls_secret,
                "--source-commit", self.expected.source_commit,
                "--change-id", self.expected.change_id,
                "--expected-api-replicas", str(self.expected.api_replicas),
                "--expected-worker-replicas", str(self.expected.worker_replicas),
                "--expected-kubectl-sha256", hashlib.sha256(b"reviewed-kubectl").hexdigest(),
                "--expected-api-server", self.expected.api_server,
                "--expected-cluster-ca-sha256", self.expected.cluster_ca_sha256,
                "--expected-client-version", self.expected.client_version,
                "--expected-server-version", self.expected.server_version,
                "--expected-shared-config-sha256", self.expected.shared_config_sha256,
                "--expected-api-config-sha256", self.expected.api_config_sha256,
                "--expected-worker-config-sha256", self.expected.worker_config_sha256,
                "--expected-network-policy-specs-sha256", self.expected.network_policy_specs_sha256,
                "--expected-workspace-csi-provisioner", self.expected.workspace_csi_provisioner,
                "--expected-workspace-storage-class-uid", self.expected.workspace_storage_class_uid,
                "--expected-token-audience", self.token_audience,
            ]
            captured: dict[str, Path] = {}
            events: list[str] = []

            class CapturingClient:
                def __init__(
                    self,
                    executable: Path,
                    private_kubeconfig: Path,
                    private_cache: Path,
                    context: str,
                    namespace: str,
                ):
                    self.executable = executable
                    self.kubeconfig = private_kubeconfig
                    captured["kubectl"] = executable
                    captured["kubeconfig"] = private_kubeconfig
                    captured["cache"] = private_cache
                    self.context = context
                    self.namespace = namespace

                def close(self) -> None:
                    events.append("close")

            with (
                mock.patch.object(sys, "argv", arguments),
                mock.patch.object(runner, "require_production_platform"),
                mock.patch.object(runner, "KubectlClient", CapturingClient),
                mock.patch.object(
                    runner,
                    "audit_resolved_kubeconfig",
                    side_effect=lambda expected, client, audience: (
                        events.append("audit")
                        or runner.StaticTokenAudit(self.token_credential_id, int(self.token_now.timestamp()) + 3600)
                    ),
                ),
                mock.patch.object(
                    runner,
                    "run_acceptance",
                    side_effect=lambda expected, client, credential_id: events.append("network") or {},
                ),
                mock.patch.object(runner, "publish_evidence"),
            ):
                self.assertEqual(0, runner.main())
            self.assertEqual(["audit", "network", "close"], events)
            self.assertNotEqual(kubectl, captured["kubectl"])
            self.assertNotEqual(kubeconfig, captured["kubeconfig"])
            self.assertEqual(captured["kubectl"].parent, captured["kubeconfig"].parent)
            self.assertEqual(captured["kubectl"].parent, captured["cache"].parent)
            self.assertFalse(captured["kubectl"].parent.exists())

    def test_production_entrypoints_reject_windows_until_acl_and_handle_guards_exist(self) -> None:
        with mock.patch.object(runner.os, "name", "nt"):
            self.assert_category("platform-unsupported", runner.require_production_platform)
        with mock.patch.object(validator.os, "name", "nt"):
            with self.assertRaisesRegex(ValueError, "dedicated Linux runner"):
                validator.require_production_platform()

    def test_production_entrypoint_requires_posix_fd_primitives(self) -> None:
        required_dir_fd_operations = {
            runner.os.mkdir,
            runner.os.open,
            runner.os.rmdir,
            runner.os.stat,
            runner.os.unlink,
        }
        with (
            mock.patch.object(runner.os, "name", "posix"),
            mock.patch.object(runner.sys, "platform", "linux"),
            mock.patch.object(runner.Path, "is_dir", return_value=True),
            mock.patch.object(runner.os, "supports_dir_fd", required_dir_fd_operations),
            mock.patch.object(runner.os, "supports_fd", set()),
            mock.patch.object(runner.os, "supports_follow_symlinks", {runner.os.stat}),
        ):
            self.assert_category("platform-unsupported", runner.require_production_platform)
        with (
            mock.patch.object(runner.os, "name", "posix"),
            mock.patch.object(runner.sys, "platform", "linux"),
            mock.patch.object(runner.Path, "is_dir", return_value=True),
            mock.patch.object(runner.os, "supports_dir_fd", required_dir_fd_operations),
            mock.patch.object(runner.os, "supports_fd", {runner.os.scandir}),
            mock.patch.object(runner.os, "supports_follow_symlinks", set()),
        ):
            self.assert_category("platform-unsupported", runner.require_production_platform)

    def test_validator_cli_preserves_raw_path_for_alias_and_reparse_rejection(self) -> None:
        raw_path = Path("relative-alias") / ".." / "evidence"
        arguments = mock.Mock(evidence_dir=raw_path)
        with (
            mock.patch.object(validator.argparse.ArgumentParser, "parse_args", return_value=arguments),
            mock.patch.object(validator, "require_production_platform"),
            mock.patch.object(validator, "expectations_from_args", return_value=self.expected),
            mock.patch.object(validator, "validate_evidence_directory") as validate,
        ):
            self.assertEqual(0, validator.main())
        self.assertEqual(raw_path, validate.call_args.args[0])

    def test_stable_read_detects_file_identity_drift(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            path = Path(raw) / "input"
            path.write_bytes(b"stable-input")
            metadata = os.lstat(path)
            changed = mock.Mock(
                st_dev=metadata.st_dev,
                st_ino=metadata.st_ino,
                st_mode=metadata.st_mode,
                st_size=metadata.st_size,
                st_mtime_ns=metadata.st_mtime_ns + 1,
                st_ctime_ns=metadata.st_ctime_ns,
            )
            with mock.patch.object(runner.os, "fstat", side_effect=[metadata, changed]):
                self.assert_category(
                    "input-changed",
                    lambda: runner.stable_read_regular_file(path, "input", 1024),
                )

    def test_private_runtime_cleanup_rejects_unknown_entries(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            root = Path(raw)
            snapshot = runner.LocalInputSnapshot(b"kubectl", b"kubeconfig", "kubectl")
            runtime = runner.create_private_runtime(root, snapshot)
            unexpected = runtime.directory / "unexpected"
            unexpected.write_bytes(b"do-not-delete-recursively")
            self.assert_category("runtime-cleanup-failed", lambda: runner.cleanup_private_runtime(runtime))
            self.assertTrue(unexpected.exists())
            self.assertTrue(runtime.kubectl.exists())
            self.assertTrue(runtime.kubeconfig.exists())
            self.assertTrue(runtime.cache.exists())
            unexpected.unlink()
            runner.cleanup_private_runtime(runtime)

    def test_private_runtime_cleanup_rechecks_identity_before_unlink(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            root = Path(raw)
            snapshot = runner.LocalInputSnapshot(b"kubectl", b"kubeconfig", "kubectl")
            runtime = runner.create_private_runtime(root, snapshot)
            original_lstat = runner.os.lstat
            metadata = original_lstat(runtime.kubectl)
            changed = mock.Mock(
                st_dev=metadata.st_dev,
                st_ino=metadata.st_ino,
                st_mode=metadata.st_mode,
                st_size=metadata.st_size,
                st_mtime_ns=metadata.st_mtime_ns + 1,
                st_ctime_ns=metadata.st_ctime_ns,
                st_file_attributes=getattr(metadata, "st_file_attributes", 0),
            )

            kubectl_reads = 0

            def changed_entry(path: object) -> os.stat_result:
                nonlocal kubectl_reads
                if Path(path) == runtime.kubectl:
                    kubectl_reads += 1
                    return metadata if kubectl_reads == 1 else changed
                return original_lstat(path)

            with mock.patch.object(runner.os, "lstat", side_effect=changed_entry):
                self.assert_category("runtime-cleanup-failed", lambda: runner.cleanup_private_runtime(runtime))
            self.assertTrue(runtime.kubectl.exists())
            self.assertTrue(runtime.kubeconfig.exists())
            runner.cleanup_private_runtime(runtime)

    def test_private_runtime_cleans_bounded_cache_and_rejects_hardlinks(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            root = Path(raw)
            snapshot = runner.LocalInputSnapshot(b"kubectl", b"kubeconfig", "kubectl")
            runtime = runner.create_private_runtime(root, snapshot)
            nested = runtime.cache / "discovery" / "api.example.invalid"
            nested.mkdir(parents=True)
            (nested / "servergroups.json").write_bytes(b"{}")
            runner.cleanup_private_runtime(runtime)
            self.assertFalse(runtime.directory.exists())

            runtime = runner.create_private_runtime(root, snapshot)
            outside = root / "outside-cache-file"
            outside.write_bytes(b"do-not-share")
            linked = runtime.cache / "linked-cache-file"
            os.link(outside, linked)
            self.assert_category("runtime-cleanup-failed", lambda: runner.cleanup_private_runtime(runtime))
            linked.unlink()
            runner.cleanup_private_runtime(runtime)
            outside.unlink()

    @unittest.skipIf(os.name == "nt", "POSIX dirfd cleanup contract")
    def test_private_runtime_cleanup_uses_verified_dirfds_and_detects_name_replacement(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            root = Path(raw)
            runtime = runner.create_private_runtime(
                root,
                runner.LocalInputSnapshot(b"kubectl", b"kubeconfig", "kubectl"),
            )
            nested = runtime.cache / "discovery" / "api.example.invalid"
            nested.mkdir(parents=True)
            (nested / "servergroups.json").write_bytes(b"{}")
            original_unlink = runner.os.unlink
            original_rmdir = runner.os.rmdir
            unlink_calls: list[tuple[object, int | None]] = []
            rmdir_calls: list[tuple[object, int | None]] = []

            def tracked_unlink(path: object, *, dir_fd: int | None = None) -> None:
                unlink_calls.append((path, dir_fd))
                if dir_fd is None:
                    original_unlink(path)
                else:
                    original_unlink(path, dir_fd=dir_fd)

            def tracked_rmdir(path: object, *, dir_fd: int | None = None) -> None:
                rmdir_calls.append((path, dir_fd))
                if dir_fd is None:
                    original_rmdir(path)
                else:
                    original_rmdir(path, dir_fd=dir_fd)

            with (
                mock.patch.object(runner.os, "unlink", side_effect=tracked_unlink),
                mock.patch.object(runner.os, "rmdir", side_effect=tracked_rmdir),
            ):
                runner.cleanup_private_runtime(runtime)
            self.assertFalse(runtime.directory.exists())
            self.assertGreaterEqual(len(unlink_calls), 3)
            self.assertGreaterEqual(len(rmdir_calls), 3)
            self.assertTrue(all(isinstance(path, str) and dir_fd is not None for path, dir_fd in unlink_calls))
            self.assertTrue(all(isinstance(path, str) and dir_fd is not None for path, dir_fd in rmdir_calls))

            runtime = runner.create_private_runtime(
                root,
                runner.LocalInputSnapshot(b"kubectl", b"kubeconfig", "kubectl"),
            )
            original_kubeconfig = runtime.directory / "original-kubeconfig"
            replacement_attempted = False

            def replace_name_before_unlink(path: object, *, dir_fd: int | None = None) -> None:
                nonlocal replacement_attempted
                if path == runtime.kubeconfig.name and dir_fd is not None and not replacement_attempted:
                    replacement_attempted = True
                    runtime.kubeconfig.rename(original_kubeconfig)
                    runtime.kubeconfig.write_bytes(b"replacement")
                    runtime.kubeconfig.chmod(0o600)
                if dir_fd is None:
                    original_unlink(path)
                else:
                    original_unlink(path, dir_fd=dir_fd)

            with mock.patch.object(runner.os, "unlink", side_effect=replace_name_before_unlink):
                self.assert_category("runtime-cleanup-failed", lambda: runner.cleanup_private_runtime(runtime))
            self.assertTrue(replacement_attempted)
            self.assertTrue(original_kubeconfig.exists())
            self.assertFalse(runtime.kubeconfig.exists())
            original_kubeconfig.unlink()
            runner.cleanup_private_runtime(runtime, allow_partial=True)
            self.assertFalse(runtime.directory.exists())

    @unittest.skipIf(os.name == "nt", "POSIX dirfd partial-cleanup contract")
    def test_private_runtime_dirfd_cleanup_accepts_only_reviewed_partial_layouts(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            root = Path(raw)
            snapshot = runner.LocalInputSnapshot(b"kubectl", b"kubeconfig", "kubectl")
            for present in (
                frozenset(),
                frozenset({"kubectl"}),
                frozenset({"kubeconfig"}),
                frozenset({"cache"}),
            ):
                runtime = runner.create_private_runtime(root, snapshot)
                if "kubectl" not in present:
                    runtime.kubectl.unlink()
                if "kubeconfig" not in present:
                    runtime.kubeconfig.unlink()
                if "cache" not in present:
                    runtime.cache.rmdir()
                runner.cleanup_private_runtime(runtime, allow_partial=True)
                self.assertFalse(runtime.directory.exists())

    @unittest.skipIf(os.name == "nt", "Linux procfs handle-binding contract")
    def test_kubectl_uses_open_runtime_handles_and_detects_input_drift(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            root = Path(raw)
            root.chmod(0o700)
            runtime = runner.create_private_runtime(
                root,
                runner.LocalInputSnapshot(b"kubectl", b"kubeconfig", "kubectl"),
            )
            client = runner.KubectlClient(
                runtime.kubectl,
                runtime.kubeconfig,
                runtime.cache,
                "context",
                self.expected.namespace,
            )
            try:
                command = client._base()
                self.assertTrue(command[0].startswith("/proc/self/fd/"))
                self.assertTrue(command[command.index("--kubeconfig") + 1].startswith("/proc/self/fd/"))
                self.assertTrue(command[command.index("--cache-dir") + 1].startswith("/proc/self/fd/"))
                self.assertEqual(4, len(client._descriptors))
                runtime.kubeconfig.write_bytes(b"changed-kubeconfig")
                self.assert_category("runtime-input-changed", client._verify_runtime_binding)
            finally:
                client.close()
                runner.cleanup_private_runtime(runtime)

    @unittest.skipIf(os.name == "nt", "Linux renameat2 publication contract")
    def test_evidence_publication_is_atomic_no_replace_and_cleans_partial_staging(self) -> None:
        document = self.run_acceptance()
        with tempfile.TemporaryDirectory() as raw:
            root = Path(raw) / "private"
            root.mkdir(mode=0o700)
            output = root / "evidence"
            runner.publish_evidence(output, document, self.expected, require_passed=True)
            validator.validate_evidence_directory(output, self.expected)
            self.assertEqual(
                {validator.EVIDENCE_NAME, validator.SIDECAR_NAME},
                {entry.name for entry in output.iterdir()},
            )
            self.assert_category(
                "output-unsafe",
                lambda: runner.publish_evidence(output, document, self.expected, require_passed=True),
            )

            partial_output = root / "partial"

            def fail_after_first_file(directory: Path, _: dict[str, object]) -> None:
                (directory / validator.EVIDENCE_NAME).write_bytes(b"partial")
                raise runner.AcceptanceError("evidence-write-failed", "injected staging failure")

            with mock.patch.object(runner, "write_evidence", side_effect=fail_after_first_file):
                self.assert_category(
                    "evidence-write-failed",
                    lambda: runner.publish_evidence(partial_output, document, self.expected, require_passed=True),
                )
            self.assertFalse(partial_output.exists())
            self.assertFalse(any(entry.name.endswith(".staging") for entry in root.iterdir()))

    @unittest.skipIf(os.name == "nt", "POSIX permission contract")
    def test_group_or_world_writable_output_parent_is_rejected(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            root = Path(raw)
            kubectl = root / "kubectl"
            kubeconfig = root / "kubeconfig"
            kubectl.write_bytes(b"kubectl")
            kubeconfig.write_bytes(b"kubeconfig")
            kubeconfig.chmod(0o600)
            root.chmod(0o777)
            try:
                self.assert_category(
                    "output-unsafe",
                    lambda: runner.validate_local_paths(
                        kubectl,
                        kubeconfig,
                        root / "evidence",
                        hashlib.sha256(b"kubectl").hexdigest(),
                    ),
                )
            finally:
                root.chmod(0o700)

    def test_evidence_sidecar_tamper_binding_mismatch_and_exact_sensitive_scan(self) -> None:
        document = self.run_acceptance()
        with tempfile.TemporaryDirectory() as raw:
            evidence = Path(raw) / "evidence"
            evidence.mkdir(mode=0o700)
            runner.write_evidence(evidence, document)
            validator.validate_evidence_directory(evidence, self.expected)
            sidecar = evidence / validator.SIDECAR_NAME
            sidecar.write_text("0" * 64 + f"  {validator.EVIDENCE_NAME}\n", encoding="ascii", newline="\n")
            with self.assertRaisesRegex(ValueError, "does not match"):
                validator.validate_evidence_directory(evidence, self.expected)

        changed = copy.deepcopy(document)
        changed["binding"]["namespaceUid"] = uid(999)
        with tempfile.TemporaryDirectory() as raw:
            evidence = Path(raw) / "evidence"
            evidence.mkdir(mode=0o700)
            runner.write_evidence(evidence, changed)
            with self.assertRaisesRegex(ValueError, "binding"):
                validator.validate_evidence_directory(evidence, self.expected)

        validator.reject_raw_sensitive_values(
            {"image": "registry.example.com/coding-agent-system/image@sha256:" + "f" * 64},
            self.expected,
        )
        with self.assertRaisesRegex(ValueError, "raw namespace"):
            validator.reject_raw_sensitive_values({"leak": self.expected.namespace}, self.expected)

    def test_evidence_duplicate_json_property_is_rejected(self) -> None:
        with self.assertRaisesRegex(ValueError, "duplicate JSON property"):
            validator.strict_json_bytes(b'{"result":"passed","result":"failed"}')

    def test_evidence_stable_read_rejects_identity_drift_and_reparse_directory(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            root = Path(raw)
            path = root / "evidence.json"
            path.write_bytes(b"{}")
            metadata = os.lstat(path)
            changed = mock.Mock(
                st_dev=metadata.st_dev,
                st_ino=metadata.st_ino,
                st_mode=metadata.st_mode,
                st_size=metadata.st_size,
                st_mtime_ns=metadata.st_mtime_ns + 1,
                st_ctime_ns=metadata.st_ctime_ns,
                st_nlink=metadata.st_nlink,
                st_file_attributes=getattr(metadata, "st_file_attributes", 0),
            )
            with mock.patch.object(validator.os, "fstat", side_effect=[metadata, changed]):
                with self.assertRaisesRegex(ValueError, "changed during its stable read"):
                    validator.stable_read_regular_file(path, 1024)

            directory_metadata = os.lstat(root)
            with (
                mock.patch.object(validator.os, "lstat", return_value=directory_metadata),
                mock.patch.object(validator, "has_reparse_point", return_value=True),
            ):
                with self.assertRaisesRegex(ValueError, "non-reparse directory"):
                    validator.validate_evidence_directory(root, self.expected)

    def test_evidence_validation_rereads_files_after_semantic_checks(self) -> None:
        document = self.run_acceptance()
        with tempfile.TemporaryDirectory() as raw:
            evidence = Path(raw) / "evidence"
            evidence.mkdir(mode=0o700)
            runner.write_evidence(evidence, document)
            original = validator.stable_read_regular_file
            calls = 0

            def mutate_after_initial_snapshot(path: Path, maximum_bytes: int):
                nonlocal calls
                result = original(path, maximum_bytes)
                calls += 1
                if calls == 2:
                    target = evidence / validator.EVIDENCE_NAME
                    target.write_bytes(target.read_bytes() + b" ")
                return result

            with mock.patch.object(
                validator,
                "stable_read_regular_file",
                side_effect=mutate_after_initial_snapshot,
            ):
                with self.assertRaisesRegex(ValueError, "changed while the document was validated"):
                    validator.validate_evidence_directory(evidence, self.expected)

    def test_failure_evidence_contains_only_stable_low_sensitivity_fields(self) -> None:
        document = runner.failed_document(self.expected, "rollout-failed")
        validator.validate_failure_document(document, self.expected)
        self.assertEqual(
            {
                "schema", "result", "verifiedAtUtc", "sourceCommit", "changeIdSha256",
                "binding", "failureCategory", "limitations",
            },
            set(document),
        )
        serialized = json.dumps(document, sort_keys=True).lower()
        for forbidden in ("stderr", "stdout", "description", "rawbody", "message", "correlationid"):
            self.assertNotIn(forbidden, serialized)

    def test_expect_raw_rejected_uses_exact_failure_code_and_bounded_output(self) -> None:
        client = mock.create_autospec(runner.KubectlClient, instance=True)
        client._run.return_value = (1, b"", 12.5)

        elapsed = runner.KubectlClient.expect_raw_rejected(client, "/pod/proxy/health/ready")

        self.assertEqual(12.5, elapsed)
        client._run.assert_called_once_with(
            ["get", "--raw=/pod/proxy/health/ready"],
            allowed_return_codes=frozenset({1}),
            category="public-health-exposed",
            maximum_stdout_bytes=runner.MAX_HEALTH_BODY_BYTES,
        )

    def test_subprocess_is_invoked_without_a_shell(self) -> None:
        client = runner.KubectlClient(
            Path("C:/kubectl.exe"),
            Path("C:/kubeconfig"),
            Path("C:/private/cache"),
            "context",
            self.expected.namespace,
        )
        completed = mock.Mock(returncode=0, stdout=b"ok\n", stderr=b"")
        with mock.patch.object(runner.subprocess, "run", return_value=completed) as run:
            client._run(["version"])
        self.assertIs(run.call_args.kwargs["shell"], False)
        self.assertEqual(runner.subprocess.DEVNULL, run.call_args.kwargs["stdin"])
        command = run.call_args.args[0]
        self.assertIn("--cache-dir", command)
        self.assertEqual("C:\\private\\cache", command[command.index("--cache-dir") + 1])

    def test_kubectl_environment_disables_user_preferences_and_transport_overrides(self) -> None:
        injected = {
            "KUBECONFIG": "other-config",
            "KUBECACHEDIR": "attacker-cache",
            "KUBECTL_EXTERNAL_DIFF": "attacker-diff",
            "KUBECTL_ENABLE_CMD_SHADOW": "true",
            "KUBECTL_KUBERC": "true",
            "KUBERC": "on",
            "https_proxy": "http://proxy.invalid",
            "No_Proxy": "*",
            "AWS_SECRET_ACCESS_KEY": "cloud-secret",
            "AZURE_CLIENT_SECRET": "cloud-secret",
            "LD_PRELOAD": "attacker-loader.so",
            "APPDATA": "attacker-profile",
            "TMP": "attacker-temp",
        }
        with mock.patch.dict(runner.os.environ, injected, clear=True):
            client = runner.KubectlClient(
                Path("C:/kubectl.exe"),
                Path("C:/kubeconfig"),
                Path("C:/private/cache"),
                "context",
                self.expected.namespace,
            )
        for name in (
            "KUBECONFIG",
            "KUBECACHEDIR",
            "KUBECTL_EXTERNAL_DIFF",
            "KUBECTL_ENABLE_CMD_SHADOW",
            "HTTPS_PROXY",
            "NO_PROXY",
        ):
            self.assertNotIn(name, {key.upper(): value for key, value in client.environment.items()})
        self.assertEqual("false", client.environment["KUBECTL_KUBERC"])
        self.assertEqual("off", client.environment["KUBERC"])
        self.assertEqual("C:\\private", client.environment["HOME"])
        self.assertEqual("C:\\private", client.environment["USERPROFILE"])
        self.assertEqual("C:\\private\\cache", client.environment["XDG_CACHE_HOME"])
        self.assertEqual("C:\\private\\cache", client.environment["TMP"])
        self.assertEqual("C:\\private\\cache", client.environment["TEMP"])
        self.assertEqual("C:\\private\\cache", client.environment["TMPDIR"])
        self.assertEqual(
            {
                "LC_ALL", "LANG", "NO_COLOR", "KUBECTL_KUBERC", "KUBERC",
                "HOME", "USERPROFILE", "XDG_CACHE_HOME", "TMP", "TEMP", "TMPDIR",
            },
            set(client.environment),
        )


if __name__ == "__main__":
    unittest.main()

