using System.Collections.Generic;
using System.Text;
using Core;
using Hoi4.Map;
using Hoi4.Supply;
using Hoi4.Units;

namespace Hoi4.Navy
{
    /// <summary>
    /// GAME: the naval AI (Docs/navy.md, phase 9), each AI country once a week (country id mod 7), after the
    /// prototype Tools/prototypes/navy/naval_ai.py, checked against HOI4's own AI in a recorded game:
    ///
    /// Regrouping, by port, task forces in port and not repairing: heavy ships (capital ships and carriers) in one main
    /// task force with up to 4 screens each, the other screens and the submarines in near-equal groups of at most
    /// SCREEN_TASKFORCE_MAX_SHIP_COUNT 12 (HOI4's AI made twelves of its submarines too). Only when the port's task
    /// forces stray from that: submarines with surface ships, two main task forces, more groups of a kind than its
    /// ships need, or a group over 16.
    ///
    /// At peace: green task forces (under Regular, 30% experience) train, up to half the ships (HOI4 limits peace
    /// missions by fuel, PEACE_TIME_NAVY_FUEL_FACTOR); the rest hold. Engagement low, repair high.
    ///
    /// At war, a score for each sea region (a strategic region a quarter or more water, with a spot), in reach of the
    /// mission's ships (Hoi4SeaRules.DistanceToBase against their range), times DISTANCE_BASE 3500 / (3500 + km by sea
    /// from where its main ships are: the task force with the most heavy ships; HOI4's reading of the define is ours):
    ///   patrol: NEAR_OWNED 500 by its own coast, NEAR_CONTROLLED 140 by coast it holds of others, 40 a level of its
    ///     naval bases on it, 1000 / (1 + regions away) within 2 of a hostile region (one on the front's coast: enemy
    ///     land or land within 3 provinces of it), half its own convoy routes' need through it.
    ///   strike: within 2 of a hostile region: that term, 20 a level of enemy naval base on it and its neighbours,
    ///     its own bases and coast as patrol.
    ///   raid: where the enemies' convoys sail (their routes' need through it), and 200 a level of enemy naval base
    ///     on it. With no enemy convoys at sea the submarines stay in port (sent where none sail, they only met
    ///     the enemy's patrols: Germany lost 16 of them in three months against Britain's empty routes).
    ///   escort: its own routes' need through it where an enemy's ships reach, and ESCORT_NEAR_OWNED 300.
    ///   (Routes count by the convoys they need: one carrying nothing has none at sea.)
    /// The weights not among NAI's NAVAL_MISSION_* defines are ours (the prototype's). Then:
    ///   - the "Battle Fleet" covers the fight area: the best strike region and its neighbours scoring (patrol +
    ///     strike) at least half of it, up to three (kept while it scores at least 80% of the best area). Its main
    ///     task forces are a strike force, its screens patrol (do not engage). The strike force engages always while
    ///     the enemies' ships in reach of the area (naval dominance value) are no stronger than its own surface ships,
    ///     high up to ENEMY_NAVY_STRENGTH_DONT_BOTHER 2.5 times; beyond, the main task forces hold in port (a fleet in
    ///     being: Germany's 1936 strike force on medium went for a lone British task force and met the Home Fleet);
    ///   - the "Raider Fleet": the submarines raid the two best raid regions (medium risk); with none they hold;
    ///   - the "Escort Fleet": a third of the screen task forces (at least one) escort the two best escort
    ///     regions (medium risk), when an enemy's ships can reach its routes;
    ///   - invasion support: a screen task force for each region the country's invasions land in (engage high, as
    ///     41 of the real AI's 46), in the battle fleet, whose regions take in the landings'.
    /// Repair priority high everywhere; damaged task forces go home with the missions' own rules.
    /// Orders go through the commands (Merge/Split/AssignTaskForceCommand, NavalMissionCommand,
    /// SetFleetRegionsCommand), as the player's. Notes: naval_ai / regroup, missions.
    /// Not yet: the AI's own invasions (planning them is the war AI's), a pre-war home patrol (NAVAL_COAST_DEFENSE_TENSION_THRESHOLD),
    /// trade convoys (HOI4's raiders and escorts follow trade too), fuel.
    /// </summary>
    public static class Hoi4NavalAI
    {
        public const string BattleFleet = "Battle Fleet", RaiderFleet = "Raider Fleet", EscortFleet = "Escort Fleet";

