using System.Collections.Generic;
using Core;
using Core.Systems;
using Hoi4.Supply;
using FP = Core.Data.FixedPoint64;

namespace Hoi4.Navy
{
    /// <summary>
    /// GAME: task forces at sea (Docs/navy.md, phase 3): moving, organisation, range, repair.
    ///
    /// Moving: the fleets layer's movement queue steps hourly; a leg takes the distance between the two places
    /// (Hoi4SeaRules) at the task force's speed, its slowest ship's naval_speed (MINIMUM_SHIP_SPEED 1 at least) at
    /// KmPerKnot km/h: NAVAL_SPEED_MODIFIER 0.1 moves a ship twice as far per point of speed as LAND_SPEED_MODIFIER
    /// 0.05 moves a division, whose speed we take as km/h (checked against a real game). So a 30 knot destroyer
    /// makes 60 km/h, near real knots (55.6). Our reading of the defines; HOI4 recordings log a task force's place
    /// only with other changes, so it isn't measured. An order (MoveTaskForceCommand) needs a way by sea and a
    /// destination in range: no farther by sea from a friendly naval base than the task force's range, its
    /// shortest-ranged ship's (Hoi4SeaRules).
    ///
    /// Organisation, hourly: moving costs ORG_COST_WHILE_MOVING by mission (hold 0.3 a ship an hour, patrol 0.2...;
    /// nothing within the mission's own regions, ORG_COST_WHILE_MOVING_IN_MISSION_ZONE), not below
    /// MIN_ORG_ON_MANUAL_MOVE 10% of the most; training holds it at TRAINING_ORG 20%; a manual order cuts it to MAX_ORG_ON_MANUAL_MOVE 66% at once. Not
    /// moving, at sea or in port, a ship regains SHIP_MORALE_TO_ORG_REGAIN_BASE 0.2 an hour (ships have no
    /// default_morale: this is their recovery rate, as default_morale is a division's).
    ///
    /// Repair, daily: in a friendly naval base, not moving, a ship regains NAVALBASE_REPAIR_MULT 0.05 x the base's
    /// level of its most HP a day. A base repairs as many ships at once as its level, and each repair takes one of
    /// the country's dockyards set aside for repairs (INITIAL_ALLOWED_DOCKYARD_RATIO_FOR_REPAIRS 25%, rounded up:
    /// no dockyards, no repairs; HOI4: each dockyard repairs one ship at a time). The most damaged ships go first.
    /// "Each level repairs X strength" is our reading of NAVALBASE_REPAIR_MULT as a share of the most HP a day.
    /// Repair dockyards aren't taken from production yet (no ships are built yet: phase 8).
    /// A task force at sea below its repair priority's share of its HP (REPAIR_AND_RETURN_PRIO_*: low 45%, medium 65%,
    /// high 90%, HOI4's default and the 1936 fleets'; "don't repair" never) sails to its home base, or the nearest
    /// friendly base when its home isn't friendly or reachable, and its mission waits until it is whole. Not yet:
    /// splitting off only the damaged ships (Automatic split off).
    /// Not yet: fuel (no fuel system), supply's effect on repair, modifiers.
    /// </summary>
    public sealed partial class Hoi4Navy
    {
        public static readonly FP KmPerKnot = FP.FromInt(2);                          // NAVAL_SPEED_MODIFIER 0.1 / LAND_SPEED_MODIFIER 0.05
        static readonly FP MinSpeed = FP.One;                                         // MINIMUM_SHIP_SPEED
        static readonly FP MinOrgMoving = FP.FromFraction(1, 10);                     // MIN_ORG_ON_MANUAL_MOVE
        static readonly FP MaxOrgManualMove = FP.FromFraction(66, 100);               // MAX_ORG_ON_MANUAL_MOVE
        static readonly FP OrgRegain = FP.FromFraction(2, 10);                        // SHIP_MORALE_TO_ORG_REGAIN_BASE, per hour
        static readonly FP RepairPerLevel = FP.FromFraction(5, 100);                  // NAVALBASE_REPAIR_MULT, of the most HP a day
        static readonly FP RepairDockyardShare = FP.FromFraction(25, 100);            // INITIAL_ALLOWED_DOCKYARD_RATIO_FOR_REPAIRS
        // REPAIR_AND_RETURN_PRIO_LOW/MEDIUM/HIGH: below this share of its HP a task force sails home to repair (0: never)
        static readonly FP[] ReturnForRepair = { FP.Zero, FP.FromFraction(45, 100), FP.FromFraction(65, 100), FP.FromFraction(90, 100) };

