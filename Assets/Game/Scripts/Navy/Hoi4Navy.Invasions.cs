using System.Collections.Generic;
using System.IO;
using Hoi4.SaveLoad;
using Core.Data;
using Core.Systems;
using Hoi4.Map;
using Hoi4.Supply;
using Hoi4.Units;
using FP = Core.Data.FixedPoint64;

namespace Hoi4.Navy
{
    /// <summary>
    /// GAME: naval invasions (Docs/navy.md, phase 7; the numbers in Tools/prototypes/navy/supremacy.py).
    ///
    ///   plan       divisions of one country, a departure port it holds and a coastal land province to land in
    ///              (PlanInvasionCommand). At most 4 divisions (BASE_NAVAL_INVASION_DIVISION_CAP, +
    ///              naval_invasion_division_cap) and 1 plan (NAVAL_INVASION_PLAN_CAP, + naval_invasion_plan_cap). The
    ///              divisions leave their armies and battle plans and march to the port. The landing is from the water
    ///              province next to the target nearest the port by sea.
    ///   prepare    a day of preparation (x (1 + naval_invasion_prep_speed)) for each day every division waits in the
    ///              port; ready at NAVAL_INVASION_PREPARE_DAYS 60 + naval_invasion_prep_days (mtg_transport: -10).
    ///   launch     (LaunchInvasionCommand) ready, at war with the target's controller, every division in the port,
    ///              convoys for them all (Hoi4Navy.Convoys: they sail as transfers, raided as one), no region on the
    ///              way an enemy controls (Hoi4Navy.Dominance). They sail to the landing province and land: the step
    ///              ashore takes AMPHIBIOUS_INVADE_MOVEMENT_COST 24 / (AMPHIBIOUS_INVADE_SPEED_BASE 0.5 x (1 +
    ///              amphibious_invasion)) hours, 48 (LandingHours). Enemy patrols and strike forces in the regions
    ///              crossed can catch them too (at UNIT_TRANSFER_DETECTION_CHANCE_BASE 8% an hour, as raiders), and
    ///              task forces on naval invasion support escort them like convoy escorts.
    ///   landing    a landing on defended ground is a battle from the sea (Hoi4Combat): the amphibious penalty -50%
    ///              plus the division's amphibious attack (HOI4's naval penalty line, as a strait crossing), and as the
    ///              landing goes on (the step's progress) attack x 0.2 to 1 and defence x 1.5 to 1
    ///              (AMPHIBIOUS_INVADE_ATTACK_LOW/HIGH, DEFEND_LOW/HIGH: InvasionScales). Beaten back (out of
    ///              organisation, the order dropped), a division left at sea sails to the nearest port its side holds
    ///              (Hoi4Commands.RescueStranded).
    ///   end        when none of its divisions is at sea or on the way: landed (in the target) or back on land.
    /// Not yet: shore bombardment, floating harbours, the planning bonus (NAVAL_INVASION_PLANNING_BONUS_GAIN), several
    /// targets per plan, the AI's invasions.
    /// </summary>
    public sealed class Hoi4Invasion
    {
        public int Id;
        public ushort Country, Port, Target, Landing;
        public readonly List<ushort> Divisions = new List<ushort>();
        public FP Prepared;                 // days of preparation
        public bool Launched;
        public ulong LaunchedAt;
        public int Landed, Returned;        // divisions, once launched
    }

    public sealed partial class Hoi4Navy
    {
        const int BaseDivisionCap = 4, BasePlanCap = 1, BasePrepareDays = 60; // BASE_NAVAL_INVASION_DIVISION_CAP, NAVAL_INVASION_PLAN_CAP, NAVAL_INVASION_PREPARE_DAYS
        static readonly FP LandingCost = FP.FromInt(24), LandingSpeed = FP.Half;  // AMPHIBIOUS_INVADE_MOVEMENT_COST, _SPEED_BASE
        static readonly FP AttackLow = FP.FromFraction(2, 10), DefendLow = FP.FromFraction(15, 10); // AMPHIBIOUS_INVADE_ATTACK_LOW, DEFEND_LOW

        readonly SortedDictionary<int, Hoi4Invasion> invasions = new SortedDictionary<int, Hoi4Invasion>();
        readonly Dictionary<ushort, int> invasionOf = new Dictionary<ushort, int>(); // division -> plan
        int nextInvasion = 1;

