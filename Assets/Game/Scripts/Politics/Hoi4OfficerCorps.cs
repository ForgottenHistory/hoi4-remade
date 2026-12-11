using System.Collections.Generic;
using System.Text;
using Core;
using Core.Modding;
using Hoi4.Modifiers;
using Hoi4.UI;
using Newtonsoft.Json.Linq;

namespace Hoi4.Politics
{
    /// <summary>
    /// GAME: the modifier cells of HOI4's Officer Corps screen (Hoi4OfficerCorpsPanel), from the converter's
    /// common/hoi4_officer_corps.json5 (Tools/hoi4_officers.py): per section (army, navy, air, special_forces) the
    /// modifiers HOI4 lists there, each with its name, description, base value (a define) and how its number is
    /// written. A cell shows the base plus the country's modifier (Hoi4Modifiers.Sum), so the cells' keys are among
    /// the keys Hoi4Modifiers keeps (ModifierKeys). Most of them no system reads yet: the screen shows what ideas,
    /// advisors, technologies and doctrines add up to.
    /// </summary>
    public static class Hoi4OfficerCorps
    {
        const string File = "common/hoi4_officer_corps.json5";

        public sealed class Cell
        {
            public string Key, Name, Desc;
            public double Base;
            public char Kind;      // '%' a share (x100), 'n' a number, 'h' hours
            public int Good;       // +1: more is better, -1: less is
        }

        static Dictionary<string, Cell[]> sections;
        static bool tried;     // the file was looked for (not just asked before the data directory was known)

        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.SubsystemRegistration)]
        static void Reset() { sections = null; tried = false; }

        /// <summary>A section's cells in HOI4's order (empty: no data file, or an unknown section).</summary>
        public static IReadOnlyList<Cell> Cells(string section)
        {
            Load();
            if (sections.Count == 0 && DataFileResolver.IsInitialized && !tried) { sections = null; Load(); }
            return sections.TryGetValue(section, out var c) ? c : System.Array.Empty<Cell>();
        }

        /// <summary>Every cell's modifier key, for Hoi4Modifiers to give them ids.</summary>
        public static IEnumerable<string> ModifierKeys()
        {
            Load();
            foreach (var cells in sections.Values)
                foreach (var c in cells) yield return c.Key;
        }

        /// <summary>What the country's sources add to the cell's base.</summary>
        public static double Modifier(ushort country, Cell cell) => Hoi4Modifiers.Sum(country, cell.Key).ToDouble();

        /// <summary>The cell's number as HOI4 writes it: "115%", "5", "108 H".</summary>
        public static string Shown(Cell cell, double value)
        {
            if (cell.Kind == '%') return System.Math.Round(value * 100.0, System.MidpointRounding.AwayFromZero).ToString("0") + "%";
            string n = System.Math.Round(value, 1).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture);
            return cell.Kind == 'h' ? n + " H" : n;
        }

        /// <summary>HOI4's tooltip of a cell: the name, the base value, each source of the modifier, a dashed line
        /// and the description.</summary>
        public static string Tooltip(ushort country, Cell cell)
        {
            var sb = new StringBuilder();
            sb.Append("§H").Append(cell.Name).Append("§!\n");
            sb.Append(Hoi4Text.Format(Hoi4Text.Get(cell.Kind == '%' ? "MODIFIER_BASE_VALUE_PERCENTAGE" : "MODIFIER_BASE_VALUE"),
                                      ("VALUE", cell.Base)));
            var sources = Hoi4Modifiers.Sources(country, cell.Key);
            if (sources.Count > 0) sb.Append('\n');
            // "+" positive is good, "-" positive is bad (Hoi4Text.Format's flags)
            string format = "$V|=" + (cell.Good >= 0 ? "+" : "-") + (cell.Kind == '%' ? "%0" : "0") + "$";
            string unit = cell.Kind == 'h' ? " " + Hoi4Text.Get("MOD_HOUR") : "";
            foreach (var (type, id, value) in sources)
            {
                string name = Hoi4Modifiers.SourceName(country, type, id);
                sb.Append('\n').Append(string.IsNullOrEmpty(name) ? "Other" : Hoi4Loc.Fill(name, country)).Append(": ")
                  .Append(Hoi4Text.Format(format, ("V", value.ToDouble()))).Append(unit);
            }
            if (!string.IsNullOrEmpty(cell.Desc)) sb.Append('\n').Append(Hoi4.UI.Hoi4Text.MoreLine).Append(cell.Desc);
            return sb.ToString();
        }

        static void Load()
        {
            if (sections != null) return;
            var loaded = new Dictionary<string, Cell[]>();
            if (!DataFileResolver.IsInitialized) { sections = loaded; return; }
            sections = loaded;
            tried = true;
            string path = DataFileResolver.Resolve(File);
            if (!System.IO.File.Exists(path))
            {
                ArchonLogger.LogWarning($"Hoi4OfficerCorps: no {File} (run Tools/hoi4_convert.py --only gfx); no modifier cells", "game_ui");
                return;
            }
            if (!(Core.Loaders.Json5Loader.LoadJson5File(path)["sections"] is JObject root)) return;
            foreach (var p in root.Properties())
            {
                var cells = new List<Cell>();
                foreach (var c in (JArray)p.Value)
                {
                    string kind = (string)c["kind"];
                    cells.Add(new Cell
                    {
                        Key = (string)c["key"], Name = (string)c["name"], Desc = (string)c["desc"],
                        Base = (double)c["base"], Kind = string.IsNullOrEmpty(kind) ? 'n' : kind[0], Good = (int)c["good"],
                    });
                }
                sections[p.Name] = cells.ToArray();
            }
        }
    }
}
