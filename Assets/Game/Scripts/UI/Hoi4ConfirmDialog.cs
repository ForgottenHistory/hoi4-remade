using System;
using System.Collections;
using UnityEngine;
using UnityEngine.UIElements;

namespace Hoi4.UI
{
    /// <summary>
    /// GAME: HOI4's confirmation popup (interface/popupwindow.gui default_confirmation_popup), centred over everything:
    /// a title, a scrolling rich text and Cancel / OK. Used for disbanding divisions and deleting templates. OK (Enter)
    /// runs the action, Cancel (Escape) drops it. Structure is Resources/Hoi4UI/ConfirmDialog.uxml, look is
    /// ConfirmDialogStyle.uss + Hoi4Theme.uss.
    /// </summary>
    public sealed class Hoi4ConfirmDialog : MonoBehaviour
    {
        public static Hoi4ConfirmDialog Instance { get; private set; }

        /// <summary>The dialog is up, or closed this frame (its Escape / Enter shouldn't also reach other screens).</summary>
        public static bool IsOpen => Instance != null && (Instance.open || Instance.closedFrame == Time.frameCount);

        VisualElement dialog, cancel, okButton;
        Label title, text;
        VisualElement flow;   // ShowMarkup's words and text icons, in place of the label
        ScrollView scroll;
        Action onOk;
        bool open;
        int closedFrame = -1;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Spawn()
        {
            if (!Hoi4.Hoi4Scenes.Active) return; // not in other scenes (the engine's StarterKit scene)
            var go = new GameObject("Hoi4ConfirmDialog");
            DontDestroyOnLoad(go);
            go.AddComponent<Hoi4ConfirmDialog>();
        }

        void Awake() => Instance = this;

