#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <imm.h>
#include <stdint.h>

static const wchar_t* kSharedMapName = L"Local\\FluentOsdPro_ImeCaret_v1";

#pragma pack(push, 4)
struct ImeHookSharedState
{
    volatile LONG Seq;
    LONG Version;
    ULONG64 TargetHwnd;
    ULONG64 SourceHwnd;
    LONG ScreenX;
    LONG ScreenY;
    LONG CaretHeight;
    LONG RelX;
    LONG RelY;
    LONG WinWidth;
    LONG WinHeight;
    LONG SourceKind;         // 1 = ImmCompositionWindow, 2 = ImmCandidateWindow, 3 = LocalCaret
    LONG LastCompStyle;
    LONG LastMsg;
    ULONG64 LastSampleTickMs;
    ULONG64 LastImeSampleTickMs;
    volatile LONG TotalEvents;
    volatile LONG ImeEvents;
    volatile LONG ImmCtxNulls;
    volatile LONG SampleHits;
};
#pragma pack(pop)

// Hook handles are owned solely by the controller process (FluentOsdPro.exe);
// CallNextHookEx ignores its first parameter on modern Windows, avoiding any shared PE section.
static HHOOK g_callWndHook = NULL;
static HHOOK g_getMsgHook = NULL;
static HINSTANCE g_hInst = NULL;
static HANDLE g_hMap = NULL;
static ImeHookSharedState* g_shared = NULL;
static ULONGLONG g_lastImeSampleTick = 0;
static ULONGLONG g_lastNonImeSampleTick = 0;

static ImeHookSharedState* EnsureSharedState()
{
    if (g_shared != NULL)
    {
        return g_shared;
    }

    HANDLE hMap = OpenFileMappingW(FILE_MAP_ALL_ACCESS, FALSE, kSharedMapName);
    if (hMap == NULL)
    {
        return NULL;
    }

    void* view = MapViewOfFile(hMap, FILE_MAP_ALL_ACCESS, 0, 0, sizeof(ImeHookSharedState));
    if (view == NULL)
    {
        CloseHandle(hMap);
        return NULL;
    }

    g_hMap = hMap;
    g_shared = reinterpret_cast<ImeHookSharedState*>(view);
    return g_shared;
}

static void CloseSharedState()
{
    if (g_shared != NULL)
    {
        UnmapViewOfFile(g_shared);
        g_shared = NULL;
    }
    if (g_hMap != NULL)
    {
        CloseHandle(g_hMap);
        g_hMap = NULL;
    }
}

static bool IsImeMessage(UINT msg)
{
    return msg == WM_IME_STARTCOMPOSITION ||
           msg == WM_IME_COMPOSITION ||
           msg == WM_IME_ENDCOMPOSITION ||
           msg == WM_IME_SETCONTEXT ||
           msg == WM_IME_NOTIFY ||
           msg == WM_IME_CONTROL ||
           msg == WM_IME_REQUEST;
}

static bool IsSampleTriggerMessage(UINT msg)
{
    if (IsImeMessage(msg))
    {
        return true;
    }

    return msg == WM_KEYUP ||
           msg == WM_CHAR ||
           msg == WM_LBUTTONUP ||
           msg == WM_SETFOCUS;
}

static bool IsPointReasonableInWindow(int x, int y, const RECT& rootRect)
{
    if (x < rootRect.left - 8 || x > rootRect.right + 8 ||
        y < rootRect.top - 8 || y > rootRect.bottom + 8)
    {
        return false;
    }

    if (x >= rootRect.left - 2 && x <= rootRect.left + 2 &&
        y >= rootRect.top - 2 && y <= rootRect.top + 2)
    {
        return false;
    }

    return true;
}

