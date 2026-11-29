using System.Collections.Generic;
using System.IO;
using Core;
using Core.Loaders;
using Core.Modding;
using Newtonsoft.Json.Linq;

namespace Hoi4.Modifiers
{
    /// <summary>One slot of an idea category: a law's or a manufacturer's (an idea of that category fills it), or
    /// an advisor's (a character).</summary>
    public readonly struct IdeaSlot
    {
        public readonly string Slot;        // mobilization_laws, political_advisor
        public readonly bool Character;
        public IdeaSlot(string slot, bool character) { Slot = slot; Character = character; }
    }

    /// <summary>A category of the political screen with its slots in HOI4's order.</summary>
    public sealed class IdeaCategory
    {
        public string Id;       // government
        public string Name;     // Laws & Government
        public IdeaSlot[] Slots;
    }

    /// <summary>
    /// GAME: HOI4's idea categories (common/idea_tags, converted to common/hoi4_idea_categories.json5): the three the
    /// political screen lists with their slots, and which idea categories hold national spirits. An idea's category
    /// (Hoi4Modifiers.IdeaCategory) is the slot it fills. Loaded on first use; empty without the file.
    /// </summary>
    public static class Hoi4IdeaCategories
    {
        const string CategoriesFile = "common/hoi4_idea_categories.json5";

        static readonly List<IdeaCategory> categories = new List<IdeaCategory>();
        static readonly HashSet<string> spirits = new HashSet<string>();
        static bool loaded;

        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.SubsystemRegistration)]
        static void Reset()
        {
            categories.Clear();
            spirits.Clear();
            loaded = false;
        }

        /// <summary>The political screen's categories, in HOI4's order.</summary>
        public static IReadOnlyList<IdeaCategory> Categories { get { Load(); return categories; } }

        /// <summary>Whether ideas of this category are national spirits ("country").</summary>
        public static bool IsSpirit(string category) { Load(); return category != null && spirits.Contains(category); }

        static void Load()
        {
            if (loaded || !DataFileResolver.IsInitialized) return;
            loaded = true;
            string path = DataFileResolver.Resolve(CategoriesFile);
            if (!File.Exists(path))
            {
                ArchonLogger.LogWarning($"Hoi4IdeaCategories: no {CategoriesFile} (run Tools/hoi4_convert.py); the political screen has no slots", "game_economy");
                spirits.Add("country");
                return;
            }
            var root = Json5Loader.LoadJson5File(path);
            if (root["spirits"] is JArray s) foreach (var x in s) spirits.Add((string)x);
            if (!(root["categories"] is JArray list)) return;
            foreach (var c in list)
            {
                var slots = new List<IdeaSlot>();
                if (c["slots"] is JArray sl)
                    foreach (var x in sl) slots.Add(new IdeaSlot((string)x["slot"], x["character"] != null && (bool)x["character"]));
                categories.Add(new IdeaCategory { Id = (string)c["id"], Name = (string)c["name"] ?? (string)c["id"], Slots = slots.ToArray() });
            }
        }
    }
}
