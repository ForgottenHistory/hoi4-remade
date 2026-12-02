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

    /// <summary>Leave an optional slot empty (an industrial concern): its idea is removed.</summary>
    public sealed class RemoveLawCommand : BaseCommand
    {
        public ushort CountryId;
        public int Law;

        public override bool Validate(GameState gameState) => Hoi4Laws.IsReady && Hoi4Laws.WhyNotRemove(CountryId, Law) == null;
        public override void Execute(GameState gameState) => Hoi4Laws.Remove(CountryId, Law);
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
        /// <summary>A hired advisor of the slot to fire first, hiring in their place (0: the slot has room).</summary>
        public int Replace;

        public override bool Validate(GameState gameState) =>
            Hoi4Advisors.IsReady && Hoi4Advisors.CanHire(CountryId, Character, Slot, Replace);
        public override void Execute(GameState gameState) => Hoi4Advisors.Hire(CountryId, Character, Slot, Replace);
        public override void Undo(GameState gameState) { }
        public override void Serialize(BinaryWriter w) { w.Write(CountryId); w.Write(Character); w.Write(Slot ?? ""); w.Write(Replace); }
        public override void Deserialize(BinaryReader r)
        {
            CountryId = r.ReadUInt16(); Character = r.ReadInt32(); Slot = r.ReadString(); Replace = r.ReadInt32();
        }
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
