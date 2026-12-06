using System.Collections.Generic;
using System.IO;
using Core;
using Core.Loaders;
using Core.Modding;
using Newtonsoft.Json.Linq;
using FP = Core.Data.FixedPoint64;

namespace Hoi4.Modifiers
{
    /// <summary>
    /// GAME: HOI4 party politics, per country: the ruling ideology and each ideology's popularity (a share; the
    /// four add up to 1), from the 1936 history (common/hoi4_politics.json5). A country the file lacks is fully
    /// non-aligned.
    /// - AddPopularity moves one ideology's share (add_popularity) and takes it from, or gives it to, the others
    ///   in proportion to their shares.
    /// - Drift: each day an ideology gains its [ideology]_drift (summed over the country's ideas, Hoi4Modifiers),
    ///   in percent points a day as HOI4 shows it ("daily fascism support +0.02%").
    /// - SetRuling changes the government (set_politics).
    /// - For the political screen: each ideology's name and colour, the country's party names, its leader under
    ///   each ideology (the ruling one's is the country's leader), the faction it starts in and its election dates.
    ///   They are shown, not simulated.
    /// - Not modelled: elections, coups and civil wars at high support, the ideologies' own rules and modifiers,
    ///   sub-ideologies, leaders' traits, factions.
    /// Part of the simulation: changes come from the daily tick and from script effects.
    /// </summary>
    public static class Hoi4Politics
    {
        const string PoliticsFile = "common/hoi4_politics.json5";
        public static readonly string[] Ideologies = { "democratic", "communism", "fascism", "neutrality" };
        const int Neutrality = 3;
        static readonly FP Hundred = FP.FromInt(100);

        sealed class Country
        {
            public int Ruling = Neutrality;
            public readonly FP[] Share = { FP.Zero, FP.Zero, FP.Zero, FP.One };
            public readonly string[] Party = new string[4];     // party names, by ideology
            public readonly string[] Leader = new string[4];    // the leader under each ideology (null: none known)
            public string Faction;                              // the faction it starts in (null: none)
            public string Name, Def, Adj;                       // the country's plain name, definite name, adjective
            public readonly string[] Names = new string[4];     // under each ideology (null: the plain one)
            public readonly string[] Defs = new string[4];
            public readonly string[] Adjs = new string[4];
            public bool Elections;                              // elections_allowed
            public int LastYear, LastMonth, LastDay, ElectionMonths;   // last_election, election_frequency (0: none set)
        }

        static readonly string[] names = { "Democratic", "Communist", "Fascist", "Non-Aligned" };
        // can_host_government_in_exile, can_collaborate (common/ideologies)
        static readonly bool[] hostsExiles = { true, false, false, false };
        static readonly bool[] collaborates = { false, true, true, false };
        static readonly UnityEngine.Color32[] colours =
        {
            new UnityEngine.Color32(0, 0, 255, 255), new UnityEngine.Color32(255, 0, 0, 255),
            new UnityEngine.Color32(150, 75, 0, 255), new UnityEngine.Color32(124, 124, 124, 255),
        };

