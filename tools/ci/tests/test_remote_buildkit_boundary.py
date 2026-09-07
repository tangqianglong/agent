from __future__ import annotations

import errno
import importlib.util
import json
import os
import stat
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path, PurePosixPath
from types import SimpleNamespace
from unittest import mock


# Windows does not expose every Linux-only open(2) flag. Individual tests install
# inert values through unittest cleanup so importing this module cannot contaminate
# unrelated acceptance tests that inspect the process-global os module.
LINUX_OPEN_FLAGS = (("O_DIRECTORY", 0x10000), ("O_NOFOLLOW", 0x20000), ("O_CLOEXEC", 0x40000))


REPOSITORY_ROOT = Path(__file__).resolve().parents[3]
HELPER_PATH = REPOSITORY_ROOT / "tools/ci/remote_buildkit_boundary.py"
SPEC = importlib.util.spec_from_file_location("remote_buildkit_boundary", HELPER_PATH)
assert SPEC is not None and SPEC.loader is not None
remote_buildkit = importlib.util.module_from_spec(SPEC)
sys.modules[SPEC.name] = remote_buildkit
SPEC.loader.exec_module(remote_buildkit)


def completed(
    args: tuple[str, ...],
    *,
    returncode: int = 0,
    stdout: str = "",
    stderr: str = "",
) -> subprocess.CompletedProcess[str]:
    return subprocess.CompletedProcess(args, returncode, stdout, stderr)


def valid_container() -> str:
    return json.dumps(
        [
            {
                "Config": {
                    "Image": remote_buildkit.BUILDKIT_IMAGE,
                    "Cmd": list(remote_buildkit.BUILDKIT_COMMAND),
                },
                "HostConfig": {
                    "Privileged": True,
                    "NetworkMode": "bridge",
                    "RestartPolicy": {"Name": "no", "MaximumRetryCount": 0},
                },
                "State": {"Running": True},
            }
        ]
    )


