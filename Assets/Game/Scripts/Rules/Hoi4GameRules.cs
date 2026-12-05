using System;
using System.Collections.Generic;
using System.IO;
using Core;
using Core.Commands;
using Core.Loaders;
using Core.Modding;
using Core.Recording;
using Newtonsoft.Json.Linq;

namespace Hoi4.Rules
{
    /// <summary>
    /// GAME: HOI4's game rules (Docs/ai-settings.md step 3): each rule's chosen option, what has_game_rule answers.
    /// The rules come from common/hoi4_game_rules.json5 (the converter, from common/game_rules): default, options in
    /// order with texts and required DLC, groups, and `uses`, how often the converted scripts ask the rule. The file
    /// also holds HOI4's game setup "historical focus" option as the rule historical_focus (ON / OFF), which
    /// is_historical_focus_on answers.
    ///
    /// Only choices other than the default are kept. A change is SetGameRuleCommand (recorded as a `rules` / `set`
    /// note); the choices are saved as the section "game_rules", and a save without it loads with every default.
    /// HOI4 fixes the rules before the game starts; here they can change in play, but what the scripts did with the
    /// old option stays done (on_startup picks, such as a RANDOM behaviour's flag, happen once), and triggers cached
    /// per country (a decision category's `allowed`) keep their first answer.
    ///
    /// Rule names compare case-insensitively (content asks both SWE_ai_behavior and SWE_AI_BEHAVIOR), options too.
    /// Rules with uses 0 have nothing behind them yet: the diplomacy rules (allow_*) need the diplomacy system to
    /// check them, others belong to content after Expansion Pass 1.
    /// </summary>
    public static class Hoi4GameRules
    {
        public const string File_ = "common/hoi4_game_rules.json5";
        public const string HistoricalFocus = "historical_focus";

        public sealed class Option
        {
            public string Name, Text, Desc, Dlc;
            /// <summary>Its DLC is owned (Hoi4Dlc), or it needs none.</summary>
            public bool Owned => Dlc == null || Hoi4Dlc.Owned(Dlc);
        }

        public sealed class Rule
        {
            public string Key, Default, Name, Desc, Dlc;
            public readonly List<Option> Options = new List<Option>();
            public readonly List<string> Groups = new List<string>();
            /// <summary>How often the converted scripts ask it: 0 means choosing it changes nothing yet.</summary>
            public int Uses;
            public Option Find(string option)
            {
                foreach (var o in Options) if (string.Equals(o.Name, option, StringComparison.OrdinalIgnoreCase)) return o;
                return null;
            }
        }

        static Dictionary<string, Rule> rules;
        static List<Rule> ordered;
        static readonly Dictionary<string, Rule> none = new Dictionary<string, Rule>();
        static readonly List<Rule> noneList = new List<Rule>();
        static readonly SortedDictionary<string, string> chosen = new SortedDictionary<string, string>(StringComparer.Ordinal);

