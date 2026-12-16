using System.Globalization;
using System.Runtime.InteropServices;
using DavBluPC.Core.Interfaces;
using DavBluPC.Core.Models;
using DavBluPC.Windows.Native;
using Interop.UIAutomationClient;

namespace DavBluPC.Windows.Automation;

/// <summary>
/// <see cref="IUiAutomationService"/> based on the UI Automation COM API. All COM calls are made from MTA threads:
/// calls from an STA thread are moved to the thread pool, as UI Automation can deadlock when used from a UI thread.
/// </summary>
public sealed class WindowsUiAutomationService : IUiAutomationService
{
    private const string OverlayWindowName = "DavBluPC_CursorOverlay";

    // How far to walk up from the element found by a hit test, which returns the innermost one.
    private const int MaxHitTestAncestors = 5;

    private const int MaxScrollPages = 100;

    // UIA_E_TIMEOUT. Depending on the call, .NET surfaces it as COMException or TimeoutException.
    private const int TimeoutHResult = unchecked((int)0x80131505);

    // UIA_E_ELEMENTNOTAVAILABLE
    private const int ElementGoneHResult = unchecked((int)0x80040201);

    // By default, UI Automation waits up to 20 seconds for a hung application.
    private const uint ConnectionTimeoutMs = 3000;
    private const uint TransactionTimeoutMs = 4000;

    // Some applications only return from an action after the modal dialog it opened is closed again.
    private static readonly TimeSpan ActionTimeout = TimeSpan.FromSeconds(3);

    private readonly IWindowService _windowService;
    private readonly Lazy<IUIAutomation> _automation = new(CreateAutomation);

    public WindowsUiAutomationService(IWindowService windowService)
    {
        ArgumentNullException.ThrowIfNull(windowService);
        _windowService = windowService;
    }

    private IUIAutomation Automation => _automation.Value;

    /// <exception cref="InvalidOperationException">There is no such window, or it cannot be inspected.</exception>
    public UiTreeSnapshot GetUiTree(
        long? windowHandle,
        int maxDepth,
        int maxNodes,
        bool includeOffscreen,
        out IReadOnlyList<UiElementTarget> targets)
    {
        (var snapshot, targets) = RunInMta(() =>
        {
            var window = windowHandle is { } handle and not 0
                ? _windowService.GetWindowByHandle(handle)
                    ?? throw new InvalidOperationException($"Window 0x{handle:X} does not exist.")
                : _windowService.GetForegroundWindow()
                    ?? throw new InvalidOperationException("There is no foreground window.");

            var capturedAt = DateTimeOffset.UtcNow;
            var cache = CreateElementCache();
            var walk = new TreeWalk(Automation.ControlViewWalker, cache, "e", maxDepth, maxNodes, includeOffscreen);
            var root = walk.Run(GetWindowElement(window.Handle, cache), window.Handle);
            return (
                new UiTreeSnapshot(window, root, walk.Targets.Count, walk.Truncated, capturedAt),
                (IReadOnlyList<UiElementTarget>)walk.Targets);
        });
        return snapshot;
    }

