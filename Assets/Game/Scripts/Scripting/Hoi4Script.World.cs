using System.Collections.Generic;
using Hoi4.Map;
using Hoi4.Units;
using Scripting;

namespace Hoi4.Scripts
{
    /// <summary>
    /// GAME: triggers the events and decisions Germany uses ask (Tools/content_audit.py), on systems the game has:
    /// - armies: has_army_size { size, type } (the country's divisions; type is not told apart yet), divisions_in_state
    ///   { state, size } (its divisions in the state's provinces), has_equipment { infantry_equipment = { ">", 500 } }
    ///   (the archetype's stockpile; a version named counts its archetype's; planes, ships, convoys and trains have no
    ///   stockpile yet: 0);
    /// - no navy, air force, resistance, governments in exile or captured generals yet: has_navy_size,
    ///   has_deployed_air_force_size (none), has_active_resistance, is_government_in_exile, is_general_captured (no);
    /// - the map: any_neighbor_state (states sharing a land border), any_home_area_neighbor_country (countries
    ///   bordering the country's home area);
    /// - num_of_civilian_factories_available_for_projects (civilian factories not on consumer goods), has_rule
    ///   (Hoi4Diplomacy's rules), has_focus_tree, has_resources_amount (a state's, or a country's controlled states'),
    ///   is_debug (never);
    /// - focus shine (activate_shine_on_focus, deactivate_shine_on_focus, has_shine_effect_on_focus): kept per
    ///   country, not drawn on the focus screen yet; HOI4 lists no tooltip line for them.
    /// </summary>
    public static partial class Hoi4Script
    {
        // per state the states it borders by land, by id (worked out once: borders don't move)
        static Dictionary<int, List<StateScope>> stateNeighbours;
        // per country the focuses set to shine
        static readonly HashSet<(ushort, string)> shining = new HashSet<(ushort, string)>();

