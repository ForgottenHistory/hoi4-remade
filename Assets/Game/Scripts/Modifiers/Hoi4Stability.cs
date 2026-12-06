using System.Collections.Generic;
using System.IO;
using Core;
using Core.Loaders;
using Core.Modding;
using Core.Modifiers;
using Newtonsoft.Json.Linq;
using FP = Core.Data.FixedPoint64;

namespace Hoi4.Modifiers
{
    /// <summary>
    /// GAME: HOI4 stability, war support and landmarks, as country modifier sources (Hoi4Modifiers.SetSource).
    /// - Stability = the country's own (set_stability, moved by add_stability and stability_weekly) + its
    ///   stability_factor (ideas, landmarks, decisions...) + the ruling party's popularity x (0.15
    ///   BASE_STABILITY_PARTY_POPULARITY_FACTOR + party_popularity_stability_factor), and at war -0.2
    ///   (BASE_STABILITY_WAR_FACTOR, + war_stability_factor, never above 0) and -0.3 x (1 - war support)
    ///   (war_support_during_war), clamped to 0..1. Germany at the start: 70% own + 5% Reichstag + 40% fascist x 0.15.
    /// - War support = its own (set_war_support, add_war_support, war_support_weekly) + war_support_factor
    ///   + 0.4 x world tension (WAR_SUPPORT_TENSION_IMPACT) + 0.2 in a defensive war - 0.2 in an offensive one,
    ///   clamped to 0..1. Germany: 30% + 5% Pride of the Fleet.
    /// - Weekly (every 7th day): stability_weekly x (1 + stability_weekly_factor) onto the own stability, and the
    ///   same for war support (Improve Worker Conditions, War Propaganda).
    /// - Their effects, each on the whole percent below it (HOI4 rounds the effect down): above 50% the good static
    ///   modifier scaled by (value - 0.5) / 0.5, below 50% the bad one by (0.5 - value) / 0.5 (common/
    ///   hoi4_static_modifiers.json5): stability factory output +20% / -50%, consumer goods -20% at 100%; war support
    ///   mobilisation speed +30% / -50%, core attack and defence +10%, command power, surrender limit -30%. Matches
    ///   HOI4's tooltips for Germany at 85% stability and 35% war support. Measured on a real German game: output
    ///   moves 0.4 per point of stability (Tools/reference/hoi4_production_modifiers.py).
    /// - Landmarks (common/hoi4_landmarks.json5): a province building whose country modifiers go to the province's
    ///   controller while it is in the landmark's list (any controller when the list is empty). Rechecked when
    ///   province control changes.
    /// - Unchecked against HOI4: how war_stability_factor and the offensive / defensive war stability factors change
    ///   the war penalty (taken as added to it); bombing, casualties and convoys moving war support aren't modelled.
    /// Everything is worked out again daily and when modifiers change; a modifier source changes only when its
    /// scale does.
    /// </summary>
    public static class Hoi4Stability
    {
        const string StatsFile = "common/hoi4_country_stats.json5";
        const string StaticFile = "common/hoi4_static_modifiers.json5";
        const string LandmarksFile = "common/hoi4_landmarks.json5";
        const uint GoodSource = 1, BadSource = 2, WarGoodSource = 3, WarBadSource = 4;   // Custom sources
        static readonly FP Neutral = FP.Half;       // no stability or war support modifier at 50%
        public static readonly FP PartyPopularityFactor = FP.FromFraction(15, 100);  // BASE_STABILITY_PARTY_POPULARITY_FACTOR
        public static readonly FP WarFactor = FP.FromFraction(-20, 100);             // BASE_STABILITY_WAR_FACTOR
        public static readonly FP WarSupportWar = FP.FromFraction(20, 100);          // WAR_SUPPORT_DEFENSIVE_WAR, -OFFNSIVE_WAR
        public static readonly FP MaxResistance = FP.FromFraction(20, 100);          // resistance target at 0% stability
        const int WeekDays = 7;

        public const string WarSupportFactor = "war_support_factor";
        const string PartyStability = "party_popularity_stability_factor", WarStability = "war_stability_factor";
        const string StabilityWeekly = "stability_weekly", StabilityWeeklyFactor = "stability_weekly_factor";
        const string WarSupportWeekly = "war_support_weekly", WarSupportWeeklyFactor = "war_support_weekly_factor";

