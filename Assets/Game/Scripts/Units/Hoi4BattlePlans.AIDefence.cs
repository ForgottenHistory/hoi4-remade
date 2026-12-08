using System;
using System.Collections.Generic;
using Hoi4.Map;
using FP = Core.Data.FixedPoint64;

namespace Hoi4.Units
{
    /// <summary>
    /// GAME: the war AI's reserve lines (Docs/war-ai.md "Reserve lines"; prototype Tools/prototypes/defence/lines.py,
    /// after hoi4-custom-ai's defence.py and defend.py). The armies hold the front itself, every province of it, as
    /// HOI4's AI does; the reserve the armies didn't take (PostReserves) waits on lines behind it, one after another
    /// while it lasts, so a breakthrough runs into a line instead of empty land.
    ///
    /// A line: the edge of the land we keep, a minimum cut (Core.Graph.MinCut) over our land on the landmass behind a
    /// band ReserveGap provinces deep (behind the front for the first line, behind the line before for the next).
    /// Holding a province costs, for each side the attacker can come from, Hold x the attack the attacker keeps
    /// there (terrain, river) x its combat width share; giving it up costs its worth (its victory points, its
    /// share of its state's factories, a little for the land) x a price. Swept over prices from cheap to dear and
    /// over depths of the attacker's reach (land beyond a depth kept whatever it costs), every distinct kept piece
    /// (the connected piece worth most) is a candidate; those nothing beats on victory points, factories and
    /// divisions needed remain. The line keeps the most victory points the reserve holds, still above the
    /// surrender limit with Buffer to spare after losing its most valuable front province; if none can be held,
    /// the most victory points with a division for each front province (within DefVpSlack, the cheapest); none of
    /// those: no line. A province's need: the fewest of our divisions whose fight takes no more damage per division
    /// than it deals (both armies' attack, defence and breakthrough per width, the attack cut by terrain and river,
    /// the line dug in), plus a rotation reserve, at most what its battle and a reserve take.
    /// Manning it: as many of the reserve as its need (at least one per front province), per front province by
    /// need, smoothed by the enemy that can attack it next; a city with ten per cent of our victory points, the
    /// capital, or one whose loss leaves no buffer a full stack (the critical ones at most half the line).
    /// Lines aren't fought on, so they are solved rarely (ReservePosts: ReserveLineDays, or the front or the
    /// reserve changed much). Notes: ai_country (reserve_lines).
    /// </summary>
    public sealed partial class Hoi4BattlePlans
    {
        static readonly Unity.Profiling.ProfilerMarker DefenceMarker = new Unity.Profiling.ProfilerMarker("Hoi4.ai_country.defence");

        static int EnemyHops => Hoi4.AI.Hoi4AIDefines.Acting.Defence.EnemyHops;                                   // enemy divisions this many land hops from our land count
        static FP DefHold => Hoi4.AI.Hoi4AIDefines.Acting.Defence.Hold;                 // the cut's price of holding a plains province from one side
        static FP DefEdgeShare => Hoi4.AI.Hoi4AIDefines.Acting.Defence.EdgeShare;   // each direction a province is attacked from: this share of it
        static FP DefReserve => Hoi4.AI.Hoi4AIDefines.Acting.Defence.Reserve;      // a province uses up to this many times what its battle takes
        static FP DefRotation => Hoi4.AI.Hoi4AIDefines.Acting.Defence.Rotation;    // divisions behind per division fighting, swapped in as they tire
        static FP DefDugIn => Hoi4.AI.Hoi4AIDefines.Acting.Defence.DugIn;      // a held line is dug in (DIG_IN_FACTOR x UNIT_DIGIN_CAP)
        static FP DefBuffer => Hoi4.AI.Hoi4AIDefines.Acting.Defence.Buffer;    // victory points kept beyond the surrender limit
        static FP DefMinAttack => Hoi4.AI.Hoi4AIDefines.Acting.Defence.MinAttack;
        static FP DefFactoryWorth => Hoi4.AI.Hoi4AIDefines.Acting.Defence.FactoryWorth;               // all factories: this share of all victory points
        static FP DefLandWorth => Hoi4.AI.Hoi4AIDefines.Acting.Defence.LandWorth;   // all land: this share of all victory points
        static FP DefCriticalShare => Hoi4.AI.Hoi4AIDefines.Acting.Defence.CriticalShare;
        static FP DefVpSlack => Hoi4.AI.Hoi4AIDefines.Acting.Defence.VpSlack;   // no line holds: within this of the most victory points kept, the cheapest
        static FP DefThreatFloor => Hoi4.AI.Hoi4AIDefines.Acting.Defence.ThreatFloor;                // a province counts at least this share of an even spread of the enemy
        static int DefMaxStack => Hoi4.AI.Hoi4AIDefines.Acting.Defence.MaxStack;
        static int DefPrices => Hoi4.AI.Hoi4AIDefines.Acting.Defence.Prices;                                   // prices from 1 to DefPriceMax, geometric
        static int DefPriceMax => Hoi4.AI.Hoi4AIDefines.Acting.Defence.PriceMax;
        static int DefDepths => Hoi4.AI.Hoi4AIDefines.Acting.Defence.Depths;
        const long CutScale = 100000;                               // FP capacities to integers
        static int CutHops => Hoi4.AI.Hoi4AIDefines.Acting.Defence.CutHops;                                     // the cut looks at our land this close to the enemy; further back is kept
        static int ReserveLineCount => Hoi4.AI.Hoi4AIDefines.Acting.Defence.ReserveLines;                       // reserve lines one behind the other, at most
        static int ReserveGap => Hoi4.AI.Hoi4AIDefines.Acting.Defence.ReserveGap;                               // provinces between the front (or the line before) and a line

