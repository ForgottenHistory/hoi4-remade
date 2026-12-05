using System.IO;
using Core;
using Core.Commands;

namespace Hoi4.Navy
{
    /// <summary>
    /// GAME: sail a task force to a sea province or a friendly naval base (HOI4's manual move: its organisation
    /// drops to 66%, Hoi4Navy.Sail). Destination 0 stops it where it is. Refused without a way by sea or beyond the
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
            else if (Destination != 0) Refusal = navy.PlanSail(TaskForce, Destination, out _, out _);
            return Refusal == null;
        }

        public override void Execute(GameState gameState)
        {
            var navy = Hoi4Navy.Instance;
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
}
