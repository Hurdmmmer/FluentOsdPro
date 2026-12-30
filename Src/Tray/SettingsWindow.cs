using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Shell;
using System.Windows.Threading;
using FluentOsdPro.Touchpad;

namespace FluentOsdPro
{
    /// <summary>
    /// HomeVPN (ZeroTierHome) &amp; WinUI 3 styled Dual-Pane Console for Fluent OSD Pro:
    /// - WindowChrome borderless rounded frame + Windows 11 DWM Mica backdrop + rounded geometry clipping
    /// - Ultra-thin 6px Fluent 2 rounded pill ScrollBar (zero legacy Win32 gray scrollbar chrome)
    /// - Microsoft Store / WinUI 3 cross-item stretching Pill indicator + icon BackEase rebound + directional page slide-in
    /// - Responsive adaptive sidebar: automatically collapses to 56px icon-only rail when window width &lt; 730 DIP
    /// </summary>
    internal sealed class SettingsWindow : Window
    {
        private const double NavExpandedWidth = 180.0;
        private const double NavCompactWidth = 56.0;
        private const double NavCompactThreshold = 730.0;

        private const int DwmwaUseImmersiveDarkMode = 20;
        private const int DwmwaWindowCornerPreference = 33;
        private const int DwmwaSystemBackdropType = 38;
        private const int DwmwcpRound = 2;
        private const int DwmwcpDoNotRound = 1;
        private const int MicaBackdrop = 2;
        private const byte BackdropTintAlpha = 0x40;

        private const int WmDisplayChange = 0x007E;
        private const int WmDpiChanged = 0x02E0;
        private const uint SwpNoSize = 0x0001;
        private const uint SwpNoZOrder = 0x0004;
        private const uint SwpNoActivate = 0x0010;

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int dwAttribute, ref int pvAttribute, int cbAttribute);

