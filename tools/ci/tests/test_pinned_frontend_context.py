from __future__ import annotations

import gzip
import hashlib
import io
import json
from pathlib import Path
import unittest
import tarfile
from unittest.mock import patch

from tools.ci import pinned_frontend_context as frontend

ROOT = Path(__file__).resolve().parents[3]


def encode(value):
    return json.dumps(value, separators=(",", ":")).encode()


def desc(raw, media_type):
    return {"mediaType": media_type, "digest": "sha256:" + hashlib.sha256(raw).hexdigest(), "size": len(raw)}


def fixture(change=None):
    raw = b"opaque test layer; this verifier never extracts archives\n"
    blob = gzip.compress(raw, mtime=0)
    config = {"os": "linux", "architecture": "amd64", "rootfs": {
        "type": "layers", "diff_ids": ["sha256:" + hashlib.sha256(raw).hexdigest()]}}
    manifest = {"schemaVersion": 2, "mediaType": "application/vnd.oci.image.manifest.v1+json"}
    index = {"schemaVersion": 2, "mediaType": "application/vnd.oci.image.index.v1+json"}
    state = {"blob": blob, "config": config, "manifest": manifest, "index": index}
    if change:
        change(state)
    config_raw = encode(config)
    manifest.setdefault("config", desc(config_raw, "application/vnd.oci.image.config.v1+json"))
    manifest.setdefault("layers", [desc(state["blob"], "application/vnd.oci.image.layer.v1.tar+gzip")])
    manifest_raw = encode(manifest)
    platform = desc(manifest_raw, manifest["mediaType"])
    platform["platform"] = {"architecture": "amd64", "os": "linux"}
    index.setdefault("manifests", [platform])
    if state.get("duplicate_platform"):
        index["manifests"].append(platform.copy())
    index_raw = state.get("index_raw", encode(index))
    data = {"sha256:" + hashlib.sha256(b).hexdigest(): b for b in
            [state["blob"], config_raw, manifest_raw, index_raw]}
    reference = "docker/dockerfile:1.7.1@sha256:" + hashlib.sha256(index_raw).hexdigest()
    return reference, data, state


