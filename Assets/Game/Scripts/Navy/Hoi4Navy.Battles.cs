using System.Collections.Generic;
using System.IO;
using Hoi4.SaveLoad;
using Core.Data;
using Hoi4.Map;
using FP = Core.Data.FixedPoint64;

namespace Hoi4.Navy
{
    /// <summary>A naval battle in a sea province: two sides of task forces (side 0 was caught: the defender).</summary>
    public sealed class Hoi4NavalBattle
    {
        public int Id;
        public ushort Province;
        public ulong StartTick;
        public int Hours;
        public readonly List<ushort>[] Sides = { new List<ushort>(), new List<ushort>() };
        public readonly ushort[] Country = new ushort[2];       // the side's first country (notes, results)
        public readonly int[] Sunk = new int[2], Escaped = new int[2];
        public readonly FP[] HpLost = { FP.Zero, FP.Zero };
        public readonly HashSet<ushort> Retreating = new HashSet<ushort>();
    }

    /// <summary>
    /// GAME: naval battles (Docs/navy.md, phase 5), hourly; prototyped and checked in Tools/prototypes/navy/naval_battle.py,
    /// whose docstring has every rule and its source. In short: lines of screens, capitals, carriers and submarines;
    /// carriers fight from hour 0, capitals from 6, the rest from 8; positioning from ship numbers and detection;
    /// screening (3 screens a capital, a capital a carrier) keeps torpedoes off the capitals and carriers and gives
    /// them hit chance; light guns hit the nearest line, heavy guns the first two, torpedoes what the screening lets
    /// through, depth charges revealed submarines; hit chance 10% by the ship's hit profile against the weapon's,
    /// damage by armour and piercing, 60% to HP and to organisation by the HP already lost; criticals; submarines hidden
    /// until revealed; retreat by the engagement rule (from hour 8, 20% an hour) or a ship's damage and organisation,
    /// escape over days by speed. A battle starts when a task force sailing on a spotted enemy reaches it
    /// (Hoi4Navy.Spotting.cs); others joining: the task forces at war with one side that are in the province or reach it.
    /// A task force that got away can't be caught for a day and sails home. Sunk ships are gone; ships gain experience
    /// (EXPERIENCE_FACTOR_NON_CARRIER_GAIN 0.04 x UNIT_EXPERIENCE_PER_COMBAT_HOUR 10 points an hour, carriers twice),
    /// their country navy experience (Hoi4Experience.NavalCombatHour).
    /// Convoys (a raid's, Hoi4Navy.Convoys.cs) fight in the carrier group with a hit profile of 85, never fire, run
    /// from the first hour, need 0.5 screens and 0.25 capitals each for full screening; target weights 600 (40 with
    /// light guns) from submarines, 60 (4) from other ships. Screening speeds escapes: the screen ratio for the
    /// capital and carrier groups, the carrier screening for carriers and convoys (up to +20% each).
    /// Not yet: planes and carriers' air wings, admirals, doctrines, weather and night, damaged parts, manpower, war
    /// score for ships sunk.
    /// </summary>
    public sealed partial class Hoi4Navy
    {
        enum Line { Screen, Capital, Carrier, Sub, Convoy }

        sealed class ShipFight
        {
            public int Light, Heavy, Torpedo;   // hours until the weapon fires again
            public FP Escape = FP.FromInt(-1);  // escape progress 0..1 (-1: fighting)
            public int Revealed;                // submarines: hours left revealed
            public bool Gone;                   // escaped
            public bool Escaping => Escape >= FP.Zero;
        }

        static readonly FP BaseHit = FP.FromFraction(1, 10);              // COMBAT_BASE_HIT_CHANCE
        static readonly FP MinHit = FP.FromFraction(5, 1000);             // COMBAT_MIN_HIT_CHANCE
        static readonly FP DepthHitMult = FP.FromFraction(11, 10);        // DEPTH_CHARGES_HIT_CHANCE_MULT
        static readonly FP DepthDamageMult = FP.FromFraction(7, 10);      // DEPTH_CHARGES_DAMAGE_MULT
        static readonly FP ToStrength = FP.FromFraction(6, 10);           // COMBAT_DAMAGE_TO_STR_FACTOR
        static readonly FP ScreenHitBonus = FP.FromFraction(4, 10);       // up to +40% hit chance when screened
        static readonly FP ScreenEscapeBonus = FP.FromFraction(2, 10);    // up to +20% escape speed when screened
        static readonly FP LowOrgHit = FP.Half;                           // COMBAT_LOW_ORG_HIT_CHANCE_PENALTY
        static readonly FP RetreatDecision = FP.FromFraction(2, 10);      // COMBAT_RETREAT_DECISION_CHANCE
        static readonly FP[] RetreatLost = { FP.FromInt(2), FP.FromFraction(9, 10), FP.FromFraction(6, 10), FP.FromFraction(4, 10) }; // never(2: never), low, medium, high
        static readonly FP ShipExpPerHour = FP.FromFraction(4, 1000);     // 10 x 0.04 points of NAVY_MAX_XP 100
        static readonly FP[] PierceThreshold = { FP.FromInt(2), FP.One, FP.FromFraction(75, 100), FP.Half, FP.FromFraction(1, 10), FP.Zero };
        static readonly FP[] PierceDamage = { FP.One, FP.One, FP.FromFraction(7, 10), FP.FromFraction(4, 10), FP.FromFraction(3, 10), FP.FromFraction(1, 10) };
        static readonly FP[] PierceCritical = { FP.FromInt(2), FP.One, FP.FromFraction(75, 100), FP.Half, FP.FromFraction(1, 10), FP.Zero };
        const int CapitalStart = 6, AllStart = 8, MinDuration = 8, DefenderSubsRevealed = 12, SubHide = 8, ImmuneHours = 24;