        static int GroupMax => Hoi4.AI.Hoi4AIDefines.Acting.Navy.GroupMax;
        static int GroupOversize => Hoi4.AI.Hoi4AIDefines.Acting.Navy.GroupOversize;
        static int ScreensPerHeavy => Hoi4.AI.Hoi4AIDefines.Acting.Navy.ScreensPerHeavy;
        static double NearOwned => Hoi4.AI.Hoi4AIDefines.Acting.Navy.NearOwned;   // NAI.NAVAL_MISSION_*
        static double NearControlled => Hoi4.AI.Hoi4AIDefines.Acting.Navy.NearControlled;
        static double EscortNearOwned => Hoi4.AI.Hoi4AIDefines.Acting.Navy.EscortNearOwned;
        static double DistanceBase => Hoi4.AI.Hoi4AIDefines.Acting.Navy.DistanceBase;
        static double Enemy => Hoi4.AI.Hoi4AIDefines.Acting.Navy.Enemy;      // ours
        static double EnemyPort => Hoi4.AI.Hoi4AIDefines.Acting.Navy.EnemyPort;
        static double OwnBase => Hoi4.AI.Hoi4AIDefines.Acting.Navy.OwnBase;
        static double EnemyBase => Hoi4.AI.Hoi4AIDefines.Acting.Navy.EnemyBase;
        static double RouteFight => Hoi4.AI.Hoi4AIDefines.Acting.Navy.RouteFight;
        static int EnemyHops => Hoi4.AI.Hoi4AIDefines.Acting.Navy.EnemyHops;
        static int FrontSteps => Hoi4.AI.Hoi4AIDefines.Acting.Navy.FrontSteps;
        static int AreaSize => Hoi4.AI.Hoi4AIDefines.Acting.Navy.AreaSize;
        static int MissionRegions => Hoi4.AI.Hoi4AIDefines.Acting.Navy.MissionRegions;
        static double KeepArea => Hoi4.AI.Hoi4AIDefines.Acting.Navy.KeepArea;
        static double Regular => Hoi4.AI.Hoi4AIDefines.Acting.Navy.Regular;

        const int Never = 0, Low = 1, Medium = 2, High = 3, Always = 4, RepairHigh = 3;
        static double DontBother => Hoi4.AI.Hoi4AIDefines.Acting.Navy.DontBother; // NAI.ENEMY_NAVY_STRENGTH_DONT_BOTHER

        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetCache() { seaRegions = null; distances.Clear(); }

        // a country's sea distances from its friendly bases (and from its enemies'), kept while the ports are the same
        static readonly Dictionary<(ushort, bool), (List<ushort> ports, int version, int[] dist)> distances =
            new Dictionary<(ushort, bool), (List<ushort>, int, int[])>();

        static int[] DistancesFrom(GameState gs, ushort c, bool enemy, List<ushort> ports)
        {
            if (distances.TryGetValue((c, enemy), out var had) && had.version == Hoi4Ports.Version && had.ports.Count == ports.Count)
            {
                bool same = true;
                for (int i = 0; same && i < ports.Count; i++) same = had.ports[i] == ports[i];
                if (same) return had.dist;
            }
            var dist = Hoi4Ports.SailingDistancesFromPorts(gs, ports);
            distances[(c, enemy)] = (ports, Hoi4Ports.Version, dist);
            return dist;
        }

        // ---- geography (once) ---------------------------------------------------------------------------

        static List<int> seaRegions;
        static Dictionary<int, ushort> spotOf;
        static Dictionary<int, List<ushort>> coastOf;
        static Dictionary<int, List<int>> neighboursOf;

        static void EnsureGeography(GameState gs, Hoi4Navy navy)
        {
            if (seaRegions != null) return;
            seaRegions = new List<int>();
            spotOf = new Dictionary<int, ushort>();
            coastOf = new Dictionary<int, List<ushort>>();
            neighboursOf = new Dictionary<int, List<int>>();
            gs.Adjacencies.GetCompactGraph(out int[] off, out ushort[] nbr);
            foreach (int r in Hoi4Regions.SeaRegions)
            {
                var provs = Hoi4Regions.ProvincesOfRegion(r);
                int water = 0;
                foreach (ushort p in provs) if (Hoi4Regions.IsWater(p)) water++;
                ushort spot = navy.RegionSpot(r);
                if (spot == 0 || water * 4 < provs.Count) continue; // sea regions hold islands (Malta); land ones lakes
                seaRegions.Add(r);
                spotOf[r] = spot;
                var coast = new SortedSet<ushort>();
                var near = new SortedSet<int>();
                foreach (ushort p in provs)
                {
                    if (!Hoi4Regions.IsWater(p)) continue;
                    for (int i = off[p]; i < off[p + 1]; i++)
                    {
                        ushort q = nbr[i];
                        if (!Hoi4Regions.IsWater(q)) coast.Add(q);
                        else
                        {
                            int rq = Hoi4Regions.Region(q);
                            if (rq >= 0 && rq != r) near.Add(rq);
                        }
                    }
                }
                coastOf[r] = new List<ushort>(coast);
                neighboursOf[r] = new List<int>(near);
            }
            foreach (var kv in neighboursOf) kv.Value.RemoveAll(q => !spotOf.ContainsKey(q));
        }

