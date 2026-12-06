using System.Collections.Generic;
using Core;
using Hoi4.Map;
using Hoi4.Units;

namespace Hoi4.Construction
{
    /// <summary>
    /// GAME: the state buildings as they are now: levels per state and building, starting from the 1936 history
    /// (Hoi4StateData) and raised by construction. Also who a state's buildings work for: its owner (the country owning
    /// most of its provinces) while that owner controls more than half of them (HOI4: the state's controller).
    /// Production counts military factories from here, construction civilian factories and free slots.
    /// Changes only through Add, from the deterministic construction tick; Version counts them for caches.
    /// </summary>
    public static class Hoi4Buildings
    {
        public const int MaxSharedSlots = 25; // NDefines.NBuildings.MAX_SHARED_SLOTS

        static readonly Dictionary<int, Dictionary<string, int>> levels = new Dictionary<int, Dictionary<string, int>>();
        static readonly Dictionary<int, int> addedSlots = new Dictionary<int, int>();   // shared slots added in play (focus rewards)
        static bool loaded;

        // state -> country its buildings work for (0: none), refreshed when ownership or control changes
        static readonly Dictionary<int, ushort> user = new Dictionary<int, ushort>();
        static GameState userState;
        static int userOwnership = -1, userControl = -1;

        /// <summary>Raised by every change (build finished), for caches.</summary>
        public static int Version { get; private set; }

        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.SubsystemRegistration)]
        static void Reset()
        {
            levels.Clear(); addedSlots.Clear(); loaded = false; Version = 0;
            user.Clear(); userState = null; userOwnership = userControl = -1;
        }

        public static bool Available => EnsureLoaded();

        // ---- saves (Docs/save-load.md) -------------------------------------------------------------------

        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.AfterSceneLoad)]
        static void RegisterSave()
        {
            if (!Hoi4.Hoi4Scenes.Active) return;
            Hoi4.SaveLoad.Hoi4Saves.Register("buildings", 1, Save, Load,
                missing: () => ArchonLogger.LogWarning("Hoi4Buildings: the save has no buildings section; the building levels of the game before are kept", "game_saveload"));
        }

        /// <summary>Every state's building levels (built and lost in play included) and the shared slots added in play,
        /// in state and building order.</summary>
        static void Save(System.IO.BinaryWriter w)
        {
            EnsureLoaded();
            var states = new List<int>(levels.Keys);
            states.Sort();
            w.Write(states.Count);
            foreach (int state in states)
            {
                w.Write(state);
                Hoi4.SaveLoad.Hoi4SaveIO.WriteMap(w, levels[state], Hoi4.SaveLoad.Hoi4SaveIO.Str, Hoi4.SaveLoad.Hoi4SaveIO.I32);
            }
            Hoi4.SaveLoad.Hoi4SaveIO.WriteMap(w, addedSlots, Hoi4.SaveLoad.Hoi4SaveIO.I32, Hoi4.SaveLoad.Hoi4SaveIO.I32);
        }

        /// <summary>The save's levels in place of what the states have: states the save doesn't name keep their 1936
        /// history; a building the data no longer has is dropped.</summary>
        static void Load(System.IO.BinaryReader r, int version)
        {
            levels.Clear();
            addedSlots.Clear();
            loaded = false;
            EnsureLoaded(); // the 1936 history first: states new to the data keep it
            int n = r.ReadInt32();
            var read = new Dictionary<string, int>();
            for (int i = 0; i < n; i++)
            {
                int state = r.ReadInt32();
                Hoi4.SaveLoad.Hoi4SaveIO.ReadMap(r, read, Hoi4.SaveLoad.Hoi4SaveIO.ReadStr, Hoi4.SaveLoad.Hoi4SaveIO.ReadI32);
                var b = new Dictionary<string, int>();
                foreach (var kv in read)
                {
                    if (Hoi4StateData.Def(kv.Key) == null)
                    {
                        ArchonLogger.LogWarning($"Hoi4Buildings: the save's building {kv.Key} (state {state}) is no longer in the data; dropped", "game_saveload");
                        continue;
                    }
                    b[kv.Key] = kv.Value;
                }
                levels[state] = b;
            }
            Hoi4.SaveLoad.Hoi4SaveIO.ReadMap(r, addedSlots, Hoi4.SaveLoad.Hoi4SaveIO.ReadI32, Hoi4.SaveLoad.Hoi4SaveIO.ReadI32);
            Version++;
            user.Clear(); userState = null; userOwnership = userControl = -1; // who uses each state: worked out again
        }

        /// <summary>After a load: who uses each state is worked out again on the next call.</summary>
        public static void AfterLoad()
        {
            user.Clear(); userState = null; userOwnership = userControl = -1;
        }

        static bool EnsureLoaded()
        {
            if (loaded) return true;
            if (!Hoi4StateData.Available || !Hoi4Regions.Available) return false;
            foreach (int state in Hoi4Regions.States)
            {
                var info = Hoi4StateData.Get(state);
                levels[state] = info != null ? new Dictionary<string, int>(info.Buildings) : new Dictionary<string, int>();
            }
            loaded = true;
            return true;
        }

        public static int Level(int state, string building) =>
            EnsureLoaded() && levels.TryGetValue(state, out var b) && b.TryGetValue(building, out int n) ? n : 0;

        /// <summary>The state's building levels (read only).</summary>
        public static IReadOnlyDictionary<string, int> Of(int state) =>
            EnsureLoaded() && levels.TryGetValue(state, out var b) ? b : (IReadOnlyDictionary<string, int>)new Dictionary<string, int>();

        /// <summary>Add levels (a construction finished).</summary>
        public static void Add(int state, string building, int n)
        {
            if (!EnsureLoaded()) return;
            if (!levels.TryGetValue(state, out var b)) levels[state] = b = new Dictionary<string, int>();
            b.TryGetValue(building, out int have);
            b[building] = have + n;
            Version++;
        }

        /// <summary>Shared slots the state has (its category's, scaled by its local_building_slots_factor, plus extra
        /// ones from its history, those added in play and its local_building_slots; at most 25) and those its shared
        /// buildings use.</summary>
        public static int SharedSlots(int state)
        {
            var info = Hoi4StateData.Get(state);
            if (info == null) return 0;
            addedSlots.TryGetValue(state, out int added);
            // the state's dynamic modifiers: local_building_slots_factor on its category's slots, local_building_slots more
            var factor = Hoi4.Scripts.Hoi4Script.StateModifier(state, "local_building_slots_factor");
            int category = Hoi4StateData.Slots(info.Category);
            if (factor != Core.Data.FixedPoint64.Zero)
                category = System.Math.Max(0, (Core.Data.FixedPoint64.FromInt(category) * (Core.Data.FixedPoint64.One + factor)).ToInt());
            int local = Hoi4.Scripts.Hoi4Script.StateModifier(state, "local_building_slots").ToInt();
            return System.Math.Max(0, System.Math.Min(MaxSharedSlots, category + info.ExtraSlots + added + local));
        }

        /// <summary>More shared slots for the state (add_extra_state_shared_building_slots).</summary>
        public static void AddSlots(int state, int n)
        {
            if (n == 0 || !EnsureLoaded() || Hoi4StateData.Get(state) == null) return;
            addedSlots.TryGetValue(state, out int added);
            addedSlots[state] = added + n;
            Version++;
        }

        public static int SharedUsed(int state)
        {
            int used = 0;
            foreach (var kv in Of(state))
            {
                var def = Hoi4StateData.Def(kv.Key);
                if (def != null && def.Shared) used += kv.Value;
            }
            return used;
        }

        /// <summary>The country the state's buildings work for (0 when none: unowned, or its owner doesn't control
        /// more than half of it).</summary>
        public static ushort UserOf(GameState gameState, int state)
        {
            Refresh(gameState);
            return user.TryGetValue(state, out ushort c) ? c : (ushort)0;
        }

        /// <summary>Every state with a user, in state id order.</summary>
        public static IEnumerable<KeyValuePair<int, ushort>> Users(GameState gameState)
        {
            Refresh(gameState);
            foreach (int state in Hoi4Regions.States)
                if (user.TryGetValue(state, out ushort c) && c != 0) yield return new KeyValuePair<int, ushort>(state, c);
        }

        /// <summary>Ownership or control version this lookup was made at, for callers caching on top of it.</summary>
        public static int UsersVersion(GameState gameState)
        {
            Refresh(gameState);
            return userOwnership * 31 + userControl;
        }

        static void Refresh(GameState gameState)
        {
            if (!EnsureLoaded()) return;
            var provinces = gameState.Provinces;
            if (userState == gameState && userOwnership == provinces.OwnershipVersion && userControl == provinces.ControlVersion) return;
            userState = gameState;
            userOwnership = provinces.OwnershipVersion;
            userControl = provinces.ControlVersion;
            user.Clear();
            Hoi4Occupation.Snapshot(gameState, 0, out var ctrl, out var owner);
            var tally = new Dictionary<ushort, int>();
            foreach (int state in Hoi4Regions.States)
            {
                var provs = Hoi4Regions.ProvincesOf(state);
                if (provs.Count == 0) continue;
                tally.Clear();
                foreach (ushort p in provs)
                {
                    if (p >= owner.Length || owner[p] == 0) continue;
                    tally.TryGetValue(owner[p], out int n);
                    tally[owner[p]] = n + 1;
                }
                ushort stateOwner = 0;
                int best = 0;
                foreach (var kv in tally)
                    if (kv.Value > best || (kv.Value == best && kv.Key < stateOwner)) { stateOwner = kv.Key; best = kv.Value; }
                if (stateOwner == 0) continue;
                int controlled = 0;
                foreach (ushort p in provs) if (p < ctrl.Length && ctrl[p] == stateOwner) controlled++;
                if (controlled * 2 > provs.Count) user[state] = stateOwner;
            }
        }
    }
}
