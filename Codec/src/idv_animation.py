"""Identity V RAWANIMA tracks and explicitly bound, skinned model previews."""

import base64
from dataclasses import dataclass
from hashlib import sha256
import json
from io import BytesIO
import math
import posixpath as path
import struct
from xml.etree import ElementTree as xml

import numpy as np
from PIL import Image, UnidentifiedImageError
from PIL.PngImagePlugin import PngInfo
from assets import TEXTURES
from core.images import convert_image
from core.mesh_loader.loader import MeshLoader
from core.mesh_loader.parsers import MeshParser0
from animation_cache import AnimationCache


def resource_path(name):
    name = path.normpath(name.replace("\\", "/")).lower()
    # Archive indexes expose chr/boss, chr/player, and similar roots as chr_boss, chr_player, etc.
    prefix, _, suffix = name.partition("/")
    if prefix == "chr":
        name = "chr_" + suffix
    return name


def reference(owner, name):
    name = name.replace("\\", "/")
    if name.lower().startswith(("chr/", "chr_", "scene/", "section/", "fx/")):
        return resource_path(name)
    return resource_path(path.join(path.dirname(owner), name))


@dataclass(slots=True)
class Clip:
    skeleton: str
    fps: float
    duration: float
    tracks: dict


def read_clip(data):
    if len(data) < 44 or data[:8] != b"RAWANIMA":
        raise ValueError("This Identity V animation format is unsupported.")
    length = struct.unpack_from("<I", data, 40)[0]
    offset = 44 + length
    if not 0 < length <= 4096 or offset != struct.unpack_from("<I", data, 20)[0]:
        raise ValueError("Invalid animation skeleton reference.")
    skeleton = data[44:offset].decode("utf-8")
    chunks = {}
    while offset + 8 <= len(data):
        tag, size = struct.unpack_from("<4sI", data, offset)
        if not any(tag):
            break
        offset += 8
        if size > len(data) - offset:
            raise ValueError("Truncated animation chunk.")
        chunks[tag] = memoryview(data)[offset:offset + size]
        offset += size

    header, keys, names = (chunks.get(tag, b"") for tag in (b"HEAD", b"DATA", b"NAME"))
    if len(header) < 8 or not keys or keys[0] != 4 or len(names) < 4:
        raise ValueError("This Identity V animation compression format is unsupported.")
    fps, duration = struct.unpack_from("<ff", header)
    if not (0 < fps <= 240 and 0 <= duration <= 3600):
        raise ValueError("Invalid animation timing.")
    count = struct.unpack_from("<I", names)[0]
    if not 1 < count <= 4097:
        raise ValueError("Invalid animation joint count.")

    name_offset, key_offset = 4, 1
    tracks = {}
    for joint in range(count):
        length = struct.unpack_from("<I", names, name_offset)[0]
        name_offset += 4
        if length > len(names) - name_offset:
            raise ValueError("Truncated animation joint name.")
        name = bytes(names[name_offset:name_offset + length]).decode("utf-8")
        name_offset += length
        if joint == 0:  # The NAME chunk starts with the clip name.
            continue
        channels = []
        for value in ("<H3e", "<H3e", "<HI"):
            key_count = struct.unpack_from("<H", keys, key_offset)[0]
            key_offset += 2
            end = key_offset + struct.calcsize(value) * key_count
            if end > len(keys):
                raise ValueError("Truncated animation joint keys.")
            samples = list(struct.iter_unpack(value, keys[key_offset:end]))
            if any(a[0] >= b[0] for a, b in zip(samples, samples[1:])):
                raise ValueError("Invalid animation key times.")
            channels.append(samples)
            key_offset = end
        if not name or name in tracks:
            raise ValueError("Invalid animation joint name.")
        tracks[name] = channels
    if any(keys[key_offset:]):
        raise ValueError("Unsupported animation track data.")
    return Clip(skeleton, fps, duration, tracks)


def unpack_rotation(key):
    # The largest component is positive and omitted. The other three follow it cyclically.
    omitted = key >> 30
    values = [0.0] * 4
    for i, shift in enumerate((20, 10, 0), 1):
        values[(omitted + i) % 4] = (((key >> shift) & 1023) - 512) / (511 * math.sqrt(2))
    values[omitted] = math.sqrt(max(0, 1 - sum(x * x for x in values)))
    return values


