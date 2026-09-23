#!/usr/bin/env python3
"""Validate that admission-gate construction and host composition remain fail-closed."""

from __future__ import annotations

import argparse
import re
from dataclasses import dataclass
from pathlib import Path


CONTROLLER = Path("src/CodingAgent.Api/Controllers/AgentController.cs")
JOBS_CONTROLLER = Path("src/CodingAgent.Api/Controllers/AgentJobsController.cs")
MANAGER = Path("src/CodingAgent.Api/Jobs/AgentJobManager.cs")
PROGRAM = Path("src/CodingAgent.Api/Program.cs")
WORKER_GATE = Path("src/CodingAgent.Api/Jobs/WorkerExecutionAdmissionGate.cs")
WORKER_HEALTH_CHECK = Path("src/CodingAgent.Api/Health/WorkerExecutionAdmissionHealthCheck.cs")
READINESS_COORDINATOR = Path("src/CodingAgent.Api/Health/AgentReadinessCoordinator.cs")
SOURCE_ROOT = Path("src")


class AdmissionGateConstructionError(RuntimeError):
    pass


@dataclass(frozen=True)
class AdmissionGateConstructionResult:
    source_files: int
    controller_contracts: int
    manager_contracts: int
    composition_contracts: int
    role_binding_contracts: int
    disabled_worker_contracts: int
    worker_decision_contracts: int
    readiness_contracts: int
    retained_cancellation_contracts: int
    readiness_log_contracts: int
    readiness_metric_contracts: int


def _display(path: Path, root: Path) -> str:
    try:
        return path.relative_to(root).as_posix()
    except ValueError:
        return str(path)


def _read_regular_text(path: Path, root: Path) -> str:
    if path.is_symlink() or not path.is_file():
        raise AdmissionGateConstructionError(
            f"{_display(path, root)}: required source must be a regular non-symlink file."
        )
    raw = path.read_bytes()
    if b"\r" in raw:
        raise AdmissionGateConstructionError(f"{_display(path, root)}: CR bytes are forbidden.")
    try:
        return raw.decode("utf-8")
    except UnicodeDecodeError as error:
        raise AdmissionGateConstructionError(
            f"{_display(path, root)}: source must be valid UTF-8."
        ) from error


def _require(pattern: str, text: str, path: Path, root: Path, message: str) -> None:
    if re.search(pattern, text, flags=re.MULTILINE | re.DOTALL) is None:
        raise AdmissionGateConstructionError(f"{_display(path, root)}: {message}")


def _validate_controller(path: Path, root: Path, closing: str) -> int:
    text = _read_regular_text(path, root)
    _require(
        rf"IAgentSubmissionAdmissionGate\s+submissionAdmissionGate\s*{closing}",
        text,
        path,
        root,
        "submission admission gate must be a required non-nullable constructor parameter.",
    )
    if re.search(
        r"IAgentSubmissionAdmissionGate\?\s+submissionAdmissionGate|"
        r"submissionAdmissionGate\s*=\s*null",
        text,
    ):
        raise AdmissionGateConstructionError(
            f"{_display(path, root)}: optional submission admission gate parameters are forbidden."
        )
    _require(
        r"_submissionAdmissionGate\s*=\s*submissionAdmissionGate\s*"
        r"\?\?\s*throw\s+new\s+ArgumentNullException\(nameof\(submissionAdmissionGate\)\)",
        text,
        path,
        root,
        "null submission gate must fail during controller construction.",
    )
    return 2


def _validate_manager(root: Path) -> tuple[int, int]:
    path = root / MANAGER
    text = _read_regular_text(path, root)
    _require(
        r"AgentJobOptions\s+options\s*,\s*"
        r"IWorkerExecutionAdmissionGate\s+workerExecutionAdmissionGate\s*,\s*"
        r"IAgentSubmissionAdmissionGate\s+submissionAdmissionGate\s*,",
        text,
        path,
        root,
        "worker and submission admission gates must be adjacent required constructor parameters.",
    )
    if re.search(
        r"IWorkerExecutionAdmissionGate\?\s+workerExecutionAdmissionGate|"
        r"IAgentSubmissionAdmissionGate\?\s+submissionAdmissionGate|"
        r"(?:workerExecutionAdmissionGate|submissionAdmissionGate)\s*=\s*null",
        text,
    ):
        raise AdmissionGateConstructionError(
            f"{_display(path, root)}: nullable or optional manager admission gates are forbidden."
        )
    _require(
        r"_submissionAdmissionGate\s*=\s*submissionAdmissionGate\s*"
        r"\?\?\s*throw\s+new\s+ArgumentNullException\(nameof\(submissionAdmissionGate\)\)",
        text,
        path,
        root,
        "missing submission gate must fail manager construction.",
    )
    _require(
        r"_workerExecutionAdmissionGate\s*=\s*workerExecutionAdmissionGate\s*"
        r"\?\?\s*throw\s+new\s+ArgumentNullException\(nameof\(workerExecutionAdmissionGate\)\)",
        text,
        path,
        root,
        "missing worker gate must fail manager construction for every host role.",
    )
    if re.search(
        r"_workerExecutionAdmissionGate\s*=\s*[^;]*DisabledWorkerExecutionAdmissionGate\.Instance",
        text,
        flags=re.DOTALL,
    ):
        raise AdmissionGateConstructionError(
            f"{_display(path, root)}: manager-side disabled-gate fallback is forbidden."
        )
    _require(
        r"_workerEnabled\s*=\s*role\s+is\s+AgentHostRole\.Combined\s+or\s+AgentHostRole\.Worker\s*;",
        text,
        path,
        root,
        "worker-enabled role classification is missing.",
    )
    _require(
        r"workerExecutionDisabled\s*=\s*ReferenceEquals\(\s*"
        r"_workerExecutionAdmissionGate\s*,\s*DisabledWorkerExecutionAdmissionGate\.Instance\s*\)",
        text,
        path,
        root,
        "role binding must identify the exact disabled worker gate singleton.",
    )
    _require(
        r"if\s*\(\s*_workerEnabled\s*&&\s*workerExecutionDisabled\s*\)\s*\{\s*"
        r"throw\s+new\s+InvalidOperationException\(\s*"
        r'"Worker-enabled host roles cannot use the disabled worker execution admission gate\."\s*\)',
        text,
        path,
        root,
        "worker-enabled roles must reject the disabled worker gate.",
    )
    _require(
        r"if\s*\(\s*!_workerEnabled\s*&&\s*!workerExecutionDisabled\s*\)\s*\{\s*"
        r"throw\s+new\s+InvalidOperationException\(\s*"
        r'"API-only hosts require the disabled worker execution admission gate\."\s*\)',
        text,
        path,
        root,
        "API-only hosts must reject every non-disabled worker gate.",
    )
    return 4, 4


