using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace NovaTouchUpdater;

public sealed class WorkerRequest
{
    public string Action { get; set; } = "";
    public string IrisInstance { get; set; } = "";
    public string IrisNamespace { get; set; } = "";
    public string PaymentService { get; set; } = "";
    public string PaymentFile { get; set; } = "";
    public string PaymentHash { get; set; } = "";
    public string PaymentProviderHash { get; set; } = "";
    public byte[]? PaymentContent { get; set; }
    public string ObjectScript { get; set; } = "";
    public string LogCollectionDirectory { get; set; } = "";
    public bool LocalExecution { get; set; }
    public MsiPackageRequest? MsiPackage { get; set; }
    public MsiPackageRequest[] MsiPackages { get; set; } = [];
    public IrisUploadTarget[] DatabaseTargets { get; set; } = [];
    public ServicePackFile[] ServicePackFiles { get; set; } = [];
    public bool SoftwareCompilationChild { get; set; }
    public string DatabaseProviderDirectory { get; set; } = "";
    public int DatabaseUploadParallelism { get; set; } = 8;
    public bool IrisUseTls { get; set; }
    public string Host { get; set; } = "";
    public string[] Hosts { get; set; } = [];
    public int Parallelism { get; set; } = 40;
    public string Username { get; set; } = "";
    public string Password { get; set; } = "";
    public bool UseSsl { get; set; }
    public int HttpsPort { get; set; } = 5986;
    public bool ForceUpdate { get; set; }
    public bool RetryUpdate { get; set; }
    public string[] CompletedServiceNames { get; set; } = [];
    public string RemoteInstallPath { get; set; } = "C:\\install\\Novacom";
    public bool SkipZipTransfer { get; set; }
    public bool SkipLocalPackageCopy { get; set; }
    public bool SkipRemotePackageCopy { get; set; }
    public bool CheckUpdateUpload { get; set; }
    public string ExpectedDirectorySnapshot { get; set; } = "";
    public string PaymentZip { get; set; } = "";
    public string FiscalZip { get; set; } = "";
    public string PaymentVersion { get; set; } = "";
    public string FiscalVersion { get; set; } = "";
    public string PaymentSha256 { get; set; } = "";
    public string FiscalSha256 { get; set; } = "";
    public string ServerSuiteZip { get; set; } = "";
    public string ServerSuiteSetup { get; set; } = "";
    public string ServerSuiteVersion { get; set; } = "";
    public string ServerSuiteSha256 { get; set; } = "";
    public TransferFileRequest[] TransferFiles { get; set; } = [];
    public bool RestartPayment { get; set; }
    public bool RestartFiscal { get; set; }
    public bool StartServerSuite { get; set; }
}

public sealed class ServicePackFile
{
    public string Path { get; set; } = "";
    public string Name { get; set; } = "";
    public string Sha256 { get; set; } = "";
    public string[] Items { get; set; } = [];
}

public sealed class ServicePackNamespaceResult
{
    public string Instance { get; set; } = "";
    public string Namespace { get; set; } = "";
    public bool Success { get; set; }
    public bool Compiled { get; set; }
    public int ImportedFiles { get; set; }
    public string Error { get; set; } = "";
}

public sealed class SoftwareCompilationNamespaceResult
{
    public string Instance { get; set; } = "";
    public string Namespace { get; set; } = "";
    public bool Success { get; set; }
    public int ImportedResources { get; set; }
    public int SkippedResources { get; set; }
    public string Error { get; set; } = "";
    public SoftwareCompilationError[] CompilationErrors { get; set; } = [];
}

public sealed class SoftwareCompilationError
{
    public string Instance { get; set; } = "";
    public string Namespace { get; set; } = "";
    public string Resource { get; set; } = "";
    public string Item { get; set; } = "";
    public string ItemType { get; set; } = "Klasse";
    public string Details { get; set; } = "";

    public string Description => $"Fehler beim Kompilieren der {ItemType}: {Item}";
}

