from __future__ import annotations

import dataclasses
import hashlib
import shutil
import tempfile
import unittest
from pathlib import Path

from tools.ci import validate_github_artifact_cleanup_contract as contract

REPOSITORY_ROOT = Path(__file__).resolve().parents[3]
PRODUCTION_WORKFLOW = Path(".github/workflows/production-ci.yml")
EVENT_JOB = "cleanup-event-archive-restore-staging"
LLM_JOB = "cleanup-llm-token-reservation-recovery-staging"


class GitHubArtifactCleanupContractTests(unittest.TestCase):
    def fixture(self) -> tuple[tempfile.TemporaryDirectory[str], Path]:
        temporary = tempfile.TemporaryDirectory()
        root = Path(temporary.name)
        shutil.copytree(REPOSITORY_ROOT / ".github", root / ".github")
        return temporary, root

    @staticmethod
    def rewrite(root: Path, old: str, new: str, count: int = 1) -> None:
        path = root / PRODUCTION_WORKFLOW
        text = path.read_text(encoding="utf-8")
        if text.count(old) < count:
            raise AssertionError(f"mutation anchor missing: {old!r}")
        path.write_text(text.replace(old, new, count), encoding="utf-8", newline="\n")

    @staticmethod
    def reviewed_hashes_for(root: Path, *job_names: str) -> tuple[contract.CleanupSpec, ...]:
        workflow = (root / PRODUCTION_WORKFLOW).read_text(encoding="utf-8")
        updated = []
        selected = set(job_names)
        for spec in contract.SPECS:
            if spec.job in selected:
                block = contract._extract_job(workflow, spec.job)
                updated.append(dataclasses.replace(spec, job_sha256=hashlib.sha256(block.encode()).hexdigest()))
            else:
                updated.append(spec)
        return tuple(updated)

    def assert_rejected(
        self,
        old: str,
        new: str,
        expected: str,
        *,
        job: str | None = None,
        count: int = 1,
    ) -> None:
        temporary, root = self.fixture()
        self.addCleanup(temporary.cleanup)
        self.rewrite(root, old, new, count)
        original_specs = contract.SPECS
        if job is not None:
            contract.SPECS = self.reviewed_hashes_for(root, job)
        try:
            with self.assertRaisesRegex(contract.ArtifactCleanupContractError, expected):
                contract.validate(root)
        finally:
            contract.SPECS = original_specs

    def test_repository_contract_passes_and_covers_both_destructive_jobs(self) -> None:
        self.assertEqual((7, 2), contract.validate(REPOSITORY_ROOT))

    def test_rejects_unreviewed_full_job_drift(self) -> None:
        self.assert_rejected("          EXPECTED_ARTIFACT_PREFIX: event-archive-restore-staging\n        run: |\n", "          EXPECTED_ARTIFACT_PREFIX: event-archive-restore-staging\n\n        run: |\n", "reviewed full-job SHA-256 drifted")

    def test_rejects_missing_digest_output_guard(self) -> None:
        self.assert_rejected(
            "      needs.test-build-scan.outputs.event_archive_restore_staging_artifact_digest != ''\n",
            "      true\n",
            "expected exactly one reviewed fragment",
            job=EVENT_JOB,
        )

    def test_rejects_noncanonical_artifact_id_range(self) -> None:
        self.assert_rejected(
            're.fullmatch(r"[1-9][0-9]{0,19}", artifact_id)',
            're.fullmatch(r"[1-9][0-9]*", artifact_id)',
            "expected exactly one reviewed fragment",
            job=EVENT_JOB,
        )

    def test_rejects_missing_artifact_digest_validation(self) -> None:
        self.assert_rejected(
            '          if re.fullmatch(r"[0-9a-f]{64}", artifact_digest) is None:\n',
            '          if not artifact_digest:\n',
            "expected exactly one reviewed fragment",
            job=EVENT_JOB,
        )

    def test_rejects_wrong_upstream_artifact_id_binding(self) -> None:
        self.assert_rejected(
            "STAGING_ARTIFACT_ID: ${{ needs.test-build-scan.outputs.event_archive_restore_staging_artifact_id }}",
            "STAGING_ARTIFACT_ID: ${{ needs.test-build-scan.outputs.llm_token_reservation_recovery_staging_artifact_id }}",
            "expected exactly one reviewed fragment",
            job=EVENT_JOB,
        )

    def test_rejects_wrong_upstream_artifact_digest_binding(self) -> None:
        self.assert_rejected(
            "STAGING_ARTIFACT_DIGEST: ${{ needs.test-build-scan.outputs.event_archive_restore_staging_artifact_digest }}",
            "STAGING_ARTIFACT_DIGEST: ${{ needs.test-build-scan.outputs.llm_token_reservation_recovery_staging_artifact_digest }}",
            "expected exactly one reviewed fragment",
            job=EVENT_JOB,
        )

    def test_rejects_wrong_expected_artifact_prefix(self) -> None:
        self.assert_rejected(
            "EXPECTED_ARTIFACT_PREFIX: event-archive-restore-staging",
            "EXPECTED_ARTIFACT_PREFIX: unrelated-artifact",
            "expected exactly one reviewed fragment",
            job=EVENT_JOB,
        )

    def test_rejects_metadata_name_binding_removal(self) -> None:
        self.assert_rejected(
            '              or metadata.get("name") != expected_name\n',
            "              or False\n",
            "expected exactly one reviewed fragment",
            job=EVENT_JOB,
        )

    def test_rejects_metadata_digest_binding_removal(self) -> None:
        self.assert_rejected(
            '              or metadata.get("digest") != expected_digest\n',
            "              or False\n",
            "expected exactly one reviewed fragment",
            job=EVENT_JOB,
        )

    def test_rejects_workflow_run_binding_removal(self) -> None:
        self.assert_rejected(
            '              or workflow_run["id"] != int(run_id)\n',
            "              or False\n",
            "expected exactly one reviewed fragment",
            job=EVENT_JOB,
        )

    def test_rejects_source_commit_binding_removal(self) -> None:
        self.assert_rejected(
            '              or workflow_run.get("head_sha") != source_sha\n',
            "              or False\n",
            "expected exactly one reviewed fragment",
            job=EVENT_JOB,
        )

    def test_rejects_repository_identity_binding_removal(self) -> None:
        self.assert_rejected(
            '              or workflow_run["repository_id"] != int(repository_id)\n',
            "              or False\n",
            "expected exactly one reviewed fragment",
            job=EVENT_JOB,
        )

    def test_rejects_head_repository_identity_binding_removal(self) -> None:
        self.assert_rejected(
            '              or workflow_run["head_repository_id"] != int(repository_id)\n',
            "              or False\n",
            "expected exactly one reviewed fragment",
            job=EVENT_JOB,
        )

    def test_rejects_environment_proxy_trust(self) -> None:
        self.assert_rejected(
            "build_opener(ProxyHandler({}), HTTPSHandler(context=tls_context), NoRedirectHandler())",
            "build_opener(HTTPSHandler(context=tls_context), NoRedirectHandler())",
            "expected exactly one reviewed fragment",
            job=EVENT_JOB,
        )

    def test_rejects_redirect_handler_removal(self) -> None:
        self.assert_rejected(
            "build_opener(ProxyHandler({}), HTTPSHandler(context=tls_context), NoRedirectHandler())",
            "build_opener(ProxyHandler({}), HTTPSHandler(context=tls_context))",
            "expected exactly one reviewed fragment",
            job=EVENT_JOB,
        )

    def test_rejects_delete_before_metadata_get(self) -> None:
        old = 'metadata_request = Request(endpoint, headers=headers, method="GET")'
        self.assert_rejected(old, 'metadata_request = Request(endpoint, headers=headers, method="DELETE")', "expected exactly one reviewed fragment", job=EVENT_JOB)

    def test_rejects_nonempty_or_non_204_delete_success(self) -> None:
        self.assert_rejected(
            "                  if response.status != 204 or response.read(1):\n",
            "                  if response.status >= 300:\n",
            "expected exactly one reviewed fragment",
            job=EVENT_JOB,
        )

    def test_rejects_curl_delete_fallback(self) -> None:
        self.assert_rejected(
            "          print(\"Deleted the exact metadata-bound transient staging artifact (HTTP 204).\")\n",
            "          curl --request DELETE https://api.github.com/example\n",
            "forbidden fragment present",
            job=EVENT_JOB,
        )

    def test_rejects_direct_expression_inside_privileged_script(self) -> None:
        self.assert_rejected(
            "          print(\"Deleted the exact metadata-bound transient staging artifact (HTTP 204).\")\n",
            "          print(\"${{ needs.test-build-scan.outputs.event_archive_restore_staging_artifact_id }}\")\n",
            "forbidden fragment present",
            job=EVENT_JOB,
        )

    def test_rejects_additional_actions_write_job(self) -> None:
        temporary, root = self.fixture()
        self.addCleanup(temporary.cleanup)
        path = root / ".github/workflows/attest-restricted-workspace-materialization-live-evidence.yml"
        text = path.read_text(encoding="utf-8")
        text = text.replace("      attestations: write", "      actions: write\n      attestations: write", 1)
        path.write_text(text, encoding="utf-8", newline="\n")
        with self.assertRaisesRegex(contract.ArtifactCleanupContractError, "actions: write must exist only"):
            contract.validate(root)

    def test_rejects_noncanonical_workflow_bytes(self) -> None:
        temporary, root = self.fixture()
        self.addCleanup(temporary.cleanup)
        path = root / PRODUCTION_WORKFLOW
        path.write_bytes(path.read_bytes().replace(b"\n", b"\r\n"))
        with self.assertRaisesRegex(contract.ArtifactCleanupContractError, "canonical UTF-8/LF"):
            contract.validate(root)

    def test_rejects_symlinked_production_workflow(self) -> None:
        temporary, root = self.fixture()
        self.addCleanup(temporary.cleanup)
        path = root / PRODUCTION_WORKFLOW
        target = root / ".github/workflows/production-ci-target.yml"
        path.rename(target)
        try:
            path.symlink_to(target.name)
        except OSError as error:
            self.skipTest(f"symlink creation unavailable: {error}")
        with self.assertRaisesRegex(contract.ArtifactCleanupContractError, "symbolic link or junction"):
            contract.validate(root)


if __name__ == "__main__":
    unittest.main()
