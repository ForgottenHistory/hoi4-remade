using System.Collections;
using System.Collections.Generic;
using System.IO;
using Core;
using Core.Modding;
using Hoi4.SaveLoad;
using Hoi4.Scripts;
using Scripting;
using UnityEngine;

namespace Hoi4.Events
{
    /// <summary>A text, picture or the like chosen by a trigger: the first whose When holds (no When: holds).</summary>
    public readonly struct EventChoice
    {
        public readonly string Value;
        public readonly ScriptFunctionRef When;
        public EventChoice(string value, ScriptFunctionRef when) { Value = value; When = when; }
    }

    /// <summary>One option of an event.</summary>
    public sealed class EventOption
    {
        public string Name;                    // localisation key
        public ScriptFunctionRef Trigger;      // shown only when it holds (not valid: always)
        public ScriptFunctionRef Ai;           // the AI's weight, when a function
        public double AiBase = 1;              // and when a number
        public ScriptFunctionRef Effect;
        public bool OriginalRecipientOnly;
    }

    /// <summary>One event (an event { ... } of common/events/*.lua).</summary>
    public sealed class EventDef
    {
        public int Index;                      // in load order: the same on every machine
        public string Id;                      // germany.60
        public string Kind;                    // country, news, state, unit_leader, operative_leader
        public EventChoice[] Titles, Descs, Pictures;
        public bool TriggeredOnly, FireOnlyOnce, Hidden, Major;
        public Hoi4Trigger Trigger;            // with its tree for an event that may happen on its own
        public ScriptFunctionRef Immediate, MeanTime;
        public double MeanTimeDays;            // mean_time_to_happen as a number (0: none, or MeanTime's function)
        public string ForTag;                  // its trigger requires this tag (or original tag, ForOriginal) at the top
        public bool ForOriginal;
        public EventOption[] Options = System.Array.Empty<EventOption>();
    }

    /// <summary>An event that happened to the player and waits for an answer.</summary>
    public sealed class OpenEvent
    {
        public long Id;                        // unique in the game, for the command that answers it
        public int Event;
        public ushort Country, From;
        public ulong Expires;                  // the tick it times out at (then its first option is taken)
    }

    /// <summary>
    /// GAME: HOI4 events. The events are Lua scripts (common/events/*.lua, converted from events/ by
    /// Tools/hoi4_events.py) run in the game's script world (Hoi4Script); each event { ... } call registers one.
    /// Their functions take the country that gets the event and the one that sent it: function(c, from).
    /// - Firing: c:fire_event(id, { days, hours, random_days, random_hours, random }) (HOI4's country_event) and
    ///   c:news_event(...) queue the event for c, after the delay (the random parts picked deterministically). The
    ///   sender (FROM) is the country whose effect fired it (Hoi4Script.EffectRoot).
    /// - Happening (the hour it is due, in the simulation): an event already fired once with fire_only_once, or
    ///   whose trigger does not hold, does not happen. Otherwise immediate runs, then the options whose trigger
    ///   holds are offered: to the player in the event window (hidden events excepted), to the AI by ai_chance
    ///   weights (a weight function asking what the game lacks reads it as false). An event with no option
    ///   offered is over after immediate.
    /// - The player's answer comes as ChooseEventOptionCommand. Unanswered after EVENT_TIMEOUT_DEFAULT (13) days,
    ///   the first option offered is taken.
    /// - Happening on their own: SimulateDay checks each country every EVENT_PROCESS_OFFSET days.
    /// - Not modelled yet: on_actions, major news shown to every country, state / unit leader /
    ///   operative events (their scope is a state or a leader: they never fire), event targets.
    /// - The player is the local player (single player): an event for another country is the AI's.
    /// - Saved as the section "events": the queue, the player's open events, the fire_only_once events that happened
    ///   and the next serial (events by id).
    /// Changes come only through the hourly tick (Hoi4Simulation), effects and ChooseEventOptionCommand.
    /// </summary>
    public sealed class Hoi4Events : MonoBehaviour
    {
        const string EventDir = "common/events";
        const string Channel = "game_events";
        public const int TimeoutDays = 13;          // NDefines.NGame.EVENT_TIMEOUT_DEFAULT
        const int MaxPerHour = 500;                 // events happening in one hour: an event chain firing itself stops here

