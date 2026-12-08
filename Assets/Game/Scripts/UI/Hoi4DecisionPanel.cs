using System.Collections;
using System.Collections.Generic;
using System.Text;
using Core;
using Hoi4.Decisions;
using Hoi4.Events;
using Hoi4.Modifiers;
using Hoi4.Scripts;
using UnityEngine;
using UnityEngine.UIElements;

namespace Hoi4.UI
{
    /// <summary>
    /// GAME: HOI4's events and decisions panel (countrydecisionview in interface/countrydecisionview.gui; prototype
    /// Tools/prototypes/decisions/render_decisions.py), on the left under the top bar, opened by the top bar's
    /// decisions button.
    /// - Events: the player's waiting events (Hoi4Events.Open; news with the paper icon) with the days until they
    ///   time out; clicking one brings its window back (Hoi4EventWindow.ShowEvent). The popup checkboxes say
    ///   whether new events and news open their window (minor popups: nothing is minor yet).
    /// - Categories the country has (Hoi4Decisions), highest priority first, when visible and with something to
    ///   show (or visible_when_empty): the header with icon, name, notification toggle (all off, all on, mixed) and
    ///   collapse button, the description box with the category's picture, then its decisions: those shown (for
    ///   each target), running ones and active missions.
    /// - A decision's row: green when it can be taken, grey when not, the running one stamped with its days left
    ///   and progress; a mission with its days left and timer (red under 30 days). The cost in political power,
    ///   gold when affordable and red when not; the take button (TakeDecisionCommand).
    /// - Hovering a decision lists its description, cost, what blocks it, and its effects (Hoi4Script.Describe).
    /// - The list and the counters are worked out again only when something they show may have changed (a new
    ///   day, the political power, a decision or event, a click), at most once a second.
    /// - Notifications are the player's choice, remembered per machine; the top bar's counters (TimedOut: waiting
    ///   events and missions under 30 days; ToTake: decisions that can be taken with notifications on) read Counts.
    /// </summary>
    public sealed class Hoi4DecisionPanel : MonoBehaviour
    {
        const string Dir = "gfx/interface/decisions/";
        const string MutedKey = "Hoi4.MutedDecisions";
        const float RefreshSeconds = 1f;
        const int WarnDays = 30;

        public static Hoi4DecisionPanel Instance { get; private set; }
        public static bool IsOpen => Instance != null && Instance.open;

        /// <summary>The top bar's counters: waiting events and missions running out; decisions that can be taken.</summary>
        public static int TimedOut { get; private set; }
        public static int ToTake { get; private set; }

        UIDocument document;
        VisualElement panel, list;
        ScrollView scroll;
        GameState gameState;
        bool open, dirty = true;
        ulong shownDay = ulong.MaxValue;
        int shownPower = int.MinValue;
        float nextRefresh;
        readonly HashSet<string> muted = new HashSet<string>();
        readonly HashSet<int> collapsed = new HashSet<int>();

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Spawn()
        {
            if (!Hoi4.Hoi4Scenes.Active) return; // not in other scenes (the engine's StarterKit scene)
            var go = new GameObject("Hoi4DecisionPanel");
            DontDestroyOnLoad(go);
            go.AddComponent<Hoi4DecisionPanel>();
        }

        void Awake() => Instance = this;

        void OnDestroy()
        {
            if (Instance == this) Instance = null;
            Hoi4ScrollCapture.Remove(this);
        }

