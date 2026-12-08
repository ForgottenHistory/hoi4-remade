"""Load a save, advance N days through the bridge, print each system's ms per game day from perf.tsv.

    python Tools/benchmark/bench_save.py [SAVE] [DAYS]      (default bench_1943, 30)

The game must be in Play. Reads the newest recording's last DAYS - 1 perf.tsv rows."""
import csv, os, subprocess, sys

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
BRIDGE = os.path.join(ROOT, "Assets", "Archon-Engine", "Tools~", "bridge", "bridge.py")
save = sys.argv[1] if len(sys.argv) > 1 else "bench_1943"
days = int(sys.argv[2]) if len(sys.argv) > 2 else 30

def bridge(*cmds):
    out = subprocess.run([sys.executable, BRIDGE, *cmds], capture_output=True, text=True, timeout=1800)
    return out.stdout.strip()

# time running before a country is picked makes the session an observer's (loading first plays the country the
# selection screen has highlighted, and that country's AI is then off)
bridge("advance 1 hours")
print(bridge(f"load {save}", "country", "time").splitlines()[-1])
print(bridge(f"advance {days}").splitlines()[-1])
recs = os.path.join(ROOT, "Recordings")
rec = max((d for d in os.listdir(recs) if d != "benchmark"), key=lambda d: os.path.getmtime(os.path.join(recs, d)))
rows = list(csv.DictReader(open(os.path.join(recs, rec, "perf.tsv"), encoding="utf-8"), delimiter="\t"))
rows = rows[-(days - 1):]  # the days advanced; the first one after the load also holds what ran before it
f = lambda v: float(v) if v else 0.0
cols = list(rows[0].keys())
systems = cols[cols.index("combat_h"):cols.index("combat_h_max")]
extra = [c for c in cols[cols.index("divisions") + 1:]] + ["plans_refresh", "plans_distribute", "plans_ai"]
avg = {c: sum(f(r[c]) for r in rows) / len(rows) for c in systems + extra + ["sim_ms", "divisions"]}
print(f"{rec}: {len(rows)} days from {rows[0]['date'][:10]}, {avg['divisions']:.0f} divisions, simulation {avg['sim_ms']:.1f} ms a day")
print("  " + ", ".join(f"{c} {avg[c]:.1f}" for c in sorted(systems, key=lambda c: -avg[c]) if avg[c] >= 0.3))
print("  parts: " + ", ".join(f"{c} {avg[c]:.1f}" for c in extra))
