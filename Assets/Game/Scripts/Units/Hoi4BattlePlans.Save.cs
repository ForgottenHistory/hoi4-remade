using System;
using System.Collections.Generic;
using System.IO;
using Hoi4.SaveLoad;
using Map.Rendering.Border;
using UnityEngine;
using FP = Core.Data.FixedPoint64;

namespace Hoi4.Units
{
    /// <summary>
    /// The battle plans' save section (Docs/save-load.md), "battle_plans": every plan (front lines, fallback lines,
    /// area defence) with its fronts, section, divisions and slots; the offensives and the armies executing; the
    /// divisions on manual orders, borrowed by AI attacks, unassigned or pinned to an offensive; and the war AI's
    /// memory, so a loaded AI carries on instead of planning from scratch: each country's AI state (theatres,
    /// armies' sections and budgets, main effort, feedback, AI offensives), the peace garrisons, the war reserves' posts and reserve lines, the
    /// route costs and offensive entry costs it keeps for a plan's lifetime, the divisions it is shipping.
    /// Not saved: presentation (traced arcs, chains, labels, arrows' paths, the tools), the hour's caches and the
    /// refresh caches (rebuilt on use), diagnostics.
    /// Keyed collections are written in key order, so the same state writes the same bytes. A loaded game's sets
    /// and dictionaries therefore iterate in key order, while a running game's follow their insert and remove
    /// history: every walk whose order decides something must use a canonical order itself (Docs/save-load.md).
    /// </summary>
    public sealed partial class Hoi4BattlePlans
    {
        const string SaveSection = "battle_plans";
        const int SaveVersion = 4; // 2: AIState.Uncovered; 3: the war reserves' posts; 4: reserve lines, no defensive stance

        void RegisterSave()
        {
            Hoi4Saves.Register(SaveSection, SaveVersion, SaveState, LoadState, missing: ClearState);
            Hoi4Saves.Loaded -= AfterLoad;
            Hoi4Saves.Loaded += AfterLoad;
        }

        // the peace garrisons' and the war reserves' places: per country (in id order) the last plan's day and each
        // division's province (in division order)
        static void WritePlaces(BinaryWriter w, Dictionary<ushort, PeaceState> states)
        {
            var countries = new List<ushort>(states.Keys);
            countries.Sort();
            w.Write(countries.Count);
            foreach (ushort c in countries)
            {
                var ps = states[c];
                w.Write(c);
                w.Write(ps.LastPlan);
                w.Write(ps.Target.Count);
                foreach (var kv in ps.Target) { w.Write(kv.Key); w.Write(kv.Value); }
            }
        }

        static void ReadPlaces(BinaryReader r, Dictionary<ushort, PeaceState> states)
        {
            int n = r.ReadInt32();
            for (int i = 0; i < n; i++)
            {
                ushort c = r.ReadUInt16();
                var ps = new PeaceState { LastPlan = r.ReadInt32() };
                int m = r.ReadInt32();
                for (int k = 0; k < m; k++)
                {
                    ushort u = r.ReadUInt16();
                    ps.Target[u] = r.ReadUInt16();
                }
                states[c] = ps;
            }
        }

        // ---- writing helpers (null: count -1) ---------------------------------------------------------

        static void WriteU16List(BinaryWriter w, List<ushort> list)
        {
            if (list == null) { w.Write(-1); return; }
            w.Write(list.Count);
            foreach (ushort v in list) w.Write(v);
        }

        static List<ushort> ReadU16List(BinaryReader r)
        {
            int n = r.ReadInt32();
            if (n < 0) return null;
            var list = new List<ushort>(n);
            for (int i = 0; i < n; i++) list.Add(r.ReadUInt16());
            return list;
        }

        static void WriteU16Set(BinaryWriter w, ICollection<ushort> set)
        {
            if (set == null) { w.Write(-1); return; }
            var sorted = new List<ushort>(set);
            sorted.Sort();
            w.Write(sorted.Count);
            foreach (ushort v in sorted) w.Write(v);
        }