        IEnumerator Start()
        {
            while (Engine.ArchonEngine.Instance == null || Engine.ArchonEngine.Instance.GameState == null
                   || Hoi4Decisions.Instance == null || Hoi4Events.Instance == null)
                yield return null;
            gameState = Engine.ArchonEngine.Instance.GameState;
            var tree = Resources.Load<VisualTreeAsset>("Hoi4UI/DecisionPanel");
            var theme = Resources.Load<StyleSheet>("Hoi4UI/Hoi4Theme");
            var style = Resources.Load<StyleSheet>("Hoi4UI/DecisionPanelStyle");
            if (tree == null || theme == null || style == null)
            {
                ArchonLogger.LogWarning("Hoi4DecisionPanel: DecisionPanel.uxml or its stylesheets are missing, panel disabled", "game_ui");
                yield break;
            }
            PanelSettings settings = null;
            foreach (var doc in FindObjectsByType<UIDocument>())
                if (doc.panelSettings != null) { settings = doc.panelSettings; break; }
            if (settings == null)
            {
                ArchonLogger.LogWarning("Hoi4DecisionPanel: no UIDocument panel settings in the scene, panel disabled", "game_ui");
                yield break;
            }
            foreach (string id in PlayerPrefs.GetString(MutedKey, "").Split(',')) if (id.Length > 0) muted.Add(id);
            document = gameObject.AddComponent<UIDocument>();
            document.panelSettings = settings;
            document.sortingOrder = 45; // with the other left-side screens, under the top bar
            yield return null;

            var root = document.rootVisualElement;
            root.pickingMode = PickingMode.Ignore;
            root.styleSheets.Add(theme);
            root.styleSheets.Add(style);
            Hoi4Sprites.ApplyFont(root);
            panel = tree.Instantiate().Q("decision-panel");
            Hoi4Sprites.Bind(panel);
            root.Add(panel);
            list = panel.Q("dc-list");
            scroll = panel.Q<ScrollView>("dc-scroll");
            panel.Q<Label>("dc-title").text = Spaced(Hoi4Text.Get("DECISIONVIEW_TITLE"));
            panel.Q("dc-close").RegisterCallback<ClickEvent>(_ => Close());
            Hoi4Scrollbar.ApplyAll(panel);

            Hoi4Decisions.Instance.Changed += c => { if (c == Player) dirty = true; };
            Hoi4Events.Instance.OpenChanged += () => dirty = true;
            while (Hoi4.Units.Hoi4UnitSelection.Instance == null) yield return null;

        }

        static string Spaced(string s) => s == null ? "" : s.ToUpperInvariant();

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
            if (panel == null || Player == 0 || !Hoi4Decisions.Instance.IsReady) return;
            Engine.ArchonEngine.Instance?.ProvinceSelector?.ClearSelection();
            if (Hoi4.Units.Hoi4UnitSelection.Instance != null) Hoi4.Units.Hoi4UnitSelection.Instance.Clear();
            if (Hoi4DiplomacyPanel.IsOpen) Hoi4DiplomacyPanel.Instance.Close();
            Hoi4LeftPanels.CloseAll(); // they share the left side
            open = true;
            panel.style.display = DisplayStyle.Flex;
            // built now, in the frame it opens (the throttled refresh in Update could leave it empty or stale for
            // up to a second)
            shownDay = gameState.Time.CurrentTick / 24;
            shownPower = Hoi4PoliticalPower.Of(Player).ToInt();
            dirty = false;
            nextRefresh = Time.unscaledTime + RefreshSeconds;
            Refresh();
        }

        public void Close()
        {
            open = false;
            if (panel != null) panel.style.display = DisplayStyle.None;
        }

        void Update()
        {
            if (panel == null) return;
            if (!Core.Systems.SimulationThread.IsStateAvailable) return; // the hours are still running: this frame reads no game state
            if (Player == 0) { if (open) Close(); return; }
            if (open && global::Utils.KeyboardFocus.KeyDown(KeyCode.Escape)) { Hoi4Escape.Handled(); Close(); }
            Hoi4ScrollCapture.Report(this, open ? panel : null);
            if (!Hoi4Decisions.Instance.IsReady) return;
            // checking every decision costs milliseconds: only when something it shows may have changed (a new day,
            // the political power, a decision or event, a click), and at most once a second
            ulong day = gameState.Time.CurrentTick / 24;
            int power = Hoi4PoliticalPower.Of(Player).ToInt();
            if (day != shownDay || power != shownPower) dirty = true;
            if (!dirty || Time.unscaledTime < nextRefresh) return;
            nextRefresh = Time.unscaledTime + RefreshSeconds;
            shownDay = day;
            shownPower = power;
            dirty = false;
            Refresh();
        }

        // ---- building the list ------------------------------------------------------------------------

