"""Naval dominance (HOI4's naval supremacy since the naval rework) on the 1936 fleets: each ship's value, a region's
target and current dominance, control, and the numbers of a naval invasion. Run: python supremacy.py

The rules, from the defines (NNavy, NAI) and HOI4's own texts (localisation: NAVAL_DOMINANCE_*, NAVAL_MISSION_*_
DOMINANCE_DESC); "ours" marks a reading where they say nothing:

  ship       the hull's naval_dominance_factor (cruiser 100, heavy 300, carrier 300, light 20, submarine 9...) x
             (1 + its max speed over DOMINANCE_PER_SHIP_PER_SPEED_NEUTRAL 20 knots, less 1 + its range over
             DOMINANCE_PER_SHIP_PER_RANGE_NEUTRAL 2000 km, less 1 + 0.01 a point of heavy attack + 0.1 a point of
             carrier size), never below 0. The designer's breakdown lists them as "Max Speed: +x%" lines: added (ours).
             A task force's value is its ships' sum.
  target     per country and strategic sea region, from task forces whose fleet is assigned the region and that
             reach it (in range of a friendly base):
               patrols (and invasion support, ratio 1) add their value (NAVAL_MISSION_PATROL_DOMINANCE_DESC);
               strike forces multiply the patrols' and raiders' effect by 1 + 0.0006 x their value
               (NAVAL_DOMINANCE_STRIKE_FORCE_FRACTION: "a task force of 1000 dominance generates a 60% multiplier"),
               less 5% for each region past the first their fleet is assigned (MULTIREGION_DECAY);
               convoy escorts add half their value, "guaranteed" (MISSION_DOMINANCE_RATIOS 0.5, not multiplied);
               enemy convoy raiders take half their value (x their strike forces' multiplier) off (ours: the 0.5 of
               MISSION_DOMINANCE_RATIOS, as escorts);
               bases: +1% a naval base level the country holds on the region's coast (NAVAL_BASE_DOMINANCE_FACTOR),
               +2% an air base level, +5% a radar level (not in yet: no air system, no radars).
             Hold, training and reserve fleets give nothing (ratio 0). Never below 0.
  current    moves towards the target every day: up by 2% of the target (DOMINANCE_DAILY_GAIN_FACTOR), down by 4%
             of the previous target (DOMINANCE_DAILY_LOSS_FACTOR; ours: of the larger of it and the current value,
             so dominance left behind by a fleet that sailed away still drains).
  control    a country with its allies at war on its side controls a region when their dominance is at least 60% of
             all dominance there (DOMINANCE_CONTROLLED_THRESHOLD_RATIO) and at least 100 (ours: HOI4 shows a
             "minimum dominance for zone control" a region; where it comes from is not in the files).
  effects    an enemy-controlled region blocks convoys (CONVOY_BLOCKED_BY_ENEMY_CONTROLLED_REGION: supply routes and
             transfers through it; invasions too, they sail on convoys); in a controlled region: spotting +5%,
             organisation recovery +10% (NAVAL_DOMINANCE_SPOTTING_BONUS, ORG_RECOVERY).
  invasion   a plan of at most 4 divisions (BASE_NAVAL_INVASION_DIVISION_CAP, + naval_invasion_division_cap: 2 with
             mtg_transport, which 136 countries start with), 1 plan at a time (+ naval_invasion_plan_cap), prepared in
             60 days (NAVAL_INVASION_PREPARE_DAYS + naval_invasion_prep_days, / (1 + naval_invasion_prep_speed)) while
             its divisions wait in the departure port. Launched, they sail on convoys (a transfer: raided as one) to
             the sea next to the target and land: AMPHIBIOUS_INVADE_MOVEMENT_COST 24 at AMPHIBIOUS_INVADE_SPEED_BASE
             0.5 an hour (x (1 + amphibious_invasion)) is 48 hours ashore. Meanwhile their attack goes from 0.2 to 1
             (AMPHIBIOUS_INVADE_ATTACK_LOW/HIGH) and their defence from 1.5 to 1 with the progress, on top of the
             amphibious penalty -50% (AMPHIBIOUS_LANDING_PENALTY, + the division's own amphibious attack; HOI4's naval
             penalty line, the strait crossing's). Not launched through an enemy-controlled region. A landing beaten
             back sails home to the departure port.
"""
import sys

import json5

import naval_battle as nb

SPEED_NEUTRAL, RANGE_NEUTRAL, HG, CARRIER = 20.0, 2000.0, 0.01, 0.1
STRIKE_FRACTION, STRIKE_DECAY = 0.0006, 0.05
RATIO = {"patrol": 1.0, "strike_force": 1.0, "convoy_raiding": 0.5, "convoy_escort": 0.5, "invasion_support": 1.0}
GAIN, LOSS = 0.02, 0.04
CONTROL_RATIO, CONTROL_MIN = 0.60, 100.0
NAVAL_BASE = 0.01


def ship_dominance(d):
    st = d["stats"]
    base = d.get("dominance", 0.0) or 0.0
    mult = (1 + (st.get("naval_speed", 0) / SPEED_NEUTRAL - 1) + (st.get("naval_range", 0) / RANGE_NEUTRAL - 1)
            + HG * st.get("hg_attack", 0) + CARRIER * st.get("carrier_size", 0))
    return max(0.0, base * mult)


