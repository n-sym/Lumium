"""Sanity-check the mod's hjson localisation files.

Usage:  python tools/l10n_check.py [root]        (root defaults to the repo root)

Five things are checked, because all five fail silently at runtime:

1. KEY PARITY      every key in en-US exists in every other culture and vice versa.
                   tModLoader falls back to en-US per key, so a missing key is not a
                   crash - it is one English label in the middle of a translated panel.
2. PLACEHOLDERS    the same key uses the same {0}/{1:F2} arguments in every culture.
                   A translation that drops or reorders an argument throws at format
                   time and turns one row into a blank label.
3. CODE REFERENCES every literal key handed to Loc.Tr / QualityPanel.Tr exists in
                   en-US. Interpolated lookups ("...{val}") are expanded for the
                   enumerated tables the panel uses; anything else is skipped.
4. INDEXED TABLES  the tables that are composed by index in C# (enum labels, sky
                   tracks / modes / sliders) have no holes: the prefix check alone
                   cannot see a missing UI.Enums.RelightDbg.13.
5. DUPLICATE KEYS  hjson silently keeps the last value of a repeated key, so a
                   copy-pasted block loses a translation without any error.

Keys that exist but are never referenced are only reported, never fatal: the panel
composes some keys from row names at runtime, so "unused" can be a false positive.

Exit code 0 = clean, 1 = at least one problem. Output is ASCII-safe on a cp936
console (no em dashes, no box drawing).
"""
import os
import re
import sys

LOC_DIR = os.path.join("Localization")
EN = "en-US"
PLACEHOLDER = re.compile(r"\{(\d+)(?::[^}]*)?\}")


# --------------------------------------------------------------------- hjson
def _strip_comment(line):
    """Drop # and // comments that are outside a quoted string."""
    out, quote, i = [], None, 0
    while i < len(line):
        ch = line[i]
        if quote:
            out.append(ch)
            if ch == "\\" and i + 1 < len(line):
                out.append(line[i + 1])
                i += 2
                continue
            if ch == quote:
                quote = None
        else:
            if ch in "\"'":
                quote = ch
                out.append(ch)
            elif ch == "#":
                break
            elif ch == "/" and i + 1 < len(line) and line[i + 1] == "/":
                break
            else:
                out.append(ch)
        i += 1
    return "".join(out)


def _split_key(entry):
    """Split 'key: value' at the first colon outside quotes. Returns (key, value)."""
    quote = None
    for i, ch in enumerate(entry):
        if quote:
            if ch == quote and entry[i - 1] != "\\":
                quote = None
        elif ch in "\"'":
            quote = ch
        elif ch == ":":
            return entry[:i].strip(), entry[i + 1:].strip()
    return None, None


def _unquote(s):
    if len(s) >= 2 and s[0] == s[-1] and s[0] in "\"'":
        body = s[1:-1]
        return (body.replace("\\n", "\n").replace("\\t", "\t")
                    .replace('\\"', '"').replace("\\'", "'").replace("\\\\", "\\"))
    return s


def parse_hjson(path, dups=None):
    """Flatten a tab-indented hjson object into {'A.B.C': 'value'}.

    Only the subset the localisation files actually use: nested objects opened with
    'Name: {' on their own line, one scalar per line, #/// comments, quoted or
    single-line unquoted values. Inline objects and multiline strings are not used
    here and would be reported by the empty-value check instead of being guessed at.

    Repeated keys are appended to `dups`: hjson keeps the last one silently, which is
    how a copy-pasted block loses a whole row without any error.
    """
    flat, stack = {}, []
    with open(path, encoding="utf-8-sig") as f:
        for raw in f:
            line = _strip_comment(raw.rstrip("\r\n"))
            if not line.strip():
                continue
            indent = len(line) - len(line.lstrip())
            s = line.strip()
            if s.startswith("}") or s == "":
                while stack and stack[-1][0] >= indent:
                    stack.pop()
                continue
            key, value = _split_key(s)
            if key is None:
                continue
            key = _unquote(key).strip()
            while stack and stack[-1][0] >= indent:
                stack.pop()
            path_parts = [p for _, p in stack] + [key]
            if value == "{":
                stack.append((indent, key))
                continue
            full = ".".join(path_parts)
            if dups is not None and full in flat:
                dups.append(full)
            flat[full] = _unquote(value.rstrip(","))
    return flat


# ---------------------------------------------------------------------- code
def code_keys(root):
    """(literal keys, interpolated prefixes) handed to the localisation helpers."""
    found, prefixes = set(), set()
    skip = {os.path.abspath(os.path.join(root, n)) for n in ("obj", "bin", "tools")}
    for base, dirs, files in os.walk(root):
        if any(os.path.abspath(base).startswith(s) for s in skip):
            dirs[:] = []
            continue
        for name in files:
            if not name.endswith(".cs"):
                continue
            text = open(os.path.join(base, name), encoding="utf-8-sig").read()
            for m in re.finditer(r'\bTr\(\s*\$"([^"]*?)\{', text):
                prefixes.add(m.group(1).rstrip("."))
            for m in re.finditer(r'\bTr\(\s*"([^"]+)"', text):
                if not m.group(1).endswith("."):       # "UI.Rows." + LocKey is a prefix
                    found.add(m.group(1))
            # keybinds get their display name from Mods.<Mod>.Keybinds.<name>.DisplayName
            for m in re.finditer(r'RegisterKeybind\(\s*\w+\s*,\s*"([^"]+)"', text):
                found.add("Keybinds." + m.group(1) + ".DisplayName")
            # QualityPanel rows are addressed as "UI.Rows." + LocKey + ".Label"
            if '"UI.Rows." +' in text:
                for m in re.finditer(r'new\("([A-Za-z][A-Za-z0-9]*)",\s*"', text):
                    found.add("UI.Rows." + m.group(1) + ".Label")
                    found.add("UI.Rows." + m.group(1) + ".Tooltip")
    return found, prefixes


