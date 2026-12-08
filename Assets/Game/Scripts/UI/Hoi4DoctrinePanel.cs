using System.Collections;
using System.Collections.Generic;
using System.Text;
using Core;
using Hoi4.Doctrines;
using Hoi4.Units;
using UnityEngine;
using UnityEngine.UIElements;

namespace Hoi4.UI
{
    /// <summary>
    /// GAME: HOI4's doctrine view (interface/doctrines/doctrines_view.gui's country_doctrine_view), full screen under
    /// the top bar, opened by a doctrine button of the Officer Corps screen, whose place it takes. Frame is
    /// Resources/Hoi4UI/DoctrinePanel.uxml, look is DoctrinePanelStyle.uss + Hoi4Theme.uss; the rest is built here
    /// from HOI4's positions, measured from the view's top centre. Prototype: Tools/prototypes/doctrines/render_doctrines.py
    /// - A tab a folder (land, naval, air, special forces).
    /// - The grand doctrine's button (the folder's colour): its picture and name, or "Select a Grand Doctrine" over
    ///   the darkened view. A click opens the selection list with the folder's grand doctrines.
    /// - A track of the grand doctrine each: its picture and frame, the milestone's icon over the top edge (grey
    ///   until the track is complete), the name, the subdoctrine's button (a click opens the list with the track's
    ///   subdoctrines), the cost change of the folder's doctrines beside an empty one ("-10%"), the mastery gained
    ///   (reserved, while the track has no subdoctrine or is complete), and the subdoctrine's rewards down the
    ///   mastery bar: the mastery each takes, its chess piece and numeral, grey until reached.
    /// - The selection list: the doctrines the country is shown (visible), two columns, each with its picture, name
    ///   and cost in experience (red, the picture grey, when the country lacks it). Picking one previews it: the
    ///   title and description become its own, and the view shows it in place: a grand doctrine's tracks in grey
    ///   with the milestones glowing, a subdoctrine's rewards glowing. Unlock buys the picked one
    ///   (BuyDoctrineCommand) and closes the list; replacing a doctrine asks first, as its mastery is lost.
    /// - Not in yet: the tooltips, the details button, dragging the list, the track lock (a track's `active`).
    /// What is shown is rebuilt when it changes: the country's doctrines, mastery and experience, the picks.
    /// Checked four times a real second (a presentation throttle, not game time).
    /// </summary>
    public sealed class Hoi4DoctrinePanel : MonoBehaviour
    {
        const float RefreshSeconds = 0.25f;
        const string Dir = "gfx/interface/doctrines/";
        const int TrackWidth = 424, TracksY = 145;   // @doctrine_track_width, tracks_container's y
        const int Grand = -1, Closed = -2;           // the list's target: a track's index, or these
        static readonly string[] XpNames = { "army", "navy", "air" };
        static readonly Color Good = new Color32(60, 200, 60, 255), Bad = new Color32(231, 30, 30, 255);

        public static Hoi4DoctrinePanel Instance { get; private set; }
        public static bool IsOpen => Instance != null && Instance.open;
        /// <summary>Frame the view last took an Escape (the Officer Corps screen under it leaves that one alone).</summary>
        public static int EscapeFrame { get; private set; } = -1;

        UIDocument document;
        VisualElement panel, tabs, dark, layer, listLayer;
        ScrollView scroll;
        readonly Dictionary<string, VisualElement> tabButtons = new Dictionary<string, VisualElement>();
        bool open;
        float nextRefresh;
        string folder = "land";
        int target = Closed;        // what the selection list picks for
        string picked;              // the list's picked doctrine (previewed), null: none
        string shownView, shownList;
        readonly StringBuilder key = new StringBuilder();
        // the previews' glows: (the frame shown, the one it blends into)
        readonly List<(VisualElement now, VisualElement next)> glows = new List<(VisualElement, VisualElement)>();
        int glowFrame = -1;
        const int PanelTop = 82, ViewTop = 82 + 40 + 15;   // the window under the top bar; the layer's origin under the screen's top
        Vector2 listMoved;                  // how far the list window was dragged from where it opens
        bool listDragging;
        bool details;                       // the list's details button: its tooltips list what mastery unlocks
        Hoi4Doctrines.GrandDef viewGrand;   // the grand doctrine the view shows (held or previewed)
        const float GlowFrameSeconds = 3f;
        const float GlowStrength = 0.5f;   // HOI4's glow is faint

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Spawn()
        {
            if (!Hoi4.Hoi4Scenes.Active) return; // not in other scenes (the engine's StarterKit scene)
            var go = new GameObject("Hoi4DoctrinePanel");
            DontDestroyOnLoad(go);
            go.AddComponent<Hoi4DoctrinePanel>();
        }

        void Awake() => Instance = this;

