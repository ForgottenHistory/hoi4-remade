using System.Collections.Generic;
using System.IO;
using Hoi4.SaveLoad;
using Core.Data;
using Hoi4.Map;
using Hoi4.Supply;
using Hoi4.Units;
using FP = Core.Data.FixedPoint64;

namespace Hoi4.Navy
{
    /// <summary>
    /// GAME: convoys (Docs/navy.md, phase 6); prototyped in Tools/prototypes/navy/convoy_raid.py (raids) and
    /// naval_battle.py (convoys in battle), whose docstrings have the rules and their sources.
    ///
    /// Pool: each country's convoys (set_convoys at the start, common/hoi4_navy.json5; add_equipment_to_stockpile
    /// of convoys), in use or not. Daily they go first to divisions at sea, then to the sea supply routes.
    ///   - A division's naval transfer needs as many convoys as its weight, rounded up (the wiki: "the weight is
    ///     equivalent with the amount of convoys required"). One that lacks them waits in port (Hoi4Combat's arrival
    ///     gate asks BlocksEmbark); a division that goes to sea holds them until it lands.
    ///   - A sea supply route (Hoi4Railways: a port supplied by sea from Source) needs SUPPLY_CONVOY_FACTOR 0.25
    ///     convoys per supply it carried yesterday (Hoi4Supply.Drawn of the port and the hubs on rail from it), x (1 +
    ///     CONVOY_ROUTE_SIZE_CONVOY_SCALE 0.5 x each sea region past the first it crosses) (ours: how the route size
    ///     counts), rounded up. Routes get convoys in port order; the share of its need a route gets, x the
    ///     country's convoy efficiency, scales the supply the port and its hubs can pass on (Hoi4Supply's throughput).
    ///   - Convoy efficiency drops by CONVOY_EFFICIENCY_LOSS_MODIFIER 1.25 x the share of the pool lost at each loss
    ///     (ours: the share counted against the pool), never below 0.05; it regains 0.04 a day after 7 days without
    ///     a loss.
    /// Raids (hourly, at war): a task force on convoy raiding at sea in a region where enemy convoys pass (routes'
    /// assigned convoys and divisions at sea there) finds them with 4.12% an hour (CONVOY_DETECTION_CHANCE_BASE),
    /// divisions at sea with 8% (UNIT_TRANSFER_DETECTION_CHANCE_BASE), x its raiding efficiency (its fleet's raiders
    /// x 1.5 regions over its regions, at most 1). It catches 15% of a route's convoys + 0.1% a point of its summed
    /// surface detection (at least one), or a division's whole transfer. The convoys become a task force of their own
    /// (no fleet, the design "convoy") and a naval battle starts where the raider is: they run from the first hour,
    /// the raider's ships shoot them as the battle rules say. Escorts: every fleet of the convoys' country or its
    /// war allies with task forces on convoy escort covering the region; efficiency = the lower of 5 regions a task
    /// force and 12 of its own convoys a ship over the fleet's regions; at full efficiency its escorts join at once
    /// (they are moved to the battle), else (1 - efficiency) x 100 hours late (ours: whole task forces, HOI4 sends
    /// a share of the ships). After a raid the raider waits 0.3 x the route's crossing time (ours: a day a region),
    /// 36 to 168 hours. When the convoys leave the battle, the damaged ones sink with 0.5 x the share of HP they lost
    /// (CONVOY_SINKING_SPILLOVER), the rest are whole again; the sunk leave the pool. A division loses the share of
    /// its transfer that was sunk (men, equipment, strength), all of it: the division is gone.
    /// Not yet: trade and lend-lease (no trade yet), naval invasions (phase 7), annexation's convoys, war support and
    /// war score for convoys sunk, planes, convoys built (phase 8).
    /// </summary>
    public sealed partial class Hoi4Navy
    {
        public const string ConvoyDesign = "convoy";
        static readonly FP SupplyConvoyFactor = FP.FromFraction(25, 100);     // SUPPLY_CONVOY_FACTOR
        static readonly FP RouteSizeScale = FP.Half;                          // CONVOY_ROUTE_SIZE_CONVOY_SCALE
        static readonly FP ConvoyDetect = FP.FromFraction(412, 10000);        // CONVOY_DETECTION_CHANCE_BASE 4.12%
        static readonly FP TransferDetect = FP.FromFraction(8, 100);          // UNIT_TRANSFER_DETECTION_CHANCE_BASE 8%
        static readonly FP InterceptBase = FP.FromFraction(15, 100);          // CONVOY_ATTACK_BASE_FACTOR
        static readonly FP InterceptPerDetection = FP.FromFraction(1, 1000);  // COMBAT_DETECTED_CONVOYS_FROM_SURFACE_DETECTION_STAT 0.1%
        static readonly FP RaidRegions = FP.FromFraction(3, 2);               // CONVOY_RAID_MAX_REGION_TO_TASKFORCE_RATIO
        static readonly FP EscortRegions = FP.FromInt(5);                     // CONVOY_DEFENSE_MAX_REGION_TO_TASKFORCE_RATIO
        static readonly FP EscortConvoys = FP.FromInt(12);                    // CONVOY_DEFENSE_MAX_CONVOY_TO_SHIP_RATIO
        static readonly FP EscortDelay = FP.FromInt(100);                     // EFFICIENCY_TO_TIME_TO_JOIN_COMBAT_PENALTY
        static readonly FP Spillover = FP.Half;                               // CONVOY_SINKING_SPILLOVER
        static readonly FP EfficiencyLoss = FP.FromFraction(125, 100);        // CONVOY_EFFICIENCY_LOSS_MODIFIER
        static readonly FP EfficiencyRegain = FP.FromFraction(4, 100);        // CONVOY_EFFICIENCY_REGAIN_BASE_SPEED
        static readonly FP EfficiencyMin = FP.FromFraction(5, 100);           // CONVOY_EFFICIENCY_MIN_VALUE
        static readonly FP CooldownShare = FP.FromFraction(3, 10);            // CONVOY_SPOTTING_COOLDOWN
        const int EfficiencyRegainDays = 7;                                   // CONVOY_EFFICIENCY_REGAIN_AFTER_DAYS
        const int CooldownMin = 36, CooldownMax = 168;                        // CONVOY_SPOTTING_COOLDOWN_MIN / _MAX
        const int HoursPerRegion = 24;                                        // ours: a route's crossing time

