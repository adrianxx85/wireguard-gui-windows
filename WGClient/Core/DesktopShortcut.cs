using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;

namespace WGClient.Core;

/// <summary>Legt Desktop-Verknüpfungen an, die einen Tunnel ohne Hauptfenster verbinden, trennen oder umschalten.</summary>
internal static class DesktopShortcut
{
    public static string FileName(string tunnelName, TunnelAction action) => action switch
    {
        TunnelAction.Connect => $"WG {tunnelName} verbinden.lnk",
        TunnelAction.Disconnect => $"WG {tunnelName} trennen.lnk",
        _ => $"WG {tunnelName} umschalten.lnk",
    };

    public static string Arguments(string tunnelName, TunnelAction action) =>
        $"{TunnelCommand.Switch(action)} \"{tunnelName}\"";

    static string Description(string tunnelName, TunnelAction action) => action switch
    {
        TunnelAction.Connect => $"Verbindet den WireGuard-Tunnel \"{tunnelName}\" über WG Client.",
        TunnelAction.Disconnect => $"Trennt den WireGuard-Tunnel \"{tunnelName}\" über WG Client.",
        _ => $"Verbindet oder trennt den WireGuard-Tunnel \"{tunnelName}\" über WG Client.",
    };

    /// <returns>Pfad der erstellten (oder ersetzten) Verknüpfung.</returns>
    public static string Create(string tunnelName, TunnelAction action, string? directory = null)
    {
        // Tunnelnamen sind bereinigt (TunnelStore.SanitizeName) – trotzdem keine Anführungszeichen oder Pfadzeichen zulassen.
        if (string.IsNullOrWhiteSpace(tunnelName) || tunnelName.Contains('"') ||
            tunnelName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            tunnelName.Contains("..", StringComparison.Ordinal))
            throw new ArgumentException("Ungültiger Tunnelname.", nameof(tunnelName));

        var exe = Environment.ProcessPath ?? throw new InvalidOperationException("Programmpfad unbekannt.");
        var target = directory ?? Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        if (string.IsNullOrEmpty(target) || !Directory.Exists(target))
            throw new DirectoryNotFoundException("Der Desktop-Ordner wurde nicht gefunden.");
        var path = Path.Combine(target, FileName(tunnelName, action));

        var link = (IShellLinkW)new ShellLink();
        try
        {
            link.SetPath(exe);
            link.SetArguments(Arguments(tunnelName, action));
            link.SetWorkingDirectory(Path.GetDirectoryName(exe)!);
            link.SetDescription(Description(tunnelName, action));
            link.SetIconLocation(exe, 0);
            ((IPersistFile)link).Save(path, true);
        }
        finally { Marshal.FinalReleaseComObject(link); }
        return path;
    }

    // ---------- Shell-Link COM ----------

    [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
    class ShellLink { }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("000214F9-0000-0000-C000-000000000046")]
    interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder file, int cch, IntPtr findData, uint flags);
        void GetIDList(out IntPtr pidl);
        void SetIDList(IntPtr pidl);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder name, int cch);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string name);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder dir, int cch);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string dir);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder args, int cch);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string args);
        void GetHotkey(out short hotkey);
        void SetHotkey(short hotkey);
        void GetShowCmd(out int showCmd);
        void SetShowCmd(int showCmd);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder iconPath, int cch, out int icon);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string iconPath, int icon);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string relPath, uint reserved);
        void Resolve(IntPtr hwnd, uint flags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string file);
    }
}