        // ---- the weekly pass ----------------------------------------------------------------------------

        public static void SimulateDay(int day, ushort player)
        {
            var navy = Hoi4Navy.Instance;
            if (navy?.Units == null) return;
            var gs = Engine.ArchonEngine.Instance.GameState;
            foreach (ushort c in navy.FleetCountries())
                if (c != player && c % 7 == day % 7) using (Hoi4.AI.Hoi4AIDefines.Act(c)) Run(gs, navy, c); // the AI values of this country's turn
        }

        static void Run(GameState gs, Hoi4Navy navy, ushort c)
        {
            EnsureGeography(gs, navy);
            Regroup(gs, navy, c);
            var enemies = gs.Diplomacy != null ? gs.Diplomacy.GetEnemies(c) : null;
            if (enemies == null || enemies.Count == 0) Peace(gs, navy, c);
            else War(gs, navy, c, enemies);
        }

        enum Kind { Main, Screens, Subs, Mixed }

        static bool IsSub(Hoi4Ship s) => s.TypeData != null && s.TypeData.Is("submarine");
        static bool IsHeavy(Hoi4Ship s) => s.TypeData != null && (s.TypeData.Is("capital_ship") || s.TypeData.Is("carrier"));

        static Kind KindOf(Hoi4TaskForce tf)
        {
            bool sub = false, surface = false, heavy = false;
            foreach (var s in tf.Ships)
            {
                if (IsSub(s)) sub = true;
                else { surface = true; if (IsHeavy(s)) heavy = true; }
            }
            if (sub && surface) return Kind.Mixed;
            return sub ? Kind.Subs : heavy ? Kind.Main : Kind.Screens;
        }

        static List<Hoi4TaskForce> TaskForcesOf(Hoi4Navy navy, ushort c)
        {
            var list = new List<Hoi4TaskForce>();
            foreach (var f in navy.FleetsOf(c))
                foreach (ushort u in f.TaskForces)
                {
                    var tf = navy.TaskForce(u);
                    if (tf != null) list.Add(tf);
                }
            list.Sort((a, b) => a.UnitId.CompareTo(b.UnitId));
            return list;
        }

        // ---- regrouping --------------------------------------------------------------------------------

        static int Groups(int n) => (n + GroupMax - 1) / GroupMax;

        static List<List<int>> Balanced(List<Hoi4Ship> ships)
        {
            var out_ = new List<List<int>>();
            int k = Groups(ships.Count), i = 0;
            for (int g = 0; g < k; g++)
            {
                int n = ships.Count / k + (g < ships.Count % k ? 1 : 0);
                var ids = new List<int>(n);
                for (int j = 0; j < n; j++) ids.Add(ships[i++].Id);
                out_.Add(ids);
            }
            return out_;
        }

