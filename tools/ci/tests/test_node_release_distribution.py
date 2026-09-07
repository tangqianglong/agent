from __future__ import annotations

import contextlib
import io
import os
from pathlib import Path
import subprocess
import tempfile
import unittest
from unittest.mock import patch
from types import SimpleNamespace

from tools.ci import validate_node_release_distribution as gate

FPR = gate.SIGNER
GOOD = (f"[GNUPG:] NEWSIG\n[GNUPG:] KEY_CONSIDERED {FPR} 0\n"
        f"[GNUPG:] SIG_ID synthetic 2026-08-26 {gate.SIGNATURE_TIME}\n"
        f"[GNUPG:] GOODSIG {FPR[-16:]} Synthetic User\n"
        f"[GNUPG:] VALIDSIG {FPR} 2026-08-26 {gate.SIGNATURE_TIME} 0 4 0 22 8 00 {FPR}\n").encode()
MANIFEST = f"{gate.IMAGE_SHA256}  {gate.ARTIFACT}\n".encode()
NOW = gate.SIGNATURE_TIME + 86400


class SignatureStatusTests(unittest.TestCase):
    def test_valid_exact_primary(self):
        result = gate.signature_status(GOOD, 0, now=NOW)
        self.assertEqual(result["primaryFingerprint"], FPR)
        self.assertEqual(result["signerFingerprint"], FPR)
        self.assertEqual(result["digestAlgorithm"], 8)

    def test_nonzero_exit_even_with_validsig(self):
        with self.assertRaises(gate.VerificationError):
            gate.signature_status(GOOD, 2, now=NOW)

    def test_reject_future_signature(self):
        with self.assertRaises(gate.VerificationError):
            gate.signature_status(GOOD, 0, now=gate.SIGNATURE_TIME - 1)

    def test_unexpired_signature(self):
        value = GOOD.replace(b" 0 4 0 22", f" {NOW + 1} 4 0 22".encode())
        self.assertEqual(gate.signature_status(value, 0, now=NOW)["primaryFingerprint"], FPR)


def status_case(name, transform):
    def test(self):
        with self.assertRaises(gate.VerificationError):
            gate.signature_status(transform(GOOD), 0, now=NOW)
    setattr(SignatureStatusTests, "test_reject_" + name, test)