class PinnedFrontendContextTests(unittest.TestCase):
    def prepare(self, change=None):
        ref, data, _ = fixture(change)
        return frontend.prepare(ref, lambda d, cap: data[d], lambda d, cap: data[d])

    def test_repository_has_identical_exact_frontend_pins(self):
        self.assertIn("@sha256:", frontend.repository_reference(ROOT))

    def test_retains_original_index_and_verified_blobs(self):
        ref, data, _ = fixture()
        layout = frontend.prepare(ref, lambda d, cap: data[d], lambda d, cap: data[d])
        self.assertEqual(layout.reference, ref)
        self.assertEqual(layout.files["index.json"], data[layout.index_digest])
        self.assertEqual(len(layout.files), 6)
        self.assertEqual(layout.files["oci-layout"], b'{"imageLayoutVersion":"1.0.0"}\n')
        for name, value in layout.files.items():
            if name.startswith("blobs/"):
                self.assertEqual(name.rsplit("/", 1)[1], hashlib.sha256(value).hexdigest())

    def test_no_tag_only_other_repository_or_noncanonical_pin(self):
        for ref in ["docker/dockerfile:1.7.1", "example/frontend@sha256:" + "a" * 64,
                    "docker/dockerfile:1.7.1@sha256:" + "A" * 64]:
            with self.subTest(ref=ref), self.assertRaisesRegex(ValueError, "exact frontend pin"):
                frontend.prepare(ref, lambda *_: self.fail("network must not be invoked"), lambda *_: b"")

    def test_rejects_mutated_content_at_every_link(self):
        ref, data, _ = fixture()
        for target in data:
            def read(digest, cap):
                return data[digest] + b" " if digest == target else data[digest]
            with self.subTest(target=target), self.assertRaisesRegex(ValueError, "size mismatch|digest mismatch"):
                frontend.prepare(ref, read, read)

    def test_rejects_ambiguous_platform(self):
        with self.assertRaisesRegex(ValueError, "unambiguous"):
            self.prepare(lambda s: s.update(duplicate_platform=True))

    def test_rejects_missing_platform(self):
        with self.assertRaisesRegex(ValueError, "unambiguous"):
            self.prepare(lambda s: s["index"].update(manifests=[{
                "platform": {"os": "linux", "architecture": "arm64"}}]))

    def test_rejects_empty_index(self):
        with self.assertRaisesRegex(ValueError, "manifest count limit"):
            self.prepare(lambda s: s["index"].update(manifests=[]))

    def test_rejects_platform_config_mismatch(self):
        with self.assertRaisesRegex(ValueError, "platform config"):
            self.prepare(lambda s: s["config"].update(architecture="arm64"))

    def test_rejects_diff_id_mismatch(self):
        with self.assertRaisesRegex(ValueError, "diffID mismatch"):
            self.prepare(lambda s: s["config"]["rootfs"].update(diff_ids=["sha256:" + "0" * 64]))

    def test_rejects_layer_count_mismatch(self):
        with self.assertRaisesRegex(ValueError, "layer count"):
            self.prepare(lambda s: s["config"]["rootfs"].update(diff_ids=[]))

    def test_rejects_external_layer_url(self):
        def change(s):
            layer = desc(s["blob"], "application/vnd.oci.image.layer.v1.tar+gzip")
            layer["urls"] = ["https://untrusted.invalid/layer"]
            s["manifest"]["layers"] = [layer]
        with self.assertRaisesRegex(ValueError, "external or inline"):
            self.prepare(change)

    def test_rejects_unsupported_media_type(self):
        def change(s):
            s["manifest"]["layers"] = [desc(s["blob"], "application/octet-stream")]
        with self.assertRaisesRegex(ValueError, "unsupported media"):
            self.prepare(change)

    def test_rejects_invalid_gzip_framing(self):
        for transform in [lambda b: b[:-1], lambda b: b + b"extra", lambda b: b + gzip.compress(b"other")]:
            with self.subTest(transform=transform), self.assertRaisesRegex(ValueError, "gzip framing"):
                self.prepare(lambda s: s.update(blob=transform(s["blob"])))

    def test_rejects_compressed_budget_before_reading_layers(self):
        with patch.object(frontend, "MAX_COMPRESSED_BYTES", 10):
            with self.assertRaisesRegex(ValueError, "descriptor byte limit"):
                self.prepare()

    def test_rejects_expansion_budget(self):
        with patch.object(frontend, "MAX_EXPANDED_BYTES", 10):
            with self.assertRaisesRegex(ValueError, "expanded layer budget"):
                self.prepare()

    def test_rejects_metadata_limit(self):
        with patch.object(frontend, "MAX_METADATA_BYTES", 10):
            with self.assertRaisesRegex(ValueError, "content byte limit"):
                self.prepare()

    def test_rejects_duplicate_json_members(self):
        with self.assertRaisesRegex(ValueError, "duplicate JSON"):
            self.prepare(lambda s: s.update(index_raw=b'{"schemaVersion":2,"schemaVersion":2}'))

    def test_rejects_boolean_descriptor_size(self):
        value = {"mediaType": next(iter(frontend.CONFIG_TYPES)), "digest": "sha256:" + "a" * 64, "size": True}
        with self.assertRaisesRegex(ValueError, "descriptor byte limit"):
            frontend.descriptor(value, frontend.CONFIG_TYPES, 10)

    def test_rejects_nonfinite_json(self):
        with self.assertRaisesRegex(ValueError, "non-finite"):
            frontend.document(b'{"value":NaN}')

    def test_classic_image_archive_preserves_config_and_diff_ids(self):
        layout = self.prepare()
        result = frontend.image_archive(layout)
        self.assertEqual(result.index_digest, layout.index_digest)
        self.assertEqual(result.platform_digest, layout.platform_digest)
        self.assertEqual(result.local_tag, "coding-agent-pinned-frontend:sha256-" + result.image_id[7:])
        with tarfile.open(fileobj=io.BytesIO(result.data)) as archive:
            self.assertTrue(all(member.isfile() for member in archive))
            manifest = json.load(archive.extractfile("manifest.json"))[0]
            config = archive.extractfile(manifest["Config"]).read()
            self.assertEqual("sha256:" + hashlib.sha256(config).hexdigest(), result.image_id)
            self.assertEqual(config, layout.files["blobs/sha256/" + result.image_id[7:]])
            self.assertEqual(manifest["RepoTags"], [result.local_tag])
            self.assertNotIn("RepoDigests", manifest)
            for name, expected in zip(manifest["Layers"], result.diff_ids, strict=True):
                self.assertEqual("sha256:" + hashlib.sha256(archive.extractfile(name).read()).hexdigest(), expected)

    def test_classic_image_archive_revalidates_mutated_layout(self):
        layout = self.prepare()
        for name in list(layout.files):
            if not name.startswith("blobs/"):
                continue
            original = layout.files[name]
            layout.files[name] += b" "
            with self.subTest(name=name), self.assertRaisesRegex(ValueError, "size mismatch|digest mismatch"):
                frontend.image_archive(layout)
            layout.files[name] = original

    def test_classic_archive_has_no_filesystem_or_clock_dependent_bytes(self):
        layout = self.prepare()
        self.assertEqual(frontend.image_archive(layout).data, frontend.image_archive(layout).data)



    def inspect_fixture(self, layout):
        archive = frontend.image_archive(layout)
        return [{"Id": archive.image_id, "Os": "linux", "Architecture": "amd64",
                 "RootFS": {"Type": "layers", "Layers": list(archive.diff_ids)},
                 "RepoTags": [archive.local_tag], "RepoDigests": []}]

    def test_loaded_image_context_preserves_exact_repository_reference(self):
        layout = self.prepare()
        archive = frontend.image_archive(layout)
        self.assertEqual(
            frontend.image_context(layout, json.dumps(self.inspect_fixture(layout)).encode()),
            layout.reference + "=docker-image://" + archive.local_tag)

    def test_loaded_image_context_rejects_missing_or_multiple_images(self):
        layout = self.prepare()
        for data in [[], {}, [None], [1], self.inspect_fixture(layout) * 2]:
            with self.subTest(data=data), self.assertRaisesRegex(ValueError, "one inspected image"):
                frontend.image_context(layout, json.dumps(data).encode())

    def test_loaded_image_context_rejects_identity_platform_layers_and_tag_drift(self):
        layout = self.prepare()
        for field, bad in [
            ("Id", "sha256:" + "0" * 64), ("Id", None),
            ("Os", "windows"), ("Architecture", "arm64"),
            ("RootFS", None), ("RootFS", {"Type": "other", "Layers": []}),
            ("RootFS", {"Type": "layers", "Layers": []}),
            ("RootFS", {"Type": "layers", "Layers": ["sha256:" + "0" * 64]}),
            ("RepoTags", []), ("RepoTags", ["docker/dockerfile:latest"]),
            ("RepoTags", [frontend.image_archive(layout).local_tag, "other:tag"]),
        ]:
            data = self.inspect_fixture(layout)
            data[0][field] = bad
            with self.subTest(field=field, bad=bad), self.assertRaisesRegex(ValueError, "loaded image"):
                frontend.image_context(layout, json.dumps(data).encode())

    def test_loaded_image_context_rejects_duplicate_json_fields(self):
        layout = self.prepare()
        data = json.dumps(self.inspect_fixture(layout)).encode().replace(
            b'"Os": "linux"', b'"Os": "windows", "Os": "linux"')
        with self.assertRaisesRegex(ValueError, "duplicate JSON"):
            frontend.image_context(layout, data)

    def test_loaded_image_context_revalidates_source_chain(self):
        layout = self.prepare()
        data = json.dumps(self.inspect_fixture(layout)).encode()
        layout.files["blobs/sha256/" + layout.index_digest[7:]] += b" "
        with self.assertRaisesRegex(ValueError, "digest mismatch"):
            frontend.image_context(layout, data)

    def test_loaded_image_context_rejects_oversized_inspect(self):
        layout = self.prepare()
        with self.assertRaisesRegex(ValueError, "metadata byte limit"):
            frontend.image_context(layout, b" " * (frontend.MAX_METADATA_BYTES + 1))


if __name__ == "__main__":
    unittest.main()
