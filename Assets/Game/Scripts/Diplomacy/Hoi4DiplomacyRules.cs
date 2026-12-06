using System.Collections.Generic;
using System.IO;
using Core.Loaders;
using Core.Modding;
using Newtonsoft.Json.Linq;
using FP = Core.Data.FixedPoint64;

namespace Hoi4.Diplomacy
{
    /// <summary>
    /// GAME: HOI4's diplomacy rules and 1936 start as the converter wrote them (common/hoi4_diplomacy.json5,
    /// Tools/hoi4_diplomacy.py): NDiplomacy defines, ideology rules and tension thresholds, war goal types,
    /// autonomy levels, opinion modifier types, faction templates and the start. Read once; Docs/diplomacy.md has
    /// what each rule does.
    /// </summary>
    public static class Hoi4DiplomacyRules
    {
        const string File = "common/hoi4_diplomacy.json5";

        public sealed class Ideology
        {
            public readonly Dictionary<string, bool> Rules = new Dictionary<string, bool>();
            public FP WarImpact = FP.One, FactionImpact = FP.One;
            public readonly Dictionary<string, FP> Modifiers = new Dictionary<string, FP>();
            public readonly List<string> FactionNames = new List<string>();
            public bool Rule(string rule, bool fallback = true) => Rules.TryGetValue(rule, out bool v) ? v : fallback;
            public FP Modifier(string key) => Modifiers.TryGetValue(key, out FP v) ? v : FP.Zero;
        }

        public sealed class WarGoalType
        {
            public string Name, Shown;  // Shown: the localised name ("Conquer")
            public FP Base, PerState, Threat;
            public int ExpireMonths;
            public bool ScriptOnly;
            public readonly List<string> Takes = new List<string>();
        }

        public sealed class Autonomy
        {
            public string Id;
            public bool Puppet;
            public FP MinFreedom;
        }

        public sealed class OpinionType
        {
            public string Name, Shown;  // Shown: the localised name (null: none)
            public FP Value, Decay;     // decay: points a month towards 0
            public int Days;            // timed: gone after this many days (0: not timed)
        }

        public sealed class StartFaction { public string Template, Name, Leader; public List<string> Members = new List<string>(); }
        public sealed class StartSubject { public string Overlord, Subject, Autonomy; public FP Freedom; }
        public sealed class StartWar { public string Attacker, Defender, Goal; }
        public sealed class StartGoal { public string Holder, Target, Type; }
        public sealed class StartOpinionModifier { public string From, To, Modifier; }

        static readonly Dictionary<string, FP> defines = new Dictionary<string, FP>();
        static readonly Dictionary<string, Ideology> ideologies = new Dictionary<string, Ideology>();
        static readonly Dictionary<string, WarGoalType> wargoals = new Dictionary<string, WarGoalType>();
        static readonly Dictionary<string, Autonomy> autonomy = new Dictionary<string, Autonomy>();
        static readonly Dictionary<string, OpinionType> opinion = new Dictionary<string, OpinionType>();
        static readonly Dictionary<string, string> templates = new Dictionary<string, string>();
        static readonly Dictionary<string, string> factionNames = new Dictionary<string, string>();

        public static readonly List<StartFaction> StartFactions = new List<StartFaction>();
        public static readonly List<StartSubject> StartSubjects = new List<StartSubject>();
        public static readonly List<(string, string)> StartGuarantees = new List<(string, string)>();
        public static readonly List<(string, string)> StartPacts = new List<(string, string)>();
        public static readonly List<(string, string)> StartAccess = new List<(string, string)>();
        public static readonly List<StartWar> StartWars = new List<StartWar>();
        public static readonly List<StartGoal> StartGoals = new List<StartGoal>();
        public static readonly List<StartOpinionModifier> StartOpinion = new List<StartOpinionModifier>();
        public static readonly Dictionary<string, Dictionary<string, bool>> StartRules = new Dictionary<string, Dictionary<string, bool>>();

