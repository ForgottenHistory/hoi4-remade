using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using Core;
using Core.Loaders;
using Core.Modding;
using Core.Systems;
using Newtonsoft.Json.Linq;
using StarterKit;
using FP = Core.Data.FixedPoint64;
using UnityEngine;
using UnityEngine.UIElements;

namespace Hoi4.UI
{
    /// <summary>
    /// GAME: HOI4's top bar (interface/topbar.gui). View of the UI Presenter pattern: structure is
    /// Resources/Hoi4UI/TopBar.uxml, look and layout are TopBarStyle.uss + Hoi4Theme.uss, and the sprites are
    /// loaded at runtime from the data directory (Hoi4Sprites), never baked into the project.
    ///
    /// Left: the player's shield flag, political power, stability, war support, recruitable
    /// manpower (population x mobilisation law, common/hoi4_country_stats.json5).
    /// Right: the world tension globe (Hoi4WorldTension: ten stages, percent, a glow when it rises), the date pill (click or Space: pause), speed down/up (-/+) and five speed steps
    /// (click to pick; green = up to the current speed, red while paused).
    /// Replaces StarterKit TimeUI.
    /// </summary>
    public class Hoi4TopBar : MonoBehaviour
    {
        const string StatsFile = "common/hoi4_country_stats.json5";
        const string FlagDir = "gfx/interface/topbar/flags/";

        /// <summary>Game speed (TimeManager multiplier, in-game days per second) for HOI4 speeds 1-5.</summary>
        public int[] speeds = { 1, 2, 5, 15, 50 };
        [Tooltip("Game hours per real second at speed 1 (24 = a day per second)")]
        public float baseHoursPerSecond = 6f;
        static readonly string[] MonthNames =
            { "Jan", "Feb", "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sep", "Oct", "Nov", "Dec" };

        GameState gameState;
        /// <summary>The peace conference keeps the game paused until it ends.</summary>
        static bool InConference => Hoi4.War.Hoi4War.Instance?.Conference != null;

        TimeManager time;
        PlayerState player;
        UIDocument document;
        VisualElement bar, flag, pill, productionButton, constructionButton, deploymentButton, researchButton, officersButton;
        Label politicalPower, stability, warSupport, manpower, date;
        VisualElement decisionsButton, decisionsTimeoutBg, decisionsTakeBg;
        Label decisionsTimeout, decisionsTake;
        int shownTimeout = -1, shownTake = -1;
        int shownStability = -1, shownWarSupport = -1;
        // world tension: the globe's ten stages, its percent, and the glow played once when tension rises
        const string TensionDir = "gfx/interface/topbar/";
        const int GlobeStages = 10, GlowFrames = 33;
        const float GlowFps = 22f;
        VisualElement globe, glow;
        Label tension;
        int shownTension = -1, shownStage = -1, shownGlow = -1;
        int tensionVersion = -1;
        double lastTension;
        float glowStart = -1f;
        readonly VisualElement[] steps = new VisualElement[5];
        readonly Dictionary<string, JObject> stats = new Dictionary<string, JObject>();
        int shownPower = int.MinValue;
        ushort shownCountry;
        long shownManpower = -1;
        Label commandPower, armyXp, navyXp, airXp;
        int shownCommandPower = -1, shownArmyXp = -1, shownNavyXp = -1, shownAirXp = -1;
        int lastLevel = -1;
        bool lastPaused;
        string lastDate;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Spawn()
        {
            if (!Hoi4.Hoi4Scenes.Active) return; // not in other scenes (the engine's StarterKit scene)
            var go = new GameObject("Hoi4TopBar");
            DontDestroyOnLoad(go);
            go.AddComponent<Hoi4TopBar>();
        }

