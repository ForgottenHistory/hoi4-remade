using System.Collections;
using System.Collections.Generic;
using Core;
using Hoi4.Research;
using UnityEngine;
using UnityEngine.UIElements;
using FP = Core.Data.FixedPoint64;

namespace Hoi4.UI
{
    /// <summary>
    /// GAME: HOI4's research screen (interface/countrytechnologyview.gui), left of the map, opened by the top bar's
    /// research button or W. Structure is Resources/Hoi4UI/ResearchPanel.uxml (+ ResearchSlot.uxml per slot), look is
    /// ResearchPanelStyle.uss + Hoi4Theme.uss. Data from Hoi4Research.
    /// - Research Slots tab: limited bonuses, research speed, one entry per slot. An empty slot glows (the two glow
    ///   frames blended, like HOI4) and its bar shows the research saved while idle, out of 30 days.
    /// - Experimental Facilities tab: a placeholder.
    /// - Clicking a slot opens the tech tree (Hoi4TechTreePanel) to pick its tech.
    /// Values refresh four times a real second (a presentation throttle, not game time).
    /// </summary>
    public sealed class Hoi4ResearchPanel : MonoBehaviour
    {
        const float RefreshSeconds = 0.25f;
        const float BarWidth = 377f;
        const string EmptyText = "Select a technology to research"; // UNUSED_SLOT

        public static Hoi4ResearchPanel Instance { get; private set; }
        public static bool IsOpen => Instance != null && Instance.open;

        UIDocument document;
        VisualElement panel, slotsPage, facilitiesPage, tabSlots, tabFacilities;
        ScrollView slotList;
        Label speed;
        VisualTreeAsset slotTree;
        readonly List<VisualElement> entries = new List<VisualElement>();
        bool open, facilities;
        float nextRefresh;
        ushort shownCountry;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Spawn()
        {
            if (!Hoi4.Hoi4Scenes.Active) return; // not in other scenes (the engine's StarterKit scene)
            var go = new GameObject("Hoi4ResearchPanel");
            DontDestroyOnLoad(go);
            go.AddComponent<Hoi4ResearchPanel>();
        }

        void Awake() => Instance = this;

