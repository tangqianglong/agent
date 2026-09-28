"""Native SDK transfer keeps the upstream pin and exact layer identities."""
import base64
import copy
from dataclasses import replace
from unittest.mock import patch
import gzip
import hashlib
import io
import json
import tarfile
import unittest

from tools.ci import pinned_sdk_context as sdk


def digest(raw):
    return "sha256:" + hashlib.sha256(raw).hexdigest()


def encode(value):
    return json.dumps(value, separators=(",", ":")).encode()


def fixture():
    stream = io.BytesIO()
    with tarfile.open(fileobj=stream, mode="w", format=tarfile.USTAR_FORMAT) as archive:
        entry = tarfile.TarInfo("usr/share/sdk-proof")
        entry.size = 4
        archive.addfile(entry, io.BytesIO(b"data"))
    layer = stream.getvalue()
    blob = gzip.compress(layer, mtime=0)
    config = encode({"os": "linux", "architecture": "amd64",
                     "rootfs": {"type": "layers", "diff_ids": [digest(layer)]}})
    manifest = encode({"schemaVersion": 2,
                       "mediaType": "application/vnd.docker.distribution.manifest.v2+json",
                       "config": {"mediaType": "application/vnd.docker.container.image.v1+json",
                                  "digest": digest(config), "size": len(config)},
                       "layers": [{"mediaType": "application/vnd.docker.image.rootfs.diff.tar.gzip",
                                   "digest": digest(blob), "size": len(blob)}]})
    index = encode({"schemaVersion": 2,
                    "mediaType": "application/vnd.docker.distribution.manifest.list.v2+json",
                    "manifests": [{"mediaType": "application/vnd.docker.distribution.manifest.v2+json",
                                   "digest": digest(manifest), "size": len(manifest),
                                   "platform": {"os": "linux", "architecture": "amd64"}}]})
    reference = "mcr.microsoft.com/dotnet/sdk:10.0.400-noble@" + digest(index)
    return reference, index, manifest, config, blob, layer


