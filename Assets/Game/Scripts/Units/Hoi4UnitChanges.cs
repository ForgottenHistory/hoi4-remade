using System.Collections;
using System.Collections.Generic;
using Core.Units;
using UnityEngine;

namespace Hoi4.Units
{
    /// <summary>
    /// GAME: the divisions whose place, order, owner, plan, slot or army changed since a reader last took them. The
    /// engine's synchronous unit hooks mark created, destroyed, moved, handed-over, ordered and halted divisions; the
    /// plans' and armies' maps (UnitMap) mark the divisions they reassign. Readers that used to compare every
    /// division every hour look at these instead (Hoi4Recorder's divisions: 3,700 divisions an hour in 1943, of which
    /// a few dozen changed). After a load every division counts as changed once (AllChanged).
    /// </summary>
    public static class Hoi4UnitChanges
    {
        static readonly HashSet<ushort> changed = new HashSet<ushort>();
        static UnitSystem attached;

        /// <summary>Set after a load (and at the start): the next reader looks at every division.</summary>
        public static bool AllChanged { get; private set; } = true;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void Reset()
        {
            changed.Clear();
            attached = null;
            AllChanged = true;
        }

        public static void Mark(ushort unit)
        {
            if (unit != 0) changed.Add(unit);
        }

        /// <summary>Listens to the engine's unit hooks of UNITS (once; again for a new unit system).</summary>
        public static void Attach(UnitSystem units)
        {
            if (units == null || units == attached) return;
            if (attached != null) Detach(attached);
            attached = units;
            units.Created += OnUnit;
            units.Destroyed += OnUnit;
            units.OwnerChanged += OnUnit;
            units.Moved += OnUnit;
            units.MovementQueue.Started += OnUnit;
            units.MovementQueue.Cancelled += OnUnit;
            Hoi4.SaveLoad.Hoi4Saves.Loaded -= OnLoaded;
            Hoi4.SaveLoad.Hoi4Saves.Loaded += OnLoaded;
            AllChanged = true;
        }

        static void Detach(UnitSystem units)
        {
            units.Created -= OnUnit;
            units.Destroyed -= OnUnit;
            units.OwnerChanged -= OnUnit;
            units.Moved -= OnUnit;
            units.MovementQueue.Started -= OnUnit;
            units.MovementQueue.Cancelled -= OnUnit;
        }

        static void OnUnit(ushort unit, ushort a, ushort b) => Mark(unit);

        static void OnLoaded()
        {
            changed.Clear();
            AllChanged = true;
        }

        /// <summary>Adds the divisions marked since the last call to INTO (any order) and clears them; returns whether
        /// every division counts as changed (after a load), which it then clears too.</summary>
        public static bool Take(List<ushort> into)
        {
            into.AddRange(changed);
            changed.Clear();
            bool all = AllChanged;
            AllChanged = false;
            return all;
        }
    }

    /// <summary>
    /// A division-keyed map that marks each division it changes (Hoi4UnitChanges): the plans' slots and plan
    /// membership and the armies' membership. A Dictionary inside, so lookups and the order of a walk are the same.
    /// </summary>
    public sealed class UnitMap<T> : IEnumerable<KeyValuePair<ushort, T>>
    {
        readonly Dictionary<ushort, T> map = new Dictionary<ushort, T>();

        public int Count => map.Count;
        public Dictionary<ushort, T>.KeyCollection Keys => map.Keys;
        public Dictionary<ushort, T>.ValueCollection Values => map.Values;

        public T this[ushort unit]
        {
            get => map[unit];
            set
            {
                if (map.TryGetValue(unit, out var had) && EqualityComparer<T>.Default.Equals(had, value)) return;
                map[unit] = value;
                Hoi4UnitChanges.Mark(unit);
            }
        }

        public bool TryGetValue(ushort unit, out T value) => map.TryGetValue(unit, out value);
        public bool ContainsKey(ushort unit) => map.ContainsKey(unit);

        public bool Remove(ushort unit)
        {
            if (!map.Remove(unit)) return false;
            Hoi4UnitChanges.Mark(unit);
            return true;
        }

        public void Clear()
        {
            foreach (ushort unit in map.Keys) Hoi4UnitChanges.Mark(unit);
            map.Clear();
        }

        public Dictionary<ushort, T>.Enumerator GetEnumerator() => map.GetEnumerator();
        IEnumerator<KeyValuePair<ushort, T>> IEnumerable<KeyValuePair<ushort, T>>.GetEnumerator() => map.GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => map.GetEnumerator();
    }
}
