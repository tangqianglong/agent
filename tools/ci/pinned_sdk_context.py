#!/usr/bin/env python3
"""Bounded, memory-only transport of the exact repository-pinned SDK image.

This does not fetch, extract a filesystem, write files, start Docker, or change
pins. Callers retain exclusive image-store ownership and must verify the native
image immediately before AND after any named-context build. Native image-load
loses RepoDigests: the verified index/config/diffID chain, not a mutable local tag,
is the trust boundary. This is an IMAGE archive, never a source-context shortcut.
"""
from __future__ import annotations

from dataclasses import dataclass
import hashlib
import json
import re
import tarfile
from typing import Callable, Iterator
import zlib

from tools.ci.pinned_frontend_context import (
    CONFIG_TYPES, INDEX_TYPES, LAYER_TYPES, MANIFEST_TYPES, MAX_METADATA_BYTES,
    checked, decode_document, descriptor, document, require,
)

MAX_LAYERS = 32
MAX_BLOB_BYTES = 256 * 1024 * 1024
MAX_COMPRESSED_BYTES = 512 * 1024 * 1024
MAX_LAYER_BYTES = 768 * 1024 * 1024
MAX_EXPANDED_BYTES = 1536 * 1024 * 1024
MAX_ARCHIVE_BYTES = MAX_EXPANDED_BYTES + 4 * 1024 * 1024
CHUNK_BYTES = 1024 * 1024
REFERENCE = re.compile(r"mcr\.microsoft\.com/dotnet/sdk:[0-9]+\.[0-9]+\.[0-9]+-noble@sha256:([0-9a-f]{64})\Z")
DIGEST = re.compile(r"sha256:[0-9a-f]{64}\Z")


@dataclass(frozen=True)
class Identity:
    reference: str
    index_raw: bytes
    manifest_raw: bytes
    config_raw: bytes
    platform_digest: str
    config_digest: str
    diff_ids: tuple[str, ...]
    layers: tuple[tuple[str, int], ...]

    @property
    def canonical_repo_digest(self) -> str:
        return "mcr.microsoft.com/dotnet/sdk@" + self.reference.split("@", 1)[1]

    @property
    def local_tag(self) -> str:
        return "coding-agent-pinned-sdk:sha256-" + self.config_digest[7:]


@dataclass(frozen=True)
class Prepared:
    identity: Identity
    blobs: tuple[bytes, ...]
    expanded_sizes: tuple[int, ...]


def identity(reference: str, index_raw: bytes, manifest_raw: bytes, config_raw: bytes) -> Identity:
    require(isinstance(reference, str) and bool(REFERENCE.fullmatch(reference)), "exact SDK source pin required")
    index = document(checked(index_raw, reference.split("@", 1)[1], None, MAX_METADATA_BYTES))
    require(index.get("schemaVersion") == 2 and index.get("mediaType") in INDEX_TYPES, "invalid SDK index")
    require(isinstance(index.get("manifests"), list) and 0 < len(index["manifests"]) <= 64, "platform list bound")
    candidates = [item for item in index["manifests"] if isinstance(item, dict)
                  and item.get("platform") == {"os": "linux", "architecture": "amd64"}]
    require(len(candidates) == 1, "one linux/amd64 platform required")
    platform_digest, size = descriptor(candidates[0], MANIFEST_TYPES, MAX_METADATA_BYTES)
    manifest = document(checked(manifest_raw, platform_digest, size, MAX_METADATA_BYTES))
    require(manifest.get("schemaVersion") == 2 and manifest.get("mediaType") in MANIFEST_TYPES, "invalid SDK manifest")
    config_digest, size = descriptor(manifest.get("config"), CONFIG_TYPES, MAX_METADATA_BYTES)
    config = document(checked(config_raw, config_digest, size, MAX_METADATA_BYTES))
    require(config.get("os") == "linux" and config.get("architecture") == "amd64", "SDK platform mismatch")
    layers = manifest.get("layers")
    require(isinstance(layers, list) and 0 < len(layers) <= MAX_LAYERS, "SDK layer count bound")
    parsed = tuple(descriptor(item, LAYER_TYPES, MAX_BLOB_BYTES) for item in layers)
    require(sum(size for _, size in parsed) <= MAX_COMPRESSED_BYTES, "compressed SDK budget exceeded")
    rootfs = config.get("rootfs")
    require(isinstance(rootfs, dict) and rootfs.get("type") == "layers", "invalid SDK rootfs")
    diff_ids = rootfs.get("diff_ids")
    require(isinstance(diff_ids, list) and len(diff_ids) == len(parsed)
            and all(isinstance(value, str) and DIGEST.fullmatch(value) for value in diff_ids), "invalid SDK diffIDs")
    require(len(set(diff_ids)) == len(diff_ids), "duplicate SDK diffIDs")
    return Identity(reference, index_raw, manifest_raw, config_raw, platform_digest,
                    config_digest, tuple(diff_ids), parsed)


def revalidate(value: Identity) -> Identity:
    require(type(value) is Identity, "verified SDK identity required")
    actual = identity(value.reference, value.index_raw, value.manifest_raw, value.config_raw)
    require(value == actual, "SDK identity fields changed")
    return actual