        readonly SortedDictionary<int, Hoi4NavalBattle> battles = new SortedDictionary<int, Hoi4NavalBattle>();
        readonly Dictionary<ushort, int> battleOf = new Dictionary<ushort, int>();          // task force -> battle
        readonly Dictionary<int, ShipFight> fights = new Dictionary<int, ShipFight>();      // ship id -> its state in battle
        readonly SortedDictionary<ushort, ulong> immuneUntil = new SortedDictionary<ushort, ulong>(); // got away: can't be caught until
        int nextBattle = 1;

        public IEnumerable<Hoi4NavalBattle> Battles => battles.Values;
        public bool InBattle(ushort taskForce) => battleOf.ContainsKey(taskForce);
        public Hoi4NavalBattle BattleOf(ushort taskForce) => battleOf.TryGetValue(taskForce, out int id) && battles.TryGetValue(id, out var b) ? b : null;
        /// <summary>Whether a ship is escaping a battle (or got away from one still going on).</summary>
        public bool IsEscaping(int shipId) => fights.TryGetValue(shipId, out var f) && f.Escaping;
        bool Immune(ushort taskForce) => immuneUntil.TryGetValue(taskForce, out ulong t) && gameState.Time.CurrentTick < t;

        static readonly Dictionary<string, Line> lineOfType = new Dictionary<string, Line>();

        static Line LineOf(Hoi4Ship s)
        {
            string type = s.Type ?? "";
            if (lineOfType.TryGetValue(type, out var line)) return line;
            var t = s.TypeData;
            line = t == null ? Line.Screen : t.Is("convoy") ? Line.Convoy : t.Is("submarine") ? Line.Sub : t.Is("carrier") ? Line.Carrier
                 : t.Is("capital_ship") ? Line.Capital : Line.Screen;
            lineOfType[type] = line;
            return line;
        }

        static FP Stat(Hoi4Ship s, string key) => s.DesignData != null ? s.DesignData.Stat(key) : FP.Zero;

        // --- starting and joining ----------------------------------------------------------------------------

        /// <summary>The attacker reached the target: a battle in the province (the target's if it is in one).</summary>
        void StartBattle(ushort attacker, ushort target, ushort province)
        {
            if (InBattle(attacker)) return;
            var b = BattleOf(target);
            if (b != null)
            {
                Join(b, attacker, SideOf(b, target) == 0 ? 1 : 0);
                return;
            }
            b = new Hoi4NavalBattle { Id = nextBattle++, Province = province, StartTick = gameState.Time.CurrentTick };
            battles[b.Id] = b;
            Join(b, target, 0);
            Join(b, attacker, 1);
            foreach (var s in taskForces[target].Ships)
                if (LineOf(s) == Line.Sub) fights[s.Id].Revealed = DefenderSubsRevealed; // caught: its submarines are seen
            // others at war with one side, here and free, join
            foreach (ushort u in new List<ushort>(unitOrder))
            {
                if (InBattle(u) || Immune(u) || !Units.HasUnit(u) || Units.GetUnit(u).provinceID != province) continue;
                ushort c = Units.GetUnit(u).countryID;
                if (AtWar(c, b.Country[1]) && !AtWar(c, b.Country[0])) Join(b, u, 0);
                else if (AtWar(c, b.Country[0]) && !AtWar(c, b.Country[1])) Join(b, u, 1);
            }
            Core.Recording.SessionRecorder.Note("naval", "battle", b.Country[1], attacker, province, target,
                $"battle {b.Id}: {Describe(b, 1)} against {Describe(b, 0)}");
        }

        bool AtWar(ushort a, ushort b) => a != 0 && b != 0 && gameState.Diplomacy != null && gameState.Diplomacy.IsAtWar(a, b);

        static int SideOf(Hoi4NavalBattle b, ushort tf) => b.Sides[0].Contains(tf) ? 0 : 1;

