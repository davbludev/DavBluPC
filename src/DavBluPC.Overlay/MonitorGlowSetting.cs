using System.IO;
using System.Security;
using DavBluPC.Core.Configuration;

namespace DavBluPC.Overlay;

/// <summary>The "Monitor edge glow" setting shared by the overlay, tray menu, and dashboard.</summary>
internal sealed class MonitorGlowSetting(DavBluPcOptions options)
{
    private bool _isEnabled = options.ShowMonitorEdgeGlow;

    /// <summary>Raised after every attempt to change the setting, on the thread that made it.</summary>
    public event Action? Changed;

    public bool IsEnabled => Volatile.Read(ref _isEnabled);

    /// <summary>Applies and persists the setting. Returns an error message, or null on success.</summary>
    public string? TrySetEnabled(bool enabled)
    {
        try
        {
            // The running options may contain command line overrides (--port) that must not end up in the config file.
            var persisted = DavBluPcOptions.Load();
            persisted.ShowMonitorEdgeGlow = enabled;
            persisted.Save();

            options.ShowMonitorEdgeGlow = enabled;
            Volatile.Write(ref _isEnabled, enabled);
            return null;
        }
        catch (Exception ex) when (ex is IOException
            or UnauthorizedAccessException
            or SecurityException
            or InvalidOperationException)
        {
            return ex.Message;
        }
        finally
        {
            Changed?.Invoke();
        }
    }
}
