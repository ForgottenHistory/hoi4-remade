"""Naval battles (Docs/navy.md, phase 5), prototyped on the converted 1936 fleets before the C# port.

    python Tools/prototypes/navy/naval_battle.py                       # checks, then the standard match-ups
    python Tools/prototypes/navy/naval_battle.py GER:51 ENG:13 [--seeds N] [--log] [--base-hit X]

A side is TAG:TASKFORCE[,TASKFORCE...] (task forces by their order in hoi4_navy.json5, counted from 1 per country,
or by name: GER:Hochseeflotte). The first side is the defender (its submarines start revealed).

The reference recordings have no naval battles (the recorder reads land combats only, and naval.tsv's ship
counts drop with the AI's reorganising), so the rules are checked against the wiki's worked examples (checks()).

Rules (the wiki's Naval battle page, current 00_defines.lua NNavy; "ours" marks our reading where neither says):
  lines      screens (destroyers, light cruisers), capitals (battleships, battlecruisers, heavy cruisers), carriers,
             submarines.
  start      carriers fight from hour 0, capitals from 6 (CAPITAL_ONLY_COMBAT_ACTIVATE_TIME), all from 8
             (ALL_SHIPS_ACTIVATE_TIME); submarines with the screens (ours).
  position   1, less 0.25 per +100% more ships than the enemy (from 4 ships, at most 0.75), plus 0.01 per point of
             mean surface detection over the enemy's (at most 0.25); 0..1. At 0: damage x0.5, screening x0.5,
             submarine reveal x2.
  screening  screens / (3 x (capitals + carriers)) and capitals / carriers, by positioning, at most 1. Capitals and
             carriers get up to +40% hit chance and +20% escape speed from it.
  weapons    light guns (or depth charges on revealed submarines) and heavy guns every hour, torpedoes every 4.
             Light guns hit the nearest line (screens, capitals, carriers), heavy guns the first two, torpedoes pass
             the screens with 1 - screening and the capitals with 1 - carrier screening. Submarines torpedo screens
             only at high risk or more, capitals from medium. Target weights capitals 30 (2 for light guns), screens
             3 (6), submarines 4, carriers 15 (1); +up to 100% for a damaged target, x0.5 escaping, x1.5 fighting.
  hit        COMBAT_BASE_HIT_CHANCE 0.1 x (1 + the design's hit chance factor) x screening bonus x low organisation
             (down to -50% at 0, linear: ours) x min((ship profile / weapon profile)^2, 1), at least
             COMBAT_MIN_HIT_CHANCE 0.005. Ship profile = 100 x visibility / (0.5 x speed + 20) (submarines: sub
             visibility); weapon profiles light 45, heavy 70, torpedo and depth charges 100; depth charges x1.1.
  damage     attack x positioning x piercing (piercing / armour >= 1: x1, 0.75: 0.7, 0.5: 0.4, 0.1: 0.3, else 0.1;
             torpedoes ignore armour, less the target's torpedo damage reduction) x (1 + 0.5 x U(-0.05, 0.95));
             depth charges x0.7. HP takes 0.6 of it, organisation all of it times the share of HP already lost.
  critical   torpedoes 10% (x2 damage), guns 5% x piercing's critical factor x (1 - reliability) (ours: "scaled down
             with reliability"), damage x(1 + 4 x (1 - reliability)). Damaged parts: not yet.
  submarines hidden, can't be targeted; the defender's are revealed for 12 h (SUBMARINE_REVEALED_TIMEOUT); firing
             reveals with (mean enemy sub detection x 0.065 x 1.1) / max(100 - sub visibility, 0.1), and every hour
             passively without the 1.1 (the reworked formula of the defines), both x(1 + 1 x (1 - positioning)); a
             revealed submarine hides again 8 h after (SUBMARINE_HIDE_TIMEOUT).
  retreat    from hour 8 (COMBAT_MIN_DURATION): a task force whose engagement rule no longer takes the enemy on
             decides to go with 20% an hour (COMBAT_RETREAT_DECISION_CHANCE); a ship below its HP share threshold
             (REPAIR_AND_RETURN_PRIO_*_COMBAT read as the share lost: low 90%, medium 60%, high 40%; capitals take
             twice that, CAPITAL_SHIP_COMBAT_RETREAT_MULT; ours) or out of organisation goes alone. Escaping, a ship
             gains 0.05 + 0.005 x knots + 0.015 a combat day (at most 0.5) a day (BASE_ESCAPE_SPEED and the rest
             are daily), hidden submarines +0.35 and revealed +0.1, and is gone at 1. Escaping ships don't fire.
             (--escape-hourly reads them per hour: escapes in hours and battles of about a day with little harm.)
  base hit   0.1 as the defines and the wiki's formula say; the wiki's worked example (87.9%) leaves it out.
             --base-hit 1 shows that reading: fleets wiped out in a day. Read literally, a 1936 battle lasts 3 to 5
             days and the weaker side loses about a third of its HP (see the match-ups).
  convoys    (convoy_raid.py runs the raids) in the carrier group, hit profile 85 (CONVOY_HIT_PROFILE), no weapons;
             each needs 0.5 screens and 0.25 capitals for full screening. Target weights: submarines on convoys 600
             (40 with light guns), other ships 60 (4). They run from the first hour, with +20% escape speed x
             screening and +20% x carrier screening.
  end        when a side has no ships left in the battle.
Not in: planes and carriers' air wings, admirals, doctrines, weather and night, damaged parts, manpower.
"""
import random
import sys
from pathlib import Path

