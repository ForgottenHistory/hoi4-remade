using System.Collections.Generic;
using System.Text;
using Hoi4.Modifiers;
using Hoi4.Politics;
using Hoi4.Scripts;
using UnityEngine;
using UnityEngine.UIElements;

namespace Hoi4.UI
{
    /// <summary>
    /// GAME: HOI4's law window (countrypoliticsview.gui's political_ideas_window), right of the political screen,
    /// opened by a law slot (conscription, trade, economy). Structure is Resources/Hoi4UI/LawWindow.uxml, look is
    /// LawWindowStyle.uss; Hoi4PoliticsPanel owns it.
    /// - Title: the slot's name ("Economy Law"), under it IDEA_WINDOW_SWITCH ("Replace Partial Mobilization?").
    /// - A row a law the country is shown (Hoi4Laws.IsShown: allowed and visible), in HOI4's order: picture, name,
    ///   cost and the slot's stats. The current law is lit (GFX_idea_entry_bg_3's second frame) and has no cost.
    /// - Cost: political power (Hoi4Laws.Cost), red when the country lacks it; a law it can't take now (available
    ///   false) gets the red cross before it, its number white, and its picture greyed out, as HOI4 draws them.
    /// - Stats (POLITICS_IDEA_STAT_*): conscription the recruitable population, trade the resources to market,
    ///   economy the factory energy consumption and the consumer goods, read from the law's modifiers.
    /// - Tooltip, as HOI4's: the name, what it grants (zeros too: "Resources to Market: 0%"), its rules, two empty
    ///   lines, the available trigger (only its top lines ticked) and the cost with the political power icon.
    ///   Prototype: Tools/prototypes/politics/render_law_tooltip.py
    /// - Clicking a law the country can take enacts it (ChangeLawCommand), as HOI4 does, without asking.
    /// - An optional slot (the industrial concern: LawInfo.Optional, Grid) shows HOI4's grid instead
    ///   (political_selectable_idea_entry_grid, two columns of 231 x 74, the advisor window's entry look): its held
    ///   idea first and lit (a click removes it, RemoveLawCommand), then those it can take now, then the rest; each
    ///   with its picture (grey when not available), name, trait and cost. Its subtitle is OFFICERS_SELECT_CUSTOM
    ///   ("Select Industrial Concern") while empty. The tooltip adds the research bonus and the traits' equipment
    ///   bonuses. Prototype: Tools/prototypes/politics/render_laws.py --slot industrial_concern
    /// - A spirit slot of the Officer Corps (LawInfo.Xp; countryofficercorpview.gui's spirit_window, opened by
    ///   Hoi4OfficerCorpsPanel) is that grid in a taller window with the branch's decoration and the slot's emblem
    ///   under the title: the spirits the country is shown, in HOI4's order, each with its picture, name and cost
    ///   in army, navy or air experience (gold when the country has it, red when not, white with the cross when
    ///   the spirit isn't available). A click takes it and closes the window; replacing the held one (never
    ///   removed) asks first (Hoi4ConfirmDialog, "Replace Idea"). Its tooltip adds
    ///   the custom lines, and the description under a dashed line.
    ///   Prototype: Tools/prototypes/officers/render_spirits.py
    /// The rows are rebuilt when what they show changes: the game day (political power, triggers), the country's
    /// laws (Hoi4Laws.Changed). Prototype: Tools/prototypes/politics/render_laws.py
    /// </summary>
    public sealed class Hoi4LawWindow
    {
        const string Dir = "gfx/interface/politics/";

        /// <summary>The figures a slot's rows show: (modifier, POLITICS_IDEA_STAT_* template, icon) in HOI4's order.</summary>
        static readonly Dictionary<string, (string modifier, string text, string icon)[]> Stats =
            new Dictionary<string, (string, string, string)[]>
            {
                ["mobilization_laws"] = new[] { ("conscription", "POLITICS_IDEA_STAT_RECRUITABLE", "stat_conscription") },
                ["trade_laws"] = new[] { ("min_export", "POLITICS_IDEA_STAT_TRADE", "stat_min_export") },
                ["economy"] = new[]
                {
                    ("factory_energy_consumption", "POLITICS_IDEA_STAT_ENERGY_CONSUMPTION", "stat_factory_energy_consumption"),
                    ("consumer_goods_expected_value", "POLITICS_IDEA_STAT_CONSUMER_GOODS", "stat_consumer_goods_expected_value"),
                },
            };