        IEnumerator Start()
        {
            while (Engine.ArchonEngine.Instance == null || Engine.ArchonEngine.Instance.GameState == null)
                yield return null;

            var tree = Resources.Load<VisualTreeAsset>("Hoi4UI/DoctrinePanel");
            var theme = Resources.Load<StyleSheet>("Hoi4UI/Hoi4Theme");
            var style = Resources.Load<StyleSheet>("Hoi4UI/DoctrinePanelStyle");
            if (tree == null || theme == null || style == null)
            {
                ArchonLogger.LogWarning("Hoi4DoctrinePanel: Resources/Hoi4UI/DoctrinePanel.uxml or its stylesheets are missing, doctrine view disabled", "game_ui");
                yield break;
            }
            PanelSettings settings = null;
            foreach (var doc in FindObjectsByType<UIDocument>())
                if (doc.panelSettings != null) { settings = doc.panelSettings; break; }
            if (settings == null)
            {
                ArchonLogger.LogWarning("Hoi4DoctrinePanel: no UIDocument panel settings in the scene, doctrine view disabled", "game_ui");
                yield break;
            }
            document = gameObject.AddComponent<UIDocument>();
            document.panelSettings = settings;
            document.sortingOrder = 47; // over the Officer Corps screen, under the top bar
            yield return null;

            var root = document.rootVisualElement;
            root.pickingMode = PickingMode.Ignore;
            root.styleSheets.Add(theme);
            root.styleSheets.Add(style);
            Hoi4Sprites.ApplyFont(root);

            var made = tree.Instantiate().Q("doctrine-panel");
            Hoi4Sprites.Bind(made);
            root.Add(made);
            tabs = made.Q("dv-tabs");
            dark = made.Q("dv-dark");
            layer = made.Q("dv-layer");
            listLayer = made.Q("dv-list");
            scroll = made.Q<ScrollView>("dv-scroll");
            scroll.mouseWheelScrollSize = 70f; // scroll_wheel_factor
            Hoi4Scrollbar.Apply(scroll);
            made.Q("dv-close").RegisterCallback<ClickEvent>(_ => Close());
            // the list's place depends on the view's width
            scroll.contentViewport.RegisterCallback<GeometryChangedEvent>(_ => shownList = null);
            panel = made;
        }

        void OnDestroy()
        {
            if (Instance == this) Instance = null;
            Hoi4ScrollCapture.Remove(this);
        }

        static ushort Player
        {
            get
            {
                var p = StarterKit.Initializer.Instance?.PlayerState;
                return p != null && p.HasPlayerCountry ? p.PlayerCountryId : (ushort)0;
            }
        }

        /// <summary>A HOI4 text, or the fallback when the converter's texts lack it.</summary>
        static string Text(string textKey, string fallback)
        {
            string s = Hoi4Text.Get(textKey);
            return string.IsNullOrEmpty(s) || s == textKey ? fallback : s;
        }

        // ---- open / close -----------------------------------------------------------------------------

        /// <summary>A doctrine button of the Officer Corps screen: the view on that folder.</summary>
        public void Open(string onFolder)
        {
            if (panel == null || Player == 0 || !Hoi4Doctrines.Ready) return;
            Hoi4LeftPanels.CloseAll();  // the Officer Corps screen it was opened from, too
            if (tabButtons.Count == 0) BuildTabs();
            if (tabButtons.ContainsKey(onFolder)) folder = onFolder;
            open = true;
            panel.style.display = DisplayStyle.Flex;
            target = Closed;
            picked = null;
            listMoved = Vector2.zero;
            listDragging = false;
            shownView = shownList = null;
            scroll.scrollOffset = Vector2.zero;
            ShowTabs();
            nextRefresh = 0f;
        }

        public void Close()
        {
            open = false;
            if (panel != null) panel.style.display = DisplayStyle.None;
        }

        void BuildTabs()
        {
            int i = 0;
            foreach (string f in Hoi4Doctrines.Folders)
            {
                string name = f;
                var b = new VisualElement { pickingMode = PickingMode.Position };
                b.AddToClassList("spr");
                b.AddToClassList("dv-tab");
                b.AddToClassList("hoi4-button");
                b.style.left = 16 + i++ * 256;
                b.Add(MakeLabel(Hoi4Doctrines.FolderName(f), "center", "dv-tab-name"));
                b.RegisterCallback<ClickEvent>(_ =>
                {
                    if (folder == name) return;
                    folder = name;
                    target = Closed;
                    picked = null;
                    scroll.scrollOffset = Vector2.zero;
                    ShowTabs();
                    nextRefresh = 0f;
                });
                tabs.Add(b);
                tabButtons[f] = b;
            }
        }

        void ShowTabs()
        {
            foreach (var kv in tabButtons)
                Hoi4Sprites.Apply(kv.Value, $"{Dir}tab_{kv.Key}_{(kv.Key == folder ? 0 : 1)}.png");
        }

