"""Army experience in a real HOI4 game, from a recording's daily country blocks (country/DAY.txt.gz, one country
each): per day the stored army experience, its change, HOI4's own figure for the day's gain from exercises
(experience_status: army_experience_daily_training), the army size that gain is divided by
(num_armies_for_training) and the divisions on exercise (the training=24 entries of xp_by_template).

What it checks (Hoi4Experience):
- exercises: daily_training ~ min(0.08, divisions on exercise x 0.0015 x 62 / army size); the `k` column is
  daily_training x army size / exercising divisions, 0.093 in theory (UNIT_EXPERIENCE_PER_TRAINING_DAY x
  TRAINING_EXPERIENCE_SCALE; lower while divisions are short of strength or still marching);
- the army size follows the division count up at once and down by about 0.1 a day;
- the rest of a day's change is flat modifiers (experience_gain_army), combat, focuses and spending.

    python Tools/reference/hoi4_experience.py [REC] [--from 1939-08-25] [--to 1939-10-01] [--all]
REC defaults to the reference workspace's vanilla_ger_1936. Without --all, prints the days something changed.
"""
import argparse
import gzip
import re
import statistics
from pathlib import Path

REF = Path(r"D:\Stuff\Coding\hoi4\hoi4-recorder\recordings")


def day_figures(path):
    s = gzip.open(path, "rt", encoding="utf-8", errors="replace").read()
    i = s.find("experience_status={")
    if i < 0:
        return None
    blk = s[i:s.find("\n\t\treinforcement", i)]
    num = lambda k: float(m.group(1)) if (m := re.search(k + r"=([\d.\-]+)", blk)) else None
    exercising = len(re.findall(r"\btraining=24\b", blk))
    return {"xp": num("army_experience"), "training": num("army_experience_daily_training") or 0.0,
            "armies": num("num_armies_for_training"), "exercising": exercising}


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("rec", nargs="?", default=str(REF / "vanilla_ger_1936"))
    ap.add_argument("--from", dest="start", default="")
    ap.add_argument("--to", dest="end", default="9999")
    ap.add_argument("--all", action="store_true")
    a = ap.parse_args()
    rec = Path(a.rec)
    if not rec.exists():
        rec = REF / a.rec
    files = sorted((rec / "country").glob("*.txt.gz"))
    print("date        army xp   change  training  armies  exercising  k")
    prev, ks = None, []
    for f in files:
        day = f.name[:10]
        if not (a.start <= day <= a.end):
            continue
        d = day_figures(f)
        if d is None or d["xp"] is None:
            continue
        change = d["xp"] - prev["xp"] if prev else 0.0
        k = d["training"] * d["armies"] / d["exercising"] if d["exercising"] and d["armies"] and d["training"] < 0.0799 else None
        if k:
            ks.append(k)
        moved = prev is None or abs(change) > 1e-4 or d["exercising"] != prev["exercising"] or d["armies"] != prev["armies"]
        if a.all or moved:
            print(f"{day}  {d['xp']:8.3f}  {change:+7.3f}  {d['training']:.5f}  {d['armies'] or 0:6.1f}  {d['exercising']:10d}  "
                  + (f"{k:.3f}" if k else "-"))
        prev = d
    if ks:
        ks.sort()
        print(f"\nk over {len(ks)} days: median {statistics.median(ks):.3f}, p10 {ks[len(ks) // 10]:.3f}, "
              f"p90 {ks[9 * len(ks) // 10]:.3f} (theory 0.093)")


if __name__ == "__main__":
    main()
