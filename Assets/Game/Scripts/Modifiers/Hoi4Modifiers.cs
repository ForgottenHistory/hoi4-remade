using System.Collections.Generic;
using System.IO;
using Core;
using Core.Loaders;
using Core.Modding;
using Core.Modifiers;
using Newtonsoft.Json.Linq;
using FP = Core.Data.FixedPoint64;

namespace Hoi4.Modifiers
{
    /// <summary>
    /// GAME: HOI4's country modifiers (common/ideas, common/technologies) on the engine's ModifierSystem
    /// (GameState.Modifiers). The engine stores and sums them per country; this is the policy:
    /// - Keys: only those the game reads (Keys, and every production_speed_[building]_factor) get an engine modifier
    ///   type id; HOI4 has 625 keys across ideas and technologies, the engine 512 types a scope. Ids are given in
    ///   sorted order at load, so every machine agrees.
    /// - Sources: a country's ideas and laws (common/hoi4_ideas.json5, listed per country in hoi4_country_economy)
    ///   are Policy sources (id: the idea's index), its researched technologies Technology sources (id: the tech's
    ///   index, added by Hoi4Research at the start and as each one finishes).
    /// - Values: HOI4 sums a key's values across its sources, so each is stored additive and read as the sum
    ///   (Sum). consumer_goods_factor stacks multiplicatively, product of (1 + value) (Product).
    /// - Other sources: stability's scaled static modifier and landmarks (Hoi4Stability, through SetSource).
    /// - Ideas come and go in play through AddIdea / RemoveIdea (focus rewards).
    /// Changed fires with the country when its modifiers change (a tech, an idea, its stability, a landmark).
    /// </summary>
    /// <summary>A law: its idea, slot (mobilization_laws), political power cost and place in HOI4's files (the
    /// slot's list order).</summary>
    public sealed class LawInfo
    {
        public readonly string Id, Slot;
        public readonly double Cost;
        public readonly int Order;
        /// <summary>Its step on the slot's ladder (conscription: disarmed_nation 7 ... scraping_the_barrel 1), 0 when
        /// it has none: moving between laws with steps costs Cost a step.</summary>
        public readonly int Level;
        /// <summary>The slot may stay empty and the idea be removed (an industrial concern); HOI4's grid view
        /// (two columns) rather than a law's rows.</summary>
        public readonly bool Optional, Grid;
        /// <summary>A spirit of the Officer Corps: the experience its cost is paid in (Hoi4Experience.Kind as a
        /// number: 0 army, 1 navy, 2 air), -1 for a law paid with political power. A spirit is replaced, never
        /// removed.</summary>
        public readonly int Xp;
        public LawInfo(string id, string slot, double cost, int order, int level, bool optional = false, bool grid = false, int xp = -1)
        { Id = id; Slot = slot; Cost = cost; Order = order; Level = level; Optional = optional; Grid = grid; Xp = xp; }
    }

    public static class Hoi4Modifiers
    {
        const string IdeasFile = "common/hoi4_ideas.json5";
        const string EconomyFile = "common/hoi4_country_economy.json5";
        const string BuildingSpeedPrefix = "production_speed_", BuildingSpeedSuffix = "_factor";

        // the keys the game reads
        public const string ConsumerGoods = "consumer_goods_expected_value";   // the economy law's share
        public const string ConsumerGoodsFactor = "consumer_goods_factor";     // stacks multiplicatively
        public const string ConstructionSpeed = "production_speed_buildings_factor";
        public const string ResearchSpeed = "research_speed_factor";
        public const string FactoryOutput = "industrial_capacity_factory";                    // military factory output
        public const string MaxEfficiency = "production_factory_max_efficiency_factor";       // + points on the cap
        public const string StartEfficiency = "production_factory_start_efficiency_factor";   // + points on the start
        public const string EfficiencyGain = "production_factory_efficiency_gain_factor";     // x (1 + value) growth
        public const string StabilityFactor = "stability_factor";                             // + stability (Hoi4Stability)
        public const string LineChange = "line_change_production_efficiency_factor";         // retention bonus
        public const string PoliticalPowerGain = "political_power_gain";                      // + a day (Hoi4PoliticalPower)
        public const string PoliticalPowerFactor = "political_power_factor";                  // x (1 + value) of the day's gain
        public const string Conscription = "conscription";                                    // + share of the population recruitable (Hoi4Manpower)
        public const string ConscriptionFactor = "conscription_factor";                       // x (1 + value) of it
        public const string CostFactorSuffix = "_cost_factor";                                // <slot>_cost_factor: a law's or an advisor's cost
        static readonly string[] Keys = { ConsumerGoods, ConsumerGoodsFactor, ConstructionSpeed, ResearchSpeed,
                                          FactoryOutput, MaxEfficiency, StartEfficiency, EfficiencyGain, StabilityFactor,
                                          LineChange, PoliticalPowerGain, PoliticalPowerFactor, Conscription, ConscriptionFactor,
                                          Hoi4CommandPower.Gain, Hoi4CommandPower.GainMult, Hoi4CommandPower.Cap, Hoi4CommandPower.CapMult,
                                          // daily experience and its factors (Hoi4Experience)
                                          "experience_gain_army", "experience_gain_navy", "experience_gain_air",
                                          "experience_gain_army_factor", "experience_gain_navy_factor", "experience_gain_air_factor",
                                          // daily party popularity drift (Hoi4Politics)
                                          "democratic_drift", "communism_drift", "fascism_drift", "neutrality_drift",
                                          // diplomacy's tension thresholds and justification time (Hoi4Diplomacy)
                                          "generate_wargoal_tension", "join_faction_tension", "guarantee_tension",
                                          "justify_war_goal_time",
                                          // resource yield (has_resources_in_collection's extracted resources)
                                          "local_resources_factor",
                                          // stability and war support (Hoi4Stability): their parts, the weekly drift, and
                                          // the war support effects (kept as sources for the systems that will read them)
                                          "war_support_factor", "party_popularity_stability_factor", "war_stability_factor",
                                          "stability_weekly", "stability_weekly_factor", "war_support_weekly", "war_support_weekly_factor",
                                          "mobilization_speed", "army_core_attack_factor", "army_core_defence_factor", "surrender_limit",
                                          "industrial_capacity_dockyard",
                                          // naval invasions (Hoi4Navy.Invasions)
                                          "naval_invasion_division_cap", "naval_invasion_plan_cap", "naval_invasion_prep_days",
                                          "naval_invasion_prep_speed", "amphibious_invasion" };

