#!/usr/bin/env python3
"""Verify the repository-pinned Dockerfile frontend into a sparse OCI layout.

This library does no network, extraction, installation, or filesystem writes.
Callers supply bounded official-registry readers and own custody/cleanup of the
returned bytes. The original index bytes and digest are retained; only the
linux/amd64 platform is populated. No frontend/source pin is overridden.
"""
from __future__ import annotations

from dataclasses import dataclass
import hashlib
import io
import json
from pathlib import Path
import re
import stat
import tarfile
from typing import Callable
import zlib

MAX_METADATA_BYTES = 1024 * 1024
MAX_COMPRESSED_BYTES = 32 * 1024 * 1024
MAX_EXPANDED_BYTES = 128 * 1024 * 1024
MAX_LAYERS = 8
INDEX_TYPES = frozenset((
    "application/vnd.oci.image.index.v1+json",
    "application/vnd.docker.distribution.manifest.list.v2+json",
))
MANIFEST_TYPES = frozenset((
    "application/vnd.oci.image.manifest.v1+json",
    "application/vnd.docker.distribution.manifest.v2+json",
))
CONFIG_TYPES = frozenset((
    "application/vnd.oci.image.config.v1+json",
    "application/vnd.docker.container.image.v1+json",
))
LAYER_TYPES = frozenset((
    "application/vnd.oci.image.layer.v1.tar+gzip",
    "application/vnd.docker.image.rootfs.diff.tar.gzip",
))
REFERENCE = re.compile(r"docker/dockerfile:[0-9]+\.[0-9]+\.[0-9]+@sha256:([0-9a-f]{64})\Z")
DIGEST = re.compile(r"sha256:[0-9a-f]{64}\Z")
Reader = Callable[[str, int], bytes]


def require(condition: bool, message: str) -> None:
    if not condition:
        raise ValueError(message)


def unique_object(pairs: list[tuple[str, object]]) -> dict:
    result = {}
    for key, value in pairs:
        require(key not in result, "duplicate JSON member")
        result[key] = value
    return result


def decode_document(raw: bytes) -> object:
    require(type(raw) is bytes and 0 < len(raw) <= MAX_METADATA_BYTES, "metadata byte limit")
    value = json.loads(raw.decode("utf-8"), object_pairs_hook=unique_object,
                       parse_constant=lambda _: require(False, "non-finite JSON value"))
    return value


def document(raw: bytes) -> dict:
    value = decode_document(raw)
    require(isinstance(value, dict), "metadata must be an object")
    return value


def checked(raw: bytes, digest: str, size: int | None, maximum: int) -> bytes:
    require(type(raw) is bytes and 0 < len(raw) <= maximum, "content byte limit")
    require(bool(DIGEST.fullmatch(digest)), "invalid sha256 digest")
    require(size is None or len(raw) == size, "descriptor size mismatch")
    require("sha256:" + hashlib.sha256(raw).hexdigest() == digest, "content digest mismatch")
    return raw


def descriptor(value: object, types: frozenset[str], maximum: int) -> tuple[str, int]:
    require(isinstance(value, dict), "descriptor must be an object")
    require(value.get("mediaType") in types, "unsupported media type")
    require(not any(k in value for k in ("urls", "data")), "external or inline descriptor content forbidden")
    digest, size = value.get("digest"), value.get("size")
    require(isinstance(digest, str) and bool(DIGEST.fullmatch(digest)), "invalid sha256 digest")
    require(type(size) is int and 0 < size <= maximum, "descriptor byte limit")
    return digest, size


def repository_reference(root: Path) -> str:
    references = []
    for name in ("Dockerfile", "Dockerfile.sandbox"):
        path = root / name
        info = path.lstat()
        require(stat.S_ISREG(info.st_mode) and not path.is_symlink()
                and not (getattr(info, "st_file_attributes", 0) & 0x400)
                and info.st_size <= 65536, "unsafe Dockerfile pin source")
        values = re.findall(r"^# syntax=(.+)$", path.read_text(encoding="utf-8"), re.MULTILINE)
        require(len(values) == 1 and bool(REFERENCE.fullmatch(values[0])), "one exact frontend pin required")
        references.append(values[0])
    require(references[0] == references[1], "Dockerfile frontend pins differ")
    return references[0]


