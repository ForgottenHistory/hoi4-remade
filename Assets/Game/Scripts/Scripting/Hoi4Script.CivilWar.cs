using System.Collections.Generic;
using Hoi4.Diplomacy;
using Scripting;
using FP = Core.Data.FixedPoint64;

namespace Hoi4.Scripts
{
    /// <summary>
    /// GAME: HOI4's civil wars in scripts (Hoi4CivilWars): start_civil_war (the converter writes it as a table, its
    /// states_filter a function of a state and its trailing effects a function of the new country), has_civil_war,
    /// civilwar_target, add_civil_war_target and is_original_tag (a revolter's original tag is its original's).
    /// </summary>
    public static partial class Hoi4Script
    {
        static void CivilWarBindings(ScriptType country)
        {
            country.SetMethod("start_civil_war", (ref ScriptCall call) =>
            {
                var self = call.Self<CountryScope>();
                var t = call.Table(1);
                if (!t.IsValid) return;
                string ideology = t.String("ideology");
                if (DescribedOnCountry(ref call, "start_civil_war", ideology ?? "")) return;
                var r = new Hoi4CivilWars.Request { Ideology = ideology, RulingParty = t.String("ruling_party"),
                                                    Capital = (int)t.Number("capital", 0) };
                if (!t["size"].IsNil) r.Size = Value(self, t["size"]);
                if (!t["army_ratio"].IsNil) r.ArmyRatio = Value(self, t["army_ratio"]);
                var states = t["states"];
                if (states.String == "all") r.AllStates = true;
                else if (states.Table.IsValid)
                {
                    r.States = new List<int>();
                    for (int i = 1; i <= states.Table.Length; i++) r.States.Add((int)states.Table[i].Number(0));
                }
                var filter = t.Function("states_filter");
                if (filter.IsValid)
                    r.Filter = s => State(s) is StateScope scope && Engine.CallBool(filter, scope, onError: false);
                ushort rebel = Hoi4CivilWars.Start(self.Id, r);
                var effects = t.Function("effects");
                if (rebel != 0 && effects.IsValid) Engine.Call(effects, Country(rebel), self, out _);
            });
            // in a civil war, on either side (has_civil_war = no: not in one)
            country.SetMethod("has_civil_war", (ref ScriptCall call) =>
                call.Return(Hoi4CivilWars.InCivilWar(call.Self<CountryScope>().Id) == call.Bool(1)));
            // fighting a civil war against the country given
            country.SetMethod("civilwar_target", (ref ScriptCall call) =>
                call.Return(Hoi4CivilWars.Between(call.Self<CountryScope>().Id, CountryArg(ref call, 1).Id)));
            country.SetMethod("add_civil_war_target", (ref ScriptCall call) =>
            {
                ushort target = CountryArg(ref call, 1).Id;
                if (Silent) return;   // HOI4 doesn't list it
                Hoi4CivilWars.AddTarget(call.Self<CountryScope>().Id, target);
            });
            // original_tag = GER: Germany, and the revolters of its civil wars
            country.SetMethod("is_original_tag", (ref ScriptCall call) =>
            {
                ushort id = call.Self<CountryScope>().Id;
                call.Return(id != 0 && Hoi4CivilWars.OriginalOf(id) == CountryArg(ref call, 1).Id);
            });
        }

        /// <summary>A civil war's new country (Hoi4CivilWars): the original's country flags, variables and dynamic
        /// modifiers. Part of the simulation.</summary>
        public static void CloneCountry(ushort from, ushort to)
        {
            if (from == to || to == 0) return;
            if (flags.TryGetValue(from, out var f)) flags[to] = new HashSet<string>(f);
            if (variables.TryGetValue((1L << 32) | from, out var v)) variables[(1L << 32) | to] = new Dictionary<string, FP>(v);
            foreach (string m in new List<string>(DynamicModifiers(from))) AddDynamicModifier(to, m);
        }
    }
}
