using System;
using System.Runtime.InteropServices;
using System.Text;

namespace FluentOsdPro
{
    internal static class NativeWindowStyler
    {
        private const int GwlExStyle = -20;
        private const int WsExToolWindow = 0x00000080;
        private const int WsExNoActivate = 0x08000000;
        private const int WsExTransparent = 0x00000020;

        private const int SmRemoteSession = 0x1000;
        private const uint DisplayDeviceAttachedToDesktop = 0x00000001;
        private const uint DisplayDevicePrimaryDevice = 0x00000004;
        private const uint DisplayDeviceMirroringDriver = 0x00000008;

        // Windows CCD (QueryDisplayConfig) constants
        private const uint QdcOnlyActivePaths = 0x00000002;
        private const uint OutputTechMiracast = 15;          // DISPLAYCONFIG_OUTPUT_TECHNOLOGY_MIRACAST
        private const uint OutputTechIndirectWired = 16;     // DISPLAYCONFIG_OUTPUT_TECHNOLOGY_INDIRECT_WIRED
        private const uint OutputTechIndirectVirtual = 17;   // DISPLAYCONFIG_OUTPUT_TECHNOLOGY_INDIRECT_VIRTUAL

        private static readonly object DisplayProbeLock = new object();
        private static bool _cachedIsVirtualDisplay;
        private static long _lastDisplayProbeTick = -100000L;
        private static string _lastLoggedDisplaySignature = string.Empty;
        private const long DisplayProbeCacheMs = 2500L;

        private const uint SwpNoSize = 0x0001;
        private const uint SwpNoMove = 0x0002;
        private const uint SwpNoZOrder = 0x0004;
        private const uint SwpNoActivate = 0x0010;
        private const uint SwpFrameChanged = 0x0020;
        private const uint SwpNoOwnerZOrder = 0x0200;
        private const uint SwpNoSendChanging = 0x0400;

        private const int DwmwaUseImmersiveDarkMode = 20;
        private const int DwmwaWindowCornerPreference = 33;
        private const int DwmwaBorderColor = 34;
        private const int DwmwaSystemBackdropType = 38;
        private const int DwmwcpRound = 2;
        private const int DwmColorDefault = unchecked((int)0xFFFFFFFF);
        private const int WcaAccentPolicy = 19;
        private const uint AcrylicOpacity = 175;
        private const uint DarkTintColor = 0x2C2C2C;
        private const uint LightTintColor = 0xFCFCFC;