        /// <summary>A spirit slot's header: the branch (its decoration and experience), the decoration's width and
        /// the emblem's frame of GFX_officer_corp_spirit_icon_strip (the plaque's).</summary>
        public static readonly Dictionary<string, (string branch, int width, int frame)> Spirits =
            new Dictionary<string, (string, int, int)>
            {
                ["academy_spirit"] = ("army", 520, 1), ["army_spirit"] = ("army", 520, 10),
                ["division_command_spirit"] = ("army", 520, 4),
                ["naval_academy_spirit"] = ("navy", 508, 1), ["navy_spirit"] = ("navy", 508, 13),
                ["naval_command_spirit"] = ("navy", 508, 4),
                ["air_force_spirit"] = ("air", 500, 7), ["air_force_command_spirit"] = ("air", 500, 4),
            };
        static readonly string[] XpNames = { "army", "navy", "air" };
        static readonly string[] XpCostKeys = { "IDEA_COST_ARMY_XP", "IDEA_COST_NAVY_XP", "IDEA_COST_AIR_XP" };
        const string Officers = "gfx/interface/officers/";

        readonly VisualElement window, list, banner, emblem;
        readonly Label title, switchLabel;
        readonly ScrollView scroll;
        readonly StringBuilder key = new StringBuilder();
        string slot, shownKey;
        ushort country;
        bool lawsChanged;

        public bool IsOpen => slot != null;
        public string Slot => slot;

        public Hoi4LawWindow(VisualElement root, VisualTreeAsset tree)
        {
            window = tree.Instantiate().Q("law-window");
            Hoi4Sprites.Bind(window);
            root.Add(window);
            title = window.Q<Label>("law-title");
            switchLabel = window.Q<Label>("law-switch");
            scroll = window.Q<ScrollView>("law-scroll");
            list = window.Q("law-list");
            banner = window.Q("law-banner");
            emblem = window.Q("law-emblem");
            Hoi4Scrollbar.ApplyAll(window);
            window.Q("law-close").RegisterCallback<ClickEvent>(_ => Close());
            Hoi4Laws.Changed += c => { if (c == country) lawsChanged = true; };
        }

        public VisualElement Element => window;

        /// <summary>Show a slot's laws for the country (the same slot again closes it, like HOI4's slot buttons).</summary>
        public void Toggle(ushort forCountry, string forSlot)
        {
            if (slot == forSlot && country == forCountry) { Close(); return; }
            slot = forSlot;
            country = forCountry;
            shownKey = null;
            scroll.scrollOffset = Vector2.zero;
            window.style.display = DisplayStyle.Flex;
            Refresh();
        }

        public void Close()
        {
            slot = null;
            window.style.display = DisplayStyle.None;
        }

        /// <summary>Rebuild the rows when the day or the country's laws changed (the panel's refresh throttle).</summary>
        public void Refresh()
        {
            if (slot == null || !Hoi4Laws.IsReady) return;
            var time = Engine.ArchonEngine.Instance?.GameState?.Time;
            ulong day = time != null ? time.CurrentTick / 24 : 0;
            int current = Hoi4Laws.Current(country, slot);
            key.Clear().Append(country).Append('/').Append(slot).Append('/').Append(day).Append('/').Append(current);
            string k = key.ToString();
            if (k == shownKey && !lawsChanged) return;
            shownKey = k;
            lawsChanged = false;
            Build(current);
        }

