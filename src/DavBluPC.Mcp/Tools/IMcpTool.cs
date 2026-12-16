using System.Text.Json;
using System.Text.Json.Nodes;
using DavBluPC.Mcp.Protocol;

namespace DavBluPC.Mcp.Tools;

public sealed record ToolExecutionContext(string AgentId, string AgentName, CancellationToken CancellationToken);

public interface IMcpTool
{
    McpToolDefinition Definition { get; }

    Task<McpToolCallResult> ExecuteAsync(JsonElement? arguments, ToolExecutionContext context);
}

public static class JsonArgHelper
{
    private static JsonElement? Read(JsonElement? args, string name)
    {
        if (args is null or { ValueKind: JsonValueKind.Null })
        {
            return null;
        }

        if (args.Value.ValueKind != JsonValueKind.Object)
        {
            throw new ArgumentException("Tool arguments must be an object.");
        }

        return args.Value.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null
            ? value : null;
    }

    private static ArgumentException Missing(string name) => new($"Missing required argument '{name}'.");

    private static ArgumentException Invalid(string name, string type) =>
        new($"Argument '{name}' must be {type}.");

    public static string? GetString(this JsonElement? args, string name, string? defaultValue = null) =>
        Read(args, name) switch
        {
            null => defaultValue,
            { ValueKind: JsonValueKind.String } value => value.GetString(),
            _ => throw Invalid(name, "a string")
        };

    public static string RequiredString(this JsonElement? args, string name, bool allowEmpty = false)
    {
        var text = args.GetString(name) ?? throw Missing(name);
        return allowEmpty || !string.IsNullOrWhiteSpace(text) ? text : throw Invalid(name, "a nonempty string");
    }

    public static int GetInt(this JsonElement? args, string name, int? defaultValue = null,
        int min = int.MinValue, int max = int.MaxValue)
    {
        if (Read(args, name) is not { } value)
        {
            return defaultValue ?? throw Missing(name);
        }
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var number))
        {
            throw Invalid(name, "an integer");
        }
        return number >= min && number <= max ? number : throw Invalid(name, $"between {min} and {max}");
    }

    public static long? GetLong(this JsonElement? args, string name, bool required = false) =>
        Read(args, name) switch
        {
            null => required ? throw Missing(name) : null,
            { ValueKind: JsonValueKind.Number } value when value.TryGetInt64(out var number) => number,
            _ => throw Invalid(name, "a 64-bit integer")
        };

    public static double GetDouble(this JsonElement? args, string name, double? defaultValue = null) =>
        Read(args, name) switch
        {
            null => defaultValue ?? throw Missing(name),
            { ValueKind: JsonValueKind.Number } value when value.TryGetDouble(out var number)
                && double.IsFinite(number) => number,
            _ => throw Invalid(name, "a finite number")
        };

    public static bool GetBool(this JsonElement? args, string name, bool? defaultValue = null) =>
        Read(args, name) switch
        {
            null => defaultValue ?? throw Missing(name),
            { ValueKind: JsonValueKind.True } => true,
            { ValueKind: JsonValueKind.False } => false,
            _ => throw Invalid(name, "a boolean")
        };

    public static string[] GetStringArray(this JsonElement? args, string name)
    {
        var array = Read(args, name) ?? throw Missing(name);
        if (array.ValueKind != JsonValueKind.Array || array.GetArrayLength() == 0)
        {
            throw Invalid(name, "a nonempty array of strings");
        }

        return array.EnumerateArray().Select(item =>
            item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString())
                ? item.GetString()! : throw Invalid(name, "an array of nonempty strings")).ToArray();
    }
}

internal sealed record ToolParameter(string Name, JsonObject Schema, bool Required);

internal static class ToolSchema
{
    public static ToolParameter Str(string name, bool required = true, string? description = null)
    {
        var schema = new JsonObject { ["type"] = "string" };
        if (description != null) schema["description"] = description;
        return new(name, schema, required);
    }

    public static ToolParameter Choice(string name, string? fallback, params string[] choices)
    {
        var schema = new JsonObject { ["type"] = "string", ["enum"] = JsonSerializer.SerializeToNode(choices) };
        if (fallback != null) schema["default"] = fallback;
        return new(name, schema, fallback == null);
    }

    public static ToolParameter Int(string name, int? fallback = null, int? min = null, int? max = null,
        bool required = true)
    {
        var schema = new JsonObject { ["type"] = "integer" };
        if (fallback.HasValue) schema["default"] = fallback.Value;
        if (min.HasValue) schema["minimum"] = min.Value;
        if (max.HasValue) schema["maximum"] = max.Value;
        return new(name, schema, required && !fallback.HasValue);
    }

    public static ToolParameter Bool(string name, bool fallback) =>
        new(name, new JsonObject { ["type"] = "boolean", ["default"] = fallback }, false);

    public static McpToolDefinition Define(string name, string description, params ToolParameter[] parameters)
    {
        var properties = new JsonObject();
        var required = new JsonArray();
        foreach (var parameter in parameters)
        {
            properties.Add(parameter.Name, parameter.Schema);
            if (parameter.Required) required.Add(parameter.Name);
        }

        return new(name, description, new JsonObject
        {
            ["type"] = "object",
            ["properties"] = properties,
            ["required"] = required,
            ["additionalProperties"] = false
        });
    }
}

internal abstract class SyncTool(McpToolDefinition definition) : IMcpTool
{
    public McpToolDefinition Definition { get; } = definition;

    public Task<McpToolCallResult> ExecuteAsync(JsonElement? arguments, ToolExecutionContext context) =>
        Task.FromResult(Execute(arguments, context));

    protected abstract McpToolCallResult Execute(JsonElement? args, ToolExecutionContext context);

    protected static McpToolCallResult Json(object value) =>
        McpToolCallResult.Ok(JsonSerializer.Serialize(value, JsonSerializerOptions.Web));
}
