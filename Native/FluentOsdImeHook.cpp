#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <imm.h>
#include <msctf.h>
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
    LONG SourceKind;         // 1 = ImmCompositionWindow, 2 = ImmCandidateWindow, 3 = LocalCaret, 4 = TsfGetTextExt
    LONG LastCompStyle;
    LONG LastMsg;
    LONG LastWParam;
    LONG ImeActive;          // 1 = active explicit IME/TSF position, 0 = invalidated/unbound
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
static ULONGLONG g_lastTsfSampleTick = 0;
static ULONGLONG g_lastImmPosPushTick = 0;
static ULONGLONG g_lastConfirmedSampleTick = 0;
static bool g_pendingPostInputTsf = false;
static bool g_postInputFollowUpArmed = false;
static HWND g_pendingPostInputHwnd = NULL;
static UINT g_pendingPostInputMsg = 0;
static ULONGLONG g_pendingPostInputTick = 0;
static POINT g_lastTsfSamplePt = { -1, -1 };
static POINT g_pendingClickScreenPt = { 0, 0 };
static bool g_hasPendingClickPt = false;

typedef HRESULT (WINAPI *PFN_TF_GetThreadMgr)(ITfThreadMgr **pptim);

/// <summary>
/// 严格同步只读的 TSF 编辑会话，在消息处理完成后安全读取 ITfContextView::GetTextExt 光标矩形，
/// 自动校验 TS_SD_READONLY 只读态、折叠选区至光标端点并识别 TF_E_NOLAYOUT 延迟布局态。
/// </summary>
class CSyncTsfCaretEditSession final : public ITfEditSession
{
public:
    explicit CSyncTsfCaretEditSession(ITfContext* pContext)
        : m_refCount(1), m_pContext(pContext), m_success(false), m_noLayout(false), m_readOnly(false)
    {
        if (m_pContext != NULL)
        {
            m_pContext->AddRef();
        }
        m_rc = { 0, 0, 0, 0 };
    }

    ~CSyncTsfCaretEditSession()
    {
        if (m_pContext != NULL)
        {
            m_pContext->Release();
            m_pContext = NULL;
        }
    }

    STDMETHODIMP QueryInterface(REFIID riid, void** ppvObj) override
    {
        if (ppvObj == NULL) return E_INVALIDARG;
        *ppvObj = NULL;
        if (IsEqualIID(riid, IID_IUnknown) || IsEqualIID(riid, IID_ITfEditSession))
        {
            *ppvObj = static_cast<ITfEditSession*>(this);
            AddRef();
            return S_OK;
        }
        return E_NOINTERFACE;
    }

    STDMETHODIMP_(ULONG) AddRef() override
    {
        return static_cast<ULONG>(InterlockedIncrement(&m_refCount));
    }

    STDMETHODIMP_(ULONG) Release() override
    {
        ULONG c = static_cast<ULONG>(InterlockedDecrement(&m_refCount));
        if (c == 0)
        {
            delete this;
        }
        return c;
    }

    STDMETHODIMP DoEditSession(TfEditCookie ec) override
    {
        if (m_pContext == NULL) return E_FAIL;

        TF_STATUS status = {};
        if (SUCCEEDED(m_pContext->GetStatus(&status)) &&
            ((status.dwDynamicFlags & TS_SD_READONLY) != 0 ||
             (status.dwStaticFlags & TS_SD_READONLY) != 0))
        {
            m_readOnly = true;
            return S_OK;
        }

        ITfContextView* pView = NULL;
        HRESULT hr = m_pContext->GetActiveView(&pView);
        if (FAILED(hr) || pView == NULL)
        {
            return E_FAIL;
        }

        TF_SELECTION sel = {};
        ULONG fetched = 0;
        hr = m_pContext->GetSelection(ec, TF_DEFAULT_SELECTION, 1, &sel, &fetched);
        if (SUCCEEDED(hr) && fetched > 0 && sel.range != NULL)
        {
            // 折叠选区副本至活动端点，避免选中整行/整段文本时返回大块选区框而非精确光标点
            ITfRange* pTargetRange = sel.range;
            ITfRange* pCloned = NULL;
            if (SUCCEEDED(sel.range->Clone(&pCloned)) && pCloned != NULL)
            {
                if (SUCCEEDED(pCloned->Collapse(ec, TF_ANCHOR_END)))
                {
                    pTargetRange = pCloned;
                }
            }

            RECT rc = { 0, 0, 0, 0 };
            BOOL fClipped = FALSE;
            HRESULT hrExt = pView->GetTextExt(ec, pTargetRange, &rc, &fClipped);
            if (pCloned != NULL)
            {
                pCloned->Release();
            }
            sel.range->Release();

            if (hrExt == TF_E_NOLAYOUT)
            {
                m_noLayout = true;
            }
            else if (SUCCEEDED(hrExt) && (rc.left != 0 || rc.top != 0 || rc.right != 0 || rc.bottom != 0))
            {
                LONG w = rc.right - rc.left;
                LONG h = rc.bottom - rc.top;
                // 过滤异常宽大面板矩形（如整个列表项/文件夹树节点），仅接受真实光标或单字符级外框
                if (h >= 6 && h <= 120 && w >= 0 && w <= 140)
                {
                    m_rc = rc;
                    m_success = true;
                }
            }
        }

        pView->Release();
        return S_OK;
    }