        void Join(Hoi4NavalBattle b, ushort u, int side)
        {
            if (!taskForces.TryGetValue(u, out var tf)) return;
            b.Sides[side].Add(u);
            if (b.Country[side] == 0) b.Country[side] = Units.GetUnit(u).countryID;
            battleOf[u] = b.Id;
            if (Units.MovementQueue.IsUnitMoving(u)) Units.MovementQueue.CancelMovement(u);
            foreach (var s in tf.Ships) fights[s.Id] = new ShipFight();
            if (b.Hours > 0)
                Core.Recording.SessionRecorder.Note("naval", "join", Units.GetUnit(u).countryID, u, b.Province, 0, $"joins battle {b.Id} on side {side}");
        }

        string Describe(Hoi4NavalBattle b, int side)
        {
            int ships = 0, convoys = 0;
            foreach (ushort u in b.Sides[side])
                if (taskForces.TryGetValue(u, out var tf))
                {
                    if (IsConvoyGroup(u)) convoys += tf.Ships.Count; else ships += tf.Ships.Count;
                }
            return convoys > 0 && ships == 0 ? $"{Tag(b.Country[side])} {convoys} convoys" // a raid (report.py tells them apart by this)
                 : $"{Tag(b.Country[side])} {b.Sides[side].Count} task force(s), {ships} ships" + (convoys > 0 ? $", {convoys} convoys" : "");
        }

        // --- the hour -----------------------------------------------------------------------------------------

        readonly List<Hoi4Ship>[] present = { new List<Hoi4Ship>(), new List<Hoi4Ship>() };
        readonly List<(int side, Hoi4Ship ship)> order = new List<(int, Hoi4Ship)>();
        readonly List<Hoi4Ship> candidates = new List<Hoi4Ship>();
        readonly List<FP> weights = new List<FP>();

        /// <summary>Hourly, from SimulateHour: every battle fights an hour.</summary>
        void SimulateBattles()
        {
            if (battles.Count == 0) return;
            foreach (var b in new List<Hoi4NavalBattle>(battles.Values)) BattleHour(b);
        }

        void Gather(Hoi4NavalBattle b)
        {
            for (int side = 0; side < 2; side++)
            {
                present[side].Clear();
                foreach (ushort u in b.Sides[side])
                    if (taskForces.TryGetValue(u, out var tf))
                        foreach (var s in tf.Ships)
                            if (s.Strength > FP.Zero && fights.TryGetValue(s.Id, out var f) && !f.Gone) present[side].Add(s);
            }
        }

        void BattleHour(Hoi4NavalBattle b)
        {
            Gather(b);
            if (present[0].Count == 0 || present[1].Count == 0 || !AtWar(b.Country[0], b.Country[1]))
            {
                EndBattle(b);
                return;
            }
            var rng = new DeterministicRandom((uint)(gameState.Time.CurrentTick * 2654435761u) ^ (uint)(b.Id * 40503 + 17));
            FP[] pos = { Positioning(present[0], present[1]), Positioning(present[1], present[0]) };
            var scr = new (FP screen, FP carrier)[2] { Screening(present[0], pos[0]), Screening(present[1], pos[1]) };

            order.Clear();
            for (int side = 0; side < 2; side++) foreach (var s in present[side]) order.Add((side, s));
            for (int i = order.Count - 1; i > 0; i--)
            {
                int j = rng.NextInt(i + 1);
                (order[i], order[j]) = (order[j], order[i]);
            }
            foreach (var (side, s) in order)
            {
                if (s.Strength <= FP.Zero || !Active(b, s)) continue;
                var f = fights[s.Id];
                if (f.Light > 0) f.Light--; else Fire(b, s, side, Weapon.Light, pos, scr, ref rng);
                if (f.Heavy > 0) f.Heavy--; else Fire(b, s, side, Weapon.Heavy, pos, scr, ref rng);
                if (f.Torpedo > 0) f.Torpedo--; else Fire(b, s, side, Weapon.Torpedo, pos, scr, ref rng);
            }
            // submarines hide again, or are found
            for (int side = 0; side < 2; side++)
                foreach (var s in present[side])
                {
                    if (LineOf(s) != Line.Sub || s.Strength <= FP.Zero) continue;
                    var f = fights[s.Id];
                    if (f.Revealed > 0) f.Revealed--;
                    else Reveal(s, present[1 - side], pos[1 - side], false, ref rng);
                }
            // experience (convoys have none)
            for (int side = 0; side < 2; side++)
            {
                int fighting = 0;
                foreach (var s in present[side])
                {
                    var line = LineOf(s);
                    if (s.Strength <= FP.Zero || line == Line.Convoy) continue;
                    fighting++;
                    s.Experience = FP.Min(FP.One, s.Experience + (line == Line.Carrier ? ShipExpPerHour * FP.FromInt(2) : ShipExpPerHour));
                }
                if (fighting > 0) Hoi4.Units.Hoi4Experience.NavalCombatHour(b.Country[side], fighting);
            }
            Sink(b);
            Retreats(b, scr, ref rng);
            b.Hours++;
            Gather(b);
            if (present[0].Count == 0 || present[1].Count == 0) EndBattle(b);
        }

