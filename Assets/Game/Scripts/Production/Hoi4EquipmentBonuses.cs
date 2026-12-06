using System.Collections.Generic;
using System.IO;
using Hoi4.SaveLoad;
using Hoi4.Modifiers;
using Newtonsoft.Json.Linq;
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
    /// - Instant blocks (`instant = yes`) apply to all the country's equipment at once and go when their source goes.
    ///   The rest apply, as in HOI4, only to equipment made after the country gained them: every equipment the country
    ///   has made (Made: not one a technology it lacks would unlock; a tank design only its owner's) keeps the
    ///   non-instant bonuses it was made with. When those change, each made equipment not yet frozen is frozen with
    ///   the bonuses it had until then (Sync); one made later (a technology researched, a design or variant created)
    ///   follows the current bonuses until the next change freezes it. So a bonus gained later reaches only new
    ///   equipment, and one lost stays on the equipment made while it was held.
    /// - Used: the production cost of a line's equipment (Hoi4Production.UnitCost) and the combat stats and reliability
    ///   a division takes from it (Hoi4Divisions.RefreshStats). Not yet: speed, naval and air stats (no such equipment).
    /// Cached per country and equipment. Sync runs when the sources may have changed: Hoi4UnitBonuses.Clear (a
    /// doctrine) calls Clear, and Hoi4Modifiers.Changed (an idea) OnModifiersChanged, which refreshes the country's
    /// divisions when the bonuses changed.
    /// </summary>
    public static class Hoi4EquipmentBonuses
    {
        public const string Cost = "build_cost_ic";

        // key (archetype, type or group) -> stat -> share
        sealed class Table : Dictionary<string, Dictionary<string, FP>>
        {
            public void Add(string key, string stat, FP value)
            {
                if (!TryGetValue(key, out var stats)) this[key] = stats = new Dictionary<string, FP>();
                stats[stat] = (stats.TryGetValue(stat, out FP v) ? v : FP.Zero) + value;
            }

            public bool SameAs(Table o)
            {
                if (o == null || o.Count != Count) return false;
                foreach (var kv in this)
                {
                    if (!o.TryGetValue(kv.Key, out var other) || other.Count != kv.Value.Count) return false;
                    foreach (var s in kv.Value) if (!other.TryGetValue(s.Key, out FP v) || v != s.Value) return false;
                }
                return true;
            }

            /// <summary>The blocks that fit the equipment, summed per stat, into sum.</summary>
            public void Merge(Hoi4EquipmentCatalog.Entry e, Dictionary<string, FP> sum)
            {
                if (Count == 0) return;
                foreach (string k in Hoi4EquipmentCatalog.BonusKeys(e))
                    if (TryGetValue(k, out var stats))
                        foreach (var kv in stats) sum[kv.Key] = (sum.TryGetValue(kv.Key, out FP v) ? v : FP.Zero) + kv.Value;
            }
        }

        sealed class State
        {
            public Table NonInstant = new Table(), Instant = new Table();
            // equipment -> the non-instant bonuses it was made with (frozen at the change after it was made)
            public readonly Dictionary<string, Dictionary<string, FP>> Frozen = new Dictionary<string, Dictionary<string, FP>>();
            public readonly Dictionary<string, Dictionary<string, FP>> Cache = new Dictionary<string, Dictionary<string, FP>>();
            public int Sources;   // SourcesKey when last synced: Hoi4Modifiers.Changed fires often, mostly for other things
        }

        /// <summary>A cheap key of the country's sources: its ideas with an equipment bonus and the doctrines' version.</summary>
        static int SourcesKey(ushort country)
        {
            int h = Hoi4.Doctrines.Hoi4Doctrines.Version;
            foreach (string idea in Hoi4Modifiers.Ideas(country))
                if (Hoi4Modifiers.IdeaEquipmentBonus(idea).Count > 0) h = h * 31 + idea.GetHashCode();
            return h;
        }

        static readonly Dictionary<string, FP> None = new Dictionary<string, FP>();
        static readonly Dictionary<ushort, State> states = new Dictionary<ushort, State>();

        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.SubsystemRegistration)]
        static void Reset() => states.Clear();

        // ---- saves (Docs/save-load.md) --------------------------------------------------------------------
        // Saved per country: the non-instant bonuses last synced (what the next change is compared with, so a change
        // between the save and now still freezes) and what each made equipment keeps. The instant ones, the cache and
        // the sources key are worked out again once every section is in (Loaded).

        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.AfterSceneLoad)]
        static void RegisterSave()
        {
            if (!Hoi4.Hoi4Scenes.Active) return;
            Hoi4.SaveLoad.Hoi4Saves.Register("equipment_bonuses", 1, Save, Load, missing: () => states.Clear());
            Hoi4.SaveLoad.Hoi4Saves.Loaded -= OnLoaded;
            Hoi4.SaveLoad.Hoi4Saves.Loaded += OnLoaded;
        }

        static void WriteStats(BinaryWriter w, Dictionary<string, FP> stats) => w.WriteMap(stats, Hoi4SaveIO.Str, Hoi4SaveIO.Fixed);

        static Dictionary<string, FP> ReadStats(BinaryReader r)
        {
            var stats = new Dictionary<string, FP>();
            r.ReadMap(stats, Hoi4SaveIO.ReadStr, Hoi4SaveIO.ReadFixed);
            return stats;
        }

        static void Save(BinaryWriter w)
        {
            w.WriteMap(states, Hoi4SaveIO.U16, (bw, s) =>
            {
                bw.WriteMap(s.NonInstant, Hoi4SaveIO.Str, WriteStats);
                bw.WriteMap(s.Frozen, Hoi4SaveIO.Str, WriteStats);
            });
        }

        static void Load(BinaryReader r, int version)
        {
            r.ReadMap(states, Hoi4SaveIO.ReadU16, br =>
            {
                var s = new State { Sources = int.MinValue }; // synced again on Loaded
                br.ReadMap(s.NonInstant, Hoi4SaveIO.ReadStr, ReadStats);
                br.ReadMap(s.Frozen, Hoi4SaveIO.ReadStr, ReadStats);
                return s;
            });
        }

        /// <summary>After a load: frozen bonuses of equipment no longer in the catalogue go, and each country's
        /// instant bonuses come back from its loaded ideas and doctrines.</summary>
        static void OnLoaded()
        {
            var ids = new List<ushort>(states.Keys);
            ids.Sort();
            int dropped = 0;
            foreach (ushort c in ids)
            {
                var s = states[c];
                var gone = new List<string>();
                foreach (string name in s.Frozen.Keys) if (Hoi4EquipmentCatalog.Get(name) == null) gone.Add(name);
                foreach (string name in gone) s.Frozen.Remove(name);
                dropped += gone.Count;
                Sync(c);
            }
            if (dropped > 0)
                ArchonLogger.LogWarning($"Hoi4EquipmentBonuses: the save's frozen bonuses of {dropped} equipment no longer in the catalogue dropped", "game_production");
        }

        /// <summary>The country's sources may have changed (a doctrine; Hoi4UnitBonuses.Clear).</summary>
        public static void Clear(ushort country) => Sync(country);

        public static void ClearAll()
        {
            var ids = new List<ushort>(states.Keys);
            ids.Sort();
            foreach (ushort c in ids) Sync(c);
        }

        /// <summary>Every country's start bonuses, before anything changes them (Hoi4Divisions, once research is up):
        /// what the equipment it has at the start was made with.</summary>
        public static void InitAll(Core.GameState gameState)
        {
            int n = gameState.Countries.CountryCount;
            for (int i = 1; i < n; i++) if (!states.ContainsKey((ushort)i)) Sync((ushort)i);
        }

        /// <summary>The country's bonus on a stat of an equipment (0 without one).</summary>
        public static FP Bonus(ushort country, Hoi4EquipmentCatalog.Entry e, string stat) =>
            For(country, e).TryGetValue(stat, out FP v) ? v : FP.Zero;

        /// <summary>1 + the bonus, never below 0.1 (what the stat is multiplied by).</summary>
        public static FP Factor(ushort country, Hoi4EquipmentCatalog.Entry e, string stat) =>
            FP.Max(FP.FromFraction(1, 10), FP.One + Bonus(country, e, stat));

        /// <summary>Every bonus of the country on the equipment, by stat (empty: none): the non-instant ones it was made
        /// with (or the current ones, while it was made since the last change) and the current instant ones.</summary>
        public static IReadOnlyDictionary<string, FP> For(ushort country, Hoi4EquipmentCatalog.Entry e)
        {
            if (e == null || country == 0) return None;
            if (!states.TryGetValue(country, out var s)) { Sync(country); s = states[country]; }
            if (s.Cache.TryGetValue(e.Name, out var got)) return got;
            var sum = new Dictionary<string, FP>();
            if (s.Frozen.TryGetValue(e.Name, out var frozen))
                foreach (var kv in frozen) sum[kv.Key] = kv.Value;
            else s.NonInstant.Merge(e, sum);
            s.Instant.Merge(e, sum);
            return s.Cache[e.Name] = sum.Count > 0 ? sum : None;
        }

        /// <summary>Whether the country has made the equipment: not one a technology it lacks would unlock, and a tank
        /// design only its owner.</summary>
        static bool Made(ushort country, string tag, Hoi4EquipmentCatalog.Entry e)
        {
            if (e.IsDesign && e.Owner != null && e.Owner != tag) return false;
            if (!Hoi4EquipmentCatalog.IsUnlockable(e.Name)) return true;
            var production = Hoi4Production.Instance;
            return production != null && production.ArchetypeOf(country, e.Name) >= 0;
        }

        /// <summary>The country's bonuses from its sources again. When the non-instant ones changed, each equipment it has
        /// made and not frozen yet keeps those it had. Whether anything changed.</summary>
        static bool Sync(ushort country)
        {
            if (country == 0) return false;
            var nonInstant = new Table();
            var instant = new Table();
            foreach (string idea in Hoi4Modifiers.Ideas(country))
                foreach (var (key, isInstant, stats) in Hoi4Modifiers.IdeaEquipmentBonus(idea))
                    foreach (var (stat, v) in stats) (isInstant ? instant : nonInstant).Add(key, stat, FP.FromDouble(v));
            if (Hoi4.Doctrines.Hoi4Doctrines.Ready)
                foreach (var block in Hoi4.Doctrines.Hoi4Doctrines.EquipmentBlocks(country))
                    foreach (var p in block.Properties())
                    {
                        if (!(p.Value is JObject stats)) continue;
                        var into = stats["instant"] is JToken t && t.Type == JTokenType.Boolean && (bool)t ? instant : nonInstant;
                        foreach (var st in stats.Properties())
                            if (st.Value.Type == JTokenType.Float || st.Value.Type == JTokenType.Integer)
                                into.Add(p.Name, st.Name, FP.FromDouble((double)st.Value));
                    }

            if (!states.TryGetValue(country, out var s))
            {
                states[country] = new State { NonInstant = nonInstant, Instant = instant, Sources = SourcesKey(country) };
                return false;
            }
            s.Sources = SourcesKey(country);
            bool nonInstantChanged = !nonInstant.SameAs(s.NonInstant);
            bool changed = nonInstantChanged || !instant.SameAs(s.Instant);
            if (nonInstantChanged)
            {
                // what the country has made so far keeps the bonuses it was made with
                var gs = Engine.ArchonEngine.Instance?.GameState;
                string tag = gs?.Countries.GetCountryTag(country);
                int frozen = 0;
                var all = new List<Hoi4EquipmentCatalog.Entry>(Hoi4EquipmentCatalog.All);
                all.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
                foreach (var e in all)
                {
                    if (s.Frozen.ContainsKey(e.Name) || !Made(country, tag, e)) continue;
                    var had = new Dictionary<string, FP>();
                    s.NonInstant.Merge(e, had);
                    s.Frozen[e.Name] = had;
                    frozen++;
                }
                Core.Recording.SessionRecorder.Note("production", "equipment_bonus", country, 0, 0, 0,
                    $"non-instant equipment bonuses changed: {frozen} equipment keep the ones they were made with");
            }
            s.NonInstant = nonInstant;
            s.Instant = instant;
            s.Cache.Clear();
            return changed;
        }

        /// <summary>Hoi4Modifiers.Changed: an idea with an equipment bonus may have come or gone (an industrial concern
        /// taken): when the bonuses changed, the country's divisions work out their stats again.</summary>
        public static void OnModifiersChanged(ushort country)
        {
            if (states.TryGetValue(country, out var s) && s.Sources == SourcesKey(country)) return;
            if (!Sync(country)) return;
            Hoi4.Units.Hoi4Divisions.Instance?.BonusesChanged(country, "equipment_bonus", "ideas");
        }
    }
}