def _validate_program(root: Path) -> int:
    path = root / PROGRAM
    text = _read_regular_text(path, root)
    registration = "builder.Services.AddSingleton<IWorkerExecutionAdmissionGate>(sp =>"
    if text.count(registration) != 1:
        raise AdmissionGateConstructionError(
            f"{_display(path, root)}: exactly one explicit worker admission gate registration is required."
        )
    start = text.index(registration)
    end_marker = "builder.Services.AddSingleton<ILlmDurabilityCheckpoint"
    end = text.find(end_marker, start)
    if end < 0:
        raise AdmissionGateConstructionError(
            f"{_display(path, root)}: worker admission registration boundary is missing."
        )
    block = text[start:end]
    _require(
        r"if\s*\(\s*!runsWorker\s*\)\s*return\s+DisabledWorkerExecutionAdmissionGate\.Instance\s*;",
        block,
        path,
        root,
        "API-only composition must explicitly return the disabled worker gate singleton.",
    )
    _require(
        r"sp\.GetRequiredService<DeploymentRouteWorkerExecutionAdmissionGate>\(\)",
        block,
        path,
        root,
        "worker composition must require deployment-route admission.",
    )
    _require(
        r"sp\.GetRequiredService<DeveloperReceiptAuthenticationWorkerExecutionAdmissionGate>\(\)",
        block,
        path,
        root,
        "worker composition must require developer-receipt authentication admission.",
    )
    _require(
        r"if\s*\(\s*usesDockerExecution\s*\)\s*"
        r"gates\.Add\(sp\.GetRequiredService<DockerWorkerExecutionAdmissionGate>\(\)\)\s*;",
        block,
        path,
        root,
        "Docker worker composition must retain daemon admission.",
    )
    _require(
        r"return\s+new\s+BoundedWorkerExecutionAdmissionGate\(\s*"
        r"new\s+CompositeWorkerExecutionAdmissionGate\(gates\.ToArray\(\)\),\s*"
        r"TimeSpan\.FromSeconds\(sp\.GetRequiredService<AgentJobOptions>\(\)\."
        r"WorkerAdmissionCheckTimeoutSeconds\),\s*"
        r"sp\.GetRequiredService<TimeProvider>\(\),\s*"
        r"sp\.GetRequiredService<ILogger<BoundedWorkerExecutionAdmissionGate>>\(\)\s*\)\s*;",
        block,
        path,
        root,
        "worker-enabled composition must wrap the reviewed composite gate in the bounded deadline gate.",
    )
    return 5


def _validate_disabled_worker_gate(root: Path) -> int:
    path = root / WORKER_GATE
    text = _read_regular_text(path, root)
    _require(
        r"internal\s+sealed\s+class\s+DisabledWorkerExecutionAdmissionGate\s*:\s*IWorkerExecutionAdmissionGate",
        text,
        path,
        root,
        "disabled worker gate singleton is missing.",
    )
    _require(
        r"WorkerExecutionAdmissionDecision\.Denied\(ReasonCode,\s*RetryAfter\)",
        text,
        path,
        root,
        "disabled worker gate must return a denied decision.",
    )
    class_match = re.search(
        r"internal\s+sealed\s+class\s+DisabledWorkerExecutionAdmissionGate.*?\n}\n",
        text,
        flags=re.DOTALL,
    )
    if class_match is None or "WorkerExecutionAdmissionDecision.Accepted(" in class_match.group(0):
        raise AdmissionGateConstructionError(
            f"{_display(path, root)}: disabled worker gate must never contain an accepted decision."
        )
    return 3