        bool Active(Hoi4NavalBattle b, Hoi4Ship s)
        {
            var f = fights[s.Id];
            if (f.Escaping || s.Organisation <= FP.Zero) return false;
            var line = LineOf(s);
            if (line == Line.Convoy) return false; // offensive_weapons = no
            return line == Line.Carrier || (line == Line.Capital ? b.Hours >= CapitalStart : b.Hours >= AllStart);
        }

        static FP MeanStat(List<Hoi4Ship> ships, string key)
        {
            if (ships.Count == 0) return FP.Zero;
            FP sum = FP.Zero;
            foreach (var s in ships) sum += Stat(s, key);
            return sum / FP.FromInt(ships.Count);
        }

        /// <summary>1, less 0.25 per +100% ships over the enemy (from 4 ships, at most 0.75), plus 0.01 per point of
        /// mean surface detection over the enemy's (at most 0.25); 0..1.</summary>
        static FP Positioning(List<Hoi4Ship> own, List<Hoi4Ship> foe)
        {
            FP pos = FP.One;
            if (own.Count >= 4 && foe.Count > 0 && own.Count > foe.Count)
                pos -= FP.Min(FP.FromFraction(75, 100), FP.FromFraction(25, 100) * (FP.FromInt(own.Count) / FP.FromInt(foe.Count) - FP.One));
            pos += FP.Clamp(FP.FromFraction(1, 100) * (MeanStat(own, "surface_detection") - MeanStat(foe, "surface_detection")), FP.Zero, FP.FromFraction(25, 100));
            return FP.Clamp(pos, FP.Zero, FP.One);
        }

        (FP screen, FP carrier) Screening(List<Hoi4Ship> own, FP pos)
        {
            int screens = 0, capitals = 0, carriers = 0, convoys = 0;
            foreach (var s in own)
            {
                if (s.Strength <= FP.Zero) continue;
                var line = LineOf(s);
                if (line == Line.Convoy) { convoys++; continue; } // always running: still to be screened
                if (fights[s.Id].Escaping) continue;
                switch (line)
                {
                    case Line.Screen: screens++; break;
                    case Line.Capital: capitals++; break;
                    case Line.Carrier: carriers++; break;
                }
            }
            FP f = FP.One - FP.Half * (FP.One - pos);
            // 3 screens a capital or carrier and 0.5 a convoy; a capital a carrier and 0.25 a convoy
            FP need = FP.FromInt(3 * (capitals + carriers)) + FP.Half * FP.FromInt(convoys);
            FP scr = need == FP.Zero ? FP.One : FP.Min(FP.One, FP.FromInt(screens) * f / need);
            need = FP.FromInt(carriers) + FP.FromFraction(1, 4) * FP.FromInt(convoys);
            FP car = need == FP.Zero ? FP.One : FP.Min(FP.One, FP.FromInt(capitals) * f / need);
            return (scr, car);
        }

        enum Weapon { Light, Heavy, Torpedo, Depth }

        static FP Roll(ref DeterministicRandom rng) => FP.FromInt((int)rng.NextUInt(1000000)) / FP.FromInt(1000000);

        static readonly FP ConvoyProfile = FP.FromInt(85);   // CONVOY_HIT_PROFILE

        static FP Profile(Hoi4Ship s)
        {
            if (LineOf(s) == Line.Convoy) return ConvoyProfile;
            bool sub = LineOf(s) == Line.Sub;
            FP vis = Stat(s, sub ? "sub_visibility" : "surface_visibility");
            FP mult = s.TypeData != null ? s.TypeData.HitProfileMult : FP.One;
            return FP.FromInt(100) * vis * mult / (FP.Half * Stat(s, "naval_speed") + FP.FromInt(20));
        }

        static FP WeaponProfile(Weapon w) => w == Weapon.Light ? FP.FromInt(45) : w == Weapon.Heavy ? FP.FromInt(70) : FP.FromInt(100);

