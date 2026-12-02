using System.Collections.Generic;
using System.Text;
using Hoi4.Characters;
using Hoi4.Modifiers;
using Hoi4.Politics;
using UnityEngine;
using UnityEngine.UIElements;

namespace Hoi4.UI
{
    /// <summary>
    /// GAME: HOI4's advisor window (command_character_view.gui's command_character_view_window), right of the
    /// political screen, opened by an advisor slot (political advisors, theorist, chiefs, high command). Structure is
    /// Resources/Hoi4UI/AdvisorWindow.uxml, look is AdvisorWindowStyle.uss; Hoi4PoliticsPanel owns it.
    /// - Title: the slot's name; under it OFFICERS_SELECT_CUSTOM ("Select Political Advisor"), or from a hired
    ///   advisor's slot IDEA_WINDOW_SWITCH ("Replace Hjalmar Schacht?").
    /// - Header: GFX_overview_top_strip_small (its frame by the slot's kind) and the filters, one per advisor category
    ///   among the entries (the trait's sprite: ADVISOR_CATEGORY_&lt;n&gt;), rightmost the first to appear in the list.
    ///   Click toggles one, Shift+Click enables only it, Ctrl+Click enables all; the keys 1, 2... act on them from the
    ///   left, with the same modifiers. A filter left with no entry is dropped and the choice kept per slot.
    /// - Entries, two columns (231 x 74): the hired advisor the window replaces first (lit; a click fires them), then
    ///   those the country can hire now (available), then the rest. Each: the small portrait (grey when not
    ///   available), the category badge, the name (cut with "..."), the trait's name, the cost: £pol_power and the
    ///   political power, red when the country lacks it, the red cross before it when not available.
    /// - Tooltip, as HOI4's: the name, what they grant, an empty line, the available trigger (only its top lines
    ///   ticked) and the cost; the hired one's: the name, what they grant and the cost to remove.
    /// - A click hires (HireAdvisorCommand, replacing the slot's advisor when opened from one) and closes the window.
    /// Rebuilt when what it shows changes: the day (political power, triggers), the country's advisors.
    /// Prototype: Tools/prototypes/politics/render_advisors.py
    /// </summary>
    public sealed class Hoi4AdvisorWindow
    {
        const string Dir = "gfx/interface/politics/";
        const string Portraits = "gfx/leaders/advisors/";

        readonly VisualElement window, list, header, filters;
        readonly Label title, switchLabel;
        readonly ScrollView scroll;
        readonly StringBuilder key = new StringBuilder();
        // per slot, the categories switched off
        readonly Dictionary<string, HashSet<int>> off = new Dictionary<string, HashSet<int>>();
        readonly List<int> shownCategories = new List<int>();     // filters from the left
        string slot, shownKey;
        int replace;                                               // the hired advisor the window replaces, 0: none
        string opener;                                             // the political screen slot that opened it
        ushort country;
        bool changed;

        public bool IsOpen => slot != null;
        public VisualElement Element => window;

        public Hoi4AdvisorWindow(VisualElement root, VisualTreeAsset tree)
        {
            window = tree.Instantiate().Q("adv-window");
            Hoi4Sprites.Bind(window);
            root.Add(window);
            title = window.Q<Label>("adv-title");
            switchLabel = window.Q<Label>("adv-switch");
            scroll = window.Q<ScrollView>("adv-scroll");
            list = window.Q("adv-list");
            header = window.Q("adv-header");
            filters = window.Q("adv-filters");
            Hoi4Scrollbar.ApplyAll(window);
            window.Q("adv-close").RegisterCallback<ClickEvent>(_ => Close());
            Hoi4Advisors.Changed += c => { if (c == country) changed = true; };
        }

