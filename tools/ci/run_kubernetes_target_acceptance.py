#!/usr/bin/env python3
"""Run a fail-closed, read-only acceptance snapshot against an exact Kubernetes target."""

from __future__ import annotations

import argparse
import base64
import binascii
import ctypes
import datetime as dt
import errno
import hashlib
import json
import os
import re
import stat
import subprocess
import sys
import time
import urllib.parse
import uuid
from dataclasses import dataclass
from pathlib import Path
from typing import Any, Iterable

try:
    import fcntl
except ImportError:  # pragma: no cover - imported only by Windows contract tests
    fcntl = None  # type: ignore[assignment]

import kubernetes_network_policy_contract as network_policy_contract
import validate_kubernetes_target_acceptance as contract

REQUEST_TIMEOUT_SECONDS = 30
ROLLOUT_TIMEOUT_SECONDS = 900
COMMAND_TIMEOUT_SECONDS = 60
MAX_COMMAND_OUTPUT_BYTES = 8 * 1024 * 1024
MAX_COMMAND_INPUT_BYTES = 2 * 1024 * 1024
MAX_HEALTH_BODY_BYTES = 128 * 1024
MAX_KUBECTL_BYTES = 512 * 1024 * 1024
MAX_KUBECONFIG_BYTES = 2 * 1024 * 1024
MAX_CLUSTER_CA_BYTES = 1024 * 1024
MAX_STATIC_TOKEN_BYTES = 16 * 1024
MAX_TOKEN_AUDIENCE_BYTES = 2048
MAX_TOKEN_LIFETIME_SECONDS = 3600
MAX_TOKEN_AGE_AT_AUDIT_SECONDS = 300
MIN_TOKEN_REMAINING_SECONDS = (2 * ROLLOUT_TIMEOUT_SECONDS) + 600
TOKEN_CLOCK_SKEW_SECONDS = 30
ALLOWED_TOKEN_ALGORITHMS = frozenset({"RS256", "ES256", "ES384", "ES512"})
MAX_PRIVATE_CACHE_ENTRIES = 4096
MAX_PRIVATE_CACHE_BYTES = 128 * 1024 * 1024
MAX_PRIVATE_CACHE_DEPTH = 16
PRIVATE_RUNTIME_PREFIX = ".coding-agent-target-acceptance-"
PRIVATE_RUNTIME_NAME = re.compile(r"\.coding-agent-target-acceptance-[0-9a-f]{32}", re.ASCII)
PRIVATE_RUNTIME_OWNER_NAME = "owner.json"
PRIVATE_RUNTIME_OWNER_SCHEMA = "coding-agent-target-acceptance-runtime-owner/v1"
MAX_PRIVATE_RUNTIME_OWNER_BYTES = 1024
MAX_PROC_STAT_BYTES = 4096
MIN_STALE_RUNTIME_AGE_SECONDS = 3600
DEFAULT_STALE_RUNTIME_AGE_SECONDS = 7200
MAX_STALE_RUNTIME_AGE_SECONDS = 7 * 24 * 60 * 60
MAX_STALE_RUNTIME_FUTURE_SKEW_SECONDS = 300
MAX_STALE_RUNTIME_SCAN_ENTRIES = 4096
MAX_STALE_RUNTIME_CANDIDATES = 256
MAX_STALE_RUNTIME_REAPS = 16
MAX_STALE_RUNTIME_TOTAL_BYTES = 1024 * 1024 * 1024
DEFAULT_STALE_RUNTIME_REAP_SECONDS = 30
MAX_STALE_RUNTIME_REAP_SECONDS = 300
IMAGE_ID = re.compile(
    r"^(?:sha256:[0-9a-f]{64}|[a-z][a-z0-9+.-]*://sha256:[0-9a-f]{64}|.+@sha256:[0-9a-f]{64})$",
    re.ASCII,
)
JWT_TOKEN = re.compile(
    r"^[A-Za-z0-9_-]{1,8192}\.[A-Za-z0-9_-]{1,8192}\.[A-Za-z0-9_-]{1,8192}$",
    re.ASCII,
)
EXPECTED_POD_SECURITY_LABELS = {
    "pod-security.kubernetes.io/enforce": "restricted",
    "pod-security.kubernetes.io/enforce-version": "v1.36",
    "pod-security.kubernetes.io/audit": "restricted",
    "pod-security.kubernetes.io/audit-version": "v1.36",
    "pod-security.kubernetes.io/warn": "restricted",
    "pod-security.kubernetes.io/warn-version": "v1.36",
}
EXPECTED_HTTP_TRANSPORT_CONFIGURATION = {
    "AgentHttpTransport__AllowResponseHeaderCompression": "false",
    "AgentHttpTransport__AllowSynchronousIo": "false",
    "AgentHttpTransport__AllowHostHeaderOverride": "false",
    "AgentHttpTransport__AllowAlternateSchemes": "false",
    "AgentHttpTransport__MaxRequestBodyBytes": "131072",
    "AgentHttpTransport__MaxRequestBufferBytes": "131072",
    "AgentHttpTransport__MaxResponseBufferBytes": "65536",
    "AgentHttpTransport__MaxRequestLineSize": "8192",
    "AgentHttpTransport__MaxRequestHeadersTotalSize": "16384",
    "AgentHttpTransport__MaxRequestHeaderCount": "64",
    "AgentHttpTransport__Http2MaxRequestHeaderFieldSize": "16384",
    "AgentHttpTransport__RequestHeadersTimeoutSeconds": "15",
    "AgentHttpTransport__KeepAliveTimeoutSeconds": "75",
    "AgentHttpTransport__MinRequestBodyDataRateBytesPerSecond": "1024",
    "AgentHttpTransport__MinRequestBodyDataRateGracePeriodSeconds": "10",
    "AgentHttpTransport__MinResponseDataRateBytesPerSecond": "1024",
    "AgentHttpTransport__MinResponseDataRateGracePeriodSeconds": "10",
    "AgentHttpTransport__MaxConcurrentConnections": "256",
    "AgentHttpTransport__ManagementMaxConcurrentConnections": "8",
    "AgentHttpTransport__OperatorMaxConcurrentConnections": "32",
    "AgentHttpTransport__MaxConcurrentUpgradedConnections": "0",
    "AgentHttpTransport__Http2MaxStreamsPerConnection": "32",
    "AgentHttpTransport__Http2HeaderTableSize": "0",
    "AgentHttpTransport__Http2MaxFrameSize": "16384",
    "AgentHttpTransport__Http2KeepAlivePingDelaySeconds": "30",
    "AgentHttpTransport__Http2KeepAlivePingTimeoutSeconds": "20",
    "AgentHttpTransport__Http2InitialConnectionWindowSize": "262144",
    "AgentHttpTransport__Http2InitialStreamWindowSize": "131072",
    "AgentHttpTransport__SocketBacklog": "128",
    "AgentHttpTransport__SocketMaxReadBufferBytes": "131072",
    "AgentHttpTransport__SocketMaxWriteBufferBytes": "65536",
    "AgentHttpTransport__SocketWaitForDataBeforeAllocatingBuffer": "true",
    "AgentHttpTransport__SocketNoDelay": "true",
    "AgentHttpTransport__SocketUnsafePreferInlineScheduling": "false",
}
EXPECTED_MANAGEMENT_LISTENER_CONFIGURATION = {
    "AgentManagementListener__Enabled": "true",
    "AgentManagementListener__PublicPort": "8080",
    "AgentManagementListener__Port": "8081",
}
EXPECTED_OPERATOR_LISTENER_CONFIGURATION = {
    "AgentOperatorListener__Enabled": "true",
    "AgentOperatorListener__PublicPort": "8080",
    "AgentOperatorListener__Port": "8443",
    "AgentOperatorListener__TlsHandshakeTimeoutSeconds": "5",
    "AgentOperatorListener__ServerCertificatePath": "/var/run/secrets/coding-agent/operator-server/current/cert.pem",
    "AgentOperatorListener__ServerPrivateKeyPath": "/var/run/secrets/coding-agent/operator-server/current/key.pem",
    "AgentOperatorListener__ClientCertificateAuthorityPath": "/var/run/secrets/coding-agent/operator-server/current/ca.pem",
    "AgentOperatorListener__MaterialGenerationPath": "/var/run/secrets/coding-agent/operator-server/current/generation",
    "AgentOperatorListener__ServerCertificateDnsName": "coding-agent-operator.coding-agent-system.svc",
    "AgentOperatorListener__ReloadIntervalSeconds": "5",
    "AgentOperatorListener__MaximumStaleDurationSeconds": "120",
    "AgentOperatorListener__ExpiryWarningSeconds": "900",
}
EXPECTED_SHARED_CONFIGURATION = {
    "ASPNETCORE_ENVIRONMENT": "Production",
    **EXPECTED_MANAGEMENT_LISTENER_CONFIGURATION,
    "AgentReadiness__HardDeadlineSeconds": "6",
    "AgentReadiness__MaximumConcurrentWaiters": "64",
    **EXPECTED_HTTP_TRANSPORT_CONFIGURATION,
    "AgentConversations__Provider": "SqlServer",
    "AgentJournal__Provider": "SqlServer",
    "AgentJobs__Provider": "SqlServer",
    "OpenTelemetry__Enabled": "true",
    "OpenTelemetry__RequireExporterInProduction": "true",
    "OpenTelemetry__RequireMutualTlsInProduction": "true",
    "OpenTelemetry__Otlp__Enabled": "true",
    "OpenTelemetry__Otlp__Endpoint": "https://otel-collector.observability.svc.cluster.local:4317",
    "OpenTelemetry__Otlp__AllowInsecureEndpoint": "false",
    "OpenTelemetry__Otlp__TlsCaCertificatePath": "/var/run/secrets/coding-agent/otlp-client/ca.pem",
    "OpenTelemetry__Otlp__TlsClientCertificatePath": "/var/run/secrets/coding-agent/otlp-client/cert.pem",
    "OpenTelemetry__Otlp__TlsClientKeyPath": "/var/run/secrets/coding-agent/otlp-client/key.pem",
    "OpenTelemetry__Otlp__Compression": "None",
    "OpenTelemetry__Otlp__MetricTemporalityPreference": "Cumulative",
    "OpenTelemetry__Otlp__MetricDefaultHistogramAggregation": "ExplicitBucketHistogram",
}
EXPECTED_API_CONFIGURATION = {
    **EXPECTED_OPERATOR_LISTENER_CONFIGURATION,
    "AgentApi__RequireApiKey": "true",
    "AgentApi__EnableSynchronousRuns": "false",
    "AgentApi__RequireHumanApproval": "true",
    "AgentJobs__MaxConcurrentEventStreams": "64",
    "AgentJobs__EventStreamRetryAfterSeconds": "1",
    "AgentSubmissionAdmission__Provider": "SqlServer",
    "AgentSubmissionAdmission__Mode": "Frozen",
}
CONTROLLED_SHARED_ROLE_AND_WORKLOAD_SETTINGS = frozenset(
    {
        *EXPECTED_HTTP_TRANSPORT_CONFIGURATION,
        *EXPECTED_MANAGEMENT_LISTENER_CONFIGURATION,
    }
)
CONTROLLED_API_ROLE_AND_WORKLOAD_SETTINGS = frozenset(
    EXPECTED_OPERATOR_LISTENER_CONFIGURATION
)
CONTROLLED_OTLP_ROLE_AND_WORKLOAD_SETTINGS = frozenset(
    {
        "OpenTelemetry__RequireMutualTlsInProduction",
        "OpenTelemetry__Otlp__Endpoint",
        "OpenTelemetry__Otlp__AllowInsecureEndpoint",
        "OpenTelemetry__Otlp__TlsCaCertificatePath",
        "OpenTelemetry__Otlp__TlsClientCertificatePath",
        "OpenTelemetry__Otlp__TlsClientKeyPath",
        "OpenTelemetry__Otlp__Compression",
        "OpenTelemetry__Otlp__MetricTemporalityPreference",
        "OpenTelemetry__Otlp__MetricDefaultHistogramAggregation",
    }
)
FORBIDDEN_OTLP_TRANSPORT_ENVIRONMENT_VARIABLES = frozenset(
    {
        "OTEL_EXPORTER_OTLP_ENDPOINT",
        "OTEL_EXPORTER_OTLP_HEADERS",
        "OTEL_EXPORTER_OTLP_PROTOCOL",
        "OTEL_EXPORTER_OTLP_TIMEOUT",
        "OTEL_EXPORTER_OTLP_INSECURE",
        "OTEL_EXPORTER_OTLP_COMPRESSION",
        "OTEL_EXPORTER_OTLP_CERTIFICATE",
        "OTEL_EXPORTER_OTLP_CLIENT_CERTIFICATE",
        "OTEL_EXPORTER_OTLP_CLIENT_KEY",
        "OTEL_EXPORTER_OTLP_TRACES_ENDPOINT",
        "OTEL_EXPORTER_OTLP_TRACES_HEADERS",
        "OTEL_EXPORTER_OTLP_TRACES_PROTOCOL",
        "OTEL_EXPORTER_OTLP_TRACES_TIMEOUT",
        "OTEL_EXPORTER_OTLP_TRACES_INSECURE",
        "OTEL_EXPORTER_OTLP_TRACES_COMPRESSION",
        "OTEL_EXPORTER_OTLP_TRACES_CERTIFICATE",
        "OTEL_EXPORTER_OTLP_TRACES_CLIENT_CERTIFICATE",
        "OTEL_EXPORTER_OTLP_TRACES_CLIENT_KEY",
        "OTEL_EXPORTER_OTLP_METRICS_ENDPOINT",
        "OTEL_EXPORTER_OTLP_METRICS_HEADERS",
        "OTEL_EXPORTER_OTLP_METRICS_PROTOCOL",
        "OTEL_EXPORTER_OTLP_METRICS_TIMEOUT",
        "OTEL_EXPORTER_OTLP_METRICS_INSECURE",
        "OTEL_EXPORTER_OTLP_METRICS_COMPRESSION",
        "OTEL_EXPORTER_OTLP_METRICS_CERTIFICATE",
        "OTEL_EXPORTER_OTLP_METRICS_CLIENT_CERTIFICATE",
        "OTEL_EXPORTER_OTLP_METRICS_CLIENT_KEY",
        "OTEL_EXPORTER_OTLP_METRICS_TEMPORALITY_PREFERENCE",
        "OTEL_EXPORTER_OTLP_METRICS_DEFAULT_HISTOGRAM_AGGREGATION",
        "OTEL_EXPORTER_OTLP_LOGS_ENDPOINT",
        "OTEL_EXPORTER_OTLP_LOGS_HEADERS",
        "OTEL_EXPORTER_OTLP_LOGS_PROTOCOL",
        "OTEL_EXPORTER_OTLP_LOGS_TIMEOUT",
        "OTEL_EXPORTER_OTLP_LOGS_INSECURE",
        "OTEL_EXPORTER_OTLP_LOGS_COMPRESSION",
        "OTEL_EXPORTER_OTLP_LOGS_CERTIFICATE",
        "OTEL_EXPORTER_OTLP_LOGS_CLIENT_CERTIFICATE",
        "OTEL_EXPORTER_OTLP_LOGS_CLIENT_KEY",
    }
)
FORBIDDEN_RUNTIME_INSTRUMENTATION_ENVIRONMENT_VARIABLES = frozenset(
    {
        "CORECLR_ENABLE_PROFILING",
        "CORECLR_PROFILER",
        "CORECLR_PROFILER_PATH",
        "CORECLR_PROFILER_PATH_32",
        "CORECLR_PROFILER_PATH_64",
        "COR_ENABLE_PROFILING",
        "COR_PROFILER",
        "COR_PROFILER_PATH",
        "COR_PROFILER_PATH_32",
        "COR_PROFILER_PATH_64",
        "DOTNET_ADDITIONAL_DEPS",
        "DOTNET_SHARED_STORE",
        "DOTNET_STARTUP_HOOKS",
        "OTEL_CONFIG_FILE",
        "OTEL_EXPERIMENTAL_FILE_BASED_CONFIGURATION_ENABLED",
        "OTEL_LOGS_EXPORTER",
        "OTEL_METRICS_EXPORTER",
        "OTEL_TRACES_EXPORTER",
    }
)
FORBIDDEN_RUNTIME_INSTRUMENTATION_ENVIRONMENT_PREFIXES = (
    "OTEL_DOTNET_AUTO_",
    "OTEL_DOTNET_EXPERIMENTAL_",
)

TLS_FILE_ITEMS = [
    {"key": "ca.pem", "path": "ca.pem", "mode": 288},
    {"key": "cert.pem", "path": "cert.pem", "mode": 288},
    {"key": "key.pem", "path": "key.pem", "mode": 288},
]
TLS_INIT_SECURITY_CONTEXT = {
    "runAsNonRoot": True,
    "runAsUser": 1654,
    "runAsGroup": 1654,
    "allowPrivilegeEscalation": False,
    "readOnlyRootFilesystem": True,
    "capabilities": {"drop": ["ALL"]},
}
TLS_INIT_RESOURCES = {
    "requests": {"cpu": "10m", "memory": "16Mi", "ephemeral-storage": "1Mi"},
    "limits": {"cpu": "100m", "memory": "64Mi", "ephemeral-storage": "16Mi"},
}


class AcceptanceError(Exception):
    def __init__(self, category: str, message: str):
        if not contract.FAILURE_CATEGORY.fullmatch(category):
            raise ValueError("Acceptance failure category is invalid.")
        super().__init__(message)
        self.category = category


def require_production_platform() -> None:
    if os.name != "posix" or not sys.platform.startswith("linux") or not Path("/proc/self/fd").is_dir():
        raise AcceptanceError(
            "platform-unsupported",
            "Target acceptance requires a dedicated Linux runner with procfs handle binding.",
        )
    required_dir_fd_operations = (os.mkdir, os.open, os.rmdir, os.stat, os.unlink)
    required_open_flags = ("O_CLOEXEC", "O_DIRECTORY", "O_NOFOLLOW")
    if (
        any(operation not in os.supports_dir_fd for operation in required_dir_fd_operations)
        or os.scandir not in os.supports_fd
        or os.stat not in os.supports_follow_symlinks
        or any(not hasattr(os, flag) for flag in required_open_flags)
        or fcntl is None
        or not Path("/proc/sys/kernel/random/boot_id").is_file()
    ):
        raise AcceptanceError(
            "platform-unsupported",
            "Target acceptance requires complete POSIX dirfd, fd-scan, no-follow, close-on-exec, flock, and boot-identity support.",
        )


@dataclass(frozen=True)
class RoleSpec:
    role: str
    deployment: str
    component: str
    service_account: str
    config_map: str
    replicas: int
    strategy: str
    health_host: str
    readiness_checks: frozenset[str]


@dataclass(frozen=True)
class TlsMaterializerSpec:
    name: str
    source_volume: str
    material_volume: str
    source_root: str
    materialization_root: str
    application_root: str
    secret_name: str


@dataclass(frozen=True)
class PodObservation:
    role: str
    name: str
    uid: str
    token: str
    node: str
    node_token: str
    image_id_token: str


@dataclass(frozen=True)
class LocalInputSnapshot:
    kubectl_bytes: bytes
    kubeconfig_bytes: bytes
    kubectl_name: str


@dataclass
class PrivateRuntime:
    directory: Path
    kubectl: Path
    kubeconfig: Path
    cache: Path
    owner_marker: Path
    owner_lock_fd: int | None = None


@dataclass(frozen=True)
class RuntimeOwner:
    runtime_id: str
    owner_pid: int
    owner_start_ticks: int
    boot_id: str
    owner_uid: int
    created_at_unix_seconds: int
    kubectl_name: str


@dataclass(frozen=True)
class ProcessIncarnation:
    state: str
    start_ticks: int


@dataclass(frozen=True)
class StaleRuntimeReapSummary:
    scanned_entries: int
    candidates: int
    reaped: int
    active: int
    too_young: int
    vanished: int
    retained: int
    retained_reasons: tuple[tuple[str, int], ...]
    removed_bytes: int


@dataclass(frozen=True)
class StaticTokenAudit:
    credential_id: str
    expires_at: int


