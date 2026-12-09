using System.Collections.Generic;
using System.IO;
using Core;
using Core.AI;
using Core.Loaders;
using Core.Modding;
using Core.Recording;
using FP = Core.Data.FixedPoint64;

namespace Hoi4.AI
{
    /// <summary>
    /// GAME: the AI's tuning values (Docs/ai-settings.md, tier 3): thresholds, ratios, cadences and limits of every
    /// AI system, in one place. common/hoi4_ai.json5 overrides them (master copy: Tools/hoi4_ai.json5, which the
    /// converter copies); the field initialisers here are the fallback when the file or a key is missing.
    ///
    /// Only AI code reads these: a value here changes what the AI decides, never a game rule (combat, production,
    /// research...). Structure (array sizes, role indices, names) and HOI4 rules the AI merely uses stay in code.
    ///
    /// In the editor and development builds the file is hot reloaded (checked at most once a real second, at the
    /// day tick, <see cref="Poll"/>): edit Hoi4Data's copy in play, then copy the good values back to Tools.
    /// Each load leaves an `ai` / `defines` note with what differs from the built-in values.
    /// The bridge's `ai defines` lists the same.
    ///
    /// Per country (Docs/ai-settings.md step 2): the values are the engine's AIProfiles, so a global layer (the
    /// player's settings) or a country's own overrides can change them. AI code reads <see cref="Acting"/>: each AI
    /// system opens the country's scope (<see cref="Act"/>) for its turn; cadence checks made before a scope ask
    /// <see cref="For"/>. Layers change through SetAIValueCommand and are saved (Hoi4AISettings).
    /// </summary>
    public sealed class Hoi4AIDefines
    {
        public const string File_ = "common/hoi4_ai.json5";

        /// <summary>Country layer of the war AI (Hoi4BattlePlans.AICountry): theatres, budgets, armies.</summary>
        public sealed class CountryDefines
        {
            public int PlanDays = 7;          // the country layer plans weekly (and early when the picture changes)
            public int CommitDays = 60;       // the main effort is kept this long
            public int FacingHops = 2;        // enemy divisions this close face a front
            public int ArmySize = 24;         // HOI4's army limit
            public int FollowHops = 8;        // between plans, a front province goes to the army of a section this close
            public int CarryHops = 4;         // a section carries over to front provinces this close to it
            public int MergeHops = 4;         // stretches of front this close (land hops) are one theatre ...
            public int MinTheatre = 4;        // ... and one shorter than this provinces joins one up to ...
            public int SliverHops = 8;        // ... this far
            public int MaxTransferHops = 20;  // a division joins an army only this close to its section
            public FP TransferKm = FP.FromInt(1500);       // a whole army takes over another theatre only this close
            public FP ObjectiveBase = FP.FromInt(8);       // a route to a victory point starts at 8 / (1 + VP / 5)
            public FP DetachedObjective = FP.FromInt(2);   // ... times this on land apart from the enemy's main body (a colony, a pocket)
            public FP ScoreScale = FP.FromInt(10);
            public FP HomeScale = FP.FromInt(10);          // danger 0.5 at a route home costing this
            public FP HoldMin = FP.FromFraction(1, 2);     // a front's need: the enemy facing it times HoldMin (far from home) ...
            public FP HoldMax = FP.FromFraction(3, 2);     // ... up to HoldMax (at our core victory points)
            public FP AttackRatio = FP.FromFraction(3, 2); // the main effort wants this many per enemy division
            public FP OverwhelmRatio = FP.FromInt(2);      // any other theatre attacks at this many per enemy division facing it
            public FP ScoreToSwitch = FP.FromFraction(3, 2); // a new main effort needs this times the old one's score
            public FP ProgressBase = FP.FromFraction(1, 4);
            public FP FastKmh = FP.FromInt(8);             // divisions this fast are the breakthrough role
            public int MomentumDays = 60;
            public FP MomentumBase = FP.FromInt(2);
            public int PressureDays = 14;
            public FP PressureWeight = FP.One;
            public int OwnLandExtra = 1;                   // a front province on our own land weighs 1 + this in its theatre (an ally's 1)
            public int LiberateExtra = 1;                  // ... and this more next to our land the enemy holds
            public FP AllyFrontShare = FP.FromFraction(1, 2); // a theatre's need counts a front province on an ally's land this much (the ally holds it too)
            public FP LiberateScore = FP.One;              // a theatre's score times 1 + this x the share of its front next to our land the enemy holds
            public FP DivisionsPerSupplyPoint = FP.One;    // HOI4 AI_FRONT_DIVISIONS_PER_SUPPLY_POINT
            public int MinPerProvinceForSupply = 1;        // HOI4 AI_FRONT_MINIMUM_UNITS_PER_PROVINCE_FOR_SUPPLY_CALCULATIONS
            public FP SupplyOverstack = FP.FromInt(2);     // a front takes this many times what its supply feeds (ratio 0.5: where the org cap starts)
            public FP EnemyCountFactor = FP.FromFraction(6, 5); // HOI4 AI_FRONT_MAX_UNITS_ENEMY_COUNT_FACTOR: the cap is never under this times the enemy facing
            public FP RestBelow = FP.FromFraction(6, 10);  // a reserve division getting less than this of its need moves ...
            public int RestHops = 30;                      // ... to a fed province this close
            public int GapHops = 4;                        // a front province nobody holds takes the nearest free reserve division this close
            public int ShipTries = 3;                      // divisions with no way to a port before the port is given up for the day
            public int RestPerDay = 24;                    // at most this many rest orders a country a day
        }

