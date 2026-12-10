using System.Diagnostics;
using System.Globalization;
using System.Text;
using Microsoft.Win32;

namespace WGClient.Core;

public enum TunnelState { Disconnected, Starting, Running, Stopping }

public sealed record TunnelStats(DateTimeOffset? LastHandshake, long RxBytes, long TxBytes, string? Endpoint);

/// <summary>
/// Steuert Tunnel über die offizielle WireGuard-Installation (wireguard.exe / wg.exe) oder – in der
/// Standalone-Edition – über eigene Tunnel-Dienste mit tunnel.dll/wireguard.dll (<see cref="EmbeddedTunnel"/>).
/// </summary>
public static class WireGuardService
{
    static readonly string InstallDir =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WireGuard");

    public static string WireGuardExe => Path.Combine(InstallDir, "wireguard.exe");
    public static string WgExe => Path.Combine(InstallDir, "wg.exe");
    static bool OfficialInstalled => File.Exists(WireGuardExe) && File.Exists(WgExe);

    /// <summary>Standalone-Edition: Tunnel-Bausteine liegen neben WGClient.exe.</summary>
    public static bool Embedded { get; } = EmbeddedTunnel.IsAvailable;

    public static bool IsInstalled => Embedded || OfficialInstalled;

    public static string ServiceName(string tunnel) => "WireGuardTunnel$" + tunnel;

    public static TunnelState GetState(string tunnel) => (IsOwned(tunnel) ? NativeServices.Query(ServiceName(tunnel)) : null) switch
    {
        NativeServices.Status.Running => TunnelState.Running,
        NativeServices.Status.StartPending or NativeServices.Status.ContinuePending => TunnelState.Starting,
        NativeServices.Status.StopPending or NativeServices.Status.MarkedForDeletion => TunnelState.Stopping,
        _ => TunnelState.Disconnected, // gestoppt oder Dienst existiert nicht
    };

    static string ServiceRegistryPath(string tunnel) => @"SYSTEM\CurrentControlSet\Services\" + ServiceName(tunnel);

    enum ServiceBackend { Official, Embedded }

    static bool IsOwned(string tunnel) => GetBackend(tunnel) is not null;

    static ServiceBackend? GetBackend(string tunnel)
    {
        using var key = Registry.LocalMachine.OpenSubKey(ServiceRegistryPath(tunnel));
        if (key?.GetValue("ImagePath") is not string imagePath) return null;
        // Beide Editionen erkennen die Dienste der jeweils anderen, damit ein Wechsel keine Tunnel verwaist.
        var config = TunnelStore.ActivePath(tunnel);
        if (string.Equals(imagePath, $"{QuotePath(WireGuardExe)} /tunnelservice {QuotePath(config)}", StringComparison.OrdinalIgnoreCase))
            return ServiceBackend.Official;
        return string.Equals(imagePath, EmbeddedTunnel.ServiceCommandLine(config), StringComparison.OrdinalIgnoreCase)
            ? ServiceBackend.Embedded : null;
    }

    // WireGuard's service installer quotes executable and configuration paths when they contain whitespace.
    static string QuotePath(string path) => path.Contains(' ') || path.Contains('\t') ? $"\"{path}\"" : path;

    static bool IsServiceInstalled(string tunnel)
    {
        using var key = Registry.LocalMachine.OpenSubKey(ServiceRegistryPath(tunnel));
        return key is not null || NativeServices.Query(ServiceName(tunnel)) is not null;
    }

    // WireGuard löst Endpoint-Hostnamen beim Start mit Wiederholungen auf (bis ca. 40 s ohne Netz).
    static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(60);
    static readonly TimeSpan RemoveTimeout = TimeSpan.FromSeconds(15);