        static void WorldBindings(ScriptType country, ScriptType state)
        {
            Engine.SetFunction("is_debug", (ref ScriptCall call) => call.Return(false));
            shining.Clear();
            country.SetMethod("activate_shine_on_focus", (ref ScriptCall call) =>
            {
                if (!Silent && call.String(1) is string f) shining.Add((call.Self<CountryScope>().Id, f));
            });
            country.SetMethod("deactivate_shine_on_focus", (ref ScriptCall call) =>
            {
                if (!Silent && call.String(1) is string f) shining.Remove((call.Self<CountryScope>().Id, f));
            });
            country.SetMethod("has_shine_effect_on_focus", (ref ScriptCall call) =>
                call.Return(call.String(1) is string f && shining.Contains((call.Self<CountryScope>().Id, f))));

            // ---- armies
            country.SetMethod("has_army_size", (ref ScriptCall call) =>
            {
                var size = call.Table(1).Table("size");
                int n = DivisionsOf(call.Self<CountryScope>().Id, -1);
                call.Return(size.IsValid ? Compare(size[1].String ?? ">=", n, size[2].Number()) : Compare(">=", n, call.Table(1).Number("size")));
            });
            country.SetMethod("divisions_in_state", (ref ScriptCall call) =>
            {
                var t = call.Table(1);
                var size = t.Table("size");
                int s = t["state"].Object<StateScope>()?.Id ?? (int)t.Number("state", -1);
                int n = DivisionsOf(call.Self<CountryScope>().Id, s);
                call.Return(size.IsValid ? Compare(size[1].String ?? ">=", n, size[2].Number()) : Compare(">=", n, t.Number("size")));
            });
            country.SetMethod("has_equipment", (ref ScriptCall call) =>
            {
                // { infantry_equipment = { ">", 500 } }: every listed type must hold
                var t = call.Table(1);
                var names = new List<string>();
                t.FieldNames(names);
                ushort c = call.Self<CountryScope>().Id;
                bool all = names.Count > 0;
                foreach (string type in names)
                {
                    var cmp = t.Table(type);
                    all &= cmp.IsValid ? EquipmentHolds(c, type, cmp[1].String, cmp[2].Number()) : EquipmentHolds(c, type, ">=", t.Number(type));
                }
                call.Return(all);
            });
            country.SetMethod("army_manpower_in_state", (ref ScriptCall call) =>
            {
                // { state = 467, amount = { "<", 9600 } } (or amount = n: at least)
                var t = call.Table(1);
                int s = t["state"].Object<StateScope>()?.Id ?? (int)t.Number("state", -1);
                double men = ArmyManpowerInState(call.Self<CountryScope>().Id, s);
                var amount = t.Table("amount");
                call.Return(amount.IsValid ? Compare(amount[1].String ?? ">=", men, amount[2].Number()) : Compare(">=", men, t.Number("amount")));
            });
            country.SetMethod("has_navy_size", (ref ScriptCall call) => call.Return(SizeHolds(call.Table(1), 0)));
            country.SetMethod("has_deployed_air_force_size", (ref ScriptCall call) => call.Return(SizeHolds(call.Table(1), 0)));
            country.SetMethod("is_government_in_exile", (ref ScriptCall call) => call.Return(false == call.Bool(1)));
            state.SetMethod("has_active_resistance", (ref ScriptCall call) => call.Return(false == call.Bool(1)));
            character.SetMethod("is_general_captured", (ref ScriptCall call) => call.Return(false == call.Bool(1)));

            // ---- the map
            state.SetMethod("any_neighbor_state", (ref ScriptCall call) =>
                call.Return(Any(ref call, StateNeighbours(call.Self<StateScope>().Id), call.Function(1))));
            state.SetMethod("all_neighbor_state", (ref ScriptCall call) =>
                call.Return(Any(ref call, StateNeighbours(call.Self<StateScope>().Id), call.Function(1), all: true)));
            state.SetMethod("random_neighbor_state", (ref ScriptCall call) =>
                call.Return(Pick(ref call, StateNeighbours(call.Self<StateScope>().Id), call.Function(1))));
            state.SetMethod("neighbor_states", (ref ScriptCall call) => call.ReturnList(StateNeighbours(call.Self<StateScope>().Id)));
            country.SetMethod("any_home_area_neighbor_country", (ref ScriptCall call) =>
                call.Return(Any(ref call, HomeAreaNeighbours(call.Self<CountryScope>().Id), call.Function(1))));

            // ---- the rest
            country.SetMethod("num_of_civilian_factories_available_for_projects", (ref ScriptCall call) =>
            {
                var construction = Hoi4.Construction.Hoi4Construction.Instance;
                call.Return(Compare(ref call, 1, construction != null ? construction.Available(call.Self<CountryScope>().Id) : 0));
            });
            country.SetMethod("has_rule", (ref ScriptCall call) =>
                call.Return(Hoi4.Diplomacy.Hoi4Diplomacy.Rule(call.Self<CountryScope>().Id, call.String(1), true)));
            country.SetMethod("has_focus_tree", (ref ScriptCall call) =>
                call.Return(Hoi4.Focus.Hoi4Focus.Instance?.Tree(call.Self<CountryScope>().Id)?.Id == call.String(1)));
            state.SetMethod("has_resources_amount", (ref ScriptCall call) =>
            {
                var t = call.Table(1);
                var amount = t.Table("amount");
                double have = StateResource(call.Self<StateScope>().Id, t.String("resource"));
                call.Return(amount.IsValid && Compare(amount[1].String ?? ">", have, amount[2].Number()));
            });
            country.SetMethod("has_resources_amount", (ref ScriptCall call) =>
            {
                var t = call.Table(1);
                var amount = t.Table("amount");
                ushort c = call.Self<CountryScope>().Id;
                int s = t["state"].Object<StateScope>()?.Id ?? (int)t.Number("state", -1);
                double have = s > 0 ? StateResource(s, t.String("resource")) : CollectionResource(c, null, t.String("resource"), true);
                call.Return(amount.IsValid && Compare(amount[1].String ?? ">", have, amount[2].Number()));
            });
        }

        static ScriptType character => characterType;

        /// <summary>Whether a province of the state borders one the country owns (for the AI's war goal states).</summary>
        public static bool BordersCountry(int state, ushort country)
        {
            foreach (var s in StateNeighbours(state)) if (StateOwner(s.Id) == country) return true;
            return false;
        }

        /// <summary>Whether the two countries own provinces next to each other (land or sea link).</summary>
        public static bool AreNeighbours(ushort a, ushort b)
        {
            foreach (var c in Neighbours(a)) if (c.Id == b) return true;
            return false;
        }

        /// <summary>A country's army strength: the sum of its divisions' strength (strength_ratio's measure).</summary>
        public static double ArmyStrengthOf(ushort country) => ArmyStrength(country);

        static bool SizeHolds(ScriptTable t, double have)
        {
            var size = t.Table("size");
            return size.IsValid ? Compare(size[1].String ?? ">=", have, size[2].Number()) : Compare(">=", have, t.Number("size"));
        }