        /// <summary>Reserve lines (Hoi4BattlePlans.AIDefence): where the reserve waits behind the front, and how a line is cut.</summary>
        public sealed class DefenceDefines
        {
            public int EnemyHops = 10;                        // enemy divisions this many land hops from our land count
            public FP Hold = FP.FromInt(2);                   // the cut's price of holding a plains province from one side
            public FP EdgeShare = FP.FromFraction(6, 10);     // each direction a province is attacked from: this share of it
            public FP Reserve = FP.FromFraction(3, 2);        // a province uses up to this many times what its battle takes
            public FP Rotation = FP.FromFraction(3, 10);      // divisions behind per division fighting
            public FP DugIn = FP.FromFraction(11, 10);        // a held line is dug in
            public FP Buffer = FP.FromFraction(15, 100);      // victory points kept beyond the surrender limit
            public FP MinAttack = FP.FromFraction(1, 10);
            public FP FactoryWorth = FP.Half;                 // all factories: this share of all victory points
            public FP LandWorth = FP.FromFraction(2, 10);     // all land: this share of all victory points
            public FP CriticalShare = FP.FromFraction(1, 10);
            public FP VpSlack = FP.FromFraction(3, 100);      // no line holds: within this of the most victory points kept, the cheapest
            public FP ThreatFloor = FP.Half;                  // a province counts at least this share of an even spread of the enemy
            public int MaxStack = 6;                          // divisions a line province asks for at most
            public int Prices = 16;                           // prices tried, from 1 to PriceMax, geometric
            public int PriceMax = 2000;
            public int Depths = 8;
            public int CutHops = 15;                          // the cut looks at our land this close to the enemy
            public int ReserveLines = 3;                      // reserve lines one behind the other, at most
            public int ReserveGap = 3;                        // provinces between the front (or the line before) and a reserve line
            public int ReserveLineDays = 30;                  // reserve lines are solved again at most this old
        }

