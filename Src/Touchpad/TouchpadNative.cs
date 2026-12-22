// MIT License - FluentOsdPro Touchpad Subsystem
// Inspired by & credits to MIT-licensed open-source projects:
// - emoacht/RawInput.Touchpad (https://github.com/emoacht/RawInput.Touchpad)
// - yuyisheshen/ThreeFingerDrag-Windows (https://github.com/yuyisheshen/ThreeFingerDrag-Windows)
// - klkvsk/precise-three-fingers-drag (https://github.com/klkvsk/precise-three-fingers-drag)

using System;
using System.Runtime.InteropServices;

namespace FluentOsdPro.Touchpad
{
    internal static class TouchpadNative
    {
        public const int WM_DESTROY = 0x0002;
        public const int WM_QUIT = 0x0012;
        public const int WM_INPUT_DEVICE_CHANGE = 0x00FE;
        public const int WM_INPUT = 0x00FF;
        public const int WM_APP_FORCE_RELEASE = 0x8001;
        public const int WM_APP_CANCEL_RELAY = 0x8002;

        public const int GIDC_ARRIVAL = 1;
        public const int GIDC_REMOVAL = 2;

        public const uint RIM_TYPEMOUSE = 0;
        public const uint RIM_TYPEKEYBOARD = 1;
        public const uint RIM_TYPEHID = 2;

        public const uint RID_INPUT = 0x10000003;
        public const uint RIDI_PREPARSEDDATA = 0x20000005;
        public const uint RIDI_DEVICENAME = 0x20000007;
        public const uint RIDI_DEVICEINFO = 0x2000000B;

        public const uint RIDEV_REMOVE = 0x00000001;
        public const uint RIDEV_INPUTSINK = 0x00000100;
        public const uint RIDEV_DEVNOTIFY = 0x00002000;

        public const ushort HidUsagePageGenericDesktop = 0x0001;
        public const ushort HidUsagePageDigitizer = 0x000D;
        public const ushort HidUsageTouchpad = 0x0005;
        public const ushort HidUsageMouse = 0x0002;
        public const ushort HidUsageKeyboard = 0x0006;
        public const ushort RI_KEY_BREAK = 0x0001;

        public const ushort HidUsageX = 0x0030;
        public const ushort HidUsageY = 0x0031;
        public const ushort HidUsageTipSwitch = 0x0042;
        public const ushort HidUsageConfidence = 0x0047;
        public const ushort HidUsageContactId = 0x0051;
        public const ushort HidUsageContactCount = 0x0054;
        public const ushort HidUsageScanTime = 0x0056;

        public const int HIDP_STATUS_SUCCESS = 0x00110000;

        public const ushort RI_MOUSE_LEFT_BUTTON_DOWN = 0x0001;
        public const ushort RI_MOUSE_LEFT_BUTTON_UP = 0x0002;
        public const ushort RI_MOUSE_RIGHT_BUTTON_DOWN = 0x0004;
        public const ushort RI_MOUSE_RIGHT_BUTTON_UP = 0x0008;
        public const ushort RI_MOUSE_WHEEL = 0x0400;
        public const ushort RI_MOUSE_HWHEEL = 0x0800;

        private const uint INPUT_MOUSE = 0;
        private const uint MOUSEEVENTF_MOVE = 0x0001;
        private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
        private const uint MOUSEEVENTF_LEFTUP = 0x0004;
        private const uint MOUSEEVENTF_MOVE_NOCOALESCE = 0x2000;

        private const int CURSOR_SHOWING = 0x00000001;
        private const int IDC_IBEAM = 32513;

        public const uint QS_ALLINPUT = 0x04FF;
        public const uint MWMO_INPUTAVAILABLE = 0x0004;
        public const uint PM_REMOVE = 0x0001;

        public static readonly IntPtr HWND_MESSAGE = new IntPtr(-3);
        public static readonly IntPtr OurTouchpadExtraInfo = new IntPtr(0x464F5344); // 'FOSD'

        private static readonly int InputStructSize = Marshal.SizeOf(typeof(INPUT));
        private static readonly int CursorInfoStructSize = Marshal.SizeOf(typeof(CURSORINFO));
        private static readonly IntPtr SystemIBeamCursor = LoadCursor(IntPtr.Zero, new IntPtr(IDC_IBEAM));

