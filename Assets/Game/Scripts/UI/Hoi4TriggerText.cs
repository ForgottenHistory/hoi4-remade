using System.Collections.Generic;
using System.Globalization;
using Hoi4.Modifiers;
using Hoi4.Scripts;
using Scripting;

namespace Hoi4.UI
{
    /// <summary>
    /// GAME: a shown trigger (a decision's requirements, when it is cancelled, a focus's requirements) as HOI4 lists it:
    /// one line per trigger in HOI4's words (TRIGGER_* texts), ticked when it holds, groups indented under their
    /// header ("One of the following must be true"). Reads the converter's trees (`available_tt`: see tree_field in
    /// Tools/hoi4_focus.py), whose leaves carry their own check.
    /// - Words: the triggers HOI4 has a text for by name (TRIGGER_{NAME}, its HAS_NOT / IS_NOT / NOT form,
    ///   _MORE_THAN / _LESS_THAN for a comparison), with cases where the name differs (has_dynamic_modifier, has_idea
    ///   by its slot, flags by their text). Others fall back to the trigger's name and value.
    /// - NOT is pushed down to the triggers (HOI4's NOT is "none of"): one trigger under it is its negative line;
    ///   NOT of a group turns AND into OR.
    /// - Ticks are √ and × (the game's font has no check mark glyphs; HOI4 draws pictures). Lines inside an
    ///   iterator are listed unticked: only the iterator has their scope.
    /// </summary>
    public static class Hoi4TriggerText
    {
        const int IndentWidth = 3;

        // triggers whose HOI4 text has another name: (text, its negative form)
        static readonly Dictionary<string, (string yes, string no)> Aliases = new Dictionary<string, (string, string)>
        {
            ["has_full_control_of_state"] = ("TRIGGER_FULL_CONTROLS_STATE", "TRIGGER_NOT_FULL_CONTROLS_STATE"),
            ["is_fully_controlled_by"] = ("TRIGGER_IS_CONTROLLED_BY", "TRIGGER_IS_NOT_CONTROLLED_BY"),
            ["has_civil_war"] = ("TRIGGER_IS_IN_CIVIL_WAR", "TRIGGER_IS_NOT_IN_CIVIL_WAR"),
            ["is_ally_with"] = ("TRIGGER_IS_FRIEND", "TRIGGER_IS_NOT_FRIEND"),
        };
        // HOI4's ticks are text icons: a tooltip draws them, a label shows √ and × (Hoi4Text.Rich)
        const string Yes = "£trigger_yes£", No = "£trigger_no£", Blank = "    ";

        // Render's topTicksOnly: lines inside a group are not ticked (HOI4's idea tooltips: a law's)
        static bool topTicksOnly;

        /// <summary>The tree's lines as markup (empty when it lists nothing), ticked for the country and its FROM.
        /// TOPTICKSONLY: only the top lines are ticked, the ones in a group just indented, as HOI4's idea tooltips
        /// (laws) show them; its decision and focus tooltips tick every line.</summary>
        public static string Render(ScriptTable tree, ushort country, ushort from = 0, bool topTicksOnly = false)
        {
            if (!tree.IsValid) return "";
            var lines = new List<string>();
            Hoi4TriggerText.topTicksOnly = topTicksOnly;
            try { Children(tree, 2, country, from, 0, lines, true, false, false); }
            finally { Hoi4TriggerText.topTicksOnly = false; }
            return string.Join("\n", lines);
        }

        /// <summary>Whether the tree lists anything (a tree of hidden triggers lists nothing).</summary>
        public static bool Any(ScriptTable tree)
        {
            if (!tree.IsValid) return false;
            for (int i = 2; i <= tree.Length; i++)
                if (tree[i].Table.IsValid && !tree[i].Table.Has("hidden")) return true;
            return false;
        }

