from __future__ import annotations

import unittest
from pathlib import Path


ROOT = Path(__file__).resolve().parents[3]
ASSETS = ROOT / "deploy" / "local-systemd"


class LocalSystemdDeliveryTests(unittest.TestCase):
    """Frozen delivery reproductions; these read only the two formal assets."""

    def test_repository_units_pin_distinct_namespaces(self):
        for role in ("api", "worker"):
            with self.subTest(role=role):
                text = (ASSETS / f"coding-agent-{role}.service").read_text(encoding="utf-8")
                self.assertIn(f"\nNetworkNamespacePath=/run/netns/agent-{role}\n", text)
                self.assertNotIn("NetworkNamespacePath=-", text)
                self.assertNotIn("PrivateNetwork=", text)
                self.assertNotIn("ConditionPathExists=", text)

    def test_repository_units_load_role_credentials_before_app_start(self):
        for role in ("api", "worker"):
            with self.subTest(role=role):
                text = (ASSETS / f"coding-agent-{role}.service").read_text(encoding="utf-8")
                self.assertIn(f"\nUser=coding-agent-{role}\n", text)
                self.assertIn("\nLoadCredential=appsettings.json:/opt/coding-agent/app/appsettings.json\n", text)
                self.assertIn(f"\nLoadCredential=appsettings.Production.json:/etc/coding-agent/{role}/appsettings.Production.json\n", text)
                self.assertIn("--contentRoot=%d --environment=Production", text)
                self.assertIn(f"--AgentHost:Role={role.title()}", text)
                self.assertNotIn("EnvironmentFile=", text)


class LocalSystemdContractTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        from tools.ci import validate_local_systemd_contract as policy
        cls.policy = policy
        cls.api = (ASSETS / "coding-agent-api.service").read_bytes()
        cls.worker = (ASSETS / "coding-agent-worker.service").read_bytes()
        cls.guest_verifier = (ROOT / policy.GUEST_VERIFIER_RELATIVE).read_bytes()
        cls.shell_lint = (ROOT / "tools/ci/lint_shell_scripts.sh").read_bytes()
        cls.readme = (ASSETS / "README.md").read_bytes()

    def validate_guest_verifier(self, verifier=None, api=None, worker=None, shell_lint=None, readme=None):
        self.policy.validate_guest_verifier(
            self.guest_verifier if verifier is None else verifier,
            self.api if api is None else api,
            self.worker if worker is None else worker,
            self.shell_lint if shell_lint is None else shell_lint,
            self.readme if readme is None else readme,
        )

    def test_repository_contract(self):
        self.policy.validate_repository(ROOT)

    def test_api_contract(self):
        self.policy.validate_unit((ASSETS / "coding-agent-api.service").read_bytes(), "api")

    def test_worker_contract(self):
        self.policy.validate_unit(self.worker, "worker")

    def test_guest_verifier_contract(self):
        self.validate_guest_verifier()

    def test_guest_verifier_rejects_stale_unit_hash(self):
        changed = self.worker.replace(b"MemoryMax=2G", b"MemoryMax=3G")
        self.assertNotEqual(changed, self.worker)
        with self.assertRaises(self.policy.ContractError):
            self.validate_guest_verifier(worker=changed)

    def test_guest_verifier_rejects_weaker_or_incomplete_checks(self):
        mutations = (
            (b'EXPECTED_SDK_VERSION="10.0.400"', b'EXPECTED_SDK_VERSION="10.0.500"'),
            (b'EXPECTED_RUNTIME_VERSION="10.0.11"', b'EXPECTED_RUNTIME_VERSION="10.0.12"'),
            (b'MINIMUM_SYSTEMD_MAJOR="255"', b'MINIMUM_SYSTEMD_MAJOR="254"'),
            (b'MAX_SECURITY_EXPOSURE_PERCENT="35"', b'MAX_SECURITY_EXPOSURE_PERCENT="100"'),
            (b'/usr/bin/systemd-analyze --recursive-errors=yes verify "${api_unit}" "${worker_unit}"',
             b'/usr/bin/true "${api_unit}" "${worker_unit}"'),
            (b'/usr/bin/systemd-analyze --offline=yes --threshold="${MAX_SECURITY_EXPOSURE_PERCENT}" '
             b'--no-pager security "${api_unit}" "${worker_unit}" >/dev/null 2>&1',
             b'/usr/bin/true "${api_unit}" "${worker_unit}" >/dev/null 2>&1'),
            (b'worker_sha_after="$(sha256_file "${worker_unit}")"', b'worker_sha_after="${worker_sha_before}"'),
            (b'unit content changed during verification', b'unit drift ignored'),
            (b'"verifyExitCode":0', b'"verifyExitCode":1'),
            (b'"securityThresholdPercent":%d,"securityExitCode":0',
             b'"securityThresholdPercent":100,"securityExitCode":0'),
        )
        for before, after in mutations:
            with self.subTest(before=before):
                self.assertEqual(1, self.guest_verifier.count(before))
                with self.assertRaises(self.policy.ContractError):
                    self.validate_guest_verifier(verifier=self.guest_verifier.replace(before, after))

    def test_guest_verifier_requires_quality_gate_and_documented_entrypoint(self):
        lint_entry = b'  "tools/ci/verify_local_systemd_guest.sh"\n'
        self.assertEqual(1, self.shell_lint.count(lint_entry))
        with self.assertRaises(self.policy.ContractError):
            self.validate_guest_verifier(shell_lint=self.shell_lint.replace(lint_entry, b""))
        command = b"bash tools/ci/verify_local_systemd_guest.sh /absolute/root-owned/unit-staging\n"
        self.assertEqual(1, self.readme.count(command))
        with self.assertRaises(self.policy.ContractError):
            self.validate_guest_verifier(readme=self.readme.replace(command, b""))

    def test_wrong_role_rejected(self):
        with self.assertRaises(self.policy.ContractError):
            self.policy.validate_unit(self.worker, "api")
        with self.assertRaises(self.policy.ContractError):
            self.policy.validate_unit(self.worker, "Combined")

    def test_encoding_and_size_limits(self):
        for data in (b"", b"\xef\xbb\xbf" + self.worker,
                     self.worker.replace(b"\n", b"\r\n"), self.worker + b"\x00",
                     self.worker + b"\xff", self.worker[:-1], b"#" * 32769):
            with self.subTest(length=len(data)):
                with self.assertRaises(self.policy.ContractError):
                    self.policy.validate_unit(data, "worker")

    def test_parser_does_not_accept_general_systemd_syntax(self):
        for data in (b"User=root\n", b"[Socket]\nListenStream=8080\n",
                     b"[Service]\n[Service]\n", b"[Service]\nEnvironment=A=B\\\n",
                     b"[Service]\nUser =root\n", b"[Service]\nUser=root\nUser=root\n"):
            with self.subTest(data=data):
                with self.assertRaises(self.policy.ContractError):
                    self.policy.parse_unit(data)

    def test_unsafe_file_is_not_opened(self):
        import stat
        from types import SimpleNamespace
        from unittest.mock import patch
        sample = ASSETS / "coding-agent-worker.service"
        for mode, attributes, size in ((stat.S_IFLNK, 0, 12), (stat.S_IFREG, 0x400, 12),
                                       (stat.S_IFDIR, 0, 12), (stat.S_IFREG, 0, 32769)):
            with self.subTest(mode=mode, attributes=attributes, size=size):
                with patch.object(Path, "lstat", return_value=SimpleNamespace(
                        st_mode=mode, st_size=size, st_file_attributes=attributes)):
                    with patch.object(Path, "open") as opened:
                        with self.assertRaises(self.policy.ContractError):
                            self.policy.read_unit(sample)
                        opened.assert_not_called()

    def test_extra_dropin_is_rejected_without_following_it(self):
        from unittest.mock import patch
        known = list(ASSETS.iterdir())
        with patch.object(Path, "iterdir", return_value=iter(known + [ASSETS / "coding-agent-worker.service.d"])):
            with self.assertRaises(self.policy.ContractError):
                self.policy.validate_repository(ROOT)

    def test_cli_failure_does_not_print_config_or_exception_contents(self):
        import contextlib
        import io
        from unittest.mock import patch
        output = io.StringIO()
        with patch.object(self.policy, "validate_repository", side_effect=OSError("DO_NOT_PRINT")):
            with contextlib.redirect_stderr(output):
                self.assertEqual(1, self.policy.main([str(ROOT)]))
        self.assertNotIn("DO_NOT_PRINT", output.getvalue())
        self.assertIn("SOURCE contract failed", output.getvalue())

    def test_cli_success_reports_source_only(self):
        import contextlib
        import io
        output = io.StringIO()
        with contextlib.redirect_stdout(output):
            self.assertEqual(0, self.policy.main([str(ROOT)]))
        self.assertIn("systemd/live deployment NOT executed", output.getvalue())