        /// <summary>Every plan, by id.</summary>
        public IEnumerable<Hoi4Invasion> Invasions => invasions.Values;

        public Hoi4Invasion Invasion(int id) => invasions.TryGetValue(id, out var v) ? v : null;

        /// <summary>The division is in an invasion plan (the AI's armies and plans leave it alone).</summary>
        public static bool InInvasion(ushort unit) => Instance != null && Instance.invasionOf.ContainsKey(unit);

        public static int DivisionCap(ushort country) =>
            BaseDivisionCap + Hoi4.Modifiers.Hoi4Modifiers.Sum(country, "naval_invasion_division_cap").ToInt();

        public static int PlanCap(ushort country) =>
            BasePlanCap + Hoi4.Modifiers.Hoi4Modifiers.Sum(country, "naval_invasion_plan_cap").ToInt();

        public static int PrepareDays(ushort country) =>
            System.Math.Max(1, BasePrepareDays + Hoi4.Modifiers.Hoi4Modifiers.Sum(country, "naval_invasion_prep_days").ToInt());

        static FP PrepareSpeed(ushort country) =>
            FP.Max(FP.FromFraction(1, 10), FP.One + Hoi4.Modifiers.Hoi4Modifiers.Sum(country, "naval_invasion_prep_speed"));

        /// <summary>Hours of the step ashore for the country's divisions.</summary>
        public static int LandingHoursOf(ushort country)
        {
            FP speed = LandingSpeed * FP.Max(FP.FromFraction(1, 10), FP.One + Hoi4.Modifiers.Hoi4Modifiers.Sum(country, "amphibious_invasion"));
            return System.Math.Max(1, FP.Ceiling(LandingCost / speed).ToInt());
        }

        /// <summary>The step from the sea into TO is this division's landing (Hoi4Movement): its hours, else 0.</summary>
        public int LandingHours(ushort unit, ushort from, ushort to)
        {
            if (!invasionOf.TryGetValue(unit, out int id) || !invasions.TryGetValue(id, out var inv) || !inv.Launched) return 0;
            if (to != inv.Target || from != inv.Landing) return 0;
            return LandingHoursOf(inv.Country);
        }

        /// <summary>A landing division's attack and defence scales by the landing's progress (1 and 1 otherwise).</summary>
        public static void InvasionScales(ushort unit, out FP attack, out FP defence)
        {
            attack = defence = FP.One;
            var navy = Instance;
            if (navy == null || !navy.invasionOf.TryGetValue(unit, out int id) || !navy.invasions.TryGetValue(id, out var inv) || !inv.Launched) return;
            var queue = navy.gameState.Units.MovementQueue;
            if (!navy.gameState.Units.HasUnit(unit) || navy.gameState.Units.GetUnit(unit).provinceID != inv.Landing) return;
            if (!queue.TryGetMovementState(unit, out var st) || st.destinationProvinceID != inv.Target) return;
            FP progress = st.totalTicks > 0 ? FP.Clamp(FP.One - FP.FromInt(st.ticksRemaining) / FP.FromInt(st.totalTicks), FP.Zero, FP.One) : FP.One;
            attack = AttackLow + (FP.One - AttackLow) * progress;
            defence = DefendLow + (FP.One - DefendLow) * progress;
        }

        // --- planning ------------------------------------------------------------------------------------------

