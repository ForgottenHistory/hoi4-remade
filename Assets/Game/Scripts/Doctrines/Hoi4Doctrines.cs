using System.Collections.Generic;
using System.IO;
using Core;
using Core.Commands;
using Core.Loaders;
using Core.Modding;
using Hoi4.Modifiers;
using Hoi4.SaveLoad;
using Hoi4.Scripts;
using Hoi4.Units;
using Newtonsoft.Json.Linq;
using Scripting;
using FP = Core.Data.FixedPoint64;

namespace Hoi4.Doctrines
{
    /// <summary>
    /// GAME: HOI4's doctrines (common/doctrines; data from Tools/hoi4_doctrines.py, common/hoi4_doctrines.json5 and the
    /// scripted parts in common/doctrines.lua). Per country:
    /// - A grand doctrine per folder (land, naval, air, special forces), bought with that folder's experience; it
    ///   opens its tracks. Changing it clears the folder's tracks.
    /// - A subdoctrine per track, bought with experience; a subdoctrine may sit in one track at a time (unless
    ///   allow_in_multiple_tracks) and not beside one it xors with in the same folder.
    /// - Cost: xp_cost x (1 + [folder]_doctrine_cost_factor), less the best cost reduction that applies
    ///   (add_doctrine_cost_reduction, category [folder]_doctrine), which uses one of its uses.
    /// - Mastery per track, earned daily by the manpower of the country's battalions that count for the track
    ///   (its categories and sub-units, or the subdoctrine's own), in battle (by the hours fought) or at
    ///   TRAINING_MASTERY_GAIN_FACTOR 10% on exercise, times the track's multiplier. Up to
    ///   BASE_MASTERY_GAIN_TARGET_MANPOWER (100,000) it is linear (half the cap there); past it the returns diminish towards the cap;
    ///   at most MAX_MONTHLY_MASTERY_GAIN 40 a month. Times 1 + the mastery gain factors ([folder]_track_...,
    ///   [grand]_..., [sub]_..., [track]_track_mastery_gain_factor) and add_mastery_bonus; add_daily_mastery adds.
    ///   The curve is calibrated to a real Germany's averages (Operations ~0.39 a day through 1939-42, Infantry ~0.33):
    ///   HOI4 doesn't publish it.
    /// - Rewards unlock as mastery passes their thresholds (each 100 by default, cumulative); with all of them the
    ///   track is complete and the grand doctrine's milestone for that track applies. A track without a subdoctrine,
    ///   or a complete one, banks MASTERY_BANK_CONVERSION_RATE 25% of its gain, up to MASTERY_BANK_MAX 200, which the
    ///   next subdoctrine there starts with.
    /// - What a doctrine, reward or milestone gives: its modifiers (one Hoi4Modifiers source), its unit stat blocks
    ///   (Hoi4UnitBonuses, beside the technologies'), its effect block (run once, as it activates), its tactics and
    ///   equipment bonuses (EquipmentBlocks: Hoi4EquipmentBonuses applies them; tactics are kept for combat tactics to come).
    /// - The AI buys subdoctrines for its empty tracks when it has the experience, by HOI4's ai_will_do weights.
    /// Part of the simulation: changes come from commands, scripts and the daily tick. Saved as the section
    /// "doctrines" (everything per country, and the day's combat hours so far); what they give is in the engine's
    /// modifier system (saved there) and the unit bonus caches (dropped by their owner after a load).
    /// </summary>
    public static class Hoi4Doctrines
    {
        const string DataFile = "common/hoi4_doctrines.json5";
        const string LuaFile = "common/doctrines.lua";
        const uint SourceId = 0x04000000;                                    // Hoi4Modifiers custom source

        static readonly FP TargetManpower = FP.FromInt(100000);             // BASE_MASTERY_GAIN_TARGET_MANPOWER
        static readonly FP TrainingFactor = FP.FromDouble(0.1);             // TRAINING_MASTERY_GAIN_FACTOR
        static readonly FP MaxDaily = FP.FromInt(40) / FP.FromInt(30);      // MAX_MONTHLY_MASTERY_GAIN, a day
        static readonly FP BankRate = FP.FromDouble(0.25);                  // MASTERY_BANK_CONVERSION_RATE
        static readonly FP BankMax = FP.FromInt(200);                       // MASTERY_BANK_MAX
        // the gain at TargetManpower: half the cap (calibration, see the summary)
        static readonly FP GainPerMan = MaxDaily / FP.FromInt(2) / TargetManpower;

        // ---- data -----------------------------------------------------------------------------------------------

        public sealed class Gives
        {
            public readonly Dictionary<string, FP> Modifiers = new Dictionary<string, FP>();
            public JObject Units;                   // sub-unit or category -> stats (Hoi4UnitBonuses' format)
            public readonly List<string> Tactics = new List<string>();
            public JObject Equipment;
            public JObject Battalion;               // sub-unit -> { category, stats }: battalion_mult, listed only so far
            public string Lua;                      // "id.field" in doctrines.lua
            public bool Any => Modifiers.Count > 0 || Units != null || Tactics.Count > 0 || Equipment != null || Battalion != null || Lua != null;
        }

        public sealed class TrackDef
        {
            public string Id, Name;
            public string[] From = System.Array.Empty<string>();            // the categories and sub-units that count
            public string[] FromEquipment = System.Array.Empty<string>();   // the equipment that counts
            public FP Multiplier = FP.One;
            public readonly HashSet<string> Counts = new HashSet<string>();   // categories and sub-units
        }

        public sealed class GrandDef
        {
            public string Id, Folder, Name, Desc, XpType;
            public int XpCost;
            public string[] Tracks;
            public Gives Gives;
            public Gives[] Milestones;
        }

        public sealed class Reward { public string Key, Name; public FP Mastery; public Gives Gives; }

        public sealed class SubDef
        {
            public string Id, Name, Desc, XpType;
            public int XpCost;
            public string[] Tracks;
            public bool Multi;
            public string[] Xor;
            public Gives Gives;
            public Reward[] Rewards;
            public TrackDef Mastery;                // its own mastery rules, null: the track's
        }

        static readonly Dictionary<string, string> folderNames = new Dictionary<string, string>();
        static readonly Dictionary<string, int> folderColors = new Dictionary<string, int>();
        static readonly Dictionary<string, TrackDef> tracks = new Dictionary<string, TrackDef>();
        static readonly Dictionary<string, GrandDef> grands = new Dictionary<string, GrandDef>();
        static readonly Dictionary<string, SubDef> subs = new Dictionary<string, SubDef>();
        static JObject start, texts;
        static bool loaded;
        // "id" -> its available trigger as lines (available_tt)
        static readonly Dictionary<string, ScriptTable> trees = new Dictionary<string, ScriptTable>();