        /// <summary>AI offensives (Hoi4BattlePlans.AIOffensives), after HOI4's NAI.AIFC_*.</summary>
        public sealed class OffensivesDefines
        {
            public FP MaxCost = FP.FromInt(7);
            public FP KeepReach = FP.FromFraction(3, 2);
            public FP AdjStrait = FP.FromInt(4), AdjRiver = FP.FromInt(2), AdjLargeRiver = FP.FromInt(3);
            public FP PerFortLevel = FP.FromFraction(3, 10);
            public FP HubFactor = FP.Half, NavalFactor = FP.Half, RailFactor = FP.FromFraction(3, 4);
            public int VpThreshold = 10;
            public FP HubScore = FP.FromInt(20), NavalScore = FP.FromInt(10), NavalPerLevel = FP.One, CapitalScore = FP.FromInt(5);
            public FP ShortPathKeep = FP.FromFraction(9, 10); // 1 - AIFC_TARGET_SHORT_PATH_PENALTY_FACTOR
            public int ShortPath = 3;
            public int MaxFronts = 4;
            public FP FreshBase = FP.FromInt(45), FreshPerDay = FP.One, FreshSupplyPerDay = FP.FromFraction(4, 5);
            public FP FreshOnProgress = FP.FromInt(25);
            public FP ActivateOrg = FP.FromFraction(1, 5), ActivateInPosition = FP.FromFraction(3, 10);
            public int DeactivationDays = 5;
            public int RetryDays = 60;                        // a stale target waits this long
        }

        /// <summary>Peacetime garrisons (Hoi4BattlePlans.AIPeace).</summary>
        public sealed class PeaceDefines
        {
            public int BorderMax = 3;       // divisions per border province at most
            public int CapitalWeight = 10;  // the capital's garrison weight, on top of its victory points
            public int PortWeight = 2;      // a port's
        }

        /// <summary>Tactical layer (Hoi4EnemyAI): which attacks to take and when to break off.</summary>
        public sealed class TacticalDefines
        {
            public FP MinOrganisation = FP.FromFraction(7, 10);      // of max: tired divisions rest before attacking again
            public FP WalkOrganisation = FP.FromFraction(2, 10);     // of max: a tired division still walks into an empty enemy province
            public FP MinStrength = FP.Half;                         // of max: battered divisions don't attack at all
            public FP GoodOdds = FP.One;                             // attack when the attackers should break the defenders first
            public FP BoldOdds = FP.FromFraction(6, 10);             // uneven fights: taken sometimes (BoldChance), never below this
            public FP StrongOdds = FP.FromInt(2);                    // a holding front attacks only this sure
            public int BoldChance = 16384;                           // out of 65536
            public FP BreakOffOrganisation = FP.FromFraction(3, 10); // of max: an attacker this worn down breaks off
            public FP BreakOffStrength = FP.FromFraction(35, 100);
            public int BreakOffPercent = 25;                         // or when its side holds less than this share of the battle's organisation
            public int Reach = 1;
            public int ReserveDepth = 3;                             // an attack short of good odds gathers up to this many times the width
            public int ExploitHops = 3;
            public int ExploitGroup = 2;
            public FP PocketOdds = FP.FromFraction(6, 10);            // enemy divisions with nowhere to retreat: attacked at these odds on any front
            public int PocketProvinces = 8;                          // an enemy-held area this small, ringed by our side, is a pocket
        }

        /// <summary>Army plans (Hoi4ArmyAI): role mix, templates, factory split.</summary>
        public sealed class ArmyDefines
        {
            public double[] Mix = { 0.70, 0.18, 0.08, 0.04 };   // shares of defence, offence, mobile, breakthrough divisions
            public int OffenceFactories = 4, TruckFactories = 5, TankFactories = 8;
            public int ReviewDays = 90;
            public double ImproveToSave = 1.05, ImproveStep = 1.01;
            public int MaxReviewsPerDay = 3;
        }

        /// <summary>Training orders (Hoi4DeploymentAI).</summary>
        public sealed class DeploymentDefines
        {
            public FP Bank = FP.FromFraction(1, 10);
            public int MaxNewPerWeek = 10;
        }

        /// <summary>Factories to lines (Hoi4ProductionAI).</summary>
        public sealed class ProductionDefines
        {
            public FP Reserve = FP.FromFraction(1, 10);
            public FP StockCap = FP.FromFraction(1, 4);  // with a plan: no reserve once the stockpile holds this share of the army's use
            public int MovesPerWeek = 2;                  // with a plan: factories moved a week towards its split
            public int NewNavalLinesPerWeek = 4;
        }