        IEnumerator Start()
        {
            while (Initializer.Instance == null || !Initializer.Instance.IsInitialized)
                yield return null;
            gameState = Engine.ArchonEngine.Instance != null ? Engine.ArchonEngine.Instance.GameState : null;
            time = gameState != null ? gameState.Time : null;
            time?.SetBaseHoursPerSecond(baseHoursPerSecond);
            player = Initializer.Instance.PlayerState;
            if (time == null || player == null || !DataFileResolver.IsInitialized)
            {
                ArchonLogger.LogWarning("Hoi4TopBar: engine time or player state missing, top bar disabled", "game_ui");
                yield break;
            }

            var tree = Resources.Load<VisualTreeAsset>("Hoi4UI/TopBar");
            var theme = Resources.Load<StyleSheet>("Hoi4UI/Hoi4Theme");
            var style = Resources.Load<StyleSheet>("Hoi4UI/TopBarStyle");
            if (tree == null || theme == null || style == null)
            {
                ArchonLogger.LogWarning("Hoi4TopBar: Resources/Hoi4UI/TopBar.uxml or its stylesheets are missing, top bar disabled", "game_ui");
                yield break;
            }

            // Borrow the panel settings (theme, scaling) of the scene's UI
            PanelSettings settings = null;
            foreach (var doc in FindObjectsByType<UIDocument>())
                if (doc.panelSettings != null) { settings = doc.panelSettings; break; }
            if (settings == null)
            {
                ArchonLogger.LogWarning("Hoi4TopBar: no UIDocument panel settings in the scene, top bar disabled", "game_ui");
                yield break;
            }
            document = gameObject.AddComponent<UIDocument>();
            document.panelSettings = settings;
            document.sortingOrder = 60;
            yield return null; // let the document create its root

            LoadStats();

            var root = document.rootVisualElement;
            root.pickingMode = PickingMode.Ignore;
            root.styleSheets.Add(theme);
            root.styleSheets.Add(style);
            Hoi4Sprites.ApplyFont(root);

            bar = tree.Instantiate().Q("topbar");
            Hoi4Sprites.Bind(bar);
            bar.style.display = DisplayStyle.None; // shown once a country is picked
            root.Add(bar);
            Wire();

            ArchonLogger.Log("Hoi4TopBar: ready", "game_ui");
        }

        void Wire()
        {
            flag = bar.Q("player-flag");
            flag.RegisterCallback<ClickEvent>(_ => Hoi4PoliticsPanel.Instance?.Toggle());   // the political screen
            politicalPower = bar.Q<Label>("political-power");
            stability = bar.Q<Label>("stability");
            warSupport = bar.Q<Label>("war-support");
            manpower = bar.Q<Label>("manpower");
            commandPower = bar.Q<Label>("command-power");
            armyXp = bar.Q<Label>("army-xp");
            navyXp = bar.Q<Label>("navy-xp");
            airXp = bar.Q<Label>("air-xp");
            global::Utils.Tooltips.Set(bar.Q("cp-box"), CommandPowerTooltip, live: true);
            global::Utils.Tooltips.Set(bar.Q("stab-box"), StabilityTooltip, live: true);
            global::Utils.Tooltips.Set(bar.Q("war-box"), WarSupportTooltip, live: true);
            global::Utils.Tooltips.Set(bar.Q("army-xp-box"), () => ExperienceTooltip(Hoi4.Units.Hoi4Experience.Kind.Army, "ARMY"), live: true);
            global::Utils.Tooltips.Set(bar.Q("navy-xp-box"), () => ExperienceTooltip(Hoi4.Units.Hoi4Experience.Kind.Navy, "NAVY"), live: true);
            global::Utils.Tooltips.Set(bar.Q("air-xp-box"), () => ExperienceTooltip(Hoi4.Units.Hoi4Experience.Kind.Air, "AIR"), live: true);
            date = bar.Q<Label>("date");
            globe = bar.Q("threat-globe");
            glow = bar.Q("threat-glow");
            tension = bar.Q<Label>("threat");
            pill = bar.Q("pill");

            pill.RegisterCallback<ClickEvent>(_ => { if (!InConference) time.TogglePause(); });
            productionButton = bar.Q("production-button");
            productionButton.RegisterCallback<ClickEvent>(_ => Hoi4ProductionPanel.Instance?.Toggle());
            constructionButton = bar.Q("construction-button");
            constructionButton.RegisterCallback<ClickEvent>(_ => Hoi4ConstructionPanel.Instance?.Toggle());
            deploymentButton = bar.Q("deployment-button");
            deploymentButton.RegisterCallback<ClickEvent>(_ => Hoi4DeploymentPanel.Instance?.Toggle());
            decisionsButton = bar.Q("decisions-button");
            decisionsButton.RegisterCallback<ClickEvent>(_ => Hoi4DecisionPanel.Instance?.Toggle());
            decisionsTimeout = bar.Q<Label>("decisions-timeout");
            decisionsTake = bar.Q<Label>("decisions-take");
            decisionsTimeoutBg = bar.Q("decisions-timeout-bg");
            decisionsTakeBg = bar.Q("decisions-take-bg");
            researchButton = bar.Q("research-button");
            researchButton.RegisterCallback<ClickEvent>(_ => Hoi4ResearchPanel.Instance?.Toggle());
            officersButton = bar.Q("officers-button");
            officersButton.RegisterCallback<ClickEvent>(_ => Hoi4OfficerCorpsPanel.Instance?.Toggle());
            bar.Q("speed-down").RegisterCallback<ClickEvent>(_ => StepSpeed(-1));
            bar.Q("speed-up").RegisterCallback<ClickEvent>(_ => StepSpeed(+1));
            for (int i = 0; i < steps.Length; i++)
            {
                steps[i] = bar.Q($"step-{i + 1}");
                int level = i;
                steps[i].RegisterCallback<ClickEvent>(_ => SetLevel(level));
            }
        }

