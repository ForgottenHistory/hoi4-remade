using System.IO;
using Core;
using Core.Commands;

namespace Hoi4.Navy
{
    /// <summary>
    /// GAME: sail a task force to a sea province or a friendly naval base (HOI4's manual move: the task force goes on
    /// hold, its organisation drops to 66%, Hoi4Navy.Sail). Destination 0 stops it where it is. Refused without a way by sea or beyond the
    /// task force's range (Hoi4Navy.PlanSail).
    /// </summary>
    public sealed class MoveTaskForceCommand : BaseCommand
    {
        public ushort CountryId;
        public ushort TaskForce;
        public ushort Destination;

        /// <summary>Why the last Validate refused (bridge, UI).</summary>
        public string Refusal { get; private set; }

        public override bool Validate(GameState gameState)
        {
            var navy = Hoi4Navy.Instance;
            Refusal = null;
            if (navy?.Units == null || navy.Sea == null) Refusal = "no navy";
            else if (navy.TaskForce(TaskForce) == null || navy.CountryOf(TaskForce) != CountryId || CountryId == 0) Refusal = "not this country's task force";
            else if (navy.InBattle(TaskForce)) Refusal = "in battle: set its engagement to never and it retreats";
            else if (Destination != 0) Refusal = navy.PlanSail(TaskForce, Destination, out _, out _);
            return Refusal == null;
        }

        public override void Execute(GameState gameState)
        {
            var navy = Hoi4Navy.Instance;
            navy.SetMission(TaskForce, Hoi4Navy.Hold, -1, -1, -1); // HOI4: a manual move puts the task force on hold
            if (Destination == 0)
            {
                navy.Sail(TaskForce, null, false, null);
                return;
            }
            if (navy.PlanSail(TaskForce, Destination, out var path, out int hours) != null) return;
            navy.Sail(TaskForce, path, true, $"ordered to {Destination}: {path.Count - 1} legs, {hours} h");
        }

        public override void Undo(GameState gameState) { }

        public override void Serialize(BinaryWriter w)
        {
            w.Write(CountryId);
            w.Write(TaskForce);
            w.Write(Destination);
        }

        public override void Deserialize(BinaryReader r)
        {
            CountryId = r.ReadUInt16();
            TaskForce = r.ReadUInt16();
            Destination = r.ReadUInt16();
        }
    }

    /// <summary>
    /// GAME: set task forces' mission (Hoi4Navy.Missions), engagement rule (0 never..4 always), repair priority
    /// (0 never..3 high) and whether training goes on to the most experience. Mission null and -1 leave a part as it is.
    /// </summary>
    public sealed class NavalMissionCommand : BaseCommand
    {
        public ushort CountryId;
        public System.Collections.Generic.List<ushort> TaskForces;
        public string Mission;
        public int Engagement = -1, Repair = -1, ExerciseToMax = -1;

        public string Refusal { get; private set; }

        public override bool Validate(GameState gameState)
        {
            var navy = Hoi4Navy.Instance;
            Refusal = null;
            if (navy?.Units == null) Refusal = "no navy";
            else if (TaskForces == null || TaskForces.Count == 0) Refusal = "no task forces";
            else if (Mission != null && !Hoi4Navy.IsMission(Mission)) Refusal = $"no such mission (one of {string.Join(", ", Hoi4Navy.Missions)})";
            else if (Engagement > 4 || Repair > 3) Refusal = "engagement 0..4, repair 0..3";
            else
                foreach (ushort u in TaskForces)
                    if (navy.TaskForce(u) == null || navy.CountryOf(u) != CountryId || CountryId == 0) { Refusal = $"task force {u} isn't this country's"; break; }
            return Refusal == null;
        }

        public override void Execute(GameState gameState)
        {
            foreach (ushort u in TaskForces) Hoi4Navy.Instance.SetMission(u, Mission, Engagement, Repair, ExerciseToMax);
        }

        public override void Undo(GameState gameState) { }

        public override void Serialize(BinaryWriter w)
        {
            w.Write(CountryId);
            Hoi4.Units.Hoi4CommandIo.WriteIds(w, TaskForces);
            w.Write(Mission ?? "");
            w.Write(Engagement); w.Write(Repair); w.Write(ExerciseToMax);
        }

