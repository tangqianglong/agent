#!/usr/bin/env python3
"""Fail-closed validation for the mandatory real-Docker acceptance evidence."""

from __future__ import annotations

import argparse
import hashlib
import json
import re
import sys
import xml.etree.ElementTree as ET
from pathlib import Path
from typing import Any

SHA256 = re.compile(r"^sha256:[0-9a-f]{64}$")
DIGEST_REFERENCE = re.compile(r"^[^\s@]+@sha256:[0-9a-f]{64}$")
CONTAINER_USER = re.compile(r"^([1-9][0-9]{0,9}):([1-9][0-9]{0,9})$")
INSTANCE_ID = re.compile(r"^[a-z0-9](?:[a-z0-9._-]{0,61}[a-z0-9])?$")
INSTANCE_RESOURCE_TOKEN_LENGTH = 24
MAX_EXPECTED_TEST_BYTES = 64 * 1024
MAX_TRX_BYTES = 8 * 1024 * 1024
MAX_IMAGE_INSPECT_BYTES = 4 * 1024 * 1024
MAX_RUNTIME_PROBE_BYTES = 64 * 1024
DOCKER_CONTRACT = "command-execution/docker/v5"
CAPTURE_CONTRACT = "codingagent-command-capture/v1"
RUNTIME_EVIDENCE_SCHEMA = "coding-agent-docker-sandbox-runtime-evidence/v1"
RUNTIME_PROBE_SCHEMA = "coding-agent-sandbox-runtime-probe/v1"
ACCEPTANCE_EVIDENCE_SCHEMA = "coding-agent-docker-acceptance-evidence/v4"


def fail(message: str) -> None:
    raise ValueError(message)


def read_bounded_text(path: Path, maximum_bytes: int, context: str) -> tuple[bytes, str]:
    if not path.is_file() or path.is_symlink():
        fail(f"{context} is missing or not a regular file: {path}")
    size = path.stat().st_size
    if size <= 0 or size > maximum_bytes:
        fail(f"{context} byte length is outside 1..{maximum_bytes}: {size}")
    raw = path.read_bytes()
    if len(raw) != size:
        fail(f"{context} changed while being read.")
    if raw.startswith(b"\xef\xbb\xbf"):
        fail(f"{context} must not contain a UTF-8 BOM.")
    if b"\x00" in raw:
        fail(f"{context} must not contain NUL.")
    try:
        return raw, raw.decode("utf-8", errors="strict")
    except UnicodeDecodeError as error:
        fail(f"{context} must be strict UTF-8: {error}")


def reject_duplicate_pairs(pairs: list[tuple[str, Any]]) -> dict[str, Any]:
    result: dict[str, Any] = {}
    for key, value in pairs:
        if key in result:
            fail(f"JSON contains duplicate property {key!r}.")
        result[key] = value
    return result


def reject_non_finite(value: str) -> None:
    fail(f"JSON contains non-finite number {value!r}.")


def parse_strict_json(text: str, context: str) -> Any:
    try:
        return json.loads(
            text,
            object_pairs_hook=reject_duplicate_pairs,
            parse_constant=reject_non_finite,
        )
    except json.JSONDecodeError as error:
        fail(f"{context} is not strict JSON: {error}")


def exact_keys(value: object, expected: set[str], context: str) -> dict[str, Any]:
    if not isinstance(value, dict):
        fail(f"{context} must be an object.")
    actual = set(value)
    if actual != expected:
        missing = sorted(expected - actual)
        unknown = sorted(actual - expected)
        fail(f"{context} properties are invalid: missing={missing}, unknown={unknown}.")
    return value


def exact_string(value: object, expected: str, context: str) -> None:
    if not isinstance(value, str) or value != expected:
        fail(f"{context} must equal {expected!r}, observed {value!r}.")


def exact_integer(value: object, expected: int, context: str) -> None:
    if type(value) is not int or value != expected:
        fail(f"{context} must equal {expected}, observed {value!r}.")


def exact_boolean(value: object, expected: bool, context: str) -> None:
    if type(value) is not bool or value is not expected:
        fail(f"{context} must equal {expected}, observed {value!r}.")


