from __future__ import annotations

import copy
import hashlib
import importlib.util
import json
import os
import shutil
import subprocess
import tempfile
import types
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[3]
PATH = ROOT / "tools/ci/validate_restricted_workspace_materialization_live_attestation.py"
SPEC = importlib.util.spec_from_file_location("materialization_live_attestation", PATH)
assert SPEC and SPEC.loader
contract = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(contract)

SOURCE = "a" * 40
EXPECT = contract.ProvenanceExpectations(
    "example/coding-agent",
    "example/coding-agent/.github/workflows/attest-restricted-workspace-materialization-live-evidence.yml",
    SOURCE,
    "refs/heads/main",
    SOURCE,
    "https://github.com/example/coding-agent/attestations/restricted-workspace-materialization-live-evidence/v1",
)
EVIDENCE = b'{"result":"passed"}\n'
BUNDLE = b'{"mediaType":"application/vnd.dev.sigstore.bundle.v0.3+json"}\n'


def verification_output(expected: contract.ProvenanceExpectations = EXPECT, evidence: bytes = EVIDENCE) -> list[dict]:
    signer_uri = f"https://github.com/{expected.signer_workflow}@{expected.source_ref}"
    return [
        {
            "verificationResult": {
                "statement": {
                    "_type": "https://in-toto.io/Statement/v1",
                    "subject": [
                        {
                            "name": contract.EVIDENCE_NAME,
                            "digest": {"sha256": hashlib.sha256(evidence).hexdigest()},
                        }
                    ],
                    "predicateType": expected.predicate_type,
                    "predicate": {"untrusted": True},
                },
                "signature": {
                    "certificate": {
                        "issuer": contract.OIDC_ISSUER,
                        "subjectAlternativeName": signer_uri,
                        "githubWorkflowRepository": expected.repository,
                        "githubWorkflowRef": expected.source_ref,
                        "githubWorkflowSHA": expected.signer_digest,
                        "buildSignerURI": signer_uri,
                        "buildSignerDigest": expected.signer_digest,
                        "runnerEnvironment": "github-hosted",
                        "sourceRepositoryURI": f"https://github.com/{expected.repository}",
                        "sourceRepositoryDigest": expected.source_digest,
                        "sourceRepositoryRef": expected.source_ref,
                    }
                },
                "verifiedTimestamps": [{"timestamp": "2026-09-04T10:00:00Z"}],
            }
        }
    ]


class FakeRunner:
    def __init__(self, output: list[dict] | None = None):
        self.output = verification_output() if output is None else output
        self.calls: list[tuple[list[str], dict]] = []
        self.returncode = 0
        self.stderr = b""
        self.timeout_on_verify = False

    def __call__(self, command, **kwargs):
        self.calls.append((list(command), kwargs))
        if command[1:] == ["version"]:
            return types.SimpleNamespace(
                returncode=0,
                stdout=f"gh version {contract.GH_VERSION} (2026-08-01)\n".encode("ascii"),
                stderr=b"",
            )
        if self.timeout_on_verify:
            raise subprocess.TimeoutExpired(command, kwargs["timeout"])
        return types.SimpleNamespace(
            returncode=self.returncode,
            stdout=(json.dumps(self.output, separators=(",", ":")) + "\n").encode("utf-8"),
            stderr=self.stderr,
        )


