using System.Collections.Generic;
using System.IO;
using Core;
using Core.Loaders;
using Core.Modding;
using Newtonsoft.Json.Linq;

namespace Hoi4.Modifiers
{
    /// <summary>
    /// GAME: HOI4's cosmetic tags (set_cosmetic_tag, drop_cosmetic_tag, has_cosmetic_tag). A country wearing one is
    /// named, flagged and coloured by it: the British Raj is RAJ wearing RAJ_UK from the start; an independent India
    /// drops it. The data is common/hoi4_cosmetic.json5 (the converter's write_cosmetic): each cosmetic tag's own names
    /// (plain, definite, adjective, per ideology) and map colour, the start's, and the own colour of countries whose
    /// start cosmetic tag recolours them.
    /// - Names: Hoi4Politics.CountryName and FillCountry ask Name/Def/Adj first; a cosmetic tag without a name for the
    ///   ruling ideology falls back to its plain name, one without names at all to the country's own.
    /// - Flags: Hoi4Flags.Path looks for COS_ruling.png, then COS.png.
    /// - Colour: the engine's country colour (SetCountryColor, which repaints the political palette); dropping it
    ///   (or a cosmetic tag without a colour) brings back the country's own.
    /// - The map label is placed again with the new name (MapLabelText.Invalidate).
    /// Changed only from script effects, which run in commands and the daily tick: deterministic.
    /// </summary>
    public static class Hoi4Cosmetic
    {
        const string File_ = "common/hoi4_cosmetic.json5";

        sealed class Tag
        {
            public string Name, Def, Adj;
            public readonly string[] Names = new string[4], Defs = new string[4], Adjs = new string[4];
            public UnityEngine.Color32? Color;
        }

        static readonly Dictionary<string, Tag> tags = new Dictionary<string, Tag>();
        static readonly Dictionary<ushort, string> current = new Dictionary<ushort, string>();
        // a subject's names by overlord and autonomy level: MAN_JAP_fascism_autonomy_wtt_imperial_protectorate (_DEF, _ADJ)
        static readonly Dictionary<string, string> subjectNames = new Dictionary<string, string>();
        static readonly Dictionary<ushort, UnityEngine.Color32> ownColor = new Dictionary<ushort, UnityEngine.Color32>();
        static GameState gameState;

