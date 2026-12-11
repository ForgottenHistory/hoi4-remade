using System;
using System.Collections;
using System.Collections.Generic;
using Core;
using Core.Systems;
using Core.Units;
using Hoi4.Map;
using Hoi4.SaveLoad;
using Hoi4.Units;
using UnityEngine;
using FP = Core.Data.FixedPoint64;

namespace Hoi4.War
{
    /// <summary>
    /// GAME: HOI4 war outcome: war participation, surrender progress and capitulation. Prototype and the
    /// numbers behind them: Tools/prototypes/peace/peace_conference.py.
    /// - War participation points, per country against each enemy (common/defines NMilitary / NDiplomacy):
    ///   0.1 per strength point of damage dealt (WAR_SCORE_LAND_DAMAGE_FACTOR), 0.5 per 1,000 casualties inflicted
    ///   (WAR_SCORE_LOSSES_RATIO), and for every province taken 0.2 per victory point (VICTORY_POINT_WORTH_FACTOR_WARSCORE)
    ///   plus 0.2 x its share of its state's value (PROVINCE_WORTH_FROM_STATE_VALUE_FACTOR_WARSCORE). A winner's
    ///   participation is its share of all the winners' points against the loser.
    /// - Surrender progress: the share of a country's victory points held by enemies, over the surrender limit
    ///   (BASE_SURRENDER_LIMIT 0.8). Without victory points, provinces count instead.
    /// - Capitulation at 100%, once the war is 7 days old (DAYS_OF_WAR_BEFORE_SURRENDER): the loser's divisions
    ///   disband and its land comes under the enemy it capitulates to. If a major on its side fights on
    ///   (Hoi4Diplomacy.SideFightsOn), that's all for now: it stays in the war, occupied. Otherwise a peace conference
    ///   opens among everyone at war with it (Hoi4PeaceConference), and the allies it fought beside that had
    ///   capitulated get theirs too, one after another. With the player among the winners the game pauses for the
    ///   conference screen; otherwise the AI decides it at once.
    /// Daily from Hoi4Simulation, countries and wars in id order: the same on every machine.
    /// </summary>
    public sealed class Hoi4War : MonoBehaviour
    {
        public static readonly FP DamageFactor = FP.FromFraction(1, 10);
        public static readonly FP LossesPerThousand = FP.Half;
        public static readonly FP VictoryPointWorth = FP.FromFraction(2, 10);
        public static readonly FP StateValueWorth = FP.FromFraction(2, 10);
        public static readonly FP SurrenderLimit = FP.FromFraction(8, 10);
        static readonly FP NoCoresLimitFactor = FP.FromFraction(7, 10); // SURRENDER_LIMIT_MULT_FOR_COUNTRIES_WITH_NO_CORES
        public const int DaysBeforeSurrender = 7;

        public static Hoi4War Instance { get; private set; }

        GameState gameState;
        IDisposable[] subscriptions;
        readonly Dictionary<(ushort country, ushort enemy), FP> points = new Dictionary<(ushort, ushort), FP>();
        readonly Dictionary<(ushort, ushort), int> warStart = new Dictionary<(ushort, ushort), int>(); // (low id, high id) -> day
        readonly Dictionary<ushort, int> victoryPoints = new Dictionary<ushort, int>();
        // capitulated countries whose conference is still to come (their side lost), in order
        readonly List<ushort> pendingConferences = new List<ushort>();
        int day;

        /// <summary>The player's conference, open while the conference screen shows.</summary>
        public Hoi4PeaceConference Conference { get; private set; }
        public event Action<Hoi4PeaceConference> ConferenceOpened;
        // Presentation listens: raised on the main thread, after the hours that caused it (SimulationThread.PostToMain)
        void RaiseConferenceOpened(Hoi4PeaceConference conference) => Core.Systems.SimulationThread.PostToMain(() => ConferenceOpened?.Invoke(conference));
        public event Action ConferenceClosed;
        // Presentation listens: raised on the main thread, after the hours that caused it (SimulationThread.PostToMain)
        void RaiseConferenceClosed() => Core.Systems.SimulationThread.PostToMain(() => ConferenceClosed?.Invoke());
        bool resumeAfterConference;

        public bool IsReady => gameState != null;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Spawn()
        {
            if (!Hoi4.Hoi4Scenes.Active) return; // not in other scenes (the engine's StarterKit scene)
            var go = new GameObject("Hoi4War");
            DontDestroyOnLoad(go);
            go.AddComponent<Hoi4War>();
        }

        void Awake() => Instance = this;