def tf_dominance(designs, tf):
    return sum(ship_dominance(designs[s["design"]]) for s in tf["ships"] if s["design"] in designs)


def target(own, enemy_raiders=(), base_levels=0):
    """own: [(mission, value, fleet regions)]; enemy_raiders: [(value, their strike multiplier)]."""
    patrol = sum(v * RATIO[m] for m, v, _ in own if m in ("patrol", "invasion_support"))
    escort = sum(v * RATIO[m] for m, v, _ in own if m == "convoy_escort")
    strike = 1 + sum(STRIKE_FRACTION * v * max(0.0, 1 - STRIKE_DECAY * (r - 1)) for m, v, r in own if m == "strike_force")
    raided = sum(v * RATIO["convoy_raiding"] * sm for v, sm in enemy_raiders)
    return max(0.0, patrol * strike * (1 + NAVAL_BASE * base_levels) + escort - raided), strike


def step(current, tgt, prev_tgt):
    if current < tgt:
        return min(tgt, current + GAIN * tgt)
    return max(tgt, current - LOSS * max(prev_tgt, current))


def controls(mine, theirs):
    total = mine + theirs
    return total > 0 and mine / total >= CONTROL_RATIO and mine >= CONTROL_MIN


def main():
    designs, navy = nb.load()
    by_type = {}
    for d in designs.values():
        by_type.setdefault(d["ship_type"], []).append(ship_dominance(d))
    print("Ship dominance by type (designs): mean, min, max")
    for t, v in sorted(by_type.items(), key=lambda kv: -sum(kv[1]) / len(kv[1])):
        print(f"  {t:16} {sum(v) / len(v):6.0f} {min(v):6.0f} {max(v):6.0f}  ({len(v)} designs)")
    print("\nCountries' 1936 navies: total dominance, the biggest task force")
    totals = []
    for tag, c in navy.items():
        tfs = [tf for f in c.get("fleets", []) for tf in f["task_forces"]]
        if not tfs:
            continue
        vals = [(tf_dominance(designs, tf), tf["name"]) for tf in tfs]
        totals.append((sum(v for v, _ in vals), tag, max(vals)))
    for tot, tag, (v, name) in sorted(totals, reverse=True)[:12]:
        print(f"  {tag} {tot:7.0f}   {name} {v:.0f}")

    def tfv(tag, name):
        return next(tf_dominance(designs, tf) for f in navy[tag]["fleets"] for tf in f["task_forces"] if tf["name"].startswith(name))

    print("\nWestern Mediterranean, Britain against Italy (each day's current dominance; control at 60% and 100):")
    ita_patrol, ita_strike = tfv("ITA", "II Squadra"), tfv("ITA", "I Squadra")
    eng_patrol, eng_raid = tfv("ENG", "Mediterranean Fleet"), tfv("ENG", "1st Submarine")
    print(f"  ITA II Squadra patrolling {ita_patrol:.0f}, I Squadra strike force {ita_strike:.0f} (fleet on 2 regions); "
          f"ENG Mediterranean Fleet patrolling {eng_patrol:.0f}, 1st Submarine Flotilla raiding {eng_raid:.0f}")
    cur = {"ITA": 0.0, "ENG": 0.0}
    prev = {"ITA": 0.0, "ENG": 0.0}
    phases = [(0, "Italy alone, 3 naval bases on the coast (levels 10, 4, 2)"),
              (40, "Britain's fleet arrives, its submarines raid"),
              (100, "Britain's fleet sails home")]
    for day in range(0, 160):
        phase = max(p for p, _ in phases if p <= day)
        eng_here = phase == 40
        ti, si = target([("patrol", ita_patrol, 2), ("strike_force", ita_strike, 2)],
                        [(eng_raid, 1.0)] if eng_here else [], base_levels=16)
        te, _ = target([("patrol", eng_patrol, 1)] if eng_here else [], [])
        new = {"ITA": step(cur["ITA"], ti, prev["ITA"]), "ENG": step(cur["ENG"], te, prev["ENG"])}
        prev = {"ITA": ti, "ENG": te}
        cur = new
        if day in [p for p, _ in phases]:
            print(f"  day {day}: {dict(phases)[day]}")
        if day % 10 == 9:
            who = "ITA" if controls(cur["ITA"], cur["ENG"]) else "ENG" if controls(cur["ENG"], cur["ITA"]) else "contested"
            print(f"    day {day + 1:3}: ITA {cur['ITA']:5.0f} (target {ti:5.0f}, strike x{si:.2f}), ENG {cur['ENG']:5.0f} "
                  f"(target {te:5.0f}): {who}")

    print("\nA landing: progress, attack and defence scales (48 hours; amphibious_invasion +25%: 38 hours)")
    for h in (0, 6, 12, 24, 36, 48):
        p = min(1.0, h * 0.5 / 24)
        print(f"  hour {h:2}: progress {p:4.0%}, attack x{0.2 + 0.8 * p:.2f}, defence x{1.5 - 0.5 * p:.2f} "
              f"(and the -50% amphibious penalty on attack)")
    print("\nPlanning: 4 + 2 (mtg_transport) divisions, 60 - 10 = 50 days, 1 + 1 plans")


if __name__ == "__main__":
    main()
