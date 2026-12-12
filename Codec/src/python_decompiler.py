"""Translate NeoX instruction bytes and decompile them locally."""

import ast
from io import BytesIO
from pathlib import Path
import subprocess
import sys
from time import monotonic

from xdis import opcode_311
from xdis.unmarshal import VersionIndependentUnmarshaller


PYTHON_311_MAGIC = b"\xa7\r\r\n"
MODULE_DIR = Path(__file__).resolve().parent
DECOMPILER = (MODULE_DIR / ".decompiler" if getattr(sys, "frozen", False)
              else MODULE_DIR.parent / ".deps") / "pycdc.exe"


class PreviewUnmarshaller(VersionIndependentUnmarshaller):
    def t_tuple(self, save_ref, bytes_for_s=False):
        count = self.read_uint32()
        if count > self.fp.getbuffer().nbytes - self.fp.tell():
            raise ValueError("Invalid marshal tuple length.")
        # Build once. Repeated tuple concatenation stalls on large game data tables.
        _, reference = self.r_ref_reserve((), save_ref)
        items = tuple(self.r_object(bytes_for_s=bytes_for_s) for _ in range(count))
        return self.r_ref_insert(items, reference)

    def _reference_objects(self):
        # xdis snapshots all prior references for every code object for reserialization.
        # Previews only inspect code and patch instruction bytes in the original marshal data.
        return set()


def read_modern_code(payload, magic):
    reader = PreviewUnmarshaller(BytesIO(payload), int.from_bytes(magic[:2], "little"), bytes_for_s=False, code_objects={})
    return reader.load(), reader.code_to_file_offsets


def read_python311(data):
    payload = data[16:] if data.startswith(PYTHON_311_MAGIC) else data
    code, offsets = read_modern_code(payload, PYTHON_311_MAGIC)
    return payload, code, offsets


def standard_pyc(payload, offsets, profile, checkpoint):
    """Translate opcode bytes in place without reserializing the code objects."""
    names = {int(number): name for number, name in profile["opcodes"].items()}
    translated = bytearray(payload)
    originals = set()
    references = set()
    for code, (_, start) in offsets.items():
        checkpoint()
        raw = code.co_code
        if start < 5 or len(raw) % 2:
            raise ValueError("Invalid bytecode range.")
        tag = payload[start - 5] & 0x7F
        if tag == ord("r"):
            references.add(raw)
            continue
        if tag != ord("s") or payload[start:start + len(raw)] != raw:
            raise ValueError("Could not locate the original instruction bytes.")
        originals.add(raw)
        position = 0
        while position < len(raw):
            name = names.get(raw[position])
            if name is None:
                raise ValueError(f"Unknown NeoX opcode 0x{raw[position]:02X}.")
            translated[start + position] = opcode_311.opmap[name]
            position += 2 * (1 + profile["caches"].get(name, 0))
        if position != len(raw):
            raise ValueError("Incomplete inline cache in the bytecode.")
    if references - originals:
        raise ValueError("Could not resolve a shared instruction sequence.")
    return PYTHON_311_MAGIC + bytes(12) + translated


def format_literal(value, indent, prefix):
    compact = repr(value)
    if len(compact) + indent + len(prefix) < 100:
        return compact
    if isinstance(value, dict):
        opening, closing = "{", "}"
        entries = ((f"{key!r}: ", child) for key, child in value.items())
    elif isinstance(value, (tuple, list)):
        opening, closing = ("(", ")") if isinstance(value, tuple) else ("[", "]")
        entries = (("", child) for child in value)
    else:
        return compact
    nested_indent = indent + 4
    lines = [opening]
    for label, child in entries:
        rendered = format_literal(child, nested_indent, label)
        lines.append(f"{' ' * nested_indent}{label}{rendered},")
    lines.append(" " * indent + closing)
    return "\n".join(lines)


def format_data_assignments(source, tree, checkpoint):
    """Wrap long generated data literals while keeping other source as emitted."""
    lines = source.splitlines(keepends=True)
    for statement in reversed(tree.body):
        checkpoint()
        if (not isinstance(statement, ast.Assign) or len(statement.targets) != 1
                or not isinstance(statement.targets[0], ast.Name)
                or statement.lineno != statement.end_lineno
                or len(lines[statement.lineno - 1]) <= 110):
            continue
        try:
            literal = ast.literal_eval(statement.value)
        except (ValueError, TypeError, RecursionError):
            continue
        if isinstance(literal, (dict, list, tuple)):
            prefix = f"{statement.targets[0].id} = "
            lines[statement.lineno - 1] = f"{prefix}{format_literal(literal, 0, prefix)}\n"
    return "".join(lines)


def decompile(pyc, checkpoint):
    if not DECOMPILER.is_file():
        raise ValueError("The Python decompiler is missing. Rebuild the NXModel codec.")
    checkpoint()
    deadline = monotonic() + 15
    with subprocess.Popen(
        [str(DECOMPILER), "-"], stdin=subprocess.PIPE, stdout=subprocess.PIPE,
        stderr=subprocess.PIPE, creationflags=subprocess.CREATE_NO_WINDOW,
    ) as process:
        data = pyc
        try:
            while True:
                try:
                    output, diagnostics = process.communicate(input=data, timeout=0.15)
                    break
                except subprocess.TimeoutExpired:
                    data = None
                    checkpoint()
                    if monotonic() >= deadline:
                        raise ValueError("The decompiler timed out.")
        finally:
            if process.poll() is None:
                process.kill()
                process.communicate()
        if process.returncode:
            error = diagnostics.decode("utf-8", errors="replace").strip()
            raise ValueError(error.splitlines()[0][:240] if error else "The decompiler could not reconstruct this script.")
    checkpoint()
    source = output.decode("utf-8")
    try:
        tree = ast.parse(source)
    except (SyntaxError, ValueError, RecursionError) as exc:
        raise ValueError("The decompiler returned invalid Python.") from exc
    return format_data_assignments(source, tree, checkpoint)