        // the scripted parts: "id.field" -> function, and constant AI weights
        static readonly Dictionary<string, ScriptFunctionRef> functions = new Dictionary<string, ScriptFunctionRef>();
        static readonly Dictionary<string, double> constants = new Dictionary<string, double>();
        static bool scriptsLoaded;

        // ---- per country ----------------------------------------------------------------------------------------

        public sealed class TrackState
        {
            public string Track;                    // the track's id
            public string Sub;                      // its subdoctrine, null: none
            public FP Mastery;                      // the subdoctrine's mastery
            public int Rewards;                     // rewards unlocked
            public FP Banked;
            public FP LastGain;                     // what the last day brought, before the bank's share (shown, not saved)
            public bool Complete => Sub != null && subs.TryGetValue(Sub, out var s) && Rewards >= s.Rewards.Length;
        }

        sealed class Timed { public string Name; public FP Value; public int DaysLeft; public string Folder, Grand, Sub, Track; }
        sealed class CostReduction { public string Name, Category; public FP Reduction; public int Uses; }

        sealed class CountryState
        {
            public readonly Dictionary<string, string> Grand = new Dictionary<string, string>();         // folder -> grand
            public readonly Dictionary<string, List<TrackState>> Tracks = new Dictionary<string, List<TrackState>>(); // folder -> its grand's tracks
            public readonly HashSet<string> Completed = new HashSet<string>();                          // subdoctrines ever completed
            public readonly List<Timed> Bonuses = new List<Timed>();                                     // add_mastery_bonus
            public readonly List<Timed> Daily = new List<Timed>();                                       // add_daily_mastery
            public readonly List<CostReduction> Reductions = new List<CostReduction>();
        }

        static readonly Dictionary<ushort, CountryState> countries = new Dictionary<ushort, CountryState>();
        // hours each division fought today (Hoi4Combat), settled daily
        static readonly Dictionary<ushort, int> combatHours = new Dictionary<ushort, int>();

