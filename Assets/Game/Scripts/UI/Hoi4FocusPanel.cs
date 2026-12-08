using System.Collections;
using System.Collections.Generic;
using System.IO;
using Core;
using Core.Loaders;
using Core.Modding;
using Hoi4.Focus;
using Hoi4.Scripts;
using Newtonsoft.Json.Linq;
using UnityEngine;
using UnityEngine.UIElements;

namespace Hoi4.UI
{
    /// <summary>
    /// GAME: HOI4's national focus screen (interface/nationalfocusview.gui), the whole screen under the top bar. Opened
    /// from the political screen's focus box. Frame: Resources/Hoi4UI/FocusPanel.uxml + FocusPanelStyle.uss; the tree
    /// is built in code from the country's tree (Hoi4Focus), laid out as in the prototype
    /// (Tools/prototypes/focus/render_focus.py):
    /// - A focus (165 x 128) sits at (x * 96, y * 130) of the grid, the tree shifted so its leftmost focus is at 0.
    ///   Its plate: gold when done, blue when it can be started (Hoi4Focus.CanSelect, its triggers included) or is in
    ///   progress, dark otherwise. The one in progress glows (GFX_ongoing_focus_goal, three frames blended).
    /// - Prerequisite links run from the parent's bottom to just under its plate, across, and down to the child: dotted
    ///   when the child needs one of several, green when the parent is done and the child is not blocked by a mutually
    ///   exclusive focus. All links are laid on HOI4's 16 px tiles together (RasterLinks): shared runs share tiles,
    ///   each grid point gets the corner, T or cross tile of the directions it joins, in the strongest style touching
    ///   it (solid over dotted, green over grey).
    /// - Mutually exclusive focuses on one row get a marker between their plates: the red "!" while neither is done,
    ///   a green arrowhead pointing at the one done. A pair further apart also gets an arrow at each plate and a line.
    /// - Names come from the converter with scripted localisation resolved per ideology; the country's own names
    ///   ({ROOT_ADJ}...) are filled in (Hoi4Politics.FillCountry). Long names wrap onto two lines.
    /// - Filters (the tree's search filters, by HOI4's priority) and the search box light up matching focuses
    ///   (GFX_highlight_focus_goal).
    /// - Clicking a focus opens its detail window (national_focus_detail_view; prototype render_focus_detail.py): name,
    ///   icon, days or progress, the prerequisites (red until done, green after), the mutually exclusive focuses,
    ///   whether its own requirements fail, its description, and its effect as HOI4's tooltip words it (the reward run
    ///   in describe mode: Hoi4Script.Describe, Hoi4EffectText). Its Start button (greyed while it cannot start)
    ///   starts it (SelectFocusCommand, like the AI) and goes back to the political screen. The window can be dragged by its top.
    ///   Hovering a focus shows its name, days and why it cannot start. Selecting divisions closes the screen.
    /// - Holding the left or middle button and dragging pans; the wheel (around the pointer), the zoom buttons and
    ///   Page Up / Page Down zoom.
    /// Built once per country and tree; states refresh four times a real second and the glows animate on real time
    /// (presentation throttles, not game time).
    /// </summary>
    public sealed class Hoi4FocusPanel : MonoBehaviour
    {
        const string Dir = "gfx/interface/focus/";
        const string ViewFile = "common/hoi4_focus_view.json5";
        const float RefreshSeconds = 0.25f;
        const float ShownSeconds = 2f;       // how often the shown branches are checked again (allow_branch)
        const float SpacingX = 96f, SpacingY = 130f;      // focus_spacing
        const float GridX = 37f, GridY = 37f;             // the grid's (50, 50) inside the tree's 13 px margin
        const float PanThreshold = 6f;
        static readonly float[] Zooms = { 0.35f, 0.45f, 0.55f, 0.65f, 0.75f, 0.85f, 1f };
        // GFX_focus_link_* frames
        const int GreenSolid = 0, GreenDotted = 1, GreySolid = 2, GreyDotted = 3;

        public static Hoi4FocusPanel Instance { get; private set; }
        public static bool IsOpen => Instance != null && Instance.open;

        sealed class Item
        {
            public int Focus;
            public VisualElement Root, Plate, Glow, GlowB;
            public string State;
            public bool Highlight;
            public int GlowFrame = -1;     // the glow frame and kind shown, so textures change once a second
            public string GlowKind;
        }

        sealed class Link
        {
            public int Parent, Child;
            public bool Dotted;
            public int ParentX, ParentY, ChildX, ChildY;   // the column centres and item tops
            public int Frame = -1;
        }

        sealed class Exclusive
        {
            public int Left, Right;
            public VisualElement Marker;
            public int Frame = -1;
        }

        UIDocument document;
        VisualElement panel, sizer, content, linkLayer, filterBar, findClear;
        ScrollView scroll;
        Label title, found, findHint;
        TextField findText;
        readonly List<Item> items = new List<Item>();
        readonly List<Link> links = new List<Link>();
        readonly List<Exclusive> exclusives = new List<Exclusive>();
        readonly Dictionary<string, string> names = new Dictionary<string, string>();
        readonly Dictionary<string, JObject> namesByIdeology = new Dictionary<string, JObject>(); // scripted names
        readonly Dictionary<string, string> chosenIcons = new Dictionary<string, string>();
        readonly Dictionary<string, (double priority, string name)> filterInfo = new Dictionary<string, (double, string)>();
        readonly HashSet<string> filtersOn = new HashSet<string>();
        float width, height;
        int zoom = Zooms.Length - 1;
        float scale = 1f; // the tree's scale now (resolvedStyle lags a layout behind fast wheel turns)
        bool panPressed, panning;
        Vector2 panStart, panOffset;
        int panEndFrame = -1;
        ushort builtFor;
        int builtTree = -1;
        HashSet<int> shown = new HashSet<int>();      // the built tree's focuses on screen (Shown)
        float nextShownCheck;
        bool open, highlightDirty;
        float nextRefresh;
        // the detail window
        VisualElement detail, detailIcon, detailBar, detailStart;
        Label detailName, detailStatus, detailStartLabel, detailPrereq, detailDesc, detailEffect;
        int detailFocus = -1;
        bool detailDragging;
        Vector2 detailDragStart, detailAt;
        readonly Dictionary<string, string> descs = new Dictionary<string, string>();
        readonly Dictionary<string, JObject> descsByIdeology = new Dictionary<string, JObject>();
        const float DetailBarWidth = 166f;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Spawn()
        {
            if (!Hoi4.Hoi4Scenes.Active) return; // not in other scenes (the engine's StarterKit scene)
            var go = new GameObject("Hoi4FocusPanel");
            DontDestroyOnLoad(go);
            go.AddComponent<Hoi4FocusPanel>();
        }

