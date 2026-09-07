from __future__ import annotations

import copy
import hashlib
import importlib.util
import json
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path
from types import ModuleType

REPOSITORY_ROOT = Path(__file__).resolve().parents[3]
VALIDATOR_PATH = REPOSITORY_ROOT / "tools/ci/validate_docker_acceptance.py"


def load_module(name: str, path: Path) -> ModuleType:
    spec = importlib.util.spec_from_file_location(name, path)
    if spec is None or spec.loader is None:
        raise RuntimeError(f"Could not load module from {path}.")
    module = importlib.util.module_from_spec(spec)
    sys.modules[name] = module
    spec.loader.exec_module(module)
    return module


validator = load_module("coding_agent_validate_docker_acceptance", VALIDATOR_PATH)


class DockerAcceptanceContractTests(unittest.TestCase):
    instance_id = "docker-acceptance-123"
    resource_token = hashlib.sha256(instance_id.encode("utf-8")).hexdigest()[:24]
    daemon_id = "daemon-id"
    image_id = "sha256:" + "a" * 64
    image_reference = "example.invalid/team/sandbox@sha256:" + "b" * 64
    container_user = "1654:1654"
    memory_bytes = 1_073_741_824
    pids_limit = 128
    cpu_millicores = 1_000
    tmpfs_bytes = 134_217_728
    test_name = (
        "CodingAgent.IntegrationTests.DockerDurableCommandLifecycleTests."
        "SandboxRuntimeProbe_EnforcesEffectiveChildBoundary"
    )

    def runtime_evidence(self) -> dict[str, object]:
        return {
            "schema": "coding-agent-docker-sandbox-runtime-evidence/v1",
            "instanceId": self.instance_id,
            "resourceToken": self.resource_token,
            "daemonId": self.daemon_id,
            "imageReference": self.image_reference,
            "localImageId": self.image_id,
            "dockerContract": "command-execution/docker/v5",
            "captureContract": "codingagent-command-capture/v1",
            "probe": {
                "schema": "coding-agent-sandbox-runtime-probe/v1",
                "passed": True,
                "expected": {
                    "uid": 1654,
                    "gid": 1654,
                    "memoryLimitBytes": self.memory_bytes,
                    "pidsLimit": self.pids_limit,
                    "cpuMilliCores": self.cpu_millicores,
                    "tempFileSystemBytes": self.tmpfs_bytes,
                    "workspace": "/workspace",
                },
                "observed": {
                    "uid": 1654,
                    "effectiveUid": 1654,
                    "gid": 1654,
                    "effectiveGid": 1654,
                    "noNewPrivileges": True,
                    "seccompMode": 2,
                    "capabilitySetsZero": True,
                    "rootMountReadOnly": True,
                    "tempMountValid": True,
                    "tempFileSystemBytes": self.tmpfs_bytes,
                    "memoryLimitBytes": self.memory_bytes,
                    "swapLimitBytes": 0,
                    "pidsLimit": self.pids_limit,
                    "cpuQuotaMicroseconds": 100_000,
                    "cpuPeriodMicroseconds": 100_000,
                    "networkInterfaceCount": 1,
                    "loopbackOnly": True,
                    "workspaceWriteSucceeded": True,
                    "tempWriteSucceeded": True,
                    "captureArtifactDenied": True,
                    "resultRootWriteDenied": True,
                },
                "failedChecks": [],
            },
            "validationPassed": True,
        }

    def image_inspect(self) -> list[dict[str, object]]:
        return [
            {
                "Id": self.image_id,
                "RepoDigests": [self.image_reference],
                "Os": "linux",
                "Architecture": "amd64",
                "RootFS": {"Type": "layers", "Layers": ["sha256:" + "c" * 64]},
            }
        ]

    def validate_runtime(self, evidence: dict[str, object]) -> dict[str, object]:
        return validator.validate_runtime_probe(
            json.dumps(evidence, separators=(",", ":")),
            self.instance_id,
            self.resource_token,
            self.daemon_id,
            self.image_reference,
            self.image_id,
            self.container_user,
            self.memory_bytes,
            self.pids_limit,
            self.cpu_millicores,
            self.tmpfs_bytes,
        )

    def write_fixture(self, root: Path) -> dict[str, Path]:
        expected_tests = root / "expected-tests.txt"
        trx = root / "docker.trx"
        image = root / "image.json"
        runtime = root / "runtime.json"
        output = root / "validated.json"
        expected_tests.write_text(self.test_name + "\n", encoding="utf-8")
        trx.write_text(
            f'''<?xml version="1.0" encoding="utf-8"?>
<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010"><ResultSummary><Counters total="1" executed="1" passed="1" failed="0" notExecuted="0" /></ResultSummary><Results><UnitTestResult testName="{self.test_name}" outcome="Passed" /></Results></TestRun>
''',
            encoding="utf-8",
        )
        image.write_text(json.dumps(self.image_inspect()) + "\n", encoding="utf-8")
        runtime.write_text(json.dumps(self.runtime_evidence()) + "\n", encoding="utf-8")
        return {
            "expected": expected_tests,
            "trx": trx,
            "image": image,
            "runtime": runtime,
            "output": output,
        }

    def run_validator(self, files: dict[str, Path]) -> subprocess.CompletedProcess[str]:
        return subprocess.run(
            [
                sys.executable,
                str(VALIDATOR_PATH),
                "--trx",
                str(files["trx"]),
                "--expected-tests",
                str(files["expected"]),
                "--image-inspect",
                str(files["image"]),
                "--runtime-probe",
                str(files["runtime"]),
                "--expected-image",
                self.image_id,
                "--expected-image-reference",
                self.image_reference,
                "--expected-daemon-id",
                self.daemon_id,
                "--expected-container-user",
                self.container_user,
                "--expected-memory-bytes",
                str(self.memory_bytes),
                "--expected-pids-limit",
                str(self.pids_limit),
                "--expected-cpu-millicores",
                str(self.cpu_millicores),
                "--expected-tmpfs-bytes",
                str(self.tmpfs_bytes),
                "--instance-id",
                self.instance_id,
                "--output",
                str(files["output"]),
            ],
            text=True,
            stdout=subprocess.PIPE,
            stderr=subprocess.PIPE,
            check=False,
        )

    def test_valid_evidence_binds_all_input_hashes(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            files = self.write_fixture(Path(temporary))
            result = self.run_validator(files)
            self.assertEqual(0, result.returncode, result.stderr)
            report = json.loads(files["output"].read_text(encoding="utf-8"))
            self.assertEqual("coding-agent-docker-acceptance-evidence/v4", report["schema"])
            self.assertTrue(report["validationPassed"])
            self.assertTrue(report["image"]["imageReferenceVerified"])
            self.assertTrue(report["runtimeProbe"]["validationPassed"])
            for name, path_key in (
                ("expectedTests", "expected"),
                ("trx", "trx"),
                ("imageInspect", "image"),
                ("runtimeProbe", "runtime"),
            ):
                raw = files[path_key].read_bytes()
                self.assertEqual(len(raw), report["inputs"][name]["bytes"])
                self.assertEqual(hashlib.sha256(raw).hexdigest(), report["inputs"][name]["sha256"])

    def test_strict_json_rejects_duplicate_unknown_and_missing_properties(self) -> None:
        with self.assertRaisesRegex(ValueError, "duplicate property"):
            validator.parse_strict_json('{"schema":"a","schema":"b"}', "runtime")
        for mutation in ("unknown", "missing"):
            evidence = self.runtime_evidence()
            if mutation == "unknown":
                evidence["unexpected"] = True
            else:
                evidence.pop("captureContract")
            with self.subTest(mutation=mutation), self.assertRaisesRegex(ValueError, "properties are invalid"):
                self.validate_runtime(evidence)

    def test_runtime_identity_and_policy_bindings_fail_closed(self) -> None:
        mutations = {
            "instance": lambda value: value.__setitem__("instanceId", "other-instance"),
            "daemon": lambda value: value.__setitem__("daemonId", "other-daemon"),
            "image": lambda value: value.__setitem__("imageReference", "example.invalid/x@sha256:" + "d" * 64),
            "local-image": lambda value: value.__setitem__("localImageId", "sha256:" + "e" * 64),
            "user": lambda value: value["probe"]["expected"].__setitem__("uid", 1655),
            "failed-checks": lambda value: value["probe"].__setitem__("failedChecks", ["seccomp-filter"]),
        }
        for name, mutate in mutations.items():
            evidence = copy.deepcopy(self.runtime_evidence())
            mutate(evidence)
            with self.subTest(name=name), self.assertRaises(ValueError):
                self.validate_runtime(evidence)

    def test_runtime_boundary_drift_is_rejected_per_control_family(self) -> None:
        mutations = {
            "no-new-privileges": ("noNewPrivileges", False),
            "seccomp": ("seccompMode", 0),
            "capabilities": ("capabilitySetsZero", False),
            "root-mount": ("rootMountReadOnly", False),
            "tmpfs-mount": ("tempMountValid", False),
            "memory-cgroup": ("memoryLimitBytes", self.memory_bytes - 1),
            "pids-cgroup": ("pidsLimit", self.pids_limit - 1),
            "cpu-cgroup": ("cpuQuotaMicroseconds", 50_000),
            "network": ("loopbackOnly", False),
            "workspace": ("workspaceWriteSucceeded", False),
            "capture-isolation": ("captureArtifactDenied", False),
            "result-isolation": ("resultRootWriteDenied", False),
        }
        for name, (field, drift) in mutations.items():
            evidence = copy.deepcopy(self.runtime_evidence())
            evidence["probe"]["observed"][field] = drift
            with self.subTest(name=name), self.assertRaises(ValueError):
                self.validate_runtime(evidence)

    def test_image_inspect_requires_exact_repo_digest_and_local_image_id(self) -> None:
        image = self.image_inspect()
        image[0]["RepoDigests"] = ["example.invalid/team/sandbox@sha256:" + "d" * 64]
        with self.assertRaisesRegex(ValueError, "RepoDigests"):
            validator.validate_image(json.dumps(image), self.image_id, self.image_reference)
        image = self.image_inspect()
        image[0]["Id"] = "sha256:" + "e" * 64
        with self.assertRaisesRegex(ValueError, "immutable image ID"):
            validator.validate_image(json.dumps(image), self.image_id, self.image_reference)

    def test_runtime_evidence_missing_oversized_bom_and_nul_fail_closed(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            cases = {
                "missing": None,
                "oversized": b"x" * (validator.MAX_RUNTIME_PROBE_BYTES + 1),
                "bom": b"\xef\xbb\xbf{}",
                "nul": b'{"schema":"x"}\x00',
            }
            for name, content in cases.items():
                target = root / f"{name}.json"
                if content is not None:
                    target.write_bytes(content)
                with self.subTest(name=name), self.assertRaises(ValueError):
                    validator.read_bounded_text(
                        target,
                        validator.MAX_RUNTIME_PROBE_BYTES,
                        "Docker sandbox runtime evidence",
                    )

    def test_repository_manifest_contains_runtime_probe(self) -> None:
        manifest = (REPOSITORY_ROOT / "tests/docker-acceptance-tests.txt").read_text(encoding="utf-8")
        self.assertIn(self.test_name, manifest)


if __name__ == "__main__":
    unittest.main()
