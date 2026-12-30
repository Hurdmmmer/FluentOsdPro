using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Threading;

namespace FluentOsdPro
{
    internal sealed class InputMethodChangedEventArgs : EventArgs
    {
        public InputMethodChangedEventArgs(InputMethodSnapshot snapshot)
        {
            Snapshot = snapshot;
        }

        public InputMethodSnapshot Snapshot { get; }
    }

    internal sealed class InputMethodMonitor : IDisposable
    {
        private const uint WmImeControl = 0x0283;
        private const int ImcGetConversionMode = 0x0001;
        private const int ImcSetConversionMode = 0x0002;
        private const int ImcGetOpenStatus = 0x0005;
        private const int ImcSetOpenStatus = 0x0006;
        private const uint SmtoAbortIfHung = 0x0002;
        private const int PrimaryChinese = 0x04;
        private const int PrimaryEnglish = 0x09;
        private const int PrimaryJapanese = 0x11;
        private const int ImeCmodeNative = 0x0001;
        private const int ImeCmodeKatakana = 0x0002;
        private const int ActivePollIntervalMs = 100;
        private const int IdlePollIntervalMs = 450;
        private const int QuickCheckDelayMs = 18;
        private const int FollowUpCheckDelayMs = 65;
        private const int LateFollowUpCheckDelayMs = 145;
        private const long ActivePollWindowMs = 1400L;

        private readonly DispatcherTimer _timer;
        private readonly DispatcherTimer _quickCheckTimer;
        private readonly DispatcherTimer _followUpCheckTimer;
        private readonly DispatcherTimer _lateFollowUpCheckTimer;
        private readonly InputMethodTracker _tracker;
        private readonly uint _ownPid;
        private long _activePollUntilTick = -10000L;
        private bool _pendingForceEmit;
        private bool _disposed;

        [StructLayout(LayoutKind.Sequential)]
        private struct Win32Rect
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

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

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll")]
        private static extern bool GetGUIThreadInfo(uint idThread, ref GuiThreadInfo lpgui);

        [DllImport("user32.dll")]
        private static extern IntPtr GetKeyboardLayout(uint idThread);

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SendMessageTimeout(
            IntPtr hWnd,
            uint Msg,
            IntPtr wParam,
            IntPtr lParam,
            uint fuFlags,
            uint uTimeout,
            out IntPtr lpdwResult);

        [DllImport("imm32.dll")]
        private static extern IntPtr ImmGetDefaultIMEWnd(IntPtr hWnd);

        public InputMethodMonitor()
        {
            _ownPid = (uint)Process.GetCurrentProcess().Id;
            _tracker = new InputMethodTracker(InputMethodTracker.DefaultWindowQuietMilliseconds);
            _timer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromMilliseconds(IdlePollIntervalMs)
            };
            _timer.Tick += OnTick;

            _quickCheckTimer = new DispatcherTimer(DispatcherPriority.Normal)
            {
                Interval = TimeSpan.FromMilliseconds(QuickCheckDelayMs)
            };
            _quickCheckTimer.Tick += OnQuickCheckTick;

            _followUpCheckTimer = new DispatcherTimer(DispatcherPriority.Normal)
            {
                Interval = TimeSpan.FromMilliseconds(FollowUpCheckDelayMs)
            };
            _followUpCheckTimer.Tick += OnFollowUpCheckTick;

            _lateFollowUpCheckTimer = new DispatcherTimer(DispatcherPriority.Normal)
            {
                Interval = TimeSpan.FromMilliseconds(LateFollowUpCheckDelayMs)
            };
            _lateFollowUpCheckTimer.Tick += OnLateFollowUpCheckTick;
        }

        private void BoostPollCadence(long nowTick)
        {
            _activePollUntilTick = nowTick + ActivePollWindowMs;
            if (_timer.Interval.TotalMilliseconds > ActivePollIntervalMs)
            {
                _timer.Interval = TimeSpan.FromMilliseconds(ActivePollIntervalMs);
            }
        }

        public event EventHandler<InputMethodChangedEventArgs> InputMethodChanged;

        public void NotifyUserImeKeyActivity(bool scheduleQuickCheck = true)
        {
            if (_disposed)
            {
                return;
            }

            long nowTick = Program.MonotonicTickMs();
            _tracker.NotifyUserKeyActivity(nowTick);
            BoostPollCadence(nowTick);

            if (scheduleQuickCheck)
            {
                _quickCheckTimer.Stop();
                _quickCheckTimer.Interval = TimeSpan.FromMilliseconds(QuickCheckDelayMs);
                _quickCheckTimer.Start();
                _followUpCheckTimer.Stop();
                _followUpCheckTimer.Start();
                _lateFollowUpCheckTimer.Stop();
                _lateFollowUpCheckTimer.Start();
            }
        }

