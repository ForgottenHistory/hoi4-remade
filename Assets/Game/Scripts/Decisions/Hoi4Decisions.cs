using System.Collections;
using System.Collections.Generic;
using System.IO;
using Core;
using Core.Modding;
using Core.Modifiers;
using Hoi4.SaveLoad;
using Hoi4.Modifiers;
using Hoi4.Scripts;
using Scripting;
using UnityEngine;
using FP = Core.Data.FixedPoint64;

namespace Hoi4.Decisions
{
    /// <summary>A decision category (a decision_category { ... } of common/decisions/categories.lua).</summary>
    public sealed class CategoryDef
    {
        public int Index;
        public string Id, Icon, Picture;
        public double PriorityBase;
        public ScriptFunctionRef Priority;
        public Hoi4Trigger Allowed, Visible, Available;   // functions of the country (with their trees: C# answers first)
        public bool VisibleWhenEmpty;
        public readonly List<int> Decisions = new List<int>();
        public readonly List<CustomIcon> CustomIcons = new List<CustomIcon>();
    }

    /// <summary>A flag with a value shown under a category's description (custom_icon): Value names a variable
    /// (0 until variables exist), Desc its tooltip, Visible a function of the country.</summary>
    public sealed class CustomIcon
    {
        public string Tag, Value, Desc;
        public ScriptFunctionRef Visible;
    }

    /// <summary>A decision or mission (a decision { ... } of common/decisions/*.lua). Its functions take the country
    /// and the target (function(c, from)).</summary>
    public sealed class DecisionDef
    {
        public int Index;
        public string Id, Name, Icon;
        public int Category = -1;
        public double Cost;                      // political power (a variable cost: its default)
        public int DaysRemove, DaysReEnable, MissionDays;
        // a cost or a number of days given as a variable's name (days_mission_timeout = JAP.kwantung_army_timeout_time_var,
        // cost = BUL_faction_interaction_cost_standard): read for the country when used; null when a number
        public string CostVar, DaysRemoveVar, DaysReEnableVar, MissionVar;
        public bool FireOnlyOnce, IsGood, SelectableMission, CancelIfNotVisible, StateTarget;
        public string[] Targets = System.Array.Empty<string>();
        public string CustomCostText;
        // with their trees (Hoi4Trigger): C# answers first, the function only when the tree can't tell
        public Hoi4Trigger Allowed, Visible, Available, Activation, TargetTrigger, TargetRootTrigger, CustomCostTrigger;
        public ScriptFunctionRef CancelTrigger, RemoveTrigger;
        public ScriptFunctionRef Complete, Remove, Timeout, Cancel;
        // the shown triggers as lines for the tooltip (Hoi4TriggerText): requirements, when it is cancelled
        // (cancel_trigger, or visible no longer holding with cancel_if_not_visible), when it is removed
        public ScriptTable AvailableTree, CancelTree, RemoveTree;
        public ScriptFunctionRef Ai;
        public Hoi4ScriptGate VisibleGate, AvailableGate; // facts visible and available require, checked in C# first (null: none)
        public double AiBase = 1;
        public List<KeyValuePair<string, FP>> Modifier;
        public bool IsMission => MissionDays > 0 || MissionVar != null;
        public double CostOf(ushort country) => CostVar != null ? Hoi4Script.VariableOf(country, CostVar) : Cost;
        public int DaysRemoveOf(ushort country) => DaysRemoveVar != null ? (int)Hoi4Script.VariableOf(country, DaysRemoveVar) : DaysRemove;
        public int DaysReEnableOf(ushort country) => DaysReEnableVar != null ? (int)Hoi4Script.VariableOf(country, DaysReEnableVar) : DaysReEnable;
        public int MissionDaysOf(ushort country) => MissionVar != null ? (int)Hoi4Script.VariableOf(country, MissionVar) : MissionDays;
        public bool Targeted => Targets.Length > 0 || TargetTrigger.IsValid || StateTarget;
    }

    /// <summary>A decision taken and running (days_remove), or an active mission.</summary>
    public sealed class RunningDecision
    {
        public int Decision;
        public ushort Target;                    // the target country (0: untargeted)
        public ulong Start, End;                 // ticks
    }

    /// <summary>
    /// GAME: HOI4 decisions and missions. The decisions are Lua scripts (common/decisions/*.lua, converted from
    /// common/decisions by Tools/hoi4_decisions.py) run in the game's script world (Hoi4Script): decision_category
    /// { ... } and decision { ... } register here.
    /// - A country has a category when its allowed trigger holds, and a decision when its own allowed holds too
    ///   (both checked once, the first time the country is asked about). A category shows when visible holds.
    /// - A decision shows when visible holds; a targeted one once per target: its targets (tags) or, with only a
    ///   target_trigger, every other country that exists, passing target_trigger (FROM is the target) after
    ///   target_root_trigger on the country. State-targeted decisions are not offered yet.
    /// - It can be taken when it is not running, not used up (fire_only_once) or waiting to be re-enabled
    ///   (days_re_enable after it ended), available holds, and the country has the political power (cost) or, with a
    ///   custom_cost_trigger, that holds instead. Taking pays the cost and runs complete_effect; with days_remove
    ///   it runs that long, its modifier applying, then remove_effect.
    /// - Missions (days_mission_timeout) start by activate_mission, when their activation trigger holds (checked
    ///   weekly per country), or at the start when the country's history activates them (start_mission). While active: cancel_trigger cancels it (cancel_effect); available completes it
    ///   (complete_effect; a selectable_mission waits for the player to take it); at the timeout, timeout_effect.
    /// - Running decisions end early by cancel_trigger, remove_trigger, or cancel_if_not_visible.
    /// - Script methods: has_decision, has_active_mission, activate_mission, activate_decision,
    ///   activate_targeted_decision, remove_mission,
    ///   add_days_mission_timeout, add_days_remove.
    /// Changes come through TakeDecisionCommand, the daily tick (Hoi4Simulation) and effects.
    /// Saved as the section "decisions": per country the allowed categories and decisions (worked out once), the
    /// running decisions and missions with their ticks, and the re-enable ticks (decisions by id). A running
    /// decision's modifiers are in the engine's modifier system (saved there).
    /// </summary>
    public sealed class Hoi4Decisions : MonoBehaviour
    {
        const string Dir = "common/decisions";
        const string Channel = "game_decisions";
        const uint ModifierSourceBase = 0x01000000;     // + decision index: a running decision's modifiers

