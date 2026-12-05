using System.Collections.Generic;
using System.IO;
using Core;
using Core.AI;
using Core.Commands;
using Core.Recording;
using Newtonsoft.Json.Linq;

namespace Hoi4.AI
{
    /// <summary>
    /// GAME: changing the AI's values for the whole game or one country (Docs/ai-settings.md step 2), and keeping the
    /// changes in saves. A change is a command (SetAIValueCommand), so it happens between simulation steps, is
    /// recorded, and plays the same in a replay or multiplayer. The save section "ai_profiles" holds the global
    /// layers and the countries' overrides; the tuning file (the base) is data and isn't saved. A save without the
    /// section (older) loads with no overrides.
    /// </summary>
    public static class Hoi4AISettings
    {
        const int SaveVersion = 1;

        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Register()
        {
            if (!Hoi4.Hoi4Scenes.Active) return;
            Hoi4.SaveLoad.Hoi4Saves.Register("ai_profiles", SaveVersion,
                w => Hoi4AIDefines.Profiles.Write(w),
                (r, version) =>
                {
                    foreach (var p in Hoi4AIDefines.Profiles.Read(r)) ArchonLogger.LogWarning($"Hoi4AISettings: saved override {p}", "game_ai");
                    NoteInForce("loaded");
                },
                missing: () => { Hoi4AIDefines.Profiles.Clear(); NoteInForce("loaded (none saved)"); });
        }

        /// <summary>Why a value can't be set ("Section.Field" to a value, null removes it), or null.</summary>
        public static string WhyNot(string path, JToken value)
        {
            if (string.IsNullOrEmpty(path) || path.IndexOf('.') < 0) return "the key is Section.Field, e.g. Country.AttackRatio";
            var problems = AIProfiles<Hoi4AIDefines>.Check(AIProfiles<Hoi4AIDefines>.With(null, path, value ?? JValue.CreateNull()));
            if (value == null) problems.RemoveAll(p => p.Contains("expected")); // removing: only the key must exist
            return problems.Count == 0 ? null : string.Join("; ", problems);
        }

        /// <summary>Sets a value (country 0: the global settings layer; value null: back to what the layers below say).</summary>
        public static void Set(ushort country, string path, JToken value)
        {
            var profiles = Hoi4AIDefines.Profiles;
            List<string> problems;
            if (country == 0)
                problems = profiles.SetLayer(Hoi4AIDefines.SettingsLayer, AIProfiles<Hoi4AIDefines>.With(profiles.Layer(Hoi4AIDefines.SettingsLayer), path, value));
            else
                problems = profiles.SetCountry(country, AIProfiles<Hoi4AIDefines>.With(profiles.CountryOverrides(country), path, value));
            foreach (var p in problems) ArchonLogger.LogWarning($"Hoi4AISettings: {p}", "game_ai");
            SessionRecorder.Note("ai", "profile", country, 0, 0, 0,
                $"{(country == 0 ? "global" : "country")} {path} = {(value == null ? "(cleared)" : value.ToString(Newtonsoft.Json.Formatting.None))}");
        }

        /// <summary>Clears every override of a country (0: the global settings layer).</summary>
        public static void Clear(ushort country)
        {
            if (country == 0) Hoi4AIDefines.Profiles.SetLayer(Hoi4AIDefines.SettingsLayer, null);
            else Hoi4AIDefines.Profiles.SetCountry(country, null);
            SessionRecorder.Note("ai", "profile", country, 0, 0, 0, $"{(country == 0 ? "global" : "country")} cleared");
        }

        /// <summary>An `ai` / `profile` note of every global layer and country override (the recorder's start, a load).</summary>
        public static void NoteInForce(string why)
        {
            var p = Hoi4AIDefines.Profiles;
            var parts = new List<string>();
            foreach (string layer in p.LayerNames) parts.Add($"{layer}: {p.Layer(layer).ToString(Newtonsoft.Json.Formatting.None)}");
            foreach (ushort c in p.CountriesWithOverrides) parts.Add($"{c}: {p.CountryOverrides(c).ToString(Newtonsoft.Json.Formatting.None)}");
            SessionRecorder.Note("ai", "profile", 0, 0, 0, 0, $"{why}: " + (parts.Count == 0 ? "no overrides" : string.Join("; ", parts)));
        }
    }

    /// <summary>Set one AI value (Docs/ai-settings.md): Country 0 for every country (the settings layer), else that
    /// country's own. Path "Section.Field"; Value its JSON text ("1.75", "[0.7, 0.2, 0.06, 0.04]"), empty to clear
    /// it; Path empty clears all of the country's (or the layer's).</summary>
    public sealed class SetAIValueCommand : BaseCommand
    {
        public ushort Country;
        public string Path = "";
        public string Value = "";

        JToken Token => string.IsNullOrEmpty(Value) ? null : AIProfiles<Hoi4AIDefines>.ParseValue(Value);

        public override bool Validate(GameState gameState) =>
            Country < gameState.Countries.CountryCount && (string.IsNullOrEmpty(Path) || Hoi4AISettings.WhyNot(Path, Token) == null);

        public override void Execute(GameState gameState)
        {
            if (string.IsNullOrEmpty(Path)) Hoi4AISettings.Clear(Country);
            else Hoi4AISettings.Set(Country, Path, Token);
        }

        public override void Undo(GameState gameState) { }
        public override void Serialize(BinaryWriter w) { w.Write(Country); w.Write(Path ?? ""); w.Write(Value ?? ""); }
        public override void Deserialize(BinaryReader r) { Country = r.ReadUInt16(); Path = r.ReadString(); Value = r.ReadString(); }
    }
}
