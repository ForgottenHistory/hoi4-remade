using System.Collections.Generic;
using System.Text.RegularExpressions;
using Hoi4.Units;
using Scripting;
using FP = Core.Data.FixedPoint64;

namespace Hoi4.Scripts
{
    /// <summary>
    /// GAME: HOI4's division template and unit effects on the game's templates and divisions (Hoi4Divisions):
    /// division_template (a template from script: regiments and support on the designer's grid), has_template,
    /// create_unit (ready divisions of a template, with the equipment and experience shares given, free), and
    /// delete_unit_template_and_units (the template, its divisions in the field and its training orders).
    /// Ships: create_equipment_variant of a ship hull (a design, no research needed), create_ship (into service at
    /// the deployment base), add_equipment_production of a ship hull (a naval line). Not yet: a template's is_locked, division_cap, force_allow_recruiting, its names group and model.
    /// </summary>
    public static partial class Hoi4Script
    {
        static readonly Regex TemplateInDivision = new Regex("division_template\\s*=\\s*\"([^\"]+)\"", RegexOptions.Compiled);
        static readonly Regex ExperienceInDivision = new Regex("start_experience_factor\\s*=\\s*([0-9.]+)", RegexOptions.Compiled);
        static readonly Regex EquipmentInDivision = new Regex("start_equipment_factor\\s*=\\s*([0-9.]+)", RegexOptions.Compiled);