        void Awake() => Instance = this;

        IEnumerator Start()
        {
            while (Engine.ArchonEngine.Instance == null || Engine.ArchonEngine.Instance.GameState == null || !DataFileResolver.IsInitialized)
                yield return null;

            var tree = Resources.Load<VisualTreeAsset>("Hoi4UI/FocusPanel");
            var theme = Resources.Load<StyleSheet>("Hoi4UI/Hoi4Theme");
            var style = Resources.Load<StyleSheet>("Hoi4UI/FocusPanelStyle");
            string path = DataFileResolver.Resolve(ViewFile);
            if (tree == null || theme == null || style == null)
            {
                ArchonLogger.LogWarning("Hoi4FocusPanel: FocusPanel.uxml or its stylesheets are missing, focus screen disabled", "game_ui");
                yield break;
            }
            if (File.Exists(path)) LoadView(Json5Loader.LoadJson5File(path));
            else ArchonLogger.LogWarning($"Hoi4FocusPanel: no {ViewFile} (run Tools/hoi4_convert.py); focuses show their ids", "game_ui");

            PanelSettings settings = null;
            foreach (var doc in FindObjectsByType<UIDocument>())
                if (doc.panelSettings != null) { settings = doc.panelSettings; break; }
            if (settings == null)
            {
                ArchonLogger.LogWarning("Hoi4FocusPanel: no UIDocument panel settings in the scene, focus screen disabled", "game_ui");
                yield break;
            }
            document = gameObject.AddComponent<UIDocument>();
            document.panelSettings = settings;
            document.sortingOrder = 47; // over the left-side screens and the tech tree, under the top bar
            yield return null;

            var root = document.rootVisualElement;
            root.pickingMode = PickingMode.Ignore;
            root.styleSheets.Add(theme);
            root.styleSheets.Add(style);
            Hoi4Sprites.ApplyFont(root);

            panel = tree.Instantiate().Q("focus-panel");
            Hoi4Sprites.Bind(panel);
            root.Add(panel);
            title = panel.Q<Label>("fc-title");
            title.enableRichText = true;
            filterBar = panel.Q("fc-filters");
            found = panel.Q<Label>("fc-found");
            findHint = panel.Q<Label>("fc-find-hint");
            findText = panel.Q<TextField>("fc-find-text");
            findClear = panel.Q("fc-find-clear");
            SetUpDetail();
            scroll = panel.Q<ScrollView>("fc-scroll");
            // GFX_tiled_focus_bg has 495 px corners: on a tree area smaller than two of them, half of it each
            var frame = panel.Q(className: "fc-tree-frame");
            frame.RegisterCallback<GeometryChangedEvent>(evt =>
            {
                int sx = Mathf.Min(495, Mathf.FloorToInt(evt.newRect.width / 2f) - 1);
                int sy = Mathf.Min(495, Mathf.FloorToInt(evt.newRect.height / 2f) - 1);
                if (sx < 1 || sy < 1) return;
                frame.style.unitySliceLeft = sx; frame.style.unitySliceRight = sx;
                frame.style.unitySliceTop = sy; frame.style.unitySliceBottom = sy;
            });
            scroll.mouseWheelScrollSize = 40f;
            Hoi4Scrollbar.Apply(scroll);

            findText.RegisterValueChangedCallback(_ => { highlightDirty = true; });
            findClear.RegisterCallback<ClickEvent>(_ => findText.value = "");
            panel.Q("fc-close").RegisterCallback<ClickEvent>(_ => Close());
            panel.Q("fc-zoom-in").RegisterCallback<ClickEvent>(_ => Zoom(+1));
            panel.Q("fc-zoom-out").RegisterCallback<ClickEvent>(_ => Zoom(-1));

            // pan with the left or middle button held (drag_scroll = { left middle }); a drag that starts on a focus pans too
            var view = scroll.contentViewport;
            view.RegisterCallback<PointerDownEvent>(evt =>
            {
                if (evt.button != 0 && evt.button != 2) return;
                panPressed = true;
                panning = false;
                panStart = evt.position;
                panOffset = scroll.scrollOffset;
            }, TrickleDown.TrickleDown);
            view.RegisterCallback<PointerMoveEvent>(evt =>
            {
                if (!panPressed) return;
                if ((evt.pressedButtons & (1 | 4)) == 0) { EndPan(view, evt.pointerId); return; } // released outside the view
                Vector2 delta = (Vector2)evt.position - panStart;
                if (!panning)
                {
                    if (delta.magnitude < PanThreshold) return;
                    panning = true;
                    view.CapturePointer(evt.pointerId); // keeps panning when the pointer leaves the view
                }
                scroll.scrollOffset = panOffset - delta;
                evt.StopPropagation();
            }, TrickleDown.TrickleDown);
            view.RegisterCallback<PointerUpEvent>(evt => { if (evt.button == 0 || evt.button == 2) EndPan(view, evt.pointerId); }, TrickleDown.TrickleDown);
            view.RegisterCallback<PointerCaptureOutEvent>(_ => { panPressed = panning = false; });
            // the wheel zooms around the pointer, like HOI4 (dragging pans)
            view.RegisterCallback<WheelEvent>(evt =>
            {
                if (Mathf.Abs(evt.delta.y) > 0.01f) Zoom(evt.delta.y < 0 ? +1 : -1, evt.localMousePosition);
                evt.StopPropagation();
            }, TrickleDown.TrickleDown);

            // selecting divisions closes the screen
            while (Hoi4.Units.Hoi4UnitSelection.Instance == null) yield return null;
            Hoi4.Units.Hoi4UnitSelection.Instance.Changed += () => { if (open && Hoi4.Units.Hoi4UnitSelection.Instance.Selected.Count > 0) Close(); };
        }

