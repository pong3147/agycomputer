using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Interop.UIAutomationClient;

namespace ComputerUseServer;

public sealed class UiaEngine
{
    private readonly CUIAutomation8 _uia;

    // UIA Property IDs
    private const int UIA_ControlTypePropertyId = 30003;
    private const int UIA_NamePropertyId = 30005;
    private const int UIA_BoundingRectanglePropertyId = 30001;
    private const int UIA_AutomationIdPropertyId = 30011;
    private const int UIA_ClassNamePropertyId = 30012;
    private const int UIA_IsKeyboardFocusablePropertyId = 30009;
    private const int UIA_HasKeyboardFocusPropertyId = 30008;
    private const int UIA_IsEnabledPropertyId = 30010;
    private const int UIA_IsOffscreenPropertyId = 30022;
    private const int UIA_HelpTextPropertyId = 30013;
    private const int UIA_AriaRolePropertyId = 30101;
    private const int UIA_ProcessIdPropertyId = 30002;
    private const int UIA_RuntimeIdPropertyId = 30000;

    // Pattern Availability Property IDs
    private const int UIA_IsInvokePatternAvailablePropertyId = 30031;
    private const int UIA_IsValuePatternAvailablePropertyId = 30043;
    private const int UIA_IsTogglePatternAvailablePropertyId = 30041;
    private const int UIA_IsSelectionItemPatternAvailablePropertyId = 30036;
    private const int UIA_IsExpandCollapsePatternAvailablePropertyId = 30028;
    private const int UIA_IsScrollPatternAvailablePropertyId = 30037;
    private const int UIA_IsScrollItemPatternAvailablePropertyId = 30038;
    private const int UIA_IsRangeValuePatternAvailablePropertyId = 30033;
    private const int UIA_IsTextPatternAvailablePropertyId = 30040;

    // Pattern Value Property IDs
    private const int UIA_ValueValuePropertyId = 30045;
    private const int UIA_ValueIsReadOnlyPropertyId = 30046;
    private const int UIA_ToggleToggleStatePropertyId = 30086;
    private const int UIA_SelectionItemIsSelectedPropertyId = 30079;
    private const int UIA_ExpandCollapseStatePropertyId = 30070;
    private const int UIA_RangeValueValuePropertyId = 30047;

    // Pattern IDs
    private const int UIA_InvokePatternId = 10000;
    private const int UIA_ValuePatternId = 10002;
    private const int UIA_RangeValuePatternId = 10003;
    private const int UIA_ScrollPatternId = 10004;
    private const int UIA_ExpandCollapsePatternId = 10005;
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

    public bool ProbeAvailability()
    {
        try
        {
            return _uia.GetRootElement() != null;
        }
        catch
        {
            return false;
        }
    }

    private IUIAutomationCacheRequest CreateElementCacheRequest()
    {
        var req = _uia.CreateCacheRequest();
        req.TreeScope = TreeScope.TreeScope_Element | TreeScope.TreeScope_Children;
        req.TreeFilter = _uia.ControlViewCondition;
        req.AutomationElementMode = AutomationElementMode.AutomationElementMode_Full;

        int[] props =
        {
            UIA_ControlTypePropertyId,
            UIA_NamePropertyId,
            UIA_BoundingRectanglePropertyId,
            UIA_AutomationIdPropertyId,
            UIA_ClassNamePropertyId,
            UIA_IsKeyboardFocusablePropertyId,
            UIA_HasKeyboardFocusPropertyId,
            UIA_IsEnabledPropertyId,
            UIA_IsOffscreenPropertyId,
            UIA_HelpTextPropertyId,
            UIA_AriaRolePropertyId,
            UIA_RuntimeIdPropertyId,
            UIA_IsInvokePatternAvailablePropertyId,
            UIA_IsValuePatternAvailablePropertyId,
            UIA_IsTogglePatternAvailablePropertyId,
            UIA_IsSelectionItemPatternAvailablePropertyId,
            UIA_IsExpandCollapsePatternAvailablePropertyId,
            UIA_IsScrollPatternAvailablePropertyId,
            UIA_IsScrollItemPatternAvailablePropertyId,
            UIA_IsRangeValuePatternAvailablePropertyId,
            UIA_IsTextPatternAvailablePropertyId,
            UIA_ValueValuePropertyId,
            UIA_ValueIsReadOnlyPropertyId,
            UIA_ToggleToggleStatePropertyId,
            UIA_SelectionItemIsSelectedPropertyId,
            UIA_ExpandCollapseStatePropertyId,
            UIA_RangeValueValuePropertyId
        };
        foreach (int p in props) req.AddProperty(p);
        return req;
    }

