using DavBluPC.Core.Models;

namespace DavBluPC.Core.Interfaces;

/// <summary>Synthesizes mouse/keyboard input and accesses the clipboard. Coordinates are physical pixels.</summary>
public interface IInputService
{
    PointPx GetCursorPosition();

    void MoveMouse(int x, int y);

    void ClickMouse(
        int x,
        int y,
        MouseButtonKind button = MouseButtonKind.Left,
        int clickCount = 1,
        bool restoreCursor = true,
        CancellationToken cancellationToken = default);

    void MouseDown(int x, int y, MouseButtonKind button = MouseButtonKind.Left);

    void MouseUp(int x, int y, MouseButtonKind button = MouseButtonKind.Left);

    void DragMouse(
        int fromX,
        int fromY,
        int toX,
        int toY,
        MouseButtonKind button = MouseButtonKind.Left,
        int durationMs = 250,
        bool restoreCursor = true,
        CancellationToken cancellationToken = default);

    void ScrollMouse(int x, int y, int deltaY, int deltaX = 0, bool restoreCursor = true);

    void TypeText(string text, int delayBetweenCharsMs = 0, CancellationToken cancellationToken = default);

    void PressKey(string key);

    void KeyDown(string key);

    void KeyUp(string key);

    void Hotkey(IReadOnlyList<string> keys);

    void ReleaseAllHeldInputs();

    string? GetClipboardText();

    void SetClipboardText(string text);
}
