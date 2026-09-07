from __future__ import annotations

import dataclasses
import json
import os
import sys
import tempfile
import time
import unittest
import uuid
from unittest import mock
from pathlib import Path


REPOSITORY_ROOT = Path(__file__).resolve().parents[3]
TOOLS_DIRECTORY = REPOSITORY_ROOT / "tools/ci"
if str(TOOLS_DIRECTORY) not in sys.path:
    sys.path.insert(0, str(TOOLS_DIRECTORY))

import run_kubernetes_target_acceptance as runner


class KubernetesTargetAcceptanceRuntimeOwnerTests(unittest.TestCase):
    def create_runtime(self, root: Path) -> runner.PrivateRuntime:
        return runner.create_private_runtime(
            root,
            runner.LocalInputSnapshot(b"kubectl", b"kubeconfig", "kubectl"),
        )

    def test_runtime_owner_marker_is_canonical_and_precedes_secret_entries(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            runtime = self.create_runtime(Path(raw))
            self.assertEqual(
                {"cache", "kubeconfig", "kubectl", runner.PRIVATE_RUNTIME_OWNER_NAME},
                {entry.name for entry in runtime.directory.iterdir()},
            )
            content = runtime.owner_marker.read_bytes()
            owner = runner.parse_runtime_owner(content, runtime.directory.name)
            self.assertEqual(content, runner.runtime_owner_bytes(owner))
            self.assertEqual("kubectl", owner.kubectl_name)
            self.assertEqual(os.getpid(), owner.owner_pid)
            runner.cleanup_private_runtime(runtime)

    def test_cleanup_retains_secret_bearing_runtime_without_owner_marker(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            runtime = self.create_runtime(Path(raw))
            marker = runtime.owner_marker.read_bytes()
            runtime.owner_marker.unlink()
            with self.assertRaises(runner.AcceptanceError) as captured:
                runner.cleanup_private_runtime(runtime, allow_partial=True)
            self.assertEqual("runtime-cleanup-failed", captured.exception.category)
            self.assertTrue(runtime.kubeconfig.exists())
            runtime.owner_marker.write_bytes(marker)
            if os.name != "nt":
                runtime.owner_marker.chmod(0o600)
            runner.cleanup_private_runtime(runtime)

    def test_process_stat_parser_handles_spaces_and_closing_parentheses(self) -> None:
        pid = 321
        fields = [b"S"] + [b"0"] * 18 + [b"987654"] + [b"0"] * 8
        incarnation = runner.parse_process_stat(
            f"{pid} (agent ) worker) ".encode("ascii") + b" ".join(fields) + b"\n",
            pid,
        )
        self.assertEqual("S", incarnation.state)
        self.assertEqual(987654, incarnation.start_ticks)

    def test_owner_marker_rejects_noncanonical_json_and_directory_mismatch(self) -> None:
        runtime_id = str(uuid.uuid4())
        owner = runner.RuntimeOwner(
            runtime_id=runtime_id,
            owner_pid=1,
            owner_start_ticks=1,
            boot_id=str(uuid.uuid4()),
            owner_uid=0,
            created_at_unix_seconds=1,
            kubectl_name="kubectl",
        )
        name = f"{runner.PRIVATE_RUNTIME_PREFIX}{uuid.UUID(runtime_id).hex}"
        document = json.loads(runner.runtime_owner_bytes(owner))
        noncanonical = json.dumps(document, indent=2).encode("ascii")
        with self.assertRaises(runner.AcceptanceError):
            runner.parse_runtime_owner(noncanonical, name)
        with self.assertRaises(runner.AcceptanceError):
            runner.parse_runtime_owner(runner.runtime_owner_bytes(owner), f"{runner.PRIVATE_RUNTIME_PREFIX}{'0' * 32}")

    def test_future_runtime_identity_clock_anomaly_is_fail_closed(self) -> None:
        now = 1_000_000
        self.assertEqual(
            -runner.MAX_STALE_RUNTIME_FUTURE_SKEW_SECONDS,
            runner.stale_runtime_identity_age_seconds(
                now,
                (now + runner.MAX_STALE_RUNTIME_FUTURE_SKEW_SECONDS,),
            ),
        )
        with self.assertRaises(runner.AcceptanceError) as captured:
            runner.stale_runtime_identity_age_seconds(
                now,
                (now + runner.MAX_STALE_RUNTIME_FUTURE_SKEW_SECONDS + 1,),
            )
        self.assertEqual("runtime-owner-clock-invalid", captured.exception.category)

    def test_reaper_argument_bounds_are_fail_closed(self) -> None:
        for age in (runner.MIN_STALE_RUNTIME_AGE_SECONDS - 1, runner.MAX_STALE_RUNTIME_AGE_SECONDS + 1):
            with self.assertRaises(runner.AcceptanceError) as captured:
                runner.validate_stale_runtime_reaper_arguments(age, 1)
            self.assertEqual("runtime-reap-input-invalid", captured.exception.category)
        for elapsed in (0, runner.MAX_STALE_RUNTIME_REAP_SECONDS + 1):
            with self.assertRaises(runner.AcceptanceError) as captured:
                runner.validate_stale_runtime_reaper_arguments(runner.MIN_STALE_RUNTIME_AGE_SECONDS, elapsed)
            self.assertEqual("runtime-reap-input-invalid", captured.exception.category)


@unittest.skipUnless(os.name == "posix" and sys.platform.startswith("linux"), "Linux flock/procfs reaper contract")
class KubernetesTargetAcceptanceRuntimeReaperLinuxTests(unittest.TestCase):
    def create_runtime(self, root: Path) -> runner.PrivateRuntime:
        root.chmod(0o700)
        return runner.create_private_runtime(
            root,
            runner.LocalInputSnapshot(b"kubectl", b"kubeconfig", "kubectl"),
        )

    def future_now(self) -> int:
        return int(time.time()) + runner.DEFAULT_STALE_RUNTIME_AGE_SECONDS + 10

    def rewrite_owner(self, runtime: runner.PrivateRuntime, **changes: object) -> bytes:
        original = runtime.owner_marker.read_bytes()
        owner = runner.parse_runtime_owner(original, runtime.directory.name)
        updated = dataclasses.replace(owner, **changes)
        runtime.owner_marker.write_bytes(runner.runtime_owner_bytes(updated))
        runtime.owner_marker.chmod(0o600)
        return original

    def reacquire(self, runtime: runner.PrivateRuntime) -> None:
        descriptor = os.open(runtime.directory, runner.private_directory_open_flags())
        self.assertTrue(runner.lock_private_runtime_descriptor(descriptor, nonblocking=True))
        runtime.owner_lock_fd = descriptor

    def test_failed_new_runtime_lock_is_not_published_or_deleted(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            root = Path(raw)
            root.chmod(0o700)
            with mock.patch.object(runner, "lock_private_runtime_descriptor", return_value=False):
                with self.assertRaises(runner.AcceptanceError) as captured:
                    self.create_runtime(root)
            self.assertEqual("runtime-lock-failed", captured.exception.category)

            entries = list(root.iterdir())
            self.assertEqual(1, len(entries))
            retained = entries[0]
            self.assertTrue(retained.is_dir())
            self.assertTrue(retained.name.startswith(runner.PRIVATE_RUNTIME_PREFIX))
            self.assertEqual([], list(retained.iterdir()))

            descriptor = os.open(retained, runner.private_directory_open_flags())
            try:
                self.assertTrue(runner.lock_private_runtime_descriptor(descriptor, nonblocking=True))
            finally:
                os.close(descriptor)
            retained.rmdir()

    def test_active_runtime_is_retained_without_parsing_or_deletion(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            root = Path(raw)
            runtime = self.create_runtime(root)
            summary = runner.reap_stale_private_runtimes(root, now_unix_seconds=self.future_now())
            self.assertEqual(1, summary.active)
            self.assertEqual(0, summary.retained)
            self.assertTrue(runtime.kubeconfig.exists())
            runner.cleanup_private_runtime(runtime)

    def test_dead_owner_runtime_is_reaped_under_reacquired_lock(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            root = Path(raw)
            runtime = self.create_runtime(root)
            self.rewrite_owner(runtime, owner_pid=2_147_483_647)
            runner.release_private_runtime_lock(runtime)
            summary = runner.reap_stale_private_runtimes(root, now_unix_seconds=self.future_now())
            self.assertEqual(1, summary.reaped)
            self.assertEqual(0, summary.retained)
            self.assertFalse(runtime.directory.exists())

    def test_future_owner_timestamp_is_retained_as_clock_anomaly(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            root = Path(raw)
            runtime = self.create_runtime(root)
            now = int(time.time())
            marker = self.rewrite_owner(
                runtime,
                created_at_unix_seconds=now + runner.MAX_STALE_RUNTIME_FUTURE_SKEW_SECONDS + 1,
            )
            runner.release_private_runtime_lock(runtime)
            summary = runner.reap_stale_private_runtimes(root, now_unix_seconds=now)
            self.assertEqual(1, summary.retained)
            self.assertEqual((("runtime-owner-clock-invalid", 1),), summary.retained_reasons)
            self.assertTrue(runtime.kubeconfig.exists())
            runtime.owner_marker.write_bytes(marker)
            runtime.owner_marker.chmod(0o600)
            self.reacquire(runtime)
            runner.cleanup_private_runtime(runtime)

    def test_live_owner_without_lock_is_ambiguous_and_retained(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            root = Path(raw)
            runtime = self.create_runtime(root)
            runner.release_private_runtime_lock(runtime)
            summary = runner.reap_stale_private_runtimes(root, now_unix_seconds=self.future_now())
            self.assertEqual(1, summary.retained)
            self.assertEqual(
                (("runtime-owner-state-inconsistent", 1),),
                summary.retained_reasons,
            )
            self.assertTrue(runtime.kubeconfig.exists())
            self.reacquire(runtime)
            runner.cleanup_private_runtime(runtime)

    def test_corrupt_marker_is_retained_and_never_recursively_deleted(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            root = Path(raw)
            runtime = self.create_runtime(root)
            marker = runtime.owner_marker.read_bytes()
            runtime.owner_marker.write_bytes(b"not-json\n")
            runtime.owner_marker.chmod(0o600)
            runner.release_private_runtime_lock(runtime)
            summary = runner.reap_stale_private_runtimes(root, now_unix_seconds=self.future_now())
            self.assertEqual(1, summary.retained)
            self.assertEqual((("runtime-owner-invalid", 1),), summary.retained_reasons)
            self.assertTrue(runtime.kubeconfig.exists())
            runtime.owner_marker.write_bytes(marker)
            runtime.owner_marker.chmod(0o600)
            self.reacquire(runtime)
            runner.cleanup_private_runtime(runtime)


if __name__ == "__main__":
    unittest.main()

