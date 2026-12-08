"""HOI4 decisions (common/decisions) as Lua, for the game's script engine. Used by Tools/hoi4_convert.py.

    python Tools/hoi4_decisions.py [GER ...] [--hoi4 "<HOI4 install>"] [--out DIR] [--stats]

common/decisions/categories/*.txt become categories.lua, each common/decisions/<file>.txt its own <file>.lua. The
translation rules are the focus translator's (Tools/hoi4_focus.py). A decision's functions take the country and the
decision's target, function(c, from): HOI4's FROM in a targeted decision is the target (a country, or a state for
state_target decisions); in an untargeted one it is nil.

    decision_category {
      id = "political_actions",
      icon = "GFX_decision_category_generic_political_actions",   -- the sprite (HOI4's short names completed)
      picture = "GFX_decision_cat_picture_...",
      priority = 0,                       -- higher first; a number or function(c)
      visible_when_empty = false,
      allowed = function(c) ... end,      -- once, at the start: whether the country has the category at all
      visible = function(c) ... end, available = function(c) ... end,
      custom_icons = {                    -- flags with a value under the description (custom_icon)
        { tag = "ENG", value = "eng_gateway_to_europe_icon_value", desc = "key", visible = function(c) ... end },
      },
    }
    decision {
      id = "anti_democratic_raids", category = "political_actions", icon = "GFX_decision_...",
      cost = 50,                          -- political power; or { variable = "x", default = 10 } (HOI4's x?10)
      days_remove = 180,                  -- running this long after it is taken, then remove_effect
      days_re_enable = 30,                -- can be taken again this long after (fire_only_once: never)
      mission = 180,                      -- a mission: activated (activation, activate_mission), times out after
      fire_only_once = true, is_good = true, selectable_mission = true, cancel_if_not_visible = true,
      targets = { "HOL" }, target_trigger = function(c, from) ... end,
      state_target = true,                -- FROM is a state; or which states: "asia", "any_owned_state"...
      visible_gate = { tags = { "ARG" }, owned = { 512 }, controlled = { 512 }, focus = { ... }, flags = { ... },
        no_flags = { ... } },             -- facts visible requires (gate): C# checks them before the Lua;
      available_gate = { ... },           -- the same for available
      allowed, visible, available, activation, cancel_trigger, remove_trigger, target_root_trigger,
      custom_cost_trigger = function(c, from) ... end,    -- triggers
      visible_tree = { "all", ... },      -- allowed, visible, available, activation, the target triggers, custom_cost_trigger
                                          -- also as data (hoi4_focus.data_tree_field): C# answers first (Hoi4Trigger)
      complete_effect, remove_effect, timeout_effect, cancel_effect = function(c, from) ... end,  -- effects
      ai = function(c, from) return weight end,
      modifier = { political_power_gain = -0.2 },          -- while it runs
      custom_cost_text = "key",
    }
    start_mission("GER", "GER_mefo_bills_mission")   -- missions a country's history activates at the start
"""
import argparse
import sys
import re
from pathlib import Path

from hoi4_convert import parse_pdx, read_text, get
import hoi4_focus as hf

DEFAULT_HOI4 = hf.DEFAULT_HOI4
SENDER = "from"
PARAMS = "c, " + SENDER
VALUES = {"cost": "cost", "days_remove": "days_remove", "days_re_enable": "days_re_enable",
          "days_mission_timeout": "mission"}
FLAGS = ("fire_only_once", "is_good", "selectable_mission", "cancel_if_not_visible", "target_non_existing")
TRIGGERS = ("allowed", "visible", "available", "activation", "cancel_trigger", "remove_trigger", "target_trigger",
            "target_root_trigger", "custom_cost_trigger")
# the triggers also written as data (visible_tree...), which C# answers first (Hoi4Trigger)
DATA_TREES = ("allowed", "visible", "available", "activation", "target_trigger", "target_root_trigger",
              "custom_cost_trigger")
EFFECTS = ("complete_effect", "remove_effect", "timeout_effect", "cancel_effect")


def sprite(icon, prefix):
    return icon if icon.startswith("GFX_") else prefix + icon


