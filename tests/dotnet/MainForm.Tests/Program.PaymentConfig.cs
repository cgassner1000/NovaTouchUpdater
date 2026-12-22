using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using NovaTouchUpdater;

internal static partial class Program
{
    private sealed class PaymentRunner(byte[] bytes) : IWorkerRunner
    {
        internal readonly List<WorkerRequest> Writes = [];
        internal readonly Dictionary<string, byte[]> Configs = [];
        internal readonly HashSet<string> Contacted = [];
        internal bool FailSecond;
        internal int SecondType = 108;
        public Task<WorkerResult> RunAsync(WorkerRequest request, Action<WorkerEvent> progress, CancellationToken ct)
        {
            Contacted.Add(request.Host);
            if (request.Action == "payment-save") Writes.Add(request);
            return Task.FromResult(request.Action switch
            {
                "payment-list" => new WorkerResult { Success = true,
                    PaymentServices = request.Host == "A" ? ["Nt.Payment.Other", "Nt.Payment.108", "Nt.Payment.Extra"] : ["Nt.Payment.108"],
                    PaymentTypes = new() { ["Nt.Payment.108"] = request.Host == "A" ? "108" : SecondType.ToString(),
                        ["Nt.Payment.Other"] = "109", ["Nt.Payment.Extra"] = "108" } },
                "payment-read" when FailSecond && request.Host == "B" => new WorkerResult { Error = "offline" },
                "payment-read" when Configs.ContainsKey(request.Host) => new WorkerResult { Success = true, PaymentContent = Configs[request.Host] },
                "payment-read" => new WorkerResult { Success = true, PaymentContent = request.Host == "B" ?
                    Encoding.UTF8.GetBytes("""{"pepper":{"terminalType":108,"ticketWidth":39,"terminalId":2,"hostName":"127.0.0.1:20003"}}""".Replace("108", SecondType.ToString())) : bytes },
                "payment-save" => new WorkerResult { Success = true, Changed = true },
                _ => throw new InvalidOperationException(request.Action)
            });
        }
        public void Dispose() { }
    }