        static HashSet<ushort> ReadU16Set(BinaryReader r, HashSet<ushort> into = null)
        {
            int n = r.ReadInt32();
            if (n < 0) return null;
            into ??= new HashSet<ushort>();
            for (int i = 0; i < n; i++) into.Add(r.ReadUInt16());
            return into;
        }

        static void WriteIntSet(BinaryWriter w, ICollection<int> set)
        {
            var sorted = new List<int>(set);
            sorted.Sort();
            w.Write(sorted.Count);
            foreach (int v in sorted) w.Write(v);
        }

        static void ReadIntSet(BinaryReader r, ICollection<int> into)
        {
            int n = r.ReadInt32();
            for (int i = 0; i < n; i++) into.Add(r.ReadInt32());
        }

        static void WriteDict<TK, TV>(BinaryWriter w, Dictionary<TK, TV> d, Action<BinaryWriter, TK> key, Action<BinaryWriter, TV> value)
        {
            if (d == null) { w.Write(-1); return; }
            var keys = new List<TK>(d.Keys);
            keys.Sort();
            w.Write(keys.Count);
            foreach (var k in keys) { key(w, k); value(w, d[k]); }
        }

        /// <summary>What WriteDict wrote: into the given dictionary (cleared), or a new one; null for a null one.</summary>
        static Dictionary<TK, TV> ReadDict<TK, TV>(BinaryReader r, Func<BinaryReader, TK> key, Func<BinaryReader, TV> value, Dictionary<TK, TV> into = null)
        {
            int n = r.ReadInt32();
            into?.Clear();
            if (n < 0) return null;
            into ??= new Dictionary<TK, TV>(n);
            for (int i = 0; i < n; i++)
            {
                var k = key(r);
                into[k] = value(r);
            }
            return into;
        }

        /// <summary>A plan's slots as WriteDict writes a dictionary (key order).</summary>
        static void WriteSlots(BinaryWriter w, UnitMap<ushort> slots)
        {
            var keys = new List<ushort>(slots.Keys);
            keys.Sort();
            w.Write(keys.Count);
            foreach (ushort k in keys) { w.Write(k); w.Write(slots[k]); }
        }

        static void ReadSlots(BinaryReader r, UnitMap<ushort> into)
        {
            int n = r.ReadInt32();
            into.Clear();
            for (int i = 0; i < n; i++)
            {
                ushort k = r.ReadUInt16();
                into[k] = r.ReadUInt16();
            }
        }

        static readonly Action<BinaryWriter, ushort> WU16 = (w, v) => w.Write(v);
        static readonly Func<BinaryReader, ushort> RU16 = r => r.ReadUInt16();
        static readonly Action<BinaryWriter, int> WI32 = (w, v) => w.Write(v);
        static readonly Func<BinaryReader, int> RI32 = r => r.ReadInt32();
        static readonly Action<BinaryWriter, bool> WBool = (w, v) => w.Write(v);
        static readonly Func<BinaryReader, bool> RBool = r => r.ReadBoolean();
        static readonly Action<BinaryWriter, FP> WFP = (w, v) => w.WriteFP(v);
        static readonly Func<BinaryReader, FP> RFP = r => r.ReadFP();
        static readonly Action<BinaryWriter, List<ushort>> WList = WriteU16List;
        static readonly Func<BinaryReader, List<ushort>> RList = ReadU16List;

        // ---- save ------------------------------------------------------------------------------------

