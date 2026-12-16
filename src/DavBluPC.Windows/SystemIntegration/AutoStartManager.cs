using DavBluPC.Core.Interfaces;
using Microsoft.Win32;

namespace DavBluPC.Windows.SystemIntegration;

/// <summary>Registers the application in the current user's <c>Run</c> registry key.</summary>
public sealed class AutoStartManager : IAutoStartService
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "DavBluPC";

    public bool IsEnabled
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath);
            return key?.GetValue(ValueName) is string command && !string.IsNullOrWhiteSpace(command);
        }
    }

    /// <param name="enabled">Whether to add or remove the entry.</param>
    /// <param name="executablePath">Unquoted path of the executable. Only used when enabling.</param>
    public void SetEnabled(bool enabled, string executablePath)
    {
        if (!enabled)
        {
            using var existing = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
            existing?.DeleteValue(ValueName, throwOnMissingValue: false);
            return;
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);

        using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath);
        key.SetValue(ValueName, $"\"{executablePath}\"", RegistryValueKind.String);
    }
}