        /// <summary>Open the selection list for the grand doctrine (Grand) or a track; the same again closes it.</summary>
        void ToggleList(int forTarget)
        {
            target = target == forTarget ? Closed : forTarget;
            // it opens on the doctrine held: the grand doctrine, or the track's subdoctrine
            picked = null;
            if (target == Grand) picked = Hoi4Doctrines.GrandOf(Player, folder);
            else if (target >= 0)
            {
                var tracks = Hoi4Doctrines.TracksOf(Player, folder);
                if (target < tracks.Count) picked = tracks[target].Sub;
            }
            listMoved = Vector2.zero;   // it opens where it belongs again
            nextRefresh = 0f;
        }

        // ---- update -----------------------------------------------------------------------------------

        void Update()
        {
            if (panel == null) return;
            if (!Core.Systems.SimulationThread.IsStateAvailable) return; // the hours are still running: this frame reads no game state
            if (Player == 0 || Hoi4.War.Hoi4War.Instance?.Conference != null)
            {
                if (open) Close();
                return;
            }
            if (open && !Hoi4ConfirmDialog.IsOpen && global::Utils.KeyboardFocus.KeyDown(KeyCode.Escape))
            {
                EscapeFrame = Time.frameCount;
                Hoi4Escape.Handled();
                if (target != Closed) ToggleList(target); // the list first, like HOI4
                else Close();
            }
            Hoi4ScrollCapture.ReportFullScreen(this, open);   // no zoom, no edge scrolling under the view
            if (!open) return;
            if (Time.unscaledTime >= nextRefresh)
            {
                nextRefresh = Time.unscaledTime + RefreshSeconds;
                Refresh(Player);
            }
            AnimateGlows();
        }

        /// <summary>GFX_ongoing_generic_glow_yellow: three frames, each blended slowly into the next, like the
        /// Officer Corps' spirit glow. Every frame, in real time.</summary>
        void AnimateGlows()
        {
            if (glows.Count == 0) return;
            float t = Time.unscaledTime / GlowFrameSeconds;
            int frame = (int)t % 3;
            float blend = t - Mathf.Floor(t);
            bool newFrame = frame != glowFrame;
            glowFrame = frame;
            foreach (var (now, next) in glows)
            {
                if (newFrame)
                {
                    Hoi4Sprites.Apply(now, $"{Dir}glow_{frame}.png");
                    Hoi4Sprites.Apply(next, $"{Dir}glow_{(frame + 1) % 3}.png");
                }
                now.style.opacity = (1f - blend) * GlowStrength;
                next.style.opacity = blend * GlowStrength;
            }
        }

        /// <summary>A preview's glow: two sprites, animated by AnimateGlows.</summary>
        void AddGlow(VisualElement parent, float x, float y, float w, float h)
        {
            var now = Sprite(null, x, y, w, h);
            var next = Sprite(null, x, y, w, h);
            parent.Add(now);
            parent.Add(next);
            glows.Add((now, next));
            glowFrame = -1;   // their sprites are set at the next frame
        }

        void Refresh(ushort country)
        {
            string grand = Hoi4Doctrines.GrandOf(country, folder);
            var tracks = Hoi4Doctrines.TracksOf(country, folder);
            if (target >= tracks.Count) { target = Closed; picked = null; }
            var time = Engine.ArchonEngine.Instance?.GameState?.Time;
            ulong day = time != null ? time.CurrentTick / 24 : 0;

            key.Clear().Append(country).Append('/').Append(folder).Append('/').Append(grand).Append('/');
            foreach (var t in tracks)
                key.Append(t.Track).Append(':').Append(t.Sub).Append(':').Append(t.Rewards).Append(':')
                   .Append(t.Mastery.ToInt()).Append(':').Append(t.Banked.ToInt()).Append(',');
            key.Append('/').Append(target).Append('/').Append(picked).Append('/')
               .Append(Hoi4Doctrines.CostChange(country, folder).ToString("F3"));
            string view = key.ToString();
            if (view != shownView)
            {
                shownView = view;
                BuildView(country, grand, tracks);
            }
            // the list also follows the experience (what the country can afford) and the day (the triggers)
            key.Append('/').Append(day);
            for (int k = 0; k < 3; k++) key.Append('/').Append(Hoi4Experience.Of(country, (Hoi4Experience.Kind)k).ToInt());
            string list = key.ToString();
            if (list != shownList && !listDragging)
            {
                shownList = list;
                BuildList(country, grand, tracks);
            }
        }

        // ---- pieces -----------------------------------------------------------------------------------

        static VisualElement Sprite(string file, float x, float y, float w, float h)
        {
            var e = new VisualElement { pickingMode = PickingMode.Ignore };
            e.AddToClassList("spr");
            e.style.left = x;
            e.style.top = y;
            e.style.width = w;
            e.style.height = h;
            if (file != null) Hoi4Sprites.Apply(e, file);
            return e;
        }

        static Label MakeLabel(string text, params string[] classes)
        {
            var l = new Label(text) { pickingMode = PickingMode.Ignore };
            l.AddToClassList("hoi4-label");
            foreach (string c in classes) l.AddToClassList(c);
            return l;
        }