class KubectlClient:
    def __init__(
        self,
        executable: Path,
        kubeconfig: Path,
        cache_directory: Path,
        context: str,
        namespace: str,
    ):
        self.executable = executable
        self.kubeconfig = kubeconfig
        self.cache_directory = cache_directory
        self.context = context
        self.namespace = namespace
        self._descriptors: tuple[int, ...] = ()
        self._descriptor_metadata: dict[int, os.stat_result] = {}
        self._descriptor_paths: dict[int, Path] = {}
        self._directory_descriptors: frozenset[int] = frozenset()
        executable_argument = str(executable)
        kubeconfig_argument = str(kubeconfig)
        cache_argument = str(cache_directory)
        runtime_argument = str(cache_directory.parent)
        if os.name == "posix":
            (
                executable_argument,
                kubeconfig_argument,
                cache_argument,
                runtime_argument,
            ) = self._bind_private_runtime_handles()

        # Build the child environment from an empty dictionary. Inheriting the
        # release runner environment would disclose unrelated CI/cloud secrets
        # and allow loader, proxy, profile, crash, or temporary-directory input
        # to influence a hash-pinned kubectl process.
        self.environment = {
            "LC_ALL": "C",
            "LANG": "C",
            "NO_COLOR": "1",
        }
        # kuberc can inject per-command defaults before explicit CLI arguments are
        # evaluated. Disable both names used by supported kubectl generations so
        # the reviewed command shape is independent of user preferences.
        self.environment["KUBECTL_KUBERC"] = "false"
        self.environment["KUBERC"] = "off"
        self.environment["HOME"] = runtime_argument
        self.environment["USERPROFILE"] = runtime_argument
        self.environment["XDG_CACHE_HOME"] = cache_argument
        self.environment["TMP"] = cache_argument
        self.environment["TEMP"] = cache_argument
        self.environment["TMPDIR"] = cache_argument
        self._executable_argument = executable_argument
        self._kubeconfig_argument = kubeconfig_argument
        self._cache_argument = cache_argument

    def _bind_private_runtime_handles(self) -> tuple[str, str, str, str]:
        if not Path("/proc/self/fd").is_dir():
            raise AcceptanceError(
                "platform-unsupported",
                "The release runner requires Linux procfs handle paths.",
            )
        if self.executable.parent != self.kubeconfig.parent or self.executable.parent != self.cache_directory.parent:
            raise AcceptanceError("runtime-input-changed", "Private kubectl inputs do not share one runtime root.")
        file_flags = os.O_RDONLY | getattr(os, "O_CLOEXEC", 0)
        directory_flags = file_flags | getattr(os, "O_DIRECTORY", 0)
        if hasattr(os, "O_NOFOLLOW"):
            file_flags |= os.O_NOFOLLOW
            directory_flags |= os.O_NOFOLLOW
        opened: list[int] = []
        try:
            runtime_descriptor = os.open(self.cache_directory.parent, directory_flags)
            opened.append(runtime_descriptor)
            executable_descriptor = os.open(self.executable, file_flags)
            opened.append(executable_descriptor)
            kubeconfig_descriptor = os.open(self.kubeconfig, file_flags)
            opened.append(kubeconfig_descriptor)
            cache_descriptor = os.open(self.cache_directory, directory_flags)
            opened.append(cache_descriptor)
            descriptors = (runtime_descriptor, executable_descriptor, kubeconfig_descriptor, cache_descriptor)
            metadata = {descriptor: os.fstat(descriptor) for descriptor in descriptors}
            if not stat.S_ISDIR(metadata[runtime_descriptor].st_mode):
                raise AcceptanceError("runtime-input-changed", "Private runtime handle is not a directory.")
            if not stat.S_ISDIR(metadata[cache_descriptor].st_mode):
                raise AcceptanceError("runtime-input-changed", "Private cache handle is not a directory.")
            for descriptor in (executable_descriptor, kubeconfig_descriptor):
                if not stat.S_ISREG(metadata[descriptor].st_mode) or metadata[descriptor].st_nlink != 1:
                    raise AcceptanceError("runtime-input-changed", "Private kubectl input handle is not singly linked.")
            self._descriptors = descriptors
            self._descriptor_metadata = metadata
            self._descriptor_paths = {
                runtime_descriptor: self.cache_directory.parent,
                executable_descriptor: self.executable,
                kubeconfig_descriptor: self.kubeconfig,
                cache_descriptor: self.cache_directory,
            }
            self._directory_descriptors = frozenset({runtime_descriptor, cache_descriptor})
            self._verify_runtime_binding()
        except AcceptanceError:
            for descriptor in reversed(opened):
                os.close(descriptor)
            raise
        except OSError as error:
            for descriptor in reversed(opened):
                os.close(descriptor)
            raise AcceptanceError("runtime-input-changed", "Private kubectl handles could not be opened safely.") from error
        return tuple(f"/proc/self/fd/{descriptor}" for descriptor in (
            executable_descriptor,
            kubeconfig_descriptor,
            cache_descriptor,
            runtime_descriptor,
        ))

    def _verify_runtime_binding(self) -> None:
        if not self._descriptors:
            return
        try:
            for descriptor in self._descriptors:
                expected = self._descriptor_metadata[descriptor]
                current_handle = os.fstat(descriptor)
                current_path = os.stat(self._descriptor_paths[descriptor], follow_symlinks=False)
                identity = stable_node_identity if descriptor in self._directory_descriptors else stable_file_identity
                if (
                    identity(current_handle) != identity(expected)
                    or stable_node_identity(current_path) != stable_node_identity(expected)
                    or has_reparse_point(current_path)
                ):
                    raise AcceptanceError(
                        "runtime-input-changed",
                        "Private kubectl runtime identity changed during acceptance.",
                    )
        except AcceptanceError:
            raise
        except OSError as error:
            raise AcceptanceError(
                "runtime-input-changed",
                "Private kubectl runtime could not be revalidated.",
            ) from error

    def close(self) -> None:
        descriptors = self._descriptors
        self._descriptors = ()
        self._descriptor_metadata = {}
        self._descriptor_paths = {}
        self._directory_descriptors = frozenset()
        for descriptor in reversed(descriptors):
            os.close(descriptor)

    def _base(self) -> list[str]:
        return [
            self._executable_argument,
            "--kubeconfig", self._kubeconfig_argument,
            "--context", self.context,
            "--cache-dir", self._cache_argument,
            f"--request-timeout={REQUEST_TIMEOUT_SECONDS}s",
        ]

    def _run(
        self,
        arguments: list[str],
        *,
        timeout_seconds: int = COMMAND_TIMEOUT_SECONDS,
        allowed_return_codes: frozenset[int] = frozenset({0}),
        category: str = "kubectl-command-failed",
        maximum_stdout_bytes: int = MAX_COMMAND_OUTPUT_BYTES,
        input_bytes: bytes | None = None,
    ) -> tuple[int, bytes, float]:
        if input_bytes is not None and len(input_bytes) > MAX_COMMAND_INPUT_BYTES:
            raise AcceptanceError(category, "kubectl input exceeds the reviewed acceptance limit.")
        command = self._base() + arguments
        started = time.monotonic()
        self._verify_runtime_binding()
        run_options: dict[str, object] = {
            "stdout": subprocess.PIPE,
            "stderr": subprocess.PIPE,
            "shell": False,
            "check": False,
            "timeout": timeout_seconds,
            "env": self.environment,
            "close_fds": True,
            "pass_fds": self._descriptors,
        }
        if input_bytes is None:
            run_options["stdin"] = subprocess.DEVNULL
        else:
            run_options["input"] = input_bytes
        try:
            completed = subprocess.run(command, **run_options)
        except subprocess.TimeoutExpired as error:
            self._verify_runtime_binding()
            raise AcceptanceError(category, "kubectl operation exceeded its reviewed deadline.") from error
        except OSError as error:
            self._verify_runtime_binding()
            raise AcceptanceError("kubectl-unavailable", "kubectl could not be executed.") from error
        self._verify_runtime_binding()
        elapsed_ms = round((time.monotonic() - started) * 1000, 3)
        if len(completed.stdout) > maximum_stdout_bytes or len(completed.stderr) > MAX_COMMAND_OUTPUT_BYTES:
            raise AcceptanceError(category, "kubectl returned output above the bounded acceptance limit.")
        if completed.returncode not in allowed_return_codes:
            raise AcceptanceError(category, "kubectl operation failed closed.")
        return completed.returncode, completed.stdout, elapsed_ms

    @staticmethod
    def _decode_text(content: bytes, category: str) -> str:
        try:
            text = content.decode("utf-8")
        except UnicodeDecodeError as error:
            raise AcceptanceError(category, "kubectl output was not valid UTF-8.") from error
        if "\x00" in text or "\r" in text:
            raise AcceptanceError(category, "kubectl output contained forbidden control bytes.")
        return text

    def text(self, arguments: list[str], *, category: str) -> str:
        _, content, _ = self._run(arguments, category=category)
        return self._decode_text(content, category).strip()

    def json(
        self,
        arguments: list[str],
        *,
        category: str,
        maximum_stdout_bytes: int = MAX_COMMAND_OUTPUT_BYTES,
    ) -> dict[str, Any]:
        _, content, _ = self._run(
            arguments,
            category=category,
            maximum_stdout_bytes=maximum_stdout_bytes,
        )
        try:
            value = strict_json_bytes(content)
        except ValueError as error:
            raise AcceptanceError(category, "kubectl returned malformed JSON.") from error
        return require_mapping(value, category, "kubectl JSON object")

    def resolved_kubeconfig(self) -> dict[str, Any]:
        return self.json(
            ["config", "view", "--raw", "--minify", "--output=json"],
            category="kubeconfig-policy-mismatch",
            maximum_stdout_bytes=MAX_KUBECONFIG_BYTES,
        )

    def whoami(self) -> dict[str, Any]:
        return self.json(
            ["auth", "whoami", "--output=json"],
            category="authorization-identity-mismatch",
        )

    def can_i(self, check: contract.PermissionCheck, target_namespace: str) -> bool:
        name = check.name
        resource = check.resource if name is None else f"{check.resource}/{name}"
        arguments = ["auth", "can-i", check.verb, resource]
        if check.subresource is not None:
            arguments.append(f"--subresource={check.subresource}")
        if check.namespaced:
            arguments.extend(["--namespace", target_namespace])
        return_code, content, _ = self._run(
            arguments,
            allowed_return_codes=frozenset({0, 1}),
            category="authorization-check-failed",
            maximum_stdout_bytes=128,
        )
        answer = self._decode_text(content, "authorization-check-failed").strip()
        if (return_code, answer) == (0, "yes"):
            return True
        if (return_code, answer) == (1, "no"):
            return False
        raise AcceptanceError("authorization-check-failed", "kubectl auth can-i returned an ambiguous result.")

    def rollout_status(self, deployment: str) -> None:
        self._run(
            [
                "rollout", "status", f"deployment/{deployment}",
                "--namespace", self.namespace,
                f"--timeout={ROLLOUT_TIMEOUT_SECONDS}s",
                "--watch=true",
            ],
            timeout_seconds=ROLLOUT_TIMEOUT_SECONDS + REQUEST_TIMEOUT_SECONDS,
            category="rollout-failed",
        )

    def get_object(self, resource: str, name: str, *, namespace: str | None = None) -> dict[str, Any]:
        arguments = ["get", resource, name]
        if namespace is not None:
            arguments.extend(["--namespace", namespace])
        arguments.extend(["--output=json"])
        return self.json(arguments, category="live-object-read-failed")

    def list_objects(self, resource: str, *, selector: str | None = None) -> dict[str, Any]:
        arguments = ["get", resource, "--namespace", self.namespace]
        if selector is not None:
            arguments.extend(["--selector", selector])
        arguments.extend(["--output=json"])
        return self.json(arguments, category="live-object-read-failed")

    def get_raw(self, path: str) -> tuple[bytes, float]:
        _, content, elapsed_ms = self._run(
            ["get", f"--raw={path}"],
            category="health-proxy-failed",
            maximum_stdout_bytes=MAX_HEALTH_BODY_BYTES,
        )
        if not content or len(content) > MAX_HEALTH_BODY_BYTES:
            raise AcceptanceError("health-invalid", "Health response size is outside the reviewed bounds.")
        return content, elapsed_ms

    def expect_raw_rejected(self, path: str) -> float:
        _, _, elapsed_ms = self._run(
            ["get", f"--raw={path}"],
            allowed_return_codes=frozenset({1}),
            category="public-health-exposed",
            maximum_stdout_bytes=MAX_HEALTH_BODY_BYTES,
        )
        return elapsed_ms


def strict_json_bytes(content: bytes) -> object:
    text = content.decode("utf-8")
    def pairs(values: list[tuple[str, Any]]) -> dict[str, Any]:
        result: dict[str, Any] = {}
        for key, value in values:
            if key in result:
                raise ValueError("duplicate JSON key")
            result[key] = value
        return result
    return json.loads(text, object_pairs_hook=pairs)


def require_mapping(value: object, category: str, context: str) -> dict[str, Any]:
    if not isinstance(value, dict) or not all(isinstance(key, str) for key in value):
        raise AcceptanceError(category, f"{context} is not an object.")
    return value


def require_list(value: object, category: str, context: str) -> list[Any]:
    if not isinstance(value, list):
        raise AcceptanceError(category, f"{context} is not an array.")
    return value


def require_string(value: object, category: str, context: str) -> str:
    if not isinstance(value, str) or not value or len(value) > 1024 or any(ord(ch) < 0x20 for ch in value):
        raise AcceptanceError(category, f"{context} is not a bounded string.")
    return value


def require_int(value: object, category: str, context: str, *, minimum: int = 0) -> int:
    if isinstance(value, bool) or not isinstance(value, int) or value < minimum:
        raise AcceptanceError(category, f"{context} is not a valid integer.")
    return value


def nested(value: dict[str, Any], *keys: str, default: object = None) -> object:
    current: object = value
    for key in keys:
        if not isinstance(current, dict) or key not in current:
            return default
        current = current[key]
    return current


def canonical_uuid(value: object, category: str, context: str) -> str:
    raw = require_string(value, category, context)
    try:
        parsed = uuid.UUID(raw)
    except ValueError as error:
        raise AcceptanceError(category, f"{context} is not a UUID.") from error
    if str(parsed) != raw:
        raise AcceptanceError(category, f"{context} is not canonical.")
    return raw


def current_effective_uid() -> int:
    getter = getattr(os, "geteuid", None)
    return int(getter()) if getter is not None else 0


def read_bounded_kernel_file(path: Path, maximum_bytes: int, context: str) -> bytes:
    flags = os.O_RDONLY | getattr(os, "O_CLOEXEC", 0)
    if hasattr(os, "O_NOFOLLOW"):
        flags |= os.O_NOFOLLOW
    descriptor: int | None = None
    try:
        descriptor = os.open(path, flags)
        content = os.read(descriptor, maximum_bytes + 1)
        if len(content) > maximum_bytes or os.read(descriptor, 1):
            raise AcceptanceError("runtime-owner-invalid", f"{context} exceeds its reviewed bound.")
        return content
    except AcceptanceError:
        raise
    except OSError as error:
        raise AcceptanceError("runtime-owner-invalid", f"{context} could not be read.") from error
    finally:
        if descriptor is not None:
            os.close(descriptor)


def read_linux_boot_id() -> str:
    content = read_bounded_kernel_file(Path("/proc/sys/kernel/random/boot_id"), 64, "Linux boot identity")
    try:
        value = content.decode("ascii").strip()
    except UnicodeDecodeError as error:
        raise AcceptanceError("runtime-owner-invalid", "Linux boot identity is not ASCII.") from error
    return canonical_uuid(value, "runtime-owner-invalid", "Linux boot identity")


def parse_process_stat(content: bytes, expected_pid: int) -> ProcessIncarnation:
    if not content or len(content) > MAX_PROC_STAT_BYTES or b"\x00" in content:
        raise AcceptanceError("runtime-owner-invalid", "Process stat content is outside the reviewed bound.")
    separator = content.rfind(b") ")
    prefix = f"{expected_pid} (".encode("ascii")
    if separator < len(prefix) or not content.startswith(prefix):
        raise AcceptanceError("runtime-owner-invalid", "Process stat identity is malformed.")
    fields = content[separator + 2:].strip().split()
    if len(fields) < 20:
        raise AcceptanceError("runtime-owner-invalid", "Process stat is missing the start-time field.")
    try:
        state = fields[0].decode("ascii")
        start_ticks = int(fields[19].decode("ascii"), 10)
    except (UnicodeDecodeError, ValueError) as error:
        raise AcceptanceError("runtime-owner-invalid", "Process stat contains an invalid owner incarnation.") from error
    if len(state) != 1 or not state.isalpha() or start_ticks < 1:
        raise AcceptanceError("runtime-owner-invalid", "Process stat contains an invalid owner incarnation.")
    return ProcessIncarnation(state=state, start_ticks=start_ticks)


def read_process_incarnation(pid: int) -> ProcessIncarnation | None:
    if pid < 1:
        raise AcceptanceError("runtime-owner-invalid", "Runtime owner PID is invalid.")
    path = Path("/proc") / str(pid) / "stat"
    try:
        content = read_bounded_kernel_file(path, MAX_PROC_STAT_BYTES, "Process stat")
    except AcceptanceError as error:
        if isinstance(error.__cause__, OSError) and error.__cause__.errno in (errno.ENOENT, errno.ESRCH):
            return None
        raise
    return parse_process_stat(content, pid)


def runtime_owner_bytes(owner: RuntimeOwner) -> bytes:
    document = {
        "bootId": owner.boot_id,
        "createdAtUnixSeconds": owner.created_at_unix_seconds,
        "kubectlName": owner.kubectl_name,
        "ownerPid": owner.owner_pid,
        "ownerStartTicks": owner.owner_start_ticks,
        "ownerUid": owner.owner_uid,
        "runtimeId": owner.runtime_id,
        "schema": PRIVATE_RUNTIME_OWNER_SCHEMA,
    }
    content = json.dumps(document, ensure_ascii=True, separators=(",", ":"), sort_keys=True).encode("ascii") + b"\n"
    if len(content) > MAX_PRIVATE_RUNTIME_OWNER_BYTES:
        raise AcceptanceError("runtime-owner-invalid", "Runtime owner marker exceeds its reviewed bound.")
    return content


def parse_runtime_owner(content: bytes, runtime_name: str) -> RuntimeOwner:
    category = "runtime-owner-invalid"
    if not content or len(content) > MAX_PRIVATE_RUNTIME_OWNER_BYTES:
        raise AcceptanceError(category, "Runtime owner marker size is outside the reviewed bound.")
    try:
        value = require_mapping(strict_json_bytes(content), category, "runtime owner marker")
    except (UnicodeDecodeError, ValueError, json.JSONDecodeError) as error:
        raise AcceptanceError(category, "Runtime owner marker is not strict UTF-8 JSON.") from error
    require_exact_keys(
        value,
        {
            "bootId",
            "createdAtUnixSeconds",
            "kubectlName",
            "ownerPid",
            "ownerStartTicks",
            "ownerUid",
            "runtimeId",
            "schema",
        },
        category,
        "runtime owner marker",
    )
    if value["schema"] != PRIVATE_RUNTIME_OWNER_SCHEMA:
        raise AcceptanceError(category, "Runtime owner marker schema is not supported.")
    runtime_id = canonical_uuid(value["runtimeId"], category, "runtime owner ID")
    if runtime_name != f"{PRIVATE_RUNTIME_PREFIX}{uuid.UUID(runtime_id).hex}":
        raise AcceptanceError(category, "Runtime owner marker does not match its directory identity.")
    kubectl_name = require_string(value["kubectlName"], category, "runtime kubectl name")
    if kubectl_name not in {"kubectl", "kubectl.exe"}:
        raise AcceptanceError(category, "Runtime kubectl name is not reviewed.")
    owner = RuntimeOwner(
        runtime_id=runtime_id,
        owner_pid=require_int(value["ownerPid"], category, "runtime owner PID", minimum=1),
        owner_start_ticks=require_int(
            value["ownerStartTicks"],
            category,
            "runtime owner start ticks",
            minimum=1,
        ),
        boot_id=canonical_uuid(value["bootId"], category, "runtime owner boot identity"),
        owner_uid=require_int(value["ownerUid"], category, "runtime owner UID"),
        created_at_unix_seconds=require_int(
            value["createdAtUnixSeconds"],
            category,
            "runtime creation time",
            minimum=1,
        ),
        kubectl_name=kubectl_name,
    )
    if runtime_owner_bytes(owner) != content:
        raise AcceptanceError(category, "Runtime owner marker is not canonical JSON.")
    return owner


def build_runtime_owner(runtime_id: str, kubectl_name: str) -> RuntimeOwner:
    if os.name == "posix" and sys.platform.startswith("linux"):
        boot_id = read_linux_boot_id()
        incarnation = read_process_incarnation(os.getpid())
        if incarnation is None:
            raise AcceptanceError("runtime-owner-invalid", "Current process incarnation disappeared.")
        start_ticks = incarnation.start_ticks
    else:
        # The production entrypoint rejects this path. Stable sentinels keep
        # pure cleanup contract tests portable on Windows.
        boot_id = str(uuid.UUID(int=0))
        start_ticks = 1
    return RuntimeOwner(
        runtime_id=canonical_uuid(runtime_id, "runtime-owner-invalid", "runtime owner ID"),
        owner_pid=os.getpid(),
        owner_start_ticks=start_ticks,
        boot_id=boot_id,
        owner_uid=current_effective_uid(),
        created_at_unix_seconds=int(time.time()),
        kubectl_name=kubectl_name,
    )


def require_exact_keys(
    value: dict[str, Any],
    expected: set[str],
    category: str,
    context: str,
) -> None:
    if set(value) != expected:
        raise AcceptanceError(category, f"{context} differs from the reviewed fail-closed shape.")


def has_reparse_point(metadata: os.stat_result) -> bool:
    marker = getattr(stat, "FILE_ATTRIBUTE_REPARSE_POINT", 0)
    return bool(marker and getattr(metadata, "st_file_attributes", 0) & marker)


def stable_file_identity(metadata: os.stat_result) -> tuple[int, int, int, int, int, int]:
    return (
        metadata.st_dev,
        metadata.st_ino,
        stat.S_IFMT(metadata.st_mode),
        metadata.st_size,
        metadata.st_mtime_ns,
        metadata.st_ctime_ns,
    )


def stable_node_identity(metadata: os.stat_result) -> tuple[int, int, int]:
    return (
        metadata.st_dev,
        metadata.st_ino,
        stat.S_IFMT(metadata.st_mode),
    )


def stable_read_regular_file(path: Path, label: str, maximum_bytes: int) -> tuple[bytes, os.stat_result]:
    try:
        before = os.lstat(path)
    except OSError as error:
        raise AcceptanceError("input-invalid", f"{label} could not be inspected.") from error
    if not stat.S_ISREG(before.st_mode) or has_reparse_point(before):
        raise AcceptanceError("input-invalid", f"{label} must be a regular non-reparse file.")
    if before.st_size <= 0 or before.st_size > maximum_bytes:
        raise AcceptanceError("input-invalid", f"{label} size is outside the reviewed bounds.")
    flags = os.O_RDONLY | getattr(os, "O_BINARY", 0) | getattr(os, "O_CLOEXEC", 0)
    if hasattr(os, "O_NOFOLLOW"):
        flags |= os.O_NOFOLLOW
    descriptor: int | None = None
    try:
        descriptor = os.open(path, flags)
        opened = os.fstat(descriptor)
        if stable_node_identity(opened) != stable_node_identity(before):
            raise AcceptanceError("input-changed", f"{label} changed before its stable read.")
        if not stat.S_ISREG(opened.st_mode) or opened.st_size <= 0 or opened.st_size > maximum_bytes:
            raise AcceptanceError("input-invalid", f"{label} size or type is outside the reviewed bounds.")
        chunks: list[bytes] = []
        total = 0
        while True:
            chunk = os.read(descriptor, min(1024 * 1024, maximum_bytes + 1 - total))
            if not chunk:
                break
            chunks.append(chunk)
            total += len(chunk)
            if total > maximum_bytes:
                raise AcceptanceError("input-invalid", f"{label} size is outside the reviewed bounds.")
        after_handle = os.fstat(descriptor)
    except AcceptanceError:
        raise
    except OSError as error:
        raise AcceptanceError("input-invalid", f"{label} could not be read safely.") from error
    finally:
        if descriptor is not None:
            os.close(descriptor)
    try:
        after_path = os.lstat(path)
    except OSError as error:
        raise AcceptanceError("input-changed", f"{label} changed during its stable read.") from error
    if (
        stable_file_identity(after_handle) != stable_file_identity(opened)
        or stable_file_identity(after_path) != stable_file_identity(before)
        or stable_node_identity(after_path) != stable_node_identity(opened)
        or has_reparse_point(after_path)
    ):
        raise AcceptanceError("input-changed", f"{label} changed during its stable read.")
    content = b"".join(chunks)
    if len(content) != opened.st_size:
        raise AcceptanceError("input-changed", f"{label} size changed during its stable read.")
    return content, opened

