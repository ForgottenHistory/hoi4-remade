using System.Collections.Generic;
using Scripting;
using FP = Core.Data.FixedPoint64;

namespace Hoi4.Scripts
{
    /// <summary>
    /// GAME: dynamic modifiers on states (add_dynamic_modifier { modifier, scope, days } on a state; has_ and
    /// remove_dynamic_modifier). Each one's keys read the variables of its scope (the country named by scope = GER,
    /// else the state's own) and it lapses after its days. Systems ask StateModifier(state, key) for the sum of a key
    /// over the state's modifiers: construction speed in the state (state_production_speed_buildings_factor and
    /// state_production_speed_[building]_factor, Hoi4Construction), its resources (state_resources_factor), shared
    /// building slots (local_building_slots, local_building_slots_factor, Hoi4Buildings) and supply (local_supplies,
    /// Hoi4Supply). Not yet: the keys of systems the game lacks (resistance, compliance, local manpower) and combat in
    /// the state.
    /// </summary>
    public static partial class Hoi4Script
    {
        sealed class StateDynamic
        {
            public string Name;
            public ushort Scope;    // whose variables the keys read: a country, 0 for the state's own
            public ulong Expires;   // game tick it lapses, 0: never
        }

        static readonly Dictionary<int, List<StateDynamic>> stateDynamics = new Dictionary<int, List<StateDynamic>>();
        // per state: the keys' sums, the variable version they were summed at and the first expiry among them
        static readonly Dictionary<int, (Dictionary<string, FP> sums, int version, ulong expires)> stateDynamicSums =
            new Dictionary<int, (Dictionary<string, FP>, int, ulong)>();
        static int variableVersion;   // bumped on every variable change: state sums may read any of them

        /// <summary>Bumped whenever a state gains or loses a dynamic modifier, or one lapses (systems that cache per
        /// state redo).</summary>
        public static int StateModifierVersion
        {
            get
            {
                if (nextExpiry != 0 && Now >= nextExpiry) { stateModifierVersion++; nextExpiry = NextExpiry(); }
                return stateModifierVersion;
            }
        }
        static int stateModifierVersion;
        static ulong nextExpiry;   // the first tick a state's modifier lapses after now (0: none)

        static ulong NextExpiry()
        {
            ulong now = Now, first = 0;
            foreach (var list in stateDynamics.Values)
                foreach (var d in list)
                    if (d.Expires > now && (first == 0 || d.Expires < first)) first = d.Expires;
            return first;
        }

        static ulong Now => global::Engine.ArchonEngine.Instance?.GameState?.Time?.CurrentTick ?? 0;

        /// <summary>Whether the state has the dynamic modifier now.</summary>
        public static bool StateHasDynamicModifier(int state, string name)
        {
            if (name == null || !stateDynamics.TryGetValue(state, out var list)) return false;
            ulong now = Now;
            foreach (var d in list) if (d.Name == name && (d.Expires == 0 || d.Expires > now)) return true;
            return false;
        }

        /// <summary>The state's dynamic modifiers in the order it gained them (those lapsed left out).</summary>
        public static List<string> StateDynamicModifiers(int state)
        {
            var names = new List<string>();
            if (!stateDynamics.TryGetValue(state, out var list)) return names;
            ulong now = Now;
            foreach (var d in list) if (d.Expires == 0 || d.Expires > now) names.Add(d.Name);
            return names;
        }

        /// <summary>The sum of a key over the state's dynamic modifiers (0 when none has it).</summary>
        public static FP StateModifier(int state, string key)
        {
            if (key == null || !stateDynamics.TryGetValue(state, out var list) || list.Count == 0) return FP.Zero;
            ulong now = Now;
            if (!stateDynamicSums.TryGetValue(state, out var cached) || cached.version != variableVersion
                || (cached.expires != 0 && now >= cached.expires))
            {
                var sums = new Dictionary<string, FP>();
                ulong first = 0;
                var defs = DynamicDefs();
                foreach (var d in list)
                {
                    if (d.Expires != 0 && d.Expires <= now) continue;
                    if (d.Expires != 0 && (first == 0 || d.Expires < first)) first = d.Expires;
                    if (!defs.TryGetValue(d.Name, out var def)) continue;
                    long scope = d.Scope != 0 ? (1L << 32) | d.Scope : (2L << 32) | (uint)state;
                    foreach (var (k, number, variable) in def.Values)
                        sums[k] = (sums.TryGetValue(k, out var v) ? v : FP.Zero)
                                  + (variable != null ? Get(scope, variable) : FP.FromDouble(number));
                }
                cached = (sums, variableVersion, first);
                stateDynamicSums[state] = cached;
            }
            return cached.sums.TryGetValue(key, out var sum) ? sum : FP.Zero;
        }

        static void AddStateDynamic(int state, string name, ushort scope, int days)
        {
            if (state <= 0 || name == null) return;
            if (!stateDynamics.TryGetValue(state, out var list)) stateDynamics[state] = list = new List<StateDynamic>();
            ulong expires = days > 0 ? Now + (ulong)days * 24 : 0;
            var had = list.Find(d => d.Name == name);
            if (had != null) { had.Scope = scope; had.Expires = expires; }   // added again: its scope and days anew
            else list.Add(new StateDynamic { Name = name, Scope = scope, Expires = expires });
            Core.Recording.SessionRecorder.Note("script", "state_modifier", scope, 0, 0, 0,
                $"{state} gains {name}" + (days > 0 ? $" for {days} days" : ""));
            StateDynamicChanged(state);
        }

        static void RemoveStateDynamic(int state, string name)
        {
            if (stateDynamics.TryGetValue(state, out var list) && list.RemoveAll(d => d.Name == name) > 0) StateDynamicChanged(state);
        }

        static void StateDynamicChanged(int state)
        {
            stateDynamicSums.Remove(state);
            stateModifierVersion++;
            nextExpiry = NextExpiry();
        }

        static void StateDynamicBindings(ScriptType state)
        {
            stateDynamics.Clear();
            stateDynamicSums.Clear();
            nextExpiry = 0;
            state.SetMethod("has_dynamic_modifier", (ref ScriptCall call) =>
                call.Return(StateHasDynamicModifier(call.Self<StateScope>().Id, ModifierName(ref call))));
            state.SetMethod("add_dynamic_modifier", (ref ScriptCall call) =>
            {
                if (Silent) return;
                var t = call.Table(1);
                ushort scope = 0;
                int days = 0;
                if (t.IsValid)
                {
                    var s = t["scope"];
                    if (!s.IsNil) scope = (s.Kind == ScriptValueKind.Object ? s.Object<CountryScope>() : Country(s.String))?.Id ?? 0;
                    if (!t["days"].IsNil) days = Value(call.Self<StateScope>(), t["days"]).ToInt();
                }
                AddStateDynamic(call.Self<StateScope>().Id, ModifierName(ref call), scope, days);
            });
            state.SetMethod("remove_dynamic_modifier", (ref ScriptCall call) =>
            {
                if (Silent) return;
                RemoveStateDynamic(call.Self<StateScope>().Id, ModifierName(ref call));
            });
        }
    }
}
