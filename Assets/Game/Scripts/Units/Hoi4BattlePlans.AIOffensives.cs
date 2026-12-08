using System.Collections.Generic;
using Hoi4.Map;
using UnityEngine;
using FP = Core.Data.FixedPoint64;

namespace Hoi4.Units
{
    /// <summary>Where a province lies for an AI country's offensives (Hoi4BattlePlans.OffensiveFront).</summary>
    public enum AIOffensiveFront
    {
        None,    // no offensive here: the posture decides (IsAttackFront)
        Zone,    // on or next to an active offensive's path: attack, uneven fights too
        Flank,   // the front of a theatre with an active offensive, off its path: good odds only
        Waiting, // the front of a theatre whose offensive isn't active (worn out or out of position): hold
    }

    /// <summary>
    /// GAME: the strategic layer's offensives for AI countries (Docs/war-ai.md "Strategic layer"; prototype
    /// Tools/prototypes/ai_armies/offensives.py), after HOI4's AI force concentration (the NAI.AIFC_* defines,
    /// vanilla values: the LSM AI mod's gave up about twice as often in the prototype and reached no more).
    /// Daily per AI country, after the country layer (RunCountry), for each attacking theatre:
    /// - a cheapest-path search from its front provinces through enemy land and land our side took from them
    ///   (allies: countries at war with one of our enemies), up to OffMaxCost x OffKeepReach. A step a -> b costs
    ///   adj(a, b) x terrain(b) x forts(b) x hub(b) x naval base(b) x rail(a, b): adj normal 1, small river 2, large
    ///   river 3, strait 4; terrain AIFC_PATH_COST_TRN_*; forts 1 + 0.3 x bunker level; entering a supply hub or
    ///   a naval base 0.5; a railway between them 0.75;
    /// - targets, enemy-held, within OffMaxCost: supply hub 20, naval base 10 + level, victory points x 1 from 10,
    ///   an enemy capital +5 (summed); a path of 3 provinces or fewer loses a tenth. The score decides (ties: the
    ///   cheaper path), one offensive per target and theatre, at most OffMaxFronts a country, best scores first;
    /// - an offensive belongs to its target, not to a theatre (theatres re-form as the front moves): each day it
    ///   is run by the attacking theatre that reaches it cheapest, oldest offensives first; it keeps its target
    ///   while within OffMaxCost x OffKeepReach (no flip-flop as the front shifts);
    /// - freshness: starts at 45, loses 1 + 0.8 x the theatre's average supply ratio a day, gains 25 for each
    ///   province the path got shorter (best so far). At 0 the target is given up and blocked country-wide for
    ///   OffRetryDays. Taking the target ends it (reached);
    /// - active while the theatre's divisions average 0.2 of their organisation and 0.3 of them stand at the
    ///   front (not marching); off only after 5 days failing.
    /// The tactical layer (Hoi4EnemyAI) attacks along an active offensive's path first (OffensiveFront: the path
    /// and its neighbours, nearest the target first), takes uneven fights only there, takes good odds only on the
    /// rest of that theatre's front, and holds on the front of a theatre whose offensive is inactive. Decisions are
    /// noted (system "ai_offensive"). Nothing here is drawn or fires Changed.
    /// </summary>
    public sealed partial class Hoi4BattlePlans
    {
        static readonly Unity.Profiling.ProfilerMarker OffensivesMarker = new Unity.Profiling.ProfilerMarker("Hoi4.ai_country.offensives");

