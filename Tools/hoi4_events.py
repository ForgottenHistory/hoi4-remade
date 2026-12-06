"""HOI4 events (events/*.txt) as Lua, for the game's script engine. Used by Tools/hoi4_convert.py.

    python Tools/hoi4_events.py Germany [--hoi4 "<HOI4 install>"] [--out DIR] [--stats]

One Lua file per HOI4 file, a list of event { ... } calls. The translation rules are the focus translator's
(Tools/hoi4_focus.py: scopes are objects, triggers and effects their methods, all / any / none in shown triggers),
with one addition: an event's functions take the country that gets it and the one that sent it,
function(c, from), and HOI4's FROM is `from`.

    event {
      id = "germany.60",
      kind = "country",                 -- country, news, state, unit_leader, operative_leader
      title = "germany.60.t",           -- a localisation key; or titles = { { text = key, when = function } ... }
      desc = "germany.60.d",            -- likewise descs = { ... }, the first whose `when` holds
      picture = "GFX_report_event_german_troops",   -- or pictures = { ... }
      triggered_only = true,            -- only when fired (fire_event); else it may happen on its own:
      mean_time_to_happen = function(c, from) return days end,   -- with its trigger
      fire_only_once = true, hidden = true, major = true,         -- hidden: no window; major: news for everyone
      trigger = function(c, from) ... end,
      trigger_tree = { "all", ... },    -- an event that may happen on its own: its trigger as data too, which C#
                                        -- answers first (Hoi4Trigger) when it checks every country for it
      immediate = function(c, from) ... end,   -- effects when it happens, before any choice
      options = {
        { name = "germany.60.a", trigger = function(c, from) ... end, ai = function(c, from) return weight end,
          effect = function(c, from) ... end },
      },
    }

The texts themselves (titles, descriptions, option names) go to common/hoi4_event_texts.json5 (the converter).
"""
import argparse
import sys
from pathlib import Path

from hoi4_convert import parse_pdx, read_text, get
import hoi4_focus as hf

DEFAULT_HOI4 = hf.DEFAULT_HOI4
KINDS = {"country_event": "country", "news_event": "news", "state_event": "state",
         "unit_leader_event": "unit_leader", "operative_leader_event": "operative_leader"}
SENDER = "from"
PARAMS = "c, " + SENDER
OPTION_DATA = ("name", "trigger", "ai_chance", "original_recipient_only", "highlight")


def texts_field(single, plural, blocks, ctx_stats, ind, value_key, keys):
    """title / desc / picture: a plain value, or blocks of { trigger, text } (the first that holds is shown)."""
    plain = [v for v in blocks if isinstance(v, str)]
    nested = [v for v in blocks if isinstance(v, list)]
    if not nested:
        if plain:
            keys.add(plain[0]) if value_key == "text" else None
            return [f"{ind}{single} = {hf.quote(plain[0])},"]
        return []
    out = [f"{ind}{plural} = {{"]
    for v in plain:
        keys.add(v) if value_key == "text" else None
        out.append(f"{ind}  {{ {value_key} = {hf.quote(v)} }},")
    for b in nested:
        value = get(b, value_key)
        if not isinstance(value, str):
            continue
        if value_key == "text":
            keys.add(value)
        parts = [f"{value_key} = {hf.quote(value)}"]
        when = get(b, "trigger")
        if isinstance(when, list) and when:
            node = hf.combine("all", hf.trig_list(when, hf.Ctx(ctx_stats, SENDER), False), False)
            parts.append(f"when = function({PARAMS}) return {hf.one_line(node)} end")
        out.append(f"{ind}  {{ {', '.join(parts)} }},")
    out.append(f"{ind}}},")
    return out


def mtth_field(block, stats, ind):
    """mean_time_to_happen: days (+ months x 30 + years x 365) times each modifier's factor whose trigger holds."""
    def num(key):
        try:
            return float(get(block, key, "0"))
        except (TypeError, ValueError):
            return 0.0
    days = num("days") + 30 * num("months") + 365 * num("years")
    items = [("base", "=", f"{days:g}")] + [t for t in block if t[0] == "modifier"]
    return hf.weight_field("mean_time_to_happen", items, stats, ind, SENDER)


