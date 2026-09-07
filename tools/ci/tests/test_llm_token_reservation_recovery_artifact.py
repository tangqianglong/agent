from __future__ import annotations

import hashlib
import importlib.util
import json
import os
import tempfile
import unittest
from pathlib import Path
from types import SimpleNamespace
from unittest import mock

MODULE_PATH = (
    Path(__file__).resolve().parents[1]
    / "validate_llm_token_reservation_recovery_artifact.py"
)
DEPS_FIXTURE_PATH = (
    Path(__file__).resolve().parent
    / "fixtures"
    / "llm-token-reservation-recovery.deps.json"
)
SPEC = importlib.util.spec_from_file_location(
    "validate_llm_token_reservation_recovery_artifact", MODULE_PATH
)
assert SPEC is not None and SPEC.loader is not None
validator = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(validator)


class LlmTokenReservationRecoveryArtifactValidatorTests(unittest.TestCase):
    @staticmethod
    def runtime_config() -> dict[str, object]:
        return {
            "runtimeOptions": {
                "tfm": "net10.0",
                "framework": {
                    "name": "Microsoft.NETCore.App",
                    "version": "10.0.0",
                },
                "configProperties": {
                    "System.Globalization.Invariant": False,
                    "System.Reflection.Metadata.MetadataUpdater.IsSupported": False,
                    "System.Runtime.Serialization.EnableUnsafeBinaryFormatterSerialization": False,
                },
            }
        }

    @staticmethod
    def library_metadata(identity: str, library_type: str) -> dict[str, object]:
        if library_type == "project":
            return {"type": "project", "serviceable": False, "sha512": ""}
        name, version = identity.rsplit("/", maxsplit=1)
        package_name = name.lower()
        return {
            "type": "package",
            "serviceable": True,
            "sha512": "sha512-AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA==",
            "path": f"{package_name}/{version.lower()}",
            "hashPath": f"{package_name}.{version.lower()}.nupkg.sha512",
        }

    @classmethod
    def dependency_manifest(cls) -> dict[str, object]:
        return json.loads(DEPS_FIXTURE_PATH.read_text(encoding="utf-8"))

    @staticmethod
    def write_json(path: Path, payload: object) -> None:
        path.write_text(
            json.dumps(payload, indent=2, sort_keys=True) + "\n",
            encoding="utf-8",
            newline="\n",
        )

    def create_artifact(self, root: Path) -> Path:
        artifact = root / "artifact"
        artifact.mkdir()
        for relative in sorted(validator.REVIEWED_FILES):
            path = artifact / Path(relative)
            path.parent.mkdir(parents=True, exist_ok=True)
            if relative in {
                f"{validator.ENTRYPOINT}.deps.json",
                f"{validator.ENTRYPOINT}.runtimeconfig.json",
                "published-help.txt",
            }:
                continue
            path.write_bytes((relative + "\n").encode("utf-8"))

        self.write_json(
            artifact / f"{validator.ENTRYPOINT}.deps.json",
            self.dependency_manifest(),
        )
        self.write_json(
            artifact / f"{validator.ENTRYPOINT}.runtimeconfig.json",
            self.runtime_config(),
        )
        (artifact / "published-help.txt").write_text(
            "\n".join(validator.REQUIRED_HELP_PHRASES) + "\n",
            encoding="utf-8",
            newline="\n",
        )
        return artifact

    @staticmethod
    def load_json(path: Path) -> dict[str, object]:
        return json.loads(path.read_text(encoding="utf-8"))

    def load_deps(self, artifact: Path) -> dict[str, object]:
        return self.load_json(artifact / f"{validator.ENTRYPOINT}.deps.json")

    def write_deps(self, artifact: Path, deps: dict[str, object]) -> None:
        self.write_json(artifact / f"{validator.ENTRYPOINT}.deps.json", deps)

    def load_runtime_config(self, artifact: Path) -> dict[str, object]:
        return self.load_json(artifact / f"{validator.ENTRYPOINT}.runtimeconfig.json")

    def write_runtime_config(self, artifact: Path, payload: dict[str, object]) -> None:
        self.write_json(artifact / f"{validator.ENTRYPOINT}.runtimeconfig.json", payload)

    def assert_validation_fails(self, artifact: Path, pattern: str | None = None) -> None:
        context = (
            self.assertRaisesRegex(validator.ValidationError, pattern)
            if pattern is not None
            else self.assertRaises(validator.ValidationError)
        )
        with context:
            validator.validate_artifact(artifact, artifact / "validation-report.json")

    def test_clean_artifact_passes_and_emits_exact_report(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            artifact = self.create_artifact(Path(temporary))
            report_path = artifact / "validation-report.json"
            report = validator.validate_artifact(artifact, report_path)
            validator.write_report(report_path, report)

            persisted = json.loads(report_path.read_text(encoding="utf-8"))
            report_artifact = persisted["artifact"]
            self.assertEqual(validator.SCHEMA, persisted["schema"])
            self.assertTrue(persisted["validationPassed"])
            self.assertEqual(len(validator.REVIEWED_FILES), report_artifact["fileCount"])
            self.assertEqual(len(validator.EXPECTED_LIBRARY_TYPES), report_artifact["libraryCount"])
            self.assertEqual(sorted(validator.REVIEWED_FILES), report_artifact["reviewedFiles"])
            self.assertEqual(
                sorted(validator.EXPECTED_FIRST_PARTY_FILES),
                report_artifact["firstPartyFiles"],
            )
            self.assertEqual(
                [f"{validator.ENTRYPOINT}/1.0.0"],
                report_artifact["firstPartyLibraries"],
            )
            self.assertEqual(
                hashlib.sha256(
                    (artifact / f"{validator.ENTRYPOINT}.dll").read_bytes()
                ).hexdigest(),
                report_artifact["entrypointSha256"],
            )
            self.assertEqual(
                hashlib.sha256(
                    (artifact / f"{validator.ENTRYPOINT}.deps.json").read_bytes()
                ).hexdigest(),
                report_artifact["dependencyManifestSha256"],
            )
            self.assertEqual(
                hashlib.sha256(
                    (artifact / f"{validator.ENTRYPOINT}.runtimeconfig.json").read_bytes()
                ).hexdigest(),
                report_artifact["runtimeConfigSha256"],
            )
            self.assertEqual(
                hashlib.sha256((artifact / "published-help.txt").read_bytes()).hexdigest(),
                report_artifact["helpSha256"],
            )
            self.assertNotIn(str(artifact), report_path.read_text(encoding="utf-8"))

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
                validator.read_stable_bytes(
                    path, label="Stable fixture", maximum_bytes=64
                )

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
                validator.validate_artifact(
                    artifact, artifact / "validation-report.json"
                )

    def test_rejects_non_key_file_mutation_before_final_tree_confirmation(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            artifact = self.create_artifact(Path(temporary))
            original_sha256 = validator.sha256_file

            def digest_then_mutate(
                path: Path,
                expected_identity: tuple[int, int, int, int] | None = None,
            ) -> str:
                digest = original_sha256(path, expected_identity)
                victim = artifact / "Microsoft.Bcl.Cryptography.dll"
                victim.write_bytes(victim.read_bytes() + b"mutated")
                return digest

            with mock.patch.object(
                validator, "sha256_file", side_effect=digest_then_mutate
            ), self.assertRaisesRegex(
                validator.ValidationError, "tree changed after its initial enumeration"
            ):
                validator.validate_artifact(
                    artifact, artifact / "validation-report.json"
                )

    def test_rejects_stale_validation_report(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            artifact = self.create_artifact(Path(temporary))
            report = artifact / "validation-report.json"
            report.write_bytes(b"partial-report")
            self.assert_validation_fails(artifact, "must not pre-exist")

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

    def test_rejects_report_path_outside_artifact_root(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            artifact = self.create_artifact(root)
            with self.assertRaisesRegex(validator.ValidationError, "at the artifact root"):
                validator.validate_artifact(artifact, root / "validation-report.json")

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
            self.assert_validation_fails(artifact, "symlink or Windows reparse point")

    def test_rejects_simulated_windows_reparse_point_directory(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            artifact = self.create_artifact(Path(temporary))
            original = validator.metadata_has_reparse_point

            def simulate(path: Path, metadata: os.stat_result) -> bool:
                return path.name == "cs" or original(path, metadata)

            with mock.patch.object(
                validator,
                "metadata_has_reparse_point",
                side_effect=simulate,
            ):
                self.assert_validation_fails(artifact, "reparse-point/junction")

    @unittest.skipUnless(hasattr(os, "link"), "hard-link support is unavailable")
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
            self.assert_validation_fails(artifact, "must not be hard-linked")

    def test_rejects_non_regular_required_payload(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            artifact = self.create_artifact(Path(temporary))
            help_path = artifact / "published-help.txt"
            help_path.unlink()
            help_path.mkdir()
            self.assert_validation_fails(artifact, "must be a regular file")

    def test_rejects_executable_configuration_manifest_and_unknown_files(self) -> None:
        cases = {
            "exe": (f"{validator.ENTRYPOINT}.exe", b"exe"),
            "extensionless apphost": (validator.ENTRYPOINT, b"apphost"),
            "appsettings": ("appsettings.Production.json", b"{}\n"),
            "App_Data": ("App_Data/secret.txt", b"secret"),
            "static web assets": ("host.staticwebassets.runtime.json", b"{}\n"),
            "sibling deps": ("Sibling.deps.json", b"{}\n"),
            "sibling runtimeconfig": ("Sibling.runtimeconfig.json", b"{}\n"),
            "unknown": ("unknown.txt", b"unknown"),
        }
        for label, (relative, content) in cases.items():
            with self.subTest(label=label), tempfile.TemporaryDirectory() as temporary:
                artifact = self.create_artifact(Path(temporary))
                path = artifact / Path(relative)
                path.parent.mkdir(parents=True, exist_ok=True)
                path.write_bytes(content)
                self.assert_validation_fails(artifact)

    def test_rejects_missing_reviewed_file(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            artifact = self.create_artifact(Path(temporary))
            (artifact / "Microsoft.Bcl.Cryptography.dll").unlink()
            self.assert_validation_fails(artifact, "reviewed file closure drifted")

    def test_rejects_help_missing_each_required_contract_phrase(self) -> None:
        for phrase in validator.REQUIRED_HELP_PHRASES:
            with self.subTest(phrase=phrase), tempfile.TemporaryDirectory() as temporary:
                artifact = self.create_artifact(Path(temporary))
                help_path = artifact / "published-help.txt"
                text = help_path.read_text(encoding="utf-8")
                help_path.write_text(
                    text.replace(phrase, "", 1),
                    encoding="utf-8",
                    newline="\n",
                )
                self.assert_validation_fails(artifact, "missing a required contract phrase")

    def test_rejects_noncanonical_help_encoding_and_line_endings(self) -> None:
        mutations = {
            "BOM": lambda data: b"\xef\xbb\xbf" + data,
            "CRLF": lambda data: data.replace(b"\n", b"\r\n"),
            "missing final LF": lambda data: data[:-1],
            "invalid UTF-8": lambda data: data + b"\xff",
        }
        for label, mutate in mutations.items():
            with self.subTest(label=label), tempfile.TemporaryDirectory() as temporary:
                artifact = self.create_artifact(Path(temporary))
                help_path = artifact / "published-help.txt"
                help_path.write_bytes(mutate(help_path.read_bytes()))
                self.assert_validation_fails(artifact)

    def test_rejects_duplicate_dependency_manifest_members(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            artifact = self.create_artifact(Path(temporary))
            deps_path = artifact / f"{validator.ENTRYPOINT}.deps.json"
            original = deps_path.read_text(encoding="utf-8").lstrip()
            deps_path.write_text(
                '{"libraries":{},' + original[1:],
                encoding="utf-8",
                newline="\n",
            )
            self.assert_validation_fails(artifact, "duplicate JSON member")

    def test_rejects_dependency_top_level_runtime_target_and_compilation_drift(self) -> None:
        mutations = {
            "top-level member": lambda deps: deps.__setitem__("unexpected", {}),
            "runtime target name": lambda deps: deps["runtimeTarget"].__setitem__(
                "name", ".NETCoreApp,Version=v9.0"
            ),
            "runtime target signature": lambda deps: deps["runtimeTarget"].__setitem__(
                "signature", "non-empty"
            ),
            "compilation options": lambda deps: deps["compilationOptions"].__setitem__(
                "defines", ["DRIFT"]
            ),
        }
        for label, mutate in mutations.items():
            with self.subTest(label=label), tempfile.TemporaryDirectory() as temporary:
                artifact = self.create_artifact(Path(temporary))
                deps = self.load_deps(artifact)
                mutate(deps)
                self.write_deps(artifact, deps)
                self.assert_validation_fails(artifact)

    def test_rejects_dependency_library_identity_and_version_drift(self) -> None:
        cases = {
            "identity": (
                "Microsoft.Bcl.Cryptography/9.0.13",
                "Unexpected.Cryptography/9.0.13",
            ),
            "version": (
                "Microsoft.Data.SqlClient/7.0.2",
                "Microsoft.Data.SqlClient/7.0.3",
            ),
        }
        for label, (old, new) in cases.items():
            with self.subTest(label=label), tempfile.TemporaryDirectory() as temporary:
                artifact = self.create_artifact(Path(temporary))
                deps = self.load_deps(artifact)
                deps["libraries"][new] = deps["libraries"].pop(old)
                graph = deps["targets"][validator.EXPECTED_TARGET]
                graph[new] = graph.pop(old)
                self.write_deps(artifact, deps)
                self.assert_validation_fails(artifact, "identity/version closure drifted")

    def test_rejects_dependency_library_type_drift(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            artifact = self.create_artifact(Path(temporary))
            deps = self.load_deps(artifact)
            identity = "Microsoft.Data.SqlClient/7.0.2"
            deps["libraries"][identity]["type"] = "project"
            self.write_deps(artifact, deps)
            self.assert_validation_fails(artifact)

    def test_rejects_dependency_target_graph_drift(self) -> None:
        mutations = {
            "second target": lambda deps: deps["targets"].__setitem__(
                ".NETCoreApp,Version=v10.0/win-x64", {}
            ),
            "missing target library": lambda deps: deps["targets"][
                validator.EXPECTED_TARGET
            ].pop("Microsoft.Bcl.Cryptography/9.0.13"),
            "unreviewed target member": lambda deps: deps["targets"][
                validator.EXPECTED_TARGET
            ][f"{validator.ENTRYPOINT}/1.0.0"].__setitem__("compile", {}),
        }
        for label, mutate in mutations.items():
            with self.subTest(label=label), tempfile.TemporaryDirectory() as temporary:
                artifact = self.create_artifact(Path(temporary))
                deps = self.load_deps(artifact)
                mutate(deps)
                self.write_deps(artifact, deps)
                self.assert_validation_fails(artifact)

    def test_rejects_forbidden_dependency_families(self) -> None:
        names = (
            "CodingAgent.Api",
            "CodingAgent.Application",
            "CodingAgent.Infrastructure",
            "CodingAgent.Worker",
            "CodingAgent.EventArchive",
            "CodingAgent.EventRetention",
            "Microsoft.AspNetCore.App",
            "Microsoft.SemanticKernel",
            "OpenAI",
            "OpenTelemetry",
        )
        for name in names:
            with self.subTest(name=name), tempfile.TemporaryDirectory() as temporary:
                artifact = self.create_artifact(Path(temporary))
                deps = self.load_deps(artifact)
                identity = f"{name}/1.0.0"
                deps["libraries"][identity] = self.library_metadata(identity, "package")
                deps["targets"][validator.EXPECTED_TARGET][identity] = {}
                self.write_deps(artifact, deps)
                self.assert_validation_fails(artifact, "forbidden")

    def test_rejects_first_party_file_drift(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            artifact = self.create_artifact(Path(temporary))
            (artifact / "CodingAgent.Application.dll").write_bytes(b"application")
            self.assert_validation_fails(artifact, "unexpected first-party file")

    def test_rejects_dependency_asset_path_traversal_and_remapping_forms(self) -> None:
        invalid_paths = (
            "/absolute/payload.dll",
            "C:/absolute/payload.dll",
            "./payload.dll",
            "lib/../payload.dll",
            "lib\\payload.dll",
            "lib/evil\x00payload.dll",
            "lib//payload.dll",
        )
        identity = f"{validator.ENTRYPOINT}/1.0.0"
        for invalid_path in invalid_paths:
            with self.subTest(path=repr(invalid_path)), tempfile.TemporaryDirectory() as temporary:
                artifact = self.create_artifact(Path(temporary))
                deps = self.load_deps(artifact)
                deps["targets"][validator.EXPECTED_TARGET][identity]["runtime"] = {
                    invalid_path: {}
                }
                self.write_deps(artifact, deps)
                self.assert_validation_fails(artifact, "Dependency asset path")

    def test_rejects_dependency_package_path_traversal_forms(self) -> None:
        invalid_paths = ("../package", "C:/package", "package\\child", "package/./child")
        identity = "Microsoft.Data.SqlClient/7.0.2"
        for invalid_path in invalid_paths:
            with self.subTest(path=invalid_path), tempfile.TemporaryDirectory() as temporary:
                artifact = self.create_artifact(Path(temporary))
                deps = self.load_deps(artifact)
                deps["libraries"][identity]["path"] = invalid_path
                self.write_deps(artifact, deps)
                self.assert_validation_fails(artifact, "Dependency package path")

    def test_rejects_dependency_edge_version_and_reachability_drift(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            artifact = self.create_artifact(Path(temporary))
            deps = self.load_deps(artifact)
            root = deps["targets"][validator.EXPECTED_TARGET][validator.ROOT_LIBRARY_IDENTITY]
            root["dependencies"]["Microsoft.Data.SqlClient"] = "7.0.1"
            self.write_deps(artifact, deps)
            self.assert_validation_fails(artifact, "dangling or version-drifted edge")

        with tempfile.TemporaryDirectory() as temporary:
            artifact = self.create_artifact(Path(temporary))
            deps = self.load_deps(artifact)
            root = deps["targets"][validator.EXPECTED_TARGET][validator.ROOT_LIBRARY_IDENTITY]
            root.pop("dependencies")
            self.write_deps(artifact, deps)
            self.assert_validation_fails(artifact, "unreachable libraries")

    def test_rejects_exact_asset_graph_and_metadata_drift(self) -> None:
        identity = "Microsoft.Bcl.Cryptography/9.0.13"
        asset = "lib/net9.0/Microsoft.Bcl.Cryptography.dll"
        with tempfile.TemporaryDirectory() as temporary:
            artifact = self.create_artifact(Path(temporary))
            deps = self.load_deps(artifact)
            deps["targets"][validator.EXPECTED_TARGET][identity]["runtime"][asset][
                "fileVersion"
            ] = "9.0.1326.6318"
            self.write_deps(artifact, deps)
            self.assert_validation_fails(artifact, "asset metadata graph drifted")

        with tempfile.TemporaryDirectory() as temporary:
            artifact = self.create_artifact(Path(temporary))
            deps = self.load_deps(artifact)
            runtime = deps["targets"][validator.EXPECTED_TARGET][identity]["runtime"]
            runtime["lib/net9.0/renamed.dll"] = runtime.pop(asset)
            self.write_deps(artifact, deps)
            self.assert_validation_fails(artifact, "asset-to-file mapping drifted")

    def test_rejects_dependency_asset_output_collisions(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            artifact = self.create_artifact(Path(temporary))
            deps = self.load_deps(artifact)
            root = deps["targets"][validator.EXPECTED_TARGET][validator.ROOT_LIBRARY_IDENTITY]
            root["runtime"] = {"Microsoft.Bcl.Cryptography.dll": {}}
            self.write_deps(artifact, deps)
            self.assert_validation_fails(artifact, "assets collide")

    def test_rejects_package_hash_and_canonical_path_drift(self) -> None:
        identity = "Microsoft.Data.SqlClient/7.0.2"
        mutations = {
            "non-base64 hash": ("sha512-not-base64!", "not canonical base64"),
            "wrong digest length": ("sha512-dGVzdA==", "not a SHA-512 digest"),
            "different valid hash": (
                "sha512-AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA==",
                "package metadata closure drifted",
            ),
        }
        for label, (value, message) in mutations.items():
            with self.subTest(label=label), tempfile.TemporaryDirectory() as temporary:
                artifact = self.create_artifact(Path(temporary))
                deps = self.load_deps(artifact)
                deps["libraries"][identity]["sha512"] = value
                self.write_deps(artifact, deps)
                self.assert_validation_fails(artifact, message)

        for member, value in {
            "path": "Microsoft.Data.SqlClient/7.0.2",
            "hashPath": "microsoft.data.sqlclient/7.0.2/microsoft.data.sqlclient.7.0.2.nupkg.sha512",
        }.items():
            with self.subTest(member=member), tempfile.TemporaryDirectory() as temporary:
                artifact = self.create_artifact(Path(temporary))
                deps = self.load_deps(artifact)
                deps["libraries"][identity][member] = value
                self.write_deps(artifact, deps)
                self.assert_validation_fails(artifact, "package path metadata drifted")

    def test_rejects_duplicate_runtime_config_members(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            artifact = self.create_artifact(Path(temporary))
            path = artifact / f"{validator.ENTRYPOINT}.runtimeconfig.json"
            original = path.read_text(encoding="utf-8").lstrip()
            path.write_text(
                '{"runtimeOptions":{},' + original[1:],
                encoding="utf-8",
                newline="\n",
            )
            self.assert_validation_fails(artifact, "duplicate JSON member")

    def test_rejects_runtime_config_top_level_and_runtime_option_drift(self) -> None:
        option_additions = {
            "additionalProbingPaths": ["/tmp/probe"],
            "rollForward": "LatestMajor",
            "startupHooks": ["hook.dll"],
        }
        for name, value in option_additions.items():
            with self.subTest(name=name), tempfile.TemporaryDirectory() as temporary:
                artifact = self.create_artifact(Path(temporary))
                runtime = self.load_runtime_config(artifact)
                runtime["runtimeOptions"][name] = value
                self.write_runtime_config(artifact, runtime)
                self.assert_validation_fails(artifact, "runtimeOptions contract drifted")

        with tempfile.TemporaryDirectory() as temporary:
            artifact = self.create_artifact(Path(temporary))
            runtime = self.load_runtime_config(artifact)
            runtime["unexpected"] = {}
            self.write_runtime_config(artifact, runtime)
            self.assert_validation_fails(artifact, "top-level contract drifted")

    def test_rejects_runtime_config_tfm_and_framework_drift(self) -> None:
        mutations = {
            "tfm": lambda runtime: runtime["runtimeOptions"].__setitem__("tfm", "net9.0"),
            "framework name": lambda runtime: runtime["runtimeOptions"]["framework"].__setitem__(
                "name", "Microsoft.AspNetCore.App"
            ),
            "framework version": lambda runtime: runtime["runtimeOptions"]["framework"].__setitem__(
                "version", "10.0.1"
            ),
            "framework extra": lambda runtime: runtime["runtimeOptions"]["framework"].__setitem__(
                "rollForward", "LatestPatch"
            ),
        }
        for label, mutate in mutations.items():
            with self.subTest(label=label), tempfile.TemporaryDirectory() as temporary:
                artifact = self.create_artifact(Path(temporary))
                runtime = self.load_runtime_config(artifact)
                mutate(runtime)
                self.write_runtime_config(artifact, runtime)
                self.assert_validation_fails(artifact)

    def test_rejects_runtime_config_property_set_value_and_type_drift(self) -> None:
        property_name = "System.Globalization.Invariant"
        mutations = {
            "true": lambda properties: properties.__setitem__(property_name, True),
            "integer zero": lambda properties: properties.__setitem__(property_name, 0),
            "missing": lambda properties: properties.pop(property_name),
            "additional": lambda properties: properties.__setitem__("Unexpected", False),
        }
        for label, mutate in mutations.items():
            with self.subTest(label=label), tempfile.TemporaryDirectory() as temporary:
                artifact = self.create_artifact(Path(temporary))
                runtime = self.load_runtime_config(artifact)
                mutate(runtime["runtimeOptions"]["configProperties"])
                self.write_runtime_config(artifact, runtime)
                self.assert_validation_fails(artifact)

    def test_enforces_file_count_bound(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            artifact = self.create_artifact(Path(temporary))
            with mock.patch.object(validator, "MAX_FILES", len(validator.REVIEWED_FILES) - 1):
                self.assert_validation_fails(artifact, "more than the bounded")

    def test_enforces_total_byte_bound(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            artifact = self.create_artifact(Path(temporary))
            with mock.patch.object(validator, "MAX_TOTAL_BYTES", 1):
                self.assert_validation_fails(artifact, "exceeds the bounded")


if __name__ == "__main__":
    unittest.main()