@dataclass(frozen=True)
class VerifiedLayout:
    reference: str
    index_digest: str
    platform_digest: str
    files: dict[str, bytes]
    compressed_bytes: int
    expanded_bytes: int


def prepare(reference: str, manifest_reader: Reader, blob_reader: Reader) -> VerifiedLayout:
    match = REFERENCE.fullmatch(reference)
    require(match is not None, "one exact frontend pin required")
    index_digest = "sha256:" + match[1]
    index_raw = checked(manifest_reader(index_digest, MAX_METADATA_BYTES), index_digest,
                        None, MAX_METADATA_BYTES)
    index = document(index_raw)
    require(type(index.get("schemaVersion")) is int and index["schemaVersion"] == 2
            and index.get("mediaType") in INDEX_TYPES, "invalid image index")
    entries = index.get("manifests")
    require(isinstance(entries, list) and 0 < len(entries) <= 64, "manifest count limit")
    require(all(isinstance(entry, dict) for entry in entries), "invalid platform descriptor")
    candidates = [entry for entry in entries if entry.get("platform") == {
        "architecture": "amd64", "os": "linux"}]
    require(len(candidates) == 1, "one unambiguous linux/amd64 platform required")
    digest, size = descriptor(candidates[0], MANIFEST_TYPES, MAX_METADATA_BYTES)
    manifest_raw = checked(manifest_reader(digest, size), digest, size, MAX_METADATA_BYTES)
    manifest = document(manifest_raw)
    require(type(manifest.get("schemaVersion")) is int and manifest["schemaVersion"] == 2
            and manifest.get("mediaType") == candidates[0]["mediaType"], "invalid image manifest")
    config_digest, config_size = descriptor(manifest.get("config"), CONFIG_TYPES, MAX_METADATA_BYTES)
    config_raw = checked(blob_reader(config_digest, config_size), config_digest,
                         config_size, MAX_METADATA_BYTES)
    config = document(config_raw)
    rootfs = config.get("rootfs")
    require(config.get("os") == "linux" and config.get("architecture") == "amd64"
            and isinstance(rootfs, dict) and rootfs.get("type") == "layers", "platform config mismatch")
    layers, diff_ids = manifest.get("layers"), rootfs.get("diff_ids")
    require(isinstance(layers, list) and 0 < len(layers) <= MAX_LAYERS
            and isinstance(diff_ids, list) and len(layers) == len(diff_ids), "layer count mismatch")
    descriptions = [descriptor(layer, LAYER_TYPES, MAX_COMPRESSED_BYTES) for layer in layers]
    require(sum(size for _, size in descriptions) <= MAX_COMPRESSED_BYTES, "compressed layer budget exceeded")
    require(all(isinstance(d, str) and bool(DIGEST.fullmatch(d)) for d in diff_ids), "invalid diffID")
    contents = {index_digest: index_raw, digest: manifest_raw, config_digest: config_raw}
    expanded = 0
    for (layer_digest, layer_size), diff_id in zip(descriptions, diff_ids, strict=True):
        blob = checked(blob_reader(layer_digest, layer_size), layer_digest,
                       layer_size, MAX_COMPRESSED_BYTES)
        decoder = zlib.decompressobj(16 + zlib.MAX_WBITS)
        raw = decoder.decompress(blob, MAX_EXPANDED_BYTES - expanded + 1)
        expanded += len(raw)
        require(expanded <= MAX_EXPANDED_BYTES, "expanded layer budget exceeded")
        require(decoder.eof and not decoder.unused_data and not decoder.unconsumed_tail,
                "invalid gzip framing")
        require("sha256:" + hashlib.sha256(raw).hexdigest() == diff_id, "layer diffID mismatch")
        contents[layer_digest] = blob
    files = {"oci-layout": b'{"imageLayoutVersion":"1.0.0"}\n', "index.json": index_raw}
    files.update({"blobs/sha256/" + key.removeprefix("sha256:"): value for key, value in contents.items()})
    return VerifiedLayout(reference, index_digest, digest, files,
                          sum(size for _, size in descriptions), expanded)


