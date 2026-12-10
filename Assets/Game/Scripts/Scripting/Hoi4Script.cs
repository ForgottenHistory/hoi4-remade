using System.Collections.Generic;
using Core;
using Core.Data;
using Hoi4.Map;
using Scripting;

namespace Hoi4.Scripts
{
    /// <summary>A country as scripts hold it (`c` in a focus's functions). One object per country, made at the start.</summary>
    public sealed class CountryScope : ScriptObject
    {
        public readonly ushort Id;      // 0: a tag the game has no country for (every question about it is false)
        public readonly string Tag;
        public CountryScope(ScriptType type, ushort id, string tag) : base(type) { Id = id; Tag = tag; }
    }

    /// <summary>A character (common/characters) as scripts hold it: character("GER_erwin_rommel"). The game has no
    /// characters yet, so the type has no methods: each one a script calls is reported as missing and answers false.</summary>
    public sealed class CharacterScope : ScriptObject
    {
        public readonly string Name;
        public CharacterScope(ScriptType type, string name) : base(type) { Name = name; }
    }

    /// <summary>A state as scripts hold it. One object per state.</summary>
    public sealed class StateScope : ScriptObject
    {
        public readonly int Id;
        public StateScope(ScriptType type, int id) : base(type) { Id = id; }
    }

    /// <summary>
    /// GAME: the HOI4 script world: one Lua engine (Scripting.ScriptEngine) with the objects and functions HOI4's
    /// converted scripts use. Content systems (Hoi4Focus, Hoi4Events; later decisions) add their own registering
    /// functions (focus { ... }, event { ... }) and run their files in it. An event's functions take two scopes,
    /// function(c, from): the RunEffect, Test, Number and Describe overloads with `from`.
    /// - Scopes: country and state objects whose methods are HOI4's triggers and effects (c:has_war(),
    ///   s:add_building("arms_factory", 1)): Hoi4Script.Country.cs and Hoi4Script.State.cs. Names are HOI4's, with
    ///   the translator's few renames (Tools/hoi4_focus.py).
    /// - Globals: random_amount(n, list, filter) (an every_ loop's random_select_amount), has_start_date, global flags (has_global_flag, set_global_flag, clear_global_flag), has_game_rule
    ///   (Hoi4GameRules: the option in force), country("GER"), state(64), date("<", "1939.1.1"), countries(), states() and their any_, all_ and
    ///   random_ forms with a filter, country_exists, has_dlc (Hoi4Dlc: everything up to Expansion Pass 1),
    ///   is_historical_focus_on (Hoi4GameRules' historical_focus), and the combinators of shown triggers in Lua (Prelude): all, any,
    ///   none, when, tooltip, hidden, tooltip_only.
    /// - What the game doesn't have yet is simply not defined: the engine reports each such name once and it
    ///   returns false (Engine.Missing is the list still owed; each is a script / missing note in the recording). A trigger about something the game doesn't model
    ///   at all (subjects) is defined and says no. A tag or state id the game lacks gives a "no country" or
    ///   "no state" object, about which everything is false, and a missing list loops zero times: one gap does
    ///   not stop the rest of a script.
    /// - Conventions of the methods: a yes/no trigger takes an optional false (c:has_war(false): "is not at war");
    ///   a number trigger takes the operator and the value (c:num_of_factories(">", 50)), a bare value meaning
    ///   equal; a country argument is a tag or a country object.
    /// - Effects change game state directly, so call an effect function only from the simulation (a command, the
    ///   daily tick): RunEffect. Triggers only read: Test and Number are safe from the UI. Describe runs an effect
    ///   function in describe mode (HOI4's effect tooltip): every effect records what it would do and returns
    ///   (Hoi4Script.Describe.cs), so it is safe from the UI too. A new effect must start with its
    ///   DescribedOnCountry / DescribedOnState (or Silent) check.
    /// - State owners: a state's owner is the country owning most of its provinces, its controller the one
    ///   controlling most (ties: the lower id). Cached until ownership or control changes.
    /// </summary>
    public static partial class Hoi4Script
    {
        const string Channel = "game_script";

        // The combinators the translator uses where every line is shown to the player. All arguments are already
        // evaluated when these run.
        const string Prelude = @"
function all(...)
  for i = 1, select('#', ...) do if not select(i, ...) then return false end end
  return true
end
function any(...)
  for i = 1, select('#', ...) do if select(i, ...) then return true end end
  return false
end
-- count_at_least(n, a, b, c...): at least n of the conditions hold
function count_at_least(n, ...)
  local have = 0
  for i = 1, select('#', ...) do if select(i, ...) then have = have + 1 end end
  return have >= n
end
function none(...)
  for i = 1, select('#', ...) do if select(i, ...) then return false end end
  return true
end
function when(limit, yes, no)
  if limit then return yes end
  if no == nil then return true end
  return no
end
function tooltip(key, value)
  if value == nil then describe_text(key) return true end
  return value
end
function hidden(value)
  if type(value) == 'function' then
    if describing() then return end
    return value()
  end
  return value
end
function tooltip_only(effects)
  if describing() then effects() end
end
-- a list the game doesn't provide yet reads as false: looping over it does nothing, the rest of the effect still runs
local lua_ipairs = ipairs
function ipairs(list)
  if type(list) ~= 'table' then return function() end end
  return lua_ipairs(list)
end
";