def _initializer(text, name):
    """Body of `name = { ... }` in a C# source, with nested braces balanced."""
    m = re.search(rf"\b{re.escape(name)}\b\s*=\s*\{{", text)
    if not m:
        return None
    start = m.end() - 1
    depth = 0
    for i in range(start, len(text)):
        if text[i] == "{":
            depth += 1
        elif text[i] == "}":
            depth -= 1
            if depth == 0:
                return text[start + 1:i]
    return None


def indexed_groups(root):
    """{'UI.Enums.RelightDbg': 14, ...} from the code's label tables.

    The prefix check alone cannot see a hole in the middle of an indexed table:
    UI.Enums.RelightDbg.13 was missing for exactly that reason. Each table below is
    named after the C# field that produces its labels.
    """
    tables = {
        "ToneMapNames": "UI.Enums.ToneMap",
        "RelightDbgNames": "UI.Enums.RelightDbg",
        "DebugViewNames": "UI.Enums.DebugView",
        "RtModeNames": "UI.Enums.RtMode",
        "ModeNames": "UI.Sky.Modes",
    }
    groups = {}
    skip = {os.path.abspath(os.path.join(root, n)) for n in ("obj", "bin", "tools")}
    for base, dirs, files in os.walk(root):
        if any(os.path.abspath(base).startswith(s) for s in skip):
            dirs[:] = []
            continue
        for name in files:
            if not name.endswith(".cs"):
                continue
            text = open(os.path.join(base, name), encoding="utf-8-sig").read()
            for field, prefix in tables.items():
                body = _initializer(text, field)
                if body is not None:
                    groups[prefix] = len(re.findall(r'"[^"]*"', body))
            body = _initializer(text, "SliderDefs")
            if body is not None:
                groups["UI.Sky.Sliders"] = len(re.findall(r"new\s+SliderDef", body))
            m = re.search(r"\bTrackCount\s*=>\s*(\d+)", text)
            if m:
                groups["UI.Sky.Tracks"] = int(m.group(1))
    return groups


# ---------------------------------------------------------------------- main
def cultures(root):
    files, dups = {}, []
    d = os.path.join(root, LOC_DIR)
    for name in os.listdir(d):
        m = re.match(r"(.+?)_Mods\.RadianceCascadesTML\.hjson$", name)
        if m:
            found = []
            files[m.group(1)] = parse_hjson(os.path.join(d, name), found)
            dups += [(m.group(1), k) for k in found]
    return files, dups


def main(argv):
    root = argv[1] if len(argv) > 1 else os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
    data, dups = cultures(root)
    if EN not in data:
        print(f"FAIL: no {EN} file under {LOC_DIR}")
        return 1
    en = data[EN]
    problems = 0

    for culture, key in dups:
        print(f"[{culture}] duplicate key {key} (hjson keeps the last one)")
        problems += 1

    for culture in sorted(data):
        if culture == EN:
            continue
        other = data[culture]
        missing = sorted(set(en) - set(other))
        extra = sorted(set(other) - set(en))
        print(f"[{culture}] {len(other)} keys vs {len(en)} in {EN}: "
              f"{len(missing)} missing, {len(extra)} extra")
        for k in missing:
            print(f"  - missing  {k}")
        for k in extra:
            print(f"  + extra    {k}")
        problems += len(missing) + len(extra)
        for k in sorted(set(en) & set(other)):
            a, b = set(PLACEHOLDER.findall(en[k])), set(PLACEHOLDER.findall(other[k]))
            if a != b:
                print(f"  ! placeholders {k}: {EN} {sorted(a)} vs {culture} {sorted(b)}")
                problems += 1
            if not other[k].strip():
                print(f"  ! empty {k}")
                problems += 1

    referenced, prefixes = code_keys(root)
    missing_code = sorted(k for k in referenced if k not in en)
    print(f"code references: {len(referenced)} literal keys, "
          f"{len(prefixes)} interpolated prefixes, {len(missing_code)} missing in {EN}")
    for k in missing_code:
        print(f"  - missing  {k}")
    for p in sorted(prefixes):
        if not any(k.startswith(p + ".") for k in en):
            print(f"  - missing  {p}.* (interpolated, no key with that prefix)")
            problems += 1
    problems += len(missing_code)

    groups = indexed_groups(root)
    print(f"indexed tables: {len(groups)}")
    for prefix, count in sorted(groups.items()):
        holes = [i for i in range(count) if f"{prefix}.{i}" not in en]
        if holes:
            print(f"  - missing  {prefix}.{{{','.join(map(str, holes))}}} "
                  f"(code emits {count} labels)")
            problems += len(holes)

    unused = sorted(set(en) - referenced)
    unused = [k for k in unused if not any(k.startswith(p + ".") for p in prefixes)]
    if unused:
        print(f"unreferenced in code ({len(unused)}; may be built at runtime):")
        for k in unused:
            print(f"  . {k}")

    print("OK" if problems == 0 else f"{problems} problem(s)")
    return 0 if problems == 0 else 1


if __name__ == "__main__":
    sys.exit(main(sys.argv))