class RemoteBuildkitBoundaryTests(unittest.TestCase):
    def setUp(self) -> None:
        for flag_name, flag_value in LINUX_OPEN_FLAGS:
            if not hasattr(os, flag_name):
                patcher = mock.patch.object(os, flag_name, flag_value, create=True)
                patcher.start()
                self.addCleanup(patcher.stop)

    def test_run_is_shell_free_bounded_and_stdin_closed(self) -> None:
        result = completed(("docker", "version"), stdout="ok\n")
        with mock.patch.object(remote_buildkit.subprocess, "run", return_value=result) as run:
            self.assertIs(remote_buildkit.run(("docker", "version")), result)
        run.assert_called_once_with(
            ["docker", "version"],
            check=True,
            stdin=subprocess.DEVNULL,
            stdout=subprocess.PIPE,
            stderr=subprocess.PIPE,
            text=True,
            encoding="utf-8",
            errors="strict",
            shell=False,
            timeout=300,
        )

    def test_start_uses_exact_digest_network_and_daemon_command(self) -> None:
        container = "coding-agent-primary-buildkit-123-1"
        inspect = ("docker", "container", "inspect", container)
        create = (
            "docker",
            "run",
            "--detach",
            "--pull=always",
            "--name",
            container,
            "--privileged",
            "--network",
            "bridge",
            "--restart=no",
            remote_buildkit.BUILDKIT_IMAGE,
            "--log-format=text",
        )
        side_effect = (
            completed(inspect, returncode=1, stderr="not found\n"),
            completed(create, stdout="a" * 64 + "\n"),
        )
        with tempfile.TemporaryDirectory() as temporary:
            output = Path(temporary).resolve() / "github-output"
            with mock.patch.object(
                remote_buildkit.subprocess, "run", side_effect=side_effect
            ) as run:
                remote_buildkit.start(container, output)
            self.assertEqual(output.read_text(encoding="utf-8"), f"container={container}\n")
        self.assertEqual([tuple(call.args[0]) for call in run.call_args_list], [inspect, create])
        self.assertFalse(any("allow-insecure-entitlement" in item for item in create))
        self.assertNotIn("network.host", create)
        self.assertNotIn("security.insecure", create)

    def test_start_refuses_preexisting_container(self) -> None:
        container = "coding-agent-primary-buildkit-123-1"
        inspect = ("docker", "container", "inspect", container)
        with tempfile.TemporaryDirectory() as temporary, mock.patch.object(
            remote_buildkit, "run", return_value=completed(inspect, stdout="[]")
        ) as run:
            with self.assertRaisesRegex(remote_buildkit.BoundaryError, "Refusing to reuse"):
                remote_buildkit.start(container, Path(temporary).resolve() / "output")
        run.assert_called_once_with(inspect, check=False)

    def test_start_requires_canonical_container_id(self) -> None:
        with tempfile.TemporaryDirectory() as temporary, mock.patch.object(
            remote_buildkit,
            "run",
            side_effect=(
                completed(("inspect",), returncode=1),
                completed(("run",), stdout="not-a-container-id\n"),
            ),
        ):
            with self.assertRaisesRegex(remote_buildkit.BoundaryError, "canonical container ID"):
                remote_buildkit.start(
                    "coding-agent-primary-buildkit-123-1",
                    Path(temporary).resolve() / "output",
                )

    def test_evidence_location_requires_absolute_linux_workspace_and_relative_components(self) -> None:
        valid = remote_buildkit.evidence_components(
            PurePosixPath("/home/runner/work/repository/repository"),
            PurePosixPath("artifacts/published-images"),
        )
        self.assertEqual(
            valid,
            (("home", "runner", "work", "repository", "repository"), ("artifacts", "published-images")),
        )
        invalid = (
            (PurePosixPath("relative"), PurePosixPath("artifacts/evidence")),
            (PurePosixPath("/"), PurePosixPath("artifacts/evidence")),
            (PurePosixPath("/workspace"), PurePosixPath("/tmp/evidence")),
            (PurePosixPath("/workspace"), PurePosixPath("artifacts/../escape")),
        )
        for workspace, evidence in invalid:
            with self.subTest(workspace=workspace, evidence=evidence), self.assertRaises(
                remote_buildkit.BoundaryError
            ):
                remote_buildkit.evidence_components(workspace, evidence)

    def test_evidence_custody_fails_closed_off_linux(self) -> None:
        with mock.patch.object(remote_buildkit.sys, "platform", "win32"), self.assertRaisesRegex(
            remote_buildkit.BoundaryError, "requires a Linux runner"
        ):
            remote_buildkit.require_linux_evidence_support()

    def test_evidence_directory_walk_is_root_anchored_and_no_follow(self) -> None:
        workspace = PurePosixPath("/home/runner/work/repository/repository")
        evidence = PurePosixPath("artifacts/published-images")
        directory_mode = stat.S_IFDIR | 0o700
        identities = iter(range(11, 18))

        def open_side_effect(path: str, flags: int, *args: object, **kwargs: object) -> int:
            if path == "/":
                return 10
            return next(identities)

        def directory_status(fd: int) -> SimpleNamespace:
            return SimpleNamespace(st_mode=directory_mode, st_dev=1, st_ino=fd)

        def linked_status(name: str, *, dir_fd: int, follow_symlinks: bool) -> SimpleNamespace:
            self.assertFalse(follow_symlinks)
            return SimpleNamespace(st_mode=directory_mode, st_dev=1, st_ino=dir_fd + 1)

        with mock.patch.object(
            remote_buildkit, "require_linux_evidence_support"
        ), mock.patch.object(remote_buildkit.os, "open", side_effect=open_side_effect) as open_mock, mock.patch.object(
            remote_buildkit.os, "mkdir"
        ) as mkdir_mock, mock.patch.object(
            remote_buildkit.os, "fstat", side_effect=directory_status
        ), mock.patch.object(
            remote_buildkit.os, "stat", side_effect=linked_status
        ), mock.patch.object(remote_buildkit.os, "close") as close_mock:
            descriptor = remote_buildkit.open_evidence_directory(workspace, evidence)

        self.assertEqual(descriptor, 17)
        directory_flags = os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW | os.O_CLOEXEC
        self.assertEqual(open_mock.call_args_list[0], mock.call("/", directory_flags))
        for call in open_mock.call_args_list[1:]:
            self.assertEqual(call.args[1], directory_flags)
            self.assertIn("dir_fd", call.kwargs)
        self.assertEqual(
            mkdir_mock.call_args_list,
            [mock.call("artifacts", 0o700, dir_fd=15), mock.call("published-images", 0o700, dir_fd=16)],
        )
        self.assertEqual(close_mock.call_count, 7)

    def test_symlinked_workspace_component_is_rejected_by_no_follow_open(self) -> None:
        directory_flags = os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW | os.O_CLOEXEC
        with mock.patch.object(
            remote_buildkit, "require_linux_evidence_support"
        ), mock.patch.object(
            remote_buildkit.os,
            "open",
            side_effect=(10, OSError(errno.ELOOP, "symbolic link refused")),
        ) as open_mock, mock.patch.object(remote_buildkit.os, "close") as close_mock:
            with self.assertRaises(OSError) as raised:
                remote_buildkit.open_evidence_directory(
                    PurePosixPath("/workspace/repository"),
                    PurePosixPath("artifacts/evidence"),
                )
        self.assertEqual(raised.exception.errno, errno.ELOOP)
        self.assertEqual(open_mock.call_args_list[1], mock.call("workspace", directory_flags, dir_fd=10))
        close_mock.assert_called_once_with(10)

    def test_evidence_write_is_exclusive_no_follow_single_link_and_durable(self) -> None:
        payload = "hello"
        regular = stat.S_IFREG | 0o600
        before = SimpleNamespace(st_mode=regular, st_nlink=1, st_dev=8, st_ino=9, st_size=0)
        after = SimpleNamespace(st_mode=regular, st_nlink=1, st_dev=8, st_ino=9, st_size=5)
        linked = SimpleNamespace(st_mode=regular, st_nlink=1, st_dev=8, st_ino=9, st_size=5)
        with mock.patch.object(
            remote_buildkit, "open_evidence_directory", return_value=41
        ), mock.patch.object(remote_buildkit.os, "open", return_value=42) as open_mock, mock.patch.object(
            remote_buildkit.os, "fstat", side_effect=(before, after)
        ), mock.patch.object(
            remote_buildkit.os, "write", side_effect=(2, 3)
        ) as write_mock, mock.patch.object(
            remote_buildkit.os, "stat", return_value=linked
        ) as stat_mock, mock.patch.object(remote_buildkit.os, "fsync") as fsync_mock, mock.patch.object(
            remote_buildkit.os, "close"
        ) as close_mock:
            remote_buildkit.write_evidence(
                PurePosixPath("/workspace"),
                PurePosixPath("artifacts/evidence"),
                "buildkit-primary.log",
                payload,
            )
        file_flags = os.O_WRONLY | os.O_CREAT | os.O_EXCL | os.O_NOFOLLOW | os.O_CLOEXEC
        open_mock.assert_called_once_with("buildkit-primary.log", file_flags, 0o600, dir_fd=41)
        self.assertEqual(write_mock.call_args_list, [mock.call(42, b"hello"), mock.call(42, b"llo")])
        stat_mock.assert_called_once_with("buildkit-primary.log", dir_fd=41, follow_symlinks=False)
        self.assertEqual(fsync_mock.call_args_list, [mock.call(42), mock.call(41)])
        self.assertEqual(close_mock.call_args_list, [mock.call(42), mock.call(41)])

    def test_evidence_write_refuses_preexisting_path_without_overwrite(self) -> None:
        with mock.patch.object(
            remote_buildkit, "open_evidence_directory", return_value=41
        ), mock.patch.object(
            remote_buildkit.os, "open", side_effect=FileExistsError(errno.EEXIST, "exists")
        ), mock.patch.object(remote_buildkit.os, "close") as close_mock:
            with self.assertRaisesRegex(remote_buildkit.BoundaryError, "Refusing to replace"):
                remote_buildkit.write_evidence(
                    PurePosixPath("/workspace"),
                    PurePosixPath("artifacts/evidence"),
                    "buildkit-primary.log",
                    "content",
                )
        close_mock.assert_called_once_with(41)

    def test_evidence_write_rejects_hardlink_or_identity_drift(self) -> None:
        regular = stat.S_IFREG | 0o600
        before = SimpleNamespace(st_mode=regular, st_nlink=1, st_dev=1, st_ino=2, st_size=0)
        hardlinked = SimpleNamespace(st_mode=regular, st_nlink=2, st_dev=1, st_ino=2, st_size=1)
        with mock.patch.object(
            remote_buildkit, "open_evidence_directory", return_value=41
        ), mock.patch.object(remote_buildkit.os, "open", return_value=42), mock.patch.object(
            remote_buildkit.os, "fstat", side_effect=(before, hardlinked)
        ), mock.patch.object(remote_buildkit.os, "write", return_value=1), mock.patch.object(
            remote_buildkit.os, "fsync"
        ), mock.patch.object(remote_buildkit.os, "close"):
            with self.assertRaisesRegex(remote_buildkit.BoundaryError, "unsafe link count"):
                remote_buildkit.write_evidence(
                    PurePosixPath("/workspace"),
                    PurePosixPath("artifacts/evidence"),
                    "buildkit-primary.log",
                    "x",
                )

    def test_validate_inspection_requires_remote_driver(self) -> None:
        with self.assertRaisesRegex(remote_buildkit.BoundaryError, "remote driver"):
            remote_buildkit.validate_inspection("Driver: docker-container\n", valid_container())

    def test_validate_inspection_rejects_entitlement_evidence(self) -> None:
        for token in remote_buildkit.FORBIDDEN_ENTITLEMENTS:
            with self.subTest(token=token), self.assertRaisesRegex(
                remote_buildkit.BoundaryError, "forbidden entitlements"
            ):
                remote_buildkit.validate_inspection(
                    f"Driver: remote\nStatus: {token}\n",
                    valid_container(),
                )

    def test_validate_inspection_rejects_host_network_or_command_drift(self) -> None:
        for path, value in (("network", "host"), ("command", ["--debug"])):
            record = json.loads(valid_container())
            if path == "network":
                record[0]["HostConfig"]["NetworkMode"] = value
            else:
                record[0]["Config"]["Cmd"] = value
            with self.subTest(path=path), self.assertRaisesRegex(
                remote_buildkit.BoundaryError, "contract mismatch"
            ):
                remote_buildkit.validate_inspection("Driver: remote\n", json.dumps(record))

    def test_cleanup_removes_both_resources_and_verifies_absence(self) -> None:
        container = "coding-agent-primary-buildkit-123-1"
        builder = "coding-agent-primary-123-1"
        with mock.patch.object(
            remote_buildkit, "resource_exists", side_effect=(True, True, False, False)
        ) as exists, mock.patch.object(remote_buildkit, "run") as run:
            remote_buildkit.cleanup(container, builder)
        self.assertEqual(exists.call_count, 4)
        self.assertEqual(
            [call.args[0] for call in run.call_args_list],
            [
                ("docker", "buildx", "rm", builder),
                ("docker", "container", "rm", "--force", container),
            ],
        )

    def test_cleanup_fails_if_builder_survives(self) -> None:
        with mock.patch.object(
            remote_buildkit, "resource_exists", side_effect=(True, False, True)
        ), mock.patch.object(remote_buildkit, "run"):
            with self.assertRaisesRegex(remote_buildkit.BoundaryError, "survived explicit cleanup"):
                remote_buildkit.cleanup(
                    "coding-agent-primary-buildkit-123-1",
                    "coding-agent-primary-123-1",
                )

    def test_invalid_resource_names_and_relative_github_output_fail_closed(self) -> None:
        for value in ("", "UPPERCASE", "../escape", "name with space", "a" * 129):
            with self.subTest(value=value), self.assertRaises(remote_buildkit.BoundaryError):
                remote_buildkit.validate_name(value, "resource")
        with self.assertRaisesRegex(remote_buildkit.BoundaryError, "must be an absolute"):
            remote_buildkit.write_github_output(Path("relative-output"), "container")


if __name__ == "__main__":
    unittest.main()
