"""Read-only archive access and conversion for Identity V Asset Browser."""

from dataclasses import dataclass
from codecs import getincrementaldecoder
from contextlib import nullcontext
from io import BytesIO
from pathlib import Path
import re
from struct import error as StructError
import sys
from time import monotonic
import zlib

ENGINE = Path(__file__).resolve().parent
if not getattr(sys, "frozen", False):
    ENGINE = ENGINE.parent / ".deps" / "neoxtractor"
    sys.path.insert(0, str(ENGINE))

from PIL import Image, UnidentifiedImageError
from core.images import convert_image
from core.mesh_converter.formats import obj
from core.mesh_loader.loader import MeshLoader
from core.npk.class_types import NPKEntryDataFlags
from core.npk.enums import NPKFileType
from core.npk.expkkeys import EXPKKeyGenerator
from core.npk.npk_file import NPKFile
from core.wem import probe, to_ogg, to_wav
from core.wpk.wpk_file import IDXWPKFile
from id5mapping.wwise import WwiseEventIndex
from id5mapping.wwise.bank_scan import BankDatabase
from script_index_cache import ArchiveIndexCache, bundled_index_digest
from script_preview import SCRIPT_TYPES, bytecode_filename, inspect_bytecode, onmyoji_profile_for, profile_for


TEXTURES = frozenset("dds png jpg jpeg cbk tga bmp pvr ktx ktx_low astc psd webp gif ico tif tiff".split())
AUDIO = frozenset("wem wav ogg opus mp3 bnk".split())
TEXT_LIMIT = 256 * 1024
SCRIPT_PAYLOAD_LIMIT = 64 * 1024 * 1024
WWISE_EVENT_INDEX = ENGINE / "id5mapping" / "wwise" / "wwise_event_hash_index.bin"


def discover(root):
    """List logical archives, preferring the base IDX for merged archives."""
    archives = {}
    for folder in (root / "res", root / "res3", root / "Documents" / "res"):
        if folder.is_dir():
            for path in sorted(folder.rglob("*.idx")):
                archives.setdefault(path.relative_to(folder).as_posix().casefold(), path)
    packages = [path for extension in ("*.npk", "*.expk")
                for path in (*root.glob(extension), *(root / "packages").rglob(extension))]
    for path in sorted(packages):
        archives[path.relative_to(root).as_posix()] = path
    return list(archives.values())


@dataclass(frozen=True, slots=True)
class Record:
    name: str
    extension: str
    size: int
    signature: str
    offset: int
    part: int
    script_candidate: bool = False

    def matches(self, filters, kind):
        if kind == "Textures" and self.extension not in TEXTURES:
            return False
        if kind == "Meshes" and self.extension != "mesh":
            return False
        if kind == "Audio" and self.extension not in AUDIO:
            return False
        if kind == "Scripts" and self.extension not in SCRIPT_TYPES and not self.script_candidate:
            return False
        if kind == "Unknown type" and self.extension:
            return False
        searchable = f"{self.name} {self.signature}".casefold()
        return all(token in searchable for token in filters)


@dataclass(slots=True)
class Asset:
    name: str
    extension: str
    data: bytes
    text: str | None = None
    image: Image.Image | None = None
    mesh: object = None
    detail: str = ""
    bytecode: str | None = None
    preview_error: str = ""
    audio_conversion: str = ""

    def convert(self):
        if self.image is not None:
            buffer = BytesIO()
            self.image.save(buffer, "PNG")
            return ".png", buffer.getvalue()
        if self.mesh is not None:
            return ".obj", obj.convert(self.mesh)
        if self.audio_conversion == ".ogg":
            return ".ogg", to_ogg(self.data)
        if self.audio_conversion == ".wav":
            return ".wav", to_wav(self.data)
        raise ValueError("This asset has no conversion.")


def asset_text(data):
    sample = data[:TEXT_LIMIT]
    if not sample or b"\0" in sample:
        return None
    try:
        # Trimming can cut the final UTF-8 character.
        text = getincrementaldecoder("utf-8-sig")().decode(sample, final=len(data) <= TEXT_LIMIT)
    except UnicodeError:
        return None
    if any(ord(char) < 32 and char not in "\r\n\t" for char in text):
        return None
    if len(data) > TEXT_LIMIT:
        text += "\n\n[Preview limited to 256 KiB]"
    return text