def _validate_worker_decision_contract(root: Path) -> int:
    gate_path = root / WORKER_GATE
    gate_text = _read_regular_text(gate_path, root)
    manager_path = root / MANAGER
    manager_text = _read_regular_text(manager_path, root)
    requirements = (
        (
            r'InvalidDecisionReasonCode\s*=\s*"runtime-gate-invalid-decision"',
            "invalid decisions must use the stable low-cardinality reason code.",
        ),
        (
            r"MaximumReasonCodeLength\s*=\s*96",
            "worker admission reason codes must retain the reviewed length bound.",
        ),
        (
            r"InvalidDecisionRetryAfter\s*=\s*TimeSpan\.FromSeconds\(5\)",
            "invalid decisions must retain the bounded five-second retry.",
        ),
        (
            r"MaximumRetryAfter\s*=\s*TimeSpan\.FromMinutes\(5\)",
            "worker admission retry delays must retain the reviewed upper bound.",
        ),
        (
            r"internal\s+static\s+WorkerExecutionAdmissionDecision\s+FailClosedIfInvalid\(.*?"
            r"decision\s+is\s+null.*?IsValidReasonCode\(decision\.ReasonCode\).*?"
            r"decision\.CanAcceptWork\s*&&\s*decision\.RetryAfter\s*!=\s*TimeSpan\.Zero.*?"
            r"decision\.RetryAfter\s*<=\s*TimeSpan\.Zero\s*\|\|\s*"
            r"decision\.RetryAfter\s*>\s*MaximumRetryAfter.*?"
            r"return\s+Denied\(InvalidDecisionReasonCode,\s*InvalidDecisionRetryAfter\)",
            "malformed or unbounded worker admission decisions must fail closed.",
        ),
        (
            r"gates\.Distinct\(ReferenceEqualityComparer\.Instance\)\.Count\(\)\s*!=\s*gates\.Length",
            "duplicate composite admission gate instances must fail construction.",
        ),
        (
            r"WorkerExecutionAdmissionDecision\.FailClosedIfInvalid\(\s*"
            r"await\s+gate\.CheckAsync\(cancellationToken\)\.ConfigureAwait\(false\)\s*\)",
            "the composite gate must validate every inner decision before accepting or continuing.",
        ),
        (
            r'TimeoutReasonCode\s*=\s*"runtime-gate-timeout"',
            "worker admission timeouts must use the stable low-cardinality reason code.",
        ),
        (
            r"TimeoutRetryAfter\s*=\s*TimeSpan\.FromSeconds\(5\)",
            "worker admission timeouts must retain the bounded five-second retry.",
        ),
        (
            r"private\s+InFlightCheck\?\s+_inFlightCheck",
            "bounded worker admission must retain one process-wide in-flight check.",
        ),
        (
            r"innerTask\s*=\s*Task\.Run\(.*?_innerGate\.CheckAsync\(check\.Cancellation\.Token\).*?"
            r"CancellationToken\.None\)",
            "custom gate synchronous startup must remain isolated and receive timeout cancellation.",
        ),
        (
            r"innerTask\s*\.WaitAsync\(_timeout,\s*_timeProvider,\s*CancellationToken\.None\)",
            "worker admission must enforce the configured monotonic deadline.",
        ),
        (
            r"catch\s*\(TimeoutException\).*?TrySetResult\(WorkerExecutionAdmissionDecision\.Denied\(\s*"
            r"TimeoutReasonCode,\s*TimeoutRetryAfter\)\).*?TryCancel\(check\.Cancellation\).*?"
            r"ObserveLateCompletionAsync\(innerTask,\s*check\.Cancellation\.Token\)",
            "timeout must publish denial, cancel cooperatively, and observe the late outcome.",
        ),
        (
            r"if\s*\(ReferenceEquals\(_inFlightCheck,\s*check\)\)\s*"
            r"_inFlightCheck\s*=\s*null",
            "a timed-out ignored-cancellation gate must block replacement flights until it settles.",
        ),
    )
    for pattern, message in requirements:
        _require(pattern, gate_text, gate_path, root, message)

    _require(
        r"decision\s*=\s*WorkerExecutionAdmissionDecision\.FailClosedIfInvalid\(\s*"
        r"await\s+_workerExecutionAdmissionGate\.CheckAsync\(admissionToken\)\s*\)",
        manager_text,
        manager_path,
        root,
        "the worker claim loop must validate the final admission decision defensively.",
    )
    _require(
        r'"runtime-gate-invalid-decision"\s*=>\s*reasonCode',
        manager_text,
        manager_path,
        root,
        "invalid-decision metrics must retain their bounded reason code.",
    )
    _require(
        r'"runtime-gate-timeout"\s*=>\s*reasonCode',
        manager_text,
        manager_path,
        root,
        "timeout metrics must retain their bounded reason code.",
    )
    return len(requirements) + 3


def _validate_worker_readiness_contract(root: Path) -> int:
    path = root / WORKER_HEALTH_CHECK
    text = _read_regular_text(path, root)
    requirements = (
        (
            r"internal\s+sealed\s+class\s+WorkerExecutionAdmissionHealthCheck\s*:\s*IHealthCheck",
            "final worker admission readiness health check type is required.",
        ),
        (
            r"private\s+readonly\s+IWorkerExecutionAdmissionGate\s+_gate\s*;",
            "readiness must depend on the final worker admission authority interface.",
        ),
        (
            r"WorkerExecutionAdmissionHealthCheck\(IWorkerExecutionAdmissionGate\s+gate\).*?"
            r"_gate\s*=\s*gate\s*\?\?\s*throw\s+new\s+ArgumentNullException\(nameof\(gate\)\)",
            "missing final worker admission authority must fail health-check construction.",
        ),
        (
            r"WorkerExecutionAdmissionDecision\.FailClosedIfInvalid\(\s*"
            r"await\s+_gate\.CheckAsync\(cancellationToken\)\.ConfigureAwait\(false\)\s*\)",
            "readiness must call and defensively validate the final admission authority.",
        ),
        (
            r"catch\s*\(OperationCanceledException\)\s+when\s*"
            r"\(cancellationToken\.IsCancellationRequested\)\s*\{\s*throw\s*;\s*\}",
            "caller cancellation must propagate unchanged from readiness.",
        ),
        (
            r"catch\s*\(Exception\)\s*\{\s*"
            r"return\s+HealthCheckResult\.Unhealthy\(FailedDescription\)\s*;\s*\}",
            "unexpected admission failures must fail readiness closed without exception leakage.",
        ),
        (
            r"if\s*\(decision\.CanAcceptWork\)\s*"
            r"return\s+HealthCheckResult\.Healthy\(HealthyDescription\)\s*;",
            "only an accepted final decision may make readiness healthy.",
        ),
        (
            r"_\s*=>\s*HealthCheckResult\.Unhealthy\(DeniedDescription\)",
            "all unrecognized denials must remain unhealthy with a fixed description.",
        ),
    )
    for pattern, message in requirements:
        _require(pattern, text, path, root, message)

    if re.search(
        r"(?:DeploymentRoute|Docker|DeveloperReceiptAuthentication)WorkerExecutionAdmissionGate",
        text,
    ):
        raise AdmissionGateConstructionError(
            f"{_display(path, root)}: readiness must not bypass the final worker admission authority."
        )

    program_path = root / PROGRAM
    program_text = _read_regular_text(program_path, root)
    registration = (
        'healthChecks.AddCheck<WorkerExecutionAdmissionHealthCheck>(\n'
        '        "worker-execution-admission",\n'
        '        tags: ["ready"]);'
    )
    if program_text.count(registration) != 1:
        raise AdmissionGateConstructionError(
            f"{_display(program_path, root)}: exactly one reviewed worker admission readiness registration is required."
        )
    health_start = program_text.index("var healthChecks = builder.Services.AddHealthChecks()")
    worker_start = program_text.find("if (runsWorker)\n{", health_start)
    health_end = program_text.find(
        "builder.Services.AddSingleton<IAgentReadinessCheckRunner", worker_start
    )
    if worker_start < 0 or health_end < 0 or registration not in program_text[worker_start:health_end]:
        raise AdmissionGateConstructionError(
            f"{_display(program_path, root)}: final worker admission readiness must be registered only for Worker roles."
        )
    return len(requirements) + 2

