"""Disk cache for archive indexes and migration from the old script cache."""

from copy import copy
from functools import lru_cache
from hashlib import file_digest, sha256
import gzip
import json
import os
from pathlib import Path
import sys
from tempfile import NamedTemporaryFile
from zlib import error as ZlibError

from core.npk.class_types import NPKIndex
from core.npk.enums import CompressionType, DecryptionType


INDEX_FIELDS = (
    "pkg_id", "hdr_size", "payload_size", "file_signature", "file_offset",
    "file_length", "file_original_length", "zcrc", "crc",
)


def legacy_cache_directory():
    local = os.environ.get("LOCALAPPDATA") or Path.home() / "AppData" / "Local"
    return Path(local) / "Identity V Asset Browser" / "Cache"


def cache_directory():
    if getattr(sys, "frozen", False):
        return Path(sys.executable).resolve().parent / "cache"
    return legacy_cache_directory()


def migrate_portable_cache():
    if not getattr(sys, "frozen", False):
        return
    directory = cache_directory()
    for pattern in ("archive-index-*.json.gz", "script-index-*.json", "script-index-*.sqlite3"):
        for old in directory.parent.glob(pattern):
            try:
                directory.mkdir(exist_ok=True)
                target = directory / old.name
                if target.is_file() and target.stat().st_mtime_ns >= old.stat().st_mtime_ns:
                    old.unlink(missing_ok=True)
                else:
                    old.replace(target)
            except OSError:
                # Another instance can have the old cache open during migration.
                continue


@lru_cache(maxsize=1)
def bundled_index_digest(path):
    with path.open("rb") as stream:
        return file_digest(stream, "sha256").hexdigest()


def clear_cache():
    directories = {cache_directory()}
    if getattr(sys, "frozen", False):
        directories.add(legacy_cache_directory())
        directories.add(cache_directory().parent)
    for directory in directories:
        for pattern in ("script-index-*", "archive-index-*", "animation-cache-*"):
            for path in directory.glob(pattern):
                if path.is_file() or path.is_symlink():
                    path.unlink(missing_ok=True)


