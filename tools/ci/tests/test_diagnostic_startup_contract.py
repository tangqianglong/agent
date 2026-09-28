from __future__ import annotations

import shutil
import stat
import sys
import tempfile
import unittest
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import patch

ROOT = Path(__file__).resolve().parents[3]
sys.path.insert(0, str(ROOT / "tools/ci"))
import validate_diagnostic_startup_policy as contract

RUNTIME = "src/CodingAgent.Api/Observability/AgentDiagnosticsStartupService.cs"
REGISTRATION = "src/CodingAgent.Api/Configuration/AgentObservabilityServiceCollectionExtensions.cs"
DIAGNOSTICS = "src/CodingAgent.Application/Observability/AgentDiagnostics.cs"
PROBE = "tests/CodingAgent.IntegrationTests/DiagnosticsStartupProbe.cs"
TESTS = "tests/CodingAgent.IntegrationTests/DiagnosticsStartupProcessTests.cs"
STATE_TESTS = "tests/CodingAgent.IntegrationTests/DiagnosticsStartupServiceTests.cs"
ENTRY = "tests/CodingAgent.IntegrationTests/ColdTelemetryProbe.cs"


class DiagnosticStartupContractTests(unittest.TestCase):
    def fixture(self, root):
        for relative in (*contract.REVIEWED, *contract.DOCS):
            path = root / relative
            path.parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(ROOT / relative, path)
        contract.validate(root)

    def test_sql_process_dispatch_remains_reviewed(self):
        mutations = (
            ("args.Length > 0 && args[0] == SqlServerDurableOperationProcessProbe.Switch",
             "args.Length > 0 || args[0] == SqlServerDurableOperationProcessProbe.Switch"),
            ("return await SqlServerDurableOperationProcessProbe.RunAsync(args);", "return 0;"),
        )
        for before, after in mutations:
            with self.subTest(before=before):
                self.mutate(ENTRY, before, after)

    def test_repository_policy(self):
        contract.validate(ROOT)

    def test_comment_only_edit_is_allowed(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            self.fixture(root)
            path = root / RUNTIME
            path.write_text("// harmless explanation\n" + path.read_text(encoding="utf-8-sig"), encoding="utf-8")
            contract.validate(root)

    def test_missing_source_is_rejected(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            self.fixture(root)
            (root / RUNTIME).rename(root / "missing.cs")
            with self.assertRaisesRegex(ValueError, "diagnostic startup"):
                contract.validate(root)

    def test_directory_source_is_rejected(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            self.fixture(root)
            (root / RUNTIME).rename(root / "missing.cs")
            (root / RUNTIME).mkdir()
            with self.assertRaisesRegex(ValueError, "diagnostic startup"):
                contract.validate(root)

    def test_invalid_utf8_is_rejected(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            self.fixture(root)
            (root / RUNTIME).write_bytes(b"\xff")
            with self.assertRaisesRegex(ValueError, "diagnostic startup"):
                contract.validate(root)

    def test_root_reparse_is_rejected(self):
        self.assert_metadata_rejected(True, 0x400, stat.S_IFDIR)

    def test_file_reparse_is_rejected(self):
        self.assert_metadata_rejected(False, 0x400, stat.S_IFREG)

    def test_file_symlink_mode_is_rejected(self):
        self.assert_metadata_rejected(False, 0, stat.S_IFLNK)

    def assert_metadata_rejected(self, root_link, attributes, mode):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            self.fixture(root)
            original = Path.lstat
            target = root if root_link else root / RUNTIME
            def metadata(path):
                if path == target:
                    return SimpleNamespace(st_mode=mode, st_file_attributes=attributes)
                return original(path)
            with patch.object(Path, "lstat", metadata):
                with self.assertRaisesRegex(ValueError, "diagnostic startup"):
                    contract.validate(root)

    def mutate(self, relative, old, new):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            self.fixture(root)
            path = root / relative
            source = path.read_text(encoding="utf-8-sig")
            self.assertIn(old, source)
            path.write_text(source.replace(old, new, 1), encoding="utf-8")
            with self.assertRaisesRegex(ValueError, "diagnostic startup"):
                contract.validate(root)


MUTATIONS = [
    ("cctor_force", RUNTIME, "RuntimeHelpers.RunClassConstructor(typeof(AgentDiagnostics).TypeHandle);", "// removed"),
    ("final_receipt_check", RUNTIME, "if (!AgentDiagnostics.InstrumentsInitialized)", "if (false)"),
    ("receipt_value", DIAGNOSTICS, "public static readonly bool InstrumentsInitialized = true;", "public static readonly bool InstrumentsInitialized = false;"),
    ("context_isolation", RUNTIME, "_worker.UnsafeStart();", "_worker.Start();"),
    ("worker_background", RUNTIME, "IsBackground = true", "IsBackground = false"),
    ("physical_retention", RUNTIME, "Volatile.Write(ref _retained, 1);", "Volatile.Write(ref _retained, 0);"),
    ("single_initialization", RUNTIME, "Interlocked.CompareExchange(ref _started, 1, 0) == 0", "true"),
    ("fault_becomes_success", RUNTIME, "_completion.TrySetResult(succeeded);", "_completion.TrySetResult(true);"),
    ("callback_fault_retention", RUNTIME, "catch (Exception)", "catch (Exception error)"),
    ("memoized_startup", RUNTIME, "return _startup ??= InitializeAsync(cancellationToken);", "return InitializeAsync(cancellationToken);"),
    ("precancel", RUNTIME, "cancellationToken.ThrowIfCancellationRequested();", "// removed"),
    ("bounded_wait", RUNTIME, ".WaitAsync(StartupDeadline, _timeProvider, cancellationToken)", ""),
    ("deadline_widening", RUNTIME, "TimeSpan.FromSeconds(5)", "TimeSpan.FromSeconds(60)"),
    ("real_lifecycle", RUNTIME, ": IHostedLifecycleService", ": IHostedService"),
    ("direct_start_bypass", RUNTIME, "public Task StartAsync(CancellationToken cancellationToken) => StartingAsync(cancellationToken);", "public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;"),
    ("registration_removed", REGISTRATION, "services.AddSingleton<AgentDiagnosticsStartupService>();", "// removed"),
    ("registration_resolution", REGISTRATION, "provider.GetRequiredService<AgentDiagnosticsStartupService>()", "new AgentProcessMetrics()"),
    ("cold_arming", PROBE, 'Require(published == 0, "prewarmed-instruments");', 'Require(true, "prewarmed-instruments");'),
    ("last_instrument_fault", PROBE, "AgentDiagnostics.SqlProjectLockTerminalAbortCompletionMetricName", "AgentDiagnostics.OpenTelemetryPipelineHeartbeatMetricName"),
    ("real_host", PROBE, "WebApplication.CreateBuilder", "FakeHost.CreateBuilder"),
    ("loopback_binding", PROBE, '"http://127.0.0.1:0"', '"http://0.0.0.0:0"'),
    ("blocked_workload", PROBE, "workload.Starts == 0", "workload.Starts >= 0"),
    ("original_failure", PROBE, "await RequireFailureAsync(original, mode);", "// removed"),
    ("actual_join", PROBE, "operation.TryJoinWorker(Deadline)", "true"),
    ("host_disposal", PROBE, "await app.DisposeAsync().AsTask().WaitAsync(Deadline);", "// removed"),
    ("shell", TESTS, "UseShellExecute = false", "UseShellExecute = true"),
    ("owned_process_kill", TESTS, "process.Kill(entireProcessTree: true);", "// removed"),
    ("child_pid_binding", TESTS, 'Assert.Equal(processId, record.GetProperty("pid").GetInt32());', "// removed"),
    ("capture_protocol", TESTS, 'output.WriteLine($"Diagnostics startup child {processId}: {line}");', "// removed"),
    ("skip_runtime_test", TESTS, "[Fact]", '[Fact(Skip = "unsafe")]'),
    ("original_cold_dispatch", ENTRY, "return await DiagnosticsStartupProbe.Main(args);", "return 0;"),
    ("shared_operation_test", STATE_TESTS, "Assert.Equal(1, operation.Attempts);", "Assert.Equal(0, operation.Attempts);"),
    ("operational_boundary", contract.DOCS[0], "This is not callback preemption", "This is callback preemption"),
]


def mutation_test(relative, old, new):
    def test(self):
        self.mutate(relative, old, new)
    return test


for name, relative, old, new in MUTATIONS:
    setattr(DiagnosticStartupContractTests, "test_" + name + "_mutation_rejected", mutation_test(relative, old, new))

if __name__ == "__main__":
    unittest.main()
