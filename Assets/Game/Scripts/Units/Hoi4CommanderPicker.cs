using System.Collections.Generic;
using Hoi4.UI;
using UnityEngine;
using UnityEngine.UIElements;

namespace Hoi4.Units
{
    /// <summary>
    /// GAME: HOI4's commander picker (armyleaderwindow / armyleaderentry in interface/unitleaderwindow.gui), opened by
    /// the army header's portrait ("Click to assign"). One entry per land commander of the country:
    /// - an army takes any of them (a field marshal too); an army group only a field marshal: generals are greyed
    ///   out (the unavailable entry) but can be promoted;
    /// - the commander leading something has the striped (active) entry; "Show active" hides them when unticked;
    /// - clicking an entry assigns its commander (out of whatever they led) and closes the window; Unassign leaves
    ///   the army or group without one; Promote makes a general a field marshal (HOI4's 40 command power: there is
    ///   no command power yet, so it is free);
    /// - Details, the Officer Corps button and Show Field Officers open windows we don't have: shown, inactive;
    /// - the sort buttons sort by skill, advisor role, name, the four stats or capacity (again: the other way);
    ///   the search box filters by name.
    /// - Escape closes it first, before the screen under it (EscapeFirst reads it early and consumes the press).
    /// Prototype: Tools/prototypes/armies/render_leader_select.py. Look: Resources/Hoi4UI/CommanderPickerStyle.uss.
    /// </summary>
    public static class Hoi4CommanderPicker
    {
        const string Dir = "gfx/interface/leaderselect/";
        const int GeneralCapacity = 24;   // the divisions a general leads without penalty (HOI4's picker: 24)

        static VisualElement window, list, unassign;
        static TextField search;
        static Hoi4Army army;
        static Hoi4ArmyGroup group;
        static bool showActive = true;
        static string sortKey;            // null: HOI4's order (free, then active, then unavailable; by skill)
        static bool sortDown = true;
        static Vector2? placed;           // where the player dragged it

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void Reset()
        {
            window = list = unassign = null; search = null; army = null; group = null;
            showActive = true; sortKey = null; sortDown = true; placed = null;
        }

        public static bool IsOpen => window != null && window.parent != null;
        public static VisualElement Window => IsOpen ? window : null;

        /// <summary>Open the picker for an army or an army group (the other null), in the panel root.</summary>
        public static void Open(VisualElement root, Hoi4Army forArmy, Hoi4ArmyGroup forGroup)
        {
            Close();
            EscapeFirst.Ensure();
            army = forArmy;
            group = forGroup;
            Build(root);
            Hoi4Armies.Instance.Changed += Refresh;
            Refresh();
        }

        public static void Close()
        {
            if (Hoi4Armies.Instance != null) Hoi4Armies.Instance.Changed -= Refresh;
            window?.RemoveFromHierarchy();
            window = null;
            army = null;
            group = null;
        }

        /// <summary>Escape closes the picker before anything else reads it this frame (the political screen under it
        /// stays open until the next press). Spawned with the first Open, so only where the picker is used.</summary>
        [DefaultExecutionOrder(-1000)]
        sealed class EscapeFirst : MonoBehaviour
        {
            static EscapeFirst instance;

            public static void Ensure()
            {
                if (instance != null) return;
                var go = new GameObject("Hoi4CommanderPicker.Escape");
                DontDestroyOnLoad(go);
                instance = go.AddComponent<EscapeFirst>();
            }

            void Update()
            {
                // the search box has focus while typing: Escape still closes (not KeyboardFocus.KeyDown)
                if (!IsOpen || !Input.GetKeyDown(KeyCode.Escape) || global::Utils.KeyboardFocus.IsConsumed(KeyCode.Escape)) return;
                global::Utils.KeyboardFocus.Consume(KeyCode.Escape);
                Hoi4.UI.Hoi4Escape.Handled();
                Close();
            }
        }

        static ushort Owner => group != null ? group.Owner : army != null ? army.Owner : (ushort)0;