        static readonly Dictionary<string, ushort> ids = new Dictionary<string, ushort>();
        static readonly List<string> ideaNames = new List<string>();
        static readonly Dictionary<string, int> ideaIndex = new Dictionary<string, int>();
        static readonly List<List<(ushort id, FP value)>> ideaModifiers = new List<List<(ushort, FP)>>();
        // what the political screen shows of an idea: its category (the slot: mobilization_laws, country...),
        // its name and its picture (a file of gfx/interface/ideas, null: none)
        static readonly List<(string category, string name, string picture)> ideaShown = new List<(string, string, string)>();
        // each idea's modifiers by key, for its tooltip (all of them: ideaModifiers keeps only the keys the game reads)
        static readonly List<(string key, double value)[]> ideaListed = new List<(string, double)[]>();
        // each idea's description (localisation, bracketed code unfilled; null: none) and rules ("Can Create
        // Factions", whether it grants or denies it), for its tooltip
        static readonly List<string> ideaDesc = new List<string>();
        static readonly List<(string name, bool yes)[]> ideaRules = new List<(string, bool)[]>();
        // an idea's research bonus (research_bonus: category, its line's name, + speed), traits' names and equipment
        // bonuses (equipment name, [stat name, value]: the tooltip; ideaEquipmentBonus is what applies), by idea index; empty for most
        static readonly Dictionary<int, (string category, string name, double value)[]> ideaResearch =
            new Dictionary<int, (string, string, double)[]>();
        static readonly Dictionary<int, string[]> ideaTraits = new Dictionary<int, string[]>();
        static readonly Dictionary<int, string[]> ideaCustom = new Dictionary<int, string[]>();
        static readonly Dictionary<int, (string equipment, (string stat, double value)[] stats)[]> ideaEquipment =
            new Dictionary<int, (string, (string, double)[])[]>();
        // the same bonuses by HOI4 key (archetype, type or group), whether instant, and stat key, for Hoi4EquipmentBonuses
        static readonly Dictionary<int, (string key, bool instant, (string stat, double value)[] stats)[]> ideaEquipmentBonus =
            new Dictionary<int, (string, bool, (string, double)[])[]>();
        // when a timed idea runs out (add_timed_idea): the tick, by country and idea index
        static readonly Dictionary<(ushort country, int idea), ulong> expiry = new Dictionary<(ushort, int), ulong>();
        // the laws: their slot, political power cost and list order
        static readonly List<LawInfo> laws = new List<LawInfo>();
        static readonly Dictionary<ushort, List<int>> countryIdeas = new Dictionary<ushort, List<int>>();
        static readonly Dictionary<ushort, int> version = new Dictionary<ushort, int>();
        static readonly Dictionary<(ushort country, ushort id), (int version, FP value)> products =
            new Dictionary<(ushort, ushort), (int, FP)>();
        static ModifierSystem system;
        // what a source is called in a breakdown ("The Reichstag: +5.00%"), by its type and id (NameSource)
        static readonly Dictionary<(ModifierSource.SourceType, uint), System.Func<ushort, string>> sourceNames =
            new Dictionary<(ModifierSource.SourceType, uint), System.Func<ushort, string>>();

        public static bool IsReady { get; private set; }

