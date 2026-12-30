using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace FluentOsdPro
{
    /// <summary>
    /// Generic, zero-hardcoding in-process IME caret sampler bridge.
    /// Automatically attaches FluentOsdImeHook.dll (WH_CALLWNDPROC + WH_GETMESSAGE) on-demand ONLY to the UI thread
    /// of foreground windows whose standard Win32/MSAA/UIA caret probes yield nothing (e.g. custom GPU terminals),
    /// detaching immediately when switching back to standard apps.
    /// </summary>
    internal static class ImeHookCaretBridge
    {
        private const string SharedMapName = @"Local\FluentOsdPro_ImeCaret_v1";
        private const string HookDllName = "FluentOsdImeHook.dll";
        private const uint PageReadWrite = 0x04;
        private const uint FileMapAllAccess = 0x000F001F;
        private const uint SddlRevision1 = 1;
        private const long ActiveSwitchReuseMaxAgeMs = 4000L;
        private const long AppSwitchRestoreMaxAgeMs = 15000L;
        private const long LiveMaxAgeMs = 2000L;
        private const int MaxWindowSizeDriftPx = 36;
        private const int EmptyAttachStrikeLimit = 3;
        private const ulong EmptyAttachCooldownMs = 300000UL;

        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        private struct ImeHookSharedState
        {
            public int Seq;
            public int Version;
            public ulong TargetHwnd;
            public ulong SourceHwnd;
            public int ScreenX;
            public int ScreenY;
            public int CaretWidth;
            public int CaretHeight;
            public int RelX;
            public int RelY;
            public int WinWidth;
            public int WinHeight;
            public int SourceKind;
            public int LastCompStyle;
            public int LastMsg;
            public int LastWParam;
            public int ImeActive;
            public int ProtocolFlags;
            public ulong LastSampleTickMs;
            public ulong LastImeSampleTickMs;
            public int TotalEvents;
            public int ImeEvents;
            public int ExplicitPosUpdates;
            public int ImmCtxNulls;
            public int InvalidationGen;
            public int SampleHits;
        }

        private sealed class CachedHookRecord
        {
            public IntPtr TargetHwnd;
            public int RelX;
            public int RelY;
            public int CaretWidth;
            public int CaretHeight;
            public int WinWidth;
            public int WinHeight;
            public int SourceKind;
            public ulong SampleTickMs;
            public ulong ImeSampleTickMs;
            public bool WasActiveWhenLeft;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SecurityAttributes
        {
            public int nLength;
            public IntPtr lpSecurityDescriptor;
            public int bInheritHandle;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Win32Rect
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private delegate bool AttachToThreadDelegate(uint threadId, IntPtr targetRootHwnd);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate void DetachHookDelegate();

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateFileMappingW(
            IntPtr hFile,
            ref SecurityAttributes lpFileMappingAttributes,
            uint flProtect,
            uint dwMaximumSizeHigh,
            uint dwMaximumSizeLow,
            string lpName);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr MapViewOfFile(
            IntPtr hFileMappingObject,
            uint dwDesiredAccess,
            uint dwFileOffsetHigh,
            uint dwFileOffsetLow,
            UIntPtr dwNumberOfBytesToMap);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool UnmapViewOfFile(IntPtr lpBaseAddress);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(IntPtr hObject);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr LoadLibraryW(string lpLibFileName);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool FreeLibrary(IntPtr hLibModule);

        [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)]
        private static extern IntPtr GetProcAddress(IntPtr hModule, string procName);

        [DllImport("kernel32.dll")]
        private static extern IntPtr LocalFree(IntPtr hMem);

        [DllImport("kernel32.dll")]
        private static extern ulong GetTickCount64();

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(
            string StringSecurityDescriptor,
            uint StringSDRevision,
            out IntPtr SecurityDescriptor,
            out uint SecurityDescriptorSize);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool IsWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetWindowRect(IntPtr hWnd, out Win32Rect lpRect);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool IsWow64Process(IntPtr hProcess, [MarshalAs(UnmanagedType.Bool)] out bool wow64Process);

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

        private static readonly object SyncLock = new object();
        private static readonly Dictionary<IntPtr, CachedHookRecord> PerWindowCache = new Dictionary<IntPtr, CachedHookRecord>();
        private static readonly HashSet<IntPtr> AutoHookedWindows = new HashSet<IntPtr>();
        private static readonly Dictionary<IntPtr, int> EmptyAttachStrikesByHwnd = new Dictionary<IntPtr, int>();
        private static readonly Dictionary<IntPtr, ulong> HookCooldownUntilByHwnd = new Dictionary<IntPtr, ulong>();
        private static readonly HashSet<string> ExcludedProcessNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "explorer",
            "dwm",
            "SearchHost",
            "StartMenuExperienceHost",
            "ShellExperienceHost",
            "TextInputHost",
            "LockApp",
            "ApplicationFrameHost",
            "FluentOsdPro",
            "GameViewer",
            "nightjar",
            "Moonlight",
            "Rubylight",
            "Sunshine",
            "mstsc",
            "uSmartView",
            "uSmartView_VDI_Client",
            "uSmartView_vdi_mc",
            "uSmartView_VStart",
            "VirtualAppVDI"
        };

        private static bool _initialized;
        private static bool _available;
        private static IntPtr _hMap = IntPtr.Zero;
        private static IntPtr _pView = IntPtr.Zero;
        private static IntPtr _hDll = IntPtr.Zero;
        private static AttachToThreadDelegate _attachFn;
        private static DetachHookDelegate _detachFn;
        private static uint _attachedThreadId;
        private static IntPtr _attachedHwnd = IntPtr.Zero;
        private static int _lastSeenInvalidationGen;
        private static ulong _lastPruneTickMs;

        /// <summary>
        /// 惰性清理已销毁窗口的缓存记录，避免长期常驻产生句柄键值残留或被新窗口复用。
        /// </summary>
        private static void PruneDeadWindowsLocked()
        {
            ulong now = GetTickCount64();
            if (now >= _lastPruneTickMs && (now - _lastPruneTickMs) < 15000UL)
            {
                return;
            }
            _lastPruneTickMs = now;

            if (PerWindowCache.Count > 0)
            {
                List<IntPtr> deadKeys = null;
                foreach (KeyValuePair<IntPtr, CachedHookRecord> kv in PerWindowCache)
                {
                    if (kv.Key == IntPtr.Zero || !IsWindow(kv.Key))
                    {
                        if (deadKeys == null) deadKeys = new List<IntPtr>();
                        deadKeys.Add(kv.Key);
                    }
                }
                if (deadKeys != null)
                {
                    for (int i = 0; i < deadKeys.Count; i++)
                    {
                        PerWindowCache.Remove(deadKeys[i]);
                    }
                }
            }

            if (AutoHookedWindows.Count > 0)
            {
                AutoHookedWindows.RemoveWhere(h => h == IntPtr.Zero || !IsWindow(h));
            }

            if (EmptyAttachStrikesByHwnd.Count > 0)
            {
                List<IntPtr> deadStrikes = null;
                foreach (IntPtr h in EmptyAttachStrikesByHwnd.Keys)
                {
                    if (h == IntPtr.Zero || !IsWindow(h))
                    {
                        if (deadStrikes == null) deadStrikes = new List<IntPtr>();
                        deadStrikes.Add(h);
                    }
                }
                if (deadStrikes != null)
                {
                    for (int i = 0; i < deadStrikes.Count; i++) EmptyAttachStrikesByHwnd.Remove(deadStrikes[i]);
                }
            }

            if (HookCooldownUntilByHwnd.Count > 0)
            {
                List<IntPtr> expiredCool = null;
                foreach (KeyValuePair<IntPtr, ulong> kv in HookCooldownUntilByHwnd)
                {
                    if (kv.Key == IntPtr.Zero || !IsWindow(kv.Key) || now >= kv.Value)
                    {
                        if (expiredCool == null) expiredCool = new List<IntPtr>();
                        expiredCool.Add(kv.Key);
                    }
                }
                if (expiredCool != null)
                {
                    for (int i = 0; i < expiredCool.Count; i++) HookCooldownUntilByHwnd.Remove(expiredCool[i]);
                }
            }
        }

        private static bool IsEligibleForAutoHook(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero || !IsWindow(hwnd))
            {
                return false;
            }

            if (HookCooldownUntilByHwnd.TryGetValue(hwnd, out ulong cooldownUntil) && GetTickCount64() < cooldownUntil)
            {
                return false;
            }

            try
            {
                uint pid;
                uint tid = GetWindowThreadProcessId(hwnd, out pid);
                if (tid == 0 || pid == 0)
                {
                    return false;
                }

                StringBuilder sb = new StringBuilder(64);
                if (GetClassName(hwnd, sb, sb.Capacity) > 0)
                {
                    string cls = sb.ToString();
                    if (string.Equals(cls, "Progman", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(cls, "WorkerW", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(cls, "Shell_TrayWnd", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(cls, "Shell_SecondaryTrayWnd", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(cls, "NotifyIconOverflowWindow", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(cls, "SDL_app", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(cls, "#32768", StringComparison.OrdinalIgnoreCase) ||
                        cls.StartsWith("XamlExplorerHostIslandWindow", StringComparison.OrdinalIgnoreCase) ||
                        cls.IndexOf("XamlIsland", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        cls.IndexOf("ToolSaveBits", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        cls.IndexOf("PopupSaveBits", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        cls.IndexOf("snip-overlay", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        return false;
                    }
                }

                using (System.Diagnostics.Process p = System.Diagnostics.Process.GetProcessById((int)pid))
                {
                    string name = p.ProcessName ?? string.Empty;
                    if (string.IsNullOrEmpty(name) || ExcludedProcessNames.Contains(name))
                    {
                        return false;
                    }

                    // 64 位钩子 DLL 无法挂载至 32 位 WOW64 进程线程，提前预检跳过无效挂载
                    if (IntPtr.Size == 8)
                    {
                        try
                        {
                            if (IsWow64Process(p.Handle, out bool isWow64) && isWow64)
                            {
                                return false;
                            }
                        }
                        catch
                        {
                        }
                    }
                }

                return true;
            }
            catch
            {
                return false;
            }
        }

        public static bool IsWindowKnownToNeedHook(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return false;
            lock (SyncLock)
            {
                return AutoHookedWindows.Contains(hwnd);
            }
        }

        public static void MarkWindowAsStandardCaret(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return;
            lock (SyncLock)
            {
                AutoHookedWindows.Remove(hwnd);
                if (_attachedHwnd == hwnd && _attachedThreadId != 0)
                {
                    DetachLocked("StandardCaretSucceeded");
                }
            }
        }

        public static void MarkWindowLeftEditableInput(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return;
            bool removed;
            lock (SyncLock)
            {
                removed = PerWindowCache.Remove(hwnd);
                // 同步清空当前共享内存残留采样，彻底杜绝 DetachLocked 切窗时将已作废坐标回灌复活（防文件夹/非输入区幽灵误弹）
                if (_attachedHwnd == hwnd && _pView != IntPtr.Zero)
                {
                    ClearSharedCountersLocked();
                }
            }
            OsdPlacementService.InvalidateCaretCache();
            if (removed)
            {
                Program.LogInfo("[ImeHook] Cleared cached caret on LeftEditableInput for HWND=" + hwnd);
            }
        }

        public static bool TryPollPassiveFollowCaret(
            IntPtr fg,
            out ExactCaretAnchor anchor,
            out bool explicitlyInvalidated)
        {
            anchor = default;
            explicitlyInvalidated = false;

            if (fg == IntPtr.Zero)
            {
                return false;
            }

            lock (SyncLock)
            {
                if (!_available || _pView == IntPtr.Zero)
                {
                    return false;
                }

                ImeHookSharedState snap = IngestSharedStateIntoCacheLocked();
                if (snap.InvalidationGen > 0 || snap.ImmCtxNulls > 0)
                {
                    explicitlyInvalidated = true;
                    return false;
                }

                if (!PerWindowCache.TryGetValue(fg, out CachedHookRecord rec) || !rec.WasActiveWhenLeft)
                {
                    explicitlyInvalidated = true;
                    return false;
                }

                if (!GetWindowRect(fg, out Win32Rect curRect))
                {
                    explicitlyInvalidated = true;
                    return false;
                }

                int curW = curRect.Right - curRect.Left;
                int curH = curRect.Bottom - curRect.Top;
                if (Math.Abs(curW - rec.WinWidth) > MaxWindowSizeDriftPx ||
                    Math.Abs(curH - rec.WinHeight) > MaxWindowSizeDriftPx)
                {
                    PerWindowCache.Remove(fg);
                    explicitlyInvalidated = true;
                    return false;
                }

                int xPx = curRect.Left + rec.RelX;
                int yPx = curRect.Top + rec.RelY;
                if (xPx < curRect.Left + 4 || xPx > curRect.Right - 4 ||
                    yPx < curRect.Top + 4 || yPx > curRect.Bottom - 4)
                {
                    explicitlyInvalidated = true;
                    return false;
                }

                string srcName = FormatSourceKindName(rec.SourceKind);
                anchor = new ExactCaretAnchor(fg, xPx, yPx, rec.CaretWidth, rec.CaretHeight, "ImeHook_Follow_" + srcName);
                return true;
            }
        }

        public static bool EnsureAttachedAndTryGetCaret(
            IntPtr fg,
            bool allowRecentReuse,
            bool allowAppSwitchRestore,
            out ExactCaretAnchor anchor,
            out string diagnostic)
        {
            anchor = default;
            diagnostic = string.Empty;

            if (fg == IntPtr.Zero)
            {
                return false;
            }

            if (!_initialized)
            {
                Initialize();
            }

            lock (SyncLock)
            {
                if (!_available || _pView == IntPtr.Zero)
                {
                    diagnostic = "bridgeUnavailable";
                    return false;
                }

                PruneDeadWindowsLocked();

                if (!IsEligibleForAutoHook(fg))
                {
                    diagnostic = "excludedProcess";
                    return false;
                }

                AutoHookedWindows.Add(fg);
                AttachLockedIfNeeded(fg);
            }

            return TryGetCaretForWindow(fg, allowRecentReuse, allowAppSwitchRestore, out anchor, out diagnostic);
        }

        public static void Initialize()
        {
            lock (SyncLock)
            {
                if (_initialized)
                {
                    return;
                }
                _initialized = true;

                try
                {
                    string dllPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, HookDllName);
                    if (!File.Exists(dllPath))
                    {
                        Program.LogInfo("[ImeHook] Native hook DLL not present (" + dllPath + "); running in standard-API-only mode.");
                        return;
                    }

                    if (!CreateLowIntegritySharedMemory())
                    {
                        return;
                    }

                    _hDll = LoadLibraryW(dllPath);
                    if (_hDll == IntPtr.Zero)
                    {
                        int err = Marshal.GetLastWin32Error();
                        Program.LogInfo("[ImeHook] LoadLibraryW failed for " + dllPath + " (err=" + err + ")");
                        return;
                    }

                    IntPtr pAttach = GetProcAddress(_hDll, "AttachToThread");
                    IntPtr pDetach = GetProcAddress(_hDll, "DetachHook");
                    if (pAttach == IntPtr.Zero || pDetach == IntPtr.Zero)
                    {
                        Program.LogInfo("[ImeHook] Missing exports in " + HookDllName);
                        return;
                    }

                    _attachFn = Marshal.GetDelegateForFunctionPointer<AttachToThreadDelegate>(pAttach);
                    _detachFn = Marshal.GetDelegateForFunctionPointer<DetachHookDelegate>(pDetach);
                    _available = true;
                    Program.LogInfo("[ImeHook] Initialized targeted IME caret bridge (" + HookDllName + ", sharedMap=" + SharedMapName + ").");
                }
                catch (Exception ex)
                {
                    Program.LogError("[ImeHook] Initialize failed", ex);
                }
            }
        }

        public static void SyncForForegroundWindow(IntPtr fg)
        {
            if (!_initialized)
            {
                Initialize();
            }

            lock (SyncLock)
            {
                if (!_available)
                {
                    return;
                }

                PruneDeadWindowsLocked();

                if (fg == IntPtr.Zero || !AutoHookedWindows.Contains(fg))
                {
                    if (_attachedThreadId != 0)
                    {
                        DetachLocked("ForegroundLeftAutoHookTarget");
                    }
                    return;
                }

                AttachLockedIfNeeded(fg);
            }
        }

        private static void AttachLockedIfNeeded(IntPtr fg)
        {
            uint pid;
            uint tid = GetWindowThreadProcessId(fg, out pid);
            if (tid == 0)
            {
                return;
            }

            if (tid == _attachedThreadId && fg == _attachedHwnd)
            {
                return;
            }

            // Flush any valid sample into per-window cache before resetting shared counters
            IngestSharedStateIntoCacheLocked();
            ClearSharedCountersLocked();
            bool ok = _attachFn(tid, fg);
            if (ok)
            {
                _attachedThreadId = tid;
                _attachedHwnd = fg;
                Program.LogInfo("[ImeHook] Auto-attached to HWND=" + fg + " (PID=" + pid + ", TID=" + tid + ")");
            }
            else
            {
                int err = Marshal.GetLastWin32Error();
                _attachedThreadId = 0;
                _attachedHwnd = IntPtr.Zero;
                Program.LogInfo("[ImeHook] AttachToThread failed for HWND=" + fg + " (PID=" + pid + ", TID=" + tid + ", err=" + err + ")");
            }
        }

        public static bool TryGetCaretForWindow(
            IntPtr fg,
            bool allowRecentReuse,
            bool allowAppSwitchRestore,
            out ExactCaretAnchor anchor,
            out string diagnostic)
        {
            anchor = default;
            diagnostic = string.Empty;

            if (fg == IntPtr.Zero)
            {
                return false;
            }

            if (!_initialized)
            {
                Initialize();
            }

            lock (SyncLock)
            {
                if (!_available || _pView == IntPtr.Zero)
                {
                    diagnostic = "bridgeUnavailable";
                    return false;
                }

                ImeHookSharedState snap = IngestSharedStateIntoCacheLocked();

                string stats = "ev=" + snap.TotalEvents +
                               ",imeEv=" + snap.ImeEvents +
                               ",posUpd=" + snap.ExplicitPosUpdates +
                               ",nullCtx=" + snap.ImmCtxNulls +
                               ",inv=" + snap.InvalidationGen +
                               ",active=" + snap.ImeActive +
                               ",hits=" + snap.SampleHits +
                               ",w=" + snap.CaretWidth +
                               ",h=" + snap.CaretHeight +
                               ",pf=0x" + snap.ProtocolFlags.ToString("X") +
                               ",lastMsg=0x" + snap.LastMsg.ToString("X") +
                               ",wParam=0x" + snap.LastWParam.ToString("X") +
                               ",style=0x" + snap.LastCompStyle.ToString("X");

                if (snap.ImeActive == 0 && (snap.InvalidationGen > 0 || snap.ImmCtxNulls > 0))
                {
                    PerWindowCache.Remove(fg);
                    diagnostic = "invalidated(" + stats + ")";
                    return false;
                }

                if (!PerWindowCache.TryGetValue(fg, out CachedHookRecord rec))
                {
                    diagnostic = "noSampleYet(" + stats + ")";
                    return false;
                }

                ulong nowMs = GetTickCount64();
                long ageMs = nowMs >= rec.SampleTickMs ? (long)(nowMs - rec.SampleTickMs) : 0L;
                bool isLiveExplicit = ageMs <= LiveMaxAgeMs &&
                                      snap.ImeActive != 0 &&
                                      snap.SampleHits > 0 &&
                                      snap.ExplicitPosUpdates > 0;
                bool isAppSwitchRestore = false;

                if (!isLiveExplicit)
                {
                    bool baseValid = rec.WasActiveWhenLeft &&
                                     snap.ImmCtxNulls == 0 &&
                                     snap.InvalidationGen == 0;

                    if (allowAppSwitchRestore && baseValid && ageMs <= AppSwitchRestoreMaxAgeMs)
                    {
                        isAppSwitchRestore = true;
                    }
                    else if (!allowRecentReuse || !baseValid || snap.ImeActive == 0 || ageMs > ActiveSwitchReuseMaxAgeMs)
                    {
                        // 主动切键时若无实时有效光标，严禁复用陈旧旧坐标，返回 false 让 StatusOsdWindow 干净回退到屏幕底部中央
                        diagnostic = (allowRecentReuse || allowAppSwitchRestore ? "expiredOrUnbound" : "notLiveExplicit") +
                                     "(age=" + ageMs + "ms,wasAct=" + (rec.WasActiveWhenLeft ? "1" : "0") + "," + stats + ")";
                        return false;
                    }
                }

                if (!GetWindowRect(fg, out Win32Rect curRect))
                {
                    diagnostic = "noWindowRect(" + stats + ")";
                    return false;
                }

                int curW = curRect.Right - curRect.Left;
                int curH = curRect.Bottom - curRect.Top;
                if (Math.Abs(curW - rec.WinWidth) > MaxWindowSizeDriftPx ||
                    Math.Abs(curH - rec.WinHeight) > MaxWindowSizeDriftPx)
                {
                    PerWindowCache.Remove(fg);
                    diagnostic = "windowResized(" + rec.WinWidth + "x" + rec.WinHeight + "->" + curW + "x" + curH + "," + stats + ")";
                    return false;
                }

                int xPx = curRect.Left + rec.RelX;
                int yPx = curRect.Top + rec.RelY;
                if (xPx < curRect.Left + 4 || xPx > curRect.Right - 4 ||
                    yPx < curRect.Top + 4 || yPx > curRect.Bottom - 4)
                {
                    diagnostic = "outOfBounds(" + xPx + "," + yPx + "," + stats + ")";
                    return false;
                }

                string srcName = FormatSourceKindName(rec.SourceKind);
                string modeName = isLiveExplicit
                    ? "ImeHook_Live_" + srcName
                    : (isAppSwitchRestore ? "ImeHook_AppSwitchRestore_" + srcName : "ImeHook_ReuseRecent_" + srcName);
                anchor = new ExactCaretAnchor(fg, xPx, yPx, rec.CaretWidth, rec.CaretHeight, modeName);
                diagnostic = modeName + "(age=" + ageMs + "ms," + stats + ")";
                return true;
            }
        }

        private static string FormatSourceKindName(int sourceKind)
        {
            switch (sourceKind)
            {
                case 1: return "ImmComp";
                case 2: return "ImmCand";
                case 4: return "TsfGetTextExt";
                default: return "LocalCaret";
            }
        }

        public static void Shutdown()
        {
            lock (SyncLock)
            {
                if (_attachedThreadId != 0)
                {
                    DetachLocked("ProcessShutdown");
                }

                if (_pView != IntPtr.Zero)
                {
                    UnmapViewOfFile(_pView);
                    _pView = IntPtr.Zero;
                }
                if (_hMap != IntPtr.Zero)
                {
                    CloseHandle(_hMap);
                    _hMap = IntPtr.Zero;
                }
                if (_hDll != IntPtr.Zero)
                {
                    FreeLibrary(_hDll);
                    _hDll = IntPtr.Zero;
                }
                _available = false;
            }
        }

        private static void DetachLocked(string reason)
        {
            IntPtr prevHwnd = _attachedHwnd;
            try
            {
                ImeHookSharedState snap = _pView != IntPtr.Zero ? IngestSharedStateIntoCacheLocked() : default;
                _detachFn?.Invoke();

                // 连续多次挂载均无任何有效采样时自动熔断冷却，避免对无光标自绘/串流窗反复挂卸导致句柄累积
                if (prevHwnd != IntPtr.Zero && string.Equals(reason, "ForegroundLeftAutoHookTarget", StringComparison.Ordinal))
                {
                    if (snap.SampleHits > 0)
                    {
                        EmptyAttachStrikesByHwnd.Remove(prevHwnd);
                    }
                    else if (!PerWindowCache.ContainsKey(prevHwnd))
                    {
                        int strikes = EmptyAttachStrikesByHwnd.TryGetValue(prevHwnd, out int cur) ? (cur + 1) : 1;
                        if (strikes >= EmptyAttachStrikeLimit)
                        {
                            EmptyAttachStrikesByHwnd.Remove(prevHwnd);
                            AutoHookedWindows.Remove(prevHwnd);
                            HookCooldownUntilByHwnd[prevHwnd] = GetTickCount64() + EmptyAttachCooldownMs;
                            Program.LogInfo("[ImeHook] Cooldown armed (5m) for zero-sample HWND=" + prevHwnd);
                        }
                        else
                        {
                            EmptyAttachStrikesByHwnd[prevHwnd] = strikes;
                        }
                    }
                }

                Program.LogInfo("[ImeHook] Detached from HWND=" + _attachedHwnd +
                                " (TID=" + _attachedThreadId + ", Reason=" + reason +
                                ", ev=" + snap.TotalEvents + ", imeEv=" + snap.ImeEvents +
                                ", posUpd=" + snap.ExplicitPosUpdates +
                                ", nullCtx=" + snap.ImmCtxNulls + ", inv=" + snap.InvalidationGen +
                                ", hits=" + snap.SampleHits +
                                ", lastPos=" + snap.ScreenX + "," + snap.ScreenY + ")");
            }
            catch
            {
            }
            finally
            {
                _attachedThreadId = 0;
                _attachedHwnd = IntPtr.Zero;
            }
        }

        private static ImeHookSharedState IngestSharedStateIntoCacheLocked()
        {
            if (_pView == IntPtr.Zero)
            {
                return default;
            }

            ImeHookSharedState snap = ReadSharedStateStableLocked();
            if (snap.InvalidationGen != _lastSeenInvalidationGen)
            {
                _lastSeenInvalidationGen = snap.InvalidationGen;
                if (snap.TargetHwnd != 0)
                {
                    PerWindowCache.Remove(new IntPtr(unchecked((long)snap.TargetHwnd)));
                }
                if (_attachedHwnd != IntPtr.Zero)
                {
                    PerWindowCache.Remove(_attachedHwnd);
                }
            }

            if (snap.ImeActive != 0 && snap.SampleHits > 0 && snap.TargetHwnd != 0 && snap.SourceKind > 0)
            {
                IntPtr recHwnd = new IntPtr(unchecked((long)snap.TargetHwnd));
                PerWindowCache[recHwnd] = new CachedHookRecord
                {
                    TargetHwnd = recHwnd,
                    RelX = snap.RelX,
                    RelY = snap.RelY,
                    CaretWidth = snap.CaretWidth > 0 && snap.CaretWidth <= 140 ? snap.CaretWidth : 0,
                    CaretHeight = snap.CaretHeight >= 6 && snap.CaretHeight <= 120 ? snap.CaretHeight : 22,
                    WinWidth = snap.WinWidth,
                    WinHeight = snap.WinHeight,
                    SourceKind = snap.SourceKind,
                    SampleTickMs = snap.LastSampleTickMs,
                    ImeSampleTickMs = snap.LastImeSampleTickMs,
                    WasActiveWhenLeft = true
                };
            }
            return snap;
        }

        private static void ClearSharedCountersLocked()
        {
            if (_pView == IntPtr.Zero)
            {
                return;
            }

            _lastSeenInvalidationGen = 0;
            ImeHookSharedState empty = new ImeHookSharedState { Version = 3 };
            Marshal.StructureToPtr(empty, _pView, false);
        }

        private static ImeHookSharedState ReadSharedStateStableLocked()
        {
            if (_pView == IntPtr.Zero)
            {
                return default;
            }

            for (int i = 0; i < 4; i++)
            {
                int seq1 = Marshal.ReadInt32(_pView, 0);
                if ((seq1 & 1) != 0)
                {
                    continue;
                }
                ImeHookSharedState s = Marshal.PtrToStructure<ImeHookSharedState>(_pView);
                int seq2 = Marshal.ReadInt32(_pView, 0);
                if (seq1 == seq2)
                {
                    return s;
                }
            }

            return Marshal.PtrToStructure<ImeHookSharedState>(_pView);
        }

        private static bool CreateLowIntegritySharedMemory()
        {
            // Grant Everyone + AppContainer full access and set Low Integrity mandatory label so
            // Medium-integrity apps (e.g. Kero) can open and write to the mapping created by elevated FluentOsdPro.
            const string sddl = "D:(A;;GA;;;WD)(A;;GA;;;AC)S:(ML;;NW;;;LW)";
            IntPtr sdPtr = IntPtr.Zero;
            try
            {
                if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(sddl, SddlRevision1, out sdPtr, out _))
                {
                    int err = Marshal.GetLastWin32Error();
                    Program.LogInfo("[ImeHook] SDDL conversion failed (err=" + err + ")");
                    return false;
                }

                SecurityAttributes sa = new SecurityAttributes
                {
                    nLength = Marshal.SizeOf(typeof(SecurityAttributes)),
                    lpSecurityDescriptor = sdPtr,
                    bInheritHandle = 0
                };

                int size = Marshal.SizeOf(typeof(ImeHookSharedState));
                _hMap = CreateFileMappingW(
                    new IntPtr(-1),
                    ref sa,
                    PageReadWrite,
                    0,
                    (uint)size,
                    SharedMapName);
                if (_hMap == IntPtr.Zero)
                {
                    int err = Marshal.GetLastWin32Error();
                    Program.LogInfo("[ImeHook] CreateFileMappingW failed (err=" + err + ")");
                    return false;
                }

                _pView = MapViewOfFile(_hMap, FileMapAllAccess, 0, 0, new UIntPtr((uint)size));
                if (_pView == IntPtr.Zero)
                {
                    int err = Marshal.GetLastWin32Error();
                    Program.LogInfo("[ImeHook] MapViewOfFile failed (err=" + err + ")");
                    return false;
                }

                ClearSharedCountersLocked();
                return true;
            }
            finally
            {
                if (sdPtr != IntPtr.Zero)
                {
                    LocalFree(sdPtr);
                }
            }
        }
    }
}