        struct Entry { public DecisionDef D; public ushort Target; public RunningDecision Running; public bool CanTake; }

        /// <summary>The counters, and the list when the panel is open.</summary>
        void Refresh()
        {
            ushort country = Player;
            var decisions = Hoi4Decisions.Instance;
            var events = Hoi4Events.Instance;
            ulong now = gameState.Time.CurrentTick;
            int timedOut = 0, toTake = 0;
            foreach (var o in events.Open) if (o.Country == country) timedOut++;
            var shown = new List<(int category, List<Entry> entries)>();
            foreach (int c in decisions.Categories(country))
            {
                if (!decisions.CategoryVisible(country, c)) continue;
                var entries = new List<Entry>();
                foreach (int i in decisions.Category(c).Decisions)
                {
                    var d = decisions.Decision(i);
                    if (d.IsMission)
                    {
                        foreach (var r in decisions.Running(country))
                            if (r.Decision == i)
                            {
                                entries.Add(new Entry { D = d, Target = r.Target, Running = r, CanTake = decisions.CanTake(country, i, r.Target) });
                                if (r.End - now <= (ulong)WarnDays * 24) timedOut++;
                            }
                        continue;
                    }
                    if (!decisions.IsAllowed(country, i)) continue;
                    foreach (ushort target in decisions.Targets(country, d))
                    {
                        if (!decisions.Shown(country, d, target)) continue;
                        var e = new Entry { D = d, Target = target, Running = decisions.RunningOf(country, i, target) };
                        e.CanTake = e.Running == null && decisions.CanTake(country, i, target);
                        if (e.CanTake && !muted.Contains(d.Id)) toTake++;
                        entries.Add(e);
                    }
                }
                // HOI4 lists a category's running missions under its decisions (MEFO Bills: Cancel, then Due)
                var ordered = entries.FindAll(x => !x.D.IsMission);
                ordered.AddRange(entries.FindAll(x => x.D.IsMission));
                entries = ordered;
                if (entries.Count > 0 || decisions.Category(c).VisibleWhenEmpty) shown.Add((c, entries));
            }
            TimedOut = timedOut;
            ToTake = toTake;
            if (!open) return;

            float keep = scroll.scrollOffset.y;
            list.Clear();
            AddEvents(country, now);
            foreach (var (c, entries) in shown) AddCategory(country, decisions.Category(c), entries, now);
            scroll.schedule.Execute(() => scroll.scrollOffset = new Vector2(0, keep));
        }

        VisualElement Row(string cls)
        {
            var row = new VisualElement();
            row.AddToClassList("dc-row");
            row.AddToClassList(cls);
            list.Add(row);
            return row;
        }

        static VisualElement Part(VisualElement row, string cls, string sprite = null, bool pick = false)
        {
            var e = new VisualElement { pickingMode = pick ? PickingMode.Position : PickingMode.Ignore };
            e.AddToClassList("dc-part");
            e.AddToClassList(cls);
            if (sprite != null) Hoi4Sprites.Apply(e, sprite);
            else Hoi4Sprites.Hook(e);          // a --sprite from the stylesheet (the event header, the bar's background)
            row.Add(e);
            return e;
        }

        /// <summary>A button acts on the press, and the list follows at once: a click must not wait for the next
        /// refresh, nor be lost when the list is rebuilt between press and release (a new day at high speed).</summary>
        void OnPress(VisualElement e, System.Action action)
        {
            e.RegisterCallback<PointerDownEvent>(evt =>
            {
                if (evt.button != 0) return;
                evt.StopPropagation();
                action();
                dirty = true;
                nextRefresh = 0f;
            });
        }

        static Label Text(VisualElement row, string cls, string text, string colour = null)
        {
            var l = new Label { text = text, enableRichText = true, pickingMode = PickingMode.Ignore };
            l.AddToClassList("dc-text");
            l.AddToClassList(cls);
            if (colour != null) l.AddToClassList(colour);
            row.Add(l);
            return l;
        }

        static string Days(ulong hours) => $"{(hours + 23) / 24} days";

