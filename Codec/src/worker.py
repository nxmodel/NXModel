"""Stdio adapter for the existing NeoX archive and conversion engine."""

import argparse
import json
import logging
from pathlib import Path
import sys

from assets import Archive, Asset
from core.npk.class_types import NPKEntryDataFlags
from idv_animation import AnimationArchive
from legacy_script_preview import inspect_legacy
from script_preview import BYTECODE_READ_ERRORS, SCRIPT_TYPES
import script_index_cache
from snapshot_contents import append_bundle, locate_contents
from snapshot_preview import SnapshotArchive
from update_tracker import archive_stamp, read_diff_text, write_index
from text_diff import side_by_side_diff


def send(kind, **fields):
    print(json.dumps({"kind": kind, **fields}, ensure_ascii=True, separators=(",", ":")), flush=True)


def progress(stage, done, total):
    send("progress", stage=stage, done=done, total=total)


def read_export_entry(archive, number):
    reader = archive.reader
    try:
        if archive.npk:
            with archive.path.open("rb") as stream:
                reader.load_entry(number, stream)
            entry = reader.entries[number]
        else:
            entry = reader.load_entry(number)
        if entry.data_flags & NPKEntryDataFlags.ERROR:
            raise ValueError(entry.format_metadata.get("load_error") or "This archive entry could not be decoded.")
        return entry.get_export_filename(), entry.get_export_data()
    finally:
        reader.entries.pop(number, None)

