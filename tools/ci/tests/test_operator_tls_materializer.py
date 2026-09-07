from __future__ import annotations

import hashlib
import os
import shutil
import signal
import stat
import subprocess
import tempfile
import time
import unittest
from pathlib import Path


REPOSITORY_ROOT = Path(__file__).resolve().parents[3]
MATERIALIZER = REPOSITORY_ROOT / "tools/runtime/materialize-operator-tls.sh"
REQUIRED_COMMANDS = ("sh", "sha256sum", "stat", "install", "find", "sort", "awk", "id")
MISSING_COMMANDS = tuple(command for command in REQUIRED_COMMANDS if shutil.which(command) is None)


@unittest.skipUnless(os.name == "posix", "operator TLS materializer behavioral tests require POSIX")
class OperatorTlsMaterializerTests(unittest.TestCase):
    def setUp(self) -> None:
        if MISSING_COMMANDS:
            self.fail(f"missing required POSIX command(s): {', '.join(MISSING_COMMANDS)}")
        self.temporary_directory = tempfile.TemporaryDirectory(
            prefix="coding-agent-operator-tls-materializer-"
        )
        self.root = Path(self.temporary_directory.name)
        self.source = self.root / "source"
        self.destination = self.root / "destination"
        self.source.mkdir(mode=0o700)
        self.destination.mkdir(mode=0o700)
        self.log_path = self.root / "materializer.log"
        self.log_writer = self.log_path.open("wb", buffering=0)
        shell = shutil.which("sh")
        assert shell is not None
        environment = {
            "PATH": os.environ.get("PATH", "/usr/local/bin:/usr/bin:/bin"),
            "LC_ALL": "C",
            "OPERATOR_TLS_SOURCE_DIRECTORY": str(self.source),
            "OPERATOR_TLS_DESTINATION_DIRECTORY": str(self.destination),
            "OPERATOR_TLS_MAX_FILE_BYTES": "128",
            "OPERATOR_TLS_POLL_SECONDS": "1",
            "OPERATOR_TLS_MAX_BACKOFF_SECONDS": "1",
            "OPERATOR_TLS_RETAINED_OLD_GENERATIONS": "2",
        }
        self.process = subprocess.Popen(
            [shell, str(MATERIALIZER)],
            cwd=REPOSITORY_ROOT,
            env=environment,
            shell=False,
            stdin=subprocess.DEVNULL,
            stdout=subprocess.DEVNULL,
            stderr=self.log_writer,
            close_fds=True,
            start_new_session=True,
        )

    def tearDown(self) -> None:
        if self.process.poll() is None:
            os.killpg(self.process.pid, signal.SIGTERM)
            try:
                self.process.wait(timeout=3)
            except subprocess.TimeoutExpired:
                os.killpg(self.process.pid, signal.SIGKILL)
                self.process.wait(timeout=3)
        self.log_writer.close()
        self.temporary_directory.cleanup()

    def publish_source(
        self,
        sequence: int,
        files: dict[str, bytes | tuple[str, Path]],
    ) -> str:
        generation_name = f"..2026_08_28_00_00_{sequence:02d}.000000000"
        generation = self.source / generation_name
        generation.mkdir(mode=0o700)
        for name, value in files.items():
            path = generation / name
            if isinstance(value, tuple):
                kind, target = value
                self.assertEqual("symlink", kind)
                path.symlink_to(target)
            else:
                path.write_bytes(value)
                path.chmod(0o440)

        temporary_link = self.source / f"..data-next-{sequence}"
        temporary_link.symlink_to(generation_name, target_is_directory=True)
        os.replace(temporary_link, self.source / "..data")
        return generation_name

    @staticmethod
    def expected_generation(files: dict[str, bytes]) -> str:
        manifest = "\n".join(
            f"{name}:{hashlib.sha256(files[name]).hexdigest()}"
            for name in ("ca.pem", "cert.pem", "key.pem")
        ).encode("ascii")
        return hashlib.sha256(manifest).hexdigest()

    def read_log(self) -> bytes:
        self.log_writer.flush()
        return self.log_path.read_bytes()

    def wait_until(self, predicate, description: str, timeout: float = 8.0) -> None:
        deadline = time.monotonic() + timeout
        while time.monotonic() < deadline:
            return_code = self.process.poll()
            self.assertIsNone(
                return_code,
                f"materializer exited unexpectedly with {return_code}: {self.read_log()!r}",
            )
            if predicate():
                return
            time.sleep(0.05)
        self.fail(f"timed out waiting for {description}; log={self.read_log()!r}")

    def assert_current_generation(self, expected: str, files: dict[str, bytes]) -> None:
        current = self.destination / "current"
        self.assertTrue(current.is_symlink())
        self.assertEqual(f"generations/{expected}", os.readlink(current))
        generation = self.destination / "generations" / expected
        self.assertEqual(expected + "\n", (generation / "generation").read_text(encoding="ascii"))
        for name, payload in files.items():
            path = generation / name
            self.assertTrue(path.is_file())
            self.assertFalse(path.is_symlink())
            self.assertEqual(payload, path.read_bytes())
            self.assertEqual(os.getuid(), path.stat().st_uid)
            self.assertEqual(os.getgid(), path.stat().st_gid)
            self.assertEqual(0o400, stat.S_IMODE(path.stat().st_mode))
        marker = generation / "generation"
        self.assertEqual(os.getuid(), marker.stat().st_uid)
        self.assertEqual(os.getgid(), marker.stat().st_gid)
        self.assertEqual(0o400, stat.S_IMODE(marker.stat().st_mode))

    def test_rotates_atomically_retains_last_known_good_and_bounds_history(self) -> None:
        first = {
            "ca.pem": b"first-ca",
            "cert.pem": b"first-cert",
            "key.pem": b"first-key-private-marker",
        }
        first_hash = self.expected_generation(first)
        self.publish_source(1, first)
        self.wait_until(
            lambda: (self.destination / "current").is_symlink()
            and os.readlink(self.destination / "current") == f"generations/{first_hash}",
            "initial generation publication",
        )
        self.assert_current_generation(first_hash, first)

        leaked_marker = b"must-never-appear-in-materializer-log"
        external_key = self.root / "external-key.pem"
        external_key.write_bytes(leaked_marker)
        self.publish_source(
            2,
            {
                "ca.pem": b"bad-ca",
                "cert.pem": b"bad-cert",
                "key.pem": ("symlink", external_key),
            },
        )
        self.wait_until(
            lambda: b"publication attempt failed" in self.read_log(),
            "rejected symlink update",
        )
        self.assert_current_generation(first_hash, first)
        self.assertNotIn(leaked_marker, self.read_log())

        oversized = {
            "ca.pem": b"oversized-ca",
            "cert.pem": b"x" * 129,
            "key.pem": b"oversized-key-private-marker",
        }
        self.publish_source(3, oversized)
        previous_failures = self.read_log().count(b"publication attempt failed")
        self.wait_until(
            lambda: self.read_log().count(b"publication attempt failed") > previous_failures,
            "rejected oversized update",
        )
        self.assert_current_generation(first_hash, first)
        self.assertNotIn(oversized["key.pem"], self.read_log())

        published_hashes = [first_hash]
        for sequence in range(4, 8):
            files = {
                "ca.pem": f"ca-{sequence}".encode("ascii"),
                "cert.pem": f"cert-{sequence}".encode("ascii"),
                "key.pem": f"key-{sequence}-private-marker".encode("ascii"),
            }
            expected = self.expected_generation(files)
            self.publish_source(sequence, files)
            self.wait_until(
                lambda expected=expected: (self.destination / "current").is_symlink()
                and os.readlink(self.destination / "current") == f"generations/{expected}",
                f"generation {sequence} publication",
            )
            self.assert_current_generation(expected, files)
            published_hashes.append(expected)

        generation_names = sorted(
            path.name
            for path in (self.destination / "generations").iterdir()
            if path.is_dir() and not path.name.startswith(".staging-")
        )
        self.assertLessEqual(len(generation_names), 3)
        self.assertEqual(published_hashes[-1], Path(os.readlink(self.destination / "current")).name)
        self.assertTrue(set(generation_names).issubset(set(published_hashes[-3:])))
        self.assertNotIn(b"private-marker", self.read_log())


if __name__ == "__main__":
    unittest.main()