        /// <summary>A sea supply route and the convoys it gets (rebuilt daily).</summary>
        public sealed class ConvoyRoute
        {
            public ushort Country, From, To;   // the port supplying and the port supplied
            public int[] Regions;              // sea regions crossed, sorted
            public int Hours;                  // crossing time (ours: a day a region)
            public FP Drawn;                   // supply it carried yesterday
            public int Need, Assigned;
            public int Blocked;                // a region on the way an enemy controls (Hoi4Navy.Dominance): nothing passes
        }

        /// <summary>A raid's convoys, fighting as a task force of their own (in no fleet).</summary>
        sealed class ConvoyGroup
        {
            public ushort Unit, Country, Division; // the division aboard (0: supply convoys)
            public int Caught;
        }

        struct SeaTransfer { public ushort Country; public int Convoys; }

        readonly SortedDictionary<ushort, int> convoyPool = new SortedDictionary<ushort, int>();
        readonly SortedDictionary<ushort, FP> convoyEff = new SortedDictionary<ushort, FP>();        // absent: 1
        readonly SortedDictionary<ushort, ulong> convoyLoss = new SortedDictionary<ushort, ulong>();  // tick of the last loss
        readonly SortedDictionary<ushort, int> convoysSunk = new SortedDictionary<ushort, int>();     // all lost so far
        readonly HashSet<ushort> blockedRoutes = new HashSet<ushort>(); // ports whose route is blocked (notes once)
        readonly SortedDictionary<ushort, SeaTransfer> transfers = new SortedDictionary<ushort, SeaTransfer>(); // divisions at sea
        readonly SortedDictionary<ushort, ulong> raidCooldown = new SortedDictionary<ushort, ulong>();
        readonly SortedDictionary<ushort, ConvoyGroup> convoyGroups = new SortedDictionary<ushort, ConvoyGroup>();
        readonly List<(int battle, ushort taskForce, int hour)> pendingEscorts = new List<(int, ushort, int)>();
        readonly List<ConvoyRoute> routes = new List<ConvoyRoute>();
        readonly Dictionary<ushort, FP> supplyShare = new Dictionary<ushort, FP>();   // port supplied -> share served
        readonly Dictionary<uint, (int[] regions, int hours)> routeRegions = new Dictionary<uint, (int[], int)>();
        readonly HashSet<ushort> blockedNoted = new HashSet<ushort>();
        Core.Units.UnitMovementQueue divisionQueue;

        /// <summary>The country's convoys (all it owns).</summary>
        public int Convoys(ushort country) => convoyPool.TryGetValue(country, out int n) ? n : 0;

        /// <summary>The country's convoy efficiency (0.05..1).</summary>
        public FP ConvoyEfficiency(ushort country) => convoyEff.TryGetValue(country, out FP e) ? e : FP.One;

        /// <summary>Convoys carrying the country's divisions at sea.</summary>
        public int TransferConvoys(ushort country)
        {
            int n = 0;
            foreach (var t in transfers.Values) if (t.Country == country) n += t.Convoys;
            return n;
        }

        /// <summary>The country's sea supply routes (as of today).</summary>
        public IEnumerable<ConvoyRoute> RoutesOf(ushort country)
        {
            foreach (var r in routes) if (r.Country == country) yield return r;
        }

        /// <summary>The countries with convoys, sea supply routes or divisions at sea, in id order.</summary>
        public List<ushort> ConvoyCountries()
        {
            var set = new SortedSet<ushort>(convoyPool.Keys);
            foreach (var r in routes) set.Add(r.Country);
            foreach (var t in transfers.Values) set.Add(t.Country);
            return new List<ushort>(set);
        }

        /// <summary>The divisions of the country at sea and the convoys carrying each.</summary>
        public IEnumerable<(ushort division, int convoys)> TransfersOf(ushort country)
        {
            foreach (var kv in transfers) if (kv.Value.Country == country) yield return (kv.Key, kv.Value.Convoys);
        }

        /// <summary>Convoys the country lost so far.</summary>
        public int ConvoysLost(ushort country) => convoysSunk.TryGetValue(country, out int n) ? n : 0;

