from __future__ import annotations

from contextlib import redirect_stderr, redirect_stdout
import io
import json
from pathlib import Path
import stat
from types import SimpleNamespace
import unittest
from unittest.mock import patch

from tools.ci import check_local_rootless_cgroup as check

ROOT = Path(__file__).resolve().parents[3]
ASSETS = ROOT / "deploy/local-rootless"


def snapshot():
    membership = "0::/user.slice/user-1001.slice/user@1001.service/app.slice/coding-agent-sandbox.service"
    return {"uid": 1001, "name": "sandboxd", "gid": 1001, "groups": [1001],
            "membership": membership, "membershipAfter": membership,
            "controllers": "cpuset cpu io memory pids", "delegateWritable": True,
            "accountLimitsRootOwned": True, "accountLimitsWritable": False,
            "cpuMax": "200000 100000", "memoryMax": "2147483648", "swapMax": "0", "pidsMax": "512"}


class LocalRootlessCgroupTests(unittest.TestCase):
    def reject(self, key, value):
        data = snapshot()
        data[key] = value
        with self.assertRaises(check.AdmissionError):
            check.validate_snapshot(data)

    def test_bounded_snapshot_passes_only_prerequisite(self):
        result = check.validate_snapshot(snapshot())
        self.assertEqual("passed", result["status"])
        self.assertEqual("identity-and-current-account-cgroup-only", result["scope"])
        self.assertEqual("pending", result["liveSandboxAcceptance"])
        self.assertEqual("/user.slice/user-1001.slice", result["accountCgroup"])
        self.assertEqual(2147483648, result["memoryMax"])

    def test_stricter_account_limits_are_accepted(self):
        data = snapshot()
        data.update(cpuMax="50000 100000", memoryMax="536870912", pidsMax="128")
        self.assertEqual("passed", check.validate_snapshot(data)["status"])

    def test_root_and_noninteger_identity_rejected(self):
        for value in (0, -1, True, "1001"):
            with self.subTest(value=value):
                self.reject("uid", value)

    def test_wrong_named_user_rejected(self):
        self.reject("name", "coding-agent-worker")

    def test_shared_and_root_groups_rejected(self):
        for key, value in (("groups", [1001, 987]), ("groups", [0]), ("gid", 0), ("gid", True)):
            with self.subTest(key=key, value=value):
                self.reject(key, value)

    def test_missing_cpu_delegation_rejected(self):
        self.reject("controllers", "memory pids")

    def test_missing_memory_delegation_rejected(self):
        self.reject("controllers", "cpu pids")

    def test_missing_pids_delegation_rejected(self):
        self.reject("controllers", "cpu memory")

    def test_readonly_service_delegation_rejected(self):
        self.reject("delegateWritable", False)

    def test_account_limits_must_be_root_owned(self):
        self.reject("accountLimitsRootOwned", False)

    def test_sandbox_writable_account_limits_rejected(self):
        self.reject("accountLimitsWritable", True)

    def test_cpu_limit_cannot_be_absent_or_unbounded(self):
        for value in ("max 100000", "0 100000", "200000", "200000 100000 extra", "-1 100000"):
            with self.subTest(value=value):
                self.reject("cpuMax", value)

    def test_cpu_cannot_exceed_two_cores(self):
        self.reject("cpuMax", "200001 100000")

    def test_cpu_period_must_be_kernel_range(self):
        for value in ("100 999", "100 1000001", "100 0"):
            with self.subTest(value=value):
                self.reject("cpuMax", value)

    def test_memory_cannot_be_absent_unbounded_or_excessive(self):
        for value in ("max", "0", "2147483649", "-1", " 2147483648", "1e9"):
            with self.subTest(value=value):
                self.reject("memoryMax", value)

    def test_swap_must_be_zero(self):
        for value in ("max", "1", "-1", "00"):
            with self.subTest(value=value):
                self.reject("swapMax", value)

    def test_pids_cannot_be_absent_unbounded_or_excessive(self):
        for value in ("max", "0", "513", "-1"):
            with self.subTest(value=value):
                self.reject("pidsMax", value)

    def test_system_service_and_other_user_cgroups_rejected(self):
        for value in ("0::/system.slice/coding-agent-sandbox.service",
                      "0::/user.slice/user-1002.slice/user@1002.service/app.slice/coding-agent-sandbox.service",
                      "0::/user.slice/user-1001.slice/user@1001.service/app.slice/docker.service"):
            with self.subTest(value=value):
                self.reject("membership", value)

    def test_legacy_hybrid_and_traversal_memberships_rejected(self):
        valid = snapshot()["membership"]
        for value in ("1:cpu:/test", valid + "\n1:cpu:/other", valid.replace("app.slice/", "../"),
                      valid.replace("app.slice/", "//"), valid.replace("app.slice/", "./")):
            with self.subTest(value=value):
                self.reject("membership", value)

    def test_membership_change_during_observation_rejected(self):
        self.reject("membershipAfter", "0::/")

    def test_main_refuses_path_or_snapshot_arguments(self):
        error = io.StringIO()
        with patch.object(check.sys, "argv", ["checker", "fake.json"]), redirect_stderr(error):
            self.assertEqual(1, check.main())
        self.assertEqual("arguments-not-supported", json.loads(error.getvalue())["reason"])

    def test_main_fail_closed_without_leaking_os_error_text(self):
        error, output = io.StringIO(), io.StringIO()
        with patch.object(check.sys, "argv", ["checker"]), \
             patch.object(check, "collect_snapshot", side_effect=OSError("SECRET_PRIVATE_PATH")), \
             redirect_stderr(error), redirect_stdout(output):
            self.assertEqual(1, check.main())
        self.assertEqual("", output.getvalue())
        self.assertNotIn("SECRET_PRIVATE_PATH", error.getvalue())
        self.assertEqual("rejected", json.loads(error.getvalue())["status"])

    def test_main_success_is_not_live_container_acceptance(self):
        output = io.StringIO()
        with patch.object(check.sys, "argv", ["checker"]), \
             patch.object(check, "collect_snapshot", return_value=snapshot()), redirect_stdout(output):
            self.assertEqual(0, check.main())
        self.assertEqual("pending", json.loads(output.getvalue())["liveSandboxAcceptance"])

    def test_collector_checks_ancestor_limits_not_service_only(self):
        entry = SimpleNamespace(pw_name="sandboxd", pw_gid=1001)
        root = Path("/sys/fs/cgroup/user.slice/user-1001.slice")
        service = root / "user@1001.service/app.slice/coding-agent-sandbox.service"
        values = {Path("/proc/self/cgroup"): snapshot()["membership"],
                  service / "cgroup.controllers": "cpu memory pids",
                  root / "cpu.max": "200000 100000", root / "memory.max": "2147483648",
                  root / "memory.swap.max": "0", root / "pids.max": "512"}
        def metadata(path, **kwargs):
            return SimpleNamespace(st_uid=0, st_mode=(stat.S_IFDIR | 0o755) if path == root else (stat.S_IFREG | 0o644))
        with patch.object(check.sys, "platform", "linux"), \
             patch.dict(check.sys.modules, {"pwd": SimpleNamespace(getpwuid=lambda uid: entry)}), \
             patch.object(check.os, "geteuid", return_value=1001, create=True), \
             patch.object(check.os, "getuid", return_value=1001, create=True), \
             patch.object(check.os, "getegid", return_value=1001, create=True), \
             patch.object(check.os, "getgid", return_value=1001, create=True), \
             patch.object(check.os, "getgroups", return_value=[1001], create=True), \
             patch.object(check.os, "access", side_effect=lambda path, mode, **kw: path.parent == service), \
             patch.object(check, "read_small", side_effect=lambda path: values[path]), \
             patch.object(Path, "resolve", lambda self, **kw: self), \
             patch.object(Path, "stat", metadata):
            actual = check.collect_snapshot()
        self.assertEqual("passed", check.validate_snapshot(actual)["status"])


