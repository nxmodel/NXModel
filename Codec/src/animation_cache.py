"""Fingerprint-checked Identity V animation cache stored beside archive indexes."""

from hashlib import sha256
import json
import os
from pathlib import Path
from tempfile import NamedTemporaryFile
from zipfile import BadZipFile
from zlib import error as ZlibError

import numpy as np


class AnimationCache:
    def __init__(self, archive_index, fingerprint):
        key = archive_index.name.removeprefix("archive-index-").removesuffix(".json.gz")
        self.prefix = archive_index.with_name(f"animation-cache-{key}-")
        self.version = f"1:{fingerprint}" if fingerprint else None

    def file(self, kind, key, extension):
        digest = sha256(key.encode()).hexdigest()
        return self.prefix.with_name(f"{self.prefix.name}{kind}-{digest}.{extension}")

    def read_json(self, kind, key=""):
        if self.version is None:
            return None
        try:
            document = json.loads(self.file(kind, key, "json").read_bytes())
            if document["version"] == self.version:
                return document["data"]
        except (OSError, ValueError, TypeError, KeyError):
            pass
        return None

    def write_json(self, kind, key, data):
        self.write(self.file(kind, key, "json"), lambda stream: stream.write(
            json.dumps({"version": self.version, "data": data}, separators=(",", ":")).encode()))

    def read_skin(self, key, joint_count):
        if self.version is None:
            return None
        try:
            with np.load(self.file("skin", key, "npz"), allow_pickle=False) as data:
                if data["version"].item() != self.version:
                    return None
                positions, faces, joints, weights, uv, materials = (
                    data[name] for name in ("positions", "faces", "joints", "weights", "uv", "materials"))
            n = len(positions)
            if (0 < n <= 65_536 and positions.shape == (n, 3) and positions.dtype == "<f4"
                    and 0 < faces.size <= 180_000 and faces.size % 3 == 0 and faces.dtype == "<i4"
                    and faces.min() >= 0 and faces.max() < n and joints.shape == (n, 4)
                    and joints.dtype == "<u2" and joints.max() <= joint_count
                    and weights.shape == (n, 4) and weights.dtype == "<f4"
                    and uv.shape == (n, 2) and uv.dtype == "<f4" and np.isfinite(uv).all()
                    and materials.shape == (faces.size // 3,) and materials.dtype == "<i4"
                    and np.isfinite(positions).all() and np.isfinite(weights).all()
                    and (weights >= 0).all() and np.allclose(weights.sum(axis=1), 1)):
                return positions, faces, joints, weights, uv, materials
        except (OSError, ValueError, TypeError, KeyError, EOFError, BadZipFile, ZlibError):
            pass
        return None

    def write_skin(self, key, geometry):
        positions, faces, joints, weights, uv, materials = geometry
        self.write(self.file("skin", key, "npz"), lambda stream: np.savez_compressed(
            stream, version=self.version, positions=positions, faces=faces, joints=joints, weights=weights,
            uv=uv, materials=materials))

    def write(self, destination, save):
        if self.version is None:
            return False
        temporary = None
        try:
            destination.parent.mkdir(parents=True, exist_ok=True)
            with NamedTemporaryFile(dir=destination.parent, prefix=self.prefix.name,
                                    suffix=".tmp", delete=False) as stream:
                temporary = Path(stream.name)
                save(stream)
            os.replace(temporary, destination)
            return True
        except OSError:
            return False
        finally:
            if temporary is not None:
                try:
                    temporary.unlink(missing_ok=True)
                except OSError:
                    pass
