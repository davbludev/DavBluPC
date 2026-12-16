using System.Globalization;
using System.Text;

namespace DavBluPC.Core.Models;

public sealed record UiElementNode(
    string RefId,
    string ControlType,
    string Name,
    string AutomationId,
    string ClassName,
    string? Value,
    RectPx Bounds,
    bool IsEnabled,
    bool IsOffscreen,
    bool IsFocused,
    bool? IsToggled,
    bool? IsSelected,
    IReadOnlyList<string> Patterns,
    IReadOnlyList<UiElementNode> Children);

public sealed record UiElementTarget(
    string RefId,
    long WindowHandle,
    int[] RuntimeId,
    RectPx Bounds,
    string Name,
    string ControlType,
    IReadOnlyList<string> Patterns,
    DateTimeOffset CapturedAtUtc);

public sealed record UiTreeSnapshot(
    WindowInfo Window,
    UiElementNode Root,
    int TotalNodes,
    bool Truncated,
    DateTimeOffset CapturedAtUtc);

/// <summary>Renders UI Automation snapshots as compact plain text for LLM consumption.</summary>
public static class UiTreeFormatter
{
    private const int MaxValueLength = 80;

    // Names of text/document elements can hold whole paragraphs, so they get a (more generous) cap as well.
    private const int MaxNameLength = 200;

    private const int IndentWidth = 2;

    public static string Format(UiTreeSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var sb = new StringBuilder();
        var window = snapshot.Window;

        sb.Append("Window ");
        AppendQuoted(sb, window.Title, MaxNameLength);
        sb.Append(
            CultureInfo.InvariantCulture,
            $" process={window.ProcessName} pid={window.ProcessId} hwnd=0x{window.Handle:X} ");
        AppendBounds(sb, window.Bounds);
        sb.Append(CultureInfo.InvariantCulture, $" nodes={snapshot.TotalNodes}");
        if (snapshot.Truncated)
        {
            sb.Append(" (truncated)");
        }

        AppendTree(sb, snapshot.Root, depth: 0);
        return sb.ToString();
    }

    /// <summary>Formats each node on its own line, without indentation and ignoring children.</summary>
    public static string FormatFlatList(IReadOnlyList<UiElementNode> nodes)
    {
        ArgumentNullException.ThrowIfNull(nodes);

        var sb = new StringBuilder();
        foreach (var node in nodes)
        {
            if (sb.Length > 0)
            {
                sb.Append('\n');
            }

            AppendNode(sb, node);
        }

        return sb.ToString();
    }

    private static void AppendTree(StringBuilder sb, UiElementNode node, int depth)
    {
        sb.Append('\n').Append(' ', depth * IndentWidth);
        AppendNode(sb, node);

        foreach (var child in node.Children)
        {
            AppendTree(sb, child, depth + 1);
        }
    }

    private static void AppendNode(StringBuilder sb, UiElementNode node)
    {
        sb.Append('[').Append(node.RefId).Append("] ").Append(node.ControlType).Append(' ');
        AppendQuoted(sb, node.Name, MaxNameLength);

        if (!string.IsNullOrEmpty(node.AutomationId))
        {
            sb.Append(" id=");
            AppendQuoted(sb, node.AutomationId, int.MaxValue);
        }

        if (!string.IsNullOrEmpty(node.Value))
        {
            sb.Append(" val=");
            AppendQuoted(sb, node.Value, MaxValueLength);
        }

        if (node.Patterns.Count > 0)
        {
            sb.Append(" [").AppendJoin(',', node.Patterns).Append(']');
        }

        if (!node.IsEnabled)
        {
            sb.Append(" disabled");
        }

        if (node.IsOffscreen)
        {
            sb.Append(" offscreen");
        }

        if (node.IsFocused)
        {
            sb.Append(" focused");
        }

        if (node.IsToggled is { } toggled)
        {
            sb.Append(toggled ? " checked" : " unchecked");
        }

        if (node.IsSelected == true)
        {
            sb.Append(" selected");
        }

        sb.Append(' ');
        AppendBounds(sb, node.Bounds);
    }

    private static void AppendBounds(StringBuilder sb, RectPx bounds) =>
        sb.Append(CultureInfo.InvariantCulture, $"({bounds.X},{bounds.Y} {bounds.Width}x{bounds.Height})");

    /// <summary>
    /// Appends <paramref name="text"/> in quotes on a single line: whitespace/control runs collapse to one space,
    /// embedded quotes are escaped, and text beyond <paramref name="maxLength"/> characters becomes an ellipsis.
    /// </summary>
    private static void AppendQuoted(StringBuilder sb, string? text, int maxLength)
    {
        sb.Append('"');

        var written = 0;
        var pendingSpace = false;
        var remaining = text.AsSpan();

        while (!remaining.IsEmpty)
        {
            var c = remaining[0];
            if (char.IsWhiteSpace(c) || char.IsControl(c))
            {
                pendingSpace = written > 0;
                remaining = remaining[1..];
                continue;
            }

            // Keep surrogate pairs together so truncation never emits half a character.
            var length = remaining.Length > 1 && char.IsSurrogatePair(c, remaining[1]) ? 2 : 1;
            if (written + length + (pendingSpace ? 1 : 0) > maxLength)
            {
                sb.Append('…');
                break;
            }

            if (pendingSpace)
            {
                sb.Append(' ');
                written++;
                pendingSpace = false;
            }

            if (c == '"')
            {
                sb.Append('\\');
            }

            sb.Append(remaining[..length]);
            written += length;
            remaining = remaining[length..];
        }

        sb.Append('"');
    }
}