        /// <summary>Show the slot's advisors for the country, in place of `hired` when the slot holds one (0: an
        /// empty slot). `from` names the political screen's slot clicked (several share a kind: three political
        /// advisors): the same one again closes it, another of the kind switches to it.</summary>
        public void Toggle(ushort forCountry, string forSlot, int hired, string from)
        {
            if (slot != null && opener == from && country == forCountry) { Close(); return; }
            opener = from;
            slot = forSlot;
            country = forCountry;
            replace = hired;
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

        /// <summary>The filters' keys (1, 2...), while the window is open: the panel's Update.</summary>
        public void HandleKeys()
        {
            if (slot == null) return;
            for (int i = 0; i < shownCategories.Count && i < 9; i++)
            {
                var k = KeyCode.Alpha1 + i;
                if (!global::Utils.KeyboardFocus.KeyDown(k)) continue;
                global::Utils.KeyboardFocus.Consume(k);
                Filter(shownCategories[i]);
            }
        }

        /// <summary>Rebuild when the day or the country's advisors changed (the panel's refresh throttle).</summary>
        public void Refresh()
        {
            if (slot == null || !Hoi4Advisors.IsReady) return;
            var time = Engine.ArchonEngine.Instance?.GameState?.Time;
            ulong day = time != null ? time.CurrentTick / 24 : 0;
            key.Clear().Append(country).Append('/').Append(slot).Append('/').Append(replace).Append('/').Append(day);
            string k = key.ToString();
            if (k == shownKey && !changed) return;
            shownKey = k;
            changed = false;
            // the advisor it replaces was fired elsewhere (an effect): it is an empty slot now
            if (replace != 0 && !Hoi4Characters.IsHired(replace, slot)) replace = 0;
            Build();
        }

        HashSet<int> Off()
        {
            if (!off.TryGetValue(slot, out var set)) off[slot] = set = new HashSet<int>();
            return set;
        }

        // Click toggles, Shift+Click only this, Ctrl+Click all (HOI4's FILTER_ACTION_*)
        void Filter(int category)
        {
            var set = Off();
            bool ctrl = Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl);
            bool shift = Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift);
            if (ctrl) set.Clear();
            else if (shift)
            {
                set.Clear();
                foreach (int c in shownCategories) if (c != category) set.Add(c);
            }
            else if (!set.Remove(category)) set.Add(category);
            Build();
        }

        void Build()
        {
            title.text = Hoi4Text.Rich(Hoi4Characters.SlotName(slot));
            switchLabel.text = Hoi4Text.Rich(replace != 0
                ? Hoi4Text.Format(Hoi4Text.Get("IDEA_WINDOW_SWITCH"), ("IDEA", Hoi4Characters.Name(replace)))
                : Hoi4Text.Format(Hoi4Text.Get("OFFICERS_SELECT_CUSTOM"), ("NAME", Hoi4Characters.SlotName(slot))));
            Hoi4Sprites.Apply(header, $"{Dir}advisor_header_{HeaderFrame(slot)}.png");

            // hired one first, then available, then the rest (each in the character order)
            var entries = new List<(int id, bool available)>();
            if (replace != 0) entries.Add((replace, true));
            var later = new List<int>();
            foreach (int id in Hoi4Advisors.Candidates(country, slot))
            {
                if (Hoi4Advisors.IsAvailable(country, id, slot)) entries.Add((id, true));
                else later.Add(id);
            }
            foreach (int id in later) entries.Add((id, false));

            // the filters: the categories in the order they first appear
            var order = new List<int>();
            foreach (var (id, _) in entries)
            {
                int cat = Hoi4Characters.AdvisorCategory(id, slot);
                if (cat > 0 && !order.Contains(cat)) order.Add(cat);
            }
            var set = Off();
            set.IntersectWith(order);
            filters.Clear();
            shownCategories.Clear();
            for (int i = order.Count - 1; i >= 0; i--) shownCategories.Add(order[i]);   // from the left
            foreach (int cat in order) filters.Add(FilterButton(cat, !set.Contains(cat)));

            list.Clear();
            double pp = Hoi4PoliticalPower.Of(country).ToDouble();
            foreach (var (id, available) in entries)
            {
                int cat = Hoi4Characters.AdvisorCategory(id, slot);
                if (cat > 0 && set.Contains(cat) && id != replace) continue;
                list.Add(Entry(id, available, id == replace, pp));
            }
        }

