namespace NovaTouchUpdater;

internal sealed class IrisTerminalForm : Form
{
    internal const string Title = "IRIS Terminal Befehl";
    private sealed record Target(HostState Server, string Instance, string Namespace);
    private readonly Dictionary<Target, IWorkerRunner> sessions = [];
    private readonly HashSet<Target> transactions = [];
    private readonly HostState[] hosts;
    private readonly IWorkerRunner runner;
    private readonly Func<HostState, WorkerRequest> requestFor;
    private readonly int parallelism;
    private readonly List<string> history;
    private int historyIndex = -1;
    private string draft = "";
    private readonly DataGridView grid = new() { Name = "irisTargets", Dock = DockStyle.Fill, MinimumSize = new(0, 160),
        AllowUserToAddRows = false, AllowUserToDeleteRows = false, RowHeadersVisible = false, MultiSelect = false,
        SelectionMode = DataGridViewSelectionMode.FullRowSelect, AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill };
    private readonly TextBox command = new() { Name = "objectScript", Multiline = true, AcceptsReturn = true, Dock = DockStyle.Fill,
        ScrollBars = ScrollBars.Both, WordWrap = false, MaxLength = 0, MinimumSize = new(0, 80) };
    private readonly TextBox details = new() { Name = "irisOutput", Multiline = true, ReadOnly = true, Dock = DockStyle.Fill,
        ScrollBars = ScrollBars.Both, WordWrap = false, MinimumSize = new(0, 110) };
    private readonly Label status = new() { AutoSize = true, Anchor = AnchorStyles.Left };
    private readonly Label outputTitle = new() { AutoSize = true, Text = "Ausgabe" };
    private readonly AppButton refresh = ActionButton("Ziele neu laden");
    private readonly AppButton all = ActionButton("Alle auswählen");
    private readonly AppButton none = ActionButton("Auswahl aufheben");
    private readonly AppButton stop = ActionButton("Abbrechen", ButtonRole.Danger);
    private CancellationTokenSource? active;
    private bool selecting;

    private static AppButton ActionButton(string text, ButtonRole role = default) =>
        new() { Text = text, AutoSize = true, Padding = new Padding(12, 6, 12, 6), Role = role };

