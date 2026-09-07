from __future__ import annotations

import importlib.util
import os
import sys
import tempfile
import unittest
from pathlib import Path

REPOSITORY_ROOT = Path(__file__).resolve().parents[3]
MODULE_PATH = REPOSITORY_ROOT / "tools" / "ci" / "validate_github_artifact_download_contract.py"
spec = importlib.util.spec_from_file_location("github_artifact_download_contract", MODULE_PATH)
if spec is None or spec.loader is None:
    raise RuntimeError(f"Could not load {MODULE_PATH}")
contract = importlib.util.module_from_spec(spec)
sys.modules[spec.name] = contract
spec.loader.exec_module(contract)

PIN = "3e5f45b2cfb9172054b4087a40e8e0b5a5461e7c"


def workflow_text(
    *,
    action_reference: str = PIN,
    selector: str = "artifact-ids: ${{ needs.build.outputs.artifact_id }}",
    path: str = "artifacts/reviewed-evidence",
    digest_mismatch: str = "error",
    merge_multiple: str = "false",
    cross_run: bool = False,
    direct_uses: bool = False,
    extra_with: str = "",
) -> str:
    step = (
        f"      - uses: actions/download-artifact@{action_reference}\n"
        if direct_uses
        else f"      - name: Download exact reviewed evidence\n        uses: actions/download-artifact@{action_reference}\n"
    )
    cross_run_values = (
        "          github-token: ${{ github.token }}\n"
        "          repository: ${{ github.repository }}\n"
        "          run-id: ${{ inputs.source_run_id }}\n"
        if cross_run
        else ""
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
        f"          {selector}\n"
        f"          path: {path}\n"
        f"{cross_run_values}"
        f"          merge-multiple: {merge_multiple}\n"
        f"          digest-mismatch: {digest_mismatch}\n"
        f"{extra_with}"
    )


class GitHubArtifactDownloadContractTests(unittest.TestCase):
    def validate_fixture(self, content: str) -> tuple[int, int]:
        with tempfile.TemporaryDirectory() as raw_directory:
            root = Path(raw_directory)
            workflow = root / ".github" / "workflows" / "test.yml"
            workflow.parent.mkdir(parents=True)
            workflow.write_text(content, encoding="utf-8", newline="\n")
            return contract.validate(root)

    def assert_rejected(self, content: str, message: str) -> None:
        with self.assertRaisesRegex(contract.ArtifactDownloadContractError, message):
            self.validate_fixture(content)

    def test_repository_workflows_pass_and_cover_all_downloads(self) -> None:
        self.assertEqual((7, 15), contract.validate(REPOSITORY_ROOT))

    def test_valid_same_run_artifact_id_download_passes(self) -> None:
        self.assertEqual((1, 1), self.validate_fixture(workflow_text()))

    def test_valid_cross_run_exact_name_download_passes(self) -> None:
        content = workflow_text(
            selector="name: ${{ inputs.reviewed_artifact_name }}",
            path="${{ runner.temp }}/reviewed-evidence",
            cross_run=True,
        )
        self.assertEqual((1, 1), self.validate_fixture(content))

    def test_rejects_non_commit_action_reference(self) -> None:
        self.assert_rejected(workflow_text(action_reference="v8"), "40-character commit SHA")

    def test_rejects_missing_exact_selector(self) -> None:
        self.assert_rejected(workflow_text(selector="skip-decompress: true"), "select exactly one artifact")

    def test_rejects_multiple_selectors(self) -> None:
        self.assert_rejected(
            workflow_text(extra_with="          name: duplicate-selector\n"),
            "select exactly one artifact",
        )

    def test_rejects_pattern_selector(self) -> None:
        self.assert_rejected(workflow_text(extra_with="          pattern: evidence-*\n"), "pattern-based")

    def test_rejects_multiple_artifact_ids(self) -> None:
        self.assert_rejected(workflow_text(selector="artifact-ids: 12,34"), "exactly one immutable artifact ID")

    def test_rejects_non_error_digest_policy(self) -> None:
        self.assert_rejected(workflow_text(digest_mismatch="warn"), "digest-mismatch must be explicitly error")

    def test_rejects_missing_digest_policy(self) -> None:
        content = workflow_text().replace("          digest-mismatch: error\n", "")
        self.assert_rejected(content, "digest-mismatch must be explicitly error")

    def test_rejects_merge_multiple(self) -> None:
        self.assert_rejected(workflow_text(merge_multiple="true"), "merge-multiple must be explicitly false")

    def test_rejects_missing_merge_policy(self) -> None:
        content = workflow_text().replace("          merge-multiple: false\n", "")
        self.assert_rejected(content, "merge-multiple must be explicitly false")

    def test_rejects_unbounded_destination(self) -> None:
        self.assert_rejected(workflow_text(path="downloaded"), "beneath artifacts/ or the runner.temp")

    def test_rejects_parent_traversal_destination(self) -> None:
        self.assert_rejected(workflow_text(path="artifacts/../outside"), "dot segments")

    def test_rejects_glob_destination(self) -> None:
        self.assert_rejected(workflow_text(path="artifacts/evidence-*"), "glob syntax")

    def test_rejects_duplicate_destination_within_workflow(self) -> None:
        first = workflow_text()
        duplicate_step = "\n".join(first.splitlines()[6:]) + "\n"
        self.assert_rejected(first + duplicate_step, "duplicate download destination")

    def test_rejects_incomplete_cross_run_identity(self) -> None:
        content = workflow_text(extra_with="          run-id: ${{ inputs.source_run_id }}\n")
        self.assert_rejected(content, "cross-run download identity is incomplete")

    def test_rejects_noncanonical_cross_run_token(self) -> None:
        content = workflow_text(cross_run=True).replace(
            "github-token: ${{ github.token }}", "github-token: ${{ secrets.PAT }}"
        )
        self.assert_rejected(content, "github-token must be exactly")

    def test_rejects_cross_repository_download(self) -> None:
        content = workflow_text(cross_run=True).replace(
            "repository: ${{ github.repository }}", "repository: attacker/repository"
        )
        self.assert_rejected(content, "repository must be exactly")

    def test_rejects_unnamed_direct_uses_step(self) -> None:
        self.assert_rejected(workflow_text(direct_uses=True), "parsed 0 canonical step")

    def test_rejects_duplicate_with_key(self) -> None:
        self.assert_rejected(
            workflow_text(extra_with="          digest-mismatch: error\n"),
            "duplicate download with key",
        )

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
                    with self.assertRaisesRegex(contract.ArtifactDownloadContractError, expected):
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
            with self.assertRaisesRegex(contract.ArtifactDownloadContractError, "symbolic link"):
                contract.validate(root)


if __name__ == "__main__":
    unittest.main()