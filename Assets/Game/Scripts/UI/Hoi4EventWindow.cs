using System.Collections;
using System.Collections.Generic;
using Core;
using Core.Modding;
using Hoi4.Events;
using UnityEngine;
using UnityEngine.UIElements;

namespace Hoi4.UI
{
    /// <summary>
    /// GAME: HOI4's country event window (EventWindow in interface/eventwindow.gui; prototype
    /// Tools/prototypes/events/render_event.py) for the player's open events (Hoi4Events.Open), the oldest first.
    /// - The clipboard top with the title (the game's UI font, like every other text), the description
    ///   on the stretched midsection, the picture with its paper clip and one button per option offered.
    /// - Hovering an option lists its effects (Hoi4Script.Describe, worded by Hoi4EffectText); clicking it answers
    ///   the event (ChooseEventOptionCommand).
    /// - The window is dragged by its top. Minimise hides it: a tab under the top bar brings the minimised events back.
    /// News events show in the same window for now.
    /// </summary>
    public sealed class Hoi4EventWindow : MonoBehaviour
    {
        const string Dir = "gfx/interface/events/";

        public static Hoi4EventWindow Instance { get; private set; }

        UIDocument document;
        VisualElement layer, window, picture, options;
        Label title, desc, restore, hover;
        GameState gameState;
        long shown = -1;                              // the open event on screen
        readonly HashSet<long> minimised = new HashSet<long>();
        bool dragging;
        Vector2 dragStart, offsetStart, offset;        // dragged away from the middle by offset

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Spawn()
        {
            if (!Hoi4.Hoi4Scenes.Active) return; // not in other scenes (the engine's StarterKit scene)
            var go = new GameObject("Hoi4EventWindow");
            DontDestroyOnLoad(go);
            go.AddComponent<Hoi4EventWindow>();
        }

        void Awake() => Instance = this;

        void OnDestroy()
        {
            if (Instance == this) Instance = null;
            if (Hoi4Events.Instance != null) Hoi4Events.Instance.OpenChanged -= Refresh;
        }

        IEnumerator Start()
        {
            while (Engine.ArchonEngine.Instance == null || Engine.ArchonEngine.Instance.GameState == null
                   || !DataFileResolver.IsInitialized || Hoi4Events.Instance == null)
                yield return null;
            gameState = Engine.ArchonEngine.Instance.GameState;
            var tree = Resources.Load<VisualTreeAsset>("Hoi4UI/EventWindow");
            var theme = Resources.Load<StyleSheet>("Hoi4UI/Hoi4Theme");
            var style = Resources.Load<StyleSheet>("Hoi4UI/EventWindowStyle");
            if (tree == null || theme == null || style == null)
            {
                ArchonLogger.LogWarning("Hoi4EventWindow: EventWindow.uxml or its stylesheets are missing, no event window", "game_ui");
                yield break;
            }
            PanelSettings settings = null;
            foreach (var doc in FindObjectsByType<UIDocument>(FindObjectsSortMode.None))
                if (doc.panelSettings != null) { settings = doc.panelSettings; break; }
            if (settings == null)
            {
                ArchonLogger.LogWarning("Hoi4EventWindow: no UIDocument panel settings in the scene, no event window", "game_ui");
                yield break;
            }
            document = gameObject.AddComponent<UIDocument>();
            document.panelSettings = settings;
            document.sortingOrder = 65; // over the screens and the top bar (60)
            yield return null;

            var root = document.rootVisualElement;
            root.pickingMode = PickingMode.Ignore;
            root.styleSheets.Add(theme);
            root.styleSheets.Add(style);
            Hoi4Sprites.ApplyFont(root);
            layer = tree.Instantiate().Q("event-layer");
            layer.pickingMode = PickingMode.Ignore;
            layer.style.position = Position.Absolute;
            layer.style.left = 0; layer.style.top = 0; layer.style.right = 0; layer.style.bottom = 0;
            Hoi4Sprites.Bind(layer);
            root.Add(layer);

            window = layer.Q("event-window");
            title = layer.Q<Label>("ev-title");
            desc = layer.Q<Label>("ev-desc");
            picture = layer.Q("ev-picture");
            options = layer.Q("ev-options");
            restore = layer.Q<Label>("ev-restore");
            hover = layer.Q<Label>("ev-hover");
            title.enableRichText = desc.enableRichText = hover.enableRichText = true;

            layer.Q("ev-minimize").RegisterCallback<ClickEvent>(_ =>
            {
                if (shown >= 0) minimised.Add(shown);
                Refresh();
            });
            restore.RegisterCallback<ClickEvent>(_ => { minimised.Clear(); Refresh(); });
            var top = layer.Q("ev-top");
            top.RegisterCallback<PointerDownEvent>(e =>
            {
                if (e.button != 0 || e.target != top && e.target != title) return;
                dragging = true;
                dragStart = e.position;
                offsetStart = offset;
                top.CapturePointer(e.pointerId);
            });
            top.RegisterCallback<PointerMoveEvent>(e =>
            {
                if (!dragging) return;
                offset = offsetStart + ((Vector2)e.position - dragStart);
                window.style.translate = new Translate(offset.x, offset.y);
            });
            top.RegisterCallback<PointerUpEvent>(e => { dragging = false; top.ReleasePointer(e.pointerId); });

            Hoi4Events.Instance.OpenChanged += Refresh;
            Refresh();
        }

