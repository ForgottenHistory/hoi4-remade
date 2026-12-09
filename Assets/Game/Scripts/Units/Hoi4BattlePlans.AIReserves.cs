using System;
using System.Collections.Generic;
using Hoi4.Map;
using FP = Core.Data.FixedPoint64;

namespace Hoi4.Units
{
    /// <summary>
    /// GAME: where the war AI's surplus waits (Docs/war-ai.md, Reserves). The reserve is what the armies didn't
    /// take: their budgets are capped by what the fronts' supply feeds, so a large army at war has many more
    /// divisions than its fronts can use. They used to stand wherever their last war or march left them: Germany,
    /// mid-1943 in a stress test, had 365 of 538 divisions idle in France, Switzerland and Yugoslavia while its own
    /// coasts and borders stood empty. Per AI country at war, at its hour, after the armies took their divisions:
    /// - Weekly plan, per landmass (Landmasses), over its reserve divisions there (no army; not fighting,
    ///   retreating, borrowed, being shipped, at sea or in an invasion; those marching count where they go):
    ///   0. Gaps: front provinces no army division stands on or marches to, one each (the line is covered before
    ///      anything else: Italy's reserve walked to ports and peaceful borders while 3 of its 10 front provinces in
    ///      Ethiopia stood empty and the enemy walked in).
    ///   1. Ports: our ports (Hoi4Ports, controlled by us, off the front) one division each, by PortWeight plus
    ///      the port's victory points (an invasion lands at a port's coast; HOI4's AI garrisons its ports too).
    ///   2. Borders: our side's provinces (AISide) next to a country we're not at war with, off the front: each
    ///      at least one, up to BorderMax where a war with that neighbour is likely (NeighbourThreats), weighted
    ///      1 + threat.
    ///   3. Reserve lines (AIDefence, SolveReserveLines): on a landmass with a front, lines behind it, one behind the
    ///      other while the rest lasts, each province as many as the line wants there. The armies fight for every
    ///      province of the front, as HOI4's AI does; a breakthrough meets a manned line instead of empty land.
    ///      Not fought on, so solved rarely: again after ReserveLineDays, when the front or the reserve left for
    ///      the lines changed by a third, or when the enemy reached a line (a front province lost or at the front).
    ///   4. Garrisons: the rest over the capital (CapitalWeight + its victory points), victory points and ports
    ///      (PortWeight), as in peacetime.
    ///   Each place at most what its hub supply feeds (at least one). Who goes where: as in peacetime (Assign:
    ///   one on or heading to a place keeps it, then nearest pairs). Divisions left over stay where they are.
    /// - Daily orders: divisions not at their place march there, at most max(4, a tenth of the reserve) a day.
    /// - Daily gaps (FillGaps): a front province nobody stands on or marches to gets the nearest free reserve
    ///   division within GapHops (not one holding another front province), as its post.
    /// They stay reserve: an army short of divisions takes them as before (UpdateMembership), posted or on their
    /// way. The front's provinces are left to the armies. Noted: "ai_country" (posts, post_move, reserve_lines).
    /// </summary>
    public sealed partial class Hoi4BattlePlans
    {
        // Per country at war: the last plan's day and each reserve division's place (saved with the peace garrisons)
        readonly Dictionary<ushort, PeaceState> reservePosts = new Dictionary<ushort, PeaceState>();

        // Per country at war, per landmass: its reserve lines, front first, and what they were solved for (saved)
        sealed class ReserveLineSet
        {
            public int Day, Front, Reserve;
            public List<DefenceLine> Lines = new List<DefenceLine>();
        }
        readonly Dictionary<ushort, SortedDictionary<int, ReserveLineSet>> reserveLines = new Dictionary<ushort, SortedDictionary<int, ReserveLineSet>>();

        static int ReserveLineDays => Hoi4.AI.Hoi4AIDefines.Acting.Defence.ReserveLineDays;

        bool ReserveFree(ushort u, Hoi4Armies armies) =>
            armies.ArmyOf(u) == null && !shipping.Contains(u) && PeaceFree(u);

