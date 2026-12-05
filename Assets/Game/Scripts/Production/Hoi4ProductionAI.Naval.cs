using System.Collections.Generic;
using Core;
using Hoi4.Navy;

namespace Hoi4.Production
{
    /// <summary>
    /// GAME: the production AI's dockyards (Docs/navy.md, phase 8), weekly with the rest of its production
    /// (Hoi4ProductionAI, each country on its own weekday), every country but the player's:
    /// - A line of its own (amount -1) whose role's design changed switches to the new design (Hoi4ShipDesigns: the
    ///   AI's designs per role); history and script lines (a set amount) build what they were given.
    /// - Free dockyards go first to convoys while the pool is short of what its sea supply routes and divisions at
    ///   sea use plus a fifth (CONVOY_MAX 15 a line), then, line by line, to the role furthest under its share:
    ///   screens 4, submarines 3, light cruisers 2, battleships and carriers 1 each once the country has 20
    ///   dockyards (HOI4's AI weighs its naval roles in ai_strategy; these are ours). A role is built only when the
    ///   country has a design for it. At most four new lines a week.
    /// Orders go through the commands (AddNavalLineCommand, SetNavalLineCommand), as the player's.
    /// </summary>
    public static partial class Hoi4ProductionAI
    {
        static readonly (string role, int weight, int minDockyards)[] NavalRoles =
        {
            ("naval_screen", 4, 0), ("naval_submarine", 3, 0), ("naval_cruiser_light", 2, 0),
            ("naval_capital_bb", 1, 20), ("naval_carrier", 1, 20),
        };
        static int NewNavalLinesPerWeek => Hoi4.AI.Hoi4AIDefines.Current.Production.NewNavalLinesPerWeek;

        static void NavalDay(GameState gameState, Hoi4Production production, ushort country)
        {
            int docks = production.Dockyards(country);
            var lines = production.NavalLines(country);
            if (docks == 0 && lines.Count == 0) return;

            // lines of its own follow their role's design
            var roleOf = new Dictionary<int, string>();
            foreach (var l in new List<NavalLine>(lines))
            {
                var d = Hoi4ShipDesigns.Get(l.Design);
                if (l.Amount != -1 || d?.Role == null) continue;
                roleOf[l.Id] = d.Role;
                var now = Hoi4ShipDesigns.RoleDesign(country, d.Role);
                if (now != null && now.Id != l.Design)
                    gameState.TryExecuteCommand(new SetNavalLineCommand { CountryId = country, LineId = l.Id, Design = now.Id }, out _);
            }

            int free = docks - production.DockyardsRequested(country);
            if (free <= 0) return;
            var navy = Hoi4Navy.Instance;
            int made = 0;
            if (navy != null)
            {
                int need = navy.TransferConvoys(country);
                foreach (var r in navy.RoutesOf(country)) need += r.Need;
                bool convoyLine = false;
                foreach (var l in lines) convoyLine |= l.Design == Hoi4Navy.ConvoyDesign;
                if (!convoyLine && navy.Convoys(country) < need + need / 5)
                {
                    int n = System.Math.Min(free, Hoi4Production.ConvoyLineCap);
                    if (Add(gameState, country, Hoi4Navy.ConvoyDesign, n)) { free -= n; made++; }
                }
            }

            // dockyards each role has now, against its share
            var have = new Dictionary<string, int>();
            foreach (var l in production.NavalLines(country))
            {
                var d = Hoi4ShipDesigns.Get(l.Design);
                string role = d?.Role ?? RoleOfType(d?.ShipType);
                if (role == null) continue;
                have.TryGetValue(role, out int h);
                have[role] = h + System.Math.Min(l.Requested, Hoi4Production.LineCap(l.Design));
            }
            while (free > 0 && made < NewNavalLinesPerWeek)
            {
                string pick = null;
                double worst = double.MaxValue;
                int total = 0;
                foreach (var (role, w, min) in NavalRoles)
                    if (docks >= min && Hoi4ShipDesigns.RoleDesign(country, role) != null) total += w;
                if (total == 0) return;
                foreach (var (role, w, min) in NavalRoles) // the role furthest under its share (list order on a tie)
                {
                    if (docks < min) continue;
                    var design = Hoi4ShipDesigns.RoleDesign(country, role);
                    if (design == null) continue;
                    have.TryGetValue(role, out int h);
                    double ratio = h / (docks * (double)w / total);
                    if (ratio < worst) { worst = ratio; pick = role; }
                }
                if (pick == null) return;
                var dd = Hoi4ShipDesigns.RoleDesign(country, pick);
                int n = System.Math.Min(free, Hoi4Production.LineCap(dd.Id));
                if (!Add(gameState, country, dd.Id, n)) return;
                have.TryGetValue(pick, out int had);
                have[pick] = had + n;
                free -= n;
                made++;
            }
        }

        static bool Add(GameState gameState, ushort country, string design, int dockyards) =>
            gameState.TryExecuteCommand(new AddNavalLineCommand { CountryId = country, Design = design, Dockyards = dockyards, Amount = 0 }, out _);

        /// <summary>The AI role a ship type counts for (history lines: Germany's Type II for its submarines).</summary>
        static string RoleOfType(string shipType)
        {
            switch (shipType)
            {
                case "destroyer": return "naval_screen";
                case "submarine": return "naval_submarine";
                case "light_cruiser": return "naval_cruiser_light";
                case "heavy_cruiser": return "naval_cruiser_heavy";
                case "battleship": case "battle_cruiser": return "naval_capital_bb";
                case "carrier": return "naval_carrier";
                default: return null;
            }
        }
    }
}
