using System.Collections;
using System.Collections.Generic;
using Core;
using Hoi4.Focus;
using Hoi4.Modifiers;
using UnityEngine;
using UnityEngine.UIElements;

namespace Hoi4.UI
{
    /// <summary>
    /// GAME: HOI4's political screen (interface/countrypoliticsview.gui), left of the map, opened by the flag in the
    /// top bar. Structure is Resources/Hoi4UI/PoliticsPanel.uxml, look is PoliticsPanelStyle.uss + Hoi4Theme.uss.
    /// - Leader: the country's leader under the ruling ideology, with the portrait (Hoi4Politics).
    /// - National focus: the one in progress with its progress, else "Select a National Focus" and the days saved
    ///   while idle (Hoi4Focus). Its button opens the focus tree (Hoi4FocusPanel). The focus in progress shows its
    ///   icon over the blue glow (GFX_ongoing_focus_goal_polview, three frames blended a second, real time) and,
    ///   unless it is cancelable = no, the cancel button (CancelFocusCommand: its progress is kept as saved days).
    /// - National spirits: the country's ideas of a national spirit category (Hoi4Modifiers), then its dynamic
    ///   modifiers that have an icon (Hoi4Script: Deutsches Heer, Recovering Economy), six a row; more than six
    ///   are drawn at half size in two rows, like HOI4. The tooltip: name, what it grants (a dynamic modifier's
    ///   values read from its variables when shown), rules, the description and when a timed idea runs out.
    /// - Faction, ruling ideology, elections, the popularity pie and the parties (Hoi4Politics).
    /// - Ideas: a category per row (Hoi4IdeaCategories) with its slots: a law's slot shows the country's law, an
    ///   empty one its picture, an advisor's the hired advisor's portrait and category badge (empty: the slot's
    ///   badge). A law's slot opens the law window (Hoi4LawWindow) to change it, an advisor's the advisor window
    ///   (Hoi4AdvisorWindow) to hire or replace one. Organisations are not in yet.
    /// Selecting divisions closes it, as it does the other screens on the left.
    /// Values refresh four times a real second (a presentation throttle, not game time).
    /// </summary>
    public sealed class Hoi4PoliticsPanel : MonoBehaviour
    {
        const float RefreshSeconds = 0.25f;
        const float GoalBarWidth = 237f;
        const int SpiritsARow = 6, SmallSpiritsARow = 10;
        const string Dir = "gfx/interface/politics/";
        const string SelectFocus = "Select a National Focus";  // POLITICS_SELECT_FOCUS
        static readonly string[] MonthNames =
        {
            "January", "February", "March", "April", "May", "June",
            "July", "August", "September", "October", "November", "December",
        };

        public static Hoi4PoliticsPanel Instance { get; private set; }
        public static bool IsOpen => Instance != null && Instance.open;

        UIDocument document;
        Hoi4LawWindow laws;
        Hoi4AdvisorWindow advisors;
        VisualElement goalIcon, goalGlow, goalGlowB, goalCancel;
        int goalIconFocus = -2, goalGlowFrame = -1;
        VisualElement panel, viewBg, createFaction, leader, spirits, ideologyIcon, pie, parties, categories, goalBar;
        Label leaderName, goalTitle, faction, ideology, elections, exilesLabel;
        VisualElement exilesIcon;
        readonly VisualElement[] partyRows = new VisualElement[4];
        readonly float[] shares = new float[4];
        bool open;
        float nextRefresh;
        ushort shownCountry;
        string shownLeader, shownSpirits, shownSlots, shownIdeology, shownFactionName;
        bool shownFaction;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Spawn()
        {
            if (!Hoi4.Hoi4Scenes.Active) return; // not in other scenes (the engine's StarterKit scene)
            var go = new GameObject("Hoi4PoliticsPanel");
            DontDestroyOnLoad(go);
            go.AddComponent<Hoi4PoliticsPanel>();
        }

        void Awake() => Instance = this;

