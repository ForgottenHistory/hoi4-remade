"""
Stacked front lines (Germany vs Poland, 1936): several armies' lines along the same border are drawn side by
side instead of on top of each other, like HOI4 (checked against an HOI4 screenshot of three armies on the
Silesian border: each line its own band, Army 1 at the border, the next ones further into our land, touching).

Rule tried here, for the C# port:
- Each plan's chain is built from its border arcs as today (enemy on the left of travel).
- Per arc, the plans drawing it are ranked by army (then plan id); a plan's rank on an arc is its slot there.
- Every chain point gets its arc's slot; the slots are smoothed along the chain (where another army's line starts
  or ends the line eases over instead of jumping), then each point moves towards our side (right of travel) by
  slot x STEP line widths.
- Then the usual resample + relax.

Outputs stack_placed.png (the three lines) and stack_flat.png (today: all on the border).

Usage: python stack.py [step_in_widths] [ease_px]
"""
import sys
import numpy as np
import common
from common import load
import battleplan_line as bl

common.CACHE = common.os.path.join(common.HERE, "_cache_stack.pkl")
CROP = (3036, 430, 84, 100)
bl.S = 10
bl.PLAYER, bl.TARGET = "GER", "POL"
bl.COLORS.update({"GER": (95, 95, 95), "POL": (200, 120, 150)})
STEP = float(sys.argv[1]) if len(sys.argv) > 1 else 1.0
EASE = float(sys.argv[2]) if len(sys.argv) > 2 else 3.0
WIDTH = 1.7                                      # lineWidthPx in Hoi4BattlePlans
ARMY_COLORS = [(0.85, 0.22, 0.25), (0.86, 0.66, 0.25), (0.20, 0.72, 0.72)]


def arc_key(pts):
    return (round(pts[0][0] * 2), round(pts[0][1] * 2), round(pts[-1][0] * 2), round(pts[-1][1] * 2))


def chain_with_arcs(arcs):
    """bl.chain, also returning per point the index of the arc it came from."""
    key = lambda p: (round(p[0] * 2), round(p[1] * 2))
    by_end = {}
    for i, (pts, _, _) in enumerate(arcs):
        by_end.setdefault(key(pts[0]), []).append(i)
        by_end.setdefault(key(pts[-1]), []).append(i)
    used = [False] * len(arcs)
    out = []
    ends = lambda i: len(by_end[key(arcs[i][0][0])]) == 1 or len(by_end[key(arcs[i][0][-1])]) == 1
    for s in sorted(range(len(arcs)), key=lambda i: not ends(i)):
        if used[s]:
            continue
        used[s] = True
        pts = [tuple(p) for p in arcs[s][0]]
        src = [s] * len(pts)
        if len(by_end[key(pts[0])]) != 1 and len(by_end[key(pts[-1])]) == 1:
            pts.reverse()
        enemy, own = {arcs[s][1]}, {arcs[s][2]}
        for _ in range(2):
            while True:
                end = key(pts[-1])
                nxt = next((j for j in by_end.get(end, []) if not used[j]), None)
                if nxt is None:
                    break
                used[nxt] = True
                np_ = [tuple(p) for p in arcs[nxt][0]]
                if key(np_[0]) != end:
                    np_.reverse()
                pts.extend(np_[1:]); src.extend([nxt] * (len(np_) - 1))
                enemy.add(arcs[nxt][1]); own.add(arcs[nxt][2])
            pts.reverse(); src.reverse()
        out.append((np.array(pts), np.array(src), enemy, own))
    return out


def offset_chain(pts, slots, step, ease):
    """Move each point towards our side (right of travel: enemy is left) by its eased slot x step."""
    seg = np.hypot(*np.diff(pts, axis=0).T)
    s = np.concatenate([[0], np.cumsum(seg)])
    eased = slots.astype(float).copy()
    if ease > 0 and len(pts) > 2:
        # average over +-ease px of chain length
        for i in range(len(pts)):
            m = np.abs(s - s[i]) <= ease
            eased[i] = slots[m].mean()
    d = np.gradient(pts, axis=0)
    d /= np.hypot(*d.T)[:, None] + 1e-9
    left = np.column_stack([d[:, 1], -d[:, 0]])        # image coords, y down (bl.orient's left)
    return pts - left * (eased * step)[:, None]


def main():
    ids, owner, arcs = load(CROP)
    border = bl.border_arcs(owner, arcs)
    # three armies: Army 1 the whole border, Army 2 the southern two thirds, Army 3 the southern half
    order = sorted(range(len(border)), key=lambda i: np.mean(border[i][0][:, 1]))   # north to south
    n = len(order)
    plans = [set(order), set(order[n // 3:]), set(order[n // 2:])]
    slot_of = {}
    for i in range(len(border)):
        rank = 0
        for k, members in enumerate(plans):
            if i in members:
                slot_of[(k, i)] = rank
                rank += 1
    bg = bl.background(ids, owner)
    flat, stacked = bg.copy(), bg.copy()
    mask, pattern = bl.tex("defensive_line_mask"), bl.tex("defensive_line")
    for k in reversed(range(len(plans))):        # outer lines first
        sub = [border[i] for i in sorted(plans[k])]
        sub_index = sorted(plans[k])
        chains = chain_with_arcs(sub)
        flat_chains, placed = [], []
        for pts, src, enemy, own in chains:
            oriented = bl.orient(ids, [(pts, enemy, own)])[0]
            if oriented is not pts:
                pts, src = pts[::-1], src[::-1]
            slots = np.array([slot_of[(k, sub_index[j])] for j in src])
            flat_chains.append(bl.relax(pts, 0.25, 14))
            placed.append(bl.relax(offset_chain(pts, slots, STEP * WIDTH, EASE), 0.25, 14))
        flat = bl.draw_line(flat, flat_chains, WIDTH, mask, pattern, 3.2, ARMY_COLORS[k])
        stacked = bl.draw_line(stacked, placed, WIDTH, mask, pattern, 3.2, ARMY_COLORS[k])
        print(f"army {k + 1}: {len(sub)} arcs, {len(chains)} chains")
    bl.save(flat, "stack_flat.png")
    bl.save(stacked, "stack_placed.png")


if __name__ == "__main__":
    main()
