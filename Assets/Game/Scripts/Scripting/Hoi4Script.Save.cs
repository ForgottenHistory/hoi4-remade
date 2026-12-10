using System.Collections.Generic;
using System.IO;
using Core;
using Hoi4.SaveLoad;
using Scripting;
using FP = Core.Data.FixedPoint64;

namespace Hoi4.Scripts
{
    /// <summary>
    /// GAME: the script world's state in a save (Docs/save-load.md), the section "script": global, country and state
    /// flags, variables (country, state, global), arrays, event targets, demilitarised zones, country and state
    /// dynamic modifiers (with scope and expiry tick), focus shine, and the state controllers as last seen (so a
    /// state that changed hands just before the save still raises on_state_control_changed at the next refresh).
    /// Not saved: temp variables (one script run), the per-run random sequence (seeded by RunEffect from the tick),
    /// owned_states_at_game_start (taken from the 1936 map when the script world starts), the scope objects and every
    /// cache (states' owners and controllers, home areas, army strength, state modifier sums), rebuilt after a load.
    /// Array values are numbers or scope keys kept as doubles: written as their exact bits.
    /// </summary>
    public static partial class Hoi4Script
    {
        const int SaveVersion = 2;   // 2: flags keep value, set tick and expiry

        // the state controllers of a loaded save, as last seen before it was saved: the next full refresh compares
        // against them and queues on_state_control_changed for the states that changed hands since (null: none)
        static Dictionary<int, ushort> restoredControllers;

        /// <summary>From Initialize: the section, and the rebuild after a load.</summary>
        static void RegisterSave()
        {
            Hoi4Saves.Register("script", SaveVersion, Save, Load, missing: Missing);
            Hoi4Saves.Loaded -= AfterLoad;
            Hoi4Saves.Loaded += AfterLoad;
        }

        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetSave()
        {
            restoredControllers = null;
            reapplyDynamic.Clear();
        }

        static void Save(BinaryWriter w)
        {
            WriteFlags(w, globalFlags);
            WriteNonEmpty(w, flags, set => set.LiveNames().Count, WriteFlags);

            // variables, by scope key then name
            var keys = new List<long>();
            foreach (var kv in variables) if (kv.Value.Count > 0) keys.Add(kv.Key);
            keys.Sort();
            w.Write(keys.Count);
            foreach (long k in keys)
            {
                w.Write(k);
                w.WriteMap(variables[k], Hoi4SaveIO.Str, Hoi4SaveIO.Fixed);
            }

            // arrays, by scope key then name; values in order (a scope is its variable key: a double, written exactly)
            var arrayKeys = new List<(long, string)>(arrays.Keys);
            arrayKeys.Sort((a, b) => a.Item1 != b.Item1 ? a.Item1.CompareTo(b.Item1) : string.CompareOrdinal(a.Item2, b.Item2));
            w.Write(arrayKeys.Count);
            foreach (var k in arrayKeys)
            {
                w.Write(k.Item1);
                w.WriteStr(k.Item2);
                var list = arrays[k];
                w.Write(list.Count);
                foreach (double v in list) w.Write(System.BitConverter.DoubleToInt64Bits(v));
            }

            // event targets: a country (1, id), a state (2, id) or a character (3, its name)
            var targets = new List<string>();
            foreach (var kv in eventTargets) if (TargetKind(kv.Value) != 0) targets.Add(kv.Key);
            targets.Sort(System.StringComparer.Ordinal);
            w.Write(targets.Count);
            foreach (string name in targets)
            {
                var o = eventTargets[name];
                w.Write(name);
                byte kind = TargetKind(o);
                w.Write(kind);
                if (kind == 1) w.Write(((CountryScope)o).Id);
                else if (kind == 2) w.Write(((StateScope)o).Id);
                else w.WriteStr(((CharacterScope)o).Name);
            }

            WriteNonEmpty(w, stateFlags, set => set.LiveNames().Count, WriteFlags);
            Demilitarized(0);   // the start's zones read first (lazily otherwise)
            var zones = new List<int>(demilitarized);
            zones.Sort();
            w.Write(zones.Count);
            foreach (int s in zones) w.Write(s);

            // country dynamic modifiers, in the order gained
            WriteNonEmpty(w, dynamicModifiers, list => list.Count, (bw, list) => bw.WriteStrings(list));
            // state dynamic modifiers, in the order gained: name, scope, expiry tick
            var states = new List<int>();
            foreach (var kv in stateDynamics) if (kv.Value.Count > 0) states.Add(kv.Key);
            states.Sort();
            w.Write(states.Count);
            foreach (int s in states)
            {
                w.Write(s);
                var list = stateDynamics[s];
                w.Write(list.Count);
                foreach (var d in list) { w.WriteStr(d.Name); w.Write(d.Scope); w.Write(d.Expires); }
            }

            var shine = new List<(ushort, string)>(shining);
            shine.Sort((a, b) => a.Item1 != b.Item1 ? a.Item1.CompareTo(b.Item1) : string.CompareOrdinal(a.Item2, b.Item2));
            w.Write(shine.Count);
            foreach (var (c, f) in shine) { w.Write(c); w.Write(f); }

            // the state controllers as last seen (not refreshed here: saving changes nothing)
            var controllers = lastOwner != null ? stateController : restoredControllers;
            w.Write(controllers != null);
            if (controllers != null) w.WriteMap(controllers, Hoi4SaveIO.I32, Hoi4SaveIO.U16);
        }

