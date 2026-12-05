using System.Collections.Generic;
using System.IO;
using Core;
using Core.Modding;
using Hoi4.Map;
using FP = Core.Data.FixedPoint64;

namespace Hoi4.Units
{
    /// <summary>
    /// GAME: how long a division takes to move into the next province (the engine's UnitMovementQueue.LegTicks,
    /// ticks are hours). HOI4: the distance between the province centres (map px x MAP_SCALE_PIXEL_TO_KM 7.114)
    /// times the destination's terrain movement_cost, over the division's speed (its slowest battalion, km/h)
    /// with its modifiers, each a factor: the division's own movement modifier in the destination's terrain
    /// (light tanks -40% in forest), a river between the provinces (RIVER_CROSSING_SPEED_PENALTY -25% small, -50%
    /// large, plus its river movement modifier: engineers +25%) and the destination state's infrastructure (-5%
    /// per level below 5, INFRASTRUCTURE_MOVEMENT_SPEED_IMPACT) and, moving into enemy land below 30% organisation,
    /// down to -80% at none (LOW_ORG_FOR_ATTACK, ZERO_ORG_MOVEMENT_MODIFIER). Checked against daily division snapshots of a real
    /// 1936 game: infantry marching unopposed covers about 4 km of distance x cost an hour.
    /// At least an hour; at most MaxSpeedFactor slower than the base (modifiers never stop a division).
    /// At sea (naval transfer between ports, Hoi4MovementRules): every leg into or out of a sea province takes its
    /// distance at SeaSpeedKmh, whatever the division: NAVAL_TRANSFER_BASE_SPEED 6, in the navy's speed unit, which
    /// moves a ship twice as far as a land unit's (NAVAL_SPEED_MODIFIER 0.1 against LAND_SPEED_MODIFIER 0.05), so 12
    /// of our km/h. Our reading of the defines, not measured in HOI4. Distances run between the sea provinces'
    /// centres and the ports' spots (Hoi4Ports).
    /// Centres come from map/hoi4_province_centres.csv (Tools/hoi4_convert.py); without it, or for a unit that
    /// isn't a division, the caller's time stands.
    /// </summary>
    public static class Hoi4Movement
    {
        const string CentresFile = "map/hoi4_province_centres.csv";
        static readonly FP KmPerPixel = FP.FromFraction(7114, 1000);            // MAP_SCALE_PIXEL_TO_KM
        static readonly FP SmallRiver = FP.FromFraction(-25, 100);              // RIVER_CROSSING_SPEED_PENALTY
        static readonly FP LargeRiver = FP.FromFraction(-50, 100);              // RIVER_CROSSING_SPEED_PENALTY_LARGE
        static readonly FP InfrastructurePerLevel = FP.FromFraction(-5, 100);   // INFRASTRUCTURE_MOVEMENT_SPEED_IMPACT
        static readonly FP MinFactor = FP.FromFraction(1, 10);                  // speed never below 10% of the base
        static readonly FP LowOrgForAttack = FP.FromFraction(3, 10);            // LOW_ORG_FOR_ATTACK
        static readonly FP ZeroOrgMovement = FP.FromFraction(-8, 10);           // ZERO_ORG_MOVEMENT_MODIFIER
        static readonly FP SeaSpeedKmh = FP.FromInt(12);                        // NAVAL_TRANSFER_BASE_SPEED 6 x 0.1 / 0.05

        static readonly Dictionary<ushort, (int x, int y)> centres = new Dictionary<ushort, (int, int)>();
        static bool loaded;

        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetCache()
        {
            loaded = false;
            centres.Clear();
        }

