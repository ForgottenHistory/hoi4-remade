using System.Collections.Generic;
using System.IO;
using Hoi4.SaveLoad;
using FP = Core.Data.FixedPoint64;

namespace Hoi4.Diplomacy
{
    public static partial class Hoi4Diplomacy
    {
        // ---- saves (Docs/save-load.md) ------------------------------------------------------------------------
        // The section "diplomacy": HOI4's structure on top of the engine's pairs. The engine saves those pairs itself
        // (at war, allied, pact, guarantee, access, its opinion), so nothing is synced on load: the two were in line
        // when saved. Kept here: wars (sides in join order, start day, war goals), capitulated countries, factions
        // (name, template, created, members in order) and kicks, country rules, subjects, pact days, justifications,
        // war goals held, one-way opinion modifiers and the player's waiting requests, plus the next war and faction
        // ids (war ids are also world tension's and the civil wars' keys). Types from the data (war goals, opinion
        // modifiers, autonomy levels) are written as their string ids.

        const int SaveVersion = 1;

        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.AfterSceneLoad)]
        static void RegisterSave()
        {
            if (!Hoi4.Hoi4Scenes.Active) return;
            Hoi4Saves.Register("diplomacy", SaveVersion, Save, Load, Missing);
            Hoi4Saves.Loaded += OnLoaded;
        }

        static void Save(BinaryWriter w)
        {
            w.Write(nextWarId);
            w.Write(nextFactionId);

            w.Write(wars.Count);
            foreach (var war in wars)
            {
                w.Write(war.Id);
                w.Write(war.StartDay);
                WriteList(w, war.Attackers);
                WriteList(w, war.Defenders);
                w.Write(war.Goals.Count);
                foreach (var (holder, target, type) in war.Goals) { w.Write(holder); w.Write(target); w.WriteStr(type); }
            }
            w.WriteIds(capitulated);

            w.Write(factions.Count);
            foreach (var f in factions)
            {
                w.Write(f.Id);
                w.WriteNullable(f.Name);
                w.WriteNullable(f.Template);
                w.Write(f.Created);
                WriteList(w, f.Members);
            }
            var kicks = new List<(int, ushort)>(kicked.Keys);
            kicks.Sort();
            w.Write(kicks.Count);
            foreach (var k in kicks) { w.Write(k.Item1); w.Write(k.Item2); w.Write(kicked[k]); }

            w.WriteMap(countryRules, Hoi4SaveIO.U16, (ww, set) => ww.WriteMap(set, Hoi4SaveIO.Str, Hoi4SaveIO.Bool));

            w.Write(subjects.Count);
            foreach (var s in subjects.Values) { w.Write(s.Country); w.Write(s.Overlord); w.WriteStr(s.Autonomy); w.WriteFP(s.Freedom); }

            w.Write(pacts.Count);
            foreach (var kv in pacts) { w.Write(kv.Key.Item1); w.Write(kv.Key.Item2); w.Write(kv.Value); }

            w.Write(justifications.Count);
            foreach (var j in justifications)
            {
                w.Write(j.Holder); w.Write(j.Target); w.WriteStr(j.Type);
                w.Write(j.States.Count);
                foreach (int s in j.States) w.Write(s);
                w.Write(j.Days); w.Write(j.Done); w.WriteFP(j.Threat);
            }

            w.Write(goals.Count);
            foreach (var g in goals) { w.Write(g.Holder); w.Write(g.Target); w.WriteStr(g.Type); w.Write(g.Expires); }

            int pairs = 0;
            foreach (var kv in opinions) if (kv.Value.Count > 0) pairs++;
            w.Write(pairs);
            foreach (var kv in opinions)
            {
                if (kv.Value.Count == 0) continue;
                w.Write(kv.Key.from); w.Write(kv.Key.to);
                w.Write(kv.Value.Count);
                foreach (var e in kv.Value) { w.WriteStr(e.Type); w.WriteFP(e.Value); w.WriteFP(e.Decay); w.Write(e.Start); w.Write(e.Expires); }
            }

            w.Write(requests.Count);
            foreach (var r in requests) { w.Write(r.Kind.ToString()); w.Write(r.From); w.Write(r.To); w.Write(r.War); w.Write(r.Day); }
        }

        static void Load(BinaryReader r, int version)
        {
            ClearForLoad();
            nextWarId = r.ReadInt32();
            nextFactionId = r.ReadInt32();

            int n = r.ReadInt32();
            for (int i = 0; i < n; i++)
            {
                var war = new War { Id = r.ReadInt32(), StartDay = r.ReadInt32() };
                ReadList(r, war.Attackers);
                ReadList(r, war.Defenders);
                int m = r.ReadInt32();
                for (int k = 0; k < m; k++)
                {
                    ushort holder = r.ReadUInt16(), target = r.ReadUInt16();
                    string type = r.ReadString();
                    if (KnownWarGoal(type, "a war's goal")) war.Goals.Add((holder, target, type));
                }
                wars.Add(war);
            }
            r.ReadIds(capitulated);

            n = r.ReadInt32();
            for (int i = 0; i < n; i++)
            {
                var f = new Faction { Id = r.ReadInt32(), Name = r.ReadNullable(), Template = r.ReadNullable(), Created = r.ReadInt32() };
                ReadList(r, f.Members);
                factions.Add(f);
                foreach (ushort c in f.Members) factionOf[c] = f;
            }
            n = r.ReadInt32();
            for (int i = 0; i < n; i++)
            {
                int faction = r.ReadInt32();
                ushort country = r.ReadUInt16();
                kicked[(faction, country)] = r.ReadInt32();
            }

            r.ReadMap(countryRules, Hoi4SaveIO.ReadU16, rr =>
            {
                var set = new Dictionary<string, bool>();
                rr.ReadMap(set, Hoi4SaveIO.ReadStr, Hoi4SaveIO.ReadBool);
                return set;
            });

            n = r.ReadInt32();
            for (int i = 0; i < n; i++)
            {
                var s = new Subject { Country = r.ReadUInt16(), Overlord = r.ReadUInt16(), Autonomy = r.ReadString(), Freedom = r.ReadFP() };
                if (Hoi4DiplomacyRules.AutonomyLevel(s.Autonomy) == null && Hoi4DiplomacyRules.AutonomyLevel("autonomy_puppet") != null)
                {
                    // the subject stays (the engine's alliance and the wars rely on it); only its level is lost
                    ArchonLogger.LogWarning($"Hoi4Diplomacy: the save's autonomy level {s.Autonomy} of {Tag(s.Country)} is no " +
                                                 "longer in the data; it becomes autonomy_puppet", Channel);
                    s.Autonomy = "autonomy_puppet";
                }
                subjects[s.Country] = s;
                Hoi4.Modifiers.Hoi4Cosmetic.SubjectChanged(s.Country);
            }

            n = r.ReadInt32();
            for (int i = 0; i < n; i++)
            {
                ushort a = r.ReadUInt16(), b = r.ReadUInt16();
                pacts[(a, b)] = r.ReadInt32();
            }

            n = r.ReadInt32();
            for (int i = 0; i < n; i++)
            {
                var j = new Justification { Holder = r.ReadUInt16(), Target = r.ReadUInt16(), Type = r.ReadString() };
                int m = r.ReadInt32();
                for (int k = 0; k < m; k++) j.States.Add(r.ReadInt32());
                j.Days = r.ReadInt32();
                j.Done = r.ReadInt32();
                j.Threat = r.ReadFP();
                if (KnownWarGoal(j.Type, "a justification")) justifications.Add(j);
            }

            n = r.ReadInt32();
            for (int i = 0; i < n; i++)
            {
                var g = new Goal { Holder = r.ReadUInt16(), Target = r.ReadUInt16(), Type = r.ReadString(), Expires = r.ReadInt32() };
                if (KnownWarGoal(g.Type, "a war goal held")) goals.Add(g);
            }

            n = r.ReadInt32();
            for (int i = 0; i < n; i++)
            {
                ushort from = r.ReadUInt16(), to = r.ReadUInt16();
                var list = new List<OpinionEntry>();
                int m = r.ReadInt32();
                for (int k = 0; k < m; k++)
                {
                    var e = new OpinionEntry { Type = r.ReadString(), Value = r.ReadFP(), Decay = r.ReadFP(), Start = r.ReadInt32(), Expires = r.ReadInt32() };
                    if (Hoi4DiplomacyRules.Opinion(e.Type) != null) list.Add(e);
                    else ArchonLogger.LogWarning($"Hoi4Diplomacy: the save's opinion modifier {e.Type} ({Tag(from)} of {Tag(to)}) " +
                                                      "is no longer in the data; skipped", Channel);
                }
                if (list.Count > 0) opinions[(from, to)] = list;
            }

            n = r.ReadInt32();
            for (int i = 0; i < n; i++)
            {
                string kind = r.ReadString();
                var req = new Request { From = r.ReadUInt16(), To = r.ReadUInt16(), War = r.ReadInt32(), Day = r.ReadInt32() };
                if (System.Enum.TryParse(kind, out RequestKind k)) { req.Kind = k; requests.Add(req); }
                else ArchonLogger.LogWarning($"Hoi4Diplomacy: the save's request kind {kind} is unknown; skipped", Channel);
            }
        }

        /// <summary>A save without the section (older than it): the last game's diplomacy can't stay, so it goes.
        /// The engine's pairs loaded from the save may then have no war or faction behind them.</summary>
        static void Missing()
        {
            ClearForLoad();
            ArchonLogger.LogWarning("Hoi4Diplomacy: the save has no diplomacy section; wars, factions, subjects and war goals " +
                                         "start empty (the engine's pairs from the save stay)", Channel);
        }

        /// <summary>Clears what the section holds, keeping the game state and the listeners; makes sure the rules are
        /// read, so a later Initialize for this game state doesn't set up the 1936 start over the loaded state.</summary>
        static void ClearForLoad()
        {
            var gs = Engine.ArchonEngine.Instance != null ? Engine.ArchonEngine.Instance.GameState : null;
            if (gs != null) gameState = gs;
            Hoi4DiplomacyRules.Load();
            ResetWars();
            ResetFactions();   // countryRules too
            foreach (ushort s in subjects.Keys) Hoi4.Modifiers.Hoi4Cosmetic.SubjectChanged(s);   // names by overlord go
            ResetSubjects();
            ResetPacts();
            ResetWarGoals();
            ResetOpinion();
            ResetRequests();
        }

        static void OnLoaded() => Touch();   // the screens read Version / Changed

        /// <summary>A war goal type still in the data (when the data has any: without the file every type is kept).</summary>
        static bool KnownWarGoal(string type, string what)
        {
            if (Hoi4DiplomacyRules.WarGoal(type) != null || !Hoi4DiplomacyRules.HasWarGoalTypes) return true;
            ArchonLogger.LogWarning($"Hoi4Diplomacy: the save's war goal type {type} ({what}) is no longer in the data; skipped", Channel);
            return false;
        }

        static void WriteList(BinaryWriter w, List<ushort> list)
        {
            w.Write(list.Count);
            foreach (ushort c in list) w.Write(c);
        }

        static void ReadList(BinaryReader r, List<ushort> into)
        {
            int n = r.ReadInt32();
            for (int i = 0; i < n; i++) into.Add(r.ReadUInt16());
        }
    }
}
