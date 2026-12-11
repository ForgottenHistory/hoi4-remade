using System.Collections.Generic;
using System.Text;
using Hoi4.Characters;
using Hoi4.Doctrines;
using Hoi4.Politics;
using Hoi4.Units;
using Newtonsoft.Json.Linq;

namespace Hoi4.UI
{
    /// <summary>
    /// GAME: the doctrine view's tooltips, as HOI4 markup (the tooltip layer formats it: colours, text icons).
    ///
    /// What a doctrine, reward or milestone gives is listed as HOI4 does:
    ///   modifiers ("Max planning: +10.0%", Hoi4ModifierText), "Enables Tactic: X", equipment bonuses (the equipment's
    ///   name, its stats indented), unit bonuses (the sub-unit's or category's text icon and name, then its stats: one
    ///   stat indented, several with a dash each, terrain as the terrain's name with Attack / Defense / Movement), the
    ///   battalion bonuses and the effect block's text.
    /// Several together (a subdoctrine's rewards, a grand doctrine's milestones: the expanded details) are summed:
    ///   modifiers and each unit's stats added up, sub-units before categories, equipment bonuses listed one by one.
    /// The names come from the converter (hoi4_doctrines.json5's texts), the number formats are here.
    /// </summary>
    public static class Hoi4DoctrineText
    {
        static string Text(string key, string fallback)
        {
            string t = Hoi4Text.Get(key);
            return string.IsNullOrEmpty(t) || t == key ? fallback : t;
        }

        static string Fill(string key, string fallback, params (string, object)[] fields) =>
            Hoi4Text.Format(Text(key, fallback), fields).Replace("\\n", "\n");

        // ---- numbers ---------------------------------------------------------------------------------------------

        // stats that are amounts, with their decimals; the rest are shares
        static readonly Dictionary<string, string> Amounts = new Dictionary<string, string>
        {
            { "max_organisation", "1" }, { "default_morale", "2" }, { "initiative", "2" }, { "recon", "1" },
        };
        // shares HOI4 writes with decimals
        static readonly Dictionary<string, string> Decimals = new Dictionary<string, string> { { "entrenchment", "2" } };
        // less is better
        static readonly HashSet<string> LessIsGood = new HashSet<string>
        {
            "supply_consumption", "supply_consumption_factor", "fuel_consumption", "railway_gun_hours_between_redistribution",
            "experience_loss_factor", "sub_visibility", "navy_casualty_on_hit", "navy_casualty_on_sink",
            "naval_weather_penalty_factor", "combat_width",
        };

        // the order HOI4 lists a unit's stats in (as far as its tooltips show; the rest after, as written)
        static readonly string[] StatOrder =
        {
            "default_morale", "soft_attack", "hard_attack", "ap_attack", "air_attack", "defense", "breakthrough", "entrenchment",
            "max_organisation", "max_strength", "maximum_speed",
        };

        static List<KeyValuePair<string, double>> Ordered(Dictionary<string, double> stats)
        {
            var list = new List<KeyValuePair<string, double>>(stats);
            var place = new Dictionary<string, int>();
            for (int i = 0; i < list.Count; i++)
            {
                int at = System.Array.IndexOf(StatOrder, list[i].Key);
                place[list[i].Key] = at >= 0 ? at : StatOrder.Length + i;
            }
            list.Sort((a, b) => place[a.Key].CompareTo(place[b.Key]));
            return list;
        }

        static string Value(string stat, double v, string shareDecimals = "0")
        {
            string good = LessIsGood.Contains(stat) ? "-" : "+";
            string format = Amounts.TryGetValue(stat, out string d) ? good + "=" + d
                : good + "=%" + (Decimals.TryGetValue(stat, out string sd) ? sd : shareDecimals);
            return Hoi4Text.Format("$V|" + format + "$", ("V", v));
        }

        static string Stat(string stat, double v, string shareDecimals = "0") =>
            Hoi4Doctrines.TextOf("stats", stat) + ": " + Value(stat, v, shareDecimals);

