using System.Collections;
using System.Collections.Generic;
using System.Text;
using Core;
using Hoi4.Characters;
using Hoi4.Doctrines;
using Hoi4.Politics;
using UnityEngine;
using UnityEngine.UIElements;

namespace Hoi4.UI
{
    /// <summary>
    /// GAME: HOI4's Officer Corps screen (interface/countryofficercorpview.gui), left of the map, opened by the top
    /// bar's last menu button. Structure is Resources/Hoi4UI/OfficerCorpsPanel.uxml, look is
    /// OfficerCorpsPanelStyle.uss + Hoi4Theme.uss; the slots and sections are built here from HOI4's positions.
    /// - The strip: three military high command slots and the theorist. Army, Navy and Air Force Command each
    ///   have their chief. They are the political screen's advisors (Hoi4Advisors): a slot opens the advisor
    ///   window (Hoi4AdvisorWindow) to hire, or to replace the one hired there.
    /// - A doctrine button per folder (land, naval, air, special forces): the grand doctrine's picture and a cell
    ///   a track (mastery levels reached; a star once complete), HOI4's tooltip. A click opens the doctrine view
    ///   on that folder (Hoi4DoctrinePanel), which takes this screen's place.
    /// - The modifier cells of each section (Hoi4OfficerCorps): the base value plus the country's modifier, green
    ///   or red when a source moves it the good or the bad way, with the breakdown in the tooltip.
    /// - The spirit plaques of army, navy and air (academy_spirit, army_spirit...: ideas chosen like laws, paid with
    ///   the branch's experience, Hoi4Laws): a plaque opens the spirit window (Hoi4LawWindow) and shows the held
    ///   spirit's picture on its emblem. Grey while empty, bronze with a spirit; banded while its window is open;
    ///   the glow on an empty one when the country can take one of its spirits now.
    ///   Prototype: Tools/prototypes/officers/render_spirits.py
    /// - Not in yet, drawn but inert: the preferred tactic, the roster buttons. The hq_ribbon
    ///   band (HQ templates, captured generals) is DLC content and left out, as HOI4 does without it.
    /// Selecting divisions closes it, as it does the other screens on the left.
    /// Values refresh four times a real second (a presentation throttle, not game time).
    /// </summary>
    public sealed class Hoi4OfficerCorpsPanel : MonoBehaviour
    {
        const float RefreshSeconds = 0.25f;
        const string Dir = "gfx/interface/officers/";
        const string Politics = "gfx/interface/politics/";
        const int SpiritRow = 56;   // spirit_row_offset: each of army, navy and air is this much taller with spirits
        static readonly Color Neutral = new Color32(0xEA, 0xC5, 0x22, 255), Good = new Color32(0x55, 0xA9, 0x5A, 255),
                              Bad = new Color32(0xD1, 0x51, 0x42, 255);

        /// <summary>A section as the gui places it in officer_core_view.</summary>
        sealed class Section
        {
            public string Key, Marble, Banner, TitleKey, Title;
            public int Y, Height;
            public Vector2 Emblem;
            public string ChiefSlot;            // null: none
            public Vector2 Chief;               // the slot's place: the chief container + the entry + the button
            public string Folder;               // the doctrine folder
            public Vector2 Doctrine;            // X_doctrine_button
            public int GridX, GridY, SlotWidth, Columns;
            public int SpiritsY;                // the spirit view's y in officer_core_view
            public (int x, int y, int frame, string slot)[] Spirits;
            public (int y, string textKey, string text, string tooltipKey)[] Rosters;
        }

