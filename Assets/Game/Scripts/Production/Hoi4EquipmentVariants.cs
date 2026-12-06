using System.Collections.Generic;
using System.IO;
using Core;
using Hoi4.SaveLoad;
using Hoi4.Units;
using FP = Core.Data.FixedPoint64;

namespace Hoi4.Production
{
    /// <summary>
    /// GAME: HOI4 equipment variants of the legacy upgrade system (the production screen's Create Variant window;
    /// wiki "Equipment variants"): armoured cars and mechanized equipment have up to four upgrades of 5 levels each
    /// (common/hoi4_equipment.json5 `upgrades`, converter load_variant_upgrades). Tanks are designs (Hoi4TankDesigns)
    /// and every other land equipment has no upgrades: its window is empty and nothing can be saved.
    /// - Stats: each level changes a stat by a share of the file equipment's own value, the shares of all upgrades
    ///   summed: value x (1 + sum of share x level). Main Gun 1 on an armoured car: soft attack 6 -> 6.18, reliability
    ///   80% -> 76%, cost 3 -> 3.15 (checked against HOI4's window).
    /// - A variant of a variant keeps its levels and can only add to them; its stats are worked out from the file
    ///   equipment, not compounded.
    /// - Cost: army experience, per level LAND_EQUIPMENT_BASE_COST 10 + LAND_EQUIPMENT_RAMP_COST 5 x the levels the
    ///   variant has before it (10, 15, 20...).
    /// - The variant is new equipment of the country (a catalogue entry "TAG:equipment#N"): lines can build it, and
    ///   a line switching between it and its base keeps 90% efficiency (Hoi4EquipmentCatalog.BaseRetention).
    /// Created only through CreateEquipmentVariantCommand. No AI makes variants yet.
    /// With no level raised the window renames the equipment instead (RenameEquipmentCommand): free.
    /// </summary>
    public static class Hoi4EquipmentVariants
    {
        const int BaseCost = 10; // NDefines.NMilitary.LAND_EQUIPMENT_BASE_COST
        const int RampCost = 5;  // LAND_EQUIPMENT_RAMP_COST
        public const int MaxNameLength = 60;

