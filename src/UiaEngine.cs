using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Interop.UIAutomationClient;

namespace ComputerUseServer;

public sealed class UiaEngine : IDisposable
{
    public const int DefaultObservationTtlSeconds = 60;
    internal const int DefaultMaxElements = 150;

    private readonly CUIAutomation8 _uia;
    private int _disposed;

    // UIA Error HResults
    private const int UIA_E_ELEMENTNOTENABLED = unchecked((int)0x80040200);
    private const int UIA_E_ELEMENTNOTAVAILABLE = unchecked((int)0x80040201);
    private const int UIA_E_TIMEOUT = unchecked((int)0x80040205);
    private const int RPC_E_DISCONNECTED = unchecked((int)0x80010108);
    private const int RPC_E_CALL_REJECTED = unchecked((int)0x80010001);

    // UIA Property IDs
    private const int UIA_RuntimeIdPropertyId = 30000;
    private const int UIA_BoundingRectanglePropertyId = 30001;
    private const int UIA_ControlTypePropertyId = 30003;
    private const int UIA_LocalizedControlTypePropertyId = 30004;
    private const int UIA_NamePropertyId = 30005;
    private const int UIA_HasKeyboardFocusPropertyId = 30008;
    private const int UIA_IsKeyboardFocusablePropertyId = 30009;
    private const int UIA_IsEnabledPropertyId = 30010;
    private const int UIA_AutomationIdPropertyId = 30011;
    private const int UIA_ClassNamePropertyId = 30012;
    private const int UIA_HelpTextPropertyId = 30013;
    private const int UIA_IsPasswordPropertyId = 30019;
    private const int UIA_IsOffscreenPropertyId = 30022;
    private const int UIA_AriaRolePropertyId = 30101;
    private const int UIA_LiveSettingPropertyId = 30135;
    private const int UIA_HeadingLevelPropertyId = 30173;
    private const int UIA_IsDialogPropertyId = 30174;

    // Pattern Availability Property IDs
    private const int UIA_IsExpandCollapsePatternAvailablePropertyId = 30028;
    private const int UIA_IsInvokePatternAvailablePropertyId = 30031;
    private const int UIA_IsRangeValuePatternAvailablePropertyId = 30033;
    private const int UIA_IsSelectionItemPatternAvailablePropertyId = 30036;
    private const int UIA_IsScrollPatternAvailablePropertyId = 30037;
    private const int UIA_IsScrollItemPatternAvailablePropertyId = 30038;
    private const int UIA_IsTextPatternAvailablePropertyId = 30040;
    private const int UIA_IsTogglePatternAvailablePropertyId = 30041;
    private const int UIA_IsValuePatternAvailablePropertyId = 30043;
    private const int UIA_IsWindowPatternAvailablePropertyId = 30044;

    // Pattern Value Property IDs
    private const int UIA_ValueValuePropertyId = 30045;
    private const int UIA_ValueIsReadOnlyPropertyId = 30046;
    private const int UIA_RangeValueValuePropertyId = 30047;
    private const int UIA_RangeValueIsReadOnlyPropertyId = 30048;
    private const int UIA_RangeValueMinimumPropertyId = 30049;
    private const int UIA_RangeValueMaximumPropertyId = 30050;
    private const int UIA_ExpandCollapseStatePropertyId = 30070;
    private const int UIA_SelectionItemIsSelectedPropertyId = 30079;
    private const int UIA_ToggleToggleStatePropertyId = 30086;

    // Pattern IDs
    private const int UIA_InvokePatternId = 10000;
    private const int UIA_ValuePatternId = 10002;
    private const int UIA_RangeValuePatternId = 10003;
    private const int UIA_ScrollPatternId = 10004;
    private const int UIA_ExpandCollapsePatternId = 10005;
    private const int UIA_WindowPatternId = 10009;
    private const int UIA_SelectionItemPatternId = 10010;
    private const int UIA_TextPatternId = 10014;
    private const int UIA_TogglePatternId = 10015;
    private const int UIA_ScrollItemPatternId = 10017;

    // Control Type IDs
    private static readonly Dictionary<int, string> ControlTypeNames = new()
    {
        [50000] = "Button",
        [50001] = "Calendar",
        [50002] = "CheckBox",
        [50003] = "ComboBox",
        [50004] = "Edit",
        [50005] = "Hyperlink",
        [50006] = "Image",
        [50007] = "ListItem",
        [50008] = "List",
        [50009] = "Menu",
        [50010] = "MenuBar",
        [50011] = "MenuItem",
        [50012] = "ProgressBar",
        [50013] = "RadioButton",
        [50014] = "ScrollBar",
        [50015] = "Slider",
        [50016] = "Spinner",
        [50017] = "StatusBar",
        [50018] = "Tab",
        [50019] = "TabItem",
        [50020] = "Text",
        [50021] = "ToolBar",
        [50022] = "ToolTip",
        [50023] = "Tree",
        [50024] = "TreeItem",
        [50025] = "Custom",
        [50026] = "Group",
        [50027] = "Thumb",
        [50028] = "DataGrid",
        [50029] = "DataItem",
        [50030] = "Document",
        [50031] = "SplitButton",
        [50032] = "Window",
        [50033] = "Pane",
        [50034] = "Header",
        [50035] = "HeaderItem",
        [50036] = "Table",
        [50037] = "TitleBar",
        [50038] = "Separator",
        [50039] = "SemanticZoom",
        [50040] = "AppBar"
    };

    private static readonly HashSet<int> AlwaysInteractiveTypes = new()
    {
        50000, 50002, 50003, 50004, 50005, 50007, 50011, 50013, 50015, 50016,
        50019, 50024, 50029, 50030, 50031, 50035
    };

    private static readonly HashSet<int> ContainerTypes = new()
    {
        50008, 50009, 50010, 50017, 50018, 50021, 50023, 50025, 50026,
        50028, 50032, 50033, 50034, 50036, 50037, 50040
    };