        /// <summary>The share of a supply source's throughput its convoys carry (1: not by sea, or all served).</summary>
        public static FP SupplyFactor(ushort hubProvince)
        {
            var navy = Instance;
            if (navy == null || navy.supplyShare.Count == 0 || !Hoi4Railways.TryGetHub(hubProvince, out var hub)) return FP.One;
            ushort port = hub.BySea ? hubProvince : hub.Source;
            return port != 0 && navy.supplyShare.TryGetValue(port, out FP s) ? s : FP.One;
        }

        /// <summary>Convoys added to (or, negative, taken from) the country's pool (scripts, peace, splits).</summary>
        public void AddConvoys(ushort country, int n)
        {
            if (country == 0 || n == 0) return;
            int now = System.Math.Max(0, Convoys(country) + n);
            if (now == 0) convoyPool.Remove(country); else convoyPool[country] = now;
        }

        static bool AtSea(ushort province) => Hoi4Regions.IsWater(province);

        /// <summary>Convoys a division needs at sea: its weight, rounded up (at least one).</summary>
        public static int ConvoysFor(ushort division)
        {
            var d = Hoi4Divisions.Instance?.Get(division);
            return d == null ? 1 : System.Math.Max(1, FP.Ceiling(d.Weight).ToInt());
        }

        // --- set up --------------------------------------------------------------------------------------------

        void SetUpConvoys(Core.GameState gs)
        {
            divisionQueue = gs.Units?.MovementQueue;
            if (divisionQueue != null) divisionQueue.Arrived += DivisionArrived;
        }

        void TearDownConvoys()
        {
            if (divisionQueue != null) divisionQueue.Arrived -= DivisionArrived;
            divisionQueue = null;
        }

        void ClearConvoys()
        {
            convoyPool.Clear(); convoyEff.Clear(); convoyLoss.Clear(); convoysSunk.Clear(); transfers.Clear();
            raidCooldown.Clear(); convoyGroups.Clear(); pendingEscorts.Clear(); routes.Clear(); supplyShare.Clear();
            blockedNoted.Clear();
        }

        // --- transfers -----------------------------------------------------------------------------------------

        /// <summary>The arrival gate (Hoi4Combat): a division about to go to sea waits while its country lacks free
        /// convoys for it (the pool less those carrying divisions already at sea).</summary>
        public bool BlocksEmbark(ushort unit, ushort to)
        {
            if (!AtSea(to) || transfers.ContainsKey(unit) || gameState?.Units == null || !gameState.Units.HasUnit(unit)) return false;
            var u = gameState.Units.GetUnit(unit);
            if (AtSea(u.provinceID)) return false;
            int need = ConvoysFor(unit), free = Convoys(u.countryID) - TransferConvoys(u.countryID);
            if (byRegion.Count > 0)
            {
                var path = gameState.Units.MovementQueue.GetFullPath(unit);
                int blocked = path != null ? BlockedRegion(u.countryID, path) : 0;
                if (blocked > 0)
                {
                    if (blockedNoted.Add(unit))
                        Core.Recording.SessionRecorder.Note("convoy", "sea_blocked", u.countryID, unit, u.provinceID, to,
                            $"waits in port: region {blocked} {RegionName(blocked)} on the way is controlled by the enemy");
                    return true;
                }
            }
            if (free >= need) return false;
            if (blockedNoted.Add(unit))
                Core.Recording.SessionRecorder.Note("convoy", "no_convoys", u.countryID, unit, u.provinceID, to,
                    $"waits in port: needs {need} convoys, {System.Math.Max(0, free)} free");
            return true;
        }

        void DivisionArrived(ushort unit, ushort from, ushort to)
        {
            bool sea = AtSea(to);
            if (sea && !AtSea(from))
            {
                if (!gameState.Units.HasUnit(unit)) return;
                ushort country = gameState.Units.GetUnit(unit).countryID;
                int n = ConvoysFor(unit);
                transfers[unit] = new SeaTransfer { Country = country, Convoys = n };
                blockedNoted.Remove(unit);
                Core.Recording.SessionRecorder.Note("convoy", "embark", country, unit, from, to, $"goes to sea on {n} convoys");
            }
            else if (!sea && transfers.Remove(unit))
            {
                Core.Recording.SessionRecorder.Note("convoy", "land", gameState.Units.HasUnit(unit) ? gameState.Units.GetUnit(unit).countryID : (ushort)0,
                    unit, from, to, "lands");
                InvasionArrived(unit, to);
            }
        }

        // --- the day -------------------------------------------------------------------------------------------