        void LoadView(JObject view)
        {
            if (view["names"] is JObject n)
                foreach (var p in n.Properties())
                {
                    if (p.Value is JObject per) namesByIdeology[p.Name] = per;
                    else names[p.Name] = (string)p.Value;
                }
            if (view["icons"] is JObject ic) foreach (var p in ic.Properties()) chosenIcons[p.Name] = (string)p.Value;
            if (view["descs"] is JObject ds)
                foreach (var p in ds.Properties())
                {
                    if (p.Value is JObject per) descsByIdeology[p.Name] = per;
                    else descs[p.Name] = (string)p.Value;
                }
            if (view["filters"] is JObject f)
                foreach (var p in f.Properties())
                    filterInfo[p.Name] = (p.Value["priority"] != null ? (double)p.Value["priority"] : 0, (string)p.Value["name"] ?? p.Name);
        }

        void OnDestroy()
        {
            if (Instance == this) Instance = null;
            Hoi4ScrollCapture.Remove(this);
        }

        void EndPan(VisualElement view, int pointerId)
        {
            if (panning) panEndFrame = Time.frameCount;
            panPressed = panning = false;
            if (view.HasPointerCapture(pointerId)) view.ReleasePointer(pointerId);
        }

        static ushort Player
        {
            get
            {
                var p = StarterKit.Initializer.Instance?.PlayerState;
                return p != null && p.HasPlayerCountry ? p.PlayerCountryId : (ushort)0;
            }
        }

        // ---- open / close -----------------------------------------------------------------------------

        public void Toggle()
        {
            if (open) Close();
            else Open();
        }

        public void Open()
        {
            var focus = Hoi4Focus.Instance;
            if (panel == null || Player == 0 || focus == null || !focus.IsReady || focus.Tree(Player) == null) return;
            Engine.ArchonEngine.Instance?.ProvinceSelector?.ClearSelection();
            if (Hoi4.Units.Hoi4UnitSelection.Instance != null) Hoi4.Units.Hoi4UnitSelection.Instance.Clear();
            if (Hoi4DiplomacyPanel.IsOpen) Hoi4DiplomacyPanel.Instance.Close();
            Hoi4LeftPanels.CloseAll();
            if (Hoi4TechTreePanel.IsOpen) Hoi4TechTreePanel.Instance.Close();
            open = true;
            panel.style.display = DisplayStyle.Flex;
            var tree = focus.Tree(Player);
            if (builtFor != Player || builtTree != tree.Index || !shown.SetEquals(Shown(focus, tree))) Build(focus, tree);
            nextRefresh = 0f;
        }

        /// <summary>Open the tree with a focus's detail window (the completed popup's Details button).</summary>
        public void ShowFocus(int f)
        {
            Open();
            if (open) OpenDetail(f);
        }

        public void Close()
        {
            open = false;
            CloseDetail();
            if (panel != null) panel.style.display = DisplayStyle.None;
        }

        // ---- building the tree ------------------------------------------------------------------------

        string NameOf(FocusDef f) => FocusName(Player, f.Id);

        /// <summary>A focus's name for a country: under its ruling ideology where the name depends on it, with the
        /// country's own names filled in; the id when the view file lacks it.</summary>
        public string FocusName(ushort country, string id)
        {
            string n;
            if (namesByIdeology.TryGetValue(id, out var per))
                n = (string)per[Hoi4.Modifiers.Hoi4Politics.Ruling(country)] ?? id;
            else if (!names.TryGetValue(id, out n)) return id;
            return Hoi4Loc.Fill(n, country);
        }

        /// <summary>A focus's description for a country, the same way as its name (empty when it has none).</summary>
        string FocusDesc(ushort country, string id)
        {
            string n;
            if (descsByIdeology.TryGetValue(id, out var per)) n = (string)per[Hoi4.Modifiers.Hoi4Politics.Ruling(country)];
            else descs.TryGetValue(id, out n);
            return n == null ? "" : Hoi4Loc.Fill(n, country);
        }

        /// <summary>A focus's icon: its own, else the one the converter chose for a trigger-picked icon, else the
        /// unknown goal.</summary>
        public Texture2D IconOf(FocusDef f)
        {
            string gfx = !string.IsNullOrEmpty(f.Icon) ? f.Icon : chosenIcons.TryGetValue(f.Id, out string chosen) ? chosen : null;
            return (gfx != null ? Hoi4UiAssets.Texture($"{Dir}goals/{gfx}.png", optional: true) : null)
                   ?? Hoi4UiAssets.Texture(Dir + "goal_unknown.png");
        }