        static void Build(VisualElement root)
        {
            window = Part(root, "cp-window", null, pick: true);
            var style = Resources.Load<StyleSheet>("Hoi4UI/CommanderPickerStyle");
            if (style != null) window.styleSheets.Add(style);
            if (placed.HasValue) { window.style.left = placed.Value.x; window.style.top = placed.Value.y; }
            Part(window, "cp-bg", Dir + "window_0.png");
            var header = Part(window, "cp-drag", null, pick: true);
            Draggable(window, header);

            var title = new Label { pickingMode = PickingMode.Ignore, enableRichText = true };
            title.AddToClassList("cp-title");
            string unit = group != null ? Hoi4Text.Get("ARMY_GROUP_NAME_GENERIC").Replace("$N$", group.Number.ToString())
                : army.Name;
            title.text = Hoi4Text.Get("ASSIGN_LEADER_TITLE").Replace("$UNIT|Y$", $"<color=#ffcd3c>{unit}</color>");
            window.Add(title);

            Text(window, "cp-show-active", Hoi4Text.Get("SHOW_ACTIVE"));
            var check = Part(window, "cp-check hoi4-button", Dir + (showActive ? "checkbox_1.png" : "checkbox_0.png"), pick: true);
            check.RegisterCallback<ClickEvent>(evt =>
            {
                showActive = !showActive;
                Hoi4Sprites.Apply(check, Dir + (showActive ? "checkbox_1.png" : "checkbox_0.png"));
                Refresh();
            });
            var close = Part(window, "cp-close hoi4-button", Dir + "close_0.png", pick: true);
            close.RegisterCallback<ClickEvent>(evt => Close());

            SortButton("cp-sort-skill", "sort_skill", null, "skill");
            SortButton("cp-sort-advisor", "sort_advisor", null, "advisor");
            SortButton("cp-sort-name", "sort_text", Hoi4Text.Get("UNIT_LEADER_NAME_SORT"), "name");
            SortButton("cp-sort-attack", "sort_attack", null, "attack");
            SortButton("cp-sort-defense", "sort_defense", null, "defense");
            SortButton("cp-sort-planning", "sort_planning", null, "planning");
            SortButton("cp-sort-logistics", "sort_logistics", null, "logistics");
            SortButton("cp-sort-capacity", "sort_text", Hoi4Text.Get("UNIT_LEADER_CAPACITY_SORT"), "capacity");

            search = new TextField { value = "" };
            search.AddToClassList("cp-search");
            var hint = Text(window, "cp-search-hint", Hoi4Text.Get("UNIT_LEADER_SEARCH"));
            search.RegisterValueChangedCallback(evt =>
            {
                hint.style.display = string.IsNullOrEmpty(evt.newValue) ? DisplayStyle.Flex : DisplayStyle.None;
                Refresh();
            });
            search.RegisterCallback<FocusInEvent>(evt => hint.style.display = DisplayStyle.None);
            search.RegisterCallback<FocusOutEvent>(evt => hint.style.display = string.IsNullOrEmpty(search.value) ? DisplayStyle.Flex : DisplayStyle.None);
            window.Add(search);

            var scroll = new ScrollView(ScrollViewMode.Vertical) { horizontalScrollerVisibility = ScrollerVisibility.Hidden };
            scroll.AddToClassList("cp-list");
            window.Add(scroll);
            Hoi4Scrollbar.Apply(scroll);
            list = scroll.contentContainer;

            // Show Field Officers: the division commanders, which we don't have
            var officers = Part(window, "cp-officers cp-off", Dir + "field_officers_0.png");
            Text(officers, "cp-button-text", Hoi4Text.Get("UNIT_LEADER_NEW_LEADER_DIVC"));
            unassign = Part(window, "cp-unassign hoi4-button", Dir + "unassign_0.png", pick: true);
            Text(unassign, "cp-button-text", Hoi4Text.Get("UNASSIGN"));
            unassign.RegisterCallback<ClickEvent>(evt => { Assign(null); Close(); });
        }

        static void SortButton(string cls, string sprite, string text, string key)
        {
            var b = Part(window, "cp-sort hoi4-button " + cls, Dir + sprite + "_0.png", pick: true);
            if (text != null) Text(b, "cp-sort-text", text);
            b.userData = (sprite, key);
            b.RegisterCallback<ClickEvent>(evt =>
            {
                if (sortKey == key) sortDown = !sortDown;
                else { sortKey = key; sortDown = key != "name"; }
                Refresh();
            });
        }