        [StructLayout(LayoutKind.Sequential)]
        private struct Margins
        {
            public int cxLeftWidth;
            public int cxRightWidth;
            public int cyTopHeight;
            public int cyBottomHeight;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct AccentPolicy
        {
            public int AccentState;
            public int AccentFlags;
            public int GradientColor;
            public int AnimationId;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WindowCompositionAttributeData
        {
            public int Attribute;
            public IntPtr Data;
            public int SizeOfData;
        }

        private enum AccentState
        {
            Disabled = 0,
            EnableAcrylicBlurBehind = 4
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct DisplayDevice
        {
            public int cb;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
            public string DeviceName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
            public string DeviceString;
            public uint StateFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
            public string DeviceID;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
            public string DeviceKey;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Luid
        {
            public uint LowPart;
            public int HighPart;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DisplayConfigRational
        {
            public uint Numerator;
            public uint Denominator;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DisplayConfigPathSourceInfo
        {
            public Luid adapterId;
            public uint id;
            public uint modeInfoIdx;
            public uint statusFlags;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DisplayConfigPathTargetInfo
        {
            public Luid adapterId;
            public uint id;
            public uint modeInfoIdx;
            public uint outputTechnology;
            public uint rotation;
            public uint scaling;
            public DisplayConfigRational refreshRate;
            public uint scanLineOrdering;
            public int targetAvailable;
            public uint statusFlags;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DisplayConfigPathInfo
        {
            public DisplayConfigPathSourceInfo sourceInfo;
            public DisplayConfigPathTargetInfo targetInfo;
            public uint flags;
        }

        [StructLayout(LayoutKind.Explicit, Size = 64)]
        private struct DisplayConfigModeInfo
        {
            [FieldOffset(0)] public uint infoType;
            [FieldOffset(4)] public uint id;
            [FieldOffset(8)] public Luid adapterId;
        }

        [DllImport("user32.dll")]
        private static extern int GetDisplayConfigBufferSizes(
            uint flags,
            out uint numPathArrayElements,
            out uint numModeInfoArrayElements);

        [DllImport("user32.dll")]
        private static extern int QueryDisplayConfig(
            uint flags,
            ref uint numPathArrayElements,
            [Out] DisplayConfigPathInfo[] pathInfoArray,
            ref uint numModeInfoArrayElements,
            [Out] DisplayConfigModeInfo[] modeInfoArray,
            IntPtr currentTopologyId);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool EnumDisplayDevices(
            string lpDevice,
            uint iDevNum,
            ref DisplayDevice lpDisplayDevice,
            uint dwFlags);

        [DllImport("user32.dll")]
        private static extern int GetSystemMetrics(int nIndex);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int dwAttribute, ref int pvAttribute, int cbAttribute);

        [DllImport("dwmapi.dll")]
        private static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref Margins pMarInset);

        [DllImport("user32.dll")]
        private static extern int SetWindowCompositionAttribute(IntPtr hwnd, ref WindowCompositionAttributeData data);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetWindowPos(
            IntPtr hWnd,
            IntPtr hWndInsertAfter,
            int X,
            int Y,
            int cx,
            int cy,
            uint uFlags);

        public static bool ShouldUseAcrylicForDisplay(bool forceRefresh = false)
        {
            if (!ThemeService.IsSystemTransparencyEnabled())
            {
                return false;
            }

            return !IsVirtualOrRemoteDisplayActive(forceRefresh);
        }

        public static bool IsVirtualOrRemoteDisplayActive(bool forceRefresh = false)
        {
            long now = Program.MonotonicTickMs();
            lock (DisplayProbeLock)
            {
                if (!forceRefresh && (now - _lastDisplayProbeTick) < DisplayProbeCacheMs)
                {
                    return _cachedIsVirtualDisplay;
                }

                bool isVirtual = ProbeVirtualOrRemoteDisplay(out string signature);
                _cachedIsVirtualDisplay = isVirtual;
                _lastDisplayProbeTick = now;

                if (!string.Equals(_lastLoggedDisplaySignature, signature, StringComparison.Ordinal))
                {
                    _lastLoggedDisplaySignature = signature;
                    Program.LogInfo("[Display] Active display probe: " + signature + " -> VirtualDisplayFallback=" + isVirtual);
                }

                return isVirtual;
            }
        }

        private static bool ProbeVirtualOrRemoteDisplay(out string signature)
        {
            if (GetSystemMetrics(SmRemoteSession) != 0)
            {
                signature = "RemoteSession(SM_REMOTESESSION=1)";
                return true;
            }

            StringBuilder sb = new StringBuilder();

            // 1. Generic OS-level check via Windows CCD (QueryDisplayConfig):
            //    All WDDM Indirect Display Drivers (IDD / virtual monitors / Miracast) report
            //    INDIRECT_VIRTUAL (17), INDIRECT_WIRED (16), or MIRACAST (15) regardless of vendor.
            bool ccdIndirectDetected = ProbeIndirectDisplayPaths(sb);

            // 2. Generic PnP bus-level check via EnumDisplayDevices:
            //    Physical GPUs attach on hardware buses (PCI\, ACPI\, USB\);
            //    software/virtual display drivers attach on ROOT\, SWD\, UMB\, mirroring, or empty DeviceID.
            int attachedCount = 0;
            int nonHardwareBusCount = 0;
            bool primaryIsNonHardwareBus = false;

            try
            {
                for (uint i = 0; i < 64; i++)
                {
                    DisplayDevice adapter = new DisplayDevice { cb = Marshal.SizeOf(typeof(DisplayDevice)) };
                    if (!EnumDisplayDevices(null, i, ref adapter, 0))
                    {
                        break;
                    }

                    if ((adapter.StateFlags & DisplayDeviceAttachedToDesktop) == 0)
                    {
                        continue;
                    }

                    attachedCount++;
                    bool isPrimary = (adapter.StateFlags & DisplayDevicePrimaryDevice) != 0;
                    bool isMirror = (adapter.StateFlags & DisplayDeviceMirroringDriver) != 0;
                    bool isNonHardwareBus = isMirror || IsSoftwareOrNonHardwareDisplayBus(adapter.DeviceID);

                    if (isNonHardwareBus)
                    {
                        nonHardwareBusCount++;
                        if (isPrimary)
                        {
                            primaryIsNonHardwareBus = true;
                        }
                    }

                    if (sb.Length > 0)
                    {
                        sb.Append(" | ");
                    }
                    sb.Append(adapter.DeviceName);
                    if (isPrimary) sb.Append("*");
                    sb.Append("[Bus=").Append(string.IsNullOrEmpty(adapter.DeviceID) ? "<empty>" : adapter.DeviceID);
                    sb.Append(";NonHw=").Append(isNonHardwareBus ? "1" : "0").Append("]");
                }
            }
            catch (Exception ex)
            {
                if (sb.Length > 0) sb.Append(" | ");
                sb.Append("EnumError(").Append(ex.Message).Append(")");
            }

            signature = sb.Length > 0 ? sb.ToString() : "NoAttachedDisplay";
            bool busVirtual = (attachedCount > 0 && nonHardwareBusCount == attachedCount) || primaryIsNonHardwareBus;
            return ccdIndirectDetected || busVirtual;
        }

        private static bool ProbeIndirectDisplayPaths(StringBuilder sb)
        {
            try
            {
                if (GetDisplayConfigBufferSizes(QdcOnlyActivePaths, out uint pathCount, out uint modeCount) != 0 || pathCount == 0)
                {
                    return false;
                }

                DisplayConfigPathInfo[] paths = new DisplayConfigPathInfo[pathCount];
                DisplayConfigModeInfo[] modes = new DisplayConfigModeInfo[Math.Max(1u, modeCount)];
                if (QueryDisplayConfig(QdcOnlyActivePaths, ref pathCount, paths, ref modeCount, modes, IntPtr.Zero) != 0)
                {
                    return false;
                }

                int totalActive = 0;
                int indirectCount = 0;
                for (int i = 0; i < pathCount; i++)
                {
                    uint tech = paths[i].targetInfo.outputTechnology;
                    totalActive++;
                    bool isIndirect = tech == OutputTechIndirectVirtual ||
                                      tech == OutputTechIndirectWired ||
                                      tech == OutputTechMiracast;
                    if (isIndirect)
                    {
                        indirectCount++;
                    }

                    if (sb.Length > 0) sb.Append(" | ");
                    sb.Append("CCD[").Append(FormatOutputTechnology(tech)).Append("]");
                }

                // Trigger fallback when all active outputs are indirect/virtual (e.g., headless remote virtual screen)
                return totalActive > 0 && indirectCount == totalActive;
            }
            catch
            {
                return false;
            }
        }

        private static bool IsSoftwareOrNonHardwareDisplayBus(string deviceId)
        {
            if (string.IsNullOrWhiteSpace(deviceId))
            {
                return true;
            }

            // Standard Windows PnP software enumerator buses (vendor-agnostic):
            // ROOT\ (root-enumerated virtual/indirect drivers & BasicDisplay), SWD\ (Software Device), UMB\ (User-Mode Bus).
            return deviceId.StartsWith("ROOT\\", StringComparison.OrdinalIgnoreCase) ||
                   deviceId.StartsWith("SWD\\", StringComparison.OrdinalIgnoreCase) ||
                   deviceId.StartsWith("UMB\\", StringComparison.OrdinalIgnoreCase);
        }

        private static string FormatOutputTechnology(uint tech)
        {
            switch (tech)
            {
                case 0: return "HD15/VGA(0)";
                case 4: return "DVI(4)";
                case 5: return "HDMI(5)";
                case 10: return "DP_EXT(10)";
                case 11: return "DP_EMB(11)";
                case 15: return "MIRACAST(15)";
                case 16: return "INDIRECT_WIRED(16)";
                case 17: return "INDIRECT_VIRTUAL(17)";
                case 0x80000000u: return "INTERNAL";
                default: return "Tech(" + tech + ")";
            }
        }

        public static void ApplyOsdWindowStyle(
            IntPtr hwnd,
            bool isDarkTheme,
            bool enableAcrylic,
            bool clickThrough = true,
            bool forceResetAccent = false)
        {
            if (hwnd == IntPtr.Zero)
            {
                return;
            }

            try
            {
                int exStyle = GetWindowLong(hwnd, GwlExStyle);
                int desiredFlags = WsExToolWindow | WsExNoActivate | (clickThrough ? WsExTransparent : 0);
                SetWindowLong(hwnd, GwlExStyle, exStyle | desiredFlags);

                int round = DwmwcpRound;
                int noSystemBackdrop = 1; // DWMSBT_NONE
                int defaultDwmBorder = DwmColorDefault;
                DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref round, sizeof(int));
                DwmSetWindowAttribute(hwnd, DwmwaSystemBackdropType, ref noSystemBackdrop, sizeof(int));
                DwmSetWindowAttribute(hwnd, DwmwaBorderColor, ref defaultDwmBorder, sizeof(int));

                // Extend frame -1 into client area only when acrylic blur is enabled;
                // for solid fallback (virtual/remote displays or transparency disabled), reset margins to 0
                // so DWM renders a standard opaque rounded card that all remote capture pipelines capture reliably.
                Margins margins = enableAcrylic
                    ? new Margins
                    {
                        cxLeftWidth = -1,
                        cxRightWidth = -1,
                        cyTopHeight = -1,
                        cyBottomHeight = -1
                    }
                    : new Margins
                    {
                        cxLeftWidth = 0,
                        cxRightWidth = 0,
                        cyTopHeight = 0,
                        cyBottomHeight = 0
                    };
                DwmExtendFrameIntoClientArea(hwnd, ref margins);

                int dark = isDarkTheme ? 1 : 0;
                DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref dark, sizeof(int));

                ApplyAcrylicBlur(hwnd, isDarkTheme, enableAcrylic, forceResetAccent);

                if (forceResetAccent || !enableAcrylic)
                {
                    SetWindowPos(
                        hwnd,
                        IntPtr.Zero,
                        0,
                        0,
                        0,
                        0,
                        SwpNoMove | SwpNoSize | SwpNoZOrder | SwpNoOwnerZOrder | SwpNoActivate | SwpFrameChanged | SwpNoSendChanging);
                }
            }
            catch
            {
            }
        }

        public static void ApplyAcrylicBlur(IntPtr hwnd, bool isDarkTheme, bool enableAcrylic, bool forceReset = false)
        {
            if (hwnd == IntPtr.Zero)
            {
                return;
            }

            // GradientColor layout is 0xAABBGGRR (NOT RGB). Use FluentOsdPro's own
            // standalone wallpaper Mica color + user-configured OsdTransparency (0..100).
            uint tint = isDarkTheme ? DarkTintColor : LightTintColor;
            int transPct = Math.Max(0, Math.Min(100, AppSettings.Current.OsdTransparency));
            uint alpha = (uint)Math.Max(1, Math.Min(255, (int)Math.Round(255.0 * (1.0 - transPct / 100.0))));
            System.Windows.Media.Color mica;
            if (TaskbarMicaSync.TryGetForTheme(isDarkTheme, out mica))
            {
                tint = ((uint)mica.B << 16) | ((uint)mica.G << 8) | mica.R;
            }

            if (forceReset && enableAcrylic)
            {
                // Toggle Disabled (0) -> EnableAcrylicBlurBehind (4) so uDWM never skips recreating
                // an invalidated CAcrylicSheet visual after display rotation / mode switches.
                SetAccentPolicyCore(hwnd, new AccentPolicy
                {
                    AccentState = (int)AccentState.Disabled,
                    AccentFlags = 0,
                    GradientColor = 0
                });
            }

            AccentPolicy accent = new AccentPolicy
            {
                AccentState = enableAcrylic
                    ? (int)AccentState.EnableAcrylicBlurBehind
                    : (int)AccentState.Disabled,
                AccentFlags = 0,
                GradientColor = unchecked((int)((alpha << 24) | tint))
            };

            SetAccentPolicyCore(hwnd, accent);
        }

        private static void SetAccentPolicyCore(IntPtr hwnd, AccentPolicy accent)
        {
            int size = Marshal.SizeOf(accent);
            IntPtr ptr = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(accent, ptr, false);
                WindowCompositionAttributeData data = new WindowCompositionAttributeData
                {
                    Attribute = WcaAccentPolicy,
                    SizeOfData = size,
                    Data = ptr
                };
                SetWindowCompositionAttribute(hwnd, ref data);
            }
            catch
            {
            }
            finally
            {
                Marshal.FreeHGlobal(ptr);
            }
        }
    }
}