def input_identity(raw: bytes) -> dict[str, object]:
    return {
        "bytes": len(raw),
        "sha256": hashlib.sha256(raw).hexdigest(),
    }


def read_expected_tests(text: str) -> set[str]:
    tests: set[str] = set()
    for raw_line in text.splitlines():
        line = raw_line.strip()
        if not line or line.startswith("#"):
            continue
        if line in tests:
            fail(f"Expected-test manifest contains duplicate test {line!r}.")
        tests.add(line)
    if not tests:
        fail("Expected-test manifest is empty.")
    return tests


def validate_trx(text: str, expected_tests: set[str]) -> dict[str, object]:
    root = ET.fromstring(text)
    counters = root.find(".//{*}Counters")
    if counters is None:
        fail("Docker acceptance TRX has no Counters element.")

    def counter(name: str) -> int:
        raw = counters.get(name)
        if raw is None or not raw.isdigit():
            fail(f"Docker acceptance TRX counter {name!r} is missing or invalid.")
        return int(raw)

    total = counter("total")
    executed = counter("executed")
    passed = counter("passed")
    failed = counter("failed")
    not_executed = counter("notExecuted")

    outcomes: dict[str, str] = {}
    duplicates: set[str] = set()
    for result in root.findall(".//{*}UnitTestResult"):
        name = result.get("testName", "")
        outcome = result.get("outcome", "")
        if name in outcomes:
            duplicates.add(name)
        outcomes[name] = outcome

    if duplicates:
        fail("Docker acceptance TRX contains duplicate test results: " + ", ".join(sorted(duplicates)))
    missing = expected_tests - outcomes.keys()
    unexpected = outcomes.keys() - expected_tests
    non_passing = {
        name: outcomes.get(name, "missing")
        for name in expected_tests
        if outcomes.get(name) != "Passed"
    }
    if missing:
        fail("Mandatory Docker tests were not discovered: " + ", ".join(sorted(missing)))
    if unexpected:
        fail(
            "Docker acceptance filter executed tests outside the checked-in manifest: "
            + ", ".join(sorted(unexpected))
        )
    if non_passing:
        detail = ", ".join(f"{name}={outcome}" for name, outcome in sorted(non_passing.items()))
        fail("Mandatory Docker tests did not all pass: " + detail)
    expected_count = len(expected_tests)
    if (total, executed, passed, failed, not_executed) != (
        expected_count,
        expected_count,
        expected_count,
        0,
        0,
    ):
        fail(
            "Docker acceptance counters do not match the fail-closed manifest: "
            f"expected={expected_count}, total={total}, executed={executed}, passed={passed}, "
            f"failed={failed}, notExecuted={not_executed}"
        )

    return {
        "expectedTests": expected_count,
        "total": total,
        "executed": executed,
        "passed": passed,
        "failed": failed,
        "notExecuted": not_executed,
    }


def validate_image(text: str, expected_image_id: str, expected_reference: str) -> dict[str, object]:
    expected_image_id = expected_image_id.lower()
    if not SHA256.fullmatch(expected_image_id):
        fail("Expected Docker image must be an immutable local sha256 image ID.")
    if len(expected_reference) > 512 or not DIGEST_REFERENCE.fullmatch(expected_reference):
        fail("Expected Docker image reference must be an exact repository sha256 digest.")

    payload = parse_strict_json(text, "Docker image inspect evidence")
    if not isinstance(payload, list) or len(payload) != 1 or not isinstance(payload[0], dict):
        fail("Docker image inspect evidence must contain exactly one image object.")
    image = payload[0]
    image_id = str(image.get("Id", "")).lower()
    if not SHA256.fullmatch(image_id):
        fail("Docker image inspect evidence has no immutable image content ID.")
    if image_id != expected_image_id:
        fail(
            "Docker image inspect evidence does not match the expected immutable image ID: "
            f"expected={expected_image_id}, observed={image_id}."
        )
    repo_digests = image.get("RepoDigests")
    if (
        not isinstance(repo_digests, list)
        or not repo_digests
        or any(not isinstance(item, str) for item in repo_digests)
        or expected_reference not in repo_digests
    ):
        fail("Docker image inspect RepoDigests does not contain the exact expected pushed digest.")
    if image.get("Os") != "linux":
        fail(f"Docker acceptance image OS must be linux, observed {image.get('Os')!r}.")
    if image.get("Architecture") != "amd64":
        fail(
            "Docker acceptance image architecture must match the GitHub-hosted amd64 gate, "
            f"observed {image.get('Architecture')!r}."
        )
    root_fs = image.get("RootFS")
    if (
        not isinstance(root_fs, dict)
        or root_fs.get("Type") != "layers"
        or not isinstance(root_fs.get("Layers"), list)
        or not root_fs["Layers"]
        or any(not isinstance(layer, str) or not SHA256.fullmatch(layer) for layer in root_fs["Layers"])
    ):
        fail("Docker image inspect evidence has no valid non-empty layered root filesystem.")

    return {
        "expectedImageReference": expected_reference,
        "expectedImageId": expected_image_id,
        "imageReferenceVerified": True,
        "imageId": image_id,
        "imageIdVerified": True,
        "os": image["Os"],
        "architecture": image["Architecture"],
        "rootFsLayerCount": len(root_fs["Layers"]),
    }