    internal IrisTerminalForm(HostState[] hosts, IWorkerRunner runner, int parallelism, Func<HostState, WorkerRequest> requestFor, List<string> history)
    {
        this.hosts = hosts;
        this.runner = runner;
        this.requestFor = requestFor;
        this.history = history;
        this.parallelism = Math.Max(1, parallelism);
        SuspendLayout();
        Text = Title;
        Font = UiTheme.BodyFont();
        ClientSize = new(1060, 760);
        MinimumSize = new(740, 560);
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = MinimizeBox = false;
        var layout = new TableLayoutPanel { ColumnCount = 1, RowCount = 7, Padding = new Padding(16) };
        layout.ColumnStyles.Add(new(SizeType.Percent, 100));
        foreach (int weight in new[] { 0, 45, 0, 25, 0, 30, 0 })
            layout.RowStyles.Add(weight == 0 ? new RowStyle(SizeType.AutoSize) : new RowStyle(SizeType.Percent, weight));
        var selection = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true };
        selection.Controls.AddRange([all, none, refresh, status]);
        layout.Controls.Add(selection, 0, 0);
        grid.Columns.Add(new DataGridViewCheckBoxColumn { Name = "selected", HeaderText = "", Width = 38,
            AutoSizeMode = DataGridViewAutoSizeColumnMode.None });
        foreach (var (name, title, weight) in new[] { ("server","Server",18), ("instance","Instanz",16),
            ("namespace","Namespace",18), ("transaction","$TLEVEL",12), ("state","Status",15), ("result","Rückgabe",33) })
            grid.Columns.Add(new DataGridViewTextBoxColumn { Name = name, HeaderText = title, FillWeight = weight,
                ReadOnly = true, SortMode = DataGridViewColumnSortMode.NotSortable });
        layout.Controls.Add(grid, 0, 1);
        layout.Controls.Add(new Label { AutoSize = true, Text = "ObjectScript · Enter ausführen · Umschalt+Enter neue Zeile · ↑ / ↓ Verlauf" }, 0, 2);
        command.Font = new Font("Consolas", 10.5F);
        details.Font = command.Font;
        layout.Controls.Add(command, 0, 3);
        layout.Controls.Add(outputTitle, 0, 4);
        layout.Controls.Add(details, 0, 5);
        var footer = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft };
        var close = ActionButton("Schließen");
        close.DialogResult = DialogResult.Cancel;
        footer.Controls.AddRange([close, stop]);
        layout.Controls.Add(footer, 0, 6);
        Controls.Add(WindowLayout.CreateScrollArea(layout, grid, command, details));
        CancelButton = close;
        grid.CurrentCellDirtyStateChanged += (_, _) => { if (grid.IsCurrentCellDirty) grid.CommitEdit(DataGridViewDataErrorContexts.Commit); };
        grid.CellBeginEdit += (_, e) => e.Cancel = active is not null || grid.Rows[e.RowIndex].Tag is not Target;
        grid.CellValueChanged += (_, e) => { if (!selecting && e.ColumnIndex == 0) UpdateActions(); };
        grid.ShowCellToolTips = false;
        grid.SelectionChanged += (_, _) => ShowOutput();
        command.TextChanged += (_, _) => historyIndex = -1;
        command.KeyDown += BrowseHistory;
        all.Click += (_, _) => SelectTargets(true);
        none.Click += (_, _) => SelectTargets(false);
        refresh.Click += async (_, _) => { if (ConfirmCloseSessions()) await LoadTargetsAsync(); };
        stop.Click += (_, _) =>
        {
            if (!ConfirmCloseSessions()) return;
            CloseSessions();
            foreach (var row in Targets)
            {
                row.Cells["transaction"].Value = "";
                if (row.Cells["state"].Value is "Erfolgreich" or "Fehler")
                    row.Cells["state"].Value = "Sitzung beendet";
            }
            SelectTargets(false);
            stop.Enabled = false;
            status.Text = "Abgebrochen · Für eine neue Sitzung Ziel anhaken.";
            command.Focus();
        };
        FormClosing += (_, e) =>
        {
            if (e.CloseReason is CloseReason.UserClosing or CloseReason.None && !ConfirmCloseSessions()) { e.Cancel = true; return; }
            CloseSessions();
        };
        Disposed += (_, _) => CloseSessions();
        Shown += async (_, _) =>
        {
            command.Focus();
            await LoadTargetsAsync();
        };
        UpdateActions();
        WindowLayout.CompleteInitialization(this);
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        // Consume Enter before the multiline editor or a dialog button handles it.
        if (keyData != Keys.Enter || !command.IsHandleCreated || msg.HWnd != command.Handle)
            return base.ProcessCmdKey(ref msg, keyData);

        SubmitCommand();
        return true;
    }

    private async void SubmitCommand() => await ExecuteAsync();

    private bool ConfirmCloseSessions() => transactions.Count == 0 ||
        AppMessageBox.Show(this, $"Auf {transactions.Count} Ziel(en) sind Transaktionen offen. Sitzungen beenden und offene Transaktionen zurückrollen?",
            Title, MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes;

    private void CloseSessions()
    {
        active?.Cancel();
        foreach (var session in sessions.Values) session.Dispose();
        sessions.Clear();
        transactions.Clear();
    }

    private void BrowseHistory(object? sender, KeyEventArgs e)
    {
        if (command.ReadOnly || history.Count == 0 || e.Modifiers != Keys.None || e.KeyCode is not (Keys.Up or Keys.Down)) return;
        if (historyIndex == -1)
        {
            // Keep normal cursor movement inside a multiline draft.
            if (e.KeyCode == Keys.Down || (command.GetLineFromCharIndex(command.SelectionStart) > 0 && command.Text != history[0])) return;
            draft = command.Text;
        }
        e.SuppressKeyPress = true;
        int next = Math.Min(history.Count - 1, historyIndex + (e.KeyCode == Keys.Up ? 1 : -1));
        command.Text = next == -1 ? draft : history[next];
        historyIndex = next;
        command.Select(command.TextLength, 0);
        command.ScrollToCaret();
    }

    private IEnumerable<DataGridViewRow> Targets => grid.Rows.Cast<DataGridViewRow>().Where(row => row.Tag is Target);
    private DataGridViewRow[] Selected() => Targets.Where(row => row.Cells[0].Value is true).ToArray();

    private void SelectTargets(bool check)
    {
        selecting = true;
        foreach (var row in Targets) row.Cells[0].Value = check;
        selecting = false;
        UpdateActions();
    }

    private void UpdateActions()
    {
        bool idle = active is null;
        refresh.Enabled = idle;
        stop.Enabled = !idle || sessions.Count > 0;
        all.Enabled = none.Enabled = idle && Targets.Any();
        int count = Selected().Length;
        if (idle) status.Text = $"{count} von {Targets.Count()} Zielen ausgewählt";
    }

    private void ShowOutput()
    {
        if (grid.SelectedRows.Count == 0)
        {
            outputTitle.Text = "Ausgabe";
            details.Clear();
            return;
        }
        var row = grid.SelectedRows[0];
        outputTitle.Text = "Ausgabe · " + string.Join(" / ", row.Cells.Cast<DataGridViewCell>().Skip(1).Take(3)
            .Select(cell => cell.Value?.ToString()).Where(value => !string.IsNullOrEmpty(value)));
        details.Text = row.Cells["result"].Tag as string ?? "";
        details.Select(details.TextLength, 0);
        details.ScrollToCaret();
    }

    private void SetResult(DataGridViewRow row, string state, string output, bool failed = false)
    {
        row.Cells["state"].Value = state;
        row.Cells["state"].Style.ForeColor = failed ? UiTheme.Danger : grid.DefaultCellStyle.ForeColor;
        var cell = row.Cells["result"];
        if (output.Length > 0) cell.Tag = (cell.Tag as string ?? "") + output;
        cell.Value = (output.Length > 160 ? output[..160] + "…" : output).ReplaceLineEndings(" ");
        if (row.Selected) ShowOutput();
    }

    private async Task<WorkerResult> SendAsync(HostState host, Target? target, CancellationToken ct, string code = "")
    {
        var request = requestFor(host);
        request.Action = target is null ? "database-inventory" : "iris-terminal";
        if (target is not null)
        {
            request.IrisInstance = target.Instance;
            request.IrisNamespace = target.Namespace;
            request.ObjectScript = code;
        }
        try
        {
            if (target is null) return await runner.RunAsync(request, _ => { }, ct);
            if (!sessions.TryGetValue(target, out var session))
                sessions.Add(target, session = runner.CreateIrisSession());
            return await session.RunAsync(request, _ => { }, ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return new() { Error = ex.Message }; }
    }

    internal async Task LoadTargetsAsync()
    {
        if (active is not null) return;
        CloseSessions();
        using var source = active = new CancellationTokenSource();
        grid.Rows.Clear();
        ShowOutput();
        UpdateActions();
        status.Text = "IRIS-Instanzen werden eingelesen …";
        using var slots = new SemaphoreSlim(parallelism);
        try
        {
            var results = await Task.WhenAll(hosts.Select(async host =>
            {
                await slots.WaitAsync(source.Token);
                try { return (host, result: await SendAsync(host, null, source.Token)); }
                finally { slots.Release(); }
            }));
            if (IsDisposed || source.IsCancellationRequested) return;
            foreach (var (host, result) in results)
            {
                void Add(string instance, string ns, string error)
                {
                    var row = grid.Rows[grid.Rows.Add(false, host.DisplayName, instance, ns, "", "Bereit", "")];
                    if (ns.Length > 0) row.Tag = new Target(host, instance, ns);
                    else { row.Cells[0].ReadOnly = true; SetResult(row, "Hinweis", error, true); }
                }
                if (!result.Success || result.IrisInstances.Length == 0)
                    Add("", "", result.Success ? "Keine IRIS-Instanzen gefunden." : Failure(result));
                else foreach (var instance in result.IrisInstances)
                {
                    var names = instance.Namespaces.Where(ns => !string.IsNullOrWhiteSpace(ns) && !ns.Contains('%'))
                        .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                    if (instance.Error.Length > 0 || names.Length == 0)
                        Add(instance.Name, "", instance.Error.Length > 0 ? instance.Error : "Keine Namespaces gefunden.");
                    else foreach (string ns in names)
                        Add(instance.Name, ns, "");
                }
            }
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested) { }
        finally
        {
            active = null;
            if (!IsDisposed) UpdateActions();
        }
    }

    private static string Failure(WorkerResult result) => string.IsNullOrWhiteSpace(result.Error) ? result.Message : result.Error;

    internal async Task ExecuteAsync()
    {
        if (active is not null || string.IsNullOrWhiteSpace(command.Text)) return;
        var rows = Selected();
        if (rows.Length == 0)
        {
            status.Text = "Bitte zuerst ein Ziel anhaken.";
            return;
        }
        string code = command.Text;
        if (history.Count == 0 || history[0] != code)
        {
            history.Insert(0, code);
            if (history.Count > 50) history.RemoveAt(50);
        }
        historyIndex = -1;
        draft = "";
        command.ReadOnly = true;
        command.Clear();
        using var source = active = new CancellationTokenSource();
        using var slots = new SemaphoreSlim(parallelism);
        UpdateActions();
        int finished = 0, failed = 0;
        status.Text = $"0 von {rows.Length} abgeschlossen";
        if (!rows.Any(row => row.Selected))
        {
            grid.CurrentCell = rows[0].Cells["server"];
            rows[0].Selected = true;
        }
        foreach (var row in rows)
        {
            var target = (Target)row.Tag!;
            var cell = row.Cells["result"];
            // Bound scrollback per session, always keeping the latest response in full.
            string previous = sessions.ContainsKey(target) && cell.Tag is string { Length: <= 65536 } text
                ? text.TrimEnd('\r', '\n') + Environment.NewLine : "";
            cell.Tag = $"{previous}{target.Namespace}>{code}{Environment.NewLine}";
            SetResult(row, "Wartet", "");
        }
        try
        {
            await Task.WhenAll(rows.Select(async row =>
            {
                bool started = false;
                try
                {
                    await slots.WaitAsync(source.Token);
                    started = true;
                    var target = (Target)row.Tag!;
                    SetResult(row, "Läuft", "");
                    var result = await SendAsync(target.Server, target, source.Token, code);
                    source.Token.ThrowIfCancellationRequested();
                    if (IsDisposed) return;
                    if (result.TransactionLevel is > 0) transactions.Add(target);
                    else transactions.Remove(target);
                    row.Cells["transaction"].Value = result.TransactionLevel?.ToString() ?? "?";
                    row.Cells["transaction"].Style.ForeColor = result.TransactionLevel is > 0 ? UiTheme.Accent : grid.DefaultCellStyle.ForeColor;
                    if (!result.Success) failed++;
                    string output = result.TerminalOutput;
                    if (result.Success && string.IsNullOrWhiteSpace(output)) output = "OK";
                    if (!result.Success) output += (output.Length == 0 ? "" : Environment.NewLine) + Failure(result);
                    if (result.TransactionLevel is null) output += Environment.NewLine + "Sitzung beendet. Ausführungsstand prüfen und Ziele neu laden.";
                    SetResult(row, result.Success ? "Erfolgreich" : "Fehler", output, !result.Success);
                    status.Text = $"{++finished} von {rows.Length} abgeschlossen";
                }
                catch (OperationCanceledException) when (source.IsCancellationRequested)
                {
                    if (!IsDisposed)
                    {
                        if (started)
                        {
                            transactions.Remove((Target)row.Tag!);
                            row.Cells["transaction"].Value = "?";
                        }
                        SetResult(row, "Abgebrochen", started ? "Sitzung beendet. Ausführungsstand prüfen." : "Nicht gestartet.");
                    }
                }
                finally { if (started) slots.Release(); }
            }));
        }
        finally
        {
            active = null;
            if (!IsDisposed)
            {
                command.ReadOnly = false;
                UpdateActions();
                ActiveControl = command;
                command.Focus();
                status.Text = source.IsCancellationRequested ? "Abgebrochen · Ausführungsstand auf den Servern prüfen." :
                    $"{finished - failed} erfolgreich · {failed} Fehler";
            }
        }
    }
}
