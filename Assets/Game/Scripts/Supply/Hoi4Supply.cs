using System.Collections.Generic;
using Core;
using Hoi4.Construction;
using Hoi4.Map;
using Hoi4.Units;
using FP = Core.Data.FixedPoint64;

namespace Hoi4.Supply
{
    /// <summary>
    /// GAME: HOI4 supply in every land province and each division's supply ratio (no air supply,
    /// motorization or allies' hubs yet; a sea route passes only the share its convoys carry: Hoi4Navy.Convoys.cs). Low supply weakens divisions through Lack: combat (Hoi4Combat),
    /// max organisation and recovery (Hoi4Combat), speed (Hoi4Movement), manpower reinforcement (Hoi4Manpower) and
    /// equipment attrition below 35% (here).
    /// Prototypes: Tools/prototypes/supply/supply_flow.py (province supply, checked against HOI4 tooltips in the
    /// Ruhr) and supply_demand.py (allocation). Numbers are NSupply defines unless said otherwise.
    ///
    /// HUB SUPPLY. Every connected hub (Hoi4Railways: the capital, the hubs with a rail path to it, and the naval
    /// bases reached by rail or by sea) sends supply over the land provinces its controller controls, losing some
    /// on every step:
    ///     start   = INITIAL + NODE_FLOW_BONUS_PER_RAIL_LEVEL (0.34) * rail level
    ///               (capital 5.0, at its best rail level; hub 2.8, at its bottleneck level to the capital; naval
    ///               base 3.3, at its rail bottleneck, none when it is supplied by sea)
    ///     step d  = (STARTING (0.5; naval base 0.84) + ADDED (capital 1.2, hub 0.7, naval base 1.1) * falloff(d)
    ///               + terrain penalty of the province entered) * (1 - 0.3 * infrastructure of the state left / 5)
    ///               + 0.2 over a river, all of it x 1.2 (PenaltyFit: fitted to HOI4's Ruhr and Ethiopian tooltips)
    /// A province with both a supply hub and a naval base spreads as a hub.
    ///     falloff = the defines' logistics curve: max(0.25, 0.9 / (1 + e^(-1.3 (d - 2.3)))), a table below
    /// It stops once below SUPPLY_FLOW_REDUCTION_THRESHOLD (0.1). A province's hub supply is the sum of its three
    /// best sources (HOI4's tooltip lists three flow sources; the sum matched Dortmund's 7.06 where the best source
    /// alone gives 3.1). Each step's formula is our reading of the defines, fitted to those tooltips.
    ///
    /// STATE SUPPLY. A pool per state: 0.3 per infrastructure level + 0.18 per million people + per victory point
    /// 0.2 + 0.05 x its value + local_supplies x 0.2, rounded to 0.1 (matched HOI4's tooltips exactly). A state split
    /// between controllers splits all but the VPs by provinces held; a VP's share goes to whoever holds it.
    ///
    /// DIVISIONS. Each needs its template's supply use (Hoi4Division.SupplyUse; at least MIN_SUPPLY_CONSUMPTION).
    /// Daily: the state pool goes first, evenly over the controller's divisions in the state (none takes more than
    /// it needs); then each province's remaining need draws its hub supply, split over its sources by their flow; a
    /// source asked for more than its throughput (Hoi4Railways.Hub.Capacity) scales down what everyone draws from
    /// it. Target ratio = what it got / what it needs. A division's Ratio climbs toward the target by at most
    /// RatioGainPerDay (3 points) and falls a quarter of the way a day (HOI4's divisions buffer supply; both measured).
    /// Divisions at sea, or in a province their country doesn't control, keep their ratio.
    ///
    /// Cost: province supply is recomputed only when control, buildings or hubs changed, and then only for the
    /// countries whose provinces, hubs or infrastructure changed (a province only gets its controller's flow): the
    /// first time all 622 hubs (36 ms), in a war the warring countries' hubs. The allocation runs daily over the
    /// divisions (about 0.6 ms). Deterministic: fixed point, province and unit id order.
    /// </summary>
    public static class Hoi4Supply
    {
        public const int Sources = 3;                                     // hub sources summed per province
        static readonly FP CapitalInitial = FP.FromInt(5);                // CAPITAL_INITIAL_SUPPLY_FLOW
        static readonly FP CapitalStarting = FP.FromFraction(5, 10);      // CAPITAL_STARTING_PENALTY_PER_PROVINCE
        static readonly FP CapitalAdded = FP.FromFraction(12, 10);        // CAPITAL_ADDED_PENALTY_PER_PROVINCE
        static readonly FP NodeInitial = FP.FromFraction(28, 10);         // NODE_INITIAL_SUPPLY_FLOW
        static readonly FP NodeStarting = FP.FromFraction(5, 10);         // NODE_STARTING_PENALTY_PER_PROVINCE
        static readonly FP NodeAdded = FP.FromFraction(7, 10);            // NODE_ADDED_PENALTY_PER_PROVINCE
        static readonly FP NavalInitial = FP.FromFraction(33, 10);        // NAVAL_BASE_INITIAL_SUPPLY_FLOW
        static readonly FP NavalStarting = FP.FromFraction(84, 100);      // NAVAL_BASE_STARTING_PENALTY_PER_PROVINCE
        static readonly FP NavalAdded = FP.FromFraction(11, 10);          // NAVAL_BASE_ADDED_PENALTY_PER_PROVINCE
        static readonly FP BonusPerRailLevel = FP.FromFraction(34, 100);  // NODE_FLOW_BONUS_PER_RAIL_LEVEL
        static readonly FP InfraReduction = FP.FromFraction(3, 10);       // SUPPLY_FLOW_DROP_REDUCTION_AT_MAX_INFRA
        static readonly FP RiverPenalty = FP.FromFraction(2, 10);         // SUPPLY_FLOW_PENALTY_CROSSING_RIVERS
        // Ours, fitted: every step's loss is about a fifth more than our reading of the defines gives. The Ruhr
        // tooltips (supply_flow.py) only matched with steps 1.1-1.2x dearer, then put down to light rain; a dry
        // Ethiopia needs the same: from the Asmara hub HOI4 fully supplied Italians at Aksum and Macalle (1 and 2
        // steps) but gave Wello (3 steps) 0.00 from hubs, where 1.0x gave 0.51 and 1.2x gives none.
        static readonly FP PenaltyFit = FP.FromFraction(12, 10);
        static readonly FP Threshold = FP.FromFraction(1, 10);            // SUPPLY_FLOW_REDUCTION_THRESHOLD
        static readonly FP InfraToSupply = FP.FromFraction(3, 10);        // INFRA_TO_SUPPLY
        static readonly FP PerMillionPeople = FP.FromFraction(18, 100);   // AVAILABLE_MANPOWER_STATE_SUPPLY
        static readonly FP VpBase = FP.FromFraction(2, 10);               // VP_TO_SUPPLY_BASE
        static readonly FP VpPerPoint = FP.FromFraction(5, 100);          // VP_TO_SUPPLY_BONUS_CONVERSION
        static readonly FP LocalMult = FP.FromFraction(2, 10);            // SUPPLY_BASE_MULT
        static readonly FP MinNeed = FP.FromFraction(5, 100);             // NMilitary.MIN_SUPPLY_CONSUMPTION
        public static readonly FP RatioGainPerDay = FP.FromFraction(3, 100); // observed in HOI4 (72 -> 91 in a week)

