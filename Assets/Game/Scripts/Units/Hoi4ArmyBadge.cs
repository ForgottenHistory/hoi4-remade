using System.Collections.Generic;
using Hoi4.UI;
using UnityEngine;
using UnityEngine.UIElements;

namespace Hoi4.Units
{
    /// <summary>
    /// GAME: HOI4's army header over the selected divisions (army_badge_view in interface/unitview.gui), shown by
    /// Hoi4DivisionPanel when the selected divisions are one army's, or every division of one army group. It has
    /// the army's shield in its colour (an army group's laurel shield with its number of armies), the name, the count
    /// box (divisions; an army group's armies/5), the close button (clears the selection), the leader (an army group's
    /// field marshal with rank, name, skill and attack / defense / planning / logistics; an army has no general yet:
    /// "Click to assign" and "No Commander"), the organisation and strength bars and the division types.
    /// Positions are the gui's, in HOI4 pixels. Prototype: Tools/prototypes/armies/render_army_badge.py
    /// </summary>
    public static class Hoi4ArmyBadge
    {
        const string Dir = "gfx/interface/armies/";
        // GFX_army_bg is solid down to 105; the list window's frame starts 5 transparent rows down: no gap
        public const float Height = 100f;

        /// <summary>The army group whose card was clicked last (0: an army's card, or none): a group of one army
        /// selects the same divisions as that army, and the card clicked says which header to show.</summary>
        public static int ClickedGroup;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void Reset() => ClickedGroup = 0;

        /// <summary>The army (or army group) the selection is, if it is one: the selected divisions all in one
        /// army, or all the divisions of one army group's armies and nothing else.</summary>
        public static bool Of(Hoi4UnitSelection selection, out Hoi4Army army, out Hoi4ArmyGroup group)
        {
            army = null;
            group = null;
            var armies = Hoi4Armies.Instance;
            var selected = selection.Selected;
            if (armies == null || selected.Count == 0) return false;
            var clicked = ClickedGroup != 0 ? armies.Group(ClickedGroup) : null;
            if (clicked != null)
            {
                var all = new HashSet<ushort>(armies.UnitsOf(clicked));
                bool inside = true;
                foreach (ushort u in selected) if (!all.Contains(u)) { inside = false; break; }
                if (inside) { group = clicked; return true; }   // all of it, or the part picked in its list
            }
            var first = armies.ArmyOf(selected[0]);
            if (first == null) return false;
            bool oneArmy = true;
            foreach (ushort u in selected) if (armies.ArmyOf(u) != first) { oneArmy = false; break; }
            if (oneArmy) { army = first; return true; }
            var g = armies.GroupOf(first.Id);
            if (g == null) return false;
            if (!Same(armies.UnitsOf(g), selection)) return false;
            group = g;
            return true;
        }

        static bool Same(List<ushort> units, Hoi4UnitSelection selection)
        {
            if (units.Count == 0 || units.Count != selection.Selected.Count) return false;
            foreach (ushort u in units) if (!selection.IsSelected(u)) return false;
            return true;
        }