public sealed class IrisUploadTarget
{
    public string Instance { get; set; } = "";
    public string Directory { get; set; } = "";
    public int Port { get; set; }
    public string[] Namespaces { get; set; } = [];
    public string User { get; set; } = "";
    public string Password { get; set; } = "";
    public bool Ssl { get; set; }
}

public sealed class TransferFileRequest
{
    public string LocalPath { get; set; } = "";
    public string RelativePath { get; set; } = "";
    public string Sha256 { get; set; } = "";
}

public sealed class MsiPackageRequest
{
    public string Kind { get; set; } = "";
    public string PayloadPath { get; set; } = "";
    public string Sha256 { get; set; } = "";
    public string RelativeMsiPath { get; set; } = "";
    public string ProductName { get; set; } = "";
    public string ProductVersion { get; set; } = "";
    public string MsiProductVersion { get; set; } = "";
    public string ProductCode { get; set; } = "";
    public string UpgradeCode { get; set; } = "";
    public TransferFileRequest[] CompanionFiles { get; set; } = [];
}

public sealed class InstalledProgramInfo
{
    public string Kind { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string Version { get; set; } = "";
    public string ProductCode { get; set; } = "";
    public string InstallLocation { get; set; } = "";
}

public sealed class ServiceInfo
{
    public string Name { get; set; } = "";
    public string Kind { get; set; } = "";
    public string State { get; set; } = "";
    public string StartType { get; set; } = "";
    public string ExePath { get; set; } = "";
    public bool ServiceExists { get; set; } = true;
    public string RegistryInstance { get; set; } = "";
    public string RegistryInstallDir { get; set; } = "";
    public string RegistryView { get; set; } = "";
    public string KsmVersion { get; set; } = "";
    public string KsmInstallDir { get; set; } = "";
    public string KsmError { get; set; } = "";
    // Suite registry InstallDir is the instance root; InstallDir is its app folder.
    public string InstallDir { get; set; } = "";
    // For server suite this is the registry version; FileVersion stays empty.
    public string ProductVersion { get; set; } = "";
    public string FileVersion { get; set; } = "";
}

public sealed class WorkerEvent
{
    public string Event { get; set; } = "";
    public string Phase { get; set; } = "";
    public string Message { get; set; } = "";
    public string Host { get; set; } = "";
    public bool? Connected { get; set; }
    public int? ProgressPercent { get; set; }
    public int? ComponentProgressPercent { get; set; }
}

public sealed class WorkerResult
{
    public string TerminalOutput { get; set; } = "";
    public string[] PaymentServices { get; set; } = [];
    public Dictionary<string, string> PaymentTypes { get; set; } = [];
    public byte[]? PaymentContent { get; set; }
    public int? TransactionLevel { get; set; }
    public int LogFileCount { get; set; }
    public string[] LogCollectionWarnings { get; set; } = [];
    public SoftwareCompilationNamespaceResult[] SoftwareCompilationResults { get; set; } = [];
    public ServicePackNamespaceResult[] ServicePackResults { get; set; } = [];
    public string[] DatabaseUploadedKinds { get; set; } = [];
    public bool? HasIrisInstances { get; set; }
    public string[] CompletedServiceNames { get; set; } = [];
    public string Event { get; set; } = "result";
    public bool Success { get; set; }
    public string Message { get; set; } = "";
    public string Error { get; set; } = "";
    public bool AutomaticRetriesExhausted { get; set; }
    public string Tcp { get; set; } = "Nicht getestet";
    public string Session { get; set; } = "Nicht getestet";
    public string Command { get; set; } = "Nicht getestet";
    public bool Changed { get; set; }
    public bool Skipped { get; set; }
    public bool? DotNet48Installed { get; set; }
    public string Rk { get; set; } = "";
    public string RkHint { get; set; } = "";
    public string PosVersion { get; set; } = "";
    public string NtcVersion { get; set; } = "";
    public bool RebootRequired { get; set; }
    public InstalledProgramInfo[] InstalledPrograms { get; set; } = [];
    public ServiceInfo[] Services { get; set; } = [];
    public bool UploadRequired { get; set; } = true;
    public UploadDirectoryInfo? UploadDirectory { get; set; }
    public IrisInstanceRecord[] IrisInstances { get; set; } = [];
}

public sealed class IrisInstanceRecord
{
    public string Name { get; set; } = "";
    public string Directory { get; set; } = "";
    public string ConfigurationFile { get; set; } = "";
    public string Version { get; set; } = "";
    public string[] Namespaces { get; set; } = [];
    public string Error { get; set; } = "";
    public int SuperServerPort { get; set; }
    public string ConnectionError { get; set; } = "";
}

public sealed class UploadDirectoryInfo
{
    public string Path { get; set; } = "";
    public int EntryCount { get; set; }
    public string Snapshot { get; set; } = "";
    public bool CanClean { get; set; }
    public string ProtectionReason { get; set; } = "";
    public bool Cleaned { get; set; }
}

internal interface IWorkerRunner : IDisposable
{
    Task<WorkerResult> RunAsync(WorkerRequest request, Action<WorkerEvent> onProgress, CancellationToken ct);
    IWorkerRunner CreateIrisSession() => throw new NotSupportedException("IRIS-Sitzungen sind nicht verfügbar.");
}

public sealed class WorkerRunner : IWorkerRunner
{
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };
    private readonly string scriptFile;
    private readonly BundledIrisProvider irisProvider = new();

