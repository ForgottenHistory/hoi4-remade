using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using Core.SaveLoad;
using UnityEngine;

namespace Hoi4.SaveLoad
{
    /// <summary>
    /// GAME: HOI4's saves on top of the engine's SaveManager (Docs/save-load.md). Saves are `.hoi4` files; the header
    /// carries the player's tag and the game date for the lists. Each game system adds its state as a named section
    /// (Register: name, version, save, load); a section's load replaces everything the system holds. After every
    /// section has loaded, Loaded fires so systems drop their derived caches and rebuild them, and the game stays
    /// paused. Save and Load are called from the escape menu's windows, outside a tick.
    /// </summary>
    public static class Hoi4Saves
    {
        public const string Extension = "hoi4";

        sealed class Pending { public string Name; public int Version; public Action<BinaryWriter> Save; public Action<BinaryReader, int> Load; public Action Missing; }

        static readonly List<Pending> pending = new List<Pending>();
        static SaveManager manager;

        /// <summary>After a load: every section has been read; drop and rebuild derived state, refresh views.</summary>
        public static event Action Loaded;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void Reset() { pending.Clear(); manager = null; Loaded = null; }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Spawn()
        {
            if (!Hoi4.Hoi4Scenes.Active) return;
            var go = new GameObject("Hoi4Saves");
            UnityEngine.Object.DontDestroyOnLoad(go);
            go.AddComponent<Hook>();
        }

        /// <summary>A system's section: save writes its authoritative state, load (reader, version written with)
        /// replaces what the system holds. Register at any time; registering the name again replaces it.
        /// missing: called instead of load when a save has no such section (older than the system), so the system
        /// can reset rather than keep the state of the game before.</summary>
        public static void Register(string name, int version, Action<BinaryWriter> save, Action<BinaryReader, int> load, Action missing = null)
        {
            pending.RemoveAll(p => p.Name == name);
            pending.Add(new Pending { Name = name, Version = version, Save = save, Load = load, Missing = missing });
            manager?.RegisterSection(name, version, save, load);
        }

        /// <summary>The engine's save manager once the game is set up (null before).</summary>
        public static SaveManager Manager => manager;

        public static bool Ready => manager != null;

        /// <summary>HOI4's default file name: TAG_YYYY_MM_DD_HH (the game date).</summary>
        public static string DefaultName()
        {
            var gs = Engine.ArchonEngine.Instance?.GameState;
            var t = gs?.Time;
            string tag = PlayerTag() ?? "SAVE";
            if (t == null) return tag;
            return $"{tag}_{t.CurrentYear:D4}_{t.CurrentMonth:D2}_{t.CurrentDay:D2}_{t.CurrentHour:D2}";
        }

        public static string PlayerTag()
        {
            var p = StarterKit.Initializer.Instance?.PlayerState;
            var gs = Engine.ArchonEngine.Instance?.GameState;
            if (p == null || !p.HasPlayerCountry || gs?.Countries == null) return null;
            return gs.Countries.GetCountryTag(p.PlayerCountryId);
        }

        /// <summary>The saves, newest first: name, header (null for a file it can't read).</summary>
        public static List<(string name, SaveMetadata? meta)> List()
        {
            var list = new List<(string, SaveMetadata?)>();
            if (manager == null) return list;
            list.AddRange(manager.GetSaveFileMetadata());
            list.Sort((a, b) => (b.Item2?.saveDateTicks ?? 0).CompareTo(a.Item2?.saveDateTicks ?? 0));
            return list;
        }

        /// <summary>A file name the file system takes: the characters it refuses become _.</summary>
        public static string CleanName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return null;
            name = name.Trim();
            foreach (char c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
            return name;
        }

        public static bool Save(string name)
        {
            name = CleanName(name);
            if (manager == null || name == null) return false;
            return manager.SaveGame(name);
        }

        public static bool Load(string name)
        {
            if (manager == null || string.IsNullOrEmpty(name)) return false;
            var time = Engine.ArchonEngine.Instance?.GameState?.Time;
            if (time != null && !time.IsPaused) time.PauseTime(); // nothing ticks while the state is replaced
            return manager.LoadGame(name);
        }

        public static bool Delete(string name) => manager != null && manager.DeleteSave(name);

        /// <summary>Waits for the engine and the StarterKit set-up (which sets the post-load hook), then wires the
        /// save manager: extension, header tag, sections, the post-load call.</summary>
        sealed class Hook : MonoBehaviour
        {
            IEnumerator Start()
            {
                while (Engine.ArchonEngine.Instance == null || Engine.ArchonEngine.Instance.SaveManager == null
                       || StarterKit.Initializer.Instance == null || !StarterKit.Initializer.Instance.IsInitialized)
                    yield return null;
                var sm = Engine.ArchonEngine.Instance.SaveManager;
                sm.saveFileExtension = Extension;
                sm.OnPlayerTag = PlayerTag;
                sm.OnPostLoadFinalize += AfterLoad; // after the StarterKit's own (pause, map refresh)
                foreach (var p in pending) sm.RegisterSection(p.Name, p.Version, p.Save, p.Load);
                sm.OnSectionMissing += name => { foreach (var p in pending) if (p.Name == name) p.Missing?.Invoke(); };
                manager = sm;
            }

            void OnDestroy()
            {
                if (manager != null) manager.OnPostLoadFinalize -= AfterLoad;
            }
        }

        static void AfterLoad()
        {
            try { Loaded?.Invoke(); }
            catch (Exception e) { ArchonLogger.LogError($"Hoi4Saves: after load: {e}", "game_saveload"); }
        }
    }
}