        void Fire(Hoi4NavalBattle b, Hoi4Ship s, int side, Weapon slot, FP[] pos, (FP screen, FP carrier)[] scr, ref DeterministicRandom rng)
        {
            var foe = present[1 - side];
            Weapon w = slot;
            FP attack;
            if (slot == Weapon.Light && Stat(s, "sub_attack") > FP.Zero && AnyRevealedSub(foe))
            {
                w = Weapon.Depth;
                attack = Stat(s, "sub_attack");
            }
            else attack = Stat(s, slot == Weapon.Light ? "lg_attack" : slot == Weapon.Heavy ? "hg_attack" : "torpedo_attack");
            if (attack <= FP.Zero) return;
            Targets(s, w, foe, scr[1 - side], ref rng);
            var t = Pick(w, LineOf(s) == Line.Sub, ref rng);
            if (t == null) return;
            var f = fights[s.Id];
            if (slot == Weapon.Torpedo) f.Torpedo = 3; else if (slot == Weapon.Heavy) f.Heavy = 0; else f.Light = 0; // every 4 hours, every hour
            var line = LineOf(s);
            if (line == Line.Sub && w == Weapon.Torpedo) Reveal(s, foe, pos[side == 0 ? 1 : 0], true, ref rng);

            FP hit = BaseHit;
            if (w == Weapon.Light) hit *= FP.One + Stat(s, "naval_light_gun_hit_chance_factor");
            else if (w == Weapon.Heavy) hit *= FP.One + Stat(s, "naval_heavy_gun_hit_chance_factor");
            else if (w == Weapon.Torpedo) hit *= FP.One + Stat(s, "naval_torpedo_hit_chance_factor");
            else hit *= DepthHitMult;
            if (line == Line.Capital || line == Line.Carrier) hit *= FP.One + ScreenHitBonus * scr[side].screen;
            if (s.MaxOrganisation > FP.Zero) hit *= FP.One - LowOrgHit * (FP.One - s.Organisation / s.MaxOrganisation);
            FP ratio = Profile(t) / WeaponProfile(w);
            hit *= FP.Min(FP.One, ratio * ratio);
            hit = FP.Max(MinHit, hit);
            if (Roll(ref rng) >= hit) return;

            FP dmg = attack * (FP.One - FP.Half * (FP.One - pos[side]));
            FP critF = FP.One;
            if (w == Weapon.Light || w == Weapon.Heavy)
            {
                FP pierce = Stat(s, w == Weapon.Light ? "lg_armor_piercing" : "hg_armor_piercing");
                FP armour = Stat(t, "armor_value");
                FP r = armour > FP.Zero ? pierce / armour : FP.FromInt(99);
                int i = 0;
                while (i < PierceThreshold.Length - 1 && r < PierceThreshold[i]) i++;
                dmg *= PierceDamage[i];
                critF = PierceCritical[i];
            }
            else if (w == Weapon.Torpedo) dmg *= FP.One - Stat(t, "naval_torpedo_damage_reduction_factor");
            else dmg *= DepthDamageMult;
            dmg *= FP.One + FP.Half * (Roll(ref rng) - FP.FromFraction(5, 100)); // -2.5% .. +47.5%
            if (w == Weapon.Torpedo)
            {
                if (Roll(ref rng) < FP.FromFraction(1, 10) * (FP.One + Stat(t, "naval_torpedo_enemy_critical_chance_factor"))) dmg *= FP.FromInt(2);
            }
            else
            {
                FP unrel = FP.One - Stat(t, "reliability");
                if (Roll(ref rng) < FP.FromFraction(5, 100) * critF * unrel) dmg *= FP.One + FP.FromInt(4) * unrel;
            }
            FP before = t.MaxStrength > FP.Zero ? t.Strength / t.MaxStrength : FP.One;
            FP hp = ToStrength * dmg;
            b.HpLost[1 - side] += FP.Min(hp, t.Strength);
            t.Strength -= hp;
            t.Organisation = FP.Max(FP.Zero, t.Organisation - dmg * (FP.One - before));
            if (t.Strength <= FP.Zero && LineOf(t) != Line.Convoy) // convoys: counted by the raid (convoy raid_end)
                Core.Recording.SessionRecorder.Note("naval", "sunk", Units.GetUnit(t.TaskForce).countryID, t.TaskForce, b.Province, s.TaskForce,
                    $"{t.Name} ({t.Type}) sunk by {s.Name} ({w.ToString().ToLowerInvariant()}), battle {b.Id} hour {b.Hours}");
        }

        bool AnyRevealedSub(List<Hoi4Ship> foe)
        {
            foreach (var t in foe)
                if (t.Strength > FP.Zero && LineOf(t) == Line.Sub && fights[t.Id].Revealed > 0) return true;
            return false;
        }

        /// <summary>The enemies a weapon can aim at (see the class summary) into candidates.</summary>
        void Targets(Hoi4Ship s, Weapon w, List<Hoi4Ship> foe, (FP screen, FP carrier) foeScreen, ref DeterministicRandom rng)
        {
            candidates.Clear();
            bool hasScreen = false, hasCapital = false, hasCarrier = false;
            foreach (var t in foe)
            {
                if (t.Strength <= FP.Zero) continue;
                switch (LineOf(t))
                {
                    case Line.Screen: hasScreen = true; break;
                    case Line.Capital: hasCapital = true; break;
                    case Line.Carrier: case Line.Convoy: hasCarrier = true; break;
                }
            }
            bool screens, capitals, carriers;
            var line = LineOf(s);
            if (w == Weapon.Depth)
            {
                foreach (var t in foe)
                    if (t.Strength > FP.Zero && LineOf(t) == Line.Sub && fights[t.Id].Revealed > 0) candidates.Add(t);
                return;
            }
            if (w == Weapon.Light)
            {
                // the nearest line only; a carrier's guns don't aim at carriers
                screens = hasScreen;
                capitals = !hasScreen && hasCapital;
                carriers = !hasScreen && !hasCapital && hasCarrier && line != Line.Carrier;
            }
            else if (w == Weapon.Heavy)
            {
                int n = 0;
                screens = hasScreen && n++ < 2;
                capitals = hasCapital && n++ < 2;
                carriers = hasCarrier && n++ < 2;
            }
            else
            {
                int engage = taskForces.TryGetValue(s.TaskForce, out var tf) ? tf.Engagement : 2;
                bool sub = line == Line.Sub;
                screens = !sub || engage >= 3;
                capitals = carriers = false;
                if (!sub || engage >= 2)
                    if (Roll(ref rng) >= foeScreen.screen)
                    {
                        capitals = true;
                        carriers = Roll(ref rng) >= foeScreen.carrier;
                    }
            }
            foreach (var t in foe)
            {
                if (t.Strength <= FP.Zero) continue;
                var tl = LineOf(t);
                if ((tl == Line.Screen && screens) || (tl == Line.Capital && capitals) || ((tl == Line.Carrier || tl == Line.Convoy) && carriers))
                    candidates.Add(t);
            }
        }