    public (AccessibilityInfo Info, Dictionary<int, CachedElement> Elements) CaptureWindowAccessibility(
        WindowInfo window,
        int maxElements = 300,
        int maxDepth = 16,
        int timeoutMs = 2500)
    {
        var elements = new Dictionary<int, CachedElement>();
        var treeSb = new StringBuilder(4096);
        var selectedElements = new List<string>();
        string? focusedLine = null;
        int? focusedIdx = null;
        string? selectedText = null;
        string? documentText = null;
        bool truncated = false;
        int nextIndex = 0;

        var sw = Stopwatch.StartNew();
        IUIAutomationElement? root = null;
        try
        {
            var cacheReq = CreateElementCacheRequest();
            root = _uia.ElementFromHandleBuildCache(new IntPtr(window.Id), cacheReq);
            if (root == null)
            {
                return (new AccessibilityInfo { Tree = "(Window exposed no UI Automation root)" }, elements);
            }

            IUIAutomationElement? docCandidate = null;

            void Walk(IUIAutomationElement el, int depth, int indent)
            {
                if (nextIndex >= maxElements || sw.ElapsedMilliseconds > timeoutMs)
                {
                    truncated = true;
                    return;
                }
                if (depth > maxDepth) return;

                int ctrlType = GetCachedInt(el, UIA_ControlTypePropertyId, 50025);
                bool isOffscreen = GetCachedBool(el, UIA_IsOffscreenPropertyId, false);
                if (isOffscreen && depth > 0) return;

                var rect = GetCachedRect(el);
                if (depth > 0 && rect.Width <= 0 && rect.Height <= 0 && !ContainerTypes.Contains(ctrlType))
                    return;

                string name = SanitizeText(GetCachedString(el, UIA_NamePropertyId), 140);
                string autoId = SanitizeText(GetCachedString(el, UIA_AutomationIdPropertyId), 60);
                string className = SanitizeText(GetCachedString(el, UIA_ClassNamePropertyId), 50);
                string ariaRole = SanitizeText(GetCachedString(el, UIA_AriaRolePropertyId), 30);
                bool isEnabled = GetCachedBool(el, UIA_IsEnabledPropertyId, true);
                bool isFocusable = GetCachedBool(el, UIA_IsKeyboardFocusablePropertyId, false);
                bool hasFocus = GetCachedBool(el, UIA_HasKeyboardFocusPropertyId, false);

                bool hasInvoke = GetCachedBool(el, UIA_IsInvokePatternAvailablePropertyId, false);
                bool hasValue = GetCachedBool(el, UIA_IsValuePatternAvailablePropertyId, false);
                bool hasToggle = GetCachedBool(el, UIA_IsTogglePatternAvailablePropertyId, false);
                bool hasSelect = GetCachedBool(el, UIA_IsSelectionItemPatternAvailablePropertyId, false);
                bool hasExpand = GetCachedBool(el, UIA_IsExpandCollapsePatternAvailablePropertyId, false);
                bool hasScroll = GetCachedBool(el, UIA_IsScrollPatternAvailablePropertyId, false);
                bool hasRange = GetCachedBool(el, UIA_IsRangeValuePatternAvailablePropertyId, false);
                bool hasText = GetCachedBool(el, UIA_IsTextPatternAvailablePropertyId, false);

                string valueStr = hasValue ? SanitizeText(GetCachedString(el, UIA_ValueValuePropertyId), 120) : "";
                bool isReadOnly = hasValue && GetCachedBool(el, UIA_ValueIsReadOnlyPropertyId, false);
                bool isSelected = hasSelect && GetCachedBool(el, UIA_SelectionItemIsSelectedPropertyId, false);
                int toggleState = hasToggle ? GetCachedInt(el, UIA_ToggleToggleStatePropertyId, -1) : -1;
                int expandState = hasExpand ? GetCachedInt(el, UIA_ExpandCollapseStatePropertyId, -1) : -1;

                var actions = new List<string>();
                if (hasInvoke) actions.Add("Invoke");
                if (hasValue && !isReadOnly) actions.Add("SetValue");
                if (hasToggle) actions.Add("Toggle");
                if (hasSelect) actions.Add("Select");
                if (hasExpand)
                {
                    if (expandState == 1) actions.Add("Collapse");
                    else actions.Add("Expand");
                }
                if (hasScroll) actions.Add("Scroll");
                if (hasRange) actions.Add("Range");

                bool isInteractive = AlwaysInteractiveTypes.Contains(ctrlType) || actions.Count > 0 || hasFocus;
                bool isMeaningfulText = ctrlType == 50020 && !string.IsNullOrEmpty(name);
                bool isNamedLandmark = (depth == 0) ||
                    (ContainerTypes.Contains(ctrlType) && !string.IsNullOrEmpty(name) &&
                     ctrlType is 50008 or 50009 or 50010 or 50018 or 50021 or 50023 or 50028 or 50032);

                bool emitNode = depth == 0 || isInteractive || isMeaningfulText || isNamedLandmark;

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
                        Actions = actions,
                        Element = el,
                        RuntimeId = TryGetRuntimeId(el)
                    };
                    elements[idx] = cached;

                    string line = FormatElementLine(cached, valueStr, isReadOnly, isSelected, toggleState, expandState);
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
                    if (docCandidate == null && (ctrlType == 50030 || (ctrlType == 50004 && hasText)))
                    {
                        docCandidate = el;
                    }

                    childIndent = indent + 1;
                }

                // Skip recursing into pure leaf controls
                if (depth > 0 && ctrlType is 50006 or 50012 or 50020 or 50022 or 50027 or 50038)
                    return;

                // Traverse children using the cached children array
                IUIAutomationElementArray? children = null;
                try { children = el.GetCachedChildren(); } catch { }
                if (children == null || children.Length == 0) return;

                int childCount = children.Length;
                int childCap = Math.Min(childCount, 80); // Avoid hanging on huge 10k-row grids
                for (int i = 0; i < childCap; i++)
                {
                    if (nextIndex >= maxElements || sw.ElapsedMilliseconds > timeoutMs)
                    {
                        truncated = true;
                        break;
                    }
                    try
                    {
                        var child = children.GetElement(i);
                        if (child == null) continue;
                        // Fast pre-filter on already-cached child properties before extra COM round-trip
                        if (GetCachedBool(child, UIA_IsOffscreenPropertyId, false)) continue;
                        int childType = GetCachedInt(child, UIA_ControlTypePropertyId, 50025);
                        bool isLeaf = childType is 50006 or 50012 or 50020 or 50022 or 50027 or 50038;
                        if (isLeaf || depth + 1 >= maxDepth)
                        {
                            Walk(child, depth + 1, childIndent);
                        }
                        else
                        {
                            var cachedChild = child.BuildUpdatedCache(cacheReq);
                            Walk(cachedChild, depth + 1, childIndent);
                        }
                    }
                    catch { }
                }
                if (childCount > childCap) truncated = true;
            }