def validate_local_paths(
    kubectl: Path,
    kubeconfig: Path,
    output_directory: Path,
    expected_kubectl_sha256: str,
) -> LocalInputSnapshot:
    for label, path in (("kubectl", kubectl), ("kubeconfig", kubeconfig), ("output directory", output_directory)):
        if not path.is_absolute():
            raise AcceptanceError("input-invalid", f"{label} path must be absolute.")
    for label, path in (("kubectl", kubectl), ("kubeconfig", kubeconfig)):
        try:
            if path.resolve(strict=True) != path:
                raise AcceptanceError("input-invalid", f"{label} path must not traverse symlinks or aliases.")
        except OSError as error:
            raise AcceptanceError("input-invalid", f"{label} path could not be resolved.") from error
    kubectl_bytes, _ = stable_read_regular_file(kubectl, "kubectl", MAX_KUBECTL_BYTES)
    kubeconfig_bytes, kubeconfig_metadata = stable_read_regular_file(
        kubeconfig,
        "kubeconfig",
        MAX_KUBECONFIG_BYTES,
    )
    if os.name != "nt" and stat.S_IMODE(kubeconfig_metadata.st_mode) & 0o077:
        raise AcceptanceError("input-invalid", "kubeconfig must not grant group or world permissions.")
    observed = hashlib.sha256(kubectl_bytes).hexdigest()
    if observed != expected_kubectl_sha256:
        raise AcceptanceError("kubectl-identity-mismatch", "kubectl bytes differ from the expected SHA-256.")
    if os.path.lexists(output_directory):
        raise AcceptanceError("output-unsafe", "Evidence output directory already exists or is a symlink.")
    parent = output_directory.parent
    try:
        parent_metadata = os.lstat(parent)
        resolved_parent = parent.resolve(strict=True)
    except OSError as error:
        raise AcceptanceError("output-unsafe", "Evidence output parent could not be inspected.") from error
    if not stat.S_ISDIR(parent_metadata.st_mode) or has_reparse_point(parent_metadata):
        raise AcceptanceError("output-unsafe", "Evidence output parent must be an existing non-reparse directory.")
    if resolved_parent != parent:
        raise AcceptanceError("output-unsafe", "Evidence output parent must not traverse symlinks.")
    if os.name != "nt" and stat.S_IMODE(parent_metadata.st_mode) & 0o022:
        raise AcceptanceError("output-unsafe", "Evidence output parent must not grant group or world write access.")
    kubectl_name = "kubectl.exe" if kubectl.suffix.lower() == ".exe" else "kubectl"
    return LocalInputSnapshot(kubectl_bytes, kubeconfig_bytes, kubectl_name)


def write_private_file(path: Path, content: bytes, mode: int) -> None:
    flags = os.O_WRONLY | os.O_CREAT | os.O_EXCL | getattr(os, "O_BINARY", 0)
    if hasattr(os, "O_NOFOLLOW"):
        flags |= os.O_NOFOLLOW
    try:
        descriptor = os.open(path, flags, mode)
        with os.fdopen(descriptor, "wb") as stream:
            stream.write(content)
            stream.flush()
            os.fsync(stream.fileno())
        if os.name != "nt":
            path.chmod(mode)
        metadata = os.lstat(path)
    except OSError as error:
        raise AcceptanceError("runtime-snapshot-failed", "Private acceptance input could not be created.") from error
    if not stat.S_ISREG(metadata.st_mode) or has_reparse_point(metadata) or metadata.st_size != len(content):
        raise AcceptanceError("runtime-snapshot-failed", "Private acceptance input identity is invalid.")
    if os.name != "nt" and stat.S_IMODE(metadata.st_mode) != mode:
        raise AcceptanceError("runtime-snapshot-failed", "Private acceptance input permissions are invalid.")


def inspect_private_cache(
    root: Path,
) -> tuple[list[tuple[Path, os.stat_result]], list[tuple[Path, os.stat_result]]]:
    try:
        root_metadata = os.lstat(root)
        if not stat.S_ISDIR(root_metadata.st_mode) or has_reparse_point(root_metadata):
            raise AcceptanceError("runtime-cleanup-failed", "Private kubectl cache root identity is invalid.")
        pending = [(root, 0)]
        files: list[tuple[Path, os.stat_result]] = []
        directories: list[tuple[Path, os.stat_result]] = []
        entry_count = 0
        total_bytes = 0
        while pending:
            directory, depth = pending.pop()
            if depth > MAX_PRIVATE_CACHE_DEPTH:
                raise AcceptanceError("runtime-cleanup-failed", "Private kubectl cache exceeds its reviewed depth.")
            before = os.lstat(directory)
            if not stat.S_ISDIR(before.st_mode) or has_reparse_point(before):
                raise AcceptanceError("runtime-cleanup-failed", "Private kubectl cache directory identity is invalid.")
            entries = list(os.scandir(directory))
            after = os.lstat(directory)
            if stable_file_identity(after) != stable_file_identity(before):
                raise AcceptanceError("runtime-cleanup-failed", "Private kubectl cache changed while it was inspected.")
            directories.append((directory, before))
            for entry in entries:
                entry_count += 1
                if entry_count > MAX_PRIVATE_CACHE_ENTRIES:
                    raise AcceptanceError("runtime-cleanup-failed", "Private kubectl cache exceeds its reviewed entry limit.")
                path = directory / entry.name
                metadata = os.lstat(path)
                if has_reparse_point(metadata):
                    raise AcceptanceError("runtime-cleanup-failed", "Private kubectl cache contains a reparse entry.")
                if stat.S_ISREG(metadata.st_mode):
                    if metadata.st_nlink != 1:
                        raise AcceptanceError("runtime-cleanup-failed", "Private kubectl cache contains a hard-linked file.")
                    total_bytes += metadata.st_size
                    if total_bytes > MAX_PRIVATE_CACHE_BYTES:
                        raise AcceptanceError("runtime-cleanup-failed", "Private kubectl cache exceeds its reviewed byte limit.")
                    files.append((path, metadata))
                elif stat.S_ISDIR(metadata.st_mode):
                    pending.append((path, depth + 1))
                else:
                    raise AcceptanceError("runtime-cleanup-failed", "Private kubectl cache contains an unsupported entry type.")
        return files, directories
    except AcceptanceError:
        raise
    except OSError as error:
        raise AcceptanceError("runtime-cleanup-failed", "Private kubectl cache could not be inspected safely.") from error


def require_unchanged_cache_entry(path: Path, metadata: os.stat_result, *, directory: bool) -> None:
    current = os.lstat(path)
    if directory:
        unchanged = stable_node_identity(current) == stable_node_identity(metadata) and stat.S_ISDIR(current.st_mode)
    else:
        unchanged = stable_file_identity(current) == stable_file_identity(metadata) and stat.S_ISREG(current.st_mode)
    if not unchanged or has_reparse_point(current):
        raise AcceptanceError("runtime-cleanup-failed", "Private kubectl cache identity changed before cleanup.")


def cleanup_private_cache(
    files: list[tuple[Path, os.stat_result]],
    directories: list[tuple[Path, os.stat_result]],
) -> None:
    for path, metadata in files:
        require_unchanged_cache_entry(path, metadata, directory=False)
    for path, metadata in directories:
        require_unchanged_cache_entry(path, metadata, directory=True)
    for path, metadata in sorted(files, key=lambda item: len(item[0].parts), reverse=True):
        require_unchanged_cache_entry(path, metadata, directory=False)
        os.unlink(path)
    for path, metadata in sorted(directories, key=lambda item: len(item[0].parts), reverse=True):
        require_unchanged_cache_entry(path, metadata, directory=True)
        os.rmdir(path)


def private_directory_open_flags() -> int:
    flags = os.O_RDONLY | getattr(os, "O_DIRECTORY", 0) | getattr(os, "O_CLOEXEC", 0)
    if hasattr(os, "O_NOFOLLOW"):
        flags |= os.O_NOFOLLOW
    return flags


def private_regular_open_flags() -> int:
    flags = os.O_RDONLY | getattr(os, "O_CLOEXEC", 0)
    if hasattr(os, "O_NOFOLLOW"):
        flags |= os.O_NOFOLLOW
    return flags


def open_safe_private_runtime_parent(parent: Path, category: str) -> tuple[int, os.stat_result]:
    if not parent.is_absolute():
        raise AcceptanceError(category, "Private runtime parent must be absolute.")
    try:
        path_metadata = os.stat(parent, follow_symlinks=False)
        resolved = parent.resolve(strict=True)
    except OSError as error:
        raise AcceptanceError(category, "Private runtime parent could not be inspected.") from error
    if (
        not stat.S_ISDIR(path_metadata.st_mode)
        or has_reparse_point(path_metadata)
        or resolved != parent
        or stat.S_IMODE(path_metadata.st_mode) & 0o022
        or getattr(path_metadata, "st_uid", current_effective_uid()) != current_effective_uid()
    ):
        raise AcceptanceError(category, "Private runtime parent is not a private, owned, canonical directory.")
    descriptor: int | None = None
    try:
        descriptor = os.open(parent, private_directory_open_flags())
        opened = os.fstat(descriptor)
        if stable_node_identity(opened) != stable_node_identity(path_metadata):
            raise AcceptanceError(category, "Private runtime parent handle identity changed.")
        return descriptor, opened
    except AcceptanceError:
        if descriptor is not None:
            os.close(descriptor)
        raise
    except OSError as error:
        if descriptor is not None:
            os.close(descriptor)
        raise AcceptanceError(category, "Private runtime parent could not be opened safely.") from error


def lock_private_runtime_descriptor(descriptor: int, *, nonblocking: bool) -> bool:
    if fcntl is None:
        raise AcceptanceError("platform-unsupported", "Private runtime ownership requires POSIX flock support.")
    operation = fcntl.LOCK_EX | (fcntl.LOCK_NB if nonblocking else 0)
    try:
        fcntl.flock(descriptor, operation)
        return True
    except OSError as error:
        if nonblocking and error.errno in (errno.EACCES, errno.EAGAIN):
            return False
        raise AcceptanceError("runtime-lock-failed", "Private runtime ownership lock could not be acquired.") from error


def release_private_runtime_lock(runtime: PrivateRuntime) -> None:
    descriptor = runtime.owner_lock_fd
    if descriptor is None:
        return
    runtime.owner_lock_fd = None
    try:
        if fcntl is not None:
            fcntl.flock(descriptor, fcntl.LOCK_UN)
    finally:
        os.close(descriptor)


def write_private_regular_at(
    parent_descriptor: int,
    name: str,
    content: bytes,
    mode: int,
    category: str,
) -> os.stat_result:
    flags = os.O_WRONLY | os.O_CREAT | os.O_EXCL | getattr(os, "O_CLOEXEC", 0)
    if hasattr(os, "O_NOFOLLOW"):
        flags |= os.O_NOFOLLOW
    descriptor: int | None = None
    try:
        descriptor = os.open(name, flags, mode, dir_fd=parent_descriptor)
        offset = 0
        while offset < len(content):
            written = os.write(descriptor, content[offset:])
            if written <= 0:
                raise OSError(errno.EIO, "short private runtime write")
            offset += written
        os.fchmod(descriptor, mode)
        os.fsync(descriptor)
        metadata = os.fstat(descriptor)
        path_metadata = os.stat(name, dir_fd=parent_descriptor, follow_symlinks=False)
        if (
            not stat.S_ISREG(metadata.st_mode)
            or metadata.st_nlink != 1
            or stat.S_IMODE(metadata.st_mode) != mode
            or metadata.st_size != len(content)
            or stable_file_identity(metadata) != stable_file_identity(path_metadata)
            or has_reparse_point(path_metadata)
            or getattr(metadata, "st_uid", current_effective_uid()) != current_effective_uid()
        ):
            raise AcceptanceError(category, "Private runtime file identity is invalid after creation.")
        os.fsync(parent_descriptor)
        return metadata
    except AcceptanceError:
        raise
    except OSError as error:
        raise AcceptanceError(category, "Private runtime file could not be created durably.") from error
    finally:
        if descriptor is not None:
            os.close(descriptor)


def read_private_regular_at(
    parent_descriptor: int,
    name: str,
    maximum_bytes: int,
    expected_mode: int,
) -> tuple[bytes, os.stat_result]:
    try:
        metadata = os.stat(name, dir_fd=parent_descriptor, follow_symlinks=False)
    except OSError as error:
        raise AcceptanceError("runtime-owner-invalid", "Runtime owner marker could not be inspected.") from error
    if (
        not stat.S_ISREG(metadata.st_mode)
        or metadata.st_nlink != 1
        or has_reparse_point(metadata)
        or stat.S_IMODE(metadata.st_mode) != expected_mode
        or metadata.st_size < 1
        or metadata.st_size > maximum_bytes
        or getattr(metadata, "st_uid", current_effective_uid()) != current_effective_uid()
    ):
        raise AcceptanceError("runtime-owner-invalid", "Runtime owner marker identity is not safe.")
    descriptor, opened = open_private_regular_at(parent_descriptor, name, metadata)
    try:
        chunks: list[bytes] = []
        total = 0
        while True:
            chunk = os.read(descriptor, min(4096, maximum_bytes + 1 - total))
            if not chunk:
                break
            chunks.append(chunk)
            total += len(chunk)
            if total > maximum_bytes:
                raise AcceptanceError("runtime-owner-invalid", "Runtime owner marker exceeds its reviewed bound.")
        final = os.fstat(descriptor)
        if stable_file_identity(final) != stable_file_identity(opened) or total != opened.st_size:
            raise AcceptanceError("runtime-owner-invalid", "Runtime owner marker changed during its stable read.")
        return b"".join(chunks), opened
    finally:
        os.close(descriptor)


def open_private_directory_at(
    parent_descriptor: int,
    name: str,
    expected: os.stat_result | None = None,
) -> tuple[int, os.stat_result]:
    path_metadata = os.stat(name, dir_fd=parent_descriptor, follow_symlinks=False)
    if not stat.S_ISDIR(path_metadata.st_mode) or has_reparse_point(path_metadata):
        raise AcceptanceError("runtime-cleanup-failed", "Private runtime directory entry is not safe.")
    descriptor = os.open(name, private_directory_open_flags(), dir_fd=parent_descriptor)
    try:
        opened = os.fstat(descriptor)
        if (
            not stat.S_ISDIR(opened.st_mode)
            or stable_node_identity(opened) != stable_node_identity(path_metadata)
            or (expected is not None and stable_node_identity(opened) != stable_node_identity(expected))
        ):
            raise AcceptanceError("runtime-cleanup-failed", "Private runtime directory handle identity changed.")
        return descriptor, opened
    except BaseException:
        os.close(descriptor)
        raise


def open_private_regular_at(
    parent_descriptor: int,
    name: str,
    expected: os.stat_result,
) -> tuple[int, os.stat_result]:
    path_metadata = os.stat(name, dir_fd=parent_descriptor, follow_symlinks=False)
    if (
        not stat.S_ISREG(path_metadata.st_mode)
        or path_metadata.st_nlink != 1
        or has_reparse_point(path_metadata)
        or stable_file_identity(path_metadata) != stable_file_identity(expected)
    ):
        raise AcceptanceError("runtime-cleanup-failed", "Private runtime file identity changed before cleanup.")
    descriptor = os.open(name, private_regular_open_flags(), dir_fd=parent_descriptor)
    try:
        opened = os.fstat(descriptor)
        if (
            not stat.S_ISREG(opened.st_mode)
            or opened.st_nlink != 1
            or stable_file_identity(opened) != stable_file_identity(expected)
            or stable_node_identity(opened) != stable_node_identity(path_metadata)
        ):
            raise AcceptanceError("runtime-cleanup-failed", "Private runtime file handle identity changed.")
        return descriptor, opened
    except BaseException:
        os.close(descriptor)
        raise


def ensure_reap_deadline(deadline: float | None) -> None:
    if deadline is not None and time.monotonic() >= deadline:
        raise AcceptanceError("runtime-reap-limit-exceeded", "Stale runtime reaper exceeded its elapsed-time bound.")


def inspect_private_cache_dirfd(
    runtime_descriptor: int,
    cache_name: str,
    *,
    deadline: float | None = None,
) -> tuple[
    list[tuple[tuple[str, ...], os.stat_result]],
    list[tuple[tuple[str, ...], os.stat_result]],
]:
    files: list[tuple[tuple[str, ...], os.stat_result]] = []
    directories: list[tuple[tuple[str, ...], os.stat_result]] = []
    entry_count = 0
    total_bytes = 0

    def visit(descriptor: int, parts: tuple[str, ...], depth: int, expected: os.stat_result) -> None:
        nonlocal entry_count, total_bytes
        ensure_reap_deadline(deadline)
        if depth > MAX_PRIVATE_CACHE_DEPTH:
            raise AcceptanceError("runtime-cleanup-failed", "Private kubectl cache exceeds its reviewed depth.")
        before = os.fstat(descriptor)
        if (
            not stat.S_ISDIR(before.st_mode)
            or stable_node_identity(before) != stable_node_identity(expected)
        ):
            raise AcceptanceError("runtime-cleanup-failed", "Private kubectl cache directory handle changed.")
        entries = sorted(os.scandir(descriptor), key=lambda entry: entry.name)
        after = os.fstat(descriptor)
        if stable_file_identity(after) != stable_file_identity(before):
            raise AcceptanceError("runtime-cleanup-failed", "Private kubectl cache changed while it was inspected.")
        directories.append((parts, before))
        for entry in entries:
            ensure_reap_deadline(deadline)
            entry_count += 1
            if entry_count > MAX_PRIVATE_CACHE_ENTRIES:
                raise AcceptanceError("runtime-cleanup-failed", "Private kubectl cache exceeds its reviewed entry limit.")
            metadata = os.stat(entry.name, dir_fd=descriptor, follow_symlinks=False)
            child_parts = parts + (entry.name,)
            if has_reparse_point(metadata):
                raise AcceptanceError("runtime-cleanup-failed", "Private kubectl cache contains a reparse entry.")
            if stat.S_ISREG(metadata.st_mode):
                if metadata.st_nlink != 1:
                    raise AcceptanceError("runtime-cleanup-failed", "Private kubectl cache contains a hard-linked file.")
                total_bytes += metadata.st_size
                if total_bytes > MAX_PRIVATE_CACHE_BYTES:
                    raise AcceptanceError("runtime-cleanup-failed", "Private kubectl cache exceeds its reviewed byte limit.")
                files.append((child_parts, metadata))
            elif stat.S_ISDIR(metadata.st_mode):
                child_descriptor, opened = open_private_directory_at(descriptor, entry.name, metadata)
                try:
                    visit(child_descriptor, child_parts, depth + 1, opened)
                finally:
                    os.close(child_descriptor)
            else:
                raise AcceptanceError("runtime-cleanup-failed", "Private kubectl cache contains an unsupported entry type.")
        final_metadata = os.fstat(descriptor)
        if stable_file_identity(final_metadata) != stable_file_identity(before):
            raise AcceptanceError("runtime-cleanup-failed", "Private kubectl cache changed while it was inspected.")

    cache_descriptor, cache_metadata = open_private_directory_at(runtime_descriptor, cache_name)
    try:
        visit(cache_descriptor, (cache_name,), 0, cache_metadata)
    finally:
        os.close(cache_descriptor)
    return files, directories


def open_relative_private_directory(
    runtime_descriptor: int,
    parts: tuple[str, ...],
    directory_metadata: dict[tuple[str, ...], os.stat_result],
) -> int:
    descriptor = os.dup(runtime_descriptor)
    try:
        prefix: tuple[str, ...] = ()
        for part in parts:
            prefix += (part,)
            expected = directory_metadata.get(prefix)
            if expected is None:
                raise AcceptanceError("runtime-cleanup-failed", "Private runtime directory preflight is incomplete.")
            child_descriptor, _ = open_private_directory_at(descriptor, part, expected)
            os.close(descriptor)
            descriptor = child_descriptor
        return descriptor
    except BaseException:
        os.close(descriptor)
        raise


def require_exact_dirfd_entries(
    descriptor: int,
    expected_names: set[str],
    expected_metadata: os.stat_result,
) -> None:
    before = os.fstat(descriptor)
    if (
        not stat.S_ISDIR(before.st_mode)
        or stable_node_identity(before) != stable_node_identity(expected_metadata)
    ):
        raise AcceptanceError("runtime-cleanup-failed", "Private runtime directory identity changed before cleanup.")
    observed = {entry.name for entry in os.scandir(descriptor)}
    after = os.fstat(descriptor)
    if (
        observed != expected_names
        or stable_file_identity(after) != stable_file_identity(before)
        or stable_file_identity(before) != stable_file_identity(expected_metadata)
    ):
        raise AcceptanceError("runtime-cleanup-failed", "Private runtime directory contents changed before cleanup.")


def unlink_private_regular_relative(
    runtime_descriptor: int,
    parts: tuple[str, ...],
    expected: os.stat_result,
    directory_metadata: dict[tuple[str, ...], os.stat_result],
) -> None:
    parent_descriptor = open_relative_private_directory(runtime_descriptor, parts[:-1], directory_metadata)
    file_descriptor: int | None = None
    try:
        file_descriptor, _ = open_private_regular_at(parent_descriptor, parts[-1], expected)
        os.unlink(parts[-1], dir_fd=parent_descriptor)
        if os.fstat(file_descriptor).st_nlink != 0:
            raise AcceptanceError("runtime-cleanup-failed", "Private runtime unlink did not remove the verified file.")
        os.fsync(parent_descriptor)
    finally:
        if file_descriptor is not None:
            os.close(file_descriptor)
        os.close(parent_descriptor)


def remove_private_directory_relative(
    runtime_descriptor: int,
    parts: tuple[str, ...],
    expected: os.stat_result,
    directory_metadata: dict[tuple[str, ...], os.stat_result],
) -> None:
    parent_descriptor = open_relative_private_directory(runtime_descriptor, parts[:-1], directory_metadata)
    child_descriptor: int | None = None
    try:
        child_descriptor, _ = open_private_directory_at(parent_descriptor, parts[-1], expected)
        if any(True for _ in os.scandir(child_descriptor)):
            raise AcceptanceError("runtime-cleanup-failed", "Private runtime directory is not empty at cleanup.")
        os.rmdir(parts[-1], dir_fd=parent_descriptor)
        if os.fstat(child_descriptor).st_nlink != 0:
            raise AcceptanceError("runtime-cleanup-failed", "Private runtime rmdir did not remove the verified directory.")
        os.fsync(parent_descriptor)
    finally:
        if child_descriptor is not None:
            os.close(child_descriptor)
        os.close(parent_descriptor)


