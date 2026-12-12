"""Read Python source and bytecode without running game scripts."""

from dataclasses import dataclass
import dis
from functools import lru_cache
from importlib.util import MAGIC_NUMBER
from io import BytesIO
import json
from pathlib import Path
from reprlib import repr as short_repr
import re
from struct import error as StructError
import sys
from time import perf_counter

from xdis import get_opcode_module
from xdis.bytecode import Bytecode
from xdis.codetype import Code2, Code311
from xdis.unmarshal import load_code_and_get_file_offsets
from xdis.version_info import PYTHON_IMPLEMENTATION

from python_decompiler import PYTHON_311_MAGIC, decompile, read_modern_code, read_python311, standard_pyc
from opcode_discovery import installed_profile

LISTING_LIMIT = 256 * 1024
SCRIPT_TYPES = frozenset({"py", "pyc", "pyo", "nxs", "nxs3"})
UNKNOWN_INSTRUCTION = re.compile(r"^\s*\d+\s+OP_0x[0-9A-F]{2}\s")
BYTECODE_READ_ERRORS = (ValueError, EOFError, TypeError, IndexError, KeyError, AttributeError,
                        AssertionError, StructError, RecursionError, OverflowError)
STOCK_OPCODES = get_opcode_module(sys.version_info, PYTHON_IMPLEMENTATION)
STOCK_311 = get_opcode_module((3, 11), PYTHON_IMPLEMENTATION)


@dataclass(frozen=True, slots=True)
class BytecodePreview:
    listing: str
    source: str | None
    error: str
    filename: str
    elapsed_ms: int | None


@lru_cache(maxsize=2)
def opcode_profile(name="idv-opcode-map.json"):
    path = Path(__file__).with_name(name)
    return json.loads(path.read_text(encoding="utf-8"))


def onmyoji_profile_for(archive):
    if archive.name.casefold() != "script3.idx":
        return None
    profile = opcode_profile("onmyoji-opcode-map.json")
    for folder in archive.parents[:4]:
        try:
            version = (folder / "hash_version").read_text(encoding="utf-8").strip()
        except (OSError, UnicodeError):
            continue
        return profile if version == profile["hash_version"] else None
    return None


def profile_for(archive):
    onmyoji = onmyoji_profile_for(archive)
    if onmyoji is not None:
        return onmyoji
    profile = opcode_profile()
    for folder in archive.parents[:6]:
        try:
            version = (folder / "engine_version").read_text(encoding="utf-8").strip()
        except (OSError, UnicodeError):
            version = None
        for library in sorted((folder / "packages").glob("python*/Lib.npk")):
            try:
                stamp = library.stat()
            except OSError:
                continue
            if installed := installed_profile(library, stamp.st_size, stamp.st_mtime_ns, stamp.st_ctime_ns):
                return installed
        if version == profile["engine_version"]:
            return profile
    return None


def read_bytecode(data):
    magic = data[:4]
    header_size = 16 if magic in (PYTHON_311_MAGIC, MAGIC_NUMBER) else 0
    payload = data[header_size:]
    if len(payload) < 22 or payload[0] & 0x7F != ord("c") or payload[21] & 0x7F != ord("s"):
        return None

    # Archive code can have a different layout or opcode table than this interpreter.
    format_magic = MAGIC_NUMBER if magic == MAGIC_NUMBER else PYTHON_311_MAGIC
    try:
        code, _ = read_modern_code(payload, format_magic)
    except BYTECODE_READ_ERRORS:
        return None
    return code if isinstance(code, Code311) and isinstance(code.co_filename, str) else None


def read_legacy_code(data):
    # A Python 2 code object starts with four 32-bit fields and a byte string.
    if not data.startswith(b"c") or data[17:18] != b"s":
        return None
    size = int.from_bytes(data[18:22], "little", signed=True)
    if not 0 < size <= len(data) - 22:
        return None
    stream = BytesIO(data)
    try:
        root, _ = load_code_and_get_file_offsets(stream, 62211, code_objects={})
    except BYTECODE_READ_ERRORS:
        return None
    return root if isinstance(root, Code2) and stream.tell() == len(data) else None


def bytecode_filename(data):
    magic = data[:4]
    if magic not in (PYTHON_311_MAGIC, MAGIC_NUMBER) and data[:1] not in (b"c", b"\xe3"):
        return None
    legacy = read_legacy_code(data)
    if legacy is not None:
        return legacy.co_filename

    code = read_bytecode(data)
    return code.co_filename if code is not None else None


def code_objects(root):
    pending = [root]
    while pending:
        code = pending.pop()
        yield code
        pending.extend(value for value in reversed(code.co_consts) if isinstance(value, type(root)))


