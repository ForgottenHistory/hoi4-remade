using System.Collections.Generic;
using System.IO;
using Core;
using Core.Loaders;
using Core.Modding;
using Hoi4.Scripts;
using Newtonsoft.Json.Linq;
using Scripting;
using FP = Core.Data.FixedPoint64;

namespace Hoi4.Research
{
    /// <summary>
    /// GAME: HOI4's research sharing groups (common/technology_sharing; data common/hoi4_tech_sharing.json5, the
    /// available triggers common/tech_sharing.lua, both from the converter).
    /// - A country in a group researches a tech faster by the group's research_sharing_per_country_bonus for every
    ///   other member (that exists) knowing it, when the group covers the tech's categories (none listed: all) and
    ///   the group's available trigger holds for the country. Its groups' bonuses add up, to at most
    ///   NTechnology MAX_TECH_SHARING_BONUS (0.5). The bonus adds to the research speed like a research bonus.
    /// - Joining and leaving: add_to_tech_sharing_group / remove_from_tech_sharing_group (scripts), the history's
    ///   (the Commonwealth at the start). is_in_tech_sharing_group reads it.
    /// - Hoi4Research fixes a tech's bonus when it goes into a slot and books its finish day with it, so the bonus is
    ///   worked out again (Hoi4Research.RefreshSharing) when it can change: a member learns a tech, a country joins
    ///   or leaves, and on the first of each month (the available triggers: wars, governments).
    /// The members are saved (section "tech_sharing"); the bonus each slot took is in the research section.
    /// </summary>
    public static class Hoi4TechSharing
    {
        const string DataFile = "common/hoi4_tech_sharing.json5";
        const string LuaFile = "common/tech_sharing.lua";
        public static readonly FP MaxBonus = FP.FromFraction(1, 2);     // NTechnology MAX_TECH_SHARING_BONUS

        sealed class Group
        {
            public string Id, Name;
            public FP Bonus;
            public readonly HashSet<string> Categories = new HashSet<string>();
            public ScriptFunctionRef Available;
            public readonly List<ushort> Members = new List<ushort>();   // sorted by id
        }