class PinnedSdkContextTests(unittest.TestCase):
    def setUp(self):
        self.ref, self.index, self.manifest, self.config, self.blob, self.layer = fixture()
        self.identity = sdk.identity(self.ref, self.index, self.manifest, self.config)

    def inspect(self, loaded=True):
        return [{"Id": digest(self.config), "Os": "linux", "Architecture": "amd64",
                 "RootFS": {"Type": "layers", "Layers": [digest(self.layer)]},
                 "RepoTags": [self.identity.local_tag] if loaded else [],
                 "RepoDigests": [] if loaded else [self.identity.canonical_repo_digest],
                 "Size": len(self.layer)}]

    def prepare(self, blob=None):
        value = self.blob if blob is None else blob
        return sdk.prepare(self.identity, lambda _digest, _maximum: value)

    def test_canonical_repository_digest_has_no_version_tag(self):
        self.assertEqual("mcr.microsoft.com/dotnet/sdk@" + digest(self.index),
                         self.identity.canonical_repo_digest)
        sdk.inspect_image(self.identity, encode(self.inspect(False)), loaded=False)

    def test_loaded_context_binds_full_original_pin(self):
        self.assertEqual(self.ref + "=docker-image://" + self.identity.local_tag,
                         sdk.image_context(self.identity, encode(self.inspect())))

    def test_archive_retains_config_and_every_uncompressed_diff_id(self):
        prepared = self.prepare()
        raw = b"".join(sdk.archive_chunks(prepared))
        summary = sdk.archive_summary(prepared)
        self.assertEqual(summary, {"bytes": len(raw), "sha256": hashlib.sha256(raw).hexdigest()})
        with tarfile.open(fileobj=io.BytesIO(raw), mode="r:") as archive:
            members = archive.getmembers()
            self.assertEqual(len(members), 3)
            self.assertTrue(all(x.isfile() and x.uid == x.gid == x.mtime == 0 for x in members))
            description = json.loads(archive.extractfile("manifest.json").read())[0]
            self.assertEqual(description["RepoTags"], [self.identity.local_tag])
            self.assertEqual(archive.extractfile(description["Config"]).read(), self.config)
            self.assertEqual(archive.extractfile(description["Layers"][0]).read(), self.layer)

    def test_rejects_wrong_index_hash(self):
        with self.assertRaises(ValueError):
            sdk.identity(self.ref, self.index + b" ", self.manifest, self.config)

    def test_rejects_wrong_config_hash(self):
        with self.assertRaises(ValueError):
            sdk.identity(self.ref, self.index, self.manifest, self.config + b" ")

    def test_rejects_mutable_or_other_registry_reference(self):
        for value in [self.ref.split("@")[0], self.ref.replace("mcr.microsoft.com", "example.invalid")]:
            with self.subTest(value=value), self.assertRaises(ValueError):
                sdk.identity(value, self.index, self.manifest, self.config)

    def test_rejects_noncanonical_platform_and_ambiguous_index(self):
        for change in ["arm64", "duplicate"]:
            value = json.loads(self.index)
            if change == "duplicate":
                value["manifests"].append(copy.deepcopy(value["manifests"][0]))
            else:
                value["manifests"][0]["platform"]["architecture"] = change
            raw = encode(value)
            with self.subTest(change=change), self.assertRaises(ValueError):
                sdk.identity(self.ref.split("@")[0] + "@" + digest(raw), raw, self.manifest, self.config)

    def test_rejects_external_layer_descriptor(self):
        value = json.loads(self.manifest)
        value["layers"][0]["urls"] = ["https://example.invalid/blob"]
        manifest = encode(value)
        index = json.loads(self.index)
        index["manifests"][0].update(digest=digest(manifest), size=len(manifest))
        raw = encode(index)
        with self.assertRaises(ValueError):
            sdk.identity(self.ref.split("@")[0] + "@" + digest(raw), raw, manifest, self.config)

    def test_rejects_blob_corruption_and_wrong_reader_type(self):
        for value in [self.blob + b"x", self.blob.decode("latin1")]:
            with self.subTest(kind=type(value).__name__), self.assertRaises(ValueError):
                self.prepare(value)

    def test_rejects_gzip_trailing_member_even_with_valid_descriptor(self):
        value = json.loads(self.manifest)
        blob = self.blob + gzip.compress(b"extra", mtime=0)
        value["layers"][0].update(digest=digest(blob), size=len(blob))
        manifest = encode(value)
        index = json.loads(self.index)
        index["manifests"][0].update(digest=digest(manifest), size=len(manifest))
        raw = encode(index)
        identity = sdk.identity(self.ref.split("@")[0] + "@" + digest(raw), raw, manifest, self.config)
        with self.assertRaises(ValueError):
            sdk.prepare(identity, lambda _digest, _maximum: blob)

    def test_expansion_limit_is_enforced_before_full_expansion(self):
        with self.assertRaisesRegex(ValueError, "expansion"):
            list(sdk.expanded_chunks(self.blob, digest(self.layer), 100))

    def test_rejects_wrong_uncompressed_diff_id(self):
        with self.assertRaisesRegex(ValueError, "diffID"):
            list(sdk.expanded_chunks(self.blob, "sha256:" + "0" * 64, len(self.layer)))

    def test_rejects_image_id_diff_id_platform_or_tag_substitution(self):
        for field in ["id", "diff", "os", "tag", "digest", "count", "boolean-size"]:
            value = self.inspect()
            if field == "id":
                value[0]["Id"] = "sha256:" + "0" * 64
            elif field == "diff":
                value[0]["RootFS"]["Layers"] = ["sha256:" + "0" * 64]
            elif field == "os":
                value[0]["Os"] = "windows"
            elif field == "tag":
                value[0]["RepoTags"] = ["mutable:latest"]
            elif field == "digest":
                value[0]["RepoDigests"] = [self.identity.canonical_repo_digest]
            elif field == "count":
                value.append(copy.deepcopy(value[0]))
            else:
                value[0]["Size"] = True
            with self.subTest(field=field), self.assertRaises(ValueError):
                sdk.image_context(self.identity, encode(value))

    def test_rejects_version_tag_disguised_as_repository_digest(self):
        value = self.inspect(False)
        value[0]["RepoDigests"] = [self.ref]
        with self.assertRaises(ValueError):
            sdk.inspect_image(self.identity, encode(value), loaded=False)

    def test_rejects_truncated_gzip_and_compressed_size_substitution(self):
        with self.assertRaises(ValueError):
            list(sdk.expanded_chunks(self.blob[:-1], digest(self.layer), len(self.layer)))
        with self.assertRaises(ValueError):
            self.prepare(self.blob[:-1])

    def test_rechecks_forged_identity_before_reading_blobs(self):
        with self.assertRaisesRegex(ValueError, "identity fields changed"):
            sdk.prepare(replace(self.identity, config_digest="sha256:" + "0" * 64),
                        lambda *_: self.fail("reader must not run"))

    def test_rechecks_prepared_blobs_and_sizes_before_emitting_archive(self):
        prepared = self.prepare()
        for value in (replace(prepared, blobs=(self.blob + b"x",)),
                      replace(prepared, expanded_sizes=(len(self.layer) + 1,)),
                      replace(prepared, blobs=())):
            with self.subTest(value=value.expanded_sizes), self.assertRaises(ValueError):
                next(sdk.archive_chunks(value))

    def test_aggregate_expansion_and_archive_limits_fail_closed(self):
        with patch.object(sdk, "MAX_EXPANDED_BYTES", len(self.layer) - 1):
            with self.assertRaisesRegex(ValueError, "expansion budget"):
                self.prepare()
        prepared = self.prepare()
        with patch.object(sdk, "MAX_ARCHIVE_BYTES", len(self.layer)):
            with self.assertRaisesRegex(ValueError, "archive budget"):
                sdk.archive_summary(prepared)

    def test_reader_cannot_supply_mutable_blob(self):
        with self.assertRaisesRegex(ValueError, "content byte limit"):
            self.prepare(bytearray(self.blob))

    def test_rejects_duplicate_inspect_members(self):
        raw = encode(self.inspect()).replace(b'"Os":"linux"', b'"Os":"linux","Os":"linux"')
        with self.assertRaises(ValueError):
            sdk.image_context(self.identity, raw)


if __name__ == "__main__":
    unittest.main()
