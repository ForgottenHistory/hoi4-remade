using System.Collections.Generic;
using System.IO;
using Core;
using Core.Modding;
using Hoi4.Scripts;
using Scripting;

namespace Hoi4.Events
{
    /// <summary>
    /// GAME: HOI4's on_actions (common/on_actions.lua, Tools/hoi4_on_actions.py): hooks that run effects and fire
    /// events when something happens. Each hook has entries (one per block in HOI4's files), each with an effect
    /// (function(c, from)), events fired every time and random_events (one picked by weight; "" fires nothing).
    /// - on_startup: once, on the first simulated day, for no country in particular (HOI4: "not run on a specific
    ///   country"; its effects name their countries).
    /// - on_daily, on_weekly, on_monthly and their _TAG forms: for every existing country (the _TAG one for that
    ///   country). Weekly runs on each country's own day of the week and monthly on its own day of the month
    ///   (1 + id % 28), so the Lua work is spread instead of all countries on one day.
    /// - Every other hook (on_declare_war, on_capitulation...) runs when a game system calls Fire. Which are wired
    ///   up is listed in Docs/germany-playable.md.
    /// Effects run in the simulation's day (Hoi4Script.RunEffect), seeded by the hook, the country and the day.
    /// </summary>
    public static class Hoi4OnActions
    {
        const string File = "common/on_actions.lua";

        sealed class Entry
        {
            public string Hook;
            public ScriptFunctionRef Effect;
            public string[] Events;
            public (int weight, string id)[] RandomEvents;
        }

        static Dictionary<string, List<Entry>> hooks;
        static bool startupDone;
        static readonly string[] Periods = { "on_daily", "on_weekly", "on_monthly" };
        // each tag's own periodic hooks (on_monthly_GER...), or null where it has none: looked up once per tag
        static readonly Dictionary<string, string[]> ownHooks = new Dictionary<string, string[]>();

        public static bool IsLoaded => hooks != null;

        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.SubsystemRegistration)]
        static void Reset() { hooks = null; startupDone = false; ownHooks.Clear(); }

        /// <summary>Read the hooks (during loading: Hoi4Decisions calls this after its own files). Needs the script
        /// world.</summary>
        public static void Load()
        {
            if (hooks != null || !Hoi4Script.IsReady || !DataFileResolver.IsInitialized) return;
            hooks = new Dictionary<string, List<Entry>>();
            string path = DataFileResolver.Resolve(File);
            if (!System.IO.File.Exists(path))
            {
                ArchonLogger.LogWarning($"Hoi4OnActions: no {File} (run Tools/hoi4_convert.py); no on_actions", "game_events");
                return;
            }
            var engine = Hoi4Script.Engine;
            int entries = 0;
            engine.SetFunction("on_action", (ref ScriptCall call) =>
            {
                string hook = call.String(0);
                var t = call.Table(1);
                if (hook == null || !t.IsValid) return;
                var e = new Entry { Hook = hook, Effect = t.Function("effect") };
                var events = t.Table("events");
                e.Events = new string[events.Length];
                for (int i = 1; i <= events.Length; i++) e.Events[i - 1] = events[i].String;
                var random = t.Table("random_events");
                e.RandomEvents = new (int, string)[random.Length];
                for (int i = 1; i <= random.Length; i++)
                {
                    var pick = random[i].Table;
                    e.RandomEvents[i - 1] = ((int)pick[1].Number(0), pick[2].String ?? "");
                }
                if (!hooks.TryGetValue(hook, out var list)) hooks[hook] = list = new List<Entry>();
                list.Add(e);
                entries++;
            });
            if (!engine.RunFile(path)) ArchonLogger.LogWarning($"Hoi4OnActions: {File} failed: {engine.LastError}", "game_events");
            ArchonLogger.Log($"Hoi4OnActions: {hooks.Count} hooks, {entries} entries", "game_events");
        }

        /// <summary>Run a hook for a country (0: none in particular) with its FROM: every entry's effect, events and
        /// random event. For the simulation only (a command or the daily tick): effects change game state.</summary>
        public static void Fire(string hook, ushort country, ushort from = 0)
        {
            if (hooks == null || hook == null || !hooks.TryGetValue(hook, out var list)) return;
            var events = Hoi4Events.Instance;
            ulong day = Engine.ArchonEngine.Instance != null ? Engine.ArchonEngine.Instance.GameState.Time.CurrentTick / 24 : 0;
            for (int i = 0; i < list.Count; i++)
            {
                var e = list[i];
                int seed = Seed(hook, i, day);
                if (e.Effect.IsValid) Hoi4Script.RunEffect(e.Effect, country, from, seed);
                if (events == null || country == 0) continue;
                foreach (string id in e.Events) if (!string.IsNullOrEmpty(id)) events.Fire(id, country, from, default);
                if (e.RandomEvents.Length == 0) continue;
                int total = 0;
                foreach (var (w, _) in e.RandomEvents) total += System.Math.Max(0, w);
                if (total <= 0) continue;
                int roll = Hoi4Script.Random((uint)(seed * 31 + country), total);
                foreach (var (w, id) in e.RandomEvents)
                {
                    roll -= System.Math.Max(0, w);
                    if (roll >= 0) continue;
                    if (id.Length > 0) events.Fire(id, country, from, default);
                    break;
                }
            }
        }

        static int Seed(string hook, int entry, ulong day)
        {
            unchecked
            {
                int h = 17;
                foreach (char ch in hook) h = h * 31 + ch;   // string.GetHashCode differs between runs
                return h * 7919 + entry * 104729 + (int)day;
            }
        }

        /// <summary>The day's hooks: on_startup on the first day, then each country's daily, weekly and monthly ones.</summary>
        public static void SimulateDay(int day)
        {
            if (hooks == null) Load();
            if (hooks == null) return;
            if (!startupDone)
            {
                startupDone = true;
                Fire("on_startup", 0);
            }
            var time = Engine.ArchonEngine.Instance.GameState.Time.GetCurrentGameTime();
            foreach (ushort c in Hoi4Script.ExistingCountries())
            {
                string tag = Hoi4Script.Country(c).Tag;
                if (!ownHooks.TryGetValue(tag, out var own))
                {
                    own = new string[Periods.Length];
                    for (int p = 0; p < Periods.Length; p++)
                        if (hooks.ContainsKey(Periods[p] + "_" + tag)) own[p] = Periods[p] + "_" + tag;
                    ownHooks[tag] = own;
                }
                Periodic(0, own, c);
                if ((day + c) % 7 == 0) Periodic(1, own, c);
                if (time.Day == 1 + c % 28) Periodic(2, own, c);
            }
        }

        static void Periodic(int period, string[] own, ushort country)
        {
            if (hooks.ContainsKey(Periods[period])) Fire(Periods[period], country);
            if (own[period] != null) Fire(own[period], country);
        }
    }
}
