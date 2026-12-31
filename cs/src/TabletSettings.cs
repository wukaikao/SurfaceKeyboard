using System.IO;
using System.Text.Json;
using Microsoft.Win32;

namespace GlideKey
{
    sealed class TabletSettings
    {
        public const int CurrentSettingsVersion = 2;

        public int SettingsVersion { get; set; } = 0;
        public bool AutoShow { get; set; } = true;
        public bool AutoHideOnOutsideTap { get; set; } = false;
        public bool SimplifiedChinese { get; set; } = false;
        public bool TabletModeOnly { get; set; } = true;
        public string TabletModeOverride { get; set; } = "auto"; // "auto", "force", "off"
        public bool PortraitSplit { get; set; } = true;
        public bool BuiltInZhuyin { get; set; } = true;
        public string Theme { get; set; } = "auto"; // "auto", "light", "dark"
        public bool ShowKeyPopup { get; set; } = true;

        // Window lift & live layout tuning
        public bool LiftWindowInFullWidth { get; set; } = true;
        public string DockBottomMode { get; set; } = "auto"; // "auto", "screen", "workarea"
        public float LandscapeHeightRatio { get; set; } = 0.40f;
        public float PortraitHeightRatio { get; set; } = 0.34f;
        public float PortraitSplitWidthRatio { get; set; } = 0.465f;
        public int TopBarHeightDp { get; set; } = 56;
        public int KeyGapDp { get; set; } = 6;
        public int KeyRadiusDp { get; set; } = 8;
        public float KeyFontScale { get; set; } = 1.0f;
        public int BottomInsetDp { get; set; } = 0;
        public int HoldDelayMs { get; set; } = 520;

        public bool MigrateIfNeeded()
        {
            bool migrated = false;
            if (SettingsVersion < 2)
            {
                AutoHideOnOutsideTap = false;
                SettingsVersion = 2;
                migrated = true;
            }
            return migrated;
        }

        public void Normalize()
        {
            if (TabletModeOverride is not ("auto" or "force" or "off")) TabletModeOverride = "auto";
            if (Theme is not ("auto" or "light" or "dark")) Theme = "auto";
            if (DockBottomMode is not ("auto" or "screen" or "workarea")) DockBottomMode = "auto";
            LandscapeHeightRatio = Math.Clamp(float.IsNaN(LandscapeHeightRatio) ? 0.40f : LandscapeHeightRatio, 0.28f, 0.55f);
            PortraitHeightRatio = Math.Clamp(float.IsNaN(PortraitHeightRatio) ? 0.34f : PortraitHeightRatio, 0.24f, 0.48f);
            PortraitSplitWidthRatio = Math.Clamp(float.IsNaN(PortraitSplitWidthRatio) ? 0.465f : PortraitSplitWidthRatio, 0.38f, 0.49f);
            TopBarHeightDp = Math.Clamp(TopBarHeightDp, 40, 76);
            KeyGapDp = Math.Clamp(KeyGapDp, 2, 12);
            KeyRadiusDp = Math.Clamp(KeyRadiusDp, 2, 16);
            KeyFontScale = Math.Clamp(float.IsNaN(KeyFontScale) ? 1.0f : KeyFontScale, 0.80f, 1.60f);
            BottomInsetDp = Math.Clamp(BottomInsetDp, 0, 36);
            HoldDelayMs = Math.Clamp(HoldDelayMs, 300, 900);
        }

        public void ResetLayoutDefaults()
        {
            DockBottomMode = "auto";
            LandscapeHeightRatio = 0.40f;
            PortraitHeightRatio = 0.34f;
            PortraitSplitWidthRatio = 0.465f;
            TopBarHeightDp = 56;
            KeyGapDp = 6;
            KeyRadiusDp = 8;
            KeyFontScale = 1.0f;
            BottomInsetDp = 0;
            HoldDelayMs = 520;
        }

        public bool IsDarkThemeEffective()
        {
            if (string.Equals(Theme, "dark", StringComparison.OrdinalIgnoreCase)) return true;
            if (string.Equals(Theme, "light", StringComparison.OrdinalIgnoreCase)) return false;
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
                if (key?.GetValue("AppsUseLightTheme") is int value)
                    return value == 0;
            }
            catch { }
            return false;
        }
    }

    static class TabletSettingsStore
    {
        static readonly string Dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SurfaceKeyboard");
        static readonly string FilePath = Path.Combine(Dir, "settings.json");

        public static bool Disabled;

        public static TabletSettings Load()
        {
            try
            {
                if (File.Exists(FilePath))
                {
                    var loaded = JsonSerializer.Deserialize<TabletSettings>(File.ReadAllText(FilePath));
                    if (loaded != null)
                    {
                        bool migrated = loaded.MigrateIfNeeded();
                        loaded.Normalize();
                        if (migrated) Save(loaded);
                        return loaded;
                    }
                }
            }
            catch { }
            return new TabletSettings { SettingsVersion = TabletSettings.CurrentSettingsVersion };
        }

        public static void Save(TabletSettings settings)
        {
            if (Disabled || settings == null) return;
            try
            {
                if (settings.SettingsVersion < TabletSettings.CurrentSettingsVersion)
                    settings.SettingsVersion = TabletSettings.CurrentSettingsVersion;
                settings.Normalize();
                Directory.CreateDirectory(Dir);
                File.WriteAllText(FilePath, JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true }));
            }
            catch { }
        }
    }
}