        void SaveState(BinaryWriter w)
        {
            w.Write(nextId);
            w.Write(nextOffensiveId);

            // plans, in list order (the hour walks them in it)
            w.Write(plans.Count);
            foreach (var p in plans)
            {
                w.Write(p.Id);
                w.Write(p.Owner);
                w.Write(p.IsAI);
                w.Write(p.ArmyId);
                w.Write(p.Country);
                WriteU16List(w, p.Line);
                w.Write(p.Area != null);
                if (p.Area != null)
                {
                    WriteIntSet(w, p.Area.States);
                    w.Write(p.Area.Guard);
                }
                WriteU16Set(w, p.Units);
                if (p.Fronts == null) w.Write(-1);
                else
                {
                    w.Write(p.Fronts.Count);
                    foreach (var f in p.Fronts) WriteU16List(w, f);
                }
                WriteU16Set(w, p.Section);
                WriteU16Set(w, p.Outside);
                WriteDict(w, p.Want, WU16, WI32);
                WriteSlots(w, p.Slot);
                var reach = new List<(ushort, int)>(p.Reach.Keys);
                reach.Sort();
                w.Write(reach.Count);
                foreach (var k in reach) { w.Write(k.Item1); w.Write(k.Item2); w.Write(p.Reach[k]); }
            }

            WriteDict(w, manualOrders, WU16, WI32);
            w.Write(borderDirty);
            WriteU16Set(w, dirtyCountries);
            WriteU16Set(w, borrowed);
            WritePlanIds(w, dirtyPlans);
            WritePlanIds(w, pendingMarch);
            WriteU16Set(w, unassigned);
            WriteDict(w, pinnedOffensive, WU16, WI32);

            // offensives, in the order they were placed (the first placed on a front takes its divisions)
            w.Write(offensives.Count);
            foreach (var o in offensives)
            {
                w.Write(o.Id);
                w.Write(o.Owner);
                w.Write(o.ArmyId);
                WriteU16List(w, o.Targets);
                w.Write(o.Target);
                w.Write(o.Country);
                WriteU16Set(w, o.Units);
                WriteU16Set(w, o.FrontSet);
            }
            WriteIntSet(w, executing);

            // the war AI's memory
            var countries = new List<ushort>(aiStates.Keys);
            countries.Sort();
            w.Write(countries.Count);
            foreach (ushort c in countries)
            {
                w.Write(c);
                WriteAIState(w, aiStates[c]);
            }
            WritePlaces(w, peaceStates);
            WritePlaces(w, reservePosts);
            WriteReserveLines(w);
            w.Write(routesDay);
            var enemies = new List<ushort>(routes.Keys);
            enemies.Sort();
            w.Write(enemies.Count);
            foreach (ushort e in enemies)
            {
                w.Write(e);
                WriteDict(w, routes[e], WU16, WFP);
            }
            // the offensive entry costs read since the route costs were (valid until they are read again)
            int valid = 0;
            if (offEnter != null) for (int p = 0; p < offEnter.Length; p++) if (offEnterDay[p] == routesDay + 1) valid++;
            w.Write(valid);
            if (offEnter != null)
                for (int p = 0; p < offEnter.Length; p++)
                    if (offEnterDay[p] == routesDay + 1) { w.Write((ushort)p); w.WriteFP(offEnter[p]); }
            WriteU16Set(w, shipping);
        }

        void WritePlanIds(BinaryWriter w, HashSet<Hoi4BattlePlan> set)
        {
            // in the plans' order: the set's own order follows object hashes
            var ids = new List<int>();
            foreach (var p in plans) if (set.Contains(p)) ids.Add(p.Id);
            w.Write(ids.Count);
            foreach (int id in ids) w.Write(id);
        }

        void WriteAIState(BinaryWriter w, AIState st)
        {
            w.Write(st.MainEnemy);
            WriteIntSet(w, st.MainArmies);
            WriteIntSet(w, st.AttackArmies);
            WriteDict(w, st.MainSince, WI32, WI32);
            WriteDict(w, st.Section, WU16, WI32);
            WriteDict(w, st.Anchor, WI32, WU16);
            WriteDict(w, st.Budget, WI32, WI32);
            w.Write(st.LastPlan);
            var theatreIndex = new Dictionary<Theatre, int>();
            if (st.Theatres == null) w.Write(-1);
            else
            {
                w.Write(st.Theatres.Count);
                for (int i = 0; i < st.Theatres.Count; i++)
                {
                    theatreIndex[st.Theatres[i]] = i;
                    WriteTheatre(w, st.Theatres[i]);
                }
            }
            WriteDict(w, st.ArmyTheatre, WI32, WI32);
            WriteU16Set(w, st.Enemies);
            w.Write(st.FrontSize);
            w.Write(st.Uncovered);
            w.Write(st.Outcomes.Count);
            foreach (var (day, army, outcome) in st.Outcomes) { w.Write(day); w.Write(army); w.Write(outcome); }
            w.Write(st.Lost.Count);
            foreach (var (day, army, province) in st.Lost) { w.Write(day); w.Write(army); w.Write(province); }
            if (st.Offensives == null) w.Write(-1);
            else
            {
                w.Write(st.Offensives.Count);
                foreach (var o in st.Offensives)
                {
                    w.Write(o.Target);
                    w.WriteNullable(o.What);
                    w.WriteFP(o.Score);
                    w.WriteFP(o.Fresh);
                    w.Write(o.Day);
                    w.Write(o.BestHops);
                    w.Write(o.Fail);
                    w.Write(o.Active);
                    w.Write(o.Runner != null && theatreIndex.TryGetValue(o.Runner, out int ti) ? ti : -1);
                    WriteU16List(w, o.Path);
                }
            }
            WriteDict(w, st.OffBlocked, WU16, WI32);
            WriteDict(w, st.OffZone, WU16, WI32);
            WriteDict(w, st.OffArmies, WI32, WBool);
        }

