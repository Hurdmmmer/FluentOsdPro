// MIT License - FluentOsdPro Touchpad Subsystem
// Dedicated high-priority HWND_MESSAGE native message-pump thread for zero-latency Precision Touchpad WM_INPUT processing.

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;

namespace FluentOsdPro.Touchpad
{
    internal static class TouchpadThreeFingerDragService
    {
        private const string WindowClassName = "FluentOsdPro_TouchpadRawInputSink";

        private static readonly object LifecycleLock = new object();
        private static readonly TouchpadNative.WndProcDelegate SharedWndProc = RawInputWndProc;

        private static Thread _workerThread;
        private static IntPtr _messageHwnd = IntPtr.Zero;
        private static volatile bool _running;
        private static volatile bool _enabled = true;
        private static volatile bool _hasHardware;
        private static volatile int _liveContactCount;
        private static volatile bool _uiDiagnosticsSubscribed;

        // Lock-free atomic pairing for LeftDown/LeftUp + instant relay drop before Ctrl+C / Backspace
        private static int _leftButtonDownState;
        private static volatile bool _awaitingRelayState;

        private static IntPtr _rawBuffer = IntPtr.Zero;
        private static int _rawBufferCapacity;
        private static readonly Dictionary<IntPtr, HidTouchpadDevice> _devices = new Dictionary<IntPtr, HidTouchpadDevice>();
        private static readonly ThreeFingerDragEngine _engine = new ThreeFingerDragEngine();
        private static bool _classRegistered;

        public static event Action<int, bool> LiveContactChanged;

        public static bool HasTouchpadHardware => _hasHardware;
        public static int CurrentContactCount => _liveContactCount;

        public static bool IsEnabled
        {
            get => _enabled;
            set
            {
                _enabled = value;
                if (!value)
                {
                    RequestForceRelease();
                }
            }
        }

        internal static void SetAwaitingRelayState(bool awaiting)
        {
            _awaitingRelayState = awaiting;
        }

        internal static void EnsureLeftDownSent()
        {
            if (Interlocked.CompareExchange(ref _leftButtonDownState, 1, 0) == 0)
            {
                TouchpadNative.SendLeftDown();
            }
        }

        internal static void EnsureLeftUpSent()
        {
            _awaitingRelayState = false;
            if (Interlocked.Exchange(ref _leftButtonDownState, 0) == 1)
            {
                TouchpadNative.SendLeftUp();
            }
        }

        /// <summary>
        /// Called synchronously from WH_KEYBOARD_LL before Ctrl+C / Backspace / Delete reaches the foreground app,
        /// eliminating macOS's notorious "Dead Second" typing/copying block during the drag continuation window.
        /// </summary>
        public static void ReleaseRelayBeforeKeystroke()
        {
            if (!_awaitingRelayState)
            {
                return;
            }

            EnsureLeftUpSent();
            IntPtr hwnd = _messageHwnd;
            if (hwnd != IntPtr.Zero)
            {
                TouchpadNative.PostMessageW(hwnd, TouchpadNative.WM_APP_CANCEL_RELAY, IntPtr.Zero, IntPtr.Zero);
            }
        }

        public static void SetUiDiagnosticsActive(bool active)
        {
            _uiDiagnosticsSubscribed = active;
            if (!active)
            {
                _liveContactCount = 0;
            }
        }

        public static void Start()
        {
            lock (LifecycleLock)
            {
                if (_running)
                {
                    return;
                }

                _enabled = AppSettings.Current.ThreeFingerDragEnabled;
                _hasHardware = TouchpadNative.HasPrecisionTouchpadHardware();
                _running = true;

                _workerThread = new Thread(RunNativeInputThread)
                {
                    IsBackground = true,
                    Name = "FluentOsdPro_TouchpadInputThread",
                    Priority = ThreadPriority.Highest
                };
                _workerThread.Start();
            }
        }

        public static void Stop()
        {
            IntPtr hwndToQuit;
            Thread threadToJoin;

            lock (LifecycleLock)
            {
                if (!_running)
                {
                    return;
                }

                _running = false;
                hwndToQuit = _messageHwnd;
                threadToJoin = _workerThread;
                _workerThread = null;
            }

            EnsureLeftUpSent();

            if (hwndToQuit != IntPtr.Zero)
            {
                TouchpadNative.PostMessageW(hwndToQuit, TouchpadNative.WM_APP_FORCE_RELEASE, IntPtr.Zero, IntPtr.Zero);
                TouchpadNative.PostMessageW(hwndToQuit, TouchpadNative.WM_QUIT, IntPtr.Zero, IntPtr.Zero);
            }

            try
            {
                threadToJoin?.Join(600);
            }
            catch
            {
            }
        }

