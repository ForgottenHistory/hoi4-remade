using System.Collections.Generic;
using System.IO;
using Core;
using Core.Loaders;
using Core.Modding;
using Newtonsoft.Json.Linq;
using FP = Core.Data.FixedPoint64;

namespace Hoi4.Navy
{
    /// <summary>
    /// GAME: HOI4 ship designs (Man the Guns), from common/hoi4_ship_designs.json5 (Tools/hoi4_ships.py: the rules for
    /// a design's stats and ship type are there). A design: its country, hull, ship type (destroyer, light_cruiser,
    /// heavy_cruiser, battle_cruiser, battleship, carrier, submarine), its stats (HP, speed, range, armour, light and
    /// heavy attack and piercing, torpedo, depth charges, anti-air, visibility, detection, cost...) and naval dominance.
    /// A ship type: its organisation, supply use, hit profile factor and HOI4 kind (screen_ship, capital_ship, carrier,
    /// submarine). Loaded once, on first use; designs made in play are added to it (Hoi4ShipDesigns.Make.cs: the
    /// rules, the AI's designs in Hoi4ShipDesigns.AI.cs).
    /// </summary>
    public static partial class Hoi4ShipDesigns
    {
        const string File = "common/hoi4_ship_designs.json5";

        public sealed class Design
        {
            public string Id, Tag, Name, Hull, Archetype, ShipType, NameGroup;
            public string Role;             // the AI role it was made for (naval_screen...), null otherwise
            public bool MadeInPlay;         // made in the game (CreateShipDesignCommand, a script): saved with the navy
            public int Year;
            public bool Obsolete;
            public FP Cost => Stat("build_cost_ic");
            public FP Dominance;
            public Dictionary<string, FP> Stats = new Dictionary<string, FP>();
            public Dictionary<string, string> Modules = new Dictionary<string, string>();

            /// <summary>A stat of the design (0 when it has none): max_strength, naval_speed, lg_attack...</summary>
            public FP Stat(string key) => Stats.TryGetValue(key, out var v) ? v : FP.Zero;
        }

        public sealed class ShipType
        {
            public string Id, Name, Hull;
            public string[] Kinds;          // screen_ship, capital_ship, carrier, submarine
            public string[] Modules = System.Array.Empty<string>(); // one of these needed (battleship armour), none: any
            public int Priority;
            public FP Organisation, Supply, HitProfileMult;

            public bool Is(string kind) => System.Array.IndexOf(Kinds, kind) >= 0;
        }

        static Dictionary<string, Design> designs;
        static Dictionary<string, ShipType> types;

        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.SubsystemRegistration)]
        static void Reset() { designs = null; types = null; ResetParts(); }

        public static bool Loaded { get { EnsureLoaded(); return designs.Count > 0; } }

        public static Design Get(string id)
        {
            EnsureLoaded();
            return id != null && designs.TryGetValue(id, out var d) ? d : null;
        }

        public static ShipType Type(string id)
        {
            EnsureLoaded();
            return id != null && types.TryGetValue(id, out var t) ? t : null;
        }

        public static IEnumerable<Design> All { get { EnsureLoaded(); return designs.Values; } }

        static FP Num(JToken t) => t != null && t.Type != JTokenType.Null ? FP.FromDouble((double)t) : FP.Zero;

        public static void EnsureLoaded()
        {
            if (designs != null) return;
            designs = new Dictionary<string, Design>();
            types = new Dictionary<string, ShipType>();
            string path = DataFileResolver.Resolve(File);
            if (!System.IO.File.Exists(path))
            {
                ArchonLogger.LogWarning($"Hoi4ShipDesigns: {File} not found (rerun Tools/hoi4_convert.py --only units)", "game_navy");
                return;
            }
            JObject root;
            try { root = Json5Loader.LoadJson5File(path); }
            catch (System.Exception e)
            {
                ArchonLogger.LogError($"Hoi4ShipDesigns: failed to read {path}: {e.Message}", "game_navy");
                return;
            }
            if (root["ship_types"] is JObject st)
                foreach (var p in st.Properties())
                {
                    var o = (JObject)p.Value;
                    var kinds = new List<string>();
                    if (o["types"] is JArray k) foreach (var x in k) kinds.Add((string)x);
                    var needs = new List<string>();
                    if (o["modules"] is JArray nm) foreach (var x in nm) needs.Add((string)x);
                    types[p.Name] = new ShipType
                    {
                        Id = p.Name, Name = (string)o["name"] ?? p.Name, Hull = (string)o["hull"], Kinds = kinds.ToArray(), Modules = needs.ToArray(),
                        Priority = (int?)o["priority"] ?? 0, Organisation = Num(o["organisation"]), Supply = Num(o["supply"]),
                        HitProfileMult = o["hit_profile_mult"] != null ? Num(o["hit_profile_mult"]) : FP.One,
                    };
                }
            if (root["designs"] is JObject ds)
                foreach (var p in ds.Properties())
                {
                    var o = (JObject)p.Value;
                    var d = new Design
                    {
                        Id = p.Name, Tag = (string)o["tag"], Name = (string)o["name"], Hull = (string)o["hull"],
                        Archetype = (string)o["archetype"], ShipType = (string)o["ship_type"], NameGroup = (string)o["name_group"],
                        Year = (int?)o["year"] ?? 0, Obsolete = (bool?)o["obsolete"] ?? false, Dominance = Num(o["dominance"]),
                    };
                    if (o["stats"] is JObject s) foreach (var x in s.Properties()) d.Stats[x.Name] = Num(x.Value);
                    if (o["modules"] is JObject m) foreach (var x in m.Properties()) d.Modules[x.Name] = (string)x.Value;
                    designs[p.Name] = d;
                }
            LoadParts(root);
            ArchonLogger.Log($"Hoi4ShipDesigns: {designs.Count} designs, {types.Count} ship types, {hulls.Count} hulls, " +
                             $"{modules.Count} modules, {nameGroups.Count} name groups, {aiGroups.Count} AI design groups", "game_navy");
        }
    }
}