        Hoi4Ship Pick(Weapon w, bool fromSub, ref DeterministicRandom rng)
        {
            if (candidates.Count == 0) return null;
            weights.Clear();
            FP total = FP.Zero;
            bool light = w == Weapon.Light;
            foreach (var t in candidates)
            {
                int bw;
                switch (LineOf(t))
                {
                    case Line.Capital: bw = light ? 2 : 30; break;
                    case Line.Screen: bw = light ? 6 : 3; break;
                    case Line.Carrier: bw = light ? 1 : 15; break;
                    case Line.Convoy: bw = fromSub ? (light ? 40 : 600) : (light ? 4 : 60); break;
                    default: bw = 4; break;
                }
                FP wt = FP.FromInt(bw) * (FP.Two - t.Strength / t.MaxStrength);
                wt *= fights[t.Id].Escaping ? FP.Half : FP.FromFraction(3, 2);
                weights.Add(wt);
                total += wt;
            }
            FP roll = Roll(ref rng) * total;
            for (int i = 0; i < candidates.Count; i++)
            {
                roll -= weights[i];
                if (roll < FP.Zero) return candidates[i];
            }
            return candidates[candidates.Count - 1];
        }

        /// <summary>A hidden submarine is found (firing, or by the enemy's sub detection each hour).</summary>
        void Reveal(Hoi4Ship sub, List<Hoi4Ship> foe, FP foePos, bool firing, ref DeterministicRandom rng)
        {
            FP det = MeanStat(foe, "sub_detection");
            if (det <= FP.Zero) return;
            FP chance = det * FP.FromFraction(65, 1000) * (firing ? FP.FromFraction(11, 10) : FP.One)
                        / FP.Max(FP.FromInt(100) - Stat(sub, "sub_visibility"), FP.FromFraction(1, 10));
            chance *= FP.Two - foePos;
            if (Roll(ref rng) < chance) fights[sub.Id].Revealed = SubHide;
        }

        /// <summary>Ships at 0 HP go down.</summary>
        void Sink(Hoi4NavalBattle b)
        {
            for (int side = 0; side < 2; side++)
                foreach (ushort u in b.Sides[side])
                {
                    if (!taskForces.TryGetValue(u, out var tf)) continue;
                    int before = tf.Ships.Count;
                    for (int i = tf.Ships.Count - 1; i >= 0; i--)
                        if (tf.Ships[i].Strength <= FP.Zero)
                        {
                            fights.Remove(tf.Ships[i].Id);
                            tf.Ships.RemoveAt(i);
                        }
                    if (tf.Ships.Count != before)
                    {
                        b.Sunk[side] += before - tf.Ships.Count;
                        ConvoySunk(u, before - tf.Ships.Count);
                        if (tf.Ships.Count == 0 && IsConvoyGroup(u)) ConvoyGroupDone(u); // every convoy went down
                        else SyncCount(tf); // an empty task force is gone
                    }
                }
            for (int side = 0; side < 2; side++)
                b.Sides[side].RemoveAll(u =>
                {
                    if (taskForces.ContainsKey(u)) return false;
                    battleOf.Remove(u);
                    spotting.Remove(u);
                    return true;
                });
            DropEmptyFleets();
        }