@dataclass(frozen=True)
class VerifiedImageArchive:
    image_id: str
    local_tag: str
    diff_ids: tuple[str, ...]
    data: bytes
    index_digest: str
    platform_digest: str



def revalidate(layout: VerifiedLayout) -> VerifiedLayout:
    def read(digest: str, maximum: int) -> bytes:
        return layout.files["blobs/sha256/" + digest.removeprefix("sha256:")]

    return prepare(layout.reference, read, read)


def image_context(layout: VerifiedLayout, inspect_json: bytes) -> str:
    """Admit an image-load result and return its exact named-context argument.

    Call with fresh inspect output before and after the build; any mismatch
    invalidates the build. The caller exclusively owns the rootless image store
    during this interval. This check does not claim that a mutable tag becomes
    immutable or that image-load preserves registry RepoDigests. Final artifact
    signature/admission and runtime authorization remain separate requirements.
    """
    verified = revalidate(layout)
    manifest = document(verified.files["blobs/sha256/" + verified.platform_digest[7:]])
    image_id = manifest["config"]["digest"]
    config = document(verified.files["blobs/sha256/" + image_id[7:]])
    local_tag = "coding-agent-pinned-frontend:sha256-" + image_id[7:]
    value = decode_document(inspect_json)
    require(isinstance(value, list) and len(value) == 1
            and isinstance(value[0], dict), "one inspected image required")
    image = value[0]
    require(image.get("Id") == image_id, "loaded image identity mismatch")
    require(image.get("Os") == "linux" and image.get("Architecture") == "amd64",
            "loaded image platform mismatch")
    rootfs = image.get("RootFS")
    require(isinstance(rootfs, dict) and rootfs.get("Type") == "layers"
            and rootfs.get("Layers") == config["rootfs"]["diff_ids"],
            "loaded image diffID mismatch")
    require(image.get("RepoTags") == [local_tag], "loaded image tag mismatch")
    return verified.reference + "=docker-image://" + local_tag


def image_archive(layout: VerifiedLayout) -> VerifiedImageArchive:
    """Docker classic-store transport; do not claim RepoDigests survive image-load.

    Revalidate the complete pin chain, retain the exact config and layer bytes,
    and derive the one local tag from the immutable config ID. The caller must
    inspect that ID/platform/diffID sequence before AND after using a named build
    context. This does not relax source pin, signature or final image admission.
    """
    verified = revalidate(layout)
    manifest = document(verified.files["blobs/sha256/" + verified.platform_digest[7:]])
    config_id = manifest["config"]["digest"]
    config_raw = verified.files["blobs/sha256/" + config_id[7:]]
    config = document(config_raw)
    diff_ids = tuple(config["rootfs"]["diff_ids"])
    local_tag = "coding-agent-pinned-frontend:sha256-" + config_id[7:]
    config_name = config_id[7:] + ".json"
    layer_names = [digest[7:] + "/layer.tar" for digest in diff_ids]
    manifest_raw = (json.dumps([{"Config": config_name, "RepoTags": [local_tag],
                                "Layers": layer_names}], separators=(",", ":")) + "\n").encode()
    members = {"manifest.json": manifest_raw, config_name: config_raw}
    for layer, name in zip(manifest["layers"], layer_names, strict=True):
        members[name] = zlib.decompress(verified.files["blobs/sha256/" + layer["digest"][7:]],
                                       16 + zlib.MAX_WBITS)
    output = io.BytesIO()
    with tarfile.open(fileobj=output, mode="w", format=tarfile.USTAR_FORMAT) as archive:
        for name, content in members.items():
            member = tarfile.TarInfo(name)
            member.size = len(content)
            member.mode = 0o444
            member.uid = member.gid = member.mtime = 0
            archive.addfile(member, io.BytesIO(content))
    data = output.getvalue()
    require(len(data) <= MAX_EXPANDED_BYTES + 4 * MAX_METADATA_BYTES, "image archive budget exceeded")
    return VerifiedImageArchive(config_id, local_tag, diff_ids, data,
                                verified.index_digest, verified.platform_digest)