def cleanup_private_runtime_dirfd(
    runtime: PrivateRuntime,
    *,
    allow_partial: bool = False,
    maximum_total_bytes: int | None = None,
    deadline: float | None = None,
) -> int:
    expected_names = {
        runtime.kubectl.name,
        runtime.kubeconfig.name,
        runtime.cache.name,
        runtime.owner_marker.name,
    }
    if (
        not runtime.directory.is_absolute()
        or runtime.kubectl.parent != runtime.directory
        or runtime.kubeconfig.parent != runtime.directory
        or runtime.cache.parent != runtime.directory
        or runtime.owner_marker.parent != runtime.directory
        or runtime.kubeconfig.name != "kubeconfig"
        or runtime.cache.name != "cache"
        or runtime.owner_marker.name != PRIVATE_RUNTIME_OWNER_NAME
        or PRIVATE_RUNTIME_NAME.fullmatch(runtime.directory.name) is None
        or runtime.owner_lock_fd is None
    ):
        raise AcceptanceError("runtime-cleanup-failed", "Private runtime layout or ownership lock is not canonical.")
    parent_descriptor: int | None = None
    runtime_descriptor: int | None = None
    try:
        ensure_reap_deadline(deadline)
        parent_descriptor, opened_parent = open_safe_private_runtime_parent(
            runtime.directory.parent,
            "runtime-cleanup-failed",
        )
        runtime_descriptor, runtime_metadata = open_private_directory_at(parent_descriptor, runtime.directory.name)
        locked_metadata = os.fstat(runtime.owner_lock_fd)
        if (
            stable_node_identity(locked_metadata) != stable_node_identity(runtime_metadata)
            or stat.S_IMODE(runtime_metadata.st_mode) != 0o700
            or getattr(runtime_metadata, "st_uid", current_effective_uid()) != current_effective_uid()
        ):
            raise AcceptanceError("runtime-cleanup-failed", "Private runtime lock or root identity changed before cleanup.")
        entries = list(os.scandir(runtime_descriptor))
        observed = {entry.name for entry in entries}
        if len(entries) != len(observed):
            raise AcceptanceError("runtime-cleanup-failed", "Private runtime contains duplicate entry identities.")
        if (not allow_partial and observed != expected_names) or (allow_partial and not observed.issubset(expected_names)):
            raise AcceptanceError("runtime-cleanup-failed", "Private runtime directory contains an unexpected entry.")
        if runtime.owner_marker.name not in observed and observed:
            raise AcceptanceError(
                "runtime-cleanup-failed",
                "Private runtime without its owner marker is not safe to clean.",
            )

        top_files: dict[str, os.stat_result] = {}
        for entry in entries:
            ensure_reap_deadline(deadline)
            metadata = os.stat(entry.name, dir_fd=runtime_descriptor, follow_symlinks=False)
            if entry.name == runtime.cache.name:
                if (
                    not stat.S_ISDIR(metadata.st_mode)
                    or has_reparse_point(metadata)
                    or stat.S_IMODE(metadata.st_mode) != 0o700
                    or getattr(metadata, "st_uid", current_effective_uid()) != current_effective_uid()
                ):
                    raise AcceptanceError("runtime-cleanup-failed", "Private runtime cache identity changed before cleanup.")
                continue
            expected_mode = 0o700 if entry.name == runtime.kubectl.name else 0o600
            if (
                not stat.S_ISREG(metadata.st_mode)
                or metadata.st_nlink != 1
                or has_reparse_point(metadata)
                or stat.S_IMODE(metadata.st_mode) != expected_mode
                or getattr(metadata, "st_uid", current_effective_uid()) != current_effective_uid()
            ):
                raise AcceptanceError("runtime-cleanup-failed", "Private runtime entry identity changed before cleanup.")
            top_files[entry.name] = metadata

        if runtime.owner_marker.name in observed:
            marker_content, marker_metadata = read_private_regular_at(
                runtime_descriptor,
                runtime.owner_marker.name,
                MAX_PRIVATE_RUNTIME_OWNER_BYTES,
                0o600,
            )
            parse_runtime_owner(marker_content, runtime.directory.name)
            if stable_file_identity(marker_metadata) != stable_file_identity(top_files[runtime.owner_marker.name]):
                raise AcceptanceError("runtime-cleanup-failed", "Private runtime owner marker changed before cleanup.")

        cache_files: list[tuple[tuple[str, ...], os.stat_result]] = []
        cache_directories: list[tuple[tuple[str, ...], os.stat_result]] = []
        if runtime.cache.name in observed:
            cache_files, cache_directories = inspect_private_cache_dirfd(
                runtime_descriptor,
                runtime.cache.name,
                deadline=deadline,
            )
        total_bytes = sum(metadata.st_size for metadata in top_files.values()) + sum(
            metadata.st_size for _, metadata in cache_files
        )
        if maximum_total_bytes is not None and total_bytes > maximum_total_bytes:
            raise AcceptanceError(
                "runtime-reap-limit-exceeded",
                "Private runtime exceeds the remaining stale-reaper byte budget.",
            )
        directory_metadata = dict(cache_directories)
        expected_children = {parts: set() for parts, _ in cache_directories}
        for parts, _ in cache_files + cache_directories:
            if len(parts) > 1:
                expected_children.setdefault(parts[:-1], set()).add(parts[-1])

        # Complete a no-delete preflight against fixed dirfds first. The later
        # unlink/rmdir calls are relative to the same verified parent handles,
        # following CPython's fd-safe rmtree pattern without accepting unknown
        # entries or an unbounded recursive tree. Keep owner.json until every
        # secret/cache entry is gone so an interrupted cleanup remains reaper-verifiable.
        require_exact_dirfd_entries(runtime_descriptor, observed, runtime_metadata)
        for name, metadata in sorted(top_files.items()):
            descriptor, _ = open_private_regular_at(runtime_descriptor, name, metadata)
            os.close(descriptor)
        for parts, metadata in sorted(cache_directories, key=lambda item: len(item[0])):
            ensure_reap_deadline(deadline)
            descriptor = open_relative_private_directory(runtime_descriptor, parts, directory_metadata)
            try:
                require_exact_dirfd_entries(descriptor, expected_children.get(parts, set()), metadata)
            finally:
                os.close(descriptor)
        for parts, metadata in cache_files:
            ensure_reap_deadline(deadline)
            parent_descriptor_for_file = open_relative_private_directory(
                runtime_descriptor,
                parts[:-1],
                directory_metadata,
            )
            try:
                descriptor, _ = open_private_regular_at(parent_descriptor_for_file, parts[-1], metadata)
                os.close(descriptor)
            finally:
                os.close(parent_descriptor_for_file)

        for name in (runtime.kubeconfig.name, runtime.kubectl.name):
            if name in top_files:
                unlink_private_regular_relative(runtime_descriptor, (name,), top_files[name], directory_metadata)
        for parts, metadata in sorted(cache_files, key=lambda item: len(item[0]), reverse=True):
            ensure_reap_deadline(deadline)
            unlink_private_regular_relative(runtime_descriptor, parts, metadata, directory_metadata)
        for parts, metadata in sorted(cache_directories, key=lambda item: len(item[0]), reverse=True):
            ensure_reap_deadline(deadline)
            remove_private_directory_relative(runtime_descriptor, parts, metadata, directory_metadata)
        if runtime.owner_marker.name in top_files:
            unlink_private_regular_relative(
                runtime_descriptor,
                (runtime.owner_marker.name,),
                top_files[runtime.owner_marker.name],
                directory_metadata,
            )

        if any(True for _ in os.scandir(runtime_descriptor)):
            raise AcceptanceError("runtime-cleanup-failed", "Private runtime is not empty after bounded cleanup.")
        current_parent_path = os.stat(runtime.directory.parent, follow_symlinks=False)
        if stable_node_identity(current_parent_path) != stable_node_identity(opened_parent):
            raise AcceptanceError("runtime-cleanup-failed", "Private runtime parent path identity changed during cleanup.")
        os.rmdir(runtime.directory.name, dir_fd=parent_descriptor)
        if os.fstat(runtime_descriptor).st_nlink != 0 or os.fstat(runtime.owner_lock_fd).st_nlink != 0:
            raise AcceptanceError("runtime-cleanup-failed", "Private runtime root was not removed by its verified handles.")
        os.fsync(parent_descriptor)
        return total_bytes
    except AcceptanceError:
        raise
    except OSError as error:
        raise AcceptanceError("runtime-cleanup-failed", "Private acceptance runtime could not be removed exactly.") from error
    finally:
        if runtime_descriptor is not None:
            os.close(runtime_descriptor)
        if parent_descriptor is not None:
            os.close(parent_descriptor)


def cleanup_private_runtime_path(
    runtime: PrivateRuntime,
    *,
    allow_partial: bool = False,
    maximum_total_bytes: int | None = None,
    deadline: float | None = None,
) -> int:
    expected = {
        runtime.kubectl.name,
        runtime.kubeconfig.name,
        runtime.cache.name,
        runtime.owner_marker.name,
    }
    try:
        ensure_reap_deadline(deadline)
        directory_metadata = os.lstat(runtime.directory)
        if not stat.S_ISDIR(directory_metadata.st_mode) or has_reparse_point(directory_metadata):
            raise AcceptanceError("runtime-cleanup-failed", "Private runtime directory identity changed before cleanup.")
        entries = list(os.scandir(runtime.directory))
        observed = {entry.name for entry in entries}
        if (not allow_partial and observed != expected) or (allow_partial and not observed.issubset(expected)):
            raise AcceptanceError("runtime-cleanup-failed", "Private runtime directory contains an unexpected entry.")
        if runtime.owner_marker.name not in observed and observed:
            raise AcceptanceError(
                "runtime-cleanup-failed",
                "Private runtime without its owner marker is not safe to clean.",
            )
        identities: dict[str, os.stat_result] = {}
        for entry in entries:
            metadata = os.lstat(runtime.directory / entry.name)
            if entry.name == runtime.cache.name:
                if not stat.S_ISDIR(metadata.st_mode) or has_reparse_point(metadata):
                    raise AcceptanceError("runtime-cleanup-failed", "Private runtime cache identity changed before cleanup.")
                continue
            expected_mode = 0o700 if entry.name == runtime.kubectl.name else 0o600
            if (
                not stat.S_ISREG(metadata.st_mode)
                or has_reparse_point(metadata)
                or (os.name != "nt" and stat.S_IMODE(metadata.st_mode) != expected_mode)
            ):
                raise AcceptanceError("runtime-cleanup-failed", "Private runtime entry identity changed before cleanup.")
            identities[entry.name] = metadata
        if runtime.owner_marker.name in observed:
            marker_content = runtime.owner_marker.read_bytes()
            parse_runtime_owner(marker_content, runtime.directory.name)
            if len(marker_content) > MAX_PRIVATE_RUNTIME_OWNER_BYTES:
                raise AcceptanceError("runtime-cleanup-failed", "Private runtime owner marker exceeds its reviewed bound.")
        cache_files: list[tuple[Path, os.stat_result]] = []
        cache_directories: list[tuple[Path, os.stat_result]] = []
        if runtime.cache.name in observed:
            cache_files, cache_directories = inspect_private_cache(runtime.cache)
        total_bytes = sum(metadata.st_size for metadata in identities.values()) + sum(
            metadata.st_size for _, metadata in cache_files
        )
        if maximum_total_bytes is not None and total_bytes > maximum_total_bytes:
            raise AcceptanceError(
                "runtime-reap-limit-exceeded",
                "Private runtime exceeds the remaining stale-reaper byte budget.",
            )

        def require_unchanged_entry(name: str) -> None:
            path = runtime.directory / name
            current = os.lstat(path)
            metadata = identities[name]
            if (
                stable_file_identity(current) != stable_file_identity(metadata)
                or not stat.S_ISREG(current.st_mode)
                or has_reparse_point(current)
            ):
                raise AcceptanceError(
                    "runtime-cleanup-failed",
                    "Private runtime entry identity changed immediately before cleanup.",
                )

        # Complete a no-delete preflight first so a drift already visible in any
        # entry does not cause a partially cleaned runtime. Keep owner.json last.
        for name in sorted(identities):
            require_unchanged_entry(name)
        for path, metadata in cache_files:
            require_unchanged_cache_entry(path, metadata, directory=False)
        for path, metadata in cache_directories:
            require_unchanged_cache_entry(path, metadata, directory=True)
        for name in (runtime.kubeconfig.name, runtime.kubectl.name):
            if name in identities:
                require_unchanged_entry(name)
                os.unlink(runtime.directory / name)
        if cache_directories:
            cleanup_private_cache(cache_files, cache_directories)
        if runtime.owner_marker.name in identities:
            require_unchanged_entry(runtime.owner_marker.name)
            os.unlink(runtime.owner_marker)
        current_directory = os.lstat(runtime.directory)
        if (
            stable_node_identity(current_directory) != stable_node_identity(directory_metadata)
            or not stat.S_ISDIR(current_directory.st_mode)
            or has_reparse_point(current_directory)
        ):
            raise AcceptanceError(
                "runtime-cleanup-failed",
                "Private runtime directory identity changed immediately before cleanup.",
            )
        os.rmdir(runtime.directory)
        return total_bytes
    except AcceptanceError:
        raise
    except OSError as error:
        raise AcceptanceError("runtime-cleanup-failed", "Private acceptance runtime could not be removed exactly.") from error


def cleanup_private_runtime(
    runtime: PrivateRuntime,
    *,
    allow_partial: bool = False,
    maximum_total_bytes: int | None = None,
    deadline: float | None = None,
) -> int:
    if os.name == "posix":
        removed = cleanup_private_runtime_dirfd(
            runtime,
            allow_partial=allow_partial,
            maximum_total_bytes=maximum_total_bytes,
            deadline=deadline,
        )
    else:
        # The production entrypoint rejects non-Linux platforms. Keep this bounded
        # path implementation only so pure contract tests can run on Windows.
        removed = cleanup_private_runtime_path(
            runtime,
            allow_partial=allow_partial,
            maximum_total_bytes=maximum_total_bytes,
            deadline=deadline,
        )
    release_private_runtime_lock(runtime)
    return removed


def create_private_runtime(parent: Path, snapshot: LocalInputSnapshot) -> PrivateRuntime:
    runtime_id = str(uuid.uuid4())
    directory_name = f"{PRIVATE_RUNTIME_PREFIX}{uuid.UUID(runtime_id).hex}"
    directory = parent / directory_name
    owner = build_runtime_owner(runtime_id, snapshot.kubectl_name)
    runtime = PrivateRuntime(
        directory=directory,
        kubectl=directory / snapshot.kubectl_name,
        kubeconfig=directory / "kubeconfig",
        cache=directory / "cache",
        owner_marker=directory / PRIVATE_RUNTIME_OWNER_NAME,
    )

    if os.name != "posix":
        try:
            os.mkdir(directory, 0o700)
            write_private_file(runtime.owner_marker, runtime_owner_bytes(owner), 0o600)
            os.mkdir(runtime.cache, 0o700)
            write_private_file(runtime.kubectl, snapshot.kubectl_bytes, 0o700)
            write_private_file(runtime.kubeconfig, snapshot.kubeconfig_bytes, 0o600)
            return runtime
        except (AcceptanceError, OSError) as error:
            try:
                cleanup_private_runtime(runtime, allow_partial=True)
            except AcceptanceError as cleanup_error:
                raise cleanup_error from error
            if isinstance(error, AcceptanceError):
                raise error
            raise AcceptanceError("runtime-snapshot-failed", "Private acceptance inputs could not be materialized.") from error

    parent_descriptor: int | None = None
    runtime_descriptor: int | None = None
    directory_created = False
    runtime_lock_attempted = False
    try:
        parent_descriptor, _ = open_safe_private_runtime_parent(parent, "runtime-snapshot-failed")
        for _ in range(32):
            try:
                os.mkdir(directory_name, 0o700, dir_fd=parent_descriptor)
                directory_created = True
                break
            except FileExistsError:
                runtime_id = str(uuid.uuid4())
                directory_name = f"{PRIVATE_RUNTIME_PREFIX}{uuid.UUID(runtime_id).hex}"
                directory = parent / directory_name
                owner = build_runtime_owner(runtime_id, snapshot.kubectl_name)
                runtime = PrivateRuntime(
                    directory=directory,
                    kubectl=directory / snapshot.kubectl_name,
                    kubeconfig=directory / "kubeconfig",
                    cache=directory / "cache",
                    owner_marker=directory / PRIVATE_RUNTIME_OWNER_NAME,
                )
        if not directory_created:
            raise AcceptanceError("runtime-snapshot-failed", "Private acceptance runtime name could not be allocated.")
        os.fsync(parent_descriptor)
        runtime_descriptor, runtime_metadata = open_private_directory_at(parent_descriptor, directory_name)
        os.fchmod(runtime_descriptor, 0o700)
        runtime_metadata = os.fstat(runtime_descriptor)
        if (
            stat.S_IMODE(runtime_metadata.st_mode) != 0o700
            or getattr(runtime_metadata, "st_uid", current_effective_uid()) != current_effective_uid()
        ):
            raise AcceptanceError("runtime-snapshot-failed", "Private acceptance runtime permissions are invalid.")
        runtime_lock_attempted = True
        if not lock_private_runtime_descriptor(runtime_descriptor, nonblocking=True):
            raise AcceptanceError("runtime-lock-failed", "New private runtime lock was already held.")
        owned_runtime_descriptor = runtime_descriptor
        runtime.owner_lock_fd = owned_runtime_descriptor
        runtime_descriptor = None
        write_private_regular_at(
            owned_runtime_descriptor,
            runtime.owner_marker.name,
            runtime_owner_bytes(owner),
            0o600,
            "runtime-snapshot-failed",
        )
        # The durable owner marker precedes every token-bearing or executable
        # snapshot. A hard kill from this point leaves enough identity for the
        # independent stale-runtime reaper to fail closed.
        os.mkdir(runtime.cache.name, 0o700, dir_fd=owned_runtime_descriptor)
        cache_descriptor, _ = open_private_directory_at(owned_runtime_descriptor, runtime.cache.name)
        try:
            os.fchmod(cache_descriptor, 0o700)
            if stat.S_IMODE(os.fstat(cache_descriptor).st_mode) != 0o700:
                raise AcceptanceError("runtime-snapshot-failed", "Private kubectl cache permissions are invalid.")
            os.fsync(cache_descriptor)
        finally:
            os.close(cache_descriptor)
        os.fsync(owned_runtime_descriptor)
        write_private_regular_at(
            owned_runtime_descriptor,
            runtime.kubectl.name,
            snapshot.kubectl_bytes,
            0o700,
            "runtime-snapshot-failed",
        )
        write_private_regular_at(
            owned_runtime_descriptor,
            runtime.kubeconfig.name,
            snapshot.kubeconfig_bytes,
            0o600,
            "runtime-snapshot-failed",
        )
        os.fsync(owned_runtime_descriptor)
        return runtime
    except (AcceptanceError, OSError) as error:
        if directory_created:
            try:
                if runtime.owner_lock_fd is not None:
                    cleanup_private_runtime(runtime, allow_partial=True)
                elif parent_descriptor is not None and not runtime_lock_attempted:
                    os.rmdir(directory_name, dir_fd=parent_descriptor)
                    os.fsync(parent_descriptor)
            except (AcceptanceError, OSError) as cleanup_error:
                release_private_runtime_lock(runtime)
                if isinstance(cleanup_error, AcceptanceError):
                    raise cleanup_error from error
                raise AcceptanceError(
                    "runtime-cleanup-failed",
                    "Failed private runtime could not be removed exactly.",
                ) from cleanup_error
        if isinstance(error, AcceptanceError):
            raise error
        raise AcceptanceError("runtime-snapshot-failed", "Private acceptance inputs could not be materialized.") from error
    finally:
        if runtime_descriptor is not None:
            os.close(runtime_descriptor)
        if parent_descriptor is not None:
            os.close(parent_descriptor)


def validate_stale_runtime_reaper_arguments(minimum_age_seconds: int, maximum_elapsed_seconds: int) -> None:
    if (
        isinstance(minimum_age_seconds, bool)
        or minimum_age_seconds < MIN_STALE_RUNTIME_AGE_SECONDS
        or minimum_age_seconds > MAX_STALE_RUNTIME_AGE_SECONDS
    ):
        raise AcceptanceError(
            "runtime-reap-input-invalid",
            "Stale runtime minimum age is outside the reviewed bound.",
        )
    if (
        isinstance(maximum_elapsed_seconds, bool)
        or maximum_elapsed_seconds < 1
        or maximum_elapsed_seconds > MAX_STALE_RUNTIME_REAP_SECONDS
    ):
        raise AcceptanceError(
            "runtime-reap-input-invalid",
            "Stale runtime elapsed-time budget is outside the reviewed bound.",
        )


def stale_runtime_identity_age_seconds(now_unix_seconds: int, identity_times: Iterable[int]) -> int:
    youngest_identity_time = max(identity_times)
    if youngest_identity_time - now_unix_seconds > MAX_STALE_RUNTIME_FUTURE_SKEW_SECONDS:
        raise AcceptanceError(
            "runtime-owner-clock-invalid",
            "Runtime identity timestamp is too far ahead of the reaper wall clock.",
        )
    return now_unix_seconds - youngest_identity_time


def runtime_owner_is_dead(owner: RuntimeOwner, current_boot_id: str) -> bool:
    if owner.boot_id != current_boot_id:
        return True
    incarnation = read_process_incarnation(owner.owner_pid)
    if incarnation is None or incarnation.state in {"Z", "X", "x"}:
        return True
    return incarnation.start_ticks != owner.owner_start_ticks


