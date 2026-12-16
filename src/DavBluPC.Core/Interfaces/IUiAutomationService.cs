using DavBluPC.Core.Models;

namespace DavBluPC.Core.Interfaces;

/// <summary>Inspects UI elements and acts on them through UI Automation.</summary>
public interface IUiAutomationService
{
    UiTreeSnapshot GetUiTree(
        long? windowHandle,
        int maxDepth,
        int maxNodes,
        bool includeOffscreen,
        out IReadOnlyList<UiElementTarget> targets);

    IReadOnlyList<UiElementNode> FindElements(
        long? windowHandle,
        string? nameContains,
        string? controlType,
        string? automationId,
        int maxResults,
        out IReadOnlyList<UiElementTarget> targets);

    string? ReadElementText(UiElementTarget target);

    ElementActionResult InvokeElement(UiElementTarget target);

    ElementActionResult SetElementValue(UiElementTarget target, string value);

    ElementActionResult ToggleElement(UiElementTarget target);

    ElementActionResult SelectElement(UiElementTarget target);

    ElementActionResult ExpandCollapseElement(UiElementTarget target, bool expand);

    ElementActionResult ScrollElement(UiElementTarget target, string direction, double amount = 1.0);

    /// <summary>Returns the element's current bounds, or null if they cannot be determined.</summary>
    RectPx? RefreshBounds(UiElementTarget target);
}