def validate_daemon_id(value: str) -> None:
    if not value or len(value) > 256 or any(ord(character) < 32 or ord(character) == 127 for character in value):
        fail("Expected Docker daemon ID is invalid.")


def parse_container_user(value: str) -> tuple[int, int]:
    match = CONTAINER_USER.fullmatch(value)
    if match is None:
        fail("Expected Docker container user must be canonical positive uid:gid.")
    uid, gid = (int(match.group(1)), int(match.group(2)))
    if uid > 4_294_967_295 or gid > 4_294_967_295:
        fail("Expected Docker container uid/gid exceeds UInt32.")
    return uid, gid


def validate_positive_policy(value: int, context: str) -> None:
    if type(value) is not int or value <= 0:
        fail(f"{context} must be a positive integer.")


def validate_runtime_probe(
    text: str,
    instance_id: str,
    resource_token: str,
    daemon_id: str,
    image_reference: str,
    local_image_id: str,
    container_user: str,
    memory_bytes: int,
    pids_limit: int,
    cpu_millicores: int,
    tmpfs_bytes: int,
) -> dict[str, object]:
    uid, gid = parse_container_user(container_user)
    payload = exact_keys(
        parse_strict_json(text, "Docker sandbox runtime evidence"),
        {
            "schema",
            "instanceId",
            "resourceToken",
            "daemonId",
            "imageReference",
            "localImageId",
            "dockerContract",
            "captureContract",
            "probe",
            "validationPassed",
        },
        "Docker sandbox runtime evidence",
    )
    exact_string(payload["schema"], RUNTIME_EVIDENCE_SCHEMA, "Runtime evidence schema")
    exact_string(payload["instanceId"], instance_id, "Runtime evidence instanceId")
    exact_string(payload["resourceToken"], resource_token, "Runtime evidence resourceToken")
    exact_string(payload["daemonId"], daemon_id, "Runtime evidence daemonId")
    exact_string(payload["imageReference"], image_reference, "Runtime evidence imageReference")
    exact_string(payload["localImageId"], local_image_id.lower(), "Runtime evidence localImageId")
    exact_string(payload["dockerContract"], DOCKER_CONTRACT, "Runtime evidence dockerContract")
    exact_string(payload["captureContract"], CAPTURE_CONTRACT, "Runtime evidence captureContract")
    exact_boolean(payload["validationPassed"], True, "Runtime evidence validationPassed")

    probe = exact_keys(
        payload["probe"],
        {"schema", "passed", "expected", "observed", "failedChecks"},
        "Sandbox runtime probe",
    )
    exact_string(probe["schema"], RUNTIME_PROBE_SCHEMA, "Runtime probe schema")
    exact_boolean(probe["passed"], True, "Runtime probe passed")
    if not isinstance(probe["failedChecks"], list) or probe["failedChecks"]:
        fail("Runtime probe failedChecks must be an empty array.")

    expected = exact_keys(
        probe["expected"],
        {
            "uid",
            "gid",
            "memoryLimitBytes",
            "pidsLimit",
            "cpuMilliCores",
            "tempFileSystemBytes",
            "workspace",
        },
        "Runtime probe expected policy",
    )
    exact_integer(expected["uid"], uid, "Runtime probe expected uid")
    exact_integer(expected["gid"], gid, "Runtime probe expected gid")
    exact_integer(expected["memoryLimitBytes"], memory_bytes, "Runtime probe expected memoryLimitBytes")
    exact_integer(expected["pidsLimit"], pids_limit, "Runtime probe expected pidsLimit")
    exact_integer(expected["cpuMilliCores"], cpu_millicores, "Runtime probe expected cpuMilliCores")
    exact_integer(expected["tempFileSystemBytes"], tmpfs_bytes, "Runtime probe expected tempFileSystemBytes")
    exact_string(expected["workspace"], "/workspace", "Runtime probe expected workspace")

    observed = exact_keys(
        probe["observed"],
        {
            "uid",
            "effectiveUid",
            "gid",
            "effectiveGid",
            "noNewPrivileges",
            "seccompMode",
            "capabilitySetsZero",
            "rootMountReadOnly",
            "tempMountValid",
            "tempFileSystemBytes",
            "memoryLimitBytes",
            "swapLimitBytes",
            "pidsLimit",
            "cpuQuotaMicroseconds",
            "cpuPeriodMicroseconds",
            "networkInterfaceCount",
            "loopbackOnly",
            "workspaceWriteSucceeded",
            "tempWriteSucceeded",
            "captureArtifactDenied",
            "resultRootWriteDenied",
        },
        "Runtime probe observed boundary",
    )
    for name, expected_value in (
        ("uid", uid),
        ("effectiveUid", uid),
        ("gid", gid),
        ("effectiveGid", gid),
        ("seccompMode", 2),
        ("tempFileSystemBytes", tmpfs_bytes),
        ("memoryLimitBytes", memory_bytes),
        ("swapLimitBytes", 0),
        ("pidsLimit", pids_limit),
        ("networkInterfaceCount", 1),
    ):
        exact_integer(observed[name], expected_value, f"Runtime probe observed {name}")
    for name in (
        "noNewPrivileges",
        "capabilitySetsZero",
        "rootMountReadOnly",
        "tempMountValid",
        "loopbackOnly",
        "workspaceWriteSucceeded",
        "tempWriteSucceeded",
        "captureArtifactDenied",
        "resultRootWriteDenied",
    ):
        exact_boolean(observed[name], True, f"Runtime probe observed {name}")
    quota = observed["cpuQuotaMicroseconds"]
    period = observed["cpuPeriodMicroseconds"]
    if type(quota) is not int or type(period) is not int or quota <= 0 or period <= 0:
        fail("Runtime probe CPU quota/period must be positive integers.")
    if quota * 1_000 != period * cpu_millicores:
        fail("Runtime probe CPU quota does not match expected millicores.")

    return {
        "evidenceSchema": RUNTIME_EVIDENCE_SCHEMA,
        "probeSchema": RUNTIME_PROBE_SCHEMA,
        "instanceId": instance_id,
        "resourceToken": resource_token,
        "daemonId": daemon_id,
        "imageReference": image_reference,
        "localImageId": local_image_id.lower(),
        "dockerContract": DOCKER_CONTRACT,
        "captureContract": CAPTURE_CONTRACT,
        "containerUser": container_user,
        "policy": {
            "memoryLimitBytes": memory_bytes,
            "pidsLimit": pids_limit,
            "cpuMilliCores": cpu_millicores,
            "tempFileSystemBytes": tmpfs_bytes,
            "networkMode": "none",
            "readOnlyRootFileSystem": True,
            "noNewPrivileges": True,
            "seccompMode": 2,
            "capabilitySetsZero": True,
        },
        "failedChecks": [],
        "validationPassed": True,
    }


