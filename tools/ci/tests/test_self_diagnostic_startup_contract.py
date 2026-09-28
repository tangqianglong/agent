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
import validate_self_diagnostic_startup_policy as contract

RUNTIME = "src/CodingAgent.Api/Observability/AgentSelfDiagnosticsStartupService.cs"
BARRIER = "src/CodingAgent.Api/Observability/AgentDiagnosticsStartupService.cs"
REGISTRATION = "src/CodingAgent.Api/Configuration/AgentObservabilityServiceCollectionExtensions.cs"
DIAGNOSTICS = "src/CodingAgent.Application/Observability/AgentDiagnostics.cs"
PROBE = "tests/CodingAgent.IntegrationTests/SelfDiagnosticsStartupProbe.cs"
TESTS = "tests/CodingAgent.IntegrationTests/SelfDiagnosticsStartupProcessTests.cs"
STATE_TESTS = "tests/CodingAgent.IntegrationTests/SelfDiagnosticsStartupServiceTests.cs"
ENTRY = "tests/CodingAgent.IntegrationTests/ColdTelemetryProbe.cs"


class SelfDiagnosticStartupContractTests(unittest.TestCase):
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
            with self.assertRaisesRegex(ValueError, "self diagnostic startup"):
                contract.validate(root)

    def test_directory_source_is_rejected(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            self.fixture(root)
            (root / RUNTIME).rename(root / "missing.cs")
            (root / RUNTIME).mkdir()
            with self.assertRaisesRegex(ValueError, "self diagnostic startup"):
                contract.validate(root)

    def test_invalid_utf8_is_rejected(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            self.fixture(root)
            (root / RUNTIME).write_bytes(b"\xff")
            with self.assertRaisesRegex(ValueError, "self diagnostic startup"):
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
                with self.assertRaisesRegex(ValueError, "self diagnostic startup"):
                    contract.validate(root)

    def mutate(self, relative, old, new):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            self.fixture(root)
            path = root / relative
            source = path.read_text(encoding="utf-8-sig")
            self.assertIn(old, source)
            path.write_text(source.replace(old, new, 1), encoding="utf-8")
            with self.assertRaisesRegex(ValueError, "self diagnostic startup"):
                contract.validate(root)


MUTATIONS = [
    ('inert_constructor', RUNTIME, '_initialization = new AgentDiagnosticsInitialization(Initialize);', 'Initialize();'),
    ('memoized_startup', RUNTIME, 'return _startup ??= _closed', 'return _closed'),
    ('disposed_admission', RUNTIME, '? Task.FromException(new ObjectDisposedException(nameof(AgentSelfDiagnosticsStartupService)))', '? Task.CompletedTask'),
    ('real_barrier', RUNTIME, 'await _barrier.StartingAsync(cancellationToken).ConfigureAwait(false);', ''),
    ('rejection_closes_publication', RUNTIME, 'lock (_gate) _closed = true;', ''),
    ('late_publication', RUNTIME, 'ObjectDisposedException.ThrowIf(_closed, this);', ''),
    ('partial_disposal', RUNTIME, 'if (!transferred) listener.Dispose();', ''),
    ('publication', RUNTIME, '_listener = listener;', ''),
    ('owner_transfer', RUNTIME, 'transferred = true;', ''),
    ('lifecycle', RUNTIME, ': IHostedLifecycleService, IDisposable', ': IHostedService, IDisposable'),
    ('start_bypass', RUNTIME, 'public Task StartAsync(CancellationToken cancellationToken) => StartingAsync(cancellationToken);', 'public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;'),
    ('shutdown_summary', RUNTIME, 'listener?.StopAsync(cancellationToken)', 'Task.CompletedTask'),
    ('double_disposal', RUNTIME, '_listener = null;', ''),
    ('lost_disposal', RUNTIME, 'listener?.Dispose();', ''),
    ('worker_context', BARRIER, '_worker.UnsafeStart();', '_worker.Start();'),
    ('deadline', BARRIER, 'TimeSpan.FromSeconds(5)', 'TimeSpan.FromSeconds(60)'),
    ('single_dispatch', BARRIER, 'Interlocked.CompareExchange(ref _started, 1, 0) == 0', 'true'),
    ('retention', BARRIER, 'Volatile.Write(ref _retained, 1);', 'Volatile.Write(ref _retained, 0);'),
    ('production_registration', REGISTRATION, 'services.AddSingleton<AgentSelfDiagnosticsStartupService>();', 'services.AddSingleton<AgentOpenTelemetrySelfDiagnostics>();'),
    ('production_resolution', REGISTRATION, 'provider.GetRequiredService<AgentSelfDiagnosticsStartupService>()', 'provider.GetRequiredService<AgentOpenTelemetrySelfDiagnostics>()'),
    ('entrypoint', ENTRY, 'return await SelfDiagnosticsStartupProbe.Main(args);', 'return 0;'),
    ('real_host', PROBE, 'WebApplication.CreateBuilder', 'FakeHost.CreateBuilder'),
    ('config_key', PROBE, '{AgentObservabilityOptions.SectionName}:Enabled', 'AgentObservability:Enabled'),
    ('real_sdk', PROBE, 'typeof(Sdk).Assembly.GetType', 'typeof(object).Assembly.GetType'),
    ('real_callback', PROBE, 'source.EventCommandExecuted += callback;', ''),
    ('constructor_gate', PROBE, 'Require(commands == 0, "constructor-executed-subscription");', ''),
    ('late_owner', PROBE, 'Require(!Read<bool>(owner!, "ListenerOwned"), "partial-listener-published");', ''),
    ('workload', PROBE, 'workload.Starts == 0', 'true'),
    ('cleanup_disabled', PROBE, 'Require(!source.IsEnabled(), "listener-leaked-after-dispose");', ''),
    ('shell', TESTS, 'UseShellExecute = false', 'UseShellExecute = true'),
    ('own_kill', TESTS, 'process.Kill(entireProcessTree: true);', ''),
    ('pid', TESTS, 'Assert.Equal(result.ProcessId, row.GetProperty("pid").GetInt32())', 'Assert.True(true)'),
    ('skip', TESTS, '[Theory]', '[Theory(Skip = "unsafe")]'),
    ('physical_cleanup', STATE_TESTS, 'await listener.DispatchCompletion.WaitAsync(Limit);', ''),
    ('operational_boundary', contract.DOCS[0], 'partially constructed objects', 'fully isolated constructors'),
]


def mutation_test(relative, old, new):
    def test(self):
        self.mutate(relative, old, new)
    return test


for name, relative, old, new in MUTATIONS:
    setattr(SelfDiagnosticStartupContractTests, 'test_mutation_' + name, mutation_test(relative, old, new))

if __name__ == '__main__':
    unittest.main()