        /// <summary>A sub-unit's or category's text icon and name, as a heading.</summary>
        static string UnitHeading(string unit)
        {
            string icon = "unit_" + unit + "_icon_small";
            bool has = Hoi4UiAssets.Texture("gfx/texticons/" + icon + ".png", optional: true) != null;
            return (has ? "£" + icon + "  " : "") + "§H" + Hoi4Doctrines.TextOf("units", unit) + "§!";
        }

        // ---- what something gives --------------------------------------------------------------------------------

        /// <summary>What these give, summed, as lines (empty: nothing to list).</summary>
        public static string Gives(ushort country, params Hoi4Doctrines.Gives[] all) => Gives(country, (IEnumerable<Hoi4Doctrines.Gives>)all);

        public static string Gives(ushort country, IEnumerable<Hoi4Doctrines.Gives> all)
        {
            var lines = new List<string>();
            var modifiers = new List<(string key, double value)>();
            var tactics = new List<string>();
            var units = new List<(string unit, Dictionary<string, double> stats, Dictionary<string, Dictionary<string, double>> terrain)>();
            var equipment = new List<string>();
            var battalion = new List<string>();
            var effects = new List<string>();

            foreach (var g in all)
            {
                if (g == null) continue;
                foreach (var kv in g.Modifiers)
                {
                    int i = modifiers.FindIndex(m => m.key == kv.Key);
                    if (i < 0) modifiers.Add((kv.Key, kv.Value.ToDouble()));
                    else modifiers[i] = (kv.Key, modifiers[i].value + kv.Value.ToDouble());
                }
                foreach (string t in g.Tactics) if (!tactics.Contains(t)) tactics.Add(t);
                if (g.Equipment != null)
                    foreach (var p in g.Equipment.Properties())
                    {
                        if (!(p.Value is JObject stats)) continue;
                        equipment.Add("§H" + Hoi4Doctrines.TextOf("equipment", p.Name) + "§!:");
                        foreach (var sp in stats.Properties())
                            if (sp.Name != "instant") equipment.Add("   " + Stat(sp.Name, (double)sp.Value));
                    }
                if (g.Units != null)
                    foreach (var p in g.Units.Properties())
                    {
                        if (!(p.Value is JObject stats)) continue;
                        int i = units.FindIndex(u => u.unit == p.Name);
                        if (i < 0)
                        {
                            units.Add((p.Name, new Dictionary<string, double>(), new Dictionary<string, Dictionary<string, double>>()));
                            i = units.Count - 1;
                        }
                        foreach (var sp in stats.Properties())
                        {
                            if (sp.Name == "terrain")
                            {
                                if (!(sp.Value is JObject terrains)) continue;
                                foreach (var tp in terrains.Properties())
                                {
                                    if (!units[i].terrain.TryGetValue(tp.Name, out var ts)) units[i].terrain[tp.Name] = ts = new Dictionary<string, double>();
                                    if (tp.Value is JObject tstats)
                                        foreach (var x in tstats.Properties())
                                            ts[x.Name] = (ts.TryGetValue(x.Name, out double was) ? was : 0) + (double)x.Value;
                                }
                                continue;
                            }
                            units[i].stats[sp.Name] = (units[i].stats.TryGetValue(sp.Name, out double before) ? before : 0) + (double)sp.Value;
                        }
                    }
                if (g.Battalion != null)
                    foreach (var p in g.Battalion.Properties())
                    {
                        if (!(p.Value["stats"] is JObject stats)) continue;
                        battalion.Add(UnitHeading(p.Name) + ":");
                        battalion.Add("- " + Hoi4Doctrines.TextOf("units", (string)p.Value["category"]) + " battalions:");
                        foreach (var sp in stats.Properties()) battalion.Add("  - " + Stat(sp.Name, (double)sp.Value, "2"));
                    }
                var described = Hoi4Doctrines.DescribeEffect(country, g);
                if (described != null)
                {
                    string text = Hoi4EffectText.RenderMarkup(described);
                    if (!string.IsNullOrWhiteSpace(text)) effects.Add(text.Trim('\n'));
                }
            }

            foreach (var (key, value) in modifiers)
                if (System.Math.Abs(value) > 1e-9) lines.Add(Hoi4ModifierText.Line(key, System.Math.Round(value, 4)));   // fixed point leaves 0.1 a hair short
            foreach (string t in tactics)
                lines.Add(Fill("DOCTRINE_ENABLE_TACTIC", "Enables Tactic: $NAME|H$", ("NAME", Hoi4Doctrines.TextOf("tactics", t))));
            lines.AddRange(equipment);
            lines.AddRange(battalion);
            // sub-units, then categories
            for (int pass = 0; pass < 2; pass++)
                foreach (var (unit, stats, terrain) in units)
                {
                    if (unit.StartsWith("category_") != (pass == 1)) continue;
                    lines.Add(UnitHeading(unit) + ":");
                    string lead = stats.Count > 1 ? " - " : "  ";
                    foreach (var kv in Ordered(stats)) lines.Add(lead + Stat(kv.Key, kv.Value));
                    foreach (var t in terrain)
                    {
                        lines.Add("§H" + Hoi4Doctrines.TextOf("terrain", t.Key) + "§!");
                        foreach (var kv in t.Value)
                        {
                            string name = kv.Key == "attack" ? "Attack" : kv.Key == "movement" ? "Movement" : "Defense";
                            lines.Add("   " + name + ":  " + Hoi4Text.Format("$V|+=%1$", ("V", kv.Value)));
                        }
                    }
                }
            lines.AddRange(effects);
            return string.Join("\n", lines);
        }

