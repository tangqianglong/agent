from __future__ import annotations

import os
import tempfile
import unittest
from pathlib import Path

from tools.ci import validate_runtime_state_exclusion as contract


REPOSITORY_ROOT = Path(__file__).resolve().parents[3]
VALID_PROJECT = r'''<Project Sdk="Microsoft.NET.Sdk.Web">
  <ItemGroup>
    <Content Update="App_Data\**\*" CopyToOutputDirectory="Never" CopyToPublishDirectory="Never" />
    <None Update="App_Data\**\*" CopyToOutputDirectory="Never" CopyToPublishDirectory="Never" />
  </ItemGroup>
</Project>
'''


class RuntimeStateExclusionTests(unittest.TestCase):
    def create_repository(self, raw_directory: str) -> Path:
        root = Path(raw_directory)
        (root / ".gitignore").write_text("bin/\n\n**/App_Data/\n", encoding="utf-8", newline="\n")
        (root / ".dockerignore").write_text(
            "bin\n\n**/App_Data\n**/App_Data/**\n",
            encoding="utf-8",
            newline="\n",
        )
        project = root / contract.API_PROJECT
        project.parent.mkdir(parents=True)
        project.write_text(VALID_PROJECT, encoding="utf-8", newline="\n")
        (root / contract.RUNTIME_STATE_DIRECTORY / "conversations").mkdir(parents=True)
        (root / contract.RUNTIME_STATE_DIRECTORY / "jobs").mkdir(parents=True)
        return root

    def test_repository_passes(self) -> None:
        result = contract.validate(REPOSITORY_ROOT)
        self.assertEqual(1, result.gitignore_rules)
        self.assertEqual(2, result.dockerignore_rules)
        self.assertEqual(2, result.msbuild_items)
        self.assertEqual(0, result.runtime_payload_files)

    def test_valid_minimal_repository_passes(self) -> None:
        with tempfile.TemporaryDirectory() as raw_directory:
            result = contract.validate(self.create_repository(raw_directory))
            self.assertEqual(0, result.runtime_payload_files)

    def test_rejects_job_only_gitignore_scope(self) -> None:
        with tempfile.TemporaryDirectory() as raw_directory:
            root = self.create_repository(raw_directory)
            (root / ".gitignore").write_text("**/App_Data/jobs/\n", encoding="utf-8", newline="\n")
            with self.assertRaisesRegex(contract.RuntimeStateExclusionError, "rules must be exactly"):
                contract.validate(root)

    def test_rejects_gitignore_rule_followed_by_negation(self) -> None:
        with tempfile.TemporaryDirectory() as raw_directory:
            root = self.create_repository(raw_directory)
            (root / ".gitignore").write_text(
                "**/App_Data/\n!src/**\n", encoding="utf-8", newline="\n"
            )
            with self.assertRaisesRegex(contract.RuntimeStateExclusionError, "final rule"):
                contract.validate(root)

    def test_rejects_missing_recursive_dockerignore_rule(self) -> None:
        with tempfile.TemporaryDirectory() as raw_directory:
            root = self.create_repository(raw_directory)
            (root / ".dockerignore").write_text("**/App_Data\n", encoding="utf-8", newline="\n")
            with self.assertRaisesRegex(contract.RuntimeStateExclusionError, "canonical directory"):
                contract.validate(root)

    def test_rejects_dockerignore_rule_followed_by_negation(self) -> None:
        with tempfile.TemporaryDirectory() as raw_directory:
            root = self.create_repository(raw_directory)
            (root / ".dockerignore").write_text(
                "**/App_Data\n**/App_Data/**\n!src/**\n", encoding="utf-8", newline="\n"
            )
            with self.assertRaisesRegex(contract.RuntimeStateExclusionError, "final rules"):
                contract.validate(root)

    def test_rejects_missing_output_exclusion(self) -> None:
        with tempfile.TemporaryDirectory() as raw_directory:
            root = self.create_repository(raw_directory)
            project = root / contract.API_PROJECT
            project.write_text(
                VALID_PROJECT.replace(' CopyToOutputDirectory="Never"', "", 1),
                encoding="utf-8",
                newline="\n",
            )
            with self.assertRaisesRegex(contract.RuntimeStateExclusionError, "CopyToOutputDirectory=Never"):
                contract.validate(root)

    def test_rejects_missing_publish_exclusion(self) -> None:
        with tempfile.TemporaryDirectory() as raw_directory:
            root = self.create_repository(raw_directory)
            project = root / contract.API_PROJECT
            project.write_text(
                VALID_PROJECT.replace(' CopyToPublishDirectory="Never"', "", 1),
                encoding="utf-8",
                newline="\n",
            )
            with self.assertRaisesRegex(contract.RuntimeStateExclusionError, "CopyToPublishDirectory=Never"):
                contract.validate(root)

    def test_rejects_remove_instead_of_update(self) -> None:
        with tempfile.TemporaryDirectory() as raw_directory:
            root = self.create_repository(raw_directory)
            project = root / contract.API_PROJECT
            project.write_text(
                VALID_PROJECT.replace('Content Update=', 'Content Remove=', 1),
                encoding="utf-8",
                newline="\n",
            )
            with self.assertRaisesRegex(contract.RuntimeStateExclusionError, "must Update"):
                contract.validate(root)

    def test_rejects_duplicate_msbuild_runtime_item(self) -> None:
        with tempfile.TemporaryDirectory() as raw_directory:
            root = self.create_repository(raw_directory)
            project = root / contract.API_PROJECT
            duplicate = '    <Content Update="App_Data\\**\\*" CopyToOutputDirectory="Never" CopyToPublishDirectory="Never" />\n'
            project.write_text(
                VALID_PROJECT.replace("  </ItemGroup>", duplicate + "  </ItemGroup>"),
                encoding="utf-8",
                newline="\n",
            )
            with self.assertRaisesRegex(contract.RuntimeStateExclusionError, "exactly 2"):
                contract.validate(root)

    def test_rejects_source_runtime_payload(self) -> None:
        with tempfile.TemporaryDirectory() as raw_directory:
            root = self.create_repository(raw_directory)
            payload = root / contract.RUNTIME_STATE_DIRECTORY / "jobs" / "job.json"
            payload.write_text('{"task":"secret"}\n', encoding="utf-8", newline="\n")
            with self.assertRaisesRegex(contract.RuntimeStateExclusionError, "source runtime payloads are forbidden"):
                contract.validate(root)

    def test_rejects_runtime_state_symlink(self) -> None:
        with tempfile.TemporaryDirectory() as raw_directory:
            root = self.create_repository(raw_directory)
            target = root / "outside.json"
            target.write_text("{}\n", encoding="utf-8", newline="\n")
            link = root / contract.RUNTIME_STATE_DIRECTORY / "jobs" / "linked.json"
            try:
                os.symlink(target, link)
            except (NotImplementedError, OSError) as error:
                self.skipTest(f"Symbolic links are unavailable: {error}")
            with self.assertRaisesRegex(contract.RuntimeStateExclusionError, "symbolic links"):
                contract.validate(root)

    def test_rejects_crlf_contract_input(self) -> None:
        with tempfile.TemporaryDirectory() as raw_directory:
            root = self.create_repository(raw_directory)
            (root / ".gitignore").write_bytes(b"**/App_Data/\r\n")
            with self.assertRaisesRegex(contract.RuntimeStateExclusionError, "LF line endings"):
                contract.validate(root)


if __name__ == "__main__":
    unittest.main()