        // the nodes of a table from `start` (a group's kind is at 1, its nodes from 2; other nodes' from 1): whether
        // all of them hold, or any of them (anyOf)
        static bool Children(ScriptTable t, int start, ushort country, ushort from, int depth, List<string> lines,
                             bool ticked, bool negated, bool anyOf)
        {
            bool all = true, some = false;
            for (int i = start; i <= t.Length; i++)
            {
                var node = t[i].Table;
                if (!node.IsValid) continue;
                bool held = Node(node, country, from, depth, lines, ticked, negated);
                all &= held;
                some |= held;
            }
            return anyOf ? some : all;
        }

        static bool Node(ScriptTable n, ushort country, ushort from, int depth, List<string> lines, bool ticked, bool negated)
        {
            if (topTicksOnly && depth > 0) ticked = false;
            string pad = new string(' ', depth * IndentWidth);
            string kind = n[1].String;
            if (kind == "all" || kind == "any" || kind == "none")
            {
                // AND, OR, NOR; negated: NOT AND = OR of NOTs, NOT OR = AND of NOTs, NOT NOR = OR
                bool childNegated = kind == "none" ? !negated : negated;
                bool anyOf = kind == "any" ? !negated : negated;
                if (Count(n) == 1) return Node(First(n), country, from, depth, lines, ticked, childNegated);
                // an AND written at the top (available = { AND = { a b } }) is the top list itself, as HOI4 shows it
                if (depth == 0 && kind == "all" && !negated) return Children(n, 2, country, from, depth, lines, ticked, childNegated, false);
                int at = lines.Count;
                lines.Add(null);
                bool held = Children(n, 2, country, from, depth + 1, lines, ticked, childNegated, anyOf);
                lines[at] = pad + Tick(ticked, held) + Get(anyOf ? "TRIGGER_OR_STARTS" : "TRIGGER_AND_STARTS") + ":";
                return held;
            }
            if (n.Has("hidden"))
                return Check(n, country, from) ^ negated;     // decides, not listed
            if (n.Has("tooltip"))
            {
                bool held = Check(n, country, from) ^ negated;
                string key = n.String("tooltip");
                lines.Add(pad + Tick(ticked, held) + (Hoi4Text.Tooltip(key, country) ?? key));
                return held;
            }
            if (n.Has("scope"))
            {
                int at = lines.Count;
                lines.Add(null);
                bool held = Children(n, 1, country, from, depth + 1, lines, ticked, negated, negated);
                lines[at] = pad + Tick(ticked, held) + Hoi4Text.Yellow(ScopeName(n, country, from)) + ":";
                return held;
            }
            if (n.Has("iter"))
            {
                bool held = Check(n, country, from) ^ negated;
                string iter = n.String("iter");
                string head = Has("TRIGGER_" + iter.ToUpperInvariant() + "_STARTS")
                    ? Get("TRIGGER_" + iter.ToUpperInvariant() + "_STARTS") : Humanize(iter);
                lines.Add(pad + Tick(ticked, held) + (negated ? Get("TRIGGER_COUNTRY_FLAG_NOT_SET") + " " : "") + head + ":");
                Children(n, 1, country, from, depth + 1, lines, false, false, false);
                return held;
            }
            if (n.Has("count"))
            {
                int need = (int)n.Number("count", 1), have = 0;
                int at = lines.Count;
                lines.Add(null);
                for (int i = 1; i <= n.Length; i++)
                {
                    var c = n[i].Table;
                    if (c.IsValid && Node(c, country, from, depth + 1, lines, ticked, false)) have++;
                }
                bool held = (have >= need) ^ negated;
                lines[at] = pad + Tick(ticked, held) + Get("TRIGGER_AT_LEAST") + " " + Hoi4Text.Yellow(need.ToString()) + ":";
                return held;
            }
            // a trigger
            bool ok = Check(n, country, from) ^ negated;
            // a scripted trigger that shows a line only to the country it is written for (has_military_academy:
            // Ethiopia's focus), and holds for everyone else without a word
            if (ok && !negated && Unlisted.Contains(n.String("t"))) return true;
            var v = n["v"];
            bool no = v.Kind == ScriptValueKind.Boolean && !v.Truthy;     // x = no: the negative line
            lines.Add(pad + Tick(ticked, ok) + Words(n.String("t"), n.String("op"), v, negated ^ no, country, from));
            return ok;
        }