        sealed class DefenceLine
        {
            public int Label, Day, Divisions, Enemy;
            public HashSet<ushort> Keep;
            public List<ushort> Front;                              // along the line (Order)
            public Dictionary<ushort, List<ushort>> Approaches;     // front province -> where the attacker comes from
            public Dictionary<ushort, int> Want = new Dictionary<ushort, int>();
            public HashSet<ushort> Critical = new HashSet<ushort>();
            public FP Vp, Factories, Need, FrontVp, Ratio;
        }

        struct ForceStats
        {
            public FP Soft, Def, Brk, Width; // per width of a division (strength share included); mean width
            public int Count;
            public FP Power;
        }

        /// <summary>
        /// The reserve lines of a landmass (walk label) for DIVISIONS reserve divisions: one after another, each
        /// behind a band ReserveGap provinces deep (behind the front, then behind the line before), while the reserve
        /// left can man one (see the class summary). Empty: no front there, or too few to man a line.
        /// </summary>
        List<DefenceLine> SolveReserveLines(ushort country, int label, int divisions)
        {
            using var cost = Cost(DefenceMarker, "ai_reserve_lines");
            var lines = new List<DefenceLine>();
            int[] labels = Landmasses(country);
            var enemies = new HashSet<ushort>(gameState.Diplomacy.GetEnemies(country));
            if (enemies.Count == 0) return lines;
            var land = new HashSet<ushort>();
            foreach (ushort p in landProvinces)
                if (p < labels.Length && labels[p] == label && hourCtrl[p] == country && !Hoi4Regions.IsImpassable(p)) land.Add(p);
            // the front: our land next to the enemy's
            var seeds = new List<ushort>();
            foreach (ushort p in land)
                foreach (ushort q in Neighbours(p))
                    if (enemies.Contains(hourCtrl[q]) && !Hoi4Regions.IsImpassable(q)) { seeds.Add(p); break; }
            if (seeds.Count == 0) return lines;
            seeds.Sort();
            var nearest = NearestLand(new Dictionary<int, HashSet<ushort>> { [label] = land });
            Forces(country, label, land, nearest, enemies, out var us, out var them, null, out _);
            var keep = land;
            int left = divisions;
            for (int k = 0; k < ReserveLineCount && left > 0; k++)
            {
                // the band: within ReserveGap hops of the seeds, through the kept land
                var band = new HashSet<ushort>(seeds);
                var ring = new List<ushort>(seeds);
                for (int h = 1; h < ReserveGap && ring.Count > 0; h++)
                {
                    var next = new List<ushort>();
                    foreach (ushort p in ring)
                        foreach (ushort n in Neighbours(p))
                            if (keep.Contains(n) && band.Add(n)) next.Add(n);
                    next.Sort();
                    ring = next;
                }
                var inner = new HashSet<ushort>();
                foreach (ushort p in keep) if (!band.Contains(p)) inner.Add(p);
                if (inner.Count == 0) break;
                // our land outside it counts as lost: the line faces the band and what lies beyond
                var line = ChooseLine(country, label, inner, enemies, us, them, p => land.Contains(p) && !inner.Contains(p), left);
                if (line == null) break;
                lines.Add(line);
                left -= line.Divisions;
                keep = new HashSet<ushort>(line.Keep);
                keep.IntersectWith(inner);
                seeds = new List<ushort>(line.Front);
            }
            return lines;
        }

        /// <summary>For every province within EnemyHops land hops of the landmasses: the nearest one (fewest hops; on a
        /// tie the lower label) and the hops. One search from all of them at once, provinces in id order.</summary>
        Dictionary<ushort, (int label, int hops)> NearestLand(Dictionary<int, HashSet<ushort>> lands)
        {
            var near = new Dictionary<ushort, (int label, int hops)>();
            var ring = new List<ushort>();
            var labelsSorted = new List<int>(lands.Keys);
            labelsSorted.Sort();
            foreach (int l in labelsSorted)
                foreach (ushort p in lands[l]) if (!near.ContainsKey(p)) { near[p] = (l, 0); ring.Add(p); }
            for (int h = 1; h <= EnemyHops && ring.Count > 0; h++)
            {
                ring.Sort((a, b) => near[a].label != near[b].label ? near[a].label.CompareTo(near[b].label) : a.CompareTo(b));
                var next = new List<ushort>();
                foreach (ushort p in ring)
                    foreach (ushort n in Neighbours(p))
                        if (!near.ContainsKey(n) && !Hoi4Regions.IsImpassable(n)) { near[n] = (near[p].label, h); next.Add(n); }
                ring = next;
            }
            return near;
        }