        public static Hoi4Decisions Instance { get; private set; }
        public bool IsReady { get; private set; }
        /// <summary>The share of the files loaded, 0 to 1 (the loading screen's bar).</summary>
        public float LoadProgress { get; private set; }
        /// <summary>The share of the countries whose allowed categories and decisions are worked out, 0 to 1.</summary>
        public float CountryProgress { get; private set; }
        /// <summary>Loaded and every existing country's decisions worked out (IsReady comes before the countries).</summary>
        public bool IsLoaded { get; private set; }

        /// <summary>A country's decisions changed (taken, ended, a mission started or over).</summary>
        public event System.Action<ushort> Changed;

        sealed class CountryState
        {
            public List<int> Categories;                                     // allowed, by priority; null: not yet asked
            public HashSet<int> Allowed;                                     // decisions allowed
            public bool AllowedReady;                                        // worked out with the scripts ready
            public readonly List<RunningDecision> Running = new List<RunningDecision>();
            public readonly Dictionary<(int, ushort), ulong> ReEnable = new Dictionary<(int, ushort), ulong>();  // MaxValue: never
            public readonly SortedSet<(int, ushort)> Activated = new SortedSet<(int, ushort)>();   // activate_decision: offered whatever its triggers
        }

        GameState gameState;
        readonly List<CategoryDef> categories = new List<CategoryDef>();
        readonly List<DecisionDef> decisions = new List<DecisionDef>();
        readonly Dictionary<string, int> categoryById = new Dictionary<string, int>();
        readonly Dictionary<string, int> byId = new Dictionary<string, int>();
        readonly SortedDictionary<ushort, CountryState> countries = new SortedDictionary<ushort, CountryState>();
        readonly List<int> missionsWithActivation = new List<int>();
        readonly List<(DecisionDef d, string category)> pendingCategory = new List<(DecisionDef, string)>();
        readonly List<(string tag, string id)> startMissions = new List<(string, string)>();

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Spawn()
        {
            if (!Hoi4.Hoi4Scenes.Active) return; // not in other scenes (the engine's StarterKit scene)
            var go = new GameObject("Hoi4Decisions");
            DontDestroyOnLoad(go);
            go.AddComponent<Hoi4Decisions>();
        }

        void Awake() => Instance = this;

        void OnDestroy()
        {
            if (Instance == this) Instance = null;
            Hoi4Saves.Loaded -= AfterLoad;
        }