    public UiaEngine()
    {
        _uia = new CUIAutomation8();
        try
        {
            _uia.ConnectionTimeout = 2000;
            _uia.TransactionTimeout = 2500;
        }
        catch { }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            ReleaseComSafe(_uia);
        }
    }

    private static void ReleaseComSafe(object? comObj)
    {
        if (comObj == null) return;
        try
        {
            if (Marshal.IsComObject(comObj))
                Marshal.ReleaseComObject(comObj);
        }
        catch { }
    }

    public bool ProbeAvailability()
    {
        IUIAutomationElement? root = null;
        try
        {
            root = _uia.GetRootElement();
            return root != null;
        }
        catch
        {
            return false;
        }
        finally
        {
            ReleaseComSafe(root);
        }
    }

    private IUIAutomationCacheRequest CreateElementCacheRequest()
    {
        var req = _uia.CreateCacheRequest();
        // Element-only scope! Never bulk-marshal TreeScope_Children (hangs 10k-row grids before cap runs).
        req.TreeScope = TreeScope.TreeScope_Element;
        req.TreeFilter = _uia.ControlViewCondition;
        req.AutomationElementMode = AutomationElementMode.AutomationElementMode_Full;

        int[] props =
        {
            UIA_ControlTypePropertyId,
            UIA_LocalizedControlTypePropertyId,
            UIA_NamePropertyId,
            UIA_BoundingRectanglePropertyId,
            UIA_AutomationIdPropertyId,
            UIA_ClassNamePropertyId,
            UIA_IsKeyboardFocusablePropertyId,
            UIA_HasKeyboardFocusPropertyId,
            UIA_IsEnabledPropertyId,
            UIA_IsPasswordPropertyId,
            UIA_IsOffscreenPropertyId,
            UIA_HelpTextPropertyId,
            UIA_AriaRolePropertyId,
            UIA_RuntimeIdPropertyId,
            UIA_LiveSettingPropertyId,
            UIA_HeadingLevelPropertyId,
            UIA_IsDialogPropertyId,
            UIA_IsInvokePatternAvailablePropertyId,
            UIA_IsValuePatternAvailablePropertyId,
            UIA_IsTogglePatternAvailablePropertyId,
            UIA_IsSelectionItemPatternAvailablePropertyId,
            UIA_IsExpandCollapsePatternAvailablePropertyId,
            UIA_IsScrollPatternAvailablePropertyId,
            UIA_IsScrollItemPatternAvailablePropertyId,
            UIA_IsRangeValuePatternAvailablePropertyId,
            UIA_IsTextPatternAvailablePropertyId,
            UIA_IsWindowPatternAvailablePropertyId,
            UIA_ValueValuePropertyId,
            UIA_ValueIsReadOnlyPropertyId,
            UIA_ToggleToggleStatePropertyId,
            UIA_SelectionItemIsSelectedPropertyId,
            UIA_ExpandCollapseStatePropertyId,
            UIA_RangeValueValuePropertyId,
            UIA_RangeValueIsReadOnlyPropertyId,
            UIA_RangeValueMinimumPropertyId,
            UIA_RangeValueMaximumPropertyId
        };
        foreach (int p in props) req.AddProperty(p);
        return req;
    }

    public (AccessibilityInfo Info, Dictionary<int, CachedElement> Elements) CaptureWindowAccessibility(
        WindowInfo window,
        int maxElements = DefaultMaxElements,
        int maxDepth = 16,
        int timeoutMs = 2500,
        CancellationToken ct = default,
        bool includeBounds = false)
    {
        ct.ThrowIfCancellationRequested();
        var elements = new Dictionary<int, CachedElement>();
        var treeSb = new StringBuilder(4096);
        var selectedElements = new List<string>();
        string? focusedLine = null;
        int? focusedIdx = null;
        string? selectedText = null;
        string? documentText = null;
        bool truncated = false;
        int nextIndex = 0;
        DateTime capturedAtUtc = DateTime.UtcNow;

        var sw = Stopwatch.StartNew();
        IUIAutomationCacheRequest? cacheReq = null;
        IUIAutomationTreeWalker? walker = null;
        IUIAutomationElement? root = null;
        bool rootKept = false;
        IUIAutomationElement? docCandidate = null;
        bool docCandidateInElements = false;
        IntPtr targetHwnd = new(window.Id);

        try
        {
            cacheReq = CreateElementCacheRequest();
            walker = _uia.ControlViewWalker;
            root = _uia.ElementFromHandleBuildCache(targetHwnd, cacheReq);
            if (root == null)
            {
                return (new AccessibilityInfo { Tree = "(Window exposed no UI Automation root)" }, elements);
            }

            // Returns true if 'el' was retained in `elements` or `docCandidate` and must NOT be released by caller.
            bool Walk(IUIAutomationElement el, int depth, int indent)
            {
                ct.ThrowIfCancellationRequested();
                if (nextIndex >= maxElements || sw.ElapsedMilliseconds > timeoutMs)
                {
                    truncated = true;
                    return false;
                }
                if (depth > maxDepth) return false;

                int ctrlType = GetCachedInt(el, UIA_ControlTypePropertyId, 50025);
                bool isOffscreen = GetCachedBool(el, UIA_IsOffscreenPropertyId, false);
                bool isPassword = GetCachedBool(el, UIA_IsPasswordPropertyId, false);
                bool isDialog = GetCachedBool(el, UIA_IsDialogPropertyId, false);
                int liveSetting = GetCachedInt(el, UIA_LiveSettingPropertyId, 0);
                int headingLevel = GetCachedInt(el, UIA_HeadingLevelPropertyId, 80050);

                var rect = GetCachedRect(el);
                bool hasScrollItem = GetCachedBool(el, UIA_IsScrollItemPatternAvailablePropertyId, false);
                bool hasInvoke = GetCachedBool(el, UIA_IsInvokePatternAvailablePropertyId, false);
                bool hasValue = GetCachedBool(el, UIA_IsValuePatternAvailablePropertyId, false);
                bool hasToggle = GetCachedBool(el, UIA_IsTogglePatternAvailablePropertyId, false);
                bool hasSelect = GetCachedBool(el, UIA_IsSelectionItemPatternAvailablePropertyId, false);
                bool hasExpand = GetCachedBool(el, UIA_IsExpandCollapsePatternAvailablePropertyId, false);
                bool hasScroll = GetCachedBool(el, UIA_IsScrollPatternAvailablePropertyId, false);
                bool hasRange = GetCachedBool(el, UIA_IsRangeValuePatternAvailablePropertyId, false);
                bool hasText = GetCachedBool(el, UIA_IsTextPatternAvailablePropertyId, false);

                string name = SanitizeText(GetCachedString(el, UIA_NamePropertyId), 140);
                string autoId = SanitizeText(GetCachedString(el, UIA_AutomationIdPropertyId), 60);
                string className = SanitizeText(GetCachedString(el, UIA_ClassNamePropertyId), 50);
                string ariaRole = SanitizeText(GetCachedString(el, UIA_AriaRolePropertyId), 30);
                string localizedType = SanitizeText(GetCachedString(el, UIA_LocalizedControlTypePropertyId), 40);
                string helpText = SanitizeText(GetCachedString(el, UIA_HelpTextPropertyId), 120);
                bool isEnabled = GetCachedBool(el, UIA_IsEnabledPropertyId, true);
                bool isFocusable = GetCachedBool(el, UIA_IsKeyboardFocusablePropertyId, false);
                bool hasFocus = GetCachedBool(el, UIA_HasKeyboardFocusPropertyId, false);

                bool isAlertOrDialog =
                    isDialog ||
                    liveSetting > 0 ||
                    ariaRole.Equals("alert", StringComparison.OrdinalIgnoreCase) ||
                    ariaRole.Equals("alertdialog", StringComparison.OrdinalIgnoreCase) ||
                    ariaRole.Equals("dialog", StringComparison.OrdinalIgnoreCase) ||
                    ariaRole.Equals("status", StringComparison.OrdinalIgnoreCase) ||
                    ariaRole.Equals("log", StringComparison.OrdinalIgnoreCase) ||
                    localizedType.Contains("alert", StringComparison.OrdinalIgnoreCase) ||
                    localizedType.Contains("dialog", StringComparison.OrdinalIgnoreCase);

                // Never extract password field values (Issue #2)
                string valueStr = (hasValue && !isPassword)
                    ? SanitizeText(GetCachedString(el, UIA_ValueValuePropertyId), 120)
                    : "";
                bool isReadOnly = hasValue && GetCachedBool(el, UIA_ValueIsReadOnlyPropertyId, false);
                bool rangeReadOnly = hasRange && GetCachedBool(el, UIA_RangeValueIsReadOnlyPropertyId, false);
                bool isSelected = hasSelect && GetCachedBool(el, UIA_SelectionItemIsSelectedPropertyId, false);
                int toggleState = hasToggle ? GetCachedInt(el, UIA_ToggleToggleStatePropertyId, -1) : -1;
                int expandState = hasExpand ? GetCachedInt(el, UIA_ExpandCollapseStatePropertyId, -1) : -1;

                string? rangeStr = null;
                if (hasRange && !isPassword && TryGetCachedDouble(el, UIA_RangeValueValuePropertyId, out double rv))
                {
                    bool hasMin = TryGetCachedDouble(el, UIA_RangeValueMinimumPropertyId, out double rMin);
                    bool hasMax = TryGetCachedDouble(el, UIA_RangeValueMaximumPropertyId, out double rMax);
                    rangeStr = hasMin && hasMax
                        ? $"{FormatCompactDouble(rv)} ({FormatCompactDouble(rMin)}..{FormatCompactDouble(rMax)})"
                        : FormatCompactDouble(rv);
                }

                var actions = new List<string>();
                if (hasInvoke) actions.Add("Invoke");
                if (hasValue && !isReadOnly) actions.Add("SetValue");
                if (hasToggle) actions.Add("Toggle");
                if (hasSelect) actions.Add("Select");
                if (hasExpand && expandState != 3) // 3 = ExpandCollapseState_LeafNode
                {
                    if (expandState == 1) actions.Add("Collapse");
                    else actions.Add("Expand");
                }
                if (hasScroll) actions.Add("Scroll");
                if (hasScrollItem && isOffscreen) actions.Add("ScrollIntoView");
                if (hasRange && !rangeReadOnly)
                {
                    actions.Add("Increment");
                    actions.Add("Decrement");
                }
                if (isFocusable && actions.Count == 0 && AlwaysInteractiveTypes.Contains(ctrlType))
                    actions.Add("Focus");

                bool isInteractive = AlwaysInteractiveTypes.Contains(ctrlType) ||
                                     actions.Count > 0 ||
                                     hasFocus ||
                                     (isFocusable && !ContainerTypes.Contains(ctrlType));

                // Keep offscreen actionable/focusable/scrollable/alert elements visible (marked [offscreen]),
                // while skipping zero-rect non-container offscreen static clutter.
                if (isOffscreen && depth > 0)
                {
                    bool keepOffscreen = hasScrollItem || isInteractive || hasFocus || isAlertOrDialog;
                    bool traverseOffscreenContainer = ContainerTypes.Contains(ctrlType) && (depth <= 4 || hasScroll);
                    if (!keepOffscreen && !traverseOffscreenContainer)
                        return false;
                }

                if (depth > 0 && rect.Width <= 0 && rect.Height <= 0 &&
                    !ContainerTypes.Contains(ctrlType) && !hasScrollItem && !hasFocus && !isAlertOrDialog && !isPassword)
                {
                    return false;
                }

                bool isMeaningfulText = ctrlType == 50020 && !string.IsNullOrEmpty(name) && (!isOffscreen || isAlertOrDialog);
                bool isNamedImage = ctrlType == 50006 && !string.IsNullOrEmpty(name) && !isOffscreen;
                bool isProgressBar = ctrlType == 50012 && (!string.IsNullOrEmpty(name) || !string.IsNullOrEmpty(rangeStr) || !string.IsNullOrEmpty(valueStr));
                bool isToolTipOrStatus = (ctrlType is 50022 or 50017 or 50001) && !string.IsNullOrEmpty(name);
                bool isHeading = headingLevel is >= 80051 and <= 80056 && !string.IsNullOrEmpty(name) && !isOffscreen;
                bool isNamedLandmark = (depth == 0) ||
                    (ContainerTypes.Contains(ctrlType) && !string.IsNullOrEmpty(name) &&
                     ctrlType is 50008 or 50009 or 50010 or 50018 or 50021 or 50023 or 50028 or 50032);

                bool emitNode = depth == 0 || isInteractive || isMeaningfulText || isNamedLandmark ||
                                isAlertOrDialog || isNamedImage || isProgressBar || isToolTipOrStatus || isHeading;

                bool retained = false;
                int childIndent = indent;
                if (emitNode)
                {
                    int idx = nextIndex++;
                    string typeName = ControlTypeNames.TryGetValue(ctrlType, out var tn) ? tn : $"Control({ctrlType})";
                    int relX = rect.Left - window.X;
                    int relY = rect.Top - window.Y;

                    var cached = new CachedElement
                    {
                        Index = idx,
                        ControlTypeId = ctrlType,
                        ControlType = typeName,
                        Name = name,
                        AutomationId = autoId,
                        ClassName = className,
                        AriaRole = ariaRole,
                        ScreenX = rect.Left,
                        ScreenY = rect.Top,
                        ScreenWidth = rect.Width,
                        ScreenHeight = rect.Height,
                        RelX = relX,
                        RelY = relY,
                        RelWidth = rect.Width,
                        RelHeight = rect.Height,
                        IsEnabled = isEnabled,
                        HasFocus = hasFocus,
                        IsPassword = isPassword,
                        IsFocusable = isFocusable,
                        HelpText = string.IsNullOrEmpty(helpText) ? null : helpText,
                        RangeValue = rangeStr,
                        IsOffscreen = isOffscreen,
                        IsReadOnly = isReadOnly || rangeReadOnly,
                        LocalizedControlType = string.IsNullOrEmpty(localizedType) ? null : localizedType,
                        LiveSetting = liveSetting,
                        IsDialog = isDialog,
                        Actions = actions,
                        Element = el,
                        RuntimeId = TryGetCachedRuntimeId(el),
                        CapturedAtUtc = capturedAtUtc
                    };
                    elements[idx] = cached;
                    retained = true;

                    string line = FormatElementLine(cached, valueStr, isSelected, toggleState, expandState, headingLevel, includeBounds);
                    if (indent > 0) treeSb.Append('\t', indent);
                    treeSb.AppendLine(line);

                    if (hasFocus)
                    {
                        focusedLine = line;
                        focusedIdx = idx;
                    }
                    if (isSelected)
                    {
                        selectedElements.Add(line);
                    }
                    if (!isPassword && docCandidate == null && (ctrlType == 50030 || (ctrlType == 50004 && hasText)))
                    {
                        docCandidate = el;
                        docCandidateInElements = true;
                    }

                    childIndent = indent + 1;
                }

                // Skip recursing into pure leaf controls
                if (depth > 0 && ctrlType is 50006 or 50012 or 50020 or 50022 or 50027 or 50038)
                    return retained;

                if (depth >= maxDepth)
                    return retained;

                // Incremental bounded traversal via ControlViewWalker (scales with maxElements).
                IUIAutomationElement? child = null;
                try { child = walker.GetFirstChildElementBuildCache(el, cacheReq); } catch { }

                int childCap = Math.Clamp(maxElements, 80, 1000);
                int seen = 0;
                while (child != null)
                {
                    if (ct.IsCancellationRequested)
                    {
                        ReleaseComSafe(child);
                        ct.ThrowIfCancellationRequested();
                    }
                    if (nextIndex >= maxElements || sw.ElapsedMilliseconds > timeoutMs)
                    {
                        ReleaseComSafe(child);
                        truncated = true;
                        break;
                    }
                    if (seen >= childCap)
                    {
                        ReleaseComSafe(child);
                        truncated = true;
                        break;
                    }
                    seen++;

                    IUIAutomationElement? next = null;
                    try { next = walker.GetNextSiblingElementBuildCache(child, cacheReq); } catch { }

                    bool kept = false;
                    try
                    {
                        kept = Walk(child, depth + 1, childIndent);
                    }
                    catch (OperationCanceledException)
                    {
                        if (!kept) ReleaseComSafe(child);
                        ReleaseComSafe(next);
                        throw;
                    }
                    catch
                    {
                        // Skip faulted subtree while preserving sibling walk
                    }

                    if (!kept)
                        ReleaseComSafe(child);

                    child = next;
                }

                return retained;
            }

            rootKept = Walk(root, 0, 0);
            if (!rootKept)
            {
                ReleaseComSafe(root);
                root = null;
            }

            // Respect remaining timeout budget & isolate focus strictly to this target window HWND (not PID!).
            if (!ct.IsCancellationRequested && sw.ElapsedMilliseconds < timeoutMs)
            {
                IUIAutomationElement? liveFocused = null;
                try
                {
                    liveFocused = _uia.GetFocusedElement();
                    if (liveFocused != null && BelongsToWindow(liveFocused, targetHwnd, walker))
                    {
                        bool focIsPassword = IsElementPassword(liveFocused);
                        if (focusedLine == null)
                        {
                            int focTypeId = 50025;
                            try { focTypeId = liveFocused.CurrentControlType; } catch { }
                            string fType = ControlTypeNames.TryGetValue(focTypeId, out var tn) ? tn : "Element";
                            string fName = "";
                            try { fName = SanitizeText(liveFocused.CurrentName, 140); } catch { }
                            focusedLine = focIsPassword
                                ? $"{fType} \"{fName}\" [focused, password]"
                                : $"{fType} \"{fName}\" [focused]";
                        }

                        if (!focIsPassword && sw.ElapsedMilliseconds < timeoutMs)
                        {
                            ExtractTextInfo(liveFocused, ref selectedText, ref documentText);
                        }
                    }
                }
                catch { }
                finally
                {
                    ReleaseComSafe(liveFocused);
                }
            }

            if (!ct.IsCancellationRequested &&
                sw.ElapsedMilliseconds < timeoutMs &&
                string.IsNullOrEmpty(documentText) &&
                docCandidate != null)
            {
                ExtractTextInfo(docCandidate, ref selectedText, ref documentText);
            }
        }
        catch (OperationCanceledException)
        {
            // Release all accumulated element RCWs on cancellation so nothing leaks.
            foreach (var ce in elements.Values)
            {
                ReleaseComSafe(ce.Element);
                ce.Element = null;
            }
            elements.Clear();
            throw;
        }
        catch (Exception ex)
        {
            if (treeSb.Length == 0)
                treeSb.Append($"(UI Automation error: {ex.Message})");
        }
        finally
        {
            if (root != null && !rootKept)
                ReleaseComSafe(root);
            if (docCandidate != null && !docCandidateInElements)
                ReleaseComSafe(docCandidate);
            ReleaseComSafe(walker);
            ReleaseComSafe(cacheReq);
        }

        var info = new AccessibilityInfo
        {
            Tree = treeSb.ToString().TrimEnd(),
            ElementCount = elements.Count,
            Truncated = truncated,
            FocusedElement = focusedLine,
            FocusedElementIndex = focusedIdx,
            SelectedElements = selectedElements.Count > 0 ? selectedElements : null,
            SelectedText = string.IsNullOrEmpty(selectedText) ? null : selectedText,
            DocumentText = string.IsNullOrEmpty(documentText) ? null : documentText
        };
        return (info, elements);
    }

    private static bool BelongsToWindow(IUIAutomationElement el, IntPtr targetHwnd, IUIAutomationTreeWalker walker)
    {
        if (targetHwnd == IntPtr.Zero) return false;

        static bool MatchesHwnd(IntPtr candidateHwnd, IntPtr target)
        {
            if (candidateHwnd == IntPtr.Zero) return false;
            if (candidateHwnd == target) return true;
            IntPtr root = NativeMethods.GetAncestor(candidateHwnd, NativeMethods.GA_ROOT);
            if (root == target) return true;
            IntPtr rootOwner = NativeMethods.GetAncestor(candidateHwnd, NativeMethods.GA_ROOTOWNER);
            if (rootOwner == target) return true;
            return false;
        }

        // Fast check: element's own NativeWindowHandle
        try
        {
            IntPtr ownHwnd = el.CurrentNativeWindowHandle;
            if (ownHwnd != IntPtr.Zero)
                return MatchesHwnd(ownHwnd, targetHwnd);
        }
        catch { }

        // Windowless controls (Chromium/Electron/XAML/DirectUI): walk parent chain until finding an HWND
        IUIAutomationElement? current = null;
        try
        {
            current = walker.GetParentElement(el);
            for (int hop = 0; hop < 32 && current != null; hop++)
            {
                IntPtr parentHwnd = IntPtr.Zero;
                try { parentHwnd = current.CurrentNativeWindowHandle; } catch { }
                if (parentHwnd != IntPtr.Zero)
                {
                    // Stop at desktop window if we reached the top without matching targetHwnd
                    return MatchesHwnd(parentHwnd, targetHwnd);
                }

                IUIAutomationElement? nextParent = null;
                try { nextParent = walker.GetParentElement(current); } catch { }
                ReleaseComSafe(current);
                current = nextParent;
            }
        }
        catch { }
        finally
        {
            ReleaseComSafe(current);
        }

        return false;
    }

    private static bool IsElementPassword(IUIAutomationElement el)
    {
        try
        {
            if (el.CurrentIsPassword != 0)
                return true;
        }
        catch { }

        try
        {
            object? prop = el.GetCurrentPropertyValue(UIA_IsPasswordPropertyId);
            if (prop is bool b && b)
                return true;
        }
        catch { }

        return false;
    }

    private static void ExtractTextInfo(IUIAutomationElement el, ref string? selectedText, ref string? documentText)
    {
        // Strict password protection: never read TextPattern or ValuePattern from password controls.
        if (IsElementPassword(el))
            return;

        object? patObj = null;
        try
        {
            patObj = el.GetCurrentPattern(UIA_TextPatternId);
            if (patObj is IUIAutomationTextPattern textPat)
            {
                if (string.IsNullOrEmpty(selectedText))
                {
                    IUIAutomationTextRangeArray? sel = null;
                    try
                    {
                        sel = textPat.GetSelection();
                        if (sel != null && sel.Length > 0)
                        {
                            var sb = new StringBuilder();
                            int count = Math.Min(sel.Length, 5);
                            for (int i = 0; i < count; i++)
                            {
                                IUIAutomationTextRange? item = null;
                                try
                                {
                                    item = sel.GetElement(i);
                                    string part = item?.GetText(2000) ?? "";
                                    if (!string.IsNullOrEmpty(part))
                                    {
                                        if (sb.Length > 0) sb.Append('\n');
                                        sb.Append(part);
                                    }
                                }
                                finally
                                {
                                    ReleaseComSafe(item);
                                }
                            }
                            if (sb.Length > 0) selectedText = sb.ToString();
                        }
                    }
                    finally
                    {
                        ReleaseComSafe(sel);
                    }
                }

                if (string.IsNullOrEmpty(documentText))
                {
                    IUIAutomationTextRange? range = null;
                    try
                    {
                        range = textPat.DocumentRange;
                        if (range != null)
                        {
                            string doc = range.GetText(4000);
                            if (!string.IsNullOrEmpty(doc))
                                documentText = doc;
                        }
                    }
                    finally
                    {
                        ReleaseComSafe(range);
                    }
                }
                return;
            }
        }
        catch { }
        finally
        {
            ReleaseComSafe(patObj);
        }

        if (string.IsNullOrEmpty(documentText))
        {
            object? valObj = null;
            try
            {
                valObj = el.GetCurrentPattern(UIA_ValuePatternId);
                if (valObj is IUIAutomationValuePattern valPat)
                {
                    string v = valPat.CurrentValue;
                    if (!string.IsNullOrEmpty(v))
                        documentText = v.Length > 4000 ? v[..4000] : v;
                }
            }
            catch { }
            finally
            {
                ReleaseComSafe(valObj);
            }
        }
    }

    // --- Live Element Validation & Stale element_index Protection (#5) ---

    internal static bool RuntimeIdsEqual(int[]? a, int[]? b)
    {
        if (a == null || b == null) return false;
        if (a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; i++)
        {
            if (a[i] != b[i]) return false;
        }
        return true;
    }

    private static int[]? TryGetCurrentRuntimeId(IUIAutomationElement el, out int hresult)
    {
        hresult = 0;
        try
        {
            var raw = el.GetRuntimeId();
            if (raw is int[] ints)
                return ints;
            if (raw != null)
            {
                var result = new int[raw.Length];
                for (int i = 0; i < raw.Length; i++)
                    result[i] = Convert.ToInt32(raw.GetValue(i), CultureInfo.InvariantCulture);
                return result;
            }
            return null;
        }
        catch (COMException ex)
        {
            hresult = ex.HResult;
            return null;
        }
    }

    public void ValidateLiveElement(CachedElement cached, bool requireEnabled = true, TimeSpan? maxAge = null)
    {
        if (cached == null)
            throw new ArgumentNullException(nameof(cached));

        string desc = $"[{cached.Index}] ({cached.ControlType} \"{cached.Name}\")";

        TimeSpan ttl = maxAge ?? TimeSpan.FromSeconds(DefaultObservationTtlSeconds);
        if (cached.CapturedAtUtc != default && ttl > TimeSpan.Zero)
        {
            TimeSpan age = DateTime.UtcNow - cached.CapturedAtUtc;
            if (age > ttl)
            {
                throw new InvalidOperationException(
                    $"Stale element_index {desc}: cached observation is {(int)age.TotalSeconds}s old (TTL {(int)ttl.TotalSeconds}s). " +
                    "Call computer_get_window_state to refresh element indices before acting.");
            }
        }

        if (cached.Element == null)
        {
            throw new InvalidOperationException(
                $"Stale element_index {desc}: UIA element reference is no longer available. " +
                "Call computer_get_window_state to refresh element indices.");
        }

        var el = cached.Element;

        // Verify live RuntimeId (proves element is still attached and not recycled)
        int[]? liveRuntimeId = TryGetCurrentRuntimeId(el, out int rtHr);
        if (rtHr != 0)
        {
            throw new InvalidOperationException(
                $"Stale element_index {desc}: UI element is no longer available in the live tree (HRESULT=0x{rtHr:X8}). " +
                "Call computer_get_window_state to refresh element indices.");
        }

        if (cached.RuntimeId != null && cached.RuntimeId.Length > 0)
        {
            if (liveRuntimeId == null || !RuntimeIdsEqual(cached.RuntimeId, liveRuntimeId))
            {
                throw new InvalidOperationException(
                    $"Stale element_index {desc}: live UI element RuntimeId no longer matches cached element (UI changed or control was replaced). " +
                    "Call computer_get_window_state to refresh element indices.");
            }
        }

        // Verify live ControlType and IsEnabled
        int liveControlType;
        int liveIsEnabled;
        try
        {
            liveControlType = el.CurrentControlType;
            liveIsEnabled = el.CurrentIsEnabled;
        }
        catch (COMException ex)
        {
            throw new InvalidOperationException(
                $"Stale element_index {desc}: failed to query live UIA properties (HRESULT=0x{ex.HResult:X8}). " +
                "Call computer_get_window_state to refresh element indices.", ex);
        }

        if (cached.ControlTypeId != 0 && liveControlType != cached.ControlTypeId)
        {
            throw new InvalidOperationException(
                $"Stale element_index {desc}: live control type changed ({cached.ControlTypeId} -> {liveControlType}). " +
                "Call computer_get_window_state to refresh element indices.");
        }

        if (requireEnabled && liveIsEnabled == 0)
        {
            throw new InvalidOperationException(
                $"Element {desc} is currently disabled and cannot be activated. " +
                "Call computer_get_window_state to inspect current UI state.");
        }
    }

    public bool IsEditableControl(CachedElement cached)
    {
        if (cached == null) return false;
        if (cached.IsReadOnly) return false;
        // Edit (50004), Document (50030), ComboBox (50003), Spinner (50016)
        if (cached.ControlTypeId is 50004 or 50030 or 50003 or 50016)
            return true;
        if (cached.Actions.Contains("SetValue"))
            return true;
        return false;
    }

    public bool IsElementFocused(CachedElement cached)
    {
        if (cached?.Element == null) return false;
        IUIAutomationElement? liveFocused = null;
        try
        {
            liveFocused = _uia.GetFocusedElement();
            if (liveFocused == null) return false;

            int[]? focRt = TryGetCurrentRuntimeId(liveFocused, out int hr);
            if (hr != 0 || focRt == null) return false;

            if (cached.RuntimeId != null && cached.RuntimeId.Length > 0)
                return RuntimeIdsEqual(cached.RuntimeId, focRt);

            int[]? elemRt = TryGetCurrentRuntimeId(cached.Element, out int hr2);
            return hr2 == 0 && RuntimeIdsEqual(elemRt, focRt);
        }
        catch
        {
            return false;
        }
        finally
        {
            ReleaseComSafe(liveFocused);
        }
    }

    public bool TryFocusElementAndVerify(CachedElement cached, out string? error, TimeSpan? maxAge = null)
    {
        error = null;
        try
        {
            ValidateLiveElement(cached, requireEnabled: true, maxAge: maxAge);
            cached.Element!.SetFocus();
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }

        // Wait briefly for focus to settle and verify live UIA focus actually landed on this element
        for (int i = 0; i < 6; i++)
        {
            if (IsElementFocused(cached))
                return true;
            Thread.Sleep(20);
        }

        error = $"SetFocus did not move keyboard focus to element [{cached.Index}] ({cached.ControlType} \"{cached.Name}\").";
        return false;
    }

    public (int ScreenX, int ScreenY) GetElementClickPoint(CachedElement cached, TimeSpan? maxAge = null)
    {
        // Strict live verification: NEVER swallow COMException and fall back to stale historical coords!
        ValidateLiveElement(cached, requireEnabled: true, maxAge: maxAge);

        var el = cached.Element!;
        string desc = $"[{cached.Index}] ({cached.ControlType} \"{cached.Name}\")";

        try
        {
            int got = el.GetClickablePoint(out tagPOINT pt);
            if (got != 0 && (pt.x != 0 || pt.y != 0))
                return (pt.x, pt.y);
        }
        catch (COMException ex) when (IsStaleComError(ex.HResult))
        {
            throw new InvalidOperationException(
                $"Stale element_index {desc}: UIA GetClickablePoint failed (HRESULT=0x{ex.HResult:X8}). " +
                "Call computer_get_window_state to refresh element indices.", ex);
        }
        catch (COMException)
        {
            // Some controls do not implement GetClickablePoint directly; continue to live CurrentBoundingRectangle.
        }

        tagRECT r;
        int isOffscreen = 0;
        try
        {
            r = el.CurrentBoundingRectangle;
            try { isOffscreen = el.CurrentIsOffscreen; } catch { }
        }
        catch (COMException ex)
        {
            throw new InvalidOperationException(
                $"Stale element_index {desc}: failed to read live bounding rectangle (HRESULT=0x{ex.HResult:X8}). " +
                "Call computer_get_window_state to refresh element indices.", ex);
        }

        int w = r.right - r.left;
        int h = r.bottom - r.top;
        if (isOffscreen != 0)
        {
            throw new InvalidOperationException(
                $"Element {desc} is currently offscreen and cannot be physically clicked. " +
                "Call computer_secondary_action('ScrollIntoView') first or re-read computer_get_window_state.");
        }

        if (w > 0 && h > 0)
            return (r.left + w / 2, r.top + h / 2);

        throw new InvalidOperationException(
            $"Element {desc} has no valid live screen bounding box ({w}x{h}). " +
            "Call computer_get_window_state to refresh element indices, or use a UIA semantic action.");
    }

    public bool TrySetValue(CachedElement cached, string value, out string method, TimeSpan? maxAge = null)
    {
        method = "none";
        ValidateLiveElement(cached, requireEnabled: true, maxAge: maxAge);

        var el = cached.Element!;
        object? patObj = null;
        try
        {
            patObj = el.GetCurrentPattern(UIA_ValuePatternId);
            if (patObj is IUIAutomationValuePattern valPat)
            {
                if (valPat.CurrentIsReadOnly != 0)
                    throw new InvalidOperationException($"Element [{cached.Index}] is read-only.");
                valPat.SetValue(value);
                method = "uia_value_pattern";
                return true;
            }
        }
        catch (InvalidOperationException)
        {
            throw;
        }
        catch (COMException ex) when (IsStaleComError(ex.HResult))
        {
            throw new InvalidOperationException(
                $"Stale element_index [{cached.Index}] ({cached.ControlType} \"{cached.Name}\"): ValuePattern failed (HRESULT=0x{ex.HResult:X8}). " +
                "Call computer_get_window_state to refresh element indices.", ex);
        }
        catch (COMException ex) when (ex.HResult == UIA_E_ELEMENTNOTENABLED)
        {
            throw new InvalidOperationException(
                $"Element [{cached.Index}] ({cached.ControlType} \"{cached.Name}\") is disabled.", ex);
        }
        catch { }
        finally
        {
            ReleaseComSafe(patObj);
        }

        return false;
    }

    private static bool IsStaleComError(int hr) =>
        hr == UIA_E_ELEMENTNOTAVAILABLE || hr == RPC_E_DISCONNECTED;

    private static string InvokeWithModalHandling(IUIAutomationInvokePattern inv, string elementDesc)
    {
        IntPtr fgBefore = NativeMethods.GetForegroundWindow();
        var sw = Stopwatch.StartNew();

        // Run Invoke on a worker thread with a bounded timeout so buttons that open a blocking modal dialog
        // (Save As, Confirm Delete, Open File) do not hang or falsely report failure.
        var invokeTask = Task.Run(() => inv.Invoke());
        bool completedInTime;
        try
        {
            completedInTime = invokeTask.Wait(1500);
        }
        catch (AggregateException agg)
        {
            ReleaseComSafe(inv);
            var inner = agg.InnerException ?? agg;
            if (inner is COMException comEx)
            {
                if (IsStaleComError(comEx.HResult))
                {
                    throw new InvalidOperationException(
                        $"Stale element_index {elementDesc}: Invoke failed because the control is no longer available (HRESULT=0x{comEx.HResult:X8}). " +
                        "Call computer_get_window_state to refresh element indices.", comEx);
                }
                if (comEx.HResult == UIA_E_ELEMENTNOTENABLED)
                {
                    throw new InvalidOperationException($"Element {elementDesc} is disabled and cannot be invoked.", comEx);
                }
                if ((comEx.HResult == UIA_E_TIMEOUT || comEx.HResult == RPC_E_CALL_REJECTED || sw.ElapsedMilliseconds >= 1200) &&
                    NativeMethods.GetForegroundWindow() != fgBefore)
                {
                    return "invoked via InvokePattern (opened a modal dialog or changed foreground window; inspect with computer_list_windows)";
                }
            }
            throw inner;
        }

        if (completedInTime)
        {
            ReleaseComSafe(inv);
            return "invoked via InvokePattern";
        }

        // Invoke is still running (very commonly because a modal dialog message loop opened synchronously).
        // Defer RCW release and observe any eventual exception until the background call exits.
        _ = invokeTask.ContinueWith(t =>
        {
            _ = t.Exception;
            ReleaseComSafe(inv);
        }, TaskScheduler.Default);

        Thread.Sleep(150);
        IntPtr fgAfter = NativeMethods.GetForegroundWindow();
        if (fgAfter != fgBefore && fgAfter != IntPtr.Zero)
        {
            return "invoked via InvokePattern (opened a modal dialog or new foreground window; call computer_list_windows or computer_get_window_state)";
        }

        return "invoked via InvokePattern (long-running handler or modal dialog in progress; call computer_get_window_state to verify result)";
    }

    public bool TryActivateElementSemantically(CachedElement cached, out string outcome, TimeSpan? maxAge = null)
    {
        outcome = "";
        // Throws clearly on stale/disabled elements instead of swallowing errors and blaming Screen Curtain.
        ValidateLiveElement(cached, requireEnabled: true, maxAge: maxAge);

        var el = cached.Element!;
        string desc = $"[{cached.Index}] ({cached.ControlType} \"{cached.Name}\")";

        // 1. InvokePattern (with modal-dialog-safe timeout handling)
        object? invObj = null;
        bool invOwnershipTransferred = false;
        try
        {
            invObj = el.GetCurrentPattern(UIA_InvokePatternId);
            if (invObj is IUIAutomationInvokePattern inv)
            {
                invOwnershipTransferred = true;
                outcome = InvokeWithModalHandling(inv, desc);
                return true;
            }
        }
        catch (InvalidOperationException)
        {
            throw;
        }
        catch (COMException ex) when (IsStaleComError(ex.HResult))
        {
            throw new InvalidOperationException(
                $"Stale element_index {desc}: InvokePattern failed (HRESULT=0x{ex.HResult:X8}). Call computer_get_window_state to refresh.", ex);
        }
        catch (COMException ex) when (ex.HResult == UIA_E_ELEMENTNOTENABLED)
        {
            throw new InvalidOperationException($"Element {desc} is disabled.", ex);
        }
        catch { }
        finally
        {
            if (!invOwnershipTransferred)
                ReleaseComSafe(invObj);
        }

        // 2. TogglePattern
        object? togObj = null;
        try
        {
            togObj = el.GetCurrentPattern(UIA_TogglePatternId);
            if (togObj is IUIAutomationTogglePattern tog)
            {
                tog.Toggle();
                outcome = $"toggled via TogglePattern (newState={tog.CurrentToggleState})";
                return true;
            }
        }
        catch (COMException ex) when (IsStaleComError(ex.HResult))
        {
            throw new InvalidOperationException(
                $"Stale element_index {desc}: TogglePattern failed (HRESULT=0x{ex.HResult:X8}). Call computer_get_window_state to refresh.", ex);
        }
        catch (COMException ex) when (ex.HResult == UIA_E_ELEMENTNOTENABLED)
        {
            throw new InvalidOperationException($"Element {desc} is disabled.", ex);
        }
        catch { }
        finally
        {
            ReleaseComSafe(togObj);
        }

        // 3. SelectionItemPattern
        object? selObj = null;
        try
        {
            selObj = el.GetCurrentPattern(UIA_SelectionItemPatternId);
            if (selObj is IUIAutomationSelectionItemPattern sel)
            {
                sel.Select();
                outcome = "selected via SelectionItemPattern";
                return true;
            }
        }
        catch (COMException ex) when (IsStaleComError(ex.HResult))
        {
            throw new InvalidOperationException(
                $"Stale element_index {desc}: SelectionItemPattern failed (HRESULT=0x{ex.HResult:X8}). Call computer_get_window_state to refresh.", ex);
        }
        catch (COMException ex) when (ex.HResult == UIA_E_ELEMENTNOTENABLED)
        {
            throw new InvalidOperationException($"Element {desc} is disabled.", ex);
        }
        catch { }
        finally
        {
            ReleaseComSafe(selObj);
        }

        // 4. ExpandCollapsePattern (strictly skip LeafNode!)
        object? ecObj = null;
        try
        {
            ecObj = el.GetCurrentPattern(UIA_ExpandCollapsePatternId);
            if (ecObj is IUIAutomationExpandCollapsePattern ec)
            {
                var state = ec.CurrentExpandCollapseState;
                if (state == ExpandCollapseState.ExpandCollapseState_LeafNode)
                {
                    return false;
                }
                if (state == ExpandCollapseState.ExpandCollapseState_Expanded)
                {
                    ec.Collapse();
                    outcome = "collapsed via ExpandCollapsePattern";
                }
                else
                {
                    ec.Expand();
                    outcome = "expanded via ExpandCollapsePattern";
                }
                return true;
            }
        }
        catch (COMException ex) when (IsStaleComError(ex.HResult))
        {
            throw new InvalidOperationException(
                $"Stale element_index {desc}: ExpandCollapsePattern failed (HRESULT=0x{ex.HResult:X8}). Call computer_get_window_state to refresh.", ex);
        }
        catch (COMException ex) when (ex.HResult == UIA_E_ELEMENTNOTENABLED)
        {
            throw new InvalidOperationException($"Element {desc} is disabled.", ex);
        }
        catch { }
        finally
        {
            ReleaseComSafe(ecObj);
        }

        return false;
    }

    public string PerformSecondaryAction(
        CachedElement cached,
        string action,
        InputEngine input,
        bool allowMouseFallback = true,
        TimeSpan? maxAge = null)
    {
        if (string.IsNullOrWhiteSpace(action))
            throw new ArgumentException("action is required.");

        string norm = action.Trim().ToLowerInvariant().Replace("_", " ").Replace("-", " ");
        bool requireEnabled = norm is not ("scroll into view" or "scrollintoview" or "focus" or "raise");
        ValidateLiveElement(cached, requireEnabled: requireEnabled, maxAge: maxAge);

        var el = cached.Element!;
        string desc = $"[{cached.Index}] ({cached.ControlType} \"{cached.Name}\")";

        switch (norm)
        {
            case "invoke":
            case "click":
            case "press":
            {
                object? patObj = null;
                bool transferred = false;
                try
                {
                    patObj = el.GetCurrentPattern(UIA_InvokePatternId);
                    if (patObj is IUIAutomationInvokePattern inv)
                    {
                        transferred = true;
                        return InvokeWithModalHandling(inv, desc);
                    }
                }
                finally
                {
                    if (!transferred) ReleaseComSafe(patObj);
                }

                if (!allowMouseFallback)
                {
                    throw new InvalidOperationException(
                        $"Element {desc} does not support UIA InvokePattern, and physical mouse click fallback is blocked (Screen Curtain or window occlusion is active). " +
                        "Try computer_secondary_action('Focus') + keyboard (Enter/Space) instead.");
                }

                var (x, y) = GetElementClickPoint(cached, maxAge);
                input.Click(x, y, "left", 1, null);
                return $"clicked at ({x},{y})";
            }

            case "expand":
            {
                object? patObj = null;
                try
                {
                    patObj = el.GetCurrentPattern(UIA_ExpandCollapsePatternId);
                    if (patObj is IUIAutomationExpandCollapsePattern ec)
                    {
                        if (ec.CurrentExpandCollapseState == ExpandCollapseState.ExpandCollapseState_LeafNode)
                            throw new InvalidOperationException($"Element {desc} is a leaf node and cannot be expanded.");
                        ec.Expand();
                        return "expanded via ExpandCollapsePattern";
                    }
                }
                finally { ReleaseComSafe(patObj); }
                throw new InvalidOperationException($"Element {desc} does not support Expand.");
            }

            case "collapse":
            {
                object? patObj = null;
                try
                {
                    patObj = el.GetCurrentPattern(UIA_ExpandCollapsePatternId);
                    if (patObj is IUIAutomationExpandCollapsePattern ec)
                    {
                        if (ec.CurrentExpandCollapseState == ExpandCollapseState.ExpandCollapseState_LeafNode)
                            throw new InvalidOperationException($"Element {desc} is a leaf node and cannot be collapsed.");
                        ec.Collapse();
                        return "collapsed via ExpandCollapsePattern";
                    }
                }
                finally { ReleaseComSafe(patObj); }
                throw new InvalidOperationException($"Element {desc} does not support Collapse.");
            }

            case "toggle":
            {
                object? patObj = null;
                try
                {
                    patObj = el.GetCurrentPattern(UIA_TogglePatternId);
                    if (patObj is IUIAutomationTogglePattern tog)
                    {
                        tog.Toggle();
                        return $"toggled via TogglePattern (newState={tog.CurrentToggleState})";
                    }
                }
                finally { ReleaseComSafe(patObj); }
                throw new InvalidOperationException($"Element {desc} does not support Toggle.");
            }

            case "select":
            {
                object? patObj = null;
                try
                {
                    patObj = el.GetCurrentPattern(UIA_SelectionItemPatternId);
                    if (patObj is IUIAutomationSelectionItemPattern sel)
                    {
                        sel.Select();
                        return "selected via SelectionItemPattern";
                    }
                }
                finally { ReleaseComSafe(patObj); }
                throw new InvalidOperationException($"Element {desc} does not support Select.");
            }

            case "add to selection":
            case "addtoselection":
            {
                object? patObj = null;
                try
                {
                    patObj = el.GetCurrentPattern(UIA_SelectionItemPatternId);
                    if (patObj is IUIAutomationSelectionItemPattern sel)
                    {
                        sel.AddToSelection();
                        return "added to selection via SelectionItemPattern";
                    }
                }
                finally { ReleaseComSafe(patObj); }
                throw new InvalidOperationException($"Element {desc} does not support AddToSelection.");
            }

            case "remove from selection":
            case "removefromselection":
            {
                object? patObj = null;
                try
                {
                    patObj = el.GetCurrentPattern(UIA_SelectionItemPatternId);
                    if (patObj is IUIAutomationSelectionItemPattern sel)
                    {
                        sel.RemoveFromSelection();
                        return "removed from selection via SelectionItemPattern";
                    }
                }
                finally { ReleaseComSafe(patObj); }
                throw new InvalidOperationException($"Element {desc} does not support RemoveFromSelection.");
            }

            case "scroll up":
            case "scrollup":
            case "scroll down":
            case "scrolldown":
            case "scroll left":
            case "scrollleft":
            case "scroll right":
            case "scrollright":
            {
                bool isLeft = norm is "scroll left" or "scrollleft";
                bool isRight = norm is "scroll right" or "scrollright";
                bool isUp = norm is "scroll up" or "scrollup";
                bool isDown = norm is "scroll down" or "scrolldown";

                object? patObj = null;
                try
                {
                    patObj = el.GetCurrentPattern(UIA_ScrollPatternId);
                    if (patObj is IUIAutomationScrollPattern sp)
                    {
                        var hAmt = isLeft ? ScrollAmount.ScrollAmount_LargeDecrement
                            : isRight ? ScrollAmount.ScrollAmount_LargeIncrement
                            : ScrollAmount.ScrollAmount_NoAmount;
                        var vAmt = isUp ? ScrollAmount.ScrollAmount_LargeDecrement
                            : isDown ? ScrollAmount.ScrollAmount_LargeIncrement
                            : ScrollAmount.ScrollAmount_NoAmount;
                        sp.Scroll(hAmt, vAmt);
                        return $"scrolled ({norm}) via ScrollPattern";
                    }
                }
                finally { ReleaseComSafe(patObj); }

                if (!allowMouseFallback)
                {
                    throw new InvalidOperationException(
                        $"Element {desc} does not support UIA ScrollPattern, and physical mouse wheel fallback is blocked (Screen Curtain or window occlusion is active). " +
                        "Try ScrollIntoView on a child item, or Focus + PageDown/PageUp/Arrow keys.");
                }

                var (sx, sy) = GetElementClickPoint(cached, maxAge);
                int dx = isLeft ? -360 : isRight ? 360 : 0;
                int dy = isUp ? -360 : isDown ? 360 : 0;
                input.Scroll(sx, sy, dx, dy);
                return $"scrolled ({norm}) via SendInput at ({sx},{sy})";
            }

            case "scroll into view":
            case "scrollintoview":
            {
                object? patObj = null;
                try
                {
                    patObj = el.GetCurrentPattern(UIA_ScrollItemPatternId);
                    if (patObj is IUIAutomationScrollItemPattern sip)
                    {
                        sip.ScrollIntoView();
                        return "scrolled into view via ScrollItemPattern";
                    }
                }
                finally { ReleaseComSafe(patObj); }
                throw new InvalidOperationException($"Element {desc} does not support ScrollIntoView.");
            }

            case "focus":
            {
                el.SetFocus();
                return "focused via SetFocus";
            }

            case "raise":
            {
                // Semantic Raise: restore window via WindowPattern / ScrollIntoView + SetFocus. NEVER right-click!
                object? winObj = null;
                try
                {
                    winObj = el.GetCurrentPattern(UIA_WindowPatternId);
                    if (winObj is IUIAutomationWindowPattern wp)
                    {
                        if (wp.CurrentWindowVisualState == WindowVisualState.WindowVisualState_Minimized)
                            wp.SetWindowVisualState(WindowVisualState.WindowVisualState_Normal);
                        try { el.SetFocus(); } catch { }
                        return "raised via WindowPattern and SetFocus";
                    }
                }
                catch { }
                finally { ReleaseComSafe(winObj); }

                object? sipObj = null;
                bool scrolledIntoView = false;
                try
                {
                    sipObj = el.GetCurrentPattern(UIA_ScrollItemPatternId);
                    if (sipObj is IUIAutomationScrollItemPattern sip)
                    {
                        sip.ScrollIntoView();
                        scrolledIntoView = true;
                    }
                }
                catch { }
                finally { ReleaseComSafe(sipObj); }

                el.SetFocus();
                return scrolledIntoView
                    ? "raised via ScrollIntoView and SetFocus"
                    : "raised via SetFocus";
            }

            case "context menu":
            case "contextmenu":
            case "right click":
            case "rightclick":
            {
                if (!allowMouseFallback)
                {
                    throw new InvalidOperationException(
                        $"Action '{action}' requires physical right-click mouse input, which is blocked (Screen Curtain or window occlusion is active). " +
                        "Try computer_secondary_action('Focus') followed by Shift+F10 or the Apps/ContextMenu key.");
                }

                var (x, y) = GetElementClickPoint(cached, maxAge);
                input.Click(x, y, "right", 1, null);
                return $"right-clicked at ({x},{y})";
            }

            case "increment":
            case "decrement":
            {
                object? patObj = null;
                try
                {
                    patObj = el.GetCurrentPattern(UIA_RangeValuePatternId);
                    if (patObj is IUIAutomationRangeValuePattern rvp)
                    {
                        if (rvp.CurrentIsReadOnly != 0)
                            throw new InvalidOperationException($"Element {desc} range value is read-only.");
                        double step = rvp.CurrentSmallChange > 0 ? rvp.CurrentSmallChange : 1.0;
                        double target = norm == "increment"
                            ? Math.Min(rvp.CurrentMaximum, rvp.CurrentValue + step)
                            : Math.Max(rvp.CurrentMinimum, rvp.CurrentValue - step);
                        rvp.SetValue(target);
                        return $"set range value to {FormatCompactDouble(target)}";
                    }
                }
                finally { ReleaseComSafe(patObj); }
                throw new InvalidOperationException($"Element {desc} does not support RangeValue.");
            }

            default:
                throw new ArgumentException(
                    $"Unsupported secondary action '{action}'. Supported: Invoke, Expand, Collapse, Toggle, Select, AddToSelection, RemoveFromSelection, Scroll Up, Scroll Down, Scroll Left, Scroll Right, ScrollIntoView, Focus, Raise, ContextMenu, Increment, Decrement.");
        }
    }

    internal static string FormatElementLine(
        CachedElement el,
        string valueStr,
        bool isSelected,
        int toggleState,
        int expandState,
        int headingLevel = 80050,
        bool includeBounds = false)
    {
        var sb = new StringBuilder();
        sb.Append('[').Append(el.Index).Append("] ").Append(el.ControlType);

        if (!string.IsNullOrEmpty(el.Name))
            sb.Append(" \"").Append(el.Name).Append('"');

        if (!el.IsPassword && !string.IsNullOrEmpty(valueStr) && !valueStr.Equals(el.Name, StringComparison.Ordinal))
            sb.Append(" val=\"").Append(valueStr).Append('"');

        if (!string.IsNullOrEmpty(el.RangeValue))
            sb.Append(" range=").Append(el.RangeValue);

        if (!string.IsNullOrEmpty(el.HelpText) && !el.HelpText.Equals(el.Name, StringComparison.Ordinal))
            sb.Append(" help=\"").Append(el.HelpText).Append('"');

        if (!string.IsNullOrEmpty(el.AriaRole) &&
            !el.AriaRole.Equals(el.ControlType, StringComparison.OrdinalIgnoreCase))
            sb.Append(" role=").Append(el.AriaRole);

        var flags = new List<string>();
        if (el.HasFocus) flags.Add("focused");
        if (el.IsPassword) flags.Add("password");
        if (!el.IsEnabled) flags.Add("disabled");
        if (el.IsReadOnly) flags.Add("readonly");
        if (el.IsOffscreen) flags.Add("offscreen");
        if (isSelected) flags.Add("selected");
        if (toggleState == 1) flags.Add("checked");
        else if (toggleState == 0) flags.Add("unchecked");
        else if (toggleState == 2) flags.Add("indeterminate");
        if (expandState == 1) flags.Add("expanded");
        else if (expandState == 0) flags.Add("collapsed");
        else if (expandState == 2) flags.Add("partially-expanded");
        if (el.IsDialog) flags.Add("dialog");
        if (el.LiveSetting == 1) flags.Add("live=polite");
        else if (el.LiveSetting == 2) flags.Add("live=assertive");
        if (headingLevel is >= 80051 and <= 80056) flags.Add($"h{headingLevel - 80050}");

        if (flags.Count > 0)
            sb.Append(" [").Append(string.Join(", ", flags)).Append(']');

        if (el.Actions.Count > 0)
            sb.Append(" {actions: ").Append(string.Join(", ", el.Actions)).Append('}');

        if (includeBounds)
            sb.Append($" ({el.RelX},{el.RelY},{el.RelWidth}x{el.RelHeight})");
        return sb.ToString();
    }

    private static string FormatCompactDouble(double v) =>
        v.ToString("0.##", CultureInfo.InvariantCulture);

    private static string SanitizeText(string? s, int maxLen)
    {
        if (string.IsNullOrEmpty(s)) return "";
        string clean = s.Replace("\r", " ").Replace("\n", " ").Replace("\t", " ").Trim();
        while (clean.Contains("  ")) clean = clean.Replace("  ", " ");
        if (clean.Length > maxLen) clean = clean[..maxLen] + "...";
        return clean;
    }

    private static string GetCachedString(IUIAutomationElement el, int propId)
    {
        try
        {
            object? val = el.GetCachedPropertyValue(propId);
            return val as string ?? "";
        }
        catch { return ""; }
    }

    private static int GetCachedInt(IUIAutomationElement el, int propId, int fallback)
    {
        try
        {
            object? val = el.GetCachedPropertyValue(propId);
            return val is int i ? i : fallback;
        }
        catch { return fallback; }
    }

    private static bool GetCachedBool(IUIAutomationElement el, int propId, bool fallback)
    {
        try
        {
            object? val = el.GetCachedPropertyValue(propId);
            return val is bool b ? b : fallback;
        }
        catch { return fallback; }
    }

    private static bool TryGetCachedDouble(IUIAutomationElement el, int propId, out double value)
    {
        value = 0;
        try
        {
            object? val = el.GetCachedPropertyValue(propId);
            if (val is double d && double.IsFinite(d))
            {
                value = d;
                return true;
            }
            if (val is float f && float.IsFinite(f))
            {
                value = f;
                return true;
            }
            if (val is int i)
            {
                value = i;
                return true;
            }
        }
        catch { }
        return false;
    }

    internal static NativeMethods.RECT ConvertUiaRect(double[]? arr)
    {
        if (arr == null || arr.Length != 4)
            return default;

        double left = arr[0];
        double top = arr[1];
        double width = arr[2];
        double height = arr[3];
        if (!double.IsFinite(left) || !double.IsFinite(top) ||
            !double.IsFinite(width) || !double.IsFinite(height))
            return default;

        double right = left + width;
        double bottom = top + height;
        if (!double.IsFinite(right) || !double.IsFinite(bottom))
            return default;

        if (right < left || bottom < top)
            return default;

        const double maxCoord = 1_000_000.0;
        if (left < -maxCoord || top < -maxCoord || right > maxCoord || bottom > maxCoord)
            return default;

        return new NativeMethods.RECT
        {
            Left = (int)Math.Round(left),
            Top = (int)Math.Round(top),
            Right = (int)Math.Round(right),
            Bottom = (int)Math.Round(bottom)
        };
    }

    private static NativeMethods.RECT GetCachedRect(IUIAutomationElement el)
    {
        try
        {
            object? val = el.GetCachedPropertyValue(UIA_BoundingRectanglePropertyId);
            return ConvertUiaRect(val as double[]);
        }
        catch
        {
            return default;
        }
    }

    private static int[]? TryGetCachedRuntimeId(IUIAutomationElement el)
    {
        try
        {
            object? val = el.GetCachedPropertyValue(UIA_RuntimeIdPropertyId);
            return val as int[];
        }
        catch { return null; }
    }

    internal static bool MatchesTargetSelector(
        string name,
        string controlType,
        string ariaRole,
        string automationId,
        UiaTargetSelector target)
    {
        if (!target.HasAnyCriterion) return false;

        if (target.Name != null && !string.Equals(name, target.Name, StringComparison.Ordinal))
            return false;

        if (target.AutomationId != null && !string.Equals(automationId, target.AutomationId, StringComparison.Ordinal))
            return false;

        if (target.Role != null)
        {
            string wantedRole = target.Role.Trim();
            bool roleMatch =
                string.Equals(controlType, wantedRole, StringComparison.OrdinalIgnoreCase) ||
                (!string.IsNullOrEmpty(ariaRole) && string.Equals(ariaRole, wantedRole, StringComparison.OrdinalIgnoreCase));
            if (!roleMatch)
                return false;
        }

        return true;
    }

    internal static bool IsElementVisibleInWindow(bool isOffscreen, NativeMethods.RECT rect, WindowInfo window)
    {
        if (isOffscreen || rect.Width <= 0 || rect.Height <= 0)
            return false;

        int winLeft = window.X;
        int winTop = window.Y;
        int winRight = window.X + window.Width;
        int winBottom = window.Y + window.Height;

        int interLeft = Math.Max(rect.Left, winLeft);
        int interTop = Math.Max(rect.Top, winTop);
        int interRight = Math.Min(rect.Right, winRight);
        int interBottom = Math.Min(rect.Bottom, winBottom);
        return interRight > interLeft && interBottom > interTop;
    }

    public static ElementSummaryDto ToElementSummary(CachedElement el, string? value = null, int? cachedIndex = null)
    {
        return new ElementSummaryDto
        {
            Index = cachedIndex,
            Role = el.ControlType.ToLowerInvariant(),
            Name = el.Name,
            AutomationId = el.AutomationId,
            Enabled = el.IsEnabled,
            Focused = el.HasFocus,
            Password = el.IsPassword,
            Offscreen = el.IsOffscreen,
            Bounds = new ElementBoundsDto
            {
                X = el.RelX,
                Y = el.RelY,
                Width = el.RelWidth,
                Height = el.RelHeight
            },
            Actions = new List<string>(el.Actions),
            Value = el.IsPassword ? null : (string.IsNullOrEmpty(value) ? null : value)
        };
    }

    public static void ReleaseElements(IEnumerable<CachedElement>? elements)
    {
        if (elements == null) return;
        foreach (var cached in elements)
        {
            var com = cached.Element;
            cached.Element = null;
            ReleaseComSafe(com);
        }
    }

    /// <summary>
    /// Searches a live window's UIA tree for elements matching <paramref name="target"/>
    /// (name, role, automationId). Callers MUST call <see cref="ReleaseElements"/> on the returned list.
    /// </summary>
    public (List<(CachedElement Element, string? Value)> Matches, bool Truncated) FindElementsByTarget(
        WindowInfo window,
        UiaTargetSelector target,
        bool visibleOnly = true,
        int maxNodesVisited = 1500,
        int maxDepth = 24,
        int timeoutMs = 2500,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (target == null || !target.HasAnyCriterion)
        {
            throw new ComputerUseException(
                ComputerUseErrorCodes.InvalidArgument,
                "uia_target",
                "none",
                "target selector requires at least one non-empty field: name, role, or automationId.");
        }

        var matches = new List<(CachedElement Element, string? Value)>();
        bool truncated = false;
        int visited = 0;
        int matchIdx = 0;
        DateTime capturedAtUtc = DateTime.UtcNow;
        var sw = Stopwatch.StartNew();

        IUIAutomationCacheRequest? cacheReq = null;
        IUIAutomationTreeWalker? walker = null;
        IUIAutomationElement? root = null;
        var retainedSet = new HashSet<IUIAutomationElement>(ReferenceEqualityComparer.Instance);
        IntPtr targetHwnd = new(window.Id);

        try
        {
            cacheReq = CreateElementCacheRequest();
            walker = _uia.ControlViewWalker;
            root = _uia.ElementFromHandleBuildCache(targetHwnd, cacheReq);
            if (root == null)
                return (matches, false);

            void Walk(IUIAutomationElement el, int depth)
            {
                ct.ThrowIfCancellationRequested();
                if (visited >= maxNodesVisited || sw.ElapsedMilliseconds > timeoutMs)
                {
                    truncated = true;
                    return;
                }

                visited++;

                int ctrlType = GetCachedInt(el, UIA_ControlTypePropertyId, 50025);
                string typeName = ControlTypeNames.TryGetValue(ctrlType, out var tn) ? tn : $"Control({ctrlType})";
                bool isOffscreen = GetCachedBool(el, UIA_IsOffscreenPropertyId, false);
                bool isPassword = GetCachedBool(el, UIA_IsPasswordPropertyId, false);
                bool isEnabled = GetCachedBool(el, UIA_IsEnabledPropertyId, true);
                bool isFocusable = GetCachedBool(el, UIA_IsKeyboardFocusablePropertyId, false);
                bool hasFocus = GetCachedBool(el, UIA_HasKeyboardFocusPropertyId, false);
                string rawName = GetCachedString(el, UIA_NamePropertyId);
                string rawAutoId = GetCachedString(el, UIA_AutomationIdPropertyId);
                string name = SanitizeText(rawName, 140);
                string autoId = SanitizeText(rawAutoId, 60);
                string className = SanitizeText(GetCachedString(el, UIA_ClassNamePropertyId), 50);
                string ariaRole = SanitizeText(GetCachedString(el, UIA_AriaRolePropertyId), 30);
                var rect = GetCachedRect(el);

                bool visible = IsElementVisibleInWindow(isOffscreen, rect, window);
                bool matched = (!visibleOnly || visible) &&
                               (MatchesTargetSelector(rawName, typeName, ariaRole, rawAutoId, target) ||
                                MatchesTargetSelector(name, typeName, ariaRole, autoId, target));
                if (matched)
                {
                    bool hasInvoke = GetCachedBool(el, UIA_IsInvokePatternAvailablePropertyId, false);
                    bool hasValue = GetCachedBool(el, UIA_IsValuePatternAvailablePropertyId, false);
                    bool hasToggle = GetCachedBool(el, UIA_IsTogglePatternAvailablePropertyId, false);
                    bool hasSelect = GetCachedBool(el, UIA_IsSelectionItemPatternAvailablePropertyId, false);
                    bool hasExpand = GetCachedBool(el, UIA_IsExpandCollapsePatternAvailablePropertyId, false);
                    bool hasScroll = GetCachedBool(el, UIA_IsScrollPatternAvailablePropertyId, false);
                    bool hasScrollItem = GetCachedBool(el, UIA_IsScrollItemPatternAvailablePropertyId, false);
                    bool hasRange = GetCachedBool(el, UIA_IsRangeValuePatternAvailablePropertyId, false);
                    bool isReadOnly = hasValue && GetCachedBool(el, UIA_ValueIsReadOnlyPropertyId, false);
                    bool rangeReadOnly = hasRange && GetCachedBool(el, UIA_RangeValueIsReadOnlyPropertyId, false);
                    int expandState = hasExpand ? GetCachedInt(el, UIA_ExpandCollapseStatePropertyId, -1) : -1;
                    string valueStr = (hasValue && !isPassword)
                        ? SanitizeText(GetCachedString(el, UIA_ValueValuePropertyId), 120)
                        : "";

                    var actions = new List<string>();
                    if (hasInvoke) actions.Add("Invoke");
                    if (hasValue && !isReadOnly) actions.Add("SetValue");
                    if (hasToggle) actions.Add("Toggle");
                    if (hasSelect) actions.Add("Select");
                    if (hasExpand && expandState != 3) actions.Add(expandState == 1 ? "Collapse" : "Expand");
                    if (hasScroll) actions.Add("Scroll");
                    if (hasScrollItem && isOffscreen) actions.Add("ScrollIntoView");
                    if (hasRange && !rangeReadOnly) { actions.Add("Increment"); actions.Add("Decrement"); }
                    if (isFocusable && actions.Count == 0 && AlwaysInteractiveTypes.Contains(ctrlType)) actions.Add("Focus");

                    var cached = new CachedElement
                    {
                        Index = matchIdx++,
                        ControlTypeId = ctrlType,
                        ControlType = typeName,
                        Name = name,
                        AutomationId = autoId,
                        ClassName = className,
                        AriaRole = ariaRole,
                        ScreenX = rect.Left,
                        ScreenY = rect.Top,
                        ScreenWidth = rect.Width,
                        ScreenHeight = rect.Height,
                        RelX = rect.Left - window.X,
                        RelY = rect.Top - window.Y,
                        RelWidth = rect.Width,
                        RelHeight = rect.Height,
                        IsEnabled = isEnabled,
                        HasFocus = hasFocus,
                        IsPassword = isPassword,
                        IsFocusable = isFocusable,
                        IsOffscreen = isOffscreen,
                        IsReadOnly = isReadOnly || rangeReadOnly,
                        Actions = actions,
                        Element = el,
                        RuntimeId = TryGetCachedRuntimeId(el),
                        CapturedAtUtc = capturedAtUtc
                    };

                    retainedSet.Add(el);
                    matches.Add((cached, string.IsNullOrEmpty(valueStr) ? null : valueStr));
                }

                if (depth >= maxDepth)
                {
                    IUIAutomationElement? probe = null;
                    try { probe = walker.GetFirstChildElementBuildCache(el, cacheReq); } catch { }
                    if (probe != null)
                    {
                        truncated = true;
                        ReleaseComSafe(probe);
                    }
                    return;
                }

                IUIAutomationElement? child = null;
                try { child = walker.GetFirstChildElementBuildCache(el, cacheReq); } catch { }

                while (child != null)
                {
                    if (ct.IsCancellationRequested)
                    {
                        ReleaseComSafe(child);
                        ct.ThrowIfCancellationRequested();
                    }
                    if (visited >= maxNodesVisited || sw.ElapsedMilliseconds > timeoutMs)
                    {
                        ReleaseComSafe(child);
                        truncated = true;
                        break;
                    }

                    IUIAutomationElement? next = null;
                    try { next = walker.GetNextSiblingElementBuildCache(child, cacheReq); } catch { }

                    try
                    {
                        Walk(child, depth + 1);
                    }
                    catch (OperationCanceledException)
                    {
                        if (!retainedSet.Contains(child)) ReleaseComSafe(child);
                        ReleaseComSafe(next);
                        throw;
                    }
                    catch { }

                    if (!retainedSet.Contains(child))
                        ReleaseComSafe(child);

                    child = next;
                }
            }

            Walk(root, 0);
            return (matches, truncated);
        }
        catch
        {
            ReleaseElements(matches.Select(m => m.Element));
            throw;
        }
        finally
        {
            if (root != null && !retainedSet.Contains(root)) ReleaseComSafe(root);
            ReleaseComSafe(walker);
            ReleaseComSafe(cacheReq);
        }
    }
}
