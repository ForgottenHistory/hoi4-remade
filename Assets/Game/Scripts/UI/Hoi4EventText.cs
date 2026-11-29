using System.Collections.Generic;
using Core;
using Core.Loaders;
using Core.Modding;
using Newtonsoft.Json.Linq;

namespace Hoi4.UI
{
    /// <summary>
    /// GAME: the texts events show (common/hoi4_event_texts.json5, written by the converter from the localisation):
    /// titles, descriptions and option names by key, with HOI4's markup. A text that differs by ideology is kept per
    /// ideology (the event's country's ruling one is shown); the converter's tokens for the event's country
    /// ({ROOT_NAME}, {ROOT_DEF}, {ROOT_ADJ}, {ROOT_PLAIN}) and its sender ({FROM_...}) are filled here.
    /// </summary>
    public static class Hoi4EventText
    {
        const string File = "common/hoi4_event_texts.json5";
        static Dictionary<string, JToken> texts;

        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.SubsystemRegistration)]
        static void Reset() => texts = null;

        static void Load()
        {
            if (texts != null || !DataFileResolver.IsInitialized) return;
            texts = new Dictionary<string, JToken>();
            string path = DataFileResolver.Resolve(File);
            if (!System.IO.File.Exists(path))
            {
                ArchonLogger.LogWarning($"Hoi4EventText: no {File} (run Tools/hoi4_convert.py); events show their keys", "game_ui");
                return;
            }
            if (Json5Loader.LoadJson5File(path)["texts"] is JObject t)
                foreach (var p in t.Properties()) texts[p.Name] = p.Value;
        }

        /// <summary>The text of a key for an event of the country sent by from, with HOI4's markup (pass it to
        /// Hoi4Text.Rich); the key itself when there is none.</summary>
        public static string Get(string key, ushort country, ushort from)
        {
            Load();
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