    private static void PaymentConfigTests()
    {
        byte[] raw = """{"version":"0.1","port":20002,"connection":{"timeout":5000,"retries":3},"pepper":{"terminalType":108,"merchantPassword":"private","ticketWidth":40,"terminalId":1,"serialPort":null},"extra":[1,true]}"""u8.ToArray();
        string missingComma = "{\"text\":\"Grüße\" \"new\":42\r\n\"test\":true}";
        Assert(PaymentDocument.ParseEditor(ref missingComma).Count == 3 && PaymentDocument.Parse(missingComma).Count == 3,
            "repairs missing commas after Unicode text and numbers");
        string invalidText = """{"broken":,"value":1}""";
        bool invalidRejected = false;
        try { PaymentDocument.ParseEditor(ref invalidText); } catch (JsonException) { invalidRejected = true; }
        Assert(invalidRejected, "other malformed JSON is rejected");
        var left = new PaymentDocument(raw, PaymentDocument.ProviderFile);
        var right = new PaymentDocument("""{"pepper":{"merchantPassword":"other","ticketWidth":39}}"""u8.ToArray(), PaymentDocument.ProviderFile);
        var differences = new List<string>();
        var combined = PaymentDocument.Compare([left, right], ["A", "B"], differences);
        Assert(right.TerminalType == null && differences.Any(line => line.Contains("A · 40") && line.Contains("B · 39")) &&
            differences.Any(line => line.Contains("terminalType") && line.Contains("(fehlt)")) &&
            differences.All(line => !line.Contains("private") && !line.Contains("other")), "differences show per-service values and missing fields without secrets");
        string added = combined.Insert(combined.LastIndexOf('}'), "\"newFlag\":true");
        var addedPatch = PaymentDocument.ModifiedFields(PaymentDocument.Parse(combined), PaymentDocument.ParseEditor(ref added));
        Assert(addedPatch.Count == 1 && JsonNode.Parse(left.Prepare(addedPatch, true)!.Content)!["pepper"]!["newFlag"]!.GetValue<bool>(),
            "adding a field without a separating comma produces valid provider JSON");
        var doc = new PaymentDocument([.. Encoding.UTF8.Preamble, .. raw], PaymentDocument.ServiceFile);
        var edit = PaymentDocument.Parse(doc.EditorText());
        Assert(!doc.EditorText().Contains("private") && doc.Prepare(edit, false) == null, "mask keeps existing secret, no-op skips writes");
        edit["connection"] = JsonNode.Parse("""{"timeout":2500,"flag":false,"empty":null,"id":"001"}""");
        var result = doc.Prepare(edit, false)!.Content;
        Assert(result.AsSpan().StartsWith(Encoding.UTF8.Preamble), "UTF-8 BOM retained");
        var expected = JsonNode.Parse(raw)!;
        expected["connection"] = edit["connection"]!.DeepClone();
        Assert(JsonNode.DeepEquals(expected, JsonNode.Parse(result.AsSpan(3))), "single editor can add, change and remove typed fields");
        var patch = PaymentDocument.Parse("""{"connection":{"timeout":1200},"id":null}""");
        var merged = JsonNode.Parse(doc.Prepare(patch, true)!.Content.AsSpan(3))!.AsObject();
        Assert(merged.ContainsKey("id") && merged["id"] == null && merged["connection"]!["retries"]!.GetValue<int>() == 3 &&
            merged["connection"]!["timeout"]!.GetValue<int>() == 1200, "nested multi edit preserves omitted fields and accepts literal null");
        foreach (var invalid in new[] { "[]", "{", """{"port":1,"port":2}""" })
        {
            bool rejected = false;
            try { PaymentDocument.Parse(invalid); } catch (Exception ex) when (ex is JsonException or ArgumentException) { rejected = true; }
            Assert(rejected, "invalid, non-object or duplicate input rejected");
        }
        byte[] prefix = [.. Encoding.UTF8.Preamble, .. """{ "connection": {"pepper":{}}, "pepper" : """u8];
        byte[] suffix = """ , "port": 20002, "version":"0.1"}"""u8.ToArray();
        var provider = new PaymentDocument([.. prefix, .. """{"id":1,"nested":{"test":true}}"""u8, .. suffix], PaymentDocument.ProviderFile);
        var input = PaymentDocument.Parse("""{"id":2,"nested":{},"extra":"ok"}""");
        var bytes = provider.Prepare(input, false)!.Content;
        Assert(bytes.AsSpan().StartsWith(prefix) && bytes.AsSpan().EndsWith(suffix) &&
            JsonNode.DeepEquals(JsonNode.Parse(bytes.AsSpan(3))!["pepper"], input), "only pepper changes");
        foreach (var invalid in new[] { "{}", """{"pepper":null}""", """{"pepper":[]}""" })
        {
            bool rejected = false;
            try { _ = new PaymentDocument(Encoding.UTF8.GetBytes(invalid), PaymentDocument.ProviderFile); }
            catch (InvalidDataException) { rejected = true; }
            Assert(rejected, "provider without pepper object cannot be edited");
        }
        using var runner = new PaymentRunner(raw);
        using (var form = new MainForm(preview: true, runner, new FakeRunner()))
        {
            var clients = Populate(form);
            Field<ComboBox>(form, "executionMode").SelectedIndex = (int)UpdateExecutionMode.Remote;
            var button = Field<Button>(form, "btnPaymentConfig");
            Assert(button.Text == "Nt.Payment Konfigurieren" && !button.Enabled, "payment button requires eligible inventory");
            foreach (var client in clients)
            {
                client.Connection = "Verbunden";
                client.Services = [new() { Name = "Nt.Payment.108", Kind = "payment" }];
            }
            clients[2].IsSelected = false;
            Call(form, "UpdateButtons");
            Assert(button.Enabled, "payment button enabled with connected selected payment hosts");
            using var closer = new System.Windows.Forms.Timer { Interval = 60 };
            closer.Tick += (_, _) => Application.OpenForms.OfType<PaymentConfigDialog>().FirstOrDefault()?.Close();
            closer.Start();
            Call(form, "PrepareHostActionsMenu", clients[0]);
            Field<ContextMenuStrip>(form, "hostActionsMenu").Items["hostPaymentConfig"]!.PerformClick();
            Assert(runner.Contacted.SetEquals([clients[0].Host]), "context action only contacts clicked client despite other checked clients");
            runner.Contacted.Clear();
            typeof(Button).GetMethod("OnClick", Private)!.Invoke(button, [EventArgs.Empty]);
            Assert(runner.Contacted.SetEquals([clients[0].Host, clients[1].Host]), "main button targets checked clients only");
            runner.Contacted.Clear();
        }
        HostState Host(string name) => new() { Host = name, Connection = "Verbunden",
            Services = [new() { Kind = "payment", Name = "Nt.Payment.108" }] };
        var clients30 = Enumerable.Range(1, 30).Select(i => Host($"Client{i:D2}")).ToArray();
        using (var batch = new PaymentRunner(raw))
        using (var config = new PaymentConfigDialog(clients30, batch, h => new() { Host = h.Host }, 4))
        {
            for (int i = 0; i < clients30.Length; i++)
            {
                var pepper = new JsonObject { ["terminalType"] = 108, ["terminalId"] = i };
                if (i < 5) pepper["extra"] = i == 0 ? null : i == 1 ? 17 : 42;
                if (i == 0) pepper["merchantPassword"] = "private";
                batch.Configs[clients30[i].Host] = JsonSerializer.SerializeToUtf8Bytes(new JsonObject { ["pepper"] = pepper });
            }
            config.Show();
            Application.DoEvents();
            All(config).OfType<Button>().Single(b => b.Text == "Gleicher Typ").PerformClick();
            var fill = All(config).OfType<ComboBox>().Single(b => b.Name == "fillMissing");
            var options = fill.Items.OfType<PaymentDocument.MissingValue>().ToArray();
            Assert(fill.Visible && options.Length == 3 && options.All(c => c.Path.Single() == "extra" && c.MissingCount == 25),
                "only missing, non-secret parameters are offered with each distinct source value");
            fill.SelectedItem = options.Single(c => c.Value?.GetValue<int>() == 42 && c.Sources == 3);
            Assert(All(config).OfType<TextBox>().Single(b => b.Name == "paymentJson").ReadOnly, "fill cannot mix with manual edits");
            All(config).OfType<Button>().Single(b => b.Text == "Speichern").PerformClick();
            Assert(batch.Writes.Count == 25 && batch.Writes.Select(w => w.Host).ToHashSet().SetEquals(clients30.Skip(5).Select(h => h.Host)),
                "only 25 missing services written, no restart for any existing value including null");
            foreach (var write in batch.Writes)
            {
                var expectedConfig = JsonNode.Parse(batch.Configs[write.Host])!;
                expectedConfig["pepper"]!["extra"] = 42;
                if (!JsonNode.DeepEquals(expectedConfig, JsonNode.Parse(write.PaymentContent!))) throw new Exception("unexpected field change");
            }
            Assert(!fill.Visible && !All(config).OfType<Button>().Single(b => b.Text == "Speichern").Enabled, "only extra added and choice cleared after save");
        }
        var offline = Host("Offline");
        offline.Connection = "Nicht erreichbar";
        var missing = Host("Missing");
        missing.Services[0].ServiceExists = false;
        using var dialog = new PaymentConfigDialog([Host("A"), Host("B"), offline, missing], runner,
            host => new() { Host = host.Host }, 2);
        dialog.Show();
        Application.DoEvents();
        var editor = All(dialog).OfType<TextBox>().Single(b => b.Name == "paymentJson");
        var services = All(dialog).OfType<TreeView>().Single();
        Assert(runner.Contacted.SetEquals(["A", "B"]), "no requests to disconnected clients or hosts without an installed payment service");
        Assert(services.Nodes.Count == 2 && services.Nodes[0].Text == "A" && services.Nodes[0].Nodes.Count == 2 &&
            services.Nodes[0].Nodes[0].Text == "Terminaltyp 108" && services.Nodes[0].Nodes[0].Nodes.Count == 2 &&
            services.Nodes[0].Nodes[1].Nodes[0].Text == "Nt.Payment.Other", "host, terminal type and service hierarchy");
        Assert(services.Nodes[0].Nodes[0].Nodes[0].Checked && editor.Text.Contains("ticketWidth") &&
            !editor.Text.Contains("private") && !editor.Text.Contains("connection"), "first service opens masked pepper editor");
        All(dialog).OfType<Button>().Single(b => b.Text == "Gleicher Typ").PerformClick();
        Assert(services.Nodes[0].Nodes[0].Checked && !services.Nodes[0].Nodes[1].Checked && services.Nodes[1].Checked,
            "same-type selection spans hosts and skips other terminal types");
        services.Nodes[0].Nodes[0].Nodes[1].Checked = false;
        services.Nodes[1].Checked = false;
        runner.SecondType = 109;
        services.Nodes[1].Checked = true;
        Application.DoEvents();
        Assert(editor.ReadOnly && !All(dialog).OfType<Button>().Single(b => b.Text == "Speichern").Enabled, "mixed terminal types blocked");
        runner.SecondType = 108;
        All(dialog).OfType<Button>().Single(b => b.Text == "Neu laden").PerformClick();
        Application.DoEvents();
        var comparison = PaymentDocument.Parse(editor.Text);
        Assert(!editor.ReadOnly && comparison.Count == 6 && comparison["terminalType"]!.GetValue<int>() == 108 &&
            comparison["ticketWidth"]!.GetValue<string>().Contains("unterschiedlich") &&
            comparison["hostName"]!.GetValue<string>().Contains("fehlend") && !editor.Text.Contains("private"), "union of pepper fields with differences");
        comparison["ticketWidth"] = 42;
        editor.Text = comparison.ToJsonString();
        Assert(!services.Enabled && All(dialog).OfType<Button>().Single(b => b.Text == "Speichern").Enabled, "dirty editor locks targets");
        bool popup = false;
        using var timer = new System.Windows.Forms.Timer { Interval = 60 };
        timer.Tick += (_, _) =>
        {
            var preview = Application.OpenForms.Cast<Form>().FirstOrDefault(f => f.Owner == dialog && f.Visible);
            if (preview == null) return;
            popup = true;
            preview.Close();
        };
        timer.Start();
        object[] args = [Message.Create(editor.Handle, 0x0100, (IntPtr)Keys.S, (IntPtr)1), Keys.Control | Keys.S];
        typeof(PaymentConfigDialog).GetMethod("ProcessCmdKey", Private)!.Invoke(dialog, args);
        Application.DoEvents();
        Assert(!popup && runner.Writes.Count == 2, "Ctrl+S saves both services without confirmation or report");
        foreach (var write in runner.Writes)
        {
            var pepper = JsonNode.Parse(write.PaymentContent!)!["pepper"]!;
            Assert(write.Host == "A" ? pepper["merchantPassword"]!.GetValue<string>() == "private" && !pepper.AsObject().ContainsKey("hostName")
                : pepper["hostName"]!.GetValue<string>() == "127.0.0.1:20003" && !pepper.AsObject().ContainsKey("merchantPassword"),
                "missing fields and credentials remain individual");
            Assert(pepper["ticketWidth"]!.GetValue<int>() == 42 && pepper["terminalId"]!.GetValue<int>() == (write.Host == "A" ? 1 : 2)
                && write.PaymentHash.Length == 64 && write.PaymentService == "Nt.Payment.108", "only selected value shared across services");
        }
        runner.FailSecond = true;
        editor.Text = """{"ticketWidth":44}""";
        All(dialog).OfType<Button>().Single(b => b.Text == "Speichern").PerformClick();
        timer.Stop();
        Assert(!popup && runner.Writes.Count == 2 && editor.Text.Contains("44") &&
            All(dialog).OfType<TextBox>().Single(b => b.Name == "paymentErrors").Text.Contains("offline"),
            "failed preflight displays inline errors, keeps draft and writes nothing");
    }
}
