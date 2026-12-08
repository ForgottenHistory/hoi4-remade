using System;
using System.Collections;
using System.Collections.Generic;
using Core.Units;
using Hoi4.SaveLoad;
using UnityEngine;

namespace Hoi4.Units
{
    /// <summary>One army: a named group of divisions of one country.</summary>
    public sealed class Hoi4Army
    {
        public int Id;
        public ushort Owner;                // the country whose divisions these are
        public string Name;
        public int ColorSlot;               // its colour among its country's armies (Hoi4Armies.ColorOf)
        public string General;              // its commander's character id (Hoi4Commanders); null: none
        public readonly List<ushort> Units = new List<ushort>();
    }

    /// <summary>An army group: a field marshal's armies (HOI4's army group card left of its armies). The player's
    /// only: the AI doesn't group its armies yet.</summary>
    public sealed class Hoi4ArmyGroup
    {
        public int Id;
        public ushort Owner;
        public int Number;                  // "Army Group <Number>": the lowest its country's groups don't use
        public int ColorSlot;               // its colour, from the armies' palette (Hoi4Armies.GroupColor)
        public string Marshal;              // the field marshal's character id (Hoi4Commanders); null: none yet
        public readonly List<int> Armies = new List<int>();
    }

    /// <summary>
    /// GAME: armies, HOI4's grouping of divisions. There is no size limit; past 24 divisions a general's bonuses
    /// fall off (Hoi4CommanderEffects). A division belongs to at most one army.
    /// The player's armies are created from the selection and can take more divisions later; an AI country's
    /// are made by its war AI (Hoi4BattlePlans.AICountry, Docs/war-ai.md) and may be empty while it fills
    /// them. A player army that loses its last division disappears. The bottom-of-screen cards are
    /// Hoi4ArmyPanel (the player's armies only). Changed fires for the player's armies only: AI armies change
    /// daily and the UI shouldn't rebuild for them.
    /// </summary>
    public sealed class Hoi4Armies : MonoBehaviour
    {
        public static Hoi4Armies Instance { get; private set; }

        readonly List<Hoi4Army> armies = new List<Hoi4Army>();
        readonly UnitMap<Hoi4Army> armyOf = new UnitMap<Hoi4Army>(); // marks the divisions it reassigns (Hoi4UnitChanges)
        readonly List<Hoi4ArmyGroup> groups = new List<Hoi4ArmyGroup>();
        int nextId = 1, nextGroupId = 1;

        /// <summary>How many armies a field marshal leads at most (HOI4's FIELD_MARSHAL_ARMIES_CAP).</summary>
        public const int GroupArmiesCap = 5;
        IDisposable destroyedSub, ownerSub;

        /// <summary>Fires when armies are created, change or are disbanded.</summary>
        public event Action Changed;
        // Presentation listens: raised on the main thread, after the hours that caused it (SimulationThread.PostToMain)
        void RaiseChanged() => Core.Systems.SimulationThread.PostToMain(() => Changed?.Invoke());

        /// <summary>Bumped on any change to any country's armies, army groups or commanders (membership, a commander
        /// assigned or promoted), the player's or not (Hoi4CommanderEffects recomputes what commanders give).</summary>
        public int Version { get; private set; }

        public IReadOnlyList<Hoi4Army> All => armies;

        /// <summary>The player's country (0: none, e.g. observing).</summary>
        public static ushort Player
        {
            get
            {
                var p = StarterKit.Initializer.Instance?.PlayerState;
                return p != null && p.HasPlayerCountry ? p.PlayerCountryId : (ushort)0;
            }
        }

        /// <summary>The country's armies (in id order).</summary>
        public List<Hoi4Army> Of(ushort owner)
        {
            var list = new List<Hoi4Army>();
            foreach (var a in armies) if (a.Owner == owner) list.Add(a);
            return list;
        }

        void Notify(Hoi4Army army)
        {
            if (army == null || army.Owner == Player) RaiseChanged();
        }

        /// <summary>The army's colour (its cards' side markers, its front lines and areas): by its colour slot among its
        /// country's armies, so a country's first army is always red and its second teal (like HOI4's), the others
        /// spread by the golden ratio. value is the brightness.</summary>
        public static Color ColorOf(int armyId, float value = 0.5f)
        {
            var army = Instance != null ? Instance.Get(armyId) : null;
            return SlotColor(army != null ? army.ColorSlot : armyId, value);
        }

