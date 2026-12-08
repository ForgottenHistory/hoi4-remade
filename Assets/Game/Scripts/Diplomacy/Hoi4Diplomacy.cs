using System.Collections.Generic;
using Core;
using Hoi4.Modifiers;
using FP = Core.Data.FixedPoint64;

namespace Hoi4.Diplomacy
{
    /// <summary>
    /// GAME: HOI4's diplomacy (Docs/diplomacy.md): wars with sides and war goals, justification, factions, subjects,
    /// guarantees, pacts, military access and one-way opinion. The engine keeps the pairs everything else reads
    /// (at war, allied, pact, guarantee, access); this keeps HOI4's structure and brings the engine's pairs in line
    /// with it (SyncWars, SyncAlliances):
    /// - two countries are at engine war while any war has them on opposite sides;
    /// - two countries are engine allies while they share a faction or one is the other's subject (military access,
    ///   ports and "friendly" in combat come with that).
    /// Changes come from commands (Hoi4DiplomacyCommands), script effects (Hoi4Script), the daily tick and the
    /// war system (capitulation, peace). All of it runs in the simulation, in id order: the same on every machine.
    /// The parts: Wars, Factions, Subjects, Pacts (guarantees, pacts, access), WarGoals, Opinion, Requests (what a
    /// country asks another, the AI's answers).
    /// </summary>
    public static partial class Hoi4Diplomacy
    {
        const string Channel = "game_diplomacy";
        static GameState gameState;

        /// <summary>Counts every change, for the UI.</summary>
        public static int Version { get; private set; }

        /// <summary>Something changed (a war, a faction, a subject, a pact, a war goal).</summary>
        public static event System.Action Changed;

        public static bool IsReady => gameState != null;

        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetStatics()
        {
            Changed = null;
            RequestReceived = null;
            Reset();
        }

        /// <summary>The state, not the listeners (Initialize keeps those).</summary>
        static void Reset()
        {
            gameState = null;
            Version = 0;
            ResetWars();
            ResetFactions();
            ResetSubjects();
            ResetPacts();
            ResetWarGoals();
            ResetOpinion();
            ResetRequests();
        }

        /// <summary>Load the rules and set up the 1936 start: factions, subjects, guarantees, pacts, access, the
        /// wars and war goals history starts with, opinion modifiers. From Hoi4Simulation while the game loads (and
        /// from the first day if that comes first); once per game state.</summary>
        public static void Initialize(GameState state)
        {
            if (state == null || gameState == state) return;
            Reset();
            gameState = state;
            Hoi4DiplomacyRules.Load();
            ApplyStart();
        }

        static void ApplyStart()
        {
            foreach (var f in Hoi4DiplomacyRules.StartFactions)
            {
                ushort leader = Id(f.Leader);
                if (leader == 0) continue;
                var faction = CreateFaction(leader, f.Name, f.Template, quiet: true);
                foreach (string m in f.Members)
                {
                    ushort id = Id(m);
                    if (id != 0 && id != leader) AddToFaction(faction, id, quiet: true);
                }
            }
            foreach (var s in Hoi4DiplomacyRules.StartSubjects)
            {
                ushort overlord = Id(s.Overlord), subject = Id(s.Subject);
                if (overlord != 0 && subject != 0) MakeSubject(overlord, subject, s.Autonomy, s.Freedom, quiet: true);
            }
            foreach (var (a, b) in Hoi4DiplomacyRules.StartGuarantees) Guarantee(Id(a), Id(b), quiet: true);
            foreach (var (a, b) in Hoi4DiplomacyRules.StartPacts) SignPact(Id(a), Id(b), quiet: true);
            foreach (var (a, b) in Hoi4DiplomacyRules.StartAccess) GiveAccess(Id(a), Id(b), quiet: true);
            foreach (var g in Hoi4DiplomacyRules.StartGoals) AddWarGoal(Id(g.Holder), Id(g.Target), g.Type, quiet: true);
            foreach (var w in Hoi4DiplomacyRules.StartWars)
            {
                ushort a = Id(w.Attacker), d = Id(w.Defender);
                if (a != 0 && d != 0) DeclareWar(a, d, w.Goal, start: true);
            }
            foreach (var o in Hoi4DiplomacyRules.StartOpinion) AddOpinion(Id(o.From), Id(o.To), o.Modifier);
            foreach (var kv in Hoi4DiplomacyRules.StartRules)
            {
                ushort c = Id(kv.Key);
                if (c != 0) foreach (var r in kv.Value) SetRule(c, r.Key, r.Value);
            }
            SyncAlliances();
            SyncWars();
            ArchonLogger.Log($"Hoi4Diplomacy: {factions.Count} factions, {subjects.Count} subjects, {wars.Count} wars, " +
                             $"{goals.Count} war goals at the start", Channel);
        }