        public override void Deserialize(BinaryReader r)
        {
            CountryId = r.ReadUInt16();
            TaskForces = Hoi4.Units.Hoi4CommandIo.ReadIds(r);
            Mission = r.ReadString();
            if (Mission.Length == 0) Mission = null;
            Engagement = r.ReadInt32(); Repair = r.ReadInt32(); ExerciseToMax = r.ReadInt32();
        }
    }

    /// <summary>GAME: set the strategic sea regions a fleet's missions cover (Hoi4Navy.SetRegions).</summary>
    public sealed class SetFleetRegionsCommand : BaseCommand
    {
        public ushort CountryId;
        public int Fleet;
        public System.Collections.Generic.List<int> Regions;

        public string Refusal { get; private set; }

        public override bool Validate(GameState gameState)
        {
            var navy = Hoi4Navy.Instance;
            var f = navy?.Fleet(Fleet);
            Refusal = null;
            if (f == null || f.Country != CountryId || CountryId == 0) Refusal = "not this country's fleet";
            else if (Regions == null) Refusal = "no regions";
            else
                foreach (int r in Regions)
                    if (System.Linq.Enumerable.Contains(Hoi4.Map.Hoi4Regions.SeaRegions, r) == false) { Refusal = $"region {r} isn't a sea region"; break; }
            return Refusal == null;
        }

        public override void Execute(GameState gameState) => Hoi4Navy.Instance.SetRegions(Fleet, Regions);

        public override void Undo(GameState gameState) { }

        public override void Serialize(BinaryWriter w)
        {
            w.Write(CountryId); w.Write(Fleet);
            w.Write(Regions?.Count ?? 0);
            if (Regions != null) foreach (int r in Regions) w.Write(r);
        }

        public override void Deserialize(BinaryReader r)
        {
            CountryId = r.ReadUInt16(); Fleet = r.ReadInt32();
            int n = r.ReadInt32();
            Regions = new System.Collections.Generic.List<int>(n);
            for (int i = 0; i < n; i++) Regions.Add(r.ReadInt32());
        }
    }

    /// <summary>GAME: plan a naval invasion (Hoi4Navy.Invasions): divisions, the departure port, the province to land in.</summary>
    public sealed class PlanInvasionCommand : BaseCommand
    {
        public ushort CountryId, Port, Target;
        public System.Collections.Generic.List<ushort> Divisions;

        /// <summary>Why the last Validate refused (bridge, UI).</summary>
        public string Refusal { get; private set; }
        /// <summary>The plan made (Execute).</summary>
        public int InvasionId { get; private set; }

        public override bool Validate(GameState gameState)
        {
            var navy = Hoi4Navy.Instance;
            Refusal = navy == null ? "no navy" : navy.CheckPlan(CountryId, Port, Target, Divisions, out _);
            return Refusal == null;
        }

        public override void Execute(GameState gameState)
        {
            var navy = Hoi4Navy.Instance;
            if (navy.CheckPlan(CountryId, Port, Target, Divisions, out ushort landing) != null) return;
            InvasionId = navy.PlanInvasion(CountryId, Port, Target, landing, Divisions).Id;
        }

        public override void Undo(GameState gameState) { }

        public override void Serialize(BinaryWriter w)
        {
            w.Write(CountryId); w.Write(Port); w.Write(Target);
            w.Write(Divisions?.Count ?? 0);
            if (Divisions != null) foreach (ushort u in Divisions) w.Write(u);
        }

        public override void Deserialize(BinaryReader r)
        {
            CountryId = r.ReadUInt16(); Port = r.ReadUInt16(); Target = r.ReadUInt16();
            int n = r.ReadInt32();
            Divisions = new System.Collections.Generic.List<ushort>(n);
            for (int i = 0; i < n; i++) Divisions.Add(r.ReadUInt16());
        }
    }

    /// <summary>GAME: launch a prepared naval invasion, or (Cancel) drop a plan not launched yet.</summary>
    public sealed class LaunchInvasionCommand : BaseCommand
    {
        public ushort CountryId;
        public int InvasionId;
        public bool Cancel;

