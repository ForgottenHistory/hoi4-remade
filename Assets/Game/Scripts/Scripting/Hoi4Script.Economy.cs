using System.Collections.Generic;
using Hoi4.Map;
using Hoi4.Modifiers;
using Hoi4.UI;
using Hoi4.Units;
using Scripting;
using FP = Core.Data.FixedPoint64;

namespace Hoi4.Scripts
{
    /// <summary>
    /// GAME: smaller HOI4 effects and triggers on systems the game already has:
    /// - add_manpower (country: the manpower pool), add_equipment_to_stockpile (the stockpile of a land equipment's
    ///   archetype; convoys go to the navy's pool; planes, ships and trains have no stockpile yet: a recording note), set_technology (the
    ///   technologies at once, as researched), set_party_name (the party's short name), build_railway (rail along a
    ///   path of provinces, raised to the level);
    /// - states: add_resource (the state's resource production), remove_building (state buildings; a province's
    ///   building, a landmark, has no levels here yet: a recording note);
    /// - arrays: Hoi4Script.Arrays.cs;
    /// - research sharing groups: add_to_tech_sharing_group, remove_from_tech_sharing_group,
    ///   is_in_tech_sharing_group (Hoi4TechSharing);
    /// - triggers: strength_ratio (the sum of the divisions' strength against the other country's),
    ///   any_country_with_original_tag_of (no country changes tag here: the countries of the tags listed).
    /// </summary>
    public static partial class Hoi4Script
    {
        static void EconomyBindings(ScriptType country, ScriptType state)
        {
            country.SetMethod("add_manpower", (ref ScriptCall call) =>
            {
                double men = call.Number(1);
                if (DescribedOnCountry(ref call, "add_manpower", men)) return;
                ushort c = call.Self<CountryScope>().Id;
                if (c == 0) return;
                var resources = gameState.Resources;
                FP now = resources.GetResource(c, Hoi4Manpower.ResourceId);
                resources.SetResource(c, Hoi4Manpower.ResourceId, FP.Max(FP.Zero, now + FP.FromDouble(men)));
            });
            state.SetMethod("add_manpower", (ref ScriptCall call) =>
            {
                // a state's local population: population isn't kept per state in play yet
                if (DescribedOnState(ref call, "add_manpower_state", call.Number(1))) return;
                Core.Recording.SessionRecorder.Note("script", "unsupported", StateOwner(call.Self<StateScope>().Id), 0, 0, 0,
                    "add_manpower on a state: no state population yet");
            });

            country.SetMethod("add_equipment_to_stockpile", (ref ScriptCall call) =>
            {
                var t = call.Table(1);
                string type = t.String("type");
                double amount = t.Number("amount");
                ushort c = call.Self<CountryScope>().Id;
                string equipment = StockpileEquipment(c, type);
                if (DescribedOnCountry(ref call, "add_equipment_to_stockpile", equipment ?? type ?? "", amount)) return;
                if (type != null && type.StartsWith("convoy"))
                {
                    Hoi4.Navy.Hoi4Navy.Instance?.AddConvoys(c, (int)System.Math.Round(amount)); // the navy's pool
                    return;
                }
                var stock = Hoi4Equipment.Instance;
                var e = equipment != null ? Hoi4.Production.Hoi4EquipmentCatalog.Get(equipment) : null;
                int archetype = e != null ? System.Array.IndexOf(Hoi4Divisions.Archetypes, e.Archetype) : -1;
                if (stock == null || archetype < 0 || amount <= 0)
                {
                    if (archetype < 0) Core.Recording.SessionRecorder.Note("script", "unsupported", c, 0, 0, 0, $"add_equipment_to_stockpile {type}: no stockpile for it");
                    return;
                }
                stock.AddStock(c, archetype, equipment, FP.FromDouble(amount));
            });

            country.SetMethod("set_technology", (ref ScriptCall call) =>
            {
                if (Silent) return;   // HOI4 lists no line for it
                var research = Hoi4.Research.Hoi4Research.Instance;
                if (research == null) return;
                ushort c = call.Self<CountryScope>().Id;
                var t = call.Table(1);
                var names = new List<string>();
                t.FieldNames(names);
                names.Sort(System.StringComparer.Ordinal);
                foreach (string name in names)
                {
                    if (name == "popup" || t.Number(name) < 1) continue;
                    var tech = research.Tech(name);
                    if (tech == null) { Engine.ReportUnsupported("technology", name); continue; }
                    research.Grant(c, research.TechIndex(name));
                }
            });

            country.SetMethod("set_party_name", (ref ScriptCall call) =>
            {
                var t = call.Table(1);
                string ideology = t.String("ideology"), key = t.String("name");
                string name = key != null && Hoi4Text.Has(key) ? Hoi4Text.Get(key) : key;
                if (DescribedOnCountry(ref call, "set_party_name", ideology ?? "", name ?? "")) return;
                Hoi4Politics.SetPartyName(call.Self<CountryScope>().Id, ideology, name);
            });

            country.SetMethod("build_railway", (ref ScriptCall call) =>
            {
                var t = call.Table(1);
                int level = (int)t.Number("level", 1);
                var path = new List<ushort>();
                var p = t.Table("path");
                for (int i = 1; i <= p.Length; i++) path.Add((ushort)p[i].Number());
                if (path.Count < 2 && t.Has("start_province") && t.Has("target_province"))
                {
                    path.Clear();
                    path.Add((ushort)t.Number("start_province"));
                    path.Add((ushort)t.Number("target_province"));
                }
                if (path.Count < 2) return;
                if (DescribedOnCountry(ref call, "build_railway", level, (int)path[0], (int)path[path.Count - 1])) return;
                int built = 0;
                for (int i = 1; i < path.Count; i++)
                {
                    ushort a = path[i - 1], b = path[i];
                    if (Hoi4.Supply.Hoi4Railways.RailLevel(a, b) >= level) continue;
                    Hoi4.Supply.Hoi4Railways.SetRailLevel(a, b, level);
                    built++;
                }
                Core.Recording.SessionRecorder.Note("script", "railway", call.Self<CountryScope>().Id, 0, path[0], path[path.Count - 1],
                    $"level {level} railway, {built} of {path.Count - 1} links built");
            });

            // research sharing groups (Hoi4TechSharing): c:add_to_tech_sharing_group("ger_fra_research")
            country.SetMethod("add_to_tech_sharing_group", (ref ScriptCall call) =>
            {
                string group = call.String(1) ?? call.Table(1).String("group");
                if (DescribedOnCountry(ref call, "add_to_tech_sharing_group", group ?? "")) return;
                Hoi4.Research.Hoi4TechSharing.Join(call.Self<CountryScope>().Id, group);
            });
            country.SetMethod("remove_from_tech_sharing_group", (ref ScriptCall call) =>
            {
                string group = call.String(1) ?? call.Table(1).String("group");
                if (DescribedOnCountry(ref call, "remove_from_tech_sharing_group", group ?? "")) return;
                Hoi4.Research.Hoi4TechSharing.Leave(call.Self<CountryScope>().Id, group);
            });
            country.SetMethod("is_in_tech_sharing_group", (ref ScriptCall call) =>
                call.Return(Hoi4.Research.Hoi4TechSharing.IsMember(call.Self<CountryScope>().Id, call.String(1))));


            state.SetMethod("add_resource", (ref ScriptCall call) =>
            {
                var t = call.Table(1);
                string type = t.String("type");
                int amount = (int)t.Number("amount");
                int s = call.Self<StateScope>().Id;
                if (DescribedOnState(ref call, "add_resource", type ?? "", amount)) return;
                var info = Hoi4StateData.Get(s);
                if (info == null || type == null || amount == 0) return;
                info.Resources.TryGetValue(type, out int have);
                info.Resources[type] = System.Math.Max(0, have + amount);
            });

            state.SetMethod("remove_building", (ref ScriptCall call) =>
            {
                var t = call.Table(1);
                string building = t.String("type");
                int levels = (int)t.Number("level", 1);
                int s = call.Self<StateScope>().Id;
                if (DescribedOnState(ref call, "remove_building", building ?? "", levels)) return;
                if (building == null) return;
                if (t.Has("province") || Hoi4.Construction.Hoi4Construction.IsProvinceBuilding(building))
                {
                    Core.Recording.SessionRecorder.Note("script", "unsupported", StateOwner(s), 0, (ushort)t.Number("province"), 0,
                        $"remove_building {building} in a province: province buildings have no levels in play yet");
                    return;
                }
                int remove = System.Math.Min(levels, Hoi4.Construction.Hoi4Buildings.Level(s, building));
                if (remove > 0) Hoi4.Construction.Hoi4Buildings.Add(s, building, -remove);
            });

            // strength_ratio { tag = X, ratio = { ">", 0.6 } }: our divisions' strength over theirs
            country.SetMethod("strength_ratio", (ref ScriptCall call) =>
            {
                var t = call.Table(1);
                ushort us = call.Self<CountryScope>().Id, them = TableCountry(t, "tag").Id;
                var r = t.Table("ratio");
                double ours = ArmyStrength(us), theirs = ArmyStrength(them);
                double ratio = theirs > 0 ? ours / theirs : ours > 0 ? double.MaxValue : 0;
                call.Return(r.IsValid && Compare(r[1].String ?? ">", ratio, r[2].Number()));
            });

            // fighting_army_strength_ratio { tag, ratio }: as strength_ratio (HOI4 counts the divisions able to fight:
            // every division here); the ratio may name a variable (global.deployed_manpower_ratio_needed_for_anschluss)
            country.SetMethod("fighting_army_strength_ratio", (ref ScriptCall call) =>
            {
                var t = call.Table(1);
                ushort us = call.Self<CountryScope>().Id, them = TableCountry(t, "tag").Id;
                var r = t.Table("ratio");
                double ours = ArmyStrength(us), theirs = ArmyStrength(them);
                double ratio = theirs > 0 ? ours / theirs : ours > 0 ? double.MaxValue : 0;
                call.Return(r.IsValid && Compare(r[1].String ?? ">", ratio, Value(call.Self<CountryScope>(), r[2]).ToDouble()));
            });
            // is_special_project_completed("sp:sp_nuclear_reactor"): there are no special projects yet, so none is
            // completed (its tooltip says which one)
            country.SetMethod("is_special_project_completed", (ref ScriptCall call) => call.Return(false));
            // has_volunteers_amount_from { tag, count = { ">", 1 } }: no volunteers can be sent yet, so none
            country.SetMethod("has_volunteers_amount_from", (ref ScriptCall call) =>
            {
                var count = call.Table(1).Table("count");
                call.Return(count.IsValid ? Compare(count[1].String ?? ">", 0, count[2].Number())
                                          : Compare(">=", 0, call.Table(1).Number("count")));
            });

            // any_country_with_original_tag_of(fn, { target = { "LIT", "LAT" } }): the countries of those tags and
            // their civil wars' revolters that exist; the any_other_ form leaves this country out
            country.SetMethod("any_country_with_original_tag_of", (ref ScriptCall call) =>
                call.Return(Any(ref call, OriginalTagsOf(call.Table(2).Table("target"), 0), call.Function(1))));
            country.SetMethod("any_other_country_with_original_tag_of", (ref ScriptCall call) =>
                call.Return(Any(ref call, OriginalTagsOf(call.Table(2).Table("target"), call.Self<CountryScope>().Id), call.Function(1))));

            // any_state_of(fn, { target = { 777, 773 } }): the states listed
            country.SetMethod("any_state_of", (ref ScriptCall call) =>
            {
                var list = new List<StateScope>();
                var targets = call.Table(2).Table("target");
                for (int i = 1; i <= targets.Length; i++)
                    if (State((int)targets[i].Number(-1)) is StateScope s) list.Add(s);
                call.Return(Any(ref call, list, call.Function(1)));
            });
        }

