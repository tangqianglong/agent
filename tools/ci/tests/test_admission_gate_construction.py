from __future__ import annotations

import shutil
import tempfile
import unittest
from pathlib import Path

from tools.ci import validate_admission_gate_construction as contract


REPOSITORY_ROOT = Path(__file__).resolve().parents[3]
REQUIRED_FILES = (
    Path("src/CodingAgent.Api/Controllers/AgentController.cs"),
    Path("src/CodingAgent.Api/Controllers/AgentJobsController.cs"),
    Path("src/CodingAgent.Api/Jobs/AgentJobManager.cs"),
    Path("src/CodingAgent.Api/Jobs/WorkerExecutionAdmissionGate.cs"),
    Path("src/CodingAgent.Api/Program.cs"),
    Path("src/CodingAgent.Api/Health/WorkerExecutionAdmissionHealthCheck.cs"),
    Path("src/CodingAgent.Api/Health/AgentReadinessCoordinator.cs"),
    Path("src/CodingAgent.Api/Health/ReadinessLogDispatcher.cs"),
    Path("src/CodingAgent.Api/Health/ReadinessMetricPublisher.cs"),
)


class AdmissionGateConstructionTests(unittest.TestCase):
    def create_repository(self, raw_directory: str) -> Path:
        root = Path(raw_directory)
        for relative in REQUIRED_FILES:
            target = root / relative
            target.parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(REPOSITORY_ROOT / relative, target)
        return root

    def mutate(self, root: Path, relative: Path, old: str, new: str) -> None:
        path = root / relative
        text = path.read_text(encoding="utf-8")
        self.assertIn(old, text)
        path.write_text(text.replace(old, new, 1), encoding="utf-8", newline="\n")

    def assert_rejected(self, root: Path) -> None:
        with self.assertRaises(contract.AdmissionGateConstructionError):
            contract.validate(root)

    def test_repository_contract_passes(self) -> None:
        result = contract.validate(REPOSITORY_ROOT)
        self.assertGreater(result.source_files, 0)
        self.assertEqual(4, result.controller_contracts)
        self.assertEqual(4, result.manager_contracts)
        self.assertEqual(5, result.composition_contracts)
        self.assertEqual(4, result.role_binding_contracts)
        self.assertEqual(3, result.disabled_worker_contracts)
        self.assertEqual(17, result.worker_decision_contracts)
        self.assertEqual(24, result.readiness_contracts)

    def test_optional_controller_gate_is_rejected(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            root = self.create_repository(raw)
            self.mutate(
                root,
                REQUIRED_FILES[0],
                "IAgentSubmissionAdmissionGate submissionAdmissionGate)",
                "IAgentSubmissionAdmissionGate? submissionAdmissionGate = null)",
            )
            self.assert_rejected(root)

    def test_optional_manager_worker_gate_is_rejected(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            root = self.create_repository(raw)
            self.mutate(
                root,
                REQUIRED_FILES[2],
                "IWorkerExecutionAdmissionGate workerExecutionAdmissionGate,",
                "IWorkerExecutionAdmissionGate? workerExecutionAdmissionGate = null,",
            )
            self.assert_rejected(root)

    def test_manager_submission_fallback_is_rejected(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            root = self.create_repository(raw)
            self.mutate(
                root,
                REQUIRED_FILES[2],
                "?? throw new ArgumentNullException(nameof(submissionAdmissionGate));",
                "?? TestOnlyOpenSubmissionGate.Instance;",
            )
            self.assert_rejected(root)

    def test_manager_worker_fallback_is_rejected(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            root = self.create_repository(raw)
            self.mutate(
                root,
                REQUIRED_FILES[2],
                "?? throw new ArgumentNullException(nameof(workerExecutionAdmissionGate));",
                "?? DisabledWorkerExecutionAdmissionGate.Instance;",
            )
            self.assert_rejected(root)

    def test_worker_enabled_disabled_gate_rejection_is_required(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            root = self.create_repository(raw)
            self.mutate(
                root,
                REQUIRED_FILES[2],
                "if (_workerEnabled && workerExecutionDisabled)",
                "if (false && workerExecutionDisabled)",
            )
            self.assert_rejected(root)

    def test_api_non_disabled_gate_rejection_is_required(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            root = self.create_repository(raw)
            self.mutate(
                root,
                REQUIRED_FILES[2],
                "if (!_workerEnabled && !workerExecutionDisabled)",
                "if (!_workerEnabled && workerExecutionDisabled)",
            )
            self.assert_rejected(root)

    def test_program_worker_gate_registration_is_required(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            root = self.create_repository(raw)
            self.mutate(
                root,
                REQUIRED_FILES[4],
                "builder.Services.AddSingleton<IWorkerExecutionAdmissionGate>(sp =>",
                "builder.Services.AddSingleton<object>(sp =>",
            )
            self.assert_rejected(root)

    def test_program_api_branch_must_return_disabled_singleton(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            root = self.create_repository(raw)
            self.mutate(
                root,
                REQUIRED_FILES[4],
                "return DisabledWorkerExecutionAdmissionGate.Instance;",
                "return TestOnlyOpenWorkerExecutionAdmissionGate.Instance;",
            )
            self.assert_rejected(root)

    def test_program_worker_branch_must_return_bounded_composite(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            root = self.create_repository(raw)
            self.mutate(
                root,
                REQUIRED_FILES[4],
                "return new BoundedWorkerExecutionAdmissionGate(",
                "return new CompositeWorkerExecutionAdmissionGate_DISABLED(",
            )
            self.assert_rejected(root)

    def test_program_worker_deadline_configuration_is_required(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            root = self.create_repository(raw)
            self.mutate(
                root,
                REQUIRED_FILES[4],
                "WorkerAdmissionCheckTimeoutSeconds),",
                "WorkerAdmissionCheckTimeoutSeconds_DISABLED),",
            )
            self.assert_rejected(root)

    def test_program_docker_admission_is_required(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            root = self.create_repository(raw)
            self.mutate(
                root,
                REQUIRED_FILES[4],
                "gates.Add(sp.GetRequiredService<DockerWorkerExecutionAdmissionGate>());",
                "_ = sp.GetService<DockerWorkerExecutionAdmissionGate>();",
            )
            self.assert_rejected(root)

    def test_disabled_worker_gate_acceptance_is_rejected(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            root = self.create_repository(raw)
            self.mutate(
                root,
                REQUIRED_FILES[3],
                "WorkerExecutionAdmissionDecision.Denied(ReasonCode, RetryAfter)",
                "WorkerExecutionAdmissionDecision.Accepted(ReasonCode)",
            )
            self.assert_rejected(root)

    def test_invalid_decision_reason_code_is_fixed(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            root = self.create_repository(raw)
            self.mutate(
                root,
                REQUIRED_FILES[3],
                'InvalidDecisionReasonCode = "runtime-gate-invalid-decision"',
                'InvalidDecisionReasonCode = "dynamic-invalid-decision"',
            )
            self.assert_rejected(root)

    def test_invalid_decision_retry_is_bounded(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            root = self.create_repository(raw)
            self.mutate(
                root,
                REQUIRED_FILES[3],
                "InvalidDecisionRetryAfter = TimeSpan.FromSeconds(5)",
                "InvalidDecisionRetryAfter = TimeSpan.FromMinutes(5)",
            )
            self.assert_rejected(root)

    def test_maximum_decision_retry_is_bounded(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            root = self.create_repository(raw)
            self.mutate(
                root,
                REQUIRED_FILES[3],
                "MaximumRetryAfter = TimeSpan.FromMinutes(5)",
                "MaximumRetryAfter = TimeSpan.FromHours(5)",
            )
            self.assert_rejected(root)

    def test_decision_reason_length_is_bounded(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            root = self.create_repository(raw)
            self.mutate(
                root,
                REQUIRED_FILES[3],
                "MaximumReasonCodeLength = 96",
                "MaximumReasonCodeLength = 4096",
            )
            self.assert_rejected(root)

    def test_null_decision_rejection_is_required(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            root = self.create_repository(raw)
            self.mutate(root, REQUIRED_FILES[3], "decision is null ||", "false ||")
            self.assert_rejected(root)

    def test_accepted_delay_rejection_is_required(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            root = self.create_repository(raw)
            self.mutate(
                root,
                REQUIRED_FILES[3],
                "decision.CanAcceptWork && decision.RetryAfter != TimeSpan.Zero",
                "decision.CanAcceptWork && decision.RetryAfter < TimeSpan.Zero",
            )
            self.assert_rejected(root)

    def test_denied_delay_upper_bound_is_required(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            root = self.create_repository(raw)
            self.mutate(
                root,
                REQUIRED_FILES[3],
                "decision.RetryAfter > MaximumRetryAfter",
                "decision.RetryAfter > TimeSpan.MaxValue",
            )
            self.assert_rejected(root)

    def test_composite_must_validate_each_inner_decision(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            root = self.create_repository(raw)
            self.mutate(
                root,
                REQUIRED_FILES[3],
                "var decision = WorkerExecutionAdmissionDecision.FailClosedIfInvalid(",
                "var decision = WorkerExecutionAdmissionDecision.FailClosedIfInvalid_DISABLED(",
            )
            self.assert_rejected(root)

    def test_composite_duplicate_gate_rejection_is_required(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            root = self.create_repository(raw)
            self.mutate(
                root,
                REQUIRED_FILES[3],
                "gates.Distinct(ReferenceEqualityComparer.Instance).Count() != gates.Length",
                "false",
            )
            self.assert_rejected(root)

    def test_manager_must_validate_final_worker_decision(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            root = self.create_repository(raw)
            self.mutate(
                root,
                REQUIRED_FILES[2],
                "decision = WorkerExecutionAdmissionDecision.FailClosedIfInvalid(",
                "decision = WorkerExecutionAdmissionDecision.FailClosedIfInvalid_DISABLED(",
            )
            self.assert_rejected(root)

    def test_invalid_decision_metric_reason_is_required(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            root = self.create_repository(raw)
            self.mutate(
                root,
                REQUIRED_FILES[2],
                '"runtime-gate-invalid-decision" => reasonCode,',
                '"runtime-gate-invalid-decision" => "runtime-gate-denied",',
            )
            self.assert_rejected(root)

    def test_timeout_reason_code_is_fixed(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            root = self.create_repository(raw)
            self.mutate(
                root,
                REQUIRED_FILES[3],
                'TimeoutReasonCode = "runtime-gate-timeout"',
                'TimeoutReasonCode = "dynamic-timeout"',
            )
            self.assert_rejected(root)

    def test_timeout_retry_is_bounded(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            root = self.create_repository(raw)
            self.mutate(
                root,
                REQUIRED_FILES[3],
                "TimeoutRetryAfter = TimeSpan.FromSeconds(5)",
                "TimeoutRetryAfter = TimeSpan.FromMinutes(5)",
            )
            self.assert_rejected(root)

    def test_timeout_wait_is_required(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            root = self.create_repository(raw)
            self.mutate(
                root,
                REQUIRED_FILES[3],
                ".WaitAsync(_timeout, _timeProvider, CancellationToken.None)",
                ".WaitAsync(CancellationToken.None)",
            )
            self.assert_rejected(root)

    def test_timeout_cancellation_is_required(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            root = self.create_repository(raw)
            self.mutate(
                root,
                REQUIRED_FILES[3],
                "TryCancel(check.Cancellation);",
                "_ = check.Cancellation;",
            )
            self.assert_rejected(root)

    def test_late_completion_observation_is_required(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            root = self.create_repository(raw)
            self.mutate(
                root,
                REQUIRED_FILES[3],
                "await ObserveLateCompletionAsync(innerTask, check.Cancellation.Token)",
                "await Task.CompletedTask",
            )
            self.assert_rejected(root)

    def test_timeout_single_flight_state_is_required(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            root = self.create_repository(raw)
            self.mutate(
                root,
                REQUIRED_FILES[3],
                "private InFlightCheck? _inFlightCheck;",
                "private InFlightCheck? _disabledInFlightCheck;",
            )
            self.assert_rejected(root)

    def test_timeout_metric_reason_is_required(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            root = self.create_repository(raw)
            self.mutate(
                root,
                REQUIRED_FILES[2],
                '"runtime-gate-timeout" => reasonCode,',
                '"runtime-gate-timeout" => "runtime-gate-denied",',
            )
            self.assert_rejected(root)

    def test_allow_all_production_type_is_rejected(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            root = self.create_repository(raw)
            path = root / REQUIRED_FILES[3]
            with path.open("a", encoding="utf-8", newline="\n") as stream:
                stream.write("\ninternal sealed class AllowAllWorkerExecutionAdmissionGate { }\n")
            self.assert_rejected(root)

    def test_worker_readiness_registration_name_is_fixed(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            root = self.create_repository(raw)
            self.mutate(
                root,
                REQUIRED_FILES[4],
                '"worker-execution-admission"',
                '"worker-admission-bypassed"',
            )
            self.assert_rejected(root)

    def test_worker_readiness_must_depend_on_final_authority(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            root = self.create_repository(raw)
            self.mutate(
                root,
                REQUIRED_FILES[5],
                "IWorkerExecutionAdmissionGate gate",
                "BoundedWorkerExecutionAdmissionGate gate",
            )
            self.assert_rejected(root)

    def test_worker_readiness_must_validate_final_decision(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            root = self.create_repository(raw)
            self.mutate(
                root,
                REQUIRED_FILES[5],
                "decision = WorkerExecutionAdmissionDecision.FailClosedIfInvalid(",
                "decision = Identity_DISABLED(",
            )
            self.assert_rejected(root)

    def test_worker_readiness_generic_denial_must_be_unhealthy(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            root = self.create_repository(raw)
            self.mutate(
                root,
                REQUIRED_FILES[5],
                "_ => HealthCheckResult.Unhealthy(DeniedDescription)",
                "_ => HealthCheckResult.Healthy(DeniedDescription)",
            )
            self.assert_rejected(root)

    def test_worker_readiness_caller_cancellation_must_propagate(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            root = self.create_repository(raw)
            self.mutate(
                root,
                REQUIRED_FILES[5],
                "catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)",
                "catch (OperationCanceledException) when (false)",
            )
            self.assert_rejected(root)

    def test_readiness_coordinator_must_bound_waiter_admission(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            root = self.create_repository(raw)
            self.mutate(
                root,
                REQUIRED_FILES[6],
                "if (!TryAdmitWaiter())",
                "if (false)",
            )
            self.assert_rejected(root)

    def test_readiness_coordinator_must_release_waiter_capacity(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            root = self.create_repository(raw)
            self.mutate(
                root,
                REQUIRED_FILES[6],
                "Interlocked.Decrement(ref _activeWaiters);",
                "_ = _activeWaiters;",
            )
            self.assert_rejected(root)

    def test_readiness_coordinator_waiter_cap_must_be_race_safe(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            root = self.create_repository(raw)
            self.mutate(
                root,
                REQUIRED_FILES[6],
                "Interlocked.CompareExchange(ref _activeWaiters, observed + 1, observed)",
                "Interlocked.Exchange(ref _activeWaiters, observed + 1)",
            )
            self.assert_rejected(root)

    def test_readiness_coordinator_must_record_waiter_rejections(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            root = self.create_repository(raw)
            self.mutate(
                root,
                REQUIRED_FILES[6],
                "_rejectedWaiters.Add(1);",
                "_ = _rejectedWaiters;",
            )
            self.assert_rejected(root)

    def test_readiness_coordinator_must_bind_application_stopping(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            root = self.create_repository(raw)
            self.mutate(
                root,
                REQUIRED_FILES[6],
                "IHostApplicationLifetime applicationLifetime",
                "IHostApplicationLifetime? applicationLifetime = null",
            )
            self.assert_rejected(root)

    def test_readiness_coordinator_must_register_stopping_callback(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            root = self.create_repository(raw)
            self.mutate(
                root,
                REQUIRED_FILES[6],
                "static state => ((AgentReadinessCoordinator)state!).OnApplicationStopping(),",
                "static _ => { },",
            )
            self.assert_rejected(root)

    def test_readiness_coordinator_must_close_new_flights_when_stopping(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            root = self.create_repository(raw)
            self.mutate(
                root,
                REQUIRED_FILES[6],
                "if (_applicationStopping != 0)\n                return null;",
                "if (false)\n                return null;",
            )
            self.assert_rejected(root)

    def test_readiness_coordinator_must_fence_post_await_response(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            root = self.create_repository(raw)
            self.mutate(
                root,
                REQUIRED_FILES[6],
                "return Volatile.Read(ref _applicationStopping) != 0\n                ? CreateApplicationStoppingReport()\n                : report;",
                "return report;",
            )
            self.assert_rejected(root)

    def test_readiness_coordinator_must_fence_before_physical_start(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            root = self.create_repository(raw)
            self.mutate(
                root,
                REQUIRED_FILES[6],
                "if (Volatile.Read(ref _applicationStopping) != 0)\n            {\n                CompleteFlight(",
                "if (false)\n            {\n                CompleteFlight(",
            )
            self.assert_rejected(root)

    def test_readiness_coordinator_must_override_late_results_under_lock(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            root = self.create_repository(raw)
            self.mutate(
                root,
                REQUIRED_FILES[6],
                "if (_applicationStopping != 0)\n            {\n                report = CreateApplicationStoppingReport();",
                "if (false)\n            {\n                report = CreateApplicationStoppingReport();",
            )
            self.assert_rejected(root)

    def test_readiness_coordinator_stopping_must_cancel_physical_aggregate(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            root = self.create_repository(raw)
            self.mutate(
                root,
                REQUIRED_FILES[6],
                "flight.Cancellation.Signal();",
                "_ = flight.Cancellation;",
            )
            self.assert_rejected(root)

    def test_readiness_coordinator_must_dispose_lifecycle_registration(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            root = self.create_repository(raw)
            self.mutate(
                root,
                REQUIRED_FILES[6],
                "_applicationStoppingRegistration.Dispose();",
                "_ = _applicationStoppingRegistration;",
            )
            self.assert_rejected(root)

    def test_readiness_coordinator_stopping_outcome_is_fixed_unhealthy(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            root = self.create_repository(raw)
            self.mutate(
                root,
                REQUIRED_FILES[6],
                'outcome = "unhealthy";',
                'outcome = "stopping";',
            )
            self.assert_rejected(root)
if __name__ == "__main__":
    unittest.main()