        public static ScriptEngine Engine { get; private set; }

        /// <summary>The country and state types, for content systems that add methods about their own state
        /// (Hoi4Focus: has_completed_focus).</summary>
        public static ScriptType CountryType => countryType;
        public static ScriptType StateType => stateType;
        public static bool IsReady { get; private set; }

        static GameState gameState;
        static ScriptType countryType, stateType, characterType;
        static readonly Dictionary<string, CharacterScope> characters = new Dictionary<string, CharacterScope>();

        /// <summary>A character's name (Hoi4Characters), its id when unknown.</summary>
        public static string CharacterName(string id) => Hoi4.Characters.Hoi4Characters.NameOf(id);

        /// <summary>The character with that id (one object each, made when a script first names it).</summary>
        public static CharacterScope Character(string name)
        {
            name ??= "";
            if (!characters.TryGetValue(name, out var c)) characters[name] = c = new CharacterScope(characterType, name);
            return c;
        }
        static readonly Dictionary<ushort, CountryScope> countries = new Dictionary<ushort, CountryScope>();
        static readonly Dictionary<string, CountryScope> countriesByTag = new Dictionary<string, CountryScope>();
        static readonly Dictionary<int, StateScope> states = new Dictionary<int, StateScope>();
        static readonly Dictionary<ushort, FlagSet> flags = new Dictionary<ushort, FlagSet>();
        static readonly FlagSet globalFlags = new FlagSet();
        const int StartDate = 19360101;
        static CountryScope noCountry;
        static StateScope noState;

        // who owns and controls each state, and each country's states, as of ownedAt / controlledAt
        static readonly Dictionary<int, ushort> stateOwner = new Dictionary<int, ushort>();
        static readonly Dictionary<int, ushort> stateController = new Dictionary<int, ushort>();
        static readonly Dictionary<ushort, List<StateScope>> ownedStates = new Dictionary<ushort, List<StateScope>>();
        static readonly Dictionary<ushort, List<StateScope>> controlledStates = new Dictionary<ushort, List<StateScope>>();
        static readonly Dictionary<ushort, List<CountryScope>> neighbours = new Dictionary<ushort, List<CountryScope>>();
        static readonly List<CountryScope> existing = new List<CountryScope>();    // countries owning a province, by id
        static readonly List<StateScope> noStates = new List<StateScope>();
        static readonly List<CountryScope> noCountries = new List<CountryScope>();
        static int ownedAt = -1, controlledAt = -1;
        // the owner and controller of every province at the last refresh (RefreshStates diffs against them), and how
        // many state provinces each country owns (it exists while it owns one)
        static ushort[] lastOwner, lastCtrl;
        static readonly Dictionary<ushort, int> ownedProvinces = new Dictionary<ushort, int>();
        static readonly SortedSet<int> touchedStates = new SortedSet<int>();
        static readonly Dictionary<ushort, int> tally = new Dictionary<ushort, int>();
        static bool neighboursFresh;

