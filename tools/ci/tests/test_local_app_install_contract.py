from __future__ import annotations

import importlib.util
import json
import stat
import sys
import unittest
from pathlib import Path
from types import ModuleType, SimpleNamespace

ROOT = Path(__file__).resolve().parents[3]
VALIDATOR = ROOT / "tools/ci/validate_local_app_install_contract.py"
INSTALLER = ROOT / "tools/ci/install_local_app_bundle.py"
RELEASE_VALIDATOR = ROOT / "tools/ci/validate_local_native_release.py"
RELEASE_SCHEMA = ROOT / "tools/ci/local-native-release-v1.schema.json"
README = ROOT / "deploy/local-systemd/README.md"


def load_module(name: str, path: Path) -> ModuleType:
    spec = importlib.util.spec_from_file_location(name, path)
    if spec is None or spec.loader is None:
        raise RuntimeError(f"Cannot load {path}")
    module = importlib.util.module_from_spec(spec)
    sys.modules[name] = module
    spec.loader.exec_module(module)
    return module


class LocalAppInstallContractTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls) -> None:
        cls.policy = load_module("coding_agent_local_app_install_contract", VALIDATOR)
        cls.installer_module = load_module("coding_agent_local_app_installer", INSTALLER)
        cls.installer = INSTALLER.read_bytes()
        cls.release_validator = RELEASE_VALIDATOR.read_bytes()
        cls.release_schema = RELEASE_SCHEMA.read_bytes()
        cls.readme = README.read_bytes()

    def validate(self, installer=None, release_validator=None, release_schema=None, readme=None) -> None:
        self.policy.validate_install_contract(
            self.installer if installer is None else installer,
            self.release_validator if release_validator is None else release_validator,
            self.release_schema if release_schema is None else release_schema,
            self.readme if readme is None else readme,
        )

    def test_repository_install_contract(self) -> None:
        self.policy.validate_repository(ROOT)

    def test_installer_contract(self) -> None:
        self.validate()

    def test_rejects_release_validator_or_schema_binding_drift(self) -> None:
        changed_validator = self.release_validator.replace(
            b'MAX_MANIFEST_BYTES = 2 * 1024 * 1024',
            b'MAX_MANIFEST_BYTES = 2 * 1024 * 1024 + 1',
        )
        self.assertNotEqual(changed_validator, self.release_validator)
        with self.assertRaises(self.policy.ContractError):
            self.validate(release_validator=changed_validator)

        changed_schema = self.release_schema.replace(
            b'"title":"Coding Agent local native release manifest v1"',
            b'"title":"Coding Agent local native release manifest v2"',
        )
        self.assertNotEqual(changed_schema, self.release_schema)
        with self.assertRaises(self.policy.ContractError):
            self.validate(release_schema=changed_schema)

    def test_rejects_weakened_or_side_effect_expanded_installer(self) -> None:
        mutations = (
            (b'TARGET_PARENT = Path("/opt/coding-agent")', b'TARGET_PARENT = Path("/tmp")'),
            (b'RENAME_NOREPLACE = 1', b'RENAME_NOREPLACE = 0'),
            (b'os.geteuid() != 0', b'False'),
            (b'getattr(os, "O_NOFOLLOW", 0)', b'0'),
            (b'if not _same_identity(target_parent_info, os.fstat(parent_fd)):', b'if False:'),
            (b'_rename_noreplace(parent_fd, staging_leaf)', b'os.rename(staging_leaf, TARGET_NAME)'),
            (b'_validate_sealed_tree(staging_path, members)', b'pass  # staging seal verification removed'),
            (b'_validate_sealed_tree(TARGET_PATH, members)', b'pass  # admitted seal verification removed'),
            (b'"serviceMutation": "none"', b'"serviceMutation": "enable-now"'),
            (b'"liveProductionAcceptance": "pending"', b'"liveProductionAcceptance": "accepted"'),
        )
        for before, after in mutations:
            with self.subTest(before=before):
                self.assertGreaterEqual(self.installer.count(before), 1)
                with self.assertRaises(self.policy.ContractError):
                    self.validate(installer=self.installer.replace(before, after, 1))

    def test_rejects_documentation_boundary_removal(self) -> None:
        fragments = (
            b"The application bundle installer has not been executed on the Guest.",
            b"Linux `renameat2(RENAME_NOREPLACE)`",
            b"live production acceptance pending",
        )
        for fragment in fragments:
            with self.subTest(fragment=fragment):
                self.assertEqual(1, self.readme.count(fragment))
                with self.assertRaises(self.policy.ContractError):
                    self.validate(readme=self.readme.replace(fragment, b"removed", 1))

    def test_fixed_target_is_not_cli_configurable(self) -> None:
        parser = self.installer_module.build_parser()
        destinations = {action.dest for action in parser._actions}
        self.assertNotIn("target", destinations)
        self.assertNotIn("target_parent", destinations)
        self.assertEqual(Path("/opt/coding-agent/app"), self.installer_module.TARGET_PATH)

    def test_manifest_member_policy_requires_runtime_and_console_assets(self) -> None:
        members = [
            {"path": path, "size": 1, "sha256": "1" * 64}
            for path in self.installer_module.REQUIRED_MEMBERS
        ]
        raw = json.dumps({"members": members}, separators=(",", ":")).encode("utf-8")
        self.assertEqual(members, self.installer_module._manifest_members(raw))

        missing = json.loads(raw)
        missing["members"].pop()
        with self.assertRaisesRegex(self.installer_module.InstallError, "missing required runtime members"):
            self.installer_module._manifest_members(
                json.dumps(missing, separators=(",", ":")).encode("utf-8")
            )

        empty = json.loads(raw)
        empty["members"][0]["size"] = 0
        with self.assertRaisesRegex(self.installer_module.InstallError, "must not be empty"):
            self.installer_module._manifest_members(
                json.dumps(empty, separators=(",", ":")).encode("utf-8")
            )

    def test_sealed_inventory_requires_exact_manifest_shape(self) -> None:
        expected_files = {
            "CodingAgent.Api.dll": {"path": "CodingAgent.Api.dll", "size": 1, "sha256": "1" * 64},
            "wwwroot/index.html": {"path": "wwwroot/index.html", "size": 1, "sha256": "2" * 64},
        }
        expected_directories = {"", "wwwroot"}
        self.assertEqual(
            expected_directories,
            self.installer_module._expected_sealed_directories(list(expected_files.values())),
        )
        self.installer_module._require_sealed_inventory(
            set(expected_directories), set(expected_files), expected_directories, expected_files
        )
        for observed_directories, observed_files in (
            ({""}, set(expected_files)),
            (set(expected_directories), {"CodingAgent.Api.dll"}),
            (set(expected_directories) | {"extra"}, set(expected_files)),
            (set(expected_directories), set(expected_files) | {"extra.txt"}),
        ):
            with self.subTest(directories=observed_directories, files=observed_files):
                with self.assertRaises(self.installer_module.InstallError):
                    self.installer_module._require_sealed_inventory(
                        observed_directories, observed_files, expected_directories, expected_files
                    )

    def test_sealed_entry_requires_root_ownership_exact_mode_and_single_link(self) -> None:
        regular = SimpleNamespace(
            st_mode=stat.S_IFREG | 0o444, st_uid=0, st_gid=0, st_nlink=1, st_file_attributes=0
        )
        directory = SimpleNamespace(
            st_mode=stat.S_IFDIR | 0o555, st_uid=0, st_gid=0, st_nlink=2, st_file_attributes=0
        )
        self.installer_module._require_sealed_entry(regular, "file", expected_mode=0o444, directory=False)
        self.installer_module._require_sealed_entry(directory, "dir", expected_mode=0o555, directory=True)
        mutations = (
            (regular, {"st_uid": 1}),
            (regular, {"st_gid": 1}),
            (regular, {"st_mode": stat.S_IFREG | 0o644}),
            (regular, {"st_nlink": 2}),
            (regular, {"st_mode": stat.S_IFLNK | 0o444}),
            (directory, {"st_mode": stat.S_IFDIR | 0o755}),
        )
        for baseline, changes in mutations:
            changed = SimpleNamespace(**vars(baseline))
            for name, value in changes.items():
                setattr(changed, name, value)
            with self.subTest(changes=changes):
                with self.assertRaises(self.installer_module.InstallError):
                    self.installer_module._require_sealed_entry(
                        changed,
                        "entry",
                        expected_mode=0o555 if baseline is directory else 0o444,
                        directory=baseline is directory,
                    )

    def test_member_path_policy_rejects_traversal_and_noncanonical_forms(self) -> None:
        for value in ("../secret", "/absolute", "a/../b", "a\\b", "./a", ""):
            with self.subTest(value=value):
                with self.assertRaises(self.installer_module.InstallError):
                    self.installer_module._canonical_member_path(value)
        self.assertEqual("wwwroot/index.html", self.installer_module._canonical_member_path("wwwroot/index.html"))

    def test_cli_reports_source_contract_only(self) -> None:
        import contextlib
        import io

        output = io.StringIO()
        with contextlib.redirect_stdout(output):
            self.assertEqual(0, self.policy.main([str(ROOT)]))
        self.assertIn("does not infer Guest installation or runtime state", output.getvalue())


if __name__ == "__main__":
    unittest.main()