        /// <summary>Daily (SimulateDay): transfers checked, routes and their convoys, efficiency regained.</summary>
        void ConvoysDay()
        {
            var units = gameState.Units;
            // divisions no longer at sea (gone, or moved without an arrival) give their convoys back
            var drop = new List<ushort>();
            var moved = new List<(ushort, ushort)>();
            foreach (var kv in transfers)
            {
                if (units == null || !units.HasUnit(kv.Key) || !AtSea(units.GetUnit(kv.Key).provinceID)) drop.Add(kv.Key);
                else if (units.GetUnit(kv.Key).countryID != kv.Value.Country) moved.Add((kv.Key, units.GetUnit(kv.Key).countryID));
            }
            foreach (ushort u in drop) transfers.Remove(u);
            foreach (var (u, c) in moved) { var t = transfers[u]; t.Country = c; transfers[u] = t; }
            blockedNoted.RemoveWhere(u => units == null || !units.HasUnit(u));

            BuildRoutes();
            AssignConvoys();

            ulong now = gameState.Time.CurrentTick;
            var regain = new List<ushort>();
            foreach (var kv in convoyEff)
                if (!convoyLoss.TryGetValue(kv.Key, out ulong at) || now >= at + (ulong)(EfficiencyRegainDays * 24)) regain.Add(kv.Key);
            foreach (ushort c in regain)
            {
                FP e = FP.Min(FP.One, convoyEff[c] + EfficiencyRegain);
                if (e >= FP.One) convoyEff.Remove(c); else convoyEff[c] = e;
            }
            var over = new List<ushort>();
            foreach (var kv in raidCooldown) if (kv.Value <= now || !taskForces.ContainsKey(kv.Key)) over.Add(kv.Key);
            foreach (ushort u in over) raidCooldown.Remove(u);
        }

        /// <summary>The sea supply routes: every port connected by sea (Hoi4Railways), with what it and the hubs on
        /// rail from it drew yesterday.</summary>
        void BuildRoutes()
        {
            routes.Clear();
            var byPort = new Dictionary<ushort, ConvoyRoute>();
            foreach (ushort p in Hoi4Railways.HubProvinces) // sorted
            {
                if (!Hoi4Railways.TryGetHub(p, out var hub) || !hub.Connected || !hub.BySea || hub.Source == 0) continue;
                var r = new ConvoyRoute { Country = hub.Country, From = hub.Source, To = p, Drawn = Hoi4Supply.Drawn(p) };
                (r.Regions, r.Hours) = RegionsOf(hub.Source, p);
                routes.Add(r);
                byPort[p] = r;
            }
            if (routes.Count == 0) return;
            foreach (ushort p in Hoi4Railways.HubProvinces)
            {
                if (!Hoi4Railways.TryGetHub(p, out var hub) || !hub.Connected || hub.BySea || hub.Source == 0) continue;
                if (byPort.TryGetValue(hub.Source, out var r) && r.Country == hub.Country) r.Drawn += Hoi4Supply.Drawn(p);
            }
            foreach (var r in routes)
            {
                FP size = FP.One + RouteSizeScale * FP.FromInt(System.Math.Max(0, r.Regions.Length - 1));
                r.Need = r.Drawn > FP.Zero ? FP.Ceiling(r.Drawn * SupplyConvoyFactor * size).ToInt() : 0;
            }
            routes.Sort((a, b) => a.Country != b.Country ? a.Country.CompareTo(b.Country) : a.To.CompareTo(b.To));
        }

        (int[] regions, int hours) RegionsOf(ushort from, ushort to)
        {
            uint key = ((uint)from << 16) | to;
            if (routeRegions.TryGetValue(key, out var v)) return v;
            var path = new List<ushort>();
            var set = new SortedSet<int>();
            if (Hoi4Ports.SeaPath(gameState, from, to, path))
                foreach (ushort p in path)
                {
                    int region = Hoi4Regions.Region(p);
                    if (region > 0) set.Add(region);
                }
            var regions = new int[set.Count];
            set.CopyTo(regions);
            v = (regions, System.Math.Max(1, regions.Length) * HoursPerRegion);
            routeRegions[key] = v;
            return v;
        }

        /// <summary>Each country's free convoys (after its divisions at sea) to its routes, in order; the share a
        /// route gets, x efficiency, is what its supply can pass.</summary>
        void AssignConvoys()
        {
            supplyShare.Clear();
            ushort country = 0;
            int free = 0;
            foreach (var r in routes)
            {
                if (r.Country != country)
                {
                    country = r.Country;
                    free = System.Math.Max(0, Convoys(country) - TransferConvoys(country));
                }
                r.Blocked = 0;
                foreach (int region in r.Regions)
                    if (EnemyControls(country, region)) { r.Blocked = region; break; }
                if (r.Blocked > 0)
                {
                    r.Assigned = 0;
                    supplyShare[r.To] = FP.Zero;
                    if (blockedRoutes.Add(r.To))
                        Core.Recording.SessionRecorder.Note("convoy", "route_blocked", country, 0, r.From, r.To,
                            $"region {r.Blocked} {RegionName(r.Blocked)} is controlled by the enemy: the route to port {r.To} carries nothing");
                    continue;
                }
                blockedRoutes.Remove(r.To);
                r.Assigned = System.Math.Min(r.Need, free);
                free -= r.Assigned;
                FP share = r.Need == 0 ? FP.One : FP.FromInt(r.Assigned) / FP.FromInt(r.Need);
                share *= ConvoyEfficiency(country);
                if (share < FP.One) supplyShare[r.To] = share;
            }
        }

        // --- raids ---------------------------------------------------------------------------------------------

        struct ConvoysPassing { public ushort Country, Division; public int Convoys; public ConvoyRoute Route; }

        readonly Dictionary<int, List<ConvoysPassing>> passing = new Dictionary<int, List<ConvoysPassing>>();