        // NAI.AIFC_* (vanilla 1.17)
        static FP OffMaxCost => Hoi4.AI.Hoi4AIDefines.Acting.Offensives.MaxCost;
        static FP OffKeepReach => Hoi4.AI.Hoi4AIDefines.Acting.Offensives.KeepReach;         // our rule
        static FP OffAdjStrait => Hoi4.AI.Hoi4AIDefines.Acting.Offensives.AdjStrait;
        static FP OffAdjRiver => Hoi4.AI.Hoi4AIDefines.Acting.Offensives.AdjRiver;
        static FP OffAdjLargeRiver => Hoi4.AI.Hoi4AIDefines.Acting.Offensives.AdjLargeRiver;
        static FP OffPerFortLevel => Hoi4.AI.Hoi4AIDefines.Acting.Offensives.PerFortLevel;
        static FP OffHubFactor => Hoi4.AI.Hoi4AIDefines.Acting.Offensives.HubFactor;
        static FP OffNavalFactor => Hoi4.AI.Hoi4AIDefines.Acting.Offensives.NavalFactor;
        static FP OffRailFactor => Hoi4.AI.Hoi4AIDefines.Acting.Offensives.RailFactor;
        static int OffVpThreshold => Hoi4.AI.Hoi4AIDefines.Acting.Offensives.VpThreshold;
        static FP OffHubScore => Hoi4.AI.Hoi4AIDefines.Acting.Offensives.HubScore;
        static FP OffNavalScore => Hoi4.AI.Hoi4AIDefines.Acting.Offensives.NavalScore;
        static FP OffNavalPerLevel => Hoi4.AI.Hoi4AIDefines.Acting.Offensives.NavalPerLevel;
        static FP OffCapitalScore => Hoi4.AI.Hoi4AIDefines.Acting.Offensives.CapitalScore;
        static FP OffShortPathKeep => Hoi4.AI.Hoi4AIDefines.Acting.Offensives.ShortPathKeep;    // 1 - AIFC_TARGET_SHORT_PATH_PENALTY_FACTOR
        static int OffShortPath => Hoi4.AI.Hoi4AIDefines.Acting.Offensives.ShortPath;
        static int OffMaxFronts => Hoi4.AI.Hoi4AIDefines.Acting.Offensives.MaxFronts;
        static FP OffFreshBase => Hoi4.AI.Hoi4AIDefines.Acting.Offensives.FreshBase;
        static FP OffFreshPerDay => Hoi4.AI.Hoi4AIDefines.Acting.Offensives.FreshPerDay;
        static FP OffFreshSupplyPerDay => Hoi4.AI.Hoi4AIDefines.Acting.Offensives.FreshSupplyPerDay;
        static FP OffFreshOnProgress => Hoi4.AI.Hoi4AIDefines.Acting.Offensives.FreshOnProgress;
        static FP OffActivateOrg => Hoi4.AI.Hoi4AIDefines.Acting.Offensives.ActivateOrg;
        static FP OffActivateInPosition => Hoi4.AI.Hoi4AIDefines.Acting.Offensives.ActivateInPosition;
        static int OffDeactivationDays => Hoi4.AI.Hoi4AIDefines.Acting.Offensives.DeactivationDays;
        static int OffRetryDays => Hoi4.AI.Hoi4AIDefines.Acting.Offensives.RetryDays;                                      // our rule: a stale target waits this long

        sealed class AIOffensive
        {
            public ushort Target;
            public string What;
            public FP Score, Fresh;
            public int Day, BestHops, Fail;
            public bool Active;
            public Theatre Runner;              // today's theatre (null: none)
            public List<ushort> Path;           // today's path, from a front province to the target
        }

