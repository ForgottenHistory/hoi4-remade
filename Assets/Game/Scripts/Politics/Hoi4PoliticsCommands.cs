using System.IO;
using Core;
using Core.Commands;

namespace Hoi4.Politics
{
    /// <summary>Enact a law (Law: its index in Hoi4Laws): pays the cost and swaps the slot's law.</summary>
    public sealed class ChangeLawCommand : BaseCommand
    {
        public ushort CountryId;
        public int Law;

        public override bool Validate(GameState gameState) => Hoi4Laws.IsReady && Hoi4Laws.CanChange(CountryId, Law);
        public override void Execute(GameState gameState) => Hoi4Laws.Change(CountryId, Law);
        public override void Undo(GameState gameState) { }
        public override void Serialize(BinaryWriter w) { w.Write(CountryId); w.Write(Law); }
        public override void Deserialize(BinaryReader r) { CountryId = r.ReadUInt16(); Law = r.ReadInt32(); }
    }

    /// <summary>Hire an advisor (Character: the character id) in a slot (political_advisor, army_chief...).</summary>
    public sealed class HireAdvisorCommand : BaseCommand
    {
        public ushort CountryId;
        public int Character;
        public string Slot;

        public override bool Validate(GameState gameState) => Hoi4Advisors.IsReady && Hoi4Advisors.CanHire(CountryId, Character, Slot);
        public override void Execute(GameState gameState) => Hoi4Advisors.Hire(CountryId, Character, Slot);
        public override void Undo(GameState gameState) { }
        public override void Serialize(BinaryWriter w) { w.Write(CountryId); w.Write(Character); w.Write(Slot ?? ""); }
        public override void Deserialize(BinaryReader r) { CountryId = r.ReadUInt16(); Character = r.ReadInt32(); Slot = r.ReadString(); }
    }

    /// <summary>Fire an advisor from a slot.</summary>
    public sealed class FireAdvisorCommand : BaseCommand
    {
        public ushort CountryId;
        public int Character;
        public string Slot;

        public override bool Validate(GameState gameState) => Hoi4Advisors.IsReady && Hoi4Advisors.WhyNotFire(CountryId, Character, Slot) == null;
        public override void Execute(GameState gameState) => Hoi4Advisors.Fire(CountryId, Character, Slot);
        public override void Undo(GameState gameState) { }
        public override void Serialize(BinaryWriter w) { w.Write(CountryId); w.Write(Character); w.Write(Slot ?? ""); }
        public override void Deserialize(BinaryReader r) { CountryId = r.ReadUInt16(); Character = r.ReadInt32(); Slot = r.ReadString(); }
    }
}