        /// <summary>Counts changes, for UI that caches names or flags.</summary>
        public static int Version { get; private set; }

        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.SubsystemRegistration)]
        static void Reset()
        {
            tags.Clear();
            subjectNames.Clear();
            current.Clear();
            ownColor.Clear();
            relabel.Clear();
            gameState = null;
            Version = 0;
        }

        /// <summary>Load the cosmetic tags and put on the start's. From Hoi4Politics.Initialize.</summary>
        public static void Initialize(GameState state)
        {
            if (state == null || state == gameState) return;
            Reset();
            gameState = state;
            string path = DataFileResolver.IsInitialized ? DataFileResolver.Resolve(File_) : null;
            if (path == null || !File.Exists(path))
            {
                ArchonLogger.LogWarning($"Hoi4Cosmetic: no {File_} (run Tools/hoi4_convert.py); no cosmetic tags", "game_economy");
                return;
            }
            var root = Json5Loader.LoadJson5File(path);
            var ideologies = Hoi4Politics.Ideologies;
            if (root["tags"] is JObject all)
                foreach (var p in all.Properties())
                {
                    if (!(p.Value is JObject o)) continue;
                    var t = new Tag();
                    if (o["names"] is JObject nm)
                    {
                        t.Name = (string)nm[""];
                        t.Def = (string)nm["def"];
                        t.Adj = (string)nm["adj"];
                        for (int i = 0; i < ideologies.Length && i < 4; i++)
                        {
                            t.Names[i] = (string)nm[ideologies[i]];
                            t.Defs[i] = (string)nm[ideologies[i] + "_def"];
                            t.Adjs[i] = (string)nm[ideologies[i] + "_adj"];
                        }
                    }
                    if (o["color"] is JArray rgb && rgb.Count >= 3)
                        t.Color = new UnityEngine.Color32((byte)(int)rgb[0], (byte)(int)rgb[1], (byte)(int)rgb[2], 255);
                    tags[p.Name] = t;
                }
            if (root["subjects"] is JObject subs)
                foreach (var p in subs.Properties())
                    if (p.Value.Type == JTokenType.String) subjectNames[p.Name] = (string)p.Value;
            // countries whose start cosmetic tag recoloured them: their own colour, for when they drop it
            if (root["base_colors"] is JObject bases)
                foreach (var p in bases.Properties())
                {
                    ushort id = Id(p.Name);
                    if (id != 0 && p.Value is JArray rgb && rgb.Count >= 3)
                        ownColor[id] = new UnityEngine.Color32((byte)(int)rgb[0], (byte)(int)rgb[1], (byte)(int)rgb[2], 255);
                }
            // the start's (the engine's country colour already is the cosmetic one)
            if (root["start"] is JObject start)
                foreach (var p in start.Properties())
                {
                    ushort id = Id(p.Name);
                    if (id != 0) current[id] = (string)p.Value;
                }
            ArchonLogger.Log($"Hoi4Cosmetic: {tags.Count} cosmetic tags, {current.Count} worn at the start", "game_economy");
            // subjects made before the names loaded (Hoi4Diplomacy may start first): their labels are placed again
            foreach (var kv in current) global::Map.Rendering.Labels.MapLabelText.Invalidate(kv.Key);
            foreach (ushort c in Hoi4.Diplomacy.Hoi4Diplomacy.AllSubjects) global::Map.Rendering.Labels.MapLabelText.Invalidate(c);
        }

        static ushort Id(string tag) => gameState != null && gameState.Countries.HasTag(tag) ? gameState.Countries.GetCountryIdFromTag(tag) : (ushort)0;

        /// <summary>The cosmetic tag a country wears (null: none).</summary>
        public static string Of(ushort country) => current.TryGetValue(country, out var c) ? c : null;

        public static bool Has(ushort country, string cosmetic) => cosmetic != null && Of(country) == cosmetic;

        /// <summary>set_cosmetic_tag: the country is named, flagged and coloured by it.</summary>
        public static void Set(ushort country, string cosmetic)
        {
            if (gameState == null || country == 0 || string.IsNullOrEmpty(cosmetic) || Of(country) == cosmetic) return;
            current[country] = cosmetic;
            Applied(country, $"wears {cosmetic}");
        }

        /// <summary>drop_cosmetic_tag: back to its own name, flag and colour.</summary>
        public static void Drop(ushort country)
        {
            if (gameState == null || !current.Remove(country)) return;
            Applied(country, "drops its cosmetic tag");
        }

        static void Applied(ushort country, string what)
        {
            var countries = gameState.Countries;
            if (!ownColor.ContainsKey(country)) ownColor[country] = countries.GetCountryColor(country);
            string cos = Of(country);
            var colour = cos != null && tags.TryGetValue(cos, out var t) && t.Color.HasValue ? t.Color.Value : ownColor[country];
            countries.SetCountryColor(country, colour);
            Version++;
            global::Map.Rendering.Labels.MapLabelText.Invalidate(country);
            Core.Recording.SessionRecorder.Note("politics", "cosmetic", country, 0, 0, 0,
                $"{countries.GetCountryTag(country)} {what}" + (cos != null ? $": {Name(country, null) ?? cos}" : ""));
        }

        static Tag TagOf(ushort country) => current.TryGetValue(country, out var c) && tags.TryGetValue(c, out var t) ? t : null;

        /// <summary>A subject's name under its overlord and autonomy level, as HOI4 looks it up before any other
        /// (COS_OVERLORD_ideology_autonomy, then TAG_OVERLORD_ideology_autonomy; SUFFIX "", "_DEF" or "_ADJ"):
        /// Japan's puppet MAN is Manchukuo, its own MAN_fascism (Qing China) once free. Null: none.</summary>
        static string SubjectName(ushort country, string ideology, string suffix)
        {
            if (subjectNames.Count == 0 || ideology == null || gameState == null) return null;
            var s = Hoi4.Diplomacy.Hoi4Diplomacy.SubjectOf(country);
            if (s == null || s.Autonomy == null) return null;
            string rest = "_" + gameState.Countries.GetCountryTag(s.Overlord) + "_" + ideology + "_" + s.Autonomy + suffix;
            string cos = Of(country);
            if (cos != null && subjectNames.TryGetValue(cos + rest, out string n)) return n;
            return subjectNames.TryGetValue(gameState.Countries.GetCountryTag(country) + rest, out n) ? n : null;
        }

        /// <summary>A subject's overlord or autonomy level changed (Hoi4Diplomacy): its name may have.</summary>
        public static void SubjectChanged(ushort country)
        {
            Version++;
            global::Map.Rendering.Labels.MapLabelText.Invalidate(country);
        }

        /// <summary>The name HOI4 gives the country before its own: a subject's (SubjectName), else its cosmetic
        /// tag's under an ideology (its plain name without one); null when neither has one (the country's own then).</summary>
        public static string Name(ushort country, string ideology)
        {
            string sub = SubjectName(country, ideology, "");
            if (sub != null) return sub;
            var t = TagOf(country);
            if (t == null) return null;
            int i = Hoi4Politics.Index(ideology);
            return (i >= 0 && i < 4 ? t.Names[i] : null) ?? t.Name;
        }

        public static string Def(ushort country, string ideology)
        {
            string sub = SubjectName(country, ideology, "_DEF") ?? SubjectName(country, ideology, "");
            if (sub != null) return sub;
            var t = TagOf(country);
            if (t == null) return null;
            int i = Hoi4Politics.Index(ideology);
            return (i >= 0 && i < 4 ? t.Defs[i] : null) ?? t.Def ?? Name(country, ideology);
        }

        public static string Adj(ushort country, string ideology)
        {
            string sub = SubjectName(country, ideology, "_ADJ");
            if (sub != null) return sub;
            var t = TagOf(country);
            if (t == null) return null;
            int i = Hoi4Politics.Index(ideology);
            return (i >= 0 && i < 4 ? t.Adjs[i] : null) ?? t.Adj;
        }

        // ---- save and load (Docs/save-load.md) ------------------------------------------------------------
        // Section "cosmetic": the cosmetic tag each country wears, and the own colours kept for dropping one (the
        // engine saves the country colour in force). A save without it: none worn.

        static readonly HashSet<ushort> relabel = new HashSet<ushort>();   // changed by the load: labels placed again

        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.AfterSceneLoad)]
        static void RegisterSave()
        {
            if (!Hoi4.Hoi4Scenes.Active) return;
            Hoi4.SaveLoad.Hoi4Saves.Register("cosmetic", 1, Save, Load, missing: () =>
            {
                foreach (ushort c in current.Keys) relabel.Add(c);
                current.Clear();
            });
        }

        static void Save(BinaryWriter w)
        {
            Hoi4.SaveLoad.Hoi4SaveIO.WriteMap(w, current, Hoi4.SaveLoad.Hoi4SaveIO.U16, Hoi4.SaveLoad.Hoi4SaveIO.Str);
            Hoi4.SaveLoad.Hoi4SaveIO.WriteMap(w, ownColor, Hoi4.SaveLoad.Hoi4SaveIO.U16,
                (wr, c) => { wr.Write(c.r); wr.Write(c.g); wr.Write(c.b); wr.Write(c.a); });
        }

        static void Load(BinaryReader r, int version)
        {
            var before = new Dictionary<ushort, string>(current);
            Hoi4.SaveLoad.Hoi4SaveIO.ReadMap(r, current, Hoi4.SaveLoad.Hoi4SaveIO.ReadU16, Hoi4.SaveLoad.Hoi4SaveIO.ReadStr);
            Hoi4.SaveLoad.Hoi4SaveIO.ReadMap(r, ownColor, Hoi4.SaveLoad.Hoi4SaveIO.ReadU16,
                rd => new UnityEngine.Color32(rd.ReadByte(), rd.ReadByte(), rd.ReadByte(), rd.ReadByte()));
            // a tag the data lacks is still worn (as set_cosmetic_tag allows): has_cosmetic_tag sees it, names fall back
            foreach (var kv in before) if (Of(kv.Key) != kv.Value) relabel.Add(kv.Key);
            foreach (var kv in current) if (!before.ContainsKey(kv.Key)) relabel.Add(kv.Key);
        }

        /// <summary>After every section has loaded (Hoi4Modifiers.AfterLoad): names and flags may have changed, so
        /// the UI's caches see a new Version and the changed countries' labels are placed again.</summary>
        internal static void AfterLoad()
        {
            Version++;
            foreach (ushort c in relabel) global::Map.Rendering.Labels.MapLabelText.Invalidate(c);
            relabel.Clear();
        }

        /// <summary>A cosmetic tag's name for an effect text ("British Raj"); the key without names.</summary>
        public static string DisplayName(string cosmetic, string ideology)
        {
            if (cosmetic == null || !tags.TryGetValue(cosmetic, out var t)) return cosmetic;
            int i = Hoi4Politics.Index(ideology);
            return (i >= 0 && i < 4 ? t.Names[i] : null) ?? t.Name ?? cosmetic;
        }
    }
}