        void Build(int current)
        {
            var cur = Hoi4Laws.Law(current);
            var laws = Hoi4Laws.LawsOf(slot);
            bool grid = laws.Count > 0 && Hoi4Laws.Law(laws[0]).Grid;
            bool spirit = laws.Count > 0 && Hoi4Laws.Law(laws[0]).Xp >= 0;
            title.text = spirit ? Hoi4Text.Get(slot).ToUpperInvariant() : Hoi4Text.Rich(Hoi4Text.Get(slot));
            window.EnableInClassList("spirit", spirit);
            if (spirit && Spirits.TryGetValue(slot, out var look))
            {
                // the decoration is centred on the window (HOI4 puts it a few pixels left of that)
                Hoi4Sprites.Apply(banner, $"{Officers}spirit_banner_{look.branch}.png");
                banner.style.width = look.width;
                banner.style.left = (500 - look.width) / 2 - 10;
                Hoi4Sprites.Apply(emblem, $"{Officers}spirit_icon_{look.frame}.png");
            }
            switchLabel.text = cur != null
                ? Hoi4Text.Rich(Hoi4Text.Format(Hoi4Text.Get("IDEA_WINDOW_SWITCH"), ("IDEA", Name(cur.Id, country))))
                : grid ? Hoi4Text.Rich(Hoi4Text.Format(Hoi4Text.Get("OFFICERS_SELECT_CUSTOM"), ("NAME", Hoi4Text.Get(slot))))
                : "";
            list.Clear();
            list.EnableInClassList("grid", grid);
            double pp = Hoi4PoliticalPower.Of(country).ToDouble();
            if (spirit)
            {
                // spirits stay in HOI4's order, the held one in its place
                foreach (int law in laws)
                    if (law == current || Hoi4Laws.IsShown(country, law))
                        list.Add(GridEntry(law, law == current,
                                           law == current || Hoi4Script.LawChoice(Hoi4Laws.Law(law).Id).IsAvailable(country),
                                           Hoi4Laws.Funds(country, law)));
                return;
            }
            if (!grid)
            {
                foreach (int law in laws)
                    if (law == current || Hoi4Laws.IsShown(country, law))
                        list.Add(Row(law, law == current, pp));
                return;
            }
            // the grid: the held one, those available, the rest
            if (current >= 0) list.Add(GridEntry(current, true, true, pp));
            var later = new List<int>();
            foreach (int law in laws)
            {
                if (law == current || !Hoi4Laws.IsShown(country, law)) continue;
                if (Hoi4Script.LawChoice(Hoi4Laws.Law(law).Id).IsAvailable(country)) list.Add(GridEntry(law, false, true, pp));
                else later.Add(law);
            }
            foreach (int law in later) list.Add(GridEntry(law, false, false, pp));
        }

        /// <summary>An idea's name as shown: its scripted localisation filled ([GetReichsWerkeName]).</summary>
        static string Name(string idea, ushort country) => Hoi4Loc.Fill(Hoi4Modifiers.IdeaName(idea), country);