        /// <summary>Convoys passing through each sea region: routes' assigned convoys, divisions at sea.</summary>
        void GatherPassing()
        {
            foreach (var list in passing.Values) list.Clear();
            foreach (var r in routes)
            {
                if (r.Assigned <= 0) continue;
                foreach (int region in r.Regions) PassingIn(region).Add(new ConvoysPassing { Country = r.Country, Convoys = r.Assigned, Route = r });
            }
            foreach (var kv in transfers)
            {
                if (!gameState.Units.HasUnit(kv.Key)) continue;
                int region = Hoi4Regions.Region(gameState.Units.GetUnit(kv.Key).provinceID);
                if (region > 0) PassingIn(region).Add(new ConvoysPassing { Country = kv.Value.Country, Division = kv.Key, Convoys = kv.Value.Convoys });
            }
        }

        List<ConvoysPassing> PassingIn(int region)
        {
            if (!passing.TryGetValue(region, out var list)) passing[region] = list = new List<ConvoysPassing>();
            return list;
        }

        /// <summary>Hourly at war (SimulateHour): raiders look for convoys; late escorts join their battles.</summary>
        void SimulateRaids()
        {
            JoinLateEscorts();
            if (routes.Count == 0 && transfers.Count == 0) return;
            GatherPassing();
            ulong now = gameState.Time.CurrentTick;
            foreach (var fleet in new List<Hoi4Fleet>(fleets.Values))
            {
                int raiders = 0;
                foreach (ushort u in fleet.TaskForces)
                    if (taskForces.TryGetValue(u, out var t) && t.Mission == Raiding) raiders++;
                if (raiders == 0) continue;
                FP eff = FP.Min(FP.One, RaidRegions * FP.FromInt(raiders) / FP.FromInt(System.Math.Max(1, fleet.Regions.Count)));
                foreach (ushort u in new List<ushort>(fleet.TaskForces))
                {
                    if (!taskForces.TryGetValue(u, out var tf) || tf.Mission != Raiding || tf.Repairing || InBattle(u) || Immune(u)) continue;
                    if (raidCooldown.TryGetValue(u, out ulong until) && now < until) continue;
                    if (!Units.HasUnit(u)) continue;
                    var unit = Units.GetUnit(u);
                    if (!AtSea(unit.provinceID)) continue;
                    int region = Hoi4Regions.Region(unit.provinceID);
                    if (region <= 0 || !passing.TryGetValue(region, out var here) || here.Count == 0) continue;
                    var rng = new DeterministicRandom((uint)(now * 2246822519u) ^ (uint)(u * 3266489917u + 7));
                    foreach (var p in here)
                    {
                        if (!AtWar(unit.countryID, p.Country)) continue;
                        FP chance = (p.Division != 0 ? TransferDetect : ConvoyDetect) * eff;
                        if (Roll(ref rng) >= chance) continue;
                        Raid(tf, unit.provinceID, region, p);
                        break;
                    }
                }
            }
            // an invasion at sea is also caught by the enemy's patrols and strike forces where it passes (HOI4 spots
            // invasion convoys with NAVAL_INVASION_SPOTTING_SPEED_MULT 10: ours, at the transfers' 8% an hour)
            foreach (var kv in passing)
            {
                foreach (var p in kv.Value)
                {
                    if (p.Division == 0 || !InInvasion(p.Division) || !Units.HasUnit(p.Division)) continue;
                    ushort at = gameState.Units.GetUnit(p.Division).provinceID;
                    foreach (ushort u in unitOrder)
                    {
                        if (!taskForces.TryGetValue(u, out var tf) || (tf.Mission != Patrol && tf.Mission != StrikeForce) || tf.Repairing
                            || InBattle(u) || Immune(u) || !Units.HasUnit(u)) continue;
                        if (raidCooldown.TryGetValue(u, out ulong until) && now < until) continue;
                        var unit = Units.GetUnit(u);
                        if (!AtSea(unit.provinceID) || Hoi4Regions.Region(unit.provinceID) != kv.Key || !AtWar(unit.countryID, p.Country)) continue;
                        if (DivisionCaught(p.Division) || transfersCaught.Contains(p.Division)) break;
                        var rng = new DeterministicRandom((uint)(now * 2654435761u) ^ (uint)(u * 40503u + p.Division));
                        if (Roll(ref rng) >= TransferDetect) continue;
                        transfersCaught.Add(p.Division);
                        Raid(tf, at, kv.Key, p);
                        break;
                    }
                }
            }
            transfersCaught.Clear();
        }

        readonly HashSet<ushort> transfersCaught = new HashSet<ushort>(); // this hour's

        /// <summary>The division's convoys are in a raid's battle now.</summary>
        bool DivisionCaught(ushort division)
        {
            foreach (var g in convoyGroups.Values) if (g.Division == division) return true;
            return false;
        }