        static readonly Dictionary<ushort, Country> countries = new Dictionary<ushort, Country>();
        static readonly Country None = new Country();
        static ushort[] driftIds;
        static GameState loadedFor;

        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.SubsystemRegistration)]
        static void Reset()
        {
            countries.Clear();
            relabel.Clear();
            driftIds = null;
            loadedFor = null;
        }

        public static bool IsReady => loadedFor != null;

        /// <summary>Load the start politics. From Hoi4Simulation once the countries exist.</summary>
        public static void Initialize(GameState gameState)
        {
            if (loadedFor == gameState || gameState == null || !DataFileResolver.IsInitialized) return;
            Reset();
            loadedFor = gameState;
            Hoi4Cosmetic.Initialize(gameState);   // cosmetic tags (British Raj): names and flags come from them first
            string path = DataFileResolver.Resolve(PoliticsFile);
            if (!File.Exists(path))
            {
                ArchonLogger.LogWarning($"Hoi4Politics: no {PoliticsFile} (run Tools/hoi4_convert.py); every country is non-aligned", "game_economy");
                return;
            }
            var root = Json5Loader.LoadJson5File(path);
            if (root["ideologies"] is JObject groups)
                for (int i = 0; i < Ideologies.Length; i++)
                {
                    if (!(groups[Ideologies[i]] is JObject g)) continue;
                    if (g["name"] != null) names[i] = (string)g["name"];
                    if (g["exiles"] != null) hostsExiles[i] = (bool)g["exiles"];
                    if (g["collaborate"] != null) collaborates[i] = (bool)g["collaborate"];
                    if (g["color"] is JArray rgb && rgb.Count >= 3)
                        colours[i] = new UnityEngine.Color32((byte)(int)rgb[0], (byte)(int)rgb[1], (byte)(int)rgb[2], 255);
                }
            foreach (var p in root.Properties())
            {
                if (p.Name == "ideologies") continue;
                ushort id = gameState.Countries.GetCountryIdFromTag(p.Name);
                if (id == 0 || !(p.Value is JObject o)) continue;
                var c = new Country { Ruling = System.Math.Max(0, Index((string)o["ruling"])) };
                if (o["popularity"] is JObject pop)
                    for (int i = 0; i < Ideologies.Length; i++)
                        c.Share[i] = pop[Ideologies[i]] != null ? FP.FromDouble((double)pop[Ideologies[i]]) : FP.Zero;
                for (int i = 0; i < Ideologies.Length; i++)
                {
                    c.Party[i] = (string)o["parties"]?[Ideologies[i]];
                    c.Leader[i] = (string)o["leaders"]?[Ideologies[i]];
                }
                c.Faction = (string)o["faction"];
                if (o["names"] is JObject nm)
                {
                    c.Name = (string)nm[""];
                    c.Def = (string)nm["def"];
                    c.Adj = (string)nm["adj"];
                    for (int i = 0; i < Ideologies.Length; i++)
                    {
                        c.Names[i] = (string)nm[Ideologies[i]];
                        c.Defs[i] = (string)nm[Ideologies[i] + "_def"];
                        c.Adjs[i] = (string)nm[Ideologies[i] + "_adj"];
                    }
                }
                if (o["elections"] is JObject e && e["last"] is JArray last && last.Count >= 3)
                {
                    c.Elections = e["allowed"] != null && (bool)e["allowed"];
                    c.LastYear = (int)last[0]; c.LastMonth = (int)last[1]; c.LastDay = (int)last[2];
                    c.ElectionMonths = e["frequency"] != null ? (int)e["frequency"] : 48;
                }
                countries[id] = c;
            }
            ArchonLogger.Log($"Hoi4Politics: {countries.Count} countries", "game_economy");
        }

        /// <summary>An ideology's index in Ideologies, -1 when it is none of them.</summary>
        public static int Index(string ideology) => ideology == null ? -1 : System.Array.IndexOf(Ideologies, ideology);

        static Country Of(ushort country) => countries.TryGetValue(country, out var c) ? c : None;

        /// <summary>The ruling ideology (neutrality for a country without politics).</summary>
        public static string Ruling(ushort country) => Ideologies[Of(country).Ruling];

        /// <summary>An ideology's popularity, 0..1 (0 for a name that is no ideology).</summary>
        public static FP Popularity(ushort country, string ideology)
        {
            int i = Index(ideology);
            return i < 0 ? FP.Zero : Of(country).Share[i];
        }

        /// <summary>An ideology's name as HOI4 shows it ("Fascist"); the key itself for one that is none of ours.</summary>
        public static string IdeologyName(string ideology)
        {
            int i = Index(ideology);
            return i < 0 ? ideology : names[i];
        }

        public static UnityEngine.Color32 IdeologyColor(int index) => colours[index];

        /// <summary>Whether a country of the ideology hosts governments in exile (can_host_government_in_exile):
        /// HOI4's democracies. The political screen shows Exiled Governments for them, Collaborations otherwise.</summary>
        public static bool HostsExiles(string ideology)
        {
            int i = Index(ideology);
            return i >= 0 && hostsExiles[i];
        }

        /// <summary>Whether a country of the ideology can set up collaboration governments (can_collaborate).</summary>
        public static bool Collaborates(string ideology)
        {
            int i = Index(ideology);
            return i >= 0 && collaborates[i];
        }

        /// <summary>The country's party of an ideology ("NSDAP"), else the ideology's name.</summary>
        public static string PartyName(ushort country, string ideology)
        {
            int i = Index(ideology);
            return i < 0 ? ideology : Of(country).Party[i] ?? names[i];
        }

        /// <summary>Rename the country's party of an ideology (script: set_party_name); false for an unknown ideology.</summary>
        public static bool SetPartyName(ushort country, string ideology, string name)
        {
            int i = Index(ideology);
            if (i < 0 || string.IsNullOrEmpty(name) || !countries.ContainsKey(country)) return false; // not the shared default
            Of(country).Party[i] = name;
            return true;
        }

        /// <summary>The country's leader: the one it has under the ruling ideology (null: none known).</summary>
        public static string Leader(ushort country)
        {
            int leader = Hoi4.Characters.Hoi4Characters.Leader(country);
            if (leader != 0) return Hoi4.Characters.Hoi4Characters.Name(leader);
            var c = Of(country);
            return c.Leader[c.Ruling];
        }

        /// <summary>The country's name under its ruling ideology ("Sultanate of Muscat and Oman"), else its plain
        /// name; null when the politics file lacks it.</summary>
        public static string CountryName(ushort country)
        {
            var c = Of(country);
            return Hoi4Cosmetic.Name(country, Ideologies[c.Ruling]) ?? c.Names[c.Ruling] ?? c.Name;
        }

        /// <summary>Fill a text's {ROOT_NAME}, {ROOT_PLAIN}, {ROOT_DEF} and {ROOT_ADJ} (the converter's tokens for
        /// HOI4's [ROOT.GetName]...) with the country's names under its ruling ideology.</summary>
        public static string FillCountry(string text, ushort country)
        {
            if (string.IsNullOrEmpty(text) || text.IndexOf("{ROOT_", System.StringComparison.Ordinal) < 0) return text;
            var c = Of(country);
            string ruling = Ideologies[c.Ruling];
            string plain = Hoi4Cosmetic.Name(country, null) ?? c.Name ?? "";   // a cosmetic tag's first (British Raj)
            return text.Replace("{ROOT_NAME}", Hoi4Cosmetic.Name(country, ruling) ?? c.Names[c.Ruling] ?? plain)
                       .Replace("{ROOT_PLAIN}", plain)
                       .Replace("{ROOT_DEF}", Hoi4Cosmetic.Def(country, ruling) ?? c.Defs[c.Ruling] ?? c.Def ?? plain)
                       .Replace("{ROOT_ADJ}", Hoi4Cosmetic.Adj(country, ruling) ?? c.Adjs[c.Ruling] ?? c.Adj ?? plain);
        }

        /// <summary>The name of the country's faction (null: none): Hoi4Diplomacy's, else the one it started in.</summary>
        public static string Faction(ushort country) =>
            Hoi4.Diplomacy.Hoi4Diplomacy.IsReady ? Hoi4.Diplomacy.Hoi4Diplomacy.FactionName(country) : Of(country).Faction;

        /// <summary>The next election on or after a date: last_election plus a whole number of election periods.
        /// False for a country without elections.</summary>
        public static bool NextElection(ushort country, int year, int month, int day, out int electionYear, out int electionMonth, out int electionDay)
        {
            var c = Of(country);
            electionYear = electionMonth = electionDay = 0;
            if (!c.Elections || c.ElectionMonths <= 0) return false;
            int months = c.LastYear * 12 + c.LastMonth - 1;                         // of the last election
            int now = year * 12 + month - 1;
            while (months < now || (months == now && c.LastDay < day)) months += c.ElectionMonths;
            electionYear = months / 12; electionMonth = months % 12 + 1; electionDay = c.LastDay;
            return true;
        }

        /// <summary>Daily, from Hoi4Simulation: a country that holds elections and whose election day it is holds
        /// one: HOI4's on_new_term_election runs for it (its events decide what changes: Spain's 1936 election,
        /// lar_spain.1), and the next is a period later.</summary>
        /// <summary>Whether the country holds elections (has_elections).</summary>
        public static bool HasElections(ushort country) => countries.TryGetValue(country, out var c) && c.Elections;

        public static void HoldElections(int year, int month, int day)
        {
            List<ushort> holding = null;
            foreach (var kv in countries)
            {
                var c = kv.Value;
                if (!c.Elections || c.ElectionMonths <= 0) continue;
                if (!NextElection(kv.Key, year, month, day, out int y, out int m, out int d) || y != year || m != month || d != day) continue;
                c.LastYear = year; c.LastMonth = month; c.LastDay = day;
                (holding ??= new List<ushort>()).Add(kv.Key);
            }
            if (holding == null) return;
            holding.Sort();
            foreach (ushort country in holding)
            {
                Core.Recording.SessionRecorder.Note("politics", "election", country, 0, 0, 0, $"{year}-{month:00}-{day:00}");
                Hoi4.Events.Hoi4OnActions.Queue("on_new_term_election", country, country);
            }
        }

        public static void SetRuling(ushort country, string ideology)
        {
            int i = Index(ideology);
            if (i < 0 || country == 0) return;
            var c = Mutable(country);
            if (c.Ruling == i) return;
            c.Ruling = i;
            Core.Recording.SessionRecorder.Note("politics", "government", country, 0, 0, 0, ideology);
            Hoi4.Characters.Hoi4Characters.RulingChanged(country);    // the new party's leader takes over
            // on_actions: ROOT (and FROM, which HOI4's scripts read as the same country) the country
            Hoi4.Events.Hoi4OnActions.Queue("on_government_change", country, country);
            Hoi4.Events.Hoi4OnActions.Queue("on_ruling_party_change", country, country);
        }

        /// <summary>Move an ideology's popularity by amount (a share: 0.1 = ten points), within 0..1. The others
        /// give or take the difference in proportion to their shares (evenly when they have none).</summary>
        public static void AddPopularity(ushort country, string ideology, FP amount)
        {
            int i = Index(ideology);
            if (i < 0 || country == 0 || amount == FP.Zero) return;
            var c = Mutable(country);
            FP now = FP.Clamp(c.Share[i] + amount, FP.Zero, FP.One);
            FP others = FP.One - c.Share[i];            // what the other three hold now
            FP left = FP.One - now;                     // and what they will hold
            for (int k = 0; k < c.Share.Length; k++)
            {
                if (k == i) continue;
                c.Share[k] = others > FP.Zero ? c.Share[k] * left / others : left / FP.FromInt(c.Share.Length - 1);
            }
            c.Share[i] = now;
        }

        /// <summary>A civil war's new country (Hoi4CivilWars): the original's parties, leaders, names and popularity,
        /// ruled by the revolt's ideology (HOI4 names the side by its ideology: SPA_fascism "Nationalist Spain"). Its
        /// popularity of that ideology is at least POPULARITY. No elections. No on_actions: the civil war queues its
        /// own. Part of the simulation.</summary>
        public static void CloneCountry(ushort from, ushort to, string ideology, FP popularity)
        {
            if (from == to || to == 0) return;
            var src = Of(from);
            var c = new Country { Ruling = Index(ideology) < 0 ? src.Ruling : Index(ideology),
                                  Name = src.Name, Def = src.Def, Adj = src.Adj };
            for (int i = 0; i < 4; i++)
            {
                c.Share[i] = src.Share[i];
                c.Party[i] = src.Party[i];
                c.Leader[i] = src.Leader[i];
                c.Names[i] = src.Names[i];
                c.Defs[i] = src.Defs[i];
                c.Adjs[i] = src.Adjs[i];
            }
            countries[to] = c;
            if (c.Share[c.Ruling] < popularity) AddPopularity(to, Ideologies[c.Ruling], popularity - c.Share[c.Ruling]);
            Core.Recording.SessionRecorder.Note("politics", "government", to, 0, 0, from, Ideologies[c.Ruling] + " (civil war)");
        }

        /// <summary>set_popularities: each ideology's share (in any unit: they are normalised to 1; one not given: 0).</summary>
        public static void SetPopularities(ushort country, FP[] shares)
        {
            if (country == 0 || shares == null || shares.Length != Ideologies.Length) return;
            FP total = FP.Zero;
            foreach (var x in shares) total += FP.Max(FP.Zero, x);
            if (total <= FP.Zero) return;
            var c = Mutable(country);
            for (int i = 0; i < shares.Length; i++) c.Share[i] = FP.Max(FP.Zero, shares[i]) / total;
        }

        static Country Mutable(ushort country)
        {
            if (!countries.TryGetValue(country, out var c)) countries[country] = c = new Country();
            return c;
        }

        // ---- save and load (Docs/save-load.md) ------------------------------------------------------------
        // Section "politics": every country's record whole (ruling ideology, popularity, party names, party leaders'
        // names, the start faction, names, elections and the last one held): set_party_name, elections and civil
        // wars' new countries change parts the data file can't give back.

        static readonly HashSet<ushort> relabel = new HashSet<ushort>();   // renamed by the load: labels placed again

        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.AfterSceneLoad)]
        static void RegisterSave()
        {
            if (!Hoi4.Hoi4Scenes.Active) return;
            Hoi4.SaveLoad.Hoi4Saves.Register("politics", 1, Save, Load, missing: () =>
                ArchonLogger.LogWarning("Hoi4Politics: the save has no politics; the politics before the load are kept", "game_saveload"));
        }

        static void Save(BinaryWriter w)
        {
            var ids = new List<ushort>(countries.Keys);
            ids.Sort();
            w.Write(ids.Count);
            foreach (ushort id in ids)
            {
                var c = countries[id];
                w.Write(id);
                w.Write((byte)c.Ruling);
                for (int i = 0; i < 4; i++) Hoi4.SaveLoad.Hoi4SaveIO.WriteFP(w, c.Share[i]);
                for (int i = 0; i < 4; i++)
                {
                    Hoi4.SaveLoad.Hoi4SaveIO.WriteNullable(w, c.Party[i]);
                    Hoi4.SaveLoad.Hoi4SaveIO.WriteNullable(w, c.Leader[i]);
                    Hoi4.SaveLoad.Hoi4SaveIO.WriteNullable(w, c.Names[i]);
                    Hoi4.SaveLoad.Hoi4SaveIO.WriteNullable(w, c.Defs[i]);
                    Hoi4.SaveLoad.Hoi4SaveIO.WriteNullable(w, c.Adjs[i]);
                }
                Hoi4.SaveLoad.Hoi4SaveIO.WriteNullable(w, c.Faction);
                Hoi4.SaveLoad.Hoi4SaveIO.WriteNullable(w, c.Name);
                Hoi4.SaveLoad.Hoi4SaveIO.WriteNullable(w, c.Def);
                Hoi4.SaveLoad.Hoi4SaveIO.WriteNullable(w, c.Adj);
                w.Write(c.Elections);
                w.Write(c.LastYear); w.Write(c.LastMonth); w.Write(c.LastDay); w.Write(c.ElectionMonths);
            }
        }

        static void Load(BinaryReader r, int version)
        {
            var before = new Dictionary<ushort, string>();
            foreach (var kv in countries) before[kv.Key] = ShownName(kv.Value);
            countries.Clear();
            int n = r.ReadInt32();
            for (int k = 0; k < n; k++)
            {
                ushort id = r.ReadUInt16();
                var c = new Country { Ruling = r.ReadByte() };
                if (c.Ruling >= Ideologies.Length) c.Ruling = Neutrality;
                for (int i = 0; i < 4; i++) c.Share[i] = Hoi4.SaveLoad.Hoi4SaveIO.ReadFP(r);
                for (int i = 0; i < 4; i++)
                {
                    c.Party[i] = Hoi4.SaveLoad.Hoi4SaveIO.ReadNullable(r);
                    c.Leader[i] = Hoi4.SaveLoad.Hoi4SaveIO.ReadNullable(r);
                    c.Names[i] = Hoi4.SaveLoad.Hoi4SaveIO.ReadNullable(r);
                    c.Defs[i] = Hoi4.SaveLoad.Hoi4SaveIO.ReadNullable(r);
                    c.Adjs[i] = Hoi4.SaveLoad.Hoi4SaveIO.ReadNullable(r);
                }
                c.Faction = Hoi4.SaveLoad.Hoi4SaveIO.ReadNullable(r);
                c.Name = Hoi4.SaveLoad.Hoi4SaveIO.ReadNullable(r);
                c.Def = Hoi4.SaveLoad.Hoi4SaveIO.ReadNullable(r);
                c.Adj = Hoi4.SaveLoad.Hoi4SaveIO.ReadNullable(r);
                c.Elections = r.ReadBoolean();
                c.LastYear = r.ReadInt32(); c.LastMonth = r.ReadInt32(); c.LastDay = r.ReadInt32(); c.ElectionMonths = r.ReadInt32();
                countries[id] = c;
            }
            foreach (var kv in before)
                if (!countries.TryGetValue(kv.Key, out var c) || ShownName(c) != kv.Value) relabel.Add(kv.Key);
            foreach (var kv in countries)
                if (!before.ContainsKey(kv.Key)) relabel.Add(kv.Key);
        }

        static string ShownName(Country c) => c.Names[c.Ruling] ?? c.Name;

        /// <summary>After every section has loaded (Hoi4Modifiers.AfterLoad): the map labels of countries whose name
        /// changed with the load are placed again. Presentation only.</summary>
        internal static void AfterLoad()
        {
            foreach (ushort c in relabel) global::Map.Rendering.Labels.MapLabelText.Invalidate(c);
            relabel.Clear();
        }

        /// <summary>Daily, from Hoi4Simulation: each country's ideologies drift by their [ideology]_drift.</summary>
        public static void SimulateDay(IEnumerable<ushort> all)
        {
            if (!IsReady || !Hoi4Modifiers.IsReady) return;
            if (driftIds == null)
            {
                driftIds = new ushort[Ideologies.Length];
                for (int i = 0; i < Ideologies.Length; i++) driftIds[i] = Hoi4Modifiers.Id(Ideologies[i] + "_drift");
            }
            foreach (ushort country in all)
                for (int i = 0; i < Ideologies.Length; i++)
                {
                    FP drift = Hoi4Modifiers.Sum(country, driftIds[i]);
                    if (drift != FP.Zero) AddPopularity(country, Ideologies[i], drift / Hundred);
                }
        }
    }
}
