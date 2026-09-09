#!/usr/bin/env python3
"""Run one native process with bounded binary capture, deadline and cleanup."""

from __future__ import annotations

import argparse
import os
import shutil
import sys
from pathlib import Path

if __package__:
    from .bounded_verifier_process import BoundedProcessError, FailureReason, run_bounded
else:
    from bounded_verifier_process import BoundedProcessError, FailureReason, run_bounded

MAX_TIMEOUT_SECONDS = 3600.0
MAX_OUTPUT_BYTES = 4 * 1024 * 1024
CAPTURE_FAILURE_EXIT_CODE = 125
TIMEOUT_EXIT_CODE = 124
NOT_FOUND_EXIT_CODE = 127
UNSAFE_EXECUTABLE_EXIT_CODE = 126


class UnsafeNativeExecutableError(ValueError):
    """A resolved Windows target could cause implicit script dispatch."""


def resolve_native_executable(command: str) -> str | None:
    if sys.platform != "win32":
        # Preserve POSIX exec/search semantics, including explicit shebang scripts.
        return None

    resolved = shutil.which(command)
    if resolved is None:
        raise FileNotFoundError
    try:
        executable = Path(resolved).resolve(strict=True)
    except RuntimeError:
        # Python 3.12 reports symlink loops as RuntimeError rather than OSError.
        raise OSError from None
    if executable.suffix.casefold() not in (".exe", ".com"):
        # Windows can route .cmd/.bat through a shell even with shell=False.
        # Check the resolved target, not argv[0] or its apparent extension.
        raise UnsafeNativeExecutableError
    return str(executable)


def parse_args(argv: list[str]) -> tuple[float, list[str]]:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--timeout-seconds", required=True, type=float)
    parser.add_argument("command", nargs=argparse.REMAINDER)
    args = parser.parse_args(argv)

    timeout_seconds = args.timeout_seconds
    if not 0 < timeout_seconds <= MAX_TIMEOUT_SECONDS:
        parser.error(
            f"--timeout-seconds must be greater than 0 and at most {MAX_TIMEOUT_SECONDS:g}"
        )

    command = list(args.command)
    if command and command[0] == "--":
        command.pop(0)
    if not command or not command[0].strip():
        parser.error("a command is required after --")

    return timeout_seconds, command


def write_captured(stdout: bytes, stderr: bytes) -> None:
    if stdout:
        sys.stdout.buffer.write(stdout)
        sys.stdout.buffer.flush()
    if stderr:
        sys.stderr.buffer.write(stderr)
        sys.stderr.buffer.flush()


def run(timeout_seconds: float, command: list[str]) -> int:
    executable_name = Path(command[0]).name or "native-process"
    try:
        completed = run_bounded(
            command,
            cwd=Path.cwd(),
            env=dict(os.environ),
            executable=resolve_native_executable(command[0]),
            timeout=timeout_seconds,
            maximum=MAX_OUTPUT_BYTES,
        )
    except BoundedProcessError as exc:
        # Never forward partial bytes after timeout, overflow or cleanup failure.
        if exc.reason is FailureReason.TIMEOUT:
            print(
                f"Bounded process timed out after {timeout_seconds:g} seconds: {executable_name}",
                file=sys.stderr,
            )
            return TIMEOUT_EXIT_CODE
        if exc.reason is FailureReason.NOT_FOUND:
            print(f"Bounded process executable was not found: {executable_name}", file=sys.stderr)
            return NOT_FOUND_EXIT_CODE
        if exc.reason is FailureReason.START:
            print(f"Bounded process could not start {executable_name}: native launch failure", file=sys.stderr)
            return NOT_FOUND_EXIT_CODE
        print("Bounded process failed its bounded capture or cleanup contract.", file=sys.stderr)
        return CAPTURE_FAILURE_EXIT_CODE
    except UnsafeNativeExecutableError:
        print("Bounded process requires a native Windows executable (.exe or .com).", file=sys.stderr)
        return UNSAFE_EXECUTABLE_EXIT_CODE
    except FileNotFoundError:
        print(f"Bounded process executable was not found: {executable_name}", file=sys.stderr)
        return NOT_FOUND_EXIT_CODE
    except OSError as exc:
        print(
            f"Bounded process could not start {executable_name}: {type(exc).__name__}",
            file=sys.stderr,
        )
        return NOT_FOUND_EXIT_CODE

    write_captured(completed.stdout, completed.stderr)
    return completed.returncode if completed.returncode >= 0 else 128 + abs(completed.returncode)


def main(argv: list[str] | None = None) -> int:
    timeout_seconds, command = parse_args(sys.argv[1:] if argv is None else argv)
    return run(timeout_seconds, command)


if __name__ == "__main__":
    raise SystemExit(main())
