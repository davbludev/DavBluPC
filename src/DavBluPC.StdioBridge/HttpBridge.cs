using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.ServerSentEvents;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DavBluPC.StdioBridge;

/// <summary>Forwards newline-delimited JSON-RPC messages to an MCP Streamable HTTP endpoint and writes back the replies.</summary>
internal sealed class HttpBridge : IDisposable
{
    private const string SessionHeader = "Mcp-Session-Id";
    private const string ProtocolVersionHeader = "MCP-Protocol-Version";
    private const int ParseErrorCode = -32700;
    private const int TransportErrorCode = -32000;

    private static readonly TimeSpan DrainTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan CloseSessionTimeout = TimeSpan.FromSeconds(1.5);
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    // DeepEquals compares decoded strings ordinally and numbers by value, preserving the ID type.
    private static readonly IEqualityComparer<JsonElement> IdComparer = EqualityComparer<JsonElement>.Create(
        JsonElement.DeepEquals, id => id.ValueKind switch
        {
            JsonValueKind.String => StringComparer.Ordinal.GetHashCode(id.GetString()!),
            JsonValueKind.Number => id.GetDouble().GetHashCode(),
            _ => (int)id.ValueKind
        });

    private readonly Uri _endpoint;
    private readonly HttpClient _http;
    private readonly StreamReader _input;
    private readonly StreamWriter _output;
    private readonly SemaphoreSlim _outputLock = new(1, 1);
    private readonly ConcurrentDictionary<Task, byte> _pending = new();

    private volatile string? _sessionId;
    private volatile string? _protocolVersion;

    public HttpBridge(Uri endpoint, string? token, Stream input, Stream output)
    {
        _endpoint = endpoint;
        _input = new StreamReader(input, Utf8NoBom);
        _output = new StreamWriter(output, Utf8NoBom) { AutoFlush = true, NewLine = "\n" };

        _http = new HttpClient(new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(5),
            AllowAutoRedirect = false,
            UseProxy = !endpoint.IsLoopback,
        })
        {
            // Tool calls may legitimately run for a long time; the client decides when to cancel them.
            Timeout = Timeout.InfiniteTimeSpan,
        };