        /// <summary>Why the plan can't be made (null: it can). LANDING is the water province to land from.</summary>
        public string CheckPlan(ushort country, ushort port, ushort target, List<ushort> divisions, out ushort landing)
        {
            landing = 0;
            var gs = gameState;
            if (gs?.Units == null) return "no game";
            var rules = new Hoi4MovementRules(gs);
            if (!rules.CanUsePort(country, port)) return "the departure is not a naval base the country holds";
            if (!gs.Provinces.HasProvince(target) || Hoi4Regions.IsWater(target) || Hoi4Regions.IsImpassable(target)) return "the target is not land";
            ushort holder = Hoi4Occupation.ControllerOf(gs, target);
            if (holder == country || (holder != 0 && gs.Diplomacy != null && gs.Diplomacy.AreAllied(country, holder))) return "the target is held by the country or an ally";
            long best = long.MaxValue;
            var seas = gs.Adjacencies.GetNeighborsWhere(target, p => Hoi4Regions.IsWater(p));
            seas.Sort();
            foreach (ushort s in seas)
            {
                long d = Hoi4Ports.SailingDistanceFrom(gs, s, port);
                if (d >= 0 && d < best) { best = d; landing = s; }
            }
            if (landing == 0) return "the target has no coast on these waters";
            int plans = 0;
            foreach (var inv in invasions.Values) if (inv.Country == country) plans++;
            if (plans >= PlanCap(country)) return $"plan cap reached ({PlanCap(country)})";
            if (divisions == null || divisions.Count == 0) return "no divisions";
            if (divisions.Count > DivisionCap(country)) return $"at most {DivisionCap(country)} divisions";
            foreach (ushort u in divisions)
            {
                if (!gs.Units.HasUnit(u) || gs.Units.GetUnit(u).countryID != country || Hoi4Divisions.Instance?.Get(u) == null) return $"division {u} is not the country's";
                if (invasionOf.ContainsKey(u)) return $"division {u} is in another invasion";
                if (Hoi4Regions.IsWater(gs.Units.GetUnit(u).provinceID)) return $"division {u} is at sea";
            }
            return null;
        }

        /// <summary>Make the plan (PlanInvasionCommand, after CheckPlan): its divisions leave their armies and plans.</summary>
        public Hoi4Invasion PlanInvasion(ushort country, ushort port, ushort target, ushort landing, List<ushort> divisions)
        {
            var inv = new Hoi4Invasion { Id = nextInvasion++, Country = country, Port = port, Target = target, Landing = landing };
            var sorted = new List<ushort>(divisions);
            sorted.Sort();
            foreach (ushort u in sorted)
            {
                inv.Divisions.Add(u);
                invasionOf[u] = inv.Id;
                Hoi4BattlePlans.Instance?.Unassign(u);
            }
            Hoi4Armies.Instance?.Release(sorted);
            // their old orders end (not a retreat or an attack under way): they go to the port instead
            foreach (ushort u in sorted)
                if (gameState.Units.MovementQueue.IsUnitMoving(u) && !Hoi4Combat.IsFighting(u) && !Hoi4Combat.IsRetreating(u)
                    && !Hoi4Regions.IsWater(gameState.Units.GetUnit(u).provinceID))
                    gameState.Units.MovementQueue.CancelMovement(u);
            invasions[inv.Id] = inv;
            Core.Recording.SessionRecorder.Note("invasion", "plan", country, 0, port, target,
                $"invasion {inv.Id}: {sorted.Count} divisions from {port} to {target} (landing from {landing}), {PrepareDays(country)} days to prepare");
            MarchToPort(inv);
            return inv;
        }

        /// <summary>Drop a plan not launched (CancelInvasionCommand): its divisions are free again where they are.</summary>
        public void CancelInvasion(int id, string why)
        {
            if (!invasions.TryGetValue(id, out var inv)) return;
            foreach (ushort u in inv.Divisions) invasionOf.Remove(u);
            invasions.Remove(id);
            Core.Recording.SessionRecorder.Note("invasion", "cancel", inv.Country, 0, inv.Port, inv.Target, $"invasion {id}: {why}");
        }

        /// <summary>Test aid (the bridge's invasion ready): the plan is prepared at once.</summary>
        public void PrepareNow(int id)
        {
            if (invasions.TryGetValue(id, out var inv) && !inv.Launched) inv.Prepared = FP.FromInt(PrepareDays(inv.Country));
        }