        /// <summary>Why the last Validate refused (bridge, UI).</summary>
        public string Refusal { get; private set; }

        public override bool Validate(GameState gameState)
        {
            var inv = Hoi4Navy.Instance?.Invasion(InvasionId);
            if (inv == null || inv.Country != CountryId) Refusal = "not this country's invasion";
            else if (Cancel) Refusal = inv.Launched ? "already launched" : null;
            else Refusal = Hoi4Navy.Instance.CheckLaunch(inv, out _);
            return Refusal == null;
        }

        public override void Execute(GameState gameState)
        {
            var navy = Hoi4Navy.Instance;
            var inv = navy.Invasion(InvasionId);
            if (Cancel) { navy.CancelInvasion(InvasionId, "cancelled"); return; }
            if (navy.CheckLaunch(inv, out var path) != null) return;
            navy.LaunchInvasion(inv, path);
        }

        public override void Undo(GameState gameState) { }

        public override void Serialize(BinaryWriter w)
        {
            w.Write(CountryId); w.Write(InvasionId); w.Write(Cancel);
        }

        public override void Deserialize(BinaryReader r)
        {
            CountryId = r.ReadUInt16(); InvasionId = r.ReadInt32(); Cancel = r.ReadBoolean();
        }
    }

    /// <summary>GAME: a ship design of the country's: a hull and its modules (packed "slot=module;...", the hull's
    /// defaults for slots not named), the hull and modules researched (Hoi4ShipDesigns.CheckDesign). Role: the AI
    /// role it is made for (its production builds it for that role), null for the player's.</summary>
    public sealed class CreateShipDesignCommand : BaseCommand
    {
        public ushort CountryId;
        public string Name, Hull, Modules, Role;

        /// <summary>Why the last Validate refused (bridge, UI).</summary>
        public string Refusal { get; private set; }
        /// <summary>The design's id (Execute).</summary>
        public string DesignId { get; private set; }

        Hoi4ShipDesigns.Design Make(GameState gameState) =>
            Hoi4ShipDesigns.Make(gameState.Countries.GetCountryTag(CountryId), Name, Hull, Hoi4ShipDesigns.Unpack(Modules));

        public override bool Validate(GameState gameState)
        {
            Refusal = null;
            if (CountryId == 0 || string.IsNullOrEmpty(Name)) Refusal = "no country or name";
            else
            {
                var d = Make(gameState);
                Refusal = Hoi4ShipDesigns.CheckDesign(CountryId, d);
                var old = d != null ? Hoi4ShipDesigns.Get(d.Id) : null;
                if (Refusal == null && old != null && !old.MadeInPlay) Refusal = "a history design has that name";
            }
            return Refusal == null;
        }

        public override void Execute(GameState gameState)
        {
            var d = Hoi4ShipDesigns.Register(Make(gameState));
            if (d == null) return;
            d.Role = string.IsNullOrEmpty(Role) ? null : Role;
            DesignId = d.Id;
            if (d.Role != null) Hoi4ShipDesigns.SetRole(CountryId, d.Role, d.Id);
            Core.Recording.SessionRecorder.Note("navy", "design", CountryId, 0, 0, 0,
                $"{d.Id} ({d.ShipType}{(d.Role != null ? ", " + d.Role : "")}): {d.Hull} {Modules}");
        }

        public override void Undo(GameState gameState) { }
        public override void Serialize(BinaryWriter w) { w.Write(CountryId); w.Write(Name ?? ""); w.Write(Hull ?? ""); w.Write(Modules ?? ""); w.Write(Role ?? ""); }
        public override void Deserialize(BinaryReader r)
        {
            CountryId = r.ReadUInt16(); Name = r.ReadString(); Hull = r.ReadString(); Modules = r.ReadString();
            Role = r.ReadString();
            if (Role.Length == 0) Role = null;
        }
    }

