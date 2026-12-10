using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace WGClient.Core;

/// <summary>
/// Speichert Tunnel unter %ProgramData%\WGClient. Der Ordner ist nur für SYSTEM und Administratoren lesbar,
/// da die Konfigurationen private Schlüssel enthalten und der WireGuard-Dienst (SYSTEM) sie lesen muss.
/// </summary>
public sealed partial class TunnelStore
{
    public static readonly string Root =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "WGClient");

    readonly string _root;
    readonly bool _verifySecurity;

    public TunnelStore() : this(Root, verifySecurity: true) { }

    internal TunnelStore(string root, bool verifySecurity = true)
    {
        _root = root;
        _verifySecurity = verifySecurity;
    }

    string TunnelsDir => Path.Combine(_root, "tunnels");
    string ActiveDir => Path.Combine(_root, "active");
    static string DefaultActiveDir => Path.Combine(Root, "active");
    static string PendingImportPath => Path.Combine(Root, "pending-import.txt");

    static readonly SecurityIdentifier SystemSid = new(WellKnownSidType.LocalSystemSid, null);
    static readonly SecurityIdentifier AdministratorsSid = new(WellKnownSidType.BuiltinAdministratorsSid, null);

    static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public void EnsureCreated()
    {
        EnsureDirectory(_root, _verifySecurity);
        EnsureDirectory(TunnelsDir, _verifySecurity);
        EnsureDirectory(ActiveDir, _verifySecurity);
    }

    static void EnsureDirectory(string path, bool verifySecurity)
    {
        var directory = new DirectoryInfo(path);
        if (verifySecurity)
        {
            var sec = new DirectorySecurity();
            sec.SetOwner(AdministratorsSid);
            sec.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
            foreach (var sid in new[] { SystemSid, AdministratorsSid })
                sec.AddAccessRule(new FileSystemAccessRule(sid,
                    FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
            directory.Create(sec);
            RejectReparsePoint(directory);
            VerifySecurity(directory, directory.GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access));
        }
        else
        {
            directory.Create();
            RejectReparsePoint(directory);
        }
    }

    static bool IsTrusted(IdentityReference? sid) => SystemSid.Equals(sid) || AdministratorsSid.Equals(sid);

    static void VerifySecurity(FileSystemInfo entry, FileSystemSecurity security)
    {
        var descriptor = new RawSecurityDescriptor(security.GetSecurityDescriptorBinaryForm(), 0);
        if (!IsTrusted(descriptor.Owner) || descriptor.DiscretionaryAcl is not { } acl ||
            acl.Cast<GenericAce>().Any(ace => ace switch
            {
                CommonAce { AceType: AceType.AccessDenied, IsCallback: false } => false,
                CommonAce { AceType: AceType.AccessAllowed, IsCallback: false } allowed => !IsTrusted(allowed.SecurityIdentifier),
                _ => true
            }))
            throw UnsafeEntry(entry);
    }

    static void RejectReparsePoint(FileSystemInfo entry)
    {
        if ((File.GetAttributes(entry.FullName) & FileAttributes.ReparsePoint) != 0) throw UnsafeEntry(entry);
    }

    static IOException UnsafeEntry(FileSystemInfo entry) =>
        new($"Unsicherer Konfigurationspfad: \"{entry.FullName}\". Nur Administratoren und SYSTEM dürfen Besitzer sein und Zugriff haben." +
            Environment.NewLine + Environment.NewLine +
            $"Abhilfe: WG Client beenden, den Ordner \"{Root}\" löschen und die .conf-Dateien danach neu importieren. " +
            "Wurde der Ordner nicht von dir angelegt oder verändert, prüfe den PC bitte auf Fremdzugriffe.");

    string CheckedInstanceFile(string path) => CheckedFile(path, _verifySecurity, out _);

    string CheckedInstanceFile(string path, out bool exists) => CheckedFile(path, _verifySecurity, out exists);

    static string CheckedFile(string path) => CheckedFile(path, verifySecurity: true, out _);

    static string CheckedFile(string path, out bool exists) => CheckedFile(path, verifySecurity: true, out exists);

    static string CheckedFile(string path, bool verifySecurity, out bool exists)
    {
        var file = new FileInfo(path);
        exists = false;
        try
        {
            RejectReparsePoint(file);
            exists = true;
            if (verifySecurity)
                VerifySecurity(file, file.GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access));
        }
        catch (FileNotFoundException) { }
        return path;
    }

    static void WriteNewProtectedFile(string path, string text, bool protectAcl = true)
    {
        if (protectAcl)
        {
            var security = new FileSecurity();
            security.SetOwner(AdministratorsSid);
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            foreach (var sid in new[] { SystemSid, AdministratorsSid })
                security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, AccessControlType.Allow));
            using var stream = new FileInfo(path).Create(FileMode.CreateNew, FileSystemRights.Write, FileShare.None,
                4096, FileOptions.None, security);
            using var writer = new StreamWriter(stream);
            writer.Write(text);
        }
        else
        {
            using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            using var writer = new StreamWriter(stream);
            writer.Write(text);
        }
    }

    static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch { /* Bereinigung darf keinen ursprünglichen Fehler überdecken */ }
    }

    void WriteProtectedFileAtomic(string path, string text)
    {
        var target = CheckedInstanceFile(path);
        var dir = Path.GetDirectoryName(target) ?? throw new IOException("Ungültiger Zielpfad.");
        var staged = Path.Combine(dir, $"{Guid.NewGuid():N}.tmp");
        try
        {
            WriteNewProtectedFile(staged, text, _verifySecurity);
            File.Move(staged, target, overwrite: true);
        }
        finally { TryDeleteFile(staged); }
    }

    static readonly HashSet<string> ReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    // Pro Benutzersitzung eine eigene Warteschlange – jede Sitzung hat ihre eigene App-Instanz.
    static readonly string PendingPrefix =
        $"pending-import-{System.Diagnostics.Process.GetCurrentProcess().SessionId.ToString(System.Globalization.CultureInfo.InvariantCulture)}-";

    [GeneratedRegex("^pending-import-[0-9a-f]{32}\\.txt$")]
    private static partial Regex LegacyPendingName(); // 1.4.2: ohne Sitzungs-ID

    public static void QueueImport(string path)
    {
        new TunnelStore().EnsureCreated();
        var id = $"{PendingPrefix}{Guid.NewGuid():N}";
        var staged = Path.Combine(Root, id + ".tmp");
        try
        {
            // Erst vollständig schreiben, dann umbenennen: die laufende Instanz sieht nie eine halb geschriebene Datei.
            WriteNewProtectedFile(staged, Path.GetFullPath(path));
            File.Move(staged, Path.Combine(Root, id + ".txt"));
        }
        finally { TryDeleteFile(staged); }
    }

    /// <summary>
    /// Liefert die eingereihten Importe dieser Sitzung. Jede Datei wird einzeln verarbeitet: Schlägt Lesen oder
    /// Löschen fehl, bleibt sie für einen späteren Versuch liegen und die übrigen werden trotzdem geliefert.
    /// </summary>
    public static List<string> TakePendingImports(out string? error)
    {
        var result = new List<string>();
        error = null;
        if (!Directory.Exists(Root)) return result;

        var files = new List<string>();
        if (File.Exists(PendingImportPath)) files.Add(PendingImportPath);
        files.AddRange(Directory.EnumerateFiles(Root, "pending-import-*.txt")
            .Where(f => Path.GetFileName(f) is var n &&
                (n.StartsWith(PendingPrefix, StringComparison.OrdinalIgnoreCase) || LegacyPendingName().IsMatch(n)))
            .OrderBy(File.GetCreationTimeUtc));

        foreach (var file in files)
        {
            try
            {
                var checkedPath = CheckedFile(file, out var exists);
                if (!exists) continue;
                var pending = File.ReadAllText(checkedPath).Trim();
                File.Delete(checkedPath);
                if (pending.Length > 0) result.Add(pending);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                error = ex.Message;
            }
        }
        return result;
    }

    [GeneratedRegex("[^a-zA-Z0-9_=+.-]")]
    private static partial Regex InvalidNameChars();

    /// <summary>WireGuard erlaubt als Tunnelname nur [a-zA-Z0-9_=+.-], max. 32 Zeichen, keine Windows-Gerätenamen.</summary>
    public static string SanitizeName(string name)
    {
        var n = name.Trim()
            .Replace("ä", "ae").Replace("ö", "oe").Replace("ü", "ue")
            .Replace("Ä", "Ae").Replace("Ö", "Oe").Replace("Ü", "Ue").Replace("ß", "ss");
        n = InvalidNameChars().Replace(n, "_").Trim('.');
        if (n.Length == 0) return "tunnel";
        var dot = n.IndexOf('.');
        var stem = dot >= 0 ? n[..dot] : n;
        if (ReservedDeviceNames.Contains(stem)) n = "_" + n;
        if (n.Length > 32) n = n[..32].TrimEnd('.');
        return n.Length == 0 ? "tunnel" : n;
    }

    public IEnumerable<string> ListNames() =>
        Directory.EnumerateFiles(TunnelsDir, "*" + ProfileExtension)
            .Select(file => Path.GetFileName(file)[..^ProfileExtension.Length])
            .Concat(Directory.EnumerateFiles(TunnelsDir, "*.conf").Select(file => Path.GetFileNameWithoutExtension(file)))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase);

    /// <summary>Kompakter Änderungsstand der Profil-Dateien, damit Standardbenutzer-UIs Änderungen erkennen.</summary>
    internal string GetProfilesFingerprint()
    {
        var entries = new DirectoryInfo(TunnelsDir).EnumerateFiles()
            .Where(f => f.Extension.Equals(ProfileExtension, StringComparison.OrdinalIgnoreCase) ||
                        f.Extension.Equals(".conf", StringComparison.OrdinalIgnoreCase) ||
                        f.Extension.Equals(".json", StringComparison.OrdinalIgnoreCase))
            .OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
            .Select(f => $"{f.Name}:{f.Length}:{f.LastWriteTimeUtc.Ticks}");
        var payload = System.Text.Encoding.UTF8.GetBytes(string.Join('|', entries));
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(payload));
    }

    static string ValidateName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) ||
            name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            name.Contains('/') || name.Contains('\\') || name.Contains(':') ||
            name.Contains("..", StringComparison.Ordinal) ||
            name.StartsWith('.') || name.EndsWith('.'))
            throw new ArgumentException("Ungültiger Tunnelname.", nameof(name));
        return name;
    }

    const string ProfileExtension = ".wgprofile";
    string ProfilePath(string name) => Path.Combine(TunnelsDir, ValidateName(name) + ProfileExtension);
    string ActiveFilePath(string name) => Path.Combine(ActiveDir, ValidateName(name) + ".conf");

    public sealed record Profile(string Config, TunnelOptions? Options);

    public Profile ReadProfile(string name)
    {
        ValidateName(name);
        var profile = CheckedInstanceFile(ProfilePath(name), out var hasProfile);
        if (hasProfile)
        {
            var saved = JsonSerializer.Deserialize<Profile>(File.ReadAllText(profile), Json);
            if (saved?.Config is null || saved.Options is null) throw new IOException("Das Tunnelprofil ist unvollständig.");
            return saved;
        }

        var config = File.ReadAllText(CheckedInstanceFile(Path.Combine(TunnelsDir, name + ".conf")));
        var path = CheckedInstanceFile(Path.Combine(TunnelsDir, name + ".json"));
        if (!File.Exists(path)) return new Profile(config, null);
        try { return new Profile(config, JsonSerializer.Deserialize<TunnelOptions>(File.ReadAllText(path), Json)); }
        catch (JsonException) { return new Profile(config, null); }
    }

    public void SaveProfile(string name, string config, TunnelOptions options)
    {
        ValidateName(name);
        WriteProtectedFileAtomic(ProfilePath(name), JsonSerializer.Serialize(new Profile(config, options), Json));

        // Veraltete Klartext-Dateien (vor 1.3.1) nach erfolgreicher Migration/Aktualisierung entfernen.
        foreach (var legacy in new[] { Path.Combine(TunnelsDir, name + ".conf"), Path.Combine(TunnelsDir, name + ".json") })
            File.Delete(CheckedInstanceFile(legacy));
    }

    public static string ActivePath(string name) => Path.Combine(DefaultActiveDir, ValidateName(name) + ".conf");

    /// <summary>Ordner der effektiven Konfigurationen (Standalone: dort liegt auch das Tunnel-Log log.bin).</summary>
    public static string ActiveDirectory => DefaultActiveDir;

    internal static void VerifyActiveConfig(string path)
    {
        foreach (var directory in new[] { new DirectoryInfo(Root), new DirectoryInfo(DefaultActiveDir) })
        {
            RejectReparsePoint(directory);
            VerifySecurity(directory, directory.GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access));
        }
        CheckedFile(path, out var exists);
        if (!exists || !string.Equals(Path.GetExtension(path), ".conf", StringComparison.OrdinalIgnoreCase))
            throw new IOException("Die aktive Tunnel-Konfiguration fehlt oder ist ungültig.");
        CheckedFile(Path.Combine(DefaultActiveDir, "log.bin"));
    }

    /// <summary>Schreibt die effektive Konfiguration atomar; der Dateiname bestimmt den Tunnelnamen.</summary>
    public void WriteActive(string name, string text) => WriteProtectedFileAtomic(ActiveFilePath(name), text);

    /// <summary>Entfernt die aktive Konfiguration eines getrennten Tunnels (minimiert Schlüsselkopien auf der Festplatte).</summary>
    internal static void TryDeleteActive(string name)
    {
        try
        {
            var path = CheckedFile(ActivePath(name), out var exists);
            if (exists) File.Delete(path);
        }
        catch { /* Best-Effort-Bereinigung nach Dienststopp */ }
    }

    public void Delete(string name)
    {
        ValidateName(name);
        foreach (var path in new[]
                 {
                     Path.Combine(TunnelsDir, name + ".conf"),
                     Path.Combine(TunnelsDir, name + ".json"),
                     ActiveFilePath(name),
                     ProfilePath(name),
                 })
        {
            File.Delete(CheckedInstanceFile(path));
        }
    }
}