def _validate_shutdown_readiness_contract(root: Path) -> int:
    path = root / READINESS_COORDINATOR
    text = _read_regular_text(path, root)
    requirements = (
        (
            r"public\s+AgentReadinessCoordinator\(.*?"
            r"IHostApplicationLifetime\s+applicationLifetime\s*\).*?"
            r"applicationLifetime\?\.ApplicationStopping\s*"
            r"\?\?\s*throw\s+new\s+ArgumentNullException\(nameof\(applicationLifetime\)\)",
            "production readiness coordination must bind the host ApplicationStopping token fail closed.",
        ),
        (
            r"_applicationStoppingRegistration\s*=\s*applicationStopping\.Register\(\s*"
            r"static\s+state\s*=>\s*\(\(AgentReadinessCoordinator\)state!\)\.OnApplicationStopping\(\),\s*"
            r"this\s*\)\s*;",
            "the host stopping token must register the permanent readiness fence.",
        ),
        (
            r"private\s+ReadinessFlight\?\s+GetOrStartFlight\(out\s+bool\s+deadlineCleanupPending\).*?"
            r"lock\s*\(_flightSync\).*?if\s*\(_applicationStopping\s*!=\s*0\)\s*"
            r"return\s+null\s*;.*?if\s*\(_flight\s+is\s+not\s+null\)",
            "stopping must close new readiness aggregate admission under the single-flight lock.",
        ),
        (
            r"var\s+report\s*=\s*await\s+flight\.Report\.Task\.WaitAsync\(cancellationToken\)\s*;\s*"
            r"return\s+Volatile\.Read\(ref\s+_applicationStopping\)\s*!=\s*0\s*"
            r"\?\s*CreateApplicationStoppingReport\(\)\s*:\s*report\s*;",
            "readiness responses must recheck the stopping fence after awaiting a shared flight.",
        ),
        (
            r"private\s+async\s+Task\s+RunFlightAsync\(ReadinessFlight\s+flight\).*?"
            r"if\s*\(Volatile\.Read\(ref\s+_applicationStopping\)\s*!=\s*0\).*?"
            r"CreateApplicationStoppingReport\(\).*?return\s*;.*?"
            r"MarkPhysicalExecutionStarted\(\).*?ExecutePhysicalReadinessAsync\(cancellation\.Token\)",
            "a queued readiness flight must recheck stopping before starting the physical aggregate.",
        ),
        (
            r"private\s+void\s+CompleteFlight\(.*?lock\s*\(_flightSync\)\s*\{\s*"
            r"if\s*\(_applicationStopping\s*!=\s*0\)\s*\{.*?"
            r"report\s*=\s*CreateApplicationStoppingReport\(\)\s*;.*?"
            r"outcome\s*=\s*\"unhealthy\"\s*;.*?"
            r"completed\s*=\s*flight\.Report\.TrySetResult\(report\)",
            "result publication must linearize under the flight lock and suppress late healthy results.",
        ),
        (
            r"private\s+void\s+OnApplicationStopping\(\).*?lock\s*\(_flightSync\).*?"
            r"Volatile\.Write\(ref\s+_applicationStopping,\s*1\)\s*;.*?"
            r"flight\s*=\s*_flight\s*;.*?if\s*\(flight\s+is\s+not\s+null\).*?"
            r"CompleteFlight\(.*?CreateApplicationStoppingReport\(\),\s*\"unhealthy\".*?"
            r"flight\.Cancellation\.Signal\(\)",
            "ApplicationStopping must permanently fence readiness, publish unhealthy, and cancel the physical aggregate.",
        ),
        (
            r"public\s+void\s+Dispose\(\).*?"
            r"_applicationStoppingRegistration\.Dispose\(\)\s*;.*?_meter\.Dispose\(\)",
            "readiness disposal must release the host lifecycle registration.",
        ),
    )
    for pattern, message in requirements:
        _require(pattern, text, path, root, message)

    if re.search(r'(?:outcome\s*=|TryRecordExecution\()\s*"stopping"', text):
        raise AdmissionGateConstructionError(
            f"{_display(path, root)}: stopping must reuse the reviewed low-cardinality unhealthy outcome."
        )
    return len(requirements) + 1

def _validate_bounded_readiness_waiter_contract(root: Path) -> int:
    path = root / READINESS_COORDINATOR
    text = _read_regular_text(path, root)
    requirements = (
        (
            r"_maximumConcurrentWaiters\s*=\s*options\.MaximumConcurrentWaiters\s*;.*?"
            r"if\s*\(_maximumConcurrentWaiters\s+is\s+<\s*1\s+or\s+>\s*1024\)",
            "readiness waiter capacity must be explicit and defensively bounded at construction.",
        ),
        (
            r"public\s+async\s+Task<HealthReport>\s+CheckAsync\(.*?"
            r"if\s*\(Volatile\.Read\(ref\s+_applicationStopping\)\s*!=\s*0\).*?"
            r"if\s*\(!TryAdmitWaiter\(\)\).*?"
            r"TryRecordRejectedWaiter\(\)\s*;\s*"
            r"return\s+CreateSyntheticReport\(WaiterCapacityDescription,\s*TimeSpan\.Zero\)",
            "readiness callers above capacity must fail closed immediately with the fixed synthetic report.",
        ),
        (
            r"try\s*\{\s*var\s+flight\s*=\s*GetOrStartFlight\(out\s+var\s+deadlineCleanupPending\)\s*;.*?"
            r"if\s*\(deadlineCleanupPending\).*?flight\.Report\.Task\.WaitAsync\(cancellationToken\).*?"
            r"finally\s*\{\s*Interlocked\.Decrement\(ref\s+_activeWaiters\)\s*;\s*\}",
            "every admitted readiness waiter must release capacity through a finally block.",
        ),
        (
            r"private\s+bool\s+TryAdmitWaiter\(\).*?"
            r"Volatile\.Read\(ref\s+_activeWaiters\).*?"
            r"observed\s*>=\s*_maximumConcurrentWaiters.*?"
            r"Interlocked\.CompareExchange\(ref\s+_activeWaiters,\s*observed\s*\+\s*1,\s*observed\)",
            "readiness waiter admission must use a race-safe compare/exchange cap.",
        ),
        (
            r"ActiveWaiterMetricName\s*=\s*\"coding_agent\.readiness\.waiters\.active\".*?"
            r"RejectedWaiterMetricName\s*=\s*\"coding_agent\.readiness\.waiters\.rejected\".*?"
            r"_rejectedWaiters\.Add\(1\)",
            "bounded waiter admission must expose payload-free active and rejected metrics.",
        ),
    )
    for pattern, message in requirements:
        _require(pattern, text, path, root, message)
    return len(requirements)


