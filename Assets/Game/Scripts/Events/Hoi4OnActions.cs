using System.Collections.Generic;
using System.IO;
using Core;
using Core.Modding;
using Hoi4.SaveLoad;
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
    /// - Every other hook (on_declare_war, on_capitulation...) is queued by the game system where it happens
    ///   (Queue) and runs at the next simulation hour (FlushQueued), in the order queued: an effect that declares a
    ///   war or moves a border then never runs inside the diplomacy or peace code that is still changing things.
    ///   Hooks queued before the game's first day (history setting up) are dropped. Which hooks are wired up is
    ///   listed in Docs/germany-playable.md.
    /// Effects run in the simulation's day (Hoi4Script.RunEffect), seeded by the hook, the country and the day.
    /// Saved as the section "on_actions": whether on_startup ran, how many of the history's start effects ran, and
    /// the hooks queued for the next hour.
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
        static readonly List<(string hook, ushort root, ushort from, object fromFrom)> queued = new List<(string, ushort, ushort, object)>();
        static bool flushing;
        static readonly string[] Periods = { "on_daily", "on_weekly", "on_monthly" };
        // each tag's own periodic hooks (on_monthly_GER...), or null where it has none: looked up once per tag
        static readonly Dictionary<string, string[]> ownHooks = new Dictionary<string, string[]>();

        public static bool IsLoaded => hooks != null;

        // the history's effects that no data file carries (start_effect: create_dynamic_country, state variables...),
        // in the files' order, before on_startup; the first startEffectsRun of them have run (the list is kept, so a
        // save from before the first day, loaded later, still runs them)
        static readonly List<(string tag, ScriptFunctionRef effect)> startEffects = new List<(string, ScriptFunctionRef)>();
        static int startEffectsRun;

        /// <summary>A country's history effect for the 1936 start (start_effect in the decisions' categories file).</summary>
        public static void AddStartEffect(string tag, ScriptFunctionRef effect)
        {
            if (tag != null && effect.IsValid) startEffects.Add((tag, effect));
        }

        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.SubsystemRegistration)]
        static void Reset() { hooks = null; startupDone = false; ownHooks.Clear(); queued.Clear(); flushing = false; startEffects.Clear(); startEffectsRun = 0; }

        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Register()
        {
            if (!Hoi4.Hoi4Scenes.Active) return;
            Hoi4Saves.Register("on_actions", 1, Save, Load, missing: () =>
            {
                // a save from before on_actions were saved: its game had begun
                startupDone = true;
                startEffectsRun = startEffects.Count;
                queued.Clear();
                ArchonLogger.LogWarning("Hoi4OnActions: the save has no on_actions; on_startup counted as run, nothing queued", "game_events");
            });
        }

        // ---- saves ----

        static void Save(System.IO.BinaryWriter w)
        {
            w.Write(startupDone);
            w.Write(startEffectsRun);
            w.Write(queued.Count);
            foreach (var q in queued)       // in the order queued
            {
                w.Write(q.hook ?? "");
                w.Write(q.root);
                w.Write(q.from);
                switch (q.fromFrom)
                {
                    case CountryScope c: w.Write((byte)1); w.Write(c.Id); break;
                    case StateScope st: w.Write((byte)2); w.Write(st.Id); break;
                    default:
                        if (q.fromFrom != null)
                            ArchonLogger.LogWarning($"Hoi4OnActions: {q.hook}'s FROM.FROM ({q.fromFrom.GetType().Name}) can't be saved; saved as none", "game_events");
                        w.Write((byte)0);
                        break;
                }
            }
        }

        static void Load(System.IO.BinaryReader r, int version)
        {
            startupDone = r.ReadBoolean();
            startEffectsRun = r.ReadInt32();
            queued.Clear();
            int n = r.ReadInt32();
            for (int i = 0; i < n; i++)
            {
                string hook = r.ReadString();
                ushort root = r.ReadUInt16(), from = r.ReadUInt16();
                object fromFrom = null;
                switch (r.ReadByte())
                {
                    case 1: fromFrom = Hoi4Script.Country(r.ReadUInt16()); break;
                    case 2: fromFrom = Hoi4Script.State(r.ReadInt32()); break;
                }
                queued.Add((hook, root, from, fromFrom));
            }
        }

        /// <summary>A game system: the hook happened (ROOT, FROM and FROM.FROM as HOI4 documents them for it); it runs
        /// at the next hour. Dropped before the first day, and for hooks no file uses.</summary>
        public static void Queue(string hook, ushort root, ushort from = 0, object fromFrom = null)
        {
            if (!startupDone || root == 0 || (hooks != null && !hooks.ContainsKey(hook))) return;
            queued.Add((hook, root, from, fromFrom));
        }

        /// <summary>Hourly, from Hoi4Simulation: the queued hooks run, and those their effects queue (until none is
        /// left; a hook queued 50 deep is dropped as a loop).</summary>
        public static void FlushQueued()
        {
            if (flushing || hooks == null) return;
            Hoi4Script.NoticeStateChanges();     // on_state_control_changed: states whose controller changed
            if (queued.Count == 0) return;
            flushing = true;
            try
            {
                int rounds = 0;
                while (queued.Count > 0 && rounds++ < 50)
                {
                    var batch = new List<(string hook, ushort root, ushort from, object fromFrom)>(queued);
                    queued.Clear();
                    foreach (var q in batch)
                    {
                        Fire(q.hook, q.root, q.from, q.fromFrom);
                        Core.Recording.SessionRecorder.Note("on_action", "fired", q.root, 0, 0, q.from, q.hook);
                    }
                    Hoi4Script.NoticeStateChanges();
                }
                queued.Clear();
            }
            finally { flushing = false; }
        }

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
        public static void Fire(string hook, ushort country, ushort from = 0) => Fire(hook, country, from, null);

        /// <summary>Fire with FROM.FROM (a CountryScope or StateScope: on_state_control_changed's state).</summary>
        public static void Fire(string hook, ushort country, ushort from, object fromFrom)
        {
            if (hooks == null || hook == null || !hooks.TryGetValue(hook, out var list)) return;
            object keep = Hoi4Script.FromFrom;
            Hoi4Script.FromFrom = fromFrom;
            try { FireEntries(hook, list, country, from); }
            finally { Hoi4Script.FromFrom = keep; }
        }

        static void FireEntries(string hook, List<Entry> list, ushort country, ushort from)
        {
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
                // one by weight among those that can happen (Spain's election block pairs spain.9, without La
                // Resistance, with lar_spain.1, with it: one of the two always fits); "" (nothing) always can
                int total = 0;
                foreach (var (w, id) in e.RandomEvents)
                    if (w > 0 && (id.Length == 0 || events.CanHappen(id, country, from))) total += w;
                if (total <= 0) continue;
                int roll = Hoi4Script.Random((uint)(seed * 31 + country), total);
                foreach (var (w, id) in e.RandomEvents)
                {
                    if (w <= 0 || (id.Length > 0 && !events.CanHappen(id, country, from))) continue;
                    roll -= w;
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
        static bool Loading(bool? ready) => ready == false;   // a system that exists but hasn't loaded yet

        static void RunStartEffects()
        {
            int from = startEffectsRun;
            for (int i = from; i < startEffects.Count; i++)
            {
                ushort c = Hoi4Script.Country(startEffects[i].tag).Id;
                if (c != 0) Hoi4Script.RunEffect(startEffects[i].effect, c, 1_000_000 + i - from);   // seeded by the place in this run
            }
            startEffectsRun = startEffects.Count;
            if (startEffectsRun > from)
                Core.Recording.SessionRecorder.Note("history", "start_effects", 0, 0, 0, 0, $"{startEffectsRun - from} countries' history effects run");
        }

        /// <summary>
        /// The game's start: the history's effects, then on_startup, once (false until they can run). Called by
        /// whatever reads what they set before the day's hooks: the focus AI picked at 21:00 on the first day,
        /// before they ran at its end, so Italy's Ethiopian war logistics was bypassed as if there were no war
        /// (second_italo_ethiopian_war_flag is a history effect's) and its ports in East Africa were never built.
        /// </summary>
        public static bool Startup()
        {
            if (hooks == null) Load();
            if (hooks == null) return false;
            // the hooks fire events and call decisions' and focuses' methods: they wait (a day or two at the start)
            // until those have loaded, or on_startup's events and the history's effects are lost
            if (Loading(Hoi4Events.Instance?.IsReady) || Loading(Hoi4.Decisions.Hoi4Decisions.Instance?.IsReady)
                || Loading(Hoi4.Focus.Hoi4Focus.Instance?.IsReady))
                return false;
            if (!startupDone)
            {
                startupDone = true;
                RunStartEffects();
                Fire("on_startup", 0);
            }
            else if (startEffects.Count > startEffectsRun) RunStartEffects();
            return true;
        }

        public static void SimulateDay(int day)
        {
            if (!Startup()) return;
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