        /// <summary>Both sides' stats per width: our divisions on LAND, the enemies' within EnemyHops land hops of it
        /// and nearer to it than to our other landmasses (NEAREST). Counting every enemy in reach against each piece
        /// made a small piece beside a big front look outmatched: Italian Somaliland's 7 divisions were weighed
        /// against the whole Ethiopian army facing Eritrea, and dug in at Mogadishu with nobody coming.</summary>
        /// Allies (fighting one of the same enemies) standing on land no enemy holds there count as ours; SPARE (our
        /// divisions that can come by sea) are added in USALL only.
        void Forces(ushort country, int label, HashSet<ushort> land, Dictionary<ushort, (int label, int hops)> nearest,
                    HashSet<ushort> enemies, out ForceStats us, out ForceStats them, List<Hoi4Division> spare, out ForceStats usAll)
        {
            var diplomacy = gameState.Diplomacy;
            var ally = new Dictionary<ushort, bool>();
            bool Ally(ushort c)
            {
                if (ally.TryGetValue(c, out bool a)) return a;
                a = false;
                if (!enemies.Contains(c) && !diplomacy.IsAtWar(country, c))
                    foreach (ushort e in enemies) if (diplomacy.IsAtWar(c, e)) { a = true; break; }
                ally[c] = a;
                return a;
            }
            var divisions = Hoi4Divisions.Instance;
            var units = gameState.Units;
            var mine = new List<Hoi4Division>();
            var foes = new List<Hoi4Division>();
            var provinces = new List<ushort>();
            foreach (var kv in nearest) if (kv.Value.label == label) provinces.Add(kv.Key);
            provinces.Sort();
            foreach (ushort p in provinces)
                foreach (ushort u in units.GetUnitsInProvince(p))
                {
                    var d = divisions?.Get(u);
                    if (d == null) continue;
                    ushort c = units.GetUnit(u).countryID;
                    if (c == country && land.Contains(p)) mine.Add(d);
                    else if (enemies.Contains(c) && !land.Contains(p)) foes.Add(d);
                    else if (c != country && c != 0 && !enemies.Contains(hourCtrl[p]) && Ally(c)) mine.Add(d);
                }
            us = Stats(mine);
            them = Stats(foes);
            if (spare != null && spare.Count > 0) { var all = new List<Hoi4Division>(mine); all.AddRange(spare); usAll = Stats(all); }
            else usAll = us;
        }

        static ForceStats Stats(List<Hoi4Division> list)
        {
            var s = new ForceStats { Count = list.Count };
            FP soft = FP.Zero, def = FP.Zero, brk = FP.Zero, width = FP.Zero;
            foreach (var d in list)
            {
                FP frac = d.MaxStrength > FP.Zero ? FP.Clamp(d.Strength / d.MaxStrength, FP.Zero, FP.One) : FP.One;
                soft += d.SoftAttack * frac; def += d.Defense * frac; brk += d.Breakthrough * frac;
                width += d.CombatWidth;
                s.Power += frac * (d.SoftAttack + d.Defense);
            }
            if (width > FP.Zero) { s.Soft = soft / width; s.Def = def / width; s.Brk = brk / width; }
            s.Width = list.Count > 0 ? FP.Max(FP.One, width / list.Count) : FP.FromInt(18);
            return s;
        }

        /// <summary>How much of its attack an attacker keeps going from SRC into DST: terrain and river.</summary>
        FP AttackKept(ushort src, ushort dst)
        {
            FP f = (FP.One + Hoi4CombatTerrain.AttackModifier(gameState, dst)) * (FP.One + Hoi4CombatTerrain.RiverModifier(gameState, src, dst));
            return FP.Max(DefMinAttack, f);
        }

        FP BattleWidth(ushort p, int directions) =>
            Hoi4CombatTerrain.Width(gameState, p) + Hoi4CombatTerrain.SupportWidth(gameState, p) * Math.Max(0, directions - 1);

        static FP Hits(FP attack, FP defence) =>
            FP.FromFraction(1, 10) * FP.Min(attack, defence) + FP.FromFraction(4, 10) * FP.Max(FP.Zero, attack - defence);

        /// <summary>Divisions province P needs when attacked from SOURCES by FOES divisions (negative: as many as the battle takes).</summary>
        FP DefNeed(ushort p, List<ushort> sources, FP foes, in ForceStats us, in ForceStats them)
        {
            FP mult = FP.Zero;
            foreach (ushort q in sources) mult = FP.Max(mult, AttackKept(q, p));
            FP width = BattleWidth(p, sources.Count);
            FP fit = DefReserve * width / them.Width;
            FP attackers = foes < FP.Zero ? fit : FP.Min(fit, foes);
            FP cap = DefReserve * width / us.Width;
            FP wa = FP.Min(width, attackers * them.Width);
            if (wa <= FP.Zero) return FP.Zero;
            for (FP n = FP.Half; n < cap; n += FP.Half)
            {
                FP wd = FP.Min(width, n * us.Width);
                FP taken = Hits(them.Soft * wa * mult, us.Def * DefDugIn * wd) / wd;
                FP dealt = Hits(us.Soft * wd, them.Brk * wa) / wa;
                if (taken <= dealt) return FP.Min(cap, n * (FP.One + DefRotation));
            }
            return cap;
        }