        void Build(Hoi4Focus focus, FocusTree tree)
        {
            builtFor = Player;
            CloseDetail();
            builtTree = tree.Index;
            items.Clear();
            links.Clear();
            exclusives.Clear();
            scroll.Clear();
            filtersOn.Clear();

            var gameState = Engine.ArchonEngine.Instance.GameState;
            string tag = gameState.Countries.GetCountryTag(Player);
            title.text = SmallCaps(CountryName(tag));

            shown = Shown(focus, tree);
            var list = new List<int>();
            foreach (int i in tree.Focuses) if (shown.Contains(i)) list.Add(i);
            float minX = float.MaxValue, maxX = float.MinValue, maxY = 0f;
            foreach (int i in list)
            {
                var f = focus.Focus(i);
                minX = Mathf.Min(minX, f.X);
                maxX = Mathf.Max(maxX, f.X);
                maxY = Mathf.Max(maxY, f.Y);
            }
            if (list.Count == 0) minX = maxX = 0f;
            width = GridX + (maxX - minX) * SpacingX + 165f + GridX;
            height = GridY + maxY * SpacingY + 128f + GridY;
            sizer = new VisualElement { pickingMode = PickingMode.Ignore };
            sizer.AddToClassList("fc-sizer");
            content = new VisualElement { pickingMode = PickingMode.Ignore };
            content.AddToClassList("fc-content");
            content.style.width = width;
            content.style.height = height;
            sizer.Add(content);
            scroll.Add(sizer);

            var at = new Dictionary<int, Vector2>();
            foreach (int i in list)
            {
                var f = focus.Focus(i);
                at[i] = new Vector2(GridX + (f.X - minX) * SpacingX, GridY + f.Y * SpacingY);
            }

            // links first, under the focuses (laid out by RasterLinks on the first refresh)
            linkLayer = new VisualElement { pickingMode = PickingMode.Ignore };
            linkLayer.style.position = Position.Absolute;
            content.Add(linkLayer);
            foreach (int i in list)
            {
                var f = focus.Focus(i);
                var c = at[i];
                foreach (var group in f.Prerequisites)
                    foreach (int p in group)
                    {
                        if (!at.TryGetValue(p, out var pa)) continue;
                        links.Add(new Link
                        {
                            Parent = p, Child = i, Dotted = group.Length > 1,
                            ParentX = Mathf.RoundToInt(pa.x + 80f), ParentY = Mathf.RoundToInt(pa.y),
                            ChildX = Mathf.RoundToInt(c.x + 80f), ChildY = Mathf.RoundToInt(c.y),
                        });
                    }
            }

            // mutually exclusive markers between the plates of a pair on one row
            foreach (int i in list)
            {
                var f = focus.Focus(i);
                foreach (int o in f.Exclusive)
                {
                    if (!at.TryGetValue(o, out var oa)) continue;
                    var a = at[i];
                    if (!Mathf.Approximately(oa.y, a.y) || oa.x <= a.x) continue; // once per pair, from the left one
                    float left = a.x + 169f, right = oa.x + 5f, y = a.y + 65f;
                    if (right - left > 40f)
                    {
                        // further apart: arrows at both plates and a line between
                        var line = Piece(content, "fc-exclusive-line");
                        line.style.left = left + 14f;
                        line.style.top = y - 8f;
                        line.style.width = right - left - 28f;
                        Hoi4Sprites.Apply(line, Dir + "exclusive_line_0.png");
                        var arrowL = Piece(content, "fc-exclusive");
                        arrowL.style.left = left;
                        arrowL.style.top = y - 16f;
                        Hoi4Sprites.Apply(arrowL, Dir + "exclusive_1.png");
                        var arrowR = Piece(content, "fc-exclusive");
                        arrowR.style.left = right - 32f;
                        arrowR.style.top = y - 16f;
                        Hoi4Sprites.Apply(arrowR, Dir + "exclusive_2.png");
                    }
                    var marker = Piece(content, "fc-exclusive");
                    marker.style.left = (left + right) / 2f - 16f;
                    marker.style.top = y - 16f;
                    exclusives.Add(new Exclusive { Left = i, Right = o, Marker = marker });
                }
            }

            foreach (int i in list)
            {
                var f = focus.Focus(i);
                var pos = at[i];
                var root = new VisualElement { pickingMode = PickingMode.Position };
                root.AddToClassList("fc-item");
                root.style.left = pos.x;
                root.style.top = pos.y;
                var item = new Item { Focus = i, Root = root };
                item.Glow = Piece(root, "fc-glow");
                item.GlowB = Piece(root, "fc-glow");
                item.Plate = Piece(root, "fc-plate");
                var icon = Piece(root, "fc-icon");
                var tex = IconOf(f);
                if (tex != null)
                {
                    icon.style.backgroundImage = new StyleBackground(tex);
                    icon.style.width = tex.width;
                    icon.style.height = tex.height;
                    icon.style.left = 87f - tex.width / 2f;
                    icon.style.top = 20f - tex.height / 2f;
                }
                var name = new Label(NameOf(f)) { pickingMode = PickingMode.Ignore };
                name.AddToClassList("hoi4-label");
                name.AddToClassList("fc-name");
                root.Add(name);
                root.RegisterCallback<ClickEvent>(evt => { if (evt.button == 0) OnClick(item); });
                global::Utils.Tooltips.Set(root, () => HoverText(item), live: true);
                content.Add(root);
                items.Add(item);
            }

            BuildFilters(focus, list);
            ApplyZoom(scroll.contentViewport.layout.size / 2f, keepCentre: false);
            scroll.scrollOffset = Vector2.zero;
            highlightDirty = true;
        }

        /// <summary>The focuses HOI4 shows: a focus whose allow_branch fails is hidden, and so is every focus with a
        /// prerequisite group all of whose focuses are hidden (it can only be reached through them): the branch goes,
        /// its links and exclusive markers with it, and the others keep their places. Done focuses always show.
        /// Branches made obsolete (Oppose Hitler once the Rhineland is remilitarized) hide by the game rule
        /// obsolete_focus_branches_visibility, at its default HIDE.</summary>
        HashSet<int> Shown(Hoi4Focus focus, FocusTree tree)
        {
            ushort country = Player;
            var inTree = new HashSet<int>(tree.Focuses);
            var state = new Dictionary<int, bool>();
            bool Visible(int i)
            {
                if (state.TryGetValue(i, out bool v)) return v;
                state[i] = true;      // a cycle (none in HOI4's trees) counts as shown
                var f = focus.Focus(i);
                v = focus.IsDone(country, i) || !f.AllowBranch.IsValid || Hoi4Script.Test(f.AllowBranch, country);
                if (v && !focus.IsDone(country, i))
                    foreach (var group in f.Prerequisites)
                    {
                        bool any = false, known = false;
                        foreach (int p in group)
                        {
                            if (!inTree.Contains(p)) continue;
                            known = true;
                            if (Visible(p)) { any = true; break; }
                        }
                        if (known && !any) { v = false; break; }
                    }
                state[i] = v;
                return v;
            }
            var set = new HashSet<int>();
            foreach (int i in tree.Focuses) if (Visible(i)) set.Add(i);
            return set;
        }

        static VisualElement Piece(VisualElement parent, string cls)
        {
            var e = new VisualElement { pickingMode = PickingMode.Ignore };
            e.AddToClassList(cls);
            parent.Add(e);
            return e;
        }

        // ---- links on HOI4's tiles (prototype: raster_links) ---------------------------------------------

        /// <summary>A link style's strength where links share tiles: solid over dotted, then green over grey.</summary>
        static int Strength(int frame) => frame == GreenSolid ? 3 : frame == GreySolid ? 2 : frame == GreenDotted ? 1 : 0;

        static int Best(int a, int b) => a < 0 || Strength(b) > Strength(a) ? b : a;