        /// <summary>Hours for the division to move from one province into the next; 0 when unknown.</summary>
        public static int LegHours(GameState gameState, ushort unitId, ushort from, ushort to)
        {
            var division = Hoi4Divisions.Instance?.Get(unitId);
            if (division == null) return 0;
            if (Hoi4Regions.IsWater(from) && !Hoi4Regions.IsWater(to) && Hoi4.Navy.Hoi4Navy.Instance != null)
            {
                int landing = Hoi4.Navy.Hoi4Navy.Instance.LandingHours(unitId, from, to); // a naval invasion's step ashore
                if (landing > 0) return landing;
            }
            if (Hoi4Regions.IsWater(from) || Hoi4Regions.IsWater(to))
            {
                if (!Hoi4.Supply.Hoi4Ports.TryGetPoint(from, out int ax, out int ay) || !Hoi4.Supply.Hoi4Ports.TryGetPoint(to, out int bx, out int by))
                    return 0;
                long sx = bx - ax, sy = by - ay; // tenths of a map px
                FP seaKm = FP.Sqrt(FP.FromInt((int)System.Math.Min(int.MaxValue, (sx * sx + sy * sy) / 100))) * KmPerPixel;
                return System.Math.Max(1, FP.Ceiling(seaKm / SeaSpeedKmh).ToInt());
            }
            if (!TryDistanceKm(from, to, out FP km)) return 0;
            // by rail (strategic redeployment): its own speed, not into contested land (it walks that step)
            if (Hoi4Redeployment.IsFlagged(unitId) && gameState.Units.HasUnit(unitId)
                && !Hoi4Redeployment.Contested(gameState, gameState.Units.GetUnit(unitId).countryID, to))
                return Hoi4Redeployment.LegHours(from, to);
            string terrain = Hoi4CombatTerrain.TerrainKey(gameState, to);
            FP speed = division.SpeedKmh > FP.Zero ? division.SpeedKmh : FP.FromInt(4);
            FP factor = FP.Max(MinFactor, FP.One + division.TerrainModifier(terrain).Movement);
            int river = Hoi4CombatTerrain.River(gameState, from, to);
            if (river > 0)
                factor *= FP.Max(MinFactor, FP.One + (river == 2 ? LargeRiver : SmallRiver) + division.TerrainModifier("river").Movement);
            int state = Hoi4Regions.State(to);
            if (state > 0)
            {
                int missing = Hoi4.Construction.Hoi4Construction.MaxInfrastructure - Hoi4.Construction.Hoi4Buildings.Level(state, "infrastructure");
                if (missing > 0) factor *= FP.Max(MinFactor, FP.One + InfrastructurePerLevel * missing);
            }
            // Into enemy land with little organisation left: slower, down to -80% at none (below 30%)
            ushort mover = gameState.Units.HasUnit(unitId) ? gameState.Units.GetUnit(unitId).countryID : (ushort)0;
            ushort holder = Hoi4Occupation.ControllerOf(gameState, to);
            if (mover != 0 && holder != 0 && holder != mover && gameState.Diplomacy.IsAtWar(mover, holder) && division.MaxOrganisation > FP.Zero)
            {
                FP share = division.Organisation / division.MaxOrganisation;
                if (share < LowOrgForAttack)
                    factor *= FP.Max(MinFactor, FP.One + ZeroOrgMovement * (FP.One - share / LowOrgForAttack));
            }
            factor *= Hoi4.Supply.Hoi4Supply.SpeedFactor(unitId); // low supply: down to -80%
            factor *= Hoi4.Weather.Hoi4Weather.SpeedFactor(to);   // into mud or snow: down to -70%
            factor = FP.Max(MinFactor, factor);
            FP hours = km * Hoi4CombatTerrain.MovementCost(gameState, to) / (speed * factor);
            return System.Math.Max(1, FP.Ceiling(hours).ToInt());
        }

        /// <summary>A land province's centre, map px (y down).</summary>
        public static bool TryGetCentre(ushort province, out int x, out int y)
        {
            Load();
            bool ok = centres.TryGetValue(province, out var c);
            x = c.x; y = c.y;
            return ok;
        }

        /// <summary>Km between two provinces' centres.</summary>
        public static bool TryDistanceKm(ushort a, ushort b, out FP km)
        {
            Load();
            km = FP.Zero;
            if (!centres.TryGetValue(a, out var p) || !centres.TryGetValue(b, out var q)) return false;
            long dx = q.x - p.x, dy = q.y - p.y;
            km = FP.Sqrt(FP.FromInt((int)(dx * dx + dy * dy))) * KmPerPixel;
            return true;
        }

        static void Load()
        {
            if (loaded || !DataFileResolver.IsInitialized) return;
            loaded = true;
            string path = DataFileResolver.Resolve(CentresFile);
            if (!File.Exists(path))
            {
                ArchonLogger.LogWarning($"Hoi4Movement: no {CentresFile}; divisions move at the unit type's speed (rerun Tools/hoi4_convert.py)", "game_units");
                return;
            }
            foreach (string line in File.ReadLines(path))
            {
                string[] f = line.Split(';');
                if (f.Length < 3 || !ushort.TryParse(f[0], out ushort id) || !int.TryParse(f[1], out int x) || !int.TryParse(f[2], out int y)) continue;
                centres[id] = (x, y);
            }
            ArchonLogger.Log($"Hoi4Movement: {centres.Count} province centres", "game_units");
        }
    }
}
