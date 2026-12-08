using System.Collections.Generic;
using Core;
using Hoi4.Map;
using Hoi4.SaveLoad;
using FP = Core.Data.FixedPoint64;

namespace Hoi4.Units
{
    /// <summary>
    /// GAME: HOI4's strategic redeployment, divisions moving by rail. A division is flagged (the player's B, or a
    /// march of AutoMinPath provinces or more through friendly land: Hoi4BattlePlans.OrderMove) and its next march
    /// goes by rail:
    /// - Path: the pathfinder's PreferRoads flag (Hoi4MovementRules): each step costs the hours it takes at the
    ///   strategic speed below, so the route bends onto railways (real HOI4 recordings: 70% of a redeployment's
    ///   route on rails against 20% for the shortest path, 1.1 times its length).
    /// - Speed (Hoi4Movement.LegHours): STRATEGIC_SPEED_RAIL_BASE 10 + STRATEGIC_SPEED_RAIL_MAX 25 x level / 5 km/h
    ///   on a railway between the two provinces, else STRATEGIC_SPEED_INFRA_BASE 5 + STRATEGIC_SPEED_INFRA_MAX 10 x
    ///   infrastructure / 5. Terrain, rivers, weather and supply don't slow it. Measured in a real 1936-41 game:
    ///   rail levels 1-3 16, 18, 21.5 km/h (the 1936 levels: many were raised later), off rail infrastructure 2-4
    ///   7.5, 12, 13.8.
    /// - Organisation (Hoi4Combat): drops at once to STRATEGIC_REDEPLOY_ORG_RATIO 0.1 of what it was when the march
    ///   starts and stays there, neither recovering nor lost to marching, until it arrives (the real game's
    ///   division blocks: 0.10 of the day before, flat for the trip, back to full in about 10 days).
    /// - Before a step into a province held by an enemy, with enemy divisions or under attack, it gets off the
    ///   train and walks on (HOI4 switches to normal movement there); before a step to sea it gets off and sails
    ///   (naval transfer); a march with a sea leg is never made a rail march automatically.
    /// - Arrived (not moving any more): the flag goes.
    /// State changes only through SetRedeploymentCommand, the plans' marches and the hourly step: simulation, the
    /// same on every client. Counters and the unit list show the rail icon while it redeploys.
    /// </summary>
    public static class Hoi4Redeployment
    {
        static readonly FP RailBase = FP.FromInt(10), RailPerLevel = FP.FromInt(5);    // STRATEGIC_SPEED_RAIL_BASE, _MAX / 5
        static readonly FP InfraBase = FP.FromInt(5), InfraPerLevel = FP.FromInt(2);   // STRATEGIC_SPEED_INFRA_BASE, _MAX / 5
        static readonly FP OrgRatio = FP.FromFraction(1, 10);                          // STRATEGIC_REDEPLOY_ORG_RATIO
        static readonly FP WalkKmh = FP.FromInt(4);                                     // path cost unit: an infantry march's hour
        /// <summary>FRONT_MIN_PATH_TO_REDEPLOY: a plan's march this many provinces long goes by rail.</summary>
        public const int AutoMinPath = 8;

        static readonly HashSet<ushort> flagged = new HashSet<ushort>();  // its next (or current) march goes by rail
        static readonly HashSet<ushort> under = new HashSet<ushort>();    // on the train: organisation dropped, held
        /// <summary>The divisions on a train (read only: Hoi4Recorder).</summary>
        public static IReadOnlyCollection<ushort> Redeploying => under;