def send_preview(asset, directory):
    if asset.extension in SCRIPT_TYPES and asset.text is None and asset.bytecode is None:
        legacy = inspect_legacy(asset.data)
        if legacy is not None:
            asset.bytecode = legacy
            asset.detail = "Legacy NeoX Python bytecode"
            asset.preview_error = "Source reconstruction requires a matching opcode map for this build."
    (directory / "asset.bin").write_bytes(asset.data)
    conversion = asset.audio_conversion
    problem = ""
    if asset.image is not None or asset.mesh is not None:
        try:
            conversion, output = asset.convert()
            (directory / "converted.bin").write_bytes(output)
        except Exception as exc:
            problem = str(exc)
    send("asset", name=asset.name, extension=asset.extension, size=len(asset.data),
         detail=asset.detail, text=asset.text, bytecode=asset.bytecode,
         previewError=asset.preview_error or problem, conversion=conversion)


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--cache", required=True, type=Path)
    parser.add_argument("--scratch", required=True, type=Path)
    options = parser.parse_args()
    logging.disable(logging.CRITICAL)
    script_index_cache.cache_directory = lambda: options.cache
    archive = asset = animations = None
    snapshots = {}

    def saved_archive(request):
        manifest = Path(request["manifest"])
        contents = Path(request["contents"])
        opcode_manifest = request.get("opcodeManifest")
        key = manifest, contents, opcode_manifest
        saved = snapshots.get(key)
        if saved is None:
            saved = SnapshotArchive(manifest, request["archive"], contents, options.cache, opcode_manifest)
            if len(snapshots) == 2:
                snapshots.pop(next(iter(snapshots)))
            snapshots[key] = saved
        return saved

    def saved_script_source(request):
        if request is None:
            return None
        try:
            saved = saved_archive(request)
            row = saved.keys[request["key"]]
            if (saved.records[row].extension not in SCRIPT_TYPES
                    and Path(request["archive"]).stem.lower() not in ("script", "script3")):
                return None
            return saved.load(row).text
        except (OSError, *BYTECODE_READ_ERRORS):
            return None

    for line in sys.stdin:
        try:
            request = json.loads(line)
            command = request["command"]
            if command == "exit":
                break
            if command in ("open", "preview", "extract", "animation", "mesh"):
                path = Path(request["path"])
                if archive is None or archive.path != path:
                    next_archive = Archive(path, progress)
                    if archive is not None:
                        archive.close()
                    archive = next_archive
                    asset = animations = None
            if command in ("tracker_stamp", "tracker_scan"):
                target = Path(request["path"])
                stamp = archive_stamp(target)
                if not stamp:
                    raise ValueError(f"Could not inspect files for {target.name}.")
                if command == "tracker_scan":
                    if stamp != request["stamp"]:
                        raise ValueError(f"{target.name} changed during capture. Capture again after the update.")
                    tracked = Archive(target, progress)
                    try:
                        with append_bundle(Path(request["contents"])) as bundle:
                            write_index(tracked, options.scratch / "tracking-index.json.gz", progress,
                                        bundle, read_export_entry)
                    finally:
                        tracked.close()
                    if archive_stamp(target) != stamp:
                        raise ValueError(f"{target.name} changed during capture. Capture again after the update.")
                send("tracker", stamp=stamp)
            elif command == "tracker_diff":
                before, after = request["before"], request["after"]
                include_text = request.get("includeText", True)
                before_text = request["beforeText"] if include_text else None
                after_text = request["afterText"] if include_text else None
                locations = locate_contents(Path(request["contents"]), (before, after, before_text, after_text))
                for side, digest in (("Before", before), ("After", after)):
                    if digest and digest not in locations:
                        raise FileNotFoundError(f"{side} bytes are missing from snapshot storage. "
                                                "Older snapshots only saved fingerprints.")
                old, new = locations.get(before), locations.get(after)
                text, decompiled = None, False
                if include_text:
                    try:
                        old_text = read_diff_text(locations.get(before_text, old))
                        new_text = read_diff_text(locations.get(after_text, new))
                    except OSError:
                        old_text = new_text = None
                    if before and old_text is None:
                        old_text = saved_script_source(request.get("beforeSaved"))
                        decompiled = old_text is not None
                    if after and new_text is None:
                        new_text = saved_script_source(request.get("afterSaved"))
                        decompiled |= new_text is not None
                    text = side_by_side_diff(old_text if before else "", new_text if after else "")
                send("tracker_diff", before=old, after=new, text=text, decompiled=decompiled and text is not None)
            elif command in ("tracker_preview", "tracker_animation", "tracker_mesh"):
                saved = saved_archive(request)
                row = saved.keys[request["key"]]
                directory = Path(request["directory"])
                if command == "tracker_preview":
                    send_preview(saved.load(row), directory)
                elif command == "tracker_mesh":
                    textures, defaults = saved.animation_reader().write_static_model(row, directory / "mesh.bin")
                    send("mesh", textures=textures, defaults=defaults)
                else:
                    reader = saved.animation_reader()
                    preview, textures, defaults = reader.write_model(row, int(request["model"]),
                                                                     directory / "animation.bin", progress)
                    send("animation", models=[saved.records[reader.rows[name]].name for name in preview.models],
                         textures=textures, defaults=defaults)
            elif command == "tracker_audio":
                directory = Path(request["directory"])
                sound = Asset("", "", (directory / "asset.bin").read_bytes(), audio_conversion=request["format"])
                _, data = sound.convert()
                (directory / "converted.bin").write_bytes(data)
                send("converted")
            elif command == "open":
                send("archive", path=str(archive.path), cached=archive.cached_index, rows=[
                    (record.name, record.extension, record.size, record.signature, record.offset,
                     record.part, record.script_candidate)
                    for record in archive.records
                ])
            elif command == "extract":
                name, data = read_export_entry(archive, int(request["row"]))
                (options.scratch / "asset.bin").write_bytes(data)
                send("extracted", name=name)
            elif command in ("animation", "mesh"):
                if animations is None:
                    animations = AnimationArchive(archive, read_export_entry)
                if command == "mesh":
                    textures, defaults = animations.write_static_model(int(request["row"]), options.scratch / "mesh.bin")
                    send("mesh", textures=textures, defaults=defaults)
                else:
                    preview, textures, defaults = animations.write_model(int(request["row"]), int(request["model"]),
                                                                          options.scratch / "animation.bin", progress)
                    send("animation", models=[archive.records[animations.rows[name]].name for name in preview.models],
                         textures=textures, defaults=defaults)
            elif command == "preview":
                asset = archive.load(int(request["row"]))
                send_preview(asset, options.scratch)
            elif command == "convert":
                if asset is None:
                    raise ValueError("Select an asset first.")
                extension, output = asset.convert()
                (options.scratch / "converted.bin").write_bytes(output)
                send("converted", extension=extension)
            else:
                raise ValueError("Unknown codec request.")
        except Exception as exc:
            send("error", message=str(exc) or type(exc).__name__)
    if archive is not None:
        archive.close()


if __name__ == "__main__":
    main()
