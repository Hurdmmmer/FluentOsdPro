#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <imm.h>
#include <msctf.h>
#include <oleauto.h>
#include <stdint.h>

static const wchar_t* kSharedMapName = L"Local\\FluentOsdPro_ImeCaret_v1";
static const wchar_t* kProbeAckEventName = L"Local\\FluentOsdPro_ImeProbeAck_v1";
static const wchar_t* kProbeCaretMsgName = L"FluentOsdPro_ProbeCaret_v1";

static const LONG kProtoHasImc        = 0x01;
static const LONG kProtoTsfDisabled   = 0x02;
static const LONG kProtoTsfEmptyCtx   = 0x04;
static const LONG kProtoTsfReadOnly   = 0x08;
static const LONG kProtoTsfNoLayout   = 0x10;
static const LONG kProtoHasTsfFocus   = 0x20;
static const LONG kProtoTsfTransitory = 0x40;
static const LONG kProtoImrSupported  = 0x80;
static const LONG kProtoImrHit        = 0x100;
static const LONG kProtoImmDirectHit  = 0x200;

static const LONG kProbeResultNone        = 0;
static const LONG kProbeResultHit         = 1;
static const LONG kProbeResultInvalidated = 2;
static const LONG kProbeResultNoSignal    = 3;

#pragma pack(push, 4)
/// <summary>
/// 跨进程低完整性共享内存快照（V4），用于在钩子线程与主控进程间原子传递光标矩形与协议状态。
/// </summary>
struct ImeHookSharedState
{
    volatile LONG Seq;
    LONG Version;
    ULONG64 TargetHwnd;
    ULONG64 SourceHwnd;
    LONG ScreenX;
    LONG ScreenY;
    LONG CaretWidth;
    LONG CaretHeight;
    LONG RelX;
    LONG RelY;
    LONG WinWidth;
    LONG WinHeight;
    LONG SourceKind;         // 1 = ImmCompositionWindow, 2 = ImmCandidateWindow, 3 = LocalCaret, 4 = TsfGetTextExt, 5 = ImrQueryCharPos, 6 = ImmDirectQuery
    LONG LastCompStyle;
    LONG LastMsg;
    LONG LastWParam;
    LONG ImeActive;          // 1 = 存在有效光标, 0 = 已失效或离开可编辑区
    LONG ProtocolFlags;      // 协议诊断位掩码
    ULONG64 LastSampleTickMs;
    ULONG64 LastImeSampleTickMs;
    volatile LONG TotalEvents;
    volatile LONG ImeEvents;
    volatile LONG ExplicitPosUpdates;
    volatile LONG ImmCtxNulls;
    volatile LONG InvalidationGen;
    volatile LONG SampleHits;
    volatile LONG ProbeAckToken;
    LONG ProbeResultCode;
};
#pragma pack(pop)

static HHOOK g_callWndHook = NULL;
static HHOOK g_getMsgHook = NULL;
static HINSTANCE g_hInst = NULL;
static HANDLE g_hMap = NULL;
static HANDLE g_hProbeAckEvent = NULL;
static UINT g_probeCaretMsg = 0;
static ImeHookSharedState* g_shared = NULL;

static ULONGLONG g_lastImeSampleTick = 0;
static ULONGLONG g_lastStateCheckTick = 0;
static ULONGLONG g_lastDeferredSampleTick = 0;
static ULONGLONG g_lastImmPosPushTick = 0;
static ULONGLONG g_lastConfirmedSampleTick = 0;
static HWND g_lastImmPushRootHwnd = NULL;
static HWND g_imrSupportedRootHwnd = NULL;
static HWND g_imrSupportedChildHwnd = NULL;
static HWND g_immCaretRootHwnd = NULL;
static HWND g_immCaretChildHwnd = NULL;
static bool g_pendingPostInputSample = false;
static bool g_postInputFollowUpArmed = false;
static HWND g_pendingPostInputHwnd = NULL;
static UINT g_pendingPostInputMsg = 0;
static ULONGLONG g_pendingPostInputTick = 0;
static POINT g_lastSamplePt = { -1, -1 };
static bool g_inImrQuery = false;

typedef HRESULT (WINAPI *PFN_TF_GetThreadMgr)(ITfThreadMgr **pptim);

/// <summary>
/// 读取 TSF 对象（ITfThreadMgr 或 ITfContext）指定 Compartment 的布尔开关状态。
/// </summary>
static bool QueryTsfCompartmentFlag(IUnknown* pUnknown, REFGUID rguid)
{
    if (pUnknown == NULL)
    {
        return false;
    }

    bool flag = false;
    ITfCompartmentMgr* pCompMgr = NULL;
    if (SUCCEEDED(pUnknown->QueryInterface(IID_ITfCompartmentMgr, reinterpret_cast<void**>(&pCompMgr))) && pCompMgr != NULL)
    {
        ITfCompartment* pComp = NULL;
        if (SUCCEEDED(pCompMgr->GetCompartment(rguid, &pComp)) && pComp != NULL)
        {
            VARIANT var;
            VariantInit(&var);
            if (SUCCEEDED(pComp->GetValue(&var)))
            {
                if (var.vt == VT_I4)
                {
                    flag = (var.lVal != 0);
                }
                else if (var.vt == VT_BOOL)
                {
                    flag = (var.boolVal != VARIANT_FALSE);
                }
                VariantClear(&var);
            }
            pComp->Release();
        }
        pCompMgr->Release();
    }
    return flag;
}

