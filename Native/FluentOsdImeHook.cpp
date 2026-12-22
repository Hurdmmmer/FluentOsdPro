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
    LONG LastWParam;
    LONG ImeActive;          // 1 = active explicit IME position, 0 = invalidated/unbound
    ULONG64 LastSampleTickMs;
    ULONG64 LastImeSampleTickMs;
    volatile LONG TotalEvents;
    volatile LONG ImeEvents;
    volatile LONG ExplicitPosUpdates;
    volatile LONG ImmCtxNulls;
    volatile LONG InvalidationGen;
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
static ULONGLONG g_lastStateCheckTick = 0;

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

static bool IsExplicitImePosPush(UINT msg, WPARAM wParam)
{
    if (msg == WM_IME_NOTIFY)
    {
        return wParam == IMN_SETCOMPOSITIONWINDOW ||
               wParam == IMN_SETCANDIDATEPOS;
    }

    return msg == WM_IME_STARTCOMPOSITION ||
           msg == WM_IME_COMPOSITION;
}

static bool IsImeContextVerifyMessage(UINT msg)
{
    return msg == WM_IME_SETCONTEXT ||
           msg == WM_LBUTTONUP ||
           msg == WM_SETFOCUS;
}

static bool IsRelevantMessage(UINT msg, WPARAM wParam)
{
    return IsExplicitImePosPush(msg, wParam) || IsImeContextVerifyMessage(msg);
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

static bool ResolveTargetWindow(HWND msgHwnd, HWND* outTargetHwnd, HWND* outRootHwnd, RECT* outRootRect)
{
    HWND candidate = msgHwnd;
    if (candidate != NULL && IsWindow(candidate))
    {
        HWND root = GetAncestor(candidate, GA_ROOT);
        if (root == NULL)
        {
            root = candidate;
        }
        RECT r = { 0, 0, 0, 0 };
        if (GetWindowRect(root, &r) && (r.right - r.left) >= 80 && (r.bottom - r.top) >= 60)
        {
            *outTargetHwnd = candidate;
            *outRootHwnd = root;
            *outRootRect = r;
            return true;
        }
    }

    // Windows frequently delivers WM_IME_NOTIFY (IMN_SETCOMPOSITIONWINDOW) to the thread's
    // hidden 0x0 default "IME" window. Resolve it to the thread's actual focused/active window.
    HWND focused = GetFocus();
    if (focused == NULL || !IsWindow(focused))
    {
        focused = GetActiveWindow();
    }
    if (focused == NULL || !IsWindow(focused))
    {
        return false;
    }

    HWND root = GetAncestor(focused, GA_ROOT);
    if (root == NULL)
    {
        root = focused;
    }
    RECT r = { 0, 0, 0, 0 };
    if (!GetWindowRect(root, &r) || (r.right - r.left) < 80 || (r.bottom - r.top) < 60)
    {
        return false;
    }

    *outTargetHwnd = focused;
    *outRootHwnd = root;
    *outRootRect = r;
    return true;
}

static void InvalidateSharedCaret(ImeHookSharedState* shared, HWND rootHwnd, UINT msg, WPARAM wParam)
{
    InterlockedIncrement(&shared->ImmCtxNulls);

    LONG seq = shared->Seq;
    InterlockedExchange(&shared->Seq, (seq | 1));

    shared->Version = 2;
    shared->TargetHwnd = static_cast<ULONG64>(reinterpret_cast<uintptr_t>(rootHwnd));
    shared->SourceKind = 0;
    shared->ImeActive = 0;
    shared->LastMsg = static_cast<LONG>(msg);
    shared->LastWParam = static_cast<LONG>(wParam);

    InterlockedIncrement(&shared->InvalidationGen);
    InterlockedExchange(&shared->Seq, (seq | 1) + 1);
}

static void HandleHookMessage(HWND msgHwnd, UINT msg, WPARAM wParam, LPARAM lParam)
{
    (void)lParam;
    if (msgHwnd == NULL || !IsWindow(msgHwnd))
    {
        return;
    }

    bool isPosPush = IsExplicitImePosPush(msg, wParam);
    ULONGLONG now = GetTickCount64();

    if (isPosPush)
    {
        if (msg == WM_IME_COMPOSITION && (now - g_lastImeSampleTick) < 16)
        {
            return;
        }
        g_lastImeSampleTick = now;
    }
    else
    {
        if (msg == WM_IME_SETCONTEXT && wParam == 0)
        {
            // Normal window deactivation; do not treat blur as an explicit ImmAssociateContext(NULL).
            return;
        }
        if ((now - g_lastStateCheckTick) < 20)
        {
            return;
        }
        g_lastStateCheckTick = now;
    }

    ImeHookSharedState* shared = EnsureSharedState();
    if (shared == NULL)
    {
        return;
    }

    InterlockedIncrement(&shared->TotalEvents);
    if (isPosPush || msg == WM_IME_SETCONTEXT)
    {
        InterlockedIncrement(&shared->ImeEvents);
    }

    HWND targetHwnd = NULL;
    HWND rootHwnd = NULL;
    RECT rootRect = { 0, 0, 0, 0 };
    if (!ResolveTargetWindow(msgHwnd, &targetHwnd, &rootHwnd, &rootRect))
    {
        return;
    }

    int winW = rootRect.right - rootRect.left;
    int winH = rootRect.bottom - rootRect.top;

    HIMC hImc = ImmGetContext(targetHwnd);
    HWND imcOwner = targetHwnd;
    if (hImc == NULL && rootHwnd != targetHwnd)
    {
        hImc = ImmGetContext(rootHwnd);
        imcOwner = rootHwnd;
    }

    if (hImc == NULL)
    {
        // App explicitly unbound/disabled IME on the focused widget -> invalidate stale caret immediately!
        InvalidateSharedCaret(shared, rootHwnd, msg, wParam);
        return;
    }

    // For non-push verification messages (WM_LBUTTONUP / WM_SETFOCUS / WM_IME_SETCONTEXT),
    // we ONLY verified that HIMC wasn't unbound. Never poll stale COMPOSITIONFORM on mouse clicks!
    if (!isPosPush)
    {
        ImmReleaseContext(imcOwner, hImc);
        return;
    }

    InterlockedIncrement(&shared->ExplicitPosUpdates);

    POINT screenPt = { 0, 0 };
    LONG caretH = 22;
    LONG sourceKind = 0;
    LONG compStyle = 0;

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
        if ((pt.x != 0 || pt.y != 0) && ClientToScreen(targetHwnd, &pt) &&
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
            if ((pt.x != 0 || pt.y != 0) && ClientToScreen(targetHwnd, &pt) &&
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

    ImmReleaseContext(imcOwner, hImc);

    shared->LastMsg = static_cast<LONG>(msg);
    shared->LastWParam = static_cast<LONG>(wParam);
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

    shared->Version = 2;
    shared->TargetHwnd = static_cast<ULONG64>(reinterpret_cast<uintptr_t>(rootHwnd));
    shared->SourceHwnd = static_cast<ULONG64>(reinterpret_cast<uintptr_t>(targetHwnd));
    shared->ScreenX = screenPt.x;
    shared->ScreenY = screenPt.y;
    shared->CaretHeight = caretH;
    shared->RelX = screenPt.x - rootRect.left;
    shared->RelY = screenPt.y - rootRect.top;
    shared->WinWidth = winW;
    shared->WinHeight = winH;
    shared->SourceKind = sourceKind;
    shared->ImeActive = 1;
    shared->LastSampleTickMs = now;
    shared->LastImeSampleTickMs = now;

    InterlockedIncrement(&shared->SampleHits);
    InterlockedExchange(&shared->Seq, (seq | 1) + 1);
}

static LRESULT CALLBACK CallWndHookProc(int nCode, WPARAM wParam, LPARAM lParam)
{
    if (nCode == HC_ACTION && lParam != 0)
    {
        const CWPSTRUCT* cwp = reinterpret_cast<const CWPSTRUCT*>(lParam);
        if (cwp != NULL && IsRelevantMessage(cwp->message, cwp->wParam))
        {
            HandleHookMessage(cwp->hwnd, cwp->message, cwp->wParam, cwp->lParam);
        }
    }
    return CallNextHookEx(NULL, nCode, wParam, lParam);
}

static LRESULT CALLBACK GetMsgHookProc(int nCode, WPARAM wParam, LPARAM lParam)
{
    if (nCode == HC_ACTION && wParam == PM_REMOVE && lParam != 0)
    {
        const MSG* m = reinterpret_cast<const MSG*>(lParam);
        if (m != NULL && IsRelevantMessage(m->message, m->wParam))
        {
            HandleHookMessage(m->hwnd, m->message, m->wParam, m->lParam);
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
