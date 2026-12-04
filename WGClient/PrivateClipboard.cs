using System.Runtime.InteropServices;
using System.Windows;

namespace WGClient;

internal static class PrivateClipboard
{
    const int ClipbrdECantOpen = unchecked((int)0x800401D0);

    public static void SetText(string text)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                Clipboard.SetDataObject(CreateData(text), copy: true);
                return;
            }
            catch (COMException ex) when (ex.HResult == ClipbrdECantOpen && attempt < 3)
            {
                Thread.Sleep(40);
            }
        }
    }

    static DataObject CreateData(string text)
    {
        var data = new DataObject(DataFormats.UnicodeText, text);
        // Windows-Formate gegen Zwischenablageverlauf (Win+V) und Cloud-Synchronisierung.
        data.SetData("ExcludeClipboardContentFromMonitorProcessing", new MemoryStream([0], 0, 1, false, true), autoConvert: false);
        data.SetData("CanIncludeInClipboardHistory", new MemoryStream([0, 0, 0, 0], 0, 4, false, true), autoConvert: false);
        data.SetData("CanUploadClipboardContent", new MemoryStream([0, 0, 0, 0], 0, 4, false, true), autoConvert: false);
        return data;
    }
}
