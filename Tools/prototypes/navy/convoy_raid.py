"""Convoy raids on the 1936 fleets: how often a raiding task force finds convoys, how many it catches, the battle
(naval_battle.py, convoys in the carrier group) and what escorts change. Run: python convoy_raid.py [--seeds N]

The rules, from the defines (NNavy) and the wiki's Naval missions and Naval battle pages; "ours" marks a reading
where the sources say nothing:

  convoys    the one convoy model (common/units/equipment/convoys.txt): 60 HP, 30 organisation, 12 knots,
             visibility 14, no weapons used (offensive_weapons = no). A constant hit profile of 85
             (CONVOY_HIT_PROFILE). In battle they are in the carrier group, run from the first hour, and need 0.5
             screens and 0.25 capitals each for full screening. Target weights: submarines on convoys 600 (40 with
             light guns), other ships 60 (4).
  coverage   a raiding task force covers 1.5 regions at full efficiency (CONVOY_RAID_MAX_REGION_TO_TASKFORCE_RATIO);
             an escorting one 5 regions (CONVOY_DEFENSE_MAX_REGION_TO_TASKFORCE_RATIO) and its ships 12 convoys each
             (CONVOY_DEFENSE_MAX_CONVOY_TO_SHIP_RATIO). Efficiency = the lower of the two shares, at most 1.
  finding    every hour a raiding task force in a region where enemy convoys pass rolls CONVOY_DETECTION_CHANCE_BASE
             (4.12%) x its efficiency (ours: the defines' spotting terms that follow it are folded into the gate).
             After a raid it waits CONVOY_SPOTTING_COOLDOWN (0.3 of the route's travel time, 36 to 168 hours).
  catching   CONVOY_ATTACK_BASE_FACTOR (15%) of the convoys in the region, +0.1% a point of the raiders' summed
             surface detection (COMBAT_DETECTED_CONVOYS_FROM_SURFACE_DETECTION_STAT), at least one.
  escorts    an escorting task force of the convoys' side covering the region joins at once at full efficiency; at
             less, only that share of its ships comes (EFFICIENCY_TO_JOIN_COMBAT_RATIO_PENALTY 1) and they arrive
             (1 - efficiency) x 100 hours late (EFFICIENCY_TO_TIME_TO_JOIN_COMBAT_PENALTY).
  after      damaged convoys that got away sink with 0.5 x the share of HP they lost (CONVOY_SINKING_SPILLOVER); the
             others are repaired at once.

Not in: planes, mines, the convoy efficiency that losses lower (CONVOY_EFFICIENCY_*: in the C# port, it scales
routes), war support and war score for convoys sunk.
"""
import random
import sys

import naval_battle as nb

DETECT = 0.0412
INTERCEPT = 0.15
DETECT_STAT = 0.001
RAID_REGIONS, ESCORT_REGIONS, ESCORT_CONVOYS = 1.5, 5.0, 12.0
JOIN_DELAY = 100
SPILLOVER = 0.5


def convoys(n, side):
    tf = nb.TaskForce("CONV", "convoys", [])
    tf.ships = [nb.Ship(f"convoy {i + 1}", nb.CONVOY_DESIGN, side, tf) for i in range(n)]
    return tf


def raid_efficiency(task_forces, regions):
    return min(1.0, RAID_REGIONS * task_forces / regions)


def escort_efficiency(task_forces, ships, regions, convoys_covered):
    return min(1.0, ESCORT_REGIONS * task_forces / regions, ESCORT_CONVOYS * ships / max(1, convoys_covered))


class RaidBattle(nb.Battle):
    """A battle where late escorts join at their hour."""

    def __init__(self, defenders, attackers, late, seed):
        super().__init__(defenders, attackers, seed)
        self.late = late   # [(hour, task force)]

    def hour_step(self):
        for h, tf in list(self.late):
            if self.hour >= h:
                self.sides[0].append(tf)
                self.late.remove((h, tf))
        super().hour_step()

    def run(self, max_hours=24 * 14):
        # the convoys' side is there while a convoy is (escorts stay while they fight)
        while self.hour < max_hours and self.ships(1) and (any(s.line == nb.CONVOY for s in self.ships(0)) or
                                                          (self.ships(0) and not self.late)):
            self.hour_step()
        return self.hour


