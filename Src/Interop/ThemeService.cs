using System;
using System.Globalization;
using System.Windows;
using Microsoft.Win32;

namespace FluentOsdPro
{
    internal static class ThemeService
    {
        private const string PersonalizeRegistryPath = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
        private const string CtfChineseAssemblyPath = @"Software\Microsoft\CTF\SortOrder\AssemblyItem\0x00000804\{34745C63-B2F0-4784-8B67-5E12C8701A31}";
        private const string CtfTipHklmRoot = @"SOFTWARE\Microsoft\CTF\TIP";

        private static bool _cachedIsDarkAppTheme;
        private static bool _cachedIsDarkSystemTheme = true;
        private static bool _cachedEnableTransparency = true;
        private static bool _themeCacheInitialized;

        private static long _lastChineseSchemeCheckTick = -100000L;
        private static string _cachedAutoChineseGlyph = "拼";
        private static string _cachedAutoChineseZhLabel = "简体拼音";
        private static string _cachedAutoChineseEnLabel = "Pinyin";

        public static void RefreshThemeCache()
        {
            bool appDark = false;
            bool sysDark = true;
            bool transparency = !SystemParameters.HighContrast;

            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(PersonalizeRegistryPath, false))
                {
                    if (key != null)
                    {
                        object appLightVal = key.GetValue("AppsUseLightTheme");
                        if (appLightVal is int appLightInt)
                        {
                            appDark = appLightInt == 0;
                        }

                        object sysLightVal = key.GetValue("SystemUsesLightTheme");
                        if (sysLightVal is int sysLightInt)
                        {
                            sysDark = sysLightInt == 0;
                        }
                        else
                        {
                            sysDark = appDark;
                        }

                        object transVal = key.GetValue("EnableTransparency");
                        if (transVal is int transInt)
                        {
                            transparency = transparency && (transInt != 0);
                        }
                    }
                }
            }
            catch
            {
            }

