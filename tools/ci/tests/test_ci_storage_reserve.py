from __future__ import annotations

import contextlib
import importlib
import io
import json
import os
import tempfile
import unittest
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import patch

ROOT = Path(__file__).resolve().parents[3]
LABELS = ("workspace", "runner-temp", "docker-root")
PHASES = ("before-restore", "before-mandatory-sql", "after-mandatory-sql", "before-image-build")
AFTER = "always() && (steps.mandatory_sql_tests.outcome == 'success' || steps.mandatory_sql_tests.outcome == 'failure')"


class StorageReserveTests(unittest.TestCase):
    def setUp(self):
        self.policy = importlib.import_module("tools.ci.check_ci_storage_reserve")
        readonly = patch.object(self.policy.os, "ST_RDONLY", 1, create=True)
        readonly.start()
        self.addCleanup(readonly.stop)
        self.temp = tempfile.TemporaryDirectory(prefix="ci-storage-reserve-")
        self.addCleanup(self.temp.cleanup)
        self.paths = {label: self.temp.name for label in LABELS}

    def sample(self, **overrides):
        values = dict(f_frsize=4096, f_blocks=1_048_576, f_bfree=524_288,
                      f_bavail=262_144, f_files=40_000, f_ffree=20_000, f_favail=10_000, f_flag=0)
        values.update(overrides)
        return SimpleNamespace(**values)

    def inspect(self, **overrides):
        with patch.object(self.policy.os, "statvfs", return_value=self.sample(**overrides), create=True):
            return self.policy.inspect_storage(self.paths)

    def test_exact_reserves_pass_without_writing_or_deleting_files(self):
        sentinel = Path(self.temp.name) / "user-owned-canary"
        sentinel.write_bytes(b"unchanged")
        result = self.inspect()
        self.assertEqual(1_073_741_824, self.policy.MIN_AVAILABLE_BYTES)
        self.assertEqual(10_000, self.policy.MIN_AVAILABLE_INODES)
        self.assertEqual(list(LABELS), [item["label"] for item in result])
        for item in result:
            self.assertEqual("passed", item["status"])
            self.assertEqual(1_073_741_824, item["availableBytes"])
            self.assertEqual(10_000, item["availableInodes"])
        self.assertEqual(b"unchanged", sentinel.read_bytes())
        self.assertEqual([sentinel], list(Path(self.temp.name).iterdir()))

    def test_byte_reserve_rejects_one_block_short_even_when_free_includes_reserved_blocks(self):
        self.assertTrue(all(x["status"] == "insufficient" for x in self.inspect(f_bavail=262_143)))

    def test_byte_reserve_rejects_one_byte_short(self):
        self.assertTrue(all(x["status"] == "insufficient" for x in self.inspect(
            f_frsize=1, f_blocks=4_294_967_296, f_bfree=2_147_483_648, f_bavail=1_073_741_823)))

    def test_inode_reserve_uses_unprivileged_availability_not_total_free(self):
        self.assertTrue(all(x["status"] == "insufficient" for x in self.inspect(f_favail=9_999)))

    def test_zero_capacity_is_not_accepted_as_unlimited(self):
        for overrides in (dict(f_blocks=0, f_bfree=0, f_bavail=0),
                          dict(f_files=0, f_ffree=0, f_favail=0)):
            with self.subTest(overrides=overrides):
                self.assertTrue(all(x["status"] == "unavailable" for x in self.inspect(**overrides)))

    def test_zero_available_bytes_and_inodes_reject(self):
        self.assertTrue(all(x["status"] == "insufficient" for x in self.inspect(f_bavail=0, f_favail=0)))

    def test_spare_capacity_passes(self):
        self.assertTrue(all(x["status"] == "passed" for x in self.inspect(f_bavail=262_145, f_favail=10_001)))

    def test_readonly_mount_rejects_with_ample_capacity_for_every_role(self):
        for bad in range(len(LABELS)):
            with self.subTest(role=LABELS[bad]):
                samples = [self.sample() for _ in LABELS]
                samples[bad] = self.sample(f_bavail=524_288, f_favail=20_000, f_flag=1)
                with patch.object(self.policy.os, "statvfs", side_effect=samples, create=True) as call:
                    result = self.policy.inspect_storage(self.paths)
                self.assertEqual(3, call.call_count)
                self.assertEqual(["unavailable" if i == bad else "passed" for i in range(3)],
                                 [item["status"] for item in result])
                self.assertEqual({"label": LABELS[bad], "status": "unavailable"}, result[bad])

    def test_readonly_mount_with_other_flags_rejects(self):
        for flags in (1, 3, 9, 1 | (1 << 20)):
            with self.subTest(flags=flags):
                self.assertTrue(all(item["status"] == "unavailable"
                                    for item in self.inspect(f_flag=flags)))

    def test_mount_flags_use_platform_readonly_bit(self):
        with patch.object(self.policy.os, "ST_RDONLY", 1 << 17):
            self.assertTrue(all(item["status"] == "unavailable"
                                for item in self.inspect(f_flag=(1 << 17) | 4)))
            self.assertTrue(all(item["status"] == "passed"
                                for item in self.inspect(f_flag=1 | 4)))

    def test_missing_mount_flags_fail_closed(self):
        sample = self.sample()
        del sample.f_flag
        with patch.object(self.policy.os, "statvfs", return_value=sample, create=True):
            self.assertTrue(all(item["status"] == "unavailable"
                                for item in self.policy.inspect_storage(self.paths)))

    def test_invalid_mount_flags_fail_closed(self):
        for flags in (-1, True, 0.0, None, "0"):
            with self.subTest(flags=flags):
                self.assertTrue(all(item["status"] == "unavailable"
                                    for item in self.inspect(f_flag=flags)))

    def test_missing_readonly_flag_constant_fails_closed(self):
        with patch.object(self.policy.os, "ST_RDONLY", 1):
            del self.policy.os.ST_RDONLY
            self.assertTrue(all(item["status"] == "unavailable" for item in self.inspect()))

    def test_invalid_readonly_flag_constant_fails_closed(self):
        for mask in (0, -1, True, 1.0, None, "1", 3):
            with self.subTest(mask=mask), patch.object(self.policy.os, "ST_RDONLY", mask):
                self.assertTrue(all(item["status"] == "unavailable" for item in self.inspect()))

    def test_cli_readonly_mount_fails_every_phase_and_role(self):
        for phase in PHASES:
            for bad in range(len(LABELS)):
                with self.subTest(phase=phase, role=LABELS[bad]):
                    samples = [self.sample() for _ in LABELS]
                    samples[bad] = self.sample(f_flag=1)
                    code, result = self.run_main(samples, phase)
                    self.assertEqual(1, code)
                    self.assertEqual("unavailable", result["volumes"][bad]["status"])
                    self.assertEqual(1, result["schemaVersion"])
                    self.assertLess(len(json.dumps(result)), 2_048)

    def test_other_mount_flags_do_not_override_insufficient_reserves(self):
        for counters in ({"f_bavail": 0}, {"f_favail": 0}):
            with self.subTest(counters=counters):
                self.assertTrue(all(item["status"] == "insufficient"
                                    for item in self.inspect(f_flag=2 | 4, **counters)))

    def test_invalid_stat_fields_fail_closed(self):
        cases = ({"f_frsize": 0}, {"f_frsize": -1}, {"f_bavail": -1}, {"f_favail": -1},
                 {"f_bfree": 1_048_577}, {"f_bavail": 524_289}, {"f_ffree": 40_001},
                 {"f_favail": 20_001}, {"f_blocks": True}, {"f_files": 1.5},
                 {"f_frsize": "4096"}, {"f_bfree": None})
        for case in cases:
            with self.subTest(case=case):
                self.assertTrue(all(x["status"] == "unavailable" for x in self.inspect(**case)))

    def test_missing_stat_field_fails_closed(self):
        sample = self.sample()
        del sample.f_favail
        with patch.object(self.policy.os, "statvfs", return_value=sample, create=True):
            self.assertTrue(all(x["status"] == "unavailable" for x in self.policy.inspect_storage(self.paths)))

    def test_unavailable_statvfs_platform_fails_closed(self):
        with patch.object(self.policy.os, "statvfs", side_effect=AttributeError("private-path"), create=True):
            result = self.policy.inspect_storage(self.paths)
        self.assertTrue(all(x["status"] == "unavailable" for x in result))
        self.assertNotIn("private-path", json.dumps(result))

    def test_all_os_errors_are_sanitized_and_all_volumes_still_measured(self):
        for error in (PermissionError("private-path-secret"), OSError("private-path-secret")):
            with self.subTest(error=type(error).__name__):
                with patch.object(self.policy.os, "statvfs", side_effect=[error, self.sample(), self.sample()], create=True) as call:
                    result = self.policy.inspect_storage(self.paths)
                self.assertEqual(["unavailable", "passed", "passed"], [x["status"] for x in result])
                self.assertEqual(3, call.call_count)
                self.assertNotIn("private-path", json.dumps(result))
                self.assertNotIn(self.temp.name, json.dumps(result))

    def test_missing_empty_relative_or_file_paths_fail_closed(self):
        file = Path(self.temp.name) / "not-a-directory"
        file.write_bytes(b"sentinel")
        for value in ("", "relative-private-path", str(file), str(file.with_name("absent"))):
            with self.subTest(value=value):
                paths = dict(self.paths, workspace=value)
                with patch.object(self.policy.os, "statvfs", return_value=self.sample(), create=True):
                    result = self.policy.inspect_storage(paths)
                self.assertEqual("unavailable", result[0]["status"])
                self.assertEqual(["passed", "passed"], [x["status"] for x in result[1:]])
        self.assertEqual(b"sentinel", file.read_bytes())

    def test_missing_or_extra_volume_roles_reject(self):
        for paths in ({}, {"workspace": self.temp.name}, dict(self.paths, extra=self.temp.name)):
            with self.subTest(paths=list(paths)):
                with self.assertRaisesRegex(ValueError, "volume roles"):
                    self.policy.inspect_storage(paths)

    def test_every_volume_is_checked_without_same_device_deduplication(self):
        for bad in range(3):
            with self.subTest(bad=bad):
                samples = [self.sample() for _ in LABELS]
                samples[bad] = self.sample(f_bavail=0)
                with patch.object(self.policy.os, "statvfs", side_effect=samples, create=True) as call:
                    result = self.policy.inspect_storage(self.paths)
                self.assertEqual(3, call.call_count)
                self.assertEqual(1, sum(x["status"] == "insufficient" for x in result))
                self.assertEqual(LABELS[bad], result[bad]["label"])

    def run_main(self, samples, phase="before-mandatory-sql"):
        args = ["--phase", phase]
        for label in LABELS:
            args.extend(["--" + label, self.paths[label]])
        stdout, stderr = io.StringIO(), io.StringIO()
        with patch.object(self.policy.os, "statvfs", side_effect=samples, create=True):
            with contextlib.redirect_stdout(stdout), contextlib.redirect_stderr(stderr):
                code = self.policy.main(args)
        self.assertEqual("", stderr.getvalue())
        self.assertNotIn(self.temp.name, stdout.getvalue())
        return code, json.loads(stdout.getvalue())

    def test_cli_passes_each_known_phase_with_bounded_path_free_json(self):
        for phase in PHASES:
            with self.subTest(phase=phase):
                code, result = self.run_main([self.sample() for _ in LABELS], phase)
                self.assertEqual(0, code)
                self.assertEqual(phase, result["phase"])
                self.assertEqual(1, result["schemaVersion"])
                self.assertEqual(1_073_741_824, result["minimumAvailableBytes"])
                self.assertEqual(10_000, result["minimumAvailableInodes"])
                self.assertEqual(3, len(result["volumes"]))
                self.assertLess(len(json.dumps(result)), 2_048)

    def test_cli_retains_failure_for_each_low_volume(self):
        for bad in range(3):
            samples = [self.sample() for _ in LABELS]
            samples[bad] = self.sample(f_bavail=0)
            code, result = self.run_main(samples)
            self.assertEqual(1, code)
            self.assertEqual("insufficient", result["volumes"][bad]["status"])

    def test_cli_retains_failure_when_any_volume_is_unavailable(self):
        code, result = self.run_main([PermissionError("private-value"), self.sample(), self.sample()])
        self.assertEqual(1, code)
        self.assertEqual("unavailable", result["volumes"][0]["status"])
        self.assertNotIn("private-value", json.dumps(result))

    def test_cli_rejects_missing_unknown_duplicate_or_override_arguments_without_echoing_values(self):
        for args in ([], ["--phase", "private-value"], ["--minimum-bytes", "0-private-value"],
                     ["--phase", "before-restore", "--phase", "private-value"]):
            stderr = io.StringIO()
            with contextlib.redirect_stderr(stderr), self.assertRaises(SystemExit) as error:
                self.policy.main(args)
            self.assertEqual(2, error.exception.code)
            self.assertNotIn("private-value", stderr.getvalue())