        void OnDestroy()
        {
            Hoi4.SaveLoad.Hoi4Saves.Loaded -= AfterLoad;
            if (subscriptions != null) foreach (var s in subscriptions) s?.Dispose();
            if (ownedBuffer.IsCreated) ownedBuffer.Dispose();
            if (Instance == this) Instance = null;
        }

        IEnumerator Start()
        {
            while (Engine.ArchonEngine.Instance == null || Engine.ArchonEngine.Instance.GameState == null
                   || Engine.ArchonEngine.Instance.GameState.Diplomacy == null || !Hoi4StateData.Available || !Hoi4Regions.Available)
                yield return null;
            gameState = Engine.ArchonEngine.Instance.GameState;
            foreach (int s in Hoi4Regions.States)
            {
                var info = Hoi4StateData.Get(s);
                if (info == null) continue;
                foreach (var kv in info.VictoryPoints) victoryPoints[(ushort)kv.Key] = kv.Value;
            }
            // synchronous: in order with the hour (the queued event comes after however many hours a frame ran)
            var provinces = gameState.Provinces;
            provinces.ControllerChanged += OnControllerChanged;
            subscriptions = new IDisposable[] { new Hoi4Unhook(() => provinces.ControllerChanged -= OnControllerChanged) };
            Hoi4.SaveLoad.Hoi4Saves.Register("war", 1, Save, Load, Missing);
            Hoi4.SaveLoad.Hoi4Saves.Loaded += AfterLoad;
        }

        static ushort Player => StarterKit.Initializer.Instance?.PlayerState?.PlayerCountryId ?? 0;

        /// <summary>A province's victory points (0 when none).</summary>
        public int VictoryPoints(ushort province) => victoryPoints.TryGetValue(province, out int v) ? v : 0;

        /// <summary>Counts every change to the victory points (for the map icons).</summary>
        public int VictoryPointsVersion { get; private set; }

        /// <summary>A province's victory points changed in play (add_victory_points; the state data holds them too).</summary>
        public void SetVictoryPoints(ushort province, int value)
        {
            if (value > 0) victoryPoints[province] = value; else victoryPoints.Remove(province);
            VictoryPointsVersion++;
        }

        // --- Save and load (Docs/save-load.md) -----------------------------------------------------------
        // The section "war": the day count, participation points, war start days and the conferences still to come.
        // Saving is not allowed while the player's conference is open, so the open conference isn't saved. Victory
        // points are the state data's (the section "territory"): taken again from it after a load.

        void Save(System.IO.BinaryWriter w)
        {
            w.Write(day);
            w.WriteMap(points, (bw, k) => { bw.Write(k.country); bw.Write(k.enemy); }, Hoi4.SaveLoad.Hoi4SaveIO.Fixed);
            w.WriteMap(warStart, (bw, k) => { bw.Write(k.Item1); bw.Write(k.Item2); }, Hoi4.SaveLoad.Hoi4SaveIO.I32);
            w.Write(pendingConferences.Count);
            foreach (ushort c in pendingConferences) w.Write(c);
        }

        void Load(System.IO.BinaryReader r, int version)
        {
            CloseConference();
            day = r.ReadInt32();
            r.ReadMap(points, br => (br.ReadUInt16(), br.ReadUInt16()), Hoi4.SaveLoad.Hoi4SaveIO.ReadFixed);
            r.ReadMap(warStart, br => (br.ReadUInt16(), br.ReadUInt16()), Hoi4.SaveLoad.Hoi4SaveIO.ReadI32);
            pendingConferences.Clear();
            int n = r.ReadInt32();
            for (int i = 0; i < n; i++) pendingConferences.Add(r.ReadUInt16());
        }

        /// <summary>A save without the section: no points and no conferences to come; the wars count their days
        /// from the next day (as if just declared).</summary>
        void Missing()
        {
            CloseConference();
            points.Clear();
            warStart.Clear();
            pendingConferences.Clear();
        }

        /// <summary>A load while the player's conference is open (from the escape menu): the loaded game has none.</summary>
        void CloseConference()
        {
            if (Conference == null) return;
            Conference = null;
            resumeAfterConference = false;
            RaiseConferenceClosed();
        }

        void AfterLoad()
        {
            victoryPoints.Clear();
            foreach (int s in Hoi4Regions.States)
            {
                var info = Hoi4StateData.Get(s);
                if (info == null) continue;
                foreach (var kv in info.VictoryPoints) victoryPoints[(ushort)kv.Key] = kv.Value;
            }
            VictoryPointsVersion++;
        }

        // --- War participation --------------------------------------------------------------------------

