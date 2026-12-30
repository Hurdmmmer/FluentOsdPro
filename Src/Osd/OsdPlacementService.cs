using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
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
        public ExactCaretAnchor(IntPtr hwnd, int xPx, int yPx, int widthPx, int heightPx, string strategy)
        {
            Hwnd = hwnd;
            XPx = xPx;
            YPx = yPx;
            WidthPx = widthPx > 0 ? widthPx : 0;
            HeightPx = heightPx;
            Strategy = strategy ?? string.Empty;
        }

        public ExactCaretAnchor(IntPtr hwnd, int xPx, int yPx, int heightPx, string strategy)
            : this(hwnd, xPx, yPx, 0, heightPx, strategy)
        {
        }

        public IntPtr Hwnd { get; }
        public int XPx { get; }
        public int YPx { get; }
        public int WidthPx { get; }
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
        private const int UiaProcessIdPropertyId = 30002;
        private const int UiaControlTypePropertyId = 30003;
        private const int UiaHasKeyboardFocusPropertyId = 30008;
        private const int UiaIsPasswordPropertyId = 30019;
        private const int UiaIsReadOnlyAttributeId = 40015;
        private const uint GaRoot = 2;
        private const long PerWindowWarmupCooldownMs = 30000L;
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
        private static int _lastCaretWidthPx;
        private static int _lastCaretHeightPx;
        private static string _lastCaretStrategy = string.Empty;
        private static IntPtr _lastWarmedFg;
        private static long _lastWarmedTick = -10000L;
        private static long _caretInvalidationVersion = 1;
        private static int _passiveMsaaMissStreak;
        private static int _passiveLeaveMissStreak;
        private static IntPtr _passiveFollowLastFg;
        private static IntPtr _lastWinEventCaretFg;
        private static long _lastWinEventCaretTick = -10000L;
        private static readonly Dictionary<IntPtr, long> _lastWarmupTickByHwnd = new Dictionary<IntPtr, long>();
        private static readonly HashSet<IntPtr> _uiaPreferredWindows = new HashSet<IntPtr>();
        private static readonly HashSet<IntPtr> _uiaControlTypeAwareWindows = new HashSet<IntPtr>();
        private static readonly uint OwnProcessId = (uint)System.Diagnostics.Process.GetCurrentProcess().Id;
        private static readonly object _caretCacheLock = new object();

        // 常驻单例 MTA UIA 工作线程状态：进程生命周期内仅初始化一次 CUIAutomation8 与 CacheRequest，避免重复 COM 建毁
        private static readonly object _uiaWorkerLock = new object();
        private static Thread _uiaWorkerThread;
        private static AutoResetEvent _uiaWorkReadyEvent;
        private static ManualResetEventSlim _uiaWorkDoneEvent;
        private static volatile bool _uiaWorkerStopping;
        private static Func<IntPtr, IntPtr, bool> _pendingUiaWork;
        private static bool _pendingUiaWorkResult;
        private static readonly object _uiaCallGate = new object();

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int ComCreateCacheRequestDelegate(IntPtr thisPtr, out IntPtr cacheRequest);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int ComGetFocusedElementBuildCacheDelegate(IntPtr thisPtr, IntPtr cacheRequest, out IntPtr element);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int ComCacheRequestAddPropertyDelegate(IntPtr thisPtr, int propertyId);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int ComCacheRequestAddPatternDelegate(IntPtr thisPtr, int patternId);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int ComGetCachedPatternDelegate(IntPtr thisPtr, int patternId, out IntPtr patternObj);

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
        private static extern bool IsWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern IntPtr GetAncestor(IntPtr hwnd, uint gaFlags);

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
            int caretWidthPx = 0;
            int caretHeightPx = 18;
            bool hasTextCaret = false;

            IntPtr hMon;
            if (position == OsdPosition.FollowCursor &&
                TryGetTextCaretPhysicalPoint(out caretXPx, out caretYPx, out caretWidthPx, out caretHeightPx))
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
                        double anchorWDip = Math.Max(0.0, Math.Min(48.0, caretWidthPx / dpiX));
                        double anchorHDip = Math.Max(14.0, caretHeightPx / dpiY);

                        ComputeCaretRelativeCoordinates(
                            anchorXDip,
                            anchorYDip,
                            anchorWDip,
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
            double anchorWDip = Math.Max(0.0, Math.Min(48.0, anchor.WidthPx / dpiX));
            double anchorHDip = Math.Max(14.0, anchor.HeightPx / dpiY);

            ComputeCaretRelativeCoordinates(
                anchorXDip,
                anchorYDip,
                anchorWDip,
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
        /// 基于完整 2D 光标矩形 [anchorXDip, anchorXDip + anchorWDip] × [anchorYDip, anchorYDip + anchorHDip]
        /// 计算 8 方位锚点坐标，兼容细竖线光标与宽块状终端光标（右侧从右边缘起算零遮挡），
        /// 并在贴近显示器或任务栏边缘空间不足时自动退避与安全夹持。
        /// </summary>
        private static void ComputeCaretRelativeCoordinates(
            double anchorXDip,
            double anchorYDip,
            double anchorWDip,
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
            const double edgeMargin = 2.0;
            const double hCornerGap = 4.0;
            const double hSideGap = 6.0;
            const double vGap = 3.0;

            double anchorRightDip = anchorXDip + anchorWDip;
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
                        left = anchorRightDip + hCornerGap;
                    }
                    break;

                case CaretRelativePosition.TopCenter:
                case CaretRelativePosition.BottomCenter:
                    left = anchorXDip + (anchorWDip * 0.5) - (widthDip * 0.5);
                    break;

                case CaretRelativePosition.LeftCenter:
                    left = anchorXDip - widthDip - hSideGap;
                    if (left < minLeft)
                    {
                        left = anchorRightDip + hSideGap;
                    }
                    break;

                case CaretRelativePosition.RightCenter:
                    left = anchorRightDip + hSideGap;
                    if (left > maxLeft)
                    {
                        left = anchorXDip - widthDip - hSideGap;
                    }
                    break;

                case CaretRelativePosition.TopRight:
                case CaretRelativePosition.BottomRight:
                default:
                    left = anchorRightDip + hCornerGap;
                    if (left > maxLeft)
                    {
                        left = anchorXDip - widthDip - hSideGap;
                    }
                    break;
            }

            switch (relativePos)
            {
                case CaretRelativePosition.BottomRight:
                case CaretRelativePosition.BottomLeft:
                case CaretRelativePosition.BottomCenter:
                    finalTop = anchorYDip + anchorHDip + vGap;
                    if (finalTop > maxTop)
                    {
                        // 紧贴任务栏的最底行放不下正下方时，右下/左下优先侧移至光标外侧齐平（从 anchorRight/anchorLeft 外边缘起算），
                        // 避免违背用户下侧习惯突然跳到上方；仅当同侧无空间或下居中模式时才镜像翻到上方
                        if (relativePos == CaretRelativePosition.BottomRight && (anchorRightDip + hSideGap) <= maxLeft)
                        {
                            left = anchorRightDip + hSideGap;
                            finalTop = Math.Min(maxTop, anchorYDip + ((anchorHDip - heightDip) * 0.5));
                        }
                        else if (relativePos == CaretRelativePosition.BottomLeft && (anchorXDip - widthDip - hSideGap) >= minLeft)
                        {
                            left = anchorXDip - widthDip - hSideGap;
                            finalTop = Math.Min(maxTop, anchorYDip + ((anchorHDip - heightDip) * 0.5));
                        }
                        else
                        {
                            finalTop = anchorYDip - heightDip - vGap;
                        }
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

            if (TryGetTextCaretPhysicalPoint(out int xPx, out int yPx, out int wPx, out int hPx))
            {
                string strat;
                lock (_caretCacheLock)
                {
                    strat = _lastCaretStrategy ?? string.Empty;
                }
                anchor = new ExactCaretAnchor(fg, xPx, yPx, wPx, hPx, strat);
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

            if (TryComputeTextCaretPhysicalPoint(fg, isPassiveFocusBadge: true, isAppSwitch: isAppSwitch, out int cx, out int cy, out int cw, out int ch, out string strategy))
            {
                lock (_caretCacheLock)
                {
                    _lastCaretLookupFg = fg;
                    _lastCaretLookupTick = Program.MonotonicTickMs();
                    _lastCaretLookupSuccess = true;
                    _lastCaretXPx = cx;
                    _lastCaretYPx = cy;
                    _lastCaretWidthPx = cw;
                    _lastCaretHeightPx = ch;
                    _lastCaretStrategy = strategy;
                }

                anchor = new ExactCaretAnchor(fg, cx, cy, cw, ch, strategy);
                return true;
            }

            // 钩子窗口返回协议级未命中时立刻失效热缓存，防止紧接着切输入法误复用 420ms 内残存坐标
            if (ImeHookCaretBridge.IsWindowKnownToNeedHook(fg))
            {
                InvalidateCaretCache();
            }

            return false;
        }

        /// <summary>
        /// 被动焦点徽章可见期间的轻量光标跟随轮询。
        /// 对高精度 Win32Caret/MsaaCaret 单帧闪烁施加基线粘性，并对标准通道偶发灭帧施加连续未命中防抖，避免徽章在输入框内频繁闪断。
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
                _passiveLeaveMissStreak = 0;
                leftEditableInput = true;
                return false;
            }

            if (fg != _passiveFollowLastFg)
            {
                _passiveFollowLastFg = fg;
                _passiveMsaaMissStreak = 0;
                _passiveLeaveMissStreak = 0;
            }

            if (ImeHookCaretBridge.IsWindowKnownToNeedHook(fg))
            {
                if (TryCheckUiaFocusExplicitlyBlocked(fg, timeoutMs: 40, out int blockedFollowCt, out bool blockedFollowPwd))
                {
                    _passiveLeaveMissStreak = 0;
                    ImeHookCaretBridge.MarkWindowLeftEditableInput(fg);
                    leftEditableInput = true;
                    return false;
                }

                if (ImeHookCaretBridge.TryPollPassiveFollowCaret(fg, out anchor, out bool explicitlyInvalidated))
                {
                    _passiveLeaveMissStreak = 0;
                    return true;
                }
                if (explicitlyInvalidated)
                {
                    _passiveLeaveMissStreak = 0;
                    InvalidateCaretCache();
                    leftEditableInput = true;
                }
                return false;
            }

            if (TryComputeTextCaretPhysicalPoint(fg, isPassiveFocusBadge: true, isAppSwitch: false, out int cx, out int cy, out int cw, out int ch, out string strategy))
            {
                _passiveLeaveMissStreak = 0;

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
                        return false;
                    }
                }

                anchor = new ExactCaretAnchor(fg, cx, cy, cw, ch, strategy);
                return true;
            }

            // 标准光标通道允许短暂闪烁灭帧，连续 3 拍未命中且无近期系统光标事件推流时才判定已离开可编辑区
            _passiveLeaveMissStreak++;
            if (_passiveLeaveMissStreak < 3 || HasRecentWinEventCaretForWindow(fg, 450L))
            {
                return false;
            }

            _passiveLeaveMissStreak = 0;
            leftEditableInput = true;
            return false;
        }

        /// <summary>
        /// 退出时释放常驻 MTA UIA 线程及单例 CUIAutomation8 / CacheRequest COM 句柄。
        /// </summary>
        public static void Shutdown()
        {
            Thread worker;
            lock (_uiaWorkerLock)
            {
                _uiaWorkerStopping = true;
                worker = _uiaWorkerThread;
                _uiaWorkReadyEvent?.Set();
            }

            if (worker != null && worker.IsAlive)
            {
                try { worker.Join(300); } catch { }
            }
        }

        /// <summary>
        /// 响应系统主动推送的 EVENT_OBJECT_LOCATIONCHANGE(OBJID_CARET) 事件，以亚毫秒开销采集并刷新热缓存。
        /// </summary>
        public static bool TryCaptureLiveCaretFromWinEvent(IntPtr caretHwnd, uint eventThread, out ExactCaretAnchor anchor)
        {
            anchor = default;
            if (caretHwnd == IntPtr.Zero || !IsWindow(caretHwnd))
            {
                return false;
            }

            IntPtr fg = GetForegroundWindow();
            if (fg == IntPtr.Zero)
            {
                return false;
            }

            IntPtr root = GetAncestor(caretHwnd, GaRoot);
            if (root == IntPtr.Zero)
            {
                root = caretHwnd;
            }

            if (root != fg || !GetWindowRect(fg, out Win32Rect fgRect))
            {
                return false;
            }

            int xPx = 0;
            int yPx = 0;
            int wPx = 0;
            int hPx = 20;
            string strategy = string.Empty;

            if (eventThread != 0)
            {
                GuiThreadInfo guiInfo = new GuiThreadInfo { cbSize = Marshal.SizeOf(typeof(GuiThreadInfo)) };
                if (GetGUIThreadInfo(eventThread, ref guiInfo) && guiInfo.hwndCaret != IntPtr.Zero)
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
                            wPx = cw > 0 && cw <= 140 ? cw : 0;
                            hPx = ch > 2 && ch < 120 ? ch : 20;
                            strategy = "Win32Caret";
                        }
                    }
                }
            }

            if (string.IsNullOrEmpty(strategy) &&
                TryGetMsaaCaretRect(caretHwnd, ref fgRect, out xPx, out yPx, out wPx, out hPx))
            {
                strategy = "MsaaCaret";
            }

            if (string.IsNullOrEmpty(strategy))
            {
                return false;
            }

            long now = Program.MonotonicTickMs();
            lock (_caretCacheLock)
            {
                _lastCaretLookupFg = fg;
                _lastCaretLookupTick = now;
                _lastCaretLookupSuccess = true;
                _lastCaretXPx = xPx;
                _lastCaretYPx = yPx;
                _lastCaretWidthPx = wPx;
                _lastCaretHeightPx = hPx;
                _lastCaretStrategy = strategy;
                _lastWinEventCaretFg = fg;
                _lastWinEventCaretTick = now;
                _uiaPreferredWindows.Remove(fg);
            }

            ImeHookCaretBridge.MarkWindowAsStandardCaret(fg);
            anchor = new ExactCaretAnchor(fg, xPx, yPx, wPx, hPx, strategy);
            return true;
        }

        /// <summary>
        /// 判断指定前台窗口近期是否正由系统 WinEvent(OBJID_CARET) 持续推流光标坐标。
        /// </summary>
        public static bool HasRecentWinEventCaretForWindow(IntPtr fg, long maxAgeMs)
        {
            if (fg == IntPtr.Zero) return false;
            long now = Program.MonotonicTickMs();
            lock (_caretCacheLock)
            {
                return _lastWinEventCaretFg == fg &&
                       now >= _lastWinEventCaretTick &&
                       (now - _lastWinEventCaretTick) <= maxAgeMs;
            }
        }

        private static bool RunOnPersistentUiaWorker(Func<IntPtr, IntPtr, bool> work, int timeoutMs)
        {
            if (work == null || _uiaWorkerStopping)
            {
                return false;
            }

            EnsureUiaWorkerStarted();

            lock (_uiaCallGate)
            {
                if (_uiaWorkerStopping || _uiaWorkReadyEvent == null || _uiaWorkDoneEvent == null)
                {
                    return false;
                }

                _pendingUiaWorkResult = false;
                _pendingUiaWork = work;
                _uiaWorkDoneEvent.Reset();
                _uiaWorkReadyEvent.Set();

                if (_uiaWorkDoneEvent.Wait(timeoutMs))
                {
                    return _pendingUiaWorkResult;
                }

                return false;
            }
        }

        private static void EnsureUiaWorkerStarted()
        {
            if (_uiaWorkerThread != null)
            {
                return;
            }

            lock (_uiaWorkerLock)
            {
                if (_uiaWorkerThread != null || _uiaWorkerStopping)
                {
                    return;
                }

                _uiaWorkReadyEvent = new AutoResetEvent(false);
                _uiaWorkDoneEvent = new ManualResetEventSlim(false);
                _uiaWorkerThread = new Thread(UiaWorkerThreadLoop)
                {
                    IsBackground = true,
                    Name = "FluentOsd_UiaCaretWorker"
                };
                _uiaWorkerThread.SetApartmentState(ApartmentState.MTA);
                _uiaWorkerThread.Start();
            }
        }

        private static void UiaWorkerThreadLoop()
        {
            IntPtr uia = IntPtr.Zero;
            IntPtr cacheReq = IntPtr.Zero;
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

                if (hr == 0 && uia != IntPtr.Zero)
                {
                    try
                    {
                        ComCreateCacheRequestDelegate createReq = GetVtableDelegate<ComCreateCacheRequestDelegate>(uia, 20);
                        if (createReq(uia, out cacheReq) == 0 && cacheReq != IntPtr.Zero)
                        {
                            ComCacheRequestAddPropertyDelegate addProp = GetVtableDelegate<ComCacheRequestAddPropertyDelegate>(cacheReq, 3);
                            ComCacheRequestAddPatternDelegate addPat = GetVtableDelegate<ComCacheRequestAddPatternDelegate>(cacheReq, 4);
                            addProp(cacheReq, UiaProcessIdPropertyId);
                            addProp(cacheReq, UiaControlTypePropertyId);
                            addProp(cacheReq, UiaHasKeyboardFocusPropertyId);
                            addProp(cacheReq, UiaIsPasswordPropertyId);
                            addProp(cacheReq, UiaBoundingRectanglePropertyId);
                            addPat(cacheReq, UiaValuePatternId);
                            addPat(cacheReq, UiaTextPattern2Id);
                            addPat(cacheReq, UiaTextPatternId);
                        }
                    }
                    catch
                    {
                        if (cacheReq != IntPtr.Zero)
                        {
                            Marshal.Release(cacheReq);
                            cacheReq = IntPtr.Zero;
                        }
                    }
                }

                while (!_uiaWorkerStopping)
                {
                    _uiaWorkReadyEvent.WaitOne();
                    if (_uiaWorkerStopping)
                    {
                        break;
                    }

                    Func<IntPtr, IntPtr, bool> work = _pendingUiaWork;
                    _pendingUiaWork = null;
                    bool res = false;
                    if (work != null && uia != IntPtr.Zero)
                    {
                        try
                        {
                            res = work(uia, cacheReq);
                        }
                        catch
                        {
                            res = false;
                        }
                    }

                    _pendingUiaWorkResult = res;
                    _uiaWorkDoneEvent.Set();
                }
            }
            catch
            {
            }
            finally
            {
                if (cacheReq != IntPtr.Zero) Marshal.Release(cacheReq);
                if (uia != IntPtr.Zero) Marshal.Release(uia);
            }
        }

        private static bool IsWindowUiaPreferred(IntPtr fg)
        {
            lock (_caretCacheLock)
            {
                return _uiaPreferredWindows.Contains(fg);
            }
        }

        private static void MarkWindowUiaPreferred(IntPtr fg, bool preferred)
        {
            if (fg == IntPtr.Zero) return;
            lock (_caretCacheLock)
            {
                if (preferred)
                {
                    if (_uiaPreferredWindows.Count > 64)
                    {
                        _uiaPreferredWindows.RemoveWhere(h => h == IntPtr.Zero || !IsWindow(h));
                    }
                    _uiaPreferredWindows.Add(fg);
                }
                else
                {
                    _uiaPreferredWindows.Remove(fg);
                }
            }
        }

        private static bool IsWindowUiaControlTypeAware(IntPtr fg)
        {
            lock (_caretCacheLock)
            {
                return _uiaControlTypeAwareWindows.Contains(fg);
            }
        }

        private static void MarkWindowUiaControlTypeAware(IntPtr fg)
        {
            if (fg == IntPtr.Zero) return;
            lock (_caretCacheLock)
            {
                if (_uiaControlTypeAwareWindows.Count > 96)
                {
                    _uiaControlTypeAwareWindows.RemoveWhere(h => h == IntPtr.Zero || !IsWindow(h));
                }
                _uiaControlTypeAwareWindows.Add(fg);
            }
        }

        /// <summary>
        /// 单次轻量 IPC 检查当前前台窗口的 UIA 焦点元素是否明确为密码框或非可编辑控件（如 ListItem/TreeItem/Button），
        /// 防止带键入搜索功能的列表控件（如 Arke 文件列表）穿透触发 ImeHook 光标误弹。
        /// </summary>
        private static bool TryCheckUiaFocusExplicitlyBlocked(IntPtr fg, int timeoutMs, out int blockedControlTypeId, out bool isPassword)
        {
            blockedControlTypeId = 0;
            isPassword = false;
            if (fg == IntPtr.Zero)
            {
                return false;
            }

            GetWindowThreadProcessId(fg, out uint fgPid);
            if (fgPid == 0)
            {
                return false;
            }

            int resCt = 0;
            bool resPwd = false;
            bool blocked = RunOnPersistentUiaWorker((uia, cacheReq) =>
            {
                IntPtr focusedEle = IntPtr.Zero;
                try
                {
                    bool usedCache = false;
                    if (cacheReq != IntPtr.Zero)
                    {
                        ComGetFocusedElementBuildCacheDelegate getFocusedCached = GetVtableDelegate<ComGetFocusedElementBuildCacheDelegate>(uia, 12);
                        if (getFocusedCached(uia, cacheReq, out focusedEle) == 0 && focusedEle != IntPtr.Zero)
                        {
                            usedCache = true;
                        }
                    }

                    if (focusedEle == IntPtr.Zero)
                    {
                        ComGetFocusedElementDelegate getFocused = GetVtableDelegate<ComGetFocusedElementDelegate>(uia, 8);
                        getFocused(uia, out focusedEle);
                    }

                    if (focusedEle == IntPtr.Zero)
                    {
                        return false;
                    }

                    // 校验焦点元素归属当前前台进程，避免窗口切换过渡瞬间误读上一窗口元素
                    ComGetCurrentControlTypeDelegate getPid = GetVtableDelegate<ComGetCurrentControlTypeDelegate>(focusedEle, usedCache ? 52 : 20);
                    if (getPid(focusedEle, out int elePid) != 0 || (uint)elePid != fgPid)
                    {
                        return false;
                    }

                    ComGetCurrentBoolPropertyDelegate getIsPwd = GetVtableDelegate<ComGetCurrentBoolPropertyDelegate>(focusedEle, usedCache ? 67 : 35);
                    if (getIsPwd(focusedEle, out int isPwdVal) == 0 && isPwdVal != 0)
                    {
                        resPwd = true;
                        return true;
                    }

                    ComGetCurrentControlTypeDelegate getControlType = GetVtableDelegate<ComGetCurrentControlTypeDelegate>(focusedEle, usedCache ? 53 : 21);
                    if (getControlType(focusedEle, out int ctId) == 0)
                    {
                        if (IsNonEditableUiaControlType(ctId))
                        {
                            resCt = ctId;
                            return true;
                        }
                    }

                    return false;
                }
                catch
                {
                    return false;
                }
                finally
                {
                    if (focusedEle != IntPtr.Zero) Marshal.Release(focusedEle);
                }
            }, timeoutMs);

            blockedControlTypeId = resCt;
            isPassword = resPwd;
            return blocked;
        }

        private static bool ShouldWarmUpHwnd(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return false;
            long now = Program.MonotonicTickMs();
            lock (_caretCacheLock)
            {
                if (_lastWarmupTickByHwnd.Count > 96)
                {
                    List<IntPtr> dead = null;
                    foreach (KeyValuePair<IntPtr, long> kv in _lastWarmupTickByHwnd)
                    {
                        if (kv.Key == IntPtr.Zero || !IsWindow(kv.Key))
                        {
                            if (dead == null) dead = new List<IntPtr>();
                            dead.Add(kv.Key);
                        }
                    }
                    if (dead != null)
                    {
                        for (int i = 0; i < dead.Count; i++) _lastWarmupTickByHwnd.Remove(dead[i]);
                    }
                }

                if (_lastWarmupTickByHwnd.TryGetValue(hwnd, out long lastTick) &&
                    now >= lastTick &&
                    (now - lastTick) < PerWindowWarmupCooldownMs)
                {
                    return false;
                }

                _lastWarmupTickByHwnd[hwnd] = now;
                return true;
            }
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

                    if (TryComputeTextCaretPhysicalPoint(fg, isPassiveFocusBadge: false, isAppSwitch: false, out int cx, out int cy, out int cw, out int ch, out string strategy))
                    {
                        lock (_caretCacheLock)
                        {
                            _lastCaretLookupFg = fg;
                            _lastCaretLookupTick = Program.MonotonicTickMs();
                            _lastCaretLookupSuccess = true;
                            _lastCaretXPx = cx;
                            _lastCaretYPx = cy;
                            _lastCaretWidthPx = cw;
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
            out int widthPx,
            out int heightPx)
        {
            xPx = 0;
            yPx = 0;
            widthPx = 0;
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
                    widthPx = _lastCaretWidthPx;
                    heightPx = _lastCaretHeightPx;
                    cachedStrategy = _lastCaretStrategy;
                }
            }

            if (cachedStrategy != null)
            {
                Program.LogInfo("[OSD-Caret] Found (" + xPx + "," + yPx + ",w=" + widthPx + ",h=" + heightPx + ") via " + cachedStrategy + " [cached] for HWND=" + fg + " (" + GetWindowClassNameSafe(fg) + ")");
                return true;
            }

            if (TryComputeTextCaretPhysicalPoint(fg, isPassiveFocusBadge: false, isAppSwitch: false, out xPx, out yPx, out widthPx, out heightPx, out string strategy))
            {
                lock (_caretCacheLock)
                {
                    _lastCaretLookupFg = fg;
                    _lastCaretLookupTick = Program.MonotonicTickMs();
                    _lastCaretLookupSuccess = true;
                    _lastCaretXPx = xPx;
                    _lastCaretYPx = yPx;
                    _lastCaretWidthPx = widthPx;
                    _lastCaretHeightPx = heightPx;
                    _lastCaretStrategy = strategy;
                }
                Program.LogInfo("[OSD-Caret] Found (" + xPx + "," + yPx + ",w=" + widthPx + ",h=" + heightPx + ") via " + strategy + " for HWND=" + fg + " (" + GetWindowClassNameSafe(fg) + ")");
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
            out int widthPx,
            out int heightPx,
            out string strategy)
        {
            xPx = 0;
            yPx = 0;
            widthPx = 0;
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
                        widthPx = cw > 0 && cw <= 140 ? cw : 0;
                        heightPx = ch > 2 && ch < 120 ? ch : 20;
                        strategy = "Win32Caret";
                        return true;
                    }
                }
            }

            IntPtr focusHwnd = hasGuiInfo && guiInfo.hwndFocus != IntPtr.Zero ? guiInfo.hwndFocus : fg;
            List<IntPtr> childRenderWindows = CollectRelevantChildWindows(fg);
            string fgClassName = GetWindowClassNameSafe(fg);

            // 快速通道：已知走进程内钩子的窗口先校验其 UIA 焦点是否已明确落在非编辑控件（如文件列表项/树节点/按钮），
            // 防止带键入搜索能力的列表控件误触发 ImeHook；确认可编辑后 0ms 直查钩子采样
            if (ImeHookCaretBridge.IsWindowKnownToNeedHook(fg))
            {
                if (TryCheckUiaFocusExplicitlyBlocked(fg, timeoutMs: isPassiveFocusBadge ? 65 : 40, out int blockedFastCt, out bool blockedFastPwd))
                {
                    ImeHookCaretBridge.MarkWindowLeftEditableInput(fg);
                    Program.LogInfo("[OSD-Caret] UIA non-editable focus (ct=" + blockedFastCt + ",pwd=" + (blockedFastPwd ? "1" : "0") + ") blocked ImeHook for HWND=" + fg + " (" + fgClassName + ")");
                    return false;
                }

                if (ImeHookCaretBridge.EnsureAttachedAndTryGetCaret(fg, !isPassiveFocusBadge, isAppSwitch, out ExactCaretAnchor fastHookAnchor, out string fastDiag))
                {
                    xPx = fastHookAnchor.XPx;
                    yPx = fastHookAnchor.YPx;
                    widthPx = fastHookAnchor.WidthPx;
                    heightPx = fastHookAnchor.HeightPx;
                    strategy = fastHookAnchor.Strategy;
                    Program.LogInfo("[OSD-Caret] Auto ImeHook hit: " + fastDiag + " for HWND=" + fg + " (" + fgClassName + ")");
                    return true;
                }

                Program.LogInfo("[OSD-Caret] Auto ImeHook miss: " + fastDiag + " for HWND=" + fg + " (" + fgClassName + ")");
                return false;
            }

            // 2. 快速通道分流：若该窗口上次已验证通过原生 UIA 定位（如 Windows Terminal），优先直达单例 UIA 通道跳过 MSAA 探测
            int uiaTimeoutMs = isPassiveFocusBadge ? 180 : 95;
            bool preferUiaFirst = IsWindowUiaPreferred(fg);
            if (preferUiaFirst)
            {
                if (TryGetNativeUiaCaretViaWorker(focusHwnd, fg, childRenderWindows, fgRect, uiaTimeoutMs, out xPx, out yPx, out heightPx, out strategy, out bool uiaIsPassword, out bool uiaNonEditable, out int uiaBlockedCt))
                {
                    return true;
                }
                if (uiaIsPassword || uiaNonEditable)
                {
                    if (uiaNonEditable)
                    {
                        MarkWindowUiaControlTypeAware(fg);
                    }
                    return false;
                }
            }

            // 2b. MSAA OBJID_CARET (works in Win32, Office, IDEA, and Chromium/Electron AXSystemCaretWin once warmed)
            if (TryGetMsaaCaretFromHierarchy(focusHwnd, fg, childRenderWindows, ref fgRect, out xPx, out yPx, out widthPx, out heightPx))
            {
                ImeHookCaretBridge.MarkWindowAsStandardCaret(fg);
                MarkWindowUiaPreferred(fg, false);
                strategy = "MsaaCaret";
                return true;
            }

            // 2c. 仅对 30 秒内未预热过的渲染句柄发送一次轻量无障碍唤醒，避免每次失配反复轰炸 12 个子窗口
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

            // 3. 常驻单例 MTA 原生 CUIAutomation8 (GetFocusedElementBuildCache 单次 IPC 批量抓取属性与 Pattern + 密码框与非编辑控件门禁)
            if (!preferUiaFirst)
            {
                if (TryGetNativeUiaCaretViaWorker(focusHwnd, fg, childRenderWindows, fgRect, uiaTimeoutMs, out xPx, out yPx, out heightPx, out strategy, out bool uiaIsPassword, out bool uiaNonEditable, out int uiaBlockedCt))
                {
                    MarkWindowUiaPreferred(fg, true);
                    return true;
                }
                if (uiaIsPassword || uiaNonEditable)
                {
                    if (uiaNonEditable)
                    {
                        MarkWindowUiaControlTypeAware(fg);
                        Program.LogInfo("[OSD-Caret] UIA non-editable focus (ct=" + uiaBlockedCt + ") blocked ImeHook fallback for HWND=" + fg + " (" + fgClassName + ")");
                    }
                    return false;
                }
            }

            // 4. Re-check MSAA OBJID_CARET once more after UIA woke up the renderer
            if (TryGetMsaaCaretFromHierarchy(focusHwnd, fg, childRenderWindows, ref fgRect, out xPx, out yPx, out widthPx, out heightPx))
            {
                ImeHookCaretBridge.MarkWindowAsStandardCaret(fg);
                MarkWindowUiaPreferred(fg, false);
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
                    widthPx = autoHookAnchor.WidthPx;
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

            // 排除桌面、任务栏、系统 XAML/UWP 壳、WPF 常规窗体及标准系统对话框，避免对无光标非输入区无效挂钩
            if (string.Equals(fgClassName, "Progman", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(fgClassName, "WorkerW", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(fgClassName, "Shell_TrayWnd", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(fgClassName, "Shell_SecondaryTrayWnd", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(fgClassName, "NotifyIconOverflowWindow", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(fgClassName, "SDL_app", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(fgClassName, "#32768", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(fgClassName, "#32770", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(fgClassName, "Windows.UI.Core.CoreWindow", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(fgClassName, "XamlWindow", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(fgClassName, "TopLevelWindowForOverflowXamlIsland", StringComparison.OrdinalIgnoreCase) ||
                fgClassName.StartsWith("HwndWrapper[", StringComparison.OrdinalIgnoreCase) ||
                fgClassName.StartsWith("XamlExplorerHostIslandWindow", StringComparison.OrdinalIgnoreCase) ||
                fgClassName.IndexOf("XamlIsland", StringComparison.OrdinalIgnoreCase) >= 0 ||
                fgClassName.IndexOf("ToolSaveBits", StringComparison.OrdinalIgnoreCase) >= 0 ||
                fgClassName.IndexOf("PopupSaveBits", StringComparison.OrdinalIgnoreCase) >= 0 ||
                fgClassName.IndexOf("snip-overlay", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return false;
            }

            // 浏览器 / Electron / Windows Terminal / 资源管理器 / Office 等原生提供标准 UIA/MSAA 光标，返回空即代表点击非编辑区；
            // 未开启无障碍的 JetBrains (SunAwtFrame) 允许在标准探针失配时兜底走 WM_IME_REQUEST(IMR_QUERYCHARPOSITION) 通道
            if (fgClassName.IndexOf("Chrome_WidgetWin", StringComparison.OrdinalIgnoreCase) >= 0 ||
                fgClassName.IndexOf("MozillaWindowClass", StringComparison.OrdinalIgnoreCase) >= 0 ||
                fgClassName.IndexOf("CASCADIA_HOSTING_WINDOW_CLASS", StringComparison.OrdinalIgnoreCase) >= 0 ||
                fgClassName.IndexOf("ApplicationFrameWindow", StringComparison.OrdinalIgnoreCase) >= 0 ||
                fgClassName.IndexOf("CabinetWClass", StringComparison.OrdinalIgnoreCase) >= 0 ||
                fgClassName.IndexOf("Notepad", StringComparison.OrdinalIgnoreCase) >= 0 ||
                fgClassName.IndexOf("OpusApp", StringComparison.OrdinalIgnoreCase) >= 0 ||
                fgClassName.IndexOf("XLMAIN", StringComparison.OrdinalIgnoreCase) >= 0)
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
            if (hwnd == IntPtr.Zero || !ShouldWarmUpHwnd(hwnd))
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
            out int widthPx,
            out int heightPx)
        {
            if (TryGetMsaaCaretRect(focusHwnd, ref fgRect, out xPx, out yPx, out widthPx, out heightPx))
            {
                return true;
            }

            if (focusHwnd != fg && TryGetMsaaCaretRect(fg, ref fgRect, out xPx, out yPx, out widthPx, out heightPx))
            {
                return true;
            }

            if (childRenderWindows != null)
            {
                for (int i = 0; i < childRenderWindows.Count; i++)
                {
                    IntPtr child = childRenderWindows[i];
                    if (child != focusHwnd && child != fg &&
                        TryGetMsaaCaretRect(child, ref fgRect, out xPx, out yPx, out widthPx, out heightPx))
                    {
                        return true;
                    }
                }
            }

            xPx = 0;
            yPx = 0;
            widthPx = 0;
            heightPx = 20;
            return false;
        }

        private static bool TryGetNativeUiaCaretViaWorker(
            IntPtr focusHwnd,
            IntPtr fg,
            List<IntPtr> childRenderWindows,
            Win32Rect fgRect,
            int timeoutMs,
            out int xPx,
            out int yPx,
            out int heightPx,
            out string strategy,
            out bool isPasswordField,
            out bool isExplicitlyNonEditable,
            out int blockedControlTypeId)
        {
            int resX = 0, resY = 0, resH = 20;
            string resStrat = string.Empty;
            bool resPwd = false;
            bool resNonEditable = false;
            int resBlockedCt = 0;

            bool ok = RunOnPersistentUiaWorker((uia, cacheReq) =>
            {
                Win32Rect localRect = fgRect;
                return TryGetNativeUiaCaretRectCore(
                    uia,
                    cacheReq,
                    focusHwnd,
                    fg,
                    childRenderWindows,
                    ref localRect,
                    out resX,
                    out resY,
                    out resH,
                    out resStrat,
                    out resPwd,
                    out resNonEditable,
                    out resBlockedCt);
            }, timeoutMs);

            xPx = resX;
            yPx = resY;
            heightPx = resH;
            strategy = resStrat;
            isPasswordField = resPwd;
            isExplicitlyNonEditable = resNonEditable;
            blockedControlTypeId = resBlockedCt;
            return ok;
        }

        private static bool TryGetNativeUiaCaretRectCore(
            IntPtr uia,
            IntPtr cacheReq,
            IntPtr focusHwnd,
            IntPtr fg,
            List<IntPtr> childRenderWindows,
            ref Win32Rect fgRect,
            out int xPx,
            out int yPx,
            out int heightPx,
            out string strategy,
            out bool isPasswordField,
            out bool isExplicitlyNonEditable,
            out int blockedControlTypeId)
        {
            xPx = 0;
            yPx = 0;
            heightPx = 20;
            strategy = string.Empty;
            isPasswordField = false;
            isExplicitlyNonEditable = false;
            blockedControlTypeId = 0;

            if (uia == IntPtr.Zero)
            {
                return false;
            }

            GetWindowThreadProcessId(fg, out uint fgPid);
            IntPtr focusedEle = IntPtr.Zero;
            try
            {
                bool isMyGoFg = GetWindowClassNameSafe(fg).IndexOf("MyGo", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                GetWindowClassNameSafe(focusHwnd).IndexOf("MyGo", StringComparison.OrdinalIgnoreCase) >= 0;

                // 1) 优先使用 GetFocusedElementBuildCache (slot 12) 通过单次 IPC 预取 ProcessId / ControlType / IsPassword / BoundingRect / Patterns
                bool usedCache = false;
                if (cacheReq != IntPtr.Zero)
                {
                    ComGetFocusedElementBuildCacheDelegate getFocusedCached = GetVtableDelegate<ComGetFocusedElementBuildCacheDelegate>(uia, 12);
                    if (getFocusedCached(uia, cacheReq, out focusedEle) == 0 && focusedEle != IntPtr.Zero)
                    {
                        usedCache = true;
                    }
                }

                if (focusedEle == IntPtr.Zero)
                {
                    ComGetFocusedElementDelegate getFocused = GetVtableDelegate<ComGetFocusedElementDelegate>(uia, 8);
                    getFocused(uia, out focusedEle);
                }

                if (focusedEle != IntPtr.Zero)
                {
                    bool focusedBelongsToFg = false;
                    if (fgPid != 0)
                    {
                        ComGetCurrentControlTypeDelegate getPid = GetVtableDelegate<ComGetCurrentControlTypeDelegate>(focusedEle, usedCache ? 52 : 20);
                        if (getPid(focusedEle, out int elePid) == 0 && (uint)elePid == fgPid)
                        {
                            focusedBelongsToFg = true;
                        }
                    }

                    if (focusedBelongsToFg)
                    {
                        ComGetCurrentControlTypeDelegate getCt = GetVtableDelegate<ComGetCurrentControlTypeDelegate>(focusedEle, usedCache ? 53 : 21);
                        bool isTerminalHost = GetWindowClassNameSafe(fg).IndexOf("CASCADIA_HOSTING_WINDOW_CLASS", StringComparison.OrdinalIgnoreCase) >= 0;
                        if (getCt(focusedEle, out int ctId) == 0)
                        {
                            // 若目标窗口具有细粒度语义 UIA 控件角色（如 Edit / ListItem / TreeItem / Button），记录该窗口支持 UIA 角色裁决
                            if (ctId == 50004 || IsNonEditableUiaControlType(ctId))
                            {
                                MarkWindowUiaControlTypeAware(fg);
                            }

                            if (!isTerminalHost && IsNonEditableUiaControlType(ctId))
                            {
                                isExplicitlyNonEditable = true;
                                blockedControlTypeId = ctId;
                                return false;
                            }
                        }
                    }

                    if (TryExtractCaretFromNativeUiaElement(
                            focusedEle,
                            isSubtreeChild: false,
                            isMyGoSurface: isMyGoFg,
                            useCachedProperties: usedCache,
                            ref fgRect,
                            out xPx,
                            out yPx,
                            out heightPx,
                            out strategy,
                            out isPasswordField))
                    {
                        return true;
                    }

                    if (isPasswordField)
                    {
                        return false;
                    }
                }

                // 2) 若 GetFocusedElement 返回外层容器面板（如 Kero/MyGoSurface），沿原生 COM RawViewWalker (slot 16) 右至左回溯子树
                if (focusHwnd != IntPtr.Zero &&
                    TryWalkNativeUiaSubtreeForCaret(uia, focusHwnd, ref fgRect, out xPx, out yPx, out heightPx, out strategy, out isPasswordField))
                {
                    return true;
                }
                if (isPasswordField) return false;

                if (childRenderWindows != null)
                {
                    for (int i = 0; i < childRenderWindows.Count; i++)
                    {
                        IntPtr child = childRenderWindows[i];
                        if (child != IntPtr.Zero && child != focusHwnd &&
                            TryWalkNativeUiaSubtreeForCaret(uia, child, ref fgRect, out xPx, out yPx, out heightPx, out strategy, out isPasswordField))
                        {
                            return true;
                        }
                        if (isPasswordField) return false;
                    }
                }

                if (fg != IntPtr.Zero && fg != focusHwnd &&
                    TryWalkNativeUiaSubtreeForCaret(uia, fg, ref fgRect, out xPx, out yPx, out heightPx, out strategy, out isPasswordField))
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
            out string strategy,
            out bool isPasswordField)
        {
            xPx = 0;
            yPx = 0;
            heightPx = 20;
            strategy = string.Empty;
            isPasswordField = false;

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
                // IUIAutomation::get_RawViewWalker 精确虚表槽位为 slot 16
                ComGetRawViewWalkerDelegate getRawWalker = GetVtableDelegate<ComGetRawViewWalkerDelegate>(uia, 16);
                if (elemFromHandle(uia, targetHwnd, out rootEle) != 0 || rootEle == IntPtr.Zero ||
                    getRawWalker(uia, out walker) != 0 || walker == IntPtr.Zero)
                {
                    return false;
                }

                if (TryExtractCaretFromNativeUiaElement(rootEle, isSubtreeChild: false, isMyGoSurface: isMyGoSurface, useCachedProperties: false, ref fgRect, out xPx, out yPx, out heightPx, out strategy, out isPasswordField))
                {
                    return true;
                }
                if (isPasswordField) return false;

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

                        if (TryExtractCaretFromNativeUiaElement(curr, isSubtreeChild: true, isMyGoSurface: isMyGoSurface, useCachedProperties: false, ref fgRect, out int cx, out int cy, out int ch, out string strat, out bool childIsPwd))
                        {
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
                        else if (childIsPwd)
                        {
                            isPasswordField = true;
                            return false;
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
            bool useCachedProperties,
            ref Win32Rect fgRect,
            out int xPx,
            out int yPx,
            out int heightPx,
            out string strategy,
            out bool isPasswordField)
        {
            xPx = 0;
            yPx = 0;
            heightPx = 20;
            strategy = string.Empty;
            isPasswordField = false;

            if (uiaEle == IntPtr.Zero)
            {
                return false;
            }

            // 密码框静默保护：get_CachedIsPassword (slot 67) / get_CurrentIsPassword (slot 35)
            ComGetCurrentBoolPropertyDelegate getIsPwd = GetVtableDelegate<ComGetCurrentBoolPropertyDelegate>(uiaEle, useCachedProperties ? 67 : 35);
            if (getIsPwd(uiaEle, out int isPwdVal) == 0 && isPwdVal != 0)
            {
                isPasswordField = true;
                return false;
            }

            int hasFocus = 1;
            if (isSubtreeChild)
            {
                ComGetCurrentBoolPropertyDelegate getFocus = GetVtableDelegate<ComGetCurrentBoolPropertyDelegate>(uiaEle, useCachedProperties ? 58 : 26);
                getFocus(uiaEle, out hasFocus);
            }

            ComGetCurrentControlTypeDelegate getControlType = GetVtableDelegate<ComGetCurrentControlTypeDelegate>(uiaEle, useCachedProperties ? 53 : 21);
            int controlTypeId = 0;
            bool hasControlType = getControlType(uiaEle, out controlTypeId) == 0;
            bool isTerminalHost = GetWindowClassNameSafe(GetForegroundWindow()).IndexOf("CASCADIA_HOSTING_WINDOW_CLASS", StringComparison.OrdinalIgnoreCase) >= 0;

            if (hasControlType && !isTerminalHost && IsNonEditableUiaControlType(controlTypeId))
            {
                return false;
            }

            ComGetCurrentPatternDelegate getPattern = GetVtableDelegate<ComGetCurrentPatternDelegate>(uiaEle, useCachedProperties ? 17 : 16);
            bool hasTextPattern = false;
            bool hasValuePattern = false;
            bool isValueReadOnly = false;

            if (getPattern(uiaEle, UiaValuePatternId, out IntPtr valPattern) == 0 && valPattern != IntPtr.Zero)
            {
                hasValuePattern = true;
                try
                {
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

            // 1) IUIAutomationTextPattern2::GetCaretRange (slot 10)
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

            // 2) IUIAutomationTextPattern::GetSelection (slot 5)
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

            // 3) get_CachedBoundingRectangle (slot 75) / get_CurrentBoundingRectangle (slot 43)
            ComGetCurrentBoundingRectDelegate getBoundingRect = GetVtableDelegate<ComGetCurrentBoundingRectDelegate>(uiaEle, useCachedProperties ? 75 : 43);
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
            out int widthPx,
            out int heightPx)
        {
            xPx = 0;
            yPx = 0;
            widthPx = 0;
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
                            widthPx = cw > 0 && cw <= 140 ? cw : 0;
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