class StorageReserveWorkflowTests(unittest.TestCase):
    def setUp(self):
        source = (ROOT / ".github/workflows/production-ci.yml").read_text(encoding="utf-8")
        self.job = source.split("  test-build-scan:\n", 1)[1].split("\n  codeql-analysis:", 1)[0]

    def step(self, name):
        marker = "      - name: " + name + "\n"
        self.assertEqual(1, self.job.count(marker), name)
        return self.job.split(marker, 1)[1].split("\n      - name:", 1)[0]

    def test_unit_gate_is_mandatory_before_storage_admission(self):
        block = self.step("Test CI storage reserve admission")
        self.assertIn("run: python3 -m unittest tools.ci.tests.test_ci_storage_reserve\n", block)
        self.assertNotIn("continue-on-error", block)
        self.assertNotIn("if:", block)
        self.assertLess(self.job.index("Test CI storage reserve admission"), self.job.index("Check CI storage reserve before restore"))

    def test_preflight_gates_are_mandatory_and_precede_their_heavy_work(self):
        for name, phase, following in (
            ("Check CI storage reserve before restore", "before-restore", "Prepare fresh NuGet restore caches"),
            ("Check CI storage reserve before mandatory SQL tests", "before-mandatory-sql", "Run all tests with mandatory SQL integration"),
            ("Check CI storage reserve before image builds", "before-image-build", "Build immutable sandbox image for Docker acceptance"),
        ):
            with self.subTest(phase=phase):
                block = self.step(name)
                self.assertIn("python3 tools/ci/check_ci_storage_reserve.py --phase " + phase, block)
                self.assertIn('--workspace "${GITHUB_WORKSPACE}"', block)
                self.assertIn('--runner-temp "${RUNNER_TEMP}"', block)
                self.assertIn('--docker-root "$(docker info --format \'{{.DockerRootDir}}\')"', block)
                self.assertNotIn("continue-on-error", block)
                self.assertNotIn("if:", block)
                self.assertNotIn("||", block)
                self.assertLess(self.job.index(name), self.job.index(following))

    def test_post_test_snapshot_runs_on_failure_without_replacing_diagnostics(self):
        block = self.step("Check CI storage reserve after mandatory SQL tests")
        self.assertIn("if: " + AFTER, block)
        self.assertIn("--phase after-mandatory-sql", block)
        self.assertNotIn("continue-on-error", block)
        self.assertLess(self.job.index("Run all tests with mandatory SQL integration"), self.job.index("Check CI storage reserve after mandatory SQL tests"))
        self.assertLess(self.job.index("Check CI storage reserve after mandatory SQL tests"), self.job.index("Project mandatory test diagnostics without private payloads"))
        self.assertIn("if: " + AFTER, self.step("Project mandatory test diagnostics without private payloads"))
        self.assertIn("if: always() && steps.mandatory_test_diagnostics.outcome == 'success'", self.step("Upload mandatory test diagnostics"))

    def test_mandatory_tests_and_direct_transitive_audit_are_not_weakened(self):
        block = self.step("Run all tests with mandatory SQL integration")
        self.assertIn('CODING_AGENT_REQUIRE_SQL_TESTS: "true"', block)
        self.assertIn("dotnet test CodingAgent.slnx --configuration Release --no-build --no-restore --nologo", block)
        self.assertNotIn("--filter", block)
        self.assertNotIn("continue-on-error", block)
        self.assertNotIn("if:", block)
        audit = self.step("Audit NuGet vulnerabilities")
        self.assertIn("--vulnerable --include-transitive --format json", audit)


if __name__ == "__main__":
    unittest.main()