        static void Refresh()
        {
            if (!IsOpen) return;
            var armies = Hoi4Armies.Instance;
            // the army or group is gone: nothing to pick for
            if ((army != null && armies.Get(army.Id) == null) || (group != null && armies.Group(group.Id) == null)) { Close(); return; }

            // the sort buttons show the sort (frame 1 up, 2 down)
            window.Query(className: "cp-sort").ForEach(b =>
            {
                var (sprite, key) = ((string, string))b.userData;
                Hoi4Sprites.Apply(b, Dir + sprite + "_" + (sortKey != key ? 0 : sortDown ? 2 : 1) + ".png");
            });

            ushort owner = Owner;
            string current = group != null ? group.Marshal : army.General;
            string query = search?.value?.Trim() ?? "";
            var rows = new List<(Hoi4Commander c, bool active, bool unavailable)>();
            foreach (var c in Hoi4Commanders.Of(owner))
            {
                if (c.Id != current && !Hoi4Commanders.Visible(owner, c)) continue;   // not there (yet) for the country
                bool active = armies.Leads(owner, c.Id);
                if (active && !showActive && c.Id != current) continue;
                if (query.Length > 0 && c.Name.IndexOf(query, System.StringComparison.OrdinalIgnoreCase) < 0) continue;
                rows.Add((c, active, group != null && !armies.IsFieldMarshal(owner, c)));
            }
            rows.Sort((a, b) =>
            {
                // HOI4: the ones that can lead this above the greyed-out ones; within each, the chosen sort (an
                // assigned commander sorts with the rest), else the free ones first, then by skill
                int band = a.unavailable.CompareTo(b.unavailable);
                if (band != 0) return band;
                if (sortKey == null)
                {
                    int act = a.active.CompareTo(b.active);
                    return act != 0 ? act : b.c.Skill.CompareTo(a.c.Skill);
                }
                int k = Compare(a.c, b.c, owner);
                if (sortDown) k = -k;
                return k != 0 ? k : string.Compare(a.c.Name, b.c.Name, System.StringComparison.OrdinalIgnoreCase);
            });

            list.Clear();
            foreach (var r in rows) list.Add(Entry(r.c, r.active, r.unavailable, owner));
            // Unassign: only with a commander to take away
            bool any = current != null;
            unassign.EnableInClassList("cp-off", !any);
            unassign.EnableInClassList("hoi4-button", any);
            unassign.pickingMode = any ? PickingMode.Position : PickingMode.Ignore;
        }

        static int Compare(Hoi4Commander a, Hoi4Commander b, ushort owner)
        {
            switch (sortKey)
            {
                case "name": return string.Compare(b.Name, a.Name, System.StringComparison.OrdinalIgnoreCase);
                case "advisor": return (a.AdvisorSlot != null).CompareTo(b.AdvisorSlot != null);
                case "attack": return E(a, a.Attack).CompareTo(E(b, b.Attack));
                case "defense": return E(a, a.Defense).CompareTo(E(b, b.Defense));
                case "planning": return E(a, a.Planning).CompareTo(E(b, b.Planning));
                case "logistics": return E(a, a.Logistics).CompareTo(E(b, b.Logistics));
                case "capacity": return Capacity(a, owner).CompareTo(Capacity(b, owner));
                default: return E(a, a.Skill).CompareTo(E(b, b.Skill));
            }
        }

        static int E(Hoi4Commander c, int value) => Hoi4Armies.Instance.Effective(Owner, c, value);

        static int Capacity(Hoi4Commander c, ushort owner) =>
            group == null ? GeneralCapacity : Hoi4Armies.Instance.IsFieldMarshal(owner, c) ? Hoi4Armies.GroupArmiesCap : 0;