        void Raid(Hoi4TaskForce raider, ushort province, int region, ConvoysPassing p)
        {
            int n;
            if (p.Division != 0) n = p.Convoys;
            else
            {
                FP det = FP.Zero;
                foreach (var s in raider.Ships) det += Stat(s, "surface_detection");
                FP share = FP.Min(FP.One, InterceptBase + InterceptPerDetection * det);
                n = System.Math.Max(1, (FP.FromInt(p.Convoys) * share + FP.Half).ToInt());
            }
            n = System.Math.Min(n, Convoys(p.Country));
            if (n <= 0) return;
            ushort unit = Units.CreateUnit(province, p.Country, 0, (ushort)n);
            if (unit == 0) return;
            var tf = new Hoi4TaskForce { UnitId = unit, Fleet = 0, Name = "Convoys", Engagement = 0, RepairPriority = 0 };
            for (int i = 0; i < n; i++)
            {
                var ship = NewShip(ConvoyDesign, ConvoyDesign, $"Convoy {i + 1}", FP.Zero);
                ship.TaskForce = unit;
                tf.Ships.Add(ship);
            }
            taskForces[unit] = tf;
            convoyGroups[unit] = new ConvoyGroup { Unit = unit, Country = p.Country, Division = p.Division, Caught = n };
            int hours = p.Route != null ? p.Route.Hours : CooldownMin;
            int wait = System.Math.Clamp((CooldownShare * FP.FromInt(hours)).ToInt(), CooldownMin, CooldownMax);
            raidCooldown[raider.UnitId] = gameState.Time.CurrentTick + (ulong)wait;
            Core.Recording.SessionRecorder.Note("convoy", "raid", Units.GetUnit(raider.UnitId).countryID, raider.UnitId, province, p.Country,
                p.Division != 0 ? $"catches division {p.Division} at sea on {n} convoys"
                                : $"catches {n} of {p.Convoys} convoys on the route to port {p.Route.To}");
            StartBattle(raider.UnitId, unit, province);
            var b = BattleOf(unit);
            if (b != null) CallEscorts(b, p.Country, region, p.Division != 0 && InInvasion(p.Division));
        }

        /// <summary>The escort fleets of the convoys' country and its war allies that cover the region.</summary>
        void CallEscorts(Hoi4NavalBattle b, ushort country, int region, bool invasion)
        {
            var sides = new HashSet<ushort>(Hoi4.Diplomacy.Hoi4Diplomacy.FightingAllies(country)) { country };
            foreach (var fleet in new List<Hoi4Fleet>(fleets.Values))
            {
                if (!sides.Contains(fleet.Country) || !fleet.Regions.Contains(region)) continue;
                var escorts = new List<ushort>();
                int ships = 0;
                foreach (ushort u in fleet.TaskForces)
                    if (taskForces.TryGetValue(u, out var tf) && (tf.Mission == Escort || invasion && tf.Mission == InvasionSupport) && !tf.Repairing && Units.HasUnit(u))
                    {
                        escorts.Add(u);
                        ships += tf.Ships.Count;
                    }
                if (escorts.Count == 0) continue;
                int covered = 0;
                foreach (int r in fleet.Regions)
                    if (passing.TryGetValue(r, out var list))
                        foreach (var p in list) if (p.Country == fleet.Country) covered += p.Convoys;
                FP eff = FP.Min(FP.One, FP.Min(EscortRegions * FP.FromInt(escorts.Count) / FP.FromInt(System.Math.Max(1, fleet.Regions.Count)),
                                               EscortConvoys * FP.FromInt(ships) / FP.FromInt(System.Math.Max(1, covered))));
                int delay = eff >= FP.One ? 0 : ((FP.One - eff) * EscortDelay).ToInt();
                foreach (ushort u in escorts)
                {
                    if (InBattle(u) || Immune(u)) continue;
                    if (delay == 0) EscortJoin(b, u, "at once");
                    else pendingEscorts.Add((b.Id, u, b.Hours + delay));
                }
                Core.Recording.SessionRecorder.Note("convoy", "escort", fleet.Country, 0, b.Province, b.Country[1],
                    $"fleet {fleet.Name}: {escorts.Count} escort task force(s), {ships} ships, efficiency {(eff * FP.FromInt(100)).ToInt()}%" +
                    (delay > 0 ? $", {delay} h late" : ""));
            }
        }

        void EscortJoin(Hoi4NavalBattle b, ushort u, string when)
        {
            if (InBattle(u) || !Units.HasUnit(u) || !battles.ContainsKey(b.Id)) return;
            if (Units.MovementQueue.IsUnitMoving(u)) Units.MovementQueue.CancelMovement(u);
            if (Units.GetUnit(u).provinceID != b.Province) Units.MoveUnit(u, b.Province);
            Join(b, u, 0);
            Core.Recording.SessionRecorder.Note("convoy", "escort_joins", Units.GetUnit(u).countryID, u, b.Province, 0,
                $"escorts the convoys in battle {b.Id} ({when})");
        }

        void JoinLateEscorts()
        {
            if (pendingEscorts.Count == 0) return;
            for (int i = pendingEscorts.Count - 1; i >= 0; i--)
            {
                var (id, u, hour) = pendingEscorts[i];
                if (!battles.TryGetValue(id, out var b)) { pendingEscorts.RemoveAt(i); continue; }
                if (b.Hours < hour) continue;
                pendingEscorts.RemoveAt(i);
                if (!Immune(u) && taskForces.TryGetValue(u, out var tf) && !tf.Repairing) EscortJoin(b, u, "late");
            }
        }

