using System.Collections;
using System.Collections.Generic;
using Core;
using Core.Modding;
using Hoi4.Focus;
using Hoi4.Research;
using UnityEngine;
using UnityEngine.UIElements;

namespace Hoi4.UI
{
    /// <summary>
    /// GAME: HOI4's completion popups (interface/popupwindow.gui), one per focus or technology the player's country
    /// completes: "National Focus Completed" (focus_finished_popup_window) and "Research Finished!"
    /// (research_finished_popup_window), the same 500 x 260 window with its own paper and title. Each stays until Ok;
    /// Details opens the focus tree with the focus's detail window, or the tech tree at the tech's folder. Several can
    /// be open: each new one opens a little lower and right of the last, and a click brings one to the front. Enter is
    /// Ok of the one in front. Dragged by its header (moveable = yes).
    /// Prototype: Tools/prototypes/focus/render_focus_done.py
    /// </summary>
    public sealed class Hoi4CompletedPopups : MonoBehaviour
    {
        const float Cascade = 24f;      // each further popup opens this far down and right of the previous one

        UIDocument document;
        VisualElement layer;
        VisualTreeAsset tree;
        readonly List<VisualElement> windows = new List<VisualElement>();

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Spawn()
        {
            if (!Hoi4.Hoi4Scenes.Active) return; // not in other scenes (the engine's StarterKit scene)
            var go = new GameObject("Hoi4CompletedPopups");
            DontDestroyOnLoad(go);
            go.AddComponent<Hoi4CompletedPopups>();
        }

        static ushort Player
        {
            get
            {
                var player = StarterKit.Initializer.Instance?.PlayerState;
                return player != null && player.HasPlayerCountry ? player.PlayerCountryId : (ushort)0;
            }
        }

        void OnDestroy()
        {
            if (Hoi4Focus.Instance != null) Hoi4Focus.Instance.Completed -= OnFocusCompleted;
            if (Hoi4Research.Instance != null) Hoi4Research.Instance.Finished -= OnResearchFinished;
        }

        IEnumerator Start()
        {
            while (Engine.ArchonEngine.Instance == null || Engine.ArchonEngine.Instance.GameState == null
                   || !DataFileResolver.IsInitialized || Hoi4Focus.Instance == null || Hoi4Research.Instance == null)
                yield return null;
            tree = Resources.Load<VisualTreeAsset>("Hoi4UI/FocusDonePopup");
            var theme = Resources.Load<StyleSheet>("Hoi4UI/Hoi4Theme");
            var style = Resources.Load<StyleSheet>("Hoi4UI/FocusDonePopupStyle");
            if (tree == null || theme == null || style == null)
            {
                ArchonLogger.LogWarning("Hoi4CompletedPopups: FocusDonePopup.uxml or its stylesheets are missing, no completion popups", "game_ui");
                yield break;
            }
            PanelSettings settings = null;
            foreach (var doc in FindObjectsByType<UIDocument>())
                if (doc.panelSettings != null) { settings = doc.panelSettings; break; }
            if (settings == null) yield break;
            document = gameObject.AddComponent<UIDocument>();
            document.panelSettings = settings;
            document.sortingOrder = 64; // over the screens and the top bar (60), under the event window (65)
            yield return null;

            var root = document.rootVisualElement;
            root.pickingMode = PickingMode.Ignore;
            root.styleSheets.Add(theme);
            root.styleSheets.Add(style);
            Hoi4Sprites.ApplyFont(root);
            layer = new VisualElement { pickingMode = PickingMode.Ignore };
            layer.style.position = Position.Absolute;
            layer.style.left = 0; layer.style.top = 0; layer.style.right = 0; layer.style.bottom = 0;
            root.Add(layer);
            Hoi4Focus.Instance.Completed += OnFocusCompleted;
            Hoi4Research.Instance.Finished += OnResearchFinished;
        }

        void OnFocusCompleted(ushort country, int focus)
        {
            if (country == 0 || country != Player || layer == null) return;
            var def = Hoi4Focus.Instance.Focus(focus);
            if (def == null) return;
            var panel = Hoi4FocusPanel.Instance;
            Show(false, "FOCUS_MESSAGE_UNLOCKED_TITLE", panel != null ? panel.FocusName(country, def.Id) : def.Id,
                 panel != null ? panel.IconOf(def) : null,
                 () => Hoi4FocusPanel.Instance?.ShowFocus(focus));
        }