# Each mutation runs in memory against the same accepted Worker source. No temp
# projects, files, services, namespaces, secrets or output roots are created.
MUTATIONS = {
    "namespace_missing": ("NetworkNamespacePath=/run/netns/agent-worker\n", ""),
    "namespace_optional": ("NetworkNamespacePath=/", "NetworkNamespacePath=-/"),
    "namespace_shared": ("NetworkNamespacePath=/run/netns/agent-worker", "NetworkNamespacePath=/run/netns/agent-api"),
    "namespace_host": ("NetworkNamespacePath=/run/netns/agent-worker", "NetworkNamespacePath=/proc/1/ns/net"),
    "namespace_skip": ("Type=exec", "Type=exec\nConditionPathExists=/run/netns/agent-worker"),
    "namespace_join": ("Type=exec", "Type=exec\nJoinsNamespaceOf=other.service"),
    "private_network_substitute": ("NetworkNamespacePath=/run/netns/agent-worker", "PrivateNetwork=yes"),
    "root_identity": ("User=coding-agent-worker", "User=root"),
    "shared_identity": ("User=coding-agent-worker", "User=coding-agent-api"),
    "supplementary_docker_group": ("Group=coding-agent-worker", "Group=coding-agent-worker\nSupplementaryGroups=docker"),
    "credential_missing": ("LoadCredential=appsettings.Production.json:/etc/coding-agent/worker/appsettings.Production.json\n", ""),
    "credential_shared": ("appsettings.Production.json:/etc/coding-agent/worker/", "appsettings.Production.json:/etc/coding-agent/api/"),
    "credential_precheck_ignored": ("ExecStartPre=/usr/bin/test", "ExecStartPre=-/usr/bin/test"),
    "environment_file": ("Type=exec", "Type=exec\nEnvironmentFile=/etc/coding-agent/worker/runtime.env"),
    "environment_reset": ("Restart=on-failure", "Environment=\nRestart=on-failure"),
    "environment_duplicate": ("Restart=on-failure", "Environment=DOTNET_ENVIRONMENT=Development\nRestart=on-failure"),
    "environment_secret": ("Restart=on-failure", "Environment=OpenAI__ApiKey=DO_NOT_USE\nRestart=on-failure"),
    "exec_failure_ignored": ("ExecStart=/usr/bin/dotnet", "ExecStart=-/usr/bin/dotnet"),
    "exec_privilege_override": ("ExecStart=/usr/bin/dotnet", "ExecStart=+/usr/bin/dotnet"),
    "exec_wrapper": ("ExecStart=/usr/bin/dotnet", "ExecStart=/bin/sh /usr/bin/dotnet"),
    "combined_role": ("--AgentHost:Role=Worker", "--AgentHost:Role=Combined"),
    "development_mode": ("--environment=Production", "--environment=Development"),
    "wrong_content_root": ("--contentRoot=%d", "--contentRoot=/opt/coding-agent/app"),
    "bootstrap_open": ("--AgentSubmissionAdmission:Mode=Frozen", "--AgentSubmissionAdmission:Mode=Open"),
    "concurrency_unbounded": ("--AgentJobs:MaxConcurrentJobs=1", "--AgentJobs:MaxConcurrentJobs=64"),
    "shutdown_budget_short": ("TimeoutStopSec=240s", "TimeoutStopSec=90s"),
    "shutdown_budget_oversubscribed": ("--AgentJobs:ShutdownDrainSeconds=120", "--AgentJobs:ShutdownDrainSeconds=3600"),
    "kill_children_early": ("KillMode=mixed", "KillMode=control-group"),
    "restart_unbounded": ("StartLimitBurst=3", "StartLimitBurst=0"),
    "success_before_exec": ("Type=exec", "Type=simple"),
    "writable_root": ("ReadWritePaths=/var/lib/coding-agent/worker /var/lib/coding-agent/workspaces", "ReadWritePaths=/"),
    "writable_os": ("ProtectSystem=strict", "ProtectSystem=no"),
    "privilege_gain": ("NoNewPrivileges=yes", "NoNewPrivileges=no"),
    "capability_gain": ("CapabilityBoundingSet=\n", "CapabilityBoundingSet=CAP_SYS_ADMIN\n"),
    "ambient_capability": ("AmbientCapabilities=\n", "AmbientCapabilities=CAP_NET_ADMIN\n"),
    "raw_docker_socket": ("Type=exec", "Type=exec\nBindPaths=/run/docker.sock"),
    "shared_credentials_visible": ("-/etc/coding-agent/api ", ""),
    "resolver_missing": ("BindReadOnlyPaths=/etc/netns/agent-worker/resolv.conf:/etc/resolv.conf /etc/netns/agent-worker/hosts:/etc/hosts\n", ""),
    "unbounded_memory": ("MemoryMax=2G", "MemoryMax=infinity"),
    "unbounded_tasks": ("TasksMax=512", "TasksMax=infinity"),
    "unbounded_temp": ("size=256M", "size=90%"),
    "arbitrary_hook": ("Type=exec", "Type=exec\nExecStartPost=/usr/bin/true"),
    "unknown_hardening_typo": ("NoNewPrivileges=yes", "NoNewPrivilege=yes"),
    "invalid_environment_quote": ("Environment=HOME=", 'Environment="HOME='),
}


