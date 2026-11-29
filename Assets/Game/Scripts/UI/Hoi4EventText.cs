using System.Collections.Generic;
using Core;
using Core.Loaders;
using Core.Modding;
using Newtonsoft.Json.Linq;

namespace Hoi4.UI
{
    /// <summary>
    /// GAME: the texts scripted content shows, written by the converter from the localisation: events'
    /// (common/hoi4_event_texts.json5: titles, descriptions, option names) and decisions' (common/
    /// hoi4_decision_texts.json5: decision and category names and descriptions, custom cost texts), by key, with
    /// HOI4's markup. A text that differs by ideology is kept per ideology (the country's ruling one is shown); the
    /// converter's tokens for the country ({ROOT_NAME}, {ROOT_DEF}, {ROOT_ADJ}, {ROOT_PLAIN}) and for FROM ({FROM_...}:
    /// an event's sender, a decision's target) are filled here.
    /// </summary>
    public static class Hoi4EventText
    {
        const string EventsFile = "common/hoi4_event_texts.json5";
        const string DecisionsFile = "common/hoi4_decision_texts.json5";
        static readonly Dictionary<string, Dictionary<string, JToken>> files = new Dictionary<string, Dictionary<string, JToken>>();

        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.SubsystemRegistration)]
        static void Reset() => files.Clear();

        static Dictionary<string, JToken> Load(string file)
        {
            if (files.TryGetValue(file, out var texts)) return texts;
            if (!DataFileResolver.IsInitialized) return null;
            texts = new Dictionary<string, JToken>();
            files[file] = texts;
            string path = DataFileResolver.Resolve(file);
            if (!System.IO.File.Exists(path))
            {
                ArchonLogger.LogWarning($"Hoi4EventText: no {file} (run Tools/hoi4_convert.py); texts show their keys", "game_ui");
                return texts;
            }
            if (Json5Loader.LoadJson5File(path)["texts"] is JObject t)
                foreach (var p in t.Properties()) texts[p.Name] = p.Value;
            return texts;
        }

        /// <summary>An event's text by key, for the event's country sent by from, with HOI4's markup (pass it to
        /// Hoi4Text.Rich); the key itself when there is none.</summary>
        public static string Get(string key, ushort country, ushort from) => Fill(Load(EventsFile), key, country, from);

        /// <summary>A decision's or category's text by key, for the country and the decision's target (0: none);
        /// null when there is none.</summary>
        public static string Decision(string key, ushort country, ushort target)
        {
            var texts = Load(DecisionsFile);
            return key != null && texts != null && texts.ContainsKey(key) ? Fill(texts, key, country, target) : null;
        }

        static string Fill(Dictionary<string, JToken> texts, string key, ushort country, ushort from)
        {
            if (key == null) return "";
            if (texts == null || !texts.TryGetValue(key, out var v)) return key;
            string s = v is JObject per ? (string)per[Hoi4.Modifiers.Hoi4Politics.Ruling(country)] ?? (string)per.First?.First : (string)v;
            s = Hoi4.Modifiers.Hoi4Politics.FillCountry(s, country);
            if (s != null && s.IndexOf("{FROM_", System.StringComparison.Ordinal) >= 0)
                s = Hoi4.Modifiers.Hoi4Politics.FillCountry(s.Replace("{FROM_", "{ROOT_"), from);
            return s ?? key;
        }
    }
}