        static void Regroup(GameState gs, Hoi4Navy navy, ushort c)
        {
            var byPort = new SortedDictionary<ushort, List<Hoi4TaskForce>>();
            foreach (var tf in TaskForcesOf(navy, c))
            {
                if (tf.Repairing || !navy.IsStill(tf.UnitId) || !navy.InPort(tf.UnitId)) continue;
                ushort at = navy.Units.GetUnit(tf.UnitId).provinceID;
                if (!byPort.TryGetValue(at, out var l)) byPort[at] = l = new List<Hoi4TaskForce>();
                l.Add(tf);
            }
            foreach (var kv in byPort)
            {
                var here = kv.Value;
                // does the port stray from the grouping?
                int mains = 0, screenGroups = 0, subGroups = 0, looseScreens = 0, subs = 0;
                bool stray = false;
                foreach (var tf in here)
                {
                    var k = KindOf(tf);
                    if (k == Kind.Mixed) stray = true;
                    else if (k == Kind.Main) mains++;
                    else if (k == Kind.Screens) { screenGroups++; looseScreens += tf.Ships.Count; }
                    else { subGroups++; subs += tf.Ships.Count; }
                    if (k != Kind.Main && tf.Ships.Count > GroupOversize) stray = true;
                }
                stray |= mains > 1 || screenGroups > Groups(looseScreens) || subGroups > Groups(subs);
                if (!stray) continue;

                // the plan: main (heavies and up to 4 screens each, light cruisers first), screens, submarines
                var heavy = new List<Hoi4Ship>();
                var screens = new List<Hoi4Ship>();
                var subShips = new List<Hoi4Ship>();
                foreach (var tf in here)
                    foreach (var s in tf.Ships)
                        (IsSub(s) ? subShips : IsHeavy(s) ? heavy : screens).Add(s);
                heavy.Sort((a, b) => a.Id.CompareTo(b.Id));
                subShips.Sort((a, b) => a.Id.CompareTo(b.Id));
                screens.Sort((a, b) =>
                {
                    int la = a.Type == "light_cruiser" ? 0 : 1, lb = b.Type == "light_cruiser" ? 0 : 1;
                    return la != lb ? la.CompareTo(lb) : a.Id.CompareTo(b.Id);
                });
                var plan = new List<List<int>>();
                if (heavy.Count > 0)
                {
                    int take = System.Math.Min(screens.Count, ScreensPerHeavy * heavy.Count);
                    var main = new List<int>();
                    foreach (var s in heavy) main.Add(s.Id);
                    for (int i = 0; i < take; i++) main.Add(screens[i].Id);
                    screens.RemoveRange(0, take);
                    plan.Add(main);
                }
                plan.AddRange(Balanced(screens));
                plan.AddRange(Balanced(subShips));
                if (plan.Count < 1) continue;

                // all into the largest, then the groups out of it (the first group stays)
                Hoi4TaskForce into = here[0];
                foreach (var tf in here) if (tf.Ships.Count > into.Ships.Count) into = tf;
                var others = new List<ushort>();
                foreach (var tf in here) if (tf != into) others.Add(tf.UnitId);
                if (others.Count > 0 && !gs.TryExecuteCommand(new MergeTaskForcesCommand { CountryId = c, Into = into.UnitId, From = others }, out _))
                    continue;
                for (int g = 1; g < plan.Count; g++)
                    gs.TryExecuteCommand(new SplitTaskForceCommand { CountryId = c, TaskForce = into.UnitId, Ships = plan[g] }, out _);
                Core.Recording.SessionRecorder.Note("naval_ai", "regroup", c, into.UnitId, kv.Key, 0,
                    $"{here.Count} task forces into {plan.Count}: " + string.Join(", ", plan.ConvertAll(p => p.Count.ToString())));
            }
        }

        // ---- missions -----------------------------------------------------------------------------------

        static void Order(GameState gs, Hoi4TaskForce tf, ushort c, string mission, int engagement)
        {
            var navy = Hoi4Navy.Instance;
            if (tf.Repairing || navy.BattleOf(tf.UnitId) != null) return;
            if (tf.Mission != mission || tf.Engagement != engagement || tf.RepairPriority != RepairHigh)
                gs.TryExecuteCommand(new NavalMissionCommand
                {
                    CountryId = c, TaskForces = new List<ushort> { tf.UnitId }, Mission = mission, Engagement = engagement, Repair = RepairHigh,
                }, out _);
            // Hold keeps a task force where it is (HOI4's rule), so the AI brings it home first: one held at sea (after
            // training, a patrol) was never regrouped, new ships then started task forces of their own, and by 1945
            // there were 800 single-ship task forces costing the navy ~50 ms a game day.
            if (mission == Hoi4Navy.Hold && navy.IsStill(tf.UnitId) && !navy.InPort(tf.UnitId))
            {
                ushort home = navy.BaseFor(tf);
                if (home != 0)
                    gs.TryExecuteCommand(new MoveTaskForceCommand { CountryId = c, TaskForce = tf.UnitId, Destination = home }, out _);
            }
        }

        static double MeanExperience(Hoi4TaskForce tf)
        {
            if (tf.Ships.Count == 0) return 1;
            double sum = 0;
            foreach (var s in tf.Ships) sum += s.Experience.ToFloat();
            return sum / tf.Ships.Count;
        }

        static void Peace(GameState gs, Hoi4Navy navy, ushort c)
        {
            var tfs = TaskForcesOf(navy, c);
            int ships = 0;
            foreach (var tf in tfs) ships += tf.Ships.Count;
            int budget = ships / 2, training = 0;
            foreach (var tf in tfs)
            {
                bool green = MeanExperience(tf) < Regular;
                if (green && training + tf.Ships.Count <= budget)
                {
                    training += tf.Ships.Count;
                    Order(gs, tf, c, Hoi4Navy.Training, Low);
                }
                else Order(gs, tf, c, Hoi4Navy.Hold, Low);
            }
        }

        sealed class Scores
        {
            public readonly Dictionary<int, double> Patrol = new Dictionary<int, double>(), Strike = new Dictionary<int, double>(),
                Raid = new Dictionary<int, double>(), Escort = new Dictionary<int, double>();
            public int[] EnemyDistance; // px by sea from the enemies' nearest friendly base, by province (-1: no way)
        }

