"""Ship designs and 1936 fleets (Tools/hoi4_ships.py), checked against the game's own data.

    python Tools/prototypes/navy/ship_designs.py [TAG ...] [--hoi4 PATH]

Checks:
  - every 1936 ship's computed ship type (from its design's hull and modules) against the OOB's `definition`;
  - hull stats against the wiki's hull tables (Ship designer page: 1936 destroyer 40 HP, 85% reliability, 32 kn);
  - the fleets of each named country (default GER): task forces, ships by type, and each design's stats.
Rules and their uncertainties are in hoi4_ships.py's docstring.
"""
import sys
from collections import Counter
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[2]))
import hoi4_ships as hs  # noqa: E402
from hoi4_convert import parse_pdx, read_text  # noqa: E402

# hull -> (HP, reliability, speed kn) from the wiki's hull tables (Ship designer page, 2026-12). Its ranges (1500,
# 1800, 2000, 2500 km) are 500 under the game files' (2000...3500) for every destroyer hull: the page is marked
# outdated, so range is left out and the files win.
WIKI_HULLS = {
    "ship_hull_light_1": (25, 0.80, 32), "ship_hull_light_2": (40, 0.85, 32),
    "ship_hull_light_3": (50, 0.90, 32), "ship_hull_light_4": (60, 0.92, 32),
}


def main():
    args = [a for a in sys.argv[1:] if not a.startswith("--")]
    hoi4 = Path(sys.argv[sys.argv.index("--hoi4") + 1]) if "--hoi4" in sys.argv else hs.DEFAULT_HOI4
    tags = [a for a in args if len(a) == 3] or ["GER"]
    data = hs.ShipData(hoi4)
    print(f"{len(data.eq)} hull types ({len(data.archetypes)} archetypes), {len(data.modules)} modules, "
          f"ship sub-units: {', '.join(sorted(data.sub_units))}")

    bad = 0
    for t, want in WIKI_HULLS.items():
        st = data.base_stats(t)
        got = (st.get("max_strength"), st.get("reliability"), st.get("naval_speed"))
        if got != want:
            bad += 1
            print(f"  hull {t}: wiki {want} files {got}")
    print(f"Hulls against the wiki: {len(WIKI_HULLS) - bad}/{len(WIKI_HULLS)} match")

    designs = hs.Designs(data)
    names = hs.load_name_groups(hoi4)
    roots = {}
    for f in sorted((hoi4 / "history" / "countries").glob("*.txt")):
        roots[f.name[:3]] = parse_pdx(read_text(f))
        designs.history(f.name[:3], roots[f.name[:3]])
    print(f"History designs: {len(designs.all)}")

    all_fleets, missing = {}, []
    for tag, root in roots.items():
        oob = hs.naval_oob_name(root)
        if not oob:
            continue
        path = hoi4 / "history" / "units" / f"{oob}.txt"
        if not path.exists():
            missing.append(oob)
            continue
        all_fleets[tag] = (oob, hs.fleets(data, designs, names, tag, parse_pdx(read_text(path))))
    ships = [(tag, s) for tag, (_, fl) in all_fleets.items() for f in fl for tf in f["task_forces"] for s in tf["ships"]]
    print(f"Naval OOBs: {len(all_fleets)} countries, {len(ships)} ships" + (f"; missing files {missing}" if missing else ""))

    wrong = Counter()
    for tag, s in ships:
        got = designs.all[s["design"]]["ship_type"]
        if got != s["definition"]:
            wrong[(s["definition"], got, designs.all[s["design"]]["hull"])] += 1
    print(f"Ship type from the design = the OOB's definition: {len(ships) - sum(wrong.values())}/{len(ships)}")
    for (want, got, hull), n in wrong.most_common(15):
        print(f"  {n:4} OOB {want}, design gives {got} ({hull})")
    defaults = sum(1 for _, s in ships if s["design"].endswith(":" + s["hull"]))
    print(f"Ships without a version name (hull default design): {defaults}")

    for tag in tags:
        if tag not in all_fleets:
            print(f"\n{tag}: no naval OOB")
            continue
        oob, fl = all_fleets[tag]
        print(f"\n== {tag} ({oob})")
        used = Counter()
        for f in fl:
            print(f"fleet {f['name']} (base {f['base']})")
            for tf in f["task_forces"]:
                kinds = Counter(s["definition"] for s in tf["ships"])
                print(f"  {tf['name']} @ {tf['location']}: {dict(sorted(kinds.items()))}")
                used.update(s["design"] for s in tf["ships"])
        print("designs used:")
        cols = ("max_strength", "naval_speed", "naval_range", "armor_value", "lg_attack", "lg_armor_piercing",
                "hg_attack", "hg_armor_piercing", "torpedo_attack", "sub_attack", "anti_air_attack",
                "surface_visibility", "sub_visibility", "surface_detection", "sub_detection", "build_cost_ic")
        short = ("hp", "spd", "rng", "arm", "lg", "lgp", "hg", "hgp", "tor", "dc", "aa", "vis", "svis", "sdet", "subdet", "ic")
        print(f"  {'design':28} {'type':14} {'n':>3} " + " ".join(f"{c:>6}" for c in short))
        for did, n in used.most_common():
            d = designs.all[did]
            print(f"  {did:28} {d['ship_type'] or '-':14} {n:>3} " + " ".join(f"{d['stats'].get(c, 0):6.1f}" for c in cols))


if __name__ == "__main__":
    main()