        /// <summary>An army group's colour (its card's side bars, its header's tab), from the same palette.</summary>
        public static Color GroupColor(Hoi4ArmyGroup group, float value = 0.5f) => SlotColor(group.ColorSlot, value);

        static Color SlotColor(int slot, float value)
        {
            float hue = slot == 0 ? 0.99f : slot == 1 ? 0.475f : (0.99f + slot * 0.382f) % 1f;
            return Color.HSVToRGB(hue, 0.85f, value);
        }

        /// <summary>The lowest colour slot none of the country's armies and army groups has.</summary>
        int FreeSlot(ushort owner)
        {
            var used = new HashSet<int>();
            foreach (var a in armies) if (a.Owner == owner) used.Add(a.ColorSlot);
            foreach (var g in groups) if (g.Owner == owner) used.Add(g.ColorSlot);
            int slot = 0;
            while (used.Contains(slot)) slot++;
            return slot;
        }

        // ---- army groups ----------------------------------------------------------------------------------

        public IReadOnlyList<Hoi4ArmyGroup> Groups => groups;

        public Hoi4ArmyGroup Group(int groupId)
        {
            foreach (var g in groups) if (g.Id == groupId) return g;
            return null;
        }

        public Hoi4ArmyGroup GroupOf(int armyId)
        {
            foreach (var g in groups) if (g.Armies.Contains(armyId)) return g;
            return null;
        }

        /// <summary>A new army group of the country's armies (out of any group they were in, at most
        /// GroupArmiesCap), without a field marshal (HOI4's: one is assigned to it). Null when no army.</summary>
        public Hoi4ArmyGroup CreateGroup(ushort owner, IEnumerable<int> armyIds)
        {
            var group = new Hoi4ArmyGroup { Id = nextGroupId++, Owner = owner, Number = 1 };
            var numbers = new HashSet<int>();
            foreach (var g in groups) if (g.Owner == owner) numbers.Add(g.Number);
            while (numbers.Contains(group.Number)) group.Number++;
            group.ColorSlot = FreeSlot(owner);
            groups.Add(group);
            if (AddToGroup(group, armyIds) == 0) { groups.Remove(group); return null; }
            return group;
        }

        /// <summary>Move the country's armies into the group, up to GroupArmiesCap. Returns how many joined.</summary>
        public int AddToGroup(Hoi4ArmyGroup group, IEnumerable<int> armyIds)
        {
            int added = 0;
            foreach (int id in armyIds)
            {
                var army = Get(id);
                if (army == null || army.Owner != group.Owner || group.Armies.Contains(id)) continue;
                if (group.Armies.Count >= GroupArmiesCap) break;
                GroupOf(id)?.Armies.Remove(id);
                group.Armies.Add(id);
                added++;
            }
            if (added > 0) { PruneGroups(); RaiseChanged(); }
            return added;
        }

        // ---- commanders -------------------------------------------------------------------------------

        readonly Dictionary<string, ulong> promoted = new Dictionary<string, ulong>();   // "owner:id": the hour a general became field marshal

        /// <summary>HOI4's Recently Promoted (trait recently_promoted, every skill -1): 100 days after a promotion.</summary>
        public const int RecentlyPromotedDays = 100;

        static string Key(ushort owner, string id) => owner + ":" + id;

        /// <summary>A field marshal: one from the start, or a general promoted since.</summary>
        public bool IsFieldMarshal(ushort owner, Hoi4Commander c) => c != null && (c.FieldMarshal || promoted.ContainsKey(Key(owner, c.Id)));

        /// <summary>Make a general a field marshal (the commander picker's Promote): Recently Promoted for 100 days.</summary>
        public void Promote(ushort owner, string id, ulong hour)
        {
            if (id == null || promoted.ContainsKey(Key(owner, id))) return;
            promoted[Key(owner, id)] = hour;
            Version++;
            RaiseChanged();
        }

