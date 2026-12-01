using System.Collections.Generic;
using Scripting;

namespace Hoi4.Scripts
{
    /// <summary>
    /// GAME: HOI4's script arrays. add_to_array / remove_from_array / clear_array change one, is_in_array asks it.
    /// An array name may carry its scope like a variable's (global.x, GER.x, ROOT.x: Resolve); its values are numbers,
    /// countries or states (a scope is kept as its variable key, so a country and a state of the same id differ).
    /// HOI4's built-in owned_states_at_game_start (RAJ.owned_states_at_game_start) is the states the country owned
    /// when the script world started.
    /// Event targets: save_event_target_as / save_global_event_target_as keep a scope under a name; event_target(name
    /// [, "state"]) gives it back in triggers and values (an empty country or state when never saved, so a check on it
    /// is simply false), saved_target(name) in effects (nil when never saved: the translator skips the effects then);
    /// has_event_target asks whether it is saved, clear_global_event_target forgets it. HOI4 keeps a plain event target only along the chain of events that saved it; here every target is
    /// kept until it is saved again or cleared (the names are unique to their chains, so it reads the same).
    /// Collections: any_ / all_ / every_ / random_collection_element { collection = "game:all_majors" }, over HOI4's
    /// game collections (game:all_majors, game:all_countries, game:all_states, game:scope); a named one
    /// (collection:x, common/collections) is reported missing and is empty.
    /// </summary>
    public static partial class Hoi4Script
    {
        // per scope key (as the variables), per array name, the values in order
        static readonly Dictionary<(long, string), List<double>> arrays = new Dictionary<(long, string), List<double>>();
        // owned_states_at_game_start: per country its states when the script world started
        static Dictionary<ushort, List<double>> startStates;

        static readonly Dictionary<string, ScriptObject> eventTargets = new Dictionary<string, ScriptObject>();

        static void ArrayBindings(ScriptType country, ScriptType state)
        {
            eventTargets.Clear();
            Engine.SetFunction("event_target", (ref ScriptCall call) =>
            {
                if (call.String(0) is string n && eventTargets.TryGetValue(n, out var o)) call.Return(o);
                else if (call.String(1) == "state") call.Return(noState);
                else call.Return(noCountry);
            });
            Engine.SetFunction("saved_target", (ref ScriptCall call) =>
            {
                if (call.String(0) is string n && eventTargets.TryGetValue(n, out var o)) call.Return(o);
            });
            Engine.SetFunction("clear_global_event_target", (ref ScriptCall call) =>
            {
                if (!Silent && call.String(0) is string n) eventTargets.Remove(n);
            });
            foreach (var t in new[] { country, state })
            {
                t.SetMethod("add_to_array", (ref ScriptCall call) =>
                {
                    if (Silent) return;
                    var a = ArrayOf(call.Self<ScriptObject>(), call.Table(1).String("array"), true);
                    if (a != null) a.Add(ArrayValue(call.Table(1)["value"]));
                });
                t.SetMethod("remove_from_array", (ref ScriptCall call) =>
                {
                    if (Silent) return;
                    var a = ArrayOf(call.Self<ScriptObject>(), call.Table(1).String("array"), false);
                    if (a == null) return;
                    var v = call.Table(1)["value"];
                    if (v.Kind == ScriptValueKind.Nil) { if (a.Count > 0) a.RemoveAt(a.Count - 1); }   // no value: the last
                    else a.Remove(ArrayValue(v));
                });
                t.SetMethod("clear_array", (ref ScriptCall call) =>
                {
                    if (Silent) return;
                    ArrayOf(call.Self<ScriptObject>(), call.String(1) ?? call.Table(1).String("array"), false)?.Clear();
                });
                t.SetMethod("save_event_target_as", (ref ScriptCall call) => SaveTarget(ref call));
                t.SetMethod("has_event_target", (ref ScriptCall call) =>
                    call.Return(call.String(1) is string n && eventTargets.ContainsKey(n)));
                t.SetMethod("save_global_event_target_as", (ref ScriptCall call) => SaveTarget(ref call));
                t.SetMethod("any_collection_element", (ref ScriptCall call) =>
                    call.Return(Any(ref call, Collection(ref call, 2), call.Function(1))));
                t.SetMethod("all_collection_element", (ref ScriptCall call) =>
                    call.Return(Any(ref call, Collection(ref call, 2), call.Function(1), all: true)));
                t.SetMethod("random_collection_element", (ref ScriptCall call) =>
                    call.Return(Pick(ref call, Collection(ref call, 2), call.Function(1))));
                t.SetMethod("collection_elements", (ref ScriptCall call) => call.ReturnList(Collection(ref call, 1)));
                t.SetMethod("is_in_array", (ref ScriptCall call) =>
                {
                    var a = ArrayOf(call.Self<ScriptObject>(), call.Table(1).String("array"), false);
                    call.Return(a != null && a.Contains(ArrayValue(call.Table(1)["value"])));
                });
            }
        }

        static void SaveTarget(ref ScriptCall call)
        {
            // listed nowhere in HOI4's tooltips, but saved in describe mode too: later lines may name the target
            string name = call.String(1);
            if (name != null) eventTargets[name] = call.Self<ScriptObject>();
        }

        /// <summary>The elements of the collection named in the options table at index (its collection field).</summary>
        static List<ScriptObject> Collection(ref ScriptCall call, int index)
        {
            var list = new List<ScriptObject>();
            string name = call.Table(index).String("collection");
            switch (name)
            {
                case "game:all_majors":
                    foreach (var c in Existing()) if (Hoi4.Diplomacy.Hoi4Diplomacy.IsMajor(c.Id)) list.Add(c);
                    break;
                case "game:all_countries":
                case "game:all_possible_countries":
                    foreach (var c in Existing()) list.Add(c);
                    break;
                case "game:all_states":
                    foreach (var s in AllStates()) list.Add(s);
                    break;
                case "game:scope":
                    list.Add(call.Self<ScriptObject>());
                    break;
                default:
                    Engine.ReportUnsupported("collection", name ?? "?");
                    break;
            }
            return list;
        }

        /// <summary>The array a name means (made when asked to), null when it doesn't exist.</summary>
        static List<double> ArrayOf(ScriptObject self, string name, bool make)
        {
            if (string.IsNullOrEmpty(name)) return null;
            var (key, bare) = Resolve(self, name);
            if (bare == "owned_states_at_game_start" && (key >> 32) == 1)
                return startStates != null && startStates.TryGetValue((ushort)(key & 0xffff), out var s) ? s : null;
            if (!arrays.TryGetValue((key, bare), out var list) && make) arrays[(key, bare)] = list = new List<double>();
            return list;
        }

        static double ArrayValue(ScriptValue v) =>
            v.Kind == ScriptValueKind.Object ? KeyOf(v.Object<ScriptObject>()) : v.Number();

        /// <summary>owned_states_at_game_start: every country's states now (called when the script world is ready).</summary>
        static void CaptureStartStates()
        {
            startStates = new Dictionary<ushort, List<double>>();
            foreach (ushort c in countries.Keys)
            {
                var list = new List<double>();
                foreach (var s in OwnedStates(c)) list.Add(KeyOf(s));
                if (list.Count > 0) startStates[c] = list;
            }
        }
    }
}
