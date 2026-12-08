using System;
using System.Collections;
using Core;
using Core.Diplomacy;
using Core.Localization;
using Core.Systems;
using Hoi4.Map;
using Map.MapModes;
using UnityEngine;
using UnityEngine.UIElements;

namespace Hoi4.UI
{
    /// <summary>
    /// GAME: HOI4's diplomacy view, reduced to its core. Right-clicking a country's land (with no
    /// divisions selected, because then the click is a move order) opens the panel for that country and
    /// switches the map to the diplomatic mode; closing it (X or Escape) restores the previous mode.
    /// The panel shows the country, our relation to it and a Declare War / Make Peace button.
    /// View of the UI Presenter pattern: structure is Resources/Hoi4UI/DiplomacyPanel.uxml, look is
    /// DiplomacyPanelStyle.uss + Hoi4Theme.uss. Single player: the diplomacy system is called directly.
    /// </summary>
    public sealed class Hoi4DiplomacyPanel : MonoBehaviour
    {
        const string FlagDir = "gfx/interface/topbar/flags/";

        GameState gameState;
        global::Map.Interaction.ProvinceSelector selector;
        MapModeManager mapModes;
        UIDocument document;
        VisualElement panel, flag, action;
        Label country, relation, opinion, actionText;
        IDisposable[] subscriptions;

        public static bool IsOpen { get; private set; }
        public static Hoi4DiplomacyPanel Instance { get; private set; }

        ushort target;
        bool open, dirty;
        MapMode previousMode = MapMode.Political;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Spawn()
        {
            if (!Hoi4.Hoi4Scenes.Active) return; // not in other scenes (the engine's StarterKit scene)
            var go = new GameObject("Hoi4DiplomacyPanel");
            DontDestroyOnLoad(go);
            go.AddComponent<Hoi4DiplomacyPanel>();
        }

        void Awake() => Instance = this;

        IEnumerator Start()
        {
            while (Engine.ArchonEngine.Instance == null || Engine.ArchonEngine.Instance.ProvinceSelector == null
                   || Engine.ArchonEngine.Instance.GameState == null || Engine.ArchonEngine.Instance.MapModeManager == null
                   || !Engine.ArchonEngine.Instance.MapModeManager.IsInitialized)
                yield return null;
            var engine = Engine.ArchonEngine.Instance;
            selector = engine.ProvinceSelector;
            gameState = engine.GameState;
            mapModes = engine.MapModeManager;

            var tree = Resources.Load<VisualTreeAsset>("Hoi4UI/DiplomacyPanel");
            var theme = Resources.Load<StyleSheet>("Hoi4UI/Hoi4Theme");
            var style = Resources.Load<StyleSheet>("Hoi4UI/DiplomacyPanelStyle");
            if (tree == null || theme == null || style == null)
            {
                ArchonLogger.LogWarning("Hoi4DiplomacyPanel: Resources/Hoi4UI/DiplomacyPanel.uxml or its stylesheets are missing, panel disabled", "game_ui");
                yield break;
            }

            if (Hoi4DiplomaticMapMode.Register(mapModes) == null)
            {
                ArchonLogger.LogWarning("Hoi4DiplomacyPanel: could not register the diplomatic map mode, panel disabled", "game_ui");
                yield break;
            }

            // Borrow the panel settings (theme, scaling) of the scene's UI
            PanelSettings settings = null;
            foreach (var doc in FindObjectsByType<UIDocument>())
                if (doc.panelSettings != null) { settings = doc.panelSettings; break; }
            if (settings == null)
            {
                ArchonLogger.LogWarning("Hoi4DiplomacyPanel: no UIDocument panel settings in the scene, panel disabled", "game_ui");
                yield break;
            }
            document = gameObject.AddComponent<UIDocument>();
            document.panelSettings = settings;
            document.sortingOrder = 55;
            yield return null; // let the document create its root

            var root = document.rootVisualElement;
            root.pickingMode = PickingMode.Ignore;
            root.styleSheets.Add(theme);
            root.styleSheets.Add(style);
            Hoi4Sprites.ApplyFont(root);

            panel = tree.Instantiate().Q("diplomacy-panel");
            Hoi4Sprites.Bind(panel);
            Hoi4Sprites.Hook(panel); // the window frame is the root itself, which Bind skips
            panel.style.display = DisplayStyle.None;
            flag = panel.Q("flag");
            country = panel.Q<Label>("country");
            relation = panel.Q<Label>("relation");
            opinion = panel.Q<Label>("opinion");
            action = panel.Q("action");
            actionText = panel.Q<Label>("action-text");
            panel.Q("close").RegisterCallback<ClickEvent>(_ => Close());
            action.RegisterCallback<ClickEvent>(_ => OnAction());
            root.Add(panel);

            selector.OnProvinceRightClicked += OnRightClicked;
            selector.OnProvinceClicked += OnLeftClicked;
            subscriptions = new[]
            {
                gameState.EventBus.Subscribe<DiplomacyWarDeclaredEvent>(_ => OnRelationsChanged()),
                gameState.EventBus.Subscribe<DiplomacyPeaceMadeEvent>(_ => OnRelationsChanged()),
            };
        }