        void PostReserves(ushort country)
        {
            var armies = Hoi4Armies.Instance;
            if (armies == null || landProvinces == null || Hoi4Divisions.Instance == null) return;
            if (!reservePosts.TryGetValue(country, out var ps)) reservePosts[country] = ps = new PeaceState();
            if (ps.LastPlan == int.MinValue || Today - ps.LastPlan >= PlanDays)
            {
                long t = CostStart();
                PlanReservePosts(country, ps, armies);
                ps.LastPlan = Today;
                Spent("ai_reserve_plan", t);
            }
            IssueReserveOrders(country, ps, armies);
            FillGaps(country, ps, armies);
        }

        static int GapHops => Hoi4.AI.Hoi4AIDefines.Acting.Country.GapHops;

        /// <summary>Front provinces of our side that no division of ours stands on or marches to (COUNTRESERVE: the
        /// reserve's count too; else only the others', so a reserve division holding a gap keeps it). Ids in order.</summary>
        List<ushort> FrontGaps(ushort country, Hoi4Armies armies, bool countReserve, out HashSet<ushort> front)
        {
            var units = gameState.Units;
            var queue = units.MovementQueue;
            var diplomacy = gameState.Diplomacy;
            var side = AISide(country);
            var covered = new HashSet<ushort>();
            foreach (ushort u in units.GetCountryUnits(country))
            {
                if (!units.HasUnit(u)) continue;
                if (!countReserve && ReserveFree(u, armies)) continue;
                covered.Add(queue.IsUnitMoving(u) ? HeadingTo(u) : units.GetUnit(u).provinceID);
            }
            front = new HashSet<ushort>();
            var gaps = new List<ushort>();
            foreach (ushort p in landProvinces)
            {
                if (!side[p] || Hoi4Regions.IsImpassable(p)) continue;
                bool isFront = false;
                foreach (ushort n in Neighbours(p))
                {
                    ushort c = hourCtrl[n];
                    if (c != 0 && c != country && !Hoi4Regions.IsImpassable(n) && diplomacy.IsAtWar(country, c)) { isFront = true; break; }
                }
                if (!isFront) continue;
                front.Add(p);
                if (!covered.Contains(p)) gaps.Add(p);
            }
            return gaps;
        }

        /// <summary>Daily: each gap in the line (FrontGaps) gets the nearest free reserve division standing still within
        /// GapHops through our side's land, not one on another front province; it becomes that division's post. At
        /// most max(4, a tenth of the gaps) orders a day. Gaps and rings in id order.</summary>
        void FillGaps(ushort country, PeaceState ps, Hoi4Armies armies)
        {
            var units = gameState.Units;
            var queue = units.MovementQueue;
            var gaps = FrontGaps(country, armies, true, out var front);
            if (gaps.Count == 0) return;
            var side = AISide(country);
            var freeAt = new Dictionary<ushort, List<ushort>>();
            var own = units.GetCountryUnits(country);
            own.Sort();
            foreach (ushort u in own)
            {
                if (!ReserveFree(u, armies) || queue.IsUnitMoving(u)) continue;
                ushort p = units.GetUnit(u).provinceID;
                if (front.Contains(p)) continue; // holding the line already
                if (!freeAt.TryGetValue(p, out var list)) freeAt[p] = list = new List<ushort>();
                list.Add(u);
            }
            if (freeAt.Count == 0) return;
            int cap = Math.Max(4, gaps.Count / 10);
            var moved = new List<string>();
            foreach (ushort gap in gaps)
            {
                if (moved.Count >= cap) break;
                ushort pick = 0;
                var seen = new HashSet<ushort> { gap };
                var ring = new List<ushort> { gap };
                for (int hop = 0; hop < GapHops && ring.Count > 0 && pick == 0; hop++)
                {
                    var next = new List<ushort>();
                    foreach (ushort p in ring)
                        foreach (ushort n in Neighbours(p))
                            if (side[n] && !Hoi4Regions.IsImpassable(n) && seen.Add(n)) next.Add(n);
                    next.Sort();
                    foreach (ushort p in next)
                        if (freeAt.TryGetValue(p, out var here) && here.Count > 0) { pick = here[0]; here.RemoveAt(0); break; }
                    ring = next;
                }
                if (pick == 0) continue;
                var unit = units.GetUnit(pick);
                if (!OrderMove(pick, unit, gap, log: false)) continue;
                ps.Target[pick] = gap;
                moved.Add($"{pick} {unit.provinceID}->{gap}");
            }
            if (moved.Count > 0)
                Core.Recording.SessionRecorder.Note("ai_country", "gap_fill", country, 0, 0, 0,
                    $"{moved.Count} of {gaps.Count} gaps in the line: {string.Join(", ", moved)}");
        }

