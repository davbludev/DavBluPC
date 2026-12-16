namespace DavBluPC.Core.Models;

public enum MouseButtonKind { Left, Right, Middle }

public enum WindowActionKind { Focus, Minimize, Maximize, Restore, Close }

public enum InputExecutionMode { Auto, UiaOnly, HardwareOnly }

public sealed record ElementActionResult(
    bool Success,
    string MethodUsed,
    string Message,
    RectPx? TargetBounds = null,
    bool ShouldFallbackToHardware = false);