        static readonly Section[] Sections =
        {
            new Section
            {
                Key = "army", Marble = "marble_army", Banner = "banner_army", TitleKey = "OFFICER_CORP_ARMY_DOCTRINE",
                Title = "Army Command", Y = 5, Height = 200 + SpiritRow, Emblem = new Vector2(-4, -7),
                ChiefSlot = "army_chief", Chief = new Vector2(90 + 45 - 30, -26 + 15 + 50),
                Folder = "land", Doctrine = new Vector2(260, -11), GridX = 4, GridY = 200 + SpiritRow - 68, SlotWidth = 72, Columns = 7,
                SpiritsY = 138, Spirits = new[] { (55, -56, 1, "academy_spirit"), (59, -56, 10, "army_spirit"), (63, -56, 4, "division_command_spirit") },
                Rosters = new[] { (36, "COMMANDER_ROSTER_ARMY_BUTTON", "Commanders", "COMMANDER_ROSTER_ARMY_TOOLTIP"),
                                  (70, "COMMANDER_ROSTER_DIVISION_BUTTON", "Officers", "COMMANDER_ROSTER_DIVISION_TOOLTIP") },
            },
            new Section
            {
                Key = "navy", Marble = "marble_navy", Banner = "banner_navy", TitleKey = "OFFICER_CORP_NAVY_DOCTRINE",
                Title = "Navy Command", Y = 209 + SpiritRow, Height = 200 + SpiritRow, Emblem = new Vector2(-4, -7),
                ChiefSlot = "navy_chief", Chief = new Vector2(92 + 45 - 30, 30 - 42 + 50),
                Folder = "naval", Doctrine = new Vector2(260, -10), GridX = 7, GridY = 200 + SpiritRow - 68, SlotWidth = 71, Columns = 7,
                SpiritsY = 386, Spirits = new[] { (55, -42, 1, "naval_academy_spirit"), (59, -42, 13, "navy_spirit"), (63, -42, 4, "naval_command_spirit") },
                Rosters = new[] { (36, "COMMANDER_ROSTER_NAVY_BUTTON", "Admirals", "COMMANDER_ROSTER_NAVY_TOOLTIP") },
            },
            new Section
            {
                Key = "air", Marble = "marble_air", Banner = "banner_air", TitleKey = "OFFICER_CORP_AIR_DOCTRINE",
                Title = "Air Force Command", Y = 414 + 2 * SpiritRow, Height = 200 + SpiritRow, Emblem = new Vector2(0, -6),
                ChiefSlot = "air_chief", Chief = new Vector2(94 + 45 - 30, -26 + 15 + 50),
                Folder = "air", Doctrine = new Vector2(260, -10), GridX = 7, GridY = 200 + SpiritRow - 68, SlotWidth = 71, Columns = 7,
                SpiritsY = 688, Spirits = new[] { (133, -88, 7, "air_force_spirit"), (151, -88, 4, "air_force_command_spirit") },
            },
            new Section
            {
                Key = "special_forces", Marble = "marble_army", Banner = "banner_army",
                TitleKey = "OFFICER_CORP_SPECIAL_FORCES_DOCTRINE", Title = "Special Forces",
                Y = 619 + 3 * SpiritRow, Height = 145, Emblem = new Vector2(-4, -4),
                Folder = "special_forces", Doctrine = new Vector2(360, 0), GridX = 12, GridY = 66, SlotWidth = 72, Columns = 5,
            },
        };

        public static Hoi4OfficerCorpsPanel Instance { get; private set; }
        public static bool IsOpen => Instance != null && Instance.open;

        UIDocument document;
        Hoi4AdvisorWindow advisors;
        Hoi4LawWindow spirits;
        VisualElement panel, staff, sections;
        bool open, built;
        float nextRefresh;
        ushort shownCountry;
        string shownSlots, shownDoctrines, shownSpirits;

        // what Refresh updates: an advisor slot, a doctrine button, a modifier cell
        sealed class SlotView { public string Slot; public int Index; public VisualElement Root, Picture, Badge; public Label Name; public int Hired; }
        sealed class DoctrineView { public string Folder; public VisualElement Icon, Numbers; }
        sealed class SpiritView { public string Slot; public int Frame, Held = -1; public VisualElement Bg, Glow, GlowNext, Emblem, Picture; public bool Glowing; }
        readonly List<SpiritView> plaques = new List<SpiritView>();
        sealed class CellView { public Hoi4OfficerCorps.Cell Cell; public Label Value; public string Shown; public int Sign = 2; }
        readonly List<SlotView> slots = new List<SlotView>();
        readonly List<DoctrineView> doctrines = new List<DoctrineView>();
        readonly List<CellView> cells = new List<CellView>();
        readonly StringBuilder key = new StringBuilder();

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Spawn()
        {
            if (!Hoi4.Hoi4Scenes.Active) return; // not in other scenes (the engine's StarterKit scene)
            var go = new GameObject("Hoi4OfficerCorpsPanel");
            DontDestroyOnLoad(go);
            go.AddComponent<Hoi4OfficerCorpsPanel>();
        }

        void Awake() => Instance = this;

