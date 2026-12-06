using System.Collections.Generic;
using Core;
using Core.Loaders;
using Core.Modding;
using Newtonsoft.Json.Linq;
using Hoi4.Scripts;
using Scripting;
using FP = Core.Data.FixedPoint64;

namespace Hoi4.Units
{
    /// <summary>A land commander: a field marshal (leads an army group) or a general (leads an army).</summary>
    public sealed class Hoi4Commander
    {
        public string Id, Name;
        public bool FieldMarshal;
        // Skill level and specialised skills as they are now: the history's, plus what the traits add (Brilliant
        // Strategist +1 attack and planning: HOI4 shows Gerd von Rundstedt's 4/3/4/2 as 5/3/5/2), plus level-ups
        // (Hoi4CommanderEffects). Game state: they change in play
        public int Skill, Attack, Defense, Planning, Logistics;
        public FP Experience;                       // towards the next skill level (Hoi4LeaderTraits.LevelCost)
        public string[] Traits;
        public bool HasPortrait;
        public string AdvisorSlot, AdvisorLedger;   // their advisor role ("theorist", "army"), null: none
        public bool HasVisible;                     // the role has a visible trigger (Hoi4Commanders.Visible)

        /// <summary>The portrait under the data directory: the commander's own, else HOI4's unknown leader.</summary>
        public string Portrait => HasPortrait ? $"gfx/leaders/army/{Id}.png"
            : FieldMarshal ? "gfx/leaders/army/unknown_marshal.png" : "gfx/leaders/army/unknown.png";
    }

    /// <summary>
    /// GAME: each country's land commanders at the 1936 start (common/hoi4_commanders.json5, written by the
    /// converter from the characters its history recruits), with their traits' skill bonuses added
    /// (Hoi4LeaderTraits). Who leads what, and who was promoted, is the armies' business (Hoi4Armies: an army's
    /// general, an army group's field marshal, IsFieldMarshal); what they do and how they gain experience and
    /// levels is Hoi4CommanderEffects.
    /// </summary>
    public static class Hoi4Commanders
    {
        const string File = "common/hoi4_commanders.json5";
        static Dictionary<string, List<Hoi4Commander>> byTag;
        static readonly List<Hoi4Commander> None = new List<Hoi4Commander>();

        const string ScriptFile = "common/hoi4_commanders.lua";
        static Dictionary<string, ScriptFunctionRef> visible;   // "TAG:id": the role's visible trigger

        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.SubsystemRegistration)]
        static void Reset() { byTag = null; visible = null; }

        /// <summary>Whether the commander is there for the country: their role's visible trigger (HOI4's gate on some
        /// characters, e.g. August von Mackensen only while Germany is neutral). True while the scripts aren't loaded.</summary>
        public static bool Visible(ushort country, Hoi4Commander c)
        {
            if (c == null) return true;
            // a character retired, killed or gone to another country (Hoi4Characters) is not there
            int ch = Hoi4.Characters.Hoi4Characters.Find(c.Id);
            if (ch != 0 && (!Hoi4.Characters.Hoi4Characters.System.IsAlive(ch) || Hoi4.Characters.Hoi4Characters.CountryOf(ch) != country))
                return false;
            if (!c.HasVisible) return true;
            LoadScripts();
            if (visible == null) return true;
            var gs = Engine.ArchonEngine.Instance?.GameState;
            string tag = gs?.Countries.GetCountryTag(country);
            return !visible.TryGetValue(tag + ":" + c.Id, out var fn) || Hoi4Script.Test(fn, country);
        }

        static void LoadScripts()
        {
            if (visible != null || Hoi4.Events.Hoi4Events.Instance == null || !Hoi4.Events.Hoi4Events.Instance.IsReady) return;
            visible = new Dictionary<string, ScriptFunctionRef>();
            string path = DataFileResolver.Resolve(ScriptFile);
            if (!System.IO.File.Exists(path))
            {
                ArchonLogger.LogWarning($"Hoi4Commanders: no {ScriptFile} (run Tools/hoi4_convert.py), every commander shown", "game_units");
                return;
            }
            var engine = Hoi4Script.Engine;
            engine.SetFunction("commander", (ref ScriptCall call) =>
            {
                var t = call.Table(0);
                visible[t.String("tag") + ":" + t.String("id")] = t.Function("visible");
            });
            engine.RunFile(path);
        }

        /// <summary>The country's commanders (by tag), in its history's order.</summary>
        public static IReadOnlyList<Hoi4Commander> Of(string tag)
        {
            Load();
            return tag != null && byTag != null && byTag.TryGetValue(tag, out var list) ? list : None;
        }

        public static IReadOnlyList<Hoi4Commander> Of(ushort country)
        {
            var gs = Engine.ArchonEngine.Instance?.GameState;
            return gs == null || country == 0 ? None : Of(gs.Countries.GetCountryTag(country));
        }

        public static Hoi4Commander Get(ushort country, string id)
        {
            if (id == null) return null;
            foreach (var c in Of(country)) if (c.Id == id) return c;
            return null;
        }

        /// <summary>Every country's commanders, by tag (sorted): the save's (Hoi4CommanderEffects' section).</summary>
        internal static List<string> Tags()
        {
            Load();
            var tags = byTag != null ? new List<string>(byTag.Keys) : new List<string>();
            tags.Sort(System.StringComparer.Ordinal);
            return tags;
        }

        /// <summary>Back to the data's commanders (a load replaces what play changed: skills, experience, traits).</summary>
        internal static void Reload()
        {
            byTag = null;
            Load();
        }

        static void Load()
        {
            if (byTag != null || !DataFileResolver.IsInitialized) return;
            byTag = new Dictionary<string, List<Hoi4Commander>>();
            string path = DataFileResolver.Resolve(File);
            if (!System.IO.File.Exists(path))
            {
                ArchonLogger.LogWarning($"Hoi4Commanders: no {File} (run Tools/hoi4_convert.py), no commanders", "game_units");
                return;
            }
            foreach (var p in Json5Loader.LoadJson5File(path).Properties())
            {
                var list = new List<Hoi4Commander>();
                if (p.Value is JArray arr)
                    foreach (var t in arr)
                        list.Add(new Hoi4Commander
                        {
                            Id = (string)t["id"], Name = (string)t["name"], FieldMarshal = (string)t["rank"] == "field_marshal",
                            Skill = (int?)t["skill"] ?? 1, Attack = (int?)t["attack"] ?? 1, Defense = (int?)t["defense"] ?? 1,
                            Planning = (int?)t["planning"] ?? 1, Logistics = (int?)t["logistics"] ?? 1,
                            Traits = t["traits"]?.ToObject<string[]>() ?? System.Array.Empty<string>(),
                            HasPortrait = (bool?)t["portrait"] ?? false,
                            AdvisorSlot = (string)t["advisor"]?["slot"], AdvisorLedger = (string)t["advisor"]?["ledger"],
                            HasVisible = (bool?)t["visible"] ?? false,
                        });
                foreach (var c in list) // the traits' skill bonuses (attack_skill = 1...) on top of the history's
                    foreach (string id in c.Traits)
                    {
                        var t = Hoi4LeaderTraits.Get(id);
                        if (t == null) continue;
                        c.Attack += t.Attack; c.Defense += t.Defense; c.Planning += t.Planning; c.Logistics += t.Logistics;
                    }
                byTag[p.Name] = list;
            }
        }
    }
}
