from __future__ import annotations

import os
import tempfile
import unittest
from pathlib import Path

from tools.ci import validate_github_artifact_upload_contract as contract


REPOSITORY_ROOT = Path(__file__).resolve().parents[3]
PIN = "043fb46d1a93c77aae656e7c1c64a875d1fc6a0a"


def workflow_text(
    *,
    action_reference: str = PIN,
    artifact_name: str = "evidence-${{ github.run_id }}-${{ github.run_attempt }}",
    if_no_files_found: str = "error",
    include_hidden_files: str = "false",
    overwrite: str = "false",
    retention_days: str = "14",
    upload_path: str = "artifacts/evidence/",
    direct_uses: bool = False,
) -> str:
    step = (
        f"      - uses: actions/upload-artifact@{action_reference}\n"
        if direct_uses
        else f"      - name: Upload evidence\n        uses: actions/upload-artifact@{action_reference}\n"
    )
    return (
        "name: test\n"
        "on: workflow_dispatch\n"
        "jobs:\n"
        "  test:\n"
        "    runs-on: ubuntu-24.04\n"
        "    steps:\n"
        f"{step}"
        "        with:\n"
        f"          name: {artifact_name}\n"
        f"          path: {upload_path}\n"
        f"          if-no-files-found: {if_no_files_found}\n"
        f"          include-hidden-files: {include_hidden_files}\n"
        f"          overwrite: {overwrite}\n"
        f"          retention-days: {retention_days}\n"
    )


