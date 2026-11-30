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
        // each country's dynamic modifiers by name
        static readonly Dictionary<ushort, HashSet<string>> dynamicModifiers = new Dictionary<ushort, HashSet<string>>();
        // the definitions (common/hoi4_dynamic_modifiers.json5): name -> (index, key -> number or variable name)
        static Dictionary<string, (int index, List<(string key, double number, string variable)> values)> dynamicDefs;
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
            if (!dynamicModifiers.TryGetValue(country, out var set)) dynamicModifiers[country] = set = new HashSet<string>();
            if (set.Add(name)) ApplyDynamicModifiers(country);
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
                    keep.Add(def.index);
                    var values = new List<KeyValuePair<string, FP>>(def.values.Count);
                    foreach (var (key, number, variable) in def.values)
                        values.Add(new KeyValuePair<string, FP>(key, variable != null ? CountryVariable(country, variable) : FP.FromDouble(number)));
                    changed |= Hoi4Modifiers.SetSource(country, ModifierSource.SourceType.Custom, DynamicSourceBase + (uint)def.index, values);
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
            if (dynamicModifiers.TryGetValue(country, out var set) && set.Count > 0) ApplyDynamicModifiers(country);
        }

        static Dictionary<string, (int index, List<(string key, double number, string variable)> values)> DynamicDefs()
        {
            if (dynamicDefs != null) return dynamicDefs;
            dynamicDefs = new Dictionary<string, (int, List<(string, double, string)>)>();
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
                if (p.Value is Newtonsoft.Json.Linq.JObject o)
                    foreach (var kv in o.Properties())
                    {
                        if (kv.Value.Type == Newtonsoft.Json.Linq.JTokenType.String) values.Add((kv.Name, 0, (string)kv.Value));
                        else values.Add((kv.Name, (double)kv.Value, null));
                    }
                dynamicDefs[p.Name] = (index++, values);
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
                if (dynamicModifiers.TryGetValue(id, out var set) && set.Remove(ModifierName(ref call))) ApplyDynamicModifiers(id);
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