        static void Load(BinaryReader r, int version)
        {
            var defs = DynamicDefs();
            globalFlags.Clear();
            foreach (var kv in ReadFlags(r, version)) globalFlags[kv.Key] = kv.Value;
            ReadInto(r, flags, br => ReadFlags(br, version));

            variables.Clear();
            int n = r.ReadInt32();
            for (int i = 0; i < n; i++)
            {
                long key = r.ReadInt64();
                var vars = new Dictionary<string, FP>();
                r.ReadMap(vars, Hoi4SaveIO.ReadStr, Hoi4SaveIO.ReadFixed);
                variables[key] = vars;
            }
            tempVariables.Clear();

            arrays.Clear();
            n = r.ReadInt32();
            for (int i = 0; i < n; i++)
            {
                long key = r.ReadInt64();
                string name = r.ReadString();
                int count = r.ReadInt32();
                var list = new List<double>(count);
                for (int j = 0; j < count; j++) list.Add(System.BitConverter.Int64BitsToDouble(r.ReadInt64()));
                arrays[(key, name)] = list;
            }

            eventTargets.Clear();
            n = r.ReadInt32();
            for (int i = 0; i < n; i++)
            {
                string name = r.ReadString();
                byte kind = r.ReadByte();
                ScriptObject o = null;
                if (kind == 1)
                {
                    ushort id = r.ReadUInt16();
                    if (countries.TryGetValue(id, out var c)) o = c;
                }
                else if (kind == 2) o = State(r.ReadInt32());
                else o = Character(r.ReadString());
                if (o != null) eventTargets[name] = o;
                else ArchonLogger.LogWarning($"Hoi4Script: event target {name} names a scope the game no longer has: dropped", Channel);
            }

            ReadInto(r, stateFlags, br => ReadFlags(br, version));
            demilitarized.Clear();
            demilitarizedLoaded = true;
            n = r.ReadInt32();
            for (int i = 0; i < n; i++) demilitarized.Add(r.ReadInt32());
            DemilitarizedVersion++;

            // dynamic modifiers: those no longer in the data are dropped
            var hadDynamic = new List<ushort>(dynamicModifiers.Keys);
            dynamicModifiers.Clear();
            n = r.ReadInt32();
            for (int i = 0; i < n; i++)
            {
                ushort c = r.ReadUInt16();
                var list = new List<string>();
                foreach (string m in r.ReadStrings())
                {
                    if (defs.Count > 0 && !defs.ContainsKey(m)) { ArchonLogger.LogWarning($"Hoi4Script: dynamic modifier {m} is no longer in the data: dropped", Channel); continue; }
                    list.Add(m);
                }
                if (list.Count > 0) dynamicModifiers[c] = list;
            }
            reapplyDynamic.Clear();
            reapplyDynamic.UnionWith(hadDynamic);
            reapplyDynamic.UnionWith(dynamicModifiers.Keys);

            stateDynamics.Clear();
            n = r.ReadInt32();
            for (int i = 0; i < n; i++)
            {
                int s = r.ReadInt32();
                int count = r.ReadInt32();
                var list = new List<StateDynamic>(count);
                for (int j = 0; j < count; j++)
                {
                    var d = new StateDynamic { Name = r.ReadString(), Scope = r.ReadUInt16(), Expires = r.ReadUInt64() };
                    if (defs.Count > 0 && !defs.ContainsKey(d.Name)) { ArchonLogger.LogWarning($"Hoi4Script: state dynamic modifier {d.Name} is no longer in the data: dropped", Channel); continue; }
                    list.Add(d);
                }
                if (list.Count > 0) stateDynamics[s] = list;
            }

            shining.Clear();
            n = r.ReadInt32();
            for (int i = 0; i < n; i++) shining.Add((r.ReadUInt16(), r.ReadString()));

            restoredControllers = null;
            if (r.ReadBoolean())
            {
                restoredControllers = new Dictionary<int, ushort>();
                r.ReadMap(restoredControllers, Hoi4SaveIO.ReadI32, Hoi4SaveIO.ReadU16);
            }
            DropCaches();
        }