        public enum HIDP_REPORT_TYPE
        {
            HidP_Input = 0,
            HidP_Output = 1,
            HidP_Feature = 2
        }

        public delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct WNDCLASSEXW
        {
            public uint cbSize;
            public uint style;
            public WndProcDelegate lpfnWndProc;
            public int cbClsExtra;
            public int cbWndExtra;
            public IntPtr hInstance;
            public IntPtr hIcon;
            public IntPtr hCursor;
            public IntPtr hbrBackground;
            public string lpszMenuName;
            public string lpszClassName;
            public IntPtr hIconSm;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct POINT
        {
            public int X;
            public int Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct MSG
        {
            public IntPtr hwnd;
            public uint message;
            public IntPtr wParam;
            public IntPtr lParam;
            public uint time;
            public POINT pt;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct RAWINPUTDEVICELIST
        {
            public IntPtr hDevice;
            public uint dwType;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct RAWINPUTDEVICE
        {
            public ushort usUsagePage;
            public ushort usUsage;
            public uint dwFlags;
            public IntPtr hwndTarget;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct RAWINPUTHEADER
        {
            public uint dwType;
            public uint dwSize;
            public IntPtr hDevice;
            public IntPtr wParam;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct RAWHID
        {
            public uint dwSizeHid;
            public uint dwCount;
        }

        [StructLayout(LayoutKind.Explicit)]
        public struct RAWMOUSE
        {
            [FieldOffset(0)]
            public ushort usFlags;
            [FieldOffset(4)]
            public uint ulButtons;
            [FieldOffset(4)]
            public ushort usButtonFlags;
            [FieldOffset(6)]
            public ushort usButtonData;
            [FieldOffset(8)]
            public uint ulRawButtons;
            [FieldOffset(12)]
            public int lLastX;
            [FieldOffset(16)]
            public int lLastY;
            [FieldOffset(20)]
            public uint ulExtraInformation;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct RID_DEVICE_INFO_HID
        {
            public uint dwVendorId;
            public uint dwProductId;
            public uint dwVersionNumber;
            public ushort usUsagePage;
            public ushort usUsage;
        }

        [StructLayout(LayoutKind.Explicit)]
        public struct RID_DEVICE_INFO
        {
            [FieldOffset(0)]
            public uint cbSize;
            [FieldOffset(4)]
            public uint dwType;
            [FieldOffset(8)]
            public RID_DEVICE_INFO_HID hid;
            [FieldOffset(8)]
            public ulong Padding0;
            [FieldOffset(16)]
            public ulong Padding1;
            [FieldOffset(24)]
            public ulong Padding2;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct HIDP_CAPS
        {
            public ushort Usage;
            public ushort UsagePage;
            public ushort InputReportByteLength;
            public ushort OutputReportByteLength;
            public ushort FeatureReportByteLength;
            public ushort R0, R1, R2, R3, R4, R5, R6, R7, R8, R9, R10, R11, R12, R13, R14, R15, R16;
            public ushort NumberLinkCollectionNodes;
            public ushort NumberInputButtonCaps;
            public ushort NumberInputValueCaps;
            public ushort NumberInputDataIndices;
            public ushort NumberOutputButtonCaps;
            public ushort NumberOutputValueCaps;
            public ushort NumberOutputDataIndices;
            public ushort NumberFeatureButtonCaps;
            public ushort NumberFeatureValueCaps;
            public ushort NumberFeatureDataIndices;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct HIDP_VALUE_CAPS
        {
            public ushort UsagePage;
            public byte ReportID;
            public byte IsAlias;
            public ushort BitField;
            public ushort LinkCollection;
            public ushort LinkUsage;
            public ushort LinkUsagePage;
            public byte IsRange;
            public byte IsStringRange;
            public byte IsDesignatorRange;
            public byte IsAbsolute;
            public byte HasNull;
            public byte Reserved;
            public ushort BitSize;
            public ushort ReportCount;
            public ushort R0, R1, R2, R3, R4;
            public uint UnitsExp;
            public uint Units;
            public int LogicalMin;
            public int LogicalMax;
            public int PhysicalMin;
            public int PhysicalMax;
            public ushort UsageMin;
            public ushort UsageMax;
            public ushort StringMin;
            public ushort StringMax;
            public ushort DesignatorMin;
            public ushort DesignatorMax;
            public ushort DataIndexMin;
            public ushort DataIndexMax;

            public ushort NotRangeUsage => UsageMin;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct HIDP_BUTTON_CAPS
        {
            public ushort UsagePage;
            public byte ReportID;
            public byte IsAlias;
            public ushort BitField;
            public ushort LinkCollection;
            public ushort LinkUsage;
            public ushort LinkUsagePage;
            public byte IsRange;
            public byte IsStringRange;
            public byte IsDesignatorRange;
            public byte IsAbsolute;
            public uint R0, R1, R2, R3, R4, R5, R6, R7, R8, R9;
            public ushort UsageMin;
            public ushort UsageMax;
            public ushort StringMin;
            public ushort StringMax;
            public ushort DesignatorMin;
            public ushort DesignatorMax;
            public ushort DataIndexMin;
            public ushort DataIndexMax;

            public ushort NotRangeUsage => UsageMin;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct CURSORINFO
        {
            public int cbSize;
            public int flags;
            public IntPtr hCursor;
            public POINT ptScreenPos;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct INPUT
        {
            public uint type;
            public InputUnion u;
        }

        [StructLayout(LayoutKind.Explicit)]
        private struct InputUnion
        {
            [FieldOffset(0)]
            public MOUSEINPUT mi;
            [FieldOffset(0)]
            public KEYBDINPUT ki;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MOUSEINPUT
        {
            public int dx;
            public int dy;
            public uint mouseData;
            public uint dwFlags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct KEYBDINPUT
        {
            public ushort wVk;
            public ushort wScan;
            public uint dwFlags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr GetModuleHandleW(string lpModuleName);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern ushort RegisterClassExW(ref WNDCLASSEXW lpwcx);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr CreateWindowExW(
            uint dwExStyle,
            string lpClassName,
            string lpWindowName,
            uint dwStyle,
            int x,
            int y,
            int nWidth,
            int nHeight,
            IntPtr hWndParent,
            IntPtr hMenu,
            IntPtr hInstance,
            IntPtr lpParam);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool DestroyWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern IntPtr DefWindowProcW(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool PostMessageW(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool PeekMessageW(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax, uint wRemoveMsg);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool TranslateMessage(ref MSG lpMsg);

        [DllImport("user32.dll")]
        public static extern IntPtr DispatchMessageW(ref MSG lpMsg);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern uint MsgWaitForMultipleObjectsEx(
            uint nCount,
            IntPtr[] pHandles,
            uint dwMilliseconds,
            uint dwWakeMask,
            uint dwFlags);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern uint GetRawInputDeviceList(
            [Out] RAWINPUTDEVICELIST[] pRawInputDeviceList,
            ref uint puiNumDevices,
            uint cbSize);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool RegisterRawInputDevices(
            [In] RAWINPUTDEVICE[] pRawInputDevices,
            uint uiNumDevices,
            uint cbSize);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern uint GetRawInputData(
            IntPtr hRawInput,
            uint uiCommand,
            IntPtr pData,
            ref uint pcbSize,
            uint cbSizeHeader);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern uint GetRawInputDeviceInfoW(
            IntPtr hDevice,
            uint uiCommand,
            IntPtr pData,
            ref uint pcbSize);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern uint GetRawInputDeviceInfoW(
            IntPtr hDevice,
            uint uiCommand,
            ref RID_DEVICE_INFO pData,
            ref uint pcbSize);

        [DllImport("hid.dll")]
        public static extern int HidP_GetCaps(IntPtr PreparsedData, out HIDP_CAPS Capabilities);

        [DllImport("hid.dll")]
        public static extern int HidP_GetValueCaps(
            HIDP_REPORT_TYPE ReportType,
            [Out] HIDP_VALUE_CAPS[] ValueCaps,
            ref ushort ValueCapsLength,
            IntPtr PreparsedData);

        [DllImport("hid.dll")]
        public static extern int HidP_GetButtonCaps(
            HIDP_REPORT_TYPE ReportType,
            [Out] HIDP_BUTTON_CAPS[] ButtonCaps,
            ref ushort ButtonCapsLength,
            IntPtr PreparsedData);

        [DllImport("hid.dll")]
        public static extern int HidP_GetUsageValue(
            HIDP_REPORT_TYPE ReportType,
            ushort UsagePage,
            ushort LinkCollection,
            ushort Usage,
            out uint UsageValue,
            IntPtr PreparsedData,
            IntPtr Report,
            uint ReportLength);

        [DllImport("hid.dll")]
        public static extern int HidP_GetUsages(
            HIDP_REPORT_TYPE ReportType,
            ushort UsagePage,
            ushort LinkCollection,
            [Out] ushort[] UsageList,
            ref uint UsageLength,
            IntPtr PreparsedData,
            IntPtr Report,
            uint ReportLength);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint SendInput(uint nInputs, ref INPUT pInputs, int cbSize);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetCursorPos(out POINT lpPoint);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetCursorInfo(ref CURSORINFO pci);

        [DllImport("user32.dll")]
        private static extern IntPtr LoadCursor(IntPtr hInstance, IntPtr lpCursorName);

        public static void SendLeftDown()
        {
            INPUT input = new INPUT
            {
                type = INPUT_MOUSE
            };
            input.u.mi.dwFlags = MOUSEEVENTF_LEFTDOWN;
            input.u.mi.dwExtraInfo = OurTouchpadExtraInfo;
            SendInput(1, ref input, InputStructSize);
        }

        public static void SendLeftUp()
        {
            INPUT input = new INPUT
            {
                type = INPUT_MOUSE
            };
            input.u.mi.dwFlags = MOUSEEVENTF_LEFTUP;
            input.u.mi.dwExtraInfo = OurTouchpadExtraInfo;
            SendInput(1, ref input, InputStructSize);
        }

        public static void SendMoveRelative(int dx, int dy)
        {
            if (dx == 0 && dy == 0)
            {
                return;
            }

            INPUT input = new INPUT
            {
                type = INPUT_MOUSE
            };
            input.u.mi.dx = dx;
            input.u.mi.dy = dy;
            // Omit MOUSEEVENTF_MOVE_NOCOALESCE so Chromium/Electron apps (e.g. VS Code sash resize)
            // can coalesce WM_MOUSEMOVE normally during heavy layout frames without backlog jumps.
            input.u.mi.dwFlags = MOUSEEVENTF_MOVE;
            input.u.mi.dwExtraInfo = OurTouchpadExtraInfo;
            SendInput(1, ref input, InputStructSize);
        }

        public static bool IsTextIBeamCursorActive()
        {
            if (SystemIBeamCursor == IntPtr.Zero)
            {
                return false;
            }

            CURSORINFO ci = new CURSORINFO
            {
                cbSize = CursorInfoStructSize
            };
            return GetCursorInfo(ref ci) &&
                   (ci.flags & CURSOR_SHOWING) != 0 &&
                   ci.hCursor == SystemIBeamCursor;
        }

        public static bool HasPrecisionTouchpadHardware()
        {
            try
            {
                uint count = 0;
                uint itemSize = (uint)Marshal.SizeOf(typeof(RAWINPUTDEVICELIST));
                if (GetRawInputDeviceList(null, ref count, itemSize) != 0 || count == 0)
                {
                    return false;
                }

                RAWINPUTDEVICELIST[] list = new RAWINPUTDEVICELIST[count];
                uint fetched = GetRawInputDeviceList(list, ref count, itemSize);
                if (fetched == unchecked((uint)-1))
                {
                    return false;
                }

                for (int i = 0; i < fetched && i < list.Length; i++)
                {
                    if (list[i].dwType != RIM_TYPEHID || list[i].hDevice == IntPtr.Zero)
                    {
                        continue;
                    }

                    uint infoSize = (uint)Marshal.SizeOf(typeof(RID_DEVICE_INFO));
                    RID_DEVICE_INFO info = new RID_DEVICE_INFO { cbSize = infoSize };
                    if (GetRawInputDeviceInfoW(list[i].hDevice, RIDI_DEVICEINFO, ref info, ref infoSize) == unchecked((uint)-1))
                    {
                        continue;
                    }

                    if (info.hid.usUsagePage == HidUsagePageDigitizer &&
                        info.hid.usUsage == HidUsageTouchpad)
                    {
                        return true;
                    }
                }
            }
            catch
            {
            }

            return false;
        }
    }
}
