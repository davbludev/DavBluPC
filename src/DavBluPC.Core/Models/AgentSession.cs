using System.Text.Json.Serialization;

namespace DavBluPC.Core.Models;

/// <summary>A short-lived visual effect (e.g. a click ripple) drawn at an agent's cursor.</summary>
public sealed record AgentCursorEffect(
    Guid Id,
    PointPx Position,
    string EffectType,
    DateTimeOffset CreatedAtUtc,
    int DurationMs = 450);

/// <summary>
/// Immutable snapshot of a connected agent. The cursor moves from (<see cref="CursorX"/>, <see cref="CursorY"/>),
/// where the latest move started, to (<see cref="TargetX"/>, <see cref="TargetY"/>).
/// </summary>
public sealed record AgentState(
    string AgentId,
    string Name,
    string ColorHex,
    double CursorX,
    double CursorY,
    double TargetX,
    double TargetY,
    string? CurrentAction,
    RectPx? HighlightBounds,
    DateTimeOffset ConnectedAtUtc,
    DateTimeOffset LastActivityUtc,
    bool IsBusy,
    AgentCursorEffect? LastEffect,
    bool HasCursorPosition = true,
    [property: JsonIgnore] long CursorVersion = 0,
    RectPx? ActiveBounds = null,
    bool ActiveAllMonitors = false,
    [property: JsonIgnore] long ActivityVersion = 0);
