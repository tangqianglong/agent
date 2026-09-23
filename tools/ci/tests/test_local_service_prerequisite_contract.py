from __future__ import annotations

import contextlib
import importlib.util
import io
import os
import shutil
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[3]
VALIDATOR = ROOT / "tools/ci/validate_local_service_prerequisite_contract.py"
INSTALLER = ROOT / "tools/ci/install_local_service_prerequisites.sh"
API_UNIT = ROOT / "deploy/local-systemd/coding-agent-api.service"
WORKER_UNIT = ROOT / "deploy/local-systemd/coding-agent-worker.service"
README = ROOT / "deploy/local-systemd/README.md"
SHELL_LINT = ROOT / "tools/ci/lint_shell_scripts.sh"


def load_policy():
    spec = importlib.util.spec_from_file_location("coding_agent_local_service_prerequisite_contract", VALIDATOR)
    if spec is None or spec.loader is None:
        raise RuntimeError("Cannot load local service prerequisite contract validator")
    module = importlib.util.module_from_spec(spec)
    sys.modules[spec.name] = module
    spec.loader.exec_module(module)
    return module


def find_bash() -> str | None:
    bash = shutil.which("bash")
    if bash is None and os.name == "nt":
        for candidate in (
            Path(os.environ.get("ProgramFiles", r"C:\Program Files")) / "Git/bin/bash.exe",
            Path(os.environ.get("ProgramFiles", r"C:\Program Files")) / "Git/usr/bin/bash.exe",
        ):
            if candidate.is_file():
                return str(candidate)
    return bash


def to_bash_path(path: Path) -> str:
    resolved = path.resolve()
    if os.name != "nt":
        return resolved.as_posix()
    drive = resolved.drive.rstrip(":").lower()
    relative = resolved.as_posix()[len(resolved.drive):].lstrip("/")
    return f"/{drive}/{relative}"


class LocalServicePrerequisiteContractTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls) -> None:
        cls.policy = load_policy()
        cls.installer = INSTALLER.read_bytes()
        cls.api_unit = API_UNIT.read_bytes()
        cls.worker_unit = WORKER_UNIT.read_bytes()
        cls.readme = README.read_bytes()
        cls.shell_lint = SHELL_LINT.read_bytes()

    def validate(self, installer=None, api_unit=None, worker_unit=None, readme=None, shell_lint=None) -> None:
        self.policy.validate_prerequisite_contract(
            self.installer if installer is None else installer,
            self.api_unit if api_unit is None else api_unit,
            self.worker_unit if worker_unit is None else worker_unit,
            self.readme if readme is None else readme,
            self.shell_lint if shell_lint is None else shell_lint,
        )

    def test_repository_prerequisite_contract(self) -> None:
        self.policy.validate_repository(ROOT)

    def test_installer_contract(self) -> None:
        self.validate()

    def test_rejects_unit_binding_drift(self) -> None:
        for label, api_unit, worker_unit in (
            ("api", self.api_unit + b"# drift\n", self.worker_unit),
            ("worker", self.api_unit, self.worker_unit + b"# drift\n"),
        ):
            with self.subTest(label=label):
                with self.assertRaises(self.policy.ContractError):
                    self.validate(api_unit=api_unit, worker_unit=worker_unit)

    def test_rejects_weakened_or_side_effect_expanded_installer(self) -> None:
        mutations = (
            (b'[[ "$(/usr/bin/id -u)" == "0" ]]', b'/usr/bin/true'),
            (b'/usr/sbin/groupadd --system -- "${API_GROUP}"', b'/usr/bin/true'),
            (b'/usr/sbin/useradd --system --gid "${API_GROUP}"', b'/usr/sbin/useradd --gid "${API_GROUP}"'),
            (b'/usr/bin/passwd --lock "${WORKER_USER}" >/dev/null', b'/usr/bin/true'),
            (b'/usr/bin/mkdir --mode=0755 -- "${APP_PARENT}"', b'/usr/bin/install -d "${APP_PARENT}"'),
            (b'require_unit_inert "coding-agent-worker.service"', b'/usr/bin/true'),
            (b'"namespaceMutation":"none"', b'"namespaceMutation":"created"'),
            (b'"liveProductionAcceptance":"pending"', b'"liveProductionAcceptance":"accepted"'),
        )
        for before, after in mutations:
            with self.subTest(before=before):
                expected_count = 2 if before == b'require_unit_inert "coding-agent-worker.service"' else 1
                self.assertEqual(expected_count, self.installer.count(before))
                with self.assertRaises(self.policy.ContractError):
                    self.validate(installer=self.installer.replace(before, after, 1))

    def test_rejects_numeric_nss_collision_check_removal(self) -> None:
        required = b'passwd_by_uid="$(/usr/bin/getent passwd "${uid}")" || fail "numeric UID ${uid} is not resolvable"'
        self.assertEqual(1, self.installer.count(required))
        with self.assertRaisesRegex(self.policy.ContractError, "lost a required fail-closed step"):
            self.validate(installer=self.installer.replace(required, b'/usr/bin/true', 1))

    def test_success_receipt_publication_precedes_commit_and_trap_disable(self) -> None:
        source = self.installer.decode("utf-8", errors="strict")
        publication = source.index(
            'printf \'{"schema":"coding-agent-local-service-prerequisites/v1"'
        )
        commit = source.index("install_committed=1")
        trap_disabled = source.rindex("trap - EXIT")
        self.assertLess(publication, commit)
        self.assertLess(commit, trap_disabled)

    def test_cancellation_signals_keep_rollback_armed_through_receipt(self) -> None:
        source = self.installer.decode("utf-8", errors="strict")
        cleanup_disarm = "  trap - EXIT HUP INT TERM"
        exit_trap = "trap cleanup_on_exit EXIT"
        signal_trap = "trap 'exit 1' HUP INT TERM"
        publication = '"schema":"coding-agent-local-service-prerequisites/v1"'
        commit_and_disarm = "install_committed=1\ntrap - EXIT HUP INT TERM"

        self.assertEqual(1, source.count(cleanup_disarm))
        self.assertEqual(1, source.count(signal_trap))
        self.assertEqual(1, source.count(commit_and_disarm))
        positions = (
            source.index("cleanup_on_exit() {"),
            source.index(cleanup_disarm),
            source.index(exit_trap),
            source.index(signal_trap),
            source.index('/usr/sbin/groupadd --system -- "${API_GROUP}"'),
            source.index(publication),
            source.index(commit_and_disarm),
        )
        self.assertEqual(tuple(sorted(positions)), positions)

    def test_transactional_rollback_is_identity_bound_and_ordered(self) -> None:
        source = self.installer.decode("utf-8", errors="strict")
        unique_fragments = (
            "rollback_created_directory() {",
            "rollback_created_user() {",
            "rollback_created_group() {",
            '[[ "${observed_identity}" == "${expected_identity}" ]]',
            '[[ "${observed_passwd}" == "${expected_passwd}" && "${observed_shadow}" == "${expected_shadow}" ]]',
            '[[ "${observed_group}" == "${expected_group}" ]]',
            'rollback_created_directory "${workspace_root_admitted}" "${WORKSPACE_ROOT}" "${workspace_root_identity}" "Worker workspace root"',
            'rollback_created_directory "${app_parent_admitted}" "${APP_PARENT}" "${app_parent_identity}" "application parent"',
            'rollback_created_user "${worker_user_admitted}" "${WORKER_USER}" "${worker_passwd_binding}" "${worker_shadow_binding}" "${worker_gid_binding}" "Worker user"',
            'rollback_created_user "${api_user_admitted}" "${API_USER}" "${api_passwd_binding}" "${api_shadow_binding}" "${api_gid_binding}" "API user"',
            'rollback_created_group "${worker_group_admitted}" "${WORKER_GROUP}" "${worker_group_binding}" "Worker group"',
            'rollback_created_group "${api_group_admitted}" "${API_GROUP}" "${api_group_binding}" "API group"',
            '"rollbackOnFailure":true',
        )
        for fragment in unique_fragments:
            with self.subTest(fragment=fragment):
                self.assertEqual(1, source.count(fragment))

        ordered_fragments = (
            "trap cleanup_on_exit EXIT",
            '/usr/sbin/groupadd --system -- "${API_GROUP}"',
            "api_group_admitted=1",
            '/usr/sbin/groupadd --system -- "${WORKER_GROUP}"',
            "worker_group_admitted=1",
            '/usr/sbin/useradd --system --gid "${API_GROUP}"',
            "api_user_admitted=1",
            '/usr/sbin/useradd --system --gid "${WORKER_GROUP}"',
            "worker_user_admitted=1",
            '/usr/bin/mkdir --mode=0755 -- "${APP_PARENT}"',
            "app_parent_admitted=1",
            'printf \'{"schema":"coding-agent-local-service-prerequisites/v1"',
            "install_committed=1\ntrap - EXIT",
        )
        positions = [source.index(fragment) for fragment in ordered_fragments]
        self.assertEqual(sorted(positions), positions)

    def test_transactional_directory_rollback_executes_only_for_matching_empty_inode(self) -> None:
        bash = find_bash()
        if bash is None:
            self.fail("Bash is required to execute the rollback contract")

        source = self.installer.decode("utf-8", errors="strict")
        start = source.index("rollback_created_directory() {")
        end = source.index("\n}\n\nrollback_created_user()", start) + 2
        rollback_function = source[start:end]

        def run_rollback(target: Path, identity: str | None = None):
            identity_setup = (
                'IDENTITY="$(/usr/bin/stat --format=\'%d:%i\' -- "$TARGET")"'
                if identity is None else f'IDENTITY="{identity}"'
            )
            command = (
                rollback_function
                + f"\n{identity_setup}"
                + '\nrollback_created_directory 1 "$TARGET" "$IDENTITY" "test directory"'
            )
            return subprocess.run(
                [bash, "-c", command],
                env={**os.environ, "TARGET": str(target)},
                capture_output=True,
                text=True,
                check=False,
            )

        with tempfile.TemporaryDirectory(prefix="coding-agent-prerequisite-rollback-") as temporary:
            root = Path(temporary)
            admitted = root / "admitted"
            admitted.mkdir()
            result = run_rollback(admitted)
            self.assertEqual(0, result.returncode, result.stderr)
            self.assertFalse(admitted.exists())

            drift = root / "drift"
            drift.mkdir()
            result = run_rollback(drift, "0:0")
            self.assertEqual(1, result.returncode)
            self.assertIn("identity drift", result.stderr)
            self.assertTrue(drift.is_dir())

            nonempty = root / "nonempty"
            nonempty.mkdir()
            (nonempty / "unknown").write_bytes(b"preserve")
            result = run_rollback(nonempty)
            self.assertEqual(1, result.returncode)
            self.assertIn("could not remove empty", result.stderr)
            self.assertEqual(b"preserve", (nonempty / "unknown").read_bytes())

    def test_transactional_user_rollback_executes_only_for_matching_local_identity(self) -> None:
        bash = find_bash()
        if bash is None:
            self.fail("Bash is required to execute the rollback contract")

        source = self.installer.decode("utf-8", errors="strict")
        start = source.index("rollback_created_user() {")
        end = source.index("\n}\n\nrollback_created_group()", start) + 2
        rollback_function = source[start:end]
        rollback_function = rollback_function.replace("/usr/bin/getent", 'bash "${MOCK_ROOT}/getent"')
        rollback_function = rollback_function.replace("/usr/bin/id", 'bash "${MOCK_ROOT}/id"')
        rollback_function = rollback_function.replace("/usr/sbin/userdel", 'bash "${MOCK_ROOT}/userdel"')

        passwd_binding = "coding-agent-worker:x:996:987:Coding Agent local Worker:/var/lib/coding-agent/worker:/usr/sbin/nologin"
        shadow_binding = "coding-agent-worker:!:20719::::::"
        gid_binding = "987"

        with tempfile.TemporaryDirectory(prefix="coding-agent-prerequisite-user-rollback-") as temporary:
            root = Path(temporary)
            mock_root = to_bash_path(root)
            (root / "getent").write_text(
                '#!/usr/bin/env bash\nfile="${MOCK_ROOT}/$3"\n[[ -f "${file}" ]] || exit 2\ncat -- "${file}"\n',
                encoding="utf-8",
                newline="\n",
            )
            (root / "id").write_text(
                '#!/usr/bin/env bash\n[[ "$1" == "-G" ]] || exit 64\ncat -- "${MOCK_ROOT}/groups"\n',
                encoding="utf-8",
                newline="\n",
            )
            (root / "userdel").write_text(
                '#!/usr/bin/env bash\nrm -- "${MOCK_ROOT}/passwd" "${MOCK_ROOT}/shadow"\nprintf "%s\\n" "$2" >"${MOCK_ROOT}/userdel-called"\n',
                encoding="utf-8",
                newline="\n",
            )

            def reset(shadow: str = shadow_binding, groups: str = gid_binding) -> None:
                (root / "passwd").write_text(passwd_binding + "\n", encoding="utf-8", newline="\n")
                (root / "shadow").write_text(shadow + "\n", encoding="utf-8", newline="\n")
                (root / "groups").write_text(groups + "\n", encoding="utf-8", newline="\n")
                (root / "userdel-called").unlink(missing_ok=True)

            def run(admitted: int):
                command = (
                    rollback_function
                    + '\nrollback_created_user "$ADMITTED" coding-agent-worker "$EXPECTED_PASSWD" '
                    + '"$EXPECTED_SHADOW" "$EXPECTED_GID" "Worker user"'
                )
                return subprocess.run(
                    [bash, "-c", command],
                    env={
                        **os.environ,
                        "MOCK_ROOT": mock_root,
                        "ADMITTED": str(admitted),
                        "EXPECTED_PASSWD": passwd_binding,
                        "EXPECTED_SHADOW": shadow_binding,
                        "EXPECTED_GID": gid_binding,
                    },
                    capture_output=True,
                    text=True,
                    check=False,
                )

            reset()
            result = run(1)
            self.assertEqual(0, result.returncode, result.stderr)
            self.assertFalse((root / "passwd").exists())
            self.assertFalse((root / "shadow").exists())
            self.assertEqual("coding-agent-worker\n", (root / "userdel-called").read_text(encoding="utf-8"))

            reset(shadow="coding-agent-worker:!!:20719::::::")
            result = run(1)
            self.assertEqual(1, result.returncode)
            self.assertIn("identity drift", result.stderr)
            self.assertTrue((root / "passwd").is_file())
            self.assertFalse((root / "userdel-called").exists())

            reset(groups="987 1000")
            result = run(1)
            self.assertEqual(1, result.returncode)
            self.assertIn("supplementary-group drift", result.stderr)
            self.assertTrue((root / "passwd").is_file())
            self.assertFalse((root / "userdel-called").exists())

            reset()
            result = run(0)
            self.assertEqual(0, result.returncode, result.stderr)
            self.assertTrue((root / "passwd").is_file())
            self.assertFalse((root / "userdel-called").exists())

    def test_transactional_group_rollback_executes_only_for_matching_local_identity(self) -> None:
        bash = find_bash()
        if bash is None:
            self.fail("Bash is required to execute the rollback contract")

        source = self.installer.decode("utf-8", errors="strict")
        start = source.index("rollback_created_group() {")
        end = source.index("\n}\n\ncleanup_on_exit()", start) + 2
        rollback_function = source[start:end]
        rollback_function = rollback_function.replace("/usr/bin/getent", 'bash "${MOCK_ROOT}/getent"')
        rollback_function = rollback_function.replace("/usr/sbin/groupdel", 'bash "${MOCK_ROOT}/groupdel"')
        group_binding = "coding-agent-worker:x:987:"

        with tempfile.TemporaryDirectory(prefix="coding-agent-prerequisite-group-rollback-") as temporary:
            root = Path(temporary)
            mock_root = to_bash_path(root)
            (root / "getent").write_text(
                '#!/usr/bin/env bash\n[[ -f "${MOCK_ROOT}/group" ]] || exit 2\ncat -- "${MOCK_ROOT}/group"\n',
                encoding="utf-8",
                newline="\n",
            )
            (root / "groupdel").write_text(
                '#!/usr/bin/env bash\nrm -- "${MOCK_ROOT}/group"\nprintf "%s\\n" "$2" >"${MOCK_ROOT}/groupdel-called"\n',
                encoding="utf-8",
                newline="\n",
            )

            def reset(group: str = group_binding) -> None:
                (root / "group").write_text(group + "\n", encoding="utf-8", newline="\n")
                (root / "groupdel-called").unlink(missing_ok=True)

            def run():
                command = (
                    rollback_function
                    + '\nrollback_created_group 1 coding-agent-worker "$EXPECTED_GROUP" "Worker group"'
                )
                return subprocess.run(
                    [bash, "-c", command],
                    env={**os.environ, "MOCK_ROOT": mock_root, "EXPECTED_GROUP": group_binding},
                    capture_output=True,
                    text=True,
                    check=False,
                )

            reset()
            result = run()
            self.assertEqual(0, result.returncode, result.stderr)
            self.assertFalse((root / "group").exists())
            self.assertEqual("coding-agent-worker\n", (root / "groupdel-called").read_text(encoding="utf-8"))

            reset(group="coding-agent-worker:x:987:unknown-user")
            result = run()
            self.assertEqual(1, result.returncode)
            self.assertIn("identity drift", result.stderr)
            self.assertTrue((root / "group").is_file())
            self.assertFalse((root / "groupdel-called").exists())

    def test_rejects_shell_gate_or_documentation_removal(self) -> None:
        lint_entry = b'  "tools/ci/install_local_service_prerequisites.sh"\n'
        self.assertEqual(1, self.shell_lint.count(lint_entry))
        with self.assertRaises(self.policy.ContractError):
            self.validate(shell_lint=self.shell_lint.replace(lint_entry, b""))
        command = b"sudo bash tools/ci/install_local_service_prerequisites.sh\n"
        self.assertEqual(1, self.readme.count(command))
        with self.assertRaises(self.policy.ContractError):
            self.validate(readme=self.readme.replace(command, b""))
        for boundary, weakened in (
            (
                b"exact local-files entries must then round-trip uniquely through both name and\nnumeric NSS lookups",
                b"numeric IDs are trusted without NSS checks",
            ),
            (b"does not enable or start either service", b"enables both services"),
        ):
            with self.subTest(boundary=boundary):
                self.assertEqual(1, self.readme.count(boundary))
                with self.assertRaises(self.policy.ContractError):
                    self.validate(readme=self.readme.replace(boundary, weakened))

    def test_cli_reports_source_contract_only(self) -> None:
        output = io.StringIO()
        with contextlib.redirect_stdout(output):
            self.assertEqual(0, self.policy.main([str(ROOT)]))
        self.assertIn("static validation does not infer Guest mutation or runtime state", output.getvalue())


if __name__ == "__main__":
    unittest.main()