        sealed class Landmark
        {
            public ushort Province;
            public string Building, Name;
            public HashSet<ushort> Controllers;      // null: any controller
            public List<KeyValuePair<string, FP>> Modifiers;
            public ushort Holder;
        }

        /// <summary>Where a country's stability or war support comes from (the tooltip's lines).</summary>
        public struct Parts
        {
            public FP Own, Factor, Party, War, WarSupportAtWar, Tension, OffensiveWar, DefensiveWar, Total;
            public bool AtWar;
        }

        static readonly Dictionary<ushort, FP> baseStability = new Dictionary<ushort, FP>();
        static readonly Dictionary<ushort, FP> warSupport = new Dictionary<ushort, FP>();
        static readonly Dictionary<ushort, (FP stability, FP warSupport)> appliedScale = new Dictionary<ushort, (FP, FP)>();
        static readonly List<Landmark> landmarks = new List<Landmark>();
        static List<KeyValuePair<string, FP>> good = new List<KeyValuePair<string, FP>>();
        static List<KeyValuePair<string, FP>> bad = new List<KeyValuePair<string, FP>>();
        static List<KeyValuePair<string, FP>> warGood = new List<KeyValuePair<string, FP>>();
        static List<KeyValuePair<string, FP>> warBad = new List<KeyValuePair<string, FP>>();
        static FP duringWar = FP.FromFraction(-30, 100);   // war_support_during_war's stability_factor
        static GameState gameState;
        static int controlVersion = int.MinValue;
        static bool refreshing;