        void PlanReservePosts(ushort country, PeaceState ps, Hoi4Armies armies)
        {
            SnapshotHour();
            var diplomacy = gameState.Diplomacy;
            var units = gameState.Units;
            var queue = units.MovementQueue;
            var divs = Hoi4Divisions.Instance;
            int[] lab = Landmasses(country);
            int Label(ushort p) => p < lab.Length ? lab[p] : -1;

            // the reserve per landmass, where each stands (or marches to)
            var own = units.GetCountryUnits(country);
            own.Sort();
            var pool = new SortedDictionary<int, List<ushort>>();
            var at = new Dictionary<ushort, ushort>();
            FP use = FP.Zero;
            int counted = 0;
            foreach (ushort u in own)
            {
                if (!ReserveFree(u, armies)) continue;
                ushort p = queue.IsUnitMoving(u) ? HeadingTo(u) : units.GetUnit(u).provinceID;
                int l = Label(p);
                if (l < 0) continue;
                at[u] = p;
                if (!pool.TryGetValue(l, out var list)) pool[l] = list = new List<ushort>();
                list.Add(u);
                var dv = divs.Get(u);
                if (dv != null) { use += dv.SupplyUse; counted++; }
            }
            ps.Target.Clear();
            if (pool.Count == 0) return;
            FP avgUse = counted > 0 ? use / counted : FP.One;
            int Feeds(ushort p) =>
                avgUse > FP.Zero ? Math.Max(1, (Hoi4.Supply.Hoi4Supply.HubSupply(p) / avgUse).ToInt()) : BorderMax;

            // the places, per landmass: ports, borders with countries we're not at war with, garrisons
            var threats = new NeighbourThreats(this, country);
            var ports = new HashSet<ushort>();
            if (Hoi4.Supply.Hoi4Ports.Available) foreach (ushort p in Hoi4.Supply.Hoi4Ports.Ports) ports.Add(p);
            var war = Hoi4.War.Hoi4War.Instance;
            ushort capital = Hoi4Capitals.Of(Tag(country));
            var side = AISide(country);
            var portPlaces = new Dictionary<int, SortedDictionary<ushort, int>>();
            var borderPlaces = new Dictionary<int, SortedDictionary<ushort, int>>();
            var borderCap = new Dictionary<ushort, int>();
            var garrisons = new Dictionary<int, SortedDictionary<ushort, int>>();
            var threatsOn = new Dictionary<int, SortedDictionary<ushort, int>>(); // landmass -> neighbour -> provinces
            var frontOn = new Dictionary<int, int>();                              // landmass -> front provinces
            var atFront = new HashSet<ushort>();
            var gapPlaces = new Dictionary<int, SortedDictionary<ushort, int>>();
            foreach (ushort g in FrontGaps(country, armies, false, out _))
            {
                int gl = Label(g);
                if (gl < 0 || !pool.ContainsKey(gl)) continue;
                if (!gapPlaces.TryGetValue(gl, out var gm)) gapPlaces[gl] = gm = new SortedDictionary<ushort, int>();
                gm[g] = 1;
            }
            void Add(Dictionary<int, SortedDictionary<ushort, int>> d, int l, ushort p, int w)
            {
                if (!d.TryGetValue(l, out var m)) d[l] = m = new SortedDictionary<ushort, int>();
                m[p] = w;
            }
            foreach (ushort p in landProvinces)
            {
                if (!side[p] || Hoi4Regions.IsImpassable(p)) continue;
                int l = Label(p);
                if (l < 0 || !pool.ContainsKey(l)) continue;
                bool front = false;
                int worst = -1;
                ushort by = 0;
                foreach (ushort n in Neighbours(p))
                {
                    ushort c = hourCtrl[n];
                    if (c == 0 || c == country || side[n] || Hoi4Regions.IsImpassable(n) || Hoi4Regions.IsWater(n)) continue;
                    if (diplomacy.IsAtWar(country, c)) { front = true; break; }
                    int w = threats.Of(c);
                    if (w > worst || (w == worst && c < by)) { worst = w; by = c; }
                }
                if (front)
                {
                    // the armies' (their lines hold it)
                    frontOn[l] = (frontOn.TryGetValue(l, out int fc) ? fc : 0) + 1;
                    atFront.Add(p);
                    continue;
                }
                if (worst >= 0)
                {
                    Add(borderPlaces, l, p, 1 + worst);
                    borderCap[p] = worst > 0 ? Math.Min(BorderMax, Feeds(p)) : 1;
                    if (!threatsOn.TryGetValue(l, out var tl)) threatsOn[l] = tl = new SortedDictionary<ushort, int>();
                    tl[by] = (tl.TryGetValue(by, out int k) ? k : 0) + 1;
                }
                if (hourCtrl[p] != country) continue; // ports and garrisons only on our own land
                int vp = war != null ? war.VictoryPoints(p) : 0;
                if (ports.Contains(p)) Add(portPlaces, l, p, PortWeight + vp);
                int g = vp + (p == capital ? CapitalWeight : 0) + (ports.Contains(p) ? PortWeight : 0);
                if (g > 0) Add(garrisons, l, p, g);
            }

            if (!reserveLines.TryGetValue(country, out var lineSets)) reserveLines[country] = lineSets = new SortedDictionary<int, ReserveLineSet>();
            foreach (int l in new List<int>(lineSets.Keys)) if (!pool.ContainsKey(l) || !frontOn.ContainsKey(l)) lineSets.Remove(l);
            var summary = new List<string>();
            foreach (var kv in pool)
            {
                int l = kv.Key;
                var list = kv.Value;
                var slots = new SortedDictionary<ushort, int>();
                int left = list.Count;
                int onGaps = gapPlaces.TryGetValue(l, out var gq) ? Spread(gq, left, slots, p => 1) : 0;
                left -= onGaps;
                int onPorts = portPlaces.TryGetValue(l, out var pp) ? Spread(pp, left, slots, p => 1) : 0;
                left -= onPorts;
                int onBorders = borderPlaces.TryGetValue(l, out var bp) ? Spread(bp, left, slots, p => borderCap[p]) : 0;
                left -= onBorders;
                int onLines = 0;
                var lineParts = new List<string>();
                if (frontOn.TryGetValue(l, out int frontCount) && left > 0)
                {
                    var set = ReserveLinesOf(country, l, lineSets, frontCount, left, atFront);
                    foreach (var line in set.Lines)
                    {
                        if (left <= 0) break;
                        // the line's provinces still ours and behind the front, as many as it wants in each
                        var weights = new SortedDictionary<ushort, int>();
                        foreach (ushort p in line.Front)
                            if (hourCtrl[p] == country && !atFront.Contains(p)) weights[p] = line.Want.TryGetValue(p, out int w) ? w : 1;
                        int n = Spread(weights, Math.Min(left, line.Divisions), slots, p => weights[p]);
                        onLines += n;
                        left -= n;
                        lineParts.Add($"{n}/{line.Divisions} on {line.Front.Count}");
                    }
                }
                int garrisoned = garrisons.TryGetValue(l, out var gp) ? Spread(gp, left, slots, p => Feeds(p)) : 0;
                left -= garrisoned;
                Assign(list, slots, at, ps.Target);
                var facing = new List<string>();
                if (threatsOn.TryGetValue(l, out var tl))
                    foreach (var t in tl) facing.Add($"{Tag(t.Key)} {threats.Weight[t.Key]} ({threats.Why[t.Key]}, {t.Value} provinces)");
                summary.Add($"{list.Count} reserve divisions: {onGaps} to gaps in the line, {onPorts} to ports, {onBorders} to borders [{string.Join(", ", facing)}], {onLines} on reserve lines [{string.Join(", ", lineParts)}], {garrisoned} garrisons, {left} stay");
            }
            Core.Recording.SessionRecorder.Note("ai_country", "posts", country, 0, 0, 0, string.Join(" | ", summary));
        }