        /// <summary>Construction queue (Hoi4ConstructionAI).</summary>
        public sealed class ConstructionDefines
        {
            public int MilitaryFromYear = 1938;
        }

        /// <summary>Research picks (Hoi4ResearchAI), HOI4's NAI.RESEARCH_*.</summary>
        public sealed class ResearchDefines
        {
            public int PickCycleDays = 28;
            public double Truncation = 0.75;      // NAI RESEARCH_WEIGHT_TRUNCATION_THRESHOLD
            public double AheadFactor = 4.0;      // NAI RESEARCH_AHEAD_OF_TIME_FACTOR
            public double MaxAheadPenalty = 3.0;  // NAI MAX_AHEAD_RESEARCH_PENALTY
            public double BaseDays = 60.0;        // NAI RESEARCH_BASE_DAYS
        }

        /// <summary>Laws and advisors (Hoi4PoliticsAI).</summary>
        public sealed class PoliticsDefines
        {
            public int CycleDays = 7, DayOffset = 3;
            public double LawThreshold = 1;
            public double ReservePower = 50;      // left after hiring, so a law can follow soon
        }

        /// <summary>Decisions (Hoi4DecisionsAI).</summary>
        public sealed class DecisionsDefines
        {
            public int CycleDays = 7;
            public double MinWeight = 1;               // ours: a decision weighing less waits (HOI4's low weights wait for its ideas)
            public double PriorityRandomizer = 0.1;    // NAI.DECISION_PRIORITY_RANDOMIZER: a lower weight within this share may go first
        }

        /// <summary>National focus picks (Hoi4FocusAI).</summary>
        public sealed class FocusDefines
        {
            public int CycleDays = 7;
        }

        /// <summary>Strategies, justifications and war declarations (Hoi4DiplomacyAI).</summary>
        public sealed class DiplomacyDefines
        {
            public int StrategyDays = 7;
            public double DeclareAt = 50;
        }

        /// <summary>Naval AI (Hoi4NavalAI): task forces, fleets, missions.</summary>
        public sealed class NavyDefines
        {
            public int GroupMax = 12, GroupOversize = 16, ScreensPerHeavy = 4;
            public double NearOwned = 500, NearControlled = 140, EscortNearOwned = 300, DistanceBase = 3500; // NAI.NAVAL_MISSION_*
            public double Enemy = 1000, EnemyPort = 200, OwnBase = 40, EnemyBase = 20, RouteFight = 0.5;
            public int EnemyHops = 2, FrontSteps = 3, AreaSize = 3, MissionRegions = 2;
            public double KeepArea = 0.8;
            public double Regular = 0.3;          // task forces below this mean experience train
            public double DontBother = 2.5;       // NAI.ENEMY_NAVY_STRENGTH_DONT_BOTHER
        }

        /// <summary>Ship designs (Hoi4ShipDesigns.AI).</summary>
        public sealed class DesignsDefines
        {
            public int CycleDays = 30, FirstDays = 7;
        }

        public CountryDefines Country = new CountryDefines();
        public DefenceDefines Defence = new DefenceDefines();
        public OffensivesDefines Offensives = new OffensivesDefines();
        public PeaceDefines Peace = new PeaceDefines();
        public TacticalDefines Tactical = new TacticalDefines();
        public ArmyDefines Army = new ArmyDefines();
        public DeploymentDefines Deployment = new DeploymentDefines();
        public ProductionDefines Production = new ProductionDefines();
        public ConstructionDefines Construction = new ConstructionDefines();
        public ResearchDefines Research = new ResearchDefines();
        public PoliticsDefines Politics = new PoliticsDefines();
        public DecisionsDefines Decisions = new DecisionsDefines();
        public FocusDefines Focus = new FocusDefines();
        public DiplomacyDefines Diplomacy = new DiplomacyDefines();
        public NavyDefines Navy = new NavyDefines();
        public DesignsDefines Designs = new DesignsDefines();

        // ---- loading and profiles ----

