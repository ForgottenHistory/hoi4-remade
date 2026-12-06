using System.Collections.Generic;
using Core;
using Hoi4.Map;
using Hoi4.Units;
using Hoi4.SaveLoad;

namespace Hoi4.War
{
    /// <summary>
    /// GAME: who holds a state's land, cores and claims, as scripts and peace deals change them.
    /// - Cores: the start's (Hoi4StateData's StateInfo.Cores, reloaded each session), changed by AddCore / RemoveCore.
    /// - Claims: none at the start (HOI4's history has a few; the converter doesn't read them yet), AddClaim /
    ///   RemoveClaim. Nothing reads claims but scripts (is_claimed_by) yet: war goals would.
    /// - TransferState: the state's land to a country, owned and controlled (HOI4's transfer_state). Divisions left
    ///   on land their country may not be on go home (SendHome, as after a peace conference).
    /// All changes go to the recording (`territory` notes). Saved as the section "territory" (with the state data's
    /// cores, resources and victory points).
    /// </summary>
    public static class Hoi4Territory
    {
        static readonly Dictionary<int, HashSet<string>> claims = new Dictionary<int, HashSet<string>>();

        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.SubsystemRegistration)]
        static void Reset() => claims.Clear();

        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Register()
        {
            if (!Hoi4.Hoi4Scenes.Active) return;
            Hoi4.SaveLoad.Hoi4Saves.Register("territory", 1, Save, Load, Missing);
        }

        // --- Save and load (Docs/save-load.md) ------------------------------------------------------------------
        // The section "territory": claims, and every state's cores, resources and victory points as they are now
        // (the state data starts from the files each session; scripts and peace deals change them in play). Ownership
        // and control are the engine's provinces.

        static void Save(System.IO.BinaryWriter w)
        {
            var states = new List<int>();
            foreach (var kv in claims) if (kv.Value.Count > 0) states.Add(kv.Key);
            states.Sort();
            w.Write(states.Count);
            foreach (int s in states) { w.Write(s); w.WriteSet(claims[s]); }

            var all = new List<int>();
            foreach (int s in Hoi4Regions.States) if (Hoi4StateData.Get(s) != null) all.Add(s);
            w.Write(all.Count);
            foreach (int s in all)
            {
                var info = Hoi4StateData.Get(s);
                w.Write(s);
                w.WriteStrings(info.Cores);   // in the order gained
                w.WriteMap(info.Resources, Hoi4.SaveLoad.Hoi4SaveIO.Str, Hoi4.SaveLoad.Hoi4SaveIO.I32);
                w.WriteMap(info.VictoryPoints, Hoi4.SaveLoad.Hoi4SaveIO.I32, Hoi4.SaveLoad.Hoi4SaveIO.I32);
            }
        }

        static void Load(System.IO.BinaryReader r, int version)
        {
            claims.Clear();
            int n = r.ReadInt32();
            for (int i = 0; i < n; i++)
            {
                int s = r.ReadInt32();
                var set = new HashSet<string>();
                r.ReadSet(set);
                if (Hoi4StateData.Get(s) != null) claims[s] = set;
                else ArchonLogger.LogWarning($"Hoi4Territory: claims on state {s}, which the map no longer has: dropped", "game_war");
            }

            var cores = new List<string>();
            var resources = new Dictionary<string, int>();
            var vps = new Dictionary<int, int>();
            n = r.ReadInt32();
            int missing = 0;
            for (int i = 0; i < n; i++)
            {
                int s = r.ReadInt32();
                cores.Clear();
                r.ReadStrings(cores);
                r.ReadMap(resources, Hoi4.SaveLoad.Hoi4SaveIO.ReadStr, Hoi4.SaveLoad.Hoi4SaveIO.ReadI32);
                r.ReadMap(vps, Hoi4.SaveLoad.Hoi4SaveIO.ReadI32, Hoi4.SaveLoad.Hoi4SaveIO.ReadI32);
                var info = Hoi4StateData.Get(s);
                if (info == null) { missing++; continue; }
                info.Cores.Clear(); info.Cores.AddRange(cores);
                info.Resources.Clear(); foreach (var kv in resources) info.Resources[kv.Key] = kv.Value;
                info.VictoryPoints.Clear(); foreach (var kv in vps) info.VictoryPoints[kv.Key] = kv.Value;
            }
            if (missing > 0)
                ArchonLogger.LogWarning($"Hoi4Territory: {missing} saved states the map no longer has: skipped", "game_war");
        }

        /// <summary>A save without the section: no claims; cores, resources and victory points stay as they are (none
        /// would be wrong), so a save older than the section keeps the start's.</summary>
        static void Missing()
        {
            claims.Clear();
            ArchonLogger.LogWarning("Hoi4Territory: the save has no territory section: cores, resources and victory points kept as they are", "game_war");
        }

        public static bool IsCore(int state, string tag)
        {
            var info = Hoi4StateData.Get(state);
            return info != null && !string.IsNullOrEmpty(tag) && info.Cores.Contains(tag);
        }

        public static void AddCore(int state, string tag)
        {
            var info = Hoi4StateData.Get(state);
            if (info == null || string.IsNullOrEmpty(tag) || info.Cores.Contains(tag)) return;
            info.Cores.Add(tag);
            Note("core", tag, state, "added");
        }

        public static void RemoveCore(int state, string tag)
        {
            var info = Hoi4StateData.Get(state);
            if (info != null && tag != null && info.Cores.Remove(tag)) Note("core", tag, state, "removed");
        }

        public static bool IsClaimedBy(int state, string tag) =>
            tag != null && claims.TryGetValue(state, out var set) && set.Contains(tag);

        /// <summary>The tags claiming the state.</summary>
        public static IEnumerable<string> ClaimsOn(int state) =>
            claims.TryGetValue(state, out var set) ? set : (IEnumerable<string>)System.Array.Empty<string>();

        public static void AddClaim(int state, string tag)
        {
            if (string.IsNullOrEmpty(tag) || Hoi4StateData.Get(state) == null) return;
            if (!claims.TryGetValue(state, out var set)) claims[state] = set = new HashSet<string>();
            if (set.Add(tag)) Note("claim", tag, state, "added");
        }

        public static void RemoveClaim(int state, string tag)
        {
            if (tag != null && claims.TryGetValue(state, out var set) && set.Remove(tag)) Note("claim", tag, state, "removed");
        }

        /// <summary>Give a state's land to a country, owned and controlled (HOI4's transfer_state), and send home the
        /// divisions that may no longer be there. For the simulation only (a command or the daily tick).</summary>
        public static void TransferState(GameState gameState, int state, ushort to, string reason)
        {
            if (gameState == null || to == 0) return;
            var provinces = gameState.Provinces;
            var changed = new HashSet<ushort>();
            ushort from = 0;
            foreach (ushort p in Hoi4Regions.ProvincesOf(state))
            {
                ushort owner = provinces.GetProvinceOwner(p);
                if (owner == to && provinces.GetProvinceController(p) == to) continue;
                if (from == 0) from = owner;
                provinces.SetProvinceOwner(p, to);
                provinces.SetProvinceController(p, to);
                changed.Add(p);
            }
            if (changed.Count == 0) return;
            int sent = SendHome(gameState, changed, 0);
            Core.Recording.SessionRecorder.Note("territory", "transfer", to, 0, 0, from,
                $"state {state} from {gameState.Countries.GetCountryTag(from)} ({reason}); {sent} divisions sent home");
        }

        /// <summary>
        /// HOI4 after land changes hands: a division left on it (or on a loser's remaining land) that its country may
        /// not be on (not its own, an ally's, an enemy's, nor with military access; Hoi4MovementRules) can't get out,
        /// so it goes to its capital (or, without the capital, its lowest-id province). Units in id order. Elsewhere
        /// divisions stay (garrisons stationed abroad at the start, whose access isn't modelled).
        /// </summary>
        public static int SendHome(GameState gameState, HashSet<ushort> changed, ushort loser)
        {
            var units = gameState.Units;
            var rules = new Hoi4MovementRules(gameState);
            var all = new List<ushort>();
            if (Hoi4Divisions.Instance != null) all.AddRange(Hoi4Divisions.Instance.All.Keys);
            all.Sort();
            var home = new Dictionary<ushort, ushort>();
            int sent = 0;
            foreach (ushort u in all)
            {
                if (!units.HasUnit(u)) continue;
                var unit = units.GetUnit(u);
                ushort owner = gameState.Provinces.GetProvinceOwner(unit.provinceID);
                if ((loser == 0 || owner != loser) && !changed.Contains(unit.provinceID)) continue;
                if (unit.countryID == owner || (loser != 0 && unit.countryID == loser)) continue;
                if (rules.HasAccess(unit.countryID, owner)) continue;
                if (!home.TryGetValue(unit.countryID, out ushort to)) home[unit.countryID] = to = HomeOf(gameState, unit.countryID);
                if (to == 0) continue;
                units.MovementQueue.CancelMovement(u);
                units.MoveUnit(u, to);
                sent++;
                Core.Recording.SessionRecorder.Note("war", "sent_home", unit.countryID, u, to, unit.provinceID, "no access after the land changed hands");
            }
            return sent;
        }

        static ushort HomeOf(GameState gameState, ushort country)
        {
            ushort capital = Hoi4.Map.Hoi4Capitals.Of(gameState.Countries.GetCountryTag(country));
            if (capital != 0 && gameState.Provinces.GetProvinceOwner(capital) == country) return capital;
            foreach (int s in Hoi4Regions.States)
                foreach (ushort p in Hoi4Regions.ProvincesOf(s))
                    if (gameState.Provinces.GetProvinceOwner(p) == country && !Hoi4Regions.IsWater(p)) return p;
            return 0;
        }

        static void Note(string kind, string tag, int state, string what) =>
            Core.Recording.SessionRecorder.Note("territory", kind, 0, 0, 0, 0, $"{tag} {what} state {state}");
    }
}
