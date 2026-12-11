using WrathAccess.Settings;

namespace WrathAccess
{
    internal static class Cheats
    {
        private const string EnabledPath = "cheats.enabled";
        private const string CheapRespecsPath = "cheats.cheap_respecs";

        public static bool Enabled => ModSettings.GetSetting<BoolSetting>(EnabledPath)?.Get() == true;

        public static bool CheapRespecs => Enabled
            && ModSettings.GetSetting<BoolSetting>(CheapRespecsPath)?.Get() == true;

        public static void RegisterSettings()
        {
            var cheats = new CategorySetting("cheats", "Cheats", localizationKey: "category.cheats");
            cheats.Add(new BoolSetting("enabled", "Enable cheating", false, EnabledPath));
            cheats.Add(new BoolSetting("cheap_respecs", "Cheap re-specs", false, CheapRespecsPath));
            ModSettings.Root.Add(cheats);
        }
    }
}