def _readiness_tokens(source: str) -> str:
    # Keep string literals intact while ignoring whitespace and comments. This is a repository
    # regression guard, not a C# compiler or an untrusted-source security proof.
    tokens = re.findall(r'"(?:\\.|[^"\\])*"|//[^\n]*|/\*.*?\*/|[^\s]', source, flags=re.S)
    return "".join(token for token in tokens if not token.startswith(("//", "/*")))


def _validate_retained_readiness_cancellation_contract(root: Path) -> int:
    path = root / READINESS_COORDINATOR
    source = _read_regular_text(path, root)
    normalized = _readiness_tokens(source)
    requirements = (
        ('first-cancellation-task', '        public void Signal()\n        {\n            Task cancellationTask;\n            lock (_sync)\n            {\n                if (_released || _cancellationTask is not null)\n                    return;\n\n                try\n                {\n                    cancellationTask = _source.CancelAsync();\n                }\n                catch (ObjectDisposedException)\n                {\n                    return;\n                }\n                catch (Exception exception)\n                {\n                    TryLog(() => _logger.LogWarning(\n                        "Readiness aggregate cancellation could not be signalled because {ExceptionType} was thrown.",\n                        exception.GetType().FullName));\n                    return;\n                }\n\n                _cancellationTask = cancellationTask;\n            }\n\n            // Preserve the first CancelAsync task: repeated CancelAsync calls may return a\n            // completed task even while callbacks from the original cancellation still run.\n            ObserveFutureFault(cancellationTask);\n        }\n\n'),
        ('settlement-owned-disposal', '        public async Task ReleaseAfterExecutionSettlementAsync()\n        {\n            Task? cancellationTask;\n            lock (_sync)\n            {\n                if (_released)\n                    return;\n\n                // Linearize against Signal before taking ownership of source disposal.\n                _released = true;\n                cancellationTask = _cancellationTask;\n            }\n\n            try\n            {\n                if (cancellationTask is not null)\n                    await cancellationTask.ConfigureAwait(false);\n            }\n            catch (Exception exception)\n            {\n                // A callback failure is observed, not retried, and cannot replace the published\n                // fail-closed report or skip disposal once the cancellation operation settles.\n                TryLog(() => _logger.LogWarning(\n                    "Readiness cancellation callback failed with {ExceptionType}.",\n                    exception.GetBaseException().GetType().FullName));\n            }\n            finally\n            {\n                _source.Dispose();\n            }\n        }'),
        ('finally-release-order', '        finally\n        {\n            // Start disposal off the response path, including providers that block synchronously\n            // before returning their ValueTask. The same operation is joined once, never retried.\n            var deadlineRelease = flight.Deadline?.ReleaseAsync() ?? Task.CompletedTask;\n            ObserveFutureFault(deadlineRelease);\n            if (physicalExecution is not null)\n                await ObservePhysicalExecutionSettlementAsync(physicalExecution);\n            if (physicalExecutionStarted)\n                MarkPhysicalExecutionSettled();\n\n            try\n            {\n                await cancellation.ReleaseAfterExecutionSettlementAsync();\n            }\n            catch (Exception exception)\n            {\n                TryLog(() => _logger.LogCritical(\n                    "Readiness cancellation resources could not be released because {ExceptionType} was thrown.",\n                    exception.GetType().FullName));\n            }\n\n            try\n            {\n                await deadlineRelease.ConfigureAwait(false);\n                ClearFlight(flight);\n            }\n            catch (Exception exception)\n            {\n                // A failed dispose cannot prove ownership was released. Keep the bounded slot\n                // fail closed until restart rather than retrying disposal or allocating timers.\n                TryLog(() => _logger.LogCritical(\n                    "Readiness deadline resources could not be released because {ExceptionType} was thrown; admission remains closed.",\n                    exception.GetType().FullName));\n            }\n        }\n    }\n'),
        ('fast-release-order', "    private async Task CompleteSettledFlightAsync(\n        ReadinessFlight flight,\n        (HealthReport Report, string Outcome) result,\n        TimeSpan duration)\n    {\n        // Close signalling and join any first cancellation operation before the fast path clears\n        // the slot too. ApplicationStopping may have signalled while the physical result settled.\n        await flight.Cancellation.ReleaseAfterExecutionSettlementAsync();\n        var deadlineRelease = flight.Deadline?.ReleaseAsync() ?? Task.CompletedTask;\n        lock (_flightSync)\n        {\n            // Already-admitted callers may receive this fresh result without waiting for an\n            // untrusted timer's disposal. Later callers must not reuse it as cached Healthy.\n            flight.ClosedForNewWaiters = true;\n            if (deadlineRelease.IsCompletedSuccessfully)\n                ClearFlight(flight);\n            CompleteFlight(flight, result.Report, result.Outcome, duration);\n        }\n        await deadlineRelease.ConfigureAwait(false);\n        ClearFlight(flight);\n    }\n"),
        ('await-fast-release', 'await CompleteSettledFlightAsync(\n                        flight,\n                        Decide(physicalResult, duration),\n                        duration);'),
        ('fixed-metric-name', 'public const string RetainedCancellationMetricName = "coding_agent.readiness.cancellation.retained";'),
        ('observable-gauge', '            _meter.CreateObservableGauge(\n                RetainedCancellationMetricName,\n                ObserveRetainedCancellation,\n                unit: "{cancellation}",\n                description: "Readiness cancellation operations with callbacks not yet settled; at most one per coordinator.");\n'),
        ('pending-observation', 'private Measurement<long> ObserveRetainedCancellation() =>\n        new(Volatile.Read(ref _flight)?.Cancellation.IsPending == true ? 1L : 0L);'),
        ('first-task-state', 'public bool IsPending => Volatile.Read(ref _cancellationTask) is { IsCompleted: false };'),
        ('single-flight-reuse', '            if (_flight is not null)\n            {\n                deadlineCleanupPending = _flight.ClosedForNewWaiters;\n                return _flight;\n            }\n'),
    )
    for name, fragment in requirements:
        if _readiness_tokens(fragment) not in normalized:
            raise AdmissionGateConstructionError(
                f"{_display(path, root)}: retained cancellation contract failed: {name}."
            )
    for marker, expected in (("_source.CancelAsync()", 1), ("ClearFlight(flight);", 3), ("Task.Run(", 2)):
        if normalized.count(_readiness_tokens(marker)) != expected:
            raise AdmissionGateConstructionError(
                f"{_display(path, root)}: unexpected cancellation/admission worker or release count: {marker}."
            )
    return len(requirements) + 3



