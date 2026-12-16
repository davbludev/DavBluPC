using DavBluPC.Core.Interfaces;
using Microsoft.Win32;

namespace DavBluPC.Windows.SystemIntegration;

/// <summary>Registers the application in the current user's <c>Run</c> registry key.</summary>
public sealed class AutoStartManager : IAutoStartService
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";

    // Where Task Manager and the Windows settings remember which entries the user switched off.
    private const string ApprovedKeyPath =
        @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";

    private const string ValueName = "DavBluPC";

    /// <summary>
    /// Whether Windows will start the running executable. False if the entry points to another path or was disabled in
    /// Task Manager.
    /// </summary>
    public bool IsEnabled =>
        Environment.ProcessPath is { } executablePath && IsRegistered(executablePath) && !IsDisabledByUser();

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

        Register(executablePath);

        // Entries without a value here are enabled.
        using var approved = Registry.CurrentUser.OpenSubKey(ApprovedKeyPath, writable: true);
        approved?.DeleteValue(ValueName, throwOnMissingValue: false);
    }

    /// <summary>
    /// Makes the entry point to the given executable, e.g. after the application was moved. Unlike
    /// <see cref="SetEnabled"/>, this respects that the user may have disabled the entry in Task Manager.
    /// </summary>
    /// <param name="executablePath">Unquoted path of the executable.</param>
    /// <returns>Whether the entry was missing or outdated.</returns>
    public bool RepairPath(string executablePath)
    {
        if (IsRegistered(executablePath))
        {
            return false;
        }

        Register(executablePath);
        return true;
    }

    private static void Register(string executablePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);

        using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath);
        key.SetValue(ValueName, $"\"{executablePath}\"", RegistryValueKind.String);
    }

    private static bool IsRegistered(string executablePath)
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath);
        return key?.GetValue(ValueName) is string command
            && command.Trim().Trim('"').Equals(executablePath, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The first byte of the binary value is even for enabled and odd for disabled entries.</summary>
    private static bool IsDisabledByUser()
    {
        using var key = Registry.CurrentUser.OpenSubKey(ApprovedKeyPath);
        return key?.GetValue(ValueName) is byte[] { Length: > 0 } state && (state[0] & 1) != 0;
    }
}
