using System.Collections.Generic;
using System.IO;
using Core;
using Core.Commands;

namespace Hoi4.Diplomacy
{
    /// <summary>The diplomatic actions as commands, for the player and the AI alike (Docs/diplomacy.md). Each
    /// validates with Hoi4Diplomacy's Can* check and carries the action out with Hoi4Diplomacy; an action another
    /// country must agree to is asked (the AI answers at once, the player through AnswerRequestCommand).</summary>
    public abstract class Hoi4DiplomacyCommand : BaseCommand
    {
        public ushort CountryId;
        public ushort Target;

        /// <summary>Why the command would fail now (null: it would not).</summary>
        public abstract string Check();

        public override bool Validate(GameState gameState) => Hoi4Diplomacy.IsReady && Check() == null;
        public override void Undo(GameState gameState) { }
        public override void Serialize(BinaryWriter w) { w.Write(CountryId); w.Write(Target); }
        public override void Deserialize(BinaryReader r) { CountryId = r.ReadUInt16(); Target = r.ReadUInt16(); }
    }

    /// <summary>Start justifying a war goal (take_state on the target's states, or the type given) against the target;
    /// the political power is paid now.</summary>
    public sealed class JustifyWarGoalCommand : Hoi4DiplomacyCommand
    {
        public string Type = "take_state";
        public List<int> States = new List<int>();
        public override string Check() => Hoi4Diplomacy.CanJustify(CountryId, Target, Type, System.Math.Max(1, States.Count));
        public override void Execute(GameState gameState) => Hoi4Diplomacy.StartJustification(CountryId, Target, Type, States);
        public override void Serialize(BinaryWriter w)
        {
            base.Serialize(w);
            w.Write(Type ?? "");
            w.Write((ushort)States.Count);
            foreach (int s in States) w.Write(s);
        }
        public override void Deserialize(BinaryReader r)
        {
            base.Deserialize(r);
            Type = r.ReadString();
            int n = r.ReadUInt16();
            States = new List<int>(n);
            for (int i = 0; i < n; i++) States.Add(r.ReadInt32());
        }
    }

    public sealed class CancelJustificationCommand : Hoi4DiplomacyCommand
    {
        public override string Check() => Hoi4Diplomacy.IsJustifying(CountryId, Target) ? null : "not justifying";
        public override void Execute(GameState gameState) => Hoi4Diplomacy.CancelJustification(CountryId, Target);
    }

    /// <summary>Declare war on the target with the war goal held on it. NoGoal (the AI war stress test only):
    /// without one, a no-CB war.</summary>
    public sealed class Hoi4DeclareWarCommand : Hoi4DiplomacyCommand
    {
        public bool NoGoal;
        public override string Check() => Hoi4Diplomacy.CanDeclareWar(CountryId, Target, needGoal: !NoGoal);
        public override void Execute(GameState gameState)
        {
            var goal = Hoi4Diplomacy.WarGoalOn(CountryId, Target);
            Hoi4Diplomacy.DeclareWar(CountryId, Target, goal?.Type, why: NoGoal && goal == null ? "stress test" : null);
        }
        public override void Serialize(BinaryWriter w) { base.Serialize(w); w.Write(NoGoal); }
        public override void Deserialize(BinaryReader r) { base.Deserialize(r); NoGoal = r.ReadBoolean(); }
    }

    /// <summary>Make peace with the target at once (a white peace: the diplomacy panel's Make Peace until peace
    /// deals exist; HOI4 itself has none). In each war with the two on opposite sides, see Hoi4Diplomacy.WhitePeace.</summary>
    public sealed class WhitePeaceCommand : Hoi4DiplomacyCommand
    {
        public override string Check() =>
            Engine.ArchonEngine.Instance?.GameState?.Diplomacy?.IsAtWar(CountryId, Target) == true ? null : "not at war";
        public override void Execute(GameState gameState) => Hoi4Diplomacy.WhitePeace(CountryId, Target);
    }

    /// <summary>Create a faction (named after the ideology's generic names; Target unused).</summary>
    public sealed class CreateFactionCommand : Hoi4DiplomacyCommand
    {
        public override string Check() => Hoi4Diplomacy.CanCreateFaction(CountryId);
        public override void Execute(GameState gameState) => Hoi4Diplomacy.CreateFaction(CountryId, null);
    }

    /// <summary>Invite the target into our faction (it answers).</summary>
    public sealed class InviteToFactionCommand : Hoi4DiplomacyCommand
    {
        public override string Check() => Hoi4Diplomacy.CanInvite(CountryId, Target);
        public override void Execute(GameState gameState) => Hoi4Diplomacy.Ask(Hoi4Diplomacy.RequestKind.FactionInvite, CountryId, Target);
    }

