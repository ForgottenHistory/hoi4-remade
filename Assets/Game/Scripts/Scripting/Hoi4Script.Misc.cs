using System.Collections.Generic;
using Hoi4.Map;
using Hoi4.Modifiers;
using Core.Data;
using Scripting;
using FP = Core.Data.FixedPoint64;

namespace Hoi4.Scripts
{
    /// <summary>
    /// GAME: smaller HOI4 triggers and effects with no system of their own (HOI4's documentation/*.md for each):
    /// political_power_daily, amount_taken_ideas, num_of_owned_factories, has_elections, set_political_party,
    /// has_casualties / convoys / bombing_war_support (war support from losses: not modelled, 0), state region,
    /// add_victory_points, set_variable_to_random, random_country_with_original_tag, any_of_scopes and
    /// random_scope_in_array (over a script array's scopes), difficulty and is_tutorial (normal, no).
    /// </summary>
    public static partial class Hoi4Script
    {
        static void MiscBindings(ScriptType country, ScriptType state)
        {
            Engine.SetFunction("difficulty", (ref ScriptCall call) => call.Return(Compare(ref call, 0, 1)));   // 1: normal
            Engine.SetFunction("is_tutorial", (ref ScriptCall call) => call.Return(false));

            country.SetMethod("political_power_daily", (ref ScriptCall call) =>
                call.Return(Compare(ref call, 1, Hoi4PoliticalPower.DailyGain(call.Self<CountryScope>().Id).ToDouble())));
            country.SetMethod("amount_taken_ideas", (ref ScriptCall call) =>
            {
                var t = call.Table(1);
                var amount = t.Table("amount");
                int have = TakenIdeas(call.Self<CountryScope>().Id, Strings(t.Table("slots")), Strings(t.Table("categories")));
                call.Return(amount.IsValid ? Compare(amount[1].String ?? "=", have, amount[2].Number()) : Compare("=", have, t.Number("amount")));
            });
            country.SetMethod("num_of_owned_factories", (ref ScriptCall call) =>
            {
                ushort id = call.Self<CountryScope>().Id;
                call.Return(Compare(ref call, 1, Civilian(id) + Military(id) + Dockyards(id)));
            });
            country.SetMethod("has_elections", (ref ScriptCall call) =>
                call.Return(Hoi4Politics.HasElections(call.Self<CountryScope>().Id) == (call[1].IsNil || call[1].Truthy)));
            foreach (string name in new[] { "has_casualties_war_support", "has_convoys_war_support", "has_bombing_war_support" })
                country.SetMethod(name, (ref ScriptCall call) => call.Return(Compare(ref call, 1, 0)));
            // set_political_party { ideology, popularity }: the party's popularity becomes popularity %, the others
            // scaled to the rest
            country.SetMethod("set_political_party", (ref ScriptCall call) =>
            {
                var self = call.Self<CountryScope>();
                var t = call.Table(1);
                string ideology = t.String("ideology");
                if (ideology == null || DescribedOnCountry(ref call, "set_political_party", ideology)) return;
                FP share = FP.Clamp(Value(self, t["popularity"]) / FP.FromInt(100), FP.Zero, FP.One);
                Hoi4Politics.AddPopularity(self.Id, ideology, share - Hoi4Politics.Popularity(self.Id, ideology));
            });
            country.SetMethod("random_country_with_original_tag", (ref ScriptCall call) =>
                call.Return(Pick(ref call, WithOriginalTag(OriginalTagArg(ref call)), call.Function(1))));

            foreach (var t in new[] { country, state })
            {
                // add_victory_points { province, value }: the province's victory points grow (or shrink)
                t.SetMethod("add_victory_points", (ref ScriptCall call) =>
                {
                    var o = call.Table(1);
                    int province = (int)o.Number("province"), value = (int)o.Number("value");
                    if (Silent || province <= 0) return;
                    var info = Hoi4StateData.Get(Hoi4Regions.State((ushort)province));
                    if (info == null) return;
                    info.VictoryPoints.TryGetValue(province, out int now);
                    if (now + value > 0) info.VictoryPoints[province] = now + value; else info.VictoryPoints.Remove(province);
                    Hoi4.War.Hoi4War.Instance?.SetVictoryPoints((ushort)province, System.Math.Max(0, now + value)); // war score and surrender read its copy
                });
                // set_variable_to_random { var, min = 0, max = 1, integer }: in [min, max), from the run's random sequence
                t.SetMethod("set_variable_to_random", (ref ScriptCall call) =>
                {
                    if (Silent) return;
                    var self = call.Self<ScriptObject>();
                    var o = call.Table(1);
                    string name = o.IsValid ? o.String("var") : call.String(1);
                    if (name == null) return;
                    double min = o.IsValid && !o["min"].IsNil ? Value(self, o["min"]).ToDouble() : 0,
                           max = o.IsValid && !o["max"].IsNil ? Value(self, o["max"]).ToDouble() : 1;
                    var rng = new DeterministicRandom(randomSeed + (++randomCalls) * 40503u + 7u);
                    double v = min + (max - min) * rng.NextInt(1 << 20) / (1 << 20);
                    if (o.IsValid && o.Bool("integer")) v = System.Math.Floor(v);
                    var (key, bare) = Resolve(self, name);
                    Set(key, bare, FP.FromDouble(v));
                });
                t.SetMethod("any_of_scopes", (ref ScriptCall call) =>
                    call.Return(Any(ref call, ArrayScopes(call.Self<ScriptObject>(), call.Table(2).String("array")), call.Function(1))));
                t.SetMethod("random_scope_in_array", (ref ScriptCall call) =>
                    call.Return(Pick(ref call, ArrayScopes(call.Self<ScriptObject>(), call.Table(2).String("array")), call.Function(1))));
            }

            // region = 12: the state lies in that strategic region
            state.SetMethod("region", (ref ScriptCall call) =>
            {
                int want = (int)call.Number(1), s = call.Self<StateScope>().Id;
                foreach (ushort p in Hoi4Regions.ProvincesOf(s)) { call.Return(Hoi4Regions.Region(p) == want); return; }
                call.Return(false);
            });
        }