/// <summary>
/// 严格同步只读的 TSF 编辑会话，读取真实 TSF 文档的 ITfContextView::GetTextExt 光标矩形，
/// 并识别只读状态、CUAS 过渡兼容层标记（TS_SS_TRANSITORY）及延迟布局状态。
/// </summary>
class CSyncTsfCaretEditSession final : public ITfEditSession
{
public:
    explicit CSyncTsfCaretEditSession(ITfContext* pContext)
        : m_refCount(1), m_pContext(pContext), m_success(false), m_noLayout(false), m_readOnly(false), m_transitory(false)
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
        if (SUCCEEDED(m_pContext->GetStatus(&status)))
        {
            if ((status.dwStaticFlags & TS_SS_TRANSITORY) != 0)
            {
                m_transitory = true;
            }
            if ((status.dwDynamicFlags & TS_SD_READONLY) != 0 ||
                (status.dwStaticFlags & TS_SD_READONLY) != 0)
            {
                m_readOnly = true;
                return S_OK;
            }
        }

        if (m_transitory)
        {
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
    bool IsTransitory() const { return m_transitory; }

private:
    volatile LONG m_refCount;
    ITfContext* m_pContext;
    RECT m_rc;
    bool m_success;
    bool m_noLayout;
    bool m_readOnly;
    bool m_transitory;
};

/// <summary>
/// 初始化跨进程共享内存映射与按需探测消息/回执事件句柄。
/// </summary>
static ImeHookSharedState* EnsureSharedState()
{
    if (g_probeCaretMsg == 0)
    {
        g_probeCaretMsg = RegisterWindowMessageW(kProbeCaretMsgName);
    }

    if (g_hProbeAckEvent == NULL)
    {
        g_hProbeAckEvent = OpenEventW(EVENT_MODIFY_STATE, FALSE, kProbeAckEventName);
    }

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

/// <summary>
/// 卸载时释放共享内存与事件句柄。
/// </summary>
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
    if (g_hProbeAckEvent != NULL)
    {
        CloseHandle(g_hProbeAckEvent);
        g_hProbeAckEvent = NULL;
    }
}

/// <summary>
/// 判断消息是否属于显式 IME 位置推送事件。
/// </summary>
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

/// <summary>
/// 判断消息是否属于可能改变输入焦点或光标位置的交互事件。
/// </summary>
static bool IsImeContextVerifyMessage(UINT msg)
{
    return msg == WM_IME_SETCONTEXT ||
           msg == WM_LBUTTONUP ||
           msg == WM_KEYUP ||
           msg == WM_SETFOCUS;
}

/// <summary>
/// 判断虚拟键码是否为纯修饰键，避免切换输入法快捷键误触发采样。
/// </summary>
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

/// <summary>
/// 校验屏幕坐标是否落在目标顶层窗口有效可视范围内且非伪造的左上角原点。
/// </summary>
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

/// <summary>
/// 解析消息对应的顶层窗口句柄、实际输入宿主句柄（优先当前线程同根焦点子窗口）及窗口屏幕矩形。
/// </summary>
static bool ResolveTargetWindow(HWND msgHwnd, HWND* outTargetHwnd, HWND* outRootHwnd, RECT* outRootRect)
{
    HWND root = NULL;
    HWND candidate = NULL;

    if (msgHwnd != NULL && IsWindow(msgHwnd))
    {
        HWND r = GetAncestor(msgHwnd, GA_ROOT);
        if (r == NULL)
        {
            r = msgHwnd;
        }
        RECT rc = { 0, 0, 0, 0 };
        if (GetWindowRect(r, &rc) && (rc.right - rc.left) >= 80 && (rc.bottom - rc.top) >= 60)
        {
            root = r;
            candidate = msgHwnd;
            *outRootRect = rc;
        }
    }

    HWND focused = GetFocus();
    if (focused != NULL && IsWindow(focused))
    {
        HWND focusedRoot = GetAncestor(focused, GA_ROOT);
        if (focusedRoot == NULL)
        {
            focusedRoot = focused;
        }

        if (root == NULL)
        {
            RECT rc = { 0, 0, 0, 0 };
            if (GetWindowRect(focusedRoot, &rc) && (rc.right - rc.left) >= 80 && (rc.bottom - rc.top) >= 60)
            {
                root = focusedRoot;
                candidate = focused;
                *outRootRect = rc;
            }
        }
        else if (focusedRoot == root && candidate == root && focused != root)
        {
            // 顶层外壳窗口收到探测/激活消息时，下沉到当前真正持有键盘焦点的子画布（如 MyGoSurface）
            candidate = focused;
        }
    }

    if (root == NULL)
    {
        HWND active = GetActiveWindow();
        if (active == NULL || !IsWindow(active))
        {
            return false;
        }
        HWND activeRoot = GetAncestor(active, GA_ROOT);
        if (activeRoot == NULL)
        {
            activeRoot = active;
        }
        RECT rc = { 0, 0, 0, 0 };
        if (!GetWindowRect(activeRoot, &rc) || (rc.right - rc.left) < 80 || (rc.bottom - rc.top) < 60)
        {
            return false;
        }
        root = activeRoot;
        candidate = active;
        *outRootRect = rc;
    }

    *outTargetHwnd = (candidate != NULL && IsWindow(candidate)) ? candidate : root;
    *outRootHwnd = root;
    return true;
}

/// <summary>
/// 收集与当前输入线程归属一致的候选窗口句柄（按焦点子窗、上次命中子窗、顶层窗、可见同线程子画布排序）。
/// </summary>
static int CollectImrCandidateWindows(HWND targetHwnd, HWND rootHwnd, HWND outList[6])
{
    int count = 0;
    DWORD curTid = GetCurrentThreadId();

    auto appendUnique = [&](HWND h)
    {
        if (h == NULL || !IsWindow(h) || count >= 6)
        {
            return;
        }
        if (GetWindowThreadProcessId(h, NULL) != curTid)
        {
            return;
        }
        for (int i = 0; i < count; i++)
        {
            if (outList[i] == h)
            {
                return;
            }
        }
        outList[count++] = h;
    };

    appendUnique(targetHwnd);
    if (g_imrSupportedRootHwnd == rootHwnd && g_imrSupportedChildHwnd != NULL)
    {
        appendUnique(g_imrSupportedChildHwnd);
    }
    if (g_immCaretRootHwnd == rootHwnd && g_immCaretChildHwnd != NULL)
    {
        appendUnique(g_immCaretChildHwnd);
    }
    appendUnique(rootHwnd);

    // 仅遍历前若干个同线程可见子窗口，覆盖未聚焦子画布但由子画布承接 WM_IME_REQUEST 的架构
    HWND child = GetWindow(rootHwnd, GW_CHILD);
    int scanned = 0;
    while (child != NULL && scanned < 8 && count < 6)
    {
        if (IsWindowVisible(child))
        {
            appendUnique(child);
        }
        child = GetWindow(child, GW_HWNDNEXT);
        scanned++;
    }

    return count;
}

/// <summary>
/// 在顶层消息泵边界安全向目标窗口发送标准 WM_IME_REQUEST(IMR_QUERYCHARPOSITION) 同步查询实时光标矩形。
/// </summary>
static bool TryQueryImrCharPositionNoSeh(
    HWND targetHwnd,
    HWND rootHwnd,
    const RECT& rootRect,
    HWND* outActualTarget,
    POINT* outPt,
    LONG* outHeight)
{
    if (g_inImrQuery)
    {
        return false;
    }

    g_inImrQuery = true;
    bool hit = false;

    HWND candidates[6] = {};
    int count = CollectImrCandidateWindows(targetHwnd, rootHwnd, candidates);
    for (int i = 0; i < count; i++)
    {
        HWND h = candidates[i];
        IMECHARPOSITION icp = {};
        icp.dwSize = sizeof(IMECHARPOSITION);
        icp.dwCharPos = 0;

        LRESULT res = SendMessageW(h, WM_IME_REQUEST, IMR_QUERYCHARPOSITION, reinterpret_cast<LPARAM>(&icp));
        if (res != 0 && (icp.pt.x != 0 || icp.pt.y != 0) &&
            IsPointReasonableInWindow(icp.pt.x, icp.pt.y, rootRect))
        {
            *outActualTarget = h;
            outPt->x = icp.pt.x;
            outPt->y = icp.pt.y;
            LONG lineH = static_cast<LONG>(icp.cLineHeight);
            *outHeight = (lineH >= 6 && lineH <= 120) ? lineH : 22;
            hit = true;
            break;
        }
    }

    g_inImrQuery = false;
    return hit;
}

/// <summary>
/// 带 SEH 异常隔离的 WM_IME_REQUEST(IMR_QUERYCHARPOSITION) 光标查询包装器。
/// </summary>
static bool TryQueryImrCharPositionSafe(
    HWND targetHwnd,
    HWND rootHwnd,
    const RECT& rootRect,
    HWND* outActualTarget,
    POINT* outPt,
    LONG* outHeight)
{
    __try
    {
        return TryQueryImrCharPositionNoSeh(targetHwnd, rootHwnd, rootRect, outActualTarget, outPt, outHeight);
    }
    __except (EXCEPTION_EXECUTE_HANDLER)
    {
        g_inImrQuery = false;
        return false;
    }
}

/// <summary>
/// 直接从输入宿主子画布或窗口的活跃 HIMC 读取应用显式设置的 COMPOSITIONFORM / CANDIDATEFORM 光标位置与行高。
/// 兼容仅通过 ImmSetCompositionWindow / ImmSetCandidateWindow 更新实时光标的引擎（如 mygo@ec96dbe0c477 驱动的 Kero）。
/// </summary>
static bool TryQueryDirectImmCaret(
    HWND targetHwnd,
    HWND rootHwnd,
    const RECT& rootRect,
    HWND* outActualTarget,
    POINT* outPt,
    LONG* outWidth,
    LONG* outHeight,
    bool* outKnownOwnerImcNull)
{
    *outActualTarget = targetHwnd;
    *outWidth = 0;
    *outHeight = 22;
    *outKnownOwnerImcNull = false;

    // 若已明确识别该顶层窗口由某个子画布（如 MyGoSurface）管理 HIMC，则严格只检查该子画布，
    // 绝不回退读取顶层外壳窗口的默认空 HIMC，确保 ImmAssociateContextEx(child, 0, 0) 立即触发失效。
    HWND candidates[6] = {};
    int count = 0;
    if (g_immCaretRootHwnd == rootHwnd && g_immCaretChildHwnd != NULL && IsWindow(g_immCaretChildHwnd))
    {
        candidates[count++] = g_immCaretChildHwnd;
    }
    else
    {
        count = CollectImrCandidateWindows(targetHwnd, rootHwnd, candidates);
    }

    for (int i = 0; i < count; i++)
    {
        HWND h = candidates[i];
        HIMC hImc = ImmGetContext(h);
        if (hImc == NULL)
        {
            if (g_immCaretRootHwnd == rootHwnd && g_immCaretChildHwnd == h)
            {
                *outKnownOwnerImcNull = true;
            }
            continue;
        }

        POINT clientPt = { 0, 0 };
        bool hasPt = false;
        LONG caretW = 0;
        LONG caretH = 22;
        bool hasExplicitHeight = false;

        CANDIDATEFORM cand = {};
        if (ImmGetCandidateWindow(hImc, 0, &cand) && cand.dwStyle != 0)
        {
            if ((cand.dwStyle & CFS_EXCLUDE) != 0)
            {
                LONG cw = cand.rcArea.right - cand.rcArea.left;
                LONG ch = cand.rcArea.bottom - cand.rcArea.top;
                if (ch >= 6 && ch <= 120)
                {
                    caretH = ch;
                    hasExplicitHeight = true;
                }
                if (cw > 1 && cw <= 140)
                {
                    caretW = cw;
                }
                if (cand.rcArea.left != 0 || cand.rcArea.top != 0)
                {
                    clientPt.x = cand.rcArea.left;
                    clientPt.y = cand.rcArea.top;
                    hasPt = true;
                }
            }
            else if (cand.ptCurrentPos.x != 0 || cand.ptCurrentPos.y != 0)
            {
                clientPt = cand.ptCurrentPos;
                hasPt = true;
            }
        }

        COMPOSITIONFORM cf = {};
        if (ImmGetCompositionWindow(hImc, &cf) && cf.dwStyle != 0)
        {
            POINT pt = cf.ptCurrentPos;
            if (pt.x == 0 && pt.y == 0 && (cf.dwStyle & CFS_RECT) != 0)
            {
                pt.x = cf.rcArea.left;
                pt.y = cf.rcArea.top;
            }
            if (pt.x != 0 || pt.y != 0)
            {
                clientPt = pt;
                hasPt = true;
            }
            if ((cf.dwStyle & CFS_RECT) != 0)
            {
                LONG cw = cf.rcArea.right - cf.rcArea.left;
                LONG ch = cf.rcArea.bottom - cf.rcArea.top;
                if (cw > 1 && cw <= 140 && caretW == 0)
                {
                    caretW = cw;
                }
                if (ch >= 6 && ch <= 120 && !hasExplicitHeight)
                {
                    caretH = ch;
                }
            }
        }

        ImmReleaseContext(h, hImc);

        if (hasPt)
        {
            POINT screenPt = clientPt;
            if (ClientToScreen(h, &screenPt) && IsPointReasonableInWindow(screenPt.x, screenPt.y, rootRect))
            {
                *outActualTarget = h;
                *outPt = screenPt;
                *outWidth = caretW;
                *outHeight = caretH;
                return true;
            }
        }
    }

    return false;
}

/// <summary>
/// 检查真实输入宿主窗口（不回退至顶层外壳窗口）是否关联了活动 HIMC。
/// </summary>
static bool QueryDirectImcActive(HWND targetHwnd, HWND rootHwnd)
{
    HWND imcCheckHwnd = targetHwnd;
    if (imcCheckHwnd == rootHwnd && g_imrSupportedRootHwnd == rootHwnd &&
        g_imrSupportedChildHwnd != NULL && IsWindow(g_imrSupportedChildHwnd))
    {
        imcCheckHwnd = g_imrSupportedChildHwnd;
    }
    else if (imcCheckHwnd == rootHwnd && g_immCaretRootHwnd == rootHwnd &&
        g_immCaretChildHwnd != NULL && IsWindow(g_immCaretChildHwnd))
    {
        imcCheckHwnd = g_immCaretChildHwnd;
    }

    HIMC hImc = ImmGetContext(imcCheckHwnd);
    if (hImc != NULL)
    {
        ImmReleaseContext(imcCheckHwnd, hImc);
        return true;
    }
    return false;
}

/// <summary>
/// 将共享内存中的当前光标缓存标记为协议级失效，并递增失效代次通知主控端清除缓存。
/// </summary>
static void InvalidateSharedCaret(ImeHookSharedState* shared, HWND rootHwnd, UINT msg, WPARAM wParam, LONG protocolFlags)
{
    InterlockedIncrement(&shared->ImmCtxNulls);
    g_lastSamplePt.x = -1;
    g_lastSamplePt.y = -1;
    g_lastConfirmedSampleTick = 0;

    LONG seq = shared->Seq;
    InterlockedExchange(&shared->Seq, (seq | 1));

    shared->Version = 4;
    shared->TargetHwnd = static_cast<ULONG64>(reinterpret_cast<uintptr_t>(rootHwnd));
    shared->SourceKind = 0;
    shared->ImeActive = 0;
    shared->CaretWidth = 0;
    shared->ProtocolFlags = protocolFlags;
    shared->LastMsg = static_cast<LONG>(msg);
    shared->LastWParam = static_cast<LONG>(wParam);
    shared->ProbeResultCode = kProbeResultInvalidated;

    InterlockedIncrement(&shared->InvalidationGen);
    InterlockedExchange(&shared->Seq, (seq | 1) + 1);
}

/// <summary>
/// 读取原生 TSF 文档上下文光标位置，明确排除 CUAS 合成的 TS_SS_TRANSITORY 过渡壳以防旧坐标回声。
/// </summary>
static bool TrySampleTsfCaretNoSeh(
    const RECT& rootRect,
    bool hasImc,
    POINT* outPt,
    LONG* outWidth,
    LONG* outHeight,
    LONG* outProtocolFlags)
{
    LONG pf = *outProtocolFlags;
    if (hasImc)
    {
        pf |= kProtoHasImc;
    }
    *outWidth = 0;
    *outHeight = 22;
    *outProtocolFlags = pf;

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

    if (QueryTsfCompartmentFlag(pThreadMgr, GUID_COMPARTMENT_KEYBOARD_DISABLED))
    {
        pf |= kProtoTsfDisabled;
        *outProtocolFlags = pf;
        pThreadMgr->Release();
        return false;
    }
    if (QueryTsfCompartmentFlag(pThreadMgr, GUID_COMPARTMENT_EMPTYCONTEXT))
    {
        pf |= kProtoTsfEmptyCtx;
        *outProtocolFlags = pf;
        pThreadMgr->Release();
        return false;
    }

    ITfDocumentMgr* pDocMgr = NULL;
    if (FAILED(pThreadMgr->GetFocus(&pDocMgr)) || pDocMgr == NULL)
    {
        *outProtocolFlags = pf;
        pThreadMgr->Release();
        return false;
    }

    ITfContext* pContext = NULL;
    if (FAILED(pDocMgr->GetTop(&pContext)) || pContext == NULL)
    {
        *outProtocolFlags = pf;
        pDocMgr->Release();
        pThreadMgr->Release();
        return false;
    }

    if (QueryTsfCompartmentFlag(pContext, GUID_COMPARTMENT_KEYBOARD_DISABLED))
    {
        pf |= kProtoTsfDisabled;
        *outProtocolFlags = pf;
        pContext->Release();
        pDocMgr->Release();
        pThreadMgr->Release();
        return false;
    }
    if (QueryTsfCompartmentFlag(pContext, GUID_COMPARTMENT_EMPTYCONTEXT))
    {
        pf |= kProtoTsfEmptyCtx;
        *outProtocolFlags = pf;
        pContext->Release();
        pDocMgr->Release();
        pThreadMgr->Release();
        return false;
    }

    pf |= kProtoHasTsfFocus;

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
            HRESULT hrReq = pContext->RequestEditSession(clientId, pSession, TF_ES_SYNC | TF_ES_READ, &hrSession);
            RECT rc = { 0, 0, 0, 0 };
            if (SUCCEEDED(hrReq) && SUCCEEDED(hrSession))
            {
                if (pSession->IsTransitory())
                {
                    // TS_SS_TRANSITORY 属于 CUAS 为 IMM32 合成的过渡壳，严禁作为独立 TSF 坐标源续命
                    pf |= kProtoTsfTransitory;
                    pf &= ~kProtoHasTsfFocus;
                }
                else if (pSession->IsReadOnly())
                {
                    pf |= kProtoTsfReadOnly;
                    pf &= ~kProtoHasTsfFocus;
                }
                else if (pSession->IsNoLayout())
                {
                    pf |= kProtoTsfNoLayout;
                }
                else if (pSession->GetResultRect(&rc) && IsPointReasonableInWindow(rc.left, rc.top, rootRect))
                {
                    outPt->x = rc.left;
                    outPt->y = rc.top;
                    LONG w = rc.right - rc.left;
                    LONG h = rc.bottom - rc.top;
                    *outWidth = (w > 0 && w <= 140) ? w : 0;
                    *outHeight = (h >= 6 && h <= 120) ? h : 22;
                    gotCaret = true;
                }
            }
            pSession->Release();
        }