def mutation_test(before, after):
    def test(self):
        text = self.worker.decode("utf-8")
        self.assertIn(before, text, "Mutation must exercise actual service source")
        changed = text.replace(before, after).encode("utf-8")
        self.assertNotEqual(changed, self.worker)
        with self.assertRaises(self.policy.ContractError):
            self.policy.validate_unit(changed, "worker")
    return test


for name, (before, after) in MUTATIONS.items():
    setattr(LocalSystemdContractTests, f"test_reject_{name}", mutation_test(before, after))


# The API serves the console; the Worker deliberately has no HTTP static-file pipeline.
API_WEBROOT_MUTATIONS = {
    "missing": "",
    "credential_directory": "--webroot=%d ",
    "credential_parent": "--webroot=/run/credentials ",
    "mutable_workspace": "--webroot=/var/lib/coding-agent/workspaces ",
    "app_root": "--webroot=/opt/coding-agent/app ",
    "relative_root": "--webroot=wwwroot ",
}


def api_webroot_mutation_test(replacement):
    def test(self):
        text = (ASSETS / "coding-agent-api.service").read_text(encoding="utf-8")
        original = "--webroot=/opt/coding-agent/app/wwwroot "
        self.assertEqual(1, text.count(original), "Mutation must exercise actual API source")
        with self.assertRaises(self.policy.ContractError):
            self.policy.validate_unit(text.replace(original, replacement).encode("utf-8"), "api")
    return test


for name, replacement in API_WEBROOT_MUTATIONS.items():
    setattr(LocalSystemdContractTests, f"test_reject_api_webroot_{name}",
            api_webroot_mutation_test(replacement))


if __name__ == "__main__":
    unittest.main()
