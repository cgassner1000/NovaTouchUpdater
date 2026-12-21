using NovaTouchUpdater;

internal static partial class Program
{
    private static bool EnterCommand(TextBox editor)
    {
        var message = Message.Create(editor.Handle, 0x0100 /* WM_KEYDOWN */, (IntPtr)Keys.Enter, (IntPtr)1);
        return editor.PreProcessMessage(ref message);
    }

    // Opt-in only. Uses a fresh local session, a process-local variable and empty transactions.
    private static void IrisTerminalLiveTests(string instance, string ns)
    {
        using IWorkerRunner worker = new WorkerRunner();
        using var dialog = new IrisTerminalForm([new() { Host = "LOCALHOST" }], worker, 1,
            host => new() { Host = host.Host, LocalExecution = true }, []);
        var grid = All(dialog).OfType<DataGridView>().Single();
        var editor = All(dialog).OfType<TextBox>().Single(box => box.Name == "objectScript");
        var output = All(dialog).OfType<TextBox>().Single(box => box.Name == "irisOutput");
        dialog.Show();
        void WaitFor(Func<bool> ready)
        {
            var timer = System.Diagnostics.Stopwatch.StartNew();
            while (!ready() && timer.Elapsed.TotalSeconds < 30) { Application.DoEvents(); Thread.Sleep(10); }
            Assert(ready(), "terminal response within 30 seconds");
        }
        WaitFor(() => grid.Rows.Count > 0);
        var row = grid.Rows.Cast<DataGridViewRow>().Single(r => r.Cells["instance"].Value?.ToString() == instance
            && r.Cells["namespace"].Value?.ToString() == ns);
        grid.CurrentCell = row.Cells["server"];
        row.Cells[0].Value = true;
        using var ui = new WindowsFormsSynchronizationContext();
        string Send(string code, int level)
        {
            editor.Text = code;
            // DoEvents tears down the temporary message loop between key presses.
            SynchronizationContext.SetSynchronizationContext(ui);
            Assert(EnterCommand(editor), "Enter handled by the ObjectScript editor");
            WaitFor(() => !editor.ReadOnly);
            Assert(editor.TextLength == 0 && row.Cells["transaction"].Value?.ToString() == level.ToString(),
                $"{code} · expected $TLEVEL {level}, actual {row.Cells["transaction"].Value} · {row.Cells["state"].Value} · {output.Text} · input length {editor.TextLength}");
            string response = row.Cells["result"].Value?.ToString() ?? "";
            Assert(output.Text.EndsWith($"{ns}>{code}\r\n{response}", StringComparison.Ordinal),
                "selected output contains prompt and response");
            return response.Trim();
        }
        string job = Send("W $JOB", 0);
        Assert(long.TryParse(job, out _), "IRIS returned a job identifier");
        Assert(Send("SET ntuSessionTest=42", 0) == "OK", "silent SET is acknowledged");
        Send("TSTART", 1);
        Assert(Send("W ntuSessionTest", 1) == "42", "local variable survives separate commands");
        Send("TROLLBACK", 0);
        Send("TSTART", 1);
        Send("TCOMMIT", 0);
        Assert(Send("W $JOB", 0) == job, "unchanged IRIS job after rollback and commit");
        All(dialog).OfType<Button>().Single(b => b.Text == "Abbrechen").PerformClick();
        row.Cells[0].Value = true;
        Assert(Send("W $DATA(ntuSessionTest)", 0) == "0", "cancel discards local session state");
        dialog.Close();
    }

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
        string submitted = editor.Text;
        Complete(dialog.ExecuteAsync());
        Assert(runner.Executions.Count == 0 && editor.Text == submitted, "missing target preserves input");
        foreach (int i in new[] { 0, 2, 4 }) grid.Rows[i].Cells[0].Value = true;
        var task = dialog.ExecuteAsync();
        Assert(runner.Executions.Count == 2 && !task.IsCompleted && editor.ReadOnly, "selected sessions start in parallel with a fixed input");
        bool Press(Keys key)
        {
            if (key == Keys.Enter) return EnterCommand(editor);
            var args = new KeyEventArgs(key);
            typeof(TextBox).GetMethod("OnKeyDown", Private)!.Invoke(editor, [args]);
            return args.SuppressKeyPress;
        }
        Assert(editor.TextLength == 0 && output.Text == $"USER>{submitted}\r\n", "submission immediately moves input to output");
        Assert(Press(Keys.Enter) && runner.Executions.Count == 2, "Enter cannot submit a busy command again");
        Press(Keys.Up);
        Press(Keys.Up);
        Assert(editor.TextLength == 0, "history cannot change a queued command");
        grid.Focus();
        runner.Release.SetResult(true);
        Complete(task);
        Assert(dialog.ActiveControl == editor && history.Count == 50 && history[0] == submitted && history[^1] == "write 49",
            $"execution restores input focus and records one complete command per batch ({dialog.ActiveControl?.Name}, {history.Count}, {history[^1]})");
        Assert(runner.Executions.Select(r => (r.Host, r.IrisInstance, r.IrisNamespace)).SequenceEqual(
            [("LOCALHOST","FIRST","USER"), ("LOCALHOST","SECOND","APP"), ("REMOTE","FIRST","TEST")]) &&
            runner.Executions.All(r => r.ObjectScript == submitted && r.LocalExecution == (r.Host == "LOCALHOST")),
            "exactly the chosen local and remote namespaces receive the full ObjectScript");
        void Hover(int index) => typeof(DataGridView).GetMethod("OnCellMouseEnter", Private)!.Invoke(grid, [new DataGridViewCellEventArgs(1,index)]);
        grid.CurrentCell = grid.Rows[4].Cells["server"];
        Hover(0);
        Assert(editor.TextLength == 0 && output.Text == $"TEST>{submitted}\r\npartial\r\n<UNDEFINED>" && !grid.ShowCellToolTips &&
            grid.Rows[4].Cells["state"].Value?.ToString() == "Fehler", "hover leaves the selected error and partial output unchanged");
        grid.CurrentCell = grid.Rows[0].Cells["result"];
        Hover(4);
        Assert(output.Text == $"USER>{submitted}\r\n{TerminalRunner.LongOutput}" && grid.Rows[0].Cells["state"].Value?.ToString() == "Erfolgreich",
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
        var stop = All(dialog).OfType<Button>().Single(b => b.Text == "Abbrechen");
        stop.PerformClick();
        Complete(cancelled);
        Assert(history[1] == "write 1", "repeated consecutive commands do not duplicate history entries");
        Assert(runner.Created == 3 && runner.Executions.Count == 5 && !editor.ReadOnly && grid.Rows[4].Cells["state"].Value?.ToString() == "Abgebrochen",
            "cancelling releases the editor and does not run queued namespaces");
        runner.Release.SetResult(true);
        Assert(runner.Disposals == 3 && !stop.Enabled, "cancel ends all sessions including queued targets");
        grid.Rows[0].Cells[0].Value = true;
        editor.Text = "TSTART";
        Assert(!Press(Keys.Shift | Keys.Enter) && runner.Executions.Count == 5, "Shift+Enter stays available for multiline input");
        Assert(Press(Keys.Enter) && runner.Executions.Count == 6, "Enter submits once without adding a newline");
        Assert(grid.Rows[0].Cells["transaction"].Value?.ToString() == "1" && editor.TextLength == 0,
            "a successful TSTART displays the open transaction level and leaves a fresh prompt");
        Press(Keys.Up);
        Assert(editor.Text == "TSTART", "Up recalls the last successful command");
        editor.Text = "TROLLBACK";
        Assert(Press(Keys.Enter) && runner.Created == 4, "Enter reuses the same session for rollback");
        Assert(grid.Rows[0].Cells["transaction"].Value?.ToString() == "0", "the row shows the completed rollback");
        Assert(output.Text == "USER>TSTART\r\nOK\r\nUSER>TROLLBACK\r\nOK", "silent commands are acknowledged in session order");
        grid.Rows[0].Cells[0].Value = false;
        stop.PerformClick();
        Assert(runner.Disposals == 4 && !stop.Enabled, "cancel also closes idle deselected sessions");
        grid.Rows[0].Cells[0].Value = true;
        editor.Text = "W $JOB";
        Press(Keys.Enter);
        dialog.Close();
        Assert(runner.Disposals == 5, "closing the window releases the new session exactly once");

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
        internal int Disposals;
        public IWorkerRunner CreateIrisSession() { Created++; return this; }
        public async Task<WorkerResult> RunAsync(WorkerRequest request, Action<WorkerEvent> progress, CancellationToken ct)
        {
            if (request.Action == "database-inventory")
                return request.Host == "OFFLINE" ? new() { Error = "Offline" } : new() { Success = true,
                    IrisInstances = [new() { Name = "FIRST", Namespaces = ["%SYS","USER","TEST","A%B"] }, new() { Name = "SECOND", Namespaces = ["APP"] }] };
            if (request.Action != "iris-terminal") throw new InvalidOperationException(request.Action);
            Executions.Add(request);
            await Release.Task.WaitAsync(ct);
            return request.LocalExecution ? new() { Success = true, TerminalOutput = request.ObjectScript is "TSTART" or "TROLLBACK" ? "" : LongOutput, TransactionLevel = request.ObjectScript == "TSTART" ? 1 : 0 }
                : new() { TerminalOutput = "partial", Error = "<UNDEFINED>", TransactionLevel = 0 };
        }
        public void Dispose() => Disposals++;
    }
}