        void AddEvents(ushort country, ulong now)
        {
            var header = Row("dc-events");
            Part(header, "dc-event-header");
            Text(header, "dc-events-title", Hoi4Text.Get("DECISIONSVIEW_EVENT_HEADER"), "dc-ink");
            Popup(header, 190, 35, "POPUP_MINOR_EVENTS", () => false, null);
            Popup(header, 190, 58, "POPUP_EVENTS", () => Hoi4EventWindow.EventPopups, v => Hoi4EventWindow.EventPopups = v);
            Popup(header, 340, 58, "POPUP_NEWS", () => Hoi4EventWindow.NewsPopups, v => Hoi4EventWindow.NewsPopups = v);
            var events = Hoi4Events.Instance;
            foreach (var o in events.Open)
            {
                if (o.Country != country) continue;
                var e = events.Event(o.Event);
                var row = Row("dc-event");
                var bg = Part(row, "dc-event-bg", Dir + "event_item.png", pick: true);
                long id = o.Id;
                OnPress(bg, () => Hoi4EventWindow.Instance?.ShowEvent(id));
                Part(row, "dc-event-type", Dir + (e.Kind == "news" ? "event_type_0.png" : "event_type_1.png"));
                Text(row, "dc-event-name", Hoi4Text.Rich(Hoi4EventText.Get(Hoi4Events.Choose(e.Titles, o.Country, o.From), o.Country, o.From)), "dc-ink");
                Text(row, "dc-event-days", Days(o.Expires > now ? o.Expires - now : 0), "dc-ink");
            }
        }

        void Popup(VisualElement row, float x, float y, string key, System.Func<bool> get, System.Action<bool> set)
        {
            var box = Part(row, "dc-popup", Dir + (get() ? "popup_check_1.png" : "popup_check_0.png"), pick: set != null);
            box.style.left = x - 11; box.style.top = y - 7;
            if (set != null) OnPress(box, () => set(!get()));
            var label = Text(row, "dc-popup-label", Hoi4Text.Get(key));
            label.style.left = x + 23; label.style.top = y - 7;
        }

        void AddCategory(ushort country, CategoryDef c, List<Entry> entries, ulong now)
        {
            var header = Row("dc-category");
            var bg = Part(header, "dc-category-bg", Dir + "category_header.png", pick: true);
            int index = c.Index;
            OnPress(bg, () => { if (!collapsed.Add(index)) collapsed.Remove(index); });
            var icon = c.Icon != null ? Hoi4UiAssets.Texture($"{Dir}icons/{c.Icon}.png", optional: true) : null;
            var iconPart = Part(header, "dc-category-icon", icon == null ? Dir + "category_generic.png" : null);
            if (icon != null) iconPart.style.backgroundImage = new StyleBackground(icon);
            Text(header, "dc-category-name", Hoi4Text.Rich(Hoi4EventText.Decision(c.Id, country, 0) ?? c.Id));
            // the toggle covers the category's decisions (missions have none of their own); a category with nothing
            // to toggle (only missions) is muted itself
            int on = 0, off = 0;
            foreach (var e in entries) if (!e.D.IsMission) { if (muted.Contains(e.D.Id)) off++; else on++; }
            string own = "#" + c.Id;
            if (on + off == 0) { if (muted.Contains(own)) off++; else on++; }
            var notify = Part(header, "dc-category-notify", Dir + $"category_notify_{(off == 0 ? 1 : on == 0 ? 0 : 2)}.png", pick: true);
            OnPress(notify, () =>
            {
                bool mute = off == 0;      // all on: mute them all; otherwise turn them all on
                bool any = false;
                foreach (var e in entries) if (!e.D.IsMission) { any = true; if (mute) muted.Add(e.D.Id); else muted.Remove(e.D.Id); }
                if (!any) { if (mute) muted.Add(own); else muted.Remove(own); }
                SaveMuted();
            });
            bool isCollapsed = collapsed.Contains(index);
            var collapse = Part(header, "dc-collapse", Dir + (isCollapsed ? "collapse_1.png" : "collapse_0.png"), pick: true);
            OnPress(collapse, () => { if (!collapsed.Add(index)) collapsed.Remove(index); });
            if (isCollapsed) return;

            string desc = Hoi4EventText.Decision(c.Id + "_desc", country, 0);
            var picture = c.Picture != null ? Hoi4UiAssets.Texture($"{Dir}icons/{c.Picture}.png", optional: true) : null;
            var icons = new List<CustomIcon>();
            foreach (var ic in c.CustomIcons)
                if (!ic.Visible.IsValid || Hoi4Script.Test(ic.Visible, country)) icons.Add(ic);
            if (!string.IsNullOrEmpty(desc) || picture != null || icons.Count > 0)
            {
                var box = Row("dc-desc");
                Part(box, "dc-desc-bg");
                if (picture != null)
                {
                    var pic = Part(box, "dc-desc-picture");
                    pic.style.backgroundImage = new StyleBackground(picture);
                    pic.style.width = picture.width;
                    pic.style.height = picture.height;
                    box.style.minHeight = picture.height + 6;
                }
                var text = new Label { text = Hoi4Text.Rich(desc ?? ""), enableRichText = true, pickingMode = PickingMode.Ignore };
                text.AddToClassList("dc-desc-text");
                if (picture != null) text.AddToClassList("beside");
                box.Add(text);
                AddCustomIcons(box, country, icons);
            }
            foreach (var e in entries) AddDecision(country, e, now);
        }