        public static Hoi4Events Instance { get; private set; }
        public bool IsReady { get; private set; }
        /// <summary>The share of the files loaded, 0 to 1 (the loading screen's bar).</summary>
        public float LoadProgress { get; private set; }

        /// <summary>The player's open events changed (one opened, answered or timed out).</summary>
        public event System.Action OpenChanged;
        // Presentation listens: raised on the main thread, after the hours that caused it (SimulationThread.PostToMain)
        void RaiseOpenChanged() => Core.Systems.SimulationThread.PostToMain(() => OpenChanged?.Invoke());

        struct Pending { public long Id; public int Event; public ushort Country, From; public ulong Due; }

        GameState gameState;
        readonly List<EventDef> events = new List<EventDef>();
        readonly Dictionary<string, int> byId = new Dictionary<string, int>();
        readonly List<Pending> queue = new List<Pending>();          // by (Due, Id)
        readonly List<OpenEvent> open = new List<OpenEvent>();       // the player's, oldest first
        readonly HashSet<int> firedOnce = new HashSet<int>();        // fire_only_once events that happened
        readonly List<int> selfFiring = new List<int>();             // events that may happen on their own, by index
        Dictionary<string, List<int>> selfByTag;                     // those whose trigger names a tag, by it
        List<int> selfAnyTag;                                        // the rest: checked for every country
        readonly HashSet<string> unknown = new HashSet<string>();
        long nextId = 1;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Spawn()
        {
            if (!Hoi4.Hoi4Scenes.Active) return; // not in other scenes (the engine's StarterKit scene)
            var go = new GameObject("Hoi4Events");
            DontDestroyOnLoad(go);
            go.AddComponent<Hoi4Events>();
        }

        void Awake() => Instance = this;

        void OnDestroy()
        {
            if (Instance == this) Instance = null;
            Hoi4Saves.Loaded -= AfterLoad;
        }

        IEnumerator Start()
        {
            // the focus system first: it makes the script world, and its trees load before the events
            while (Hoi4.Focus.Hoi4Focus.Instance == null || !Hoi4.Focus.Hoi4Focus.Instance.IsReady) yield return null;
            gameState = Engine.ArchonEngine.Instance.GameState;
            var engine = Hoi4Script.Engine;
            engine.SetFunction("event", (ref ScriptCall call) => Add(call.Table(0)));
            ScriptMethods(Hoi4Script.CountryType);

            string dir = DataFileResolver.Resolve(EventDir);
            var files = Directory.Exists(dir) ? Directory.GetFiles(dir, "*.lua") : System.Array.Empty<string>();
            System.Array.Sort(files, System.StringComparer.Ordinal);     // the load order numbers the events
            if (files.Length == 0)
                ArchonLogger.LogWarning($"Hoi4Events: no {EventDir}/*.lua (run Tools/hoi4_convert.py); no events", Channel);
            var watch = System.Diagnostics.Stopwatch.StartNew();
            int failed = 0;
            for (int i = 0; i < files.Length; i++)
            {
                if (!engine.RunFile(files[i])) failed++;
                LoadProgress = (i + 1f) / files.Length;
                if (Core.Common.FrameBudget.Spent) yield return null;  // loading is spread over frames
            }
            Hoi4Saves.Register("events", 1, Save, Load, missing: () =>
            {
                queue.Clear();
                open.Clear();
                firedOnce.Clear();
                ArchonLogger.LogWarning("Hoi4Events: the save has no events: none queued or open, none fired once", Channel);
            });
            Hoi4Saves.Loaded += AfterLoad;
            IsReady = true;
            ArchonLogger.Log($"Hoi4Events: {events.Count} events from {files.Length} files"
                             + (failed > 0 ? $" ({failed} failed)" : "") + $", {watch.ElapsedMilliseconds} ms of loading", Channel);
        }

        // ---- reading ---------------------------------------------------------------------------------------

        public EventDef Event(int index) => index >= 0 && index < events.Count ? events[index] : null;

        public int Find(string id) => id != null && byId.TryGetValue(id, out int i) ? i : -1;

        /// <summary>The player's open events, oldest first.</summary>
        public IReadOnlyList<OpenEvent> Open => open;