        /// <summary>Promoted less than RecentlyPromotedDays ago.</summary>
        public bool RecentlyPromoted(ushort owner, Hoi4Commander c)
        {
            if (c == null || !promoted.TryGetValue(Key(owner, c.Id), out ulong at)) return false;
            var gs = Engine.ArchonEngine.Instance?.GameState;
            return gs != null && gs.Time.CurrentTick < at + (ulong)(RecentlyPromotedDays * 24);
        }

        /// <summary>A skill or stat as it stands: one lower while Recently Promoted (never under 1).</summary>
        public int Effective(ushort owner, Hoi4Commander c, int value) =>
            RecentlyPromoted(owner, c) ? Mathf.Max(1, value - 1) : value;

        /// <summary>Whether the commander leads one of the country's armies or army groups.</summary>
        public bool Leads(ushort owner, string id)
        {
            if (id == null) return false;
            foreach (var a in armies) if (a.Owner == owner && a.General == id) return true;
            foreach (var g in groups) if (g.Owner == owner && g.Marshal == id) return true;
            return false;
        }

        /// <summary>Put a commander at the head of an army (armyId) or army group (groupId), out of whatever they
        /// led; a null id leaves it without one.</summary>
        public void AssignCommander(ushort owner, int armyId, int groupId, string id)
        {
            if (id != null)
            {
                foreach (var a in armies) if (a.Owner == owner && a.General == id) a.General = null;
                foreach (var g in groups) if (g.Owner == owner && g.Marshal == id) g.Marshal = null;
            }
            if (groupId != 0) { var g = Group(groupId); if (g != null) g.Marshal = id; }
            else { var a = Get(armyId); if (a != null) a.General = id; }
            Version++;
            RaiseChanged();
        }

        /// <summary>Take an army out of its group (a group left without armies goes).</summary>
        public void RemoveFromGroup(int armyId)
        {
            var group = GroupOf(armyId);
            if (group == null) return;
            group.Armies.Remove(armyId);
            PruneGroups();
            RaiseChanged();
        }

        /// <summary>The group goes; its armies stay, ungrouped.</summary>
        public void DisbandGroup(Hoi4ArmyGroup group)
        {
            if (groups.Remove(group)) { Version++; RaiseChanged(); }
        }

        /// <summary>The divisions of the group's armies.</summary>
        public List<ushort> UnitsOf(Hoi4ArmyGroup group)
        {
            var units = new List<ushort>();
            foreach (int id in group.Armies) { var a = Get(id); if (a != null) units.AddRange(a.Units); }
            return units;
        }

        // a group whose armies are gone goes with them
        void PruneGroups()
        {
            Version++; // every change to armies and groups comes through here
            foreach (var g in groups) g.Armies.RemoveAll(id => Get(id) == null);
            groups.RemoveAll(g => g.Armies.Count == 0);
            Hoi4BattlePlans.Instance?.PruneArmyless(); // a gone army's lines and offensives go now (paused too)
        }

        public Hoi4Army ArmyOf(ushort unitId) { Core.Systems.SimulationThread.CheckRead(); return armyOf.TryGetValue(unitId, out var a) ? a : null; }