        static Label Placed(string text, float x, float y, float w, float h, params string[] classes)
        {
            var l = MakeLabel(text, classes);
            l.style.left = x;
            l.style.top = y;
            l.style.width = w;
            l.style.height = h;
            return l;
        }

        /// <summary>A doctrine's picture (64 x 64), grey when asked.</summary>
        static VisualElement Picture(string doctrine, float x, float y, bool grey = false)
        {
            var e = Sprite(null, x, y, 64, 64);
            string path = $"{Dir}icon_{doctrine}.png";
            var tex = grey ? Hoi4UiAssets.Grey(path) : Hoi4UiAssets.Texture(path, optional: true);
            if (tex != null) e.style.backgroundImage = new StyleBackground(tex);
            return e;
        }

        // ---- the view ---------------------------------------------------------------------------------

        void BuildView(ushort country, string grand, IReadOnlyList<Hoi4Doctrines.TrackState> tracks)
        {
            layer.Clear();
            glows.Clear();
            int colour = Mathf.Clamp(Hoi4Doctrines.FolderColor(folder), 1, 4);
            // what the list previews: another grand doctrine, or a subdoctrine in its track
            string previewGrand = target == Grand && picked != null && picked != grand ? picked : null;
            var shown = Hoi4Doctrines.Grand(previewGrand ?? grand);
            bool previewing = previewGrand != null;
            dark.style.display = shown == null ? DisplayStyle.Flex : DisplayStyle.None;

            // grand_doctrine (-100, 40), 200 x 100: the button at (-225, -20) from its top centre, the picture at
            // (-32, -11), the name 10 under its centre
            var button = Sprite($"{Dir}grand_frame_{colour - 1}.png", -225, 20, 450, 130);
            button.pickingMode = PickingMode.Position;
            button.AddToClassList("hoi4-button");
            button.RegisterCallback<ClickEvent>(_ => ToggleList(Grand));
            string shownId = shown?.Id;
            viewGrand = shown;
            Utils.Tooltips.Set(button, () => Hoi4DoctrineText.GrandButton(country, shownId));
            layer.Add(button);
            if (shown != null) layer.Add(Picture(shown.Id, -32, 29));
            layer.Add(Placed((shown != null ? shown.Name : Text("NO_GRAND_DOCTRINE_PROMPT", "Select a Grand Doctrine")).ToUpperInvariant(),
                             -200, 96, 400, 30, "center", "dv-header"));
            if (shown == null)
            {
                // no_grand_doctrine_info: the header at y 330, the text at y 430, 400 wide
                layer.Add(Placed(Text("NO_GRAND_DOCTRINE_ASSIGNED", "No Grand Doctrine assigned").ToUpperInvariant(),
                                 -200, 330, 400, 30, "center", "dv-none-title"));
                layer.Add(Placed(Hoi4Text.Rich(Text("GRAND_DOCTRINE_BENEFIT_DESCRIPTION", "")), -200, 430, 400, 140, "dv-wrap", "dv-none-text"));
                return;
            }

            double costChange = Hoi4Doctrines.CostChange(country, folder);
            int x0 = TracksX(shown.Tracks.Length);
            for (int i = 0; i < shown.Tracks.Length; i++)
            {
                var state = !previewing && i < tracks.Count ? tracks[i] : null;
                string previewSub = !previewing && target == i && picked != null && picked != state?.Sub ? picked : null;
                layer.Add(Track(country, i, shown.Tracks[i], x0 + i * TrackWidth, colour, previewing, state, previewSub, costChange));
            }
        }

        /// <summary>The tracks' left edge from the view's centre: the row centred, 8 left of that as HOI4 draws it.</summary>
        static int TracksX(int count) => -(TrackWidth * count) / 2 - 8;