        /// <summary>The landmass's reserve lines for LEFT divisions: last time's while still good (see the class
        /// summary), else solved again (AIDefence.SolveReserveLines) and noted.</summary>
        ReserveLineSet ReserveLinesOf(ushort country, int label, SortedDictionary<int, ReserveLineSet> sets, int front, int left, HashSet<ushort> atFront)
        {
            string why = null;
            if (!sets.TryGetValue(label, out var set)) why = "first";
            else if (Today - set.Day >= ReserveLineDays) why = $"{Today - set.Day} days old";
            else if (Math.Abs(front - set.Front) * 3 > set.Front) why = $"front {set.Front} -> {front}";
            else if (Math.Abs(left - set.Reserve) * 3 > set.Reserve) why = $"reserve {set.Reserve} -> {left}";
            else
                foreach (var line in set.Lines)
                {
                    foreach (ushort p in line.Front)
                        if (hourCtrl[p] != country || atFront.Contains(p)) { why = $"the enemy reached a line at {p}"; break; }
                    if (why != null) break;
                }
            if (why == null) return set;
            set = sets[label] = new ReserveLineSet { Day = Today, Front = front, Reserve = left, Lines = SolveReserveLines(country, label, left) };
            var parts = new List<string>();
            foreach (var line in set.Lines)
                parts.Add($"front {line.Front.Count} keeps {line.Keep.Count} ({line.Vp.ToFloat():0.00} VP) need {line.Need.ToFloat():0} takes {line.Divisions}");
            Core.Recording.SessionRecorder.Note("ai_country", "reserve_lines", country, 0, set.Lines.Count > 0 && set.Lines[0].Front.Count > 0 ? set.Lines[0].Front[0] : (ushort)0, 0,
                $"{why}: landmass {label}, front {front} provinces, {left} reserve divisions: {(parts.Count == 0 ? "no line" : string.Join(" | ", parts))}");
            return set;
        }