        /// <summary>custom_icons: a box at y 75 of the description, 500 wide, its items (64 wide) centred; each a
        /// GFX_flag_small at x 155 and its value at x 180 (the variable: 0 until variables exist).</summary>
        void AddCustomIcons(VisualElement box, ushort country, List<CustomIcon> icons)
        {
            if (icons.Count == 0) return;
            box.style.minHeight = Mathf.Max(box.style.minHeight.value.value, 75 + 32);
            float start = (500 - icons.Count * 64) * 0.5f;
            for (int i = 0; i < icons.Count; i++)
            {
                var ic = icons[i];
                float x = start + i * 64;
                var flag = Hoi4UiAssets.Texture(Hoi4Flags.Path(Dir + "flags/", ic.Tag), optional: true);
                if (flag != null)
                {
                    var f = Part(box, "dc-icon-flag", pick: ic.Desc != null);
                    f.style.backgroundImage = new StyleBackground(flag);
                    f.style.left = x + 155; f.style.top = 75;
                    f.style.width = flag.width; f.style.height = flag.height;
                    if (ic.Desc != null)
                    {
                        string key = ic.Desc;
                        global::Utils.Tooltips.Set(f, () => Hoi4Text.Rich(Hoi4EventText.Decision(key, country, 0) ?? key));
                    }
                }
                var value = Text(box, "dc-icon-value", "0");
                value.style.left = x + 180; value.style.top = 78;
            }
        }