        // effects of low supply (NMilitary), all scaled by Lack
        public static readonly FP AttackerAttackLack = FP.FromFraction(-25, 100);   // COMBAT_SUPPLY_LACK_ATTACKER_ATTACK
        public static readonly FP AttackerDefendLack = FP.FromFraction(-65, 100);   // COMBAT_SUPPLY_LACK_ATTACKER_DEFEND
        public static readonly FP DefenderAttackLack = FP.FromFraction(-35, 100);   // COMBAT_SUPPLY_LACK_DEFENDER_ATTACK
        public static readonly FP DefenderDefendLack = FP.FromFraction(-15, 100);   // COMBAT_SUPPLY_LACK_DEFENDER_DEFEND
        static readonly FP OrgMaxCap = FP.FromFraction(35, 100);                    // SUPPLY_ORG_MAX_CAP
        static readonly FP OutOfSupplySpeed = FP.FromFraction(-8, 10);              // OUT_OF_SUPPLY_SPEED
        static readonly FP LowSupply = FP.FromFraction(99, 100);                    // LOW_SUPPLY
        const int MaxOutOfSupplyDays = 30;                                          // MAX_OUT_OF_SUPPLY_DAYS
        static readonly FP AttritionThreshold = FP.FromFraction(35, 100);           // NSupply.SUPPLY_THRESHOLD_FOR_ARMY_ATTRITION
        // equipment lost per day at no supply after the 30-day ramp: measured in a real HOI4 game (meme_ger: -0.12% a
        // day at 0-9% supply with no reinforcement), not ATTRITION_EQUIPMENT_LOSS_CHANCE read literally (20x more)
        static readonly FP AttritionLossPerDay = FP.FromFraction(15, 10000);
        static readonly FP OutOfSupplyAttrition = FP.FromFraction(2, 10);           // OUT_OF_SUPPLY_ATTRITION
        // organisation is only capped below half supply: measured in meme_ger (after 20+ days, 10-19% supply holds
        // at most 0.60 of max org, 20-29% 0.68, 40-49% about all of it)
        static readonly FP OrgCapStart = FP.Half;
        // the stored ratio falls a quarter of the way to the target a day, at least 1 point: measured in meme_ger
        // (drops median -0.8 a day, the steepest tenth -8.7 or more; HOI4 never empties it at once)
        static readonly FP RatioDropShare = FP.FromFraction(1, 4);
        static readonly FP RatioDropMin = FP.FromFraction(1, 100);
        static readonly FP MinReinforce = FP.FromFraction(1, 10);                   // ours: very low supply still trickles men in
        static readonly FP FullTolerance = FP.FromFraction(1, 1000);
        const int MaxInfra = 5;

        // the logistics curve at steps 1, 2, 3...: max(0.25, 0.9 / (1 + e^(-1.3 (d - 2.3)))) in ten-thousandths
        // (SUPPLY_FLOW_DIST_LOGISTICS_FALLOFF_*), as a table so no floating point enters the simulation
        static readonly int[] FalloffTenThousandths = { 2500, 3633, 6417, 8110, 8739, 8927, 8980, 8995, 8999, 9000 };
        static FP[] falloff;

        // land graph (compact: neighbours of p at nbr[off[p]..off[p+1]]), impassable and water left out
        static int[] off;
        static ushort[] nbr;
        static int size;

        // per province: its best Sources sources, flow descending (slot p * Sources + k)
        static FP[] topFlow;
        static ushort[] topSource;
        static FP[] hubSupply;

        // state pools: (state << 16 | controller) -> supply
        static readonly Dictionary<long, FP> statePool = new Dictionary<long, FP>();
        // source province -> throughput
        static readonly Dictionary<ushort, FP> capacity = new Dictionary<ushort, FP>();
        static readonly List<ushort> sourceOrder = new List<ushort>();

        // divisions: unit id -> ratio now, and the last allocation's target and draw
        static readonly Dictionary<ushort, FP> ratio = new Dictionary<ushort, FP>();
        static readonly Dictionary<ushort, FP> target = new Dictionary<ushort, FP>();
        static readonly Dictionary<ushort, int> lowDays = new Dictionary<ushort, int>(); // days in a row below LOW_SUPPLY (to 30)
        static readonly Dictionary<ushort, FP> sourceDraw = new Dictionary<ushort, FP>();
        static readonly Dictionary<ushort, CountrySupply> byCountry = new Dictionary<ushort, CountrySupply>();

        // search scratch
        static long[] best;
        static int[] hops, stamp, settled;
        static int currentStamp;
        static readonly List<(long flow, ushort p)> heap = new List<(long, ushort)>();

        static bool loaded, available, flowsReady;
        static GameState lastState;
        static int lastControl = -1, lastRail = -1, lastBuildings = -1, lastStateModifiers = -1;

        /// <summary>Hub searches the last recompute ran (all connected hubs at first, then only changed countries').</summary>
        public static int LastSearched { get; private set; }

        /// <summary>Raised whenever province supply was recomputed.</summary>
        public static int FlowVersion { get; private set; }

        /// <summary>Counts finished daily allocations (presentation redraws when it changes).</summary>
        public static int DayVersion { get; private set; }