        void OnResearchFinished(ushort country, int tech)
        {
            if (country == 0 || country != Player || layer == null) return;
            var def = Hoi4Research.Instance.Tech(tech);
            if (def == null) return;
            // the tree's picture: the country's own where it has one
            string tag = Engine.ArchonEngine.Instance.GameState.Countries.GetCountryTag(country);
            var tex = Hoi4UiAssets.Texture($"gfx/interface/techtree/icons/{tag}_{def.Id}.png", optional: true)
                      ?? Hoi4UiAssets.Texture($"gfx/interface/techtree/icons/{def.Id}.png", optional: true);
            Show(true, "RESEARCH_MESSAGE_UNLOCKED_TITLE", Hoi4ResearchPanel.TechName(tag, def), tex, () =>
            {
                // the research screen under the tech tree, so closing the tree goes back to it
                if (!Hoi4ResearchPanel.IsOpen) Hoi4ResearchPanel.Instance?.Toggle();
                Hoi4TechTreePanel.Instance?.OpenOnTech(tech);
            });
        }

        void Show(bool research, string titleKey, string name, Texture2D tex, System.Action details)
        {
            var window = tree.Instantiate().Q("fd-window");
            if (research) window.AddToClassList("fd-research"); // its paper and title box
            Hoi4Sprites.Bind(window);

            var title = window.Q<Label>("fd-title");
            title.enableRichText = true;
            title.text = Hoi4FocusPanel.SmallCaps(Hoi4Text.Get(titleKey), 22);
            window.Q<Label>("fd-name").text = name;
            if (tex != null)
            {
                // centred on (250, 130)
                var icon = window.Q("fd-icon");
                icon.style.backgroundImage = new StyleBackground(tex);
                icon.style.width = tex.width;
                icon.style.height = tex.height;
                icon.style.left = 250 - tex.width / 2f;
                icon.style.top = 130 - tex.height / 2f;
            }
            window.Q<Label>("fd-details-text").text = Hoi4Text.Get("BUTTON_DETAILS");
            window.Q<Label>("fd-ok-text").text = Hoi4Text.Get("BUTTON_OK");
            window.Q("fd-ok").RegisterCallback<ClickEvent>(_ => CloseWindow(window));
            window.Q("fd-details").RegisterCallback<ClickEvent>(_ =>
            {
                CloseWindow(window);
                details();
            });
            window.RegisterCallback<PointerDownEvent>(_ => window.BringToFront(), TrickleDown.TrickleDown);
            Draggable(window, window.Q("fd-header"));

            // the middle of the screen, cascading from the popups already open
            var size = layer.layout.size;
            float step = windows.Count * Cascade;
            window.style.left = Mathf.Max(0f, (size.x - 500f) / 2f + step);
            window.style.top = Mathf.Max(0f, (size.y - 260f) / 2f - 60f + step);
            windows.Add(window);
            layer.Add(window);
        }

        /// <summary>Enter is Ok: it closes the popup in front (one per press), unless a confirm dialog has the key.</summary>
        void Update()
        {
            if (windows.Count == 0 || Hoi4ConfirmDialog.IsOpen) return;
            if (!global::Utils.KeyboardFocus.KeyDown(KeyCode.Return) && !global::Utils.KeyboardFocus.KeyDown(KeyCode.KeypadEnter)) return;
            VisualElement front = null;
            for (int i = layer.childCount - 1; i >= 0 && front == null; i--)
                if (windows.Contains(layer[i])) front = layer[i];
            if (front != null) CloseWindow(front);
        }

        void CloseWindow(VisualElement window)
        {
            windows.Remove(window);
            window.RemoveFromHierarchy();
        }

        /// <summary>Dragging the handle (the header) moves the window.</summary>
        static void Draggable(VisualElement window, VisualElement handle)
        {
            bool dragging = false;
            Vector2 start = default, from = default;
            handle.RegisterCallback<PointerDownEvent>(e =>
            {
                if (e.button != 0) return;
                dragging = true;
                start = e.position;
                from = new Vector2(window.resolvedStyle.left, window.resolvedStyle.top);
                handle.CapturePointer(e.pointerId);
            });
            handle.RegisterCallback<PointerMoveEvent>(e =>
            {
                if (!dragging) return;
                var at = from + ((Vector2)e.position - start);
                window.style.left = at.x;
                window.style.top = at.y;
            });
            handle.RegisterCallback<PointerUpEvent>(e =>
            {
                dragging = false;
                handle.ReleasePointer(e.pointerId);
            });
        }
    }
}