    /// <summary>GAME: ships of a task force into a new task force where it is (Hoi4Navy.SplitTaskForce).</summary>
    public sealed class SplitTaskForceCommand : BaseCommand
    {
        public ushort CountryId, TaskForce;
        public System.Collections.Generic.List<int> Ships;
        public string Name;

        public string Refusal { get; private set; }
        /// <summary>The task force made (Execute).</summary>
        public ushort NewTaskForce { get; private set; }

        public override bool Validate(GameState gameState)
        {
            var navy = Hoi4Navy.Instance;
            Refusal = navy?.Units == null ? "no navy" : navy.CheckSplit(CountryId, TaskForce, Ships);
            return Refusal == null;
        }

        public override void Execute(GameState gameState) =>
            NewTaskForce = Hoi4Navy.Instance.SplitTaskForce(CountryId, TaskForce, Ships, Name);

        public override void Undo(GameState gameState) { }

        public override void Serialize(BinaryWriter w)
        {
            w.Write(CountryId); w.Write(TaskForce); w.Write(Name ?? "");
            w.Write(Ships?.Count ?? 0);
            if (Ships != null) foreach (int s in Ships) w.Write(s);
        }

        public override void Deserialize(BinaryReader r)
        {
            CountryId = r.ReadUInt16(); TaskForce = r.ReadUInt16(); Name = r.ReadString();
            if (Name.Length == 0) Name = null;
            int n = r.ReadInt32();
            Ships = new System.Collections.Generic.List<int>(n);
            for (int i = 0; i < n; i++) Ships.Add(r.ReadInt32());
        }
    }

    /// <summary>GAME: task forces in the same place into one (Hoi4Navy.MergeTaskForces).</summary>
    public sealed class MergeTaskForcesCommand : BaseCommand
    {
        public ushort CountryId, Into;
        public System.Collections.Generic.List<ushort> From;

        public string Refusal { get; private set; }

        public override bool Validate(GameState gameState)
        {
            var navy = Hoi4Navy.Instance;
            Refusal = navy?.Units == null ? "no navy" : navy.CheckMerge(CountryId, Into, From);
            return Refusal == null;
        }

        public override void Execute(GameState gameState) => Hoi4Navy.Instance.MergeTaskForces(CountryId, Into, From);

        public override void Undo(GameState gameState) { }

        public override void Serialize(BinaryWriter w)
        {
            w.Write(CountryId); w.Write(Into);
            Hoi4.Units.Hoi4CommandIo.WriteIds(w, From);
        }

        public override void Deserialize(BinaryReader r)
        {
            CountryId = r.ReadUInt16(); Into = r.ReadUInt16();
            From = Hoi4.Units.Hoi4CommandIo.ReadIds(r);
        }
    }

    /// <summary>GAME: a task force into another fleet of its country, or (Fleet 0) a new fleet named Name based at
    /// HomeBase (Hoi4Navy.AssignTaskForce).</summary>
    public sealed class AssignTaskForceCommand : BaseCommand
    {
        public ushort CountryId, TaskForce, HomeBase;
        public int Fleet;
        public string Name;

        public string Refusal { get; private set; }
        /// <summary>The fleet it is in now (Execute).</summary>
        public int FleetId { get; private set; }

        public override bool Validate(GameState gameState)
        {
            var navy = Hoi4Navy.Instance;
            Refusal = navy?.Units == null ? "no navy" : navy.CheckAssign(CountryId, TaskForce, Fleet, HomeBase);
            return Refusal == null;
        }

        public override void Execute(GameState gameState) =>
            FleetId = Hoi4Navy.Instance.AssignTaskForce(CountryId, TaskForce, Fleet, Name, HomeBase);

        public override void Undo(GameState gameState) { }

        public override void Serialize(BinaryWriter w)
        {
            w.Write(CountryId); w.Write(TaskForce); w.Write(HomeBase); w.Write(Fleet); w.Write(Name ?? "");
        }

        public override void Deserialize(BinaryReader r)
        {
            CountryId = r.ReadUInt16(); TaskForce = r.ReadUInt16(); HomeBase = r.ReadUInt16(); Fleet = r.ReadInt32();
            Name = r.ReadString();
            if (Name.Length == 0) Name = null;
        }
    }
}