        pThreadMgr->Deactivate();
    }

    *outProtocolFlags = pf;
    pContext->Release();
    pDocMgr->Release();
    pThreadMgr->Release();
    return gotCaret;
}

static bool TrySampleTsfCaretSafe(
    const RECT& rootRect,
    bool hasImc,
    POINT* outPt,
    LONG* outWidth,
    LONG* outHeight,
    LONG* outProtocolFlags)
{
    __try
    {
        return TrySampleTsfCaretNoSeh(rootRect, hasImc, outPt, outWidth, outHeight, outProtocolFlags);
    }
    __except (EXCEPTION_EXECUTE_HANDLER)
    {
        *outWidth = 0;
        *outHeight = 22;
        if (hasImc)
        {
            *outProtocolFlags |= kProtoHasImc;
        }
        return false;
    }
}

/// <summary>
/// 原子写入有效光标采样结果至共享内存。
/// </summary>
static void WriteSharedCaretSample(
    ImeHookSharedState* shared,
    HWND rootHwnd,
    HWND targetHwnd,
    const RECT& rootRect,
    POINT screenPt,
    LONG caretW,
    LONG caretH,
    LONG sourceKind,
    LONG protocolFlags,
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

    shared->Version = 4;
    shared->TargetHwnd = static_cast<ULONG64>(reinterpret_cast<uintptr_t>(rootHwnd));
    shared->SourceHwnd = static_cast<ULONG64>(reinterpret_cast<uintptr_t>(targetHwnd));
    shared->ScreenX = screenPt.x;
    shared->ScreenY = screenPt.y;
    shared->CaretWidth = caretW;
    shared->CaretHeight = caretH;
    shared->RelX = screenPt.x - rootRect.left;
    shared->RelY = screenPt.y - rootRect.top;
    shared->WinWidth = winW;
    shared->WinHeight = winH;
    shared->SourceKind = sourceKind;
    shared->ImeActive = 1;
    shared->ProtocolFlags = protocolFlags;
    shared->LastSampleTickMs = now;
    shared->LastImeSampleTickMs = now;
    shared->ProbeResultCode = kProbeResultHit;

    InterlockedIncrement(&shared->SampleHits);
    InterlockedExchange(&shared->Seq, (seq | 1) + 1);
}

