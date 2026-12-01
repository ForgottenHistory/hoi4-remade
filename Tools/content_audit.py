"""How much of a country's events and decisions the game can run: the script calls they make that the game's script
world lacks, like Tools/focus_audit.py does for the focus tree.

    python Tools/content_audit.py [GER] [--list] [--item ID] [--top N]

What a country "uses" (default Germany):
- its decisions: Hoi4Data/common/decisions/<TAG>.lua, and any other decision whose allowed or visible names the tag;
- its events: the event files named after the country (Germany.lua, MTG_Germany.lua, WUW_Germany.lua...);
- and everything reached from those and from its focus tree (Tools/focus_audit.py's tree file, --tree): the events
  they fire (fire_event), the missions and decisions they activate (activate_mission, activate_decision), again and
  again until nothing new is reached.
A call the game lacks returns false and is reported once (Hoi4Script): in a trigger field (an event's trigger,
mean_time_to_happen and ai; a decision's allowed, visible, available, cancel and remove triggers, targets, ai) it can
make the item happen or not wrongly; in an effect field (options, immediate, a decision's effects) a part of the
effect does nothing. An item "runs" when it has neither. Gaps inside scripted effects and triggers count for the
item that calls them.
"""
import argparse
import re
from collections import Counter, defaultdict
from pathlib import Path

import focus_audit as fa

ROOT = Path(__file__).resolve().parent.parent
EVENTS = ROOT / "Hoi4Data" / "common" / "events"
DECISIONS = ROOT / "Hoi4Data" / "common" / "decisions"
COUNTRY_FILES = {"GER": ("germany", "Germany")}   # tag -> (focus tree file, the word its event files carry)

EVENT_TRIGGERS = {"trigger", "mean_time_to_happen", "ai"}
DECISION_TRIGGERS = {"allowed", "visible", "available", "cancel_trigger", "remove_trigger", "target_trigger",
                     "target_root_trigger", "custom_cost_trigger", "ai", "activation", "priority"}
FIRES = re.compile(r'fire_event\(\s*"([^"]+)"')
ACTIVATES = re.compile(r'(?:activate_mission|activate_decision|unlock_decision_tooltip)\(\s*"([^"]+)"')


def items(lua, head):
    """{id: (fields {field: set of called names}, the item's text)} of the `head {` blocks of a Lua file. A line
    belongs to the nearest `name = function` above it; an option's effect counts as `effect`."""
    out = {}
    cur, field, field_indent, lines = None, None, 0, None
    for line in lua.splitlines():
        if line.startswith(head + " {"):
            cur, field, lines = None, None, []
            continue
        if lines is not None:
            lines.append(line)
        m = re.match(r'^  id = "([^"]+)"', line)
        if m:
            cur = out.setdefault(m.group(1), (defaultdict(set), lines))[0]
            continue
        if cur is None:
            continue
        indent = len(line) - len(line.lstrip())
        m = re.match(r"^\s+([a-z_]+) = function", line)
        if m:
            field, field_indent = m.group(1), indent
        elif field is not None and indent <= field_indent and re.match(r"^\s+[a-z_]+ = ", line):
            field = None
        if field is not None:
            cur[field] |= fa.calls_in(line)
    return {k: (f, "\n".join(t or [])) for k, (f, t) in out.items()}


