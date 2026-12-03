using System.Collections;
using UnityEngine;
using UnityEngine.UIElements;

namespace Hoi4.UI
{
    /// <summary>
    /// GAME: who took this frame's Escape. Every screen or tool that does something on Escape (closes, steps back, drops
    /// a selection or a tool) calls Handled() there; the escape menu opens only on an Escape nobody took, so Escape
    /// first closes what is open, in the order the screens already have, and opens the menu once nothing is left.
    /// Unlike KeyboardFocus.Consume it blocks no one: the screens keep their own order between themselves.
    /// </summary>
    public static class Hoi4Escape
    {
        static int handledFrame = -1;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void Reset() => handledFrame = -1;

        /// <summary>This frame's Escape did something.</summary>
        public static void Handled() => handledFrame = Time.frameCount;

        /// <summary>Something took this frame's Escape (Handled, or KeyboardFocus.Consume).</summary>
        public static bool WasHandled =>
            handledFrame == Time.frameCount || global::Utils.KeyboardFocus.IsConsumed(KeyCode.Escape);
    }

    /// <summary>
    /// GAME: HOI4's in-game menu (interface/ingamemenu.gui "ingamemenu"), the escape menu: Load Game, Save Game, Game
    /// Options, Playthrough Overview, Hearts of Iron Wiki, Exit to Menu, Exit Game and Close on GFX_tiled_window. Escape
    /// opens it when no screen took the press (Hoi4Escape), Escape or Close shuts it. It pauses the game while up and
    /// resumes it if it was running. While up it holds every hotkey (KeyboardFocus.Block) and the mouse wheel. Not built yet, so shown disabled: Game Options, Playthrough Overview, the wiki and
    /// Exit to Menu (no main menu). Load Game and Save Game open their window over it (Hoi4SaveWindow); Escape closes
    /// that first. HOI4's social media buttons are left out.
    /// Structure is Resources/Hoi4UI/GameMenu.uxml, look is GameMenuStyle.uss + Hoi4Theme.uss.
    /// </summary>
    [DefaultExecutionOrder(-1000)] // Update first: while open, the menu takes Escape before any screen under it
    public sealed class Hoi4GameMenu : MonoBehaviour
    {
        public static Hoi4GameMenu Instance { get; private set; }

        /// <summary>The menu is up.</summary>
        public static bool IsOpen => Instance != null && Instance.open;

        VisualElement blocker, menu;
        Hoi4SaveWindow files;
        bool open, resumeOnClose;
        int escapeFrame = -1;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Spawn()
        {
            if (!Hoi4.Hoi4Scenes.Active) return; // not in other scenes (the engine's StarterKit scene)
            var go = new GameObject("Hoi4GameMenu");
            DontDestroyOnLoad(go);
            go.AddComponent<Hoi4GameMenu>();
        }

        void Awake() => Instance = this;

        IEnumerator Start()
        {
            var tree = Resources.Load<VisualTreeAsset>("Hoi4UI/GameMenu");
            var theme = Resources.Load<StyleSheet>("Hoi4UI/Hoi4Theme");
            var style = Resources.Load<StyleSheet>("Hoi4UI/GameMenuStyle");
            var filesTree = Resources.Load<VisualTreeAsset>("Hoi4UI/SaveWindow");
            var filesStyle = Resources.Load<StyleSheet>("Hoi4UI/SaveWindowStyle");
            if (tree == null || theme == null || style == null || filesTree == null || filesStyle == null)
            {
                ArchonLogger.LogWarning("Hoi4GameMenu: Resources/Hoi4UI/GameMenu.uxml / GameMenuStyle.uss / SaveWindow.uxml / SaveWindowStyle.uss missing, menu disabled", "game_ui");
                yield break;
            }
            PanelSettings settings = null;
            while (settings == null)
            {
                foreach (var doc in FindObjectsByType<UIDocument>())
                    if (doc.panelSettings != null) { settings = doc.panelSettings; break; }
                if (settings == null) yield return null;
            }
            var document = gameObject.AddComponent<UIDocument>();
            document.panelSettings = settings;
            document.sortingOrder = 190; // over every screen, under the confirmation popup
            yield return null;

            var root = document.rootVisualElement;
            root.pickingMode = PickingMode.Ignore;
            root.styleSheets.Add(theme);
            root.styleSheets.Add(style);
            root.styleSheets.Add(filesStyle);
            Hoi4Sprites.ApplyFont(root);
            blocker = tree.Instantiate().Q("gm-blocker");
            Hoi4Sprites.Bind(blocker);
            root.Add(blocker);
            menu = blocker.Q("game-menu");
            files = new Hoi4SaveWindow(blocker, filesTree, Close);

            Button("gm-load", "MENU_BAR_LOAD_GAME", () => { if (Hoi4.SaveLoad.Hoi4Saves.Ready) files.Open(save: false); });
            Button("gm-save", "MENU_BAR_SAVE_GAME", () => { if (Hoi4.SaveLoad.Hoi4Saves.Ready) files.Open(save: true); });
            Button("gm-options", "MENU_BAR_GAME_OPTIONS", null, enabled: false);
            Button("gm-stats", "MENU_BAR_PLAYTHROUGH_STATS", null, enabled: false);
            Button("gm-wiki", "MENU_BAR_GAME_WIKI", null, enabled: false);
            Button("gm-resign", "MENU_BAR_GAME_RESIGN", null, enabled: false);
            Button("gm-quit", "MENU_BAR_QUIT", Quit);
            Button("gm-close", "CLOSE", Close);
            blocker.style.display = DisplayStyle.None;
        }