static void SampleImeCaretInProcess(HWND hwnd, UINT msg)
{
    if (hwnd == NULL || !IsWindow(hwnd))
    {
        return;
    }

    bool isIme = IsImeMessage(msg);
    ULONGLONG now = GetTickCount64();
    if (isIme)
    {
        if (msg != WM_IME_STARTCOMPOSITION && (now - g_lastImeSampleTick) < 16)
        {
            return;
        }
        g_lastImeSampleTick = now;
    }
    else
    {
        if ((now - g_lastNonImeSampleTick) < 25)
        {
            return;
        }
        g_lastNonImeSampleTick = now;
    }

    ImeHookSharedState* shared = EnsureSharedState();
    if (shared == NULL)
    {
        return;
    }

    InterlockedIncrement(&shared->TotalEvents);
    if (isIme)
    {
        InterlockedIncrement(&shared->ImeEvents);
    }

    HWND rootHwnd = GetAncestor(hwnd, GA_ROOT);
    if (rootHwnd == NULL)
    {
        rootHwnd = hwnd;
    }

    RECT rootRect = { 0, 0, 0, 0 };
    if (!GetWindowRect(rootHwnd, &rootRect))
    {
        return;
    }

    int winW = rootRect.right - rootRect.left;
    int winH = rootRect.bottom - rootRect.top;
    if (winW < 80 || winH < 60)
    {
        return;
    }

    POINT screenPt = { 0, 0 };
    LONG caretH = 22;
    LONG sourceKind = 0;
    LONG compStyle = 0;

    HIMC hImc = ImmGetContext(hwnd);
    if (hImc == NULL && rootHwnd != hwnd)
    {
        hImc = ImmGetContext(rootHwnd);
    }

    if (hImc != NULL)
    {
        COMPOSITIONFORM cf = {};
        if (ImmGetCompositionWindow(hImc, &cf) && cf.dwStyle != 0)
        {
            compStyle = static_cast<LONG>(cf.dwStyle);
            POINT pt = cf.ptCurrentPos;
            if (pt.x == 0 && pt.y == 0 && (cf.dwStyle & CFS_RECT))
            {
                pt.x = cf.rcArea.left;
                pt.y = cf.rcArea.top;
            }
            if ((pt.x != 0 || pt.y != 0) && ClientToScreen(hwnd, &pt) &&
                IsPointReasonableInWindow(pt.x, pt.y, rootRect))
            {
                screenPt = pt;
                sourceKind = 1;
                if ((cf.dwStyle & CFS_RECT) && (cf.rcArea.bottom - cf.rcArea.top) >= 10 &&
                    (cf.rcArea.bottom - cf.rcArea.top) <= 96)
                {
                    caretH = cf.rcArea.bottom - cf.rcArea.top;
                }
            }
        }

        if (sourceKind == 0)
        {
            CANDIDATEFORM cand = {};
            if (ImmGetCandidateWindow(hImc, 0, &cand) && cand.dwStyle != 0)
            {
                compStyle = static_cast<LONG>(cand.dwStyle);
                POINT pt = cand.ptCurrentPos;
                if (pt.x == 0 && pt.y == 0 && (cand.dwStyle & CFS_EXCLUDE))
                {
                    pt.x = cand.rcArea.left;
                    pt.y = cand.rcArea.top;
                }
                if ((pt.x != 0 || pt.y != 0) && ClientToScreen(hwnd, &pt) &&
                    IsPointReasonableInWindow(pt.x, pt.y, rootRect))
                {
                    screenPt = pt;
                    sourceKind = 2;
                    if ((cand.dwStyle & CFS_EXCLUDE) && (cand.rcArea.bottom - cand.rcArea.top) >= 10 &&
                        (cand.rcArea.bottom - cand.rcArea.top) <= 96)
                    {
                        caretH = cand.rcArea.bottom - cand.rcArea.top;
                    }
                }
            }
        }

        ImmReleaseContext(hwnd, hImc);
    }
    else
    {
        InterlockedIncrement(&shared->ImmCtxNulls);
    }

    if (sourceKind == 0)
    {
        POINT pt = { 0, 0 };
        if (GetCaretPos(&pt) && (pt.x != 0 || pt.y != 0) && ClientToScreen(hwnd, &pt) &&
            IsPointReasonableInWindow(pt.x, pt.y, rootRect))
        {
            screenPt = pt;
            sourceKind = 3;
        }
    }

    shared->LastMsg = static_cast<LONG>(msg);
    if (compStyle != 0)
    {
        shared->LastCompStyle = compStyle;
    }

    if (sourceKind == 0)
    {
        return;
    }

    // Seqlock write protocol (odd = writing, even = stable)
    LONG seq = shared->Seq;
    InterlockedExchange(&shared->Seq, (seq | 1));

    shared->Version = 1;
    shared->TargetHwnd = static_cast<ULONG64>(reinterpret_cast<uintptr_t>(rootHwnd));
    shared->SourceHwnd = static_cast<ULONG64>(reinterpret_cast<uintptr_t>(hwnd));
    shared->ScreenX = screenPt.x;
    shared->ScreenY = screenPt.y;
    shared->CaretHeight = caretH;
    shared->RelX = screenPt.x - rootRect.left;
    shared->RelY = screenPt.y - rootRect.top;
    shared->WinWidth = winW;
    shared->WinHeight = winH;
    shared->SourceKind = sourceKind;
    shared->LastSampleTickMs = now;
    if (isIme)
    {
        shared->LastImeSampleTickMs = now;
    }

    InterlockedIncrement(&shared->SampleHits);
    InterlockedExchange(&shared->Seq, (seq | 1) + 1);
}