        /// <summary>A grid entry (political_selectable_idea_entry_grid), drawn like the advisor window's: picture
        /// centred at (42, 38), name at (76, 10), its trait at (76, 28), the cost right-aligned in (80, 47, 142).</summary>
        VisualElement GridEntry(int law, bool isCurrent, bool available, double pp)
        {
            var info = Hoi4Laws.Law(law);
            double cost = Hoi4Laws.Cost(country, law);
            bool pickable = isCurrent ? Hoi4Laws.WhyNotRemove(country, law) == null : Hoi4Laws.CanChange(country, law);

            var e = new VisualElement { pickingMode = PickingMode.Position };
            e.AddToClassList("adv-entry");
            e.EnableInClassList("current", isCurrent);
            e.EnableInClassList("pickable", pickable);
            e.EnableInClassList("spirit", info.Xp >= 0);
            e.Add(Hoi4Sprites.Make("adv-entry-bg"));

            var icon = new VisualElement { pickingMode = PickingMode.Ignore };
            icon.AddToClassList("law-icon");
            string picture = Hoi4Modifiers.IdeaPicture(info.Id);
            var tex = picture == null ? null : available ? Hoi4UiAssets.Texture(picture, optional: true) : Hoi4UiAssets.Grey(picture);
            if (tex != null)
            {
                icon.style.backgroundImage = new StyleBackground(tex);
                icon.style.width = tex.width;
                icon.style.height = tex.height;
                icon.style.left = 42f - tex.width / 2f;
                icon.style.top = 38f - tex.height / 2f;
            }
            e.Add(icon);

            var name = new Label(Name(info.Id, country)) { pickingMode = PickingMode.Ignore };
            name.AddToClassList("hoi4-label");
            name.AddToClassList("adv-name");
            e.Add(name);
            var traits = Hoi4Modifiers.IdeaTraits(info.Id);
            var trait = new Label(traits.Count > 0 ? Hoi4Text.Rich(traits[0]) : "") { pickingMode = PickingMode.Ignore };
            trait.AddToClassList("hoi4-label");
            trait.AddToClassList("adv-trait");
            e.Add(trait);

            if (!isCurrent)
            {
                var costBox = Box("adv-cost");
                if (!available) costBox.Add(Hoi4Sprites.Make("adv-glyph", "adv-glyph-no"));
                if (info.Xp >= 0)
                {
                    var star = Hoi4Sprites.Make("adv-glyph", "adv-glyph-xp");
                    Hoi4Sprites.Apply(star, $"{Officers}xp_{XpNames[info.Xp]}.png");
                    costBox.Add(star);
                }
                else costBox.Add(Hoi4Sprites.Make("adv-glyph", "adv-glyph-pp"));
                var value = new Label(Hoi4Text.Rich(Hoi4Text.Format(Hoi4Text.Get("POLITICS_IDEA_COST_COMPACT"), ("VALUE", cost))))
                    { pickingMode = PickingMode.Ignore };
                value.AddToClassList("adv-value");
                value.EnableInClassList("short", available && pp < cost);
                value.EnableInClassList("afford", info.Xp >= 0 && available && pp >= cost);
                costBox.Add(value);
                e.Add(costBox);
            }

            ushort c = country;
            global::Utils.Tooltips.Set(e, () => Tooltip(c, law, isCurrent));
            if (pickable)
                e.RegisterCallback<ClickEvent>(evt =>
                {
                    var gs = Engine.ArchonEngine.Instance?.GameState;
                    if (gs == null) return;
                    if (info.Xp >= 0)
                    {
                        // a spirit: taken at once into an empty slot; replacing the held one asks first
                        // (POLITICS_REPLACE_IDEA_ARMY_XP_DESC). Either way the window closes, as HOI4's does.
                        void Take()
                        {
                            if (gs.TryExecuteCommand(new ChangeLawCommand { CountryId = c, Law = law }, out _)) Close();
                        }
                        var held = Hoi4Laws.Law(Hoi4Laws.Current(c, info.Slot));
                        if (held == null || Hoi4ConfirmDialog.Instance == null) { Take(); return; }
                        string text = Hoi4Text.Format(
                            Hoi4Text.Get("POLITICS_REPLACE_IDEA_" + XpNames[info.Xp].ToUpperInvariant() + "_XP_DESC"),
                            ("OLD_IDEA", Name(held.Id, c)), ("NEW_IDEA", Name(info.Id, c)), ("COST", Hoi4Laws.Cost(c, law)));
                        Hoi4ConfirmDialog.Instance.ShowMarkup(Hoi4Text.Get("POLITICS_REPLACE_IDEA_TILE"), text, Take);
                        return;
                    }
                    bool done = isCurrent
                        ? gs.TryExecuteCommand(new RemoveLawCommand { CountryId = c, Law = law }, out _)
                        : gs.TryExecuteCommand(new ChangeLawCommand { CountryId = c, Law = law }, out _);
                    if (done) lawsChanged = true;
                });
            return e;
        }

