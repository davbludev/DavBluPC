using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace DavBluPC.Mcp.Protocol;

public sealed record JsonRpcRequest
{
    [JsonPropertyName("jsonrpc")]
    public string? Jsonrpc { get; init; }

    [JsonPropertyName("id"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? Id { get; init; }

    [JsonPropertyName("method")]
    public string? Method { get; init; }

    [JsonPropertyName("params"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? Params { get; init; }
}

public sealed record JsonRpcResponse
{
    [JsonPropertyName("jsonrpc")]
    public string Jsonrpc => "2.0";

    [JsonPropertyName("id")]
    public JsonElement? Id { get; init; }

    [JsonPropertyName("result"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public object? Result { get; init; }

    [JsonPropertyName("error"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonRpcError? Error { get; init; }
}

public sealed record JsonRpcError(
    [property: JsonPropertyName("code")] int Code,
    [property: JsonPropertyName("message")] string Message,
    [property: JsonPropertyName("data"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] object? Data = null);

public sealed record McpToolDefinition(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("description")] string Description,
    [property: JsonPropertyName("inputSchema")] JsonObject InputSchema);

public sealed record McpContentBlock
{
    private McpContentBlock(string type) => Type = type;

    [JsonPropertyName("type")]
    public string Type { get; }

    [JsonPropertyName("text"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TextContent { get; private init; }

    [JsonPropertyName("data"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Data { get; private init; }

    [JsonPropertyName("mimeType"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? MimeType { get; private init; }

    public static McpContentBlock Text(string text) => new("text") { TextContent = text };

    public static McpContentBlock Image(string base64Data, string mimeType = "image/png") =>
        new("image") { Data = base64Data, MimeType = mimeType };
}

public sealed record McpToolCallResult(
    [property: JsonPropertyName("content")] IReadOnlyList<McpContentBlock> Content,
    [property: JsonPropertyName("isError")] bool IsError)
{
    public static McpToolCallResult Ok(string text) => new([McpContentBlock.Text(text)], false);

    public static McpToolCallResult OkImage(byte[] pngBytes, string caption) =>
        new([McpContentBlock.Image(Convert.ToBase64String(pngBytes)), McpContentBlock.Text(caption)], false);

    public static McpToolCallResult Error(string message) => new([McpContentBlock.Text(message)], true);
}