        IEnumerator Start()
        {
            // after the events: the script world is made and the events' files are in
            while (Hoi4.Events.Hoi4Events.Instance == null || !Hoi4.Events.Hoi4Events.Instance.IsReady) yield return null;
            gameState = Engine.ArchonEngine.Instance.GameState;
            var engine = Hoi4Script.Engine;
            engine.SetFunction("decision_category", (ref ScriptCall call) => AddCategory(call.Table(0)));
            engine.SetFunction("decision", (ref ScriptCall call) => AddDecision(call.Table(0)));
            engine.SetFunction("start_mission", (ref ScriptCall call) => startMissions.Add((call.String(0), call.String(1))));
            engine.SetFunction("start_variable", (ref ScriptCall call) =>
                Hoi4Script.StartVariable(call.String(0), call.String(1), call[2]));
            engine.SetFunction("start_effect", (ref ScriptCall call) =>
                Hoi4.Events.Hoi4OnActions.AddStartEffect(call.String(0), call.Function(1)));
            engine.SetFunction("start_dynamic_modifier", (ref ScriptCall call) =>
                Hoi4Script.AddDynamicModifier(Hoi4Script.Country(call.String(0)).Id, call.String(1)));
            ScriptMethods(Hoi4Script.CountryType);

            string dir = DataFileResolver.Resolve(Dir);
            var files = Directory.Exists(dir) ? Directory.GetFiles(dir, "*.lua") : System.Array.Empty<string>();
            // the categories first, then the decisions files in a fixed order (the order numbers the decisions)
            System.Array.Sort(files, (a, b) =>
            {
                bool ca = Path.GetFileNameWithoutExtension(a) == "categories", cb = Path.GetFileNameWithoutExtension(b) == "categories";
                return ca != cb ? (ca ? -1 : 1) : string.CompareOrdinal(a, b);
            });
            if (files.Length == 0)
                ArchonLogger.LogWarning($"Hoi4Decisions: no {Dir}/*.lua (run Tools/hoi4_convert.py); no decisions", Channel);
            var watch = System.Diagnostics.Stopwatch.StartNew();
            int failed = 0;
            for (int i = 0; i < files.Length; i++)
            {
                if (!engine.RunFile(files[i])) failed++;
                LoadProgress = (i + 1f) / files.Length;
                if (Core.Common.FrameBudget.Spent) yield return null;  // loading is spread over frames
            }
            int orphans = 0;
            foreach (var (d, cat) in pendingCategory)
            {
                if (categoryById.TryGetValue(cat, out int c)) { d.Category = c; categories[c].Decisions.Add(d.Index); }
                else orphans++;
            }
            pendingCategory.Clear();
            foreach (var d in decisions) if (d.IsMission && d.Activation.IsValid) missionsWithActivation.Add(d.Index);
            IsReady = true;
            foreach (var (tag, id) in startMissions)      // the history's missions (the 1936 start)
            {
                ushort c = Hoi4Script.Country(tag).Id;
                if (c != 0) Activate(c, Find(id));
            }
            startMissions.Clear();
            // what each country has (allowed categories and decisions), a few countries a frame: not in a tick
            var existing = new List<ushort>(Hoi4Script.ExistingCountries());
            for (int i = 0; i < existing.Count; i++)
            {
                Of(existing[i]);
                CountryProgress = (i + 1f) / existing.Count;
                if (Core.Common.FrameBudget.Spent) yield return null;
            }
            CountryProgress = 1;
            Hoi4.UI.Hoi4Loc.Preload();       // the scripted texts (common/scripted_loc.lua), behind the loading screen
            Hoi4.Events.Hoi4OnActions.Load(); // the on_actions (common/on_actions.lua), the same way
            Hoi4Saves.Register("decisions", 2, Save, Load, missing: () =>   // 2: the activated decisions
            {
                foreach (var s in countries.Values) { s.Running.Clear(); s.ReEnable.Clear(); s.Activated.Clear(); }
                ArchonLogger.LogWarning("Hoi4Decisions: the save has no decisions: none running or waiting", Channel);
            });
            Hoi4Saves.Loaded += AfterLoad;
            IsLoaded = true;
            ArchonLogger.Log($"Hoi4Decisions: {categories.Count} categories, {decisions.Count} decisions from {files.Length} files"
                             + (failed > 0 ? $" ({failed} failed)" : "") + (orphans > 0 ? $", {orphans} in no category" : "")
                             + $", {watch.ElapsedMilliseconds} ms of loading", Channel);
        }

        // ---- loading -------------------------------------------------------------------------------------

        void AddCategory(ScriptTable t)
        {
            string id = t.String("id");
            if (!t.IsValid || string.IsNullOrEmpty(id)) return;
            var c = new CategoryDef
            {
                Index = categories.Count, Id = id, Icon = t.String("icon"), Picture = t.String("picture"),
                VisibleWhenEmpty = t.Bool("visible_when_empty"),
                Allowed = Hoi4Trigger.Read(t, "allowed"), Visible = Hoi4Trigger.Read(t, "visible"), Available = Hoi4Trigger.Read(t, "available"),
            };
            var prio = t["priority"];
            if (prio.Kind == ScriptValueKind.Function) c.Priority = prio.Function;
            else c.PriorityBase = prio.Number(0);
            var icons = t.Table("custom_icons");
            for (int i = 1; i <= icons.Length; i++)
            {
                var ic = icons[i].Table;
                if (ic.IsValid && ic.String("tag") != null)
                    c.CustomIcons.Add(new CustomIcon { Tag = ic.String("tag"), Value = ic.String("value"), Desc = ic.String("desc"), Visible = ic.Function("visible") });
            }
            categoryById[id] = c.Index;
            categories.Add(c);
        }