        VisualElement Row(int law, bool isCurrent, double pp)
        {
            var info = Hoi4Laws.Law(law);
            double cost = Hoi4Laws.Cost(country, law);
            bool available = isCurrent || Hoi4Script.LawChoice(info.Id).IsAvailable(country);
            bool pickable = !isCurrent && available && pp >= cost;

            var row = new VisualElement { pickingMode = PickingMode.Position };
            row.AddToClassList("law-row");
            row.EnableInClassList("current", isCurrent);
            row.EnableInClassList("pickable", pickable);
            row.Add(Hoi4Sprites.Make("law-row-bg"));

            var icon = new VisualElement { pickingMode = PickingMode.Ignore };
            icon.AddToClassList("law-icon");
            // a law the country can't take now: its picture in grey
            string picture = Hoi4Modifiers.IdeaPicture(info.Id);
            var tex = picture == null ? null : available ? Hoi4UiAssets.Texture(picture, optional: true) : Hoi4UiAssets.Grey(picture);
            if (tex != null)
            {
                icon.style.backgroundImage = new StyleBackground(tex);
                icon.style.width = tex.width;
                icon.style.height = tex.height;
                icon.style.left = 42f - tex.width / 2f;
                icon.style.top = 38f - tex.height / 2f;
            }
            row.Add(icon);

            var name = new Label(Hoi4Modifiers.IdeaName(info.Id)) { pickingMode = PickingMode.Ignore };
            name.AddToClassList("hoi4-label");
            name.AddToClassList("law-name");
            row.Add(name);

            if (!isCurrent)
            {
                var costBox = Box("law-cost");
                if (!available) costBox.Add(Hoi4Sprites.Make("law-glyph", "law-glyph-no"));
                costBox.Add(Hoi4Sprites.Make("law-glyph", "law-glyph-pp"));
                var value = Value(Hoi4Text.Rich(Hoi4Text.Format(Hoi4Text.Get("POLITICS_IDEA_COST_COMPACT"), ("VALUE", cost))));
                value.EnableInClassList("short", available && pp < cost);
                costBox.Add(value);
                row.Add(costBox);
            }

            if (Stats.TryGetValue(slot, out var stats))
            {
                var box = Box("law-stats");
                var mods = Hoi4Modifiers.IdeaModifiers(info.Id);
                foreach (var (modifier, text, iconName) in stats)
                {
                    double v = 0;
                    foreach (var (k, x) in mods) if (k == modifier) v += x;
                    var stat = new VisualElement { pickingMode = PickingMode.Ignore };
                    stat.AddToClassList("law-stat");
                    var glyph = new VisualElement { pickingMode = PickingMode.Ignore };
                    glyph.AddToClassList("law-glyph");
                    glyph.AddToClassList("law-glyph-stat");
                    Hoi4Sprites.Apply(glyph, Dir + iconName + ".png");
                    stat.Add(glyph);
                    stat.Add(Value(Hoi4Text.Rich(Hoi4Text.Format(Hoi4Text.Get(text), ("VALUE", v)).Trim())));
                    box.Add(stat);
                }
                row.Add(box);
            }

            ushort c = country;
            global::Utils.Tooltips.Set(row, () => Tooltip(c, law, isCurrent));
            if (pickable)
                row.RegisterCallback<ClickEvent>(evt =>
                {
                    var gs = Engine.ArchonEngine.Instance?.GameState;
                    if (gs != null && gs.TryExecuteCommand(new ChangeLawCommand { CountryId = c, Law = law }, out _))
                        lawsChanged = true;
                });
            return row;
        }

        /// <summary>A signed percentage: "+15%", with that many decimals ("-2.50%").</summary>
        static string Percent(double v, int decimals) =>
            (v >= 0 ? "+" : "") + (v * 100).ToString("F" + decimals, System.Globalization.CultureInfo.InvariantCulture) + "%";

        static VisualElement Box(string cls)
        {
            var e = new VisualElement { pickingMode = PickingMode.Ignore };
            e.AddToClassList(cls);
            return e;
        }

        static Label Value(string text)
        {
            var l = new Label(text) { pickingMode = PickingMode.Ignore };
            l.AddToClassList("law-value");
            return l;
        }