        static double MaxRange(Hoi4Navy navy, List<Hoi4TaskForce> tfs)
        {
            double best = 0;
            foreach (var tf in tfs) best = System.Math.Max(best, navy.RangePixels(tf).ToFloat());
            return best;
        }

        /// <summary>Where the country's main ships are: the sea province of its task force with the most heavy ships
        /// (then ships, then the lowest id); 0 with none.</summary>
        static ushort Origin(Hoi4Navy navy, List<Hoi4TaskForce> tfs)
        {
            Hoi4TaskForce best = null;
            int bh = -1;
            foreach (var tf in tfs)
            {
                int h = 0;
                foreach (var s in tf.Ships) if (IsHeavy(s)) h++;
                if (best == null || h > bh || (h == bh && tf.Ships.Count > best.Ships.Count)) { best = tf; bh = h; }
            }
            return best != null && navy.Units.HasUnit(best.UnitId) ? Hoi4SeaRules.SeaOf(navy.Units.GetUnit(best.UnitId).provinceID) : (ushort)0;
        }

        /// <summary>The naval bases a country's ships may use (Hoi4SeaRules.FriendlyPort), listed once a pass: the
        /// nearest of them to a region is then a lookup in Hoi4Ports' cached sea distances, not a pass over every port.</summary>
        static List<ushort> FriendlyPorts(Hoi4Navy navy, IEnumerable<ushort> countries)
        {
            var list = new List<ushort>();
            foreach (ushort port in Hoi4Ports.Ports)
                foreach (ushort c in countries)
                    if (navy.Sea.FriendlyPort(c, port)) { list.Add(port); break; }
            return list;
        }

        static long At(int[] dist, ushort province) => province < dist.Length ? dist[province] : -1;

        static Scores Score(GameState gs, Hoi4Navy navy, ushort c, List<ushort> enemies, double rangeScreens, double rangeMain, double rangeSubs)
        {
            // px by sea from the nearest friendly base: one search from all of them (own, the enemies')
            var ownDist = DistancesFrom(gs, c, false, FriendlyPorts(navy, new[] { c }));
            var enemyDist = DistancesFrom(gs, c, true, FriendlyPorts(navy, enemies));
            double enemyReach = 0; // the longest range among the enemies' task forces
            foreach (ushort e in enemies) enemyReach = System.Math.Max(enemyReach, MaxRange(navy, TaskForcesOf(navy, e)));
            ushort origin = Origin(navy, TaskForcesOf(navy, c));
            double kmPerPx = Hoi4SeaRules.KmPerPixel.ToFloat();
            var sc = new Scores { EnemyDistance = enemyDist };
            var foes = new HashSet<ushort>(enemies);
            var provinces = gs.Provinces;

            // the front: enemy-held land and land within FrontSteps of it
            var front = new HashSet<ushort>();
            var edge = new List<ushort>();
            foreach (int st in Hoi4Regions.States)
                foreach (ushort p in Hoi4Regions.ProvincesOf(st))
                    if (foes.Contains(Hoi4Occupation.ControllerOf(gs, p)) && front.Add(p)) edge.Add(p);
            gs.Adjacencies.GetCompactGraph(out int[] off, out ushort[] nbr);
            for (int step = 0; step < FrontSteps && edge.Count > 0; step++)
            {
                var next = new List<ushort>();
                foreach (ushort p in edge)
                    for (int i = off[p]; i < off[p + 1]; i++)
                    {
                        ushort q = nbr[i];
                        if (!Hoi4Regions.IsWater(q) && front.Add(q)) next.Add(q);
                    }
                edge = next;
            }
            // regions away from a hostile one
            var hops = new Dictionary<int, int>();
            var queue = new Queue<int>();
            foreach (int r in seaRegions)
                foreach (ushort p in coastOf[r])
                    if (front.Contains(p)) { hops[r] = 0; queue.Enqueue(r); break; }
            while (queue.Count > 0)
            {
                int r = queue.Dequeue();
                if (hops[r] >= EnemyHops) continue;
                foreach (int q in neighboursOf[r])
                    if (!hops.ContainsKey(q)) { hops[q] = hops[r] + 1; queue.Enqueue(q); }
            }
            // convoy routes: own, the enemies'
            var own = new Dictionary<int, double>();
            var theirs = new Dictionary<int, double>();
            // (by the convoys they need: a route carrying nothing has none at sea to guard or sink)
            foreach (var route in navy.RoutesOf(c))
                if (route.Need > 0)
                    foreach (int r in route.Regions) own[r] = (own.TryGetValue(r, out double v) ? v : 0) + route.Need;
            foreach (ushort e in enemies)
                foreach (var route in navy.RoutesOf(e))
                    if (route.Need > 0)
                        foreach (int r in route.Regions) theirs[r] = (theirs.TryGetValue(r, out double v) ? v : 0) + route.Need;

            foreach (int r in seaRegions)
            {
                ushort spot = spotOf[r];
                long d = At(ownDist, spot);  // reach: from the nearest friendly base
                if (d < 0) continue;
                long far = origin != 0 ? Hoi4Ports.SailingDistanceBetween(gs, origin, spot) : d; // the way there: from its ships
                if (far < 0) continue;
                double factor = DistanceBase / (DistanceBase + far * kmPerPx);
                bool owned = false, controlled = false;
                int ownLv = 0, foeLv = 0;
                foreach (ushort p in coastOf[r])
                {
                    ushort holder = Hoi4Occupation.ControllerOf(gs, p);
                    if (provinces.GetProvinceOwner(p) == c) owned = true;
                    else if (holder == c) controlled = true;
                    int lv = Hoi4Ports.Level(p);
                    if (lv > 0 && holder == c) ownLv += lv;
                    if (lv > 0 && foes.Contains(holder)) foeLv += lv;
                }
                double near = hops.TryGetValue(r, out int h) ? Enemy / (1 + h) : 0;
                double ownRoutes = own.TryGetValue(r, out double ov) ? ov : 0;
                double home = NearOwned * (owned ? 1 : 0) + NearControlled * (controlled ? 1 : 0) + OwnBase * ownLv;
                if (d <= rangeScreens && (owned || controlled || near > 0))
                    sc.Patrol[r] = (home + near + RouteFight * ownRoutes) * factor;
                if (d <= rangeMain && near > 0)
                {
                    int around = foeLv;
                    foreach (int q in neighboursOf[r])
                        foreach (ushort p in coastOf[q])
                        {
                            int lv = Hoi4Ports.Level(p);
                            if (lv > 0 && foes.Contains(Hoi4Occupation.ControllerOf(gs, p))) around += lv;
                        }
                    sc.Strike[r] = (near + EnemyBase * around + home) * factor;
                }
                if (d <= rangeSubs)
                {
                    double routes = theirs.TryGetValue(r, out double tv) ? tv : 0;
                    if (routes > 0) sc.Raid[r] = (routes + EnemyPort * foeLv) * factor; // only where convoys sail
                }
                if (d <= rangeScreens && ownRoutes > 0)
                {
                    long de = At(enemyDist, spot); // an enemy's ships reach it (the longest range of theirs)
                    if (de >= 0 && de <= enemyReach) sc.Escort[r] = ownRoutes + EscortNearOwned * (owned ? 1 : 0);
                }
            }
            return sc;
        }