    public WorkerRunner(string resourceName = "NovaTouchUpdater.RemoteWorker.ps1")
    {
        string directory = Path.Combine(Path.GetTempPath(), "NovaTouchUpdater");
        Directory.CreateDirectory(directory);
        scriptFile = Path.Combine(directory, "Worker-" + Guid.NewGuid().ToString("N") + ".ps1");
        using Stream stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Die eingebettete Ressource {resourceName} ist nicht vorhanden.");
        using StreamReader reader = new(stream, Encoding.UTF8);
        string script = reader.ReadToEnd();
        if (resourceName == "NovaTouchUpdater.RemoteWorker.ps1")
        {
            foreach (string helper in new[] { "UpdateSteps", "ServerSuiteSetup", "UploadDirectory", "MsiUpdates", "SoftwareDatabase", "DatabaseStreaming", "RemoteSoftwareDatabase", "IrisTerminal", "ServicePacks", "SoftwareCompilation", "LogCollection", "PaymentConfig" })
            {
                using Stream steps = Assembly.GetExecutingAssembly().GetManifestResourceStream($"NovaTouchUpdater.{helper}.ps1")
                    ?? throw new InvalidOperationException($"Die eingebetteten Schritte {helper} fehlen.");
                using var stepsReader = new StreamReader(steps, Encoding.UTF8);
                script = stepsReader.ReadToEnd() + Environment.NewLine + script;
            }
        }
        File.WriteAllText(scriptFile, script, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
    }

    public static async Task<string> Sha256Async(string path, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        await using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, useAsync: true);
        var bytes = await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false);
        return Convert.ToHexString(bytes);
    }

    private ProcessStartInfo WorkerStartInfo()
    {
        var start = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),
                "WindowsPowerShell", "v1.0", "powershell.exe"),
            Arguments = "", UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        foreach (string arg in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", scriptFile })
            start.ArgumentList.Add(arg);
        return start;
    }

    IWorkerRunner IWorkerRunner.CreateIrisSession() => new IrisSession(WorkerStartInfo());

    // Each terminal row owns its worker, WinRM runspace and IRIS process until the dialog closes.
    internal sealed class IrisSession(ProcessStartInfo start) : IWorkerRunner
    {
        private Process? process;
        private bool closed;

        public async Task<WorkerResult> RunAsync(WorkerRequest request, Action<WorkerEvent> progress, CancellationToken ct)
        {
            if (closed) throw new InvalidOperationException("IRIS-Sitzung beendet. Ziele neu laden.");
            try
            {
                ct.ThrowIfCancellationRequested();
                bool first = process is null;
                if (first)
                {
                    process = Process.Start(start) ?? throw new IOException("Terminalprozess konnte nicht gestartet werden.");
                    process.BeginErrorReadLine();
                }
                var worker = process!;
                string payload = first ? JsonSerializer.Serialize(request) : JsonSerializer.Serialize(new { request.ObjectScript });
                await worker.StandardInput.WriteLineAsync(payload.AsMemory(), ct);
                while (await worker.StandardOutput.ReadLineAsync(ct) is { } line)
                {
                    var result = JsonSerializer.Deserialize<WorkerResult>(line, JsonOptions);
                    if (result?.Event != "result") continue;
                    if (result.TransactionLevel is null) Dispose();
                    return result;
                }
                throw new IOException("IRIS-Sitzung unterbrochen.");
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            if (closed) return;
            closed = true;
            if (process is { } worker) _ = CloseAsync(worker);
        }

        private static async Task CloseAsync(Process worker)
        {
            using (worker)
            using (var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
            {
                try
                {
                    worker.StandardInput.Close(); // EOF requests rollback and orderly logout.
                    await worker.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or OperationCanceledException or InvalidOperationException)
                {
                    try { if (!worker.HasExited) worker.Kill(entireProcessTree: true); }
                    catch (Exception stopError) when (stopError is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                }
            }
        }
    }

    public async Task<WorkerResult> RunAsync(WorkerRequest request, Action<WorkerEvent> onProgress, CancellationToken ct)
    {
        using Process process = new() { StartInfo = WorkerStartInfo() };

        WorkerResult? outcome = null;
        var stderr = new StringBuilder();
        object gate = new();
        process.OutputDataReceived += (_, e) =>
        {
            if (ct.IsCancellationRequested || string.IsNullOrWhiteSpace(e.Data)) return;
            try
            {
                using var doc = JsonDocument.Parse(e.Data);
                string? type = doc.RootElement.TryGetProperty("Event", out var p) ? p.GetString() : null;
                if (type == "result")
                {
                    var result = JsonSerializer.Deserialize<WorkerResult>(e.Data, JsonOptions);
                    lock (gate) outcome = result;
                }
                else if (type == "progress")
                {
                    var ev = JsonSerializer.Deserialize<WorkerEvent>(e.Data, JsonOptions);
                    if (ev is not null) onProgress(ev);
                }
            }
            catch (JsonException)
            {
                onProgress(new WorkerEvent { Event = "progress", Phase = "PowerShell", Message = e.Data });
            }
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (string.IsNullOrWhiteSpace(e.Data)) return;
            lock (gate) { if (stderr.Length < 4000) stderr.AppendLine(e.Data); }
        };

        try
        {
            ct.ThrowIfCancellationRequested();
            if (request.Action is "publish-msi-packages" or "import-servicepacks")
                request.DatabaseProviderDirectory = irisProvider.EnsureExtracted();
            if (request.Action == "scan")
            {
                // Missing optional RK lookup support must not prevent software inventory.
                try { request.DatabaseProviderDirectory = irisProvider.EnsureExtracted(); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
                { request.DatabaseProviderDirectory = ""; }
            }
            ct.ThrowIfCancellationRequested();
            if (!process.Start()) throw new InvalidOperationException("Windows PowerShell konnte nicht gestartet werden.");
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(request).AsMemory(), ct);
            process.StandardInput.Close();
            await process.WaitForExitAsync(ct);
            // WaitForExit() also waits for the asynchronous stdout/stderr reader callbacks.
            process.WaitForExit();
            lock (gate)
            {
                return outcome ?? new WorkerResult
                {
                    Success = false,
                    Message = "Keine gültige Rückmeldung aus PowerShell",
                    Error = stderr.Length == 0 ? $"PowerShell ExitCode {process.ExitCode}" : stderr.ToString().Trim()
                };
            }
        }
        catch (OperationCanceledException)
        {
            try { if (process.Id > 0 && !process.HasExited) process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { /* The worker has already exited or was never started. */ }
            throw;
        }
        catch (Exception ex)
        {
            return new WorkerResult { Success = false, Message = "PowerShell-Prozessfehler", Error = ex.Message };
        }
    }

    public void Dispose()
    {
        try { if (File.Exists(scriptFile)) File.Delete(scriptFile); } catch { /* temporary file will remain */ }
        irisProvider.Dispose();
    }
}