        void AddDecision(ushort country, Entry e, ulong now)
        {
            var d = e.D;
            var row = Row("dc-item");
            bool running = e.Running != null;
            int frame = running && !d.IsMission ? 2 : e.CanTake ? 1 : 0;
            Part(row, "dc-item-bg", Dir + $"item_{frame}.png");
            if (running)
            {
                Part(row, "dc-progress-bg");
                double span = System.Math.Max(1, e.Running.End - e.Running.Start);
                double share = System.Math.Min(1, System.Math.Max(0, (now - e.Running.Start) / span));
                var bar = Part(row, "dc-progress", Dir + (d.IsMission && !d.IsGood ? "progress_bad.png" : "progress_good.png"));
                bar.style.width = Mathf.Max(1f, (float)(502 * share));
            }
            var tex = d.Icon != null ? Hoi4UiAssets.Texture($"{Dir}icons/{d.Icon}.png", optional: true) : null;
            tex ??= Hoi4UiAssets.Texture(Dir + "unknown.png", optional: true);
            if (tex != null)
            {
                var icon = Part(row, "dc-item-icon");
                icon.style.backgroundImage = new StyleBackground(tex);
                icon.style.width = tex.width; icon.style.height = tex.height;
                icon.style.left = 30 - tex.width / 2; icon.style.top = 19 - tex.height / 2;
            }
            if (e.Target != 0)
            {
                string tag = Hoi4Script.Country(e.Target).Tag;
                var flag = Hoi4UiAssets.Texture(Hoi4Flags.Path("gfx/interface/stateview/flags/", tag), optional: true);
                if (flag != null) Part(row, "dc-flag").style.backgroundImage = new StyleBackground(flag);
                Part(row, "dc-flag-frame", Dir + "flag_frame.png");
            }
            Text(row, "dc-item-name", Hoi4Text.Rich(Hoi4EventText.Decision(d.Name, country, e.Target) ?? d.Name));

            if (d.IsMission)
            {
                ulong left = e.Running.End > now ? e.Running.End - now : 0;
                Text(row, "dc-timer-text", Days(left), "dc-gold");
                Part(row, "dc-timer", Dir + (left <= (ulong)WarnDays * 24 ? "timer_1.png" : "timer_0.png"));
                if (d.SelectableMission) Select(row, country, e, e.CanTake ? 1 : 0);
            }
            else
            {
                if (running)
                    Text(row, "dc-cost", Days(e.Running.End > now ? e.Running.End - now : 0), "dc-gold");
                else if (d.CustomCostText != null)
                    Text(row, "dc-cost", Hoi4Text.Rich(Hoi4EventText.Decision(d.CustomCostText, country, e.Target) ?? ""));
                else if (d.CostOf(country) != 0)
                {
                    bool afford = Hoi4Decisions.Instance.Affordable(country, d, e.Target);
                    string cost = d.CostOf(country).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
                    Text(row, "dc-cost", cost, afford ? "dc-gold" : "dc-red");
                    var pp = Part(row, "dc-cost-icon");
                    pp.style.left = 432 - 8 * cost.Length - 26;
                }
                bool isMuted = muted.Contains(d.Id);
                var notify = Part(row, "dc-notify", Dir + (isMuted ? "notify_0.png" : "notify_1.png"), pick: true);
                OnPress(notify, () => { if (!muted.Add(d.Id)) muted.Remove(d.Id); SaveMuted(); });
                Select(row, country, e, running ? 3 : e.CanTake ? 1 : 0);
            }
            row.pickingMode = PickingMode.Position;
            global::Utils.Tooltips.Set(row, () => DecisionTooltip(country, e));
        }

        void Select(VisualElement row, ushort country, Entry e, int frame)
        {
            var button = Part(row, "dc-select", Dir + $"select_{frame}.png", pick: true);
            if (frame != 1) return;
            button.AddToClassList("can");
            int decision = e.D.Index;
            ushort target = e.Target;
            OnPress(button, () => gameState.TryExecuteCommand(new TakeDecisionCommand { CountryId = country, Decision = decision, Target = target }, out _));
        }

        void SaveMuted() => PlayerPrefs.SetString(MutedKey, string.Join(",", muted));

        // ---- tooltip ----------------------------------------------------------------------------------

        /// <summary>A decision's tooltip for a country and target, as the panel shows it (rich text), for the debug
        /// bridge. Null for an unknown id.</summary>
        public string TooltipText(ushort country, string id, ushort target)
        {
            var decisions = Hoi4Decisions.Instance;
            var d = decisions?.Decision(decisions.Find(id));
            if (d == null) return null;
            var e = new Entry { D = d, Target = target, Running = decisions.RunningOf(country, d.Index, target) };
            e.CanTake = e.Running == null && decisions.CanTake(country, d.Index, target);
            return DecisionTooltip(country, e);
        }