/// <summary>
/// 完成主控端异步探测令牌回执并唤醒等待事件。
/// </summary>
static void CompleteProbeAck(ImeHookSharedState* shared, LONG probeToken, LONG resultCode)
{
    if (shared == NULL || probeToken == 0)
    {
        return;
    }

    shared->ProbeResultCode = resultCode;
    InterlockedExchange(&shared->ProbeAckToken, probeToken);
    if (g_hProbeAckEvent != NULL)
    {
        SetEvent(g_hProbeAckEvent);
    }
}

/// <summary>
/// 在顶层消息泵边界执行零重入的协议级光标采样：
/// 第一优先级直查标准 WM_IME_REQUEST(IMR_QUERYCHARPOSITION)，第二优先级采样非过渡态原生 TSF。
/// </summary>
static void ExecuteDeferredCaretSample(
    HWND fallbackHwnd,
    UINT triggerMsg,
    bool isFollowUpRetry,
    bool isExplicitProbe,
    LONG probeToken)
{
    ULONGLONG now = GetTickCount64();
    ImeHookSharedState* shared = EnsureSharedState();
    if (shared == NULL)
    {
        return;
    }

    if (!isExplicitProbe)
    {
        if ((now - g_lastImmPosPushTick) < 250)
        {
            g_postInputFollowUpArmed = false;
            return;
        }
        if ((now - g_lastDeferredSampleTick) < 16)
        {
            return;
        }
    }
    g_lastDeferredSampleTick = now;

    HWND targetHwnd = NULL;
    HWND rootHwnd = NULL;
    RECT rootRect = { 0, 0, 0, 0 };
    if (!ResolveTargetWindow(fallbackHwnd, &targetHwnd, &rootHwnd, &rootRect))
    {
        CompleteProbeAck(shared, probeToken, kProbeResultNoSignal);
        return;
    }

    bool knownImrRoot = (g_imrSupportedRootHwnd == rootHwnd);
    bool hasImc = QueryDirectImcActive(targetHwnd, rootHwnd);
    LONG pf = hasImc ? kProtoHasImc : 0;
    if (knownImrRoot)
    {
        pf |= kProtoImrSupported;
    }

    // 1. 第一优先级：通过标准 WM_IME_REQUEST(IMR_QUERYCHARPOSITION) 直接向目标窗口过程询问实时光标
    HWND actualImrTarget = targetHwnd;
    POINT imrPt = { 0, 0 };
    LONG imrH = 22;
    if (TryQueryImrCharPositionSafe(targetHwnd, rootHwnd, rootRect, &actualImrTarget, &imrPt, &imrH))
    {
        g_imrSupportedRootHwnd = rootHwnd;
        g_imrSupportedChildHwnd = (actualImrTarget != rootHwnd) ? actualImrTarget : NULL;
        hasImc = QueryDirectImcActive(actualImrTarget, rootHwnd);
        pf = (hasImc ? kProtoHasImc : 0) | kProtoImrSupported | kProtoImrHit;

        bool moved = (g_lastSamplePt.x != imrPt.x || g_lastSamplePt.y != imrPt.y);
        g_lastSamplePt = imrPt;
        g_lastConfirmedSampleTick = now;

        InterlockedIncrement(&shared->ExplicitPosUpdates);
        WriteSharedCaretSample(shared, rootHwnd, actualImrTarget, rootRect, imrPt, 0, imrH, 5, pf, triggerMsg, 0, 0, now);

        if (moved || isFollowUpRetry || isExplicitProbe || triggerMsg != WM_LBUTTONUP)
        {
            g_postInputFollowUpArmed = false;
        }
        CompleteProbeAck(shared, probeToken, kProbeResultHit);
        return;
    }

    // 目标窗口原生支持 IMR_QUERYCHARPOSITION，但本次返回 0 说明已明确离开可编辑输入控件
    if (knownImrRoot)
    {
        g_postInputFollowUpArmed = false;
        InvalidateSharedCaret(shared, rootHwnd, triggerMsg, 0, pf);
        CompleteProbeAck(shared, probeToken, kProbeResultInvalidated);
        return;
    }

    // 2. 第二优先级：直接从活跃 HIMC 读取应用写入的 COMPOSITIONFORM / CANDIDATEFORM 实时光标与行高
    HWND actualImmTarget = targetHwnd;
    POINT immPt = { 0, 0 };
    LONG immW = 0;
    LONG immH = 22;
    bool knownImmOwnerNull = false;
    if (TryQueryDirectImmCaret(targetHwnd, rootHwnd, rootRect, &actualImmTarget, &immPt, &immW, &immH, &knownImmOwnerNull))
    {
        g_immCaretRootHwnd = rootHwnd;
        g_immCaretChildHwnd = (actualImmTarget != rootHwnd) ? actualImmTarget : NULL;
        pf = kProtoHasImc | kProtoImmDirectHit;

        bool moved = (g_lastSamplePt.x != immPt.x || g_lastSamplePt.y != immPt.y);
        g_lastSamplePt = immPt;
        g_lastConfirmedSampleTick = now;

        InterlockedIncrement(&shared->ExplicitPosUpdates);
        WriteSharedCaretSample(shared, rootHwnd, actualImmTarget, rootRect, immPt, immW, immH, 6, pf, triggerMsg, 0, 0, now);

        if (moved || isFollowUpRetry || isExplicitProbe || triggerMsg != WM_LBUTTONUP)
        {
            g_postInputFollowUpArmed = false;
        }
        CompleteProbeAck(shared, probeToken, kProbeResultHit);
        return;
    }

    if (knownImmOwnerNull || (!hasImc && (g_lastImmPushRootHwnd == rootHwnd || g_immCaretRootHwnd == rootHwnd)))
    {
        g_postInputFollowUpArmed = false;
        InvalidateSharedCaret(shared, rootHwnd, triggerMsg, 0, pf);
        CompleteProbeAck(shared, probeToken, kProbeResultInvalidated);
        return;
    }

    // 3. 第三优先级：仅针对非过渡态原生 TSF 文档执行 GetTextExt 采样
    POINT tsfPt = { 0, 0 };
    LONG tsfW = 0;
    LONG tsfH = 22;
    if (TrySampleTsfCaretSafe(rootRect, hasImc, &tsfPt, &tsfW, &tsfH, &pf))
    {
        bool hadPrev = (g_lastSamplePt.x >= 0 && g_lastSamplePt.y >= 0);
        bool moved = !hadPrev || (g_lastSamplePt.x != tsfPt.x || g_lastSamplePt.y != tsfPt.y);

        if (!isExplicitProbe && !moved && triggerMsg != WM_LBUTTONUP &&
            g_lastConfirmedSampleTick != 0 && (now - g_lastConfirmedSampleTick) > 2500)
        {
            if (isFollowUpRetry)
            {
                g_postInputFollowUpArmed = false;
            }
            CompleteProbeAck(shared, probeToken, kProbeResultNoSignal);
            return;
        }

        g_lastSamplePt = tsfPt;
        if (moved || triggerMsg == WM_LBUTTONUP || isExplicitProbe)
        {
            g_lastConfirmedSampleTick = now;
        }

        InterlockedIncrement(&shared->ExplicitPosUpdates);
        WriteSharedCaretSample(shared, rootHwnd, targetHwnd, rootRect, tsfPt, tsfW, tsfH, 4, pf, triggerMsg, 0, 0, now);

        if (moved || isFollowUpRetry || isExplicitProbe || triggerMsg != WM_LBUTTONUP)
        {
            g_postInputFollowUpArmed = false;
        }
        CompleteProbeAck(shared, probeToken, kProbeResultHit);
        return;
    }

    bool explicitlyDisabled = (pf & (kProtoTsfDisabled | kProtoTsfEmptyCtx | kProtoTsfReadOnly)) != 0;
    bool noLayout = (pf & kProtoTsfNoLayout) != 0;
    bool hasTsfFocus = (pf & kProtoHasTsfFocus) != 0;

    if (explicitlyDisabled || (!hasImc && !hasTsfFocus && !noLayout))
    {
        g_postInputFollowUpArmed = false;
        InvalidateSharedCaret(shared, rootHwnd, triggerMsg, 0, pf);
        CompleteProbeAck(shared, probeToken, kProbeResultInvalidated);
        return;
    }

    shared->ProtocolFlags = pf;
    if (isFollowUpRetry)
    {
        g_postInputFollowUpArmed = false;
    }
    CompleteProbeAck(shared, probeToken, kProbeResultNoSignal);
}

