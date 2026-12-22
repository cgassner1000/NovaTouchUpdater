using System.Text.Json;

namespace NovaTouchUpdater;

internal sealed class PaymentConfigDialog : Form
{
    private sealed record Target(HostState Host, string Service)
    {
        public override string ToString() => $"{Host.DisplayName}  /  {Service}";
    }

    private sealed record Plan(Target Target, PaymentDocument Original, PaymentDocument.Change? Change, string ProviderHash);
    private readonly TreeView services = new() { Name = "paymentServices", Dock = DockStyle.Fill,
        CheckBoxes = true, HideSelection = false, ShowLines = true, ItemHeight = 26, Indent = 18 };
    private readonly List<TreeNode> leaves = [];
    private readonly Dictionary<Target, string?> terminalTypes = [];
    private readonly ComboBox files = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 292 };
    private readonly TextBox editor = new() { Name = "paymentJson", Dock = DockStyle.Fill, Multiline = true,
        AcceptsReturn = true, AcceptsTab = true, WordWrap = false, ScrollBars = ScrollBars.Both, MaxLength = 0,
        Font = new Font("Consolas", 11F) };
    private readonly Label heading = new() { AutoSize = true, Padding = new(0, 6, 0, 6) };
    private readonly Label status = new() { AutoSize = true, Padding = new(0, 6, 0, 6) };
    private readonly TextBox errors = new() { Name = "paymentErrors", Visible = false, Multiline = true,
        ReadOnly = true, Dock = DockStyle.Top, Height = 84, ScrollBars = ScrollBars.Vertical };
    private readonly Button all = Action("Gleicher Typ");
    private readonly Button none = Action("Keine");
    private readonly Button compare = Action("Unterschiede");
    private readonly ComboBox fill = new() { Name = "fillMissing", DropDownStyle = ComboBoxStyle.DropDownList,
        Dock = DockStyle.Top, Visible = false, DropDownWidth = 720 };
    private PaymentDocument.MissingValue? FillChoice => fill.SelectedItem as PaymentDocument.MissingValue;
    private readonly List<string> differences = [];
    private PaymentDocument[] providers = [];
    private readonly Button reload = Action("Neu laden");
    private readonly Button save = Action("Speichern", ButtonRole.Primary);
    private readonly Button close = Action("Schließen");
    private readonly IWorkerRunner runner;
    private readonly Func<HostState, WorkerRequest> requestFor;
    private readonly int parallelism;
    private PaymentDocument? original;
    private bool busy, selecting, ready;
    private string baseline = "";
    private bool Dirty => editor.Text != baseline || FillChoice != null;
    private string FileName => (string)files.SelectedItem!;
    private Target[] Selected => leaves.Where(node => node.Checked).Select(node => (Target)node.Tag!).ToArray();

    private static Button Action(string text, ButtonRole role = default) =>
        new AppButton { Text = text, AutoSize = true, Padding = new(10, 5, 10, 5), Role = role };
    private static FlowLayoutPanel Bar(params Control[] controls)
    {
        var bar = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true };
        bar.Controls.AddRange(controls);
        return bar;
    }

    internal PaymentConfigDialog(HostState[] hosts, IWorkerRunner runner, Func<HostState, WorkerRequest> requestFor, int parallelism)
    {
        this.runner = runner;
        this.requestFor = requestFor;
        this.parallelism = Math.Max(1, parallelism);
        SuspendLayout();
        Text = "Nt.Payment konfigurieren · " + (hosts.Length == 1 ? hosts[0].DisplayName : $"{hosts.Length} Clients");
        Font = UiTheme.BodyFont();
        ClientSize = new(1030, 660);
        MinimumSize = new(820, 480);
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = false;
        files.Items.AddRange([PaymentDocument.ProviderFile, PaymentDocument.ServiceFile]);
        files.SelectedIndex = 0;
        var layout = new TableLayoutPanel { ColumnCount = 2, RowCount = 6, Dock = DockStyle.Fill, Padding = new(16) };
        layout.ColumnStyles.Add(new(SizeType.Percent, 32));
        layout.ColumnStyles.Add(new(SizeType.Percent, 68));
        foreach (var size in new[] { SizeType.AutoSize, SizeType.AutoSize, SizeType.AutoSize, SizeType.Percent, SizeType.AutoSize, SizeType.AutoSize })
            layout.RowStyles.Add(new(size, 100));
        layout.Controls.Add(Bar(all, none), 0, 0);
        layout.Controls.Add(Bar(files, reload, compare), 1, 0);
        layout.Controls.Add(new Label { AutoSize = true, Text = "Host / Terminaltyp / Dienst", Padding = new(0, 6, 0, 6) }, 0, 1);
        layout.Controls.Add(heading, 1, 1);
        layout.Controls.Add(services, 0, 2);
        layout.SetRowSpan(services, 2);
        layout.Controls.Add(fill, 1, 2);
        layout.Controls.Add(editor, 1, 3);
        layout.Controls.Add(Bar(save, close), 0, 4);
        layout.Controls.Add(status, 1, 4);
        layout.Controls.Add(errors, 0, 5);
        layout.SetColumnSpan(errors, 2);
        Controls.Add(layout);
        close.Click += (_, _) => Close();
        CancelButton = close;
        FormClosing += (_, e) => e.Cancel = busy || !Discard();
        Shown += async (_, _) => await DiscoverAsync(hosts);
        files.SelectionChangeCommitted += async (_, _) => await LoadEditorAsync();
        reload.Click += async (_, _) =>
        {
            if (!Discard()) return;
            await DiscoverAsync(hosts);
        };
        all.Click += async (_, _) => await SelectAsync(true);
        none.Click += async (_, _) => await SelectAsync(false);
        compare.Click += (_, _) => Report("pepper · Unterschiede je Dienst", differences);
        fill.SelectedIndexChanged += (_, _) =>
        {
            if (busy) return;
            status.Text = FillChoice is { } choice
                ? $"Strg+S ergänzt {choice.MissingCount} von {providers.Length} Diensten · Vorhandene Werte bleiben erhalten."
                : "Nur geänderte Felder werden übernommen · Strg+S zum Speichern";
            UpdateButtons();
        };
        services.AfterCheck += async (_, e) =>
        {
            if (selecting || e.Node == null) return;
            selecting = true;
            foreach (var leaf in leaves)
                if (leaf.Parent == e.Node || leaf.Parent?.Parent == e.Node) leaf.Checked = e.Node.Checked;
            SyncParents();
            selecting = false;
            await LoadEditorAsync();
        };
        editor.TextChanged += (_, _) => UpdateButtons();
        save.Click += async (_, _) => await SaveAsync();
        UpdateButtons();
        WindowLayout.CompleteInitialization(this);
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData != (Keys.Control | Keys.S)) return base.ProcessCmdKey(ref msg, keyData);
        if (save.Enabled) save.PerformClick();
        return true;
    }

    private bool Discard() => !Dirty || AppMessageBox.Show(this, "Ungespeicherte Änderungen verwerfen?", Text,
        MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes;

    private void UpdateButtons()
    {
        services.Enabled = files.Enabled = none.Enabled = !busy && !Dirty && leaves.Count > 0;
        all.Enabled = services.Enabled && CommonType() != null;
        reload.Enabled = close.Enabled = !busy;
        editor.ReadOnly = busy || !ready || FillChoice != null;
        fill.Enabled = !busy && ready && editor.Text == baseline;
        save.Enabled = !busy && ready && Dirty;
        compare.Enabled = !busy && differences.Count > 0;
    }

    private async Task<WorkerResult> Request(HostState host, string action, string service = "", Plan? plan = null, string? file = null)
    {
        if (!MainForm.CanConfigurePayment(host))
            throw new InvalidOperationException("Host nicht verbunden oder kein Payment-Dienst in der Übersicht.");
        var request = requestFor(host);
        request.Action = action;
        request.PaymentService = service;
        request.PaymentFile = file ?? FileName;
        request.PaymentHash = plan?.Original.Hash ?? "";
        request.PaymentProviderHash = plan?.ProviderHash ?? "";
        request.PaymentContent = plan?.Change?.Content;
        var result = await runner.RunAsync(request, _ => { }, CancellationToken.None);
        if (!result.Success && !(action == "payment-save" && result.Changed))
            throw new IOException(string.IsNullOrEmpty(result.Error) ? result.Message : result.Error);
        return result;
    }

    private async Task<TResult[]> RunLimited<T, TResult>(T[] items, Func<T, Task<TResult>> run)
    {
        using var slots = new SemaphoreSlim(parallelism);
        return await Task.WhenAll(items.Select(async item =>
        {
            await slots.WaitAsync();
            try { return await run(item); }
            finally { slots.Release(); }
        }));
    }

    private async Task DiscoverAsync(HostState[] hosts)
    {
        busy = true;
        UpdateButtons();
        status.Text = "Payment-Dienste werden ermittelt …";
        var errors = new List<string>();
        var previous = Selected.ToHashSet();
        bool initial = leaves.Count == 0;
        var groups = await RunLimited(hosts.Where(MainForm.CanConfigurePayment).ToArray(), async host =>
        {
            try
            {
                var inventory = await Request(host, "payment-list");
                if (inventory.PaymentServices.Length == 0) errors.Add($"{host.DisplayName} · Keine Payment-Dienste gefunden.");
                return inventory.PaymentServices.Select(name => (Target: new Target(host, name),
                    Type: inventory.PaymentTypes.GetValueOrDefault(name))).ToArray();
            }
            catch (Exception ex) { errors.Add($"{host.DisplayName} · {ex.Message}"); return Array.Empty<(Target Target, string? Type)>(); }
        });
        terminalTypes.Clear();
        foreach (var (target, type) in groups.SelectMany(group => group)) terminalTypes[target] = type;
        BuildTree(previous, initial ? hosts[0] : null);
        if (errors.Count > 0) Report("Dienste ermitteln", errors);
        await LoadEditorAsync();
    }

    private void BuildTree(HashSet<Target> selected, HostState? initialHost = null)
    {
        selecting = true;
        services.BeginUpdate();
        services.Nodes.Clear();
        leaves.Clear();
        foreach (var host in terminalTypes.Keys.GroupBy(t => t.Host).OrderBy(g => g.Key.DisplayName, StringComparer.CurrentCultureIgnoreCase))
        {
            var parent = services.Nodes.Add(host.Key.DisplayName);
            foreach (var type in host.GroupBy(t => terminalTypes[t]).OrderBy(g => g.Key == null)
                .ThenBy(g => int.TryParse(g.Key, out int number) ? number : int.MaxValue).ThenBy(g => g.Key))
            {
                var group = parent.Nodes.Add("Terminaltyp " + (type.Key ?? "unbekannt"));
                foreach (var target in type.OrderBy(t => t.Service, StringComparer.OrdinalIgnoreCase))
                {
                    var node = group.Nodes.Add(target.Service);
                    node.Tag = target;
                    node.Checked = selected.Contains(target) || target.Host == initialHost;
                    if (target.Host == initialHost) initialHost = null;
                    leaves.Add(node);
                }
            }
        }
        SyncParents();
        services.ExpandAll();
        services.EndUpdate();
        leaves.FirstOrDefault(n => n.Checked)?.EnsureVisible();
        selecting = false;
    }

    private void SyncParents()
    {
        foreach (TreeNode host in services.Nodes)
        {
            foreach (TreeNode group in host.Nodes) group.Checked = group.Nodes.Cast<TreeNode>().All(n => n.Checked);
            host.Checked = host.Nodes.Cast<TreeNode>().All(n => n.Checked);
        }
    }

    private string? CommonType()
    {
        var types = Selected.Select(t => terminalTypes[t]).Distinct().Take(2).ToArray();
        return types.Length == 1 ? types[0] : null;
    }

    private async Task SelectAsync(bool check)
    {
        var type = CommonType();
        selecting = true;
        foreach (var leaf in leaves)
            leaf.Checked = check && type != null && terminalTypes[(Target)leaf.Tag!] == type;
        SyncParents();
        selecting = false;
        await LoadEditorAsync();
    }

    private async Task<PaymentDocument> ReadAsync(Target target, string? file = null)
    {
        var result = await Request(target.Host, "payment-read", target.Service, file: file);
        return new PaymentDocument(result.PaymentContent ?? [], file ?? FileName);
    }

    private void SetText(string text)
    {
        baseline = text;
        editor.Text = text;
        editor.ClearUndo();
    }

    private async Task LoadEditorAsync()
    {
        busy = true;
        ready = false;
        original = null;
        fill.Items.Clear();
        fill.Visible = false;
        errors.Visible = false;
        providers = [];
        differences.Clear();
        compare.Text = "Unterschiede";
        SetText("");
        UpdateButtons();
        var targets = Selected;
        string scope = FileName == PaymentDocument.ProviderFile ? "pepper" : "Service";
        heading.Text = targets.Length > 1 ? $"{scope} · Gemeinsame Änderungen für {targets.Length} Dienste" : scope;
        status.Text = "Konfiguration wird geladen …";
        try
        {
            if (targets.Length == 0) { status.Text = "Bitte einen oder mehrere Dienste anhaken."; return; }
            if (targets.Length == 1)
            {
                original = await ReadAsync(targets[0]);
                SetText(original.EditorText());
                status.Text = "Strg+S zum Speichern · Maskierte Werte bleiben unverändert.";
            }
            else
            {
                providers = await RunLimited(targets, async target =>
                {
                    try { return await ReadAsync(target, PaymentDocument.ProviderFile); }
                    catch (Exception ex) { throw new InvalidDataException($"{target} · {Describe(ex)}"); }
                });
                ShowComparison(targets);
                var type = providers[0].TerminalType;
                if (type == null || providers.Any(d => d.TerminalType != type))
                {
                    heading.Text = "Nur Lesen · terminalType fehlt oder ist unterschiedlich";
                    status.Text = "Bitte nur Dienste mit gleichem terminalType anhaken.";
                    return;
                }
                heading.Text = $"{scope} · terminalType {type} · {targets.Length} Dienste";
                status.Text = "Nur geänderte Felder werden übernommen · Strg+S zum Speichern";
            }
            ready = true;
        }
        catch (Exception ex) { status.Text = Describe(ex); }
        finally { busy = false; UpdateButtons(); }
    }

    private void ShowComparison(Target[] targets)
    {
        differences.Clear();
        var choices = new List<PaymentDocument.MissingValue>();
        var text = PaymentDocument.Compare(providers, targets.Select(t => t.ToString()).ToArray(), differences, choices);
        fill.Items.Clear();
        fill.Visible = FileName == PaymentDocument.ProviderFile && choices.Count > 0;
        if (fill.Visible)
        {
            fill.Items.Add("Nur fehlende ergänzen · Parameter und Wert auswählen …");
            fill.Items.AddRange(choices.ToArray());
            fill.SelectedIndex = 0;
        }
        compare.Text = $"Unterschiede ({differences.Count})";
        SetText(FileName == PaymentDocument.ProviderFile ? text : "{\r\n  \r\n}");
    }

    private static string Describe(Exception error) => error switch
    {
        JsonException { LineNumber: long line, BytePositionInLine: long pos } => $"Ungültiges JSON in Zeile {line + 1}, Position {pos + 1}.",
        JsonException or ArgumentException => "Bitte ein gültiges JSON-Objekt ohne doppelte Schlüssel eingeben.",
        _ => error.Message
    };

    private async Task SaveAsync()
    {
        if (!save.Enabled) return;
        errors.Visible = false;
        busy = true;
        UpdateButtons();
        var targets = Selected;
        var fillChoice = FillChoice;
        try
        {
            string text = editor.Text;
            var input = PaymentDocument.ParseEditor(ref text);
            bool repaired = text != editor.Text;
            if (repaired) editor.Text = text;
            if (FileName == PaymentDocument.ProviderFile && input.ContainsKey("pepper"))
                throw new InvalidDataException("Im Abschnitt „pepper“ nur die enthaltenen Felder eingeben.");
            if (targets.Length > 1 && FileName == PaymentDocument.ProviderFile)
                input = PaymentDocument.ModifiedFields(PaymentDocument.Parse(baseline), input);
            status.Text = "Änderungen werden geprüft …";
            var failures = new List<string>();
            var plans = await RunLimited(targets, async target =>
            {
                try
                {
                    var doc = original;
                    string providerHash = "";
                    if (doc == null)
                    {
                        var current = await ReadAsync(target, PaymentDocument.ProviderFile);
                        var loaded = providers[Array.IndexOf(targets, target)];
                        if (current.Hash != loaded.Hash || current.TerminalType == null || current.TerminalType != providers[0].TerminalType)
                            throw new InvalidDataException("Provider-Datei geändert. Bitte neu laden.");
                        doc = FileName == PaymentDocument.ProviderFile ? current : await ReadAsync(target);
                        if (FileName == PaymentDocument.ServiceFile) providerHash = current.Hash;
                    }
                    var change = fillChoice == null ? doc.Prepare(input, targets.Length > 1) : doc.FillMissing(fillChoice);
                    if (targets.Length > 1 && FileName == PaymentDocument.ProviderFile && change != null &&
                        new PaymentDocument(change.Content, FileName).TerminalType == null)
                        throw new InvalidDataException("Ungültiger terminalType.");
                    return new Plan(target, doc, change, providerHash);
                }
                catch (Exception ex) { failures.Add($"{target} · {Describe(ex)}"); return null; }
            });
            if (failures.Count > 0)
            {
                status.Text = "Prüfung fehlgeschlagen · Keine Datei geschrieben.";
                ShowErrors(failures);
                return;
            }
            var changed = plans.OfType<Plan>().Where(p => p.Change != null).ToArray();
            if (changed.Length == 0)
            {
                status.Text = "Keine Änderungen · Kein Neustart erforderlich.";
                SetText(baseline);
                return;
            }
            status.Text = "Dateien werden gesichert und Dienste neu gestartet …";
            var results = await RunLimited(changed, async plan =>
            {
                try
                {
                    var result = await Request(plan.Target.Host, "payment-save", plan.Target.Service, plan);
                    string error = !result.Success
                        ? $"{plan.Target} · Gespeichert · Neustart fehlgeschlagen · {result.Error}\r\nSicherung · {result.Message}"
                        : string.IsNullOrEmpty(result.Message) ? "" : $"{plan.Target} · {result.Message}";
                    return (Written: true, Error: error);
                }
                catch (Exception ex) { return (Written: false, Error: $"{plan.Target} · Speichern nicht bestätigt · {Describe(ex)}"); }
            });
            if (results.All(r => r.Written))
            {
                if (targets.Length == 1)
                {
                    original = new PaymentDocument(changed[0].Change!.Content, FileName);
                    SetText(original.EditorText());
                }
                else
                {
                    if (FileName == PaymentDocument.ProviderFile)
                        providers = plans.OfType<Plan>().Select(p => p.Change == null ? p.Original :
                            new PaymentDocument(p.Change.Content, FileName)).ToArray();
                    ShowComparison(targets);
                }
                if (FileName == PaymentDocument.ProviderFile)
                {
                    var label = (original ?? providers[0]).TerminalLabel;
                    if (targets.Any(t => terminalTypes[t] != label))
                    {
                        foreach (var target in targets) terminalTypes[target] = label;
                        BuildTree(targets.ToHashSet());
                        if (targets.Length > 1) heading.Text = $"pepper · terminalType {label} · {targets.Length} Dienste";
                    }
                }
            }
            ShowErrors(results.Select(r => r.Error).Where(message => message.Length > 0));
            status.Text = errors.Visible ? "Hinweise zum Speichervorgang" :
                repaired ? "Gespeichert · Fehlende Kommas ergänzt." : "Gespeichert.";
        }
        catch (Exception ex) { status.Text = Describe(ex); }
        finally { busy = false; UpdateButtons(); editor.Focus(); }
    }

    private void ShowErrors(IEnumerable<string> messages)
    {
        errors.Text = string.Join(Environment.NewLine, messages);
        errors.Visible = errors.TextLength > 0;
    }

    private void Report(string title, IEnumerable<string> lines)
    {
        using var dialog = new Form { Text = title, Font = Font, ClientSize = new(760, 420), MinimumSize = new(500, 300),
            StartPosition = FormStartPosition.CenterParent, ShowInTaskbar = false, MinimizeBox = false };
        dialog.SuspendLayout();
        var text = new TextBox { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical,
            Dock = DockStyle.Fill, Text = string.Join("\r\n\r\n", lines) };
        var cancel = Action("Schließen");
        cancel.DialogResult = DialogResult.Cancel;
        dialog.CancelButton = cancel;
        var bar = Bar(cancel);
        bar.Dock = DockStyle.Bottom;
        bar.FlowDirection = FlowDirection.RightToLeft;
        dialog.Padding = new(14);
        dialog.Controls.Add(text);
        dialog.Controls.Add(bar);
        WindowLayout.CompleteInitialization(dialog);
        dialog.ShowDialog(this);
    }
}