def interpolate(keys, times, rest, rotation=False):
    if not keys:
        return np.broadcast_to(rest, (len(times), len(rest)))
    if rotation:
        keys = [(frame, *unpack_rotation(key)) for frame, key in keys]
    table = np.asarray(keys, dtype=np.float32)
    values = table[:, 1:]
    if len(keys) == 1:
        return np.broadcast_to(values[0], (len(times), len(rest)))
    if rotation:
        # Flip equivalent quaternions before interpolation across a sign change.
        signs = np.where(np.sum(values[1:] * values[:-1], axis=1) < 0, -1, 1)
        values = values * np.r_[1, np.cumprod(signs)][:, None]
    result = np.stack([np.interp(times, table[:, 0], component) for component in values.T], axis=1)
    if rotation:
        result /= np.linalg.norm(result, axis=1, keepdims=True)
    return result


def transforms(translation, rotation, scale):
    x, y, z, w = rotation.T
    result = np.zeros((len(x), 4, 4), dtype=np.float32)
    result[:, 0, :3] = np.stack((1 - 2 * (y*y + z*z), 2 * (x*y - z*w), 2 * (x*z + y*w)), axis=1)
    result[:, 1, :3] = np.stack((2 * (x*y + z*w), 1 - 2 * (x*x + z*z), 2 * (y*z - x*w)), axis=1)
    result[:, 2, :3] = np.stack((2 * (x*z - y*w), 2 * (y*z + x*w), 1 - 2 * (x*x + y*y)), axis=1)
    result[:, :3, :3] *= scale[:, None, :]
    result[:, :3, 3] = translation
    result[:, 3, 3] = 1
    return result


