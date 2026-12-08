using System;
using System.Collections.Generic;
using System.Collections;
using Core;
using Core.Systems;
using Core.Units;
using Hoi4.Map;
using UnityEngine;
using FP = Core.Data.FixedPoint64;

namespace Hoi4.Units
{
    /// <summary>
    /// GAME: occupation. A division that walks into a province held by a country it is at war with takes
    /// control of it: the province's controller changes, its owner does not (the engine's
    /// SetProvinceController), or of the co-belligerent holding the land it pushed from (TakerFrom). An owner's division walking back in, or any country's not at war with the owner
    /// (an ally, or a third country taking it from the occupier), hands it back to the owner. Retreating
    /// divisions only ever arrive on friendly ground, so they occupy nothing, and hold nothing either: winners
    /// walking in on a retreating division's heels take the province.
    /// The map paints an occupied province in the controller's colour, like HOI4, using
    /// a province-indexed texture (_Hoi4ControllerTex, 0 = not occupied, else the controller) read by
    /// Hoi4MapModes.hlsl.
    /// </summary>
    public sealed class Hoi4Occupation : MonoBehaviour
    {
        const int Width = 256, Rows = 256; // one texel per province ID, up to 65536
        static readonly int TexId = Shader.PropertyToID("_Hoi4ControllerTex");

        GameState gameState;
        Texture2D texture;
        float[] data;
        IDisposable[] subscriptions;
        bool dirty;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Spawn()
        {
            if (!Hoi4.Hoi4Scenes.Active) return; // not in other scenes (the engine's StarterKit scene)
            var go = new GameObject("Hoi4Occupation");
            DontDestroyOnLoad(go);
            go.AddComponent<Hoi4Occupation>();
        }

        // Every province's index in the engine's province state array (looked up once per game state)
        static GameState indexedState;
        static ushort[] indexedIds;
        static int[] stateIndex;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetIndex()
        {
            indexedState = null; indexedIds = null; stateIndex = null;
            snapState = null; snapCtrl = snapOwner = null;
        }

        // Shared whole-map read (Snapshot), valid while neither owners nor controllers change
        static GameState snapState;
        static int snapOwnership = -1, snapControl = -1;
        static ushort[] snapCtrl, snapOwner;

        /// <summary>
        /// Controller and owner of every province by province id, shared by every system that reads the whole
        /// map (battle plans, enemy AI, AI wars, movement rules): one read per change of control or ownership,
        /// not one per system per hour. The arrays are at least minSize long. READ ONLY: they are shared. A
        /// change makes new arrays, so a reference kept across a change still holds the state it was read at.
        /// </summary>
        public static void Snapshot(GameState gameState, int minSize, out ushort[] controller, out ushort[] owner)
        {
            var provinces = gameState.Provinces;
            if (snapState != gameState || snapCtrl == null || snapCtrl.Length < minSize
                || snapOwnership != provinces.OwnershipVersion || snapControl != provinces.ControlVersion)
            {
                var data = provinces.GetNativeData();
                int size = System.Math.Max(1, minSize);
                for (int i = 0; i < data.activeProvinceIds.Length; i++)
                    size = System.Math.Max(size, data.activeProvinceIds[i] + 1);
                if (snapCtrl != null && snapState == gameState) size = System.Math.Max(size, snapCtrl.Length);
                var c = new ushort[size];
                var o = new ushort[size];
                ReadAll(gameState, c, o);
                snapCtrl = c; snapOwner = o;
                snapState = gameState;
                snapOwnership = provinces.OwnershipVersion;
                snapControl = provinces.ControlVersion;
            }
            controller = snapCtrl;
            owner = snapOwner;
        }