def hex_preview(data):
    lines = []
    for offset in range(0, min(len(data), 4096), 16):
        block = data[offset:offset + 16]
        chars = "".join(chr(byte) if 32 <= byte < 127 else "." for byte in block)
        lines.append(f"{offset:08X}  {block.hex(' ').upper():<47}  {chars}")
    if len(data) > 4096:
        lines.append("\n[Preview limited to 4 KiB]")
    return "\n".join(lines)


class LoadCancelled(Exception):
    pass


def check_cancelled(cancel):
    if cancel is not None and cancel.is_set():
        raise LoadCancelled("Load cancelled.")


class CachedNPKFile(NPKFile):
    def __init__(self, path, cached):
        self.cached = cached
        super().__init__(path)
        self.cached = None

    def _read_indices(self, file):
        if self.cached is None:
            super()._read_indices(file)
            return
        self.indices = self.cached[0]
        if self.file_type == NPKFileType.EXPK:
            self.key_generator = EXPKKeyGenerator()
        if self.hash_mode == 3:
            # Payload decoding starts after the index's ARC4 keystream.
            remaining = self.file_count * self.info_size
            while remaining:
                size = min(remaining, 1024 * 1024)
                self.arc_key.decrypt(bytes(size))
                remaining -= size


class CachedWPKFile(IDXWPKFile):
    scan_entry = None

    def __init__(self, path, cached):
        self.cached = cached
        super().__init__(path, merge_counterpart=True)
        self.cached = None

    def _read_idx_indices(self, file):
        if self.cached is None:
            super()._read_idx_indices(file)
        else:
            self.indices = self.cached[0]
            self.file_count = len(self.indices)

    def _merge_counterpart_idx(self):
        if self.cached is None:
            super()._merge_counterpart_idx()
        else:
            self.counterpart_idx_path = self.cached[1]

    def _scan_wpk_indices(self, file):
        if self.cached is None:
            super()._scan_wpk_indices(file)
        else:
            self.indices = self.cached[0]
            self.file_count = len(self.indices)

    def load_entry(self, index):
        if self.scan_entry is not None:
            self.scan_entry(index)
            self.entries.clear()
        return super().load_entry(index)