        GameState gameState;

        /// <summary>Where ships may sail, friendly bases, distances (null until set up).</summary>
        public Hoi4SeaRules Sea { get; private set; }

        void SetUpSea(GameState gs)
        {
            gameState = gs;
            Sea = new Hoi4SeaRules(gs);
            Units.MovementQueue.TicksPerDay = 24; // ships move hourly, like divisions
            Units.MovementQueue.LegTicks = LegHours;
        }

        /// <summary>The task force's speed, km/h: its slowest ship's.</summary>
        public FP SpeedKmh(Hoi4TaskForce tf)
        {
            FP slowest = FP.Zero;
            bool any = false;
            foreach (var s in tf.Ships)
            {
                var d = s.DesignData;
                FP v = d != null ? d.Stat("naval_speed") : MinSpeed;
                if (!any || v < slowest) { slowest = v; any = true; }
            }
            return FP.Max(MinSpeed, slowest) * KmPerKnot;
        }

        /// <summary>The task force's range in map px: its shortest-ranged ship's naval_range x 0.12.</summary>
        public FP RangePixels(Hoi4TaskForce tf)
        {
            FP shortest = FP.Zero;
            bool any = false;
            foreach (var s in tf.Ships)
            {
                var d = s.DesignData;
                FP r = d != null ? d.Stat("naval_range") : FP.Zero;
                if (!any || r < shortest) { shortest = r; any = true; }
            }
            return shortest * Hoi4SeaRules.RangeToPixels;
        }

        /// <summary>Hours for the task force to sail from one place into the next (0: not a task force, the queue's time stands).</summary>
        public int LegHours(ushort unitId, ushort from, ushort to)
        {
            if (!taskForces.TryGetValue(unitId, out var tf)) return 0;
            if (!Hoi4SeaRules.TryDistanceKm(from, to, out FP km)) return 1;
            return System.Math.Max(1, FP.Ceiling(km / SpeedKmh(tf)).ToInt());
        }

        /// <summary>The task force is in a friendly naval base (where it repairs).</summary>
        public bool InPort(ushort unitId) =>
            Units != null && Units.HasUnit(unitId) && Sea != null &&
            Sea.FriendlyPort(Units.GetUnit(unitId).countryID, Units.GetUnit(unitId).provinceID);

        /// <summary>The way to sail from where the task force is to the destination, or why it can't: null when it
        /// can (the path from its place to the destination, both included).</summary>
        public string PlanSail(ushort unitId, ushort destination, out List<ushort> path, out int hours)
        {
            path = null;
            hours = 0;
            if (!taskForces.TryGetValue(unitId, out var tf) || !Units.HasUnit(unitId)) return "no such task force";
            var unit = Units.GetUnit(unitId);
            if (!gameState.Provinces.HasProvince(destination)) return "no such province";
            if (!Sea.CanTraverse(destination, PathContext.Create(unit.countryID, 0)))
                return "not a sea province or a friendly naval base";
            long toBase = Sea.DistanceToBase(unit.countryID, destination, out _);
            FP range = RangePixels(tf);
            if (toBase < 0) return "no friendly naval base on these waters";
            if (FP.FromInt((int)System.Math.Min(int.MaxValue, toBase)) > range)
                return $"out of range: {toBase} px from the nearest friendly naval base, range {range.ToInt()} px";
            if (unit.provinceID == destination) { path = new List<ushort> { destination }; return null; }
            var options = PathOptions.Default;
            options.CostCalculator = Sea;
            options.Context = PathContext.Create(unit.countryID, 0);
            options.UseCache = false;
            var result = gameState.Pathfinding.FindPathWithOptions(unit.provinceID, destination, options);
            if (!result.Success || result.Path == null || result.Path.Count < 2) return "no way there by sea";
            path = result.Path;
            for (int i = 1; i < path.Count; i++) hours += LegHours(unitId, path[i - 1], path[i]);
            return null;
        }