        /// <summary>
        /// Controller (as ControllerOf) and optionally owner of every province, by province id, into arrays at
        /// least max id + 1 long. Reads the engine's province state array by cached index: calling ControllerOf
        /// for the whole map is two hash lookups per province, a whole-map read several times an hour.
        /// </summary>
        public static void ReadAll(GameState gameState, ushort[] controller, ushort[] owner = null)
        {
            var data = gameState.Provinces.GetNativeData();
            if (indexedState != gameState || indexedIds == null || indexedIds.Length != data.activeProvinceIds.Length)
            {
                var ids = new System.Collections.Generic.List<ushort>(data.activeProvinceIds.Length);
                var idx = new System.Collections.Generic.List<int>(data.activeProvinceIds.Length);
                for (int i = 0; i < data.activeProvinceIds.Length; i++)
                {
                    ushort id = data.activeProvinceIds[i];
                    if (!data.idToIndex.TryGetValue(id, out int k)) continue;
                    ids.Add(id);
                    idx.Add(k);
                }
                indexedIds = ids.ToArray();
                stateIndex = idx.ToArray();
                indexedState = gameState;
            }
            var states = data.provinceStates;
            for (int i = 0; i < indexedIds.Length; i++)
            {
                ushort id = indexedIds[i];
                if (id >= controller.Length) continue;
                var s = states[stateIndex[i]];
                controller[id] = s.controllerID != 0 ? s.controllerID : s.ownerID;
                if (owner != null && id < owner.Length) owner[id] = s.ownerID;
            }
        }

        /// <summary>Who controls the province: its controller, or its owner when none is recorded.</summary>
        public static ushort ControllerOf(GameState gameState, ushort province)
        {
            ushort controller = gameState.Provinces.GetProvinceController(province);
            return controller != 0 ? controller : gameState.Provinces.GetProvinceOwner(province);
        }

        IEnumerator Start()
        {
            while (Engine.ArchonEngine.Instance == null || Engine.ArchonEngine.Instance.GameState == null
                   || Engine.ArchonEngine.Instance.GameState.Provinces == null
                   || Engine.ArchonEngine.Instance.GameState.Units == null
                   || Engine.ArchonEngine.Instance.GameState.Diplomacy == null)
                yield return null;
            gameState = Engine.ArchonEngine.Instance.GameState;

            texture = new Texture2D(Width, Rows, TextureFormat.RFloat, false, linear: true)
            {
                filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp, name = "Hoi4ControllerTex"
            };
            data = new float[Width * Rows];
            for (int p = 1; p < Width * Rows; p++) Write((ushort)p);
            Shader.SetGlobalTexture(TexId, texture);
            dirty = true;
            Hoi4.SaveLoad.Hoi4Saves.Loaded += OnLoaded;

            movementQueue = gameState.Units.MovementQueue;
            movementQueue.Arrived += Arrived;
            // lakes follow their shores at once (simulation: synchronous, in order with the hour); the colours on the
            // queued events (presentation)
            var provinces = gameState.Provinces;
            System.Action<ushort, ushort, ushort> lakes = (p, a, b) => FollowLakes(p);
            provinces.ControllerChanged += lakes;
            subscriptions = new IDisposable[]
            {
                new Hoi4Unhook(() => provinces.ControllerChanged -= lakes),
                gameState.EventBus.Subscribe<ProvinceControllerChangedEvent>(e => { Write(e.ProvinceId); dirty = true; }),
                gameState.EventBus.Subscribe<ProvinceOwnershipChangedEvent>(e => { Write(e.ProvinceId); dirty = true; }),
            };
        }

        // arrivals from the movement queue itself (synchronous, in order with the hour; the per-frame
        // UnitMovementCompletedEvent comes after however many hours a frame ran)
        Core.Units.UnitMovementQueue movementQueue;
        void Arrived(ushort unitId, ushort from, ushort to) => OnArrived(unitId, from, to);

        /// <summary>After a load (nothing of its own is saved: control is the engine's): the shared whole-map reads
        /// are dropped and the occupation colours painted again, as a load sends no control events.</summary>
        void OnLoaded()
        {
            ResetIndex();
            if (gameState == null || data == null) return;
            for (int p = 1; p < Width * Rows; p++) Write((ushort)p);
            dirty = true;
        }

        void OnDestroy()
        {
            Hoi4.SaveLoad.Hoi4Saves.Loaded -= OnLoaded;
            if (movementQueue != null) movementQueue.Arrived -= Arrived;
            if (subscriptions != null)
                foreach (var s in subscriptions) s?.Dispose();
            if (texture != null) Destroy(texture);
        }