        /// <summary>Decisions button: pressed while the panel is open; its counters (Hoi4DecisionPanel), each shown
        /// only when above 0.</summary>
        void UpdateDecisionsButton()
        {
            decisionsButton.EnableInClassList("open", Hoi4DecisionPanel.IsOpen);
            int timeout = Hoi4DecisionPanel.TimedOut, take = Hoi4DecisionPanel.ToTake;
            if (timeout != shownTimeout)
            {
                shownTimeout = timeout;
                decisionsTimeout.text = timeout.ToString();
                var d = timeout > 0 ? DisplayStyle.Flex : DisplayStyle.None;
                decisionsTimeout.style.display = d; decisionsTimeoutBg.style.display = d;
            }
            if (take != shownTake)
            {
                shownTake = take;
                decisionsTake.text = take.ToString();
                var d = take > 0 ? DisplayStyle.Flex : DisplayStyle.None;
                decisionsTake.style.display = d; decisionsTakeBg.style.display = d;
            }
        }

        /// <summary>Production button: pressed look while the screen is open.</summary>
        void UpdateProductionButton()
        {
            if (productionButton != null) productionButton.EnableInClassList("open", Hoi4ProductionPanel.IsOpen);
            if (constructionButton != null) constructionButton.EnableInClassList("open", Hoi4ConstructionPanel.IsOpen);
            if (deploymentButton != null) deploymentButton.EnableInClassList("open", Hoi4DeploymentPanel.IsOpen);
            if (researchButton != null) researchButton.EnableInClassList("open", Hoi4ResearchPanel.IsOpen);
            if (officersButton != null) officersButton.EnableInClassList("open", Hoi4OfficerCorpsPanel.IsOpen || Hoi4DoctrinePanel.IsOpen);
        }

        void LoadStats()
        {
            string path = DataFileResolver.Resolve(StatsFile);
            if (!File.Exists(path)) return;
            foreach (var p in Json5Loader.LoadJson5File(path).Properties())
                if (p.Value is JObject o) stats[p.Name] = o;
        }

        // --- Update --------------------------------------------------------------------------