        /// <summary>Fill the header (an element of class army-badge) for the army or group.</summary>
        public static void Show(VisualElement badge, Hoi4Army army, Hoi4ArmyGroup group, Hoi4UnitSelection selection)
        {
            badge.Clear();
            var armies = Hoi4Armies.Instance;
            bool isGroup = group != null;
            // army_color_button (405, 10): GFX_group_marker3 in the army's or army group's colour, behind the header,
            // its edge sticking out on the right
            var tab = Part(badge, "ab-colour", Dir + "colour_tab.png");
            tab.style.unityBackgroundImageTintColor = isGroup ? Hoi4Armies.GroupColor(group, 0.7f) : Hoi4Armies.ColorOf(army.Id, 0.7f);
            Part(badge, "ab-bg", Dir + (isGroup ? "badge_group_bg.png" : "badge_army_bg.png"));

            if (isGroup)
            {
                Part(badge, "ab-group-shield", Dir + "group_shield.png").style.unityBackgroundImageTintColor = Hoi4Armies.GroupColor(group, 0.85f);
                Text(badge, "ab-shield-text ab-group-shield-text", group.Armies.Count.ToString());
                Part(badge, "ab-group-count-bg", Dir + "badge_group_count.png");
                Text(badge, "ab-count", group.Armies.Count.ToString());
                string name = Hoi4Text.Get("ARMY_GROUP_NAME_GENERIC");
                Text(badge, "ab-name", name == "ARMY_GROUP_NAME_GENERIC" ? $"Army Group {group.Number}" : name.Replace("$N$", group.Number.ToString()));
            }
            else
            {
                var shield = Part(badge, "ab-shield", Dir + "shield.png");
                shield.style.unityBackgroundImageTintColor = Hoi4Armies.ColorOf(army.Id, 0.95f);
                Text(badge, "ab-shield-text", army.Units.Count.ToString());
                Part(badge, "ab-count-bg", Dir + "badge_count.png");
                Text(badge, "ab-count", army.Units.Count.ToString());
                Text(badge, "ab-name", army.Name);
            }
            // the unassign button: a group's disbands it (its armies stay); an army's takes it out of its group
            var outOf = isGroup ? group : Hoi4Armies.Instance.GroupOf(army.Id);
            if (outOf != null && outOf.Owner == Hoi4Armies.Player)
            {
                var unassign = Part(badge, "ab-unassign", "gfx/interface/unitpanel/btn_unassign.png", pick: true);
                unassign.AddToClassList("hoi4-button");
                unassign.tooltip = isGroup ? "Disband the army group" : "Unassign the army from its army group";
                ushort owner = outOf.Owner;
                int groupId = outOf.Id, armyId = isGroup ? 0 : army.Id;
                unassign.RegisterCallback<ClickEvent>(evt =>
                {
                    var gs = Engine.ArchonEngine.Instance.GameState;
                    if (armyId == 0) gs.TryExecuteCommand(new DisbandArmyGroupCommand { CountryId = owner, GroupId = groupId }, out _);
                    else gs.TryExecuteCommand(new RemoveFromArmyGroupCommand { CountryId = owner, ArmyId = armyId }, out _);
                });
            }
            var close = Part(badge, "ab-close", Dir + "badge_close.png", pick: true);
            close.AddToClassList("hoi4-button");
            close.RegisterCallback<ClickEvent>(_ => selection.Clear());

            // the leader: an army group's field marshal, an army's general; the portrait opens the commander picker
            ushort leaderOwner = isGroup ? group.Owner : army.Owner;
            var leader = Hoi4Commanders.Get(leaderOwner, isGroup ? group.Marshal : army.General);
            var portrait = Part(badge, "ab-portrait", pick: leaderOwner == Hoi4Armies.Player);
            if (leaderOwner == Hoi4Armies.Player)
            {
                portrait.AddToClassList("hoi4-button");
                var forArmy = isGroup ? null : army;
                var forGroup = group;
                portrait.RegisterCallback<ClickEvent>(evt => Hoi4CommanderPicker.Open(badge.parent, forArmy, isGroup ? forGroup : null));
            }
            var tex = Hoi4UiAssets.Texture(leader != null ? leader.Portrait : "gfx/leaders/army/unknown.png", optional: true);
            if (tex != null) portrait.style.backgroundImage = new StyleBackground(tex);
            Part(badge, "ab-portrait-frame", Dir + (isGroup ? "badge_group_frame.png" : "badge_frame.png"));
            if (leader == null)
            {
                Text(badge, "ab-assign", Hoi4Text.Get("CLICK_TO_ASSIGN"));
                Text(badge, "ab-no-leader", "No Commander");
            }
            else
            {
                string ink = isGroup ? "ab-ink" : null;
                Text(badge, "ab-rank " + ink, Hoi4Text.Get(armies.IsFieldMarshal(leaderOwner, leader) ? "rank4" : "rank3"));
                Text(badge, "ab-leader " + ink, leader.Name);
                Part(badge, "ab-skill-bg", Dir + "skill_bg.png");
                Text(badge, "ab-skill", armies.Effective(leaderOwner, leader, leader.Skill).ToString());
                Stat(badge, "attack", 219, 39, armies.Effective(leaderOwner, leader, leader.Attack), ink);
                Stat(badge, "defense", 237, 38, armies.Effective(leaderOwner, leader, leader.Defense), ink);
                Stat(badge, "planning", 255, 39, armies.Effective(leaderOwner, leader, leader.Planning), ink);
                Stat(badge, "logistics", 272, 39, armies.Effective(leaderOwner, leader, leader.Logistics), ink);
            }

            // organisation and strength (the averages), then the division types
            var units = isGroup ? armies.UnitsOf(group) : army.Units;
            float org = 0f, str = 0f;
            int n = 0;
            var types = new SortedDictionary<string, List<ushort>>();
            foreach (ushort u in units)
            {
                var d = Hoi4Divisions.Instance?.Get(u);
                if (d == null) continue;
                n++;
                if (d.MaxOrganisation.ToFloat() > 0) org += d.Organisation.ToFloat() / d.MaxOrganisation.ToFloat();
                if (d.MaxStrength.ToFloat() > 0) str += d.Strength.ToFloat() / d.MaxStrength.ToFloat();
                string t = d.MainType ?? "infantry";
                if (!types.TryGetValue(t, out var ofType)) types[t] = ofType = new List<ushort>();
                ofType.Add(u);
            }
            Part(badge, "ab-bars-frame", "gfx/interface/unitpanel/badge_bars_frame.png");
            Bar(badge, "ab-bar-org", "bar_org", n > 0 ? org / n : 0f);
            Bar(badge, "ab-bar-str", "bar_str", n > 0 ? str / n : 0f);
            // divisions_summary: one button per division type; it selects that type's divisions (the list stays) and
            // is lit, with the selection marker under its count, while all of them are selected
            float x = 84f;
            foreach (var kv in types)
            {
                var ofType = kv.Value;
                bool all = true;
                foreach (ushort u in ofType) if (!selection.IsSelected(u)) { all = false; break; }
                var item = Part(badge, "ab-type", pick: true);
                item.style.left = x;
                // the green icon when all are selected, else its grey copy
                string folder = all ? "icons" : "icons_grey";
                string path = $"gfx/interface/unitpanel/{folder}/{kv.Key}.png";
                if (Hoi4UiAssets.Texture(path, optional: true) == null) path = $"gfx/interface/unitpanel/{folder}/infantry.png";
                Part(item, "ab-type-icon", path);
                var count = Text(item, "ab-type-count", ofType.Count.ToString());
                if (!all) count.AddToClassList("ab-type-count-off");
                if (all) Part(item, "ab-type-selected", Dir + "type_selected.png");
                item.RegisterCallback<ClickEvent>(evt => selection.SelectSubset(ofType));
                x += 31f;
            }
        }