        public static bool IsLoaded { get; private set; }

        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.SubsystemRegistration)]
        static void Reset()
        {
            IsLoaded = false;
            defines.Clear(); ideologies.Clear(); wargoals.Clear(); autonomy.Clear(); opinion.Clear(); templates.Clear(); factionNames.Clear();
            StartFactions.Clear(); StartSubjects.Clear(); StartGuarantees.Clear(); StartPacts.Clear(); StartAccess.Clear();
            StartWars.Clear(); StartGoals.Clear(); StartOpinion.Clear(); StartRules.Clear();
        }

        /// <summary>Read the file (once). False when it is missing: diplomacy then runs on the defaults here.</summary>
        public static bool Load()
        {
            if (IsLoaded) return true;
            IsLoaded = true;
            string path = DataFileResolver.Resolve(File);
            if (path == null || !System.IO.File.Exists(path))
            {
                ArchonLogger.LogWarning($"Hoi4DiplomacyRules: {File} not found; rerun Tools/hoi4_convert.py", "game_diplomacy");
                return false;
            }
            var root = Json5Loader.LoadJson5File(path);
            if (root["defines"] is JObject d)
                foreach (var p in d.Properties()) defines[p.Name] = Num(p.Value);
            if (root["ideologies"] is JObject ideo)
                foreach (var p in ideo.Properties())
                {
                    var o = (JObject)p.Value;
                    var i = new Ideology { WarImpact = Num(o["war_impact"], 1), FactionImpact = Num(o["faction_impact"], 1) };
                    if (o["rules"] is JObject r) foreach (var q in r.Properties()) i.Rules[q.Name] = q.Value.Value<bool>();
                    if (o["modifiers"] is JObject m) foreach (var q in m.Properties()) i.Modifiers[q.Name] = Num(q.Value);
                    if (o["faction_names"] is JArray n) foreach (var q in n) i.FactionNames.Add(q.Value<string>());
                    ideologies[p.Name] = i;
                }
            if (root["wargoals"] is JObject wg)
                foreach (var p in wg.Properties())
                {
                    var o = (JObject)p.Value;
                    var t = new WarGoalType
                    {
                        Name = p.Name, Shown = o["name"]?.Value<string>() ?? p.Name, Base = Num(o["base"]), PerState = Num(o["per_state"]), Threat = Num(o["threat"]),
                        ExpireMonths = (int)(o["expire"]?.Value<double>() ?? 0), ScriptOnly = o["script_only"]?.Value<bool>() ?? false,
                    };
                    if (o["takes"] is JArray takes) foreach (var q in takes) t.Takes.Add(q.Value<string>());
                    wargoals[p.Name] = t;
                }
            if (root["autonomy"] is JObject au)
                foreach (var p in au.Properties())
                    autonomy[p.Name] = new Autonomy { Id = p.Name, Puppet = p.Value["puppet"]?.Value<bool>() ?? true, MinFreedom = Num(p.Value["min_freedom"]) };
            if (root["opinion"] is JObject op)
                foreach (var p in op.Properties())
                    opinion[p.Name] = new OpinionType
                    {
                        Name = p.Name, Shown = p.Value["name"]?.Value<string>(), Value = Num(p.Value["value"]), Decay = Num(p.Value["decay"]),
                        Days = (int)(p.Value["days"]?.Value<double>() ?? 0),
                    };
            if (root["faction_templates"] is JObject ft)
                foreach (var p in ft.Properties()) templates[p.Name] = p.Value.Value<string>();
            if (root["faction_names"] is JObject fn)
                foreach (var p in fn.Properties()) factionNames[p.Name] = p.Value.Value<string>();

            if (root["start"] is JObject s)
            {
                foreach (var f in Items(s["factions"]))
                {
                    var sf = new StartFaction { Template = f["template"]?.Value<string>(), Name = f["name"]?.Value<string>(), Leader = f["leader"]?.Value<string>() };
                    foreach (var m in Items(f["members"])) sf.Members.Add(m.Value<string>());
                    StartFactions.Add(sf);
                }
                foreach (var e in Items(s["subjects"]))
                    StartSubjects.Add(new StartSubject
                    {
                        Overlord = e["overlord"]?.Value<string>(), Subject = e["subject"]?.Value<string>(),
                        Autonomy = e["autonomy"]?.Value<string>(), Freedom = Num(e["freedom"]),
                    });
                Pairs(s["guarantees"], StartGuarantees);
                Pairs(s["pacts"], StartPacts);
                Pairs(s["access"], StartAccess);
                foreach (var e in Items(s["wars"]))
                    StartWars.Add(new StartWar { Attacker = e["attacker"]?.Value<string>(), Defender = e["defender"]?.Value<string>(), Goal = e["goal"]?.Value<string>() });
                foreach (var e in Items(s["wargoals"]))
                    StartGoals.Add(new StartGoal { Holder = e["holder"]?.Value<string>(), Target = e["target"]?.Value<string>(), Type = e["type"]?.Value<string>() });
                foreach (var e in Items(s["opinion"]))
                    StartOpinion.Add(new StartOpinionModifier { From = e["from"]?.Value<string>(), To = e["to"]?.Value<string>(), Modifier = e["modifier"]?.Value<string>() });
                if (s["rules"] is JObject rules)
                    foreach (var p in rules.Properties())
                    {
                        var set = new Dictionary<string, bool>();
                        foreach (var q in ((JObject)p.Value).Properties()) set[q.Name] = q.Value.Value<bool>();
                        StartRules[p.Name] = set;
                    }
            }
            ArchonLogger.Log($"Hoi4DiplomacyRules: {wargoals.Count} war goal types, {autonomy.Count} autonomy levels, " +
                             $"{opinion.Count} opinion modifiers; start: {StartFactions.Count} factions, {StartSubjects.Count} subjects, " +
                             $"{StartGuarantees.Count} guarantees, {StartWars.Count} wars", "game_diplomacy");
            return true;
        }

        static IEnumerable<JToken> Items(JToken t) => t is JArray a ? a : (IEnumerable<JToken>)new JToken[0];

        static void Pairs(JToken t, List<(string, string)> into)
        {
            foreach (var p in Items(t))
                if (p is JArray a && a.Count == 2) into.Add((a[0].Value<string>(), a[1].Value<string>()));
        }

        static FP Num(JToken t, double fallback = 0) => FP.FromDouble(t != null && t.Type != JTokenType.Null ? t.Value<double>() : fallback);

        /// <summary>A define (NDefines.NDiplomacy and the AI's), or the fallback when the file lacks it.</summary>
        public static FP Define(string key, double fallback) => defines.TryGetValue(key, out FP v) ? v : FP.FromDouble(fallback);

        /// <summary>An ideology group's rules (null: unknown, every rule allowed).</summary>
        public static Ideology IdeologyOf(string group) => group != null && ideologies.TryGetValue(group, out var i) ? i : null;

        public static WarGoalType WarGoal(string type) => type != null && wargoals.TryGetValue(type, out var t) ? t : null;

        /// <summary>Whether the file gave any war goal types (without it, a saved type can't be checked).</summary>
        public static bool HasWarGoalTypes => wargoals.Count > 0;

        public static Autonomy AutonomyLevel(string id) => id != null && autonomy.TryGetValue(id, out var a) ? a : null;

        public static OpinionType Opinion(string name) => name != null && opinion.TryGetValue(name, out var o) ? o : null;

        /// <summary>A faction name key's text (create_faction, set_faction_name); the key itself when unknown.</summary>
        public static string FactionNameText(string key) => key != null && factionNames.TryGetValue(key, out var n) ? n : key;

        /// <summary>A faction template's name (null: unknown template).</summary>
        public static string TemplateName(string template) => template != null && templates.TryGetValue(template, out var n) ? n : null;
    }
}