import json5

ROOT = Path(__file__).resolve().parents[3]
DATA = ROOT / "Hoi4Data" / "common"

SCREEN, CAPITAL, CARRIER, SUB, CONVOY = "screen", "capital", "carrier", "sub", "convoy"
LINE_OF = {"destroyer": SCREEN, "light_cruiser": SCREEN, "battleship": CAPITAL, "battle_cruiser": CAPITAL,
           "heavy_cruiser": CAPITAL, "carrier": CARRIER, "submarine": SUB, "convoy": CONVOY}
# convoys fight in the carrier group (the wiki: "if any convoys are present, they will also appear in this area")
GROUP = {SCREEN: SCREEN, CAPITAL: CAPITAL, CARRIER: CARRIER, CONVOY: CARRIER, SUB: SUB}
ENGAGE = {"never": 0, "low": 1, "medium": 2, "high": 3, "always": 4}
AGGRESSION = [0, 0.6, 1.25, 2, 10000]
RETREAT_LOST = [None, 0.9, 0.6, 0.4]   # repair priority never, low, medium, high: share of HP lost (ours)

BASE_HIT = 0.1
ESCAPE_DIVISOR = 24   # escape speeds are daily (the defines): progress an hour is a 24th
MIN_HIT = 0.005
PROFILE = {"light": 45, "heavy": 70, "torpedo": 100, "depth": 100}
COOLDOWN = {"light": 1, "heavy": 1, "torpedo": 4}
PIERCE = [(2, 1, 2), (1, 1, 1), (0.75, 0.7, 0.75), (0.5, 0.4, 0.5), (0.1, 0.3, 0.1), (0, 0.1, 0)]
WEIGHT = {CAPITAL: (30, 2), SCREEN: (3, 6), SUB: (4, 4), CARRIER: (15, 1), CONVOY: (60, 4)}
SUB_ON_CONVOY = (600, 40)
CONVOY_PROFILE = 85   # CONVOY_HIT_PROFILE
# common/units/equipment/convoys.txt (the one convoy model): no weapons used (offensive_weapons = no)
CONVOY_DESIGN = {"ship_type": "convoy", "organisation": 30,
          "stats": {"max_strength": 60, "surface_visibility": 14, "naval_speed": 12, "reliability": 0.8,
                    "surface_detection": 10, "armor_value": 0}}


