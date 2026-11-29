using System.IO;
using Core;
using Core.Commands;

namespace Hoi4.Events
{
    /// <summary>The player's answer to an open event (Hoi4Events.Open): the option's effect runs here, inside the
    /// command, with the event's country and sender.</summary>
    public sealed class ChooseEventOptionCommand : BaseCommand
    {
        public ushort CountryId;
        public long OpenId;
        public int Option;

        public override bool Validate(GameState gameState) =>
            CountryId != 0 && Hoi4Events.Instance != null && Hoi4Events.Instance.CanChoose(OpenId, CountryId, Option);

        public override void Execute(GameState gameState) => Hoi4Events.Instance.Choose(OpenId, Option);
        public override void Undo(GameState gameState) { }
        public override void Serialize(BinaryWriter w) { w.Write(CountryId); w.Write(OpenId); w.Write(Option); }
        public override void Deserialize(BinaryReader r) { CountryId = r.ReadUInt16(); OpenId = r.ReadInt64(); Option = r.ReadInt32(); }
    }
}