        /// <summary>Sail along a path from PlanSail (a manual order cuts organisation to 66%). An empty or one-place
        /// path stops the task force where it is.</summary>
        public void Sail(ushort unitId, List<ushort> path, bool manual, string why)
        {
            if (!taskForces.TryGetValue(unitId, out var tf)) return;
            var queue = Units.MovementQueue;
            if (queue.IsUnitMoving(unitId)) queue.CancelMovement(unitId);
            if (path == null || path.Count < 2) return;
            if (manual)
                foreach (var s in tf.Ships)
                    s.Organisation = FP.Min(s.Organisation, s.MaxOrganisation * MaxOrgManualMove);
            queue.StartMovement(unitId, path[1], 1, path);
            Core.Recording.SessionRecorder.Note("naval", manual ? "move" : "auto_move", Units.GetUnit(unitId).countryID, unitId,
                path[0], path[path.Count - 1], why ?? "");
        }

        /// <summary>Hourly, from Hoi4Simulation: organisation lost while moving, regained while not; at war, spotting
        /// and task forces sailing on what they spotted.</summary>
        public void SimulateHour()
        {
            if (Units == null) return;
            long t = Stamp();
            SimulateBattles();
            t = Part(0, t);
            if (gameState.Diplomacy != null && gameState.Diplomacy.GetWarCount() > 0)
            {
                SimulateSpotting();
                t = Part(1, t);
                SimulateRaids();
                t = Part(2, t);
            }
            else if (spotting.Count > 0) EndSpotting();
            OrganisationHour();
            Part(3, t);
        }

        void OrganisationHour()
        {
            var queue = Units.MovementQueue;
            foreach (var tf in taskForces.Values)
            {
                if (InBattle(tf.UnitId)) continue; // a battle takes organisation, nothing comes back
                bool moving = queue.IsUnitMoving(tf.UnitId);
                FP cost = moving ? MovingOrgCost(tf) : FP.Zero;
                bool training = tf.Mission == Training && !tf.Repairing;
                FP regainFactor = FP.One; // +10% in a region its country controls (Hoi4Navy.Dominance)
                if (!moving && byRegion.Count > 0 && Units.HasUnit(tf.UnitId))
                {
                    var at = Units.GetUnit(tf.UnitId);
                    regainFactor = DominanceOrgFactor(at.countryID, Hoi4.Map.Hoi4Regions.Region(at.provinceID));
                }
                foreach (var s in tf.Ships)
                {
                    FP most = training ? s.MaxOrganisation * TrainingOrg : s.MaxOrganisation;
                    if (moving)
                    {
                        FP floor = s.MaxOrganisation * MinOrgMoving;
                        if (s.Organisation > floor && cost > FP.Zero) s.Organisation = FP.Max(floor, s.Organisation - cost);
                    }
                    else if (s.Organisation < most)
                        s.Organisation = FP.Min(most, s.Organisation + OrgRegain * regainFactor);
                    if (s.Organisation > most) s.Organisation = most; // an exercise holds it at 20%
                }
            }
        }

        readonly List<Hoi4Ship> repairQueue = new List<Hoi4Ship>();
        readonly Dictionary<ushort, int> repairSlots = new Dictionary<ushort, int>();
        readonly Dictionary<ushort, int> portUse = new Dictionary<ushort, int>();
        readonly List<ushort> unitOrder = new List<ushort>();

        /// <summary>Ships repaired in port today (bridge, recording).</summary>
        public readonly HashSet<int> RepairingToday = new HashSet<int>();

        /// <summary>Daily, from Hoi4Simulation: repairs in port, damaged task forces at sea sail home.</summary>
        public void SimulateDay()
        {
            if (Units == null || Sea == null) return;
            unitOrder.Clear();
            unitOrder.AddRange(taskForces.Keys);
            unitOrder.Sort();
            long t = Stamp();
            Repair();
            ReturnDamaged();
            t = Part(4, t);
            MissionsDay();
            PruneImmune();
            t = Part(5, t);
            DominanceDay();
            t = Part(6, t);
            InvasionsDay();
            t = Part(7, t);
            ConvoysDay();
            Part(8, t);
        }

        /// <summary>The navy's parts in perf.tsv (Hoi4Simulation), after its other columns: where the "navy" column's
        /// time goes.</summary>
        public static readonly string[] PartNames =
            { "navy_battles", "navy_spotting", "navy_raids", "navy_org", "navy_repair", "navy_missions", "navy_dominance", "navy_invasions", "navy_convoys" };
        readonly double[] partMs = new double[9];

