using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using Core;
using Core.Loaders;
using Core.Modding;
using Newtonsoft.Json.Linq;

namespace Hoi4.UI
{
    /// <summary>
    /// GAME: HOI4 texts the game shows that are not in the engine's localisation (common/hoi4_texts.json5, written by
    /// the converter): screen labels, the effect templates (EFFECT_*), technology category and building names, and the
    /// tooltip texts focus scripts list (custom_effect_tooltip). They keep HOI4's markup, which this class turns into
    /// UI Toolkit rich text:
    /// - §X ... §! colour codes (Y and H yellow, G green, R red, O orange, B blue, g grey, W and T white...), nested;
    /// - $FIELD|format$ fields (Format): a colour letter, + colours by sign (green above zero, red below), = shows the
    ///   plus sign, % shows a share as percent, a digit is the decimals;
    /// - \n (written as a backslash and n in the localisation) breaks the line; £icon£ text icons are left out.
    /// </summary>
    public static class Hoi4Text
    {
        const string File = "common/hoi4_texts.json5";
        static Dictionary<string, string> texts;
        static Dictionary<string, JToken> tooltips;

        static readonly Dictionary<char, string> Colours = new Dictionary<char, string>
        {
            ['Y'] = "#EAC522", ['H'] = "#EAC522", ['G'] = "#55A95A", ['R'] = "#D15142", ['O'] = "#EA8C22",
            ['B'] = "#5AA0E0", ['g'] = "#A0A0A0", ['W'] = "#F2F0E6", ['T'] = "#F2F0E6", ['C'] = "#4ED1D1",
            ['L'] = "#C39BD3", ['b'] = "#202020",
            ['D'] = "#C8B48C",   // not HOI4's: the tan its tooltips write descriptions in (a national spirit's)
        };
        // HOI4's own colour codes (interface/core.gfx textcolors): the tooltips, drawn in HOI4's bitmap font
        static readonly Dictionary<char, string> TooltipColours = new Dictionary<char, string>
        {
            ['Y'] = "#FFBD00", ['H'] = "#FFBD00", ['G'] = "#009F03", ['R'] = "#FF3232", ['O'] = "#FF7019",
            ['B'] = "#0000FF", ['g'] = "#B0B0B0", ['W'] = "#FFFFFF", ['T'] = "#FFFFFF", ['C'] = "#23CEFF",
            ['L'] = "#C3B091", ['b'] = "#000000",
            ['D'] = "#C8B48C",
        };
        static readonly Regex Field = new Regex(@"\$([A-Za-z_]+)(?:\|([^$]*))?\$", RegexOptions.Compiled);
        // £name£, or £name ended by a space (which the icon takes: "Cost (£pol_power ): 150"); £name|n is frame n
        // of a sprite of several (£daynight|2: the moon), drawn from texticons/name@n.png
        static readonly Regex Icon = new Regex(@"£([A-Za-z0-9_]+)(?:\|(\d+))?(?:£| ?)", RegexOptions.Compiled);
        // @TAG: the country's small flag in a tooltip (HOI4's "Owner: @GER§HThe German Reich§!")
        static readonly Regex Flag = new Regex(@"@([A-Z][A-Z0-9]{2})", RegexOptions.Compiled);

        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.SubsystemRegistration)]
        static void Reset() { texts = null; tooltips = null; }

        static void Load()
        {
            if (texts != null) return;
            texts = new Dictionary<string, string>();
            tooltips = new Dictionary<string, JToken>();
            if (!DataFileResolver.IsInitialized) { texts = null; return; }
            string path = DataFileResolver.Resolve(File);
            if (!System.IO.File.Exists(path))
            {
                ArchonLogger.LogWarning($"Hoi4Text: no {File} (run Tools/hoi4_convert.py); texts show their keys", "game_ui");
                return;
            }
            var doc = Json5Loader.LoadJson5File(path);
            if (doc["texts"] is JObject t) foreach (var p in t.Properties()) texts[p.Name] = (string)p.Value;
            if (doc["tooltips"] is JObject tt) foreach (var p in tt.Properties()) tooltips[p.Name] = p.Value;
        }

        /// <summary>A text by key, with its markup (the key itself when missing).</summary>
        public static string Get(string key)
        {
            Load();
            return texts != null && key != null && texts.TryGetValue(key, out string s) ? s : key;
        }

        /// <summary>Whether the file has the text.</summary>
        public static bool Has(string key)
        {
            Load();
            return texts != null && key != null && texts.ContainsKey(key);
        }

        /// <summary>A script's tooltip text for a country (its ruling ideology's version where it differs, the
        /// country's own names and the bracketed code filled in: Hoi4Loc); null when there is none.</summary>
        public static string Tooltip(string key, ushort country)
        {
            Load();
            if (tooltips == null || key == null || !tooltips.TryGetValue(key, out var v)) return null;
            string s = v is JObject per ? (string)per[Hoi4.Modifiers.Hoi4Politics.Ruling(country)] : (string)v;
            return Hoi4Loc.Fill(s, country);
        }

        /// <summary>Fill a template's $FIELD|format$ fields (the result keeps HOI4's markup: pass it to Rich).
        /// A field without a value stays as it is.</summary>
        public static string Format(string template, params (string key, object value)[] fields)
        {
            if (string.IsNullOrEmpty(template)) return template;
            return Field.Replace(template, m =>
            {
                string key = m.Groups[1].Value, flags = m.Groups[2].Value;
                object value = null;
                foreach (var f in fields) if (f.key == key) { value = f.value; break; }
                if (value == null) return m.Value;
                string text;
                char colour = '\0';
                foreach (char ch in flags) if (ch == 'G' || ch == 'R' || ch == 'Y' || ch == 'H') { colour = ch; break; }
                if (value is string str) text = str;
                else
                {
                    // HOI4's flags: % times 100 with a % sign, %% only the sign; = a + before positives; + positive
                    // is good (green, negative red), - positive is bad; a digit the decimals, cut, not rounded
                    // (HOI4 shows 0.25 with one decimal as 0.2)
                    double n = System.Convert.ToDouble(value, CultureInfo.InvariantCulture);
                    bool rawPercent = flags.Contains("%%");
                    bool percent = rawPercent || flags.IndexOf('%') >= 0;
                    if (percent && !rawPercent) n *= 100;
                    int decimals = -1;
                    foreach (char ch in flags) if (char.IsDigit(ch)) { decimals = ch - '0'; break; }
                    if (decimals < 0) decimals = System.Math.Abs(n - System.Math.Round(n)) < 1e-9 ? 0 : 1;
                    double scale = System.Math.Pow(10, decimals);
                    n = System.Math.Truncate(n * scale + (n >= 0 ? 1e-6 : -1e-6)) / scale;
                    text = n.ToString("F" + decimals, CultureInfo.InvariantCulture) + (percent ? "%" : "");
                    if (flags.IndexOf('=') >= 0 && n > 0) text = "+" + text;
                    if (flags.IndexOf('+') >= 0) colour = n > 0 ? 'G' : n < 0 ? 'R' : colour;
                    else if (flags.IndexOf('-') >= 0) colour = n > 0 ? 'R' : n < 0 ? 'G' : colour;
                }
                return colour != '\0' ? $"§{colour}{text}§!" : text;
            });
        }

        /// <summary>HOI4 markup as UI Toolkit rich text: colour codes to colour tags (open ones closed at the end),
        /// \n to a line break. Text icons are left out, but for the ticks (£trigger_yes£, £trigger_no£), drawn as
        /// √ and × (a label can't show pictures).</summary>
        public static string Rich(string s) => Rich(s, false);

        /// <summary>Rich text for a tooltip (Hoi4Tooltips): HOI4's own colour codes, and text icons as the tooltip
        /// layer's inline icons (Utils.Tooltips.IconMark), drawn from gfx/texticons.</summary>
        public static string TooltipRich(string s) => Rich(s, true);

        static string Rich(string s, bool tooltip)
        {
            if (string.IsNullOrEmpty(s)) return s;
            s = Icon.Replace(s.Replace("\\n", "\n"), m =>
            {
                string name = m.Groups[1].Value;
                if (tooltip)
                {
                    string frame = m.Groups[2].Value;
                    return global::Utils.Tooltips.IconMark(frame.Length > 0 && frame != "1" ? name + "@" + frame : name);
                }
                return name == "trigger_yes" ? "§G√§! " : name == "trigger_no" ? "§R×§! " : "";
            });
            if (s.IndexOf('@') >= 0)
            {
                var countries = Engine.ArchonEngine.Instance?.GameState?.Countries;
                s = Flag.Replace(s, m => countries == null || countries.GetCountryIdFromTag(m.Groups[1].Value) == 0 ? m.Value
                    : tooltip ? global::Utils.Tooltips.IconMark("@" + m.Groups[1].Value) : "");
            }
            var colours = tooltip ? TooltipColours : Colours;
            var sb = new StringBuilder(s.Length + 32);
            int open = 0;
            for (int i = 0; i < s.Length; i++)
            {
                char ch = s[i];
                if (ch == '§' && i + 1 < s.Length)
                {
                    char code = s[++i];
                    if (code == '!') { if (open > 0) { sb.Append("</color>"); open--; } }
                    else if (colours.TryGetValue(code, out string hex)) { sb.Append("<color=").Append(hex).Append('>'); open++; }
                    continue;
                }
                if (ch == '<') { sb.Append("<noparse><</noparse>"); continue; }
                sb.Append(ch);
            }
            for (; open > 0; open--) sb.Append("</color>");
            return sb.ToString();
        }

        /// <summary>HOI4's dashed line opening a tooltip's delayed part (Tooltips.MoreMark): what follows shows only
        /// once the pointer stays a second, as HOI4's pdx_tooltip_delayed texts (descriptions, click hints).</summary>
        public static readonly string MoreLine = global::Utils.Tooltips.MoreMark + "--------------\n";

        /// <summary>A name in yellow (§Y...§!).</summary>
        public static string Yellow(string s) => $"§Y{s}§!";
    }
}