    /// <summary>Ask the target, a faction leader, to let us in (it answers).</summary>
    public sealed class AskToJoinFactionCommand : Hoi4DiplomacyCommand
    {
        public override string Check() => Hoi4Diplomacy.CanAskToJoin(CountryId, Target);
        public override void Execute(GameState gameState) => Hoi4Diplomacy.Ask(Hoi4Diplomacy.RequestKind.JoinFaction, CountryId, Target);
    }

    public sealed class LeaveFactionCommand : Hoi4DiplomacyCommand
    {
        public override string Check() => Hoi4Diplomacy.CanLeave(CountryId);
        public override void Execute(GameState gameState) => Hoi4Diplomacy.RemoveFromFaction(CountryId);
    }

    public sealed class KickFromFactionCommand : Hoi4DiplomacyCommand
    {
        public override string Check() => Hoi4Diplomacy.CanKick(CountryId, Target);
        public override void Execute(GameState gameState) => Hoi4Diplomacy.RemoveFromFaction(Target, kick: true);
    }

    /// <summary>Call a faction member into one of our wars (War: its id; it answers).</summary>
    public sealed class CallToArmsCommand : Hoi4DiplomacyCommand
    {
        public int War;
        Hoi4Diplomacy.War Find()
        {
            foreach (var w in Hoi4Diplomacy.Wars) if (w.Id == War) return w;
            return null;
        }
        public override string Check() => Hoi4Diplomacy.CanCallToArms(CountryId, Target, Find());
        public override void Execute(GameState gameState) => Hoi4Diplomacy.Ask(Hoi4Diplomacy.RequestKind.CallToArms, CountryId, Target, Find());
        public override void Serialize(BinaryWriter w) { base.Serialize(w); w.Write(War); }
        public override void Deserialize(BinaryReader r) { base.Deserialize(r); War = r.ReadInt32(); }
    }

    /// <summary>Guarantee the target's independence; the political power is paid now.</summary>
    public sealed class GuaranteeCommand : Hoi4DiplomacyCommand
    {
        public override string Check() => Hoi4Diplomacy.CanGuarantee(CountryId, Target);
        public override void Execute(GameState gameState)
        {
            Hoi4.Modifiers.Hoi4PoliticalPower.Add(CountryId, -Hoi4Diplomacy.GuaranteeCost(CountryId));
            Hoi4Diplomacy.Guarantee(CountryId, Target);
        }
    }

    public sealed class RevokeGuaranteeCommand : Hoi4DiplomacyCommand
    {
        public override string Check() =>
            Engine.ArchonEngine.Instance?.GameState?.Diplomacy?.IsGuaranteeing(CountryId, Target) == true ? null : "not guaranteed";
        public override void Execute(GameState gameState) => Hoi4Diplomacy.RevokeGuarantee(CountryId, Target);
    }

    /// <summary>Offer the target a non-aggression pact (it answers).</summary>
    public sealed class OfferPactCommand : Hoi4DiplomacyCommand
    {
        public override string Check() => Hoi4Diplomacy.CanOfferPact(CountryId, Target);
        public override void Execute(GameState gameState) => Hoi4Diplomacy.Ask(Hoi4Diplomacy.RequestKind.NonAggressionPact, CountryId, Target);
    }

    /// <summary>Ask the target for military access (it answers).</summary>
    public sealed class AskAccessCommand : Hoi4DiplomacyCommand
    {
        public override string Check() => Hoi4Diplomacy.CanAskAccess(CountryId, Target);
        public override void Execute(GameState gameState) => Hoi4Diplomacy.Ask(Hoi4Diplomacy.RequestKind.AskAccess, CountryId, Target);
    }

    /// <summary>Offer the target military access through our land (it answers).</summary>
    public sealed class OfferAccessCommand : Hoi4DiplomacyCommand
    {
        public override string Check() => Hoi4Diplomacy.CanAskAccess(Target, CountryId);
        public override void Execute(GameState gameState) => Hoi4Diplomacy.Ask(Hoi4Diplomacy.RequestKind.OfferAccess, CountryId, Target);
    }

    /// <summary>The player's answer to a waiting request (Index: its place in Hoi4Diplomacy.Requests).</summary>
    public sealed class AnswerRequestCommand : Hoi4DiplomacyCommand
    {
        public int Index;
        public bool Accept;
        public override string Check()
        {
            var list = Hoi4Diplomacy.Requests;
            return Index >= 0 && Index < list.Count && list[Index].To == CountryId ? null : "no such request";
        }
        public override void Execute(GameState gameState) => Hoi4Diplomacy.Answer(Index, Accept);
        public override void Serialize(BinaryWriter w) { base.Serialize(w); w.Write(Index); w.Write(Accept); }
        public override void Deserialize(BinaryReader r) { base.Deserialize(r); Index = r.ReadInt32(); Accept = r.ReadBoolean(); }
    }
}
