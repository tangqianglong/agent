from __future__ import annotations

import contextlib
import hashlib
import io
import os
from pathlib import Path, PureWindowsPath
import subprocess
import tempfile
from types import SimpleNamespace
import unittest
from unittest.mock import Mock, patch

from tools.ci import stage_node_helper_bundle as gate


def checksum(data):
    return hashlib.sha256(data).hexdigest()


class StagingTests(unittest.TestCase):
    def setUp(self):
        self.temporary = tempfile.TemporaryDirectory()
        self.addCleanup(self.temporary.cleanup)
        self.root = Path(self.temporary.name)
        self.inputs = self.root / "inputs"
        self.destination = self.root / "bundles"
        self.scratch = self.root / "scratch"
        for p in (self.inputs, self.destination, self.scratch):
            p.mkdir()
        self.payloads = {name: ("synthetic:" + name + "\n").encode() for name in gate.FILES}
        for name, data in self.payloads.items():
            (self.inputs / name).write_bytes(data)
        self.tool = self.inputs / "trusted-gpgv.exe"
        self.tool.write_bytes(b"synthetic tool; never executed")
        self.specs = {n: (len(b), checksum(b)) for n, b in self.payloads.items()}
        self.enterContext(patch.object(gate, "FILES", self.specs))
        self.path_policy = self.enterContext(patch.object(gate, "require_runtime_compatible_path"))
        self.fs = self.enterContext(patch.object(gate, "require_fixed_ntfs"))
        self.verifier = self.enterContext(patch.object(gate.release, "verify_distribution", side_effect=self.verified))
        # Portable orchestration double, NOT a claim of POSIX publication safety.
        def rename(source, destination):
            if os.path.lexists(destination):
                raise FileExistsError()
            os.rename(source, destination)
        self.rename = self.enterContext(patch.object(gate, "_rename_no_replace", side_effect=rename))
        self.options = dict(image=self.inputs / "node.exe", worker=self.inputs / "agent-otlp-node-worker.cjs",
                            manifest=self.inputs / "SHASUMS256.txt", signature=self.inputs / "SHASUMS256.txt.sig",
                            keyring=self.inputs / "nodejs-keyring.kbx", gpgv=self.tool, scratch=self.scratch,
                            destination_root=self.destination)
        self.target = self.destination / gate.bundle_name()
        self.original = {p: p.read_bytes() for p in self.inputs.iterdir()}

    def verified(self, **options):
        stage = options["image"].parent
        self.assertEqual(stage.parent, self.destination)
        self.assertTrue(stage.name.startswith(gate.STAGING_PREFIX))
        self.assertNotEqual(options["image"], self.options["image"])
        self.assertFalse(self.target.exists())
        gate.verify_directory(stage)
        evidence = Path(tempfile.mkdtemp(prefix="node-release-", dir=self.scratch))
        return gate.RECEIPT_PINS | {"evidenceDirectory": str(evidence)}

    def assert_rejected(self):
        with self.assertRaises((gate.release.VerificationError, OSError)):
            gate.stage_bundle(**self.options)
        self.assertFalse(self.target.exists())

    def test_full_bundle_is_verified_before_publishing(self):
        receipt = gate.stage_bundle(**self.options)
        gate.verify_directory(self.target)
        self.assertEqual(receipt["publishedDirectory"], str(self.target))
        self.assertEqual(receipt["status"], "staged")
        self.assertEqual(receipt["publicationDisposition"], "published")
        self.assertIs(receipt["publicationPerformed"], True)
        self.assertIs(receipt["activationPerformed"], False)
        self.assertIs(receipt["productionAccepted"], False)
        self.verifier.assert_called_once()
        self.rename.assert_called_once()
        self.assertEqual(list(self.destination.iterdir()), [self.target])
        self.assertEqual(self.original, {p: p.read_bytes() for p in self.inputs.iterdir()})

    def test_fsync_every_member_before_publication(self):
        original = os.fsync
        with patch.object(gate.os, "fsync", wraps=original) as sync:
            gate.stage_bundle(**self.options)
        self.assertEqual(sync.call_count, len(self.payloads) + 1)

    def test_no_success_when_release_signature_rejected(self):
        self.verifier.side_effect = gate.release.VerificationError("untrusted detail")
        self.assert_rejected()
        self.rename.assert_not_called()
        retained = list(self.destination.iterdir())
        self.assertEqual(len(retained), 1)
        gate.verify_directory(retained[0])

    def test_missing_verifier_rejected_before_staging(self):
        self.options["gpgv"] = self.inputs / "missing.exe"
        self.assert_rejected()
        self.assertEqual(list(self.destination.iterdir()), [])

    def test_filesystem_rejection_does_not_create_staging(self):
        self.fs.side_effect = gate.release.VerificationError()
        self.assert_rejected()
        self.assertEqual(list(self.destination.iterdir()), [])

    def test_existing_exact_bundle_is_reverified_without_replacement(self):
        gate.stage_bundle(**self.options)
        original = {p.name: p.read_bytes() for p in self.target.iterdir()}

        def verify_existing(**options):
            self.assertEqual(options["image"].parent, self.target)
            gate.verify_directory(self.target)
            evidence = Path(tempfile.mkdtemp(prefix="node-release-", dir=self.scratch))
            return gate.RECEIPT_PINS | {"evidenceDirectory": str(evidence)}

        self.verifier.side_effect = verify_existing
        receipt = gate.stage_bundle(**self.options)
        self.assertEqual(receipt["publicationDisposition"], "verified-existing")
        self.assertIs(receipt["publicationPerformed"], False)
        self.assertEqual(original, {p.name: p.read_bytes() for p in self.target.iterdir()})
        self.assertEqual(self.rename.call_count, 1)
        self.assertEqual(list(self.destination.iterdir()), [self.target])

    def test_existing_exact_bundle_reverification_failure_is_preserved(self):
        gate.stage_bundle(**self.options)
        original = {p.name: p.read_bytes() for p in self.target.iterdir()}
        self.verifier.side_effect = gate.release.VerificationError("untrusted detail")
        with self.assertRaises(gate.release.VerificationError):
            gate.stage_bundle(**self.options)
        self.assertEqual(original, {p.name: p.read_bytes() for p in self.target.iterdir()})
        self.assertEqual(self.rename.call_count, 1)
        self.assertEqual(list(self.destination.iterdir()), [self.target])

    def test_existing_file_at_target_never_overwritten(self):
        self.target.write_bytes(b"do not change")
        with self.assertRaises(gate.release.VerificationError):
            gate.stage_bundle(**self.options)
        self.assertEqual(self.target.read_bytes(), b"do not change")
        self.assertEqual(list(self.destination.iterdir()), [self.target])

    def test_existing_directory_with_extra_member_is_preserved_and_rejected(self):
        gate.stage_bundle(**self.options)
        extra = self.target / "unreviewed.dll"
        extra.write_bytes(b"do not remove")
        with self.assertRaises(gate.release.VerificationError):
            gate.stage_bundle(**self.options)
        self.assertEqual(extra.read_bytes(), b"do not remove")
        self.assertEqual(self.rename.call_count, 1)
        self.assertEqual(self.verifier.call_count, 1)

    def test_competing_directory_after_precheck_is_preserved(self):
        def compete(source, destination):
            destination.mkdir()
            (destination / "owner.txt").write_bytes(b"another publisher")
            raise FileExistsError()
        self.rename.side_effect = compete
        with self.assertRaises(FileExistsError):
            gate.stage_bundle(**self.options)
        self.assertEqual((self.target / "owner.txt").read_bytes(), b"another publisher")
        self.assertEqual(len(list(self.destination.iterdir())), 2)

    def test_failure_before_publish_does_not_expose_target(self):
        self.rename.side_effect = PermissionError("sensitive local path")
        self.assert_rejected()
        self.assertEqual(len(list(self.destination.iterdir())), 1)

    def test_retry_ignores_owned_incomplete_directory(self):
        self.verifier.side_effect = gate.release.VerificationError()
        self.assert_rejected()
        incomplete = list(self.destination.iterdir())[0]
        before = {p.name: p.read_bytes() for p in incomplete.iterdir()}
        self.verifier.side_effect = self.verified
        gate.stage_bundle(**self.options)
        self.assertEqual(before, {p.name: p.read_bytes() for p in incomplete.iterdir()})
        gate.verify_directory(self.target)

    def test_extra_file_created_by_verifier_prevents_publish(self):
        def add(**options):
            result = self.verified(**options)
            (options["image"].parent / "unreviewed.dll").write_bytes(b"not admitted")
            return result
        self.verifier.side_effect = add
        self.assert_rejected()
        self.rename.assert_not_called()

    def test_same_size_worker_change_during_verification_rejected(self):
        def mutate(**options):
            result = self.verified(**options)
            p = options["image"].parent / "agent-otlp-node-worker.cjs"
            p.write_bytes(b"!" + p.read_bytes()[1:])
            return result
        self.verifier.side_effect = mutate
        self.assert_rejected()
        self.rename.assert_not_called()

    def test_exact_manifest_not_caller_receipt_authority(self):
        def rewrite(**options):
            result = self.verified(**options)
            p = options["image"].parent / gate.MANIFEST_NAME
            p.write_bytes(p.read_bytes().replace(b'"bytes":', b'"bytes": '))
            return result
        self.verifier.side_effect = rewrite
        self.assert_rejected()

    def test_retry_recovers_exact_post_commit_bundle_without_replacement(self):
        original = gate.verify_directory
        failed = False

        def reject_first_final_check(path):
            nonlocal failed
            original(path)
            if path == self.target and not failed:
                failed = True
                raise PermissionError("simulated post-commit read failure")

        with patch.object(gate, "verify_directory", side_effect=reject_first_final_check):
            with self.assertRaises(PermissionError):
                gate.stage_bundle(**self.options)
        original(self.target)

        def verify_existing(**options):
            self.assertEqual(options["image"].parent, self.target)
            original(self.target)
            evidence = Path(tempfile.mkdtemp(prefix="node-release-", dir=self.scratch))
            return gate.RECEIPT_PINS | {"evidenceDirectory": str(evidence)}

        self.verifier.side_effect = verify_existing
        receipt = gate.stage_bundle(**self.options)
        self.assertEqual(receipt["publicationDisposition"], "verified-existing")
        self.assertIs(receipt["publicationPerformed"], False)
        self.assertEqual(receipt["publishedDirectory"], str(self.target))
        self.assertEqual(self.rename.call_count, 1)
        original(self.target)

    def test_drive_root_rejected(self):
        self.options["destination_root"] = Path(self.destination.anchor)
        with self.assertRaises(gate.release.VerificationError):
            gate.stage_bundle(**self.options)
        self.rename.assert_not_called()

    def test_relative_destination_rejected(self):
        self.options["destination_root"] = Path("relative-bundles")
        self.assert_rejected()

    def test_hardlinked_source_rejected(self):
        os.link(self.options["image"], self.inputs / "alias.exe")
        self.assert_rejected()
        self.verifier.assert_not_called()

    def test_copy_failure_preserves_caller_input_bytes(self):
        with patch.object(gate, "_copy_file", side_effect=OSError("disk full")):
            self.assert_rejected()
        self.assertEqual(self.original, {p: p.read_bytes() for p in self.inputs.iterdir()})

    def test_release_evidence_must_be_within_supplied_scratch(self):
        self.verifier.side_effect = lambda **kw: gate.RECEIPT_PINS | {"evidenceDirectory": str(self.inputs)}
        self.assert_rejected()