        /// <summary>GFX_overview_top_strip_small's frame: army, navy, air, political.</summary>
        static int HeaderFrame(string slot)
        {
            if (slot.Contains("navy")) return 1;
            if (slot.Contains("air")) return 2;
            if (slot.Contains("army") || slot == "high_command") return 0;
            return 3;
        }

        VisualElement FilterButton(int category, bool on)
        {
            var e = new VisualElement { pickingMode = PickingMode.Position };
            e.AddToClassList("adv-filter");
            e.EnableInClassList("on", on);
            e.Add(Hoi4Sprites.Make("adv-filter-bg"));
            e.Add(Hoi4Sprites.Make("adv-filter-paper"));
            var icon = new VisualElement { pickingMode = PickingMode.Ignore };
            icon.AddToClassList("adv-filter-icon");
            Hoi4Sprites.Apply(icon, $"{Dir}trait_{category}.png");
            e.Add(icon);
            int keyNumber = shownCategories.IndexOf(category) + 1;
            global::Utils.Tooltips.Set(e, () =>
            {
                bool now = !Off().Contains(category);
                var sb = new StringBuilder();
                sb.Append("§H").Append(Hoi4Text.Get($"ADVISOR_CATEGORY_{category}")).Append("§!\n\n");
                sb.Append(Hoi4Text.Get(now ? "FILTER_ACTION_DISABLE" : "FILTER_ACTION_ENABLE")).Append('\n');
                sb.Append(Hoi4Text.Get("FILTER_ACTION_SOLO")).Append('\n');
                sb.Append(Hoi4Text.Get("FILTER_ACTION_ENABLE_ALL"));
                if (keyNumber > 0 && keyNumber <= 9)
                    sb.Append("\n\n").Append(Hoi4Text.Format(Hoi4Text.Get("SHORTCUT"), ("KEY", $"§H{keyNumber}§!")));
                return sb.ToString();
            }, live: true);
            e.RegisterCallback<ClickEvent>(_ => Filter(category));
            return e;
        }

