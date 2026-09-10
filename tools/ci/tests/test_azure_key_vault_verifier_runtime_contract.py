#!/usr/bin/env python3
"""Mutation tests for the protected Azure release verifier runtime contract."""

from __future__ import annotations

import argparse
import contextlib
import copy
import io
import importlib.util
from email.message import Message
import json
import os
import shutil
import ssl
import subprocess
import sys
import tempfile
import textwrap
import unittest
from pathlib import Path
from unittest import mock
from urllib.error import URLError
from urllib.request import HTTPRedirectHandler, HTTPSHandler, ProxyHandler

REPOSITORY_ROOT = Path(__file__).resolve().parents[3]
CONTRACT_PATH = REPOSITORY_ROOT / "tools/ci/validate_azure_key_vault_verifier_runtime_contract.py"
ENTRYPOINT_PATH = REPOSITORY_ROOT / "tools/ci/azure_key_vault_release_verifier_entrypoint.py"


def load_module(name: str, path: Path):
    specification = importlib.util.spec_from_file_location(name, path)
    assert specification is not None and specification.loader is not None
    module = importlib.util.module_from_spec(specification)
    sys.modules[name] = module
    specification.loader.exec_module(module)
    return module


contract = load_module("azure_verifier_runtime_contract", CONTRACT_PATH)
entrypoint = load_module("azure_verifier_entrypoint", ENTRYPOINT_PATH)

SOURCE_COMMIT = "a" * 40
EXPECTATIONS_SHA256 = "b" * 64
TOOLCHAIN_SHA256 = "c" * 64
CHANGE_ID = "CHG-2026-0001"