        /// <summary>Lay every link out at once on 16 px tiles. A link runs from the parent's bottom (top + 64) down to
        /// just under its plate (top + 104), across to the child's column and down to the child (top + 20). The
        /// horizontal runs are 16 px edges on a grid shared by all links (columns are 96 px apart), so links on one row
        /// share edges; every grid point gets the tile of the directions it joins (corner, T, cross) in the strongest
        /// style touching it. Straight stretches of one style become one repeated strip.</summary>
        void RasterLinks()
        {
            linkLayer.Clear();
            var edges = new Dictionary<(int y, int x), int>();      // the edge from x to x + 16 on row y -> frame
            var vsegs = new Dictionary<int, List<(int y0, int y1, int frame)>>();
            void AddV(int x, int y0, int y1, int frame)
            {
                if (y1 <= y0) return;
                if (!vsegs.TryGetValue(x, out var l)) vsegs[x] = l = new List<(int, int, int)>();
                l.Add((y0, y1, frame));
            }
            foreach (var link in links)
            {
                int mid = Mathf.Min(link.ParentY + 104, link.ChildY);
                AddV(link.ParentX, link.ParentY + 64, mid, link.Frame);
                AddV(link.ChildX, mid, link.ChildY + 20, link.Frame);
                for (int x = Mathf.Min(link.ParentX, link.ChildX); x < Mathf.Max(link.ParentX, link.ChildX); x += 16)
                    edges[(mid, x)] = Best(edges.TryGetValue((mid, x), out int e) ? e : -1, link.Frame);
            }

            var nodes = new HashSet<(int y, int x)>();
            foreach (var k in edges.Keys)
            {
                nodes.Add(k);
                nodes.Add((k.y, k.x + 16));
            }
            // each node's tile; runs of plain left-right tiles in one style merge into a strip
            var tiles = new List<(int y, int x, string name, int frame)>();
            foreach (var (y, x) in nodes)
            {
                bool l = edges.TryGetValue((y, x - 16), out int fl), r = edges.TryGetValue((y, x), out int fr);
                bool u = false, d = false;
                int style = -1;
                if (l) style = Best(style, fl);
                if (r) style = Best(style, fr);
                if (vsegs.TryGetValue(x, out var segs))
                    foreach (var s in segs)
                    {
                        if (s.y0 < y && y <= s.y1) { u = true; style = Best(style, s.frame); }
                        if (s.y0 <= y && y < s.y1) { d = true; style = Best(style, s.frame); }
                    }
                string name;
                if (!u && !d) name = "left_right";
                else if (!l && !r) name = "up_down";
                else name = (u ? "up_" : "") + (d ? "down_" : "") + (l ? "left_" : "") + (r ? "right_" : "");
                tiles.Add((y, x, name.TrimEnd('_'), style));
            }
            tiles.Sort((a, b) => a.y != b.y ? a.y.CompareTo(b.y) : a.x.CompareTo(b.x));
            for (int i = 0; i < tiles.Count;)
            {
                var t = tiles[i];
                int j = i + 1;
                if (t.name == "left_right")
                    while (j < tiles.Count && tiles[j].y == t.y && tiles[j].x == tiles[j - 1].x + 16
                           && tiles[j].name == "left_right" && tiles[j].frame == t.frame) j++;
                var e = Piece(linkLayer, t.name == "left_right" ? "fc-hline" : "fc-tile");
                e.style.left = t.x - 8;
                e.style.top = t.y - 8;
                e.style.width = (j - i) * 16;
                Hoi4Sprites.Apply(e, $"{Dir}link_{t.name}_{t.frame}.png");
                i = j;
            }

            // vertical stretches between the stops on a column (link ends, grid points), each in the strongest style
            foreach (var kv in vsegs)
            {
                int x = kv.Key;
                var stops = new SortedSet<int>();
                foreach (var s in kv.Value) { stops.Add(s.y0); stops.Add(s.y1); }
                foreach (var (y, nx) in nodes) if (nx == x) stops.Add(y);
                int prev = int.MinValue;
                foreach (int b in stops)
                {
                    int a = prev;
                    prev = b;
                    if (a == int.MinValue) continue;
                    int style = -1;
                    foreach (var s in kv.Value) if (s.y0 <= a && b <= s.y1) style = Best(style, s.frame);
                    if (style < 0) continue;
                    int top = a + (nodes.Contains((a, x)) ? 8 : 0), bottom = b - (nodes.Contains((b, x)) ? 8 : 0);
                    if (bottom <= top) continue;
                    var e = Piece(linkLayer, "fc-vline");
                    e.style.left = x - 8;
                    e.style.top = top;
                    e.style.height = bottom - top;
                    Hoi4Sprites.Apply(e, $"{Dir}link_up_down_{style}.png");
                }
            }
        }

        /// <summary>The filters the tree's focuses use, by HOI4's priority (search_filter_prios), highest first.</summary>
        void BuildFilters(Hoi4Focus focus, IReadOnlyList<int> list)
        {
            filterBar.Clear();
            var used = new List<string>();
            foreach (int i in list)
                foreach (string flt in focus.Focus(i).Filters)
                    if (filterInfo.ContainsKey(flt) && !used.Contains(flt)) used.Add(flt);
            used.Sort((a, b) =>
            {
                int c = filterInfo[b].priority.CompareTo(filterInfo[a].priority);
                return c != 0 ? c : string.CompareOrdinal(a, b);
            });
            for (int n = 0; n < used.Count; n++)
            {
                string flt = used[n];
                var b = new VisualElement { pickingMode = PickingMode.Position };
                b.AddToClassList("spr");
                b.AddToClassList("hoi4-button");
                b.AddToClassList("fc-filter-bg");
                b.style.left = n * 37f;
                Hoi4Sprites.Apply(b, Dir + "filter_bg_0.png");
                var icon = new VisualElement { pickingMode = PickingMode.Ignore };
                icon.AddToClassList("spr");
                icon.AddToClassList("fc-filter-icon");
                Hoi4Sprites.Apply(icon, $"{Dir}filter_{flt}.png");
                b.Add(icon);
                b.RegisterCallback<ClickEvent>(_ =>
                {
                    bool on = !filtersOn.Remove(flt);
                    if (on) filtersOn.Add(flt);
                    Hoi4Sprites.Apply(b, Dir + (on ? "filter_bg_1.png" : "filter_bg_0.png"));
                    highlightDirty = true;
                });
                filterBar.Add(b);
            }
            // filter_container at (-770, 7) of the window's right edge
            filterBar.style.width = used.Count * 37f;
            filterBar.style.right = 770f - used.Count * 37f;
        }

        /// <summary>The name under the ruling ideology ("Sultanate of Muscat and Oman"), else the tag.</summary>
        string CountryName(string tag) => Hoi4.Modifiers.Hoi4Politics.CountryName(Player) ?? tag;

        /// <summary>HOI4's header font as rich text: capitals, the name's own capitals bigger.</summary>
        internal static string SmallCaps(string s, int big = 26)
        {
            var sb = new System.Text.StringBuilder();
            foreach (char ch in s)
                sb.Append(char.IsUpper(ch) ? $"<size={big}>{ch}</size>" : char.ToUpperInvariant(ch).ToString());
            return sb.ToString();
        }

