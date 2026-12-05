using System.Collections.Generic;

namespace Hoi4.Navy
{
    /// <summary>
    /// GAME: organising task forces and fleets (Docs/navy.md, phase 9; the player's fleet view will use the same):
    /// - Split: ships of a task force into a new one in the same place and fleet, on hold with the old one's rules
    ///   (HOI4's detached task force). Not while it sails or fights.
    /// - Merge: task forces in the same place into one (the first keeps its name, mission and fleet). Not while one
    ///   of them sails or fights.
    /// - Assign: a task force into another fleet of its country, or a new fleet based at a friendly naval base. A
    ///   fleet left without task forces goes.
    /// Orders through SplitTaskForceCommand, MergeTaskForcesCommand and AssignTaskForceCommand.
    /// </summary>
    public sealed partial class Hoi4Navy
    {
        /// <summary>The countries with fleets, in id order.</summary>
        public List<ushort> FleetCountries()
        {
            var set = new SortedSet<ushort>();
            foreach (var f in fleets.Values) set.Add(f.Country);
            return new List<ushort>(set);
        }

        /// <summary>Whether a task force stands still and out of battle (it may be split, merged, given new orders).</summary>
        public bool IsStill(ushort unitId) =>
            Units != null && Units.HasUnit(unitId) && !IsMoving(unitId) && BattleOf(unitId) == null;

        public string CheckSplit(ushort country, ushort unitId, List<int> ships)
        {
            var tf = TaskForce(unitId);
            if (tf == null || CountryOf(unitId) != country || country == 0) return "not this country's task force";
            if (!IsStill(unitId)) return "it is sailing or fighting";
            if (ships == null || ships.Count == 0) return "no ships";
            if (ships.Count >= tf.Ships.Count) return "a task force keeps at least one ship";
            var have = new HashSet<int>();
            foreach (var s in tf.Ships) have.Add(s.Id);
            var seen = new HashSet<int>();
            foreach (int id in ships)
                if (!have.Contains(id) || !seen.Add(id)) return $"ship {id} isn't in it";
            return null;
        }

        /// <summary>The ships into a new task force where the old one is (0: refused). Name null: "Task Force N".</summary>
        public ushort SplitTaskForce(ushort country, ushort unitId, List<int> ships, string name)
        {
            if (CheckSplit(country, unitId, ships) != null) return 0;
            var tf = TaskForce(unitId);
            var at = Units.GetUnit(unitId).provinceID;
            ushort unit = Units.CreateUnit(at, country, 0, (ushort)ships.Count);
            if (unit == 0) return 0;
            var made = new Hoi4TaskForce
            {
                UnitId = unit, Fleet = tf.Fleet, Name = string.IsNullOrEmpty(name) ? NewTaskForceName(country) : name,
                Engagement = tf.Engagement, RepairPriority = tf.RepairPriority, ExerciseToMax = tf.ExerciseToMax,
            };
            var move = new HashSet<int>(ships);
            for (int i = tf.Ships.Count - 1; i >= 0; i--)
                if (move.Contains(tf.Ships[i].Id))
                {
                    var s = tf.Ships[i];
                    tf.Ships.RemoveAt(i);
                    s.TaskForce = unit;
                    made.Ships.Insert(0, s);
                }
            taskForces[unit] = made;
            if (fleets.TryGetValue(tf.Fleet, out var f)) f.TaskForces.Add(unit);
            SyncCount(tf);
            SyncCount(made);
            Core.Recording.SessionRecorder.Note("naval", "split", country, unit, at, unitId, $"{made.Name}: {made.Ships.Count} ships from {tf.Name}");
            AssignStations(tf.Fleet);
            return unit;
        }