        void Button(string name, string textKey, System.Action click, bool enabled = true)
        {
            var b = menu.Q(name);
            b.Q<Label>().userData = textKey; // filled on opening: the texts load with the game data
            if (!enabled) { b.AddToClassList("disabled"); return; }
            if (click != null) b.RegisterCallback<ClickEvent>(_ => click());
        }

        /// <summary>HOI4's hoi_24header look: capitals, each word's first letter a size bigger.</summary>
        static string SmallCaps(string text)
        {
            var sb = new System.Text.StringBuilder();
            foreach (var word in text.ToUpperInvariant().Split(' '))
            {
                if (word.Length == 0) continue;
                if (sb.Length > 0) sb.Append(' ');
                sb.Append(word[0]);
                if (word.Length > 1) sb.Append("<size=78%>").Append(word, 1, word.Length - 1).Append("</size>");
            }
            return sb.ToString();
        }

        public void Open()
        {
            if (blocker == null || open) return;
            open = true;
            menu.Query<Label>().ForEach(l => { if (l.userData is string key) l.text = SmallCaps(Hoi4Text.Get(key)); });
            blocker.style.display = DisplayStyle.Flex;
            global::Utils.KeyboardFocus.Block(this);
            var time = Time_();
            resumeOnClose = time != null && !time.IsPaused;
            if (resumeOnClose) time.PauseTime();
        }

        public void Close()
        {
            if (!open) return;
            open = false;
            files?.Close();
            blocker.style.display = DisplayStyle.None;
            global::Utils.KeyboardFocus.Unblock(this);
            var time = Time_();
            if (resumeOnClose && time != null && time.IsPaused) time.TogglePause();
            resumeOnClose = false;
        }

        static Core.Systems.TimeManager Time_()
        {
            var engine = Engine.ArchonEngine.Instance;
            return engine != null && engine.GameState != null ? engine.GameState.Time : null;
        }

        static void Quit()
        {
#if UNITY_EDITOR
            UnityEditor.EditorApplication.isPlaying = false;
#else
            Application.Quit();
#endif
        }

        void Update()
        {
            if (blocker == null) return;
            Hoi4ScrollCapture.Report(this, open ? blocker : null); // the wheel doesn't zoom the map under it
            if (open)
            {
                // the menu holds the hotkeys (KeyDown says no), so it reads its Escape itself, first of all; the
                // confirmation popup over it reads its own, the save window closes before the menu
                if (!Hoi4ConfirmDialog.IsOpen && Input.GetKeyDown(KeyCode.Escape)
                    && (files.IsOpen || !global::Utils.KeyboardFocus.Typing))
                {
                    global::Utils.KeyboardFocus.Consume(KeyCode.Escape);
                    Hoi4Escape.Handled();
                    escapeFrame = Time.frameCount;
                    if (files.IsOpen) files.Close();
                    else Close();
                }
            }
        }

        void LateUpdate()
        {
            // after every screen's Update: an Escape none of them took opens the menu
            if (blocker == null || open || escapeFrame == Time.frameCount || Hoi4LoadingScreen.IsUp) return;
            if (Hoi4ConfirmDialog.IsOpen) return;
            if (global::Utils.KeyboardFocus.KeyDown(KeyCode.Escape) && !Hoi4Escape.WasHandled) Open();
        }

        void OnDestroy()
        {
            global::Utils.KeyboardFocus.Unblock(this);
            Hoi4ScrollCapture.Remove(this);
            if (Instance == this) Instance = null;
        }
    }
}
