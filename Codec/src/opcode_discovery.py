"""Recover a NeoX Python 3.11 opcode map from the installed opcode module."""

from functools import lru_cache
from pathlib import Path

from xdis import opcode_311
from python_decompiler import read_python311


DECLARATION = ("LOAD_NAME", "LOAD_CONST", "LOAD_CONST", "PRECALL", "CALL", "POP_TOP")
HELPERS = {"def_op", "name_op", "jrel_op", "jabs_op"}
OPCODE_ENTRY_SIGNATURE = 0x6CCD676A  # Lib/opcode.pyc in the NeoX Python libraries.


def recover_opcode_profile(data, template):
    _, code, _ = read_python311(data)
    if Path(code.co_filename).name.lower() != "opcode.py":
        return None

    # Bootstrap instruction names from the constants adjacent to declarations,
    # then confirm every number in the actual calls, including reused constants.
    constants = code.co_consts
    hints = {number: name for name, number in zip(constants, constants[1:])
             if isinstance(name, str) and name in opcode_311.opmap and type(number) is int and 0 <= number < 256}
    if not set(DECLARATION).issubset(hints.values()):
        return None
    raw = code.co_code
    instructions = []
    offset = extended = 0
    while offset + 1 < len(raw):
        instruction, arg = raw[offset:offset + 2]
        name = hints.get(instruction)
        arg |= extended
        extended = arg << 8 if name == "EXTENDED_ARG" else 0
        if name != "EXTENDED_ARG":
            instructions.append((name, arg))
        offset += 2 * (1 + template["caches"].get(name, 0))

    recovered = {}
    for i in range(len(instructions) - len(DECLARATION) + 1):
        sequence = instructions[i:i + len(DECLARATION)]
        if tuple(name for name, _ in sequence) != DECLARATION:
            continue
        (helper, name_index, value_index, precall, call, _) = (arg for _, arg in sequence)
        if (precall, call) != (2, 2) or helper >= len(code.co_names) or code.co_names[helper] not in HELPERS:
            continue
        if max(name_index, value_index) >= len(constants):
            return None
        name, number = constants[name_index], constants[value_index]
        if (not isinstance(name, str) or name not in opcode_311.opmap
                or type(number) is not int or not 0 <= number < 256 or name in recovered):
            return None
        recovered[name] = number
    if (recovered.keys() != opcode_311.opmap.keys() or len(set(recovered.values())) != len(recovered)
            or raw[:2] != bytes((recovered["RESUME"], 0))):
        return None
    return {**{field: template[field] for field in ("caches", "operations", "has_argument")},
            "opcodes": {str(number): name for name, number in recovered.items()},
            "opcode_source": "opcode.pyc"}


@lru_cache(maxsize=12)
def installed_profile(path, size, modified, created):
    # File metadata invalidates a cached result when the game replaces its library.
    from assets import CachedNPKFile
    from core.npk.class_types import NPKEntryDataFlags
    from script_preview import BYTECODE_READ_ERRORS, opcode_profile

    try:
        reader = CachedNPKFile(str(path), None)
        with path.open("rb") as stream:
            for number, index in enumerate(reader.indices):
                if index.file_signature != OPCODE_ENTRY_SIGNATURE:
                    continue
                reader.load_entry(number, stream)
                entry = reader.entries[number]
                if not entry.data_flags & NPKEntryDataFlags.ERROR:
                    return recover_opcode_profile(entry.get_export_data(), opcode_profile())
    except (OSError, *BYTECODE_READ_ERRORS):
        pass
    return None