        void Update()
        {
            if (bar == null || time == null) return;
            if (!Core.Systems.SimulationThread.IsStateAvailable) return; // the hours are still running: this frame reads no game state

            bool visible = player.HasPlayerCountry;
            bar.style.display = visible ? DisplayStyle.Flex : DisplayStyle.None;
            if (!visible) return;

            if (global::Utils.KeyboardFocus.KeyDown(KeyCode.Space) && !InConference) time.TogglePause();
            if (global::Utils.KeyboardFocus.KeyDown(KeyCode.KeypadPlus) || global::Utils.KeyboardFocus.KeyDown(KeyCode.Equals)) StepSpeed(+1);
            if (global::Utils.KeyboardFocus.KeyDown(KeyCode.KeypadMinus) || global::Utils.KeyboardFocus.KeyDown(KeyCode.Minus)) StepSpeed(-1);

            if (shownCountry != player.PlayerCountryId) ShowCountry(player.PlayerCountryId);
            UpdateProductionButton();
            UpdateDecisionsButton();
            int power = Hoi4.Modifiers.Hoi4PoliticalPower.Of(shownCountry).ToInt(); // live (Hoi4PoliticalPower)
            if (power != shownPower) { shownPower = power; politicalPower.text = power.ToString(); }
            var pools = Hoi4.Units.Hoi4Manpower.Instance;
            if (pools != null && pools.IsReady)
            {
                long men = pools.Available(shownCountry).ToInt();
                if (men != shownManpower) { shownManpower = men; manpower.text = FormatManpower(men); }
            }
            if (Hoi4.Modifiers.Hoi4Stability.IsReady)
            {
                // live stability: history + ideas and landmarks (Hoi4Stability)
                int st = Mathf.RoundToInt(Hoi4.Modifiers.Hoi4Stability.Stability(shownCountry).ToFloat() * 100f);
                if (st != shownStability) { shownStability = st; stability.text = $"{st}%"; }
                int ws = Mathf.RoundToInt(Hoi4.Modifiers.Hoi4Stability.WarSupport(shownCountry).ToFloat() * 100f);
                if (ws != shownWarSupport) { shownWarSupport = ws; warSupport.text = $"{ws}%"; }
            }

            // command power and the three experiences, whole numbers as HOI4 shows them
            int cp = Hoi4.Modifiers.Hoi4CommandPower.Of(shownCountry).ToInt();
            if (cp != shownCommandPower) { shownCommandPower = cp; commandPower.text = cp.ToString(); }
            int ax = Hoi4.Units.Hoi4Experience.Of(shownCountry, Hoi4.Units.Hoi4Experience.Kind.Army).ToInt();
            if (ax != shownArmyXp) { shownArmyXp = ax; armyXp.text = ax.ToString(); }
            int nx = Hoi4.Units.Hoi4Experience.Of(shownCountry, Hoi4.Units.Hoi4Experience.Kind.Navy).ToInt();
            if (nx != shownNavyXp) { shownNavyXp = nx; navyXp.text = nx.ToString(); }
            int fx = Hoi4.Units.Hoi4Experience.Of(shownCountry, Hoi4.Units.Hoi4Experience.Kind.Air).ToInt();
            if (fx != shownAirXp) { shownAirXp = fx; airXp.text = fx.ToString(); }

            UpdateTension();

            var t = time.GetCurrentGameTime();
            string d = $"{t.Hour}:00, {t.Day} {MonthNames[Mathf.Clamp(t.Month - 1, 0, 11)]} {t.Year}";
            if (d != lastDate) { date.text = d; lastDate = d; }

            int level = CurrentLevel();
            bool paused = time.IsPaused;
            if (level != lastLevel || paused != lastPaused)
            {
                lastLevel = level; lastPaused = paused;
                pill.EnableInClassList("paused", paused);
                for (int i = 0; i < steps.Length; i++)
                {
                    steps[i].EnableInClassList("on", i <= level);
                    steps[i].EnableInClassList("paused", paused);
                }
            }
        }

        /// <summary>The globe burns more with tension (ten stages), the label shows the percent, and a rise plays
        /// the glow once (33 frames at 22 a second, real time: it is presentation).</summary>
        void UpdateTension()
        {
            if (globe == null || tension == null) return;
            if (tensionVersion != Hoi4.War.Hoi4WorldTension.Version)
            {
                tensionVersion = Hoi4.War.Hoi4WorldTension.Version;
                double now = Hoi4.War.Hoi4WorldTension.Percent.ToDouble();
                if (now > lastTension + 0.05 && glow != null) glowStart = Time.unscaledTime;    // a real rise, not decay
                lastTension = now;
                int percent = Mathf.FloorToInt((float)now);
                if (percent != shownTension) { shownTension = percent; tension.text = $"{percent}%"; }
                int stage = Mathf.Clamp(Mathf.FloorToInt((float)now / 100f * GlobeStages), 0, GlobeStages - 1);
                if (stage != shownStage) { shownStage = stage; Hoi4Sprites.Apply(globe, $"{TensionDir}threat_button_{stage}.png"); }
            }
            if (glow == null) return;
            int frame = glowStart < 0f ? -1 : Mathf.FloorToInt((Time.unscaledTime - glowStart) * GlowFps);
            if (frame >= GlowFrames) { frame = -1; glowStart = -1f; }
            if (frame == shownGlow) return;
            shownGlow = frame;
            Hoi4Sprites.Apply(glow, frame < 0 ? null : $"{TensionDir}threat_glow_{frame:00}.png");
        }

