using System.Collections.Generic;
using Core.Localization;
using Map.Rendering.Labels;

namespace Hoi4.Map
{
    /// <summary>
    /// GAME: the names of states and provinces as the game shows them: the localised STATE_n / PROVn, or the name a
    /// script gave (set_state_name, set_province_name: a localisation key like 8_lux_name, written by the converter
    /// to names_l_english.yml, or the text itself, "Elsass-Lothringen"); reset_ takes the script's name off again.
    /// A renamed state's map label is placed again (MapLabelText.InvalidateRegion). Script names are not saved yet,
    /// like the flags.
    /// </summary>
    public static class Hoi4Names
    {
        static readonly Dictionary<int, string> stateNames = new Dictionary<int, string>();
        static readonly Dictionary<ushort, string> provinceNames = new Dictionary<ushort, string>();

        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.SubsystemRegistration)]
        static void Reset()
        {
            stateNames.Clear();
            provinceNames.Clear();
        }

        /// <summary>A state's name, null when it has none (no STATE_n text and no script name).</summary>
        public static string State(int state)
        {
            if (stateNames.TryGetValue(state, out string name)) return name;
            return Localised($"STATE_{state}");
        }

        /// <summary>A province's name, null when it has none (the converter's "Province n" stand-in counts as none).</summary>
        public static string Province(ushort province)
        {
            if (provinceNames.TryGetValue(province, out string name)) return name;
            string loc = Localised($"PROV{province}");
            return loc != null && loc.StartsWith("Province ", System.StringComparison.Ordinal) ? null : loc;
        }

        /// <summary>set_state_name: a localisation key or the name itself; null takes it off (reset_state_name).</summary>
        public static void SetState(int state, string name)
        {
            if (name == null) stateNames.Remove(state);
            else stateNames[state] = Localised(name) ?? name;
            if (state > 0 && state <= ushort.MaxValue) MapLabelText.InvalidateRegion((ushort)state);
        }

        /// <summary>set_province_name: a localisation key or the name itself; null takes it off (reset_province_name).</summary>
        public static void SetProvince(ushort province, string name)
        {
            if (name == null) provinceNames.Remove(province);
            else provinceNames[province] = Localised(name) ?? name;
        }

        /// <summary>A name a script gives as shown: its localised text, or the name itself.</summary>
        public static string Text(string nameOrKey) => nameOrKey == null ? "" : Localised(nameOrKey) ?? nameOrKey;

        static string Localised(string key)
        {
            if (!LocalizationManager.IsInitialized) return null;
            string s = LocalizationManager.Get(key);
            return string.IsNullOrEmpty(s) || s == key ? null : s;
        }
    }
}