        static readonly HashSet<string> Unlisted = new HashSet<string>
            { "has_military_academy", "has_naval_academy", "has_air_academy", "has_air_force_command" };

        static int Count(ScriptTable n)
        {
            int count = 0;
            for (int i = 2; i <= n.Length; i++) if (n[i].Table.IsValid) count++;
            return count;
        }

        static ScriptTable First(ScriptTable n)
        {
            for (int i = 2; i <= n.Length; i++) if (n[i].Table.IsValid) return n[i].Table;
            return default;
        }

        static bool Check(ScriptTable n, ushort country, ushort from)
        {
            var f = n.Function("f");
            if (!f.IsValid) return true;
            return from != 0 ? Hoi4Script.Test(f, country, from) : Hoi4Script.Test(f, country);
        }

        static string Tick(bool ticked, bool held) => ticked ? (held ? Yes : No) : topTicksOnly ? "" : Blank;

        static string ScopeName(ScriptTable n, ushort country, ushort from)
        {
            var s = n.Function("s");
            if (s.IsValid && Hoi4Script.Engine.Call(s, Hoi4Script.Country(country),
                    from != 0 ? (ScriptValue)Hoi4Script.Country(from) : default, out var v))
            {
                string name = Name(v);
                if (!string.IsNullOrEmpty(name)) return name;
            }
            return Name(n["scope"]);
        }

        // ---- words --------------------------------------------------------------------------------------------

