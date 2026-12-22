using System.Diagnostics;

namespace NovaTouchUpdater;

public sealed partial class MainForm
{
    private readonly ContextMenuStrip hostActionsMenu = new();
    private HostState? contextHost;
    private Task hostActionTask = Task.CompletedTask;
    private Func<IWorkerRunner> createCommandRunner = () => new WorkerRunner("NovaTouchUpdater.RemoteCommand.ps1");
    private Func<string, string, bool>? confirmHostAction = null;
    private Action<string, string>? showHostCommandReport = null;
    private Func<HostConsoleOptions, CancellationToken, Task<bool>> openHostConsole = (options, ct) => HostConsole.OpenAsync(options, ct);
    private Action<ProcessStartInfo> launchHostExplorer = start => { using var process = Process.Start(start); };
    private Action<string> launchHostVnc = HostVnc.Open;
    private readonly List<string> irisCommandHistory = [];

    private void ConfigureHostActionsMenu()
    {
        hostActionsMenu.Font = Font;
        Add("hostVnc", "VNC Fernwartung starten", OpenHostVnc);
        Add("hostUpdate", "Update", async host => await UpdateSingleHostAsync(host));
        Add("hostExplorer", "Explorer öffnen", host => { OpenHostExplorer(host); return Task.CompletedTask; });
        Add("hostCommand", "Eingabeaufforderung", ShowHostCommandAsync);
        Add("hostIrisTerminal", IrisTerminalForm.Title, host => { ShowIrisTerminal([host]); return Task.CompletedTask; });
        hostActionsMenu.Items.Add(new ToolStripSeparator());
        Add("hostCollectLogs", "Collect Logs", CollectHostLogsAsync);
        hostActionsMenu.Items.Add(new ToolStripSeparator());
        Add("hostPaymentConfig", "Nt.Payment konfigurieren", host =>
        {
            ShowPaymentConfig([host]);
            return Task.CompletedTask;
        });
        hostActionsMenu.Items.Add(new ToolStripSeparator());
        Add("hostConnect", "Connect", CheckRemoteHostConnectionAsync);
        Add("hostWinRm", "WinRM konfigurieren", host => { ShowWinRmConfiguration([host], [host.Host], allowUnconfirmedClientSetup: true); return Task.CompletedTask; });
        hostActionsMenu.Items.Add(new ToolStripSeparator { Name = "hostWinRmSeparator" });
        Add("hostRestartPos", "NovaTouch POS neustarten", host => RunHostActionsAsync([host], false, true, false, false, false));
        Add("hostRestartPayment", "Nt.Payment neustarten", host => RestartHostServiceAsync(host, UpdateComponents.Payment));
        Add("hostRestartFiscal", "Nt.Fiskal neustarten", host => RestartHostServiceAsync(host, UpdateComponents.Fiscal));
        Add("hostRestartServerSuite", "NT3.Server.Suite neustarten", host => RestartHostServiceAsync(host, UpdateComponents.ServerSuite));
        hostActionsMenu.Items.Add(new ToolStripSeparator());
        Add("hostRemove", "Client entfernen", host => { RemoveRemoteHost(host); return Task.CompletedTask; });

        void Add(string name, string text, Func<HostState, Task> action)
        {
            var item = new ToolStripMenuItem(text) { Name = name };
            item.Click += async (_, _) =>
            {
                HostState? host = contextHost;
                if (host is null || !hosts.Contains(host) || !CanStartHostScan || !hostActionTask.IsCompleted) return;
                if (name is "hostUpdate" or "hostCommand" or "hostCollectLogs" or "hostPaymentConfig" && IsUnreachableRemoteHost(host)) return;
                if (name == "hostExplorer" && !HasHostConnection(host)) return;
                if (name == "hostConnect" && HasHostConnection(host)) return;
                hostActionTask = action(host);
                await hostActionTask;
            };
            hostActionsMenu.Items.Add(item);
        }
    }

