using System.Collections.Generic;
using Core.Data;
using Hoi4.Scripts;

namespace Hoi4.Decisions
{
    /// <summary>
    /// GAME: the AI's decisions. Each AI country looks once a week, on its own day (country id modulo 7) and hour
    /// (country id / 7 modulo 24: a few countries an hour, never all in one frame), at the
    /// decisions it can take (Hoi4Decisions.CanTake, every target) and takes one at random by weight: ai_will_do (a
    /// number, or a Lua function of the country and the target), 1 when it has none; 0 or less never.
    /// - Runs on the host only (Hoi4Simulation); the pick reaches every machine as a TakeDecisionCommand, seeded by
    ///   the country and the day.
    /// - Not modelled: HOI4's political power reserve for focuses and laws, ai_hint_pp_cost, AI strategies.
    /// </summary>
    public static class Hoi4DecisionsAI
    {
        static int CycleDays => Hoi4.AI.Hoi4AIDefines.Acting.Decisions.CycleDays;
        static readonly System.Diagnostics.Stopwatch watch = System.Diagnostics.Stopwatch.StartNew();
        static readonly Dictionary<int, long> spent = new Dictionary<int, long>();   // category -> ticks this week
        static int reportedWeek = -1;

        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.SubsystemRegistration)]
        static void Reset() { spent.Clear(); reportedWeek = -1; }

        static void Spent(int category, long ticks)
        {
            spent.TryGetValue(category, out long t);
            spent[category] = t + ticks;
        }

        /// <summary>Once a week, the categories that took the AI longest (decision_ai / cost notes, ms over the week).</summary>
        static void Report(int day)
        {
            int week = day / CycleDays;
            if (week == reportedWeek) return;
            reportedWeek = week;
            if (spent.Count == 0) return;
            var list = new List<KeyValuePair<int, long>>(spent);
            list.Sort((a, b) => b.Value.CompareTo(a.Value));
            double total = 0;
            foreach (var kv in list) total += kv.Value;
            var sb = new System.Text.StringBuilder();
            sb.Append($"{total * 1000.0 / System.Diagnostics.Stopwatch.Frequency:0} ms in {list.Count} categories:");
            for (int i = 0; i < list.Count && i < 8; i++)
                sb.Append($" {Hoi4Decisions.Instance.Category(list[i].Key).Id} {list[i].Value * 1000.0 / System.Diagnostics.Stopwatch.Frequency:0.#}");
            Core.Recording.SessionRecorder.Note("decision_ai", "cost", 0, 0, 0, 0, sb.ToString());
            spent.Clear();
        }

        public static void SimulateHour(int day, int hour, ushort human)
        {
            var decisions = Hoi4Decisions.Instance;
            if (decisions == null || !decisions.IsReady) return;
            var gameState = Engine.ArchonEngine.Instance.GameState;
            Report(day);
            var open = new List<(int decision, ushort target, double weight)>();
            foreach (ushort country in new List<ushort>(Hoi4Script.ExistingCountries()))
            {
                if (country == human || !Core.AI.AICadence.IsDue(country, day, hour, Hoi4.AI.Hoi4AIDefines.For(country).Decisions.CycleDays)) continue; // its day and hour of the cycle
                using var acting = Hoi4.AI.Hoi4AIDefines.Act(country); // the AI values of this country's turn
                open.Clear();
                double total = 0;
                foreach (int c in decisions.AllowedCategories(country))
                {
                    long started = watch.ElapsedTicks;
                    try {
                    if (!decisions.CategoryVisible(country, c)) continue;
                    foreach (int i in decisions.Category(c).Decisions)
                    {
                        var d = decisions.Decision(i);
                        if (d.IsMission || (!d.Ai.IsValid && d.AiBase <= 0) || !decisions.IsAllowed(country, i)) continue;
                        // the C# checks first, before any Lua: a decision the country can't afford, or whose gates
                        // fail (Hoi4ScriptGate: hidden, or not available), needs no target list
                        if (!d.CustomCostTrigger.IsValid && Hoi4.Modifiers.Hoi4PoliticalPower.Of(country).ToDouble() < d.CostOf(country)) continue;
                        if (!Hoi4Decisions.GateVisible(country, d) || !Hoi4Decisions.GateAvailable(country, d)) continue;
                        foreach (ushort target in decisions.Targets(country, d))
                        {
                            if (!decisions.CanTake(country, i, target, targetChecked: true)) continue;
                            double w = d.Ai.IsValid ? Hoi4Script.Number(d.Ai, country, target, 1) : d.AiBase;
                            if (w <= 0) continue;
                            open.Add((i, target, w));
                            total += w;
                        }
                    }
                    } finally { Spent(c, watch.ElapsedTicks - started); }
                }
                if (open.Count == 0) continue;
                var rng = new DeterministicRandom((uint)(country * 7919 + day * 131 + 7));
                double roll = rng.NextInt(1 << 20) / (double)(1 << 20) * total;
                var pick = open[open.Count - 1];
                foreach (var o in open)
                {
                    roll -= o.weight;
                    if (roll < 0) { pick = o; break; }
                }
                Core.Recording.SessionRecorder.Note("decision_ai", "pick", country, 0, 0, pick.target,
                    $"{decisions.Decision(pick.decision).Id} of {open.Count} open, weights {total:0.##}");
                gameState.TryExecuteCommand(new TakeDecisionCommand { CountryId = country, Decision = pick.decision, Target = pick.target }, out _);
            }
        }
    }
}