        static string Words(string t, string op, ScriptValue v, bool negated, ushort country, ushort from)
        {
            if (t == null) return "";
            scopeCountry = country;
            scopeFrom = from;
            bool less = op == "<" || op == "<=";
            bool more = op == ">" || op == ">=";
            switch (t)
            {
                case "always":
                    return Get((v.Truthy ^ negated) ? "TRIGGER_ALWAYS_TRUE" : "TRIGGER_ALWAYS_FALSE");
                case "has_dynamic_modifier":
                {
                    string m = v.Kind == ScriptValueKind.Table ? v.Table.String("modifier") : v.String;
                    return Hoi4Text.Format(Get(negated ? "TRIGGER_HAS_NOT_DYMAMIC_MODIFIER" : "TRIGGER_HAS_DYMAMIC_MODIFIER"),
                        ("NAME", Hoi4Text.Tooltip(m, country) ?? m));
                }
                case "has_country_flag":
                case "has_state_flag":
                case "has_global_flag":
                {
                    string flag = v.Kind == ScriptValueKind.Table ? v.Table.String("flag") : v.String;
                    string kind = t == "has_country_flag" ? "COUNTRY" : t == "has_state_flag" ? "STATE" : "GLOBAL";
                    string head = Get($"TRIGGER_{kind}_FLAG_{(negated ? "NOT_SET" : "SET")}");
                    string text = Hoi4Text.Tooltip(flag, country) ?? flag;
                    return string.IsNullOrEmpty(head) ? text : head + " " + text;
                }
                case "has_idea":
                {
                    string idea = v.String;
                    string not = negated ? "HAS_NOT" : "HAS";
                    string key = $"TRIGGER_{not}_IDEA_{(Hoi4Modifiers.IdeaCategory(idea) ?? "").ToUpperInvariant()}";
                    return Hoi4Text.Format(Get(Has(key) ? key : $"TRIGGER_{not}_IDEA_FALLBACK"), ("IDEA", Hoi4Modifiers.IdeaName(idea)));
                }
                case "has_country_leader":
                {
                    var tv = v.Table;
                    if (!tv.IsValid) break;
                    string who = tv.Has("character") ? Hoi4Script.CharacterName(tv.String("character")) : tv.String("name") ?? "";
                    if (tv.Bool("ruling_only", true))
                        return Hoi4Text.Format(Get(negated ? "TRIGGER_HAS_NOT_RULING_COUNTRY_LEADER" : "TRIGGER_HAS_RULING_COUNTRY_LEADER"), ("NAME", who));
                    return Hoi4Text.Format(Get(negated ? "TRIGGER_HAS_NOT_COUNTRY_LEADER" : "TRIGGER_HAS_COUNTRY_LEADER"),
                        ("NAME", who), ("COUNTRY", Hoi4Politics.CountryName(country)));
                }
                case "has_country_leader_with_trait":
                    return Hoi4Text.Format(Get(negated ? "TRIGGER_HAS_NOT_COUNTRY_LEADER_WITH_TRAIT" : "TRIGGER_HAS_COUNTRY_LEADER_WITH_TRAIT"),
                        ("NAME", Hoi4.Characters.Hoi4Characters.Name(Hoi4.Characters.Hoi4Characters.Leader(country))),
                        ("TRAIT", Hoi4.Characters.Hoi4Characters.TraitName(v.String)));
                case "has_trait":
                    return Hoi4Text.Format(Get(negated ? "TRIGGER_HAS_NOT_TRAIT" : "TRIGGER_HAS_TRAIT"),
                        ("NAME", Hoi4.Characters.Hoi4Characters.TraitName(v.String)));
                case "has_doctrine":
                {
                    // HAS_GRAND_DOCTRINE "Has active Grand Doctrine: £doctrine_mod $NAME|H$", a subdoctrine's alike
                    var grand = Hoi4.Doctrines.Hoi4Doctrines.Grand(v.String);
                    var sub = grand == null ? Hoi4.Doctrines.Hoi4Doctrines.Sub(v.String) : null;
                    if (grand == null && sub == null) break;
                    string textKey = (negated ? "HAS_NOT_" : "HAS_") + (grand != null ? "GRAND_DOCTRINE" : "SUBDOCTRINE");
                    if (!Has(textKey)) break;
                    return Hoi4Text.Format(Get(textKey), ("NAME", grand != null ? grand.Name : sub.Name));
                }
                case "has_completed_focus":
                    return Hoi4Text.Format(Get(negated ? "TRIGGER_HAS_NOT_COMPLETED_FOCUS" : "TRIGGER_HAS_COMPLETED_FOCUS"),
                        ("FOCUS", Hoi4FocusPanel.Instance?.FocusName(country, v.String) ?? v.String));
                case "strength_ratio":
                {
                    var tv = v.Table;
                    var r = tv.IsValid ? tv.Table("ratio") : default;
                    if (!r.IsValid) break;
                    string rop = r[1].String ?? ">";
                    bool below = (rop == "<" || rop == "<=") != negated;
                    return Hoi4Text.Format(Get(below ? "TRIGGER_STRENGTH_RATIO_LESS_THAN" : "TRIGGER_STRENGTH_RATIO_MORE_THAN"),
                        ("VALUE", r[2].Number()), ("COUNTRY2", Name(tv["tag"])));
                }
                case "fighting_army_strength_ratio":
                case "ic_ratio":
                {
                    var tv = v.Table;
                    var r = tv.IsValid ? tv.Table("ratio") : default;
                    if (!r.IsValid) break;
                    bool below = (r[1].String == "<" || r[1].String == "<=") != negated;
                    string key = t == "ic_ratio" ? "TRIGGER_IC_RATIO" : "TRIGGER_FIGHTING_ARMY_STRENGTH_RATIO";
                    return Hoi4Text.Format(Get(key + (below ? "_LESS_THAN" : "_MORE_THAN")),
                        ("VALUE", Hoi4Script.ValueFor(country, r[2])), ("COUNTRY", Name(tv["tag"])), ("COUNTRY2", Name(tv["tag"])));
                }
                case "is_special_project_completed":
                {
                    // sp:sp_nuclear_reactor: the project's own name is not converted yet, so its id in words
                    string id = v.String ?? "";
                    id = id.StartsWith("sp:") ? id.Substring(3) : id;
                    id = id.StartsWith("sp_") ? id.Substring(3) : id;
                    return Hoi4Text.Format(Get(negated ? "TRIGGER_IS_NOT_SPECIAL_PROJECT_COMPLETED" : "TRIGGER_IS_SPECIAL_PROJECT_COMPLETED"),
                        ("PROJECT", Humanize(id)));
                }
                case "has_volunteers_amount_from":
                {
                    var tv = v.Table;
                    var n = tv.IsValid ? tv.Table("count") : default;
                    if (!n.IsValid) break;
                    bool below = (n[1].String == "<" || n[1].String == "<=") != negated;
                    return Hoi4Text.Format(Get(below ? "TRIGGER_HAS_VOLUNTEERS_LESS_THAN" : "TRIGGER_HAS_VOLUNTEERS_MORE_THAN"),
                        ("VALUE", n[2].Number()), ("COUNTRY2", Name(tv["tag"])));
                }
                case "has_resources_in_collection":
                {
                    // TRIGGER_HAVE_RESOURCES_IN_COLLECTION: "$SIGN$ $AMOUNT$ $RESOURCE$ in $COLLECTION$"
                    var tv = v.Table;
                    var n = tv.IsValid ? tv.Table("amount") : default;
                    if (!n.IsValid) break;
                    bool below = (n[1].String == "<" || n[1].String == "<=") != negated;
                    string collection = (tv.String("collection") ?? "").EndsWith("country_and_all_subjects", System.StringComparison.Ordinal)
                        ? Hoi4Loc.Fill(Get("COLLECTION_COUNTRY_AND_ALL_SUBJECTS").Replace("[Country.", "[ROOT."), country)
                        : Hoi4Politics.CountryName(country);
                    return Hoi4Text.Format(Get("TRIGGER_HAVE_RESOURCES_IN_COLLECTION"),
                        ("SIGN", Get(below ? "TRIGGER_LESS_THAN" : "TRIGGER_MORE_THAN")), ("AMOUNT", n[2].Number()),
                        ("RESOURCE", ResourceName(tv.String("resource"))), ("COLLECTION", collection));
                }
                case "num_of_civilian_factories_available_for_projects":
                    return Hoi4Text.Format(Get((more ^ negated) ? "TRIGGER_NUM_OF_AVAILABLE_CIVILIAN_FACTORIES_MORE_THAN"
                        : "TRIGGER_NUM_OF_AVAILABLE_CIVILIAN_FACTORIES_LESS_THAN"), ("NUMBER", v.Number()));
                case "has_equipment":
                {
                    // { infantry_equipment = { ">", 500 } }: one line per type ("At least 501 of Infantry Equipment
                    // stored in stockpile"), > n being at least n + 1 as HOI4 words it
                    var tv = v.Table;
                    if (!tv.IsValid) break;
                    var names = new List<string>();
                    tv.FieldNames(names);
                    var lines = new List<string>();
                    foreach (string type in names)
                    {
                        var (atLeast, n) = Bound(tv.Table(type), negated);
                        lines.Add(Hoi4Text.Format(Get(atLeast ? "TRIGGER_AT_LEAST_HAS_EQUIPMENT" : "TRIGGER_AT_MOST_HAS_EQUIPMENT"),
                            ("AMOUNT", n), ("TYPE", EquipmentName(country, type))));
                    }
                    return string.Join("\n", lines);
                }
                case "divisions_in_state":
                {
                    var tv = v.Table;
                    if (!tv.IsValid) break;
                    var (atLeast, n) = Bound(tv.Table("size"), negated);
                    return Hoi4Text.Format(Get(atLeast ? "TRIGGER_AT_LEAST_DIVISIONS_IN_STATE" : "TRIGGER_AT_MOST_DIVISIONS_IN_STATE"),
                        ("AMOUNT", n), ("STATE", Name(tv["state"])));
                }
                case "has_army_size":
                case "has_navy_size":
                case "has_deployed_air_force_size":
                {
                    // TRIGGER_HAS_NAVY_SIZE_AT_LEAST, ..._OF_TYPE_AT_MOST with the unit or type named
                    var tv = v.Table;
                    if (!tv.IsValid) break;
                    var (atLeast, n) = Bound(tv.Table("size"), negated);
                    string type = tv.String("unit") ?? tv.String("type") ?? tv.String("archetype");
                    string key = "TRIGGER_" + t.ToUpperInvariant() + (type != null ? "_OF_TYPE" : "") + (atLeast ? "_AT_LEAST" : "_AT_MOST");
                    return Hoi4Text.Format(Get(key), ("AMOUNT", n), ("TYPE", type != null ? (Has(type) ? Get(type) : Humanize(type)) : ""));
                }
                case "has_resources_amount":
                {
                    var tv = v.Table;
                    var r = tv.IsValid ? tv.Table("amount") : default;
                    if (!r.IsValid) break;
                    bool above = (r[1].String == ">" || r[1].String == ">=") != negated;
                    return Hoi4Text.Format(Get(above ? "TRIGGER_MORE_THAN_RESOURCES" : "TRIGGER_LESS_THAN_RESOURCES"),
                        ("AMOUNT", r[2].Number()), ("RESOURCE", ResourceName(tv.String("resource")))).TrimEnd('.');
                }
                case "has_focus_tree":
                    return (negated ? Get("TRIGGER_COUNTRY_FLAG_NOT_SET") + " " : "")
                           + Hoi4Text.Format(Get("TRIGGER_HAS_FOCUS_TREE"), ("TREE", Has(v.String ?? "") ? Get(v.String) : Humanize(v.String ?? "")));
                case "tag":
                case "original_tag":
                    return Hoi4Text.Format(Get(negated ? "TRIGGER_COUNTRY_IS_NOT" : "TRIGGER_COUNTRY_IS"), ("NAME", Name(v)));
                case "country_exists":
                case "exists":
                    return Hoi4Text.Format(Get(negated ? "TRIGGER_COUNTRY_DOES_NOT_EXIST" : "TRIGGER_COUNTRY_EXISTS"),
                        ("COUNTRY", v.Kind == ScriptValueKind.Boolean ? Hoi4Politics.CountryName(country) : Name(v)));
                case "has_government":
                    return Hoi4Text.Format(Get(negated ? "TRIGGER_HAS_NOT_IDEOLOGY2" : "TRIGGER_HAS_IDEOLOGY2"),
                        ("IDEOLOGY", Hoi4Politics.IdeologyName(v.String)));
                case "controls_state":
                case "owns_state":
                {
                    string verb = t == "controls_state" ? "CONTROLS_STATE" : "OWNS_STATE";
                    return Hoi4Text.Format(Get(negated ? "TRIGGER_NOT_" + verb : "TRIGGER_" + verb), ("STATE", Name(v)));
                }
                case "has_stability":
                case "has_war_support":
                {
                    // HOI4: "More than 50% War Support"
                    string what = Get(t == "has_stability" ? "STABILITY_TRIGGER" : "WAR_SUPPORT_TRIGGER");
                    return Get((more ^ negated) ? "TRIGGER_MORE_THAN" : "TRIGGER_LESS_THAN") + " "
                           + Hoi4Text.Yellow((v.Number() * 100).ToString("0", CultureInfo.InvariantCulture) + "%") + " " + what;
                }
                case "surrender_progress":
                {
                    // HOI4: "More than 0% surrender progress"
                    string key = (more ^ negated) ? "TRIGGER_MORE_THAN_X_SURRENDER_PROGRESS" : "TRIGGER_LESS_THAN_X_SURRENDER_PROGRESS";
                    if (Has(key)) return Hoi4Text.Format(Get(key), ("PERCENTAGE", v.Number()));
                    break;
                }
                case "date":
                    return Hoi4Text.Format(Get((less ^ negated) ? "TRIGGER_DATE_BEFORE" : "TRIGGER_DATE_AFTER"), ("DATE", v.String ?? ""));
                case "threat":
                    return Get("WORLD_TENSION_NAME") + ": " + Get((more ^ negated) ? "TRIGGER_MORE_THAN" : "TRIGGER_LESS_THAN") + " "
                           + Hoi4Text.Yellow((v.Number() * 100).ToString("0", CultureInfo.InvariantCulture) + "%");
            }
            // a state's resource (steel > 24) and a country's buildings (industrial_complex > 49): HOI4 words > n as
            // "more than n" for resources and "at least n + 1" for buildings
            if (Hoi4Script.IsResource(t) && (more || less))
                return Hoi4Text.Format(Get((more ^ negated) ? "TRIGGER_MORE_THAN_RESOURCES" : "TRIGGER_LESS_THAN_RESOURCES"),
                    ("AMOUNT", v.Number()), ("RESOURCE", ResourceName(t))).TrimEnd('.');
            if (Hoi4Script.IsCountryBuilding(t) && (more || less))
            {
                bool atLeast = more ^ negated;
                double n = v.Number() + (op == ">" ? 1 : op == "<" ? -1 : 0);
                return Hoi4Text.Format(Get(atLeast ? "TRIGGER_AT_LEAST_X_BUILDINGS" : "TRIGGER_AT_MOST_X_BUILDINGS"),
                    ("AMOUNT", n), ("BUILDING", Get(t)));
            }
            if (Aliases.TryGetValue(t, out var alias))
                return Hoi4Text.Format(Get(negated ? alias.no : alias.yes).Replace("@$TAG$", ""), Fields(v));
            // a party's popularity (fascism > 0.3)
            if (op != null && Hoi4Politics.Index(t) >= 0)
                return Hoi4Text.Yellow(Hoi4Politics.IdeologyName(t)) + ": " + Get((more ^ negated) ? "TRIGGER_MORE_THAN" : "TRIGGER_LESS_THAN")
                       + " " + Hoi4Text.Yellow((v.Number() * 100).ToString("0", CultureInfo.InvariantCulture) + "%");
            // by name: TRIGGER_X_MORE_THAN / _LESS_THAN for a comparison, else TRIGGER_X or its negative form
            string T = t.ToUpperInvariant();
            var fields = Fields(v);
            if (t == "has_opinion_modifier")   // TRIGGER_HAS_OPINION_MODIFIER: "Has $OPINION|H$", the modifier's name
            {
                string m = v.Kind == ScriptValueKind.Table ? v.Table["modifier"].String : v.String;
                string shown = m == null ? "" : Hoi4Text.Tooltip(m, scopeCountry) ?? Humanize(m);
                fields = new List<(string, object)>(fields) { ("OPINION", shown) }.ToArray();
            }
            if (more || less)
            {
                string key = $"TRIGGER_{T}_{((more ^ negated) ? "MORE_THAN" : "LESS_THAN")}";
                if (Has(key)) return Hoi4Text.Format(Get(key), fields);
            }
            else
            {
                string key = negated ? Negative(T) : "TRIGGER_" + T;
                if (key != null && Has(key)) return Hoi4Text.Format(Get(key).Replace("@$TAG$", ""), fields);
            }
            // the trigger's own name and value
            string value = v.Kind == ScriptValueKind.Boolean && v.Truthy ? "" : " " + (op != null ? op + " " : "") + Hoi4Text.Yellow(Name(v));
            return (negated ? Get("TRIGGER_COUNTRY_FLAG_NOT_SET") + " " : "") + Humanize(t) + value;
        }