class Archive:
    def __init__(self, path, report=None, cancel=None):
        self.path = path

        def checkpoint():
            check_cancelled(cancel)

        checkpoint()
        if report:
            report("Reading archive index", 0, 0)
        with path.open("rb") as stream:
            magic = stream.read(4)
        self.npk = magic in (b"NXPK", b"EXPK")
        self.is_script_archive = magic == b"SKPW" and path.stem.casefold() == "script"
        if not self.npk and magic not in (b"SKPW", b"FKPW"):
            raise ValueError(f"Unknown archive format in {path.name}.")
        onmyoji = onmyoji_profile_for(path)
        self.has_wrapped_scripts = onmyoji is not None
        revision = f"onmyoji-script3-v1:{onmyoji['hash_version']}" if onmyoji else "archive-filenames-v2"
        resolve_wwise = magic == b"SKPW" and path.stem.casefold() == "wwise" and WWISE_EVENT_INDEX.is_file()
        if resolve_wwise:
            revision = f"wwise-event-names-v1:{bundled_index_digest(WWISE_EVENT_INDEX)}"
        cache = ArchiveIndexCache(path, magic, ENGINE / "id5mapping" / "paths" / "path_index.bin", revision)
        fingerprint = cache.fingerprint()
        self.index_cache_file = cache.file
        self.index_fingerprint = fingerprint
        cached = cache.restore(fingerprint, checkpoint)
        self.cached_index = cached is not None
        if report and self.cached_index:
            report("Loading cached archive entries", 0, 0)
        reader_class = CachedNPKFile if self.npk else CachedWPKFile
        self.reader = reader_class(str(path), cached)
        try:
            checkpoint()
            if magic == b"SKPW" and not self.cached_index:
                if report:
                    report("Restoring asset paths", 0, 0)
                legacy = (cache.restore_legacy_script(cache.fingerprint("script-filenames-v1"), self.reader.indices)
                          if self.is_script_archive else None)
                if legacy is not None:
                    self.reader.indices = legacy
                    self.reader.file_count = len(legacy)
                elif self.is_script_archive:
                    self.restore_script_paths(report, checkpoint)
                else:
                    self.reader.apply_path_mapping()
            if not self.cached_index:
                names = self.load_wwise_index() if resolve_wwise else None
                banks = BankDatabase() if names is not None else None
                self.scan_filenames(report, checkpoint, banks)
                if names is not None and banks is not None:
                    if report:
                        report("Resolving Wwise sound names", 0, 0)
                    self.apply_wwise_names(names, banks, checkpoint)
                if self.npk and self.reader.hash_mode == 3:
                    # ARC4 payload reads advance the reader's keystream.
                    self.reader = reader_class(str(path), (self.reader.indices, None))
            checkpoint()
            if report:
                report("Preparing asset list", 0, 0)
            self.records = []
            for position, index in enumerate(self.reader.indices):
                if position % 1024 == 0:
                    checkpoint()
                self.records.append(self.record(index))
            if not self.cached_index:
                if report:
                    report("Saving archive index", 0, 0)
                cache.save(fingerprint, self.reader, checkpoint)
        except Exception:
            self.close()
            raise

    def restore_script_paths(self, report, checkpoint):
        next_report = 0.0

        def progress(index):
            nonlocal next_report
            checkpoint()
            if report and monotonic() >= next_report:
                next_report = monotonic() + 0.2
                report("Restoring embedded script paths", index, len(self.reader.indices))

        self.reader.scan_entry = progress
        try:
            self.reader.apply_path_mapping()
        finally:
            self.reader.scan_entry = None
            self.reader.entries.clear()
        checkpoint()

    def scan_filenames(self, report, checkpoint, banks=None):
        reader = self.reader
        total = len(reader.indices)
        sequential = self.npk and reader.hash_mode == 3
        next_report = 0.0
        stream_context = self.path.open("rb") if self.npk else nullcontext()
        with stream_context as stream:
            for position, index in enumerate(reader.indices):
                checkpoint()
                if report and monotonic() >= next_report:
                    report("Scanning archive entries for filenames", position, total)
                    next_report = monotonic() + 0.2
                unnamed = index.filename in ("", index.raw_hash_hex, hex(index.file_signature))
                if not unnamed and not sequential:
                    continue

                try:
                    if self.npk:
                        reader.load_entry(position, stream)
                    else:
                        reader.load_entry(position)
                    entry = reader.entries.get(position)
                    if not unnamed or entry is None or entry.data_flags & NPKEntryDataFlags.ERROR:
                        continue
                    self.restore_entry_filename(index, entry)
                    if banks is not None and entry.extension == "bnk":
                        banks.add_bank_bytes(entry.data)
                except (OSError, EOFError, ValueError, StructError):
                    # A missing or unreadable entry keeps its original identifier.
                    continue
                finally:
                    reader.entries.pop(position, None)
        if report:
            report("Scanning archive entries for filenames", total, total)

    def load_wwise_index(self):
        names = WwiseEventIndex()
        try:
            if names.load_hash_index(str(WWISE_EVENT_INDEX)) and names.autodetect_thy(str(self.path)):
                return names
        except (OSError, EOFError, ValueError, StructError):
            pass
        return None

    def apply_wwise_names(self, names, banks, checkpoint):
        try:
            names._mount_database(banks)
        except (ValueError, StructError, RecursionError):
            return

        used = {index.filename.casefold() for index in self.reader.indices}
        for index in self.reader.indices:
            checkpoint()
            digest = index.raw_hash_hex
            if not digest or index.filename.casefold() != f"{digest.casefold()}.wem":
                continue
            label = names.label_for_md5(digest)
            if not label:
                continue
            stem = re.sub(r'[<>:"/\\|?*\x00-\x1f]', "_", label).strip(" .")
            if not stem:
                continue
            stem = f"{self.path.name}/{stem}"
            candidate = f"{stem}.wem"
            suffix = 2
            while candidate.casefold() in used:
                candidate = f"{stem}_{suffix:02d}.wem"
                suffix += 1
            index.filename = candidate
            used.add(candidate.casefold())

    def restore_entry_filename(self, index, entry):
        data = entry.get_export_data()
        unpacked = self.unpack_script(data)
        filename = bytecode_filename(unpacked if unpacked is not None else data)
        if isinstance(filename, str) and filename.lower().endswith(".py"):
            path = filename.replace("\\", "/")
            segments = path.split("/")
            if all(segment not in ("", ".", "..") and not re.search(r'[<>:"|?*\x00-\x1f]', segment)
                   for segment in segments):
                extension = entry.extension if entry.extension in {"nxs", "nxs3", "pyc", "pyo"} else (
                    "pyc" if self.npk else "nxs")
                index.filename = f"{self.path.stem}/{path[:-3]}.{extension}"
                return

        extension = "nxs" if unpacked is not None else entry.extension
        if index.filename and extension != "bin" and re.fullmatch(r"[a-zA-Z0-9]+", extension or ""):
            index.filename = f"{index.filename}.{extension}"

    def unpack_script(self, data):
        if not self.has_wrapped_scripts or not data.startswith(b"\x78\xda"):
            return None
        try:
            decoder = zlib.decompressobj()
            payload = decoder.decompress(data, SCRIPT_PAYLOAD_LIMIT + 1)
        except zlib.error:
            return None
        if not decoder.eof or len(payload) > SCRIPT_PAYLOAD_LIMIT:
            return None
        if len(payload) >= 22 and payload[0] & 0x7F == ord("c") and payload[21] & 0x7F == ord("s"):
            return payload
        return None

    def close(self):
        if not self.npk:
            self.reader.close()

    def record(self, index):
        name = index.filename.replace("\\", "/")
        _, separator, suffix = name.rsplit("/", 1)[-1].rpartition(".")
        extension = suffix.lower() if separator else ""
        signature = index.raw_hash_hex or f"0x{index.file_signature:x}"
        return Record(name, extension, index.file_length, signature, index.file_offset, index.pkg_id,
                      self.is_script_archive and not extension)

    def load(self, number, cancel=None):
        check_cancelled(cancel)
        try:
            if self.npk:
                with self.path.open("rb") as stream:
                    self.reader.load_entry(number, stream)
                entry = self.reader.entries[number]
            else:
                entry = self.reader.load_entry(number)
        finally:
            self.reader.entries.pop(number, None)
        check_cancelled(cancel)
        if entry.data_flags & NPKEntryDataFlags.ERROR:
            raise ValueError(entry.format_metadata.get("load_error") or "This archive entry could not be decoded.")
        asset = Asset(entry.get_export_filename(), entry.extension.lower(), entry.get_export_data())
        return self.describe(asset, entry.filename, cancel)

    def script_profile(self):
        return profile_for(self.path)

    def describe(self, asset, filename, cancel=None):
        unpacked = self.unpack_script(asset.data)
        if unpacked is not None:
            asset.data = unpacked
            asset.extension = "nxs"
        filename_extension = Path(filename).suffix[1:].lower()
        if asset.extension not in SCRIPT_TYPES and filename_extension in SCRIPT_TYPES:
            asset.extension = filename_extension
        if asset.extension in TEXTURES or asset.data.startswith(b"CompBlks"):
            try:
                try:
                    image = Image.open(BytesIO(asset.data))
                except (UnidentifiedImageError, NotImplementedError):
                    image = convert_image(asset.data, asset.extension)
                asset.image = image.convert("RGBA")
                asset.detail = f"{image.width:,} × {image.height:,} px"
            except (ValueError, OSError, NotImplementedError, Image.DecompressionBombError) as exc:
                asset.detail = f"Image preview unavailable. {exc}"
        elif asset.extension == "mesh":
            asset.mesh = MeshLoader().load_from_bytes(asset.data)
            if asset.mesh is not None:
                asset.detail = f"{asset.mesh.vertex_count:,} vertices   /   {asset.mesh.face_count:,} triangles"
            else:
                asset.detail = "Mesh preview unavailable for this format."
        elif asset.extension == "wem":
            try:
                sound = probe(asset.data)
                asset.detail = f"{sound.codec}   /   {sound.channels} ch   /   {sound.sample_rate:,} Hz"
                asset.audio_conversion = ".ogg" if sound.codec == "vorbis" else ".wav" if sound.codec in {"pcm", "adpcm"} else ""
            except ValueError as exc:
                asset.detail = str(exc)
        elif asset.extension in SCRIPT_TYPES:
            asset.text = asset_text(asset.data)
            if asset.text is not None:
                asset.detail = "Script source"
            else:
                preview = inspect_bytecode(
                    asset.data, self.script_profile, lambda: check_cancelled(cancel)
                )
                if preview is None:
                    asset.detail = "Unrecognized script bytecode"
                else:
                    asset.text = preview.source
                    asset.bytecode = preview.listing
                    asset.preview_error = preview.error
                    asset.detail = (f"Decomplication  finished in {preview.elapsed_ms}ms."
                                    if preview.elapsed_ms is not None else "Python bytecode")
        else:
            asset.text = asset_text(asset.data)
        return asset


def display_name(name):
    """Make a safe suggested basename from an archive-controlled resource path."""
    leaf = name.replace("\\", "/").rsplit("/", 1)[-1]
    return re.sub(r'[<>:"/\\|?*\x00-\x1f]', "_", leaf).strip(" .") or "asset"