    private ContextMenuStrip PrepareHostActionsMenu(HostState host)
    {
        contextHost = host;
        bool idle = CanStartHostScan && hostActionTask.IsCompleted && hosts.Contains(host);
        foreach (ToolStripItem item in hostActionsMenu.Items) item.Enabled = idle;
        bool connectionActions = !HasHostConnection(host);
        hostActionsMenu.Items["hostWinRmSeparator"]!.Visible = connectionActions;
        hostActionsMenu.Items["hostConnect"]!.Visible = hostActionsMenu.Items["hostWinRm"]!.Visible = connectionActions;
        hostActionsMenu.Items["hostVnc"]!.Visible = !host.IsLocal;
        hostActionsMenu.Items["hostConnect"]!.ToolTipText = "Nur die WinRM-Verbindung dieses Clients erneut prüfen.";
        hostActionsMenu.Items["hostUpdate"]!.Enabled = hostActionsMenu.Items["hostCommand"]!.Enabled = idle && !IsUnreachableRemoteHost(host);
        hostActionsMenu.Items["hostCollectLogs"]!.Enabled = idle && !IsUnreachableRemoteHost(host);
        hostActionsMenu.Items["hostCollectLogs"]!.ToolTipText = "Payment-, Fiskal-, Server.suite- und POS-Logs dieses Hosts neben der Updater-EXE sammeln.";
        hostActionsMenu.Items["hostExplorer"]!.Enabled = idle && HasHostConnection(host);
        hostActionsMenu.Items["hostExplorer"]!.ToolTipText = host.IsLocal ? "Windows-Explorer auf dem lokalen Systemlaufwerk öffnen."
            : HasHostConnection(host) ? "Explorer über die administrative Freigabe C$ öffnen. Anmeldung über Windows."
            : "Erst nach erfolgreicher Verbindungsprüfung verfügbar.";
        hostActionsMenu.Items["hostCommand"]!.ToolTipText = host.IsLocal ? "Eingabeaufforderung als Administrator öffnen." : "Interaktive PowerShell mit Administratorrechten über die eingestellte WinRM-Verbindung öffnen.";
        hostActionsMenu.Items["hostRestartPos"]!.Enabled = idle && (host.InstalledPrograms.Any(program => program.Kind == "pos") || HasInstalledVersion(host.PosVersion));
        hostActionsMenu.Items["hostRestartPayment"]!.Enabled = idle && HasService(host, "payment");
        hostActionsMenu.Items["hostPaymentConfig"]!.Enabled = idle && CanConfigurePayment(host);
        hostActionsMenu.Items["hostRestartFiscal"]!.Enabled = idle && HasService(host, "fiscal");
        hostActionsMenu.Items["hostRestartServerSuite"]!.Enabled = idle && HasService(host, "serversuite");
        hostActionsMenu.Items["hostRemove"]!.Enabled = idle && !host.IsLocal;
        hostActionsMenu.Items["hostRemove"]!.ToolTipText = host.IsLocal ? "Der lokale Rechner gehört automatisch zur Ansicht." : "Nur diesen Client aus der Hostliste entfernen.";
        UiTheme.StyleMenu(hostActionsMenu);
        return hostActionsMenu;
    }

    private static bool HasService(HostState host, string kind) => host.Services.Any(service => service.Kind == kind && service.ServiceExists);
    internal static bool CanConfigurePayment(HostState host) => HasHostConnection(host) && HasService(host, "payment");

    private void ShowPaymentConfig(HostState[] candidates)
    {
        var targets = candidates.Where(CanConfigurePayment).ToArray();
        if (!CanStartHostScan || targets.Length == 0 || !ValidateTargetCredentials(targets)) return;
        using var dialog = new PaymentConfigDialog(targets, runner, HostRequest, (int)nUpdate.Value);
        dialog.ShowDialog(this);
    }

    private static bool IsUnreachableRemoteHost(HostState host) => !host.IsLocal && host.Connection == "Nicht erreichbar";
    private static bool HasHostConnection(HostState host) => host.IsLocal || host.Connection == "Verbunden";
    private static bool HasInstalledVersion(string version) => Version.TryParse(version, out _);

    private async Task UpdateSingleHostAsync(HostState host)
    {
        if (!CanStartHostScan || !hosts.Contains(host)) return;
        if (!host.Scanned)
        {
            await StartHostScan([host]);
            if (host.Result == "Abgebrochen") return;
        }
        if (host.Scanned && hosts.Contains(host)) await RunUpdatesForHostsAsync(false, [host]);
    }