        static void Section(StringBuilder sb, string header, string body)
        {
            if (string.IsNullOrEmpty(body)) return;
            if (sb.Length > 0) sb.Append("\n\n");
            sb.Append(header).Append('\n').Append(body);
        }

        static void Paragraph(StringBuilder sb, string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            if (sb.Length > 0) sb.Append("\n\n");
            sb.Append(text);
        }

        static IEnumerable<Hoi4Doctrines.Gives> RewardGives(Hoi4Doctrines.SubDef sub)
        {
            foreach (var r in sub.Rewards) yield return r.Gives;
        }

        // ---- the tooltips ----------------------------------------------------------------------------------------

        /// <summary>A doctrine of the selection list: why it can't be taken (its trigger's lines, the experience
        /// short), what it gives at once, and what its mastery or milestones unlock: listed when EXPANDED (the
        /// details button), else a line saying so.</summary>
        public static string Entry(ushort country, string doctrine, bool expanded)
        {
            var grand = Hoi4Doctrines.Grand(doctrine);
            var sub = Hoi4Doctrines.Sub(doctrine);
            if (grand == null && sub == null) return null;
            var sb = new StringBuilder();
            var tree = Hoi4Doctrines.AvailableTree(doctrine);
            if (Hoi4TriggerText.Any(tree)) sb.Append(Hoi4TriggerText.Render(tree, country));
            int cost = Hoi4Doctrines.Cost(country, doctrine, out var kind);
            if (!Hoi4Doctrines.Has(country, doctrine) && Hoi4Experience.Of(country, kind) < Core.Data.FixedPoint64.FromInt(cost))
            {
                if (sb.Length > 0) sb.Append('\n');
                sb.Append(kind == Hoi4Experience.Kind.Navy ? Text("DOCTRINE_NAVY_XP_INSUFFICIENT", "§RInsufficient £navy_experience Navy Experience§!")
                    : kind == Hoi4Experience.Kind.Air ? Text("DOCTRINE_AIR_XP_INSUFFICIENT", "§RInsufficient £air_experience Air Experience§!")
                    : Text("DOCTRINE_ARMY_XP_INSUFFICIENT", "§RInsufficient £army_experience Army Experience§!"));
            }
            Section(sb, Text("DOCTRINE_UNLOCK_DOCTRINE_TITLE", "§HInstantly grants:§!"), Gives(country, grand?.Gives ?? sub.Gives));

            string later = grand != null ? Gives(country, grand.Milestones) : Gives(country, RewardGives(sub));
            if (later.Length > 0)
            {
                if (expanded)
                    Section(sb, grand != null ? Text("MILESTONE_SUMMARY_HEADER", "§HCompleting all Milestones will unlock:§!")
                                              : Text("REWARD_SUMMARY_HEADER", "§HComplete £doctrine_mastery Mastery will unlock:§!"), later);
                else
                    Paragraph(sb, (grand != null ? Text("MILESTONE_SUMMARY_HIDDEN", "§HMilestones§! will unlock additional effects")
                                                 : Text("REWARD_SUMMARY_HIDDEN", "£doctrine_mastery §HMastery§! will unlock additional effects"))
                                  + "\n" + Text("DOCTRINE_DETAILS_BUTTON_PROMPT", "§gToggle the button below to see advanced details§!"));
            }
            return sb.ToString();
        }