        IEnumerator Start()
        {
            while (Engine.ArchonEngine.Instance == null || Engine.ArchonEngine.Instance.GameState == null)
                yield return null;

            var tree = Resources.Load<VisualTreeAsset>("Hoi4UI/ResearchPanel");
            slotTree = Resources.Load<VisualTreeAsset>("Hoi4UI/ResearchSlot");
            var theme = Resources.Load<StyleSheet>("Hoi4UI/Hoi4Theme");
            var style = Resources.Load<StyleSheet>("Hoi4UI/ResearchPanelStyle");
            if (tree == null || slotTree == null || theme == null || style == null)
            {
                ArchonLogger.LogWarning("Hoi4ResearchPanel: Resources/Hoi4UI/ResearchPanel.uxml, ResearchSlot.uxml or the stylesheets are missing, panel disabled", "game_ui");
                yield break;
            }

            PanelSettings settings = null;
            foreach (var doc in FindObjectsByType<UIDocument>())
                if (doc.panelSettings != null) { settings = doc.panelSettings; break; }
            if (settings == null)
            {
                ArchonLogger.LogWarning("Hoi4ResearchPanel: no UIDocument panel settings in the scene, panel disabled", "game_ui");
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
            Hoi4Sprites.ApplyFont(root);

            panel = tree.Instantiate().Q("research-panel");
            Hoi4Sprites.Bind(panel);
            root.Add(panel);
            slotsPage = panel.Q("rs-slots-page");
            facilitiesPage = panel.Q("rs-facilities-page");
            slotList = panel.Q<ScrollView>("rs-slots");
            Hoi4Scrollbar.ApplyAll(panel); // HOI4's scrollbars
            speed = panel.Q<Label>("rs-speed");
            tabSlots = panel.Q("rs-tab-slots");
            tabFacilities = panel.Q("rs-tab-facilities");

            panel.Q("rs-close").RegisterCallback<ClickEvent>(_ => Close());
            tabSlots.RegisterCallback<ClickEvent>(_ => ShowTab(false));
            tabFacilities.RegisterCallback<ClickEvent>(_ => ShowTab(true));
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

        // ---- open / close -----------------------------------------------------------------------------

        /// <summary>The top bar's research button.</summary>
        public void Toggle()
        {
            // from the tech tree, the button goes back to this screen
            if (open && Hoi4TechTreePanel.IsOpen) Hoi4TechTreePanel.Instance.Close();
            else if (open) Close();
            else Open();
        }

        void Open()
        {
            if (panel == null || Player == 0) return;
            // the state view lives behind the left-side panels: drop the selected state (and its panel)
            Engine.ArchonEngine.Instance?.ProvinceSelector?.ClearSelection();
            if (Hoi4.Units.Hoi4UnitSelection.Instance != null) Hoi4.Units.Hoi4UnitSelection.Instance.Clear(); // and the divisions
            if (Hoi4DiplomacyPanel.IsOpen) Hoi4DiplomacyPanel.Instance.Close(); // back to the map mode before diplomacy
            Hoi4LeftPanels.CloseAll(); // they share the left side
            open = true;
            panel.style.display = DisplayStyle.Flex;
            shownCountry = 0; // rebuild the slots
            nextRefresh = 0f;
        }

        public void Close()
        {
            open = false;
            if (Hoi4TechTreePanel.IsOpen) Hoi4TechTreePanel.Instance.Close();
            if (panel != null) panel.style.display = DisplayStyle.None;
        }

        void ShowTab(bool showFacilities)
        {
            facilities = showFacilities;
            tabSlots.EnableInClassList("selected", !facilities);
            tabFacilities.EnableInClassList("selected", facilities);
            slotsPage.EnableInClassList("rs-hidden", facilities);
            facilitiesPage.EnableInClassList("rs-hidden", !facilities);
        }

        // ---- update -----------------------------------------------------------------------------------

        void Update()
        {
            if (panel == null) return;
            if (!Core.Systems.SimulationThread.IsStateAvailable) return; // the hours are still running: this frame reads no game state
            var research = Hoi4Research.Instance;
            if (Player == 0 || research == null || !research.IsReady || Hoi4.War.Hoi4War.Instance?.Conference != null)
            {
                if (open) Close();
                return;
            }
            if (global::Utils.KeyboardFocus.KeyDown(KeyCode.W)) Toggle();
            // Escape closes the tech tree first, then this
            if (open && !Hoi4TechTreePanel.IsOpen && Hoi4TechTreePanel.EscapeFrame != Time.frameCount
                && global::Utils.KeyboardFocus.KeyDown(KeyCode.Escape)) { Hoi4Escape.Handled(); Close(); }
            Hoi4ScrollCapture.Report(this, open ? panel : null);
            if (!open) return;

            var slots = research.Slots(Player);
            if (shownCountry != Player || entries.Count != slots.Count) Rebuild(slots.Count);
            // HOI4 blends the two glow frames (buttonstate_blendframes, 1 fps): fade frame 1 in and out over frame 0
            // (real time, presentation only)
            float blend = 0.5f - 0.5f * Mathf.Cos(Time.unscaledTime * Mathf.PI);
            for (int i = 0; i < entries.Count; i++) entries[i].Q("rs-glow-b").style.opacity = blend;
            if (Time.unscaledTime < nextRefresh) return;
            nextRefresh = Time.unscaledTime + RefreshSeconds;
            Refresh(research, slots);
        }

        /// <summary>What the country calls a technology: an equipment tech by the country's own name for its equipment, as
        /// in HOI4 (Germany's antitank2 is "7,5 cm PaK 40"), else the tech's name.</summary>
        internal static string TechName(string tag, TechDef tech)
        {
            foreach (string eq in tech.Equipment)
                if (Hoi4.Production.Hoi4EquipmentCatalog.OwnName(tag, eq) is string own) return own;
            return tech.Name;
        }

        /// <summary>The slot's tech picture (the tree's: the country's own where it has one), centred on (252, 49).</summary>
        void SetIcon(VisualElement icon, TechDef tech)
        {
            string id = tech?.Id;
            if (Equals(icon.userData, id)) return;
            icon.userData = id;
            Texture2D tex = null;
            if (tech != null)
            {
                string tag = Engine.ArchonEngine.Instance.GameState.Countries.GetCountryTag(shownCountry);
                tex = Hoi4UiAssets.Texture($"gfx/interface/techtree/icons/{tag}_{id}.png", optional: true)
                      ?? Hoi4UiAssets.Texture($"gfx/interface/techtree/icons/{id}.png");
            }
            icon.style.display = tex != null ? DisplayStyle.Flex : DisplayStyle.None;
            if (tex == null) return;
            icon.style.backgroundImage = new StyleBackground(tex);
            icon.style.width = tex.width;
            icon.style.height = tex.height;
            icon.style.translate = new Translate(-tex.width / 2f, -tex.height / 2f);
        }

        void Rebuild(int count)
        {
            shownCountry = Player;
            while (entries.Count < count)
            {
                var e = slotTree.Instantiate().Q(className: "rs-entry");
                Hoi4Sprites.Bind(e);
                int slot = entries.Count;
                e.RegisterCallback<ClickEvent>(_ => Hoi4TechTreePanel.Instance?.Open(slot)); // pick its tech in the tree
                entries.Add(e);
            }
            while (entries.Count > count) entries.RemoveAt(entries.Count - 1);
            slotList.Clear();
            foreach (var e in entries) slotList.Add(e);
            nextRefresh = 0f;
        }

        void Refresh(Hoi4Research research, IReadOnlyList<ResearchSlot> slots)
        {
            FP s = research.Speed(shownCountry);
            int pct = Mathf.RoundToInt(s.ToFloat() * 100f);
            speed.text = pct >= 0 ? $"+{pct}%" : $"{pct}%";
            speed.EnableInClassList("negative", pct < 0);

            for (int i = 0; i < entries.Count && i < slots.Count; i++)
            {
                var e = entries[i];
                var slot = slots[i];
                bool empty = slot.Empty;
                e.Q("rs-glow").style.display = empty ? DisplayStyle.Flex : DisplayStyle.None;
                e.Q("rs-glow-b").style.display = empty ? DisplayStyle.Flex : DisplayStyle.None;
                var tech = empty ? null : research.Tech(slot.Technology);
                e.Q<Label>("rs-entry-title").text = empty ? EmptyText
                    : TechName(Engine.ArchonEngine.Instance.GameState.Countries.GetCountryTag(shownCountry), tech);
                e.Q<Label>("rs-year").text = tech != null && tech.Year > 0 ? tech.Year.ToString() : "";
                int days = empty ? 0 : research.DaysLeft(shownCountry, slot.Technology);
                e.Q<Label>("rs-eta").text = empty ? "" : $"<color=#FFC83C>{days}</color> day(s)";
                SetIcon(e.Q("rs-tech-icon"), tech);
                // empty: the research saved so far, out of the 30 days a slot can save; else the tech's progress
                FP cost = empty ? FP.Zero : research.Cost(shownCountry, slot.Technology);
                float fill = empty ? Mathf.Clamp01((research.Saved(shownCountry, i) / Hoi4Research.SavedMaxDays).ToFloat())
                    : cost > FP.Zero ? Mathf.Clamp01((research.Progress(shownCountry, slot.Technology) / cost).ToFloat()) : 0f;
                e.Q("rs-bar").style.width = Mathf.Round(BarWidth * fill);
            }
        }
    }
}