        /// <summary>A country's modifiers changed (a technology finished; later a law or idea).</summary>
        public static event System.Action<ushort> Changed;

        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.SubsystemRegistration)]
        static void Reset()
        {
            ids.Clear();
            ideaNames.Clear();
            ideaIndex.Clear();
            ideaModifiers.Clear();
            ideaListed.Clear();
            ideaDesc.Clear();
            ideaRules.Clear();
            ideaResearch.Clear();
            ideaTraits.Clear();
            ideaCustom.Clear();
            ideaEquipment.Clear();
            ideaEquipmentBonus.Clear();
            expiry.Clear();
            ideaShown.Clear();
            laws.Clear();
            countryIdeas.Clear();
            version.Clear();
            products.Clear();
            sourceNames.Clear();
            system = null;
            IsReady = false;
            Changed = null;
        }

        /// <summary>Load the ideas and give every country its starting ones. Hoi4Research calls this with the
        /// technologies' modifier keys (they get ids too), then adds each country's known technologies.</summary>
        public static void Initialize(GameState gameState, IEnumerable<string> technologyKeys)
        {
            var listeners = Changed;
            Reset();
            Changed = listeners; // subscribers made before the load stay
            system = gameState.Modifiers;
            JObject ideas = null;
            string path = DataFileResolver.Resolve(IdeasFile);
            if (File.Exists(path)) ideas = Json5Loader.LoadJson5File(path);
            else ArchonLogger.LogWarning($"Hoi4Modifiers: no {IdeasFile} (run Tools/hoi4_convert.py); no idea modifiers", "game_economy");

            // ids: the keys read, sorted, then every per-building construction speed seen, sorted
            var used = new SortedSet<string>(System.StringComparer.Ordinal);
            foreach (string k in Keys) used.Add(k);
            foreach (string k in Hoi4.Doctrines.Hoi4Doctrines.ModifierKeys()) used.Add(k); // cost and mastery gain factors
            foreach (string k in Hoi4.Politics.Hoi4OfficerCorps.ModifierKeys()) used.Add(k); // the Officer Corps screen's cells
            foreach (var c in Hoi4IdeaCategories.Categories)                 // a law's or advisor's cost (Hoi4Laws, Hoi4Advisors)
                foreach (var slot in c.Slots) used.Add(slot.Slot + CostFactorSuffix);
            void See(string k) { if (IsBuildingSpeed(k)) used.Add(k); }
            foreach (string k in technologyKeys) See(k);
            if (ideas != null)
                foreach (var p in ideas.Properties())
                    if (p.Value["modifiers"] is JObject m) foreach (var x in m.Properties()) See(x.Name);
            foreach (string k in used)
            {
                if (ids.Count >= ModifierSet.MAX_MODIFIER_TYPES - 1)
                {
                    ArchonLogger.LogWarning($"Hoi4Modifiers: more keys than the engine's {ModifierSet.MAX_MODIFIER_TYPES} types; {k} and later left out", "game_economy");
                    break;
                }
                ids[k] = (ushort)(ids.Count + 1);
            }

            if (ideas != null)
                foreach (var p in ideas.Properties())
                {
                    var mods = new List<(ushort, FP)>();
                    var listed = new List<(string, double)>();
                    if (p.Value["modifiers"] is JObject m)
                        foreach (var x in m.Properties())
                        {
                            listed.Add((x.Name, (double)x.Value));
                            if (ids.TryGetValue(x.Name, out ushort id)) mods.Add((id, FP.FromDouble((double)x.Value)));
                        }
                    ideaListed.Add(listed.ToArray());
                    ideaDesc.Add((string)p.Value["desc"]);
                    var rules = new List<(string, bool)>();
                    if (p.Value["rules"] is JObject r) foreach (var x in r.Properties()) rules.Add((x.Name, (bool)x.Value));
                    ideaRules.Add(rules.ToArray());
                    int index = ideaNames.Count;
                    if (p.Value["research"] is JObject rb)
                    {
                        var names = p.Value["research_names"] as JObject;
                        var list = new List<(string, string, double)>();
                        foreach (var x in rb.Properties())
                            list.Add((x.Name, (string)names?[x.Name] ?? x.Name, (double)x.Value));
                        ideaResearch[index] = list.ToArray();
                    }
                    if (p.Value["traits"] is JArray tr) ideaTraits[index] = tr.ToObject<string[]>();
                    if (p.Value["custom"] is JArray cu) ideaCustom[index] = cu.ToObject<string[]>();
                    if (p.Value["equipment"] is JArray eq)
                    {
                        var list = new List<(string, (string, double)[])>();
                        foreach (var x in eq)
                        {
                            var stats = new List<(string, double)>();
                            foreach (var st in (JArray)x[1]) stats.Add(((string)st[0], (double)st[1]));
                            list.Add(((string)x[0], stats.ToArray()));
                        }
                        ideaEquipment[index] = list.ToArray();
                    }
                    if (p.Value["equipment_bonus"] is JArray eb)   // [[key, instant, {stat: value}]]
                    {
                        var list = new List<(string, bool, (string, double)[])>();
                        foreach (var x in eb)
                        {
                            var stats = new List<(string, double)>();
                            foreach (var st in ((JObject)x[2]).Properties()) stats.Add((st.Name, (double)st.Value));
                            list.Add(((string)x[0], (bool)x[1], stats.ToArray()));
                        }
                        ideaEquipmentBonus[index] = list.ToArray();
                    }
                    ideaIndex[p.Name] = ideaNames.Count;
                    ideaNames.Add(p.Name);
                    ideaModifiers.Add(mods);
                    ideaShown.Add(((string)p.Value["category"], (string)p.Value["name"] ?? p.Name, (string)p.Value["picture"]));
                    if (p.Value["law"] != null && (bool)p.Value["law"])
                        laws.Add(new LawInfo(p.Name, (string)p.Value["category"], p.Value["cost"] != null ? (double)p.Value["cost"] : 150,
                                             p.Value["order"] != null ? (int)p.Value["order"] : 0,
                                             p.Value["level"] != null ? (int)p.Value["level"] : 0,
                                             p.Value["optional"] != null && (bool)p.Value["optional"],
                                             p.Value["grid"] != null && (bool)p.Value["grid"],
                                             System.Array.IndexOf(XpKinds, (string)p.Value["xp"])));
                }

            path = DataFileResolver.Resolve(EconomyFile);
            if (File.Exists(path))
                foreach (var p in Json5Loader.LoadJson5File(path).Properties())
                {
                    ushort country = gameState.Countries.GetCountryIdFromTag(p.Name);
                    if (country == 0 || !(p.Value["ideas"] is JArray list)) continue;
                    var own = new List<int>();
                    foreach (var i in list)
                        if (ideaIndex.TryGetValue((string)i, out int idx)) { own.Add(idx); AddIdea(country, idx); }
                    countryIdeas[country] = own;
                }
            IsReady = true;
            Hoi4.Scripts.Hoi4Script.ApplyPendingDynamicModifiers();   // the ones scripts gave before this was up
            ArchonLogger.Log($"Hoi4Modifiers: {ids.Count} modifier keys, {ideaNames.Count} ideas, {countryIdeas.Count} countries", "game_economy");
        }

        static bool IsBuildingSpeed(string k) =>
            k.StartsWith(BuildingSpeedPrefix, System.StringComparison.Ordinal) && k.EndsWith(BuildingSpeedSuffix, System.StringComparison.Ordinal);

        /// <summary>The engine type id of a key, 0 when the game doesn't read it.</summary>
        public static ushort Id(string key) => key != null && ids.TryGetValue(key, out ushort id) ? id : (ushort)0;

        /// <summary>The id of production_speed_[building]_factor (0: no source has it).</summary>
        public static ushort BuildingSpeedId(string building) => Id(BuildingSpeedPrefix + building + BuildingSpeedSuffix);

        /// <summary>Whether the country has its starting ideas (the economy file listed it).</summary>
        public static bool HasCountry(ushort country) => countryIdeas.ContainsKey(country);

        /// <summary>The ideas and laws the country has, by name.</summary>
        public static IEnumerable<string> Ideas(ushort country)
        {
            if (!countryIdeas.TryGetValue(country, out var own)) yield break;
            foreach (int i in own) yield return ideaNames[i];
        }

        /// <summary>An idea's category (its slot: "mobilization_laws", "country" for a national spirit; null: unknown).</summary>
        /// <summary>Every law (an idea of a law slot), in the ideas file's order.</summary>
        public static IReadOnlyList<LawInfo> Laws => laws;

        public static string IdeaCategory(string idea) => idea != null && ideaIndex.TryGetValue(idea, out int i) ? ideaShown[i].category : null;

        /// <summary>An idea's modifiers by key (HOI4's "which grants"), in its file's order; empty for an unknown one.</summary>
        public static IReadOnlyList<(string key, double value)> IdeaModifiers(string idea) =>
            idea != null && ideaIndex.TryGetValue(idea, out int i) ? ideaListed[i] : System.Array.Empty<(string, double)>();

        /// <summary>An idea's description (HOI4's [idea]_desc, its bracketed code not filled yet), null when none.</summary>
        static readonly string[] XpKinds = { "army", "navy", "air" };

        /// <summary>The idea's custom_modifier_tooltip texts: lines its tooltip shows after the modifiers.</summary>
        public static IReadOnlyList<string> IdeaCustom(string idea) =>
            idea != null && ideaIndex.TryGetValue(idea, out int i) && ideaCustom.TryGetValue(i, out var c) ? c : System.Array.Empty<string>();

        public static string IdeaDesc(string idea) => idea != null && ideaIndex.TryGetValue(idea, out int i) ? ideaDesc[i] : null;

        /// <summary>An idea's research bonus: per technology category, its tooltip line's name ("Industrial Research
        /// Speed") and the speed it adds (0.15 = +15%).</summary>
        public static IReadOnlyList<(string category, string name, double value)> IdeaResearch(string idea) =>
            idea != null && ideaIndex.TryGetValue(idea, out int i) && ideaResearch.TryGetValue(i, out var r)
                ? r : System.Array.Empty<(string, string, double)>();

        /// <summary>The names of an idea's traits (an industrial concern's "Refining Concern").</summary>
        public static IReadOnlyList<string> IdeaTraits(string idea) =>
            idea != null && ideaIndex.TryGetValue(idea, out int i) && ideaTraits.TryGetValue(i, out var t)
                ? t : System.Array.Empty<string>();

        /// <summary>An idea's equipment bonuses from its traits: equipment name and its stats (name, value), for the
        /// tooltip (IdeaEquipmentBonus has the same by key for Hoi4EquipmentBonuses).</summary>
        public static IReadOnlyList<(string equipment, (string stat, double value)[] stats)> IdeaEquipment(string idea) =>
            idea != null && ideaIndex.TryGetValue(idea, out int i) && ideaEquipment.TryGetValue(i, out var e)
                ? e : System.Array.Empty<(string, (string, double)[])>();

        /// <summary>An idea's equipment bonuses by HOI4 key (infantry_equipment, artillery, mio_cat_...), whether
        /// instant (HOI4's `instant = yes`: on equipment already made too), and stat key (build_cost_ic -0.025): what
        /// Hoi4EquipmentBonuses applies.</summary>
        public static IReadOnlyList<(string key, bool instant, (string stat, double value)[] stats)> IdeaEquipmentBonus(string idea) =>
            idea != null && ideaIndex.TryGetValue(idea, out int i) && ideaEquipmentBonus.TryGetValue(i, out var e)
                ? e : System.Array.Empty<(string, bool, (string, double)[])>();

        /// <summary>The research speed the country's ideas add to a technology of these categories: the bonuses of
        /// every category it has, summed (HOI4's rule for a tech in several categories is not checked).</summary>
        public static double IdeaResearchBonus(ushort country, IEnumerable<string> categories)
        {
            if (!countryIdeas.TryGetValue(country, out var own)) return 0;
            double sum = 0;
            foreach (int i in own)
                if (ideaResearch.TryGetValue(i, out var r))
                    foreach (string c in categories)
                        foreach (var (cat, _, v) in r) if (cat == c) sum += v;
            return sum;
        }

        /// <summary>The rules an idea sets (its rule block: "Can Create Factions" and whether it allows it).</summary>
        public static IReadOnlyList<(string name, bool yes)> IdeaRules(string idea) =>
            idea != null && ideaIndex.TryGetValue(idea, out int i) ? ideaRules[i] : System.Array.Empty<(string, bool)>();

        /// <summary>An idea's name as HOI4 shows it (the key itself when the ideas file lacks it).</summary>
        public static string IdeaName(string idea) => idea != null && ideaIndex.TryGetValue(idea, out int i) ? ideaShown[i].name : idea;

        /// <summary>An idea's picture under the data directory, null when it has none.</summary>
        public static string IdeaPicture(string idea) =>
            idea != null && ideaIndex.TryGetValue(idea, out int i) && ideaShown[i].picture != null
                ? $"gfx/interface/ideas/{ideaShown[i].picture}.png" : null;

        public static bool HasIdea(ushort country, string idea) =>
            idea != null && ideaIndex.TryGetValue(idea, out int i) && countryIdeas.TryGetValue(country, out var own) && own.Contains(i);

        /// <summary>Give the country an idea (a focus, an event). An idea the ideas file lacks is still held, without
        /// modifiers, so has_idea sees it. False when it had it already.</summary>
        public static bool AddIdea(ushort country, string idea)
        {
            if (system == null || country == 0 || string.IsNullOrEmpty(idea)) return false;
            int i = EnsureIdea(idea);
            if (!countryIdeas.TryGetValue(country, out var own)) countryIdeas[country] = own = new List<int>();
            if (own.Contains(i)) return false;
            own.Add(i);
            AddIdea(country, i);
            // a research bonus alone changes research too (Hoi4Research listens)
            if (ideaModifiers[i].Count > 0 || ideaResearch.ContainsKey(i) || ideaEquipmentBonus.ContainsKey(i)) Touch(country, quiet: false);
            return true;
        }

        /// <summary>Take an idea from the country. False when it didn't have it.</summary>
        public static bool RemoveIdea(ushort country, string idea)
        {
            if (system == null || idea == null || !ideaIndex.TryGetValue(idea, out int i)) return false;
            if (!countryIdeas.TryGetValue(country, out var own) || !own.Remove(i)) return false;
            expiry.Remove((country, i));
            if (system.RemoveCountryModifiersBySource(country, ModifierSource.SourceType.Policy, (uint)i) > 0
                || ideaResearch.ContainsKey(i) || ideaEquipmentBonus.ContainsKey(i))
                Touch(country, quiet: false);
            return true;
        }

        /// <summary>Make a held idea run out at a tick (add_timed_idea; again: the new end counts).</summary>
        public static void SetExpiry(ushort country, string idea, ulong tick)
        {
            if (HasIdea(country, idea)) expiry[(country, ideaIndex[idea])] = tick;
        }

        /// <summary>The tick a timed idea runs out at, 0 for one that stays.</summary>
        public static ulong Expiry(ushort country, string idea) =>
            idea != null && ideaIndex.TryGetValue(idea, out int i) && expiry.TryGetValue((country, i), out ulong t) ? t : 0;

        /// <summary>The timed ideas that have run out by a tick, by country then idea (the same order everywhere).</summary>
        public static List<(ushort country, string idea)> Expired(ulong now)
        {
            var due = new List<(ushort country, int idea)>();
            foreach (var kv in expiry) if (kv.Value <= now) due.Add(kv.Key);
            due.Sort((a, b) => a.country != b.country ? a.country.CompareTo(b.country) : a.idea.CompareTo(b.idea));
            var list = new List<(ushort, string)>(due.Count);
            foreach (var d in due) list.Add((d.country, ideaNames[d.idea]));
            return list;
        }

        // ---- sources ------------------------------------------------------------------------------------

        static void AddIdea(ushort country, int idea)
        {
            foreach (var (id, value) in ideaModifiers[idea])
                system.AddCountryModifier(country, ModifierSource.CreatePermanent(
                    ModifierSource.SourceType.Policy, (uint)idea, id, value, isMultiplicative: false));
        }

        /// <summary>A researched technology's modifiers (key -> value, from its definition). quiet: at the start,
        /// before anything listens.</summary>
        public static void AddTechnology(ushort country, int tech, IReadOnlyDictionary<string, FP> modifiers, bool quiet = false)
        {
            if (system == null || modifiers == null) return;
            bool any = false;
            foreach (var kv in modifiers)
            {
                ushort id = Id(kv.Key);
                if (id == 0) continue;
                system.AddCountryModifier(country, ModifierSource.CreatePermanent(
                    ModifierSource.SourceType.Technology, (uint)tech, id, kv.Value, isMultiplicative: false));
                any = true;
            }
            if (any) Touch(country, quiet);
        }

        /// <summary>Replace one source's modifiers on a country (key -> value; null or empty: just remove it).
        /// Keys the game doesn't read are skipped. Returns whether anything changed; the caller fires Changed
        /// (NotifyChanged) once it has set all its sources.</summary>
        public static bool SetSource(ushort country, ModifierSource.SourceType type, uint id,
                                     IEnumerable<KeyValuePair<string, FP>> modifiers)
        {
            if (system == null || country == 0) return false;
            bool any = system.RemoveCountryModifiersBySource(country, type, id) > 0;
            if (modifiers != null)
                foreach (var kv in modifiers)
                {
                    ushort mid = Id(kv.Key);
                    if (mid == 0 || kv.Value == FP.Zero) continue;
                    system.AddCountryModifier(country, ModifierSource.CreatePermanent(type, id, mid, kv.Value, isMultiplicative: false));
                    any = true;
                }
            if (any) Touch(country, quiet: true);
            return any;
        }

        /// <summary>Name a source for breakdowns (a decision, a landmark, a dynamic modifier): given the country, its
        /// text. The first name a source gets stays. Ideas (Policy) are named by their idea without this.</summary>
        public static void NameSource(ModifierSource.SourceType type, uint id, System.Func<ushort, string> name)
        {
            if (!sourceNames.ContainsKey((type, id))) sourceNames[(type, id)] = name;
        }

        /// <summary>A source's name for the country (null: none known): an idea's name (bracketed code unfilled), else
        /// what NameSource gave it.</summary>
        public static string SourceName(ushort country, ModifierSource.SourceType type, uint id)
        {
            if (type == ModifierSource.SourceType.Policy && id < ideaShown.Count) return ideaShown[(int)id].name;
            return sourceNames.TryGetValue((type, id), out var f) ? f(country) : null;
        }

        /// <summary>A key's value from each of the country's sources (the breakdown of Sum), in a fixed order: source
        /// type, then id.</summary>
        public static List<(ModifierSource.SourceType type, uint id, FP value)> Sources(ushort country, string key)
        {
            var list = new List<(ModifierSource.SourceType, uint, FP)>();
            ushort mid = Id(key);
            if (system == null || mid == 0) return list;
            var sum = new SortedDictionary<(int, uint), FP>();
            system.ForEachCountryModifierWithInheritance(country, (source, _) =>
            {
                if (source.ModifierTypeId != mid) return;
                var k = ((int)source.Type, source.SourceID);
                sum[k] = (sum.TryGetValue(k, out FP v) ? v : FP.Zero) + source.Value;
            });
            foreach (var kv in sum)
                if (kv.Value != FP.Zero) list.Add(((ModifierSource.SourceType)kv.Key.Item1, kv.Key.Item2, kv.Value));
            return list;
        }

        /// <summary>Fire Changed for a country after SetSource.</summary>
        public static void NotifyChanged(ushort country) => Changed?.Invoke(country);

        static void Touch(ushort country, bool quiet)
        {
            version[country] = (version.TryGetValue(country, out int v) ? v : 0) + 1;
            if (!quiet) Changed?.Invoke(country);
        }

        // ---- queries ------------------------------------------------------------------------------------

        /// <summary>The sum of a key's values over the country's sources (0 without any).</summary>
        public static FP Sum(ushort country, ushort id) =>
            system == null || id == 0 ? FP.Zero : system.GetCountryModifier(country, id, FP.Zero);

        public static FP Sum(ushort country, string key) => Sum(country, Id(key));

        /// <summary>Product of (1 + value) over the country's sources of a multiplying key (1 without any).
        /// Cached per country until its modifiers change.</summary>
        public static FP Product(ushort country, ushort id)
        {
            if (system == null || id == 0) return FP.One;
            int v = version.TryGetValue(country, out int x) ? x : 0;
            if (products.TryGetValue((country, id), out var c) && c.version == v) return c.value;
            FP product = FP.One;
            system.ForEachCountryModifierWithInheritance(country, (source, _) =>
            {
                if (source.ModifierTypeId == id) product = product * (FP.One + source.Value);
            });
            products[(country, id)] = (v, product);
            return product;
        }

        public static FP Product(ushort country, string key) => Product(country, Id(key));

        // ---- save and load (Docs/save-load.md) ------------------------------------------------------------
        //
        // Section "ideas": each country's ideas and laws (by name, in the order held) and the timed ideas' end ticks.
        // The modifiers they give live in the engine's ModifierSystem, which the engine saves itself; but its sources
        // are keyed by data indices (an idea's index, a key's type id), so after every section has loaded AfterLoad
        // checks the sources this layer owns (ideas, the leader's traits, stability, landmarks) against the loaded
        // state and rebuilds only those that differ (a converter run between save and load). A source that already
        // matches is left alone, so a save made right after a load writes the same bytes.

        const int SaveVersion = 1;

        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.AfterSceneLoad)]
        static void RegisterSave()
        {
            if (!Hoi4.Hoi4Scenes.Active) return;
            Hoi4.SaveLoad.Hoi4Saves.Register("ideas", SaveVersion, Save, Load, missing: () =>
                ArchonLogger.LogWarning("Hoi4Modifiers: the save has no ideas; the ideas held before the load are kept", "game_saveload"));
            Hoi4.SaveLoad.Hoi4Saves.Loaded += AfterLoad;
        }

        static void Save(BinaryWriter w)
        {
            var countries = new List<ushort>(countryIdeas.Keys);
            countries.Sort();
            w.Write(countries.Count);
            foreach (ushort c in countries)
            {
                w.Write(c);
                var own = countryIdeas[c];
                w.Write(own.Count);
                foreach (int i in own) w.Write(ideaNames[i]);
            }
            var timed = new List<(ushort country, string idea, ulong tick)>();
            foreach (var kv in expiry) timed.Add((kv.Key.country, ideaNames[kv.Key.idea], kv.Value));
            timed.Sort((a, b) => a.country != b.country ? a.country.CompareTo(b.country) : string.CompareOrdinal(a.idea, b.idea));
            w.Write(timed.Count);
            foreach (var (country, idea, tick) in timed) { w.Write(country); w.Write(idea); w.Write(tick); }
        }

        static void Load(BinaryReader r, int version)
        {
            countryIdeas.Clear();
            expiry.Clear();
            int unknown = 0;
            int n = r.ReadInt32();
            for (int k = 0; k < n; k++)
            {
                ushort c = r.ReadUInt16();
                int count = r.ReadInt32();
                var own = new List<int>(count);
                for (int j = 0; j < count; j++)
                {
                    string idea = r.ReadString();
                    if (!ideaIndex.ContainsKey(idea)) unknown++;
                    int i = EnsureIdea(idea);
                    if (!own.Contains(i)) own.Add(i);
                }
                countryIdeas[c] = own;
            }
            int timed = r.ReadInt32();
            for (int k = 0; k < timed; k++)
            {
                ushort c = r.ReadUInt16();
                string idea = r.ReadString();
                ulong tick = r.ReadUInt64();
                if (ideaIndex.TryGetValue(idea, out int i) && countryIdeas.TryGetValue(c, out var own) && own.Contains(i))
                    expiry[(c, i)] = tick;
            }
            // held as AddIdea holds an idea the ideas file lacks: without modifiers, so has_idea still sees it
            if (unknown > 0)
                ArchonLogger.LogWarning($"Hoi4Modifiers: {unknown} held ideas of the save are not in {IdeasFile}; kept without modifiers", "game_saveload");
        }

        /// <summary>The index of an idea, made (without modifiers) when the ideas file lacks it.</summary>
        static int EnsureIdea(string idea)
        {
            if (ideaIndex.TryGetValue(idea, out int i)) return i;
            ideaIndex[idea] = i = ideaNames.Count;
            ideaNames.Add(idea);
            ideaModifiers.Add(new List<(ushort, FP)>());
            ideaListed.Add(System.Array.Empty<(string, double)>());
            ideaDesc.Add(null);
            ideaRules.Add(System.Array.Empty<(string, bool)>());
            ideaShown.Add((null, idea, null));
            return i;
        }

        /// <summary>After every section has loaded: the engine's sources of this layer checked against the loaded
        /// state and rebuilt where they differ, the cached products dropped, the law and advisor caches dropped, map
        /// labels of renamed countries placed again. Changed fires only for a country whose sources were rebuilt.</summary>
        static void AfterLoad()
        {
            if (system == null) return;
            products.Clear();
            version.Clear();
            var gs = Engine.ArchonEngine.Instance?.GameState;
            int count = gs?.Countries?.CountryCount ?? 0;
            var changed = new SortedSet<ushort>();
            for (int c = 1; c < count; c++)
                if (RepairIdeas((ushort)c)) changed.Add((ushort)c);
            Hoi4.Characters.Hoi4Characters.AfterLoad(changed, count);
            Hoi4Stability.AfterLoad(changed, count);
            Hoi4.Politics.Hoi4Laws.ClearCache();
            Hoi4.Politics.Hoi4Advisors.ClearCache();
            Hoi4Politics.AfterLoad();
            Hoi4Cosmetic.AfterLoad();
            foreach (ushort c in changed) { Touch(c, quiet: true); Changed?.Invoke(c); }
            if (changed.Count > 0)
                ArchonLogger.Log($"Hoi4Modifiers: after the load, the modifiers of {changed.Count} countries rebuilt (data changed since the save)", "game_saveload");
        }

        /// <summary>The country's idea (Policy) sources made to match the ideas it holds; true when any changed.</summary>
        static bool RepairIdeas(ushort country)
        {
            countryIdeas.TryGetValue(country, out var own);
            var present = new SortedSet<uint>();
            system.ForEachCountryModifierWithInheritance(country, (s, level) =>
            {
                if (level == ModifierScopeLevel.Country && s.Type == ModifierSource.SourceType.Policy) present.Add(s.SourceID);
            });
            bool changed = false;
            foreach (uint p in present)
                if (own == null || !own.Contains((int)p))
                {
                    system.RemoveCountryModifiersBySource(country, ModifierSource.SourceType.Policy, p);
                    changed = true;
                }
            if (own == null) return changed;
            var want = new List<(ushort, long)>();
            foreach (int i in own)
            {
                want.Clear();
                foreach (var (id, value) in ideaModifiers[i]) want.Add((id, value.RawValue));
                if (Matches(country, ModifierSource.SourceType.Policy, (uint)i, want)) continue;
                system.RemoveCountryModifiersBySource(country, ModifierSource.SourceType.Policy, (uint)i);
                AddIdea(country, i);
                changed = true;
            }
            return changed;
        }

        static bool Matches(ushort country, ModifierSource.SourceType type, uint id, List<(ushort, long)> want)
        {
            var have = new List<(ushort, long)>();
            system.ForEachCountryModifierBySource(country, type, id, s => have.Add((s.ModifierTypeId, s.Value.RawValue)));
            if (have.Count != want.Count) return false;
            have.Sort();
            var sorted = new List<(ushort, long)>(want);
            sorted.Sort();
            for (int i = 0; i < have.Count; i++) if (have[i] != sorted[i]) return false;
            return true;
        }

        /// <summary>Whether the country's source holds exactly these modifiers, as SetSource would set them.</summary>
        public static bool SourceIs(ushort country, ModifierSource.SourceType type, uint id, IEnumerable<KeyValuePair<string, FP>> modifiers)
        {
            if (system == null) return true;
            var want = new List<(ushort, long)>();
            if (modifiers != null)
                foreach (var kv in modifiers)
                {
                    ushort mid = Id(kv.Key);
                    if (mid != 0 && kv.Value != FP.Zero) want.Add((mid, kv.Value.RawValue));
                }
            return Matches(country, type, id, want);
        }

        /// <summary>After a load: SetSource only when the source differs from these modifiers; true when it changed.
        /// The caller fires Changed.</summary>
        public static bool EnsureSource(ushort country, ModifierSource.SourceType type, uint id, IEnumerable<KeyValuePair<string, FP>> modifiers)
        {
            if (system == null || country == 0) return false;
            var list = modifiers != null ? new List<KeyValuePair<string, FP>>(modifiers) : null;
            if (SourceIs(country, type, id, list)) return false;
            SetSource(country, type, id, list);
            return true;
        }
    }
}
