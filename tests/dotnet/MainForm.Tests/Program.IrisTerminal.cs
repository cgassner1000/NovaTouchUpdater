using NovaTouchUpdater;

internal static partial class Program
{
    private static void IrisTerminalTests()
    {
        TerminalPipeTests();
        using var runner = new TerminalRunner();
        var history = Enumerable.Range(1, 50).Select(n => $"write {n}").ToList();
        using var dialog = new IrisTerminalForm([new() { Host = "LOCALHOST" }, new() { Host = "REMOTE" }, new() { Host = "OFFLINE" }],
            runner, 2, host => new() { Host = host.Host, LocalExecution = host.IsLocal }, history);
        foreach (Control control in All(dialog)) _ = control.Handle;
        var grid = All(dialog).OfType<DataGridView>().Single();
        var editor = All(dialog).OfType<TextBox>().Single(box => box.Name == "objectScript");
        var output = All(dialog).OfType<TextBox>().Single(box => box.Name == "irisOutput");
        dialog.ShowInTaskbar = false;
        dialog.Show();
        Application.DoEvents();
        Assert(dialog.ActiveControl == editor, "the native caret starts in the ObjectScript editor");
        Assert(grid.Bottom <= editor.Top && editor.Bottom <= output.Top,
            "server selection, ObjectScript editor and output appear in order without overlap");
        Assert(grid.Rows.Count == 7 && grid.Rows[6].Cells[0].ReadOnly && grid.Rows[6].Cells["result"].Value?.ToString() == "Offline",
            $"discovery isolates failed hosts and lists one row per instance and namespace ({grid.Rows.Count} rows)");
        editor.Text = "write \"Grüße\",!\r\nwrite $namespace";
        Complete(dialog.ExecuteAsync());
        Assert(runner.Executions.Count == 0, "execution requires a deliberate target selection");
        foreach (int i in new[] { 0, 2, 4 }) grid.Rows[i].Cells[0].Value = true;
        var task = dialog.ExecuteAsync();
        Assert(runner.Executions.Count == 2 && !task.IsCompleted && editor.ReadOnly, "selected sessions start in parallel with a fixed input");
        void Press(Keys key) => typeof(TextBox).GetMethod("OnKeyDown", Private)!.Invoke(editor, [new KeyEventArgs(key)]);
        string submitted = editor.Text;
        Press(Keys.Up);
        Press(Keys.Up);
        Assert(editor.Text == submitted, "history cannot change a queued command");
        grid.Focus();
        runner.Release.SetResult(true);
        Complete(task);
        Assert(dialog.ActiveControl == editor && history.Count == 50 && history[0] == submitted && history[^1] == "write 49",
            $"execution restores input focus and records one complete command per batch ({dialog.ActiveControl?.Name}, {history.Count}, {history[^1]})");
        Assert(runner.Executions.Select(r => (r.Host, r.IrisInstance, r.IrisNamespace)).SequenceEqual(
            [("LOCALHOST","FIRST","USER"), ("LOCALHOST","SECOND","APP"), ("REMOTE","FIRST","TEST")]) &&
            runner.Executions.All(r => r.ObjectScript == editor.Text && r.LocalExecution == (r.Host == "LOCALHOST")),
            "exactly the chosen local and remote namespaces receive the full ObjectScript");
        void Hover(int index) => typeof(DataGridView).GetMethod("OnCellMouseEnter", Private)!.Invoke(grid, [new DataGridViewCellEventArgs(1,index)]);
        grid.CurrentCell = grid.Rows[4].Cells["server"];
        Hover(0);
        Assert(output.Text == "partial\r\n<UNDEFINED>" && !grid.ShowCellToolTips &&
            grid.Rows[4].Cells["state"].Value?.ToString() == "Fehler", "hover leaves the selected error and partial output unchanged");
        grid.CurrentCell = grid.Rows[0].Cells["result"];
        Hover(4);
        Assert(output.Text == TerminalRunner.LongOutput && grid.Rows[0].Cells["state"].Value?.ToString() == "Erfolgreich",
            "only selection changes the complete output");
        grid.ClearSelection();
        Assert(output.TextLength == 0, "no output remains when no row is selected");
        grid.Rows[0].Selected = true;
        using var image = new Bitmap(dialog.Width, dialog.Height);
        dialog.DrawToBitmap(image, new Rectangle(Point.Empty, image.Size));
        image.Save(Path.Combine(TestWorkspace.Artifacts, "iris-terminal.png"));

        editor.Text = "write 42";
        Press(Keys.Up);
        Assert(editor.Text == submitted && editor.SelectionStart == submitted.Length, "Up recalls the last multiline command");
        Press(Keys.Up);
        Assert(editor.Text == "write 1", "another Up recalls the previous command");
        Press(Keys.Down);
        Assert(editor.Text == submitted, "Down returns to the newer entry");
        Press(Keys.Down);
        Assert(editor.Text == "write 42" && runner.Executions.Count == 3, "Down restores the draft without executing it");
        editor.Text = "first\r\nsecond";
        editor.SelectionStart = editor.TextLength;
        Press(Keys.Up);
        Assert(editor.Text == "first\r\nsecond", "Up inside a multiline draft keeps normal cursor navigation");
        editor.Text = submitted;
        Assert(runner.Created == 3, "one session per selected server, instance and namespace");
        runner.Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = dialog.ExecuteAsync();
        ((CancellationTokenSource)typeof(IrisTerminalForm).GetField("active", Private)!.GetValue(dialog)!).Cancel();
        Complete(cancelled);
        Assert(history[1] == "write 1", "repeated consecutive commands do not duplicate history entries");
        Assert(runner.Created == 3 && runner.Executions.Count == 5 && !editor.ReadOnly && grid.Rows[4].Cells["state"].Value?.ToString() == "Abgebrochen",
            "cancelling releases the editor and does not run queued namespaces");
        runner.Release.SetResult(true);
        foreach (int i in new[] { 2, 4 }) grid.Rows[i].Cells[0].Value = false;
        editor.Text = "TSTART";
        Complete(dialog.ExecuteAsync());
        Assert(grid.Rows[0].Cells["transaction"].Value?.ToString() == "1" && editor.TextLength == 0,
            "a successful TSTART displays the open transaction level and leaves a fresh prompt");
        Press(Keys.Up);
        Assert(editor.Text == "TSTART", "Up recalls the last successful command");
        editor.Text = "TROLLBACK";
        Complete(dialog.ExecuteAsync());
        Assert(grid.Rows[0].Cells["transaction"].Value?.ToString() == "0", "the row shows the completed rollback");

        using var embedded = new WorkerRunner();
        var invalid = embedded.RunAsync(new WorkerRequest { Action = "iris-terminal", Host = "LOCALHOST", LocalExecution = true,
            IrisInstance = "-invalid", IrisNamespace = "USER", ObjectScript = "write 1" }, _ => { }, CancellationToken.None);
        Complete(invalid);
        Assert(!invalid.Result.Success && invalid.Result.Error.Contains("Ungültiges IRIS-Ziel"),
            "the packaged worker rejects an invalid instance before starting a terminal: " + invalid.Result.Error);
    }