        static readonly Dictionary<ushort, int> made = new Dictionary<ushort, int>(); // variants per country: their ids

        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.SubsystemRegistration)]
        static void Reset() => made.Clear();

        // the variants' numbering per country (the catalogue entries themselves are in "equipment_catalog")
        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.AfterSceneLoad)]
        static void RegisterSave()
        {
            if (!Hoi4.Hoi4Scenes.Active) return;
            Hoi4Saves.Register("equipment_variants", 1,
                w => w.WriteMap(made, Hoi4SaveIO.U16, Hoi4SaveIO.I32),
                (r, version) => r.ReadMap(made, Hoi4SaveIO.ReadU16, Hoi4SaveIO.ReadI32),
                missing: () => made.Clear());
        }

        /// <summary>The upgrades a variant of the equipment can have, in the file's order (empty: none).</summary>
        public static string[] Upgrades(string equipment) =>
            Hoi4EquipmentCatalog.Get(Hoi4EquipmentCatalog.Root(equipment))?.Upgrades ?? System.Array.Empty<string>();

        /// <summary>The equipment's level of each of its upgrades (zeros when it is no variant).</summary>
        public static int[] Levels(string equipment)
        {
            var levels = new int[Upgrades(equipment).Length];
            var own = Hoi4EquipmentCatalog.Get(equipment)?.Levels;
            if (own != null) for (int i = 0; i < levels.Length && i < own.Length; i++) levels[i] = own[i];
            return levels;
        }

        static int Sum(int[] levels)
        {
            int n = 0;
            foreach (int l in levels) n += l;
            return n;
        }

        /// <summary>Army experience a variant of the equipment with these levels costs: per level added, 10 + 5 x the
        /// levels before it.</summary>
        public static int Cost(string equipment, int[] levels)
        {
            int have = Sum(Levels(equipment)), want = Sum(levels), cost = 0;
            for (int total = have; total < want; total++) cost += BaseCost + RampCost * total;
            return cost;
        }

        /// <summary>The levels are ones a variant of the equipment can have: one per upgrade, none below the
        /// equipment's own or above the upgrade's maximum, and at least one above.</summary>
        public static bool ValidLevels(string equipment, int[] levels)
        {
            string[] ups = Upgrades(equipment);
            if (levels == null || levels.Length != ups.Length || ups.Length == 0) return false;
            int[] own = Levels(equipment);
            bool more = false;
            for (int i = 0; i < ups.Length; i++)
            {
                var def = Hoi4EquipmentCatalog.Upgrade(ups[i]);
                if (levels[i] < own[i] || levels[i] > (def?.Max ?? 0)) return false;
                more |= levels[i] > own[i];
            }
            return more;
        }

        /// <summary>The stats of the equipment's file version at these upgrade levels, "build_cost_ic" among them:
        /// each stat x (1 + the upgrades' shares x their levels).</summary>
        public static Dictionary<string, FP> Stats(string equipment, int[] levels)
        {
            var stats = new Dictionary<string, FP>();
            var root = Hoi4EquipmentCatalog.Get(Hoi4EquipmentCatalog.Root(equipment));
            if (root == null) return stats;
            foreach (var kv in root.Stats) stats[kv.Key] = kv.Value;
            stats["build_cost_ic"] = root.Cost;
            var share = new Dictionary<string, FP>();
            for (int i = 0; i < root.Upgrades.Length && levels != null && i < levels.Length; i++)
            {
                var def = Hoi4EquipmentCatalog.Upgrade(root.Upgrades[i]);
                if (def == null) continue;
                foreach (var kv in def.Stats)
                    share[kv.Key] = (share.TryGetValue(kv.Key, out var s) ? s : FP.Zero) + kv.Value * FP.FromInt(levels[i]);
            }
            foreach (var kv in share)
                if (stats.TryGetValue(kv.Key, out var v)) stats[kv.Key] = FP.Max(FP.Zero, v * (FP.One + kv.Value));
            return stats;
        }

        public static string Pack(int[] levels) => string.Join(";", levels ?? System.Array.Empty<int>());

        public static int[] Unpack(string levels)
        {
            if (string.IsNullOrEmpty(levels)) return System.Array.Empty<int>();
            string[] parts = levels.Split(';');
            var list = new int[parts.Length];
            for (int i = 0; i < parts.Length; i++) if (!int.TryParse(parts[i], out list[i])) return System.Array.Empty<int>();
            return list;
        }

        /// <summary>The country can make this variant: it knows the equipment, the levels are valid and it has the
        /// army experience.</summary>
        public static bool CanCreate(ushort country, string equipment, int[] levels) =>
            country != 0 && Hoi4Production.Instance != null && Hoi4Production.Instance.ArchetypeOf(country, equipment) >= 0
            && ValidLevels(equipment, levels)
            && Hoi4Experience.Of(country, Hoi4Experience.Kind.Army) >= FP.FromInt(Cost(equipment, levels));

        /// <summary>Make the variant (CreateEquipmentVariantCommand): spend the experience, add the catalogue entry
        /// and tell production. Returns its equipment name.</summary>
        public static string Create(GameState gameState, ushort country, string equipment, string name, int[] levels)
        {
            var root = Hoi4EquipmentCatalog.Get(Hoi4EquipmentCatalog.Root(equipment));
            string tag = gameState.Countries.GetCountryTag(country);
            int cost = Cost(equipment, levels);
            Hoi4Experience.Add(country, Hoi4Experience.Kind.Army, -FP.FromInt(cost));
            made.TryGetValue(country, out int n);
            made[country] = ++n;
            var stats = Stats(equipment, levels);
            name = string.IsNullOrWhiteSpace(name) ? Hoi4EquipmentCatalog.ShortName(tag, root.Name) : name.Trim();
            if (name.Length > MaxNameLength) name = name.Substring(0, MaxNameLength);
            var e = new Hoi4EquipmentCatalog.Entry
            {
                Name = $"{tag}:{root.Name}#{n}", Archetype = root.Archetype, Parent = root.Parent, Year = root.Year,
                Cost = stats["build_cost_ic"], General = root.General, ArchetypeName = root.ArchetypeName,
                Sprite = Hoi4EquipmentCatalog.SpriteName(tag, root.Name), Owner = tag,
                Upgrades = root.Upgrades, VariantOf = root.Name, Levels = (int[])levels.Clone(), DisplayName = name,
            };
            foreach (var kv in root.Resources) e.Resources[kv.Key] = kv.Value;
            foreach (var kv in stats) if (kv.Key != "build_cost_ic") e.Stats[kv.Key] = kv.Value;
            e.Resolve();
            Hoi4EquipmentCatalog.Register(e);
            Hoi4Production.Instance.AddVariant(country, equipment, e.Name);
            var sb = new System.Text.StringBuilder();
            for (int i = 0; i < root.Upgrades.Length; i++)
                if (levels[i] > 0) sb.Append(' ').Append(root.Upgrades[i]).Append('=').Append(levels[i]);
            Core.Recording.SessionRecorder.Note("production", "variant", country, 0, 0, 0,
                $"{e.Name} \"{name}\" of {equipment}:{sb} | {cost} army xp, cost {e.Cost.ToFloat():0.00}, " +
                $"reliability {e.Reliability.ToFloat():0.00}");
            return e.Name;
        }
    }

    /// <summary>The country gives an equipment it knows another name (the Create Variant window with no level
    /// raised). Free.</summary>
    public sealed class RenameEquipmentCommand : Core.Commands.BaseCommand
    {
        public ushort CountryId;
        public string Equipment, Name;

        public override bool Validate(GameState gameState) =>
            CountryId != 0 && Hoi4Production.Instance != null && Hoi4Production.Instance.ArchetypeOf(CountryId, Equipment) >= 0
            && !string.IsNullOrWhiteSpace(Name) && Name.Trim().Length <= Hoi4EquipmentVariants.MaxNameLength;

        public override void Execute(GameState gameState) => Hoi4Production.Instance.RenameEquipment(CountryId, Equipment, Name);
        public override void Undo(GameState gameState) { }
        public override void Serialize(BinaryWriter w) { w.Write(CountryId); w.Write(Equipment ?? ""); w.Write(Name ?? ""); }
        public override void Deserialize(BinaryReader r) { CountryId = r.ReadUInt16(); Equipment = r.ReadString(); Name = r.ReadString(); }
    }

    /// <summary>The country saves a variant of an equipment it knows (the Create Variant window): Levels is a level
    /// per upgrade of the equipment ("0;0;0;1"), Name what the country calls it. Costs army experience.</summary>
    public sealed class CreateEquipmentVariantCommand : Core.Commands.BaseCommand
    {
        public ushort CountryId;
        public string Equipment, Name, Levels;

        public override bool Validate(GameState gameState) =>
            Hoi4EquipmentVariants.CanCreate(CountryId, Equipment, Hoi4EquipmentVariants.Unpack(Levels));

        public override void Execute(GameState gameState) =>
            Hoi4EquipmentVariants.Create(gameState, CountryId, Equipment, Name, Hoi4EquipmentVariants.Unpack(Levels));

        public override void Undo(GameState gameState) { }
        public override void Serialize(BinaryWriter w) { w.Write(CountryId); w.Write(Equipment ?? ""); w.Write(Name ?? ""); w.Write(Levels ?? ""); }
        public override void Deserialize(BinaryReader r) { CountryId = r.ReadUInt16(); Equipment = r.ReadString(); Name = r.ReadString(); Levels = r.ReadString(); }
    }
}