        static long Stamp() => System.Diagnostics.Stopwatch.GetTimestamp();

        long Part(int i, long since)
        {
            long now = Stamp();
            partMs[i] += (now - since) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            return now;
        }

        /// <summary>Milliseconds per part since the last call (perf.tsv), then cleared.</summary>
        public double[] TakePartMs()
        {
            var v = (double[])partMs.Clone();
            System.Array.Clear(partMs, 0, partMs.Length);
            return v;
        }

        void Repair()
        {
            RepairingToday.Clear();
            repairQueue.Clear();
            var queue = Units.MovementQueue;
            foreach (ushort u in unitOrder)
            {
                var tf = taskForces[u];
                if (queue.IsUnitMoving(u) || !InPort(u)) continue;
                foreach (var s in tf.Ships) if (s.Strength < s.MaxStrength) repairQueue.Add(s);
            }
            if (repairQueue.Count == 0) return;
            // dockyards set aside for repairs, by country (dockyards counted once a day, only when something needs them)
            repairSlots.Clear();
            if (Hoi4.Construction.Hoi4Buildings.Available)
                foreach (var kv in Hoi4.Construction.Hoi4Buildings.Users(gameState))
                {
                    int n = Hoi4.Construction.Hoi4Buildings.Level(kv.Key, "dockyard");
                    if (n > 0) repairSlots[kv.Value] = (repairSlots.TryGetValue(kv.Value, out int m) ? m : 0) + n;
                }
            var countries = new List<ushort>(repairSlots.Keys);
            foreach (ushort c in countries) repairSlots[c] = FP.Ceiling(FP.FromInt(repairSlots[c]) * RepairDockyardShare).ToInt();
            // the most damaged first, then by ship id
            repairQueue.Sort((a, b) =>
            {
                FP ra = a.Strength / a.MaxStrength, rb = b.Strength / b.MaxStrength;
                return ra != rb ? ra.CompareTo(rb) : a.Id.CompareTo(b.Id);
            });
            portUse.Clear();
            foreach (var s in repairQueue)
            {
                var unit = Units.GetUnit(s.TaskForce);
                ushort port = unit.provinceID, country = unit.countryID;
                int level = Hoi4Ports.Level(port);
                int used = portUse.TryGetValue(port, out int k) ? k : 0;
                if (used >= level || !repairSlots.TryGetValue(country, out int slots) || slots <= 0) continue;
                portUse[port] = used + 1;
                repairSlots[country] = slots - 1;
                s.Strength = FP.Min(s.MaxStrength, s.Strength + s.MaxStrength * RepairPerLevel * level);
                RepairingToday.Add(s.Id);
            }
        }

        /// <summary>The task force's HP as a share of its most.</summary>
        public static FP HpShare(Hoi4TaskForce tf)
        {
            FP hp = FP.Zero, max = FP.Zero;
            foreach (var s in tf.Ships) { hp += s.Strength; max += s.MaxStrength; }
            return max > FP.Zero ? hp / max : FP.One;
        }

        void ReturnDamaged()
        {
            var queue = Units.MovementQueue;
            foreach (ushort u in unitOrder)
            {
                if (!taskForces.TryGetValue(u, out var tf)) continue;
                FP share = HpShare(tf);
                if (tf.Repairing && share >= FP.One) tf.Repairing = false; // whole again: back to its mission
                if (queue.IsUnitMoving(u) || InPort(u) || InBattle(u)) continue;
                FP below = ReturnForRepair[System.Math.Clamp(tf.RepairPriority, 0, ReturnForRepair.Length - 1)];
                if (share >= below) continue;
                var unit = Units.GetUnit(u);
                var fleet = Fleet(tf.Fleet);
                List<ushort> path = null;
                if (fleet != null && Sea.FriendlyPort(unit.countryID, fleet.HomeBase) && PlanSail(u, fleet.HomeBase, out path, out _) == null) { }
                else if (Sea.DistanceToBase(unit.countryID, unit.provinceID, out ushort nearest) >= 0 && nearest != 0)
                    PlanSail(u, nearest, out path, out _);
                if (path != null && path.Count >= 2)
                {
                    tf.Repairing = true;
                    tf.Target = 0;
                    Sail(u, path, false, $"repair: {(share * FP.FromInt(100)).ToInt()}% HP");
                }
            }
        }
    }
}
