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
import validate_process_metrics_startup_policy as contract

RUNTIME = "src/CodingAgent.Api/Observability/AgentProcessMetrics.cs"
BARRIER = "src/CodingAgent.Api/Observability/AgentDiagnosticsStartupService.cs"
REGISTRATION = "src/CodingAgent.Api/Configuration/AgentObservabilityServiceCollectionExtensions.cs"
DIAGNOSTICS = "src/CodingAgent.Application/Observability/AgentDiagnostics.cs"
PROBE = "tests/CodingAgent.IntegrationTests/ProcessMetricsStartupProbe.cs"
TESTS = "tests/CodingAgent.IntegrationTests/ProcessMetricsStartupProcessTests.cs"
STATE_TESTS = "tests/CodingAgent.IntegrationTests/ProcessMetricsLifecycleTests.cs"
ENTRY = "tests/CodingAgent.IntegrationTests/ColdTelemetryProbe.cs"


class ProcessMetricsStartupContractTests(unittest.TestCase):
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
            with self.assertRaisesRegex(ValueError, "process metrics startup"):
                contract.validate(root)

    def test_directory_source_is_rejected(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            self.fixture(root)
            (root / RUNTIME).rename(root / "missing.cs")
            (root / RUNTIME).mkdir()
            with self.assertRaisesRegex(ValueError, "process metrics startup"):
                contract.validate(root)

    def test_invalid_utf8_is_rejected(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            self.fixture(root)
            (root / RUNTIME).write_bytes(b"\xff")
            with self.assertRaisesRegex(ValueError, "process metrics startup"):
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
                with self.assertRaisesRegex(ValueError, "process metrics startup"):
                    contract.validate(root)

    def mutate(self, relative, old, new):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            self.fixture(root)
            path = root / relative
            source = path.read_text(encoding="utf-8-sig")
            self.assertIn(old, source)
            path.write_text(source.replace(old, new, 1), encoding="utf-8")
            with self.assertRaisesRegex(ValueError, "process metrics startup"):
                contract.validate(root)


MUTATIONS = [
    ('inert_constructor', RUNTIME, '_initialization = new AgentDiagnosticsInitialization(Initialize);', 'Initialize();'),
    ('lifecycle', RUNTIME, ': IHostedLifecycleService', ': IHostedService'),
    ('memoized_start', RUNTIME, 'return _starting ??=', 'return _starting ='),
    ('disposed_start', RUNTIME, '? Task.FromException(new ObjectDisposedException(nameof(AgentProcessMetrics)))', '? Task.CompletedTask'),
    ('start_bypass', RUNTIME, 'public Task StartAsync(CancellationToken cancellationToken) => StartingAsync(cancellationToken);', 'public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;'),
    ('stop_ownership', RUNTIME, 'public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;', 'public Task StopAsync(CancellationToken cancellationToken) { Dispose(); return Task.CompletedTask; }'),
    ('preallocation_dispose', RUNTIME, 'ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);', ''),
    ('resource_commit', RUNTIME, '_meter = meter;', ''),
    ('completion_ready', RUNTIME, 'Volatile.Write(ref _ready, 1);', 'Volatile.Write(ref _ready, 0);'),
    ('partial_cleanup', RUNTIME, 'if (!transferred)', 'if (false)'),
    ('worker_ownership', RUNTIME, 'if (meter is not null)', 'if (true)'),
    ('meter_cleanup', RUNTIME, 'meter?.Dispose();', ''),
    ('native_cleanup', RUNTIME, 'try { process?.Dispose(); }', 'try { }'),
    ('process_reference', RUNTIME, '_process = null;', ''),
    ('observation_readiness', RUNTIME, 'Volatile.Read(ref _ready) == 0', 'false'),
    ('process_refresh', RUNTIME, '_process.Refresh();', ''),
    ('worker_context', BARRIER, '_worker.UnsafeStart();', '_worker.Start();'),
    ('deadline', BARRIER, 'TimeSpan.FromSeconds(5)', 'TimeSpan.FromSeconds(60)'),
    ('single_dispatch', BARRIER, 'Interlocked.CompareExchange(ref _started, 1, 0) == 0', 'true'),
    ('retention', BARRIER, 'Volatile.Write(ref _retained, 1);', 'Volatile.Write(ref _retained, 0);'),
    ('production_registration', REGISTRATION, 'services.AddSingleton<AgentProcessMetrics>();', ''),
    ('entrypoint', ENTRY, 'return await ProcessMetricsStartupProbe.Main(args);', 'return 0;'),
    ('real_host', PROBE, 'WebApplication.CreateBuilder', 'FakeHost.CreateBuilder'),
    ('config_key', PROBE, '{AgentObservabilityOptions.SectionName}:Enabled', 'AgentObservability:Enabled'),
    ('cold_control', PROBE, 'Require(published == 0, "preexisting-process-metrics");', ''),
    ('no_constructor_publication', PROBE, 'Require(published == 0, "constructor-published-metrics");', ''),
    ('last_fault', PROBE, 'mode == "throw-last" && instrument.Name != lastMetric', 'false'),
    ('workload', PROBE, 'workload.Starts == 0', 'true'),
    ('retained_handle', PROBE, '!processHandle!.IsClosed, "dispose-released-active-initializer"', 'true, "dispose-released-active-initializer"'),
    ('partial_dispose', PROBE, 'Require(completed == published, "partial-meter-not-disposed");', ''),
    ('original_failure', PROBE, 'await RequireFailureAsync(original, mode);', ''),
    ('physical_join', PROBE, 'operation.TryJoinWorker(Deadline)', 'true'),
    ('host_disposal', PROBE, 'await app.DisposeAsync().AsTask().WaitAsync(Deadline);', ''),
    ('dispose_fault_cleanup', PROBE, 'threw && processHandle!.IsClosed && ProcessResource(metrics!) is null', 'true'),
    ('shell', TESTS, 'UseShellExecute = false', 'UseShellExecute = true'),
    ('own_kill', TESTS, 'process.Kill(entireProcessTree: true);', ''),
    ('pid', TESTS, 'Assert.Equal(processId, record.GetProperty("pid").GetInt32());', ''),
    ('capture', TESTS, 'output.WriteLine($"Process metrics startup child {processId}: {line}");', ''),
    ('skip', TESTS, '[Fact]', '[Fact(Skip = "unsafe")]'),
    ('native_handle_test', STATE_TESTS, 'Assert.True(handle.IsClosed);', ''),
    ('docs_boundary', contract.DOCS[0], 'does not repair arbitrary listener bookkeeping', 'repairs arbitrary listener bookkeeping'),
]


def mutation_test(relative, old, new):
    def test(self):
        self.mutate(relative, old, new)
    return test


for name, relative, old, new in MUTATIONS:
    setattr(ProcessMetricsStartupContractTests, "test_" + name + "_mutation_rejected", mutation_test(relative, old, new))

if __name__ == "__main__":
    unittest.main()
