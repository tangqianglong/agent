"""Mutation controls for reviewed TLS callback authority and certificate custody."""
from pathlib import Path
import sys
import unittest
from unittest.mock import patch

ROOT = Path(__file__).resolve().parents[3]
sys.path.insert(0, str(ROOT / "tools/ci"))
import validate_operator_tls_diagnostic_fault_policy as contract

RUNTIME = "src/CodingAgent.Api/Security/AgentOperatorTlsMaterialProvider.cs"
AUTHORITY = "tests/CodingAgent.IntegrationTests/OperatorTlsValidationAuthorityTests.cs"
CUSTODY = "tests/CodingAgent.IntegrationTests/OperatorTlsValidationCustodyTests.cs"


class OperatorTlsValidationAuthorityContractTests(unittest.TestCase):
    def mutate(self, relative, before, after):
        contract.validate(ROOT)
        source = (ROOT / relative).read_text(encoding="utf-8")
        self.assertIn(before, source)
        original_read = contract.read

        def read(root, path):
            return source.replace(before, after) if path == relative else original_read(root, path)

        # No source trees or snapshots are copied; mutate only the reader's in-memory value.
        with patch.object(contract, "read", side_effect=read):
            with self.assertRaisesRegex(ValueError, "operator TLS diagnostic fault"):
                contract.validate(ROOT)

    def test_repository_contract(self):
        contract.validate(ROOT)

    def test_completion_authority_cannot_be_removed(self):
        self.mutate(RUNTIME,
                    "return IsValidationAuthorizedLocked(lease, generation, connection, completedNow);",
                    "return true;")

    def test_retired_generation_cannot_authorize(self):
        self.mutate(RUNTIME, "ReferenceEquals(_currentGeneration, generation) && !generation.Retired &&",
                    "true &&")

    def test_validation_custody_cannot_be_released_early(self):
        self.mutate(RUNTIME, "ActiveLeases != 0 || ActiveValidations != 0", "ActiveLeases != 0")

    def test_concurrent_validations_cannot_share_one_release(self):
        self.mutate(RUNTIME, "generation.ActiveValidations--;", "generation.ActiveValidations = 0;")

    def test_deadline_rejection_assertions_cannot_be_removed(self):
        self.mutate(AUTHORITY, "Assert.False(Validate(lease, fixture.Pki.TrustedClientCertificate));",
                    "Assert.True(true);")

    def test_retained_material_assertions_cannot_be_removed(self):
        self.mutate(CUSTODY, "Assert.False(material.IsDisposed);", "Assert.True(true);")

    def test_operational_authority_boundary_is_required(self):
        self.mutate(contract.DOC, "Retained certificates are custody, not authentication authority",
                    "removed boundary")


if __name__ == "__main__":
    unittest.main()