        /// <summary>Why it can't be launched now (null: it can), with the way by sea when it can.</summary>
        public string CheckLaunch(Hoi4Invasion inv, out List<ushort> path)
        {
            path = null;
            var gs = gameState;
            if (inv.Launched) return "already launched";
            if (inv.Prepared < FP.FromInt(PrepareDays(inv.Country))) return $"not prepared: {inv.Prepared.ToInt()} of {PrepareDays(inv.Country)} days";
            ushort holder = Hoi4Occupation.ControllerOf(gs, inv.Target);
            if (holder == 0 || gs.Diplomacy == null || !gs.Diplomacy.IsAtWar(inv.Country, holder)) return "not at war with the target's controller";
            int need = 0;
            foreach (ushort u in inv.Divisions)
            {
                if (!gs.Units.HasUnit(u) || gs.Units.GetUnit(u).provinceID != inv.Port || gs.Units.MovementQueue.IsUnitMoving(u) || Hoi4Combat.IsFighting(u))
                    return $"division {u} is not waiting in the port";
                need += ConvoysFor(u);
            }
            int free = Convoys(inv.Country) - TransferConvoys(inv.Country);
            if (free < need) return $"needs {need} convoys, {System.Math.Max(0, free)} free";
            var options = PathOptions.Default;
            options.CostCalculator = Sea;
            options.Context = PathContext.Create(inv.Country, 0);
            options.UseCache = false;
            var result = gs.Pathfinding.FindPathWithOptions(inv.Port, inv.Landing, options);
            if (!result.Success || result.Path == null || result.Path.Count < 2) return "no way to the landing by sea";
            int blocked = BlockedRegion(inv.Country, result.Path);
            if (blocked > 0) return $"region {blocked} {RegionName(blocked)} is controlled by the enemy";
            path = new List<ushort>(result.Path) { inv.Target };
            return null;
        }

        /// <summary>Launch (LaunchInvasionCommand, after CheckLaunch): every division sails for the landing.</summary>
        public void LaunchInvasion(Hoi4Invasion inv, List<ushort> path)
        {
            inv.Launched = true;
            inv.LaunchedAt = gameState.Time.CurrentTick;
            foreach (ushort u in inv.Divisions)
            {
                if (!gameState.Units.HasUnit(u)) continue;
                gameState.Units.MovementQueue.StartMovement(u, path[1], 1, new List<ushort>(path));
            }
            Core.Recording.SessionRecorder.Note("invasion", "launch", inv.Country, 0, inv.Port, inv.Target,
                $"invasion {inv.Id}: {inv.Divisions.Count} divisions sail, {path.Count - 2} sea provinces to the landing");
            foreach (ushort u in unitOrder) // invasion support of the country in range sails for the landing
                if (taskForces.TryGetValue(u, out var tf) && tf.Mission == InvasionSupport && CountryOf(u) == inv.Country) KeepStation(tf);
        }

        /// <summary>A division of a launched invasion came ashore (Hoi4Navy.Convoys' arrival hook).</summary>
        void InvasionArrived(ushort unit, ushort to)
        {
            if (!invasionOf.TryGetValue(unit, out int id) || !invasions.TryGetValue(id, out var inv) || !inv.Launched) return;
            invasionOf.Remove(unit);
            inv.Divisions.Remove(unit);
            bool landed = to == inv.Target;
            if (landed) inv.Landed++; else inv.Returned++;
            Core.Recording.SessionRecorder.Note("invasion", landed ? "landed" : "returned", inv.Country, unit, inv.Landing, to,
                landed ? $"invasion {id}: ashore in {to}" : $"invasion {id}: back on land in {to}");
            EndIfOver(inv);
        }

        void EndIfOver(Hoi4Invasion inv)
        {
            if (inv.Divisions.Count > 0) return;
            invasions.Remove(inv.Id);
            Core.Recording.SessionRecorder.Note("invasion", "end", inv.Country, 0, inv.Port, inv.Target,
                $"invasion {inv.Id}: {inv.Landed} landed, {inv.Returned} turned back{(inv.Landed > 0 ? "" : ": failed")}");
        }

        /// <summary>The water province an active invasion of the country lands from in one of the regions (invasion
        /// support's station; 0: none).</summary>
        ushort LandingFor(ushort country, List<int> regions)
        {
            foreach (var inv in invasions.Values)
                if (inv.Country == country && inv.Launched && regions.Contains(Hoi4Regions.Region(inv.Landing))) return inv.Landing;
            return 0;
        }

        // --- the day -------------------------------------------------------------------------------------------