def mutated_input_case(name, kind):
    def test(self):
        path = self.inputs / name
        data = path.read_bytes()
        value = b"!" + data[1:] if kind == "same-size" else data[:-1] if kind == "short" else data + b"!"
        path.write_bytes(value)
        self.assert_rejected()
        self.rename.assert_not_called()
    setattr(StagingTests, "test_reject_" + name.replace(".", "_").replace("-", "_") + "_" + kind.replace("-", "_"), test)


for filename in gate.FILES:
    for mutation in ("same-size", "short", "long"):
        mutated_input_case(filename, mutation)


def receipt_case(field):
    def test(self):
        def wrong(**options):
            receipt = self.verified(**options)
            receipt[field] = "unreviewed"
            return receipt
        self.verifier.side_effect = wrong
        self.assert_rejected()
    setattr(StagingTests, "test_reject_receipt_" + field, test)


for field in gate.RECEIPT_PINS:
    receipt_case(field)


def invalid_receipt_case(name, value):
    def test(self):
        if name.startswith("evidence"):
            self.verifier.side_effect = lambda **kw: gate.RECEIPT_PINS | {"evidenceDirectory": value}
        else:
            self.verifier.side_effect = lambda **kw: value
        self.assert_rejected()
    setattr(StagingTests, "test_invalid_" + name, test)