        // random picks of one effect run: seeded by RunEffect, so every machine picks the same
        static uint randomSeed;
        static uint randomCalls;

        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.SubsystemRegistration)]
        static void Reset()
        {
            Engine?.Dispose();
            Engine = null;
            IsReady = false;
            gameState = null;
            countryType = stateType = characterType = null;
            characters.Clear();
            countries.Clear(); countriesByTag.Clear(); states.Clear(); flags.Clear(); globalFlags.Clear();
            variables.Clear(); tempVariables.Clear();
            arrays.Clear(); startStates = null; stateNeighbours = null;
            homeArea.Clear(); homeAreaAt = -1;
            demilitarized.Clear(); demilitarizedLoaded = false; DemilitarizedVersion++;
            noCountry = null;
            noState = null;
            allStates = null;
            stateOwner.Clear(); stateController.Clear(); ownedStates.Clear(); controlledStates.Clear();
            neighbours.Clear(); existing.Clear();
            ownedAt = controlledAt = -1;
            lastOwner = lastCtrl = null; ownedProvinces.Clear(); touchedStates.Clear();
            neighboursFresh = false;
            randomSeed = randomCalls = 0;
            restoredControllers = null;
        }

        /// <summary>Make the engine, the scopes and the bindings. Needs the countries, the regions and the state data.</summary>
        public static bool Initialize(GameState state)
        {
            if (IsReady) return true;
            if (state == null || !Hoi4Regions.Available || !Hoi4StateData.Available) return false;
            Hoi4.Modifiers.Hoi4Politics.Initialize(state);   // has_government and the popularity triggers read it
            Reset();
            gameState = state;
            Engine = new ScriptEngine(stubMissingGlobals: true, logChannel: Channel);
            // HOI4's scripts use far more than the game has: each missing name goes to the recording's notes
            // (script / missing), not to the log
            Engine.LogMissing = false;
            Engine.MissingMember += (type, member) =>
                Core.Recording.SessionRecorder.Note("script", "missing", 0, 0, 0, 0, type == null ? member : $"{type}:{member}");
            countryType = Engine.DefineType("country");
            stateType = Engine.DefineType("state");
            characterType = Engine.DefineType("character");
            characters.Clear();

            noCountry = new CountryScope(countryType, 0, "");
            noState = new StateScope(stateType, -1);
            var ids = state.Countries.GetAllCountryIds(Core.Systems.TempMemory.Allocator);
            foreach (ushort id in ids)
            {
                string tag = state.Countries.GetCountryTag(id);
                if (id == 0 || string.IsNullOrEmpty(tag)) continue;
                var scope = new CountryScope(countryType, id, tag);
                countries[id] = scope;
                countriesByTag[tag] = scope;
            }
            ids.Dispose();
            foreach (int id in Hoi4Regions.States) states[id] = new StateScope(stateType, id);

            Engine.SetFunction("country", (ref ScriptCall call) => call.Return(Country(call.String(0))));
            Engine.SetFunction("state", (ref ScriptCall call) => call.Return(StateOrNone((int)call.Number(0, -1))));
            Engine.SetFunction("character", (ref ScriptCall call) => call.Return(Character(call.String(0))));
            // FROM.FROM (sender(2)) and further: the chain of senders the running hook or effect was given; the "no
            // country" object when there is none, so every question about it is false
            Engine.SetFunction("sender", (ref ScriptCall call) =>
            {
                int n = (int)call.Number(0, 2);
                object s = n == 2 ? FromFrom : null;
                if (s is CountryScope cs) call.Return(cs);
                else if (s is StateScope ss) call.Return(ss);
                else call.Return(noCountry);
            });
            Engine.SetFunction("date", (ref ScriptCall call) =>
            {
                var now = gameState.Time.GetCurrentGameTime();
                call.Return(Compare(call.String(0), now.Year * 10000 + now.Month * 100 + now.Day, DateNumber(call.String(1))));
            });
            Engine.SetFunction("has_dlc", (ref ScriptCall call) => call.Return(Hoi4.Hoi4Dlc.Owned(call.String(0)))); // as in the converter (Hoi4Dlc)
            Engine.SetFunction("is_historical_focus_on", (ref ScriptCall call) => call.Return(Hoi4.Rules.Hoi4GameRules.IsHistoricalFocusOn == call.Bool(0))); // the historical_focus rule; (false): off
            Engine.SetFunction("random_amount", (ref ScriptCall call) => RandomAmount(ref call));
            Engine.SetFunction("random_state", (ref ScriptCall call) => call.Return(Pick(ref call, AllStates(), call.Function(0))));
            // every country that exists and every state: the lists every_country / every_state loop over, and
            // their any_ / all_ / random_ forms
            Engine.SetFunction("countries", (ref ScriptCall call) => call.ReturnList(Existing()));
            Engine.SetFunction("states", (ref ScriptCall call) => call.ReturnList(AllStates()));
            Engine.SetFunction("any_country", (ref ScriptCall call) => call.Return(Any(ref call, Existing(), call.Function(0))));
            Engine.SetFunction("all_country", (ref ScriptCall call) => call.Return(Any(ref call, Existing(), call.Function(0), all: true)));
            Engine.SetFunction("random_country", (ref ScriptCall call) => call.Return(Pick(ref call, Existing(), call.Function(0))));
            Engine.SetFunction("any_state", (ref ScriptCall call) => call.Return(Any(ref call, AllStates(), call.Function(0))));
            Engine.SetFunction("all_state", (ref ScriptCall call) => call.Return(Any(ref call, AllStates(), call.Function(0), all: true)));
            Engine.SetFunction("country_exists", (ref ScriptCall call) => call.Return(Exists(CountryArg(ref call, 0).Id)));
            // world tension: threat(">", 0.5) compares the share 0..1; add_threat and add_named_threat add percent
            // points caused by nobody in particular (a country's own add_threat is in Hoi4Script.Country.cs)
            Engine.SetFunction("threat", (ref ScriptCall call) => call.Return(Compare(ref call, 0, Hoi4.War.Hoi4WorldTension.Share.ToDouble())));
            // the game starts on 1 January 1936, always
            Engine.SetFunction("has_start_date", (ref ScriptCall call) => call.Return(Compare(call.String(0), StartDate, DateNumber(call.String(1)))));
            // each game rule's option in force (Hoi4GameRules: its default unless chosen)
            Engine.SetFunction("has_game_rule", (ref ScriptCall call) =>
                call.Return(Hoi4.Rules.Hoi4GameRules.Has(call.String(0), call.String(1))));
            Engine.SetFunction("has_global_flag", (ref ScriptCall call) =>
            {
                call.Return(HasFlag(globalFlags, ref call, 0));
            });
            Engine.SetFunction("set_global_flag", (ref ScriptCall call) =>
            {
                if (!Silent) SetFlag(globalFlags, ref call, 0);
            });
            // modify_global_flag { flag, value }: adds to its value (sets it when it isn't)
            Engine.SetFunction("modify_global_flag", (ref ScriptCall call) =>
            {
                if (Silent) return;
                var t = call.Table(0);
                string flag = t.String("flag");
                if (flag == null) return;
                int add = (int)t.Number("value");
                if (globalFlags.TryLive(flag, out var f)) { f.Value += add; globalFlags[flag] = f; }
                else globalFlags[flag] = new Flag { Value = add, Set = gameState.Time.CurrentTick };
            });
            Engine.SetFunction("clear_global_flag", (ref ScriptCall call) => { if (!Silent && call.String(0) != null) globalFlags.Remove(call.String(0)); });
            DescribeBindings();
            RandomBindings();   // random_effect, random_list
            countryIterators.Clear();
            CountryBindings(countryType);
            CivilWarBindings(countryType);
            DiplomacyBindings(countryType);
            DynamicModifierBindings(countryType);
            StateDynamicBindings(stateType);
            CharacterBindings(countryType, characterType);
            UnitBindings(countryType, stateType);
            EconomyBindings(countryType, stateType);
            ResourceBindings(countryType, stateType);
            WorldBindings(countryType, stateType);   // armies, the map, the triggers the events and decisions ask
            ArrayBindings(countryType, stateType);
            MiscBindings(countryType, stateType);
            NameBindings(countryType, stateType);
            DoctrineBindings(countryType);
            StateBindings(stateType);
            variables.Clear(); tempVariables.Clear(); arrays.Clear();
            VariableBindings(countryType);
            VariableBindings(stateType);
            if (!Engine.Run(Prelude, "prelude.lua"))
                ArchonLogger.LogError($"Hoi4Script: the prelude failed: {Engine.LastError}", Channel);
            LoadScripted();     // after the built-ins: a scripted effect or trigger never hides one
            LoadAliases();      // tag aliases (SPA, SPD, VIC...): resolved when a script names one
            LoadIdeaScripts();  // the ideas' on_add and on_remove
            IsReady = true;
            CaptureStartStates();   // owned_states_at_game_start
            RegisterSave();         // the section "script" (Hoi4Script.Save.cs)
            ArchonLogger.Log($"Hoi4Script: {countries.Count} countries, {states.Count} states, "
                             + $"{countryType.MethodNames.Count} country and {stateType.MethodNames.Count} state methods", Channel);
            return true;
        }

        // ---- scopes --------------------------------------------------------------------------------------

        /// <summary>The country's object (the "no country" object for an id the game doesn't have: never null).</summary>
        public static CountryScope Country(ushort id) => countries.TryGetValue(id, out var c) ? c : noCountry;

        /// <summary>A tag's country: its own, else the one a tag alias names now (SPA: Nationalist Spain), else the
        /// "no country" object.</summary>
        public static CountryScope Country(string tag) =>
            tag == null ? noCountry : countriesByTag.TryGetValue(tag, out var c) ? c : Alias(tag);

        /// <summary>Whether the country has the flag (has_country_flag), for checks in C# (Hoi4ScriptGate).</summary>
        public static bool HasFlag(ushort country, string flag) =>
            flag != null && flags.TryGetValue(country, out var set) && set.Live(flag);

        /// <summary>The state's object, null for an id that is no state.</summary>
        public static StateScope State(int id) => states.TryGetValue(id, out var s) ? s : null;

        /// <summary>For scripts: the state's object, or the "no state" object (every question about it is false), so
        /// a script naming a state the map lacks goes on.</summary>
        static StateScope StateOrNone(int id) => states.TryGetValue(id, out var s) ? s : noState;

        // ---- calling -------------------------------------------------------------------------------------

        /// <summary>A trigger function for a country. A function that isn't there holds; one that fails doesn't.</summary>
        public static bool Test(ScriptFunctionRef trigger, ushort country)
        {
            if (!trigger.IsValid) return true;
            FreshTempVariables();
            return IsReady && Engine.CallBool(trigger, Country(country), onError: false);
        }

        /// <summary>A trigger function that must hold for certain: false when it is not there, when it fails, and
        /// when it called anything the game lacks (a missing trigger answers false, so `not` or none(...) around
        /// it would say yes about something the game cannot tell). For triggers whose yes does something (bypass).</summary>
        public static bool TestSure(ScriptFunctionRef trigger, ushort country)
        {
            if (!trigger.IsValid || !IsReady) return false;
            FreshTempVariables();
            long before = Engine.MissingCalls;
            return Engine.CallBool(trigger, Country(country), onError: false) && Engine.MissingCalls == before;
        }

        /// <summary>A function returning a number for a country (an AI weight).</summary>
        public static double Number(ScriptFunctionRef function, ushort country, double onError = 0)
        {
            if (!IsReady || !function.IsValid) return onError;
            FreshTempVariables();
            return Engine.CallNumber(function, Country(country), onError);
        }

        /// <summary>Run an effect function for a country. From the simulation only (a command, the daily tick):
        /// it changes game state. seed makes its random picks the same on every machine (and different between
        /// effects): pass something that names this run, like the focus's index.</summary>
        public static bool RunEffect(ScriptFunctionRef effect, ushort country, int seed) => RunEffect(effect, country, 0, seed);

        /// <summary>RunEffect for a script of two scopes, function(c, from): an event's, from being the country that
        /// sent it (0: none, the "no country" object).</summary>
        public static bool RunEffect(ScriptFunctionRef effect, ushort country, ushort from, int seed)
        {
            if (!effect.IsValid) return true;
            if (!IsReady) return false;
            randomSeed = (uint)(gameState.Time.CurrentTick * 2654435761UL) ^ (uint)(country * 7919 + seed * 31 + 1);
            randomCalls = 0;
            FreshTempVariables();
            ushort keepRoot = EffectRoot;
            EffectRoot = country;
            try { return Engine.Call(effect, Country(country), Country(from), out _); }
            finally { EffectRoot = keepRoot; }
        }

        /// <summary>FROM.FROM of the scripts running now (sender(2)): a CountryScope or StateScope, null for none. Set
        /// by who runs them (Hoi4OnActions.Fire: on_state_control_changed's state).</summary>
        public static object FromFrom { get; set; }

        /// <summary>The country whose effect is running (its ROOT; 0 outside RunEffect): the sender (FROM) of the
        /// events it fires.</summary>
        public static ushort EffectRoot { get; private set; }

        /// <summary>Test for a script of two scopes (an event's trigger: function(c, from)).</summary>
        public static bool Test(ScriptFunctionRef trigger, ushort country, ushort from)
        {
            if (!trigger.IsValid) return true;
            FreshTempVariables();
            return IsReady && Engine.Call(trigger, Country(country), Country(from), out var r) && r.Truthy;
        }

        /// <summary>TestSure for a script of two scopes (a decision's cancel trigger: function(c, from)).</summary>
        public static bool TestSure(ScriptFunctionRef trigger, ushort country, ushort from)
        {
            if (!trigger.IsValid || !IsReady) return false;
            long before = Engine.MissingCalls;
            return Test(trigger, country, from) && Engine.MissingCalls == before;
        }

        /// <summary>The countries that exist (own a state), by id.</summary>
        public static IEnumerable<ushort> ExistingCountries()
        {
            foreach (var c in Existing()) yield return c.Id;
        }

        /// <summary>Number for a script of two scopes (an event option's AI weight).</summary>
        public static double Number(ScriptFunctionRef function, ushort country, ushort from, double onError)
        {
            if (!IsReady || !function.IsValid) return onError;
            FreshTempVariables();
            return Engine.Call(function, Country(country), Country(from), out var r) && r.TryNumber(out double n) ? n : onError;
        }

        /// <summary>A deterministic random number in [0, n) for the simulation, from a seed that names the use.</summary>
        public static int Random(uint seed, int n) => n <= 1 ? 0 : new DeterministicRandom(seed * 2654435761u + 1u).NextInt(n);

        // ---- helpers for the bindings ----------------------------------------------------------------------

        /// <summary>have (op) value: the operator is one of &lt; &gt; &lt;= &gt;= != and anything else means equal.</summary>
        static bool Compare(string op, double have, double value)
        {
            switch (op)
            {
                case "<": return have < value;
                case ">": return have > value;
                case "<=": return have <= value;
                case ">=": return have >= value;
                case "!=": return have != value;
                default: return have == value;
            }
        }

        /// <summary>A number trigger's arguments from index at: (operator, value), or a bare value (equal).</summary>
        static bool Compare(ref ScriptCall call, int at, double have)
        {
            string op = call.String(at);
            return op != null ? Compare(op, have, call.Number(at + 1)) : Compare("=", have, call.Number(at));
        }

        /// <summary>"1939.1.1" as 19390101 (0 when it is no date).</summary>
        static int DateNumber(string date)
        {
            if (date == null) return 0;
            var parts = date.Split('.');
            if (parts.Length < 3 || !int.TryParse(parts[0], out int y) || !int.TryParse(parts[1], out int m) || !int.TryParse(parts[2], out int d)) return 0;
            return y * 10000 + m * 100 + d;
        }

        /// <summary>A country argument: a country object or a tag. The "no country" object when it is neither.</summary>
        static CountryScope CountryArg(ref ScriptCall call, int index)
        {
            var value = call[index];
            if (value.Kind == ScriptValueKind.Object) return value.Object<CountryScope>() ?? noCountry;
            return Country(value.String);
        }

        /// <summary>Whether any (or, with all, every) item passes the script's filter function.</summary>
        static bool Any<T>(ref ScriptCall call, List<T> items, ScriptFunctionRef filter, bool all = false) where T : ScriptObject
        {
            foreach (var item in items)
            {
                bool pass = !filter.IsValid || call.Engine.CallBool(filter, item);
                if (pass != all) return pass;
            }
            return all;
        }

        /// <summary>One of the items passing the script's filter function, picked by the effect run's random
        /// sequence (RunEffect); null when none passes.</summary>
        static T Pick<T>(ref ScriptCall call, List<T> items, ScriptFunctionRef filter) where T : ScriptObject
        {
            var passing = new List<T>();
            foreach (var item in items)
                if (!filter.IsValid || call.Engine.CallBool(filter, item)) passing.Add(item);
            if (passing.Count == 0) return null;
            var rng = new DeterministicRandom(randomSeed + (++randomCalls) * 40503u + 1u);
            return passing[rng.NextInt(passing.Count)];
        }

        /// <summary>random_amount(n, list, filter): n of the list's objects passing the filter (all of them when
        /// fewer pass), picked by the effect run's random sequence and kept in the list's order (HOI4's
        /// random_select_amount in an every_ loop).</summary>
        static void RandomAmount(ref ScriptCall call)
        {
            int n = (int)call.Number(0);
            var list = call.Table(1);
            var filter = call.Function(2);
            var passing = new List<ScriptObject>();
            for (int i = 1; i <= list.Length; i++)
            {
                var item = list[i].Object<ScriptObject>();
                if (item != null && (!filter.IsValid || call.Engine.CallBool(filter, item))) passing.Add(item);
            }
            var rng = new DeterministicRandom(randomSeed + (++randomCalls) * 40503u + 1u);
            while (passing.Count > n && passing.Count > 0) passing.RemoveAt(rng.NextInt(passing.Count));
            call.ReturnList(passing);
        }

        /// <summary>A country's script state as text, for the debug bridge: flags, variables, dynamic modifiers.</summary>
        public static string ScriptStateText(ushort country)
        {
            var sb = new System.Text.StringBuilder();
            var flags = Flags(country).LiveNames();
            sb.Append("flags: ").Append(flags.Count == 0 ? "-" : string.Join(", ", flags)).Append('\n');
            var dyn = dynamicModifiers.TryGetValue(country, out var set) ? new List<string>(set) : new List<string>();
            dyn.Sort(System.StringComparer.Ordinal);
            sb.Append("dynamic modifiers: ").Append(dyn.Count == 0 ? "-" : string.Join(", ", dyn)).Append('\n');
            sb.Append("variables:");
            if (variables.TryGetValue((1L << 32) | country, out var vars) && vars.Count > 0)
            {
                var names = new List<string>(vars.Keys);
                names.Sort(System.StringComparer.Ordinal);
                foreach (string n in names) sb.Append("\n  ").Append(n).Append(" = ").Append(vars[n].ToDouble().ToString("0.####", System.Globalization.CultureInfo.InvariantCulture));
            }
            else sb.Append(" -");
            return sb.ToString();
        }

        static FlagSet Flags(ushort country)
        {
            if (!flags.TryGetValue(country, out var set)) flags[country] = set = new FlagSet();
            return set;
        }

        // ---- states' owners and controllers ----------------------------------------------------------------

        /// <summary>
        /// Who owns and controls each state (most of its provinces), each country's states (sorted by state id) and
        /// the countries that exist (own a state province), brought up to date when ownership or control changed.
        /// The first time builds everything; after that only the states with a province that changed hands are
        /// worked out again (a war changes a few provinces an hour; rebuilding all states every hour cost the
        /// first caller of the hour, often the decision AI, a few milliseconds).
        /// </summary>
        static void RefreshStates()
        {
            var provinces = gameState.Provinces;
            if (ownedAt == provinces.OwnershipVersion && controlledAt == provinces.ControlVersion) return;
            ownedAt = provinces.OwnershipVersion;
            controlledAt = provinces.ControlVersion;
            neighboursFresh = false;
            Hoi4.Units.Hoi4Occupation.Snapshot(gameState, 0, out var ctrl, out var owner);
            bool full = lastOwner == null || lastOwner.Length != owner.Length || lastCtrl.Length != ctrl.Length;
            if (full)
            {
                stateOwner.Clear(); stateController.Clear(); ownedStates.Clear(); controlledStates.Clear(); ownedProvinces.Clear();
                lastOwner = new ushort[owner.Length];
                lastCtrl = new ushort[ctrl.Length];
                foreach (int state in Hoi4Regions.States)      // in id order: the lists below are sorted by state
                {
                    var provs = Hoi4Regions.ProvincesOf(state);
                    var scope = states[state];
                    ushort o = Most(provs, owner), c = Most(provs, ctrl);
                    if (o != 0) { stateOwner[state] = o; ListOf(ownedStates, o).Add(scope); }
                    if (c != 0) { stateController[state] = c; ListOf(controlledStates, c).Add(scope); }
                    foreach (ushort p in provs) if (p < owner.Length && owner[p] != 0) Count(owner[p], 1);
                }
                System.Array.Copy(owner, lastOwner, owner.Length);
                System.Array.Copy(ctrl, lastCtrl, ctrl.Length);
                RebuildExisting();
                QueueRestoredControlChanges();   // after a load: the states that changed hands just before the save
                return;
            }
            // the provinces that changed hands, and their states
            touchedStates.Clear();
            bool existsChanged = false;
            for (int p = 0; p < owner.Length; p++)
            {
                ushort o = owner[p], c = p < ctrl.Length ? ctrl[p] : (ushort)0;
                if (o == lastOwner[p] && c == lastCtrl[p]) continue;
                int state = Hoi4Regions.State((ushort)p);
                if (state >= 0 && states.ContainsKey(state))
                {
                    touchedStates.Add(state);
                    if (o != lastOwner[p])
                    {
                        if (lastOwner[p] != 0) existsChanged |= Count(lastOwner[p], -1) == 0;
                        if (o != 0) existsChanged |= Count(o, 1) == 1;
                    }
                }
                lastOwner[p] = o;
                lastCtrl[p] = c;
            }
            foreach (int state in touchedStates)
            {
                var provs = Hoi4Regions.ProvincesOf(state);
                var scope = states[state];
                Move(stateOwner, ownedStates, state, scope, Most(provs, owner));
                Move(stateController, controlledStates, state, scope, Most(provs, ctrl));
            }
            if (existsChanged) RebuildExisting();
        }

        /// <summary>Hoi4OnActions, hourly: bring the states' owners and controllers up to date, queueing
        /// on_state_control_changed (ROOT the new controller, FROM the old, FROM.FROM the state) for each state whose
        /// controller changed.</summary>
        public static void NoticeStateChanges()
        {
            if (gameState != null) RefreshStates();
        }

        // a state's owner or controller changes: out of the old one's list, into the new one's (kept sorted by id)
        static void Move(Dictionary<int, ushort> holder, Dictionary<ushort, List<StateScope>> lists, int state, StateScope scope, ushort now)
        {
            holder.TryGetValue(state, out ushort before);
            if (before == now) return;
            if (holder == stateController && before != 0 && now != 0)
                Hoi4.Events.Hoi4OnActions.Queue("on_state_control_changed", now, before, scope);
            if (before != 0 && lists.TryGetValue(before, out var old))
            {
                int i = IndexOf(old, state);
                if (i >= 0) old.RemoveAt(i);
            }
            if (now == 0) { holder.Remove(state); return; }
            holder[state] = now;
            var list = ListOf(lists, now);
            int at = IndexOf(list, state);
            if (at < 0) list.Insert(~at, scope);
        }

        // binary search by state id: the index, or the complement of where it goes
        static int IndexOf(List<StateScope> list, int state)
        {
            int lo = 0, hi = list.Count - 1;
            while (lo <= hi)
            {
                int mid = (lo + hi) >> 1;
                int id = list[mid].Id;
                if (id == state) return mid;
                if (id < state) lo = mid + 1; else hi = mid - 1;
            }
            return ~lo;
        }

        static int Count(ushort country, int delta)
        {
            ownedProvinces.TryGetValue(country, out int n);
            n += delta;
            if (n <= 0) ownedProvinces.Remove(country); else ownedProvinces[country] = n;
            return n;
        }

        static void RebuildExisting()
        {
            existing.Clear();
            var ids = new List<ushort>(ownedProvinces.Keys);
            ids.Sort();
            foreach (ushort c in ids) if (countries.TryGetValue(c, out var scope)) existing.Add(scope);
        }

        static ushort Most(IReadOnlyList<ushort> provs, ushort[] of)
        {
            tally.Clear();
            foreach (ushort p in provs)
            {
                if (p >= of.Length || of[p] == 0) continue;
                tally.TryGetValue(of[p], out int n);
                tally[of[p]] = n + 1;
            }
            ushort best = 0;
            int most = 0;
            foreach (var kv in tally)
                if (kv.Value > most || (kv.Value == most && kv.Key < best)) { best = kv.Key; most = kv.Value; }
            return best;
        }

        static List<T> ListOf<T>(Dictionary<ushort, List<T>> lists, ushort country)
        {
            if (!lists.TryGetValue(country, out var list)) lists[country] = list = new List<T>();
            return list;
        }

        public static ushort StateOwner(int state) { RefreshStates(); return stateOwner.TryGetValue(state, out ushort c) ? c : (ushort)0; }

        public static ushort StateController(int state) { RefreshStates(); return stateController.TryGetValue(state, out ushort c) ? c : (ushort)0; }

        static List<StateScope> OwnedStates(ushort country) { RefreshStates(); return ownedStates.TryGetValue(country, out var l) ? l : noStates; }

        static List<StateScope> ControlledStates(ushort country) { RefreshStates(); return controlledStates.TryGetValue(country, out var l) ? l : noStates; }

        // per country the provinces joined to its capital by land it owns, as of homeAreaAt (ownership version)
        static readonly Dictionary<ushort, HashSet<ushort>> homeArea = new Dictionary<ushort, HashSet<ushort>>();
        static int homeAreaAt = -1;

        /// <summary>Whether the state is in the country's home area: one of its provinces is joined to the country's
        /// capital by land the country owns (HOI4's is_in_home_area, without its continent rule).</summary>
        static bool InHomeArea(ushort country, int state)
        {
            if (country == 0) return false;
            if (homeAreaAt != gameState.Provinces.OwnershipVersion) { homeArea.Clear(); homeAreaAt = gameState.Provinces.OwnershipVersion; }
            if (!homeArea.TryGetValue(country, out var area))
            {
                homeArea[country] = area = new HashSet<ushort>();
                ushort capital = Hoi4.Map.Hoi4Capitals.Of(Country(country).Tag);
                Hoi4.Units.Hoi4Occupation.Snapshot(gameState, 0, out _, out var owner);
                gameState.Adjacencies.GetCompactGraph(out int[] offsets, out ushort[] links);
                if (capital != 0 && capital < owner.Length && owner[capital] == country)
                {
                    var queue = new Queue<ushort>();
                    area.Add(capital);
                    queue.Enqueue(capital);
                    while (queue.Count > 0)
                    {
                        ushort p = queue.Dequeue();
                        if (p + 1 >= offsets.Length) continue;
                        for (int i = offsets[p]; i < offsets[p + 1]; i++)
                        {
                            ushort q = links[i];
                            if (q < owner.Length && owner[q] == country && !Hoi4Regions.IsWater(q) && area.Add(q)) queue.Enqueue(q);
                        }
                    }
                }
            }
            foreach (ushort p in Hoi4Regions.ProvincesOf(state)) if (area.Contains(p)) return true;
            return false;
        }

        /// <summary>Whether the country controls every province of the state.</summary>
        static bool FullyControls(ushort country, int state)
        {
            var provs = Hoi4Regions.ProvincesOf(state);
            if (country == 0 || provs.Count == 0) return false;
            Hoi4.Units.Hoi4Occupation.Snapshot(gameState, 0, out var ctrl, out _);
            foreach (ushort p in provs) if (p >= ctrl.Length || ctrl[p] != country) return false;
            return true;
        }

        /// <summary>A state argument: a state object or a state id; -1 when it is neither.</summary>
        static int StateArg(ref ScriptCall call, int index)
        {
            var value = call[index];
            if (value.Kind == ScriptValueKind.Object) return value.Object<StateScope>()?.Id ?? -1;
            return (int)value.Number(-1);
        }

        static List<StateScope> allStates;

        /// <summary>Every state, by id.</summary>
        static List<StateScope> AllStates()
        {
            if (allStates == null || allStates.Count != states.Count)
            {
                allStates = new List<StateScope>(states.Count);
                foreach (int id in Hoi4Regions.States) allStates.Add(states[id]);
            }
            return allStates;
        }

        /// <summary>Whether the country owns a state (most of one's provinces).</summary>
        public static bool Exists(ushort country) => OwnedStates(country).Count > 0;

        /// <summary>Countries owning a province, by id.</summary>
        static List<CountryScope> Existing() { RefreshStates(); return existing; }

        /// <summary>Countries owning a province next to one of the country's (land or sea link), by id.</summary>
        static List<CountryScope> Neighbours(ushort country)
        {
            RefreshStates();
            if (!neighboursFresh)
            {
                neighboursFresh = true;
                neighbours.Clear();
                Hoi4.Units.Hoi4Occupation.Snapshot(gameState, 0, out _, out var owner);
                gameState.Adjacencies.GetCompactGraph(out int[] offsets, out ushort[] links);
                var pairs = new SortedSet<(ushort, ushort)>();
                for (int p = 0; p + 1 < offsets.Length && p < owner.Length; p++)
                {
                    ushort a = owner[p];
                    if (a == 0) continue;
                    for (int i = offsets[p]; i < offsets[p + 1]; i++)
                    {
                        ushort q = links[i];
                        ushort b = q < owner.Length ? owner[q] : (ushort)0;
                        if (b != 0 && b != a) pairs.Add((a, b));
                    }
                }
                foreach (var (a, b) in pairs)
                    if (countries.TryGetValue(b, out var scope)) ListOf(neighbours, a).Add(scope);
            }
            return neighbours.TryGetValue(country, out var l) ? l : noCountries;
        }
    }
}