        IEnumerator Start()
        {
            while (Engine.ArchonEngine.Instance == null || Engine.ArchonEngine.Instance.GameState == null)
                yield return null;

            var tree = Resources.Load<VisualTreeAsset>("Hoi4UI/PoliticsPanel");
            var theme = Resources.Load<StyleSheet>("Hoi4UI/Hoi4Theme");
            var style = Resources.Load<StyleSheet>("Hoi4UI/PoliticsPanelStyle");
            var lawTree = Resources.Load<VisualTreeAsset>("Hoi4UI/LawWindow");
            var lawStyle = Resources.Load<StyleSheet>("Hoi4UI/LawWindowStyle");
            var advisorTree = Resources.Load<VisualTreeAsset>("Hoi4UI/AdvisorWindow");
            var advisorStyle = Resources.Load<StyleSheet>("Hoi4UI/AdvisorWindowStyle");
            if (tree == null || theme == null || style == null || lawTree == null || lawStyle == null
                || advisorTree == null || advisorStyle == null)
            {
                ArchonLogger.LogWarning("Hoi4PoliticsPanel: Resources/Hoi4UI/PoliticsPanel.uxml or the stylesheets are missing, panel disabled", "game_ui");
                yield break;
            }

            PanelSettings settings = null;
            foreach (var doc in FindObjectsByType<UIDocument>())
                if (doc.panelSettings != null) { settings = doc.panelSettings; break; }
            if (settings == null)
            {
                ArchonLogger.LogWarning("Hoi4PoliticsPanel: no UIDocument panel settings in the scene, panel disabled", "game_ui");
                yield break;
            }
            document = gameObject.AddComponent<UIDocument>();
            document.panelSettings = settings;
            document.sortingOrder = 45; // over the state and unit panels, under the top bar
            yield return null;

            var root = document.rootVisualElement;
            root.pickingMode = PickingMode.Ignore;
            root.styleSheets.Add(theme);
            root.styleSheets.Add(style);
            root.styleSheets.Add(lawStyle);
            root.styleSheets.Add(advisorStyle);
            Hoi4Sprites.ApplyFont(root);

            panel = tree.Instantiate().Q("politics-panel");
            Hoi4Sprites.Bind(panel);
            root.Add(panel);
            laws = new Hoi4LawWindow(root, lawTree);
            advisors = new Hoi4AdvisorWindow(root, advisorTree);
            viewBg = panel.Q("pol-view-bg");
            createFaction = panel.Q("pol-create-faction");
            leader = panel.Q("pol-leader");
            leaderName = panel.Q<Label>("pol-leader-name");
            goalTitle = panel.Q<Label>("pol-goal-title");
            goalBar = panel.Q("pol-goal-bar");
            goalIcon = panel.Q("pol-goal-icon");
            goalGlow = panel.Q("pol-goal-glow");
            goalGlowB = panel.Q("pol-goal-glow-b");
            goalCancel = panel.Q("pol-goal-cancel");
            goalCancel.RegisterCallback<ClickEvent>(evt =>
            {
                var gs = Engine.ArchonEngine.Instance?.GameState;
                if (gs != null && gs.TryExecuteCommand(new CancelFocusCommand { CountryId = Player }, out _)) nextRefresh = 0f;
            });
            spirits = panel.Q("pol-spirits");
            faction = panel.Q<Label>("pol-faction");
            ideologyIcon = panel.Q("pol-ideology-icon");
            exilesIcon = panel.Q("pol-exiles-icon");
            exilesLabel = panel.Q<Label>("pol-exiles-label");
            ideology = panel.Q<Label>("pol-ideology");
            elections = panel.Q<Label>("pol-elections");
            pie = panel.Q("pol-pie");
            pie.generateVisualContent += DrawPie;
            parties = panel.Q("pol-parties");
            categories = panel.Q("pol-categories");
            BuildParties();

            panel.Q("pol-close").RegisterCallback<ClickEvent>(_ => Close());
            panel.Q("pol-goal-button").RegisterCallback<ClickEvent>(_ => Hoi4FocusPanel.Instance?.Open()); // the focus tree

            // selecting divisions closes the screen, like the other left-side ones: their panel takes the left
            while (Hoi4.Units.Hoi4UnitSelection.Instance == null) yield return null;

        }