        /// <summary>doctrine_track_item (424 x 764): the content at (20, 80), 384 wide.</summary>
        VisualElement Track(ushort country, int index, string track, int x, int colour, bool previewing, Hoi4Doctrines.TrackState state,
                            string previewSub, double costChange)
        {
            var e = new VisualElement { pickingMode = PickingMode.Ignore };
            e.AddToClassList("dv-abs");
            e.style.left = x;
            e.style.top = TracksY;
            const int cx = 20, cy = 80;
            var sub = Hoi4Doctrines.Sub(previewSub ?? state?.Sub);
            bool preview = previewSub != null;

            // the track's picture, 380 wide to fill the frame (HOI4's are 360 x 660), under the frame at (-8, -8)
            var clip = new VisualElement { pickingMode = PickingMode.Ignore };
            clip.AddToClassList("dv-clip");
            clip.style.left = cx - 5;
            clip.style.top = cy + 10;
            clip.style.width = 380;
            clip.style.height = 676;
            var bg = Hoi4UiAssets.Texture($"{Dir}track_{track}_bg.png", optional: true);
            if (bg != null)
            {
                var picture = Sprite(null, 0, 0, 380, bg.width <= 400 ? bg.height : Mathf.Round(bg.height * 380f / bg.width));
                picture.style.backgroundImage = new StyleBackground(bg);
                clip.Add(picture);
            }
            e.Add(clip);
            e.Add(Sprite($"{Dir}track_frame_{(previewing ? 1 : 0)}.png", cx - 8, cy - 8, 400, 704));

            // milestone (-40, 0) from the top centre: the glow of a preview, the decor at (-150, -1), the icon at (-11, 6)
            if (previewing) AddGlow(e, 108, -38, 211, 172);
            e.Add(Sprite($"{Dir}track_{track}_decor_{(previewing ? 1 : 0)}.png", 22, -1, 382, 82));
            var milestone = Sprite($"{Dir}track_{track}_icon_{(state != null && state.Complete ? 0 : 1)}.png", 161, 6, 106, 83);
            milestone.pickingMode = PickingMode.Position;
            var ofGrand = viewGrand;
            bool reachedMilestone = state != null && state.Complete;
            Utils.Tooltips.Set(milestone, () => Hoi4DoctrineText.Milestone(country, ofGrand, index, reachedMilestone));
            e.Add(milestone);
            e.Add(Placed((Hoi4Doctrines.TrackOf(track)?.Name ?? track).ToUpperInvariant(), cx + 192 - 130, cy + 24, 260, 52,
                         "center", "dv-wrap", "dv-header"));

            // the rewards, from (18, 180) of the content, 88 apart, under the subdoctrine's button: a reward_item is
            // 72 wide in the middle
            if (sub != null)
            {
                const int ix = cx + 18 + 175 - 36, ry0 = cy + 180;
                // a previewed subdoctrine starts with the track's reserved mastery: its bar shows how far that gets
                double mastery = state == null ? 0 : preview ? state.Banked.ToDouble() : state.Mastery.ToDouble();
                int reached = preview || state == null ? 0 : state.Rewards;
                // the bar, first: a reward's stretch runs down to the middle of its mastery label, filled as far as
                // the mastery got
                double need = 0;
                for (int n = 0; n < sub.Rewards.Length; n++)
                {
                    int by = ry0 + n * 88 - 11;
                    double before = need;
                    need += sub.Rewards[n].Mastery.ToDouble();
                    e.Add(Sprite(Dir + "bar_bg.png", ix + 19, by, 32, 88));
                    float share = need > before ? Mathf.Clamp01((float)((mastery - before) / (need - before))) : 0f;
                    if (n < reached) share = 1f;
                    if (share <= 0f) continue;
                    var fill = new VisualElement { pickingMode = PickingMode.Ignore };
                    fill.AddToClassList("dv-clip");
                    // only the bar's inside (x 7..24 of the sprite): its border lines stay the bar's own
                    fill.style.left = ix + 19 + 7;
                    fill.style.top = by;
                    fill.style.width = 18;
                    fill.style.height = Mathf.Max(2f, Mathf.Round(88 * share));
                    var arrow = Sprite($"{Dir}bar_{folder}.png", -7, 0, 32, 88);
                    // a preview's start is only hinted: the arrow dark
                    if (preview) arrow.style.unityBackgroundImageTintColor = new Color(0.3f, 0.3f, 0.3f);
                    fill.Add(arrow);
                    e.Add(fill);
                }
                need = 0;
                for (int n = 0; n < sub.Rewards.Length; n++)
                {
                    int ry = ry0 + n * 88;
                    need += sub.Rewards[n].Mastery.ToDouble();
                    bool got = n < reached;
                    // odd rewards left of the bar, even ones right: the piece (-94 | 60, 20), the numeral (-98 | 125, 64)
                    bool left = n % 2 == 0;
                    int rx = ix + (left ? -94 : 60);
                    int piece = Mathf.Min(n, 4);
                    if (preview) AddGlow(e, rx - 16, ry + 11, 141, 115);
                    var frame = Sprite($"{Dir}reward_frame_{2 * (colour - 1) + (got ? 0 : 1)}.png", rx, ry + 20, 100, 88);
                    frame.pickingMode = PickingMode.Position;
                    var reward = sub.Rewards[n];
                    double at = need;
                    bool starts = preview && mastery >= need;
                    Utils.Tooltips.Set(frame, () => Hoi4DoctrineText.Reward(country, reward, got, at, starts));
                    e.Add(frame);
                    e.Add(Sprite($"{Dir}reward_icon_{(got ? 0 : 5) + piece}.png", rx, ry + 20, 100, 88));
                    e.Add(Sprite($"{Dir}level_{piece}.png", ix + (left ? -98 : 125), ry + 64, 46, 46));
                    e.Add(Sprite($"{Dir}amount_{(got ? colour : 0)}.png", ix + 7, ry + 65, 55, 25));
                    e.Add(Placed(need.ToString("0"), ix + 7, ry + 65, 55, 24, "center", "dv-number"));
                }
            }

            // sub_doctrine (-100, 115) from the content's top centre, 200 x 100: the button at (-118, -36), the
            // picture at (-31, -33), the name 26 above its centre
            const int sx = cx + 192 - 100, sy = cy + 115;
            // bonus_container (-195, -2) from the right, under the button (its end goes behind the circle): what the folder's doctrines cost more or less, on an empty track
            if (!previewing && sub == null && System.Math.Abs(costChange) >= 0.005)
            {
                e.Add(Sprite(Dir + "bonus_3.png", sx + 5, sy - 2, 72, 29));
                var bonus = Placed((costChange > 0 ? "+" : "") + (costChange * 100).ToString("0") + "%", sx + 5 + 26, sy - 2, 44, 22,
                                   "center", "dv-bonus-text");
                bonus.style.color = costChange < 0 ? Good : Bad;
                e.Add(bonus);
            }
            var button = Sprite(previewing ? Dir + "sub_frame_grey.png" : $"{Dir}sub_frame_{colour - 1}.png", sx + 100 - 118, sy - 36, 237, 110);
            if (!previewing)
            {
                button.pickingMode = PickingMode.Position;
                button.AddToClassList("hoi4-button");
                button.RegisterCallback<ClickEvent>(_ => ToggleList(index));
            }
            string subId = sub?.Id;
            if (!previewing) Utils.Tooltips.Set(button, () => Hoi4DoctrineText.SubButton(country, subId));
            e.Add(button);
            if (!previewing && sub == null && System.Math.Abs(costChange) >= 0.005)
            {
                // the tab lies under the button's sprite: its part left of the circle, hovered, over the button
                var tab = new VisualElement { pickingMode = PickingMode.Position };
                tab.AddToClassList("dv-abs");
                tab.style.left = sx + 5;
                tab.style.top = sy - 2;
                tab.style.width = 62;
                tab.style.height = 22;
                string ofFolder = folder;
                Utils.Tooltips.Set(tab, () => Hoi4DoctrineText.CostChange(country, ofFolder));
                e.Add(tab);
            }
            if (sub != null)
            {
                e.Add(Picture(sub.Id, sx + 100 - 31, sy - 33));
                e.Add(Placed(sub.Name, sx, sy + 50 - 26, 200, 40, "center", "dv-wrap", "dv-sub-name"));
            }
            // mastery_text_container (232, 96): the mastery gained, or reserved for the next subdoctrine
            double amount = state == null ? 0 : state.Sub != null && !state.Complete ? state.Mastery.ToDouble() : state.Banked.ToDouble();
            e.Add(Sprite(Dir + "amount_big.png", cx + 232, cy + 96, 68, 32));
            var box = new VisualElement { pickingMode = state != null ? PickingMode.Position : PickingMode.Ignore };
            if (state != null) Utils.Tooltips.Set(box, () => Hoi4DoctrineText.Mastery(country, state), live: true);
            box.AddToClassList("dv-mastery");
            box.style.left = cx + 232;
            box.style.top = cy + 96;
            var icon = new VisualElement { pickingMode = PickingMode.Ignore };
            icon.AddToClassList("dv-mastery-icon");
            var tex = Hoi4UiAssets.Texture("gfx/texticons/doctrine_mastery.png", optional: true);
            if (tex != null)
            {
                icon.style.backgroundImage = new StyleBackground(tex);
                icon.style.width = tex.width;
                icon.style.height = tex.height;
            }
            box.Add(icon);
            box.Add(MakeLabel(System.Math.Floor(amount).ToString("0"), "dv-mastery-value"));
            e.Add(box);
            return e;
        }