def main():
    ap = argparse.ArgumentParser(description=__doc__.split("\n")[0])
    ap.add_argument("tag", nargs="?", default="GER")
    ap.add_argument("--tree", help="the focus tree file (default: the tag's, germany for GER)")
    ap.add_argument("--item", help="one event or decision: its missing calls by field")
    ap.add_argument("--top", type=int, default=40, help="how many missing names to list")
    ap.add_argument("--list", action="store_true", help="every item that doesn't run, with its missing calls")
    a = ap.parse_args()
    tree, word = COUNTRY_FILES.get(a.tag, (a.tree, a.tag))
    tree = a.tree or tree
    have = fa.implemented()
    inner = fa.scripted(have)

    events, event_file = {}, {}
    for f in sorted(EVENTS.glob("*.lua")):
        for k, v in items(f.read_text(encoding="utf-8"), "event").items():
            events[k] = v
            event_file[k] = f.stem
    decisions = {}
    for f in sorted(DECISIONS.glob("*.lua")):
        for k, v in items(f.read_text(encoding="utf-8"), "decision").items():
            decisions[k] = (v[0], v[1], f.stem)

    # the starting set
    todo_e = [k for k, f in event_file.items() if word.lower() in f.lower()]
    todo_d = [k for k, (_, text, stem) in decisions.items()
              if stem == a.tag or re.search(rf'(allowed|visible) = function[^\n]*"{a.tag}"', text)]
    seeds = ""
    if tree and (fa.FOCUS_DIR / f"{tree}.lua").exists():
        seeds = (fa.FOCUS_DIR / f"{tree}.lua").read_text(encoding="utf-8")
    todo_e += FIRES.findall(seeds)
    todo_d += ACTIVATES.findall(seeds)
    # scripted effects fire events too: what a call of one reaches
    scripted_text = fa.SCRIPTED.read_text(encoding="utf-8") if fa.SCRIPTED.exists() else ""
    scripted_fires = defaultdict(set)
    for name, body in re.findall(r'^scripted_(?:effect|trigger)\("([^"]+)"(.*?)^end\)', scripted_text, re.M | re.S):
        scripted_fires[name] = set(FIRES.findall(body)), set(ACTIVATES.findall(body))

    reached_e, reached_d = set(), set()

    def follow(text, calls):
        todo_e.extend(FIRES.findall(text))
        todo_d.extend(ACTIVATES.findall(text))
        for c in calls:
            if c in scripted_fires:
                todo_e.extend(scripted_fires[c][0])
                todo_d.extend(scripted_fires[c][1])

    for c in fa.calls_in(seeds):
        if c in scripted_fires:
            todo_e.extend(scripted_fires[c][0])
            todo_d.extend(scripted_fires[c][1])
    while todo_e or todo_d:
        while todo_e:
            e = todo_e.pop()
            if e in reached_e or e not in events:
                continue
            reached_e.add(e)
            fields, text = events[e]
            follow(text, set().union(*fields.values()) if fields else set())
        while todo_d:
            d = todo_d.pop()
            if d in reached_d or d not in decisions:
                continue
            reached_d.add(d)
            fields, text, _ = decisions[d]
            follow(text, set().union(*fields.values()) if fields else set())

    # each reached item's gaps, the scripted effects' and triggers' own counted for it
    def gaps(fields, triggers):
        trig, eff = set(), set()
        for fld, calls in fields.items():
            names = set()
            for c in calls:
                names |= inner[c] if c in inner else ({c} - have)
            (trig if fld in triggers else eff).update(names)
        return trig, eff

    rows = []
    for e in sorted(reached_e):
        rows.append(("event", e, event_file[e], *gaps(events[e][0], EVENT_TRIGGERS)))
    for d in sorted(reached_d):
        rows.append(("decision", d, decisions[d][2], *gaps(decisions[d][0], DECISION_TRIGGERS)))

    if a.item:
        for kind, iid, src, t, e in rows:
            if iid == a.item:
                print(f"{kind} {iid} ({src})\n  triggers: {', '.join(sorted(t)) or 'ok'}\n  effects:  {', '.join(sorted(e)) or 'ok'}")
                return
        raise SystemExit(f"{a.item} is not among what {a.tag} uses")

    by_name, trig_names = Counter(), Counter()
    for kind in ("event", "decision"):
        mine = [r for r in rows if r[0] == kind]
        runs = sum(1 for r in mine if not r[3] and not r[4])
        print(f"{len(mine)} {kind}s: {runs} run ({100 * runs / max(len(mine), 1):.0f}%), "
              f"{sum(1 for r in mine if r[3])} with trigger gaps, {sum(1 for r in mine if r[4])} with effect gaps")
    for _, _, _, t, e in rows:
        for n in t | e:
            by_name[n] += 1
        for n in t:
            trig_names[n] += 1
    print(f"\nmissing names by items affected (t = in a trigger of that many):")
    for name, c in by_name.most_common(a.top):
        print(f"  {c:4d}  {name}" + (f"  (t {trig_names[name]})" if trig_names[name] else ""))
    if a.list:
        print()
        for kind, iid, src, t, e in rows:
            if t or e:
                print(f"{kind} {iid} ({src})\n    triggers: {', '.join(sorted(t)) or '-'}\n    effects:  {', '.join(sorted(e)) or '-'}")


if __name__ == "__main__":
    main()
