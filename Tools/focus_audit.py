"""How much of a focus tree the game can run: the script calls each focus makes that the game's script world lacks.

    python Tools/focus_audit.py [germany] [--focus ID] [--top N] [--list]

Reads the converted Lua (Hoi4Data/common/focus/<file>.lua) and the methods and functions the game registers
(Assets/Game/Scripts: SetMethod / SetFunction, the iterator and experience families, string[] XMethods lists of
methods made in a loop, the Lua prelude). A call the
game lacks is reported by the game once and returns false (Hoi4Script), so:
- in a trigger (available, bypass, allow_branch, cancel, weight...) it can lock or unlock a focus wrongly;
- in an effect (reward, on_select...) the focus completes but that part of its reward does nothing.
A focus is "runs" when neither its triggers nor its effects call anything missing.
"""
import argparse
import re
from collections import Counter, defaultdict
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
SCRIPTS = ROOT / "Assets" / "Game" / "Scripts"
FOCUS_DIR = ROOT / "Hoi4Data" / "common" / "focus"
SCRIPTED = ROOT / "Hoi4Data" / "common" / "scripted.lua"
IDEOLOGIES = ("democratic", "communism", "fascism", "neutrality")
LUA_BUILTINS = {"function", "ipairs", "pairs", "select", "type", "tostring", "tonumber", "next", "error", "pcall",
                "if", "elseif", "while", "for", "return", "and", "or", "not", "print", "unpack", "rawget", "setmetatable"}
TRIGGER_FIELDS = {"available", "bypass", "allow_branch", "cancel", "weight", "visible"}


def implemented():
    """The method and global function names the game provides."""
    names = set(IDEOLOGIES)
    for f in SCRIPTS.rglob("*.cs"):
        s = f.read_text(encoding="utf-8", errors="replace")
        names.update(re.findall(r'Set(?:Method|Function)\(\s*"([A-Za-z_0-9]+)"', s))
        # a family of methods made in a loop over a list: string[] XMethods = { "steel", "oil" }
        for body in re.findall(r'string\[\]\s+\w+Methods\s*=\s*\{([^}]*)\}', s):
            names.update(re.findall(r'"([A-Za-z_0-9]+)"', body))
        for what in re.findall(r'Iterators(?:<\w+>)?\(\s*\w+\s*,\s*"([a-z_]+)"', s):
            plural = what[:-1] + "ies" if what.endswith("y") else what + "s"
            names.update({"any_" + what, "all_" + what, "random_" + what, plural})
        for what in re.findall(r'Experience\(\s*\w+\s*,\s*"([a-z_]+)"', s):
            names.update({f"add_{what}_experience", f"has_{what}_experience"})
        names.update(re.findall(r"^function\s+([A-Za-z_][A-Za-z0-9_]*)\s*\(", s, flags=re.M))  # Lua preludes in C# strings
    return names


def calls_in(line):
    """The method and function names a Lua line calls (strings left out: names in them are data)."""
    code = re.sub(r'"(?:[^"\\]|\\.)*"', '""', line)
    calls = set(re.findall(r":([A-Za-z_][A-Za-z0-9_]*)\s*[({]", code))
    calls |= {n for n in re.findall(r"(?<![:.\w])([A-Za-z_][A-Za-z0-9_]*)\s*\(", code) if n not in LUA_BUILTINS}
    return calls


def scripted(have):
    """{scripted effect or trigger name: the missing names it calls, through the scripted ones it calls}. The game
    makes each a method (Hoi4Script.Scripted), so calling one is not a gap; what is missing inside it is."""
    if not SCRIPTED.exists():
        return {}
    direct, cur = {}, None
    for line in SCRIPTED.read_text(encoding="utf-8").splitlines():
        m = re.match(r'^scripted_(?:effect|trigger)\("([^"]+)"', line)
        if m:
            cur = direct.setdefault(m.group(1), set())
        elif cur is not None:
            cur |= calls_in(line)
    memo = {}

    def missing(name, seen=()):
        if name in memo:
            return memo[name]
        out = set()
        for c in direct[name]:
            if c in direct:
                if c not in seen:
                    out |= missing(c, seen + (name,))
            elif c not in have:
                out.add(c)
        memo[name] = out
        return out
    return {n: missing(n) for n in direct}


def focuses(lua):
    """{focus id: {field: set of called names}} of a focus Lua file."""
    out = {}
    cur, field = None, None
    for line in lua.splitlines():
        if re.match(r"^(focus|shared_focus|joint_focus) \{", line):
            cur, field = None, None
            continue
        m = re.match(r'^  id = "([^"]+)"', line)
        if m:
            cur = out.setdefault(m.group(1), defaultdict(set))
            continue
        if cur is None:
            continue
        m = re.match(r"^  ([a-z_]+) = function", line)
        if m:
            field = m.group(1)
        elif re.match(r"^  [a-z_]+ = ", line):
            field = None
        if field is None:
            continue
        cur[field] |= calls_in(line)
    return out


def main():
    ap = argparse.ArgumentParser(description=__doc__.split("\n")[0])
    ap.add_argument("files", nargs="*", default=["germany"], help="focus Lua files without .lua (default: germany)")
    ap.add_argument("--focus", help="one focus: its missing calls by field")
    ap.add_argument("--top", type=int, default=40, help="how many missing names to list")
    ap.add_argument("--list", action="store_true", help="every focus that doesn't run, with its missing calls")
    a = ap.parse_args()
    have = implemented()
    inner = scripted(have)
    trees = {}
    for name in a.files:
        trees.update(focuses((FOCUS_DIR / f"{name}.lua").read_text(encoding="utf-8")))
    # a call of a scripted effect or trigger is present; the gaps inside it count for the caller
    for fields in trees.values():
        for calls in fields.values():
            for c in [c for c in calls if c in inner]:
                calls.discard(c)
                calls |= inner[c]

    if a.focus:
        f = trees.get(a.focus)
        if f is None:
            raise SystemExit(f"no focus {a.focus}")
        for field, calls in sorted(f.items()):
            miss = sorted(calls - have)
            print(f"{field:14s} {'ok' if not miss else 'missing: ' + ', '.join(miss)}")
        return

    runs, blocked_trig, blocked_eff = 0, 0, 0
    by_name, trig_names = Counter(), Counter()
    rows = []
    for fid, fields in trees.items():
        trig_miss = set().union(*[c - have for fld, c in fields.items() if fld in TRIGGER_FIELDS]) if fields else set()
        eff_miss = set().union(*[c - have for fld, c in fields.items() if fld not in TRIGGER_FIELDS]) if fields else set()
        if not trig_miss and not eff_miss:
            runs += 1
            continue
        blocked_trig += bool(trig_miss)
        blocked_eff += bool(eff_miss)
        for n in trig_miss | eff_miss:
            by_name[n] += 1
        for n in trig_miss:
            trig_names[n] += 1
        rows.append((fid, sorted(trig_miss), sorted(eff_miss)))
    n = len(trees)
    print(f"{n} focuses: {runs} run ({100 * runs / max(n, 1):.0f}%), {blocked_trig} with trigger gaps, "
          f"{blocked_eff} with effect gaps")
    print(f"\nmissing names by focuses affected (t = in a trigger of that many):")
    for name, c in by_name.most_common(a.top):
        print(f"  {c:4d}  {name}" + (f"  (t {trig_names[name]})" if trig_names[name] else ""))
    if a.list:
        print()
        for fid, t, e in rows:
            print(f"{fid}\n    triggers: {', '.join(t) or '-'}\n    effects:  {', '.join(e) or '-'}")


if __name__ == "__main__":
    main()
