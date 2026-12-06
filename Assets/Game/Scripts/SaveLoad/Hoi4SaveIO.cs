using System;
using System.Collections.Generic;
using System.IO;
using FP = Core.Data.FixedPoint64;

namespace Hoi4.SaveLoad
{
    /// <summary>
    /// GAME: the shared pieces of the save sections (Docs/save-load.md). Fixed point is written raw, strings never
    /// null (null reads back as ""; use WriteNullable for a string where null means something), and keyed
    /// collections in key order, so the same state always writes the same bytes (the `savecheck` round trip compares
    /// files byte for byte; a Dictionary's own order depends on its insert history).
    /// </summary>
    public static class Hoi4SaveIO
    {
        public static void WriteFP(this BinaryWriter w, FP v) => w.Write(v.RawValue);
        public static FP ReadFP(this BinaryReader r) => FP.FromRaw(r.ReadInt64());

        public static void WriteStr(this BinaryWriter w, string s) => w.Write(s ?? "");

        /// <summary>A string that may be null (a flag byte, then the string).</summary>
        public static void WriteNullable(this BinaryWriter w, string s)
        {
            w.Write(s != null);
            if (s != null) w.Write(s);
        }

        public static string ReadNullable(this BinaryReader r) => r.ReadBoolean() ? r.ReadString() : null;

        /// <summary>Strings in the order given (a list whose order matters).</summary>
        public static void WriteStrings(this BinaryWriter w, IReadOnlyCollection<string> list)
        {
            w.Write(list?.Count ?? 0);
            if (list != null) foreach (var s in list) w.Write(s ?? "");
        }

        public static List<string> ReadStrings(this BinaryReader r, List<string> into = null)
        {
            into ??= new List<string>();
            int n = r.ReadInt32();
            for (int i = 0; i < n; i++) into.Add(r.ReadString());
            return into;
        }

        /// <summary>A set of strings, sorted (ordinal).</summary>
        public static void WriteSet(this BinaryWriter w, ICollection<string> set)
        {
            var list = set != null ? new List<string>(set) : new List<string>();
            list.Sort(StringComparer.Ordinal);
            w.WriteStrings(list);
        }

        public static void ReadSet(this BinaryReader r, ISet<string> into)
        {
            int n = r.ReadInt32();
            for (int i = 0; i < n; i++) into.Add(r.ReadString());
        }

        /// <summary>A set of ushorts (country, province or unit ids), sorted.</summary>
        public static void WriteIds(this BinaryWriter w, ICollection<ushort> set)
        {
            var list = set != null ? new List<ushort>(set) : new List<ushort>();
            list.Sort();
            w.Write(list.Count);
            foreach (ushort v in list) w.Write(v);
        }

        public static void ReadIds(this BinaryReader r, ICollection<ushort> into)
        {
            int n = r.ReadInt32();
            for (int i = 0; i < n; i++) into.Add(r.ReadUInt16());
        }

        /// <summary>A dictionary in key order: the count, then key and value for each.</summary>
        public static void WriteMap<TKey, TValue>(this BinaryWriter w, IDictionary<TKey, TValue> map,
            Action<BinaryWriter, TKey> key, Action<BinaryWriter, TValue> value, IComparer<TKey> order = null)
        {
            var keys = map != null ? new List<TKey>(map.Keys) : new List<TKey>();
            if (typeof(TKey) == typeof(string) && order == null) order = (IComparer<TKey>)(object)StringComparer.Ordinal;
            keys.Sort(order ?? Comparer<TKey>.Default);
            w.Write(keys.Count);
            foreach (var k in keys) { key(w, k); value(w, map[k]); }
        }

        /// <summary>Reads what WriteMap wrote into the dictionary (cleared first).</summary>
        public static void ReadMap<TKey, TValue>(this BinaryReader r, IDictionary<TKey, TValue> into,
            Func<BinaryReader, TKey> key, Func<BinaryReader, TValue> value)
        {
            into.Clear();
            int n = r.ReadInt32();
            for (int i = 0; i < n; i++)
            {
                var k = key(r);
                into[k] = value(r);
            }
        }

        /// <summary>A dictionary's entries in key order, for a writer that writes them its own way.</summary>
        public static List<KeyValuePair<TKey, TValue>> InKeyOrder<TKey, TValue>(this IDictionary<TKey, TValue> map)
        {
            var list = new List<KeyValuePair<TKey, TValue>>(map);
            var order = typeof(TKey) == typeof(string) ? (IComparer<TKey>)(object)StringComparer.Ordinal : Comparer<TKey>.Default;
            list.Sort((a, b) => order.Compare(a.Key, b.Key));
            return list;
        }

        // Common key and value writers, for WriteMap / ReadMap.
        public static readonly Action<BinaryWriter, ushort> U16 = (w, v) => w.Write(v);
        public static readonly Func<BinaryReader, ushort> ReadU16 = r => r.ReadUInt16();
        public static readonly Action<BinaryWriter, int> I32 = (w, v) => w.Write(v);
        public static readonly Func<BinaryReader, int> ReadI32 = r => r.ReadInt32();
        public static readonly Action<BinaryWriter, string> Str = (w, v) => w.Write(v ?? "");
        public static readonly Func<BinaryReader, string> ReadStr = r => r.ReadString();
        public static readonly Action<BinaryWriter, FP> Fixed = (w, v) => w.Write(v.RawValue);
        public static readonly Func<BinaryReader, FP> ReadFixed = r => FP.FromRaw(r.ReadInt64());
        public static readonly Action<BinaryWriter, bool> Bool = (w, v) => w.Write(v);
        public static readonly Func<BinaryReader, bool> ReadBool = r => r.ReadBoolean();
    }
}