        VisualElement Entry(int id, bool available, bool isCurrent, double pp)
        {
            double cost = Hoi4Advisors.Cost(country, id, slot);
            bool pickable = isCurrent
                ? Hoi4Advisors.WhyNotFire(country, id, slot) == null
                : Hoi4Advisors.CanHire(country, id, slot, replace);

            var e = new VisualElement { pickingMode = PickingMode.Position };
            e.AddToClassList("adv-entry");
            e.EnableInClassList("current", isCurrent);
            e.EnableInClassList("pickable", pickable);
            e.Add(Hoi4Sprites.Make("adv-entry-bg"));

            var portrait = new VisualElement { pickingMode = PickingMode.Ignore };
            portrait.AddToClassList("adv-portrait");
            string file = Portraits + Hoi4Characters.Key(id) + ".png";
            var tex = available ? Hoi4UiAssets.Texture(file, optional: true) : Hoi4UiAssets.Grey(file);
            if (tex != null) portrait.style.backgroundImage = new StyleBackground(tex);
            e.Add(portrait);
            int cat = Hoi4Characters.AdvisorCategory(id, slot);
            if (cat > 0)
            {
                var badge = new VisualElement { pickingMode = PickingMode.Ignore };
                badge.AddToClassList("adv-badge");
                Hoi4Sprites.Apply(badge, $"{Dir}trait_{cat}.png");
                e.Add(badge);
            }

            var name = new Label(Hoi4Characters.Name(id)) { pickingMode = PickingMode.Ignore };
            name.AddToClassList("hoi4-label");
            name.AddToClassList("adv-name");
            e.Add(name);
            var role = Hoi4Characters.Advisor(id, slot);
            string trait = role?.Traits != null && role.Traits.Length > 0 ? role.Traits[0] : null;
            // HOI4's trait names break their lines with a written \n ("Army Organization\n(Expert)"): Rich makes it one
            var traitLabel = new Label(trait != null ? Hoi4Text.Rich(Hoi4Characters.TraitName(trait)) : "") { pickingMode = PickingMode.Ignore };
            traitLabel.AddToClassList("hoi4-label");
            traitLabel.AddToClassList("adv-trait");
            e.Add(traitLabel);

            if (!isCurrent)
            {
                var costBox = new VisualElement { pickingMode = PickingMode.Ignore };
                costBox.AddToClassList("adv-cost");
                if (!available) costBox.Add(Hoi4Sprites.Make("adv-glyph", "adv-glyph-no"));
                costBox.Add(Hoi4Sprites.Make("adv-glyph", "adv-glyph-pp"));
                var value = new Label(Hoi4Text.Rich(Hoi4Text.Format(Hoi4Text.Get("POLITICS_IDEA_COST_COMPACT"), ("VALUE", cost))))
                    { pickingMode = PickingMode.Ignore };
                value.AddToClassList("adv-value");
                value.EnableInClassList("short", available && pp < cost);
                costBox.Add(value);
                e.Add(costBox);
            }

            ushort c = country;
            string s = slot;
            int replacing = replace;
            global::Utils.Tooltips.Set(e, () => Tooltip(c, id, s, isCurrent));
            if (pickable)
                e.RegisterCallback<ClickEvent>(evt =>
                {
                    var gs = Engine.ArchonEngine.Instance?.GameState;
                    if (gs == null) return;
                    bool done = isCurrent
                        ? gs.TryExecuteCommand(new FireAdvisorCommand { CountryId = c, Character = id, Slot = s }, out _)
                        : gs.TryExecuteCommand(new HireAdvisorCommand { CountryId = c, Character = id, Slot = s, Replace = replacing }, out _);
                    if (done) Close();
                });
            return e;
        }

        /// <summary>HOI4's tooltip of an advisor: their name, what they grant a line each, then for one to hire an
        /// empty line, the available trigger ticked (top lines only) and the cost; for the hired one the cost to remove.</summary>
        public static string Tooltip(ushort country, int id, string slot, bool hired)
        {
            var role = Hoi4Characters.Advisor(id, slot);
            if (role == null) return null;
            var sb = new StringBuilder();
            sb.Append(Hoi4Text.Yellow(Hoi4Characters.Name(id)));
            string grants = Hoi4ModifierText.Lines(Hoi4Modifiers.IdeaModifiers(role.Token), "\n");
            if (grants.Length > 0) sb.Append('\n').Append(grants);
            if (hired)
            {
                // POLITICS_IDEA_REMOVE_COST "Cost to remove (£pol_power ): 0", or POLITICS_IDEA_NO_REMOVE
                if (Hoi4Advisors.WhyNotFire(country, id, slot) == null)
                    sb.Append("\n\n").Append(Hoi4Text.Format(Hoi4Text.Get("POLITICS_IDEA_REMOVE_COST"), ("VALUE", 0)));
                else sb.Append('\n').Append(Hoi4Text.Get("POLITICS_IDEA_NO_REMOVE").TrimEnd('\n'));
                return sb.ToString();
            }
            sb.Append('\n');
            var tree = Hoi4Advisors.AvailableTree(id, slot);
            if (Hoi4TriggerText.Any(tree))
            {
                string text = Hoi4TriggerText.Render(tree, country, topTicksOnly: true);
                if (!string.IsNullOrEmpty(text)) sb.Append('\n').Append(text);
            }
            sb.Append('\n').Append(Hoi4Text.Format(Hoi4Text.Get("POLITICS_IDEA_COST"), ("VALUE", Hoi4Advisors.Cost(country, id, slot))));
            return sb.ToString();
        }
    }
}