    bool GetResultRect(RECT* outRect) const
    {
        if (!m_success || outRect == NULL) return false;
        *outRect = m_rc;
        return true;
    }

    bool IsNoLayout() const { return m_noLayout; }
    bool IsReadOnly() const { return m_readOnly; }

private:
    volatile LONG m_refCount;
    ITfContext* m_pContext;
    RECT m_rc;
    bool m_success;
    bool m_noLayout;
    bool m_readOnly;
};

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
           msg == WM_KEYUP ||
           msg == WM_SETFOCUS;
}

static bool IsModifierOnlyVirtualKey(WPARAM vk)
{
    return vk == VK_SHIFT || vk == VK_LSHIFT || vk == VK_RSHIFT ||
           vk == VK_CONTROL || vk == VK_LCONTROL || vk == VK_RCONTROL ||
           vk == VK_MENU || vk == VK_LMENU || vk == VK_RMENU ||
           vk == VK_LWIN || vk == VK_RWIN || vk == VK_CAPITAL;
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
    g_lastTsfSamplePt.x = -1;
    g_lastTsfSamplePt.y = -1;
    g_lastConfirmedSampleTick = 0;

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

static bool TrySampleTsfCaretNoSeh(
    const RECT& rootRect,
    POINT* outPt,
    LONG* outHeight,
    bool* outHasTsfFocus,
    bool* outNoLayout,
    bool* outReadOnly)
{
    *outHasTsfFocus = false;
    *outNoLayout = false;
    *outReadOnly = false;

    // 仅在目标进程自身已加载 msctf.dll 时探测，绝不强行给非 TSF 应用加载框架
    HMODULE hMsctf = GetModuleHandleW(L"msctf.dll");
    if (hMsctf == NULL)
    {
        return false;
    }

    PFN_TF_GetThreadMgr pfnGetThreadMgr = reinterpret_cast<PFN_TF_GetThreadMgr>(
        GetProcAddress(hMsctf, "TF_GetThreadMgr"));
    if (pfnGetThreadMgr == NULL)
    {
        return false;
    }

    ITfThreadMgr* pThreadMgr = NULL;
    if (FAILED(pfnGetThreadMgr(&pThreadMgr)) || pThreadMgr == NULL)
    {
        return false;
    }

    ITfDocumentMgr* pDocMgr = NULL;
    if (FAILED(pThreadMgr->GetFocus(&pDocMgr)) || pDocMgr == NULL)
    {
        pThreadMgr->Release();
        return false;
    }

    ITfContext* pContext = NULL;
    if (FAILED(pDocMgr->GetTop(&pContext)) || pContext == NULL)
    {
        pDocMgr->Release();
        pThreadMgr->Release();
        return false;
    }

    *outHasTsfFocus = true;

    TfClientId clientId = TF_CLIENTID_NULL;
    bool activated = false;
    ITfThreadMgrEx* pThreadMgrEx = NULL;
    if (SUCCEEDED(pThreadMgr->QueryInterface(IID_ITfThreadMgrEx, reinterpret_cast<void**>(&pThreadMgrEx))) && pThreadMgrEx != NULL)
    {
        if (SUCCEEDED(pThreadMgrEx->ActivateEx(&clientId, TF_TMAE_NOACTIVATEKEYBOARDLAYOUT)) && clientId != TF_CLIENTID_NULL)
        {
            activated = true;
        }
        pThreadMgrEx->Release();
    }
    else if (SUCCEEDED(pThreadMgr->Activate(&clientId)) && clientId != TF_CLIENTID_NULL)
    {
        activated = true;
    }

    bool gotCaret = false;
    if (activated)
    {
        CSyncTsfCaretEditSession* pSession = new CSyncTsfCaretEditSession(pContext);
        if (pSession != NULL)
        {
            HRESULT hrSession = E_FAIL;
            // 仅使用严格同步只读锁 (TF_ES_SYNC | TF_ES_READ)：若被占锁直接返回 TF_E_SYNCHRONOUS，绝不挂起异步回调造成卸载崩溃
            HRESULT hrReq = pContext->RequestEditSession(clientId, pSession, TF_ES_SYNC | TF_ES_READ, &hrSession);
            RECT rc = { 0, 0, 0, 0 };
            if (SUCCEEDED(hrReq) && SUCCEEDED(hrSession))
            {
                if (pSession->IsReadOnly())
                {
                    *outReadOnly = true;
                    *outHasTsfFocus = false;
                }
                else if (pSession->IsNoLayout())
                {
                    *outNoLayout = true;
                }
                else if (pSession->GetResultRect(&rc) && IsPointReasonableInWindow(rc.left, rc.top, rootRect))
                {
                    outPt->x = rc.left;
                    outPt->y = rc.top;
                    LONG h = rc.bottom - rc.top;
                    *outHeight = (h >= 10 && h <= 96) ? h : 22;
                    gotCaret = true;
                }
            }
            pSession->Release();
        }

        // 成对释放激活引用计数，确保不改变宿主线程原有 TSF 状态
        pThreadMgr->Deactivate();
    }

    pContext->Release();
    pDocMgr->Release();
    pThreadMgr->Release();
    return gotCaret;
}

static bool TrySampleTsfCaretSafe(
    const RECT& rootRect,
    POINT* outPt,
    LONG* outHeight,
    bool* outHasTsfFocus,
    bool* outNoLayout,
    bool* outReadOnly)
{
    __try
    {
        return TrySampleTsfCaretNoSeh(rootRect, outPt, outHeight, outHasTsfFocus, outNoLayout, outReadOnly);
    }
    __except (EXCEPTION_EXECUTE_HANDLER)
    {
        *outHasTsfFocus = false;
        *outNoLayout = false;
        *outReadOnly = false;
        return false;
    }
}

static void WriteSharedCaretSample(
    ImeHookSharedState* shared,
    HWND rootHwnd,
    HWND targetHwnd,
    const RECT& rootRect,
    POINT screenPt,
    LONG caretH,
    LONG sourceKind,
    UINT msg,
    WPARAM wParam,
    LONG compStyle,
    ULONGLONG now)
{
    int winW = rootRect.right - rootRect.left;
    int winH = rootRect.bottom - rootRect.top;

    shared->LastMsg = static_cast<LONG>(msg);
    shared->LastWParam = static_cast<LONG>(wParam);
    if (compStyle != 0)
    {
        shared->LastCompStyle = compStyle;
    }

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

/// <summary>
/// 在输入/焦点消息被窗口过程 DispatchMessage 处理完成后的安全泵边界执行一次只读 TSF 光标采样。
/// 若自绘 GPU 应用布局尚未就绪 (TF_E_NOLAYOUT) 或坐标尚未随点击移动，自动保留 40ms 后的一次补采机会。
/// </summary>
static void ExecuteDeferredTsfSample(HWND fallbackHwnd, UINT triggerMsg, bool isFollowUpRetry)
{
    ULONGLONG now = GetTickCount64();
    if ((now - g_lastImmPosPushTick) < 300)
    {
        g_postInputFollowUpArmed = false;
        return;
    }
    if ((now - g_lastTsfSampleTick) < 16)
    {
        return;
    }
    g_lastTsfSampleTick = now;

    ImeHookSharedState* shared = EnsureSharedState();
    if (shared == NULL)
    {
        return;
    }

    HWND targetHwnd = NULL;
    HWND rootHwnd = NULL;
    RECT rootRect = { 0, 0, 0, 0 };
    if (!ResolveTargetWindow(fallbackHwnd, &targetHwnd, &rootHwnd, &rootRect))
    {
        return;
    }

    HIMC hImc = ImmGetContext(targetHwnd);
    HWND imcOwner = targetHwnd;
    if (hImc == NULL && rootHwnd != targetHwnd)
    {
        hImc = ImmGetContext(rootHwnd);
        imcOwner = rootHwnd;
    }
    bool hasImc = (hImc != NULL);
    if (hImc != NULL)
    {
        ImmReleaseContext(imcOwner, hImc);
    }

    POINT tsfPt = { 0, 0 };
    LONG tsfH = 22;
    bool hasTsfFocus = false;
    bool noLayout = false;
    bool readOnly = false;

    if (TrySampleTsfCaretSafe(rootRect, &tsfPt, &tsfH, &hasTsfFocus, &noLayout, &readOnly))
    {
        bool hadPrev = (g_lastTsfSamplePt.x >= 0 && g_lastTsfSamplePt.y >= 0);
        bool moved = !hadPrev || (g_lastTsfSamplePt.x != tsfPt.x || g_lastTsfSamplePt.y != tsfPt.y);

        // 识别 CUAS 僵尸回吐：鼠标点击到明显远离旧光标的位置，但 TSF 仍原样吐回未变动的旧坐标
        if (!moved && triggerMsg == WM_LBUTTONUP && g_hasPendingClickPt)
        {
            LONG dy = tsfPt.y - g_pendingClickScreenPt.y;
            if (dy < 0) dy = -dy;
            LONG dx = g_pendingClickScreenPt.x - tsfPt.x;
            bool clickFarFromStaleCaret = (dy > 85) || (dx < -140) || (dx > 720);
            if (clickFarFromStaleCaret)
            {
                if (!isFollowUpRetry)
                {
                    // 保留 40ms 后的一次异步帧补采机会，且绝不刷新陈旧时间戳
                    return;
                }

                g_postInputFollowUpArmed = false;
                g_hasPendingClickPt = false;
                InvalidateSharedCaret(shared, rootHwnd, triggerMsg, 0);
                return;
            }
        }

        // 非点击触发（如焦点/按键）若坐标毫无变化且距上次真实移动已超过 2.5s，不盲目续命旧时间戳，让主动切键干净回退到底部中央
        if (!moved && triggerMsg != WM_LBUTTONUP && g_lastConfirmedSampleTick != 0 && (now - g_lastConfirmedSampleTick) > 2500)
        {
            if (isFollowUpRetry)
            {
                g_postInputFollowUpArmed = false;
            }
            return;
        }

        g_lastTsfSamplePt = tsfPt;
        if (moved || triggerMsg == WM_LBUTTONUP)
        {
            g_lastConfirmedSampleTick = now;
        }

        InterlockedIncrement(&shared->ExplicitPosUpdates);
        WriteSharedCaretSample(shared, rootHwnd, targetHwnd, rootRect, tsfPt, tsfH, 4, triggerMsg, 0, 0, now);

        if (moved || isFollowUpRetry || triggerMsg != WM_LBUTTONUP)
        {
            g_postInputFollowUpArmed = false;
            if (triggerMsg == WM_LBUTTONUP)
            {
                g_hasPendingClickPt = false;
            }
        }
        return;
    }

    if (readOnly || (!hasImc && !hasTsfFocus && !noLayout))
    {
        g_postInputFollowUpArmed = false;
        InvalidateSharedCaret(shared, rootHwnd, triggerMsg, 0);
        return;
    }

    if (isFollowUpRetry)
    {
        g_postInputFollowUpArmed = false;
    }
}

static void ArmPostDispatchTsfSample(HWND hwnd, UINT msg, ULONGLONG now)
{
    g_pendingPostInputTsf = true;
    g_postInputFollowUpArmed = true;
    g_pendingPostInputHwnd = hwnd;
    g_pendingPostInputMsg = msg;
    g_pendingPostInputTick = now;

    // 投递零副作用 WM_NULL，确保当前消息在 DispatchMessage 完成后立刻唤醒 WH_GETMESSAGE 执行后置采样
    if (hwnd != NULL && IsWindow(hwnd))
    {
        PostMessageW(hwnd, WM_NULL, 0, 0);
    }
}

static void HandleHookMessage(HWND msgHwnd, UINT msg, WPARAM wParam, LPARAM lParam, bool fromGetMessage)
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
        if ((now - g_lastStateCheckTick) < 16)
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

    // 队列化交互消息 (WM_LBUTTONUP / WM_KEYUP / WM_CHAR) 在 WH_GETMESSAGE 阶段尚未进入 WndProc，
    // 跳过纯修饰键 (Shift/Ctrl/Alt/Win/CapsLock) 防止切输入法误刷新陈旧 CUAS 坐标，
    // 其余输入在 DispatchMessage 完成后立刻经 WM_NULL 精确采样
    if (fromGetMessage && (msg == WM_LBUTTONUP || msg == WM_KEYUP || msg == WM_CHAR))
    {
        if (msg == WM_KEYUP && IsModifierOnlyVirtualKey(wParam))
        {
            return;
        }
        ArmPostDispatchTsfSample(targetHwnd, msg, now);
        return;
    }

    HIMC hImc = ImmGetContext(targetHwnd);
    HWND imcOwner = targetHwnd;
    if (hImc == NULL && rootHwnd != targetHwnd)
    {
        hImc = ImmGetContext(rootHwnd);
        imcOwner = rootHwnd;
    }

    if (hImc == NULL)
    {
        // 焦点进入或上下文切换时，先预约分发完成后的 TSF 探测（兼容无 HIMC 的纯 TSF 应用，并在失焦时精确清缓存）
        if (msg == WM_SETFOCUS || (msg == WM_IME_SETCONTEXT && wParam != 0))
        {
            ArmPostDispatchTsfSample(targetHwnd, msg, now);
            return;
        }

        InvalidateSharedCaret(shared, rootHwnd, msg, wParam);
        return;
    }

    if (!isPosPush)
    {
        ImmReleaseContext(imcOwner, hImc);
        if (msg == WM_SETFOCUS || (msg == WM_IME_SETCONTEXT && wParam != 0))
        {
            ArmPostDispatchTsfSample(targetHwnd, msg, now);
        }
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

    if (sourceKind == 1 || sourceKind == 2)
    {
        g_lastImmPosPushTick = now;
        g_lastConfirmedSampleTick = now;
        g_lastTsfSamplePt = screenPt;
        g_postInputFollowUpArmed = false;
    }

    if (sourceKind == 0 && fromGetMessage && (now - g_lastTsfSampleTick) >= 20)
    {
        g_lastTsfSampleTick = now;
        POINT tsfPt = { 0, 0 };
        LONG tsfH = 22;
        bool hasTsfFocus = false;
        bool noLayout = false;
        bool readOnly = false;
        if (TrySampleTsfCaretSafe(rootRect, &tsfPt, &tsfH, &hasTsfFocus, &noLayout, &readOnly))
        {
            screenPt = tsfPt;
            caretH = tsfH;
            sourceKind = 4;
            g_lastTsfSamplePt = tsfPt;
        }
    }

    if (sourceKind == 0)
    {
        shared->LastMsg = static_cast<LONG>(msg);
        shared->LastWParam = static_cast<LONG>(wParam);
        if (compStyle != 0)
        {
            shared->LastCompStyle = compStyle;
        }
        return;
    }

    WriteSharedCaretSample(shared, rootHwnd, targetHwnd, rootRect, screenPt, caretH, sourceKind, msg, wParam, compStyle, now);
}

static LRESULT CALLBACK CallWndHookProc(int nCode, WPARAM wParam, LPARAM lParam)
{
    if (nCode == HC_ACTION && lParam != 0)
    {
        const CWPSTRUCT* cwp = reinterpret_cast<const CWPSTRUCT*>(lParam);
        if (cwp != NULL && IsRelevantMessage(cwp->message, cwp->wParam))
        {
            HandleHookMessage(cwp->hwnd, cwp->message, cwp->wParam, cwp->lParam, false);
        }
    }
    return CallNextHookEx(NULL, nCode, wParam, lParam);
}

static LRESULT CALLBACK GetMsgHookProc(int nCode, WPARAM wParam, LPARAM lParam)
{
    if (nCode == HC_ACTION && wParam == PM_REMOVE && lParam != 0)
    {
        const MSG* m = reinterpret_cast<const MSG*>(lParam);
        if (m != NULL)
        {
            // 优先在 DispatchMessage 执行完毕后的下一次泵边界完成 TSF 后置采样
            if (g_pendingPostInputTsf)
            {
                g_pendingPostInputTsf = false;
                HWND sampleHwnd = (g_pendingPostInputHwnd != NULL && IsWindow(g_pendingPostInputHwnd))
                    ? g_pendingPostInputHwnd
                    : m->hwnd;
                ExecuteDeferredTsfSample(sampleHwnd, g_pendingPostInputMsg, false);
            }
            else if (g_postInputFollowUpArmed)
            {
                ULONGLONG elapsed = GetTickCount64() - g_pendingPostInputTick;
                if (elapsed > 260)
                {
                    g_postInputFollowUpArmed = false;
                }
                else if (elapsed >= 40)
                {
                    g_postInputFollowUpArmed = false;
                    HWND sampleHwnd = (g_pendingPostInputHwnd != NULL && IsWindow(g_pendingPostInputHwnd))
                        ? g_pendingPostInputHwnd
                        : m->hwnd;
                    ExecuteDeferredTsfSample(sampleHwnd, g_pendingPostInputMsg, true);
                }
            }

            if (IsRelevantMessage(m->message, m->wParam) || m->message == WM_CHAR)
            {
                if (m->message == WM_LBUTTONUP)
                {
                    g_pendingClickScreenPt = m->pt;
                    g_hasPendingClickPt = true;
                }
                HandleHookMessage(m->hwnd, m->message, m->wParam, m->lParam, true);
            }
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