        void Retreats(Hoi4NavalBattle b, (FP screen, FP carrier)[] scr, ref DeterministicRandom rng)
        {
            bool decide = b.Hours >= MinDuration; // before, only convoys run
            Gather(b);
            for (int side = 0; side < 2; side++)
            {
                var foe = present[1 - side];
                foreach (ushort u in new List<ushort>(b.Sides[side]))
                {
                    if (!taskForces.TryGetValue(u, out var tf)) continue;
                    var own = new List<Hoi4Ship>();
                    foreach (var s in tf.Ships) if (!fights[s.Id].Gone) own.Add(s);
                    if (own.Count == 0) continue;
                    bool convoys = IsConvoyGroup(u);
                    if (!decide && !convoys) continue;
                    if (decide && !convoys && !b.Retreating.Contains(u))
                    {
                        FP mine = StrengthAgainst(own, foe), theirs = StrengthAgainst(foe, own);
                        int rule = System.Math.Clamp(tf.Engagement, 0, Aggression.Length - 1);
                        if ((mine <= FP.Zero || theirs > mine * Aggression[rule]) && Roll(ref rng) < RetreatDecision)
                        {
                            b.Retreating.Add(u);
                            Core.Recording.SessionRecorder.Note("naval", "retreat", Units.GetUnit(u).countryID, u, b.Province, 0,
                                $"retreats from battle {b.Id} ({mine.ToFloat():0} against {theirs.ToFloat():0})");
                        }
                    }
                    bool all = b.Retreating.Contains(u);
                    FP lostAt = RetreatLost[System.Math.Clamp(tf.RepairPriority, 0, RetreatLost.Length - 1)];
                    int gone = 0;
                    foreach (var s in own)
                    {
                        var f = fights[s.Id];
                        var line = LineOf(s);
                        if (!f.Escaping && line == Line.Convoy)
                        {
                            f.Escape = FP.Zero; // convoys run from the first hour
                            continue;
                        }
                        if (!f.Escaping)
                        {
                            FP limit = line == Line.Capital || line == Line.Carrier ? FP.Min(FP.One, lostAt * FP.Two) : lostAt;
                            FP lost = s.MaxStrength > FP.Zero ? FP.One - s.Strength / s.MaxStrength : FP.Zero;
                            if (all || s.Organisation <= FP.Zero || lost >= limit) f.Escape = FP.Zero;
                            continue;
                        }
                        // daily escape speed, an hour of it
                        FP speed = FP.FromFraction(5, 100) + FP.FromFraction(5, 1000) * Stat(s, "naval_speed")
                                   + FP.Min(FP.Half, FP.FromFraction(15, 1000) * FP.FromInt(b.Hours) / FP.FromInt(24));
                        if (line == Line.Sub) speed += f.Revealed > 0 ? FP.FromFraction(1, 10) : FP.FromFraction(35, 100);
                        if (line == Line.Capital || line == Line.Carrier || line == Line.Convoy) speed *= FP.One + ScreenEscapeBonus * scr[side].screen;
                        if (line == Line.Carrier || line == Line.Convoy) speed *= FP.One + ScreenEscapeBonus * scr[side].carrier;
                        f.Escape += speed / FP.FromInt(24);
                        if (f.Escape >= FP.One)
                        {
                            f.Gone = true;
                            b.Escaped[side]++;
                            gone++;
                        }
                    }
                    // a task force whose ships all got away leaves the battle
                    bool left = true;
                    foreach (var s in tf.Ships) if (!fights[s.Id].Gone) { left = false; break; }
                    if (left) Leave(b, u, true);
                }
            }
        }

        /// <summary>A task force leaves its battle: got away (immune for a day, home to repair) or the battle ended.</summary>
        void Leave(Hoi4NavalBattle b, ushort u, bool escaped)
        {
            b.Sides[0].Remove(u);
            b.Sides[1].Remove(u);
            b.Retreating.Remove(u);
            battleOf.Remove(u);
            if (!taskForces.TryGetValue(u, out var tf)) return;
            foreach (var s in tf.Ships) fights.Remove(s.Id);
            if (IsConvoyGroup(u))
            {
                ConvoyGroupDone(u); // back to the pool, the damaged may sink
                return;
            }
            tf.Target = 0;
            // what was spotting it lost it
            var lost = new List<ushort>();
            foreach (var kv in spotting) if (kv.Value.target == u) lost.Add(kv.Key);
            foreach (ushort s in lost) spotting.Remove(s);
            if (!escaped) return;
            immuneUntil[u] = gameState.Time.CurrentTick + ImmuneHours;
            Core.Recording.SessionRecorder.Note("naval", "escaped", Units.GetUnit(u).countryID, u, b.Province, 0,
                $"got away from battle {b.Id}: {(HpShare(tf) * FP.FromInt(100)).ToInt()}% HP");
            SendHome(tf, "after battle");
        }

        /// <summary>Home (or the nearest friendly base) to repair.</summary>
        void SendHome(Hoi4TaskForce tf, string why)
        {
            ushort u = tf.UnitId;
            if (!Units.HasUnit(u) || InPort(u)) return;
            var unit = Units.GetUnit(u);
            var fleet = Fleet(tf.Fleet);
            List<ushort> path = null;
            if (fleet != null && Sea.FriendlyPort(unit.countryID, fleet.HomeBase) && PlanSail(u, fleet.HomeBase, out path, out _) == null) { }
            else if (Sea.DistanceToBase(unit.countryID, unit.provinceID, out ushort nearest) >= 0 && nearest != 0)
                PlanSail(u, nearest, out path, out _);
            if (path == null || path.Count < 2) return;
            tf.Repairing = HpShare(tf) < FP.One;
            Sail(u, path, false, $"home {why}: {(HpShare(tf) * FP.FromInt(100)).ToInt()}% HP");
        }