        /// <summary>The grand doctrine's button: its name, description and what it gives; the prompt without one.</summary>
        public static string GrandButton(ushort country, string grand)
        {
            var g = Hoi4Doctrines.Grand(grand);
            if (g == null)
                return Text("SELECT_GRAND_DOCTRINE_PROMPT", "§GClick§! to select a §HGrand Doctrine§!") + "\n\n"
                       + Text("GRAND_DOCTRINE_BENEFIT_DESCRIPTION", "");
            var sb = new StringBuilder("§H").Append(g.Name).Append("§!");
            if (!string.IsNullOrEmpty(g.Desc)) sb.Append('\n').Append(Hoi4Loc.Fill(g.Desc, country));
            Section(sb, Text("DOCTRINE_UNLOCK_DOCTRINE_TITLE", "§HInstantly grants:§!"), Gives(country, g.Gives));
            return sb.ToString();
        }

        /// <summary>A track's subdoctrine button: the subdoctrine like the grand doctrine's button; the prompt and
        /// what a subdoctrine is for on an empty track.</summary>
        public static string SubButton(ushort country, string sub)
        {
            var s = Hoi4Doctrines.Sub(sub);
            if (s == null)
                return Text("SELECT_SUB_DOCTRINE_PROMPT", "§GClick§! to select a §HSubdoctrine§!") + "\n\n"
                       + Text("SUBDOCTRINE_BENEFIT_DESCRIPTION", "");
            var sb = new StringBuilder("§H").Append(s.Name).Append("§!");
            if (!string.IsNullOrEmpty(s.Desc)) sb.Append('\n').Append(Hoi4Loc.Fill(s.Desc, country));
            Section(sb, Text("DOCTRINE_UNLOCK_DOCTRINE_TITLE", "§HInstantly grants:§!"), Gives(country, s.Gives));
            return sb.ToString();
        }

        /// <summary>The cost tab of an empty track: what subdoctrines cost more or less, and why.</summary>
        public static string CostChange(ushort country, string folder)
        {
            var sb = new StringBuilder();
            sb.Append(Fill("SUBDOCTRINE_COST_REDUCTION", "Subdoctrine cost: $VALUE|%=-0$", ("VALUE", Hoi4Doctrines.CostChange(country, folder))));
            sb.Append("\n\n").Append(Text("DOCTRINE_COST_REDUCTION_DUE_TO", "Due to:"));
            double factor = Hoi4Doctrines.CostFactor(country, folder);
            if (System.Math.Abs(factor) > 1e-9) sb.Append('\n').Append(Hoi4ModifierText.Line(folder + "_doctrine_cost_factor", factor));
            var (name, reduction, uses) = Hoi4Doctrines.NextReduction(country, folder);
            if (name != null)
                sb.Append('\n').Append(Fill("DOCTRINE_TEMPORARY_COST_REDUCTION", "$NAME|H$: $VALUE|%-0$ ($USES$ uses remaining)",
                                            ("NAME", Hoi4Text.Has(name) ? Hoi4Text.Get(name) : name), ("VALUE", -reduction), ("USES", uses)));
            return sb.ToString();
        }

