namespace DavBluPC.Core.Interfaces;

/// <summary>Controls whether the application starts automatically.</summary>
public interface IAutoStartService
{
    bool IsEnabled { get; }

    void SetEnabled(bool enabled, string executablePath);
}