        void EndBattle(Hoi4NavalBattle b)
        {
            Gather(b);
            int winner = present[0].Count > 0 && present[1].Count == 0 ? 0 : present[1].Count > 0 && present[0].Count == 0 ? 1 : -1;
            Core.Recording.SessionRecorder.Note("naval", "battle_end", b.Country[winner < 0 ? 1 : winner], 0, b.Province, b.Country[winner < 0 ? 0 : 1 - winner],
                $"battle {b.Id} over after {b.Hours} h: " + (winner < 0 ? "no one held the sea" : $"{Tag(b.Country[winner])} held the sea") +
                $"; sunk {Tag(b.Country[0])} {b.Sunk[0]}, {Tag(b.Country[1])} {b.Sunk[1]}; escaped {b.Escaped[0]} and {b.Escaped[1]}" +
                $"; HP lost {b.HpLost[0].ToFloat():0} and {b.HpLost[1].ToFloat():0}");
            for (int side = 0; side < 2; side++)
                foreach (ushort u in new List<ushort>(b.Sides[side]))
                {
                    bool escaping = false;
                    if (taskForces.TryGetValue(u, out var tf))
                        foreach (var s in tf.Ships) if (fights.TryGetValue(s.Id, out var f) && f.Escaping) escaping = true;
                    Leave(b, u, escaping || side != winner && winner >= 0);
                }
            battles.Remove(b.Id);
        }

        /// <summary>Daily: forget escapes whose day is over.</summary>
        void PruneImmune()
        {
            if (immuneUntil.Count == 0) return;
            ulong now = gameState.Time.CurrentTick;
            var old = new List<ushort>();
            foreach (var kv in immuneUntil) if (kv.Value <= now || !taskForces.ContainsKey(kv.Key)) old.Add(kv.Key);
            foreach (ushort u in old) immuneUntil.Remove(u);
        }

        void ClearBattles()
        {
            battles.Clear();
            battleOf.Clear();
            fights.Clear();
            immuneUntil.Clear();
        }

        // --- save ----------------------------------------------------------------------------------------------

        void SaveBattles(BinaryWriter w)
        {
            w.Write(nextBattle);
            w.Write(battles.Count);
            foreach (var kvb in battles.InKeyOrder())
            {
                var b = kvb.Value;
                w.Write(b.Id); w.Write(b.Province); w.Write(b.StartTick); w.Write(b.Hours);
                for (int side = 0; side < 2; side++)
                {
                    w.Write(b.Country[side]); w.Write(b.Sunk[side]); w.Write(b.Escaped[side]); w.Write(b.HpLost[side].RawValue);
                    w.Write(b.Sides[side].Count);
                    foreach (ushort u in b.Sides[side])
                    {
                        w.Write(u);
                        w.Write(b.Retreating.Contains(u));
                        var ships = taskForces.TryGetValue(u, out var tf) ? tf.Ships : new List<Hoi4Ship>();
                        w.Write(ships.Count);
                        foreach (var s in ships)
                        {
                            var f = fights.TryGetValue(s.Id, out var x) ? x : new ShipFight();
                            w.Write(s.Id); w.Write(f.Light); w.Write(f.Heavy); w.Write(f.Torpedo);
                            w.Write(f.Escape.RawValue); w.Write(f.Revealed); w.Write(f.Gone);
                        }
                    }
                }
            }
            w.Write(immuneUntil.Count);
            foreach (var kv in immuneUntil.InKeyOrder()) { w.Write(kv.Key); w.Write(kv.Value); }
        }

        void LoadBattles(BinaryReader r)
        {
            ClearBattles();
            nextBattle = r.ReadInt32();
            int n = r.ReadInt32();
            for (int i = 0; i < n; i++)
            {
                var b = new Hoi4NavalBattle { Id = r.ReadInt32(), Province = r.ReadUInt16(), StartTick = r.ReadUInt64(), Hours = r.ReadInt32() };
                for (int side = 0; side < 2; side++)
                {
                    b.Country[side] = r.ReadUInt16(); b.Sunk[side] = r.ReadInt32(); b.Escaped[side] = r.ReadInt32(); b.HpLost[side] = FP.FromRaw(r.ReadInt64());
                    int nt = r.ReadInt32();
                    for (int j = 0; j < nt; j++)
                    {
                        ushort u = r.ReadUInt16();
                        if (r.ReadBoolean()) b.Retreating.Add(u);
                        b.Sides[side].Add(u);
                        battleOf[u] = b.Id;
                        int ns = r.ReadInt32();
                        for (int k = 0; k < ns; k++)
                            fights[r.ReadInt32()] = new ShipFight
                            {
                                Light = r.ReadInt32(), Heavy = r.ReadInt32(), Torpedo = r.ReadInt32(),
                                Escape = FP.FromRaw(r.ReadInt64()), Revealed = r.ReadInt32(), Gone = r.ReadBoolean(),
                            };
                    }
                }
                battles[b.Id] = b;
            }
            int m = r.ReadInt32();
            for (int i = 0; i < m; i++) immuneUntil[r.ReadUInt16()] = r.ReadUInt64();
        }
    }
}