        static long Cap(FP x) => FP.Max(FP.Zero, x * FP.FromLong(CutScale)).ToLong();

        string lastCut; // ChooseLine's last cut, for the line note

        /// <summary>The line on LAND for DIVISIONS divisions (null: none they can man). LOST: our land counted as the
        /// enemy's (the band in front of the line). See the class summary.</summary>
        DefenceLine ChooseLine(ushort country, int label, HashSet<ushort> land, HashSet<ushort> enemies, in ForceStats us, in ForceStats them,
                               Func<ushort, bool> lost, int divisions)
        {
            var war = Hoi4.War.Hoi4War.Instance;
            int Vp(ushort p) => war != null ? war.VictoryPoints(p) : 0;
            bool Enemy(ushort p) => lost(p) || enemies.Contains(hourCtrl[p]) && !Hoi4Regions.IsImpassable(p);
            // the cut's land: within CutHops of the enemy; the rest (far) is kept whatever the line
            long partT = CostStart(); // timing only: the cost note's def_* parts (inside ai_defence_line)
            var near = new Dictionary<ushort, int>();
            var ringH = new List<ushort>();
            foreach (ushort p in land)
                foreach (ushort q in Neighbours(p))
                    if (Enemy(q)) { near[p] = 0; ringH.Add(p); break; }
            ringH.Sort();
            for (int h = 1; h <= CutHops && ringH.Count > 0; h++)
            {
                var next = new List<ushort>();
                foreach (ushort p in ringH)
                    foreach (ushort n in Neighbours(p))
                        if (land.Contains(n) && !near.ContainsKey(n)) { near[n] = h; next.Add(n); }
                next.Sort();
                ringH = next;
            }
            var far = new HashSet<ushort>();
            foreach (ushort p in land) if (!near.ContainsKey(p)) far.Add(p);
            var own = new List<ushort>(near.Keys);
            own.Sort();
            var index = new Dictionary<ushort, int>();
            for (int i = 0; i < own.Count; i++) index[own[i]] = i;
            // worth: victory points we own (a share of all we own anywhere), factories (per province of the state
            // we hold here), a little for the land
            long totalVp = 0;
            foreach (ushort p in landProvinces) if (hourOwner[p] == country) totalVp += Vp(p);
            FP totalVpF = FP.FromLong(Math.Max(1, totalVp));
            var stateSize = new Dictionary<int, int>();
            foreach (ushort p in land) { int s = Hoi4Regions.State(p); stateSize[s] = stateSize.TryGetValue(s, out int n) ? n + 1 : 1; }
            long totalFac = 0;
            foreach (int s in stateSize.Keys) totalFac += Hoi4.Construction.Hoi4Buildings.Level(s, "industrial_complex") + Hoi4.Construction.Hoi4Buildings.Level(s, "arms_factory");
            FP Fac(ushort p)
            {
                int s = Hoi4Regions.State(p);
                int f = Hoi4.Construction.Hoi4Buildings.Level(s, "industrial_complex") + Hoi4.Construction.Hoi4Buildings.Level(s, "arms_factory");
                return f == 0 ? FP.Zero : FP.FromInt(f) / stateSize[s];
            }
            FP OwnVp(ushort p) => hourOwner[p] == country ? FP.FromInt(Vp(p)) : FP.Zero;
            var worth = new FP[own.Count];
            for (int i = 0; i < own.Count; i++)
                worth[i] = OwnVp(own[i]) / totalVpF + DefFactoryWorth * Fac(own[i]) / FP.FromLong(Math.Max(1, totalFac)) + DefLandWorth / own.Count;

            // the attacker's reach: cost to each of our provinces, 1 / attack kept per step (Dijkstra)
            var reach = new FP[own.Count];
            for (int i = 0; i < own.Count; i++) reach[i] = FP.MaxValue;
            var queue = new SortedSet<(long c, int i)>();
            for (int i = 0; i < own.Count; i++)
                foreach (ushort q in Neighbours(own[i]))
                    if (Enemy(q))
                    {
                        FP c = FP.One / AttackKept(q, own[i]);
                        if (c < reach[i]) { if (reach[i] != FP.MaxValue) queue.Remove((reach[i].RawValue, i)); reach[i] = c; queue.Add((c.RawValue, i)); }
                    }
            while (queue.Count > 0)
            {
                var top = queue.Min; queue.Remove(top);
                int i = top.i;
                foreach (ushort n in Neighbours(own[i]))
                {
                    if (!index.TryGetValue(n, out int j)) continue;
                    FP c = reach[i] + FP.One / AttackKept(own[i], n);
                    if (c >= reach[j]) continue;
                    if (reach[j] != FP.MaxValue) queue.Remove((reach[j].RawValue, j));
                    reach[j] = c; queue.Add((c.RawValue, j));
                }
            }

            Spent("def_prep", partT); partT = CostStart();
            // the cut's graph: nodes our provinces, S, T (its edges listed once; each depth's solver builds its own)
            int S = own.Count, T = own.Count + 1;
            var edges = new List<(int from, int to, long cap)>();
            var toT = new long[own.Count];
            var fromFar = new long[own.Count]; // given up next to kept far land: that side is held too
            var touchFar = new List<int>();
            for (int i = 0; i < own.Count; i++)
            {
                ushort p = own[i];
                FP bw = Hoi4CombatTerrain.Width(gameState, p) / 70;
                foreach (ushort q in Neighbours(p))
                {
                    FP c = DefHold * AttackKept(q, p) * bw * DefEdgeShare;
                    if (Enemy(q)) toT[i] += Cap(c);
                    else if (index.TryGetValue(q, out int j)) edges.Add((i, j, Cap(c)));
                    else if (far.Contains(q)) fromFar[i] += Cap(c);
                }
                if (fromFar[i] > 0) { edges.Add((S, i, fromFar[i])); touchFar.Add(i); }
            }
            bool anyT = false;
            for (int i = 0; i < own.Count; i++) if (toT[i] > 0) { edges.Add((i, T, toT[i])); anyT = true; }
            if (!anyT) return null;

            Spent("def_graph", partT);
            // depths: quantiles of the reach (plus none)
            var finite = new List<FP>();
            foreach (FP r in reach) if (r != FP.MaxValue) finite.Add(r);
            finite.Sort();
            var depths = new List<FP> { FP.MaxValue };
            for (int k = 0; k < DefDepths && finite.Count > 0; k++) depths.Add(finite[finite.Count * k / DefDepths]);
            FP ratioStep = FP.One;
            {
                // price step: DefPriceMax^(1/(DefPrices-1)) by bisection (deterministic). The top starts at 2, not
                // DefPriceMax: 2000^15 overflowed FP.Pow, the bisection settled on 121.7, and the prices went
                // 1, 122, 14812... then wrapped (negative from the tenth), so lines were chosen from garbage prices
                FP lo = FP.One, hi = FP.FromInt(2);
                while (FP.Pow(hi, DefPrices - 1) <= FP.FromInt(DefPriceMax)) { lo = hi; hi *= 2; }
                for (int it = 0; it < 40; it++)
                {
                    FP mid = (lo + hi) / 2;
                    if (FP.Pow(mid, DefPrices - 1) > FP.FromInt(DefPriceMax)) hi = mid; else lo = mid;
                }
                ratioStep = lo;
            }

            FP farVp = FP.Zero, farFac = FP.Zero;
            foreach (ushort p in far) { farVp += OwnVp(p); farFac += Fac(p); }
            FP floor = FP.One - Hoi4.War.Hoi4War.SurrenderLimit;
            var seen = new HashSet<string>();
            var lines = new List<DefenceLine>();
            var prices = new FP[DefPrices];
            prices[0] = FP.One;
            for (int k = 1; k < DefPrices; k++) prices[k] = prices[k - 1] * ratioStep;
            // The cuts: each depth's on a worker of its own (they share nothing: own graph and flows; inputs only read),
            // read back below in depth order, so the lines and their order don't depend on the threads.
            long linesT = CostStart();
            var cutsAt = new bool[depths.Count][][];
            var keepsAt = new HashSet<ushort>[depths.Count][];
            var idsAt = new List<ushort>[depths.Count][];
            var keysAt = new string[depths.Count][];
            int solves = 0;
            long searches = 0, paths = 0;
            long solveT = CostStart();
            System.Threading.Tasks.Parallel.For(0, depths.Count, d =>
            {
                var sidesD = cutsAt[d] = SweepPrices(own.Count, S, T, edges, depths[d], reach, worth, prices, out int n, out long ph, out long au);
                // each new cut's kept land (MainPiece reads only the province graph), sorted, and its key for SEEN
                keepsAt[d] = new HashSet<ushort>[DefPrices]; idsAt[d] = new List<ushort>[DefPrices]; keysAt[d] = new string[DefPrices];
                for (int k = 0; k < DefPrices; k++)
                {
                    var sd = sidesD[k];
                    if (k > 0 && sd == sidesD[k - 1]) continue;
                    var kp = keepsAt[d][k] = MainPiece(own, index, i => sd[i], worth, touchFar, far.Count > 0);
                    if (kp.Count == 0) continue;
                    var idl = idsAt[d][k] = new List<ushort>(kp);
                    idl.Sort();
                    keysAt[d][k] = string.Join(",", idl);
                }
                System.Threading.Interlocked.Add(ref solves, n);
                System.Threading.Interlocked.Add(ref searches, ph);
                System.Threading.Interlocked.Add(ref paths, au);
            });
            Spent("def_solve", solveT);
            for (int d = 0; d < depths.Count; d++)
            {
                var sides = cutsAt[d];
                for (int k = 0; k < DefPrices; k++)
                {
                    var side = sides[k];
                    if (k > 0 && side == sides[k - 1]) continue; // filled from the range's end: the same kept land, already seen
                    // the kept land: the connected piece of the source side worth most (the others are pockets)
                    var keep = keepsAt[d][k];
                    if (keep.Count == 0) continue;
                    var ids = idsAt[d][k];
                    if (!seen.Add(keysAt[d][k])) continue;
                    if (far.Count > 0 && touchFar.Exists(i => keep.Contains(own[i]))) keep.UnionWith(far);
                    var line = new DefenceLine { Label = label, Keep = keep, Approaches = new Dictionary<ushort, List<ushort>>() };
                    foreach (ushort p in ids)
                    {
                        List<ushort> src = null;
                        foreach (ushort q in Neighbours(p))
                            if (!keep.Contains(q) && (Enemy(q) || index.ContainsKey(q))) (src ??= new List<ushort>()).Add(q);
                        if (src != null) line.Approaches[p] = src;
                    }
                    if (line.Approaches.Count == 0) continue;
                    FP vp = FP.Zero, fk = FP.Zero, frontVp = FP.Zero;
                    foreach (ushort p in ids) { vp += OwnVp(p); fk += Fac(p); }
                    if (keep.Count > ids.Count) { vp += farVp; fk += farFac; }
                    foreach (ushort p in line.Approaches.Keys) frontVp = FP.Max(frontVp, OwnVp(p));
                    line.Vp = vp / totalVpF;
                    line.Factories = totalFac > 0 ? fk / FP.FromLong(totalFac) : FP.Zero;
                    line.FrontVp = frontVp / totalVpF;
                    FP per = FP.FromInt(them.Count) / line.Approaches.Count;
                    FP need = FP.Zero;
                    foreach (var kv in line.Approaches) need += DefNeed(kv.Key, kv.Value, per, us, them);
                    line.Need = FP.Max(need, FP.FromInt(line.Approaches.Count));
                    lines.Add(line);
                }
            }
            Spent("def_lines", linesT); // the solves inside it too
            lastCut = $"cut {own.Count} provinces, {edges.Count} edges: {solves} solves, {searches} searches, {paths} paths";
            if (lines.Count == 0) return null;
            // only lines nothing beats on all three: victory points, factories, divisions needed
            var best = new List<DefenceLine>();
            foreach (var l in lines)
            {
                bool beaten = false;
                foreach (var o in lines)
                    if (o != l && o.Vp >= l.Vp && o.Factories >= l.Factories && o.Need <= l.Need && (o.Vp != l.Vp || o.Factories != l.Factories || o.Need != l.Need)) { beaten = true; break; }
                if (!beaten) best.Add(l);
            }
            // the main line: the most victory points our divisions hold with the buffer kept after its best front city
            // falls; none held: the one needing fewest
            var safe = best.FindAll(l => l.Vp - l.FrontVp >= floor + DefBuffer);
            if (safe.Count == 0) safe = best.FindAll(l => l.Vp - l.FrontVp > floor);
            if (safe.Count == 0) safe = best.FindAll(l => l.Vp > floor);
            if (safe.Count == 0) safe = best;
            DefenceLine main = null;
            foreach (var l in safe)
                if (l.Need <= FP.FromInt(divisions)
                    && (main == null || l.Vp > main.Vp || (l.Vp == main.Vp && (l.Factories > main.Factories || (l.Factories == main.Factories && l.Keep.Count > main.Keep.Count))))) main = l;
            if (main == null)
            {
                // No line can be held: then land given up is victory points handed over without a fight (Ethiopia
                // fell back line after line and surrendered on 02-13 with 10 divisions alive, a month sooner than
                // holding the border). Keep the most victory points among the lines with a division for every front
                // province; within VpSlack of that, the one needing fewest
                var covered = safe.FindAll(l => l.Approaches.Count <= divisions);
                if (covered.Count > 0)
                {
                    FP top = FP.Zero;
                    foreach (var l in covered) top = FP.Max(top, l.Vp);
                    foreach (var l in covered)
                        if (l.Vp >= top - DefVpSlack && (main == null || l.Need < main.Need || (l.Need == main.Need && l.Vp > main.Vp))) main = l;
                }
                if (main == null) return null; // not even a division for each front province of any line
            }
            main.Day = Today;
            // the line's need, at least one a front province, from what there is
            main.Divisions = Math.Min(divisions, Math.Max(main.Approaches.Count, FP.Ceiling(main.Need).ToInt()));
            long allocT = CostStart();
            OrderFront(main);
            Allocate(country, main, us, them, enemies);
            Spent("def_allocate", allocT);
            return main;
        }