def reap_stale_private_runtimes(
    parent: Path,
    *,
    minimum_age_seconds: int = DEFAULT_STALE_RUNTIME_AGE_SECONDS,
    maximum_elapsed_seconds: int = DEFAULT_STALE_RUNTIME_REAP_SECONDS,
    now_unix_seconds: int | None = None,
) -> StaleRuntimeReapSummary:
    require_production_platform()
    validate_stale_runtime_reaper_arguments(minimum_age_seconds, maximum_elapsed_seconds)
    if now_unix_seconds is None:
        now_unix_seconds = int(time.time())
    if isinstance(now_unix_seconds, bool) or not isinstance(now_unix_seconds, int) or now_unix_seconds < 1:
        raise AcceptanceError("runtime-reap-input-invalid", "Stale runtime wall-clock value is invalid.")
    deadline = time.monotonic() + maximum_elapsed_seconds
    current_boot_id = read_linux_boot_id()
    parent_descriptor: int | None = None
    try:
        parent_descriptor, parent_metadata = open_safe_private_runtime_parent(parent, "runtime-reap-parent-unsafe")
        scanned_entries = 0
        candidate_names: list[str] = []
        with os.scandir(parent_descriptor) as iterator:
            for entry in iterator:
                ensure_reap_deadline(deadline)
                scanned_entries += 1
                if scanned_entries > MAX_STALE_RUNTIME_SCAN_ENTRIES:
                    raise AcceptanceError(
                        "runtime-reap-limit-exceeded",
                        "Stale runtime parent exceeds its reviewed scan-entry bound.",
                    )
                if PRIVATE_RUNTIME_NAME.fullmatch(entry.name) is not None:
                    candidate_names.append(entry.name)
                    if len(candidate_names) > MAX_STALE_RUNTIME_CANDIDATES:
                        raise AcceptanceError(
                            "runtime-reap-limit-exceeded",
                            "Stale runtime parent exceeds its reviewed candidate bound.",
                        )
        after_scan = os.fstat(parent_descriptor)
        if stable_file_identity(after_scan) != stable_file_identity(parent_metadata):
            raise AcceptanceError("runtime-reap-parent-unsafe", "Stale runtime parent changed during bounded discovery.")

        reaped = 0
        active = 0
        too_young = 0
        vanished = 0
        retained = 0
        removed_bytes = 0
        retained_reasons: dict[str, int] = {}
        for name in sorted(candidate_names):
            if time.monotonic() >= deadline:
                remaining = len(candidate_names) - (reaped + active + too_young + vanished + retained)
                retained += remaining
                retained_reasons["runtime-reap-limit-exceeded"] = (
                    retained_reasons.get("runtime-reap-limit-exceeded", 0) + remaining
                )
                break
            runtime_descriptor: int | None = None
            runtime: PrivateRuntime | None = None
            try:
                runtime_descriptor, runtime_metadata = open_private_directory_at(parent_descriptor, name)
                if (
                    stat.S_IMODE(runtime_metadata.st_mode) != 0o700
                    or getattr(runtime_metadata, "st_uid", current_effective_uid()) != current_effective_uid()
                ):
                    raise AcceptanceError(
                        "runtime-owner-invalid",
                        "Stale runtime root is not private and owned by the reaper identity.",
                    )
                if not lock_private_runtime_descriptor(runtime_descriptor, nonblocking=True):
                    active += 1
                    os.close(runtime_descriptor)
                    runtime_descriptor = None
                    continue
                marker_content, marker_metadata = read_private_regular_at(
                    runtime_descriptor,
                    PRIVATE_RUNTIME_OWNER_NAME,
                    MAX_PRIVATE_RUNTIME_OWNER_BYTES,
                    0o600,
                )
                owner = parse_runtime_owner(marker_content, name)
                if owner.owner_uid != current_effective_uid():
                    raise AcceptanceError("runtime-owner-invalid", "Runtime owner UID differs from the reaper identity.")
                identity_age_seconds = stale_runtime_identity_age_seconds(
                    now_unix_seconds,
                    (
                        owner.created_at_unix_seconds,
                        runtime_metadata.st_mtime_ns // 1_000_000_000,
                        runtime_metadata.st_ctime_ns // 1_000_000_000,
                        marker_metadata.st_mtime_ns // 1_000_000_000,
                        marker_metadata.st_ctime_ns // 1_000_000_000,
                    ),
                )
                if identity_age_seconds < minimum_age_seconds:
                    too_young += 1
                    continue
                if not runtime_owner_is_dead(owner, current_boot_id):
                    raise AcceptanceError(
                        "runtime-owner-state-inconsistent",
                        "Runtime owner incarnation is alive after its exclusive ownership lock was released.",
                    )
                if reaped >= MAX_STALE_RUNTIME_REAPS:
                    raise AcceptanceError(
                        "runtime-reap-limit-exceeded",
                        "Stale runtime cleanup-count bound was reached.",
                    )
                remaining_bytes = MAX_STALE_RUNTIME_TOTAL_BYTES - removed_bytes
                if remaining_bytes < 0:
                    raise AcceptanceError(
                        "runtime-reap-limit-exceeded",
                        "Stale runtime byte bound was reached.",
                    )
                runtime = PrivateRuntime(
                    directory=parent / name,
                    kubectl=parent / name / owner.kubectl_name,
                    kubeconfig=parent / name / "kubeconfig",
                    cache=parent / name / "cache",
                    owner_marker=parent / name / PRIVATE_RUNTIME_OWNER_NAME,
                    owner_lock_fd=runtime_descriptor,
                )
                runtime_descriptor = None
                removed_bytes += cleanup_private_runtime(
                    runtime,
                    allow_partial=True,
                    maximum_total_bytes=remaining_bytes,
                    deadline=deadline,
                )
                reaped += 1
            except FileNotFoundError:
                vanished += 1
            except AcceptanceError as error:
                retained += 1
                retained_reasons[error.category] = retained_reasons.get(error.category, 0) + 1
            except OSError as error:
                if error.errno in (errno.ENOENT, errno.ESTALE):
                    vanished += 1
                else:
                    retained += 1
                    retained_reasons["runtime-reap-io-failed"] = (
                        retained_reasons.get("runtime-reap-io-failed", 0) + 1
                    )
            finally:
                if runtime is not None:
                    release_private_runtime_lock(runtime)
                if runtime_descriptor is not None:
                    try:
                        if fcntl is not None:
                            fcntl.flock(runtime_descriptor, fcntl.LOCK_UN)
                    finally:
                        os.close(runtime_descriptor)

        return StaleRuntimeReapSummary(
            scanned_entries=scanned_entries,
            candidates=len(candidate_names),
            reaped=reaped,
            active=active,
            too_young=too_young,
            vanished=vanished,
            retained=retained,
            retained_reasons=tuple(sorted(retained_reasons.items())),
            removed_bytes=removed_bytes,
        )
    finally:
        if parent_descriptor is not None:
            os.close(parent_descriptor)


def create_output_directory(path: Path) -> None:
    try:
        path.mkdir(mode=0o700)
        if os.name != "nt":
            path.chmod(0o700)
    except OSError as error:
        raise AcceptanceError("evidence-write-failed", "Evidence output directory could not be created.") from error


def bounded_config_string(value: object, maximum: int, context: str) -> str:
    category = "kubeconfig-policy-mismatch"
    if (
        not isinstance(value, str)
        or not value
        or len(value.encode("utf-8")) > maximum
        or any(ord(character) < 0x20 or ord(character) == 0x7F for character in value)
    ):
        raise AcceptanceError(category, f"{context} is not a bounded string.")
    return value


def decode_jwt_json_segment(segment: str, context: str) -> dict[str, Any]:
    category = "kubeconfig-policy-mismatch"
    padding_length = (-len(segment)) % 4
    if len(segment) % 4 == 1:
        raise AcceptanceError(category, f"{context} is not canonical base64url.")
    try:
        content = base64.urlsafe_b64decode((segment + ("=" * padding_length)).encode("ascii"))
    except (UnicodeEncodeError, binascii.Error, ValueError) as error:
        raise AcceptanceError(category, f"{context} is not canonical base64url.") from error
    canonical = base64.urlsafe_b64encode(content).rstrip(b"=").decode("ascii")
    if not content or canonical != segment or len(content) > MAX_STATIC_TOKEN_BYTES:
        raise AcceptanceError(category, f"{context} is not canonical base64url.")
    try:
        value = strict_json_bytes(content)
    except (UnicodeDecodeError, ValueError, json.JSONDecodeError) as error:
        raise AcceptanceError(category, f"{context} is not strict UTF-8 JSON.") from error
    return require_mapping(value, category, context)


def audit_static_jwt(
    token: str,
    expected_audience: str,
    *,
    now_utc: dt.datetime | None = None,
) -> StaticTokenAudit:
    category = "kubeconfig-policy-mismatch"
    expected_audience = bounded_config_string(
        expected_audience,
        MAX_TOKEN_AUDIENCE_BYTES,
        "approved service-account token audience",
    )
    if any(character.isspace() for character in expected_audience):
        raise AcceptanceError(category, "Approved service-account token audience must not contain whitespace.")
    if not JWT_TOKEN.fullmatch(token):
        raise AcceptanceError(category, "Resolved kubeconfig must use exactly one bounded static JWT bearer token.")
    encoded_header, encoded_payload, _ = token.split(".")
    header = decode_jwt_json_segment(encoded_header, "service-account token protected header")
    header_keys = set(header)
    if header_keys not in ({"alg", "kid"}, {"alg", "kid", "typ"}):
        raise AcceptanceError(category, "Service-account token protected header differs from a supported Kubernetes signer shape.")
    algorithm = bounded_config_string(header["alg"], 16, "service-account token algorithm")
    bounded_config_string(header["kid"], 1024, "service-account token key ID")
    if "typ" in header and header["typ"] != "JWT":
        raise AcceptanceError(category, "Service-account token protected header type must be JWT when present.")
    if algorithm not in ALLOWED_TOKEN_ALGORITHMS:
        raise AcceptanceError(category, "Service-account token algorithm is outside the Kubernetes signer allowlist.")

    claims = decode_jwt_json_segment(encoded_payload, "service-account token claims")
    require_exact_keys(
        claims,
        {"aud", "exp", "iat", "iss", "jti", "kubernetes.io", "nbf", "sub"},
        category,
        "service-account token claims",
    )
    bounded_config_string(claims["iss"], 2048, "service-account token issuer")
    if claims["sub"] != contract.EXPECTED_ACCEPTANCE_SUBJECT:
        raise AcceptanceError(category, "Service-account token subject differs from the dedicated acceptance identity.")

    audience_claim = claims["aud"]
    if isinstance(audience_claim, str):
        audiences = [audience_claim]
    else:
        audiences = require_list(audience_claim, category, "service-account token audiences")
    if audiences != [expected_audience]:
        raise AcceptanceError(category, "Service-account token must contain exactly the approved audience.")

    issued_at = require_int(claims["iat"], category, "service-account token issued-at", minimum=1)
    not_before = require_int(claims["nbf"], category, "service-account token not-before", minimum=1)
    expires_at = require_int(claims["exp"], category, "service-account token expiration", minimum=1)
    if issued_at != not_before:
        raise AcceptanceError(category, "Service-account token issued-at and not-before claims must match.")
    if now_utc is None:
        now_utc = dt.datetime.now(dt.timezone.utc)
    if now_utc.tzinfo is None or now_utc.utcoffset() != dt.timedelta(0):
        raise AcceptanceError("internal-failure", "Token audit clock must be timezone-aware UTC.")
    now_seconds = int(now_utc.timestamp())
    if issued_at > now_seconds + TOKEN_CLOCK_SKEW_SECONDS:
        raise AcceptanceError(category, "Service-account token is not yet valid on the release runner clock.")
    if now_seconds - issued_at > MAX_TOKEN_AGE_AT_AUDIT_SECONDS:
        raise AcceptanceError(category, "Service-account token was not freshly issued for this acceptance run.")
    lifetime = expires_at - issued_at
    if lifetime <= 0 or lifetime > MAX_TOKEN_LIFETIME_SECONDS:
        raise AcceptanceError(category, "Service-account token lifetime exceeds the reviewed short-lived bound.")
    if expires_at - now_seconds < MIN_TOKEN_REMAINING_SECONDS:
        raise AcceptanceError(category, "Service-account token does not have enough remaining lifetime for the bounded gate.")

    credential_id = canonical_uuid(claims["jti"], category, "service-account token credential ID")
    private_claims = require_mapping(claims["kubernetes.io"], category, "service-account private claims")
    require_exact_keys(
        private_claims,
        {"namespace", "serviceaccount"},
        category,
        "unbound service-account private claims",
    )
    if private_claims["namespace"] != "coding-agent-system":
        raise AcceptanceError(category, "Service-account token namespace differs from the reviewed acceptance namespace.")
    service_account = require_mapping(
        private_claims["serviceaccount"],
        category,
        "service-account token identity",
    )
    require_exact_keys(service_account, {"name", "uid"}, category, "service-account token identity")
    if service_account["name"] != "coding-agent-target-acceptance":
        raise AcceptanceError(category, "Service-account token name differs from the dedicated acceptance identity.")
    canonical_uuid(service_account["uid"], category, "service-account token subject UID")
    return StaticTokenAudit(credential_id=credential_id, expires_at=expires_at)


def audit_resolved_kubeconfig(
    expected: contract.EvidenceExpectations,
    client: KubectlClient,
    expected_token_audience: str,
    *,
    now_utc: dt.datetime | None = None,
) -> StaticTokenAudit:
    category = "kubeconfig-policy-mismatch"
    document = client.resolved_kubeconfig()
    require_exact_keys(
        document,
        {"apiVersion", "kind", "preferences", "clusters", "contexts", "current-context", "users"},
        category,
        "resolved kubeconfig",
    )
    if document["apiVersion"] != "v1" or document["kind"] != "Config":
        raise AcceptanceError(category, "Resolved kubeconfig identity is not an exact v1 Config.")
    preferences = require_mapping(document["preferences"], category, "resolved kubeconfig preferences")
    if preferences:
        raise AcceptanceError(category, "Resolved kubeconfig preferences must be empty.")
    current_context = bounded_config_string(document["current-context"], 512, "resolved current context")
    if current_context != expected.context:
        raise AcceptanceError(category, "Resolved kubeconfig current context differs from the approved context.")

    clusters = require_list(document["clusters"], category, "resolved kubeconfig clusters")
    contexts = require_list(document["contexts"], category, "resolved kubeconfig contexts")
    users = require_list(document["users"], category, "resolved kubeconfig users")
    if len(clusters) != 1 or len(contexts) != 1 or len(users) != 1:
        raise AcceptanceError(category, "Resolved kubeconfig must contain exactly one cluster, context, and user.")

    cluster_entry = require_mapping(clusters[0], category, "resolved kubeconfig cluster entry")
    context_entry = require_mapping(contexts[0], category, "resolved kubeconfig context entry")
    user_entry = require_mapping(users[0], category, "resolved kubeconfig user entry")
    require_exact_keys(cluster_entry, {"name", "cluster"}, category, "resolved kubeconfig cluster entry")
    require_exact_keys(context_entry, {"name", "context"}, category, "resolved kubeconfig context entry")
    require_exact_keys(user_entry, {"name", "user"}, category, "resolved kubeconfig user entry")
    cluster_name = bounded_config_string(cluster_entry["name"], 512, "resolved cluster name")
    context_name = bounded_config_string(context_entry["name"], 512, "resolved context name")
    user_name = bounded_config_string(user_entry["name"], 512, "resolved user name")
    if context_name != expected.context:
        raise AcceptanceError(category, "Resolved kubeconfig context entry differs from the approved context.")

    cluster = require_mapping(cluster_entry["cluster"], category, "resolved kubeconfig cluster")
    require_exact_keys(
        cluster,
        {"server", "certificate-authority-data"},
        category,
        "resolved kubeconfig cluster",
    )
    server = bounded_config_string(cluster["server"], 2048, "resolved Kubernetes API server")
    if server != expected.api_server:
        raise AcceptanceError(category, "Resolved Kubernetes API server differs from the approved endpoint.")
    ca_data = bounded_config_string(
        cluster["certificate-authority-data"],
        MAX_KUBECONFIG_BYTES,
        "resolved Kubernetes cluster CA data",
    )
    try:
        ca_bytes = base64.b64decode(ca_data.encode("ascii"), validate=True)
    except (UnicodeEncodeError, binascii.Error) as error:
        raise AcceptanceError(category, "Resolved Kubernetes cluster CA data is not canonical base64.") from error
    if not ca_bytes or len(ca_bytes) > MAX_CLUSTER_CA_BYTES:
        raise AcceptanceError(category, "Resolved Kubernetes cluster CA data is outside the reviewed bounds.")
    if hashlib.sha256(ca_bytes).hexdigest() != expected.cluster_ca_sha256:
        raise AcceptanceError(category, "Resolved Kubernetes cluster CA differs from the approved digest.")

    context = require_mapping(context_entry["context"], category, "resolved kubeconfig context")
    require_exact_keys(context, {"cluster", "namespace", "user"}, category, "resolved kubeconfig context")
    if (
        context.get("cluster") != cluster_name
        or context.get("user") != user_name
        or context.get("namespace") != expected.namespace
    ):
        raise AcceptanceError(category, "Resolved kubeconfig context references differ from the approved target.")

    user = require_mapping(user_entry["user"], category, "resolved kubeconfig user")
    require_exact_keys(user, {"token"}, category, "resolved kubeconfig user")
    token = bounded_config_string(user["token"], MAX_STATIC_TOKEN_BYTES, "resolved static bearer token")
    return audit_static_jwt(token, expected_token_audience, now_utc=now_utc)


def metadata(value: dict[str, Any], category: str) -> dict[str, Any]:
    return require_mapping(value.get("metadata"), category, "metadata")


def validate_object_identity(
    value: dict[str, Any],
    *,
    kind: str,
    name: str,
    namespace: str | None,
    category: str,
    require_generation: bool = True,
) -> tuple[dict[str, Any], str, int]:
    if value.get("kind") != kind:
        raise AcceptanceError(category, f"Live {kind} kind differs from the requested object.")
    meta = metadata(value, category)
    if meta.get("name") != name or (namespace is not None and meta.get("namespace") != namespace):
        raise AcceptanceError(category, f"Live {kind} identity differs from the requested object.")
    uid = canonical_uuid(meta.get("uid"), category, f"{kind} UID")
    generation = (
        require_int(meta.get("generation"), category, f"{kind} generation", minimum=1)
        if require_generation
        else 0
    )
    if meta.get("deletionTimestamp") is not None:
        raise AcceptanceError(category, f"Live {kind} is terminating.")
    return meta, uid, generation


def validate_namespace(value: dict[str, Any], name: str, expected_uid: str, *, pod_security: bool) -> None:
    meta, uid, _ = validate_object_identity(
        value,
        kind="Namespace",
        name=name,
        namespace=None,
        category="namespace-identity-mismatch",
        require_generation=False,
    )
    if uid != expected_uid:
        raise AcceptanceError("namespace-identity-mismatch", "Namespace UID differs from the approved target identity.")
    if pod_security:
        labels = require_mapping(meta.get("labels"), "namespace-security-mismatch", "Namespace labels")
        observed = {key: labels.get(key) for key in EXPECTED_POD_SECURITY_LABELS}
        if observed != EXPECTED_POD_SECURITY_LABELS:
            raise AcceptanceError("namespace-security-mismatch", "Namespace Pod Security labels differ from the reviewed contract.")


def validate_workspace_storage_class(
    value: dict[str, Any],
    expected_provisioner: str,
    expected_uid: str,
) -> dict[str, object]:
    category = "workspace-volume-mismatch"
    if value.get("apiVersion") != "storage.k8s.io/v1":
        raise AcceptanceError(category, "Live workspace StorageClass apiVersion differs from storage.k8s.io/v1.")
    meta, uid, _ = validate_object_identity(
        value,
        kind="StorageClass",
        name=contract.WORKSPACE_STORAGE_CLASS_NAME,
        namespace=None,
        category=category,
        require_generation=False,
    )
    if meta.get("namespace") is not None:
        raise AcceptanceError(category, "Live workspace StorageClass must be cluster-scoped.")
    if uid != expected_uid:
        raise AcceptanceError(
            category,
            "Workspace StorageClass UID differs from the approved target identity; same-name replacement is blocked.",
        )
    if value.get("provisioner") != expected_provisioner:
        raise AcceptanceError(category, "Workspace StorageClass provisioner differs from the approved release input.")
    if value.get("volumeBindingMode") != "WaitForFirstConsumer":
        raise AcceptanceError(category, "Workspace StorageClass volumeBindingMode must be WaitForFirstConsumer.")
    if value.get("reclaimPolicy") != "Retain":
        raise AcceptanceError(category, "Workspace StorageClass reclaimPolicy must be Retain.")
    if value.get("allowVolumeExpansion") is not True:
        raise AcceptanceError(category, "Workspace StorageClass allowVolumeExpansion must be true.")
    return {
        "storageClassName": contract.WORKSPACE_STORAGE_CLASS_NAME,
        "storageClassUidToken": contract.pseudonym("workspace-storage-class-uid", expected_uid),
        "provisionerToken": contract.pseudonym(
            "workspace-csi-provisioner",
            expected_provisioner,
        ),
        "volumeBindingMode": "WaitForFirstConsumer",
        "reclaimPolicy": "Retain",
        "allowVolumeExpansion": True,
    }


def validate_workspace_pvc(
    value: dict[str, Any],
    namespace: str,
    storage_class: dict[str, object],
) -> dict[str, object]:
    category = "workspace-volume-mismatch"
    if value.get("apiVersion") != "v1":
        raise AcceptanceError(category, "Live workspace PVC apiVersion differs from v1.")
    _, uid, _ = validate_object_identity(
        value,
        kind="PersistentVolumeClaim",
        name="coding-agent-workspace",
        namespace=namespace,
        category=category,
        require_generation=False,
    )
    spec = require_mapping(value.get("spec"), category, "workspace PVC spec")
    if spec.get("storageClassName") != contract.WORKSPACE_STORAGE_CLASS_NAME:
        raise AcceptanceError(
            category,
            f"Workspace PVC storageClassName must be exactly {contract.WORKSPACE_STORAGE_CLASS_NAME}.",
        )
    if spec.get("accessModes") != ["ReadWriteOncePod"]:
        raise AcceptanceError(category, "Workspace PVC accessModes must be exactly ReadWriteOncePod.")
    if spec.get("volumeMode") != "Filesystem":
        raise AcceptanceError(category, "Workspace PVC volumeMode must be Filesystem.")
    require_string(spec.get("volumeName"), category, "workspace PVC bound volume name")
    status = require_mapping(value.get("status"), category, "workspace PVC status")
    if status.get("phase") != "Bound":
        raise AcceptanceError(category, "Workspace PVC phase must be Bound.")
    return {
        "claimUidToken": contract.pseudonym("workspace-pvc-uid", uid),
        **storage_class,
        "accessMode": "ReadWriteOncePod",
        "volumeMode": "Filesystem",
        "phase": "Bound",
        "volumeBindingVerified": True,
        "exclusivePodCustodyVerified": True,
    }


def validate_workspace_mounts(
    spec: dict[str, Any],
    application_container: dict[str, Any],
    role: RoleSpec,
) -> None:
    category = "workspace-volume-mismatch"
    _, volumes = named_spec_items(spec.get("volumes"), category, "volumes")
    _, mounts = named_spec_items(
        application_container.get("volumeMounts"),
        category,
        "application volume mounts",
    )
    workspace_volume = volumes.get("workspace")
    workspace_mount = mounts.get("workspace")
    if role.role == "worker":
        if workspace_volume != {
            "name": "workspace",
            "persistentVolumeClaim": {"claimName": "coding-agent-workspace"},
        }:
            raise AcceptanceError(category, "Worker workspace volume must bind the reviewed PVC exactly.")
        if workspace_mount != {"name": "workspace", "mountPath": "/workspace"}:
            raise AcceptanceError(category, "Worker workspace mount must bind /workspace exactly.")
    elif workspace_volume is not None or workspace_mount is not None:
        raise AcceptanceError(category, "API workload must not mount the Worker workspace PVC.")


def validate_versions(value: dict[str, Any], expected: contract.EvidenceExpectations) -> None:
    client = nested(value, "clientVersion", "gitVersion")
    server = nested(value, "serverVersion", "gitVersion")
    if client != expected.client_version or server != expected.server_version:
        raise AcceptanceError("version-mismatch", "Kubernetes client or server version differs from expectations.")