        void OnDestroy()
        {
            if (Instance == this) Instance = null;
            if (selector != null) selector.OnProvinceRightClicked -= OnRightClicked;
            if (selector != null) selector.OnProvinceClicked -= OnLeftClicked;
            if (subscriptions != null)
                foreach (var s in subscriptions) s?.Dispose();
            Hoi4ScrollCapture.Remove(this);
        }

        static bool HasCountry()
        {
            var init = StarterKit.Initializer.Instance;
            return init != null && init.PlayerState != null && init.PlayerState.HasPlayerCountry;
        }

        static ushort Player => StarterKit.Initializer.Instance.PlayerState.PlayerCountryId;

        void OnLeftClicked(ushort province)
        {
            if (!open || panel == null) return; // in diplomacy mode a left click switches country
            ushort holder = Hoi4.Units.Hoi4Occupation.ControllerOf(gameState, province); // who holds it, like HOI4: not the owner of occupied land
            if (holder != 0) Open(holder);
        }

        void OnRightClicked(ushort province)
        {
            if (panel == null || !HasCountry()) return;
            // a right-click closes the left-side screens, then enters diplomacy
            Hoi4LeftPanels.CloseAll();
            ushort holder = Hoi4.Units.Hoi4Occupation.ControllerOf(gameState, province); // the controller, not the owner of occupied land
            selector.ClearSelection(); // right-click always deselects the state, even on empty land
            if (holder != 0) Open(holder);
        }

        void Open(ushort country)
        {
            target = country;
            if (!open)
            {
                open = true;
                previousMode = mapModes.CurrentMode;
                if (previousMode == MapMode.Diplomatic) previousMode = MapMode.Political;
            }
            IsOpen = true;
            Hoi4DiplomaticMapMode.Target = country;
            panel.style.display = DisplayStyle.Flex;
            mapModes.SetMapMode(MapMode.Diplomatic, forceUpdate: true);
            Refresh();
        }

        /// <summary>Leave diplomacy mode (also when another screen takes the map, like construction).</summary>
        public void Close()
        {
            if (!open) return;
            open = false;
            IsOpen = false;
            Hoi4DiplomaticMapMode.Target = 0;
            panel.style.display = DisplayStyle.None;
            mapModes.SetMapMode(previousMode, forceUpdate: true);
        }

        int diplomacyVersion = -1;   // Hoi4Diplomacy.Version last shown (factions, war goals, justification)

        void OnRelationsChanged()
        {
            dirty = true;
        }

        void Update()
        {
            if (panel == null) return;
            if (!Core.Systems.SimulationThread.IsStateAvailable) return; // the hours are still running: this frame reads no game state
            Hoi4ScrollCapture.Report(this, panel);
            if (!open) return;
            if (!HasCountry()) { Close(); return; }
            if (global::Utils.KeyboardFocus.KeyDown(KeyCode.Escape)) { Hoi4Escape.Handled(); Close(); return; }
            // selecting divisions leaves diplomacy mode, back to the normal map
            var units = Hoi4.Units.Hoi4UnitSelection.Instance;
            if (units != null && units.Selected.Count > 0) { Close(); return; }
            if (diplomacyVersion != Hoi4.Diplomacy.Hoi4Diplomacy.Version) { diplomacyVersion = Hoi4.Diplomacy.Hoi4Diplomacy.Version; dirty = true; }
            if (dirty)
            {
                dirty = false;
                mapModes.SetMapMode(MapMode.Diplomatic, forceUpdate: true); // recolor wars and peace
                Refresh();
            }
        }

        // --- Content -------------------------------------------------------------------------

