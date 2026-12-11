using System.Text;
using Core;
using Hoi4.Map;
using Hoi4.Modifiers;
using Hoi4.Units;
using Hoi4.War;
using Hoi4.Weather;
using Map.Rendering.DayNight;
using UnityEngine;

namespace Hoi4.UI
{
    /// <summary>
    /// GAME: the map's province tooltip, as HOI4 shows it under the pointer (its PROV_TOOLTIP_* texts): the terrain
    /// and state, the owner with its flag (and the controller when another holds it), the weather and temperature,
    /// the local time with the sun or the moon, the victory points; then, after the dashed line and only once the
    /// pointer rests (Tooltips.MoreMark), what a click does. Raw HOI4 markup: the tooltip layer formats it.
    /// </summary>
    public static class Hoi4ProvinceTooltip
    {
        const string Indent = "    ";   // under the text after the location pointer, as HOI4 lines them up

        public static string Text(GameState gs, ushort province)
        {
            if (gs == null || province == 0) return null;
            var sb = new StringBuilder(256);
            bool water = Hoi4Regions.IsWater(province);
            int state = water ? 0 : Hoi4Regions.State(province);
            sb.Append(Hoi4Text.Get("PROV_TOOLTIP_LOCATION_HEADER"));
            if (water)
            {
                int region = Hoi4Regions.Region(province);
                string name = Hoi4Text.Has($"STRATEGICREGION_{region}") ? Hoi4Text.Get($"STRATEGICREGION_{region}")
                    : Hoi4Names.Province(province) ?? $"Province {province}";
                sb.Append("§Y").Append(name).Append("§!");
            }
            else
            {
                string terrain = Hoi4CombatTerrain.TerrainKey(gs, province);
                string terrainName = Core.Localization.LocalizationManager.Get(terrain);
                if (string.IsNullOrEmpty(terrainName) || terrainName == terrain) terrainName = terrain;
                sb.Append(Hoi4Text.Format(Hoi4Text.Get("PROV_TOOLTIP_LOCATION_STATE"),
                    ("TERRAIN", terrainName), ("NAME", Hoi4StatePresenter.StateName(state))));

                ushort owner = gs.ProvinceQueries.GetOwner(province);
                if (owner != 0)
                    sb.Append('\n').Append(Indent).Append(Hoi4Text.Format(Hoi4Text.Get("PROV_TOOLTIP_LOCATION_OWNER"),
                        ("NAME", Country(gs, owner))));
                ushort controller = Hoi4Occupation.ControllerOf(gs, province);
                if (controller != 0 && controller != owner)
                    sb.Append('\n').Append(Indent).Append(Hoi4Text.Format(Hoi4Text.Get("PROV_TOOLTIP_LOCATION_CONTROLLER"),
                        ("COUNTRY", Country(gs, controller))));
            }

            if (Hoi4Weather.Available)
                sb.Append('\n').Append(Indent).Append(Hoi4Text.Get("PROVINCE_WEATHER_HEADER")).Append(' ')
                  .Append(Hoi4Text.Format(Hoi4Text.Get("PROV_TOOLTIP_TEMPERATURE"),
                      ("WEATHER", $"§H{WeatherName(province)} §!"), ("TEMP", (double)Hoi4Weather.Temperature(province).ToFloat())));

            if (LocalHour(gs, province, out int hour))
                sb.Append('\n').Append(Indent).Append(Hoi4Text.Format(Hoi4Text.Get("PROV_TOOLTIP_LOCAL_TIME"),
                    ("FRAME", hour >= 6 && hour < 18 ? "1" : "2"), ("TIME", $"{hour}:00")));

            int vp = Hoi4War.Instance != null ? Hoi4War.Instance.VictoryPoints(province) : 0;
            if (vp > 0)
                sb.Append('\n').Append(Indent).Append(Hoi4Text.Format(Hoi4Text.Get("PROVINCE_VP_TOOLTIP"), ("VALUE", vp)));

            if (state != 0)   // a click opens the state view (Hoi4StatePanel)
                sb.Append('\n').Append(Utils.Tooltips.MoreMark).Append(Hoi4Text.Get("SEPARATION_LINE"))
                  .Append(Hoi4Text.Get("PROVINCE_CLICK_VIEW"));
            return sb.ToString();
        }

        // the flag and the definite name ("The German Reich"): HOI4's @TAG text flag before it
        static string Country(GameState gs, ushort id)
        {
            string name = Hoi4Politics.FillCountry("{ROOT_DEF}", id);
            if (string.IsNullOrEmpty(name) || name.StartsWith("{")) name = Hoi4Politics.CountryName(id) ?? gs.Countries.GetCountryTag(id);
            else name = char.ToUpperInvariant(name[0]) + name.Substring(1);
            return $"@{gs.Countries.GetCountryTag(id)} {name}";
        }

        static string WeatherName(ushort province)
        {
            switch (Hoi4Weather.KindAt(province))
            {
                case Hoi4Weather.Kind.RainLight: return Hoi4Text.Get("weather_rain_light");
                case Hoi4Weather.Kind.RainHeavy: return Hoi4Text.Get("weather_rain_heavy");
                case Hoi4Weather.Kind.Snow: return Hoi4Text.Get("weather_snow");
                case Hoi4Weather.Kind.Blizzard: return Hoi4Text.Get("weather_blizzard");
                case Hoi4Weather.Kind.Sandstorm: return Hoi4Text.Get("weather_sandstorm");
            }
            int snow = Hoi4Weather.GroundSnow(province);
            if (snow > 0) return Hoi4Text.Get(snow == 2 ? "weather_ground_snow_high" : "weather_ground_snow_medium");
            return Hoi4Text.Get(Hoi4Weather.IsMud(province) ? "weather_mud" : "weather_none");
        }

        // the game's hour shifted by the province's longitude (the day/night style's Greenwich column)
        static bool LocalHour(GameState gs, ushort province, out int hour)
        {
            hour = 0;
            var engine = Engine.ArchonEngine.Instance;
            var time = engine != null ? engine.TimeManager : null;
            var counters = Hoi4UnitCounters.Instance;
            if (time == null || !time.IsInitialized || counters == null || engine.TextureManager == null) return false;
            int width = engine.TextureManager.MapWidth;
            if (width <= 0 || !counters.TryGetProvincePixel(province, out Vector2 px)) return false;
            float greenwich = MapDayNightStyles.Current != null && MapDayNightStyles.Current.GreenwichX >= 0
                ? MapDayNightStyles.Current.GreenwichX : width / 2f;
            int offset = Mathf.RoundToInt((px.x - greenwich) / width * 24f);
            hour = ((time.CurrentHour + offset) % 24 + 24) % 24;
            return true;
        }
    }
}