        static Dictionary<string, Group> groups;
        static JObject start;
        static bool scriptsLoaded;

        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.SubsystemRegistration)]
        static void Reset()
        {
            groups = null;
            start = null;
            scriptsLoaded = false;
        }

        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Register()
        {
            if (!Hoi4.Hoi4Scenes.Active) return;
            Hoi4.SaveLoad.Hoi4Saves.Register("tech_sharing", 1, Save, Load,
                missing: () => ArchonLogger.LogWarning("Hoi4TechSharing: the save has no sharing groups; the members before it are kept", "game_research"));
        }

        // ---- saves: each group's members, groups by id ----

        static void Save(BinaryWriter w)
        {
            EnsureLoaded();
            var ids = new List<string>(groups.Keys);
            ids.Sort(System.StringComparer.Ordinal);
            int n = 0;
            foreach (string id in ids) if (groups[id].Members.Count > 0) n++;
            w.Write(n);
            foreach (string id in ids)
            {
                var g = groups[id];
                if (g.Members.Count == 0) continue;
                w.Write(id);
                w.Write(g.Members.Count);
                foreach (ushort m in g.Members) w.Write(m);   // sorted
            }
        }

        static void Load(BinaryReader r, int version)
        {
            EnsureLoaded();
            foreach (var g in groups.Values) g.Members.Clear();
            int n = r.ReadInt32();
            for (int i = 0; i < n; i++)
            {
                string id = r.ReadString();
                int m = r.ReadInt32();
                var members = new List<ushort>(m);
                for (int j = 0; j < m; j++) members.Add(r.ReadUInt16());
                if (!groups.TryGetValue(id, out var g))
                {
                    ArchonLogger.LogWarning($"Hoi4TechSharing: the save's group {id} is no longer a sharing group", "game_research");
                    continue;
                }
                members.Sort();
                g.Members.AddRange(members);
            }
        }

        static bool EnsureLoaded()
        {
            if (groups != null) return true;
            if (!DataFileResolver.IsInitialized) return false;
            groups = new Dictionary<string, Group>();
            string path = DataFileResolver.Resolve(DataFile);
            if (!File.Exists(path))
            {
                ArchonLogger.LogWarning($"Hoi4TechSharing: no {DataFile} (run Tools/hoi4_convert.py); no research sharing", "game_research");
                return true;
            }
            var doc = Json5Loader.LoadJson5File(path);
            if (doc["groups"] is JObject gs)
                foreach (var p in gs.Properties())
                {
                    var g = new Group { Id = p.Name, Name = (string)p.Value["name"] ?? p.Name, Bonus = FP.FromDouble((double?)p.Value["bonus"] ?? 0) };
                    if (p.Value["categories"] is JArray cats) foreach (var c in cats) g.Categories.Add((string)c);
                    groups[p.Name] = g;
                }
            start = doc["start"] as JObject;
            return true;
        }

        /// <summary>The available triggers, once the script engine runs.</summary>
        static void EnsureScripts()
        {
            if (scriptsLoaded || Hoi4Script.Engine == null || !EnsureLoaded()) return;
            scriptsLoaded = true;
            string path = DataFileResolver.Resolve(LuaFile);
            if (!File.Exists(path)) return;
            Hoi4Script.Engine.SetFunction("tech_sharing_group", (ref ScriptCall call) =>
            {
                var t = call.Table(1);
                if (call.String(0) is string id && groups.TryGetValue(id, out var g) && t.IsValid) g.Available = t.Function("available");
            });
            if (!Hoi4Script.Engine.RunFile(path)) ArchonLogger.LogWarning($"Hoi4TechSharing: {LuaFile} failed: {Hoi4Script.Engine.LastError}", "game_research");
        }

        /// <summary>The groups countries start in (history). From Hoi4Research's start.</summary>
        public static void Initialize(GameState gameState)
        {
            if (!EnsureLoaded()) return;
            foreach (var g in groups.Values) g.Members.Clear();
            if (start == null) return;
            foreach (var p in start.Properties())
            {
                ushort c = gameState.Countries.GetCountryIdFromTag(p.Name);
                if (c != 0 && p.Value is JArray list) foreach (var id in list) Join(c, (string)id);
            }
        }

        /// <summary>A group's name (Western European Research), its id when unknown.</summary>
        public static string Name(string group) =>
            group != null && EnsureLoaded() && groups.TryGetValue(group, out var g) ? g.Name : group;

        public static bool IsMember(ushort country, string group) =>
            group != null && EnsureLoaded() && groups.TryGetValue(group, out var g) && g.Members.Contains(country);

        /// <summary>Put a country in a group (add_to_tech_sharing_group). False when it was in it already or the
        /// group is unknown.</summary>
        public static bool Join(ushort country, string group)
        {
            if (country == 0 || group == null || !EnsureLoaded() || !groups.TryGetValue(group, out var g)) return false;
            int at = g.Members.BinarySearch(country);
            if (at >= 0) return false;
            g.Members.Insert(~at, country);
            Refresh(g);
            Core.Recording.SessionRecorder.Note("research", "sharing", country, 0, 0, 0, $"joins {group}");
            return true;
        }

        /// <summary>Take a country out of a group (remove_from_tech_sharing_group).</summary>
        public static bool Leave(ushort country, string group)
        {
            if (group == null || !EnsureLoaded() || !groups.TryGetValue(group, out var g) || !g.Members.Remove(country)) return false;
            Refresh(g);
            Hoi4Research.Instance?.RefreshSharing(country);   // no longer a member: not in Refresh(g)
            Core.Recording.SessionRecorder.Note("research", "sharing", country, 0, 0, 0, $"leaves {group}");
            return true;
        }

        static void Refresh(Group g)
        {
            var research = Hoi4Research.Instance;
            if (research == null || !research.IsReady) return;
            foreach (ushort m in g.Members) research.RefreshSharing(m);
        }

        /// <summary>A member learned a tech: the others researching it get more.</summary>
        public static void OnResearched(ushort country, int tech)
        {
            if (groups == null) return;
            var research = Hoi4Research.Instance;
            foreach (var g in groups.Values)
                if (g.Members.Contains(country))
                    foreach (ushort m in g.Members)
                        if (m != country && research.SlotOf(m, tech) >= 0) research.RefreshSharing(m);
        }

        /// <summary>The first of the month: the available triggers may have changed (a war, a government).</summary>
        public static void Monthly()
        {
            if (groups == null) return;
            var seen = new SortedSet<ushort>();
            foreach (var g in groups.Values) foreach (ushort m in g.Members) seen.Add(m);
            foreach (ushort m in seen) Hoi4Research.Instance.RefreshSharing(m);
        }

        /// <summary>The country's sharing bonus on a tech: each of its groups covering the tech whose available
        /// trigger holds gives its bonus per other existing member knowing the tech; at most MaxBonus.</summary>
        public static FP Bonus(ushort country, TechDef t)
        {
            if (groups == null || t == null) return FP.Zero;
            EnsureScripts();
            var research = Hoi4Research.Instance;
            FP sum = FP.Zero;
            foreach (var g in groups.Values)
            {
                if (g.Members.Count < 2 || g.Bonus <= FP.Zero || !g.Members.Contains(country) || !Covers(g, t)) continue;
                int knowing = 0;
                foreach (ushort m in g.Members)
                    if (m != country && Hoi4Script.Exists(m) && research.Known(m, t.Index)) knowing++;
                if (knowing == 0 || (g.Available.IsValid && !Hoi4Script.Test(g.Available, country))) continue;
                sum += g.Bonus * FP.FromInt(knowing);
            }
            return FP.Min(sum, MaxBonus);
        }

        static bool Covers(Group g, TechDef t)
        {
            if (g.Categories.Count == 0) return true;
            foreach (string c in t.Categories) if (g.Categories.Contains(c)) return true;
            return false;
        }
    }
}