        /// <summary>One country's divisions after the last daily allocation.</summary>
        public struct CountrySupply
        {
            public int Divisions;
            public FP Need, FromState, FromHubs;
            /// <summary>Divisions at full supply, and under half.</summary>
            public int Full, UnderHalf;
            public FP RatioSum;
        }

        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.SubsystemRegistration)]
        static void Reset()
        {
            loaded = available = flowsReady = false;
            lastState = null;
            lastControl = lastRail = lastBuildings = lastStateModifiers = -1;
            off = null; nbr = null; size = 0;
            topFlow = null; topSource = null; hubSupply = null;
            statePool.Clear(); capacity.Clear(); sourceOrder.Clear();
            prevCtrl = null; prevInfra = null; prevStart.Clear(); dirty.Clear();
            ratio.Clear(); target.Clear(); lowDays.Clear(); sourceDraw.Clear(); byCountry.Clear();
            attritionOf.Clear();
            AttritionLosses = 0;
            best = null; hops = stamp = settled = null; currentStamp = 0;
            heap.Clear();
            FlowVersion = 0;
        }

        // --- saves (Docs/save-load.md) --------------------------------------------------------------------

        /// <summary>The supply network's sections: naval bases ("ports", Hoi4Ports), rail links and hubs ("railways",
        /// Hoi4Railways) and each division's supply ("supply": ratio, target, days low, attrition, and what each
        /// source gave yesterday, which the convoys read). Province supply and the hubs' connections are not saved:
        /// worked out again after the load, in one handler so the order is fixed (ports and rail, then supply).</summary>
        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.AfterSceneLoad)]
        static void RegisterSave()
        {
            if (!Hoi4.Hoi4Scenes.Active) return;
            Hoi4.SaveLoad.Hoi4Saves.Register("ports", 1, Hoi4Ports.Save, Hoi4Ports.Load,
                missing: () => ArchonLogger.LogWarning("Hoi4Ports: the save has no ports section; the naval bases of the game before are kept", "game_saveload"));
            Hoi4.SaveLoad.Hoi4Saves.Register("railways", 1, Hoi4Railways.Save, Hoi4Railways.Load,
                missing: () => ArchonLogger.LogWarning("Hoi4Railways: the save has no railways section; the railways and hubs of the game before are kept", "game_saveload"));
            Hoi4.SaveLoad.Hoi4Saves.Register("supply", 1, Save, Load, missing: ClearDivisions);
            Hoi4.SaveLoad.Hoi4Saves.Loaded += AfterLoad;
        }

        static void Save(System.IO.BinaryWriter w)
        {
            Hoi4.SaveLoad.Hoi4SaveIO.WriteMap(w, ratio, Hoi4.SaveLoad.Hoi4SaveIO.U16, Hoi4.SaveLoad.Hoi4SaveIO.Fixed);
            Hoi4.SaveLoad.Hoi4SaveIO.WriteMap(w, target, Hoi4.SaveLoad.Hoi4SaveIO.U16, Hoi4.SaveLoad.Hoi4SaveIO.Fixed);
            Hoi4.SaveLoad.Hoi4SaveIO.WriteMap(w, lowDays, Hoi4.SaveLoad.Hoi4SaveIO.U16, Hoi4.SaveLoad.Hoi4SaveIO.I32);
            Hoi4.SaveLoad.Hoi4SaveIO.WriteMap(w, attritionOf, Hoi4.SaveLoad.Hoi4SaveIO.U16, Hoi4.SaveLoad.Hoi4SaveIO.Fixed);
            Hoi4.SaveLoad.Hoi4SaveIO.WriteMap(w, sourceDraw, Hoi4.SaveLoad.Hoi4SaveIO.U16, Hoi4.SaveLoad.Hoi4SaveIO.Fixed);
        }

        static void Load(System.IO.BinaryReader r, int version)
        {
            Hoi4.SaveLoad.Hoi4SaveIO.ReadMap(r, ratio, Hoi4.SaveLoad.Hoi4SaveIO.ReadU16, Hoi4.SaveLoad.Hoi4SaveIO.ReadFixed);
            Hoi4.SaveLoad.Hoi4SaveIO.ReadMap(r, target, Hoi4.SaveLoad.Hoi4SaveIO.ReadU16, Hoi4.SaveLoad.Hoi4SaveIO.ReadFixed);
            Hoi4.SaveLoad.Hoi4SaveIO.ReadMap(r, lowDays, Hoi4.SaveLoad.Hoi4SaveIO.ReadU16, Hoi4.SaveLoad.Hoi4SaveIO.ReadI32);
            Hoi4.SaveLoad.Hoi4SaveIO.ReadMap(r, attritionOf, Hoi4.SaveLoad.Hoi4SaveIO.ReadU16, Hoi4.SaveLoad.Hoi4SaveIO.ReadFixed);
            Hoi4.SaveLoad.Hoi4SaveIO.ReadMap(r, sourceDraw, Hoi4.SaveLoad.Hoi4SaveIO.ReadU16, Hoi4.SaveLoad.Hoi4SaveIO.ReadFixed);
            byCountry.Clear();
            AttritionLosses = 0;
            AttritionVersion++;
        }

        /// <summary>A save without the section: every division starts again at what it gets (an empty table is valid).</summary>
        static void ClearDivisions()
        {
            ratio.Clear(); target.Clear(); lowDays.Clear(); attritionOf.Clear(); sourceDraw.Clear(); byCountry.Clear();
            AttritionLosses = 0;
            AttritionVersion++;
        }

        /// <summary>After every section has loaded: who uses each state, the hub list and connections, and province
        /// supply again from the loaded buildings, ports, rail, capitals and control (now: the AI reads them before
        /// the next day).</summary>
        static void AfterLoad()
        {
            var gameState = Engine.ArchonEngine.Instance?.GameState;
            if (gameState == null) return;
            Hoi4Buildings.AfterLoad();
            flowsReady = false;
            lastState = null;
            lastControl = lastRail = lastBuildings = lastStateModifiers = -1;
            prevCtrl = null;
            prevInfra = null;
            prevStart.Clear();
            dirty.Clear();
            if (Hoi4Railways.Available) Hoi4Railways.AfterLoad(gameState);
            if (!EnsureLoaded(gameState) || !Hoi4Railways.Available) return;
            Hoi4Occupation.Snapshot(gameState, size, out var ctrl, out _);
            UpdateFlows(gameState, ctrl);
            DayVersion++; // the supply map mode and the port icons redraw
        }

        // --- queries ------------------------------------------------------------------------------------

        /// <summary>Hub supply in the province (sum of its best three sources), as of the last recompute.</summary>
        public static FP HubSupply(ushort province) =>
            hubSupply != null && province < hubSupply.Length ? hubSupply[province] * Hoi4.Weather.Hoi4Weather.SupplyFactor(province) : FP.Zero;

        /// <summary>Hub supply before the weather (Hoi4Weather.SupplyFactor cuts what flows in).</summary>
        public static FP HubSupplyClear(ushort province) =>
            hubSupply != null && province < hubSupply.Length ? hubSupply[province] : FP.Zero;

        /// <summary>The k-th best hub source of the province (0: the best) and its flow there; false past the last.</summary>
        public static bool TryGetSource(ushort province, int k, out ushort source, out FP flow)
        {
            source = 0; flow = FP.Zero;
            if (topSource == null || province >= size || k < 0 || k >= Sources) return false;
            source = topSource[province * Sources + k];
            flow = topFlow[province * Sources + k];
            return source != 0;
        }

        /// <summary>The supply pool of the province's state for its controller (state supply), as of the last recompute.</summary>
        public static FP StateSupply(GameState gameState, ushort province)
        {
            ushort c = Hoi4Occupation.ControllerOf(gameState, province);
            return statePool.TryGetValue(PoolKey(Hoi4Regions.State(province), c), out FP v) ? v : FP.Zero;
        }

        // division -> the attrition from low supply and the weather in the last daily step (HOI4's scale: 0.2 =
        // out of supply). An exercise's is not kept here: it is read live, so it shows and goes with the exercise
        static readonly Dictionary<ushort, FP> attritionOf = new Dictionary<ushort, FP>();

        /// <summary>Bumped when a division starts or stops suffering supply or weather attrition (presentation).</summary>
        public static int AttritionVersion { get; private set; }

        /// <summary>The division's attrition (HOI4's scale: 0.05 on exercise, 0.2 out of supply; weather adds): low
        /// supply's and the weather's as of the last daily step, plus an exercise's while it lasts. 0: none.</summary>
        public static FP AttritionOf(ushort unitId) =>
            (attritionOf.TryGetValue(unitId, out FP a) ? a : FP.Zero) + Hoi4.Units.Hoi4Training.Attrition(unitId);

        /// <summary>The division's supply ratio (1: fully supplied). 1 for a division never allocated.</summary>
        public static FP Ratio(ushort unitId) { Core.Systems.SimulationThread.CheckRead(); return ratio.TryGetValue(unitId, out FP r) ? r : FP.One; }

        /// <summary>The ratio the division's supply moves toward (what it got today / what it needs).</summary>
        public static FP TargetRatio(ushort unitId) => target.TryGetValue(unitId, out FP r) ? r : Ratio(unitId);

        /// <summary>How hard low supply hits the division, 0..1: what it lacks (1 - ratio), reaching its full weight after
        /// MAX_OUT_OF_SUPPLY_DAYS in a row below LOW_SUPPLY (HOI4: a delay before the full penalty kicks in).</summary>
        public static FP Lack(ushort unitId)
        {
            FP r = Ratio(unitId);
            if (r >= FP.One || !lowDays.TryGetValue(unitId, out int days) || days <= 0) return FP.Zero;
            // its commanders' out_of_supply_factor (Commando -25%) softens every penalty that follows from it
            return (FP.One - r) * FP.FromInt(System.Math.Min(days, MaxOutOfSupplyDays)) / MaxOutOfSupplyDays
                   * FP.Max(FP.Zero, FP.One + Hoi4.Units.Hoi4CommanderEffects.For(unitId).OutOfSupply);
        }

        /// <summary>Its attack (soft, hard) and defence (defence, breakthrough) multipliers in battle from low supply.</summary>
        public static void CombatFactors(ushort unitId, bool attacking, out FP attack, out FP defence)
        {
            FP lack = Lack(unitId);
            attack = FP.One + (attacking ? AttackerAttackLack : DefenderAttackLack) * lack;
            defence = FP.One + (attacking ? AttackerDefendLack : DefenderDefendLack) * lack;
        }

        /// <summary>Share of its max organisation it can hold: full down to half supply, then falling to SUPPLY_ORG_MAX_CAP
        /// (35%) at none (the threshold measured in a real HOI4 game), with the 30-day ramp.</summary>
        public static FP OrganisationCap(ushort unitId)
        {
            FP r = Ratio(unitId);
            if (r >= OrgCapStart || !lowDays.TryGetValue(unitId, out int days) || days <= 0) return FP.One;
            FP below = (OrgCapStart - r) / OrgCapStart; // 0 at half supply, 1 at none
            return FP.One - (FP.One - OrgMaxCap) * below * FP.FromInt(System.Math.Min(days, MaxOutOfSupplyDays)) / MaxOutOfSupplyDays;
        }

        /// <summary>Its organisation recovery modifier from low supply: minus what it lacks (HOI4 tooltip, 2026-12-01: an
        /// Italian irregular division far out of supply showed "Out of Supply -81.16%"; OUT_OF_SUPPLY_MORALE's -20% is
        /// not what the game shows). With the 30-day ramp (Lack).</summary>
        public static FP RecoveryModifier(ushort unitId) => -Lack(unitId);

        /// <summary>Its speed multiplier: down by OUT_OF_SUPPLY_SPEED (80%).</summary>
        public static FP SpeedFactor(ushort unitId) => FP.One + OutOfSupplySpeed * Lack(unitId);

        /// <summary>How much of the usual manpower reinforcement reaches it (the wiki: low supply slows men, not
        /// equipment), at least 10%.</summary>
        public static FP ReinforceFactor(ushort unitId) => FP.Max(MinReinforce, FP.One - Lack(unitId));

        /// <summary>Equipment lost to attrition in the last daily step, in whole divisions' worth (summed shares).</summary>
        public static double AttritionLosses { get; private set; }

        /// <summary>What the hub's provinces drew from it today, against its throughput.</summary>
        public static FP Drawn(ushort hubProvince) => sourceDraw.TryGetValue(hubProvince, out FP v) ? v : FP.Zero;

        public static bool TryGetCountry(ushort country, out CountrySupply s) => byCountry.TryGetValue(country, out s);

        public static IEnumerable<KeyValuePair<ushort, CountrySupply>> Countries => byCountry;

        // --- simulation ---------------------------------------------------------------------------------

        /// <summary>From Hoi4Simulation once a day, after Hoi4Railways: province supply when its inputs changed, then
        /// every division's share.</summary>
        public static void SimulateDay(GameState gameState, Hoi4Divisions divisions)
        {
            if (gameState == null || divisions == null || !EnsureLoaded(gameState) || !Hoi4Railways.Available) return;
            DayVersion++;
            Hoi4Occupation.Snapshot(gameState, size, out var ctrl, out _);
            UpdateFlows(gameState, ctrl);
            Allocate(gameState, divisions, ctrl);
        }

        /// <summary>The first hub connections and province supply, at load: the first day then finds nothing changed
        /// and only shares the supply out (the full search is its one expensive step, about 20 ms). From
        /// Hoi4Simulation once everything the flows read has loaded; false while the data isn't there yet. No
        /// division is touched: their supply still starts on the first day.</summary>
        public static bool Prepare(GameState gameState)
        {
            if (gameState == null || !EnsureLoaded(gameState)) return loaded; // loaded without supply: nothing to do
            if (!Hoi4Railways.Available) return true;
            if (flowsReady && lastState == gameState) return true;
            Hoi4Railways.SimulateDay(gameState);
            Hoi4Occupation.Snapshot(gameState, size, out var ctrl, out _);
            UpdateFlows(gameState, ctrl);
            DayVersion++; // the supply map mode redraws
            return true;
        }

        /// <summary>Province supply again when what it depends on changed (control, rail, buildings); the state pools
        /// alone when a state's dynamic modifiers changed.</summary>
        static void UpdateFlows(GameState gameState, ushort[] ctrl)
        {
            var provinces = gameState.Provinces;
            if (!flowsReady || lastState != gameState || lastControl != provinces.ControlVersion
                || lastRail != Hoi4Railways.Version || lastBuildings != Hoi4Buildings.Version)
            {
                if (lastState != gameState) prevCtrl = null; // a new game: search everything
                lastState = gameState;
                lastControl = provinces.ControlVersion;
                lastRail = Hoi4Railways.Version;
                lastBuildings = Hoi4Buildings.Version;
                var sw = System.Diagnostics.Stopwatch.StartNew();
                RecomputeFlows(gameState, ctrl, out int searched);
                RecomputePools(gameState, ctrl);
                LastSearched = searched;
                if (FlowVersion == 0)
                {
                    int supplied = 0;
                    for (int p = 0; p < size; p++) if (hubSupply[p] > FP.Zero) supplied++;
                    // prototype (supply_flow.py) at the 1936 start: Dortmund hub 495 hub 7.46, Westfalen state 2.60
                    ArchonLogger.Log($"Hoi4Supply: {sourceOrder.Count} hub sources, hub supply in {supplied} provinces, "
                                     + $"province 495 hub {HubSupply(495).ToDouble():0.00} state {StateSupply(gameState, 495).ToDouble():0.0} ({sw.ElapsedMilliseconds} ms)", "game_units");
                }
                flowsReady = true;
                lastStateModifiers = Hoi4.Scripts.Hoi4Script.StateModifierVersion;
                FlowVersion++;
            }
            else if (lastStateModifiers != Hoi4.Scripts.Hoi4Script.StateModifierVersion)
            {
                // a state's dynamic modifiers changed (local_supplies): the state pools only
                lastStateModifiers = Hoi4.Scripts.Hoi4Script.StateModifierVersion;
                RecomputePools(gameState, ctrl);
                FlowVersion++;
            }
        }

        // what the last recompute saw: each province's controller, each state's infrastructure, each source's start
        static ushort[] prevCtrl;
        static int[] prevInfra;
        static readonly Dictionary<ushort, long> prevStart = new Dictionary<ushort, long>(); // source -> start raw (0: none)
        static readonly HashSet<ushort> dirty = new HashSet<ushort>();

        /// <summary>A province only ever gets flow from its controller's hubs, so only the countries whose provinces,
        /// hubs or infrastructure changed are searched again; their old and new provinces are cleared first.</summary>
        static void RecomputeFlows(GameState gameState, ushort[] ctrl, out int searched)
        {
            bool full = prevCtrl == null;
            dirty.Clear();
            if (!full)
            {
                for (int p = 1; p < size; p++)
                    if (ctrl[p] != prevCtrl[p]) { dirty.Add(ctrl[p]); dirty.Add(prevCtrl[p]); }
                foreach (int state in Hoi4Regions.States)
                {
                    if (state >= prevInfra.Length || Hoi4Buildings.Level(state, "infrastructure") == prevInfra[state]) continue;
                    foreach (ushort p in Hoi4Regions.ProvincesOf(state)) if (p < size) dirty.Add(ctrl[p]);
                }
            }

            // the sources now; a source whose start changed (connected, cut, new level, new owner) dirties its country
            capacity.Clear();
            sourceOrder.Clear();
            var seen = new HashSet<ushort>();
            foreach (ushort p in Hoi4Railways.HubProvinces) // sorted
            {
                if (!Hoi4Railways.TryGetHub(p, out var hub) || !hub.Connected || p >= size) continue;
                FP start = Start(hub, p);
                capacity[p] = hub.Capacity;
                sourceOrder.Add(p);
                seen.Add(p);
                long sig = start.RawValue ^ ((long)hub.Country << 48) ^ (hub.IsCapital ? 1L << 47 : 0) ^ (hub.IsPort ? 1L << 46 : 0);
                if (!prevStart.TryGetValue(p, out long before) || before != sig) { dirty.Add(hub.Country); prevStart[p] = sig; }
            }
            var lost = new List<ushort>();
            foreach (var kv in prevStart) if (!seen.Contains(kv.Key)) lost.Add(kv.Key);
            foreach (ushort p in lost) { prevStart.Remove(p); dirty.Add(p < prevCtrl?.Length ? prevCtrl[p] : (ushort)0); dirty.Add(ctrl[p]); }
            dirty.Remove(0);

            if (full)
            {
                System.Array.Clear(topFlow, 0, topFlow.Length);
                System.Array.Clear(topSource, 0, topSource.Length);
            }
            else
                for (int p = 1; p < size; p++)
                {
                    if (!dirty.Contains(ctrl[p]) && !dirty.Contains(prevCtrl[p])) continue;
                    for (int k = 0; k < Sources; k++) { topFlow[p * Sources + k] = FP.Zero; topSource[p * Sources + k] = 0; }
                }

            searched = 0;
            foreach (ushort p in sourceOrder)
            {
                Hoi4Railways.TryGetHub(p, out var hub);
                if (!full && !dirty.Contains(hub.Country)) continue;
                searched++;
                Spread(gameState, ctrl, p, hub.Country, Start(hub, p),
                       hub.IsCapital ? CapitalStarting : hub.IsPort ? NavalStarting : NodeStarting,
                       hub.IsCapital ? CapitalAdded : hub.IsPort ? NavalAdded : NodeAdded);
            }
            for (int p = 0; p < size; p++)
            {
                FP sum = FP.Zero;
                for (int k = 0; k < Sources; k++) sum += topFlow[p * Sources + k];
                hubSupply[p] = sum;
            }

            if (prevCtrl == null) prevCtrl = new ushort[size];
            System.Array.Copy(ctrl, prevCtrl, System.Math.Min(size, ctrl.Length));
            int maxState = 0;
            foreach (int s in Hoi4Regions.States) maxState = System.Math.Max(maxState, s);
            if (prevInfra == null || prevInfra.Length <= maxState) prevInfra = new int[maxState + 1];
            foreach (int s in Hoi4Regions.States) prevInfra[s] = Hoi4Buildings.Level(s, "infrastructure");
        }

        /// <summary>The flow a source starts with: the capital's, a hub's or a naval base's, plus the rail bonus.</summary>
        static FP Start(Hoi4Railways.Hub hub, ushort province) =>
            hub.IsCapital ? CapitalInitial + BonusPerRailLevel * FP.FromInt(Hoi4Railways.RailLevel(province))
            : (hub.IsPort ? NavalInitial : NodeInitial) + BonusPerRailLevel * FP.FromInt(hub.Level);

        /// <summary>Best remaining flow from the source to every province its country controls. Flow only falls (every
        /// step costs at least 0.5 x 0.7 - 0.2 > 0), so taking the province with the most flow left first is exact.</summary>
        static void Spread(GameState gameState, ushort[] ctrl, ushort source, ushort country, FP start, FP starting, FP added)
        {
            currentStamp++;
            heap.Clear();
            best[source] = start.RawValue;
            hops[source] = 0;
            stamp[source] = currentStamp;
            Push(start.RawValue, source);
            while (heap.Count > 0)
            {
                var (flowRaw, u) = Pop();
                if (settled[u] == currentStamp || flowRaw != best[u]) continue; // settled, or a stale entry
                settled[u] = currentStamp;
                int d = hops[u];
                Offer(u, FP.FromRaw(flowRaw), source);
                FP infra = FP.FromInt(System.Math.Min(MaxInfra, Hoi4Buildings.Level(Hoi4Regions.State(u), "infrastructure")));
                FP keep = FP.One - InfraReduction * infra / MaxInfra;
                FP stepBase = starting + added * falloff[System.Math.Min(d + 1, falloff.Length - 1)]; // the step to d + 1
                for (int i = off[u]; i < off[u + 1]; i++)
                {
                    ushort v = nbr[i];
                    if (v >= ctrl.Length || ctrl[v] != country || settled[v] == currentStamp) continue;
                    FP pen = (stepBase + Hoi4CombatTerrain.SupplyFlowPenalty(gameState, v)) * keep;
                    if (Hoi4CombatTerrain.River(gameState, u, v) > 0) pen += RiverPenalty;
                    pen *= PenaltyFit;
                    FP nf = FP.FromRaw(flowRaw) - pen;
                    if (nf < Threshold) continue;
                    if (stamp[v] != currentStamp || nf.RawValue > best[v]
                        || (nf.RawValue == best[v] && hops[v] > d + 1))
                    {
                        stamp[v] = currentStamp;
                        best[v] = nf.RawValue;
                        hops[v] = d + 1;
                        Push(nf.RawValue, v);
                    }
                }
            }
        }

        /// <summary>Keep the source among the province's best Sources (flow descending, ties to the lower province id).</summary>
        static void Offer(ushort province, FP flow, ushort source)
        {
            int b = province * Sources;
            int at = Sources;
            for (int k = 0; k < Sources; k++)
            {
                ushort s = topSource[b + k];
                if (s == 0 || flow > topFlow[b + k] || (flow == topFlow[b + k] && source < s)) { at = k; break; }
            }
            if (at == Sources) return;
            for (int k = Sources - 1; k > at; k--)
            {
                topFlow[b + k] = topFlow[b + k - 1];
                topSource[b + k] = topSource[b + k - 1];
            }
            topFlow[b + at] = flow;
            topSource[b + at] = source;
        }

        // max-heap on flow, ties to the lower province id
        static bool Before((long flow, ushort p) a, (long flow, ushort p) b) => a.flow > b.flow || (a.flow == b.flow && a.p < b.p);

        static void Push(long flow, ushort p)
        {
            heap.Add((flow, p));
            int i = heap.Count - 1;
            while (i > 0)
            {
                int parent = (i - 1) / 2;
                if (!Before(heap[i], heap[parent])) break;
                (heap[i], heap[parent]) = (heap[parent], heap[i]);
                i = parent;
            }
        }

        static (long, ushort) Pop()
        {
            var top = heap[0];
            heap[0] = heap[heap.Count - 1];
            heap.RemoveAt(heap.Count - 1);
            int i = 0;
            while (true)
            {
                int l = 2 * i + 1, r = l + 1, m = i;
                if (l < heap.Count && Before(heap[l], heap[m])) m = l;
                if (r < heap.Count && Before(heap[r], heap[m])) m = r;
                if (m == i) break;
                (heap[i], heap[m]) = (heap[m], heap[i]);
                i = m;
            }
            return top;
        }

        static long PoolKey(int state, ushort controller) => ((long)state << 16) | controller;

        static void RecomputePools(GameState gameState, ushort[] ctrl)
        {
            statePool.Clear();
            var held = new Dictionary<ushort, int>();
            var raw = new Dictionary<ushort, FP>(); // this state's controllers -> unrounded share
            foreach (int state in Hoi4Regions.States)
            {
                raw.Clear();
                if (Hoi4Regions.IsImpassableState(state)) continue;
                var info = Hoi4StateData.Get(state);
                var provs = Hoi4Regions.ProvincesOf(state);
                if (info == null || provs.Count == 0) continue;
                FP shared = InfraToSupply * FP.FromInt(Hoi4Buildings.Level(state, "infrastructure"))
                            + PerMillionPeople * FP.FromInt(info.Manpower) / 1000000
                            + LocalMult * (FP.FromDouble(info.LocalSupplies) + Hoi4.Scripts.Hoi4Script.StateModifier(state, "local_supplies"));
                held.Clear();
                foreach (ushort p in provs)
                {
                    ushort c = p < ctrl.Length ? ctrl[p] : (ushort)0;
                    if (c == 0) continue;
                    held.TryGetValue(c, out int n);
                    held[c] = n + 1;
                }
                FP total = shared;
                foreach (var kv in held)
                    Add(raw, kv.Key, shared * kv.Value / provs.Count);
                foreach (var vp in info.VictoryPoints)
                {
                    FP v = VpBase + VpPerPoint * FP.FromInt(vp.Value);
                    total += v;
                    ushort c = vp.Key >= 0 && vp.Key < ctrl.Length ? ctrl[vp.Key] : (ushort)0;
                    if (c != 0) Add(raw, c, v);
                }
                // HOI4 rounds the state's supply to 0.1; a split state's shares are scaled from the rounded total (a
                // small share rounded on its own would vanish)
                if (total <= FP.Zero) continue;
                FP scale = FP.Round(total * 10) / 10 / total;
                foreach (var kv in raw) statePool[PoolKey(state, kv.Key)] = kv.Value * scale;
            }
        }

        static void Add(Dictionary<ushort, FP> d, ushort key, FP v)
        {
            d.TryGetValue(key, out FP have);
            d[key] = have + v;
        }

        // allocation scratch
        sealed class Slot { public ushort Unit, Country, Province; public int State; public FP Need, FromState, FromHubs; }
        static readonly List<Slot> slots = new List<Slot>();
        static readonly Dictionary<long, List<Slot>> byPool = new Dictionary<long, List<Slot>>();
        static readonly Dictionary<ushort, List<Slot>> byProvince = new Dictionary<ushort, List<Slot>>();

        static void Allocate(GameState gameState, Hoi4Divisions divisions, ushort[] ctrl)
        {
            slots.Clear();
            byPool.Clear();
            byProvince.Clear();
            var units = gameState.Units;
            var ids = new List<ushort>(divisions.All.Keys);
            ids.Sort();
            foreach (ushort id in ids)
            {
                var d = divisions.All[id];
                if (!units.HasUnit(id)) continue;
                var u = units.GetUnit(id);
                ushort p = u.provinceID;
                if (p >= size || Hoi4Regions.IsWater(p) || ctrl[p] != u.countryID) continue; // at sea / not its ground: keeps its ratio
                var s = new Slot { Unit = id, Country = u.countryID, Province = p, State = Hoi4Regions.State(p),
                                   // its commanders' supply_consumption_factor (logistics skill, Logistics Wizard)
                                   Need = FP.Max(MinNeed, d.SupplyUse) * Hoi4.Weather.Hoi4Weather.ConsumptionFactor(p)
                                          * Hoi4.Units.Hoi4CommanderEffects.Factor(Hoi4.Units.Hoi4CommanderEffects.For(id).SupplyConsumption) };
                slots.Add(s);
                long key = PoolKey(s.State, s.Country);
                if (!byPool.TryGetValue(key, out var list)) byPool[key] = list = new List<Slot>();
                list.Add(s);
                if (!byProvince.TryGetValue(p, out var pl)) byProvince[p] = pl = new List<Slot>();
                pl.Add(s);
            }

            // 1. state pools, evenly: the smallest needs are filled first, the rest share what is left
            var sorted = new List<Slot>();
            var poolKeys = new List<long>(byPool.Keys);
            poolKeys.Sort();
            foreach (long key in poolKeys)
            {
                FP pool = statePool.TryGetValue(key, out FP v) ? v : FP.Zero;
                sorted.Clear();
                sorted.AddRange(byPool[key]);
                sorted.Sort((a, b) => a.Need != b.Need ? a.Need.CompareTo(b.Need) : a.Unit.CompareTo(b.Unit));
                for (int i = 0; i < sorted.Count && pool > FP.Zero; i++)
                {
                    FP share = pool / (sorted.Count - i);
                    if (sorted[i].Need <= share)
                    {
                        sorted[i].FromState = sorted[i].Need;
                        pool -= sorted[i].Need;
                    }
                    else
                    {
                        for (int j = i; j < sorted.Count; j++) sorted[j].FromState = share;
                        pool = FP.Zero;
                    }
                }
            }

            // 2. hub supply: each province draws its remaining need, split over its sources by flow
            sourceDraw.Clear();
            var provKeys = new List<ushort>(byProvince.Keys);
            provKeys.Sort();
            var take = new Dictionary<ushort, FP>(); // province -> what it takes before the throughput caps
            foreach (ushort p in provKeys)
            {
                FP want = FP.Zero;
                foreach (var s in byProvince[p]) want += s.Need - s.FromState;
                FP raw = hubSupply[p], avail = raw * Hoi4.Weather.Hoi4Weather.SupplyFactor(p); // weather cuts what flows in
                if (want <= FP.Zero || avail <= FP.Zero) continue;
                FP t = FP.Min(want, avail);
                take[p] = t;
                for (int k = 0; k < Sources; k++)
                {
                    ushort src = topSource[p * Sources + k];
                    if (src == 0) break;
                    sourceDraw.TryGetValue(src, out FP have);
                    sourceDraw[src] = have + t * topFlow[p * Sources + k] / raw;
                }
            }
            foreach (ushort p in provKeys)
            {
                if (!take.TryGetValue(p, out FP t)) continue;
                FP raw = hubSupply[p], got = FP.Zero;
                for (int k = 0; k < Sources; k++)
                {
                    ushort src = topSource[p * Sources + k];
                    if (src == 0) break;
                    FP part = t * topFlow[p * Sources + k] / raw;
                    FP drawn = sourceDraw[src];
                    FP cap = capacity.TryGetValue(src, out FP c) ? c : FP.Zero;
                    cap *= Hoi4.Navy.Hoi4Navy.SupplyFactor(src); // by sea: the share its convoys carry
                    got += drawn > cap && drawn > FP.Zero ? part * cap / drawn : part;
                }
                FP want = FP.Zero;
                foreach (var s in byProvince[p]) want += s.Need - s.FromState;
                foreach (var s in byProvince[p]) s.FromHubs = got * (s.Need - s.FromState) / want;
            }

            // 3. ratios
            byCountry.Clear();
            AttritionLosses = 0;
            var atWar = new Dictionary<ushort, bool>();
            foreach (var s in slots)
            {
                FP got = s.FromState + s.FromHubs;
                FP goal = got + FullTolerance >= s.Need ? FP.One : got / s.Need; // fixed-point shares round a hair short
                target[s.Unit] = goal;
                FP now = ratio.TryGetValue(s.Unit, out FP r) ? r : goal; // a new division starts at what it gets
                now = goal < now ? FP.Max(goal, now - FP.Max(RatioDropMin, (now - goal) * RatioDropShare))
                                 : FP.Min(goal, now + RatioGainPerDay);
                ratio[s.Unit] = now;
                lowDays.TryGetValue(s.Unit, out int low);
                lowDays[s.Unit] = now < LowSupply ? System.Math.Min(MaxOutOfSupplyDays, low + 1) : System.Math.Max(0, low - 1);
                if (!atWar.TryGetValue(s.Country, out bool war))
                    atWar[s.Country] = war = gameState.Diplomacy != null && gameState.Diplomacy.GetEnemies(s.Country).Count > 0;
                // weather attrition at war only; an exercise's (TRAINING_ATTRITION) always, on the same scale
                // its commanders' winter_attrition_factor on the cold's share (Winter Specialist -50%)
                FP weather = war ? Hoi4.Weather.Hoi4Weather.Attrition(s.Province)
                                   + Hoi4.Weather.Hoi4Weather.WinterAttrition(s.Province) * Hoi4.Units.Hoi4CommanderEffects.For(s.Unit).WinterAttrition
                                 : FP.Zero;
                // on the move: the terrain's own attrition (00_terrain.txt: marsh 0.35, mountain 0.3, jungle 0.2, desert
                // 0.15), and every source x ATTRITION_WHILE_MOVING_FACTOR (1.2)
                bool moving = gameState.Units.MovementQueue.IsUnitMoving(s.Unit);
                FP env = FP.Max(FP.Zero, weather) + (moving ? TerrainAttrition(gameState, s.Province) : FP.Zero);
                Attrition(divisions.All[s.Unit], s.Country, now, env + Hoi4.Units.Hoi4Training.Attrition(s.Unit), moving);
                byCountry.TryGetValue(s.Country, out var cs);
                cs.Divisions++;
                cs.Need += s.Need;
                cs.FromState += s.FromState;
                cs.FromHubs += s.FromHubs;
                if (now >= FP.One) cs.Full++;
                if (now < FP.Half) cs.UnderHalf++;
                cs.RatioSum += now;
                byCountry[s.Country] = cs;
            }
            // forget divisions that are gone
            if (ratio.Count > divisions.All.Count)
            {
                var gone = new List<ushort>();
                foreach (ushort id in ratio.Keys) if (!divisions.All.ContainsKey(id)) gone.Add(id);
                foreach (ushort id in gone) { ratio.Remove(id); target.Remove(id); lowDays.Remove(id); attritionOf.Remove(id); }
            }
        }

        /// <summary>Below SUPPLY_THRESHOLD_FOR_ARMY_ATTRITION (35%) a division loses equipment every day: attrition
        /// grows to AttritionLossPerDay (0.15%, measured) at no supply, scaled by 1 - reliability against an average
        /// division's 0.8.
        /// Weighted by the 30-day ramp like the other effects. Weather attrition (Hoi4Weather.Attrition, at war only:
        /// mud 0.7, cold, heat) adds to it on the same scale: low supply's full attrition is OUT_OF_SUPPLY_ATTRITION
        /// (0.2). Strength falls to what the equipment left allows.</summary>
        static readonly FP MovingAttrition = FP.FromFraction(12, 10); // ATTRITION_WHILE_MOVING_FACTOR

        /// <summary>A province's terrain attrition, felt while moving through it (HOI4 00_terrain.txt).</summary>
        static FP TerrainAttrition(GameState gameState, ushort province)
        {
            switch (Hoi4.Map.Hoi4CombatTerrain.TerrainKey(gameState, province))
            {
                case "marsh": return FP.FromFraction(35, 100);
                case "mountain": return FP.FromFraction(3, 10);
                case "jungle": return FP.FromFraction(2, 10);
                case "desert": return FP.FromFraction(15, 100);
                default: return FP.Zero;
            }
        }

        static void Attrition(Hoi4Division d, ushort country, FP now, FP weather, bool moving)
        {
            if (d.Need == null || d.Have == null) { attritionOf.Remove(d.UnitId); return; }
            FP severity = FP.Zero;
            if (now < AttritionThreshold)
            {
                FP ramp = lowDays.TryGetValue(d.UnitId, out int days)
                    ? FP.FromInt(System.Math.Min(days, MaxOutOfSupplyDays)) / MaxOutOfSupplyDays : FP.Zero;
                severity = (AttritionThreshold - now) / AttritionThreshold * ramp; // 0..1 of the max attrition
            }
            severity += weather / OutOfSupplyAttrition; // the same scale: 0.2 attrition = 1
            if (moving) severity *= MovingAttrition;
            // what the counters and the division list show (the skull): without the exercise's share, read live
            FP shown = severity * OutOfSupplyAttrition - Hoi4.Units.Hoi4Training.Attrition(d.UnitId);
            if (shown > FP.Zero)
            {
                if (!attritionOf.ContainsKey(d.UnitId)) AttritionVersion++;
                attritionOf[d.UnitId] = shown;
            }
            else if (attritionOf.Remove(d.UnitId)) AttritionVersion++;
            if (severity <= FP.Zero) return;
            // reliability scales it around an average division's (0.8): HOI4 scales attrition down by reliability
            FP loss = AttritionLossPerDay * severity * FP.Clamp(FP.One - d.Reliability, FP.Zero, FP.One) * 5;
            if (loss <= FP.Zero) return;
            for (int a = 0; a < d.Have.Length; a++)
            {
                FP lost = d.Have[a] * loss;
                d.Have[a] -= lost;
                Hoi4.Units.Hoi4Equipment.CountLoss(country, a, lost, true);
                if (d.Need[a] > FP.Zero) AttritionLosses += (lost / d.Need[a]).ToDouble() / d.Have.Length;
            }
            d.Strength = FP.Min(d.Strength, d.FullStrength);
        }

        // --- loading ------------------------------------------------------------------------------------

        static bool EnsureLoaded(GameState gameState)
        {
            if (loaded) return available;
            if (gameState.Adjacencies == null || !Hoi4Regions.Available || !Hoi4StateData.Available) return false;
            loaded = true;
            gameState.Adjacencies.GetCompactGraph(out int[] allOff, out ushort[] allNbr);
            size = allOff.Length - 1;
            var o = new int[size + 1];
            var n = new List<ushort>(allNbr.Length);
            for (int p = 0; p < size; p++)
            {
                o[p] = n.Count;
                if (p == 0 || Hoi4Regions.IsWater((ushort)p) || Hoi4Regions.IsImpassable((ushort)p)) continue;
                for (int i = allOff[p]; i < allOff[p + 1]; i++)
                {
                    ushort q = allNbr[i];
                    if (!Hoi4Regions.IsWater(q) && !Hoi4Regions.IsImpassable(q)) n.Add(q);
                }
            }
            o[size] = n.Count;
            off = o;
            nbr = n.ToArray();
            topFlow = new FP[size * Sources];
            topSource = new ushort[size * Sources];
            hubSupply = new FP[size];
            best = new long[size];
            hops = new int[size];
            stamp = new int[size];
            settled = new int[size];
            falloff = new FP[FalloffTenThousandths.Length + 1]; // falloff[d]: the step to distance d (d >= 1)
            falloff[0] = FP.FromFraction(FalloffTenThousandths[0], 10000);
            for (int i = 0; i < FalloffTenThousandths.Length; i++) falloff[i + 1] = FP.FromFraction(FalloffTenThousandths[i], 10000);
            ArchonLogger.Log($"Hoi4Supply: land graph of {size} provinces, {nbr.Length} links", "map_initialization");
            return available = true;
        }
    }
}
