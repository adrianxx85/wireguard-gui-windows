using System.ComponentModel;
using System.Diagnostics;
using WGClient.Core;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace WGClient;

/// <summary>
/// Führt eine Aktion aus einer Desktop-Verknüpfung (<c>/connect</c>, <c>/disconnect</c>, <c>/toggle</c>) ohne Hauptfenster aus.
/// Fortschritt und Ergebnis erscheinen kurz im Infobereich, Fehler als Meldung.
/// </summary>
internal static class TunnelCommandRunner
{
    public static int Run(TunnelAction action, string name)
    {
        Forms.Application.EnableVisualStyles();
        Forms.Application.SetCompatibleTextRenderingDefault(false);
        SynchronizationContext.SetSynchronizationContext(new Forms.WindowsFormsSynchronizationContext());
        using var context = new RunnerContext(action, name);
        Forms.Application.Run(context);
        return context.ExitCode;
    }

    static string Progress(TunnelAction action, string name) => action switch
    {
        TunnelAction.Connect => $"Verbinde \"{name}\" …",
        TunnelAction.Disconnect => $"Trenne \"{name}\" …",
        _ => $"Schalte \"{name}\" um …",
    };

    static string FailureTitle(TunnelAction action) => action switch
    {
        TunnelAction.Connect => "Verbinden fehlgeschlagen",
        TunnelAction.Disconnect => "Trennen fehlgeschlagen",
        _ => "Umschalten fehlgeschlagen",
    };

    static string Truncate(string text) => text.Length > 63 ? text[..62] + "…" : text;

    sealed class RunnerContext : Forms.ApplicationContext
    {
        static readonly TimeSpan ResultDisplayTime = TimeSpan.FromSeconds(6);

        readonly TunnelAction _action;
        readonly string _name;
        readonly Drawing.Icon _image = TrayIcon.CreateIcon(TrayIcon.OffColor);
        readonly Forms.NotifyIcon _icon;
        readonly Forms.Timer _startTimer = new() { Interval = 1 };
        readonly Forms.Timer _exitTimer = new() { Interval = (int)ResultDisplayTime.TotalMilliseconds };
        bool _exited;

        public int ExitCode { get; private set; } = 1;

        public RunnerContext(TunnelAction action, string name)
        {
            _action = action;
            _name = name;
            _icon = new Forms.NotifyIcon
            {
                Icon = _image,
                Text = Truncate("WG Client – " + Progress(action, name)),
                Visible = true,
            };
            _icon.BalloonTipClicked += (_, _) => ExitThread();
            _icon.BalloonTipClosed += (_, _) => ExitThread();
            _exitTimer.Tick += (_, _) => ExitThread();
            // Erst innerhalb der laufenden Nachrichtenschleife starten, damit ExitThread() nie vor Application.Run feuert.
            _startTimer.Tick += (_, _) =>
            {
                _startTimer.Stop();
                _ = RunAsync();
            };
            _startTimer.Start();
        }

        async Task RunAsync()
        {
            try
            {
                var control = await TunnelCommand.ResolveControlAsync(ManagerService.IsAdministrator());
                var message = await TunnelCommand.ExecuteAsync(_action, _name, control);
                ExitCode = 0;
                _icon.Text = Truncate("WG Client – " + message);
                _icon.ShowBalloonTip((int)ResultDisplayTime.TotalMilliseconds, "WG Client", message, Forms.ToolTipIcon.Info);
                _exitTimer.Start(); // falls Windows keine Benachrichtigung anzeigt (z. B. „Nicht stören“)
            }
            catch (ElevationRequiredException ex)
            {
                _icon.Visible = false;
                var answer = Forms.MessageBox.Show(
                    ex.Message + "\n\nDie Aktion mit Administratorrechten ausführen?",
                    "WG Client", Forms.MessageBoxButtons.YesNo, Forms.MessageBoxIcon.Question);
                if (answer == Forms.DialogResult.Yes && TryRelaunchElevated()) ExitCode = 0;
                ExitThread();
            }
            catch (Exception ex)
            {
                _icon.Visible = false;
                Forms.MessageBox.Show(ex.Message, "WG Client – " + FailureTitle(_action),
                    Forms.MessageBoxButtons.OK, Forms.MessageBoxIcon.Error);
                ExitThread();
            }
        }

        bool TryRelaunchElevated()
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe)) return false;
            try
            {
                var psi = new ProcessStartInfo(exe)
                {
                    UseShellExecute = true,
                    Verb = "runas",
                };
                psi.ArgumentList.Add(TunnelCommand.Switch(_action));
                psi.ArgumentList.Add(_name);
                using var _ = Process.Start(psi);
                return true;
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) // ERROR_CANCELLED (UAC abgebrochen)
            {
                return false;
            }
        }

        protected override void ExitThreadCore()
        {
            if (_exited) return;
            _exited = true;
            _startTimer.Stop();
            _exitTimer.Stop();
            _icon.Visible = false;
            base.ExitThreadCore();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _startTimer.Dispose();
                _exitTimer.Dispose();
                _icon.Dispose();
                _image.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