class Ship:
    def __init__(self, name, design, side, tf):
        self.name, self.d, self.side, self.tf = name, design, side, tf
        st = design["stats"]
        self.st = st
        self.line = LINE_OF[design["ship_type"]]
        self.max_hp = st["max_strength"]
        self.hp = self.max_hp
        self.max_org = design.get("organisation", 30)
        self.org = self.max_org
        self.cool = {"light": 0, "heavy": 0, "torpedo": 0}
        self.escape = None   # progress 0..1 once escaping
        self.revealed = 0    # hours left revealed (submarines)
        self.gone = None     # "sunk" / "escaped"
        self.dealt = 0.0

    def s(self, k):
        return self.st.get(k, 0.0)

    @property
    def here(self):
        return self.gone is None

    def profile(self):
        if self.line == CONVOY:
            return CONVOY_PROFILE
        vis = self.s("sub_visibility") if self.line == SUB else self.s("surface_visibility")
        return 100 * vis / (0.5 * self.s("naval_speed") + 20)


class TaskForce:
    def __init__(self, tag, name, ships, engage="medium", repair=3):
        self.tag, self.name, self.ships = tag, name, ships
        self.engage, self.repair = ENGAGE[engage], repair
        self.retreating = False


def load():
    designs = json5.load(open(DATA / "hoi4_ship_designs.json5", encoding="utf-8"))["designs"]
    navy = json5.load(open(DATA / "hoi4_navy.json5", encoding="utf-8"))
    return designs, navy


def task_forces(designs, navy, spec, side):
    tag, _, which = spec.partition(":")
    all_tfs = [tf for f in navy[tag]["fleets"] for tf in f["task_forces"]]
    out = []
    for w in which.split(","):
        tf = all_tfs[int(w) - 1] if w.isdigit() else next(t for t in all_tfs if t["name"].startswith(w))
        t = TaskForce(tag, tf["name"], [])
        for s in tf["ships"]:
            d = designs.get(s["design"])
            if d and d.get("ship_type") in LINE_OF:
                t.ships.append(Ship(s["name"], d, side, t))
        out.append(t)
    return out


# --- the rules -----------------------------------------------------------------------------------------------------

def pierce(ratio, idx):
    for th, dmg, crit in PIERCE:
        if ratio >= th:
            return (dmg, crit)[idx]
    return PIERCE[-1][1 + idx]


def strength_against(ships, enemy):
    """Hoi4Navy.StrengthAgainst over ship lists (AGGRESSION_* weights)."""
    alive = [e for e in enemy if e.here]
    all_hp = sum(e.hp for e in alive) or 1
    h = sum(e.hp for e in alive if e.line in (CAPITAL, CARRIER)) / all_hp
    subs_only = alive and all(e.line == SUB for e in alive)
    pierces = [max(e.s("lg_armor_piercing"), e.s("hg_armor_piercing")) for e in alive]
    mean_p = sum(pierces) / len(pierces) if pierces else 0
    total = 0
    for s in ships:
        if not s.here:
            continue
        lg, hg, tor = s.s("lg_attack"), s.s("hg_attack"), s.s("torpedo_attack")
        score = s.s("sub_attack") if subs_only else \
            (1 - h) * (lg + hg * 0.25 + tor * 0.2) + h * (lg * 0.1 + hg + tor * 1.5)
        armour = min(1.5, max(0.5, s.s("armor_value") / mean_p)) if mean_p > 0 else 1.5
        total += score * armour * s.hp / s.max_hp
    return total