            _cachedIsDarkAppTheme = appDark;
            _cachedIsDarkSystemTheme = sysDark;
            _cachedEnableTransparency = transparency;
            _themeCacheInitialized = true;
        }

        public static bool IsSystemChinese()
        {
            try
            {
                AppLanguage lang = AppSettings.Current.Language;
                if (lang == AppLanguage.Chinese)
                {
                    return true;
                }
                if (lang == AppLanguage.English)
                {
                    return false;
                }

                return string.Equals(
                    CultureInfo.CurrentUICulture.TwoLetterISOLanguageName,
                    "zh",
                    StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// 获取当前浮窗与输入法徽章应使用的强调色，支持 Windows 原生系统强调色、经典苹果蓝与桌面壁纸云母派生色。
        /// </summary>
        public static System.Windows.Media.Color GetAccentColor()
        {
            bool isDark = IsSystemDarkTheme();
            OsdAccentSource source = AppSettings.Current.AccentSource;

            if (source == OsdAccentSource.AppleBlue)
            {
                return isDark
                    ? System.Windows.Media.Color.FromRgb(0x0A, 0x84, 0xFF)
                    : System.Windows.Media.Color.FromRgb(0x00, 0x7A, 0xFF);
            }

            if (source == OsdAccentSource.WallpaperMica)
            {
                System.Windows.Media.Color micaBackground;
                if (TaskbarMicaSync.TryGetForTheme(isDark, out micaBackground))
                {
                    System.Windows.Media.Color? derived = TaskbarMicaSync.DeriveAccent(micaBackground, isDark);
                    if (derived.HasValue)
                    {
                        return derived.Value;
                    }
                }
            }

            return GetWindowsSystemAccentColor(isDark);
        }

        /// <summary>
        /// 读取 Windows 11 系统原生 AccentPalette，并在保证纯白前景色具备清晰对比度的前提下选取主色阶。
        /// </summary>
        private static System.Windows.Media.Color GetWindowsSystemAccentColor(bool isDark)
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Accent", false))
                {
                    if (key != null)
                    {
                        byte[] palette = key.GetValue("AccentPalette") as byte[];
                        if (palette != null && palette.Length >= 20)
                        {
                            // AccentPalette: [8..10]=Light1, [12..14]=Base(SystemAccentColor), [16..18]=Dark1
                            System.Windows.Media.Color light1 = System.Windows.Media.Color.FromRgb(palette[8], palette[9], palette[10]);
                            System.Windows.Media.Color baseColor = System.Windows.Media.Color.FromRgb(palette[12], palette[13], palette[14]);
                            System.Windows.Media.Color dark1 = System.Windows.Media.Color.FromRgb(palette[16], palette[17], palette[18]);

                            if (isDark)
                            {
                                System.Windows.Media.Color candidate = !TaskbarMicaSync.IsColorLight(light1) ? light1 : baseColor;
                                return EnsureDarkModeAccentLuminance(candidate);
                            }
                            return !TaskbarMicaSync.IsColorLight(baseColor) ? baseColor : dark1;
                        }
                    }
                }
                return SystemParameters.WindowGlassColor;
            }
            catch
            {
                return isDark
                    ? System.Windows.Media.Color.FromRgb(0x4C, 0xC2, 0xFF)
                    : System.Windows.Media.Color.FromRgb(0x00, 0x78, 0xD4);
            }
        }

        /// <summary>
        /// 暗色主题下对过暗的系统强调色做温和明度抬升，确保在深色编辑器背景与纯白字形两头均具备清晰对比度。
        /// </summary>
        private static System.Windows.Media.Color EnsureDarkModeAccentLuminance(System.Windows.Media.Color c)
        {
            double r = c.R / 255.0;
            double g = c.G / 255.0;
            double b = c.B / 255.0;
            double max = Math.Max(r, Math.Max(g, b));
            double min = Math.Min(r, Math.Min(g, b));
            double l = (max + min) * 0.5;
            if (l >= 0.44)
            {
                return c;
            }

            // 线性向白轻推至约 0.46 明度，既保留原色相又避免在纯黑编辑器中发暗沉闷
            double boost = Math.Min(0.42, (0.46 - l) * 1.15);
            byte nr = (byte)Math.Min(255, (int)Math.Round((r + ((1.0 - r) * boost)) * 255.0));
            byte ng = (byte)Math.Min(255, (int)Math.Round((g + ((1.0 - g) * boost)) * 255.0));
            byte nb = (byte)Math.Min(255, (int)Math.Round((b + ((1.0 - b) * boost)) * 255.0));
            return System.Windows.Media.Color.FromRgb(nr, ng, nb);
        }

        /// <summary>
        /// 解析当前中文输入方案应展示的徽章单字（如 拼 / 五 / 搜 / 微 / 中）及完整名称。
        /// </summary>
        public static void ResolveChineseSchemeVisual(out string badgeGlyph, out string zhLabel, out string enLabel)
        {
            switch (AppSettings.Current.ChineseBadgeGlyph)
            {
                case ChineseBadgeGlyphMode.Pinyin:
                    badgeGlyph = "拼";
                    zhLabel = "简体拼音";
                    enLabel = "Pinyin";
                    return;
                case ChineseBadgeGlyphMode.Wubi:
                    badgeGlyph = "五";
                    zhLabel = "简体五笔";
                    enLabel = "Wubi";
                    return;
                case ChineseBadgeGlyphMode.Zhong:
                    badgeGlyph = "中";
                    zhLabel = "简体中文";
                    enLabel = "Chinese";
                    return;
                case ChineseBadgeGlyphMode.AutoScheme:
                default:
                    RefreshAutoChineseSchemeIfNeeded();
                    badgeGlyph = _cachedAutoChineseGlyph;
                    zhLabel = _cachedAutoChineseZhLabel;
                    enLabel = _cachedAutoChineseEnLabel;
                    return;
            }
        }

        /// <summary>
        /// 强制刷新自动识别的系统中文输入法方案缓存。
        /// </summary>
        public static void InvalidateChineseSchemeCache()
        {
            _lastChineseSchemeCheckTick = -100000L;
        }

        private static void RefreshAutoChineseSchemeIfNeeded()
        {
            long now = Program.MonotonicTickMs();
            if (now >= _lastChineseSchemeCheckTick && (now - _lastChineseSchemeCheckTick) < 5000L)
            {
                return;
            }
            _lastChineseSchemeCheckTick = now;

            string glyph = "中";
            string zhLabel = "简体中文";
            string enLabel = "Chinese";

            try
            {
                using (RegistryKey asmKey = Registry.CurrentUser.OpenSubKey(CtfChineseAssemblyPath, false))
                {
                    if (asmKey != null)
                    {
                        string[] subNames = asmKey.GetSubKeyNames();
                        Array.Sort(subNames, StringComparer.OrdinalIgnoreCase);

                        // 检查当前 0x0804 排序首项对应的 TSF TIP；若系统安装了多个活跃中文方案则取首位方案，
                        // 仅当无法解析描述与已知 GUID 时安全回退为「中」。
                        for (int i = 0; i < subNames.Length; i++)
                        {
                            using (RegistryKey itemKey = asmKey.OpenSubKey(subNames[i], false))
                            {
                                if (itemKey == null) continue;
                                string clsid = itemKey.GetValue("CLSID") as string;
                                string profile = itemKey.GetValue("Profile") as string;
                                if (string.IsNullOrWhiteSpace(clsid) ||
                                    string.Equals(clsid, "{00000000-0000-0000-0000-000000000000}", StringComparison.OrdinalIgnoreCase))
                                {
                                    continue;
                                }

                                if (TryClassifyChineseTip(clsid, profile, out glyph, out zhLabel, out enLabel))
                                {
                                    break;
                                }
                            }
                        }
                    }
                }
            }
            catch
            {
            }

            _cachedAutoChineseGlyph = glyph;
            _cachedAutoChineseZhLabel = zhLabel;
            _cachedAutoChineseEnLabel = enLabel;
        }

        private static bool TryClassifyChineseTip(
            string clsid,
            string profile,
            out string glyph,
            out string zhLabel,
            out string enLabel)
        {
            glyph = "中";
            zhLabel = "简体中文";
            enLabel = "Chinese";

            // 1. 微软内置简体中文 TSF 标准 GUID 精确映射
            if (string.Equals(profile, "{FA550B04-5AD7-411F-A5AC-CA038EC515D7}", StringComparison.OrdinalIgnoreCase))
            {
                glyph = "拼";
                zhLabel = "微软拼音";
                enLabel = "Pinyin";
                return true;
            }
            if (string.Equals(profile, "{82590C13-F4DD-44F4-BA1D-8667246FDF8E}", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(clsid, "{6A498709-E00B-4C45-A018-8F9E4081AE40}", StringComparison.OrdinalIgnoreCase))
            {
                glyph = "五";
                zhLabel = "微软五笔";
                enLabel = "Wubi";
                return true;
            }

            // 2. 查询 HKLM TSF 注册描述识别搜狗 / 微信 / 小狼毫 / 拼音 / 五笔 / 仓颉 / 注音
            string desc = QueryTipDescription(clsid, profile);
            if (string.IsNullOrWhiteSpace(desc))
            {
                return false;
            }

            if (desc.IndexOf("Wubi", StringComparison.OrdinalIgnoreCase) >= 0 || desc.IndexOf("五笔", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                glyph = "五";
                zhLabel = "五笔输入";
                enLabel = "Wubi";
                return true;
            }
            if (desc.IndexOf("Sogou", StringComparison.OrdinalIgnoreCase) >= 0 || desc.IndexOf("搜狗", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                glyph = "搜";
                zhLabel = "搜狗输入";
                enLabel = "Sogou";
                return true;
            }
            if (desc.IndexOf("WeType", StringComparison.OrdinalIgnoreCase) >= 0 || desc.IndexOf("微信", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                glyph = "微";
                zhLabel = "微信输入";
                enLabel = "WeType";
                return true;
            }
            if (desc.IndexOf("Weasel", StringComparison.OrdinalIgnoreCase) >= 0 || desc.IndexOf("Rime", StringComparison.OrdinalIgnoreCase) >= 0 || desc.IndexOf("小狼毫", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                glyph = "狼";
                zhLabel = "小狼毫";
                enLabel = "Rime";
                return true;
            }
            if (desc.IndexOf("Cangjie", StringComparison.OrdinalIgnoreCase) >= 0 || desc.IndexOf("仓颉", StringComparison.OrdinalIgnoreCase) >= 0 || desc.IndexOf("倉頡", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                glyph = "仓";
                zhLabel = "仓颉输入";
                enLabel = "Cangjie";
                return true;
            }
            if (desc.IndexOf("Bopomofo", StringComparison.OrdinalIgnoreCase) >= 0 || desc.IndexOf("注音", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                glyph = "注";
                zhLabel = "注音输入";
                enLabel = "Bopomofo";
                return true;
            }
            if (desc.IndexOf("Pinyin", StringComparison.OrdinalIgnoreCase) >= 0 || desc.IndexOf("拼音", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                glyph = "拼";
                zhLabel = "简体拼音";
                enLabel = "Pinyin";
                return true;
            }

            return false;
        }

        private static string QueryTipDescription(string clsid, string profile)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(profile))
                {
                    string profPath = CtfTipHklmRoot + "\\" + clsid + @"\LanguageProfile\0x00000804\" + profile;
                    using (RegistryKey key = Registry.LocalMachine.OpenSubKey(profPath, false))
                    {
                        string val = key?.GetValue("Description") as string;
                        if (!string.IsNullOrWhiteSpace(val)) return val;
                    }
                }

                string tipPath = CtfTipHklmRoot + "\\" + clsid;
                using (RegistryKey key = Registry.LocalMachine.OpenSubKey(tipPath, false))
                {
                    string val = key?.GetValue("Description") as string;
                    if (!string.IsNullOrWhiteSpace(val)) return val;
                }
            }
            catch
            {
            }

            return string.Empty;
        }

        /// <summary>
        /// Solid OSD surface color used when acrylic is disabled: the wallpaper Mica color when
        /// it matches the current theme, otherwise the supplied default.
        /// </summary>
        public static System.Windows.Media.Color GetOsdSurfaceColor(bool isDark, System.Windows.Media.Color fallback)
        {
            System.Windows.Media.Color micaBackground;
            return TaskbarMicaSync.TryGetForTheme(isDark, out micaBackground)
                ? micaBackground
                : fallback;
        }

        public static bool IsSystemDarkTheme()
        {
            if (!_themeCacheInitialized)
            {
                RefreshThemeCache();
            }
            return _cachedIsDarkAppTheme;
        }

        public static bool IsTaskbarDarkTheme()
        {
            if (!_themeCacheInitialized)
            {
                RefreshThemeCache();
            }
            return _cachedIsDarkAppTheme && _cachedIsDarkSystemTheme;
        }

        public static bool IsSystemTransparencyEnabled()
        {
            if (!_themeCacheInitialized)
            {
                RefreshThemeCache();
            }
            return _cachedEnableTransparency && !SystemParameters.HighContrast;
        }
    }
}