        public InputMethodSnapshot CaptureCurrentSnapshot()
        {
            if (_disposed)
            {
                return null;
            }

            return CaptureForegroundSnapshot();
        }

        public void SyncBaselineSilently()
        {
            if (_disposed)
            {
                return;
            }

            InputMethodSnapshot snapshot = CaptureForegroundSnapshot();
            if (snapshot != null && snapshot.Known)
            {
                _tracker.SyncBaselineSilently(snapshot);
            }
        }

        public void EnsureOsdShownForCurrentState()
        {
            if (_disposed)
            {
                return;
            }

            _quickCheckTimer.Stop();
            _followUpCheckTimer.Stop();
            _lateFollowUpCheckTimer.Stop();
            _pendingForceEmit = false;
            long nowTick = Program.MonotonicTickMs();
            _tracker.NotifyUserKeyActivity(nowTick);
            BoostPollCadence(nowTick);
            PollOnce(forceEmit: true);
        }

        public void ScheduleGuaranteedOsdRefresh(int delayMs = 50)
        {
            if (_disposed)
            {
                return;
            }

            long nowTick = Program.MonotonicTickMs();
            _tracker.NotifyUserKeyActivity(nowTick);
            BoostPollCadence(nowTick);
            _pendingForceEmit = true;
            _followUpCheckTimer.Stop();
            _lateFollowUpCheckTimer.Stop();
            _quickCheckTimer.Stop();
            _quickCheckTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(18, delayMs));
            _quickCheckTimer.Start();
        }

        public void NotifyForegroundChanged(IntPtr hwnd)
        {
            if (_disposed || hwnd == IntPtr.Zero || IsTransientOverlayWindow(hwnd))
            {
                return;
            }

            long nowTick = Program.MonotonicTickMs();
            _tracker.ResetWindowQuietPeriod(hwnd, nowTick);
            BoostPollCadence(nowTick);
        }

        private static bool IsTransientOverlayWindow(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero)
            {
                return true;
            }

            StringBuilder classSb = new StringBuilder(64);
            if (GetClassName(hwnd, classSb, classSb.Capacity) > 0)
            {
                string cls = classSb.ToString();
                if (string.Equals(cls, "Shell_TrayWnd", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(cls, "Shell_SecondaryTrayWnd", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(cls, "NotifyIconOverflowWindow", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(cls, "Shell_InputSwitchTopLevelWindow", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(cls, "Shell_InputSwitchDismissOverlay", StringComparison.OrdinalIgnoreCase) ||
                    cls.StartsWith("XamlExplorerHostIslandWindow", StringComparison.OrdinalIgnoreCase) ||
                    cls.IndexOf("XamlIsland", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    string.Equals(cls, "#32768", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        public void Start()
        {
            if (_disposed)
            {
                return;
            }

            PollOnce();
            _timer.Start();
        }

        public void Stop()
        {
            _timer.Stop();
            _quickCheckTimer.Stop();
            _followUpCheckTimer.Stop();
            _lateFollowUpCheckTimer.Stop();
        }

        private void OnQuickCheckTick(object sender, EventArgs e)
        {
            _quickCheckTimer.Stop();
            _quickCheckTimer.Interval = TimeSpan.FromMilliseconds(QuickCheckDelayMs);
            bool force = _pendingForceEmit;
            _pendingForceEmit = false;
            if (PollOnce(forceEmit: force))
            {
                _followUpCheckTimer.Stop();
                _lateFollowUpCheckTimer.Stop();
            }
        }

        private void OnFollowUpCheckTick(object sender, EventArgs e)
        {
            _followUpCheckTimer.Stop();
            if (PollOnce())
            {
                _lateFollowUpCheckTimer.Stop();
            }
        }

        private void OnLateFollowUpCheckTick(object sender, EventArgs e)
        {
            _lateFollowUpCheckTimer.Stop();
            PollOnce();
        }

        private void OnTick(object sender, EventArgs e)
        {
            long nowTick = Program.MonotonicTickMs();
            if (nowTick > _activePollUntilTick && _timer.Interval.TotalMilliseconds < IdlePollIntervalMs)
            {
                _timer.Interval = TimeSpan.FromMilliseconds(IdlePollIntervalMs);
            }
            PollOnce();
        }

        private bool PollOnce(bool forceEmit = false)
        {
            if (!AppSettings.Current.ImeFlyoutEnabled || Program.IsInTransientFocusSession)
            {
                return false;
            }

            InputMethodSnapshot snapshot = CaptureForegroundSnapshot();
            if (snapshot == null)
            {
                return false;
            }

            long nowTick = Program.MonotonicTickMs();

            // 仅当用户主动从非中文布局切至中文输入法 (0x0804) 时尝试激活中文转换态，且以实际回读结果为准，绝不乐观伪造快照
            if (_tracker.IsUserSwitchFromNonChineseToChineseLayout(snapshot, nowTick) &&
                snapshot.ConversionMode != InputConversionModeKind.ChineseMode)
            {
                ForceChineseNativeModeForWindow(snapshot.WindowHandle);
                InputMethodSnapshot verified = CaptureForegroundSnapshot();
                if (verified != null && verified.WindowHandle == snapshot.WindowHandle && verified.Known)
                {
                    snapshot = verified;
                }
                Program.LogInfo("[IME] Requested Chinese Native mode on layout switch -> verified=" +
                                snapshot.LanguageFamily + "/" + snapshot.ConversionMode +
                                " (HWND=" + snapshot.WindowHandle + ", LangId=0x" + snapshot.LangId.ToString("X4") + ")");
            }

            InputMethodSnapshot changed = _tracker.Observe(snapshot, nowTick, forceEmit);
            if (changed != null)
            {
                Program.LogInfo("[IME] Mode changed -> " + changed.LanguageFamily + "/" + changed.ConversionMode +
                                " (HWND=" + changed.WindowHandle + ", LangId=0x" + changed.LangId.ToString("X4") + ")");
                InputMethodChanged?.Invoke(this, new InputMethodChangedEventArgs(changed));
                return true;
            }

            return false;
        }

        private InputMethodSnapshot CaptureForegroundSnapshot()
        {
            IntPtr foregroundWindow = GetForegroundWindow();
            if (foregroundWindow == IntPtr.Zero)
            {
                return null;
            }

            uint processId;
            uint threadId = GetWindowThreadProcessId(foregroundWindow, out processId);
            if (threadId == 0 || processId == 0 || processId == _ownPid)
            {
                return null;
            }

            // Skip shell tray / Win+Space input switcher / popup host windows so volume or tray interactions don't disturb IME tracking
            if (IsTransientOverlayWindow(foregroundWindow))
            {
                return null;
            }

            IntPtr targetWindow = ResolveImeTargetWindow(foregroundWindow, threadId);
            IntPtr hkl = GetKeyboardLayout(threadId);
            int langId = unchecked((ushort)(long)hkl);
            InputLanguageFamily languageFamily = ClassifyLanguage(langId);
            InputConversionModeKind conversionMode = QueryConversionMode(targetWindow, foregroundWindow, languageFamily);

            return new InputMethodSnapshot(
                foregroundWindow,
                langId,
                languageFamily,
                conversionMode);
        }

        private static IntPtr ResolveImeTargetWindow(IntPtr foregroundWindow, uint threadId)
        {
            GuiThreadInfo guiInfo = new GuiThreadInfo
            {
                cbSize = Marshal.SizeOf(typeof(GuiThreadInfo))
            };

            if (GetGUIThreadInfo(threadId, ref guiInfo))
            {
                if (guiInfo.hwndFocus != IntPtr.Zero)
                {
                    return guiInfo.hwndFocus;
                }

                if (guiInfo.hwndActive != IntPtr.Zero)
                {
                    return guiInfo.hwndActive;
                }
            }

            return foregroundWindow;
        }

        private static InputLanguageFamily ClassifyLanguage(int langId)
        {
            switch (langId & 0x3FF)
            {
                case PrimaryChinese:
                    return InputLanguageFamily.Chinese;
                case PrimaryEnglish:
                    return InputLanguageFamily.English;
                case PrimaryJapanese:
                    return InputLanguageFamily.Japanese;
                default:
                    return InputLanguageFamily.Other;
            }
        }

        private static InputConversionModeKind QueryConversionMode(
            IntPtr targetWindow,
            IntPtr foregroundWindow,
            InputLanguageFamily languageFamily)
        {
            if (languageFamily == InputLanguageFamily.English)
            {
                return InputConversionModeKind.EnglishMode;
            }

            if (languageFamily == InputLanguageFamily.Other)
            {
                return InputConversionModeKind.Unknown;
            }

            IntPtr imeWindow = ImmGetDefaultIMEWnd(targetWindow);
            if (imeWindow == IntPtr.Zero && targetWindow != foregroundWindow)
            {
                imeWindow = ImmGetDefaultIMEWnd(foregroundWindow);
            }

            if (imeWindow == IntPtr.Zero)
            {
                return InputConversionModeKind.Unknown;
            }

            if (!TrySendImeControl(imeWindow, ImcGetOpenStatus, out int openStatus))
            {
                return InputConversionModeKind.Unknown;
            }

            bool isOpen = openStatus != 0;
            bool hasConversionMode = TrySendImeControl(imeWindow, ImcGetConversionMode, out int conversionMode);

            if (languageFamily == InputLanguageFamily.Chinese)
            {
                if (!isOpen)
                {
                    return InputConversionModeKind.EnglishMode;
                }

                // 当 IMC_GETCONVERSIONMODE 查询超时或失败时返回 Unknown，避免在英文子模式下盲目兜底误报成「拼」
                if (!hasConversionMode)
                {
                    return InputConversionModeKind.Unknown;
                }

                return (conversionMode & ImeCmodeNative) != 0
                    ? InputConversionModeKind.ChineseMode
                    : InputConversionModeKind.EnglishMode;
            }

            if (languageFamily == InputLanguageFamily.Japanese)
            {
                if (!isOpen)
                {
                    return InputConversionModeKind.DirectInput;
                }

                if (!hasConversionMode || (conversionMode & ImeCmodeNative) == 0)
                {
                    return InputConversionModeKind.DirectInput;
                }

                return (conversionMode & ImeCmodeKatakana) != 0
                    ? InputConversionModeKind.Katakana
                    : InputConversionModeKind.Hiragana;
            }

            return InputConversionModeKind.Unknown;
        }

        private static bool TrySendImeControl(IntPtr imeWindow, int command, out int value)
        {
            value = 0;
            IntPtr result;
            IntPtr ok = SendMessageTimeout(
                imeWindow,
                WmImeControl,
                new IntPtr(command),
                IntPtr.Zero,
                SmtoAbortIfHung,
                60,
                out result);

            if (ok == IntPtr.Zero)
            {
                return false;
            }

            value = result.ToInt32();
            return true;
        }

        private void ForceChineseNativeModeForWindow(IntPtr foregroundWindow)
        {
            if (foregroundWindow == IntPtr.Zero)
            {
                return;
            }

            ApplyChineseNativeModeOnce(foregroundWindow);

            // Re-apply once after 45ms in case Windows TSF initializes the 0x0804 TIP slightly after HKL switch
            DispatcherTimer retryTimer = new DispatcherTimer(DispatcherPriority.Normal)
            {
                Interval = TimeSpan.FromMilliseconds(45)
            };
            retryTimer.Tick += (s, e) =>
            {
                retryTimer.Stop();
                if (!_disposed && GetForegroundWindow() == foregroundWindow)
                {
                    ApplyChineseNativeModeOnce(foregroundWindow);
                }
            };
            retryTimer.Start();
        }

        private static void ApplyChineseNativeModeOnce(IntPtr foregroundWindow)
        {
            try
            {
                uint pid;
                uint threadId = GetWindowThreadProcessId(foregroundWindow, out pid);
                IntPtr targetWindow = threadId != 0 ? ResolveImeTargetWindow(foregroundWindow, threadId) : foregroundWindow;

                IntPtr imeWindow = ImmGetDefaultIMEWnd(targetWindow);
                if (imeWindow == IntPtr.Zero && targetWindow != foregroundWindow)
                {
                    imeWindow = ImmGetDefaultIMEWnd(foregroundWindow);
                }

                if (imeWindow == IntPtr.Zero)
                {
                    return;
                }

                SendMessageTimeout(
                    imeWindow,
                    WmImeControl,
                    new IntPtr(ImcSetOpenStatus),
                    new IntPtr(1),
                    SmtoAbortIfHung,
                    50,
                    out _);

                int baseMode = 0x0400;
                if (TrySendImeControl(imeWindow, ImcGetConversionMode, out int currentMode))
                {
                    baseMode = currentMode;
                }

                int nativeMode = baseMode | ImeCmodeNative;
                SendMessageTimeout(
                    imeWindow,
                    WmImeControl,
                    new IntPtr(ImcSetConversionMode),
                    new IntPtr(nativeMode),
                    SmtoAbortIfHung,
                    50,
                    out _);
            }
            catch
            {
            }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _timer.Stop();
            _timer.Tick -= OnTick;
            _quickCheckTimer.Stop();
            _quickCheckTimer.Tick -= OnQuickCheckTick;
            _followUpCheckTimer.Stop();
            _followUpCheckTimer.Tick -= OnFollowUpCheckTick;
            _lateFollowUpCheckTimer.Stop();
            _lateFollowUpCheckTimer.Tick -= OnLateFollowUpCheckTick;
        }
    }
}
