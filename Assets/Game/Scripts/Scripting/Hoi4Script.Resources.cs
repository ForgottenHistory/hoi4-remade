using System.Collections.Generic;
using Hoi4.Construction;
using Hoi4.Map;
using Hoi4.Modifiers;
using Scripting;
using FP = Core.Data.FixedPoint64;

namespace Hoi4.Scripts
{
    /// <summary>
    /// GAME: HOI4's resource and factory triggers:
    /// - a state's resources: s:steel(">", 24), one method per resource (the state's production, add_resource's);
    /// - has_resources_in_collection { collection, resource, amount = { ">", 799 }, extracted }: the resource summed
    ///   over the collection's controlled states (country_and_all_subjects; any other collection: the country
    ///   alone), extracted being HOI4's yield after each controller's local_resources_factor (the excavation
    ///   technologies, Recovering Economy);
    /// - a country's buildings: c:industrial_complex(">", 49), the levels in the states it uses (Hoi4Buildings);
    /// - ic_ratio { tag, ratio }: our factories (civilian, military, dockyards) over the other country's.
    /// No trade yet: a country's resources are only what its states produce.
    /// </summary>
    public static partial class Hoi4Script
    {
        static readonly string[] ResourceMethods = { "oil", "aluminium", "rubber", "tungsten", "steel", "chromium", "coal" };
        static readonly string[] BuildingMethods = { "industrial_complex", "arms_factory", "dockyard", "synthetic_refinery", "fuel_silo" };
        const string ExtractionKey = "local_resources_factor";

        static void ResourceBindings(ScriptType country, ScriptType state)
        {
            foreach (string r in ResourceMethods)
            {
                string resource = r;
                state.SetMethod(resource, (ref ScriptCall call) =>
                    call.Return(Compare(ref call, 1, StateResource(call.Self<StateScope>().Id, resource))));
            }
            foreach (string b in BuildingMethods)
            {
                string building = b;
                country.SetMethod(building, (ref ScriptCall call) =>
                    call.Return(Compare(ref call, 1, BuildingsOf(call.Self<CountryScope>().Id, building))));
            }
            country.SetMethod("has_resources_in_collection", (ref ScriptCall call) =>
            {
                var t = call.Table(1);
                var amount = t.Table("amount");
                if (!amount.IsValid) { call.Return(false); return; }
                double have = CollectionResource(call.Self<CountryScope>().Id, t.String("collection"), t.String("resource"), t.Bool("extracted"));
                call.Return(Compare(amount[1].String ?? ">", have, amount[2].Number()));
            });
            country.SetMethod("ic_ratio", (ref ScriptCall call) =>
            {
                var t = call.Table(1);
                var r = t.Table("ratio");
                ushort us = call.Self<CountryScope>().Id, them = TableCountry(t, "tag").Id;
                double ours = Factories(us), theirs = Factories(them);
                double ratio = theirs > 0 ? ours / theirs : ours > 0 ? double.MaxValue : 0;
                call.Return(r.IsValid && Compare(r[1].String ?? ">", ratio, Value(call.Self<CountryScope>(), r[2]).ToDouble()));
            });
        }

        /// <summary>Whether a trigger name is a state's resource (s:steel(">", 24)).</summary>
        public static bool IsResource(string name) => System.Array.IndexOf(ResourceMethods, name) >= 0;

        /// <summary>Whether a trigger name is a country's building count (c:industrial_complex(">", 49)).</summary>
        public static bool IsCountryBuilding(string name) => System.Array.IndexOf(BuildingMethods, name) >= 0;

        /// <summary>A trigger's value for a country: a number, or the variable it names (for tooltips).</summary>
        public static double ValueFor(ushort country, ScriptValue v) => Value(Country(country), v).ToDouble();

        /// <summary>The state's amount of a resource, scaled by its state_resources_factor (a state's dynamic
        /// modifiers), rounded down.</summary>
        static int StateResource(int state, string resource)
        {
            var info = Hoi4StateData.Get(state);
            if (info == null || !info.Resources.TryGetValue(resource, out int n)) return 0;
            var factor = StateModifier(state, "state_resources_factor");
            return factor == FP.Zero ? n : System.Math.Max(0, FP.Floor(FP.FromInt(n) * (FP.One + factor)).ToInt());
        }

        static int Factories(ushort country) => country == 0 ? 0 : Civilian(country) + Military(country) + Dockyards(country);

        /// <summary>A building's levels in the states the country uses (owns and controls: Hoi4Buildings.Users).</summary>
        static int BuildingsOf(ushort country, string building)
        {
            int n = 0;
            if (country != 0 && Hoi4Buildings.Available)
                foreach (var kv in Hoi4Buildings.Users(gameState))
                    if (kv.Value == country) n += Hoi4Buildings.Level(kv.Key, building);
            return n;
        }

        /// <summary>A resource over a collection's controlled states. Extracted: each state's amount times (1 + its
        /// controller's local_resources_factor), rounded down per state as HOI4 shows a state's yield.</summary>
        static double CollectionResource(ushort country, string collection, string resource, bool extracted)
        {
            if (country == 0 || resource == null) return 0;
            var who = new List<ushort> { country };
            if (collection != null && collection.EndsWith("country_and_all_subjects", System.StringComparison.Ordinal))
                who.AddRange(Hoi4.Diplomacy.Hoi4Diplomacy.SubjectsOf(country));
            double sum = 0;
            foreach (ushort c in who)
            {
                double factor = extracted ? System.Math.Max(0, 1 + Hoi4Modifiers.Sum(c, ExtractionKey).ToDouble()) : 1;
                foreach (var s in ControlledStates(c))
                {
                    int n = StateResource(s.Id, resource);
                    if (n > 0) sum += extracted ? System.Math.Floor(n * factor + 1e-9) : n;
                }
            }
            return sum;
        }
    }
}
