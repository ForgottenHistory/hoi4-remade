using System.Collections.Generic;
using Core.Localization;
using Hoi4.UI;
using UnityEngine;
using UnityEngine.UIElements;

namespace Hoi4.Units
{
    /// <summary>
    /// GAME: stateless presentation logic for the division list. Fills the elements of DivisionPanel.uxml
    /// (structure and look live in the UXML/USS, not here).
    /// </summary>
    public static class Hoi4DivisionPresenter
    {
        const string Dir = "gfx/interface/unitpanel/";
        const int MaxCards = 60;
        const int CardHeight = 33;
        const int VisibleCards = 10;
        const int ListTop = 61;
        const int FooterHeight = 54;

        /// <summary>Fill the panel for the current selection. False when nothing is selected.</summary>
        public static bool Show(VisualElement panel, Core.GameState gameState, Hoi4UnitSelection selection, Hoi4Divisions divisions)
        {
            if (selection == null || divisions == null || gameState == null || selection.Selected.Count == 0)
                return false;

            var selected = selection.Selected;
            var context = selection.Context; // selection plus the army mates / split-off divisions
            int count = selected.Count;
            int total = context.Count;
            int cards = Mathf.Min(total, MaxCards);
            var army = total > 0 ? Hoi4Armies.Instance?.ArmyOf(context[0]) : null;
            if (army != null)
                foreach (ushort u in context) if (Hoi4Armies.Instance.ArmyOf(u) != army) { army = null; break; }
            int shown = Mathf.Min(cards, VisibleCards);

            panel.Q<Label>("header").text = army != null ? $"<color=#8fd96b>{count}</color> Selected"
                : count == 1 && total == 1 ? (divisions.Get(selected[0])?.Name ?? "Division")
                : $"<color=#8fd96b>{count}</color> Divisions";

            var list = panel.Q<ScrollView>("list");
            Hoi4.UI.Hoi4Scrollbar.Apply(list);
            list.Clear();
            list.style.height = shown * CardHeight;
            for (int i = 0; i < cards; i++)
            {
                ushort id = context[i];
                list.Add(Card(id, selection.IsSelected(id), divisions.Get(id), gameState.Units.GetUnit(id), gameState, selection));
            }

            float footerY = ListTop + shown * CardHeight + 8;
            panel.Q("footer").style.top = footerY;
            panel.Q<Label>("note").text = total > cards
                ? $"+{total - cards} more divisions"
                : army != null ? ""
                : "These Divisions are unassigned. Right-Click an existing Army or create a new one to assign them.";
            panel.style.height = footerY + FooterHeight + 8;
            return true;
        }

        /// <summary>Keep the first half of the selection (HOI4 select-half button).</summary>
        public static void SelectHalf(Hoi4UnitSelection selection)
        {
            var selected = selection.Selected;
            if (selected.Count == 0) return;
            var half = new List<ushort>();
            for (int i = 0; i < (selected.Count + 1) / 2; i++) half.Add(selected[i]);
            selection.SelectSubset(half);
        }

        // --- Pieces ---------------------------------------------------------------------------