def validate_identity(value: dict[str, Any], expected_credential_id: str) -> None:
    if value.get("apiVersion") != "authentication.k8s.io/v1" or value.get("kind") != "SelfSubjectReview":
        raise AcceptanceError(
            "authorization-identity-mismatch",
            "kubectl auth whoami returned an unsupported identity document.",
        )
    status = require_mapping(value.get("status"), "authorization-identity-mismatch", "identity status")
    user_info = require_mapping(
        status.get("userInfo"),
        "authorization-identity-mismatch",
        "identity userInfo",
    )
    if user_info.get("username") != contract.EXPECTED_ACCEPTANCE_SUBJECT:
        raise AcceptanceError(
            "authorization-identity-mismatch",
            "Acceptance must run as the dedicated target-acceptance ServiceAccount.",
        )
    groups = require_list(
        user_info.get("groups"),
        "authorization-identity-mismatch",
        "identity groups",
    )
    if not all(isinstance(group, str) for group in groups):
        raise AcceptanceError("authorization-identity-mismatch", "Acceptance identity groups are malformed.")
    if len(groups) != len(set(groups)) or set(groups) != contract.EXPECTED_ACCEPTANCE_GROUPS:
        raise AcceptanceError(
            "authorization-identity-mismatch",
            "Acceptance identity group membership differs from the dedicated ServiceAccount contract.",
        )
    extra = require_mapping(
        user_info.get("extra"),
        "authorization-identity-mismatch",
        "identity extra attributes",
    )
    if set(extra) != {contract.SERVICE_ACCOUNT_CREDENTIAL_ID_KEY}:
        raise AcceptanceError(
            "authorization-identity-mismatch",
            "Acceptance identity authentication attributes differ from an unbound service-account token.",
        )
    credential_ids = require_list(
        extra[contract.SERVICE_ACCOUNT_CREDENTIAL_ID_KEY],
        "authorization-identity-mismatch",
        "service-account credential ID",
    )
    if len(credential_ids) != 1 or not isinstance(credential_ids[0], str) or not credential_ids[0].startswith("JTI="):
        raise AcceptanceError("authorization-identity-mismatch", "Service-account credential ID is malformed.")
    try:
        credential_uuid = uuid.UUID(credential_ids[0][4:])
    except ValueError as error:
        raise AcceptanceError("authorization-identity-mismatch", "Service-account credential ID is malformed.") from error
    if str(credential_uuid) != credential_ids[0][4:]:
        raise AcceptanceError(
            "authorization-identity-mismatch",
            "Service-account credential ID must use canonical lower-case UUID form.",
        )
    if str(credential_uuid) != expected_credential_id:
        raise AcceptanceError(
            "authorization-identity-mismatch",
            "Authenticated service-account credential ID differs from the audited static token.",
        )


def validate_permissions(client: KubectlClient, namespace: str) -> None:
    for check in contract.REQUIRED_PERMISSIONS:
        if not client.can_i(check, namespace):
            raise AcceptanceError("authorization-mismatch", "Acceptance identity lacks a required read-only permission.")
    for check in contract.FORBIDDEN_PERMISSIONS:
        if client.can_i(check, namespace):
            raise AcceptanceError("authorization-mismatch", "Acceptance identity has a forbidden mutating or sensitive permission.")


def validate_configmaps(
    shared: dict[str, Any],
    api: dict[str, Any],
    worker: dict[str, Any],
    expected: contract.EvidenceExpectations,
) -> dict[str, object]:
    for value, name in (
        (shared, "coding-agent-config"),
        (api, "coding-agent-api-config"),
        (worker, "coding-agent-worker-config"),
    ):
        validate_object_identity(
            value,
            kind="ConfigMap",
            name=name,
            namespace=expected.namespace,
            category="configuration-invalid",
            require_generation=False,
        )
    if any(value.get("immutable") is not True for value in (shared, api, worker)):
        raise AcceptanceError(
            "configuration-invalid",
            "Every envFrom production ConfigMap must be immutable.",
        )
    shared_data = require_mapping(shared.get("data"), "configuration-invalid", "shared ConfigMap data")
    api_data = require_mapping(api.get("data"), "configuration-invalid", "API ConfigMap data")
    worker_data = require_mapping(worker.get("data"), "configuration-invalid", "Worker ConfigMap data")
    if any("binaryData" in value for value in (shared, api, worker)):
        raise AcceptanceError(
            "configuration-invalid",
            "Reviewed production ConfigMaps must not contain binaryData.",
        )
    shared_controlled_settings = {
        key for key in shared_data if key in CONTROLLED_SHARED_ROLE_AND_WORKLOAD_SETTINGS
    }
    if shared_controlled_settings != CONTROLLED_SHARED_ROLE_AND_WORKLOAD_SETTINGS:
        raise AcceptanceError(
            "configuration-invalid",
            "Shared live ConfigMap listener or HTTP transport settings differ from the reviewed production contract.",
        )
    for role_data in (api_data, worker_data):
        if any(
            key in role_data
            for key in (
                CONTROLLED_SHARED_ROLE_AND_WORKLOAD_SETTINGS
                | CONTROLLED_OTLP_ROLE_AND_WORKLOAD_SETTINGS
            )
        ):
            raise AcceptanceError(
                "configuration-invalid",
                "Role ConfigMap overrides a shared authoritative production setting.",
            )
    for non_api_data in (shared_data, worker_data):
        if any(key in non_api_data for key in CONTROLLED_API_ROLE_AND_WORKLOAD_SETTINGS):
            raise AcceptanceError(
                "configuration-invalid",
                "Non-API ConfigMap contains an API-only operator-listener setting.",
            )
    for config_data in (shared_data, api_data, worker_data):
        if any(key in config_data for key in FORBIDDEN_OTLP_TRANSPORT_ENVIRONMENT_VARIABLES):
            raise AcceptanceError(
                "configuration-invalid",
                "ConfigMap contains a forbidden OTLP transport environment variable.",
            )
        if any(key in config_data for key in FORBIDDEN_RUNTIME_INSTRUMENTATION_ENVIRONMENT_VARIABLES) or any(
            key.startswith(prefix)
            for key in config_data
            for prefix in FORBIDDEN_RUNTIME_INSTRUMENTATION_ENVIRONMENT_PREFIXES
        ):
            raise AcceptanceError(
                "configuration-invalid",
                "ConfigMap contains a forbidden runtime instrumentation environment variable.",
            )
    if any(shared_data.get(key) != value for key, value in EXPECTED_SHARED_CONFIGURATION.items()):
        raise AcceptanceError("configuration-invalid", "Shared live ConfigMap differs from the reviewed production settings.")
    if any(api_data.get(key) != value for key, value in EXPECTED_API_CONFIGURATION.items()):
        raise AcceptanceError("configuration-invalid", "API live ConfigMap differs from the reviewed production settings.")
    if worker_data.get("AgentExecution__Backend") != "Docker":
        raise AcceptanceError("configuration-invalid", "Worker execution backend is not Docker.")
    if worker_data.get("AgentExecution__DockerImage") != expected.sandbox_image:
        raise AcceptanceError("sandbox-image-mismatch", "Worker sandbox image differs from the approved digest.")
    if worker_data.get("AgentExecution__PullPolicy") != "never" or worker_data.get("AgentExecution__NetworkMode") != "none":
        raise AcceptanceError("configuration-invalid", "Worker Docker isolation settings differ from the reviewed contract.")
    if not worker_data.get("AgentExecution__DockerExpectedDaemonId"):
        raise AcceptanceError("configuration-invalid", "Worker Docker daemon identity is empty.")
    observed_digests = {
        "coding-agent-config": contract.config_map_data_sha256("coding-agent-config", shared_data),
        "coding-agent-api-config": contract.config_map_data_sha256("coding-agent-api-config", api_data),
        "coding-agent-worker-config": contract.config_map_data_sha256("coding-agent-worker-config", worker_data),
    }
    expected_digests = {
        "coding-agent-config": expected.shared_config_sha256,
        "coding-agent-api-config": expected.api_config_sha256,
        "coding-agent-worker-config": expected.worker_config_sha256,
    }
    if observed_digests != expected_digests:
        raise AcceptanceError(
            "configuration-digest-mismatch",
            "Live ConfigMap data differs from the exact reviewed release configuration.",
        )
    return {
        "productionEnvironment": True,
        "sqlBackedStores": True,
        "readinessDeadlineSeconds": 6,
        "otlpExporterRequired": True,
        "otlpMutualTlsRequired": True,
        "sandboxImageVerified": True,
        "reviewedConfigDigestsVerified": True,
    }


def exact_label_selector(component: str) -> dict[str, str]:
    return {"app.kubernetes.io/name": "coding-agent", "app.kubernetes.io/component": component}


def validate_probe(probe: object, *, path: str, host: str, period: int, timeout: int, failure: int) -> None:
    value = require_mapping(probe, "deployment-invalid", "probe")
    http_get = require_mapping(value.get("httpGet"), "deployment-invalid", "probe httpGet")
    if http_get.get("path") != path or http_get.get("port") != "management-http" or http_get.get("scheme", "HTTP") != "HTTP":
        raise AcceptanceError("deployment-invalid", "Probe HTTP target differs from the reviewed contract.")
    if http_get.get("host", "") not in ("", None):
        raise AcceptanceError("deployment-invalid", "Probe must not override the destination host field.")
    headers = require_list(http_get.get("httpHeaders"), "deployment-invalid", "probe headers")
    if headers != [{"name": "Host", "value": host}]:
        raise AcceptanceError("deployment-invalid", "Probe Host header differs from the reviewed role endpoint.")
    expected = {
        "periodSeconds": period,
        "timeoutSeconds": timeout,
        "failureThreshold": failure,
        "successThreshold": 1,
        "initialDelaySeconds": 0,
    }
    observed = {
        "periodSeconds": value.get("periodSeconds", 10),
        "timeoutSeconds": value.get("timeoutSeconds", 1),
        "failureThreshold": value.get("failureThreshold", 3),
        "successThreshold": value.get("successThreshold", 1),
        "initialDelaySeconds": value.get("initialDelaySeconds", 0),
    }
    if observed != expected:
        raise AcceptanceError("deployment-invalid", "Probe timing budget differs from the reviewed contract.")


def container_named(spec: dict[str, Any], category: str) -> dict[str, Any]:
    containers = require_list(spec.get("containers"), category, "containers")
    if len(containers) != 1:
        raise AcceptanceError(category, "Workload must contain exactly one application container.")
    container = require_mapping(containers[0], category, "application container")
    if container.get("name") != "coding-agent":
        raise AcceptanceError(category, "Application container name differs from the reviewed contract.")
    return container


def tls_materializer_command(value: TlsMaterializerSpec) -> list[str]:
    script = (
        f"source_directory={value.source_root}\n"
        f"destination_directory={value.materialization_root}\n"
        "umask 077\n"
        'test -d "${source_directory}"\n'
        'test -d "${destination_directory}"\n'
        'test -z "$(find "${destination_directory}" -mindepth 1 -maxdepth 1 -print -quit)"\n'
        "for name in ca.pem cert.pem key.pem; do\n"
        '  source_path="${source_directory}/${name}"\n'
        '  destination_path="${destination_directory}/${name}"\n'
        '  test -f "${source_path}"\n'
        '  test -s "${source_path}"\n'
        '  install -m 0400 -- "${source_path}" "${destination_path}"\n'
        '  test -f "${destination_path}"\n'
        '  test ! -L "${destination_path}"\n'
        "  test \"$(stat -c '%u:%g:%a' \"${destination_path}\")\" = \"1654:1654:400\"\n"
        "done\n"
    )
    return ["/bin/sh", "-ceu", script]


def tls_materializers_for_role(
    role: RoleSpec,
    expected: contract.EvidenceExpectations,
) -> list[TlsMaterializerSpec]:
    otlp_secret = (
        expected.api_otlp_client_tls_secret
        if role.role == "api"
        else expected.worker_otlp_client_tls_secret
    )
    otlp = TlsMaterializerSpec(
        name="materialize-otlp-client-tls",
        source_volume="otlp-client-tls-source",
        material_volume="otlp-client-tls-material",
        source_root="/var/run/coding-agent/otlp-client-source",
        materialization_root="/var/run/coding-agent/otlp-client",
        application_root="/var/run/secrets/coding-agent/otlp-client",
        secret_name=otlp_secret,
    )
    if role.role == "api":
        return [otlp]
    if role.role != "worker":
        raise AcceptanceError("deployment-invalid", "Workload role has no reviewed TLS identity contract.")
    return [
        TlsMaterializerSpec(
            name="materialize-docker-client-tls",
            source_volume="docker-client-tls-source",
            material_volume="docker-client-tls-material",
            source_root="/var/run/coding-agent/docker-client-source",
            materialization_root="/var/run/coding-agent/docker-client",
            application_root="/var/run/secrets/coding-agent/docker-client",
            secret_name=expected.docker_client_tls_secret,
        ),
        otlp,
    ]


def named_spec_items(
    value: object,
    category: str,
    context: str,
) -> tuple[list[str], dict[str, dict[str, Any]]]:
    items = require_list(value, category, context)
    names: list[str] = []
    result: dict[str, dict[str, Any]] = {}
    for raw_item in items:
        item = require_mapping(raw_item, category, f"{context} item")
        name = require_string(item.get("name"), category, f"{context} item name")
        if name in result:
            raise AcceptanceError(category, f"{context} contains a duplicate named item.")
        names.append(name)
        result[name] = item
    return names, result


def validate_tls_materializations(
    spec: dict[str, Any],
    application_container: dict[str, Any],
    role: RoleSpec,
    expected: contract.EvidenceExpectations,
) -> None:
    category = "deployment-invalid"
    pod_security = require_mapping(spec.get("securityContext"), category, "Pod securityContext")
    if pod_security.get("supplementalGroupsPolicy") != "Strict":
        raise AcceptanceError(
            category,
            "TLS materialization requires supplementalGroupsPolicy Strict.",
        )

    ephemeral = require_list(spec.get("ephemeralContainers", []), category, "ephemeral containers")
    if ephemeral:
        raise AcceptanceError(category, "Unexpected ephemeral containers are present.")

    materializers = tls_materializers_for_role(role, expected)
    init_names, init_containers = named_spec_items(
        spec.get("initContainers"),
        category,
        "init containers",
    )
    expected_init_names = [item.name for item in materializers]
    if init_names != expected_init_names:
        raise AcceptanceError(
            category,
            "Workload init container order or membership differs from the reviewed TLS materializers.",
        )

    _, volumes = named_spec_items(spec.get("volumes"), category, "volumes")
    application_mounts = require_list(
        application_container.get("volumeMounts"),
        category,
        "application volume mounts",
    )
    mapped_application_mounts = [
        require_mapping(item, category, "application volume mount")
        for item in application_mounts
    ]

    for materializer in materializers:
        init_container = init_containers[materializer.name]
        if init_container.get("image") != expected.application_image:
            raise AcceptanceError(
                "application-image-mismatch",
                "TLS materializer image differs from the approved application digest.",
            )
        if init_container.get("imagePullPolicy") != "IfNotPresent":
            raise AcceptanceError(category, "TLS materializer image pull policy differs from the reviewed contract.")
        if init_container.get("command") != tls_materializer_command(materializer):
            raise AcceptanceError(category, "TLS materializer command differs from the reviewed fail-closed script.")
        if init_container.get("securityContext") != TLS_INIT_SECURITY_CONTEXT:
            raise AcceptanceError(category, "TLS materializer security context differs from the reviewed contract.")
        if init_container.get("resources") != TLS_INIT_RESOURCES:
            raise AcceptanceError(category, "TLS materializer resource boundary differs from the reviewed contract.")

        expected_init_mounts = [
            {
                "name": materializer.source_volume,
                "mountPath": materializer.source_root,
                "readOnly": True,
            },
            {
                "name": materializer.material_volume,
                "mountPath": materializer.materialization_root,
            },
        ]
        if init_container.get("volumeMounts") != expected_init_mounts:
            raise AcceptanceError(category, "TLS materializer mounts differ from the reviewed source-to-tmpfs contract.")

        expected_source_volume = {
            "name": materializer.source_volume,
            "secret": {
                "secretName": materializer.secret_name,
                "optional": False,
                "defaultMode": 288,
                "items": TLS_FILE_ITEMS,
            },
        }
        if volumes.get(materializer.source_volume) != expected_source_volume:
            raise AcceptanceError(category, "TLS source volume differs from the approved immutable Secret identity.")
        expected_material_volume = {
            "name": materializer.material_volume,
            "emptyDir": {"medium": "Memory", "sizeLimit": "4Mi"},
        }
        if volumes.get(materializer.material_volume) != expected_material_volume:
            raise AcceptanceError(category, "TLS material snapshot must be a reviewed memory-backed emptyDir.")

        material_mounts = [
            mount
            for mount in mapped_application_mounts
            if mount.get("name") == materializer.material_volume
        ]
        expected_application_mount = {
            "name": materializer.material_volume,
            "mountPath": materializer.application_root,
            "readOnly": True,
        }
        if material_mounts != [expected_application_mount]:
            raise AcceptanceError(category, "Application TLS material mount must be unique and read-only.")
        if any(
            mount.get("name") == materializer.source_volume
            or mount.get("mountPath") in {materializer.source_root, materializer.materialization_root}
            for mount in mapped_application_mounts
        ):
            raise AcceptanceError(category, "Application container must not mount a TLS source projection or staging path.")


def route_secret_from_spec(spec: dict[str, Any], category: str) -> str:
    volumes = require_list(spec.get("volumes"), category, "volumes")
    matching = [item for item in volumes if isinstance(item, dict) and item.get("name") == "deployment-route-artifacts"]
    if len(matching) != 1:
        raise AcceptanceError(category, "Deployment-route volume is missing or duplicated.")
    secret = require_mapping(matching[0].get("secret"), category, "deployment-route Secret volume")
    return require_string(secret.get("secretName"), category, "deployment-route Secret name")


def validate_role_spec(spec: dict[str, Any], role: RoleSpec, expected: contract.EvidenceExpectations) -> dict[str, Any]:
    if spec.get("serviceAccountName") != role.service_account or spec.get("automountServiceAccountToken") is not False:
        raise AcceptanceError("deployment-invalid", "Workload ServiceAccount boundary differs from the reviewed role.")
    container = container_named(spec, "deployment-invalid")
    if container.get("image") != expected.application_image:
        raise AcceptanceError("application-image-mismatch", "Application image differs from the approved digest.")
    validate_tls_materializations(spec, container, role, expected)
    validate_workspace_mounts(spec, container, role)
    env_from = require_list(container.get("envFrom"), "deployment-invalid", "envFrom")
    names = [nested(item, "configMapRef", "name") for item in env_from if isinstance(item, dict)]
    if names != ["coding-agent-config", role.config_map]:
        raise AcceptanceError("deployment-invalid", "Role ConfigMap references differ from the reviewed contract.")
    env = require_list(container.get("env"), "deployment-invalid", "environment")
    environment_names = {
        item.get("name")
        for item in env
        if isinstance(item, dict) and isinstance(item.get("name"), str)
    }
    if environment_names & (
        CONTROLLED_SHARED_ROLE_AND_WORKLOAD_SETTINGS
        | CONTROLLED_API_ROLE_AND_WORKLOAD_SETTINGS
        | CONTROLLED_OTLP_ROLE_AND_WORKLOAD_SETTINGS
        | FORBIDDEN_OTLP_TRANSPORT_ENVIRONMENT_VARIABLES
        | FORBIDDEN_RUNTIME_INSTRUMENTATION_ENVIRONMENT_VARIABLES
    ) or any(
        name.startswith(prefix)
        for name in environment_names
        for prefix in FORBIDDEN_RUNTIME_INSTRUMENTATION_ENVIRONMENT_PREFIXES
    ):
        raise AcceptanceError(
            "configuration-invalid",
            "Workload environment overrides an authoritative or forbidden production setting.",
        )
    role_values = [item.get("value") for item in env if isinstance(item, dict) and item.get("name") == "AgentHost__Role"]
    expected_role_value = "Api" if role.role == "api" else "Worker"
    if role_values != [expected_role_value]:
        raise AcceptanceError("deployment-invalid", "AgentHost role differs from the Deployment role.")
    validate_probe(container.get("startupProbe"), path="/health/live", host=role.health_host, period=5, timeout=3, failure=30)
    validate_probe(container.get("readinessProbe"), path="/health/ready", host=role.health_host, period=10, timeout=7, failure=3)
    validate_probe(container.get("livenessProbe"), path="/health/live", host=role.health_host, period=15, timeout=3, failure=3)
    if route_secret_from_spec(spec, "deployment-invalid") != expected.route_secret:
        raise AcceptanceError("route-secret-mismatch", "Deployment-route Secret differs from the approved versioned object.")
    return container

def validate_deployment(
    value: dict[str, Any],
    role: RoleSpec,
    expected: contract.EvidenceExpectations,
) -> tuple[dict[str, object], str]:
    meta, uid, generation = validate_object_identity(
        value, kind="Deployment", name=role.deployment, namespace=expected.namespace, category="deployment-invalid"
    )
    labels = require_mapping(meta.get("labels"), "deployment-invalid", "Deployment labels")
    annotations = require_mapping(meta.get("annotations"), "deployment-invalid", "Deployment annotations")
    if any(labels.get(key) != item for key, item in exact_label_selector(role.component).items()):
        raise AcceptanceError("deployment-invalid", "Deployment labels differ from its role selector.")
    if annotations.get("coding-agent.openai.com/process-role") != role.role:
        raise AcceptanceError("deployment-invalid", "Deployment process-role annotation differs from its role.")
    spec = require_mapping(value.get("spec"), "deployment-invalid", "Deployment spec")
    if spec.get("replicas") != role.replicas:
        raise AcceptanceError("deployment-invalid", "Deployment desired replicas differ from expectations.")
    selector = require_mapping(nested(spec, "selector", "matchLabels"), "deployment-invalid", "Deployment selector")
    if selector != exact_label_selector(role.component):
        raise AcceptanceError("deployment-invalid", "Deployment selector differs from the reviewed exact labels.")
    strategy = require_mapping(spec.get("strategy"), "deployment-invalid", "Deployment strategy")
    if strategy.get("type") != role.strategy:
        raise AcceptanceError("deployment-invalid", "Deployment strategy differs from expectations.")
    if role.role == "api":
        rolling = require_mapping(strategy.get("rollingUpdate"), "deployment-invalid", "rollingUpdate")
        if rolling.get("maxSurge") != 1 or rolling.get("maxUnavailable") != 0:
            raise AcceptanceError("deployment-invalid", "API rolling-update availability budget differs from the reviewed contract.")
    elif strategy.get("rollingUpdate") is not None:
        raise AcceptanceError("deployment-invalid", "Worker Recreate strategy must not contain rollingUpdate settings.")
    template = require_mapping(spec.get("template"), "deployment-invalid", "Pod template")
    template_labels = require_mapping(nested(template, "metadata", "labels"), "deployment-invalid", "Pod template labels")
    if any(template_labels.get(key) != item for key, item in exact_label_selector(role.component).items()):
        raise AcceptanceError("deployment-invalid", "Pod template labels differ from the role selector.")
    pod_spec = require_mapping(template.get("spec"), "deployment-invalid", "Pod template spec")
    validate_role_spec(pod_spec, role, expected)

    status = require_mapping(value.get("status"), "deployment-invalid", "Deployment status")
    observed = require_int(status.get("observedGeneration"), "deployment-invalid", "Deployment observedGeneration", minimum=1)
    if observed < generation:
        raise AcceptanceError("deployment-invalid", "Deployment controller status is stale.")
    for key in ("replicas", "updatedReplicas", "readyReplicas", "availableReplicas"):
        if status.get(key, 0) != role.replicas:
            raise AcceptanceError("deployment-invalid", "Deployment status does not show every expected replica available.")
    unavailable = status.get("unavailableReplicas", 0)
    if unavailable != 0:
        raise AcceptanceError("deployment-invalid", "Deployment has unavailable replicas.")
    conditions = require_list(status.get("conditions"), "deployment-invalid", "Deployment conditions")
    condition_map = {item.get("type"): item.get("status") for item in conditions if isinstance(item, dict)}
    if condition_map.get("Available") != "True" or condition_map.get("Progressing") != "True":
        raise AcceptanceError("deployment-invalid", "Deployment availability or progress condition is not True.")
    return ({
        "role": role.role,
        "deploymentUidToken": contract.pseudonym("deployment-uid", uid),
        "generation": generation,
        "observedGeneration": observed,
        "desiredReplicas": role.replicas,
        "updatedReplicas": role.replicas,
        "readyReplicas": role.replicas,
        "availableReplicas": role.replicas,
        "unavailableReplicas": 0,
        "strategy": role.strategy,
    }, uid)


