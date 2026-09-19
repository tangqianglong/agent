"""Read-only bootstrap prerequisite contracts; no fixture files or live native calls."""
import contextlib
import ctypes
import importlib
import io
import json
import unittest
from unittest import mock


class LocalRuntimeAdmissionTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.m = importlib.import_module("tools.ci.local_runtime_admission")

    def setUp(self):
        self.api = mock.Mock(spec=["drive_type", "device", "attributes", "volume", "space", "memory"])
        self.api.drive_type.return_value = 3
        self.api.device.return_value = r"\Device\HarddiskVolume7"
        self.api.attributes.side_effect = lambda path: 16 if path == "F:\\" else None
        self.api.volume.return_value = ("NTFS", 8, 1234)
        self.api.space.return_value = (100 * 1024**3, 200 * 1024**3, 140 * 1024**3)
        self.api.memory.return_value = (32 * 1024**3, 16 * 1024**3)

    def check(self, clock=None):
        return self.m._inspect(self.api, clock=clock or (lambda: 0.0))

    def test_fixed_scope_and_exact_proposed_thresholds(self):
        self.assertEqual(r"F:\kakou-agent-runtime", self.m.RUNTIME_ROOT)
        self.assertEqual("F:\\", self.m.VOLUME_ROOT)
        self.assertEqual(47_244_640_256, self.m.RUNTIME_BUDGET_BYTES)
        self.assertEqual(42_949_672_960, self.m.RUNTIME_STOP_BYTES)
        self.assertEqual(60_129_542_144, self.m.MIN_DISK_AVAILABLE_BYTES)
        self.assertEqual(12_884_901_888, self.m.MIN_PHYSICAL_AVAILABLE_BYTES)

    def test_good_snapshot_is_observation_not_bootstrap_permission(self):
        result = self.check()
        self.assertEqual("readonly-prerequisites-passed", result["status"])
        self.assertIs(False, result["bootstrapAuthorized"])
        self.assertIs(False, result["resourcesReserved"])
        self.assertIs(False, result["filesystemWriteSafetyVerified"])
        self.assertEqual(100 * 1024**3, result["freeBytesAvailableToCaller"])
        self.assertEqual(140 * 1024**3, result["freeBytesOnVolume"])
        self.assertEqual(16 * 1024**3, result["availablePhysicalBytes"])
        self.assertEqual([mock.call("F:\\"), mock.call(r"F:\kakou-agent-runtime")] * 2,
                         self.api.attributes.call_args_list)
        self.assertEqual([mock.call("F:")] * 2, self.api.device.call_args_list)
        self.api.space.assert_called_once_with("F:\\")
        self.api.memory.assert_called_once_with()

    def test_nonfixed_unknown_or_malformed_drive_fails_before_other_reads(self):
        for drive_type in (0, 1, 2, 4, 5, 6, True, "3", None):
            with self.subTest(drive_type=drive_type):
                self.api.reset_mock()
                self.api.drive_type.return_value = drive_type
                with self.assertRaises(self.m.AdmissionError):
                    self.check()
                self.api.device.assert_not_called()
                self.api.attributes.assert_not_called()

    def test_alias_network_or_unknown_device_is_not_followed(self):
        for device in (r"\??\C:\other", r"\Device\Mup\server\share", r"\Device\HarddiskVolume7\x",
                       r"\Device\HarddiskVolume0", "", None):
            with self.subTest(device=device):
                self.api.reset_mock()
                self.api.device.return_value = device
                with self.assertRaises(self.m.AdmissionError):
                    self.check()
                self.api.attributes.assert_not_called()
                self.api.volume.assert_not_called()

    def test_parent_must_be_real_directory_without_reparse(self):
        for attrs in (None, 0, 1024, 16 | 1024, True, "16", -1, 2**32):
            with self.subTest(attrs=attrs):
                self.api.reset_mock()
                self.api.attributes.side_effect = None
                self.api.attributes.return_value = attrs
                with self.assertRaises(self.m.AdmissionError):
                    self.check()
                self.api.attributes.assert_called_once_with("F:\\")
                self.api.volume.assert_not_called()

    def test_existing_target_even_empty_or_link_is_not_inspected_or_adopted(self):
        for attrs in (0, 16, 16 | 1024):
            with self.subTest(attrs=attrs):
                self.api.reset_mock()
                self.api.attributes.side_effect = lambda path: 16 if path == "F:\\" else attrs
                with self.assertRaisesRegex(self.m.AdmissionError, "already exists"):
                    self.check()
                self.api.space.assert_not_called()
                self.assertEqual([mock.call("F:\\"), mock.call(r"F:\kakou-agent-runtime")],
                                 self.api.attributes.call_args_list)

    def test_ntfs_persistent_acl_and_writable_volume_are_required(self):
        for metadata in (("ReFS", 8, 1), ("NTFS", 0, 1), ("NTFS", 8 | 0x80000, 1),
                         ("NTFS", True, 1), ("NTFS", 8, -1), ("NTFS", 8, 2**32)):
            with self.subTest(metadata=metadata):
                self.api.volume.return_value = metadata
                with self.assertRaises(self.m.AdmissionError):
                    self.check()

    def test_all_native_read_errors_fail_without_retry_or_fallback(self):
        for name in ("drive_type", "device", "attributes", "volume", "space", "memory"):
            with self.subTest(name=name):
                self.setUp()
                method = getattr(self.api, name)
                method.side_effect = self.m.AdmissionError("native access denied (winerror=5)")
                with self.assertRaisesRegex(self.m.AdmissionError, "winerror=5"):
                    self.check()
                self.assertEqual(1, method.call_count)

    def test_caller_quota_not_whole_volume_free_space_controls_admission(self):
        minimum = self.m.MIN_DISK_AVAILABLE_BYTES
        self.api.space.return_value = (minimum - 1, 200 * 1024**3, 140 * 1024**3)
        with self.assertRaisesRegex(self.m.AdmissionError, "disk"):
            self.check()
        self.api.space.return_value = (minimum, minimum, 140 * 1024**3)
        self.assertEqual(minimum, self.check()["freeBytesAvailableToCaller"])

    def test_ram_uses_available_physical_bytes_at_exact_threshold(self):
        minimum = self.m.MIN_PHYSICAL_AVAILABLE_BYTES
        self.api.memory.return_value = (32 * 1024**3, minimum - 1)
        with self.assertRaisesRegex(self.m.AdmissionError, "physical"):
            self.check()
        self.api.memory.return_value = (32 * 1024**3, minimum)
        self.assertEqual(minimum, self.check()["availablePhysicalBytes"])

    def test_invalid_or_inconsistent_resource_numbers_are_rejected(self):
        for value in (-1, True, 0.5, "100", None, 2**64):
            with self.subTest(value=value):
                self.api.space.return_value = (value, 200 * 1024**3, 140 * 1024**3)
                with self.assertRaises(self.m.AdmissionError):
                    self.check()
        self.api.space.return_value = (200 * 1024**3, 100 * 1024**3, 300 * 1024**3)
        with self.assertRaises(self.m.AdmissionError):
            self.check()
        self.setUp()
        self.api.space.return_value = (100 * 1024**3, 200 * 1024**3, 99 * 1024**3)
        with self.assertRaises(self.m.AdmissionError):
            self.check()
        self.setUp()
        self.api.memory.return_value = (12 * 1024**3, 16 * 1024**3)
        with self.assertRaises(self.m.AdmissionError):
            self.check()

    def test_identity_drift_or_target_appearance_during_observation_rejected(self):
        for name, results in (("device", [r"\Device\HarddiskVolume7", r"\Device\HarddiskVolume8"]),
                              ("volume", [("NTFS", 8, 1234), ("NTFS", 8, 1235)]),
                              ("attributes", [16, None, 16, 16])):
            with self.subTest(name=name):
                self.setUp()
                getattr(self.api, name).side_effect = results
                with self.assertRaises(self.m.AdmissionError):
                    self.check()

    def test_slow_invalid_or_backwards_observation_is_not_accepted(self):
        for times in ([0, 5.001], [1, 0], [0, float("nan")], [0, float("inf")]):
            with self.subTest(times=times):
                with self.assertRaises(self.m.AdmissionError):
                    self.check(clock=mock.Mock(side_effect=times))

    def test_cli_rejects_any_path_or_mode_arguments_before_native_calls(self):
        for argv in ([r"C:\other"], ["--create"], ["--root", r"F:\kakou-agent-runtime"]):
            with self.subTest(argv=argv), mock.patch.object(self.m, "capture_prerequisites") as capture, \
                 contextlib.redirect_stdout(io.StringIO()) as out:
                self.assertEqual(2, self.m.main(argv))
                self.assertEqual("readonly-prerequisites-failed", json.loads(out.getvalue())["status"])
                capture.assert_not_called()

    def test_cli_success_and_failure_are_unambiguous_json(self):
        with mock.patch.object(self.m, "capture_prerequisites", return_value=self.check()), \
             contextlib.redirect_stdout(io.StringIO()) as out:
            self.assertEqual(0, self.m.main([]))
            self.assertIs(False, json.loads(out.getvalue())["bootstrapAuthorized"])
        with mock.patch.object(self.m, "capture_prerequisites", side_effect=self.m.AdmissionError("denied")), \
             contextlib.redirect_stdout(io.StringIO()) as out:
            self.assertEqual(1, self.m.main([]))
            self.assertEqual("readonly-prerequisites-failed", json.loads(out.getvalue())["status"])

    def native(self):
        # All bindings are replaced before construction, including on Windows.
        dll = mock.Mock()
        with mock.patch.object(self.m.sys, "platform", "win32"), \
             mock.patch.object(ctypes, "WinDLL", return_value=dll, create=True) as loader:
            api = self.m._WindowsReadOnly()
            loader.assert_called_once_with("kernel32", use_last_error=True)
        return api, dll

    def test_native_adapter_has_only_six_readonly_bindings_and_correct_widths(self):
        api, dll = self.native()
        self.assertEqual({"GetDriveTypeW", "QueryDosDeviceW", "GetFileAttributesW", "GetVolumeInformationW",
                          "GetDiskFreeSpaceExW", "GlobalMemoryStatusEx"}, set(dll._mock_children))
        self.assertEqual(64, ctypes.sizeof(self.m._MemoryStatus))
        self.assertEqual(4, ctypes.sizeof(dll.GetFileAttributesW.restype))
        self.assertEqual(4, ctypes.sizeof(dll.GetDriveTypeW.restype))
        self.assertEqual(8, ctypes.sizeof(dll.GetDiskFreeSpaceExW.argtypes[1]._type_))

    def test_native_attribute_error2_only_means_absent(self):
        api, dll = self.native()
        dll.GetFileAttributesW.return_value = 0xffffffff
        for code in (2, 3, 5, 32):
            with self.subTest(code=code), mock.patch.object(ctypes, "get_last_error", return_value=code, create=True):
                if code == 2:
                    self.assertIsNone(api.attributes(self.m.RUNTIME_ROOT))
                else:
                    with self.assertRaisesRegex(self.m.AdmissionError, f"winerror={code}"):
                        api.attributes(self.m.RUNTIME_ROOT)
        self.assertEqual(4, dll.GetFileAttributesW.call_count)

    def test_native_device_multisz_is_bounded_and_uses_current_mapping(self):
        api, dll = self.native()
        def response(text):
            def call(device, buffer, size):
                self.assertEqual("F:", device)
                self.assertEqual(4096, size)
                for i, char in enumerate(text):
                    buffer[i] = char
                return len(text)
            return call
        dll.QueryDosDeviceW.side_effect = response("\\Device\\HarddiskVolume7\0\\Device\\HarddiskVolume3\0\0")
        self.assertEqual(r"\Device\HarddiskVolume7", api.device("F:"))
        for text in ("", "unterminated", "one\0", "\0\0", "\0invalid\0\0"):
            with self.subTest(text=text), mock.patch.object(ctypes, "get_last_error", return_value=122, create=True):
                dll.QueryDosDeviceW.side_effect = response(text)
                with self.assertRaises(self.m.AdmissionError):
                    api.device("F:")

    def test_native_buffer_results_and_failures_without_real_system_calls(self):
        api, dll = self.native()
        def disk(path, free, total, total_free):
            self.assertEqual("F:\\", path)
            free._obj.value, total._obj.value, total_free._obj.value = 2**36, 2**39, 2**37
            return 1
        dll.GetDiskFreeSpaceExW.side_effect = disk
        self.assertEqual((2**36, 2**39, 2**37), api.space("F:\\"))
        def memory(pointer):
            self.assertEqual(64, pointer._obj.dwLength)
            pointer._obj.ullTotalPhys, pointer._obj.ullAvailPhys = 2**35, 2**34
            return 1
        dll.GlobalMemoryStatusEx.side_effect = memory
        self.assertEqual((2**35, 2**34), api.memory())
        def volume(path, name, name_size, serial, component, flags, fs, fs_size):
            self.assertEqual("F:\\", path)
            self.assertIsNone(name)
            serial._obj.value, flags._obj.value, fs.value = 1234, 8, "NTFS"
            return 1
        dll.GetVolumeInformationW.side_effect = volume
        self.assertEqual(("NTFS", 8, 1234), api.volume("F:\\"))
        for native, method, args in (("GetDiskFreeSpaceExW", "space", ("F:\\",)),
                                     ("GlobalMemoryStatusEx", "memory", ()),
                                     ("GetVolumeInformationW", "volume", ("F:\\",))):
            with self.subTest(native=native), mock.patch.object(ctypes, "get_last_error", return_value=5, create=True):
                getattr(dll, native).side_effect = None
                getattr(dll, native).return_value = 0
                with self.assertRaisesRegex(self.m.AdmissionError, "winerror=5"):
                    getattr(api, method)(*args)

    def test_nonwindows_and_import_never_query_native_system(self):
        with mock.patch.object(self.m.sys, "platform", "linux"), \
             mock.patch.object(ctypes, "WinDLL", create=True) as loader:
            with self.assertRaises(self.m.AdmissionError):
                self.m.capture_prerequisites()
            loader.assert_not_called()
        with mock.patch.object(ctypes, "WinDLL", create=True) as loader:
            importlib.reload(self.m)
            loader.assert_not_called()


if __name__ == "__main__":
    unittest.main()