        static List<int> Best(Dictionary<int, double> scores, int n)
        {
            var list = new List<int>(scores.Keys);
            list.Sort((a, b) => scores[b] != scores[a] ? scores[b].CompareTo(scores[a]) : a.CompareTo(b));
            if (list.Count > n) list.RemoveRange(n, list.Count - n);
            list.Sort();
            return list;
        }

        static List<int> FightArea(Scores sc)
        {
            double Fight(int r) => (sc.Strike.TryGetValue(r, out double s) ? s : 0) + (sc.Patrol.TryGetValue(r, out double p) ? p : 0);
            var lead = sc.Strike.Count > 0 ? sc.Strike : sc.Patrol;
            if (lead.Count == 0) return new List<int>();
            var ranked = new List<int>(lead.Keys);
            ranked.Sort((a, b) => lead[b] != lead[a] ? lead[b].CompareTo(lead[a]) : a.CompareTo(b));
            int best = ranked[0];
            var area = new List<int> { best };
            var near = new List<int>(neighboursOf[best]);
            near.Sort((a, b) => Fight(b) != Fight(a) ? Fight(b).CompareTo(Fight(a)) : a.CompareTo(b));
            foreach (int q in near)
                if (area.Count < AreaSize && Fight(q) > 0 && Fight(q) >= Fight(best) / 2) area.Add(q);
            area.Sort();
            return area;
        }

        static double SumFight(Scores sc, List<int> area)
        {
            double sum = 0;
            foreach (int r in area)
                sum += (sc.Strike.TryGetValue(r, out double s) ? s : 0) + (sc.Patrol.TryGetValue(r, out double p) ? p : 0);
            return sum;
        }

        static Hoi4Fleet FleetNamed(Hoi4Navy navy, ushort c, string name)
        {
            foreach (var f in navy.FleetsOf(c)) if (f.Name == name) return f;
            return null;
        }