class Battle:
    def __init__(self, defenders, attackers, seed=1, base_hit=BASE_HIT, log=False):
        self.sides = [defenders, attackers]
        self.rng = random.Random(seed)
        self.base_hit = base_hit
        self.log = log
        self.hour = 0
        for s in self.ships(0):
            if s.line == SUB:
                s.revealed = 12

    def ships(self, side, present=True):
        return [s for tf in self.sides[side] for s in tf.ships if s.here or not present]

    def positioning(self, side):
        own, foe = self.ships(side), self.ships(1 - side)
        pos = 1.0
        if len(own) >= 4 and foe and len(own) > len(foe):
            pos -= min(0.75, 0.25 * (len(own) / len(foe) - 1))
        det = lambda l: sum(x.s("surface_detection") for x in l) / len(l) if l else 0
        pos += min(0.25, max(0.0, 0.01 * (det(own) - det(foe))))
        return max(0.0, min(1.0, pos))

    def screening(self, side, pos):
        own = [s for s in self.ships(side) if s.escape is None or s.line == CONVOY]
        n = {k: sum(1 for s in own if s.line == k) for k in (SCREEN, CAPITAL, CARRIER, CONVOY)}
        f = 1 - 0.5 * (1 - pos)
        # 3 screens a capital or carrier and 0.5 a convoy; 1 capital a carrier and 0.25 a convoy
        need = 3 * (n[CAPITAL] + n[CARRIER]) + 0.5 * n[CONVOY]
        scr = 1.0 if need == 0 else min(1.0, n[SCREEN] * f / need)
        need = n[CARRIER] + 0.25 * n[CONVOY]
        car = 1.0 if need == 0 else min(1.0, n[CAPITAL] * f / need)
        return scr, car

    def active(self, s):
        if s.escape is not None or s.org <= 0 or s.line == CONVOY:
            return False
        if s.line == CARRIER:
            return True
        if s.line == CAPITAL:
            return self.hour >= 6
        return self.hour >= 8

    def targets(self, shooter, weapon, side, screen_eff):
        foe = [t for t in self.ships(1 - side)]
        visible = [t for t in foe if t.line != SUB or t.revealed > 0]
        groups = [g for g in (SCREEN, CAPITAL, CARRIER) if any(GROUP[t.line] == g for t in visible)]
        if weapon == "depth":
            return [t for t in visible if t.line == SUB]
        if weapon == "light":
            allowed = groups[:1]
            if shooter.line == CARRIER:
                allowed = [g for g in allowed if g != CARRIER]
        elif weapon == "heavy":
            allowed = groups[:2]
        else:  # torpedo
            scr, car = screen_eff
            allowed = [SCREEN]
            if shooter.line == SUB and shooter.tf.engage < 3:
                allowed = []
            if shooter.line != SUB or shooter.tf.engage >= 2:
                if self.rng.random() < 1 - scr:
                    allowed.append(CAPITAL)
                    if self.rng.random() < 1 - car:
                        allowed.append(CARRIER)
        return [t for t in visible if GROUP[t.line] in allowed and t.line != SUB]

    def pick(self, cands, weapon, shooter=None):
        if not cands:
            return None
        ws = []
        for t in cands:
            table = SUB_ON_CONVOY if t.line == CONVOY and shooter is not None and shooter.line == SUB else WEIGHT[t.line]
            w = table[1 if weapon == "light" else 0]
            w *= 1 + (1 - t.hp / t.max_hp)
            w *= 0.5 if t.escape is not None else 1.5
            ws.append(w)
        return self.rng.choices(cands, ws)[0]

    def fire(self, s, weapon, side, pos, screen_eff, foe_pos):
        if weapon == "light" and s.s("sub_attack") > 0 and any(t.line == SUB and t.revealed > 0 for t in self.ships(1 - side)):
            w2, attack = "depth", s.s("sub_attack")
        else:
            w2 = weapon
            attack = s.s({"light": "lg_attack", "heavy": "hg_attack", "torpedo": "torpedo_attack"}[weapon])
        if attack <= 0:
            return
        t = self.pick(self.targets(s, w2, side, screen_eff), w2, s)
        if t is None:
            return
        s.cool[weapon] = COOLDOWN[weapon]
        if s.line == SUB and w2 == "torpedo":
            self.maybe_reveal(s, side, foe_pos, firing=True)
        factor = {"light": "naval_light_gun_hit_chance_factor", "heavy": "naval_heavy_gun_hit_chance_factor"}.get(w2)
        hit = self.base_hit * (1 + (s.s(factor) if factor else 0))
        if w2 == "depth":
            hit *= 1.1
        if s.line in (CAPITAL, CARRIER):
            hit *= 1 + 0.4 * screen_eff[0]
        hit *= 1 - 0.5 * (1 - s.org / s.max_org)
        hit *= min(1.0, (t.profile() / PROFILE[w2]) ** 2)
        hit = max(MIN_HIT, hit)
        if self.rng.random() >= hit:
            return
        dmg = attack * (1 - 0.5 * (1 - pos))
        crit_f = 1.0
        if w2 in ("light", "heavy"):
            pierce_v = s.s("lg_armor_piercing" if w2 == "light" else "hg_armor_piercing")
            armour = t.s("armor_value")
            ratio = pierce_v / armour if armour > 0 else 99
            dmg *= pierce(ratio, 0)
            crit_f = pierce(ratio, 1)
        elif w2 == "torpedo":
            dmg *= 1 - t.s("naval_torpedo_damage_reduction_factor")
        else:
            dmg *= 0.7
        dmg *= 1 + 0.5 * self.rng.uniform(-0.05, 0.95)
        rel = s.s("reliability")
        if w2 == "torpedo":
            if self.rng.random() < 0.1 * (1 + t.s("naval_torpedo_enemy_critical_chance_factor")):
                dmg *= 2
        elif self.rng.random() < 0.05 * crit_f * (1 - t.s("reliability")):
            dmg *= 1 + 4 * (1 - t.s("reliability"))
        before = t.hp / t.max_hp
        t.hp -= 0.6 * dmg
        t.org = max(0.0, t.org - dmg * (1 - before))
        s.dealt += 0.6 * dmg
        if t.hp <= 0:
            t.hp, t.gone = 0, "sunk"
            if self.log:
                print(f"  h{self.hour:3} {t.tf.tag} {t.name} ({t.d['ship_type']}) sunk by {s.name} ({w2})")

    def maybe_reveal(self, sub, side, foe_pos, firing):
        foe = self.ships(1 - side)
        det = [x.s("sub_detection") for x in foe]
        if not det or max(det) <= 0:
            return
        chance = (sum(det) / len(det) * 0.065 * (1.1 if firing else 1)) / max(100 - sub.s("sub_visibility"), 0.1)
        chance *= 1 + (1 - foe_pos)
        if self.rng.random() < chance:
            sub.revealed = 8

    def hour_step(self):
        pos = [self.positioning(0), self.positioning(1)]
        screen = [self.screening(0, pos[0]), self.screening(1, pos[1])]
        order = [(side, s) for side in (0, 1) for s in self.ships(side)]
        self.rng.shuffle(order)
        for side, s in order:
            if not s.here or not self.active(s):
                continue
            for w in ("light", "heavy", "torpedo"):
                if s.cool[w] > 0:
                    s.cool[w] -= 1
                    continue
                self.fire(s, w, side, pos[side], screen[1 - side], pos[1 - side])
        for side in (0, 1):
            for s in self.ships(side):
                if s.line == SUB:
                    if s.revealed > 0:
                        s.revealed -= 1
                    else:
                        self.maybe_reveal(s, side, pos[1 - side], firing=False)
        self.retreats(pos, screen)
        self.hour += 1

    def retreats(self, pos, screen):
        if self.hour < 8:
            for side in (0, 1):
                for s in self.ships(side):
                    if s.line == CONVOY:
                        self.escape_step(s, side, screen)
            return
        for side in (0, 1):
            foe = self.ships(1 - side)
            for tf in self.sides[side]:
                own = [s for s in tf.ships if s.here]
                if not own:
                    continue
                if not tf.retreating:
                    mine, theirs = strength_against(own, foe), strength_against(foe, own)
                    if (mine <= 0 or theirs > mine * AGGRESSION[tf.engage]) and self.rng.random() < 0.2:
                        tf.retreating = True
                        if self.log:
                            print(f"  h{self.hour:3} {tf.tag} {tf.name} retreats ({mine:.0f} against {theirs:.0f})")
                for s in own:
                    if s.escape is None and s.line != CONVOY:
                        lost = RETREAT_LOST[tf.repair]
                        if lost is not None and s.line in (CAPITAL, CARRIER):
                            lost = min(1.0, lost * 2)
                        if tf.retreating or s.org <= 0 or (lost is not None and 1 - s.hp / s.max_hp >= lost):
                            s.escape = 0.0
                    else:
                        self.escape_step(s, side, screen)

    def escape_step(self, s, side, screen):
        """An hour of escaping (convoys run from the first hour)."""
        if s.escape is None:
            s.escape = 0.0
            return
        speed = 0.05 + 0.005 * s.s("naval_speed") + min(0.5, 0.015 * self.hour / 24)
        if s.line == SUB:
            speed += 0.35 if s.revealed == 0 else 0.1
        if s.line in (CAPITAL, CARRIER, CONVOY):
            speed *= 1 + 0.2 * screen[side][0]
        if s.line in (CARRIER, CONVOY):
            speed *= 1 + 0.2 * screen[side][1]
        s.escape += speed / ESCAPE_DIVISOR
        if s.escape >= 1:
            s.gone = "escaped"

    def run(self, max_hours=24 * 14):
        while self.hour < max_hours and self.ships(0) and self.ships(1):
            self.hour_step()
        return self.hour


