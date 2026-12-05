using System.Collections.Generic;
using Hoi4.Supply;
using Hoi4.Units;
using FP = Core.Data.FixedPoint64;

namespace Hoi4.Navy
{
    /// <summary>
    /// GAME: new ships (Docs/navy.md, phase 8), from production (Hoi4Production's naval lines) or a script
    /// (create_ship):
    /// - A ship comes into service at the country's deployment base: the controlled naval base of the highest level
    ///   (the lower province id on a tie). It joins the task force "Reserve" in port there, in the fleet based there
    ///   (the country's "Reserve Fleet" made there when it has none), new when there is none, on hold.
    /// - It starts green (no experience), whole, its organisation full.
    /// - Its name: the one given (a line's or the script's), else the next of its design's name group that none of
    ///   the country's ships has (Hoi4ShipDesigns.NewShipName).
    /// - A convoy goes to the convoy pool.
    /// </summary>
    public sealed partial class Hoi4Navy
    {
        public const string ReserveTaskForce = "Reserve", ReserveFleet = "Reserve Fleet";

        /// <summary>Where the country's new ships come into service (0: it controls no naval base).</summary>
        public ushort DeploymentBase(ushort country)
        {
            ushort best = 0;
            int level = 0;
            if (country == 0 || !Hoi4Ports.Available) return 0;
            foreach (ushort port in Hoi4Ports.Ports) // id order
            {
                int l = Hoi4Ports.Level(port);
                if (l > level && Hoi4Occupation.ControllerOf(gameState, port) == country) { best = port; level = l; }
            }
            return best;
        }

        /// <summary>A new ship of the design into service (or a convoy into the pool). Returns the ship, null for a
        /// convoy or when it can't come into service (no such design, no naval base).</summary>
        public Hoi4Ship Commission(ushort country, string design, string name, string why)
        {
            if (design == ConvoyDesign)
            {
                AddConvoys(country, 1);
                return null;
            }
            var d = Hoi4ShipDesigns.Get(design);
            ushort at = DeploymentBase(country);
            if (d == null || at == 0 || Units == null) return null;
            Hoi4Fleet fleet = null;
            foreach (var f in FleetsOf(country)) if (f.HomeBase == at) { fleet = f; break; }
            if (fleet == null)
            {
                fleet = new Hoi4Fleet { Id = nextFleet++, Country = country, Name = ReserveFleet, HomeBase = at };
                fleets[fleet.Id] = fleet;
            }
            Hoi4TaskForce tf = null;
            foreach (ushort u in fleet.TaskForces)
            {
                var t = TaskForce(u);
                if (t != null && t.Name == ReserveTaskForce && Units.GetUnit(u).provinceID == at && !IsMoving(u) && BattleOf(u) == null) { tf = t; break; }
            }
            if (string.IsNullOrEmpty(name))
            {
                var taken = new HashSet<string>();
                foreach (var s in ShipsOf(country)) taken.Add(s.Name);
                name = Hoi4ShipDesigns.NewShipName(d, taken);
            }
            var ship = NewShip(design, null, name, FP.Zero);
            if (tf == null)
            {
                ushort unit = Units.CreateUnit(at, country, 0, 1);
                if (unit == 0) return null;
                tf = new Hoi4TaskForce { UnitId = unit, Fleet = fleet.Id, Name = ReserveTaskForce };
                taskForces[unit] = tf;
                fleet.TaskForces.Add(unit);
            }
            ship.TaskForce = tf.UnitId;
            tf.Ships.Add(ship);
            SyncCount(tf);
            Core.Recording.SessionRecorder.Note("navy", "commissioned", country, tf.UnitId, at, 0,
                $"{ship.Name} ({d.Name}, {d.ShipType}) into service at {at}: {why}");
            return ship;
        }

        bool IsMoving(ushort unit) => Units.MovementQueue != null && Units.MovementQueue.IsUnitMoving(unit);
    }
}