        void ShowCountry(ushort country)
        {
            shownCountry = country;
            shownManpower = -1;
            shownStability = -1;
            shownWarSupport = -1;
            shownPower = int.MinValue;
            string tag = gameState.Countries.GetCountryTag(country);
            Hoi4Sprites.Apply(flag, Hoi4Flags.Path(FlagDir, tag));
            if (stats.TryGetValue(tag ?? "", out var s))
            {
                stability.text = $"{Mathf.RoundToInt((float)s["stability"] * 100f)}%";
                warSupport.text = $"{Mathf.RoundToInt((float)s["war_support"] * 100f)}%";
                // Recruitable until the live pool (Hoi4Manpower) is up; non-core states count 2% (HOI4)
                double noncore = s["noncore_population"] != null ? (double)s["noncore_population"] : 0;
                manpower.text = FormatManpower(((double)s["population"] + 0.02 * noncore) * (double)s["conscription"]);
            }
            else
            {
                stability.text = "50%";
                warSupport.text = "50%";
                manpower.text = "-";
            }
        }

        static string FormatManpower(double m)
        {
            if (m >= 1e6) return $"{m / 1e6:0.00}M";
            if (m >= 1e3) return $"{m / 1e3:0}K";
            return $"{m:0}";
        }

        // --- Speed ---------------------------------------------------------------------------

        /// <summary>The command power box's tooltip, from HOI4's texts: the current amount, the cap, the day's gain
        /// and its base, then what command power is for.</summary>
        string CommandPowerTooltip()
        {
            ushort c = shownCountry;
            var cp = Hoi4.Modifiers.Hoi4CommandPower.Of(c).ToDouble();
            string text = "§H" + Hoi4Text.Get("COMMAND_POWER") + "§!\n"
                + Hoi4Text.Format(Hoi4Text.Get("CURRENT_COMMAND_POWER_TOPBAR"), ("VALUE", cp)) + "\n"
                + Hoi4Text.Format(Hoi4Text.Get("MAX_COMMAND_POWER_TEXT"), ("VALUE", Hoi4.Modifiers.Hoi4CommandPower.MaxOf(c).ToDouble())) + "\n"
                + Hoi4Text.Format(Hoi4Text.Get("COMMAND_POWER_GAIN"), ("VALUE", Hoi4.Modifiers.Hoi4CommandPower.DailyGain(c).ToDouble())) + "\n"
                + "    - " + Hoi4Text.Format(Hoi4Text.Get("COMMAND_POWER_BASE"), ("VALUE", Hoi4.Modifiers.Hoi4CommandPower.BaseGain.ToDouble())) + "\n\n"
                + Hoi4Text.Get("COMMAND_POWER_DESC");
            return text.Replace("\\n", "\n");
        }

        /// <summary>A fixed-point value to show: rounded to 4 decimals (fixed point keeps 0.05 as 0.0499...).</summary>
        static double R(FP v) => System.Math.Round(v.ToDouble(), 4);

        /// <summary>BASE_CONTRIBUTION's "Base Value: 70.00%" (HOI4 shows two decimals there), and a blank line.
        /// The resistance line's value is in percent ("$PENALTY|%%.0R$": 3 shows 3%).</summary>
        static string BaseValue(FP own) =>
            Hoi4Text.Format(Hoi4Text.Get("BASE_CONTRIBUTION").Replace("|H%$", "|H2%$"), ("VALUE", R(own))) + "\n";

        /// <summary>A breakdown line: "Name: +5.00%" (green up, red down).</summary>
        static string Part(string name, FP value) =>
            name + ": " + Hoi4Text.Format("$V|=+2%$", ("V", R(value))) + "\n";

        /// <summary>A key's sources as breakdown lines ("The Reichstag: +5.00%"), named by Hoi4Modifiers.SourceName.</summary>
        static string SourceLines(ushort c, string key)
        {
            var sb = new System.Text.StringBuilder();
            foreach (var (type, id, value) in Hoi4.Modifiers.Hoi4Modifiers.Sources(c, key))
            {
                string name = Hoi4.Modifiers.Hoi4Modifiers.SourceName(c, type, id);
                sb.Append(Part(string.IsNullOrEmpty(name) ? "Other" : Hoi4Loc.Fill(name, c), value));
            }
            return sb.ToString();
        }