    /// <returns>true, wenn der Tunnel läuft; false, wenn der Dienst nach dem Zeitlimit noch startet.</returns>
    public static async Task<bool> ConnectAsync(string tunnel, bool autostart, Action writeConfig, CancellationToken token = default)
    {
        EnsureInstalled();
        token.ThrowIfCancellationRequested();
        if (IsServiceInstalled(tunnel))
        {
            if (!IsOwned(tunnel))
                throw new InvalidOperationException($"Ein anderer WireGuard-Dienst verwendet bereits den Namen \"{tunnel}\".");
            if (Embedded) EmbeddedTunnel.VerifyInstallation();
            await DisconnectAsync(tunnel, token);
            // Vor dem Neuanlegen muss der alte Dienst wirklich entfernt sein, sonst schlägt die Installation fehl.
            if (!await WaitUntilAsync(() => !IsServiceInstalled(tunnel), RemoveTimeout, token))
                throw new InvalidOperationException($"Der Dienstname \"{tunnel}\" ist weiterhin belegt. " +
                    "Ist die Windows-Diensteverwaltung geöffnet? Bitte schließen und erneut versuchen.");
        }

        token.ThrowIfCancellationRequested();
        writeConfig();
        try
        {
            if (Embedded)
                await Task.Run(() => EmbeddedTunnel.Install(tunnel, TunnelStore.ActivePath(tunnel), autostart), token);
            else
            {
                ServiceFiles.Verify(WireGuardExe, WgExe);
                var (code, output) = await RunAsync(WireGuardExe, token, "/installtunnelservice", TunnelStore.ActivePath(tunnel));
                if (code != 0)
                    throw new InvalidOperationException($"wireguard.exe hat den Tunnel nicht gestartet (Code {code}). {output}".Trim());
            }

            // WireGuard legt den Dienst mit Starttyp "Automatisch" an.
            if (!Embedded && !autostart)
            {
                if (!IsOwned(tunnel)) throw new InvalidOperationException($"Der Dienst für \"{tunnel}\" wurde nicht gefunden.");
                var (scCode, scOutput) = await RunAsync(Path.Combine(Environment.SystemDirectory, "sc.exe"), token,
                    "config", ServiceName(tunnel), "start=", "demand");
                if (scCode != 0)
                    throw new InvalidOperationException($"Autostart konnte nicht deaktiviert werden (Code {scCode}). {scOutput}".Trim());
            }

            // Läuft der Start länger, bleibt der Dienst bestehen – die Statusaktualisierung zeigt den weiteren Verlauf.
            return await WaitUntilAsync(() => GetState(tunnel) switch
            {
                TunnelState.Running => true,
                TunnelState.Starting => false,
                _ => throw new InvalidOperationException($"Der Dienst für \"{tunnel}\" wurde vorzeitig beendet. Details stehen im WireGuard-Log.")
            }, StartTimeout, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // Dienststopp des Managers unterbricht nur das Warten, nicht einen bereits gestarteten Tunnel.
            throw;
        }
        catch (Exception startError)
        {
            try { await DisconnectAsync(tunnel); }
            catch (Exception cleanupError)
            {
                throw new InvalidOperationException($"{startError.Message} Dienst konnte nicht entfernt werden: {cleanupError.Message}", startError);
            }
            throw;
        }
    }

    public static async Task DisconnectAsync(string tunnel, CancellationToken token = default)
    {
        if (!IsOwned(tunnel)) return;
        token.ThrowIfCancellationRequested();
        using var service = NativeServices.OpenForRemoval(ServiceName(tunnel), out var markedForDeletion);
        if (service is not null)
        {
            var stopRequested = false;
            var stopped = await Task.Run(() => WaitUntilAsync(() =>
            {
                var status = service.QueryStatus();
                if (status == NativeServices.Status.Stopped) return true;
                // Auch während des Starts erneut versuchen: Der Dienst nimmt Stopp an, sobald er Steuerbefehle akzeptiert.
                if (!stopRequested && status != NativeServices.Status.StopPending)
                    stopRequested = service.RequestStop();
                return false;
            }, RemoveTimeout, token), token);
            if (stopped)
            {
                service.DeleteStopped();
                TunnelStore.TryDeleteActive(tunnel);
                return;
            }
            // Nicht rechtzeitig gestoppt: zum Löschen markieren, damit der Dienst spätestens beim Stopp verschwindet
            // und nicht beim nächsten Windows-Start (Autostart) wieder verbindet.
            service.MarkForDeletion();
        }
        else if (!markedForDeletion || await WaitUntilAsync(() => !IsServiceInstalled(tunnel), RemoveTimeout, token))
        {
            TunnelStore.TryDeleteActive(tunnel);
            return;
        }
        throw new TimeoutException($"Der Dienst für \"{tunnel}\" wurde nicht rechtzeitig gestoppt.");
    }

    public static async Task<TunnelStats?> GetStatsAsync(string tunnel, CancellationToken token = default)
    {
        if (Embedded) return await Task.Run(() => EmbeddedTunnel.GetStats(tunnel), token);
        if (!OfficialInstalled) return null;
        ServiceFiles.Verify(WireGuardExe, WgExe);
        var (code, output) = await RunAsync(WgExe, token, "show", tunnel, "dump");
        if (code != 0) return null;

        long rx = 0, tx = 0, handshake = 0;
        string? endpoint = null;
        var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var line in lines.Skip(1)) // Zeile 1 = Interface (enthält den privaten Schlüssel, wird ignoriert)
        {
            var f = line.Split('\t');
            if (f.Length < 8) continue;
            if (endpoint is null && f[2] != "(none)") endpoint = f[2];
            if (long.TryParse(f[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out var h)) handshake = Math.Max(handshake, h);
            if (long.TryParse(f[5], NumberStyles.Integer, CultureInfo.InvariantCulture, out var r)) rx += r;
            if (long.TryParse(f[6], NumberStyles.Integer, CultureInfo.InvariantCulture, out var t)) tx += t;
        }
        return new TunnelStats(handshake > 0 ? DateTimeOffset.FromUnixTimeSeconds(handshake) : null, rx, tx, endpoint);
    }

    const int LogStampLength = 26; // "yyyy-MM-dd HH:mm:ss.ffffff"

    public static async Task<string> DumpLogAsync(string? tunnelFilter, int maxLines = 400, CancellationToken token = default)
    {
        var backend = string.IsNullOrEmpty(tunnelFilter) ? null : GetBackend(tunnelFilter);
        var lines = new List<string>();
        if (backend != ServiceBackend.Official)
            lines.AddRange(await Task.Run(EmbeddedTunnel.ReadLog, token));
        if (backend != ServiceBackend.Embedded && File.Exists(WireGuardExe))
        {
            ServiceFiles.Verify(WireGuardExe);
            var (code, output) = await RunAsync(WireGuardExe, token, "/dumplog");
            if (code == 0)
                lines.AddRange(output.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries));
        }
        // Beide Quellen sind in sich chronologisch und nutzen dasselbe Zeitformat (Mikrosekunden).
        // Stabil nur nach dem Zeitstempel sortieren, damit Zeilen derselben Zeit ihre Reihenfolge behalten.
        return string.Join(Environment.NewLine, lines
            .Where(line => string.IsNullOrEmpty(tunnelFilter) || line.Contains($"[{tunnelFilter}]", StringComparison.OrdinalIgnoreCase))
            .OrderBy(line => line.Length >= LogStampLength ? line[..LogStampLength] : line, StringComparer.Ordinal)
            .TakeLast(maxLines));
    }

