namespace DavBluPC.Core.Models;

public sealed record AuditEvent(
    DateTimeOffset TimestampUtc,
    string AgentId,
    string AgentName,
    string ToolName,
    string Summary,
    bool Success,
    string? Error = null);
