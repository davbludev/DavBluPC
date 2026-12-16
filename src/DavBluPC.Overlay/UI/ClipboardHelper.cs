using System.Runtime.InteropServices;
using System.Windows;

namespace DavBluPC.Overlay.UI;

internal static class ClipboardHelper
{
    /// <summary>Copies text, returning false if another application keeps the clipboard locked.</summary>
    public static bool TrySetText(string text)
    {
        try
        {
            Clipboard.SetDataObject(text, copy: true);
            return true;
        }
        catch (ExternalException)
        {
            return false;
        }
    }
}
