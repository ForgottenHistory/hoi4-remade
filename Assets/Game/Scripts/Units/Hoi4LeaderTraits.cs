using System.Collections.Generic;
using Core;
using Core.Loaders;
using Core.Modding;
using Newtonsoft.Json.Linq;
using FP = Core.Data.FixedPoint64;

namespace Hoi4.Units
{
    /// <summary>A land commander trait (HOI4 common/unit_leader): what it adds to the commander's skills, how it skews
    /// level-ups, and its modifiers.</summary>
    public sealed class Hoi4LeaderTrait
    {
        public string Id, Name;
        public string Kind;            // "land", "corps_commander" or "field_marshal" (HOI4's type)
        public bool Personality;       // trait_type personality_trait: a field marshal passes it down at full strength
        public int Attack, Defense, Planning, Logistics;                        // added to the commander's skills
        public FP AttackWeight, DefenseWeight, PlanningWeight, LogisticsWeight; // *_skill_factor: level-up weights
        public JObject Modifier;       // its divisions' modifiers (numbers; "terrain": {terrain: {attack, defence, movement}})
        public JObject FieldMarshal;   // field_marshal_modifier: only while leading an army group
        public JObject Corps;          // corps_commander_modifier (max_commander_army_size)
        public JObject Own;            // non_shared_modifier: the commander alone (experience_gain_factor)
    }

    /// <summary>
    /// GAME: what land commanders' skill levels and traits do (common/hoi4_leader_traits.json5, written by the
    /// converter from common/unit_leader):
    /// - Levels: the experience a commander at skill level N needs to reach N+1 (100, 300, 500, 1000... up to level 10).
    /// - Skills: one level's modifiers per skill; a commander's level L gives L times them (HOI4's skill files are
    ///   linear: attack offence +2.5%, defense defence +2.5%, planning planning_speed +5% and max_planning +2%,
    ///   logistics supply_consumption_factor -2.5%).
    /// - Traits by name (Hoi4LeaderTrait).
    /// Missing file: no traits, no skill effects (commanders do nothing).
    /// </summary>
    public static class Hoi4LeaderTraits
    {
        const string File = "common/hoi4_leader_traits.json5";
        static Dictionary<string, Hoi4LeaderTrait> traits;
        static int[] levels;
        static JObject skills;

        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.SubsystemRegistration)]
        static void Reset() { traits = null; levels = null; skills = null; }

        /// <summary>The trait, or null when the file lacks it (or isn't there).</summary>
        public static Hoi4LeaderTrait Get(string id)
        {
            Load();
            return id != null && traits != null && traits.TryGetValue(id, out var t) ? t : null;
        }

        /// <summary>The highest skill level (one above the last level's cost).</summary>
        public static int MaxLevel { get { Load(); return levels != null ? levels.Length + 1 : 1; } }

        /// <summary>Experience a commander at this skill level needs for the next; 0 at the top.</summary>
        public static int LevelCost(int level)
        {
            Load();
            return levels != null && level >= 1 && level <= levels.Length ? levels[level - 1] : 0;
        }

        /// <summary>One level's modifiers of a skill ("attack", "defense", "planning", "logistics"); null: none.</summary>
        public static JObject Skill(string skill)
        {
            Load();
            return skills?[skill] as JObject;
        }

        static void Load()
        {
            if (traits != null || !DataFileResolver.IsInitialized) return;
            traits = new Dictionary<string, Hoi4LeaderTrait>();
            string path = DataFileResolver.Resolve(File);
            if (!System.IO.File.Exists(path))
            {
                ArchonLogger.LogWarning($"Hoi4LeaderTraits: no {File} (run Tools/hoi4_convert.py), commanders have no effect", "game_units");
                return;
            }
            var root = Json5Loader.LoadJson5File(path);
            levels = root["levels"]?.ToObject<int[]>() ?? new int[0];
            skills = root["skills"] as JObject;
            if (root["traits"] is JObject all)
                foreach (var p in all.Properties())
                {
                    if (!(p.Value is JObject t)) continue;
                    var sk = t["skills"] as JObject;
                    var wt = t["weights"] as JObject;
                    traits[p.Name] = new Hoi4LeaderTrait
                    {
                        Id = p.Name,
                        Name = (string)t["name"] ?? p.Name,
                        Kind = (string)t["kind"] ?? "land",
                        Personality = (bool?)t["personality"] ?? false,
                        Attack = (int?)sk?["attack"] ?? 0, Defense = (int?)sk?["defense"] ?? 0,
                        Planning = (int?)sk?["planning"] ?? 0, Logistics = (int?)sk?["logistics"] ?? 0,
                        AttackWeight = Num(wt?["attack"]), DefenseWeight = Num(wt?["defense"]),
                        PlanningWeight = Num(wt?["planning"]), LogisticsWeight = Num(wt?["logistics"]),
                        Modifier = t["modifier"] as JObject,
                        FieldMarshal = t["field_marshal"] as JObject,
                        Corps = t["corps"] as JObject,
                        Own = t["own"] as JObject,
                    };
                }
        }

        public static FP Num(JToken t) =>
            t != null && (t.Type == JTokenType.Float || t.Type == JTokenType.Integer) ? FP.FromDouble((double)t) : FP.Zero;
    }
}