        // ---- zoom -------------------------------------------------------------------------------------

        void Zoom(int step, Vector2? around = null)
        {
            int next = Mathf.Clamp(zoom + step, 0, Zooms.Length - 1);
            if (next == zoom || content == null) return;
            zoom = next;
            ApplyZoom(around ?? scroll.contentViewport.layout.size / 2f, keepCentre: true);
        }

        /// <summary>Scale the tree; the point under `around` (in the viewport) stays where it is.</summary>
        void ApplyZoom(Vector2 around, bool keepCentre)
        {
            float z = Zooms[zoom];
            Vector2 point = (scroll.scrollOffset + around) / scale;     // in tree pixels
            scale = z;
            content.style.scale = new Scale(new Vector3(z, z, 1f));
            sizer.style.width = width * z;
            sizer.style.height = height * z;
            if (keepCentre)
            {
                scroll.scrollOffset = point * z - around;  // now, so the next wheel step starts from it
                scroll.schedule.Execute(() => scroll.scrollOffset = point * z - around); // and after the content resizes
            }
        }

        // ---- input ------------------------------------------------------------------------------------

        void OnClick(Item item)
        {
            if (panEndFrame == Time.frameCount) return; // the release of a pan
            OpenDetail(item.Focus);
        }

        void StartFocus(int f)
        {
            var focus = Hoi4Focus.Instance;
            var gameState = Engine.ArchonEngine.Instance?.GameState;
            if (focus == null || gameState == null || f < 0 || !CanStart(focus, f)) return;
            if (gameState.TryExecuteCommand(new SelectFocusCommand { CountryId = Player, Focus = f }, out _))
            {
                Close();
                Hoi4PoliticsPanel.Instance?.Open(); // picked: back to the political screen, where it shows
            }
        }

        bool CanStart(Hoi4Focus focus, int f) =>
            focus.Idle(Player) && focus.CanSelect(Player, f) && !focus.IsDone(Player, f);

        // ---- the detail window ------------------------------------------------------------------------

        void SetUpDetail()
        {
            detail = panel.Q("fc-detail");
            detailName = panel.Q<Label>("fc-detail-name");
            detailName.enableRichText = true;
            detailIcon = panel.Q("fc-detail-icon");
            detailBar = panel.Q("fc-detail-bar");
            detailStatus = panel.Q<Label>("fc-detail-status");
            detailStart = panel.Q("fc-detail-start");
            detailStartLabel = panel.Q<Label>("fc-detail-start-label");
            detailPrereq = panel.Q<Label>("fc-detail-prereq");
            detailDesc = panel.Q<Label>("fc-detail-desc");
            detailEffect = panel.Q<Label>("fc-detail-effect");
            foreach (var l in new[] { detailStatus, detailPrereq, detailDesc, detailEffect }) l.enableRichText = true;
            detailStartLabel.text = Hoi4Text.Rich(Hoi4Text.Get("START_FOCUS"));
            panel.Q<Label>("fc-detail-effect-label").text = Hoi4Text.Rich(Hoi4Text.Get("FOCUS_REWARD"));
            Hoi4Scrollbar.Apply(panel.Q<ScrollView>("fc-detail-effect-scroll"));
            Hoi4Scrollbar.Apply(panel.Q<ScrollView>("fc-detail-prereq-scroll"));
            panel.Q("fc-detail-close").RegisterCallback<ClickEvent>(_ => CloseDetail());
            detailStart.RegisterCallback<ClickEvent>(_ => StartFocus(detailFocus));
            // clicks on the window stay in it (no pan of the tree under it)
            detail.RegisterCallback<PointerDownEvent>(evt => evt.StopPropagation());

            // moveable = yes: drag it by its top
            var drag = panel.Q("fc-detail-drag");
            detailAt = new Vector2(detail.resolvedStyle.left, detail.resolvedStyle.top);
            drag.RegisterCallback<PointerDownEvent>(evt =>
            {
                if (evt.button != 0) return;
                detailDragging = true;
                detailDragStart = evt.position;
                detailAt = new Vector2(detail.resolvedStyle.left, detail.resolvedStyle.top);
                drag.CapturePointer(evt.pointerId);
                evt.StopPropagation();
            });
            drag.RegisterCallback<PointerMoveEvent>(evt =>
            {
                if (!detailDragging) return;
                Vector2 to = detailAt + ((Vector2)evt.position - detailDragStart);
                var size = panel.layout.size;
                to.x = Mathf.Clamp(to.x, 0f, Mathf.Max(0f, size.x - 550f));
                to.y = Mathf.Clamp(to.y, 0f, Mathf.Max(0f, size.y - 550f));
                detail.style.left = to.x;
                detail.style.top = to.y;
            });
            drag.RegisterCallback<PointerUpEvent>(evt =>
            {
                detailDragging = false;
                if (drag.HasPointerCapture(evt.pointerId)) drag.ReleasePointer(evt.pointerId);
            });
        }

        void OpenDetail(int f)
        {
            var focus = Hoi4Focus.Instance;
            if (focus == null || detail == null) return;
            var def = focus.Focus(f);
            if (def == null) return;
            detailFocus = f;
            detail.style.display = DisplayStyle.Flex;
            detail.BringToFront();
            detailName.text = SmallCaps(NameOf(def), 22);
            var tex = IconOf(def);
            if (tex != null)
            {
                detailIcon.style.backgroundImage = new StyleBackground(tex);
                detailIcon.style.width = tex.width;
                detailIcon.style.height = tex.height;
            }
            detailDesc.text = Hoi4Text.Rich(FocusDesc(Player, def.Id));
            // the effect as HOI4's tooltip lists it: the shown reward (complete_tooltip) when the focus has one
            var shown = def.ShownReward.IsValid ? def.ShownReward : def.Reward;
            var description = Hoi4.Scripts.Hoi4Script.Describe(shown, Player, def.Index);
            detailEffect.text = Hoi4EffectText.Render(description, id => FocusName(Player, id));
            RefreshDetail(focus);
        }

        void CloseDetail()
        {
            detailFocus = -1;
            detailDragging = false;
            if (detail != null) detail.style.display = DisplayStyle.None;
        }

