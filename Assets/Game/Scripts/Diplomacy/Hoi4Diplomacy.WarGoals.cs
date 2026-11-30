using System.Collections.Generic;
using Hoi4.Modifiers;
using Hoi4.War;
using FP = Core.Data.FixedPoint64;

namespace Hoi4.Diplomacy
{
    public static partial class Hoi4Diplomacy
    {
        /// <summary>A war goal being justified: Done of Days so far; Threat the tension it builds up to.</summary>
        public sealed class Justification
        {
            public ushort Holder, Target;
            public string Type;
            public readonly List<int> States = new List<int>();
            public int Days, Done;
            public FP Threat;
        }

        /// <summary>A war goal held on a target; Expires: the day it lapses (0: never).</summary>
        public sealed class Goal
        {
            public ushort Holder, Target;
            public string Type;
            public int Expires;
        }

        static readonly List<Justification> justifications = new List<Justification>();
        static readonly List<Goal> goals = new List<Goal>();

        static void ResetWarGoals()
        {
            justifications.Clear();
            goals.Clear();
        }

        public static IReadOnlyList<Justification> Justifications => justifications;
        public static IReadOnlyList<Goal> Goals => goals;

        /// <summary>has_wargoal_against: a war goal held on the target (of the type; null: any).</summary>
        public static bool HasWarGoal(ushort holder, ushort target, string type = null)
        {
            foreach (var g in goals)
                if (g.Holder == holder && g.Target == target && (type == null || g.Type == type)) return true;
            return false;
        }

        /// <summary>The first war goal held on the target (null: none).</summary>
        public static Goal WarGoalOn(ushort holder, ushort target)
        {
            foreach (var g in goals) if (g.Holder == holder && g.Target == target) return g;
            return null;
        }

        public static bool IsJustifying(ushort holder, ushort target)
        {
            foreach (var j in justifications) if (j.Holder == holder && j.Target == target) return true;
            return false;
        }

        // ---- the rules ----------------------------------------------------------------------------------------

        /// <summary>
        /// Days to justify a war goal (Docs/diplomacy.md, measured against a real game): (generate_base_cost +
        /// generate_per_state_cost x states) x (1 + justify_war_goal_time) x (1 + WARGOAL_WORLD_TENSION_REDUCTION x
        /// tension), rounded to 5 days, at least MIN_WARGOAL_JUSTIFY_COST / BASE_GENERATE_WARGOAL_DAILY_PP (10).
        /// </summary>
        public static int JustifyDays(ushort holder, string type, int states)
        {
            var wg = Hoi4DiplomacyRules.WarGoal(type);
            FP cost = wg != null ? wg.Base + wg.PerState * System.Math.Max(1, states) : FP.FromInt(250);
            cost *= FP.Max(FP.Zero, FP.One + Hoi4Modifiers.Sum(holder, "justify_war_goal_time"));
            cost *= FP.One + Hoi4DiplomacyRules.Define("WARGOAL_WORLD_TENSION_REDUCTION", -0.5) * Hoi4WorldTension.Share;
            FP daily = Hoi4DiplomacyRules.Define("BASE_GENERATE_WARGOAL_DAILY_PP", 0.2);
            int min = (Hoi4DiplomacyRules.Define("MIN_WARGOAL_JUSTIFY_COST", 2) / daily).ToInt();
            int days = ((cost + FP.FromFraction(5, 2)) / 5).ToInt() * 5; // to the nearest 5
            return System.Math.Max(min, days);
        }

        /// <summary>The political power a justification costs, paid up front: days x BASE_GENERATE_WARGOAL_DAILY_PP.</summary>
        public static FP JustifyCost(int days) => Hoi4DiplomacyRules.Define("BASE_GENERATE_WARGOAL_DAILY_PP", 0.2) * days;

        /// <summary>Why the holder can't justify a war goal of the type on the target (null: it can). The rules in
        /// Docs/diplomacy.md: not on allies, faction members, subjects or overlords, nor with a pact with the target
        /// or its faction leader; not as a subject; tension at least the ideology's threshold; the ideology's rules;
        /// the political power.</summary>
        public static string CanJustify(ushort holder, ushort target, string type = "take_state", int states = 1)
        {
            if (gameState == null) return "not ready";
            if (holder == 0 || target == 0 || holder == target || !Exists(holder) || !Exists(target)) return "no such country";
            var wg = Hoi4DiplomacyRules.WarGoal(type);
            if (wg == null || wg.ScriptOnly) return "no such war goal";
            if (IsJustifying(holder, target)) return "already justifying";
            if (HasWarGoal(holder, target)) return "already has a war goal";
            if (gameState.Diplomacy.IsAtWar(holder, target)) return "already at war";
            if (SameFaction(holder, target)) return "same faction";
            if (OverlordOf(holder) != 0) return "a subject";
            if (OverlordOf(target) == holder || OverlordOf(holder) == target) return "a subject";
            var d = gameState.Diplomacy;
            if (d.HasNonAggressionPact(holder, target)) return "non-aggression pact";
            ushort leader = FactionLeaderOf(target);
            if (leader != 0 && d.HasNonAggressionPact(holder, leader)) return "non-aggression pact with its faction leader";
            if (Rule(holder, "can_not_declare_war", false)) return "may not declare war";
            var rules = Rules(holder);
            if (rules != null)
            {
                if (!rules.Rule("can_declare_war_on_same_ideology") && Ideology(holder) == Ideology(target)) return "same ideology";
                if (rules.Rule("can_only_justify_war_on_threat_country", false) && Hoi4WorldTension.GeneratedBy(target) <= FP.Zero)
                    return "the target has caused no world tension";
            }
            if (Hoi4WorldTension.Share < TensionThreshold(holder, "generate_wargoal_tension")) return "world tension too low";
            if (Hoi4PoliticalPower.Of(holder) < JustifyCost(JustifyDays(holder, type, states))) return "not enough political power";
            return null;
        }