        public static void RequestForceRelease()
        {
            EnsureLeftUpSent();
            IntPtr hwnd = _messageHwnd;
            if (hwnd != IntPtr.Zero)
            {
                TouchpadNative.PostMessageW(hwnd, TouchpadNative.WM_APP_FORCE_RELEASE, IntPtr.Zero, IntPtr.Zero);
            }
        }

        private static void RunNativeInputThread()
        {
            IntPtr hwnd = IntPtr.Zero;
            try
            {
                IntPtr hInstance = TouchpadNative.GetModuleHandleW(null);
                if (!_classRegistered)
                {
                    TouchpadNative.WNDCLASSEXW wc = new TouchpadNative.WNDCLASSEXW
                    {
                        cbSize = (uint)Marshal.SizeOf(typeof(TouchpadNative.WNDCLASSEXW)),
                        lpfnWndProc = SharedWndProc,
                        hInstance = hInstance,
                        lpszClassName = WindowClassName
                    };
                    TouchpadNative.RegisterClassExW(ref wc);
                    _classRegistered = true;
                }

                hwnd = TouchpadNative.CreateWindowExW(
                    0,
                    WindowClassName,
                    "FluentOsdPro_TouchpadSink",
                    0,
                    0, 0, 0, 0,
                    TouchpadNative.HWND_MESSAGE,
                    IntPtr.Zero,
                    hInstance,
                    IntPtr.Zero);

                if (hwnd == IntPtr.Zero)
                {
                    Program.LogError("[Touchpad] Failed to create HWND_MESSAGE sink window.", null);
                    return;
                }

                _messageHwnd = hwnd;

                // Register Precision Touchpad (0x0D/0x05) + Mouse buttons (0x01/0x02) + Keyboard fallback (0x01/0x06)
                TouchpadNative.RAWINPUTDEVICE[] rids = new TouchpadNative.RAWINPUTDEVICE[3];
                rids[0] = new TouchpadNative.RAWINPUTDEVICE
                {
                    usUsagePage = TouchpadNative.HidUsagePageDigitizer,
                    usUsage = TouchpadNative.HidUsageTouchpad,
                    dwFlags = TouchpadNative.RIDEV_INPUTSINK | TouchpadNative.RIDEV_DEVNOTIFY,
                    hwndTarget = hwnd
                };
                rids[1] = new TouchpadNative.RAWINPUTDEVICE
                {
                    usUsagePage = TouchpadNative.HidUsagePageGenericDesktop,
                    usUsage = TouchpadNative.HidUsageMouse,
                    dwFlags = TouchpadNative.RIDEV_INPUTSINK,
                    hwndTarget = hwnd
                };
                rids[2] = new TouchpadNative.RAWINPUTDEVICE
                {
                    usUsagePage = TouchpadNative.HidUsagePageGenericDesktop,
                    usUsage = TouchpadNative.HidUsageKeyboard,
                    dwFlags = TouchpadNative.RIDEV_INPUTSINK,
                    hwndTarget = hwnd
                };

                uint ridSize = (uint)Marshal.SizeOf(typeof(TouchpadNative.RAWINPUTDEVICE));
                if (!TouchpadNative.RegisterRawInputDevices(rids, (uint)rids.Length, ridSize))
                {
                    TouchpadNative.RegisterRawInputDevices(new[] { rids[0] }, 1, ridSize);
                }

                Program.LogInfo("[Touchpad] Dedicated Highest-priority RawInput thread started (HardwareDetected=" + _hasHardware + ", Enabled=" + _enabled + ").");

                while (_running)
                {
                    while (TouchpadNative.PeekMessageW(out TouchpadNative.MSG msg, IntPtr.Zero, 0, 0, TouchpadNative.PM_REMOVE))
                    {
                        if (msg.message == TouchpadNative.WM_QUIT)
                        {
                            _running = false;
                            break;
                        }

                        TouchpadNative.TranslateMessage(ref msg);
                        TouchpadNative.DispatchMessageW(ref msg);
                    }

                    if (!_running)
                    {
                        break;
                    }

                    // Coalesce all WM_INPUT frames drained in this PeekMessageW wakeup into a single paced SendInput
                    _engine.FlushPendingMove();
                    _engine.OnTimerCheck();
                    if (_uiDiagnosticsSubscribed && !_engine.IsDragging && _liveContactCount != 0)
                    {
                        _liveContactCount = 0;
                        NotifyUiContacts(0, false);
                    }

                    int nextWaitMs = _engine.NextTimeoutMs();
                    uint waitArg = nextWaitMs < 0 ? 0xFFFFFFFFu : (uint)nextWaitMs;
                    TouchpadNative.MsgWaitForMultipleObjectsEx(
                        0,
                        null,
                        waitArg,
                        TouchpadNative.QS_ALLINPUT,
                        TouchpadNative.MWMO_INPUTAVAILABLE);
                }
            }
            catch (Exception ex)
            {
                Program.LogError("[Touchpad] Native input thread crashed", ex);
            }
            finally
            {
                _engine.ForceRelease();
                EnsureLeftUpSent();
                _messageHwnd = IntPtr.Zero;

                foreach (HidTouchpadDevice dev in _devices.Values)
                {
                    dev.Dispose();
                }
                _devices.Clear();

                if (_rawBuffer != IntPtr.Zero)
                {
                    Marshal.FreeHGlobal(_rawBuffer);
                    _rawBuffer = IntPtr.Zero;
                    _rawBufferCapacity = 0;
                }

                if (hwnd != IntPtr.Zero)
                {
                    TouchpadNative.DestroyWindow(hwnd);
                }
            }
        }

