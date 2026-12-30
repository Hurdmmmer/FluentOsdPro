using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace FluentOsdPro
{
    /// <summary>
    /// Windows 11 HardwareConfirmator / CapsLockFlyout style OSD window for CapsLock and Input Method (IME) switches.
    /// Supports crisp vector scaling (OsdScalePercent: 80%..220%, default 135%) and configurable display duration.
    /// </summary>
    internal sealed class StatusOsdWindow : Window
    {
        private enum OsdVisualMode
        {
            None,
            CapsLock,
            InputMethod
        }

        private enum WindowMotionPhase
        {
            Hidden,
            Entering,
            Visible,
            Exiting
        }

        private const int WmMouseActivate = 0x0021;
        private const int WmEraseBkgnd = 0x0014;
        private const int WmDisplayChange = 0x007E;
        private const int WmDpiChanged = 0x02E0;
        private const int WmPowerBroadcast = 0x0218;
        private const int WmSettingChange = 0x001A;
        private const int WmThemeChanged = 0x031A;
        private const int WmDwmCompositionChanged = 0x031E;
        private const int WmDwmColorizationColorChanged = 0x0320;
        private static readonly int[] DisplayRecoveryDelaysMs = new[] { 90, 260, 550 };
        private const int GclpHbrBackground = -10;
        private const int MaNoActivate = 3;
        private const int SwHide = 0;
        private const int SwShowNoActivate = 4;
        private const uint SwpNoActivate = 0x0010;
        private const uint SwpNoOwnerZOrder = 0x0200;
        private const uint SwpNoSendChanging = 0x0400;
        private static readonly IntPtr HwndTopMost = new IntPtr(-1);

        private const double InitialFlyoutWidthDip = 84.0;
        private const double MinimumFlyoutWidthDip = 64.0;
        private const double MaximumFlyoutWidthDip = 210.0;
        private const double HorizontalChromeDip = 33.0;
        private const double WindowHeightDip = 26.0;
        private const double CompactBadgeSizeDip = 26.0;
        private const double PassiveBadgeMaxIdleMs = 4500.0;
        private const long PassiveTypingMinVisibleMs = 0L;
        private const long ActiveCompactTypingMinVisibleMs = 120L;
        private const long ActiveBannerTypingMinVisibleMs = 350L;
        private const double EnterDurationMs = 130.0;
        private const double ExitDurationMs = 65.0;
        private const double DefaultVisibleDurationMs = 1800.0;
        private const int MotionFrameIntervalMs = 8;

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetWindowPos(
            IntPtr hWnd,
            IntPtr hWndInsertAfter,
            int X,
            int Y,
            int cx,
            int cy,
            uint uFlags);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll", EntryPoint = "SetClassLongPtrW", SetLastError = true)]
        private static extern IntPtr SetClassLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

        [DllImport("user32.dll", EntryPoint = "SetClassLongW", SetLastError = true)]
        private static extern uint SetClassLong32(IntPtr hWnd, int nIndex, uint dwNewLong);

        [DllImport("dwmapi.dll")]
        private static extern int DwmFlush();

        private const int DwmwaCloak = 13;

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int dwAttribute, ref int pvAttribute, int cbAttribute);

        private static void SetDwmCloaked(IntPtr hwnd, bool cloak)
        {
            if (hwnd == IntPtr.Zero) return;
            try
            {
                int val = cloak ? 1 : 0;
                DwmSetWindowAttribute(hwnd, DwmwaCloak, ref val, sizeof(int));
            }
            catch
            {
            }
        }

        private static void ClearWindowClassBackgroundBrush(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero)
            {
                return;
            }

            try
            {
                if (IntPtr.Size == 8)
                {
                    SetClassLongPtr64(hwnd, GclpHbrBackground, IntPtr.Zero);
                }
                else
                {
                    SetClassLong32(hwnd, GclpHbrBackground, 0);
                }
            }
            catch
            {
            }
        }

        [DllImport("winmm.dll")]
        private static extern uint timeBeginPeriod(uint uPeriod);

        [DllImport("winmm.dll")]
        private static extern uint timeEndPeriod(uint uPeriod);

        private readonly DispatcherTimer _hideTimer;
        private readonly DispatcherTimer _motionTimer;
        private readonly DispatcherTimer _displayRecoveryTimer;

        private IntPtr _hwnd = IntPtr.Zero;
        private HwndSource _hwndSource;
        private bool _prewarmed;
        private bool _allowClose;
        private bool _highPrecisionTimerEnabled;
        private bool _needsForceRestyle;
        private int _displayRecoveryStep;
        private long _lastDisplayChangeScheduleTick = -10000L;

        private OsdVisualMode _lastVisualMode = OsdVisualMode.None;
        private bool? _lastStateEnabled;
        private string _lastBadgeGlyph;
        private string _lastTitleText;
        private string _lastDetailText;
        private double _flyoutWidthDip = InitialFlyoutWidthDip;
        private double _flyoutHeightDip = WindowHeightDip;
        private ScaleTransform _surfaceLayoutScale;
        private bool? _lastAppliedDark;
        private bool? _lastAppliedAcrylic;
        private SolidColorBrush _activeForegroundBrush;
        private SolidColorBrush _dimmedForegroundBrush;
        private SolidColorBrush _activeAccentBrush;
        private SolidColorBrush _neutralBadgeBgBrush;
        private SolidColorBrush _dimmedBadgeBgBrush;
        private SolidColorBrush _activeBadgeFgBrush;

        private WindowMotionPhase _motionPhase = WindowMotionPhase.Hidden;
        private long _motionStartedAtTick;
        private double _motionDurationMs;
        private double _motionFromTopDip;
        private double _motionToTopDip;
        private double _currentLeftDip;
        private double _currentTopDip;
        private double _currentDpiX = 1.0;
        private double _currentDpiY = 1.0;
        private OsdPlacement _activePlacement;
        private long _lastLockedCaretVersion = -1;
        private IntPtr _lastLockedFgHwnd = IntPtr.Zero;
        private OsdPosition _lastLockedPositionMode = OsdPosition.SameAsVolume;
        private CaretRelativePosition _lastLockedCaretRelativePos = CaretRelativePosition.TopRight;
        private bool _lastLockedWasCompact;
        private bool _isCompactBadgeMode;
        private bool _isPassiveFocusBadge;
        private long _shownAtTickMs;
        private bool _pendingFirstFrameReveal;
        private int _revealSeq;
        private long _revealRequestedAtTick;
        private bool _pendingRevealAnimate;
        private OsdAnimationStyle _pendingRevealStyle;
        private double _pendingRevealEnterMs;
        private double _pendingRevealStartTop;
        private EventHandler _revealRenderHandler;

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        private Border _surface;
        private Grid _outerGrid;
        private ColumnDefinition _titleColumn;
        private ScaleTransform _contentScale;
        private Border _iconBadge;
        private TextBlock _iconText;
        private TranslateTransform _iconTextCenterOffset;
        private Typeface _iconTypeface;
        private readonly Dictionary<string, Point> _glyphInkCenterOffsetCache = new Dictionary<string, Point>(StringComparer.Ordinal);
        private ScaleTransform _genericIconScale;
        private TranslateTransform _genericIconBounce;

        private Viewbox _lockSymbol;
        private TranslateTransform _shackleBounce;
        private Path _lockBodyPath;
        private Path _lockDotPath;
        private Path _lockShacklePath;
        private RotateTransform _shackleRotation;

        private TextBlock _titleText;
        private TranslateTransform _titleMotion;
        private readonly CaretBadgeWindow _caretBadgeWindow;
        private static StatusOsdWindow _activeInstance;

        [StructLayout(LayoutKind.Sequential)]
        private struct Win32BoundsRect
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetWindowRect(IntPtr hWnd, out Win32BoundsRect lpRect);

        public static bool TryGetVisibleScreenBounds(out int left, out int top, out int right, out int bottom)
        {
            left = 0;
            top = 0;
            right = 0;
            bottom = 0;
            StatusOsdWindow inst = _activeInstance;
            if (inst == null)
            {
                return false;
            }

            if (inst._caretBadgeWindow != null &&
                inst._caretBadgeWindow.TryGetVisibleScreenBounds(out left, out top, out right, out bottom))
            {
                return true;
            }

            if (!inst.IsWideCurrentlyVisible || inst._hwnd == IntPtr.Zero)
            {
                return false;
            }

            if (GetWindowRect(inst._hwnd, out Win32BoundsRect rc) && rc.Right > rc.Left && rc.Bottom > rc.Top)
            {
                left = rc.Left;
                top = rc.Top;
                right = rc.Right;
                bottom = rc.Bottom;
                return true;
            }

            return false;
        }

        public StatusOsdWindow()
        {
            _activeInstance = this;
            _caretBadgeWindow = new CaretBadgeWindow();
            Title = "FluentOsdPro_StatusOSD";
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            Background = Brushes.Transparent;
            ShowInTaskbar = false;
            ShowActivated = false;
            Topmost = true;
            Focusable = false;
            Width = InitialFlyoutWidthDip;
            Height = WindowHeightDip;
            Left = -32000;
            Top = -32000;
            UseLayoutRounding = true;
            SnapsToDevicePixels = true;
            TextOptions.SetTextFormattingMode(this, TextFormattingMode.Ideal);
            TextOptions.SetTextRenderingMode(this, TextRenderingMode.ClearType);

            BuildVisualTree();

            _hideTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(DefaultVisibleDurationMs)
            };
            _hideTimer.Tick += OnHideTimerTick;

            _motionTimer = new DispatcherTimer(DispatcherPriority.Render)
            {
                Interval = TimeSpan.FromMilliseconds(MotionFrameIntervalMs)
            };
            _motionTimer.Tick += OnMotionTimerTick;

            _displayRecoveryTimer = new DispatcherTimer(DispatcherPriority.Render);
            _displayRecoveryTimer.Tick += OnDisplayRecoveryTimerTick;
        }

        private bool IsWideCurrentlyVisible =>
            _pendingFirstFrameReveal ||
            _motionPhase == WindowMotionPhase.Entering ||
            _motionPhase == WindowMotionPhase.Visible ||
            _motionPhase == WindowMotionPhase.Exiting;

        public bool IsCurrentlyVisible =>
            IsWideCurrentlyVisible ||
            (_caretBadgeWindow != null && _caretBadgeWindow.IsCurrentlyVisible);

        public bool IsPassiveFocusBadgeVisible =>
            (_caretBadgeWindow != null && _caretBadgeWindow.IsPassiveFocusBadgeVisible) ||
            (IsWideCurrentlyVisible && _isPassiveFocusBadge);

        public bool IsActiveOsdVisible =>
            (_caretBadgeWindow != null && _caretBadgeWindow.IsActiveOsdVisible) ||
            (IsWideCurrentlyVisible && !_isPassiveFocusBadge);

        private void BuildVisualTree()
        {
            _surfaceLayoutScale = new ScaleTransform(1.0, 1.0);
            _surface = new Border
            {
                CornerRadius = new CornerRadius(5),
                BorderThickness = new Thickness(0),
                Padding = new Thickness(5, 3, 7, 3),
                SnapsToDevicePixels = true,
                LayoutTransform = _surfaceLayoutScale
            };

            _outerGrid = new Grid
            {
                VerticalAlignment = VerticalAlignment.Center,
                RenderTransformOrigin = new Point(0.5, 0.5)
            };
            _contentScale = new ScaleTransform(1.0, 1.0);
            _outerGrid.RenderTransform = _contentScale;
            _outerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            _titleColumn = new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) };
            _outerGrid.ColumnDefinitions.Add(_titleColumn);

            FontFamily cjkFont = new FontFamily("Segoe UI Variable Text, Microsoft YaHei UI, Segoe UI, Microsoft YaHei");

            _iconBadge = new Border
            {
                Width = 16,
                Height = 16,
                CornerRadius = new CornerRadius(3.2),
                BorderThickness = new Thickness(0),
                Margin = new Thickness(0, 0, 5, 0),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
                SnapsToDevicePixels = true,
                RenderTransformOrigin = new Point(0.5, 0.5)
            };

            _genericIconScale = new ScaleTransform(1.0, 1.0);
            _genericIconBounce = new TranslateTransform(0.0, 0.0);
            TransformGroup iconTransformGroup = new TransformGroup();
            iconTransformGroup.Children.Add(_genericIconScale);
            iconTransformGroup.Children.Add(_genericIconBounce);
            _iconBadge.RenderTransform = iconTransformGroup;

            Grid badgeInner = new Grid
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch
            };

            _iconTypeface = new Typeface(cjkFont, FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);
            _iconTextCenterOffset = new TranslateTransform(0.0, 0.0);
            _iconText = new TextBlock
            {
                Text = "拼",
                FontFamily = cjkFont,
                FontSize = 10.5,
                FontWeight = FontWeights.Bold,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                TextAlignment = TextAlignment.Center,
                Margin = new Thickness(0),
                RenderTransform = _iconTextCenterOffset
            };

            _lockSymbol = new Viewbox
            {
                Width = 10.8,
                Height = 10.8,
                Stretch = Stretch.Uniform,
                Visibility = Visibility.Collapsed,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            _shackleBounce = new TranslateTransform(0.0, 0.0);
            TransformGroup lockSymbolTransformGroup = new TransformGroup();
            lockSymbolTransformGroup.Children.Add(_shackleBounce);
            _lockSymbol.RenderTransform = lockSymbolTransformGroup;

            // 与 CaretBadgeWindow 共用归一化 24x24 绝对中心锁路径 (Y:2..22 上下留白完全对称)
            Canvas lockCanvas = new Canvas
            {
                Width = 24,
                Height = 24
            };
            _lockBodyPath = new Path
            {
                Data = Geometry.Parse("M7.25 8C5.45507 8 4 9.45507 4 11.25V18.75C4 20.5449 5.45507 22 7.25 22H16.75C18.5449 22 20 20.5449 20 18.75V11.25C20 9.45507 18.5449 8 16.75 8H7.25ZM5.5 11.25C5.5 10.2835 6.2835 9.5 7.25 9.5H16.75C17.7165 9.5 18.5 10.2835 18.5 11.25V18.75C18.5 19.7165 17.7165 20.5 16.75 20.5H7.25C6.2835 20.5 5.5 19.7165 5.5 18.75V11.25Z")
            };
            _lockDotPath = new Path
            {
                Data = Geometry.Parse("M12 16.5C12.8284 16.5 13.5 15.8284 13.5 15C13.5 14.1716 12.8284 13.5 12 13.5C11.1716 13.5 10.5 14.1716 10.5 15C10.5 15.8284 11.1716 16.5 12 16.5Z")
            };
            _lockShacklePath = new Path
            {
                Data = Geometry.Parse("M8 8V6C8 3.79086 9.79086 2 12 2C14.2091 2 16 3.79086 16 6V8.75H14.5V6C14.5 4.61929 13.3807 3.5 12 3.5C10.6193 3.5 9.5 4.61929 9.5 6V8H8Z")
            };
            _shackleRotation = new RotateTransform
            {
                CenterX = 16,
                CenterY = 8,
                Angle = 0
            };
            _lockShacklePath.RenderTransform = _shackleRotation;

            lockCanvas.Children.Add(_lockBodyPath);
            lockCanvas.Children.Add(_lockDotPath);
            lockCanvas.Children.Add(_lockShacklePath);
            _lockSymbol.Child = lockCanvas;

            badgeInner.Children.Add(_iconText);
            badgeInner.Children.Add(_lockSymbol);
            _iconBadge.Child = badgeInner;
            Grid.SetColumn(_iconBadge, 0);
            _outerGrid.Children.Add(_iconBadge);

            _titleText = new TextBlock
            {
                FontFamily = cjkFont,
                FontSize = 12.5,
                FontWeight = FontWeights.Medium,
                MaxWidth = 180,
                TextTrimming = TextTrimming.None,
                TextWrapping = TextWrapping.NoWrap,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center
            };
            _titleMotion = new TranslateTransform(0, 0);
            _titleText.RenderTransform = _titleMotion;
            Grid.SetColumn(_titleText, 1);
            _outerGrid.Children.Add(_titleText);

            _surface.Child = _outerGrid;
            Content = _surface;
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            _hwnd = new WindowInteropHelper(this).Handle;
            ClearWindowClassBackgroundBrush(_hwnd);

            _hwndSource = HwndSource.FromHwnd(_hwnd);
            if (_hwndSource?.CompositionTarget != null)
            {
                _hwndSource.CompositionTarget.BackgroundColor = Colors.Transparent;
            }
            _hwndSource?.AddHook(WindowMessageHook);

            ApplyCurrentTheme(force: true);
        }

        protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
        {
            base.OnDpiChanged(oldDpi, newDpi);

            // Prevent WPF's default WM_DPICHANGED suggestedRect scaling from distorting our fixed DIP size
            // (e.g. turning 26 DIP into 43.3 DIP on 150%->250% or 15.6 DIP on 250%->150%).
            _currentDpiX = newDpi.DpiScaleX > 0 ? newDpi.DpiScaleX : 1.0;
            _currentDpiY = newDpi.DpiScaleY > 0 ? newDpi.DpiScaleY : 1.0;
            Width = _flyoutWidthDip;
            Height = _flyoutHeightDip;
            UpdateLayout();

            if (_hwnd != IntPtr.Zero && IsWindowVisible(_hwnd))
            {
                int wPx = Math.Max(1, (int)Math.Round(_flyoutWidthDip * _currentDpiX));
                int hPx = Math.Max(1, (int)Math.Round(_flyoutHeightDip * _currentDpiY));
                SetWindowPos(
                    _hwnd,
                    HwndTopMost,
                    0,
                    0,
                    wPx,
                    hPx,
                    0x0002 /* SWP_NOMOVE */ | SwpNoActivate | SwpNoOwnerZOrder);
            }

            Program.LogInfo("[StatusOSD] OnDpiChanged clamped size to " + _flyoutWidthDip + "x" + _flyoutHeightDip +
                            " DIP (" + oldDpi.DpiScaleX.ToString("0.00", CultureInfo.InvariantCulture) + "->" +
                            _currentDpiX.ToString("0.00", CultureInfo.InvariantCulture) + ")");
        }

        private IntPtr WindowMessageHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == WmMouseActivate)
            {
                handled = true;
                return new IntPtr(MaNoActivate);
            }

            if (msg == WmEraseBkgnd)
            {
                handled = true;
                return new IntPtr(1);
            }

            if (msg == WmDisplayChange ||
                msg == WmPowerBroadcast ||
                msg == WmDwmCompositionChanged)
            {
                long now = Program.MonotonicTickMs();
                bool isDisplayBurst = msg == WmDisplayChange &&
                                      (now - _lastDisplayChangeScheduleTick) >= 0 &&
                                      (now - _lastDisplayChangeScheduleTick) < 320;
                if (msg == WmDisplayChange)
                {
                    _lastDisplayChangeScheduleTick = now;
                }

                _lastAppliedDark = null;
                _lastAppliedAcrylic = null;
                _needsForceRestyle = true;
                if (!isDisplayBurst)
                {
                    Program.LogInfo("[StatusOSD] Display/DWM recovery scheduled: msg=" + FormatRecoveryMessageName(msg) + " (wParam=0x" + wParam.ToInt64().ToString("X", CultureInfo.InvariantCulture) + ", visible=" + IsCurrentlyVisible + ")");
                    TaskbarMicaSync.NotifySettingChange();
                }
                ScheduleDisplayRecovery(immediateRenderPass: !isDisplayBurst);
            }
            else if (msg == WmDpiChanged)
            {
                _lastAppliedDark = null;
                _lastAppliedAcrylic = null;
                if (_pendingFirstFrameReveal || IsCurrentlyVisible)
                {
                    // While cloaked for first-frame commit or actively visible, let WPF apply its native DPI
                    // scaling cleanly without redundantly re-applying DWM acrylic mid-frame.
                    Program.LogInfo("[StatusOSD] WM_DPICHANGED native DPI sync (wParam=0x" + wParam.ToInt64().ToString("X", CultureInfo.InvariantCulture) + ", cloaked=" + _pendingFirstFrameReveal + ", visible=" + IsCurrentlyVisible + ")");
                }
                else
                {
                    _needsForceRestyle = true;
                }
            }
            else if (msg == WmSettingChange ||
                     msg == WmThemeChanged ||
                     msg == WmDwmColorizationColorChanged)
            {
                TaskbarMicaSync.NotifySettingChange();
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (_hwnd != IntPtr.Zero)
                    {
                        ThemeService.RefreshThemeCache();
                        TaskbarMicaSync.RefreshIfNeeded();
                        ApplyCurrentTheme(force: false);
                        _caretBadgeWindow?.RefreshTheme();
                    }
                }), DispatcherPriority.Background);
            }

            return IntPtr.Zero;
        }

        private static string FormatRecoveryMessageName(int msg)
        {
            if (msg == WmDisplayChange) return "WM_DISPLAYCHANGE";
            if (msg == WmDpiChanged) return "WM_DPICHANGED";
            if (msg == WmPowerBroadcast) return "WM_POWERBROADCAST";
            if (msg == WmDwmCompositionChanged) return "WM_DWMCOMPOSITIONCHANGED";
            return "0x" + msg.ToString("X", CultureInfo.InvariantCulture);
        }

        private void ScheduleDisplayRecovery(bool immediateRenderPass = true)
        {
            _displayRecoveryStep = 0;
            _displayRecoveryTimer.Stop();
            _displayRecoveryTimer.Interval = TimeSpan.FromMilliseconds(DisplayRecoveryDelaysMs[0]);
            _displayRecoveryTimer.Start();

            if (immediateRenderPass)
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    RecoverFromDisplayOrDwmChange();
                }), DispatcherPriority.Render);
            }
        }

        private void OnDisplayRecoveryTimerTick(object sender, EventArgs e)
        {
            _displayRecoveryTimer.Stop();
            RecoverFromDisplayOrDwmChange();

            _displayRecoveryStep++;
            if (_displayRecoveryStep < DisplayRecoveryDelaysMs.Length)
            {
                int prevMs = DisplayRecoveryDelaysMs[_displayRecoveryStep - 1];
                int nextDeltaMs = Math.Max(40, DisplayRecoveryDelaysMs[_displayRecoveryStep] - prevMs);
                _displayRecoveryTimer.Interval = TimeSpan.FromMilliseconds(nextDeltaMs);
                _displayRecoveryTimer.Start();
            }
        }

        private void RecoverFromDisplayOrDwmChange()
        {
            if (_hwnd == IntPtr.Zero)
            {
                return;
            }

            ThemeService.RefreshThemeCache();
            TaskbarMicaSync.RefreshIfNeeded();
            _needsForceRestyle = false;
            ApplyCurrentTheme(force: true, forceResetAccent: true);

            if (IsCurrentlyVisible)
            {
                if (!_isCompactBadgeMode)
                {
                    RepositionIfStackedAboveVolume();
                }
                InvalidateVisual();
                UpdateLayout();
            }
        }

        protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
        {
            if (!_allowClose)
            {
                e.Cancel = true;
                return;
            }

            _hideTimer.Stop();
            _displayRecoveryTimer.Stop();
            CancelPendingFirstFrameReveal();
            StopMotionLoop();
            if (_hwndSource != null)
            {
                _hwndSource.RemoveHook(WindowMessageHook);
                _hwndSource = null;
            }
            base.OnClosing(e);
        }

        public void Prewarm()
        {
            if (_prewarmed)
            {
                return;
            }

            try
            {
                Left = -32000;
                Top = -32000;
                Show();
                UpdateLayout();
                if (_hwnd != IntPtr.Zero)
                {
                    ShowWindow(_hwnd, SwHide);
                }
                _caretBadgeWindow?.Prewarm();
                _prewarmed = true;
            }
            catch (Exception ex)
            {
                Program.LogError("StatusOsdWindow.Prewarm failed", ex);
            }
        }

        public void CloseOsd()
        {
            _allowClose = true;
            try
            {
                _caretBadgeWindow?.ForceClose();
            }
            catch
            {
            }
            try
            {
                Close();
            }
            catch
            {
            }
        }

        public void RefreshThemeIfNeeded()
        {
            if (_hwnd != IntPtr.Zero)
            {
                ApplyCurrentTheme();
            }
            _caretBadgeWindow?.RefreshTheme();
        }

        public void ShowCapsLock(bool isOn)
        {
            _isPassiveFocusBadge = false;
            Program.StopPassiveCaretFollow();
            bool zh = ThemeService.IsSystemChinese();
            string label = isOn
                ? (zh ? "大写锁定 · 开启" : "Caps Lock · On")
                : (zh ? "大写锁定 · 关闭" : "Caps Lock · Off");
            string refLabel = zh ? "大写锁定 · 开启" : "Caps Lock · Off";

            PresentMessage(
                visualMode: OsdVisualMode.CapsLock,
                badgeGlyph: string.Empty,
                title: label,
                isEnabled: isOn,
                fixedWidthReference: refLabel);
        }

        public void ShowInputMethod(InputMethodSnapshot snapshot)
        {
            if (snapshot == null)
            {
                return;
            }

            _isPassiveFocusBadge = false;
            Program.StopPassiveCaretFollow();
            bool zh = ThemeService.IsSystemChinese();
            ResolveInputMethodVisual(snapshot, zh, out string badgeGlyph, out string labelText, out bool isNativeActive);

            string fixedRef = zh ? "简体拼音" : "Chinese";

            PresentMessage(
                visualMode: OsdVisualMode.InputMethod,
                badgeGlyph: badgeGlyph,
                title: labelText,
                isEnabled: isNativeActive,
                fixedWidthReference: fixedRef);
        }

        /// <summary>
        /// Displays a compact macOS-style single-glyph square badge right beside an explicitly located text caret
        /// when the user clicks or switches focus into an editable field. Automatically fades out on typing.
        /// </summary>
        public void ShowFocusCaretBadge(InputMethodSnapshot snapshot, bool capsLockOn, ExactCaretAnchor anchor)
        {
            if (snapshot == null || IsActiveOsdVisible)
            {
                return;
            }

            EnsurePrewarmed();
            if (IsWideCurrentlyVisible)
            {
                CompleteHide();
            }

            bool isLock;
            string badgeGlyph;
            bool isEnabled;

            if (capsLockOn && AppSettings.Current.CapsLockFlyoutEnabled)
            {
                isLock = true;
                badgeGlyph = string.Empty;
                isEnabled = true;
            }
            else
            {
                isLock = false;
                ResolveInputMethodVisual(snapshot, ThemeService.IsSystemChinese(), out badgeGlyph, out _, out isEnabled);
            }

            _lastLockedFgHwnd = anchor.Hwnd;
            _lastLockedCaretVersion = OsdPlacementService.CaretInvalidationVersion;
            _lastLockedPositionMode = OsdPosition.FollowCursor;
            _lastLockedCaretRelativePos = AppSettings.Current.CaretRelativePos;
            _lastLockedWasCompact = true;

            _caretBadgeWindow.ShowBadge(
                isPassive: true,
                isLock: isLock,
                badgeGlyph: badgeGlyph,
                isEnabled: isEnabled,
                anchor: anchor,
                reuseLockedPlacement: false);
        }

        /// <summary>
        /// 在指定屏幕参考锚点旁实时预览当前所选的光标相对方位或中英配色效果。
        /// </summary>
        public void ShowCaretAnchorPreview(int anchorXPx, int anchorYPx, int anchorHeightPx, bool showEnglish = false)
        {
            EnsurePrewarmed();
            if (IsWideCurrentlyVisible)
            {
                CompleteHide();
            }

            _isPassiveFocusBadge = false;
            Program.StopPassiveCaretFollow();
            ExactCaretAnchor previewAnchor = new ExactCaretAnchor(
                IntPtr.Zero,
                anchorXPx,
                anchorYPx,
                anchorHeightPx > 0 ? anchorHeightPx : 22,
                "SettingsCaretAnchorPreview");

            string previewGlyph = "A";
            if (!showEnglish)
            {
                ThemeService.ResolveChineseSchemeVisual(out previewGlyph, out _, out _);
            }

            _caretBadgeWindow.ShowBadge(
                isPassive: false,
                isLock: false,
                badgeGlyph: previewGlyph,
                isEnabled: !showEnglish,
                anchor: previewAnchor,
                reuseLockedPlacement: false,
                durationOverrideMs: 1100.0);
        }

        /// <summary>
        /// Smoothly repositions an already-visible passive caret badge directly to the new text caret
        /// via native SetWindowPos without re-animating, flickering, or stealing focus.
        /// </summary>
        public void RepositionPassiveCaretBadge(ExactCaretAnchor anchor)
        {
            _caretBadgeWindow?.RepositionPassiveCaret(anchor);
        }

        /// <summary>
        /// Hides the passive focus badge with a crisp fast fade-out when the user leaves the editable input,
        /// scrolls, switches windows, drags/resizes, or minimizes the window (never touches active switch OSDs).
        /// </summary>
        public void HidePassiveFocusBadgeNow(string reason)
        {
            if (_caretBadgeWindow != null && _caretBadgeWindow.IsPassiveFocusBadgeVisible)
            {
                _caretBadgeWindow.HidePassiveNow(reason);
                return;
            }

            if (!_isPassiveFocusBadge || !IsWideCurrentlyVisible)
            {
                return;
            }

            Program.LogInfo("[StatusOSD] Passive badge hidden (reason=" + reason + ")");
            CompleteHide();
        }

        /// <summary>
        /// Dismisses the status OSD cleanly when the user starts typing:
        /// - Passive focus caret badge: immediately fades out (0ms floor).
        /// - Active switch OSD (compact caret badge or bottom-center full capsule): enforces minimum visibility floor.
        /// </summary>
        public void HandleUserTypingKeystroke()
        {
            if (_caretBadgeWindow != null && _caretBadgeWindow.IsCurrentlyVisible)
            {
                _caretBadgeWindow.HandleUserTypingKeystroke();
                return;
            }

            if (!IsWideCurrentlyVisible || _motionPhase == WindowMotionPhase.Exiting)
            {
                return;
            }

            long elapsedMs = Math.Max(0L, StopwatchTickMs() - _shownAtTickMs);
            long minFloorMs = _isPassiveFocusBadge
                ? PassiveTypingMinVisibleMs
                : (_isCompactBadgeMode ? ActiveCompactTypingMinVisibleMs : ActiveBannerTypingMinVisibleMs);

            if (elapsedMs >= minFloorMs)
            {
                Program.LogInfo("[StatusOSD] Typing dismiss (passive=" + _isPassiveFocusBadge + ", compact=" + _isCompactBadgeMode + ", elapsed=" + elapsedMs + "ms, floor=" + minFloorMs + "ms)");
                TriggerFastDismiss();
            }
            else
            {
                double remainMs = Math.Max(40.0, minFloorMs - elapsedMs);
                _hideTimer.Stop();
                _hideTimer.Interval = TimeSpan.FromMilliseconds(remainMs);
                _hideTimer.Start();
                Program.LogInfo("[StatusOSD] Typing short-arm hide in " + Math.Round(remainMs) + "ms (passive=" + _isPassiveFocusBadge + ", compact=" + _isCompactBadgeMode + ", elapsed=" + elapsedMs + "ms)");
            }
        }

        private void TriggerFastDismiss()
        {
            _hideTimer.Stop();
            if (_pendingFirstFrameReveal || _isCompactBadgeMode)
            {
                CompleteHide();
                return;
            }

            OsdAnimationStyle style = AppSettings.Current.StatusOsdAnimationStyle;
            if (style == OsdAnimationStyle.None)
            {
                CompleteHide();
                return;
            }

            const double fastExitMs = 55.0;
            PlayExitScaleAnimation(fastExitMs);
            StartWindowMotion(
                WindowMotionPhase.Exiting,
                _currentTopDip,
                _activePlacement.StartTop,
                fastExitMs,
                ensureShown: false);
        }

        private static void ResolveInputMethodVisual(
            InputMethodSnapshot snapshot,
            bool zh,
            out string badgeGlyph,
            out string labelText,
            out bool isNativeActive)
        {
            if (snapshot.LanguageFamily == InputLanguageFamily.Japanese)
            {
                if (snapshot.ConversionMode == InputConversionModeKind.Katakana)
                {
                    badgeGlyph = "ア";
                    labelText = zh ? "日语片假名" : "Katakana";
                    isNativeActive = true;
                }
                else if (snapshot.ConversionMode == InputConversionModeKind.Hiragana)
                {
                    badgeGlyph = "あ";
                    labelText = zh ? "日语平假名" : "Hiragana";
                    isNativeActive = true;
                }
                else
                {
                    badgeGlyph = "A";
                    labelText = "English";
                    isNativeActive = false;
                }
            }
            else if (snapshot.LanguageFamily == InputLanguageFamily.Chinese &&
                     snapshot.ConversionMode == InputConversionModeKind.ChineseMode)
            {
                ThemeService.ResolveChineseSchemeVisual(out badgeGlyph, out string zhLabel, out string enLabel);
                labelText = zh ? zhLabel : enLabel;
                isNativeActive = true;
            }
            else
            {
                badgeGlyph = "A";
                labelText = "English";
                isNativeActive = false;
            }
        }

        private void ApplyCompactLayoutMode(bool compact)
        {
            if (_isCompactBadgeMode == compact)
            {
                return;
            }

            _isCompactBadgeMode = compact;
            if (compact)
            {
                _surface.CornerRadius = new CornerRadius(6);
                _surface.Padding = new Thickness(3);
                _outerGrid.HorizontalAlignment = HorizontalAlignment.Center;
                _outerGrid.VerticalAlignment = VerticalAlignment.Center;
                if (_titleColumn != null) _titleColumn.Width = new GridLength(0);
                _iconBadge.Width = 20;
                _iconBadge.Height = 20;
                _iconBadge.CornerRadius = new CornerRadius(4.5);
                _iconBadge.Margin = new Thickness(0);
                _iconBadge.HorizontalAlignment = HorizontalAlignment.Center;
                _iconBadge.VerticalAlignment = VerticalAlignment.Center;
                _iconText.FontSize = 11.8;
                _lockSymbol.Width = 14.0;
                _lockSymbol.Height = 14.0;
                _titleText.Visibility = Visibility.Collapsed;
            }
            else
            {
                _surface.CornerRadius = new CornerRadius(5);
                _surface.Padding = new Thickness(5, 3, 7, 3);
                _outerGrid.HorizontalAlignment = HorizontalAlignment.Stretch;
                _outerGrid.VerticalAlignment = VerticalAlignment.Center;
                if (_titleColumn != null) _titleColumn.Width = new GridLength(1, GridUnitType.Star);
                _iconBadge.Width = 16;
                _iconBadge.Height = 16;
                _iconBadge.CornerRadius = new CornerRadius(3.2);
                _iconBadge.Margin = new Thickness(0, 0, 5, 0);
                _iconBadge.HorizontalAlignment = HorizontalAlignment.Left;
                _iconBadge.VerticalAlignment = VerticalAlignment.Center;
                _iconText.FontSize = 10.5;
                _lockSymbol.Width = 10.8;
                _lockSymbol.Height = 10.8;
                _titleText.Visibility = Visibility.Visible;
            }
        }

        private void UpdateCompactBadgeBounds()
        {
            double scale = Clamp(AppSettings.Current.OsdScalePercent / 100.0, 0.85, 1.45);
            if (_surfaceLayoutScale != null)
            {
                _surfaceLayoutScale.ScaleX = scale;
                _surfaceLayoutScale.ScaleY = scale;
            }

            double sizeDip = Math.Ceiling(CompactBadgeSizeDip * scale);
            _flyoutWidthDip = sizeDip;
            _flyoutHeightDip = sizeDip;
            Width = _flyoutWidthDip;
            Height = _flyoutHeightDip;
            UpdateLayout();
        }

        private void PresentMessage(
            OsdVisualMode visualMode,
            string badgeGlyph,
            string title,
            bool isEnabled,
            string fixedWidthReference)
        {
            EnsurePrewarmed();
            TaskbarMicaSync.RefreshIfNeeded();

            OsdAnimationStyle animStyle = AppSettings.Current.StatusOsdAnimationStyle;
            bool animate = animStyle != OsdAnimationStyle.None;
            bool wasVisible = IsCurrentlyVisible;
            _shownAtTickMs = StopwatchTickMs();

            IntPtr curFg = GetForegroundWindow();
            long curCaretVer = OsdPlacementService.CaretInvalidationVersion;
            OsdPosition posMode = AppSettings.Current.StatusOsdPosition;
            CaretRelativePosition relPosMode = AppSettings.Current.CaretRelativePos;

            bool reuseLockedPlacement =
                wasVisible &&
                posMode == OsdPosition.FollowCursor &&
                _lastLockedPositionMode == OsdPosition.FollowCursor &&
                relPosMode == _lastLockedCaretRelativePos &&
                curFg != IntPtr.Zero &&
                curFg == _lastLockedFgHwnd &&
                curCaretVer == _lastLockedCaretVersion;

            bool useCompactCaretBadge = false;
            ExactCaretAnchor resolvedCaret = default;
            if (reuseLockedPlacement)
            {
                useCompactCaretBadge = _lastLockedWasCompact;
            }
            else if (posMode == OsdPosition.FollowCursor &&
                     OsdPlacementService.TryResolveExactCaretForActiveOsd(out resolvedCaret))
            {
                useCompactCaretBadge = true;
                Program.RecordActiveOsdAnchor(curFg, resolvedCaret);
            }

            if (useCompactCaretBadge)
            {
                if (IsWideCurrentlyVisible)
                {
                    CompleteHide();
                }

                if (!reuseLockedPlacement)
                {
                    _lastLockedFgHwnd = curFg;
                    _lastLockedCaretVersion = curCaretVer;
                    _lastLockedPositionMode = posMode;
                    _lastLockedCaretRelativePos = relPosMode;
                    _lastLockedWasCompact = true;
                }

                Program.LogInfo("[StatusOSD] Present mode=" + visualMode +
                                " compact=True (CaretBadgeWindow) locked=" + reuseLockedPlacement);

                _caretBadgeWindow.ShowBadge(
                    isPassive: false,
                    isLock: visualMode == OsdVisualMode.CapsLock,
                    badgeGlyph: badgeGlyph,
                    isEnabled: isEnabled,
                    anchor: resolvedCaret,
                    reuseLockedPlacement: reuseLockedPlacement);
                return;
            }

            _caretBadgeWindow?.HideImmediate();
            bool wasWideVisible = IsWideCurrentlyVisible;
            ApplyCompactLayoutMode(false);

            _iconText.Text = badgeGlyph;
            bool isLock = visualMode == OsdVisualMode.CapsLock;
            _lockSymbol.Visibility = isLock ? Visibility.Visible : Visibility.Collapsed;
            _iconText.Visibility = isLock ? Visibility.Collapsed : Visibility.Visible;
            if (!isLock)
            {
                CenterCapsuleGlyphByInkBounds(badgeGlyph);
            }

            if (_needsForceRestyle)
            {
                Program.LogInfo("[StatusOSD] Applying forced DWM acrylic reset on show (pending display/DWM restyle).");
            }
            bool forceStyle = !wasWideVisible || _needsForceRestyle;
            _needsForceRestyle = false;
            ApplyCurrentTheme(force: forceStyle, forceResetAccent: forceStyle);

            AnimateState(visualMode, isEnabled, badgeGlyph, animStyle, animate && wasWideVisible);
            _titleText.Text = title;
            AnimateLabels(visualMode, title, animStyle, animate && wasWideVisible);

            _lastVisualMode = visualMode;
            _lastStateEnabled = isEnabled;
            _lastBadgeGlyph = badgeGlyph;
            _lastTitleText = title;
            _lastDetailText = string.Empty;

            ApplyBadgeColors(isEnabled);
            if (useCompactCaretBadge)
            {
                UpdateCompactBadgeBounds();
            }
            else
            {
                UpdateFlyoutWidth(title, fixedWidthReference);
            }

            OsdPlacement placement;
            if (reuseLockedPlacement)
            {
                // Lock position in-place when toggling Shift repeatedly without moving the caret
                placement = _activePlacement;
            }
            else if (useCompactCaretBadge)
            {
                placement = OsdPlacementService.CalculateAtExactCaret(
                    _flyoutWidthDip,
                    _flyoutHeightDip,
                    resolvedCaret);
                _lastLockedFgHwnd = curFg;
                _lastLockedCaretVersion = curCaretVer;
                _lastLockedPositionMode = posMode;
                _lastLockedCaretRelativePos = relPosMode;
                _lastLockedWasCompact = true;
            }
            else
            {
                Rect? stackAboveVolume = null;
                OsdPosition fallbackMode = posMode == OsdPosition.FollowCursor ? OsdPosition.SameAsVolume : posMode;
                if (fallbackMode == OsdPosition.SameAsVolume &&
                    Program.TryGetVisibleVolumeOsdDipBounds(out Rect volBounds))
                {
                    stackAboveVolume = volBounds;
                }

                placement = OsdPlacementService.Calculate(
                    this,
                    _flyoutWidthDip,
                    _flyoutHeightDip,
                    fallbackMode,
                    stackAboveVolume);
                _lastLockedFgHwnd = curFg;
                _lastLockedCaretVersion = curCaretVer;
                _lastLockedPositionMode = posMode;
                _lastLockedCaretRelativePos = relPosMode;
                _lastLockedWasCompact = false;
            }

            Program.LogInfo("[StatusOSD] Present mode=" + visualMode +
                            " compact=" + useCompactCaretBadge +
                            " locked=" + reuseLockedPlacement +
                            " pos=(" + placement.Left + "," + placement.FinalTop + ") size=" + _flyoutWidthDip + "x" + _flyoutHeightDip);

            PresentOsdWindow(placement, animate, animStyle);
        }

        private void EnsurePrewarmed()
        {
            if (!_prewarmed || _hwnd == IntPtr.Zero)
            {
                Prewarm();
            }
        }

        private Color _lastAppliedAccent;
        private long _lastMicaSignature = -1;

        private void ApplyCurrentTheme(bool force = false, bool forceResetAccent = false)
        {
            bool isDark = ThemeService.IsSystemDarkTheme();
            bool isLight = !isDark;
            bool enableAcrylic = NativeWindowStyler.ShouldUseAcrylicForDisplay(forceRefresh: force || forceResetAccent);
            Color accentColor = ThemeService.GetAccentColor();
            long micaSignature = TaskbarMicaSync.Signature;

            if (!force &&
                !forceResetAccent &&
                _lastMicaSignature == micaSignature &&
                _lastAppliedAccent == accentColor &&
                _lastAppliedDark.HasValue && _lastAppliedDark.Value == isDark &&
                _lastAppliedAcrylic.HasValue && _lastAppliedAcrylic.Value == enableAcrylic)
            {
                return;
            }

            _lastAppliedAccent = accentColor;

            Color textColor = isLight ? Color.FromArgb(0xF5, 0x14, 0x14, 0x16) : Color.FromArgb(0xFA, 0xFF, 0xFF, 0xFF);
            Color dimmedTextColor = isLight ? Color.FromArgb(0xB8, 0x14, 0x14, 0x16) : Color.FromArgb(0xC8, 0xFF, 0xFF, 0xFF);
            Color badgeFillColor = accentColor;
            Color badgeGlyphContrast = TaskbarMicaSync.IsColorLight(badgeFillColor)
                ? Color.FromRgb(0x14, 0x14, 0x16)
                : Color.FromRgb(0xFF, 0xFF, 0xFF);

            _activeForegroundBrush = CreateFrozenBrush(textColor);
            _dimmedForegroundBrush = CreateFrozenBrush(dimmedTextColor);
            _activeAccentBrush = CreateFrozenBrush(badgeFillColor);
            _neutralBadgeBgBrush = CreateFrozenBrush(badgeFillColor);
            _dimmedBadgeBgBrush = CreateFrozenBrush(isLight
                ? Color.FromArgb(0x22, 0x14, 0x14, 0x16)
                : Color.FromArgb(0x2E, 0xFF, 0xFF, 0xFF));
            _activeBadgeFgBrush = CreateFrozenBrush(badgeGlyphContrast);

            Foreground = _activeForegroundBrush;
            _titleText.Foreground = _activeForegroundBrush;

            bool currentEnabled = _lastStateEnabled ?? true;
            ApplyBadgeColors(currentEnabled);

            if (enableAcrylic)
            {
                Background = Brushes.Transparent;
                _surface.Background = Brushes.Transparent;
                // Win11 DWM rounded corner already draws a crisp 1px native rim; keep WPF BorderThickness=0 to avoid double borders
                _surface.BorderThickness = new Thickness(0);
            }
            else
            {
                Color rawSurface = ThemeService.GetOsdSurfaceColor(
                    isDark, isLight ? Color.FromRgb(0xFF, 0xFF, 0xFF) : Color.FromRgb(0x24, 0x25, 0x29));
                SolidColorBrush solidSurface = CreateFrozenBrush(Color.FromRgb(rawSurface.R, rawSurface.G, rawSurface.B));
                Background = solidSurface;
                _surface.Background = solidSurface;
                _surface.BorderThickness = new Thickness(1);
                _surface.BorderBrush = CreateFrozenBrush(isLight
                    ? Color.FromArgb(0x24, 0, 0, 0)
                    : Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF));
            }

            if (_hwnd != IntPtr.Zero &&
                (force ||
                 forceResetAccent ||
                 _lastMicaSignature != micaSignature ||
                 !_lastAppliedDark.HasValue || _lastAppliedDark.Value != isDark ||
                 !_lastAppliedAcrylic.HasValue || _lastAppliedAcrylic.Value != enableAcrylic))
            {
                _lastAppliedDark = isDark;
                _lastAppliedAcrylic = enableAcrylic;
                _lastMicaSignature = micaSignature;
                NativeWindowStyler.ApplyOsdWindowStyle(
                    _hwnd,
                    isDark,
                    enableAcrylic,
                    clickThrough: false,
                    forceResetAccent: forceResetAccent);
            }
        }

        private void CenterCapsuleGlyphByInkBounds(string glyph)
        {
            if (_iconText == null || _iconTextCenterOffset == null)
            {
                return;
            }

            if (string.IsNullOrEmpty(glyph) || _iconTypeface == null)
            {
                _iconTextCenterOffset.X = 0.0;
                _iconTextCenterOffset.Y = 0.0;
                return;
            }

            int dpiBucket = (int)Math.Round(Math.Max(1.0, _currentDpiX) * 100.0);
            string cacheKey = glyph + "|" + _iconText.FontSize.ToString("0.0", CultureInfo.InvariantCulture) + "|" + dpiBucket;
            if (!_glyphInkCenterOffsetCache.TryGetValue(cacheKey, out Point offset))
            {
                offset = new Point(0.0, 0.0);
                try
                {
                    FormattedText ft = new FormattedText(
                        glyph,
                        CultureInfo.CurrentUICulture,
                        FlowDirection.LeftToRight,
                        _iconTypeface,
                        _iconText.FontSize,
                        Brushes.Black,
                        Math.Max(1.0, _currentDpiX));

                    Geometry geo = ft.BuildGeometry(new Point(0.0, 0.0));
                    if (geo != null && !geo.IsEmpty())
                    {
                        Rect ink = geo.Bounds;
                        if (!ink.IsEmpty && ink.Width > 0.5 && ink.Height > 0.5)
                        {
                            double shiftX = (ft.Width * 0.5) - (ink.X + (ink.Width * 0.5));
                            double shiftY = (ft.Height * 0.5) - (ink.Y + (ink.Height * 0.5));
                            if (Math.Abs(shiftX) < 5.0 && Math.Abs(shiftY) < 5.0)
                            {
                                offset = new Point(shiftX, shiftY);
                            }
                        }
                    }
                }
                catch
                {
                }

                if (_glyphInkCenterOffsetCache.Count > 48)
                {
                    _glyphInkCenterOffsetCache.Clear();
                }
                _glyphInkCenterOffsetCache[cacheKey] = offset;
            }

            _iconTextCenterOffset.X = offset.X;
            _iconTextCenterOffset.Y = offset.Y;
        }

        private void ApplyBadgeColors(bool isEnabled)
        {
            // 大写锁定与中/英输入法彻底统一为同一套圆角底块 + 高对比反白前景设计语言
            bool isLock = _lastVisualMode == OsdVisualMode.CapsLock;
            if (isLock)
            {
                _iconBadge.Background = isEnabled ? (_activeAccentBrush ?? _neutralBadgeBgBrush) : (_dimmedBadgeBgBrush ?? Brushes.Transparent);
                _iconBadge.BorderThickness = new Thickness(0);
                SolidColorBrush lockBrush = isEnabled ? (_activeBadgeFgBrush ?? _activeForegroundBrush) : _activeForegroundBrush;
                _lockBodyPath.Fill = lockBrush;
                _lockDotPath.Fill = lockBrush;
                _lockShacklePath.Fill = lockBrush;
            }
            else
            {
                bool useAccent = isEnabled || AppSettings.Current.BadgeColorMode == ImeBadgeColorMode.UnifiedAccent;
                _iconBadge.Background = useAccent ? _activeAccentBrush : _dimmedBadgeBgBrush;
                _iconBadge.BorderThickness = new Thickness(0);
                _iconText.Foreground = useAccent ? _activeBadgeFgBrush : _activeForegroundBrush;
            }
        }

        private void AnimateLabels(OsdVisualMode visualMode, string title, OsdAnimationStyle style, bool animate)
        {
            _titleMotion.BeginAnimation(TranslateTransform.XProperty, null);
            _titleMotion.BeginAnimation(TranslateTransform.YProperty, null);
            _titleText.BeginAnimation(UIElement.OpacityProperty, null);
            _titleMotion.X = 0.0;
            _titleMotion.Y = 0.0;
            _titleText.Opacity = 1.0;

            if (!animate || style == OsdAnimationStyle.None)
            {
                return;
            }

            bool changed = _lastVisualMode != visualMode ||
                           !string.Equals(_lastTitleText, title, StringComparison.Ordinal);
            if (!changed)
            {
                return;
            }

            switch (style)
            {
                case OsdAnimationStyle.SpringPop:
                    {
                        _titleMotion.BeginAnimation(
                            TranslateTransform.XProperty,
                            new DoubleAnimation(-2.2, 0.0, TimeSpan.FromMilliseconds(130))
                            {
                                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                            });
                        _titleText.BeginAnimation(
                            UIElement.OpacityProperty,
                            new DoubleAnimation(0.32, 1.0, TimeSpan.FromMilliseconds(110))
                            {
                                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                            });
                        break;
                    }

                case OsdAnimationStyle.SmoothFade:
                    {
                        _titleText.BeginAnimation(
                            UIElement.OpacityProperty,
                            new DoubleAnimation(0.22, 1.0, TimeSpan.FromMilliseconds(120))
                            {
                                EasingFunction = new SineEase { EasingMode = EasingMode.EaseOut }
                            });
                        break;
                    }

                case OsdAnimationStyle.CrispSlide:
                    {
                        _titleMotion.BeginAnimation(
                            TranslateTransform.XProperty,
                            new DoubleAnimation(-4.5, 0.0, TimeSpan.FromMilliseconds(100))
                            {
                                EasingFunction = new QuarticEase { EasingMode = EasingMode.EaseOut }
                            });
                        _titleText.BeginAnimation(
                            UIElement.OpacityProperty,
                            new DoubleAnimation(0.25, 1.0, TimeSpan.FromMilliseconds(80)));
                        break;
                    }

                case OsdAnimationStyle.PulseMorph:
                    {
                        _titleText.BeginAnimation(
                            UIElement.OpacityProperty,
                            new DoubleAnimation(0.35, 1.0, TimeSpan.FromMilliseconds(115))
                            {
                                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                            });
                        break;
                    }
            }
        }

        private void AnimateState(
            OsdVisualMode visualMode,
            bool isEnabled,
            string badgeGlyph,
            OsdAnimationStyle style,
            bool animate)
        {
            ApplyBadgeColors(isEnabled);

            bool stateUnchanged = _lastVisualMode == visualMode &&
                                  _lastStateEnabled == isEnabled &&
                                  string.Equals(_lastBadgeGlyph, badgeGlyph, StringComparison.Ordinal);

            if (!animate || style == OsdAnimationStyle.None || stateUnchanged)
            {
                ResetStateAnimations();
                SetStateBaseValues(visualMode, isEnabled);
                return;
            }

            bool newVisual = _lastVisualMode != visualMode || !_lastStateEnabled.HasValue;
            if (newVisual)
            {
                ResetStateAnimations();
                SetStateBaseValues(visualMode, !isEnabled);
            }

            _contentScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            _contentScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            _contentScale.ScaleX = 1.0;
            _contentScale.ScaleY = 1.0;

            if (style == OsdAnimationStyle.PulseMorph)
            {
                DoubleAnimationUsingKeyFrames pulseX = new DoubleAnimationUsingKeyFrames
                {
                    Duration = TimeSpan.FromMilliseconds(155)
                };
                pulseX.KeyFrames.Add(new EasingDoubleKeyFrame(1.0, KeyTime.FromPercent(0.0)));
                pulseX.KeyFrames.Add(new EasingDoubleKeyFrame(1.045, KeyTime.FromPercent(0.28), new SineEase { EasingMode = EasingMode.EaseOut }));
                pulseX.KeyFrames.Add(new EasingDoubleKeyFrame(1.0, KeyTime.FromPercent(1.0), new SineEase { EasingMode = EasingMode.EaseInOut }));

                DoubleAnimationUsingKeyFrames pulseY = new DoubleAnimationUsingKeyFrames
                {
                    Duration = TimeSpan.FromMilliseconds(155)
                };
                pulseY.KeyFrames.Add(new EasingDoubleKeyFrame(1.0, KeyTime.FromPercent(0.0)));
                pulseY.KeyFrames.Add(new EasingDoubleKeyFrame(1.035, KeyTime.FromPercent(0.28), new SineEase { EasingMode = EasingMode.EaseOut }));
                pulseY.KeyFrames.Add(new EasingDoubleKeyFrame(1.0, KeyTime.FromPercent(1.0), new SineEase { EasingMode = EasingMode.EaseInOut }));

                _contentScale.BeginAnimation(ScaleTransform.ScaleXProperty, pulseX, HandoffBehavior.SnapshotAndReplace);
                _contentScale.BeginAnimation(ScaleTransform.ScaleYProperty, pulseY, HandoffBehavior.SnapshotAndReplace);
            }

            if (visualMode == OsdVisualMode.CapsLock)
            {
                IEasingFunction shackleEase = style == OsdAnimationStyle.SpringPop || style == OsdAnimationStyle.PulseMorph
                    ? (IEasingFunction)new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.30 }
                    : new CubicEase { EasingMode = EasingMode.EaseOut };

                _shackleRotation.BeginAnimation(
                    RotateTransform.AngleProperty,
                    new DoubleAnimation
                    {
                        To = isEnabled ? 0.0 : 25.0,
                        Duration = TimeSpan.FromMilliseconds(145),
                        EasingFunction = shackleEase
                    },
                    HandoffBehavior.SnapshotAndReplace);

                _shackleBounce.BeginAnimation(
                    TranslateTransform.YProperty,
                    new DoubleAnimation(-1.0, 0.0, TimeSpan.FromMilliseconds(135))
                    {
                        EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                    },
                    HandoffBehavior.SnapshotAndReplace);
                return;
            }

            _genericIconBounce.BeginAnimation(TranslateTransform.XProperty, null);
            _genericIconBounce.BeginAnimation(TranslateTransform.YProperty, null);
            _genericIconBounce.X = 0.0;
            _genericIconBounce.Y = 0.0;
            _iconBadge.BeginAnimation(UIElement.OpacityProperty, null);
            _iconBadge.Opacity = 1.0;

            switch (style)
            {
                case OsdAnimationStyle.SpringPop:
                    {
                        BackEase springEase = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.42 };
                        TimeSpan dur = TimeSpan.FromMilliseconds(145);
                        _genericIconScale.BeginAnimation(
                            ScaleTransform.ScaleXProperty,
                            new DoubleAnimation(0.84, 1.0, dur) { EasingFunction = springEase },
                            HandoffBehavior.SnapshotAndReplace);
                        _genericIconScale.BeginAnimation(
                            ScaleTransform.ScaleYProperty,
                            new DoubleAnimation(0.84, 1.0, dur) { EasingFunction = springEase },
                            HandoffBehavior.SnapshotAndReplace);
                        break;
                    }

                case OsdAnimationStyle.SmoothFade:
                    {
                        SineEase sineOut = new SineEase { EasingMode = EasingMode.EaseOut };
                        TimeSpan dur = TimeSpan.FromMilliseconds(120);
                        _genericIconScale.BeginAnimation(
                            ScaleTransform.ScaleXProperty,
                            new DoubleAnimation(0.94, 1.0, dur) { EasingFunction = sineOut },
                            HandoffBehavior.SnapshotAndReplace);
                        _genericIconScale.BeginAnimation(
                            ScaleTransform.ScaleYProperty,
                            new DoubleAnimation(0.94, 1.0, dur) { EasingFunction = sineOut },
                            HandoffBehavior.SnapshotAndReplace);
                        _iconBadge.BeginAnimation(
                            UIElement.OpacityProperty,
                            new DoubleAnimation(0.45, 1.0, dur) { EasingFunction = sineOut },
                            HandoffBehavior.SnapshotAndReplace);
                        break;
                    }

                case OsdAnimationStyle.CrispSlide:
                    {
                        QuarticEase quartOut = new QuarticEase { EasingMode = EasingMode.EaseOut };
                        TimeSpan dur = TimeSpan.FromMilliseconds(95);
                        _genericIconScale.BeginAnimation(
                            ScaleTransform.ScaleXProperty,
                            new DoubleAnimation(0.86, 1.0, dur) { EasingFunction = quartOut },
                            HandoffBehavior.SnapshotAndReplace);
                        _genericIconScale.BeginAnimation(
                            ScaleTransform.ScaleYProperty,
                            new DoubleAnimation(0.92, 1.0, dur) { EasingFunction = quartOut },
                            HandoffBehavior.SnapshotAndReplace);
                        _genericIconBounce.BeginAnimation(
                            TranslateTransform.XProperty,
                            new DoubleAnimation(-1.5, 0.0, dur) { EasingFunction = quartOut },
                            HandoffBehavior.SnapshotAndReplace);
                        break;
                    }

                case OsdAnimationStyle.PulseMorph:
                    {
                        BackEase pulseEase = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.52 };
                        TimeSpan dur = TimeSpan.FromMilliseconds(155);
                        _genericIconScale.BeginAnimation(
                            ScaleTransform.ScaleXProperty,
                            new DoubleAnimation(0.80, 1.0, dur) { EasingFunction = pulseEase },
                            HandoffBehavior.SnapshotAndReplace);
                        _genericIconScale.BeginAnimation(
                            ScaleTransform.ScaleYProperty,
                            new DoubleAnimation(0.80, 1.0, dur) { EasingFunction = pulseEase },
                            HandoffBehavior.SnapshotAndReplace);
                        break;
                    }
            }
        }

        private void SetStateBaseValues(OsdVisualMode visualMode, bool isEnabled)
        {
            ApplyBadgeColors(isEnabled);
            if (visualMode == OsdVisualMode.CapsLock)
            {
                _shackleRotation.Angle = isEnabled ? 0.0 : 25.0;
                _shackleBounce.Y = 0.0;
            }
            else
            {
                _genericIconScale.ScaleX = 1.0;
                _genericIconScale.ScaleY = 1.0;
                _genericIconBounce.X = 0.0;
                _genericIconBounce.Y = 0.0;
                _iconBadge.Opacity = 1.0;
            }
        }

        private void ResetStateAnimations()
        {
            _shackleRotation.BeginAnimation(RotateTransform.AngleProperty, null);
            _shackleBounce.BeginAnimation(TranslateTransform.YProperty, null);
            _genericIconScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            _genericIconScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            _genericIconBounce.BeginAnimation(TranslateTransform.XProperty, null);
            _genericIconBounce.BeginAnimation(TranslateTransform.YProperty, null);
            _iconBadge.BeginAnimation(UIElement.OpacityProperty, null);
            _contentScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            _contentScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);

            _shackleRotation.Angle = 0.0;
            _shackleBounce.Y = 0.0;
            _genericIconScale.ScaleX = 1.0;
            _genericIconScale.ScaleY = 1.0;
            _genericIconBounce.X = 0.0;
            _genericIconBounce.Y = 0.0;
            _iconBadge.Opacity = 1.0;
            _contentScale.ScaleX = 1.0;
            _contentScale.ScaleY = 1.0;
        }

        private void UpdateFlyoutWidth(string title, string fixedWidthReference)
        {
            DpiScale dpi = VisualTreeHelper.GetDpi(this);
            double pixelsPerDip = dpi.PixelsPerDip > 0 ? dpi.PixelsPerDip : 1.0;

            double scale = Clamp(AppSettings.Current.OsdScalePercent / 100.0, 0.80, 2.20);
            if (_surfaceLayoutScale != null)
            {
                _surfaceLayoutScale.ScaleX = scale;
                _surfaceLayoutScale.ScaleY = scale;
            }

            double titleWidth = MeasureTextWidth(_titleText, title, pixelsPerDip * scale);
            if (!string.IsNullOrEmpty(fixedWidthReference))
            {
                titleWidth = Math.Max(titleWidth, MeasureTextWidth(_titleText, fixedWidthReference, pixelsPerDip * scale));
            }

            double unscaledWidthDip = Clamp(
                Math.Ceiling(HorizontalChromeDip + titleWidth + 3.0),
                MinimumFlyoutWidthDip,
                MaximumFlyoutWidthDip);

            _flyoutWidthDip = Math.Ceiling(unscaledWidthDip * scale);
            _flyoutHeightDip = Math.Ceiling(WindowHeightDip * scale);
            Width = _flyoutWidthDip;
            Height = _flyoutHeightDip;
            UpdateLayout();
        }

        private static double MeasureTextWidth(TextBlock textBlock, string text, double pixelsPerDip)
        {
            if (string.IsNullOrEmpty(text))
            {
                return 0.0;
            }

            Typeface typeface = new Typeface(
                textBlock.FontFamily,
                textBlock.FontStyle,
                textBlock.FontWeight,
                textBlock.FontStretch);
            FormattedText formattedText = new FormattedText(
                text,
                CultureInfo.CurrentUICulture,
                textBlock.FlowDirection,
                typeface,
                textBlock.FontSize,
                Brushes.Black,
                pixelsPerDip);

            TextBlock probe = new TextBlock
            {
                Text = text,
                FontFamily = textBlock.FontFamily,
                FontStyle = textBlock.FontStyle,
                FontWeight = textBlock.FontWeight,
                FontStretch = textBlock.FontStretch,
                FontSize = textBlock.FontSize,
                FlowDirection = textBlock.FlowDirection
            };
            probe.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));

            return Math.Max(formattedText.WidthIncludingTrailingWhitespace, probe.DesiredSize.Width);
        }

        private static double Clamp(double value, double min, double max)
        {
            if (value < min) return min;
            if (value > max) return max;
            return value;
        }

        private static SolidColorBrush CreateFrozenBrush(Color color)
        {
            SolidColorBrush b = new SolidColorBrush(color);
            b.Freeze();
            return b;
        }

        private void PresentOsdWindow(OsdPlacement placement, bool animate, OsdAnimationStyle style, double? durationOverrideMs = null)
        {
            bool dpiChangedWhileVisible = IsCurrentlyVisible &&
                                          (Math.Abs(_currentDpiX - placement.DpiScaleX) > 0.01 ||
                                           Math.Abs(_currentDpiY - placement.DpiScaleY) > 0.01);

            _activePlacement = placement;

            _currentDpiX = _activePlacement.DpiScaleX;
            _currentDpiY = _activePlacement.DpiScaleY;
            _currentLeftDip = _activePlacement.Left;

            _hideTimer.Stop();
            double visibleMs = durationOverrideMs ?? Clamp(AppSettings.Current.OsdDisplayDurationMs, 800, 4000);
            _hideTimer.Interval = TimeSpan.FromMilliseconds(visibleMs);

            _outerGrid.BeginAnimation(UIElement.OpacityProperty, null);
            _outerGrid.Opacity = 1.0;

            double enterMs = EnterDurationMs;
            double startTop = _activePlacement.StartTop;
            switch (style)
            {
                case OsdAnimationStyle.SpringPop:
                    enterMs = 130.0;
                    break;
                case OsdAnimationStyle.SmoothFade:
                    enterMs = 115.0;
                    startTop = _activePlacement.FinalTop + ((_activePlacement.StartTop - _activePlacement.FinalTop) * 0.35);
                    break;
                case OsdAnimationStyle.CrispSlide:
                    enterMs = 95.0;
                    break;
                case OsdAnimationStyle.PulseMorph:
                    enterMs = 145.0;
                    break;
            }

            if (_pendingFirstFrameReveal)
            {
                _pendingRevealAnimate = animate && style != OsdAnimationStyle.None;
                _pendingRevealStyle = style;
                _pendingRevealEnterMs = enterMs;
                _pendingRevealStartTop = startTop;
                UpdateLayout();
            }
            else if (_motionPhase == WindowMotionPhase.Hidden || dpiChangedWhileVisible)
            {
                // Cross-monitor DPI jumps while visible MUST also re-run the DWMWA_CLOAK reveal so
                // WPF completes OnDpiChanged & re-rasterizes at the new monitor's DPI before uncloaking.
                StopMotionLoop();
                BeginOffscreenFirstFrameReveal(animate && style != OsdAnimationStyle.None, style, enterMs, startTop);
            }
            else if (_motionPhase == WindowMotionPhase.Exiting)
            {
                if (animate && style != OsdAnimationStyle.None)
                {
                    PlayEntranceContentAnimation(style, enterMs);
                    StartWindowMotion(
                        WindowMotionPhase.Entering,
                        _currentTopDip,
                        _activePlacement.FinalTop,
                        enterMs,
                        ensureShown: true);
                }
                else
                {
                    StopMotionLoop();
                    ApplyWindowBounds(_currentLeftDip, _activePlacement.FinalTop, ensureShown: true);
                    _motionPhase = WindowMotionPhase.Visible;
                }
            }
            else
            {
                _motionToTopDip = _activePlacement.FinalTop;
                if (_motionPhase == WindowMotionPhase.Visible)
                {
                    ApplyWindowBounds(_currentLeftDip, _activePlacement.FinalTop, ensureShown: false);
                }
            }

            _hideTimer.Start();
        }

        private void BeginOffscreenFirstFrameReveal(bool animate, OsdAnimationStyle style, double enterMs, double startTop)
        {
            CancelPendingFirstFrameReveal();
            _pendingFirstFrameReveal = true;
            _pendingRevealAnimate = animate;
            _pendingRevealStyle = style;
            _pendingRevealEnterMs = enterMs;
            _pendingRevealStartTop = startTop;
            int seq = ++_revealSeq;
            _revealRequestedAtTick = StopwatchTickMs();

            if (_hwnd != IntPtr.Zero)
            {
                // Native DWMWA_CLOAK pattern: place the window DIRECTLY at its target monitor coordinates while cloaked,
                // so Per-Monitor DPI (WM_DPICHANGED -> OnDpiChanged) switches and WPF lays out at the exact destination DPI BEFORE revealing!
                double revealTopDip = _isCompactBadgeMode ? _activePlacement.FinalTop : startTop;
                int xPx = (int)Math.Round(_currentLeftDip * _currentDpiX);
                int yPx = (int)Math.Round(revealTopDip * _currentDpiY);
                int wPx = Math.Max(1, (int)Math.Round(_flyoutWidthDip * _currentDpiX));
                int hPx = Math.Max(1, (int)Math.Round(_flyoutHeightDip * _currentDpiY));

                SetDwmCloaked(_hwnd, true);
                if (!IsWindowVisible(_hwnd))
                {
                    ShowWindow(_hwnd, SwShowNoActivate);
                }
                // First move to target monitor (triggers WM_DPICHANGED -> OnDpiChanged while cloaked),
                // then assert exact logical DIP size and physical pixels at the destination DPI!
                SetWindowPos(_hwnd, HwndTopMost, xPx, yPx, wPx, hPx, SwpNoActivate | SwpNoOwnerZOrder);
                Width = _flyoutWidthDip;
                Height = _flyoutHeightDip;
                SetWindowPos(_hwnd, HwndTopMost, xPx, yPx, wPx, hPx, SwpNoActivate | SwpNoOwnerZOrder);
                ApplyCurrentTheme(force: true, forceResetAccent: true);
                InvalidateVisual();
                UpdateLayout();
            }

            int framesSeen = 0;
            _revealRenderHandler = (s, e) =>
            {
                framesSeen++;
                if (framesSeen < 2)
                {
                    return;
                }
                CommitFirstFrameReveal(seq);
            };
            CompositionTarget.Rendering += _revealRenderHandler;

            DispatcherTimer fallback = new DispatcherTimer(DispatcherPriority.Render)
            {
                Interval = TimeSpan.FromMilliseconds(32)
            };
            fallback.Tick += (s, e) =>
            {
                fallback.Stop();
                CommitFirstFrameReveal(seq);
            };
            fallback.Start();
        }

        private void CommitFirstFrameReveal(int seq)
        {
            if (!_pendingFirstFrameReveal || seq != _revealSeq)
            {
                return;
            }

            CancelPendingFirstFrameReveal();
            long elapsedMs = Math.Max(0, StopwatchTickMs() - _revealRequestedAtTick);
            Program.LogInfo("[StatusOSD] FirstFrameReveal ready in " + elapsedMs + "ms (compact=" + _isCompactBadgeMode + ", passive=" + _isPassiveFocusBadge + ", dpi=" + _currentDpiX.ToString("0.00", CultureInfo.InvariantCulture) + ")");

            // Ensure logical size matches target DPI cleanly after any WM_DPICHANGED during the cloaked stage
            Width = _flyoutWidthDip;
            Height = _flyoutHeightDip;
            UpdateLayout();
            try
            {
                DwmFlush();
            }
            catch
            {
            }

            if (!_pendingRevealAnimate || _isCompactBadgeMode)
            {
                StopMotionLoop();
                _motionPhase = WindowMotionPhase.Visible;
                ApplyWindowBounds(_currentLeftDip, _activePlacement.FinalTop, ensureShown: false);
                SetDwmCloaked(_hwnd, false);
                if (_pendingRevealAnimate && _isCompactBadgeMode)
                {
                    PlayCompactBadgeSettleAnimation();
                }
            }
            else
            {
                PlayEntranceContentAnimation(_pendingRevealStyle, _pendingRevealEnterMs);
                StartWindowMotion(
                    WindowMotionPhase.Entering,
                    _pendingRevealStartTop,
                    _activePlacement.FinalTop,
                    _pendingRevealEnterMs,
                    ensureShown: false);
                SetDwmCloaked(_hwnd, false);
            }
        }

        private void PlayCompactBadgeSettleAnimation()
        {
            _outerGrid.BeginAnimation(UIElement.OpacityProperty, null);
            _outerGrid.Opacity = 1.0;
            _contentScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            _contentScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);

            // Strictly non-overshooting CubicEase (0.95 -> 1.0) so a 24x24 badge never clips or flashes
            CubicEase ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            TimeSpan dur = TimeSpan.FromMilliseconds(85);
            _contentScale.BeginAnimation(
                ScaleTransform.ScaleXProperty,
                new DoubleAnimation(0.95, 1.0, dur) { EasingFunction = ease });
            _contentScale.BeginAnimation(
                ScaleTransform.ScaleYProperty,
                new DoubleAnimation(0.95, 1.0, dur) { EasingFunction = ease });
        }

        private void CancelPendingFirstFrameReveal()
        {
            _pendingFirstFrameReveal = false;
            if (_revealRenderHandler != null)
            {
                CompositionTarget.Rendering -= _revealRenderHandler;
                _revealRenderHandler = null;
            }
        }

        private void PlayEntranceContentAnimation(OsdAnimationStyle style, double enterMs)
        {
            // Keep foreground Opacity at 1.0 so DWM Acrylic backdrop and content always appear in lockstep
            _outerGrid.BeginAnimation(UIElement.OpacityProperty, null);
            _outerGrid.Opacity = 1.0;
            _contentScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            _contentScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);

            double fromScale = 0.94;
            IEasingFunction scaleEase = new CubicEase { EasingMode = EasingMode.EaseOut };
            if (style == OsdAnimationStyle.SpringPop)
            {
                fromScale = 0.92;
                scaleEase = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.25 };
            }
            else if (style == OsdAnimationStyle.SmoothFade)
            {
                fromScale = 0.96;
                scaleEase = new SineEase { EasingMode = EasingMode.EaseOut };
            }
            else if (style == OsdAnimationStyle.PulseMorph)
            {
                fromScale = 0.89;
                scaleEase = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.32 };
            }

            TimeSpan dur = TimeSpan.FromMilliseconds(enterMs);
            _contentScale.BeginAnimation(
                ScaleTransform.ScaleXProperty,
                new DoubleAnimation(fromScale, 1.0, dur) { EasingFunction = scaleEase });
            _contentScale.BeginAnimation(
                ScaleTransform.ScaleYProperty,
                new DoubleAnimation(fromScale, 1.0, dur) { EasingFunction = scaleEase });
        }

        private void PlayExitScaleAnimation(double exitMs)
        {
            _outerGrid.BeginAnimation(UIElement.OpacityProperty, null);
            _outerGrid.Opacity = 1.0;
            TimeSpan dur = TimeSpan.FromMilliseconds(exitMs);
            SineEase ease = new SineEase { EasingMode = EasingMode.EaseIn };
            _contentScale.BeginAnimation(
                ScaleTransform.ScaleXProperty,
                new DoubleAnimation(1.0, 0.94, dur) { EasingFunction = ease });
            _contentScale.BeginAnimation(
                ScaleTransform.ScaleYProperty,
                new DoubleAnimation(1.0, 0.94, dur) { EasingFunction = ease });
        }

        public void RepositionIfStackedAboveVolume()
        {
            if (!IsCurrentlyVisible || _motionPhase == WindowMotionPhase.Exiting || _isCompactBadgeMode)
            {
                return;
            }

            OsdPosition posMode = AppSettings.Current.StatusOsdPosition;
            OsdPosition effectiveMode = posMode == OsdPosition.FollowCursor ? OsdPosition.SameAsVolume : posMode;

            Rect? stackAboveVolume = null;
            if (effectiveMode == OsdPosition.SameAsVolume &&
                Program.TryGetVisibleVolumeOsdDipBounds(out Rect volBounds))
            {
                stackAboveVolume = volBounds;
            }

            _activePlacement = OsdPlacementService.Calculate(
                this,
                _flyoutWidthDip,
                _flyoutHeightDip,
                effectiveMode,
                stackAboveVolume);

            _currentDpiX = _activePlacement.DpiScaleX;
            _currentDpiY = _activePlacement.DpiScaleY;
            _currentLeftDip = _activePlacement.Left;
            _motionToTopDip = _activePlacement.FinalTop;

            if (_motionPhase == WindowMotionPhase.Visible)
            {
                ApplyWindowBounds(_currentLeftDip, _activePlacement.FinalTop, ensureShown: false);
            }
        }

        private void OnHideTimerTick(object sender, EventArgs e)
        {
            _hideTimer.Stop();

            if (_pendingFirstFrameReveal || _isCompactBadgeMode)
            {
                CompleteHide();
                return;
            }

            OsdAnimationStyle style = AppSettings.Current.StatusOsdAnimationStyle;
            if (style == OsdAnimationStyle.None)
            {
                CompleteHide();
                return;
            }

            double exitMs = style == OsdAnimationStyle.CrispSlide ? 55.0 : ExitDurationMs;
            PlayExitScaleAnimation(exitMs);

            StartWindowMotion(
                WindowMotionPhase.Exiting,
                _currentTopDip,
                _activePlacement.StartTop,
                exitMs,
                ensureShown: false);
        }

        private void StartWindowMotion(
            WindowMotionPhase phase,
            double fromTopDip,
            double toTopDip,
            double durationMs,
            bool ensureShown)
        {
            _motionPhase = phase;
            _motionFromTopDip = fromTopDip;
            _motionToTopDip = toTopDip;
            _motionDurationMs = Math.Max(1.0, durationMs);
            _motionStartedAtTick = StopwatchTickMs();

            ApplyWindowBounds(_currentLeftDip, fromTopDip, ensureShown);
            StartMotionLoop();
        }

        private void OnMotionTimerTick(object sender, EventArgs e)
        {
            if (_motionPhase != WindowMotionPhase.Entering && _motionPhase != WindowMotionPhase.Exiting)
            {
                StopMotionLoop();
                return;
            }

            double elapsed = Math.Max(0.0, StopwatchTickMs() - _motionStartedAtTick);
            double progress = Math.Min(1.0, elapsed / _motionDurationMs);
            double eased = _motionPhase == WindowMotionPhase.Entering
                ? EvaluateCubicBezier(progress, 0.0, 0.0, 0.0, 1.0)
                : EvaluateCubicBezier(progress, 1.0, 0.0, 1.0, 1.0);

            double nextTop = _motionFromTopDip + ((_motionToTopDip - _motionFromTopDip) * eased);
            ApplyWindowBounds(_currentLeftDip, nextTop, ensureShown: false);

            if (progress < 1.0)
            {
                return;
            }

            if (_motionPhase == WindowMotionPhase.Entering)
            {
                _motionPhase = WindowMotionPhase.Visible;
                ApplyWindowBounds(_currentLeftDip, _motionToTopDip, ensureShown: false);
                StopMotionLoop();
                return;
            }

            CompleteHide();
        }

        private void CompleteHide()
        {
            CancelPendingFirstFrameReveal();
            StopMotionLoop();
            _motionPhase = WindowMotionPhase.Hidden;
            _isPassiveFocusBadge = false;
            Program.StopPassiveCaretFollow();
            _outerGrid.BeginAnimation(UIElement.OpacityProperty, null);
            _outerGrid.Opacity = 1.0;
            _contentScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            _contentScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            _contentScale.ScaleX = 1.0;
            _contentScale.ScaleY = 1.0;
            if (_hwnd != IntPtr.Zero)
            {
                SetDwmCloaked(_hwnd, false);
                ShowWindow(_hwnd, SwHide);
            }
        }

        private void ApplyWindowBounds(double leftDip, double topDip, bool ensureShown)
        {
            _currentLeftDip = leftDip;
            _currentTopDip = topDip;

            if (_hwnd == IntPtr.Zero)
            {
                return;
            }

            Width = _flyoutWidthDip;
            Height = _flyoutHeightDip;

            int xPx = (int)Math.Round(leftDip * _currentDpiX);
            int yPx = (int)Math.Round(topDip * _currentDpiY);
            int wPx = Math.Max(1, (int)Math.Round(_flyoutWidthDip * _currentDpiX));
            int hPx = Math.Max(1, (int)Math.Round(_flyoutHeightDip * _currentDpiY));

            if (ensureShown)
            {
                bool wasHwndVisible = IsWindowVisible(_hwnd);
                if (!wasHwndVisible)
                {
                    SetDwmCloaked(_hwnd, true);
                    ShowWindow(_hwnd, SwShowNoActivate);
                    SetWindowPos(_hwnd, HwndTopMost, xPx, yPx, wPx, hPx, SwpNoActivate | SwpNoOwnerZOrder);
                    ApplyCurrentTheme(force: true, forceResetAccent: true);
                    InvalidateVisual();
                    UpdateLayout();
                    try
                    {
                        DwmFlush();
                    }
                    catch
                    {
                    }
                    SetDwmCloaked(_hwnd, false);
                }
                else
                {
                    UpdateLayout();
                    SetWindowPos(_hwnd, HwndTopMost, xPx, yPx, wPx, hPx, SwpNoActivate | SwpNoOwnerZOrder);
                }
            }
            else
            {
                SetWindowPos(_hwnd, HwndTopMost, xPx, yPx, wPx, hPx, SwpNoActivate | SwpNoOwnerZOrder | SwpNoSendChanging);
            }
        }

        private void StartMotionLoop()
        {
            if (!_highPrecisionTimerEnabled)
            {
                timeBeginPeriod(1);
                _highPrecisionTimerEnabled = true;
            }

            if (!_motionTimer.IsEnabled)
            {
                _motionTimer.Start();
            }
        }

        private void StopMotionLoop()
        {
            if (_motionTimer.IsEnabled)
            {
                _motionTimer.Stop();
            }

            if (_highPrecisionTimerEnabled)
            {
                timeEndPeriod(1);
                _highPrecisionTimerEnabled = false;
            }
        }

        private static long StopwatchTickMs()
        {
            return (long)(Stopwatch.GetTimestamp() * 1000.0 / Stopwatch.Frequency);
        }

        private static double EvaluateCubicBezier(double x, double x1, double y1, double x2, double y2)
        {
            if (x <= 0.0) return 0.0;
            if (x >= 1.0) return 1.0;

            double low = 0.0;
            double high = 1.0;
            for (int i = 0; i < 18; i++)
            {
                double parameter = (low + high) / 2.0;
                double curveX = BezierCoordinate(parameter, x1, x2);
                if (curveX < x)
                    low = parameter;
                else
                    high = parameter;
            }

            return BezierCoordinate((low + high) / 2.0, y1, y2);
        }

        private static double BezierCoordinate(double t, double control1, double control2)
        {
            double inv = 1.0 - t;
            return (3.0 * inv * inv * t * control1) +
                   (3.0 * inv * t * t * control2) +
                   (t * t * t);
        }
    }
}