        public OpenEvent OpenById(long id)
        {
            foreach (var o in open) if (o.Id == id) return o;
            return null;
        }

        /// <summary>The first of the choices whose When holds for the event's country and sender (the first one when
        /// none holds); null when there are none.</summary>
        public static string Choose(EventChoice[] choices, ushort country, ushort from)
        {
            if (choices == null || choices.Length == 0) return null;
            foreach (var c in choices)
                if (!c.When.IsValid || Hoi4Script.Test(c.When, country, from)) return c.Value;
            return choices[0].Value;
        }

        /// <summary>The options offered to the country: those whose trigger holds (indices into Options).</summary>
        public List<int> Offered(EventDef e, ushort country, ushort from)
        {
            var list = new List<int>();
            for (int i = 0; i < e.Options.Length; i++)
            {
                var o = e.Options[i];
                if (!o.Trigger.IsValid || Hoi4Script.Test(o.Trigger, country, from)) list.Add(i);
            }
            return list;
        }

        // ---- loading -------------------------------------------------------------------------------------

        void Add(ScriptTable t)
        {
            string id = t.String("id");
            if (!t.IsValid || string.IsNullOrEmpty(id)) return;
            var e = new EventDef
            {
                Index = events.Count, Id = id, Kind = t.String("kind", "country"),
                Titles = Choices(t, "title", "titles", "text"), Descs = Choices(t, "desc", "descs", "text"),
                Pictures = Choices(t, "picture", "pictures", "picture"),
                TriggeredOnly = t.Bool("triggered_only"), FireOnlyOnce = t.Bool("fire_only_once"),
                Hidden = t.Bool("hidden"), Major = t.Bool("major"),
                Trigger = Hoi4Trigger.Read(t, "trigger"), Immediate = t.Function("immediate"), MeanTime = t.Function("mean_time_to_happen"),
                MeanTimeDays = t.Number("mean_time_to_happen"),
            };
            // happens on its own: a country event with a trigger, not only fired (HOI4 checks those)
            if (!e.TriggeredOnly && e.Trigger.IsValid && e.Kind == "country")
            {
                selfFiring.Add(e.Index);
                var tree = t.Table("trigger_tree");   // { "all", node, ... }: a top-level tag decides who is checked
                if (tree.IsValid)
                    for (int k = 2; k <= tree.Length && e.ForTag == null; k++)
                    {
                        var node = tree[k].Table;
                        if (!node.IsValid) continue;
                        string what = node.String("t"), tag = node.String("v");
                        if (tag != null && (what == "tag" || what == "original_tag")) { e.ForTag = tag; e.ForOriginal = what == "original_tag"; }
                    }
            }
            var options = t.Table("options");
            if (options.IsValid && options.Length > 0)
            {
                e.Options = new EventOption[options.Length];
                for (int i = 0; i < options.Length; i++)
                {
                    var o = options[i + 1].Table;
                    var opt = new EventOption
                    {
                        Name = o.String("name"), Trigger = o.Function("trigger"), Effect = o.Function("effect"),
                        OriginalRecipientOnly = o.Bool("original_recipient_only"),
                    };
                    var ai = o["ai"];
                    if (ai.Kind == ScriptValueKind.Function) opt.Ai = ai.Function;
                    else opt.AiBase = ai.Number(1);
                    e.Options[i] = opt;
                }
            }
            byId[id] = e.Index;      // a later file's event of the same id wins, as in HOI4
            events.Add(e);
        }

        static EventChoice[] Choices(ScriptTable t, string single, string plural, string valueKey)
        {
            string one = t.String(single);
            if (one != null) return new[] { new EventChoice(one, default) };
            var list = t.Table(plural);
            if (!list.IsValid || list.Length == 0) return System.Array.Empty<EventChoice>();
            var a = new List<EventChoice>(list.Length);
            for (int i = 1; i <= list.Length; i++)
            {
                var c = list[i].Table;
                if (c.IsValid && c.String(valueKey) != null) a.Add(new EventChoice(c.String(valueKey), c.Function("when")));
            }
            return a.ToArray();
        }

        // ---- firing --------------------------------------------------------------------------------------