class ArchiveIndexCache:
    def __init__(self, path, magic, path_index, revision="archive-filenames-v2"):
        self.path = path.resolve()
        self.magic = magic
        self.path_index = path_index
        self.revision = revision
        directory = self.path.parent
        parent = directory.parent
        if parent.name.casefold() == "documents":
            alternate = parent.parent / directory.name
        else:
            alternate = parent / "Documents" / directory.name
        candidate = alternate / self.path.name
        self.counterpart = candidate if magic == b"SKPW" and candidate.is_file() else None
        key = sha256(os.path.normcase(str(self.path)).encode()).hexdigest()
        self.legacy_file = cache_directory() / f"script-index-{key}.json"
        self.file = cache_directory() / f"archive-index-{key}.json.gz"

    def fingerprint(self, revision=None, extra_files=()):
        parent = self.path.parent.parent
        root = parent.parent if parent.name.casefold() == "documents" else parent
        stem = self.path.stem
        files = {self.path}
        pack_dirs = set()
        snapshot = []
        if self.magic == b"SKPW":
            files.add(root / "engine_version")
            if getattr(sys, "frozen", False):
                # The executable extracts this resource to a different directory each launch.
                snapshot.append(("bundled path index", bundled_index_digest(self.path_index)))
            else:
                files.add(self.path_index)
            if self.counterpart:
                files.add(self.counterpart)
                pack_dirs.add(self.counterpart.parent)
            for directory in (root, root / "Documents"):
                files.update(directory / "thd" / f"{stem}.{suffix}" for suffix in ("thy", "thh"))
            pack_dirs.update((self.path.parent, root / "res", root / "Documents" / "res"))
        try:
            files.update(extra_files)
            for directory in pack_dirs:
                files.update(directory.glob(f"{stem}*.wpk"))
                files.update(path for path in (directory / stem).rglob("*") if path.is_file())
            for path in sorted(files):
                try:
                    stat = path.stat()
                    snapshot.append((str(path), stat.st_size, stat.st_mtime_ns, stat.st_ctime_ns))
                except FileNotFoundError:
                    snapshot.append((str(path), None))
        except OSError:
            return None
        encoded = json.dumps([revision or self.revision, snapshot]).encode()
        return sha256(encoded).hexdigest()

    def restore_legacy_script(self, fingerprint, initial):
        if not fingerprint:
            return None
        try:
            payload = json.loads(self.legacy_file.read_text(encoding="utf-8"))
            names = payload["names"]
            if payload["fingerprint"] != fingerprint or not isinstance(names, list) or len(names) != len(initial):
                return None
            if any(not isinstance(group, list) or not group or
                   any(not isinstance(name, str) or not name for name in group) for group in names):
                return None
        except (OSError, ValueError, UnicodeError, KeyError, TypeError):
            return None

        restored = []
        for index, (primary, *aliases) in zip(initial, names):
            index.filename = primary
            restored.append(index)
            for name in aliases:
                alias = copy(index)
                alias.filename = name
                alias._vfs_alias_of = index
                restored.append(alias)
        return restored

    def restore(self, fingerprint, checkpoint):
        if not fingerprint:
            return None
        try:
            with gzip.open(self.file, "rt", encoding="utf-8") as stream:
                snapshot = json.load(stream)
            if snapshot["schema"] != 1 or snapshot["fingerprint"] != fingerprint:
                return None
            counterpart = self.counterpart if snapshot["merged"] else None
            indices = []
            for position, row in enumerate(snapshot["entries"]):
                if position % 1024 == 0:
                    checkpoint()
                name, digest, structure, zip_flag, encrypt_flag, alternate, *numbers = row
                index = NPKIndex(**dict(zip(INDEX_FIELDS, numbers, strict=True)))
                if not isinstance(name, str) or not isinstance(digest, str):
                    return None
                index.filename = name
                index.raw_hash_hex = digest
                index.file_structure = bytes.fromhex(structure) if structure is not None else None
                index.zip_flag = CompressionType(zip_flag)
                index.encrypt_flag = DecryptionType(encrypt_flag)
                if alternate and counterpart is not None:
                    index._alt_dir = str(counterpart.parent)
                indices.append(index)
            return indices, str(counterpart) if counterpart else None
        except (OSError, EOFError, ValueError, KeyError, TypeError, ZlibError):
            return None

    def save(self, fingerprint, reader, checkpoint):
        if not fingerprint or fingerprint != self.fingerprint():
            return
        temporary = None
        try:
            self.file.parent.mkdir(parents=True, exist_ok=True)
            entries = []
            for position, index in enumerate(reader.indices):
                if position % 1024 == 0:
                    checkpoint()
                entries.append((
                    index.filename, index.raw_hash_hex,
                    index.file_structure.hex() if index.file_structure is not None else None,
                    index.zip_flag, index.encrypt_flag, bool(getattr(index, "_alt_dir", None)),
                    *(getattr(index, field) for field in INDEX_FIELDS),
                ))
            with NamedTemporaryFile(dir=self.file.parent, prefix="archive-index-",
                                    suffix=".tmp", delete=False) as stream:
                temporary = Path(stream.name)
            with gzip.open(temporary, "wt", encoding="utf-8", compresslevel=1) as stream:
                json.dump({"schema": 1, "fingerprint": fingerprint, "entries": entries,
                           "merged": bool(getattr(reader, "counterpart_idx_path", None))}, stream)
            checkpoint()
            if fingerprint == self.fingerprint():
                os.replace(temporary, self.file)
        except OSError:
            # Opening the archive is still useful if its cache cannot be written.
            pass
        finally:
            if temporary is not None:
                try:
                    temporary.unlink(missing_ok=True)
                except OSError:
                    pass