        IEnumerator Start()
        {
            var tree = Resources.Load<VisualTreeAsset>("Hoi4UI/ConfirmDialog");
            var theme = Resources.Load<StyleSheet>("Hoi4UI/Hoi4Theme");
            var style = Resources.Load<StyleSheet>("Hoi4UI/ConfirmDialogStyle");
            if (tree == null || theme == null || style == null)
            {
                ArchonLogger.LogWarning("Hoi4ConfirmDialog: Resources/Hoi4UI/ConfirmDialog.uxml / ConfirmDialogStyle.uss missing, dialog disabled", "game_ui");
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
            document.sortingOrder = 200; // over every screen
            yield return null;

            var root = document.rootVisualElement;
            root.pickingMode = PickingMode.Ignore;
            root.styleSheets.Add(theme);
            root.styleSheets.Add(style);
            Hoi4Sprites.ApplyFont(root);
            dialog = tree.Instantiate().Q("confirm-dialog");
            Hoi4Sprites.Bind(dialog);
            Hoi4Sprites.Hook(dialog);
            root.Add(dialog);
            title = dialog.Q<Label>("cd-title");
            scroll = dialog.Q<ScrollView>("cd-scroll");
            Hoi4Scrollbar.ApplyAll(dialog); // HOI4's scrollbars
            text = dialog.Q<Label>("cd-text");
            cancel = dialog.Q("cd-cancel");
            okButton = dialog.Q("cd-ok");
            cancel.RegisterCallback<ClickEvent>(_ => Close());
            okButton.RegisterCallback<ClickEvent>(_ => Accept());
            dialog.style.display = DisplayStyle.None;
        }

        /// <summary>Ask: the title (shown in capitals), the text (rich text), what OK does.</summary>
        public void Show(string titleText, string body, Action ok)
        {
            if (dialog == null) return;
            cancel.style.display = DisplayStyle.Flex;
            okButton.style.left = StyleKeyword.Null;
            title.text = titleText.ToUpperInvariant();
            text.text = body;
            text.style.display = DisplayStyle.Flex;
            if (flow != null) flow.style.display = DisplayStyle.None;
            scroll.scrollOffset = Vector2.zero;
            onOk = ok;
            open = true;
            dialog.style.display = DisplayStyle.Flex;
        }

        /// <summary>Ask with a text in HOI4's markup (§ colours, £text icons£): a label can't show pictures, so the
        /// text is laid out a word at a time with its icons (gfx/texticons) in the line, wrapped and centred as
        /// HOI4 does ("...for a total cost of [star]20?").</summary>
        public void ShowMarkup(string titleText, string markup, Action ok)
        {
            if (dialog == null) return;
            Show(titleText, "", ok);
            if (flow == null)
            {
                flow = new VisualElement { pickingMode = PickingMode.Ignore };
                flow.AddToClassList("cd-flow");
                text.parent.Add(flow);
            }
            flow.Clear();
            text.style.display = DisplayStyle.None;
            flow.style.display = DisplayStyle.Flex;

            string rich = Hoi4Text.TooltipRich(markup);
            var open = new System.Collections.Generic.List<string>();   // colour tags open where a word starts
            var word = new System.Text.StringBuilder();
            bool gap = false;   // a space came before the next piece
            void Flush()
            {
                if (word.Length == 0) return;
                string w = word.ToString();
                word.Clear();
                string prefix = string.Concat(open);
                for (int i = w.IndexOf('<'); i >= 0; i = w.IndexOf('<', i + 1))
                {
                    if (string.CompareOrdinal(w, i, "</color>", 0, 8) == 0) { if (open.Count > 0) open.RemoveAt(open.Count - 1); }
                    else if (string.CompareOrdinal(w, i, "<color=", 0, 7) == 0)
                    {
                        int close = w.IndexOf('>', i);
                        if (close > i) open.Add(w.Substring(i, close - i + 1));
                    }
                }
                var label = new Label(prefix + w) { pickingMode = PickingMode.Ignore, enableRichText = true };
                label.AddToClassList("hoi4-label");
                label.AddToClassList("cd-word");
                label.EnableInClassList("gap", gap);
                flow.Add(label);
                gap = false;
            }
            for (int i = 0; i < rich.Length; i++)
            {
                char ch = rich[i];
                if (ch == ' ') { Flush(); gap = true; }
                else if (ch == '\n')
                {
                    Flush();
                    var br = new VisualElement { pickingMode = PickingMode.Ignore };
                    br.AddToClassList("cd-break");
                    flow.Add(br);
                    gap = false;
                }
                else if (ch == global::Utils.Tooltips.IconStart)
                {
                    Flush();
                    int end = rich.IndexOf(global::Utils.Tooltips.IconEnd, i + 1);
                    if (end < 0) break;
                    var tex = Hoi4UiAssets.Texture($"gfx/texticons/{rich.Substring(i + 1, end - i - 1)}.png", optional: true);
                    if (tex != null)
                    {
                        var icon = new VisualElement { pickingMode = PickingMode.Ignore };
                        icon.AddToClassList("cd-icon");
                        icon.EnableInClassList("gap", gap);
                        icon.style.backgroundImage = new StyleBackground(tex);
                        icon.style.width = tex.width;
                        icon.style.height = tex.height;
                        flow.Add(icon);
                        gap = false;
                    }
                    i = end;
                }
                else word.Append(ch);
            }
            Flush();
        }

        /// <summary>Tell: the title and the text with OK alone, centred (HOI4's warnings).</summary>
        public void Notice(string titleText, string body)
        {
            if (dialog == null) return;
            Show(titleText, body, null);
            cancel.style.display = DisplayStyle.None;
            okButton.style.left = 175f; // the two buttons' middle (ConfirmDialogStyle.uss: 90 and 260)
        }

        public void Close()
        {
            if (open) closedFrame = Time.frameCount;
            open = false;
            onOk = null;
            if (dialog != null) dialog.style.display = DisplayStyle.None;
        }

        void Accept()
        {
            var ok = onOk;
            Close();
            ok?.Invoke();
        }

        void Update()
        {
            if (dialog == null) return;
            Hoi4ScrollCapture.Report(this, open ? dialog : null); // the wheel scrolls the text, not the map
            if (!open) return;
            if (Key(KeyCode.Escape)) { Hoi4Escape.Handled(); Close(); }
            else if (Key(KeyCode.Return) || Key(KeyCode.KeypadEnter)) Accept();
        }

        /// <summary>A key press for the popup: it sits over everything, the escape menu's hotkey block included.</summary>
        static bool Key(KeyCode key) => global::Utils.KeyboardFocus.Blocked
            ? Input.GetKeyDown(key) && !global::Utils.KeyboardFocus.IsConsumed(key)
            : global::Utils.KeyboardFocus.KeyDown(key);

        void OnDestroy()
        {
            Hoi4ScrollCapture.Remove(this);
            if (Instance == this) Instance = null;
        }
    }
}