            Walk(root, 0, 0);

            // Check live focused element even if it wasn't reached before truncation
            try
            {
                var liveFocused = _uia.GetFocusedElement();
                if (liveFocused != null)
                {
                    int focPid = 0;
                    try { focPid = liveFocused.CurrentProcessId; } catch { }
                    if (focPid == window.Pid)
                    {
                        if (focusedLine == null)
                        {
                            string fType = ControlTypeNames.TryGetValue(liveFocused.CurrentControlType, out var tn) ? tn : "Element";
                            string fName = SanitizeText(liveFocused.CurrentName, 140);
                            focusedLine = $"{fType} \"{fName}\" [focused]";
                        }
                        ExtractTextInfo(liveFocused, ref selectedText, ref documentText);
                    }
                }
            }
            catch { }

            if (string.IsNullOrEmpty(documentText) && docCandidate != null)
            {
                ExtractTextInfo(docCandidate, ref selectedText, ref documentText);
            }
        }
        catch (Exception ex)
        {
            if (treeSb.Length == 0)
                treeSb.Append($"(UI Automation error: {ex.Message})");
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

    private static void ExtractTextInfo(IUIAutomationElement el, ref string? selectedText, ref string? documentText)
    {
        try
        {
            var patObj = el.GetCurrentPattern(UIA_TextPatternId);
            if (patObj is IUIAutomationTextPattern textPat)
            {
                if (string.IsNullOrEmpty(selectedText))
                {
                    var sel = textPat.GetSelection();
                    if (sel != null && sel.Length > 0)
                    {
                        var sb = new StringBuilder();
                        for (int i = 0; i < Math.Min(sel.Length, 5); i++)
                        {
                            string part = sel.GetElement(i).GetText(2000);
                            if (!string.IsNullOrEmpty(part))
                            {
                                if (sb.Length > 0) sb.Append('\n');
                                sb.Append(part);
                            }
                        }
                        if (sb.Length > 0) selectedText = sb.ToString();
                    }
                }

                if (string.IsNullOrEmpty(documentText))
                {
                    var range = textPat.DocumentRange;
                    if (range != null)
                    {
                        string doc = range.GetText(4000);
                        if (!string.IsNullOrEmpty(doc))
                            documentText = doc;
                    }
                }
                return;
            }
        }
        catch { }

        if (string.IsNullOrEmpty(documentText))
        {
            try
            {
                var valObj = el.GetCurrentPattern(UIA_ValuePatternId);
                if (valObj is IUIAutomationValuePattern valPat)
                {
                    string v = valPat.CurrentValue;
                    if (!string.IsNullOrEmpty(v))
                        documentText = v.Length > 4000 ? v[..4000] : v;
                }
            }
            catch { }
        }
    }

    public (int ScreenX, int ScreenY) GetElementClickPoint(CachedElement cached)
    {
        if (cached.Element != null)
        {
            try
            {
                tagPOINT pt;
                int got = cached.Element.GetClickablePoint(out pt);
                if (got != 0 && (pt.x != 0 || pt.y != 0))
                    return (pt.x, pt.y);
            }
            catch { }

            try
            {
                var r = cached.Element.CurrentBoundingRectangle;
                int w = r.right - r.left;
                int h = r.bottom - r.top;
                if (w > 0 && h > 0)
                    return (r.left + w / 2, r.top + h / 2);
            }
            catch { }
        }

        if (cached.ScreenWidth > 0 && cached.ScreenHeight > 0)
            return (cached.ScreenX + cached.ScreenWidth / 2, cached.ScreenY + cached.ScreenHeight / 2);

        throw new InvalidOperationException($"Element [{cached.Index}] ({cached.ControlType} \"{cached.Name}\") has no valid screen bounding box.");
    }

    public bool TrySetValue(CachedElement cached, string value, out string method)
    {
        method = "none";
        if (cached.Element == null) return false;
        try
        {
            var patObj = cached.Element.GetCurrentPattern(UIA_ValuePatternId);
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
        catch { }

        try { cached.Element.SetFocus(); } catch { }
        return false;
    }

    public bool TryActivateElementSemantically(CachedElement cached, out string outcome)
    {
        outcome = "";
        if (cached.Element == null) return false;
        var el = cached.Element;

        try
        {
            if (el.GetCurrentPattern(UIA_InvokePatternId) is IUIAutomationInvokePattern inv)
            {
                inv.Invoke();
                outcome = "invoked via InvokePattern";
                return true;
            }
        }
        catch { }

        try
        {
            if (el.GetCurrentPattern(UIA_TogglePatternId) is IUIAutomationTogglePattern tog)
            {
                tog.Toggle();
                outcome = $"toggled via TogglePattern (newState={tog.CurrentToggleState})";
                return true;
            }
        }
        catch { }

        try
        {
            if (el.GetCurrentPattern(UIA_SelectionItemPatternId) is IUIAutomationSelectionItemPattern sel)
            {
                sel.Select();
                outcome = "selected via SelectionItemPattern";
                return true;
            }
        }
        catch { }

        try
        {
            if (el.GetCurrentPattern(UIA_ExpandCollapsePatternId) is IUIAutomationExpandCollapsePattern ec)
            {
                if (ec.CurrentExpandCollapseState == ExpandCollapseState.ExpandCollapseState_Expanded)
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
        catch { }

        return false;
    }

    public string PerformSecondaryAction(CachedElement cached, string action, InputEngine input)
    {
        if (cached.Element == null)
            throw new InvalidOperationException($"Element [{cached.Index}] handle is unavailable; re-observe window state.");

        string norm = action.Trim().ToLowerInvariant().Replace("_", " ").Replace("-", " ");
        var el = cached.Element;

        switch (norm)
        {
            case "invoke":
            case "click":
            case "press":
            {
                if (el.GetCurrentPattern(UIA_InvokePatternId) is IUIAutomationInvokePattern inv)
                {
                    inv.Invoke();
                    return "invoked via InvokePattern";
                }
                var (x, y) = GetElementClickPoint(cached);
                input.Click(x, y, "left", 1, null);
                return $"clicked at ({x},{y})";
            }

            case "expand":
            {
                if (el.GetCurrentPattern(UIA_ExpandCollapsePatternId) is IUIAutomationExpandCollapsePattern ec)
                {
                    ec.Expand();
                    return "expanded via ExpandCollapsePattern";
                }
                throw new InvalidOperationException($"Element [{cached.Index}] does not support Expand.");
            }

            case "collapse":
            {
                if (el.GetCurrentPattern(UIA_ExpandCollapsePatternId) is IUIAutomationExpandCollapsePattern ec)
                {
                    ec.Collapse();
                    return "collapsed via ExpandCollapsePattern";
                }
                throw new InvalidOperationException($"Element [{cached.Index}] does not support Collapse.");
            }

            case "toggle":
            {
                if (el.GetCurrentPattern(UIA_TogglePatternId) is IUIAutomationTogglePattern tog)
                {
                    tog.Toggle();
                    return $"toggled via TogglePattern (newState={tog.CurrentToggleState})";
                }
                throw new InvalidOperationException($"Element [{cached.Index}] does not support Toggle.");
            }

            case "select":
            {
                if (el.GetCurrentPattern(UIA_SelectionItemPatternId) is IUIAutomationSelectionItemPattern sel)
                {
                    sel.Select();
                    return "selected via SelectionItemPattern";
                }
                throw new InvalidOperationException($"Element [{cached.Index}] does not support Select.");
            }

            case "add to selection":
            {
                if (el.GetCurrentPattern(UIA_SelectionItemPatternId) is IUIAutomationSelectionItemPattern sel)
                {
                    sel.AddToSelection();
                    return "added to selection via SelectionItemPattern";
                }
                throw new InvalidOperationException($"Element [{cached.Index}] does not support AddToSelection.");
            }

            case "remove from selection":
            {
                if (el.GetCurrentPattern(UIA_SelectionItemPatternId) is IUIAutomationSelectionItemPattern sel)
                {
                    sel.RemoveFromSelection();
                    return "removed from selection via SelectionItemPattern";
                }
                throw new InvalidOperationException($"Element [{cached.Index}] does not support RemoveFromSelection.");
            }

            case "scroll up":
            case "scroll down":
            case "scroll left":
            case "scroll right":
            {
                if (el.GetCurrentPattern(UIA_ScrollPatternId) is IUIAutomationScrollPattern sp)
                {
                    var hAmt = norm == "scroll left" ? ScrollAmount.ScrollAmount_LargeDecrement
                        : norm == "scroll right" ? ScrollAmount.ScrollAmount_LargeIncrement
                        : ScrollAmount.ScrollAmount_NoAmount;
                    var vAmt = norm == "scroll up" ? ScrollAmount.ScrollAmount_LargeDecrement
                        : norm == "scroll down" ? ScrollAmount.ScrollAmount_LargeIncrement
                        : ScrollAmount.ScrollAmount_NoAmount;
                    sp.Scroll(hAmt, vAmt);
                    return $"scrolled ({norm}) via ScrollPattern";
                }
                // Fallback to wheel scroll at element center
                var (sx, sy) = GetElementClickPoint(cached);
                int dx = norm == "scroll left" ? -360 : norm == "scroll right" ? 360 : 0;
                int dy = norm == "scroll up" ? -360 : norm == "scroll down" ? 360 : 0;
                input.Scroll(sx, sy, dx, dy);
                return $"scrolled ({norm}) via SendInput at ({sx},{sy})";
            }

            case "scroll into view":
            case "scrollintoview":
            {
                if (el.GetCurrentPattern(UIA_ScrollItemPatternId) is IUIAutomationScrollItemPattern sip)
                {
                    sip.ScrollIntoView();
                    return "scrolled into view via ScrollItemPattern";
                }
                throw new InvalidOperationException($"Element [{cached.Index}] does not support ScrollIntoView.");
            }

            case "focus":
            {
                el.SetFocus();
                return "focused via SetFocus";
            }

            case "raise":
            case "context menu":
            case "contextmenu":
            case "right click":
            {
                var (x, y) = GetElementClickPoint(cached);
                input.Click(x, y, "right", 1, null);
                return $"right-clicked at ({x},{y})";
            }

            case "increment":
            case "decrement":
            {
                if (el.GetCurrentPattern(UIA_RangeValuePatternId) is IUIAutomationRangeValuePattern rvp)
                {
                    double step = rvp.CurrentSmallChange > 0 ? rvp.CurrentSmallChange : 1.0;
                    double target = norm == "increment"
                        ? Math.Min(rvp.CurrentMaximum, rvp.CurrentValue + step)
                        : Math.Max(rvp.CurrentMinimum, rvp.CurrentValue - step);
                    rvp.SetValue(target);
                    return $"set range value to {target}";
                }
                throw new InvalidOperationException($"Element [{cached.Index}] does not support RangeValue.");
            }

            default:
                throw new ArgumentException($"Unsupported secondary action '{action}'. Supported: Invoke, Expand, Collapse, Toggle, Select, AddToSelection, RemoveFromSelection, Scroll Up, Scroll Down, Scroll Left, Scroll Right, ScrollIntoView, Focus, Raise, ContextMenu, Increment, Decrement.");
        }
    }

    private static string FormatElementLine(
        CachedElement el,
        string valueStr,
        bool isReadOnly,
        bool isSelected,
        int toggleState,
        int expandState)
    {
        var sb = new StringBuilder();
        sb.Append('[').Append(el.Index).Append("] ").Append(el.ControlType);

        if (!string.IsNullOrEmpty(el.Name))
            sb.Append(" \"").Append(el.Name).Append('"');

        if (!string.IsNullOrEmpty(valueStr) && !valueStr.Equals(el.Name, StringComparison.Ordinal))
            sb.Append(" val=\"").Append(valueStr).Append('"');

        if (!string.IsNullOrEmpty(el.AriaRole) &&
            !el.AriaRole.Equals(el.ControlType, StringComparison.OrdinalIgnoreCase))
            sb.Append(" role=").Append(el.AriaRole);

        var flags = new List<string>();
        if (el.HasFocus) flags.Add("focused");
        if (!el.IsEnabled) flags.Add("disabled");
        if (isReadOnly) flags.Add("readonly");
        if (isSelected) flags.Add("selected");
        if (toggleState == 1) flags.Add("checked");
        else if (toggleState == 0) flags.Add("unchecked");
        else if (toggleState == 2) flags.Add("indeterminate");
        if (expandState == 1) flags.Add("expanded");
        else if (expandState == 0) flags.Add("collapsed");

        if (flags.Count > 0)
            sb.Append(" [").Append(string.Join(", ", flags)).Append(']');

        if (el.Actions.Count > 0)
            sb.Append(" {actions: ").Append(string.Join(", ", el.Actions)).Append('}');

        sb.Append($" ({el.RelX},{el.RelY},{el.RelWidth}x{el.RelHeight})");
        return sb.ToString();
    }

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

    private static NativeMethods.RECT GetCachedRect(IUIAutomationElement el)
    {
        try
        {
            object? val = el.GetCachedPropertyValue(UIA_BoundingRectanglePropertyId);
            if (val is double[] arr && arr.Length == 4)
            {
                return new NativeMethods.RECT
                {
                    Left = (int)Math.Round(arr[0]),
                    Top = (int)Math.Round(arr[1]),
                    Right = (int)Math.Round(arr[0] + arr[2]),
                    Bottom = (int)Math.Round(arr[1] + arr[3])
                };
            }
        }
        catch { }
        return default;
    }

    private static int[]? TryGetRuntimeId(IUIAutomationElement el)
    {
        try
        {
            object? val = el.GetCachedPropertyValue(UIA_RuntimeIdPropertyId);
            return val as int[];
        }
        catch { return null; }
    }
}