        /// <summary>amount_taken_ideas: the advisors hired in the slots (every advisor slot when none is named) and
        /// the ideas of the categories named; national spirits, hidden ideas and laws never count.</summary>
        static int TakenIdeas(ushort country, List<string> slots, List<string> categories)
        {
            int n = 0;
            bool any = slots.Count == 0 && categories.Count == 0;
            foreach (string slot in Hoi4.Politics.Hoi4Advisors.Slots)
                if (any || slots.Contains(slot)) n += Hoi4.Politics.Hoi4Advisors.Hired(country, slot).Count;
            if (categories.Count > 0 || any)
                foreach (string idea in Hoi4Modifiers.Ideas(country))
                {
                    string category = Hoi4Modifiers.IdeaCategory(idea);
                    if (category == null || category == "country" || category == "hidden_ideas" || Hoi4.Politics.Hoi4Laws.Find(idea) >= 0
                        || Hoi4.Characters.Hoi4Characters.ByToken(idea) != 0)
                        continue;
                    if (any || categories.Contains(category)) n++;
                }
            return n;
        }

        /// <summary>The countries and states in a script array (its numbers skipped).</summary>
        static List<ScriptObject> ArrayScopes(ScriptObject self, string name)
        {
            var list = new List<ScriptObject>();
            var a = ArrayOf(self, name, false);
            if (a == null) return list;
            foreach (double v in a)
            {
                long key = (long)v;
                int id = (int)(key & 0xFFFFFFFF);
                if ((key >> 32) == 1) { var c = Country((ushort)id); if (c.Id != 0) list.Add(c); }
                else if ((key >> 32) == 2 && State(id) is StateScope s) list.Add(s);
            }
            return list;
        }

        // random_country_with_original_tag's original_tag_to_check: a tag or a country
        static string OriginalTagArg(ref ScriptCall call)
        {
            var v = call.Table(2)["original_tag_to_check"];
            return v.Kind == ScriptValueKind.Object ? v.Object<CountryScope>()?.Tag : v.String;
        }
    }
}