        /// <summary>Country methods: fire_event(id, { days, hours, random_days, random_hours, random }) and
        /// news_event (the same; also the block form { id = ..., days = ... }). In describe mode a shown event is
        /// listed as "country_event" with its index (HOI4's "Gets event '...'"), a hidden one not at all.</summary>
        void ScriptMethods(ScriptType country)
        {
            ScriptFunction fire = (ref ScriptCall call) =>
            {
                string id = call.String(1);
                var delay = call.Table(id != null ? 2 : 1);
                if (id == null) id = delay.String("id");
                if (Hoi4Script.IsDescribing)
                {
                    int index = Find(id);
                    if (index >= 0 && !events[index].Hidden) Hoi4Script.DescribeCountryEffect(ref call, "country_event", index);
                    return;
                }
                Fire(id, call.Self<CountryScope>().Id, Hoi4Script.EffectRoot, delay);
            };
            country.SetMethod("fire_event", fire);
            country.SetMethod("news_event", fire);
        }

        /// <summary>Whether the event would happen for the country now (known, not a fire_only_once one that
        /// happened, its trigger met): random_events picks among these.</summary>
        public bool CanHappen(string id, ushort country, ushort from)
        {
            int index = Find(id);
            if (index < 0) return false;
            var e = events[index];
            return !(e.FireOnlyOnce && firedOnce.Contains(e.Index)) && Hoi4Script.Test(e.Trigger, country, from);
        }

        /// <summary>Queue an event for a country, with HOI4's delay block (days, hours and their random parts).</summary>
        public void Fire(string id, ushort country, ushort from, ScriptTable delay)
        {
            if (country == 0) return;
            int index = Find(id);
            if (index < 0)
            {
                if (id != null && unknown.Add(id))
                    Core.Recording.SessionRecorder.Note("event", "unknown", country, 0, 0, 0, id);
                return;
            }
            long serial = nextId++;
            ulong hours = 0;
            if (delay.IsValid)
            {
                uint seed = (uint)(serial * 7919 + index);
                // a delay may name a variable (days = GER_inner_circle_days_to_start_focus): the country's value
                hours = (ulong)System.Math.Max(0, Hoi4Script.NumberOf(country, delay, "days") * 24 + Hoi4Script.NumberOf(country, delay, "hours"));
                int rd = (int)Hoi4Script.NumberOf(country, delay, "random_days"),
                    rh = (int)(Hoi4Script.NumberOf(country, delay, "random_hours") + Hoi4Script.NumberOf(country, delay, "random"));
                if (rd > 0) hours += (ulong)(Hoi4Script.Random(seed, rd + 1) * 24);
                if (rh > 0) hours += (ulong)Hoi4Script.Random(seed + 1, rh + 1);
            }
            var p = new Pending { Id = serial, Event = index, Country = country, From = from, Due = gameState.Time.CurrentTick + hours };
            int at = queue.Count;
            while (at > 0 && (queue[at - 1].Due > p.Due)) at--;
            queue.Insert(at, p);
            Core.Recording.SessionRecorder.Note("event", "fired", country, 0, 0, from, $"{id} in {hours} h");
        }

        // ---- the simulation ------------------------------------------------------------------------------

        const int ProcessOffsetDays = 20;   // NDefines.NGame.EVENT_PROCESS_OFFSET: how often a country checks them