for name, value in [("receipt_none", None), ("receipt_list", []), ("receipt_empty", {}),
                    ("evidence_none", None), ("evidence_integer", 7), ("evidence_relative", "relative")]:
    invalid_receipt_case(name, value)


class RuntimePathPolicyTests(unittest.TestCase):
    def test_valid_windows_path(self):
        gate.require_runtime_compatible_path(PureWindowsPath("F:/owned/bundle/node.exe"))

    def test_length_boundary(self):
        gate.require_runtime_compatible_path(PureWindowsPath("F:/" + "a" * 228 + "/node.exe"))
        with self.assertRaises(gate.release.VerificationError):
            gate.require_runtime_compatible_path(PureWindowsPath("F:/" + "a" * 229 + "/node.exe"))


    def test_non_bmp_length_uses_utf16_units(self):
        gate.require_runtime_compatible_path(PureWindowsPath("F:/" + "\U0001f600" * 114 + "/node.exe"))
        with self.assertRaises(gate.release.VerificationError):
            gate.require_runtime_compatible_path(PureWindowsPath("F:/" + "\U0001f600" * 115 + "/node.exe"))

    def test_all_c1_controls_are_rejected(self):
        for code in range(128, 160):
            with self.subTest(code=code), self.assertRaises(gate.release.VerificationError):
                gate.require_runtime_compatible_path(PureWindowsPath("F:/owned" + chr(code) + "/node.exe"))

    def test_lone_surrogates_are_rejected(self):
        for code in (0xD800, 0xDBFF, 0xDC00, 0xDFFF):
            with self.subTest(code=code), self.assertRaises(gate.release.VerificationError):
                gate.require_runtime_compatible_path(PureWindowsPath("F:/owned" + chr(code) + "/node.exe"))