        static AIProfiles<Hoi4AIDefines> profiles;
        static bool baseLoaded;
        static string loadedPath;
        static long loadedStamp;
        static float nextPoll;

        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.SubsystemRegistration)]
        static void Reset() { profiles = null; baseLoaded = false; loadedPath = null; loadedStamp = 0; nextPoll = 0; }

        /// <summary>Every country's values in layers (Docs/ai-settings.md): built-in, this file, global layers
        /// (<see cref="SettingsLayer"/>), the country's overrides. The file is read on first use once the data
        /// directory is known; before that the built-in values apply.</summary>
        public static AIProfiles<Hoi4AIDefines> Profiles
        {
            get
            {
                if (profiles == null) profiles = new AIProfiles<Hoi4AIDefines>();
                if (!baseLoaded) LoadBase();
                return profiles;
            }
        }

        /// <summary>The global layer the player's settings (and the bridge's `ai set global`) write.</summary>
        public const string SettingsLayer = "settings";

        /// <summary>The acting country's values (<see cref="Act"/>); the global ones outside a scope. The AI files'
        /// properties read this.</summary>
        public static Hoi4AIDefines Acting => Profiles.Acting;

        /// <summary>The values of countries without overrides.</summary>
        public static Hoi4AIDefines Global => Profiles.Global;

        /// <summary>A country's values.</summary>
        public static Hoi4AIDefines For(ushort country) => Profiles.For(country);

        /// <summary>Opens a country's scope for its AI turn: <c>using (Hoi4AIDefines.Act(country)) { ... }</c>.</summary>
        public static AIProfiles<Hoi4AIDefines>.Scope Act(ushort country) => Profiles.Act(country);

        static void LoadBase()
        {
            if (!DataFileResolver.IsInitialized) return;
            baseLoaded = true;
            loadedPath = DataFileResolver.Resolve(File_);
            loadedStamp = Stamp(loadedPath);
            List<string> problems;
            if (File.Exists(loadedPath)) problems = profiles.SetBase(Json5Loader.LoadJson5File(loadedPath));
            else { problems = profiles.SetBase(null); problems.Add($"{File_} not found: built-in values"); }
            foreach (var p in problems) ArchonLogger.LogWarning($"Hoi4AIDefines: {p}", "game_ai");
            var diff = Json5FieldBinder.Differences(profiles.Base, profiles.BuiltIn);
            ArchonLogger.Log($"Hoi4AIDefines: loaded {File_}, {diff.Count} values differ from the built-in ones", "game_ai");
            SessionRecorder.Note("ai", "defines", 0, 0, 0, 0, diff.Count == 0 ? "built-in values" : string.Join("; ", diff));
        }

        /// <summary>The file's values that differ from the built-in ones, as "Section.Field: value (built-in)".</summary>
        public static List<string> FileDifferences() => Json5FieldBinder.Differences(Profiles.Base, Profiles.BuiltIn);

        /// <summary>A country's values that differ from the file's (its layers and overrides), "Section.Field: value (file)".</summary>
        public static List<string> CountryDifferences(ushort country) => Json5FieldBinder.Differences(For(country), Profiles.Base);

        static long Stamp(string path) => File.Exists(path) ? File.GetLastWriteTimeUtc(path).Ticks : 0;

        /// <summary>Hot reload: at most once a real second, in the editor and development builds, reloads the file
        /// when it changed (layers and overrides stay). Called at the day tick, so values change between days.</summary>
        public static void Poll()
        {
            if (profiles == null || !baseLoaded) return;
#if UNITY_EDITOR || DEVELOPMENT_BUILD
            // real seconds from a clock of our own: the day tick may run on the simulation thread, where Unity's Time can't be read
            float now = (float)pollClock.Elapsed.TotalSeconds;
            if (now < nextPoll) return;
            nextPoll = now + 1f;
            if (Stamp(loadedPath) == loadedStamp) return;
            ArchonLogger.Log($"Hoi4AIDefines: {File_} changed, reloading", "game_ai");
            LoadBase();
#endif
        }

        static readonly System.Diagnostics.Stopwatch pollClock = System.Diagnostics.Stopwatch.StartNew();
    }
}