def summary(sides):
    out = []
    for tfs in sides:
        ships = [s for tf in tfs for s in tf.ships]
        sunk = sum(1 for s in ships if s.gone == "sunk")
        hp = sum(s.hp for s in ships) / max(1, sum(s.max_hp for s in ships))
        out.append((sunk, len(ships), hp))
    return out


def run(designs, navy, a, b, seeds=20, base_hit=BASE_HIT, log=False, engage=None):
    hours, res = [], []
    for seed in range(seeds):
        d, t = task_forces(designs, navy, a, 0), task_forces(designs, navy, b, 1)
        if engage:
            for tf in d + t:
                tf.engage = ENGAGE[engage]
        bt = Battle(d, t, seed, base_hit, log and seed == 0)
        hours.append(bt.run())
        res.append(summary([d, t]))
    n = len(res)
    mean = lambda f: sum(f(r) for r in res) / n
    names = lambda spec: spec
    print(f"{a} (defends) against {b}: {sum(hours) / n:.0f} h on average (min {min(hours)}, max {max(hours)})")
    for i, spec in enumerate((a, b)):
        print(f"    {spec:28} sunk {mean(lambda r: r[i][0]):5.1f} of {res[0][i][1]:3}, HP left {mean(lambda r: r[i][2]) * 100:3.0f}%")


