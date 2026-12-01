using System.Collections.Generic;
using Core.Data;
using Scripting;

namespace Hoi4.Scripts
{
    /// <summary>
    /// GAME: HOI4's random effects, as the translator writes them (Tools/hoi4_focus.py):
    /// - random_effect(chance, function() ... end): random = { chance = 30 ... }, the effects in chance percent of runs;
    /// - random_list { { weight, function() ... end }, ... }: one branch picked by weight (a weight is a number, or a
    ///   function for one with modifiers: factor 0 when a flag is set...). Branches of weight 0 can't be picked.
    /// The picks come from the run's seed (RunEffect), so every machine picks the same. In describe mode nothing is
    /// picked: each branch is described on its own (a nested EffectDescription) under HOI4's RANDOM_LIST_EFFECT /
    /// RANDOM_EFFECT headers, its chance in percent.
    /// </summary>
    public static partial class Hoi4Script
    {
        /// <summary>A random effect's branch in a description: its chance (0..1) and what it does.</summary>
        public sealed class RandomBranch
        {
            public double Chance;
            public EffectDescription Effects;
        }

        static void RandomBindings()
        {
            Engine.SetFunction("random_effect", (ref ScriptCall call) =>
            {
                double chance = call.Number(0) / 100.0;
                var f = call.Function(1);
                if (!f.IsValid) return;
                if (describing != null)
                {
                    describing.Entries.Add(new EffectDescription.Entry(EffectDescription.ScopeKind.Root, describing.Root,
                        "random_effect", new object[] { new RandomBranch { Chance = chance, Effects = DescribeBranch(f) } }));
                    return;
                }
                if (Roll() < chance) Engine.Call(f, noCountry, noCountry, out _);
            });
            Engine.SetFunction("random_list", (ref ScriptCall call) =>
            {
                var list = call.Table(0);
                var weights = new List<double>();
                var branches = new List<ScriptFunctionRef>();
                double total = 0;
                for (int i = 1; i <= list.Length; i++)
                {
                    var b = list[i].Table;
                    if (!b.IsValid) continue;
                    var w = b[1];
                    double weight = w.Function.IsValid ? Engine.CallNumber(w.Function, noCountry, 0) : w.Number();
                    weight = System.Math.Max(0, weight);
                    weights.Add(weight);
                    branches.Add(b[2].Function);
                    total += weight;
                }
                if (describing != null)
                {
                    var described = new List<RandomBranch>();
                    for (int i = 0; i < branches.Count; i++)
                        if (weights[i] > 0 && branches[i].IsValid)
                            described.Add(new RandomBranch { Chance = weights[i] / total, Effects = DescribeBranch(branches[i]) });
                    describing.Entries.Add(new EffectDescription.Entry(EffectDescription.ScopeKind.Root, describing.Root,
                        "random_list", new object[] { described }));
                    return;
                }
                if (total <= 0) return;
                double at = Roll() * total;
                for (int i = 0; i < branches.Count; i++)
                {
                    if (weights[i] <= 0) continue;
                    if (at < weights[i] || i == branches.Count - 1)
                    {
                        if (branches[i].IsValid) Engine.Call(branches[i], noCountry, noCountry, out _);
                        return;
                    }
                    at -= weights[i];
                }
            });
        }

        /// <summary>A number in [0, 1) from the run's seed: the same on every machine.</summary>
        static double Roll()
        {
            var rng = new DeterministicRandom(randomSeed + (++randomCalls) * 40503u + 1u);
            return rng.NextUInt(1_000_000u) / 1_000_000.0;
        }

        /// <summary>A branch's effects described on their own (nested under the random effect's header).</summary>
        static EffectDescription DescribeBranch(ScriptFunctionRef f)
        {
            var outer = describing;
            var inner = new EffectDescription(outer.Root);
            describing = inner;
            try { Engine.Call(f, noCountry, noCountry, out _); }
            finally { describing = outer; }
            return inner;
        }
    }
}
