using System;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace FluentOsdPro
{
    /// <summary>
    /// Dedicated pure-WPF per-pixel-alpha (AllowsTransparency=True) floating caret badge window (26x26 DIP badge
    /// inside a 38x38 DIP transparent canvas). Decoupled from DWM Acrylic so backdrop, rim, subtle vector shadow,
    /// accent tile, and glyph animate together atomically (fast macOS-style fade + micro-scale in/out with zero
    /// backdrop-before-content separation).
    /// </summary>
    internal sealed class CaretBadgeWindow : Window
    {
        private const int GwlExStyle = -20;
        private const int WsExTransparent = 0x00000020;
        private const int WsExToolWindow = 0x00000080;
        private const int WsExNoActivate = 0x08000000;
        private const int WsExTopMost = 0x00000008;
        private const int WmMouseActivate = 0x0021;
        private const int MaNoActivate = 3;
        private const int WmDpiChanged = 0x02E0;
        private const int SwShowNoActivate = 4;
        private const int SwHide = 0;

        private const uint SwpNoActivate = 0x0010;
        private const uint SwpNoOwnerZOrder = 0x0200;
        private const uint SwpNoMove = 0x0002;
        private static readonly IntPtr HwndTopMost = new IntPtr(-1);

        // macOS Sonoma 黄金基准尺寸：20x20 DIP 单层实心方块居中于 38x38 DIP 透明画布（四边各留 9 DIP 柔和底影衰减与入场余量，防止边界裁切产生灰圈）
        public const double BadgeVisualSizeDip = 20.0;
        private const double CanvasMarginDip = 9.0;
        private const double CanvasSizeDip = BadgeVisualSizeDip + (CanvasMarginDip * 2.0); // 38 DIP

        private const double EnterFadeMs = 65.0;
        private const double EnterScaleMs = 75.0;
        private const double ExitFadeFastMs = 48.0;
        private const double ExitFadeTimeoutMs = 60.0;
        private const double SwitchPulseMs = 80.0;
        // 临界阻尼弹簧角频率 (omega = 30.0 -> 约 155ms 丝滑无过冲落定，60/120Hz VSync 连续跟手)
        private const double SpringOmega = 30.0;
        private const double SpringSettlePosDip = 0.30;
        private const double SpringSettleVelDipPerSec = 4.0;

        private const double PassiveBadgeMaxIdleMs = 4500.0;
        private const long PassiveTypingMinVisibleMs = 0L;
        private const long ActiveCompactTypingMinVisibleMs = 120L;

        private enum BadgePhase
        {
            Hidden,
            PendingDpiReveal,
            Visible,
            Exiting
        }

        private readonly DispatcherTimer _hideTimer;
        private readonly DispatcherTimer _exitFinalizeTimer;
        private bool _springActive;
        private long _springLastTickMs;
        private double _springVelX;
        private double _springVelY;
        private double _lastAdaptiveScale = 1.0;
        private IntPtr _hwnd = IntPtr.Zero;
        private HwndSource _hwndSource;
        private bool _prewarmed;
        private bool _allowClose;

        private BadgePhase _phase = BadgePhase.Hidden;
        private bool _isPassive;
        private long _shownAtTickMs;
        private int _animSeq;
        private double _currentDpiX = 1.0;
        private double _currentDpiY = 1.0;
        private double _visualSizeDip = BadgeVisualSizeDip;
        private double _canvasSizeDip = CanvasSizeDip;
        private double _badgeLeftDip;
        private double _badgeTopDip;
        private double _glideToLeftDip;
        private double _glideToTopDip;
        private OsdPlacement _activePlacement;
        private bool _placedBelowCaret;
        private IntPtr _lastLockedFgHwnd = IntPtr.Zero;
        private long _lastLockedCaretVersion = -1;

        private Grid _hostGrid;
        private Grid _animRoot;
        private ScaleTransform _surfaceLayoutScale;
        private ScaleTransform _rootScale;
        private TranslateTransform _rootTranslate;
        private Border _shadowCaster;
        private DropShadowEffect _dropShadow;
        private Border _cardBorder;
        private Border _iconBadge;
        private ScaleTransform _tileScale;
        private TextBlock _iconText;
        private Viewbox _lockSymbol;
        private Path _lockBodyPath;
        private Path _lockDotPath;
        private Path _lockShacklePath;
        private RotateTransform _shackleRotation;
        private TranslateTransform _shackleBounce;

        private SolidColorBrush _activeAccentBrush;
        private SolidColorBrush _activeBorderBrush;
        private SolidColorBrush _activeBadgeFgBrush;
        private SolidColorBrush _neutralCardBgBrush;
        private SolidColorBrush _neutralBorderBrush;
        private SolidColorBrush _neutralForegroundBrush;
        private bool _lastStateEnabled = true;
        private bool _lastIsLock;

        [StructLayout(LayoutKind.Sequential)]
        private struct Win32BoundsRect
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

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
        private static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll")]
        private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetWindowRect(IntPtr hWnd, out Win32BoundsRect lpRect);

        public CaretBadgeWindow()
        {
            Title = "FluentOsdPro_CaretBadge";
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            ResizeMode = ResizeMode.NoResize;
            Background = Brushes.Transparent;
            ShowInTaskbar = false;
            ShowActivated = false;
            Topmost = true;
            Focusable = false;
            Width = CanvasSizeDip;
            Height = CanvasSizeDip;
            Left = -32000;
            Top = -32000;
            UseLayoutRounding = true;
            SnapsToDevicePixels = true;
            TextOptions.SetTextFormattingMode(this, TextFormattingMode.Ideal);
            TextOptions.SetTextRenderingMode(this, TextRenderingMode.ClearType);

            BuildVisualTree();

            _hideTimer = new DispatcherTimer();
            _hideTimer.Tick += OnHideTimerTick;

            _exitFinalizeTimer = new DispatcherTimer(DispatcherPriority.Render);
            _exitFinalizeTimer.Tick += OnExitFinalizeTick;
        }

        public bool IsCurrentlyVisible =>
            _phase == BadgePhase.PendingDpiReveal ||
            _phase == BadgePhase.Visible ||
            _phase == BadgePhase.Exiting;

        public bool IsPassiveFocusBadgeVisible => IsCurrentlyVisible && _isPassive;

        public bool IsActiveOsdVisible => IsCurrentlyVisible && !_isPassive;

        public IntPtr LastLockedFgHwnd => _lastLockedFgHwnd;
        public long LastLockedCaretVersion => _lastLockedCaretVersion;

        public bool TryGetVisibleScreenBounds(out int left, out int top, out int right, out int bottom)
        {
            left = 0;
            top = 0;
            right = 0;
            bottom = 0;
            if (!IsCurrentlyVisible || _hwnd == IntPtr.Zero)
            {
                return false;
            }

            if (GetWindowRect(_hwnd, out Win32BoundsRect rc) && rc.Right > rc.Left && rc.Bottom > rc.Top)
            {
                int marginPxX = (int)Math.Round(CanvasMarginDip * _currentDpiX);
                int marginPxY = (int)Math.Round(CanvasMarginDip * _currentDpiY);
                left = rc.Left + marginPxX;
                top = rc.Top + marginPxY;
                right = rc.Right - marginPxX;
                bottom = rc.Bottom - marginPxY;
                return right > left && bottom > top;
            }

            return false;
        }

        private void BuildVisualTree()
        {
            _hostGrid = new Grid
            {
                Width = CanvasSizeDip,
                Height = CanvasSizeDip,
                Background = Brushes.Transparent,
                IsHitTestVisible = false
            };

            _animRoot = new Grid
            {
                Width = CanvasSizeDip,
                Height = CanvasSizeDip,
                Background = Brushes.Transparent,
                Opacity = 0.0,
                RenderTransformOrigin = new Point(0.5, 0.5),
                IsHitTestVisible = false
            };

            _surfaceLayoutScale = new ScaleTransform(1.0, 1.0);
            _rootScale = new ScaleTransform(1.0, 1.0);
            _rootTranslate = new TranslateTransform(0.0, 0.0);
            TransformGroup rootTg = new TransformGroup();
            rootTg.Children.Add(_rootScale);
            rootTg.Children.Add(_rootTranslate);
            _animRoot.RenderTransform = rootTg;

            // 独立无内容投影载体（微缩 0.5 DIP 彻底避免 100%/150% DPI 下与主卡片产生子像素边缘渗色），
            // 与文字/图标视觉树完全解耦，仅向下投射极轻自然高斯微影，上左右三边零灰圈
            _dropShadow = new DropShadowEffect
            {
                Color = Colors.Black,
                Direction = 270.0,
                ShadowDepth = 1.2,
                BlurRadius = 5.5,
                Opacity = 0.14,
                RenderingBias = RenderingBias.Quality
            };

            _shadowCaster = new Border
            {
                Width = BadgeVisualSizeDip - 0.5,
                Height = BadgeVisualSizeDip - 0.5,
                CornerRadius = new CornerRadius(5.5),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Effect = _dropShadow,
                IsHitTestVisible = false
            };

            _cardBorder = new Border
            {
                Width = BadgeVisualSizeDip,
                Height = BadgeVisualSizeDip,
                CornerRadius = new CornerRadius(5.8),
                BorderThickness = new Thickness(0),
                Padding = new Thickness(0),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                SnapsToDevicePixels = true,
                RenderTransformOrigin = new Point(0.5, 0.5),
                IsHitTestVisible = false
            };

            _iconBadge = new Border
            {
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
                SnapsToDevicePixels = true,
                RenderTransformOrigin = new Point(0.5, 0.5),
                IsHitTestVisible = false
            };
            _tileScale = new ScaleTransform(1.0, 1.0);
            _iconBadge.RenderTransform = _tileScale;

            Grid badgeInner = new Grid
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch
            };

            FontFamily cjkFont = new FontFamily("Segoe UI Variable Text, Microsoft YaHei UI, Segoe UI, Microsoft YaHei");
            _iconText = new TextBlock
            {
                Text = "拼",
                FontFamily = cjkFont,
                FontSize = 11.2,
                FontWeight = FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                TextAlignment = TextAlignment.Center,
                Margin = new Thickness(0, -0.5, 0, 0)
            };

            _lockSymbol = new Viewbox
            {
                Width = 12.0,
                Height = 12.0,
                Stretch = Stretch.Uniform,
                Visibility = Visibility.Collapsed,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            _shackleBounce = new TranslateTransform(0.0, 0.0);
            _lockSymbol.RenderTransform = _shackleBounce;

            Canvas lockCanvas = new Canvas { Width = 24, Height = 24 };
            _lockBodyPath = new Path
            {
                Data = Geometry.Parse("M7.25 7C5.45507 7 4 8.45507 4 10.25V17.75C4 19.5449 5.45507 21 7.25 21H16.75C18.5449 21 20 19.5449 20 17.75V10.25C20 8.45507 18.5449 7 16.75 7H7.25ZM5.5 10.25C5.5 9.2835 6.2835 8.5 7.25 8.5H16.75C17.7165 8.5 18.5 9.2835 18.5 10.25V17.75C18.5 18.7165 17.7165 19.5 16.75 19.5H7.25C6.2835 19.5 5.5 18.7165 5.5 17.75V10.25Z")
            };
            _lockDotPath = new Path
            {
                Data = Geometry.Parse("M12 15.5C12.8284 15.5 13.5 14.8284 13.5 14C13.5 13.1716 12.8284 12.5 12 12.5C11.1716 12.5 10.5 13.1716 10.5 14C10.5 14.8284 11.1716 15.5 12 15.5Z")
            };
            _lockShacklePath = new Path
            {
                Data = Geometry.Parse("M8 7V5C8 2.79086 9.79086 1 12 1C14.2091 1 16 2.79086 16 5V7.75H14.5V5C14.5 3.61929 13.3807 2.5 12 2.5C10.6193 2.5 9.5 3.61929 9.5 5V7H8Z")
            };
            _shackleRotation = new RotateTransform { CenterX = 16, CenterY = 7, Angle = 0 };
            _lockShacklePath.RenderTransform = _shackleRotation;

            lockCanvas.Children.Add(_lockBodyPath);
            lockCanvas.Children.Add(_lockDotPath);
            lockCanvas.Children.Add(_lockShacklePath);
            _lockSymbol.Child = lockCanvas;

            badgeInner.Children.Add(_iconText);
            badgeInner.Children.Add(_lockSymbol);
            _iconBadge.Child = badgeInner;
            _cardBorder.Child = _iconBadge;

            _animRoot.Children.Add(_shadowCaster);
            _animRoot.Children.Add(_cardBorder);
            _animRoot.LayoutTransform = _surfaceLayoutScale;
            _hostGrid.Children.Add(_animRoot);
            Content = _hostGrid;
        }

        /// <summary>
        /// 结合所在显示器的逻辑分辨率密度、当前文本光标行高与用户缩放比例自动计算最协调的徽章尺寸。
        /// </summary>
        private void UpdateBadgeScaleBounds(ExactCaretAnchor anchor, bool reuseExistingScale = false)
        {
            double adaptiveFactor = _lastAdaptiveScale;
            if (!reuseExistingScale && (anchor.XPx != 0 || anchor.YPx != 0))
            {
                OsdPlacementService.GetMonitorGeometryFromPhysicalPoint(
                    anchor.XPx,
                    anchor.YPx,
                    out OsdPlacementService.Win32Rect monPx,
                    out _,
                    out _,
                    out double monDpiY);

                double dpiY = monDpiY > 0 ? monDpiY : 1.0;
                double monHeightDip = Math.Max(400.0, (monPx.Bottom - monPx.Top) / dpiY);
                double caretHeightDip = anchor.HeightPx > 0 ? (anchor.HeightPx / dpiY) : 18.0;

                // 紧凑高缩放屏 (如 1536x960 @ 250%) 保持 0.96 精致体量，大逻辑桌面 (1440+ DIP) 平滑微增至 1.10
                double screenT = Math.Max(0.0, Math.Min(1.0, (monHeightDip - 980.0) / 380.0));
                double screenFactor = 0.96 + (screenT * 0.14);

                // 普通正文 (<= 22 DIP) 稳定不变，仅在超大字号标题输入框 (22..40 DIP) 温和跟随放大最多 16%
                double caretT = Math.Max(0.0, Math.Min(1.0, (caretHeightDip - 22.0) / 18.0));
                double caretFactor = 1.0 + (caretT * 0.16);

                adaptiveFactor = screenFactor * caretFactor;
                _lastAdaptiveScale = adaptiveFactor;
            }

            double userScale = AppSettings.Current.OsdScalePercent / 100.0;
            double scale = userScale * adaptiveFactor;
            if (scale < 0.80) scale = 0.80;
            if (scale > 1.55) scale = 1.55;

            if (_surfaceLayoutScale != null)
            {
                _surfaceLayoutScale.ScaleX = scale;
                _surfaceLayoutScale.ScaleY = scale;
            }

            _visualSizeDip = Math.Ceiling(BadgeVisualSizeDip * scale);
            _canvasSizeDip = Math.Ceiling(CanvasSizeDip * scale);
            if (_hostGrid != null)
            {
                _hostGrid.Width = _canvasSizeDip;
                _hostGrid.Height = _canvasSizeDip;
            }
            Width = _canvasSizeDip;
            Height = _canvasSizeDip;
        }

        public void Prewarm()
        {
            if (_prewarmed)
            {
                return;
            }

            _prewarmed = true;
            _animRoot.Opacity = 0.0;
            Show();
            if (_hwnd != IntPtr.Zero)
            {
                ShowWindow(_hwnd, SwHide);
            }
            _phase = BadgePhase.Hidden;
        }

        public void ForceClose()
        {
            _allowClose = true;
            CompleteHideImmediate();
            Close();
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            _hwnd = new WindowInteropHelper(this).Handle;
            if (_hwnd != IntPtr.Zero)
            {
                int ex = GetWindowLong(_hwnd, GwlExStyle);
                SetWindowLong(_hwnd, GwlExStyle, ex | WsExTransparent | WsExToolWindow | WsExNoActivate | WsExTopMost);
            }

            _hwndSource = HwndSource.FromHwnd(_hwnd);
            _hwndSource?.AddHook(WindowMessageHook);
            ApplyTheme();
        }

        protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
        {
            base.OnDpiChanged(oldDpi, newDpi);

            _currentDpiX = newDpi.DpiScaleX > 0 ? newDpi.DpiScaleX : 1.0;
            _currentDpiY = newDpi.DpiScaleY > 0 ? newDpi.DpiScaleY : 1.0;
            Width = _canvasSizeDip;
            Height = _canvasSizeDip;
            UpdateLayout();

            if (_hwnd != IntPtr.Zero && IsWindowVisible(_hwnd))
            {
                int wPx = Math.Max(1, (int)Math.Round(_canvasSizeDip * _currentDpiX));
                int hPx = Math.Max(1, (int)Math.Round(_canvasSizeDip * _currentDpiY));
                SetWindowPos(_hwnd, HwndTopMost, 0, 0, wPx, hPx, SwpNoMove | SwpNoActivate | SwpNoOwnerZOrder);
            }

            Program.LogInfo("[CaretBadge] OnDpiChanged clamped size to " + _canvasSizeDip + "x" + _canvasSizeDip +
                            " DIP (" + oldDpi.DpiScaleX.ToString("0.00", CultureInfo.InvariantCulture) + "->" +
                            _currentDpiX.ToString("0.00", CultureInfo.InvariantCulture) + ")");
        }

        protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
        {
            if (!_allowClose)
            {
                e.Cancel = true;
                return;
            }

            _hideTimer.Stop();
            _exitFinalizeTimer.Stop();
            StopSpringGlide();
            if (_hwndSource != null)
            {
                _hwndSource.RemoveHook(WindowMessageHook);
                _hwndSource = null;
            }
            base.OnClosing(e);
        }

        private IntPtr WindowMessageHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == WmMouseActivate)
            {
                handled = true;
                return new IntPtr(MaNoActivate);
            }

            if (msg == WmDpiChanged)
            {
                Program.LogInfo("[CaretBadge] WM_DPICHANGED native DPI sync (wParam=0x" +
                                wParam.ToInt64().ToString("X", CultureInfo.InvariantCulture) +
                                ", phase=" + _phase + ")");
            }

            return IntPtr.Zero;
        }

        public void RefreshTheme()
        {
            ApplyTheme();
        }

        private void ApplyTheme()
        {
            bool isDark = ThemeService.IsSystemDarkTheme();
            bool isLight = !isDark;
            Color accentColor = ThemeService.GetAccentColor();

            int transparencyPct = Math.Max(0, Math.Min(100, AppSettings.Current.OsdTransparency));
            byte accentAlpha = (byte)Math.Max(244, Math.Min(255, (int)Math.Round(255.0 - (transparencyPct * 0.10))));
            byte neutralAlpha = (byte)Math.Max(236, Math.Min(252, (int)Math.Round(252.0 - (transparencyPct * 0.16))));

            _dropShadow.BlurRadius = isLight ? 5.5 : 7.0;
            _dropShadow.ShadowDepth = isLight ? 1.2 : 1.5;
            _dropShadow.Opacity = isLight ? 0.14 : 0.34;

            Color glyphContrast = TaskbarMicaSync.IsColorLight(accentColor)
                ? Color.FromRgb(0x14, 0x14, 0x16)
                : Color.FromRgb(0xFF, 0xFF, 0xFF);

            _activeAccentBrush = CreateFrozenBrush(Color.FromArgb(accentAlpha, accentColor.R, accentColor.G, accentColor.B));
            // 浅色强调色卡片彻底取消外溢白描边，杜绝在白底 2K 屏上出现亮缝割裂；暗色保留极淡玻璃高光边
            _activeBorderBrush = isLight
                ? Brushes.Transparent
                : CreateFrozenBrush(Color.FromArgb(0x3D, 0xFF, 0xFF, 0xFF));
            _activeBadgeFgBrush = CreateFrozenBrush(glyphContrast);

            // 亮色中性卡片使用微冷雾灰 (#EEF2F7) + 明确边框避免在纯白编辑器上隐身；
            // 暗色中性卡片提亮至高级炭灰 (#3A404B) + 亮玻璃边避免在纯黑编辑器上融化。
            Color neutralSurface = isLight
                ? Color.FromRgb(0xEE, 0xF2, 0xF7)
                : Color.FromRgb(0x3A, 0x40, 0x4B);
            _neutralCardBgBrush = CreateFrozenBrush(Color.FromArgb(neutralAlpha, neutralSurface.R, neutralSurface.G, neutralSurface.B));
            _neutralBorderBrush = CreateFrozenBrush(isLight
                ? Color.FromArgb(0x32, 0x00, 0x00, 0x00)
                : Color.FromArgb(0x45, 0xFF, 0xFF, 0xFF));
            _neutralForegroundBrush = CreateFrozenBrush(isLight
                ? Color.FromRgb(0x1A, 0x1D, 0x21)
                : Color.FromRgb(0xFF, 0xFF, 0xFF));

            ApplyVisualStateColors(_lastStateEnabled, _lastIsLock);
        }

        private void ApplyVisualStateColors(bool isEnabled, bool isLock)
        {
            _lastStateEnabled = isEnabled;
            _lastIsLock = isLock;

            bool isLight = !ThemeService.IsSystemDarkTheme();
            bool useAccentFill = isLock
                ? isEnabled
                : (isEnabled || AppSettings.Current.BadgeColorMode == ImeBadgeColorMode.UnifiedAccent);

            SolidColorBrush cardBg = useAccentFill ? _activeAccentBrush : _neutralCardBgBrush;
            _shadowCaster.Background = cardBg;
            _cardBorder.Background = cardBg;
            _cardBorder.BorderBrush = useAccentFill ? _activeBorderBrush : _neutralBorderBrush;
            _cardBorder.BorderThickness = (useAccentFill && isLight) ? new Thickness(0) : new Thickness(1.0);
            SolidColorBrush fg = useAccentFill ? _activeBadgeFgBrush : _neutralForegroundBrush;

            if (isLock)
            {
                _lockBodyPath.Fill = fg;
                _lockDotPath.Fill = fg;
                _lockShacklePath.Fill = fg;
            }
            else
            {
                _iconText.Foreground = fg;
            }
        }

        public void ShowBadge(
            bool isPassive,
            bool isLock,
            string badgeGlyph,
            bool isEnabled,
            ExactCaretAnchor anchor,
            bool reuseLockedPlacement,
            double? durationOverrideMs = null)
        {
            if (!_prewarmed || _hwnd == IntPtr.Zero)
            {
                Prewarm();
            }

            TaskbarMicaSync.RefreshIfNeeded();
            ApplyTheme();
            UpdateBadgeScaleBounds(anchor, reuseExistingScale: reuseLockedPlacement);

            bool wasActivelyVisible = _phase == BadgePhase.Visible;
            bool wasExiting = _phase == BadgePhase.Exiting;
            bool animate = AppSettings.Current.StatusOsdAnimationStyle != OsdAnimationStyle.None;

            _isPassive = isPassive;
            _shownAtTickMs = Program.MonotonicTickMs();
            _exitFinalizeTimer.Stop();
            _hideTimer.Stop();

            _iconText.Text = badgeGlyph ?? string.Empty;
            _lockSymbol.Visibility = isLock ? Visibility.Visible : Visibility.Collapsed;
            _iconText.Visibility = isLock ? Visibility.Collapsed : Visibility.Visible;
            ApplyVisualStateColors(isEnabled, isLock);

            // Set CapsLock shackle pose
            _shackleRotation.BeginAnimation(RotateTransform.AngleProperty, null);
            _shackleBounce.BeginAnimation(TranslateTransform.YProperty, null);
            _shackleRotation.Angle = (isLock && !isEnabled) ? 30.0 : 0.0;
            _shackleBounce.Y = 0.0;

            OsdPlacement placement;
            if (reuseLockedPlacement && _activePlacement.DpiScaleX > 0)
            {
                placement = _activePlacement;
            }
            else
            {
                placement = OsdPlacementService.CalculateAtExactCaret(
                    _visualSizeDip,
                    _visualSizeDip,
                    anchor);
                _lastLockedFgHwnd = anchor.Hwnd;
                _lastLockedCaretVersion = OsdPlacementService.CaretInvalidationVersion;
            }

            bool dpiChanged = Math.Abs(placement.DpiScaleX - _currentDpiX) > 0.01 ||
                              Math.Abs(placement.DpiScaleY - _currentDpiY) > 0.01;

            double prevLeftDip = _badgeLeftDip;
            double prevTopDip = _badgeTopDip;
            _activePlacement = placement;
            _currentDpiX = placement.DpiScaleX > 0 ? placement.DpiScaleX : 1.0;
            _currentDpiY = placement.DpiScaleY > 0 ? placement.DpiScaleY : 1.0;
            _badgeLeftDip = placement.Left;
            _badgeTopDip = placement.FinalTop;
            _placedBelowCaret = anchor.YPx > 0 && _badgeTopDip >= ((anchor.YPx / _currentDpiY) + 4.0);

            double visibleMs = durationOverrideMs ?? (isPassive
                ? PassiveBadgeMaxIdleMs
                : Math.Max(800.0, Math.Min(4000.0, AppSettings.Current.OsdDisplayDurationMs)));
            _hideTimer.Interval = TimeSpan.FromMilliseconds(visibleMs);

            if (isPassive)
            {
                Program.StartPassiveCaretFollow();
            }
            else
            {
                Program.StopPassiveCaretFollow();
            }

            if (wasActivelyVisible && !dpiChanged)
            {
                // Already visible on same DPI: if position moved (e.g. NewInputBox), glide smoothly and pulse;
                // if locked in-place (e.g. Shift toggle), stay rock-solid and play crisp tactile tile pulse!
                bool posMoved = !reuseLockedPlacement &&
                                (Math.Abs(placement.Left - prevLeftDip) >= 1.5 ||
                                 Math.Abs(placement.FinalTop - prevTopDip) >= 1.5);
                if (animate && posMoved)
                {
                    _badgeLeftDip = prevLeftDip;
                    _badgeTopDip = prevTopDip;
                    StartSmoothGlide(placement.Left, placement.FinalTop);
                }
                else
                {
                    StopSpringGlide();
                    _glideToLeftDip = _badgeLeftDip;
                    _glideToTopDip = _badgeTopDip;
                    ApplyNativeCanvasPosition(_badgeLeftDip, _badgeTopDip, ensureShown: true);
                }
                StopRootAnimationsToRest();
                if (animate)
                {
                    PlayInPlaceTilePulse(isLock, isEnabled);
                }
                _phase = BadgePhase.Visible;
                _hideTimer.Start();
                return;
            }

            int seq = ++_animSeq;
            StopSpringGlide();
            _glideToLeftDip = _badgeLeftDip;
            _glideToTopDip = _badgeTopDip;

            if (wasExiting && !dpiChanged && IsWindowVisible(_hwnd))
            {
                // Smoothly reverse out of an in-progress exit fade without hiding
                ApplyNativeCanvasPosition(_badgeLeftDip, _badgeTopDip, ensureShown: true);
                StartFastEntrance(animate, fromCurrentOpacity: true);
                _phase = BadgePhase.Visible;
                _hideTimer.Start();
                return;
            }

            // Place window at destination monitor/coordinates while Opacity == 0 so PerMonitorV2 DPI switch
            // completes completely invisibly, then launch crisp 65ms fade+scale entrance on the next render frame!
            ClearRootAnimations();
            _animRoot.Opacity = 0.0;
            _rootScale.ScaleX = animate ? 0.82 : 1.0;
            _rootScale.ScaleY = animate ? 0.82 : 1.0;
            _rootTranslate.Y = animate ? (_placedBelowCaret ? -3.0 : 3.0) : 0.0;

            ApplyNativeCanvasPosition(_badgeLeftDip, _badgeTopDip, ensureShown: true);
            Width = _canvasSizeDip;
            Height = _canvasSizeDip;
            ApplyNativeCanvasPosition(_badgeLeftDip, _badgeTopDip, ensureShown: false);
            UpdateLayout();

            _phase = BadgePhase.PendingDpiReveal;
            Dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(() =>
            {
                if (seq != _animSeq || _phase != BadgePhase.PendingDpiReveal)
                {
                    return;
                }

                // Re-assert exact destination physical bounds after any WM_DPICHANGED
                ApplyNativeCanvasPosition(_badgeLeftDip, _badgeTopDip, ensureShown: false);
                _phase = BadgePhase.Visible;
                StartFastEntrance(animate, fromCurrentOpacity: false);
                _hideTimer.Start();
                Program.LogInfo("[CaretBadge] Revealed (passive=" + _isPassive + ", dpi=" +
                                _currentDpiX.ToString("0.00", CultureInfo.InvariantCulture) + ", anim=" + animate + ")");
            }));
        }

        public void RepositionPassiveCaret(ExactCaretAnchor anchor)
        {
            if (_phase != BadgePhase.Visible)
            {
                return;
            }

            OsdPlacement next = OsdPlacementService.CalculateAtExactCaret(
                _visualSizeDip,
                _visualSizeDip,
                anchor);

            bool dpiChanged = Math.Abs(next.DpiScaleX - _currentDpiX) > 0.01 ||
                              Math.Abs(next.DpiScaleY - _currentDpiY) > 0.01;
            if (dpiChanged)
            {
                _currentDpiX = next.DpiScaleX > 0 ? next.DpiScaleX : 1.0;
                _currentDpiY = next.DpiScaleY > 0 ? next.DpiScaleY : 1.0;
            }

            double targetLeft = next.Left;
            double targetTop = next.FinalTop;
            if (Math.Abs(targetLeft - _glideToLeftDip) < 1.5 &&
                Math.Abs(targetTop - _glideToTopDip) < 1.5)
            {
                return;
            }

            _activePlacement = next;
            _lastLockedFgHwnd = anchor.Hwnd;
            _lastLockedCaretVersion = OsdPlacementService.CaretInvalidationVersion;

            bool animate = AppSettings.Current.StatusOsdAnimationStyle != OsdAnimationStyle.None;
            if (animate && !dpiChanged)
            {
                StartSmoothGlide(targetLeft, targetTop);
            }
            else
            {
                StopSpringGlide();
                _badgeLeftDip = targetLeft;
                _badgeTopDip = targetTop;
                _glideToLeftDip = targetLeft;
                _glideToTopDip = targetTop;
                ApplyNativeCanvasPosition(_badgeLeftDip, _badgeTopDip, ensureShown: false);
            }
        }

        /// <summary>
        /// 启动或无级更新 VSync 临界阻尼弹簧目标位置，连续移动光标时保持速度连续零卡顿。
        /// </summary>
        private void StartSmoothGlide(double targetLeftDip, double targetTopDip)
        {
            _glideToLeftDip = targetLeftDip;
            _glideToTopDip = targetTopDip;
            if (!_springActive)
            {
                _springActive = true;
                _springLastTickMs = Program.MonotonicTickMs();
                _springVelX = 0.0;
                _springVelY = 0.0;
                CompositionTarget.Rendering += OnSpringRendering;
            }
        }

        private void StopSpringGlide()
        {
            if (_springActive)
            {
                _springActive = false;
                CompositionTarget.Rendering -= OnSpringRendering;
            }
            _springVelX = 0.0;
            _springVelY = 0.0;
        }

        private void OnSpringRendering(object sender, EventArgs e)
        {
            if (!_springActive || _phase != BadgePhase.Visible)
            {
                StopSpringGlide();
                return;
            }

            long now = Program.MonotonicTickMs();
            double dt = (now - _springLastTickMs) / 1000.0;
            _springLastTickMs = now;
            if (dt <= 0.0005)
            {
                return;
            }
            if (dt > 0.05)
            {
                dt = 0.05;
            }

            // 临界阻尼弹簧解析步进：x(t) = (x0 + (v0 + w*x0)*t) * exp(-w*t)，任意帧率下绝对稳定无过冲
            double exp = Math.Exp(-SpringOmega * dt);

            double dx = _badgeLeftDip - _glideToLeftDip;
            double tempX = _springVelX + (SpringOmega * dx);
            double nextDx = (dx + (tempX * dt)) * exp;
            _springVelX = (_springVelX - (tempX * SpringOmega * dt)) * exp;
            _badgeLeftDip = _glideToLeftDip + nextDx;

            double dy = _badgeTopDip - _glideToTopDip;
            double tempY = _springVelY + (SpringOmega * dy);
            double nextDy = (dy + (tempY * dt)) * exp;
            _springVelY = (_springVelY - (tempY * SpringOmega * dt)) * exp;
            _badgeTopDip = _glideToTopDip + nextDy;

            bool settled = Math.Abs(nextDx) < SpringSettlePosDip &&
                           Math.Abs(nextDy) < SpringSettlePosDip &&
                           Math.Abs(_springVelX) < SpringSettleVelDipPerSec &&
                           Math.Abs(_springVelY) < SpringSettleVelDipPerSec;
            if (settled)
            {
                _badgeLeftDip = _glideToLeftDip;
                _badgeTopDip = _glideToTopDip;
                ApplyNativeCanvasPosition(_badgeLeftDip, _badgeTopDip, ensureShown: false);
                StopSpringGlide();
                return;
            }

            ApplyNativeCanvasPosition(_badgeLeftDip, _badgeTopDip, ensureShown: false);
        }

        public void HidePassiveNow(string reason)
        {
            if (!_isPassive || !IsCurrentlyVisible || _phase == BadgePhase.Exiting)
            {
                return;
            }

            Program.LogInfo("[CaretBadge] Passive badge hidden (reason=" + reason + ")");
            Program.StopPassiveCaretFollow();
            StartFastExit(ExitFadeFastMs);
        }

        public void HideImmediate()
        {
            if (!IsCurrentlyVisible)
            {
                return;
            }

            CompleteHideImmediate();
        }

        public void HandleUserTypingKeystroke()
        {
            if (!IsCurrentlyVisible || _phase == BadgePhase.Exiting)
            {
                return;
            }

            long elapsedMs = Math.Max(0L, Program.MonotonicTickMs() - _shownAtTickMs);
            long minFloorMs = _isPassive ? PassiveTypingMinVisibleMs : ActiveCompactTypingMinVisibleMs;

            if (elapsedMs >= minFloorMs)
            {
                Program.LogInfo("[CaretBadge] Typing dismiss (passive=" + _isPassive + ", elapsed=" + elapsedMs + "ms, floor=" + minFloorMs + "ms)");
                Program.StopPassiveCaretFollow();
                StartFastExit(ExitFadeFastMs);
            }
            else
            {
                double remainMs = Math.Max(40.0, minFloorMs - elapsedMs);
                _hideTimer.Stop();
                _hideTimer.Interval = TimeSpan.FromMilliseconds(remainMs);
                _hideTimer.Start();
                Program.LogInfo("[CaretBadge] Typing short-arm hide in " + Math.Round(remainMs) + "ms (passive=" + _isPassive + ", elapsed=" + elapsedMs + "ms)");
            }
        }

        private void OnHideTimerTick(object sender, EventArgs e)
        {
            _hideTimer.Stop();
            Program.StopPassiveCaretFollow();
            StartFastExit(ExitFadeTimeoutMs);
        }

        private void StartFastEntrance(bool animate, bool fromCurrentOpacity)
        {
            double startOpacity = fromCurrentOpacity ? _animRoot.Opacity : 0.0;
            ClearRootAnimations();
            if (!animate)
            {
                _animRoot.Opacity = 1.0;
                _rootScale.ScaleX = 1.0;
                _rootScale.ScaleY = 1.0;
                _rootTranslate.Y = 0.0;
                return;
            }

            double fromY = _placedBelowCaret ? -3.0 : 3.0;
            _animRoot.Opacity = startOpacity;
            _rootScale.ScaleX = 0.82;
            _rootScale.ScaleY = 0.82;
            _rootTranslate.Y = fromY;

            CubicEase easeOut = new CubicEase { EasingMode = EasingMode.EaseOut };
            easeOut.Freeze();

            DoubleAnimation fadeIn = new DoubleAnimation(startOpacity, 1.0, TimeSpan.FromMilliseconds(EnterFadeMs))
            {
                EasingFunction = easeOut,
                FillBehavior = FillBehavior.HoldEnd
            };
            DoubleAnimation scaleIn = new DoubleAnimation(0.82, 1.0, TimeSpan.FromMilliseconds(EnterScaleMs))
            {
                EasingFunction = easeOut,
                FillBehavior = FillBehavior.HoldEnd
            };
            DoubleAnimation liftIn = new DoubleAnimation(fromY, 0.0, TimeSpan.FromMilliseconds(EnterScaleMs))
            {
                EasingFunction = easeOut,
                FillBehavior = FillBehavior.HoldEnd
            };

            _animRoot.BeginAnimation(UIElement.OpacityProperty, fadeIn);
            _rootScale.BeginAnimation(ScaleTransform.ScaleXProperty, scaleIn);
            _rootScale.BeginAnimation(ScaleTransform.ScaleYProperty, scaleIn);
            _rootTranslate.BeginAnimation(TranslateTransform.YProperty, liftIn);
        }

        private void PlayInPlaceTilePulse(bool isLock, bool isEnabled)
        {
            CubicEase easeOut = new CubicEase { EasingMode = EasingMode.EaseOut };
            easeOut.Freeze();

            DoubleAnimation pulse = new DoubleAnimation(0.86, 1.0, TimeSpan.FromMilliseconds(SwitchPulseMs))
            {
                EasingFunction = easeOut
            };
            _tileScale.BeginAnimation(ScaleTransform.ScaleXProperty, pulse);
            _tileScale.BeginAnimation(ScaleTransform.ScaleYProperty, pulse);

            if (isLock)
            {
                DoubleAnimation shackleAnim = new DoubleAnimation(
                    isEnabled ? 28.0 : 0.0,
                    isEnabled ? 0.0 : 30.0,
                    TimeSpan.FromMilliseconds(110.0))
                {
                    EasingFunction = easeOut
                };
                _shackleRotation.BeginAnimation(RotateTransform.AngleProperty, shackleAnim);
            }
        }

        private void StartFastExit(double durationMs)
        {
            _hideTimer.Stop();
            StopSpringGlide();
            _animSeq++;

            bool animate = AppSettings.Current.StatusOsdAnimationStyle != OsdAnimationStyle.None;
            if (!animate || _phase == BadgePhase.PendingDpiReveal || _animRoot.Opacity < 0.08)
            {
                CompleteHideImmediate();
                return;
            }

            _phase = BadgePhase.Exiting;
            double curOpacity = _animRoot.Opacity;
            double curScale = _rootScale.ScaleX;
            double curY = _rootTranslate.Y;
            ClearRootAnimations();
            _animRoot.Opacity = curOpacity;
            _rootScale.ScaleX = curScale;
            _rootScale.ScaleY = curScale;
            _rootTranslate.Y = curY;

            QuadraticEase easeIn = new QuadraticEase { EasingMode = EasingMode.EaseIn };
            easeIn.Freeze();

            TimeSpan dur = TimeSpan.FromMilliseconds(durationMs);
            DoubleAnimation fadeOut = new DoubleAnimation(curOpacity, 0.0, dur)
            {
                EasingFunction = easeIn,
                FillBehavior = FillBehavior.HoldEnd
            };
            DoubleAnimation scaleOut = new DoubleAnimation(curScale, 0.88, dur)
            {
                EasingFunction = easeIn,
                FillBehavior = FillBehavior.HoldEnd
            };
            DoubleAnimation dropOut = new DoubleAnimation(curY, _placedBelowCaret ? -2.0 : 2.0, dur)
            {
                EasingFunction = easeIn,
                FillBehavior = FillBehavior.HoldEnd
            };

            _animRoot.BeginAnimation(UIElement.OpacityProperty, fadeOut);
            _rootScale.BeginAnimation(ScaleTransform.ScaleXProperty, scaleOut);
            _rootScale.BeginAnimation(ScaleTransform.ScaleYProperty, scaleOut);
            _rootTranslate.BeginAnimation(TranslateTransform.YProperty, dropOut);

            _exitFinalizeTimer.Stop();
            _exitFinalizeTimer.Interval = TimeSpan.FromMilliseconds(durationMs + 12.0);
            _exitFinalizeTimer.Start();
        }

        private void OnExitFinalizeTick(object sender, EventArgs e)
        {
            _exitFinalizeTimer.Stop();
            if (_phase == BadgePhase.Exiting)
            {
                CompleteHideImmediate();
            }
        }

        private void CompleteHideImmediate()
        {
            _animSeq++;
            _hideTimer.Stop();
            _exitFinalizeTimer.Stop();
            StopSpringGlide();
            _phase = BadgePhase.Hidden;
            _isPassive = false;
            Program.StopPassiveCaretFollow();

            ClearRootAnimations();
            _animRoot.Opacity = 0.0;
            _rootScale.ScaleX = 1.0;
            _rootScale.ScaleY = 1.0;
            _rootTranslate.Y = 0.0;

            if (_hwnd != IntPtr.Zero)
            {
                ShowWindow(_hwnd, SwHide);
            }
        }

        private void StopRootAnimationsToRest()
        {
            ClearRootAnimations();
            _animRoot.Opacity = 1.0;
            _rootScale.ScaleX = 1.0;
            _rootScale.ScaleY = 1.0;
            _rootTranslate.Y = 0.0;
        }

        private void ClearRootAnimations()
        {
            _animRoot.BeginAnimation(UIElement.OpacityProperty, null);
            _rootScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            _rootScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            _rootTranslate.BeginAnimation(TranslateTransform.YProperty, null);
        }

        private void ApplyNativeCanvasPosition(double badgeLeftDip, double badgeTopDip, bool ensureShown)
        {
            if (_hwnd == IntPtr.Zero)
            {
                return;
            }

            double marginDip = (_canvasSizeDip - _visualSizeDip) * 0.5;
            double canvasLeftDip = badgeLeftDip - marginDip;
            double canvasTopDip = badgeTopDip - marginDip;

            int xPx = (int)Math.Round(canvasLeftDip * _currentDpiX);
            int yPx = (int)Math.Round(canvasTopDip * _currentDpiY);
            int wPx = Math.Max(1, (int)Math.Round(_canvasSizeDip * _currentDpiX));
            int hPx = Math.Max(1, (int)Math.Round(_canvasSizeDip * _currentDpiY));

            if (ensureShown && !IsWindowVisible(_hwnd))
            {
                ShowWindow(_hwnd, SwShowNoActivate);
            }

            SetWindowPos(
                _hwnd,
                HwndTopMost,
                xPx,
                yPx,
                wPx,
                hPx,
                SwpNoActivate | SwpNoOwnerZOrder);
        }

        private static SolidColorBrush CreateFrozenBrush(Color color)
        {
            SolidColorBrush b = new SolidColorBrush(color);
            b.Freeze();
            return b;
        }
    }
}
