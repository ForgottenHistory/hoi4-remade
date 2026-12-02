using System.Collections.Generic;
using Hoi4.Modifiers;
using FP = Core.Data.FixedPoint64;

namespace Hoi4.Production
{
    /// <summary>
    /// GAME: HOI4's equipment bonuses a country has (`equipment_bonus = { artillery = { build_cost_ic = -0.025 } }`):
    /// from the traits of its ideas (an industrial concern: Reichswerke's Conglomerate) and from its active doctrines,
    /// rewards and milestones (Hoi4Doctrines.EquipmentBlocks).
    /// - A block names an archetype (infantry_equipment), a tank chassis (light_tank_chassis), an equipment type
    ///   (artillery: towed artillery is artillery and infantry; a tank chassis armor) or an equipment group
    ///   (common/equipment_groups: mio_cat_eq_only_artillery): Hoi4EquipmentCatalog.BonusKeys lists what an equipment
    ///   answers to. Every block that fits counts, summed per stat.
    /// - A value is a share of the equipment's own stat (build_cost_ic -0.025: -2.5% production cost; soft_attack 0.05:
    ///   +5%), as HOI4's tooltips show them ("Production Cost: -2.50%").
    /// - Used: the production cost of a line's equipment (Hoi4Production.UnitCost) and the combat stats and reliability
    ///   a division takes from it (Hoi4Divisions.RefreshStats). Not yet: speed, naval and air stats (no such equipment).
    /// - HOI4 applies a bonus without `instant = yes` only to equipment variants created after it; here every bonus
    ///   applies at once, to equipment in hand too (variants are not tracked by creation date).
    /// Cached per country and equipment; Clear when the sources change (Hoi4UnitBonuses.Clear clears this too). An
    /// idea with a bonus taken or removed (OnModifiersChanged) refreshes its country's divisions.
    /// </summary>
    public static class Hoi4EquipmentBonuses
    {
        public const string Cost = "build_cost_ic";

        static readonly Dictionary<string, FP> None = new Dictionary<string, FP>();
        // per country: its bonuses by key (archetype, type or group), then by equipment
        static readonly Dictionary<ushort, Dictionary<string, Dictionary<string, FP>>> byKey =
            new Dictionary<ushort, Dictionary<string, Dictionary<string, FP>>>();
        static readonly Dictionary<ushort, Dictionary<string, Dictionary<string, FP>>> byEquipment =
            new Dictionary<ushort, Dictionary<string, Dictionary<string, FP>>>();
        // the ideas with a bonus the cache was built from, per country ("" none)
        static readonly Dictionary<ushort, string> signature = new Dictionary<ushort, string>();

        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.SubsystemRegistration)]
        static void Reset() { byKey.Clear(); byEquipment.Clear(); signature.Clear(); }

        public static void Clear(ushort country) { byKey.Remove(country); byEquipment.Remove(country); }

        public static void ClearAll() { byKey.Clear(); byEquipment.Clear(); }

        /// <summary>The country's bonus on a stat of an equipment (0 without one).</summary>
        public static FP Bonus(ushort country, Hoi4EquipmentCatalog.Entry e, string stat) =>
            For(country, e).TryGetValue(stat, out FP v) ? v : FP.Zero;

        /// <summary>1 + the bonus, never below 0.1 (what the stat is multiplied by).</summary>
        public static FP Factor(ushort country, Hoi4EquipmentCatalog.Entry e, string stat) =>
            FP.Max(FP.FromFraction(1, 10), FP.One + Bonus(country, e, stat));

        /// <summary>Every bonus of the country that fits the equipment, by stat (empty: none).</summary>
        public static IReadOnlyDictionary<string, FP> For(ushort country, Hoi4EquipmentCatalog.Entry e)
        {
            if (e == null || country == 0) return None;
            if (!byEquipment.TryGetValue(country, out var own)) byEquipment[country] = own = new Dictionary<string, Dictionary<string, FP>>();
            if (own.TryGetValue(e.Name, out var got)) return got;
            var keys = Keys(country);
            Dictionary<string, FP> sum = null;
            if (keys.Count > 0)
                foreach (string k in Hoi4EquipmentCatalog.BonusKeys(e))
                    if (keys.TryGetValue(k, out var stats))
                        foreach (var kv in stats)
                        {
                            if (sum == null) sum = new Dictionary<string, FP>();
                            sum[kv.Key] = (sum.TryGetValue(kv.Key, out FP v) ? v : FP.Zero) + kv.Value;
                        }
            return own[e.Name] = sum ?? None;
        }

        /// <summary>The country's bonuses by key, summed over its sources.</summary>
        static Dictionary<string, Dictionary<string, FP>> Keys(ushort country)
        {
            if (byKey.TryGetValue(country, out var keys)) return keys;
            keys = new Dictionary<string, Dictionary<string, FP>>();
            void Add(string key, string stat, FP value)
            {
                if (!keys.TryGetValue(key, out var stats)) keys[key] = stats = new Dictionary<string, FP>();
                stats[stat] = (stats.TryGetValue(stat, out FP v) ? v : FP.Zero) + value;
            }
            foreach (string idea in Hoi4Modifiers.Ideas(country))
                foreach (var (key, stats) in Hoi4Modifiers.IdeaEquipmentBonus(idea))
                    foreach (var (stat, v) in stats) Add(key, stat, FP.FromDouble(v));
            if (Hoi4.Doctrines.Hoi4Doctrines.Ready)
                foreach (var block in Hoi4.Doctrines.Hoi4Doctrines.EquipmentBlocks(country))
                    foreach (var p in block.Properties())
                        if (p.Value is Newtonsoft.Json.Linq.JObject stats)
                            foreach (var s in stats.Properties())
                                if (s.Value.Type == Newtonsoft.Json.Linq.JTokenType.Float || s.Value.Type == Newtonsoft.Json.Linq.JTokenType.Integer)
                                    Add(p.Name, s.Name, FP.FromDouble((double)s.Value));
            signature[country] = Signature(country);
            return byKey[country] = keys;
        }

        static string Signature(ushort country)
        {
            System.Text.StringBuilder sb = null;
            foreach (string idea in Hoi4Modifiers.Ideas(country))
                if (Hoi4Modifiers.IdeaEquipmentBonus(idea).Count > 0)
                    (sb ??= new System.Text.StringBuilder()).Append(idea).Append(' ');
            return sb?.ToString() ?? "";
        }

        /// <summary>Hoi4Modifiers.Changed: an idea with an equipment bonus came or went (an industrial concern taken):
        /// the cache goes and the country's divisions work out their stats again. A country whose bonuses were never
        /// asked for has nothing to refresh.</summary>
        public static void OnModifiersChanged(ushort country)
        {
            if (!signature.TryGetValue(country, out string had)) return;
            string now = Signature(country);
            if (now == had) return;
            signature[country] = now;
            Clear(country);
            Hoi4.Units.Hoi4Divisions.Instance?.BonusesChanged(country, "equipment_bonus", now.Length > 0 ? now.Trim() : "none");
        }
    }
}