def event_lines(kind, block, stats, keys, ind="  "):
    out = [f"{ind}id = {hf.quote(get(block, 'id', ''))},", f"{ind}kind = {hf.quote(kind)},"]
    for key, single, plural, value_key in (("title", "title", "titles", "text"), ("desc", "desc", "descs", "text"),
                                            ("picture", "picture", "pictures", "picture")):
        out += texts_field(single, plural, [v for k, _, v in block if k == key], stats, ind, value_key, keys)
    for key, field in (("is_triggered_only", "triggered_only"), ("fire_only_once", "fire_only_once"),
                       ("hidden", "hidden"), ("major", "major"), ("fire_for_sender", "fire_for_sender")):
        if get(block, key) == "yes":
            out.append(f"{ind}{field} = true,")
    for k, _, v in block:
        if not isinstance(v, list):
            continue
        if k == "trigger" and v:
            out += hf.trigger_field("trigger", v, stats, ind, SENDER)
            if get(block, "is_triggered_only") != "yes":
                out += hf.data_tree_field("trigger", v, stats, ind, SENDER)
        elif k == "mean_time_to_happen":
            out += mtth_field(v, stats, ind)
        elif k == "immediate" and v:
            out += hf.function_field("immediate", hf.effects(v, hf.Ctx(stats, SENDER), ind + "  "), ind, PARAMS)
    options = [v for k, _, v in block if k == "option" and isinstance(v, list)]
    if options:
        out.append(f"{ind}options = {{")
        for o in options:
            inner = ind + "    "
            lines = [f"{ind}  {{"]
            name = get(o, "name")
            if isinstance(name, str):
                keys.add(name)
                lines.append(f"{inner}name = {hf.quote(name)},")
            if isinstance(get(o, "trigger"), list) and get(o, "trigger"):
                lines += hf.trigger_field("trigger", get(o, "trigger"), stats, inner, SENDER)
            if isinstance(get(o, "ai_chance"), list):
                lines += hf.weight_field("ai", get(o, "ai_chance"), stats, inner, SENDER)
            if get(o, "original_recipient_only") == "yes":
                lines.append(f"{inner}original_recipient_only = true,")
            rest = [t for t in o if t[0] not in OPTION_DATA]
            body = hf.effects(rest, hf.Ctx(stats, SENDER), inner + "  ")
            if body:
                lines += hf.function_field("effect", body, inner, PARAMS)
            lines.append(f"{ind}  }},")
            out += lines
        out.append(f"{ind}}},")
    return out


def translate(text, source="", stats=None, keys=None):
    """An events file as Lua source; the localisation keys it shows are added to `keys`."""
    stats = stats if stats is not None else new_stats()
    keys = keys if keys is not None else set()
    out = [f"-- Generated by Tools/hoi4_convert.py from {source}: rerun the converter to change it.", ""]
    for k, _, v in parse_pdx(text):
        if k in KINDS and isinstance(v, list) and get(v, "id"):
            stats["events"] += 1
            stats["kinds"][KINDS[k]] += 1
            out.extend(["event {"] + event_lines(KINDS[k], v, stats, keys) + ["}", ""])
    return "\n".join(out)


def new_stats():
    s = hf.new_stats()
    s["events"] = 0
    s["kinds"] = hf.Counter()
    return s


def write_all(hoi4, out_dir, names=(), stats=None, keys=None):
    """Translate events/*.txt into out_dir, one .lua per file (stale files removed on a full run). Returns
    {file stem: Lua source}; the shown localisation keys go to `keys`."""
    hf.load_characters(hoi4)
    src = Path(hoi4) / "events"
    files = [src / f"{n}.txt" for n in names] or sorted(src.glob("*.txt"))
    out_dir = Path(out_dir)
    out_dir.mkdir(parents=True, exist_ok=True)
    stats = stats if stats is not None else new_stats()
    written = {}
    for f in files:
        lua = translate(read_text(f), f"events/{f.name}", stats, keys)
        if "event {" not in lua:
            continue
        written[f.stem] = lua
        target = out_dir / f"{f.stem}.lua"
        if not target.exists() or target.read_text(encoding="utf-8") != lua:
            target.write_text(lua, encoding="utf-8", newline="\n")
    if not names:
        for old in out_dir.glob("*.lua"):
            if old.stem not in written:
                old.unlink()
    return written


def main():
    ap = argparse.ArgumentParser(description=__doc__.split("\n")[0])
    ap.add_argument("names", nargs="*", help="files of events/ without .txt (default: all)")
    ap.add_argument("--hoi4", type=Path, default=DEFAULT_HOI4)
    ap.add_argument("--out", type=Path, default=Path(__file__).resolve().parent.parent / "Hoi4Data" / "common" / "events")
    ap.add_argument("--stats", action="store_true", help="print the event kinds, triggers and effects")
    args = ap.parse_args()
    stats = new_stats()
    written = write_all(args.hoi4, args.out, args.names, stats)
    print(f"{len(written)} files, {stats['events']} events: {dict(stats['kinds'])} -> {args.out}")
    if args.stats:
        for what in ("effect", "trigger"):
            print(f"{what}s: {len(stats[what])} distinct")
            print("  " + ", ".join(f"{n} {c}" for n, c in stats[what].most_common(60)))


if __name__ == "__main__":
    sys.exit(main())