    private bool ConfirmHostCommand(string message, string title) => confirmHostAction?.Invoke(message, title) ??
        AppMessageBox.Show(this, message, title, MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes;

    private Task RestartHostServiceAsync(HostState host, UpdateComponents component)
    {
        string kind = component == UpdateComponents.Payment ? "payment" : component == UpdateComponents.Fiscal ? "fiscal" : "serversuite";
        if (!HasService(host, kind) || !ConfirmHostCommand(HostUpdateState.Label(component) + " auf " + host.DisplayName + " neu starten?", "Dienst neu starten"))
            return Task.CompletedTask;
        return RunHostActionsAsync([host], false, false, component == UpdateComponents.Payment, component == UpdateComponents.Fiscal, component == UpdateComponents.ServerSuite);
    }

    private void RemoveRemoteHost(HostState host)
    {
        if (!CanStartHostScan || host.IsLocal || !hosts.Contains(host)) return;
        ApplyRemoteHosts(hosts.Where(candidate => !candidate.IsLocal && candidate != host).Select(candidate => candidate.Host).ToArray(), "Hostliste");
    }

    private void ShowIrisTerminal(HostState[] selected)
    {
        if (!CanStartHostScan || selected.Length == 0 || !ValidateTargetCredentials(selected)) return;
        using var dialog = new IrisTerminalForm(selected, runner, (int)nUpdate.Value, HostRequest, irisCommandHistory);
        dialog.ShowDialog(this);
    }

    private WorkerRequest HostRequest(HostState host) => new()
    {
        Host = host.Host, LocalExecution = host.IsLocal,
        Username = host.IsLocal ? "" : txtUser.Text.Trim(), Password = host.IsLocal ? "" : txtPassword.Text,
        UseSsl = !host.IsLocal && chkSsl.Checked, HttpsPort = (int)nHttpsPort.Value
    };

    private Task OpenHostVnc(HostState host)
    {
        if (host.IsLocal) return Task.CompletedTask;
        try
        {
            launchHostVnc(host.Host);
            Log(host.Host, "VNC Viewer gestartet.");
        }
        catch (Exception ex)
        {
            Log(host.Host, "VNC-Start fehlgeschlagen: " + ex.Message);
            AppMessageBox.Show(this, ex.Message, "VNC Fernwartung starten", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        return Task.CompletedTask;
    }

    private void OpenHostExplorer(HostState host)
    {
        if (IsDisposed || !CanStartHostScan || !hosts.Contains(host) || !HasHostConnection(host)) return;
        try
        {
            ProcessStartInfo start = HostExplorer.CreateStartInfo(host);
            launchHostExplorer(start);
            Log(host.Host, "Explorer geöffnet: " + start.ArgumentList[0]);
        }
        catch (Exception ex)
        {
            Log(host.Host, "Explorer öffnen fehlgeschlagen: " + ex.Message);
            if (!IsDisposed) AppMessageBox.Show(this, ex.Message, "Explorer öffnen", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private async Task ShowHostCommandAsync(HostState host)
    {
        if (!CanStartHostScan || !hosts.Contains(host) || IsUnreachableRemoteHost(host) || !ValidateTargetCredentials([host])) return;
        var options = host.IsLocal ? new HostConsoleOptions(host.Host, true)
            : new HostConsoleOptions(host.Host, false, txtUser.Text.Trim(), txtPassword.Text, chkSsl.Checked, (int)nHttpsPort.Value);
        try
        {
            bool opened = await openHostConsole(options, appLifetime.Token);
            Log(host.Host, opened ? "Interaktive Konsole geöffnet: " + (host.IsLocal ? "CMD als Administrator" : "PowerShell / WinRM") : "Start der Eingabeaufforderung abgebrochen.");
        }
        catch (OperationCanceledException) when (appLifetime.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Log(host.Host, "Konsole öffnen fehlgeschlagen: " + ex.Message);
            if (!IsDisposed) AppMessageBox.Show(this, ex.Message, "Eingabeaufforderung", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }
}