        /// <summary>Daily (SimulateDay): plans lose divisions that are gone, divisions march to their port, preparation.</summary>
        void InvasionsDay()
        {
            var units = gameState.Units;
            foreach (var inv in new List<Hoi4Invasion>(invasions.Values))
            {
                for (int i = inv.Divisions.Count - 1; i >= 0; i--)
                {
                    ushort u = inv.Divisions[i];
                    bool gone = !units.HasUnit(u) || units.GetUnit(u).countryID != inv.Country;
                    // launched: on land and not moving (it never sailed, or stopped ashore without an arrival)
                    bool ashore = inv.Launched && !gone && !Hoi4Regions.IsWater(units.GetUnit(u).provinceID) && !units.MovementQueue.IsUnitMoving(u);
                    if (!gone && !ashore) continue;
                    inv.Divisions.RemoveAt(i);
                    invasionOf.Remove(u);
                    if (ashore)
                    {
                        if (units.GetUnit(u).provinceID == inv.Target) inv.Landed++; else inv.Returned++;
                    }
                }
                if (inv.Launched) { EndIfOver(inv); continue; }
                if (inv.Divisions.Count == 0) { CancelInvasion(inv.Id, "no divisions left"); continue; }
                if (!new Hoi4MovementRules(gameState).CanUsePort(inv.Country, inv.Port)) { CancelInvasion(inv.Id, "the port is lost"); continue; }
                bool all = true;
                foreach (ushort u in inv.Divisions)
                    if (units.GetUnit(u).provinceID != inv.Port || units.MovementQueue.IsUnitMoving(u)) { all = false; break; }
                if (all)
                {
                    FP before = inv.Prepared;
                    inv.Prepared = FP.Min(FP.FromInt(PrepareDays(inv.Country)), inv.Prepared + PrepareSpeed(inv.Country));
                    if (before < FP.FromInt(PrepareDays(inv.Country)) && inv.Prepared >= FP.FromInt(PrepareDays(inv.Country)))
                        Core.Recording.SessionRecorder.Note("invasion", "ready", inv.Country, 0, inv.Port, inv.Target, $"invasion {inv.Id}: prepared");
                }
                else MarchToPort(inv);
            }
        }

        /// <summary>Divisions of a plan standing elsewhere (not moving, not fighting) march to its port.</summary>
        void MarchToPort(Hoi4Invasion inv)
        {
            var units = gameState.Units;
            foreach (ushort u in inv.Divisions)
            {
                if (!units.HasUnit(u)) continue;
                var unit = units.GetUnit(u);
                if (unit.provinceID == inv.Port || units.MovementQueue.IsUnitMoving(u) || Hoi4Combat.IsFighting(u) || Hoi4Combat.IsRetreating(u)) continue;
                var path = gameState.Pathfinding?.FindPath(unit.provinceID, inv.Port, unit.countryID);
                if (path == null || path.Count < 2) continue;
                units.MovementQueue.StartMovement(u, path[1], 1, path);
            }
        }

        // --- civil wars, save ----------------------------------------------------------------------------------

        void ClearInvasions()
        {
            invasions.Clear();
            invasionOf.Clear();
            nextInvasion = 1;
        }

        void SaveInvasions(BinaryWriter w)
        {
            w.Write(nextInvasion);
            w.Write(invasions.Count);
            foreach (var kvi in invasions.InKeyOrder())
            {
                var inv = kvi.Value;
                w.Write(inv.Id); w.Write(inv.Country); w.Write(inv.Port); w.Write(inv.Target); w.Write(inv.Landing);
                WriteFP(w, inv.Prepared); w.Write(inv.Launched); w.Write(inv.LaunchedAt); w.Write(inv.Landed); w.Write(inv.Returned);
                w.Write(inv.Divisions.Count);
                foreach (ushort u in inv.Divisions) w.Write(u);
            }
        }

        void LoadInvasions(BinaryReader r)
        {
            ClearInvasions();
            nextInvasion = r.ReadInt32();
            int n = r.ReadInt32();
            for (int i = 0; i < n; i++)
            {
                var inv = new Hoi4Invasion
                {
                    Id = r.ReadInt32(), Country = r.ReadUInt16(), Port = r.ReadUInt16(), Target = r.ReadUInt16(), Landing = r.ReadUInt16(),
                    Prepared = ReadFP(r), Launched = r.ReadBoolean(), LaunchedAt = r.ReadUInt64(), Landed = r.ReadInt32(), Returned = r.ReadInt32(),
                };
                int nd = r.ReadInt32();
                for (int k = 0; k < nd; k++) { ushort u = r.ReadUInt16(); inv.Divisions.Add(u); invasionOf[u] = inv.Id; }
                invasions[inv.Id] = inv;
            }
        }
    }
}