def expanded_chunks(blob: bytes, diff_id: str, maximum: int) -> Iterator[bytes]:
    require(type(blob) is bytes and 0 < len(blob) <= MAX_BLOB_BYTES, "SDK blob byte bound")
    require(isinstance(diff_id, str) and bool(DIGEST.fullmatch(diff_id)), "invalid SDK diffID")
    require(type(maximum) is int and 0 < maximum <= MAX_LAYER_BYTES, "SDK expansion limit")
    decoder = zlib.decompressobj(16 + zlib.MAX_WBITS)
    total = 0
    checksum = hashlib.sha256()
    try:
        for offset in range(0, len(blob), 65536):
            pending = blob[offset:offset + 65536]
            while pending:
                part = decoder.decompress(pending, min(CHUNK_BYTES, maximum - total + 1))
                total += len(part)
                require(total <= maximum, "SDK expansion budget exceeded")
                require(not decoder.unused_data, "trailing or concatenated SDK gzip member")
                checksum.update(part)
                if part:
                    yield part
                pending = decoder.unconsumed_tail
        require(decoder.eof and not decoder.unused_data and not decoder.unconsumed_tail, "incomplete SDK gzip member")
    except zlib.error as exc:
        raise ValueError("invalid SDK gzip member") from exc
    require(total > 0 and "sha256:" + checksum.hexdigest() == diff_id, "SDK diffID mismatch")


def prepare(value: Identity, reader: Callable[[str, int], bytes]) -> Prepared:
    value = revalidate(value)
    blobs, sizes = [], []
    total = 0
    for (digest, size), diff_id in zip(value.layers, value.diff_ids, strict=True):
        blob = checked(reader(digest, MAX_BLOB_BYTES), digest, size, MAX_BLOB_BYTES)
        remaining = MAX_EXPANDED_BYTES - total
        require(remaining > 0, "expanded SDK budget exceeded")
        expanded = sum(len(part) for part in expanded_chunks(blob, diff_id, min(MAX_LAYER_BYTES, remaining)))
        total += expanded
        blobs.append(blob)
        sizes.append(expanded)
    return Prepared(value, tuple(blobs), tuple(sizes))


def _member_header(name: str, size: int) -> bytes:
    item = tarfile.TarInfo(name)
    item.size = size
    item.mode = 0o444
    item.uid = item.gid = item.mtime = 0
    return item.tobuf(format=tarfile.USTAR_FORMAT)


def archive_chunks(value: Prepared) -> Iterator[bytes]:
    require(type(value) is Prepared, "verified SDK payload required")
    meta = revalidate(value.identity)
    require(len(value.blobs) == len(value.expanded_sizes) == len(meta.layers), "SDK payload count mismatch")
    supplied = dict(zip((digest for digest, _ in meta.layers), value.blobs, strict=True))
    verified = prepare(meta, lambda digest, _: supplied[digest])
    require(verified == value, "SDK payload fields changed")
    config_name = meta.config_digest[7:] + ".json"
    layer_names = [diff_id[7:] + "/layer.tar" for diff_id in meta.diff_ids]
    manifest = (json.dumps([{"Config": config_name, "RepoTags": [meta.local_tag],
                            "Layers": layer_names}], separators=(",", ":")) + "\n").encode()
    for name, content in [("manifest.json", manifest), (config_name, meta.config_raw)]:
        yield _member_header(name, len(content))
        yield content
        yield b"\0" * (-len(content) % 512)
    for name, blob, size, diff_id in zip(layer_names, value.blobs, value.expanded_sizes, meta.diff_ids, strict=True):
        yield _member_header(name, size)
        yield from expanded_chunks(blob, diff_id, min(MAX_LAYER_BYTES, size))
        yield b"\0" * (-size % 512)
    yield b"\0" * 1024


def archive_summary(value: Prepared) -> dict[str, int | str]:
    checksum = hashlib.sha256()
    total = 0
    for chunk in archive_chunks(value):
        total += len(chunk)
        require(total <= MAX_ARCHIVE_BYTES, "native SDK archive budget exceeded")
        checksum.update(chunk)
    return {"bytes": total, "sha256": checksum.hexdigest()}


def inspect_image(value: Identity, raw: bytes, *, loaded: bool) -> dict:
    value = revalidate(value)
    require(type(loaded) is bool, "explicit image-store mode required")
    images = decode_document(raw)
    require(isinstance(images, list) and len(images) == 1 and isinstance(images[0], dict), "one native SDK image required")
    image = images[0]
    require(image.get("Id") == value.config_digest and image.get("Os") == "linux"
            and image.get("Architecture") == "amd64", "native SDK identity mismatch")
    rootfs = image.get("RootFS")
    require(isinstance(rootfs, dict) and rootfs.get("Type") == "layers"
            and rootfs.get("Layers") == list(value.diff_ids), "native SDK diffIDs mismatch")
    require(type(image.get("Size")) is int and 0 < image["Size"] <= MAX_EXPANDED_BYTES, "native SDK image size bound")
    if loaded:
        require(image.get("RepoTags") == [value.local_tag] and image.get("RepoDigests") == [], "loaded SDK tag/digest mismatch")
    else:
        require(image.get("RepoDigests") == [value.canonical_repo_digest], "registry SDK digest mismatch")
    return image


def image_context(value: Identity, raw: bytes) -> str:
    inspect_image(value, raw, loaded=True)
    return value.reference + "=docker-image://" + value.local_tag