        /// <summary>Daily, from Hoi4Simulation: justifications advance, war goals and pacts expire, requests the
        /// player left unanswered lapse, faction leaders that are gone are replaced.</summary>
        public static void SimulateDay()
        {
            if (gameState == null) return;
            int day = Day;
            WarGoalsDay(day);
            PactsDay(day);
            RequestsDay(day);
            OpinionDay(day);
        }

        // ---- helpers ----------------------------------------------------------------------------------------

        /// <summary>The game day (ticks are hours).</summary>
        public static int Day => gameState != null ? (int)(gameState.Time.CurrentTick / 24) : 0;

        static int Tick => gameState != null ? (int)gameState.Time.CurrentTick : 0;

        static ushort Id(string tag) => gameState != null && !string.IsNullOrEmpty(tag) && gameState.Countries.HasTag(tag)
            ? gameState.Countries.GetCountryIdFromTag(tag) : (ushort)0;

        public static string Tag(ushort country) => gameState != null && country != 0 ? gameState.Countries.GetCountryTag(country) : "";

        static ushort Player => StarterKit.Initializer.Instance?.PlayerState?.PlayerCountryId ?? 0;

        /// <summary>Whether a country is the player's (its answers wait for the player; the AI answers for the rest).</summary>
        public static bool IsPlayer(ushort country) => country != 0 && country == Player;

        /// <summary>A country still on the map (owns a province).</summary>
        public static bool Exists(ushort country)
        {
            if (gameState == null || country == 0) return false;
            var owned = new Unity.Collections.NativeList<ushort>(16, Core.Systems.TempMemory.Allocator);
            gameState.Provinces.GetCountryProvinces(country, owned);
            bool any = owned.Length > 0;
            owned.Dispose();
            return any;
        }

        /// <summary>The ruling ideology group (democratic, communism, fascism, neutrality).</summary>
        public static string Ideology(ushort country) => Hoi4Politics.Ruling(country);

        static Hoi4DiplomacyRules.Ideology Rules(ushort country) => Hoi4DiplomacyRules.IdeologyOf(Ideology(country));

        /// <summary>One of the ideology's tension thresholds (generate_wargoal_tension, join_faction_tension,
        /// guarantee_tension) plus the country's modifiers on it, as a share 0..1 (0: none).</summary>
        public static FP TensionThreshold(ushort country, string key)
        {
            var rules = Rules(country);
            FP v = (rules != null ? rules.Modifier(key) : FP.Zero) + Hoi4Modifiers.Sum(country, key);
            return FP.Max(FP.Zero, v);
        }

        /// <summary>Factories (civilian + military), the size the game compares countries by.</summary>
        public static int Factories(ushort country)
        {
            var c = Hoi4.Construction.Hoi4Construction.Instance;
            return c != null ? c.Civilian(country) + c.Military(country) : 0;
        }

        public static bool IsMajor(ushort country) => Hoi4.Research.Hoi4ResearchAI.IsMajor(country);

        static readonly Dictionary<ushort, Dictionary<string, bool>> countryRules = new Dictionary<ushort, Dictionary<string, bool>>();

        /// <summary>set_rule: a country rule (can_create_factions, can_join_factions, can_not_declare_war...).</summary>
        public static void SetRule(ushort country, string rule, bool value)
        {
            if (country == 0 || rule == null) return;
            if (!countryRules.TryGetValue(country, out var set)) countryRules[country] = set = new Dictionary<string, bool>();
            set[rule] = value;
        }

        /// <summary>A country rule, or the fallback when nothing set it.</summary>
        public static bool Rule(ushort country, string rule, bool fallback) =>
            countryRules.TryGetValue(country, out var set) && set.TryGetValue(rule, out bool v) ? v : fallback;

        static void Note(string kind, ushort country, ushort target, string text) =>
            Core.Recording.SessionRecorder.Note("diplomacy", kind, country, 0, 0, target, text);

        static void Touch()
        {
            Version++;
            Changed?.Invoke();
        }
    }
}
