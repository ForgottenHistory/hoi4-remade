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

        readonly VisualElement window, list;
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
            title.text = Hoi4Text.Rich(Hoi4Text.Get(slot));
            var cur = Hoi4Laws.Law(current);
            switchLabel.text = cur != null
                ? Hoi4Text.Rich(Hoi4Text.Format(Hoi4Text.Get("IDEA_WINDOW_SWITCH"), ("IDEA", Hoi4Modifiers.IdeaName(cur.Id))))
                : "";
            list.Clear();
            double pp = Hoi4PoliticalPower.Of(country).ToDouble();
            foreach (int law in Hoi4Laws.LawsOf(slot))
                if (law == current || Hoi4Laws.IsShown(country, law))
                    list.Add(Row(law, law == current, pp));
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

        /// <summary>HOI4's tooltip of a law: its name, what it grants a line each, its rules, then (for another law
        /// than the current one) the available trigger ticked line by line and the cost.</summary>
        static string Tooltip(ushort country, int law, bool isCurrent)
        {
            var info = Hoi4Laws.Law(law);
            if (info == null) return null;
            var sb = new StringBuilder();
            sb.Append(Hoi4Text.Yellow(Hoi4Modifiers.IdeaName(info.Id)));
            // HOI4 lists a law's modifiers even at zero (Closed Economy's "Resources to Market: 0%")
            string grants = Hoi4ModifierText.Lines(Hoi4Modifiers.IdeaModifiers(info.Id), "\n", zeros: true);
            if (grants.Length > 0) sb.Append('\n').Append(grants);
            var rules = Hoi4Modifiers.IdeaRules(info.Id);
            if (rules.Count > 0)
            {
                sb.Append('\n').Append(Hoi4Text.Get("EFFECT_SET_RULE").TrimEnd());
                foreach (var (rule, yes) in rules)
                    sb.Append('\n').Append(yes ? "£trigger_yes£" : "£trigger_no£").Append(rule);
            }
            if (isCurrent) return sb.ToString();
            // two empty lines, then the requirements: only the top lines ticked
            var tree = Hoi4Script.LawChoice(info.Id).AvailableTree;
            sb.Append("\n\n");
            if (Hoi4TriggerText.Any(tree))
            {
                string text = Hoi4TriggerText.Render(tree, country, topTicksOnly: true);
                if (!string.IsNullOrEmpty(text)) sb.Append('\n').Append(text);
            }
            // POLITICS_IDEA_COST: "Cost (£pol_power ): $VALUE|-0$"
            sb.Append('\n').Append(Hoi4Text.Format(Hoi4Text.Get("POLITICS_IDEA_COST"), ("VALUE", Hoi4Laws.Cost(country, law))));
            return sb.ToString();
        }
    }
}