        /// <summary>Changes with every choice: caches of rule answers compare it.</summary>
        public static int Version { get; private set; }

        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.SubsystemRegistration)]
        static void Reset() { rules = null; ordered = null; chosen.Clear(); Version = 0; }

        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Register()
        {
            if (!Hoi4.Hoi4Scenes.Active) return;
            Hoi4.SaveLoad.Hoi4Saves.Register("game_rules", 1, Save, Load, missing: () => { chosen.Clear(); Version++; NoteInForce("loaded (none saved)"); });
        }

        // ---- reading ----

        /// <summary>Every rule, by key.</summary>
        public static IReadOnlyList<Rule> All { get { Ensure(); return ordered ?? noneList; } }

        /// <summary>A rule by key (any case), or null.</summary>
        public static Rule Get(string key)
        {
            Ensure();
            return key != null && (rules ?? none).TryGetValue(key, out var r) ? r : null;
        }

        /// <summary>The rule's option in force (its default unless chosen); null for an unknown rule.</summary>
        public static string OptionOf(string key)
        {
            var r = Get(key);
            if (r == null) return null;
            return chosen.TryGetValue(r.Key, out var o) ? o : r.Default;
        }

        /// <summary>has_game_rule: the rule's option in force is this one.</summary>
        public static bool Has(string key, string option) => string.Equals(OptionOf(key), option, StringComparison.OrdinalIgnoreCase);

        /// <summary>is_historical_focus_on.</summary>
        public static bool IsHistoricalFocusOn => !string.Equals(OptionOf(HistoricalFocus), "OFF", StringComparison.OrdinalIgnoreCase);

        /// <summary>The rules chosen away from their default, rule -> option.</summary>
        public static IReadOnlyDictionary<string, string> Chosen => chosen;

        // ---- choosing ----

        /// <summary>Why the option can't be chosen, or null.</summary>
        public static string WhyNot(string key, string option)
        {
            var r = Get(key);
            if (r == null) return $"no game rule {key}";
            var o = r.Find(option);
            if (o == null) return $"{r.Key} has no option {option} (options: {string.Join(", ", r.Options.ConvertAll(x => x.Name))})";
            if (!o.Owned) return $"{r.Key} {o.Name} needs the DLC {o.Dlc}";
            if (r.Dlc != null && !Hoi4Dlc.Owned(r.Dlc)) return $"{r.Key} needs the DLC {r.Dlc}";
            return null;
        }

        /// <summary>Chooses an option (SetGameRuleCommand); the default removes the choice.</summary>
        public static void Set(string key, string option)
        {
            var r = Get(key);
            var o = r?.Find(option);
            if (o == null) return;
            if (string.Equals(o.Name, r.Default, StringComparison.OrdinalIgnoreCase)) chosen.Remove(r.Key);
            else chosen[r.Key] = o.Name;
            Version++;
            SessionRecorder.Note("rules", "set", 0, 0, 0, 0, $"{r.Key} = {o.Name}");
        }

        // ---- data and saves ----

        static void Ensure()
        {
            if (rules != null) return;
            var map = new Dictionary<string, Rule>(StringComparer.OrdinalIgnoreCase);
            if (!DataFileResolver.IsInitialized) return; // asked too early: no rules yet (not cached), read once it is known
            string path = DataFileResolver.Resolve(File_);
            if (File.Exists(path) && Json5Loader.LoadJson5File(path)["rules"] is JObject all)
                foreach (var p in all.Properties())
                {
                    if (!(p.Value is JObject v)) continue;
                    var r = new Rule
                    {
                        Key = p.Name, Default = (string)v["default"], Name = (string)v["name"], Desc = (string)v["desc"],
                        Dlc = (string)v["dlc"], Uses = (int?)v["uses"] ?? 0,
                    };
                    if (v["options"] is JArray opts)
                        foreach (var t in opts)
                            r.Options.Add(new Option { Name = (string)t["name"], Text = (string)t["text"], Desc = (string)t["desc"], Dlc = (string)t["dlc"] });
                    if (v["groups"] is JArray groups) foreach (var g in groups) r.Groups.Add((string)g);
                    if (r.Default == null && r.Options.Count > 0) r.Default = r.Options[0].Name;
                    map[r.Key] = r;
                }
            rules = map;
            ordered = new List<Rule>(map.Values);
            ordered.Sort((a, b) => string.CompareOrdinal(a.Key, b.Key));
            ArchonLogger.Log($"Hoi4GameRules: {ordered.Count} rules", "game_script");
        }

        static void Save(BinaryWriter w)
        {
            w.Write(chosen.Count);
            foreach (var kv in chosen) { w.Write(kv.Key); w.Write(kv.Value); }
        }

        static void Load(BinaryReader r, int version)
        {
            chosen.Clear();
            int n = r.ReadInt32();
            for (int i = 0; i < n; i++)
            {
                string key = r.ReadString(), option = r.ReadString();
                var rule = Get(key);
                var o = rule?.Find(option);
                if (o == null) { ArchonLogger.LogWarning($"Hoi4GameRules: the save's {key} = {option} is no longer a rule's option", "game_script"); continue; }
                if (!string.Equals(o.Name, rule.Default, StringComparison.OrdinalIgnoreCase)) chosen[rule.Key] = o.Name;
            }
            Version++;
            NoteInForce("loaded");
        }

        /// <summary>A `rules` / `set` note of every rule chosen away from its default (the recorder's start, a load).</summary>
        public static void NoteInForce(string why)
        {
            var parts = new List<string>();
            foreach (var kv in chosen) parts.Add($"{kv.Key} = {kv.Value}");
            SessionRecorder.Note("rules", "set", 0, 0, 0, 0, $"{why}: " + (parts.Count == 0 ? "every rule at its default" : string.Join(", ", parts)));
        }
    }

    /// <summary>Choose a game rule's option (Hoi4GameRules): the default clears the choice.</summary>
    public sealed class SetGameRuleCommand : BaseCommand
    {
        public string Rule = "", Option = "";

        public override bool Validate(GameState gameState) => Hoi4GameRules.WhyNot(Rule, Option) == null;
        public override void Execute(GameState gameState) => Hoi4GameRules.Set(Rule, Option);
        public override void Undo(GameState gameState) { }
        public override void Serialize(BinaryWriter w) { w.Write(Rule ?? ""); w.Write(Option ?? ""); }
        public override void Deserialize(BinaryReader r) { Rule = r.ReadString(); Option = r.ReadString(); }
    }
}