        static ushort Player
        {
            get
            {
                var player = StarterKit.Initializer.Instance?.PlayerState;
                return player != null && player.HasPlayerCountry ? player.PlayerCountryId : (ushort)0;
            }
        }

        /// <summary>Show the oldest open event that is not minimised (nothing when there is none).</summary>
        void Refresh()
        {
            if (window == null) return;
            var events = Hoi4Events.Instance;
            OpenEvent next = null;
            int hidden = 0;
            minimised.RemoveWhere(id => events.OpenById(id) == null);
            foreach (var o in events.Open)
            {
                if (o.Country != Player) continue;
                if (minimised.Contains(o.Id)) { hidden++; continue; }
                if (next == null) next = o;
            }
            restore.text = hidden == 1 ? "1 event waiting" : $"{hidden} events waiting";
            restore.style.display = hidden > 0 ? DisplayStyle.Flex : DisplayStyle.None;
            hover.style.display = DisplayStyle.None;
            if (next == null)
            {
                shown = -1;
                window.style.display = DisplayStyle.None;
                return;
            }
            if (next.Id == shown && window.style.display == DisplayStyle.Flex) return;
            shown = next.Id;
            Show(next);
        }

        void Show(OpenEvent o)
        {
            var events = Hoi4Events.Instance;
            var e = events.Event(o.Event);
            title.text = Hoi4Text.Rich(Hoi4EventText.Get(Hoi4Events.Choose(e.Titles, o.Country, o.From), o.Country, o.From));
            desc.text = Hoi4Text.Rich(Hoi4EventText.Get(Hoi4Events.Choose(e.Descs, o.Country, o.From), o.Country, o.From));
            string pic = Hoi4Events.Choose(e.Pictures, o.Country, o.From);
            var tex = pic != null ? Hoi4UiAssets.Texture($"{Dir}pictures/{pic}.png", optional: true) : null;
            tex ??= Hoi4UiAssets.Texture(Dir + "pictures/GFX_report_event_001.png", optional: true);
            picture.style.backgroundImage = tex != null ? new StyleBackground(tex) : new StyleBackground(StyleKeyword.None);

            options.Clear();
            foreach (int i in events.Offered(e, o.Country, o.From))
            {
                int option = i;
                var button = Hoi4Sprites.Make("ev-option");
                button.pickingMode = PickingMode.Position;
                var name = new Label { enableRichText = true, pickingMode = PickingMode.Ignore };
                name.AddToClassList("ev-option-name");
                name.text = Hoi4Text.Rich(Hoi4EventText.Get(e.Options[i].Name, o.Country, o.From));
                button.Add(name);
                button.RegisterCallback<ClickEvent>(evt =>
                {
                    gameState.TryExecuteCommand(new ChooseEventOptionCommand { CountryId = o.Country, OpenId = o.Id, Option = option }, out _);
                });
                button.RegisterCallback<PointerEnterEvent>(evt => ShowEffects(e, option, o, evt.position));
                button.RegisterCallback<PointerMoveEvent>(evt => MoveHover(evt.position));
                button.RegisterCallback<PointerLeaveEvent>(_ => hover.style.display = DisplayStyle.None);
                options.Add(button);
            }
            window.style.display = DisplayStyle.Flex;
            offset = Vector2.zero;           // a new event opens in the middle of the screen (the layer centres it)
            window.style.translate = new Translate(0, 0);
        }

        void ShowEffects(EventDef e, int option, OpenEvent o, Vector2 at)
        {
            var d = Hoi4.Scripts.Hoi4Script.Describe(e.Options[option].Effect, o.Country, o.From, e.Index * 16 + option + 1);
            string text = d != null ? Hoi4EffectText.Render(d) : null;
            if (string.IsNullOrEmpty(text)) { hover.style.display = DisplayStyle.None; return; }
            hover.text = text;
            hover.style.display = DisplayStyle.Flex;
            hover.BringToFront();
            MoveHover(at);
        }

        void MoveHover(Vector2 at)
        {
            if (hover.style.display != DisplayStyle.Flex) return;
            Vector2 local = layer.WorldToLocal(at);
            hover.style.left = local.x + 18f;
            hover.style.top = local.y + 18f;
        }
    }
}
