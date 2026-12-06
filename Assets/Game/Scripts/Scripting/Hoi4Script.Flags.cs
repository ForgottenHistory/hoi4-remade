using System.Collections.Generic;
using System.IO;
using Scripting;

namespace Hoi4.Scripts
{
    /// <summary>
    /// GAME: HOI4's flags (country, state and global), each with what HOI4 keeps for it: a value (1 unless set_flag
    /// names one; modify_global_flag adds to it), the tick it was set and the tick it expires (set_flag's days; 0:
    /// never). has_flag's block compares them: `days` (whole days since it was set), `value`. An expired flag is gone
    /// for every question, and dropped when the set is next written or saved.
    ///
    /// Without the day counts, has_flag { flag = X days > 20 } held as soon as X was set: HOI4's weekly AI fallback
    /// (on_weekly_GER: an inner-circle focus whose flag is older than 20 days is given up) cancelled Germany's focus
    /// three days after it started, every week, so its tree never moved on.
    /// </summary>
    public static partial class Hoi4Script
    {
        public struct Flag
        {
            public int Value;
            public ulong Set;       // tick set
            public ulong Expires;   // tick it stops holding (0: never)
        }

        /// <summary>A scope's flags by name.</summary>
        public sealed class FlagSet : Dictionary<string, Flag>
        {
            public FlagSet() : base(System.StringComparer.Ordinal) { }
            public FlagSet(FlagSet other) : base(other, System.StringComparer.Ordinal) { }

            /// <summary>The flag, if it is set and has not expired.</summary>
            public bool TryLive(string name, out Flag flag)
            {
                flag = default;
                return name != null && TryGetValue(name, out flag) && (flag.Expires == 0 || gameState.Time.CurrentTick < flag.Expires);
            }

            public bool Live(string name) => TryLive(name, out _);

            /// <summary>The names of the flags that hold, sorted.</summary>
            public List<string> LiveNames()
            {
                var names = new List<string>();
                foreach (var kv in this) if (kv.Value.Expires == 0 || gameState.Time.CurrentTick < kv.Value.Expires) names.Add(kv.Key);
                names.Sort(System.StringComparer.Ordinal);
                return names;
            }
        }

        /// <summary>set_flag: a name, or { flag, value, days } (days may name a variable: "var:x").</summary>
        static void SetFlag(FlagSet set, ref ScriptCall call, int at)
        {
            string name = call.String(at);
            int value = 1;
            ulong expires = 0, now = gameState.Time.CurrentTick;
            if (name == null)
            {
                var t = call.Table(at);
                name = t.String("flag");
                if (t.Has("value")) value = (int)t.Number("value");
                if (t.Has("days"))
                {
                    var d = t["days"];
                    double days = d.String != null ? Read(call.Self<ScriptObject>(), d.String).ToDouble() : d.Number(0);
                    if (days > 0) expires = now + (ulong)System.Math.Round(days * 24);
                }
            }
            if (name != null) set[name] = new Flag { Value = value, Set = now, Expires = expires };
        }

        /// <summary>has_flag: a name, or { flag, value, days }: value and days each a number (equal) or { op, n }.</summary>
        static bool HasFlag(FlagSet set, ref ScriptCall call, int at)
        {
            string name = call.String(at);
            if (name != null) return set != null && set.Live(name);
            var t = call.Table(at);
            if (set == null || !set.TryLive(t.String("flag"), out var flag)) return false;
            if (t.Has("value") && !CompareField(t["value"], flag.Value)) return false;
            if (t.Has("days") && !CompareField(t["days"], (double)((gameState.Time.CurrentTick - flag.Set) / 24))) return false;
            return true;
        }

        /// <summary>A block's comparison: a bare number (equal) or { op, n }.</summary>
        static bool CompareField(ScriptValue v, double have)
        {
            var t = v.Table;
            return t.IsValid ? Compare(t[1].String, have, t[2].Number(0)) : Compare("=", have, v.Number(0));
        }

        static void WriteFlags(BinaryWriter w, FlagSet set)
        {
            var names = set.LiveNames();
            w.Write(names.Count);
            foreach (string n in names)
            {
                var f = set[n];
                w.Write(n); w.Write(f.Value); w.Write(f.Set); w.Write(f.Expires);
            }
        }

        /// <summary>Version 1 saves kept names only: value 1, set at the start, never expiring.</summary>
        static FlagSet ReadFlags(BinaryReader r, int version)
        {
            var set = new FlagSet();
            int n = r.ReadInt32();
            for (int i = 0; i < n; i++)
            {
                string name = r.ReadString();
                set[name] = version < 2 ? new Flag { Value = 1 }
                                        : new Flag { Value = r.ReadInt32(), Set = r.ReadUInt64(), Expires = r.ReadUInt64() };
            }
            return set;
        }
    }
}