static LRESULT CALLBACK CallWndHookProc(int nCode, WPARAM wParam, LPARAM lParam)
{
    if (nCode == HC_ACTION && lParam != 0)
    {
        const CWPSTRUCT* cwp = reinterpret_cast<const CWPSTRUCT*>(lParam);
        if (cwp != NULL && IsSampleTriggerMessage(cwp->message))
        {
            SampleImeCaretInProcess(cwp->hwnd, cwp->message);
        }
    }
    return CallNextHookEx(NULL, nCode, wParam, lParam);
}

static LRESULT CALLBACK GetMsgHookProc(int nCode, WPARAM wParam, LPARAM lParam)
{
    if (nCode == HC_ACTION && wParam == PM_REMOVE && lParam != 0)
    {
        const MSG* m = reinterpret_cast<const MSG*>(lParam);
        if (m != NULL && IsSampleTriggerMessage(m->message))
        {
            SampleImeCaretInProcess(m->hwnd, m->message);
        }
    }
    return CallNextHookEx(NULL, nCode, wParam, lParam);
}

extern "C" __declspec(dllexport) void __stdcall DetachHook()
{
    if (g_callWndHook != NULL)
    {
        UnhookWindowsHookEx(g_callWndHook);
        g_callWndHook = NULL;
    }
    if (g_getMsgHook != NULL)
    {
        UnhookWindowsHookEx(g_getMsgHook);
        g_getMsgHook = NULL;
    }
}

extern "C" __declspec(dllexport) BOOL __stdcall AttachToThread(DWORD threadId, HWND targetRootHwnd)
{
    (void)targetRootHwnd;
    DetachHook();
    if (threadId == 0 || g_hInst == NULL)
    {
        return FALSE;
    }

    g_callWndHook = SetWindowsHookExW(WH_CALLWNDPROC, CallWndHookProc, g_hInst, threadId);
    g_getMsgHook = SetWindowsHookExW(WH_GETMESSAGE, GetMsgHookProc, g_hInst, threadId);
    return (g_callWndHook != NULL || g_getMsgHook != NULL) ? TRUE : FALSE;
}

BOOL APIENTRY DllMain(HMODULE hModule, DWORD ul_reason_for_call, LPVOID lpReserved)
{
    (void)lpReserved;
    switch (ul_reason_for_call)
    {
    case DLL_PROCESS_ATTACH:
        g_hInst = hModule;
        DisableThreadLibraryCalls(hModule);
        break;
    case DLL_PROCESS_DETACH:
        CloseSharedState();
        break;
    }
    return TRUE;
}