        /// <summary>A save without the section (older than it): the script world starts empty, as a new game's would
        /// before its history (flags, variables and dynamic modifiers of the old game are not kept).</summary>
        static void Missing()
        {
            reapplyDynamic.Clear();
            reapplyDynamic.UnionWith(dynamicModifiers.Keys);
            globalFlags.Clear(); flags.Clear(); variables.Clear(); tempVariables.Clear(); arrays.Clear();
            eventTargets.Clear(); stateFlags.Clear(); dynamicModifiers.Clear(); stateDynamics.Clear(); shining.Clear();
            demilitarized.Clear(); demilitarizedLoaded = false; DemilitarizedVersion++;
            restoredControllers = null;
            DropCaches();
        }

        // the countries whose dynamic modifiers are set again after the load (had some before it, or have some now)
        static readonly HashSet<ushort> reapplyDynamic = new HashSet<ushort>();

        /// <summary>Caches over state the load replaced (the provinces' owners and controllers among it): rebuilt when
        /// next asked. The states' owners and controllers are worked out again from scratch, comparing controllers
        /// with restoredControllers.</summary>
        static void DropCaches()
        {
            ownedAt = controlledAt = -1;
            lastOwner = lastCtrl = null;
            neighboursFresh = false;
            homeArea.Clear(); homeAreaAt = -1;
            ResetStrength();
            stateDynamicSums.Clear();
            variableVersion++;
            stateModifierVersion++;
            nextExpiry = NextExpiry();
        }

        /// <summary>After every section loaded: the dynamic modifiers' modifier sources set again from the loaded
        /// lists and variables (Hoi4Modifiers has loaded by now).</summary>
        static void AfterLoad()
        {
            if (!IsReady) return;
            var list = new List<ushort>(reapplyDynamic);
            list.Sort();
            reapplyDynamic.Clear();
            foreach (ushort c in list)
            {
                // the sources it may hold: those applied before the load, and the loaded ones
                if (!dynamicApplied.TryGetValue(c, out var applied)) dynamicApplied[c] = applied = new HashSet<int>();
                ApplyDynamicModifiers(c);
            }
        }

        /// <summary>The full refresh after a load: the states whose controller differs from the one saved changed
        /// hands since the last refresh before the save, so they raise on_state_control_changed as they would have.</summary>
        static void QueueRestoredControlChanges()
        {
            if (restoredControllers == null) return;
            var before = restoredControllers;
            restoredControllers = null;
            foreach (int state in Hoi4.Map.Hoi4Regions.States)   // id order
            {
                if (!before.TryGetValue(state, out ushort old) || old == 0) continue;
                if (!stateController.TryGetValue(state, out ushort now) || now == 0 || now == old) continue;
                Hoi4.Events.Hoi4OnActions.Queue("on_state_control_changed", now, old, states[state]);
            }
        }

        static byte TargetKind(ScriptObject o) =>
            o is CountryScope c && c.Id != 0 ? (byte)1 : o is StateScope s && s.Id > 0 ? (byte)2 : o is CharacterScope ? (byte)3 : (byte)0;

        /// <summary>A map of ushort or int keys in key order, the entries with an empty value left out.</summary>
        static void WriteNonEmpty<TKey, TValue>(BinaryWriter w, Dictionary<TKey, TValue> map, System.Func<TValue, int> count,
            System.Action<BinaryWriter, TValue> value)
        {
            var keys = new List<TKey>();
            foreach (var kv in map) if (kv.Value != null && count(kv.Value) > 0) keys.Add(kv.Key);
            keys.Sort();
            w.Write(keys.Count);
            foreach (var k in keys)
            {
                if (k is ushort u) w.Write(u); else w.Write(System.Convert.ToInt32(k));
                value(w, map[k]);
            }
        }

        static void ReadInto<TValue>(BinaryReader r, Dictionary<ushort, TValue> map, System.Func<BinaryReader, TValue> value)
        {
            map.Clear();
            int n = r.ReadInt32();
            for (int i = 0; i < n; i++) { ushort k = r.ReadUInt16(); map[k] = value(r); }
        }

        static void ReadInto<TValue>(BinaryReader r, Dictionary<int, TValue> map, System.Func<BinaryReader, TValue> value)
        {
            map.Clear();
            int n = r.ReadInt32();
            for (int i = 0; i < n; i++) { int k = r.ReadInt32(); map[k] = value(r); }
        }
    }
}
