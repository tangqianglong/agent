from __future__ import annotations

import hashlib
import importlib.util
import json
import os
import stat
import tempfile
import unittest
from pathlib import Path
from types import SimpleNamespace
from unittest import mock

MODULE_PATH = Path(__file__).resolve().parents[1] / "validate_event_archive_restore_artifact.py"
SPEC = importlib.util.spec_from_file_location("validate_event_archive_restore_artifact", MODULE_PATH)
assert SPEC is not None and SPEC.loader is not None
validator = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(validator)


class EventArchiveRestoreArtifactValidatorTests(unittest.TestCase):
    def create_artifact(self, root: Path) -> Path:
        artifact = root / "artifact"
        artifact.mkdir()
        for name in validator.ALLOWED_FIRST_PARTY_FILES:
            path = artifact / name
            if name.endswith(".deps.json"):
                continue
            if name.endswith(".runtimeconfig.json"):
                path.write_text('{"runtimeOptions": {}}\n', encoding="utf-8", newline="\n")
            else:
                path.write_bytes((name + "\n").encode("utf-8"))

        libraries = {
            f"{name}/1.0.0": {"type": "project", "serviceable": False, "sha512": ""}
            for name in sorted(validator.EXPECTED_FIRST_PARTY_LIBRARIES)
        }
        libraries["Microsoft.Data.SqlClient/7.0.2"] = {
            "type": "package",
            "serviceable": True,
            "sha512": "sha512-test",
            "path": "microsoft.data.sqlclient/7.0.2",
            "hashPath": "microsoft.data.sqlclient.7.0.2.nupkg.sha512",
        }
        deps = {"targets": {".NETCoreApp,Version=v10.0": {}}, "libraries": libraries}
        (artifact / f"{validator.ENTRYPOINT}.deps.json").write_text(
            json.dumps(deps, sort_keys=True) + "\n", encoding="utf-8", newline="\n"
        )
        (artifact / "published-help.txt").write_text(
            "CodingAgent isolated Event archive restore, evidence recovery, and evidence verifier\n"
            "Restore to a new File Job Store directory:\n"
            "Restore to an empty marker-bound isolated SQL Server database:\n"
            "Recover final evidence after target commit when only the prepared receipt remains:\n"
            "Verify authenticated restore evidence and its schema-matched sibling prepared receipt (read-only):\n"
            "--runtime-policy <strict-read-only-json>\n"
            "--runtime-observation <strict-dsse-json>\n"
            "--runtime-observation-trust-bundle <strict-json>\n"
            "--runtime-observation-trust-bundle-sha256 <64-lowercase-hex>\n"
            "--runtime-observation-min-sequence <positive-integer>\n"
            "--runtime-observation-min-trust-bundle-sequence <positive-integer>\n"
            "Restore reads the complete archive three times, reads both the strict runtime policy "
            "and signed runtime observation three times, writes an authenticated v3 prepared receipt "
            "before commit, then requires a separate committed-target readback before publishing v4 "
            "final evidence.\n"
            "Evidence recovery reads its current runtime policy and signed runtime observation twice. "
            "The observation is trusted only because a pinned organizational key signed the DSSE statement; "
            "verification does not independently prove that the observer correctly read Kubernetes or that "
            "the cluster enforced the claimed controls.\n"
            "A prepared receipt is never a success signal. Recovery never overwrites evidence and "
            "cannot prove the original commit time.\n"
            "SQL evidence recovery must use a separately provisioned SELECT-only identity assigned "
            "only to coding_agent_event_archive_restore_recovery; ApplicationIntent=ReadOnly is only "
            "a routing intent, not an authorization boundary.\n",
            encoding="utf-8",
            newline="\n",
        )
        sql_dir = artifact / "sql"
        sql_dir.mkdir()
        sql = sql_dir / validator.SQL_FILE
        sql.write_text(
            "CREATE ROLE coding_agent_event_archive_restore AUTHORIZATION dbo;\n"
            "CREATE ROLE coding_agent_event_archive_restore_recovery AUTHORIZATION dbo;\n"
            "GRANT SELECT ON OBJECT::agent.EventArchiveRestoreTarget TO coding_agent_event_archive_restore_recovery;\n"
            "DENY INSERT, UPDATE, DELETE, ALTER, TAKE OWNERSHIP ON OBJECT::agent.EventArchiveRestoreTarget TO coding_agent_event_archive_restore_recovery;\n"
            "GRANT SELECT ON OBJECT::agent.AgentJobs TO coding_agent_event_archive_restore_recovery;\n"
            "DENY INSERT, UPDATE, DELETE, ALTER, TAKE OWNERSHIP ON OBJECT::agent.AgentJobs TO coding_agent_event_archive_restore_recovery;\n"
            "GRANT SELECT ON OBJECT::agent.AgentJobEvents TO coding_agent_event_archive_restore_recovery;\n"
            "DENY INSERT, UPDATE, DELETE, ALTER, TAKE OWNERSHIP ON OBJECT::agent.AgentJobEvents TO coding_agent_event_archive_restore_recovery;\n"
            "DENY ALTER, ALTER ANY SCHEMA, ALTER ANY USER, ALTER ANY ROLE, TAKE OWNERSHIP, CREATE TABLE, CREATE VIEW, CREATE PROCEDURE, CREATE FUNCTION, CREATE ROLE, CREATE USER, EXECUTE TO coding_agent_event_archive_restore;\n"
            "DENY ALTER, ALTER ANY SCHEMA, ALTER ANY USER, ALTER ANY ROLE, TAKE OWNERSHIP, CREATE TABLE, CREATE VIEW, CREATE PROCEDURE, CREATE FUNCTION, CREATE ROLE, CREATE USER, EXECUTE TO coding_agent_event_archive_restore_recovery;\n",
            encoding="utf-8",
            newline="\n",
        )
        digest = hashlib.sha256(sql.read_bytes()).hexdigest()
        (sql_dir / f"{validator.SQL_FILE}.sha256").write_text(
            f"{digest}  {validator.SQL_FILE}\n", encoding="utf-8", newline="\n"
        )
        return artifact

    def test_clean_isolated_artifact_passes_and_emits_aggregate_report(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            artifact = self.create_artifact(Path(temporary))
            report_path = artifact / "validation-report.json"
            report = validator.validate_artifact(artifact, report_path)
            validator.write_report(report_path, report)

            persisted = json.loads(report_path.read_text(encoding="utf-8"))
            self.assertTrue(persisted["validationPassed"])
            self.assertEqual(validator.SCHEMA, persisted["schema"])
            self.assertEqual(
                sorted(validator.EXPECTED_FIRST_PARTY_LIBRARIES),
                persisted["artifact"]["firstPartyLibraries"],
            )
            self.assertNotIn(str(artifact), report_path.read_text(encoding="utf-8"))

    def test_strict_json_rejects_nonstandard_constants(self) -> None:
        for constant in ("NaN", "Infinity", "-Infinity"):
            with self.subTest(constant=constant), self.assertRaisesRegex(
                validator.ValidationError, "non-standard JSON constant"
            ):
                validator.strict_json_loads(f'{{"value":{constant}}}', "JSON fixture")

    def test_read_stable_bytes_rejects_identity_change_during_read(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            path = Path(temporary) / "stable.txt"
            path.write_bytes(b"stable")
            actual = path.lstat()
            changed = SimpleNamespace(
                st_mode=actual.st_mode,
                st_dev=actual.st_dev,
                st_ino=actual.st_ino,
                st_size=actual.st_size,
                st_mtime_ns=actual.st_mtime_ns + 1,
                st_nlink=1,
                st_file_attributes=getattr(actual, "st_file_attributes", 0),
            )
            with mock.patch.object(
                validator, "require_regular_file", side_effect=[actual, changed]
            ), self.assertRaisesRegex(validator.ValidationError, "changed while it was read"):
                validator.read_stable_bytes(path, label="Stable fixture", maximum_bytes=64)

    def test_sha256_file_rejects_post_enumeration_identity_drift(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            path = Path(temporary) / "payload.dll"
            path.write_bytes(b"payload")
            expected = list(validator.stable_identity(path.lstat()))
            expected[3] += 1
            with self.assertRaisesRegex(
                validator.ValidationError, "changed after artifact tree enumeration"
            ):
                validator.sha256_file(path, tuple(expected))

    def test_rejects_file_replacement_after_initial_enumeration(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            artifact = self.create_artifact(Path(temporary))
            original_enumerate = validator.enumerate_files
            enumeration_count = 0

            def enumerate_then_replace(
                root: Path, report_path: Path
            ) -> tuple[list[Path], int, dict[Path, tuple[int, int, int, int]]]:
                nonlocal enumeration_count
                result = original_enumerate(root, report_path)
                enumeration_count += 1
                if enumeration_count == 1:
                    victim = root / f"{validator.ENTRYPOINT}.dll"
                    replacement = root.parent / "replacement.dll"
                    replacement.write_bytes(victim.read_bytes())
                    os.replace(replacement, victim)
                return result

            with mock.patch.object(
                validator, "enumerate_files", side_effect=enumerate_then_replace
            ), self.assertRaisesRegex(
                validator.ValidationError, "changed after artifact tree enumeration"
            ):
                validator.validate_artifact(artifact, artifact / "validation-report.json")

    def test_rejects_tree_mutation_before_final_confirmation(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            artifact = self.create_artifact(Path(temporary))
            original_sha256 = validator.sha256_file
            mutated = False

            def digest_then_mutate(
                path: Path,
                expected_identity: tuple[int, int, int, int] | None = None,
            ) -> str:
                nonlocal mutated
                digest = original_sha256(path, expected_identity)
                if not mutated:
                    mutated = True
                    (artifact / "late-added.bin").write_bytes(b"late")
                return digest

            with mock.patch.object(
                validator, "sha256_file", side_effect=digest_then_mutate
            ), self.assertRaisesRegex(
                validator.ValidationError, "tree changed after its initial enumeration"
            ):
                validator.validate_artifact(artifact, artifact / "validation-report.json")

    def test_report_writer_never_overwrites_preexisting_bytes(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            artifact = self.create_artifact(Path(temporary))
            report_path = artifact / "validation-report.json"
            report = validator.validate_artifact(artifact, report_path)
            original = b"concurrent-writer-owned-bytes\n"
            report_path.write_bytes(original)

            with self.assertRaisesRegex(validator.ValidationError, "overwrite is forbidden"):
                validator.write_report(report_path, report)
            self.assertEqual(original, report_path.read_bytes())

    def test_rejects_simulated_windows_reparse_root(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            artifact = self.create_artifact(Path(temporary))
            original = validator.metadata_has_reparse_point

            def simulate(path: Path, metadata: os.stat_result) -> bool:
                return path == artifact or original(path, metadata)

            with mock.patch.object(
                validator, "metadata_has_reparse_point", side_effect=simulate
            ), self.assertRaisesRegex(validator.ValidationError, "reparse point/junction"):
                validator.validate_artifact(artifact, artifact / "validation-report.json")

    def test_rejects_simulated_nested_windows_reparse_directory(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            artifact = self.create_artifact(Path(temporary))
            original = validator.metadata_has_reparse_point

            def simulate(path: Path, metadata: os.stat_result) -> bool:
                return path.name == "sql" or original(path, metadata)

            with mock.patch.object(
                validator, "metadata_has_reparse_point", side_effect=simulate
            ), self.assertRaisesRegex(validator.ValidationError, "reparse-point/junction"):
                validator.validate_artifact(artifact, artifact / "validation-report.json")

    def test_rejects_simulated_windows_reparse_file(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            artifact = self.create_artifact(Path(temporary))
            original = validator.metadata_has_reparse_point

            def simulate(path: Path, metadata: os.stat_result) -> bool:
                return path.name == "published-help.txt" or original(path, metadata)

            with mock.patch.object(
                validator, "metadata_has_reparse_point", side_effect=simulate
            ), self.assertRaisesRegex(validator.ValidationError, "reparse point"):
                validator.validate_artifact(artifact, artifact / "validation-report.json")

    def test_rejects_hard_linked_payload_when_link_count_is_available(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            artifact = self.create_artifact(root)
            source = artifact / f"{validator.ENTRYPOINT}.dll"
            external = root / "external-hardlink.dll"
            try:
                os.link(source, external)
            except OSError as error:
                self.skipTest(f"hard-link creation unavailable: {error}")
            with self.assertRaisesRegex(validator.ValidationError, "must not be hard-linked"):
                validator.validate_artifact(artifact, artifact / "validation-report.json")

    def test_symlink_metadata_is_rejected_before_payload_open(self) -> None:
        symlink = SimpleNamespace(
            st_mode=stat.S_IFLNK | 0o777,
            st_size=7,
            st_nlink=1,
            st_file_attributes=0,
        )
        with (
            mock.patch.object(validator, "lstat", return_value=symlink),
            mock.patch.object(validator.os, "open") as open_payload,
            self.assertRaisesRegex(
                validator.ValidationError,
                r"\AArtifact file linked\.txt must not be a symlink or Windows reparse point\.\Z",
            ),
        ):
            validator.read_stable_bytes(
                Path("linked.txt"), label="Artifact file linked.txt", maximum_bytes=64
            )
        open_payload.assert_not_called()

    def test_require_regular_file_rejects_reparse_metadata(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            path = Path(temporary) / "payload.txt"
            path.write_bytes(b"payload")
            actual = path.lstat()
            reparse = SimpleNamespace(
                st_mode=actual.st_mode,
                st_size=actual.st_size,
                st_nlink=1,
                st_file_attributes=getattr(stat, "FILE_ATTRIBUTE_REPARSE_POINT", 0x400),
            )
            with mock.patch.object(Path, "lstat", return_value=reparse), self.assertRaisesRegex(
                validator.ValidationError, "reparse point"
            ):
                validator.require_regular_file(path, "Reparse fixture")

    def test_enforces_file_count_and_total_byte_bounds(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            artifact = self.create_artifact(Path(temporary))
            with mock.patch.object(validator, "MAX_FILES", 1), self.assertRaisesRegex(
                validator.ValidationError, "more than the bounded"
            ):
                validator.validate_artifact(artifact, artifact / "validation-report.json")
            with mock.patch.object(validator, "MAX_TOTAL_BYTES", 1), self.assertRaisesRegex(
                validator.ValidationError, "exceeds the bounded"
            ):
                validator.validate_artifact(artifact, artifact / "validation-report.json")

    def test_rejects_help_without_recovery_or_non_atomic_boundary(self) -> None:
        for label, phrase in (
            (
                "recovery command",
                "Recover final evidence after target commit when only the prepared receipt remains:\n",
            ),
            ("receipt warning", "A prepared receipt is never a success signal. "),
            ("runtime policy option", "--runtime-policy <strict-read-only-json>\n"),
            ("runtime-bound receipt", "authenticated v3 prepared receipt before commit"),
            ("runtime-bound evidence", "publishing v4 final evidence"),
            ("runtime observation option", "--runtime-observation <strict-dsse-json>\n"),
            (
                "runtime observation trust bundle option",
                "--runtime-observation-trust-bundle <strict-json>\n",
            ),
            (
                "runtime observation trust digest option",
                "--runtime-observation-trust-bundle-sha256 <64-lowercase-hex>\n",
            ),
            (
                "runtime observation sequence floor",
                "--runtime-observation-min-sequence <positive-integer>\n",
            ),
            (
                "runtime observation trust sequence floor",
                "--runtime-observation-min-trust-bundle-sequence <positive-integer>\n",
            ),
            (
                "runtime observation recovery reads",
                "Evidence recovery reads its current runtime policy and signed runtime observation twice.",
            ),
            (
                "runtime observation trust boundary",
                "pinned organizational key signed the DSSE statement",
            ),
            (
                "runtime observer boundary",
                "observer correctly read Kubernetes",
            ),
            ("commit-time boundary", "cannot prove the original commit time."),
            (
                "SQL recovery identity",
                "SQL evidence recovery must use a separately provisioned SELECT-only identity",
            ),
            (
                "ApplicationIntent boundary",
                "ApplicationIntent=ReadOnly is only a routing intent, not an authorization boundary",
            ),
        ):
            with self.subTest(label=label), tempfile.TemporaryDirectory() as temporary:
                artifact = self.create_artifact(Path(temporary))
                help_path = artifact / "published-help.txt"
                help_path.write_text(
                    help_path.read_text(encoding="utf-8").replace(phrase, ""),
                    encoding="utf-8",
                    newline="\n",
                )

                with self.assertRaisesRegex(
                    validator.ValidationError, "missing a required contract phrase"
                ):
                    validator.validate_artifact(artifact, artifact / "validation-report.json")

    def test_rejects_api_or_runtime_content(self) -> None:
        cases = {
            "api assembly": ("CodingAgent.Api.dll", b"api"),
            "settings": ("appsettings.Production.json", b"{}\n"),
            "web assets": ("CodingAgent.Api.staticwebassets.runtime.json", b"{}\n"),
            "native executable": ("CodingAgent.EventArchive.exe", b"exe"),
        }
        for label, (relative, payload) in cases.items():
            with self.subTest(label=label), tempfile.TemporaryDirectory() as temporary:
                artifact = self.create_artifact(Path(temporary))
                path = artifact / relative
                path.parent.mkdir(parents=True, exist_ok=True)
                path.write_bytes(payload)
                with self.assertRaises(validator.ValidationError):
                    validator.validate_artifact(artifact, artifact / "validation-report.json")

    def test_rejects_duplicate_dependency_manifest_members(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            artifact = self.create_artifact(Path(temporary))
            deps_path = artifact / f"{validator.ENTRYPOINT}.deps.json"
            original = deps_path.read_text(encoding="utf-8").strip()
            deps_path.write_text(
                '{"libraries":{},' + original[1:] + "\n",
                encoding="utf-8",
                newline="\n",
            )

            with self.assertRaisesRegex(validator.ValidationError, "duplicate JSON member"):
                validator.validate_artifact(artifact, artifact / "validation-report.json")
    def test_rejects_banned_dependency_even_without_corresponding_file(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            artifact = self.create_artifact(Path(temporary))
            deps_path = artifact / f"{validator.ENTRYPOINT}.deps.json"
            deps = json.loads(deps_path.read_text(encoding="utf-8"))
            deps["libraries"]["OpenTelemetry/1.0.0"] = {"type": "package"}
            deps_path.write_text(json.dumps(deps) + "\n", encoding="utf-8", newline="\n")

            with self.assertRaisesRegex(validator.ValidationError, "forbidden runtime dependency"):
                validator.validate_artifact(artifact, artifact / "validation-report.json")

    def test_rejects_first_party_dependency_closure_drift(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            artifact = self.create_artifact(Path(temporary))
            deps_path = artifact / f"{validator.ENTRYPOINT}.deps.json"
            deps = json.loads(deps_path.read_text(encoding="utf-8"))
            deps["libraries"].pop("CodingAgent.EventRetention.Core/1.0.0")
            deps_path.write_text(json.dumps(deps) + "\n", encoding="utf-8", newline="\n")

            with self.assertRaisesRegex(validator.ValidationError, "first-party closure"):
                validator.validate_artifact(artifact, artifact / "validation-report.json")

    def test_rejects_sql_checksum_drift(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            artifact = self.create_artifact(Path(temporary))
            sql = artifact / "sql" / validator.SQL_FILE
            sql.write_text(sql.read_text(encoding="utf-8") + "-- drift\n", encoding="utf-8", newline="\n")

            with self.assertRaisesRegex(validator.ValidationError, "checksum does not match"):
                validator.validate_artifact(artifact, artifact / "validation-report.json")

    def test_rejects_sql_without_select_only_recovery_role_contract(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            artifact = self.create_artifact(Path(temporary))
            sql = artifact / "sql" / validator.SQL_FILE
            sql.write_text(
                sql.read_text(encoding="utf-8").replace(
                    "CREATE ROLE coding_agent_event_archive_restore_recovery AUTHORIZATION dbo;\n",
                    "",
                ),
                encoding="utf-8",
                newline="\n",
            )
            digest = hashlib.sha256(sql.read_bytes()).hexdigest()
            (artifact / "sql" / f"{validator.SQL_FILE}.sha256").write_text(
                f"{digest}  {validator.SQL_FILE}\n",
                encoding="utf-8",
                newline="\n",
            )

            with self.assertRaisesRegex(
                validator.ValidationError,
                "missing a required restore/recovery role contract",
            ):
                validator.validate_artifact(artifact, artifact / "validation-report.json")

    def test_rejects_nonexistent_database_wide_user_impersonation_permission(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            artifact = self.create_artifact(Path(temporary))
            sql = artifact / "sql" / validator.SQL_FILE
            sql.write_text(
                sql.read_text(encoding="utf-8")
                + "DENY IMPERSONATE ANY USER TO coding_agent_event_archive_restore;\n",
                encoding="utf-8",
                newline="\n",
            )
            digest = hashlib.sha256(sql.read_bytes()).hexdigest()
            (artifact / "sql" / f"{validator.SQL_FILE}.sha256").write_text(
                f"{digest}  {validator.SQL_FILE}\n",
                encoding="utf-8",
                newline="\n",
            )

            with self.assertRaisesRegex(
                validator.ValidationError,
                "nonexistent database-wide IMPERSONATE ANY USER permission",
            ):
                validator.validate_artifact(artifact, artifact / "validation-report.json")

    def test_rejects_stale_validation_report(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            artifact = self.create_artifact(Path(temporary))
            report = artifact / "validation-report.json"
            report.write_text("{}\n", encoding="utf-8", newline="\n")

            with self.assertRaisesRegex(validator.ValidationError, "must not pre-exist"):
                validator.validate_artifact(artifact, report)

    @unittest.skipUnless(hasattr(os, "symlink"), "symlink support is unavailable")
    def test_rejects_symlinked_payload(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            artifact = self.create_artifact(root)
            target = root / "outside.txt"
            target.write_text("outside\n", encoding="utf-8", newline="\n")
            link = artifact / "linked.txt"
            try:
                link.symlink_to(target)
            except OSError as error:
                self.skipTest(f"symlink creation unavailable: {error}")

            report = artifact / "validation-report.json"
            target_bytes = target.read_bytes()
            with self.assertRaisesRegex(
                validator.ValidationError,
                r"\AArtifact file linked\.txt must not be a symlink or Windows reparse point\.\Z",
            ):
                validator.validate_artifact(artifact, report)
            self.assertFalse(os.path.lexists(report))
            self.assertTrue(link.is_symlink())
            self.assertEqual(target_bytes, target.read_bytes())


if __name__ == "__main__":
    unittest.main()
