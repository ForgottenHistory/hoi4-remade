using System.Collections;
using System.Collections.Generic;
using System.Text;
using Hoi4.UI;
using UnityEngine;
using UnityEngine.UIElements;

namespace Hoi4.Units
{
    /// <summary>
    /// GAME: HOI4's selected-units list (interface/unitview.gui army_division_list_view), top left under the
    /// top bar. View of the UI Presenter pattern: structure is Resources/Hoi4UI/DivisionPanel.uxml, look is
    /// DivisionPanelStyle.uss + Hoi4Theme.uss, display logic is Hoi4DivisionPresenter. Sprites are loaded at
    /// runtime from the data directory (Hoi4Sprites). Clicking an entry selects only that division.
    /// The delete button (top left) asks to disband the selected divisions (HOI4's "Disband divisions" popup, texts
    /// from core_l_english CONFIRMDELETE*): what comes back, manpower and equipment per type; OK (Enter) disbands them,
    /// Cancel (Escape) keeps them.
    /// When the selection is one army, or one army group's divisions, the army header (Hoi4ArmyBadge) shows over the
    /// list and the list moves down under it.
    /// </summary>
    public sealed class Hoi4DivisionPanel : MonoBehaviour
    {
        UIDocument document;
        VisualElement panel, badge;
        Label hover;                                  // the hint over a division of the list
        readonly object badgeHover = new object(), pickerHover = new object();
        bool dirty;
        int trainingVersion = -1, attritionVersion = -1; // the cards show exercises' and supply's attrition: redrawn when either changes
        int redeployVersion = -1, movementSignature;     // the rows' movement icons and the rail button follow these

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Spawn()
        {
            if (!Hoi4.Hoi4Scenes.Active) return; // not in other scenes (the engine's StarterKit scene)
            var go = new GameObject("Hoi4DivisionPanel");
            DontDestroyOnLoad(go);
            go.AddComponent<Hoi4DivisionPanel>();
        }

        IEnumerator Start()
        {
            while (Hoi4UnitSelection.Instance == null)
                yield return null;

            var tree = Resources.Load<VisualTreeAsset>("Hoi4UI/DivisionPanel");
            var theme = Resources.Load<StyleSheet>("Hoi4UI/Hoi4Theme");
            var style = Resources.Load<StyleSheet>("Hoi4UI/DivisionPanelStyle");
            if (tree == null || theme == null || style == null)
            {
                ArchonLogger.LogWarning("Hoi4DivisionPanel: Resources/Hoi4UI/DivisionPanel.uxml / DivisionPanelStyle.uss or its stylesheets are missing, panel disabled", "game_units");
                yield break;
            }

            // Borrow the panel settings (theme, scaling) of the scene's UI
            PanelSettings settings = null;
            foreach (var doc in FindObjectsByType<UIDocument>(FindObjectsSortMode.None))
                if (doc.panelSettings != null) { settings = doc.panelSettings; break; }
            if (settings == null)
            {
                ArchonLogger.LogWarning("Hoi4DivisionPanel: no UIDocument panel settings in the scene, panel disabled", "game_units");
                yield break;
            }
            document = gameObject.AddComponent<UIDocument>();
            document.panelSettings = settings;
            document.sortingOrder = 50;
            yield return null; // let the document create its root

            var root = document.rootVisualElement;
            root.pickingMode = PickingMode.Ignore;
            root.styleSheets.Add(theme);
            root.styleSheets.Add(style);
            Hoi4Sprites.ApplyFont(root);

            panel = tree.Instantiate().Q("division-panel");
            Hoi4Sprites.Bind(panel);
            Hoi4Sprites.Hook(panel); // the window frame is the root itself, which Bind skips
            panel.style.display = DisplayStyle.None;
            var selection = Hoi4UnitSelection.Instance;
            // the close button; while the selected divisions are in an army it is HOI4's unassign button
            // (btn_unassign, the same place): they leave their army and its army group
            panel.Q("close").RegisterCallback<ClickEvent>(evt =>
            {
                var own = OwnInArmies(selection);
                if (own.Count == 0) { selection.Clear(); return; }
                Engine.ArchonEngine.Instance.GameState.TryExecuteCommand(new UnassignDivisionsCommand { CountryId = Player, UnitIds = own }, out _);
            });
            panel.Q("select-half").RegisterCallback<ClickEvent>(_ => Hoi4DivisionPresenter.SelectHalf(selection));
            panel.Q("hold").RegisterCallback<ClickEvent>(_ => selection.HaltSelected());
            panel.Q("redeploy").RegisterCallback<ClickEvent>(_ => selection.ToggleRedeploySelected());
            root.Add(panel);
            hover = new Label { pickingMode = PickingMode.Ignore, enableRichText = true };
            hover.AddToClassList("dv-hover");
            hover.style.display = DisplayStyle.None;
            Hoi4DivisionPresenter.Hover = (text, at) =>
            {
                if (text != null) { hover.text = text; hover.style.display = DisplayStyle.Flex; hover.BringToFront(); }
                var local = hover.parent.WorldToLocal(at);
                hover.style.left = local.x + 18f;
                hover.style.top = local.y + 18f;
            };
            Hoi4DivisionPresenter.Unhover = () => hover.style.display = DisplayStyle.None;
            badge = new VisualElement { pickingMode = PickingMode.Position };
            badge.AddToClassList("army-badge");
            badge.style.display = DisplayStyle.None;
            root.Add(badge);
            root.Add(hover);
            panel.Q("delete").RegisterCallback<ClickEvent>(_ => AskDisband());

            selection.Changed += OnChanged;
            while (Hoi4Armies.Instance == null) yield return null;
            Hoi4Armies.Instance.Changed += OnChanged;    // a new army or group changes the header
            dirty = true;
        }

