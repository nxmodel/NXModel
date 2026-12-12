"""Read legacy NeoX script metadata without importing or executing a script."""

from reprlib import repr as short_repr

from xdis.codetype import Code2

from script_preview import LISTING_LIMIT, read_legacy_code


def inspect_legacy(data):
    root = read_legacy_code(data)
    if root is None:
        return None

    lines = [root.co_filename, "", "Legacy NeoX Python bytecode", "Instruction bytes shown without opcode names."]
    remaining = LISTING_LIMIT
    pending = [root]
    seen = set()
    while pending:
        block = pending.pop()
        if id(block) in seen:
            continue
        seen.add(id(block))
        constants = [value for value in block.co_consts if not isinstance(value, Code2)]
        for line in block_lines(block, constants):
            remaining -= len(line) + 1
            if remaining <= 0:
                lines.append("[Listing limited to 256 KiB]")
                return "\n".join(lines)
            lines.append(line)
        pending.extend(value for value in reversed(block.co_consts) if isinstance(value, Code2))
    return "\n".join(lines)


def block_lines(block, constants):
    yield ""
    yield f"{block.co_name}  (line {block.co_firstlineno})"
    if block.co_varnames:
        yield f"Locals: {short_repr(block.co_varnames)}"
    if block.co_names:
        yield f"Names: {short_repr(block.co_names)}"
    if constants:
        yield f"Constants: {short_repr(constants)}"
    for offset in range(0, len(block.co_code), 16):
        yield f"{offset:6}  {block.co_code[offset:offset + 16].hex(' ').upper()}"