        /// <summary>HOI4's tooltip of a law: its name, what it grants a line each (research bonus and equipment
        /// bonuses too), its rules, then (for another law than the current one) the available trigger ticked line by
        /// line and the cost; for an optional slot's held idea the cost to remove.</summary>
        public static string Tooltip(ushort country, int law, bool isCurrent)
        {
            var info = Hoi4Laws.Law(law);
            if (info == null) return null;
            var sb = new StringBuilder();
            sb.Append(Hoi4Text.Yellow(Name(info.Id, country)));
            // HOI4 lists a law's modifiers even at zero (Closed Economy's "Resources to Market: 0%")
            string grants = Hoi4ModifierText.Lines(Hoi4Modifiers.IdeaModifiers(info.Id), "\n", zeros: true);
            if (grants.Length > 0) sb.Append('\n').Append(grants);
            // custom_modifier_tooltip: "Officers: 50% chance of +1 Attack on level up."
            foreach (string line in Hoi4Modifiers.IdeaCustom(info.Id)) sb.Append('\n').Append(Hoi4Loc.Fill(line, country));
            // research_bonus: "Industrial Research Speed: +15%"
            foreach (var (_, line, v) in Hoi4Modifiers.IdeaResearch(info.Id))
                sb.Append('\n').Append(line).Append(": §G").Append(Percent(v, 0)).Append("§!");
            // the traits' equipment bonuses: "Infantry Equipment:" then each stat indented, a lower cost green
            foreach (var (equipment, stats) in Hoi4Modifiers.IdeaEquipment(info.Id))
            {
                sb.Append('\n').Append(Hoi4Text.Yellow(equipment)).Append(':');
                foreach (var (stat, v) in stats)
                {
                    bool good = stat.Contains("Cost") ? v < 0 : v > 0;
                    sb.Append("\n   ").Append(stat.TrimEnd(':', ' ')).Append(":  ")
                      .Append(good ? "§G" : "§R").Append(Percent(v, 2)).Append("§!");
                }
            }
            var rules = Hoi4Modifiers.IdeaRules(info.Id);
            if (rules.Count > 0)
            {
                sb.Append('\n').Append(Hoi4Text.Get("EFFECT_SET_RULE").TrimEnd());
                foreach (var (rule, yes) in rules)
                    sb.Append('\n').Append(yes ? "£trigger_yes£" : "£trigger_no£").Append(rule);
            }
            if (isCurrent)
            {
                // POLITICS_IDEA_REMOVE_COST "Cost to remove (£pol_power ): 0"
                if (info.Xp >= 0) return Described(sb, info).ToString();   // a spirit is never removed
                if (info.Optional)
                    sb.Append("\n\n").Append(Hoi4Text.Format(Hoi4Text.Get("POLITICS_IDEA_REMOVE_COST"), ("VALUE", 0)));
                return sb.ToString();
            }
            // two empty lines, then the requirements: only the top lines ticked
            var tree = Hoi4Script.LawChoice(info.Id).AvailableTree;
            sb.Append("\n\n");
            if (Hoi4TriggerText.Any(tree))
            {
                string text = Hoi4TriggerText.Render(tree, country, topTicksOnly: true);
                if (!string.IsNullOrEmpty(text)) sb.Append('\n').Append(text);
            }
            // POLITICS_IDEA_COST: "Cost (£pol_power ): $VALUE|-0$"
            // a spirit's IDEA_COST_ARMY_XP: "Cost (£army_experience ): $VALUE|-0$", then its description
            sb.Append('\n').Append(Hoi4Text.Format(Hoi4Text.Get(info.Xp >= 0 ? XpCostKeys[info.Xp] : "POLITICS_IDEA_COST"),
                                                   ("VALUE", Hoi4Laws.Cost(country, law))));
            return info.Xp >= 0 ? Described(sb, info).ToString() : sb.ToString();
        }

        /// <summary>A spirit's tooltip ends with a dashed line and its description (shown once the pointer stays).</summary>
        static StringBuilder Described(StringBuilder sb, LawInfo info)
        {
            string desc = Hoi4Modifiers.IdeaDesc(info.Id);
            if (!string.IsNullOrEmpty(desc)) sb.Append('\n').Append(Hoi4Text.MoreLine).Append("§g").Append(desc).Append("§!");
            return sb;
        }
    }
}