def list_items(value: dict[str, Any], category: str, context: str) -> list[dict[str, Any]]:
    items = require_list(value.get("items"), category, context)
    result: list[dict[str, Any]] = []
    for item in items:
        result.append(require_mapping(item, category, context + " item"))
    return result


def controller_owner(value: dict[str, Any], category: str, expected_kind: str) -> tuple[str, str]:
    owners = require_list(metadata(value, category).get("ownerReferences"), category, "ownerReferences")
    controllers = [item for item in owners if isinstance(item, dict) and item.get("controller") is True]
    if len(controllers) != 1 or controllers[0].get("kind") != expected_kind:
        raise AcceptanceError(category, "Controller owner reference differs from expectations.")
    return (
        require_string(controllers[0].get("name"), category, "controller owner name"),
        canonical_uuid(controllers[0].get("uid"), category, "controller owner UID"),
    )


def validate_replicasets(
    value: dict[str, Any],
    role: RoleSpec,
    deployment_uid: str,
    expected: contract.EvidenceExpectations,
) -> tuple[str, dict[str, str]]:
    items = list_items(value, "replicaset-invalid", "ReplicaSets")
    if not items:
        raise AcceptanceError("replicaset-invalid", "No ReplicaSet was found for the Deployment selector.")
    active: list[str] = []
    uid_to_hash: dict[str, str] = {}
    for item in items:
        meta, uid, generation = validate_object_identity(
            item,
            kind="ReplicaSet",
            name=require_string(nested(item, "metadata", "name"), "replicaset-invalid", "ReplicaSet name"),
            namespace=expected.namespace,
            category="replicaset-invalid",
        )
        _, owner_uid = controller_owner(item, "replicaset-invalid", "Deployment")
        if owner_uid != deployment_uid:
            raise AcceptanceError("replicaset-invalid", "ReplicaSet selector includes an object owned by another Deployment.")
        pod_hash = require_string(nested(meta, "labels", "pod-template-hash"), "replicaset-invalid", "pod-template-hash")
        uid_to_hash[uid] = pod_hash
        spec = require_mapping(item.get("spec"), "replicaset-invalid", "ReplicaSet spec")
        replicas = require_int(spec.get("replicas", 0), "replicaset-invalid", "ReplicaSet replicas")
        status = require_mapping(item.get("status", {}), "replicaset-invalid", "ReplicaSet status")
        observed = require_int(status.get("observedGeneration", 0), "replicaset-invalid", "ReplicaSet observedGeneration")
        if observed < generation:
            raise AcceptanceError("replicaset-invalid", "ReplicaSet controller status is stale.")
        if replicas > 0:
            template_spec = require_mapping(nested(spec, "template", "spec"), "replicaset-invalid", "ReplicaSet template spec")
            validate_role_spec(template_spec, role, expected)
            if replicas != role.replicas or status.get("readyReplicas", 0) != role.replicas:
                raise AcceptanceError("replicaset-invalid", "Active ReplicaSet does not contain every ready expected replica.")
            active.append(uid)
        elif any(status.get(key, 0) != 0 for key in ("replicas", "readyReplicas", "availableReplicas")):
            raise AcceptanceError("replicaset-invalid", "Scaled-down ReplicaSet still reports live replicas.")
    if len(active) != 1:
        raise AcceptanceError("replicaset-invalid", "Exactly one active ReplicaSet is required after rollout settlement.")
    return active[0], uid_to_hash


def condition_is_true(status: dict[str, Any], name: str) -> bool:
    conditions = status.get("conditions", [])
    return any(isinstance(item, dict) and item.get("type") == name and item.get("status") == "True" for item in conditions)


def validate_pods(
    value: dict[str, Any],
    role: RoleSpec,
    active_replicaset_uid: str,
    replicaset_hashes: dict[str, str],
    expected: contract.EvidenceExpectations,
) -> list[PodObservation]:
    items = list_items(value, "pod-invalid", "Pods")
    if len(items) != role.replicas:
        raise AcceptanceError("pod-invalid", "Current role selector does not contain the exact expected Pod count.")
    observations: list[PodObservation] = []
    seen_uids: set[str] = set()
    for item in items:
        meta, uid, _ = validate_object_identity(
            item,
            kind="Pod",
            name=require_string(nested(item, "metadata", "name"), "pod-invalid", "Pod name"),
            namespace=expected.namespace,
            category="pod-invalid",
            require_generation=False,
        )
        if uid in seen_uids:
            raise AcceptanceError("pod-invalid", "Duplicate Pod UID was returned.")
        seen_uids.add(uid)
        _, owner_uid = controller_owner(item, "pod-invalid", "ReplicaSet")
        if owner_uid != active_replicaset_uid or owner_uid not in replicaset_hashes:
            raise AcceptanceError("pod-invalid", "Pod is owned by an old or unexpected ReplicaSet.")
        labels = require_mapping(meta.get("labels"), "pod-invalid", "Pod labels")
        if any(labels.get(key) != item_value for key, item_value in exact_label_selector(role.component).items()):
            raise AcceptanceError("pod-invalid", "Pod labels differ from the role selector.")
        if labels.get("pod-template-hash") != replicaset_hashes[owner_uid]:
            raise AcceptanceError("pod-invalid", "Pod template hash differs from its ReplicaSet.")
        spec = require_mapping(item.get("spec"), "pod-invalid", "Pod spec")
        container = validate_role_spec(spec, role, expected)
        node = require_string(spec.get("nodeName"), "pod-invalid", "Pod node")
        status = require_mapping(item.get("status"), "pod-invalid", "Pod status")
        if status.get("phase") != "Running":
            raise AcceptanceError("pod-invalid", "Pod phase is not Running.")
        for condition in ("PodScheduled", "Initialized", "ContainersReady", "Ready"):
            if not condition_is_true(status, condition):
                raise AcceptanceError("pod-invalid", "Pod required readiness condition is not True.")
        materializers = tls_materializers_for_role(role, expected)
        init_statuses = require_list(
            status.get("initContainerStatuses"),
            "pod-invalid",
            "init container statuses",
        )
        if len(init_statuses) != len(materializers):
            raise AcceptanceError(
                "pod-invalid",
                "Pod must report exactly one successful runtime status for every reviewed TLS materializer.",
            )
        for index, materializer in enumerate(materializers):
            init_status = require_mapping(
                init_statuses[index],
                "pod-invalid",
                "init container status",
            )
            if init_status.get("name") != materializer.name:
                raise AcceptanceError(
                    "pod-invalid",
                    "Init container runtime status order or membership differs from the reviewed TLS materializers.",
                )
            if init_status.get("restartCount") != 0:
                raise AcceptanceError("pod-invalid", "TLS materializer init container restarted.")
            if init_status.get("lastState") not in (None, {}):
                raise AcceptanceError("pod-invalid", "TLS materializer init container has a prior runtime state.")
            init_state = require_mapping(init_status.get("state"), "pod-invalid", "init container state")
            if set(init_state) != {"terminated"}:
                raise AcceptanceError(
                    "pod-invalid",
                    "TLS materializer init container is waiting, running, or has an ambiguous runtime state.",
                )
            terminated = require_mapping(
                init_state.get("terminated"),
                "pod-invalid",
                "terminated init container state",
            )
            if (
                terminated.get("exitCode") != 0
                or terminated.get("reason") != "Completed"
                or terminated.get("signal", 0) != 0
            ):
                raise AcceptanceError(
                    "pod-invalid",
                    "TLS materializer init container did not terminate exactly once with exit code zero and reason Completed.",
                )
            if init_status.get("image") != expected.application_image:
                raise AcceptanceError(
                    "application-image-mismatch",
                    "TLS materializer runtime image differs from the approved application digest.",
                )
            init_image_id = require_string(
                init_status.get("imageID"),
                "pod-invalid",
                "init container imageID",
            )
            if not IMAGE_ID.search(init_image_id):
                raise AcceptanceError(
                    "pod-invalid",
                    "TLS materializer runtime imageID is not a sha256 identity.",
                )

        statuses = require_list(status.get("containerStatuses"), "pod-invalid", "container statuses")
        if len(statuses) != 1:
            raise AcceptanceError("pod-invalid", "Pod must have exactly one application container status.")
        container_status = require_mapping(statuses[0], "pod-invalid", "container status")
        if container_status.get("name") != "coding-agent" or container_status.get("ready") is not True or container_status.get("started") is not True:
            raise AcceptanceError("pod-invalid", "Application container is not started and ready.")
        if container_status.get("restartCount") != 0 or not isinstance(nested(container_status, "state", "running"), dict):
            raise AcceptanceError("pod-invalid", "Application container restarted or is not running.")
        if container_status.get("image") != expected.application_image or container.get("image") != expected.application_image:
            raise AcceptanceError("application-image-mismatch", "Pod application image differs from the approved digest.")
        image_id = require_string(container_status.get("imageID"), "pod-invalid", "container imageID")
        if not IMAGE_ID.search(image_id):
            raise AcceptanceError("pod-invalid", "Container runtime imageID is not a sha256 identity.")
        observations.append(PodObservation(
            role=role.role,
            name=meta["name"],
            uid=uid,
            token=contract.pseudonym("pod-uid", uid),
            node=node,
            node_token=contract.pseudonym("node", node),
            image_id_token=contract.pseudonym("image-id", image_id),
        ))
    if role.role == "api" and len({item.node for item in observations}) < 2:
        raise AcceptanceError("pod-invalid", "API Pods are not distributed across at least two nodes.")
    return observations

def validate_service(
    value: dict[str, Any],
    name: str,
    namespace: str,
    selector: dict[str, str],
    port_name: str,
    port: int,
    target_port: str,
) -> None:
    validate_object_identity(
        value,
        kind="Service",
        name=name,
        namespace=namespace,
        category="service-invalid",
        require_generation=False,
    )
    spec = require_mapping(value.get("spec"), "service-invalid", "Service spec")
    if spec.get("type") != "ClusterIP" or spec.get("clusterIP") in (None, "", "None"):
        raise AcceptanceError("service-invalid", "Service is not an allocated ClusterIP Service.")
    if require_mapping(spec.get("selector"), "service-invalid", "Service selector") != selector:
        raise AcceptanceError("service-invalid", "Service selector differs from the reviewed contract.")
    ports = require_list(spec.get("ports"), "service-invalid", "Service ports")
    if len(ports) != 1:
        raise AcceptanceError("service-invalid", "Service must expose exactly one reviewed port.")
    service_port = require_mapping(ports[0], "service-invalid", "Service port")
    if (
        service_port.get("name") != port_name
        or service_port.get("port") != port
        or service_port.get("targetPort") != target_port
        or service_port.get("protocol", "TCP") != "TCP"
    ):
        raise AcceptanceError("service-invalid", "Service port differs from the reviewed contract.")


def validate_endpoint_slices(
    value: dict[str, Any],
    *,
    service_name: str,
    namespace: str,
    pods_by_name: dict[str, PodObservation] | None,
    expected_port_name: str,
    expected_port: int,
) -> tuple[set[str], int]:
    items = list_items(value, "endpoints-invalid", "EndpointSlices")
    if not items:
        raise AcceptanceError("endpoints-invalid", "Service has no EndpointSlice.")
    observed_tokens: set[str] = set()
    ready_count = 0
    for item in items:
        if item.get("kind") != "EndpointSlice":
            raise AcceptanceError("endpoints-invalid", "EndpointSlice list contains an unexpected kind.")
        meta = metadata(item, "endpoints-invalid")
        if meta.get("namespace") != namespace or nested(meta, "labels", "kubernetes.io/service-name") != service_name:
            raise AcceptanceError("endpoints-invalid", "EndpointSlice identity differs from the requested Service.")
        ports = require_list(item.get("ports"), "endpoints-invalid", "EndpointSlice ports")
        matching_ports = [port for port in ports if isinstance(port, dict) and port.get("name") == expected_port_name and port.get("protocol", "TCP") == "TCP" and port.get("port") == expected_port]
        if len(matching_ports) != 1:
            raise AcceptanceError("endpoints-invalid", "EndpointSlice port differs from the reviewed Service target.")
        endpoints = require_list(item.get("endpoints"), "endpoints-invalid", "EndpointSlice endpoints")
        for endpoint in endpoints:
            endpoint = require_mapping(endpoint, "endpoints-invalid", "EndpointSlice endpoint")
            conditions = require_mapping(endpoint.get("conditions", {}), "endpoints-invalid", "EndpointSlice conditions")
            if conditions.get("ready") is not True or conditions.get("terminating", False) is True or conditions.get("serving", True) is not True:
                continue
            ready_count += 1
            if pods_by_name is not None:
                target = require_mapping(endpoint.get("targetRef"), "endpoints-invalid", "EndpointSlice targetRef")
                if target.get("kind") != "Pod" or target.get("namespace") != namespace:
                    raise AcceptanceError("endpoints-invalid", "Ready API endpoint targetRef is not a target Pod.")
                name = require_string(target.get("name"), "endpoints-invalid", "endpoint Pod name")
                uid = canonical_uuid(target.get("uid"), "endpoints-invalid", "endpoint Pod UID")
                pod = pods_by_name.get(name)
                if pod is None or pod.uid != uid:
                    raise AcceptanceError("endpoints-invalid", "Ready API endpoint refers to an old or unexpected Pod.")
                observed_tokens.add(pod.token)
    if ready_count == 0:
        raise AcceptanceError("endpoints-invalid", "Service has no ready endpoint.")
    if pods_by_name is not None and observed_tokens != {pod.token for pod in pods_by_name.values()}:
        raise AcceptanceError("endpoints-invalid", "Ready API EndpointSlice targetRefs differ from current API Pods.")
    return observed_tokens, ready_count


def validate_horizontal_pod_autoscaler(
    value: dict[str, Any], namespace: str, expected_replicas: int
) -> dict[str, object]:
    _, _, generation = validate_object_identity(
        value,
        kind="HorizontalPodAutoscaler",
        name="coding-agent-api",
        namespace=namespace,
        category="hpa-invalid",
    )
    spec = require_mapping(value.get("spec"), "hpa-invalid", "HorizontalPodAutoscaler spec")
    target = require_mapping(spec.get("scaleTargetRef"), "hpa-invalid", "HPA scaleTargetRef")
    if target != {"apiVersion": "apps/v1", "kind": "Deployment", "name": "coding-agent-api"}:
        raise AcceptanceError("hpa-invalid", "HorizontalPodAutoscaler target differs from the API Deployment.")
    if spec.get("minReplicas") != 2 or spec.get("maxReplicas") != 8:
        raise AcceptanceError("hpa-invalid", "HorizontalPodAutoscaler replica bounds differ from the reviewed contract.")

    metrics = require_list(spec.get("metrics"), "hpa-invalid", "HPA metrics")
    if metrics != [{
        "type": "Resource",
        "resource": {
            "name": "cpu",
            "target": {"type": "Utilization", "averageUtilization": 65},
        },
    }]:
        raise AcceptanceError("hpa-invalid", "HorizontalPodAutoscaler metric differs from the reviewed CPU target.")

    behavior = require_mapping(spec.get("behavior"), "hpa-invalid", "HPA behavior")
    expected_behavior = {
        "scaleUp": {
            "stabilizationWindowSeconds": 0,
            "selectPolicy": "Max",
            "policies": [
                {"type": "Percent", "value": 100, "periodSeconds": 60},
                {"type": "Pods", "value": 2, "periodSeconds": 60},
            ],
        },
        "scaleDown": {
            "stabilizationWindowSeconds": 600,
            "selectPolicy": "Min",
            "policies": [
                {"type": "Percent", "value": 25, "periodSeconds": 60},
                {"type": "Pods", "value": 1, "periodSeconds": 60},
            ],
        },
    }
    if behavior != expected_behavior:
        raise AcceptanceError("hpa-invalid", "HorizontalPodAutoscaler behavior differs from the reviewed rate limits.")

    status = require_mapping(value.get("status"), "hpa-invalid", "HorizontalPodAutoscaler status")
    observed = require_int(status.get("observedGeneration"), "hpa-invalid", "HPA observedGeneration", minimum=1)
    if observed < generation:
        raise AcceptanceError("hpa-invalid", "HorizontalPodAutoscaler status is stale.")
    current_replicas = require_int(status.get("currentReplicas"), "hpa-invalid", "HPA currentReplicas", minimum=1)
    desired_replicas = require_int(status.get("desiredReplicas"), "hpa-invalid", "HPA desiredReplicas", minimum=1)
    if current_replicas != expected_replicas or desired_replicas != expected_replicas:
        raise AcceptanceError("hpa-invalid", "HorizontalPodAutoscaler has not converged to the expected API replica count.")

    current_metrics = require_list(status.get("currentMetrics"), "hpa-invalid", "HPA currentMetrics")
    if len(current_metrics) != 1:
        raise AcceptanceError("hpa-invalid", "HorizontalPodAutoscaler must report exactly one current CPU metric.")
    current_metric = require_mapping(current_metrics[0], "hpa-invalid", "HPA current metric")
    current_resource = require_mapping(current_metric.get("resource"), "hpa-invalid", "HPA current resource metric")
    current_value = require_mapping(current_resource.get("current"), "hpa-invalid", "HPA current resource value")
    if current_metric.get("type") != "Resource" or current_resource.get("name") != "cpu":
        raise AcceptanceError("hpa-invalid", "HorizontalPodAutoscaler current metric is not CPU resource utilization.")
    current_cpu = require_int(
        current_value.get("averageUtilization"),
        "hpa-invalid",
        "HPA current CPU averageUtilization",
        minimum=0,
    )

    conditions = require_list(status.get("conditions"), "hpa-invalid", "HPA conditions")
    condition_status: dict[str, str] = {}
    for raw in conditions:
        condition = require_mapping(raw, "hpa-invalid", "HPA condition")
        condition_type = require_string(condition.get("type"), "hpa-invalid", "HPA condition type")
        condition_value = require_string(condition.get("status"), "hpa-invalid", "HPA condition status")
        if condition_type not in {"AbleToScale", "ScalingActive", "ScalingLimited"} or condition_type in condition_status:
            raise AcceptanceError("hpa-invalid", "HorizontalPodAutoscaler conditions are incomplete or duplicated.")
        if condition_value not in {"True", "False", "Unknown"}:
            raise AcceptanceError("hpa-invalid", "HorizontalPodAutoscaler condition status is invalid.")
        condition_status[condition_type] = condition_value
    if set(condition_status) != {"AbleToScale", "ScalingActive", "ScalingLimited"}:
        raise AcceptanceError("hpa-invalid", "HorizontalPodAutoscaler conditions are incomplete or unexpected.")
    if condition_status["AbleToScale"] != "True" or condition_status["ScalingActive"] != "True":
        raise AcceptanceError("hpa-invalid", "HorizontalPodAutoscaler metrics-backed scaling loop is not active.")

    return {
        "generation": generation,
        "observedGeneration": observed,
        "minReplicas": 2,
        "maxReplicas": 8,
        "currentReplicas": current_replicas,
        "desiredReplicas": desired_replicas,
        "currentCpuAverageUtilization": current_cpu,
        "targetCpuAverageUtilization": 65,
        "ableToScale": True,
        "scalingActive": True,
        "scalingLimited": condition_status["ScalingLimited"] == "True",
    }


def validate_pdb(value: dict[str, Any], role: RoleSpec, namespace: str) -> dict[str, object]:
    _, _, generation = validate_object_identity(
        value, kind="PodDisruptionBudget", name=role.deployment, namespace=namespace, category="pdb-invalid"
    )
    spec = require_mapping(value.get("spec"), "pdb-invalid", "PodDisruptionBudget spec")
    selector = require_mapping(nested(spec, "selector", "matchLabels"), "pdb-invalid", "PodDisruptionBudget selector")
    if selector != exact_label_selector(role.component):
        raise AcceptanceError("pdb-invalid", "PodDisruptionBudget selector differs from its role.")
    if role.role == "api":
        if spec.get("minAvailable") != 1 or "maxUnavailable" in spec:
            raise AcceptanceError("pdb-invalid", "API PodDisruptionBudget availability rule differs from expectations.")
    elif spec.get("maxUnavailable") != 0 or "minAvailable" in spec:
        raise AcceptanceError("pdb-invalid", "Worker PodDisruptionBudget availability rule differs from expectations.")
    status = require_mapping(value.get("status"), "pdb-invalid", "PodDisruptionBudget status")
    observed = require_int(status.get("observedGeneration"), "pdb-invalid", "PDB observedGeneration", minimum=1)
    if observed < generation:
        raise AcceptanceError("pdb-invalid", "PodDisruptionBudget status is stale.")
    current = require_int(status.get("currentHealthy"), "pdb-invalid", "PDB currentHealthy")
    desired = require_int(status.get("desiredHealthy"), "pdb-invalid", "PDB desiredHealthy")
    expected_pods = require_int(status.get("expectedPods"), "pdb-invalid", "PDB expectedPods")
    disruptions = require_int(status.get("disruptionsAllowed"), "pdb-invalid", "PDB disruptionsAllowed")
    if expected_pods != role.replicas or current != role.replicas:
        raise AcceptanceError("pdb-invalid", "PodDisruptionBudget does not cover every expected healthy Pod.")
    if role.role == "api":
        if desired != 1 or disruptions < 1:
            raise AcceptanceError("pdb-invalid", "API PodDisruptionBudget permits no voluntary disruption.")
    elif desired != role.replicas or disruptions != 0:
        raise AcceptanceError("pdb-invalid", "Worker PodDisruptionBudget must permit zero voluntary disruptions.")
    if status.get("disruptedPods") not in (None, {}):
        raise AcceptanceError("pdb-invalid", "PodDisruptionBudget still tracks disrupted Pods.")
    return {
        "role": role.role,
        "generation": generation,
        "observedGeneration": observed,
        "currentHealthy": current,
        "desiredHealthy": desired,
        "expectedPods": expected_pods,
        "disruptionsAllowed": disruptions,
    }