class AzureVerifierEntrypointTests(unittest.TestCase):
    def approved_args(self) -> argparse.Namespace:
        return entrypoint.parse_args(
            [
                "--expected-expectations-sha256",
                EXPECTATIONS_SHA256,
                "--expected-toolchain-manifest-sha256",
                TOOLCHAIN_SHA256,
                "--expected-source-commit",
                SOURCE_COMMIT,
                "--expected-change-id",
                CHANGE_ID,
            ]
        )

    def write_inputs(self, root: Path) -> None:
        for name in entrypoint.EXPECTED_INPUT_NAMES:
            (root / name).write_text(f"{name}\n", encoding="utf-8", newline="\n")

    def test_approved_values_and_fixed_command_pass(self) -> None:
        args = self.approved_args()
        entrypoint.validate_approved_values(args)
        command = entrypoint.validator_command(args)
        self.assertEqual(command[0:4], [
            "/usr/local/bin/python3",
            "-I",
            "-B",
            "/opt/coding-agent-verifier/tools/ci/validate_azure_key_vault_release_manifest.py",
        ])
        self.assertIn("/inputs/rendered-release.yaml", command)
        self.assertIn("/inputs/release-expectations.json", command)
        self.assertIn("/inputs/release-toolchain.json", command)
        self.assertNotIn(str(REPOSITORY_ROOT), command)

    def test_sanitized_environment_is_exact_and_has_no_inherited_secret(self) -> None:
        environment = entrypoint.sanitized_environment()
        self.assertEqual(
            set(environment),
            {
                "HOME",
                "LANG",
                "LC_ALL",
                "PATH",
                "PYTHONHASHSEED",
                "PYTHONNOUSERSITE",
                "PYTHONDONTWRITEBYTECODE",
                "PYTHONUNBUFFERED",
            },
        )
        self.assertNotIn("PYTHONPATH", environment)
        self.assertNotIn("GITHUB_TOKEN", environment)
        self.assertNotIn("AZURE_CLIENT_SECRET", environment)

    def test_zero_digest_is_rejected(self) -> None:
        args = self.approved_args()
        args.expected_expectations_sha256 = "0" * 64
        with self.assertRaisesRegex(entrypoint.EntrypointError, "not canonical"):
            entrypoint.validate_approved_values(args)

    def test_uppercase_source_commit_is_rejected(self) -> None:
        args = self.approved_args()
        args.expected_source_commit = "A" * 40
        with self.assertRaisesRegex(entrypoint.EntrypointError, "source commit"):
            entrypoint.validate_approved_values(args)

    def test_unknown_argument_is_rejected(self) -> None:
        with contextlib.redirect_stderr(io.StringIO()):
            with self.assertRaises(SystemExit):
                entrypoint.parse_args(
                    [
                    "--expected-expectations-sha256",
                    EXPECTATIONS_SHA256,
                    "--expected-toolchain-manifest-sha256",
                    TOOLCHAIN_SHA256,
                    "--expected-source-commit",
                    SOURCE_COMMIT,
                    "--expected-change-id",
                    CHANGE_ID,
                    "--manifest",
                    "attacker.yaml",
                    ]
                )

    def test_exact_three_input_files_pass(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            self.write_inputs(root)
            entrypoint.validate_input_directory(root, require_read_only=False)

    def test_extra_input_is_rejected(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            self.write_inputs(root)
            (root / "extra.py").write_text("payload\n", encoding="utf-8")
            with self.assertRaisesRegex(entrypoint.EntrypointError, "exactly the three"):
                entrypoint.validate_input_directory(root, require_read_only=False)

    def test_empty_input_is_rejected(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            self.write_inputs(root)
            (root / entrypoint.MANIFEST_PATH.name).write_bytes(b"")
            with self.assertRaisesRegex(entrypoint.EntrypointError, "must not be empty"):
                entrypoint.validate_input_directory(root, require_read_only=False)

    def test_hard_linked_input_is_rejected(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            temporary_root = Path(temporary)
            root = temporary_root / "inputs"
            root.mkdir()
            self.write_inputs(root)
            linked = temporary_root / "outside-link"
            try:
                os.link(root / entrypoint.MANIFEST_PATH.name, linked)
            except OSError as error:
                self.skipTest(f"hard links are unavailable: {error}")
            with self.assertRaisesRegex(entrypoint.EntrypointError, "exactly one hard link"):
                entrypoint.validate_input_directory(root, require_read_only=False)

    def test_symlinked_input_is_rejected(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            temporary_root = Path(temporary)
            root = temporary_root / "inputs"
            root.mkdir()
            self.write_inputs(root)
            target = root / entrypoint.MANIFEST_PATH.name
            target.unlink()
            outside = temporary_root / "outside"
            outside.write_text("manifest\n", encoding="utf-8")
            try:
                target.symlink_to(outside)
            except OSError as error:
                self.skipTest(f"symlinks are unavailable: {error}")
            with self.assertRaisesRegex(entrypoint.EntrypointError, "regular non-symlink"):
                entrypoint.validate_input_directory(root, require_read_only=False)


def embedded_python_blocks(source: str) -> list[tuple[int, str]]:
    lines = source.splitlines()
    blocks = []
    index = 0
    while index < len(lines):
        line = lines[index]
        if line.strip() != "python3 - <<'PY'":
            index += 1
            continue
        indent = line[: len(line) - len(line.lstrip())]
        start_line = index + 2
        index += 1
        code_lines = []
        while index < len(lines) and lines[index] != f"{indent}PY":
            code_line = lines[index]
            if code_line and not code_line.startswith(indent):
                raise AssertionError(f"embedded Python indentation drift at line {index + 1}")
            code_lines.append(code_line[len(indent) :] if code_line else "")
            index += 1
        if index >= len(lines):
            raise AssertionError(f"unterminated embedded Python block at line {start_line}")
        blocks.append((start_line, "\n".join(code_lines) + "\n"))
        index += 1
    return blocks


class EmbeddedWorkflowPythonTests(unittest.TestCase):
    def test_all_embedded_python_blocks_compile(self) -> None:
        expected_minimum = {
            contract.RUNTIME_WORKFLOW_PATH: 2,
            contract.RELEASE_WORKFLOW_PATH: 6,
        }
        for relative, minimum in expected_minimum.items():
            source = (REPOSITORY_ROOT / relative).read_text(encoding="utf-8")
            blocks = embedded_python_blocks(source)
            self.assertGreaterEqual(len(blocks), minimum, relative)
            for start_line, code in blocks:
                with self.subTest(workflow=str(relative), start_line=start_line):
                    compile(code, f"{relative}:{start_line}", "exec")


class AzureVerifierImageInspectionTests(unittest.TestCase):
    IMAGE = "ghcr.io/example/coding-agent-verifier@sha256:" + "d" * 64
    SOURCE_URL = "https://github.com/example/coding-agent"
    SOURCE_COMMIT = "a" * 40
    VERSION = "1.2.3"

    @staticmethod
    def inspection_code() -> str:
        workflow = (REPOSITORY_ROOT / contract.RUNTIME_WORKFLOW_PATH).read_text(
            encoding="utf-8"
        )
        step_marker = "      - name: Pull and inspect exact verifier image\n"
        _, remainder = workflow.split(step_marker, 1)
        step, _ = remainder.split("      - name: Run checkout-independent verifier", 1)
        marker = "          python3 - <<'PY'\n"
        _, heredoc = step.split(marker, 1)
        code, _ = heredoc.split("\n          PY\n", 1)
        return textwrap.dedent(code)

    def valid_inspection(self) -> list[dict[str, object]]:
        return [
            {
                "Id": "sha256:" + "e" * 64,
                "Os": "linux",
                "Architecture": "amd64",
                "RepoDigests": [self.IMAGE],
                "Config": {
                    "User": "65532:65532",
                    "Entrypoint": [
                        "/usr/local/bin/python3",
                        "-I",
                        "-B",
                        "/opt/coding-agent-verifier/azure_key_vault_release_verifier_entrypoint.py",
                    ],
                    "Cmd": ["python3"],
                    "Volumes": None,
                    "Labels": {
                        "org.opencontainers.image.source": self.SOURCE_URL,
                        "org.opencontainers.image.revision": self.SOURCE_COMMIT,
                        "org.opencontainers.image.version": self.VERSION,
                    },
                },
            }
        ]

    def run_inspection(
        self,
        payload: object,
        root: Path,
    ) -> subprocess.CompletedProcess[str]:
        inspect_path = root / "inspect.json"
        inspect_path.write_text(
            json.dumps(payload),
            encoding="utf-8",
            newline="\n",
        )
        environment = os.environ.copy()
        environment.update(
            {
                "EVIDENCE_DIRECTORY": os.fspath(root),
                "VERIFIER_IMAGE": self.IMAGE,
                "VERIFIER_IMAGE_INSPECT_PATH": os.fspath(inspect_path),
                "VERIFIER_EXPECTED_SOURCE_URL": self.SOURCE_URL,
                "VERIFIER_RELEASE_VERSION": self.VERSION,
                "VERIFIER_SOURCE_COMMIT": self.SOURCE_COMMIT,
            }
        )
        return subprocess.run(
            [sys.executable, "-c", self.inspection_code()],
            cwd=REPOSITORY_ROOT,
            env=environment,
            capture_output=True,
            text=True,
            encoding="utf-8",
            check=False,
        )

    def test_valid_image_config_writes_canonical_metadata_evidence(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            completed = self.run_inspection(self.valid_inspection(), root)
            self.assertEqual(completed.returncode, 0, completed.stderr)
            metadata = json.loads(
                (root / "verifier-image-metadata.json").read_text(encoding="utf-8")
            )
            self.assertEqual(
                metadata["schema"],
                "coding-agent-azure-key-vault-release-verifier-image-metadata/v1",
            )
            self.assertEqual(metadata["configuredDigestReference"], self.IMAGE)
            self.assertEqual(metadata["os"], "linux")
            self.assertEqual(metadata["architecture"], "amd64")
            self.assertEqual(metadata["repoDigests"], [self.IMAGE])
            self.assertEqual(metadata["declaredVolumes"], {})
            self.assertEqual(metadata["labels"]["org.opencontainers.image.revision"], self.SOURCE_COMMIT)
            self.assertEqual(
                (root / "verifier-image-id.txt").read_text(encoding="ascii"),
                "sha256:" + "e" * 64 + "\n",
            )

    def test_platform_digest_config_and_label_drift_fail_closed(self) -> None:
        cases = []
        wrong_platform = self.valid_inspection()
        wrong_platform[0]["Architecture"] = "arm64"
        cases.append(("platform", wrong_platform, "linux/amd64"))
        extra_digest = self.valid_inspection()
        extra_digest[0]["RepoDigests"].append("ghcr.io/example/other@sha256:" + "f" * 64)
        cases.append(("repo digest", extra_digest, "exactly"))
        root_user = self.valid_inspection()
        root_user[0]["Config"]["User"] = "0"
        cases.append(("runtime user", root_user, "65532:65532"))
        shell_cmd = self.valid_inspection()
        shell_cmd[0]["Config"]["Cmd"] = ["/bin/sh", "-c", "echo unreviewed"]
        cases.append(("shell command", shell_cmd, "shell-form"))
        declared_volume = self.valid_inspection()
        declared_volume[0]["Config"]["Volumes"] = {"/tmp": {}}
        cases.append(("declared volume", declared_volume, "volumes"))
        label_drift = self.valid_inspection()
        label_drift[0]["Config"]["Labels"]["org.opencontainers.image.revision"] = "b" * 40
        cases.append(("revision label", label_drift, "protected source"))

        for name, payload, message in cases:
            with self.subTest(name=name), tempfile.TemporaryDirectory() as temporary:
                completed = self.run_inspection(copy.deepcopy(payload), Path(temporary))
                self.assertNotEqual(completed.returncode, 0)
                self.assertIn(message, completed.stderr)
                self.assertFalse((Path(temporary) / "verifier-image-metadata.json").exists())


class FakeArtifactMetadataResponse:
    def __init__(
        self,
        payload: bytes,
        status: int = 200,
        url: str | None = None,
        headers: list[tuple[str, str]] | None = None,
    ) -> None:
        self.payload = payload
        self.status = status
        self.url = url
        self.headers = Message()
        response_headers = (
            [
                ("Content-Type", "application/json; charset=utf-8"),
                ("Content-Length", str(len(payload))),
            ]
            if headers is None
            else headers
        )
        for name, value in response_headers:
            self.headers.add_header(name, value)

    def __enter__(self) -> "FakeArtifactMetadataResponse":
        return self

    def __exit__(self, exc_type, exc, traceback) -> None:
        return None

    def geturl(self) -> str:
        if self.url is None:
            raise AssertionError("fake artifact metadata response URL was not bound")
        return self.url

    def read(self, limit: int = -1) -> bytes:
        return self.payload if limit < 0 else self.payload[:limit]


class AzureVerifierArtifactMetadataTests(unittest.TestCase):
    IMAGE = "ghcr.io/example/coding-agent-azure-key-vault-release-verifier"
    IMAGE_DIGEST = "sha256:" + "d" * 64
    SOURCE_COMMIT = "a" * 40
    SOURCE_REF = "refs/tags/azure-verifier-v1.2.3"
    SOURCE_CREATED = "2026-08-27T00:00:00Z"
    RELEASE_VERSION = "v1.2.3"
    REPOSITORY = "example/coding-agent"
    REPOSITORY_ID = "424242"
    RUN_ID = "987654"
    RUN_ATTEMPT = "3"
    ARTIFACTS = {
        "candidate": ("101", "1" * 64, "azure-verifier-release-candidate"),
        "primary": ("102", "2" * 64, "azure-verifier-primary-build"),
        "verification": ("103", "3" * 64, "azure-verifier-verification-build"),
    }

    @staticmethod
    def validation_code() -> str:
        workflow = (REPOSITORY_ROOT / contract.RELEASE_WORKFLOW_PATH).read_text(
            encoding="utf-8"
        )
        step_marker = "      - name: Revalidate protected verifier subject and evidence hashes\n"
        _, remainder = workflow.split(step_marker, 1)
        step, _ = remainder.split(
            "      - name: Log in to GHCR for attestation and signature publication\n",
            1,
        )
        marker = "          python3 - <<'PY'\n"
        _, heredoc = step.split(marker, 1)
        code, _ = heredoc.split("\n          PY\n", 1)
        return textwrap.dedent(code)

    @staticmethod
    def write_json(path: Path, value: object) -> None:
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(
            json.dumps(value, indent=2, sort_keys=True) + "\n",
            encoding="utf-8",
            newline="\n",
        )

    def environment(self) -> dict[str, str]:
        candidate_id, candidate_digest, _ = self.ARTIFACTS["candidate"]
        primary_id, primary_digest, _ = self.ARTIFACTS["primary"]
        verification_id, verification_digest, _ = self.ARTIFACTS["verification"]
        return {
            "VERIFIER_IMAGE": self.IMAGE,
            "VERIFIER_DIGEST": self.IMAGE_DIGEST,
            "SOURCE_COMMIT": self.SOURCE_COMMIT,
            "SOURCE_REF": self.SOURCE_REF,
            "SOURCE_CREATED": self.SOURCE_CREATED,
            "RELEASE_VERSION": self.RELEASE_VERSION,
            "CANDIDATE_ARTIFACT_ID": candidate_id,
            "CANDIDATE_ARTIFACT_DIGEST": candidate_digest,
            "PRIMARY_BUILD_ARTIFACT_ID": primary_id,
            "PRIMARY_BUILD_ARTIFACT_DIGEST": primary_digest,
            "VERIFICATION_BUILD_ARTIFACT_ID": verification_id,
            "VERIFICATION_BUILD_ARTIFACT_DIGEST": verification_digest,
            "GITHUB_API_URL": "https://api.github.com",
            "GITHUB_REPOSITORY": self.REPOSITORY,
            "GITHUB_REPOSITORY_ID": self.REPOSITORY_ID,
            "GITHUB_RUN_ID": self.RUN_ID,
            "GITHUB_RUN_ATTEMPT": self.RUN_ATTEMPT,
            "GITHUB_SHA": self.SOURCE_COMMIT,
            "ARTIFACT_API_TOKEN": "test-artifact-api-token",
        }

    def expected_name(self, role: str) -> str:
        _, _, prefix = self.ARTIFACTS[role]
        return f"{prefix}-{self.SOURCE_COMMIT}-{self.RUN_ID}-{self.RUN_ATTEMPT}"

    def valid_service_metadata(self, role: str) -> dict[str, object]:
        artifact_id, artifact_digest, _ = self.ARTIFACTS[role]
        endpoint = (
            f"https://api.github.com/repos/{self.REPOSITORY}/actions/artifacts/"
            f"{artifact_id}"
        )
        return {
            "id": int(artifact_id),
            "name": self.expected_name(role),
            "size_in_bytes": 4096,
            "url": endpoint,
            "archive_download_url": f"{endpoint}/zip",
            "expired": False,
            "digest": f"sha256:{artifact_digest}",
            "workflow_run": {
                "id": int(self.RUN_ID),
                "repository_id": int(self.REPOSITORY_ID),
                "head_repository_id": int(self.REPOSITORY_ID),
                "head_sha": self.SOURCE_COMMIT,
            },
        }

    def valid_responses(self) -> list[dict[str, object]]:
        return [
            self.valid_service_metadata("candidate"),
            self.valid_service_metadata("primary"),
            self.valid_service_metadata("verification"),
        ]

    def prepare_evidence(self, root: Path) -> Path:
        attested = root / "artifacts" / "azure-verifier-attested"
        upstream = root / "artifacts" / "attestation-upstream"
        subject = {
            "schema": "coding-agent-azure-key-vault-release-verifier-subject/v1",
            "imageRepository": self.IMAGE,
            "imageDigest": self.IMAGE_DIGEST,
            "imageReference": f"{self.IMAGE}@{self.IMAGE_DIGEST}",
            "platform": "linux/amd64",
            "sourceCommit": self.SOURCE_COMMIT,
            "sourceRef": self.SOURCE_REF,
            "sourceCreatedAtUtc": self.SOURCE_CREATED,
            "releaseVersion": self.RELEASE_VERSION,
        }
        self.write_json(attested / "subject.json", subject)

        builds = {}
        for role, job in (("primary", "build_primary"), ("verification", "build_verification")):
            build = {
                "schema": "coding-agent-azure-key-vault-release-verifier-build-evidence/v1",
                "role": role,
                "job": job,
                "runner": {
                    "environment": "github-hosted",
                    "name": f"GitHub Actions {role}",
                    "os": "Linux",
                    "arch": "X64",
                },
                "imageRepository": self.IMAGE,
                "imageDigest": self.IMAGE_DIGEST,
                "sourceCommit": self.SOURCE_COMMIT,
                "sourceRef": self.SOURCE_REF,
                "sourceCreatedAtUtc": self.SOURCE_CREATED,
                "releaseVersion": self.RELEASE_VERSION,
            }
            builds[role] = build
            self.write_json(upstream / role / "build-evidence.json", build)
            self.write_json(attested / "builds" / f"{role}-build-evidence.json", build)

        _, primary_digest, _ = self.ARTIFACTS["primary"]
        _, verification_digest, _ = self.ARTIFACTS["verification"]
        reproducibility = {
            "schema": "coding-agent-azure-key-vault-release-verifier-reproducibility/v1",
            "imageReference": f"{self.IMAGE}@{self.IMAGE_DIGEST}",
            "primary": {
                "job": "build_primary",
                "artifactId": self.ARTIFACTS["primary"][0],
                "artifactDigest": primary_digest,
                "imageDigest": self.IMAGE_DIGEST,
            },
            "verification": {
                "job": "build_verification",
                "artifactId": self.ARTIFACTS["verification"][0],
                "artifactDigest": verification_digest,
                "imageDigest": self.IMAGE_DIGEST,
            },
            "digestsEqual": True,
            "runnerBoundary": "distinct-github-hosted-jobs",
        }
        self.write_json(attested / "reproducibility.json", reproducibility)
        return attested

    def execute(
        self,
        responses: list[object],
        *,
        environment_overrides: dict[str, str] | None = None,
    ) -> tuple[dict[str, object], list[object], list[object]]:
        with tempfile.TemporaryDirectory() as temporary:
            attested = self.prepare_evidence(Path(temporary))
            environment = self.environment()
            if environment_overrides:
                environment.update(environment_overrides)
            pending = list(responses)
            requests = []
            opener_handlers = []

            class FakeArtifactMetadataOpener:
                def open(inner_self, request, timeout=0):
                    requests.append(request)
                    self.assertEqual(timeout, 15)
                    if not pending:
                        raise AssertionError("unexpected extra artifact metadata request")
                    response = pending.pop(0)
                    if isinstance(response, BaseException):
                        raise response
                    if isinstance(response, FakeArtifactMetadataResponse):
                        if response.url is None:
                            response.url = request.full_url
                        return response
                    if isinstance(response, bytes):
                        payload = response
                    else:
                        payload = json.dumps(response).encode("utf-8")
                    return FakeArtifactMetadataResponse(payload, url=request.full_url)

            def fake_build_opener(*handlers):
                opener_handlers.extend(handlers)
                return FakeArtifactMetadataOpener()

            previous = Path.cwd()
            try:
                os.chdir(attested)
                with mock.patch.dict(os.environ, environment, clear=False), mock.patch(
                    "urllib.request.build_opener",
                    side_effect=fake_build_opener,
                ):
                    exec(
                        compile(
                            self.validation_code(),
                            "release-azure-key-vault-verifier-image.yml:artifact-metadata",
                            "exec",
                        ),
                        {"__name__": "__main__"},
                    )
                self.assertFalse(pending, "all service responses must be consumed")
                result = json.loads(
                    (attested / "artifact-metadata.json").read_text(encoding="utf-8")
                )
                return result, requests, opener_handlers
            finally:
                os.chdir(previous)

    def test_valid_service_metadata_writes_bound_inventory_evidence(self) -> None:
        result, requests, opener_handlers = self.execute(self.valid_responses())
        self.assertEqual(
            result["schema"],
            "coding-agent-azure-key-vault-release-verifier-artifact-metadata/v1",
        )
        self.assertEqual(result["repository"], self.REPOSITORY)
        self.assertEqual(result["repositoryId"], self.REPOSITORY_ID)
        self.assertEqual(result["runId"], self.RUN_ID)
        self.assertEqual(result["runAttempt"], self.RUN_ATTEMPT)
        self.assertEqual(result["sourceCommit"], self.SOURCE_COMMIT)
        self.assertEqual(len(opener_handlers), 3)
        self.assertIsInstance(opener_handlers[0], ProxyHandler)
        self.assertEqual(opener_handlers[0].proxies, {})
        self.assertIsInstance(opener_handlers[1], HTTPRedirectHandler)
        self.assertEqual(type(opener_handlers[1]).__name__, "NoRedirectHandler")
        self.assertIsInstance(opener_handlers[2], HTTPSHandler)
        tls_context = opener_handlers[2]._context
        self.assertEqual(tls_context.minimum_version, ssl.TLSVersion.TLSv1_2)
        self.assertEqual(tls_context.verify_mode, ssl.CERT_REQUIRED)
        self.assertTrue(tls_context.check_hostname)
        self.assertIsNone(tls_context.keylog_filename)
        self.assertTrue(tls_context.get_ca_certs())
        self.assertEqual(len(requests), 3)
        for request, role in zip(requests, ("candidate", "primary", "verification")):
            artifact_id, artifact_digest, _ = self.ARTIFACTS[role]
            endpoint = (
                f"https://api.github.com/repos/{self.REPOSITORY}/actions/artifacts/"
                f"{artifact_id}"
            )
            self.assertEqual(request.full_url, endpoint)
            self.assertEqual(request.get_method(), "GET")
            self.assertIsNone(request.data)
            self.assertEqual(
                {name.lower(): value for name, value in request.header_items()},
                {
                    "accept": "application/vnd.github+json",
                    "authorization": "Bearer test-artifact-api-token",
                    "user-agent": "coding-agent-azure-verifier-release",
                    "x-github-api-version": "2026-03-10",
                },
            )
            evidence = result["artifacts"][role]
            self.assertEqual(evidence["artifactId"], artifact_id)
            self.assertEqual(evidence["archiveDigest"], f"sha256:{artifact_digest}")
            self.assertEqual(evidence["name"], self.expected_name(role))
            self.assertEqual(evidence["apiUrl"], endpoint)
            self.assertEqual(evidence["archiveDownloadUrl"], f"{endpoint}/zip")
            self.assertEqual(evidence["repositoryId"], self.REPOSITORY_ID)
            self.assertEqual(evidence["workflowRunId"], self.RUN_ID)
            self.assertFalse(evidence["expired"])

    def test_duplicate_and_oversized_service_json_fail_closed(self) -> None:
        cases = (
            (b'{"id":101,"id":102}', "duplicate subject property: id"),
            (b"{" + b" " * 65536, "empty or oversized"),
        )
        for payload, message in cases:
            with self.subTest(message=message), self.assertRaisesRegex(SystemExit, message):
                self.execute([payload])

    def test_service_identity_and_integrity_drift_fail_closed(self) -> None:
        cases = {
            "id": ("id", 999),
            "boolean id": ("id", True),
            "name": ("name", "unreviewed-name"),
            "digest": ("digest", "sha256:" + "f" * 64),
            "api url": ("url", "https://example.invalid/artifact"),
            "archive url": ("archive_download_url", "https://example.invalid/archive"),
            "expired": ("expired", True),
            "zero size": ("size_in_bytes", 0),
            "boolean size": ("size_in_bytes", True),
        }
        for name, (field, value) in cases.items():
            responses = self.valid_responses()
            responses[0][field] = value
            with self.subTest(name=name), self.assertRaisesRegex(SystemExit, "service metadata differs"):
                self.execute(responses)

    def test_workflow_run_and_repository_identity_drift_fail_closed(self) -> None:
        cases = {
            "run id": ("id", 1),
            "boolean run id": ("id", True),
            "head sha": ("head_sha", "b" * 40),
            "repository id": ("repository_id", 1),
            "head repository id": ("head_repository_id", 1),
        }
        for name, (field, value) in cases.items():
            responses = self.valid_responses()
            responses[0]["workflow_run"][field] = value
            with self.subTest(name=name), self.assertRaisesRegex(SystemExit, "service metadata differs"):
                self.execute(responses)

    def test_http_transport_timeout_and_non_object_json_fail_closed(self) -> None:
        cases = (
            (FakeArtifactMetadataResponse(b"{}", status=500), "returned HTTP 500"),
            (URLError("network unavailable"), "request failed: URLError"),
            (TimeoutError("timed out"), "request failed: TimeoutError"),
            (b"[]", "not a JSON object"),
        )
        for response, message in cases:
            with self.subTest(message=message), self.assertRaisesRegex(SystemExit, message):
                self.execute([response])

    def test_final_response_url_drift_fails_closed(self) -> None:
        payload = json.dumps(self.valid_service_metadata("candidate")).encode("utf-8")
        response = FakeArtifactMetadataResponse(
            payload,
            url="https://example.invalid/redirected-artifact",
        )
        with self.assertRaisesRegex(SystemExit, "response URL drifted"):
            self.execute([response])

    def test_response_media_type_and_content_encoding_fail_closed(self) -> None:
        payload = json.dumps(self.valid_service_metadata("candidate")).encode("utf-8")
        content_length = ("Content-Length", str(len(payload)))
        cases = (
            ("missing content type", [content_length], "media type is invalid"),
            (
                "duplicate content type",
                [
                    ("Content-Type", "application/json"),
                    ("Content-Type", "application/vnd.github+json"),
                    content_length,
                ],
                "media type is invalid",
            ),
            (
                "unexpected media type",
                [("Content-Type", "text/html; charset=utf-8"), content_length],
                "media type is invalid",
            ),
            (
                "non-UTF-8 charset",
                [("Content-Type", "application/json; charset=iso-8859-1"), content_length],
                "media type is invalid",
            ),
            (
                "compressed response",
                [
                    ("Content-Type", "application/json; charset=utf-8"),
                    ("Content-Encoding", "gzip"),
                    content_length,
                ],
                "content encoding is invalid",
            ),
        )
        for name, headers, message in cases:
            response = FakeArtifactMetadataResponse(payload, headers=headers)
            with self.subTest(name=name), self.assertRaisesRegex(SystemExit, message):
                self.execute([response])

    def test_response_framing_and_declared_length_fail_closed(self) -> None:
        payload = json.dumps(self.valid_service_metadata("candidate")).encode("utf-8")
        media_type = ("Content-Type", "application/json; charset=utf-8")
        cases = (
            (
                "duplicate content length",
                [media_type, ("Content-Length", str(len(payload))), ("Content-Length", str(len(payload)))],
                "framing is invalid",
            ),
            (
                "content length with transfer encoding",
                [media_type, ("Content-Length", str(len(payload))), ("Transfer-Encoding", "chunked")],
                "framing is invalid",
            ),
            (
                "unsupported transfer encoding",
                [media_type, ("Transfer-Encoding", "gzip")],
                "framing is invalid",
            ),
            (
                "noncanonical content length",
                [media_type, ("Content-Length", f"0{len(payload)}")],
                "framing is invalid",
            ),
            (
                "oversized declared length",
                [media_type, ("Content-Length", "65537")],
                "empty or oversized",
            ),
            (
                "declared length mismatch",
                [media_type, ("Content-Length", str(len(payload) + 1))],
                "length does not match Content-Length",
            ),
        )
        for name, headers, message in cases:
            response = FakeArtifactMetadataResponse(payload, headers=headers)
            with self.subTest(name=name), self.assertRaisesRegex(SystemExit, message):
                self.execute([response])

    def test_chunked_vendor_json_response_is_accepted(self) -> None:
        responses = self.valid_responses()
        payload = json.dumps(responses[0]).encode("utf-8")
        responses[0] = FakeArtifactMetadataResponse(
            payload,
            headers=[
                ("Content-Type", "application/vnd.github+json"),
                ("Transfer-Encoding", "chunked"),
            ],
        )
        result, _, _ = self.execute(responses)
        self.assertEqual(result["artifacts"]["candidate"]["artifactId"], self.ARTIFACTS["candidate"][0])

    def test_tls_environment_overrides_fail_closed_before_network(self) -> None:
        paths = ssl.get_default_verify_paths()
        names = (
            "SSLKEYLOGFILE",
            paths.openssl_cafile_env,
            paths.openssl_capath_env,
        )
        for name in names:
            if name is None:
                continue
            with self.subTest(name=name), self.assertRaisesRegex(
                SystemExit,
                "TLS environment overrides are forbidden",
            ):
                self.execute([], environment_overrides={name: "unreviewed"})

    def test_noncanonical_api_repository_and_source_environment_fail_closed(self) -> None:
        cases = (
            ({"GITHUB_API_URL": "http://api.github.com"}, "canonical GitHub HTTPS endpoint"),
            ({"GITHUB_REPOSITORY_ID": "0"}, "repository ID is not canonical"),
            ({"GITHUB_SHA": "b" * 40}, "source SHA drifted"),
            ({"ARTIFACT_API_TOKEN": ""}, "token is unavailable or malformed"),
        )
        for overrides, message in cases:
            with self.subTest(message=message), self.assertRaisesRegex(SystemExit, message):
                self.execute(self.valid_responses(), environment_overrides=overrides)


class AzureVerifierRuntimeContractMutationTests(unittest.TestCase):
    FILES = (
        contract.DOCKERFILE_PATH,
        contract.ENTRYPOINT_PATH,
        contract.RUNTIME_WORKFLOW_PATH,
        contract.RELEASE_WORKFLOW_PATH,
        contract.PRODUCTION_CI_PATH,
        contract.REMOTE_BUILDKIT_HELPER_PATH,
        contract.BOUNDED_BUILDKIT_COLLECTOR_PATH,
    )

    def copy_contract(self, root: Path) -> None:
        for relative in self.FILES:
            target = root / relative
            target.parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(REPOSITORY_ROOT / relative, target)

    def mutation_fails(
        self,
        relative: Path,
        old: str,
        new: str,
        message: str,
        *,
        expected_count: int = 1,
        replace_count: int | None = None,
    ) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            self.copy_contract(root)
            contract.validate(root)
            path = root / relative
            text = path.read_text(encoding="utf-8")
            self.assertEqual(
                text.count(old),
                expected_count,
                f"mutation anchor count for {old!r}",
            )
            replacements = expected_count if replace_count is None else replace_count
            path.write_text(
                text.replace(old, new, replacements),
                encoding="utf-8",
                newline="\n",
            )
            with self.assertRaisesRegex(contract.ContractError, message):
                contract.validate(root)

    def test_repository_contract_passes(self) -> None:
        contract.validate(REPOSITORY_ROOT)

    def test_release_builder_non_remote_driver_is_rejected(self) -> None:
        self.mutation_fails(
            contract.RELEASE_WORKFLOW_PATH,
            "          driver: remote\n",
            "          driver: docker-container\n",
            "contains forbidden fragment",
            expected_count=2,
            replace_count=1,
        )

    def test_release_builder_binary_cache_reenablement_is_rejected(self) -> None:
        self.mutation_fails(
            contract.RELEASE_WORKFLOW_PATH,
            "          cache-binary: false\n",
            "          cache-binary: true\n",
            "cache-binary: true",
            expected_count=2,
            replace_count=1,
        )

    def test_release_builder_setup_action_cleanup_defense_removal_is_rejected(self) -> None:
        self.mutation_fails(
            contract.RELEASE_WORKFLOW_PATH,
            "          cleanup: true\n",
            "          cleanup: false\n",
            "cleanup: false",
            expected_count=2,
            replace_count=1,
        )

    def test_release_builder_insecure_entitlement_is_rejected(self) -> None:
        self.mutation_fails(
            contract.REMOTE_BUILDKIT_HELPER_PATH,
            'BUILDKIT_COMMAND = ("--log-format=text",)',
            'BUILDKIT_COMMAND = ("--log-format=text", "--allow-insecure-entitlement=security.insecure")',
            "remote BuildKit boundary helper",
        )

    def test_release_builder_missing_evidence_workspace_custody_is_rejected(self) -> None:
        self.mutation_fails(
            contract.RELEASE_WORKFLOW_PATH,
            '          --workspace "${GITHUB_WORKSPACE}"\n',
            "",
            "protected Azure verifier",
            expected_count=4,
            replace_count=1,
        )

    def test_release_builder_direct_github_expression_for_container_is_rejected(self) -> None:
        self.mutation_fails(
            contract.RELEASE_WORKFLOW_PATH,
            '--container "${BUILDKIT_CONTAINER}"',
            '--container "${{ env.BUILDKIT_CONTAINER }}"',
            "BUILDKIT_CONTAINER",
            expected_count=8,
            replace_count=1,
        )

    def test_release_builder_missing_verify_environment_binding_is_rejected(self) -> None:
        self.mutation_fails(
            contract.RELEASE_WORKFLOW_PATH,
            "          BUILDKIT_CONTAINER: ${{ steps.buildkit-primary.outputs.container }}\n",
            "",
            "trusted environment binding",
        )

    def test_release_builder_wrong_verify_environment_source_is_rejected(self) -> None:
        self.mutation_fails(
            contract.RELEASE_WORKFLOW_PATH,
            "          BUILDX_BUILDER: ${{ steps.buildx-primary.outputs.name }}\n",
            "          BUILDX_BUILDER: ${{ steps.buildx-verification.outputs.name }}\n",
            "trusted environment binding",
        )

    def test_release_builder_direct_step_output_in_verify_shell_is_rejected(self) -> None:
        self.mutation_fails(
            contract.RELEASE_WORKFLOW_PATH,
            "python3 tools/ci/remote_buildkit_boundary.py verify\n"
            '          --container "${BUILDKIT_CONTAINER}"',
            "python3 tools/ci/remote_buildkit_boundary.py verify\n"
            '          --container "${{ steps.buildkit-primary.outputs.container }}"',
            "BUILDKIT_CONTAINER",
            expected_count=2,
            replace_count=1,
        )

    def test_release_builder_unquoted_verify_builder_variable_is_rejected(self) -> None:
        self.mutation_fails(
            contract.RELEASE_WORKFLOW_PATH,
            "python3 tools/ci/remote_buildkit_boundary.py verify\n"
            '          --container "${BUILDKIT_CONTAINER}"\n'
            '          --builder "${BUILDX_BUILDER}"',
            "python3 tools/ci/remote_buildkit_boundary.py verify\n"
            '          --container "${BUILDKIT_CONTAINER}"\n'
            "          --builder ${BUILDX_BUILDER}",
            "BUILDX_BUILDER",
            expected_count=2,
            replace_count=1,
        )

    def test_release_builder_evidence_no_follow_is_rejected(self) -> None:
        self.mutation_fails(
            contract.REMOTE_BUILDKIT_HELPER_PATH,
            "os.O_WRONLY | os.O_CREAT | os.O_EXCL | os.O_NOFOLLOW | os.O_CLOEXEC",
            "os.O_WRONLY | os.O_CREAT | os.O_EXCL | os.O_CLOEXEC",
            "remote BuildKit boundary helper",
        )

    def test_release_builder_alternate_config_is_rejected(self) -> None:
        self.mutation_fails(
            contract.RELEASE_WORKFLOW_PATH,
            "          cleanup: true\n",
            "          cleanup: true\n          buildkitd-config-inline: attacker.toml\n",
            "contains forbidden fragment",
            expected_count=2,
            replace_count=1,
        )

    def test_release_build_request_allow_is_rejected(self) -> None:
        self.mutation_fails(
            contract.RELEASE_WORKFLOW_PATH,
            "          pull: true\n",
            "          pull: true\n          allow: network.host\n",
            "contains forbidden fragment",
            expected_count=2,
            replace_count=1,
        )

    def test_dockerfile_frontend_drift_is_rejected(self) -> None:
        self.mutation_fails(
            contract.DOCKERFILE_PATH,
            contract.EXPECTED_DOCKERFILE_SYNTAX,
            "# syntax=docker/dockerfile:1.7.2@sha256:a57df69d0ea827fb7266491f2813635de6f17269be881f696fbfdf2d83dda33e",
            "Dockerfile frontend",
        )

    def test_buildkit_syntax_argument_is_rejected(self) -> None:
        self.mutation_fails(
            contract.DOCKERFILE_PATH,
            contract.EXPECTED_DOCKERFILE_SYNTAX,
            contract.EXPECTED_DOCKERFILE_SYNTAX
            + "\nARG BUILDKIT_SYNTAX=attacker.invalid/frontend:latest",
            "forbidden fragment: ARG BUILDKIT_SYNTAX",
        )

    def test_verifier_local_validation_without_network_isolation_is_rejected(self) -> None:
        self.mutation_fails(
            contract.DOCKERFILE_PATH,
            "RUN --network=none python3 -I -B",
            "RUN python3 -I -B",
            "RUN --network=none python3",
        )

    def test_verifier_local_validation_with_host_network_is_rejected(self) -> None:
        self.mutation_fails(
            contract.DOCKERFILE_PATH,
            "RUN --network=none python3 -I -B",
            "RUN --network=host python3 -I -B",
            "RUN --network=none python3",
        )

    def test_verifier_duplicate_network_mode_is_rejected(self) -> None:
        self.mutation_fails(
            contract.DOCKERFILE_PATH,
            "RUN --network=none python3 -I -B",
            "RUN --network=none --network=host python3 -I -B",
            "missing required fragment: RUN --network=none python3",
        )

    def test_mutable_python_base_is_rejected(self) -> None:
        self.mutation_fails(
            contract.DOCKERFILE_PATH,
            contract.PYTHON_BASE,
            "python:3.12.11-slim-bookworm",
            "FROM python:3.12.11-slim-bookworm",
        )

    def test_variable_python_base_is_rejected(self) -> None:
        self.mutation_fails(
            contract.DOCKERFILE_PATH,
            f"FROM {contract.PYTHON_BASE} AS verifier",
            f"ARG PYTHON_IMAGE={contract.PYTHON_BASE}\nFROM ${{PYTHON_IMAGE}} AS verifier",
            "forbidden fragment: ARG PYTHON_IMAGE",
        )

    def test_copying_whole_repository_is_rejected(self) -> None:
        self.mutation_fails(
            contract.DOCKERFILE_PATH,
            "COPY --chown=0:0 tools/ci/azure_key_vault_release_verifier_entrypoint.py azure_key_vault_release_verifier_entrypoint.py",
            "COPY . /opt/coding-agent-verifier",
            "COPY --chown=0:0",
        )

    def test_root_runtime_user_is_rejected(self) -> None:
        self.mutation_fails(
            contract.DOCKERFILE_PATH,
            "USER 65532:65532",
            "USER 0",
            "USER 65532:65532",
        )

    def test_declared_dockerfile_volume_is_rejected(self) -> None:
        self.mutation_fails(
            contract.DOCKERFILE_PATH,
            "USER 65532:65532",
            "VOLUME /tmp\nUSER 65532:65532",
            "forbidden fragment: VOLUME",
        )

    def test_shell_subprocess_entrypoint_is_rejected(self) -> None:
        self.mutation_fails(
            contract.ENTRYPOINT_PATH,
            "import sys\n",
            "import sys\nimport subprocess\n",
            "forbidden fragment: subprocess",
        )

    def test_arbitrary_manifest_path_argument_is_rejected(self) -> None:
        self.mutation_fails(
            contract.ENTRYPOINT_PATH,
            'parser.add_argument("--expected-change-id", required=True)',
            'parser.add_argument("--expected-change-id", required=True)\n    parser.add_argument("--manifest", required=True)',
            "parser.add_argument",
        )

    def test_runtime_checkout_is_rejected(self) -> None:
        self.mutation_fails(
            contract.RUNTIME_WORKFLOW_PATH,
            "    steps:\n",
            f"    steps:\n      - uses: {contract.CHECKOUT_ACTION}\n",
            "forbidden fragment: actions/checkout@",
        )

    def test_runtime_release_evidence_is_downloaded_by_immutable_artifact_id(self) -> None:
        self.mutation_fails(
            contract.RUNTIME_WORKFLOW_PATH,
            '          artifact-ids: ${{ inputs.evidence_artifact_id }}\n',
            '          name: ${{ inputs.evidence_artifact_id }}\n',
            "artifact-ids",
        )

    def test_runtime_artifact_id_cannot_alias_the_run_id(self) -> None:
        self.mutation_fails(
            contract.RUNTIME_WORKFLOW_PATH,
            '          artifact-ids: ${{ inputs.evidence_artifact_id }}\n',
            '          artifact-ids: ${{ inputs.evidence_run_id }}\n',
            "inputs.evidence_artifact_id",
        )

    def test_runtime_artifact_id_environment_binding_is_required(self) -> None:
        self.mutation_fails(
            contract.RUNTIME_WORKFLOW_PATH,
            '      EVIDENCE_ARTIFACT_ID: ${{ inputs.evidence_artifact_id }}\n',
            '      EVIDENCE_ARTIFACT_ID: ${{ inputs.evidence_run_id }}\n',
            "EVIDENCE_ARTIFACT_ID",
        )

    def test_runtime_artifact_id_validation_cannot_be_relaxed(self) -> None:
        self.mutation_fails(
            contract.RUNTIME_WORKFLOW_PATH,
            '          [[ "${EVIDENCE_ARTIFACT_ID}" =~ ${artifact_id} ]]\n',
            '          [[ -n "${EVIDENCE_ARTIFACT_ID}" ]]\n',
            "EVIDENCE_ARTIFACT_ID",
        )

    def test_runtime_evidence_download_cannot_merge_multiple_artifacts(self) -> None:
        self.mutation_fails(
            contract.RUNTIME_WORKFLOW_PATH,
            '          merge-multiple: false\n',
            '          merge-multiple: true\n',
            "merge-multiple: false",
        )

    def test_runtime_evidence_download_digest_mismatch_is_fatal(self) -> None:
        self.mutation_fails(
            contract.RUNTIME_WORKFLOW_PATH,
            '          digest-mismatch: error\n',
            '          digest-mismatch: warn\n',
            "digest-mismatch: error",
        )

    def test_runtime_cross_run_download_requires_job_token(self) -> None:
        self.mutation_fails(
            contract.RUNTIME_WORKFLOW_PATH,
            '          github-token: ${{ github.token }}\n',
            '',
            "github-token",
        )

    def test_runtime_cross_run_download_requires_exact_repository(self) -> None:
        self.mutation_fails(
            contract.RUNTIME_WORKFLOW_PATH,
            '          repository: ${{ github.repository }}\n',
            '          repository: attacker/unreviewed\n',
            "github.repository",
        )

    def test_runtime_cross_run_download_requires_exact_run_id(self) -> None:
        self.mutation_fails(
            contract.RUNTIME_WORKFLOW_PATH,
            '          run-id: ${{ inputs.evidence_run_id }}\n',
            '          run-id: 1\n',
            "inputs.evidence_run_id",
        )

    def test_runtime_evidence_records_artifact_id_not_mutable_name(self) -> None:
        self.mutation_fails(
            contract.RUNTIME_WORKFLOW_PATH,
            '              "evidenceArtifactId": os.environ["EVIDENCE_ARTIFACT_ID"],\n',
            '              "evidenceArtifactName": os.environ["EVIDENCE_ARTIFACT_ID"],\n',
            "evidenceArtifactName",
        )

    def test_runtime_evidence_schema_cannot_silently_downgrade(self) -> None:
        self.mutation_fails(
            contract.RUNTIME_WORKFLOW_PATH,
            '              "schema": "coding-agent-azure-key-vault-release-verifier-runtime/v2",\n',
            '              "schema": "coding-agent-azure-key-vault-release-verifier-runtime/v1",\n',
            "runtime/v2",
        )

    def test_runtime_evidence_upload_missing_files_is_fatal(self) -> None:
        self.mutation_fails(
            contract.RUNTIME_WORKFLOW_PATH,
            '          if-no-files-found: error\n',
            '          if-no-files-found: warn\n',
            'if-no-files-found: error',
        )

    def test_runtime_evidence_upload_cannot_overwrite(self) -> None:
        self.mutation_fails(
            contract.RUNTIME_WORKFLOW_PATH,
            '          overwrite: false\n',
            '          overwrite: true\n',
            'overwrite: false',
        )

    def test_runtime_evidence_retention_is_ninety_days(self) -> None:
        self.mutation_fails(
            contract.RUNTIME_WORKFLOW_PATH,
            '          retention-days: 90\n',
            '          retention-days: 30\n',
            'retention-days: 90',
        )

    def test_runtime_evidence_hidden_files_remain_excluded(self) -> None:
        self.mutation_fails(
            contract.RUNTIME_WORKFLOW_PATH,
            '          include-hidden-files: false\n',
            '          include-hidden-files: true\n',
            'include-hidden-files: false',
        )

    def test_runtime_id_token_permission_is_rejected(self) -> None:
        self.mutation_fails(
            contract.RUNTIME_WORKFLOW_PATH,
            "      packages: read # Pull only the exact verifier and candidate digests.\n",
            "      packages: read # Pull only the exact verifier and candidate digests.\n      id-token: write # forbidden privilege regression\n",
            "forbidden fragment: id-token: write",
        )

    def test_runtime_mutable_image_input_is_rejected(self) -> None:
        self.mutation_fails(
            contract.RUNTIME_WORKFLOW_PATH,
            "VERIFIER_IMAGE: ${{ vars.AZURE_KEY_VAULT_RELEASE_VERIFIER_IMAGE }}",
            "VERIFIER_IMAGE: ${{ inputs.verifier_image }}",
            "VERIFIER_IMAGE",
        )

    def test_runtime_source_url_must_bind_current_repository(self) -> None:
        self.mutation_fails(
            contract.RUNTIME_WORKFLOW_PATH,
            'expected_source_url="${GITHUB_SERVER_URL}/${GITHUB_REPOSITORY}"',
            'expected_source_url="https://github.com/attacker/unreviewed"',
            "expected_source_url",
        )

    def test_runtime_version_must_bind_protected_source_ref(self) -> None:
        self.mutation_fails(
            contract.RUNTIME_WORKFLOW_PATH,
            'verifier_release_version="${VERIFIER_SOURCE_REF#refs/tags/azure-verifier-v}"',
            'verifier_release_version="0.0.0-unreviewed"',
            "verifier_release_version",
        )

    def test_runtime_image_platform_is_exact(self) -> None:
        self.mutation_fails(
            contract.RUNTIME_WORKFLOW_PATH,
            'if image.get("Os") != "linux" or image.get("Architecture") != "amd64":',
            'if image.get("Os") != "linux":',
            "Architecture",
        )

    def test_runtime_repo_digest_binding_is_required(self) -> None:
        self.mutation_fails(
            contract.RUNTIME_WORKFLOW_PATH,
            "or repo_digests != [expected_image]",
            "or not repo_digests",
            "expected_image",
        )

    def test_runtime_config_user_binding_is_required(self) -> None:
        self.mutation_fails(
            contract.RUNTIME_WORKFLOW_PATH,
            'if config.get("User") != "65532:65532":',
            'if not config.get("User"):',
            "config.get",
        )

    def test_runtime_exec_entrypoint_binding_is_required(self) -> None:
        self.mutation_fails(
            contract.RUNTIME_WORKFLOW_PATH,
            'if config.get("Entrypoint") != expected_entrypoint:',
            'if not config.get("Entrypoint"):',
            "expected_entrypoint",
        )

    def test_runtime_shell_form_cmd_is_rejected(self) -> None:
        self.mutation_fails(
            contract.RUNTIME_WORKFLOW_PATH,
            'or cmd[:2] in (["/bin/sh", "-c"], ["/bin/bash", "-c"])',
            "or False",
            "bin/sh",
        )

    def test_runtime_declared_volumes_are_rejected(self) -> None:
        self.mutation_fails(
            contract.RUNTIME_WORKFLOW_PATH,
            "if declared_volumes not in (None, {}):",
            "if False:",
            "declared_volumes",
        )

    def test_runtime_oci_source_label_binding_is_required(self) -> None:
        self.mutation_fails(
            contract.RUNTIME_WORKFLOW_PATH,
            '"org.opencontainers.image.source": os.environ["VERIFIER_EXPECTED_SOURCE_URL"]',
            '"org.opencontainers.image.source": "https://github.com/attacker/unreviewed"',
            "org.opencontainers.image.source",
        )

    def test_runtime_oci_revision_label_binding_is_required(self) -> None:
        self.mutation_fails(
            contract.RUNTIME_WORKFLOW_PATH,
            '"org.opencontainers.image.revision": os.environ["VERIFIER_SOURCE_COMMIT"]',
            '"org.opencontainers.image.revision": "unreviewed"',
            "org.opencontainers.image.revision",
        )

    def test_runtime_oci_version_label_binding_is_required(self) -> None:
        self.mutation_fails(
            contract.RUNTIME_WORKFLOW_PATH,
            '"org.opencontainers.image.version": os.environ["VERIFIER_RELEASE_VERSION"]',
            '"org.opencontainers.image.version": "unreviewed"',
            "org.opencontainers.image.version",
        )

    def test_runtime_content_binding_must_be_recorded_in_evidence(self) -> None:
        self.mutation_fails(
            contract.RUNTIME_WORKFLOW_PATH,
            '"verifierImageContentBindingVerified": True',
            '"verifierImageContentBindingVerified": False',
            "verifierImageContentBindingVerified",
        )

    def test_runtime_network_access_is_rejected(self) -> None:
        self.mutation_fails(
            contract.RUNTIME_WORKFLOW_PATH,
            "--network none",
            "--network bridge",
            "--network none",
        )

    def test_runtime_writable_root_is_rejected(self) -> None:
        self.mutation_fails(
            contract.RUNTIME_WORKFLOW_PATH,
            "--read-only",
            "--tmpfs /tmp",
            "--read-only",
        )

    def test_runtime_workspace_mount_is_rejected(self) -> None:
        self.mutation_fails(
            contract.RUNTIME_WORKFLOW_PATH,
            '--volume "${INPUT_DIRECTORY}:/inputs:ro"',
            '--volume "${GITHUB_WORKSPACE}:/inputs:ro"',
            "GITHUB_WORKSPACE",
        )

    def test_runtime_cosign_identity_is_required(self) -> None:
        self.mutation_fails(
            contract.RUNTIME_WORKFLOW_PATH,
            '--certificate-identity "${VERIFIER_CERTIFICATE_IDENTITY}"',
            "--certificate-identity-regexp '.*'",
            "certificate-identity",
        )

    def test_runtime_github_attestation_verification_is_required(self) -> None:
        self.mutation_fails(
            contract.RUNTIME_WORKFLOW_PATH,
            '/usr/local/bin/gh attestation verify "oci://${VERIFIER_IMAGE}"',
            'echo "skipped attestation verification for ${VERIFIER_IMAGE}"',
            "/usr/local/bin/gh attestation verify",
        )

    def test_runtime_github_cli_binary_checksum_is_pinned(self) -> None:
        self.mutation_fails(
            contract.RUNTIME_WORKFLOW_PATH,
            'binary_expected="141507c337e8b202ad398550c3b73d72f5af92e86f71665214538a81efd4c409"',
            'binary_expected="' + ("0" * 64) + '"',
            "141507c3",
        )

    def test_runtime_github_cli_verifier_entry_checksum_is_pinned(self) -> None:
        self.mutation_fails(
            contract.RUNTIME_WORKFLOW_PATH,
            'echo "141507c337e8b202ad398550c3b73d72f5af92e86f71665214538a81efd4c409  /usr/local/bin/gh" | sha256sum --check --strict',
            'echo "' + ("0" * 64) + '  /usr/local/bin/gh" | sha256sum --check --strict',
            "141507c3",
        )

    def test_runtime_rejects_named_step_between_github_cli_installer_and_verifier(self) -> None:
        verifier = "      - name: Verify registry-published verifier provenance and SBOM attestations\n"
        self.mutation_fails(
            contract.RUNTIME_WORKFLOW_PATH,
            verifier,
            "      - name: Replace reviewed GitHub CLI\n"
            "        run: sudo cp /tmp/gh /usr/local/bin/gh\n\n"
            + verifier,
            "immediately before",
        )

    def test_runtime_rejects_unnamed_step_between_github_cli_installer_and_verifier(self) -> None:
        verifier = "      - name: Verify registry-published verifier provenance and SBOM attestations\n"
        self.mutation_fails(
            contract.RUNTIME_WORKFLOW_PATH,
            verifier,
            "      - run: sudo cp /tmp/gh /usr/local/bin/gh\n\n" + verifier,
            "immediately before",
        )

    def test_runtime_registry_attestation_bundle_is_required(self) -> None:
        self.mutation_fails(
            contract.RUNTIME_WORKFLOW_PATH,
            "--bundle-from-oci",
            "--bundle local-unreviewed.json",
            "bundle-from-oci",
        )

    def test_runtime_attestation_signer_workflow_is_required(self) -> None:
        self.mutation_fails(
            contract.RUNTIME_WORKFLOW_PATH,
            '--signer-workflow "${signer_workflow}"',
            '--signer-repo "${GITHUB_REPOSITORY}"',
            "signer-workflow",
        )

    def test_runtime_attestation_source_ref_is_required(self) -> None:
        self.mutation_fails(
            contract.RUNTIME_WORKFLOW_PATH,
            '--source-ref "${VERIFIER_SOURCE_REF}"',
            '--source-ref "refs/heads/main"',
            "source-ref",
        )

    def test_runtime_attestation_source_digest_is_required(self) -> None:
        self.mutation_fails(
            contract.RUNTIME_WORKFLOW_PATH,
            '--source-digest "${VERIFIER_SOURCE_COMMIT}"',
            '--source-digest "${EXPECTED_SOURCE_COMMIT}"',
            "source-digest",
        )

    def test_runtime_attestation_denies_self_hosted_runners(self) -> None:
        self.mutation_fails(
            contract.RUNTIME_WORKFLOW_PATH,
            "--deny-self-hosted-runners",
            "--format json",
            "deny-self-hosted-runners",
        )

    def test_runtime_provenance_predicate_is_required(self) -> None:
        self.mutation_fails(
            contract.RUNTIME_WORKFLOW_PATH,
            'verify_attestation provenance "https://slsa.dev/provenance/v1"',
            'verify_attestation provenance "https://example.invalid/provenance"',
            "slsa.dev/provenance/v1",
        )

    def test_runtime_sbom_predicate_is_required(self) -> None:
        self.mutation_fails(
            contract.RUNTIME_WORKFLOW_PATH,
            'verify_attestation sbom "https://cyclonedx.org/bom"',
            'verify_attestation sbom "https://example.invalid/sbom"',
            "cyclonedx.org/bom",
        )

    def test_runtime_certificate_identity_must_bind_source_ref(self) -> None:
        self.mutation_fails(
            contract.RUNTIME_WORKFLOW_PATH,
            'expected_identity="https://github.com/${GITHUB_REPOSITORY}/.github/workflows/release-azure-key-vault-verifier-image.yml@${VERIFIER_SOURCE_REF}"',
            'expected_identity="https://github.com/${GITHUB_REPOSITORY}/.github/workflows/release-azure-key-vault-verifier-image.yml@refs/heads/main"',
            "expected_identity",
        )

    def test_release_evidence_uploads_retain_ninety_days(self) -> None:
        self.mutation_fails(
            contract.RELEASE_WORKFLOW_PATH,
            '          retention-days: 90\n',
            '          retention-days: 30\n',
            'retention-days: 90',
            expected_count=4,
            replace_count=1,
        )

    def test_release_evidence_uploads_cannot_overwrite(self) -> None:
        self.mutation_fails(
            contract.RELEASE_WORKFLOW_PATH,
            '          overwrite: false\n',
            '          overwrite: true\n',
            'overwrite: false',
            expected_count=5,
            replace_count=1,
        )

    def test_release_evidence_uploads_require_files(self) -> None:
        self.mutation_fails(
            contract.RELEASE_WORKFLOW_PATH,
            '          if-no-files-found: error\n',
            '          if-no-files-found: warn\n',
            'if-no-files-found: error',
            expected_count=5,
            replace_count=1,
        )

    def test_release_evidence_uploads_exclude_hidden_files(self) -> None:
        self.mutation_fails(
            contract.RELEASE_WORKFLOW_PATH,
            '          include-hidden-files: false\n',
            '          include-hidden-files: true\n',
            'include-hidden-files: false',
            expected_count=5,
            replace_count=1,
        )

    def test_release_github_cli_binary_checksum_is_pinned(self) -> None:
        self.mutation_fails(
            contract.RELEASE_WORKFLOW_PATH,
            'binary_expected="141507c337e8b202ad398550c3b73d72f5af92e86f71665214538a81efd4c409"',
            'binary_expected="' + ("0" * 64) + '"',
            "141507c3",
        )

    def test_release_github_cli_verifier_entry_checksum_is_pinned(self) -> None:
        self.mutation_fails(
            contract.RELEASE_WORKFLOW_PATH,
            'echo "141507c337e8b202ad398550c3b73d72f5af92e86f71665214538a81efd4c409  /usr/local/bin/gh" | sha256sum --check --strict',
            'echo "' + ("0" * 64) + '  /usr/local/bin/gh" | sha256sum --check --strict',
            "141507c3",
        )

    def test_release_rejects_named_step_between_github_cli_installer_and_verifier(self) -> None:
        verifier = "      - name: Verify current and registry-published protected verifier attestations\n"
        self.mutation_fails(
            contract.RELEASE_WORKFLOW_PATH,
            verifier,
            "      - name: Replace reviewed GitHub CLI\n"
            "        run: sudo cp /tmp/gh /usr/local/bin/gh\n\n"
            + verifier,
            "immediately before",
        )

    def test_release_rejects_unnamed_step_between_github_cli_installer_and_verifier(self) -> None:
        verifier = "      - name: Verify current and registry-published protected verifier attestations\n"
        self.mutation_fails(
            contract.RELEASE_WORKFLOW_PATH,
            verifier,
            "      - run: sudo cp /tmp/gh /usr/local/bin/gh\n\n" + verifier,
            "immediately before",
        )

    def test_release_attestation_source_digest_is_required(self) -> None:        self.mutation_fails(
            contract.RELEASE_WORKFLOW_PATH,
            '--source-digest "${SOURCE_COMMIT}"',
            '--source-digest "${GITHUB_SHA}"',
            "source-digest",
            expected_count=2,
            replace_count=1,
        )

    def test_release_tag_protection_is_required(self) -> None:
        self.mutation_fails(
            contract.RELEASE_WORKFLOW_PATH,
            ' || "${GITHUB_REF_PROTECTED}" != "true"',
            "",
            "GITHUB_REF_PROTECTED",
        )

    def test_release_independent_runner_topology_is_exact(self) -> None:
        self.mutation_fails(
            contract.RELEASE_WORKFLOW_PATH,
            "  build_verification:\n",
            "  build_verification_duplicate:\n",
            "independent-runner topology",
        )

    def test_primary_build_requires_github_hosted_runner(self) -> None:
        self.mutation_fails(
            contract.RELEASE_WORKFLOW_PATH,
            '[[ "${GITHUB_JOB}" == "build_primary" ]]\n          [[ "${RUNNER_ENVIRONMENT}" == "github-hosted" ]]',
            '[[ "${GITHUB_JOB}" == "build_primary" ]]\n          [[ -n "${RUNNER_ENVIRONMENT}" ]]',
            "github-hosted",
        )

    def test_both_build_jobs_checkout_exact_source_commit(self) -> None:
        self.mutation_fails(
            contract.RELEASE_WORKFLOW_PATH,
            "ref: ${{ needs.source_contract.outputs.source_commit }}",
            "ref: main",
            "source_contract.outputs.source_commit",
            expected_count=2,
            replace_count=1,
        )

    def test_verification_build_evidence_is_downloaded_by_artifact_id(self) -> None:
        self.mutation_fails(
            contract.RELEASE_WORKFLOW_PATH,
            "artifact-ids: ${{ needs.build_verification.outputs.evidence_artifact_id }}",
            "name: unreviewed-verification-build",
            "build_verification.outputs.evidence_artifact_id",
        )

    def test_independent_build_artifact_digest_mismatch_is_fatal(self) -> None:
        self.mutation_fails(
            contract.RELEASE_WORKFLOW_PATH,
            "digest-mismatch: error",
            "digest-mismatch: warn",
            "digest-mismatch",
            expected_count=6,
            replace_count=1,
        )

    def test_compare_scan_job_cannot_receive_oidc(self) -> None:
        self.mutation_fails(
            contract.RELEASE_WORKFLOW_PATH,
            "      packages: read # Pull only the two exact verifier candidate digests.\n    env:\n",
            "      packages: read # Pull only the two exact verifier candidate digests.\n      id-token: write # forbidden privilege regression\n    env:\n",
            "forbidden fragment: id-token: write",
        )

    def test_reproducibility_evidence_binds_distinct_hosted_jobs(self) -> None:
        self.mutation_fails(
            contract.RELEASE_WORKFLOW_PATH,
            '"runnerBoundary": "distinct-github-hosted-jobs"',
            '"runnerBoundary": "same-runner"',
            "distinct-github-hosted-jobs",
            expected_count=2,
            replace_count=1,
        )

    def test_attestation_redownloads_primary_build_artifact_by_id(self) -> None:
        self.mutation_fails(
            contract.RELEASE_WORKFLOW_PATH,
            "artifact-ids: ${{ needs.compare_scan.outputs.primary_build_artifact_id }}",
            "artifact-ids: ${{ needs.compare_scan.outputs.evidence_artifact_id }}",
            "primary_build_artifact_id",
        )

    def test_attestation_redownloads_verification_build_artifact_by_id(self) -> None:
        self.mutation_fails(
            contract.RELEASE_WORKFLOW_PATH,
            "artifact-ids: ${{ needs.compare_scan.outputs.verification_build_artifact_id }}",
            "artifact-ids: ${{ needs.compare_scan.outputs.evidence_artifact_id }}",
            "verification_build_artifact_id",
        )

    def test_attestation_revalidates_original_build_artifact_hashes(self) -> None:
        self.mutation_fails(
            contract.RELEASE_WORKFLOW_PATH,
            '''cd "artifacts/attestation-upstream/${directory}"
              sha256sum --check --strict SHA256SUMS''',
            '''cd "artifacts/attestation-upstream/${directory}"
              echo "skipped original build artifact hash verification"''',
            "sha256sum --check --strict SHA256SUMS",
        )

    def test_attestation_semantically_revalidates_original_build_evidence(self) -> None:
        self.mutation_fails(
            contract.RELEASE_WORKFLOW_PATH,
            "def load_build_evidence(role, expected_job, relative_path):",
            "def load_untrusted_build_evidence(role, expected_job, relative_path):",
            "def load_build_evidence",
        )

    def test_attestation_requires_distinct_original_build_artifact_ids(self) -> None:
        self.mutation_fails(
            contract.RELEASE_WORKFLOW_PATH,
            "if len(set(artifact_ids)) != len(artifact_ids):",
            "if False:",
            r"len\(set\(artifact_ids\)\)",
        )

    def test_attestation_binds_candidate_artifact_id(self) -> None:
        self.mutation_fails(
            contract.RELEASE_WORKFLOW_PATH,
            "CANDIDATE_ARTIFACT_ID: ${{ needs.compare_scan.outputs.evidence_artifact_id }}",
            "CANDIDATE_ARTIFACT_ID: ${{ needs.compare_scan.outputs.primary_build_artifact_id }}",
            "CANDIDATE_ARTIFACT_ID",
        )

    def test_attestation_binds_candidate_artifact_digest(self) -> None:
        self.mutation_fails(
            contract.RELEASE_WORKFLOW_PATH,
            "CANDIDATE_ARTIFACT_DIGEST: ${{ needs.compare_scan.outputs.evidence_artifact_digest }}",
            "CANDIDATE_ARTIFACT_DIGEST: ${{ needs.compare_scan.outputs.primary_build_artifact_digest }}",
            "CANDIDATE_ARTIFACT_DIGEST",
        )

    def test_attestation_artifact_metadata_requires_job_token(self) -> None:
        self.mutation_fails(
            contract.RELEASE_WORKFLOW_PATH,
            "ARTIFACT_API_TOKEN: ${{ github.token }}",
            "ARTIFACT_API_TOKEN: untrusted-token",
            "ARTIFACT_API_TOKEN",
        )

    def test_attestation_artifact_metadata_requires_canonical_api_endpoint(self) -> None:
        self.mutation_fails(
            contract.RELEASE_WORKFLOW_PATH,
            'if api_url != "https://api.github.com":',
            "if False:",
            "api.github.com",
        )

    def test_attestation_artifact_metadata_disables_ambient_proxy(self) -> None:
        self.mutation_fails(
            contract.RELEASE_WORKFLOW_PATH,
            "              ProxyHandler({}),\n",
            "              ProxyHandler(),\n",
            "ProxyHandler",
        )

    def test_attestation_artifact_metadata_rejects_default_redirect_handler(self) -> None:
        self.mutation_fails(
            contract.RELEASE_WORKFLOW_PATH,
            "              NoRedirectHandler(),\n",
            "              HTTPRedirectHandler(),\n",
            "NoRedirectHandler",
        )

    def test_attestation_artifact_metadata_binds_final_response_url(self) -> None:
        self.mutation_fails(
            contract.RELEASE_WORKFLOW_PATH,
            "if response.geturl() != endpoint:",
            "if False:",
            r"response\.geturl",
        )

    def test_attestation_artifact_metadata_rejects_tls_environment_overrides(self) -> None:
        self.mutation_fails(
            contract.RELEASE_WORKFLOW_PATH,
            "if any(name and os.environ.get(name) for name in trust_environment_names):",
            "if False:",
            "trust_environment_names",
        )

    def test_attestation_artifact_metadata_requires_tls_1_2_minimum(self) -> None:
        self.mutation_fails(
            contract.RELEASE_WORKFLOW_PATH,
            "tls_context.minimum_version = ssl.TLSVersion.TLSv1_2",
            "tls_context.minimum_version = ssl.TLSVersion.TLSv1_1",
            "TLSv1_2",
        )

    def test_attestation_artifact_metadata_requires_verified_https_handler(self) -> None:
        self.mutation_fails(
            contract.RELEASE_WORKFLOW_PATH,
            "              HTTPSHandler(context=tls_context),\n",
            "",
            "HTTPSHandler",
        )

    def test_attestation_artifact_metadata_requires_hostname_verification(self) -> None:
        self.mutation_fails(
            contract.RELEASE_WORKFLOW_PATH,
            "              or not tls_context.check_hostname\n",
            "",
            "check_hostname",
        )

    def test_attestation_artifact_metadata_requires_explicit_get(self) -> None:
        self.mutation_fails(
            contract.RELEASE_WORKFLOW_PATH,
            '                  method="GET",\n',
            '                  method="POST",\n',
            'method="GET"',
        )

    def test_attestation_artifact_metadata_requires_exact_request_shape_check(self) -> None:
        self.mutation_fails(
            contract.RELEASE_WORKFLOW_PATH,
            '                  or observed_request_headers != expected_request_headers\n',
            '',
            'observed_request_headers',
        )

    def test_attestation_artifact_metadata_requires_fixed_user_agent(self) -> None:
        self.mutation_fails(
            contract.RELEASE_WORKFLOW_PATH,
            '                      "User-Agent": "coding-agent-azure-verifier-release",\n',
            '                      "User-Agent": "unreviewed",\n',
            'User-Agent',
        )

    def test_attestation_artifact_metadata_requires_json_media_type(self) -> None:
        self.mutation_fails(
            contract.RELEASE_WORKFLOW_PATH,
            '                          or response.headers.get_content_type() not in {"application/json", "application/vnd.github+json"}\n',
            '',
            'get_content_type',
        )

    def test_attestation_artifact_metadata_rejects_content_encoding_drift(self) -> None:
        self.mutation_fails(
            contract.RELEASE_WORKFLOW_PATH,
            '                      content_encoding_values = response.headers.get_all("Content-Encoding") or []\n',
            '                      content_encoding_values = []\n',
            'Content-Encoding',
        )

    def test_attestation_artifact_metadata_rejects_ambiguous_framing(self) -> None:
        self.mutation_fails(
            contract.RELEASE_WORKFLOW_PATH,
            '                          or (content_length_values and transfer_encoding_values)\n',
            '',
            'content_length_values and transfer_encoding_values',
        )

    def test_attestation_artifact_metadata_requires_canonical_content_length(self) -> None:
        self.mutation_fails(
            contract.RELEASE_WORKFLOW_PATH,
            '                          if re.fullmatch(r"(?:0|[1-9][0-9]*)", declared_length_text) is None:\n',
            '                          if False:\n',
            'declared_length_text',
        )

    def test_attestation_artifact_metadata_binds_declared_response_length(self) -> None:
        self.mutation_fails(
            contract.RELEASE_WORKFLOW_PATH,
            '              if declared_length is not None and len(body) != declared_length:\n',
            '              if False:\n',
            'declared_length',
        )
    def test_attestation_artifact_metadata_binds_server_digest(self) -> None:
        self.mutation_fails(
            contract.RELEASE_WORKFLOW_PATH,
            'metadata.get("digest") != expected_digest',
            "False",
            r"metadata\.get\(\"digest\"\)",
        )

    def test_attestation_artifact_metadata_binds_exact_name(self) -> None:
        self.mutation_fails(
            contract.RELEASE_WORKFLOW_PATH,
            'metadata.get("name") != expected_name',
            "False",
            r"metadata\.get\(\"name\"\)",
        )

    def test_attestation_artifact_metadata_binds_service_url(self) -> None:
        self.mutation_fails(
            contract.RELEASE_WORKFLOW_PATH,
            'metadata.get("url") != endpoint',
            "False",
            r"metadata\.get\(\"url\"\)",
        )

    def test_attestation_artifact_metadata_rejects_expired_artifacts(self) -> None:
        self.mutation_fails(
            contract.RELEASE_WORKFLOW_PATH,
            'metadata.get("expired") is not False',
            "False",
            "expired",
        )

    def test_attestation_artifact_metadata_binds_workflow_run(self) -> None:
        self.mutation_fails(
            contract.RELEASE_WORKFLOW_PATH,
            'workflow_run["id"] != int(run_id)',
            "False",
            r"workflow_run\[\"id\"\]",
        )

    def test_attestation_artifact_metadata_binds_source_commit(self) -> None:
        self.mutation_fails(
            contract.RELEASE_WORKFLOW_PATH,
            'workflow_run.get("head_sha") != os.environ["SOURCE_COMMIT"]',
            "False",
            "head_sha",
        )

    def test_attestation_artifact_metadata_binds_repository_identity(self) -> None:
        self.mutation_fails(
            contract.RELEASE_WORKFLOW_PATH,
            'workflow_run["repository_id"] != int(repository_id)',
            "False",
            "repository_id",
        )

    def test_attestation_artifact_metadata_requires_exact_candidate_name(self) -> None:
        self.mutation_fails(
            contract.RELEASE_WORKFLOW_PATH,
            "f\"azure-verifier-release-candidate-{os.environ['GITHUB_SHA']}-{run_id}-{run_attempt}\"",
            "f\"unreviewed-release-candidate-{os.environ['GITHUB_SHA']}-{run_id}-{run_attempt}\"",
            "azure-verifier-release-candidate-",
        )

    def test_attestation_writes_artifact_metadata_evidence(self) -> None:
        self.mutation_fails(
            contract.RELEASE_WORKFLOW_PATH,
            'metadata_output = Path("artifact-metadata.json")',
            'metadata_output = Path("unreviewed-metadata.json")',
            "artifact-metadata.json",
        )

    def test_artifact_metadata_revalidation_precedes_attestation(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            self.copy_contract(root)
            contract.validate(root)
            path = root / contract.RELEASE_WORKFLOW_PATH
            text = path.read_text(encoding="utf-8")
            metadata = 'metadata_output = Path("artifact-metadata.json")'
            attestation = "      - name: Attest exact protected verifier build provenance\n"
            self.assertEqual(text.count(metadata), 1)
            self.assertEqual(text.count(attestation), 1)
            text = text.replace(
                metadata,
                'metadata_output = Path("delayed-artifact-metadata.json")',
                1,
            )
            text = text.replace(
                attestation,
                attestation + f"        # delayed check: {metadata}\n",
                1,
            )
            path.write_text(text, encoding="utf-8", newline="\n")
            with self.assertRaisesRegex(contract.ContractError, "artifact-metadata.json.*before"):
                contract.validate(root)

    def test_attestation_compares_candidate_build_copies_to_original_artifacts(self) -> None:
        self.mutation_fails(
            contract.RELEASE_WORKFLOW_PATH,
            "if candidate_primary_raw != primary_raw or candidate_verification_raw != verification_raw:",
            "if False:",
            "candidate_primary_raw",
        )

    def test_attestation_revalidates_reproducibility_evidence(self) -> None:
        self.mutation_fails(
            contract.RELEASE_WORKFLOW_PATH,
            "if reproducibility != expected_reproducibility:",
            "if False:",
            "reproducibility != expected_reproducibility",
        )

    def test_attestation_reproducibility_requires_equal_digests(self) -> None:
        self.mutation_fails(
            contract.RELEASE_WORKFLOW_PATH,
            '"digestsEqual": True,',
            '"digestsEqual": False,',
            '"digestsEqual": True',
        )

    def test_attestation_binds_primary_build_artifact_id(self) -> None:
        self.mutation_fails(
            contract.RELEASE_WORKFLOW_PATH,
            "PRIMARY_BUILD_ARTIFACT_ID: ${{ needs.compare_scan.outputs.primary_build_artifact_id }}",
            "PRIMARY_BUILD_ARTIFACT_ID: ${{ needs.compare_scan.outputs.evidence_artifact_id }}",
            "PRIMARY_BUILD_ARTIFACT_ID",
        )

    def test_attestation_binds_primary_build_artifact_digest(self) -> None:
        self.mutation_fails(
            contract.RELEASE_WORKFLOW_PATH,
            "PRIMARY_BUILD_ARTIFACT_DIGEST: ${{ needs.compare_scan.outputs.primary_build_artifact_digest }}",
            "PRIMARY_BUILD_ARTIFACT_DIGEST: ${{ needs.compare_scan.outputs.evidence_artifact_digest }}",
            "PRIMARY_BUILD_ARTIFACT_DIGEST",
        )

    def test_attestation_binds_verification_build_artifact_id(self) -> None:
        self.mutation_fails(
            contract.RELEASE_WORKFLOW_PATH,
            "VERIFICATION_BUILD_ARTIFACT_ID: ${{ needs.compare_scan.outputs.verification_build_artifact_id }}",
            "VERIFICATION_BUILD_ARTIFACT_ID: ${{ needs.compare_scan.outputs.evidence_artifact_id }}",
            "VERIFICATION_BUILD_ARTIFACT_ID",
        )

    def test_attestation_binds_verification_build_artifact_digest(self) -> None:
        self.mutation_fails(
            contract.RELEASE_WORKFLOW_PATH,
            "VERIFICATION_BUILD_ARTIFACT_DIGEST: ${{ needs.compare_scan.outputs.verification_build_artifact_digest }}",
            "VERIFICATION_BUILD_ARTIFACT_DIGEST: ${{ needs.compare_scan.outputs.evidence_artifact_digest }}",
            "VERIFICATION_BUILD_ARTIFACT_DIGEST",
        )

    def test_attestation_must_consume_compare_scan_output(self) -> None:
        self.mutation_fails(
            contract.RELEASE_WORKFLOW_PATH,
            "    needs: compare_scan\n",
            "    needs: build_primary\n",
            "needs: compare_scan",
        )

    def test_release_build_job_cannot_receive_oidc(self) -> None:
        self.mutation_fails(
            contract.RELEASE_WORKFLOW_PATH,
            "      packages: write # Push only the untagged primary verifier candidate.\n    env:\n",
            "      packages: write # Push only the untagged primary verifier candidate.\n      id-token: write # forbidden privilege regression\n    env:\n",
            "forbidden fragment: id-token: write",
            expected_count=1,
            replace_count=1,
        )

    def test_release_independent_build_job_cannot_receive_oidc(self) -> None:
        self.mutation_fails(
            contract.RELEASE_WORKFLOW_PATH,
            "      packages: write # Push only the untagged independent verifier candidate.\n    env:\n",
            "      packages: write # Push only the untagged independent verifier candidate.\n      id-token: write # forbidden privilege regression\n    env:\n",
            "forbidden fragment: id-token: write",
        )

    def test_release_requires_independent_digest_comparison(self) -> None:
        self.mutation_fails(
            contract.RELEASE_WORKFLOW_PATH,
            'if [[ "${VERIFICATION_DIGEST}" != "${PRIMARY_DIGEST}" ]]; then',
            'if [[ "${VERIFICATION_DIGEST}" == "" ]]; then',
            "VERIFICATION_DIGEST",
        )

    def test_attestation_job_cannot_checkout_source(self) -> None:
        self.mutation_fails(
            contract.RELEASE_WORKFLOW_PATH,
            "    steps:\n      - name: Download compared protected verifier candidate evidence by immutable artifact ID",
            f"    steps:\n      - uses: {contract.CHECKOUT_ACTION}\n      - name: Download compared protected verifier candidate evidence by immutable artifact ID",
            "forbidden fragment: actions/checkout@",
        )

    def test_attestation_job_requires_protected_environment(self) -> None:
        self.mutation_fails(
            contract.RELEASE_WORKFLOW_PATH,
            "environment: production-azure-verifier-image-release",
            "environment: development",
            "production-azure-verifier-image-release",
        )

    def test_release_signature_is_required(self) -> None:
        self.mutation_fails(
            contract.RELEASE_WORKFLOW_PATH,
            "cosign sign --yes",
            "echo skipped-sign",
            "cosign sign --yes",
        )

    def test_release_inventory_blob_signature_is_required(self) -> None:
        self.mutation_fails(
            contract.RELEASE_WORKFLOW_PATH,
            "cosign sign-blob --yes",
            "echo skipped-inventory-signature",
            "cosign sign-blob --yes",
        )

    def test_release_inventory_blob_verification_is_required(self) -> None:
        self.mutation_fails(
            contract.RELEASE_WORKFLOW_PATH,
            "cosign verify-blob",
            "echo skipped-inventory-verification",
            "cosign verify-blob",
        )

    def test_release_inventory_digest_is_rechecked_after_signing(self) -> None:
        self.mutation_fails(
            contract.RELEASE_WORKFLOW_PATH,
            "sha256sum --check --strict release-inventory.json.sha256",
            "echo skipped-inventory-digest-check",
            "release-inventory.json.sha256",
            expected_count=2,
            replace_count=1,
        )

    def test_release_inventory_signature_identity_is_exact(self) -> None:
        self.mutation_fails(
            contract.RELEASE_WORKFLOW_PATH,
            'identity="https://github.com/${GITHUB_REPOSITORY}/.github/workflows/release-azure-key-vault-verifier-image.yml@${GITHUB_REF}"',
            'identity="https://github.com/unreviewed/repository/.github/workflows/release.yml@refs/heads/main"',
            "identity=",
            expected_count=2,
            replace_count=1,
        )

    def test_release_inventory_signature_issuer_is_exact(self) -> None:
        self.mutation_fails(
            contract.RELEASE_WORKFLOW_PATH,
            'issuer="https://token.actions.githubusercontent.com"',
            'issuer="https://issuer.example.invalid"',
            "token.actions.githubusercontent.com",
            expected_count=2,
            replace_count=1,
        )

    def test_release_inventory_signature_precedes_artifact_upload(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            self.copy_contract(root)
            contract.validate(root)
            path = root / contract.RELEASE_WORKFLOW_PATH
            text = path.read_text(encoding="utf-8")
            signing = "      - name: Sign and verify immutable protected verifier release inventory\n"
            upload = "      - name: Upload attested protected verifier inventory and release evidence\n"
            self.assertEqual(text.count(signing), 1)
            self.assertEqual(text.count(upload), 1)
            text = text.replace(
                signing,
                "      - name: Delayed protected verifier release inventory signature\n",
                1,
            )
            text = text.replace(
                upload,
                upload + "        # Sign and verify immutable protected verifier release inventory\n",
                1,
            )
            path.write_text(text, encoding="utf-8", newline="\n")
            with self.assertRaisesRegex(contract.ContractError, "release inventory.*before.*Upload"):
                contract.validate(root)

    def test_production_ci_must_enforce_contract(self) -> None:
        self.mutation_fails(
            contract.PRODUCTION_CI_PATH,
            "      - name: Validate protected Azure release verifier runtime contract\n        run: python3 tools/ci/validate_azure_key_vault_verifier_runtime_contract.py .\n\n",
            "",
            "production CI",
        )


if __name__ == "__main__":
    unittest.main()

