from __future__ import annotations

from collections.abc import Callable
import contextlib
import importlib.util
import io
import json
import os
import stat
import sys
import tempfile
import unittest
from pathlib import Path
from types import ModuleType, SimpleNamespace
from unittest import mock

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
            (b'INSTALL_CAPACITY_HEADROOM_BYTES = 67108864', b'INSTALL_CAPACITY_HEADROOM_BYTES = 0'),
            (b'INSTALL_CAPACITY_HEADROOM_INODES = 32', b'INSTALL_CAPACITY_HEADROOM_INODES = 0'),
            (b'MAX_CAPACITY_INTEGER = 9223372036854775807', b'MAX_CAPACITY_INTEGER = -1'),
            (
                b'CANCELLATION_SIGNAL_NAMES = ("SIGHUP", "SIGINT", "SIGTERM")',
                b'CANCELLATION_SIGNAL_NAMES = ("SIGINT", "SIGTERM")',
            ),
            (b'os.geteuid() != 0', b'False'),
            (b'getattr(os, "O_NOFOLLOW", 0)', b'0'),
            (b'if not _same_identity(target_parent_info, os.fstat(parent_fd)):', b'if False:'),
            (b'_require_install_capacity(parent_fd, members)', b'pass  # capacity admission removed'),
            (
                b'previous_cancellation_handlers = _arm_cancellation_handlers()',
                b'previous_cancellation_handlers = {}  # cancellation guard removed',
            ),
            (
                b'_ignore_cancellation_signals(previous_cancellation_handlers)',
                b'pass  # rollback cancellation guard removed',
            ),
            (b'_rename_noreplace(parent_fd, staging_leaf)', b'os.rename(staging_leaf, TARGET_NAME)'),
            (b'_validate_sealed_tree(staging_path, members)', b'pass  # staging seal verification removed'),
            (b'_validate_sealed_tree(TARGET_PATH, members)', b'pass  # admitted seal verification removed'),
            (b'os.unlink(name, dir_fd=directory_fd)', b'os.unlink(name)'),
            (b'os.rmdir(root_leaf, dir_fd=parent_fd)', b'os.rmdir(root_leaf)'),
            (b'"rollbackOnFailure": True', b'"rollbackOnFailure": False'),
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
            b"failed invocation automatically rolls back only the private staging or admitted tree",
            b"Before creating a staging directory, the installer calls descriptor-relative",
            b"not a filesystem quota, runtime growth allowance",
            b"manual recovery rather than",
            b"synchronously writes and flushes it",
            b"stdout write or flush exception therefore enters that rollback before commit",
            b"receipt bytes alone are not durable install\nevidence",
            b"HUP, INT and TERM are converted to a typed installation failure",
            b"ignores those signals before identity-bound rollback",
            b"cannot recover from SIGKILL, host power loss",
            b"`\"rollbackOnFailure\":true`",
            b"live production acceptance pending",
        )
        for fragment in fragments:
            with self.subTest(fragment=fragment):
                self.assertGreaterEqual(self.readme.count(fragment), 1)
                with self.assertRaises(self.policy.ContractError):
                    self.validate(readme=self.readme.replace(fragment, b"removed"))

    def test_removal_policy_rejects_unbound_or_path_based_cleanup(self) -> None:
        installer_text = self.installer.decode("utf-8")
        self.policy.require_identity_bound_removals(installer_text)
        mutations = (
            (
                "os.unlink(name, dir_fd=directory_fd)",
                "os.unlink(name)",
            ),
            (
                "os.rmdir(root_leaf, dir_fd=parent_fd)",
                "Path(root_leaf).rmdir()",
            ),
        )
        for before, after in mutations:
            with self.subTest(before=before):
                self.assertEqual(1, installer_text.count(before))
                with self.assertRaises(self.policy.ContractError):
                    self.policy.require_identity_bound_removals(installer_text.replace(before, after, 1))

    def test_directory_mode_drift_is_not_treated_as_the_same_rollback_state(self) -> None:
        baseline = SimpleNamespace(
            st_dev=1, st_ino=2, st_mode=stat.S_IFDIR | 0o555, st_uid=0, st_gid=0
        )
        changed = SimpleNamespace(**vars(baseline))
        changed.st_mode = stat.S_IFDIR | 0o700
        self.assertTrue(self.installer_module._same_node_identity(baseline, changed))
        self.assertFalse(self.installer_module._same_directory_state(baseline, changed))
        self.assertFalse(
            self.installer_module._same_rollback_scan((baseline, {}), (changed, {}))
        )

    def test_descriptor_close_error_is_non_throwing_for_one_shot_cleanup(self) -> None:
        with mock.patch.object(self.installer_module.os, "close", side_effect=OSError("close failed")):
            self.installer_module._close_descriptor_noexcept(123)

    def test_cli_emits_no_success_receipt_when_rollback_is_incomplete(self) -> None:
        args = [
            "--manifest", "/manifest.json",
            "--artifact-root", "/artifact",
            "--release-validator", "/validator.py",
            "--expected-manifest-sha256", "1" * 64,
            "--expected-source-sha", "2" * 40,
            "--expected-change-id", "change-1",
            "--approved-sequence", "1",
            "--approved-rollback", "clean-stop:0",
            "--validation-time", "2026-09-23T00:00:00Z",
        ]
        stdout = io.StringIO()
        stderr = io.StringIO()
        failure = self.installer_module.InstallError(
            "application installation failed closed with incomplete automatic rollback; manual recovery is required"
        )
        with mock.patch.object(self.installer_module, "install", side_effect=failure):
            with contextlib.redirect_stdout(stdout), contextlib.redirect_stderr(stderr):
                self.assertEqual(1, self.installer_module.main(args))
        self.assertEqual("", stdout.getvalue())
        self.assertIn("manual recovery is required", stderr.getvalue())

    def _exercise_receipt_publication_failure(
        self,
        publish_receipt: Callable[[dict[str, object]], None],
    ) -> tuple[BaseException, list[str], mock.Mock, mock.Mock]:
        args = SimpleNamespace(
            manifest=Path("/manifest.json"),
            artifact_root=Path("/artifact"),
            release_validator=Path("/validator.py"),
            expected_manifest_sha256="1" * 64,
            expected_source_sha="2" * 40,
            expected_change_id="change-1",
            approved_sequence=1,
            approved_rollback="clean-stop:0",
            validation_time="2026-09-23T00:00:00Z",
        )
        members = [{"path": "CodingAgent.Api.dll", "size": 1, "sha256": "3" * 64}]
        source_receipt = {
            "memberTreeSha256": "4" * 64,
            "writerArtifactSha256": "5" * 64,
            "members": members,
        }
        identity = SimpleNamespace(st_dev=1, st_ino=2, st_mode=stat.S_IFDIR | 0o555, st_uid=0, st_gid=0)
        events: list[str] = []
        previous_handlers = {1: object()}

        def publish(receipt: dict[str, object]) -> None:
            events.append("publish")
            publish_receipt(receipt)

        publisher = mock.Mock(side_effect=publish)
        with contextlib.ExitStack() as stack:
            stack.enter_context(mock.patch.object(self.installer_module.sys, "platform", "linux"))
            stack.enter_context(mock.patch.object(self.installer_module.os, "geteuid", return_value=0, create=True))
            stack.enter_context(mock.patch.object(self.installer_module.os, "O_DIRECTORY", 0, create=True))
            stack.enter_context(mock.patch.object(self.installer_module.os, "umask"))
            stack.enter_context(mock.patch.object(
                self.installer_module,
                "_arm_cancellation_handlers",
                side_effect=lambda: events.append("arm") or previous_handlers,
            ))
            stack.enter_context(mock.patch.object(
                self.installer_module,
                "_ignore_cancellation_signals",
                side_effect=lambda _handlers: events.append("ignore"),
            ))
            stack.enter_context(mock.patch.object(
                self.installer_module,
                "_restore_cancellation_handlers",
                side_effect=lambda _handlers: events.append("restore"),
            ))
            stack.enter_context(mock.patch.object(
                self.installer_module, "_safe_root_owned_directory", return_value=identity
            ))
            stack.enter_context(mock.patch.object(
                self.installer_module, "_read_root_owned_regular", return_value=(b"{}", identity)
            ))
            stack.enter_context(mock.patch.object(self.installer_module, "_require_digest"))
            stack.enter_context(mock.patch.object(
                self.installer_module, "_manifest_members", return_value=members
            ))
            stack.enter_context(mock.patch.object(
                self.installer_module, "_load_release_validator", return_value=object()
            ))
            stack.enter_context(mock.patch.object(
                self.installer_module, "_validate_release", return_value=source_receipt
            ))
            stack.enter_context(mock.patch.object(self.installer_module.os, "open", side_effect=(10, 11)))
            stack.enter_context(mock.patch.object(self.installer_module.os, "fstat", return_value=identity))
            stack.enter_context(mock.patch.object(self.installer_module, "_same_identity", return_value=True))
            stack.enter_context(mock.patch.object(self.installer_module, "_require_fixed_parent_identity"))
            stack.enter_context(mock.patch.object(self.installer_module, "_target_absent"))
            stack.enter_context(mock.patch.object(self.installer_module, "_require_install_capacity"))
            stack.enter_context(mock.patch.object(
                self.installer_module.tempfile,
                "mkdtemp",
                return_value="/opt/coding-agent/.app-install.receipt",
            ))
            stack.enter_context(mock.patch.object(
                self.installer_module, "_open_directory_at", return_value=12
            ))
            stack.enter_context(mock.patch.object(self.installer_module, "_require_created_root_identity"))
            stack.enter_context(mock.patch.object(self.installer_module, "_copy_member"))
            stack.enter_context(mock.patch.object(self.installer_module, "_seal_directories"))
            stack.enter_context(mock.patch.object(self.installer_module, "_validate_sealed_tree"))
            stack.enter_context(mock.patch.object(self.installer_module, "_rename_noreplace"))
            stack.enter_context(mock.patch.object(self.installer_module.os, "fsync"))
            rollback = stack.enter_context(mock.patch.object(
                self.installer_module,
                "_rollback_created_tree",
                side_effect=lambda *_args, **_kwargs: events.append("rollback") or "app",
            ))
            stack.enter_context(mock.patch.object(self.installer_module, "_close_descriptor_noexcept"))

            with self.assertRaises(BaseException) as raised:
                self.installer_module.install(args, publisher)

        return raised.exception, events, publisher, rollback

    def test_receipt_publication_failure_rolls_back_before_commit(self) -> None:
        def reject_receipt(_receipt: dict[str, object]) -> None:
            raise BrokenPipeError("receipt sink closed")

        error, events, publisher, rollback = self._exercise_receipt_publication_failure(
            reject_receipt
        )

        self.assertIsInstance(error, BrokenPipeError)
        self.assertRegex(str(error), "receipt sink closed")
        publisher.assert_called_once()
        rollback.assert_called_once()
        self.assertEqual(["arm", "publish", "ignore", "rollback", "restore"], events)

    def test_sigterm_during_receipt_publication_guards_rollback_and_restores_handlers(self) -> None:
        def cancel_receipt(_receipt: dict[str, object]) -> None:
            self.installer_module._raise_install_cancellation(
                self.installer_module.signal.SIGTERM,
                None,
            )

        error, events, publisher, rollback = self._exercise_receipt_publication_failure(
            cancel_receipt
        )

        self.assertIsInstance(error, self.installer_module.InstallCancelled)
        self.assertRegex(str(error), "SIGTERM")
        publisher.assert_called_once()
        rollback.assert_called_once()
        self.assertEqual(["arm", "publish", "ignore", "rollback", "restore"], events)

    def test_receipt_publication_is_flushed_inside_transaction_before_commit(self) -> None:
        installer = self.installer.decode("utf-8")
        self.assertIn("publish_receipt: Callable[[dict[str, Any]], None]", installer)
        publication = installer.index("publish_receipt(receipt)")
        committed = installer.index("install_committed = True", publication)
        self.assertLess(publication, committed)
        self.assertIn("print(json.dumps(receipt, sort_keys=True, separators=(\",\", \":\")), flush=True)", installer)

    def test_cancellation_signals_remain_armed_through_receipt_and_guard_rollback(self) -> None:
        installer = self.installer.decode("utf-8")
        for fragment in (
            'CANCELLATION_SIGNAL_NAMES = ("SIGHUP", "SIGINT", "SIGTERM")',
            "previous_cancellation_handlers = _arm_cancellation_handlers()",
            "_ignore_cancellation_signals(previous_cancellation_handlers)",
            "_restore_cancellation_handlers(previous_cancellation_handlers)",
        ):
            with self.subTest(fragment=fragment):
                self.assertIn(fragment, installer)

        arm = installer.index("previous_cancellation_handlers = _arm_cancellation_handlers()")
        staging = installer.index("staging_path = Path(tempfile.mkdtemp", arm)
        publication = installer.index("publish_receipt(receipt)", staging)
        restore = installer.index("_restore_cancellation_handlers(previous_cancellation_handlers)", publication)
        commit = installer.index("install_committed = True", restore)
        cancellation_guard = installer.index("_ignore_cancellation_signals(previous_cancellation_handlers)")
        rollback = installer.index("_rollback_created_tree(", cancellation_guard)
        self.assertLess(arm, staging)
        self.assertLess(publication, restore)
        self.assertLess(restore, commit)
        self.assertLess(cancellation_guard, rollback)
        finalizer = installer.index("cancellation_restore_error: BaseException | None = None")
        close_descriptors = installer.index("_close_descriptor_noexcept(staging_root_fd)", finalizer)
        report_restore_failure = installer.index("if cancellation_restore_error is not None:", close_descriptors)
        self.assertLess(finalizer, close_descriptors)
        self.assertLess(close_descriptors, report_restore_failure)

    def test_sigterm_maps_to_typed_install_cancellation(self) -> None:
        with self.assertRaisesRegex(self.installer_module.InstallCancelled, "SIGTERM"):
            self.installer_module._raise_install_cancellation(
                self.installer_module.signal.SIGTERM,
                None,
            )

    def test_fixed_target_is_not_cli_configurable(self) -> None:
        parser = self.installer_module.build_parser()
        destinations = {action.dest for action in parser._actions}
        self.assertNotIn("target", destinations)
        self.assertNotIn("target_parent", destinations)
        self.assertEqual(Path("/opt/coding-agent/app"), self.installer_module.TARGET_PATH)

    # The local bundle shares only byte-identical published dependencies with the
    # API. Each operator entrypoint still needs its own deps/runtime descriptors.
    OPERATOR_PAYLOAD_MEMBERS = (
        "CodingAgent.DeveloperSessionCleanupPreflight.deps.json",
        "CodingAgent.DeveloperSessionCleanupPreflight.dll",
        "CodingAgent.DeveloperSessionCleanupPreflight.runtimeconfig.json",
        "CodingAgent.DeveloperSessionResultPreflight.deps.json",
        "CodingAgent.DeveloperSessionResultPreflight.dll",
        "CodingAgent.DeveloperSessionResultPreflight.runtimeconfig.json",
        "CodingAgent.ReplayContractPreflight.deps.json",
        "CodingAgent.ReplayContractPreflight.dll",
        "CodingAgent.ReplayContractPreflight.runtimeconfig.json",
        "CodingAgent.SourceIdentityPreflight.deps.json",
        "CodingAgent.SourceIdentityPreflight.dll",
        "CodingAgent.SourceIdentityPreflight.runtimeconfig.json",
        "migrations/sql-server-schema.sql",
        "operator-tools/materialize-operator-tls.sh",
        "replay-contract-manifests/coding-agent-worker-v1.json",
    )

    def operator_payload_inventory(self) -> list[dict[str, object]]:
        return [
            {"path": path, "size": 1, "sha256": "1" * 64}
            for path in sorted(set(self.installer_module.REQUIRED_MEMBERS)
                               | set(self.OPERATOR_PAYLOAD_MEMBERS))
        ]

    def test_required_inventory_includes_operator_payload(self) -> None:
        self.assertTrue(set(self.OPERATOR_PAYLOAD_MEMBERS).issubset(
            self.installer_module.REQUIRED_MEMBERS))

    def test_missing_operator_payload_is_rejected(self) -> None:
        for path in self.OPERATOR_PAYLOAD_MEMBERS:
            with self.subTest(path=path):
                members = [item for item in self.operator_payload_inventory() if item["path"] != path]
                raw = json.dumps({"members": members}, separators=(",", ":")).encode("utf-8")
                with self.assertRaisesRegex(self.installer_module.InstallError,
                                            "missing required runtime members"):
                    self.installer_module._manifest_members(raw)

    def test_empty_operator_payload_is_rejected(self) -> None:
        for path in self.OPERATOR_PAYLOAD_MEMBERS:
            with self.subTest(path=path):
                members = self.operator_payload_inventory()
                next(item for item in members if item["path"] == path)["size"] = 0
                raw = json.dumps({"members": members}, separators=(",", ":")).encode("utf-8")
                with self.assertRaisesRegex(self.installer_module.InstallError, "must not be empty"):
                    self.installer_module._manifest_members(raw)

    def test_complete_operator_payload_inventory_is_accepted(self) -> None:
        members = self.operator_payload_inventory()
        raw = json.dumps({"members": members}, separators=(",", ":")).encode("utf-8")
        self.assertEqual(members, self.installer_module._manifest_members(raw))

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

    def test_pre_mutation_capacity_admission_uses_parent_descriptor_and_exact_headroom(self) -> None:
        fragment_bytes = 4096
        members = [
            {"path": "CodingAgent.Api.dll", "size": 1, "sha256": "1" * 64},
            {"path": "wwwroot/index.html", "size": fragment_bytes + 1, "sha256": "2" * 64},
        ]
        expected_fragments = (
            3
            + self.installer_module.INSTALL_CAPACITY_HEADROOM_BYTES // fragment_bytes
        )
        expected_inodes = 4 + self.installer_module.INSTALL_CAPACITY_HEADROOM_INODES
        filesystem = SimpleNamespace(
            f_frsize=fragment_bytes,
            f_bavail=expected_fragments,
            f_favail=expected_inodes,
        )

        with mock.patch.object(self.installer_module.os, "fstatvfs", return_value=filesystem, create=True) as inspect:
            self.installer_module._require_install_capacity(91, members)

        inspect.assert_called_once_with(91)
        self.assertEqual(
            (expected_fragments, expected_inodes),
            self.installer_module._required_install_capacity(members, fragment_bytes),
        )

    def test_pre_mutation_capacity_admission_rejects_insufficient_bytes_or_inodes(self) -> None:
        fragment_bytes = 4096
        members = [
            {"path": "CodingAgent.Api.dll", "size": 1, "sha256": "1" * 64},
            {"path": "wwwroot/index.html", "size": fragment_bytes + 1, "sha256": "2" * 64},
        ]
        required_fragments, required_inodes = self.installer_module._required_install_capacity(
            members, fragment_bytes
        )
        cases = (
            (
                SimpleNamespace(
                    f_frsize=fragment_bytes,
                    f_bavail=required_fragments - 1,
                    f_favail=required_inodes,
                ),
                "insufficient free byte capacity",
            ),
            (
                SimpleNamespace(
                    f_frsize=fragment_bytes,
                    f_bavail=required_fragments,
                    f_favail=required_inodes - 1,
                ),
                "insufficient free inode capacity",
            ),
        )
        for filesystem, message in cases:
            with self.subTest(message=message):
                with mock.patch.object(self.installer_module.os, "fstatvfs", return_value=filesystem, create=True):
                    with self.assertRaisesRegex(self.installer_module.InstallError, message):
                        self.installer_module._require_install_capacity(92, members)

    def test_pre_mutation_capacity_admission_rejects_invalid_filesystem_counters(self) -> None:
        members = [{"path": "CodingAgent.Api.dll", "size": 1, "sha256": "1" * 64}]
        cases = (
            (SimpleNamespace(f_frsize=0, f_bavail=100, f_favail=100), "fragment size"),
            (SimpleNamespace(f_frsize=True, f_bavail=100, f_favail=100), "fragment size"),
            (SimpleNamespace(f_frsize=4096, f_bavail=-1, f_favail=100), "available fragment count"),
            (
                SimpleNamespace(
                    f_frsize=4096,
                    f_bavail=self.installer_module.MAX_CAPACITY_INTEGER + 1,
                    f_favail=100,
                ),
                "available fragment count",
            ),
            (SimpleNamespace(f_frsize=4096, f_bavail=100, f_favail="100"), "available inode count"),
        )
        for filesystem, message in cases:
            with self.subTest(message=message):
                with mock.patch.object(self.installer_module.os, "fstatvfs", return_value=filesystem, create=True):
                    with self.assertRaisesRegex(self.installer_module.InstallError, message):
                        self.installer_module._require_install_capacity(93, members)

        oversized = [{"path": "CodingAgent.Api.dll", "size": self.installer_module.MAX_CAPACITY_INTEGER + 1,
                      "sha256": "1" * 64}]
        with self.assertRaisesRegex(self.installer_module.InstallError, "manifest member size"):
            self.installer_module._required_install_capacity(oversized, 4096)
        at_limit = [{"path": "CodingAgent.Api.dll", "size": self.installer_module.MAX_CAPACITY_INTEGER,
                     "sha256": "1" * 64}]
        with self.assertRaisesRegex(self.installer_module.InstallError, "bounded install-capacity contract"):
            self.installer_module._required_install_capacity(at_limit, 1)

    def test_capacity_admission_source_precedes_staging_creation(self) -> None:
        installer = self.installer.decode("utf-8")
        capacity = installer.index("_require_install_capacity(parent_fd, members)")
        staging = installer.index(
            "staging_path = Path(tempfile.mkdtemp(prefix=STAGING_PREFIX, dir=TARGET_PARENT))"
        )
        self.assertLess(capacity, staging)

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