        // the reserve lines: per country (in id order), per landmass (in label order), what they were solved for and
        // the lines, front first
        void WriteReserveLines(BinaryWriter w)
        {
            var countries = new List<ushort>(reserveLines.Keys);
            countries.Sort();
            w.Write(countries.Count);
            foreach (ushort c in countries)
            {
                w.Write(c);
                var sets = reserveLines[c];
                w.Write(sets.Count);
                foreach (var kv in sets)
                {
                    w.Write(kv.Key);
                    w.Write(kv.Value.Day);
                    w.Write(kv.Value.Front);
                    w.Write(kv.Value.Reserve);
                    w.Write(kv.Value.Lines.Count);
                    foreach (var l in kv.Value.Lines) WriteDefenceLine(w, l);
                }
            }
        }

        void ReadReserveLines(BinaryReader r)
        {
            int n = r.ReadInt32();
            for (int i = 0; i < n; i++)
            {
                ushort c = r.ReadUInt16();
                var sets = reserveLines[c] = new SortedDictionary<int, ReserveLineSet>();
                int m = r.ReadInt32();
                for (int j = 0; j < m; j++)
                {
                    int label = r.ReadInt32();
                    var set = new ReserveLineSet { Day = r.ReadInt32(), Front = r.ReadInt32(), Reserve = r.ReadInt32() };
                    int k = r.ReadInt32();
                    for (int q = 0; q < k; q++) set.Lines.Add(ReadDefenceLine(r));
                    sets[label] = set;
                }
            }
        }

        static void WriteDefenceLine(BinaryWriter w, DefenceLine l)
        {
            w.Write(l.Label);
            w.Write(l.Day);
            w.Write(l.Divisions);
            w.Write(l.Enemy);
            WriteU16Set(w, l.Keep);
            WriteU16List(w, l.Front);
            WriteDict(w, l.Approaches, WU16, WList);
            WriteDict(w, l.Want, WU16, WI32);
            WriteU16Set(w, l.Critical);
            w.WriteFP(l.Vp);
            w.WriteFP(l.Factories);
            w.WriteFP(l.Need);
            w.WriteFP(l.FrontVp);
            w.WriteFP(l.Ratio);
        }

        static void WriteTheatre(BinaryWriter w, Theatre t)
        {
            WriteU16List(w, t.Provinces);
            WriteU16List(w, t.Order);
            WriteDict(w, t.Links, WU16, WList);
            WriteU16Set(w, t.Enemies);
            w.Write(t.Facing);
            w.Write(t.Need);
            w.Write(t.Budget);
            w.Write(t.Label);
            w.Write(t.SupplyCap);
            w.WriteFP(t.Supply);
            w.WriteFP(t.HomeCost);
            w.WriteFP(t.Danger);
            w.WriteFP(t.Cost);
            w.WriteFP(t.Score);
            w.WriteFP(t.Momentum);
            w.WriteFP(t.Pressure);
            w.Write(t.BestEnemy);
            w.Write(t.Overseas);
            w.Write(t.Main);
            w.Write(t.Attacking);
            WriteDict(w, t.ArmyOf, WU16, WI32);
            if (t.Armies == null) w.Write(-1);
            else { w.Write(t.Armies.Count); foreach (int a in t.Armies) w.Write(a); }
        }