for name, transform in {
    "empty": lambda b: b"",
    "oversized": lambda b: b * (gate.MAX_STATUS // len(b) + 1),
    "invalid_utf8": lambda b: b + b"\xff",
    "nul": lambda b: b + b"\x00",
    "vertical_tab_record_separator": lambda b: b.replace(b"\n", b"\x0b") + b"\n",
    "bare_carriage_return_record_separator": lambda b: b.replace(b"\n", b"\r") + b"\n",
    "no_final_newline": lambda b: b[:-1],
    "newsig_extra_token": lambda b: b.replace(b"NEWSIG", b"NEWSIG extra"),
    "unsigned_stdout_text": lambda b: b + b"Good signature!\n",
    "missing_newsig": lambda b: b.replace(b"[GNUPG:] NEWSIG\n", b""),
    "missing_goodsig": lambda b: b"\n".join(x for x in b.split(b"\n") if b" GOODSIG " not in x),
    "missing_validsig": lambda b: b"\n".join(x for x in b.split(b"\n") if b" VALIDSIG " not in x),
    "multiple_signatures": lambda b: b + b,
    "duplicate_validsig": lambda b: b + b.splitlines()[-1] + b"\n",
    "wrong_signer": lambda b: b.replace(FPR.encode(), b"A" * 40),
    "wrong_primary": lambda b: b[:-41] + b"A" * 40 + b"\n",
    "unapproved_subkey": lambda b: b.replace(b"VALIDSIG " + FPR.encode(), b"VALIDSIG " + b"B" * 40),
    "missing_primary": lambda b: b[:-42] + b"\n",
    "wrong_keyid": lambda b: b.replace(b"GOODSIG " + FPR[-16:].encode(), b"GOODSIG " + b"A" * 16),
    "wrong_timestamp": lambda b: b.replace(str(gate.SIGNATURE_TIME).encode(), b"1787754335"),
    "wrong_date": lambda b: b.replace(b"2026-08-26", b"2026-08-25"),
    "expired": lambda b: b.replace(b" 0 4 0 22", f" {NOW} 4 0 22".encode()),
    "negative_expiry": lambda b: b.replace(b" 0 4 0 22", b" -1 4 0 22"),
    "weak_hash": lambda b: b.replace(b" 22 8 00 ", b" 22 2 00 "),
    "wrong_algorithm": lambda b: b.replace(b" 22 8 00 ", b" 1 8 00 "),
    "wrong_sig_class": lambda b: b.replace(b" 22 8 00 ", b" 22 8 01 "),
    "wrong_version": lambda b: b.replace(b" 0 4 0 22", b" 0 3 0 22"),
    "missing_fields": lambda b: b.replace(b" 0 4 0 22", b" 0 4 22"),
    "unexpected_considered_key": lambda b: b.replace(b"KEY_CONSIDERED " + FPR.encode(), b"KEY_CONSIDERED " + b"A" * 40),
    "bad_considered_flags": lambda b: b.replace(FPR.encode() + b" 0\n", FPR.encode() + b" 1\n"),
}.items():
    status_case(name, transform)
for rejected in ("BADSIG", "ERRSIG", "NO_PUBKEY", "EXPSIG", "EXPKEYSIG", "REVKEYSIG",
                 "KEYEXPIRED", "SIGEXPIRED", "FAILURE", "ERROR", "NODATA", "PLAINTEXT", "UNKNOWN"):
    status_case(rejected.lower(), lambda b, status=rejected: b + f"[GNUPG:] {status} synthetic\n".encode())


class ManifestTests(unittest.TestCase):
    def test_exact_artifact(self):
        self.assertEqual(gate.parse_manifest(MANIFEST), {gate.ARTIFACT: gate.IMAGE_SHA256})

    def test_additional_well_formed_entries(self):
        data = MANIFEST + b"a" * 64 + b"  node-v24.20.0-linux-x64.tar.xz\n"
        self.assertEqual(len(gate.parse_manifest(data)), 2)


def manifest_case(name, data):
    def test(self):
        with self.assertRaises(gate.VerificationError):
            gate.parse_manifest(data)
    setattr(ManifestTests, "test_reject_" + name, test)


for name, data in {
    "empty": b"", "no_final_newline": MANIFEST[:-1], "duplicate": MANIFEST * 2,
    "case_collision": MANIFEST + MANIFEST.replace(b"win-x64", b"WIN-X64"),
    "missing_artifact": MANIFEST.replace(b"node.exe", b"node.lib"),
    "wrong_digest": MANIFEST.replace(gate.IMAGE_SHA256.encode(), b"a" * 64),
    "uppercase_hash": MANIFEST.replace(gate.IMAGE_SHA256.encode(), gate.IMAGE_SHA256.upper().encode()),
    "bom": b"\xef\xbb\xbf" + MANIFEST, "crlf": MANIFEST.replace(b"\n", b"\r\n"),
    "blank_line": MANIFEST + b"\n", "comment": MANIFEST + b"# comment\n",
    "unicode": MANIFEST + b"\xff", "tab_separator": MANIFEST.replace(b"  ", b"\t"),
    "star_separator": MANIFEST.replace(b"  ", b" *"), "single_space": MANIFEST.replace(b"  ", b" "),
    "suffix_injection": MANIFEST.replace(b"node.exe", b"node.exe other"),
    "oversized": MANIFEST * (gate.MAX_METADATA // len(MANIFEST) + 1),
}.items():
    manifest_case(name, data)
for name in ("../node", "win-x64/../node", "win-x64//node", "win-x64/./node", "win-x64/node.",
             "/absolute", "C:/absolute", "win-x64\\node", "win-x64/node:stream"):
    manifest_case("unsafe_path_" + str(len(ManifestTests.__dict__)), MANIFEST + b"a" * 64 + b"  " + name.encode() + b"\n")


class DistributionTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory(prefix="node-release-tests-")
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name).resolve()
        self.args = {}
        for name, content in (("image", b"runtime"), ("manifest", MANIFEST), ("signature", b"signature"),
                              ("keyring", b"keyring"), ("gpgv", b"trusted-tool")):
            path = self.root / name
            path.write_bytes(content)
            self.args[name] = path
        self.args["scratch"] = self.root
        self.stack = contextlib.ExitStack()
        self.addCleanup(self.stack.close)
        # Only synthetic tests change pins; the real CLI has no pin/skip override.
        for key, value in (("IMAGE_SIZE", 7), ("IMAGE_SHA256", gate.digest(b"runtime")),
                           ("MANIFEST_SHA256", gate.digest(MANIFEST)), ("KEYRING_SHA256", gate.digest(b"keyring"))):
            self.stack.enter_context(patch.object(gate, key, value))
        manifest = f"{gate.IMAGE_SHA256}  {gate.ARTIFACT}\n".encode()
        self.args["manifest"].write_bytes(manifest)
        self.stack.enter_context(patch.object(gate, "MANIFEST_SHA256", gate.digest(manifest)))
        self.run = self.stack.enter_context(patch.object(gate, "run_gpgv", return_value=subprocess.CompletedProcess([], 0, GOOD, b"")))

    def test_success_does_not_claim_production_or_install(self):
        result = gate.verify_distribution(**self.args)
        self.assertEqual(result["status"], "verified")
        self.assertFalse(result["productionAccepted"])
        self.assertEqual(result["imageBytes"], 7)
        evidence = Path(result["evidenceDirectory"])
        self.assertEqual(evidence.parent, self.root)
        self.assertEqual((evidence / "SHASUMS256.txt").read_bytes(), self.args["manifest"].read_bytes())
        self.assertEqual((evidence / "gpgv-status.txt").read_bytes(), GOOD)
        self.assertEqual(len(list(self.root.glob("node-release-*"))), 1)

    def test_wrong_keyring_never_invokes_gpg(self):
        self.args["keyring"].write_bytes(b"unapproved-keyring")
        with self.assertRaises(gate.VerificationError):
            gate.verify_distribution(**self.args)
        self.run.assert_not_called()

    def test_changed_manifest_rejected_even_if_mock_gpg_accepts(self):
        self.args["manifest"].write_bytes(self.args["manifest"].read_bytes() + b"a" * 64 + b"  extra\n")
        with self.assertRaises(gate.VerificationError):
            gate.verify_distribution(**self.args)

    def test_runtime_digest_mismatch(self):
        self.args["image"].write_bytes(b"Runtime")
        with self.assertRaises(gate.VerificationError):
            gate.verify_distribution(**self.args)

    def test_runtime_size_mismatch(self):
        self.args["image"].write_bytes(b"run")
        with self.assertRaises(gate.VerificationError):
            gate.verify_distribution(**self.args)

    def test_runtime_oversized(self):
        self.args["image"].write_bytes(b"runtime+")
        with self.assertRaises(gate.VerificationError):
            gate.verify_distribution(**self.args)

    def test_failed_gpg_even_with_good_status(self):
        self.run.return_value = subprocess.CompletedProcess([], 1, GOOD, b"bad")
        with self.assertRaises(gate.VerificationError):
            gate.verify_distribution(**self.args)

    def test_no_machine_status_not_localized_good_message(self):
        self.run.return_value = subprocess.CompletedProcess([], 0, b"", b"Good signature")
        with self.assertRaises(gate.VerificationError):
            gate.verify_distribution(**self.args)

    def test_bounded_signature_before_gpg(self):
        self.args["signature"].write_bytes(b"x" * (gate.MAX_SIGNATURE + 1))
        with self.assertRaises(gate.VerificationError):
            gate.verify_distribution(**self.args)
        self.run.assert_not_called()

    def test_gpg_changed_during_verification(self):
        def change(*args):
            self.args["gpgv"].write_bytes(b"changed-tool")
            return subprocess.CompletedProcess([], 0, GOOD, b"")
        self.run.side_effect = change
        with self.assertRaises(gate.VerificationError):
            gate.verify_distribution(**self.args)

    def test_snapshot_changed_during_verification(self):
        def change(executable, work):
            (work / "SHASUMS256.txt").write_bytes(b"changed")
            return subprocess.CompletedProcess([], 0, GOOD, b"")
        self.run.side_effect = change
        with self.assertRaises(gate.VerificationError):
            gate.verify_distribution(**self.args)

    def test_original_metadata_not_reopened_for_verification(self):
        def change(*args):
            self.args["manifest"].write_bytes(b"changed-after-snapshot")
            return subprocess.CompletedProcess([], 0, GOOD, b"")
        self.run.side_effect = change
        receipt = gate.verify_distribution(**self.args)
        self.assertEqual(receipt["manifestSha256"], gate.MANIFEST_SHA256)
        self.assertEqual((Path(receipt["evidenceDirectory"]) / "SHASUMS256.txt").read_bytes(),
                         f"{gate.IMAGE_SHA256}  {gate.ARTIFACT}\n".encode())

    def test_hardlinked_input_rejected(self):
        alias = self.root / "alias"
        os.link(self.args["image"], alias)
        with self.assertRaises(gate.VerificationError):
            gate.verify_distribution(**self.args)

    def test_directory_input_rejected(self):
        self.args["signature"] = self.root
        with self.assertRaises(gate.VerificationError):
            gate.verify_distribution(**self.args)

    def test_relative_input_rejected(self):
        self.args["signature"] = Path("relative")
        with self.assertRaises(gate.VerificationError):
            gate.verify_distribution(**self.args)

    def test_reparse_detection_rejects_before_process(self):
        with patch.object(Path, "is_junction", return_value=True), self.assertRaises(gate.VerificationError):
            gate.verify_distribution(**self.args)
        self.run.assert_not_called()

    def test_path_traversal_rejected(self):
        self.args["scratch"] = self.root / ".." / self.root.name
        with self.assertRaises(gate.VerificationError):
            gate.verify_distribution(**self.args)

    def test_cli_failure_is_redacted_and_has_no_success_receipt(self):
        self.run.side_effect = subprocess.TimeoutExpired("synthetic-secret-do-not-echo", 30)
        args = [value for k, v in self.args.items() for value in ("--" + k, str(v))]
        out, err = io.StringIO(), io.StringIO()
        with contextlib.redirect_stdout(out), contextlib.redirect_stderr(err):
            self.assertEqual(gate.main(args), 1)
        self.assertEqual(out.getvalue(), "")
        self.assertEqual(err.getvalue(), gate.REJECTION + "\n")


class FileObservationTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory(prefix="node-observation-tests-")
        self.addCleanup(self.temp.cleanup)
        self.path = Path(self.temp.name).resolve() / "data"
        self.path.write_bytes(b"synthetic")
        info = self.path.lstat()
        self.values = {name: getattr(info, name) for name in
                       ("st_dev", "st_ino", "st_mode", "st_nlink", "st_size", "st_mtime_ns", "st_ctime_ns")}

    def test_cross_api_ctime_semantics_do_not_false_reject_stable_file(self):
        fd_info = SimpleNamespace(**(self.values | {"st_ctime_ns": self.values["st_ctime_ns"] + 100}))
        with patch.object(gate.sys, "platform", "win32"), patch.object(gate.os, "fstat", return_value=fd_info):
            checksum, size, content = gate.file_digest(self.path, 20, snapshot=True)
        self.assertEqual((checksum, size, content), (gate.digest(b"synthetic"), 9, b"synthetic"))

    def test_windows_executable_mode_is_name_derived_only(self):
        path_info = SimpleNamespace(**(self.values | {"st_mode": 0o100777, "st_ctime_ns": 10}))
        fd_info = SimpleNamespace(**(self.values | {"st_mode": 0o100666, "st_ctime_ns": 20}))
        with patch.object(gate.sys, "platform", "win32"):
            self.assertEqual(gate.cross_api_identity(path_info), gate.cross_api_identity(fd_info))
        with patch.object(gate.sys, "platform", "linux"):
            self.assertNotEqual(gate.cross_api_identity(path_info), gate.cross_api_identity(fd_info))

    def test_non_windows_ctime_not_normalized(self):
        first = SimpleNamespace(**self.values)
        second = SimpleNamespace(**(self.values | {"st_ctime_ns": self.values["st_ctime_ns"] + 1}))
        with patch.object(gate.sys, "platform", "linux"):
            self.assertNotEqual(gate.cross_api_identity(first), gate.cross_api_identity(second))

    def test_windows_cross_api_file_type_not_normalized(self):
        first = SimpleNamespace(**(self.values | {"st_mode": 0o100666}))
        second = SimpleNamespace(**(self.values | {"st_mode": 0o040666}))
        with patch.object(gate.sys, "platform", "win32"):
            self.assertNotEqual(gate.cross_api_identity(first), gate.cross_api_identity(second))

    def test_actual_exe_suffix_stat_difference(self):
        path = self.path.parent / "synthetic.exe"
        path.write_bytes(b"synthetic")
        self.assertEqual(gate.file_digest(path, 9)[:2], (gate.digest(b"synthetic"), 9))

    def test_descriptor_ctime_change_during_read_still_rejected(self):
        before = SimpleNamespace(**self.values)
        after = SimpleNamespace(**(self.values | {"st_ctime_ns": self.values["st_ctime_ns"] + 100}))
        with patch.object(gate.os, "fstat", side_effect=[before, after]), self.assertRaises(gate.VerificationError):
            gate.file_digest(self.path, 20)

    def test_path_ctime_change_during_read_still_rejected(self):
        original = gate.checked_path
        calls = 0
        def change_on_final_check(path, **kwargs):
            nonlocal calls
            calls += 1
            if calls == 2:
                self.values["st_ctime_ns"] += 100
            return original(path, **kwargs)
        actual_lstat = Path.lstat
        def stat_result(path, *args, **kwargs):
            if path == self.path:
                return SimpleNamespace(**self.values)
            return actual_lstat(path, *args, **kwargs)
        with patch.object(gate, "checked_path", side_effect=change_on_final_check), \
                patch.object(Path, "lstat", stat_result), self.assertRaises(gate.VerificationError):
            gate.file_digest(self.path, 20)

    def test_repeated_real_create_and_hash_keeps_checks(self):
        for number in range(100):
            path = self.path.parent / str(number)
            path.write_bytes(b"synthetic")
            self.assertEqual(gate.file_digest(path, 9)[:2], (gate.digest(b"synthetic"), 9))


def changed_identity_case(field):
    def test(self):
        changed = self.values[field] ^ 0o200 if field == "st_mode" else self.values[field] + 1
        value = SimpleNamespace(**(self.values | {field: changed}))
        with patch.object(gate.os, "fstat", return_value=value), self.assertRaises(gate.VerificationError):
            gate.file_digest(self.path, 20)
    setattr(FileObservationTests, "test_cross_api_" + field + "_mismatch_rejected", test)


for field in ("st_dev", "st_ino", "st_mode", "st_nlink", "st_size", "st_mtime_ns"):
    changed_identity_case(field)


class CommandTests(unittest.TestCase):
    def test_private_homedir_relative_snapshots_no_shell_or_key_discovery(self):
        with tempfile.TemporaryDirectory() as root, patch.object(gate, "run_bounded") as run:
            executable, work = Path(root) / "trusted-gpgv", Path(root)
            with patch.dict(os.environ, {"GNUPGHOME": "private-user-keys", "GPG_TTY": "bad", "PATH": "bad", "NODE_OPTIONS": "bad"}):
                gate.run_gpgv(executable, work)
            args, kwargs = run.call_args
            self.assertEqual(args[0], [str(executable), "--homedir", ".", "--keyring", "./keyring.kbx",
                                      "--status-fd", "1", "--", "release.sig", "SHASUMS256.txt"])
            self.assertEqual(kwargs["cwd"], work)
            self.assertEqual(kwargs["env"]["GNUPGHOME"], str(work))
            for forbidden in ("PATH", "GPG_TTY", "NODE_OPTIONS"):
                self.assertNotIn(forbidden, kwargs["env"])
            self.assertNotIn("shell", kwargs)
            self.assertEqual(kwargs["timeout"], 30)
            self.assertEqual(kwargs["maximum"], gate.MAX_STATUS)

    def test_exact_reviewed_trust_anchors(self):
        self.assertEqual(gate.RELEASE, "v24.20.0")
        self.assertEqual(gate.ARTIFACT, "win-x64/node.exe")
        self.assertEqual(gate.IMAGE_SIZE, 93381448)
        self.assertEqual(gate.IMAGE_SHA256, "5c976096e04e5c2c1f091938926234cc9fbebfe9787ddd149351b3b0ecc707b5")
        self.assertEqual(gate.MANIFEST_SHA256, "c614a913a302d35d1c3a1348d07d84c52e28dceb0b97fd91e4ade05906ca2bd7")
        self.assertEqual(gate.KEYRING_SHA256, "2733c3959ac2843194801dd7a17162439a996a1471e007624c27f2dda30206a6")
        self.assertEqual(gate.KEYRING_COMMIT, "5b7f55f4a7e35d1176d27a6b81b0c3c3b794216b")
        self.assertEqual(gate.SIGNER, "5BE8A3F6C8A5C01D106C0AD820B1A390B168D356")
        self.assertEqual(gate.SIGNATURE_TIME, 1787754336)

    def test_reviewed_pins_are_not_cli_overrides(self):
        with contextlib.redirect_stderr(io.StringIO()), self.assertRaises(SystemExit) as error:
            gate.main(["--skip-signature"])
        self.assertEqual(error.exception.code, 2)

    def test_production_ci_discovers_this_test_module(self):
        root = Path(__file__).resolve().parents[3]
        workflow = (root / ".github/workflows/production-ci.yml").read_text(encoding="utf-8")
        self.assertIn('python3 -m unittest discover -s tools/ci/tests -p "test_*.py"', workflow)


if __name__ == "__main__":
    unittest.main()