        // --- losses --------------------------------------------------------------------------------------------

        bool IsConvoyGroup(ushort u) => convoyGroups.ContainsKey(u);

        /// <summary>Convoys sunk: gone from the pool; efficiency drops by 1.25 x the share of the pool lost.</summary>
        void LoseConvoys(ushort country, int n)
        {
            if (n <= 0 || country == 0) return;
            int had = Convoys(country);
            AddConvoys(country, -n);
            convoysSunk[country] = ConvoysLost(country) + n;
            convoyLoss[country] = gameState.Time.CurrentTick;
            if (had > 0)
                convoyEff[country] = FP.Max(EfficiencyMin, ConvoyEfficiency(country) - EfficiencyLoss * FP.FromInt(n) / FP.FromInt(had));
        }

        /// <summary>A convoy ship of a raid went down in battle (Sink).</summary>
        void ConvoySunk(ushort unit, int n)
        {
            if (convoyGroups.TryGetValue(unit, out var g)) LoseConvoys(g.Country, n);
        }

        /// <summary>The raid's convoys left their battle (got away, or the battle ended) or were all sunk: the
        /// damaged may still sink, the rest go back to the pool; a division aboard pays for what was lost.</summary>
        void ConvoyGroupDone(ushort unit)
        {
            if (!convoyGroups.TryGetValue(unit, out var g)) return;
            convoyGroups.Remove(unit);
            int left = 0, spill = 0;
            if (taskForces.TryGetValue(unit, out var tf))
            {
                var rng = new DeterministicRandom((uint)(gameState.Time.CurrentTick * 2654435761u) ^ (uint)(unit * 97 + 13));
                foreach (var s in tf.Ships)
                {
                    FP lost = s.MaxStrength > FP.Zero ? FP.One - s.Strength / s.MaxStrength : FP.Zero;
                    if (lost > FP.Zero && Roll(ref rng) < Spillover * lost) spill++;
                    else left++;
                }
                LoseConvoys(g.Country, spill);
                tf.Ships.Clear();
                var spotters = new List<ushort>();
                foreach (var kv in spotting) if (kv.Value.target == unit) spotters.Add(kv.Key);
                foreach (ushort s in spotters) spotting.Remove(s);
                taskForces.Remove(unit);
                if (Units.HasUnit(unit)) Units.DisbandUnit(unit);
            }
            int sunk = g.Caught - left;
            Core.Recording.SessionRecorder.Note("convoy", "raid_end", g.Country, unit, 0, g.Division,
                $"{sunk} of {g.Caught} convoys sunk ({spill} sank after the battle)" + (g.Division != 0 ? $", division {g.Division} aboard" : ""));
            if (g.Division != 0 && sunk > 0) DamageTransfer(g.Division, sunk, g.Caught);
        }

        /// <summary>A division at sea lost SUNK of its CONVOYS: that share of its men, equipment and strength; all
        /// of them: the division is gone.</summary>
        void DamageTransfer(ushort division, int sunk, int convoys)
        {
            var units = gameState.Units;
            var divisions = Hoi4Divisions.Instance;
            if (units == null || divisions == null || !units.HasUnit(division)) return;
            var d = divisions.Get(division);
            ushort country = units.GetUnit(division).countryID;
            if (sunk >= convoys || d == null)
            {
                Core.Recording.SessionRecorder.Note("convoy", "lost_at_sea", country, division, units.GetUnit(division).provinceID, 0,
                    "went down with its convoys");
                transfers.Remove(division);
                divisions.Remove(division);
                units.DisbandUnit(division, Core.Units.DestructionReason.Combat);
                return;
            }
            FP keep = FP.One - FP.FromInt(sunk) / FP.FromInt(convoys);
            for (int a = 0; a < d.Have.Length; a++) d.Have[a] *= keep;
            d.Men *= keep;
            d.Strength = FP.Min(d.Strength * keep, d.FullStrength);
            d.Organisation *= keep;
            if (transfers.TryGetValue(division, out var t)) { t.Convoys = System.Math.Max(0, t.Convoys - sunk); transfers[division] = t; }
            Core.Recording.SessionRecorder.Note("convoy", "transfer_hit", country, division, units.GetUnit(division).provinceID, 0,
                $"lost {sunk} of {convoys} convoys: {(keep * FP.FromInt(100)).ToInt()}% of it is left");
        }

        // --- save ----------------------------------------------------------------------------------------------