        static VisualElement Card(ushort id, bool isSelected, Hoi4Division d, Core.Units.UnitState unit, Core.GameState gameState, Hoi4UnitSelection selection)
        {
            var card = new VisualElement { pickingMode = PickingMode.Position };
            card.AddToClassList("dv-card");

            var bg = Hoi4Sprites.Make("dv-card-bg");
            bg.pickingMode = PickingMode.Position;
            if (!isSelected) bg.AddToClassList("dv-card-bg-off"); // dark: listed but not selected
            card.Add(bg);

            card.Add(Bar("dv-bar-org", d != null && d.MaxOrganisation.ToFloat() > 0 ? d.Organisation.ToFloat() / d.MaxOrganisation.ToFloat() : 1f));
            card.Add(Bar("dv-bar-str", d != null && d.MaxStrength.ToFloat() > 0 ? d.Strength.ToFloat() / d.MaxStrength.ToFloat() : 1f));

            card.Add(Hoi4Sprites.Make("dv-info"));
            var icon = Hoi4Sprites.Make("dv-icon");
            string type = d?.MainType ?? "infantry";
            string iconPath = Dir + $"icons/{type}.png";
            if (Hoi4UiAssets.Texture(iconPath) == null) iconPath = Dir + "icons/infantry.png";
            Hoi4Sprites.Apply(icon, iconPath);
            card.Add(icon);
            // unitview.gui attrition (x 52, y 16): the skull on the unit icon while the division suffers attrition
            var attrition = Hoi4.Supply.Hoi4Supply.AttritionOf(id);
            if (attrition > Core.Data.FixedPoint64.Zero)
            {
                var skull = Hoi4Sprites.Make("dv-attrition");
                Hoi4Sprites.Apply(skull, "gfx/counters/attrition.png");
                skull.pickingMode = PickingMode.Position;
                skull.tooltip = $"Attrition: {attrition.ToFloat() * 100f:0.#}%" + (Hoi4Training.IsTraining(id) ? " (exercise: 5%)" : "");
                card.Add(skull);
            }
            var level = Hoi4Sprites.Make("dv-level");
            int lv = d != null ? d.Level : 0;
            Hoi4Sprites.Apply(level, Dir + $"level_{lv}.png");
            level.pickingMode = PickingMode.Position;
            level.tooltip = d != null ? $"{Hoi4Division.LevelNames[lv]} ({Mathf.RoundToInt(d.Experience.ToFloat() * 100)}% experience)" : "";
            card.Add(level);
            // unitview.gui xp_bar: experience towards the next level (full at veteran)
            card.Add(Bar("dv-bar-xp", d != null ? d.LevelProgress.ToFloat() : 0f));
            int priority = d != null && Hoi4Divisions.Instance != null ? Hoi4Divisions.Instance.TemplatePriority(d.Tag, d.Template) : Hoi4Divisions.Normal;
            var marker = Hoi4Sprites.Make("dv-priority", priority == Hoi4Divisions.Reserve ? "reserve" : priority == Hoi4Divisions.Elite ? "elite" : "normal");
            marker.pickingMode = PickingMode.Position;
            marker.tooltip = priority == Hoi4Divisions.Reserve ? "Reserve template: reinforced after the others"
                           : priority == Hoi4Divisions.Elite ? "Elite template: reinforced before the others" : "";
            card.Add(marker);
            // unitview.gui bar_prepare: the planning bonus, of its maximum
            card.Add(Bar("dv-bar-plan", d != null ? d.Planning.ToFloat() / Hoi4CommanderEffects.MaxPlanning(d.UnitId).ToFloat() : 0f));
            // unitview.gui unitlist_dig_in_icon and dig_in_bonus: entrenchment, of its maximum
            // ... or, on the move, unitlist_movement_icon in its place: frame 0 marching, 1 attacking (the next
            // province is an enemy's), 2 by rail (strategic redeployment)
            int moving = Movement(id, unit, gameState);
            if (moving < 0) card.Add(Hoi4Sprites.Make("dv-dig-in"));
            else
            {
                var move = Hoi4Sprites.Make("dv-movement");
                Hoi4Sprites.Apply(move, Dir + $"movement_{moving}.png");
                move.pickingMode = PickingMode.Position;
                move.tooltip = moving == 2 ? "Strategic redeployment: moving by rail" : moving == 1 ? "Attacking" : "Moving";
                card.Add(move);
            }
            card.Add(Bar("dv-bar-dig-in", d != null ? d.Entrenchment.ToFloat() / Hoi4CommanderEffects.DigInCap(d.UnitId).ToFloat() : 0f));

            card.Add(Text("dv-name", d?.Name ?? $"Unit {id}"));
            card.Add(Text("dv-status", Status(id, unit, gameState)));

            // unitview.gui btn_army: a division of an army shows the army's shield in its colour where the close
            // button is; clicking it selects the army
            var army = Hoi4Armies.Instance?.ArmyOf(id);
            if (army != null)
            {
                var shield = Hoi4Sprites.Make("dv-card-army", "hoi4-button");
                Hoi4Sprites.Apply(shield, "gfx/interface/armies/shield.png");
                shield.style.unityBackgroundImageTintColor = Hoi4Armies.ColorOf(army.Id, 0.95f);
                shield.pickingMode = PickingMode.Position;
                shield.RegisterCallback<ClickEvent>(e => { selection.Select(army.Units); e.StopPropagation(); });
                card.Add(shield);
            }
            else
            {
                var close = Hoi4Sprites.Make("dv-card-close", "hoi4-button");
                close.pickingMode = PickingMode.Position;
                close.RegisterCallback<ClickEvent>(e =>
                {
                    var rest = new List<ushort>();
                    foreach (ushort other in selection.Selected) if (other != id) rest.Add(other);
                    if (rest.Count == 0) selection.Clear(); else selection.SelectSubset(rest);
                    e.StopPropagation();
                });
                card.Add(close);
            }

            // HOI4's clicks on a division of the list (core_l_english ARMY_LIST_*): click selects it, right-click pans
            // the map to it, double-click selects every listed division of its template, shift+click the divisions
            // from the last one clicked to it, ctrl+click toggles it. The buttons on the card keep their own clicks.
            card.RegisterCallback<PointerDownEvent>(evt =>
            {
                if (evt.target is VisualElement t && t.ClassListContains("hoi4-button")) return;
                if (evt.button == 1) { PanTo(unit.provinceID); return; }
                if (evt.button != 0) return;
                evt.StopPropagation();
                var context = selection.Context;
                bool shift = evt.shiftKey, ctrl = evt.ctrlKey || evt.commandKey;
                // a double-click is ours: the same division twice in quick succession, without modifier keys (the
                // list is rebuilt after every click, and Unity's click count also counts clicks on other rows)
                bool twice = !shift && !ctrl && id == lastClicked && Time.unscaledTime - lastClickTime < DoubleClickSeconds;
                lastClickTime = twice ? -1f : Time.unscaledTime;   // a third click starts over
                if (shift)
                {
                    int a = IndexOf(context, lastClicked), b = IndexOf(context, id);
                    if (a < 0 || b < 0) { selection.SelectSubset(new[] { id }); lastClicked = id; return; }
                    var range = new List<ushort>();
                    for (int i = Mathf.Min(a, b); i <= Mathf.Max(a, b); i++) range.Add(context[i]);
                    selection.SelectSubset(range);
                    return;   // the range's start stays for the next shift+click
                }
                if (ctrl)
                {
                    var rest = new List<ushort>(selection.Selected);
                    if (!rest.Remove(id)) rest.Add(id);
                    if (rest.Count == 0) selection.Clear(); else selection.SelectSubset(rest);
                }
                else if (twice && d != null)
                {
                    var same = new List<ushort>();
                    foreach (ushort other in context)
                    {
                        var od = Hoi4Divisions.Instance?.Get(other);
                        if (od != null && od.Tag == d.Tag && od.Template == d.Template) same.Add(other);
                    }
                    selection.SelectSubset(same);
                }
                else selection.SelectSubset(new[] { id });
                lastClicked = id;
            });
            card.RegisterCallback<PointerEnterEvent>(evt => Hover?.Invoke(RowHint(), evt.position));
            card.RegisterCallback<PointerMoveEvent>(evt => Hover?.Invoke(null, evt.position));
            card.RegisterCallback<PointerLeaveEvent>(_ => Unhover?.Invoke());
            return card;
        }