        /// <summary>The mastery box of a track: the mastery gained (or reserved, without a subdoctrine or with a
        /// completed one), the monthly rate, what it is gained from, and how it works.</summary>
        public static string Mastery(ushort country, Hoi4Doctrines.TrackState t)
        {
            if (t == null) return null;
            var sub = Hoi4Doctrines.Sub(t.Sub);
            bool banking = sub == null || t.Complete;
            double monthly = t.LastGain.ToDouble() * 30;
            var sb = new StringBuilder();
            if (banking)
            {
                sb.Append(Fill("DOCTRINE_CURRENT_BANKED_MASTERY", "§HReserved Mastery:§! £doctrine_mastery $VALUE|H2$", ("VALUE", t.Banked.ToDouble())));
                sb.Append("\n\n").Append(Fill("DOCTRINE_MONTHLY_MASTERY_BANK", "You are §Hreserving§! £doctrine_mastery $VALUE|H1$ per month",
                                              ("VALUE", monthly * Hoi4Doctrines.BankShare)));
            }
            else
            {
                sb.Append(Fill("DOCTRINE_CURRENT_MASTERY", "§HCurrent Mastery:§! £doctrine_mastery $VALUE|H2$", ("VALUE", t.Mastery.ToDouble())));
                sb.Append("\n\n").Append(Fill("DOCTRINE_MONTHLY_MASTERY_GAIN", "You are gaining £doctrine_mastery $VALUE|H1$ per month", ("VALUE", monthly)));
            }
            var from = sub?.Mastery ?? Hoi4Doctrines.TrackOf(t.Track);
            if (from != null && from.From.Length + from.FromEquipment.Length > 0)
            {
                sb.Append("\n\n").Append(Text("MASTERY_GAIN_CONDITION_HEADER", "§GGain Mastery from:§!"));
                foreach (string unit in from.From)
                {
                    string icon = "unit_" + unit + "_icon_small";
                    bool has = Hoi4UiAssets.Texture("gfx/texticons/" + icon + ".png", optional: true) != null;
                    sb.Append("\n  ").Append(has ? "£" + icon + "  " : "").Append(Hoi4Doctrines.TextOf("units", unit));
                }
                foreach (string e in from.FromEquipment) sb.Append("\n  ").Append(Hoi4Doctrines.TextOf("equipment", e));
            }
            sb.Append('\n').Append(Hoi4Text.MoreLine);
            sb.Append(Fill("MASTERY_GAIN_EXPLANATION", "§gMastery is gained by units in action. Training contributes to mastery at a reduced rate ($TRAINING_RATE|%0H$).§!",
                           ("TRAINING_RATE", Hoi4Doctrines.TrainingShare)));
            if (banking)
                sb.Append("\n\n").Append(Fill(sub == null ? "MASTERY_BANK_EXPLANATION_EMPTY" : "MASTERY_BANK_EXPLANATION_FULL",
                    "§gUntil a Subdoctrine has been unlocked, §!$PERCENT|H%0$§g of gained Mastery is §!§Hreserved§!§g, up to a maximum of £doctrine_mastery §!$MAX|H0$.",
                    ("PERCENT", Hoi4Doctrines.BankShare), ("MAX", Hoi4Doctrines.BankLimit)));
            return sb.ToString();
        }

