"""Merges a home seed's settings file into the sandbox's copy of it, for sync-seed.sh.

The seed's keys win, key by key at any depth, and the sandbox's other keys stay, so settings an agent saves for
itself (a theme, a model, a trusted folder) outlive the next start. A value that isn't a table on both sides, arrays
included, is the seed's whole. A JSON seed's null removes the key, as in a JSON merge patch (RFC 7386), so a seed can
clear what the sandbox added; TOML has no null. OWNED names a key the seed owns whole, such as an MCP server map: the
merged file has the seed's value, or none where the seed has none.

Usage: merge-settings.py json|toml SEED SANDBOX [OWNED]

Replaces SANDBOX with the merged file, written beside it and renamed over it, keeping its permission bits, and leaves
it alone when the merge changes nothing. SANDBOX is agent-writable and may be swapped as this runs: it's opened
without following a symlink or blocking on a FIFO, read only if it's a regular file, and never written through. Where
it's missing, or isn't a regular file holding an object (a table) of settings, the seed is merged into nothing, which
is the seed's own text unless that holds a null to drop, and replaces whatever is there. Exits 0 when SANDBOX is
written or already merged, SEED_UNREADABLE when the seed's copy isn't an object of settings, so the caller replaces
the sandbox's copy with the seed's as it did before files were merged, and FAILED on any other failure, which the
caller also falls back from. TOML comments aren't kept where the sandbox's copy is merged: the merged file is written
afresh from both files' values.
"""

import datetime
import json
import math
import os
import re
import secrets
import stat
import sys

SEED_UNREADABLE = 10
FAILED = 12

# Far beyond any agent's settings; an agent can make its own copy as large as it likes.
MAX_BYTES = 16 * 1024 * 1024

BARE_KEY = re.compile(r"[A-Za-z0-9_-]+\Z")
ESCAPES = {'"': '\\"', "\\": "\\\\", "\b": "\\b", "\t": "\\t", "\n": "\\n", "\f": "\\f", "\r": "\\r"}
TOML_HEADER = "# Merged by Pen from the home seed: the seed's settings replace these at each start.\n"


class Unreadable(Exception):
    pass


def read_bytes(path):
    """Reads a regular file without following a symlink at it or blocking on a FIFO, keeping its permission bits."""
    try:
        fd = os.open(path, os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK | os.O_CLOEXEC)
    except OSError as error:
        raise Unreadable() from error
    with os.fdopen(fd, "rb") as file:
        info = os.fstat(fd)
        if not stat.S_ISREG(info.st_mode) or info.st_size > MAX_BYTES:
            raise Unreadable()
        data = file.read(MAX_BYTES + 1)
        if len(data) > MAX_BYTES:
            raise Unreadable()
        return data, stat.S_IMODE(info.st_mode)


def reject_constant(name):
    raise ValueError(f"{name} isn't JSON")


def finite_float(text):
    value = float(text)
    if math.isinf(value):
        raise ValueError(f"{text} is too large to write back as JSON")
    return value


def parse(kind, data):
    """Parses a settings file's top-level object."""
    try:
        if kind == "toml":
            import tomllib  # Python 3.11 and later: JSON merges don't need it

            return tomllib.loads(data.decode("utf-8"))
        value = json.loads(data.decode("utf-8"), parse_constant=reject_constant, parse_float=finite_float)
    except (ValueError, RecursionError) as error:
        raise Unreadable() from error
    if not isinstance(value, dict):
        raise Unreadable()
    return value


def merge(base, seed):
    """Merges seed into base, seed winning: tables merge key by key, None removes a key, anything else is replaced
    whole."""
    merged = dict(base)
    for key, value in seed.items():
        if value is None:
            merged.pop(key, None)
        elif isinstance(value, dict) and isinstance(merged.get(key), dict):
            merged[key] = merge(merged[key], value)
        else:
            merged[key] = drop_nulls(value)
    return merged


def drop_nulls(value):
    """Gives a seed value as a merge patch adds it where the sandbox has no table: without its tables' null keys."""
    if isinstance(value, dict):
        return {key: drop_nulls(item) for key, item in value.items() if item is not None}
    return value