    /// <summary>
    /// Finds elements that match all given filters. Without a window, searches all top-level windows. Without any
    /// filter, returns the first elements in tree order.
    /// </summary>
    /// <exception cref="InvalidOperationException">The given window does not exist or cannot be searched.</exception>
    public IReadOnlyList<UiElementNode> FindElements(
        long? windowHandle,
        string? nameContains,
        string? controlType,
        string? automationId,
        int maxResults,
        out IReadOnlyList<UiElementTarget> targets)
    {
        (var nodes, targets) = RunInMta(() =>
        {
            var foundNodes = new List<UiElementNode>();
            var foundTargets = new List<UiElementTarget>();

            void Add(IUIAutomationElement element, long handle)
            {
                var (node, target) = ElementReader.Read(element, $"f{foundNodes.Count + 1}", handle, []);
                foundNodes.Add(node);
                foundTargets.Add(target);
            }

            if (maxResults > 0 && TryCreateFilter(nameContains, controlType, automationId, out var filter))
            {
                var cache = CreateElementCache();
                if (windowHandle is { } handle and not 0)
                {
                    try
                    {
                        Search(GetWindowElement(handle, cache), handle);
                    }
                    catch (Exception ex) when (IsUiaFailure(ex))
                    {
                        throw new InvalidOperationException($"Window 0x{handle:X} cannot be searched: {ex.Message}", ex);
                    }
                }
                else
                {
                    foreach (var (window, topLevelHandle) in GetTopLevelElements(cache))
                    {
                        if (foundNodes.Count >= maxResults)
                        {
                            break;
                        }

                        try
                        {
                            Search(window, topLevelHandle);
                        }
                        catch (Exception ex) when (IsUiaFailure(ex))
                        {
                            // One closed or hanging window must not prevent finding elements in the others.
                        }
                    }
                }

                void Search(IUIAutomationElement root, long rootHandle)
                {
                    if (filter is null)
                    {
                        // FindAll cannot be limited, so walk the tree rather than fetching every element.
                        WalkFirst(root);
                        return;

                        void WalkFirst(IUIAutomationElement element)
                        {
                            Add(element, rootHandle);
                            var walker = Automation.ControlViewWalker;
                            var child = TryUia(() => walker.GetFirstChildElementBuildCache(element, cache));
                            while (child is not null && foundNodes.Count < maxResults)
                            {
                                WalkFirst(child);
                                var current = child;
                                child = TryUia(() => walker.GetNextSiblingElementBuildCache(current, cache));
                            }
                        }
                    }

                    var matches = root.FindAllBuildCache(TreeScope.TreeScope_Subtree, filter, cache);
                    for (var i = 0; i < matches.Length && foundNodes.Count < maxResults; i++)
                    {
                        Add(matches.GetElement(i), rootHandle);
                    }
                }
            }

            return ((IReadOnlyList<UiElementNode>)foundNodes, (IReadOnlyList<UiElementTarget>)foundTargets);
        });
        return nodes;
    }

    /// <summary>Returns the element's text, value or name, or null if the element no longer exists.</summary>
    public string? ReadElementText(UiElementTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);

