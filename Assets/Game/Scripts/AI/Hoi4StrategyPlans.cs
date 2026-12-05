using System.Collections.Generic;
using System.IO;
using Core;
using Core.Data;
using Core.Modding;
using Core.Recording;
using Scripting;
using Hoi4.Scripts;

namespace Hoi4.AI
{
    /// <summary>
    /// GAME: HOI4's AI strategy plans (common/ai_strategy_plans, converted to common/ai_strategy_plans.lua): the
    /// course an AI country follows. Its historical plan, or the alternative its AI behaviour game rule names, or the
    /// one a random start pick flagged (on_startup sets flags such as POL_AI_RANDOM_HISTORICAL when the rule is
    /// RANDOM, or DEFAULT with historical focus off). Docs/ai-settings.md step 3.
    ///
    /// A plan is on while its allowed and enable triggers hold and its abort doesn't; once on it stays on until abort
    /// holds (without an abort: until enable no longer holds). Checked each week on the country's focus day
    /// (Hoi4FocusAI), before its pick. Several plans may be on at once (HOI4 sums them). allowed is asked once a
    /// country, as HOI4 asks it at the game's start (its tag, DLC): the weekly check runs only enable and abort of the
    /// few plans each country is allowed, so it stays cheap in Lua.
    ///
    /// What an active plan does:
    /// - focuses: the focus AI takes the first focus of the plan's list that can be started now (the ones done or
    ///   blocked are passed over); with several plans offering one, a plan is picked at random by its weight. Only
    ///   when no plan offers one does the AI pick by the focuses' own weights, and then
    /// - focus_factors multiply those weights (0: never; Germany's historical plan rules out its other branches).
    /// - strategies (conquer, antagonize, declare_war) add to the war strategies the diplomacy AI sums
    ///   (Hoi4DiplomacyAI.WarIntents).
    /// - research, ideas and traits are read but not used yet (research AI, laws, advisors).
    ///
    /// The plans on are AI memory, saved as the section "strategy_plans" (a save without it re-evaluates them).
    /// </summary>
    public static class Hoi4StrategyPlans
    {
        const string LuaFile = "common/ai_strategy_plans.lua";

        public sealed class Plan
        {
            public string Name;
            public HashSet<string> Tags;                 // null: any country (its allowed trigger decides)
            public ScriptFunctionRef Allowed, Enable, Abort, WeightFunction;
            public double Weight = 1;
            public string[] Focuses = System.Array.Empty<string>();
            public readonly Dictionary<string, double> FocusFactors = new Dictionary<string, double>();
            public readonly Dictionary<string, double> Research = new Dictionary<string, double>();
            public readonly Dictionary<string, double> Ideas = new Dictionary<string, double>();
            public readonly Dictionary<string, double> Traits = new Dictionary<string, double>();
            public readonly List<(string type, string target, double value)> Strategies = new List<(string, string, double)>();
        }

        static readonly List<Plan> plans = new List<Plan>();
        static readonly Dictionary<string, int> byName = new Dictionary<string, int>();
        static bool loaded;
        // per country the plans on, by index, in the order they came on
        static readonly SortedDictionary<ushort, List<int>> active = new SortedDictionary<ushort, List<int>>();
        static readonly List<int> none = new List<int>();
        // per country the plans it is allowed (asked once: a country's tag doesn't change; a new one asks on its turn)
        static readonly Dictionary<ushort, int[]> allowedPlans = new Dictionary<ushort, int[]>();

        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetStatics()
        {
            plans.Clear();
            byName.Clear();
            active.Clear();
            allowedPlans.Clear();
            loaded = false;
        }

        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Register()
        {
            if (!Hoi4.Hoi4Scenes.Active) return;
            Hoi4.SaveLoad.Hoi4Saves.Register("strategy_plans", 1, Save, Load, missing: () => active.Clear());
        }

        public static IReadOnlyList<Plan> All { get { EnsureLoaded(); return plans; } }

        /// <summary>Reads the plans now (the loading screen) rather than at the first AI turn.</summary>
        public static void Preload() => EnsureLoaded();