        /// <summary>The stability box's tooltip, HOI4's: what makes it up (own value, ruling party popularity, each
        /// source of stability_factor, war), the weekly change, then the effects of today's stability and what it is.</summary>
        string StabilityTooltip()
        {
            ushort c = shownCountry;
            if (!Hoi4.Modifiers.Hoi4Stability.IsReady) return null;
            var p = Hoi4.Modifiers.Hoi4Stability.StabilityParts(c);
            var sb = new System.Text.StringBuilder();
            sb.Append("§H").Append(Hoi4Text.Get("STABILITY")).Append("§!\n").Append(Hoi4Text.Get("STABILITY_EFFECT_HEADER"));
            sb.Append(BaseValue(p.Own));
            if (p.Party != FP.Zero) sb.Append(Hoi4Text.Format(Hoi4Text.Get("STABILITY_POPULARITY_FACTOR"), ("VALUE", R(p.Party)))).Append("\n");
            sb.Append(SourceLines(c, Hoi4.Modifiers.Hoi4Modifiers.StabilityFactor));
            if (p.War != FP.Zero) sb.Append(Hoi4Text.Format(Hoi4Text.Get("STABILITY_WAR_FACTOR"), ("VALUE", R(p.War)))).Append("\n");
            if (p.WarSupportAtWar != FP.Zero) sb.Append(Part(Hoi4Text.Get("WAR_SUPPORT"), p.WarSupportAtWar));
            var weekly = Hoi4.Modifiers.Hoi4Stability.Weekly(c).stability;
            if (weekly != FP.Zero)
                sb.Append("\n").Append(Hoi4Text.Format(Hoi4Text.Get("STABILITY_WEEKLY_TOTAL_CHANGE"),
                    ("VAL", Hoi4Text.Format("$V|=+2%$", ("V", R(weekly)))))).Append("\n");
            sb.Append(Hoi4Text.Get("STABILITY_EFFECT_TITLE"));
            sb.Append(Hoi4ModifierText.Lines(Hoi4.Modifiers.Hoi4Stability.Effects(p.Total, false), "\n")).Append("\n");
            sb.Append(Hoi4Text.Format(Hoi4Text.Get("STABILITY_RESISTANCE_PENALTY"),
                ("PENALTY", R(Hoi4.Modifiers.Hoi4Stability.ResistanceTarget(p.Total)) * 100))).Append("\n");
            sb.Append(Hoi4Text.MoreLine).Append(Hoi4Text.Get("STABILITY_DESC"));
            return sb.ToString().Replace("\\n", "\n");
        }

        /// <summary>The war support box's tooltip, HOI4's: own value, each source of war_support_factor, world tension,
        /// offensive and defensive war, the weekly change, the effects of today's war support, and its stability
        /// penalty while at war (greyed in peace).</summary>
        string WarSupportTooltip()
        {
            ushort c = shownCountry;
            if (!Hoi4.Modifiers.Hoi4Stability.IsReady) return null;
            var p = Hoi4.Modifiers.Hoi4Stability.WarSupportParts(c);
            var sb = new System.Text.StringBuilder();
            sb.Append("§H").Append(Hoi4Text.Get("WAR_SUPPORT")).Append("§!\n").Append(Hoi4Text.Get("WAR_SUPPORT_EFFECT_HEADER"));
            sb.Append(BaseValue(p.Own));
            sb.Append(SourceLines(c, Hoi4.Modifiers.Hoi4Stability.WarSupportFactor));
            if (p.Tension != FP.Zero) sb.Append(Hoi4Text.Format(Hoi4Text.Get("WAR_SUPPORT_TENSION"), ("VALUE", R(p.Tension)))).Append("\n");
            if (p.OffensiveWar != FP.Zero) sb.Append(Hoi4Text.Format(Hoi4Text.Get("WAR_SUPPORT_AT_OFFENSIVE_WAR"), ("VALUE", R(p.OffensiveWar)))).Append("\n");
            if (p.DefensiveWar != FP.Zero) sb.Append(Hoi4Text.Format(Hoi4Text.Get("WAR_SUPPORT_AT_DEFENSIVE_WAR"), ("VALUE", R(p.DefensiveWar)))).Append("\n");
            var weekly = Hoi4.Modifiers.Hoi4Stability.Weekly(c).warSupport;
            if (weekly != FP.Zero)
                sb.Append("\n").Append(Hoi4Text.Format(Hoi4Text.Get("WAR_SUPPORT_WEEKLY_TOTAL_CHANGE"),
                    ("VAL", Hoi4Text.Format("$V|=+2%$", ("V", R(weekly)))))).Append("\n");
            sb.Append(Hoi4Text.Get("WAR_SUPPORT_EFFECT_TITLE"));
            sb.Append(Hoi4ModifierText.Lines(Hoi4.Modifiers.Hoi4Stability.Effects(p.Total, true), "\n"));
            // at war: the stability penalty; in peace the same, greyed, as HOI4 shows it
            double penalty = R(Hoi4.Modifiers.Hoi4Stability.WarSupportPenalty(p.Total));
            string line = Hoi4Text.Get("STABILITY") + ": " + Hoi4Text.Format("$V|=+2%$", ("V", penalty));
            string title = Hoi4Text.Get("WAR_SUPPORT_AT_WAR_CURRENTLY_TITLE");
            sb.Append(p.AtWar ? title + "\n" + line : "§g" + title + "\n" + Hoi4Text.Get("STABILITY") + ": §!" + Hoi4Text.Format("$V|=+2%$", ("V", penalty)));
            sb.Append('\n').Append(Hoi4Text.MoreLine).Append(Hoi4Text.Get("WAR_SUPPORT_DESC"));
            return sb.ToString().Replace("\\n", "\n");
        }