        // ---- changes ------------------------------------------------------------------------------------------

        /// <summary>Start justifying (the checks done): the political power is paid, the target's opinion of the
        /// holder drops (justifying_war_goal). Its tension builds up to WARGOAL_JUSTIFY_TENSION_FROM_PRODUCTION x
        /// the target's size (its factories over the second largest country's, as for war declarations) x the time
        /// scale: inferred from a real game's justification (Docs/diplomacy.md).</summary>
        public static Justification StartJustification(ushort holder, ushort target, string type, List<int> states = null)
        {
            int n = states != null && states.Count > 0 ? states.Count : 1;
            int days = JustifyDays(holder, type, n);
            FP cost = JustifyCost(days);
            Hoi4PoliticalPower.Add(holder, -cost);
            var j = new Justification
            {
                Holder = holder, Target = target, Type = type, Days = days,
                Threat = Hoi4DiplomacyRules.Define("WARGOAL_JUSTIFY_TENSION_FROM_PRODUCTION", 30) * Hoi4WorldTension.SizeScale(target)
                         * Hoi4WorldTension.TimeScale(),
            };
            if (states != null) j.States.AddRange(states);
            justifications.Add(j);
            AddOpinion(target, holder, "justifying_war_goal");
            Note("justify", holder, target, $"{Tag(holder)} justifies {type} on {Tag(target)}: {days} days, {cost.ToDouble():0.#} PP, " +
                                             $"tension up to {j.Threat.ToDouble():0.##}");
            Touch();
            return j;
        }

        public static void CancelJustification(ushort holder, ushort target)
        {
            int i = justifications.FindIndex(j => j.Holder == holder && j.Target == target);
            if (i < 0) return;
            justifications.RemoveAt(i);
            Note("justify_cancel", holder, target, $"{Tag(holder)} stops justifying on {Tag(target)}");
            Touch();
        }

        /// <summary>create_wargoal and a finished justification: the holder has a war goal on the target, lapsing
        /// after the type's expire months (0: never).</summary>
        public static void AddWarGoal(ushort holder, ushort target, string type, bool quiet = false)
        {
            if (holder == 0 || target == 0 || holder == target || HasWarGoal(holder, target, type)) return;
            var wg = Hoi4DiplomacyRules.WarGoal(type);
            int expire = wg != null && wg.ExpireMonths > 0 ? Day + wg.ExpireMonths * DaysPerMonth : 0;
            goals.Add(new Goal { Holder = holder, Target = target, Type = type ?? "take_state", Expires = expire });
            if (quiet) return;
            Note("wargoal", holder, target, $"{Tag(holder)} has a war goal on {Tag(target)} ({type})");
            Touch();
        }

        /// <summary>remove_wargoal and a used goal: the holder's goals on the target (of the type; null or "all": every one).</summary>
        public static void RemoveWarGoal(ushort holder, ushort target, string type, bool quiet = false)
        {
            int removed = goals.RemoveAll(g => g.Holder == holder && g.Target == target && (type == null || type == "all" || g.Type == type));
            if (removed > 0 && !quiet) Touch();
        }

        /// <summary>A country that is gone: its goals and justifications, and those on it, go.</summary>
        static void RemoveGoalsOf(ushort country)
        {
            goals.RemoveAll(g => g.Holder == country || g.Target == country);
            justifications.RemoveAll(j => j.Holder == country || j.Target == country);
        }

        /// <summary>Justifications advance a day (their tension builds up, full at the end:
        /// WARGOAL_THREAT_MAX_TIME_RATIO 1) and finish as war goals; held goals lapse.</summary>
        static void WarGoalsDay(int day)
        {
            for (int i = 0; i < justifications.Count; i++)
            {
                var j = justifications[i];
                j.Done++;
                if (j.Days > 0) Hoi4WorldTension.Accumulate($"justify:{j.Holder}:{j.Target}", j.Holder, j.Threat / j.Days);
                if (j.Done < j.Days) continue;
                justifications.RemoveAt(i--);
                AddWarGoal(j.Holder, j.Target, j.Type);
            }
            if (goals.RemoveAll(g => g.Expires > 0 && day >= g.Expires) > 0) Touch();
        }
    }
}