        static bool EnsureLoaded()
        {
            if (loaded) return plans.Count > 0;
            if (!Hoi4Script.IsReady) return false;
            loaded = true;
            string path = DataFileResolver.Resolve(LuaFile);
            if (!File.Exists(path))
            {
                ArchonLogger.LogWarning($"Hoi4StrategyPlans: no {LuaFile} (run Tools/hoi4_convert.py); the AI follows no plans", "game_ai");
                return false;
            }
            Hoi4Script.Engine.SetFunction("ai_strategy_plan", (ref ScriptCall call) =>
            {
                var t = call.Table(1);
                if (call.String(0) is not string name || !t.IsValid) return;
                var p = new Plan
                {
                    Name = name, Allowed = t.Function("allowed"), Enable = t.Function("enable"), Abort = t.Function("abort"),
                    WeightFunction = t.Function("weight"), Weight = t["weight"].Number(1),
                };
                var tags = t.Table("tags");
                if (tags.IsValid)
                {
                    p.Tags = new HashSet<string>();
                    for (int i = 1; i <= tags.Length; i++) if (tags[i].String is string tag) p.Tags.Add(tag);
                }
                var focuses = t.Table("focuses");
                if (focuses.IsValid)
                {
                    var list = new List<string>();
                    for (int i = 1; i <= focuses.Length; i++) if (focuses[i].String is string f) list.Add(f);
                    p.Focuses = list.ToArray();
                }
                Factors(t.Table("focus_factors"), p.FocusFactors);
                Factors(t.Table("research"), p.Research);
                Factors(t.Table("ideas"), p.Ideas);
                Factors(t.Table("traits"), p.Traits);
                var strategies = t.Table("strategies");
                for (int i = 1; strategies.IsValid && i <= strategies.Length; i++)
                {
                    var s = strategies[i].Table;
                    if (s.IsValid && s[1].String is string type && s[2].String is string target) p.Strategies.Add((type, target, s[3].Number()));
                }
                byName[name] = plans.Count;
                plans.Add(p);
            });
            if (!Hoi4Script.Engine.RunFile(path))
                ArchonLogger.LogWarning($"Hoi4StrategyPlans: {LuaFile} failed: {Hoi4Script.Engine.LastError}", "game_ai");
            ArchonLogger.Log($"Hoi4StrategyPlans: {plans.Count} plans", "game_ai");
            return plans.Count > 0;
        }

        static void Factors(ScriptTable t, Dictionary<string, double> into)
        {
            if (!t.IsValid) return;
            var keys = new List<string>();
            t.FieldNames(keys);
            foreach (string k in keys) into[k] = t[k].Number(1);
        }

        // ---- which plans are on ----

        /// <summary>Turns the country's plans on and off (weekly, on its focus day, before the pick).</summary>
        public static void Update(ushort country)
        {
            if (!EnsureLoaded()) return;
            if (!allowedPlans.TryGetValue(country, out var allowed))
                allowedPlans[country] = allowed = Allowed(country);
            if (!active.TryGetValue(country, out var on)) on = null;
            if (on != null)   // plans on that it isn't allowed (a save from before a data change)
                for (int k = on.Count - 1; k >= 0; k--)
                    if (System.Array.IndexOf(allowed, on[k]) < 0) { Off(country, on, on[k], "not allowed"); if (!active.ContainsKey(country)) on = null; }
            foreach (int i in allowed)
            {
                var p = plans[i];
                bool isOn = on != null && on.Contains(i);
                bool enabled = Hoi4Script.Test(p.Enable, country);
                if (isOn)
                {
                    bool stop = p.Abort.IsValid ? Hoi4Script.Test(p.Abort, country) : !enabled;
                    if (stop) Off(country, on, i, p.Abort.IsValid ? "abort" : "no longer enabled");
                }
                else if (enabled && !(p.Abort.IsValid && Hoi4Script.Test(p.Abort, country)))
                {
                    if (on == null) active[country] = on = new List<int>();
                    on.Add(i);
                    SessionRecorder.Note("strategy_plan", "on", country, 0, 0, 0, p.Name);
                }
            }
        }