        /// <summary>A size comparison ({ ">", 5 }) as HOI4 words it: whether "at least", and the number (> 5: at least 6).</summary>
        static (bool atLeast, double n) Bound(ScriptTable cmp, bool negated)
        {
            if (!cmp.IsValid) return (true, 0);
            string op = cmp[1].String ?? ">=";
            double n = cmp[2].Number();
            bool atLeast = (op == ">" || op == ">=") != negated;
            if (op == ">") n += negated ? 0 : 1;          // not > 5: at most 5
            else if (op == "<") n -= negated ? 0 : 1;     // not < 5: at least 5
            return (atLeast, n);
        }

        static string EquipmentName(ushort country, string type)
        {
            if (Hoi4.Production.Hoi4EquipmentCatalog.Get(type) != null)
                return Hoi4.Production.Hoi4EquipmentCatalog.Name(Hoi4Script.Country(country).Tag, type);
            return Has(type) ? Get(type) : Humanize(type);
        }

        static string ResourceName(string resource) =>
            resource == null ? "" : Has("PRODUCTION_MATERIALS_" + resource.ToUpperInvariant())
                ? Get("PRODUCTION_MATERIALS_" + resource.ToUpperInvariant()) : resource;

        // the negative form of TRIGGER_X: TRIGGER_HAS_NOT_X for HAS_X, TRIGGER_IS_NOT_X for IS_X, or TRIGGER_NOT_X
        static string Negative(string T)
        {
            var tries = new List<string>();
            if (T.StartsWith("HAS_")) tries.Add("TRIGGER_HAS_NOT_" + T.Substring(4));
            if (T.StartsWith("IS_")) tries.Add("TRIGGER_IS_NOT_" + T.Substring(3));
            tries.Add("TRIGGER_NOT_" + T);
            foreach (string k in tries) if (Has(k)) return k;
            return null;
        }

