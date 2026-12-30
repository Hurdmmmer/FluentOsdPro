using System;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace FluentOsdPro
{
    internal enum OsdPosition
    {
        SameAsVolume = 0, // BottomCenter (stacks above VolumeOsdWindow if both are visible)
        TopLeft = 1,
        TopRight = 2,
        BottomLeft = 3,
        BottomRight = 4,
        TopCenter = 5,
        FollowCursor = 6  // Follow text caret / mouse cursor (InputSourcePro style)
    }

    /// <summary>
    /// 跟随输入光标模式下，输入法指示器相对于文本光标的显示方位。
    /// </summary>
    internal enum CaretRelativePosition
    {
        /// <summary>光标右上方（默认）。</summary>
        TopRight = 0,
        /// <summary>光标正上方（上居中）。</summary>
        TopCenter = 1,
        /// <summary>光标左上方。</summary>
        TopLeft = 2,
        /// <summary>光标右下方。</summary>
        BottomRight = 3,
        /// <summary>光标正下方（下居中）。</summary>
        BottomCenter = 4,
        /// <summary>光标左下方。</summary>
        BottomLeft = 5,
        /// <summary>光标正左方（左侧垂直居中）。</summary>
        LeftCenter = 6,
        /// <summary>光标正右方（右侧垂直居中）。</summary>
        RightCenter = 7
    }

    internal enum OsdAnimationStyle
    {
        SpringPop = 0,   // 灵动回弹 (InputSourcePro / macOS Sonoma style: badge center pop + horizontal text ease)
        SmoothFade = 1,  // 丝滑柔光 (Fluent 2 style: pure optical cross-dissolve, zero positional shift)
        CrispSlide = 2,  // 极速微推 (Linear / GitHub 120Hz style: ultra-fast horizontal micro-slide)
        PulseMorph = 3,  // 呼吸脉冲 (Dynamic Island style: gentle outward expansion pulse on switch)
        None = 4         // 极速直出 (0ms instant switch, no animation)
    }

    internal enum AppLanguage
    {
        Auto = 0,        // Follow Windows UI culture (CultureInfo.CurrentUICulture)
        Chinese = 1,     // 简体中文
        English = 2      // English
    }

    internal enum DesktopBoundaryFeedbackStyle
    {
        RubberBandBounce = 0, // 橡皮筋弹性回弹 (macOS style: pull away from boundary + spring back)
        HorizontalShake = 1,  // 左右阻尼摇头抖动 (2.5-cycle damped horizontal head-shake)
        ImpactThud = 2,       // 物理碰撞微震 (horizontal bounce + subtle vertical impact tremor)
        None = 3              // 关闭 (disabled)
    }

    /// <summary>
    /// 浮窗与光标徽章的强调色来源。
    /// </summary>
    internal enum OsdAccentSource
    {
        /// <summary>跟随 Windows 系统原生强调色（默认）。</summary>
        SystemAccent = 0,
        /// <summary>经典 macOS 苹果蓝（亮色 #007AFF / 暗色 #0A84FF）。</summary>
        AppleBlue = 1,
        /// <summary>跟随桌面壁纸云母派生色。</summary>
        WallpaperMica = 2
    }

    /// <summary>
    /// 输入法小方块的色彩语义模式。
    /// </summary>
    internal enum ImeBadgeColorMode
    {
        /// <summary>中英双色区分：中文/日文/大写开启用强调色实心白字，英文与大写关闭用中性磨砂底（推荐）。</summary>
        DualSemantic = 0,
        /// <summary>原生 macOS 统一强调色：中英文均采用强调色实心白字。</summary>
        UnifiedAccent = 1
    }

    /// <summary>
    /// 中文输入法徽章显示的单字字形策略。
    /// </summary>
    internal enum ChineseBadgeGlyphMode
    {
        /// <summary>自动识别当前系统中文输入方案（拼 / 五 / 搜 / 微 / 狼 / 仓 / 注，未知回退为 中）。</summary>
        AutoScheme = 0,
        /// <summary>始终显示「拼」。</summary>
        Pinyin = 1,
        /// <summary>始终显示「五」。</summary>
        Wubi = 2,
        /// <summary>始终显示「中」。</summary>
        Zhong = 3
    }

    internal enum TouchpadReleaseMode
    {
        SmartZeroStick = 0, // 普通拖窗 0ms 即抬即放；仅触控板边缘或 I-Beam 文本选区支持短时换气且单指一动立刻释放
        InstantRelease = 1  // 全场景抬起任意手指 0ms 立即释放左键
    }

    internal sealed class AppSettings
    {
        private static readonly object SyncLock = new object();
        private static AppSettings _current;

        public bool GuardEnabled { get; set; } = true;
        public bool ImeFlyoutEnabled { get; set; } = true;
        public bool FocusCaretBadgeEnabled { get; set; } = true;
        public bool CapsLockFlyoutEnabled { get; set; } = true;
        public bool WallpaperColorSyncEnabled { get; set; } = true;
        public int OsdTransparency { get; set; } = 30;
        public int OsdScalePercent { get; set; } = 135;
        public int OsdDisplayDurationMs { get; set; } = 1800;
        public OsdAnimationStyle StatusOsdAnimationStyle { get; set; } = OsdAnimationStyle.SpringPop;
        public DesktopBoundaryFeedbackStyle BoundaryFeedbackStyle { get; set; } = DesktopBoundaryFeedbackStyle.RubberBandBounce;
        public bool ThreeFingerDragEnabled { get; set; } = true;
        public int ThreeFingerDragSensitivity { get; set; } = 100;
        public TouchpadReleaseMode ThreeFingerReleaseMode { get; set; } = TouchpadReleaseMode.SmartZeroStick;
        public AppLanguage Language { get; set; } = AppLanguage.Auto;

        public bool OsdAnimationEnabled
        {
            get => StatusOsdAnimationStyle != OsdAnimationStyle.None;
            set
            {
                if (!value)
                {
                    StatusOsdAnimationStyle = OsdAnimationStyle.None;
                }
                else if (StatusOsdAnimationStyle == OsdAnimationStyle.None)
                {
                    StatusOsdAnimationStyle = OsdAnimationStyle.SpringPop;
                }
            }
        }

        public OsdPosition StatusOsdPosition { get; set; } = OsdPosition.FollowCursor;

        /// <summary>
        /// 跟随输入光标时，状态指示器相对于光标的锚点方位。
        /// </summary>
        public CaretRelativePosition CaretRelativePos { get; set; } = CaretRelativePosition.TopRight;

        /// <summary>
        /// 浮窗与光标徽章使用的强调色来源。
        /// </summary>
        public OsdAccentSource AccentSource { get; set; } = OsdAccentSource.SystemAccent;

        /// <summary>
        /// 输入法小方块的色彩语义模式（中英双色区分或统一强调色）。
        /// </summary>
        public ImeBadgeColorMode BadgeColorMode { get; set; } = ImeBadgeColorMode.DualSemantic;

        /// <summary>
        /// 中文输入法在光标小方块与胶囊徽标上显示的单字字形模式。
        /// </summary>
        public ChineseBadgeGlyphMode ChineseBadgeGlyph { get; set; } = ChineseBadgeGlyphMode.AutoScheme;

        public static AppSettings Current
        {
            get
            {
                if (_current == null)
                {
                    lock (SyncLock)
                    {
                        if (_current == null)
                        {
                            _current = Load();
                        }
                    }
                }
                return _current;
            }
        }

        public static string GetSettingsFilePath()
        {
            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            string dataDir = Path.Combine(baseDir, "Data");
            return Path.Combine(dataDir, "settings.json");
        }

        public static AppSettings Load()
        {
            AppSettings settings = new AppSettings();
            try
            {
                string filePath = GetSettingsFilePath();
                if (!File.Exists(filePath))
                {
                    return settings;
                }

                string json = File.ReadAllText(filePath, Encoding.UTF8);
                if (string.IsNullOrWhiteSpace(json))
                {
                    return settings;
                }

                settings.GuardEnabled = ReadBool(json, "GuardEnabled", true);
                settings.ImeFlyoutEnabled = ReadBool(json, "ImeFlyoutEnabled", true);
                settings.FocusCaretBadgeEnabled = ReadBool(json, "FocusCaretBadgeEnabled", true);
                settings.CapsLockFlyoutEnabled = ReadBool(json, "CapsLockFlyoutEnabled", true);
                settings.WallpaperColorSyncEnabled = ReadBool(json, "WallpaperColorSyncEnabled", true);

                string transStr = ReadString(json, "OsdTransparency", "30");
                if (int.TryParse(transStr, out int parsedTrans))
                {
                    settings.OsdTransparency = Math.Max(0, Math.Min(100, parsedTrans));
                }

                string scaleStr = ReadString(json, "OsdScalePercent", "135");
                if (int.TryParse(scaleStr, out int parsedScale))
                {
                    settings.OsdScalePercent = Math.Max(80, Math.Min(220, parsedScale));
                }

                string durStr = ReadString(json, "OsdDisplayDurationMs", "1800");
                if (int.TryParse(durStr, out int parsedDur))
                {
                    settings.OsdDisplayDurationMs = Math.Max(800, Math.Min(4000, parsedDur));
                }

                bool animEnabled = ReadBool(json, "OsdAnimationEnabled", true);
                settings.StatusOsdAnimationStyle = animEnabled ? OsdAnimationStyle.SpringPop : OsdAnimationStyle.None;

                string animStyleStr = ReadString(json, "StatusOsdAnimationStyle", string.Empty);
                if (!string.IsNullOrEmpty(animStyleStr))
                {
                    if (Enum.TryParse(animStyleStr, true, out OsdAnimationStyle parsedStyle) &&
                        Enum.IsDefined(typeof(OsdAnimationStyle), parsedStyle))
                    {
                        settings.StatusOsdAnimationStyle = parsedStyle;
                    }
                    else if (int.TryParse(animStyleStr, out int styleInt) &&
                             Enum.IsDefined(typeof(OsdAnimationStyle), styleInt))
                    {
                        settings.StatusOsdAnimationStyle = (OsdAnimationStyle)styleInt;
                    }
                }

                string posStr = ReadString(json, "StatusOsdPosition", "FollowCursor");
                if (Enum.TryParse(posStr, true, out OsdPosition parsedPos) && Enum.IsDefined(typeof(OsdPosition), parsedPos))
                {
                    settings.StatusOsdPosition = parsedPos;
                }
                else if (int.TryParse(posStr, out int posInt) && Enum.IsDefined(typeof(OsdPosition), posInt))
                {
                    settings.StatusOsdPosition = (OsdPosition)posInt;
                }

                string caretRelStr = ReadString(json, "CaretRelativePosition", "TopRight");
                if (Enum.TryParse(caretRelStr, true, out CaretRelativePosition parsedCaretRel) &&
                    Enum.IsDefined(typeof(CaretRelativePosition), parsedCaretRel))
                {
                    settings.CaretRelativePos = parsedCaretRel;
                }
                else if (int.TryParse(caretRelStr, out int caretRelInt) &&
                         Enum.IsDefined(typeof(CaretRelativePosition), caretRelInt))
                {
                    settings.CaretRelativePos = (CaretRelativePosition)caretRelInt;
                }

                string accentSrcStr = ReadString(json, "OsdAccentSource", "SystemAccent");
                if (Enum.TryParse(accentSrcStr, true, out OsdAccentSource parsedAccentSrc) &&
                    Enum.IsDefined(typeof(OsdAccentSource), parsedAccentSrc))
                {
                    settings.AccentSource = parsedAccentSrc;
                }
                else if (int.TryParse(accentSrcStr, out int accentSrcInt) &&
                         Enum.IsDefined(typeof(OsdAccentSource), accentSrcInt))
                {
                    settings.AccentSource = (OsdAccentSource)accentSrcInt;
                }

                string badgeColorStr = ReadString(json, "ImeBadgeColorMode", "DualSemantic");
                if (Enum.TryParse(badgeColorStr, true, out ImeBadgeColorMode parsedBadgeColor) &&
                    Enum.IsDefined(typeof(ImeBadgeColorMode), parsedBadgeColor))
                {
                    settings.BadgeColorMode = parsedBadgeColor;
                }
                else if (int.TryParse(badgeColorStr, out int badgeColorInt) &&
                         Enum.IsDefined(typeof(ImeBadgeColorMode), badgeColorInt))
                {
                    settings.BadgeColorMode = (ImeBadgeColorMode)badgeColorInt;
                }

                string zhGlyphStr = ReadString(json, "ChineseBadgeGlyphMode", "AutoScheme");
                if (Enum.TryParse(zhGlyphStr, true, out ChineseBadgeGlyphMode parsedZhGlyph) &&
                    Enum.IsDefined(typeof(ChineseBadgeGlyphMode), parsedZhGlyph))
                {
                    settings.ChineseBadgeGlyph = parsedZhGlyph;
                }
                else if (int.TryParse(zhGlyphStr, out int zhGlyphInt) &&
                         Enum.IsDefined(typeof(ChineseBadgeGlyphMode), zhGlyphInt))
                {
                    settings.ChineseBadgeGlyph = (ChineseBadgeGlyphMode)zhGlyphInt;
                }

                string langStr = ReadString(json, "Language", "Auto");
                if (Enum.TryParse(langStr, true, out AppLanguage parsedLang) && Enum.IsDefined(typeof(AppLanguage), parsedLang))
                {
                    settings.Language = parsedLang;
                }
                else if (int.TryParse(langStr, out int langInt) && Enum.IsDefined(typeof(AppLanguage), langInt))
                {
                    settings.Language = (AppLanguage)langInt;
                }

                string boundaryStr = ReadString(json, "BoundaryFeedbackStyle", "RubberBandBounce");
                if (Enum.TryParse(boundaryStr, true, out DesktopBoundaryFeedbackStyle parsedBoundary) &&
                    Enum.IsDefined(typeof(DesktopBoundaryFeedbackStyle), parsedBoundary))
                {
                    settings.BoundaryFeedbackStyle = parsedBoundary;
                }
                else if (int.TryParse(boundaryStr, out int boundaryInt) &&
                         Enum.IsDefined(typeof(DesktopBoundaryFeedbackStyle), boundaryInt))
                {
                    settings.BoundaryFeedbackStyle = (DesktopBoundaryFeedbackStyle)boundaryInt;
                }

                settings.ThreeFingerDragEnabled = ReadBool(json, "ThreeFingerDragEnabled", true);

                string tfdSensStr = ReadString(json, "ThreeFingerDragSensitivity", "100");
                if (int.TryParse(tfdSensStr, out int parsedSens))
                {
                    settings.ThreeFingerDragSensitivity = Math.Max(40, Math.Min(220, parsedSens));
                }

                string tfdRelStr = ReadString(json, "ThreeFingerReleaseMode", "SmartZeroStick");
                if (Enum.TryParse(tfdRelStr, true, out TouchpadReleaseMode parsedRel) &&
                    Enum.IsDefined(typeof(TouchpadReleaseMode), parsedRel))
                {
                    settings.ThreeFingerReleaseMode = parsedRel;
                }
                else if (int.TryParse(tfdRelStr, out int relInt) &&
                         Enum.IsDefined(typeof(TouchpadReleaseMode), relInt))
                {
                    settings.ThreeFingerReleaseMode = (TouchpadReleaseMode)relInt;
                }
            }
            catch (Exception ex)
            {
                Program.LogError("Failed to load Data/settings.json, using defaults", ex);
            }

            return settings;
        }

        public void Save()
        {
            lock (SyncLock)
            {
                try
                {
                    string filePath = GetSettingsFilePath();
                    string dir = Path.GetDirectoryName(filePath);
                    if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                    {
                        Directory.CreateDirectory(dir);
                    }

                    StringBuilder sb = new StringBuilder();
                    sb.AppendLine("{");
                    sb.AppendLine("  \"GuardEnabled\": " + (GuardEnabled ? "true" : "false") + ",");
                    sb.AppendLine("  \"ImeFlyoutEnabled\": " + (ImeFlyoutEnabled ? "true" : "false") + ",");
                    sb.AppendLine("  \"FocusCaretBadgeEnabled\": " + (FocusCaretBadgeEnabled ? "true" : "false") + ",");
                    sb.AppendLine("  \"CapsLockFlyoutEnabled\": " + (CapsLockFlyoutEnabled ? "true" : "false") + ",");
                    sb.AppendLine("  \"WallpaperColorSyncEnabled\": " + (WallpaperColorSyncEnabled ? "true" : "false") + ",");
                    sb.AppendLine("  \"OsdTransparency\": " + OsdTransparency.ToString() + ",");
                    sb.AppendLine("  \"OsdScalePercent\": " + OsdScalePercent.ToString() + ",");
                    sb.AppendLine("  \"OsdDisplayDurationMs\": " + OsdDisplayDurationMs.ToString() + ",");
                    sb.AppendLine("  \"OsdAnimationEnabled\": " + (OsdAnimationEnabled ? "true" : "false") + ",");
                    sb.AppendLine("  \"StatusOsdAnimationStyle\": \"" + StatusOsdAnimationStyle.ToString() + "\",");
                    sb.AppendLine("  \"StatusOsdPosition\": \"" + StatusOsdPosition.ToString() + "\",");
                    sb.AppendLine("  \"CaretRelativePosition\": \"" + CaretRelativePos.ToString() + "\",");
                    sb.AppendLine("  \"OsdAccentSource\": \"" + AccentSource.ToString() + "\",");
                    sb.AppendLine("  \"ImeBadgeColorMode\": \"" + BadgeColorMode.ToString() + "\",");
                    sb.AppendLine("  \"ChineseBadgeGlyphMode\": \"" + ChineseBadgeGlyph.ToString() + "\",");
                    sb.AppendLine("  \"BoundaryFeedbackStyle\": \"" + BoundaryFeedbackStyle.ToString() + "\",");
                    sb.AppendLine("  \"ThreeFingerDragEnabled\": " + (ThreeFingerDragEnabled ? "true" : "false") + ",");
                    sb.AppendLine("  \"ThreeFingerDragSensitivity\": " + ThreeFingerDragSensitivity.ToString() + ",");
                    sb.AppendLine("  \"ThreeFingerReleaseMode\": \"" + ThreeFingerReleaseMode.ToString() + "\",");
                    sb.AppendLine("  \"Language\": \"" + Language.ToString() + "\"");
                    sb.AppendLine("}");

                    string tempPath = filePath + ".tmp";
                    File.WriteAllText(tempPath, sb.ToString(), Encoding.UTF8);
                    if (File.Exists(filePath))
                    {
                        File.Delete(filePath);
                    }
                    File.Move(tempPath, filePath);
                }
                catch (Exception ex)
                {
                    Program.LogError("Failed to save Data/settings.json", ex);
                }
            }
        }

        private static bool ReadBool(string json, string key, bool defaultValue)
        {
            Match m = Regex.Match(
                json,
                "\"" + Regex.Escape(key) + "\"\\s*:\\s*(true|false)",
                RegexOptions.IgnoreCase);
            if (m.Success)
            {
                return string.Equals(m.Groups[1].Value, "true", StringComparison.OrdinalIgnoreCase);
            }
            return defaultValue;
        }

        private static string ReadString(string json, string key, string defaultValue)
        {
            Match m = Regex.Match(
                json,
                "\"" + Regex.Escape(key) + "\"\\s*:\\s*\"?([A-Za-z0-9_]+)\"?",
                RegexOptions.IgnoreCase);
            if (m.Success)
            {
                return m.Groups[1].Value;
            }
            return defaultValue;
        }
    }
}
