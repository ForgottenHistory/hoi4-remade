using System.Collections;
using UnityEngine;

namespace Hoi4.Units
{
    /// <summary>
    /// GAME: the one place the HOI4 simulation runs on game time, in a fixed order. Each system used to
    /// subscribe to the hourly tick on its own, so the order depended on which finished loading first.
    /// Every hour: combat (battles, retreats, organisation), then battle plans (lines follow the border,
    /// divisions take their spots), then the AI calling off bad attacks. Every day, after that day's last
    /// hour: plans re-check which AI lines exist. The AI picks new attacks hourly, each country at its own hour.
    /// Occupation is not here: it follows unit arrivals, which the engine's movement queue raises.
    /// A system that hasn't finished loading skips the tick.
    /// Timing (perf.tsv in the recording, one row per day): milliseconds each system spent that day (hourly
    /// ones summed over the day's hours), the frame times since the last row, and how many wars and divisions
    /// there are, plus the worst single hour of the hourly systems. Measuring only: it changes nothing in the simulation.
    /// </summary>
    public sealed class Hoi4Simulation : MonoBehaviour
    {
        Core.Systems.TimeManager time;

        /// <summary>The load-time preparation (weather, supply, the AI's tech weights and tank triggers) is done and the
        /// background compiling finished: the first day won't pay for them.</summary>
        public static bool Prepared { get; private set; }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetPrepared() => Prepared = false;

        // Timing, per day: [0] combat hourly, [1] plans hourly, [2] AI hourly (break-offs and that hour's
        // countries' attacks), [3] recorder, [4] combat daily, [5] equipment, [6] manpower, [7] plans daily,
        // [8] war, [9] AI wars, [10] production, [11] AI production, [12] construction, [13] AI construction, [14] deployment, [15] AI deployment, [16] AI army, [17] railways, [18] supply, [19] weather, [20] research, [21] AI research, [22] AI tank designs, [23] focuses, [24] AI focus picks, ... [31] navy (hourly organisation, daily repair), [33] world tension and diplomacy, [34] political and command power, [35] experience, [36] doctrines, [37] party popularity and elections, [38] timed ideas; then the worst single hour of [0], [1], [2], and the plans' daily line refresh
        static readonly string[] PerfNames =
            { "combat_h", "plans_h", "ai_h", "recorder", "combat_d", "equipment", "manpower", "plans_d", "war", "ai_wars", "production", "ai_production", "construction", "ai_construction", "deployment", "ai_deployment", "ai_army", "railways", "supply", "weather", "research", "ai_research", "ai_tanks", "focus", "ai_focus", "events", "decisions", "ai_decisions", "on_actions", "ai_diplomacy", "ai_politics", "navy", "ai_navy",
              "tension_diplomacy", "power", "experience", "doctrines", "politics", "ideas" };
        static readonly string[] MaxNames = { "combat_h_max", "plans_h_max", "ai_h_max", "plans_refresh", "plans_distribute", "plans_ai" };
        readonly double[] perf = new double[PerfNames.Length];
        // managed memory each step allocated that day, bytes (alloc.tsv): what feeds the garbage collector
        readonly long[] alloc = new long[PerfNames.Length];
        // One profiler marker per step, named like the perf.tsv columns: they show in a normal (not deep) capture
        static readonly Unity.Profiling.ProfilerMarker[] Markers = System.Array.ConvertAll(PerfNames, n => new Unity.Profiling.ProfilerMarker("Hoi4." + n));
        readonly double[] perfMax = new double[3];
        readonly System.Diagnostics.Stopwatch watch = new System.Diagnostics.Stopwatch();
        double frameSum, frameMax;
        int frames;
        int gcCount = -1; // garbage collections so far (GC.CollectionCount(0)), for the day's count in alloc.tsv