        string DecisionTooltip(ushort country, Entry e)
        {
            var d = e.D;
            var decisions = Hoi4Decisions.Instance;
            var sb = new StringBuilder();
            // HOI4's layout: name, description, then each part under its own heading (DECISION_*, and a mission's
            // TIMED_DECISION_* by kind: is_good "Will fail if / Effects in N days", selectable, or a bad one)
            sb.Append(Hoi4Text.Rich(Hoi4Text.Yellow(Hoi4EventText.Decision(d.Name, country, e.Target) ?? d.Name)));
            string desc = Hoi4EventText.Decision(d.Id + "_desc", country, e.Target);
            if (!string.IsNullOrEmpty(desc)) sb.Append('\n').Append(Hoi4Text.Rich(desc));
            var running = decisions.RunningOf(country, d.Index, e.Target);
            ulong now = gameState.Time.CurrentTick;
            int daysLeft = running != null ? (int)((running.End > now ? running.End - now : 0) / 24) : d.MissionDays;
            if (d.IsMission)
            {
                string kind = d.IsGood ? "GOOD" : d.SelectableMission ? "SELECTABLE" : "BAD";
                AppendTrigger(sb, "TIMED_DECISION_PREREQUISITES_HEADER_" + kind, d.AvailableTree, country, e.Target);
                AppendEffects(sb, Hoi4Text.Format(Hoi4Text.Get("TIMED_DECISION_TIMEOUT_EFFECT_HEADER_" + kind), ("TIMEOUT", daysLeft)),
                    d.Timeout, country, e.Target, d.Index);
                AppendEffects(sb, Hoi4Text.Get("TIMED_DECISION_COMPLETE_EFFECT_HEADER_" + kind), d.Complete, country, e.Target, d.Index);
                AppendTrigger(sb, "TIMED_DECISION_ABORT_HEADER", d.CancelTree, country, e.Target);
                return sb.ToString();
            }
            if (running != null)
                sb.Append("\n\n").Append(Hoi4Text.Rich(Hoi4Text.Format(Hoi4Text.Get("DECISION_ACTIVE_FOR_AMOUNT_DAYS"), ("AMOUNT", daysLeft))));
            else
            {
                if (d.CostOf(country) != 0 && !d.CustomCostTrigger.IsValid)
                    sb.Append("\n\n").Append(Hoi4Text.Rich(Hoi4Text.Format(Hoi4Text.Get(
                        decisions.Affordable(country, d, e.Target) ? "DECISION_COST_DESC" : "DECISION_COST_NOT_ENOUGH"), ("VAL", d.CostOf(country)))));
                AppendTrigger(sb, "DECISION_PREREQUISITES_HEADER", d.AvailableTree, country, e.Target);
                if (d.DaysRemove > 0)
                    sb.Append("\n\n").Append(Hoi4Text.Rich(Hoi4Text.Format(Hoi4Text.Get("DECISION_ACTIVE_FOR_AMOUNT_DAYS"), ("AMOUNT", d.DaysRemove))));
                AppendEffects(sb, Hoi4Text.Get("DECISION_SELECT_HEADER"), d.Complete, country, e.Target, d.Index);
            }
            if (d.DaysRemove > 0) AppendEffects(sb, Hoi4Text.Get("DECISION_REMOVE_HEADER"), d.Remove, country, e.Target, d.Index);
            AppendTrigger(sb, "DECISION_WILL_BE_CANCELLED_IF", d.CancelTree, country, e.Target);
            if (running != null) AppendTrigger(sb, "DECISION_WILL_BE_REMOVED_IF", d.RemoveTree, country, e.Target);
            return sb.ToString();
        }

        // a shown trigger under its heading, a line per trigger ticked for the country (Hoi4TriggerText)
        static void AppendTrigger(StringBuilder sb, string headingKey, Scripting.ScriptTable tree, ushort country, ushort target)
        {
            if (!Hoi4TriggerText.Any(tree)) return;
            string text = Hoi4TriggerText.Render(tree, country, target);
            if (string.IsNullOrEmpty(text)) return;
            sb.Append("\n\n").Append(Hoi4Text.Rich(Hoi4Text.Get(headingKey))).Append('\n').Append(Hoi4Text.Rich(text));
        }

        static void AppendEffects(StringBuilder sb, string heading, Scripting.ScriptFunctionRef effect, ushort country, ushort target, int seed)
        {
            if (!effect.IsValid) return;
            string text = Hoi4EffectText.Render(Hoi4Script.Describe(effect, country, target, seed * 8 + 1));
            if (string.IsNullOrEmpty(text)) return;
            sb.Append("\n\n").Append(Hoi4Text.Rich(heading)).Append('\n').Append(text);
        }
    }
}