def amount(v, ctx):
    """A number, or HOI4's variable?default as { variable = ..., default = ... }."""
    if "?" in v:
        var, default = v.split("?", 1)
        return f"{{ variable = {hf.quote(var)}, default = {hf.lit(default, ctx)} }}"
    return hf.lit(v, ctx)


def category_lines(cid, block, stats, keys, ind="  "):
    ctx = hf.Ctx(stats)
    out = [f"{ind}id = {hf.quote(cid)},"]
    keys.update((cid, cid + "_desc"))
    if isinstance(get(block, "icon"), str):
        out.append(f"{ind}icon = {hf.quote(sprite(get(block, 'icon'), 'GFX_decision_category_'))},")
    if isinstance(get(block, "picture"), str):
        out.append(f"{ind}picture = {hf.quote(get(block, 'picture'))},")
    if get(block, "visible_when_empty") == "yes":
        out.append(f"{ind}visible_when_empty = true,")
    prio = get(block, "priority")
    if isinstance(prio, str):
        out.append(f"{ind}priority = {hf.lit(prio, ctx)},")
    elif isinstance(prio, list):
        out += hf.weight_field("priority", prio, stats, ind)
    for key in ("allowed", "visible", "available"):
        v = get(block, key)
        if isinstance(v, list) and v:
            out += hf.trigger_field(key, v, stats, ind, shown=key == "available")
            if key != "available":    # (available's lines are written for the panel's tooltip)
                out += hf.data_tree_field(key, v, stats, ind)
    icons = [v for k, _, v in block if k == "custom_icon" and isinstance(v, list) and isinstance(get(v, "tag"), str)]
    if icons:
        out.append(f"{ind}custom_icons = {{")
        for v in icons:
            out.append(f"{ind}  {{")
            out.append(f"{ind}    tag = {hf.quote(get(v, 'tag'))},")
            for key in ("value", "desc"):
                if isinstance(get(v, key), str):
                    out.append(f"{ind}    {key} = {hf.quote(get(v, key))},")
            if isinstance(get(v, "desc"), str):
                keys.add(get(v, "desc"))
            if isinstance(get(v, "visible"), list) and get(v, "visible"):
                out += hf.trigger_field("visible", get(v, "visible"), stats, ind + "    ")
            out.append(f"{ind}  }},")
        out.append(f"{ind}}},")
    return out


def decision_lines(did, category, block, stats, keys, ind="  "):
    ctx = hf.Ctx(stats, SENDER)
    out = [f"{ind}id = {hf.quote(did)},", f"{ind}category = {hf.quote(category)},"]
    name = get(block, "name")
    keys.update((name if isinstance(name, str) else did, did + "_desc"))
    if isinstance(name, str):
        out.append(f"{ind}name = {hf.quote(name)},")
    if isinstance(get(block, "icon"), str):
        out.append(f"{ind}icon = {hf.quote(sprite(get(block, 'icon'), 'GFX_decision_'))},")
    for key, field in VALUES.items():
        v = get(block, key)
        if isinstance(v, str):
            out.append(f"{ind}{field} = {amount(v, ctx)},")
    for key in FLAGS:
        if get(block, key) == "yes":
            out.append(f"{ind}{key} = true,")
    # state_target = yes, or a set of states: a continent (asia), any_owned_state, any_controlled_state
    st = get(block, "state_target")
    if isinstance(st, str) and st != "no":
        out.append(f"{ind}state_target = {'true' if st == 'yes' else hf.quote(st)},")
    targets = []
    for key in ("targets", "target_array"):
        v = get(block, key)
        if isinstance(v, list):
            targets += [x for x in hf.strings(v)]
        elif isinstance(v, str):
            targets.append(v)
    if targets:
        out.append(f"{ind}targets = {{ {', '.join(hf.quote(t) for t in targets)} }},")
    if isinstance(get(block, "custom_cost_text"), str):
        keys.add(get(block, "custom_cost_text"))
        out.append(f"{ind}custom_cost_text = {hf.quote(get(block, 'custom_cost_text'))},")
    mod = get(block, "modifier")
    if isinstance(mod, list):
        parts = [f"{hf.key_name(k)} = {hf.lit(x, ctx)}" for k, _, x in mod if k and isinstance(x, str) and hf.NUM_RE.match(x)]
        if parts:
            out.append(f"{ind}modifier = {{ {', '.join(parts)} }},")
    state = isinstance(get(block, "state_target"), str) and get(block, "state_target") != "no"
    # what C# checks before running visible and available in Lua (Hoi4Script.Gate)
    for key in ("visible", "available"):
        if isinstance(get(block, key), list):
            out += gate_field(key, get(block, key), ind)
    for k, _, v in block:
        if not isinstance(v, list):
            continue
        if k in TRIGGERS and v:
            out += _with_target_kind(lambda: hf.trigger_field(k, v, stats, ind, SENDER, shown=k == "available"), state)
            # as data for C# (Hoi4Trigger); available's tooltip lines (below) hide its if blocks and tooltips
            if k in DATA_TREES:
                out += _with_target_kind(lambda: hf.data_tree_field(k, v, stats, ind, SENDER), state)
            # the lines the tooltip shows (Hoi4TriggerText): requirements, and when it is cancelled or removed
            if k in ("available", "cancel_trigger", "remove_trigger"):
                out += _with_target_kind(lambda: hf.tree_field(k, v, stats, ind, SENDER), state)
            elif k == "visible" and get(block, "cancel_if_not_visible") == "yes" and not get(block, "cancel_trigger"):
                out += _with_target_kind(lambda: hf.tree_field("cancel_trigger", v, stats, ind, SENDER, negate=True), state)
        elif k in EFFECTS:
            body = _with_target_kind(lambda: hf.effects(v, hf.Ctx(stats, SENDER), ind + "  "), state)
            if body:
                out += hf.function_field(k, body, ind, PARAMS)
        elif k == "ai_will_do":
            out += _with_target_kind(lambda: hf.weight_field("ai", v, stats, ind, SENDER), state)
    return out