        /// <summary>Bumped when a division gets on or off a train or is flagged (presentation: buttons, icons).</summary>
        public static int Version { get; private set; }

        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.SubsystemRegistration)]
        static void Reset() { flagged.Clear(); under.Clear(); Version = 0; }

        /// <summary>Section "redeployment": the divisions flagged for rail and those on a train now.</summary>
        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.AfterSceneLoad)]
        static void RegisterSave()
        {
            if (!Hoi4.Hoi4Scenes.Active) return;
            Hoi4.SaveLoad.Hoi4Saves.Register("redeployment", 1,
                w => { w.WriteIds(flagged); w.WriteIds(under); },
                (r, version) => { flagged.Clear(); under.Clear(); r.ReadIds(flagged); r.ReadIds(under); Version++; },
                missing: () => { flagged.Clear(); under.Clear(); Version++; });
        }

        /// <summary>Flagged: its march goes (or its next march will go) by rail.</summary>
        public static bool IsFlagged(ushort unitId) => flagged.Contains(unitId);

        /// <summary>On the train: moving by strategic redeployment now.</summary>
        public static bool IsRedeploying(ushort unitId) => under.Contains(unitId);

        /// <summary>The share of its maximum organisation a division may have: none above what it has while on a train.</summary>
        public static bool HoldsOrganisation(ushort unitId) => under.Contains(unitId);

        /// <summary>Strategic speed between two neighbouring land provinces, km/h.</summary>
        public static FP SpeedKmh(ushort from, ushort to)
        {
            int rail = Hoi4.Supply.Hoi4Railways.RailLevel(from, to);
            if (rail > 0) return RailBase + RailPerLevel * rail;
            int state = Hoi4Regions.State(to);
            int infra = state > 0 ? Hoi4.Construction.Hoi4Buildings.Level(state, "infrastructure") : 0;
            return InfraBase + InfraPerLevel * infra;
        }

        /// <summary>Hours for a division on a train from one province into the next; 0 when the distance is unknown.</summary>
        public static int LegHours(ushort from, ushort to)
        {
            if (!Hoi4Movement.TryDistanceKm(from, to, out FP km)) return 0;
            return System.Math.Max(1, FP.Ceiling(km / SpeedKmh(from, to)).ToInt());
        }

        /// <summary>A rail path's step cost (PreferRoads): the hours by train, in infantry-march hours.</summary>
        /// <summary>The cheapest a rail step can ever cost (PathCost at the top speed: the highest railway or
        /// infrastructure level), for the path heuristic's lower bound.</summary>
        public static FP MinPathCost(ushort from, ushort to)
        {
            FP km = Hoi4Movement.TryDistanceKm(from, to, out FP d) ? d : FP.FromInt(40);
            FP top = FP.Max(RailBase + RailPerLevel * Hoi4.Supply.Hoi4Railways.MaxLevel,
                            InfraBase + InfraPerLevel * Hoi4.Construction.Hoi4Construction.MaxInfrastructure);
            return km / top * WalkKmh / FP.FromInt(40);
        }

        public static FP PathCost(ushort from, ushort to)
        {
            FP km = Hoi4Movement.TryDistanceKm(from, to, out FP d) ? d : FP.FromInt(40);
            return km / SpeedKmh(from, to) * WalkKmh / FP.FromInt(40); // a 40 km plains step on foot costs about 1
        }

        /// <summary>A path search's options for a march by rail (or on foot) of the country's division.</summary>
        public static Core.Systems.PathOptions Options(ushort country, bool rail)
        {
            var options = Core.Systems.PathOptions.Default;
            options.Context = Core.Systems.PathContext.Create(country, 0);
            if (rail) options.Context.Flags |= Core.Systems.PathContextFlags.PreferRoads;
            return options;
        }

        /// <summary>The path goes to sea (a naval transfer): not a march by rail. A recording had 939 of 5,831 rail
        /// trips sailing on at a tenth of their organisation, a median 43 days (New Zealand's divisions to Europe).</summary>
        public static bool CrossesSea(List<ushort> path)
        {
            foreach (ushort p in path) if (Hoi4Regions.IsWater(p)) return true;
            return false;
        }

        /// <summary>Flag a division for rail (its march, now or next); simulation (plans, commands).</summary>
        public static void Flag(ushort unitId)
        {
            if (flagged.Add(unitId)) Version++;
        }

        /// <summary>SetRedeploymentCommand: flag the divisions for rail, or take them off it. A division on the march
        /// is re-routed from where it stands to where it was going, by rail or on foot.</summary>
        public static void Set(GameState gameState, List<ushort> unitIds, bool on)
        {
            var units = gameState.Units;
            var queue = units.MovementQueue;
            var unitTypes = StarterKit.Initializer.Instance?.UnitSystem;
            ushort country = 0;
            int changed = 0, rerouted = 0;
            foreach (ushort u in unitIds)
            {
                if (!units.HasUnit(u)) continue;
                var unit = units.GetUnit(u);
                country = unit.countryID;
                if (on ? !flagged.Add(u) : !flagged.Remove(u)) continue;
                changed++;
                if (!on) under.Remove(u);
                if (!queue.IsUnitMoving(u) || Hoi4Combat.IsFighting(u) || Hoi4Combat.IsRetreating(u)) continue;
                ushort goal = queue.GetFinalDestination(u);
                if (goal == 0 || goal == unit.provinceID || gameState.Pathfinding == null || !gameState.Pathfinding.IsInitialized) continue;
                var path = gameState.Pathfinding.FindPathWithOptions(unit.provinceID, goal, Options(country, on)).Path;
                if (path == null || path.Count < 2) continue;
                queue.CancelMovement(u);
                queue.StartMovement(u, path[1], unitTypes?.GetUnitType(unit.unitTypeID)?.Speed ?? 3, new List<ushort>(path));
                rerouted++;
            }
            if (changed == 0) return;
            Version++;
            Core.Recording.SessionRecorder.Note("redeploy", on ? "on" : "off", country, 0, 0, 0,
                $"{changed} of {unitIds.Count} divisions, {rerouted} re-routed");
            Hoi4UnitCounters.Instance?.MarkDirty();
        }

        /// <summary>Hourly, after the moves: flagged divisions that started marching get on the train (organisation
        /// down to a tenth); before a step into contested land they get off and walk; arrived, the flag goes.
        /// Divisions in id order.</summary>
        public static void SimulateHour(GameState gameState)
        {
            if (flagged.Count == 0) return;
            var units = gameState.Units;
            var queue = units.MovementQueue;
            var divisions = Hoi4Divisions.Instance;
            var ids = new List<ushort>(flagged);
            ids.Sort();
            int before = Version;
            foreach (ushort u in ids)
            {
                if (!units.HasUnit(u)) { flagged.Remove(u); under.Remove(u); Version++; continue; }
                bool moving = queue.IsUnitMoving(u);
                if (!moving)
                {
                    if (under.Remove(u)) // arrived
                    {
                        flagged.Remove(u);
                        Version++;
                    }
                    continue;
                }
                var unit = units.GetUnit(u);
                ushort next = queue.TryGetMovementState(u, out var st) ? st.destinationProvinceID : (ushort)0;
                bool toSea = next != 0 && Hoi4Regions.IsWater(next);
                if (toSea || Hoi4Combat.IsFighting(u) || Hoi4Combat.IsRetreating(u) || Contested(gameState, unit.countryID, next))
                {
                    flagged.Remove(u);
                    under.Remove(u);
                    Version++;
                    Core.Recording.SessionRecorder.Note("redeploy", toSea ? "ship" : "walk", unit.countryID, u, unit.provinceID, next,
                        toSea ? "off the train: boards a ship" : "off the train before contested land");
                    continue;
                }
                if (under.Add(u))
                {
                    var d = divisions?.Get(u);
                    if (d != null) d.Organisation = d.Organisation * OrgRatio; // at once (real HOI4: 0.10 of the day before)
                    Version++;
                }
            }
            if (Version != before) Hoi4UnitCounters.Instance?.MarkDirty();
        }

        /// <summary>A province a train doesn't enter: held by a country at war with ours, with an enemy division in it,
        /// or under attack.</summary>
        public static bool Contested(GameState gameState, ushort country, ushort province)
        {
            if (province == 0 || Hoi4Regions.IsWater(province)) return false;
            var diplomacy = gameState.Diplomacy;
            ushort holder = Hoi4Occupation.ControllerOf(gameState, province);
            if (holder != 0 && holder != country && diplomacy.IsAtWar(country, holder)) return true;
            foreach (ushort e in gameState.Units.GetUnitsInProvince(province))
            {
                ushort c = gameState.Units.GetUnit(e).countryID;
                if (c != country && diplomacy.IsAtWar(country, c)) return true;
            }
            foreach (var b in Hoi4Combat.Battles) if (b.To == province) return true;
            return false;
        }
    }
}