def _validate_readiness_log_isolation_contract(root: Path) -> int:
    path = root / Path("src/CodingAgent.Api/Health/ReadinessLogDispatcher.cs")
    normalized = _readiness_tokens(_read_regular_text(path, root))
    reviewed = 'internal sealed class ReadinessLogDispatcher\n{\n    private const int Retained = 1;\n    private const int Closed = 2;\n    private readonly Func<Action, bool> _enqueue;\n    private int _state;\n    private long _dropped;\n    private long _faulted;\n\n    public ReadinessLogDispatcher() : this(static callback =>\n        ThreadPool.UnsafeQueueUserWorkItem(static action => action(), callback, preferLocal: false))\n    {\n    }\n\n    internal ReadinessLogDispatcher(Func<Action, bool> enqueue) => _enqueue = enqueue;\n\n    public long Active => (Volatile.Read(ref _state) & Retained) != 0 ? 1L : 0L;\n    public long Dropped => Interlocked.Read(ref _dropped);\n    public long Faulted => Interlocked.Read(ref _faulted);\n\n    public void RegisterMetrics(Meter meter)\n    {\n        meter.CreateObservableGauge(\n            AgentReadinessCoordinator.ActiveLogMetricName,\n            () => Active,\n            unit: "{log}",\n            description: "Readiness diagnostic callbacks queued or running; at most one per coordinator.");\n        meter.CreateObservableCounter(\n            AgentReadinessCoordinator.DroppedLogMetricName,\n            () => Dropped,\n            unit: "{log}",\n            description: "Readiness diagnostic logs dropped because dispatch was retained, closed or rejected.");\n        meter.CreateObservableCounter(\n            AgentReadinessCoordinator.FaultedLogMetricName,\n            () => Faulted,\n            unit: "{log}",\n            description: "Readiness diagnostic callbacks that threw without affecting health decisions.");\n    }\n\n    public void TryLog(Action log)\n    {\n        if (Interlocked.CompareExchange(ref _state, Retained, 0) != 0)\n        {\n            Interlocked.Increment(ref _dropped);\n            return;\n        }\n\n        try\n        {\n            // The production scheduler does not flow request ExecutionContext/AsyncLocal scopes.\n            // Capacity is acquired before creating or queueing a work item, not after dispatch.\n            if (_enqueue(() => Execute(log)))\n                return;\n        }\n        catch\n        {\n            // Queue rejection is best effort too; no inline fallback and no recursive logging.\n        }\n\n        Interlocked.Increment(ref _dropped);\n        Release();\n    }\n\n    public void Close() => Interlocked.Or(ref _state, Closed);\n\n    private void Execute(Action log)\n    {\n        try\n        {\n            if ((Volatile.Read(ref _state) & Closed) != 0)\n            {\n                Interlocked.Increment(ref _dropped);\n                return;\n            }\n\n            log();\n        }\n        catch\n        {\n            Interlocked.Increment(ref _faulted);\n        }\n        finally\n        {\n            // Only physical callback settlement releases the permit. Close must not reclaim it.\n            Release();\n        }\n    }\n\n    private void Release() => Interlocked.And(ref _state, ~Retained);\n}\n'
    if normalized != _readiness_tokens("using System.Diagnostics.Metrics; namespace CodingAgent.Api.Health;" + reviewed):
        raise AdmissionGateConstructionError(f"{_display(path, root)}: bounded readiness log dispatcher changed.")
    path = root / READINESS_COORDINATOR
    normalized = _readiness_tokens(_read_regular_text(path, root))
    requirements = (
        ('shared-metric-registration', '_logDispatcher.RegisterMetrics(_meter);'),
        ('single-coordinator-slot', 'private readonly ReadinessLogDispatcher _logDispatcher = new();'),
        ('shared-cancellation-dispatch', 'new ReadinessCancellationController(_logger, _logDispatcher)'),
        ('nested-controller-binding', '_logDispatcher = logDispatcher;'),
        ('dispose-closes-dispatch', '_logDispatcher.Close();\n        _applicationStoppingRegistration.Dispose();'),
        ('active-name', 'public const string ActiveLogMetricName = "coding_agent.readiness.logs.active";'),
        ('dropped-name', 'public const string DroppedLogMetricName = "coding_agent.readiness.logs.dropped";'),
        ('faulted-name', 'public const string FaultedLogMetricName = "coding_agent.readiness.logs.faulted";'),
    )
    for name, fragment in requirements:
        if _readiness_tokens(fragment) not in normalized:
            raise AdmissionGateConstructionError(f"{_display(path, root)}: readiness log isolation failed: {name}.")
    for fragment, count in (("private void TryLog(Action log) => _logDispatcher.TryLog(log);", 2), ("_logger.Log", 8), ("TryLog(() => _logger.Log", 8), ("new ReadinessLogDispatcher", 0), ("_logDispatcher.RegisterMetrics(_meter);", 1), ("private readonly ReadinessLogDispatcher _logDispatcher = new();", 1)):
        if normalized.count(_readiness_tokens(fragment)) != count:
            raise AdmissionGateConstructionError(f"{_display(path, root)}: unexpected synchronous or duplicate logger dispatch: {fragment}.")
    return len(requirements) + 7

def _validate_no_allow_all(root: Path) -> int:
    source_root = root / SOURCE_ROOT
    if source_root.is_symlink() or not source_root.is_dir():
        raise AdmissionGateConstructionError("src: source root must be a real non-symlink directory.")
    files = sorted(
        (
            path
            for path in source_root.rglob("*.cs")
            if not any(part in {"bin", "obj"} for part in path.relative_to(source_root).parts)
        ),
        key=lambda item: item.as_posix(),
    )
    if not files:
        raise AdmissionGateConstructionError("src: no C# source files were found.")
    forbidden = re.compile(r"AllowAll(?:AgentSubmission|WorkerExecution)AdmissionGate")
    for path in files:
        text = _read_regular_text(path, root)
        if forbidden.search(text):
            raise AdmissionGateConstructionError(
                f"{_display(path, root)}: production allow-all admission gate types or references are forbidden."
            )
    return len(files)