        /// <summary>
        /// Events that happen on their own (not triggered_only, with a trigger: 411 of HOI4's), checked for each
        /// country every EVENT_PROCESS_OFFSET days, the countries spread over the days. Whose trigger holds (the
        /// tree in C# first, Lua only when it leaves the answer open) happens: at once without
        /// mean_time_to_happen, else with the chance 1 - e^(-offset / mean days) a check (our reading: an
        /// exponential wait with that mean). Queued for the next hour, where Happen checks the trigger again. A
    /// trigger that names a tag at its top (257 of them) is checked only for that country (cost: ~2.5 ms a day
    /// checking every event for every country).
        /// Aussa was never annexed without this (BBA_italo_ethiopian_war_events.400).
        /// </summary>
        public void SimulateDay(int day)
        {
            if (!IsReady || selfFiring.Count == 0) return;
            if (!Hoi4.Events.Hoi4OnActions.Startup()) return; // after the history's effects
            if (selfByTag == null)
            {
                selfByTag = new Dictionary<string, List<int>>();
                selfAnyTag = new List<int>();
                foreach (int i in selfFiring)
                {
                    string tag = events[i].ForTag;
                    if (tag == null) { selfAnyTag.Add(i); continue; }
                    if (!selfByTag.TryGetValue(tag, out var l)) selfByTag[tag] = l = new List<int>();
                    l.Add(i);
                }
            }
            var candidates = new List<int>();
            foreach (ushort c in Hoi4Script.ExistingCountries())
            {
                if ((day + c) % ProcessOffsetDays != 0) continue;
                // only the events it can get: those naming no tag, its tag's and its original tag's, in index order
                candidates.Clear();
                candidates.AddRange(selfAnyTag);
                string own = Hoi4Script.Country(c).Tag, original = Hoi4Script.Country(Hoi4.Diplomacy.Hoi4CivilWars.OriginalOf(c)).Tag;
                if (own != null && selfByTag.TryGetValue(own, out var mine)) candidates.AddRange(mine);
                if (original != null && original != own && selfByTag.TryGetValue(original, out var orig))
                    foreach (int i in orig) if (events[i].ForOriginal) candidates.Add(i);
                candidates.Sort();
                foreach (int i in candidates)
                {
                    var e = events[i];
                    if (e.FireOnlyOnce && firedOnce.Contains(i)) continue;
                    if (Queued(i, c)) continue;
                    if (!Hoi4Script.Test(e.Trigger, c, 0)) continue;
                    double mean = e.MeanTime.IsValid ? Hoi4Script.Number(e.MeanTime, c) : e.MeanTimeDays;
                    if (mean > 0)
                    {
                        double chance = 1 - System.Math.Exp(-ProcessOffsetDays / mean);
                        uint seed = (uint)(day * 7919 + c * 104729 + i * 31 + 17);
                        if (Hoi4Script.Random(seed, 1_000_000) >= (int)(chance * 1_000_000)) continue;
                    }
                    Fire(e.Id, c, 0, default);
                }
            }
        }

        bool Queued(int index, ushort country)
        {
            foreach (var p in queue) if (p.Event == index && p.Country == country) return true;
            foreach (var o in open) if (o.Event == index && o.Country == country) return true;
            return false;
        }

        /// <summary>The hour's due events happen; the player's unanswered events time out.</summary>
        public void SimulateHour()
        {
            if (!IsReady) return;
            ulong now = gameState.Time.CurrentTick;
            int done = 0;
            while (queue.Count > 0 && queue[0].Due <= now && done++ < MaxPerHour)
            {
                var p = queue[0];
                queue.RemoveAt(0);
                Happen(p);
            }
            for (int i = open.Count - 1; i >= 0; i--)
            {
                var o = open[i];
                if (o.Expires > now) continue;
                var offered = Offered(events[o.Event], o.Country, o.From);
                open.RemoveAt(i);
                if (offered.Count > 0) Answer(events[o.Event], offered[0], o.Country, o.From, "timeout");
                RaiseOpenChanged();
            }
        }

        void Happen(Pending p)
        {
            var e = events[p.Event];
            if (e.FireOnlyOnce && firedOnce.Contains(e.Index)) return;
            if (!Hoi4Script.Test(e.Trigger, p.Country, p.From))
            {
                Core.Recording.SessionRecorder.Note("event", "trigger_failed", p.Country, 0, 0, p.From, e.Id);
                return;
            }
            if (e.FireOnlyOnce) firedOnce.Add(e.Index);
            Hoi4Script.RunEffect(e.Immediate, p.Country, p.From, e.Index * 16);
            var offered = Offered(e, p.Country, p.From);
            Core.Recording.SessionRecorder.Note("event", "happened", p.Country, 0, 0, p.From, $"{e.Id}, {offered.Count} options");
            if (offered.Count == 0) return;
            if (p.Country == Player && !e.Hidden)
            {
                open.Add(new OpenEvent
                {
                    Id = p.Id, Event = e.Index, Country = p.Country, From = p.From,
                    Expires = gameState.Time.CurrentTick + (ulong)(TimeoutDays * 24),
                });
                RaiseOpenChanged();
                return;
            }
            Answer(e, AiPick(e, offered, p), p.Country, p.From, "ai");
        }