        /// <summary>Bumped on any change a screen would show.</summary>
        public static int Version { get; private set; }

        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.SubsystemRegistration)]
        static void Reset()
        {
            folderNames.Clear(); folderColors.Clear(); tracks.Clear(); grands.Clear(); subs.Clear(); start = null; texts = null; loaded = false;
            trees.Clear(); functions.Clear(); constants.Clear(); scriptsLoaded = false;
            countries.Clear(); combatHours.Clear(); Version = 0;
        }

        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Register()
        {
            if (!Hoi4.Hoi4Scenes.Active) return;
            Hoi4Saves.Register("doctrines", 1, Save, Load,
                missing: () => ArchonLogger.LogWarning("Hoi4Doctrines: the save has no doctrines; the doctrines before it are kept", "game_military"));
        }

        // ---- loading ---------------------------------------------------------------------------------------------

        static bool EnsureLoaded()
        {
            if (loaded) return grands.Count > 0;
            loaded = true;
            if (!DataFileResolver.IsInitialized) { loaded = false; return false; }
            string path = DataFileResolver.Resolve(DataFile);
            if (!File.Exists(path))
            {
                ArchonLogger.LogWarning($"Hoi4Doctrines: no {DataFile} (run Tools/hoi4_convert.py): no doctrines", "game_military");
                return false;
            }
            var root = Json5Loader.LoadJson5File(path);
            if (root["folders"] is JObject f)
                foreach (var p in f.Properties())
                {
                    folderNames[p.Name] = (string)p.Value["name"] ?? p.Name;
                    folderColors[p.Name] = (int?)p.Value["color"] ?? 1;
                }
            if (root["tracks"] is JObject t)
                foreach (var p in t.Properties()) tracks[p.Name] = Track(p.Name, p.Value as JObject);
            if (root["grand"] is JObject g)
                foreach (var p in g.Properties())
                {
                    var o = (JObject)p.Value;
                    var milestones = o["milestones"] as JArray ?? new JArray();
                    var def = new GrandDef
                    {
                        Id = p.Name, Folder = (string)o["folder"], Name = (string)o["name"] ?? p.Name, Desc = (string)o["desc"],
                        XpCost = (int)((double?)o["xp_cost"] ?? 100), XpType = (string)o["xp_type"] ?? "army",
                        Tracks = Strings(o["tracks"]), Gives = ReadGives(o["gives"] as JObject),
                        Milestones = new Gives[milestones.Count],
                    };
                    for (int i = 0; i < milestones.Count; i++) def.Milestones[i] = ReadGives(milestones[i] as JObject);
                    grands[p.Name] = def;
                }
            if (root["sub"] is JObject s)
                foreach (var p in s.Properties())
                {
                    var o = (JObject)p.Value;
                    var rewards = o["rewards"] as JArray ?? new JArray();
                    var def = new SubDef
                    {
                        Id = p.Name, Name = (string)o["name"] ?? p.Name, Desc = (string)o["desc"],
                        XpCost = (int)((double?)o["xp_cost"] ?? 100), XpType = (string)o["xp_type"] ?? "army",
                        Tracks = Strings(o["tracks"]), Multi = (bool?)o["multi"] ?? false, Xor = Strings(o["xor"]),
                        Gives = ReadGives(o["gives"] as JObject), Rewards = new Reward[rewards.Count],
                        Mastery = o["mastery"] is JObject m ? Track(p.Name, m) : null,
                    };
                    for (int i = 0; i < rewards.Count; i++)
                    {
                        var r = (JObject)rewards[i];
                        def.Rewards[i] = new Reward
                        {
                            Key = (string)r["key"], Name = (string)r["name"], Mastery = FP.FromDouble((double?)r["mastery"] ?? 100),
                            Gives = ReadGives(r["gives"] as JObject),
                        };
                    }
                    subs[p.Name] = def;
                }
            start = root["start"] as JObject;
            texts = root["texts"] as JObject;
            ArchonLogger.Log($"Hoi4Doctrines: {grands.Count} grand doctrines, {subs.Count} subdoctrines, {tracks.Count} tracks", "game_military");
            return grands.Count > 0;
        }

        static TrackDef Track(string id, JObject o)
        {
            var t = new TrackDef { Id = id, Name = (string)o?["name"] ?? id, Multiplier = FP.FromDouble((double?)o?["multiplier"] ?? 1) };
            foreach (string c in Strings(o?["categories"])) t.Counts.Add(c);
            foreach (string c in Strings(o?["sub_units"])) t.Counts.Add(c);
            var from = new List<string>(Strings(o?["categories"]));
            from.AddRange(Strings(o?["sub_units"]));
            t.From = from.ToArray();
            t.FromEquipment = Strings(o?["equipment"]);
            return t;
        }

        static string[] Strings(JToken t)
        {
            if (!(t is JArray a)) return System.Array.Empty<string>();
            var list = new string[a.Count];
            for (int i = 0; i < a.Count; i++) list[i] = (string)a[i];
            return list;
        }

        static Gives ReadGives(JObject o)
        {
            var g = new Gives();
            if (o == null) return g;
            if (o["modifiers"] is JObject m)
                foreach (var p in m.Properties()) g.Modifiers[p.Name] = FP.FromDouble((double)p.Value);
            g.Units = o["units"] as JObject;
            foreach (string t in Strings(o["tactics"])) g.Tactics.Add(t);
            g.Equipment = o["equipment"] as JObject;
            g.Battalion = o["battalion"] as JObject;
            g.Lua = (string)o["lua"];
            return g;
        }

        /// <summary>The scripted parts (doctrines.lua) once the script engine runs.</summary>
        static void EnsureScripts()
        {
            if (scriptsLoaded) return;
            var engine = Hoi4Script.Engine;
            if (engine == null || !DataFileResolver.IsInitialized) return;
            scriptsLoaded = true;
            string path = DataFileResolver.Resolve(LuaFile);
            if (!File.Exists(path)) return;
            engine.SetFunction("doctrine_scripts", (ref ScriptCall call) =>
            {
                string id = call.String(0);
                var t = call.Table(1);
                if (id == null || !t.IsValid) return;
                var names = new List<string>();
                t.FieldNames(names);
                foreach (string field in names)
                {
                    var v = t[field];
                    if (field == "available_tt") { trees[id] = v.Table; continue; }
                    if (v.Function.IsValid) functions[id + "." + field] = v.Function;
                    else constants[id + "." + field] = v.Number(1);
                }
            });
            if (!engine.RunFile(path)) ArchonLogger.LogWarning($"Hoi4Doctrines: {LuaFile} failed: {engine.LastError}", "game_military");
        }

        /// <summary>The modifier keys doctrines read: the cost factors and the mastery gain factors (Hoi4Modifiers
        /// gives them ids at its start).</summary>
        public static IEnumerable<string> ModifierKeys()
        {
            if (!EnsureLoaded()) yield break;
            foreach (string f in folderNames.Keys)
            {
                yield return f + "_doctrine_cost_factor";
                yield return f + "_track_mastery_gain_factor";
            }
            foreach (string g in grands.Keys) yield return g + "_mastery_gain_factor";
            foreach (string s in subs.Keys) yield return s + "_mastery_gain_factor";
            foreach (string t in tracks.Keys) yield return t + "_track_mastery_gain_factor";
        }

        // ---- start -----------------------------------------------------------------------------------------------

        /// <summary>Every country's starting doctrines (history: set_grand_doctrine, set_sub_doctrine, add_mastery),
        /// free, their effect blocks not run (the start's own state already has them). From Hoi4Research.Start, after
        /// the modifiers and the technologies.</summary>
        public static void Initialize(GameState gameState)
        {
            countries.Clear();
            combatHours.Clear();
            if (!EnsureLoaded() || start == null) return;
            var props = new List<JProperty>(start.Properties());
            props.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
            foreach (var p in props)
            {
                ushort c = gameState.Countries.GetCountryIdFromTag(p.Name);
                if (c == 0 || !(p.Value is JObject o)) continue;
                foreach (string g in Strings(o["grand"])) SetGrand(c, g, runEffects: false, quiet: true);
                foreach (string s in Strings(o["sub"])) SetSub(c, s, null, runEffects: false, quiet: true);
                if (o["mastery"] is JObject m)
                    foreach (var mp in m.Properties()) AddMastery(c, FP.FromDouble((double)mp.Value), null, null, mp.Name, null, -1, runEffects: false);
                Apply(c, quiet: true);
            }
            Version++;
        }

        /// <summary>A civil war's new country (Hoi4CivilWars): the original's grand doctrines, tracks with their
        /// subdoctrines, mastery and rewards, and the subdoctrines ever completed; what they give follows. Timed
        /// bonuses and cost reductions stay with the original. Part of the simulation.</summary>
        public static void CloneCountry(ushort from, ushort to)
        {
            if (from == to || to == 0 || !countries.TryGetValue(from, out var src)) return;
            var c = new CountryState();
            foreach (var kv in src.Grand) c.Grand[kv.Key] = kv.Value;
            foreach (var kv in src.Tracks)
            {
                var list = new List<TrackState>();
                foreach (var t in kv.Value)
                    list.Add(new TrackState { Track = t.Track, Sub = t.Sub, Mastery = t.Mastery, Rewards = t.Rewards, Banked = t.Banked });
                c.Tracks[kv.Key] = list;
            }
            c.Completed.UnionWith(src.Completed);
            countries[to] = c;
            Apply(to, quiet: true);
            Version++;
        }

        // ---- reads -----------------------------------------------------------------------------------------------

        static CountryState Of(ushort country)
        {
            if (!countries.TryGetValue(country, out var s)) countries[country] = s = new CountryState();
            return s;
        }

        public static bool Ready => EnsureLoaded();
        public static IEnumerable<string> Folders => folderNames.Keys;
        public static string FolderName(string folder) => folder != null && folderNames.TryGetValue(folder, out var n) ? n : folder;
        /// <summary>The folder's frame, from 1, of the doctrine view's coloured sprites (color_frame).</summary>
        public static int FolderColor(string folder) => folder != null && folderColors.TryGetValue(folder, out int c) ? c : 1;
        public static GrandDef Grand(string id) => id != null && grands.TryGetValue(id, out var g) ? g : null;
        public static SubDef Sub(string id) => id != null && subs.TryGetValue(id, out var s) ? s : null;
        public static TrackDef TrackOf(string id) => id != null && tracks.TryGetValue(id, out var t) ? t : null;
        public static IEnumerable<GrandDef> Grands => grands.Values;

        // ---- for the tooltips ------------------------------------------------------------------------------------

        public static double BankShare => BankRate.ToDouble();
        public static double BankLimit => BankMax.ToDouble();
        public static double TrainingShare => TrainingFactor.ToDouble();

        /// <summary>A name the converter wrote for the tooltips: KIND "tactics", "units" (sub-units and categories),
        /// "equipment", "stats" or "terrain".</summary>
        public static string TextOf(string kind, string id)
        {
            EnsureLoaded();
            string name = (string)texts?[kind]?[id];
            return string.IsNullOrEmpty(name) ? id : name;
        }

        /// <summary>The doctrine's available trigger as lines (Hoi4TriggerText); invalid when it has none.</summary>
        public static ScriptTable AvailableTree(string doctrine)
        {
            EnsureScripts();
            return doctrine != null && trees.TryGetValue(doctrine, out var t) ? t : default;
        }

        /// <summary>What the effect block of a doctrine, reward or milestone would do (null: it has none).</summary>
        public static EffectDescription DescribeEffect(ushort country, Gives g)
        {
            if (g?.Lua == null) return null;
            EnsureScripts();
            return functions.TryGetValue(g.Lua, out var f) ? Hoi4Script.Describe(f, country, 1) : null;
        }

        /// <summary>The folder's doctrine cost factor from modifiers (-0.1: a tenth less), and the reduction of the
        /// next purchase with its uses left (null name: none).</summary>
        public static double CostFactor(ushort country, string folder) =>
            folder == null ? 0 : Hoi4Modifiers.Sum(country, folder + "_doctrine_cost_factor").ToDouble();

        public static (string name, double reduction, int uses) NextReduction(ushort country, string folder)
        {
            var r = BestReduction(country, folder);
            return r == null ? (null, 0, 0) : (r.Name, r.Reduction.ToDouble(), r.Uses);
        }
        public static IEnumerable<SubDef> Subs => subs.Values;

        /// <summary>The country's grand doctrine in a folder (null: none).</summary>
        public static string GrandOf(ushort country, string folder) =>
            countries.TryGetValue(country, out var s) && folder != null && s.Grand.TryGetValue(folder, out var g) ? g : null;

        /// <summary>The country's tracks in a folder, in the grand doctrine's order (empty: no grand doctrine).</summary>
        public static IReadOnlyList<TrackState> TracksOf(ushort country, string folder) =>
            countries.TryGetValue(country, out var s) && folder != null && s.Tracks.TryGetValue(folder, out var l)
                ? l : (IReadOnlyList<TrackState>)System.Array.Empty<TrackState>();

        static IEnumerable<(string folder, int index, TrackState t)> AllTracks(ushort country)
        {
            if (!countries.TryGetValue(country, out var s)) yield break;
            var folders = new List<string>(s.Tracks.Keys);
            folders.Sort(System.StringComparer.Ordinal);
            foreach (string f in folders)
            {
                var list = s.Tracks[f];
                for (int i = 0; i < list.Count; i++) yield return (f, i, list[i]);
            }
        }

        /// <summary>has_doctrine: the grand doctrine or subdoctrine is active.</summary>
        public static bool Has(ushort country, string doctrine)
        {
            if (!countries.TryGetValue(country, out var s) || doctrine == null) return false;
            if (s.Grand.ContainsValue(doctrine)) return true;
            foreach (var (_, _, t) in AllTracks(country)) if (t.Sub == doctrine) return true;
            return false;
        }

        public static bool HasCompletedSub(ushort country, string sub) => countries.TryGetValue(country, out var s) && s.Completed.Contains(sub);

        public static bool HasCompletedTrack(ushort country, string track)
        {
            foreach (var (_, _, t) in AllTracks(country)) if (t.Track == track && t.Complete) return true;
            return false;
        }

        public static bool HasSubInTrack(ushort country, string track)
        {
            foreach (var (_, _, t) in AllTracks(country)) if (t.Track == track && t.Sub != null) return true;
            return false;
        }

        /// <summary>The most mastery any track of the type (null: any) has.</summary>
        public static FP MasteryOf(ushort country, string track)
        {
            FP best = FP.Zero;
            foreach (var (_, _, t) in AllTracks(country))
                if ((track == null || t.Track == track) && t.Sub != null && t.Mastery > best) best = t.Mastery;
            return best;
        }

        /// <summary>Rewards unlocked for the subdoctrine (0 when not active).</summary>
        public static int MasteryLevel(ushort country, string sub)
        {
            int best = 0;
            foreach (var (_, _, t) in AllTracks(country)) if (t.Sub == sub && t.Rewards > best) best = t.Rewards;
            return best;
        }

        // ---- cost ------------------------------------------------------------------------------------------------

        static string FolderOf(string doctrine)
        {
            if (Grand(doctrine) is GrandDef g) return g.Folder;
            if (Sub(doctrine) is SubDef s)
                foreach (var gd in grands.Values)
                    foreach (string t in gd.Tracks)
                        if (System.Array.IndexOf(s.Tracks, t) >= 0) return gd.Folder;
            return null;
        }

        static Hoi4Experience.Kind KindOf(string xpType) =>
            xpType == "navy" ? Hoi4Experience.Kind.Navy : xpType == "air" ? Hoi4Experience.Kind.Air : Hoi4Experience.Kind.Army;

        /// <summary>The experience a doctrine costs the country now, and which experience.</summary>
        public static int Cost(ushort country, string doctrine, out Hoi4Experience.Kind kind)
        {
            var g = Grand(doctrine);
            var s = g == null ? Sub(doctrine) : null;
            kind = KindOf(g?.XpType ?? s?.XpType);
            if (g == null && s == null) return 0;
            string folder = FolderOf(doctrine);
            FP cost = FP.FromInt(g?.XpCost ?? s.XpCost) * FP.Max(FP.Zero, FP.One + Hoi4Modifiers.Sum(country, folder + "_doctrine_cost_factor"));
            var r = BestReduction(country, folder);
            if (r != null) cost = cost * FP.Max(FP.Zero, FP.One - r.Reduction);
            return System.Math.Max(0, (cost + FP.FromDouble(0.5)).ToInt());
        }

        static CostReduction BestReduction(ushort country, string folder)
        {
            if (!countries.TryGetValue(country, out var s) || folder == null) return null;
            CostReduction best = null;
            foreach (var r in s.Reductions)
                if (r.Uses > 0 && (r.Category == folder + "_doctrine" || r.Category == folder) && (best == null || r.Reduction > best.Reduction))
                    best = r;
            return best;
        }

        /// <summary>Whether the country may buy the doctrine now (into the track: an index into its folder's tracks
        /// for a subdoctrine, -1 for the first empty one that takes it), and why not.</summary>
        public static bool CanBuy(ushort country, string doctrine, int trackIndex, out string why)
        {
            why = null;
            if (!EnsureLoaded()) { why = "No doctrines"; return false; }
            int cost = Cost(country, doctrine, out var kind);
            if (Grand(doctrine) is GrandDef g)
            {
                if (GrandOf(country, g.Folder) == doctrine) { why = "Already active"; return false; }
                if (!Allowed(country, doctrine)) { why = "Not available"; return false; }
            }
            else if (Sub(doctrine) is SubDef s)
            {
                if (TrackFor(country, s, trackIndex) == null) { why = "No track takes it"; return false; }
                if (!Allowed(country, doctrine)) { why = "Not available"; return false; }
            }
            else { why = "No such doctrine"; return false; }
            if (Hoi4Experience.Of(country, kind) < FP.FromInt(cost)) { why = $"Needs {cost} experience"; return false; }
            return true;
        }

        static bool Allowed(ushort country, string doctrine) => IsVisible(country, doctrine) && IsAvailable(country, doctrine);

        /// <summary>The doctrine's visible trigger: whether the country's lists show it at all.</summary>
        public static bool IsVisible(ushort country, string doctrine) => Holds(country, doctrine, "visible");

        /// <summary>The doctrine's available trigger: whether the country may take it.</summary>
        public static bool IsAvailable(ushort country, string doctrine) => Holds(country, doctrine, "available");

        static bool Holds(ushort country, string doctrine, string field)
        {
            EnsureScripts();
            return !functions.TryGetValue(doctrine + "." + field, out var f) || Hoi4Script.Test(f, country);
        }

        /// <summary>What the folder's doctrines cost the country now, as a share of their own cost less one (-0.1:
        /// a tenth off): the folder's cost factor and the best cost reduction that applies.</summary>
        public static double CostChange(ushort country, string folder)
        {
            if (folder == null) return 0;
            FP factor = FP.Max(FP.Zero, FP.One + Hoi4Modifiers.Sum(country, folder + "_doctrine_cost_factor"));
            var r = BestReduction(country, folder);
            if (r != null) factor = factor * FP.Max(FP.Zero, FP.One - r.Reduction);
            return factor.ToDouble() - 1.0;
        }

        /// <summary>The track a subdoctrine goes into: the one asked for if it takes it, else the first empty one that
        /// does, else the first that does; null when none, or when it is in another track already (not multi) or an
        /// xor'd one sits in the folder.</summary>
        static TrackState TrackFor(ushort country, SubDef s, int index)
        {
            if (!countries.TryGetValue(country, out var cs)) return null;
            TrackState pick = null, empty = null;
            foreach (var kv in cs.Tracks)
                for (int i = 0; i < kv.Value.Count; i++)
                {
                    var t = kv.Value[i];
                    if (System.Array.IndexOf(s.Tracks, t.Track) < 0) continue;
                    if (t.Sub == s.Id && !s.Multi) return null;           // already there
                    if (index >= 0 && i == index) return t;
                    if (index < 0 && t.Sub == null && empty == null) empty = t;
                    if (index < 0 && pick == null) pick = t;
                }
            foreach (var kv in cs.Tracks)
                foreach (var t in kv.Value)
                    if (t.Sub != null && s.Xor != null && System.Array.IndexOf(s.Xor, t.Sub) >= 0) return null;
            return index >= 0 ? null : empty ?? pick;
        }

        // ---- changes ---------------------------------------------------------------------------------------------

        /// <summary>BuyDoctrineCommand: pay and take the doctrine. False (nothing changed) when CanBuy says no.</summary>
        public static bool Buy(ushort country, string doctrine, int trackIndex)
        {
            if (!CanBuy(country, doctrine, trackIndex, out _)) return false;
            int cost = Cost(country, doctrine, out var kind);
            string folder = FolderOf(doctrine);
            var r = BestReduction(country, folder);
            if (r != null) r.Uses--;
            Of(country).Reductions.RemoveAll(x => x.Uses <= 0);
            Hoi4Experience.Add(country, kind, -FP.FromInt(cost));
            bool ok = Grand(doctrine) != null ? SetGrand(country, doctrine, true, false) : SetSub(country, doctrine, trackIndex, true, false);
            Core.Recording.SessionRecorder.Note("doctrine", "bought", country, 0, 0, 0, $"{doctrine} for {cost} {kind} experience");
            return ok;
        }

        /// <summary>The folder's grand doctrine becomes this one (set_grand_doctrine: free): its tracks open empty,
        /// the old one's tracks and their mastery go.</summary>
        public static bool SetGrand(ushort country, string grand, bool runEffects, bool quiet)
        {
            var g = Grand(grand);
            if (g == null || g.Folder == null) return false;
            var s = Of(country);
            if (s.Grand.TryGetValue(g.Folder, out var old) && old == grand) return false;
            s.Grand[g.Folder] = grand;
            var list = new List<TrackState>();
            foreach (string t in g.Tracks) list.Add(new TrackState { Track = t });
            s.Tracks[g.Folder] = list;
            if (runEffects) RunGives(country, g.Gives);
            if (!quiet) { Apply(country, false); Note(country, "grand", $"{g.Folder}: {grand}" + (old != null ? $" (was {old})" : "")); }
            return true;
        }

        /// <summary>The subdoctrine goes into a track (set_sub_doctrine: free); it starts from the track's banked
        /// mastery, the old one's mastery goes.</summary>
        public static bool SetSub(ushort country, string sub, int? trackIndex, bool runEffects, bool quiet)
        {
            var s = Sub(sub);
            if (s == null) return false;
            var t = TrackFor(country, s, trackIndex ?? -1);
            if (t == null) return false;
            string old = t.Sub;
            t.Sub = sub;
            t.Mastery = FP.Zero;
            t.Rewards = 0;
            if (runEffects) RunGives(country, s.Gives);
            FP banked = t.Banked;
            t.Banked = FP.Zero;
            if (banked > FP.Zero) Gain(country, FolderOfTrack(country, t), t, banked, runEffects);
            if (!quiet) { Apply(country, false); Note(country, "sub", $"{t.Track}: {sub}" + (old != null ? $" (was {old})" : "")); }
            return true;
        }

        static string FolderOfTrack(ushort country, TrackState t)
        {
            foreach (var (f, _, x) in AllTracks(country)) if (x == t) return f;
            return null;
        }

        static bool Matches(ushort country, string folder, int index, TrackState t, string fFolder, string fGrand, string fSub, string fTrack, int fIndex) =>
            (fFolder == null || fFolder == folder) && (fGrand == null || GrandOf(country, folder) == fGrand)
            && (fSub == null || t.Sub == fSub) && (fTrack == null || t.Track == fTrack) && (fIndex < 0 || fIndex == index);

        /// <summary>add_mastery: to every track that passes the filters (null / -1: any).</summary>
        public static void AddMastery(ushort country, FP amount, string folder, string grand, string sub, string track, int index, bool runEffects = true)
        {
            var list = new List<(string, TrackState)>();
            foreach (var (f, i, t) in AllTracks(country))
                if (Matches(country, f, i, t, folder, grand, sub, track, index)) list.Add((f, t));
            foreach (var (f, t) in list) Gain(country, f, t, amount, runEffects);
            if (list.Count > 0 && runEffects) Apply(country, false);
        }

        public static void AddDailyMastery(ushort country, FP amount, int days, string name, string folder, string grand, string sub, string track) =>
            Of(country).Daily.Add(new Timed { Name = name, Value = amount, DaysLeft = days, Folder = folder, Grand = grand, Sub = sub, Track = track });

        public static void AddMasteryBonus(ushort country, FP bonus, int days, string name, string folder, string grand, string sub, string track) =>
            Of(country).Bonuses.Add(new Timed { Name = name, Value = bonus, DaysLeft = days, Folder = folder, Grand = grand, Sub = sub, Track = track });

        public static void AddCostReduction(ushort country, string name, string category, FP reduction, int uses)
        {
            if (uses <= 0 || reduction <= FP.Zero) return;
            Of(country).Reductions.Add(new CostReduction { Name = name, Category = category, Reduction = reduction, Uses = uses });
            Version++;
        }

        /// <summary>Mastery into a track: the subdoctrine's (rewards and the milestone unlock as it passes their
        /// thresholds), or the bank when it has none or is complete.</summary>
        static void Gain(ushort country, string folder, TrackState t, FP amount, bool runEffects)
        {
            if (amount <= FP.Zero) return;
            var s = Sub(t.Sub);
            if (s == null || t.Complete)
            {
                t.Banked = FP.Min(BankMax, t.Banked + amount * BankRate);
                return;
            }
            t.Mastery += amount;
            FP need = FP.Zero;
            for (int i = 0; i < s.Rewards.Length; i++)
            {
                need += s.Rewards[i].Mastery;
                if (i < t.Rewards || t.Mastery < need) continue;
                t.Rewards = i + 1;
                if (runEffects) RunGives(country, s.Rewards[i].Gives);
                Note(country, "reward", $"{s.Id} {i + 1}/{s.Rewards.Length} ({s.Rewards[i].Name})");
                if (t.Rewards == s.Rewards.Length)
                {
                    Of(country).Completed.Add(s.Id);
                    var g = Grand(GrandOf(country, folder));
                    int index = g != null ? System.Array.IndexOf(g.Tracks, t.Track) : -1;
                    if (g != null && index >= 0 && index < g.Milestones.Length)
                    {
                        if (runEffects) RunGives(country, g.Milestones[index]);
                        Note(country, "milestone", $"{g.Id}: {t.Track}");
                    }
                }
            }
        }

        static void RunGives(ushort country, Gives g)
        {
            if (g?.Lua == null) return;
            EnsureScripts();
            if (functions.TryGetValue(g.Lua, out var f)) Hoi4Script.RunEffect(f, country, (int)(country * 7919u + (uint)g.Lua.Length));
        }

        static void Note(ushort country, string kind, string text)
        {
            Version++;
            Core.Recording.SessionRecorder.Note("doctrine", kind, country, 0, 0, 0, text);
        }

        // ---- what it all gives -----------------------------------------------------------------------------------

        static IEnumerable<Gives> Active(ushort country)
        {
            if (!countries.TryGetValue(country, out var s)) yield break;
            var folders = new List<string>(s.Grand.Keys);
            folders.Sort(System.StringComparer.Ordinal);
            foreach (string f in folders)
            {
                var g = Grand(s.Grand[f]);
                if (g == null) continue;
                yield return g.Gives;
                if (!s.Tracks.TryGetValue(f, out var list)) continue;
                foreach (var t in list)
                {
                    var sub = Sub(t.Sub);
                    if (sub == null) continue;
                    yield return sub.Gives;
                    for (int i = 0; i < t.Rewards && i < sub.Rewards.Length; i++) yield return sub.Rewards[i].Gives;
                    int index = System.Array.IndexOf(g.Tracks, t.Track);
                    if (t.Complete && index >= 0 && index < g.Milestones.Length) yield return g.Milestones[index];
                }
            }
        }

        /// <summary>The unit stat blocks of every active doctrine, reward and milestone (Hoi4UnitBonuses).</summary>
        public static IEnumerable<JObject> UnitBlocks(ushort country)
        {
            foreach (var g in Active(country)) if (g.Units != null) yield return g.Units;
        }

        /// <summary>The equipment bonus blocks of every active doctrine, reward and milestone (Hoi4EquipmentBonuses):
        /// {archetype, type or group: {stat: share}}.</summary>
        public static IEnumerable<JObject> EquipmentBlocks(ushort country)
        {
            foreach (var g in Active(country)) if (g.Equipment != null) yield return g.Equipment;
        }

        /// <summary>The tactics active doctrines enable (kept for the combat tactics to come).</summary>
        public static IEnumerable<string> Tactics(ushort country)
        {
            foreach (var g in Active(country)) foreach (string t in g.Tactics) yield return t;
        }

        /// <summary>Modifiers and unit bonuses follow the country's doctrines.</summary>
        static void Apply(ushort country, bool quiet)
        {
            var sum = new Dictionary<string, FP>();
            foreach (var g in Active(country))
                foreach (var kv in g.Modifiers)
                    sum[kv.Key] = (sum.TryGetValue(kv.Key, out var v) ? v : FP.Zero) + kv.Value;
            var sorted = new List<KeyValuePair<string, FP>>(sum);
            sorted.Sort((a, b) => string.CompareOrdinal(a.Key, b.Key));
            Hoi4Modifiers.NameSource(Core.Modifiers.ModifierSource.SourceType.Custom, SourceId, _ => "Doctrines");
            if (Hoi4Modifiers.SetSource(country, Core.Modifiers.ModifierSource.SourceType.Custom, SourceId, sorted) && !quiet)
                Hoi4Modifiers.NotifyChanged(country);
            if (quiet) Hoi4UnitBonuses.Clear(country);
            else Hoi4Divisions.Instance?.BonusesChanged(country, "doctrine_bonus", "doctrines");
        }

        // ---- the day ---------------------------------------------------------------------------------------------

        /// <summary>From Hoi4Combat, every hour: the division fought this hour.</summary>
        public static void CombatHour(ushort unit)
        {
            combatHours.TryGetValue(unit, out int h);
            combatHours[unit] = h + 1;
        }

        /// <summary>Daily, from Hoi4Simulation: mastery from the day's battles and exercises, the timed bonuses and
        /// daily mastery, then the AI's purchases (each country on its own day of the week).</summary>
        public static void SimulateDay(GameState gameState, IEnumerable<ushort> order, int day, System.Func<ushort, bool> runsAI)
        {
            if (!EnsureLoaded()) { combatHours.Clear(); return; }
            var divisions = Hoi4Divisions.Instance;
            // each country's contributing men per sub-unit and categories: (men, sub-unit) per division part
            var men = new Dictionary<ushort, List<(FP men, string subUnit)>>();
            if (divisions != null)
            {
                var ids = new List<ushort>(divisions.All.Keys);
                ids.Sort();
                foreach (ushort id in ids)
                {
                    var d = divisions.All[id];
                    if (!gameState.Units.HasUnit(id) || d.Parts == null || d.MaxStrength <= FP.Zero) continue;
                    FP share = combatHours.TryGetValue(id, out int h) ? FP.FromInt(System.Math.Min(24, h)) / FP.FromInt(24) : FP.Zero;
                    if (Hoi4Training.IsTraining(id)) share = FP.Max(share, TrainingFactor);
                    if (share <= FP.Zero) continue;
                    ushort c = gameState.Units.GetUnit(id).countryID;
                    if (!men.TryGetValue(c, out var list)) men[c] = list = new List<(FP, string)>();
                    FP strength = d.Strength / d.MaxStrength;
                    foreach (var part in d.Parts)
                    {
                        int mp = (int?)divisions.SubUnit(part.SubUnit)?["manpower"] ?? 0;
                        if (mp > 0) list.Add((FP.FromInt(mp) * strength * share, part.SubUnit));
                    }
                }
            }
            combatHours.Clear();

            foreach (ushort c in order)
            {
                if (!countries.TryGetValue(c, out var s)) continue;
                bool changed = false;
                men.TryGetValue(c, out var parts);
                foreach (var (folder, index, t) in new List<(string, int, TrackState)>(AllTracks(c)))
                {
                    var def = Sub(t.Sub)?.Mastery ?? TrackOf(t.Track);
                    FP gain = FP.Zero;
                    if (def != null && parts != null)
                    {
                        FP m = FP.Zero;
                        foreach (var (n, unit) in parts) if (Counts(divisions, def, unit)) m += n;
                        m *= def.Multiplier;
                        if (m > FP.Zero)
                        {
                            // linear to the target, then towards the cap: half the cap at the target, all of it never
                            // quite (fixed point throughout: the simulation's numbers must match on every machine)
                            gain = m <= TargetManpower ? GainPerMan * m
                                : GainPerMan * TargetManpower * (FP.FromInt(2) - TargetManpower / m);
                            gain = FP.Min(MaxDaily, gain);
                        }
                    }
                    FP factor = FP.One + Hoi4Modifiers.Sum(c, folder + "_track_mastery_gain_factor")
                                + Hoi4Modifiers.Sum(c, t.Track + "_track_mastery_gain_factor");
                    string grand = GrandOf(c, folder);
                    if (grand != null) factor += Hoi4Modifiers.Sum(c, grand + "_mastery_gain_factor");
                    if (t.Sub != null) factor += Hoi4Modifiers.Sum(c, t.Sub + "_mastery_gain_factor");
                    foreach (var b in s.Bonuses) if (Matches(c, folder, index, t, b.Folder, b.Grand, b.Sub, b.Track, -1)) factor += b.Value;
                    gain *= FP.Max(FP.Zero, factor);
                    foreach (var dm in s.Daily) if (Matches(c, folder, index, t, dm.Folder, dm.Grand, dm.Sub, dm.Track, -1)) gain += dm.Value;
                    t.LastGain = FP.Max(FP.Zero, gain);
                    if (gain <= FP.Zero) continue;
                    int before = t.Rewards;
                    Gain(c, folder, t, gain, true);
                    if (t.Rewards != before) changed = true;
                }
                foreach (var b in s.Bonuses) b.DaysLeft--;
                foreach (var dm in s.Daily) dm.DaysLeft--;
                s.Bonuses.RemoveAll(b => b.DaysLeft <= 0);
                s.Daily.RemoveAll(b => b.DaysLeft <= 0);
                if (changed) Apply(c, false);
                if (runsAI(c) && (day + c) % 7 == 0) AiBuy(gameState, c);
            }
        }

        static bool Counts(Hoi4Divisions divisions, TrackDef def, string subUnit)
        {
            if (def.Counts.Contains(subUnit)) return true;
            if (divisions?.SubUnit(subUnit)?["categories"] is JArray cats)
                foreach (var cat in cats) if (def.Counts.Contains((string)cat)) return true;
            return false;
        }

        // ---- AI --------------------------------------------------------------------------------------------------

        /// <summary>The AI buys, for its tracks without a subdoctrine, the one with the best ai_will_do weight that it can
        /// afford, through the command like the player.</summary>
        static void AiBuy(GameState gameState, ushort country)
        {
            EnsureScripts();
            var tracksNow = new List<(string, int, TrackState)>(AllTracks(country));
            foreach (var (folder, index, t) in tracksNow)
            {
                if (t.Sub != null) continue;
                string best = null;
                double bestWeight = 0;
                var candidates = new List<string>(subs.Keys);
                candidates.Sort(System.StringComparer.Ordinal);
                foreach (string id in candidates)
                {
                    var s = subs[id];
                    if (System.Array.IndexOf(s.Tracks, t.Track) < 0) continue;
                    double w = Weight(country, id);
                    if (w <= bestWeight || !CanBuy(country, id, index, out _)) continue;
                    best = id;
                    bestWeight = w;
                }
                if (best == null) continue;
                gameState.TryExecuteCommand(new BuyDoctrineCommand { CountryId = country, Doctrine = best, TrackIndex = index }, out _);
            }
        }

        static double Weight(ushort country, string doctrine)
        {
            if (functions.TryGetValue(doctrine + ".ai", out var f)) return Hoi4Script.Number(f, country, 0);
            return constants.TryGetValue(doctrine + ".ai", out double v) ? v : 1;
        }

        // ---- saves (section "doctrines", Docs/save-load.md) ------------------------------------------------------
        // Per country: grand doctrines by folder, the tracks (subdoctrine, mastery, rewards, bank), the subdoctrines
        // ever completed, the timed mastery bonuses and daily mastery, the cost reductions; and the hours each
        // division fought today (settled at the day's end). Doctrines by id. LastGain is shown only: not saved.

        static void Save(BinaryWriter w)
        {
            var ids = new List<ushort>(countries.Keys);
            ids.Sort();
            w.Write(ids.Count);
            foreach (ushort id in ids)
            {
                var c = countries[id];
                w.Write(id);
                w.WriteMap(c.Grand, Hoi4SaveIO.Str, Hoi4SaveIO.Str);
                w.WriteMap(c.Tracks, Hoi4SaveIO.Str, (bw, list) =>
                {
                    bw.Write(list.Count);
                    foreach (var t in list)
                    {
                        bw.WriteStr(t.Track);
                        bw.WriteNullable(t.Sub);
                        bw.WriteFP(t.Mastery);
                        bw.Write(t.Rewards);
                        bw.WriteFP(t.Banked);
                    }
                });
                w.WriteSet(c.Completed);
                WriteTimed(w, c.Bonuses);
                WriteTimed(w, c.Daily);
                w.Write(c.Reductions.Count);
                foreach (var r in c.Reductions)
                {
                    w.WriteNullable(r.Name);
                    w.WriteNullable(r.Category);
                    w.WriteFP(r.Reduction);
                    w.Write(r.Uses);
                }
            }
            w.WriteMap(combatHours, Hoi4SaveIO.U16, Hoi4SaveIO.I32);
        }

        static void WriteTimed(BinaryWriter w, List<Timed> list)
        {
            w.Write(list.Count);
            foreach (var t in list)
            {
                w.WriteNullable(t.Name);
                w.WriteFP(t.Value);
                w.Write(t.DaysLeft);
                w.WriteNullable(t.Folder);
                w.WriteNullable(t.Grand);
                w.WriteNullable(t.Sub);
                w.WriteNullable(t.Track);
            }
        }

        static void ReadTimed(BinaryReader r, List<Timed> into)
        {
            int n = r.ReadInt32();
            for (int i = 0; i < n; i++)
                into.Add(new Timed
                {
                    Name = r.ReadNullable(), Value = r.ReadFP(), DaysLeft = r.ReadInt32(),
                    Folder = r.ReadNullable(), Grand = r.ReadNullable(), Sub = r.ReadNullable(), Track = r.ReadNullable(),
                });
        }

        static void Load(BinaryReader r, int version)
        {
            EnsureLoaded();
            countries.Clear();
            combatHours.Clear();
            int n = r.ReadInt32();
            for (int k = 0; k < n; k++)
            {
                ushort id = r.ReadUInt16();
                var c = new CountryState();
                var grand = new Dictionary<string, string>();
                r.ReadMap(grand, Hoi4SaveIO.ReadStr, Hoi4SaveIO.ReadStr);
                var folders = new Dictionary<string, List<TrackState>>();
                r.ReadMap(folders, Hoi4SaveIO.ReadStr, br =>
                {
                    int m = br.ReadInt32();
                    var list = new List<TrackState>(m);
                    for (int i = 0; i < m; i++)
                        list.Add(new TrackState { Track = br.ReadString(), Sub = br.ReadNullable(), Mastery = br.ReadFP(), Rewards = br.ReadInt32(), Banked = br.ReadFP() });
                    return list;
                });
                foreach (var kv in grand)
                {
                    if (Grand(kv.Value) == null)
                    {
                        ArchonLogger.LogWarning($"Hoi4Doctrines: the save's grand doctrine {kv.Value} is no longer a doctrine", "game_military");
                        continue;
                    }
                    c.Grand[kv.Key] = kv.Value;
                    if (!folders.TryGetValue(kv.Key, out var list)) continue;
                    foreach (var t in list)
                        if (t.Sub != null && Sub(t.Sub) == null)
                        {
                            ArchonLogger.LogWarning($"Hoi4Doctrines: the save's subdoctrine {t.Sub} is no longer a doctrine", "game_military");
                            t.Sub = null;
                            t.Mastery = FP.Zero;
                            t.Rewards = 0;
                        }
                    c.Tracks[kv.Key] = list;
                }
                r.ReadSet(c.Completed);
                ReadTimed(r, c.Bonuses);
                ReadTimed(r, c.Daily);
                int reductions = r.ReadInt32();
                for (int i = 0; i < reductions; i++)
                    c.Reductions.Add(new CostReduction { Name = r.ReadNullable(), Category = r.ReadNullable(), Reduction = r.ReadFP(), Uses = r.ReadInt32() });
                countries[id] = c;
            }
            r.ReadMap(combatHours, Hoi4SaveIO.ReadU16, Hoi4SaveIO.ReadI32);
            Version++;
        }
    }

    /// <summary>Buy a grand doctrine or a subdoctrine with experience (Hoi4Doctrines.Buy); TrackIndex: the track in
    /// its folder a subdoctrine goes into, -1 for the first empty one that takes it.</summary>
    public sealed class BuyDoctrineCommand : BaseCommand
    {
        public ushort CountryId;
        public string Doctrine = "";
        public int TrackIndex = -1;

        public override bool Validate(GameState gameState) => Hoi4Doctrines.CanBuy(CountryId, Doctrine, TrackIndex, out _);
        public override void Execute(GameState gameState) => Hoi4Doctrines.Buy(CountryId, Doctrine, TrackIndex);
        public override void Undo(GameState gameState) { }
        public override void Serialize(BinaryWriter w) { w.Write(CountryId); w.Write(Doctrine ?? ""); w.Write(TrackIndex); }
        public override void Deserialize(BinaryReader r) { CountryId = r.ReadUInt16(); Doctrine = r.ReadString(); TrackIndex = r.ReadInt32(); }
    }
}
