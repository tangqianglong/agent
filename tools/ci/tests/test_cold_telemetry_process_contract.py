from __future__ import annotations

import importlib.util
import shutil
import sys
import tempfile
import unittest
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import patch

ROOT = Path(__file__).resolve().parents[3]
sys.path.insert(0, str(ROOT / "tools/ci"))
import validate_cold_telemetry_process_policy as contract

PROBE = "tests/CodingAgent.IntegrationTests/ColdTelemetryProbe.cs"
TESTS = "tests/CodingAgent.IntegrationTests/ColdTelemetryProcessTests.cs"
IDENTITY_PROBE = "tests/CodingAgent.IntegrationTests/OtlpClientIdentityProbe.cs"
IDENTITY_TESTS = "tests/CodingAgent.IntegrationTests/OtlpClientIdentityProcessTests.cs"


class ColdTelemetryProcessContractTests(unittest.TestCase):
    def fixture(self, root):
        for relative in (*contract.REVIEWED, contract.PROJECT, *contract.DOCS):
            path = root / relative
            path.parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(ROOT / relative, path)
        contract.validate(root)

    def mutate(self, relative, old, new):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            self.fixture(root)
            path = root / relative
            text = path.read_text(encoding="utf-8-sig")
            self.assertIn(old, text)
            path.write_text(text.replace(old, new, 1), encoding="utf-8")
            with self.assertRaisesRegex(ValueError, "cold telemetry"):
                contract.validate(root)

    def test_repository_policy(self):
        contract.validate(ROOT)

    def test_comment_only_change_is_allowed(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            self.fixture(root)
            path = root / PROBE
            path.write_text("// harmless explanation\n" + path.read_text(encoding="utf-8-sig"), encoding="utf-8")
            contract.validate(root)

    def test_missing_source_is_rejected(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            self.fixture(root)
            (root / PROBE).rename(root / "removed.cs")
            with self.assertRaisesRegex(ValueError, "cold telemetry source missing"):
                contract.validate(root)

    def test_directory_source_is_rejected(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            self.fixture(root)
            (root / PROBE).rename(root / "removed.cs")
            (root / PROBE).mkdir()
            with self.assertRaisesRegex(ValueError, "cold telemetry source must be regular"):
                contract.validate(root)

    def test_bad_utf8_is_rejected(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            self.fixture(root)
            (root / PROBE).write_bytes(b"\xff")
            with self.assertRaisesRegex(ValueError, "cold telemetry source missing or unreadable"):
                contract.validate(root)

    def test_reparse_metadata_is_rejected(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            self.fixture(root)
            original = Path.lstat
            def metadata(path):
                real = original(path)
                return SimpleNamespace(st_mode=real.st_mode, st_file_attributes=0x400) if path == root / PROBE else real
            with patch.object(Path, "lstat", metadata):
                with self.assertRaisesRegex(ValueError, "cold telemetry source reparse"):
                    contract.validate(root)

    def test_project_bad_xml_is_rejected(self):
        self.mutate(contract.PROJECT, "</Project>", "</Wrong>")

    def test_generated_empty_entrypoint_is_rejected(self):
        self.mutate(contract.PROJECT, "<GenerateProgramFile>false", "<GenerateProgramFile>true")

    def test_conditioned_entrypoint_is_rejected(self):
        self.mutate(contract.PROJECT, "<GenerateProgramFile>", '<GenerateProgramFile Condition="false">')

    def test_duplicate_entrypoint_is_rejected(self):
        self.mutate(contract.PROJECT, "</PropertyGroup>", "<GenerateProgramFile>false</GenerateProgramFile></PropertyGroup>")

    def test_wrong_startup_object_is_rejected(self):
        self.mutate(contract.PROJECT, "<StartupObject>CodingAgent.IntegrationTests.ColdTelemetryProbe", "<StartupObject>EmptyProgram")

    def test_removed_scope_warning_is_rejected(self):
        self.mutate(contract.DOCS[0], "not an automatic replacement", "automatic replacement")

    def test_cold_check_mutation_rejected(self):
        self.mutate(PROBE, 'Require(published == 0', 'Require(true')

    def test_sdk_source_mutation_rejected(self):
        self.mutate(PROBE, 'OpenTelemetry.Internal.OpenTelemetrySdkEventSource', 'FakeSdkEventSource')

    def test_physical_retention_mutation_rejected(self):
        self.mutate(PROBE, 'closed.Retained == 1', 'closed.Retained == 0')

    def test_capacity_mutation_rejected(self):
        self.mutate(PROBE, 'full.Retained == 64', 'full.Retained == 65')

    def test_poison_recovery_claim_mutation_rejected(self):
        self.mutate(PROBE, 'requiresProcessReplacement = true', 'requiresProcessReplacement = false')

    def test_initializer_boundary_mutation_rejected(self):
        self.mutate(PROBE, 'MethodImplOptions.NoInlining', 'MethodImplOptions.AggressiveInlining')

    def test_real_consumer_join_mutation_rejected(self):
        self.mutate(PROBE, 'await diagnostics.DispatchCompletion.WaitAsync(Deadline);', 'await Task.CompletedTask;')

    def test_release_on_failure_mutation_rejected(self):
        self.mutate(PROBE, '            release.Set();\n            diagnostics.Dispose();', '            diagnostics.Dispose();')

    def test_cleanup_accounting_mutation_rejected(self):
        self.mutate(PROBE, 'metrics.Retained == 0', 'metrics.Retained >= 0')

    def test_shell_execution_mutation_rejected(self):
        self.mutate(TESTS, 'UseShellExecute = false', 'UseShellExecute = true')

    def test_owned_child_teardown_mutation_rejected(self):
        self.mutate(TESTS, 'process.Kill(entireProcessTree: true);', '// removed')

    def test_negative_control_assertion_mutation_rejected(self):
        self.mutate(TESTS, 'Assert.Equal(65, result.ExitCode);', 'Assert.Equal(0, result.ExitCode);')

    def test_skip_probe_test_mutation_rejected(self):
        self.mutate(TESTS, '[Fact]', '[Fact(Skip = "unsafe")]')

    def test_pid_binding_mutation_rejected(self):
        self.mutate(TESTS, 'Assert.Equal(processId, record.GetProperty("pid").GetInt32());', '// no identity check')

    def test_protocol_capture_mutation_rejected(self):
        self.mutate(TESTS, 'output.WriteLine($"Cold telemetry child {processId}: {line}");', '// no captured child evidence')

    def test_all_test_executables_remain_reviewed(self):
        self.assertEqual({PROBE, TESTS, IDENTITY_PROBE, IDENTITY_TESTS}, set(contract.REVIEWED))

    def test_missing_identity_probe_is_rejected(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            self.fixture(root)
            (root / IDENTITY_PROBE).rename(root / "removed-identity.cs")
            with self.assertRaisesRegex(ValueError, "cold telemetry source missing"):
                contract.validate(root)

    def test_identity_entry_dispatch_mutation_rejected(self):
        self.mutate(PROBE, '--otlp-client-identity-probe', '--unreviewed-identity-probe')

    def test_real_factory_cannot_be_replaced_by_control(self):
        self.mutate(IDENTITY_PROBE, 'AgentOtlpSecureHttpClientFactory.CreateFactory(fixture.Options)()', 'fixture.PlainClient(withCertificate: true, nullSelection: false)')

    def test_native_identity_absence_guard_required(self):
        self.mutate(IDENTITY_PROBE, 'Require(identityAbsent, "unconfigured-client-presented-certificate");', 'Require(true, "unconfigured-client-presented-certificate");')

    def test_unconfigured_probe_must_remain_without_identity(self):
        self.mutate(IDENTITY_PROBE, 'fixture.PlainClient(withCertificate: false, nullSelection:', 'fixture.PlainClient(withCertificate: true, nullSelection:')

    def test_native_remote_identity_observation_required(self):
        self.mutate(IDENTITY_PROBE, 'Identity(tls.RemoteCertificate)', 'null')

    def test_same_cache_protocol_options_required(self):
        self.mutate(IDENTITY_PROBE, 'EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,', 'EnabledSslProtocols = SslProtocols.Tls12,')

    def test_identity_failure_cannot_be_expected_success(self):
        self.mutate(IDENTITY_TESTS, 'Assert.True(exchange.GetProperty("identityAbsent").GetBoolean(),', 'Assert.False(exchange.GetProperty("identityAbsent").GetBoolean(),')

    def test_identity_theory_cannot_be_skipped(self):
        self.mutate(IDENTITY_TESTS, '[Theory]', '[Theory(Skip = "unsafe")]')

    def test_identity_output_bound_required(self):
        self.mutate(IDENTITY_TESTS, 'text.Length + count > 8192', 'text.Length + count > int.MaxValue')

    def test_identity_owned_child_teardown_required(self):
        self.mutate(IDENTITY_TESTS, 'process.Kill(entireProcessTree: true);', '// removed')

    def test_identity_pid_binding_required(self):
        self.mutate(IDENTITY_TESTS, 'Assert.Equal(process.Id, record.GetProperty("pid").GetInt32());', '// removed')

    def test_live_donor_retention_required(self):
        self.mutate(IDENTITY_PROBE, 'retainedDonor ?? client!', 'client!')

    def test_live_donor_second_identity_validation_required(self):
        self.mutate(IDENTITY_PROBE, 'donorAfterProbe.RemoteIdentity == fixture.ClientIdentity', 'true')

    def test_live_donor_second_request_observation_required(self):
        self.mutate(IDENTITY_TESTS, 'Assert.True(donorAfterProbe.GetProperty("RequestReceived").GetBoolean());', '// removed')

    def test_live_donor_cases_cannot_be_removed(self):
        self.mutate(IDENTITY_TESTS, '[MemberData(nameof(LiveFactoryCases))]', '[InlineData("factory-default", "TLSv1.2", "RSA")]')

    def test_identity_tls_protocol_observation_required(self):
        self.mutate(IDENTITY_TESTS, 'probe.GetProperty("Protocol").GetString()', 'protocol == "TLSv1.2" ? "Tls12" : "Tls13"')


if __name__ == "__main__":
    unittest.main()