        void AddDecision(ScriptTable t)
        {
            string id = t.String("id");
            if (!t.IsValid || string.IsNullOrEmpty(id)) return;
            var d = new DecisionDef
            {
                Index = decisions.Count, Id = id, Name = t.String("name", id), Icon = t.String("icon"),
                Cost = Amount(t["cost"]), DaysRemove = (int)Amount(t["days_remove"]),
                DaysReEnable = (int)Amount(t["days_re_enable"]), MissionDays = (int)Amount(t["mission"]),
                CostVar = VariableName(t["cost"]), DaysRemoveVar = VariableName(t["days_remove"]),
                DaysReEnableVar = VariableName(t["days_re_enable"]), MissionVar = VariableName(t["mission"]),
                FireOnlyOnce = t.Bool("fire_only_once"), IsGood = t.Bool("is_good"),
                SelectableMission = t.Bool("selectable_mission"), CancelIfNotVisible = t.Bool("cancel_if_not_visible"),
                StateTarget = t["state_target"].Kind == ScriptValueKind.String || t.Bool("state_target", false), CustomCostText = t.String("custom_cost_text"),
                CancelTrigger = t.Function("cancel_trigger"),
                AvailableTree = t.Table("available_tt"), CancelTree = t.Table("cancel_trigger_tt"), RemoveTree = t.Table("remove_trigger_tt"),
                RemoveTrigger = t.Function("remove_trigger"),
                Complete = t.Function("complete_effect"), Remove = t.Function("remove_effect"),
                Timeout = t.Function("timeout_effect"), Cancel = t.Function("cancel_effect"),
            };
            bool fromIsState = d.StateTarget;
            d.Allowed = Hoi4Trigger.Read(t, "allowed", null, fromIsState);
            d.Visible = Hoi4Trigger.Read(t, "visible", null, fromIsState);
            d.Available = Hoi4Trigger.Read(t, "available", "available_tt", fromIsState);
            d.Activation = Hoi4Trigger.Read(t, "activation", null, fromIsState);
            d.TargetTrigger = Hoi4Trigger.Read(t, "target_trigger", null, fromIsState);
            d.TargetRootTrigger = Hoi4Trigger.Read(t, "target_root_trigger", null, fromIsState);
            d.CustomCostTrigger = Hoi4Trigger.Read(t, "custom_cost_trigger", null, fromIsState);
            d.VisibleGate = Hoi4ScriptGate.Read(t.Table("visible_gate"));
            d.AvailableGate = Hoi4ScriptGate.Read(t.Table("available_gate"));
            var targets = t.Table("targets");
            if (targets.IsValid && targets.Length > 0)
            {
                d.Targets = new string[targets.Length];
                for (int i = 0; i < targets.Length; i++) d.Targets[i] = targets[i + 1].String ?? "";
            }
            var mod = t.Table("modifier");
            if (mod.IsValid)
            {
                d.Modifier = new List<KeyValuePair<string, FP>>();
                var names = new List<string>();
                mod.FieldNames(names);
                foreach (string k in names) d.Modifier.Add(new KeyValuePair<string, FP>(k, FP.FromDouble(mod.Number(k))));
            }
            var ai = t["ai"];
            if (ai.Kind == ScriptValueKind.Function) d.Ai = ai.Function;
            else d.AiBase = ai.Number(1);
            byId[id] = d.Index;
            decisions.Add(d);
            pendingCategory.Add((d, t.String("category", "")));
        }

        /// <summary>A number, or HOI4's variable?default ({ variable, default }): the default (no variables yet).</summary>
        /// <summary>The variable a cost or a number of days names (a string that is not a number), else null.</summary>
        static string VariableName(ScriptValue v) =>
            v.Kind == ScriptValueKind.String && !double.TryParse(v.String, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out _) ? v.String : null;

        static double Amount(ScriptValue v) =>
            v.Kind == ScriptValueKind.Table ? v.Table.Number("default") : v.Number(0);

        // ---- reading -------------------------------------------------------------------------------------

        public int CategoryCount => categories.Count;
        public int DecisionCount => decisions.Count;
        public CategoryDef Category(int i) => i >= 0 && i < categories.Count ? categories[i] : null;
        public DecisionDef Decision(int i) => i >= 0 && i < decisions.Count ? decisions[i] : null;
        public int Find(string id) => id != null && byId.TryGetValue(id, out int i) ? i : -1;

        CountryState Of(ushort country)
        {
            if (!countries.TryGetValue(country, out var s)) countries[country] = s = new CountryState();
            // Worked out once, but only with the scripts ready: before, every allowed trigger answers false, and a
            // country asked that early kept no categories all session (no AI decision taken in a whole game)
            if (s.Categories == null || (!s.AllowedReady && Hoi4Script.IsReady)) Allow(country, s);
            return s;
        }

        /// <summary>The categories and decisions the country has at all (allowed), once.</summary>
        void Allow(ushort country, CountryState s)
        {
            s.Categories = new List<int>();
            s.Allowed = new HashSet<int>();
            s.AllowedReady = Hoi4Script.IsReady;
            foreach (var c in categories)
            {
                if (c.Decisions.Count == 0 && !c.VisibleWhenEmpty) continue;
                if (!Hoi4Script.Test(c.Allowed, country)) continue;
                bool any = false;
                foreach (int d in c.Decisions)
                    if (Hoi4Script.Test(decisions[d].Allowed, country, 0)) { s.Allowed.Add(d); any = true; }
                if (any || c.VisibleWhenEmpty) s.Categories.Add(c.Index);
            }
        }

        /// <summary>The country's categories, highest priority first (ties: load order).</summary>
        public List<int> Categories(ushort country)
        {
            var list = new List<int>(Of(country).Categories);
            var prio = new Dictionary<int, double>();
            foreach (int c in list)
                prio[c] = categories[c].Priority.IsValid ? Hoi4Script.Number(categories[c].Priority, country, categories[c].PriorityBase)
                                                         : categories[c].PriorityBase;
            list.Sort((a, b) => prio[a] != prio[b] ? prio[b].CompareTo(prio[a]) : a.CompareTo(b));
            return list;
        }

        /// <summary>The country's categories in load order (no priority: for the AI, which doesn't need the order).</summary>
        public IReadOnlyList<int> AllowedCategories(ushort country) => Of(country).Categories;

        public bool CategoryVisible(ushort country, int category) => Hoi4Script.Test(categories[category].Visible, country);

        public bool IsAllowed(ushort country, int decision) => Of(country).Allowed.Contains(decision) || IsActivated(country, decision);

        /// <summary>Whether activate_decision / activate_targeted_decision offered the decision (for TARGET; any
        /// target when it is ushort.MaxValue) and it hasn't been taken since.</summary>
        public bool IsActivated(ushort country, int decision, ushort target = ushort.MaxValue)
        {
            var a = Of(country).Activated;
            if (a.Count == 0) return false;
            if (target != ushort.MaxValue) return a.Contains((decision, target));
            foreach (var (d, _) in a) if (d == decision) return true;
            return false;
        }