        void LateUpdate()
        {
            if (!dirty || texture == null) return;
            dirty = false;
            texture.SetPixelData(data, 0);
            texture.Apply(false);
        }

        void Write(ushort province)
        {
            ushort owner = gameState.Provinces.GetProvinceOwner(province);
            ushort controller = gameState.Provinces.GetProvinceController(province);
            data[province] = owner != 0 && controller != 0 && controller != owner ? controller : 0f;
        }

        /// <summary>
        /// Units can't enter water, so an owned lake follows the land around it: once every land province
        /// touching it has the same controller, the lake goes to that controller (and back to its owner otherwise).
        /// </summary>
        void FollowLakes(ushort province)
        {
            if (Hoi4Regions.IsWater(province)) return;
            var lakes = new List<ushort>();
            foreach (ushort n in gameState.Adjacencies.GetNeighborsWhere(province, p => Hoi4Regions.IsWater(p) && gameState.Provinces.GetProvinceOwner(p) != 0))
                lakes.Add(n);
            foreach (ushort lake in lakes)
            {
                ushort shared = 0;
                bool unanimous = true;
                foreach (ushort n in gameState.Adjacencies.GetNeighborsWhere(lake, p => !Hoi4Regions.IsWater(p)))
                {
                    ushort c = ControllerOf(gameState, n);
                    if (shared == 0) shared = c;
                    else if (shared != c) { unanimous = false; break; }
                }
                gameState.Provinces.SetProvinceController(lake, unanimous && shared != 0 ? shared : gameState.Provinces.GetProvinceOwner(lake));
            }
        }

        /// <summary>A division of a country at war with this one holds the province. A retreating one doesn't: it is
        /// leaving, and the arrival blocker (Hoi4Combat.EnemyHolds) lets the winners in on its heels, so they take
        /// the province (counting it kept them standing on land its owner still controlled).</summary>
        bool EnemyStands(ushort country, ushort province, ushort except)
        {
            var units = gameState.Units;
            foreach (ushort other in units.GetUnitsInProvince(province))
            {
                if (other == except || !units.HasUnit(other) || Hoi4Combat.IsRetreating(other)) continue;
                ushort c = units.GetUnit(other).countryID;
                if (c != country && gameState.Diplomacy.IsAtWar(country, c)) return true;
            }
            return false;
        }

        /// <summary>
        /// Daily repair, from Hoi4Simulation: a division standing still, out of battle, in a province held by a
        /// country it is at war with, where no division of a country at war with it stands, takes the province as if
        /// it had just walked in (OnArrived's rules: liberation included, no organisation cost). Occupation happens
        /// on arrival only, so anything that changed control under a division (a retreat into it, as above) left
        /// it standing on the enemy's land for good. Units in id order.
        /// </summary>
        public static void SettleStanding(GameState gameState)
        {
            if (gameState?.Units == null || gameState.Diplomacy == null) return;
            ReturnToOwners(gameState);
            var units = gameState.Units;
            var diplomacy = gameState.Diplomacy;
            var all = units.GetAllUnits();
            all.Sort();
            foreach (ushort u in all)
            {
                if (!units.HasUnit(u) || units.MovementQueue.IsUnitMoving(u) || Hoi4Combat.IsFighting(u) || Hoi4Combat.IsRetreating(u)) continue;
                var unit = units.GetUnit(u);
                ushort country = unit.countryID, p = unit.provinceID;
                if (country == 0 || Hoi4Regions.IsWater(p)) continue;
                ushort owner = gameState.Provinces.GetProvinceOwner(p), controller = ControllerOf(gameState, p);
                if (owner == 0 || controller == country || controller == 0 || !diplomacy.IsAtWar(country, controller)) continue;
                bool enemy = false;
                foreach (ushort other in units.GetUnitsInProvince(p))
                {
                    if (other == u || !units.HasUnit(other) || Hoi4Combat.IsRetreating(other)) continue; // leaving: holds nothing
                    ushort c = units.GetUnit(other).countryID;
                    if (c != country && diplomacy.IsAtWar(country, c)) { enemy = true; break; }
                }
                if (enemy) continue;
                gameState.Provinces.SetProvinceController(p, !diplomacy.IsAtWar(owner, country) ? owner : country);
                Core.Recording.SessionRecorder.Note("occupation", "settle", country, u, p, controller, "stood on the enemy's land without holding it");
            }
        }