        /// <summary>Into the named fleet (made, based at the country's base nearest the regions, when it has none).</summary>
        static void Into(GameState gs, Hoi4Navy navy, ushort c, Hoi4TaskForce tf, string fleetName, List<int> regions)
        {
            var f = FleetNamed(navy, c, fleetName);
            if (f != null && tf.Fleet == f.Id) return;
            if (navy.BattleOf(tf.UnitId) != null) return;
            ushort home = 0;
            if (f == null && regions.Count > 0) navy.Sea.DistanceToBase(c, spotOf[regions[0]], out home);
            gs.TryExecuteCommand(new AssignTaskForceCommand { CountryId = c, TaskForce = tf.UnitId, Fleet = f?.Id ?? 0, Name = fleetName, HomeBase = home }, out _);
        }

        static void Regions(GameState gs, Hoi4Navy navy, ushort c, string fleetName, List<int> regions)
        {
            var f = FleetNamed(navy, c, fleetName);
            if (f == null) return;
            bool same = f.Regions.Count == regions.Count;
            for (int i = 0; same && i < regions.Count; i++) same = f.Regions[i] == regions[i];
            if (!same) gs.TryExecuteCommand(new SetFleetRegionsCommand { CountryId = c, Fleet = f.Id, Regions = regions }, out _);
        }

        static void War(GameState gs, Hoi4Navy navy, ushort c, List<ushort> enemies)
        {
            var tfs = TaskForcesOf(navy, c);
            var mains = new List<Hoi4TaskForce>();
            var screens = new List<Hoi4TaskForce>();
            var subs = new List<Hoi4TaskForce>();
            // a task force repairing or fighting keeps its fleet and mission until it is free
            tfs.RemoveAll(tf => tf.Repairing || navy.BattleOf(tf.UnitId) != null);
            if (tfs.Count == 0) return; // nothing to order
            foreach (var tf in tfs)
                switch (KindOf(tf))
                {
                    case Kind.Main: mains.Add(tf); break;
                    case Kind.Subs: subs.Add(tf); break;
                    default: screens.Add(tf); break; // a mixed one (at sea) counts as screens until it is regrouped in port
                }
            double rScreens = MaxRange(navy, screens), rMain = mains.Count > 0 ? MaxRange(navy, mains) : rScreens, rSubs = MaxRange(navy, subs);
            var sc = Score(gs, navy, c, enemies, rScreens, rMain, rSubs);

            // the fight area, kept while it still scores well
            var area = FightArea(sc);
            var battle = FleetNamed(navy, c, BattleFleet);
            if (battle != null && battle.Regions.Count > 0)
            {
                bool valid = true;
                foreach (int r in battle.Regions) valid &= sc.Strike.ContainsKey(r) || sc.Patrol.ContainsKey(r);
                if (valid && SumFight(sc, battle.Regions) >= KeepArea * SumFight(sc, area)) area = new List<int>(battle.Regions);
            }
            var raid = Best(sc.Raid, MissionRegions);
            var escort = Best(sc.Escort, MissionRegions);

            // the enemy's strength that can reach the area against ours: the strike force takes on what it can beat
            double ours = 0, theirs = 0;
            foreach (var tf in mains) ours += navy.TaskForceDominance(tf).ToFloat();
            foreach (var tf in screens) ours += navy.TaskForceDominance(tf).ToFloat();
            if (area.Count > 0)
                foreach (ushort e in enemies)
                {
                    var their = TaskForcesOf(navy, e);
                    if (their.Count == 0) continue;
                    long de = At(sc.EnemyDistance, spotOf[area[0]]);
                    if (de < 0) continue;
                    foreach (var tf in their)
                        if (de <= navy.RangePixels(tf).ToFloat()) theirs += navy.TaskForceDominance(tf).ToFloat();
                }
            int strikeRule = theirs <= ours ? Always : theirs <= DontBother * ours ? High : Never; // Never: no strike force
            int escorts = escort.Count == 0 || screens.Count == 0 ? 0 : System.Math.Max(1, screens.Count / 3);
            screens.Sort((a, b) => // those escorting already stay escorts (roles don't swap week to week)
            {
                int ea = a.Mission == Hoi4Navy.Escort ? 0 : 1, eb = b.Mission == Hoi4Navy.Escort ? 0 : 1;
                return ea != eb ? ea.CompareTo(eb) : a.UnitId.CompareTo(b.UnitId);
            });
            // invasion support: a screen task force for each region its invasions land in (the support mission works
            // in its fleet's regions, so they join the battle fleet's)
            var landings = new SortedSet<int>();
            foreach (var inv in navy.Invasions)
            {
                int r = inv.Country == c ? Hoi4Regions.Region(inv.Landing) : -1;
                if (r >= 0 && spotOf.ContainsKey(r)) landings.Add(r);
            }
            int support = System.Math.Min(landings.Count, screens.Count - escorts);
            var fleetRegions = new List<int>(area);
            if (support > 0) foreach (int r in landings) if (!fleetRegions.Contains(r)) fleetRegions.Add(r);
            fleetRegions.Sort();
            foreach (var tf in mains)
            {
                if (area.Count == 0 || strikeRule == Never) { Order(gs, tf, c, Hoi4Navy.Hold, Low); continue; } // a fleet in being
                Into(gs, navy, c, tf, BattleFleet, fleetRegions);
                Order(gs, tf, c, Hoi4Navy.StrikeForce, strikeRule);
            }
            for (int i = 0; i < screens.Count; i++)
            {
                var tf = screens[i];
                if (i < escorts)
                {
                    Into(gs, navy, c, tf, EscortFleet, escort);
                    Order(gs, tf, c, Hoi4Navy.Escort, Medium);
                }
                else if (i < escorts + support)
                {
                    Into(gs, navy, c, tf, BattleFleet, fleetRegions);
                    Order(gs, tf, c, Hoi4Navy.InvasionSupport, High);
                }
                else if (area.Count > 0)
                {
                    Into(gs, navy, c, tf, BattleFleet, fleetRegions);
                    Order(gs, tf, c, Hoi4Navy.Patrol, Never);
                }
                else Order(gs, tf, c, Hoi4Navy.Hold, Low);
            }
            foreach (var tf in subs)
            {
                if (raid.Count == 0) { Order(gs, tf, c, Hoi4Navy.Hold, Low); continue; }
                Into(gs, navy, c, tf, RaiderFleet, raid);
                Order(gs, tf, c, Hoi4Navy.Raiding, Medium);
            }
            Regions(gs, navy, c, BattleFleet, fleetRegions);
            Regions(gs, navy, c, RaiderFleet, raid);
            Regions(gs, navy, c, EscortFleet, escort);
            Core.Recording.SessionRecorder.Note("naval_ai", "missions", c, 0, 0, 0,
                $"area {string.Join(",", area)} (strike {mains.Count} engage {Hoi4Navy.EngagementNames[strikeRule]}, theirs {theirs:0} / ours {ours:0}; patrol {System.Math.Max(0, screens.Count - escorts)}), " +
                $"raid {string.Join(",", raid)} ({subs.Count}), escort {string.Join(",", escort)} ({escorts}), invasion support {string.Join(",", landings)} ({support})");
        }

