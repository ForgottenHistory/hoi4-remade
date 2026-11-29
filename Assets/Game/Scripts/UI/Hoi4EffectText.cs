using System.Collections.Generic;
using System.Text;
using Hoi4.Modifiers;
using Hoi4.Scripts;

namespace Hoi4.UI
{
    /// <summary>
    /// GAME: an effect's description (Hoi4Script.Describe) as HOI4 writes it in a tooltip, from HOI4's own templates
    /// (Hoi4Text: EFFECT_*). Prototype: Tools/prototypes/focus/render_focus_detail.py.
    /// - Effects on the country itself are plain lines; a script's tooltip text stands where the script shows it.
    /// - Effects on states that follow each other are grouped: the states doing the same things are listed together,
    ///   "(Ermland-Masuren, Brandenburg):", their effects indented under them.
    /// - Effects on another country go under its name.
    /// - Blank lines (generic_skip_one_line_tt) separate parts, never two in a row.
    /// Effects the game doesn't have are not described (they do nothing either).
    /// </summary>
    public static class Hoi4EffectText
    {
        const string Indent = "    ";

        /// <summary>The description as rich text (empty when nothing is listed). focusName names a focus by id
        /// (complete_national_focus).</summary>
        public static string Render(EffectDescription d, System.Func<string, string> focusName = null)
        {
            if (d == null) return "";
            var lines = new List<string>();
            var e = d.Entries;
            for (int i = 0; i < e.Count;)
            {
                var entry = e[i];
                if (entry.Scope == EffectDescription.ScopeKind.State)
                {
                    // a run of state effects: states with the same effects together, in order of first appearance
                    var order = new List<int>();
                    var byState = new Dictionary<int, List<string>>();
                    int j = i;
                    for (; j < e.Count && e[j].Scope == EffectDescription.ScopeKind.State; j++)
                    {
                        if (!byState.TryGetValue(e[j].Id, out var l)) { byState[e[j].Id] = l = new List<string>(); order.Add(e[j].Id); }
                        string text = Line(e[j], d.Root, focusName);
                        if (text != null) l.Add(text);
                    }
                    var groups = new List<(List<int> states, List<string> effects)>();
                    foreach (int s in order)
                    {
                        var mine = byState[s];
                        if (mine.Count == 0) continue;
                        var g = groups.Find(x => Same(x.effects, mine));
                        if (g.states != null) g.states.Add(s);
                        else groups.Add((new List<int> { s }, mine));
                    }
                    foreach (var (states, effects) in groups)
                    {
                        var names = new List<string>();
                        foreach (int s in states) names.Add(Hoi4Text.Yellow(Hoi4StatePresenter.StateName(s)));
                        lines.Add("(" + string.Join(", ", names) + "):");
                        foreach (string fx in effects) AddIndented(lines, fx);
                    }
                    i = j;
                    continue;
                }
                if (entry.Scope == EffectDescription.ScopeKind.Country)
                {
                    int j = i;
                    var mine = new List<string>();
                    for (; j < e.Count && e[j].Scope == EffectDescription.ScopeKind.Country && e[j].Id == entry.Id; j++)
                    {
                        string text = Line(e[j], d.Root, focusName);
                        if (text != null) mine.Add(text);
                    }
                    if (mine.Count > 0)
                    {
                        lines.Add(Hoi4Text.Yellow(CountryName((ushort)entry.Id)) + ":");
                        foreach (string fx in mine) AddIndented(lines, fx);
                    }
                    i = j;
                    continue;
                }
                string own = Line(entry, d.Root, focusName);
                if (own != null) lines.AddRange(own.Replace("\\n", "\n").Split('\n'));
                i++;
            }

            // blank lines: never two in a row, none at the ends
            var sb = new StringBuilder();
            bool blank = true;   // swallows blank lines at the start
            int pendingBlank = 0;
            foreach (string raw in lines)
            {
                string line = raw.TrimEnd();
                if (line.Trim().Length == 0) { if (!blank) pendingBlank = 1; continue; }
                if (pendingBlank > 0) sb.Append('\n');
                pendingBlank = 0;
                if (sb.Length > 0) sb.Append('\n');
                sb.Append(line);
                blank = false;
            }
            return Hoi4Text.Rich(sb.ToString());
        }

        static void AddIndented(List<string> lines, string text)
        {
            foreach (string l in text.Replace("\\n", "\n").Split('\n'))
                if (l.Trim().Length > 0) lines.Add(Indent + l.Trim());
        }

        static bool Same(List<string> a, List<string> b)
        {
            if (a.Count != b.Count) return false;
            for (int i = 0; i < a.Count; i++) if (a[i] != b[i]) return false;
            return true;
        }

        static string CountryName(ushort id)
        {
            string name = Hoi4Politics.CountryName(id);
            if (!string.IsNullOrEmpty(name)) return name;
            return Engine.ArchonEngine.Instance?.GameState?.Countries.GetCountryTag(id) ?? "?";
        }

        static double Num(object o) => o is double d ? d : o is int i ? i : 0;