        /// <summary>Debug (ShowAIPlans): each AI offensive as an arrow from its path's first province, through the
        /// middle of the path, to its target, in the colour of the army running it; faded (the unassigned look) while
        /// it waits or its theatre holds. Reads the AI's state only.</summary>
        void DrawAIOffensives(Hoi4UnitCounters counters)
        {
            if (counters == null || arrowMaterial == null) return;
            foreach (var kv in aiStates)
                foreach (var o in kv.Value.Offensives)
                {
                    if (o.Path == null || o.Path.Count < 2 || o.Runner == null || o.Runner.Armies.Count == 0) continue;
                    if (!counters.TryGetProvincePoint(o.Path[0], out var root) || !counters.TryGetProvincePoint(o.Target, out var tip)
                        || !counters.TryGetProvincePoint(o.Path[o.Path.Count / 2], out var mid)) continue;
                    root.y = tip.y = mid.y = 0f;
                    // the quadratic's control point that makes the curve pass through the middle province
                    var bend = mid * 2f - (root + tip) * 0.5f;
                    var color = Color.Lerp(Hoi4Armies.ColorOf(o.Runner.Armies[0], 0.95f), Color.white, 0.35f);
                    bool waiting = !o.Active || !o.Runner.Attacking;
                    var shadow = new Vector3(offensiveShadowPx.x * worldPerPxX, 0f, -offensiveShadowPx.y * worldPerPxZ);
                    AddOffensiveArrow(root + shadow, bend + shadow, tip + shadow, color, true, waiting);
                    AddOffensiveArrow(root, bend, tip, color, false, waiting);
                }
        }

        sealed class OffensiveSearch
        {
            public Theatre Theatre;
            public readonly Dictionary<ushort, FP> Cost = new Dictionary<ushort, FP>();
            public readonly Dictionary<ushort, ushort> Parent = new Dictionary<ushort, ushort>();
            public readonly Dictionary<ushort, int> Hops = new Dictionary<ushort, int>();
            public ushort Best;
            public FP BestScore, BestCost;
            public string BestWhat;
            public FP Org, InPosition, Supply;
        }

        // Per province, what entering it costs apart from the border crossed: terrain x forts x hub x naval base.
        // Forts, hubs and ports change seldom: read again weekly, with the route costs (routesDay)
        FP[] offEnter;
        int[] offEnterDay;

        FP OffEnter(ushort p)
        {
            if (offEnter == null) { offEnter = new FP[landNeighbours.Length]; offEnterDay = new int[landNeighbours.Length]; }
            if (p >= offEnter.Length) return FP.One;
            if (offEnterDay[p] == routesDay + 1) return offEnter[p];
            FP c;
            switch (Hoi4CombatTerrain.TerrainKey(gameState, p))
            {
                case "mountain": case "jungle": case "marsh": c = FP.FromInt(3); break;
                case "forest": case "desert": case "hills": c = FP.FromFraction(6, 5); break;
                case "plains": c = FP.FromFraction(4, 5); break;
                default: c = FP.One; break; // urban and the rest
            }
            int fort = FortLevel(p);
            if (fort > 0) c *= FP.One + OffPerFortLevel * fort;
            if (Hoi4.Supply.Hoi4Railways.TryGetHub(p, out _)) c *= OffHubFactor;
            if (Hoi4.Supply.Hoi4Ports.Level(p) > 0) c *= OffNavalFactor;
            offEnter[p] = c;
            offEnterDay[p] = routesDay + 1;
            return c;
        }

        static int FortLevel(ushort p)
        {
            var info = Hoi4StateData.Get(Hoi4Regions.State(p));
            return info != null && info.Provincial.TryGetValue(p, out var b) && b.TryGetValue("bunker", out int f) ? f : 0;
        }

        FP OffStep(ushort a, ushort b)
        {
            FP step;
            int river = Hoi4CombatTerrain.River(gameState, a, b);
            if (Hoi4CombatTerrain.IsStrait(gameState, a, b)) step = OffAdjStrait;
            else if (river == 2) step = OffAdjLargeRiver;
            else if (river == 1) step = OffAdjRiver;
            else step = FP.One;
            step *= OffEnter(b);
            if (Hoi4.Supply.Hoi4Railways.RailLevel(a, b) > 0) step *= OffRailFactor;
            return step;
        }

