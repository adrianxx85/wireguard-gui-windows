namespace WGClient.Core;

public enum TunnelAction { Connect, Disconnect, Toggle }

/// <summary>Ein Zugang zum Verbinden/Trennen: über den Manager-Dienst oder (erhöht) direkt.</summary>
internal interface ITunnelControl
{
    Task<IReadOnlyList<(string Name, TunnelState State)>> GetStatesAsync();
    Task<bool> ConnectAsync(string name);
    Task DisconnectAsync(string name);
}

/// <summary>Der Manager-Dienst ist nicht erreichbar und der Prozess läuft ohne Administratorrechte.</summary>
internal sealed class ElevationRequiredException() : Exception("Der Dienst „WG Client Manager“ ist nicht erreichbar.");

/// <summary>
/// Kommandozeilen-Aktionen für Desktop-Verknüpfungen: <c>WGClient.exe /connect "Name"</c>,
/// <c>/disconnect "Name"</c> oder <c>/toggle "Name"</c> – ohne Hauptfenster.
/// </summary>
internal static class TunnelCommand
{
    public const string ConnectSwitch = "/connect";
    public const string DisconnectSwitch = "/disconnect";
    public const string ToggleSwitch = "/toggle";

    public static string Switch(TunnelAction action) => action switch
    {
        TunnelAction.Connect => ConnectSwitch,
        TunnelAction.Disconnect => DisconnectSwitch,
        _ => ToggleSwitch,
    };

    public static bool TryParse(string[] args, out TunnelAction action, out string name)
    {
        action = default;
        name = "";
        if (args.Length != 2 || string.IsNullOrWhiteSpace(args[1]) || args[1].Contains('"')) return false;
        switch (args[0].ToLowerInvariant())
        {
            case ConnectSwitch: action = TunnelAction.Connect; break;
            case DisconnectSwitch: action = TunnelAction.Disconnect; break;
            case ToggleSwitch: action = TunnelAction.Toggle; break;
            default: return false;
        }
        name = args[1].Trim();
        return true;
    }

    /// <summary>Wählt den Zugang: Manager-Dienst, sonst direkt (nur mit Administratorrechten).</summary>
    public static async Task<ITunnelControl> ResolveControlAsync(bool isAdmin)
    {
        if (await ManagerClient.PingAsync().ConfigureAwait(false)) return new ManagerControl();
        if (isAdmin) return new DirectControl();
        throw new ElevationRequiredException();
    }

    /// <returns>Meldung für den Benutzer.</returns>
    public static async Task<string> ExecuteAsync(TunnelAction action, string requestedName, ITunnelControl control)
    {
        var states = await control.GetStatesAsync().ConfigureAwait(false);
        var match = states.FirstOrDefault(s => s.Name.Equals(requestedName, StringComparison.OrdinalIgnoreCase));
        if (match.Name is null)
            throw new InvalidOperationException($"Der Tunnel \"{requestedName}\" ist nicht eingerichtet.");

        var (name, state) = match;
        var connected = state is TunnelState.Running or TunnelState.Starting;
        var connect = action switch
        {
            TunnelAction.Connect => true,
            TunnelAction.Disconnect => false,
            _ => !connected,
        };

        if (connect)
        {
            // Ein laufender oder startender Tunnel wird nicht neu gestartet – das würde bestehende Verbindungen unterbrechen.
            if (state == TunnelState.Running) return $"\"{name}\" ist bereits verbunden.";
            if (state == TunnelState.Starting) return $"\"{name}\" verbindet bereits …";
            var running = await control.ConnectAsync(name).ConfigureAwait(false);
            return running
                ? $"\"{name}\" verbunden."
                : $"\"{name}\" startet noch (WireGuard wartet z. B. auf Netzwerk/DNS).";
        }

        if (state == TunnelState.Disconnected) return $"\"{name}\" ist nicht verbunden.";
        await control.DisconnectAsync(name).ConfigureAwait(false);
        return $"\"{name}\" getrennt.";
    }

    sealed class ManagerControl : ITunnelControl
    {
        public async Task<IReadOnlyList<(string Name, TunnelState State)>> GetStatesAsync() =>
            (await ManagerClient.GetStatesAsync().ConfigureAwait(false)).Select(s => (s.Name, s.State)).ToList();

        public Task<bool> ConnectAsync(string name) => ManagerClient.ConnectAsync(name);
        public Task DisconnectAsync(string name) => ManagerClient.DisconnectAsync(name);
    }

    sealed class DirectControl : ITunnelControl
    {
        public Task<IReadOnlyList<(string Name, TunnelState State)>> GetStatesAsync()
        {
            var store = new TunnelStore();
            store.EnsureCreated();
            IReadOnlyList<(string, TunnelState)> result = store.ListNames().Select(n => (n, WireGuardService.GetState(n))).ToList();
            return Task.FromResult(result);
        }

        public Task<bool> ConnectAsync(string name) => ManagerService.ConnectLocalAsync(name);
        public Task DisconnectAsync(string name) => ManagerService.DisconnectLocalAsync(name);
    }
}