        /// <summary>
        /// Daily, before SettleStanding: land held by a country not at war with its owner goes back to the owner, as
        /// HOI4 hands an ally's land back (Yunnan held four Chinese provinces Chinese divisions had taken from
        /// Japan, through TakerFrom, before arrivals checked the owner). Impassable provinces follow their
        /// surroundings (Hoi4ImpassableControl) and lakes their shores, so they are left alone.
        /// </summary>
        static void ReturnToOwners(GameState gameState)
        {
            var provinces = gameState.Provinces;
            var diplomacy = gameState.Diplomacy;
            foreach (int s in Hoi4Regions.States)
            foreach (ushort p in Hoi4Regions.ProvincesOf(s))
            {
                if (Hoi4Regions.IsWater(p) || Hoi4Regions.IsImpassable(p)) continue;
                ushort owner = provinces.GetProvinceOwner(p), controller = provinces.GetProvinceController(p);
                if (owner == 0 || controller == 0 || controller == owner || diplomacy.IsAtWar(owner, controller)) continue;
                provinces.SetProvinceController(p, owner);
                Core.Recording.SessionRecorder.Note("occupation", "returned", controller, 0, p, owner, "held land of a country it isn't at war with");
            }
        }

        /// <summary>Who takes a province a division of COUNTRY walks into from FROM: its owner when the owner isn't at
        /// war with the taker (an ally's land, our own); else the country holding the land it pushed from, when that
        /// is a co-belligerent of COUNTRY at war with the province's controller (Germans pushing out of Italy take
        /// land for Italy), else COUNTRY itself.</summary>
        ushort TakerFrom(ushort country, ushort from, ushort controller)
        {
            if (from == 0 || Hoi4Regions.IsWater(from)) return country; // landing from the sea: its own
            ushort held = ControllerOf(gameState, from);
            var diplomacy = gameState.Diplomacy;
            if (held == 0 || held == country || diplomacy.IsAtWar(held, country) || !diplomacy.IsAtWar(held, controller)) return country;
            return held;   // OnArrived gives land whose owner isn't at war with the taker to its owner first
        }

        void OnArrived(ushort unitId, ushort from, ushort province)
        {
            var units = gameState.Units;
            if (!units.HasUnit(unitId)) return;
            var diplomacy = gameState.Diplomacy;
            ushort country = units.GetUnit(unitId).countryID;
            ushort owner = gameState.Provinces.GetProvinceOwner(province);
            ushort controller = ControllerOf(gameState, province);
            if (owner == 0 || controller == country || !diplomacy.IsAtWar(country, controller)) return;
            // An enemy division standing there holds it: only a retreat arrives like that (moves are held back by
            // the ArrivalBlocker), and the retreating division is overrun (Hoi4Combat), so it takes nothing. Both
            // handlers listen to the same arrival and this one ran first: a Chinese division retreating into a
            // province Japan had just taken handed it back to China, under Japan's cavalry
            if (EnemyStands(country, province, unitId)) return;

            // Land of a country it isn't at war with (an enemy held it: an ally's, our own, or a third country's the
            // enemy occupied) goes back to its owner rather than being kept (HOI4 liberation); else the taker's
            // (TakerFrom), unless that one isn't at war with the owner either: a Chinese division pushing out of
            // Yunnan's land into China's gave it to Yunnan
            ushort taker = !diplomacy.IsAtWar(owner, country) ? owner : TakerFrom(country, from, controller);
            if (taker != owner && !diplomacy.IsAtWar(owner, taker)) taker = owner;
            gameState.Provinces.SetProvinceController(province, taker);
            // Taking an enemy province costs the division a fifth of its organisation (ORG_LOSS_FACTOR_ON_CONQUER)
            var div = Hoi4Divisions.Instance?.Get(unitId);
            if (div != null)
                div.Organisation = FP.Max(FP.Zero, div.Organisation - div.MaxOrganisation * Hoi4Combat.ConquerOrgLoss);
        }
    }
}