        static ushort lastClicked;   // where a shift+click's range starts; a double-click's first click
        static float lastClickTime = -1f;
        const float DoubleClickSeconds = 0.35f;

        /// <summary>The panel's hover label: show (text, or null to only move it) at the pointer, and hide.</summary>
        public static System.Action<string, Vector2> Hover;
        public static System.Action Unhover;

        static string rowHint;

        /// <summary>HOI4's hint over a division of the list.</summary>
        static string RowHint() => rowHint ??= Hoi4.UI.Hoi4Text.Rich(string.Join("\n",
            Hoi4.UI.Hoi4Text.Get("ARMY_LIST_CLICK_SELECT_DIVISION"), Hoi4.UI.Hoi4Text.Get("ARMY_LIST_RIGHT_CLICK_PAN"),
            Hoi4.UI.Hoi4Text.Get("ARMY_LIST_DOUBLE_CLICK_TEMPLATE"), Hoi4.UI.Hoi4Text.Get("ARMY_LIST_SHIFT_CLICK_RANGE"),
            Hoi4.UI.Hoi4Text.Get("ARMY_LIST_CTRL_CLICK_TOGGLE")).Replace("\\n", "\n"));

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetStatics() { lastClicked = 0; lastClickTime = -1f; rowHint = null; }