        void Measure(int slot, System.Action step)
        {
            // heap growth over the step (Unity's Mono doesn't count allocated bytes per thread: that call returns 0).
            // A collection during the step shrinks the heap: such a step counts as nothing, so the sums run a little low
            long before = System.GC.GetTotalMemory(false);
            watch.Restart();
            using (Markers[slot].Auto()) step();
            double ms = watch.Elapsed.TotalMilliseconds;
            long grown = System.GC.GetTotalMemory(false) - before;
            if (grown > 0) alloc[slot] += grown;
            perf[slot] += ms;
            if (slot < perfMax.Length && ms > perfMax[slot]) perfMax[slot] = ms;
        }

        void Update()
        {
            double ms = Time.unscaledDeltaTime * 1000.0;
            frameSum += ms;
            if (ms > frameMax) frameMax = ms;
            frames++;
        }

        void WritePerf()
        {
            var recorder = Core.Recording.SessionRecorder.Current;
            if (recorder != null && !recorder.Stopped)
            {
                var gs = Engine.ArchonEngine.Instance.GameState;
                int wars = gs.Diplomacy?.GetAllWars().Count ?? 0;
                int divisions = Hoi4Divisions.Instance != null ? Hoi4Divisions.Instance.All.Count : 0;
                double total = 0;
                var sb = new System.Text.StringBuilder();
                var inv = System.Globalization.CultureInfo.InvariantCulture;
                foreach (double v in perf) { total += v; sb.Append(v.ToString("0.00", inv)).Append('\t'); }
                foreach (double v in perfMax) sb.Append(v.ToString("0.00", inv)).Append('\t');
                double refresh = Hoi4BattlePlans.Instance != null ? Hoi4BattlePlans.Instance.TakeRefreshMs() : 0;
                sb.Append(refresh.ToString("0.00", inv)).Append('\t');
                double distribute = Hoi4BattlePlans.Instance != null ? Hoi4BattlePlans.Instance.TakeDistributeMs() : 0;
                sb.Append(distribute.ToString("0.00", inv)).Append('\t');
                double ai = Hoi4BattlePlans.Instance != null ? Hoi4BattlePlans.Instance.TakeAIMs() : 0;
                sb.Append(ai.ToString("0.00", inv)).Append('\t');
                sb.Append(total.ToString("0.00", inv)).Append('\t');
                sb.Append(frames).Append('\t');
                sb.Append((frames > 0 ? frameSum / frames : 0).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)).Append('\t');
                sb.Append(frameMax.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)).Append('\t');
                sb.Append(wars).Append('\t').Append(divisions);
                // where the "navy" column's time goes, its parts after the other columns
                var navyParts = Hoi4.Navy.Hoi4Navy.Instance != null ? Hoi4.Navy.Hoi4Navy.Instance.TakePartMs() : new double[Hoi4.Navy.Hoi4Navy.PartNames.Length];
                foreach (double v in navyParts) sb.Append('\t').Append(v.ToString("0.00", inv));
                recorder.Table("perf", string.Join("\t", PerfNames) + "\t" + string.Join("\t", MaxNames) + "\tsim_ms\tframes\tframe_ms_avg\tframe_ms_max\twars\tdivisions\t"
                               + string.Join("\t", Hoi4.Navy.Hoi4Navy.PartNames)).Row(sb.ToString());
            }
            if (recorder != null && !recorder.Stopped)
            {
                // alloc.tsv, one row per day: kilobytes of managed memory each system allocated (same columns as perf.tsv's systems)
                var sb = new System.Text.StringBuilder();
                long total = 0;
                foreach (long b in alloc) { total += b; sb.Append(b / 1024).Append('\t'); }
                sb.Append(total / 1024);
                // the battle plans' hourly parts, and how many garbage collections ran that day (their pauses land
                // in whatever step was running, so a step's time can include another's garbage)
                long[] parts = Hoi4BattlePlans.Instance != null ? Hoi4BattlePlans.Instance.TakePartAlloc() : new long[Hoi4BattlePlans.AllocParts.Length];
                foreach (long b in parts) sb.Append('\t').Append(b / 1024);
                int gcs = System.GC.CollectionCount(0);
                sb.Append('\t').Append(gcCount < 0 ? 0 : gcs - gcCount);
                gcCount = gcs;
                recorder.Table("alloc", string.Join("\t", PerfNames) + "\ttotal_kb\t" + string.Join("\t", Hoi4BattlePlans.AllocParts) + "\tgcs").Row(sb.ToString());
            }
            System.Array.Clear(alloc, 0, alloc.Length);
            System.Array.Clear(perf, 0, perf.Length);
            System.Array.Clear(perfMax, 0, perfMax.Length);
            frameSum = frameMax = 0;
            frames = 0;
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Spawn()
        {
            if (!Hoi4.Hoi4Scenes.Active) return; // not in other scenes (the engine's StarterKit scene)
            var go = new GameObject("Hoi4Simulation");
            DontDestroyOnLoad(go);
            go.AddComponent<Hoi4Simulation>();
        }