        // ---- the selection list -----------------------------------------------------------------------

        void BuildList(ushort country, string grand, IReadOnlyList<Hoi4Doctrines.TrackState> tracks)
        {
            listLayer.Clear();
            if (target == Closed) return;
            bool forGrand = target == Grand;
            var options = new List<string>();
            string held;
            if (forGrand)
            {
                held = grand;
                foreach (var g in Hoi4Doctrines.Grands)
                    if (g.Folder == folder && (g.Id == held || Hoi4Doctrines.IsVisible(country, g.Id))) options.Add(g.Id);
            }
            else
            {
                var t = tracks[target];
                held = t.Sub;
                foreach (var s in Hoi4Doctrines.Subs)
                    if (System.Array.IndexOf(s.Tracks, t.Track) >= 0 && (s.Id == held || Hoi4Doctrines.IsVisible(country, s.Id)))
                        options.Add(s.Id);
            }
            if (picked != null && !options.Contains(picked)) picked = null;

            var w = new VisualElement { pickingMode = PickingMode.Position };
            w.AddToClassList("dv-list-window");
            // where it opens: in the middle of the screen (the layer's origin is the view's top centre, ViewTop under
            // the screen's top); under the bar while there is no grand doctrine, as HOI4 shows it then
            float screen = panel.resolvedStyle.height + PanelTop;
            w.style.left = -280;
            w.style.top = forGrand && grand == null || float.IsNaN(screen) || screen <= 0
                ? 172 : Mathf.Max(0f, Mathf.Round((screen - 576) / 2f) - ViewTop);
            w.style.left = w.style.left.value.value + listMoved.x;
            w.style.top = w.style.top.value.value + listMoved.y;
            w.Add(Hoi4Sprites.Make("dv-list-bg"));
            // moveable: dragged by its header
            var header = new VisualElement { pickingMode = PickingMode.Position };
            header.AddToClassList("dv-list-header");
            Vector2 dragStart = default, movedStart = default, placed = default;
            header.RegisterCallback<PointerDownEvent>(e =>
            {
                if (e.button != 0) return;
                listDragging = true;
                dragStart = e.position;
                movedStart = listMoved;
                placed = new Vector2(w.resolvedStyle.left, w.resolvedStyle.top);
                header.CapturePointer(e.pointerId);
            });
            header.RegisterCallback<PointerMoveEvent>(e =>
            {
                if (!listDragging) return;
                var by = (Vector2)e.position - dragStart;
                listMoved = movedStart + by;
                w.style.left = placed.x + by.x;
                w.style.top = placed.y + by.y;
            });
            header.RegisterCallback<PointerUpEvent>(e =>
            {
                listDragging = false;
                header.ReleasePointer(e.pointerId);
            });
            header.RegisterCallback<PointerCaptureOutEvent>(_ => listDragging = false);
            w.Add(header);
            string name = picked != null ? Name(picked) : null;
            string title = name ?? Text(forGrand ? "GRAND_DOCTRINE_SELECTION_TITLE" : "SUB_DOCTRINE_SELECTION_TITLE",
                                        forGrand ? "Select a Grand Doctrine" : "Select a Subdoctrine");
            string desc = picked != null ? Hoi4Doctrines.Grand(picked)?.Desc ?? Hoi4Doctrines.Sub(picked)?.Desc
                : Text(forGrand ? "GRAND_DOCTRINE_DESCRIPTION" : "SUBDOCTRINE_DESCRIPTION", "");
            w.Add(MakeLabel(title.ToUpperInvariant(), "center", "dv-list-title"));
            w.Add(Hoi4Sprites.Make("dv-paper", "dv-list-desc-bg"));
            w.Add(MakeLabel(Hoi4Loc.Fill(desc ?? "", country), "dv-wrap", "dv-list-desc"));
            w.Add(Hoi4Sprites.Make("dv-paper", "dv-list-paper"));

            var entries = new VisualElement { pickingMode = PickingMode.Ignore };
            entries.AddToClassList("dv-entries");
            foreach (string id in options) entries.Add(Entry(country, id, id == held));
            w.Add(entries);

            var close = Hoi4Sprites.Make("dv-list-close", "hoi4-button");
            close.pickingMode = PickingMode.Position;
            close.RegisterCallback<ClickEvent>(_ => ToggleList(target));
            w.Add(close);
            // details_button: frame 1 while on; the entries' tooltips then list what mastery or the milestones unlock
            var detailsButton = Hoi4Sprites.Make("dv-details", "hoi4-button");
            detailsButton.EnableInClassList("on", details);
            detailsButton.pickingMode = PickingMode.Position;
            Utils.Tooltips.Set(detailsButton, () => details
                ? Text("DOCTRINE_DETAILS_BUTTON_DISABLE", "§GClick§! to disable showing additional doctrine details")
                : Text("DOCTRINE_DETAILS_BUTTON_ENABLE", "§GClick§! to enable showing additional doctrine details"));
            detailsButton.RegisterCallback<ClickEvent>(_ =>
            {
                details = !details;
                shownList = null;
                nextRefresh = 0f;
            });
            w.Add(detailsButton);
            w.Add(Hoi4Sprites.Make("dv-details-icon"));

            if (picked != null && picked != held)   // nothing to unlock on the one held
            {
                int trackIndex = forGrand ? -1 : target;
                bool can = Hoi4Doctrines.CanBuy(country, picked, trackIndex, out _);
                var unlock = Hoi4Sprites.Make("dv-unlock");
                unlock.EnableInClassList("off", !can);
                // UNLOCK_DOCTRINE_TEXT "Unlock $COST|H$": the word, then the cost with its star
                string word = Text("UNLOCK_DOCTRINE_TEXT", "Unlock $COST|H$");
                int cut = word.IndexOf('$');
                unlock.Add(MakeLabel((cut >= 0 ? word.Substring(0, cut) : word).Trim(), "dv-unlock-text"));
                AddCost(unlock, country, picked, plain: true);
                if (can)
                {
                    unlock.pickingMode = PickingMode.Position;
                    unlock.AddToClassList("hoi4-button");
                    string doctrine = picked;
                    unlock.RegisterCallback<ClickEvent>(_ => Unlock(country, doctrine, trackIndex, held));
                }
                w.Add(unlock);
            }
            listLayer.Add(w);
        }