        void OnChanged() => dirty = true;

        /// <summary>The listed divisions' movement icons (marching, attacking, by rail), folded into one number: the
        /// rows are redrawn when a division starts or stops moving. At most the list's 60 rows a frame.</summary>
        int MovementSignature()
        {
            var selection = Hoi4UnitSelection.Instance;
            var gs = Engine.ArchonEngine.Instance != null ? Engine.ArchonEngine.Instance.GameState : null;
            if (selection == null || gs == null || panel.style.display == DisplayStyle.None) return 0;
            int sig = 17, n = 0;
            foreach (ushort id in selection.Context)
            {
                if (++n > 60) break;
                int m = gs.Units.HasUnit(id) ? Hoi4DivisionPresenter.Movement(id, gs.Units.GetUnit(id), gs) : -2;
                sig = sig * 31 + m + 3;
            }
            return sig;
        }

        // ---- disbanding ---------------------------------------------------------------------------------

        static ushort Player
        {
            get
            {
                var p = StarterKit.Initializer.Instance?.PlayerState;
                return p != null && p.HasPlayerCountry ? p.PlayerCountryId : (ushort)0;
            }
        }

        /// <summary>The selected divisions of the player's that are in an army.</summary>
        static List<ushort> OwnInArmies(Hoi4UnitSelection selection)
        {
            var result = new List<ushort>();
            var gs = Engine.ArchonEngine.Instance?.GameState;
            if (gs == null || Hoi4Armies.Instance == null) return result;
            foreach (ushort id in selection.Selected)
                if (gs.Units.HasUnit(id) && gs.Units.GetUnit(id).countryID == Player && Hoi4Armies.Instance.ArmyOf(id) != null)
                    result.Add(id);
            return result;
        }