        void Refresh()
        {
            string tag = gameState.Countries.GetCountryTag(target);
            Hoi4Sprites.Apply(flag, Hoi4Flags.Path(FlagDir, tag));
            country.text = CountryName(tag);

            var diplomacy = gameState.Diplomacy;
            ushort player = Player;
            bool self = target == player;
            bool war = !self && diplomacy != null && diplomacy.IsAtWar(player, target);
            bool allied = !self && diplomacy != null && diplomacy.AreAllied(player, target);

            string faction = Hoi4.Diplomacy.Hoi4Diplomacy.FactionName(target);
            ushort overlord = Hoi4.Diplomacy.Hoi4Diplomacy.OverlordOf(target);
            relation.text = (self ? "<color=#8fd96b>Your country</color>"
                : war ? "<color=#e0584f>At war</color>"
                : allied ? "<color=#6fb0f0>Allied</color>"
                : "Neutral")
                + (faction != null ? $"  ({faction})" : "")
                + (overlord != 0 ? $"  subject of {CountryName(gameState.Countries.GetCountryTag(overlord))}" : "");

            if (self || diplomacy == null)
                opinion.text = "";
            else
            {
                int tick = (int)gameState.Time.CurrentTick;
                opinion.text = war
                    ? $"Surrender: theirs {SurrenderText(target)}, ours {SurrenderText(player)}"
                    : $"Opinion of us: {Hoi4.Diplomacy.Hoi4Diplomacy.Opinion(target, player).ToInt():+0;-0;0}";
            }

            // The one button until the diplomacy screen exists: make peace at war; otherwise declare war with a war
            // goal held, else justify one (or, while justifying, the days left; a click cancels it)
            action.style.display = self ? DisplayStyle.None : DisplayStyle.Flex;
            action.EnableInClassList("war", !war);
            string why = null;
            if (war) actionText.text = "Make Peace";
            else if (Hoi4.Diplomacy.Hoi4Diplomacy.HasWarGoal(player, target))
            {
                actionText.text = "Declare War";
                why = Hoi4.Diplomacy.Hoi4Diplomacy.CanDeclareWar(player, target);
            }
            else if (Hoi4.Diplomacy.Hoi4Diplomacy.IsJustifying(player, target))
            {
                var j = Hoi4.Diplomacy.Hoi4Diplomacy.Justifications;
                int left = 0;
                foreach (var x in j) if (x.Holder == player && x.Target == target) left = x.Days - x.Done;
                actionText.text = $"Justifying: {left} days";
            }
            else
            {
                int days = Hoi4.Diplomacy.Hoi4Diplomacy.JustifyDays(player, "take_state", 1);
                actionText.text = $"Justify War Goal ({days} days, {Hoi4.Diplomacy.Hoi4Diplomacy.JustifyCost(days).ToInt()} PP)";
                why = Hoi4.Diplomacy.Hoi4Diplomacy.CanJustify(player, target);
            }
            if (why != null && !self) opinion.text += $"\n<color=#e0584f>{why}</color>";
        }

        /// <summary>HOI4 surrender progress (Hoi4War): 100% is capitulation.</summary>
        static string SurrenderText(ushort country)
        {
            var war = Hoi4.War.Hoi4War.Instance;
            return war != null ? $"{(war.SurrenderProgress(country) * 100).ToInt()}%" : "?";
        }

        void OnAction()
        {
            var diplomacy = gameState.Diplomacy;
            if (!open || diplomacy == null || target == 0 || target == Player) return;
            ushort player = Player;
            Core.Commands.BaseCommand cmd;
            if (diplomacy.IsAtWar(player, target))
                cmd = new Hoi4.Diplomacy.WhitePeaceCommand { CountryId = player, Target = target };
            else if (Hoi4.Diplomacy.Hoi4Diplomacy.HasWarGoal(player, target))
                cmd = new Hoi4.Diplomacy.Hoi4DeclareWarCommand { CountryId = player, Target = target };
            else if (Hoi4.Diplomacy.Hoi4Diplomacy.IsJustifying(player, target))
                cmd = new Hoi4.Diplomacy.CancelJustificationCommand { CountryId = player, Target = target };
            else
                cmd = new Hoi4.Diplomacy.JustifyWarGoalCommand { CountryId = player, Target = target };
            gameState.TryExecuteCommand(cmd, out _);
            dirty = true;
        }

        static string CountryName(string tag)
        {
            if (string.IsNullOrEmpty(tag)) return "Unknown";
            string name = LocalizationManager.Get(tag);
            return string.IsNullOrEmpty(name) || name == tag ? tag : name;
        }
    }
}