        /// <summary>The detail window's text for a focus of the player's tree (name, description, prerequisites and
        /// requirements, effects), as markup: what the window shows, for the debug bridge. Null for an unknown id.</summary>
        public string DetailText(string id)
        {
            var focus = Hoi4Focus.Instance;
            if (focus == null) return null;
            int index = focus.FocusIndex(Player, id);
            var def = focus.Focus(index);
            if (def == null) return null;
            bool done = focus.IsDone(Player, index), current = focus.Current(Player) == index;
            var shown = def.ShownReward.IsValid ? def.ShownReward : def.Reward;
            string effects = Hoi4EffectText.Render(Hoi4.Scripts.Hoi4Script.Describe(shown, Player, def.Index), x => FocusName(Player, x));
            return NameOf(def) + " (" + def.Days + " days" + (done ? ", completed" : current ? ", in progress" : "") + ")\n"
                   + FocusDesc(Player, def.Id) + "\n\n" + PrerequisiteText(focus, def, done || current) + "\n\n" + effects;
        }

        /// <summary>The parts that change while it is open: status, progress, the Start button, the prerequisites.</summary>
        void RefreshDetail(Hoi4Focus focus)
        {
            if (detailFocus < 0) return;
            var def = focus.Focus(detailFocus);
            ushort c = Player;
            bool done = focus.IsDone(c, detailFocus), current = focus.Current(c) == detailFocus;
            float fill = 0f;
            string status;
            if (done) status = Hoi4Text.Get("FOCUS_STATUS_COMPLETED");
            else if (current)
            {
                status = Hoi4Text.Format(Hoi4Text.Get("FOCUS_STATUS_IN_PROGRESS"), ("CURR", focus.Progress(c)), ("TOT", def.Days));
                fill = Mathf.Clamp01(focus.Progress(c) / (float)def.Days);
            }
            else status = Hoi4Text.Format(Hoi4Text.Get("FOCUS_STATUS_COST"), ("TOT", def.Days));
            detailStatus.text = Hoi4Text.Rich(status.Trim());
            detailBar.style.width = Mathf.Round(DetailBarWidth * fill);
            detailBar.style.display = fill > 0f ? DisplayStyle.Flex : DisplayStyle.None;
            bool can = CanStart(focus, detailFocus);
            detailStart.EnableInClassList("disabled", !can);
            detailPrereq.text = Hoi4Text.Rich(PrerequisiteText(focus, def, done || current));
        }

        /// <summary>HOI4's prerequisite lines (FOCUS_*_PREREQ: red until done, green after), the mutually exclusive
        /// focuses, and FOCUS_CANNOT_START when only the focus's own requirements fail.</summary>
        string PrerequisiteText(Hoi4Focus focus, FocusDef def, bool takenOrRunning)
        {
            ushort c = Player;
            string Name(int i) => FocusName(c, focus.Focus(i).Id);
            string One(string key, int i) => Hoi4Text.Format(Hoi4Text.Get(focus.IsDone(c, i) ? key + "_HAS" : key), ("FOCUS", Name(i)));
            bool AnyDone(int[] g) { foreach (int i in g) if (focus.IsDone(c, i)) return true; return false; }

            var groups = def.Prerequisites;
            var sb = new System.Text.StringBuilder();
            bool allSingle = true;
            foreach (var g in groups) if (g.Length != 1) allSingle = false;
            if (groups.Length == 0) sb.Append(Hoi4Text.Get("FOCUS_NO_PREREQ"));
            else if (groups.Length == 1 && groups[0].Length == 1) sb.Append(One("FOCUS_SINGLE_PREREQ", groups[0][0]));
            else if (groups.Length == 1)
            {
                sb.Append(Hoi4Text.Get("FOCUS_SINGLE_OR_PREREQ_HEADER"));
                foreach (int i in groups[0]) sb.Append(One("FOCUS_SINGLE_OR_PREREQ", i));
            }
            else if (allSingle)
            {
                sb.Append(Hoi4Text.Get("FOCUS_AND_PREREQ_HEADER"));
                foreach (var g in groups) sb.Append(One("FOCUS_AND_PREREQ", g[0]));
            }
            else
            {
                sb.Append(Hoi4Text.Get("FOCUS_MIX_PREREQ_HEADER"));
                foreach (var g in groups)
                {
                    if (g.Length == 1) { sb.Append(One("FOCUS_MIX_AND_PREREQ", g[0])); continue; }
                    sb.Append(Hoi4Text.Get(AnyDone(g) ? "FOCUS_MIX_OR_PREREQ_HEADER_HAS" : "FOCUS_MIX_OR_PREREQ_HEADER"));
                    foreach (int i in g) sb.Append(One("FOCUS_MIX_OR_PREREQ", i));
                }
            }
            string text = sb.ToString().Replace("\\n", "\n").TrimEnd();   // the templates end in line breaks
            if (def.Exclusive.Length > 0)
            {
                var names = new List<string>();
                foreach (int x in def.Exclusive) names.Add(Hoi4Text.Yellow(Name(x)));
                text += "\n" + Hoi4Text.Get("NATIONAL_FOCUS_EXCLUSIVE_INFO_DESC") + " " + string.Join(", ", names);
            }
            // the focus's own requirements, a line each, ticked (Hoi4TriggerText)
            if (!takenOrRunning && Hoi4TriggerText.Any(def.AvailableTree))
                text += "\n" + Hoi4TriggerText.Render(def.AvailableTree, c);
            if (!takenOrRunning && focus.Unlocked(c, def.Index) && !focus.CanSelect(c, def.Index))
                text += "\n" + Hoi4Text.Get("FOCUS_CANNOT_START");
            else if (!takenOrRunning && !focus.Idle(c))   // HOI4: wait for the running one (or cancel it)
                text += "\n§R" + Hoi4Text.Format(Hoi4Text.Get("FOCUS_OTHER_IN_PROGRESS"),
                    ("FOCUS", FocusName(c, focus.Focus(focus.Current(c)).Id))) + "§!";
            return text;
        }

        /// <summary>The focus's tooltip: its name, days, and whether it can start (live: it changes as days pass).</summary>
        string HoverText(Item item)
        {
            var focus = Hoi4Focus.Instance;
            if (!open || focus == null) return null;
            var f = focus.Focus(item.Focus);
            string text = $"{NameOf(f)}\n<color=#F7D45A>{f.Days}</color> days";
            if (focus.IsDone(Player, f.Index)) text += "\nCompleted";
            else if (focus.Current(Player) == f.Index) text += $"\nIn progress: {focus.DaysLeft(Player)} days left";
            else if (!focus.Unlocked(Player, f.Index)) text += "\n<color=#E05A46>Prerequisites not met, or a mutually exclusive focus is done</color>";
            else if (!focus.CanSelect(Player, f.Index)) text += "\n<color=#E05A46>Not available yet</color>";
            else text += "\nClick for details";
            return text;
        }