        FP OffTargetScore(ushort p, HashSet<ushort> enemyCapitals, out string what)
        {
            FP s = FP.Zero;
            var parts = new List<string>(4);
            void Add(string w) => parts.Add(w);
            if (Hoi4.Supply.Hoi4Railways.TryGetHub(p, out _)) { s += OffHubScore; Add("hub"); }
            int port = Hoi4.Supply.Hoi4Ports.Level(p);
            if (port > 0) { s += OffNavalScore + OffNavalPerLevel * port; Add($"port{port}"); }
            var war = Hoi4.War.Hoi4War.Instance;
            int vp = war != null ? war.VictoryPoints(p) : 0;
            if (vp >= OffVpThreshold) { s += FP.FromInt(vp); Add($"vp{vp}"); }
            if (enemyCapitals.Contains(p)) { s += OffCapitalScore; Add("capital"); }
            what = string.Join("/", parts);
            return s;
        }

        /// <summary>Cheapest paths from the theatre's front provinces into the land it may cross (Dijkstra, ties by
        /// province id), up to OffMaxCost x OffKeepReach.</summary>
        void OffSearch(OffensiveSearch s, HashSet<ushort> side)
        {
            FP limit = OffMaxCost * OffKeepReach;
            var queue = new SortedSet<(long cost, ushort p)>();
            foreach (ushort p in s.Theatre.Provinces) { s.Cost[p] = FP.Zero; s.Hops[p] = 1; queue.Add((0, p)); }
            while (queue.Count > 0)
            {
                var top = queue.Min;
                queue.Remove(top);
                ushort p = top.p;
                FP c = s.Cost[p];
                foreach (ushort n in Neighbours(p))
                {
                    ushort holder = hourCtrl[n];
                    if (holder == 0 || !side.Contains(holder) || Hoi4Regions.IsImpassable(n)) continue;
                    FP nc = c + OffStep(p, n);
                    if (nc > limit) continue;
                    if (s.Cost.TryGetValue(n, out FP old))
                    {
                        if (nc >= old) continue;
                        queue.Remove((old.RawValue, n));
                    }
                    s.Cost[n] = nc;
                    s.Parent[n] = p;
                    s.Hops[n] = s.Hops[p] + 1;
                    queue.Add((nc.RawValue, n));
                }
            }
        }

        static bool Usable(Theatre th) => th.Armies.Count > 0 && th.Provinces != null && th.Provinces.Count > 0;

        static List<ushort> OffPath(OffensiveSearch s, ushort target)
        {
            var path = new List<ushort> { target };
            while (s.Parent.TryGetValue(path[path.Count - 1], out ushort up)) path.Add(up);
            path.Reverse();
            return path;
        }

