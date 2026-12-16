using System.IO;
using System.Security;
using DavBluPC.Core.Configuration;
using DavBluPC.Core.Interfaces;

namespace DavBluPC.Overlay;

/// <summary>The "Start with Windows" setting shared by the tray menu and the dashboard.</summary>
internal sealed class AutoStartSetting(IAutoStartService service, DavBluPcOptions options)
{
    /// <summary>Raised after every attempt to change the setting, on the thread that made it.</summary>
    public event Action? Changed;

    public bool IsEnabled => service.IsEnabled;

    /// <summary>Applies and persists the setting. Returns an error message, or null on success.</summary>
    public string? TrySetEnabled(bool enabled)
    {
        try
        {
            var executablePath = Environment.ProcessPath
                ?? throw new InvalidOperationException("The path of the running executable is unknown.");
            service.SetEnabled(enabled, executablePath);
            options.AutoStart = enabled;

            // The running options may contain command line overrides (--port) that must not end up in the config file.
            var persisted = DavBluPcOptions.Load();
            persisted.AutoStart = enabled;
            persisted.Save();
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
            // Also after an error, because the registry may have been changed before it occurred.
            Changed?.Invoke();
        }
    }
}
