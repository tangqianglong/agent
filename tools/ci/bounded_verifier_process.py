"""Bounded diagnostics for an owned trusted verifier, not a process-tree sandbox.

Use only public asyncio subprocess transports: collect at most the configured
bytes per pipe, then reject rather than truncate. Close parent pipe endpoints on
failure so inherited descendant pipes cannot extend the owned-child deadline.
Descendants are not discovered or killed. The caller still owns tool admission.
"""
from __future__ import annotations

import asyncio
from enum import Enum
import math
import os
from pathlib import Path
import subprocess

REJECTION = "Verifier process failed its bounded execution contract."
CLEANUP_TIMEOUT_SECONDS = 5.0


class FailureReason(Enum):
    EXECUTION = "execution"
    TIMEOUT = "timeout"
    OUTPUT_LIMIT = "output-limit"
    NOT_FOUND = "not-found"
    START = "start"
    CLEANUP = "cleanup"


class BoundedProcessError(subprocess.SubprocessError):
    def __init__(self, reason: FailureReason = FailureReason.EXECUTION) -> None:
        super().__init__(REJECTION)
        # Fixed categories only; the exception text never exposes command, path or output.
        self.reason = reason


class _Capture(asyncio.SubprocessProtocol):
    def __init__(self, loop: asyncio.AbstractEventLoop, maximum: int) -> None:
        self.maximum = maximum
        self.buffers = {1: bytearray(), 2: bytearray()}
        self.open_pipes = {1, 2}
        self.transport = None
        self.failed = False
        self.reason = FailureReason.EXECUTION
        self.done = loop.create_future()
        self.exited = loop.create_future()

    def connection_made(self, transport) -> None:
        self.transport = transport

    def reject(self, reason: FailureReason = FailureReason.EXECUTION) -> None:
        if self.failed:
            return
        self.failed = True
        self.reason = reason
        for buffer in self.buffers.values():
            buffer.clear()
        if not self.done.done():
            self.done.set_result(None)

    def pipe_data_received(self, fd: int, data: bytes) -> None:
        if self.failed:
            return
        if fd not in self.buffers:
            self.reject()
            return
        if len(data) > self.maximum - len(self.buffers[fd]):
            self.reject(FailureReason.OUTPUT_LIMIT)
            return
        self.buffers[fd].extend(data)

    def pipe_connection_lost(self, fd: int, exc: Exception | None) -> None:
        if fd not in self.open_pipes:
            return
        self.open_pipes.remove(fd)
        if exc is not None:
            self.reject()
        self.complete_if_drained()

    def process_exited(self) -> None:
        if not self.exited.done():
            self.exited.set_result(None)
        self.complete_if_drained()

    def connection_lost(self, exc: Exception | None) -> None:
        if exc is not None:
            self.reject()

    def complete_if_drained(self) -> None:
        # An exit is not an EOF: accept only after both diagnostic pipes close.
        if self.exited.done() and not self.open_pipes and not self.done.done():
            self.done.set_result(None)


async def _run(command: list[str], *, cwd: Path, env: dict[str, str],
               timeout: float, maximum: int, executable: str | None = None) -> subprocess.CompletedProcess[bytes]:
    loop = asyncio.get_running_loop()
    capture = _Capture(loop, maximum)
    deadline = loop.time() + timeout
    try:
        flags = subprocess.CREATE_NO_WINDOW if os.name == "nt" else 0
        try:
            await asyncio.wait_for(loop.subprocess_exec(
                lambda: capture, *command, cwd=cwd, env=env,
                stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
                close_fds=True, creationflags=flags, shell=False, executable=executable), timeout)
        except FileNotFoundError:
            raise BoundedProcessError(FailureReason.NOT_FOUND) from None
        except TimeoutError:
            raise
        except OSError:
            raise BoundedProcessError(FailureReason.START) from None
        await asyncio.wait_for(asyncio.shield(capture.done), max(0, deadline - loop.time()))
        if capture.failed or capture.transport.get_returncode() is None:
            raise BoundedProcessError(capture.reason) from None
        completed = subprocess.CompletedProcess(
            command, capture.transport.get_returncode(),
            bytes(capture.buffers[1]), bytes(capture.buffers[2]))
        # wait_for can accept an already-completed future even at zero remaining
        # time. Delayed timer delivery must not authorize a late result; include
        # materialization of the bounded bytes in the same monotonic deadline.
        if loop.time() >= deadline:
            raise BoundedProcessError(FailureReason.TIMEOUT) from None
        return completed
    except TimeoutError:
        raise BoundedProcessError(FailureReason.TIMEOUT) from None
    finally:
        transport = capture.transport
        if transport is not None:
            # Public SubprocessTransport.close() kills an unexited owned child
            # and closes all parent pipe transports. Do not wait for pipe EOF:
            # a descendant may still hold an inherited write endpoint.
            cleanup_deadline = loop.time() + CLEANUP_TIMEOUT_SECONDS
            try:
                try:
                    transport.close()
                finally:
                    await asyncio.wait_for(asyncio.shield(capture.exited),
                                           max(0, cleanup_deadline - loop.time()))
                # An already-completed exit future or delayed callback must not
                # authorize cleanup after its budget, including close() time.
                if loop.time() >= cleanup_deadline:
                    raise BoundedProcessError(FailureReason.CLEANUP) from None
            except (OSError, ValueError, RuntimeError, TimeoutError):
                # Cleanup failure dominates even a successful/previously timed-out run.
                raise BoundedProcessError(FailureReason.CLEANUP) from None


def run_bounded(command: list[str], *, cwd: Path, env: dict[str, str],
                timeout: float, maximum: int, executable: str | None = None) -> subprocess.CompletedProcess[bytes]:
    """Return complete bounded bytes or a fixed redacted error; never partial success.

    This synchronous CLI boundary deliberately rejects an already-running event
    loop rather than creating a coroutine or worker thread that cannot be joined.
    A timeout covers launch and pipe EOF, plus a separate bounded cleanup period.
    """
    if (type(maximum) is not int or maximum <= 0 or
            type(timeout) not in (int, float) or not math.isfinite(timeout) or timeout <= 0):
        raise BoundedProcessError()
    try:
        asyncio.get_running_loop()
    except RuntimeError:
        pass
    else:
        raise BoundedProcessError()
    try:
        # Windows subprocess support requires Proactor, even if an embedding caller
        # configured a Selector policy. Do not modify that caller's global policy.
        factory = asyncio.ProactorEventLoop if os.name == "nt" else asyncio.new_event_loop
        with asyncio.Runner(loop_factory=factory) as runner:
            return runner.run(_run(command, cwd=cwd, env=env, timeout=timeout, maximum=maximum, executable=executable))
    except BoundedProcessError:
        raise
    except (OSError, ValueError, RuntimeError, TimeoutError, subprocess.SubprocessError):
        raise BoundedProcessError() from None