        /// <summary>
        /// The cut at each price of one depth (a source side per price; equal ones shared). The kept side only grows
        /// with the price (the source side of a cut whose source capacities rise is nested), so two prices with the
        /// same cut have it at every price between: the ends are solved, then only the middle of ranges whose ends
        /// differ, each from the flow of its lower end (capacities only rose since). Thread-safe: reads its inputs
        /// only. The Soviet Union's 144 cold solves over ~1700 provinces took half a second in one hour.
        /// </summary>
        static bool[][] SweepPrices(int n, int S, int T, List<(int from, int to, long cap)> edges, FP depth, FP[] reach,
                                    FP[] worth, FP[] prices, out int solves, out long searches, out long paths)
        {
            var cut = new Core.Graph.MinCut(n + 2);
            foreach (var e in edges) cut.AddEdge(e.from, e.to, e.cap);
            var sEdge = new int[n];
            for (int i = 0; i < n; i++) sEdge[i] = cut.AddEdge(S, i, 0);
            int count = prices.Length;
            var sides = new bool[count][];
            var flows = new Core.Graph.MinCut.Flow[count];
            var spare = new Stack<Core.Graph.MinCut.Flow>();
            int done = 0;
            void SolveAt(int k, int from)
            {
                for (int i = 0; i < n; i++)
                    cut.SetCapacity(sEdge[i], reach[i] >= depth ? Core.Graph.MinCut.Infinite : Cap(prices[k] * worth[i]));
                if (from >= 0) cut.RestoreFlow(flows[from]);
                cut.Solve(S, T, warm: from >= 0);
                done++;
                var side = sides[k] = new bool[n];
                for (int i = 0; i < n; i++) side[i] = cut.SourceSide(i);
                flows[k] = cut.SaveFlow(spare.Count > 0 ? spare.Pop() : null);
            }
            bool Same(bool[] a, bool[] b)
            {
                for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
                return true;
            }
            void Between(int lo, int hi)
            {
                if (hi - lo <= 1) return;
                if (Same(sides[lo], sides[hi])) { for (int k = lo + 1; k < hi; k++) sides[k] = sides[lo]; return; }
                int mid = (lo + hi) / 2;
                SolveAt(mid, lo);
                Between(lo, mid);
                Between(mid, hi);
                spare.Push(flows[mid]); flows[mid] = null;
            }
            SolveAt(0, -1);
            SolveAt(count - 1, 0);
            Between(0, count - 1);
            solves = done; searches = cut.Phases; paths = cut.Augments;
            return sides;
        }

