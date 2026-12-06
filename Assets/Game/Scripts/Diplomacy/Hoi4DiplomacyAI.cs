using System.Collections.Generic;
using System.IO;
using Core.Modding;
using Core.Recording;
using Hoi4.Map;
using Hoi4.Modifiers;
using Hoi4.Scripts;
using Scripting;
using Utils;

namespace Hoi4.Diplomacy
{
    /// <summary>
    /// GAME: the AI's own war goals and war declarations (Docs/diplomacy.md, "AI"), through the same commands as the
    /// player (JustifyWarGoalCommand, Hoi4DeclareWarCommand).
    ///
    /// What steers it is HOI4's: the AI strategies of common/ai_strategy that name war (conquer, declare_war,
    /// antagonize), converted to common/ai_strategies.lua. A strategy is on while its allowed and enable triggers hold,
    /// and stays on until its abort trigger holds (or, with abort_when_not_enabled or without an abort trigger, until
    /// enable stops holding). The values of the strategies on add up per target country.
    /// - Justify (each country weekly, at most one justification at a time): the target with the highest conquer +
    ///   antagonize + declare_war above 0 it holds no war goal on, isn't at war with and may justify on
    ///   (Hoi4Diplomacy.CanJustify: tension, pacts, political power). HOI4's GENERATE_WARGOAL_THREAT_BASELINE (1.0)
    ///   minus GENERATE_WARGOAL_ANTAGONIZE_SCALE (0.35) x value (in whole points) puts the tension the AI needs below 0
    ///   for any positive value, so only the country's own justification rules hold it back. A take_state goal on the
    ///   target's states the country has a core or claim on, else one state bordering its own.
    /// - Declare (each country with a war goal, daily: a real game's AI declares the day a goal is ready, see below):
    ///   score = DILPOMATIC_ACTION_DECLARE_WAR_WARGOAL_BASE (50) + declare_war + conquer values, plus
    ///   DECLARE_WAR_RELATIVE_FORCE_FACTOR (0.5) x 100 x (strength ratio - 1, within -1..1), the ratio being the
    ///   division strength of the country and its subjects over that of everyone who would defend (Hoi4Diplomacy.
    ///   WouldDefend: the target, its subjects, faction and guarantors) plus the enemies it already fights (a real game:
    ///   Germany declared on Czechoslovakia counting only it, and France, Poland and Romania joined by their
    ///   guarantees and won); a capitulated country declares nothing; x DECLARE_WAR_NOT_NEIGHBOR_FACTOR
    ///   (0.25) when they don't border. Declares at DeclareAt (50) or more: an even fight with a neighbour it holds a
    ///   goal on. The score's shape follows the defines' names; HOI4's own formula is in its code, not measured.
    ///   Not modelled: HOI4's front readiness check (DECLARE_WAR_MIN_FRONT_SIZE...).
    /// Measured (reference workspace, vanilla_ger_1936, an AI Germany): of 14 war goals the AI got, 11 were declared on
    /// the same day, Norway after 31 days, Yugoslavia after 71, Iraq (England) after 11.
    /// </summary>
    public static class Hoi4DiplomacyAI
    {
        const string LuaFile = "common/ai_strategies.lua";
        static int StrategyDays => Hoi4.AI.Hoi4AIDefines.Acting.Diplomacy.StrategyDays;
        public static double DeclareAt => Hoi4.AI.Hoi4AIDefines.Acting.Diplomacy.DeclareAt;

        sealed class Strategy
        {
            public string Name;
            public HashSet<string> Tags;        // null: any country (its allowed trigger decides)
            public bool AbortWhenNotEnabled;
            public ScriptFunctionRef Allowed, Enable, Abort;
            public readonly List<(string type, string target, double value)> Plans = new List<(string, string, double)>();
        }

        static readonly List<Strategy> strategies = new List<Strategy>();
        static bool loaded;
        // per country the strategies on, by index (sorted: the values add up in the same order before and after a load)
        static readonly Dictionary<ushort, SortedSet<int>> active = new Dictionary<ushort, SortedSet<int>>();
        // a save's strategies on, by name and occurrence, read before the strategies were (EnsureLoaded applies them)
        static Dictionary<ushort, List<(string name, int nth)>> pendingActive;

        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetStatics()
        {
            strategies.Clear();
            active.Clear();
            pendingActive = null;
            loaded = false;
        }