def bad_runtime_path_case(index, path):
    def test(self):
        with self.assertRaises(gate.release.VerificationError):
            gate.require_runtime_compatible_path(PureWindowsPath(path))
    setattr(RuntimePathPolicyTests, "test_reject_" + str(index), test)


for index, value in enumerate(["relative/node.exe", "//server/share/node.exe", "F:/../node.exe",
                              "F:/owned./node.exe", "F:/owned /node.exe", "F:/CON/node.exe",
                              "F:/PRN.txt/node.exe", "F:/AUX/node.exe", "F:/NUL/node.exe",
                              "F:/COM1/node.exe", "F:/LPT9.dat/node.exe", "F:/COM¹/node.exe",
                              "F:/owned:stream/node.exe", 'F:/quote"/node.exe', "F:/wild*/node.exe",
                              "F:/wild?/node.exe", "F:/pipe|/node.exe", "F:/less</node.exe",
                              "F:/tab\t/node.exe", "F:/delete\x7f/node.exe"]):
    bad_runtime_path_case(index, value)


class PublicationBoundaryTests(unittest.TestCase):
    def test_platform_rejected_without_rename(self):
        source, target = Path("/source"), Path("/target")
        with patch.object(gate.os, "name", "posix"), patch.object(gate.os, "rename") as rename:
            with self.assertRaises(gate.release.VerificationError):
                gate._rename_no_replace(source, target)
            rename.assert_not_called()

    def test_windows_uses_rename_not_replace(self):
        source, target = Path("/same/source"), Path("/same/target")
        with patch.object(gate.os, "name", "nt"), patch.object(gate.os, "rename") as rename, patch.object(gate.os, "replace") as replace:
            gate._rename_no_replace(source, target)
            rename.assert_called_once_with(source, target)
            replace.assert_not_called()

    def test_cross_parent_rejected(self):
        source, target = Path("/one/source"), Path("/two/target")
        with patch.object(gate.os, "rename") as rename:
            with self.assertRaises(gate.release.VerificationError):
                gate._rename_no_replace(source, target)
            rename.assert_not_called()

    def test_foreign_directory_not_moved(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            stage = root / "caller-directory"
            stage.mkdir()
            with patch.object(gate, "_rename_no_replace") as rename:
                with self.assertRaises(gate.release.VerificationError):
                    gate._publish(stage, root, root / gate.bundle_name())
                rename.assert_not_called()
                self.assertTrue(stage.is_dir())

    def test_target_outside_root_not_moved(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            stage = root / (gate.STAGING_PREFIX + "owned")
            stage.mkdir()
            with patch.object(gate, "_rename_no_replace") as rename:
                with self.assertRaises(gate.release.VerificationError):
                    gate._publish(stage, root, root.parent / gate.bundle_name())
                rename.assert_not_called()
                self.assertTrue(stage.is_dir())

    def test_expected_manifest_pins_exact_bundle(self):
        self.assertEqual(gate.bundle_name(), "node-otlp-v1-28ef62b770a5f5141585cd48d3e88236db768147bd351519e9e6b997a6518683")
        self.assertEqual(len(gate.manifest_bytes()), 776)
        self.assertEqual(set(gate.FILES), {"node.exe", "agent-otlp-node-worker.cjs", "SHASUMS256.txt", "SHASUMS256.txt.sig", "nodejs-keyring.kbx"})
        self.assertEqual(gate.WORKER_SHA256, "057a49546424fbffe1b05f4f79fb531d63e112739b02edce25ab287c6df3a4e4")
        self.assertEqual(gate.SIGNATURE_SHA256, "5a7fc9409213d5b08c232c683cae2c018b8985fecd4fdeed5c2314a1f902607b")

    def test_no_cli_pin_skip_or_overwrite_switches(self):
        for option in ("--skip-signature", "--sha256", "--force", "--replace", "--activate"):
            with contextlib.redirect_stderr(io.StringIO()), self.assertRaises(SystemExit) as error:
                gate.main([option])
            self.assertEqual(error.exception.code, 2)

    def test_cli_redacts_failure_and_never_emits_receipt(self):
        arguments = [arg for name in ("image", "worker", "manifest", "signature", "keyring", "gpgv", "scratch", "destination-root") for arg in ("--" + name, "synthetic")]
        for error in (OSError("private-path"), ValueError("private-key"), subprocess.TimeoutExpired("private-path", 30), gate.release.VerificationError("private-issuer")):
            out, err = io.StringIO(), io.StringIO()
            with patch.object(gate, "stage_bundle", side_effect=error), contextlib.redirect_stdout(out), contextlib.redirect_stderr(err):
                result = gate.main(arguments)
            self.assertEqual(result, 1)
            self.assertEqual(out.getvalue(), "")
            self.assertEqual(err.getvalue(), gate.REJECTION + "\n")

    def test_ci_discovers_module(self):
        root = Path(__file__).resolve().parents[3]
        workflow = (root / ".github/workflows/production-ci.yml").read_text(encoding="utf-8")
        self.assertIn('python3 -m unittest discover -s tools/ci/tests -p "test_*.py"', workflow)


class FilesystemAdmissionTests(unittest.TestCase):
    def check(self, drive=3, filesystem="NTFS", volume_ok=True, path=PureWindowsPath("F:/owned")):
        def info(*args):
            args[6].value = filesystem
            return volume_ok
        kernel = SimpleNamespace(GetDriveTypeW=Mock(return_value=drive), GetVolumeInformationW=Mock(side_effect=info))
        with patch.object(gate.os, "name", "nt"), patch.object(gate.ctypes, "WinDLL", return_value=kernel, create=True):
            gate.require_fixed_ntfs(path)
        return kernel

    def test_fixed_ntfs(self):
        kernel = self.check()
        kernel.GetDriveTypeW.assert_called_once_with("F:\\")

    def test_volume_query_failure(self):
        with self.assertRaises(gate.release.VerificationError):
            self.check(volume_ok=False)

    def test_unc_rejected(self):
        with self.assertRaises(gate.release.VerificationError):
            self.check(path=PureWindowsPath("//server/share/owned"))


def filesystem_case(value):
    def test(self):
        with self.assertRaises(gate.release.VerificationError):
            self.check(filesystem=value)
    setattr(FilesystemAdmissionTests, "test_reject_fs_" + value, test)


for fs in ("FAT32", "exFAT", "ReFS", "ntfs", "unknown"):
    filesystem_case(fs)


def drive_case(value):
    def test(self):
        with self.assertRaises(gate.release.VerificationError):
            self.check(drive=value)
    setattr(FilesystemAdmissionTests, "test_reject_drive_" + str(value), test)


for kind in (0, 1, 2, 4, 5, 6):
    drive_case(kind)


if __name__ == "__main__":
    unittest.main()