        /// <summary>The connected piece of the source side worth most (pieces touching the kept far land are one
        /// piece, joined through it, and worth it too).</summary>
        HashSet<ushort> MainPiece(List<ushort> own, Dictionary<ushort, int> index, Func<int, bool> inSide, FP[] worth, List<int> touchFar, bool anyFar)
        {
            HashSet<ushort> best = new HashSet<ushort>();
            FP bestW = FP.NegativeOne;
            var done = new bool[own.Count];
            var isTouch = new bool[own.Count];
            foreach (int j in touchFar) isTouch[j] = true;
            for (int i = 0; i < own.Count; i++)
            {
                if (done[i] || !inSide(i)) continue;
                var piece = new List<int> { i };
                done[i] = true;
                bool viaFar = false;
                for (int k = 0; k < piece.Count; k++)
                {
                    foreach (ushort n in Neighbours(own[piece[k]]))
                        if (index.TryGetValue(n, out int j) && !done[j] && inSide(j)) { done[j] = true; piece.Add(j); }
                    if (!viaFar && isTouch[piece[k]])
                    {
                        viaFar = true;
                        foreach (int j in touchFar) if (!done[j] && inSide(j)) { done[j] = true; piece.Add(j); }
                    }
                }
                FP w = viaFar ? FP.FromInt(1000) : FP.Zero; // the far land: kept, and the heart of the country
                foreach (int j in piece) w += worth[j];
                if (w > bestW)
                {
                    bestW = w;
                    best = new HashSet<ushort>();
                    foreach (int j in piece) best.Add(own[j]);
                }
            }
            return best;
        }