def skin_poses(clip, skeleton):
    names = skeleton["joint_names"]
    parents = skeleton["joint_parent_indices"]
    count = len(names)
    if (not 0 < count <= 4096 or len(parents) != count
            or any(parent < -1 or parent >= i for i, parent in enumerate(parents))
            or len(set(names)) != count or not set(clip.tracks).issubset(names)):
        raise ValueError("The clip joint names do not match its referenced skeleton.")
    rest = np.frombuffer(base64.b64decode(skeleton["reference_pose"], validate=True), dtype="<f4")
    if len(rest) != count * 12 or not np.isfinite(rest).all():
        raise ValueError("Invalid skeleton reference pose.")
    rest = rest.reshape(-1, 12)
    # Fit the sampled joint matrices into 32 MiB for long clips and large rigs.
    frame_count = min(max(1, round(clip.duration * clip.fps) + 1), max(1, 700_000 // (count + 1)))
    times = np.linspace(0, clip.duration * clip.fps, frame_count)
    world = np.empty((frame_count, count, 4, 4), dtype=np.float32)
    bind = transforms(rest[:, :3], rest[:, 4:8], rest[:, 8:11])
    for i, (name, parent) in enumerate(zip(names, parents)):
        translation, scale, rotation = clip.tracks.get(name, ([], [], []))
        pose = transforms(interpolate(translation, times, rest[i, :3]),
                          interpolate(rotation, times, rest[i, 4:8], rotation=True),
                          interpolate(scale, times, rest[i, 8:11]))
        if parent >= 0:
            bind[i] = bind[parent] @ bind[i]
            pose = world[:, parent] @ pose
        world[:, i] = pose

    skin = world @ np.linalg.inv(bind)
    if not np.isfinite(skin).all():
        raise ValueError("Invalid animation pose.")
    # Use identity for unbound joints and vertices with no weights.
    matrices = np.empty((frame_count, count + 1, 3, 4), dtype="<f4")
    matrices[:, :count] = skin[:, :, :3]
    matrices[:, count] = np.eye(4)[:3]
    return matrices


def read_skin(data, model):
    n = len(model.mesh.position)
    bones = model.bones
    if not model.has_bones or not n or not bones.names:
        raise ValueError("This model has no skin.")
    joints, weights = np.asarray(bones.joints), np.asarray(bones.weights, dtype="<f4")
    if model.version == 4 and model.type == 3:
        # Type 3 adds four bytes per vertex before the joint stream. The mesh loader
        # accounts for them when identifying the layout but skips neither the stream nor its bytes.
        count = struct.unpack_from("<H", data, 12)[0]
        extra_flag = 14 + (2 + 32) * count
        table_pointer = extra_flag + 2 + (64 + (28 if data[extra_flag] else 0)) * count
        table = struct.unpack_from("<I", data, table_pointer)[0]
        start = table - 36 - 24 * n
        if table_pointer < start and table <= len(data):
            joints = np.frombuffer(data, dtype="<u2", count=4*n, offset=start).reshape(-1, 4)
            weights = np.frombuffer(data, dtype="<f4", count=4*n, offset=start + 8*n).reshape(-1, 4)
    if (joints.shape != (n, 4) or weights.shape != (n, 4) or not np.isfinite(weights).all()
            or (weights < 0).any() or not (weights > 0).any()
            or ((weights > 0) & ((joints < 0) | (joints >= len(bones.names)))).any()):
        raise ValueError("The model skin could not be decoded.")
    return joints, weights


@dataclass(slots=True)
class Preview:
    duration: float
    models: list
    matrices: np.ndarray


class PreviewMeshParser(MeshParser0):
    def _standardize_mesh_data(self, model):
        self.parts = model["mesh"]["extra"]
        return super()._standardize_mesh_data(model)


class AnimationArchive:
    def __init__(self, archive, read):
        self.archive = archive
        self.read = read
        self.cache = AnimationCache(archive.index_cache_file, archive.index_fingerprint)
        self.rows = {}
        self.model_rows = None
        self.rigs = {}
        self.last_skin = (None, None)
        self.clip_row = None
        self.preview = None
        for i, row in enumerate(archive.records):
            if row.extension in ("animation", "cpdanimation", "skeleton", "gim", "mesh", "mtg", "mtl") or row.extension in TEXTURES:
                self.rows.setdefault(resource_path(row.name), i)

    def data(self, row):
        return self.read(self.archive, row)[1]

    def prepare(self, row, progress):
        if self.clip_row == row:
            return self.preview
        entry = self.archive.records[row]
        data = self.data(row)
        clip_path = resource_path(entry.name)
        if not data.startswith(b"RAWANIMA"):
            metadata = json.loads(data)
            dependencies = metadata.get("_FileHeader", {}).get("Dependices", [])
            links = {reference(clip_path, name) for name in dependencies
                     if isinstance(name, str) and name.lower().endswith(".cpdanimation")}
            if len(links) != 1 or (clip_path := next(iter(links))) not in self.rows:
                raise ValueError("The animation's compressed clip is unavailable in this archive.")
            data = self.data(self.rows[clip_path])
        clip = read_clip(data)
        target = reference(clip_path, clip.skeleton)
        if target not in self.rows:
            raise ValueError("The clip's referenced skeleton is unavailable in this archive.")
        rig = self.rigs.get(target)
        if rig is None:
            cached = self.cache.read_json("rig", target)
            if (isinstance(cached, dict) and isinstance(cached.get("skeleton"), dict)
                    and self.valid_models(cached.get("models"))):
                rig = cached["skeleton"], cached["models"]
        skeleton = rig[0] if rig is not None else json.loads(self.data(self.rows[target]))
        if rig is not None and not rig[1]:
            raise ValueError("No supported model in this archive references the clip's skeleton.")
        matrices = skin_poses(clip, skeleton)
        if rig is None:
            models = self.check_models(target, skeleton, progress)
            rig = skeleton, models
            self.cache.write_json("rig", target, {"skeleton": skeleton, "models": models})
        self.rigs[target] = rig
        _, models = rig
        if not models:
            raise ValueError("No supported model in this archive references the clip's skeleton.")
        self.preview = Preview(clip.duration, models, matrices)
        self.target = target
        self.skeleton = skeleton
        self.clip_row = row
        return self.preview

    def valid_models(self, models):
        return isinstance(models, list) and all(isinstance(name, str) and name.endswith(".mesh")
                                                and name in self.rows for name in models)

    def check_models(self, target, skeleton, progress):
        if self.model_rows is None:
            self.index_models(progress)
        primary = path.splitext(target)[0] + ".mesh"
        matches = sorted(self.model_rows.get(target, []),
                         key=lambda name: (name != primary, self.archive.records[self.rows[name]].name))
        models = []
        first_skin = None
        for number, name in enumerate(matches, 1):
            progress("Checking model skins", number, len(matches))
            try:
                self.geometry(target, name, skeleton)
            except (ValueError, KeyError, IndexError, struct.error):
                continue
            models.append(name)
            if first_skin is None:
                first_skin = self.last_skin
        if first_skin is not None:
            self.last_skin = first_skin
        return models

    def index_models(self, progress):
        cached = self.cache.read_json("bindings")
        if isinstance(cached, dict) and all(self.valid_models(group) for group in cached.values()):
            self.model_rows = cached
            return
        candidates = [(name, row) for name, row in self.rows.items()
                      if name.endswith(".gim") and name[:-4] + ".mesh" in self.rows]
        models = {}
        for number, (name, row) in enumerate(candidates, 1):
            if number % 64 == 1:
                progress("Finding model skeleton bindings", number, len(candidates))
            try:
                root = xml.fromstring(self.data(row))
            except (ValueError, xml.ParseError):
                continue
            link = root.find("./SkeletonFile/FileName")
            value = link.get("Value") if link is not None else None
            if value:
                mesh = name[:-4] + ".mesh"
                models.setdefault(reference(name, value), []).append(mesh)
        self.model_rows = models
        self.cache.write_json("bindings", "", models)

    def geometry(self, target, name, skeleton):
        key = f"{target}\n{name}"
        if self.last_skin[0] == key:
            return self.last_skin[1]
        geometry = self.cache.read_skin(key, len(skeleton["joint_names"]))
        if geometry is None:
            geometry = self.decode_geometry(name, skeleton)
            self.cache.write_skin(key, geometry)
        self.last_skin = key, geometry
        return geometry

    def decode_geometry(self, name, skeleton):
        data = self.data(self.rows[name])
        parser = PreviewMeshParser()
        try:
            model = parser.parse(data)
            parts = parser.parts
        except Exception:
            model = MeshLoader().load_from_bytes(data)
            parts = []
        if model is None:
            raise ValueError("This model could not be decoded.")
        joints, weights = read_skin(data, model)
        bones = model.bones
        surface, vertices = self.preview_geometry(name, model.mesh, parts)
        names = {name.replace(" ", "_"): i for i, name in enumerate(skeleton["joint_names"])}
        mapping = np.full(len(bones.names), len(names), dtype="<u2")
        for i, name in enumerate(bones.names):
            # Extra mesh bones follow the nearest animated ancestor in their bind pose.
            ancestor = i
            while 0 <= ancestor < len(mapping):
                if bones.names[ancestor] in names:
                    mapping[i] = names[bones.names[ancestor]]
                    break
                parent = bones.parents[ancestor]
                if parent >= ancestor:
                    break
                ancestor = parent
        joints = joints[vertices]
        weights = weights[vertices].copy()
        totals = weights.sum(axis=1, keepdims=True)
        weights /= np.where(totals > 0, totals, 1)
        mapped = mapping[np.where(weights > 0, joints, 0)]
        mapped[weights == 0] = len(names)
        if not (mapped < len(names)).any():
            raise ValueError("The model has no skin weights on the referenced skeleton.")
        weights[totals[:, 0] == 0, 0] = 1
        positions, faces, uv, materials = surface
        return positions, faces, mapped, weights, uv, materials

    def preview_geometry(self, name, mesh, parts):
        positions = np.asarray(mesh.position, dtype="<f4")
        faces = np.asarray(mesh.face, dtype="<i4")
        if not np.isfinite(positions).all() or not len(faces) or faces.min() < 0 or faces.max() >= len(positions):
            raise ValueError("Invalid model geometry.")
        uv, materials = self.surface(name, parts, mesh, len(faces))
        stride = 1
        if len(faces) > 60_000 or not (materials >= 0).any():
            stride = max(1, (len(faces) + 5999) // 6000)
            materials.fill(-1)
        faces = faces[::stride]
        vertices, remapped = np.unique(faces, return_inverse=True)
        return (positions[vertices], remapped.astype("<i4"), uv[vertices], materials[::stride]), vertices

    def read_xml(self, name):
        if name in self.rows:
            try:
                return xml.fromstring(self.data(self.rows[name]))
            except (ValueError, xml.ParseError):
                pass
        return None

    def surface(self, name, parts, mesh, faces):
        count = len(mesh.position)
        uv = np.zeros((count, 2), dtype="<f4")
        materials = np.full(faces, -1, dtype="<i4")
        if (not parts or sum(p[0] for p in parts) != count or sum(p[1] for p in parts) != faces
                or sum(p[0] * p[2] for p in parts) != len(mesh.uv)):
            return uv, materials
        gim = self.read_xml(name[:-5] + ".gim")
        if gim is None:
            return uv, materials
        vertex = face = offset = 0
        for i, (vertices, triangles, layers, _) in enumerate(parts):
            slot = gim.find(f"./SubMesh/Sub{i}")
            material = slot.get("MtlIdx", "") if slot is not None else ""
            if layers and material.isascii() and material.isdecimal() and len(material) <= 4:
                coords = np.asarray(mesh.uv[offset:offset + vertices], dtype="<f4")
                if np.isfinite(coords).all():
                    uv[vertex:vertex + vertices] = coords
                    materials[face:face + triangles] = int(material)
            vertex += vertices
            face += triangles
            offset += vertices * layers
        return uv, materials

    def model_textures(self, name, slots, scratch):
        materials = self.cache.read_json("materials", name)
        if materials is None:
            materials = {}
            group_path = name[:-5] + ".mtg"
            group = self.read_xml(group_path)
            if group is not None:
                for entry in group.findall("./MaterialGroup/*"):
                    if not entry.tag.startswith("Material_") or not entry.get("Path"):
                        continue
                    slot = entry.tag.removeprefix("Material_")
                    material_path = reference(group_path, entry.get("Path"))
                    material = self.read_xml(material_path)
                    if material is None:
                        continue
                    refs = {}
                    for parameter in material.findall(".//ParamTable/*"):
                        value = parameter.get("Value", "")
                        if path.splitext(value)[1].lower().lstrip(".") not in TEXTURES:
                            continue
                        for texture in (resource_path(value), reference(material_path, value)):
                            stem = path.splitext(texture)[0]
                            resolved = next((candidate for candidate in (texture, stem + ".dds", stem + ".cbk")
                                             if candidate in self.rows), None)
                            if resolved is not None:
                                refs[parameter.tag] = resolved
                                break
                    materials[slot] = refs
            self.cache.write_json("materials", name, materials)

        textures = {}
        defaults = {}
        for slot in slots:
            for role, texture in materials.get(str(slot), {}).items():
                if texture not in textures:
                    image = self.texture_image(texture, scratch)
                    if image is None:
                        continue
                    textures[texture] = {"path": texture, "file": image, "slots": []}
                if slot not in textures[texture]["slots"]:
                    textures[texture]["slots"].append(slot)
                if role == "Tex0":
                    defaults[slot] = texture
        return list(textures.values()), defaults

    def texture_image(self, name, scratch):
        destination = self.cache.file("texture", name, "png")
        try:
            if self.cache.version and destination.is_file():
                with Image.open(destination) as image:
                    if image.info.get("nxmodel-cache") == self.cache.version:
                        image.verify()
                        return str(destination)
        except (OSError, ValueError, SyntaxError):
            pass
        try:
            data = self.data(self.rows[name])
            try:
                image = Image.open(BytesIO(data))
            except (UnidentifiedImageError, NotImplementedError):
                image = convert_image(data, path.splitext(name)[1][1:])
            image = image.convert("RGBA")
            image.thumbnail((1024, 1024))
            metadata = PngInfo()
            metadata.add_text("nxmodel-cache", self.cache.version or "")
            if not self.cache.write(destination, lambda stream: image.save(stream, format="PNG", pnginfo=metadata)):
                destination = scratch / f"animation-texture-{sha256(name.encode()).hexdigest()}.png"
                image.save(destination)
            return str(destination)
        except (ValueError, OSError, NotImplementedError, Image.DecompressionBombError):
            return None

    def textures_for_surface(self, name, materials, scratch):
        slots = [int(slot) for slot in np.unique(materials) if slot >= 0]
        return self.model_textures(name, slots, scratch) if slots else ([], {})

    def write_static_model(self, row, destination):
        name = resource_path(self.archive.records[row].name)
        if name[:-5] + ".gim" not in self.rows or name[:-5] + ".mtg" not in self.rows:
            return [], {}
        parser = PreviewMeshParser()
        try:
            model = parser.parse(self.data(row))
            surface, _ = self.preview_geometry(name, model.mesh, parser.parts)
        except (ValueError, KeyError, IndexError, struct.error, NotImplementedError):
            return [], {}
        positions, faces, _, materials = surface
        textures, defaults = self.textures_for_surface(name, materials, destination.parent)
        if textures:
            with destination.open("wb") as file:
                file.write(struct.pack("<II", len(positions), faces.size // 3))
                for block in surface:
                    file.write(block.tobytes())
        return textures, defaults

    def write_model(self, row, model, destination, progress):
        preview = self.prepare(row, progress)
        if not 0 <= model < len(preview.models):
            raise ValueError("Select a model bound to this animation's skeleton.")
        geometry = self.geometry(self.target, preview.models[model], self.skeleton)
        positions, faces, joints, weights, uv, materials = geometry
        frames, bones = preview.matrices.shape[:2]
        with destination.open("wb") as file:
            file.write(struct.pack("<IIIIf", len(positions), faces.size // 3, frames, bones, preview.duration))
            for block in (positions, faces, uv, materials, joints, weights, preview.matrices):
                file.write(block.tobytes())
        textures, defaults = self.textures_for_surface(preview.models[model], materials, destination.parent)
        return preview, textures, defaults