        void OnDestroy()
        {
            if (Instance == this) Instance = null;
            Hoi4ScrollCapture.Remove(this);
            if (laws != null) Hoi4ScrollCapture.Remove(laws);
            if (advisors != null) Hoi4ScrollCapture.Remove(advisors);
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

        /// <summary>The top bar's flag.</summary>
        public void Toggle()
        {
            if (open) Close();
            else Open();
        }

        /// <summary>Show the screen (the top bar's flag; the focus tree after a focus is started).</summary>
        public void Open()
        {
            if (panel == null || Player == 0 || !Hoi4Politics.IsReady) return;
            // the state view lives behind the left-side panels: drop the selected state (and its panel)
            Engine.ArchonEngine.Instance?.ProvinceSelector?.ClearSelection();
            if (Hoi4.Units.Hoi4UnitSelection.Instance != null) Hoi4.Units.Hoi4UnitSelection.Instance.Clear(); // and the divisions
            if (Hoi4DiplomacyPanel.IsOpen) Hoi4DiplomacyPanel.Instance.Close(); // back to the map mode before diplomacy
            Hoi4LeftPanels.CloseAll(); // they share the left side
            open = true;
            panel.style.display = DisplayStyle.Flex;
            shownCountry = 0; // rebuild
            goalIconFocus = -2;
            nextRefresh = 0f;
        }

        public void Close()
        {
            open = false;
            if (panel != null) panel.style.display = DisplayStyle.None;
            laws?.Close();
            advisors?.Close();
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
            if (open && global::Utils.KeyboardFocus.KeyDown(KeyCode.Escape))
            {
                Hoi4Escape.Handled();
                if (laws.IsOpen) laws.Close(); // the law or advisor window first, like HOI4
                else if (advisors.IsOpen) advisors.Close();
                else Close();
            }
            if (open) advisors.HandleKeys();
            Hoi4ScrollCapture.Report(this, open ? panel : null);
            Hoi4ScrollCapture.Report(laws, open && laws.IsOpen ? laws.Element : null);
            Hoi4ScrollCapture.Report(advisors, open && advisors.IsOpen ? advisors.Element : null);
            if (open) AnimateGoalGlow();
            if (!open || Time.unscaledTime < nextRefresh) return;
            nextRefresh = Time.unscaledTime + RefreshSeconds;
            if (shownCountry != Player)
            {
                shownCountry = Player;
                shownLeader = shownSpirits = shownSlots = shownIdeology = null;
                shownFaction = false;
            }
            Refresh();
        }

        void Refresh()
        {
            ushort country = shownCountry;
            var gameState = Engine.ArchonEngine.Instance.GameState;
            string tag = gameState.Countries.GetCountryTag(country);
            string ruling = Hoi4Politics.Ruling(country);

            // leader: the portrait of the leader under the ruling ideology
            string leaderKey = tag + "_" + ruling;
            if (leaderKey != shownLeader)
            {
                shownLeader = leaderKey;
                var tex = Hoi4UiAssets.Texture($"gfx/leaders/{leaderKey}.png", optional: true)
                          ?? Hoi4UiAssets.Texture(Dir + "leader_unknown.png");
                leader.style.backgroundImage = tex != null ? new StyleBackground(tex) : new StyleBackground(StyleKeyword.None);
                leaderName.text = Hoi4Politics.Leader(country) ?? "";
            }

            RefreshFocus(country);
            RefreshSpirits(country);

            // faction: its name in the background's name box, else the Create Faction button on the plain background
            string factionName = Hoi4Politics.Faction(country);
            if (!shownFaction || factionName != shownFactionName)
            {
                shownFaction = true;
                shownFactionName = factionName;
                faction.text = factionName ?? "";
                Hoi4Sprites.Apply(viewBg, Dir + (factionName != null ? "view_bg_faction.png" : "view_bg.png"));
                createFaction.style.display = factionName != null ? DisplayStyle.None : DisplayStyle.Flex;
            }

            // ideology, elections
            if (ruling != shownIdeology)
            {
                shownIdeology = ruling;
                Hoi4Sprites.Apply(ideologyIcon, $"{Dir}ideology_{ruling}.png");
                ideology.text = Hoi4Politics.IdeologyName(ruling);
                // the middle button: Exiled Governments where the ideology hosts them, else Collaborations
                bool exiles = Hoi4Politics.HostsExiles(ruling);
                exilesIcon.EnableInClassList("pol-icon-exiles", exiles);
                exilesIcon.EnableInClassList("pol-icon-collaboration", !exiles);
                exilesLabel.text = exiles ? "Exiled Governments" : "Collaborations"; // MANAGE_EXILED_GOVERNMENTS, SHOW_COLLABORATIONS
            }
            var now = gameState.Time.GetCurrentGameTime();
            elections.text = Hoi4Politics.NextElection(country, now.Year, now.Month, now.Day, out int y, out int m, out int d)
                ? $"Next Election\n{d} {MonthNames[Mathf.Clamp(m - 1, 0, 11)]} {y}"   // POLITICS_NEXTELECTION
                : "No Elections";                                                      // POLITICS_NOELECTIONS

            // popularity: the pie and the parties
            bool redraw = false;
            for (int i = 0; i < partyRows.Length; i++)
            {
                string id = Hoi4Politics.Ideologies[i];
                float share = Hoi4Politics.Popularity(country, id).ToFloat();
                if (!Mathf.Approximately(share, shares[i])) { shares[i] = share; redraw = true; }
                partyRows[i].Q<Label>(className: "pol-party-name").text = $"{Hoi4Politics.PartyName(country, id)} ({Mathf.RoundToInt(share * 100f)})";
                partyRows[i].EnableInClassList("leading", id == ruling);
                partyRows[i].Q(className: "pol-party-colour").style.unityBackgroundImageTintColor = (Color)Hoi4Politics.IdeologyColor(i);
            }
            if (redraw) pie.MarkDirtyRepaint();

            RefreshSlots(country);
            laws.Refresh();
            advisors.Refresh();
        }

        void RefreshFocus(ushort country)
        {
            var focus = Hoi4Focus.Instance;
            float fill = 0f;
            string title = SelectFocus;
            if (focus != null && focus.IsReady)
            {
                var current = focus.Focus(focus.Current(country));
                if (current != null)
                {
                    title = Hoi4FocusPanel.Instance != null ? Hoi4FocusPanel.Instance.FocusName(country, current.Id) : Pretty(current.Id);
                    fill = current.Days > 0 ? Mathf.Clamp01(focus.Progress(country) / (float)current.Days) : 0f;
                }
                else fill = Mathf.Clamp01(focus.Saved(country) / (float)Hoi4Focus.MaxSavedDays); // saved while idle
            }
            goalTitle.text = title;
            goalBar.style.width = Mathf.Round(GoalBarWidth * fill);

            // the icon of the focus in progress over its glow, and its cancel button
            int running = focus != null && focus.IsReady ? focus.Current(country) : -1;
            if (running != goalIconFocus)
            {
                goalIconFocus = running;
                var def = running >= 0 ? focus.Focus(running) : null;
                var tex = def != null ? Hoi4FocusPanel.Instance?.IconOf(def) : null;
                if (tex != null)
                {
                    goalIcon.style.backgroundImage = new StyleBackground(tex);
                    goalIcon.style.width = tex.width;
                    goalIcon.style.height = tex.height;
                    goalIcon.style.left = 47f - tex.width / 2f;
                    goalIcon.style.top = 48f - tex.height / 2f;
                }
                else
                {
                    // none running: GFX_goal_unknown (set inline like the sprite binding does, so set it back)
                    Hoi4Sprites.Apply(goalIcon, "gfx/interface/politics/goal_unknown.png");
                    goalIcon.style.width = 94f;
                    goalIcon.style.height = 76f;
                    goalIcon.style.left = 0f;
                    goalIcon.style.top = 10f;
                }
                var shown = running >= 0 ? DisplayStyle.Flex : DisplayStyle.None;
                goalGlow.style.display = shown;
                goalGlowB.style.display = shown;
            }
            goalCancel.style.display = running >= 0 && focus.CanCancel(country) ? DisplayStyle.Flex : DisplayStyle.None;
        }

        /// <summary>The glow's three frames cross-faded at a frame a second (real time, like the focus tree's), as
        /// HOI4's buttonstate_blendframes lerps them. The sprite's alpha is already made as faint as HOI4's gamma-space
        /// blending (the converter's gamma_alpha).</summary>
        void AnimateGoalGlow()
        {
            if (goalGlow == null || goalGlow.style.display == DisplayStyle.None) return;
            float t = Time.unscaledTime;
            int frame = Mathf.FloorToInt(t) % 3;
            float blend = Mathf.SmoothStep(0f, 1f, t - Mathf.Floor(t));
            if (frame != goalGlowFrame)
            {
                goalGlowFrame = frame;
                Hoi4Sprites.Apply(goalGlow, $"gfx/interface/politics/goal_glow_{frame}.png");
                Hoi4Sprites.Apply(goalGlowB, $"gfx/interface/politics/goal_glow_{(frame + 1) % 3}.png");
            }
            goalGlow.style.opacity = 1f - blend;
            goalGlowB.style.opacity = blend;
        }

        /// <summary>A focus id as a title until focus names are converted: "industrial_effort" -> "Industrial Effort".</summary>
        static string Pretty(string id)
        {
            var words = id.Split('_');
            for (int i = 0; i < words.Length; i++)
                if (words[i].Length > 0 && !(i == 0 && words[i].Length == 3 && words[i] == words[i].ToUpperInvariant()))
                    words[i] = char.ToUpperInvariant(words[i][0]) + words[i].Substring(1);
            // a country's own focus starts with its tag (GER_rhineland): leave the tag out
            int from = words.Length > 1 && words[0].Length == 3 && words[0] == words[0].ToUpperInvariant() ? 1 : 0;
            return string.Join(" ", words, from, words.Length - from);
        }

        // the spirits shown: an idea, or a dynamic modifier (dynamic: true)
        readonly List<(string name, bool dynamic)> spiritList = new List<(string, bool)>();

        /// <summary>A national spirit's tooltip as HOI4 writes it: its name, what it grants one modifier a line,
        /// its rules (ticked or crossed), a dashed line and its description, and the date a timed idea runs out.</summary>
        static string SpiritTooltip(ushort country, string name, bool dynamic)
        {
            var sb = new System.Text.StringBuilder();
            string desc;
            if (dynamic)
            {
                var shown = Hoi4.Scripts.Hoi4Script.DynamicModifierShown(name);
                sb.Append(Hoi4Text.Yellow(shown.name));
                string grants = Hoi4ModifierText.Lines(Hoi4.Scripts.Hoi4Script.DynamicModifierValues(country, name), "\n");
                if (grants.Length > 0) sb.Append('\n').Append(grants);
                desc = shown.desc;
            }
            else
            {
                sb.Append(Hoi4Text.Yellow(Hoi4Modifiers.IdeaName(name)));
                string grants = Hoi4ModifierText.Lines(Hoi4Modifiers.IdeaModifiers(name), "\n");
                if (grants.Length > 0) sb.Append('\n').Append(grants);
                foreach (var (rule, yes) in Hoi4Modifiers.IdeaRules(name))
                    sb.Append('\n').Append(yes ? "£trigger_yes£" : "£trigger_no£").Append(rule);
                desc = Hoi4Modifiers.IdeaDesc(name);
            }
            // SEPARATION_LINE ends with its own line break
            if (!string.IsNullOrEmpty(desc))
                sb.Append('\n').Append(Hoi4Text.Get("SEPARATION_LINE")).Append("§D").Append(Hoi4Loc.Fill(desc, country)).Append("§!");
            ulong end = dynamic ? 0 : Hoi4Modifiers.Expiry(country, name);
            var time = Engine.ArchonEngine.Instance?.GameState?.Time;
            if (end > 0 && time != null)
            {
                ulong now = time.CurrentTick;
                var d = time.GetCurrentGameTime().AddHours((int)(end > now ? end - now : 0));
                string date = $"{d.Day} {MonthNames[Mathf.Clamp(d.Month - 1, 0, 11)]}, {d.Year}";
                sb.Append('\n').Append(Hoi4Text.Format(Hoi4Text.Get("TIMED_IDEA_DATE"), ("DATE", date)));
            }
            return sb.ToString();
        }

        void RefreshSpirits(ushort country)
        {
            spiritList.Clear();
            foreach (string idea in Hoi4Modifiers.Ideas(country))
                if (Hoi4IdeaCategories.IsSpirit(Hoi4Modifiers.IdeaCategory(idea))) spiritList.Add((idea, false));
            // HOI4 lists the dynamic modifiers with an icon after the ideas, in the order they were gained
            foreach (string m in Hoi4.Scripts.Hoi4Script.DynamicModifiers(country))
                if (Hoi4.Scripts.Hoi4Script.DynamicModifierShown(m).picture != null) spiritList.Add((m, true));
            var names = new List<string>(spiritList.Count);
            foreach (var (n, _) in spiritList) names.Add(n);
            string key = string.Join(",", names);
            if (key == shownSpirits) return;
            shownSpirits = key;
            spirits.Clear();
            // HOI4: six of 59 x 68 in a row; more are drawn at half size, ten a row (spirit_grid_over_defined)
            bool small = spiritList.Count > SpiritsARow;
            spirits.EnableInClassList("small", small);
            int max = small ? SmallSpiritsARow * 2 : SpiritsARow;
            for (int i = 0; i < spiritList.Count && i < max; i++)
            {
                var (spirit, dynamic) = spiritList[i];
                var slot = new VisualElement { pickingMode = PickingMode.Position };
                // live: a dynamic modifier's values follow its variables (consumer goods reduced while it is up),
                // a timed idea's end can be pushed back
                global::Utils.Tooltips.Set(slot, () => SpiritTooltip(country, spirit, dynamic), live: true);
                slot.AddToClassList("pol-spirit");
                if (small) { slot.style.width = 33; slot.style.height = 34; }
                var icon = new VisualElement { pickingMode = PickingMode.Ignore };
                icon.AddToClassList("pol-spirit-icon");
                SetPicture(icon, dynamic ? Hoi4.Scripts.Hoi4Script.DynamicModifierShown(spirit).picture
                                         : Hoi4Modifiers.IdeaPicture(spirit), small ? 0.5f : 1f);
                slot.Add(icon);
                spirits.Add(slot);
            }
        }

        /// <summary>Show a picture at its own size (times scale); hidden when the file is missing.</summary>
        static void SetPicture(VisualElement e, string path, float scale = 1f)
        {
            var tex = path != null ? Hoi4UiAssets.Texture(path, optional: true) : null;
            e.style.display = tex != null ? DisplayStyle.Flex : DisplayStyle.None;
            if (tex == null) return;
            e.style.backgroundImage = new StyleBackground(tex);
            e.style.width = tex.width * scale;
            e.style.height = tex.height * scale;
        }

        void BuildParties()
        {
            parties.Clear();
            for (int i = 0; i < partyRows.Length; i++)
            {
                var row = new VisualElement { pickingMode = PickingMode.Ignore };
                row.AddToClassList("pol-party");
                row.Add(Hoi4Sprites.Make("pol-party-leading"));
                row.Add(Hoi4Sprites.Make("pol-party-colour-bg"));
                row.Add(Hoi4Sprites.Make("pol-party-colour"));
                var name = new Label { pickingMode = PickingMode.Ignore };
                name.AddToClassList("hoi4-label");
                name.AddToClassList("pol-party-name");
                row.Add(name);
                parties.Add(row);
                partyRows[i] = row;
                shares[i] = -1f;
            }
        }

        /// <summary>HOI4's pie chart: slices in the ideologies' order, counter-clockwise from 3 o'clock.</summary>
        void DrawPie(MeshGenerationContext context)
        {
            var rect = pie.contentRect;
            var centre = rect.center;
            float radius = Mathf.Min(rect.width, rect.height) / 2f;
            var painter = context.painter2D;
            float total = 0f;
            for (int i = 0; i < shares.Length; i++) total += Mathf.Max(0f, shares[i]);
            if (total <= 0f || radius <= 0f) return;
            float angle = 0f; // degrees, growing counter-clockwise on screen (painter angles grow clockwise)
            for (int i = 0; i < shares.Length; i++)
            {
                float sweep = Mathf.Max(0f, shares[i]) / total * 360f;
                if (sweep <= 0.01f) continue;
                painter.fillColor = (Color)Hoi4Politics.IdeologyColor(i);
                painter.BeginPath();
                if (sweep >= 359.9f) painter.Arc(centre, radius, 0f, 360f);
                else
                {
                    painter.MoveTo(centre);
                    painter.Arc(centre, radius, -(angle + sweep), -angle);
                    painter.ClosePath();
                }
                painter.Fill();
                angle += sweep;
            }
        }

        // ---- idea categories --------------------------------------------------------------------------

        readonly System.Text.StringBuilder slotKey = new System.Text.StringBuilder();
        readonly Dictionary<string, List<int>> hiredBySlot = new Dictionary<string, List<int>>();

        void RefreshSlots(ushort country)
        {
            var cats = Hoi4IdeaCategories.Categories;
            // what each idea slot holds now (a law, an advisor); organisations are not in yet
            slotKey.Clear();
            hiredBySlot.Clear();
            foreach (var cat in cats)
                foreach (var slot in cat.Slots)
                {
                    if (slot.Character && !hiredBySlot.ContainsKey(slot.Slot))
                        hiredBySlot[slot.Slot] = Hoi4.Politics.Hoi4Advisors.Hired(country, slot.Slot);
                    slotKey.Append(slot.Character ? null : IdeaIn(country, slot.Slot)).Append(',');
                }
            foreach (var kv in hiredBySlot) slotKey.Append(kv.Key).Append(':').Append(string.Join(",", kv.Value)).Append(';');
            string key = slotKey.ToString();
            if (key == shownSlots) return;
            shownSlots = key;
            categories.Clear();
            foreach (var cat in cats)
            {
                var entry = new VisualElement { pickingMode = PickingMode.Ignore };
                entry.AddToClassList("pol-category");
                entry.Add(Hoi4Sprites.Make("pol-category-header"));
                var icon = new VisualElement { pickingMode = PickingMode.Ignore };
                icon.AddToClassList("spr");
                icon.AddToClassList("pol-category-icon");
                Hoi4Sprites.Apply(icon, $"{Dir}category_{cat.Id}.png");
                entry.Add(icon);
                var name = new Label(cat.Name) { pickingMode = PickingMode.Ignore };
                name.AddToClassList("hoi4-label");
                name.AddToClassList("pol-category-name");
                entry.Add(name);
                var nth = new Dictionary<string, int>();   // a character slot's how-manyth of its kind
                for (int i = 0; i < cat.Slots.Length; i++)
                {
                    var slot = cat.Slots[i];
                    string idea = slot.Character ? null : IdeaIn(country, slot.Slot);
                    int hired = 0;
                    if (slot.Character)
                    {
                        nth.TryGetValue(slot.Slot, out int k);
                        nth[slot.Slot] = k + 1;
                        var list = hiredBySlot[slot.Slot];
                        if (k < list.Count) hired = list[k];
                    }
                    var e = new VisualElement { pickingMode = PickingMode.Position };
                    e.AddToClassList("pol-slot");
                    e.EnableInClassList("filled", idea != null || hired != 0);
                    e.style.left = 17 + i * 80;
                    if (idea != null)
                    {
                        // a law or a chosen idea (industrial concern): its full tooltip, as in the law window
                        int held = Hoi4.Politics.Hoi4Laws.Find(idea);
                        string heldIdea = idea;
                        if (held >= 0) global::Utils.Tooltips.Set(e, () => Hoi4LawWindow.Tooltip(country, held, true));
                        else global::Utils.Tooltips.Set(e, () => Hoi4Loc.Fill(Hoi4Modifiers.IdeaName(heldIdea), country));
                    }
                    if (!slot.Character && Hoi4.Politics.Hoi4Laws.LawsOf(slot.Slot).Count > 0)
                    {
                        string lawSlot = slot.Slot;
                        e.AddToClassList("law");
                        e.RegisterCallback<ClickEvent>(_ => { advisors.Close(); laws.Toggle(country, lawSlot); });
                    }
                    if (slot.Character && Hoi4.Politics.Hoi4Advisors.SlotCount(slot.Slot) > 0)
                    {
                        // an advisor slot opens the advisor window: to hire, or to replace the one hired there
                        string advisorSlot = slot.Slot;
                        int advisor = hired;
                        string opener = cat.Id + "/" + i;   // which of the category's slots
                        e.AddToClassList("law");
                        e.RegisterCallback<ClickEvent>(_ => { laws.Close(); advisors.Toggle(country, advisorSlot, advisor, opener); });
                        if (hired != 0)
                            global::Utils.Tooltips.Set(e, () => Hoi4AdvisorWindow.Tooltip(country, advisor, advisorSlot, true));
                    }
                    var picture = new VisualElement { pickingMode = PickingMode.Ignore };
                    picture.AddToClassList("pol-slot-picture");
                    string file = idea != null ? Hoi4Modifiers.IdeaPicture(idea)
                        : hired != 0 ? $"gfx/leaders/advisors/{Hoi4.Characters.Hoi4Characters.Key(hired)}.png" : null;
                    if (file != null && hired != 0 && Hoi4UiAssets.Texture(file, optional: true) == null) file = null;
                    SetPicture(picture, file ?? $"{Dir}slot_{slot.Slot}.png");
                    e.Add(picture);
                    if (slot.Character)
                    {
                        var badge = new VisualElement { pickingMode = PickingMode.Ignore };
                        badge.AddToClassList("spr");
                        badge.AddToClassList("pol-slot-badge");
                        // empty: the slot's badge; hired: their category on the portrait's paper
                        int category = hired != 0 ? Hoi4.Characters.Hoi4Characters.AdvisorCategory(hired, slot.Slot) : 0;
                        Hoi4Sprites.Apply(badge, hired != 0 ? (category > 0 ? $"{Dir}trait_{category}.png" : null)
                                                            : $"{Dir}badge_{slot.Slot}.png");
                        e.Add(badge);
                    }
                    entry.Add(e);
                }
                categories.Add(entry);
            }
        }

        /// <summary>The country's law of a law slot (or its industrial concern), null when it has none. Only ideas with
        /// a picture count: the converter writes those of laws and chosen slots, so a manufacturer a history file adds
        /// leaves its slot empty until organisations are in.</summary>
        static string IdeaIn(ushort country, string category)
        {
            foreach (string idea in Hoi4Modifiers.Ideas(country))
                if (Hoi4Modifiers.IdeaCategory(idea) == category && Hoi4Modifiers.IdeaPicture(idea) != null) return idea;
            return null;
        }
    }
}
