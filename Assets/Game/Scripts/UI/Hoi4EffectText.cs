using System.Collections.Generic;
using System.Text;
using Hoi4.Characters;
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
        public static string Render(EffectDescription d, System.Func<string, string> focusName = null) =>
            d == null ? "" : Hoi4Text.Rich(Markup(d, focusName));

        /// <summary>The description as HOI4 markup, for a tooltip built as markup (the tooltip layer formats it).</summary>
        public static string RenderMarkup(EffectDescription d) => d == null ? "" : Markup(d, null);

        /// <summary>Render's text with HOI4's markup kept (a random effect's branches nest their own).</summary>
        static string Markup(EffectDescription d, System.Func<string, string> focusName)
        {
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
            return sb.ToString();
        }

        /// <summary>"60% chance of" and the branch's effects indented under it (nothing: no effects listed).</summary>
        static string RandomBranchText(Hoi4Script.RandomBranch b, System.Func<string, string> focusName)
        {
            string head = Hoi4Text.Format(Hoi4Text.Get("RANDOM_EFFECT"), ("CHANCE", b.Chance)).Trim();
            var sb = new StringBuilder(head);
            foreach (string l in Markup(b.Effects, focusName).Split('\n'))
                if (l.Trim().Length > 0) sb.Append("\\n").Append(Indent).Append(l);
            return sb.ToString();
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

        /// <summary>A doctrine, track or folder by its name ("" or null: every track).</summary>
        static string DoctrineName(string id)
        {
            if (string.IsNullOrEmpty(id)) return "every doctrine track";
            return Hoi4.Doctrines.Hoi4Doctrines.Sub(id)?.Name ?? Hoi4.Doctrines.Hoi4Doctrines.Grand(id)?.Name
                ?? Hoi4.Doctrines.Hoi4Doctrines.TrackOf(id)?.Name ?? Hoi4.Doctrines.Hoi4Doctrines.FolderName(id);
        }

        // a trait's modifiers (common/country_leader) for modifier lines
        static List<(string key, double value)> TraitModifierList(string trait)
        {
            var list = new List<(string, double)>();
            foreach (var kv in Hoi4Characters.TraitModifiers(trait)) list.Add((kv.Key, kv.Value));
            list.Sort((p, q) => string.CompareOrdinal(p.Item1, q.Item1));
            return list;
        }

        // a trait's modifiers under the line that names it, one a line
        static string TraitLines(string trait)
        {
            string lines = Hoi4ModifierText.Lines(TraitModifierList(trait), "\\n");
            return lines.Length == 0 ? "" : "\\n" + lines;
        }

        // what swapping one trait for another changes: the difference of their modifiers
        static string SwapLines(string remove, string add)
        {
            var sum = new SortedDictionary<string, double>(System.StringComparer.Ordinal);
            foreach (var kv in Hoi4Characters.TraitModifiers(add)) sum[kv.Key] = kv.Value;
            foreach (var kv in Hoi4Characters.TraitModifiers(remove)) sum[kv.Key] = (sum.TryGetValue(kv.Key, out double v) ? v : 0) - kv.Value;
            var list = new List<(string, double)>();
            foreach (var kv in sum) if (System.Math.Abs(kv.Value) > 1e-9) list.Add((kv.Key, kv.Value));
            string lines = Hoi4ModifierText.Lines(list, "\\n");
            return lines.Length == 0 ? "" : "\\n" + lines;
        }

        // what an advisor grants: their idea's modifiers, else (a role a script made, its idea unknown) their traits'
        static string AdvisorLines(string idea, string[] traits)
        {
            var mods = Hoi4Modifiers.IdeaModifiers(idea);
            if (mods.Count > 0) return Hoi4ModifierText.Lines(mods, "\\n");
            var sum = new SortedDictionary<string, double>(System.StringComparer.Ordinal);
            foreach (string t in traits ?? System.Array.Empty<string>())
                foreach (var kv in Hoi4Characters.TraitModifiers(t)) sum[kv.Key] = (sum.TryGetValue(kv.Key, out double v) ? v : 0) + kv.Value;
            var list = new List<(string, double)>();
            foreach (var kv in sum) list.Add((kv.Key, kv.Value));
            return Hoi4ModifierText.Lines(list, "\\n");
        }

        // a template's closing line break (HOI4's character texts end in one)
        static string TrimBreak(string t)
        {
            while (t.EndsWith("\\n")) t = t.Substring(0, t.Length - 2);
            return t;
        }

        /// <summary>One effect as HOI4's template words it (markup kept); null for one not listed.</summary>
        static string Line(EffectDescription.Entry x, ushort root, System.Func<string, string> focusName)
        {
            var a = x.Args;
            ushort country = x.Scope == EffectDescription.ScopeKind.State ? root : (ushort)x.Id;
            switch (x.Effect)
            {
                case "tooltip":
                    return Hoi4Text.Tooltip((string)a[0], root) ?? "";
                // random effects: RANDOM_LIST_EFFECT ("One of 2 options will happen."), then each branch under
                // RANDOM_EFFECT ("60% chance of"), its effects indented
                case "random_effect":
                    return RandomBranchText((Hoi4Script.RandomBranch)a[0], focusName);
                case "random_list":
                {
                    var branches = (List<Hoi4Script.RandomBranch>)a[0];
                    var sb = new StringBuilder(Hoi4Text.Format(Hoi4Text.Get("RANDOM_LIST_EFFECT"), ("SIZE", branches.Count)).TrimEnd('n', '\\'));
                    foreach (var b in branches) sb.Append("\\n").Append(RandomBranchText(b, focusName));
                    return sb.ToString();
                }
                case "unlock_decision":
                    return Hoi4Text.Format(Hoi4Text.Get("EFFECT_UNLOCK_DECISION"),
                        ("NAME", Hoi4EventText.Decision((string)a[0], root, 0) ?? (string)a[0]), ("EFFECT", ""));
                case "unlock_decision_category":
                    return Hoi4Text.Format(Hoi4Text.Get("EFFECT_UNLOCK_DECISION_CATEGORY"),
                        ("NAME", Hoi4EventText.Decision((string)a[0], root, 0) ?? (string)a[0]));
                case "variable_tooltip":
                    // a variable change with its tooltip: HOI4's text, the amount as RIGHT ($RIGHT|+=%1$)
                    return Hoi4Text.Format(Hoi4Text.Tooltip((string)a[0], root) ?? "", ("RIGHT", (double)a[1]));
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
                {
                    string idea = (string)a[0];
                    string grants = Hoi4ModifierText.Lines(Hoi4Modifiers.IdeaModifiers(idea), ", ");
                    if (grants.Length == 0)
                        return Hoi4Text.Format(Hoi4Text.Get("EFFECT_ADD_IDEA"), ("NAME", Hoi4Text.Yellow(Hoi4Modifiers.IdeaName(idea))));
                    string key = Hoi4IdeaCategories.IsSpirit(Hoi4Modifiers.IdeaCategory(idea))
                        ? "EFFECT_ADD_IDEA_NATIONAL_SPIRIT_TOOLTIP_DETAILED" : "EFFECT_ADD_IDEA_DETAILED";
                    return Hoi4Text.Format(Hoi4Text.Get(key), ("NAME", Hoi4Modifiers.IdeaName(idea)), ("DESC", grants));
                }
                case "add_timed_idea":
                {
                    string idea = (string)a[0];
                    string days = Hoi4Text.Yellow(((int)Num(a[1])).ToString()) + " " + Hoi4Text.Get("FREQUENCY_DAY");
                    string t = Hoi4Text.Format(Hoi4Text.Get("EFFECT_ADD_TIMED_IDEA"), ("IDEA", Hoi4Modifiers.IdeaName(idea)),
                        ("DESC", Hoi4ModifierText.Lines(Hoi4Modifiers.IdeaModifiers(idea), ", ")), ("TIME_DESC", days));
                    return t.EndsWith("\\n") ? t.Substring(0, t.Length - 2) : t;   // the template ends in a line break
                }
                case "show_idea":
                {
                    string idea = (string)a[0];
                    string grants = Hoi4ModifierText.Lines(Hoi4Modifiers.IdeaModifiers(idea), ", ");
                    if (grants.Length == 0) return Hoi4Text.Yellow(Hoi4Modifiers.IdeaName(idea));
                    return Hoi4Text.Format(Hoi4Text.Get("EFFECT_SHOW_IDEA_TOOLTIP_DETAILED"), ("NAME", Hoi4Modifiers.IdeaName(idea)), ("DESC", grants));
                }
                case "add_state_claim":
                case "remove_state_claim":
                case "add_state_core":
                case "remove_state_core":
                case "transfer_state":
                    return Hoi4Text.Format(Hoi4Text.Get("EFFECT_" + x.Effect.ToUpperInvariant()),
                        ("STATE", Hoi4StatePresenter.StateName((int)Num(a[0]))));
                case "add_claim_by":
                case "remove_claim_by":
                case "add_core_of":
                case "remove_core_of":
                case "transfer_state_to":
                    return Hoi4Text.Format(Hoi4Text.Get("EFFECT_" + x.Effect.ToUpperInvariant()).Replace("@$TAG$", ""),
                        ("COUNTRY", CountryName((ushort)Num(a[0]))));
                case "start_civil_war":
                    return Hoi4Text.Format(Hoi4Text.Get("EFFECT_START_CIVIL_WAR"), ("IDEOLOGY", Hoi4Characters.IdeologyName((string)a[0])));
                case "transfer_navy":
                    return Hoi4Text.Format(Hoi4Text.Get("EFFECT_TRANSFER_NAVY"), ("COUNTRY", CountryName(Hoi4Script.Country((string)a[0]).Id)));
                case "transfer_units_fraction":
                    return Hoi4Text.Format(Hoi4Text.Get("EFFECT_TRANSFER_UNITS"), ("RECIPIENT", CountryName(Hoi4Script.Country((string)a[0]).Id)));
                case "retire_character":
                    return Hoi4Text.Format(Hoi4Text.Get("EFFECT_RETIRE_CHARACTER"),
                        ("NAME", Hoi4Script.CharacterName((string)a[0])), ("COUNTRY", CountryName(country)));
                case "recruit_character":
                    return Hoi4Text.Format(Hoi4Text.Get("EFFECT_RECRUIT_CHARACTER"), ("NAME", Hoi4Script.CharacterName((string)a[0])));
                case "promote_character":
                    return Hoi4Text.Format(Hoi4Text.Get("EFFECT_PROMOTE_CHARACTER"), ("NAME", Hoi4Text.Yellow(Hoi4Script.CharacterName((string)a[0]))));
                case "kill_country_leader":
                    return Hoi4Text.Format(Hoi4Text.Get("EFFECT_KILL_COUNTRY_LEADER"), ("NAME", Hoi4Script.CharacterName((string)a[0])));
                case "retire_country_leader":
                    return Hoi4Text.Format(Hoi4Text.Get("EFFECT_RETIRE_COUNTRY_LEADER"), ("NAME", Hoi4Script.CharacterName((string)a[0])));
                case "create_country_leader":
                    return Hoi4Text.Format(Hoi4Text.Get("EFFECT_ADD_COUNTRY_LEADER_ROLE_PROMOTE"),
                        ("NAME", (string)a[0]), ("IDEOLOGY", Hoi4Characters.IdeologyName((string)a[1])));
                case "add_country_leader_role":
                    return Hoi4Text.Format(Hoi4Text.Get((bool)a[2] ? "EFFECT_ADD_COUNTRY_LEADER_ROLE_PROMOTE" : "EFFECT_ADD_COUNTRY_LEADER_ROLE"),
                        ("NAME", Hoi4Script.CharacterName((string)a[0])), ("IDEOLOGY", Hoi4Characters.IdeologyName((string)a[1])));
                case "remove_country_leader_role":
                    return Hoi4Text.Format(Hoi4Text.Get("EFFECT_REMOVE_COUNTRY_LEADER_ROLE"),
                        ("NAME", Hoi4Script.CharacterName((string)a[0])), ("IDEOLOGY", Hoi4Characters.IdeologyName((string)a[1])));
                case "add_country_leader_trait":
                case "remove_country_leader_trait":
                {
                    string key = x.Effect == "add_country_leader_trait" ? "EFFECT_ADD_COUNTRY_LEADER_TRAIT" : "EFFECT_REMOVE_COUNTRY_LEADER_TRAIT";
                    return Hoi4Text.Format(Hoi4Text.Get(key), ("LEADER", Hoi4Script.CharacterName((string)a[0])),
                        ("TRAIT", Hoi4Text.Yellow(Hoi4Characters.TraitName((string)a[1])))) + TraitLines((string)a[1]);
                }
                case "add_trait":
                case "remove_trait":
                {
                    string key = x.Effect == "add_trait" ? "EFFECT_ADD_TRAIT" : "EFFECT_REMOVE_TRAIT";
                    string mods = Hoi4ModifierText.Lines(TraitModifierList((string)a[1]), "\\n");
                    return TrimBreak(Hoi4Text.Format(Hoi4Text.Get(key), ("NAME", Hoi4Script.CharacterName((string)a[0])),
                        ("TRAITNAME", Hoi4Characters.TraitName((string)a[1])), ("TRAITMODIFIER", mods)));
                }
                case "swap_country_leader_traits":
                    return TrimBreak(Hoi4Text.Format(Hoi4Text.Get("EFFECT_SWAP_RULER_TRAITS_REPLACE"),
                        ("LEADER", Hoi4Script.CharacterName((string)a[0])), ("REMOVE", Hoi4Characters.TraitName((string)a[1])),
                        ("ADD", Hoi4Characters.TraitName((string)a[2])))) + SwapLines((string)a[1], (string)a[2]);
                case "activate_advisor":
                case "deactivate_advisor":
                {
                    int id = Hoi4Characters.Find((string)a[0]);
                    string idea = null;
                    foreach (var role in Hoi4Characters.Advisors(id)) { idea = role.Token; break; }
                    string key = x.Effect == "activate_advisor" ? "EFFECT_ASSIGN_ADVISOR" : "EFFECT_DEACTIVATE_ADVISOR";
                    return TrimBreak(Hoi4Text.Format(Hoi4Text.Get(key), ("NAME", Hoi4Script.CharacterName((string)a[0])),
                        ("DESC", Hoi4ModifierText.Lines(Hoi4Modifiers.IdeaModifiers(idea), "\\n"))));
                }
                case "add_advisor_role":
                {
                    string key = (bool)a[2] ? "EFFECT_ADD_ADVISOR_ROLE_APPOINT" : "EFFECT_ADD_ADVISOR_ROLE";
                    return TrimBreak(Hoi4Text.Format(Hoi4Text.Get(key), ("NAME", Hoi4Script.CharacterName((string)a[0])),
                        ("TYPE", Hoi4Characters.SlotName((string)a[1])), ("DESC", AdvisorLines((string)a[3], (string[])a[4]))));
                }
                case "remove_advisor_role":
                    return TrimBreak(Hoi4Text.Format(Hoi4Text.Get("EFFECT_REMOVE_ADVISOR_ROLE"),
                        ("NAME", Hoi4Script.CharacterName((string)a[0])), ("TYPE", Hoi4Characters.SlotName((string)a[1]))));
                case "add_manpower":
                    return Hoi4Text.Format(Hoi4Text.Get("EFFECT_MANPOWER_ADD_COUNTRY"), ("VAL", Num(a[0])));
                case "add_manpower_state":
                    return Hoi4Text.Format(Hoi4Text.Get("EFFECT_MANPOWER_ADD_STATE"), ("VAL", Num(a[0])));
                case "add_equipment_to_stockpile":
                {
                    string eq = (string)a[0];
                    string name = Hoi4.Production.Hoi4EquipmentCatalog.Get(eq) != null
                        ? Hoi4.Production.Hoi4EquipmentCatalog.Name(Hoi4.Scripts.Hoi4Script.Country(country).Tag, eq) : (Hoi4Text.Has(eq) ? Hoi4Text.Get(eq) : eq);
                    return Hoi4Text.Format(Hoi4Text.Get("EFFECT_ADD_EQUIPMENT_TO_STOCKPILE"), ("AMOUNT", Num(a[1])), ("EQUIPMENT", name));
                }
                case "set_party_name":
                    return Hoi4Text.Format(Hoi4Text.Get("POLITICS_PARTY_NAME_CHANGE"),
                        ("IDEOLOGY", Hoi4Politics.IdeologyName((string)a[0])), ("NAME", (string)a[1]));
                case "build_railway":
                {
                    int from = Hoi4.Map.Hoi4Regions.State((ushort)(int)a[1]), to = Hoi4.Map.Hoi4Regions.State((ushort)(int)a[2]);
                    return Hoi4Text.Format(Hoi4Text.Get("EFFECT_BUILD_RAILWAY"), ("LEVEL", Num(a[0])),
                        ("FROM", Hoi4StatePresenter.StateName(from)), ("TO", Hoi4StatePresenter.StateName(to)));
                }
                // renames: the new name is a localisation key or the name itself (Hoi4Names); the old one as it is now
                case "add_to_tech_sharing_group":
                case "remove_from_tech_sharing_group":
                {
                    string key = x.Effect == "add_to_tech_sharing_group" ? "EFFECT_ADD_COUNTRY_TO_TECH_SHARING_GROUP" : "EFFECT_REMOVE_COUNTRY_FROM_TECH_SHARING_GROUP";
                    return Hoi4Text.Format(Hoi4Text.Get(key).Replace("@$TAG$", ""), ("COUNTRY", Hoi4Politics.CountryName(country)),
                        ("GROUPNAME", Hoi4.Research.Hoi4TechSharing.Name((string)a[0])));
                }
                case "set_state_name":
                    return Hoi4Text.Format(Hoi4Text.Get("EFFECT_SET_STATE_NAME"), ("NAME", Hoi4.Map.Hoi4Names.Text((string)a[0])));
                case "reset_state_name":
                    return Hoi4Text.Get("EFFECT_RESET_STATE_NAME");
                case "set_province_name":
                {
                    ushort p = (ushort)(int)a[0];
                    return Hoi4Text.Format(Hoi4Text.Get("EFFECT_SET_PROVINCE_NAME"),
                        ("OLDNAME", Hoi4.Map.Hoi4Names.Province(p) ?? $"Province {p}"), ("NAME", Hoi4.Map.Hoi4Names.Text((string)a[1])));
                }
                case "reset_province_name":
                {
                    ushort p = (ushort)(int)a[0];
                    return Hoi4Text.Format(Hoi4Text.Get("EFFECT_RESET_PROVINCE_NAME"), ("NAME", Hoi4.Map.Hoi4Names.Province(p) ?? $"Province {p}"));
                }
                case "add_resource":
                {
                    string r = (string)a[0];
                    string name = Hoi4Text.Has("state_resource_" + r) ? Hoi4Text.Get("state_resource_" + r) : r;
                    return Hoi4Text.Format(Hoi4Text.Get("EFFECT_ADD_RESOURCE"), ("RESOURCE", $"{Num(a[1]):0} {name}"),
                        ("STATE", Hoi4StatePresenter.StateName(x.Id)));
                }
                case "remove_building":
                {
                    string b = (string)a[0];
                    string name = Hoi4Text.Has(b) ? Hoi4Text.Get(b) : Hoi4.Map.Hoi4StateData.Def(b)?.Name ?? b;
                    return Hoi4Text.Format(Hoi4Text.Get("EFFECT_REMOVE_BUILDING"), ("NUMBER", Num(a[1])), ("BUILDING", name),
                        ("LOCATION", Hoi4StatePresenter.StateName(x.Id)));
                }
                case "add_equipment_production":
                    return TrimBreak(Hoi4Text.Format(Hoi4Text.Get("EFFECT_ADD_EQUIPMENT_PRODUCTION"), ("EQUIPMENT", (string)a[0])));
                case "create_ship":
                    return Hoi4Text.Format(Hoi4Text.Get("EFFECT_CREATE_SHIP"), ("VARIANT", (string)a[0]),
                        ("COUNTRY", CountryName(Engine.ArchonEngine.Instance.GameState.Countries.GetCountryIdFromTag((string)a[1]))));
                case "add_command_power":
                    return Hoi4Text.Format(Hoi4Text.Get("EFFECT_ADD_COMMAND_POWER"), ("VAL", Num(a[0])));
                case "create_unit":
                {
                    int count = (int)a[1], state = (int)a[2];
                    string key = "EFFECT_CREATE_UNIT" + (state > 0 ? "_LOCATION" : "") + (count > 1 ? "_WITH_COUNT" : "");
                    return TrimBreak(Hoi4Text.Format(Hoi4Text.Get(key), ("OWNER", CountryName((ushort)(int)a[0])), ("COUNT", count),
                        ("STATE", state > 0 ? Hoi4StatePresenter.StateName(state) : "")));
                }
                case "delete_unit_template_and_units":
                    return Hoi4Text.Format(Hoi4Text.Get((bool)a[1] ? "EFFECT_DISBAND_UNIT_TEMPLATE_AND_UNITS" : "EFFECT_DELETE_UNIT_TEMPLATE_AND_UNITS"),
                        ("NAME", (string)a[0]));
                case "promote_leader":
                    return Hoi4Text.Yellow(Hoi4Script.CharacterName((string)a[0])) + ": " + Hoi4Text.Get("EFFECT_PROMOTE_LEADER");
                case "set_nationality":
                    return Hoi4Text.Yellow(Hoi4Script.CharacterName((string)a[0])) + ": "
                           + Hoi4Text.Format(Hoi4Text.Get("EFFECT_SET_LEADER_NATIONALITY"), ("COUNTRYDEF", CountryName((ushort)(int)a[1])));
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
                // doctrines: HOI4's text for the cost reduction; the others HOI4 words in code, so plainly here
                case "add_doctrine_cost_reduction":
                {
                    string cat = (string)a[2];
                    string usesText = Hoi4Text.Format(Hoi4Text.Get("EFFECT_TECH_BONUS_USES"), ("USES", (int)Num(a[1])));
                    return Hoi4Text.Format(Hoi4Text.Get("EFFECT_ADD_DOCTRINE_COST_REDUCTION"), ("USES", usesText), ("REDUCTION", Num(a[0])),
                        ("LIST", Hoi4Text.Has(cat) ? Hoi4Text.Get(cat) : DoctrineName(cat)));
                }
                case "set_grand_doctrine":
                case "set_sub_doctrine":
                    return $"Doctrine: §Y{DoctrineName((string)a[0])}§!.";
                case "add_mastery":
                    return $"Mastery: §G{Num(a[0]):+0.#;-0.#}§! for §Y{DoctrineName((string)a[1])}§!.";
                case "add_daily_mastery":
                    return $"Mastery: §G{Num(a[0]):+0.##;-0.##}§! a day for §Y{DoctrineName((string)a[2])}§! for §Y{Num(a[1]):0}§! days.";
                case "add_mastery_bonus":
                    return $"Mastery gain: §G{Num(a[0]) * 100:+0;-0}%§! for §Y{DoctrineName((string)a[2])}§! for §Y{Num(a[1]):0}§! days.";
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
                case "set_capital":
                    return Hoi4Text.Format(Hoi4Text.Get("EFFECT_SET_CAPITAL"), ("STATE", Hoi4StatePresenter.StateName((int)Num(a[0]))));
                case "set_cosmetic_tag":
                {
                    string ruling = Hoi4.Modifiers.Hoi4Politics.IsReady ? Hoi4.Modifiers.Hoi4Politics.Ruling(country) : null;
                    return Hoi4Text.Format(Hoi4Text.Get("EFFECT_SET_COSMETIC_TAG"), ("COUNTRY", CountryName(country)),
                        ("COSMETIC_NAME", Hoi4.Modifiers.Hoi4Cosmetic.DisplayName((string)a[0], ruling)));
                }
                case "complete_national_focus":
                    return "Complete national focus " + Hoi4Text.Yellow(focusName != null ? focusName((string)a[0]) : (string)a[0]) + ".";

                // diplomacy (Hoi4Script.Diplomacy.cs); a = the other country first where there is one
                case "declare_war_on":
                    return Hoi4Text.Format(Hoi4Text.Get("EFFECT_DECLARE_WAR"), ("NAME", CountryName(country)), ("COUNTRY", CountryName(Id(a[0]))));
                case "create_wargoal":
                    return Hoi4Text.Format(Hoi4Text.Get("EFFECT_CREATE_WARGOAL"), ("WARGOAL", WarGoalName((string)a[1])), ("TARGET", CountryName(Id(a[0]))));
                case "remove_wargoal":
                    return Hoi4Text.Format(Hoi4Text.Get("EFFECT_REMOVE_WARGOAL"), ("NAME", WarGoalName((string)a[1])), ("COUNTRY", CountryName(Id(a[0]))));
                case "add_to_war":
                    return Hoi4Text.Format(Hoi4Text.Get("EFFECT_ADD_TO_WAR"), ("COUNTRY1", CountryName(Id(a[0]))), ("COUNTRY2", CountryName(Id(a[1]))))
                        .Replace("\\n", "").TrimEnd();
                case "white_peace":
                    return Hoi4Text.Format(Hoi4Text.Get("EFFECT_WHITE_PEACE_WITH"), ("COUNTRY", CountryName(Id(a[0]))));
                case "create_faction":
                    return Hoi4Text.Format(Hoi4Text.Get("EFFECT_CREATE_FACTION"), ("NAME", (string)a[0] ?? ""));
                case "add_to_faction":
                {
                    string faction = Hoi4.Diplomacy.Hoi4Diplomacy.FactionName(country);
                    return faction != null
                        ? Hoi4Text.Format(Hoi4Text.Get("EFFECT_ADD_TO_FACTION_NAME"), ("COUNTRY", CountryName(Id(a[0]))), ("FACTION", faction))
                        : Hoi4Text.Format(Hoi4Text.Get("EFFECT_ADD_TO_FACTION"), ("COUNTRY", CountryName(Id(a[0]))));
                }
                case "remove_from_faction":
                {
                    string faction = Hoi4.Diplomacy.Hoi4Diplomacy.FactionName(Id(a[0]));
                    return faction != null
                        ? Hoi4Text.Format(Hoi4Text.Get("EFFECT_REMOVE_FROM_FACTION_NAME"), ("COUNTRY", CountryName(Id(a[0]))), ("FACTION", faction))
                        : Hoi4Text.Format(Hoi4Text.Get("EFFECT_REMOVE_FROM_FACTION"), ("COUNTRY", CountryName(Id(a[0]))));
                }
                case "dismantle_faction":
                    return Hoi4Text.Format(Hoi4Text.Get("EFFECT_DISMANTLE_FACTION"), ("NAME", (string)a[0]));
                case "set_faction_name":
                    return Hoi4Text.Format(Hoi4Text.Get("EFFECT_SET_FACTION_NAME"), ("OLDNAME", (string)a[0]), ("NEWNAME", (string)a[1]));
                case "set_faction_leader":
                    return Hoi4Text.Format(Hoi4Text.Get("EFFECT_SET_FACTION_LEADER"), ("NAME", (string)a[0]));
                case "puppet":
                    return Hoi4Text.Format(Hoi4Text.Get("EFFECT_MAKE_PUPPET"), ("TARGET", CountryName(Id(a[0]))), ("COUNTRY", CountryName(country)));
                case "set_autonomy":
                    return Hoi4Text.Format(Hoi4Text.Get("EFFECT_SET_AUTONOMY"), ("TARGET", CountryName(Id(a[0]))),
                        ("AUTONOMY", AutonomyName((string)a[1])), ("COUNTRY", CountryName(country)));
                case "end_puppet":
                    return Hoi4Text.Format(Hoi4Text.Get("EFFECT_END_PUPPET"), ("NAME", CountryName(country)), ("COUNTRY", CountryName(Id(a[0]))));
                case "annex_country":
                    return Hoi4Text.Format(Hoi4Text.Get("EFFECT_ANNEX_COUNTRY"), ("NAME", CountryName(country)), ("TARGET", CountryName(Id(a[0]))));
                case "give_guarantee":
                    return Hoi4Text.Format(Hoi4Text.Get("EFFECT_GIVE_GUARANTEE"), ("COUNTRY", CountryName(Id(a[0]))));
                case "give_military_access":
                    return Hoi4Text.Format(Hoi4Text.Get("EFFECT_GIVE_MILITARY_ACCESS"), ("COUNTRY", CountryName(Id(a[0]))));
                case "add_opinion_modifier":
                case "reverse_add_opinion_modifier":
                case "remove_opinion_modifier":
                {
                    var t = Hoi4.Diplomacy.Hoi4DiplomacyRules.Opinion((string)a[1]);
                    if (t == null) return null;
                    string key = x.Effect == "add_opinion_modifier" ? "EFFECT_ADD_OPINION"
                        : x.Effect == "reverse_add_opinion_modifier" ? "EFFECT_REVERSE_ADD_OPINION" : "EFFECT_REMOVE_OPINION";
                    double v = t.Value.ToDouble() * (x.Effect == "remove_opinion_modifier" ? -1 : 1);
                    // @$TAG$ is the target's flag in HOI4: left out
                    return Hoi4Text.Format(Hoi4Text.Get(key).Replace("@$TAG$", ""), ("NAME", t.Shown ?? t.Name),
                        ("TARGET", CountryName(Id(a[0]))), ("TRUST", Hoi4Text.Format("$VAL|+=0$", ("VAL", v))));
                }
            }
            return null;
        }

        static ushort Id(object o) => o is int i ? (ushort)i : (ushort)0;

        static string WarGoalName(string type) => Hoi4.Diplomacy.Hoi4DiplomacyRules.WarGoal(type)?.Shown ?? type ?? "";

        /// <summary>An autonomy level's name: autonomy_colony as "Colony" (HOI4's names aren't converted).</summary>
        static string AutonomyName(string id)
        {
            if (string.IsNullOrEmpty(id)) return "";
            string s = id.StartsWith("autonomy_") ? id.Substring("autonomy_".Length) : id;
            s = s.Replace('_', ' ');
            return s.Length > 0 ? char.ToUpperInvariant(s[0]) + s.Substring(1) : s;
        }
    }
}