def reviewed_network_policy_specs(sql_cidr: str) -> dict[str, dict[str, object]]:
    try:
        return network_policy_contract.reviewed_network_policy_specs(sql_cidr)
    except network_policy_contract.NetworkPolicyContractError as error:
        raise AcceptanceError("networkpolicy-invalid", str(error)) from error


def validate_network_policies(
    value: dict[str, Any],
    namespace: str,
    expected_specs_sha256: str,
) -> dict[str, object]:
    category = "networkpolicy-invalid"
    items = list_items(value, category, "NetworkPolicies")
    try:
        normalized = network_policy_contract.normalize_network_policy_items(
            items,
            namespace,
            rendered=False,
        )
        observed_specs_sha256 = network_policy_contract.network_policy_specs_sha256(
            namespace,
            normalized,
        )
    except network_policy_contract.NetworkPolicyContractError as error:
        raise AcceptanceError(category, str(error)) from error
    if observed_specs_sha256 != expected_specs_sha256:
        raise AcceptanceError(
            "networkpolicy-digest-mismatch",
            "Live NetworkPolicy specs differ from the protected release-rendered expectation.",
        )
    return {
        "requiredPresent": sorted(contract.REQUIRED_NETWORK_POLICIES),
        "observedCount": len(items),
        "specsSha256": observed_specs_sha256,
    }


def validate_warning_events(value: dict[str, Any], current_pod_uids: set[str]) -> dict[str, int]:
    items = list_items(value, "warning-events", "Events")
    warnings = [
        item for item in items
        if item.get("type") == "Warning" and nested(item, "involvedObject", "uid") in current_pod_uids
    ]
    if warnings:
        raise AcceptanceError("warning-events", "Current application Pods have Warning events.")
    return {"currentPodWarningEvents": 0}


def validate_health_body(
    body: bytes,
    role: str,
    path: str,
    expected_checks: frozenset[str],
    pod_token: str,
    elapsed_ms: float,
) -> dict[str, object]:
    try:
        value = strict_json_bytes(body)
    except (UnicodeDecodeError, json.JSONDecodeError, ValueError) as error:
        raise AcceptanceError("health-invalid", "Health response is not strict UTF-8 JSON.") from error
    document = require_mapping(value, "health-invalid", "health response")
    if set(document) != {"status", "durationMilliseconds", "correlationId", "checks"} or document.get("status") != "Healthy":
        raise AcceptanceError("health-invalid", "Health response envelope differs from the reviewed contract.")
    checks = require_mapping(document.get("checks"), "health-invalid", "health checks")
    if set(checks) != expected_checks:
        raise AcceptanceError("health-invalid", "Health check names differ from the reviewed role contract.")
    summaries: list[dict[str, str]] = []
    for name in sorted(checks):
        check = require_mapping(checks[name], "health-invalid", "health check result")
        if set(check) != {"status", "description", "durationMilliseconds"} or check.get("status") != "Healthy":
            raise AcceptanceError("health-invalid", "Health check is not Healthy or has an unexpected shape.")
        if not isinstance(check.get("description"), (str, type(None))):
            raise AcceptanceError("health-invalid", "Health description has an unexpected type.")
        summaries.append({"name": name, "status": "Healthy"})
    return {
        "role": role,
        "podToken": pod_token,
        "path": path,
        "httpStatus": 200,
        "bodySha256": hashlib.sha256(body).hexdigest(),
        "bodyBytes": len(body),
        "elapsedMilliseconds": elapsed_ms,
        "checks": summaries,
    }


def collect_health(client: KubectlClient, namespace: str, pods: Iterable[PodObservation], role_specs: dict[str, RoleSpec]) -> list[dict[str, object]]:
    results: list[dict[str, object]] = []
    encoded_namespace = urllib.parse.quote(namespace, safe="")
    for pod in sorted(pods, key=lambda item: item.token):
        encoded_pod = urllib.parse.quote(pod.name, safe="")
        for path, checks in (
            ("/health/live", contract.LIVENESS_CHECKS),
            ("/health/ready", role_specs[pod.role].readiness_checks),
        ):
            public_path = f"/api/v1/namespaces/{encoded_namespace}/pods/{encoded_pod}:8080/proxy{path}"
            public_elapsed_ms = client.expect_raw_rejected(public_path)
            management_path = f"/api/v1/namespaces/{encoded_namespace}/pods/{encoded_pod}:8081/proxy{path}"
            body, elapsed_ms = client.get_raw(management_path)
            summary = validate_health_body(body, pod.role, path, checks, pod.token, elapsed_ms)
            summary.update({
                "publicListenerPort": 8080,
                "managementListenerPort": 8081,
                "publicHealthRouteRejected": True,
                "publicHealthProbeElapsedMilliseconds": public_elapsed_ms,
            })
            results.append(summary)
    return results


def write_evidence(directory: Path, document: dict[str, object]) -> None:
    content = (json.dumps(document, indent=2, sort_keys=True, ensure_ascii=True) + "\n").encode("utf-8")
    digest = hashlib.sha256(content).hexdigest()
    sidecar = f"{digest}  {contract.EVIDENCE_NAME}\n".encode("ascii")
    for name, payload in ((contract.EVIDENCE_NAME, content), (contract.SIDECAR_NAME, sidecar)):
        path = directory / name
        flags = os.O_WRONLY | os.O_CREAT | os.O_EXCL
        if hasattr(os, "O_NOFOLLOW"):
            flags |= os.O_NOFOLLOW
        try:
            descriptor = os.open(path, flags, 0o600)
            with os.fdopen(descriptor, "wb") as stream:
                stream.write(payload)
                stream.flush()
                os.fsync(stream.fileno())
            if os.name != "nt":
                path.chmod(0o600)
        except OSError as error:
            raise AcceptanceError("evidence-write-failed", "Acceptance evidence staging files could not be written safely.") from error
    if os.name == "posix":
        try:
            directory_flags = os.O_RDONLY | getattr(os, "O_DIRECTORY", 0) | getattr(os, "O_CLOEXEC", 0)
            if hasattr(os, "O_NOFOLLOW"):
                directory_flags |= os.O_NOFOLLOW
            descriptor = os.open(directory, directory_flags)
            try:
                os.fsync(descriptor)
            finally:
                os.close(descriptor)
        except OSError as error:
            raise AcceptanceError("evidence-write-failed", "Acceptance evidence staging directory could not be synchronized.") from error


def rename_directory_no_replace(parent_descriptor: int, source_name: str, destination_name: str) -> None:
    try:
        renameat2 = ctypes.CDLL(None, use_errno=True).renameat2
    except AttributeError as error:
        raise AcceptanceError(
            "platform-unsupported",
            "The release runner libc does not provide renameat2 no-replace publication.",
        ) from error
    renameat2.argtypes = [ctypes.c_int, ctypes.c_char_p, ctypes.c_int, ctypes.c_char_p, ctypes.c_uint]
    renameat2.restype = ctypes.c_int
    result = renameat2(
        parent_descriptor,
        os.fsencode(source_name),
        parent_descriptor,
        os.fsencode(destination_name),
        1,  # RENAME_NOREPLACE
    )
    if result == 0:
        return
    error_number = ctypes.get_errno()
    if error_number == errno.EEXIST:
        raise AcceptanceError("output-unsafe", "Evidence output path appeared before atomic publication.")
    raise AcceptanceError(
        "evidence-write-failed",
        "Acceptance evidence directory could not be published with no-replace semantics.",
    ) from OSError(error_number, os.strerror(error_number))


def cleanup_evidence_staging(parent_descriptor: int, staging_name: str) -> None:
    directory_flags = os.O_RDONLY | getattr(os, "O_DIRECTORY", 0) | getattr(os, "O_CLOEXEC", 0)
    if hasattr(os, "O_NOFOLLOW"):
        directory_flags |= os.O_NOFOLLOW
    staging_descriptor: int | None = None
    try:
        staging_descriptor = os.open(staging_name, directory_flags, dir_fd=parent_descriptor)
        entries = set(os.listdir(staging_descriptor))
        allowed = {contract.EVIDENCE_NAME, contract.SIDECAR_NAME}
        if not entries.issubset(allowed):
            raise AcceptanceError(
                "evidence-write-failed",
                "Failed evidence staging contains an unexpected entry and was preserved for investigation.",
            )
        for name in sorted(entries):
            metadata = os.stat(name, dir_fd=staging_descriptor, follow_symlinks=False)
            if not stat.S_ISREG(metadata.st_mode) or has_reparse_point(metadata) or metadata.st_nlink != 1:
                raise AcceptanceError(
                    "evidence-write-failed",
                    "Failed evidence staging entry identity is unsafe and was preserved for investigation.",
                )
        for name in sorted(entries):
            os.unlink(name, dir_fd=staging_descriptor)
        os.fsync(staging_descriptor)
        os.close(staging_descriptor)
        staging_descriptor = None
        os.rmdir(staging_name, dir_fd=parent_descriptor)
        os.fsync(parent_descriptor)
    except AcceptanceError:
        raise
    except OSError as error:
        raise AcceptanceError(
            "evidence-write-failed",
            "Failed evidence staging could not be cleaned exactly and was preserved for investigation.",
        ) from error
    finally:
        if staging_descriptor is not None:
            os.close(staging_descriptor)


def publish_evidence(
    directory: Path,
    document: dict[str, object],
    expected: contract.EvidenceExpectations,
    *,
    require_passed: bool,
) -> None:
    if os.path.lexists(directory):
        raise AcceptanceError("output-unsafe", "Evidence output path already exists before publication.")
    parent = directory.parent
    directory_flags = os.O_RDONLY | getattr(os, "O_DIRECTORY", 0) | getattr(os, "O_CLOEXEC", 0)
    if hasattr(os, "O_NOFOLLOW"):
        directory_flags |= os.O_NOFOLLOW
    parent_descriptor: int | None = None
    staging_name: str | None = None
    published = False
    try:
        parent_descriptor = os.open(parent, directory_flags)
        parent_metadata = os.fstat(parent_descriptor)
        parent_path_metadata = os.stat(parent, follow_symlinks=False)
        if (
            not stat.S_ISDIR(parent_metadata.st_mode)
            or stable_node_identity(parent_path_metadata) != stable_node_identity(parent_metadata)
            or has_reparse_point(parent_path_metadata)
            or stat.S_IMODE(parent_metadata.st_mode) & 0o022
        ):
            raise AcceptanceError("output-unsafe", "Evidence output parent identity or permissions changed before publication.")
        for _ in range(32):
            candidate = f".coding-agent-target-evidence-{uuid.uuid4().hex}.staging"
            try:
                os.mkdir(candidate, 0o700, dir_fd=parent_descriptor)
                staging_name = candidate
                break
            except FileExistsError:
                continue
        if staging_name is None:
            raise AcceptanceError("evidence-write-failed", "Private evidence staging name could not be allocated.")
        staging = parent / staging_name
        staging.chmod(0o700)
        write_evidence(staging, document)
        contract.validate_evidence_directory(staging, expected, require_passed=require_passed)
        rename_directory_no_replace(parent_descriptor, staging_name, directory.name)
        published = True
        os.fsync(parent_descriptor)
        contract.validate_evidence_directory(directory, expected, require_passed=require_passed)
    except AcceptanceError:
        raise
    except (OSError, UnicodeError, ValueError) as error:
        raise AcceptanceError("evidence-write-failed", "Acceptance evidence publication failed closed.") from error
    finally:
        if parent_descriptor is not None:
            try:
                if staging_name is not None and not published:
                    cleanup_evidence_staging(parent_descriptor, staging_name)
            finally:
                os.close(parent_descriptor)


def utc_timestamp() -> str:
    return dt.datetime.now(dt.timezone.utc).isoformat(timespec="milliseconds").replace("+00:00", "Z")


def failed_document(expected: contract.EvidenceExpectations, category: str) -> dict[str, object]:
    return {
        "schema": contract.SCHEMA,
        "result": "failed",
        "verifiedAtUtc": utc_timestamp(),
        "sourceCommit": expected.source_commit,
        "changeIdSha256": hashlib.sha256(expected.change_id.encode("utf-8")).hexdigest(),
        "binding": contract.expectation_binding(expected),
        "failureCategory": category,
        "limitations": list(contract.LIMITATIONS),
    }

def run_acceptance(
    expected: contract.EvidenceExpectations,
    client: KubectlClient,
    expected_credential_id: str,
) -> dict[str, object]:
    current_context = client.text(["config", "current-context"], category="context-mismatch")
    if current_context != expected.context:
        raise AcceptanceError("context-mismatch", "Kubeconfig current context differs from the explicitly approved context.")
    validate_versions(client.json(["version", "--output=json"], category="version-mismatch"), expected)
    validate_identity(client.whoami(), expected_credential_id)
    validate_namespace(
        client.get_object("namespace", "kube-system"),
        "kube-system",
        expected.kube_system_uid,
        pod_security=False,
    )
    validate_namespace(
        client.get_object("namespace", expected.namespace),
        expected.namespace,
        expected.namespace_uid,
        pod_security=True,
    )
    validate_permissions(client, expected.namespace)

    workspace_storage_class = validate_workspace_storage_class(
        client.get_object(
            "storageclass.storage.k8s.io",
            contract.WORKSPACE_STORAGE_CLASS_NAME,
        ),
        expected.workspace_csi_provisioner,
        expected.workspace_storage_class_uid,
    )
    workspace_volume = validate_workspace_pvc(
        client.get_object(
            "persistentvolumeclaim",
            "coding-agent-workspace",
            namespace=expected.namespace,
        ),
        expected.namespace,
        workspace_storage_class,
    )

    roles = {
        "api": RoleSpec(
            role="api",
            deployment="coding-agent-api",
            component="api",
            service_account="coding-agent-api",
            config_map="coding-agent-api-config",
            replicas=expected.api_replicas,
            strategy="RollingUpdate",
            health_host=f"coding-agent.{expected.namespace}.svc",
            readiness_checks=contract.API_CHECKS,
        ),
        "worker": RoleSpec(
            role="worker",
            deployment="coding-agent-worker",
            component="worker",
            service_account="coding-agent-worker",
            config_map="coding-agent-worker-config",
            replicas=expected.worker_replicas,
            strategy="Recreate",
            health_host=f"coding-agent-worker.{expected.namespace}.svc",
            readiness_checks=contract.WORKER_CHECKS,
        ),
    }
    for role in roles.values():
        client.rollout_status(role.deployment)

    configuration = validate_configmaps(
        client.get_object("configmap", "coding-agent-config", namespace=expected.namespace),
        client.get_object("configmap", "coding-agent-api-config", namespace=expected.namespace),
        client.get_object("configmap", "coding-agent-worker-config", namespace=expected.namespace),
        expected,
    )

    rollout_summaries: list[dict[str, object]] = []
    pods: list[PodObservation] = []
    for role in roles.values():
        selector = f"app.kubernetes.io/name=coding-agent,app.kubernetes.io/component={role.component}"
        deployment_summary, deployment_uid = validate_deployment(
            client.get_object("deployment.apps", role.deployment, namespace=expected.namespace),
            role,
            expected,
        )
        active_replicaset_uid, hashes = validate_replicasets(
            client.list_objects("replicasets.apps", selector=selector),
            role,
            deployment_uid,
            expected,
        )
        role_pods = validate_pods(
            client.list_objects("pods", selector=selector),
            role,
            active_replicaset_uid,
            hashes,
            expected,
        )
        pods.extend(role_pods)
        deployment_summary.update({
            "podTokens": sorted(item.token for item in role_pods),
            "nodeTokens": sorted({item.node_token for item in role_pods}),
            "imageIdTokens": sorted(item.image_id_token for item in role_pods),
        })
        rollout_summaries.append(deployment_summary)

    api_pods = {item.name: item for item in pods if item.role == "api"}
    validate_service(
        client.get_object("service", "coding-agent", namespace=expected.namespace),
        "coding-agent",
        expected.namespace,
        exact_label_selector("api"),
        "http",
        80,
        "http",
    )
    validate_service(
        client.get_object("service", "coding-agent-docker-sandbox", namespace=expected.namespace),
        "coding-agent-docker-sandbox",
        expected.namespace,
        {"app.kubernetes.io/name": "coding-agent-docker-sandbox"},
        "docker-tls",
        2376,
        "docker-tls",
    )
    api_endpoint_tokens, _ = validate_endpoint_slices(
        client.list_objects("endpointslices.discovery.k8s.io", selector="kubernetes.io/service-name=coding-agent"),
        service_name="coding-agent",
        namespace=expected.namespace,
        pods_by_name=api_pods,
        expected_port_name="http",
        expected_port=8080,
    )
    _, sandbox_ready_count = validate_endpoint_slices(
        client.list_objects("endpointslices.discovery.k8s.io", selector="kubernetes.io/service-name=coding-agent-docker-sandbox"),
        service_name="coding-agent-docker-sandbox",
        namespace=expected.namespace,
        pods_by_name=None,
        expected_port_name="docker-tls",
        expected_port=2376,
    )
    services = {
        "apiSelectorVerified": True,
        "apiEndpointPodTokens": sorted(api_endpoint_tokens),
        "sandboxReadyEndpointCount": sandbox_ready_count,
    }

    horizontal_pod_autoscaler = validate_horizontal_pod_autoscaler(
        client.get_object(
            "horizontalpodautoscaler.autoscaling",
            "coding-agent-api",
            namespace=expected.namespace,
        ),
        expected.namespace,
        expected.api_replicas,
    )

    pdbs = [
        validate_pdb(
            client.get_object("poddisruptionbudget.policy", role.deployment, namespace=expected.namespace),
            role,
            expected.namespace,
        )
        for role in roles.values()
    ]
    policies = validate_network_policies(
        client.list_objects("networkpolicies.networking.k8s.io"),
        expected.namespace,
        expected.network_policy_specs_sha256,
    )
    warnings = validate_warning_events(client.list_objects("events"), {item.uid for item in pods})
    health = collect_health(client, expected.namespace, pods, roles)

    document: dict[str, object] = {
        "schema": contract.SCHEMA,
        "result": "passed",
        "verifiedAtUtc": utc_timestamp(),
        "sourceCommit": expected.source_commit,
        "changeIdSha256": hashlib.sha256(expected.change_id.encode("utf-8")).hexdigest(),
        "binding": contract.expectation_binding(expected),
        "cluster": {
            "kubectlSha256": expected.kubectl_sha256,
            "clientVersion": expected.client_version,
            "serverVersion": expected.server_version,
            "apiServerToken": contract.pseudonym("api-server", expected.api_server),
            "clusterCaSha256": expected.cluster_ca_sha256,
            "kubeconfigStaticTokenVerified": True,
            "podSecurityVerified": True,
        },
        "authorization": {
            "subjectToken": contract.pseudonym(
                "acceptance-subject",
                contract.EXPECTED_ACCEPTANCE_SUBJECT,
            ),
            "subjectGroupsVerified": True,
            "credentialIdVerified": True,
            "requiredChecks": len(contract.REQUIRED_PERMISSIONS),
            "forbiddenChecks": len(contract.FORBIDDEN_PERMISSIONS),
            "leastPrivilegeVerified": True,
        },
        "configuration": configuration,
        "workspaceVolume": workspace_volume,
        "rollouts": sorted(rollout_summaries, key=lambda item: str(item["role"])),
        "services": services,
        "horizontalPodAutoscaler": horizontal_pod_autoscaler,
        "podDisruptionBudgets": sorted(pdbs, key=lambda item: str(item["role"])),
        "networkPolicies": policies,
        "warnings": warnings,
        "health": sorted(health, key=lambda item: (str(item["role"]), str(item["podToken"]), str(item["path"]))),
        "limitations": list(contract.LIMITATIONS),
    }
    contract.validate_passed_document(document, expected)
    return document


def parser() -> argparse.ArgumentParser:
    value = argparse.ArgumentParser(description=__doc__)
    value.add_argument("--kubectl", required=True, type=Path)
    value.add_argument("--kubeconfig", required=True, type=Path)
    value.add_argument("--output-dir", required=True, type=Path)
    value.add_argument("--expected-token-audience", required=True)
    value.add_argument(
        "--stale-runtime-minimum-age-seconds",
        type=int,
        default=DEFAULT_STALE_RUNTIME_AGE_SECONDS,
    )
    value.add_argument(
        "--stale-runtime-reap-seconds",
        type=int,
        default=DEFAULT_STALE_RUNTIME_REAP_SECONDS,
    )
    contract.add_expectation_arguments(value)
    return value


def persist_failure(directory: Path, expected: contract.EvidenceExpectations, category: str) -> None:
    if os.path.lexists(directory):
        return
    document = failed_document(expected, category)
    contract.validate_failure_document(document, expected)
    publish_evidence(directory, document, expected, require_passed=False)


def main() -> int:
    args = parser().parse_args()
    inputs_validated = False
    expected: contract.EvidenceExpectations | None = None
    try:
        require_production_platform()
        expected = contract.expectations_from_args(args)
        contract.validate_expectations(expected)
        snapshot = validate_local_paths(
            args.kubectl,
            args.kubeconfig,
            args.output_dir,
            expected.kubectl_sha256,
        )
        inputs_validated = True
        if os.name == "posix":
            reap_summary = reap_stale_private_runtimes(
                args.output_dir.parent,
                minimum_age_seconds=args.stale_runtime_minimum_age_seconds,
                maximum_elapsed_seconds=args.stale_runtime_reap_seconds,
            )
            if reap_summary.retained:
                raise AcceptanceError(
                    "runtime-reap-unsafe",
                    "One or more ambiguous stale-runtime candidates were retained for operator isolation.",
                )
        runtime = create_private_runtime(args.output_dir.parent, snapshot)
        client: KubectlClient | None = None
        try:
            client = KubectlClient(
                runtime.kubectl,
                runtime.kubeconfig,
                runtime.cache,
                expected.context,
                expected.namespace,
            )
            token_audit = audit_resolved_kubeconfig(expected, client, args.expected_token_audience)
            document = run_acceptance(expected, client, token_audit.credential_id)
        finally:
            try:
                if client is not None:
                    client.close()
            finally:
                cleanup_private_runtime(runtime)
        publish_evidence(args.output_dir, document, expected, require_passed=True)
    except AcceptanceError as error:
        if inputs_validated and expected is not None:
            try:
                persist_failure(args.output_dir, expected, error.category)
            except (AcceptanceError, OSError, UnicodeError, ValueError):
                pass
        print(f"Kubernetes target acceptance failed [{error.category}]: {error}", file=sys.stderr)
        return 1
    except (OSError, UnicodeError, ValueError, json.JSONDecodeError) as error:
        category = "input-invalid" if not inputs_validated else "internal-failure"
        if inputs_validated and expected is not None:
            try:
                persist_failure(args.output_dir, expected, category)
            except (AcceptanceError, OSError, UnicodeError, ValueError):
                pass
        print(f"Kubernetes target acceptance failed [{category}].", file=sys.stderr)
        return 1
    print(f"Kubernetes target acceptance passed; evidence: {args.output_dir / contract.EVIDENCE_NAME}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
