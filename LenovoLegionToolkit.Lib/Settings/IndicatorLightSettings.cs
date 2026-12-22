using System.Collections.Generic;
using static LenovoLegionToolkit.Lib.Settings.IndicatorLightSettings;

namespace LenovoLegionToolkit.Lib.Settings;

public class IndicatorLightSettings() : AbstractSettings<IndicatorLightSettingsStore>("indicator_lights.json")
{
    public class IndicatorLightSettingsStore
    {
        public IndicatorLightColor Color { get; set; } = IndicatorLightColor.Firmware;
        public bool PortsEnabled { get; set; } = true;

        /// <summary>EC bytes from before the takeover. Only present while it is active or was interrupted.</summary>
        public Dictionary<ushort, byte>? Original { get; set; }
    }
}
