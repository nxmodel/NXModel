"""Fingerprint and retain archive entry payloads for NXModel update snapshots."""

import gzip
from hashlib import sha256
import json
import mmap
from pathlib import Path
import re

from assets import ENGINE
from core.wpk.payload_window import resolve_payload_window
from script_index_cache import ArchiveIndexCache
from script_preview import SCRIPT_TYPES

TEXT_LIMIT = 1024 * 1024
TEXT_TYPES = frozenset("animation animconfig animgraph cfg conf csv glsl gim hlsl ini json lua md mtl mtg plist py "
                       "scn shader sgs skeleton skeletonextra txt xml yaml yml".split())

def archive_stamp(path):
    with path.open("rb") as stream:
        magic = stream.read(4)
    if magic not in (b"SKPW", b"FKPW", b"NXPK", b"EXPK"):
        raise ValueError(f"Unknown archive format in {path.name}.")
    cache = ArchiveIndexCache(path, magic, ENGINE / "id5mapping" / "paths" / "path_index.bin", "update-tracker-v1")
    extra = ()
    fallback = re.sub(r"\d+$", "", cache.path.stem)
    if magic == b"SKPW" and fallback and fallback != cache.path.stem:
        directories = {cache.path.parent}
        if cache.counterpart is not None:
            directories.add(cache.counterpart.parent)
        extra = (file for directory in directories if not (directory / cache.path.stem).is_dir()
                 for file in (directory / fallback).glob("*") if file.is_file())
    return cache.fingerprint(extra_files=extra)


def stream_chunks(stream, offset, length):
    stream.seek(offset)
    remaining = length
    while remaining > 0:
        data = stream.read(min(remaining, 1024 * 1024))
        if not data:
            raise EOFError("Archive entry ended before its declared length.")
        remaining -= len(data)
        yield data


def hash_stream(stream, offset, length, contents):
    digest = sha256()
    try:
        for data in stream_chunks(stream, offset, length):
            digest.update(data)
    except EOFError:
        return None, length
    key = digest.hexdigest()

    def copy(file):
        copied = sha256()
        for data in stream_chunks(stream, offset, length):
            file.write(data)
            copied.update(data)
        if copied.hexdigest() != key:
            raise ValueError("An archive payload changed during capture.")

    contents.store(key, length, copy)
    return key, length


def hash_wpk(reader, index, packages, contents):
    alt = getattr(index, "_alt_dir", None)
    if reader.mode == "idx" and reader._is_slot_file_pkg(index.pkg_id):
        body = reader._read_slot_file_data(index)
        if body is None:
            return None, index.payload_size
        offset = 0
        size = index.payload_size or len(body)

        def read(position, length):
            return memoryview(body)[position:position + length]
    else:
        key = alt, index.pkg_id
        if key not in packages:
            packages[key] = reader._get_alt_wpk_handle(alt, index.pkg_id) if alt else reader._get_wpk_handle(index.pkg_id)
        handle = packages[key]
        if handle is None:
            return None, index.payload_size
        offset = index.file_offset
        size = index.payload_size or max(0, index.file_length - index.hdr_size)

        def read(position, length):
            if isinstance(handle, mmap.mmap):
                return memoryview(handle)[position:position + length]
            handle.seek(position)
            return handle.read(length)

    window = resolve_payload_window(read, offset, size, index.hdr_size)
    if len(window.payload) != size and window.source != "embedded":
        return None, size
    payload = bytes(window.payload)
    key = sha256(payload).hexdigest()
    contents.store(key, len(payload), lambda file: file.write(payload))
    return key, len(payload)


def decode_text(data):
    try:
        if data.startswith((b"\xff\xfe", b"\xfe\xff")):
            text = data.decode("utf-16")
        else:
            text = data.decode("utf-8-sig")
    except UnicodeError:
        return None
    if any((ord(char) < 32 and char not in "\t\r\n") or ord(char) == 127 for char in text):
        return None
    return text


def text_content(archive, number, row, read, contents):
    if row.extension not in TEXT_TYPES or row.size > TEXT_LIMIT:
        return None
    try:
        data = read(archive, number)[1]
    except Exception:
        # A decoder failure still leaves the exact stored payload available.
        return None
    if len(data) > TEXT_LIMIT or decode_text(data) is None:
        return None
    key = sha256(data).hexdigest()
    contents.store(key, len(data), lambda file: file.write(data))
    return key


def write_index(archive, destination, progress, contents, read):
    # Archive aliases share the underlying index signature. Keep the primary name.
    scanned = {}
    entries = [(i, row, archive.reader.indices[i]) for i, row in enumerate(archive.records)]
    entries.sort(key=lambda item: (getattr(item[2], "_alt_dir", None) or "", item[2].pkg_id, item[2].file_offset, item[0]))
    packages = {}
    has_scripts = any(row.script_candidate or row.extension in SCRIPT_TYPES for _, row, _ in entries)
    profile = archive.script_profile() if has_scripts else None
    with archive.path.open("rb") as stream:
        for done, (number, row, index) in enumerate(entries, 1):
            if done == 1 or done % 1024 == 0:
                progress("Saving asset versions from " + archive.path.name, done, len(entries))
            key = row.signature.lower()
            if key in scanned:
                if row.name != scanned[key]["path"]:
                    scanned[key].setdefault("aliases", []).append(row.name)
                continue
            fingerprint, size = (hash_stream(stream, index.file_offset, index.file_length, contents) if archive.npk
                                 else hash_wpk(archive.reader, index, packages, contents))
            decoded = text_content(archive, number, row, read, contents) if fingerprint is not None and not archive.npk else None
            record = {"key": key, "path": row.name, "size": size, "digest": fingerprint, "textDigest": decoded}
            if profile and not scanned:
                record["scriptProfile"] = "onmyoji" if archive.has_wrapped_scripts else "identity-v"
                if profile.get("opcode_source") == "opcode.pyc":
                    record["opcodeProfile"] = profile
            if fingerprint is not None and archive.npk:
                try:
                    name, data = read(archive, number)
                except Exception:
                    pass  # The stored bytes are still available for inspection.
                else:
                    digest = sha256(data).hexdigest()
                    contents.store(digest, len(data), lambda file: file.write(data))
                    record.update(decodedDigest=digest, decodedName=name)
                    if row.extension in TEXT_TYPES and len(data) <= TEXT_LIMIT and decode_text(data) is not None:
                        record["textDigest"] = digest
            elif (not archive.npk and archive.reader.mode == "idx"
                  and archive.reader._is_slot_file_pkg(index.pkg_id)):
                record["slot"] = True
            scanned[key] = record
    with gzip.open(destination, "wt", encoding="utf-8", compresslevel=1) as stream:
        json.dump(list(scanned.values()), stream, ensure_ascii=False, separators=(",", ":"))


def read_diff_text(location):
    if location is None:
        return ""
    length = location["length"]
    if length > TEXT_LIMIT:
        return None
    with Path(location["path"]).open("rb") as file:
        file.seek(location["offset"])
        data = file.read(length)
    return decode_text(data) if len(data) == length else None


