using System.Text.Json;
using System.Text.Json.Serialization;

namespace DavBluPC.Core.Configuration;

/// <summary>User-configurable settings, persisted as JSON under the local application data folder.</summary>
public sealed class DavBluPcOptions
{
    private const string DefaultHost = "127.0.0.1";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public string Host { get; set; } = DefaultHost;
    public int Port { get; set; } = 17890;
    public string? AuthToken { get; set; }
    public bool AutoStart { get; set; } = false;
    public int HumanPriorityMs { get; set; } = 1200;
    public bool RestoreHumanCursor { get; set; } = true;
    public int AgentIdleTimeoutSeconds { get; set; } = 300;

    /// <summary>Seconds without agent activity after which its cursor is hidden; zero or less never hides it.</summary>
    public int CursorIdleTimeoutSeconds { get; set; } = 15;

    /// <summary>Whether to render a subtle edge glow around monitors where an agent is actively operating.</summary>
    public bool ShowMonitorEdgeGlow { get; set; } = true;

    public int OverlayFps { get; set; } = 60;
    public int MaxAuditEvents { get; set; } = 250;

    [JsonIgnore]
    public string BaseUrl => new UriBuilder("http", Host, Port).Uri.GetLeftPart(UriPartial.Authority);

    [JsonIgnore]
    public string McpEndpointUrl => $"{BaseUrl}/mcp";

    [JsonIgnore]
    public bool LoadedFromMalformedFile { get; private set; }

    public static string DefaultConfigPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DavBluPC", "config.json");

    /// <summary>
    /// Loads options from <paramref name="path"/> (or <see cref="DefaultConfigPath"/>). Returns in-memory defaults
    /// when the file is missing or is not valid JSON; the file on disk is never created or modified by this method.
    /// Other I/O failures (locked file, access denied) propagate so that callers do not mistake them for "no config".
    /// </summary>
    public static DavBluPcOptions Load(string? path = null)
    {
        path ??= DefaultConfigPath;

        try
        {
            var options = JsonSerializer.Deserialize<DavBluPcOptions>(File.ReadAllText(path), JsonOptions)
                ?? new DavBluPcOptions();

            // JSON can still put null into the non-nullable property.
            if (string.IsNullOrWhiteSpace(options.Host))
            {
                options.Host = DefaultHost;
            }

            return options;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return new DavBluPcOptions();
        }
        catch (JsonException)
        {
            return new DavBluPcOptions { LoadedFromMalformedFile = true };
        }
    }

    /// <summary>Writes the options as indented JSON, creating the target directory if needed.</summary>
    public void Save(string? path = null)
    {
        if (LoadedFromMalformedFile && path is null)
        {
            throw new InvalidOperationException(
                "Refusing to overwrite malformed config.json automatically. Fix or remove the file first.");
        }
        var fullPath = Path.GetFullPath(path ?? DefaultConfigPath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);

        // Write to a sibling file first so an interrupted save cannot leave a truncated config behind.
        var tempPath = $"{fullPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(tempPath, JsonSerializer.Serialize(this, JsonOptions));
            File.Move(tempPath, fullPath, overwrite: true);
        }
        catch
        {
            File.Delete(tempPath);
            throw;
        }
    }
}