        IEnumerator Start()
        {
            while (Engine.ArchonEngine.Instance == null || Engine.ArchonEngine.Instance.GameState == null)
                yield return null;

            var tree = Resources.Load<VisualTreeAsset>("Hoi4UI/OfficerCorpsPanel");
            var theme = Resources.Load<StyleSheet>("Hoi4UI/Hoi4Theme");
            var style = Resources.Load<StyleSheet>("Hoi4UI/OfficerCorpsPanelStyle");
            var advisorTree = Resources.Load<VisualTreeAsset>("Hoi4UI/AdvisorWindow");
            var advisorStyle = Resources.Load<StyleSheet>("Hoi4UI/AdvisorWindowStyle");
            var lawTree = Resources.Load<VisualTreeAsset>("Hoi4UI/LawWindow");
            var lawStyle = Resources.Load<StyleSheet>("Hoi4UI/LawWindowStyle");
            if (tree == null || theme == null || style == null || advisorTree == null || advisorStyle == null || lawTree == null || lawStyle == null)
            {
                ArchonLogger.LogWarning("Hoi4OfficerCorpsPanel: Resources/Hoi4UI/OfficerCorpsPanel.uxml or the stylesheets are missing, panel disabled", "game_ui");
                yield break;
            }

            PanelSettings settings = null;
            foreach (var doc in FindObjectsByType<UIDocument>())
                if (doc.panelSettings != null) { settings = doc.panelSettings; break; }
            if (settings == null)
            {
                ArchonLogger.LogWarning("Hoi4OfficerCorpsPanel: no UIDocument panel settings in the scene, panel disabled", "game_ui");
                yield break;
            }
            document = gameObject.AddComponent<UIDocument>();
            document.panelSettings = settings;
            document.sortingOrder = 45; // with the other left-side screens: over the state and unit panels, under the top bar
            yield return null;

            var root = document.rootVisualElement;
            root.pickingMode = PickingMode.Ignore;
            root.styleSheets.Add(theme);
            root.styleSheets.Add(style);
            root.styleSheets.Add(advisorStyle);
            root.styleSheets.Add(lawStyle);
            Hoi4Sprites.ApplyFont(root);

            var made = tree.Instantiate().Q("officer-corps-panel");
            Hoi4Sprites.Bind(made);
            root.Add(made);
            advisors = new Hoi4AdvisorWindow(root, advisorTree);
            spirits = new Hoi4LawWindow(root, lawTree);
            staff = made.Q("oc-staff");
            sections = made.Q("oc-sections");
            Hoi4Scrollbar.ApplyAll(made);
            made.Q<Label>("oc-title").text = Text("OFFICER_CORPS_LABEL", "Officer Corps").ToUpperInvariant();
            made.Q("oc-close").RegisterCallback<ClickEvent>(_ => Close());
            made.Q("oc-tactic").tooltip = Text("OFFICER_CORP_PREFERRED_TACTICS_SELECTION", "Preferred Tactics Selection").TrimEnd('\n')
                                          + "\nPreferred tactics are not in yet";
            panel = made;
        }