        // the field names HOI4's trigger texts use, filled with the value (a name where it names something)
        static (string, object)[] Fields(ScriptValue v)
        {
            string name = Name(v);
            object number = v.TryNumber(out double d) ? d : (object)name;
            return new (string, object)[]
            {
                ("NUMBER", number), ("VALUE", number), ("AMOUNT", number), ("NUM", number),
                ("COUNTRY", name), ("COUNTRY2", name), ("NAME", name), ("STATE", name), ("PROVINCE", name),
                ("OTHER", name), ("MASTER", name),
            };
        }

        // the scopes ROOT / THIS and FROM name while a line is worded
        static ushort scopeCountry, scopeFrom;

        /// <summary>A value as a name: a country (its tag, a scope word or object), a state (its id or object), else
        /// as written.</summary>
        static string Name(ScriptValue v)
        {
            switch (v.Kind)
            {
                case ScriptValueKind.Object:
                    if (v.Object<CountryScope>() is CountryScope cs) return Hoi4Politics.CountryName(cs.Id);
                    if (v.Object<StateScope>() is StateScope ss) return Hoi4StatePresenter.StateName(ss.Id);
                    if (v.Object<CharacterScope>() is CharacterScope ch) return Hoi4Script.CharacterName(ch.Name);
                    return "";
                case ScriptValueKind.Number:
                    return v.Number().ToString("0.##", CultureInfo.InvariantCulture);
                case ScriptValueKind.String:
                {
                    string s = v.String;
                    string word = s.ToUpperInvariant();
                    if (word == "ROOT" || word == "THIS") return Hoi4Politics.CountryName(scopeCountry);
                    if (word == "FROM" && scopeFrom != 0) return Hoi4Politics.CountryName(scopeFrom);
                    if (s.Length == 3 && char.IsUpper(s[0]))
                    {
                        var c = Hoi4Script.Country(s);
                        if (c.Id != 0) return Hoi4Politics.CountryName(c.Id);
                    }
                    if (int.TryParse(s, out int state)) return Hoi4StatePresenter.StateName(state);
                    return s;
                }
                case ScriptValueKind.Boolean:
                    return v.Truthy ? "yes" : "no";
                case ScriptValueKind.Table:
                {
                    var t = v.Table;
                    var names = new List<string>();
                    t.FieldNames(names);
                    var parts = new List<string>();
                    foreach (string k in names) parts.Add(Humanize(k) + ": " + Name(t[k]));
                    return string.Join(", ", parts);
                }
            }
            return "";
        }

        static string Humanize(string t)
        {
            string s = t.Replace('_', ' ');
            return s.Length > 0 ? char.ToUpperInvariant(s[0]) + s.Substring(1) : s;
        }

        static string Get(string key) => Hoi4Text.Get(key) ?? key;
        static bool Has(string key) => Hoi4Text.Has(key);
    }
}
