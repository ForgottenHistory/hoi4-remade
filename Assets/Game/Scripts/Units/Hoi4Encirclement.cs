using System.Collections.Generic;
using Core;
using Hoi4.Map;

namespace Hoi4.Units
{
    /// <summary>
    /// GAME: which divisions are cut off from their country. HOI4 sends reinforcements (equipment and men) only to
    /// divisions connected to the capital: an encircled division waits out its pocket on what it holds while low
    /// supply wears it down. Without this a pocket of 34 Chinese divisions at 2-6% supply for five months stayed at
    /// full strength, refilled daily as fast as attrition took it.
    ///
    /// Connected: reachable from the capital by land through provinces the country controls or a country it isn't
    /// at war with and may walk in controls (Hoi4MovementRules.HasAccess: allies, access), or from one of its own or
    /// such a country's ports (supplied by sea; naval control not modelled). The capital is today's (Hoi4Capitals:
    /// it moves when taken); a country at peace, or controlling no capital at all, has nobody cut off. Worked out once
    /// a day per country at war, on first ask (from that hour's control), and saved.
    /// </summary>
    public static class Hoi4Encirclement
    {
        static int day = -1;
        static readonly Dictionary<ushort, HashSet<ushort>> reach = new Dictionary<ushort, HashSet<ushort>>();
        static int[] off;
        static ushort[] nbr;
        static ushort[] ctrl, owner;
        static ulong ctrlTick = ulong.MaxValue; // the tick the snapshot is of
        static Hoi4MovementRules rules;
        static GameState rulesState;

        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.SubsystemRegistration)]
        static void Reset() { day = -1; reach.Clear(); off = null; nbr = null; ctrl = owner = null; ctrlTick = ulong.MaxValue; rules = null; rulesState = null; }

        // The day's answers are saved: a country's reach is worked out on its first ask of the day, from the control
        // of that hour, so a load later that day keeps it rather than working it out from a later map.
        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.AfterSceneLoad)]
        static void FollowLoads()
        {
            if (!Hoi4.Hoi4Scenes.Active) return;
            Hoi4.SaveLoad.Hoi4Saves.Register("encirclement", 1, Save, Load, () => { day = -1; reach.Clear(); });
        }

        static void Save(System.IO.BinaryWriter w)
        {
            w.Write(day);
            var countries = new List<ushort>(reach.Keys);
            countries.Sort();
            w.Write(countries.Count);
            foreach (ushort c in countries)
            {
                w.Write(c);
                var set = reach[c];
                w.Write(set != null);
                if (set != null) Hoi4.SaveLoad.Hoi4SaveIO.WriteIds(w, set);
            }
        }

        static void Load(System.IO.BinaryReader r, int version)
        {
            reach.Clear();
            ctrl = owner = null; ctrlTick = ulong.MaxValue;
            day = r.ReadInt32();
            int n = r.ReadInt32();
            for (int i = 0; i < n; i++)
            {
                ushort c = r.ReadUInt16();
                HashSet<ushort> set = null;
                if (r.ReadBoolean()) { set = new HashSet<ushort>(); Hoi4.SaveLoad.Hoi4SaveIO.ReadIds(r, set); }
                reach[c] = set;
            }
        }

        /// <summary>The division stands on land its country can't reach from its capital (an encirclement).</summary>
        public static bool IsCutOff(GameState gameState, ushort unitId)
        {
            if (gameState?.Units == null || gameState.Diplomacy == null || gameState.Adjacencies == null || !gameState.Units.HasUnit(unitId)) return false;
            var unit = gameState.Units.GetUnit(unitId);
            ushort country = unit.countryID, at = unit.provinceID;
            if (country == 0 || Hoi4Regions.IsWater(at) || !gameState.Diplomacy.IsAtWar(country)) return false;
            int today = (int)(gameState.Time.CurrentTick / 24);
            if (today != day)
            {
                day = today;
                reach.Clear();
            }
            if (!reach.TryGetValue(country, out var set)) reach[country] = set = Reach(gameState, country);
            return set != null && !set.Contains(at);
        }

        static HashSet<ushort> Reach(GameState gameState, ushort country)
        {
            if (off == null) gameState.Adjacencies.GetCompactGraph(out off, out nbr);
            if (rules == null || rulesState != gameState) { rules = new Hoi4MovementRules(gameState); rulesState = gameState; }
            ulong now = gameState.Time.CurrentTick;
            if (ctrl == null || ctrlTick != now) { Hoi4Occupation.Snapshot(gameState, off.Length - 1, out ctrl, out owner); ctrlTick = now; }
            var diplomacy = gameState.Diplomacy;
            var ok = new Dictionary<(ushort, ushort), bool>();
            bool Walk(ushort p)
            {
                if (p >= ctrl.Length || Hoi4Regions.IsWater(p) || Hoi4Regions.IsImpassable(p)) return false;
                ushort c = ctrl[p];
                if (c == country) return true;
                if (c == 0) return false;
                var key = (owner[p], c);
                if (!ok.TryGetValue(key, out bool w))
                    ok[key] = w = !diplomacy.IsAtWar(country, c) && rules.HasAccess(country, owner[p]);
                return w;
            }
            ushort capital = Hoi4.Map.Hoi4Capitals.Of(gameState.Countries.GetCountryTag(country));
            if (capital == 0 || capital >= ctrl.Length || ctrl[capital] != country) return null; // no capital held (not moved yet today): nobody counted as cut off
            var set = new HashSet<ushort> { capital };
            var queue = new List<ushort> { capital };
            if (Hoi4.Supply.Hoi4Ports.Available)
                foreach (ushort p in Hoi4.Supply.Hoi4Ports.Ports) // sorted
                    if (Walk(p) && set.Add(p)) queue.Add(p);
            for (int i = 0; i < queue.Count; i++)
            {
                ushort p = queue[i];
                for (int k = off[p]; k < off[p + 1]; k++)
                {
                    ushort n = nbr[k];
                    if (!set.Contains(n) && Walk(n)) { set.Add(n); queue.Add(n); }
                }
            }
            return set;
        }
    }
}