        void OnDestroy()
        {
            if (Instance == this) Instance = null;
            Hoi4ScrollCapture.Remove(this);
            if (advisors != null) Hoi4ScrollCapture.Remove(advisors);
            if (spirits != null) Hoi4ScrollCapture.Remove(spirits);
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

        /// <summary>The top bar's Officer Corps button.</summary>
        public void Toggle()
        {
            if (open) Close();
            else Open();
        }

        public void Open()
        {
            if (panel == null || Player == 0 || !Hoi4Advisors.IsReady) return;
            // the state view lives behind the left-side panels: drop the selected state (and its panel)
            Engine.ArchonEngine.Instance?.ProvinceSelector?.ClearSelection();
            if (Hoi4.Units.Hoi4UnitSelection.Instance != null) Hoi4.Units.Hoi4UnitSelection.Instance.Clear(); // and the divisions
            if (Hoi4DiplomacyPanel.IsOpen) Hoi4DiplomacyPanel.Instance.Close(); // back to the map mode before diplomacy
            Hoi4LeftPanels.CloseAll(); // they share the left side
            if (!built) Build();
            open = true;
            panel.style.display = DisplayStyle.Flex;
            shownCountry = 0; // refresh everything
            nextRefresh = 0f;
        }

        public void Close()
        {
            open = false;
            if (panel != null) panel.style.display = DisplayStyle.None;
            advisors?.Close();
            spirits?.Close();
        }

        // ---- build ------------------------------------------------------------------------------------

        static VisualElement Sprite(string file, float x, float y, params string[] classes)
        {
            var e = new VisualElement { pickingMode = PickingMode.Ignore };
            e.AddToClassList("spr");
            foreach (string c in classes) e.AddToClassList(c);
            e.style.left = x;
            e.style.top = y;
            if (file != null) Hoi4Sprites.Apply(e, file);
            return e;
        }

        /// <summary>Show a picture at its own size (times scale), its centre or its corner at (x, y); hidden when the
        /// file is missing.</summary>
        static void SetPicture(VisualElement e, string path, float x, float y, bool centred, float scale = 1f)
        {
            var tex = path != null ? Hoi4UiAssets.Texture(path, optional: true) : null;
            e.style.display = tex != null ? DisplayStyle.Flex : DisplayStyle.None;
            if (tex == null) return;
            float w = tex.width * scale, h = tex.height * scale;
            e.style.backgroundImage = new StyleBackground(tex);
            e.style.width = w;
            e.style.height = h;
            e.style.left = centred ? Mathf.Round(x - w / 2f) : x;
            e.style.top = centred ? Mathf.Round(y - h / 2f) : y;
        }

        static Label MakeLabel(string text, params string[] classes)
        {
            var l = new Label(text) { pickingMode = PickingMode.Ignore };
            l.AddToClassList("hoi4-label");
            foreach (string c in classes) l.AddToClassList(c);
            return l;
        }

        /// <summary>An advisor slot at (x, y): the card, its badge, and for a chief the name beside it.</summary>
        SlotView MakeSlot(VisualElement parent, string slot, int index, float x, float y, bool named)
        {
            var view = new SlotView { Slot = slot, Index = index, Hired = -1 };
            var e = new VisualElement { pickingMode = PickingMode.Position };
            e.AddToClassList("oc-slot");
            e.style.left = x;
            e.style.top = y;
            view.Root = e;
            view.Picture = new VisualElement { pickingMode = PickingMode.Ignore };
            view.Picture.AddToClassList("oc-slot-picture");
            e.Add(view.Picture);
            view.Badge = new VisualElement { pickingMode = PickingMode.Ignore };
            view.Badge.AddToClassList("spr");
            view.Badge.AddToClassList("oc-slot-badge");
            e.Add(view.Badge);
            if (named)
            {
                view.Name = MakeLabel("", "oc-slot-name");
                e.Add(view.Name);
            }
            string opener = slot + "/" + index;
            e.RegisterCallback<ClickEvent>(_ =>
            {
                if (shownCountry == 0 || Hoi4Advisors.SlotCount(slot) == 0) return;
                spirits.Close();
                advisors.Toggle(shownCountry, slot, Mathf.Max(0, view.Hired), opener);
            });
            Utils.Tooltips.Set(e, () => view.Hired > 0 ? Hoi4AdvisorWindow.Tooltip(shownCountry, view.Hired, slot, true) : null);
            parent.Add(e);
            slots.Add(view);
            return view;
        }

        void Build()
        {
            built = true;
            // high_command (-8, -8): its grid at (-30, 0) with 60 a slot, an entry at (30, -4), its button at (40, 60);
            // theorist (186, -8): the entry at (30, -4), the button at (43, 60)
            for (int i = 0; i < 3; i++) MakeSlot(staff, "high_command", i, 32 + i * 60, 48, false);
            MakeSlot(staff, "theorist", 0, 259, 48, false);

            float height = 0;
            foreach (var s in Sections)
            {
                var e = new VisualElement { pickingMode = PickingMode.Ignore };
                e.AddToClassList("oc-section");
                e.style.top = s.Y;
                e.style.height = s.Height;
                height = Mathf.Max(height, s.Y + s.Height);
                var marble = new VisualElement { pickingMode = PickingMode.Position };   // clicks stop here, not on the map
                marble.AddToClassList("oc-marble");
                Hoi4Sprites.Apply(marble, Dir + s.Marble + ".png");
                e.Add(marble);
                // the banner (516 x 242, drawn from 12 above) cut at the section's bottom: left whole it would reach below
                // the short special forces section and lengthen the scrolled list
                var bannerClip = new VisualElement { pickingMode = PickingMode.Ignore };
                bannerClip.AddToClassList("oc-banner-clip");
                bannerClip.style.height = s.Height + 12;
                bannerClip.Add(Sprite(Dir + s.Banner + ".png", 0, 0, "oc-banner"));
                e.Add(bannerClip);
                var emblem = new VisualElement { pickingMode = PickingMode.Ignore };
                emblem.AddToClassList("oc-emblem");
                SetPicture(emblem, $"{Dir}emblem_{s.Key}.png", s.Emblem.x, s.Emblem.y, false);
                e.Add(emblem);
                e.Add(MakeLabel(Text(s.TitleKey, s.Title), "oc-section-title"));

                if (s.ChiefSlot != null) MakeSlot(e, s.ChiefSlot, 0, s.Chief.x, s.Chief.y, true);
                BuildDoctrine(e, s);
                if (s.Rosters != null)
                    foreach (var (y, textKey, text, tooltipKey) in s.Rosters)
                    {
                        var b = Sprite(null, 382, y, "oc-roster");
                        Hoi4Sprites.Hook(b);
                        b.pickingMode = PickingMode.Position;
                        b.Add(MakeLabel(Text(textKey, text), "center", "oc-roster-label"));
                        // the title, then HOI4's delayed text
                        b.tooltip = Text(tooltipKey, "§H" + text + "§!") + "\n" + Text(tooltipKey + "_DELAYED", "") + "\n§RNot in yet§!";
                        e.Add(b);
                    }
                // spirit plaques: the view at (18, SpiritsY) of officer_core_view scaled 0.9, slot n at n * 188, the
                // entry's origo its centre (150 x 66), the plaque centred at (94, 46) of it
                if (s.Spirits != null)
                    for (int n = 0; n < s.Spirits.Length; n++)
                    {
                        var (px, py, frame, slot) = s.Spirits[n];
                        float cx = 18 + 0.9f * (n * 188 + px - 75 + 94), cy = s.SpiritsY - s.Y + 0.9f * (67 + py - 33 + 46);
                        var plaque = new VisualElement { pickingMode = PickingMode.Position };
                        plaque.AddToClassList("oc-plaque");
                        plaque.style.left = Mathf.Round(cx - 75.5f);
                        plaque.style.top = Mathf.Round(cy - 31.5f);
                        var view = new SpiritView { Slot = slot, Frame = frame };
                        view.Bg = Sprite(null, 0, 0, "oc-plaque-bg");
                        plaque.Add(view.Bg);
                        // X_spirit_glow, centred a pixel above the plaque's centre
                        view.Glow = Sprite(null, 4, -21, "oc-plaque-glow");
                        plaque.Add(view.Glow);
                        view.GlowNext = Sprite(null, 4, -21, "oc-plaque-glow");   // the frame it blends into
                        plaque.Add(view.GlowNext);
                        // the emblem: its dark frame (the one after the bright one) while no spirit is picked
                        view.Emblem = Sprite(null, 38, -17, "oc-plaque-icon");
                        plaque.Add(view.Emblem);
                        // spirit_icon: the held spirit's picture, centred 2 under the plaque's centre
                        view.Picture = new VisualElement { pickingMode = PickingMode.Ignore };
                        view.Picture.AddToClassList("oc-plaque-picture");
                        plaque.Add(view.Picture);
                        plaque.RegisterCallback<ClickEvent>(_ =>
                        {
                            if (shownCountry == 0 || Hoi4Laws.LawsOf(slot).Count == 0) return;
                            advisors.Close();
                            spirits.Toggle(shownCountry, slot);
                            shownSpirits = null;
                        });
                        // SPIRIT_ADD_IDEA "Click to add Spirit of the Academy", or the held spirit's own tooltip
                        Utils.Tooltips.Set(plaque, () => view.Held >= 0
                            ? Hoi4LawWindow.Tooltip(shownCountry, view.Held, true)
                            : Hoi4Text.Format(Text("SPIRIT_ADD_IDEA", "§GClick§! to add $GROUP|H$"), ("GROUP", Hoi4Text.Get(slot))));
                        plaques.Add(view);
                        e.Add(plaque);
                    }
                BuildCells(e, s);
                sections.Add(e);
            }
            sections.style.height = height + 4;
        }

        void BuildDoctrine(VisualElement section, Section s)
        {
            var view = new DoctrineView { Folder = s.Folder };
            var e = new VisualElement { pickingMode = PickingMode.Position };
            e.AddToClassList("oc-doctrine");
            e.style.left = s.Doctrine.x + 28;
            e.style.top = s.Doctrine.y + 45;
            var bg = Sprite($"{Dir}doctrine_button_{s.Folder}.png", 0, 0, "oc-doctrine-bg", "hoi4-button");
            e.Add(bg);
            view.Icon = new VisualElement { pickingMode = PickingMode.Ignore };
            view.Icon.AddToClassList("oc-doctrine-icon");
            e.Add(view.Icon);
            // number_container, centred under the picture: a box a track
            bool two = s.Folder == "special_forces";
            float width = two ? 37 : 69;
            var numbers = Sprite(Dir + (two ? "numbers_short.png" : "numbers.png"), Mathf.Round(44.5f - width / 2f), 50, "oc-doctrine-numbers");
            numbers.style.width = width;
            view.Numbers = numbers;
            e.Add(numbers);
            string folder = s.Folder;
            Utils.Tooltips.Set(e, () => DoctrineTooltip(shownCountry, folder), live: true);
            e.RegisterCallback<ClickEvent>(_ =>
            {
                advisors.Close();
                spirits.Close();
                Hoi4DoctrinePanel.Instance?.Open(folder);
            });
            section.Add(e);
            doctrines.Add(view);
        }

        void BuildCells(VisualElement section, Section s)
        {
            var list = Hoi4OfficerCorps.Cells(s.Key);
            for (int n = 0; n < list.Count; n++)
            {
                var cell = list[n];
                var e = new VisualElement { pickingMode = PickingMode.Position };
                e.AddToClassList("oc-cell");
                e.style.left = s.GridX + (n % s.Columns) * s.SlotWidth;
                e.style.top = s.GridY + (n / s.Columns) * 33;
                e.Add(Hoi4Sprites.Make("oc-cell-bg"));
                var icon = new VisualElement { pickingMode = PickingMode.Ignore };
                icon.AddToClassList("oc-cell-icon");
                SetPicture(icon, $"{Dir}mod_{cell.Key}.png", 5, 5, false);
                e.Add(icon);
                var view = new CellView { Cell = cell, Value = MakeLabel("", "right", "oc-cell-value") };
                e.Add(view.Value);
                Utils.Tooltips.Set(e, () => Hoi4OfficerCorps.Tooltip(shownCountry, cell), live: true);
                section.Add(e);
                cells.Add(view);
            }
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
            // the doctrine view over this screen takes its own Escape
            if (open && !Hoi4ConfirmDialog.IsOpen && !Hoi4DoctrinePanel.IsOpen && Hoi4DoctrinePanel.EscapeFrame != Time.frameCount
                && Utils.KeyboardFocus.KeyDown(KeyCode.Escape))
            {
                Hoi4Escape.Handled();
                if (advisors.IsOpen) advisors.Close(); // the advisor or spirit window first, like HOI4
                else if (spirits.IsOpen) spirits.Close();
                else Close();
            }
            if (open) advisors.HandleKeys();
            if (open) AnimateGlow();
            Hoi4ScrollCapture.Report(this, open ? panel : null);
            Hoi4ScrollCapture.Report(advisors, open && advisors.IsOpen ? advisors.Element : null);
            Hoi4ScrollCapture.Report(spirits, open && spirits.IsOpen ? spirits.Element : null);
            if (!open || Time.unscaledTime < nextRefresh) return;
            nextRefresh = Time.unscaledTime + RefreshSeconds;
            if (shownCountry != Player)
            {
                shownCountry = Player;
                shownSlots = shownDoctrines = shownSpirits = null;
            }
            RefreshSpirits(shownCountry);
            spirits.Refresh();
            RefreshSlots(shownCountry);
            RefreshDoctrines(shownCountry);
            RefreshCells(shownCountry);
            advisors.Refresh();
        }

        readonly Dictionary<string, List<int>> hiredBySlot = new Dictionary<string, List<int>>();

        void RefreshSlots(ushort country)
        {
            hiredBySlot.Clear();
            key.Clear();
            foreach (var view in slots)
            {
                if (!hiredBySlot.TryGetValue(view.Slot, out var list))
                    hiredBySlot[view.Slot] = list = Hoi4Advisors.Hired(country, view.Slot);
                key.Append(view.Index < list.Count ? list[view.Index] : 0).Append(',');
            }
            string now = key.ToString();
            if (now == shownSlots) return;
            shownSlots = now;
            foreach (var view in slots)
            {
                var list = hiredBySlot[view.Slot];
                int hired = view.Index < list.Count ? list[view.Index] : 0;
                view.Hired = hired;
                // the hired advisor's portrait with their category on its paper, else the empty card with the slot's badge
                string portrait = hired != 0 ? $"gfx/leaders/advisors/{Hoi4Characters.Key(hired)}.png" : null;
                if (portrait != null && Hoi4UiAssets.Texture(portrait, optional: true) == null) portrait = null;
                SetPicture(view.Picture, portrait ?? Dir + "slot.png", 0, 0, false);
                int category = hired != 0 ? Hoi4Characters.AdvisorCategory(hired, view.Slot) : 0;
                Hoi4Sprites.Apply(view.Badge, hired != 0 ? (category > 0 ? $"{Politics}trait_{category}.png" : null)
                                                         : $"{Politics}badge_{view.Slot}.png");
                if (view.Name != null) view.Name.text = hired != 0 ? Hoi4Characters.Name(hired) : "";
            }
        }

        int glowFrame = -1;

        const float GlowFrameSeconds = 3f;

        /// <summary>GFX_spirit_glow: three frames, each blended slowly into the next (HOI4's
        /// buttonstate_blendframes), so the sparkle shifts instead of jumping. Every frame, in real time.</summary>
        void AnimateGlow()
        {
            float t = Time.unscaledTime / GlowFrameSeconds;
            int frame = (int)t % 3;
            float blend = t - Mathf.Floor(t);
            bool newFrame = frame != glowFrame;
            glowFrame = frame;
            foreach (var view in plaques)
            {
                if (!view.Glowing) continue;
                if (newFrame)
                {
                    Hoi4Sprites.Apply(view.Glow, $"{Dir}spirit_glow_{frame}.png");
                    Hoi4Sprites.Apply(view.GlowNext, $"{Dir}spirit_glow_{(frame + 1) % 3}.png");
                }
                view.Glow.style.opacity = 1f - blend;
                view.GlowNext.style.opacity = blend;
            }
        }

        /// <summary>The plaques: grey while empty and bronze with a spirit, banded while its window is open, the
        /// glow on an empty slot when the country can take one of its spirits now.</summary>
        void RefreshSpirits(ushort country)
        {
            if (!Hoi4Laws.IsReady) return;
            key.Clear().Append(spirits.Slot).Append('|');
            foreach (var view in plaques)
            {
                int current = Hoi4Laws.Current(country, view.Slot);
                // the glow asks for an empty slot to be filled: none once it holds a spirit
                key.Append(current).Append(current < 0 && Hoi4Laws.CanChangeAny(country, view.Slot) ? '+' : ',');
            }
            string now = key.ToString();
            if (now == shownSpirits) return;
            shownSpirits = now;
            foreach (var view in plaques)
            {
                int held = Hoi4Laws.Current(country, view.Slot);
                view.Held = held;
                bool clicked = spirits.Slot == view.Slot;
                Hoi4Sprites.Apply(view.Bg, Dir + (held >= 0 ? "plaque" : "plaque_empty") + (clicked ? "_clicked" : "") + ".png");
                bool glow = held < 0 && Hoi4Laws.CanChangeAny(country, view.Slot);
                view.Glow.style.display = view.GlowNext.style.display = glow ? DisplayStyle.Flex : DisplayStyle.None;
                if (glow && !view.Glowing) glowFrame = -1;   // its sprites are set at the next frame
                view.Glowing = glow;
                Hoi4Sprites.Apply(view.Emblem, $"{Dir}spirit_icon_{(held >= 0 ? view.Frame : view.Frame + 1)}.png");
                string picture = held >= 0 ? Modifiers.Hoi4Modifiers.IdeaPicture(Hoi4Laws.Law(held).Id) : null;
                SetPicture(view.Picture, picture, 75.5f, 33.5f, true);
            }
        }

        void RefreshDoctrines(ushort country)
        {
            if (!Hoi4Doctrines.Ready) return;
            key.Clear();
            foreach (var view in doctrines)
            {
                key.Append(Hoi4Doctrines.GrandOf(country, view.Folder)).Append(':');
                foreach (var t in Hoi4Doctrines.TracksOf(country, view.Folder))
                    key.Append(t.Sub).Append('/').Append(t.Rewards).Append(t.Complete ? '!' : ',');
                key.Append(';');
            }
            string now = key.ToString();
            if (now == shownDoctrines) return;
            shownDoctrines = now;
            foreach (var view in doctrines)
            {
                string grand = Hoi4Doctrines.GrandOf(country, view.Folder);
                string picture = grand != null ? $"{Dir}doctrine_{grand}.png" : null;
                if (picture != null && Hoi4UiAssets.Texture(picture, optional: true) == null) picture = null;
                // centred on the button (89 x 77): the gui's (61, 69) from the container's centre, less the button's (28, 45)
                SetPicture(view.Icon, picture ?? $"{Dir}doctrine_none_{view.Folder}.png", 43, 34, true);
                view.Numbers.Clear();
                var tracks = Hoi4Doctrines.TracksOf(country, view.Folder);
                int boxes = view.Folder == "special_forces" ? 2 : 4;
                for (int i = 0; i < boxes; i++)
                {
                    var box = new VisualElement { pickingMode = PickingMode.Ignore };
                    box.AddToClassList("oc-doctrine-track");
                    var t = i < tracks.Count ? tracks[i] : null;
                    if (t != null && t.Complete)
                    {
                        var full = new VisualElement { pickingMode = PickingMode.Ignore };
                        full.AddToClassList("oc-doctrine-track-full");
                        Hoi4Sprites.Apply(full, Dir + "mastery.png");
                        box.Add(full);
                    }
                    else if (t != null && t.Sub != null)
                    {
                        var text = new Label(t.Rewards.ToString()) { pickingMode = PickingMode.Ignore };
                        text.AddToClassList("oc-doctrine-track-text");
                        box.Add(text);
                    }
                    view.Numbers.Add(box);
                }
            }
        }

        void RefreshCells(ushort country)
        {
            foreach (var view in cells)
            {
                double modifier = Hoi4OfficerCorps.Modifier(country, view.Cell);
                string text = Hoi4OfficerCorps.Shown(view.Cell, view.Cell.Base + modifier);
                int sign = System.Math.Abs(modifier) < 1e-9 ? 0 : (modifier > 0 ? 1 : -1) * view.Cell.Good;
                if (text != view.Shown) { view.Shown = text; view.Value.text = text; }
                if (sign != view.Sign)
                {
                    view.Sign = sign;
                    view.Value.style.color = sign == 0 ? Neutral : sign > 0 ? Good : Bad;
                }
            }
        }

        /// <summary>HOI4's tooltip of a doctrine button: the folder, the grand doctrine, each track's standing, and
        /// the prompt.</summary>
        static string DoctrineTooltip(ushort country, string folder)
        {
            if (!Hoi4Doctrines.Ready) return null;
            var sb = new StringBuilder();
            sb.Append("§H").Append(Hoi4Doctrines.FolderName(folder)).Append("§!\n\n");
            var grand = Hoi4Doctrines.Grand(Hoi4Doctrines.GrandOf(country, folder));
            if (grand == null)
                return sb.Append(Text("SELECT_GRAND_DOCTRINE_PROMPT", "§GClick§! to select a §HGrand Doctrine§!")).ToString();
            sb.Append(Hoi4Text.Format(Text("GRAND_DOCTRINE_TITLE", "Grand Doctrine: $NAME|H$"), ("NAME", grand.Name))).Append("\n");
            foreach (var t in Hoi4Doctrines.TracksOf(country, folder))
            {
                string name = Hoi4Doctrines.TrackOf(t.Track)?.Name ?? t.Track;
                var sub = Hoi4Doctrines.Sub(t.Sub);
                string line = sub == null ? Text("DOCTRINE_TRACK_INACTIVE", "$TRACK_NAME|H$ track: \n §g- Not active yet§!")
                    : t.Complete ? Text("DOCTRINE_TRACK_COMPLETED", "$TRACK_NAME|H$ track: \n - Completed")
                    : Text("DOCTRINE_TRACK_NUM_REWARDS", "$TRACK_NAME|H$ track: \n - $NUM_REWARDS|H$/$TOTAL_REWARDS|H$ Mastery levels reached");
                sb.Append('\n').Append(Hoi4Text.Format(line, ("TRACK_NAME", name), ("NUM_REWARDS", t.Rewards),
                                                       ("TOTAL_REWARDS", sub != null ? sub.Rewards.Length : 0)));
            }
            sb.Append('\n').Append(Hoi4Text.MoreLine).Append(Text("OPEN_DOCTRINE_VIEW_PROMPT", "§GClick§! to open the Doctrine View"));
            return sb.ToString().Replace("\\n", "\n");
        }
    }
}