        static List<CountryScope> OriginalTagsOf(ScriptTable targets, ushort except)
        {
            var list = new List<CountryScope>();
            for (int i = 1; i <= targets.Length; i++)
                foreach (ushort id in Hoi4.Diplomacy.Hoi4CivilWars.WithOriginal(Country(targets[i].String).Id))
                    if (id != except && Exists(id)) list.Add(Country(id));
            return list;
        }

        /// <summary>A country's army strength for strength_ratio: the sum of its divisions' strength.</summary>
        // every country's division strength, summed in one pass over the divisions and kept for the hour: the war AI
        // weighs whole sides (40 countries behind a guarantee) for every war goal daily, a pass each was 100+ ms a day
        static readonly Dictionary<ushort, double> strengthCache = new Dictionary<ushort, double>();
        static ulong strengthTick = ulong.MaxValue;

        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetStrength() { strengthCache.Clear(); strengthTick = ulong.MaxValue; }

        static double ArmyStrength(ushort country)
        {
            var divisions = Hoi4Divisions.Instance;
            if (divisions == null || country == 0) return 0;
            ulong tick = gameState.Time.CurrentTick;
            if (tick != strengthTick)
            {
                strengthTick = tick;
                strengthCache.Clear();
                var units = gameState.Units;
                foreach (var d in divisions.All.Values)
                {
                    if (!units.HasUnit(d.UnitId)) continue;
                    ushort c = units.GetUnit(d.UnitId).countryID;
                    strengthCache.TryGetValue(c, out double had);
                    strengthCache[c] = had + d.Strength.ToDouble();
                }
            }
            return strengthCache.TryGetValue(country, out double sum) ? sum : 0;
        }

        /// <summary>The equipment version add_equipment_to_stockpile adds: the version named, or for an archetype
        /// ("infantry_equipment") the newest one the country has researched, else its oldest.</summary>
        static string StockpileEquipment(ushort country, string type)
        {
            if (type == null) return null;
            Hoi4.Production.Hoi4EquipmentCatalog.EnsureLoaded();
            var e = Hoi4.Production.Hoi4EquipmentCatalog.Get(type);
            if (e != null) return e.Name;
            var research = Hoi4.Research.Hoi4Research.Instance;
            Hoi4.Production.Hoi4EquipmentCatalog.Entry best = null;
            if (research != null)
                for (int i = 0; research.Tech(i) is Hoi4.Research.TechDef tech; i++)
                {
                    if (!research.Known(country, i)) continue;
                    foreach (string name in tech.Equipment)
                    {
                        var x = Hoi4.Production.Hoi4EquipmentCatalog.Get(name);
                        if (x != null && x.Archetype == type && x.VariantOf == null
                            && (best == null || Hoi4.Production.Hoi4EquipmentCatalog.Compare(x, best) > 0)) best = x;
                    }
                }
            return (best ?? Hoi4.Production.Hoi4EquipmentCatalog.Oldest(type))?.Name;
        }
    }
}