def operand(code, name, arg, offset, operations):
    try:
        if name in operations["constant"]:
            value = code.co_consts[arg]
            return f"<code {value.co_qualname}>" if isinstance(value, type(code)) else short_repr(value)
        if name in operations["name"]:
            if name == "LOAD_GLOBAL":
                return ("NULL + " if arg & 1 else "") + code.co_names[arg >> 1]
            return code.co_names[arg]
        if name in operations["local"]:
            return code.co_varnames[arg]
        if name in operations["free"]:
            cells = tuple(name for name in code.co_cellvars if name not in code.co_varnames)
            return (code.co_varnames + cells + code.co_freevars)[arg]
        if name in operations["compare"]:
            return dis.cmp_op[arg]
        if name in operations["relative_jump"]:
            delta = -arg if "BACKWARD" in name else arg
            return f"to {offset + 2 + delta * 2}"
        if name in operations["absolute_jump"]:
            return f"to {arg * 2}"
    except IndexError:
        return "[operand unavailable]"
    return ""


def instructions(code, profile, checkpoint):
    raw = code.co_code
    mapping = profile["opcodes"] if profile else {}
    names_with_arguments = profile["has_argument"] if profile else ()
    caches = profile["caches"] if profile else {}
    operations = profile["operations"] if profile else {}
    offset = extended = 0
    while offset + 1 < len(raw):
        checkpoint()
        op, low = raw[offset:offset + 2]
        name = mapping.get(str(op), f"OP_0x{op:02X}")
        arg = extended | low
        if name in names_with_arguments:
            value = operand(code, name, arg, offset, operations)
            yield f"{offset:6}  {name:<31} {arg:>6}" + (f"  {value}" if value else "")
        elif name.startswith("OP_0x"):
            yield f"{offset:6}  {name:<31} 0x{low:02X}"
        elif name != "CACHE":
            yield f"{offset:6}  {name}"
        extended = arg << 8 if name == "EXTENDED_ARG" else 0
        offset += 2 * (1 + caches.get(name, 0))


def bytecode_lines(code, profile, stock, checkpoint):
    for block in code_objects(code):
        checkpoint()
        yield ""
        yield f"{block.co_qualname}  (line {block.co_firstlineno})"
        if block.co_varnames:
            yield f"Locals: {', '.join(block.co_varnames)}"
        if block.co_names:
            yield f"Names: {', '.join(block.co_names)}"
        if block.co_consts:
            literals = [value for value in block.co_consts if not isinstance(value, type(block))]
            yield f"Constants: {short_repr(literals)}"
        if stock:
            try:
                for instruction in Bytecode(block, stock):
                    checkpoint()
                    yield f"{instruction.offset:6}  {instruction.opname:<31} {instruction.argrepr}"
                continue
            except BYTECODE_READ_ERRORS:
                yield "[Cannot decode this block. Raw instructions follow.]"
        yield from instructions(block, profile, checkpoint)


def inspect_bytecode(data, get_profile, checkpoint):
    magic = data[:4]
    profile = None if magic == MAGIC_NUMBER else get_profile()
    if profile:
        try:
            payload, code, offsets = read_python311(data)
            if not code.co_code or profile["opcodes"].get(str(code.co_code[0])) != "RESUME":
                profile = None
        except BYTECODE_READ_ERRORS:
            profile = None
    if not profile:
        code = read_bytecode(data)
        if code is None:
            return None
    stock = None
    if not profile:
        if magic == MAGIC_NUMBER and code.co_code[:2] == bytes((dis.opmap["RESUME"], 0)):
            stock = STOCK_OPCODES
        elif magic == PYTHON_311_MAGIC and code.co_code[:2] == bytes((STOCK_311.opmap["RESUME"], 0)):
            stock = STOCK_311
    source = None
    error = ""
    started = perf_counter()
    try:
        if profile:
            source = decompile(standard_pyc(payload, offsets, profile, checkpoint), checkpoint)
        elif stock:
            source = decompile(data, checkpoint)
        else:
            error = "Source reconstruction is unavailable for this bytecode format or build."
    except (OSError, ValueError) as exc:
        error = str(exc)
    elapsed_ms = round((perf_counter() - started) * 1000) if source is not None else None
    if source is not None:
        version = "3.11" if profile or stock is STOCK_311 else f"{sys.version_info.major}.{sys.version_info.minor}"
        source = f"# NXModel Python {version} (Decompile++)\n\n" + (source or "# No source statements.\n")
    if stock:
        heading = f"Python {'3.11' if stock is STOCK_311 else '3.12'} bytecode"
    elif profile:
        heading = "NeoX Python 3.11 bytecode"
    else:
        heading = "Raw bytecode. Opcode names are unavailable for this build or script format."
    lines = [code.co_filename, "", heading]
    size = sum(map(len, lines))
    unknown = 0
    for line in bytecode_lines(code, profile, stock, checkpoint):
        size += len(line) + 1
        if size > LISTING_LIMIT:
            lines.append("[Listing limited to 256 KiB]")
            break
        lines.append(line)
        if profile and UNKNOWN_INSTRUCTION.match(line):
            unknown += 1
    if unknown:
        lines[2] += f" · {unknown:,} unknown opcode{'s' if unknown != 1 else ''} shown by hex value"
    return BytecodePreview("\n".join(lines), source, error, code.co_filename, elapsed_ms)
