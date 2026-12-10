using System.Buffers;
using System.Diagnostics;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace WGClient.Core;

internal static class WireGuardUpdates
{
    public const string OfficialDownloads = "https://download.wireguard.com/windows-client/";
    const string LatestOfficial = OfficialDownloads + "latest.sig";
    const string Repository = "adrianxx85/wireguard-gui-windows";
    const string LatestRelease = "https://api.github.com/repos/" + Repository + "/releases/latest";
    const string InstallerDownloads = "https://github.com/" + Repository + "/releases/download/";

    static readonly SearchValues<char> HexDigits = SearchValues.Create("0123456789abcdefABCDEF");
    static readonly HttpClient Http = CreateHttpClient();
    static readonly SemaphoreSlim OfficialUpdater = new(1, 1);

    public sealed record StandaloneRelease(Version Version, Uri Installer);

    static HttpClient CreateHttpClient()
    {
        var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        {
            Timeout = TimeSpan.FromSeconds(15),
            MaxResponseContentBufferSize = 512 * 1024,
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("WGClient");
        return client;
    }

    public static Version? ReadVersion(string path)
    {
        if (!File.Exists(path)) return null;
        try
        {
            var info = FileVersionInfo.GetVersionInfo(path);
            return Version.TryParse(info.ProductVersion, out var version) || Version.TryParse(info.FileVersion, out version) ? version : null;
        }
        catch (FileNotFoundException) { return null; }
    }

    public static bool IsNewer(Version candidate, Version installed) => Normalize(candidate) > Normalize(installed);

    static Version Normalize(Version version) =>
        new(version.Major, version.Minor, Math.Max(version.Build, 0), Math.Max(version.Revision, 0));

    public static async Task<Version> CheckOfficialAsync(CancellationToken token)
    {
        var listing = await Http.GetStringAsync(LatestOfficial, token).ConfigureAwait(false);
        return ParseOfficialListing(listing, RuntimeInformation.OSArchitecture);
    }

    // Die HTTPS-Liste liefert hier nur Versionsnummern. Der offizielle Updater prüft die Signatur und das MSI selbst.
    internal static Version ParseOfficialListing(string listing, Architecture architecture)
    {
        var prefix = architecture switch
        {
            Architecture.X64 => "wireguard-amd64-",
            Architecture.Arm64 => "wireguard-arm64-",
            Architecture.X86 => "wireguard-x86-",
            _ => throw new PlatformNotSupportedException("Für diese Windows-Architektur wurde kein Paket gefunden."),
        };
        var lines = listing.Split('\n');
        if (lines.Length < 3 || !lines[0].StartsWith("untrusted comment: ", StringComparison.Ordinal))
            throw new InvalidDataException("Die WireGuard-Versionsliste hat ein unerwartetes Format.");

        Version? latest = null;
        foreach (var raw in lines.Skip(2))
        {
            var line = raw.TrimEnd('\r');
            if (line.Length <= 66 || line[64..66] != "  " || line.AsSpan(0, 64).ContainsAnyExcept(HexDigits))
                continue;
            var file = line[66..];
            if (!file.StartsWith(prefix, StringComparison.Ordinal) || !file.EndsWith(".msi", StringComparison.Ordinal)) continue;
            var number = file[prefix.Length..^4];
            if (Version.TryParse(number, out var version) && version.ToString() == number && (latest is null || IsNewer(version, latest)))
                latest = version;
        }
        return latest ?? throw new InvalidDataException("Die WireGuard-Versionsliste enthält kein passendes Windows-Paket.");
    }

    public static async Task<StandaloneRelease> CheckStandaloneAsync(CancellationToken token)
    {
        var json = await Http.GetStringAsync(LatestRelease, token).ConfigureAwait(false);
        return ParseStandaloneRelease(json);
    }

    internal static StandaloneRelease ParseStandaloneRelease(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var release = document.RootElement;
            if (release.ValueKind != JsonValueKind.Object ||
                !release.TryGetProperty("tag_name", out var tagProp) ||
                !release.TryGetProperty("draft", out var draftProp) ||
                !release.TryGetProperty("prerelease", out var preProp) ||
                !release.TryGetProperty("assets", out var assetsProp) ||
                assetsProp.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("GitHub hat unerwartete Release-Daten geliefert.");

            var tag = tagProp.GetString();
            if (draftProp.GetBoolean() || preProp.GetBoolean() ||
                tag is not { Length: > 1 } || !tag.StartsWith('v') ||
                !Version.TryParse(tag[1..], out var version) || tag != $"v{version}")
                throw new InvalidDataException("GitHub meldet keine reguläre WG-Client-Version.");

            var file = $"WGClient-Standalone-Setup-{version}.exe";
            var installer = new Uri($"{InstallerDownloads}{tag}/{file}");
            foreach (var asset in assetsProp.EnumerateArray())
            {
                if (asset.ValueKind == JsonValueKind.Object &&
                    asset.TryGetProperty("name", out var nameProp) && nameProp.GetString() == file &&
                    asset.TryGetProperty("state", out var stateProp) && stateProp.GetString() == "uploaded" &&
                    asset.TryGetProperty("browser_download_url", out var urlProp) && urlProp.GetString() == installer.AbsoluteUri)
                    return new StandaloneRelease(version, installer);
            }
            throw new InvalidDataException("Für die neueste Version gibt es keinen passenden Standalone-Installer.");
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            throw new InvalidDataException("GitHub hat ungültige Release-Daten geliefert.", ex);
        }
    }

    const int KilledByInstaller = unchecked((int)0xC000026B);

    static readonly TimeSpan OfficialUpdaterTimeout = TimeSpan.FromMinutes(5);

    /// <returns>true, wenn der Updater durch das WireGuard-MSI beendet wurde (Installation läuft ggf. noch).</returns>
    public static async Task<bool> RunOfficialUpdaterAsync(CancellationToken token = default)
    {
        if (!await OfficialUpdater.WaitAsync(0).ConfigureAwait(false))
            throw new InvalidOperationException("Der WireGuard-Updater läuft bereits.");
        var releaseInFinally = true;
        try
        {
            var exe = WireGuardService.WireGuardExe;
            ServiceFiles.Verify(exe);
            var start = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(exe)! };
            start.ArgumentList.Add("/update");
            var process = Process.Start(start) ?? throw new InvalidOperationException("WireGuard-Updater konnte nicht gestartet werden.");
            var disposeProcess = true;
            try
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeoutCts.CancelAfter(OfficialUpdaterTimeout);
                try
                {
                    await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    try { process.Kill(true); } catch { /* ignorieren */ }
                    throw new TimeoutException("Der WireGuard-Updater reagiert seit über 5 Minuten nicht.");
                }
                catch (OperationCanceledException)
                {
                    // Fenster wurde geschlossen, während der Updater (ggf. mitten im MSI) noch läuft:
                    // Prozess nicht abbrechen, Sperre aber erst nach Prozessende wieder freigeben.
                    releaseInFinally = false;
                    disposeProcess = false;
                    _ = process.WaitForExitAsync().ContinueWith(_ =>
                    {
                        process.Dispose();
                        OfficialUpdater.Release();
                    }, TaskScheduler.Default);
                    throw;
                }
                // Das WireGuard-MSI beendet beim Installieren alle wireguard.exe aus dem Programmordner – auch diesen
                // Updater (KillWireGuardProcesses, Code STATUS_DLL_INIT_FAILED_LOGOFF). Ob das Update gelang, zeigt die Version.
                if (process.ExitCode is not (0 or KilledByInstaller))
                    throw new InvalidOperationException($"Der WireGuard-Updater endete mit Code {process.ExitCode}.");
                return process.ExitCode == KilledByInstaller;
            }
            finally
            {
                if (disposeProcess) process.Dispose();
            }
        }
        finally
        {
            if (releaseInFinally) OfficialUpdater.Release();
        }
    }

    /// <summary>Wartet nach Beenden des Updaters durch das MSI darauf, dass die neue wireguard.exe geschrieben wurde.</summary>
    public static async Task<Version?> WaitForOfficialVersionAsync(Version expected, TimeSpan timeout, CancellationToken token)
    {
        var sw = Stopwatch.StartNew();
        while (true)
        {
            var installed = ReadVersion(WireGuardService.WireGuardExe);
            if (installed is not null && !IsNewer(expected, installed)) return installed;
            if (sw.Elapsed >= timeout) return installed;
            await Task.Delay(500, token).ConfigureAwait(false);
        }
    }
}