    static void EnsureInstalled()
    {
        if (!IsInstalled)
            throw new InvalidOperationException("WireGuard für Windows ist nicht installiert (https://www.wireguard.com/install/).");
    }

    /// <returns>true, sobald die Bedingung erfüllt ist; false nach Ablauf des Zeitlimits.</returns>
    static async Task<bool> WaitUntilAsync(Func<bool> condition, TimeSpan timeout, CancellationToken token = default)
    {
        var sw = Stopwatch.StartNew();
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (condition()) return true;
            if (sw.Elapsed >= timeout) return false;
            await Task.Delay(300, token);
        }
    }

    // ---------- Schlüssel (X25519 über Windows-CNG, siehe WgKeys) ----------

    /// <summary>Erzeugt einen privaten Schlüssel bzw. mit <paramref name="preshared"/> einen Pre-shared Key.</summary>
    public static Task<string> GenerateKeyAsync(bool preshared = false) =>
        Task.FromResult(preshared ? WgKeys.GeneratePresharedKey() : WgKeys.GeneratePrivateKey());

    public static Task<string> PublicKeyAsync(string privateKey)
    {
        try { return Task.FromResult(WgKeys.PublicKey(privateKey)); }
        catch (Exception ex) when (ex is ArgumentException or System.Security.Cryptography.CryptographicException)
        {
            throw new InvalidOperationException("Öffentlicher Schlüssel konnte nicht berechnet werden. Ist der private Schlüssel gültig?", ex);
        }
    }

    static async Task<(int ExitCode, string Output)> RunAsync(string exe, CancellationToken token, params string[] args)
    {
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);

        using var p = Process.Start(psi) ?? throw new InvalidOperationException($"{exe} konnte nicht gestartet werden.");
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        cts.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            await p.WaitForExitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            try { p.Kill(true); } catch { /* ignorieren */ }
            _ = stdout.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            _ = stderr.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            if (token.IsCancellationRequested) throw;
            throw new TimeoutException($"{Path.GetFileName(exe)} reagiert nicht.");
        }
        return (p.ExitCode, ((await stdout) + (await stderr)).Trim());
    }
}