        /// <summary>Combat (Hoi4Combat, hourly): the damage one side's front did to the other's. Shared evenly over the
        /// dealers' and the victims' divisions, by country pair.</summary>
        public void CreditDamage(List<Hoi4Division> dealers, List<Hoi4Division> victims, FP strength, FP men)
        {
            if (gameState == null || dealers.Count == 0 || victims.Count == 0) return;
            FP total = strength * DamageFactor + men / 1000 * LossesPerThousand;
            if (total <= FP.Zero) return;
            FP each = total / (dealers.Count * victims.Count);
            var units = gameState.Units;
            foreach (var a in dealers)
            {
                if (!units.HasUnit(a.UnitId)) continue;
                ushort ca = units.GetUnit(a.UnitId).countryID;
                foreach (var v in victims)
                {
                    if (!units.HasUnit(v.UnitId)) continue;
                    Add(ca, units.GetUnit(v.UnitId).countryID, each);
                }
            }
        }

        void OnControllerChanged(ushort province, ushort oldController, ushort newController)
        {
            if (oldController == 0 || newController == 0 || oldController == newController) return;
            if (!gameState.Diplomacy.IsAtWar(newController, oldController)) return;
            int state = Hoi4Regions.State(province);
            var info = Hoi4StateData.Get(state);
            int provinces = Math.Max(1, Hoi4Regions.ProvincesOf(state).Count);
            FP worth = VictoryPointWorth * VictoryPoints(province)
                       + (info != null ? StateValueWorth * FP.FromDouble(info.Value) / provinces : FP.Zero);
            Add(newController, oldController, worth);
        }

        void Add(ushort country, ushort enemy, FP v)
        {
            if (country == enemy || v <= FP.Zero) return;
            points[(country, enemy)] = (points.TryGetValue((country, enemy), out FP p) ? p : FP.Zero) + v;
        }

        /// <summary>A country's participation points against an enemy.</summary>
        public FP Points(ushort country, ushort enemy) => points.TryGetValue((country, enemy), out FP p) ? p : FP.Zero;

        /// <summary>Each winner's share of the war against the loser (equal shares when nobody scored). Winners in id order.</summary>
        public List<(ushort country, FP share)> Participation(ushort loser, List<ushort> winners)
        {
            var result = new List<(ushort, FP)>();
            FP sum = FP.Zero;
            foreach (ushort w in winners) sum += Points(w, loser);
            foreach (ushort w in winners)
                result.Add((w, sum > FP.Zero ? Points(w, loser) / sum : FP.One / winners.Count));
            return result;
        }

        // --- Surrender ----------------------------------------------------------------------------------

        /// <summary>Surrender progress, 0..1 (capitulation at 1): the share of the victory points in the country's
        /// owned core territory its enemies hold, over the surrender limit (colonies and annexed land don't count, so
        /// France falls with France). A country owning no cores counts all its land, against the limit x 0.7
        /// (SURRENDER_LIMIT_MULT_FOR_COUNTRIES_WITH_NO_CORES). Without victory points, provinces count.</summary>
        Unity.Collections.NativeList<ushort> ownedBuffer;

        public FP SurrenderProgress(ushort country)
        {
            if (!ownedBuffer.IsCreated) ownedBuffer = new Unity.Collections.NativeList<ushort>(1024, Unity.Collections.Allocator.Persistent);
            if (gameState == null || country == 0) return FP.Zero;
            var diplomacy = gameState.Diplomacy;
            string tag = gameState.Countries.GetCountryTag(country);
            // the engine's owner->provinces reverse index: only this country's provinces, not the whole map
            ownedBuffer.Clear();
            gameState.Provinces.GetCountryProvinces(country, ownedBuffer);
            // [0] core territory, [1] all of it: victory points, held VP, provinces, held provinces
            var sums = new int[2, 4];
            for (int i = 0; i < ownedBuffer.Length; i++)
            {
                ushort p = ownedBuffer[i];
                if (Hoi4Regions.IsWater(p)) continue;
                ushort c = Hoi4Occupation.ControllerOf(gameState, p);
                bool enemy = c != country && diplomacy.IsAtWar(country, c);
                int vp = VictoryPoints(p);
                var info = Hoi4StateData.Get(Hoi4Regions.State(p));
                bool core = info == null || info.Cores.Contains(tag); // no state data: everything counts
                for (int k = core ? 0 : 1; k < 2; k++)
                {
                    sums[k, 0] += vp; sums[k, 2]++;
                    if (enemy) { sums[k, 1] += vp; sums[k, 3]++; }
                }
            }
            int which = sums[0, 2] > 0 ? 0 : 1;
            FP limit = which == 0 ? SurrenderLimit : SurrenderLimit * NoCoresLimitFactor;
            int total = sums[which, 0], held = sums[which, 1];
            if (total == 0) { total = sums[which, 2]; held = sums[which, 3]; }
            if (total == 0) return FP.Zero;
            return FP.Min(FP.One, FP.FromInt(held) / total / limit);
        }