        // ---- load ------------------------------------------------------------------------------------

        /// <summary>No battle plans and no AI memory: an empty state is a valid one (a save without the section).</summary>
        void ClearState()
        {
            ClearForLoad();
            Core.Recording.SessionRecorder.Note("plans", "load", 0, 0, 0, 0, "the save has no battle plans: none");
        }

        void ClearForLoad()
        {
            foreach (var p in plans) { p.Units.Clear(); p.Slot.Clear(); }
            plans.Clear();
            planOf.Clear();
            manualOrders.Clear();
            borderDirty = true;
            dirtyCountries.Clear();
            borrowed.Clear();
            dirtyPlans.Clear();
            pendingMarch.Clear();
            unassigned.Clear();
            pinnedOffensive.Clear();
            offensives.Clear();
            offensiveOf.Clear();
            executing.Clear();
            aiStates.Clear();
            peaceStates.Clear();
            reservePosts.Clear();
            reserveLines.Clear();
            routes.Clear();
            routesDay = -1;
            offEnter = null; offEnterDay = null; // read again (a cleared table would pass for this week's)
            shipping.Clear();
            nextId = 1;
            nextOffensiveId = 1;
        }

        void LoadState(BinaryReader r, int version)
        {
            ClearForLoad();
            nextId = r.ReadInt32();
            nextOffensiveId = r.ReadInt32();

            int n = r.ReadInt32();
            var byId = new Dictionary<int, Hoi4BattlePlan>();
            for (int i = 0; i < n; i++)
            {
                var p = new Hoi4BattlePlan
                {
                    Id = r.ReadInt32(), Owner = r.ReadUInt16(), IsAI = r.ReadBoolean(), ArmyId = r.ReadInt32(), Country = r.ReadUInt16(),
                };
                p.Line = ReadU16List(r);
                if (r.ReadBoolean())
                {
                    p.Area = new Hoi4AreaDefense();
                    ReadIntSet(r, p.Area.States);
                    p.Area.Guard = r.ReadInt32();
                }
                ReadU16Set(r, p.Units);
                int fronts = r.ReadInt32();
                if (fronts >= 0)
                {
                    var list = new List<List<ushort>>(fronts);
                    for (int f = 0; f < fronts; f++) list.Add(ReadU16List(r) ?? new List<ushort>());
                    SetFronts(p, list); // FrontProvinces and FrontIndex follow from them
                }
                p.Section = ReadU16Set(r);
                p.Outside = ReadU16Set(r);
                p.Want = ReadDict(r, RU16, RI32);
                ReadSlots(r, p.Slot);
                int reach = r.ReadInt32();
                for (int k = 0; k < reach; k++)
                {
                    ushort province = r.ReadUInt16();
                    int front = r.ReadInt32();
                    p.Reach[(province, front)] = r.ReadBoolean();
                }
                plans.Add(p);
                byId[p.Id] = p;
                foreach (ushort u in p.Units) planOf[u] = p;
            }

            ReadDict(r, RU16, RI32, manualOrders);
            borderDirty = r.ReadBoolean();
            ReadU16Set(r, dirtyCountries);
            ReadU16Set(r, borrowed);
            ReadPlanIds(r, dirtyPlans, byId);
            ReadPlanIds(r, pendingMarch, byId);
            ReadU16Set(r, unassigned);
            ReadDict(r, RU16, RI32, pinnedOffensive);

            n = r.ReadInt32();
            for (int i = 0; i < n; i++)
            {
                var o = new Hoi4Offensive { Id = r.ReadInt32(), Owner = r.ReadUInt16(), ArmyId = r.ReadInt32() };
                var targets = ReadU16List(r);
                if (targets != null) o.Targets.AddRange(targets);
                o.Target = r.ReadUInt16();
                o.Country = r.ReadUInt16();
                ReadU16Set(r, o.Units);
                ReadU16Set(r, o.FrontSet);
                offensives.Add(o);
                foreach (ushort u in o.Units) offensiveOf[u] = o;
            }
            ReadIntSet(r, executing);

            n = r.ReadInt32();
            for (int i = 0; i < n; i++)
            {
                ushort c = r.ReadUInt16();
                aiStates[c] = ReadAIState(r, version);
            }
            ReadPlaces(r, peaceStates);
            if (version >= 3) ReadPlaces(r, reservePosts);
            if (version >= 4) ReadReserveLines(r);
            routesDay = r.ReadInt32();
            n = r.ReadInt32();
            for (int i = 0; i < n; i++)
            {
                ushort e = r.ReadUInt16();
                routes[e] = ReadDict(r, RU16, RFP) ?? new Dictionary<ushort, FP>();
            }
            n = r.ReadInt32();
            for (int i = 0; i < n; i++)
            {
                ushort p = r.ReadUInt16();
                FP cost = r.ReadFP();
                if (landNeighbours == null || p >= landNeighbours.Length) continue;
                if (offEnter == null) { offEnter = new FP[landNeighbours.Length]; offEnterDay = new int[landNeighbours.Length]; }
                offEnter[p] = cost;
                offEnterDay[p] = routesDay + 1;
            }
            ReadU16Set(r, shipping);
        }