        /// <summary>The front provinces along the line: each connected stretch walked from an end (the province with
        /// the fewest line neighbours, lowest id), stretches by their lowest province.</summary>
        void OrderFront(DefenceLine line)
        {
            var left = new SortedSet<ushort>(line.Approaches.Keys);
            line.Front = new List<ushort>();
            while (left.Count > 0)
            {
                // this stretch
                var stretch = new List<ushort> { left.Min };
                var inStretch = new HashSet<ushort>(stretch);
                for (int k = 0; k < stretch.Count; k++)
                    foreach (ushort n in Neighbours(stretch[k]))
                        if (left.Contains(n) && inStretch.Add(n)) stretch.Add(n);
                ushort start = 0;
                int fewest = int.MaxValue;
                foreach (ushort p in stretch)
                {
                    int c = 0;
                    foreach (ushort n in Neighbours(p)) if (inStretch.Contains(n)) c++;
                    if (c < fewest || (c == fewest && p < start)) { fewest = c; start = p; }
                }
                // walk: the nearest unvisited line neighbour, else (a gap) the stretch's lowest left
                ushort cur = start;
                while (inStretch.Count > 0)
                {
                    line.Front.Add(cur);
                    inStretch.Remove(cur);
                    left.Remove(cur);
                    ushort nxt = 0;
                    foreach (ushort n in Neighbours(cur)) if (inStretch.Contains(n) && (nxt == 0 || n < nxt)) nxt = n;
                    if (nxt == 0) { if (inStretch.Count == 0) break; foreach (ushort p in inStretch) if (nxt == 0 || p < nxt) nxt = p; }
                    cur = nxt;
                }
            }
        }