        public string CheckMerge(ushort country, ushort into, List<ushort> from)
        {
            if (TaskForce(into) == null || CountryOf(into) != country || country == 0) return "not this country's task force";
            if (!IsStill(into)) return "it is sailing or fighting";
            if (from == null || from.Count == 0) return "nothing to merge";
            ushort at = Units.GetUnit(into).provinceID;
            foreach (ushort u in from)
            {
                if (u == into || TaskForce(u) == null || CountryOf(u) != country) return $"task force {u} isn't this country's";
                if (!IsStill(u)) return $"task force {u} is sailing or fighting";
                if (Units.GetUnit(u).provinceID != at) return $"task force {u} isn't in the same place";
            }
            return null;
        }

        /// <summary>The task forces' ships into the first; the others go.</summary>
        public bool MergeTaskForces(ushort country, ushort into, List<ushort> from)
        {
            if (CheckMerge(country, into, from) != null) return false;
            var tf = TaskForce(into);
            int n = 0;
            foreach (ushort u in from)
            {
                var other = TaskForce(u);
                if (other == null) continue;
                foreach (var s in other.Ships) { s.TaskForce = into; tf.Ships.Add(s); n++; }
                other.Ships.Clear();
                spotting.Remove(u);
                var lost = new List<ushort>(); // what spotted or chased it now has the merged one to find
                foreach (var kv in spotting) if (kv.Value.target == u) lost.Add(kv.Key);
                foreach (ushort s in lost) spotting.Remove(s);
                foreach (var t in taskForces.Values) if (t.Target == u) t.Target = 0;
                int fleet = other.Fleet;
                SyncCount(other); // the unit and the task force go
                AssignStations(fleet);
            }
            SyncCount(tf);
            DropEmptyFleets();
            Core.Recording.SessionRecorder.Note("naval", "merge", country, into, Units.GetUnit(into).provinceID, 0, $"{tf.Name}: {n} ships from {from.Count} task forces");
            return true;
        }

        public string CheckAssign(ushort country, ushort unitId, int fleet, ushort homeBase)
        {
            var tf = TaskForce(unitId);
            if (tf == null || CountryOf(unitId) != country || country == 0) return "not this country's task force";
            if (fleet != 0)
            {
                var f = Fleet(fleet);
                if (f == null || f.Country != country) return "not this country's fleet";
                return null;
            }
            if (homeBase != 0 && (Sea == null || !Sea.FriendlyPort(country, homeBase))) return "the home base isn't a friendly naval base";
            return null;
        }

        /// <summary>The task force into the fleet (0: a new fleet of that name based at the home base, else where the
        /// country's new ships come in). Returns the fleet's id (0: refused).</summary>
        public int AssignTaskForce(ushort country, ushort unitId, int fleet, string name, ushort homeBase)
        {
            if (CheckAssign(country, unitId, fleet, homeBase) != null) return 0;
            var tf = TaskForce(unitId);
            if (fleet == 0)
            {
                if (homeBase == 0) homeBase = DeploymentBase(country);
                var made = new Hoi4Fleet { Id = nextFleet++, Country = country, Name = string.IsNullOrEmpty(name) ? $"Fleet {nextFleet - 1}" : name, HomeBase = homeBase };
                fleets[made.Id] = made;
                fleet = made.Id;
            }
            if (tf.Fleet == fleet) return fleet;
            int old = tf.Fleet;
            if (fleets.TryGetValue(old, out var from)) from.TaskForces.Remove(unitId);
            fleets[fleet].TaskForces.Add(unitId);
            tf.Fleet = fleet;
            tf.Station = 0;
            tf.Target = 0;
            Core.Recording.SessionRecorder.Note("naval", "assign", country, unitId, 0, 0, $"{tf.Name} into fleet {fleet} {fleets[fleet].Name}");
            AssignStations(old);
            AssignStations(fleet);
            KeepStation(tf);
            DropEmptyFleets();
            return fleet;
        }

        string NewTaskForceName(ushort country)
        {
            var taken = new HashSet<string>();
            foreach (var f in FleetsOf(country))
                foreach (ushort u in f.TaskForces)
                    if (taskForces.TryGetValue(u, out var t)) taken.Add(t.Name);
            for (int i = 1; ; i++)
            {
                string n = $"Task Force {i}";
                if (!taken.Contains(n)) return n;
            }
        }
    }
}
