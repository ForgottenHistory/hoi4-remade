using System.Collections.Generic;
using Hoi4.Modifiers;
using Hoi4.Scripts;

namespace Hoi4.Politics
{
    /// <summary>
    /// GAME: the AI's laws and advisors. Each AI country looks once a week (its own day and hour, three days after
    /// its decisions: Core.AI.AICadence) and does at most one thing:
    /// - A law, the one it can enact with the highest AI weight (ai_will_do) that beats both 1 and the slot's
    ///   current law's own weight. HOI4's weights push where a country should go (partial mobilisation for majors,
    ///   more conscription when men run short against factories); a plain 1 is no reason to change, so the AI
    ///   doesn't flip between equal laws. Beating the current law keeps a major on partial mobilisation (40)
    ///   rather than war economy (3), and back again a week later. The current law alone is no bar: a law that
    ///   steps up from a lower one weighs 0 once in place (extensive conscription without limited), so a plain 1
    ///   would then read as a reason to step back down.
    /// - A spirit of the Officer Corps is such a law, paid with experience: an empty spirit slot is filled as soon
    ///   as the experience is there (ours: the AI doesn't weigh it against doctrines or templates), a held spirit
    ///   replaced only by one that weighs more.
    /// - Else an advisor, when a slot is free and it keeps a reserve after paying (ReservePower, for the next law):
    ///   the hireable one with the highest weight above 0 (lowest id on ties).
    /// Runs on the host only (Hoi4Simulation); the choice reaches every machine as a command.
    /// Not modelled: HOI4's political power budget against focuses and decisions, AI strategies on laws.
    /// </summary>
    public static class Hoi4PoliticsAI
    {
        static int CycleDays => Hoi4.AI.Hoi4AIDefines.Acting.Politics.CycleDays;
        static int DayOffset => Hoi4.AI.Hoi4AIDefines.Acting.Politics.DayOffset;
        static double LawThreshold => Hoi4.AI.Hoi4AIDefines.Acting.Politics.LawThreshold;
        static double ReservePower => Hoi4.AI.Hoi4AIDefines.Acting.Politics.ReservePower;   // ours: left after hiring, so a law can follow soon

        public static void SimulateHour(int day, int hour, ushort human)
        {
            if (!Hoi4Laws.IsReady || !Hoi4Advisors.IsReady) return;
            var gameState = Engine.ArchonEngine.Instance.GameState;
            foreach (ushort country in new List<ushort>(Hoi4Script.ExistingCountries()))
            {
                if (country == human || !Core.AI.AICadence.IsDue(country + Hoi4.AI.Hoi4AIDefines.For(country).Politics.DayOffset, day, hour, Hoi4.AI.Hoi4AIDefines.For(country).Politics.CycleDays)) continue;
                using var acting = Hoi4.AI.Hoi4AIDefines.Act(country); // the AI values of this country's turn
                if (PickLaw(gameState, country)) continue;
                PickAdvisor(gameState, country);
            }
        }

        static bool PickLaw(Core.GameState gameState, ushort country)
        {
            double power = Hoi4PoliticalPower.Of(country).ToDouble();
            int best = -1;
            double bestWeight = LawThreshold;
            foreach (string slot in Hoi4Laws.Slots)
            {
                int current = Hoi4Laws.Current(country, slot);
                var laws = Hoi4Laws.LawsOf(slot);
                bool optional = laws.Count > 0 && Hoi4Laws.Law(laws[0]).Optional;
                // a country without the slot's law (none start so) keeps none; an empty optional slot (industrial
                // concern) is filled like an advisor's, keeping the reserve after paying
                if (current < 0 && !optional) continue;
                double bar = current < 0 ? 0 : -1;   // the current law's weight, asked once a candidate is affordable
                foreach (int law in laws)
                {
                    // never enacted unless allowed (CanChange), and allowed is cached: the industrial concern slot holds
                    // every country's concerns (284), each weighed in Lua for every country weekly before this
                    if (law == current || !Hoi4Laws.IsAllowed(country, law)) continue;
                    double cost = Hoi4Laws.Cost(country, law);
                    // a spirit is paid with experience, of which nothing is kept back
                    bool spirit = Hoi4Laws.Law(law).Xp >= 0;
                    double funds = spirit ? Hoi4Laws.Funds(country, law) : power;
                    if (law == current || funds < cost || (current < 0 && !spirit && power - cost < ReservePower)) continue;   // C# first
                    double w = Hoi4Script.LawChoice(Hoi4Laws.Law(law).Id).AiWeight(country);
                    // an empty spirit slot is worth filling with any spirit that weighs at all (most weigh a plain 1)
                    if (spirit && current < 0 && w > 0) w += LawThreshold;
                    if (w <= bestWeight) continue;
                    if (bar < 0) bar = System.Math.Max(0, Hoi4Script.LawChoice(Hoi4Laws.Law(current).Id).AiWeight(country));
                    if (w <= bar || !Hoi4Laws.CanChange(country, law)) continue;
                    best = law;
                    bestWeight = w;
                }
            }
            if (best < 0) return false;
            Core.Recording.SessionRecorder.Note("politics_ai", "law", country, 0, 0, 0, $"{Hoi4Laws.Law(best).Id}, weight {bestWeight:0.##}");
            return gameState.TryExecuteCommand(new ChangeLawCommand { CountryId = country, Law = best }, out _);
        }

        static void PickAdvisor(Core.GameState gameState, ushort country)
        {
            double power = Hoi4PoliticalPower.Of(country).ToDouble();
            if (power < ReservePower) return;
            int best = 0;
            string bestSlot = null;
            double bestWeight = 0;
            foreach (string slot in Hoi4Advisors.Slots)
            {
                if (Hoi4Advisors.Hired(country, slot).Count >= Hoi4Advisors.SlotCount(slot)) continue;
                foreach (int id in Hoi4Advisors.Candidates(country, slot))
                {
                    if (power - Hoi4Advisors.Cost(country, id, slot) < ReservePower) continue;
                    var role = Hoi4.Characters.Hoi4Characters.Advisor(id, slot);
                    double w = Hoi4Script.AdvisorChoice(role.Token).AiWeight(country);
                    if (w <= bestWeight) continue;   // ties: the first (lowest id)
                    if (!Hoi4Advisors.CanHire(country, id, slot)) continue;
                    best = id;
                    bestSlot = slot;
                    bestWeight = w;
                }
            }
            if (bestSlot == null) return;
            Core.Recording.SessionRecorder.Note("politics_ai", "hire", country, 0, 0, 0,
                $"{Hoi4.Characters.Hoi4Characters.Key(best)} as {bestSlot}, weight {bestWeight:0.##}");
            gameState.TryExecuteCommand(new HireAdvisorCommand { CountryId = country, Character = best, Slot = bestSlot }, out _);
        }
    }
}