        static void ReadPlanIds(BinaryReader r, HashSet<Hoi4BattlePlan> into, Dictionary<int, Hoi4BattlePlan> byId)
        {
            int n = r.ReadInt32();
            for (int i = 0; i < n; i++)
                if (byId.TryGetValue(r.ReadInt32(), out var p)) into.Add(p);
        }

        static AIState ReadAIState(BinaryReader r, int version)
        {
            var st = new AIState();
            if (version < 4) { int lineCount = r.ReadInt32(); for (int i = 0; i < lineCount; i++) ReadDefenceLine(r); } // the old defensive stance's lines: dropped

            st.MainEnemy = r.ReadUInt16();
            ReadIntSet(r, st.MainArmies);
            ReadIntSet(r, st.AttackArmies);
            ReadDict(r, RI32, RI32, st.MainSince);
            st.Section = ReadDict(r, RU16, RI32);
            ReadDict(r, RI32, RU16, st.Anchor);
            ReadDict(r, RI32, RI32, st.Budget);
            st.LastPlan = r.ReadInt32();
            int theatres = r.ReadInt32();
            st.Theatres = theatres < 0 ? null : new List<Theatre>(theatres);
            for (int i = 0; i < theatres; i++) st.Theatres.Add(ReadTheatre(r, version));
            ReadDict(r, RI32, RI32, st.ArmyTheatre);
            int enemies = r.ReadInt32();
            st.Enemies = enemies < 0 ? null : new SortedSet<ushort>();
            for (int i = 0; i < enemies; i++) st.Enemies.Add(r.ReadUInt16());
            st.FrontSize = r.ReadInt32();
            st.Uncovered = version >= 2 ? r.ReadInt32() : 0;
            int n = r.ReadInt32();
            for (int i = 0; i < n; i++) st.Outcomes.Add((r.ReadInt32(), r.ReadInt32(), r.ReadInt32()));
            n = r.ReadInt32();
            for (int i = 0; i < n; i++) st.Lost.Add((r.ReadInt32(), r.ReadInt32(), r.ReadUInt16()));
            n = r.ReadInt32();
            st.Offensives = n < 0 ? null : new List<AIOffensive>(n);
            for (int i = 0; i < n; i++)
            {
                var o = new AIOffensive
                {
                    Target = r.ReadUInt16(), What = r.ReadNullable(), Score = r.ReadFP(), Fresh = r.ReadFP(),
                    Day = r.ReadInt32(), BestHops = r.ReadInt32(), Fail = r.ReadInt32(), Active = r.ReadBoolean(),
                };
                int runner = r.ReadInt32();
                o.Runner = runner >= 0 && st.Theatres != null && runner < st.Theatres.Count ? st.Theatres[runner] : null;
                o.Path = ReadU16List(r);
                st.Offensives.Add(o);
            }
            ReadDict(r, RU16, RI32, st.OffBlocked);
            ReadDict(r, RU16, RI32, st.OffZone);
            ReadDict(r, RI32, RBool, st.OffArmies);
            if (version < 4)
            {
                ReadIntSet(r, new HashSet<int>()); // the old defensive stance: dropped
                n = r.ReadInt32();
                for (int i = 0; i < n; i++) { r.ReadInt32(); r.ReadInt32(); }
            }
            return st;
        }

