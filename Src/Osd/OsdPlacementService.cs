using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Text;
using System.Windows.Media;

namespace FluentOsdPro
{
    internal readonly struct OsdPlacement
    {
        public OsdPlacement(double left, double finalTop, double startTop, double dpiScaleX, double dpiScaleY)
        {
            Left = left;
            FinalTop = finalTop;
            StartTop = startTop;
            DpiScaleX = dpiScaleX <= 0 ? 1.0 : dpiScaleX;
            DpiScaleY = dpiScaleY <= 0 ? 1.0 : dpiScaleY;
        }

        public double Left { get; }
        public double FinalTop { get; }
        public double StartTop { get; }
        public double DpiScaleX { get; }
        public double DpiScaleY { get; }

        public int LeftPx => (int)Math.Round(Left * DpiScaleX);
        public int FinalTopPx => (int)Math.Round(FinalTop * DpiScaleY);
        public int StartTopPx => (int)Math.Round(StartTop * DpiScaleY);
    }

    internal readonly struct ExactCaretAnchor
    {
        public ExactCaretAnchor(IntPtr hwnd, int xPx, int yPx, int heightPx, string strategy)
        {
            Hwnd = hwnd;
            XPx = xPx;
            YPx = yPx;
            HeightPx = heightPx;
            Strategy = strategy ?? string.Empty;
        }

        public IntPtr Hwnd { get; }
        public int XPx { get; }
        public int YPx { get; }
        public int HeightPx { get; }
        public string Strategy { get; }
    }

    internal static class OsdPlacementService
    {
        private const uint MonitorDefaultToNearest = 0x00000002;
        private const uint ObjIdClient = 0xFFFFFFFC;
        private const uint ObjIdCaret = 0xFFFFFFF8;
        private const uint WmGetObject = 0x003D;
        private const uint SmtoAbortIfHung = 0x0002;
        private const uint ClsctxInprocServer = 1;
        private const int UiaValuePatternId = 10002;
        private const int UiaTextPatternId = 10014;
        private const int UiaTextPattern2Id = 10024;
        private const int UiaBoundingRectanglePropertyId = 30001;
        private const int UiaControlTypePropertyId = 30003;
        private const int UiaIsReadOnlyAttributeId = 40015;
        private const double BottomScreenMinMarginDip = 28.0;
        private const double AboveTaskbarGapDip = 18.0;
        private const double CornerMarginDip = 24.0;
        private const double StackSpacingDip = 10.0;
        private const double TopSlideOffsetDip = 10.0;
        private const double BottomSlideOffsetDip = 10.0;
        private const double CursorSlideOffsetDip = 3.0;

        private static Guid IidIAccessible = new Guid("618736E0-3C3D-11CF-810C-00AA00389B71");
        private static Guid ClsidCUIAutomation8 = new Guid("E22AD333-B25F-460C-83D0-0581107395C9");
        private static Guid ClsidCUIAutomation = new Guid("FF48DBA4-60EF-4201-AA87-54103EEF594E");
        private static Guid IidIUIAutomation = new Guid("30CBE57D-D9D0-452A-AB13-7AC5AC4825EE");
        private static Guid IidIUIAutomationTextPattern = new Guid("32EBA289-3583-42C9-9C59-3B6D9A1E9B6A");
        private static Guid IidIUIAutomationTextPattern2 = new Guid("506A921A-FCC9-409F-B23B-37EB74106872");

        private static long _lastCaretLookupTick = -10000L;
        private static IntPtr _lastCaretLookupFg;
        private static bool _lastCaretLookupSuccess;
        private static int _lastCaretXPx;
        private static int _lastCaretYPx;
        private static int _lastCaretHeightPx;
        private static string _lastCaretStrategy = string.Empty;
        private static IntPtr _lastWarmedFg;
        private static long _lastWarmedTick = -10000L;
        private static long _caretInvalidationVersion = 1;
        private static int _passiveMsaaMissStreak;
        private static IntPtr _passiveFollowLastFg;
        private static readonly uint OwnProcessId = (uint)System.Diagnostics.Process.GetCurrentProcess().Id;
        private static readonly object _caretCacheLock = new object();

        public static long CaretInvalidationVersion => System.Threading.Interlocked.Read(ref _caretInvalidationVersion);

        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int ComGetFocusedElementDelegate(IntPtr thisPtr, out IntPtr element);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int ComElementFromHandleDelegate(IntPtr thisPtr, IntPtr hwnd, out IntPtr element);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int ComGetRawViewWalkerDelegate(IntPtr thisPtr, out IntPtr walker);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int ComTreeWalkerNavigateDelegate(IntPtr thisPtr, IntPtr element, out IntPtr targetElement);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int ComGetCurrentPatternDelegate(IntPtr thisPtr, int patternId, out IntPtr patternObj);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int ComGetCurrentControlTypeDelegate(IntPtr thisPtr, out int controlType);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int ComGetCurrentBoolPropertyDelegate(IntPtr thisPtr, out int retVal);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int ComGetCurrentBoundingRectDelegate(IntPtr thisPtr, out Win32Rect rect);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int ComGetCaretRangeDelegate(IntPtr thisPtr, out int isActive, out IntPtr caretRange);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int ComGetSelectionDelegate(IntPtr thisPtr, out IntPtr rangeArray);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int ComRangeArrayGetLengthDelegate(IntPtr thisPtr, out int length);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int ComRangeArrayGetElementDelegate(IntPtr thisPtr, int index, out IntPtr element);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int ComTextRangeCloneDelegate(IntPtr thisPtr, out IntPtr clonedRange);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int ComTextRangeExpandToEnclosingUnitDelegate(IntPtr thisPtr, int unit);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int ComTextRangeGetAttributeValueDelegate(IntPtr thisPtr, int attributeId, IntPtr pRetValVariant);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int ComTextRangeGetBoundingRectanglesDelegate(IntPtr thisPtr, out IntPtr safeArray);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int ComValuePatternGetIsReadOnlyDelegate(IntPtr thisPtr, out int isReadOnly);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int ComTextRangeMoveEndpointByUnitDelegate(IntPtr thisPtr, int endpoint, int unit, int count, out int moved);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int ComTextRangeMoveEndpointByRangeDelegate(IntPtr thisPtr, int targetEndpoint, IntPtr srcRange, int srcEndpoint);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int ComAccLocationDelegate(IntPtr thisPtr, out int pxLeft, out int pyTop, out int pcxWidth, out int pcyHeight, IntPtr varChild);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int ComGetAccNameDelegate(IntPtr thisPtr, IntPtr varChild, out IntPtr pszName);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int ComGetAccFocusDelegate(IntPtr thisPtr, IntPtr pvarChild);