def checks(designs):
    print("Checks against the wiki's worked examples:")
    lc = {"stats": {"surface_visibility": 15, "naval_speed": 32.0, "max_strength": 1}, "ship_type": "light_cruiser"}
    s = Ship("lc", lc, 0, None)
    prof = s.profile()
    hit_rel = 1.025 * min(1, (prof / 45) ** 2)
    print(f"  1936 light cruiser (visibility 15, 32 kn): profile {prof:.1f} (wiki 41.7); light gun with basic fire "
          f"control {hit_rel * 100:.1f}% of the base hit chance (wiki 87.9%)")
    hp, mx, seq = 100.0, 100.0, []
    for _ in range(4):
        before = hp / mx
        seq.append((round(0.6 * 50), round(50 * (1 - before))))
        hp -= 0.6 * 50
    print(f"  ship of 100 HP hit four times for 50: HP/org damage {seq} (wiki [(30, 0), (30, 15), (30, 30), (30, 45)])")
    print(f"  damage randomness: x{1 + 0.5 * -0.05:.3f} to x{1 + 0.5 * 0.95:.3f} (wiki -2.5% to +47.5%)")
    print()


MATCHUPS = [
    ("ENG:Humber", "GER:Hochseeflotte"),       # 8 destroyers caught by the German surface fleet
    ("GER:Hochseeflotte", "ENG:Home Fleet"),   # the German fleet against the Home Fleet
    ("ENG:Humber", "GER:Ostseeflotte"),        # the phase 4 test: strike force on the Humber Force
    ("ENG:Humber", "GER:I. U-Boots"),          # U-boats on destroyers (defenders' subs aren't revealed: attackers)
]


def main():
    designs, navy = load()
    args = [a for a in sys.argv[1:] if not a.startswith("--")]
    seeds = int(sys.argv[sys.argv.index("--seeds") + 1]) if "--seeds" in sys.argv else 20
    base_hit = float(sys.argv[sys.argv.index("--base-hit") + 1]) if "--base-hit" in sys.argv else BASE_HIT
    log = "--log" in sys.argv
    global ESCAPE_DIVISOR
    if "--escape-hourly" in sys.argv:
        ESCAPE_DIVISOR = 1
    if len(args) >= 2:
        run(designs, navy, args[0], args[1], seeds, base_hit, log)
        return
    checks(designs)
    for a, b in MATCHUPS:
        run(designs, navy, a, b, seeds, base_hit, log)


if __name__ == "__main__":
    main()