        /// <summary>An experience box's tooltip (KEY: ARMY, NAVY, AIR): the amount, the day's gain by source (the
        /// modifiers, and for the army yesterday's exercises and combat), its cap, what earns it.</summary>
        string ExperienceTooltip(Hoi4.Units.Hoi4Experience.Kind kind, string key)
        {
            ushort c = shownCountry;
            var xp = Hoi4.Units.Hoi4Experience.Of(c, kind).ToDouble();
            double flat = Hoi4.Units.Hoi4Experience.FlatGain(c, kind).ToDouble(), training = 0, combat = 0;
            if (kind == Hoi4.Units.Hoi4Experience.Kind.Army)
            {
                var g = Hoi4.Units.Hoi4Experience.LastArmyGain(c);
                training = g.training.ToDouble();
                combat = g.combat.ToDouble();
            }
            string text = "§H" + Hoi4Text.Get(key + "_EXPERIENCE") + "§!\n"
                + Hoi4Text.Format(Hoi4Text.Get("CURRENT_EXPERIENCE_TOPBAR"), ("VALUE", xp))
                + Hoi4Text.Format(Hoi4Text.Get("EXPERIENCE_DAILY_GAIN_TOPBAR"), ("VALUE", flat + training + combat));
            string xpKey = key == "NAVY" ? "MODIFIER_XP_GAIN_NAVY" : key == "AIR" ? "MODIFIER_XP_GAIN_AIR" : "MODIFIER_XP_GAIN_ARMY";
            if (flat > 0) text += "    " + Hoi4Text.Get(xpKey) + ": " + Hoi4Text.Format("$VALUE|=+3$", ("VALUE", flat)) + "\n";
            if (training > 0) text += "    " + Hoi4Text.Format(Hoi4Text.Get(key + "_EXPERIENCE_GAIN_TRAINING"), ("VALUE", training)) + "\n";
            if (combat > 0) text += "    " + Hoi4Text.Format(Hoi4Text.Get(key + "_EXPERIENCE_GAIN_COMBAT"), ("VALUE", combat)) + "\n";
            text += Hoi4Text.Format(Hoi4Text.Get("MAX_EXPERIENCE_TEXT"), ("VAL", Hoi4.Units.Hoi4Experience.Max.ToDouble())) + "\n\n"
                + Hoi4Text.Get(key + "_EXPERIENCE_DESC");
            return text.Replace("\\n", "\n");
        }

        /// <summary>Highest speed step at or below the current game speed (0..4).</summary>
        int CurrentLevel()
        {
            int speed = time.GameSpeed, level = 0;
            for (int i = 0; i < speeds.Length; i++)
                if (speeds[i] <= speed) level = i;
            return level;
        }

        void SetLevel(int level)
        {
            level = Mathf.Clamp(level, 0, speeds.Length - 1);
            time.SetSpeed(speeds[level]);
        }

        void StepSpeed(int delta) => SetLevel(CurrentLevel() + delta);
    }
}