class GitHubArtifactUploadContractTests(unittest.TestCase):
    def validate_fixture(self, content: str) -> tuple[int, int]:
        with tempfile.TemporaryDirectory() as raw_directory:
            root = Path(raw_directory)
            workflow = root / ".github" / "workflows" / "test.yml"
            workflow.parent.mkdir(parents=True)
            workflow.write_text(content, encoding="utf-8", newline="\n")
            return contract.validate(root)

    def assert_rejected(self, content: str, message: str) -> None:
        with self.assertRaisesRegex(contract.ArtifactUploadContractError, message):
            self.validate_fixture(content)

    def test_repository_workflows_pass_and_cover_all_uploads(self) -> None:
        # The added mandatory-test upload contains only the payload-minimized projection.
        self.assertEqual((7, 29), contract.validate(REPOSITORY_ROOT))

    def test_valid_attempt_bound_immutable_upload_passes(self) -> None:
        self.assertEqual((1, 1), self.validate_fixture(workflow_text()))

    def test_all_reviewed_retention_tiers_pass(self) -> None:
        for retention_days in ("1", "14", "30", "90"):
            with self.subTest(retention_days=retention_days):
                self.assertEqual(
                    (1, 1),
                    self.validate_fixture(workflow_text(retention_days=retention_days)),
                )

    def test_rejects_non_commit_action_reference(self) -> None:
        self.assert_rejected(workflow_text(action_reference="v7"), "40-character commit SHA")

    def test_rejects_artifact_name_without_run_id(self) -> None:
        self.assert_rejected(
            workflow_text(artifact_name="evidence-${{ github.run_attempt }}"),
            "bind github.run_id exactly once",
        )

    def test_rejects_artifact_name_without_run_attempt(self) -> None:
        self.assert_rejected(
            workflow_text(artifact_name="evidence-${{ github.run_id }}"),
            "github.run_attempt exactly once",
        )

    def test_rejects_warn_on_missing_files(self) -> None:
        self.assert_rejected(workflow_text(if_no_files_found="warn"), "if-no-files-found must be explicitly error")

    def test_rejects_hidden_file_inclusion(self) -> None:
        self.assert_rejected(workflow_text(include_hidden_files="true"), "include-hidden-files must be explicitly false")

    def test_rejects_overwrite(self) -> None:
        self.assert_rejected(workflow_text(overwrite="true"), "overwrite must be explicitly false")

    def test_rejects_missing_explicit_policy_key(self) -> None:
        content = workflow_text().replace("          overwrite: false\n", "")
        self.assert_rejected(content, "overwrite must be explicitly false")

    def test_rejects_missing_explicit_retention(self) -> None:
        content = workflow_text().replace("          retention-days: 14\n", "")
        self.assert_rejected(content, "retention-days must be one of the reviewed tiers")

    def test_rejects_default_retention_zero(self) -> None:
        self.assert_rejected(
            workflow_text(retention_days="0"),
            "retention-days must be one of the reviewed tiers",
        )

    def test_rejects_unreviewed_retention_tier(self) -> None:
        self.assert_rejected(
            workflow_text(retention_days="7"),
            "retention-days must be one of the reviewed tiers",
        )

    def test_rejects_expression_retention(self) -> None:
        self.assert_rejected(
            workflow_text(retention_days="${{ inputs.retention_days }}"),
            "retention-days must be one of the reviewed tiers",
        )

    def test_rejects_noncanonical_leading_zero_retention(self) -> None:
        self.assert_rejected(
            workflow_text(retention_days="014"),
            "retention-days must be one of the reviewed tiers",
        )

    def test_valid_runner_temp_upload_path_passes(self) -> None:
        self.assertEqual(
            (1, 1),
            self.validate_fixture(workflow_text(upload_path="${{ runner.temp }}/evidence/receipt.json")),
        )

    def test_valid_canonical_literal_path_block_passes(self) -> None:
        self.assertEqual(
            (1, 1),
            self.validate_fixture(
                workflow_text(
                    upload_path="|\n            artifacts/evidence/receipt.json\n            artifacts/evidence/logs/"
                )
            ),
        )

    def test_rejects_missing_upload_path(self) -> None:
        content = workflow_text().replace("          path: artifacts/evidence/\n", "")
        self.assert_rejected(content, "upload path is required")

    def test_rejects_empty_upload_path(self) -> None:
        self.assert_rejected(workflow_text(upload_path=""), "scalar or canonical literal block")

    def test_rejects_folded_upload_path_block(self) -> None:
        self.assert_rejected(
            workflow_text(upload_path=">\n            artifacts/evidence/"),
            "scalar or canonical literal block",
        )

    def test_rejects_noncanonical_chomped_upload_path_block(self) -> None:
        self.assert_rejected(
            workflow_text(upload_path="|-\n            artifacts/evidence/"),
            "scalar or canonical literal block",
        )

    def test_rejects_repository_artifact_root_upload(self) -> None:
        self.assert_rejected(workflow_text(upload_path="artifacts/"), "bounded child")

    def test_rejects_repository_root_upload(self) -> None:
        self.assert_rejected(workflow_text(upload_path="."), "scoped beneath artifacts")

    def test_rejects_absolute_upload_path(self) -> None:
        self.assert_rejected(workflow_text(upload_path="/tmp/evidence/"), "scoped beneath artifacts")

    def test_rejects_parent_traversal_upload_path(self) -> None:
        self.assert_rejected(workflow_text(upload_path="artifacts/../secrets/"), "noncanonical segments")

    def test_rejects_glob_upload_path(self) -> None:
        self.assert_rejected(workflow_text(upload_path="artifacts/**/*.json"), "noncanonical segments")

    def test_rejects_unapproved_upload_path_expression(self) -> None:
        self.assert_rejected(
            workflow_text(upload_path="${{ github.workspace }}/artifacts/evidence/"),
            "scoped beneath artifacts",
        )

    def test_rejects_hidden_upload_path_segment(self) -> None:
        self.assert_rejected(workflow_text(upload_path="artifacts/.secrets/"), "noncanonical segments")

    def test_rejects_duplicate_upload_path_entry(self) -> None:
        self.assert_rejected(
            workflow_text(
                upload_path="|\n            artifacts/evidence/\n            artifacts/evidence/"
            ),
            "duplicate upload path entry",
        )

    def test_rejects_trailing_slash_equivalent_upload_path_entry(self) -> None:
        self.assert_rejected(
            workflow_text(
                upload_path="|\n            artifacts/evidence\n            artifacts/evidence/"
            ),
            "duplicate upload path entry after trailing-slash normalization",
        )

    def test_rejects_excessive_upload_path_entry_count(self) -> None:
        entries = "\n".join(f"            artifacts/evidence-{index}/" for index in range(17))
        self.assert_rejected(
            workflow_text(upload_path=f"|\n{entries}"),
            "exceeds the reviewed 16-entry limit",
        )

    def test_rejects_noncanonical_upload_path_declaration_spacing(self) -> None:
        content = workflow_text().replace(
            "          path: artifacts/evidence/\n",
            "          path:  artifacts/evidence/ \n",
        )
        self.assert_rejected(content, "one canonical space")

    def test_rejects_mixed_upload_path_roots(self) -> None:
        self.assert_rejected(
            workflow_text(
                upload_path=(
                    "|\n"
                    "            artifacts/evidence/receipt.json\n"
                    "            ${{ runner.temp }}/evidence/logs/"
                )
            ),
            "must not mix repository artifacts and runner.temp paths",
        )

    def test_rejects_overlapping_upload_paths(self) -> None:
        self.assert_rejected(
            workflow_text(
                upload_path=(
                    "|\n"
                    "            artifacts/evidence/\n"
                    "            artifacts/evidence/receipt.json"
                )
            ),
            "must not overlap as ancestor and descendant",
        )

    def test_rejects_noncanonical_upload_path_block_indentation(self) -> None:
        self.assert_rejected(
            workflow_text(upload_path="|\n             artifacts/evidence/"),
            "exact canonical indentation",
        )

    def test_rejects_nested_content_after_scalar_upload_path(self) -> None:
        self.assert_rejected(
            workflow_text(upload_path="artifacts/evidence/\n            unexpected"),
            "must not have nested content",
        )

    def test_rejects_unnamed_direct_uses_step(self) -> None:
        self.assert_rejected(workflow_text(direct_uses=True), "parsed 0 canonical step")

    def test_rejects_duplicate_artifact_names_within_workflow(self) -> None:
        first = workflow_text()
        second_step = "\n".join(first.splitlines()[6:]) + "\n"
        content = first + second_step
        self.assert_rejected(content, "duplicate upload artifact name")

    def test_rejects_noncanonical_workflow_bytes(self) -> None:
        for payload, expected in (
            (workflow_text().replace("\n", "\r\n").encode("utf-8"), "canonical UTF-8/LF"),
            (b"\xef\xbb\xbf" + workflow_text().encode("utf-8"), "canonical UTF-8/LF"),
        ):
            with self.subTest(expected=expected):
                with tempfile.TemporaryDirectory() as raw_directory:
                    root = Path(raw_directory)
                    workflow = root / ".github" / "workflows" / "test.yml"
                    workflow.parent.mkdir(parents=True)
                    workflow.write_bytes(payload)
                    with self.assertRaisesRegex(contract.ArtifactUploadContractError, expected):
                        contract.validate(root)

    def test_rejects_symlinked_workflow(self) -> None:
        with tempfile.TemporaryDirectory() as raw_directory:
            root = Path(raw_directory)
            workflow_root = root / ".github" / "workflows"
            workflow_root.mkdir(parents=True)
            target = root / "target.yml"
            target.write_text(workflow_text(), encoding="utf-8", newline="\n")
            link = workflow_root / "test.yml"
            try:
                os.symlink(target, link)
            except (NotImplementedError, OSError) as error:
                self.skipTest(f"Symbolic links are unavailable: {error}")
            with self.assertRaisesRegex(contract.ArtifactUploadContractError, "symbolic link"):
                contract.validate(root)


if __name__ == "__main__":
    unittest.main()