        /// <summary>The AI's option: at random by ai_chance weights (1 when none; 0 or less never), seeded by the
        /// event's firing; the first offered when every weight is 0.</summary>
        int AiPick(EventDef e, List<int> offered, Pending p)
        {
            double total = 0;
            var weights = new double[offered.Count];
            for (int i = 0; i < offered.Count; i++)
            {
                var o = e.Options[offered[i]];
                double w = o.Ai.IsValid ? Hoi4Script.Number(o.Ai, p.Country, p.From, 1) : o.AiBase;
                weights[i] = w > 0 ? w : 0;
                total += weights[i];
            }
            if (total <= 0) return offered[0];
            double roll = Hoi4Script.Random((uint)(p.Id * 31 + p.Country), 1 << 20) / (double)(1 << 20) * total;
            for (int i = 0; i < offered.Count; i++)
            {
                roll -= weights[i];
                if (roll < 0) return offered[i];
            }
            return offered[offered.Count - 1];
        }

        void Answer(EventDef e, int option, ushort country, ushort from, string how)
        {
            Core.Recording.SessionRecorder.Note("event", how, country, 0, 0, from, $"{e.Id}: option {option + 1} ({e.Options[option].Name})");
            Hoi4Script.RunEffect(e.Options[option].Effect, country, from, e.Index * 16 + option + 1);
        }

        /// <summary>For ChooseEventOptionCommand.</summary>
        internal bool CanChoose(long openId, ushort country, int option)
        {
            var o = OpenById(openId);
            return o != null && o.Country == country && Offered(events[o.Event], o.Country, o.From).Contains(option);
        }

        internal void Choose(long openId, int option)
        {
            var o = OpenById(openId);
            if (o == null) return;
            open.Remove(o);
            Answer(events[o.Event], option, o.Country, o.From, "chosen");
            RaiseOpenChanged();
        }

        static ushort Player
        {
            get
            {
                var player = StarterKit.Initializer.Instance?.PlayerState;
                return player != null && player.HasPlayerCountry ? player.PlayerCountryId : (ushort)0;
            }
        }

        // ---- saves (section "events", Docs/save-load.md) ---------------------------------------------------

        void Save(BinaryWriter w)
        {
            w.Write(nextId);
            w.Write(queue.Count);
            foreach (var p in queue)    // in its order: by due tick, then as fired
            {
                w.Write(p.Id);
                w.Write(events[p.Event].Id);
                w.Write(p.Country);
                w.Write(p.From);
                w.Write(p.Due);
            }
            w.Write(open.Count);
            foreach (var o in open)
            {
                w.Write(o.Id);
                w.Write(events[o.Event].Id);
                w.Write(o.Country);
                w.Write(o.From);
                w.Write(o.Expires);
            }
            var once = new List<string>();
            foreach (int e in firedOnce) once.Add(events[e].Id);
            w.WriteSet(once);
        }

        int ReadEvent(BinaryReader r)
        {
            string id = r.ReadString();
            int i = Find(id);
            if (i < 0) ArchonLogger.LogWarning($"Hoi4Events: the save's event {id} is no longer an event", Channel);
            return i;
        }

        void Load(BinaryReader r, int version)
        {
            queue.Clear();
            open.Clear();
            firedOnce.Clear();
            nextId = r.ReadInt64();
            int n = r.ReadInt32();
            for (int i = 0; i < n; i++)
            {
                long id = r.ReadInt64();
                int e = ReadEvent(r);
                var p = new Pending { Id = id, Event = e, Country = r.ReadUInt16(), From = r.ReadUInt16(), Due = r.ReadUInt64() };
                if (e >= 0) queue.Add(p);
            }
            n = r.ReadInt32();
            for (int i = 0; i < n; i++)
            {
                long id = r.ReadInt64();
                int e = ReadEvent(r);
                var o = new OpenEvent { Id = id, Event = e, Country = r.ReadUInt16(), From = r.ReadUInt16(), Expires = r.ReadUInt64() };
                if (e >= 0) open.Add(o);
            }
            n = r.ReadInt32();
            for (int i = 0; i < n; i++)
            {
                int e = ReadEvent(r);
                if (e >= 0) firedOnce.Add(e);
            }
        }

        void AfterLoad() => RaiseOpenChanged();
    }
}
