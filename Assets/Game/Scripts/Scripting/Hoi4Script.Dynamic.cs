using System.Collections.Generic;
using Core;
using Core.Modifiers;
using Hoi4.Modifiers;
using Scripting;
using FP = Core.Data.FixedPoint64;

namespace Hoi4.Scripts
{
    public static partial class Hoi4Script
    {
        // each country's dynamic modifiers by name, in the order it gained them (the political screen's order)
        static readonly Dictionary<ushort, List<string>> dynamicModifiers = new Dictionary<ushort, List<string>>();
        // the definitions (common/hoi4_dynamic_modifiers.json5): name -> its index, its keys (a number or the
        // variable holding it, in the file's order), and how the political screen shows it (picture: null for one
        // that isn't shown among the national spirits)
        sealed class DynamicDef
        {
            public int Index;
            public List<(string key, double number, string variable)> Values;
            public string Name, Desc, Picture;
        }
        static Dictionary<string, DynamicDef> dynamicDefs;
        // the modifier sources each country has applied (indices), to take off the ones it lost
        static readonly Dictionary<ushort, HashSet<int>> dynamicApplied = new Dictionary<ushort, HashSet<int>>();
        static readonly HashSet<ushort> dynamicPending = new HashSet<ushort>();
        const uint DynamicSourceBase = 0x02000000;   // + the modifier's index: Custom sources (decisions use 0x01000000)
        const string DynamicFile = "common/hoi4_dynamic_modifiers.json5";

        /// <summary>Whether the country has a dynamic modifier (add_dynamic_modifier).</summary>
        public static bool HasDynamicModifier(ushort country, string name) =>
            name != null && dynamicModifiers.TryGetValue(country, out var set) && set.Contains(name);

        /// <summary>Give the country a dynamic modifier (scripts; a country's history at the start).</summary>
        public static void AddDynamicModifier(ushort country, string name)
        {
            if (country == 0 || name == null) return;
            if (!dynamicModifiers.TryGetValue(country, out var list)) dynamicModifiers[country] = list = new List<string>();
            if (list.Contains(name)) return;
            list.Add(name);
            ApplyDynamicModifiers(country);
        }

        /// <summary>The country's dynamic modifiers, in the order it gained them.</summary>
        public static IReadOnlyList<string> DynamicModifiers(ushort country) =>
            dynamicModifiers.TryGetValue(country, out var list) ? list : (IReadOnlyList<string>)System.Array.Empty<string>();

        /// <summary>How a dynamic modifier is shown: its name, description (bracketed code unfilled; null: none) and
        /// picture under the data directory (null: it has no icon, so it isn't among the national spirits).</summary>
        public static (string name, string desc, string picture) DynamicModifierShown(string modifier) =>
            modifier != null && DynamicDefs().TryGetValue(modifier, out var d)
                ? (d.Name ?? modifier, d.Desc, d.Picture != null ? $"gfx/interface/ideas/{d.Picture}.png" : null)
                : (modifier, null, null);

        /// <summary>A dynamic modifier's keys with the values they have for the country now (its variables read),
        /// in the file's order: its tooltip's lines.</summary>
        public static List<(string key, double value)> DynamicModifierValues(ushort country, string modifier)
        {
            var list = new List<(string, double)>();
            if (modifier == null || !DynamicDefs().TryGetValue(modifier, out var d)) return list;
            foreach (var (key, number, variable) in d.Values)
                list.Add((key, variable != null ? CountryVariable(country, variable).ToDouble() : number));
            return list;
        }

        /// <summary>
        /// A country's dynamic modifiers as Hoi4Modifiers sources: each one's keys with their numbers, or the values of
        /// the country's variables they name (MEFO bills: consumer_goods_factor = GER_industrial_consumer_goods_factor).
        /// Applied again when the country gains or loses one and when one of its variables changes; before
        /// Hoi4Modifiers is up (the start modifiers of a history) the country waits for ApplyPendingDynamicModifiers.
        /// Not yet: their enable and remove_trigger, and the days of timed ones.
        /// </summary>
        static void ApplyDynamicModifiers(ushort country)
        {
            if (!Hoi4Modifiers.IsReady) { dynamicPending.Add(country); return; }
            var defs = DynamicDefs();
            dynamicModifiers.TryGetValue(country, out var names);
            if (!dynamicApplied.TryGetValue(country, out var applied)) dynamicApplied[country] = applied = new HashSet<int>();
            var keep = new HashSet<int>();
            bool changed = false;
            if (names != null)
                foreach (string name in names)
                {
                    if (!defs.TryGetValue(name, out var def)) continue;
                    keep.Add(def.Index);
                    var values = new List<KeyValuePair<string, FP>>(def.Values.Count);
                    foreach (var (key, number, variable) in def.Values)
                        values.Add(new KeyValuePair<string, FP>(key, variable != null ? CountryVariable(country, variable) : FP.FromDouble(number)));
                    var named = def;
                    Hoi4Modifiers.NameSource(ModifierSource.SourceType.Custom, DynamicSourceBase + (uint)def.Index,
                        c => Hoi4.UI.Hoi4Loc.Fill(named.Name ?? name, c));
                    changed |= Hoi4Modifiers.SetSource(country, ModifierSource.SourceType.Custom, DynamicSourceBase + (uint)def.Index, values);
                }
            foreach (int gone in applied)
                if (!keep.Contains(gone))
                    changed |= Hoi4Modifiers.SetSource(country, ModifierSource.SourceType.Custom, DynamicSourceBase + (uint)gone, null);
            applied.Clear();
            applied.UnionWith(keep);
            if (changed) Hoi4Modifiers.NotifyChanged(country);
        }