        /// <summary>Daily, from Hoi4Simulation: war start dates, then capitulations.</summary>
        public void SimulateDay()
        {
            if (gameState == null || Conference != null) return; // nothing new while the player decides a peace
            Hoi4ImpassableControl.SimulateDay(gameState); // impassable land follows whoever holds most of its border
            day++;
            var wars = gameState.Diplomacy.GetAllWars();
            var current = new HashSet<(ushort, ushort)>();
            foreach (var (a, b) in wars)
            {
                var key = a < b ? (a, b) : (b, a);
                current.Add(key);
                if (!warStart.ContainsKey(key)) warStart[key] = day;
            }
            foreach (var key in new List<(ushort, ushort)>(warStart.Keys))
                if (!current.Contains(key)) { warStart.Remove(key); points.Remove((key.Item1, key.Item2)); points.Remove((key.Item2, key.Item1)); }

            // conferences of sides that lost, one a day at most while the player's is open
            while (pendingConferences.Count > 0)
            {
                ushort loser = pendingConferences[0];
                pendingConferences.RemoveAt(0);
                if (!gameState.Diplomacy.IsAtWar(loser)) continue;
                OpenConference(loser);
                if (Conference != null) return;
            }

            var atWar = new SortedSet<ushort>();
            foreach (var (a, b) in current) { atWar.Add(a); atWar.Add(b); }
            foreach (ushort c in atWar)
            {
                if (Hoi4.Diplomacy.Hoi4Diplomacy.HasCapitulated(c)) continue; // already down, waiting for its side
                if (SurrenderProgress(c) < FP.One) continue;
                bool oldEnough = false;
                foreach (var kv in warStart)
                    if ((kv.Key.Item1 == c || kv.Key.Item2 == c) && day - kv.Value >= DaysBeforeSurrender) { oldEnough = true; break; }
                if (!oldEnough) continue;
                Capitulate(c);
                if (Conference != null) return; // the player's conference first; others on later days
            }
        }

        void Capitulate(ushort loser)
        {
            if (Hoi4.Diplomacy.Hoi4CivilWars.OnCapitulation(loser)) return; // a civil war: annexed, no conference
            var winners = new List<ushort>();
            foreach (var (a, b) in gameState.Diplomacy.GetAllWars())
            {
                if (a == loser && !winners.Contains(b)) winners.Add(b);
                if (b == loser && !winners.Contains(a)) winners.Add(a);
            }
            winners.Sort();
            if (winners.Count == 0) return;

            CapitulateArmy(loser, winners);
            var diplomacy = Hoi4.Diplomacy.Hoi4Diplomacy.IsReady;
            if (diplomacy && Hoi4.Diplomacy.Hoi4Diplomacy.SideFightsOn(loser))
            {
                // a major beside it fights on: no peace yet, it waits occupied in the war
                Hoi4.Diplomacy.Hoi4Diplomacy.MarkCapitulated(loser);
                Core.Recording.SessionRecorder.Note("war", "capitulated", loser, 0, 0, 0,
                    $"its side fights on ({string.Join(" ", Hoi4.Diplomacy.Hoi4Diplomacy.FightingAllies(loser).ConvertAll(Hoi4.Diplomacy.Hoi4Diplomacy.Tag))}): no conference yet");
                return;
            }
            // its side has lost: the allies that capitulated before it, and those left without a major to fight beside,
            // get their conferences after its own
            if (diplomacy)
                foreach (ushort ally in SideMembers(loser))
                {
                    if (ally == loser || pendingConferences.Contains(ally)) continue;
                    if (!Hoi4.Diplomacy.Hoi4Diplomacy.HasCapitulated(ally) && Hoi4.Diplomacy.Hoi4Diplomacy.SideFightsOn(ally)) continue;
                    if (!Hoi4.Diplomacy.Hoi4Diplomacy.HasCapitulated(ally))
                    {
                        if (Hoi4.Diplomacy.Hoi4Diplomacy.IsMajor(ally) || !Hoi4.Diplomacy.Hoi4Diplomacy.Exists(ally)) continue;
                        // a minor left on a side whose majors are all down surrenders too
                        var enemies = gameState.Diplomacy.GetEnemies(ally);
                        enemies.Sort();
                        CapitulateArmy(ally, enemies);
                        Hoi4.Diplomacy.Hoi4Diplomacy.MarkCapitulated(ally);
                    }
                    pendingConferences.Add(ally);
                }
            OpenConference(loser);
        }