        static VisualElement Entry(Hoi4Commander c, bool active, bool unavailable, ushort owner)
        {
            string kind = "entry" + (unavailable ? "_unavailable" : "") + (active ? "_active" : "");
            var e = Part(null, "cp-entry", Dir + kind + "_0.png", pick: true);
            if (unavailable) e.AddToClassList("cp-unavailable");

            Text(e, "cp-skill cp-outlined", E(c, c.Skill).ToString());
            int frame = AdvisorFrame(c);
            if (frame >= 0)
            {
                Part(e, "cp-paper", Dir + "paper_0.png");
                Part(e, "cp-advisor", Dir + $"advisor_{frame}.png");
            }
            else Part(e, "cp-officer-corps", Dir + "officer_corps_0.png", pick: true)   // Officer Corps: not built, inactive
                .RegisterCallback<ClickEvent>(evt => evt.StopPropagation());

            var portrait = Part(e, "cp-portrait");
            var tex = unavailable ? Hoi4UiAssets.Grey(c.Portrait) : Hoi4UiAssets.Texture(c.Portrait, optional: true);
            if (tex != null) portrait.style.backgroundImage = new StyleBackground(tex);
            Part(e, "cp-clip", Dir + "clip_0.png");

            bool marshal = Hoi4Armies.Instance.IsFieldMarshal(owner, c);
            Text(e, "cp-rank cp-type", Hoi4Text.Get(marshal ? "rank4" : "rank3"));
            Text(e, "cp-name cp-type", c.Name);
            float x = 126f;
            var traits = new List<string>(c.Traits);
            if (Hoi4Armies.Instance.RecentlyPromoted(owner, c)) traits.Add("recently_promoted");
            foreach (string t in traits)
            {
                string path = $"gfx/interface/traits/{t}.png";
                var icon = unavailable ? Hoi4UiAssets.Grey(path) : Hoi4UiAssets.Texture(path, optional: true);
                if (icon == null) continue;
                var ti = Part(e, "cp-trait");
                ti.style.backgroundImage = new StyleBackground(icon);
                ti.style.left = x;
                x += 24f;
            }
            Stat(e, "attack", 310, 11, 308, E(c, c.Attack), unavailable);
            Stat(e, "defense", 337, 10, 335, E(c, c.Defense), unavailable);
            Stat(e, "planning", 364, 11, 362, E(c, c.Planning), unavailable);
            Stat(e, "logistics", 390, 11, 388, E(c, c.Logistics), unavailable);
            int capacity = Capacity(c, owner);
            if (capacity > 0) Text(e, "cp-capacity cp-outlined", capacity.ToString());

            // Details: HOI4's commander window, not built: shown, inactive
            var details = Part(e, "cp-details", Dir + "button_0.png", pick: true);
            details.RegisterCallback<ClickEvent>(evt => evt.StopPropagation());
            Text(details, "cp-button-text", Hoi4Text.Get("UNIT_LEADER_TRAITS"));
            if (!marshal)
            {
                // HOI4: the button says Promote, its tooltip the cost ("Promote 40.00"); without the command power
                // it is greyed out and the tooltip says so instead: "Unable to promote.", a rule, "Need 39.71 more CP."
                var cp = Hoi4.Modifiers.Hoi4CommandPower.Of(owner);
                var cost = Hoi4.Modifiers.Hoi4CommandPower.PromoteCost;
                bool afford = cp >= cost;
                var promote = Part(e, "cp-promote hoi4-button", Dir + "button_0.png", pick: true);
                Text(promote, "cp-button-text", Hoi4Text.Get("UNIT_LEADER_PROMOTE"));
                if (afford)
                    promote.tooltip = Hoi4Text.Format(Hoi4Text.Get("UNIT_LEADER_PROMOTE_WITH_COST"), ("CP", cost.ToDouble()));
                else
                {
                    promote.AddToClassList("disabled");
                    promote.tooltip = Hoi4Text.Get("UNIT_LEADER_PROMOTE_BLOCKED") + "\n--------------\n"
                        + Hoi4Text.Format(Hoi4Text.Get("UNIT_LEADER_PROMOTE_NEED_CP"), ("CP", (cost - cp).ToDouble()));
                }
                promote.RegisterCallback<ClickEvent>(evt =>
                {
                    evt.StopPropagation();
                    if (afford) AskPromote(owner, c);
                });
            }
            if (!unavailable)
            {
                e.AddToClassList("cp-pickable");
                e.RegisterCallback<ClickEvent>(evt => { Assign(c.Id); Close(); });
            }
            return e;
        }