        if (!string.IsNullOrWhiteSpace(token))
        {
            _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.Trim());
        }
    }

    /// <summary>Runs until the input ends or <paramref name="ct"/> is cancelled, then closes the HTTP session.</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            // A blocked read of stdin cannot be cancelled, hence WaitAsync.
            while (await Task.Run(() => _input.ReadLineAsync(), stop.Token).WaitAsync(stop.Token).ConfigureAwait(false) is { } line)
            {
                if (!string.IsNullOrWhiteSpace(line))
                {
                    await DispatchAsync(line, stop).ConfigureAwait(false);
                }
            }

            // Requests piped in before EOF still deserve their answer, as long as it arrives promptly.
            await Task.WhenAll(_pending.Keys).WaitAsync(DrainTimeout, stop.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException or IOException)
        {
            // Shutdown was requested, the drain took too long, or the client closed its end of a pipe.
        }
        finally
        {
            await stop.CancelAsync().ConfigureAwait(false);
            await CloseSessionAsync().ConfigureAwait(false);
        }
    }

    public void Dispose() => _http.Dispose();

    private async Task DispatchAsync(string line, CancellationTokenSource stop)
    {
        Message message;
        try
        {
            message = Message.Parse(line);
        }
        catch (JsonException ex)
        {
            await WriteErrorAsync(null, ParseErrorCode, $"Parse error: {ex.Message}", stop.Token).ConfigureAwait(false);
            return;
        }

        var forwarding = ForwardAsync(line, message, stop);

        // "initialize" yields the session ID that all later messages need, and notifications have to keep their position
        // relative to the requests that follow. Other requests run concurrently so that a slow tool call does not block
        // pings or the notification that cancels it.
        if (message.IsInitialize || message.RequestIds.Count == 0)
        {
            await forwarding.ConfigureAwait(false);
            return;
        }

        _pending.TryAdd(forwarding, 0);
        _ = forwarding.ContinueWith(
            task => _pending.TryRemove(task, out _),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private async Task ForwardAsync(string line, Message message, CancellationTokenSource stop)
    {
        // Every request must be answered exactly once, otherwise the client would wait forever.
        var unanswered = new HashSet<JsonElement>(message.RequestIds, IdComparer);
        string failure;

        try
        {
            try
            {
                failure = await PostAsync(line, message, unanswered, stop.Token).ConfigureAwait(false);
            }
            catch (HttpRequestException ex)
            {
                failure = $"DavBluPC is not reachable at {_endpoint}: {ex.Message}";
            }
            catch (OperationCanceledException) when (!stop.IsCancellationRequested)
            {
                failure = $"The HTTP request to {_endpoint} timed out.";
            }
            catch (JsonException ex)
            {
                failure = $"The server at {_endpoint} did not answer with valid JSON: {ex.Message}";
            }

            if (message.RequestIds.Count == 0 && failure.Length > 0)
            {
                await Console.Error.WriteLineAsync(failure).ConfigureAwait(false);
            }

            foreach (var id in unanswered)
            {
                var text = failure.Length > 0 ? failure : "The server closed the response without answering the request.";
                await WriteErrorAsync(id, TransportErrorCode, text, stop.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            // The bridge is shutting down.
        }
        catch (IOException)
        {
            // Either stdout is gone or the response stream broke; only the former makes writing the error fail as well.
            await TryWriteErrorsAsync(unanswered, stop).ConfigureAwait(false);
        }
    }

    /// <summary>Posts one message and relays the replies. Returns a failure description, or an empty string on success.</summary>
    private async Task<string> PostAsync(string line, Message message, HashSet<JsonElement> unanswered, CancellationToken ct)
    {
        using var request = CreateRequest(HttpMethod.Post);
        request.Content = new StringContent(line, Utf8NoBom, new MediaTypeHeaderValue("application/json"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));

        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            _sessionId = null;
        }
        else if (response.Headers.TryGetValues(SessionHeader, out var sessionIds) && sessionIds.FirstOrDefault() is { } sessionId)
        {
            _sessionId = sessionId;
        }

        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return DescribeHttpError(response, body);
        }

        if (response.Content.Headers.ContentType?.MediaType == "text/event-stream")
        {
            var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            await using (stream.ConfigureAwait(false))
            {
                await foreach (var item in SseParser.Create(stream).EnumerateAsync(ct).ConfigureAwait(false))
                {
                    await RelayAsync(item.Data, message, unanswered, ct).ConfigureAwait(false);
                }
            }
        }
        else
        {
            // Empty for 202 Accepted, the normal answer to notifications.
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            await RelayAsync(body, message, unanswered, ct).ConfigureAwait(false);
        }

        return string.Empty;
    }

    private async Task RelayAsync(string json, Message request, HashSet<JsonElement> unanswered, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return;
        }

        var reply = Message.Parse(json);
        if (request.IsInitialize && reply.ProtocolVersion is { } version)
        {
            _protocolVersion = version;
        }

        // Raw line breaks are only legal between JSON tokens, so replacing them yields an equivalent single line.
        await WriteLineAsync(json.Replace('\r', ' ').Replace('\n', ' '), ct).ConfigureAwait(false);
        unanswered.ExceptWith(reply.ResponseIds);
    }

    private HttpRequestMessage CreateRequest(HttpMethod method)
    {
        var request = new HttpRequestMessage(method, _endpoint);
        if (_sessionId is { } sessionId)
        {
            request.Headers.TryAddWithoutValidation(SessionHeader, sessionId);
        }

        if (_protocolVersion is { } version)
        {
            request.Headers.TryAddWithoutValidation(ProtocolVersionHeader, version);
        }

        return request;
    }

    /// <summary>Ends the HTTP session so that the agent's virtual cursor disappears right away.</summary>
    private async Task CloseSessionAsync()
    {
        if (_sessionId is null)
        {
            return;
        }

        using var timeout = new CancellationTokenSource(CloseSessionTimeout);
        try
        {
            using var request = CreateRequest(HttpMethod.Delete);
            using var response = await _http.SendAsync(request, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            // Best effort: the server also drops idle sessions by itself.
        }
    }

    private async Task WriteLineAsync(string line, CancellationToken ct)
    {
        await _outputLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Not cancellable: a partially written line would corrupt the stream for the client.
            await _output.WriteLineAsync(line).ConfigureAwait(false);
        }
        finally
        {
            _outputLock.Release();
        }
    }

    private Task WriteErrorAsync(JsonElement? id, int code, string text, CancellationToken ct)
    {
        var response = new
        {
            jsonrpc = "2.0",
            id,
            error = new { code, message = text }
        };

        return WriteLineAsync(JsonSerializer.Serialize(response), ct);
    }

    private async Task TryWriteErrorsAsync(HashSet<JsonElement> ids, CancellationTokenSource stop)
    {
        try
        {
            foreach (var id in ids)
            {
                await WriteErrorAsync(id, TransportErrorCode, "The connection to DavBluPC was lost.", stop.Token)
                    .ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            // The bridge is already shutting down.
        }
        catch (IOException)
        {
            // Nobody is reading stdout any more.
            await stop.CancelAsync().ConfigureAwait(false);
        }
    }

    private static string DescribeHttpError(HttpResponseMessage response, string body)
    {
        var detail = response.ReasonPhrase;
        try
        {
            if (JsonNode.Parse(body) is JsonObject json
                && json["error"] is JsonObject error
                && error["message"] is JsonValue value
                && value.TryGetValue<string>(out var text))
            {
                detail = text;
            }
        }
        catch (JsonException)
        {
            // Not a JSON-RPC error body; the reason phrase has to do.
        }

        return $"DavBluPC returned HTTP {(int)response.StatusCode}: {detail}";
    }

    /// <summary>The parts of a JSON-RPC message (or batch) that matter for routing.</summary>
    private sealed class Message
    {
        public List<JsonElement> RequestIds { get; } = [];
        public List<JsonElement> ResponseIds { get; } = [];
        public bool IsInitialize { get; private set; }
        public string? ProtocolVersion { get; private set; }

        /// <exception cref="JsonException">The text is not valid JSON.</exception>
        public static Message Parse(string json)
        {
            using var document = JsonDocument.Parse(json);
            var message = new Message();

            if (document.RootElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var element in document.RootElement.EnumerateArray())
                {
                    message.Add(element);
                }
            }
            else
            {
                message.Add(document.RootElement);
            }

            return message;
        }

        private void Add(JsonElement element)
        {
            if (element.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            var hasId = element.TryGetProperty("id", out var id);
            if (element.TryGetProperty("method", out var method))
            {
                IsInitialize |= method.ValueKind == JsonValueKind.String && method.ValueEquals("initialize");
                if (hasId)
                {
                    RequestIds.Add(id.Clone());
                }

                return;
            }

            if (hasId)
            {
                ResponseIds.Add(id.Clone());
            }

            if (element.TryGetProperty("result", out var result)
                && result.ValueKind == JsonValueKind.Object
                && result.TryGetProperty("protocolVersion", out var version)
                && version.ValueKind == JsonValueKind.String)
            {
                ProtocolVersion = version.GetString();
            }
        }
    }
}