        public Hoi4Army Get(int armyId)
        {
            foreach (var a in armies) if (a.Id == armyId) return a;
            return null;
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Spawn()
        {
            if (!Hoi4.Hoi4Scenes.Active) return; // not in other scenes (the engine's StarterKit scene)
            if (Instance != null) return;
            var go = new GameObject("Hoi4Armies");
            DontDestroyOnLoad(go);
            go.AddComponent<Hoi4Armies>();
        }

        void Awake()
        {
            Instance = this;
            Changed += () => Hoi4UnitCounters.Instance?.MarkDirty(); // the no-orders mark follows plan and army membership
        }

        IEnumerator Start()
        {
            while (Engine.ArchonEngine.Instance == null || Engine.ArchonEngine.Instance.GameState == null
                   || Engine.ArchonEngine.Instance.GameState.EventBus == null)
                yield return null;
            Hoi4.SaveLoad.Hoi4Saves.Register("armies", 1, Save, Load, missing: () => { Clear(); Version++; });
            Hoi4.SaveLoad.Hoi4Saves.Loaded += OnLoaded;
            // A division gone, or given to another country (a civil war), leaves its army: noted at once, applied at
            // the end of the hour (and before a save). Not on the queued events, which came after however many hours
            // a frame ran; not at once, as code walking an army's divisions may disband one.
            var gs = Engine.ArchonEngine.Instance.GameState;
            var units = gs.Units;
            var time = gs.Time;
            System.Action<ushort, ushort, ushort> gone = (u, a, b) => leaving.Add(u);
            System.Action<ulong> flush = _ => FlushLeaving();
            units.Destroyed += gone;
            units.OwnerChanged += gone;
            time.AfterHour += flush;
            destroyedSub = new Hoi4Unhook(() => { units.Destroyed -= gone; units.OwnerChanged -= gone; });
            ownerSub = new Hoi4Unhook(() => time.AfterHour -= flush);
        }

        void OnDestroy()
        {
            if (Instance == this) Instance = null;
            Hoi4.SaveLoad.Hoi4Saves.Loaded -= OnLoaded;
            destroyedSub?.Dispose();
            ownerSub?.Dispose();
        }

        /// <summary>A new army of the country from these divisions (taken out of any army they were in). Null when
        /// none, unless allowEmpty (the AI makes its armies first and fills them over the days).</summary>
        public Hoi4Army Create(ushort owner, IEnumerable<ushort> units, bool allowEmpty = false)
        {
            var army = new Hoi4Army { Id = nextId++, Owner = owner };
            army.ColorSlot = FreeSlot(owner);
            // numbered per country, like HOI4: the lowest number none of its armies has
            var used = new HashSet<string>();
            foreach (var a in armies) if (a.Owner == owner) used.Add(a.Name);
            int n = 1;
            while (used.Contains(Ordinal(n) + " Army")) n++;
            army.Name = Ordinal(n) + " Army";
            int added = 0;
            foreach (ushort u in units)
            {
                Detach(u);
                army.Units.Add(u);
                armyOf[u] = army;
                added++;
            }
            StopExercise(new List<ushort>(army.Units)); // a new army isn't on its old armies' exercises
            if (added == 0 && !allowEmpty) return null;
            armies.Add(army);
            Prune();
            Notify(army);
            return army;
        }

        /// <summary>Take divisions out of their armies (the AI's reserve: no army).</summary>
        public void Release(IEnumerable<ushort> units)
        {
            bool player = false;
            var left = new List<ushort>();
            foreach (ushort u in units)
            {
                if (armyOf.TryGetValue(u, out var a) && a.Owner == Player) player = true;
                Detach(u);
                left.Add(u);
            }
            StopExercise(left); // an exercise is the army's: out of the army, out of the exercise
            Prune();
            if (player) RaiseChanged();
        }

        /// <summary>Move divisions into an army. Returns how many were added.</summary>
        public int Add(Hoi4Army army, IEnumerable<ushort> units)
        {
            int added = 0;
            // An exercise is the whole army's (Hoi4Training): the divisions that join take up the army's, or end theirs
            bool exercising = Hoi4Training.ArmyExercise(army, out bool untilTrained);
            var joined = new List<ushort>();
            foreach (ushort u in units)
            {
                if (armyOf.TryGetValue(u, out var current) && current == army) continue;
                Detach(u);
                army.Units.Add(u);
                armyOf[u] = army;
                joined.Add(u);
                added++;
            }
            if (added > 0)
            {
                var gs = Engine.ArchonEngine.Instance?.GameState;
                if (gs != null) Hoi4Training.Set(gs, joined, exercising, untilTrained);
                Prune();
                Notify(army);
            }
            return added;
        }

        public void Disband(Hoi4Army army)
        {
            if (!armies.Remove(army)) return;
            PruneGroups();
            foreach (ushort u in army.Units) armyOf.Remove(u);
            StopExercise(new List<ushort>(army.Units)); // the army is gone, and its exercise with it
            army.Units.Clear();
            Notify(army);
        }

        readonly List<ushort> leaving = new List<ushort>(); // divisions gone this hour, in the order they went

        void FlushLeaving()
        {
            if (leaving.Count == 0) return;
            foreach (ushort u in leaving) Remove(u);
            leaving.Clear();
        }

        void Remove(ushort unitId)
        {
            if (!armyOf.TryGetValue(unitId, out var army)) return;
            Detach(unitId);
            Prune();
            Notify(army);
        }

        /// <summary>The divisions' exercise ends (Hoi4Training): they left the army whose exercise it was.</summary>
        static void StopExercise(List<ushort> units)
        {
            var gs = Engine.ArchonEngine.Instance?.GameState;
            if (gs != null && units.Count > 0) Hoi4Training.Set(gs, units, false, false);
        }

        void Detach(ushort unitId)
        {
            if (!armyOf.TryGetValue(unitId, out var army)) return;
            army.Units.Remove(unitId);
            armyOf.Remove(unitId);
        }

        // An empty player army disappears; the AI keeps its armies while their theatre needs them (it disbands them)
        void Prune()
        {
            armies.RemoveAll(a => a.Units.Count == 0 && !IsAI(a));
            PruneGroups();
        }

        static bool IsAI(Hoi4Army a) => a.Owner != Player;

        // ---- save and load (Docs/save-load.md) -------------------------------------------------------------------

        void Clear()
        {
            armies.Clear(); armyOf.Clear(); groups.Clear(); promoted.Clear();
            nextId = 1; nextGroupId = 1;
        }

        /// <summary>Section "armies": the next army and army group ids; every country's armies (id, owner, name,
        /// colour slot, general, divisions in order) and army groups (id, owner, number, colour slot, field marshal,
        /// armies in order); the promotions (when each general became a field marshal).</summary>
        void Save(System.IO.BinaryWriter w)
        {
            FlushLeaving(); // what this hour's gone divisions leave (a running game applies it at the hour's end)
            w.Write(nextId); w.Write(nextGroupId);
            w.Write(armies.Count);
            foreach (var a in armies)
            {
                w.Write(a.Id); w.Write(a.Owner); w.WriteStr(a.Name); w.Write(a.ColorSlot); w.WriteNullable(a.General);
                w.Write(a.Units.Count);
                foreach (ushort u in a.Units) w.Write(u);
            }
            w.Write(groups.Count);
            foreach (var g in groups)
            {
                w.Write(g.Id); w.Write(g.Owner); w.Write(g.Number); w.Write(g.ColorSlot); w.WriteNullable(g.Marshal);
                w.Write(g.Armies.Count);
                foreach (int id in g.Armies) w.Write(id);
            }
            w.WriteMap(promoted, Hoi4.SaveLoad.Hoi4SaveIO.Str, (ww, hour) => ww.Write(hour));
        }

        void Load(System.IO.BinaryReader r, int version)
        {
            Clear();
            nextId = r.ReadInt32(); nextGroupId = r.ReadInt32();
            int na = r.ReadInt32();
            for (int i = 0; i < na; i++)
            {
                var a = new Hoi4Army { Id = r.ReadInt32(), Owner = r.ReadUInt16(), Name = r.ReadString(), ColorSlot = r.ReadInt32(), General = r.ReadNullable() };
                int nu = r.ReadInt32();
                for (int k = 0; k < nu; k++)
                {
                    ushort u = r.ReadUInt16();
                    if (armyOf.ContainsKey(u)) continue; // in one army at most
                    a.Units.Add(u);
                    armyOf[u] = a;
                }
                armies.Add(a);
            }
            int ng = r.ReadInt32();
            for (int i = 0; i < ng; i++)
            {
                var g = new Hoi4ArmyGroup { Id = r.ReadInt32(), Owner = r.ReadUInt16(), Number = r.ReadInt32(), ColorSlot = r.ReadInt32(), Marshal = r.ReadNullable() };
                int n = r.ReadInt32();
                for (int k = 0; k < n; k++) g.Armies.Add(r.ReadInt32());
                groups.Add(g);
            }
            r.ReadMap(promoted, Hoi4.SaveLoad.Hoi4SaveIO.ReadStr, rr => rr.ReadUInt64());
            Version++;
        }

        void OnLoaded()
        {
            Version++;
            RaiseChanged(); // the army cards
        }

        static string Ordinal(int n)
        {
            int mod100 = n % 100;
            string suffix = mod100 >= 11 && mod100 <= 13 ? "th" : (n % 10) == 1 ? "st" : (n % 10) == 2 ? "nd" : (n % 10) == 3 ? "rd" : "th";
            return n + suffix;
        }
    }
}