class MaterializationLiveAttestationTests(unittest.TestCase):
    def test_repository_contract_passes(self):
        contract.validate_repository(ROOT)

    def test_policy_and_signer_workflow_pass(self):
        contract.validate_policy(ROOT)

    def mutate_repository_file(self, relative: str, mutate, expected: str):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            for source in (
                contract.POLICY_PATH,
                contract.LIVE_POLICY_PATH,
                contract.SIGNER_WORKFLOW_PATH,
                ".github/workflows/production-ci.yml",
                ".github/workflows/release-image.yml",
                "README.md",
                "deploy/observability/README.md",
                "docs/production-deployment.md",
                "docs/operations-runbook.md",
                "docs/production-agent-reference-review.md",
                "docs/github-agent-comparison.md",
            ):
                target = root / source
                target.parent.mkdir(parents=True, exist_ok=True)
                shutil.copyfile(ROOT / source, target)
            path = root / relative
            mutate(path)
            with self.assertRaisesRegex(ValueError, expected):
                contract.validate_policy(root)

    def test_rejects_policy_extension(self):
        def mutate(path: Path):
            value = json.loads(path.read_text(encoding="utf-8"))
            value["unreviewed"] = True
            path.write_text(json.dumps(value) + "\n", encoding="utf-8")

        self.mutate_repository_file(contract.POLICY_PATH, mutate, "policy keys")

    def test_rejects_verifier_hash_drift(self):
        def mutate(path: Path):
            value = json.loads(path.read_text(encoding="utf-8"))
            value["verifier"]["linuxAmd64Sha256"] = "0" * 64
            path.write_text(json.dumps(value) + "\n", encoding="utf-8")

        self.mutate_repository_file(contract.POLICY_PATH, mutate, "GitHub CLI SHA-256")

    def test_rejects_signer_workflow_drift(self):
        def mutate(path: Path):
            value = path.read_text(encoding="utf-8").replace("ubuntu-24.04", "ubuntu-22.04", 1)
            path.write_text(value, encoding="utf-8", newline="\n")

        self.mutate_repository_file(contract.SIGNER_WORKFLOW_PATH, mutate, "workflow SHA-256")

    def test_rejects_signer_workflow_security_boundary_drift_with_reviewed_hash(self):
        mutations = [
            (
                lambda value: value.replace(
                    "  cancel-in-progress: false\n", "  cancel-in-progress: true\n", 1
                ),
                "cancel-in-progress: false",
            ),
            (
                lambda value: value.replace(
                    "      actions: read # Required only to download the immutable source artifact.\n",
                    "      actions: read\n",
                    1,
                ),
                "actions: read # Required only",
            ),
            (
                lambda value: value.replace(
                    '          test "${GITHUB_SHA}" = "${EXPECTED_SOURCE_COMMIT}"\n',
                    '          test "${GITHUB_SHA}" = "${{ inputs.expected_source_commit }}"\n',
                    1,
                ),
                "EXPECTED_SOURCE_COMMIT",
            ),
        ]
        for mutate, expected in mutations:
            with self.subTest(expected=expected):
                with tempfile.TemporaryDirectory() as temporary:
                    root = Path(temporary)
                    for source in (
                        contract.POLICY_PATH,
                        contract.LIVE_POLICY_PATH,
                        contract.SIGNER_WORKFLOW_PATH,
                    ):
                        target = root / source
                        target.parent.mkdir(parents=True, exist_ok=True)
                        shutil.copyfile(ROOT / source, target)
                    workflow = root / contract.SIGNER_WORKFLOW_PATH
                    original = workflow.read_text(encoding="utf-8")
                    changed = mutate(original)
                    self.assertNotEqual(original, changed)
                    workflow.write_text(changed, encoding="utf-8", newline="\n")
                    policy_path = root / contract.POLICY_PATH
                    policy = json.loads(policy_path.read_text(encoding="utf-8"))
                    policy["signer"]["workflowSha256"] = hashlib.sha256(workflow.read_bytes()).hexdigest()
                    policy_path.write_text(json.dumps(policy) + "\n", encoding="utf-8", newline="\n")
                    with self.assertRaisesRegex(ValueError, expected):
                        contract.validate_policy(root)

    def test_rejects_signer_workflow_bash_startup_hardening_drift_with_reviewed_hash(self):
        mutations = [
            (
                lambda value: value.replace(
                    contract.HARDENED_BASH_JOB_BOUNDARY, "    steps:\n", 1
                ),
                "Bash startup hardening",
            ),
            (
                lambda value: value.replace(
                    contract.HARDENED_BASH_SHELL, "/usr/bin/bash -e {0}", 1
                ),
                "Bash startup hardening",
            ),
            (
                lambda value: value.replace('      BASH_ENV: ""\n', "", 1),
                "Bash startup hardening",
            ),
            (
                lambda value: value.replace(
                    '      BASH_ENV: ""\n', "      BASH_ENV: /tmp/ambient-bash-env\n", 1
                ),
                "Bash startup hardening",
            ),
            (
                lambda value: value.replace('      ENV: ""\n', "", 1),
                "Bash startup hardening",
            ),
            (
                lambda value: value.replace(
                    '      ENV: ""\n', "      ENV: /tmp/ambient-sh-env\n", 1
                ),
                "Bash startup hardening",
            ),
            (
                lambda value: value.replace(
                    "        run: |\n", "        shell: bash\n        run: |\n", 1
                ),
                "exactly one shell declaration",
            ),
            (
                lambda value: value.replace(
                    "    defaults:\n      run:\n",
                    "    defaults:\n      fail-fast: false\n      run:\n",
                    1,
                ),
                "Bash startup hardening",
            ),
        ]
        for mutate, expected in mutations:
            with self.subTest(expected=expected):
                with tempfile.TemporaryDirectory() as temporary:
                    root = Path(temporary)
                    for source in (
                        contract.POLICY_PATH,
                        contract.LIVE_POLICY_PATH,
                        contract.SIGNER_WORKFLOW_PATH,
                    ):
                        target = root / source
                        target.parent.mkdir(parents=True, exist_ok=True)
                        shutil.copyfile(ROOT / source, target)
                    workflow = root / contract.SIGNER_WORKFLOW_PATH
                    original = workflow.read_text(encoding="utf-8")
                    changed = mutate(original)
                    self.assertNotEqual(original, changed)
                    workflow.write_text(changed, encoding="utf-8", newline="\n")
                    policy_path = root / contract.POLICY_PATH
                    policy = json.loads(policy_path.read_text(encoding="utf-8"))
                    policy["signer"]["workflowSha256"] = hashlib.sha256(workflow.read_bytes()).hexdigest()
                    policy_path.write_text(json.dumps(policy) + "\n", encoding="utf-8", newline="\n")
                    with self.assertRaisesRegex(ValueError, expected):
                        contract.validate_policy(root)

    def test_expectation_contract(self):
        contract.validate_expectations(EXPECT)
        invalid = [
            (EXPECT._replace(repository="https://github.com/example/coding-agent"), "repository"),
            (EXPECT._replace(signer_workflow="example/coding-agent/.github/workflows/other.yml"), "signer workflow"),
            (EXPECT._replace(signer_digest="b" * 40), "signer/source"),
            (EXPECT._replace(source_ref="main"), "source ref"),
            (EXPECT._replace(predicate_type="https://example.invalid/predicate"), "predicate type"),
        ]
        for value, message in invalid:
            with self.subTest(message=message), self.assertRaisesRegex(ValueError, message):
                contract.validate_expectations(value)

    def test_valid_verification_output_passes_and_predicate_is_not_trusted(self):
        output = verification_output()
        output[0]["verificationResult"]["statement"]["predicate"] = {
            "protectedExternalRunner": False,
            "signatureVerified": False,
        }
        contract.validate_verification_output(
            (json.dumps(output) + "\n").encode("utf-8"), EXPECT, hashlib.sha256(EVIDENCE).hexdigest()
        )

    def mutate_output(self, mutate, expected: str):
        output = verification_output()
        mutate(output)
        with self.assertRaisesRegex(ValueError, expected):
            contract.validate_verification_output(
                (json.dumps(output) + "\n").encode("utf-8"), EXPECT, hashlib.sha256(EVIDENCE).hexdigest()
            )

    def test_rejects_ambiguous_or_missing_results(self):
        for output in ([], verification_output() * 2):
            with self.subTest(count=len(output)), self.assertRaisesRegex(ValueError, "exactly one"):
                contract.validate_verification_output(
                    json.dumps(output).encode("utf-8"), EXPECT, hashlib.sha256(EVIDENCE).hexdigest()
                )

    def test_rejects_malformed_or_duplicate_json(self):
        with self.assertRaisesRegex(ValueError, "strict JSON"):
            contract.validate_verification_output(b"{", EXPECT, hashlib.sha256(EVIDENCE).hexdigest())
        duplicate = b'[{"verificationResult":{},"verificationResult":{}}]'
        with self.assertRaisesRegex(ValueError, "duplicate key"):
            contract.validate_verification_output(duplicate, EXPECT, hashlib.sha256(EVIDENCE).hexdigest())

    def test_rejects_subject_digest_or_name_drift(self):
        self.mutate_output(
            lambda value: value[0]["verificationResult"]["statement"]["subject"][0]["digest"].update(sha256="0" * 64),
            "subject SHA-256",
        )
        self.mutate_output(
            lambda value: value[0]["verificationResult"]["statement"]["subject"][0].update(name="other.json"),
            "subject name",
        )

    def test_rejects_predicate_identity_and_source_drift(self):
        cases = [
            (lambda value: value[0]["verificationResult"]["statement"].update(predicateType="https://example.invalid"), "predicate type"),
            (lambda value: value[0]["verificationResult"]["signature"]["certificate"].update(githubWorkflowRepository="attacker/repo"), "githubWorkflowRepository"),
            (lambda value: value[0]["verificationResult"]["signature"]["certificate"].update(githubWorkflowSHA="b" * 40), "githubWorkflowSHA"),
            (lambda value: value[0]["verificationResult"]["signature"]["certificate"].update(sourceRepositoryDigest="b" * 40), "sourceRepositoryDigest"),
            (lambda value: value[0]["verificationResult"]["signature"]["certificate"].update(sourceRepositoryRef="refs/heads/other"), "sourceRepositoryRef"),
        ]
        for mutate, message in cases:
            with self.subTest(message=message):
                self.mutate_output(mutate, message)

    def test_rejects_wrong_oidc_issuer_or_self_hosted_runner(self):
        self.mutate_output(
            lambda value: value[0]["verificationResult"]["signature"]["certificate"].update(issuer="https://issuer.invalid"),
            "issuer",
        )
        self.mutate_output(
            lambda value: value[0]["verificationResult"]["signature"]["certificate"].update(runnerEnvironment="self-hosted"),
            "runnerEnvironment",
        )

    def test_rejects_missing_or_invalid_verified_timestamp(self):
        self.mutate_output(lambda value: value[0]["verificationResult"].update(verifiedTimestamps=[]), "timestamp")
        self.mutate_output(
            lambda value: value[0]["verificationResult"].update(verifiedTimestamps=[{"timestamp": "2026-09-04T10:00:00"}]),
            "UTC timestamp",
        )

    def with_fake_gh(self):
        temporary = tempfile.TemporaryDirectory()
        path = Path(temporary.name) / "gh"
        path.write_bytes(b"reviewed fake gh binary for unit tests\n")
        return temporary, path, hashlib.sha256(path.read_bytes()).hexdigest()

    def test_invokes_exact_pinned_verifier_command_without_shell(self):
        temporary, path, digest = self.with_fake_gh()
        with temporary:
            runner = FakeRunner()
            contract.verify_attestation(
                EVIDENCE, BUNDLE, EXPECT,
                gh_path=path,
                expected_gh_sha256=digest,
                runner=runner,
                enforce_production_identity=False,
            )
            self.assertEqual(2, len(runner.calls))
            command, kwargs = runner.calls[1]
            self.assertEqual(
                command[1:],
                [
                    "attestation", "verify", contract.EVIDENCE_NAME,
                    "--repo", EXPECT.repository,
                    "--bundle", contract.BUNDLE_NAME,
                    "--signer-workflow", EXPECT.signer_workflow,
                    "--signer-digest", EXPECT.signer_digest,
                    "--predicate-type", EXPECT.predicate_type,
                    "--source-ref", EXPECT.source_ref,
                    "--source-digest", EXPECT.source_digest,
                    "--cert-oidc-issuer", contract.OIDC_ISSUER,
                    "--deny-self-hosted-runners",
                    "--format", "json",
                ],
            )
            self.assertFalse(kwargs["shell"])
            self.assertEqual(30, kwargs["timeout"])
            self.assertNotIn("GH_TOKEN", kwargs["env"])
            self.assertNotIn("GH_HOST", kwargs["env"])

    def test_rejects_verifier_hash_drift_and_symlink(self):
        temporary, path, digest = self.with_fake_gh()
        with temporary:
            with self.assertRaisesRegex(ValueError, "binary SHA-256"):
                contract.verify_attestation(
                    EVIDENCE, BUNDLE, EXPECT,
                    gh_path=path,
                    expected_gh_sha256="0" * 64,
                    runner=FakeRunner(),
                    enforce_production_identity=False,
                )
            if hasattr(os, "symlink"):
                link = path.with_name("gh-link")
                try:
                    link.symlink_to(path)
                except OSError:
                    return
                with self.assertRaisesRegex(ValueError, "non-symlink"):
                    contract.verify_attestation(
                        EVIDENCE, BUNDLE, EXPECT,
                        gh_path=link,
                        expected_gh_sha256=digest,
                        runner=FakeRunner(),
                        enforce_production_identity=False,
                    )

    def test_rejects_hardlinked_verifier(self):
        temporary, path, digest = self.with_fake_gh()
        with temporary:
            link = path.with_name("gh-hardlink")
            try:
                os.link(path, link)
            except OSError:
                self.skipTest("hard links are unavailable")
            with self.assertRaisesRegex(ValueError, "hard link"):
                contract.verify_attestation(
                    EVIDENCE, BUNDLE, EXPECT,
                    gh_path=path,
                    expected_gh_sha256=digest,
                    runner=FakeRunner(),
                    enforce_production_identity=False,
                )

    def test_rejects_command_failure_warning_timeout_and_wrong_version(self):
        temporary, path, digest = self.with_fake_gh()
        with temporary:
            runner = FakeRunner()
            runner.returncode = 1
            with self.assertRaisesRegex(ValueError, "exit code 1"):
                contract.verify_attestation(EVIDENCE, BUNDLE, EXPECT, gh_path=path, expected_gh_sha256=digest, runner=runner, enforce_production_identity=False)
            runner = FakeRunner()
            runner.stderr = b"warning\n"
            with self.assertRaisesRegex(ValueError, "unexpected stderr"):
                contract.verify_attestation(EVIDENCE, BUNDLE, EXPECT, gh_path=path, expected_gh_sha256=digest, runner=runner, enforce_production_identity=False)
            runner = FakeRunner()
            runner.timeout_on_verify = True
            with self.assertRaisesRegex(ValueError, "timed out"):
                contract.verify_attestation(EVIDENCE, BUNDLE, EXPECT, gh_path=path, expected_gh_sha256=digest, runner=runner, enforce_production_identity=False)

    def test_rejects_identical_evidence_and_bundle(self):
        temporary, path, digest = self.with_fake_gh()
        with temporary, self.assertRaisesRegex(ValueError, "distinct"):
            contract.verify_attestation(EVIDENCE, EVIDENCE, EXPECT, gh_path=path, expected_gh_sha256=digest, runner=FakeRunner(), enforce_production_identity=False)


if __name__ == "__main__":
    unittest.main()
