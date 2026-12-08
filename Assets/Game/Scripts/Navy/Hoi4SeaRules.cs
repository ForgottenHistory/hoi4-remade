using Core;
using Core.Data;
using Core.Systems;
using Hoi4.Map;
using Hoi4.Supply;
using FP = Core.Data.FixedPoint64;

namespace Hoi4.Navy
{
    /// <summary>
    /// GAME: where task forces may sail and how far apart places are at sea (Docs/navy.md, phase 3).
    ///
    /// Pathing (IMovementCostCalculator, given per call through PathOptions): water provinces, and a friendly naval
    /// base, entered and left only through the sea province its base opens on (Hoi4Ports.Sea). A friendly base: one
    /// the country controls, or an ally's or a country's that gives it military access (HOI4: docking rights come with
    /// alliance and access). The cost of a step is the distance between the two points (a water province's centre, a
    /// base's spot), so paths are the shortest by distance; the heuristic, the straight distance, never overestimates.
    /// The canals (Suez, Kiel, Panama: HOI4 adjacencies.csv, map/adjacencies.csv type "canal") are links of the
    /// province adjacency; who may sail through them (HOI4: the canal province's controller and who it lets) is not
    /// ruled yet.
    ///
    /// Range (HOI4: a ship's naval_range is how far it can go from the nearest friendly naval base): in map px, the
    /// stat x NAVAL_RANGE_TO_INGAME_DISTANCE 0.12 (our reading: HOI4's in-game distance is the map pixel, so 1,000 km of
    /// range reach about 120 px, 854 km). The distance to a base is the way by sea (Hoi4Ports.SailingDistanceFrom).
    /// </summary>
    public sealed class Hoi4SeaRules : IMovementCostCalculator
    {
        public static readonly FP KmPerPixel = FP.FromFraction(7114, 1000);   // MAP_SCALE_PIXEL_TO_KM
        public static readonly FP RangeToPixels = FP.FromFraction(12, 100);   // NAVAL_RANGE_TO_INGAME_DISTANCE

        readonly GameState gameState;

        public Hoi4SeaRules(GameState gameState) { this.gameState = gameState; }

        /// <summary>A naval base the country's ships may use: its own (controlled), an ally's, or one of a country
        /// that gives it military access.</summary>
        public bool FriendlyPort(ushort country, ushort province)
        {
            if (country == 0 || Hoi4Ports.Level(province) <= 0) return false;
            ushort holder = Hoi4.Units.Hoi4Occupation.ControllerOf(gameState, province);
            if (holder == country) return true;
            if (holder == 0) return false;
            var d = gameState.Diplomacy;
            return d != null && (d.AreAllied(country, holder) || d.HasMilitaryAccess(holder, country));
        }

        /// <summary>The water province a place is on: itself at sea, a coastal province's sea (0: neither).</summary>
        public static ushort SeaOf(ushort province) =>
            Hoi4Regions.IsWater(province) ? province : Hoi4Ports.Sea(province);

        /// <summary>Map px by sea from the place to the nearest friendly naval base, and that base; -1 with none on
        /// these waters. A friendly base itself is 0 away.</summary>
        public long DistanceToBase(ushort country, ushort province, out ushort basePort)
        {
            basePort = 0;
            if (FriendlyPort(country, province)) { basePort = province; return 0; }
            ushort sea = SeaOf(province);
            if (sea == 0) return -1;
            long best = -1;
            foreach (ushort port in Hoi4Ports.Ports) // sorted: ties go to the lower province
            {
                if (!FriendlyPort(country, port)) continue;
                long d = Hoi4Ports.SailingDistanceFrom(gameState, sea, port);
                if (d < 0 || (best >= 0 && d >= best)) continue;
                best = d; basePort = port;
            }
            return best;
        }

        /// <summary>Km between two places' points (a water province's centre, a naval base's spot); false when one has none.</summary>
        public static bool TryDistanceKm(ushort a, ushort b, out FP km)
        {
            km = FP.Zero;
            if (!Hoi4Ports.TryGetPoint(a, out int ax, out int ay) || !Hoi4Ports.TryGetPoint(b, out int bx, out int by)) return false;
            long dx = bx - ax, dy = by - ay; // tenths of a map px
            km = FP.Sqrt(FP.FromInt((int)System.Math.Min(int.MaxValue, (dx * dx + dy * dy) / 100))) * KmPerPixel;
            return true;
        }

        // --- IMovementCostCalculator ---------------------------------------------------------------------

        public bool CanTraverse(ushort province, PathContext context) =>
            Hoi4Regions.IsWater(province) || FriendlyPort(context.UnitOwnerCountryId, province);

        public FixedPoint64 GetMovementCost(ushort from, ushort to, PathContext context)
        {
            bool seaFrom = Hoi4Regions.IsWater(from), seaTo = Hoi4Regions.IsWater(to);
            if (!seaFrom && Hoi4Ports.Sea(from) != to) return FixedPoint64.MaxValue;   // out of a base: into its own sea only
            if (!seaTo && Hoi4Ports.Sea(to) != from) return FixedPoint64.MaxValue;     // into a base: from its own sea only
            if (!TryDistanceKm(from, to, out FP km)) return FixedPoint64.MaxValue;
            return FP.Max(FP.One, km);
        }

        public FixedPoint64 GetHeuristic(ushort from, ushort goal, PathContext context) =>
            TryDistanceKm(from, goal, out FP km) ? km : FixedPoint64.Zero;
    }
}