        /// <summary>The country's divisions, in the state's provinces (state -1: anywhere).</summary>
        /// <summary>army_manpower_in_state: the men of the country's divisions standing in the state (HOI4 counts the
        /// army's manpower there).</summary>
        static double ArmyManpowerInState(ushort country, int state)
        {
            var divisions = Hoi4Divisions.Instance;
            if (divisions == null || country == 0 || state < 0) return 0;
            var units = gameState.Units;
            double men = 0;
            foreach (ushort id in units.GetCountryUnits(country))
            {
                if (Hoi4Regions.State(units.GetUnit(id).provinceID) != state) continue;
                var d = divisions.Get(id);
                if (d != null) men += d.Men.ToDouble();
            }
            return men;
        }

        /// <summary>has_equipment's test for one type: { "&gt;", 500 } or a bare amount (at least).</summary>
        static bool EquipmentHolds(ushort country, string type, string op, double amount) =>
            Compare(op ?? ">=", EquipmentStock(country, type), amount);

        static int DivisionsOf(ushort country, int state)
        {
            var divisions = Hoi4Divisions.Instance;
            if (divisions == null || country == 0) return 0;
            var units = gameState.Units;
            int n = 0;
            foreach (var d in divisions.All.Values)
            {
                if (!units.HasUnit(d.UnitId)) continue;
                var u = units.GetUnit(d.UnitId);
                if (u.countryID == country && (state < 0 || Hoi4Regions.State(u.provinceID) == state)) n++;
            }
            return n;
        }

        /// <summary>A stockpile by archetype ("infantry_equipment") or version ("infantry_equipment_1": its archetype's).</summary>
        static double EquipmentStock(ushort country, string type)
        {
            var stock = Hoi4Equipment.Instance;
            if (stock == null || type == null) return 0;
            int a = System.Array.IndexOf(Hoi4Divisions.Archetypes, type);
            if (a < 0 && Hoi4.Production.Hoi4EquipmentCatalog.Get(type) is var e && e != null)
                a = System.Array.IndexOf(Hoi4Divisions.Archetypes, e.Archetype);
            return a >= 0 ? stock.Stock(country, a).ToDouble() : 0;
        }

        static List<StateScope> StateNeighbours(int state)
        {
            if (stateNeighbours == null)
            {
                stateNeighbours = new Dictionary<int, List<StateScope>>();
                gameState.Adjacencies.GetCompactGraph(out int[] offsets, out ushort[] links);
                var sets = new Dictionary<int, SortedSet<int>>();
                for (int p = 1; p + 1 < offsets.Length; p++)
                {
                    int a = Hoi4Regions.State((ushort)p);
                    if (a <= 0) continue;
                    for (int i = offsets[p]; i < offsets[p + 1]; i++)
                    {
                        int b = Hoi4Regions.State(links[i]);
                        if (b <= 0 || b == a) continue;
                        if (!sets.TryGetValue(a, out var set)) sets[a] = set = new SortedSet<int>();
                        set.Add(b);
                    }
                }
                foreach (var kv in sets)
                {
                    var list = new List<StateScope>(kv.Value.Count);
                    foreach (int b in kv.Value) if (State(b) is StateScope s) list.Add(s);
                    stateNeighbours[kv.Key] = list;
                }
            }
            return stateNeighbours.TryGetValue(state, out var l) ? l : noStates;
        }

        /// <summary>Countries owning a province next to the country's home area (its land joined to the capital).</summary>
        static List<CountryScope> HomeAreaNeighbours(ushort country)
        {
            var list = new List<CountryScope>();
            if (country == 0) return list;
            InHomeArea(country, -1);   // makes the country's home area
            if (!homeArea.TryGetValue(country, out var area)) return list;
            Hoi4.Units.Hoi4Occupation.Snapshot(gameState, 0, out _, out var owner);
            gameState.Adjacencies.GetCompactGraph(out int[] offsets, out ushort[] links);
            var found = new SortedSet<ushort>();
            foreach (ushort p in area)
            {
                if (p + 1 >= offsets.Length) continue;
                for (int i = offsets[p]; i < offsets[p + 1]; i++)
                {
                    ushort q = links[i];
                    ushort o = q < owner.Length ? owner[q] : (ushort)0;
                    if (o != 0 && o != country) found.Add(o);
                }
            }
            foreach (ushort o in found) if (Exists(o)) list.Add(Country(o));
            return list;
        }
    }
}