        /// <summary>Apply the dynamic modifiers countries gained before Hoi4Modifiers was up (it calls this).</summary>
        public static void ApplyPendingDynamicModifiers()
        {
            if (dynamicPending.Count == 0) return;
            var pending = new List<ushort>(dynamicPending);
            pending.Sort();
            dynamicPending.Clear();
            foreach (ushort c in pending) ApplyDynamicModifiers(c);
        }

        /// <summary>A country variable changed: its dynamic modifiers may read it.</summary>
        static void DynamicVariableChanged(ushort country)
        {
            if (dynamicModifiers.TryGetValue(country, out var list) && list.Count > 0) ApplyDynamicModifiers(country);
        }

        static Dictionary<string, DynamicDef> DynamicDefs()
        {
            if (dynamicDefs != null) return dynamicDefs;
            dynamicDefs = new Dictionary<string, DynamicDef>();
            if (!Core.Modding.DataFileResolver.IsInitialized) return dynamicDefs;
            string path = Core.Modding.DataFileResolver.Resolve(DynamicFile);
            if (!System.IO.File.Exists(path))
            {
                ArchonLogger.LogWarning($"Hoi4Script: no {DynamicFile} (run Tools/hoi4_convert.py); dynamic modifiers change nothing", Channel);
                return dynamicDefs;
            }
            int index = 0;   // the file is sorted by name: every machine numbers them the same
            foreach (var p in Core.Loaders.Json5Loader.LoadJson5File(path).Properties())
            {
                var values = new List<(string, double, string)>();
                if (p.Value["modifiers"] is Newtonsoft.Json.Linq.JObject o)
                    foreach (var kv in o.Properties())
                    {
                        if (kv.Value.Type == Newtonsoft.Json.Linq.JTokenType.String) values.Add((kv.Name, 0, (string)kv.Value));
                        else values.Add((kv.Name, (double)kv.Value, null));
                    }
                dynamicDefs[p.Name] = new DynamicDef
                {
                    Index = index++, Values = values,
                    Name = (string)p.Value["name"], Desc = (string)p.Value["desc"], Picture = (string)p.Value["picture"],
                };
            }
            return dynamicDefs;
        }

        /// <summary>Dynamic modifiers: add_dynamic_modifier { modifier = name }, remove_dynamic_modifier { modifier },
        /// has_dynamic_modifier { modifier }. Their modifiers apply with the country's variables
        /// (ApplyDynamicModifiers); their days are not counted yet.</summary>
        static void DynamicModifierBindings(ScriptType t)
        {
            dynamicModifiers.Clear();
            dynamicApplied.Clear();
            dynamicPending.Clear();
            dynamicDefs = null;
            gameRules = null;
            t.SetMethod("has_dynamic_modifier", (ref ScriptCall call) =>
                call.Return(HasDynamicModifier(call.Self<CountryScope>().Id, ModifierName(ref call))));
            t.SetMethod("add_dynamic_modifier", (ref ScriptCall call) =>
            {
                if (Silent) return;
                AddDynamicModifier(call.Self<CountryScope>().Id, ModifierName(ref call));
            });
            t.SetMethod("remove_dynamic_modifier", (ref ScriptCall call) =>
            {
                if (Silent) return;
                ushort id = call.Self<CountryScope>().Id;
                if (dynamicModifiers.TryGetValue(id, out var list) && list.Remove(ModifierName(ref call))) ApplyDynamicModifiers(id);
            });
        }

        static Dictionary<string, string> gameRules;

        /// <summary>Each game rule's option: its default (the converter's common/hoi4_game_rules.json5).</summary>
        static Dictionary<string, string> GameRules()
        {
            if (gameRules != null) return gameRules;
            gameRules = new Dictionary<string, string>(System.StringComparer.OrdinalIgnoreCase);
            if (!Core.Modding.DataFileResolver.IsInitialized) return gameRules;
            string path = Core.Modding.DataFileResolver.Resolve("common/hoi4_game_rules.json5");
            if (System.IO.File.Exists(path) && Core.Loaders.Json5Loader.LoadJson5File(path)["rules"] is Newtonsoft.Json.Linq.JObject rules)
                foreach (var p in rules.Properties()) gameRules[p.Name] = (string)p.Value;
            return gameRules;
        }

        static string ModifierName(ref ScriptCall call) => call.String(1) ?? call.Table(1).String("modifier");
    }
}
