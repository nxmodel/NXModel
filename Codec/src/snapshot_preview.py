"""Play or inspect Tracker assets from their captured archive and payloads."""

import gzip
from functools import cached_property
from io import BytesIO
import json
from pathlib import Path

from assets import Archive, Asset, Record
from core.npk.class_types import NPKEntry
from core.wpk.payload import WPKPayloadProcessor
from core.wpk.wpk_file import IDXWPKFile
from idv_animation import AnimationArchive
from opcode_discovery import OPCODE_ENTRY_SIGNATURE, recover_opcode_profile
from script_preview import BYTECODE_READ_ERRORS, opcode_profile
from snapshot_contents import locate_contents


class SavedWpk(IDXWPKFile):
    def __init__(self, data, slot):
        self.data = data
        self.slot = slot
        self.mode = "idx"
        self._payload_processor = WPKPayloadProcessor()

    def _is_slot_file_pkg(self, _):
        return self.slot

    def _read_slot_file_data(self, _):
        return self.data

    def _get_wpk_handle(self, _):
        return BytesIO(self.data)

    def decode(self, name):
        if not self.data:
            return Asset(name, Path(name).suffix[1:].lower(), self.data)
        entry = NPKEntry()
        entry.filename = name
        entry.pkg_id = entry.file_offset = entry.hdr_size = 0
        entry.payload_size = entry.file_length = len(self.data)
        entry.source_mode = self.mode
        entry.is_slot_file = False
        self._load_entry_data(entry)
        return Asset(entry.get_export_filename(), entry.extension.lower(), entry.get_export_data())


class SnapshotArchive(Archive):
    def __init__(self, manifest, archive_name, contents, cache, opcode_manifest=None):
        self.npk = Path(archive_name).suffix.lower() in (".npk", ".expk")
        self.contents = contents
        self.index_cache_file = cache / manifest.name
        self.index_fingerprint = manifest.name
        self.locations = {}
        self.records = []
        self.entries = []
        self.keys = {}
        with gzip.open(manifest, "rt", encoding="utf-8") as file:
            entries = json.load(file)
        self.profile_name = next((entry["scriptProfile"] for entry in entries if "scriptProfile" in entry), None)
        self.saved_profile = next((entry["opcodeProfile"] for entry in entries if "opcodeProfile" in entry), None)
        self.opcode_manifest = opcode_manifest
        self.has_wrapped_scripts = self.profile_name == "onmyoji"
        for entry in entries:
            self.keys[entry["key"]] = len(self.records)
            for name in (entry["path"], *entry.get("aliases", ())):
                self.entries.append(entry)
                self.records.append(Record(name, Path(name).suffix[1:].lower(), entry["size"], entry["key"], 0, 0))
        self.animations = None

    def script_profile(self):
        return self.resolved_profile

    @cached_property
    def resolved_profile(self):
        if self.saved_profile:
            return self.saved_profile
        if self.profile_name == "onmyoji":
            return opcode_profile("onmyoji-opcode-map.json")
        if self.profile_name == "identity-v":
            return opcode_profile()
        if self.opcode_manifest is not None:
            template = opcode_profile()
            try:
                with gzip.open(self.opcode_manifest, "rt", encoding="utf-8") as file:
                    entries = json.load(file)
                for entry in entries:
                    if entry["key"] != hex(OPCODE_ENTRY_SIGNATURE) and Path(entry["path"]).name.lower() != "opcode.pyc":
                        continue
                    if entry["digest"] == template["opcode_payload_sha256"]:
                        return template
                    if data := self.data(entry.get("decodedDigest")):
                        if recovered := recover_opcode_profile(data, template):
                            return recovered
            except (OSError, *BYTECODE_READ_ERRORS):
                pass
        return None

    def data(self, digest):
        if not digest:
            return None
        if digest not in self.locations:
            self.locations.update(locate_contents(self.contents, (digest,)))
        location = self.locations.get(digest)
        if location is None:
            return None
        with open(location["path"], "rb") as file:
            file.seek(location["offset"])
            data = file.read(location["length"])
        if len(data) != location["length"]:
            raise OSError("Saved Tracker payload is incomplete.")
        return data

    def decoded(self, number):
        entry = self.entries[number]
        name = self.records[number].name
        raw = self.data(entry["digest"])
        if raw is None:
            raise ValueError("This snapshot did not retain the asset bytes.")
        if not self.npk:
            return SavedWpk(raw, entry.get("slot", False)).decode(name)
        decoded = self.data(entry.get("decodedDigest") or entry.get("textDigest"))
        if decoded is not None:
            name = entry.get("decodedName", name)
        return Asset(name, Path(name).suffix[1:].lower(), raw if decoded is None else decoded)

    def load(self, number, cancel=None):
        asset = self.decoded(number)
        return self.describe(asset, self.records[number].name, cancel)

    def animation_reader(self):
        if self.animations is None:
            self.animations = AnimationArchive(self, SnapshotArchive.read_dependency)
            # Binding discovery may read hundreds of GIMs from the same bundle.
            bindings = (self.entries[row]["digest"] for name, row in self.animations.rows.items()
                        if name.endswith(".gim") and name[:-4] + ".mesh" in self.animations.rows)
            self.locations.update(locate_contents(self.contents, bindings))
        return self.animations

    def read_dependency(self, number):
        asset = self.decoded(number)
        return asset.name, asset.data