        private static IntPtr RawInputWndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
        {
            if (msg == TouchpadNative.WM_INPUT)
            {
                bool touchpadEnabled = _enabled;
                if (touchpadEnabled || Program.IsPassiveFocusBadgeVisibleFast)
                {
                    ProcessRawInput(lParam, touchpadEnabled);
                }
                else if (_engine.IsDragging)
                {
                    _engine.ForceRelease();
                }
                return IntPtr.Zero;
            }

            if (msg == TouchpadNative.WM_APP_CANCEL_RELAY)
            {
                _engine.OnKeyboardActivityWhileRelay();
                if (_uiDiagnosticsSubscribed && !_engine.IsDragging)
                {
                    NotifyUiContacts(_liveContactCount, false);
                }
                return IntPtr.Zero;
            }

            if (msg == TouchpadNative.WM_APP_FORCE_RELEASE)
            {
                _engine.ForceRelease();
                if (_uiDiagnosticsSubscribed)
                {
                    _liveContactCount = 0;
                    NotifyUiContacts(0, false);
                }
                return IntPtr.Zero;
            }

            if (msg == TouchpadNative.WM_INPUT_DEVICE_CHANGE)
            {
                int change = wParam.ToInt32();
                if (change == TouchpadNative.GIDC_ARRIVAL)
                {
                    _hasHardware = true;
                }
                else if (change == TouchpadNative.GIDC_REMOVAL)
                {
                    if (_devices.TryGetValue(lParam, out HidTouchpadDevice removed))
                    {
                        removed.Dispose();
                        _devices.Remove(lParam);
                    }
                    _hasHardware = TouchpadNative.HasPrecisionTouchpadHardware();
                }
                return IntPtr.Zero;
            }

            return TouchpadNative.DefWindowProcW(hWnd, msg, wParam, lParam);
        }

        private static void EnsureRawBuffer(int requiredBytes)
        {
            if (_rawBufferCapacity >= requiredBytes)
            {
                return;
            }

            int nextCap = Math.Max(requiredBytes, _rawBufferCapacity == 0 ? 512 : _rawBufferCapacity * 2);
            IntPtr newBuf = Marshal.AllocHGlobal(nextCap);
            if (_rawBuffer != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(_rawBuffer);
            }
            _rawBuffer = newBuf;
            _rawBufferCapacity = nextCap;
        }