        // ---- saves (Docs/save-load.md) --------------------------------------------------------------------------
        // The section "diplomacy_ai": the AI's memory, each country's strategies on (a strategy stays on until its
        // abort trigger holds, so they can't be worked out again from the triggers alone). By name and occurrence (the
        // nth strategy of that name), as the file's order may change.

        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.AfterSceneLoad)]
        static void RegisterSave()
        {
            if (!Hoi4.Hoi4Scenes.Active) return;
            Hoi4.SaveLoad.Hoi4Saves.Register("diplomacy_ai", 1, Save, Load, missing: () => { active.Clear(); pendingActive = null; });
        }

        static void Save(BinaryWriter w)
        {
            var named = pendingActive ?? Named();
            var countries = new List<ushort>(named.Keys);
            countries.Sort();
            int count = 0;
            foreach (ushort c in countries) if (named[c].Count > 0) count++;
            w.Write(count);
            foreach (ushort c in countries)
            {
                var list = named[c];
                if (list.Count == 0) continue;
                w.Write(c);
                w.Write(list.Count);
                foreach (var (name, nth) in list) { w.Write(name ?? ""); w.Write(nth); }
            }
        }

        static void Load(BinaryReader r, int version)
        {
            active.Clear();
            var named = new Dictionary<ushort, List<(string, int)>>();
            int n = r.ReadInt32();
            for (int i = 0; i < n; i++)
            {
                ushort c = r.ReadUInt16();
                int m = r.ReadInt32();
                var list = new List<(string, int)>();
                for (int k = 0; k < m; k++) list.Add((r.ReadString(), r.ReadInt32()));
                named[c] = list;
            }
            pendingActive = named;
            if (loaded) ApplyPending();   // else EnsureLoaded applies them once the strategies are read
        }

        /// <summary>Each country's strategies on as (name, occurrence), in index order.</summary>
        static Dictionary<ushort, List<(string, int)>> Named()
        {
            var nth = new int[strategies.Count];
            var seen = new Dictionary<string, int>();
            for (int i = 0; i < strategies.Count; i++)
            {
                seen.TryGetValue(strategies[i].Name ?? "", out int k);
                nth[i] = k;
                seen[strategies[i].Name ?? ""] = k + 1;
            }
            var named = new Dictionary<ushort, List<(string, int)>>();
            foreach (var kv in active)
            {
                var list = new List<(string, int)>();
                foreach (int i in kv.Value) list.Add((strategies[i].Name ?? "", nth[i]));
                named[kv.Key] = list;
            }
            return named;
        }

        static void ApplyPending()
        {
            var named = pendingActive;
            pendingActive = null;
            active.Clear();
            if (named == null) return;
            var index = new Dictionary<(string, int), int>();
            var seen = new Dictionary<string, int>();
            for (int i = 0; i < strategies.Count; i++)
            {
                string name = strategies[i].Name ?? "";
                seen.TryGetValue(name, out int k);
                index[(name, k)] = i;
                seen[name] = k + 1;
            }
            foreach (var kv in named)
            {
                var on = new SortedSet<int>();
                foreach (var key in kv.Value)
                {
                    if (index.TryGetValue(key, out int i)) on.Add(i);
                    else ArchonLogger.LogWarning($"Hoi4DiplomacyAI: the save's AI strategy {key.Item1} is no longer in {LuaFile}; skipped", "game_diplomacy");
                }
                if (on.Count > 0) active[kv.Key] = on;
            }
        }

        static bool EnsureLoaded()
        {
            if (loaded) return strategies.Count > 0;
            if (!Hoi4Script.IsReady) return false;
            loaded = true;
            string path = DataFileResolver.Resolve(LuaFile);
            if (!File.Exists(path))
            {
                ArchonLogger.LogWarning($"Hoi4DiplomacyAI: no {LuaFile} (run Tools/hoi4_convert.py); the AI justifies no war goals of its own", "game_diplomacy");
                return false;
            }
            Hoi4Script.Engine.SetFunction("ai_strategy", (ref ScriptCall call) =>
            {
                var t = call.Table(1);
                if (call.String(0) is not string name || !t.IsValid) return;
                var s = new Strategy
                {
                    Name = name, AbortWhenNotEnabled = t.Bool("abort_when_not_enabled"),
                    Allowed = t.Function("allowed"), Enable = t.Function("enable"), Abort = t.Function("abort"),
                };
                var tags = t.Table("tags");
                if (tags.IsValid)
                {
                    s.Tags = new HashSet<string>();
                    for (int i = 1; i <= tags.Length; i++) if (tags[i].String is string tag) s.Tags.Add(tag);
                }
                var plans = t.Table("plans");
                for (int i = 1; plans.IsValid && i <= plans.Length; i++)
                {
                    var p = plans[i].Table;
                    if (p.IsValid && p[1].String is string type && p[2].String is string target) s.Plans.Add((type, target, p[3].Number()));
                }
                strategies.Add(s);
            });
            if (!Hoi4Script.Engine.RunFile(path))
                ArchonLogger.LogWarning($"Hoi4DiplomacyAI: {LuaFile} failed: {Hoi4Script.Engine.LastError}", "game_diplomacy");
            if (pendingActive != null) ApplyPending();   // a save loaded before the strategies were read
            return strategies.Count > 0;
        }

        /// <summary>The day's AI diplomacy (every AI country but the player's): strategies and justifications weekly,
        /// declarations daily.</summary>
        public static void SimulateDay(int day, ushort human)
        {
            if (!Hoi4Diplomacy.IsReady || !EnsureLoaded()) return;
            var countries = new List<ushort>(Hoi4Script.ExistingCountries());
            foreach (ushort c in countries)
            {
                if (c == human) continue;
                using var acting = Hoi4.AI.Hoi4AIDefines.Act(c); // the AI values of this country's turn
                if (c % Hoi4.AI.Hoi4AIDefines.For(c).Diplomacy.StrategyDays == day % Hoi4.AI.Hoi4AIDefines.For(c).Diplomacy.StrategyDays)   // weekly, a seventh of the countries a day
                {
                    UpdateStrategies(c);
                    Justify(c);
                }
            }
            // declarations: only countries holding a goal (few), so daily costs next to nothing
            var holders = new SortedSet<ushort>();
            foreach (var g in Hoi4Diplomacy.Goals) if (g.Holder != human) holders.Add(g.Holder);
            foreach (ushort c in holders) using (Hoi4.AI.Hoi4AIDefines.Act(c)) Declare(c);
        }

        static void UpdateStrategies(ushort country)
        {
            string tag = Hoi4Script.Country(country).Tag;
            if (!active.TryGetValue(country, out var on)) active[country] = on = new SortedSet<int>();
            for (int i = 0; i < strategies.Count; i++)
            {
                var s = strategies[i];
                if (s.Tags != null && !s.Tags.Contains(tag)) { on.Remove(i); continue; }
                bool allowed = Hoi4Script.Test(s.Allowed, country);
                if (!allowed) { on.Remove(i); continue; }
                bool enabled = Hoi4Script.Test(s.Enable, country);
                if (on.Contains(i))
                {
                    bool stop = s.Abort.IsValid ? Hoi4Script.Test(s.Abort, country) : !enabled;
                    if (s.AbortWhenNotEnabled && !enabled) stop = true;
                    if (stop)
                    {
                        on.Remove(i);
                        SessionRecorder.Note("diplomacy_ai", "strategy_off", country, 0, 0, 0, s.Name);
                    }
                }
                else if (enabled && !(s.Abort.IsValid && Hoi4Script.Test(s.Abort, country)))
                {
                    on.Add(i);
                    SessionRecorder.Note("diplomacy_ai", "strategy_on", country, 0, 0, 0, s.Name);
                }
            }
        }

        /// <summary>The summed values of the country's active strategies of the type on each target.</summary>
        /// <summary>Per target country, the sum of the country's war strategies on (conquer, antagonize, declare_war):
        /// above 0 it means war on it some day (the peacetime AI watches that border, Hoi4BattlePlans.AIPeace).</summary>
        public static Dictionary<ushort, double> WarIntents(ushort country) => Values(country, "conquer", "antagonize", "declare_war");

        static Dictionary<ushort, double> Values(ushort country, params string[] types)
        {
            var sum = new Dictionary<ushort, double>();
            if (active.TryGetValue(country, out var on))
            foreach (int i in on)
                foreach (var (type, target, value) in strategies[i].Plans)
                {
                    if (System.Array.IndexOf(types, type) < 0) continue;
                    ushort t = Hoi4Script.Country(target).Id;
                    if (t == 0) continue;
                    sum.TryGetValue(t, out double had);
                    sum[t] = had + value;
                }
            foreach (var (type, target, value) in Hoi4.AI.Hoi4StrategyPlans.Strategies(country))  // and its plans'
            {
                if (System.Array.IndexOf(types, type) < 0) continue;
                ushort t = Hoi4Script.Country(target).Id;
                if (t == 0) continue;
                sum.TryGetValue(t, out double had);
                sum[t] = had + value;
            }
            return sum;
        }

        static void Justify(ushort country)
        {
            foreach (var j in Hoi4Diplomacy.Justifications) if (j.Holder == country) return;   // one at a time
            var values = Values(country, "conquer", "antagonize", "declare_war");
            ushort best = 0;
            double bestValue = 0;
            foreach (var kv in values)
            {
                if (kv.Value <= bestValue || Hoi4Diplomacy.HasWarGoal(country, kv.Key)) continue;
                if (Hoi4Diplomacy.CanJustify(country, kv.Key, "take_state", 1) != null) continue;
                best = kv.Key;
                bestValue = kv.Value;
            }
            if (best == 0) return;
            var states = GoalStates(country, best);
            var cmd = new JustifyWarGoalCommand { CountryId = country, Target = best, Type = "take_state", States = states };
            if (Engine.ArchonEngine.Instance.GameState.TryExecuteCommand(cmd, out _))
                SessionRecorder.Note("diplomacy_ai", "justify", country, 0, 0, best,
                    $"{Hoi4Script.Country(best).Tag}: strategies {bestValue:0}, states {string.Join(" ", states)}");
        }

        /// <summary>The target's states the country has a core or claim on; else one of its states bordering the
        /// country's own (the lowest id).</summary>
        static List<int> GoalStates(ushort country, ushort target)
        {
            string tag = Hoi4Script.Country(country).Tag;
            var wanted = new List<int>();
            int border = -1;
            foreach (int s in Hoi4Regions.States)
            {
                if (Hoi4Script.StateOwner(s) != target) continue;
                if (Hoi4.War.Hoi4Territory.IsCore(s, tag) || Hoi4.War.Hoi4Territory.IsClaimedBy(s, tag)) wanted.Add(s);
                else if (border < 0 && Hoi4Script.BordersCountry(s, country)) border = s;
            }
            if (wanted.Count == 0 && border > 0) wanted.Add(border);
            return wanted;
        }

        static void Declare(ushort country)
        {
            var goals = new List<ushort>();
            foreach (var g in Hoi4Diplomacy.Goals) if (g.Holder == country && !goals.Contains(g.Target)) goals.Add(g.Target);
            if (goals.Count == 0 || Hoi4Diplomacy.HasCapitulated(country)) return;
            var strategy = Values(country, "declare_war", "conquer");
            foreach (ushort target in goals)
            {
                if (Hoi4Diplomacy.CanDeclareWar(country, target) != null) continue;
                strategy.TryGetValue(target, out double planned);
                double ours = OwnStrength(country), theirs = DefenderStrength(country, target);
                double ratio = theirs > 0 ? ours / theirs : 2;
                double force = Hoi4DiplomacyRules.Define("DECLARE_WAR_RELATIVE_FORCE_FACTOR", 0.5).ToDouble() * 100
                               * System.Math.Max(-1, System.Math.Min(1, ratio - 1));
                double score = Hoi4DiplomacyRules.Define("DILPOMATIC_ACTION_DECLARE_WAR_WARGOAL_BASE", 50).ToDouble() + planned + force;
                bool neighbour = Hoi4Script.AreNeighbours(country, target);
                if (!neighbour) score *= Hoi4DiplomacyRules.Define("DECLARE_WAR_NOT_NEIGHBOR_FACTOR", 0.25).ToDouble();
                if (score < DeclareAt) continue;
                var cmd = new Hoi4DeclareWarCommand { CountryId = country, Target = target };
                if (Engine.ArchonEngine.Instance.GameState.TryExecuteCommand(cmd, out _))
                    SessionRecorder.Note("diplomacy_ai", "declare", country, 0, 0, target,
                        $"{Hoi4Script.Country(target).Tag}: score {score:0} (strategies {planned:0}, strength {ours:0} vs {theirs:0}{(neighbour ? "" : ", not a neighbour")})");
            }
        }

        /// <summary>The country's and its subjects' division strength.</summary>
        static double OwnStrength(ushort country)
        {
            double sum = Hoi4Script.ArmyStrengthOf(country);
            foreach (ushort s in Hoi4Diplomacy.SubjectsOf(country)) sum += Hoi4Script.ArmyStrengthOf(s);
            return sum;
        }

        /// <summary>The strength it would face: everyone who would defend the target, and the enemies it already
        /// fights (those not capitulated), each counted once.</summary>
        static double DefenderStrength(ushort country, ushort target)
        {
            var side = new HashSet<ushort>(Hoi4Diplomacy.WouldDefend(country, target));
            foreach (var w in Hoi4Diplomacy.WarsOf(country))
                foreach (ushort e in w.Attackers.Contains(country) ? w.Defenders : w.Attackers)
                    if (!Hoi4Diplomacy.HasCapitulated(e)) side.Add(e);
            double sum = 0;
            foreach (ushort c in side) sum += Hoi4Script.ArmyStrengthOf(c);
            return sum;
        }

        /// <summary>The strategies on for a country, by name (the debug bridge).</summary>
        public static List<string> ActiveStrategies(ushort country)
        {
            var list = new List<string>();
            if (active.TryGetValue(country, out var on)) foreach (int i in on) list.Add(strategies[i].Name);
            list.Sort(System.StringComparer.Ordinal);
            return list;
        }
    }
}