        [DllImport("dwmapi.dll")]
        private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);

        [DllImport("dwmapi.dll")]
        private static extern int DwmIsCompositionEnabled([MarshalAs(UnmanagedType.Bool)] out bool enabled);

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

        private readonly DispatcherTimer _saveDebounceTimer;

        private int _selectedNavIndex;
        private Grid _windowSurface;
        private Border _windowFrame;
        private Grid _contentSurface;
        private ColumnDefinition _navColumn;
        private DockPanel _navPane;
        private Border _navFooter;
        private Ellipse _navFooterDot;
        private TextBlock _navFooterLabel;
        private TextBlock _maxButtonGlyph;

        private Border[] _navItemBorders;
        private Grid[] _navItemGrids;
        private Border[] _navIndicators;
        private ScaleTransform[] _navIndicatorScales;
        private TranslateTransform[] _navIndicatorTranslates;
        private TextBlock[] _navIcons;
        private ScaleTransform[] _navIconScales;
        private TextBlock[] _navLabels;
        private Grid[] _pages;
        private TranslateTransform[] _pageTranslates;

        // Controls - Page 0: OSD Flyouts
        private CheckBox _imeToggle;
        private CheckBox _focusBadgeToggle;
        private CheckBox _capsToggle;
        private CheckBox _wallpaperColorToggle;
        private Slider _scaleSlider;
        private TextBlock _scaleValueText;
        private Slider _durationSlider;
        private TextBlock _durationValueText;
        private Slider _transparencySlider;
        private TextBlock _transparencyValueText;
        private ComboBox _animStyleCombo;
        private ComboBox _positionCombo;
        private ComboBox _caretRelativeCombo;
        private Border _caretRelativeCard;
        private ComboBox _accentSourceCombo;
        private ComboBox _badgeColorModeCombo;
        private ComboBox _chineseGlyphCombo;

        /// <summary>
        /// 根据当前浮窗位置模式同步光标相对方位卡片的可用态，保持常驻展示不隐藏。
        /// </summary>
        private void UpdateCaretRelativeCardState(OsdPosition pos)
        {
            bool followCaret = pos == OsdPosition.FollowCursor;
            if (_caretRelativeCombo != null)
            {
                _caretRelativeCombo.IsEnabled = followCaret;
            }
            if (_caretRelativeCard != null)
            {
                bool zh = ThemeService.IsSystemChinese();
                _caretRelativeCard.Opacity = followCaret ? 1.0 : 0.55;
                _caretRelativeCard.ToolTip = followCaret
                    ? null
                    : (zh ? "将上方「浮窗位置」设为「跟随输入光标」后可调整此项" : "Select 'Follow Text Caret' in Status Flyout Position above to enable");
            }
        }

        // Controls - Page 1: Touchpad Three-Finger Drag
        private CheckBox _touchpadToggle;
        private Slider _touchpadSensSlider;
        private TextBlock _touchpadSensValueText;
        private ComboBox _touchpadReleaseCombo;
        private Ellipse _touchpadLiveDot;
        private TextBlock _touchpadLiveBadgeText;

        // Controls - Page 2: Remote & Desktop
        private CheckBox _guardToggle;
        private ComboBox _boundaryCombo;

        // Controls - Page 3: General & About
        private CheckBox _autoStartToggle;
        private ComboBox _languageCombo;

        private Brush _navSelectedBrush;
        private Brush _navHoverBrush;
        private Brush _primaryTextBrush;
        private Brush _secondaryTextBrush;
        private Brush _accentBrush;
        private Brush _successBrush;
        private Brush _tertiaryDotBrush;

        private bool _suppressEvents;
        private bool _previewCapsToggleState = true;
        private int _previewImeCycleIndex;

        public SettingsWindow()
        {
            Title = "Fluent OSD Pro";
            Width = 790;
            Height = 640;
            MinWidth = 560;
            MinHeight = 480;
            WindowStartupLocation = WindowStartupLocation.Manual;
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.CanResize;
            UseLayoutRounding = true;
            SnapsToDevicePixels = true;
            TextOptions.SetTextFormattingMode(this, TextFormattingMode.Ideal);
            TextOptions.SetTextRenderingMode(this, TextRenderingMode.Auto);

            WindowChrome.SetWindowChrome(this, new WindowChrome
            {
                CaptionHeight = 0,
                ResizeBorderThickness = new Thickness(6),
                GlassFrameThickness = WindowChrome.GlassFrameCompleteThickness,
                CornerRadius = new CornerRadius(8),
                UseAeroCaptionButtons = false
            });

            _saveDebounceTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(220)
            };
            _saveDebounceTimer.Tick += (s, e) =>
            {
                _saveDebounceTimer.Stop();
                AppSettings.Current.Save();
            };

            StateChanged += OnWindowStateChanged;
            SizeChanged += (s, e) => ApplyResponsiveNavMode();

            BuildUi();

            Loaded += (s, e) =>
            {
                ApplyResponsiveNavMode();
                UpdateWindowSurfaceClip();
                UpdateContentSurfaceClip();
                TouchpadThreeFingerDragService.LiveContactChanged += OnTouchpadLiveContactChanged;
                TouchpadThreeFingerDragService.SetUiDiagnosticsActive(true);
                CenterOnActiveMonitorAndBringToFront();
            };
        }

        protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
        {
            TouchpadThreeFingerDragService.SetUiDiagnosticsActive(false);
            TouchpadThreeFingerDragService.LiveContactChanged -= OnTouchpadLiveContactChanged;

            if (_saveDebounceTimer.IsEnabled)
            {
                _saveDebounceTimer.Stop();
                AppSettings.Current.Save();
            }
            base.OnClosing(e);
        }

        private void OnWindowStateChanged(object sender, EventArgs e)
        {
            bool max = WindowState == WindowState.Maximized;
            if (_windowFrame != null)
            {
                _windowFrame.CornerRadius = max ? new CornerRadius(0) : new CornerRadius(8);
                _windowFrame.BorderThickness = max ? new Thickness(0) : new Thickness(1);
                _windowFrame.Margin = max ? new Thickness(6) : new Thickness(0);
            }
            if (_maxButtonGlyph != null)
            {
                _maxButtonGlyph.Text = max ? "\uE923" : "\uE922";
            }

            UpdateWindowSurfaceClip();

            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero && Environment.OSVersion.Version.Build >= 22000)
            {
                int pref = max ? DwmwcpDoNotRound : DwmwcpRound;
                DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref pref, sizeof(int));
            }
        }

        private void ApplyResponsiveNavMode()
        {
            if (_navColumn == null || _navPane == null || _navLabels == null)
            {
                return;
            }

            double w = ActualWidth > 0 ? ActualWidth : Width;
            bool compact = w < NavCompactThreshold;

            _navColumn.Width = new GridLength(compact ? NavCompactWidth : NavExpandedWidth);
            _navPane.Margin = compact ? new Thickness(8, 8, 8, 12) : new Thickness(10, 8, 10, 14);

            for (int i = 0; i < _navLabels.Length; i++)
            {
                _navLabels[i].Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
                _navItemGrids[i].ColumnDefinitions[1].Width = compact
                    ? new GridLength(1, GridUnitType.Star)
                    : new GridLength(30);
                _navItemGrids[i].ColumnDefinitions[2].Width = compact
                    ? new GridLength(0)
                    : new GridLength(1, GridUnitType.Star);
            }

            if (_navFooterLabel != null && _navFooter != null && _navFooterDot != null)
            {
                _navFooterLabel.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
                _navFooter.Padding = compact ? new Thickness(0, 10, 0, 10) : new Thickness(10, 8, 10, 8);
                _navFooterDot.Margin = compact ? new Thickness(0) : new Thickness(0, 0, 8, 0);
                if (_navFooter.Child is StackPanel sp)
                {
                    sp.HorizontalAlignment = compact ? HorizontalAlignment.Center : HorizontalAlignment.Left;
                }
            }
        }

        private void UpdateWindowSurfaceClip()
        {
            if (_windowSurface == null || _windowSurface.ActualWidth <= 0 || _windowSurface.ActualHeight <= 0)
            {
                return;
            }
            double r = WindowState == WindowState.Maximized ? 0.0 : 8.0;
            _windowSurface.Clip = new RectangleGeometry(new Rect(0, 0, _windowSurface.ActualWidth, _windowSurface.ActualHeight), r, r);
        }

        private void UpdateContentSurfaceClip()
        {
            if (_contentSurface == null || _contentSurface.ActualWidth <= 0 || _contentSurface.ActualHeight <= 0)
            {
                return;
            }
            double w = _contentSurface.ActualWidth;
            double h = _contentSurface.ActualHeight;
            double radius = Math.Min(7.5, Math.Min(w, h));
            StreamGeometry clip = new StreamGeometry();
            using (StreamGeometryContext ctx = clip.Open())
            {
                ctx.BeginFigure(new Point(0, radius), true, true);
                ctx.ArcTo(new Point(radius, 0), new Size(radius, radius), 0, false, SweepDirection.Clockwise, true, false);
                ctx.LineTo(new Point(w, 0), true, false);
                ctx.LineTo(new Point(w, h), true, false);
                ctx.LineTo(new Point(0, h), true, false);
            }
            clip.Freeze();
            _contentSurface.Clip = clip;
        }

        private void OnTouchpadLiveContactChanged(int contacts, bool isDragging)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() =>
            {
                UpdateTouchpadLivePill(contacts, isDragging);
            }));
        }

        private void UpdateTouchpadLivePill(int contacts, bool isDragging)
        {
            if (_touchpadLiveBadgeText == null || _touchpadLiveDot == null)
            {
                return;
            }

            bool zh = ThemeService.IsSystemChinese();
            bool hasHw = TouchpadThreeFingerDragService.HasTouchpadHardware;
            if (!hasHw)
            {
                _touchpadLiveDot.Fill = _tertiaryDotBrush;
                _touchpadLiveBadgeText.Text = zh ? "等待精确式触控板信号" : "Waiting for Touchpad";
                return;
            }

            if (isDragging)
            {
                _touchpadLiveDot.Fill = _accentBrush;
                _touchpadLiveBadgeText.Text = zh ? "三指拖移激活中 · 3 指" : "Dragging · 3 Fingers";
            }
            else if (contacts > 0)
            {
                _touchpadLiveDot.Fill = _successBrush;
                _touchpadLiveBadgeText.Text = zh ? ("已识别触点 · " + contacts + " 指") : ("Contacts · " + contacts);
            }
            else
            {
                _touchpadLiveDot.Fill = _successBrush;
                _touchpadLiveBadgeText.Text = zh ? "触控板已就绪 · 0 指" : "Touchpad Ready · 0";
            }
        }

        public void RefreshThemeAndLanguage()
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            BuildUi();
            ApplyResponsiveNavMode();
            if (hwnd != IntPtr.Zero)
            {
                ApplyDwmBackdrop(hwnd, ThemeService.IsSystemDarkTheme());
            }
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            try
            {
                IntPtr hwnd = new WindowInteropHelper(this).Handle;
                if (hwnd != IntPtr.Zero)
                {
                    HwndSource source = HwndSource.FromHwnd(hwnd);
                    source?.AddHook(SettingsWindowHook);
                    ApplyDwmBackdrop(hwnd, ThemeService.IsSystemDarkTheme());
                }
            }
            catch
            {
            }
        }

        private void ApplyDwmBackdrop(IntPtr hwnd, bool isDark)
        {
            try
            {
                int dark = isDark ? 1 : 0;
                DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref dark, sizeof(int));

                if (Environment.OSVersion.Version.Build >= 22000)
                {
                    int round = WindowState == WindowState.Maximized ? DwmwcpDoNotRound : DwmwcpRound;
                    DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref round, sizeof(int));
                }

                Color solidCanvas = isDark ? Color.FromRgb(0x20, 0x20, 0x20) : Color.FromRgb(0xF3, 0xF3, 0xF3);
                if (Environment.OSVersion.Version.Build >= 22621 &&
                    DwmIsCompositionEnabled(out bool comp) == 0 && comp)
                {
                    HwndSource src = HwndSource.FromHwnd(hwnd);
                    if (src?.CompositionTarget != null)
                    {
                        src.CompositionTarget.BackgroundColor = Colors.Transparent;
                    }

                    int mica = MicaBackdrop;
                    if (DwmSetWindowAttribute(hwnd, DwmwaSystemBackdropType, ref mica, sizeof(int)) == 0 &&
                        DwmGetWindowAttribute(hwnd, DwmwaSystemBackdropType, out int actual, sizeof(int)) == 0 &&
                        actual == MicaBackdrop)
                    {
                        SolidColorBrush tint = new SolidColorBrush(Color.FromArgb(BackdropTintAlpha, solidCanvas.R, solidCanvas.G, solidCanvas.B));
                        tint.Freeze();
                        Background = tint;
                        return;
                    }
                }

                SolidColorBrush fallback = new SolidColorBrush(solidCanvas);
                fallback.Freeze();
                Background = fallback;
            }
            catch
            {
            }
        }

        private IntPtr SettingsWindowHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == WmDisplayChange || msg == WmDpiChanged)
            {
                Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(UpdateMaxHeightForCurrentMonitor));
            }
            return IntPtr.Zero;
        }

        private void UpdateMaxHeightForCurrentMonitor()
        {
            try
            {
                System.Drawing.Point pt = System.Windows.Forms.Cursor.Position;
                OsdPlacementService.GetMonitorGeometryFromPhysicalPoint(
                    pt.X,
                    pt.Y,
                    out _,
                    out OsdPlacementService.Win32Rect waPx,
                    out _,
                    out double dpiY);
                double waHeightDip = Math.Max(480.0, ((waPx.Bottom - waPx.Top) / dpiY) - 24.0);
                MaxHeight = waHeightDip;
            }
            catch
            {
            }
        }

        public void CenterOnActiveMonitorAndBringToFront()
        {
            try
            {
                System.Drawing.Point pt = System.Windows.Forms.Cursor.Position;
                OsdPlacementService.GetMonitorGeometryFromPhysicalPoint(
                    pt.X,
                    pt.Y,
                    out _,
                    out OsdPlacementService.Win32Rect waPx,
                    out double dpiX,
                    out double dpiY);

                double waHeightDip = Math.Max(480.0, ((waPx.Bottom - waPx.Top) / dpiY) - 24.0);
                MaxHeight = waHeightDip;
                if (Height > waHeightDip)
                {
                    Height = waHeightDip;
                }
                UpdateLayout();

                double w = ActualWidth > 0 ? ActualWidth : Width;
                double h = ActualHeight > 0 ? ActualHeight : Height;

                int wPx = Math.Max(1, (int)Math.Round(w * dpiX));
                int hPx = Math.Max(1, (int)Math.Round(h * dpiY));
                int waWidthPx = Math.Max(1, waPx.Right - waPx.Left);
                int waHeightPx = Math.Max(1, waPx.Bottom - waPx.Top);

                int targetLeftPx = waPx.Left + Math.Max(0, (waWidthPx - wPx) / 2);
                int targetTopPx = waPx.Top + Math.Max(0, (waHeightPx - hPx) / 2);

                IntPtr hwnd = new WindowInteropHelper(this).Handle;
                if (hwnd != IntPtr.Zero)
                {
                    SetWindowPos(hwnd, IntPtr.Zero, targetLeftPx, targetTopPx, 0, 0, SwpNoSize | SwpNoZOrder | SwpNoActivate);
                }
                else
                {
                    Left = targetLeftPx / dpiX;
                    Top = targetTopPx / dpiY;
                }

                Topmost = true;
                Activate();
                Focus();
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    Topmost = false;
                }), DispatcherPriority.ApplicationIdle);
            }
            catch
            {
            }
        }

        public void SyncFromCurrentSettings()
        {
            _suppressEvents = true;
            try
            {
                AppSettings s = AppSettings.Current;
                bool zh = ThemeService.IsSystemChinese();

                if (_imeToggle != null) _imeToggle.IsChecked = s.ImeFlyoutEnabled;
                if (_focusBadgeToggle != null) _focusBadgeToggle.IsChecked = s.FocusCaretBadgeEnabled;
                if (_capsToggle != null) _capsToggle.IsChecked = s.CapsLockFlyoutEnabled;
                if (_wallpaperColorToggle != null) _wallpaperColorToggle.IsChecked = s.WallpaperColorSyncEnabled;

                if (_scaleSlider != null) _scaleSlider.Value = s.OsdScalePercent;
                if (_scaleValueText != null) _scaleValueText.Text = s.OsdScalePercent + "%";

                if (_durationSlider != null) _durationSlider.Value = s.OsdDisplayDurationMs;
                if (_durationValueText != null) _durationValueText.Text = FormatDurationSeconds(s.OsdDisplayDurationMs, zh);

                if (_transparencySlider != null) _transparencySlider.Value = s.OsdTransparency;
                if (_transparencyValueText != null) _transparencyValueText.Text = s.OsdTransparency + "%";

                SelectComboByTag(_animStyleCombo, s.StatusOsdAnimationStyle);
                SelectComboByTag(_positionCombo, s.StatusOsdPosition);
                SelectComboByTag(_caretRelativeCombo, s.CaretRelativePos);
                SelectComboByTag(_accentSourceCombo, s.AccentSource);
                SelectComboByTag(_badgeColorModeCombo, s.BadgeColorMode);
                SelectComboByTag(_chineseGlyphCombo, s.ChineseBadgeGlyph);
                UpdateCaretRelativeCardState(s.StatusOsdPosition);

                if (_touchpadToggle != null) _touchpadToggle.IsChecked = Program.IsThreeFingerDragEnabled;
                if (_touchpadSensSlider != null) _touchpadSensSlider.Value = s.ThreeFingerDragSensitivity;
                if (_touchpadSensValueText != null) _touchpadSensValueText.Text = s.ThreeFingerDragSensitivity + "%";
                SelectComboByTag(_touchpadReleaseCombo, s.ThreeFingerReleaseMode);

                if (_guardToggle != null) _guardToggle.IsChecked = Program.IsGuardEnabled;
                SelectComboByTag(_boundaryCombo, s.BoundaryFeedbackStyle);

                if (_autoStartToggle != null) _autoStartToggle.IsChecked = AutoStartManager.IsAutoStartEnabled();
                SelectComboByTag(_languageCombo, s.Language);

                UpdateTouchpadLivePill(TouchpadThreeFingerDragService.CurrentContactCount, false);
            }
            finally
            {
                _suppressEvents = false;
            }
        }

        private static void SelectComboByTag<T>(ComboBox combo, T target)
        {
            if (combo == null) return;
            for (int i = 0; i < combo.Items.Count; i++)
            {
                if (combo.Items[i] is ComboBoxItem item && item.Tag is T val && Equals(val, target))
                {
                    combo.SelectedIndex = i;
                    break;
                }
            }
        }

        private static string FormatDurationSeconds(int ms, bool zh)
        {
            double sec = ms / 1000.0;
            return sec.ToString("0.0") + (zh ? " 秒" : "s");
        }

        private void AnimateNavIconHover(int index, double targetScale)
        {
            if (!IsLoaded || !SystemParameters.ClientAreaAnimation || _navIconScales == null) return;
            ScaleTransform sc = _navIconScales[index];
            DoubleAnimation anim = new DoubleAnimation(targetScale, TimeSpan.FromMilliseconds(140))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            sc.BeginAnimation(ScaleTransform.ScaleXProperty, anim);
            sc.BeginAnimation(ScaleTransform.ScaleYProperty, anim);
        }

        private void SelectNavPage(int index, bool animateTransition)
        {
            if (_pages == null || index < 0 || index >= _pages.Length)
            {
                return;
            }

            int prevIndex = _selectedNavIndex;
            _selectedNavIndex = index;

            for (int i = 0; i < _pages.Length; i++)
            {
                bool active = i == index;
                _pages[i].Visibility = active ? Visibility.Visible : Visibility.Collapsed;
                _navItemBorders[i].Background = active ? _navSelectedBrush : Brushes.Transparent;
                _navIndicators[i].Visibility = active ? Visibility.Visible : Visibility.Hidden;
                _navIcons[i].Foreground = active ? _accentBrush : _primaryTextBrush;
                _navLabels[i].Foreground = active ? _primaryTextBrush : _secondaryTextBrush;
                _navLabels[i].FontWeight = active ? FontWeights.Medium : FontWeights.Normal;
            }

            if (!animateTransition || !IsLoaded || !SystemParameters.ClientAreaAnimation || prevIndex == index)
            {
                return;
            }

            // 1. Selected Nav Icon BackEase rebound (HomeVPN MainWindow.xaml.cs style)
            ScaleTransform currIconScale = _navIconScales[index];
            DoubleAnimation rebound = new DoubleAnimation(0.82, 1.0, TimeSpan.FromMilliseconds(220))
            {
                EasingFunction = new BackEase { Amplitude = 0.36, EasingMode = EasingMode.EaseOut }
            };
            currIconScale.BeginAnimation(ScaleTransform.ScaleXProperty, rebound);
            currIconScale.BeginAnimation(ScaleTransform.ScaleYProperty, rebound);

            // 2. Microsoft Store / WinUI 3 NavigationView cross-item stretching Pill indicator
            double fromY = (prevIndex - index) * 42.0;
            try
            {
                if (_navItemBorders[prevIndex].IsLoaded && _navItemBorders[index].IsLoaded)
                {
                    fromY = _navItemBorders[prevIndex].TranslatePoint(new Point(0, 0), _navItemBorders[index]).Y;
                }
            }
            catch
            {
            }

            TranslateTransform pillTrans = _navIndicatorTranslates[index];
            ScaleTransform pillScale = _navIndicatorScales[index];

            pillTrans.BeginAnimation(
                TranslateTransform.YProperty,
                new DoubleAnimation(fromY, 0.0, TimeSpan.FromMilliseconds(230))
                {
                    EasingFunction = new QuarticEase { EasingMode = EasingMode.EaseOut }
                });

            DoubleAnimationUsingKeyFrames stretchAnim = new DoubleAnimationUsingKeyFrames
            {
                Duration = TimeSpan.FromMilliseconds(230)
            };
            stretchAnim.KeyFrames.Add(new EasingDoubleKeyFrame(1.0, KeyTime.FromPercent(0.0)));
            stretchAnim.KeyFrames.Add(new EasingDoubleKeyFrame(1.85, KeyTime.FromPercent(0.35), new SineEase { EasingMode = EasingMode.EaseOut }));
            stretchAnim.KeyFrames.Add(new EasingDoubleKeyFrame(1.0, KeyTime.FromPercent(1.0), new CubicEase { EasingMode = EasingMode.EaseOut }));
            pillScale.BeginAnimation(ScaleTransform.ScaleYProperty, stretchAnim);

            // 3. Directional WinUI 3 Page Entrance Transition (vertical glide + optical fade)
            Grid activePage = _pages[index];
            TranslateTransform pageTrans = _pageTranslates[index];
            double slideFromY = index > prevIndex ? 16.0 : -16.0;

            pageTrans.BeginAnimation(
                TranslateTransform.YProperty,
                new DoubleAnimation(slideFromY, 0.0, TimeSpan.FromMilliseconds(210))
                {
                    EasingFunction = new QuarticEase { EasingMode = EasingMode.EaseOut }
                });
            activePage.BeginAnimation(
                UIElement.OpacityProperty,
                new DoubleAnimation(0.24, 1.0, TimeSpan.FromMilliseconds(150))
                {
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                });
        }

        private void ApplyThinScrollBarResource(bool isDark)
        {
            string thumbNormalHex = isDark ? "#52FFFFFF" : "#44000000";
            string thumbHoverHex = isDark ? "#88FFFFFF" : "#78000000";

            string sbXaml =
                "<Style xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' " +
                "xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml' TargetType='ScrollBar'>" +
                "<Setter Property='Stylus.IsFlicksEnabled' Value='False'/>" +
                "<Setter Property='Width' Value='6'/>" +
                "<Setter Property='MinWidth' Value='6'/>" +
                "<Setter Property='Margin' Value='2,4,3,4'/>" +
                "<Setter Property='Background' Value='Transparent'/>" +
                "<Setter Property='Template'>" +
                "<Setter.Value>" +
                "<ControlTemplate TargetType='ScrollBar'>" +
                "<Grid Background='Transparent' Width='6'>" +
                "<Track x:Name='PART_Track' IsDirectionReversed='True'>" +
                "<Track.DecreaseRepeatButton>" +
                "<RepeatButton Command='ScrollBar.PageUpCommand' Opacity='0' Focusable='False' IsTabStop='False'/>" +
                "</Track.DecreaseRepeatButton>" +
                "<Track.Thumb>" +
                "<Thumb Focusable='False'>" +
                "<Thumb.Template>" +
                "<ControlTemplate TargetType='Thumb'>" +
                "<Border x:Name='ThumbPill' Background='" + thumbNormalHex + "' CornerRadius='3' Width='3.5' HorizontalAlignment='Right'/>" +
                "<ControlTemplate.Triggers>" +
                "<Trigger Property='IsMouseOver' Value='True'>" +
                "<Setter TargetName='ThumbPill' Property='Background' Value='" + thumbHoverHex + "'/>" +
                "<Setter TargetName='ThumbPill' Property='Width' Value='5.5'/>" +
                "</Trigger>" +
                "<Trigger Property='IsDragging' Value='True'>" +
                "<Setter TargetName='ThumbPill' Property='Background' Value='" + thumbHoverHex + "'/>" +
                "<Setter TargetName='ThumbPill' Property='Width' Value='5.5'/>" +
                "</Trigger>" +
                "</ControlTemplate.Triggers>" +
                "</ControlTemplate>" +
                "</Thumb.Template>" +
                "</Thumb>" +
                "</Track.Thumb>" +
                "<Track.IncreaseRepeatButton>" +
                "<RepeatButton Command='ScrollBar.PageDownCommand' Opacity='0' Focusable='False' IsTabStop='False'/>" +
                "</Track.IncreaseRepeatButton>" +
                "</Track>" +
                "</Grid>" +
                "</ControlTemplate>" +
                "</Setter.Value>" +
                "</Setter>" +
                "</Style>";

            Style thinScrollBarStyle = (Style)System.Windows.Markup.XamlReader.Parse(sbXaml);
            Resources[typeof(ScrollBar)] = thinScrollBarStyle;
        }

        private void BuildUi()
        {
            bool isDark = ThemeService.IsSystemDarkTheme();
            bool zh = ThemeService.IsSystemChinese();

            ApplyThinScrollBarResource(isDark);

            // HomeVPN (ZeroTierHome) & WinUI 3 color tokens
            Color canvasColor = isDark ? Color.FromRgb(0x20, 0x20, 0x20) : Color.FromRgb(0xF3, 0xF3, 0xF3);
            Color layerColor = isDark ? Color.FromArgb(0x10, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x80, 0xFF, 0xFF, 0xFF);
            Color cardColor = isDark ? Color.FromArgb(0x12, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0xB8, 0xFF, 0xFF, 0xFF);
            Color cardHoverColor = isDark ? Color.FromArgb(0x19, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0xDC, 0xFF, 0xFF, 0xFF);
            Color cardStrokeColor = isDark ? Color.FromArgb(0x1A, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x14, 0x00, 0x00, 0x00);
            Color controlStrokeColor = isDark ? Color.FromArgb(0x20, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x1F, 0x00, 0x00, 0x00);
            Color dividerColor = isDark ? Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x14, 0x00, 0x00, 0x00);
            Color primaryColor = isDark ? Color.FromRgb(0xFF, 0xFF, 0xFF) : Color.FromArgb(0xE4, 0x00, 0x00, 0x00);
            Color secondaryColor = isDark ? Color.FromArgb(0xC8, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x9E, 0x00, 0x00, 0x00);
            Color accentColor = isDark ? Color.FromRgb(0x4C, 0xC2, 0xFF) : Color.FromRgb(0x00, 0x5F, 0xB8);
            Color navSelectedColor = isDark ? Color.FromArgb(0x14, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x0A, 0x00, 0x00, 0x00);
            Color navHoverColor = isDark ? Color.FromArgb(0x10, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x07, 0x00, 0x00, 0x00);
            Color infoBgColor = isDark ? Color.FromArgb(0x16, 0x4C, 0xC2, 0xFF) : Color.FromArgb(0x14, 0x00, 0x5F, 0xB8);
            Color successColor = isDark ? Color.FromRgb(0x6C, 0xCB, 0x5F) : Color.FromRgb(0x0F, 0x7B, 0x0F);

            Background = new SolidColorBrush(canvasColor);
            _primaryTextBrush = FrozenBrush(primaryColor);
            _secondaryTextBrush = FrozenBrush(secondaryColor);
            _accentBrush = FrozenBrush(accentColor);
            _navSelectedBrush = FrozenBrush(navSelectedColor);
            _navHoverBrush = FrozenBrush(navHoverColor);
            _successBrush = FrozenBrush(successColor);
            _tertiaryDotBrush = FrozenBrush(isDark ? Color.FromArgb(0x70, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x60, 0x00, 0x00, 0x00));

            Brush layerBrush = FrozenBrush(layerColor);
            Brush cardBrush = FrozenBrush(cardColor);
            Brush cardHoverBrush = FrozenBrush(cardHoverColor);
            Brush cardStrokeBrush = FrozenBrush(cardStrokeColor);
            Brush controlStrokeBrush = FrozenBrush(controlStrokeColor);
            Brush dividerBrush = FrozenBrush(dividerColor);
            Brush infoBgBrush = FrozenBrush(infoBgColor);

            FontFamily bodyFont = new FontFamily("HarmonyOS Sans SC, Segoe UI Variable Text, Microsoft YaHei UI, Segoe UI");
            FontFamily iconFont = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets");
            FontFamily monoFont = new FontFamily("Cascadia Mono, Consolas, Microsoft YaHei UI");
            FontFamily = bodyFont;
            Foreground = _primaryTextBrush;

            _windowSurface = new Grid();
            _windowSurface.SizeChanged += (s, e) => UpdateWindowSurfaceClip();

            _windowFrame = new Border
            {
                BorderBrush = controlStrokeBrush,
                BorderThickness = WindowState == WindowState.Maximized ? new Thickness(0) : new Thickness(1),
                CornerRadius = WindowState == WindowState.Maximized ? new CornerRadius(0) : new CornerRadius(8)
            };

            Grid shellGrid = new Grid();
            shellGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(40) });
            shellGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

            // 1. Fused TitleBarRow
            Grid titleBar = new Grid
            {
                Background = Brushes.Transparent
            };
            titleBar.PreviewMouseLeftButtonDown += (s, e) =>
            {
                if (IsInsideButton(e.OriginalSource as DependencyObject))
                {
                    return;
                }
                if (e.ClickCount == 2)
                {
                    WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
                    return;
                }
                if (e.ChangedButton == MouseButton.Left && Mouse.LeftButton == MouseButtonState.Pressed)
                {
                    try { DragMove(); } catch { }
                }
            };

            StackPanel titleLeft = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Margin = new Thickness(14, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false
            };

            LinearGradientBrush appBadgeGrad = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(1, 1)
            };
            appBadgeGrad.GradientStops.Add(new GradientStop(Color.FromRgb(0x2B, 0x88, 0xFF), 0.0));
            appBadgeGrad.GradientStops.Add(new GradientStop(Color.FromRgb(0x6A, 0x4C, 0xFF), 1.0));

            Border appBadge = new Border
            {
                Width = 16,
                Height = 16,
                CornerRadius = new CornerRadius(4),
                Background = appBadgeGrad,
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = "\uE7F5",
                    FontFamily = iconFont,
                    FontSize = 9.5,
                    Foreground = Brushes.White,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
            titleLeft.Children.Add(appBadge);
            titleLeft.Children.Add(new TextBlock
            {
                Text = "Fluent OSD Pro",
                FontSize = 12,
                FontWeight = FontWeights.Normal,
                Foreground = _primaryTextBrush,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 0, 0)
            });
            titleBar.Children.Add(titleLeft);

            StackPanel captionBtns = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top
            };
            captionBtns.Children.Add(CreateCaptionButton("\uE921", iconFont, isDark, false, out _, () => WindowState = WindowState.Minimized));
            captionBtns.Children.Add(CreateCaptionButton(WindowState == WindowState.Maximized ? "\uE923" : "\uE922", iconFont, isDark, false, out _maxButtonGlyph, () =>
            {
                WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
            }));
            captionBtns.Children.Add(CreateCaptionButton("\uE8BB", iconFont, isDark, true, out _, Close));
            titleBar.Children.Add(captionBtns);

            Grid.SetRow(titleBar, 0);
            shellGrid.Children.Add(titleBar);

            // 2. Main Body: Responsive Left Navigation + Right ContentFrame
            Grid bodyGrid = new Grid();
            _navColumn = new ColumnDefinition { Width = new GridLength(NavExpandedWidth) };
            bodyGrid.ColumnDefinitions.Add(_navColumn);
            bodyGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            _navPane = new DockPanel
            {
                Margin = new Thickness(10, 8, 10, 14)
            };

            _navFooter = new Border
            {
                CornerRadius = new CornerRadius(7),
                Padding = new Thickness(10, 8, 10, 8),
                Background = _navSelectedBrush,
                ToolTip = Program.IsProcessElevated()
                    ? (zh ? "管理员 UIPI 权限已激活" : "Administrator UIPI Active")
                    : (zh ? "标准权限运行中" : "Standard Mode")
            };
            DockPanel.SetDock(_navFooter, Dock.Bottom);
            StackPanel navFooterStack = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            _navFooterDot = new Ellipse
            {
                Width = 7,
                Height = 7,
                Fill = Program.IsProcessElevated() ? _successBrush : _accentBrush,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 0)
            };
            _navFooterLabel = new TextBlock
            {
                Text = Program.IsProcessElevated()
                    ? (zh ? "管理员权限 · 已就绪" : "Admin UIPI · Active")
                    : (zh ? "标准权限运行中" : "Standard Mode"),
                FontSize = 11.5,
                Foreground = _secondaryTextBrush,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            navFooterStack.Children.Add(_navFooterDot);
            navFooterStack.Children.Add(_navFooterLabel);
            _navFooter.Child = navFooterStack;
            _navPane.Children.Add(_navFooter);

            string[] navGlyphs = new[] { "\uE7F5", "\uE8B0", "\uE7F4", "\uE713" };
            string[] navTitles = zh
                ? new[] { "状态浮窗", "触控板三指", "远程与桌面", "通用与关于" }
                : new[] { "OSD Flyouts", "Touchpad Drag", "Remote & Guard", "General & About" };

            _navItemBorders = new Border[4];
            _navItemGrids = new Grid[4];
            _navIndicators = new Border[4];
            _navIndicatorScales = new ScaleTransform[4];
            _navIndicatorTranslates = new TranslateTransform[4];
            _navIcons = new TextBlock[4];
            _navIconScales = new ScaleTransform[4];
            _navLabels = new TextBlock[4];

            StackPanel navStack = new StackPanel { Orientation = Orientation.Vertical };
            for (int i = 0; i < 4; i++)
            {
                int capturedIdx = i;
                Border itemBorder = new Border
                {
                    Height = 36,
                    CornerRadius = new CornerRadius(7),
                    Margin = new Thickness(0, 2, 0, 2),
                    Background = Brushes.Transparent,
                    Cursor = Cursors.Hand,
                    ToolTip = navTitles[i]
                };

                Grid itemGrid = new Grid();
                itemGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
                itemGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(30) });
                itemGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                ScaleTransform pillScale = new ScaleTransform(1.0, 1.0);
                TranslateTransform pillTrans = new TranslateTransform(0.0, 0.0);
                TransformGroup pillTg = new TransformGroup();
                pillTg.Children.Add(pillScale);
                pillTg.Children.Add(pillTrans);

                Border pill = new Border
                {
                    Width = 3,
                    Height = 16,
                    CornerRadius = new CornerRadius(1.5),
                    Background = _accentBrush,
                    HorizontalAlignment = HorizontalAlignment.Left,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(1, 0, 0, 0),
                    RenderTransformOrigin = new Point(0.5, 0.5),
                    RenderTransform = pillTg,
                    Visibility = Visibility.Hidden
                };
                Grid.SetColumn(pill, 0);
                itemGrid.Children.Add(pill);

                ScaleTransform iconScale = new ScaleTransform(1.0, 1.0);
                TextBlock iconTb = new TextBlock
                {
                    Text = navGlyphs[i],
                    FontFamily = iconFont,
                    FontSize = 15.5,
                    Width = 20,
                    TextAlignment = TextAlignment.Center,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    Foreground = _primaryTextBrush,
                    RenderTransformOrigin = new Point(0.5, 0.5),
                    RenderTransform = iconScale
                };
                Grid.SetColumn(iconTb, 1);
                itemGrid.Children.Add(iconTb);

                TextBlock labelTb = new TextBlock
                {
                    Text = navTitles[i],
                    FontSize = 13.5,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(6, 0, 8, 0),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    Foreground = _secondaryTextBrush
                };
                Grid.SetColumn(labelTb, 2);
                itemGrid.Children.Add(labelTb);

                itemBorder.Child = itemGrid;
                itemBorder.MouseEnter += (s, e) =>
                {
                    if (_selectedNavIndex != capturedIdx) itemBorder.Background = _navHoverBrush;
                    AnimateNavIconHover(capturedIdx, 1.09);
                };
                itemBorder.MouseLeave += (s, e) =>
                {
                    if (_selectedNavIndex != capturedIdx) itemBorder.Background = Brushes.Transparent;
                    AnimateNavIconHover(capturedIdx, 1.0);
                };
                itemBorder.MouseLeftButtonUp += (s, e) => SelectNavPage(capturedIdx, animateTransition: true);

                _navItemBorders[i] = itemBorder;
                _navItemGrids[i] = itemGrid;
                _navIndicators[i] = pill;
                _navIndicatorScales[i] = pillScale;
                _navIndicatorTranslates[i] = pillTrans;
                _navIcons[i] = iconTb;
                _navIconScales[i] = iconScale;
                _navLabels[i] = labelTb;
                navStack.Children.Add(itemBorder);
            }
            _navPane.Children.Add(navStack);
            Grid.SetColumn(_navPane, 0);
            bodyGrid.Children.Add(_navPane);

            // Right ContentFrame with top-left rounded arc clip
            Border contentFrame = new Border
            {
                Background = layerBrush,
                BorderBrush = cardStrokeBrush,
                BorderThickness = new Thickness(1, 1, 0, 0),
                CornerRadius = new CornerRadius(8, 0, 0, 0)
            };

            _contentSurface = new Grid();
            _contentSurface.SizeChanged += (s, e) => UpdateContentSurfaceClip();

            _pages = new[]
            {
                BuildOsdFlyoutsPage(zh, isDark, iconFont, cardBrush, cardHoverBrush, cardStrokeBrush, dividerBrush, accentColor),
                BuildTouchpadPage(zh, isDark, iconFont, monoFont, cardBrush, cardHoverBrush, cardStrokeBrush, infoBgBrush, accentColor),
                BuildRemoteDesktopPage(zh, isDark, iconFont, cardBrush, cardHoverBrush, cardStrokeBrush),
                BuildGeneralAboutPage(zh, isDark, iconFont, monoFont, cardBrush, cardHoverBrush, cardStrokeBrush, accentColor)
            };

            _pageTranslates = new TranslateTransform[_pages.Length];
            for (int i = 0; i < _pages.Length; i++)
            {
                TranslateTransform pt = new TranslateTransform(0.0, 0.0);
                _pages[i].RenderTransform = pt;
                _pageTranslates[i] = pt;
                _contentSurface.Children.Add(_pages[i]);
            }

            contentFrame.Child = _contentSurface;
            Grid.SetColumn(contentFrame, 1);
            bodyGrid.Children.Add(contentFrame);

            Grid.SetRow(bodyGrid, 1);
            shellGrid.Children.Add(bodyGrid);

            _windowFrame.Child = shellGrid;
            _windowSurface.Children.Add(_windowFrame);
            Content = _windowSurface;

            SelectNavPage(_selectedNavIndex, animateTransition: false);
            SyncFromCurrentSettings();
        }

        private static bool IsInsideButton(DependencyObject node)
        {
            while (node != null && !(node is ButtonBase))
            {
                node = VisualTreeHelper.GetParent(node);
            }
            return node != null;
        }

        private Grid BuildOsdFlyoutsPage(
            bool zh,
            bool isDark,
            FontFamily iconFont,
            Brush cardBrush,
            Brush cardHoverBrush,
            Brush cardStrokeBrush,
            Brush dividerBrush,
            Color accentColor)
        {
            Grid page = new Grid();
            page.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            page.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            StackPanel content = new StackPanel { Margin = new Thickness(30, 22, 26, 18) };
            AddPageHeader(
                content,
                zh ? "状态浮窗" : "OSD Flyouts",
                zh ? "定制光标跟随输入法胶囊、大写锁定与音量浮窗的尺寸、停留时长及 120Hz 微交互动效" : "Customize Caret IME, CapsLock, and Volume flyout scale, duration, and 120Hz motion");

            AddSectionHeader(content, zh ? "显示开关" : "Indicators");

            content.Children.Add(CreateToggleSettingCard(
                "\uE8C1", iconFont,
                zh ? "输入法状态提示浮窗" : "IME Status Flyout",
                zh ? "主动按键切换中英文或日文模式时显示胶囊提示" : "Show Fluent capsule when toggling Chinese/English/Japanese input modes",
                isDark, cardBrush, cardHoverBrush, cardStrokeBrush, accentColor,
                out _imeToggle,
                val =>
                {
                    AppSettings.Current.ImeFlyoutEnabled = val;
                    AppSettings.Current.Save();
                    Program.EnsureKeyboardHookState("SettingsToggleImeFlyout");
                }));

            content.Children.Add(CreateToggleSettingCard(
                "\uE932", iconFont,
                zh ? "聚焦输入框迷你方块提示 (macOS 风格)" : "Focus Caret Mini Badge (macOS Style)",
                zh ? "点入或切至可定位光标的输入框时在光标旁轻显单字小方块，开始打字立即隐藏；无明确光标时保持静默" : "Show a compact single-glyph badge near the caret when focusing a text input, auto-hiding on typing",
                isDark, cardBrush, cardHoverBrush, cardStrokeBrush, accentColor,
                out _focusBadgeToggle,
                val =>
                {
                    AppSettings.Current.FocusCaretBadgeEnabled = val;
                    AppSettings.Current.Save();
                }));

            content.Children.Add(CreateToggleSettingCard(
                "\uE72E", iconFont,
                zh ? "大写锁定状态提示浮窗" : "CapsLock Status Flyout",
                zh ? "按下 CapsLock 键时展示动态矢量锁扣开合动画" : "Show animated vector lock indicator when toggling Caps Lock",
                isDark, cardBrush, cardHoverBrush, cardStrokeBrush, accentColor,
                out _capsToggle,
                val =>
                {
                    AppSettings.Current.CapsLockFlyoutEnabled = val;
                    AppSettings.Current.Save();
                    Program.EnsureKeyboardHookState("SettingsToggleCapsLock");
                }));

            AddSectionHeader(content, zh ? "尺寸、停留时长与外观" : "Size, Duration & Appearance");

            content.Children.Add(CreateSliderSettingCard(
                "\uE740", iconFont,
                zh ? "输入法 / 大写锁定浮窗放大比例" : "IME & CapsLock OSD Scale",
                zh ? "矢量无损放大胶囊、字号与徽标尺寸（默认 135%，拖动滑块实时预览大小）" : "Crisp vector scaling for capsule, badge, and text (default 135%, live preview)",
                80, 200, 5, AppSettings.Current.OsdScalePercent + "%",
                isDark, cardBrush, cardHoverBrush, cardStrokeBrush, accentColor,
                out _scaleSlider, out _scaleValueText,
                val =>
                {
                    int snapped = ((int)Math.Round(val / 5.0)) * 5;
                    if (_scaleValueText != null) _scaleValueText.Text = snapped + "%";
                    if (_suppressEvents) return;
                    if (AppSettings.Current.OsdScalePercent != snapped)
                    {
                        AppSettings.Current.OsdScalePercent = snapped;
                        QueueDebouncedSave();
                        Program.ShowImePreview(0);
                    }
                }));

            content.Children.Add(CreateSliderSettingCard(
                "\uE823", iconFont,
                zh ? "浮窗显示停留时长" : "OSD Display Duration",
                zh ? "提示弹出后保持可见的时间（0.8 秒 ~ 3.5 秒，默认延长至 1.8 秒）" : "How long the status capsule remains visible before fading out (default 1.8s)",
                800, 3500, 100, FormatDurationSeconds(AppSettings.Current.OsdDisplayDurationMs, zh),
                isDark, cardBrush, cardHoverBrush, cardStrokeBrush, accentColor,
                out _durationSlider, out _durationValueText,
                val =>
                {
                    int snapped = ((int)Math.Round(val / 100.0)) * 100;
                    if (_durationValueText != null) _durationValueText.Text = FormatDurationSeconds(snapped, zh);
                    if (_suppressEvents) return;
                    if (AppSettings.Current.OsdDisplayDurationMs != snapped)
                    {
                        AppSettings.Current.OsdDisplayDurationMs = snapped;
                        QueueDebouncedSave();
                        Program.ShowImePreview(0);
                    }
                }));

            content.Children.Add(CreateSliderSettingCard(
                "\uE790", iconFont,
                zh ? "亚克力毛玻璃透明度" : "Acrylic Background Transparency",
                zh ? "无级调节音量与状态浮窗的背景通透度（0% 不透明实色 ~ 100% 全透模糊）" : "Adjust DWM acrylic backdrop transparency from 0% opaque to 100% clear blur",
                0, 100, 1, AppSettings.Current.OsdTransparency + "%",
                isDark, cardBrush, cardHoverBrush, cardStrokeBrush, accentColor,
                out _transparencySlider, out _transparencyValueText,
                val =>
                {
                    int rounded = (int)Math.Round(val);
                    if (_transparencyValueText != null) _transparencyValueText.Text = rounded + "%";
                    if (_suppressEvents) return;
                    if (AppSettings.Current.OsdTransparency != rounded)
                    {
                        AppSettings.Current.OsdTransparency = rounded;
                        QueueDebouncedSave();
                        TaskbarMicaSync.NotifyTransparencyChanged();
                        Program.ShowImePreview(0);
                    }
                }));

            _positionCombo = CreateThemedComboBox(isDark, accentColor, 212);
            _positionCombo.Items.Add(CreateThemedComboBoxItem(zh ? "跟随输入光标 (小方块)" : "Follow Text Caret (Mini Badge)", OsdPosition.FollowCursor, isDark, accentColor));
            _positionCombo.Items.Add(CreateThemedComboBoxItem(zh ? "屏幕底部居中 (同音量)" : "Screen - Bottom Center", OsdPosition.SameAsVolume, isDark, accentColor));
            _positionCombo.Items.Add(CreateThemedComboBoxItem(zh ? "屏幕顶部居中" : "Screen - Top Center", OsdPosition.TopCenter, isDark, accentColor));
            _positionCombo.Items.Add(CreateThemedComboBoxItem(zh ? "屏幕左上角" : "Screen - Top Left", OsdPosition.TopLeft, isDark, accentColor));
            _positionCombo.Items.Add(CreateThemedComboBoxItem(zh ? "屏幕右上角" : "Screen - Top Right", OsdPosition.TopRight, isDark, accentColor));
            _positionCombo.Items.Add(CreateThemedComboBoxItem(zh ? "屏幕左下角" : "Screen - Bottom Left", OsdPosition.BottomLeft, isDark, accentColor));
            _positionCombo.Items.Add(CreateThemedComboBoxItem(zh ? "屏幕右下角" : "Screen - Bottom Right", OsdPosition.BottomRight, isDark, accentColor));
            _positionCombo.SelectionChanged += (s, e) =>
            {
                if (_suppressEvents) return;
                if (_positionCombo.SelectedItem is ComboBoxItem item && item.Tag is OsdPosition pos)
                {
                    AppSettings.Current.StatusOsdPosition = pos;
                    AppSettings.Current.Save();
                    UpdateCaretRelativeCardState(pos);
                    Program.ShowImePreview(0);
                }
            };
            content.Children.Add(CreateControlSettingCard(
                "\uE81D", iconFont,
                zh ? "输入法 / 大写锁定浮窗位置" : "Status Flyout Position",
                zh ? "选「跟随输入光标」启用光标迷你小方块；选其他屏幕方位则固定显示为完整胶囊" : "Use 'Follow Text Caret' for the cursor mini badge, or pin a wide capsule to a screen edge",
                _positionCombo, cardBrush, cardHoverBrush, cardStrokeBrush));

            _caretRelativeCombo = CreateThemedComboBox(isDark, accentColor, 212);
            _caretRelativeCombo.Items.Add(CreateThemedComboBoxItem(zh ? "光标右上方 (默认)" : "Caret - Top-Right (Default)", CaretRelativePosition.TopRight, isDark, accentColor));
            _caretRelativeCombo.Items.Add(CreateThemedComboBoxItem(zh ? "光标正上方 (上居中)" : "Caret - Top-Center (Above)", CaretRelativePosition.TopCenter, isDark, accentColor));
            _caretRelativeCombo.Items.Add(CreateThemedComboBoxItem(zh ? "光标左上方" : "Caret - Top-Left", CaretRelativePosition.TopLeft, isDark, accentColor));
            _caretRelativeCombo.Items.Add(CreateThemedComboBoxItem(zh ? "光标右下方" : "Caret - Bottom-Right", CaretRelativePosition.BottomRight, isDark, accentColor));
            _caretRelativeCombo.Items.Add(CreateThemedComboBoxItem(zh ? "光标正下方 (下居中)" : "Caret - Bottom-Center (Below)", CaretRelativePosition.BottomCenter, isDark, accentColor));
            _caretRelativeCombo.Items.Add(CreateThemedComboBoxItem(zh ? "光标左下方" : "Caret - Bottom-Left", CaretRelativePosition.BottomLeft, isDark, accentColor));
            _caretRelativeCombo.Items.Add(CreateThemedComboBoxItem(zh ? "光标正右方 (右侧居中)" : "Caret - Right-Center", CaretRelativePosition.RightCenter, isDark, accentColor));
            _caretRelativeCombo.Items.Add(CreateThemedComboBoxItem(zh ? "光标正左方 (左侧居中)" : "Caret - Left-Center", CaretRelativePosition.LeftCenter, isDark, accentColor));
            _caretRelativeCombo.SelectionChanged += (s, e) =>
            {
                if (_suppressEvents) return;
                if (_caretRelativeCombo.SelectedItem is ComboBoxItem item && item.Tag is CaretRelativePosition relPos)
                {
                    AppSettings.Current.CaretRelativePos = relPos;
                    AppSettings.Current.Save();
                    OsdPlacementService.InvalidateCaretCache();
                    try
                    {
                        DpiScale dpi = VisualTreeHelper.GetDpi(this);
                        double dpiY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;
                        Point anchorScreenPt = _caretRelativeCombo.PointToScreen(new Point(0, 6));
                        Program.ShowCaretAnchorPreview(
                            (int)Math.Round(anchorScreenPt.X),
                            (int)Math.Round(anchorScreenPt.Y),
                            (int)Math.Round(20.0 * dpiY));
                    }
                    catch
                    {
                        Program.ShowImePreview(0);
                    }
                }
            };
            _caretRelativeCard = CreateControlSettingCard(
                "\uE759", iconFont,
                zh ? "光标周边相对方位 (跟随光标生效)" : "Caret Relative Anchor (Follow Caret)",
                zh ? "设定小方块相对输入光标的上方、下方、上/下居中或四角方位，触碰屏幕边缘时自动翻转防遮挡" : "Anchor the mini badge above, below, centered, or at corners of the text caret (auto-flips at screen edges)",
                _caretRelativeCombo, cardBrush, cardHoverBrush, cardStrokeBrush);
            UpdateCaretRelativeCardState(AppSettings.Current.StatusOsdPosition);
            content.Children.Add(_caretRelativeCard);

            _accentSourceCombo = CreateThemedComboBox(isDark, accentColor, 212);
            _accentSourceCombo.Items.Add(CreateThemedComboBoxItem(zh ? "系统原生强调色 (推荐)" : "Windows System Accent", OsdAccentSource.SystemAccent, isDark, accentColor));
            _accentSourceCombo.Items.Add(CreateThemedComboBoxItem(zh ? "经典苹果蓝 (macOS)" : "Apple Blue (macOS)", OsdAccentSource.AppleBlue, isDark, accentColor));
            _accentSourceCombo.Items.Add(CreateThemedComboBoxItem(zh ? "桌面壁纸云母派生色" : "Wallpaper Mica Accent", OsdAccentSource.WallpaperMica, isDark, accentColor));
            _accentSourceCombo.SelectionChanged += (s, e) =>
            {
                if (_suppressEvents) return;
                if (_accentSourceCombo.SelectedItem is ComboBoxItem item && item.Tag is OsdAccentSource src)
                {
                    AppSettings.Current.AccentSource = src;
                    AppSettings.Current.Save();
                    ThemeService.RefreshThemeCache();
                    PreviewBadgeAtElement(_accentSourceCombo);
                }
            };
            content.Children.Add(CreateControlSettingCard(
                "\uE790", iconFont,
                zh ? "输入法徽章强调色来源" : "Badge Accent Color Source",
                zh ? "仿 macOS 单层实心强调色气泡，默认跟随 Windows 系统强调色，告别发闷壁纸色" : "Single-layer macOS-style accent pill following Windows system accent by default",
                _accentSourceCombo, cardBrush, cardHoverBrush, cardStrokeBrush));

            _badgeColorModeCombo = CreateThemedComboBox(isDark, accentColor, 212);
            _badgeColorModeCombo.Items.Add(CreateThemedComboBoxItem(zh ? "中英双色区分 (推荐)" : "Dual-Color Semantic", ImeBadgeColorMode.DualSemantic, isDark, accentColor));
            _badgeColorModeCombo.Items.Add(CreateThemedComboBoxItem(zh ? "中英统一强调色 (macOS)" : "Unified Accent (macOS)", ImeBadgeColorMode.UnifiedAccent, isDark, accentColor));
            _badgeColorModeCombo.SelectionChanged += (s, e) =>
            {
                if (_suppressEvents) return;
                if (_badgeColorModeCombo.SelectedItem is ComboBoxItem item && item.Tag is ImeBadgeColorMode mode)
                {
                    AppSettings.Current.BadgeColorMode = mode;
                    AppSettings.Current.Save();
                    PreviewBadgeAtElement(_badgeColorModeCombo, showEnglish: true);
                }
            };
            content.Children.Add(CreateControlSettingCard(
                "\uE771", iconFont,
                zh ? "中英文小方块配色语义" : "Chinese / English Color Semantics",
                zh ? "双色模式下中文用强调色实心白字、英文 A 用干净中性磨砂底，余光即可一眼分辨" : "Use vivid accent for Chinese/Japanese and clean neutral frosted pill for English 'A'",
                _badgeColorModeCombo, cardBrush, cardHoverBrush, cardStrokeBrush));

            _chineseGlyphCombo = CreateThemedComboBox(isDark, accentColor, 212);
            _chineseGlyphCombo.Items.Add(CreateThemedComboBoxItem(zh ? "自动识别方案 (拼/五/搜/微)" : "Auto Scheme (拼/五/搜/微)", ChineseBadgeGlyphMode.AutoScheme, isDark, accentColor));
            _chineseGlyphCombo.Items.Add(CreateThemedComboBoxItem(zh ? "固定显示「拼」" : "Always 「拼」 (Pinyin)", ChineseBadgeGlyphMode.Pinyin, isDark, accentColor));
            _chineseGlyphCombo.Items.Add(CreateThemedComboBoxItem(zh ? "固定显示「五」" : "Always 「五」 (Wubi)", ChineseBadgeGlyphMode.Wubi, isDark, accentColor));
            _chineseGlyphCombo.Items.Add(CreateThemedComboBoxItem(zh ? "固定显示「中」" : "Always 「中」 (Chinese)", ChineseBadgeGlyphMode.Zhong, isDark, accentColor));
            _chineseGlyphCombo.SelectionChanged += (s, e) =>
            {
                if (_suppressEvents) return;
                if (_chineseGlyphCombo.SelectedItem is ComboBoxItem item && item.Tag is ChineseBadgeGlyphMode glyphMode)
                {
                    AppSettings.Current.ChineseBadgeGlyph = glyphMode;
                    AppSettings.Current.Save();
                    ThemeService.InvalidateChineseSchemeCache();
                    PreviewBadgeAtElement(_chineseGlyphCombo);
                }
            };
            content.Children.Add(CreateControlSettingCard(
                "\uE8D2", iconFont,
                zh ? "中文状态徽章显示字形" : "Chinese Badge Character",
                zh ? "自动读取系统中文输入方案显示「拼」「五」「搜」「微」等单字，或手动固定喜欢的样式" : "Automatically shows scheme glyph (拼/五/搜/微) or a custom fixed character",
                _chineseGlyphCombo, cardBrush, cardHoverBrush, cardStrokeBrush));

            _animStyleCombo = CreateThemedComboBox(isDark, accentColor, 196);
            _animStyleCombo.Items.Add(CreateThemedComboBoxItem(zh ? "灵动回弹 (默认)" : "Spring Pop", OsdAnimationStyle.SpringPop, isDark, accentColor));
            _animStyleCombo.Items.Add(CreateThemedComboBoxItem(zh ? "丝滑柔光 (Fluent 2)" : "Smooth Fade", OsdAnimationStyle.SmoothFade, isDark, accentColor));
            _animStyleCombo.Items.Add(CreateThemedComboBoxItem(zh ? "极速微推 (120Hz)" : "Crisp Slide", OsdAnimationStyle.CrispSlide, isDark, accentColor));
            _animStyleCombo.Items.Add(CreateThemedComboBoxItem(zh ? "呼吸脉冲 (灵动岛)" : "Pulse Morph", OsdAnimationStyle.PulseMorph, isDark, accentColor));
            _animStyleCombo.Items.Add(CreateThemedComboBoxItem(zh ? "极速直出 (无动画)" : "Instant (None)", OsdAnimationStyle.None, isDark, accentColor));
            _animStyleCombo.SelectionChanged += async (s, e) =>
            {
                if (_suppressEvents) return;
                if (_animStyleCombo.SelectedItem is ComboBoxItem item && item.Tag is OsdAnimationStyle style)
                {
                    AppSettings.Current.StatusOsdAnimationStyle = style;
                    AppSettings.Current.Save();
                    Program.ShowImePreview(1);
                    await System.Threading.Tasks.Task.Delay(250);
                    Program.ShowImePreview(0);
                }
            };
            content.Children.Add(CreateControlSettingCard(
                "\uE945", iconFont,
                zh ? "120Hz 切换动画预设" : "120Hz Motion Style",
                zh ? "选择切换中英文或出入场时的微交互动效，切换选项后自动演示连续过渡效果" : "Select micro-interaction curve with live two-step switching preview",
                _animStyleCombo, cardBrush, cardHoverBrush, cardStrokeBrush));

            content.Children.Add(CreateToggleSettingCard(
                "\uE771", iconFont,
                zh ? "同步壁纸云母取色至微软拼音候选框" : "Sync Wallpaper Accent to Microsoft IME",
                zh ? "浮窗默认常驻采样壁纸云母色；开启后同步染色系统微软拼音打字候选框（零全局卡顿）" : "Also apply live wallpaper Mica & high-contrast accent colors to Microsoft Pinyin IME",
                isDark, cardBrush, cardHoverBrush, cardStrokeBrush, accentColor,
                out _wallpaperColorToggle,
                val =>
                {
                    AppSettings.Current.WallpaperColorSyncEnabled = val;
                    AppSettings.Current.Save();
                    TaskbarMicaSync.ApplySyncToggle(val);
                    Program.ShowImePreview(0);
                }));

            ScrollViewer sv = CreatePageScrollViewer(content);
            Grid.SetRow(sv, 0);
            page.Children.Add(sv);

            Border footer = new Border
            {
                Background = cardBrush,
                BorderBrush = dividerBrush,
                BorderThickness = new Thickness(0, 1, 0, 0),
                Padding = new Thickness(30, 11, 26, 11)
            };

            DockPanel footerDock = new DockPanel { LastChildFill = false };

            StackPanel previewBtns = new StackPanel { Orientation = Orientation.Horizontal };
            DockPanel.SetDock(previewBtns, Dock.Right);
            previewBtns.Children.Add(CreateFluentButton(
                zh ? "预览输入法" : "Preview IME",
                isDark, true, accentColor,
                () =>
                {
                    _previewImeCycleIndex = (_previewImeCycleIndex + 1) % 3;
                    Program.ShowImePreview(_previewImeCycleIndex);
                }));
            Button btnCaps = CreateFluentButton(
                zh ? "预览大写锁定" : "Preview CapsLock",
                isDark, false, accentColor,
                () =>
                {
                    Program.ShowCapsLockPreview(_previewCapsToggleState);
                    _previewCapsToggleState = !_previewCapsToggleState;
                });
            btnCaps.Margin = new Thickness(8, 0, 0, 0);
            previewBtns.Children.Add(btnCaps);

            Button btnVol = CreateFluentButton(
                zh ? "预览音量" : "Preview Volume",
                isDark, false, accentColor,
                Program.ShowVolumePreview);
            btnVol.Margin = new Thickness(8, 0, 0, 0);
            previewBtns.Children.Add(btnVol);

            footerDock.Children.Add(previewBtns);

            TextBlock footerHint = new TextBlock
            {
                Text = zh ? "实时预览浮窗效果" : "Live preview flyouts",
                FontSize = 12,
                Foreground = _secondaryTextBrush,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            DockPanel.SetDock(footerHint, Dock.Left);
            footerDock.Children.Add(footerHint);

            footer.Child = footerDock;
            Grid.SetRow(footer, 1);
            page.Children.Add(footer);

            return page;
        }

        private Grid BuildTouchpadPage(
            bool zh,
            bool isDark,
            FontFamily iconFont,
            FontFamily monoFont,
            Brush cardBrush,
            Brush cardHoverBrush,
            Brush cardStrokeBrush,
            Brush infoBgBrush,
            Color accentColor)
        {
            Grid page = new Grid();
            StackPanel content = new StackPanel { Margin = new Thickness(30, 22, 26, 22) };

            AddPageHeader(
                content,
                zh ? "触控板三指拖移" : "Touchpad Three-Finger Drag",
                zh ? "专为本机单槽位混合精确式触控板打造的 macOS 原生级零延迟拖窗与精细选字引擎" : "Zero-latency macOS-style three-finger window dragging & character-precise text selection");

            Border statusBanner = new Border
            {
                Background = infoBgBrush,
                BorderBrush = cardStrokeBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(16, 14, 16, 14),
                Margin = new Thickness(0, 12, 0, 6)
            };

            Grid bannerGrid = new Grid();
            bannerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            bannerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            StackPanel bannerLeft = new StackPanel();
            WrapPanel pillRow = new WrapPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            pillRow.Children.Add(new TextBlock
            {
                Text = zh ? "防冲突引导与实时触点诊断" : "Touchpad Status & Gesture Guide",
                FontSize = 13.5,
                FontWeight = FontWeights.Medium,
                Foreground = _primaryTextBrush,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 10, 2)
            });

            Border statePill = new Border
            {
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(10, 2, 10, 2),
                Background = _navSelectedBrush,
                VerticalAlignment = VerticalAlignment.Center
            };
            StackPanel pillInner = new StackPanel { Orientation = Orientation.Horizontal };
            _touchpadLiveDot = new Ellipse
            {
                Width = 7,
                Height = 7,
                Margin = new Thickness(0, 0, 6, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Fill = _successBrush
            };
            _touchpadLiveBadgeText = new TextBlock
            {
                FontSize = 11.5,
                Foreground = _primaryTextBrush,
                VerticalAlignment = VerticalAlignment.Center
            };
            pillInner.Children.Add(_touchpadLiveDot);
            pillInner.Children.Add(_touchpadLiveBadgeText);
            statePill.Child = pillInner;
            pillRow.Children.Add(statePill);
            bannerLeft.Children.Add(pillRow);

            bannerLeft.Children.Add(new TextBlock
            {
                Text = zh
                    ? "建议将 Windows「触摸板 -> 三指手势」中的「轻扫」和「点击」均设为“无”，可将切桌面或中键移至四指手势。"
                    : "Set both Windows 'Three-finger Swipes' and 'Taps' to 'Nothing' for 100% conflict-free macOS dragging.",
                FontSize = 12,
                Foreground = _secondaryTextBrush,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 6, 12, 0)
            });
            Grid.SetColumn(bannerLeft, 0);
            bannerGrid.Children.Add(bannerLeft);

            Button openSysTouchpadBtn = CreateFluentButton(
                zh ? "系统触摸板设置" : "Touchpad Settings",
                isDark, false, accentColor,
                () =>
                {
                    try
                    {
                        Process.Start(new ProcessStartInfo("ms-settings:devices-touchpad") { UseShellExecute = true });
                    }
                    catch
                    {
                    }
                });
            openSysTouchpadBtn.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(openSysTouchpadBtn, 1);
            bannerGrid.Children.Add(openSysTouchpadBtn);
            statusBanner.Child = bannerGrid;
            content.Children.Add(statusBanner);

            AddSectionHeader(content, zh ? "三指拖移参数" : "Drag Behavior");

            content.Children.Add(CreateToggleSettingCard(
                "\uE8B0", iconFont,
                zh ? "启用本机触控板三指拖移" : "Enable Three-Finger Drag",
                zh ? "无需按压物理按键，三指轻放滑动即刻按住左键移动窗口、缩放边框、框选文本或拖拽文件" : "Slide three fingers on the touchpad to move windows, select text, or drag files effortlessly",
                isDark, cardBrush, cardHoverBrush, cardStrokeBrush, accentColor,
                out _touchpadToggle,
                val =>
                {
                    Program.IsThreeFingerDragEnabled = val;
                }));

            content.Children.Add(CreateSliderSettingCard(
                "\uEC4A", iconFont,
                zh ? "三指跟手速度倍率" : "Tracking Speed Multiplier",
                zh ? "基于本机 101.6×57.9mm 触控板物理毫米 1:1 换算（默认 100% 与单指同速，双屏 4K 不发飘）" : "Physical millimeter 1:1 calibration matching your native single-finger cursor speed (default 100%)",
                50, 200, 5, AppSettings.Current.ThreeFingerDragSensitivity + "%",
                isDark, cardBrush, cardHoverBrush, cardStrokeBrush, accentColor,
                out _touchpadSensSlider, out _touchpadSensValueText,
                val =>
                {
                    int snapped = ((int)Math.Round(val / 5.0)) * 5;
                    if (_touchpadSensValueText != null) _touchpadSensValueText.Text = snapped + "%";
                    if (_suppressEvents) return;
                    if (AppSettings.Current.ThreeFingerDragSensitivity != snapped)
                    {
                        AppSettings.Current.ThreeFingerDragSensitivity = snapped;
                        QueueDebouncedSave();
                    }
                }));

            _touchpadReleaseCombo = CreateThemedComboBox(isDark, accentColor, 226);
            _touchpadReleaseCombo.Items.Add(CreateThemedComboBoxItem(
                zh ? "智能防粘手续拖 (推荐)" : "Smart Zero-Stick Relay",
                TouchpadReleaseMode.SmartZeroStick,
                isDark, accentColor));
            _touchpadReleaseCombo.Items.Add(CreateThemedComboBoxItem(
                zh ? "严格全离板即停 (0ms 零延时)" : "All-Fingers-Off (0ms Drop)",
                TouchpadReleaseMode.InstantRelease,
                isDark, accentColor));
            _touchpadReleaseCombo.SelectionChanged += (s, e) =>
            {
                if (_suppressEvents) return;
                if (_touchpadReleaseCombo.SelectedItem is ComboBoxItem item && item.Tag is TouchpadReleaseMode mode)
                {
                    AppSettings.Current.ThreeFingerReleaseMode = mode;
                    AppSettings.Current.Save();
                }
            };
            content.Children.Add(CreateControlSettingCard(
                "\uE8AB", iconFont,
                zh ? "减指保持与续拖释放策略" : "Finger Lift & Continuation",
                zh ? "双指滚屏自动防误触锁死；三指选字途中减为 2 指保持平滑拖移，全离板支持 330ms 三指接力且单/双指一动或按键 0ms 瞬断" : "Locks out 2-finger scroll misfires; keeps 3->2 drag smooth and cancels relay instantly on 1/2-finger move or keypress",
                _touchpadReleaseCombo, cardBrush, cardHoverBrush, cardStrokeBrush));

            AddSectionHeader(content, zh ? "选字灵敏度实测沙盒" : "Live Text Selection Sandbox");

            Border sandboxCard = new Border
            {
                Background = cardBrush,
                BorderBrush = cardStrokeBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(16, 12, 16, 14)
            };
            StackPanel sandboxStack = new StackPanel();
            sandboxStack.Children.Add(new TextBlock
            {
                Text = zh
                    ? "将鼠标移入下方文本框变成工字光标，直接用三指左右微移测试首字符咬合与逐字框选手感（也可三指按住顶部标题栏拖动本窗口）："
                    : "Hover below for the I-Beam cursor and slide three fingers to test character-level text selection:",
                FontSize = 12,
                Foreground = _secondaryTextBrush,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 8)
            });

            TextBox sandboxBox = new TextBox
            {
                Text = zh
                    ? "FluentOsdPro v2.1 · 精确式触控板 1:1 物理毫米跟手测试 — Try selecting 'A', '中', or [0123456789] smoothly with three fingers!"
                    : "FluentOsdPro v2.1 · Precision Touchpad 1:1 Physical Millimeter Test — Try selecting [0123456789] smoothly with three fingers!",
                IsReadOnly = true,
                FontFamily = monoFont,
                FontSize = 13,
                Padding = new Thickness(10, 8, 10, 8),
                TextWrapping = TextWrapping.Wrap,
                Background = isDark ? FrozenBrush(Color.FromArgb(0x22, 0x00, 0x00, 0x00)) : FrozenBrush(Color.FromRgb(0xFF, 0xFF, 0xFF)),
                Foreground = _primaryTextBrush,
                BorderBrush = cardStrokeBrush,
                BorderThickness = new Thickness(1),
                SelectionBrush = _accentBrush,
                SelectionOpacity = 0.38
            };
            sandboxStack.Children.Add(sandboxBox);
            sandboxCard.Child = sandboxStack;
            content.Children.Add(sandboxCard);

            page.Children.Add(CreatePageScrollViewer(content));
            return page;
        }

        private Grid BuildRemoteDesktopPage(
            bool zh,
            bool isDark,
            FontFamily iconFont,
            Brush cardBrush,
            Brush cardHoverBrush,
            Brush cardStrokeBrush)
        {
            Grid page = new Grid();
            StackPanel content = new StackPanel { Margin = new Thickness(30, 22, 26, 22) };
            Color accentColor = isDark ? Color.FromRgb(0x4C, 0xC2, 0xFF) : Color.FromRgb(0x00, 0x5F, 0xB8);

            AddPageHeader(
                content,
                zh ? "远程与虚拟桌面守护" : "Remote & Virtual Desktop",
                zh ? "全屏远程串流下的宿主机音量/音频切换拦截与 Windows 11 虚拟桌面边界物理反馈" : "Local audio control inside full-screen remote sessions & 120Hz virtual desktop boundary bounce");

            AddSectionHeader(content, zh ? "远程会话拦截" : "Remote Session Guard");

            content.Children.Add(CreateToggleSettingCard(
                "\uE7F4", iconFont,
                zh ? "启用 UU 远程 / 中兴 VDI 本地守护" : "Enable UU Remote / ZTE VDI Guard",
                zh ? "在远程全屏下拦截音量键调本地音量、Ctrl+音量键切换输出设备、Win+Ctrl+方向键切本地虚拟桌面" : "Keep volume keys, Ctrl+Volume output switching, and Win+Ctrl+Arrow local during remote sessions",
                isDark, cardBrush, cardHoverBrush, cardStrokeBrush, accentColor,
                out _guardToggle,
                val =>
                {
                    Program.IsGuardEnabled = val;
                    AppSettings.Current.GuardEnabled = val;
                    AppSettings.Current.Save();
                }));

            AddSectionHeader(content, zh ? "虚拟桌面边界反馈" : "Virtual Desktop Boundary");

            _boundaryCombo = CreateThemedComboBox(isDark, accentColor, 196);
            _boundaryCombo.Items.Add(CreateThemedComboBoxItem(zh ? "橡皮筋弹性回弹" : "Rubber-Band Bounce", DesktopBoundaryFeedbackStyle.RubberBandBounce, isDark, accentColor));
            _boundaryCombo.Items.Add(CreateThemedComboBoxItem(zh ? "左右阻尼摇头抖动" : "Horizontal Shake", DesktopBoundaryFeedbackStyle.HorizontalShake, isDark, accentColor));
            _boundaryCombo.Items.Add(CreateThemedComboBoxItem(zh ? "物理碰撞微震" : "Physical Impact", DesktopBoundaryFeedbackStyle.ImpactThud, isDark, accentColor));
            _boundaryCombo.Items.Add(CreateThemedComboBoxItem(zh ? "关闭边界提示" : "Off (Disabled)", DesktopBoundaryFeedbackStyle.None, isDark, accentColor));
            _boundaryCombo.SelectionChanged += (s, e) =>
            {
                if (_suppressEvents) return;
                if (_boundaryCombo.SelectedItem is ComboBoxItem item && item.Tag is DesktopBoundaryFeedbackStyle bStyle)
                {
                    AppSettings.Current.BoundaryFeedbackStyle = bStyle;
                    AppSettings.Current.Save();
                    Program.EnsureKeyboardHookState("SettingsChangeBoundaryFeedback");
                    if (bStyle != DesktopBoundaryFeedbackStyle.None)
                    {
                        DesktopBoundaryBounceService.Trigger(isLeftEdge: true, bStyle);
                    }
                }
            };

            content.Children.Add(CreateControlSettingCard(
                "\uE7FB", iconFont,
                zh ? "第一屏 / 末屏边界 120Hz 物理回弹" : "120Hz Desktop Boundary Bounce",
                zh ? "处于最左或最右虚拟桌面继续切屏时触发 1:1 全屏回弹反馈（切换选项自动预览）" : "Full-screen physical bounce when switching past the first or last virtual desktop",
                _boundaryCombo, cardBrush, cardHoverBrush, cardStrokeBrush));

            page.Children.Add(CreatePageScrollViewer(content));
            return page;
        }

        private Grid BuildGeneralAboutPage(
            bool zh,
            bool isDark,
            FontFamily iconFont,
            FontFamily monoFont,
            Brush cardBrush,
            Brush cardHoverBrush,
            Brush cardStrokeBrush,
            Color accentColor)
        {
            Grid page = new Grid();
            StackPanel content = new StackPanel { Margin = new Thickness(30, 22, 26, 22) };

            AddPageHeader(
                content,
                zh ? "通用与关于" : "General & About",
                zh ? "管理开机静默自启、多语言显示与开源项目运行诊断信息" : "Configure logon startup, UI language, diagnostics, and open-source credits");

            AddSectionHeader(content, zh ? "系统集成" : "System");

            content.Children.Add(CreateToggleSettingCard(
                "\uE7E8", iconFont,
                zh ? "开机静默高权限自动启动" : "Silent Elevated Auto-Start",
                zh ? "通过 Windows 计划任务随系统登录静默提权运行（零 UAC 弹窗，支持拖动任务管理器等高权限窗口）" : "Launch silently with highest privileges via Task Scheduler at logon (zero UAC prompt)",
                isDark, cardBrush, cardHoverBrush, cardStrokeBrush, accentColor,
                out _autoStartToggle,
                val =>
                {
                    AutoStartManager.SetAutoStart(val);
                }));

            _languageCombo = CreateThemedComboBox(isDark, accentColor, 196);
            _languageCombo.Items.Add(CreateThemedComboBoxItem(zh ? "跟随系统语言 (Auto)" : "Follow System (Auto)", AppLanguage.Auto, isDark, accentColor));
            _languageCombo.Items.Add(CreateThemedComboBoxItem("简体中文 (Chinese)", AppLanguage.Chinese, isDark, accentColor));
            _languageCombo.Items.Add(CreateThemedComboBoxItem("English (英文)", AppLanguage.English, isDark, accentColor));
            _languageCombo.SelectionChanged += (s, e) =>
            {
                if (_suppressEvents) return;
                if (_languageCombo.SelectedItem is ComboBoxItem item && item.Tag is AppLanguage lang)
                {
                    AppSettings.Current.Language = lang;
                    AppSettings.Current.Save();
                    Program.RefreshTrayMenuAndTooltip();
                    RefreshThemeAndLanguage();
                }
            };
            content.Children.Add(CreateControlSettingCard(
                "\uE775", iconFont,
                zh ? "界面与浮窗语言" : "UI & Flyout Language",
                zh ? "实时切换设置控制台、托盘快捷菜单与提示胶囊的显示语言" : "Switch display language across settings, tray menu, and OSD capsules",
                _languageCombo, cardBrush, cardHoverBrush, cardStrokeBrush));

            AddSectionHeader(content, zh ? "关于与开源致谢" : "About & Open-Source Credits");

            Border aboutCard = new Border
            {
                Background = cardBrush,
                BorderBrush = cardStrokeBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(16, 14, 16, 14)
            };
            StackPanel aboutStack = new StackPanel();

            Grid topRow = new Grid();
            topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            StackPanel verStack = new StackPanel { Margin = new Thickness(0, 0, 12, 0) };
            verStack.Children.Add(new TextBlock
            {
                Text = "Fluent OSD Pro · v2.1.0 (MIT License)",
                FontSize = 14,
                FontWeight = FontWeights.Medium,
                Foreground = _primaryTextBrush
            });
            verStack.Children.Add(new TextBlock
            {
                Text = zh
                    ? "纯原生 .NET Framework 4.8 + Win32 零外部依赖构建 · 支持以 MIT 协议开源发布"
                    : "Zero-dependency .NET Framework 4.8 + Win32 architecture · Open-source under MIT License",
                FontSize = 12,
                Foreground = _secondaryTextBrush,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 3, 0, 0)
            });
            topRow.Children.Add(verStack);

            Button openLogBtn = CreateFluentButton(
                zh ? "打开日志目录" : "Open Logs",
                isDark, false, accentColor,
                () =>
                {
                    try
                    {
                        string dataDir = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Data");
                        if (Directory.Exists(dataDir))
                        {
                            Process.Start(new ProcessStartInfo("explorer.exe", "\"" + dataDir + "\"") { UseShellExecute = true });
                        }
                    }
                    catch
                    {
                    }
                });
            openLogBtn.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(openLogBtn, 1);
            topRow.Children.Add(openLogBtn);
            aboutStack.Children.Add(topRow);

            aboutStack.Children.Add(new TextBlock
            {
                Text = zh
                    ? "致谢开源项目 (MIT)：InputSourcePro · CapsLockFlyout · FluentFlyout · GetCaretPosEx · RawInput.Touchpad · ThreeFingerDrag-Windows · precise-three-fingers-drag"
                    : "Inspired by (MIT): InputSourcePro · CapsLockFlyout · FluentFlyout · GetCaretPosEx · RawInput.Touchpad · ThreeFingerDrag-Windows · precise-three-fingers-drag",
                FontFamily = monoFont,
                FontSize = 11.5,
                Foreground = _secondaryTextBrush,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 10, 0, 0)
            });

            aboutCard.Child = aboutStack;
            content.Children.Add(aboutCard);

            page.Children.Add(CreatePageScrollViewer(content));
            return page;
        }

        private void PreviewBadgeAtElement(FrameworkElement element, bool showEnglish = false)
        {
            try
            {
                if (element != null && AppSettings.Current.StatusOsdPosition == OsdPosition.FollowCursor)
                {
                    DpiScale dpi = VisualTreeHelper.GetDpi(this);
                    double dpiY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;
                    Point anchorScreenPt = element.PointToScreen(new Point(0, 6));
                    Program.ShowCaretAnchorPreview(
                        (int)Math.Round(anchorScreenPt.X),
                        (int)Math.Round(anchorScreenPt.Y),
                        (int)Math.Round(20.0 * dpiY),
                        showEnglish);
                    return;
                }
            }
            catch
            {
            }
            Program.ShowImePreview(showEnglish ? 1 : 0);
        }

        private void QueueDebouncedSave()
        {
            _saveDebounceTimer.Stop();
            _saveDebounceTimer.Start();
        }

        private void AddPageHeader(StackPanel parent, string title, string subtitle)
        {
            parent.Children.Add(new TextBlock
            {
                Text = title,
                FontSize = 26,
                FontWeight = FontWeights.Medium,
                Foreground = _primaryTextBrush
            });
            parent.Children.Add(new TextBlock
            {
                Text = subtitle,
                FontSize = 12.5,
                Foreground = _secondaryTextBrush,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 4, 0, 2)
            });
        }

        private void AddSectionHeader(StackPanel parent, string title)
        {
            parent.Children.Add(new TextBlock
            {
                Text = title,
                FontSize = 13.5,
                FontWeight = FontWeights.Medium,
                Foreground = _primaryTextBrush,
                Margin = new Thickness(2, 16, 0, 8)
            });
        }

        private static ScrollViewer CreatePageScrollViewer(UIElement content)
        {
            return new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                PanningMode = PanningMode.VerticalOnly,
                CanContentScroll = false,
                FocusVisualStyle = null,
                Content = content
            };
        }

        private Border CreateToggleSettingCard(
            string iconGlyph,
            FontFamily iconFont,
            string title,
            string subtitle,
            bool isDark,
            Brush cardBrush,
            Brush cardHoverBrush,
            Brush cardStrokeBrush,
            Color accentColor,
            out CheckBox toggleBox,
            Action<bool> onChanged)
        {
            CheckBox cb = CreateHomeVpnToggleSwitch(isDark, accentColor);
            cb.Checked += (s, e) => { if (!_suppressEvents) onChanged?.Invoke(true); };
            cb.Unchecked += (s, e) => { if (!_suppressEvents) onChanged?.Invoke(false); };
            toggleBox = cb;
            return CreateControlSettingCard(iconGlyph, iconFont, title, subtitle, cb, cardBrush, cardHoverBrush, cardStrokeBrush);
        }

        private Border CreateSliderSettingCard(
            string iconGlyph,
            FontFamily iconFont,
            string title,
            string subtitle,
            double min,
            double max,
            double tickFreq,
            string initialValueText,
            bool isDark,
            Brush cardBrush,
            Brush cardHoverBrush,
            Brush cardStrokeBrush,
            Color accentColor,
            out Slider slider,
            out TextBlock valueLabel,
            Action<double> onValueChanged)
        {
            StackPanel rightPanel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center
            };

            Slider sl = CreateFluentSlider(isDark, accentColor, 140, min, max, tickFreq);
            TextBlock tb = new TextBlock
            {
                Width = 52,
                TextAlignment = TextAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                FontSize = 12.5,
                FontWeight = FontWeights.Medium,
                Foreground = _primaryTextBrush,
                Margin = new Thickness(8, 0, 0, 0),
                Text = initialValueText
            };

            sl.ValueChanged += (s, e) => onValueChanged?.Invoke(e.NewValue);

            rightPanel.Children.Add(sl);
            rightPanel.Children.Add(tb);
            slider = sl;
            valueLabel = tb;
            return CreateControlSettingCard(iconGlyph, iconFont, title, subtitle, rightPanel, cardBrush, cardHoverBrush, cardStrokeBrush);
        }

        private Border CreateControlSettingCard(
            string iconGlyph,
            FontFamily iconFont,
            string title,
            string subtitle,
            FrameworkElement rightControl,
            Brush cardBrush,
            Brush cardHoverBrush,
            Brush cardStrokeBrush)
        {
            Border card = new Border
            {
                Background = cardBrush,
                BorderBrush = cardStrokeBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                MinHeight = 68,
                Padding = new Thickness(16, 11, 16, 11),
                Margin = new Thickness(0, 0, 0, 5)
            };

            card.MouseEnter += (s, e) => card.Background = cardHoverBrush;
            card.MouseLeave += (s, e) => card.Background = cardBrush;

            Grid grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(36) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            TextBlock icon = new TextBlock
            {
                Text = iconGlyph,
                FontFamily = iconFont,
                FontSize = 16,
                Foreground = _secondaryTextBrush,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(icon, 0);
            grid.Children.Add(icon);

            StackPanel textStack = new StackPanel
            {
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 14, 0)
            };
            textStack.Children.Add(new TextBlock
            {
                Text = title,
                FontSize = 13.5,
                FontWeight = FontWeights.Normal,
                TextWrapping = TextWrapping.Wrap,
                Foreground = _primaryTextBrush
            });
            textStack.Children.Add(new TextBlock
            {
                Text = subtitle,
                FontSize = 12,
                Foreground = _secondaryTextBrush,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 2.5, 0, 0)
            });
            Grid.SetColumn(textStack, 1);
            grid.Children.Add(textStack);

            rightControl.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(rightControl, 2);
            grid.Children.Add(rightControl);

            card.Child = grid;
            return card;
        }

        private static Button CreateCaptionButton(
            string glyph,
            FontFamily iconFont,
            bool isDark,
            bool isClose,
            out TextBlock glyphBlock,
            Action onClick)
        {
            Brush normalFg = FrozenBrush(isDark ? Colors.White : Colors.Black);
            Brush hoverBg = isClose
                ? FrozenBrush(Color.FromRgb(0xC4, 0x2B, 0x1C))
                : FrozenBrush(isDark ? Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x10, 0x00, 0x00, 0x00));

            Border host = new Border
            {
                Width = 46,
                Height = 32,
                Background = Brushes.Transparent
            };

            TextBlock tb = new TextBlock
            {
                Text = glyph,
                FontFamily = iconFont,
                FontSize = 10,
                Foreground = normalFg,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            host.Child = tb;
            glyphBlock = tb;

            ControlTemplate tpl = new ControlTemplate(typeof(Button));
            FrameworkElementFactory bd = new FrameworkElementFactory(typeof(ContentPresenter));
            tpl.VisualTree = bd;

            Button btn = new Button
            {
                Width = 46,
                Height = 32,
                Focusable = false,
                BorderThickness = new Thickness(0),
                Background = Brushes.Transparent,
                Content = host,
                Template = tpl
            };
            WindowChrome.SetIsHitTestVisibleInChrome(btn, true);

            btn.MouseEnter += (s, e) =>
            {
                host.Background = hoverBg;
                if (isClose) tb.Foreground = Brushes.White;
            };
            btn.MouseLeave += (s, e) =>
            {
                host.Background = Brushes.Transparent;
                tb.Foreground = normalFg;
            };
            btn.Click += (s, e) => onClick?.Invoke();
            return btn;
        }

        private static CheckBox CreateHomeVpnToggleSwitch(bool isDark, Color accentColor)
        {
            string strokeHex = isDark ? "#C5FFFFFF" : "#9E000000";
            string accentHex = string.Format("#{0:X2}{1:X2}{2:X2}", accentColor.R, accentColor.G, accentColor.B);
            string onKnobHex = isDark ? "#FF000000" : "#FFFFFFFF";

            string xaml =
                "<ControlTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' " +
                "xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml' TargetType='CheckBox'>" +
                "<Border x:Name='Track' Width='40' Height='20' CornerRadius='10' BorderThickness='1' " +
                "BorderBrush='" + strokeHex + "' Background='Transparent' VerticalAlignment='Center'>" +
                "<Ellipse x:Name='Knob' Width='12' Height='12' Margin='4,0' HorizontalAlignment='Left' VerticalAlignment='Center' Fill='" + strokeHex + "'>" +
                "<Ellipse.RenderTransform><TranslateTransform x:Name='KnobTranslate' X='0'/></Ellipse.RenderTransform>" +
                "</Ellipse>" +
                "</Border>" +
                "<ControlTemplate.Triggers>" +
                "<Trigger Property='IsMouseOver' Value='True'>" +
                "<Setter TargetName='Knob' Property='Width' Value='14'/>" +
                "<Setter TargetName='Knob' Property='Height' Value='14'/>" +
                "<Setter TargetName='Knob' Property='Margin' Value='3,0'/>" +
                "</Trigger>" +
                "<Trigger Property='IsChecked' Value='True'>" +
                "<Trigger.EnterActions><BeginStoryboard><Storyboard>" +
                "<DoubleAnimation Storyboard.TargetName='KnobTranslate' Storyboard.TargetProperty='X' To='20' Duration='0:0:0.14'>" +
                "<DoubleAnimation.EasingFunction><CubicEase EasingMode='EaseOut'/></DoubleAnimation.EasingFunction>" +
                "</DoubleAnimation></Storyboard></BeginStoryboard></Trigger.EnterActions>" +
                "<Trigger.ExitActions><BeginStoryboard><Storyboard>" +
                "<DoubleAnimation Storyboard.TargetName='KnobTranslate' Storyboard.TargetProperty='X' To='0' Duration='0:0:0.14'>" +
                "<DoubleAnimation.EasingFunction><CubicEase EasingMode='EaseOut'/></DoubleAnimation.EasingFunction>" +
                "</DoubleAnimation></Storyboard></BeginStoryboard></Trigger.ExitActions>" +
                "<Setter TargetName='Track' Property='Background' Value='" + accentHex + "'/>" +
                "<Setter TargetName='Track' Property='BorderBrush' Value='" + accentHex + "'/>" +
                "<Setter TargetName='Knob' Property='Fill' Value='" + onKnobHex + "'/>" +
                "</Trigger>" +
                "</ControlTemplate.Triggers>" +
                "</ControlTemplate>";

            ControlTemplate switchTemplate = (ControlTemplate)System.Windows.Markup.XamlReader.Parse(xaml);
            return new CheckBox
            {
                VerticalAlignment = VerticalAlignment.Center,
                Cursor = Cursors.Hand,
                Focusable = false,
                Template = switchTemplate
            };
        }

        private static Slider CreateFluentSlider(bool isDark, Color accentColor, double width, double min, double max, double tickFreq)
        {
            string accentHex = string.Format("#{0:X2}{1:X2}{2:X2}", accentColor.R, accentColor.G, accentColor.B);
            string trackRemainHex = isDark ? "#38FFFFFF" : "#24000000";
            string thumbOuterHex = isDark ? "#FF343840" : "#FFFFFFFF";
            string thumbStrokeHex = isDark ? "#48FFFFFF" : "#28000000";

            string xaml =
                "<ControlTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' " +
                "xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml' TargetType='Slider'>" +
                "<Grid Height='24' Background='Transparent'>" +
                "<Track x:Name='PART_Track'>" +
                "<Track.DecreaseRepeatButton><RepeatButton Command='Slider.DecreaseLarge' Focusable='False'>" +
                "<RepeatButton.Template><ControlTemplate TargetType='RepeatButton'>" +
                "<Border Height='4' CornerRadius='2' VerticalAlignment='Center' Background='" + accentHex + "'/>" +
                "</ControlTemplate></RepeatButton.Template></RepeatButton></Track.DecreaseRepeatButton>" +
                "<Track.IncreaseRepeatButton><RepeatButton Command='Slider.IncreaseLarge' Focusable='False'>" +
                "<RepeatButton.Template><ControlTemplate TargetType='RepeatButton'>" +
                "<Border Height='4' CornerRadius='2' VerticalAlignment='Center' Background='" + trackRemainHex + "'/>" +
                "</ControlTemplate></RepeatButton.Template></RepeatButton></Track.IncreaseRepeatButton>" +
                "<Track.Thumb><Thumb Focusable='False'>" +
                "<Thumb.Template><ControlTemplate TargetType='Thumb'>" +
                "<Grid Width='16' Height='16'>" +
                "<Ellipse Fill='" + thumbOuterHex + "' Stroke='" + thumbStrokeHex + "' StrokeThickness='1'/>" +
                "<Ellipse x:Name='InnerDot' Width='8.5' Height='8.5' Fill='" + accentHex + "' HorizontalAlignment='Center' VerticalAlignment='Center'/>" +
                "</Grid>" +
                "<ControlTemplate.Triggers><Trigger Property='IsMouseOver' Value='True'>" +
                "<Setter TargetName='InnerDot' Property='Width' Value='10.5'/><Setter TargetName='InnerDot' Property='Height' Value='10.5'/>" +
                "</Trigger></ControlTemplate.Triggers>" +
                "</ControlTemplate></Thumb.Template></Thumb></Track.Thumb>" +
                "</Track></Grid></ControlTemplate>";

            ControlTemplate sliderTemplate = (ControlTemplate)System.Windows.Markup.XamlReader.Parse(xaml);
            return new Slider
            {
                Width = width,
                Minimum = min,
                Maximum = max,
                SmallChange = tickFreq,
                LargeChange = tickFreq * 2,
                IsSnapToTickEnabled = true,
                TickFrequency = tickFreq,
                IsMoveToPointEnabled = true,
                VerticalAlignment = VerticalAlignment.Center,
                Cursor = Cursors.Hand,
                Template = sliderTemplate
            };
        }

        private static Button CreateFluentButton(string text, bool isDark, bool isAccent, Color accentColor, Action onClick)
        {
            Brush normalBg = isAccent
                ? FrozenBrush(accentColor)
                : FrozenBrush(isDark ? Color.FromArgb(0x14, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0xCC, 0xFF, 0xFF, 0xFF));
            Brush hoverBg = isAccent
                ? FrozenBrush(Color.FromArgb(0xE0, accentColor.R, accentColor.G, accentColor.B))
                : FrozenBrush(isDark ? Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0xFF, 0xF9, 0xF9, 0xF9));
            Brush pressBg = isAccent
                ? FrozenBrush(Color.FromArgb(0xC8, accentColor.R, accentColor.G, accentColor.B))
                : FrozenBrush(isDark ? Color.FromArgb(0x0E, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0xE8, 0xEE, 0xF2, 0xF6));
            Brush borderBrush = isAccent
                ? FrozenBrush(accentColor)
                : FrozenBrush(isDark ? Color.FromArgb(0x20, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x1F, 0x00, 0x00, 0x00));
            Brush fgBrush = isAccent
                ? FrozenBrush(isDark ? Colors.Black : Colors.White)
                : FrozenBrush(isDark ? Colors.White : Color.FromArgb(0xE4, 0x00, 0x00, 0x00));

            ControlTemplate btnTemplate = new ControlTemplate(typeof(Button));
            FrameworkElementFactory btnBorder = new FrameworkElementFactory(typeof(Border), "Chrome");
            btnBorder.SetValue(Border.BackgroundProperty, normalBg);
            btnBorder.SetValue(Border.BorderBrushProperty, borderBrush);
            btnBorder.SetValue(Border.BorderThicknessProperty, new Thickness(1));
            btnBorder.SetValue(Border.CornerRadiusProperty, new CornerRadius(5));
            btnBorder.SetValue(Border.PaddingProperty, new Thickness(13, 0, 13, 0));

            FrameworkElementFactory cp = new FrameworkElementFactory(typeof(ContentPresenter));
            cp.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
            cp.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            btnBorder.AppendChild(cp);
            btnTemplate.VisualTree = btnBorder;

            Trigger hoverTrig = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
            hoverTrig.Setters.Add(new Setter(Border.BackgroundProperty, hoverBg, "Chrome"));
            btnTemplate.Triggers.Add(hoverTrig);

            Trigger pressTrig = new Trigger { Property = ButtonBase.IsPressedProperty, Value = true };
            pressTrig.Setters.Add(new Setter(Border.BackgroundProperty, pressBg, "Chrome"));
            btnTemplate.Triggers.Add(pressTrig);

            Button btn = new Button
            {
                Content = text,
                Height = 32,
                FontSize = 12.5,
                FontWeight = isAccent ? FontWeights.Medium : FontWeights.Normal,
                Foreground = fgBrush,
                Cursor = Cursors.Hand,
                Focusable = false,
                Template = btnTemplate
            };
            btn.Click += (s, e) => onClick?.Invoke();
            return btn;
        }

        private static ComboBox CreateThemedComboBox(bool isDark, Color accentColor, double width)
        {
            Brush bgNormal = FrozenBrush(isDark ? Color.FromArgb(0x14, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0xD8, 0xFF, 0xFF, 0xFF));
            Brush bgHover = FrozenBrush(isDark ? Color.FromArgb(0x20, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF));
            Brush borderBrush = FrozenBrush(isDark ? Color.FromArgb(0x20, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x1F, 0x00, 0x00, 0x00));
            Brush fgBrush = FrozenBrush(isDark ? Colors.White : Color.FromArgb(0xE4, 0x00, 0x00, 0x00));
            Brush arrowBrush = FrozenBrush(isDark ? Color.FromArgb(0xC0, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x9E, 0x00, 0x00, 0x00));
            Brush popupBgBrush = FrozenBrush(isDark ? Color.FromRgb(0x2C, 0x2C, 0x2C) : Color.FromRgb(0xF9, 0xF9, 0xF9));
            Brush popupStrokeBrush = FrozenBrush(isDark ? Color.FromArgb(0x28, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x1F, 0x00, 0x00, 0x00));

            ControlTemplate toggleTemplate = new ControlTemplate(typeof(ToggleButton));
            FrameworkElementFactory toggleBorder = new FrameworkElementFactory(typeof(Border), "ToggleBorder");
            toggleBorder.SetValue(Border.BackgroundProperty, bgNormal);
            toggleBorder.SetValue(Border.BorderBrushProperty, borderBrush);
            toggleBorder.SetValue(Border.BorderThicknessProperty, new Thickness(1));
            toggleBorder.SetValue(Border.CornerRadiusProperty, new CornerRadius(5));

            FrameworkElementFactory arrowText = new FrameworkElementFactory(typeof(TextBlock));
            arrowText.SetValue(TextBlock.TextProperty, "\uE70D");
            arrowText.SetValue(TextBlock.FontFamilyProperty, new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"));
            arrowText.SetValue(TextBlock.FontSizeProperty, 11.0);
            arrowText.SetValue(TextBlock.ForegroundProperty, arrowBrush);
            arrowText.SetValue(TextBlock.VerticalAlignmentProperty, VerticalAlignment.Center);
            arrowText.SetValue(TextBlock.HorizontalAlignmentProperty, HorizontalAlignment.Right);
            arrowText.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 0, 11, 0));
            toggleBorder.AppendChild(arrowText);
            toggleTemplate.VisualTree = toggleBorder;

            Trigger hoverTrigger = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
            hoverTrigger.Setters.Add(new Setter(Border.BackgroundProperty, bgHover, "ToggleBorder"));
            toggleTemplate.Triggers.Add(hoverTrigger);

            ControlTemplate comboTemplate = new ControlTemplate(typeof(ComboBox));
            FrameworkElementFactory rootGrid = new FrameworkElementFactory(typeof(Grid));

            FrameworkElementFactory toggleBtn = new FrameworkElementFactory(typeof(ToggleButton), "ToggleButton");
            toggleBtn.SetValue(Control.TemplateProperty, toggleTemplate);
            toggleBtn.SetValue(UIElement.FocusableProperty, false);
            toggleBtn.SetValue(ToggleButton.ClickModeProperty, ClickMode.Press);
            toggleBtn.SetBinding(ToggleButton.IsCheckedProperty, new Binding("IsDropDownOpen")
            {
                Mode = BindingMode.TwoWay,
                RelativeSource = new RelativeSource(RelativeSourceMode.TemplatedParent)
            });
            rootGrid.AppendChild(toggleBtn);

            FrameworkElementFactory contentPresenter = new FrameworkElementFactory(typeof(ContentPresenter), "ContentSite");
            contentPresenter.SetValue(ContentPresenter.IsHitTestVisibleProperty, false);
            contentPresenter.SetBinding(ContentPresenter.ContentProperty, new Binding("SelectionBoxItem")
            {
                RelativeSource = new RelativeSource(RelativeSourceMode.TemplatedParent)
            });
            contentPresenter.SetValue(FrameworkElement.MarginProperty, new Thickness(11, 0, 30, 0));
            contentPresenter.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            contentPresenter.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Left);
            rootGrid.AppendChild(contentPresenter);

            FrameworkElementFactory popup = new FrameworkElementFactory(typeof(Popup), "PART_Popup");
            popup.SetValue(Popup.PlacementProperty, PlacementMode.Bottom);
            popup.SetValue(Popup.VerticalOffsetProperty, 4.0);
            popup.SetValue(Popup.AllowsTransparencyProperty, true);
            popup.SetValue(Popup.FocusableProperty, false);
            popup.SetValue(Popup.PopupAnimationProperty, PopupAnimation.Fade);
            popup.SetBinding(Popup.IsOpenProperty, new Binding("IsDropDownOpen")
            {
                RelativeSource = new RelativeSource(RelativeSourceMode.TemplatedParent)
            });

            FrameworkElementFactory dropDownBorder = new FrameworkElementFactory(typeof(Border), "DropDownBorder");
            dropDownBorder.SetValue(Border.BackgroundProperty, popupBgBrush);
            dropDownBorder.SetValue(Border.BorderBrushProperty, popupStrokeBrush);
            dropDownBorder.SetValue(Border.BorderThicknessProperty, new Thickness(1));
            dropDownBorder.SetValue(Border.CornerRadiusProperty, new CornerRadius(8));
            dropDownBorder.SetValue(Border.PaddingProperty, new Thickness(4));
            dropDownBorder.SetValue(FrameworkElement.MinWidthProperty, width);

            FrameworkElementFactory itemsPanel = new FrameworkElementFactory(typeof(StackPanel));
            itemsPanel.SetValue(Panel.IsItemsHostProperty, true);
            dropDownBorder.AppendChild(itemsPanel);
            popup.AppendChild(dropDownBorder);
            rootGrid.AppendChild(popup);
            comboTemplate.VisualTree = rootGrid;

            return new ComboBox
            {
                Width = width,
                Height = 32,
                VerticalAlignment = VerticalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                FontSize = 12.5,
                Foreground = fgBrush,
                Cursor = Cursors.Hand,
                Focusable = false,
                Template = comboTemplate
            };
        }

        private static ComboBoxItem CreateThemedComboBoxItem(string label, object tag, bool isDark, Color accentColor)
        {
            Brush fgBrush = FrozenBrush(isDark ? Colors.White : Color.FromArgb(0xE4, 0x00, 0x00, 0x00));
            Brush hoverBrush = FrozenBrush(isDark ? Color.FromArgb(0x14, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x09, 0x00, 0x00, 0x00));
            Brush selBrush = FrozenBrush(isDark ? Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x0C, 0x00, 0x00, 0x00));
            Brush accentBrush = FrozenBrush(accentColor);

            // HomeVPN ThemeResources.xaml style ComboBoxItem with left 3x16 WinUI 3 Accent Pill!
            ControlTemplate itemTemplate = new ControlTemplate(typeof(ComboBoxItem));
            FrameworkElementFactory outerGrid = new FrameworkElementFactory(typeof(Grid));
            outerGrid.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 1, 0, 1));

            FrameworkElementFactory itemBorder = new FrameworkElementFactory(typeof(Border), "Option");
            itemBorder.SetValue(Border.BackgroundProperty, Brushes.Transparent);
            itemBorder.SetValue(Border.CornerRadiusProperty, new CornerRadius(5));
            itemBorder.SetValue(Border.PaddingProperty, new Thickness(12, 0, 12, 0));
            itemBorder.SetValue(FrameworkElement.HeightProperty, 32.0);

            FrameworkElementFactory cp = new FrameworkElementFactory(typeof(ContentPresenter));
            cp.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            itemBorder.AppendChild(cp);
            outerGrid.AppendChild(itemBorder);

            FrameworkElementFactory pill = new FrameworkElementFactory(typeof(Border), "Pill");
            pill.SetValue(FrameworkElement.WidthProperty, 3.0);
            pill.SetValue(FrameworkElement.HeightProperty, 16.0);
            pill.SetValue(Border.CornerRadiusProperty, new CornerRadius(1.5));
            pill.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Left);
            pill.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            pill.SetValue(Border.BackgroundProperty, accentBrush);
            pill.SetValue(UIElement.VisibilityProperty, Visibility.Collapsed);
            outerGrid.AppendChild(pill);

            itemTemplate.VisualTree = outerGrid;

            Trigger hoverTrig = new Trigger { Property = ComboBoxItem.IsHighlightedProperty, Value = true };
            hoverTrig.Setters.Add(new Setter(Border.BackgroundProperty, hoverBrush, "Option"));
            itemTemplate.Triggers.Add(hoverTrig);

            Trigger selTrig = new Trigger { Property = ListBoxItem.IsSelectedProperty, Value = true };
            selTrig.Setters.Add(new Setter(Border.BackgroundProperty, selBrush, "Option"));
            selTrig.Setters.Add(new Setter(UIElement.VisibilityProperty, Visibility.Visible, "Pill"));
            itemTemplate.Triggers.Add(selTrig);

            return new ComboBoxItem
            {
                Content = label,
                Tag = tag,
                Foreground = fgBrush,
                Cursor = Cursors.Hand,
                Template = itemTemplate
            };
        }

        private static SolidColorBrush FrozenBrush(Color c)
        {
            SolidColorBrush b = new SolidColorBrush(c);
            b.Freeze();
            return b;
        }
    }
}