        void AskDisband()
        {
            var gameState = Engine.ArchonEngine.Instance?.GameState;
            var divisions = Hoi4Divisions.Instance;
            var disbanding = new List<ushort>();
            if (gameState == null || divisions == null || Hoi4ConfirmDialog.Instance == null) return;
            foreach (ushort id in Hoi4UnitSelection.Instance.Selected)
                if (gameState.Units.HasUnit(id) && gameState.Units.GetUnit(id).countryID == Player) disbanding.Add(id);
            if (disbanding.Count == 0) return;

            double men = 0;
            var equipment = new SortedDictionary<int, double>();
            string name = null;
            foreach (ushort id in disbanding)
            {
                var d = divisions.Get(id);
                if (d == null) continue;
                name = d.Name;
                men += d.Men.ToFloat();
                for (int a = 0; a < d.Have.Length; a++)
                {
                    double have = d.Have[a].ToFloat();
                    if (have <= 0) continue;
                    equipment.TryGetValue(a, out double sum);
                    equipment[a] = sum + have;
                }
            }

            const string Y = "<color=#F7D45A>", R = "<color=#E0453A>", E = "</color>";
            string what = disbanding.Count == 1 ? $"{Y}{name}{E}" : $"{Y}{disbanding.Count}{E} divisions";
            var text = new StringBuilder();
            text.Append($"The {Y}equipment{E} will be returned to {Y}storage{E} and the {Y}manpower{E} will go back to the {Y}manpower pool{E}.\n\n");
            text.Append($"Are you sure you want to {R}DISBAND{E} {what}?\n\n");
            text.Append("Will gain:");
            if (men >= 1) text.Append($"\n{Y}{System.Math.Round(men):0}{E} Manpower");
            var production = Hoi4.Production.Hoi4Production.Instance;
            foreach (var kv in equipment)
            {
                long amount = (long)System.Math.Round(kv.Value);
                if (amount <= 0) continue;
                string label = production != null ? production.ArchetypeName(kv.Key) : Hoi4Divisions.Archetypes[kv.Key];
                text.Append($"\n{Y}{amount}{E} {label}");
            }
            ushort country = Player;
            Hoi4ConfirmDialog.Instance.Show(disbanding.Count == 1 ? "Disband division" : "Disband divisions", text.ToString(),
                () => gameState.TryExecuteCommand(new DisbandDivisionsCommand { CountryId = country, UnitIds = disbanding }, out _));
        }

        void OnDestroy()
        {
            if (Hoi4UnitSelection.Instance != null) Hoi4UnitSelection.Instance.Changed -= OnChanged;
            if (Hoi4Armies.Instance != null) Hoi4Armies.Instance.Changed -= OnChanged;
            Hoi4UiHover.Remove(this);
            Hoi4UiHover.Remove(badgeHover);
            Hoi4UiHover.Remove(pickerHover);
            Hoi4CommanderPicker.Close();
        }

        void Update()
        {
            if (panel == null) return;
            Hoi4UiHover.Report(this, panel); // the wheel scrolls the list, not the map zoom
            Hoi4UiHover.Report(badgeHover, badge);
            Hoi4UiHover.Report(pickerHover, Hoi4CommanderPicker.Window);
            if (trainingVersion != Hoi4Training.Version || attritionVersion != Hoi4.Supply.Hoi4Supply.AttritionVersion
                || redeployVersion != Hoi4Redeployment.Version)
            {
                trainingVersion = Hoi4Training.Version;
                attritionVersion = Hoi4.Supply.Hoi4Supply.AttritionVersion;
                redeployVersion = Hoi4Redeployment.Version;
                dirty = true;
            }
            int signature = MovementSignature();
            if (signature != movementSignature) { movementSignature = signature; dirty = true; }
            if (!dirty) return;
            dirty = false;
            hover.style.display = DisplayStyle.None;   // the list is rebuilt: the hovered row is gone
            var gameState = Engine.ArchonEngine.Instance != null ? Engine.ArchonEngine.Instance.GameState : null;
            var selection = Hoi4UnitSelection.Instance;
            bool shown = Hoi4DivisionPresenter.Show(panel, gameState, selection, Hoi4Divisions.Instance);
            if (shown) Hoi4DivisionPresenter.ShowRedeploy(panel, selection);
            panel.style.display = shown ? DisplayStyle.Flex : DisplayStyle.None;
            Hoi4Army army = null;
            Hoi4ArmyGroup group = null;
            bool header = shown && Hoi4ArmyBadge.Of(selection, out army, out group);
            badge.style.display = header ? DisplayStyle.Flex : DisplayStyle.None;
            bool unassign = shown && OwnInArmies(selection).Count > 0;
            var close = panel.Q("close");
            Hoi4Sprites.Apply(close, "gfx/interface/unitpanel/" + (unassign ? "btn_unassign.png" : "btn_close.png"));
            close.tooltip = unassign ? "Unassign from army" : "Deselect";
            if (header)
            {
                Hoi4ArmyBadge.Show(badge, army, group, selection);
                panel.style.top = 90f + Hoi4ArmyBadge.Height;   // under the header (the panel's own top is 90)
            }
            else panel.style.top = StyleKeyword.Null;
        }
    }
}
