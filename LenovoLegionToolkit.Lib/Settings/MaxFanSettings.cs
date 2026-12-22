using static LenovoLegionToolkit.Lib.Settings.MaxFanSettings;

namespace LenovoLegionToolkit.Lib.Settings;

public class MaxFanSettings() : AbstractSettings<MaxFanSettingsStore>("max_fan.json")
{
    public class MaxFanSettingsStore
    {
        /// <summary>The manual lock is on. Only used to resume it after the toolkit was restarted without releasing the fans.</summary>
        public bool Locked { get; set; }
    }
}
