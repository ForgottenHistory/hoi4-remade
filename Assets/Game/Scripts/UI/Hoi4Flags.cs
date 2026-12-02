using System.Collections.Generic;
using Core.Modding;
using Hoi4.Modifiers;

namespace Hoi4.UI
{
    /// <summary>
    /// GAME: which flag picture a country shows: its ruling party's, like HOI4 (the Netherlands' red, white and blue
    /// under a democratic government, the orange Prince's flag under a non-aligned one). The converter writes, in
    /// each flag directory (topbar/flags, stateview/flags, counters/flags), TAG.png (the start's ruling party) and
    /// TAG_ideology.png for every ideology HOI4 has a flag of its own for; this picks TAG_ruling.png when there is one.
    /// Every place that draws a flag goes through Path, so they agree, and a change of government (set_politics)
    /// shows everywhere: callers that cache a flag key it by the path. A country wearing a cosmetic tag
    /// (Hoi4Cosmetic) shows that tag's flag: COS_ruling.png, else COS.png.
    /// </summary>
    public static class Hoi4Flags
    {
        static readonly Dictionary<string, bool> exists = new Dictionary<string, bool>();

        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.SubsystemRegistration)]
        static void Reset() => exists.Clear();

        /// <summary>The flag of a country (by tag) in a directory ending in '/'; null for no tag.</summary>
        public static string Path(string dir, string tag)
        {
            if (string.IsNullOrEmpty(tag)) return null;
            var gs = Engine.ArchonEngine.Instance?.GameState;
            if (gs != null && Hoi4Politics.IsReady)
            {
                ushort id = gs.Countries.GetCountryIdFromTag(tag);
                if (id != 0)
                {
                    // a cosmetic tag's flag first (RAJ_UK: the British Raj), its ruling party's, else its plain one
                    string cos = Hoi4Cosmetic.Of(id);
                    if (cos != null)
                    {
                        string worn = $"{dir}{cos}_{Hoi4Politics.Ruling(id)}.png";
                        if (Exists(worn)) return worn;
                        worn = $"{dir}{cos}.png";
                        if (Exists(worn)) return worn;
                    }
                    string own = $"{dir}{tag}_{Hoi4Politics.Ruling(id)}.png";
                    if (Exists(own)) return own;
                    // a civil war's revolter (D01) flies its original's flag of its ideology
                    ushort original = Hoi4.Diplomacy.Hoi4CivilWars.OriginalOf(id);
                    if (original != id)
                    {
                        string of = gs.Countries.GetCountryTag(original);
                        own = $"{dir}{of}_{Hoi4Politics.Ruling(id)}.png";
                        return Exists(own) ? own : $"{dir}{of}.png";
                    }
                }
            }
            return $"{dir}{tag}.png";
        }

        static bool Exists(string relative)
        {
            if (!exists.TryGetValue(relative, out bool yes))
                exists[relative] = yes = DataFileResolver.IsInitialized && System.IO.File.Exists(DataFileResolver.Resolve(relative));
            return yes;
        }
    }
}
