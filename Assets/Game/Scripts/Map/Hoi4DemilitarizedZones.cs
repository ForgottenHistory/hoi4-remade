using System.Collections;
using System.Collections.Generic;
using Hoi4.Scripts;
using UnityEngine;

namespace Hoi4.Map
{
    /// <summary>
    /// GAME (presentation): HOI4's demilitarized zones on the map, in every map mode: a red line along the outline of
    /// the zone as a whole (none between its states) with a soft halo, pulsing from thin and dim to thick and bright,
    /// drawn in place of the borders there. It is a border class: Hoi4BorderClassifier names the zone's outer arcs
    /// "dmz" from the snapshot kept here, and the visual style draws that class with Hoi4/DmzLine (the pulse runs on
    /// real time, so it goes on while the game is paused, as in HOI4).
    ///
    /// The snapshot is the zones' provinces as last read on the main thread (the classifier runs there): taken when
    /// the zones change (Hoi4Script.DemilitarizedVersion: set_demilitarized_zone, a load) while the game state can be
    /// read, after which the borders of the provinces that came in or went out are classified again.
    /// Prototype: Tools/prototypes/dmz/dmz_outline.py
    /// </summary>
    public sealed class Hoi4DemilitarizedZones : MonoBehaviour
    {
        static readonly HashSet<ushort> zone = new HashSet<ushort>();
        readonly HashSet<ushort> next = new HashSet<ushort>();
        readonly List<int> states = new List<int>();
        readonly List<ushort> changed = new List<ushort>();
        int builtVersion = -1;

        /// <summary>Whether the province is in a demilitarized zone, as last drawn (main thread).</summary>
        public static bool IsZone(ushort province) => zone.Contains(province);

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetZone() => zone.Clear();

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Spawn()
        {
            if (!Hoi4.Hoi4Scenes.Active) return; // not in other scenes (the engine's StarterKit scene)
            var go = new GameObject("Hoi4DemilitarizedZones");
            DontDestroyOnLoad(go);
            go.AddComponent<Hoi4DemilitarizedZones>();
        }

        IEnumerator Start()
        {
            enabled = false;
            while (Engine.ArchonEngine.Instance == null || Engine.ArchonEngine.Instance.BorderDispatcher == null
                   || !Hoi4Regions.Available || !Hoi4StateData.Available)
                yield return null;
            enabled = true;
        }

        void Update()
        {
            if (builtVersion == Hoi4Script.DemilitarizedVersion) return;
            if (!Core.Systems.SimulationThread.IsStateAvailable) return; // the hours are still running: next frame
            builtVersion = Hoi4Script.DemilitarizedVersion;

            Hoi4Script.DemilitarizedStates(states);
            next.Clear();
            foreach (int state in states)
                foreach (ushort p in Hoi4Regions.ProvincesOf(state))
                    next.Add(p);
            changed.Clear();
            foreach (ushort p in next) if (!zone.Contains(p)) changed.Add(p);
            foreach (ushort p in zone) if (!next.Contains(p)) changed.Add(p);
            if (changed.Count == 0) return;
            zone.Clear();
            zone.UnionWith(next);
            Engine.ArchonEngine.Instance.BorderDispatcher.ReclassifyBorders(changed.ToArray());
        }
    }
}
