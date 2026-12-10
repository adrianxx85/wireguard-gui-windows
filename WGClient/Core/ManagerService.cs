using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;

namespace WGClient.Core;

/// <summary>
/// Privilegierter Hintergrunddienst (LocalSystem), der Standardbenutzern über eine lokale Named Pipe
/// ausschließlich das Anzeigen (ohne Schlüssel), Verbinden und Trennen von bereits durch Administratoren
/// eingerichteten Tunneln erlaubt.
/// </summary>
internal static class ManagerService
{
    public const string ManagerSwitch = "/manager";
    public const string InstallSwitch = "/install-manager";
    public const string UninstallSwitch = "/uninstall-manager";

    static readonly SecurityIdentifier SystemSid = new(WellKnownSidType.LocalSystemSid, null);
    static readonly SecurityIdentifier AdministratorsSid = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    static readonly SecurityIdentifier InteractiveSid = new(WellKnownSidType.InteractiveSid, null);
    static readonly SecurityIdentifier NetworkSid = new(WellKnownSidType.NetworkSid, null);

    sealed class TunnelLockEntry
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public int RefCount;
    }

    static readonly Dictionary<string, TunnelLockEntry> TunnelLocks = new(StringComparer.OrdinalIgnoreCase);

    static async Task<IDisposable> AcquireTunnelLockAsync(string name, CancellationToken token)
    {
        TunnelLockEntry entry;
        lock (TunnelLocks)
        {
            if (!TunnelLocks.TryGetValue(name, out entry!))
                TunnelLocks[name] = entry = new TunnelLockEntry();
            entry.RefCount++;
        }
        try
        {
            await entry.Gate.WaitAsync(token).ConfigureAwait(false);
            return new TunnelLockReleaser(name, entry);
        }
        catch
        {
            ReleaseTunnelLockRef(name, entry, releaseGate: false);
            throw;
        }
    }

    static void ReleaseTunnelLockRef(string name, TunnelLockEntry entry, bool releaseGate)
    {
        if (releaseGate) entry.Gate.Release();
        var dispose = false;
        lock (TunnelLocks)
        {
            entry.RefCount--;
            if (entry.RefCount == 0 && TunnelLocks.TryGetValue(name, out var current) && ReferenceEquals(current, entry))
            {
                TunnelLocks.Remove(name);
                dispose = true;
            }
        }
        if (dispose) entry.Gate.Dispose();
    }

    sealed class TunnelLockReleaser(string name, TunnelLockEntry entry) : IDisposable
    {
        int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                ReleaseTunnelLockRef(name, entry, releaseGate: true);
        }
    }

    static string ExePath => Environment.ProcessPath ?? throw new InvalidOperationException("Programmpfad unbekannt.");
    public static string ServiceCommandLine => $"\"{ExePath}\" {ManagerSwitch}";

    public static bool IsAdministrator()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    public static void VerifyInstallation()
    {
        if (EmbeddedTunnel.IsAvailable) EmbeddedTunnel.VerifyInstallation();
        else ServiceFiles.Verify(ExePath);
    }

    public static int InstallAndStart()
    {
        VerifyInstallation();
        new TunnelStore().EnsureCreated();
        NativeServices.CreateOrUpdateAndStart(
            ManagerProtocol.ServiceName,
            "WG Client Manager",
            "Ermöglicht Standardbenutzern das Verbinden und Trennen eingerichteter WireGuard-Tunnel über WG Client.",
            ServiceCommandLine,
            autostart: true,
            unrestrictedSid: false);
        return 0;
    }

    public static int Uninstall()
    {
        NativeServices.StopAndDelete(ManagerProtocol.ServiceName, TimeSpan.FromSeconds(15));
        return 0;
    }

    // ---------- Windows Service Control Manager Host ----------

    static CancellationTokenSource? _serviceCts;
    static IntPtr _statusHandle;
    static ServiceMainDelegate? _serviceMainKeepAlive;
    static HandlerExDelegate? _handlerKeepAlive;

    public static int RunAsService()
    {
        VerifyInstallation();
        new TunnelStore().EnsureCreated();

        _serviceMainKeepAlive = ServiceMain;
        var table = new SERVICE_TABLE_ENTRY[]
        {
            new() { lpServiceName = ManagerProtocol.ServiceName, lpServiceProc = _serviceMainKeepAlive },
            new() { lpServiceName = null, lpServiceProc = null },
        };
        return StartServiceCtrlDispatcherW(table) ? 0 : 1;
    }

    static void ServiceMain(uint argc, IntPtr argv)
    {
        _handlerKeepAlive = ControlHandler;
        _statusHandle = RegisterServiceCtrlHandlerExW(ManagerProtocol.ServiceName, _handlerKeepAlive, IntPtr.Zero);
        if (_statusHandle == IntPtr.Zero) return;

        ReportStatus(SERVICE_START_PENDING, 0, 5000);
        using var cts = new CancellationTokenSource();
        _serviceCts = cts;

        try
        {
            VerifyInstallation();
            new TunnelStore().EnsureCreated();
            var serverTask = RunPipeServerAsync(ManagerProtocol.PipeName, CreatePipeSecurity(), HandleRequestAsync, cts.Token);
            ReportStatus(SERVICE_RUNNING, SERVICE_ACCEPT_STOP | SERVICE_ACCEPT_SHUTDOWN, 0);
            serverTask.GetAwaiter().GetResult();
            ReportStatus(SERVICE_STOPPED, 0, 0);
        }
        catch
        {
            ReportStatus(SERVICE_STOPPED, 0, 0, exitCode: 1);
        }
        finally
        {
            _serviceCts = null;
        }
    }

    static uint ControlHandler(uint control, uint eventType, IntPtr eventData, IntPtr context)
    {
        if (control is SERVICE_CONTROL_STOP or SERVICE_CONTROL_SHUTDOWN)
        {
            ReportStatus(SERVICE_STOP_PENDING, 0, 10000, checkPoint: 1);
            try { _serviceCts?.Cancel(); } catch (ObjectDisposedException) { }
            return 0;
        }
        if (control == SERVICE_CONTROL_INTERROGATE) return 0;
        return ERROR_CALL_NOT_IMPLEMENTED;
    }

    static void ReportStatus(uint state, uint controlsAccepted, uint waitHint, uint exitCode = 0, uint checkPoint = 0)
    {
        var status = new SERVICE_STATUS
        {
            dwServiceType = SERVICE_WIN32_OWN_PROCESS,
            dwCurrentState = state,
            dwControlsAccepted = controlsAccepted,
            dwWin32ExitCode = exitCode,
            dwCheckPoint = checkPoint,
            dwWaitHint = waitHint,
        };
        SetServiceStatus(_statusHandle, ref status);
    }

    // ---------- Named Pipe Server ----------

    static PipeSecurity CreatePipeSecurity()
    {
        var security = new PipeSecurity();
        // Besitzer explizit auf LocalSystem setzen (unabhängig von Gruppenrichtlinien für Administratoren-Besitz).
        security.SetOwner(SystemSid);
        // Remote-SMB-Zugriffe explizit blockieren; nur lokal/RDP angemeldete Benutzer zulassen.
        security.AddAccessRule(new PipeAccessRule(NetworkSid, PipeAccessRights.FullControl, AccessControlType.Deny));
        security.AddAccessRule(new PipeAccessRule(SystemSid, PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(AdministratorsSid, PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(InteractiveSid, PipeAccessRights.ReadWrite, AccessControlType.Allow));
        return security;
    }

    static NamedPipeServerStream CreatePipeInstance(string pipeName, PipeSecurity? security, bool firstInstance)
    {
        var options = PipeOptions.Asynchronous | (firstInstance ? PipeOptions.FirstPipeInstance : PipeOptions.None);
        return security is not null
            ? NamedPipeServerStreamAcl.Create(pipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
                PipeTransmissionMode.Byte, options, 0, 0, security)
            : new NamedPipeServerStream(pipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
                PipeTransmissionMode.Byte, options);
    }

    internal static async Task RunPipeServerAsync(
        string pipeName,
        PipeSecurity? security,
        Func<ManagerRequest, CancellationToken, Task<ManagerResponse>> handler,
        CancellationToken token)
    {
        const int maxConcurrentClients = 32;
        using var clientSlots = new SemaphoreSlim(maxConcurrentClients, maxConcurrentClients);
        var activeClients = new List<Task>();
        // Erste Instanz mit FirstPipeInstance erzwingen: verhindert das Anhängen an eine von Dritten besetzte Pipe.
        NamedPipeServerStream? nextPipe = CreatePipeInstance(pipeName, security, firstInstance: true);
        try
        {
            while (!token.IsCancellationRequested)
            {
                activeClients.RemoveAll(t => t.IsCompleted);
                if (nextPipe is null)
                {
                    // Sind keine Client-Instanzen mehr offen, erneut FirstPipeInstance erzwingen (Schutz gegen Pipe-Squatting).
                    var requireFirst = activeClients.Count == 0;
                    try { nextPipe = CreatePipeInstance(pipeName, security, firstInstance: requireFirst); }
                    catch when (token.IsCancellationRequested) { break; }
                    catch
                    {
                        try { await Task.Delay(100, token).ConfigureAwait(false); }
                        catch (OperationCanceledException) { break; }
                        continue;
                    }
                }

                var pipe = nextPipe;
                nextPipe = null;
                try
                {
                    await pipe.WaitForConnectionAsync(token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    await pipe.DisposeAsync().ConfigureAwait(false);
                    break;
                }
                catch
                {
                    await pipe.DisposeAsync().ConfigureAwait(false);
                    continue;
                }

                // Folgeinstanz anlegen, solange die verbundene Instanz noch offen ist, damit die Pipe-ACL im Kernel bestehen bleibt.
                if (!token.IsCancellationRequested)
                {
                    try { nextPipe = CreatePipeInstance(pipeName, security, firstInstance: false); }
                    catch { /* wird oben mit Backoff erneut versucht */ }
                }

                try { await clientSlots.WaitAsync(token).ConfigureAwait(false); }
                catch (OperationCanceledException)
                {
                    await pipe.DisposeAsync().ConfigureAwait(false);
                    break;
                }

                var clientTask = HandleClientAsync(pipe, handler, clientSlots, token);
                activeClients.RemoveAll(t => t.IsCompleted);
                activeClients.Add(clientTask);
            }
        }
        finally
        {
            if (nextPipe is not null) await nextPipe.DisposeAsync().ConfigureAwait(false);
            if (activeClients.Count > 0)
                await Task.WhenAny(Task.WhenAll(activeClients), Task.Delay(TimeSpan.FromSeconds(5))).ConfigureAwait(false);
        }
    }

    static async Task HandleClientAsync(
        NamedPipeServerStream pipe,
        Func<ManagerRequest, CancellationToken, Task<ManagerResponse>> handler,
        SemaphoreSlim clientSlots,
        CancellationToken token)
    {
        try
        {
            await using (pipe)
            {
                try
                {
                    using var readCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                    readCts.CancelAfter(TimeSpan.FromSeconds(10));
                    var request = await ManagerProtocol.ReadMessageAsync<ManagerRequest>(pipe, ManagerProtocol.MaxRequestBytes, readCts.Token)
                        .ConfigureAwait(false);
                    if (request is null) return;

                    ManagerResponse response;
                    try { response = await handler(request, token).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
                    catch (Exception ex) { response = new ManagerResponse(false, ex.Message); }

                    using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                    writeCts.CancelAfter(TimeSpan.FromSeconds(15));
                    await ManagerProtocol.WriteMessageAsync(pipe, response, writeCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { }
                catch (IOException) { }
                catch (Exception ex)
                {
                    try
                    {
                        using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                        writeCts.CancelAfter(TimeSpan.FromSeconds(5));
                        await ManagerProtocol.WriteMessageAsync(pipe, new ManagerResponse(false, ex.Message), writeCts.Token).ConfigureAwait(false);
                    }
                    catch { /* Client bereits getrennt */ }
                }
            }
        }
        finally { clientSlots.Release(); }
    }

    // ---------- Strikte Befehlsausführung (Allowlist) ----------

    static async Task<ManagerResponse> HandleRequestAsync(ManagerRequest request, CancellationToken token) =>
        request.Command switch
        {
            "ping" => new ManagerResponse(true),
            "list" => new ManagerResponse(true, Tunnels: BuildSnapshots()),
            "states" => await QueryStatesResponseAsync(token).ConfigureAwait(false),
            "connect" => await ConnectTunnelAsync(request.Name, token).ConfigureAwait(false),
            "disconnect" => await DisconnectTunnelAsync(request.Name, token).ConfigureAwait(false),
            "log" => await ReadLogAsync(request.Name, token).ConfigureAwait(false),
            _ => new ManagerResponse(false, "Unbekannter Befehl."),
        };

    static TunnelStore CreateStore()
    {
        var store = new TunnelStore();
        store.EnsureCreated();
        return store;
    }

    static string? ResolveExistingTunnel(TunnelStore store, string? requestedName)
    {
        if (string.IsNullOrWhiteSpace(requestedName)) return null;
        return store.ListNames().FirstOrDefault(n => n.Equals(requestedName, StringComparison.OrdinalIgnoreCase));
    }

    internal static TunnelSnapshot CreateSnapshot(string name, WgConfig original, TunnelOptions options, TunnelState state)
    {
        var effective = ConfigBuilder.Build(original, options);
        var usesManualRoutes = ConfigBuilder.UsesManualRoutes(original);
        var routingSummary = ConfigBuilder.DescribeRouting(original, options, effective);

        // Sicherheit: PrivateKey und PresharedKey werden NIEMALS über die Pipe übertragen.
        return new TunnelSnapshot(
            Name: name,
            Options: options,
            AddressText: original.Interface?.Get("Address") ?? "—",
            PeerCount: original.Peers.Count(),
            UsesManualRoutes: usesManualRoutes,
            SupportsKillSwitch: ConfigBuilder.SupportsKillSwitch(original),
            RoutingSummary: routingSummary,
            AllowedIpsPreview: effective.Peers.FirstOrDefault()?.Get("AllowedIPs") ?? "",
            EffectivePreview: effective.Serialize(maskSecrets: true),
            State: state);
    }

    static List<TunnelSnapshot> BuildSnapshots()
    {
        var store = CreateStore();
        var result = new List<TunnelSnapshot>();
        foreach (var name in store.ListNames())
        {
            try
            {
                var profile = store.ReadProfile(name);
                var cfg = WgConfig.Parse(profile.Config);
                var opts = profile.Options ?? TunnelOptions.FromConfig(cfg);
                opts.UpdateImportedDefaults(cfg);
                result.Add(CreateSnapshot(name, cfg, opts, WireGuardService.GetState(name)));
            }
            catch { /* defekte Einzelprofile überspringen */ }
        }
        return result;
    }

    static async Task<ManagerResponse> QueryStatesResponseAsync(CancellationToken token)
    {
        var store = CreateStore();
        var fingerprint = store.GetProfilesFingerprint();
        var result = new List<TunnelStateSnapshot>();
        foreach (var name in store.ListNames())
        {
            token.ThrowIfCancellationRequested();
            var state = WireGuardService.GetState(name);
            var stats = state == TunnelState.Running ? await WireGuardService.GetStatsAsync(name, token).ConfigureAwait(false) : null;
            result.Add(new TunnelStateSnapshot(name, state, stats));
        }
        return new ManagerResponse(true, States: result, ProfilesFingerprint: fingerprint);
    }

    /// <summary>Verbindet ohne Pipe (erhöhter Prozess, Manager-Dienst nicht erreichbar).</summary>
    internal static async Task<bool> ConnectLocalAsync(string name, CancellationToken token = default) =>
        (await ConnectTunnelAsync(name, token).ConfigureAwait(false)).Running ?? false;

    /// <summary>Trennt ohne Pipe (erhöhter Prozess, Manager-Dienst nicht erreichbar).</summary>
    internal static Task DisconnectLocalAsync(string name, CancellationToken token = default) =>
        DisconnectTunnelAsync(name, token);

    static async Task<ManagerResponse> ConnectTunnelAsync(string? requestedName, CancellationToken token)
    {
        var store = CreateStore();
        var name = ResolveExistingTunnel(store, requestedName)
            ?? throw new InvalidOperationException("Der angeforderte Tunnel existiert nicht.");
        using var _ = await AcquireTunnelLockAsync(name, token).ConfigureAwait(false);
        var profile = store.ReadProfile(name);
        var original = WgConfig.Parse(profile.Config);
        var opts = profile.Options ?? TunnelOptions.FromConfig(original);
        opts.UpdateImportedDefaults(original);
        var effective = ConfigBuilder.Build(original, opts);
        var errors = effective.Validate();
        if (errors.Count > 0) throw new InvalidOperationException(string.Join(Environment.NewLine, errors));

        var running = await WireGuardService.ConnectAsync(name, opts.Autostart, () => store.WriteActive(name, effective.Serialize()), token)
            .ConfigureAwait(false);
        return new ManagerResponse(true, Running: running, State: WireGuardService.GetState(name));
    }

    static async Task<ManagerResponse> DisconnectTunnelAsync(string? requestedName, CancellationToken token)
    {
        var store = CreateStore();
        var name = ResolveExistingTunnel(store, requestedName)
            ?? throw new InvalidOperationException("Der angeforderte Tunnel existiert nicht.");
        using var _ = await AcquireTunnelLockAsync(name, token).ConfigureAwait(false);
        await WireGuardService.DisconnectAsync(name, token).ConfigureAwait(false);
        return new ManagerResponse(true, State: WireGuardService.GetState(name));
    }

    static async Task<ManagerResponse> ReadLogAsync(string? requestedFilter, CancellationToken token)
    {
        var store = CreateStore();
        string? filter = null;
        if (!string.IsNullOrWhiteSpace(requestedFilter))
            filter = ResolveExistingTunnel(store, requestedFilter)
                ?? throw new InvalidOperationException("Der angeforderte Tunnel existiert nicht.");
        var log = await WireGuardService.DumpLogAsync(filter, token: token).ConfigureAwait(false);
        return new ManagerResponse(true, Log: log);
    }

    // ---------- Win32 SCM P/Invoke ----------

    delegate void ServiceMainDelegate(uint argc, IntPtr argv);
    delegate uint HandlerExDelegate(uint control, uint eventType, IntPtr eventData, IntPtr context);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct SERVICE_TABLE_ENTRY
    {
        public string? lpServiceName;
        public ServiceMainDelegate? lpServiceProc;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct SERVICE_STATUS
    {
        public uint dwServiceType, dwCurrentState, dwControlsAccepted, dwWin32ExitCode,
                    dwServiceSpecificExitCode, dwCheckPoint, dwWaitHint;
    }

    const uint SERVICE_WIN32_OWN_PROCESS = 0x10;
    const uint SERVICE_STOPPED = 1;
    const uint SERVICE_START_PENDING = 2;
    const uint SERVICE_STOP_PENDING = 3;
    const uint SERVICE_RUNNING = 4;
    const uint SERVICE_ACCEPT_STOP = 0x1;
    const uint SERVICE_ACCEPT_SHUTDOWN = 0x4;
    const uint SERVICE_CONTROL_STOP = 1;
    const uint SERVICE_CONTROL_INTERROGATE = 4;
    const uint SERVICE_CONTROL_SHUTDOWN = 5;
    const uint ERROR_CALL_NOT_IMPLEMENTED = 120;

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool StartServiceCtrlDispatcherW(SERVICE_TABLE_ENTRY[] serviceTable);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern IntPtr RegisterServiceCtrlHandlerExW(string serviceName, HandlerExDelegate handler, IntPtr context);

    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool SetServiceStatus(IntPtr statusHandle, ref SERVICE_STATUS status);
}