/// <summary>
/// 预约在当前输入消息 DispatchMessage 完成后通过 WM_NULL 在顶层消息泵执行安全采样。
/// </summary>
static void ArmPostDispatchCaretSample(HWND hwnd, UINT msg, ULONGLONG now)
{
    g_pendingPostInputSample = true;
    g_postInputFollowUpArmed = true;
    g_pendingPostInputHwnd = hwnd;
    g_pendingPostInputMsg = msg;
    g_pendingPostInputTick = now;

    if (hwnd != NULL && IsWindow(hwnd))
    {
        PostMessageW(hwnd, WM_NULL, 0, 0);
    }
}

/// <summary>
/// 处理 CallWndProc 与 GetMessage 捕获到的 IME 及焦点交互消息。
/// </summary>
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

    // 队列化输入事件跳过纯修饰键，其余统一推迟至 DispatchMessage 完成后在顶层消息泵边界安全采样
    if (fromGetMessage && (msg == WM_LBUTTONUP || msg == WM_KEYUP || msg == WM_CHAR))
    {
        if (msg == WM_KEYUP && IsModifierOnlyVirtualKey(wParam))
        {
            return;
        }
        ArmPostDispatchCaretSample(targetHwnd, msg, now);
        return;
    }

    // 仅检测实际输入目标句柄上的 HIMC，绝不回退至顶层外壳窗口伪造输入上下文
    HIMC hImc = ImmGetContext(targetHwnd);
    if (hImc == NULL)
    {
        if ((msg == WM_SETFOCUS || (msg == WM_IME_SETCONTEXT && wParam != 0)) && g_lastImmPushRootHwnd != rootHwnd)
        {
            ArmPostDispatchCaretSample(targetHwnd, msg, now);
            return;
        }

        InvalidateSharedCaret(shared, rootHwnd, msg, wParam, g_imrSupportedRootHwnd == rootHwnd ? kProtoImrSupported : 0);
        return;
    }

    if (!isPosPush)
    {
        ImmReleaseContext(targetHwnd, hImc);
        if (msg == WM_SETFOCUS || (msg == WM_IME_SETCONTEXT && wParam != 0))
        {
            ArmPostDispatchCaretSample(targetHwnd, msg, now);
        }
        return;
    }

    InterlockedIncrement(&shared->ExplicitPosUpdates);

    POINT screenPt = { 0, 0 };
    LONG caretW = 0;
    LONG caretH = 22;
    LONG sourceKind = 0;
    LONG compStyle = 0;
    LONG pf = kProtoHasImc | (g_imrSupportedRootHwnd == rootHwnd ? kProtoImrSupported : 0);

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
            if (cf.dwStyle & CFS_RECT)
            {
                LONG w = cf.rcArea.right - cf.rcArea.left;
                LONG h = cf.rcArea.bottom - cf.rcArea.top;
                if (w > 0 && w <= 140) caretW = w;
                if (h >= 6 && h <= 120) caretH = h;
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
                if (cand.dwStyle & CFS_EXCLUDE)
                {
                    LONG w = cand.rcArea.right - cand.rcArea.left;
                    LONG h = cand.rcArea.bottom - cand.rcArea.top;
                    if (w > 0 && w <= 140) caretW = w;
                    if (h >= 6 && h <= 120) caretH = h;
                }
            }
        }
    }

    ImmReleaseContext(targetHwnd, hImc);

    if (sourceKind == 1 || sourceKind == 2)
    {
        g_lastImmPosPushTick = now;
        g_lastConfirmedSampleTick = now;
        g_lastImmPushRootHwnd = rootHwnd;
        g_lastSamplePt = screenPt;
        g_postInputFollowUpArmed = false;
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

    WriteSharedCaretSample(shared, rootHwnd, targetHwnd, rootRect, screenPt, caretW, caretH, sourceKind, pf, msg, wParam, compStyle, now);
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
        MSG* m = reinterpret_cast<MSG*>(lParam);
        if (m != NULL)
        {
            if (g_probeCaretMsg == 0)
            {
                g_probeCaretMsg = RegisterWindowMessageW(kProbeCaretMsgName);
            }

            // 响应主控进程投递的异步光标探测消息：在顶层消息泵零重入执行并吞掉消息避免惊动宿主窗口过程
            if (g_probeCaretMsg != 0 && m->message == g_probeCaretMsg)
            {
                LONG probeToken = static_cast<LONG>(m->wParam);
                HWND probeHwnd = m->hwnd;
                m->message = WM_NULL;
                m->wParam = 0;
                m->lParam = 0;
                ExecuteDeferredCaretSample(probeHwnd, g_probeCaretMsg, false, true, probeToken);
                return CallNextHookEx(NULL, nCode, wParam, lParam);
            }

            // 优先在 DispatchMessage 执行完毕后的下一次顶层消息泵边界完成安全采样
            if (g_pendingPostInputSample)
            {
                g_pendingPostInputSample = false;
                HWND sampleHwnd = (g_pendingPostInputHwnd != NULL && IsWindow(g_pendingPostInputHwnd))
                    ? g_pendingPostInputHwnd
                    : m->hwnd;
                ExecuteDeferredCaretSample(sampleHwnd, g_pendingPostInputMsg, false, false, 0);
            }
            else if (g_postInputFollowUpArmed)
            {
                ULONGLONG elapsed = GetTickCount64() - g_pendingPostInputTick;
                if (elapsed > 260)
                {
                    g_postInputFollowUpArmed = false;
                }
                else if (elapsed >= 45)
                {
                    g_postInputFollowUpArmed = false;
                    HWND sampleHwnd = (g_pendingPostInputHwnd != NULL && IsWindow(g_pendingPostInputHwnd))
                        ? g_pendingPostInputHwnd
                        : m->hwnd;
                    ExecuteDeferredCaretSample(sampleHwnd, g_pendingPostInputMsg, true, false, 0);
                }
            }

            if (IsRelevantMessage(m->message, m->wParam) || m->message == WM_CHAR)
            {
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