    private static void TerminalPipeTests()
    {
        const string script = """
            $level = 0
            while ($null -ne ($line = [Console]::In.ReadLine())) {
                $request = $line | ConvertFrom-Json
                switch ($request.ObjectScript) {
                    'TSTART' { $level++ }
                    'TCOMMIT' { $level-- }
                    'TROLLBACK' { $level = 0 }
                    'disconnect' { exit 1 }
                }
                [Console]::WriteLine((@{ Event='result'; Success=$true; TransactionLevel=$level; TerminalOutput="$PID" } | ConvertTo-Json -Compress))
            }
            """;
        var start = new System.Diagnostics.ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true,
            RedirectStandardError = true, StandardInputEncoding = new System.Text.UTF8Encoding(false)
        };
        foreach (string arg in new[] { "-NoProfile", "-NonInteractive", "-EncodedCommand", Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(script)) })
            start.ArgumentList.Add(arg);
        using var session = new WorkerRunner.IrisSession(start);
        WorkerResult Send(string code)
        {
            var result = session.RunAsync(new() { Action = "iris-terminal", ObjectScript = code }, _ => { }, CancellationToken.None);
            Complete(result);
            return result.Result;
        }
        WorkerResult first = Send("TSTART"), second = Send("W $TLEVEL"), last = Send("TCOMMIT");
        Assert(first.TransactionLevel == 1 && second.TransactionLevel == 1 && last.TransactionLevel == 0 &&
            first.TerminalOutput == second.TerminalOutput && first.TerminalOutput == last.TerminalOutput,
            "separate calls use one live worker process");
        bool lost = false, refused = false;
        try { Send("disconnect"); } catch (IOException) { lost = true; }
        try { Send("TCOMMIT"); } catch (InvalidOperationException) { refused = true; }
        Assert(lost && refused, "a lost worker cannot be silently replaced for the next command");
    }

    private sealed class TerminalRunner : IWorkerRunner
    {
        internal static readonly string LongOutput = new string('A', 5000) + "\r\nEnde";
        internal TaskCompletionSource<bool> Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly List<WorkerRequest> Executions = [];
        internal int Created;
        public IWorkerRunner CreateIrisSession() { Created++; return this; }
        public async Task<WorkerResult> RunAsync(WorkerRequest request, Action<WorkerEvent> progress, CancellationToken ct)
        {
            if (request.Action == "database-inventory")
                return request.Host == "OFFLINE" ? new() { Error = "Offline" } : new() { Success = true,
                    IrisInstances = [new() { Name = "FIRST", Namespaces = ["%SYS","USER","TEST","A%B"] }, new() { Name = "SECOND", Namespaces = ["APP"] }] };
            if (request.Action != "iris-terminal") throw new InvalidOperationException(request.Action);
            Executions.Add(request);
            await Release.Task.WaitAsync(ct);
            return request.LocalExecution ? new() { Success = true, TerminalOutput = LongOutput, TransactionLevel = request.ObjectScript == "TSTART" ? 1 : 0 }
                : new() { TerminalOutput = "partial", Error = "<UNDEFINED>", TransactionLevel = 0 };
        }
        public void Dispose() { }
    }
}