        void IssueReserveOrders(ushort country, PeaceState ps, Hoi4Armies armies)
        {
            if (ps.Target.Count == 0) return;
            var units = gameState.Units;
            var queue = units.MovementQueue;
            int[] lab = Landmasses(country);
            int Label(ushort p) => p < lab.Length ? lab[p] : -1;
            int cap = Math.Max(4, ps.Target.Count / 10);
            var moved = new List<string>();
            var gone = new List<ushort>();
            foreach (var kv in ps.Target)
            {
                if (moved.Count >= cap) break;
                ushort u = kv.Key, p = kv.Value;
                if (!units.HasUnit(u) || units.GetUnit(u).countryID != country || armies.ArmyOf(u) != null) { gone.Add(u); continue; }
                var unit = units.GetUnit(u);
                if (unit.provinceID == p) continue;
                if (queue.IsUnitMoving(u)) continue;                     // on its way (or busy with another order)
                if (!ReserveFree(u, armies)) continue;
                if (Label(unit.provinceID) != Label(p)) { gone.Add(u); continue; } // shipped elsewhere since: never sent back by sea from here
                if (!OrderMove(u, unit, p, log: false)) { gone.Add(u); continue; }
                moved.Add($"{u} {unit.provinceID}->{p}");
            }
            foreach (ushort u in gone) ps.Target.Remove(u);
            if (moved.Count > 0)
                Core.Recording.SessionRecorder.Note("ai_country", "post_move", country, 0, 0, 0, $"{moved.Count} reserve divisions to their posts: {string.Join(", ", moved)}");
        }
    }
}