        void SaveConvoys(BinaryWriter w)
        {
            w.Write(convoyPool.Count);
            foreach (var kv in convoyPool.InKeyOrder()) { w.Write(kv.Key); w.Write(kv.Value); }
            w.Write(convoyEff.Count);
            foreach (var kv in convoyEff.InKeyOrder()) { w.Write(kv.Key); WriteFP(w, kv.Value); }
            w.Write(convoyLoss.Count);
            foreach (var kv in convoyLoss.InKeyOrder()) { w.Write(kv.Key); w.Write(kv.Value); }
            w.Write(convoysSunk.Count);
            foreach (var kv in convoysSunk.InKeyOrder()) { w.Write(kv.Key); w.Write(kv.Value); }
            w.Write(transfers.Count);
            foreach (var kv in transfers.InKeyOrder()) { w.Write(kv.Key); w.Write(kv.Value.Country); w.Write(kv.Value.Convoys); }
            w.Write(raidCooldown.Count);
            foreach (var kv in raidCooldown.InKeyOrder()) { w.Write(kv.Key); w.Write(kv.Value); }
            w.Write(pendingEscorts.Count);
            foreach (var (b, u, h) in pendingEscorts) { w.Write(b); w.Write(u); w.Write(h); }
            w.Write(convoyGroups.Count);
            foreach (var kvg in convoyGroups.InKeyOrder())
            {
                var g = kvg.Value;
                w.Write(g.Unit); w.Write(g.Country); w.Write(g.Division); w.Write(g.Caught);
                var ships = taskForces.TryGetValue(g.Unit, out var tf) ? tf.Ships : new List<Hoi4Ship>();
                w.Write(ships.Count);
                foreach (var s in ships)
                {
                    w.Write(s.Id); w.Write(s.Name ?? "");
                    WriteFP(w, s.Strength); WriteFP(w, s.MaxStrength); WriteFP(w, s.Organisation); WriteFP(w, s.MaxOrganisation);
                }
            }
        }

        /// <summary>Today's sea supply routes and the share of supply each port gets: built once a day from
        /// yesterday's draws (BuildRoutes, AssignConvoys), so a load keeps them rather than waiting for the next day
        /// (the naval AI's raid and escort scores read them; supply reads the shares).</summary>
        void SaveRoutes(BinaryWriter w)
        {
            w.Write(routes.Count);
            foreach (var rt in routes)
            {
                w.Write(rt.Country); w.Write(rt.From); w.Write(rt.To);
                w.Write(rt.Regions.Length);
                foreach (int region in rt.Regions) w.Write(region);
                w.Write(rt.Hours); WriteFP(w, rt.Drawn); w.Write(rt.Need); w.Write(rt.Assigned); w.Write(rt.Blocked);
            }
            w.Write(supplyShare.Count);
            foreach (var kv in supplyShare.InKeyOrder()) { w.Write(kv.Key); WriteFP(w, kv.Value); }
        }

        void LoadRoutes(BinaryReader r)
        {
            routes.Clear();
            int n = r.ReadInt32();
            for (int i = 0; i < n; i++)
            {
                var rt = new ConvoyRoute { Country = r.ReadUInt16(), From = r.ReadUInt16(), To = r.ReadUInt16() };
                rt.Regions = new int[r.ReadInt32()];
                for (int k = 0; k < rt.Regions.Length; k++) rt.Regions[k] = r.ReadInt32();
                rt.Hours = r.ReadInt32(); rt.Drawn = ReadFP(r); rt.Need = r.ReadInt32(); rt.Assigned = r.ReadInt32(); rt.Blocked = r.ReadInt32();
                routes.Add(rt);
            }
            supplyShare.Clear();
            n = r.ReadInt32();
            for (int i = 0; i < n; i++) supplyShare[r.ReadUInt16()] = ReadFP(r);
        }

        void LoadConvoys(BinaryReader r)
        {
            ClearConvoys();
            int n = r.ReadInt32();
            for (int i = 0; i < n; i++) convoyPool[r.ReadUInt16()] = r.ReadInt32();
            n = r.ReadInt32();
            for (int i = 0; i < n; i++) convoyEff[r.ReadUInt16()] = ReadFP(r);
            n = r.ReadInt32();
            for (int i = 0; i < n; i++) convoyLoss[r.ReadUInt16()] = r.ReadUInt64();
            n = r.ReadInt32();
            for (int i = 0; i < n; i++) convoysSunk[r.ReadUInt16()] = r.ReadInt32();
            n = r.ReadInt32();
            for (int i = 0; i < n; i++) transfers[r.ReadUInt16()] = new SeaTransfer { Country = r.ReadUInt16(), Convoys = r.ReadInt32() };
            n = r.ReadInt32();
            for (int i = 0; i < n; i++) raidCooldown[r.ReadUInt16()] = r.ReadUInt64();
            n = r.ReadInt32();
            for (int i = 0; i < n; i++) pendingEscorts.Add((r.ReadInt32(), r.ReadUInt16(), r.ReadInt32()));
            n = r.ReadInt32();
            for (int i = 0; i < n; i++)
            {
                var g = new ConvoyGroup { Unit = r.ReadUInt16(), Country = r.ReadUInt16(), Division = r.ReadUInt16(), Caught = r.ReadInt32() };
                var tf = new Hoi4TaskForce { UnitId = g.Unit, Fleet = 0, Name = "Convoys", Engagement = 0, RepairPriority = 0 };
                int ns = r.ReadInt32();
                for (int k = 0; k < ns; k++)
                    tf.Ships.Add(new Hoi4Ship
                    {
                        Id = r.ReadInt32(), Name = r.ReadString(), Design = ConvoyDesign, Type = ConvoyDesign,
                        Strength = ReadFP(r), MaxStrength = ReadFP(r), Organisation = ReadFP(r), MaxOrganisation = ReadFP(r),
                        TaskForce = g.Unit,
                    });
                taskForces[g.Unit] = tf;
                convoyGroups[g.Unit] = g;
            }
        }
    }
}