def toml_string(text):
    out = ['"']
    for char in text:
        if char in ESCAPES:
            out.append(ESCAPES[char])
        elif ord(char) < 0x20 or ord(char) == 0x7F:
            out.append(f"\\u{ord(char):04x}")
        else:
            out.append(char)
    out.append('"')
    return "".join(out)


def toml_key(key):
    return key if BARE_KEY.match(key) else toml_string(key)


def toml_value(value):
    """Formats a value inline: tables become inline tables."""
    if isinstance(value, bool):
        return "true" if value else "false"
    if isinstance(value, int):
        return str(value)
    if isinstance(value, float):
        if math.isnan(value):
            return "nan"
        if math.isinf(value):
            return "inf" if value > 0 else "-inf"
        return repr(value)
    if isinstance(value, str):
        return toml_string(value)
    if isinstance(value, (datetime.datetime, datetime.date, datetime.time)):
        return value.isoformat()
    if isinstance(value, list):
        return "[" + ", ".join(toml_value(item) for item in value) + "]"
    if isinstance(value, dict):
        return "{" + ", ".join(f"{toml_key(k)} = {toml_value(v)}" for k, v in value.items()) + "}"
    raise TypeError(f"no TOML form for {type(value).__name__}")


def is_table_array(value):
    return isinstance(value, list) and len(value) > 0 and all(isinstance(item, dict) for item in value)


def write_table(table, path, lines):
    """Writes a table's own values, then its tables and arrays of tables under headers of their full paths."""
    for key, value in table.items():
        if not isinstance(value, dict) and not is_table_array(value):
            lines.append(f"{toml_key(key)} = {toml_value(value)}")
    for key, value in table.items():
        inner = path + [toml_key(key)]
        if isinstance(value, dict):
            lines += ["", "[" + ".".join(inner) + "]"]
            write_table(value, inner, lines)
        elif is_table_array(value):
            for item in value:
                lines += ["", "[[" + ".".join(inner) + "]]"]
                write_table(item, inner, lines)


def format_settings(kind, settings):
    if kind == "json":
        return json.dumps(settings, indent=2, ensure_ascii=False, allow_nan=False) + "\n"
    lines = []
    write_table(settings, [], lines)
    while lines and lines[0] == "":
        lines.pop(0)
    return TOML_HEADER + "\n".join(lines) + "\n"


def replace(path, data, mode):
    """Writes data to a new file beside path and renames it over path, which a symlink there doesn't redirect."""
    directory, name = os.path.split(path)
    temporary = os.path.join(directory, f".{name}.pen-{secrets.token_hex(6)}")
    fd = os.open(temporary, os.O_WRONLY | os.O_CREAT | os.O_EXCL | os.O_NOFOLLOW | os.O_CLOEXEC, 0o600)
    try:
        with os.fdopen(fd, "wb") as file:
            file.write(data)
            os.fchmod(file.fileno(), mode)
        os.replace(temporary, path)
    except BaseException:
        try:
            os.unlink(temporary)
        except OSError:
            pass
        raise


def run(kind, seed_path, sandbox_path, owned):
    try:
        seed_data, seed_mode = read_bytes(seed_path)
        seed = parse(kind, seed_data)
    except Unreadable:
        return SEED_UNREADABLE
    try:
        data, mode = read_bytes(sandbox_path)
        sandbox = parse(kind, data)
    except Unreadable:
        # Missing, broken, or something other than a regular file: the seed's copy replaces it.
        data, mode, sandbox = None, seed_mode, None
    merged = merge(sandbox if sandbox is not None else {}, seed)
    if owned is not None:
        merged.pop(owned, None)
        if seed.get(owned) is not None:
            merged[owned] = drop_nulls(seed[owned])
    if sandbox is None and merged == seed:
        text = seed_data  # with its comments and layout
    else:
        text = format_settings(kind, merged).encode("utf-8")
    if text != data:
        replace(sandbox_path, text, mode)
    return 0


def main(args):
    if len(args) not in (3, 4) or args[0] not in ("json", "toml"):
        print("usage: merge-settings.py json|toml SEED SANDBOX [OWNED]", file=sys.stderr)
        return FAILED
    try:
        return run(args[0], args[1], args[2], args[3] if len(args) == 4 else None)
    except Exception as error:  # one line in the session's start, not a traceback
        print(f"pen-entrypoint: merging {args[2]}: {type(error).__name__}: {error}", file=sys.stderr)
        return FAILED


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