        public IReadOnlyList<RunningDecision> Running(ushort country) => Of(country).Running;

        public RunningDecision RunningOf(ushort country, int decision, ushort target)
        {
            foreach (var r in Of(country).Running) if (r.Decision == decision && r.Target == target) return r;
            return null;
        }

        /// <summary>The targets the decision is offered for (0 alone for an untargeted decision).</summary>
        public List<ushort> Targets(ushort country, DecisionDef d)
        {
            var list = new List<ushort>();
            if (d.StateTarget) return list;                      // not offered yet
            if (!d.Targeted) { list.Add(0); return list; }
            // activated for a target: offered for it whatever the target triggers say
            foreach (var (ad, at) in Of(country).Activated)
                if (ad == d.Index && at != 0 && Hoi4Script.Exists(at)) list.Add(at);
            if (list.Count > 0)
            {
                var more = TargetsByTrigger(country, d);
                foreach (ushort x in more) if (!list.Contains(x)) list.Add(x);
                list.Sort();
                return list;
            }
            return TargetsByTrigger(country, d);
        }

        List<ushort> TargetsByTrigger(ushort country, DecisionDef d)
        {
            var list = new List<ushort>();
            if (d.TargetRootTrigger.IsValid && !Hoi4Script.Test(d.TargetRootTrigger, country, 0)) return list;
            if (d.Targets.Length > 0)
            {
                foreach (string tag in d.Targets)
                {
                    ushort t = Hoi4Script.Country(tag).Id;
                    if (t != 0 && t != country && Hoi4Script.Exists(t) && Hoi4Script.Test(d.TargetTrigger, country, t)) list.Add(t);
                }
                return list;
            }
            foreach (ushort t in Hoi4Script.ExistingCountries())
                if (t != country && Hoi4Script.Test(d.TargetTrigger, country, t)) list.Add(t);
            return list;
        }

        /// <summary>Whether one target is among the decision's targets (Targets, for one: no list).</summary>
        public bool TargetValid(ushort country, DecisionDef d, ushort target)
        {
            if (d.StateTarget || target == 0 || target == country || !Hoi4Script.Exists(target)) return false;
            if (d.Targets.Length > 0 && System.Array.IndexOf(d.Targets, Hoi4Script.Country(target).Tag) < 0) return false;
            return (!d.TargetRootTrigger.IsValid || Hoi4Script.Test(d.TargetRootTrigger, country, 0))
                   && Hoi4Script.Test(d.TargetTrigger, country, target);
        }

        /// <summary>Whether the decision (for this target) is shown: running, or allowed, visible and not used up
        /// or waiting to be re-enabled. Missions show only while active.</summary>
        public bool Shown(ushort country, DecisionDef d, ushort target)
        {
            var s = Of(country);
            if (RunningOf(country, d.Index, target) != null) return true;
            // activated: shown while visible holds (the border conflict's escalation to war waits out a 60 day
            // cooldown flag in its visible), whatever allowed, the cooldown or fire_only_once say
            if (!d.IsMission && s.Activated.Contains((d.Index, target)))
                return GateVisible(country, d) && Hoi4Script.Test(d.Visible, country, target);
            if (d.IsMission || !s.Allowed.Contains(d.Index)) return false;
            if (s.ReEnable.TryGetValue((d.Index, target), out ulong at) && at > gameState.Time.CurrentTick) return false;
            return GateVisible(country, d) && Hoi4Script.Test(d.Visible, country, target);
        }

        /// <summary>Whether its cost can be paid: the custom cost trigger, else enough political power.</summary>
        public bool Affordable(ushort country, DecisionDef d, ushort target) =>
            d.CustomCostTrigger.IsValid ? Hoi4Script.Test(d.CustomCostTrigger, country, target)
                                        : Hoi4PoliticalPower.Of(country).ToDouble() >= d.CostOf(country);

        /// <summary>Whether the country can take the decision for the target now (a selectable mission: complete it).</summary>
        public bool CanTake(ushort country, int decision, ushort target) => CanTake(country, decision, target, false);

        /// <summary>CanTake; targetChecked: the target comes from Targets (its target triggers already held), so they
        /// don't run again. The C# checks come first (gates, political power), the Lua last.</summary>
        public bool CanTake(ushort country, int decision, ushort target, bool targetChecked)
        {
            var d = Decision(decision);
            if (d == null || country == 0) return false;
            var running = RunningOf(country, decision, target);
            if (d.IsMission) return running != null && d.SelectableMission && GateAvailable(country, d) && Hoi4Script.Test(d.Available, country, target);
            if (running == null && Of(country).Activated.Contains((decision, target)))
                // activated: its triggers are skipped (HOI4's documentation: "ignoring its normal trigger conditions,
                // cooldown and fire only once"), not its cost
                return Shown(country, d, target) && Affordable(country, d, target)
                       && (d.CustomCostTrigger.IsValid || Hoi4PoliticalPower.Of(country).ToDouble() >= d.CostOf(country));
            if (running != null || !GateAvailable(country, d)) return false;
            if (!d.CustomCostTrigger.IsValid && Hoi4PoliticalPower.Of(country).ToDouble() < d.CostOf(country)) return false;
            if (!Shown(country, d, target)) return false;
            if (d.Targeted && !targetChecked && !TargetValid(country, d, target)) return false;
            return Hoi4Script.Test(d.Available, country, target) && Affordable(country, d, target);
        }