def write_summary(path: Path, summary: dict[str, object]) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(json.dumps(summary, indent=2, sort_keys=True) + "\n", encoding="utf-8")


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--trx", required=True, type=Path)
    parser.add_argument("--expected-tests", required=True, type=Path)
    parser.add_argument("--image-inspect", required=True, type=Path)
    parser.add_argument("--runtime-probe", required=True, type=Path)
    parser.add_argument("--expected-image", required=True)
    parser.add_argument("--expected-image-reference", required=True)
    parser.add_argument("--expected-daemon-id", required=True)
    parser.add_argument("--expected-container-user", required=True)
    parser.add_argument("--expected-memory-bytes", required=True, type=int)
    parser.add_argument("--expected-pids-limit", required=True, type=int)
    parser.add_argument("--expected-cpu-millicores", required=True, type=int)
    parser.add_argument("--expected-tmpfs-bytes", required=True, type=int)
    parser.add_argument("--instance-id", required=True)
    parser.add_argument("--output", required=True, type=Path)
    args = parser.parse_args()

    summary: dict[str, object] | None = None
    try:
        if not INSTANCE_ID.fullmatch(args.instance_id):
            fail("Docker acceptance instance ID must be a stable lower-case identity of at most 63 characters.")
        resource_token = hashlib.sha256(args.instance_id.encode("utf-8")).hexdigest()[
            :INSTANCE_RESOURCE_TOKEN_LENGTH
        ]
        summary = {
            "schema": ACCEPTANCE_EVIDENCE_SCHEMA,
            "instanceId": args.instance_id,
            "resourceToken": resource_token,
            "validationPassed": False,
        }
        # Persist the bounded ownership envelope before parsing test output. The leak audit can then
        # identify and clean this run's resources even when the acceptance test or evidence fails.
        write_summary(args.output, summary)

        validate_daemon_id(args.expected_daemon_id)
        parse_container_user(args.expected_container_user)
        validate_positive_policy(args.expected_memory_bytes, "Expected memory bytes")
        validate_positive_policy(args.expected_pids_limit, "Expected pids limit")
        validate_positive_policy(args.expected_cpu_millicores, "Expected CPU millicores")
        validate_positive_policy(args.expected_tmpfs_bytes, "Expected tmpfs bytes")

        expected_raw, expected_text = read_bounded_text(
            args.expected_tests,
            MAX_EXPECTED_TEST_BYTES,
            "Expected-test manifest",
        )
        trx_raw, trx_text = read_bounded_text(args.trx, MAX_TRX_BYTES, "Docker acceptance TRX")
        image_raw, image_text = read_bounded_text(
            args.image_inspect,
            MAX_IMAGE_INSPECT_BYTES,
            "Docker image inspect evidence",
        )
        runtime_raw, runtime_text = read_bounded_text(
            args.runtime_probe,
            MAX_RUNTIME_PROBE_BYTES,
            "Docker sandbox runtime evidence",
        )
        summary["inputs"] = {
            "expectedTests": input_identity(expected_raw),
            "trx": input_identity(trx_raw),
            "imageInspect": input_identity(image_raw),
            "runtimeProbe": input_identity(runtime_raw),
        }
        expected_tests = read_expected_tests(expected_text)
        summary["tests"] = validate_trx(trx_text, expected_tests)
        summary["image"] = validate_image(
            image_text,
            args.expected_image,
            args.expected_image_reference,
        )
        summary["runtimeProbe"] = validate_runtime_probe(
            runtime_text,
            args.instance_id,
            resource_token,
            args.expected_daemon_id,
            args.expected_image_reference,
            args.expected_image,
            args.expected_container_user,
            args.expected_memory_bytes,
            args.expected_pids_limit,
            args.expected_cpu_millicores,
            args.expected_tmpfs_bytes,
        )
        summary["validationPassed"] = True
        write_summary(args.output, summary)
        print(
            f"Docker acceptance evidence passed: {summary['tests']['passed']} mandatory tests, "
            f"image {summary['image']['imageReferenceVerified']}, runtime boundary verified, "
            f"instance {summary['instanceId']}."
        )
        return 0
    except (ET.ParseError, OSError, ValueError) as error:
        if summary is not None:
            summary["validationError"] = str(error)
            try:
                write_summary(args.output, summary)
            except OSError as write_error:
                print(
                    f"Docker acceptance failure evidence could not be persisted: {write_error}",
                    file=sys.stderr,
                )
        print(f"Docker acceptance evidence validation failed: {error}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
