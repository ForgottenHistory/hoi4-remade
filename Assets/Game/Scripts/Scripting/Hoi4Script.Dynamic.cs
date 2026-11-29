using System.Collections.Generic;
using Scripting;

namespace Hoi4.Scripts
{
    public static partial class Hoi4Script
    {
        // each country's dynamic modifiers by name (their modifiers themselves are not applied yet)
        static readonly Dictionary<ushort, HashSet<string>> dynamicModifiers = new Dictionary<ushort, HashSet<string>>();

        /// <summary>Whether the country has a dynamic modifier (add_dynamic_modifier).</summary>
        public static bool HasDynamicModifier(ushort country, string name) =>
            name != null && dynamicModifiers.TryGetValue(country, out var set) && set.Contains(name);

        /// <summary>Give the country a dynamic modifier (scripts; a country's history at the start).</summary>
        public static void AddDynamicModifier(ushort country, string name)
        {
            if (country == 0 || name == null) return;
            if (!dynamicModifiers.TryGetValue(country, out var set)) dynamicModifiers[country] = set = new HashSet<string>();
            set.Add(name);
        }

        /// <summary>Dynamic modifiers: add_dynamic_modifier { modifier = name }, remove_dynamic_modifier { modifier },
        /// has_dynamic_modifier { modifier }. Only that a country has one is kept: what HOI4 computes from its
        /// variables (the modifier's values) is not applied yet, and its days are not counted.</summary>
        static void DynamicModifierBindings(ScriptType t)
        {
            dynamicModifiers.Clear();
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
                if (dynamicModifiers.TryGetValue(call.Self<CountryScope>().Id, out var set)) set.Remove(ModifierName(ref call));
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