def raid(designs, navy, raiders, in_region, escort=None, eff=1.0, seed=0, engage=None):
    rng = random.Random(seed * 7919 + 1)
    att = nb.task_forces(designs, navy, raiders, 1)
    if engage:
        for tf in att:
            tf.engage = nb.ENGAGE[engage]
    det = sum(s.s("surface_detection") for tf in att for s in tf.ships)
    n = max(1, round(in_region * min(1.0, INTERCEPT + DETECT_STAT * det)))
    conv = convoys(n, 0)
    defenders, late = [conv], []
    if escort:
        for tf in nb.task_forces(designs, navy, escort, 0):
            k = round(len(tf.ships) * eff)
            tf.ships = tf.ships[:k]
            if not tf.ships:
                continue
            if eff >= 1:
                defenders.append(tf)
            else:
                late.append((round((1 - eff) * JOIN_DELAY), tf))
    b = RaidBattle(defenders, att, late, seed)
    hours = b.run()
    sunk = sum(1 for s in conv.ships if s.gone == "sunk")
    spill = 0
    for s in conv.ships:
        if s.gone != "sunk" and s.hp < s.max_hp and rng.random() < SPILLOVER * (1 - s.hp / s.max_hp):
            spill += 1
    raiders_sunk = sum(1 for tf in att for s in tf.ships if s.gone == "sunk")
    escorts_sunk = sum(1 for tf in b.sides[0][1:] for s in tf.ships if s.gone == "sunk")
    return n, sunk + spill, raiders_sunk, escorts_sunk, hours


def scenario(designs, navy, label, raiders, in_region, escort=None, eff=1.0, seeds=20, engage=None,
             raid_eff=1.0, cooldown=72):
    rs = [raid(designs, navy, raiders, in_region, escort, eff, s, engage) for s in range(seeds)]
    mean = lambda i: sum(r[i] for r in rs) / len(rs)
    # raids a month: an expected wait of 1 / (4.12% x efficiency) hours to find them, the battle (the raider is
    # held there), then the cooldown
    per_month = 720 / (1 / (DETECT * raid_eff) + mean(4) + cooldown)
    print(f"{label}")
    print(f"    caught {mean(0):4.1f} of {in_region}, sunk {mean(1):4.1f} a raid ({mean(4):.0f} h); raiders sunk "
          f"{mean(2):.2f}, escorts sunk {mean(3):.2f}; about {per_month:.1f} raids a month: "
          f"{per_month * mean(1):.0f} convoys sunk a month")


def main():
    designs, navy = nb.load()
    seeds = int(sys.argv[sys.argv.index("--seeds") + 1]) if "--seeds" in sys.argv else 20
    if "--escape-hourly" in sys.argv:
        nb.ESCAPE_DIVISOR = 1
    print("Efficiency: 2 raiding task forces over 4 regions", f"{raid_efficiency(2, 4):.2f};",
          "1 escort task force of 8 ships over 3 regions with 120 convoys", f"{escort_efficiency(1, 8, 3, 120):.2f}")
    print()
    U = "GER:I. U-Boots"
    scenario(designs, navy, "U-boats (8, medium risk) on 60 convoys in the region, no escort", U, 60, seeds=seeds)
    scenario(designs, navy, "U-boats on 60 convoys, Humber Force (8 destroyers) escorting at 100%", U, 60,
             "ENG:Humber", 1.0, seeds)
    scenario(designs, navy, "U-boats on 60 convoys, Humber Force escorting at 50% (4 ships, 50 h late)", U, 60,
             "ENG:Humber", 0.5, seeds)
    scenario(designs, navy, "U-boats at high risk on 60 convoys, Humber Force escorting at 100%", U, 60,
             "ENG:Humber", 1.0, seeds, engage="high")
    scenario(designs, navy, "Ostseeflotte (surface raiders) on 60 convoys, no escort", "GER:Ostseeflotte", 60,
             seeds=seeds)
    scenario(designs, navy, "U-boats on 10 convoys, no escort", U, 10, seeds=seeds)


if __name__ == "__main__":
    main()