        /// <summary>Divisions per front province (Want): by need, smoothed by the enemy that can attack it next; critical
        /// cities a full stack, at most half the line; at least one each while there are divisions.</summary>
        void Allocate(ushort country, DefenceLine line, in ForceStats us, in ForceStats them, HashSet<ushort> enemies)
        {
            var units = gameState.Units;
            var war = Hoi4.War.Hoi4War.Instance;
            var foeAt = new Dictionary<ushort, int>();
            int foes = 0;
            var threat = new Dictionary<ushort, FP>();
            var reachOf = new Dictionary<ushort, List<ushort>>(); // enemy-held province -> line provinces it can attack next
            foreach (ushort p in line.Front)
            {
                threat[p] = FP.Zero;
                foreach (ushort q in line.Approaches[p])
                {
                    var around = new List<ushort> { q };
                    around.AddRange(Neighbours(q));
                    foreach (ushort f in around)
                    {
                        if (line.Keep.Contains(f)) continue;
                        if (!reachOf.TryGetValue(f, out var l)) reachOf[f] = l = new List<ushort>();
                        if (!l.Contains(p)) l.Add(p);
                    }
                }
            }
            var keys = new List<ushort>(reachOf.Keys);
            keys.Sort();
            foreach (ushort f in keys)
            {
                int n = 0;
                foreach (ushort u in units.GetUnitsInProvince(f)) if (enemies.Contains(units.GetUnit(u).countryID)) n++;
                if (n == 0) continue;
                foes += n;
                foreach (ushort p in reachOf[f]) threat[p] += FP.FromInt(n) / reachOf[f].Count;
            }
            FP per = FP.FromInt(Math.Max(foes, them.Count)) / Math.Max(1, line.Front.Count);
            var need = new Dictionary<ushort, FP>();
            foreach (ushort p in line.Front) need[p] = DefNeed(p, line.Approaches[p], FP.Max(threat[p], DefThreatFloor * per), us, them);

            long totalVp = 0, held = 0;
            foreach (ushort p in landProvinces)
                if (hourOwner[p] == country)
                {
                    int v = war != null ? war.VictoryPoints(p) : 0;
                    totalVp += v;
                    if (hourCtrl[p] == country) held += v;
                }
            ushort capital = Hoi4.Map.Hoi4Capitals.Of(Tag(country));
            FP floor = FP.One - Hoi4.War.Hoi4War.SurrenderLimit;
            foreach (ushort p in line.Front)
            {
                int v = war != null && hourOwner[p] == country ? war.VictoryPoints(p) : 0;
                if (v == 0 && p != capital) continue;
                FP share = FP.FromInt(v) / FP.FromLong(Math.Max(1, totalVp));
                if (p == capital || share >= DefCriticalShare || FP.FromLong(held - v) / FP.FromLong(Math.Max(1, totalVp)) < floor + DefBuffer) line.Critical.Add(p);
            }
            int divisions = line.Divisions;
            var raw = new Dictionary<ushort, FP>();
            var rest = line.Front.FindAll(p => !line.Critical.Contains(p));
            FP critEach = FP.Zero;
            if (line.Critical.Count > 0)
            {
                FP top = FP.Zero;
                foreach (ushort p in line.Critical) top = FP.Max(top, need[p]);
                critEach = FP.Min(FP.FromInt(DefMaxStack), FP.Min(top, FP.FromInt(divisions) / 2 / line.Critical.Count));
            }
            int nRest = Math.Max(rest.Count, divisions - (critEach * line.Critical.Count).ToInt());
            FP tot = FP.Zero;
            foreach (ushort p in rest) tot += need[p];
            if (tot <= FP.Zero) tot = FP.One;
            foreach (ushort p in rest) raw[p] = FP.FromInt(nRest) * need[p] / tot;
            foreach (ushort p in line.Critical) raw[p] = FP.Max(critEach, need[p]);
            int given = 0;
            foreach (ushort p in line.Front) { line.Want[p] = Math.Max(1, Math.Min(DefMaxStack, raw[p].ToInt())); given += line.Want[p]; }
            var byRemainder = new List<ushort>(line.Front);
            byRemainder.Sort((a, b) =>
            {
                FP ra = raw[a] - FP.Floor(raw[a]), rb = raw[b] - FP.Floor(raw[b]);
                return ra != rb ? (rb > ra ? 1 : -1) : a.CompareTo(b);
            });
            foreach (ushort p in byRemainder)
            {
                if (given >= divisions) break;
                if (line.Want[p] < DefMaxStack) { line.Want[p]++; given++; }
            }
            // the enemy the line mostly faces (notes)
            var faced = new Dictionary<ushort, int>();
            foreach (var kv in line.Approaches)
                foreach (ushort q in kv.Value)
                    if (enemies.Contains(hourCtrl[q])) faced[hourCtrl[q]] = faced.TryGetValue(hourCtrl[q], out int n) ? n + 1 : 1;
            foreach (var kv in faced) if (line.Enemy == 0 || kv.Value > faced[(ushort)line.Enemy] || (kv.Value == faced[(ushort)line.Enemy] && kv.Key < line.Enemy)) line.Enemy = kv.Key;
            line.Need = FP.Zero;
            foreach (ushort p in line.Front) line.Need += need[p];
            line.Need = FP.Max(line.Need, FP.FromInt(line.Front.Count));
        }
    }
}