        private static void ProcessRawInput(IntPtr hRawInput, bool touchpadEnabled)
        {
            uint size = 0;
            uint headerSize = (uint)Marshal.SizeOf(typeof(TouchpadNative.RAWINPUTHEADER));
            if (TouchpadNative.GetRawInputData(hRawInput, TouchpadNative.RID_INPUT, IntPtr.Zero, ref size, headerSize) != 0 ||
                size < headerSize ||
                size > 65536)
            {
                return;
            }

            EnsureRawBuffer((int)size);
            if (TouchpadNative.GetRawInputData(hRawInput, TouchpadNative.RID_INPUT, _rawBuffer, ref size, headerSize) != size)
            {
                return;
            }

            TouchpadNative.RAWINPUTHEADER header = (TouchpadNative.RAWINPUTHEADER)Marshal.PtrToStructure(
                _rawBuffer,
                typeof(TouchpadNative.RAWINPUTHEADER));

            if (header.dwType == TouchpadNative.RIM_TYPEKEYBOARD)
            {
                if (touchpadEnabled && _awaitingRelayState && size >= headerSize + 16)
                {
                    ushort flags = (ushort)Marshal.ReadInt16(_rawBuffer, (int)headerSize + 2);
                    if ((flags & TouchpadNative.RI_KEY_BREAK) == 0)
                    {
                        _engine.OnKeyboardActivityWhileRelay();
                        if (_uiDiagnosticsSubscribed && !_engine.IsDragging)
                        {
                            NotifyUiContacts(_liveContactCount, false);
                        }
                    }
                }
                return;
            }

            if (header.dwType == TouchpadNative.RIM_TYPEMOUSE)
            {
                bool checkScroll = Program.IsPassiveFocusBadgeVisibleFast;
                bool checkTouchpadClick = touchpadEnabled &&
                                          (_engine.IsDragging || _liveContactCount > 0) &&
                                          header.hDevice != IntPtr.Zero;
                if ((checkScroll || checkTouchpadClick) && size >= headerSize + 24)
                {
                    TouchpadNative.RAWMOUSE mouse = (TouchpadNative.RAWMOUSE)Marshal.PtrToStructure(
                        IntPtr.Add(_rawBuffer, (int)headerSize),
                        typeof(TouchpadNative.RAWMOUSE));

                    ushort btnFlags = mouse.usButtonFlags;
                    if (checkScroll &&
                        (btnFlags & (TouchpadNative.RI_MOUSE_WHEEL | TouchpadNative.RI_MOUSE_HWHEEL)) != 0)
                    {
                        Program.NotifyUserScrolledFromRawInput("MouseWheel");
                    }

                    if (checkTouchpadClick &&
                        (btnFlags & (TouchpadNative.RI_MOUSE_LEFT_BUTTON_DOWN |
                                     TouchpadNative.RI_MOUSE_LEFT_BUTTON_UP |
                                     TouchpadNative.RI_MOUSE_RIGHT_BUTTON_DOWN |
                                     TouchpadNative.RI_MOUSE_RIGHT_BUTTON_UP)) != 0)
                    {
                        _engine.OnPhysicalMouseClickActivity();
                    }
                }
                return;
            }

            if (!touchpadEnabled || header.dwType != TouchpadNative.RIM_TYPEHID || header.hDevice == IntPtr.Zero)
            {
                return;
            }

            _hasHardware = true;
            if (!_devices.TryGetValue(header.hDevice, out HidTouchpadDevice device))
            {
                device = HidTouchpadDevice.Create(header.hDevice);
                _devices[header.hDevice] = device;
            }

            if (!device.IsValid)
            {
                return;
            }

            int hidHeaderOffset = (int)headerSize;
            int rawHidStructSize = Marshal.SizeOf(typeof(TouchpadNative.RAWHID));
            if (size < hidHeaderOffset + rawHidStructSize)
            {
                return;
            }

            TouchpadNative.RAWHID rawHid = (TouchpadNative.RAWHID)Marshal.PtrToStructure(
                IntPtr.Add(_rawBuffer, hidHeaderOffset),
                typeof(TouchpadNative.RAWHID));

            if (rawHid.dwSizeHid == 0 || rawHid.dwCount == 0)
            {
                return;
            }

            long totalPayloadBytes = (long)rawHid.dwSizeHid * rawHid.dwCount;
            int firstReportOffset = hidHeaderOffset + rawHidStructSize;
            if (totalPayloadBytes <= 0 || firstReportOffset + totalPayloadBytes > size)
            {
                return;
            }

            int sensitivity = AppSettings.Current.ThreeFingerDragSensitivity;
            TouchpadReleaseMode releaseMode = AppSettings.Current.ThreeFingerReleaseMode;

            for (uint i = 0; i < rawHid.dwCount; i++)
            {
                IntPtr reportPtr = IntPtr.Add(_rawBuffer, firstReportOffset + (int)(i * rawHid.dwSizeHid));
                if (device.TryParseReport(reportPtr, rawHid.dwSizeHid, out List<TouchpadFingerPoint> contacts))
                {
                    int cnt = contacts != null ? contacts.Count : 0;
                    _engine.ProcessFrame(contacts, sensitivity, releaseMode);

                    if (_uiDiagnosticsSubscribed)
                    {
                        _liveContactCount = cnt;
                        NotifyUiContacts(cnt, _engine.IsDragging);
                    }
                }
            }
        }

        private static void NotifyUiContacts(int count, bool dragging)
        {
            Action<int, bool> handler = LiveContactChanged;
            if (handler != null)
            {
                try
                {
                    handler(count, dragging);
                }
                catch
                {
                }
            }
        }
    }
}