        /// <summary>Daily, after the country layer: the country's offensives (see the class summary).</summary>
        void UpdateOffensives(ushort country, AIState st)
        {
            using var _ = Cost(OffensivesMarker, "ai_offensives");
            var diplomacy = gameState.Diplomacy;
            var armies = Hoi4Armies.Instance;
            int today = Today;
            var enemies = new HashSet<ushort>(diplomacy.GetEnemies(country));
            var allies = new HashSet<ushort>();
            var enemyCapitals = new HashSet<ushort>();
            foreach (ushort e in enemies)
            {
                foreach (ushort a in diplomacy.GetEnemies(e)) if (a != country && !enemies.Contains(a)) allies.Add(a);
                ushort cap = Hoi4.Map.Hoi4Capitals.Of(Tag(e));
                if (cap != 0) enemyCapitals.Add(cap);
            }
            var walk = new HashSet<ushort>(enemies);   // paths cross the land of these countries
            walk.UnionWith(allies);

            // the attacking theatres: paths, best target, readiness
            var searches = new List<OffensiveSearch>();
            var units = gameState.Units;
            var divisions = Hoi4Divisions.Instance;
            var sectionOf = new Dictionary<int, HashSet<ushort>>();   // army -> its section today
            foreach (var kv in st.Section)
            {
                if (!sectionOf.TryGetValue(kv.Value, out var set)) sectionOf[kv.Value] = set = new HashSet<ushort>();
                set.Add(kv.Key);
            }
            OffensiveSearch Search(Theatre th)
            {
                var s = new OffensiveSearch { Theatre = th };
                OffSearch(s, walk);
                var keys = new List<ushort>(s.Cost.Keys);
                keys.Sort();
                foreach (ushort p in keys)
                {
                    if (!enemies.Contains(hourCtrl[p]) || st.OffBlocked.TryGetValue(p, out int until) && until > today) continue;
                    FP c = s.Cost[p];
                    if (c > OffMaxCost) continue;
                    FP score = OffTargetScore(p, enemyCapitals, out string what);
                    if (score <= FP.Zero) continue;
                    if (s.Hops[p] <= OffShortPath) score *= OffShortPathKeep;
                    if (s.Best == 0 || score > s.BestScore || score == s.BestScore && c < s.BestCost)
                    { s.Best = p; s.BestScore = score; s.BestCost = c; s.BestWhat = what; }
                }
                // readiness: the theatre's armies' divisions; in position: standing in their army's section today
                // (attackers count: they stand there until they cross)
                int n = 0, placed = 0;
                FP org = FP.Zero, supply = FP.Zero;
                foreach (int a in th.Armies)
                {
                    var army = armies.Get(a);
                    if (army == null) continue;
                    sectionOf.TryGetValue(a, out var section);
                    foreach (ushort u in army.Units)
                    {
                        var d = divisions?.Get(u);
                        if (d == null) continue;
                        n++;
                        org += d.MaxOrganisation > FP.Zero ? d.Organisation / d.MaxOrganisation : FP.One;
                        supply += Hoi4.Supply.Hoi4Supply.Ratio(u);
                        if (section != null && section.Contains(units.GetUnit(u).provinceID)) placed++;
                    }
                }
                s.Org = n > 0 ? org / n : FP.Zero;
                s.InPosition = n > 0 ? FP.FromInt(placed) / n : FP.Zero;
                s.Supply = n > 0 ? supply / n : FP.One;
                return s;
            }
            foreach (var th in st.Theatres)
                if (th.Attacking && Usable(th)) searches.Add(Search(th));
            List<OffensiveSearch> holding = null;   // searched only for an offensive no attacking theatre reaches

            // running offensives: each to the attacking theatre that reaches its target cheapest, oldest first
            st.Offensives.Sort((a, b) => a.Day != b.Day ? a.Day.CompareTo(b.Day) : a.Target.CompareTo(b.Target));
            var taken = new HashSet<Theatre>();
            var keep = new List<AIOffensive>();
            foreach (var o in st.Offensives)
            {
                ushort holder = hourCtrl[o.Target];
                // taken: ours, or a co-belligerent's (land taken pushing from an ally's goes to the ally, Hoi4Occupation)
                if (holder == country || (holder != 0 && !gameState.Diplomacy.IsAtWar(country, holder)))
                {
                    if (o.Runner != null) foreach (int a in o.Runner.Armies) st.Outcomes.Add((today, a, 1)); // momentum (feedback)
                    Core.Recording.SessionRecorder.Note("ai_offensive", "reached", country, 0, o.Target, 0, $"{o.What} after {today - o.Day} days");
                    continue;
                }
                if (!enemies.Contains(holder))
                {
                    Core.Recording.SessionRecorder.Note("ai_offensive", "ended", country, 0, o.Target, holder,
                        allies.Contains(holder) ? $"{o.What} taken by an ally" : $"{o.What} no longer an enemy's");
                    continue;
                }
                OffensiveSearch run = null;
                foreach (var s in searches)
                    if (!taken.Contains(s.Theatre) && s.Cost.TryGetValue(o.Target, out FP c) && (run == null || c < run.Cost[o.Target]))
                        run = s;
                if (run == null)
                {
                    // a theatre holding today (its posture flickers as the odds move) keeps the offensive, inactive
                    if (holding == null)
                    {
                        holding = new List<OffensiveSearch>();
                        foreach (var th in st.Theatres) if (!th.Attacking && Usable(th)) holding.Add(Search(th));
                    }
                    foreach (var s in holding)
                        if (!taken.Contains(s.Theatre) && s.Cost.TryGetValue(o.Target, out FP c) && (run == null || c < run.Cost[o.Target]))
                            run = s;
                }
                if (run == null)
                {
                    Core.Recording.SessionRecorder.Note("ai_offensive", "out_of_reach", country, 0, o.Target, holder,
                        $"{o.What}: no theatre within cost {(OffMaxCost * OffKeepReach).ToFloat():0.#}, freshness {o.Fresh.ToFloat():0}");
                    continue;
                }
                taken.Add(run.Theatre);
                o.Runner = run.Theatre;
                o.Path = OffPath(run, o.Target);
                int hops = run.Hops[o.Target];
                if (hops < o.BestHops)
                {
                    o.Fresh += OffFreshOnProgress * (o.BestHops - hops);
                    o.BestHops = hops;
                    Core.Recording.SessionRecorder.Note("ai_offensive", "progress", country, 0, o.Target, holder, $"{hops} provinces to go, freshness {o.Fresh.ToFloat():0}");
                }
                // only while its theatre attacks: a holding theatre can't make progress, and draining there gave up
                // 106 of 375 targets in a recording (20261130_125024_CUB) without an attack on them
                if (run.Theatre.Attacking) o.Fresh -= OffFreshPerDay + OffFreshSupplyPerDay * run.Supply;
                bool ok = run.Theatre.Attacking && run.Org >= OffActivateOrg && run.InPosition >= OffActivateInPosition;
                o.Fail = ok ? 0 : o.Fail + 1;
                string ready = $"org {run.Org.ToFloat():0.00}, in position {run.InPosition.ToFloat():0.00}" + (run.Theatre.Attacking ? "" : ", theatre holds");
                if (ok && !o.Active) { o.Active = true; Core.Recording.SessionRecorder.Note("ai_offensive", "activate", country, 0, o.Target, holder, ready); }
                else if (!ok && o.Active && o.Fail >= OffDeactivationDays) { o.Active = false; Core.Recording.SessionRecorder.Note("ai_offensive", "deactivate", country, 0, o.Target, holder, ready); }
                if (o.Fresh <= FP.Zero)
                {
                    st.OffBlocked[o.Target] = today + OffRetryDays;
                    foreach (int a in run.Theatre.Armies) st.Outcomes.Add((today, a, -1)); // momentum (feedback)
                    Core.Recording.SessionRecorder.Note("ai_offensive", "stale", country, 0, o.Target, holder, $"{o.What} given up after {today - o.Day} days, blocked {OffRetryDays} days");
                    continue;
                }
                keep.Add(o);
            }
            st.Offensives = keep;

            // new offensives: the best-scoring free theatres, up to OffMaxFronts
            var running = new HashSet<ushort>();
            foreach (var o in keep) running.Add(o.Target);
            var free = new List<int>();
            for (int i = 0; i < searches.Count; i++)
                if (!taken.Contains(searches[i].Theatre) && searches[i].Best != 0 && !running.Contains(searches[i].Best)) free.Add(i);
            free.Sort((a, b) => searches[a].BestScore != searches[b].BestScore ? searches[b].BestScore.CompareTo(searches[a].BestScore) : a.CompareTo(b));
            foreach (int i in free)
            {
                if (st.Offensives.Count >= OffMaxFronts) break;
                var s = searches[i];
                if (running.Contains(s.Best)) continue;
                running.Add(s.Best);
                bool ok = s.Org >= OffActivateOrg && s.InPosition >= OffActivateInPosition;
                st.Offensives.Add(new AIOffensive
                {
                    Target = s.Best, What = s.BestWhat, Score = s.BestScore, Day = today, Fresh = OffFreshBase,
                    BestHops = s.Hops[s.Best], Active = ok, Fail = 0, Runner = s.Theatre, Path = OffPath(s, s.Best),
                });
                Core.Recording.SessionRecorder.Note("ai_offensive", "pick", country, 0, s.Best, hourCtrl[s.Best],
                    $"{s.BestWhat}, score {s.BestScore.ToFloat():0}, path cost {s.BestCost.ToFloat():0.0}, {s.Hops[s.Best]} provinces, " +
                    $"from a {s.Theatre.Provinces.Count}-province front; {(ok ? "active" : "waiting")} (org {s.Org.ToFloat():0.00}, in position {s.InPosition.ToFloat():0.00})");
            }

            // Debug drawing (ShowAIPlans): redrawn when a target, path or activity changed. Presentation only
            if (ShowAIPlans)
            {
                long key = 17;
                foreach (var o in st.Offensives)
                {
                    key = key * 31 + o.Target;
                    key = key * 31 + (o.Active && o.Runner != null && o.Runner.Attacking ? 1 : 0);
                    if (o.Path != null) foreach (ushort p in o.Path) key = key * 31 + p;
                }
                if (key != st.OffDrawKey) { st.OffDrawKey = key; simMeshDirty = true; }
            }

            // what the tactical layer reads: per province the nearest active path's provinces to go, per army the stance
            st.OffZone.Clear();
            st.OffArmies.Clear();
            foreach (var o in st.Offensives)
            {
                if (o.Runner == null || !o.Runner.Attacking) continue; // a holding theatre: the posture rule (hold)
                foreach (int a in o.Runner.Armies) st.OffArmies[a] = o.Active;
                if (!o.Active || o.Path == null) continue;
                for (int i = 1; i < o.Path.Count; i++)
                {
                    int toGo = o.Path.Count - 1 - i;
                    ushort p = o.Path[i];
                    if (!st.OffZone.TryGetValue(p, out int r) || toGo < r) st.OffZone[p] = toGo;
                    foreach (ushort n in Neighbours(p))
                        if (!st.OffZone.TryGetValue(n, out int rn) || toGo + 1 < rn) st.OffZone[n] = toGo + 1;
                }
            }
        }