def gate(block):
    """The cheap facts a trigger requires at its top level (HOI4's implicit AND), for C# to check before running
    the Lua (Hoi4Script.Gate): tags (tag / original_tag = X), owned and controlled states (owns_state,
    controls_state, and N = { is_owned_by / is_controlled_by / is_owned_and_controlled_by / is_fully_controlled_by
    = ROOT }), focuses (has_completed_focus), flags (has_country_flag = X) and no_flags (has_country_flag inside a
    NOT: HOI4's NOT is a NOR, so each one alone must be false). Each is a necessary condition: failing one means
    the trigger is false. Inside the state block THIS is the state, so only ROOT counts. None: {}."""
    g = {"tags": [], "owned": [], "controlled": [], "focus": [], "flags": [], "no_flags": []}
    for k, op, v in block or []:
        if op != "=":
            continue
        if k in ("tag", "original_tag") and isinstance(v, str) and len(v) == 3 and v.isupper():
            g["tags"].append(v)
        elif k == "owns_state" and isinstance(v, str) and v.isdigit():
            g["owned"].append(int(v))
        elif k == "controls_state" and isinstance(v, str) and v.isdigit():
            g["controlled"].append(int(v))
        elif isinstance(k, str) and k.isdigit() and isinstance(v, list):
            for kk, oo, vv in v:
                if oo != "=" or vv != "ROOT":
                    continue
                if kk in ("is_owned_by", "is_owned_and_controlled_by", "is_fully_controlled_by"):
                    g["owned"].append(int(k))
                if kk in ("is_controlled_by", "is_owned_and_controlled_by", "is_fully_controlled_by"):
                    g["controlled"].append(int(k))
        elif k == "has_completed_focus" and isinstance(v, str):
            g["focus"].append(v)
        elif k == "has_country_flag" and isinstance(v, str):
            g["flags"].append(v)
        elif k == "NOT" and isinstance(v, list):
            g["no_flags"] += [vv for kk, oo, vv in v if kk == "has_country_flag" and oo == "=" and isinstance(vv, str)]
    return {key: sorted(set(val)) for key, val in g.items() if val}


def gate_field(name, block, ind):
    g = gate(block)
    if not g:
        return []
    parts = []
    for key, val in g.items():
        items = ", ".join(str(x) if isinstance(x, int) else hf.quote(x) for x in val)
        parts.append(f"{key} = {{ {items} }}")
    return [f"{ind}{name}_gate = {{ {', '.join(parts)} }},"]