        return RunInMta(() =>
        {
            if (ResolveElement(target) is not { } element)
            {
                return null;
            }

            var text = TryUia(() =>
                (element.GetCurrentPattern(UIA_PatternIds.UIA_TextPatternId) as IUIAutomationTextPattern)
                    ?.DocumentRange.GetText(-1));

            // The value of a hyperlink is its URL rather than its text.
            if (string.IsNullOrEmpty(text) && target.ControlType != "Hyperlink")
            {
                text = TryUia(() =>
                    (element.GetCurrentPattern(UIA_PatternIds.UIA_ValuePatternId) as IUIAutomationValuePattern)
                        ?.CurrentValue);
            }

            return string.IsNullOrEmpty(text) ? TryUia(() => element.CurrentName) : text;
        });
    }

    public ElementActionResult InvokeElement(UiElementTarget target) =>
        Act<IUIAutomationInvokePattern>(target, "uia_invoke", UIA_PatternIds.UIA_InvokePatternId, (pattern, delivery) =>
        {
            delivery.Begin();
            pattern.Invoke();
            return (true, "Element invoked.");
        });

    public ElementActionResult SetElementValue(UiElementTarget target, string value)
    {
        ArgumentNullException.ThrowIfNull(value);

        return Act<IUIAutomationValuePattern>(target, "uia_value", UIA_PatternIds.UIA_ValuePatternId, (pattern, delivery) =>
        {
            if (pattern.CurrentIsReadOnly != 0)
            {
                return (false, "The element is read-only.");
            }

            delivery.Begin();
            pattern.SetValue(value);

            // Controls may normalize or reject text without reporting an error. Password fields cannot be read back.
            var actual = TryUia(() => pattern.CurrentValue);
            return (true, actual is null || actual == value
                ? "Value set."
                : "Value set, but the element now reports a different value. Read it to verify.");
        });
    }

    public ElementActionResult ToggleElement(UiElementTarget target) =>
        Act<IUIAutomationTogglePattern>(target, "uia_toggle", UIA_PatternIds.UIA_TogglePatternId, (pattern, delivery) =>
        {
            delivery.Begin();
            pattern.Toggle();

            // The control may be recreated by now. That must not look like a failure, or callers would toggle it back.
            return (true, TryUia<ToggleState?>(() => pattern.CurrentToggleState) switch
            {
                ToggleState.ToggleState_On => "Element toggled; it is now on.",
                ToggleState.ToggleState_Off => "Element toggled; it is now off.",
                ToggleState.ToggleState_Indeterminate => "Element toggled; it is now indeterminate.",
                _ => "Element toggled. Its new state could not be read.",
            });
        });

    public ElementActionResult SelectElement(UiElementTarget target) =>
        Act<IUIAutomationSelectionItemPattern>(target, "uia_select", UIA_PatternIds.UIA_SelectionItemPatternId, (pattern, delivery) =>
        {
            delivery.Begin();
            pattern.Select();
            return (true, "Element selected.");
        });

    public ElementActionResult ExpandCollapseElement(UiElementTarget target, bool expand)
    {
        var isLeaf = false;
        var result = Act<IUIAutomationExpandCollapsePattern>(
            target,
            "uia_expand_collapse",
            UIA_PatternIds.UIA_ExpandCollapsePatternId,
            (pattern, delivery) =>
            {
                var description = expand ? "expanded" : "collapsed";
                switch (pattern.CurrentExpandCollapseState)
                {
                    case ExpandCollapseState.ExpandCollapseState_LeafNode:
                        isLeaf = true;
                        return (false, "The element has nothing to expand or collapse.");

                    case ExpandCollapseState.ExpandCollapseState_Expanded when expand:
                    case ExpandCollapseState.ExpandCollapseState_Collapsed when !expand:
                        return (true, $"Element was already {description}.");
                }

                delivery.Begin();
                if (expand)
                {
                    pattern.Expand();
                }
                else
                {
                    pattern.Collapse();
                }

                return (true, $"Element {description}.");
            });

        // A leaf has the pattern without supporting it in effect, and nothing was attempted.
        return isLeaf ? result with { ShouldFallbackToHardware = true } : result;
    }

    /// <param name="target">The scrollable element.</param>
    /// <param name="direction"><c>up</c>, <c>down</c>, <c>left</c> or <c>right</c>.</param>
    /// <param name="amount">Pages to scroll. A fraction is approximated by small steps of a tenth of a page.</param>
    public ElementActionResult ScrollElement(UiElementTarget target, string direction, double amount = 1.0)
    {
        const string Method = "uia_scroll";

        (bool Vertical, bool Forward)? parsed = direction?.Trim().ToLowerInvariant() switch
        {
            "up" => (true, false),
            "down" => (true, true),
            "left" => (false, false),
            "right" => (false, true),
            _ => null,
        };
        if (parsed is not var (vertical, forward))
        {
            return new ElementActionResult(false, Method, $"Unknown direction '{direction}'. Use up, down, left or right.");
        }

        if (!(amount > 0 && amount <= MaxScrollPages))
        {
            return new ElementActionResult(false, Method, $"The amount must be above 0 and at most {MaxScrollPages} pages.");
        }

        return Act<IUIAutomationScrollPattern>(target, Method, UIA_PatternIds.UIA_ScrollPatternId, (pattern, delivery) =>
        {
            if ((vertical ? pattern.CurrentVerticallyScrollable : pattern.CurrentHorizontallyScrollable) == 0)
            {
                return (false, $"The element cannot be scrolled {(vertical ? "vertically" : "horizontally")}.");
            }

            // Only informative, so failing to read it must not make callers scroll again.
            double? GetPosition() => TryUia<double?>(() =>
                vertical ? pattern.CurrentVerticalScrollPercent : pattern.CurrentHorizontalScrollPercent);

            void Scroll(ScrollAmount step, int count)
            {
                for (var i = 0; i < count; i++)
                {
                    pattern.Scroll(
                        vertical ? ScrollAmount.ScrollAmount_NoAmount : step,
                        vertical ? step : ScrollAmount.ScrollAmount_NoAmount);
                }
            }

            var before = GetPosition();
            var pages = (int)amount;
            var smallSteps = (int)Math.Round((amount - pages) * 10);
            if (pages == 0 && smallSteps == 0)
            {
                smallSteps = 1;
            }

            delivery.Begin();
            Scroll(forward ? ScrollAmount.ScrollAmount_LargeIncrement : ScrollAmount.ScrollAmount_LargeDecrement, pages);
            Scroll(
                forward ? ScrollAmount.ScrollAmount_SmallIncrement : ScrollAmount.ScrollAmount_SmallDecrement,
                smallSteps);

            return (true, before is { } from && GetPosition() is { } to
                ? string.Create(
                    CultureInfo.InvariantCulture,
                    $"Scrolled {direction}; position changed from {from:0.#}% to {to:0.#}%.")
                : $"Scrolled {direction}. The change in position could not be read.");
        });
    }

    public RectPx? RefreshBounds(UiElementTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        return RunInMta(() => ResolveElement(target) is { } element ? TryGetBounds(element) : null);
    }

    private static IUIAutomation CreateAutomation()
    {
        IUIAutomation automation;
        try
        {
            automation = new CUIAutomation8();
        }
        catch (COMException)
        {
            return new CUIAutomation();
        }

        try
        {
            var configurable = (IUIAutomation2)automation;
            configurable.ConnectionTimeout = ConnectionTimeoutMs;
            configurable.TransactionTimeout = TransactionTimeoutMs;
        }
        catch (Exception ex) when (IsUiaFailure(ex))
        {
            // Everything works with the default timeouts as well, only hung applications take longer to detect.
        }

        return automation;
    }

    private static T RunInMta<T>(Func<T> action) =>
        Thread.CurrentThread.GetApartmentState() == ApartmentState.STA
            ? Task.Run(action).GetAwaiter().GetResult()
            : action();

    /// <summary>
    /// Whether the exception is how .NET surfaces a UI Automation error. Besides <see cref="COMException"/>, some
    /// HRESULTs are mapped to regular exceptions, e.g. E_ACCESSDENIED to <see cref="UnauthorizedAccessException"/>.
    /// </summary>
    private static bool IsUiaFailure(Exception ex) =>
        ex is ExternalException
            or TimeoutException
            or InvalidOperationException
            or UnauthorizedAccessException
            or ArgumentException
            or NotImplementedException
            or NotSupportedException
            or InvalidCastException
            or NullReferenceException;

    private static T? TryUia<T>(Func<T?> read)
    {
        try
        {
            return read();
        }
        catch (Exception ex) when (IsUiaFailure(ex))
        {
            return default;
        }
    }

    private static RectPx? TryGetBounds(IUIAutomationElement element)
    {
        var bounds = TryUia(() => ToRect(element.CurrentBoundingRectangle));
        return bounds.IsEmpty ? null : bounds;
    }

    private static RectPx ToRect(tagRECT rect) =>
        new(rect.left, rect.top, rect.right - rect.left, rect.bottom - rect.top);

    private IUIAutomationCacheRequest CreateElementCache()
    {
        var cache = Automation.CreateCacheRequest();
        foreach (var property in ElementReader.Properties)
        {
            cache.AddProperty(property);
        }

        return cache;
    }

    private IUIAutomationElement GetWindowElement(long handle, IUIAutomationCacheRequest cache)
    {
        try
        {
            return Automation.ElementFromHandleBuildCache((nint)handle, cache)
                ?? throw new InvalidOperationException("No element was returned.");
        }
        catch (Exception ex) when (IsUiaFailure(ex))
        {
            throw new InvalidOperationException($"Window 0x{handle:X} cannot be inspected: {ex.Message}", ex);
        }
    }

    private IEnumerable<(IUIAutomationElement Element, long Handle)> GetTopLevelElements(IUIAutomationCacheRequest cache)
    {
        var windowCache = cache.Clone();
        windowCache.AddProperty(UIA_PropertyIds.UIA_NativeWindowHandlePropertyId);

        var windows = Automation.GetRootElement()
            .FindAllBuildCache(TreeScope.TreeScope_Children, Automation.ControlViewCondition, windowCache);
        for (var i = 0; i < windows.Length; i++)
        {
            var window = windows.GetElement(i);
            var handle = TryUia(() => (long)window.CachedNativeWindowHandle);
            if (handle != 0
                && TryUia(() => window.CachedName) != OverlayWindowName
                && TryUia(() => window.CachedClassName) != OverlayWindowName)
            {
                yield return (window, handle);
            }
        }
    }

    /// <summary>Returns false if nothing can match. <paramref name="filter"/> is null if there are no criteria.</summary>
    private bool TryCreateFilter(
        string? nameContains,
        string? controlType,
        string? automationId,
        out IUIAutomationCondition? filter)
    {
        IUIAutomationCondition? combined = null;

        void Require(IUIAutomationCondition condition) =>
            combined = Automation.CreateAndCondition(combined ?? Automation.ControlViewCondition, condition);

        filter = null;
        if (!string.IsNullOrWhiteSpace(controlType))
        {
            if (ControlTypes.GetId(controlType.Trim()) is not { } id)
            {
                return false;
            }

            Require(Automation.CreatePropertyCondition(UIA_PropertyIds.UIA_ControlTypePropertyId, id));
        }

        if (!string.IsNullOrWhiteSpace(automationId))
        {
            Require(Automation.CreatePropertyConditionEx(
                UIA_PropertyIds.UIA_AutomationIdPropertyId,
                automationId,
                PropertyConditionFlags.PropertyConditionFlags_IgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(nameContains))
        {
            Require(Automation.CreatePropertyConditionEx(
                UIA_PropertyIds.UIA_NamePropertyId,
                nameContains,
                PropertyConditionFlags.PropertyConditionFlags_IgnoreCase
                    | PropertyConditionFlags.PropertyConditionFlags_MatchSubstring));
        }

        filter = combined;
        return true;
    }

    /// <summary>Finds the live element of a target by its runtime ID, or else by looking at its last known position.</summary>
    private IUIAutomationElement? ResolveElement(UiElementTarget target)
    {
        if (target.RuntimeId is { Length: > 0 } runtimeId)
        {
            var element = TryUia(() =>
            {
                var root = target.WindowHandle != 0
                    ? Automation.ElementFromHandle((nint)target.WindowHandle)
                    : Automation.GetRootElement();
                var condition = Automation.CreatePropertyCondition(UIA_PropertyIds.UIA_RuntimeIdPropertyId, runtimeId);
                return root?.FindFirst(TreeScope.TreeScope_Subtree, condition);
            });
            if (element is not null)
            {
                return element;
            }
        }

        return target.Bounds.IsEmpty ? null : TryUia(() => HitTest(target));
    }

    /// <summary>
    /// Looks for the target at its last known position. Some applications recreate their elements, which changes the
    /// runtime IDs. Only an equivalent element of the same process is accepted, as anything could be there by now.
    /// </summary>
    private IUIAutomationElement? HitTest(UiElementTarget target)
    {
        Win32Api.GetWindowThreadProcessId((nint)target.WindowHandle, out var processId);
        if (processId == 0)
        {
            return null;
        }

        var walker = Automation.ControlViewWalker;
        var center = target.Bounds.Center;
        var element = Automation.ElementFromPoint(new tagPOINT { x = center.X, y = center.Y });
        for (var i = 0; element is not null && i <= MaxHitTestAncestors; i++)
        {
            if (element.CurrentProcessId == (int)processId
                && ControlTypes.GetName(element.CurrentControlType) == target.ControlType
                && (element.CurrentName ?? string.Empty) == target.Name)
            {
                return element;
            }

            element = walker.GetParentElement(element);
        }

        return null;
    }

    /// <summary>
    /// Resolves the target and runs <paramref name="action"/> with the given control pattern. The action must call
    /// <see cref="ActionDelivery.Begin"/> right before it changes anything. Falling back to hardware input is only
    /// suggested if the element lacks the pattern, as any other failure would make that useless or repeat the action.
    /// </summary>
    private ElementActionResult Act<TPattern>(
        UiElementTarget target,
        string method,
        int patternId,
        Func<TPattern, ActionDelivery, (bool Success, string Message)> action)
        where TPattern : class
    {
        ArgumentNullException.ThrowIfNull(target);

        return RunInMta(() =>
        {
            if (ResolveElement(target) is not { } element)
            {
                return new ElementActionResult(false, method, Win32Api.IsHungAppWindow((nint)target.WindowHandle)
                    ? "The application is not responding. The action was not performed."
                    : "The element no longer exists. Take a new snapshot.");
            }

            var bounds = TryGetBounds(element);
            var delivery = new ActionDelivery();
            try
            {
                if (element.CurrentIsEnabled == 0)
                {
                    return new ElementActionResult(false, method, "The element is disabled.", bounds);
                }

                if (element.GetCurrentPattern(patternId) is not TPattern pattern)
                {
                    return new ElementActionResult(
                        false,
                        method,
                        "Element does not support this action through UI Automation.",
                        bounds,
                        ShouldFallbackToHardware: true);
                }

                var task = Task.Run(() => action(pattern, delivery));
                if (Task.WaitAny([task], ActionTimeout) < 0)
                {
                    return TimedOut();
                }

                var (success, message) = task.GetAwaiter().GetResult();

                // The action may have moved the element, or removed it, in which case the old bounds are all we have.
                return new ElementActionResult(success, method, message, TryGetBounds(element) ?? bounds);
            }
            catch (Exception ex) when (ex.HResult == TimeoutHResult)
            {
                return TimedOut();
            }
            catch (Exception ex) when (ex.HResult == ElementGoneHResult)
            {
                return new ElementActionResult(
                    false,
                    method,
                    delivery.TryAbandon()
                        ? "The element no longer exists. Take a new snapshot."
                        : "The element disappeared during the action, which may have worked. Verify the result.",
                    bounds);
            }
            catch (Exception ex) when (IsUiaFailure(ex))
            {
                return new ElementActionResult(false, method, $"UI Automation error: {ex.Message}", bounds);
            }

            // An application that responded until the action was delivered is most likely busy handling it, e.g. by
            // showing a modal dialog. Reporting a failure would make callers repeat the action by other means.
            ElementActionResult TimedOut() => delivery.TryAbandon()
                ? new ElementActionResult(
                    false, method, "The application is not responding. The action was not performed.", bounds)
                : new ElementActionResult(
                    true,
                    method,
                    "The action was delivered, but the application is still handling it. It may be showing a dialog. "
                        + "Verify the result.",
                    bounds);
        });
    }

    /// <summary>
    /// Settles whether an action was started before its caller stopped waiting, so that an action reported as not
    /// performed cannot still happen later.
    /// </summary>
    private sealed class ActionDelivery
    {
        private const int Pending = 0;
        private const int Begun = 1;
        private const int Abandoned = 2;

        private int _state = Pending;

        /// <exception cref="TimeoutException">The caller has given up already.</exception>
        public void Begin()
        {
            if (Interlocked.CompareExchange(ref _state, Begun, Pending) == Abandoned)
            {
                throw new TimeoutException();
            }
        }

        /// <summary>Prevents the action from starting. Returns false if it has started already.</summary>
        public bool TryAbandon() => Interlocked.CompareExchange(ref _state, Abandoned, Pending) != Begun;
    }

    /// <summary>Converts cached UI Automation elements to models.</summary>
    private static class ElementReader
    {
        private static readonly (int PropertyId, string Name)[] Patterns =
        [
            (UIA_PropertyIds.UIA_IsInvokePatternAvailablePropertyId, "Invoke"),
            (UIA_PropertyIds.UIA_IsValuePatternAvailablePropertyId, "Value"),
            (UIA_PropertyIds.UIA_IsTogglePatternAvailablePropertyId, "Toggle"),
            (UIA_PropertyIds.UIA_IsSelectionItemPatternAvailablePropertyId, "SelectionItem"),
            (UIA_PropertyIds.UIA_IsExpandCollapsePatternAvailablePropertyId, "ExpandCollapse"),
            (UIA_PropertyIds.UIA_IsScrollPatternAvailablePropertyId, "Scroll"),
            (UIA_PropertyIds.UIA_IsTextPatternAvailablePropertyId, "Text"),
        ];

        /// <summary>The properties that must be cached on elements passed to this class.</summary>
        public static readonly int[] Properties =
        [
            UIA_PropertyIds.UIA_NamePropertyId,
            UIA_PropertyIds.UIA_ControlTypePropertyId,
            UIA_PropertyIds.UIA_AutomationIdPropertyId,
            UIA_PropertyIds.UIA_ClassNamePropertyId,
            UIA_PropertyIds.UIA_BoundingRectanglePropertyId,
            UIA_PropertyIds.UIA_IsEnabledPropertyId,
            UIA_PropertyIds.UIA_IsOffscreenPropertyId,
            UIA_PropertyIds.UIA_HasKeyboardFocusPropertyId,
            UIA_PropertyIds.UIA_RuntimeIdPropertyId,
            UIA_PropertyIds.UIA_ValueValuePropertyId,
            UIA_PropertyIds.UIA_ToggleToggleStatePropertyId,
            UIA_PropertyIds.UIA_SelectionItemIsSelectedPropertyId,
            .. Patterns.Select(p => p.PropertyId),
        ];

        /// <param name="element">An element with cached <see cref="Properties"/>.</param>
        /// <param name="refId">The ref to assign.</param>
        /// <param name="windowHandle">The window that contains the element.</param>
        /// <param name="children">The node's children. The caller may still add to the list afterwards.</param>
        public static (UiElementNode Node, UiElementTarget Target) Read(
            IUIAutomationElement element,
            string refId,
            long windowHandle,
            IReadOnlyList<UiElementNode> children)
        {
            string GetString(int propertyId) => Get(element, propertyId) as string ?? string.Empty;

            var patterns = Patterns.Where(p => Get(element, p.PropertyId) is true).Select(p => p.Name).ToArray();
            var name = GetString(UIA_PropertyIds.UIA_NamePropertyId);
            var controlType = ControlTypes.GetName(Get(element, UIA_PropertyIds.UIA_ControlTypePropertyId) as int? ?? 0);
            var bounds = TryUia(() => ToRect(element.CachedBoundingRectangle));

            // Without the respective pattern, these properties return a default that says nothing about the element.
            var value = patterns.Contains("Value") ? GetString(UIA_PropertyIds.UIA_ValueValuePropertyId) : null;
            bool? isSelected = patterns.Contains("SelectionItem")
                ? Get(element, UIA_PropertyIds.UIA_SelectionItemIsSelectedPropertyId) as bool?
                : null;
            bool? isToggled = patterns.Contains("Toggle")
                ? (ToggleState?)(Get(element, UIA_PropertyIds.UIA_ToggleToggleStatePropertyId) as int?) switch
                {
                    ToggleState.ToggleState_On => true,
                    ToggleState.ToggleState_Off => false,
                    _ => null,
                }
                : null;

            var node = new UiElementNode(
                refId,
                controlType,
                name,
                GetString(UIA_PropertyIds.UIA_AutomationIdPropertyId),
                GetString(UIA_PropertyIds.UIA_ClassNamePropertyId),
                value,
                bounds,
                IsEnabled: Get(element, UIA_PropertyIds.UIA_IsEnabledPropertyId) is true,
                IsOffscreen: Get(element, UIA_PropertyIds.UIA_IsOffscreenPropertyId) is true,
                IsFocused: Get(element, UIA_PropertyIds.UIA_HasKeyboardFocusPropertyId) is true,
                isToggled,
                isSelected,
                patterns,
                children);
            var target = new UiElementTarget(
                refId,
                windowHandle,
                Get(element, UIA_PropertyIds.UIA_RuntimeIdPropertyId) as int[] ?? [],
                bounds,
                name,
                controlType,
                patterns,
                DateTimeOffset.UtcNow);
            return (node, target);
        }

        private static object? Get(IUIAutomationElement element, int propertyId) =>
            TryUia(() => element.GetCachedPropertyValue(propertyId));
    }

    /// <summary>
    /// Walks an element tree in depth-first order, assigning sequential refs. Elements that are left out are replaced by
    /// their children, which then count as children of the nearest element that is included.
    /// </summary>
    private sealed class TreeWalk(
        IUIAutomationTreeWalker walker,
        IUIAutomationCacheRequest cache,
        string refPrefix,
        int maxDepth,
        int maxNodes,
        bool includeOffscreen)
    {
        // Left out elements do not count towards maxDepth, so limit by how much the real depth can exceed it.
        private const int MaxExtraRawDepth = 40;

        // Left out elements cost a call each as well, so bound them too: lists can have thousands of offscreen items.
        private readonly long _maxVisited = Math.Max(2000, maxNodes * 10L);
        private readonly long _maxRawDepth = (long)maxDepth + MaxExtraRawDepth;
        private long _visited;
        private long _windowHandle;

        public List<UiElementTarget> Targets { get; } = [];

        /// <summary>Whether elements are missing because of a limit or because they could not be read.</summary>
        public bool Truncated { get; private set; }

        /// <summary>Walks the tree below the given element, which itself is always included.</summary>
        public UiElementNode Run(IUIAutomationElement root, long windowHandle)
        {
            _windowHandle = windowHandle;
            var (node, target, children) = Read(root);
            Targets.Add(target);
            VisitChildren(root, children, depth: 0, rawDepth: 0);
            return node;
        }

        private void VisitChildren(IUIAutomationElement parent, List<UiElementNode> siblings, int depth, int rawDepth)
        {
            if (depth >= maxDepth)
            {
                // Only look for children while the answer still matters.
                Truncated = Truncated || Next(() => walker.GetFirstChildElement(parent)) is not null;
                return;
            }

            VisitSiblings(GetFirstChild(parent), siblings, depth, rawDepth);
        }

        /// <summary>Adds <paramref name="child"/> and the elements after it to <paramref name="siblings"/>.</summary>
        private void VisitSiblings(IUIAutomationElement? child, List<UiElementNode> siblings, int depth, int rawDepth)
        {
            while (child is not null)
            {
                if (rawDepth >= _maxRawDepth || Targets.Count >= maxNodes || ++_visited > _maxVisited)
                {
                    Truncated = true;
                    return;
                }

                var (node, target, children) = Read(child);
                if (!includeOffscreen && node.IsOffscreen)
                {
                    if (MayHaveVisibleChildren(node))
                    {
                        VisitSiblings(GetFirstChild(child), siblings, depth, rawDepth + 1);
                    }
                }
                else if (IsEmptyWrapper(node)
                    && GetFirstChild(child) is var grandchild
                    && (grandchild is not null || !node.Patterns.Contains("Text")))
                {
                    VisitSiblings(grandchild, siblings, depth, rawDepth + 1);
                }
                else
                {
                    Targets.Add(target);
                    siblings.Add(node);
                    VisitChildren(child, children, depth + 1, rawDepth + 1);
                }

                var current = child;
                child = Next(() => walker.GetNextSiblingElementBuildCache(current, cache));
            }
        }

        private (UiElementNode Node, UiElementTarget Target, List<UiElementNode> Children) Read(
            IUIAutomationElement element)
        {
            var children = new List<UiElementNode>();
            var (node, target) =
                ElementReader.Read(element, $"{refPrefix}{Targets.Count + 1}", _windowHandle, children);
            return (node, target, children);
        }

        /// <summary>
        /// Whether the element only exists for layout. Browser-based applications nest dozens of these. One that has
        /// text but no children is kept by the caller, as it is the only way to read that text.
        /// </summary>
        private static bool IsEmptyWrapper(UiElementNode node) =>
            node.ControlType is "Pane" or "Group" or "Custom"
            && string.IsNullOrWhiteSpace(node.Name)
            && string.IsNullOrWhiteSpace(node.AutomationId)
            && string.IsNullOrEmpty(node.Value)
            && !node.IsFocused
            && node.Patterns.All(p => p == "Text");

        /// <summary>
        /// Containers can be reported as offscreen although some of their content is visible, e.g. the scrolled out parent
        /// of a tree item. Simple elements and list items contain their content, so do not spend calls on those unless
        /// they have no area of their own.
        /// </summary>
        private static bool MayHaveVisibleChildren(UiElementNode node) =>
            node.Bounds.IsEmpty
            || node.ControlType is not ("Button" or "CheckBox" or "Edit" or "Hyperlink" or "Image" or "ListItem"
                or "ProgressBar" or "RadioButton" or "ScrollBar" or "Slider" or "Spinner" or "Text" or "ToolTip"
                or "Thumb" or "DataItem" or "SplitButton" or "HeaderItem" or "Separator");

        private IUIAutomationElement? GetFirstChild(IUIAutomationElement element) =>
            Next(() => walker.GetFirstChildElementBuildCache(element, cache));

        private IUIAutomationElement? Next(Func<IUIAutomationElement?> move)
        {
            try
            {
                return move();
            }
            catch (Exception ex) when (IsUiaFailure(ex))
            {
                // The element disappeared while walking, so the rest of this branch is unknown.
                Truncated = true;
                return null;
            }
        }
    }

    /// <summary>Readable names of the UI Automation control types.</summary>
    private static class ControlTypes
    {
        private const int FirstId = UIA_ControlTypeIds.UIA_ButtonControlTypeId;

        // In ID order, starting at FirstId.
        private static readonly string[] Names =
        [
            "Button", "Calendar", "CheckBox", "ComboBox", "Edit", "Hyperlink", "Image", "ListItem", "List", "Menu",
            "MenuBar", "MenuItem", "ProgressBar", "RadioButton", "ScrollBar", "Slider", "Spinner", "StatusBar", "Tab",
            "TabItem", "Text", "ToolBar", "ToolTip", "Tree", "TreeItem", "Custom", "Group", "Thumb", "DataGrid",
            "DataItem", "Document", "SplitButton", "Window", "Pane", "Header", "HeaderItem", "Table", "TitleBar",
            "Separator", "SemanticZoom", "AppBar",
        ];

        public static string GetName(int id) =>
            id >= FirstId && id < FirstId + Names.Length ? Names[id - FirstId] : "Unknown";

        public static int? GetId(string name)
        {
            var index = Array.FindIndex(Names, n => n.Equals(name, StringComparison.OrdinalIgnoreCase));
            return index < 0 ? null : FirstId + index;
        }
    }
}
