using System.IO;
using Core;
using Core.Commands;

namespace Hoi4.Decisions
{
    /// <summary>Take a decision (Decision: its index in Hoi4Decisions; Target: the target country, 0 when untargeted),
    /// or complete a selectable mission. The cost is paid and complete_effect runs here, inside the command.</summary>
    public sealed class TakeDecisionCommand : BaseCommand
    {
        public ushort CountryId;
        public int Decision;
        public ushort Target;

        public override bool Validate(GameState gameState) =>
            CountryId != 0 && Hoi4Decisions.Instance != null && Hoi4Decisions.Instance.IsReady
            && Hoi4Decisions.Instance.CanTake(CountryId, Decision, Target);

        public override void Execute(GameState gameState) => Hoi4Decisions.Instance.Take(CountryId, Decision, Target);
        public override void Undo(GameState gameState) { }
        public override void Serialize(BinaryWriter w) { w.Write(CountryId); w.Write(Decision); w.Write(Target); }
        public override void Deserialize(BinaryReader r) { CountryId = r.ReadUInt16(); Decision = r.ReadInt32(); Target = r.ReadUInt16(); }
    }
}