        /// <summary>One effect as HOI4's template words it (markup kept); null for one not listed.</summary>
        static string Line(EffectDescription.Entry x, ushort root, System.Func<string, string> focusName)
        {
            var a = x.Args;
            ushort country = x.Scope == EffectDescription.ScopeKind.State ? root : (ushort)x.Id;
            switch (x.Effect)
            {
                case "tooltip":
                    return Hoi4Text.Tooltip((string)a[0], root) ?? "";
                case "add_political_power":
                    return Hoi4Text.Format(Hoi4Text.Get("POLITICS_ADD_POLITICAL_POWER"), ("VAL", Num(a[0])));
                case "add_stability":
                    return Hoi4Text.Format(Hoi4Text.Get("EFFECT_ADD_STABILITY"), ("VAL", Num(a[0])));
                case "add_war_support":
                    return Hoi4Text.Format(Hoi4Text.Get("EFFECT_ADD_WAR_SUPPORT"), ("VAL", Num(a[0])));
                case "add_popularity":
                    return Hoi4Text.Yellow(Hoi4Politics.IdeologyName((string)a[0])) + " popularity: "
                           + Hoi4Text.Format("$VAL|+=%0$", ("VAL", Num(a[1])));
                case "set_politics":
                    return Hoi4Text.Get("EFFECT_SET_POLITICS") + "\n" + Indent
                           + Hoi4Text.Format(Hoi4Text.Get("EFFECT_SET_POLITICS_RULING_PARTY"), ("PARTY", Hoi4Politics.PartyName(country, (string)a[0])));
                case "add_threat":
                    return Hoi4Text.Format(Hoi4Text.Get("EFFECT_ADD_THREAT"), ("THREAT", Num(a[0])));
                case "add_research_slot":
                    return Hoi4Text.Format(Hoi4Text.Get("EFFECT_ADD_RESEARCH_SLOT"), ("COUNT", Num(a[0])));
                case "add_idea":
                    return Hoi4Text.Format(Hoi4Text.Get("EFFECT_ADD_IDEA"), ("NAME", Hoi4Text.Yellow(Hoi4Modifiers.IdeaName((string)a[0]))));
                case "show_idea":
                    return Hoi4Text.Yellow(Hoi4Modifiers.IdeaName((string)a[0]));
                case "remove_idea":
                    return Hoi4Text.Format(Hoi4Text.Get("EFFECT_REMOVE_IDEA"), ("NAME", Hoi4Text.Yellow(Hoi4Modifiers.IdeaName((string)a[0]))));
                case "swap_idea":
                {
                    // the template's "Effective change:" line lists modifiers, which we don't
                    string t = Hoi4Text.Format(Hoi4Text.Get("EFFECT_SWAP_IDEAS_REPLACE"),
                        ("REMOVE", Hoi4Modifiers.IdeaName((string)a[0])), ("ADD", Hoi4Modifiers.IdeaName((string)a[1])));
                    int cut = t.IndexOf("\\n", System.StringComparison.Ordinal);
                    return (cut >= 0 ? t.Substring(0, cut) : t) + ".";
                }
                case "add_tech_bonus":
                {
                    double bonus = Num(a[0]), ahead = Num(a[1]);
                    int uses = (int)Num(a[2]);
                    var names = new List<string>();
                    foreach (string c in (List<string>)a[3]) names.Add(Hoi4Text.Get(c));
                    var research = Hoi4.Research.Hoi4Research.Instance;
                    foreach (string t in (List<string>)a[4]) names.Add(research?.Tech(t)?.Name ?? t);
                    string list = string.Join(", ", names);
                    string usesText = Hoi4Text.Format(Hoi4Text.Get("EFFECT_TECH_BONUS_USES"), ("USES", uses));
                    if (bonus > 0 && ahead > 0)
                        return Hoi4Text.Format(Hoi4Text.Get("EFFECT_ADD_TECH_BONUS"), ("AHEAD", ahead), ("BONUS", bonus), ("USES", uses), ("LIST", list));
                    if (ahead > 0)
                        return Hoi4Text.Format(Hoi4Text.Get("EFFECT_ADD_TECH_BONUS_AHEAD_ONLY"), ("USES", usesText), ("AHEAD", ahead), ("LIST", list));
                    return Hoi4Text.Format(Hoi4Text.Get("EFFECT_ADD_TECH_BONUS_BONUS_ONLY"), ("USES", usesText), ("BONUS", bonus), ("LIST", list));
                }
                case "add_building":
                {
                    string b = (string)a[0];
                    string name = Hoi4Text.Has(b) ? Hoi4Text.Get(b) : Hoi4.Map.Hoi4StateData.Def(b)?.Name ?? b;
                    return Hoi4Text.Format(Hoi4Text.Get("EFFECT_ADD_BUILDING_CONSTRUCTION_INSTANT"), ("NUMBER", Num(a[1])), ("BUILDING", name));
                }
                case "add_building_slots":
                {
                    double n = Num(a[0]);
                    return n >= 0
                        ? Hoi4Text.Format(Hoi4Text.Get("EFFECT_ADD_EXTRA_STATE_SHARED_BUILDING_SLOTS"), ("COUNT", n))
                        : Hoi4Text.Format(Hoi4Text.Get("EFFECT_REMOVE_EXTRA_STATE_SHARED_BUILDING_SLOTS"), ("COUNT", -n));
                }
                case "country_event":
                {
                    // the title the event shows its country, sent by the one the description is for
                    var ev = Hoi4.Events.Hoi4Events.Instance?.Event((int)a[0]);
                    if (ev == null) return null;
                    string title = Hoi4EventText.Get(Hoi4.Events.Hoi4Events.Choose(ev.Titles, country, root), country, root);
                    string t = Hoi4Text.Format(Hoi4Text.Get("EFFECT_COUNTRY_EVENT"), ("EVENT", title));
                    return t.Replace("\\n", "").TrimEnd();     // the template ends in a line break (\n written out)
                }
                case "complete_national_focus":
                    return "Complete national focus " + Hoi4Text.Yellow(focusName != null ? focusName((string)a[0]) : (string)a[0]) + ".";
            }
            return null;
        }
    }
}