        static DefenceLine ReadDefenceLine(BinaryReader r)
        {
            var l = new DefenceLine
            {
                Label = r.ReadInt32(), Day = r.ReadInt32(), Divisions = r.ReadInt32(), Enemy = r.ReadInt32(),
            };
            l.Keep = ReadU16Set(r);
            l.Front = ReadU16List(r);
            l.Approaches = ReadDict(r, RU16, RList);
            l.Want = ReadDict(r, RU16, RI32);
            l.Critical = ReadU16Set(r);
            l.Vp = r.ReadFP();
            l.Factories = r.ReadFP();
            l.Need = r.ReadFP();
            l.FrontVp = r.ReadFP();
            l.Ratio = r.ReadFP();
            return l;
        }

        static Theatre ReadTheatre(BinaryReader r, int version)
        {
            var t = new Theatre
            {
                Provinces = ReadU16List(r),
                Order = ReadU16List(r),
                Links = ReadDict(r, RU16, RList),
            };
            int enemies = r.ReadInt32();
            t.Enemies = enemies < 0 ? null : new SortedSet<ushort>();
            for (int i = 0; i < enemies; i++) t.Enemies.Add(r.ReadUInt16());
            t.Facing = r.ReadInt32();
            t.Need = r.ReadInt32();
            t.Budget = r.ReadInt32();
            t.Label = r.ReadInt32();
            t.SupplyCap = r.ReadInt32();
            t.Supply = r.ReadFP();
            t.HomeCost = r.ReadFP();
            t.Danger = r.ReadFP();
            t.Cost = r.ReadFP();
            t.Score = r.ReadFP();
            t.Momentum = r.ReadFP();
            t.Pressure = r.ReadFP();
            t.BestEnemy = r.ReadUInt16();
            t.Overseas = r.ReadBoolean();
            t.Main = r.ReadBoolean();
            t.Attacking = r.ReadBoolean();
            t.ArmyOf = ReadDict(r, RU16, RI32);
            int armies = r.ReadInt32();
            t.Armies = armies < 0 ? null : new List<int>(armies);
            for (int i = 0; i < armies; i++) t.Armies.Add(r.ReadInt32());
            if (version < 4) r.ReadInt32(); // the old defensive stance's line
            return t;
        }

        /// <summary>After every section has loaded: the caches built from the old game go (the hour's, the
        /// refresh's), the tools close, the armies count as checked (the plans came from the same save as
        /// them), and the drawn lines are traced again.</summary>
        void AfterLoad()
        {
            if (!simReady) return;
            Cancel();
            CancelOffensive();
            CancelFallback();
            CancelArea();
            CancelDelete();
            CancelAssign();
            hoverPlan = null;
            hoverOffensive = null;
            hoverFront = -1;
            shownArea = null;
            shownAreaStamp = -1;
            areaStamp++;

            ClearHourCaches();
            ctrl = null;
            ClearRefreshCaches();
            EndFrontsMemo();
            armiesVersion = Hoi4Armies.Instance != null ? Hoi4Armies.Instance.Version : -1;

            foreach (var p in plans)
            {
                p.Arcs = new List<BorderArc>(); p.Chains = new List<List<Vector3>>(); p.Drawn = null; p.LabelsStacked = false;
                p.Labels.Clear(); p.ChainFront.Clear();
                p.TraceDirty = false;
                if (ready && IsDrawn(p)) TraceLine(p);
            }
            foreach (var o in offensives) { o.Path = null; o.Objective = null; o.LabelPath = null; o.HitLine = null; }
            foreach (var st in aiStates.Values) st.OffDrawKey = 0;
            dirtyTex = true;
            dirtyMesh = true;
            simMeshDirty = true;
            Changed?.Invoke();
        }
    }
}