        static void UnitBindings(ScriptType country, ScriptType state)
        {
            country.SetMethod("add_command_power", (ref ScriptCall call) =>
            {
                double amount = call.Number(1);
                if (DescribedOnCountry(ref call, "add_command_power", amount)) return;
                Hoi4.Modifiers.Hoi4CommandPower.Add(call.Self<CountryScope>().Id, FP.FromDouble(amount));
            });
            country.SetMethod("command_power", (ref ScriptCall call) =>
                call.Return(Compare(ref call, 1, Hoi4.Modifiers.Hoi4CommandPower.Of(call.Self<CountryScope>().Id).ToDouble())));
            country.SetMethod("has_template", (ref ScriptCall call) =>
            {
                string tag = call.Self<CountryScope>().Tag;
                call.Return(Hoi4Divisions.Instance != null && Hoi4Divisions.Instance.HasTemplate(tag, call.String(1)));
            });
            country.SetMethod("division_template", (ref ScriptCall call) =>
            {
                if (Silent) return;   // HOI4 lists no line for it
                ushort c = call.Self<CountryScope>().Id;
                var t = call.Table(1);
                var divisions = Hoi4Divisions.Instance;
                string name = t.String("name");
                if (divisions == null || c == 0 || string.IsNullOrEmpty(name)) return;
                if (divisions.HasTemplate(call.Self<CountryScope>().Tag, name)) return;   // content checks has_template first
                var design = new Hoi4TemplateDesign { Name = name, Priority = (int)t.Number("priority", Hoi4Divisions.Normal) };
                ReadSlots(t.Table("regiments"), (type, x, y) => design.SetRegiment(x, y, type));
                ReadSlots(t.Table("support"), (type, x, y) => design.SetSupport(y, type));
                if (design.Regiments.Count == 0) return;
                divisions.SaveTemplate(gameState, c, null, design);
            });
            // a named equipment design (Germany's Sturmpanzer): tank designs only so far (Hoi4TankDesigns); HOI4 lists
            // no line for it
            country.SetMethod("create_equipment_variant", (ref ScriptCall call) =>
            {
                if (Silent) return;
                var t = call.Table(1);
                var mods = new List<(string, string)>();
                var ups = new List<(string, int)>();
                var names = new List<string>();
                var m = t.Table("modules");
                if (m.IsValid) { m.FieldNames(names); foreach (string slot in names) mods.Add((slot, m.String(slot))); }
                var u = t.Table("upgrades");
                names.Clear();
                if (u.IsValid) { u.FieldNames(names); names.Sort(System.StringComparer.Ordinal); foreach (string up in names) ups.Add((up, (int)u.Number(up))); }
                ushort c = call.Self<CountryScope>().Id;
                if (Hoi4.Navy.Hoi4ShipDesigns.Hull(t.String("type")) != null) // a ship design: needs no research, as in HOI4
                {
                    var dict = new List<KeyValuePair<string, string>>();
                    foreach (var (slot, mod) in mods) dict.Add(new KeyValuePair<string, string>(slot, mod));
                    var d = Hoi4.Navy.Hoi4ShipDesigns.Make(call.Self<CountryScope>().Tag, t.String("name"), t.String("type"), dict);
                    if (d != null && Hoi4.Navy.Hoi4ShipDesigns.Get(d.Id) == null)
                    {
                        d.NameGroup = t.String("name_group");
                        d.Obsolete = t.Bool("obsolete");
                        Hoi4.Navy.Hoi4ShipDesigns.Register(d);
                    }
                    return;
                }
                if (!Hoi4.Production.Hoi4TankDesigns.CreateNamed(gameState, c, t.String("name"), t.String("type"), mods, ups))
                    Core.Recording.SessionRecorder.Note("script", "unsupported", c, 0, 0, 0, $"create_equipment_variant {t.String("type")}: not a tank chassis");
            });
            // a ship of a design, into service at the deployment base (Hoi4Navy.Commission)
            country.SetMethod("create_ship", (ref ScriptCall call) =>
            {
                var t = call.Table(1);
                string creator = t.String("creator") ?? call.Self<CountryScope>().Tag;
                var d = Hoi4.Navy.Hoi4ShipDesigns.Resolve(creator, t.String("equipment_variant"), t.String("type"));
                if (DescribedOnCountry(ref call, "create_ship", d?.Name ?? t.String("type") ?? "", creator)) return;
                ushort c = call.Self<CountryScope>().Id;
                if (d == null || Hoi4.Navy.Hoi4Navy.Instance?.Commission(c, d.Id, t.String("name"), "script") == null)
                    Core.Recording.SessionRecorder.Note("script", "unsupported", c, 0, 0, 0, $"create_ship {t.String("type")}: no design or naval base");
            });
            // ships under construction (ship hulls: a naval line, its first ship that far along); land equipment isn't in
            country.SetMethod("add_equipment_production", (ref ScriptCall call) =>
            {
                var t = call.Table(1);
                var eq = t.Table("equipment");
                string type = eq.IsValid ? eq.String("type") : null;
                string creator = (eq.IsValid ? eq.String("creator") : null) ?? call.Self<CountryScope>().Tag;
                var d = Hoi4.Navy.Hoi4ShipDesigns.Resolve(creator, eq.IsValid ? eq.String("version_name") : null, type);
                if (DescribedOnCountry(ref call, "add_equipment_production", d?.Name ?? type ?? "")) return;
                ushort c = call.Self<CountryScope>().Id;
                var production = Hoi4.Production.Hoi4Production.Instance;
                if (d == null || production == null || !production.IsReady)
                {
                    Core.Recording.SessionRecorder.Note("script", "unsupported", c, 0, 0, 0, $"add_equipment_production {type}: not a ship hull");
                    return;
                }
                var line = production.AddNavalLine(c, d.Id, (int)t.Number("requested_factories", 1), (int)t.Number("amount", 1), t.String("name"));
                if (line != null) line.Progress = Hoi4.Production.Hoi4Production.ShipCost(d.Id) * FP.FromDouble(t.Number("progress", 0));
            });
            country.SetMethod("delete_unit_template_and_units", (ref ScriptCall call) =>
            {
                var t = call.Table(1);
                string template = t.String("division_template");
                bool disband = t.Bool("disband");
                if (DescribedOnCountry(ref call, "delete_unit_template_and_units", template ?? "", disband)) return;
                DeleteTemplateAndUnits(call.Self<CountryScope>().Id, template, disband);
            });
            country.SetMethod("create_unit", (ref ScriptCall call) =>
            {
                ushort c = call.Self<CountryScope>().Id;
                CreateUnits(ref call, c, Hoi4.Deployment.Hoi4Deployment.Instance?.DefaultProvince(c) ?? 0, 0);
            });
            state.SetMethod("create_unit", (ref ScriptCall call) =>
            {
                int s = call.Self<StateScope>().Id;
                var t = call.Table(1);
                ushort owner = t.IsValid && t.Has("owner") ? CountryValue(t["owner"]).Id : StateOwner(s);
                CreateUnits(ref call, owner, ProvinceFor(s, owner), s);
            });
        }

        // the battalions of a regiments or support table: type = { {x, y}, ... } or type = {x, y}
        static void ReadSlots(ScriptTable t, System.Action<string, int, int> add)
        {
            if (!t.IsValid) return;
            var names = new List<string>();
            t.FieldNames(names);
            names.Sort(System.StringComparer.Ordinal);    // the same order everywhere
            foreach (string type in names)
            {
                var v = t.Table(type);
                if (!v.IsValid) continue;
                if (v.Has("x") || v.Has("y")) { add(type, (int)v.Number("x"), (int)v.Number("y")); continue; }
                for (int i = 1; i <= v.Length; i++)
                {
                    var p = v[i].Table;
                    if (p.IsValid) add(type, (int)p.Number("x"), (int)p.Number("y"));
                }
            }
        }