        /// <summary>The C# facts visible requires (Hoi4ScriptGate): false means it is hidden, without running it.</summary>
        public static bool GateVisible(ushort country, DecisionDef d) => d.VisibleGate == null || d.VisibleGate.Passes(country);

        /// <summary>The C# facts available requires: false means it can't be taken, without running it.</summary>
        public static bool GateAvailable(ushort country, DecisionDef d) => d.AvailableGate == null || d.AvailableGate.Passes(country);

        // ---- changes -------------------------------------------------------------------------------------

        /// <summary>TakeDecisionCommand: pay, run complete_effect, start its timer. Unpaid: a test aid (the bridge's
        /// decision command).</summary>
        internal void Take(ushort country, int decision, ushort target, bool pay = true)
        {
            var d = decisions[decision];
            var s = Of(country);
            s.Activated.Remove((decision, target));
            if (d.IsMission)
            {
                var r = RunningOf(country, decision, target);
                if (r != null) End(country, s, r, "completed", d.Complete);
                return;
            }
            double cost = pay ? d.CostOf(country) : 0;
            if (!d.CustomCostTrigger.IsValid && cost != 0) Hoi4PoliticalPower.Add(country, FP.FromDouble(-cost));
            Core.Recording.SessionRecorder.Note("decision", pay ? "taken" : "activated", country, 0, 0, target, d.Id);
            Hoi4Script.RunEffect(d.Complete, country, target, d.Index * 8 + 1);
            int daysRemove = d.DaysRemoveOf(country);
            if (daysRemove > 0)
            {
                ulong now = gameState.Time.CurrentTick;
                s.Running.Add(new RunningDecision { Decision = decision, Target = target, Start = now, End = now + (ulong)daysRemove * 24 });
                SetModifiers(country, s);
            }
            else Done(country, s, d, target);
            Changed?.Invoke(country);
        }

        /// <summary>Start a mission (activate_mission, its activation trigger). False when it already runs.</summary>
        public bool Activate(ushort country, int decision, ushort target = 0)
        {
            var d = Decision(decision);
            if (d == null || country == 0 || RunningOf(country, decision, target) != null) return false;
            var s = Of(country);
            ulong now = gameState.Time.CurrentTick;
            int days = Mathf.Max(1, d.IsMission ? d.MissionDaysOf(country) : d.DaysRemoveOf(country));
            s.Running.Add(new RunningDecision { Decision = decision, Target = target, Start = now, End = now + (ulong)days * 24 });
            Core.Recording.SessionRecorder.Note("decision", "mission", country, 0, 0, target, d.Id);
            Changed?.Invoke(country);
            return true;
        }

        /// <summary>A running decision or mission ends: the effect runs, it waits to be re-enabled (or is used up).</summary>
        void End(ushort country, CountryState s, RunningDecision r, string how, ScriptFunctionRef effect)
        {
            var d = decisions[r.Decision];
            s.Running.Remove(r);
            if (d.Modifier != null) SetModifiers(country, s);
            Core.Recording.SessionRecorder.Note("decision", how, country, 0, 0, r.Target, d.Id);
            Hoi4Script.RunEffect(effect, country, r.Target, d.Index * 8 + 2);
            Done(country, s, d, r.Target);
            Changed?.Invoke(country);
        }

        void Done(ushort country, CountryState s, DecisionDef d, ushort target)
        {
            int reEnable = d.DaysReEnableOf(country);
            if (d.FireOnlyOnce) s.ReEnable[(d.Index, target)] = ulong.MaxValue;
            else if (reEnable > 0) s.ReEnable[(d.Index, target)] = gameState.Time.CurrentTick + (ulong)reEnable * 24;
        }

        /// <summary>The modifiers of the country's running decisions (one source per decision).</summary>
        void SetModifiers(ushort country, CountryState s)
        {
            bool changed = false;
            var seen = new HashSet<int>();
            foreach (var r in s.Running)
            {
                var d = decisions[r.Decision];
                if (d.Modifier == null || !seen.Add(d.Index)) continue;
                var named = d;
                Hoi4Modifiers.NameSource(ModifierSource.SourceType.Custom, ModifierSourceBase + (uint)d.Index,
                    c => Hoi4.UI.Hoi4EventText.Decision(named.Name, c, 0) ?? named.Name);
                changed |= Hoi4Modifiers.SetSource(country, ModifierSource.SourceType.Custom, ModifierSourceBase + (uint)d.Index, d.Modifier);
            }
            foreach (var d in decisions)
                if (d.Modifier != null && !seen.Contains(d.Index))
                    changed |= Hoi4Modifiers.SetSource(country, ModifierSource.SourceType.Custom, ModifierSourceBase + (uint)d.Index, null);
            if (changed) Hoi4Modifiers.NotifyChanged(country);
        }