def _with_target_kind(make, state):
    """FROM is a state in a state_target decision (hf.Ctx.sender_kind), a country otherwise."""
    old = hf.Ctx.sender_kind
    hf.Ctx.sender_kind = "state" if state else "country"
    try:
        return make()
    finally:
        hf.Ctx.sender_kind = old


def translate_categories(texts, stats, keys):
    out = ["-- Generated by Tools/hoi4_convert.py from common/decisions/categories: rerun the converter to change it.", ""]
    for source, text in texts:
        for k, _, v in parse_pdx(text):
            if isinstance(v, list) and k:
                stats["categories"] += 1
                out.extend(["decision_category {"] + category_lines(k, v, stats, keys) + ["}", ""])
    return "\n".join(out)


def translate(text, source="", stats=None, keys=None):
    """A decisions file as Lua source: every decision of each category block in it."""
    stats = stats if stats is not None else new_stats()
    keys = keys if keys is not None else set()
    out = [f"-- Generated by Tools/hoi4_convert.py from {source}: rerun the converter to change it.", ""]
    for cat, _, v in parse_pdx(text):
        if not isinstance(v, list) or not cat:
            continue
        for did, _, d in v:
            if isinstance(d, list) and did:
                stats["decisions"] += 1
                out.extend(["decision {"] + decision_lines(did, cat, d, stats, keys) + ["}", ""])
    return "\n".join(out)


def start_missions(hoi4):
    """start_mission(tag, id) for each mission a country's history activates, start_dynamic_modifier(tag, name)
    for each dynamic modifier it adds and start_variable(tag, name, value) for each variable it sets, in the file's
    order (a value may name a variable set above it) (history/countries, outside its dated blocks: the 1936 start;
    decisions ask about them: MEFO Bills)."""
    out = []
    for f in sorted((hoi4 / "history" / "countries").glob("*.txt")):
        tag = f.name[:3]
        for k, _, v in parse_pdx(read_text(f)):
            if k == "activate_mission" and isinstance(v, str):
                out.append(f"start_mission({hf.quote(tag)}, {hf.quote(v)})")
            elif k == "add_dynamic_modifier" and isinstance(v, list) and isinstance(get(v, "modifier"), str):
                out.append(f"start_dynamic_modifier({hf.quote(tag)}, {hf.quote(get(v, 'modifier'))})")
            elif k == "set_variable" and isinstance(v, list):
                var = get(v, "var")
                pairs = [(var, get(v, "value"))] if var else [(n, x) for n, _, x in v if isinstance(n, str) and n != "tooltip"]
                for name, value in pairs:
                    if isinstance(value, str):
                        lit = value if hf.NUM_RE.match(value) else hf.quote(value)
                        out.append(f"start_variable({hf.quote(tag)}, {hf.quote(name)}, {lit})")
        effects = start_effects(parse_pdx(read_text(f)))
        if effects:
            body = hf.effects(effects, hf.Ctx(hf.new_stats()), "  ")
            out += [f"start_effect({hf.quote(tag)}, function(c)"] + body + ["end)"]
    return "\n".join(out) + "\n" if out else ""


# history effects no data file carries, run by the game on the first day (start_effect): the dynamic countries a
# history makes (Spain's reserved civil war sides), state and country flags and variables set inside scopes or ifs,
# global event targets (China's WTT_current_china_leader: without it no warlord could start the Xi'an incident, so
# the Chinese united front never formed)
START_EFFECTS = {"create_dynamic_country", "every_owned_state", "every_state", "every_country", "for_each_scope_loop",
                 "set_country_flag", "set_global_flag", "save_global_event_target_as"}
NESTED_EFFECTS = START_EFFECTS | {"set_variable"}   # a top-level set_variable is start_variable's


# what the data files carry already (hoi4_diplomacy, the countries' start files): not run again
HANDLED_ELSEWHERE = {"give_guarantee", "give_military_access", "diplomatic_relation", "add_opinion_modifier", "puppet",
                     "set_autonomy", "create_faction", "add_to_faction", "set_demilitarized_zone", "recruit_character",
                     "add_ideas", "set_technology", "set_politics", "set_popularities", "set_cosmetic_tag", "capital",
                     "oob", "set_research_slots", "set_stability", "set_war_support", "set_convoys"}