class LocalRootlessSourceTests(unittest.TestCase):
    def test_user_unit_exact_reviewed_directives(self):
        actual, section = {}, ""
        for line in (ASSETS / "coding-agent-sandbox.service").read_text(encoding="utf-8").splitlines():
            if not line or line.startswith("#"):
                continue
            if line.startswith("["):
                section = line
                continue
            key, value = line.split("=", 1)
            actual.setdefault((section, key), []).append(value)
        expected = {
            "[Unit]": {"Description": "Coding Agent dedicated rootless sandbox daemon (Unix-only bootstrap)",
                       "StartLimitIntervalSec": "300s", "StartLimitBurst": "3"},
            "[Service]": {"Type": "notify", "NotifyAccess": "all",
                "Environment": ["HOME=/var/lib/coding-agent/sandboxd XDG_RUNTIME_DIR=%t", "PATH=/usr/sbin:/usr/bin:/sbin:/bin"],
                "WorkingDirectory": "/var/lib/coding-agent/sandboxd",
                "ExecStartPre": "/usr/bin/python3 -I -B /opt/coding-agent/check-local-rootless-cgroup.py",
                "ExecStart": "/usr/bin/dockerd-rootless.sh --config-file=/etc/coding-agent/sandbox-daemon.json --host=unix://%t/coding-agent-sandbox/docker.sock --exec-root=%t/coding-agent-sandbox/exec --pidfile=%t/coding-agent-sandbox/dockerd.pid",
                "RuntimeDirectory": "coding-agent-sandbox", "RuntimeDirectoryMode": "0700",
                "Delegate": "cpu memory pids", "Restart": "on-failure", "RestartSec": "10s",
                "TimeoutStartSec": "120s", "TimeoutStopSec": "60s", "KillMode": "mixed", "SendSIGKILL": "yes",
                "LimitCORE": "0", "UMask": "0077", "StandardOutput": "journal", "StandardError": "journal",
                "SyslogIdentifier": "coding-agent-sandbox", "LogRateLimitIntervalSec": "30s", "LogRateLimitBurst": "1000"},
            "[Install]": {"WantedBy": "default.target"}}
        flattened = {(section, key): value if isinstance(value, list) else [value]
                     for section, entries in expected.items() for key, value in entries.items()}
        self.assertEqual(flattened, actual)

    def test_daemon_config_no_tcp_or_security_fallback(self):
        config = json.loads((ASSETS / "sandbox-daemon.json").read_bytes())
        self.assertEqual({"data-root": "/var/lib/coding-agent/sandboxd/data",
                          "exec-opts": ["native.cgroupdriver=systemd"], "storage-driver": "overlay2",
                          "features": {"containerd-snapshotter": False},
                          "no-new-privileges": True, "live-restore": True, "log-level": "warn",
                          "log-driver": "local", "log-opts": {"max-size": "10m", "max-file": "3"},
                          "max-concurrent-downloads": 2, "max-concurrent-uploads": 1,
                          "userland-proxy": False}, config)

    def test_engine_29_explicitly_keeps_reviewed_overlay2_backend(self):
        config = json.loads((ASSETS / "sandbox-daemon.json").read_bytes())
        self.assertEqual({"containerd-snapshotter": False}, config.get("features"))

    def test_documentation_does_not_claim_install_or_full_acceptance(self):
        text = (ASSETS / "README.md").read_text(encoding="utf-8")
        for required in ("not installed", "systemd user-manager", "siblings", "MemorySwapMax=0",
                         "not live", "mTLS", "not been performed"):
            self.assertIn(required, text)


if __name__ == "__main__":
    unittest.main()