@unittest.skipUnless(
    sys.platform == "linux" and hasattr(os, "geteuid") and os.geteuid() == 0,
    "descriptor-relative rollback runtime tests require Linux root",
)
class LocalAppRollbackRuntimeTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls) -> None:
        cls.installer_module = load_module("coding_agent_local_app_installer_rollback_runtime", INSTALLER)

    def setUp(self) -> None:
        self.temporary = tempfile.TemporaryDirectory(prefix="coding-agent-app-rollback-")
        self.parent = Path(self.temporary.name)
        self.parent.chmod(0o700)
        self.original_parent = self.installer_module.TARGET_PARENT
        self.original_path = self.installer_module.TARGET_PATH
        self.installer_module.TARGET_PARENT = self.parent
        self.installer_module.TARGET_PATH = self.parent / self.installer_module.TARGET_NAME
        self.members = (
            {"path": "CodingAgent.Api.dll", "size": 1, "sha256": "1" * 64},
            {"path": "wwwroot/index.html", "size": 1, "sha256": "2" * 64},
        )

    def tearDown(self) -> None:
        self.installer_module.TARGET_PARENT = self.original_parent
        self.installer_module.TARGET_PATH = self.original_path
        self.temporary.cleanup()

    def _open_parent(self) -> tuple[int, os.stat_result]:
        flags = os.O_RDONLY | os.O_DIRECTORY | getattr(os, "O_CLOEXEC", 0) | getattr(os, "O_NOFOLLOW", 0)
        descriptor = os.open(self.parent, flags)
        return descriptor, os.fstat(descriptor)

    def _create_tree(self, leaf: str, paths: tuple[str, ...], *, sealed: bool) -> tuple[int, os.stat_result]:
        root = self.parent / leaf
        root.mkdir(mode=0o700)
        for relative in paths:
            path = root / relative
            path.parent.mkdir(mode=0o700, parents=True, exist_ok=True)
            path.write_bytes(b"x")
            path.chmod(0o444 if sealed else 0o400)
        if sealed:
            directories = [item for item in root.rglob("*") if item.is_dir()]
            for directory in sorted(directories, key=lambda item: len(item.parts), reverse=True):
                directory.chmod(0o555)
            root.chmod(0o555)
        flags = os.O_RDONLY | os.O_DIRECTORY | getattr(os, "O_CLOEXEC", 0) | getattr(os, "O_NOFOLLOW", 0)
        descriptor = os.open(root, flags)
        return descriptor, os.fstat(descriptor)

    def test_partial_staging_tree_is_removed(self) -> None:
        leaf = ".app-install.partial"
        parent_fd, parent_identity = self._open_parent()
        root_fd, root_identity = self._create_tree(leaf, ("CodingAgent.Api.dll",), sealed=False)
        try:
            removed = self.installer_module._rollback_created_tree(
                parent_fd, leaf, root_fd, root_identity, parent_identity, self.members
            )
            self.assertEqual(leaf, removed)
            self.assertFalse((self.parent / leaf).exists())
        finally:
            os.close(root_fd)
            os.close(parent_fd)

    def test_complete_admitted_tree_is_removed(self) -> None:
        leaf = self.installer_module.TARGET_NAME
        staging_leaf = ".app-install.admitted"
        parent_fd, parent_identity = self._open_parent()
        root_fd, root_identity = self._create_tree(
            leaf, tuple(str(member["path"]) for member in self.members), sealed=True
        )
        try:
            removed = self.installer_module._rollback_created_tree(
                parent_fd, staging_leaf, root_fd, root_identity, parent_identity, self.members
            )
            self.assertEqual(leaf, removed)
            self.assertFalse((self.parent / leaf).exists())
        finally:
            os.close(root_fd)
            os.close(parent_fd)

    def test_root_mode_drift_before_delete_preserves_all_members(self) -> None:
        leaf = ".app-install.delete-mode-drift"
        parent_fd, _ = self._open_parent()
        root_fd, root_identity = self._create_tree(leaf, ("CodingAgent.Api.dll",), sealed=False)
        observed_root, observed_entries = self.installer_module._scan_rollback_tree(
            root_fd, self.members, require_complete=False
        )
        (self.parent / leaf).chmod(0o555)
        try:
            with self.assertRaisesRegex(self.installer_module.InstallError, "mode drifted"):
                self.installer_module._delete_verified_rollback_tree(
                    parent_fd, leaf, root_fd, root_identity, observed_root, observed_entries
                )
            self.assertTrue((self.parent / leaf / "CodingAgent.Api.dll").is_file())
        finally:
            os.close(root_fd)
            os.close(parent_fd)

    def test_root_mode_drift_between_scans_preserves_tree(self) -> None:
        leaf = ".app-install.mode-drift"
        parent_fd, parent_identity = self._open_parent()
        root_fd, root_identity = self._create_tree(leaf, ("CodingAgent.Api.dll",), sealed=False)
        original_scan = self.installer_module._scan_rollback_tree
        calls = 0

        def scan_then_drift(*args, **kwargs):
            nonlocal calls
            result = original_scan(*args, **kwargs)
            calls += 1
            if calls == 1:
                (self.parent / leaf).chmod(0o555)
            return result

        try:
            with mock.patch.object(
                self.installer_module, "_scan_rollback_tree", side_effect=scan_then_drift
            ):
                with self.assertRaisesRegex(self.installer_module.InstallError, "drifted"):
                    self.installer_module._rollback_created_tree(
                        parent_fd, leaf, root_fd, root_identity, parent_identity, self.members
                    )
            self.assertTrue((self.parent / leaf / "CodingAgent.Api.dll").is_file())
        finally:
            os.close(root_fd)
            os.close(parent_fd)

    def test_identity_drift_preserves_replacement_and_original(self) -> None:
        leaf = ".app-install.drift"
        parent_fd, parent_identity = self._open_parent()
        root_fd, root_identity = self._create_tree(leaf, ("CodingAgent.Api.dll",), sealed=False)
        detached = self.parent / ".app-install.detached"
        (self.parent / leaf).rename(detached)
        replacement = self.parent / leaf
        replacement.mkdir(mode=0o700)
        (replacement / "CodingAgent.Api.dll").write_bytes(b"replacement")
        (replacement / "CodingAgent.Api.dll").chmod(0o400)
        try:
            with self.assertRaisesRegex(self.installer_module.InstallError, "identity drifted or became ambiguous"):
                self.installer_module._rollback_created_tree(
                    parent_fd, leaf, root_fd, root_identity, parent_identity, self.members
                )
            self.assertTrue(detached.is_dir())
            self.assertTrue(replacement.is_dir())
        finally:
            os.close(root_fd)
            os.close(parent_fd)

    def test_linked_entry_is_preserved_without_partial_deletion(self) -> None:
        leaf = ".app-install.linked"
        parent_fd, parent_identity = self._open_parent()
        root_fd, root_identity = self._create_tree(leaf, ("CodingAgent.Api.dll",), sealed=False)
        outside = self.parent / "outside.txt"
        outside.write_bytes(b"outside")
        linked = self.parent / leaf / "wwwroot"
        linked.symlink_to(outside)
        try:
            with self.assertRaisesRegex(self.installer_module.InstallError, "linked or special"):
                self.installer_module._rollback_created_tree(
                    parent_fd, leaf, root_fd, root_identity, parent_identity, self.members
                )
            self.assertTrue((self.parent / leaf / "CodingAgent.Api.dll").is_file())
            self.assertTrue(linked.is_symlink())
            self.assertEqual(b"outside", outside.read_bytes())
        finally:
            os.close(root_fd)
            os.close(parent_fd)

    def test_success_identity_check_retains_admitted_target(self) -> None:
        leaf = self.installer_module.TARGET_NAME
        staging_leaf = ".app-install.success"
        parent_fd, _ = self._open_parent()
        root_fd, root_identity = self._create_tree(
            leaf, tuple(str(member["path"]) for member in self.members), sealed=True
        )
        try:
            self.installer_module._require_created_root_identity(
                parent_fd, leaf, staging_leaf, root_fd, root_identity
            )
            self.assertTrue((self.parent / leaf / "CodingAgent.Api.dll").is_file())
            self.assertTrue((self.parent / leaf / "wwwroot/index.html").is_file())
        finally:
            os.close(root_fd)
            os.close(parent_fd)


if __name__ == "__main__":
    unittest.main()
