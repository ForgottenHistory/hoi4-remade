using System.Collections.Generic;
using Core;
using Hoi4.SaveLoad;

namespace Hoi4.Map
{
    /// <summary>
    /// GAME: each country's capital as it is now. It starts at the history capital (Hoi4Regions.Capital); when the
    /// enemy takes it and the country fights on, it moves (daily check) to the province with the most victory
    /// points the country still controls, its own land with its core first (HOI4 moves the capital to its best
    /// remaining state). The move sticks: taking the old capital back doesn't move it home again. A country that
    /// controls nothing keeps the old one. Noted: "capital" / "moved".
    /// Scripts move it too (set_capital: SetState). remember_old_capital isn't kept.
    /// </summary>
    public static class Hoi4Capitals
    {
        static readonly SortedDictionary<string, ushort> moved = new SortedDictionary<string, ushort>(System.StringComparer.Ordinal);

        /// <summary>Counts every move of a capital, a load included (for the map icons).</summary>
        public static int Version { get; private set; }

        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.SubsystemRegistration)]
        static void Reset() { moved.Clear(); Version = 0; }

        /// <summary>The section "capitals": the capitals moved in play, by tag (the rest are the history's).</summary>
        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Register()
        {
            if (!Hoi4.Hoi4Scenes.Active) return;
            Hoi4.SaveLoad.Hoi4Saves.Register("capitals", 1,
                w => w.WriteMap(moved, Hoi4.SaveLoad.Hoi4SaveIO.Str, Hoi4.SaveLoad.Hoi4SaveIO.U16),
                (r, version) => { r.ReadMap(moved, Hoi4.SaveLoad.Hoi4SaveIO.ReadStr, Hoi4.SaveLoad.Hoi4SaveIO.ReadU16); Version++; },
                missing: () => { moved.Clear(); Version++; });
        }

        /// <summary>The country's capital province now (0 when unknown).</summary>
        public static ushort Of(string tag) =>
            tag != null && moved.TryGetValue(tag, out ushort p) ? p : Hoi4Regions.Capital(tag);

        /// <summary>Move the country's capital to a state (HOI4 set_capital): its province with the most victory
        /// points, the lower id on a tie. False for a state without provinces.</summary>
        public static bool SetState(GameState gameState, string tag, int state)
        {
            var war = Hoi4.War.Hoi4War.Instance;
            ushort best = 0;
            int bestVp = -1;
            foreach (ushort p in Hoi4Regions.ProvincesOf(state)) // sorted
            {
                if (Hoi4Regions.IsWater(p)) continue;
                int vp = war != null ? war.VictoryPoints(p) : 0;
                if (vp > bestVp) { bestVp = vp; best = p; }
            }
            if (best == 0 || tag == null) return false;
            ushort old = Of(tag);
            moved[tag] = best;
            Version++;
            ushort country = gameState?.Countries != null ? gameState.Countries.GetCountryIdFromTag(tag) : (ushort)0;
            Core.Recording.SessionRecorder.Note("capital", "set", country, 0, best, old, $"set_capital: state {state}, province {best}");
            return true;
        }

        /// <summary>Daily: capitals in enemy hands move to the country's best remaining victory point.</summary>
        public static void SimulateDay(GameState gameState)
        {
            if (gameState?.Countries == null || gameState.Provinces == null) return;
            var war = Hoi4.War.Hoi4War.Instance;
            List<(string tag, ushort country, ushort old)> lost = null;
            foreach (var kv in Hoi4Regions.Capitals) // tag order
            {
                string tag = kv.Key;
                ushort country = gameState.Countries.GetCountryIdFromTag(tag);
                if (country == 0) continue;
                ushort capital = Of(tag);
                if (capital == 0 || Hoi4.Units.Hoi4Occupation.ControllerOf(gameState, capital) == country) continue;
                if (!gameState.Diplomacy.IsAtWar(country)) continue; // annexed or handed over in a peace: not a war loss
                (lost ??= new List<(string, ushort, ushort)>()).Add((tag, country, capital));
            }
            if (lost == null) return;
            foreach (var (tag, country, old) in lost)
            {
                ushort best = 0;
                long bestScore = long.MinValue;
                foreach (int state in Hoi4Regions.States) // sorted
                {
                    var info = Hoi4StateData.Get(state);
                    bool core = info != null && info.Cores.Contains(tag);
                    foreach (ushort p in Hoi4Regions.ProvincesOf(state)) // sorted
                    {
                        if (Hoi4Regions.IsWater(p) || Hoi4.Units.Hoi4Occupation.ControllerOf(gameState, p) != country) continue;
                        bool own = gameState.Provinces.GetProvinceOwner(p) == country;
                        int vp = war != null ? war.VictoryPoints(p) : 0;
                        // own core land first, then own land, then held land; the most victory points; the lower id
                        long score = ((own && core ? 2L : own ? 1L : 0L) << 40) + ((long)vp << 16) - p;
                        if (score > bestScore) { bestScore = score; best = p; }
                    }
                }
                if (best == 0) continue; // controls nothing: keeps the old capital
                moved[tag] = best;
                Version++;
                Core.Recording.SessionRecorder.Note("capital", "moved", country, 0, best, old,
                    $"capital {old} taken: moved to {best} ({(war != null ? war.VictoryPoints(best) : 0)} victory points)");
            }
        }
    }
}