        /// <summary>The paths of the country's active offensives whose theatres attack (from a front province to the
        /// target), for exploitation (Hoi4EnemyAI); oldest first.</summary>
        public List<List<ushort>> ActiveOffensivePaths(ushort country)
        {
            var result = new List<List<ushort>>();
            if (!aiStates.TryGetValue(country, out var s)) return result;
            foreach (var o in s.Offensives)
                if (o.Active && o.Runner != null && o.Runner.Attacking && o.Path != null && o.Path.Count >= 2) result.Add(o.Path);
            return result;
        }

        /// <summary>Where the province lies for the country's offensives (AIOffensiveFront); rank: on a Zone, the
        /// provinces still to go to the target along the path (lower first).</summary>
        public AIOffensiveFront OffensiveFront(ushort country, ushort province, out int rank)
        {
            rank = int.MaxValue;
            if (!aiStates.TryGetValue(country, out var s) || s.OffArmies.Count == 0) return AIOffensiveFront.None;
            if (s.OffZone.TryGetValue(province, out rank)) return AIOffensiveFront.Zone;
            rank = int.MaxValue;
            bool flank = false, waiting = false;
            foreach (ushort n in Neighbours(province))
                if (s.Section.TryGetValue(n, out int a) && s.OffArmies.TryGetValue(a, out bool active))
                {
                    if (active) flank = true; else waiting = true;
                }
            return flank ? AIOffensiveFront.Flank : waiting ? AIOffensiveFront.Waiting : AIOffensiveFront.None;
        }
    }
}