        public static bool IsReady { get; private set; }

        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.SubsystemRegistration)]
        static void Reset()
        {
            Hoi4Modifiers.Changed -= OnChanged;
            baseStability.Clear();
            warSupport.Clear();
            appliedScale.Clear();
            landmarks.Clear();
            good = new List<KeyValuePair<string, FP>>();
            bad = new List<KeyValuePair<string, FP>>();
            warGood = new List<KeyValuePair<string, FP>>();
            warBad = new List<KeyValuePair<string, FP>>();
            duringWar = FP.FromFraction(-30, 100);
            gameState = null;
            controlVersion = int.MinValue;
            refreshing = false;
            IsReady = false;
        }

        /// <summary>After Hoi4Modifiers has the ideas and technologies (Hoi4Research's start): own stability and war
        /// support, landmarks to their controllers, every country's stability and war support modifiers.</summary>
        public static void Initialize(GameState state)
        {
            Reset();
            gameState = state;
            var countries = state.Countries;

            string path = DataFileResolver.Resolve(StatsFile);
            if (File.Exists(path))
                foreach (var p in Json5Loader.LoadJson5File(path).Properties())
                {
                    ushort c = countries.GetCountryIdFromTag(p.Name);
                    if (c != 0 && p.Value["stability"] != null) baseStability[c] = FP.FromDouble((double)p.Value["stability"]);
                    if (c != 0 && p.Value["war_support"] != null) warSupport[c] = FP.FromDouble((double)p.Value["war_support"]);
                }
            path = DataFileResolver.Resolve(StaticFile);
            if (File.Exists(path))
            {
                var o = Json5Loader.LoadJson5File(path);
                good = Modifiers(o["stability_good_modifier"]);
                bad = Modifiers(o["stability_bad_modifier"]);
                warGood = Modifiers(o["war_support_good_modifier"]);
                warBad = Modifiers(o["war_support_bad_modifier"]);
                if (o["war_support_during_war"]?["stability_factor"] is JToken d) duringWar = FP.FromDouble((double)d);
            }
            else ArchonLogger.LogWarning($"Hoi4Stability: no {StaticFile} (run Tools/hoi4_convert.py); stability has no effect", "game_economy");

            path = DataFileResolver.Resolve(LandmarksFile);
            string text = File.Exists(path) ? File.ReadAllText(path) : null;
            int open = text != null ? text.IndexOf('[') : -1; // a list after the comment line
            if (open >= 0 && JToken.Parse(text.Substring(open)) is JArray list)
                foreach (var l in list)
                {
                    HashSet<ushort> ctrl = null;
                    if (l["controllers"] is JArray tags && tags.Count > 0)
                    {
                        ctrl = new HashSet<ushort>();
                        foreach (var t in tags)
                        {
                            ushort c = countries.GetCountryIdFromTag((string)t);
                            if (c != 0) ctrl.Add(c);
                        }
                    }
                    var lm = new Landmark
                    {
                        Province = (ushort)(int)l["province"], Building = (string)l["building"], Controllers = ctrl,
                        Name = (string)l["name"] ?? (string)l["building"], Modifiers = Modifiers(l["modifiers"]),
                    };
                    Hoi4Modifiers.NameSource(ModifierSource.SourceType.Building, (uint)landmarks.Count, _ => lm.Name);
                    landmarks.Add(lm);
                }

            Hoi4Modifiers.Changed += OnChanged;
            UpdateLandmarks(notify: false);
            IsReady = true;
            int n = countries.CountryCount;
            for (int i = 1; i < n; i++) Refresh((ushort)i, notify: false);
            ArchonLogger.Log($"Hoi4Stability: {baseStability.Count} countries, {landmarks.Count} landmarks", "game_economy");
        }

        static List<KeyValuePair<string, FP>> Modifiers(JToken o)
        {
            var list = new List<KeyValuePair<string, FP>>();
            if (o is JObject m)
                foreach (var p in m.Properties()) list.Add(new KeyValuePair<string, FP>(p.Name, FP.FromDouble((double)p.Value)));
            return list;
        }

        static bool AtWar(ushort country) => Hoi4.Diplomacy.Hoi4Diplomacy.WarsOf(country).Count > 0;

        /// <summary>The parts of the country's stability (Total clamped to 0..1; 50% own for a country without history).</summary>
        public static Parts StabilityParts(ushort country)
        {
            var p = new Parts
            {
                Own = baseStability.TryGetValue(country, out FP v) ? v : Neutral,
                Factor = Hoi4Modifiers.Sum(country, Hoi4Modifiers.StabilityFactor),
                AtWar = gameState != null && AtWar(country),
            };
            if (Hoi4Politics.IsReady)
                p.Party = Hoi4Politics.Popularity(country, Hoi4Politics.Ruling(country))
                          * (PartyPopularityFactor + Hoi4Modifiers.Sum(country, PartyStability));
            if (p.AtWar)
            {
                p.War = FP.Min(FP.Zero, WarFactor + Hoi4Modifiers.Sum(country, WarStability));
                p.WarSupportAtWar = duringWar * (FP.One - WarSupport(country));
            }
            p.Total = FP.Clamp(p.Own + p.Factor + p.Party + p.War + p.WarSupportAtWar, FP.Zero, FP.One);
            return p;
        }

        /// <summary>The parts of the country's war support (Total clamped to 0..1).</summary>
        public static Parts WarSupportParts(ushort country)
        {
            var p = new Parts
            {
                Own = warSupport.TryGetValue(country, out FP v) ? v : Neutral,
                Factor = Hoi4Modifiers.Sum(country, WarSupportFactor),
                Tension = Hoi4.War.Hoi4WorldTension.Share * Hoi4.War.Hoi4WorldTension.WarSupportImpact,
            };
            if (gameState != null)
            {
                if (Hoi4.Diplomacy.Hoi4Diplomacy.HasOffensiveWar(country)) p.OffensiveWar = -WarSupportWar;
                if (Hoi4.Diplomacy.Hoi4Diplomacy.HasDefensiveWar(country)) p.DefensiveWar = WarSupportWar;
                p.AtWar = p.OffensiveWar != FP.Zero || p.DefensiveWar != FP.Zero || AtWar(country);
            }
            p.Total = FP.Clamp(p.Own + p.Factor + p.Tension + p.OffensiveWar + p.DefensiveWar, FP.Zero, FP.One);
            return p;
        }

        /// <summary>The country's stability, 0..1.</summary>
        public static FP Stability(ushort country) => StabilityParts(country).Total;

        /// <summary>The country's war support, 0..1.</summary>
        public static FP WarSupport(ushort country) => WarSupportParts(country).Total;

        /// <summary>The weekly change of the country's own stability and war support (stability_weekly x (1 +
        /// stability_weekly_factor)...).</summary>
        public static (FP stability, FP warSupport) Weekly(ushort country) =>
            (Hoi4Modifiers.Sum(country, StabilityWeekly) * (FP.One + Hoi4Modifiers.Sum(country, StabilityWeeklyFactor)),
             Hoi4Modifiers.Sum(country, WarSupportWeekly) * (FP.One + Hoi4Modifiers.Sum(country, WarSupportWeeklyFactor)));

        /// <summary>Change the country's own stability (add_stability: a focus, an event), kept within 0..1; its
        /// scaled modifier follows. Part of the simulation: from a command or the daily tick only.</summary>
        public static void AddStability(ushort country, FP amount)
        {
            if (!IsReady || country == 0) return;
            FP b = baseStability.TryGetValue(country, out FP v) ? v : Neutral;
            baseStability[country] = FP.Clamp(b + amount, FP.Zero, FP.One);
            Refresh(country, notify: true);
        }

        /// <summary>Change the country's own war support (add_war_support), kept within 0..1.</summary>
        public static void AddWarSupport(ushort country, FP amount)
        {
            if (country == 0) return;
            FP own = warSupport.TryGetValue(country, out FP v) ? v : Neutral;
            warSupport[country] = FP.Clamp(own + amount, FP.Zero, FP.One);
            if (IsReady) Refresh(country, notify: true);
        }

        /// <summary>The scale of a value's good (above 0) or bad (below 0) modifier, -1..1, on the whole percent below
        /// it (HOI4 rounds the effect down: 81.6% acts as 81%).</summary>
        public static FP Scale(FP value)
        {
            FP whole = Whole(value);
            return (whole - Neutral) / Neutral;
        }

        /// <summary>The static modifiers a value applies (its good or bad one, scaled): what its tooltip lists.</summary>
        public static List<(string key, double value)> Effects(FP value, bool isWarSupport)
        {
            FP scale = Scale(value);
            var mods = scale > FP.Zero ? (isWarSupport ? warGood : good) : (isWarSupport ? warBad : bad);
            FP k = FP.Abs(scale);
            var list = new List<(string, double)>();
            if (scale != FP.Zero) foreach (var kv in mods) list.Add((kv.Key, System.Math.Round((kv.Value * k).ToDouble(), 4)));
            return list;
        }

        /// <summary>The resistance target stability adds in the country's occupied territories (20% at 0%, 0 at 100%).</summary>
        public static FP ResistanceTarget(FP stability) => MaxResistance * (FP.One - Whole(stability));

        /// <summary>The whole percent at or below a value (0.816 -> 0.81), forgiving fixed point's last bits (a 0.65
        /// made of sums stays 0.65).</summary>
        static FP Whole(FP value) => FP.FromInt((value * 100 + FP.FromFraction(1, 10000)).ToInt()) / 100;

        /// <summary>The war support's stability penalty while at war (shown greyed in peace).</summary>
        public static FP WarSupportPenalty(FP warSupport) => duringWar * (FP.One - warSupport);

        /// <summary>Daily, from Hoi4Simulation (day: the day number): landmarks follow province control, the weekly
        /// drift every 7th day, every country's stability and war support worked out again (popularity, wars and
        /// tension move them).</summary>
        public static void SimulateDay(int day)
        {
            if (!IsReady || gameState == null) return;
            if (gameState.Provinces.ControlVersion != controlVersion) UpdateLandmarks(notify: true);
            int n = gameState.Countries.CountryCount;
            bool week = day % WeekDays == 0;
            for (int i = 1; i < n; i++)
            {
                ushort c = (ushort)i;
                if (week)
                {
                    var (s, w) = Weekly(c);
                    if (s != FP.Zero) baseStability[c] = FP.Clamp((baseStability.TryGetValue(c, out FP b) ? b : Neutral) + s, FP.Zero, FP.One);
                    if (w != FP.Zero) warSupport[c] = FP.Clamp((warSupport.TryGetValue(c, out FP o) ? o : Neutral) + w, FP.Zero, FP.One);
                }
                Refresh(c, notify: true);
            }
            if (week) NoteWeek();
        }

        /// <summary>The weekly politics note of every existing country (the recording has no other trace of these):
        /// stability and war support with their own parts, the ruling party and every party's popularity.</summary>
        static void NoteWeek()
        {
            if (!Core.Recording.SessionRecorder.IsRecording || !Hoi4Politics.IsReady) return;
            var sb = new System.Text.StringBuilder();
            foreach (ushort c in Hoi4.Scripts.Hoi4Script.ExistingCountries())
            {
                var st = StabilityParts(c);
                var ws = WarSupportParts(c);
                sb.Clear();
                sb.Append("stability ").Append(Pct(st.Total)).Append(" (own ").Append(Pct(st.Own)).Append(")")
                  .Append(" war support ").Append(Pct(ws.Total)).Append(" (own ").Append(Pct(ws.Own)).Append(")")
                  .Append(" | ruling ").Append(Hoi4Politics.Ruling(c)).Append(" |");
                foreach (string ideology in Hoi4Politics.Ideologies)
                    sb.Append(' ').Append(ideology).Append(' ').Append(Pct(Hoi4Politics.Popularity(c, ideology)));
                Core.Recording.SessionRecorder.Note("politics", "week", c, 0, 0, 0, sb.ToString());
            }
        }

        static string Pct(FP v) => (v.ToDouble() * 100).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + "%";

        static void UpdateLandmarks(bool notify)
        {
            controlVersion = gameState.Provinces.ControlVersion;
            for (int i = 0; i < landmarks.Count; i++)
            {
                var l = landmarks[i];
                ushort ctrl = gameState.Provinces.GetProvinceController(l.Province);
                ushort holder = ctrl != 0 && (l.Controllers == null || l.Controllers.Contains(ctrl)) ? ctrl : (ushort)0;
                if (holder == l.Holder) continue;
                ushort old = l.Holder;
                l.Holder = holder;
                if (old != 0 && Hoi4Modifiers.SetSource(old, ModifierSource.SourceType.Building, (uint)i, null) && notify)
                    Hoi4Modifiers.NotifyChanged(old);      // OnChanged refreshes its stability
                if (holder != 0 && Hoi4Modifiers.SetSource(holder, ModifierSource.SourceType.Building, (uint)i, l.Modifiers) && notify)
                    Hoi4Modifiers.NotifyChanged(holder);
            }
        }

        static void OnChanged(ushort country)
        {
            if (!refreshing && IsReady) Refresh(country, notify: true);
        }

        /// <summary>Stability's and war support's scaled static modifiers, reapplied when a scale moved.</summary>
        static void Refresh(ushort country, bool notify)
        {
            FP ws = WarSupport(country);
            FP s = Stability(country);
            var scale = (Scale(s), Scale(ws));
            if (appliedScale.TryGetValue(country, out var was) && was == scale) return;
            appliedScale[country] = scale;
            refreshing = true;
            bool changed = Hoi4Modifiers.SetSource(country, ModifierSource.SourceType.Custom, GoodSource,
                                                   scale.Item1 > FP.Zero ? Scaled(good, scale.Item1) : null);
            changed |= Hoi4Modifiers.SetSource(country, ModifierSource.SourceType.Custom, BadSource,
                                               scale.Item1 < FP.Zero ? Scaled(bad, -scale.Item1) : null);
            changed |= Hoi4Modifiers.SetSource(country, ModifierSource.SourceType.Custom, WarGoodSource,
                                               scale.Item2 > FP.Zero ? Scaled(warGood, scale.Item2) : null);
            changed |= Hoi4Modifiers.SetSource(country, ModifierSource.SourceType.Custom, WarBadSource,
                                               scale.Item2 < FP.Zero ? Scaled(warBad, -scale.Item2) : null);
            refreshing = false;
            if (changed && notify) Hoi4Modifiers.NotifyChanged(country);
        }

        static IEnumerable<KeyValuePair<string, FP>> Scaled(List<KeyValuePair<string, FP>> mods, FP k)
        {
            foreach (var kv in mods) yield return new KeyValuePair<string, FP>(kv.Key, kv.Value * k);
        }

        // ---- save and load (Docs/save-load.md) ------------------------------------------------------------
        // Section "stability": each country's own stability and war support (the parts set_stability, add_stability
        // and the weekly drift move). The rest is derived: the applied scales and the landmarks' holders are worked
        // out again after the load (AfterLoad, from Hoi4Modifiers'), their engine sources rebuilt only where they
        // differ.

        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.AfterSceneLoad)]
        static void RegisterSave()
        {
            if (!Hoi4.Hoi4Scenes.Active) return;
            Hoi4.SaveLoad.Hoi4Saves.Register("stability", 1, Save, Load, missing: () =>
                ArchonLogger.LogWarning("Hoi4Stability: the save has no stability; the values before the load are kept", "game_saveload"));
        }

        static void Save(BinaryWriter w)
        {
            Hoi4.SaveLoad.Hoi4SaveIO.WriteMap(w, baseStability, Hoi4.SaveLoad.Hoi4SaveIO.U16, Hoi4.SaveLoad.Hoi4SaveIO.Fixed);
            Hoi4.SaveLoad.Hoi4SaveIO.WriteMap(w, warSupport, Hoi4.SaveLoad.Hoi4SaveIO.U16, Hoi4.SaveLoad.Hoi4SaveIO.Fixed);
        }

        static void Load(BinaryReader r, int version)
        {
            Hoi4.SaveLoad.Hoi4SaveIO.ReadMap(r, baseStability, Hoi4.SaveLoad.Hoi4SaveIO.ReadU16, Hoi4.SaveLoad.Hoi4SaveIO.ReadFixed);
            Hoi4.SaveLoad.Hoi4SaveIO.ReadMap(r, warSupport, Hoi4.SaveLoad.Hoi4SaveIO.ReadU16, Hoi4.SaveLoad.Hoi4SaveIO.ReadFixed);
        }

        /// <summary>After every section has loaded (Hoi4Modifiers.AfterLoad, after the ideas and the leaders): the
        /// landmarks' holders from province control and every country's stability and war support scales, their
        /// sources rebuilt where the loaded engine state differs. Countries whose sources changed go into changed.</summary>
        internal static void AfterLoad(ISet<ushort> changed, int countryCount)
        {
            if (!IsReady || gameState == null) return;
            controlVersion = gameState.Provinces.ControlVersion;
            for (int i = 0; i < landmarks.Count; i++)
            {
                var l = landmarks[i];
                ushort ctrl = gameState.Provinces.GetProvinceController(l.Province);
                l.Holder = ctrl != 0 && (l.Controllers == null || l.Controllers.Contains(ctrl)) ? ctrl : (ushort)0;
                for (int c = 1; c < countryCount; c++)
                    if (Hoi4Modifiers.EnsureSource((ushort)c, ModifierSource.SourceType.Building, (uint)i, c == l.Holder ? l.Modifiers : null))
                        changed.Add((ushort)c);
            }
            appliedScale.Clear();
            for (int i = 1; i < countryCount; i++)
            {
                ushort c = (ushort)i;
                var scale = (Scale(Stability(c)), Scale(WarSupport(c)));
                appliedScale[c] = scale;
                bool any = Hoi4Modifiers.EnsureSource(c, ModifierSource.SourceType.Custom, GoodSource,
                                                      scale.Item1 > FP.Zero ? Scaled(good, scale.Item1) : null);
                any |= Hoi4Modifiers.EnsureSource(c, ModifierSource.SourceType.Custom, BadSource,
                                                  scale.Item1 < FP.Zero ? Scaled(bad, -scale.Item1) : null);
                any |= Hoi4Modifiers.EnsureSource(c, ModifierSource.SourceType.Custom, WarGoodSource,
                                                  scale.Item2 > FP.Zero ? Scaled(warGood, scale.Item2) : null);
                any |= Hoi4Modifiers.EnsureSource(c, ModifierSource.SourceType.Custom, WarBadSource,
                                                  scale.Item2 < FP.Zero ? Scaled(warBad, -scale.Item2) : null);
                if (any) changed.Add(c);
            }
        }
    }
}