        static int IndexOf(IReadOnlyList<ushort> list, ushort id)
        {
            for (int i = 0; i < list.Count; i++) if (list[i] == id) return i;
            return -1;
        }

        /// <summary>Centre the map camera on the province (right-click on a division of the list).</summary>
        static void PanTo(ushort province)
        {
            var camera = Engine.ArchonEngine.Instance?.CameraController;
            if (camera != null && Hoi4UnitCounters.Instance != null && Hoi4UnitCounters.Instance.TryGetProvincePoint(province, out var world))
                camera.CenterCameraOn(world);
        }

        /// <summary>Thin vertical bar that fills upwards (organisation green, strength orange via USS).</summary>
        /// <summary>A bar filling upwards: HOI4's texture (bar_org, bar_str, bar_prepare: the fill over its track,
        /// turned upright) where it has one, else the stylesheet's colour (experience).</summary>
        static VisualElement Bar(string cls, float fill)
        {
            string texture = cls == "dv-bar-org" ? "bar_org" : cls == "dv-bar-str" ? "bar_str"
                : cls == "dv-bar-plan" || cls == "dv-bar-dig-in" ? "bar_prepare" : null;
            var back = new VisualElement { pickingMode = PickingMode.Ignore };
            back.AddToClassList("dv-bar");
            back.AddToClassList(cls);
            var front = new VisualElement { pickingMode = PickingMode.Ignore };
            front.AddToClassList("dv-bar-fill");
            front.style.height = 28f * Mathf.Clamp01(fill);
            if (texture != null)
            {
                back.AddToClassList("dv-bar-textured");
                Hoi4Sprites.Apply(back, Dir + texture + "_bg_v.png");
                Hoi4Sprites.Apply(front, Dir + texture + "_v.png");
            }
            back.Add(front);
            return back;
        }

        static Label Text(string cls, string text)
        {
            var l = new Label(text) { pickingMode = PickingMode.Ignore };
            l.AddToClassList("hoi4-label");
            l.AddToClassList(cls);
            return l;
        }

        /// <summary>The row's movement icon frame: -1 not moving (the dig-in icon), 0 marching, 1 attacking (the next
        /// province is held by a country at war with it), 2 by rail.</summary>
        public static int Movement(ushort id, Core.Units.UnitState unit, Core.GameState gameState)
        {
            var queue = gameState.Units.MovementQueue;
            if (queue == null || !queue.TryGetMovementState(id, out var state)) return -1;
            if (Hoi4Redeployment.IsFlagged(id)) return 2;
            ushort holder = Hoi4Occupation.ControllerOf(gameState, state.destinationProvinceID);
            return holder != 0 && holder != unit.countryID && gameState.Diplomacy.IsAtWar(unit.countryID, holder) ? 1 : 0;
        }

        /// <summary>The header's rail button: on (frame 1) while every selected division of the player's goes by rail.</summary>
        public static void ShowRedeploy(VisualElement panel, Hoi4UnitSelection selection)
        {
            var button = panel.Q("redeploy");
            if (button == null) return;
            bool on = selection != null && selection.SelectionRedeploys();
            Hoi4Sprites.Apply(button, Dir + (on ? "redeploy_1.png" : "redeploy_0.png"));
            button.tooltip = on ? "Strategic Redeployment is on: the selected divisions move by rail (B)"
                                : "Strategic Redeployment: move the selected divisions by rail, at 10% organisation (B)";
        }

        static string Status(ushort id, Core.Units.UnitState unit, Core.GameState gameState)
        {
            var queue = gameState.Units.MovementQueue;
            if (queue != null && queue.TryGetMovementState(id, out var state))
            {
                var path = queue.GetFullPath(id);
                ushort goal = path.Count > 0 ? path[path.Count - 1] : state.destinationProvinceID;
                int hops = Mathf.Max(path.Count - 1, 1);
                return $"Moving to {ProvinceName(goal)} · {hops} province{(hops == 1 ? "" : "s")} left, next in {queue.DaysRemaining(state)}d";
            }
            return $"In {ProvinceName(unit.provinceID)}";
        }

        static string ProvinceName(ushort province)
        {
            string key = $"PROV{province}";
            string name = LocalizationManager.Get(key);
            return string.IsNullOrEmpty(name) || name == key ? $"province {province}" : name;
        }
    }
}