        // The engine's and the game's assemblies, compiled in the background while the game loads (Mono compiles a
        // method on its first call: the first day used to pay about 90 ms for that in one frame)
        static readonly string[] WarmAssemblies = { "Assembly-CSharp", "Core", "Engine", "MapAssembly", "Scripting", "StarterKit", "Utils" };

        static void WarmUpJit()
        {
            var found = new System.Collections.Generic.List<System.Reflection.Assembly>();
            var loaded = UnityEngine.Assemblies.CurrentAssemblies.GetLoadedAssemblies();
            foreach (string name in WarmAssemblies)
                foreach (var a in loaded)
                    if (a.GetName().Name == name) { found.Add(a); break; }
            Core.Common.JitWarmup.Start(found.ToArray());
        }

        /// <summary>Everything the load-time preparation reads has loaded.</summary>
        static bool AllLoaded(Engine.ArchonEngine engine) =>
            engine.IsInitialized && engine.GameState != null
            && Hoi4Divisions.Instance != null && Hoi4Divisions.Instance.IsLoaded
            && Hoi4.Modifiers.Hoi4Modifiers.IsReady
            && Hoi4.Research.Hoi4Research.Instance != null && Hoi4.Research.Hoi4Research.Instance.IsReady
            && Hoi4.Production.Hoi4Production.Instance != null && Hoi4.Production.Hoi4Production.Instance.IsReady
            && Hoi4.Construction.Hoi4Construction.Instance != null && Hoi4.Construction.Hoi4Construction.Instance.IsReady;

        // The hours run on the simulation thread while the main thread renders (the engine's window mode: at a
        // speed the simulation can't keep up with, a frame waits for one hour instead of four). Menu HOI4 >
        // Simulation Thread turns it off (the hours inside the frame, as before), remembered per machine: the
        // comparison when something looks like a threading fault.
#if UNITY_EDITOR
        const string ThreadPref = "Hoi4.Simulation.Thread";
        const string ThreadMenu = "HOI4/Simulation Thread";

        // Menu HOI4 > Simulation Thread Free Running (on by default): frames don't wait for the hours; off is the
        // engine's window mode, where each frame waits for the hour that is out
        const string FreePref = "Hoi4.Simulation.Thread.Free";
        const string FreeMenu = "HOI4/Simulation Thread Free Running";

        static Core.Systems.SimulationThreadMode ThreadModeChoice =>
            !UnityEditor.EditorPrefs.GetBool(ThreadPref, true) ? Core.Systems.SimulationThreadMode.Inline
            : UnityEditor.EditorPrefs.GetBool(FreePref, true) ? Core.Systems.SimulationThreadMode.Free : Core.Systems.SimulationThreadMode.Window;

        [UnityEditor.MenuItem(FreeMenu)]
        static void ToggleFree()
        {
            UnityEditor.EditorPrefs.SetBool(FreePref, !UnityEditor.EditorPrefs.GetBool(FreePref, true));
            var time = Engine.ArchonEngine.Instance?.GameState?.Time;
            if (UnityEngine.Application.isPlaying && time != null) time.ThreadMode = ThreadModeChoice;
            ArchonLogger.Log($"Hoi4Simulation: thread mode {ThreadModeChoice}", "game_units");
        }

        [UnityEditor.MenuItem(FreeMenu, true)]
        static bool ToggleFreeValidate()
        {
            UnityEditor.Menu.SetChecked(FreeMenu, UnityEditor.EditorPrefs.GetBool(FreePref, true));
            return UnityEditor.EditorPrefs.GetBool(ThreadPref, true);
        }