        static int[] Allowed(ushort country)
        {
            string tag = Hoi4Script.Country(country).Tag;
            var list = new List<int>();
            for (int i = 0; i < plans.Count; i++)
            {
                var p = plans[i];
                if (p.Tags != null && !p.Tags.Contains(tag)) continue;
                if (Hoi4Script.Test(p.Allowed, country)) list.Add(i);
            }
            return list.ToArray();
        }

        static void Off(ushort country, List<int> on, int plan, string why)
        {
            on.Remove(plan);
            if (on.Count == 0) active.Remove(country);
            SessionRecorder.Note("strategy_plan", "off", country, 0, 0, 0, $"{plans[plan].Name} ({why})");
        }

        /// <summary>The plans on for a country, by index into All.</summary>
        public static IReadOnlyList<int> On(ushort country) => active.TryGetValue(country, out var on) ? on : none;

        public static double WeightOf(Plan p, ushort country) => p.WeightFunction.IsValid ? Hoi4Script.Number(p.WeightFunction, country, 1) : p.Weight;

        // ---- what they ask ----

        /// <summary>The focus an active plan has the country take next: each plan's first listed focus that can start
        /// now, one plan picked by weight when several offer one; -1 when none does. why names the plan.</summary>
        public static int NextFocus(ushort country, Hoi4.Focus.Hoi4Focus focus, DeterministicRandom rng, out string why)
        {
            why = null;
            if (!active.TryGetValue(country, out var on)) return -1;
            List<(int focus, double weight, string plan)> offers = null;
            double total = 0;
            foreach (int i in on)
            {
                var p = plans[i];
                foreach (string id in p.Focuses)
                {
                    int f = focus.FocusIndex(country, id);
                    if (f < 0 || !focus.CanSelect(country, f)) continue;
                    double w = WeightOf(p, country);
                    if (w <= 0) break;
                    offers ??= new List<(int, double, string)>();
                    offers.Add((f, w, p.Name));
                    total += w;
                    break;
                }
            }
            if (offers == null) return -1;
            var pick = offers[offers.Count - 1];
            if (offers.Count > 1)
            {
                double roll = rng.NextInt(1 << 20) / (double)(1 << 20) * total;
                foreach (var o in offers) { roll -= o.weight; if (roll < 0) { pick = o; break; } }
            }
            why = offers.Count > 1 ? $"plan {pick.plan} (of {offers.Count} plans offering one)" : $"plan {pick.plan}";
            return pick.focus;
        }

        /// <summary>The product of the active plans' focus_factors for a focus (1 when none names it).</summary>
        public static double FocusFactor(ushort country, string focusId)
        {
            if (!active.TryGetValue(country, out var on)) return 1;
            double f = 1;
            foreach (int i in on) if (plans[i].FocusFactors.TryGetValue(focusId, out double x)) f *= x;
            return f;
        }

        /// <summary>The active plans' war strategies of these types: (type, target tag, value).</summary>
        public static IEnumerable<(string type, string target, double value)> Strategies(ushort country)
        {
            if (!active.TryGetValue(country, out var on)) yield break;
            foreach (int i in on) foreach (var s in plans[i].Strategies) yield return s;
        }

        // ---- saves ----

        static void Save(BinaryWriter w)
        {
            w.Write(active.Count);
            foreach (var kv in active)
            {
                w.Write(kv.Key);
                w.Write(kv.Value.Count);
                foreach (int i in kv.Value) w.Write(plans[i].Name);
            }
        }

        static void Load(BinaryReader r, int version)
        {
            EnsureLoaded();
            active.Clear();
            int n = r.ReadInt32();
            for (int k = 0; k < n; k++)
            {
                ushort c = r.ReadUInt16();
                int m = r.ReadInt32();
                var on = new List<int>();
                for (int j = 0; j < m; j++)
                {
                    string name = r.ReadString();
                    if (byName.TryGetValue(name, out int i)) on.Add(i);
                    else ArchonLogger.LogWarning($"Hoi4StrategyPlans: the save's plan {name} is no longer a plan", "game_ai");
                }
                if (on.Count > 0) active[c] = on;
            }
        }
    }
}