        static void Stat(VisualElement badge, string stat, float x, float y, int value, string ink)
        {
            var icon = Part(badge, "ab-stat-icon", Dir + $"stat_{stat}.png");
            icon.style.left = x;
            icon.style.top = y;
            var t = Text(badge, "ab-stat " + ink, value.ToString());
            t.style.left = x - 2f;
        }

        /// <summary>HOI4's army_badge bar: its track (army_badge_bar_bg) with the division list's fill over it,
        /// upright, filling upwards.</summary>
        static void Bar(VisualElement badge, string cls, string fill, float share)
        {
            var back = Part(badge, "ab-bar " + cls, "gfx/interface/unitpanel/badge_bar_bg_v.png");
            var front = new VisualElement { pickingMode = PickingMode.Ignore };
            front.AddToClassList("ab-bar-fill");
            Hoi4Sprites.Apply(front, $"gfx/interface/unitpanel/{fill}_v.png");
            front.style.height = 28f * Mathf.Clamp01(share);
            back.Add(front);
        }

        static VisualElement Part(VisualElement parent, string classes, string sprite = null, bool pick = false)
        {
            var e = new VisualElement { pickingMode = pick ? PickingMode.Position : PickingMode.Ignore };
            foreach (var c in classes.Split(' ')) if (c.Length > 0) e.AddToClassList(c);
            if (sprite != null) Hoi4Sprites.Apply(e, sprite);
            parent.Add(e);
            return e;
        }

        static Label Text(VisualElement parent, string classes, string text)
        {
            var l = new Label(text) { pickingMode = PickingMode.Ignore };
            l.AddToClassList("hoi4-label");
            foreach (var c in classes.Split(' ')) if (c.Length > 0) l.AddToClassList(c);
            parent.Add(l);
            return l;
        }
    }
}