def _validate_readiness_metric_isolation_contract(root: Path) -> int:
    """Pin bounded asynchronous publication, sample accounting and caller isolation."""
    path = root / Path("src/CodingAgent.Api/Health/ReadinessMetricPublisher.cs")
    normalized = _readiness_tokens(_read_regular_text(path, root))
    reviewed = 'using System.Diagnostics.Metrics;\nusing System.Threading.Channels;\n\nnamespace CodingAgent.Api.Health;\n\n// Best-effort diagnostics, not audit/receipt delivery. Capacity includes the running callback.\n// No readiness caller invokes a listener, waits for space, retries, or reclaims a stuck callback.\ninternal sealed class ReadinessMetricPublisher\n{\n    internal const int MaximumCapacity = 64;\n    internal const string PendingMetricName = "coding_agent.readiness.metrics.pending";\n    internal const string ActiveMetricName = "coding_agent.readiness.metrics.active";\n    internal const string PublishedMetricName = "coding_agent.readiness.metrics.published";\n    internal const string DroppedMetricName = "coding_agent.readiness.metrics.dropped";\n    internal const string FaultedMetricName = "coding_agent.readiness.metrics.faulted";\n    private readonly Channel<Observation> _channel;\n    private readonly Action<Observation> _record;\n    private readonly int _capacity;\n    private int _pending;\n    private int _active;\n    private int _closed;\n    private long _published;\n    private long _dropped;\n    private long _faulted;\n\n    internal ReadinessMetricPublisher(Action<Observation> record, int capacity = MaximumCapacity)\n    {\n        ArgumentNullException.ThrowIfNull(record);\n        if (capacity is < 1 or > MaximumCapacity) throw new ArgumentOutOfRangeException(nameof(capacity));\n        _record = record;\n        _capacity = capacity;\n        _channel = Channel.CreateBounded<Observation>(new BoundedChannelOptions(capacity)\n        {\n            SingleReader = true,\n            SingleWriter = false,\n            FullMode = BoundedChannelFullMode.Wait,\n            AllowSynchronousContinuations = false\n        });\n        // No request identity, AsyncLocal or ExecutionContext is retained by the sole worker.\n        if (ExecutionContext.IsFlowSuppressed()) Completion = Task.Run(ConsumeAsync);\n        else\n        {\n            using var suppressed = ExecutionContext.SuppressFlow();\n            Completion = Task.Run(ConsumeAsync);\n        }\n    }\n\n    internal int Pending => Volatile.Read(ref _pending);\n    internal int Active => Volatile.Read(ref _active);\n    internal long Published => Volatile.Read(ref _published);\n    internal long Dropped => Volatile.Read(ref _dropped);\n    internal long Faulted => Volatile.Read(ref _faulted);\n    internal Task Completion { get; }\n\n    internal void RegisterMetrics(Meter meter)\n    {\n        meter.CreateObservableGauge(PendingMetricName, () => (long)Pending, unit: "{sample}",\n            description: "Readiness metric samples retained including the running callback; at most 64.");\n        meter.CreateObservableGauge(ActiveMetricName, () => (long)Active, unit: "{sample}",\n            description: "Readiness metric callbacks currently running; at most one per coordinator.");\n        meter.CreateObservableCounter(PublishedMetricName, () => Published, unit: "{sample}",\n            description: "Readiness metric callbacks completed without throwing; not remote delivery proof.");\n        meter.CreateObservableCounter(DroppedMetricName, () => Dropped, unit: "{sample}",\n            description: "Readiness metric samples dropped for capacity, closure, invalid input or rejected enqueue.");\n        meter.CreateObservableCounter(FaultedMetricName, () => Faulted, unit: "{sample}",\n            description: "Readiness metric callbacks that threw; partial listener delivery is never retried.");\n    }\n\n    internal void Close()\n    {\n        Interlocked.Exchange(ref _closed, 1);\n        _channel.Writer.TryComplete();\n    }\n\n    internal bool TryPublish(Observation observation)\n    {\n        if (!IsValid(observation) || Volatile.Read(ref _closed) != 0)\n        {\n            Increment(ref _dropped);\n            return false;\n        }\n        while (true)\n        {\n            var retained = Volatile.Read(ref _pending);\n            if (retained >= _capacity)\n            {\n                Increment(ref _dropped);\n                return false;\n            }\n            if (Interlocked.CompareExchange(ref _pending, retained + 1, retained) == retained) break;\n        }\n        var admitted = false;\n        try\n        {\n            admitted = _channel.Writer.TryWrite(observation);\n            return admitted;\n        }\n        catch { return false; }\n        finally\n        {\n            if (!admitted)\n            {\n                Increment(ref _dropped);\n                Interlocked.Decrement(ref _pending);\n            }\n        }\n    }\n\n    private async Task ConsumeAsync()\n    {\n        await foreach (var observation in _channel.Reader.ReadAllAsync().ConfigureAwait(false))\n        {\n            try\n            {\n                if (Volatile.Read(ref _closed) != 0)\n                {\n                    Increment(ref _dropped);\n                    continue;\n                }\n                Volatile.Write(ref _active, 1);\n                _record(observation);\n                Increment(ref _published);\n            }\n            catch { Increment(ref _faulted); }\n            finally\n            {\n                Volatile.Write(ref _active, 0);\n                Interlocked.Decrement(ref _pending);\n            }\n        }\n    }\n\n    private static bool IsValid(Observation value) => value.Kind switch\n    {\n        Kind.Execution => value.Outcome is "healthy" or "degraded" or "unhealthy" or "deadline" or "failure" && value.Duration == 0,\n        Kind.Duration => value.Outcome is null && double.IsFinite(value.Duration) && value.Duration >= 0,\n        Kind.RejectedWaiter => value.Outcome is null && value.Duration == 0,\n        _ => false\n    };\n\n    private static void Increment(ref long total)\n    {\n        while (true)\n        {\n            var current = Volatile.Read(ref total);\n            if (current == long.MaxValue) return;\n            if (Interlocked.CompareExchange(ref total, current + 1, current) == current) return;\n        }\n    }\n\n    internal enum Kind { Execution, Duration, RejectedWaiter }\n    internal readonly record struct Observation(Kind Kind, string? Outcome = null, double Duration = 0);\n}\n'
    if normalized != _readiness_tokens(reviewed):
        raise AdmissionGateConstructionError(f"{_display(path, root)}: bounded readiness metric publisher changed.")
    path = root / READINESS_COORDINATOR
    normalized = _readiness_tokens(_read_regular_text(path, root))
    requirements = (('shared-publisher', 'private readonly ReadinessMetricPublisher _metricPublisher;'), ('creation-and-registration', '_metricPublisher = new ReadinessMetricPublisher(RecordMetric);\n            _metricPublisher.RegisterMetrics(_meter);'), ('asynchronous-execution-duration-and-record-switch', '    private void TryRecordExecution(string outcome) =>\n        _metricPublisher.TryPublish(new(ReadinessMetricPublisher.Kind.Execution, outcome));\n\n    private void TryRecordDuration(TimeSpan duration) =>\n        _metricPublisher.TryPublish(new(ReadinessMetricPublisher.Kind.Duration, Duration: Math.Max(0, duration.TotalMilliseconds)));\n\n    private void RecordMetric(ReadinessMetricPublisher.Observation observation)\n    {\n        switch (observation.Kind)\n        {\n            case ReadinessMetricPublisher.Kind.Execution:\n                _executions.Add(1, new KeyValuePair<string, object?>("outcome", observation.Outcome));\n                break;\n            case ReadinessMetricPublisher.Kind.Duration:\n                _duration.Record(observation.Duration);\n                break;\n            case ReadinessMetricPublisher.Kind.RejectedWaiter:\n                _rejectedWaiters.Add(1);\n                break;\n            default:\n                throw new InvalidOperationException("Unreviewed readiness metric kind.");\n        }\n    }\n\n'), ('rejection-enqueue', 'private void TryRecordRejectedWaiter() =>\n        _metricPublisher.TryPublish(new(ReadinessMetricPublisher.Kind.RejectedWaiter));'), ('dispose-order', '_metricPublisher.Close();\n        _logDispatcher.Close();\n        _applicationStoppingRegistration.Dispose();\n        _meter.Dispose();'), ('_executions = _meter.CreateCounter<long>(', '_executions = _meter.CreateCounter<long>(\n                ExecutionMetricName,\n                unit: "{execution}",\n                description: "Physical readiness aggregate executions by low-cardinality outcome.");'), ('_duration = _meter.CreateHistogram<double>(', '_duration = _meter.CreateHistogram<double>(\n                DurationMetricName,\n                unit: "ms",\n                description: "Readiness coordinator execution duration through result publication.");'), ('_rejectedWaiters = _meter.CreateCounter<long>(', '_rejectedWaiters = _meter.CreateCounter<long>(\n                RejectedWaiterMetricName,\n                unit: "{request}",\n                description: "Readiness requests rejected before waiting because per-process waiter capacity was exhausted.");'))
    for name, fragment in requirements:
        if _readiness_tokens(fragment) not in normalized:
            raise AdmissionGateConstructionError(f"{_display(path, root)}: readiness metric isolation failed: {name}.")
    for fragment, count in (('new ReadinessMetricPublisher(', 1), ('_metricPublisher.RegisterMetrics(', 1), ('_metricPublisher.TryPublish(', 3), ('_executions.Add(', 1), ('_duration.Record(', 1), ('_rejectedWaiters.Add(', 1), ('RecordMetric', 2), ('_metricPublisher?.Close();\n            _meter.Dispose();\n            throw;', 2), ('_metricPublisher.Close();', 1), ('_metricPublisher.Completion', 0), ('_metricPublisher =', 1)):
        if normalized.count(_readiness_tokens(fragment)) != count:
            raise AdmissionGateConstructionError(f"{_display(path, root)}: readiness metric bypass or duplicate: {fragment}.")
    return 20


