using System.Collections.Generic;
using System.IO;
using Core;
using Core.Loaders;
using Core.Modding;
using Newtonsoft.Json.Linq;

namespace Hoi4
{
    /// <summary>
    /// GAME: which HOI4 DLC count as owned, for has_dlc in scripts and AI weights. The remake follows HOI4 up to
    /// Expansion Pass 1; the converter leaves out what later DLC gate and writes their names to
    /// common/hoi4_dlc.json5 (master list: Tools/hoi4_dlc.py). Every DLC not named there is owned; without the file
    /// all are.
    /// </summary>
    public static class Hoi4Dlc
    {
        const string File_ = "common/hoi4_dlc.json5";
        static HashSet<string> missing;

        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.SubsystemRegistration)]
        static void Reset() => missing = null;

        public static bool Owned(string name)
        {
            if (missing == null) Load();
            return name == null || missing == null || !missing.Contains(name);
        }

        static void Load()
        {
            missing = new HashSet<string>();
            if (!DataFileResolver.IsInitialized) { missing = null; return; } // asked too early: all owned for now
            string path = DataFileResolver.Resolve(File_);
            if (!File.Exists(path)) return;
            if (Json5Loader.LoadJson5File(path)["missing"] is JArray list)
                foreach (var n in list) missing.Add((string)n);
            ArchonLogger.Log($"Hoi4Dlc: {missing.Count} DLC counted as not owned", "game_script");
        }
    }
}