def _without_handled(items):
    out = []
    for k, op, v in items:
        if (k or "").lower() in HANDLED_ELSEWHERE:
            continue
        if (k or "").lower() in ("if", "else_if", "else") and isinstance(v, list):
            v = _without_handled(v)
        out.append((k, op, v))
    return out


def start_effects(items, nested=False):
    """The history's items for start_effect: those of START_EFFECTS, state (123 = {...}) and country (SPR = {...})
    scopes, and if blocks keeping their limit and only such items. Dated blocks (1939.1.1 = {...}) are left out."""
    out = []
    for k, op, v in items:
        kl = (k or "").lower()
        if kl in (NESTED_EFFECTS if nested else START_EFFECTS):
            out.append((k, op, v))
        elif kl in ("if", "else_if", "else") and isinstance(v, list):
            inner = start_effects([t for t in v if (t[0] or "").lower() != "limit"], nested=True)
            out.append((k, op, [t for t in v if (t[0] or "").lower() == "limit"] + inner) if inner else None)
        elif isinstance(v, list) and (re.fullmatch(r"\d+", k or "") or re.fullmatch(r"[A-Z][A-Z0-9]{2}", k or "")):
            body = _without_handled(v)
            if body:
                out.append((k, op, body))
    # an if with nothing left goes, and the else_if / else after it with it
    kept, chain = [], False
    for t in out:
        if t is None:
            chain = False
            continue
        kl = (t[0] or "").lower()
        if kl in ("else", "else_if") and not chain:
            continue
        kept.append(t)
        chain = kl in ("if", "else_if")
    return kept


def new_stats():
    s = hf.new_stats()
    s["decisions"] = 0
    s["categories"] = 0
    return s


def write_all(hoi4, out_dir, names=(), stats=None, keys=None):
    """Translate common/decisions into out_dir (categories.lua, then one .lua per decisions file; stale files removed
    on a full run). Returns {file stem: Lua source}; the shown localisation keys go to `keys`."""
    hf.load_characters(hoi4)
    src = Path(hoi4) / "common" / "decisions"
    out_dir = Path(out_dir)
    out_dir.mkdir(parents=True, exist_ok=True)
    stats = stats if stats is not None else new_stats()
    keys = keys if keys is not None else set()
    written = {}
    cats = sorted((src / "categories").glob("*.txt"))
    written["categories"] = translate_categories([(f.name, read_text(f)) for f in cats], stats, keys) \
        + start_missions(Path(hoi4))
    files = [src / f"{n}.txt" for n in names] or sorted(src.glob("*.txt"))
    for f in files:
        lua = translate(read_text(f), f"common/decisions/{f.name}", stats, keys)
        if "decision {" in lua:
            written[f.stem] = lua
    for stem, lua in written.items():
        target = out_dir / f"{stem}.lua"
        if not target.exists() or target.read_text(encoding="utf-8") != lua:
            target.write_text(lua, encoding="utf-8", newline="\n")
    if not names:
        for old in out_dir.glob("*.lua"):
            if old.stem not in written:
                old.unlink()
    return written


def main():
    ap = argparse.ArgumentParser(description=__doc__.split("\n")[0])
    ap.add_argument("names", nargs="*", help="files of common/decisions without .txt (default: all)")
    ap.add_argument("--hoi4", type=Path, default=DEFAULT_HOI4)
    ap.add_argument("--out", type=Path, default=Path(__file__).resolve().parent.parent / "Hoi4Data" / "common" / "decisions")
    ap.add_argument("--stats", action="store_true", help="print the triggers and effects the scripts call")
    args = ap.parse_args()
    stats = new_stats()
    written = write_all(args.hoi4, args.out, args.names, stats)
    print(f"{len(written)} files, {stats['categories']} categories, {stats['decisions']} decisions -> {args.out}")
    if args.stats:
        for what in ("effect", "trigger"):
            print(f"{what}s: {len(stats[what])} distinct")
            print("  " + ", ".join(f"{n} {c}" for n, c in stats[what].most_common(60)))


if __name__ == "__main__":
    sys.exit(main())