        // create_unit { division = "division_template = \"X\" start_experience_factor = 1 start_equipment_factor = 0.7",
        // owner, count }: count ready divisions of the owner's template in the province
        static void CreateUnits(ref ScriptCall call, ushort owner, ushort province, int state)
        {
            var t = call.Table(1);
            // HOI4's source escapes the quotes inside the string (division_template = \"Straf-Division\"): unescape them
            string division = (t.String("division") ?? "").Replace("\\\"", "\"");
            var m = TemplateInDivision.Match(division);
            string template = m.Success ? m.Groups[1].Value : null;
            int count = System.Math.Max(1, (int)t.Number("count", 1));
            if (describing != null)
            {
                describing.Entries.Add(new EffectDescription.Entry(EffectDescription.ScopeKind.Root, describing.Root,
                    "create_unit", new object[] { (int)owner, count, state }));
                return;
            }
            var divisions = Hoi4Divisions.Instance;
            string tag = Country(owner).Tag;
            if (divisions == null || owner == 0 || province == 0 || template == null || !divisions.HasTemplate(tag, template))
            {
                Core.Recording.SessionRecorder.Note("units", "not_created", owner, 0, province, 0, $"{template ?? division}: no such template or place");
                return;
            }
            FP equipment = Factor(EquipmentInDivision, division, 1), experience = Factor(ExperienceInDivision, division, 0);
            for (int i = 0; i < count; i++)
            {
                var d = divisions.NewDivision(tag, template, equipment, experience);
                ushort unit = d == null ? (ushort)0 : divisions.Deploy(d, province, owner);
                if (unit != 0) Core.Recording.SessionRecorder.Note("units", "created", owner, unit, province, 0, $"{d.Name} (script)");
            }
        }

        static FP Factor(Regex r, string division, double fallback)
        {
            var m = r.Match(division);
            return FP.FromDouble(m.Success && double.TryParse(m.Groups[1].Value, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out double v) ? System.Math.Max(0, System.Math.Min(1, v)) : fallback);
        }

        // a state's land province for the owner's new divisions: its first one the owner holds, else its first
        static ushort ProvinceFor(int state, ushort owner)
        {
            ushort first = 0;
            foreach (ushort p in Hoi4.Map.Hoi4Regions.ProvincesOf(state))
            {
                if (Hoi4.Map.Hoi4Regions.IsWater(p)) continue;
                if (first == 0) first = p;
                if (gameState.Provinces.GetProvinceOwner(p) == owner && gameState.Provinces.GetProvinceController(p) == owner) return p;
            }
            return first;
        }

        /// <summary>The template goes, with its divisions in the field (disband: their equipment and men come back,
        /// as the disband button; else they are simply removed) and its training orders.</summary>
        static void DeleteTemplateAndUnits(ushort country, string template, bool disband)
        {
            var divisions = Hoi4Divisions.Instance;
            string tag = Country(country).Tag;
            if (divisions == null || country == 0 || template == null || !divisions.HasTemplate(tag, template)) return;
            var gone = new List<ushort>();
            foreach (var kv in divisions.All)
                if (kv.Value.Tag == tag && kv.Value.Template == template) gone.Add(kv.Key);
            gone.Sort();
            foreach (ushort id in gone)
            {
                var d = divisions.Get(id);
                if (gameState.Units.HasUnit(id))
                {
                    if (disband && d != null) Hoi4.Deployment.Hoi4Deployment.Refund(gameState, country, d);
                    gameState.Units.DisbandUnit(id, Core.Units.DestructionReason.Disbanded);
                }
                divisions.Remove(id);
                Core.Recording.SessionRecorder.Note("units", disband ? "disbanded" : "removed", country, id, 0, 0, $"{d?.Name} (script: {template} deleted)");
            }
            var deployment = Hoi4.Deployment.Hoi4Deployment.Instance;
            if (deployment != null)
            {
                var orders = new List<int>();
                foreach (var o in deployment.Orders(country)) if (o.Template == template) orders.Add(o.Id);
                foreach (int o in orders) deployment.RemoveOrder(country, o);
            }
            divisions.DeleteTemplate(tag, template);
        }
    }
}