        [StructLayout(LayoutKind.Sequential)]
        private struct GuiThreadInfo
        {
            public int cbSize;
            public uint flags;
            public IntPtr hwndActive;
            public IntPtr hwndFocus;
            public IntPtr hwndCapture;
            public IntPtr hwndMenuOwner;
            public IntPtr hwndMoveSize;
            public IntPtr hwndCaret;
            public Win32Rect rcCaret;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct Win32Point
        {
            public int X;
            public int Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct Win32Rect
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct Win32MonitorInfo
        {
            public int cbSize;
            public Win32Rect rcMonitor;
            public Win32Rect rcWork;
            public uint dwFlags;
        }

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern uint GetCaretBlinkTime();

        [DllImport("user32.dll")]
        private static extern bool GetCursorPos(out Win32Point lpPoint);

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromPoint(Win32Point pt, uint dwFlags);

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

        [DllImport("user32.dll")]
        private static extern bool GetMonitorInfo(IntPtr hMonitor, ref Win32MonitorInfo lpmi);

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern IntPtr FindWindowEx(IntPtr hwndParent, IntPtr hwndChildAfter, string lpszClass, string lpszWindow);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetWindowRect(IntPtr hWnd, out Win32Rect lpRect);

        [DllImport("shcore.dll")]
        private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll")]
        private static extern bool GetGUIThreadInfo(uint idThread, ref GuiThreadInfo lpgui);

        [DllImport("user32.dll")]
        private static extern bool ClientToScreen(IntPtr hWnd, ref Win32Point lpPoint);

        [DllImport("oleacc.dll")]
        private static extern int AccessibleObjectFromWindow(
            IntPtr hwnd,
            uint dwId,
            ref Guid riid,
            [MarshalAs(UnmanagedType.Interface)] out object ppvObject);

        [DllImport("oleacc.dll", EntryPoint = "AccessibleObjectFromWindow")]
        private static extern int AccessibleObjectFromWindowPtr(
            IntPtr hwnd,
            uint dwId,
            ref Guid riid,
            out IntPtr ppvObject);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SendMessageTimeout(
            IntPtr hWnd,
            uint Msg,
            IntPtr wParam,
            IntPtr lParam,
            uint fuFlags,
            uint uTimeout,
            out IntPtr lpdwResult);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool EnumChildWindows(IntPtr hWndParent, EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

        [DllImport("ole32.dll")]
        private static extern int CoCreateInstance(
            ref Guid rclsid,
            IntPtr pUnkOuter,
            uint dwClsContext,
            ref Guid riid,
            out IntPtr ppv);

        [DllImport("oleaut32.dll")]
        private static extern int SafeArrayGetLBound(IntPtr psa, uint nDim, out int plLbound);

        [DllImport("oleaut32.dll")]
        private static extern int SafeArrayGetUBound(IntPtr psa, uint nDim, out int plUbound);

        [DllImport("oleaut32.dll")]
        private static extern int SafeArrayAccessData(IntPtr psa, out IntPtr ppvData);

        [DllImport("oleaut32.dll")]
        private static extern int SafeArrayUnaccessData(IntPtr psa);

        [DllImport("oleaut32.dll")]
        private static extern int SafeArrayDestroy(IntPtr psa);

        [DllImport("oleaut32.dll")]
        private static extern int VariantClear(IntPtr pvarg);

        public static OsdPlacement Calculate(
            Visual visual,
            double widthDip,
            double heightDip,
            OsdPosition position,
            Rect? stackAboveDipRect = null)
        {
            double dpiX = 1.0;
            double dpiY = 1.0;
            try
            {
                if (visual != null)
                {
                    DpiScale dpi = VisualTreeHelper.GetDpi(visual);
                    if (dpi.DpiScaleX > 0) dpiX = dpi.DpiScaleX;
                    if (dpi.DpiScaleY > 0) dpiY = dpi.DpiScaleY;
                }
            }
            catch
            {
            }

            Rect monitorBoundsDip = SystemParameters.WorkArea;
            double taskbarBottomInsetDip = 0.0;

            int caretXPx = 0;
            int caretYPx = 0;
            int caretHeightPx = 18;
            bool hasTextCaret = false;

            IntPtr hMon;
            if (position == OsdPosition.FollowCursor &&
                TryGetTextCaretPhysicalPoint(out caretXPx, out caretYPx, out caretHeightPx))
            {
                hasTextCaret = true;
                hMon = MonitorFromPoint(new Win32Point { X = caretXPx, Y = caretYPx }, MonitorDefaultToNearest);
            }
            else
            {
                hMon = ResolveActiveMonitor();
            }

            if (hMon != IntPtr.Zero)
            {
                try
                {
                    if (GetDpiForMonitor(hMon, 0, out uint monDpiX, out uint monDpiY) == 0 &&
                        monDpiX > 0 && monDpiY > 0)
                    {
                        dpiX = monDpiX / 96.0;
                        dpiY = monDpiY / 96.0;
                    }
                }
                catch
                {
                }

                Win32MonitorInfo mi = new Win32MonitorInfo { cbSize = Marshal.SizeOf(typeof(Win32MonitorInfo)) };
                if (GetMonitorInfo(hMon, ref mi))
                {
                    double mLeft = mi.rcMonitor.Left / dpiX;
                    double mTop = mi.rcMonitor.Top / dpiY;
                    double mWidth = Math.Max(320.0, (mi.rcMonitor.Right - mi.rcMonitor.Left) / dpiX);
                    double mHeight = Math.Max(200.0, (mi.rcMonitor.Bottom - mi.rcMonitor.Top) / dpiY);
                    monitorBoundsDip = new Rect(mLeft, mTop, mWidth, mHeight);
                    taskbarBottomInsetDip = GetVisibleBottomTaskbarInsetDip(hMon, ref mi, dpiY);
                }
            }

            double left;
            double finalTop;
            double startTop;

            // InputSourcePro behavior (PreferencesVM+IndicatorPosition.swift):
            // If FollowCursor is selected but no text caret / input field is active, fall back to DEFAULT (SameAsVolume),
            // NEVER jumping to the mouse pointer.
            OsdPosition effectivePosition = (position == OsdPosition.FollowCursor && !hasTextCaret)
                ? OsdPosition.SameAsVolume
                : position;

            switch (effectivePosition)
            {
                case OsdPosition.FollowCursor:
                    {
                        double anchorXDip = caretXPx / dpiX;
                        double anchorYDip = caretYPx / dpiY;
                        double anchorHDip = Math.Max(14.0, caretHeightPx / dpiY);

                        ComputeCaretRelativeCoordinates(
                            anchorXDip,
                            anchorYDip,
                            anchorHDip,
                            widthDip,
                            heightDip,
                            monitorBoundsDip,
                            taskbarBottomInsetDip,
                            AppSettings.Current.CaretRelativePos,
                            out left,
                            out finalTop,
                            out startTop);
                        break;
                    }

                case OsdPosition.TopLeft:
                    left = monitorBoundsDip.Left + CornerMarginDip;
                    finalTop = monitorBoundsDip.Top + CornerMarginDip;
                    startTop = Math.Max(monitorBoundsDip.Top + 2.0, finalTop - TopSlideOffsetDip);
                    break;

                case OsdPosition.TopRight:
                    left = monitorBoundsDip.Right - widthDip - CornerMarginDip;
                    finalTop = monitorBoundsDip.Top + CornerMarginDip;
                    startTop = Math.Max(monitorBoundsDip.Top + 2.0, finalTop - TopSlideOffsetDip);
                    break;

                case OsdPosition.TopCenter:
                    left = monitorBoundsDip.Left + ((monitorBoundsDip.Width - widthDip) / 2.0);
                    finalTop = monitorBoundsDip.Top + CornerMarginDip;
                    startTop = Math.Max(monitorBoundsDip.Top + 2.0, finalTop - TopSlideOffsetDip);
                    break;

                case OsdPosition.BottomLeft:
                    {
                        double bottomInset = Math.Max(CornerMarginDip, taskbarBottomInsetDip + CornerMarginDip);
                        left = monitorBoundsDip.Left + CornerMarginDip;
                        finalTop = monitorBoundsDip.Bottom - heightDip - bottomInset;
                        startTop = Math.Min(monitorBoundsDip.Bottom - heightDip - 2.0, finalTop + BottomSlideOffsetDip);
                        break;
                    }

                case OsdPosition.BottomRight:
                    {
                        double bottomInset = Math.Max(CornerMarginDip, taskbarBottomInsetDip + CornerMarginDip);
                        left = monitorBoundsDip.Right - widthDip - CornerMarginDip;
                        finalTop = monitorBoundsDip.Bottom - heightDip - bottomInset;
                        startTop = Math.Min(monitorBoundsDip.Bottom - heightDip - 2.0, finalTop + BottomSlideOffsetDip);
                        break;
                    }

                case OsdPosition.SameAsVolume:
                default:
                    {
                        double bottomOffsetDip = Math.Max(BottomScreenMinMarginDip, taskbarBottomInsetDip + AboveTaskbarGapDip);
                        left = monitorBoundsDip.Left + ((monitorBoundsDip.Width - widthDip) / 2.0);
                        finalTop = monitorBoundsDip.Bottom - heightDip - bottomOffsetDip;
                        if (stackAboveDipRect.HasValue && !stackAboveDipRect.Value.IsEmpty)
                        {
                            double candidateTop = stackAboveDipRect.Value.Top - heightDip - StackSpacingDip;
                            if (candidateTop < finalTop)
                            {
                                finalTop = candidateTop;
                            }
                        }
                        startTop = Math.Min(monitorBoundsDip.Bottom - heightDip - 2.0, finalTop + BottomSlideOffsetDip);
                        break;
                    }
            }

            return new OsdPlacement(Math.Round(left), Math.Round(finalTop), Math.Round(startTop), dpiX, dpiY);
        }

        /// <summary>
        /// Resolves exact screen placement for a compact macOS-style caret badge directly from a pre-verified
        /// physical text caret coordinate without re-querying UIA on the UI thread.
        /// </summary>
        public static OsdPlacement CalculateAtExactCaret(
            double widthDip,
            double heightDip,
            ExactCaretAnchor anchor)
        {
            double dpiX = 1.0;
            double dpiY = 1.0;
            Rect monitorBoundsDip = SystemParameters.WorkArea;
            double taskbarBottomInsetDip = 0.0;

            IntPtr hMon = MonitorFromPoint(new Win32Point { X = anchor.XPx, Y = anchor.YPx }, MonitorDefaultToNearest);
            if (hMon == IntPtr.Zero)
            {
                hMon = ResolveActiveMonitor();
            }

            if (hMon != IntPtr.Zero)
            {
                try
                {
                    if (GetDpiForMonitor(hMon, 0, out uint monDpiX, out uint monDpiY) == 0 &&
                        monDpiX > 0 && monDpiY > 0)
                    {
                        dpiX = monDpiX / 96.0;
                        dpiY = monDpiY / 96.0;
                    }
                }
                catch
                {
                }

                Win32MonitorInfo mi = new Win32MonitorInfo { cbSize = Marshal.SizeOf(typeof(Win32MonitorInfo)) };
                if (GetMonitorInfo(hMon, ref mi))
                {
                    double mLeft = mi.rcMonitor.Left / dpiX;
                    double mTop = mi.rcMonitor.Top / dpiY;
                    double mWidth = Math.Max(320.0, (mi.rcMonitor.Right - mi.rcMonitor.Left) / dpiX);
                    double mHeight = Math.Max(200.0, (mi.rcMonitor.Bottom - mi.rcMonitor.Top) / dpiY);
                    monitorBoundsDip = new Rect(mLeft, mTop, mWidth, mHeight);
                    taskbarBottomInsetDip = GetVisibleBottomTaskbarInsetDip(hMon, ref mi, dpiY);
                }
            }

            double anchorXDip = anchor.XPx / dpiX;
            double anchorYDip = anchor.YPx / dpiY;
            double anchorHDip = Math.Max(14.0, anchor.HeightPx / dpiY);

            ComputeCaretRelativeCoordinates(
                anchorXDip,
                anchorYDip,
                anchorHDip,
                widthDip,
                heightDip,
                monitorBoundsDip,
                taskbarBottomInsetDip,
                AppSettings.Current.CaretRelativePos,
                out double left,
                out double finalTop,
                out double startTop);

            return new OsdPlacement(Math.Round(left), Math.Round(finalTop), Math.Round(startTop), dpiX, dpiY);
        }

        /// <summary>
        /// 根据用户设置的光标相对方位（右上、上居中、左上、右下、下居中、左下、正左、正右）计算浮窗坐标，
        /// 并在贴近显示器或任务栏边缘空间不足时自动镜像翻转与安全夹持。
        /// </summary>
        private static void ComputeCaretRelativeCoordinates(
            double anchorXDip,
            double anchorYDip,
            double anchorHDip,
            double widthDip,
            double heightDip,
            Rect monitorBoundsDip,
            double taskbarBottomInsetDip,
            CaretRelativePosition relativePos,
            out double left,
            out double finalTop,
            out double startTop)
        {
            const double edgeMargin = 8.0;
            const double hCornerGap = 4.0;
            const double hSideGap = 6.0;
            const double vGap = 5.0;

            double minLeft = monitorBoundsDip.Left + edgeMargin;
            double maxLeft = Math.Max(minLeft, monitorBoundsDip.Right - widthDip - edgeMargin);
            double minTop = monitorBoundsDip.Top + edgeMargin;
            double maxTop = Math.Max(minTop, monitorBoundsDip.Bottom - taskbarBottomInsetDip - heightDip - edgeMargin);

            switch (relativePos)
            {
                case CaretRelativePosition.TopLeft:
                case CaretRelativePosition.BottomLeft:
                    left = anchorXDip - widthDip - hCornerGap;
                    if (left < minLeft)
                    {
                        left = anchorXDip + hCornerGap;
                    }
                    break;

                case CaretRelativePosition.TopCenter:
                case CaretRelativePosition.BottomCenter:
                    left = anchorXDip - (widthDip * 0.5) + 0.5;
                    break;

                case CaretRelativePosition.LeftCenter:
                    left = anchorXDip - widthDip - hSideGap;
                    if (left < minLeft)
                    {
                        left = anchorXDip + hSideGap;
                    }
                    break;

                case CaretRelativePosition.RightCenter:
                    left = anchorXDip + hSideGap;
                    if (left > maxLeft)
                    {
                        left = anchorXDip - widthDip - hSideGap;
                    }
                    break;

                case CaretRelativePosition.TopRight:
                case CaretRelativePosition.BottomRight:
                default:
                    left = anchorXDip + hCornerGap;
                    if (left > maxLeft)
                    {
                        left = anchorXDip - widthDip - hSideGap;
                    }
                    break;
            }

            switch (relativePos)
            {
                case CaretRelativePosition.BottomRight:
                case CaretRelativePosition.BottomCenter:
                case CaretRelativePosition.BottomLeft:
                    finalTop = anchorYDip + anchorHDip + vGap;
                    if (finalTop > maxTop)
                    {
                        finalTop = anchorYDip - heightDip - vGap;
                    }
                    break;

                case CaretRelativePosition.LeftCenter:
                case CaretRelativePosition.RightCenter:
                    finalTop = anchorYDip + ((anchorHDip - heightDip) * 0.5);
                    break;

                case CaretRelativePosition.TopRight:
                case CaretRelativePosition.TopCenter:
                case CaretRelativePosition.TopLeft:
                default:
                    finalTop = anchorYDip - heightDip - vGap;
                    if (finalTop < minTop)
                    {
                        finalTop = anchorYDip + anchorHDip + vGap;
                    }
                    break;
            }

            if (left < minLeft) left = minLeft;
            if (left > maxLeft) left = maxLeft;
            if (finalTop < minTop) finalTop = minTop;
            if (finalTop > maxTop) finalTop = maxTop;

            bool placedBelowCaret = finalTop >= (anchorYDip + (anchorHDip * 0.5));
            startTop = placedBelowCaret
                ? Math.Max(minTop, finalTop - CursorSlideOffsetDip)
                : Math.Min(maxTop, finalTop + CursorSlideOffsetDip);
        }

        /// <summary>
        /// Resolves an explicitly located text caret (via cache, standard Win32/MSAA/UIA, or targeted IME hook)
        /// for active IME/CapsLock switching so the OSD can render as a compact caret badge when anchored,
        /// or fall back cleanly to a full bottom-center capsule when no caret exists.
        /// </summary>
        public static bool TryResolveExactCaretForActiveOsd(out ExactCaretAnchor anchor)
        {
            anchor = default;
            IntPtr fg = GetForegroundWindow();
            if (fg == IntPtr.Zero)
            {
                return false;
            }

            if (TryGetTextCaretPhysicalPoint(out int xPx, out int yPx, out int hPx))
            {
                string strat;
                lock (_caretCacheLock)
                {
                    strat = _lastCaretStrategy ?? string.Empty;
                }
                anchor = new ExactCaretAnchor(fg, xPx, yPx, hPx, strat);
                return true;
            }

            return false;
        }

        /// <summary>
        /// Runs on a background MTA thread to determine whether the foreground window currently has a
        /// confirmed, explicitly locatable text caret or editable input control. Returns false silently
        /// for desktop, non-editable UI, or custom GPU canvas windows without standard caret APIs (e.g. MyGo/Kero).
        /// </summary>
        public static bool TryComputeExactTextCaretForFocusBadge(IntPtr fg, bool isAppSwitch, out ExactCaretAnchor anchor)
        {
            anchor = default;
            if (fg == IntPtr.Zero)
            {
                return false;
            }

            if (TryComputeTextCaretPhysicalPoint(fg, isPassiveFocusBadge: true, isAppSwitch: isAppSwitch, out int cx, out int cy, out int ch, out string strategy))
            {
                lock (_caretCacheLock)
                {
                    _lastCaretLookupFg = fg;
                    _lastCaretLookupTick = Program.MonotonicTickMs();
                    _lastCaretLookupSuccess = true;
                    _lastCaretXPx = cx;
                    _lastCaretYPx = cy;
                    _lastCaretHeightPx = ch;
                    _lastCaretStrategy = strategy;
                }

                anchor = new ExactCaretAnchor(fg, cx, cy, ch, strategy);
                return true;
            }

            return false;
        }

        /// <summary>
        /// 被动焦点徽章可见期间的轻量光标跟随轮询。
        /// 当初始锚点由高精度 Win32Caret/MsaaCaret 定位时，对单帧闪烁未命中触发的 UIA 回退施加防抖粘性，避免基线差引起垂直跳动。
        /// </summary>
        public static bool TryFollowPassiveCaret(
            IntPtr fg,
            string preferredStrategy,
            out ExactCaretAnchor anchor,
            out bool leftEditableInput)
        {
            anchor = default;
            leftEditableInput = false;

            if (fg == IntPtr.Zero)
            {
                leftEditableInput = true;
                return false;
            }

            if (fg != _passiveFollowLastFg)
            {
                _passiveFollowLastFg = fg;
                _passiveMsaaMissStreak = 0;
            }

            if (ImeHookCaretBridge.IsWindowKnownToNeedHook(fg))
            {
                if (ImeHookCaretBridge.TryPollPassiveFollowCaret(fg, out anchor, out bool explicitlyInvalidated))
                {
                    return true;
                }
                leftEditableInput = explicitlyInvalidated;
                return false;
            }

            if (TryComputeTextCaretPhysicalPoint(fg, isPassiveFocusBadge: true, isAppSwitch: false, out int cx, out int cy, out int ch, out string strategy))
            {
                bool preferredWasExactPixelCaret =
                    string.Equals(preferredStrategy, "Win32Caret", StringComparison.Ordinal) ||
                    string.Equals(preferredStrategy, "MsaaCaret", StringComparison.Ordinal) ||
                    string.Equals(preferredStrategy, "MsaaCaretPostUia", StringComparison.Ordinal);

                bool currentIsExactPixelCaret =
                    string.Equals(strategy, "Win32Caret", StringComparison.Ordinal) ||
                    string.Equals(strategy, "MsaaCaret", StringComparison.Ordinal) ||
                    string.Equals(strategy, "MsaaCaretPostUia", StringComparison.Ordinal);

                if (currentIsExactPixelCaret)
                {
                    _passiveMsaaMissStreak = 0;
                }
                else if (preferredWasExactPixelCaret)
                {
                    _passiveMsaaMissStreak++;
                    if (_passiveMsaaMissStreak <= 2)
                    {
                        // 保持原高精度光标坐标，忽略 1~2 帧瞬态 UIA 基线偏差，彻底消除 20~30px 来回跳变
                        return false;
                    }
                }

                anchor = new ExactCaretAnchor(fg, cx, cy, ch, strategy);
                return true;
            }

            leftEditableInput = true;
            return false;
        }

        /// <summary>
        /// Proactively warms up Chromium/Electron (Kero, VS Code, Chrome, Edge) and Windows Terminal
        /// accessibility providers on all visible top-level windows at startup so that Chromium's
        /// internal ax_system_caret_ (AXSystemCaretWin) is instantiated before the user types.
        /// </summary>
        public static void WarmUpAllVisibleWindows()
        {
            Task.Run(() =>
            {
                try
                {
                    EnumWindows(delegate(IntPtr hWnd, IntPtr lParam)
                    {
                        if (hWnd == IntPtr.Zero || !IsWindowVisible(hWnd))
                        {
                            return true;
                        }

                        if (!GetWindowRect(hWnd, out Win32Rect wr) ||
                            (wr.Right - wr.Left) < 300 ||
                            (wr.Bottom - wr.Top) < 200 ||
                            wr.Left <= -30000)
                        {
                            return true;
                        }

                        string className = GetWindowClassNameSafe(hWnd);
                        if (string.Equals(className, "Progman", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(className, "WorkerW", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(className, "Shell_TrayWnd", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(className, "Shell_SecondaryTrayWnd", StringComparison.OrdinalIgnoreCase) ||
                            className.StartsWith("XamlExplorerHostIslandWindow", StringComparison.OrdinalIgnoreCase) ||
                            className.IndexOf("XamlIsland", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            return true;
                        }

                        WarmUpWindowTreeSync(hWnd, logDiagnostic: true);
                        return true;
                    }, IntPtr.Zero);
                }
                catch
                {
                }
            });
        }

        /// <summary>
        /// Proactively warms up the foreground window's accessibility bridge and ax_system_caret_
        /// when the user switches windows, so Electron/Chromium (Kero) and Windows Terminal track
        /// caret changes in real time.
        /// </summary>
        public static void WarmUpForegroundWindow(IntPtr fg)
        {
            if (fg == IntPtr.Zero)
            {
                return;
            }

            long now = Program.MonotonicTickMs();
            if (fg == _lastWarmedFg && (now - _lastWarmedTick) < 1500)
            {
                return;
            }
            _lastWarmedFg = fg;
            _lastWarmedTick = now;

            Task.Run(() =>
            {
                try
                {
                    WarmUpWindowTreeSync(fg);
                }
                catch
                {
                }
            });
        }

        /// <summary>
        /// Invalidates cached caret coordinates immediately when the user types, presses navigation keys
        /// (Enter, Backspace, Arrows, Tab), or switches foreground windows so subsequent IME switches
        /// never reuse a stale caret position from before the keystroke.
        /// </summary>
        public static void InvalidateCaretCache()
        {
            System.Threading.Interlocked.Increment(ref _caretInvalidationVersion);
            lock (_caretCacheLock)
            {
                _lastCaretLookupSuccess = false;
                _lastCaretLookupTick = -10000L;
            }
        }

        public static void GetMonitorGeometryFromPhysicalPoint(
            int xPx,
            int yPx,
            out Win32Rect monitorRectPx,
            out Win32Rect workAreaRectPx,
            out double dpiScaleX,
            out double dpiScaleY)
        {
            dpiScaleX = 1.0;
            dpiScaleY = 1.0;
            monitorRectPx = new Win32Rect { Left = 0, Top = 0, Right = 1920, Bottom = 1080 };
            workAreaRectPx = monitorRectPx;

            IntPtr hMon = MonitorFromPoint(new Win32Point { X = xPx, Y = yPx }, MonitorDefaultToNearest);
            if (hMon == IntPtr.Zero)
            {
                hMon = ResolveActiveMonitor();
            }

            if (hMon != IntPtr.Zero)
            {
                try
                {
                    if (GetDpiForMonitor(hMon, 0, out uint monDpiX, out uint monDpiY) == 0 &&
                        monDpiX > 0 && monDpiY > 0)
                    {
                        dpiScaleX = monDpiX / 96.0;
                        dpiScaleY = monDpiY / 96.0;
                    }
                }
                catch
                {
                }

                Win32MonitorInfo mi = new Win32MonitorInfo { cbSize = Marshal.SizeOf(typeof(Win32MonitorInfo)) };
                if (GetMonitorInfo(hMon, ref mi))
                {
                    monitorRectPx = mi.rcMonitor;
                    workAreaRectPx = mi.rcWork;
                }
            }
        }

        /// <summary>
        /// Triggered on IME hotkey press (e.g. Shift keydown) ~60-120ms before the OSD pops up,
        /// warming up the renderer and prefetching the caret on a background MTA thread.
        /// </summary>
        public static void PrefetchCaretAsync()
        {
            if (AppSettings.Current.StatusOsdPosition != OsdPosition.FollowCursor)
            {
                return;
            }

            IntPtr fg = GetForegroundWindow();
            if (fg == IntPtr.Zero)
            {
                return;
            }

            Task.Run(() =>
            {
                try
                {
                    long now = Program.MonotonicTickMs();
                    if (fg != _lastWarmedFg || (now - _lastWarmedTick) >= 800)
                    {
                        _lastWarmedFg = fg;
                        _lastWarmedTick = now;
                        WarmUpWindowTreeSync(fg);
                    }

                    if (TryComputeTextCaretPhysicalPoint(fg, isPassiveFocusBadge: false, isAppSwitch: false, out int cx, out int cy, out int ch, out string strategy))
                    {
                        lock (_caretCacheLock)
                        {
                            _lastCaretLookupFg = fg;
                            _lastCaretLookupTick = Program.MonotonicTickMs();
                            _lastCaretLookupSuccess = true;
                            _lastCaretXPx = cx;
                            _lastCaretYPx = cy;
                            _lastCaretHeightPx = ch;
                            _lastCaretStrategy = strategy;
                        }
                    }
                }
                catch
                {
                }
            });
        }

        private static bool TryGetTextCaretPhysicalPoint(
            out int xPx,
            out int yPx,
            out int heightPx)
        {
            xPx = 0;
            yPx = 0;
            heightPx = 18;

            IntPtr fg = GetForegroundWindow();
            if (fg == IntPtr.Zero)
            {
                return false;
            }

            long now = Program.MonotonicTickMs();
            string cachedStrategy = null;
            lock (_caretCacheLock)
            {
                if (_lastCaretLookupFg == fg &&
                    _lastCaretLookupSuccess &&
                    (now - _lastCaretLookupTick) >= 0 &&
                    (now - _lastCaretLookupTick) < 420)
                {
                    xPx = _lastCaretXPx;
                    yPx = _lastCaretYPx;
                    heightPx = _lastCaretHeightPx;
                    cachedStrategy = _lastCaretStrategy;
                }
            }

            if (cachedStrategy != null)
            {
                Program.LogInfo("[OSD-Caret] Found (" + xPx + "," + yPx + ",h=" + heightPx + ") via " + cachedStrategy + " [cached] for HWND=" + fg + " (" + GetWindowClassNameSafe(fg) + ")");
                return true;
            }

            if (TryComputeTextCaretPhysicalPoint(fg, isPassiveFocusBadge: false, isAppSwitch: false, out xPx, out yPx, out heightPx, out string strategy))
            {
                lock (_caretCacheLock)
                {
                    _lastCaretLookupFg = fg;
                    _lastCaretLookupTick = Program.MonotonicTickMs();
                    _lastCaretLookupSuccess = true;
                    _lastCaretXPx = xPx;
                    _lastCaretYPx = yPx;
                    _lastCaretHeightPx = heightPx;
                    _lastCaretStrategy = strategy;
                }
                Program.LogInfo("[OSD-Caret] Found (" + xPx + "," + yPx + ",h=" + heightPx + ") via " + strategy + " for HWND=" + fg + " (" + GetWindowClassNameSafe(fg) + ")");
                return true;
            }

            Program.LogInfo("[OSD-Caret] Not found for HWND=" + fg + " (" + GetWindowClassNameSafe(fg) + ") -> fallback BottomCenter");
            return false;
        }

        private static bool TryComputeTextCaretPhysicalPoint(
            IntPtr fg,
            bool isPassiveFocusBadge,
            bool isAppSwitch,
            out int xPx,
            out int yPx,
            out int heightPx,
            out string strategy)
        {
            xPx = 0;
            yPx = 0;
            heightPx = 18;
            strategy = string.Empty;

            if (fg == IntPtr.Zero || !GetWindowRect(fg, out Win32Rect fgRect))
            {
                return false;
            }

            uint pid;
            uint threadId = GetWindowThreadProcessId(fg, out pid);
            GuiThreadInfo guiInfo = new GuiThreadInfo { cbSize = Marshal.SizeOf(typeof(GuiThreadInfo)) };
            bool hasGuiInfo = threadId != 0 && GetGUIThreadInfo(threadId, ref guiInfo);

            // 1. Standard Win32 system caret via GetGUIThreadInfo
            if (hasGuiInfo && guiInfo.hwndCaret != IntPtr.Zero)
            {
                int cw = guiInfo.rcCaret.Right - guiInfo.rcCaret.Left;
                int ch = guiInfo.rcCaret.Bottom - guiInfo.rcCaret.Top;
                if (ch > 0 || cw > 0 || guiInfo.rcCaret.Left > 0 || guiInfo.rcCaret.Top > 0)
                {
                    Win32Point pt = new Win32Point { X = guiInfo.rcCaret.Left, Y = guiInfo.rcCaret.Top };
                    if (ClientToScreen(guiInfo.hwndCaret, ref pt) &&
                        IsReasonableCaretPoint(pt.X, pt.Y, ref fgRect))
                    {
                        xPx = pt.X;
                        yPx = pt.Y;
                        heightPx = ch > 2 && ch < 120 ? ch : 20;
                        strategy = "Win32Caret";
                        return true;
                    }
                }
            }

            IntPtr focusHwnd = hasGuiInfo && guiInfo.hwndFocus != IntPtr.Zero ? guiInfo.hwndFocus : fg;
            List<IntPtr> childRenderWindows = CollectRelevantChildWindows(fg);
            string fgClassName = GetWindowClassNameSafe(fg);

            // Fast path: if this window was already identified as lacking standard caret APIs,
            // query its live in-process IME hook sample first in 0ms without re-walking an empty UIA tree!
            if (ImeHookCaretBridge.IsWindowKnownToNeedHook(fg))
            {
                if (ImeHookCaretBridge.EnsureAttachedAndTryGetCaret(fg, !isPassiveFocusBadge, isAppSwitch, out ExactCaretAnchor fastHookAnchor, out string fastDiag))
                {
                    xPx = fastHookAnchor.XPx;
                    yPx = fastHookAnchor.YPx;
                    heightPx = fastHookAnchor.HeightPx;
                    strategy = fastHookAnchor.Strategy;
                    Program.LogInfo("[OSD-Caret] Auto ImeHook hit: " + fastDiag + " for HWND=" + fg + " (" + fgClassName + ")");
                    return true;
                }

                Program.LogInfo("[OSD-Caret] Auto ImeHook miss: " + fastDiag + " for HWND=" + fg + " (" + fgClassName + ")");
                return false;
            }

            // 2. MSAA OBJID_CARET (works in Win32, Office, IDEA, and Chromium/Electron AXSystemCaretWin once warmed)
            if (TryGetMsaaCaretFromHierarchy(focusHwnd, fg, childRenderWindows, ref fgRect, out xPx, out yPx, out heightPx))
            {
                ImeHookCaretBridge.MarkWindowAsStandardCaret(fg);
                strategy = "MsaaCaret";
                return true;
            }

            // 2b. If MSAA caret was not immediately available (e.g., user just switched tabs or opened a new
            //     Chrome_RenderWidgetHostHWND inside the same top-level window), warm up focusHwnd and child
            //     render windows right now before querying UIA and re-checking MSAA.
            if (focusHwnd != IntPtr.Zero && focusHwnd != fg)
            {
                WarmUpSingleWindowAccessibility(focusHwnd);
            }
            WarmUpSingleWindowAccessibility(fg);
            if (childRenderWindows != null)
            {
                for (int i = 0; i < childRenderWindows.Count; i++)
                {
                    WarmUpSingleWindowAccessibility(childRenderWindows[i]);
                }
            }

            // 3. UIA (CUIAutomation8 TextPattern2::GetCaretRange + TextPattern::GetSelection + ExpandToEnclosingUnit
            //    + Monaco/xterm.js floating IME textarea BoundingRectangle) executed on an MTA thread.
            if (System.Threading.Thread.CurrentThread.GetApartmentState() == System.Threading.ApartmentState.MTA)
            {
                if (TryGetUiaCaretOnMtaThread(focusHwnd, fg, childRenderWindows, fgRect, out xPx, out yPx, out heightPx, out strategy))
                {
                    return true;
                }
            }
            else
            {
                Win32Rect capturedFgRect = fgRect;
                int uiaX = 0, uiaY = 0, uiaH = 20;
                string uiaStrategy = string.Empty;
                bool uiaFound = false;

                try
                {
                    Task uiaTask = Task.Run(() =>
                    {
                        uiaFound = TryGetUiaCaretOnMtaThread(focusHwnd, fg, childRenderWindows, capturedFgRect, out uiaX, out uiaY, out uiaH, out uiaStrategy);
                    });

                    if (uiaTask.Wait(220) && uiaFound)
                    {
                        xPx = uiaX;
                        yPx = uiaY;
                        heightPx = uiaH;
                        strategy = uiaStrategy;
                        return true;
                    }
                }
                catch
                {
                }
            }

            // 4. Re-check MSAA OBJID_CARET once more after UIA woke up the renderer
            if (TryGetMsaaCaretFromHierarchy(focusHwnd, fg, childRenderWindows, ref fgRect, out xPx, out yPx, out heightPx))
            {
                ImeHookCaretBridge.MarkWindowAsStandardCaret(fg);
                strategy = "MsaaCaretPostUia";
                return true;
            }

            // 5. Generic automatic on-demand fallback: standard Win32/MSAA/UIA yielded no caret on this foreground window.
            //    Only attach our lightweight in-process IME hook if this window has no standard accessibility text tree
            //    (avoiding attaching to browsers/desktop when the user simply clicked a non-editable area).
            if (ShouldAutoAttachImeHookForWindow(fg, fgClassName))
            {
                if (ImeHookCaretBridge.EnsureAttachedAndTryGetCaret(fg, !isPassiveFocusBadge, isAppSwitch, out ExactCaretAnchor autoHookAnchor, out string autoDiag))
                {
                    xPx = autoHookAnchor.XPx;
                    yPx = autoHookAnchor.YPx;
                    heightPx = autoHookAnchor.HeightPx;
                    strategy = autoHookAnchor.Strategy;
                    Program.LogInfo("[OSD-Caret] Auto ImeHook hit: " + autoDiag + " for HWND=" + fg + " (" + fgClassName + ")");
                    return true;
                }

                Program.LogInfo("[OSD-Caret] Auto ImeHook armed/miss: " + autoDiag + " for HWND=" + fg + " (" + fgClassName + ")");
            }

            return false;
        }

        private static bool ShouldAutoAttachImeHookForWindow(IntPtr fg, string fgClassName)
        {
            if (fg == IntPtr.Zero || string.IsNullOrEmpty(fgClassName))
            {
                return false;
            }

            // 跳过本程序自身窗口（如设置控制台）
            GetWindowThreadProcessId(fg, out uint fgPid);
            if (fgPid == 0 || fgPid == OwnProcessId)
            {
                return false;
            }

            // 排除桌面、任务栏、Windows Shell XAML 岛以及 Qt/Win32 临时悬浮菜单窗口，防止无效探测与日志刷屏
            if (string.Equals(fgClassName, "Progman", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(fgClassName, "WorkerW", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(fgClassName, "Shell_TrayWnd", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(fgClassName, "Shell_SecondaryTrayWnd", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(fgClassName, "NotifyIconOverflowWindow", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(fgClassName, "#32768", StringComparison.OrdinalIgnoreCase) ||
                fgClassName.StartsWith("XamlExplorerHostIslandWindow", StringComparison.OrdinalIgnoreCase) ||
                fgClassName.IndexOf("XamlIsland", StringComparison.OrdinalIgnoreCase) >= 0 ||
                fgClassName.IndexOf("ToolSaveBits", StringComparison.OrdinalIgnoreCase) >= 0 ||
                fgClassName.IndexOf("PopupSaveBits", StringComparison.OrdinalIgnoreCase) >= 0 ||
                fgClassName.IndexOf("snip-overlay", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return false;
            }

            // Browsers / Electron / WinUI / Office / Windows Terminal already expose standard UIA/MSAA carets
            // when an editable input is focused; returning false on them simply means the user clicked non-editable UI!
            if (fgClassName.IndexOf("Chrome_WidgetWin", StringComparison.OrdinalIgnoreCase) >= 0 ||
                fgClassName.IndexOf("MozillaWindowClass", StringComparison.OrdinalIgnoreCase) >= 0 ||
                fgClassName.IndexOf("CASCADIA_HOSTING_WINDOW_CLASS", StringComparison.OrdinalIgnoreCase) >= 0 ||
                fgClassName.IndexOf("ApplicationFrameWindow", StringComparison.OrdinalIgnoreCase) >= 0 ||
                fgClassName.IndexOf("CabinetWClass", StringComparison.OrdinalIgnoreCase) >= 0 ||
                fgClassName.IndexOf("Notepad", StringComparison.OrdinalIgnoreCase) >= 0 ||
                fgClassName.IndexOf("OpusApp", StringComparison.OrdinalIgnoreCase) >= 0 ||
                fgClassName.IndexOf("XLMAIN", StringComparison.OrdinalIgnoreCase) >= 0 ||
                fgClassName.IndexOf("SunAwtFrame", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return false;
            }

            // Any other custom-rendered desktop window (Kero, WezTerm, Alacritty, custom GPU apps, etc.)
            // automatically gets on-demand IMM32 caret sampling with zero app-specific hardcoding!
            return true;
        }

        private static List<IntPtr> CollectRelevantChildWindows(IntPtr fg)
        {
            List<IntPtr> result = new List<IntPtr>();
            if (fg == IntPtr.Zero)
            {
                return result;
            }

            try
            {
                EnumChildWindows(fg, delegate(IntPtr child, IntPtr lParam)
                {
                    if (child == IntPtr.Zero || !IsWindowVisible(child))
                    {
                        return true;
                    }

                    string cls = GetWindowClassNameSafe(child);
                    if (cls.IndexOf("Chrome_RenderWidgetHostHWND", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        cls.IndexOf("RenderWidget", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        cls.IndexOf("MyGoSurface", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        cls.IndexOf("InputSite", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        cls.IndexOf("DesktopWindowContentBridge", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        cls.IndexOf("DesktopChildSiteBridge", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        cls.IndexOf("ApplicationFrameInputSinkWindow", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        cls.IndexOf("Windows.UI.Core.CoreWindow", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        cls.IndexOf("TermControl", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        cls.IndexOf("Scintilla", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        result.Add(child);
                    }
                    return result.Count < 12;
                }, IntPtr.Zero);
            }
            catch
            {
            }

            return result;
        }

        private static string GetWindowClassNameSafe(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero)
            {
                return string.Empty;
            }

            try
            {
                StringBuilder sb = new StringBuilder(128);
                int len = GetClassName(hwnd, sb, sb.Capacity);
                if (len > 0)
                {
                    return sb.ToString();
                }
            }
            catch
            {
            }

            return string.Empty;
        }

        private static void WarmUpWindowTreeSync(IntPtr fg, bool logDiagnostic = false)
        {
            if (fg == IntPtr.Zero)
            {
                return;
            }

            uint pid;
            uint threadId = GetWindowThreadProcessId(fg, out pid);
            GuiThreadInfo guiInfo = new GuiThreadInfo { cbSize = Marshal.SizeOf(typeof(GuiThreadInfo)) };
            bool hasGui = threadId != 0 && GetGUIThreadInfo(threadId, ref guiInfo);
            if (hasGui && guiInfo.hwndFocus != IntPtr.Zero && guiInfo.hwndFocus != fg)
            {
                WarmUpSingleWindowAccessibility(guiInfo.hwndFocus);
            }

            WarmUpSingleWindowAccessibility(fg);

            List<IntPtr> children = CollectRelevantChildWindows(fg);
            for (int i = 0; i < children.Count; i++)
            {
                WarmUpSingleWindowAccessibility(children[i]);
            }
        }

        private static void WarmUpSingleWindowAccessibility(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero)
            {
                return;
            }

            try
            {
                // 1) Trigger Chromium's kIdScreenReaderHoneyPot (object_id = 1) on LegacyRenderWidgetHostWin::OnGetObject
                //    so Chromium enables AXMode::kWebContents without requiring --force-renderer-accessibility!
                SendMessageTimeout(
                    hwnd,
                    WmGetObject,
                    IntPtr.Zero,
                    new IntPtr(1),
                    SmtoAbortIfHung,
                    20,
                    out _);

                // 2) Trigger UIA UiaRootObjectId (-25) so native UIA lazy providers (such as MyGo / MyGoSurface / JBR)
                //    enable frame accessibility descriptions before the next frame!
                SendMessageTimeout(
                    hwnd,
                    WmGetObject,
                    IntPtr.Zero,
                    new IntPtr(-25),
                    SmtoAbortIfHung,
                    20,
                    out _);

                IntPtr okClient = SendMessageTimeout(
                    hwnd,
                    WmGetObject,
                    IntPtr.Zero,
                    new IntPtr(unchecked((int)ObjIdClient)),
                    SmtoAbortIfHung,
                    20,
                    out _);

                if (okClient == IntPtr.Zero)
                {
                    return;
                }

                Guid iid = IidIAccessible;
                if (AccessibleObjectFromWindowPtr(hwnd, ObjIdClient, ref iid, out IntPtr accClient) == 0 &&
                    accClient != IntPtr.Zero)
                {
                    IntPtr varChild = Marshal.AllocHGlobal(24);
                    try
                    {
                        for (int i = 0; i < 24; i++) Marshal.WriteByte(varChild, i, 0);
                        Marshal.WriteInt16(varChild, 0, 3); // VT_I4 = 3, lVal = 0 (CHILDID_SELF)

                        // Calling vtable slot 10 (get_accName) directly works on both STA and MTA threads
                        // and triggers AXPlatformNodeWin::get_accName -> NotifyAccessibilityApiUsage()!
                        ComGetAccNameDelegate getAccName = GetVtableDelegate<ComGetAccNameDelegate>(accClient, 10);
                        if (getAccName(accClient, varChild, out IntPtr bstrName) == 0 && bstrName != IntPtr.Zero)
                        {
                            Marshal.FreeBSTR(bstrName);
                        }
                    }
                    catch
                    {
                    }
                    finally
                    {
                        Marshal.FreeHGlobal(varChild);
                        Marshal.Release(accClient);
                    }
                }
            }
            catch
            {
            }
        }

        private static bool TryGetMsaaCaretFromHierarchy(
            IntPtr focusHwnd,
            IntPtr fg,
            List<IntPtr> childRenderWindows,
            ref Win32Rect fgRect,
            out int xPx,
            out int yPx,
            out int heightPx)
        {
            if (TryGetMsaaCaretRect(focusHwnd, ref fgRect, out xPx, out yPx, out heightPx))
            {
                return true;
            }

            if (focusHwnd != fg && TryGetMsaaCaretRect(fg, ref fgRect, out xPx, out yPx, out heightPx))
            {
                return true;
            }

            if (childRenderWindows != null)
            {
                for (int i = 0; i < childRenderWindows.Count; i++)
                {
                    IntPtr child = childRenderWindows[i];
                    if (child != focusHwnd && child != fg &&
                        TryGetMsaaCaretRect(child, ref fgRect, out xPx, out yPx, out heightPx))
                    {
                        return true;
                    }
                }
            }

            xPx = 0;
            yPx = 0;
            heightPx = 20;
            return false;
        }

        private static bool TryGetUiaCaretOnMtaThread(
            IntPtr focusHwnd,
            IntPtr fg,
            List<IntPtr> childRenderWindows,
            Win32Rect fgRect,
            out int xPx,
            out int yPx,
            out int heightPx,
            out string strategy)
        {
            xPx = 0;
            yPx = 0;
            heightPx = 20;
            strategy = string.Empty;

            // A. Native COM CUIAutomation8 (GetCaretPosEx algorithm + Native Right-to-Left Subtree Walker for MyGoSurface / Kero)
            if (TryGetNativeUiaCaretRect(focusHwnd, fg, childRenderWindows, ref fgRect, out xPx, out yPx, out heightPx, out strategy))
            {
                return true;
            }

            // B. Managed UI Automation fallback (AutomationElement.FocusedElement)
            if (TryGetManagedUiaCaretRect(focusHwnd, fg, childRenderWindows, ref fgRect, out xPx, out yPx, out heightPx, out strategy))
            {
                return true;
            }

            return false;
        }

        private static bool TryGetNativeUiaCaretRect(
            IntPtr focusHwnd,
            IntPtr fg,
            List<IntPtr> childRenderWindows,
            ref Win32Rect fgRect,
            out int xPx,
            out int yPx,
            out int heightPx,
            out string strategy)
        {
            xPx = 0;
            yPx = 0;
            heightPx = 20;
            strategy = string.Empty;

            IntPtr uia = IntPtr.Zero;
            IntPtr focusedEle = IntPtr.Zero;
            try
            {
                Guid clsid8 = ClsidCUIAutomation8;
                Guid iidUia = IidIUIAutomation;
                int hr = CoCreateInstance(ref clsid8, IntPtr.Zero, ClsctxInprocServer, ref iidUia, out uia);
                if (hr != 0 || uia == IntPtr.Zero)
                {
                    Guid clsidLegacy = ClsidCUIAutomation;
                    hr = CoCreateInstance(ref clsidLegacy, IntPtr.Zero, ClsctxInprocServer, ref iidUia, out uia);
                }

                if (hr != 0 || uia == IntPtr.Zero)
                {
                    return false;
                }

                // 1) Touch child render windows (Chrome_RenderWidgetHostHWND / MyGoSurface) via ElementFromHandle (slot 6)
                //    so lazy UIA providers wake up before GetFocusedElement
                ComElementFromHandleDelegate elemFromHandle = GetVtableDelegate<ComElementFromHandleDelegate>(uia, 6);
                if (childRenderWindows != null && childRenderWindows.Count > 0)
                {
                    for (int i = 0; i < childRenderWindows.Count; i++)
                    {
                        if (elemFromHandle(uia, childRenderWindows[i], out IntPtr childEle) == 0 && childEle != IntPtr.Zero)
                        {
                            Marshal.Release(childEle);
                        }
                    }
                }

                bool isMyGoFg = GetWindowClassNameSafe(fg).IndexOf("MyGo", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                GetWindowClassNameSafe(focusHwnd).IndexOf("MyGo", StringComparison.OrdinalIgnoreCase) >= 0;

                // 2) IUIAutomation::GetFocusedElement (slot 8) - primary path for Chrome, Electron, WinUI, Terminal, Qt, Avalonia
                ComGetFocusedElementDelegate getFocused = GetVtableDelegate<ComGetFocusedElementDelegate>(uia, 8);
                if (getFocused(uia, out focusedEle) == 0 && focusedEle != IntPtr.Zero)
                {
                    if (TryExtractCaretFromNativeUiaElement(focusedEle, isSubtreeChild: false, isMyGoSurface: isMyGoFg, ref fgRect, out xPx, out yPx, out heightPx, out strategy))
                    {
                        return true;
                    }
                }

                // 3) If GetFocusedElement returned an outer container pane/window (such as MyGoSurface in Kero),
                //    walk the UIA subtree of focusHwnd and childRenderWindows right-to-left (bottom-up) in native COM!
                if (focusHwnd != IntPtr.Zero &&
                    TryWalkNativeUiaSubtreeForCaret(uia, focusHwnd, ref fgRect, out xPx, out yPx, out heightPx, out strategy))
                {
                    return true;
                }

                if (childRenderWindows != null)
                {
                    for (int i = 0; i < childRenderWindows.Count; i++)
                    {
                        IntPtr child = childRenderWindows[i];
                        if (child != IntPtr.Zero && child != focusHwnd &&
                            TryWalkNativeUiaSubtreeForCaret(uia, child, ref fgRect, out xPx, out yPx, out heightPx, out strategy))
                        {
                            return true;
                        }
                    }
                }

                if (fg != IntPtr.Zero && fg != focusHwnd &&
                    TryWalkNativeUiaSubtreeForCaret(uia, fg, ref fgRect, out xPx, out yPx, out heightPx, out strategy))
                {
                    return true;
                }
            }
            catch
            {
            }
            finally
            {
                if (focusedEle != IntPtr.Zero) Marshal.Release(focusedEle);
                if (uia != IntPtr.Zero) Marshal.Release(uia);
            }

            return false;
        }

        private static bool TryWalkNativeUiaSubtreeForCaret(
            IntPtr uia,
            IntPtr targetHwnd,
            ref Win32Rect fgRect,
            out int xPx,
            out int yPx,
            out int heightPx,
            out string strategy)
        {
            xPx = 0;
            yPx = 0;
            heightPx = 20;
            strategy = string.Empty;

            if (uia == IntPtr.Zero || targetHwnd == IntPtr.Zero)
            {
                return false;
            }

            string targetCls = GetWindowClassNameSafe(targetHwnd);
            bool isMyGoSurface = targetCls.IndexOf("MyGo", StringComparison.OrdinalIgnoreCase) >= 0;

            IntPtr rootEle = IntPtr.Zero;
            IntPtr walker = IntPtr.Zero;
            try
            {
                ComElementFromHandleDelegate elemFromHandle = GetVtableDelegate<ComElementFromHandleDelegate>(uia, 6);
                ComGetRawViewWalkerDelegate getRawWalker = GetVtableDelegate<ComGetRawViewWalkerDelegate>(uia, 14);
                if (elemFromHandle(uia, targetHwnd, out rootEle) != 0 || rootEle == IntPtr.Zero ||
                    getRawWalker(uia, out walker) != 0 || walker == IntPtr.Zero)
                {
                    return false;
                }

                // First check rootEle itself for TextPattern / TextPattern2 (e.g., TermControl / Chrome_RenderWidgetHostHWND)
                if (TryExtractCaretFromNativeUiaElement(rootEle, isSubtreeChild: false, isMyGoSurface: isMyGoSurface, ref fgRect, out xPx, out yPx, out heightPx, out strategy))
                {
                    return true;
                }

                ComTreeWalkerNavigateDelegate getLastChild = GetVtableDelegate<ComTreeWalkerNavigateDelegate>(walker, 5);
                ComTreeWalkerNavigateDelegate getPrevSibling = GetVtableDelegate<ComTreeWalkerNavigateDelegate>(walker, 7);

                Stack<IntPtr> stack = new Stack<IntPtr>();
                if (getLastChild(walker, rootEle, out IntPtr lastChild) == 0 && lastChild != IntPtr.Zero)
                {
                    stack.Push(lastChild);
                }

                int bestFallbackX = 0;
                int bestFallbackY = 0;
                int bestFallbackH = 20;
                string bestFallbackStrat = string.Empty;
                bool hasFallback = false;

                int visited = 0;
                while (stack.Count > 0 && visited < 220)
                {
                    IntPtr curr = stack.Pop();
                    visited++;
                    try
                    {
                        if (getPrevSibling(walker, curr, out IntPtr prev) == 0 && prev != IntPtr.Zero)
                        {
                            stack.Push(prev);
                        }
                        if (getLastChild(walker, curr, out IntPtr chLast) == 0 && chLast != IntPtr.Zero)
                        {
                            stack.Push(chLast);
                        }

                        if (TryExtractCaretFromNativeUiaElement(curr, isSubtreeChild: true, isMyGoSurface: isMyGoSurface, ref fgRect, out int cx, out int cy, out int ch, out string strat))
                        {
                            // Exact text range or focused/Edit/ValuePattern input box wins immediately
                            if (!string.Equals(strat, "MyGoWorkspaceInputBox", StringComparison.Ordinal))
                            {
                                xPx = cx;
                                yPx = cy;
                                heightPx = ch;
                                strategy = strat;
                                return true;
                            }

                            if (!hasFallback)
                            {
                                hasFallback = true;
                                bestFallbackX = cx;
                                bestFallbackY = cy;
                                bestFallbackH = ch;
                                bestFallbackStrat = strat;
                            }
                        }
                    }
                    finally
                    {
                        Marshal.Release(curr);
                    }
                }

                while (stack.Count > 0)
                {
                    Marshal.Release(stack.Pop());
                }

                if (hasFallback)
                {
                    xPx = bestFallbackX;
                    yPx = bestFallbackY;
                    heightPx = bestFallbackH;
                    strategy = bestFallbackStrat;
                    return true;
                }
            }
            catch
            {
            }
            finally
            {
                if (rootEle != IntPtr.Zero) Marshal.Release(rootEle);
                if (walker != IntPtr.Zero) Marshal.Release(walker);
            }

            return false;
        }

        private static bool TryExtractCaretFromNativeUiaElement(
            IntPtr uiaEle,
            bool isSubtreeChild,
            bool isMyGoSurface,
            ref Win32Rect fgRect,
            out int xPx,
            out int yPx,
            out int heightPx,
            out string strategy)
        {
            xPx = 0;
            yPx = 0;
            heightPx = 20;
            strategy = string.Empty;

            if (uiaEle == IntPtr.Zero)
            {
                return false;
            }

            int hasFocus = 1;
            if (isSubtreeChild)
            {
                // IUIAutomationElement::get_CurrentHasKeyboardFocus is vtable slot 26
                ComGetCurrentBoolPropertyDelegate getFocus = GetVtableDelegate<ComGetCurrentBoolPropertyDelegate>(uiaEle, 26);
                getFocus(uiaEle, out hasFocus);
            }

            ComGetCurrentControlTypeDelegate getControlType = GetVtableDelegate<ComGetCurrentControlTypeDelegate>(uiaEle, 21);
            int controlTypeId = 0;
            bool hasControlType = getControlType(uiaEle, out controlTypeId) == 0;
            bool isTerminalHost = GetWindowClassNameSafe(GetForegroundWindow()).IndexOf("CASCADIA_HOSTING_WINDOW_CLASS", StringComparison.OrdinalIgnoreCase) >= 0;

            // macOS / InputSourcePro rule: reject non-editable UI controls (Hyperlink, Static Text, Button, TabItem, ListItem, Image, etc.)
            // Exception: Windows Terminal's TermControl exposes itself as ControlType.Text (50020) with a live TextPattern selection caret.
            if (hasControlType && !isTerminalHost && IsNonEditableUiaControlType(controlTypeId))
            {
                return false;
            }

            ComGetCurrentPatternDelegate getPattern = GetVtableDelegate<ComGetCurrentPatternDelegate>(uiaEle, 16);
            bool hasTextPattern = false;
            bool hasValuePattern = false;
            bool isValueReadOnly = false;

            // Check ValuePattern + IsReadOnly FIRST (Chrome/Edge hyperlinks expose ValuePattern with IsReadOnly=true!)
            if (getPattern(uiaEle, UiaValuePatternId, out IntPtr valPattern) == 0 && valPattern != IntPtr.Zero)
            {
                hasValuePattern = true;
                try
                {
                    // IUIAutomationValuePattern::get_CurrentIsReadOnly is vtable slot 5
                    ComValuePatternGetIsReadOnlyDelegate getRo = GetVtableDelegate<ComValuePatternGetIsReadOnlyDelegate>(valPattern, 5);
                    if (getRo(valPattern, out int roVal) == 0 && roVal != 0)
                    {
                        isValueReadOnly = true;
                    }
                }
                catch
                {
                }
                finally
                {
                    Marshal.Release(valPattern);
                }

                if (isValueReadOnly && !isTerminalHost)
                {
                    return false;
                }
            }

            // 1) IUIAutomationTextPattern2::GetCaretRange (UIA_TextPattern2Id = 10024, slot 10)
            if (getPattern(uiaEle, UiaTextPattern2Id, out IntPtr textPattern2) == 0 && textPattern2 != IntPtr.Zero)
            {
                hasTextPattern = true;
                try
                {
                    ComGetCaretRangeDelegate getCaretRange = GetVtableDelegate<ComGetCaretRangeDelegate>(textPattern2, 10);
                    if (getCaretRange(textPattern2, out int isActive, out IntPtr caretRange) == 0 && caretRange != IntPtr.Zero)
                    {
                        try
                        {
                            bool rangeReadOnly = !isTerminalHost && IsNativeTextRangeReadOnly(caretRange);
                            if (!rangeReadOnly &&
                                (!isSubtreeChild || hasFocus != 0 || (isMyGoSurface && isActive != 0)) &&
                                TryExtractCaretFromNativeTextRange(caretRange, ref fgRect, out xPx, out yPx, out heightPx))
                            {
                                strategy = "NativeUia8_TextPattern2";
                                return true;
                            }
                        }
                        finally
                        {
                            Marshal.Release(caretRange);
                        }
                    }
                }
                finally
                {
                    Marshal.Release(textPattern2);
                }
            }

                // 2) IUIAutomationTextPattern::GetSelection (UIA_TextPatternId = 10014, slot 5)
                if (getPattern(uiaEle, UiaTextPatternId, out IntPtr textPattern) == 0 && textPattern != IntPtr.Zero)
                {
                    hasTextPattern = true;
                    try
                    {
                        ComGetSelectionDelegate getSelection = GetVtableDelegate<ComGetSelectionDelegate>(textPattern, 5);
                        if (getSelection(textPattern, out IntPtr rangeArray) == 0 && rangeArray != IntPtr.Zero)
                        {
                            try
                            {
                                ComRangeArrayGetLengthDelegate getLength = GetVtableDelegate<ComRangeArrayGetLengthDelegate>(rangeArray, 3);
                                if (getLength(rangeArray, out int length) == 0 && length > 0)
                                {
                                    ComRangeArrayGetElementDelegate getElement = GetVtableDelegate<ComRangeArrayGetElementDelegate>(rangeArray, 4);
                                    if (getElement(rangeArray, 0, out IntPtr selectionRange) == 0 && selectionRange != IntPtr.Zero)
                                    {
                                        try
                                        {
                                            bool rangeReadOnly = !isTerminalHost && IsNativeTextRangeReadOnly(selectionRange);
                                            if (!rangeReadOnly &&
                                                (!isSubtreeChild || hasFocus != 0 || isTerminalHost || isMyGoSurface) &&
                                                TryExtractCaretFromNativeTextRange(selectionRange, ref fgRect, out xPx, out yPx, out heightPx))
                                            {
                                                strategy = "NativeUia8_TextPattern";
                                                return true;
                                            }
                                        }
                                        finally
                                        {
                                            Marshal.Release(selectionRange);
                                        }
                                    }
                                }
                            }
                            finally
                            {
                                Marshal.Release(rangeArray);
                            }
                        }
                    }
                    finally
                    {
                        Marshal.Release(textPattern);
                    }
                }

            // 3) Check element's own CurrentBoundingRectangle (slot 43) ONLY for genuinely editable controls
            //    (Monaco .inputarea / xterm.js .xterm-helper-textarea / editable Edit controls with IsReadOnly == false)
            ComGetCurrentBoundingRectDelegate getBoundingRect = GetVtableDelegate<ComGetCurrentBoundingRectDelegate>(uiaEle, 43);
            if (hasControlType &&
                getBoundingRect(uiaEle, out Win32Rect elemWinRect) == 0)
            {
                Rect elemRect = new Rect(
                    elemWinRect.Left,
                    elemWinRect.Top,
                    Math.Max(0, elemWinRect.Right - elemWinRect.Left),
                    Math.Max(0, elemWinRect.Bottom - elemWinRect.Top));

                bool isEditableValue = hasValuePattern && !isValueReadOnly;
                bool isEditControl = controlTypeId == 50004 && !isValueReadOnly;
                bool canCheckInputBounds =
                    (!isSubtreeChild && (isEditControl || isEditableValue)) ||
                    (isSubtreeChild && hasFocus != 0 && (isEditControl || isEditableValue)) ||
                    (isSubtreeChild && isMyGoSurface && (isEditControl || isEditableValue));

                // Still allow tiny floating IME proxy <textarea> (0..48px) even when controlType is Document (50030)
                bool isFloatingProxyCandidate =
                    !isValueReadOnly &&
                    hasTextPattern &&
                    elemRect.Width >= 0 && elemRect.Width <= 48 &&
                    elemRect.Height >= 0 && elemRect.Height <= 64;

                if ((canCheckInputBounds || isFloatingProxyCandidate) &&
                    TryExtractCaretFromElementBounds(elemRect, ref fgRect, out xPx, out yPx, out heightPx, out strategy))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool IsNonEditableUiaControlType(int controlTypeId)
        {
            switch (controlTypeId)
            {
                case 50000: // Button
                case 50001: // Calendar
                case 50002: // CheckBox
                case 50005: // Hyperlink
                case 50006: // Image
                case 50007: // ListItem
                case 50008: // List
                case 50009: // Menu
                case 50010: // MenuBar
                case 50011: // MenuItem
                case 50012: // ProgressBar
                case 50013: // RadioButton
                case 50014: // ScrollBar
                case 50015: // Slider
                case 50016: // Spinner
                case 50017: // StatusBar
                case 50018: // Tab
                case 50019: // TabItem
                case 50020: // Text (static text / web paragraph)
                case 50021: // ToolBar
                case 50022: // ToolTip
                case 50023: // Tree
                case 50024: // TreeItem
                case 50028: // DataGrid
                case 50029: // DataItem
                case 50034: // Header
                case 50035: // HeaderItem
                case 50036: // Table
                case 50037: // TitleBar
                case 50038: // Separator
                    return true;
                default:
                    return false;
            }
        }

        private static bool IsNativeTextRangeReadOnly(IntPtr textRange)
        {
            if (textRange == IntPtr.Zero)
            {
                return false;
            }

            IntPtr pVariant = Marshal.AllocHGlobal(24);
            try
            {
                for (int i = 0; i < 24; i++) Marshal.WriteByte(pVariant, i, 0);
                // IUIAutomationTextRange::GetAttributeValue is vtable slot 9
                ComTextRangeGetAttributeValueDelegate getAttr = GetVtableDelegate<ComTextRangeGetAttributeValueDelegate>(textRange, 9);
                if (getAttr(textRange, UiaIsReadOnlyAttributeId, pVariant) == 0)
                {
                    short vt = Marshal.ReadInt16(pVariant, 0);
                    if (vt == 11) // VT_BOOL
                    {
                        short boolVal = Marshal.ReadInt16(pVariant, 8);
                        return boolVal != 0;
                    }
                }
            }
            catch
            {
            }
            finally
            {
                try { VariantClear(pVariant); } catch { }
                Marshal.FreeHGlobal(pVariant);
            }

            return false;
        }

        private static bool TryExtractCaretFromNativeTextRange(
            IntPtr textRange,
            ref Win32Rect fgRect,
            out int xPx,
            out int yPx,
            out int heightPx)
        {
            xPx = 0;
            yPx = 0;
            heightPx = 20;

            if (textRange == IntPtr.Zero)
            {
                return false;
            }

            // Step A: Direct GetBoundingRectangles (works for Chromium TextPattern2 on empty <textarea> or non-empty selection)
            if (TryGetNativeRangeRect(textRange, useRightEdge: false, ref fgRect, out xPx, out yPx, out heightPx))
            {
                return true;
            }

            ComTextRangeCloneDelegate cloneFn = GetVtableDelegate<ComTextRangeCloneDelegate>(textRange, 3);

            // Step B: ExpandToEnclosingUnit(Character = 0) -> Left edge
            // Required for Windows Terminal (UiaTextRangeBase::GetBoundingRectangles returns empty for 0-length cursor range)
            if (cloneFn(textRange, out IntPtr charRange) == 0 && charRange != IntPtr.Zero)
            {
                try
                {
                    ComTextRangeExpandToEnclosingUnitDelegate expandFn = GetVtableDelegate<ComTextRangeExpandToEnclosingUnitDelegate>(charRange, 6);
                    if (expandFn(charRange, 0) == 0 &&
                        TryGetNativeRangeRect(charRange, useRightEdge: false, ref fgRect, out xPx, out yPx, out heightPx))
                    {
                        return true;
                    }
                }
                finally
                {
                    Marshal.Release(charRange);
                }
            }

            // Step C: MoveEndpointByUnit(Start = 0, Character = 0, -1) -> Right edge of previous character
            if (cloneFn(textRange, out IntPtr prevRange) == 0 && prevRange != IntPtr.Zero)
            {
                try
                {
                    ComTextRangeMoveEndpointByUnitDelegate moveFn = GetVtableDelegate<ComTextRangeMoveEndpointByUnitDelegate>(prevRange, 14);
                    if (moveFn(prevRange, 0, 0, -1, out int moved) == 0 && moved != 0 &&
                        TryGetNativeRangeRect(prevRange, useRightEdge: true, ref fgRect, out xPx, out yPx, out heightPx))
                    {
                        return true;
                    }
                }
                finally
                {
                    Marshal.Release(prevRange);
                }
            }

            // Step D: MoveEndpointByUnit(End = 1, Character = 0, +1) -> Left edge of next character
            if (cloneFn(textRange, out IntPtr nextRange) == 0 && nextRange != IntPtr.Zero)
            {
                try
                {
                    ComTextRangeMoveEndpointByUnitDelegate moveFn = GetVtableDelegate<ComTextRangeMoveEndpointByUnitDelegate>(nextRange, 14);
                    if (moveFn(nextRange, 1, 0, 1, out int moved) == 0 && moved != 0 &&
                        TryGetNativeRangeRect(nextRange, useRightEdge: false, ref fgRect, out xPx, out yPx, out heightPx))
                    {
                        return true;
                    }
                }
                finally
                {
                    Marshal.Release(nextRange);
                }
            }

            // Step E: ExpandToEnclosingUnit(Line = 3) -> Right edge (GetCaretPosEx end-of-line / terminal prompt fallback)
            if (cloneFn(textRange, out IntPtr lineRange) == 0 && lineRange != IntPtr.Zero)
            {
                try
                {
                    ComTextRangeExpandToEnclosingUnitDelegate expandFn = GetVtableDelegate<ComTextRangeExpandToEnclosingUnitDelegate>(lineRange, 6);
                    if (expandFn(lineRange, 3) == 0 &&
                        TryGetNativeRangeRect(lineRange, useRightEdge: true, ref fgRect, out xPx, out yPx, out heightPx))
                    {
                        return true;
                    }
                }
                finally
                {
                    Marshal.Release(lineRange);
                }
            }

            return false;
        }

        private static bool TryGetNativeRangeRect(
            IntPtr textRange,
            bool useRightEdge,
            ref Win32Rect fgRect,
            out int xPx,
            out int yPx,
            out int heightPx)
        {
            xPx = 0;
            yPx = 0;
            heightPx = 20;

            ComTextRangeGetBoundingRectanglesDelegate getRects = GetVtableDelegate<ComTextRangeGetBoundingRectanglesDelegate>(textRange, 10);
            if (getRects(textRange, out IntPtr psa) != 0 || psa == IntPtr.Zero)
            {
                return false;
            }

            try
            {
                if (SafeArrayGetLBound(psa, 1, out int lBound) != 0 ||
                    SafeArrayGetUBound(psa, 1, out int uBound) != 0)
                {
                    return false;
                }

                int count = uBound - lBound + 1;
                if (count < 4)
                {
                    return false;
                }

                if (SafeArrayAccessData(psa, out IntPtr pData) != 0 || pData == IntPtr.Zero)
                {
                    return false;
                }

                double[] coords = new double[count];
                try
                {
                    Marshal.Copy(pData, coords, 0, count);
                }
                finally
                {
                    SafeArrayUnaccessData(psa);
                }

                int rectCount = count / 4;
                int idx = useRightEdge ? (rectCount - 1) * 4 : 0;
                Rect r = new Rect(
                    coords[idx],
                    coords[idx + 1],
                    Math.Max(0.0, coords[idx + 2]),
                    Math.Max(0.0, coords[idx + 3]));

                return TryExtractCaretFromRect(r, useRightEdge, ref fgRect, out xPx, out yPx, out heightPx);
            }
            finally
            {
                SafeArrayDestroy(psa);
            }
        }

        private static T GetVtableDelegate<T>(IntPtr comObj, int slotIndex) where T : class
        {
            IntPtr vtable = Marshal.ReadIntPtr(comObj);
            IntPtr fnPtr = Marshal.ReadIntPtr(vtable, slotIndex * IntPtr.Size);
            return Marshal.GetDelegateForFunctionPointer(fnPtr, typeof(T)) as T;
        }

        private static bool TryGetManagedUiaCaretRect(
            IntPtr focusHwnd,
            IntPtr fg,
            List<IntPtr> childRenderWindows,
            ref Win32Rect fgRect,
            out int xPx,
            out int yPx,
            out int heightPx,
            out string strategy)
        {
            xPx = 0;
            yPx = 0;
            heightPx = 20;
            strategy = string.Empty;

            try
            {
                AutomationElement focused = AutomationElement.FocusedElement;
                if (focused != null &&
                    TryExtractCaretFromManagedAutomationElement(focused, ref fgRect, out xPx, out yPx, out heightPx, out strategy))
                {
                    return true;
                }
            }
            catch
            {
            }

            return false;
        }

        private static bool TryExtractCaretFromManagedAutomationElement(
            AutomationElement element,
            ref Win32Rect fgRect,
            out int xPx,
            out int yPx,
            out int heightPx,
            out string strategy)
        {
            xPx = 0;
            yPx = 0;
            heightPx = 20;
            strategy = string.Empty;

            if (element == null)
            {
                return false;
            }

            try
            {
                bool isTerminalHost = GetWindowClassNameSafe(GetForegroundWindow()).IndexOf("CASCADIA_HOSTING_WINDOW_CLASS", StringComparison.OrdinalIgnoreCase) >= 0;
                ControlType ct = element.Current.ControlType;
                if (ct != null && !isTerminalHost && IsNonEditableUiaControlType(ct.Id))
                {
                    return false;
                }
                bool hasEditableValuePattern = false;
                if (element.TryGetCurrentPattern(ValuePattern.Pattern, out object valPatObj) &&
                    valPatObj is ValuePattern vp)
                {
                    if (vp.Current.IsReadOnly && !isTerminalHost)
                    {
                        return false;
                    }
                    hasEditableValuePattern = !vp.Current.IsReadOnly;
                }

                bool hasTextPattern = false;

                // A. Managed TextPattern selection / insertion caret with full GetCaretPosEx expansion
                if (element.TryGetCurrentPattern(TextPattern.Pattern, out object patternObj) &&
                    patternObj is TextPattern textPattern)
                {
                    hasTextPattern = true;
                    TextPatternRange[] selections = textPattern.GetSelection();
                    if (selections != null && selections.Length > 0 && selections[0] != null)
                    {
                        TextPatternRange caretRange = selections[0];

                        // Reject read-only web text / paragraphs in Chrome & Edge
                        if (!isTerminalHost)
                        {
                            try
                            {
                                object roAttr = caretRange.GetAttributeValue(TextPattern.IsReadOnlyAttribute);
                                if (roAttr is bool isRo && isRo)
                                {
                                    return false;
                                }
                            }
                            catch
                            {
                            }
                        }

                        // 1) Direct caret / selection bounding rectangle
                        Rect[] rects = caretRange.GetBoundingRectangles();
                        if (rects != null && rects.Length > 0 &&
                            TryExtractCaretFromRect(rects[0], useRightEdge: false, ref fgRect, out xPx, out yPx, out heightPx))
                        {
                            strategy = "ManagedUia_Direct";
                            return true;
                        }

                        // 2) ExpandToEnclosingUnit(TextUnit.Character) -> Windows Terminal & UWP / WinUI cursor cell
                        try
                        {
                            TextPatternRange charRange = caretRange.Clone();
                            charRange.ExpandToEnclosingUnit(TextUnit.Character);
                            Rect[] charRects = charRange.GetBoundingRectangles();
                            if (charRects != null && charRects.Length > 0 &&
                                TryExtractCaretFromRect(charRects[0], useRightEdge: false, ref fgRect, out xPx, out yPx, out heightPx))
                            {
                                strategy = "ManagedUia_ExpandChar";
                                return true;
                            }
                        }
                        catch
                        {
                        }

                        // 3) Previous character (location - 1 -> right edge)
                        try
                        {
                            TextPatternRange prevRange = caretRange.Clone();
                            if (prevRange.MoveEndpointByUnit(TextPatternRangeEndpoint.Start, TextUnit.Character, -1) != 0)
                            {
                                Rect[] prevRects = prevRange.GetBoundingRectangles();
                                if (prevRects != null && prevRects.Length > 0 &&
                                    TryExtractCaretFromRect(prevRects[prevRects.Length - 1], useRightEdge: true, ref fgRect, out xPx, out yPx, out heightPx))
                                {
                                    strategy = "ManagedUia_PrevChar";
                                    return true;
                                }
                            }
                        }
                        catch
                        {
                        }

                        // 4) Next character (location + 1 -> left edge)
                        try
                        {
                            TextPatternRange nextRange = caretRange.Clone();
                            if (nextRange.MoveEndpointByUnit(TextPatternRangeEndpoint.End, TextUnit.Character, 1) != 0)
                            {
                                Rect[] nextRects = nextRange.GetBoundingRectangles();
                                if (nextRects != null && nextRects.Length > 0 &&
                                    TryExtractCaretFromRect(nextRects[0], useRightEdge: false, ref fgRect, out xPx, out yPx, out heightPx))
                                {
                                    strategy = "ManagedUia_NextChar";
                                    return true;
                                }
                            }
                        }
                        catch
                        {
                        }

                        // 5) ExpandToEnclosingUnit(TextUnit.Line) -> Right edge (end of terminal line)
                        try
                        {
                            TextPatternRange lineRange = caretRange.Clone();
                            lineRange.ExpandToEnclosingUnit(TextUnit.Line);
                            Rect[] lineRects = lineRange.GetBoundingRectangles();
                            if (lineRects != null && lineRects.Length > 0 &&
                                TryExtractCaretFromRect(lineRects[lineRects.Length - 1], useRightEdge: true, ref fgRect, out xPx, out yPx, out heightPx))
                            {
                                strategy = "ManagedUia_ExpandLine";
                                return true;
                            }
                        }
                        catch
                        {
                        }
                    }
                }

                // B. Element BoundingRectangle:
                //    Only accept genuinely editable inputs (Edit or non-readonly ValuePattern),
                //    plus tiny floating IME proxy <textarea> (<= 48x64px)
                Rect elemRect = element.Current.BoundingRectangle;
                bool isEditableInput = ct == ControlType.Edit || hasEditableValuePattern;
                bool isFloatingProxy = hasTextPattern &&
                                       !elemRect.IsEmpty &&
                                       elemRect.Width >= 0 && elemRect.Width <= 48 &&
                                       elemRect.Height >= 0 && elemRect.Height <= 64;
                if ((isEditableInput || isFloatingProxy) &&
                    TryExtractCaretFromElementBounds(elemRect, ref fgRect, out xPx, out yPx, out heightPx, out strategy))
                {
                    return true;
                }
            }
            catch
            {
            }

            return false;
        }

        private static bool TryExtractCaretFromElementBounds(
            Rect elemRect,
            ref Win32Rect fgRect,
            out int xPx,
            out int yPx,
            out int heightPx,
            out string strategy)
        {
            xPx = 0;
            yPx = 0;
            heightPx = 20;
            strategy = string.Empty;

            if (elemRect.IsEmpty || double.IsNaN(elemRect.Left) || double.IsInfinity(elemRect.Left))
            {
                return false;
            }

            // 1) Floating IME proxy <textarea> (Monaco .inputarea & xterm.js .xterm-helper-textarea in Kero / VS Code):
            //    Positioned at the exact cursor (left, top) with tiny width (0..48px) and line height (0..64px).
            if (elemRect.Width >= 0 && elemRect.Width <= 48 &&
                elemRect.Height >= 0 && elemRect.Height <= 64)
            {
                int cx = (int)Math.Round(elemRect.Left);
                int cy = (int)Math.Round(elemRect.Top);
                int ch = elemRect.Height >= 8 ? (int)Math.Round(elemRect.Height) : 20;
                if ((cx != 0 || cy != 0) && IsReasonableCaretPoint(cx, cy, ref fgRect))
                {
                    xPx = cx;
                    yPx = cy;
                    heightPx = ch;
                    strategy = "FloatingImeTextarea";
                    return true;
                }
            }

            // 2) InputSourcePro container fallback (CursorRectInfo.container):
            //    If focused element is an input box (e.g., search bar, address bar, or chat prompt box) with height <= 360px,
            //    anchor near its top-left so the indicator sits cleanly 6 DIP above the input box.
            double fgW = Math.Max(1.0, fgRect.Right - fgRect.Left);
            double fgH = Math.Max(1.0, fgRect.Bottom - fgRect.Top);
            if (elemRect.Width > 48 &&
                elemRect.Height >= 14 &&
                elemRect.Height <= 360 &&
                elemRect.Height < fgH * 0.42 &&
                (elemRect.Width * elemRect.Height) / (fgW * fgH) < 0.80)
            {
                int cx = (int)Math.Round(elemRect.Left + 12.0);
                int cy = (int)Math.Round(elemRect.Top + 4.0);
                if (IsReasonableCaretPoint(cx, cy, ref fgRect))
                {
                    xPx = cx;
                    yPx = cy;
                    heightPx = 20;
                    strategy = "InputContainer";
                    return true;
                }
            }

            return false;
        }

        private static bool TryExtractCaretFromRect(
            Rect rect,
            bool useRightEdge,
            ref Win32Rect fgRect,
            out int xPx,
            out int yPx,
            out int heightPx)
        {
            xPx = 0;
            yPx = 0;
            heightPx = 20;

            if (rect.IsEmpty || double.IsNaN(rect.Left) || double.IsInfinity(rect.Left))
            {
                return false;
            }

            int cx = (int)Math.Round(useRightEdge ? rect.Right : rect.Left);
            int cy = (int)Math.Round(rect.Top);
            int ch = (int)Math.Round(rect.Height);

            if ((cx == 0 && cy == 0) || ch < 0 || ch > 160 || !IsReasonableCaretPoint(cx, cy, ref fgRect))
            {
                return false;
            }

            xPx = cx;
            yPx = cy;
            heightPx = ch > 4 ? ch : 20;
            return true;
        }

        private static bool TryGetMsaaCaretRect(
            IntPtr hwnd,
            ref Win32Rect fgRect,
            out int xPx,
            out int yPx,
            out int heightPx)
        {
            xPx = 0;
            yPx = 0;
            heightPx = 20;

            if (hwnd == IntPtr.Zero)
            {
                return false;
            }

            try
            {
                Guid iid = IidIAccessible;
                // GetCaretPosEx.ahk pattern: query raw IAccessible pointer for OBJID_CARET (0xFFFFFFF8)
                // and invoke vtable slot 22 (accLocation) directly so it works on both STA and MTA threads!
                if (AccessibleObjectFromWindowPtr(hwnd, ObjIdCaret, ref iid, out IntPtr accCaret) == 0 &&
                    accCaret != IntPtr.Zero)
                {
                    IntPtr varChild = Marshal.AllocHGlobal(24);
                    try
                    {
                        for (int i = 0; i < 24; i++) Marshal.WriteByte(varChild, i, 0);
                        Marshal.WriteInt16(varChild, 0, 3); // VT_I4 = 3, lVal = 0 (CHILDID_SELF)

                        ComAccLocationDelegate accLoc = GetVtableDelegate<ComAccLocationDelegate>(accCaret, 22);
                        int hr = accLoc(accCaret, out int cx, out int cy, out int cw, out int ch, varChild);
                        if (hr == 0 && (cx != 0 || cy != 0) && ch >= 0 && ch < 160 && IsReasonableCaretPoint(cx, cy, ref fgRect))
                        {
                            xPx = cx;
                            yPx = cy;
                            heightPx = ch > 4 ? ch : 20;
                            return true;
                        }
                    }
                    finally
                    {
                        Marshal.FreeHGlobal(varChild);
                        Marshal.Release(accCaret);
                    }
                }
            }
            catch
            {
            }

            return false;
        }

        private static bool IsReasonableCaretPoint(int x, int y, ref Win32Rect fgRect)
        {
            if (x < fgRect.Left - 8 || x > fgRect.Right + 8 ||
                y < fgRect.Top - 8 || y > fgRect.Bottom + 8)
            {
                return false;
            }

            // Reject fake (0,0) client origins that sit at the exact top-left window border
            if (Math.Abs(x - fgRect.Left) <= 2 && Math.Abs(y - fgRect.Top) <= 2)
            {
                return false;
            }

            return true;
        }

        private static IntPtr ResolveActiveMonitor()
        {
            IntPtr hMon = IntPtr.Zero;
            IntPtr fg = GetForegroundWindow();
            if (fg != IntPtr.Zero)
            {
                hMon = MonitorFromWindow(fg, MonitorDefaultToNearest);
            }

            if (hMon == IntPtr.Zero)
            {
                if (GetCursorPos(out Win32Point pt))
                {
                    hMon = MonitorFromPoint(pt, MonitorDefaultToNearest);
                }
            }

            return hMon;
        }

        /// <summary>
        /// Inspects the actual live taskbar window rectangle on this monitor so Windhawk's
        /// taskbar auto-hide mod (or native Windows auto-hide taskbar) is respected dynamically:
        /// - When the taskbar is slid off-screen (hidden), returns 0 so the OSD sits 12 DIP from the physical bottom.
        /// - When the taskbar is visible on-screen, returns the visible taskbar overlap height.
        /// </summary>
        public static double GetVisibleBottomTaskbarInsetDip(IntPtr targetMonitor, ref Win32MonitorInfo mi, double dpiY)
        {
            if (dpiY <= 0) dpiY = 1.0;

            double maxBottomInsetPx = 0.0;
            maxBottomInsetPx = Math.Max(maxBottomInsetPx, MeasureTaskbarClassBottomInsetPx("Shell_TrayWnd", targetMonitor, ref mi));
            maxBottomInsetPx = Math.Max(maxBottomInsetPx, MeasureTaskbarClassBottomInsetPx("Shell_SecondaryTrayWnd", targetMonitor, ref mi));

            if (maxBottomInsetPx > 0.0)
            {
                return maxBottomInsetPx / dpiY;
            }

            int workAreaBottomDiffPx = mi.rcMonitor.Bottom - mi.rcWork.Bottom;
            if (workAreaBottomDiffPx > 4 && !AnyTaskbarExistsOnMonitor(targetMonitor))
            {
                return workAreaBottomDiffPx / dpiY;
            }

            return 0.0;
        }

        private static bool AnyTaskbarExistsOnMonitor(IntPtr targetMonitor)
        {
            return ClassHasWindowOnMonitor("Shell_TrayWnd", targetMonitor) ||
                   ClassHasWindowOnMonitor("Shell_SecondaryTrayWnd", targetMonitor);
        }

        private static bool ClassHasWindowOnMonitor(string className, IntPtr targetMonitor)
        {
            IntPtr hwnd = IntPtr.Zero;
            while (true)
            {
                hwnd = FindWindowEx(IntPtr.Zero, hwnd, className, null);
                if (hwnd == IntPtr.Zero)
                {
                    break;
                }
                if (MonitorFromWindow(hwnd, MonitorDefaultToNearest) == targetMonitor)
                {
                    return true;
                }
            }
            return false;
        }

        private static double MeasureTaskbarClassBottomInsetPx(string className, IntPtr targetMonitor, ref Win32MonitorInfo mi)
        {
            double bestInsetPx = 0.0;
            IntPtr hwnd = IntPtr.Zero;
            int monWidth = mi.rcMonitor.Right - mi.rcMonitor.Left;
            int monHeight = mi.rcMonitor.Bottom - mi.rcMonitor.Top;

            while (true)
            {
                hwnd = FindWindowEx(IntPtr.Zero, hwnd, className, null);
                if (hwnd == IntPtr.Zero)
                {
                    break;
                }

                if (!IsWindowVisible(hwnd))
                {
                    continue;
                }

                if (MonitorFromWindow(hwnd, MonitorDefaultToNearest) != targetMonitor)
                {
                    continue;
                }

                if (!GetWindowRect(hwnd, out Win32Rect tbRect))
                {
                    continue;
                }

                int tbWidth = tbRect.Right - tbRect.Left;
                int tbHeight = tbRect.Bottom - tbRect.Top;
                if (tbWidth < monWidth / 3 || tbHeight <= 0 || tbHeight > monHeight / 3)
                {
                    continue;
                }

                int interTop = Math.Max(tbRect.Top, mi.rcMonitor.Top);
                int interBottom = Math.Min(tbRect.Bottom, mi.rcMonitor.Bottom);
                int visibleOverlapHeight = interBottom - interTop;

                int distFromBottom = Math.Abs(mi.rcMonitor.Bottom - interBottom);
                if (visibleOverlapHeight > 6 && distFromBottom <= 16)
                {
                    double insetFromMonitorBottom = mi.rcMonitor.Bottom - interTop;
                    if (insetFromMonitorBottom > bestInsetPx)
                    {
                        bestInsetPx = insetFromMonitorBottom;
                    }
                }
            }

            return bestInsetPx;
        }
    }
}