        /// <summary>A reward of a subdoctrine: its name and what it gives; active, or the mastery it unlocks at
        /// (NEED: the track's mastery at this reward). STARTS: a previewed one the reserved mastery reaches.</summary>
        public static string Reward(ushort country, Hoi4Doctrines.Reward reward, bool active, double need, bool starts)
        {
            var sb = new StringBuilder("§H").Append(reward.Name).Append("§!");
            Section(sb, active ? Text("DOCTRINE_REWARD_ACTIVE", "§GActive rewards:§!") : Text("DOCTRINE_UNLOCK_REWARD_TITLE", "§HGrants:§!"),
                    Gives(country, reward.Gives));
            if (starts) Paragraph(sb, Text("DOCTRINE_REWARD_ACTIVE_PREVIEW", "§GThis reward will instantly unlock due to reserved mastery§!"));
            else if (!active)
                Paragraph(sb, Fill("DOCTRINE_REWARD_MASTERY_REQUIREMENT", "Unlocked at £doctrine_mastery $VALUE|H0$ Mastery", ("VALUE", need)));
            return sb.ToString();
        }

        /// <summary>A track's milestone (the emblem over it): what the grand doctrine gains once the track's
        /// subdoctrine is complete.</summary>
        public static string Milestone(ushort country, Hoi4Doctrines.GrandDef grand, int index, bool active)
        {
            if (grand == null || index < 0 || index >= grand.Milestones.Length) return null;
            var sb = new StringBuilder(Fill("DOCTRINE_MILESTONE_TITLE", "$DOCTRINE_NAME|H$ - §HMilestone§!", ("DOCTRINE_NAME", grand.Name)));
            Section(sb, active ? Text("DOCTRINE_REWARD_ACTIVE", "§GActive rewards:§!") : Text("DOCTRINE_UNLOCK_REWARD_TITLE", "§HGrants:§!"),
                    Gives(country, grand.Milestones[index]));
            if (!active)
                Paragraph(sb, Text("MILESTONE_UNLOCK_EXPLANATION", "This milestone unlocks when the track has reached full £doctrine_mastery §HMastery§!"));
            return sb.ToString();
        }

        // ---- theorists -------------------------------------------------------------------------------------------

        /// <summary>The country's theorists whose trait speeds this grand doctrine's mastery (its
        /// "<doctrine>_mastery_gain_factor"): the hired one first, then the candidates.</summary>
        public static List<(int id, double gain, bool hired)> Favouring(ushort country, string grand)
        {
            var list = new List<(int, double, bool)>();
            if (grand == null || !Hoi4Advisors.IsReady) return list;
            string key = grand + "_mastery_gain_factor";
            var hired = Hoi4Advisors.Hired(country, "theorist");
            var ids = new List<int>(hired);
            foreach (int id in Hoi4Advisors.Candidates(country, "theorist")) if (!ids.Contains(id)) ids.Add(id);
            foreach (int id in ids)
            {
                var role = Hoi4Characters.Advisor(id, "theorist");
                if (role?.Traits == null) continue;
                double gain = 0;
                foreach (string trait in role.Traits)
                {
                    var m = Hoi4Characters.TraitModifiers(trait);
                    if (m != null && m.TryGetValue(key, out double v)) gain += v;
                }
                if (gain > 0) list.Add((id, gain, hired.Contains(id)));
            }
            return list;
        }

        /// <summary>The tooltip of a list entry's advisor portraits: who favours the doctrine and by how much.</summary>
        public static string FavourTooltip(List<(int id, double gain, bool hired)> favouring)
        {
            var sb = new StringBuilder();
            foreach (var (id, gain, hired) in favouring)
            {
                if (sb.Length > 0) sb.Append('\n');
                sb.Append(Fill("ADVISOR_DOCTRINE_FAVOR", "$NAME|H$ favors this doctrine:", ("NAME", Hoi4Characters.Name(id)))).Append('\n');
                sb.Append(hired ? Fill("ADVISOR_MASTERY_GAIN_ACTIVE", "- Grants $VALUE|+=%2$ £doctrine_mastery §HMastery§!", ("VALUE", gain))
                                : Fill("ADVISOR_MASTERY_GAIN_POTENTIAL", "- Will grant $VALUE|+=%2$ £doctrine_mastery §HMastery§! if assigned as Theorist", ("VALUE", gain)));
            }
            return sb.ToString();
        }
    }
}