        static string Name(string doctrine) => Hoi4Doctrines.Grand(doctrine)?.Name ?? Hoi4Doctrines.Sub(doctrine)?.Name ?? doctrine;

        /// <summary>The experience star and the cost; red when the country lacks it (plain: always the gold).</summary>
        static bool AddCost(VisualElement parent, ushort country, string doctrine, bool plain = false)
        {
            int cost = Hoi4Doctrines.Cost(country, doctrine, out var kind);
            bool afford = Hoi4Experience.Of(country, kind) >= Core.Data.FixedPoint64.FromInt(cost);
            var star = new VisualElement { pickingMode = PickingMode.Ignore };
            star.AddToClassList("dv-cost-star");
            Hoi4Sprites.Apply(star, $"gfx/interface/officers/xp_{XpNames[(int)kind]}.png");
            parent.Add(star);
            var value = MakeLabel(cost.ToString(), "dv-cost-value");
            value.EnableInClassList("short", !afford && !plain);
            parent.Add(value);
            return afford;
        }

        /// <summary>doctrine_list_item: the button, the picked one's frame, the picture, the name (a cross before it
        /// when the country may not take it), the cost (not of the one held) and the theorists who favour it.</summary>
        VisualElement Entry(ushort country, string doctrine, bool held)
        {
            var e = new VisualElement { pickingMode = PickingMode.Position };
            e.AddToClassList("dv-entry");
            e.Add(Hoi4Sprites.Make("dv-entry-bg"));
            if (doctrine == picked) e.Add(Hoi4Sprites.Make("dv-entry-selected"));
            var cost = new VisualElement { pickingMode = PickingMode.Ignore };
            cost.AddToClassList("dv-cost");
            bool afford = AddCost(cost, country, doctrine);
            bool available = held || Hoi4Doctrines.IsAvailable(country, doctrine);
            // the picture in grey when the country can't pay for it or may not take it
            e.Add(Picture(doctrine, 10, 4, !held && (!afford || !available)));
            var name = new VisualElement { pickingMode = PickingMode.Ignore };
            name.AddToClassList("dv-entry-name-row");
            if (!available)
            {
                var cross = new VisualElement { pickingMode = PickingMode.Ignore };
                cross.AddToClassList("dv-entry-cross");
                Hoi4Sprites.Apply(cross, "gfx/texticons/trigger_no.png");
                name.Add(cross);
            }
            name.Add(MakeLabel(Name(doctrine), "center", "dv-wrap", "dv-entry-name"));
            e.Add(name);
            if (!held) e.Add(cost);
            Utils.Tooltips.Set(e, () => Hoi4DoctrineText.Entry(country, doctrine, details));

            // main_advisor_window (-44, 5) and extra_advisor_window (-38, 8) from the upper right: the theorists whose
            // trait speeds this doctrine's mastery, the portraits at (2, 2), scale 0.6; the second behind the first
            var favouring = Hoi4DoctrineText.Favouring(country, doctrine);
            if (favouring.Count > 0)
            {
                var advisors = new VisualElement { pickingMode = PickingMode.Position };
                advisors.AddToClassList("dv-entry-advisors");
                for (int i = Mathf.Min(favouring.Count, 2) - 1; i >= 0; i--)
                {
                    var portrait = new VisualElement { pickingMode = PickingMode.Ignore };
                    portrait.AddToClassList("dv-entry-advisor");
                    portrait.style.left = i == 0 ? 2 : 8;
                    portrait.style.top = i == 0 ? 2 : 5;
                    var tex = Hoi4UiAssets.Texture("gfx/leaders/advisors/" + Hoi4.Characters.Hoi4Characters.Key(favouring[i].id) + ".png", optional: true);
                    if (tex != null) portrait.style.backgroundImage = new StyleBackground(tex);
                    advisors.Add(portrait);
                }
                Utils.Tooltips.Set(advisors, () => Hoi4DoctrineText.FavourTooltip(favouring));
                e.Add(advisors);
            }
            e.RegisterCallback<ClickEvent>(_ =>
            {
                picked = picked == doctrine ? null : doctrine;
                nextRefresh = 0f;
            });
            return e;
        }

        /// <summary>Buy the picked doctrine and close the list; replacing one asks first: its mastery is lost.</summary>
        void Unlock(ushort country, string doctrine, int trackIndex, string held)
        {
            var gs = Engine.ArchonEngine.Instance?.GameState;
            if (gs == null) return;
            void Buy()
            {
                if (!gs.TryExecuteCommand(new BuyDoctrineCommand { CountryId = country, Doctrine = doctrine, TrackIndex = trackIndex }, out _)) return;
                target = Closed;
                picked = null;
                nextRefresh = 0f;
            }
            if (held == null || held == doctrine || Hoi4ConfirmDialog.Instance == null) { Buy(); return; }
            string text = $"Replace §H{Name(held)}§! with §H{Name(doctrine)}§!?\n\n"
                          + (trackIndex < 0 ? Text("SWITCH_GRAND_DOCTRINE_MASTERY_RESET", "§RAll Mastery is reset when switching Grand Doctrine.§!")
                                            : $"§RThe Mastery gained in {Name(held)} is lost.§!");
            Hoi4ConfirmDialog.Instance.ShowMarkup(Name(doctrine), text, Buy);
        }
    }
}