        /// <summary>HOI4's Promote Leader popup (unit_l_english UNIT_LEADER_PROMOTE_POPUP_*): the skill level lost
        /// for a while, Recently Promoted for 100 days, and its cost (40 command power).</summary>
        static void AskPromote(ushort owner, Hoi4Commander c)
        {
            var dialog = Hoi4ConfirmDialog.Instance;
            var run = new System.Action(() => Engine.ArchonEngine.Instance.GameState.TryExecuteCommand(
                new PromoteCommanderCommand { CountryId = owner, CommanderId = c.Id }, out _));
            if (dialog == null) { run(); return; }
            string desc = Hoi4Text.Rich(Hoi4Text.Get("UNIT_LEADER_PROMOTE_POPUP_DESC").Replace("$LEADER$", c.Name));
            string gains = Hoi4Text.Rich(Hoi4Text.Get("EFFECT_ADD_UNIT_LEADER_TRAIT_WITH_DURATION")
                .Replace("$TRAITNAME|H$", "§Y" + Hoi4Text.Get("recently_promoted") + "§!")
                .Replace("$NUMDAYS|H$", "§Y" + Hoi4Armies.RecentlyPromotedDays + "§!")
                .Replace("$TRAITMODIFIER$", "").Replace("\\n", "").Replace("\n", "").Trim());
            string cost = Hoi4Text.Rich(Hoi4Text.Format(Hoi4Text.Get("UNIT_LEADER_PROMOTE_POPUP_DESC_COST"),
                ("CP", Hoi4.Modifiers.Hoi4CommandPower.PromoteCost.ToDouble())));
            dialog.Show(Hoi4Text.Get("UNIT_LEADER_PROMOTE_POPUP_TITLE"), $"<align=center>{desc}\n\n{cost}\n\n{gains}</align>", run);
        }

        static void Stat(VisualElement e, string stat, float ix, float iy, float tx, int value, bool grey)
        {
            string path = $"gfx/interface/armies/stat_{stat}.png";
            var icon = Part(e, "cp-stat-icon");
            var tex = grey ? Hoi4UiAssets.Grey(path) : Hoi4UiAssets.Texture(path, optional: true);
            if (tex != null) icon.style.backgroundImage = new StyleBackground(tex);
            icon.style.left = ix;
            icon.style.top = iy;
            var v = Text(e, "cp-stat", value.ToString());
            v.style.left = tx;
        }

        /// <summary>The advisor role's icon: GFX_idea_traits_strip's frame (converter's ADVISOR_ICON_FRAMES), -1 none.</summary>
        static int AdvisorFrame(Hoi4Commander c)
        {
            switch (c.AdvisorSlot)
            {
                case null: return -1;
                case "theorist": return 13;
                case "political_advisor": return 12;
                case "navy_chief": return 2;
                case "air_chief": return 0;
                case "high_command": return c.AdvisorLedger == "navy" ? 2 : c.AdvisorLedger == "air" ? 0 : 4;
                default: return 4;
            }
        }

        static void Assign(string commanderId)
        {
            Engine.ArchonEngine.Instance.GameState.TryExecuteCommand(new AssignCommanderCommand
            {
                CountryId = Owner, ArmyId = army?.Id ?? 0, GroupId = group?.Id ?? 0, CommanderId = commanderId,
            }, out _);
        }

        static VisualElement Part(VisualElement parent, string classes, string sprite = null, bool pick = false)
        {
            var e = new VisualElement { pickingMode = pick ? PickingMode.Position : PickingMode.Ignore };
            foreach (var c in classes.Split(' ')) if (c.Length > 0) e.AddToClassList(c);
            if (sprite != null) Hoi4Sprites.Apply(e, sprite);
            parent?.Add(e);
            return e;
        }

        static Label Text(VisualElement parent, string classes, string text)
        {
            var l = new Label(text) { pickingMode = PickingMode.Ignore };
            foreach (var c in classes.Split(' ')) if (c.Length > 0) l.AddToClassList(c);
            parent.Add(l);
            return l;
        }

        /// <summary>Dragging the title strip moves the window (moveable = yes); it stays there for the session.</summary>
        static void Draggable(VisualElement win, VisualElement handle)
        {
            bool dragging = false;
            Vector2 start = default, from = default;
            handle.RegisterCallback<PointerDownEvent>(e =>
            {
                if (e.button != 0) return;
                dragging = true;
                start = e.position;
                from = new Vector2(win.resolvedStyle.left, win.resolvedStyle.top);
                handle.CapturePointer(e.pointerId);
            });
            handle.RegisterCallback<PointerMoveEvent>(e =>
            {
                if (!dragging) return;
                var at = from + ((Vector2)e.position - start);
                win.style.left = at.x;
                win.style.top = at.y;
                placed = at;
            });
            handle.RegisterCallback<PointerUpEvent>(e =>
            {
                dragging = false;
                handle.ReleasePointer(e.pointerId);
            });
        }
    }
}