        /// <summary>The countries on the loser's side of its wars, in id order.</summary>
        List<ushort> SideMembers(ushort loser)
        {
            var set = new SortedSet<ushort>();
            foreach (var w in Hoi4.Diplomacy.Hoi4Diplomacy.WarsOf(loser))
                foreach (ushort m in w.SideOf(loser)) set.Add(m);
            return new List<ushort>(set);
        }

        /// <summary>A capitulation: the army disbands and the land comes under the enemy it capitulates to.</summary>
        void CapitulateArmy(ushort loser, List<ushort> winners)
        {
            if (winners.Count == 0) return;
            // Its army is gone
            var divisions = Hoi4Divisions.Instance;
            var units = gameState.Units.GetCountryUnits(loser);
            units.Sort();
            foreach (ushort u in units)
            {
                divisions?.Remove(u);
                gameState.Units.DisbandUnit(u, DestructionReason.Event);
            }

            // HOI4: a capitulating country hands its land to the enemy it capitulates to (the winner holding its
            // capital, else the one with the most participation), so the whole country is on the table
            var participation = Participation(loser, winners);
            ushort recipient = CapitulatesTo(loser, participation);
            var provinceSystem = gameState.Provinces;
            foreach (int s in Hoi4Regions.States)
                foreach (ushort p in Hoi4Regions.ProvincesOf(s))
                {
                    if (provinceSystem.GetProvinceOwner(p) != loser) continue;
                    ushort c = Hoi4Occupation.ControllerOf(gameState, p);
                    if (!winners.Contains(c)) provinceSystem.SetProvinceController(p, recipient);
                }

            Core.Recording.SessionRecorder.Note("war", "capitulated", loser, 0, 0, recipient,
                $"{units.Count} divisions disbanded, land to {gameState.Countries.GetCountryTag(recipient)}");
            // ROOT the capitulated country, FROM the winner it capitulated to
            Hoi4.Events.Hoi4OnActions.Queue("on_capitulation_immediate", loser, recipient);
            Hoi4.Events.Hoi4OnActions.Queue("on_capitulation", loser, recipient);
        }

        /// <summary>The peace conference about a loser, among everyone at war with it.</summary>
        void OpenConference(ushort loser)
        {
            var winners = new List<ushort>(gameState.Diplomacy.GetEnemies(loser));
            winners.Sort();
            if (winners.Count == 0) return;
            var participation = Participation(loser, winners);
            // every winner against the loser: ROOT the winner, FROM the loser
            foreach (ushort w in winners) Hoi4.Events.Hoi4OnActions.Queue("on_before_peace_conference_start", w, loser);
            var conference = new Hoi4PeaceConference(gameState, loser, participation);
            foreach (ushort w in winners) Hoi4.Events.Hoi4OnActions.Queue("on_peaceconference_started", w, loser);
            Core.Recording.SessionRecorder.Note("war", "conference", loser, 0, 0, 0, conference.Describe());
            ushort player = Player;
            if (player != 0 && winners.Contains(player))
            {
                Conference = conference;
                var time = gameState.Time;
                resumeAfterConference = !time.IsPaused;
                if (!time.IsPaused) time.PauseTime();
                RaiseConferenceOpened(conference);
            }
            else
            {
                conference.Conclude(new List<(int, ushort)>());
            }
        }

        /// <summary>Who the loser capitulates to: the winner holding its capital, else the one with the most
        /// participation (ties: the lower id).</summary>
        ushort CapitulatesTo(ushort loser, List<(ushort country, FP share)> participation)
        {
            ushort capital = Hoi4.Map.Hoi4Capitals.Of(gameState.Countries.GetCountryTag(loser));
            if (capital != 0)
            {
                ushort holder = Hoi4Occupation.ControllerOf(gameState, capital);
                foreach (var w in participation) if (w.country == holder) return holder;
            }
            ushort best = participation[0].country;
            FP most = participation[0].share;
            foreach (var w in participation) if (w.share > most) { most = w.share; best = w.country; }
            return best;
        }

        /// <summary>PeaceDealCommand: the player's demands; the AI winners make theirs, the deal is carried out.</summary>
        public void ConcludeConference(ushort loser, List<(int state, ushort taker)> demands)
        {
            var conference = Conference;
            if (conference == null || conference.Loser != loser) return;
            conference.Conclude(demands);
            Conference = null;
            RaiseConferenceClosed();
            if (resumeAfterConference && gameState.Time.IsPaused) gameState.Time.TogglePause();
            resumeAfterConference = false;
        }
    }
}