        /// <summary>The day: running decisions and missions end, are cancelled or completed; missions with an
        /// activation trigger start (each country on its own day of the week).</summary>
        public void SimulateDay(int day)
        {
            if (!IsReady) return;
            ulong now = gameState.Time.CurrentTick;
            var keys = new List<ushort>(countries.Keys);
            foreach (ushort country in keys)
            {
                var s = countries[country];
                for (int i = s.Running.Count - 1; i >= 0; i--)
                {
                    if (i >= s.Running.Count) continue;
                    var r = s.Running[i];
                    var d = decisions[r.Decision];
                    if (d.CancelTrigger.IsValid && Hoi4Script.TestSure(d.CancelTrigger, country, r.Target))
                        End(country, s, r, "cancelled", d.Cancel);
                    else if (d.CancelIfNotVisible && !Hoi4Script.Test(d.Visible, country, r.Target))
                        End(country, s, r, "cancelled", d.Cancel);
                    else if (d.IsMission && !d.SelectableMission && d.Available.IsValid && Hoi4Script.TestSure(d.Available, country, r.Target))
                        End(country, s, r, "completed", d.Complete);
                    else if (r.End <= now)
                        End(country, s, r, d.IsMission ? "timeout" : "ended", d.IsMission ? d.Timeout : d.Remove);
                    else if (!d.IsMission && d.RemoveTrigger.IsValid && Hoi4Script.TestSure(d.RemoveTrigger, country, r.Target))
                        End(country, s, r, "ended", d.Remove);
                }
            }
            // missions that start by their activation trigger: each country weekly
            foreach (ushort country in new List<ushort>(Hoi4Script.ExistingCountries()))
            {
                if (country % 7 != day % 7) continue;
                var s = Of(country);
                foreach (int m in missionsWithActivation)
                {
                    if (!s.Allowed.Contains(m) || RunningOf(country, m, 0) != null) continue;
                    if (s.ReEnable.TryGetValue((m, 0), out ulong at) && at > now) continue;
                    if (Hoi4Script.TestSure(decisions[m].Activation, country, 0)) Activate(country, m);
                }
            }
        }

        // ---- scripts -------------------------------------------------------------------------------------

        void ScriptMethods(ScriptType country)
        {
            country.SetMethod("has_decision", (ref ScriptCall call) =>
            {
                ushort c = call.Self<CountryScope>().Id;
                int d = Find(call.String(1));
                bool has = false;
                if (d >= 0) foreach (var r in Of(c).Running) if (r.Decision == d) has = true;
                call.Return(has);
            });
            country.SetMethod("has_active_mission", (ref ScriptCall call) =>
            {
                ushort c = call.Self<CountryScope>().Id;
                int d = Find(call.String(1));
                call.Return(d >= 0 && RunningOf(c, d, 0) != null);
            });
            country.SetMethod("activate_mission", (ref ScriptCall call) =>
            {
                if (Hoi4Script.IsDescribing) return;
                Activate(call.Self<CountryScope>().Id, Find(call.String(1)));
            });
            // activate_decision / activate_targeted_decision: a mission starts (one already running stays); a decision
            // is offered, its triggers, cooldown and fire_only_once skipped (HOI4's effects documentation), to be
            // taken and paid for like any other. Taking it at once started Japan's war on the Soviets: the border
            // conflict activates both Escalate and Back Out, and Escalate activates Escalate to War (cost 150, AI
            // weight 0 while at war); HOI4's own recording lists them as available, never taken. germany.55 offers
            // the Bohemia-Moravia protectorate this way. Silent in tooltips (the content words it).
            void ActivateDecision(ushort c, int d, ushort target)
            {
                if (c == 0 || d < 0) return;
                if (decisions[d].IsMission) { Activate(c, d, target); return; }
                if (RunningOf(c, d, target) != null) return;
                var s = Of(c);
                if (!s.Activated.Add((d, target))) return;
                s.ReEnable.Remove((d, target));
                Core.Recording.SessionRecorder.Note("decision", "offered", c, 0, 0, target, decisions[d].Id);
                Changed?.Invoke(c);
            }
            // remove_decision / remove_targeted_decision: an activated decision is offered no more; a running one
            // ends without its remove effect
            void RemoveDecision(ushort c, int d, ushort target)
            {
                if (c == 0 || d < 0) return;
                var s = Of(c);
                bool changed = s.Activated.Remove((d, target));
                var r = RunningOf(c, d, target);
                if (r != null) { s.Running.Remove(r); if (decisions[d].Modifier != null) SetModifiers(c, s); changed = true; }
                if (changed) Changed?.Invoke(c);
            }
            country.SetMethod("remove_decision", (ref ScriptCall call) =>
            {
                if (Hoi4Script.IsDescribing) return;
                RemoveDecision(call.Self<CountryScope>().Id, Find(call.String(1)), 0);
            });
            country.SetMethod("remove_targeted_decision", (ref ScriptCall call) =>
            {
                if (Hoi4Script.IsDescribing) return;
                var t = call.Table(1);
                var v = t["target"];
                ushort target = v.Kind == ScriptValueKind.Object ? v.Object<CountryScope>()?.Id ?? 0
                    : Hoi4Script.Country(v.String).Id;
                RemoveDecision(call.Self<CountryScope>().Id, Find(t.String("decision")), target);
            });
            country.SetMethod("activate_decision", (ref ScriptCall call) =>
            {
                if (Hoi4Script.IsDescribing) return;
                ActivateDecision(call.Self<CountryScope>().Id, Find(call.String(1)), 0);
            });
            country.SetMethod("activate_targeted_decision", (ref ScriptCall call) =>
            {
                if (Hoi4Script.IsDescribing) return;
                var t = call.Table(1);
                var v = t["target"];
                ushort target = v.Kind == ScriptValueKind.Object ? v.Object<CountryScope>()?.Id ?? 0
                    : Hoi4Script.Country(v.String).Id;
                ActivateDecision(call.Self<CountryScope>().Id, Find(t.String("decision")), target);
            });
            country.SetMethod("remove_mission", (ref ScriptCall call) =>
            {
                if (Hoi4Script.IsDescribing) return;
                ushort c = call.Self<CountryScope>().Id;
                var r = RunningOf(c, Find(call.String(1)), 0);
                if (r != null) { Of(c).Running.Remove(r); Changed?.Invoke(c); }
            });
            ScriptFunction addDays = (ref ScriptCall call) =>
            {
                if (Hoi4Script.IsDescribing) return;
                ushort c = call.Self<CountryScope>().Id;
                var t = call.Table(1);
                string id = t.IsValid ? t.String("mission") ?? t.String("decision") : call.String(1);
                double days = t.IsValid ? t.Number("days") : call.Number(2);
                var r = RunningOf(c, Find(id), 0);
                if (r == null) return;
                long end = (long)r.End + (long)(days * 24);
                r.End = (ulong)System.Math.Max((long)gameState.Time.CurrentTick, end);
                Changed?.Invoke(c);
            };
            country.SetMethod("add_days_mission_timeout", addDays);
            country.SetMethod("add_days_remove", addDays);
        }