        /// <summary>The scores and choices for a country, for the bridge (a war's view even at peace: its enemies, or TAG's).</summary>
        public static string Explain(ushort c, List<ushort> enemies)
        {
            var navy = Hoi4Navy.Instance;
            if (navy?.Units == null) return "no navy";
            using var acting = Hoi4.AI.Hoi4AIDefines.Act(c); // explained with the country's own values
            var gs = Engine.ArchonEngine.Instance.GameState;
            EnsureGeography(gs, navy);
            var tfs = TaskForcesOf(navy, c);
            var mains = tfs.FindAll(t => KindOf(t) == Kind.Main);
            var subs = tfs.FindAll(t => KindOf(t) == Kind.Subs);
            var screens = tfs.FindAll(t => KindOf(t) == Kind.Screens || KindOf(t) == Kind.Mixed);
            double rScreens = MaxRange(navy, screens), rMain = mains.Count > 0 ? MaxRange(navy, mains) : rScreens;
            var sc = Score(gs, navy, c, enemies, rScreens, rMain, MaxRange(navy, subs));
            var sb = new StringBuilder();
            sb.AppendLine($"{mains.Count} main, {screens.Count} screen, {subs.Count} submarine task forces; ranges px screens {rScreens:0}, main {rMain:0}");
            void Top(string label, Dictionary<int, double> s)
            {
                var l = new List<int>(s.Keys);
                l.Sort((a, b) => s[b] != s[a] ? s[b].CompareTo(s[a]) : a.CompareTo(b));
                if (l.Count > 6) l.RemoveRange(6, l.Count - 6);
                sb.AppendLine($"  {label}: " + string.Join(", ", l.ConvertAll(r => $"{Hoi4Navy.RegionName(r)} ({r}) {s[r]:0}")));
            }
            Top("patrol", sc.Patrol);
            Top("strike", sc.Strike);
            Top("raid", sc.Raid);
            Top("escort", sc.Escort);
            sb.Append("  fight area: " + string.Join(", ", FightArea(sc).ConvertAll(r => Hoi4Navy.RegionName(r))));
            return sb.ToString();
        }
    }
}