def validate(root: Path) -> AdmissionGateConstructionResult:
    root = root.resolve()
    if root.is_symlink() or not root.is_dir():
        raise AdmissionGateConstructionError("repository root must be a real non-symlink directory.")
    controller_contracts = _validate_controller(root / CONTROLLER, root, r"\)")
    controller_contracts += _validate_controller(root / JOBS_CONTROLLER, root, r",")
    manager_contracts, role_binding_contracts = _validate_manager(root)
    return AdmissionGateConstructionResult(
        source_files=_validate_no_allow_all(root),
        controller_contracts=controller_contracts,
        manager_contracts=manager_contracts,
        composition_contracts=_validate_program(root),
        role_binding_contracts=role_binding_contracts,
        disabled_worker_contracts=_validate_disabled_worker_gate(root),
        worker_decision_contracts=_validate_worker_decision_contract(root),
        retained_cancellation_contracts=_validate_retained_readiness_cancellation_contract(root),
        readiness_log_contracts=_validate_readiness_log_isolation_contract(root),
        readiness_metric_contracts=_validate_readiness_metric_isolation_contract(root),
        readiness_contracts=(
            _validate_worker_readiness_contract(root)
            + _validate_shutdown_readiness_contract(root)
            + _validate_bounded_readiness_waiter_contract(root)
        ),
    )


def _parse_args(argv: list[str] | None) -> argparse.Namespace:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("repository_root", nargs="?", default=".")
    return parser.parse_args(argv)


def main(argv: list[str] | None = None) -> int:
    args = _parse_args(argv)
    try:
        result = validate(Path(args.repository_root))
    except AdmissionGateConstructionError as error:
        print(f"admission-gate-construction=failed error={error}")
        return 1
    print(
        "admission-gate-construction=passed "
        f"sourceFiles={result.source_files} "
        f"controllerContracts={result.controller_contracts} "
        f"managerContracts={result.manager_contracts} "
        f"compositionContracts={result.composition_contracts} "
        f"roleBindingContracts={result.role_binding_contracts} "
        f"disabledWorkerContracts={result.disabled_worker_contracts} "
        f"workerDecisionContracts={result.worker_decision_contracts} "
        f"readinessContracts={result.readiness_contracts} "
        f"retainedCancellationContracts={result.retained_cancellation_contracts} "
        f"readinessLogContracts={result.readiness_log_contracts} "
        f"readinessMetricContracts={result.readiness_metric_contracts}"
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
