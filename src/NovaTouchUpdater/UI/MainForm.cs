using System.Collections.Concurrent;
using System.Diagnostics;
using System.Drawing;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace NovaTouchUpdater;

public sealed partial class MainForm : Form
{
    private readonly List<HostState> hosts = [];
    private readonly object logLock = new();
    private readonly IWorkerRunner runner;
    private readonly IWorkerRunner connectionRunner;
    private readonly System.Windows.Forms.Timer connectionTimer = new() { Interval = 10000 };
    private CancellationTokenSource? connectionCancellation;
    private bool connectionCheckRunning;
    private bool connectionScanPaused;
    private bool connectionClosing;
    private bool resourcesDisposed;
    private int connectionGeneration;
    private readonly string logFile;
    private readonly AppDataPaths userDataPaths;
    private readonly string? startupConfigPath;
    private CancellationTokenSource? cancellation;
    private bool busy;
    private bool fittingColumns;
    private bool changingHostSelection;
    private bool selfUpdating;
    private bool checkingRelease;
    private bool startupConfigLoaded;
    private Task applicationStartupTask = Task.CompletedTask;
    private Task hostScanTask = Task.CompletedTask;
    private bool startupPackageSearch;
    private CancellationTokenSource? hostScanCancellation;
    private CancellationTokenSource? selfUpdateCancellation;
    private Func<AppRelease, bool>? confirmApplicationUpdate = null;
    private AppRelease? availableRelease;
    private readonly HttpClient releaseHttp;
    private readonly HttpClient feedbackHttp = new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = Timeout.InfiniteTimeSpan };
    private readonly CancellationTokenSource appLifetime = new();
    private readonly System.Windows.Forms.Timer releaseTimer = new() { Interval = 30 * 60 * 1000 };
    private readonly LinkLabel updateNotice = new() { Name = "updateNotice", Text = "Neue Version verfügbar", Visible = false, LinkColor = Color.FromArgb(22, 125, 65) };
    private readonly Button btnFeedback = Button("Report issue");
    private readonly Button btnAdministrator = new AdministratorButton();
    private Func<bool> restartAsAdministrator = AppElevation.Restart;
    private bool restartingAsAdministrator;
    private readonly ToolTip updateToolTip = new();
    private string? winRmCertificatePath;
    private string? winRmPrivateKeyPath;

    private readonly DataGridView table = new HostTable();
    private readonly ComboBox statusFilter = new AppComboBox();
    private readonly FlowLayoutPanel hostSelectionBar = FlowRow();
    private readonly Label lblFile = new();
    private readonly Label lblSummary = new();
    private readonly Label lblSelection = new() { Name = "hostSelection", AutoSize = true, Anchor = AnchorStyles.Left };
    private readonly TextBox txtUser = new();
    private readonly TextBox txtPassword = new();
    private readonly TextBox txtRemotePath = new();
    private readonly NumericUpDown nScan = new AppNumericUpDown();
    private readonly NumericUpDown nUpdate = new AppNumericUpDown();
    private readonly NumericUpDown nHttpsPort = new AppNumericUpDown();
    private readonly CheckBox chkSsl = new AppToggleSwitch();
    private readonly CheckBox chkIrisTls = new AppToggleSwitch { Name = "irisUseTls", Text = "IRIS-Verbindung mit TLS", AutoSize = true, Anchor = AnchorStyles.Left };
    private readonly CheckBox chkCompileAfterInstallation = new AppToggleSwitch { Name = "compileAfterInstallation", Text = "nach Installation kompilieren", AutoSize = true, Anchor = AnchorStyles.Left };
    private readonly CheckBox chkUploadToZzzSoftware = new AppToggleSwitch { Name = "uploadToZzzSoftware", Text = "Installationspakete in Datenbank hochladen", Checked = true, AutoSize = true, Anchor = AnchorStyles.Left };
    private readonly CheckBox chkRestartPosAfterUpdate = new AppToggleSwitch { Name = "restartPosAfterUpdate", Text = "NovaTouch POS nach Datenbank-upload neu starten", AutoSize = true, Anchor = AnchorStyles.Left };
    private readonly CheckBox chkForceUpdate = new AppToggleSwitch();
    private readonly CheckBox chkSkipZipTransfer = new AppToggleSwitch();
    private readonly CheckBox chkSkipLocalPackageCopy = new AppToggleSwitch();
    private readonly CheckBox chkSkipRemotePackageCopy = new AppToggleSwitch();
    private readonly CheckBox chkScanOnStartup = new AppToggleSwitch { Checked = true };
    private readonly ProgressBar progress = new AppProgressBar();
    private readonly Button btnImport = Button("Hostliste laden");
    private readonly Button btnEditHosts = Button("Host bearbeiten");
    private readonly Button btnWinRm = new AppButton { Text = "WinRM\nkonfigurieren", AccessibleName = "WinRM konfigurieren", AutoSize = false,
        Size = new Size(128, 38), Font = new Font("Segoe UI", 8.5F, FontStyle.Bold), Padding = Padding.Empty };
    private readonly Button btnDatabaseCheck = Button("Check Database");
    private readonly Button btnIrisTerminal = Button(IrisTerminalForm.Title);
    private readonly Button btnPaymentConfig = Button("Nt.Payment Konfigurieren");
    private readonly Button btnUpdate = Button("Update starten");
    private readonly Button btnServicePacks = new AppButton { Name = "importServicePacks", Text = "Servicepacks\neinspielen", AutoSize = false,
        Size = new Size(128, 38), Font = new Font("Segoe UI", 8.5F, FontStyle.Bold), Padding = Padding.Empty };
    private readonly Button btnCompileSoftware = new AppButton { Name = "compileSoftwarePackages", Text = "Softwarepakete\nkompilieren", AutoSize = false,
        Size = new Size(142, 38), Font = new Font("Segoe UI", 8.5F, FontStyle.Bold), Padding = Padding.Empty };
    private BetaFeatureGate? betaFeatures;
    private Action? showBetaActivated = null;
    private readonly Button btnTransfer = new SectionNavigationButton("Upload", SectionNavigationIcon.Upload);
    private readonly Button btnSendCommand = new SectionNavigationButton("Befehl senden", SectionNavigationIcon.Command);
    private readonly Button btnRetry = Button("Fehler erneut versuchen");
    private readonly Button btnExport = new SectionNavigationButton("Protokoll / HTML-Bericht", SectionNavigationIcon.Report);
    private readonly Button btnCancel = Button("Abbrechen");
    private readonly Button btnSelectAll = Button("Alle auswählen");
    private readonly Button btnClearSelection = Button("Auswahl aufheben");
    private bool hasCompletedUpdate;

    private string paymentZip = "";
    private string fiscalZip = "";
    private string serverSuiteZip = "";
    private string paymentVersion = "";
    private string fiscalVersion = "";
    private string serverSuiteVersion = "";
    private string paymentHash = "";
    private string fiscalHash = "";
    private string serverSuiteHash = "";
    private int completed;
    private int total;
    private string activeUser = "";
    private string activePassword = "";
    private bool activeSsl;
    private int activeHttpsPort = 5986;
    private bool activeForceUpdate;
    private int activeUpdateParallelism = 8;
    private const string DefaultRemoteInstallPath = @"C:\install\Novacom";
    private string activeRemoteInstallPath = DefaultRemoteInstallPath;
    private string activeLocalInstallPath = DefaultRemoteInstallPath;
    private bool activeSkipZipTransfer;
    private bool activeSkipLocalPackageCopy;
    private bool activeSkipRemotePackageCopy;
    private bool lastUpdateForce;

    public MainForm() : this(preview: false) { }

    // Off-screen design previews use synthetic rows and never load the user's
    // config, start monitoring, check releases or write an application log.
    internal MainForm(bool preview, IWorkerRunner? worker = null, IWorkerRunner? monitoringWorker = null, HttpClient? appReleaseHttp = null, AppDataPaths? dataPaths = null)
    {
        userDataPaths = dataPaths ?? AppDataPaths.ForCurrentUser();
        releaseHttp = appReleaseHttp ?? new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        runner = worker ?? new WorkerRunner();
        connectionRunner = monitoringWorker ?? new WorkerRunner("NovaTouchUpdater.ConnectionWorker.ps1");
        prepareDatabaseTargets = async ct => activeDatabaseTargets ??= IrisUploadPlan.Create(await readIrisInventory(ct), activeIrisUseTls);
        if (preview)
        {
            prepareDatabaseTargets = _ => Task.FromResult(Array.Empty<IrisUploadTarget>());
            readIrisInventory = _ => Task.FromResult(new IrisInventoryResult([], []));
        }
        SuspendLayout();
        Text = $"NovaTouch Updater v{typeof(MainForm).Assembly.GetName().Version?.ToString(3)}";
        Font = UiTheme.BodyFont();
        BackColor = UiTheme.Background;
        ClientSize = new Size(1710, 980);
        MinimumSize = new Size(640, 420);
        StartPosition = FormStartPosition.CenterScreen;
        AppDataMigration? migration = preview ? null : userDataPaths.InitializeAndMigrate(AppContext.BaseDirectory);
        startupConfigPath = migration?.ConfigLoadPath;
        logFile = preview ? "" : Path.Combine(userDataPaths.LogsDirectory, "Update-" + DateTime.Now.ToString("yyyyMMdd-HHmmss-fff") + ".log");
        ConstructUi();
        ConfigurePackageLoadingSpinner();
        WindowLayout.CompleteInitialization(this);
        executionMode.SelectedIndexChanged += (_, _) => UpdateExecutionSelection();
        if (!preview)
        {
            foreach (string message in migration!.Messages) Log("SYSTEM", message);
            LoadStartupConfig();
        }
        UpdateExecutionSelection();
        // Erst nach dem ersten Layout die endgültigen Spaltenbreiten berechnen.
        connectionTimer.Tick += async (_, _) => await RefreshConnectionsAsync();
        releaseTimer.Tick += async (_, _) => await CheckAppReleaseAsync();
        updateNotice.LinkClicked += async (_, _) => await UpdateApplicationAsync();
        btnFeedback.Click += (_, _) =>
        {
            using var dialog = new FeedbackDialog(new FeedbackClient(feedbackHttp, new EmbeddedFeedbackCredentials()));
            dialog.ShowDialog(this);
        };
        btnAdministrator.Click += (_, _) => RestartAsAdministrator();
        updateToolTip.SetToolTip(btnAdministrator,
            "Startet den Updater per Windows-UAC mit erhöhten Rechten neu, auch bei einem Administratorkonto. Einstellungen werden zuvor automatisch gespeichert.");
        txtUser.TextChanged += (_, _) => InvalidateConnectionChecks();
        txtPassword.TextChanged += (_, _) => InvalidateConnectionChecks();
        DpiChanged += (_, _) => BeginInvoke((Action)ApplyColumnWidths);
        chkSsl.CheckedChanged += (_, _) => { InvalidateConnectionChecks(); UpdateButtons(); };
        nHttpsPort.ValueChanged += (_, _) => InvalidateConnectionChecks();
        Shown += async (_, _) =>
        {
            ApplyColumnWidths();
            if (preview) return;
            await RunApplicationStartupAsync();
        };
        UpdateButtons();
        FormClosing += (_, e) =>
        {
            if (busy || selfUpdating || loadingPackages)
            {
                e.Cancel = true;
                AppMessageBox.Show(this, selfUpdating ? "Die neue Updater-Version wird vorbereitet. Bitte den Abschluss abwarten oder 'Abbrechen' klicken." : "Ein Update-/Prüfdurchlauf ist noch aktiv. Bitte zuerst 'Abbrechen' klicken und den Abschluss der aktiven Hosts abwarten.",
                    "Aktive Verarbeitung", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            if (!FlushConfigChanges() && AppMessageBox.Show(this,
                "Die letzten Einstellungen konnten nicht gespeichert werden. Das Programm trotzdem schließen?",
                "Konfiguration nicht gespeichert", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            { e.Cancel = true; return; }
            connectionClosing = true;
            appLifetime.Cancel();
            connectionTimer.Stop();
            releaseTimer.Stop();
            InvalidateConnectionChecks();
        };
        Disposed += (_, _) =>
        {
            if (resourcesDisposed) return;
            resourcesDisposed = true;
            connectionClosing = true;
            connectionTimer.Dispose();
            releaseTimer.Dispose();
            appLifetime.Cancel();
            appLifetime.Dispose();
            releaseHttp.Dispose();
            feedbackHttp.Dispose();
            updateToolTip.Dispose();
            hostColumnsMenu.Dispose();
            hostActionsMenu.Dispose();
            hostBackgroundMenu.Dispose();
            betaFeatures?.Dispose();
            connectionCancellation?.Cancel();
            connectionRunner.Dispose();
            runner.Dispose();
            packageCancellation?.Cancel();
            packageCatalog.Dispose();
            activeDatabaseTargets = null;
        };
        ConfigureAutoSave(!preview || dataPaths is not null);
    }

    private void LoadStartupConfig()
    {
        string configPath = startupConfigPath ?? userDataPaths.ConfigFile;
        if (!File.Exists(configPath)) return;

        try
        {
            var loaded = AppConfigStore.Load(configPath);
            ApplyLoadedConfig(loaded);
            if (loaded.PasswordWarning is not null)
                AppMessageBox.Show(this, loaded.PasswordWarning, "Passwort neu eingeben", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            AppMessageBox.Show(this,
                $"Die Einstellungen aus {configPath} konnten nicht vollständig geladen werden.\n{ex.Message}",
                "Konfiguration", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private void ApplyLoadedConfig(LoadedConfig loaded)
    {
        configSaveTimer.Stop();
        pendingConfigFields.Clear();
        applyingConfiguration = true;
        try
        {
            var config = loaded.Settings;
            winRmCertificatePath = config.WinRmCertificatePath;
            winRmPrivateKeyPath = config.WinRmPrivateKeyPath;
            ApplyThemePreference(config.Theme);
            ApplyVisibleHostColumns(config.VisibleHostColumns);
            txtRemotePath.Text = config.RemotePath ?? DefaultRemoteInstallPath;
            txtUser.Text = config.Username ?? "";
            chkSsl.Checked = config.UseSsl;
            chkIrisTls.Checked = config.IrisUseTls;
            chkCompileAfterInstallation.Checked = config.CompileAfterInstallation;
            chkUploadToZzzSoftware.Checked = config.UploadToZzzSoftware;
            chkRestartPosAfterUpdate.Checked = config.RestartPosAfterUpdate;
            chkScanOnStartup.Checked = config.ScanOnStartup;
            chkSkipLocalPackageCopy.Checked = config.SkipLocalPackageCopy;
            chkSkipRemotePackageCopy.Checked = config.SkipRemotePackageCopy;
            chkSkipZipTransfer.Checked = config.SkipZipTransfer;
            nHttpsPort.Value = config.HttpsPort;
            nScan.Value = config.ScanParallelism;
            nUpdate.Value = config.UpdateParallelism;
            chkForceUpdate.Checked = config.ForceUpdate;
            applyingBuildPreference = true;
            try { useBuild.SelectedItem = BuildChannels.Normalize(config.UseBuild); }
            finally { applyingBuildPreference = false; }
            softwarePath.Text = config.SoftwarePath ?? "";
            txtPassword.Text = loaded.Password;
            string[] configuredHosts = config.Hosts ?? [];
            hosts.Clear();
            foreach (string host in configuredHosts) hosts.Add(new HostState { Host = host });
            lblFile.Text = configuredHosts.Length == 0 ? "Keine Remote-Hosts · Prüfung lokal" : $"config.json ({configuredHosts.Length})";
            executionMode.SelectedIndex = Enum.TryParse<UpdateExecutionMode>(config.ExecutionMode, out var mode) ? (int)mode : (int)UpdateExecutionMode.Remote;
            UpdateExecutionSelection();
            startupConfigLoaded = true;
        }
        finally { applyingConfiguration = false; }
    }

    private Task RunApplicationStartupAsync()
    {
        if (!applicationStartupTask.IsCompleted) return applicationStartupTask;
        return applicationStartupTask = RunApplicationStartupCoreAsync();
    }

    private async Task RunApplicationStartupCoreAsync()
    {
        if (connectionClosing || IsDisposed || selfUpdating) return;
        // Begin the updater release request before potentially slow package or
        // host discovery. Neither startup workflow waits for the other.
        releaseTimer.Start();
        _ = CheckAppReleaseAsync();
        if (!string.IsNullOrWhiteSpace(softwarePath.Text))
        {
            startupPackageSearch = true;
            try { await LoadSoftwarePackagesAsync(); }
            finally { startupPackageSearch = false; if (!IsDisposed) UpdateButtons(); }
        }
        if (connectionClosing || IsDisposed || selfUpdating) return;
        connectionTimer.Start();
        await RunStartupChecksAsync();
    }

    private async Task RunStartupChecksAsync()
    {
        if (connectionClosing || IsDisposed) return;
        if (startupConfigLoaded && chkScanOnStartup.Checked && SelectedHosts().Length > 0)
            await RunScansAsync();
        else
            await RefreshConnectionsAsync();
    }

    private UpdaterConfig CaptureConfig() => new()
    {
        // Save every loaded remote host, including rows hidden by a filter.
        Hosts = hosts.Where(h => !h.IsLocal).Select(h => h.Host).ToArray(), RemotePath = txtRemotePath.Text.Trim(),
        Username = txtUser.Text.Trim(), UseSsl = chkSsl.Checked, HttpsPort = (int)nHttpsPort.Value,
        ScanParallelism = (int)nScan.Value, UpdateParallelism = (int)nUpdate.Value, ForceUpdate = chkForceUpdate.Checked,
        IrisUseTls = chkIrisTls.Checked,
        VisibleHostColumns = VisibleHostColumns(),
        CompileAfterInstallation = chkCompileAfterInstallation.Checked,
        UploadToZzzSoftware = chkUploadToZzzSoftware.Checked, RestartPosAfterUpdate = chkRestartPosAfterUpdate.Checked,
        SoftwarePath = softwarePath.Text.Trim(), ExecutionMode = Mode.ToString(), UseBuild = BuildChannels.Normalize(useBuild.SelectedItem as string),
        ScanOnStartup = chkScanOnStartup.Checked,
        Theme = SelectedTheme,
        WinRmCertificatePath = winRmCertificatePath, WinRmPrivateKeyPath = winRmPrivateKeyPath,
        SkipLocalPackageCopy = chkSkipLocalPackageCopy.Checked, SkipRemotePackageCopy = chkSkipRemotePackageCopy.Checked, SkipZipTransfer = chkSkipZipTransfer.Checked
    };

    private static Button Button(string text) => new AppButton
    {
        Text = text
    };

    private static FlowLayoutPanel FlowRow(params Control[] controls)
    {
        var row = new WrappingFlowLayoutPanel
        {
            Dock = DockStyle.Fill, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = true, Margin = Padding.Empty
        };
        row.Controls.AddRange(controls);
        return row;
    }

    private static TableLayoutPanel Stack(params Control[] controls)
    {
        var stack = new TableLayoutPanel
        {
            Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1, RowCount = controls.Length, Margin = Padding.Empty
        };
        stack.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        for (int i = 0; i < controls.Length; i++)
        {
            stack.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            stack.Controls.Add(controls[i], 0, i);
        }
        return stack;
    }

    private static Control LabeledInput(string text, Control input)
    {
        var label = new Label
        {
            Text = text, AutoSize = true, Anchor = AnchorStyles.Left,
            Margin = new Padding(0, 3, 4, 3)
        };
        var row = FlowRow(label, input);
        row.WrapContents = false;
        row.Anchor = AnchorStyles.Left;
        row.Dock = DockStyle.None;
        row.Margin = new Padding(3, 0, 8, 0);
        return row;
    }

    private static Control SettingsDivider(string title)
    {
        var row = new TableLayoutPanel
        {
            Name = title.ToLowerInvariant() + "SettingsDivider", AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink, Anchor = AnchorStyles.Left,
            ColumnCount = 2, RowCount = 1, Margin = new Padding(3, 12, 3, 6), TabStop = false
        };
        row.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        row.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        row.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        row.Controls.Add(new Label
        {
            Text = title, AutoSize = true, Anchor = AnchorStyles.Left,
            Font = new Font("Segoe UI", 8.5F, FontStyle.Bold), ForeColor = UiTheme.Muted,
            Margin = new Padding(0, 0, 12, 0)
        }, 0, 0);
        row.Controls.Add(new Panel
        {
            Width = 110, Height = 1, Anchor = AnchorStyles.Left,
            BackColor = UiTheme.Border, Margin = Padding.Empty, TabStop = false
        }, 1, 0);
        return row;
    }

    private void ConstructUi()
    {
        var main = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            ColumnCount = 1, RowCount = 5, Padding = new Padding(22, 20, 22, 18), BackColor = BackColor
        };
        main.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        main.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        main.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        main.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        main.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        main.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        btnAdministrator.Visible = !isProcessElevated();
        var header = new UpdaterHeader(updateNotice, btnFeedback, btnAdministrator);
        main.Controls.Add(header, 0, 0);
        var activationImage = header.Controls.OfType<AppMark>().Single();
        activationImage.Name = "appMark";
        betaFeatures = new BetaFeatureGate(this, activationImage);
        betaFeatures.Register(chkIrisTls);
        betaFeatures.Register(btnCompileSoftware);
        betaFeatures.Activated += () =>
        {
            UpdateButtons();
            if (showBetaActivated is { } show) show();
            else BeginInvoke(() => AppMessageBox.Show(this, "Erweiterte Einstellungen aktiviert", "Erweitert", MessageBoxButtons.OK, MessageBoxIcon.Information));
        };

        // The icon rail spans the package cards and their actions so extra icons
        // do not push the actions down below the entire rail.
        var configuration = new TableLayoutPanel
        {
            Name = "configuration",
            Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 3, RowCount = 2, Margin = Padding.Empty
        };
        configuration.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 64));
        configuration.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 55));
        configuration.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 45));
        configuration.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        configuration.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        main.Controls.Add(configuration, 0, 1);

        var hostList = FlowRow();
        foreach (Button btn in new[] { btnImport, btnEditHosts })
        {
            btn.Margin = new Padding(0, 0, 5, 0);
            hostList.Controls.Add(btn);
        }
        lblFile.AutoSize = true;
        lblFile.Dock = DockStyle.Fill;
        lblFile.TextAlign = ContentAlignment.MiddleLeft;
        lblFile.ForeColor = Color.FromArgb(85, 98, 115);
        var targetPath = new TableLayoutPanel
        {
            Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 2, RowCount = 1, Padding = new Padding(0, 2, 0, 0)
        };
        targetPath.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        targetPath.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        targetPath.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        targetPath.Controls.Add(new Label
        {
            Text = "Zielpfad für Update-Dateien:", AutoSize = true, Anchor = AnchorStyles.Left, TextAlign = ContentAlignment.MiddleLeft
        }, 0, 0);
        txtRemotePath.Text = activeRemoteInstallPath;
        txtRemotePath.Dock = DockStyle.Fill;
        txtRemotePath.TextAlign = HorizontalAlignment.Left;
        txtRemotePath.Margin = new Padding(3, 2, 8, 2);
        targetPath.Controls.Add(txtRemotePath, 1, 0);
        var localCard = CreateLocalUpdateCard();
        localCard.Margin = Padding.Empty;
        var hostCard = new ExpandableSection("Remote-Hosts", Stack(hostList, lblFile, FlowRow(btnWinRm)), showExpansionIndicator: false);
        hostCard.Name = "hostsCard";
        hostCard.Margin = Padding.Empty;
        useFolderPackages.Click += (_, _) => UseFolderPackages();
        var packageColumn = Stack(localCard);
        packageColumn.Name = "packageColumn";
        packageColumn.Margin = new Padding(0, 0, 8, 0);
        configuration.Controls.Add(packageColumn, 1, 0);
        lblFile.Text = "Keine Hostliste";

        // Login-Daten in zwei eigenen Zeilen, damit nichts abgeschnitten wird.
        var login = new TableLayoutPanel
        {
            Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 2, RowCount = 2
        };
        login.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        login.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        login.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        login.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        login.Controls.Add(new Label { Text = "Benutzer:", AutoSize = true, Anchor = AnchorStyles.Left }, 0, 0);
        login.Controls.Add(new Label { Text = "Passwort:", AutoSize = true, Anchor = AnchorStyles.Left }, 0, 1);
        txtUser.Dock = DockStyle.Fill;
        txtUser.Margin = new Padding(3, 5, 3, 5);
        txtPassword.Dock = DockStyle.Fill;
        txtPassword.Margin = new Padding(3, 5, 3, 5);
        txtPassword.UseSystemPasswordChar = true;
        login.Controls.Add(txtUser, 1, 0);
        login.Controls.Add(txtPassword, 1, 1);
        var optionBar = FlowRow();
        nScan.Minimum = 1; nScan.Maximum = 150; nScan.Value = 40; nScan.Width = 55;
        optionBar.Controls.Add(LabeledInput("Prüfen parallel:", nScan));
        nUpdate.Minimum = 1; nUpdate.Maximum = 100; nUpdate.Value = 8; nUpdate.Width = 55;
        optionBar.Controls.Add(LabeledInput("Update parallel:", nUpdate));
        chkSsl.Text = "HTTPS"; chkSsl.AutoSize = true; chkSsl.Margin = new Padding(5, 3, 8, 3);
        nHttpsPort.Minimum = 1; nHttpsPort.Maximum = 65535; nHttpsPort.Value = 5986; nHttpsPort.Width = 75;
        var httpsOptions = new TableLayoutPanel
        {
            Name = "httpsOptions",
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 3, RowCount = 1, Anchor = AnchorStyles.Left, Margin = Padding.Empty
        };
        for (int column = 0; column < 3; column++) httpsOptions.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        httpsOptions.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        chkSsl.Anchor = nHttpsPort.Anchor = AnchorStyles.Left;
        httpsOptions.Controls.Add(chkSsl, 0, 0);
        var portLabel = new Label
        {
            Name = "httpsPortLabel", Text = "Port:", AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(0, 3, 4, 3)
        };
        portLabel.Visible = nHttpsPort.Visible = chkSsl.Checked;
        chkSsl.CheckedChanged += (_, _) => { portLabel.Visible = nHttpsPort.Visible = chkSsl.Checked; };
        httpsOptions.Controls.Add(portLabel, 1, 0);
        httpsOptions.Controls.Add(nHttpsPort, 2, 0);
        optionBar.Controls.Add(httpsOptions);
        chkForceUpdate.Text = "Force Up-Downgrade (Dienste)";
        chkForceUpdate.AutoSize = true;
        chkForceUpdate.Anchor = AnchorStyles.Left;
        chkForceUpdate.Margin = new Padding(3);
        chkForceUpdate.Checked = false;
        chkSkipLocalPackageCopy.Text = "Installationspakete nicht Lokal ablegen";
        chkSkipLocalPackageCopy.AutoSize = true;
        chkSkipLocalPackageCopy.Anchor = AnchorStyles.Left;
        chkSkipRemotePackageCopy.Text = "Paketdateien direkt verwenden - keine zusätzliche Kopie";
        chkSkipRemotePackageCopy.AutoSize = true;
        chkSkipRemotePackageCopy.Anchor = AnchorStyles.Left;
        chkSkipZipTransfer.Text = "Kein upload, vorhandene Update-Dateien auf dem Zielrechner verwenden";
        chkSkipZipTransfer.AutoSize = true;
        chkSkipZipTransfer.TextAlign = ContentAlignment.MiddleLeft;
        chkSkipZipTransfer.Anchor = AnchorStyles.Left;
        chkScanOnStartup.Text = "Version beim Programmstart prüfen";
        chkScanOnStartup.AutoSize = true;
        chkScanOnStartup.Anchor = AnchorStyles.Left;
        var tips = new ToolTip { AutoPopDelay = 10000, InitialDelay = 350, ReshowDelay = 200 };
        tips.SetToolTip(nScan, "Maximal gleichzeitig geprüfte Hosts. LOKAL wird direkt geprüft; Remote-Hosts über WinRM.");
        tips.SetToolTip(btnWinRm, "Lokales WinRM prüfen und bei Bedarf starten, alle geladenen Remote-Hosts zu TrustedHosts ergänzen und danach die ausgewählten Remote-Hosts testen. Ohne Remote-Auswahl wird nur lokal getestet. Für Dienststart und TrustedHosts den Updater über das Schutzschild im Header mit erhöhten Rechten starten, auch bei einem Administratorkonto.");
        tips.SetToolTip(nUpdate, "Maximal gleichzeitig aktualisierte Hosts (Dateiübertragung und Installation).");
        tips.SetToolTip(nHttpsPort, "WinRM-Port für HTTPS, z. B. 443 (Standard: 5986). Gilt auch für die WinRM-Konfiguration und die Verbindungsüberwachung. HTTP verwendet Port 5985.");
        tips.SetToolTip(chkScanOnStartup, "Nach dem Laden der config.json und der Softwarepakete automatisch die ausgewählten Hosts prüfen und Versionen lesen. Änderungen werden automatisch für den nächsten Start gespeichert.");
        tips.SetToolTip(chkForceUpdate, "Ausgewählte Payment-/Fiscal-/Server-Suite-Komponenten auch bei identischer IST-/Zielversion erneut installieren.");
        tips.SetToolTip(txtRemotePath, "Ablage für Update-Pakete. Leer: LOKAL verwendet die gewählten Quellen direkt; Remote-Hosts verwenden C:\\install\\Novacom. Mit dem lokalen Kopierschalter wird dieser Pfad für lokale Updates nicht verwendet.");
        tips.SetToolTip(chkSkipLocalPackageCopy, "LOKAL verwendet die ausgewählten Pakete ohne zusätzliche Kopie in den Zielpfad. ZIPs werden temporär entpackt. Für zzzSoftware auf Remote-Hosts werden MSI-Daten direkt über WinRM gestreamt. Sonst werden sie zuerst im Zielpfad bereitgestellt. Ein leerer lokaler Zielpfad verwendet ebenfalls direkt die Quellen.");
        tips.SetToolTip(chkSkipZipTransfer, "REMOTE: ZIP- und MSI-Pakete müssen bereits im Zielpfad des Clients liegen. Dateiname und SHA256 müssen zur gewählten Quelle passen. Die Einstellung betrifft keine lokalen Updates.");
        tips.SetToolTip(chkSkipRemotePackageCopy, "REMOTE: Pakete für die Installation nur temporär auf dem Client bereitstellen und danach entfernen. Der eingestellte Zielordner wird weder befüllt noch bereinigt. MSI-Pakete für zzzSoftware werden über WinRM gestreamt. Hat Vorrang vor der Verwendung vorhandener Update-Dateien.");
        tips.SetToolTip(chkIrisTls, "TLS für den MSI-Upload zu erkannten IRIS-Instanzen auf lokalen und entfernten Hosts verwenden. Änderungen werden automatisch für den nächsten Start gespeichert.");
        tips.SetToolTip(chkCompileAfterInstallation, "Nach erfolgreicher NovaTouch-Control-Installation und Abschluss aller gewählten MSI-Installationen die Softwarepakete auf dem jeweiligen Ziel automatisch kompilieren. Gilt lokal und remote. Bei gleicher/neuerer NTC-Version kein automatisches Kompilieren. Wird automatisch gespeichert.");
        tips.SetToolTip(useBuild, "Bei einem Softwareordner mit dem Namen builds nur ALPHA, BETA oder STABLE einlesen. Änderungen werden automatisch für zukünftige Abfragen und den nächsten Start gespeichert.");
        tips.SetToolTip(chkUploadToZzzSoftware, "Jedes MSI-Paket erst nach seiner erfolgreichen Installation bzw. Versionsprüfung auf dem jeweiligen Ziel in zzzSoftware hochladen, parallel zu den weiteren MSI-Installationen. Gilt lokal und remote. Wird automatisch gespeichert.");
        tips.SetToolTip(chkRestartPosAfterUpdate, "Nur ältere Remote-POS nach einem neu gespeicherten POS-MSI in zzzSoftware starten / neu starten. Kein Neustart ohne POS-Paket, bei gleicher/neuerer POS-Version oder wenn das POS-MSI bereits in zzzSoftware vorhanden ist. LOKAL wird ausgeschlossen. Nicht gespeicherte POS-Eingaben können verloren gehen.");
        tips.SetToolTip(btnRetry, "Nur fehlgeschlagene Komponenten erneut aktualisieren. Bereits verifizierte Komponenten werden auch bei Force-Update nicht wiederholt. Prüfungsfehler werden erneut geprüft; Dienst- und Neustartbefehle werden hier nicht wiederholt.");
        executionMode.Items.AddRange(["Lokal", "Lokal & Remote", "Remote"]);
        executionMode.SelectedIndex = (int)UpdateExecutionMode.Remote;
        useBuild.Items.AddRange(BuildChannels.Names);
        useBuild.SelectedItem = BuildChannels.Default;
        useBuild.SelectedIndexChanged += async (_, _) =>
        {
            if (!applyingBuildPreference && !Disposing && !IsDisposed && !useBuild.Disposing && !useBuild.IsDisposed &&
                SoftwarePackageCatalog.IsBuildsDirectory(softwarePath.Text))
            {
                buildPreferenceRefresh = LoadSoftwarePackagesAsync();
                await buildPreferenceRefresh;
            }
        };
        var buildPreference = FlowRow(new Label { Text = "use Build:", AutoSize = true, Anchor = AnchorStyles.Left }, useBuild);
        buildPreference.Name = "buildPreference";
        betaFeatures.Register(buildPreference);
        var betaDivider = SettingsDivider("Erweitert");
        betaFeatures.Register(betaDivider);
        var settingsContent = Stack(betaDivider, buildPreference, chkIrisTls,
            SettingsDivider("ALLGEMEIN"), chkScanOnStartup, CreateThemePreference(), FlowRow(new Label { Text = "Ausführung:", AutoSize = true, Anchor = AnchorStyles.Left }, executionMode),
            login, optionBar, chkUploadToZzzSoftware, chkCompileAfterInstallation, chkForceUpdate, chkRestartPosAfterUpdate, CreateSoftwareSourcePath(), targetPath,
            SettingsDivider("LOKAL"), chkSkipLocalPackageCopy,
            SettingsDivider("REMOTE"), chkSkipRemotePackageCopy, chkSkipZipTransfer);
        var settings = settingsSection = new ExpandableSection("Einstellungen", settingsContent, showExpansionIndicator: false);
        settings.Name = "settingsCard";
        settings.Visible = hostCard.Visible = false;
        var settingsLauncher = new SectionNavigationButton("Einstellungen", SectionNavigationIcon.Settings) { Name = "settingsLauncher" };
        var hostsLauncher = new SectionNavigationButton("Remote-Hosts", SectionNavigationIcon.RemoteHosts) { Name = "hostsLauncher" };
        updateToolTip.SetToolTip(settingsLauncher, "Einstellungen");
        updateToolTip.SetToolTip(hostsLauncher, "Remote-Hosts");
        settingsLauncher.Click += (_, _) => { if (settings.Expanded) settings.Collapse(restoreFocus: true); else settings.Expand(); };
        hostsLauncher.Click += (_, _) => { if (hostCard.Expanded) hostCard.Collapse(restoreFocus: true); else hostCard.Expand(); };
        settings.ExpandedChanged += (_, _) => settingsLauncher.Active = settings.Expanded;
        hostCard.ExpandedChanged += (_, _) => hostsLauncher.Active = hostCard.Expanded;
        btnTransfer.Name = "uploadLauncher";
        btnSendCommand.Name = "commandLauncher";
        btnExport.Name = "reportLauncher";
        updateToolTip.SetToolTip(btnTransfer, "Dateien auf ausgewählte Remote-Hosts hochladen");
        updateToolTip.SetToolTip(btnSendCommand, "Befehl an ausgewählte Remote-Hosts senden");
        updateToolTip.SetToolTip(btnExport, "Protokoll als HTML-Bericht öffnen");
        var navigation = Stack(settingsLauncher, hostsLauncher, btnTransfer, btnSendCommand, btnExport, settings, hostCard);
        navigation.Name = "configurationNavigation";
        navigation.Margin = new Padding(0, 0, 12, 0);
        configuration.Controls.Add(navigation, 0, 0);
        configuration.SetRowSpan(navigation, 2);
        var selectedPackagesCard = Section("Ausgewählte Pakete", Stack(selectedPackagesList, selectedPackagesTable, additionalFilesTable));
        selectedPackagesCard.Name = "selectedPackagesCard";
        selectedPackagesCard.Margin = Padding.Empty;
        var selectedColumn = Stack(selectedPackagesCard);
        selectedColumn.Name = "selectedPackagesColumn";
        selectedColumn.Margin = new Padding(8, 0, 0, 0);
        configuration.Controls.Add(selectedColumn, 2, 0);
        localCard.TabIndex = 0; settings.TabIndex = 0; hostCard.TabIndex = 1;
        ExpandableSection[] expandableSections = [settings, hostCard];
        foreach (var section in expandableSections)
            section.ExpandedChanged += (_, _) =>
            {
                if (section.Expanded)
                    foreach (var other in expandableSections.Where(other => other != section)) other.Collapse();
            };
        var actions = new TableLayoutPanel { Name = "updateActions", Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 3, Margin = new Padding(0, 12, 0, 0) };
        configuration.Controls.Add(actions, 1, 1);
        configuration.SetColumnSpan(actions, 2);
        bool stacked = false;
        configuration.Layout += (_, _) =>
        {
            float scale = Math.Max(DeviceDpi / 96F, Font.SizeInPoints / 9.5F);
            bool needsStack = configuration.ClientSize.Width < 720 * scale;
            if (needsStack == stacked) return;
            stacked = needsStack;
            configuration.SuspendLayout();
            configuration.ColumnCount = stacked ? 2 : 3;
            configuration.RowCount = stacked ? 3 : 2;
            configuration.ColumnStyles.Clear();
            configuration.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 64 * scale));
            configuration.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, stacked ? 100 : 55));
            if (!stacked) configuration.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 45));
            configuration.RowStyles.Clear();
            configuration.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            if (stacked) configuration.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            configuration.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            configuration.SetRowSpan(navigation, stacked ? 3 : 2);
            configuration.SetCellPosition(packageColumn, new TableLayoutPanelCellPosition(1, stacked ? 1 : 0));
            configuration.SetCellPosition(selectedColumn, new TableLayoutPanelCellPosition(stacked ? 1 : 2, 0));
            configuration.SetCellPosition(actions, new TableLayoutPanelCellPosition(1, stacked ? 2 : 1));
            configuration.SetColumnSpan(actions, stacked ? 1 : 2);
            packageColumn.Margin = stacked ? Padding.Empty : new Padding(0, 0, 8, 0);
            selectedColumn.Margin = stacked ? new Padding(0, 0, 0, 12) : new Padding(8, 0, 0, 0);
            configuration.ResumeLayout(true);
        };

        var bar = FlowRow();
        ((AppButton)btnUpdate).Role = ButtonRole.Primary;
        ((AppButton)btnCancel).Role = ButtonRole.Danger;
        foreach (Button btn in new[] { btnUpdate, btnServicePacks, btnCompileSoftware })
        {
            ((AppButton)btn).AccentInDarkMode = true;
            btn.Margin = new Padding(0, 3, 7, 3);
            bar.Controls.Add(btn);
        }
        bar.Name = "mainActions";
        btnPaymentConfig.Name = "paymentConfig";
        btnPaymentConfig.Margin = new Padding(0, 3, 7, 3);
        bar.Controls.Add(btnPaymentConfig);
        updateToolTip.SetToolTip(btnPaymentConfig, "Payment-Dienste der ausgewählten, verbundenen Hosts konfigurieren.");
        bar.Layout += (_, _) => btnCompileSoftware.Height = btnServicePacks.Height = btnUpdate.Height;
        updateToolTip.SetToolTip(btnCompileSoftware, "Softwarepakete aus der installierten NovaTouch Control in allen IRIS-Namespaces ohne %-Präfix der ausgewählten Hosts importieren und kompilieren.");
        updateToolTip.SetToolTip(btnServicePacks, "XML-Servicepacks in alle IRIS-Namespaces ohne %-Präfix der ausgewählten Hosts importieren und mit ckbf kompilieren.");
        var filterBar = hostSelectionBar;
        filterBar.Name = "hostSelectionBar";
        filterBar.Margin = new Padding(0, 9, 0, 12);
        filterBar.Controls.Add(new Label { Text = "Hostübersicht", Font = new Font(Font, FontStyle.Bold), AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(0, 3, 18, 3) });
        filterBar.Controls.Add(new Label { Text = "Anzeige", ForeColor = UiTheme.Muted, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(0, 3, 8, 3) });
        statusFilter.DropDownStyle = ComboBoxStyle.DropDownList;
        statusFilter.Width = 146;
        statusFilter.Margin = new Padding(0, 2, 0, 0);
        statusFilter.Items.AddRange(new object[] { "Alle Hosts", "Nur Fehler", "Erfolgreich", "Bereits aktuell", "Nicht erreichbar" });
        statusFilter.SelectedIndex = 0;
        statusFilter.SelectedIndexChanged += (_, _) => { if (!busy) RebuildRows(); };
        filterBar.Controls.Add(statusFilter);
        btnSelectAll.Name = "selectAllHosts";
        btnClearSelection.Name = "clearHostSelection";
        btnSelectAll.Margin = new Padding(18, 0, 6, 0);
        btnClearSelection.Margin = new Padding(0, 0, 12, 0);
        lblSelection.ForeColor = UiTheme.Muted;
        btnSelectAll.Click += (_, _) => SetAllHostsSelected(true);
        btnClearSelection.Click += (_, _) => SetAllHostsSelected(false);
        filterBar.Controls.Add(btnSelectAll);
        filterBar.Controls.Add(btnClearSelection);
        filterBar.Controls.Add(lblSelection);
        actions.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        actions.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        actions.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        actions.Controls.Add(bar, 0, 0);
        btnIrisTerminal.Name = "irisTerminal";
        btnIrisTerminal.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        btnIrisTerminal.Margin = new Padding(7, 3, 0, 3);
        actions.Controls.Add(btnIrisTerminal, 1, 0);
        btnDatabaseCheck.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        btnDatabaseCheck.Margin = new Padding(7, 3, 0, 3);
        actions.Controls.Add(btnDatabaseCheck, 2, 0);
        main.Controls.Add(filterBar, 0, 2);

        table.Name = "hosts";
        table.Dock = DockStyle.Fill;
        table.MinimumSize = new Size(0, 160);
        table.AllowUserToAddRows = false;
        table.AllowUserToDeleteRows = false;
        table.ReadOnly = false;
        table.EditMode = DataGridViewEditMode.EditOnEnter;
        table.MultiSelect = false;
        table.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
        table.ScrollBars = ScrollBars.Vertical;
        // Breiten erst nach dem fertigen Layout in ApplyColumnWidths berechnen.
        table.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.None;
        table.RowHeadersVisible = false;
        table.BackgroundColor = Color.White;
        table.BorderStyle = BorderStyle.FixedSingle;
        table.EnableHeadersVisualStyles = false;
        table.ColumnHeadersDefaultCellStyle.BackColor = Color.FromArgb(232, 239, 248);
        table.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.AutoSize;
        table.AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.AllCellsExceptHeaders;
        table.DefaultCellStyle.Padding = new Padding(0, 4, 0, 4);
        table.DefaultCellStyle.WrapMode = DataGridViewTriState.True;
        table.Columns.Add(new DataGridViewCheckBoxColumn
        {
            Name = "include", HeaderText = "", SortMode = DataGridViewColumnSortMode.NotSortable,
            Resizable = DataGridViewTriState.False,
            // Checkbox-Leerwerte müssen bool bleiben, auch während eines Zeilen-Neuaufbaus.
            DefaultCellStyle = new DataGridViewCellStyle { NullValue = false, Padding = new Padding(1, 0, 1, 0), Alignment = DataGridViewContentAlignment.MiddleCenter }
        });
        table.Columns.Add("hostname", "Hostname");
        table.Columns.Add("connection", "Verbindung");
        table.Columns["connection"].CellTemplate = new ConnectionBadgeCell();
        table.Columns["connection"].ToolTipText = "Automatische WinRM-Prüfung ca. alle 10 Sekunden. WinRM - OK bestätigt die Verbindung; das Schloss kennzeichnet bestätigtes HTTPS. Letzte Prüfung und Details stehen im Tooltip des Hosts.";
        table.Columns.Add("dotnet48", ".NET 4.8");
        table.Columns.Add("payment", "Nt.Payment");
        table.Columns.Add("fiscal", "Nt.Fiskal");
        table.Columns.Add("serversuite", "NT3.Server.Suite");
        table.Columns.Add("pos", "NovaTouch POS");
        table.Columns.Add("ntc", "NovaTouch NTC");
        table.Columns.Add("information", "Information");
        table.Columns["information"].CellTemplate = new InformationProgressCell();
        table.Columns["information"].DefaultCellStyle.WrapMode = DataGridViewTriState.False;
        table.Columns.Add("result", "Status");
        table.Columns["result"].CellTemplate = new StatusBadgeCell();
        // Keep existing collection indices stable; group optional software
        // columns with the versions in their visual display order.
        table.Columns.Add("ksm", "NT3.ServiceDisplay");
        table.Columns.Add("ntv", "NovaTouch Voucher");
        table.Columns.Add("oman", "NovaTouch SOL");
        table.Columns.Add("rk", "RK");
        table.Columns["rk"].DisplayIndex = table.Columns["hostname"].DisplayIndex + 1;
        table.Columns["rk"].ToolTipText = "Registrierkassen aus NT.KassenDev zur IP-Adresse dieses POS-Rechners";
        table.Columns["ksm"].DisplayIndex = table.Columns["serversuite"].DisplayIndex + 1;
        table.Columns["ntc"].DisplayIndex = table.Columns["pos"].DisplayIndex;
        table.Columns["ntv"].DisplayIndex = table.Columns["pos"].DisplayIndex + 1;
        table.Columns["oman"].DisplayIndex = table.Columns["ntv"].DisplayIndex + 1;
        foreach (string name in new[] { "payment", "fiscal", "serversuite", "pos", "ntc", "ntv", "oman" })
            table.Columns[name].CellTemplate = new ProgramUpdateCell();
        foreach (DataGridViewColumn column in table.Columns)
        {
            column.HeaderCell = new SizingColumnHeaderCell { Value = column.HeaderText };
            column.ReadOnly = column.Name != "include";
        }
        table.Columns["include"].ToolTipText = "Host auswählen. Ohne ausgewählte Remote-Hosts wird LOKAL geprüft.";
        // Überschriften und Zellinhalte bestimmen die Breiten nach dem Layout.
        // Information bekommt als einzige Spalte die verbleibende Breite.
        table.Columns["hostname"].DefaultCellStyle.Font = new Font(Font, FontStyle.Bold);

        table.Columns["dotnet48"].DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleCenter;
        table.Columns["dotnet48"].HeaderCell.Style.Alignment = DataGridViewContentAlignment.MiddleCenter;
        table.Columns["dotnet48"].ToolTipText = ".NET Framework 4.8 oder neuer: ✓ installiert, ✗ nicht installiert, – nicht geprüft";
        table.Columns["result"].DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleCenter;
        table.Columns["result"].HeaderCell.Style.Alignment = DataGridViewContentAlignment.MiddleCenter;
        table.Columns["result"].DefaultCellStyle.WrapMode = DataGridViewTriState.True;
        table.ShowCellToolTips = true;
        table.CellMouseDoubleClick += (_, e) =>
        {
            if (e.RowIndex < 0 || e.ColumnIndex == table.Columns["include"].Index || IsTableRefreshHit(e.RowIndex, e.ColumnIndex, e.X, e.Y)) return;
            if (table.Rows[e.RowIndex].Tag is HostState host) ShowHostLog(host);
        };
        table.SelectionChanged += (_, _) => UpdateButtons();
        table.CurrentCellDirtyStateChanged += (_, _) => { if (table.IsCurrentCellDirty) table.CommitEdit(DataGridViewDataErrorContexts.Commit); };
        table.CellValueChanged += (_, e) =>
        {
            if (changingHostSelection || e.RowIndex < 0 || e.ColumnIndex != table.Columns["include"].Index || table.Rows[e.RowIndex].Tag is not HostState host) return;
            bool selected = table.Rows[e.RowIndex].Cells["include"].Value is true;
            if (host.IsSelected == selected) return;
            host.IsSelected = selected;
            HostSelectionChanged();
        };
        table.CellValueChanged += (_, e) =>
        {
            if (e.ColumnIndex < 0) return;
            DataGridViewColumn column = table.Columns[e.ColumnIndex];
            if (column.Name == "include" || (column.Name == "information" && e.RowIndex >= 0)) return;
            InvalidateColumnContent(column);
        };
        table.RowsAdded += (_, _) => InvalidateColumnContent();
        table.RowsRemoved += (_, _) => InvalidateColumnContent(clearTextMeasurements: true);
        table.FontChanged += (_, _) => InvalidateColumnContent(clearTextMeasurements: true);
        table.ColumnDefaultCellStyleChanged += (_, _) => InvalidateColumnContent();
        table.KeyDown += (_, e) =>
        {
            if (busy || selfUpdating || e.KeyCode != Keys.Space || table.CurrentCell?.ColumnIndex == table.Columns["include"].Index || table.CurrentRow?.Tag is not HostState host) return;
            if (host.IsLocal && LocalFallback) { e.Handled = e.SuppressKeyPress = true; return; }
            table.CurrentRow.Cells["include"].Value = !host.IsSelected;
            e.Handled = e.SuppressKeyPress = true;
        };
        table.ClientSizeChanged += (_, _) => { if (table.IsHandleCreated) ApplyColumnWidths(); };
        table.VisibleChanged += (_, _) => { if (table.Visible && table.IsHandleCreated) ApplyColumnWidths(); };
        foreach (VScrollBar scrollbar in table.Controls.OfType<VScrollBar>())
            scrollbar.VisibleChanged += (_, _) =>
            {
                if (!table.IsHandleCreated) return;
                QueueColumnSizing();
            };
        table.CellPainting += (_, e) =>
        {
            if (e.RowIndex != -1 || e.ColumnIndex < 0) return;
            e.Paint(e.ClipBounds, e.PaintParts);
            if (table.Columns.Cast<DataGridViewColumn>().Any(column => column.Visible && column.DisplayIndex > table.Columns[e.ColumnIndex].DisplayIndex) &&
                (e.PaintParts & DataGridViewPaintParts.Border) != 0)
            {
                var state = e.Graphics!.Save();
                e.Graphics.SetClip(Rectangle.Intersect(e.CellBounds, e.ClipBounds));
                using var separator = new Pen(UiTheme.Border);
                e.Graphics.DrawLine(separator, e.CellBounds.Right - 1, e.CellBounds.Top, e.CellBounds.Right - 1, e.CellBounds.Bottom - 1);
                e.Graphics.Restore(state);
            }
            e.Handled = true;
        };
        ConfigureHostColumnSelection();
        ConfigureTableRefresh();
        main.Controls.Add(table, 0, 3);

        lblSummary.Text = "0 Hosts";
        lblSummary.AutoSize = true;
        lblSummary.Dock = DockStyle.Fill;
        lblSummary.ForeColor = UiTheme.Muted;
        lblSummary.Margin = new Padding(0, 12, 0, 10);
        progress.Dock = DockStyle.Fill;
        progress.Height = 6;
        progress.Margin = Padding.Empty;
        var footer = new TableLayoutPanel { Name = "tableFooter", Dock = DockStyle.Top, AutoSize = true, ColumnCount = 2, Margin = Padding.Empty };
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        footer.Controls.Add(lblSummary, 0, 0);
        var bottomActions = FlowRow(btnRetry, btnCancel);
        bottomActions.WrapContents = false;
        bottomActions.Name = "bottomActions";
        bottomActions.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        btnCancel.Margin = new Padding(7, 8, 0, 8);
        btnRetry.Margin = new Padding(0, 8, 0, 8);
        ((AppButton)btnRetry).AccentInDarkMode = true;
        ((AppButton)btnCancel).AccentInDarkMode = true;
        footer.Controls.Add(bottomActions, 1, 0);
        main.Controls.Add(Stack(footer, configSaveStatus, progress), 0, 4);

        btnImport.Click += (_, _) => LoadHosts();
        btnEditHosts.Click += (_, _) => EditHosts();
        btnWinRm.Click += (_, _) => ShowWinRmConfiguration(SelectedRemoteHosts(), hosts.Where(host => !host.IsLocal).Select(host => host.Host).ToArray());
        btnDatabaseCheck.Name = "databaseCheck";
        btnIrisTerminal.Click += (_, _) => ShowIrisTerminal(SelectedHosts());
        btnPaymentConfig.Click += (_, _) => ShowPaymentConfig(SelectedHosts());
        btnDatabaseCheck.Click += (_, _) =>
        {
            if (busy || selfUpdating || loadingPackages || SelectedHosts().Length == 0) return;
            HostState[] selected = SelectedHosts();
            if (selected.Any(host => !host.IsLocal) && !ValidateCredentials()) return;
            using var dialog = new DatabaseCheckForm(ct => ReadSelectedIrisInventoryAsync(selected, ct));
            dialog.ShowDialog(this);
        };
        btnUpdate.Click += async (_, _) => await RunUpdatesAsync(false);
        btnServicePacks.Click += async (_, _) => await ChooseServicePacksAsync();
        btnCompileSoftware.Click += async (_, _) => await CompileSoftwarePackagesAsync();
        btnTransfer.Click += async (_, _) => await TransferFilesAsync();
        btnSendCommand.Click += async (_, _) => await SendCommandAsync();
        btnRetry.Click += async (_, _) => await RunUpdatesAsync(true);
        btnExport.Click += (_, _) => ExportHtml();
        btnCancel.Click += (_, _) => CancelCurrentOperation();
        updateToolTip.SetToolTip(btnCancel, "Aktuellen Vorgang abbrechen und aktive Worker beenden. Bereits ausgeführte Änderungen werden nicht rückgängig gemacht; an Windows übergebene Installationen oder Neustarts können weiterlaufen.");

        main.Layout += (_, _) =>
        {
            // Even the longest option must remain readable if a vertical scrollbar
            // reduces the available width at very large text sizes.
            int width = main.Padding.Horizontal + configuration.Margin.Horizontal + configuration.Padding.Horizontal
                + new Control[] { chkSkipLocalPackageCopy, chkSkipRemotePackageCopy, chkSkipZipTransfer, chkIrisTls, chkCompileAfterInstallation, chkUploadToZzzSoftware, chkRestartPosAfterUpdate, httpsOptions }
                    .Max(control => control.PreferredSize.Width + control.Margin.Horizontal) + settings.Padding.Horizontal;
            if (main.MinimumSize.Width != width) main.MinimumSize = new Size(width, 0);
        };
        var scrollArea = WindowLayout.CreateScrollArea(main, table);
        scrollArea.Name = "mainScrollArea";
        Controls.Add(scrollArea);
        settings.AttachOverlay(this, settingsLauncher);
        hostCard.AttachOverlay(this, hostsLauncher, preferredWidth: 480);
    }

    private SurfaceCard Section(string title, TableLayoutPanel content)
    {
        var card = new SurfaceCard
        {
            Dock = DockStyle.Top, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1, RowCount = content.RowCount + 1, Width = 640
        };
        card.SuspendLayout();
        card.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        for (int row = 0; row < card.RowCount; row++) card.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        card.Controls.Add(new Label
        {
            Text = title, AutoSize = true, Dock = DockStyle.Fill, UseMnemonic = false,
            Font = new Font(Font.FontFamily, 11F, FontStyle.Bold), Margin = new Padding(0, 0, 0, 12)
        }, 0, 0);
        var children = content.Controls.Cast<Control>().Select(child => (child, row: content.GetRow(child))).ToArray();
        foreach (var (child, row) in children) card.Controls.Add(child, 0, row + 1);
        content.Dispose();
        card.AutoSize = true;
        card.ResumeLayout(true);
        return card;
    }

    private void LoadHosts()
    {
        using OpenFileDialog dialog = new() { Filter = "Hostlisten (*.txt)|*.txt|Alle Dateien (*.*)|*.*", Title = "Hostnamen importieren" };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        var values = File.ReadAllLines(dialog.FileName)
            .Select(x => x.Trim())
            .Where(x => x.Length > 0 && !x.StartsWith('#') && !x.StartsWith(';'))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        ApplyRemoteHosts(values, Path.GetFileName(dialog.FileName));
    }

    private void EditHosts()
    {
        var (dialog, hostNames) = CreateHostEditor();
        using (dialog)
        {
            if (dialog.ShowDialog(this) != DialogResult.OK) return;
            string[] entries = hostNames.Lines.Select(x => x.Trim())
                .Where(x => x.Length > 0 && !x.StartsWith('#') && !x.StartsWith(';'))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            ApplyRemoteHosts(entries, "Hosts (manuell bearbeitet)");
        }
    }

    private (Form Dialog, TextBox HostNames) CreateHostEditor()
    {
        var dialog = new Form
        {
            Text = "Hosts bearbeiten", Width = 720, Height = 420, MinimumSize = new Size(560, 350),
            FormBorderStyle = FormBorderStyle.Sizable, StartPosition = FormStartPosition.CenterParent,
            MinimizeBox = false, MaximizeBox = false, Font = UiTheme.BodyFont()
        };
        dialog.SuspendLayout();
        var label = new Label
        {
            Text = "Computernamen (ein Computer pro Zeile). Über „Durchsuchen“ können mehrere Computer ausgewählt werden.\n" +
                "Die Suche unterstützt Namensmuster in Domäne und lokalem Netzwerk sowie LDAP-Filter für Domänen.\n" +
                "Eine leere Liste ist erlaubt: Dann wird der lokale Computer geprüft.",
            AutoSize = true, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, Margin = new Padding(3, 3, 3, 8)
        };
        var hostNames = new TextBox
        {
            Dock = DockStyle.Fill, Multiline = true, AcceptsReturn = true,
            ScrollBars = ScrollBars.Vertical, WordWrap = false
        };
        hostNames.Lines = hosts.Where(h => !h.IsLocal).Select(h => h.Host).ToArray();
        var buttons = FlowRow();
        buttons.FlowDirection = FlowDirection.RightToLeft;
        buttons.Padding = new Padding(8);
        var add = new AppButton { Text = "OK", Role = ButtonRole.Primary };
        var cancel = new AppButton { Text = "Abbrechen", DialogResult = DialogResult.Cancel };
        var browse = new AppButton { Text = "Durchsuchen" };
        browse.Click += (_, _) =>
        {
            try
            {
                using var search = new LdapComputerSearchDialog();
                if (search.ShowDialog(dialog) != DialogResult.OK) return;
                string[] selected = search.SelectedHosts;
                if (selected.Length > 0)
                    hostNames.AppendText((hostNames.TextLength == 0 || hostNames.Text.EndsWith(Environment.NewLine) ? "" : Environment.NewLine)
                        + string.Join(Environment.NewLine, selected));
            }
            catch (Exception ex)
            {
                AppMessageBox.Show(dialog,
                    "Die Computersuche konnte nicht geöffnet oder die Auswahl nicht übernommen werden. " +
                    "Computernamen können weiterhin manuell eingegeben werden.\n\n" + ex.Message,
                    "Computer durchsuchen", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
        };
        add.Click += (_, _) =>
        {
            string[] values = hostNames.Lines.Select(x => x.Trim())
                .Where(x => x.Length > 0 && !x.StartsWith('#') && !x.StartsWith(';'))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            string[] invalid = values.Where(x => x.Any(char.IsWhiteSpace)).ToArray();
            if (invalid.Length > 0)
            {
                AppMessageBox.Show(dialog, "Jede Zeile muss genau einen Computernamen oder eine IP-Adresse enthalten:\n" +
                    string.Join(Environment.NewLine, invalid), "Ungültige Eingabe", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            dialog.DialogResult = DialogResult.OK;
            dialog.Close();
        };
        buttons.Controls.Add(browse);
        buttons.Controls.Add(add);
        buttons.Controls.Add(cancel);
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Padding = new Padding(8) };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.Controls.Add(label, 0, 0);
        layout.Controls.Add(hostNames, 0, 1);
        layout.Controls.Add(buttons, 0, 2);
        dialog.Controls.Add(layout);
        dialog.AcceptButton = add;
        dialog.CancelButton = cancel;
        WindowLayout.CompleteInitialization(dialog);
        dialog.Shown += (_, _) => hostNames.Focus();
        return (dialog, hostNames);
    }

    private void ApplyRemoteHosts(string[] entries, string source)
    {
        entries = entries.Where(host => !host.Equals("LOCALHOST", StringComparison.OrdinalIgnoreCase)).ToArray();
        var existing = hosts.Where(h => !h.IsLocal).ToDictionary(h => h.Host, StringComparer.OrdinalIgnoreCase);
        HostState? local = hosts.FirstOrDefault(h => h.IsLocal);
        int removed = existing.Keys.Count(host => !entries.Contains(host, StringComparer.OrdinalIgnoreCase));
        int added = entries.Count(value => !existing.ContainsKey(value));
        InvalidateConnectionChecks();
        hosts.Clear();
        if (local is not null) hosts.Add(local);
        foreach (string value in entries)
            hosts.Add(existing.TryGetValue(value, out HostState? host) ? host : new HostState { Host = value });
        QueueConfigSave(nameof(UpdaterConfig.Hosts));
        lblFile.Text = entries.Length == 0 ? "Keine Remote-Hosts · Prüfung lokal" : $"{source} ({entries.Length})";
        RebuildRows();
        UpdateSummary();
        UpdateButtons();
        Log("SYSTEM", $"Remote-Hostliste aktualisiert ({source}): {added} hinzugefügt, {removed} entfernt");
    }

    private HostState[] SelectedHosts() => ExecutionHosts().Where(host => host.IsSelected).ToArray();

    private HostState[] UpdateTargets(bool onlyFailed) => EligibleUpdateHosts(SelectedHosts(), onlyFailed);

    private HostState[] EligibleUpdateHosts(IEnumerable<HostState> targets, bool onlyFailed) => targets
        .Where(host => MatchesSelectedSoftware(host) || IsDatabaseUploadServer(host)).Where(host => onlyFailed ? host.CanRetryUpdate : host.Scanned).ToArray();

    private void SetAllHostsSelected(bool selected)
    {
        if (busy || selfUpdating) return;
        changingHostSelection = true;
        try
        {
            table.EndEdit();
            foreach (HostState host in hosts)
            {
                host.IsSelected = selected;
                if (host.Row is not null) host.Row.Cells["include"].Value = selected;
            }
        }
        finally { changingHostSelection = false; }
        HostSelectionChanged();
    }

    private void HostSelectionChanged()
    {
        EnsureLocalHost();
        if (localHostInTable != IncludeLocalHost) QueueHostRowsRebuild();
        foreach (HostState local in hosts.Where(h => h.IsLocal)) PaintRow(local);
        InvalidateConnectionChecks();
        UpdateSummary();
        UpdateButtons();
    }

    private void RebuildRows()
    {
        EnsureLocalHost();
        localHostInTable = IncludeLocalHost;
        table.Rows.Clear();
        foreach (HostState host in hosts) host.Row = null;
        foreach (HostState host in ExecutionHosts())
        {
            bool include = Mode == UpdateExecutionMode.Local || (statusFilter.SelectedIndex switch
            {
                1 => host.Result == "Fehler",
                2 => host.Result == "Erfolgreich" || host.CommandSucceeded,
                3 => host.Result == "Bereits aktuell / übersprungen",
                4 => host.Connection == "Nicht erreichbar",
                _ => true
            });
            if (!include) continue;
            int idx = table.Rows.Add(host.IsSelected);
            host.Row = table.Rows[idx];
            host.Row.Tag = host;
            PaintRow(host);
        }
    }

    internal static OpenFileDialog CreateServerSuiteFileDialog() => new()
    {
        Filter = "Server-Suite-Pakete (*.exe;*.zip)|*.exe;*.zip|Server-Suite-Setup (*.exe)|*.exe|Server-Suite-ZIP (*.zip)|*.zip",
        Title = "Server-Suite-Update auswählen"
    };

    private bool TrySelectServerSuitePackage(string path, Action<string>? showWarning = null)
    {
        try
        {
            string version;
            if (ServerSuiteInstaller.IsSetup(path)) version = ServerSuiteInstaller.ReadVersion(path);
            else if (!Path.GetExtension(path).Equals(".zip", StringComparison.OrdinalIgnoreCase) ||
                !UpdatePackageNames.TryServerSuiteVersion(path, out version))
                throw new InvalidDataException("Ungültiger ZIP-Dateiname. Erwartet: nt.server.suite-2026.4.9792.zip");
            SelectIndividualPackage(new SoftwarePackage(UpdateComponents.ServerSuite, path, version));
            return true;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or System.ComponentModel.Win32Exception or UnauthorizedAccessException)
        {
            if (showWarning is not null) showWarning(ex.Message);
            else ShowPackageDialog(() => AppMessageBox.Show(this, ex.Message,
                "Server-Suite-Update", MessageBoxButtons.OK, MessageBoxIcon.Warning));
            return false;
        }
    }

    private async Task TransferFilesAsync()
    {
        HostState[] targets = SelectedRemoteHosts();
        if (busy || selfUpdating || targets.Length == 0 || !ValidateCredentials()) return;
        string remotePath = RemoteDestinationPath();
        if (!Regex.IsMatch(remotePath, @"^[A-Za-z]:\\"))
        {
            AppMessageBox.Show(this, "Bitte einen absoluten Windows-Zielpfad auf den Clients eingeben, z. B. C:\\install\\Novacom.",
                "Zielpfad", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        using OpenFileDialog dialog = new()
        {
            Filter = "Alle Dateien (*.*)|*.*",
            Multiselect = true,
            Title = "Dateien für den Upload auswählen"
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        var files = dialog.FileNames.ToList();

        files = files.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (files.Count == 0)
        {
            AppMessageBox.Show(this, "Bitte mindestens eine Datei für den Upload auswählen.",
                "Dateiübertragung", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        string[] missing = files.Where(path => !File.Exists(path)).ToArray();
        if (missing.Length > 0)
        {
            AppMessageBox.Show(this, "Diese Dateien wurden nicht gefunden:\n" + string.Join(Environment.NewLine, missing),
                "Dateiübertragung", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        string[] duplicateNames = files.Select(path => Path.GetFileName(path))
            .GroupBy(name => name, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1).Select(group => group.Key).ToArray();
        if (duplicateNames.Length > 0)
        {
            AppMessageBox.Show(this, "Mehrere ausgewählte Dateien haben denselben Dateinamen:\n" +
                string.Join(Environment.NewLine, duplicateNames), "Dateinamen doppelt", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        if (AppMessageBox.Show(this,
            $"{files.Count} Datei(en) an die ausgewählten Hosts ({targets.Length}) nach '{remotePath}' übertragen?\n\nEs wird nichts installiert. Dateien mit gleichem Namen und abweichendem Inhalt werden ersetzt. Diese Aktion überträgt Dateien auch dann, wenn die Update-Option 'Kein upload, vorhandene Update-Dateien auf dem Zielrechner verwenden' aktiviert ist.",
            "Dateiübertragung bestätigen", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;

        CaptureCredentials();
        var failures = new ConcurrentBag<string>();
        int succeeded = 0;
        bool completedTransfer = false;
        await InBatchAsync(targets, async ct =>
        {
            var transferFiles = new TransferFileRequest[files.Count];
            for (int i = 0; i < files.Count; i++)
            {
                transferFiles[i] = new TransferFileRequest
                {
                    LocalPath = files[i],
                    Sha256 = await WorkerRunner.Sha256Async(files[i], ct)
                };
            }

            var ready = await PrepareUploadDirectoriesAsync(targets, false, (host, error) =>
            {
                failures.Add(host.Host + ": " + error);
                Mark(host, h => { h.Result = "Fehler"; h.Phase = "Uploadvorbereitung fehlgeschlagen"; h.Error = error; });
                CountCompleted();
            }, ct);
            if (ready is null) return;
            await Parallel.ForEachAsync(ready,
                new ParallelOptions { MaxDegreeOfParallelism = (int)nUpdate.Value, CancellationToken = ct },
                async (host, token) =>
                {
                    try
                    {
                        Mark(host, h => h.Phase = "Dateien werden übertragen");
                        WorkerResult result = await runner.RunAsync(new WorkerRequest
                        {
                            Action = "transfer", Host = host.Host, Username = activeUser, Password = activePassword,
                            UseSsl = activeSsl, HttpsPort = activeHttpsPort, RemoteInstallPath = activeRemoteInstallPath, TransferFiles = transferFiles
                        }, ev =>
                        {
                            Log(host.Host, ev.Phase + ": " + ev.Message);
                            Mark(host, h => h.ApplyProgress(ev));
                        }, token);
                        if (result.Success)
                        {
                            Interlocked.Increment(ref succeeded);
                            Mark(host, h => { h.FinishRun(); h.Phase = "Dateiübertragung abgeschlossen"; h.SetProgress(100); });
                            Log(host.Host, "TRANSFER => OK " + result.Message);
                        }
                        else
                        {
                            string error = FriendlyError(result);
                            failures.Add(host.Host + ": " + error);
                            Mark(host, h => { h.Result = "Fehler"; h.Phase = "Dateiübertragung fehlgeschlagen"; h.Error = error; });
                            Log(host.Host, "TRANSFER => FEHLER " + error);
                        }
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex)
                    {
                        failures.Add(host.Host + ": " + ex.Message);
                        Mark(host, h => { h.Result = "Fehler"; h.Phase = "Dateiübertragung fehlgeschlagen"; h.Error = ex.Message; });
                        Log(host.Host, "TRANSFER => FEHLER " + ex);
                    }
                    finally { CountCompleted(); }
                });
            completedTransfer = true;
        });

        if (!completedTransfer) return;
        string report = $"Dateiübertragung: {succeeded} von {targets.Length} Hosts erfolgreich.";
        if (!failures.IsEmpty)
            report += Environment.NewLine + Environment.NewLine + string.Join(Environment.NewLine, failures);
        else if (succeeded < targets.Length)
            report += Environment.NewLine + "Der Vorgang wurde abgebrochen, bevor alle Hosts bearbeitet wurden.";
        AppMessageBox.Show(this, report, "Dateiübertragung", MessageBoxButtons.OK,
            failures.IsEmpty && succeeded == targets.Length ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
    }

    private async Task SendCommandAsync()
    {
        HostState[] targets = SelectedRemoteHosts();
        if (busy || selfUpdating || targets.Length == 0 || !ValidateCredentials()) return;

        using var dialog = new CommandDialog(targets.Length);
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        bool restartTerminals = dialog.RestartTerminals;
        bool restartPos = dialog.RestartPos;
        bool restartPayment = dialog.RestartPayment;
        bool restartFiscal = dialog.RestartFiscal;
        bool startServerSuite = dialog.StartServerSuite;
        await RunHostActionsAsync(targets, restartTerminals, restartPos, restartPayment, restartFiscal, startServerSuite);
    }

    private async Task RunHostActionsAsync(HostState[] targets, bool restartTerminals, bool restartPos, bool restartPayment, bool restartFiscal, bool startServerSuite)
    {
        if (!CanStartHostScan || targets.Length == 0 || !ValidateTargetCredentials(targets)) return;
        if (!restartTerminals && !restartPos && !restartPayment && !restartFiscal && !startServerSuite)
        {
            AppMessageBox.Show(this, "Bitte eine Aktion auswählen.", "Befehl senden", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        if (restartTerminals && !ConfirmHostCommand(
            $"Windows-Neustart für die ausgewählten Hosts ({targets.Length}) anfordern?\n\n" +
            "Der Neustart wird je Host mit 30 Sekunden Vorlauf angefordert. Geöffnete Programme werden geschlossen; nicht gespeicherte Daten können verloren gehen.\n\n" +
            "Abbrechen im Updater stoppt weitere Aufträge. Bereits übermittelte Neustartaufträge bleiben bestehen.",
            "Terminal neu starten")) return;
        if (restartPos && !ConfirmHostCommand(
            $"KassaPreh auf den ausgewählten Hosts ({targets.Length}) starten / neu starten?\n\n" +
            "Läuft KassaPreh bereits, wird sie sofort per taskkill beendet und im selben Benutzerkonto neu gestartet. Nicht gespeicherte Eingaben können verloren gehen. Läuft sie nicht, wird sie als angemeldeter Benutzer aus dem Standardverzeichnis gestartet. Windows wird dabei nicht neu gestartet.\n\n" +
            "Pfad: C:\\Program Files (x86)\\novatouch\\bin\\KassaPreh.exe\n" +
            "Fehlt die Datei oder lässt sich keine eindeutige Benutzersitzung ermitteln, wird der Host übersprungen. Die temporäre Windows-Aufgabe wird nach der Startprüfung wieder gelöscht.\n\n" +
            "Abbrechen stoppt weitere Aufträge. Bereits gestartete POS-Neustarts werden einschließlich Bereinigung abgeschlossen.",
            "NovaTouch POS neu starten – " + string.Join(", ", targets.Select(host => host.DisplayName)))) return;
        CaptureCredentials();
        int parallelism = (int)nUpdate.Value;
        string action = restartTerminals ? "restart-terminal" : restartPos ? "restart-pos" : "restart-services";
        string logAction = action.ToUpperInvariant();
        string title = restartTerminals ? "Terminal neu starten" : restartPos ? "POS neustart" : "Dienste neu starten";
        var failures = new ConcurrentBag<string>();
        var skipped = new ConcurrentBag<string>();
        int succeeded = 0;
        bool completedRestart = false;
        await InBatchAsync(targets, async ct =>
        {
            await Parallel.ForEachAsync(targets,
                new ParallelOptions { MaxDegreeOfParallelism = parallelism, CancellationToken = ct },
                async (host, token) =>
                {
                    bool commandStarted = false;
                    try
                    {
                        token.ThrowIfCancellationRequested();
                        Mark(host, h =>
                        {
                            h.BeginCommand(restartTerminals, restartPos);
                        });
                        commandStarted = true;
                        using var commandRunner = createCommandRunner();
                        WorkerResult result = await commandRunner.RunAsync(new WorkerRequest
                        {
                            Action = action, Host = host.Host, LocalExecution = host.IsLocal,
                            Username = activeUser, Password = activePassword, UseSsl = activeSsl, HttpsPort = activeHttpsPort,
                            RestartPayment = restartPayment, RestartFiscal = restartFiscal,
                            StartServerSuite = startServerSuite
                        }, ev =>
                        {
                            Log(host.Host, ev.Phase + ": " + ev.Message);
                            Mark(host, h => h.ApplyProgress(ev));
                        }, token);
                        if (result.Success && result.Skipped)
                        {
                            skipped.Add(host.Host + ": " + result.Message);
                            Mark(host, h => h.SkipCommand(result.Message));
                            Log(host.Host, logAction + " => ÜBERSPRUNGEN " + result.Message);
                        }
                        else if (result.Success)
                        {
                            Interlocked.Increment(ref succeeded);
                            Mark(host, h =>
                            {
                                h.CompleteCommand(restartTerminals, DateTimeOffset.Now, restartPos);
                                if (restartPos) h.Phase = result.Message;
                            });
                            Log(host.Host, logAction + " => OK " + result.Message);
                        }
                        else
                        {
                            string error = FriendlyError(result);
                            failures.Add(host.Host + ": " + error);
                            Mark(host, h => h.FailCommand(restartTerminals, error, restartPos));
                            Log(host.Host, logAction + " => FEHLER " + error);
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        if (commandStarted && !restartTerminals && !restartPos) Mark(host, h => h.CancelCommand());
                        throw;
                    }
                    catch (Exception ex)
                    {
                        failures.Add(host.Host + ": " + ex.Message);
                        Mark(host, h => h.FailCommand(restartTerminals, ex.Message, restartPos));
                        Log(host.Host, logAction + " => FEHLER " + ex);
                    }
                    finally { CountCompleted(); }
                });
            completedRestart = true;
        });

        if (!completedRestart && succeeded == 0 && failures.IsEmpty && skipped.IsEmpty) return;
        string report = restartTerminals
            ? $"Windows-Neustart für {succeeded} von {targets.Length} Hosts angefordert.\nDie Spalte 'Verbindung' prüft die WinRM-Erreichbarkeit automatisch ca. alle 10 Sekunden."
            : restartPos ? $"POS-Neustart: {succeeded} von {targets.Length} Hosts erfolgreich; {skipped.Count} übersprungen."
            : $"Neustart: {succeeded} von {targets.Length} Hosts erfolgreich.";
        if (!skipped.IsEmpty) report += Environment.NewLine + Environment.NewLine + string.Join(Environment.NewLine, skipped);
        if (!failures.IsEmpty) report += Environment.NewLine + Environment.NewLine + string.Join(Environment.NewLine, failures);
        if (succeeded + skipped.Count + failures.Count < targets.Length) report += Environment.NewLine + "Der Vorgang wurde abgebrochen, bevor alle Hosts bearbeitet wurden.";
        if (restartTerminals && !completedRestart) report += Environment.NewLine + "Bereits bestätigte Neustartaufträge bleiben bestehen.";
        if (showHostCommandReport is { } showReport) showReport(report, title);
        else AppMessageBox.Show(this, report, title, MessageBoxButtons.OK,
            failures.IsEmpty && succeeded + skipped.Count == targets.Length ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
    }

    private void CaptureCredentials()
    {
        // Capture UI state on the UI thread BEFORE Parallel.ForEachAsync.
        activeUser = txtUser.Text.Trim();
        activePassword = txtPassword.Text;
        activeSsl = chkSsl.Checked;
        activeHttpsPort = (int)nHttpsPort.Value;
        activeForceUpdate = chkForceUpdate.Checked;
        activeLocalInstallPath = txtRemotePath.Text.Trim();
        activeRemoteInstallPath = RemoteDestinationPath();
        activeAdditionalDestination = activeRemoteInstallPath;
        activeSkipZipTransfer = chkSkipZipTransfer.Checked;
        activeSkipLocalPackageCopy = UseLocalPackageSources;
        activeSkipRemotePackageCopy = chkSkipRemotePackageCopy.Checked;
        activeUpdateParallelism = (int)nUpdate.Value;
        activeDatabaseUploadParallelism = activeUpdateParallelism;
        activeIrisUseTls = chkIrisTls.Checked;
        activeCompileAfterInstallation = chkCompileAfterInstallation.Checked;
        activeUploadToZzzSoftware = chkUploadToZzzSoftware.Checked;
        activeRestartPosAfterUpdate = chkRestartPosAfterUpdate.Checked;
        activeStreamDatabasePackages = chkSkipLocalPackageCopy.Checked || activeSkipRemotePackageCopy;
    }

    private WorkerRequest Request(string action, HostState host, UpdateComponents components = UpdateComponents.All)
    {
        var request = new WorkerRequest
        {
        Action = action, Host = host.Host,
        LocalExecution = host.IsLocal,
        Parallelism = activeUpdateParallelism,
        Username = host.IsLocal ? "" : activeUser, Password = host.IsLocal ? "" : activePassword, UseSsl = !host.IsLocal && activeSsl, HttpsPort = activeHttpsPort, ForceUpdate = activeForceUpdate,
        RemoteInstallPath = host.IsLocal ? activeLocalInstallPath : activeRemoteInstallPath,
        SkipZipTransfer = !host.IsLocal && activeSkipZipTransfer, SkipLocalPackageCopy = host.IsLocal && activeSkipLocalPackageCopy,
        SkipRemotePackageCopy = !host.IsLocal && activeSkipRemotePackageCopy,
        PaymentZip = (components & UpdateComponents.Payment) != 0 ? paymentZip : "",
        PaymentVersion = (components & UpdateComponents.Payment) != 0 ? paymentVersion : "",
        PaymentSha256 = (components & UpdateComponents.Payment) != 0 ? paymentHash : "",
        FiscalZip = (components & UpdateComponents.Fiscal) != 0 ? fiscalZip : "",
        FiscalVersion = (components & UpdateComponents.Fiscal) != 0 ? fiscalVersion : "",
        FiscalSha256 = (components & UpdateComponents.Fiscal) != 0 ? fiscalHash : "",
        ServerSuiteZip = (components & UpdateComponents.ServerSuite) != 0 && !ServerSuiteInstaller.IsSetup(serverSuiteZip) ? serverSuiteZip : "",
        ServerSuiteSetup = (components & UpdateComponents.ServerSuite) != 0 && ServerSuiteInstaller.IsSetup(serverSuiteZip) ? serverSuiteZip : "",
        ServerSuiteVersion = (components & UpdateComponents.ServerSuite) != 0 ? serverSuiteVersion : "",
        ServerSuiteSha256 = (components & UpdateComponents.ServerSuite) != 0 ? serverSuiteHash : ""
        };
        request.MsiPackages = msiPackages.Where(pair => (pair.Key & components) != 0).Select(pair => pair.Value).ToArray();
        if (action == "update" && (components & UpdateComponents.Msi) != UpdateComponents.None && (components & UpdateComponents.ZipServices) == UpdateComponents.None)
            request.MsiPackage = request.MsiPackages.Single();
        return request;
    }

    private UpdateComponents SelectedUpdateComponents() =>
        (string.IsNullOrWhiteSpace(paymentZip) ? UpdateComponents.None : UpdateComponents.Payment) |
        (string.IsNullOrWhiteSpace(fiscalZip) ? UpdateComponents.None : UpdateComponents.Fiscal) |
        (string.IsNullOrWhiteSpace(serverSuiteZip) ? UpdateComponents.None : UpdateComponents.ServerSuite) |
        msiPackages.Keys.Aggregate(UpdateComponents.None, (mask, component) => mask | component);

    private UpdateComponents ComponentsForUpdate(HostState host, bool onlyFailed) =>
        (onlyFailed && host.Updates is { } state ? state.Pending : SelectedUpdateComponents()) &
        (host.IsLocal ? UpdateComponents.All : (host.InstalledComponents ?? UpdateComponents.All) | UpdateComponents.Msi);

    private bool ValidateCredentials() => ValidateTargetCredentials(SelectedHosts());

    private bool ValidateTargetCredentials(HostState[] targets)
    {
        if (!targets.Any(host => !host.IsLocal)) return true;
        if (!string.IsNullOrWhiteSpace(txtUser.Text) && txtPassword.TextLength == 0)
        {
            AppMessageBox.Show(this, "Bitte das Passwort für den angegebenen Benutzer eingeben. Bei leerem Benutzernamen wird die aktuelle Windows-Anmeldung verwendet.");
            return false;
        }
        return true;
    }

    private Task RunScansAsync() => StartHostScan(SelectedHosts());

    private async Task RunScansCoreAsync(HostState[] targets)
    {
        if (!CanStartHostScan || targets.Length == 0 || !ValidateTargetCredentials(targets)) return;
        connectionScanPaused = true;
        InvalidateConnectionChecks();
        try { await RunScanPhaseAsync(targets); }
        finally
        {
            connectionScanPaused = false;
            if (targets.All(host => host.Result != "Abgebrochen")) _ = RefreshConnectionsAsync();
        }
    }

    private async Task RunScanPhaseAsync(HostState[] targets)
    {
        targets = targets.Where(host => MatchesSelectedSoftware(host) || IsDatabaseUploadServer(host)).ToArray();
        if (targets.Length == 0) return;
        CaptureCredentials();
        int parallelism = (int)nScan.Value;
        await InBatchAsync(targets, async ct =>
        {
            hostScanCancellation = cancellation;
            UpdateButtons();
            try
            {
                // Each slot owns one host from connection through inventory. A slow
                // connection must not hold up version reads on other connected hosts.
                await ParallelPhaseAsync(targets, parallelism, async (host, token) =>
                {
                    Mark(host, h =>
                    {
                        h.Connection = "Prüfung läuft"; h.Phase = "Verbindung"; h.Result = "Läuft"; h.Error = ""; h.Scanned = false;
                        h.DotNet48Installed = null; h.PosVersion = h.NtcVersion = "–";
                        h.Rk = h.RkHint = "";
                    });
                    var result = await DoWorkerAsync(host, "probe", token);
                    Mark(host, h =>
                    {
                        h.ConnectionState.SetForegroundStatus(result.Success ? (h.IsLocal ? "Lokal" : "Verbunden") : "Nicht erreichbar",
                            result.Success && !h.IsLocal ? activeSsl : null);
                        h.Phase = result.Success ? "Verbunden" : "Verbindungsfehler";
                        h.Error = result.Success ? "" : FriendlyError(result);
                        h.Result = result.Success ? "Läuft" : "Fehler";
                    });
                    if (!result.Success)
                    {
                        CountCompleted();
                        return;
                    }
                    token.ThrowIfCancellationRequested();
                    Mark(host, h => h.Phase = "Versionen werden gelesen");
                    result = await DoWorkerAsync(host, "scan", token);
                    Mark(host, h =>
                    {
                        h.Scanned = result.Success;
                        ReadScanInventory(h, result);
                        if (result.Success) { h.PaymentBefore = h.Payment; h.FiscalBefore = h.Fiscal; h.ServerSuiteBefore = h.ServerSuite; h.PosBefore = h.PosVersion; h.NtcBefore = h.NtcVersion; }
                        h.Phase = result.Success ? "Scan abgeschlossen" : "Scan fehlgeschlagen";
                        h.Result = result.Success ? "Bereit" : "Fehler";
                        h.Error = result.Success ? "" : FriendlyError(result);
                    });
                    CountCompleted();
                }, ct);
            }
            finally { hostScanCancellation = null; if (!IsDisposed) UpdateButtons(); }
        });
    }

    private Task RunUpdatesAsync(bool onlyFailed) => RunUpdatesForHostsAsync(onlyFailed, SelectedHosts());

    private async Task RunUpdatesForHostsAsync(bool onlyFailed, HostState[] targets)
    {
        if (!CanStartHostScan || targets.Length == 0) return;
        if (SelectedUpdateComponents() == UpdateComponents.None && additionalFiles.Count == 0)
        {
            AppMessageBox.Show(this, "Mindestens ein Update-Paket auswählen oder den Softwareordner einlesen."); return;
        }
        var selected = EligibleUpdateHosts(targets, onlyFailed);
        if (selected.Length > 0)
        {
            selected = selected.Where(host => NeedsAdditionalFiles(host, onlyFailed) || ComponentsForUpdate(host, onlyFailed) != UpdateComponents.None ||
                (chkUploadToZzzSoftware.Checked && msiPackages.Count > 0 && (!onlyFailed || host.Updates?.DatabaseUploadCompleted != true)) ||
                (chkRestartPosAfterUpdate.Checked && !host.IsLocal && (!onlyFailed || host.Updates?.PosRestartCompleted != true)) ||
                (onlyFailed && host.Updates is { } state && (state.DatabaseUploadError.Length > 0 || state.PosRestartError.Length > 0 || state.SoftwareCompilationError.Length > 0 ||
                    (chkCompileAfterInstallation.Checked && host.IsLocal && state.NtcInstalled && !state.SoftwareCompilationCompleted)))).ToArray();
            if (selected.Length == 0)
            {
                AppMessageBox.Show(this, "Für die ausgewählten Hosts sind keine ausstehenden Update-Schritte vorhanden.",
                    "Keine passenden Update-Pakete", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
        }
        if (!ValidateTargetCredentials(selected)) return;
        if (!EnsureLocalInstallationAccess(selected, onlyFailed)) return;
        if (!IsUpdatePathValid(selected))
        {
            AppMessageBox.Show(this, "Bitte einen absoluten Windows-Zielpfad für die Update-Dateien eingeben, z. B. C:\\install\\Novacom.",
                "Zielpfad", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        if (selected.Length == 0)
        {
            AppMessageBox.Show(this, onlyFailed ? "Keine ausgewählten Hosts mit Prüf- oder Updatefehlern vorhanden." : "Zuerst die ausgewählten Hosts prüfen und Versionen auslesen."); return;
        }
        UpdateComponents needed = selected.Aggregate(UpdateComponents.None, (components, host) => components | ComponentsForUpdate(host, onlyFailed));
        UpdateComponents missing = needed & ~SelectedUpdateComponents();
        if (missing != UpdateComponents.None)
        {
            AppMessageBox.Show(this, "Für die Wiederholung bitte das Update-Paket auswählen: " + HostUpdateState.Label(missing),
                "Fehlende Update-Datei", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        string confirmation = UpdateConfirmation(selected, needed, onlyFailed);
        bool confirmed = confirmUpdate?.Invoke(confirmation) ?? AppMessageBox.Show(this, confirmation,
            "Update bestätigen", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes;
        if (!confirmed) return;
        CaptureCredentials();
        CaptureAdditionalFiles(selected.Any(host => NeedsAdditionalFiles(host, onlyFailed)));
        activeDatabaseTargets = null;
        lastUpdateForce = activeForceUpdate;
        Guid updateRunId = Guid.NewGuid();
        foreach (HostState host in selected)
        {
            UpdateComponents components = ComponentsForUpdate(host, onlyFailed);
            if (!onlyFailed || host.Updates is null)
                Mark(host, h => h.Updates = new HostUpdateState(components) { RunId = updateRunId, PosVersionBeforeUpdate = h.PosVersion });
        }
        await InBatchAsync(selected, async ct =>
        {
            foreach (HostState host in selected)
                Mark(host, h => { h.Result = "Läuft"; h.Error = ""; h.Attempt = 0; h.Phase = "Paketdateien werden geprüft"; });
            UpdateComponents hashComponents = needed;
            activeInstallHashComponents = needed;
            if (activeUploadToZzzSoftware && selected.Any(host => host.Updates?.DatabaseUploadCompleted != true))
                hashComponents |= SelectedUpdateComponents() & UpdateComponents.Msi;
            try
            {
                await PrepareUpdatePackageHashesAsync(hashComponents, ct);
                await PrepareAdditionalFilesAsync(needed, ct);
            }
            catch (Exception ex)
            {
                foreach (HostState host in selected)
                    Mark(host, h =>
                    {
                        h.Result = ex is OperationCanceledException ? "Abgebrochen" : "Fehler";
                        h.Phase = "Paketprüfung " + (ex is OperationCanceledException ? "abgebrochen" : "fehlgeschlagen");
                        h.UpdateFailed = true;
                        h.Error = ex is OperationCanceledException ? "" : ex.Message;
                        if (ex is not OperationCanceledException)
                            foreach (var component in HostUpdateState.Each(h.Updates!.Pending)) h.Updates.Fail(component, ex.Message);
                    });
                throw;
            }
            Log("SYSTEM", $"Update gestartet. Modus: {(activeForceUpdate ? "FORCE" : "Normal")}; Hosts: {selected.Length}; Payment: {paymentVersion}; Fiscal: {fiscalVersion}; Server Suite: {serverSuiteVersion}; LOKAL: {(activeSkipLocalPackageCopy ? "direkte Quellen" : activeLocalInstallPath)}; Remote-Paketablage: {(activeSkipRemotePackageCopy ? "nur temporär" : activeRemoteInstallPath)}; Remote-Übertragung: {(activeSkipZipTransfer && !activeSkipRemotePackageCopy ? "deaktiviert" : "aktiv")}");
            Log("SYSTEM", $"zzzSoftware: {(activeUploadToZzzSoftware ? "aktiviert" : "deaktiviert")}; {msiPackages.Count} MSI-Paket(e) ausgewählt; POS-Neustart: {(activeRestartPosAfterUpdate ? "nur für ältere POS nach neuem POS-MSI-Upload" : "deaktiviert")}");
            ResetProgress(selected.Length);
            var ready = selected;
            if (!activeSkipZipTransfer)
            {
                ready = await PrepareUploadDirectoriesAsync(selected, true, (host, error) =>
                {
                    Mark(host, h => { h.Phase = "Uploadvorbereitung fehlgeschlagen"; h.Error = error; h.Result = "Fehler"; h.UpdateFailed = true; });
                }, ct);
                if (ready is null) return;
            }
            await ParallelPhaseAsync(ready, (int)nUpdate.Value, async (host, token) =>
            {
                await ExecuteHostUpdateAsync(host, token);
            }, ct);
            await CompleteUpdateRunAsync(selected, ct);
            foreach (HostState host in selected) CountCompleted();
            Log("SYSTEM", "Update-Durchlauf abgeschlossen.");
        });
        hasCompletedUpdate = true;
        if (!IsDisposed) UpdateButtons();
    }

    private async Task UpdateHostAsync(HostState host, CancellationToken token, Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        HostUpdateState state = host.Updates ?? throw new InvalidOperationException("Update-Komponenten wurden nicht vorbereitet.");
        state.RestrictTo(host.IsLocal ? UpdateComponents.All : (host.InstalledComponents ?? UpdateComponents.All) | UpdateComponents.Msi);
        delay ??= (duration, ct) => Task.Delay(duration, ct);
        try
        {
            int scanAttempt = 0;
            if (state.Pending != UpdateComponents.None && !host.Scanned)
            {
                bool ready = await PrepareHostInstallationAsync(host, token, delay);
                scanAttempt = host.Attempt;
                if (!ready) { FinishHostUpdate(host); return; }
            }
            var lanes = InstallationLanes(host, state.Pending);
            Log(host.Host, "Installationsablauf: Dienste parallel zur MSI-Reihe NTC → POS → NTV → SOL; Upload je Paket nach seinem bestätigten MSI-Abschluss.");
            int[] attempts = await Task.WhenAll(lanes.Select(async lane =>
            {
                int maximum = 0;
                foreach (var component in lane)
                    maximum = Math.Max(maximum, await InstallComponentAsync(host, component, token, delay));
                if (lane.Any(component => (component & UpdateComponents.Msi) != 0))
                    StartInstallationCompilation(host, token);
                return maximum;
            }));
            int maximumAttempt = Math.Max(scanAttempt, attempts.DefaultIfEmpty(0).Max());
            Mark(host, h => { if (!state.SoftwareCompilationRunning) h.Attempt = maximumAttempt; });
            StartInstallationCompilation(host, token);
            FinishHostUpdate(host);
        }
        catch (OperationCanceledException)
        {
            Mark(host, h =>
            {
                state.StopActiveComponents();
                h.UpdateFailed = state.Pending != UpdateComponents.None;
                if (!string.IsNullOrWhiteSpace(state.ErrorText)) h.Error = state.ErrorText;
                h.Result = "Abgebrochen"; h.Phase = "Update abgebrochen";
            });
            throw;
        }
    }
    private void FinishHostUpdate(HostState host)
    {
        HostUpdateState state = host.Updates!;
        Mark(host, h =>
            {
                if (state.SoftwareCompilationRunning || state.DatabaseUploadRunning)
                {
                    h.Result = "Läuft";
                    return;
                }
                h.UpdateFailed = state.Pending != UpdateComponents.None || state.ErrorText.Length > 0;
                if (h.UpdateFailed)
                {
                    if (!string.IsNullOrWhiteSpace(state.ErrorText)) h.Error = state.ErrorText;
                    h.Result = "Fehler";
                    h.Phase = state.Pending != UpdateComponents.None ? "Maximal 3 Versuche: " + HostUpdateState.Label(state.Pending)
                        : state.AdditionalFilesError.Length > 0 ? "Übertragung zusätzlicher Dateien fehlgeschlagen"
                        : state.SoftwareCompilationError.Length > 0 ? "Softwarepakete kompilieren fehlgeschlagen"
                        : state.DatabaseUploadError.Length > 0 ? "zzzSoftware-Upload fehlgeschlagen" : "POS-Neustart fehlgeschlagen";
                }
                else
                {
                    h.Error = "";
                    h.Result = state.AllSkipped ? "Übersprungen" : state.Changed ? "Erfolgreich" : "Bereits aktuell / übersprungen";
                    h.Phase = state.Attempted == UpdateComponents.None && state.AdditionalFilesCompleted ? state.AdditionalFilesMessage
                        : state.PosRestartCompleted ? state.PosRestartMessage + (h.RebootRequired ? " · Windows-Neustart erforderlich" : "")
                        : state.Attempted == UpdateComponents.None && state.DatabaseUploadCompleted
                        ? (state.Changed ? "zzzSoftware-Upload abgeschlossen" : "zzzSoftware geprüft – kein Upload erforderlich")
                        : state.AllSkipped ? "Keine ausgewählten Komponenten installiert – übersprungen" : h.RebootRequired ? "Verifiziert – Windows-Neustart erforderlich" : "Verifiziert";
                }
                h.Phase = string.Join(" · ", new[] { h.Phase, state.SoftwareCompilationMessage, state.DatabaseUploadMessage, state.PosRestartSkipMessage, state.AdditionalFilesMessage }
                    .Where(message => message.Length > 0).Distinct());
                if (!h.UpdateFailed && state.Changed) h.SetProgress(100);
            });
    }

    private void InvalidateConnectionChecks()
    {
        connectionGeneration++;
        connectionCancellation?.Cancel();
    }

    private async Task RefreshConnectionsAsync()
    {
        if (connectionClosing || IsDisposed || selfUpdating || connectionScanPaused || connectionCheckRunning || hosts.Count == 0) return;
        // Do not repeatedly authenticate while credentials are being edited.
        if (txtUser.Focused || txtPassword.Focused || nHttpsPort.ContainsFocus || (!string.IsNullOrWhiteSpace(txtUser.Text) && txtPassword.TextLength == 0)) return;

        var targets = SelectedRemoteHosts().Where(host => MatchesSelectedSoftware(host) || IsDatabaseUploadServer(host)).ToDictionary(h => h.Host, h => (Host: h, Revision: h.ConnectionState.Revision), StringComparer.OrdinalIgnoreCase);
        if (targets.Count == 0) return;
        var received = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
        int generation = connectionGeneration;
        int parallelism = Math.Clamp((int)nScan.Value, 1, 40);
        bool useSsl = chkSsl.Checked;
        int httpsPort = (int)nHttpsPort.Value;
        string transport = useSsl ? $"WinRM HTTPS/{httpsPort}" : "WinRM HTTP/5985";
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(Math.Max(10, Math.Ceiling(targets.Count / (double)parallelism) * 6 + 5)));
        connectionCancellation = timeout;
        connectionCheckRunning = true;

        void MissingResults(string error)
        {
            foreach (var target in targets.Values)
                if (!received.ContainsKey(target.Host.Host))
                    ApplyConnectionResult(target.Host, target.Revision, generation, null, error, DateTimeOffset.Now, useSsl);
        }

        try
        {
            WorkerResult result = await connectionRunner.RunAsync(new WorkerRequest
            {
                Action = "monitor-connections", Hosts = targets.Keys.ToArray(), Parallelism = parallelism,
                Username = txtUser.Text.Trim(), Password = txtPassword.Text, UseSsl = useSsl, HttpsPort = httpsPort
            }, ev =>
            {
                if (string.IsNullOrEmpty(ev.Host) || !targets.TryGetValue(ev.Host, out var target)) return;
                received.TryAdd(ev.Host, 0);
                DateTimeOffset checkedAt = DateTimeOffset.Now;
                Ui(() => ApplyConnectionResult(target.Host, target.Revision, generation, ev.Connected,
                    transport + ": " + DisplayText.Clean(ev.Message), checkedAt, useSsl));
            }, timeout.Token);
            if (!result.Success) MissingResults("Automatische Verbindungsprüfung fehlgeschlagen: " + FriendlyError(result));
            else MissingResults("Keine Rückmeldung der automatischen Verbindungsprüfung.");
        }
        catch (OperationCanceledException) { MissingResults("Zeitlimit der automatischen Verbindungsprüfung überschritten."); }
        catch (Exception ex) { MissingResults("Automatische Verbindungsprüfung fehlgeschlagen: " + DisplayText.Clean(ex.Message)); }
        finally
        {
            connectionCancellation = null;
            connectionCheckRunning = false;
        }
    }

    private void ApplyConnectionResult(HostState host, int revision, int generation, bool? connected, string detail, DateTimeOffset checkedAt, bool usesHttps)
    {
        if (connectionClosing || IsDisposed || connectionScanPaused || generation != connectionGeneration || !host.IsSelected || !hosts.Contains(host)) return;
        string previous;
        string previousResult;
        lock (host)
        {
            previous = host.Connection;
            previousResult = host.Result;
            if (!host.ApplyConnectionCheck(revision, connected, detail, checkedAt, usesHttps)) return;
        }
        if (previous != host.Connection)
        {
            Log(host.Host, "VERBINDUNG => " + host.Connection);
            UpdateButtons();
        }
        if (previousResult != host.Result) Log(host.Host, "NEUSTART => " + host.Result);
        if ((previous != host.Connection && statusFilter.SelectedIndex == 4) ||
            (previousResult != host.Result && statusFilter.SelectedIndex is 1 or 2)) RebuildRows();
        PaintRow(host);
        UpdateSummary();
    }

    private async Task<HostState[]?> PrepareUploadDirectoriesAsync(HostState[] targets, bool forUpdate,
        Action<HostState, string> failed, CancellationToken ct)
    {
        if (forUpdate) targets = targets.Where(MatchesSelectedSoftware).ToArray();
        var checks = new ConcurrentDictionary<HostState, WorkerResult>();
        foreach (HostState host in targets.Where(h => h.IsLocal || (forUpdate && activeSkipRemotePackageCopy)))
            checks[host] = new WorkerResult { Success = true, UploadRequired = false };
        void Progress(HostState host, WorkerEvent ev)
        {
            Log(host.Host, ev.Phase + ": " + ev.Message);
            Mark(host, h => h.ApplyProgress(ev));
        }
        await Parallel.ForEachAsync(targets.Where(h => !h.IsLocal && (!forUpdate || !activeSkipRemotePackageCopy)),
            new ParallelOptions { MaxDegreeOfParallelism=(int)nUpdate.Value, CancellationToken=ct }, async (host, token) =>
        {
            try
            {
                var request=Request("check-upload-directory",host, forUpdate ? host.Updates?.Pending ?? UpdateComponents.All : UpdateComponents.All);
                request.CheckUpdateUpload=forUpdate;
                request.RetryUpdate=forUpdate && host.Updates is { } state && (state.Attempted & state.Pending) != UpdateComponents.None;
                WorkerResult result=new();
                for (int attempt=1; attempt <= (forUpdate ? 3 : 1); attempt++)
                {
                    result=await runner.RunAsync(request, ev => Progress(host,ev), token);
                    if (result.Success) break;
                    if (forUpdate && attempt < 3) await Task.Delay(TimeSpan.FromSeconds(attempt*3),token);
                }
                if (!result.Success) throw new InvalidOperationException(FriendlyError(result));
                if (result.UploadRequired && result.UploadDirectory is null) throw new InvalidOperationException("Keine gültige Uploadordner-Prüfung erhalten.");
                checks[host]=result;
                if (result.UploadDirectory is { } directory)
                    Log(host.Host,$"Uploadziel geprüft: {directory.Path}; {directory.EntryCount} Einträge" +
                        (directory.CanClean ? "" : "; Bereinigung gesperrt: " + directory.ProtectionReason));
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { Log(host.Host,"UPLOADZIEL => FEHLER " + ex.Message); failed(host,ex.Message); }
        });
        var nonempty=targets.Where(h => checks.TryGetValue(h,out var check) && check.UploadRequired && check.UploadDirectory is { EntryCount: > 0 })
            .Select(h => (Host:h.Host, Directory:checks[h].UploadDirectory!)).ToArray();
        if (nonempty.Length > 0)
        {
            ct.ThrowIfCancellationRequested();
            using var dialog=new UploadDirectoryDialog(nonempty);
            DialogResult choice=dialog.ShowDialog(this);
            if (choice is not DialogResult.Yes and not DialogResult.No)
            {
                foreach (var host in checks.Keys) Mark(host,h => { h.FinishRun(cancelled: true); h.Phase="Upload abgebrochen"; });
                Log("SYSTEM","Upload vor der Bereinigung abgebrochen.");
                return null;
            }
            if (choice == DialogResult.Yes)
            {
                var cleanTargets=targets.Where(h => checks.TryGetValue(h,out var check) && check.UploadDirectory is { EntryCount: > 0, CanClean:true }).ToArray();
                await Parallel.ForEachAsync(cleanTargets,
                    new ParallelOptions { MaxDegreeOfParallelism=(int)nUpdate.Value, CancellationToken=ct }, async (host,token) =>
                {
                    try
                    {
                        var request=Request("clean-upload-directory",host);
                        request.ExpectedDirectorySnapshot=checks[host].UploadDirectory!.Snapshot;
                        var result=await runner.RunAsync(request, ev => Progress(host,ev), token);
                        if (!result.Success) throw new InvalidOperationException(FriendlyError(result));
                        Log(host.Host,"UPLOADZIEL BEREINIGT: " + checks[host].UploadDirectory!.Path);
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex)
                    {
                        checks.TryRemove(host,out _);
                        Log(host.Host,"UPLOADZIEL => FEHLER " + ex.Message);
                        failed(host,ex.Message);
                    }
                });
            }
            else foreach (var host in checks.Keys) Log(host.Host,"Upload ohne Bereinigung bestätigt.");
        }
        ct.ThrowIfCancellationRequested();
        return targets.Where(checks.ContainsKey).ToArray();
    }

    private async Task<WorkerResult> DoWorkerAsync(HostState host, string action, CancellationToken ct,
        UpdateComponents components = UpdateComponents.All, bool retryUpdate = false)
    {
        Log(host.Host, action.ToUpperInvariant() + (action == "update" ? " [" + HostUpdateState.Label(components) + "]" : "") + " gestartet");
        WorkerRequest request = Request(action, host, components);
        request.RetryUpdate = retryUpdate;
        if (action == "update")
            lock (host) request.CompletedServiceNames = host.Updates?.CompletedServiceNames.ToArray() ?? [];
        WorkerResult result = await runner.RunAsync(request, ev =>
        {
            Log(host.Host, ev.Phase + ": " + ev.Message);
            Mark(host, h =>
            {
                if (action == "update" && h.Updates is { } updates)
                {
                    updates.ReportProgress(components, ev);
                    if (updates.SoftwareCompilationRunning) return;
                    h.ApplyProgress(ev);
                    h.Attempt = updates.ProgressFor(components)?.Attempt ?? h.Attempt;
                }
                else h.ApplyProgress(ev);
            });
        }, ct);
        if (action == "scan")
        {
            Log(host.Host, DisplayText.DotNet48Description(result.DotNet48Installed));
            Log(host.Host, "NovaTouch POS: " + (string.IsNullOrWhiteSpace(result.PosVersion) ? "Nicht geprüft" : result.PosVersion));
        }
        if (result.Services.Length > 0 && action != "probe")
            foreach (var svc in result.Services)
                Log(host.Host, svc.Kind == "serversuite"
                    ? $"{svc.Name}: Registry-Version={svc.ProductVersion}, Status={svc.State}, Registry-InstallDir={svc.RegistryInstallDir}, Suite={svc.InstallDir}, Dienst-EXE={svc.ExePath}"
                    : $"{svc.Name}: Product={svc.ProductVersion}, File={svc.FileVersion}, Status={svc.State}");
        Log(host.Host, action + " => " + (result.Success ? "OK" : "FEHLER") + " " + (result.Success ? result.Message : FriendlyError(result)));
        return result;
    }

    private static string FriendlyError(WorkerResult r) => DisplayText.Clean(
        !string.IsNullOrWhiteSpace(r.Error) ? r.Error : (!string.IsNullOrWhiteSpace(r.Message) ? r.Message : "Unbekannter Fehler"));

    private async Task InBatchAsync(IReadOnlyCollection<HostState> targets, Func<CancellationToken, Task> task)
    {
        busy = true; cancellation = new CancellationTokenSource();
        CancellationToken runToken = cancellation.Token;
        installationDatabaseTargets = new Lazy<Task<IrisUploadTarget[]>>(() => prepareDatabaseTargets(runToken));
        installationUploads.Clear();
        scheduledInstallationUploads.Clear();
        installationCompilations.Clear();
        remoteInstallationTargets.Clear();
        foreach (HostState host in targets)
            Mark(host, h =>
            {
                if (h.Result == "Fehler" || h.Error.Length > 0)
                    Log(h.Host, "Vorheriges Ergebnis: " + h.Result + " – " + DisplayText.Information(h.Phase, h.Error));
                h.BeginRun();
            });
        ResetProgress(targets.Count);
        UpdateButtons();
        bool cancelled = false;
        string batchError = "";
        try { await task(cancellation.Token); }
        catch (OperationCanceledException) { cancelled = true; Log("SYSTEM", "Verarbeitung abgebrochen"); }
        catch (Exception ex)
        {
            batchError = ex.Message;
            Log("SYSTEM", "FEHLER: " + ex);
            AppMessageBox.Show(this, ex.Message, "Fehler", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            if (installationUploads.Count > 0 || installationCompilations.Count > 0)
            {
                if (cancelled || batchError.Length > 0) cancellation.Cancel();
                try { await Task.WhenAll(installationUploads.Values.Concat(installationCompilations.Values)); }
                catch (OperationCanceledException) { cancelled = true; }
                catch (Exception ex) { batchError = ex.Message; Log("SYSTEM", "zzzSoftware-Upload: " + ex.Message); }
            }
            foreach (HostState host in targets)
                Mark(host, h => h.FinishRun(cancelled || cancellation.IsCancellationRequested, batchError));
            cancellation.Dispose(); cancellation = null; busy = false;
            preparedPackageHashes = null;
            activeAdditionalFiles = [];
            activeInstallHashComponents = UpdateComponents.All;
            activeDatabaseTargets = null;
            installationDatabaseTargets = null;
            installationUploads.Clear();
            scheduledInstallationUploads.Clear();
            installationCompilations.Clear();
            remoteInstallationTargets.Clear();
            activePassword = "";
            RebuildRows();
            UpdateSummary(); UpdateButtons();
        }
    }

    private async Task ParallelPhaseAsync(IEnumerable<HostState> selected, int parallelism, Func<HostState, CancellationToken, Task> action, CancellationToken ct)
    {
        await Parallel.ForEachAsync(selected, new ParallelOptions { MaxDegreeOfParallelism = parallelism, CancellationToken = ct }, async (host, token) =>
        {
            try { await action(host, token); }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                Mark(host, h => { h.Error = ex.Message; h.Result = "Fehler"; h.Phase = "Fehler"; });
                Log(host.Host, "Nicht abgefangener Hostfehler: " + ex);
                CountCompleted();
            }
        });
    }

    private void ReadScanInventory(HostState h, WorkerResult result)
    {
        h.DotNet48Installed = result.DotNet48Installed;
        h.Rk = result.Rk;
        h.RkHint = result.RkHint;
        ReadMsiInventory(h, result);
        h.Services = result.Services.ToList();
        if (result.Success) { ReadVersions(h); h.InstalledComponents = InstalledComponents(h); h.HasIrisInstances = result.HasIrisInstances; }
        else { h.Payment = "–"; h.Fiscal = "–"; h.ServerSuite = "–"; h.KsmVersion = "–"; }
    }

    private void ReadVersions(HostState h)
    {
        h.Payment = DisplayText.ServiceVersions(h.Services.Where(s => s.Kind == "payment"));
        h.Fiscal = DisplayText.ServiceVersions(h.Services.Where(s => s.Kind == "fiscal"));
        h.ServerSuite = DisplayText.ServiceVersions(h.Services.Where(s => s.Kind == "serversuite"));
        string[] ksm = h.Services.Where(service => service.Kind == "serversuite")
            .Select(service => service.KsmVersion.Length == 0 ? "–" : DisplayText.Clean(service.KsmVersion))
            .Where(version => version != "Nicht installiert").Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        h.KsmVersion = ksm.Length == 0 ? "Nicht installiert" : string.Join(", ", ksm);
    }

    private void Mark(HostState h, Action<HostState> update)
    {
        lock (h) update(h);
        Ui(() => { PaintRow(h); UpdateSummary(); });
    }

    private void PaintRow(HostState h)
    {
        if (h.Row is null) return;
        string connection;
        string connectionToolTip;
        bool connectionUsesHttps;
        string info;
        int? rowProgress;
        int attempt;
        lock (h)
        {
            connection = h.Connection == "Verbunden" ? "WinRM - OK" : h.Connection;
            connectionUsesHttps = !h.IsLocal && h.Connection == "Verbunden" && h.ConnectionState.UsesHttps is true;
            connectionToolTip = h.ConnectionState.ToolTip;
            info = DisplayText.Information(h.Phase, h.Error);
            rowProgress = h.ProgressPercent;
            attempt = h.Attempt;
        }
        var cells = h.Row.Cells;
        cells["include"].ReadOnly = h.IsLocal && LocalFallback;
        cells["include"].Value = h.IsSelected;
        cells["hostname"].Value = h.DisplayName;
        cells["rk"].Value = h.Rk;
        cells["rk"].ToolTipText = h.RkHint.Length > 0 ? h.RkHint : h.Rk;
        if (!Equals(cells["connection"].Tag, connectionUsesHttps))
        {
            cells["connection"].Tag = connectionUsesHttps;
            InvalidateColumnContent(table.Columns["connection"]);
        }
        cells["connection"].Value = connection;
        cells["connection"].ToolTipText = connectionToolTip;
        cells["dotnet48"].Value = DisplayText.DotNet48(h.DotNet48Installed);
        cells["dotnet48"].ToolTipText = DisplayText.DotNet48Description(h.DotNet48Installed);
        cells["serversuite"].ToolTipText = DisplayText.ServiceInstances(h.Services.Where(s => s.Kind == "serversuite"), h.ServerSuite);
        cells["ntv"].ToolTipText = string.Join(Environment.NewLine, h.InstalledPrograms.Where(program => program.Kind == "ntv")
            .Select(program => program.DisplayName + ": " + (program.Version.Length == 0 ? "Version unbekannt" : program.Version)));
        cells["oman"].ToolTipText = string.Join(Environment.NewLine, h.InstalledPrograms.Where(program => program.Kind == "oman")
            .Select(program => program.DisplayName + ": " + (program.Version.Length == 0 ? "Version unbekannt" : program.Version)));
        cells["ksm"].Value = h.KsmVersion;
        cells["ksm"].ToolTipText = string.Join(Environment.NewLine, h.Services.Where(service => service.Kind == "serversuite")
            .Select(service => service.Name + ": " + service.KsmVersion + " · " + service.KsmInstallDir +
                (service.KsmError.Length == 0 ? "" : " · " + service.KsmError)));
        cells["ntc"].ToolTipText = string.Join(Environment.NewLine, h.InstalledPrograms.Select(p => p.DisplayName + ": " + p.Version));
        // Bei mehreren abweichenden Versionsständen bleibt der volle Inhalt per Tooltip lesbar.
        cells["payment"].ToolTipText = h.Payment;
        cells["fiscal"].ToolTipText = h.Fiscal;
        cells["pos"].ToolTipText = h.PosVersion;
        // Laufender Status oder abschließende Fehler des Hosts.
        if (rowProgress is int percent) info = $"{percent} % · {info}";
        info = DisplayText.WithAttempt(info, attempt);
        cells["information"].Tag = rowProgress;
        cells["information"].Value = info;
        cells["information"].ToolTipText = info;
        cells["result"].Value = h.Result == "Bereits aktuell / übersprungen" ? "Aktuell" : h.Result;
        cells["result"].ToolTipText = h.Result;
        PaintProgramUpdates(h);
        if (hostActionsMenu.Visible && ReferenceEquals(contextHost, h)) PrepareHostActionsMenu(h);
    }

    private void UpdateSummary()
    {
        HostState[] active = ExecutionHosts().ToArray();
        lblSelection.Text = $"{active.Count(h => h.IsSelected)} von {active.Length} ausgewählt";
        lblSummary.Text = $"Hosts: {active.Length}    |    Verbunden: {active.Count(h => h.Connection is "Verbunden" or "Lokal")}    |    " +
            $"Aktualisiert: {active.Count(h => h.Result == "Erfolgreich")}    |    " +
            $"Bereits aktuell: {active.Count(h => h.Result == "Bereits aktuell / übersprungen")}    |    " +
            $"Befehle OK: {active.Count(h => h.CommandSucceeded)}    |    " +
            $"Fehler: {active.Count(h => h.Result == "Fehler")}";
    }

    private void ResetProgress(int count)
    {
        completed = 0; total = Math.Max(count, 1);
        progress.Minimum = 0; progress.Maximum = total; progress.Value = 0;
    }
    private void CountCompleted()
    {
        int now = Interlocked.Increment(ref completed);
        Ui(() => { progress.Value = Math.Min(now, progress.Maximum); });
    }
    private void Ui(Action action)
    {
        if (IsDisposed || !IsHandleCreated) return;
        try { BeginInvoke(action); } catch (InvalidOperationException) { /* form is closing */ }
    }

    private async Task CheckAppReleaseAsync()
    {
        if (checkingRelease || selfUpdating || connectionClosing) return;
        checkingRelease = true;
        try
        {
            var release = await new AppReleaseClient(releaseHttp).CheckAsync(AppReleaseClient.CurrentVersion, appLifetime.Token);
            if (connectionClosing || IsDisposed || selfUpdating) return;
            availableRelease = release;
            updateNotice.Visible = release is not null;
            if (release is not null)
                updateToolTip.SetToolTip(updateNotice, $"Version {AppReleaseClient.DisplayVersion(release.Version)} verfügbar. Zum Aktualisieren anklicken.");
            UpdateButtons();
        }
        catch (OperationCanceledException) { /* closing or request timeout; no startup dialog */ }
        catch (Exception ex) { if (!connectionClosing) Log("SYSTEM", "GitHub-Versionsprüfung nicht möglich: " + ex.Message); }
        finally { checkingRelease = false; }
    }

    private bool CanUpdateApplication => !selfUpdating && !connectionClosing && !preparingDatabaseUpload && !restartingAsAdministrator &&
        (!busy || hostScanCancellation is not null && ReferenceEquals(hostScanCancellation, cancellation)) &&
        (!loadingPackages || startupPackageSearch);

    private async Task StopDiscoveryForSelfUpdateAsync(CancellationToken ct)
    {
        connectionTimer.Stop();
        InvalidateConnectionChecks();
        hostScanCancellation?.Cancel();
        if (startupPackageSearch) packageCancellation?.Cancel();
        await Task.WhenAll(applicationStartupTask, hostScanTask).WaitAsync(ct);
    }

    private async Task UpdateApplicationAsync()
    {
        if (!CanUpdateApplication || availableRelease is not { } release) return;
        bool confirmed = confirmApplicationUpdate?.Invoke(release) ?? AppMessageBox.Show(this,
            $"NovaTouch Updater {AppReleaseClient.DisplayVersion(release.Version)} ist verfügbar.\n" +
            $"Aktuelle Version: {AppReleaseClient.DisplayVersion(AppReleaseClient.CurrentVersion)}\n\n" +
            "Soll die neue Version von NovaTouchUpdater heruntergeladen und installiert werden?",
            "Neue Version verfügbar", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.Yes;
        if (!confirmed || !CanUpdateApplication) return;
        if (!FlushConfigChanges())
        {
            AppMessageBox.Show(this, "Die Einstellungen konnten vor dem Programmwechsel nicht gespeichert werden. Bitte die Konfigurationsdatei prüfen.",
                "Konfiguration nicht gespeichert", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        selfUpdating = true;
        using var updateCancellation = CancellationTokenSource.CreateLinkedTokenSource(appLifetime.Token);
        selfUpdateCancellation = updateCancellation;
        UpdateButtons();
        try
        {
            updateNotice.Text = busy || loadingPackages ? "Prüfung wird beendet …" : "Download wird vorbereitet …";
            await StopDiscoveryForSelfUpdateAsync(updateCancellation.Token);
            updateCancellation.Token.ThrowIfCancellationRequested();
            using var update = new AppSelfUpdate();
            var downloadProgress = new Progress<int>(percent =>
            {
                if (!IsDisposed && selfUpdating) updateNotice.Text = $"Download: {percent} %";
            });
            await new AppReleaseClient(releaseHttp).DownloadAsync(release, update.DownloadPath, downloadProgress, updateCancellation.Token);
            updateNotice.Text = "Neustart wird vorbereitet …";
            await update.StartHelperAsync(release, updateCancellation.Token);
            updateCancellation.Token.ThrowIfCancellationRequested();
            Log("SYSTEM", $"Updater-Version {AppReleaseClient.DisplayVersion(release.Version)} geprüft; EXE-Austausch nach Programmende.");
            selfUpdating = false;
            Close();
            if (IsDisposed) update.HandOff();
            else throw new InvalidOperationException("Das Fenster konnte nicht geschlossen werden. Die bisherige EXE bleibt erhalten.");
        }
        catch (OperationCanceledException) { Log("SYSTEM", "Aktualisierung des Updaters abgebrochen; bisherige EXE unverändert."); }
        catch (Exception ex)
        {
            Log("SYSTEM", "Aktualisierung des Updaters fehlgeschlagen: " + ex.Message);
            if (!IsDisposed) AppMessageBox.Show(this, ex.Message, "Aktualisierung nicht möglich", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            selfUpdateCancellation = null;
            selfUpdating = false;
            if (!IsDisposed)
            {
                updateNotice.Text = "Neue Version verfügbar";
                connectionTimer.Start();
                _ = RefreshConnectionsAsync();
                UpdateButtons();
            }
        }
    }

    private void RestartAsAdministrator()
    {
        if (busy || selfUpdating || loadingPackages || preparingDatabaseUpload || restartingAsAdministrator || isProcessElevated()) return;
        if (!FlushConfigChanges())
        {
            AppMessageBox.Show(this, "Die Einstellungen konnten vor dem Neustart nicht gespeichert werden. Bitte die Konfigurationsdatei prüfen.",
                "Konfiguration nicht gespeichert", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        restartingAsAdministrator = true;
        UpdateButtons();
        try
        {
            if (restartAsAdministrator()) Close();
        }
        catch (Exception ex)
        {
            AppMessageBox.Show(this, "Der Updater konnte nicht als Administrator gestartet werden.\n\n" + ex.Message,
                "Administratorstart", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            restartingAsAdministrator = false;
            if (!IsDisposed) UpdateButtons();
        }
    }

    private void UpdateButtons()
    {
        UpdatePackageLoadingSpinner();
        bool idle = !busy && !selfUpdating && !loadingPackages && !preparingDatabaseUpload && !restartingAsAdministrator;
        HostState[] selected = SelectedHosts();
        btnAdministrator.Visible = !isProcessElevated();
        btnAdministrator.Enabled = idle;
        updateNotice.Enabled = CanUpdateApplication;
        btnImport.Enabled = btnEditHosts.Enabled = idle && Mode != UpdateExecutionMode.Local;
        hostSelectionBar.Visible = Mode != UpdateExecutionMode.Local;

        btnSelectAll.Enabled = btnClearSelection.Enabled = idle && hosts.Count > 0;
        lblSelection.Text = $"{selected.Length} von {ExecutionHosts().Count()} ausgewählt";
        if (table.Columns.Contains("include")) table.Columns["include"].ReadOnly = !idle;
        foreach (HostState local in hosts.Where(h => h.IsLocal && h.Row is not null))
            local.Row!.Cells["include"].ReadOnly = !idle || LocalFallback;
        btnWinRm.Visible = Mode != UpdateExecutionMode.Local;
        btnWinRm.Enabled = idle;
        btnDatabaseCheck.Visible = betaFeatures?.Enabled == true && selected.Length > 0;
        btnDatabaseCheck.Enabled = idle && selected.Length > 0;
        btnIrisTerminal.Enabled = idle && selected.Length > 0;
        btnPaymentConfig.Enabled = idle && selected.Any(CanConfigurePayment);
        btnUpdate.Enabled = idle && UpdateTargets(false).Length > 0;
        btnServicePacks.Enabled = idle && selected.Length > 0;
        btnCompileSoftware.Enabled = idle && selected.Length > 0;
        betaFeatures?.ApplyVisibility();
        btnTransfer.Visible = Mode != UpdateExecutionMode.Local;
        btnTransfer.Enabled = idle && selected.Any(h => !h.IsLocal);
        btnSendCommand.Enabled = idle && selected.Any(h => !h.IsLocal);
        btnRetry.Visible = betaFeatures?.Enabled == true && !busy && ExecutionHosts().Any(h => h.CanRetryUpdate);
        btnRetry.Enabled = idle && selected.Any(h => h.CanRetryUpdate);
        btnExport.Visible = hasCompletedUpdate;
        btnExport.Enabled = idle && hosts.Count > 0;
        btnCancel.Enabled = busy || selfUpdating || loadingPackages || preparingDatabaseUpload;
        nScan.Enabled = idle; nUpdate.Enabled = idle; chkSsl.Enabled = idle; chkForceUpdate.Enabled = idle;
        chkScanOnStartup.Enabled = idle;
        themeMode.Enabled = idle;
        nHttpsPort.Enabled = idle && chkSsl.Checked;
        txtRemotePath.Enabled = idle; chkSkipZipTransfer.Enabled = idle;
        chkSkipLocalPackageCopy.Enabled = idle;
        chkSkipRemotePackageCopy.Enabled = idle;
        chkIrisTls.Enabled = idle;
        chkCompileAfterInstallation.Enabled = idle;
        useBuild.Enabled = idle;
        chkUploadToZzzSoftware.Enabled = idle;
        chkRestartPosAfterUpdate.Enabled = idle;
        txtUser.Enabled = txtPassword.Enabled = idle; statusFilter.Enabled = idle;
        executionMode.Enabled = softwarePath.Enabled = browseSoftware.Enabled = browsePackageFiles.Enabled = readPackages.Enabled = idle;
        useFolderPackages.Visible = individualPackageSelection && folderPackages.Length > 0;
        useFolderPackages.Enabled = idle && individualPackageSelection && folderPackages.Length > 0;

        foreach (Button remove in selectedPackagesTable.Controls.OfType<Button>()) remove.Enabled = idle;
        foreach (Button remove in additionalFilesTable.Controls.OfType<Button>()) remove.Enabled = idle;
        foreach (var drop in shellPackageDrops) drop.Enabled = idle && !connectionClosing;
        UpdateTableRefresh(idle);
    }

    private void Log(string host, string msg)
    {
        string line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{host}] {DisplayText.Clean(msg)}";
        lock (logLock)
        {
            try { File.AppendAllText(logFile, line + Environment.NewLine, Encoding.UTF8); }
            catch { /* logging problems must not break an update */ }
            var h = hosts.FirstOrDefault(x => x.Host.Equals(host, StringComparison.OrdinalIgnoreCase));
            if (h is not null) h.Log.Add(line);
        }
    }

    private void ShowHostLog(HostState host)
    {
        using var window = new HostLogDialog(host.DisplayName, offset =>
        {
            lock (logLock) return host.Log.Skip(offset).ToArray();
        });
        window.ShowDialog(this);
    }

    private void ExportHtml()
    {
        try
        {
            // Bericht nur für die Browser-Vorschau temporär ablegen.
            // Dauerhaft speichern lässt er sich über „HTML speichern“ im Bericht
            // oder über Strg+S im Browser. Kein Speicherdialog vor der Vorschau.
            string previewDir = Path.Combine(Path.GetTempPath(), "NovaTouchUpdater", "Reports");
            Directory.CreateDirectory(previewDir);
            string filename = "NovaTouchUpdate-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") +
                "-" + Guid.NewGuid().ToString("N")[..8] + ".html";
            string previewFile = Path.Combine(previewDir, filename);
            string report = HtmlReport.Create(ExecutionHosts().ToArray(), paymentVersion, fiscalVersion, DateTime.Now, lastUpdateForce, serverSuiteVersion,
                msiPackages.Values.ToDictionary(p => p.ProductName, p => p.ProductVersion), executionMode.Text,
                additionalFiles.Select(path => Path.GetFileName(path)).ToArray());
            File.WriteAllText(previewFile, report, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            Process.Start(new ProcessStartInfo(previewFile) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppMessageBox.Show(this, "HTML-Bericht konnte nicht erstellt oder geöffnet werden:\n" + ex.Message,
                "Berichtsfehler", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }
}