        // ---- saves (section "decisions", Docs/save-load.md) ------------------------------------------------

        void Save(BinaryWriter w)
        {
            w.Write(countries.Count);
            foreach (var kv in countries)
            {
                var s = kv.Value;
                w.Write(kv.Key);
                w.Write(s.AllowedReady);
                w.Write(s.Categories != null);
                if (s.Categories != null)
                {
                    w.Write(s.Categories.Count);
                    foreach (int c in s.Categories) w.Write(categories[c].Id);    // in load order
                    var allowed = new List<int>(s.Allowed);
                    allowed.Sort();
                    w.Write(allowed.Count);
                    foreach (int d in allowed) w.Write(decisions[d].Id);
                }
                w.Write(s.Running.Count);
                foreach (var r in s.Running)       // in their order: the day ends them back to front
                {
                    w.Write(decisions[r.Decision].Id);
                    w.Write(r.Target);
                    w.Write(r.Start);
                    w.Write(r.End);
                }
                var keys = new List<(int, ushort)>(s.ReEnable.Keys);
                keys.Sort();
                w.Write(keys.Count);
                foreach (var key in keys)
                {
                    w.Write(decisions[key.Item1].Id);
                    w.Write(key.Item2);
                    w.Write(s.ReEnable[key]);
                }
                w.Write(s.Activated.Count);
                foreach (var (d, target) in s.Activated) { w.Write(decisions[d].Id); w.Write(target); }
            }
        }

        int ReadDecision(BinaryReader r)
        {
            string id = r.ReadString();
            int i = Find(id);
            if (i < 0) ArchonLogger.LogWarning($"Hoi4Decisions: the save's decision {id} is no longer a decision", Channel);
            return i;
        }

        void Load(BinaryReader r, int version)
        {
            countries.Clear();
            int n = r.ReadInt32();
            for (int k = 0; k < n; k++)
            {
                ushort country = r.ReadUInt16();
                var s = new CountryState { AllowedReady = r.ReadBoolean() };
                if (r.ReadBoolean())
                {
                    s.Categories = new List<int>();
                    s.Allowed = new HashSet<int>();
                    int m = r.ReadInt32();
                    for (int i = 0; i < m; i++)
                    {
                        string id = r.ReadString();
                        if (categoryById.TryGetValue(id, out int c)) s.Categories.Add(c);
                        else ArchonLogger.LogWarning($"Hoi4Decisions: the save's category {id} is no longer a category", Channel);
                    }
                    s.Categories.Sort();
                    m = r.ReadInt32();
                    for (int i = 0; i < m; i++) { int d = ReadDecision(r); if (d >= 0) s.Allowed.Add(d); }
                }
                int running = r.ReadInt32();
                for (int i = 0; i < running; i++)
                {
                    int d = ReadDecision(r);
                    var rd = new RunningDecision { Decision = d, Target = r.ReadUInt16(), Start = r.ReadUInt64(), End = r.ReadUInt64() };
                    if (d >= 0) s.Running.Add(rd);
                }
                int waits = r.ReadInt32();
                for (int i = 0; i < waits; i++)
                {
                    int d = ReadDecision(r);
                    ushort target = r.ReadUInt16();
                    ulong at = r.ReadUInt64();
                    if (d >= 0) s.ReEnable[(d, target)] = at;
                }
                if (version >= 2)
                {
                    int activated = r.ReadInt32();
                    for (int i = 0; i < activated; i++)
                    {
                        int d = ReadDecision(r);
                        ushort target = r.ReadUInt16();
                        if (d >= 0) s.Activated.Add((d, target));
                    }
                }
                countries[country] = s;
            }
        }

        /// <summary>After every section: the running decisions' modifier sources get their names (the modifiers
        /// themselves came back with the engine's modifier system); the screens refresh.</summary>
        void AfterLoad()
        {
            foreach (var kv in countries)
            {
                foreach (var r in kv.Value.Running)
                {
                    var d = decisions[r.Decision];
                    if (d.Modifier == null) continue;
                    var named = d;
                    Hoi4Modifiers.NameSource(ModifierSource.SourceType.Custom, ModifierSourceBase + (uint)d.Index,
                        c => Hoi4.UI.Hoi4EventText.Decision(named.Name, c, 0) ?? named.Name);
                }
                Changed?.Invoke(kv.Key);
            }
        }
    }
}