        // ---- update -----------------------------------------------------------------------------------

        void Update()
        {
            if (panel == null) return;
            if (!Core.Systems.SimulationThread.IsStateAvailable) return; // the hours are still running: this frame reads no game state
            var focus = Hoi4Focus.Instance;
            if (Player == 0 || focus == null || !focus.IsReady || Hoi4.War.Hoi4War.Instance?.Conference != null)
            {
                if (open) Close();
                return;
            }
            // another screen took over (the top bar's buttons open the left-side screens)
            if (open && (Hoi4ResearchPanel.IsOpen || Hoi4ProductionPanel.IsOpen || Hoi4ConstructionPanel.IsOpen
                         || Hoi4DeploymentPanel.IsOpen || Hoi4PoliticsPanel.IsOpen))
                Close();
            if (open && global::Utils.KeyboardFocus.KeyDown(KeyCode.Escape))
            {
                Hoi4Escape.Handled();
                if (detailFocus >= 0) CloseDetail();
                else Close();
            }
            if (open && detailFocus >= 0 && global::Utils.KeyboardFocus.KeyDown(KeyCode.Return)) StartFocus(detailFocus);
            Hoi4ScrollCapture.Report(this, open ? panel : null);
            if (!open) return;
            if (builtFor != Player) { Open(); return; }

            if (global::Utils.KeyboardFocus.KeyDown(KeyCode.PageUp)) Zoom(+1);
            if (global::Utils.KeyboardFocus.KeyDown(KeyCode.PageDown)) Zoom(-1);

            // the glows: three frames cross-faded at a frame a second, looping 0 1 2 0 (buttonstate_blendframes; real
            // time). One fades out as the next fades in, so the brightness holds when a frame takes over
            float t = Time.unscaledTime;
            int frame = Mathf.FloorToInt(t) % 3;
            float blend = Mathf.SmoothStep(0f, 1f, t - Mathf.Floor(t));
            foreach (var item in items)
            {
                if (item.Glow.style.display == DisplayStyle.None) continue;
                string kind = item.Highlight && item.State != "current" ? "highlight" : "ongoing";
                if (item.GlowFrame != frame || item.GlowKind != kind)
                {
                    item.GlowFrame = frame;
                    item.GlowKind = kind;
                    Hoi4Sprites.Apply(item.Glow, $"{Dir}{kind}_{frame}.png");
                    Hoi4Sprites.Apply(item.GlowB, $"{Dir}{kind}_{(frame + 1) % 3}.png");
                }
                item.Glow.style.opacity = 1f - blend;
                item.GlowB.style.opacity = blend;
            }

            if (highlightDirty) UpdateHighlights(focus);
            if (Time.unscaledTime < nextRefresh) return;
            nextRefresh = Time.unscaledTime + RefreshSeconds;
            if (Time.unscaledTime >= nextShownCheck && builtTree >= 0)
            {
                // a branch shows or hides as the game goes (allow_branch): rebuild, keeping the view
                nextShownCheck = Time.unscaledTime + ShownSeconds;
                var tree = builtTree < focus.Trees.Count ? focus.Trees[builtTree] : null;
                if (tree != null && !shown.SetEquals(Shown(focus, tree)))
                {
                    var offset = scroll.scrollOffset;
                    Build(focus, tree);
                    scroll.scrollOffset = offset;
                }
            }
            Refresh(focus);
            RefreshDetail(focus);
        }

        void UpdateHighlights(Hoi4Focus focus)
        {
            highlightDirty = false;
            string query = findText.value?.Trim() ?? "";
            findHint.style.display = query.Length == 0 ? DisplayStyle.Flex : DisplayStyle.None;
            findClear.style.display = query.Length > 0 ? DisplayStyle.Flex : DisplayStyle.None;
            int count = 0;
            foreach (var item in items)
            {
                var f = focus.Focus(item.Focus);
                bool match = false;
                if (query.Length > 0 && NameOf(f).IndexOf(query, System.StringComparison.OrdinalIgnoreCase) >= 0) match = true;
                if (filtersOn.Count > 0)
                    foreach (string flt in f.Filters) if (filtersOn.Contains(flt)) { match = true; break; }
                item.Highlight = match;
                if (match) count++;
            }
            found.text = query.Length > 0 || filtersOn.Count > 0 ? $"{count} found" : "";
            nextRefresh = 0f;
        }

        void Refresh(Hoi4Focus focus)
        {
            ushort country = Player;
            int current = focus.Current(country);
            foreach (var item in items)
            {
                bool done = focus.IsDone(country, item.Focus);
                string state = done ? "completed" : item.Focus == current ? "current"
                    : focus.CanSelect(country, item.Focus) ? "can_start" : "unavailable";
                if (state != item.State)
                {
                    item.State = state;
                    Hoi4Sprites.Apply(item.Plate, Dir + (state == "current" ? "can_start" : state) + ".png");
                }
                bool glow = state == "current" || item.Highlight;
                item.Glow.style.display = glow ? DisplayStyle.Flex : DisplayStyle.None;
                item.GlowB.style.display = item.Glow.style.display;
            }

            bool linksChanged = false;
            foreach (var link in links)
            {
                bool green = focus.IsDone(country, link.Parent) && !Blocked(focus, country, link.Child);
                int frame = green ? (link.Dotted ? GreenDotted : GreenSolid) : (link.Dotted ? GreyDotted : GreySolid);
                if (frame == link.Frame) continue;
                link.Frame = frame;
                linksChanged = true;
            }
            if (linksChanged) RasterLinks();

            foreach (var x in exclusives)
            {
                int frame = focus.IsDone(country, x.Left) ? 1 : focus.IsDone(country, x.Right) ? 2 : 0;
                if (frame == x.Frame) continue;
                x.Frame = frame;
                Hoi4Sprites.Apply(x.Marker, $"{Dir}exclusive_{frame}.png");
            }
        }

        static bool Blocked(Hoi4Focus focus, ushort country, int f)
        {
            foreach (int x in focus.Focus(f).Exclusive) if (focus.IsDone(country, x)) return true;
            return false;
        }
    }
}