        [UnityEditor.MenuItem(ThreadMenu)]
        static void ToggleThread()
        {
            UnityEditor.EditorPrefs.SetBool(ThreadPref, !UnityEditor.EditorPrefs.GetBool(ThreadPref, true));
            var time = Engine.ArchonEngine.Instance?.GameState?.Time;
            if (UnityEngine.Application.isPlaying && time != null) time.ThreadMode = ThreadModeChoice; // at once in Play
            ArchonLogger.Log($"Hoi4Simulation: hours run {(ThreadModeChoice == Core.Systems.SimulationThreadMode.Window ? "on the simulation thread (window mode)" : "inside the frame")}", "game_units");
        }

        [UnityEditor.MenuItem(ThreadMenu, true)]
        static bool ToggleThreadValidate()
        {
            UnityEditor.Menu.SetChecked(ThreadMenu, UnityEditor.EditorPrefs.GetBool(ThreadPref, true));
            return true;
        }
#else
        static Core.Systems.SimulationThreadMode ThreadModeChoice => Core.Systems.SimulationThreadMode.Free;
#endif

        /// <summary>The player presses, releases or holds something game code acts on this frame: a mouse button
        /// (a click, a drag, a box selection), a key, or a plan tool following the pointer.</summary>
        static bool PlayerActs()
        {
            if (Input.anyKeyDown || Input.GetMouseButton(0) || Input.GetMouseButton(1)) return true;
            if (Input.GetMouseButtonUp(0) || Input.GetMouseButtonUp(1) || Input.GetMouseButtonUp(2)) return true;
            return Hoi4BattlePlans.Instance != null && Hoi4BattlePlans.Instance.ToolOn;
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        static void OwnThreadMode()
        {
            if (!Hoi4Scenes.Active) return;
            StarterKit.Initializer.GameSetsThreadMode = true; // this class sets it (ThreadModeChoice)
        }

        IEnumerator Start()
        {
            WarmUpJit();
            while (Engine.ArchonEngine.Instance == null || Engine.ArchonEngine.Instance.GameState == null
                   || Engine.ArchonEngine.Instance.GameState.Time == null)
                yield return null;
            time = Engine.ArchonEngine.Instance.GameState.Time;
            time.OnHourlyTick += OnHour;
            time.OnDailyTick += OnDay;
            time.AddHold(Loading);
            time.ThreadMode = ThreadModeChoice;
            // Free mode (frames that don't wait for the hours): a frame the player acts in has the game state
            Core.Systems.TimeManager.SyncWanted = PlayerActs;
            global::Utils.Tooltips.MayReadNow = () => Core.Systems.SimulationThread.IsStateAvailable;
            // One-time work the first day would otherwise pay for in one frame, done while the game loads. None of
            // it decides anything or touches a division: the same results, earlier. Each step is still done by its
            // own SimulateDay if a day comes first.
            while (true)
            {
                var engine = Engine.ArchonEngine.Instance;
                if (engine == null) yield break; // the scene went away
                if (AllLoaded(engine) && Hoi4.Weather.Hoi4Weather.Prepare(engine.GameState)) // the December before the start
                {
                    yield return null; // one step a frame
                    Hoi4.Supply.Hoi4Supply.Prepare(engine.GameState); // hub connections and province supply
                    yield return null;
                    Hoi4.Diplomacy.Hoi4Diplomacy.Initialize(engine.GameState); // factions, subjects, pacts and wars of the start
                    Hoi4.Research.Hoi4ResearchAI.Prepare(); // the AI's tech weights
                    Hoi4.Production.Hoi4TankDesigns.Prepare(); // and its tank design triggers
                    break;
                }
                yield return null;
            }
            while (Core.Common.JitWarmup.IsRunning) yield return null;
            Prepared = true;
            if (Core.Common.JitWarmup.Supported)
                ArchonLogger.Log($"Hoi4Simulation: {Core.Common.JitWarmup.MethodCount} methods compiled ahead in "
                                 + $"{Core.Common.JitWarmup.ElapsedMs:0} ms (background)", "game_units");
        }

        void OnDestroy()
        {
            if (time == null) return;
            time.OnHourlyTick -= OnHour;
            time.OnDailyTick -= OnDay;
            time.RemoveHold(Loading);
        }

        /// <summary>The clock is held until the game's content has loaded and the world is prepared: loading the
        /// decisions sets the start's variables, missions and start effects, and the focus trees and events are read
        /// from the first day on. Time started earlier (a key, the bridge) would apply the 1936 state on a later day.</summary>
        static bool Loading()
        {
            if (!Prepared) return true;
            var decisions = Hoi4.Decisions.Hoi4Decisions.Instance;
            var focus = Hoi4.Focus.Hoi4Focus.Instance;
            var events = Hoi4.Events.Hoi4Events.Instance;
            return decisions == null || !decisions.IsLoaded || focus == null || !focus.IsReady || events == null || !events.IsReady;
        }

        void OnHour(int hour)
        {
            Measure(0, () => Hoi4Combat.Instance?.SimulateHour());
            Measure(1, () => Hoi4BattlePlans.Instance?.SimulateHour());
            Hoi4Redeployment.SimulateHour(Engine.ArchonEngine.Instance.GameState); // trains: on, off before contested land, arrived (cheap: flagged divisions only)
            Measure(31, () => Hoi4.Navy.Hoi4Navy.Instance?.SimulateHour()); // ships' organisation: lost moving, regained still
            Measure(28, () => Hoi4.Events.Hoi4OnActions.FlushQueued()); // on_actions the last hour's happenings queued (wars, control, peace...)
            Measure(25, () => Hoi4.Events.Hoi4Events.Instance?.SimulateHour()); // due events happen: immediate, then the AI's answer or the player's window
            if (RunsAI) Measure(2, () =>
            {
                Hoi4EnemyAI.Instance?.SimulateHour();
                // new attacks: each AI country at its own hour of the day (spreads the work over the day)
                var gs = Engine.ArchonEngine.Instance.GameState;
                Hoi4EnemyAI.Instance?.DecideAttacks((int)(gs.Time.CurrentTick % 24));
            });
            if (RunsAI) DailyAI();
            if (RunsAI) Measure(27, () => // decisions: each AI country weekly, at its own hour of its day (a few countries an hour)
            {
                ulong t = Engine.ArchonEngine.Instance.GameState.Time.CurrentTick;
                Hoi4.Decisions.Hoi4DecisionsAI.SimulateHour((int)(t / 24), (int)(t % 24), PlayerCountry);
            });
            if (RunsAI) Measure(30, () => // laws and advisors: each AI country weekly, three days after its decisions
            {
                ulong t = Engine.ArchonEngine.Instance.GameState.Time.CurrentTick;
                Hoi4.Politics.Hoi4PoliticsAI.SimulateHour((int)(t / 24), (int)(t % 24), PlayerCountry);
            });
            Hoi4BattlePlans.Instance?.EndHour(); // the hour's caches go: the next hour starts as a loaded game would
            Measure(3, () => Hoi4Recorder.Instance?.AfterHour()); // reads only, after everything this hour did
        }

        /// <summary>The AI's once-a-day reviews, each at its own hour instead of all in the day's first frame (that
        /// frame also runs every daily system). The order of a day is unchanged; a review a few hours later is
        /// the same review. Their time is in the next day's perf row.</summary>
        void DailyAI()
        {
            ulong tick = Engine.ArchonEngine.Instance.GameState.Time.CurrentTick;
            int day = (int)(tick / 24);
            switch ((int)(tick % 24))
            {
                case 1: Measure(29, () => Hoi4.Diplomacy.Hoi4DiplomacyAI.SimulateDay(day, PlayerCountry)); break; // AI strategies and justifications weekly, war declarations daily
                case 3: Measure(16, () => Hoi4.Deployment.Hoi4ArmyAI.SimulateDay(day)); break; // army plans: role templates, mix, factory split
                case 6: Measure(11, () => Hoi4.Production.Hoi4ProductionAI.SimulateDay(day)); break; // factories to lines, each country weekly
                case 9: Measure(13, () => Hoi4.Construction.Hoi4ConstructionAI.SimulateDay(day)); break; // construction queue, each country weekly
                case 12: Measure(21, () => Hoi4.Research.Hoi4ResearchAI.SimulateDay(day)); break; // fills empty research slots
                case 15: Measure(22, () => // tank and ship designs (the player keeps its own)
                {
                    Hoi4.Production.Hoi4TankDesigns.SimulateDay(day, PlayerCountry);
                    Hoi4.Navy.Hoi4ShipDesigns.SimulateDay(day, PlayerCountry);
                }); break;
                case 18: Measure(15, () => Hoi4.Deployment.Hoi4DeploymentAI.SimulateDay(day)); break; // training orders, each country weekly
                case 21: Measure(24, () => Hoi4.Focus.Hoi4FocusAI.SimulateDay(day)); break; // national focus picks, each country weekly
                case 20: Measure(32, () => Hoi4.Navy.Hoi4NavalAI.SimulateDay(day, PlayerCountry)); break; // task forces regrouped, fleets and missions, each country weekly
                case 22: Measure(25, () => Hoi4.Events.Hoi4Events.Instance?.SimulateDay(day)); break; // events that happen on their own, each country every 20 days
            }
        }

        static readonly System.Action RefreshSupplyViews = () =>
        {
            Hoi4UnitCounters.Instance?.MarkDirtyNextFrame(); // the low supply crates follow the day's ratios (drawn a frame later)
            Hoi4.Supply.Hoi4SupplyMapMode.Refresh(); // and the supply map mode, at once
        };

        void OnDay(int day)
        {
            Hoi4.AI.Hoi4AIDefines.Poll(); // editor: the AI defines file edited in play applies from this day
            Measure(19, () => Hoi4.Weather.Hoi4Weather.SimulateDay(Engine.ArchonEngine.Instance.GameState)); // weather, snow and mud: before supply reads them
            Hoi4.Map.Hoi4Capitals.SimulateDay(Engine.ArchonEngine.Instance.GameState); // a capital in enemy hands moves (before the railways' connections to it)
            Measure(17, () => Hoi4.Supply.Hoi4Railways.SimulateDay(Engine.ArchonEngine.Instance.GameState)); // rail conversion, hub connections to the capital
            Hoi4Occupation.SettleStanding(Engine.ArchonEngine.Instance.GameState); // a division left standing on enemy land takes it
            Hoi4ReturnHome.SimulateDay(Engine.ArchonEngine.Instance.GameState); // divisions on a non-enemy's land go home (cheap: no column)
            HaltUnitsCommand.RescueStranded(Engine.ArchonEngine.Instance.GameState); // divisions left standing at sea sail to the nearest port
            // commanders: effects recomputed (Recently Promoted runs out), divisions' terrain and unit bonuses refreshed,
            // AI armies without a general get one (cheap: a pass over the armies, refreshes only on change)
            Hoi4CommanderEffects.SimulateDay(Engine.ArchonEngine.Instance.GameState, RunsAI, PlayerCountry);
            Measure(18, () => Hoi4.Supply.Hoi4Supply.SimulateDay(Engine.ArchonEngine.Instance.GameState, Hoi4Divisions.Instance)); // province supply, division supply ratios
            Core.Systems.SimulationThread.PostToMain(RefreshSupplyViews); // presentation: on the main thread, after the hours
            Measure(4, () => Hoi4Combat.Instance?.SimulateDay()); // entrenchment
            Hoi4Training.SimulateDay(Engine.ArchonEngine.Instance.GameState, Hoi4Divisions.Instance); // exercises: experience (cheap: only the divisions on one)
            Hoi4.Modifiers.Hoi4Stability.SimulateDay(day); // landmarks follow control, the weekly drift, stability and war support again
            Measure(12, () => Hoi4.Construction.Hoi4Construction.Instance?.SimulateDay()); // civilian factories build; new factories count from here
            Measure(10, () => Hoi4.Production.Hoi4Production.Instance?.SimulateDay()); // factories to lines, output into the stockpiles
            Measure(5, () => Hoi4Equipment.Instance?.SimulateDay()); // equipment deliveries from the stockpiles
            Measure(20, () => Hoi4.Research.Hoi4Research.Instance?.SimulateDay()); // empty research slots save a day
            var research = Hoi4.Research.Hoi4Research.Instance;
            var gsDay = Engine.ArchonEngine.Instance.GameState;
            Measure(33, () =>
            {
                Hoi4.War.Hoi4WorldTension.Initialize(gsDay);
                Hoi4.War.Hoi4WorldTension.SimulateDay(); // tension from countries at peace decays
                Hoi4.Diplomacy.Hoi4Diplomacy.Initialize(gsDay); // (done while loading unless a day came first)
                Hoi4.Diplomacy.Hoi4Diplomacy.SimulateDay(); // justifications, war goals and pacts lapsing, requests
            });
            if (research != null && research.IsReady)
            {
                Measure(34, () =>
                {
                    Hoi4.Modifiers.Hoi4PoliticalPower.SimulateDay(research.Countries); // the day's political power
                    Hoi4.Modifiers.Hoi4CommandPower.SimulateDay(research.Countries);   // and command power
                });
                Measure(35, () => Hoi4Experience.SimulateDay(research.Countries, Hoi4Divisions.Instance)); // and experience: modifiers, the day's exercises and battles
                // doctrine mastery from the day's battles and exercises; the AI buys subdoctrines (each country weekly)
                Measure(36, () => Hoi4.Doctrines.Hoi4Doctrines.SimulateDay(gsDay, research.Countries, day, c => RunsAI && c != PlayerCountry));
                Measure(37, () =>
                {
                    Hoi4.Modifiers.Hoi4Politics.Initialize(gsDay);
                    Hoi4.Modifiers.Hoi4Politics.SimulateDay(research.Countries); // party popularity drift
                    var date = gsDay.Time.GetCurrentGameTime();
                    Hoi4.Modifiers.Hoi4Politics.HoldElections(date.Year, date.Month, date.Day); // election days: on_new_term_election
                });
            }
            Measure(23, () => Hoi4.Focus.Hoi4Focus.Instance?.SimulateDay()); // a day on each country's focus; finished ones run their reward script
            Measure(38, () => Hoi4.Scripts.Hoi4Script.SimulateIdeasDay()); // timed ideas that ran out are taken (their on_remove runs)
            Measure(26, () => Hoi4.Decisions.Hoi4Decisions.Instance?.SimulateDay(day)); // running decisions and missions end; missions activate
            Measure(28, () => Hoi4.Events.Hoi4OnActions.SimulateDay(day)); // on_actions: on_startup once, each country's daily, weekly, monthly hooks
            Measure(14, () => Hoi4.Deployment.Hoi4Deployment.Instance?.SimulateDay()); // training lines: men, the equipment the field left, training, deploying
            Measure(6, () => Hoi4Manpower.Instance?.SimulateDay()); // manpower growth, men delivered, strength follows
            Measure(7, () => Hoi4BattlePlans.Instance?.SimulateDay());
            Measure(31, () => Hoi4.Navy.Hoi4Navy.Instance?.SimulateDay()); // ships repair in port; damaged task forces sail home
            Measure(8, () => Hoi4.War.Hoi4War.Instance?.SimulateDay()); // surrender progress and capitulation (may open the peace conference)
            if (RunsAI) Measure(9, () => Hoi4.War.Hoi4AiWars.Instance?.SimulateDay()); // AI war declarations (stress test, F8)
            WritePerf();
        }

        /// <summary>Archon's lockstep model: the AI decides on the host only and its decisions reach the other
        /// clients as commands. Everything else here is deterministic simulation that every client runs.</summary>
        static ushort PlayerCountry
        {
            get
            {
                var p = StarterKit.Initializer.Instance?.PlayerState;
                return p != null && p.HasPlayerCountry ? p.PlayerCountryId : (ushort)0;
            }
        }

        static bool RunsAI => Engine.ArchonEngine.Instance?.GameState?.CommandProcessor?.IsAuthoritative ?? true;
    }
}
