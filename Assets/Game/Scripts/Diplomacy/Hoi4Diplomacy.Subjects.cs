using System.Collections.Generic;
using Core;
using Core.Units;
using Hoi4.Map;
using Hoi4.Units;
using FP = Core.Data.FixedPoint64;

namespace Hoi4.Diplomacy
{
    public static partial class Hoi4Diplomacy
    {
        /// <summary>A subject: its overlord, its autonomy level (common/autonomous_states) and freedom level.</summary>
        public sealed class Subject
        {
            public ushort Country, Overlord;
            public string Autonomy;
            public FP Freedom;
        }

        static readonly SortedDictionary<ushort, Subject> subjects = new SortedDictionary<ushort, Subject>();

        static void ResetSubjects() => subjects.Clear();

        /// <summary>The country as a subject (null: independent).</summary>
        public static Subject SubjectOf(ushort country) => country != 0 && subjects.TryGetValue(country, out var s) ? s : null;

        /// <summary>Every subject, in id order.</summary>
        public static IEnumerable<ushort> AllSubjects => subjects.Keys;

        /// <summary>The country's overlord (0: independent).</summary>
        public static ushort OverlordOf(ushort country) => SubjectOf(country)?.Overlord ?? 0;

        /// <summary>is_puppet: a subject whose autonomy level is a puppet one (dominions are subjects, not puppets).</summary>
        public static bool IsPuppet(ushort country)
        {
            var s = SubjectOf(country);
            if (s == null) return false;
            var level = Hoi4DiplomacyRules.AutonomyLevel(s.Autonomy);
            return level == null || level.Puppet;
        }

        /// <summary>The country's subjects, in id order.</summary>
        public static List<ushort> SubjectsOf(ushort overlord)
        {
            var list = new List<ushort>();
            if (overlord == 0) return list;
            foreach (var kv in subjects) if (kv.Value.Overlord == overlord) list.Add(kv.Key);
            return list;
        }

        /// <summary>
        /// puppet / set_autonomy: the country becomes the overlord's subject at the autonomy level (null: the
        /// default puppet). It leaves wars against its overlord, joins its overlord's faction (leaving its own) and
        /// its overlord's wars on its side. Already a subject of another: it changes hands.
        /// </summary>
        public static void MakeSubject(ushort overlord, ushort country, string autonomy, FP freedom, bool quiet = false)
        {
            if (gameState == null || overlord == 0 || country == 0 || overlord == country) return;
            if (OverlordOf(overlord) == country) Release(overlord, quiet: true); // the overlord can't be its subject's subject
            subjects[country] = new Subject
            {
                Country = country, Overlord = overlord, Autonomy = autonomy ?? "autonomy_puppet", Freedom = freedom,
            };
            Hoi4.Modifiers.Hoi4Cosmetic.SubjectChanged(country);
            foreach (var w in new List<War>(wars))
            {
                var enemies = w.EnemiesOf(overlord);
                if (enemies != null && enemies.Contains(country)) LeaveWar(w, country, "became a subject");
            }
            var faction = FactionOf(overlord);
            if (faction != null && FactionOf(country) != faction) AddToFaction(faction, country, quiet: true);
            else if (faction == null && FactionOf(country) != null) RemoveFromFaction(country, quiet: true);
            foreach (var w in new List<War>(wars))
                if (w.Has(overlord) && !w.Has(country)) Join(w, country, w.Attackers.Contains(overlord), quiet: true);
            if (quiet) return;
            Note("subject", overlord, country, $"{Tag(country)} becomes a subject of {Tag(overlord)} ({subjects[country].Autonomy})");
            SyncAlliances();
            SyncWars();
            Touch();
        }

        /// <summary>set_autonomy on an existing subject: its level changes (a new one becomes a subject).</summary>
        public static void SetAutonomy(ushort overlord, ushort country, string autonomy, FP freedom)
        {
            var s = SubjectOf(country);
            if (s == null || s.Overlord != overlord) { MakeSubject(overlord, country, autonomy, freedom); return; }
            if (autonomy != null) s.Autonomy = autonomy;
            s.Freedom = freedom;
            Hoi4.Modifiers.Hoi4Cosmetic.SubjectChanged(country);
            Note("autonomy", overlord, country, $"{Tag(country)} now {s.Autonomy}");
            Touch();
        }

        /// <summary>end_puppet / release_puppet: the subject becomes independent. It stays in the faction it is in.</summary>
        public static void Release(ushort country, bool quiet = false)
        {
            var s = SubjectOf(country);
            if (s == null) return;
            subjects.Remove(country);
            Hoi4.Modifiers.Hoi4Cosmetic.SubjectChanged(country);
            Hoi4.Events.Hoi4OnActions.Queue("on_subject_free", country, s.Overlord);   // ROOT the subject, FROM the old overlord
            if (quiet) return;
            Note("release", s.Overlord, country, $"{Tag(country)} released by {Tag(s.Overlord)}");
            SyncAlliances();
            Touch();
        }

        /// <summary>
        /// annex_country: the annexer takes all the target's land (what it controls too; land others occupy stays
        /// occupied), its divisions disband (taking its troops over isn't modelled), its subjects go free, and it
        /// leaves every faction, war and pact. War goals on it and its own go.
        /// </summary>
        public static void Annex(ushort annexer, ushort target)
        {
            if (gameState == null || annexer == 0 || target == 0 || annexer == target) return;
            var provinces = gameState.Provinces;
            int taken = 0;
            foreach (int s in Hoi4Regions.States)
                foreach (ushort p in Hoi4Regions.ProvincesOf(s))
                {
                    if (provinces.GetProvinceOwner(p) == target)
                    {
                        provinces.SetProvinceOwner(p, annexer);
                        taken++;
                        if (provinces.GetProvinceController(p) == target) provinces.SetProvinceController(p, annexer);
                    }
                    else if (provinces.GetProvinceController(p) == target) provinces.SetProvinceController(p, provinces.GetProvinceOwner(p));
                }
            var units = gameState.Units.GetCountryUnits(target);
            units.Sort();
            foreach (ushort u in units)
            {
                Hoi4Divisions.Instance?.Remove(u);
                gameState.Units.DisbandUnit(u, DestructionReason.Event);
            }
            foreach (ushort s in SubjectsOf(target)) Release(s, quiet: true);
            Release(target, quiet: true);
            RemoveFromFaction(target, quiet: true);
            LeaveWars(target, "annexed");
            RemoveAllPacts(target);
            RemoveGoalsOf(target);
            Hoi4.Events.Hoi4OnActions.Queue("on_annex", annexer, target);   // ROOT the winner, FROM the annexed
            Note("annex", annexer, target, $"{Tag(annexer)} annexes {Tag(target)}: {taken} provinces, {units.Count} divisions disbanded");
            SyncAlliances();
            SyncWars();
            Touch();
        }
    }
}
