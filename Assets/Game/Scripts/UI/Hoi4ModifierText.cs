using System.Collections.Generic;
using Core.Modding;

namespace Hoi4.UI
{
    /// <summary>
    /// GAME: modifiers as HOI4 lists them ("Consumer Goods Factories factor: -10.0%"), from the converter's
    /// common/hoi4_modifier_text.json5: each key's name and its number format in HOI4's $VALUE|format$ flags (its own
    /// where a localisation text writes one, else a guess: see write_modifier_text in Tools/hoi4_convert.py).
    /// Used by idea tooltips (national spirits, advisors, timed ideas) and the effect text's "which grants".
    /// </summary>
    public static class Hoi4ModifierText
    {
        const string File = "common/hoi4_modifier_text.json5";
        static Dictionary<string, (string name, string format)> texts;
        static readonly System.Text.RegularExpressions.Regex PercentKey =
            new System.Text.RegularExpressions.Regex("_factor|_speed|_chance|_efficiency|_bonus|_mult|_reduction|_modifier$");

        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.SubsystemRegistration)]
        static void Reset() => texts = null;

        /// <summary>One modifier with its value, as markup: "Name: §G+10.0%§!".</summary>
        public static string Line(string key, double value)
        {
            Load();
            texts.TryGetValue(key, out var t);
            string name = t.name ?? char.ToUpperInvariant(key[0]) + key.Substring(1).Replace('_', ' ');
            // a key without a text: a percentage when its name says so (as the converter guesses), else a number
            string format = t.format ?? ((key.Contains("_cost") ? "-=" : "+=") + (PercentKey.IsMatch(key) ? "%1" : "1"));
            return name + ": " + Hoi4Text.Format("$V|" + format + "$", ("V", value));
        }

        /// <summary>Several modifiers, joined with the separator (", " inside a sentence, "\n" for a list). A zero is
        /// left out, unless ZEROS (a law's tooltip lists the ones its file sets to 0).</summary>
        public static string Lines(IEnumerable<(string key, double value)> modifiers, string separator, bool zeros = false)
        {
            var parts = new List<string>();
            if (modifiers != null)
                foreach (var (key, value) in modifiers)
                    if (zeros || System.Math.Abs(value) > 1e-9) parts.Add(Line(key, value));
            return string.Join(separator, parts);
        }

        static void Load()
        {
            if (texts != null) return;
            texts = new Dictionary<string, (string, string)>();
            if (!DataFileResolver.IsInitialized) return;
            string path = DataFileResolver.Resolve(File);
            if (!System.IO.File.Exists(path)) return;
            foreach (var p in Core.Loaders.Json5Loader.LoadJson5File(path).Properties())
                texts[p.Name] = ((string)p.Value["name"], (string)p.Value["format"]);
        }
    }
}
