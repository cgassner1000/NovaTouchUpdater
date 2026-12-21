. (Join-Path $PSScriptRoot '..\Shared\TestEnvironment.ps1')
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
function Assert($condition,$message) { if (!$condition) { throw $message }; Write-Host "PASS $message" }
$fixture = Join-Path $TestArtifactsRoot ('terminal-' + [guid]::NewGuid().ToString('N'))
$bin = Join-Path $fixture 'bin'
[void][IO.Directory]::CreateDirectory($bin)
try {
    # A local executable exercises the actual pipes and marker protocol, without an IRIS installation.
    Add-Type -OutputAssembly (Join-Path $bin 'irissession.exe') -OutputType ConsoleApplication -TypeDefinition @'
using System;
using System.Text;
using System.Text.RegularExpressions;
class TerminalFixture {
    public static int Main(string[] args) {
        Console.OutputEncoding = new UTF8Encoding(false);
        if (args.Length != 3 || args[0] != "Test" || args[1] != "-U") return 7;
        Console.Write(args[2] == "USER" ? "Benutzername:" : "Username: ");
        if (Console.ReadLine() != "_SYSTEM") return 8;
        Console.Write(args[2] == "USER" ? "Kennwort:" : "Password: ");
        if (Console.ReadLine() != "SYS") return 9;
        Console.Write(args[2] + ">");
        int level = 0;
        string line;
        while ((line = Console.ReadLine()) != null) {
        if (line == "trollback:$tlevel  halt") {
            System.IO.File.WriteAllText("logout.txt", level.ToString());
            return 1;
        }
        Console.WriteLine(line);
        var id = Regex.Match(line, "[a-f0-9]{32}").Value;
        if (id.Length != 32 || !line.Contains("\"" + args[2] + "\"")) return 10;
        Console.Write(id + ":BEGIN");
        foreach (Match m in Regex.Matches(line, @"Base64Decode\(""([^""]+)""\)")) {
            string value = Encoding.UTF8.GetString(Convert.FromBase64String(m.Groups[1].Value));
            if (value == "W $ZV") { Console.Write("IRIS for Windows (x86-64) 2023.1.7"); continue; }
            if (value == "TSTART") { level++; continue; }
            if (value == "TCOMMIT") { level--; continue; }
            if (value == "TROLLBACK") { level=0; continue; }
            if (value == "rollfail") {
                Console.WriteLine(id + ":ERROR<ROLLFAIL> 85" + id + ":LEVEL:0:END");
                return 1;
            }
            if (value == "W $TLEVEL") { Console.Write(level); continue; }
            if (value == "incomplete") return 1;
            if (value == "stderr") {
                Console.Write(id + ":OK");
                Console.Error.WriteLine("diagnostic");
                return 1;
            }
            if (value == "otherExit") {
                Console.Write(id + ":OK");
                return 2;
            }
            if (value == "fail") {
                Console.Write(id + ":ERROR" + "<UNDEFINED>");
                Console.Error.WriteLine("diagnostic");
                return 0;
            }
            Console.WriteLine(value);
        }
        Console.WriteLine(id + ":OK" + id + ":LEVEL:" + level + ":END");
        }
        return 0;
    }
}
'@
    [IO.File]::WriteAllText((Join-Path $fixture 'iris.cpf'), "[Namespaces]" + [char]10 + "USER=1" + [char]10 + "AUTH=1" + [char]10 + "%SYS=1")
    foreach ($module in 'RemoteSoftwareDatabase','IrisTerminal') {
        . ([scriptblock]::Create([IO.File]::ReadAllText((Join-Path $TestScriptsRoot ($module + '.ps1')))))
    }
    function ReadSoftwareIrisRegistrations {
        [pscustomobject]@{ Name='Test'; Directory=$script:fixture; ConfigurationFile=''; Version='1'; Error='' }
    }
    function New-PSSessionOption { param($OpenTimeout,$OperationTimeout) @{} }
    function New-PSSession { param($ComputerName,$Port,$SessionOption,$ErrorAction) [pscustomobject]@{ Id=42 } }
    function Remove-PSSession { param($Session,$ErrorAction) }
    function Invoke-Command { param($Session,$ScriptBlock,$ArgumentList,$ErrorAction) & $ScriptBlock @ArgumentList }
    $worker = [IO.File]::ReadAllText((Join-Path $TestScriptsRoot 'RemoteWorker.ps1'))
    $worker = $worker.Replace('[Console]::InputEncoding = [System.Text.UTF8Encoding]::new($false)', '')
    $worker = [scriptblock]::Create($worker.Replace('$requestLine = [Console]::In.ReadLine()', '$requestLine = $script:requestJson').Replace('exit 0','return').Replace('exit 1','return'))
    function RunFixture($action,$namespace,$code,[bool]$local=$true,[string[]]$more=@()) {
        $script:requestJson = @{ Action=$action; Host='fixture.invalid'; LocalExecution=$local; Username=''; Password=''; UseSsl=$false
            IrisInstance='Test'; IrisNamespace=$namespace; ObjectScript=$code } | ConvertTo-Json -Compress
        $writer = [IO.StringWriter]::new()
        $original = [Console]::Out
        $inputLines = ($more | ForEach-Object { @{ ObjectScript=$_ } | ConvertTo-Json -Compress }) -join [Environment]::NewLine
        $originalInput = [Console]::In
        try { [Console]::SetIn([IO.StringReader]::new($inputLines)); [Console]::SetOut($writer); & $worker }
        finally { [Console]::SetIn($originalInput); [Console]::SetOut($original) }
        $lines = $writer.ToString().Trim() -split '\r?\n'
        $lines | ForEach-Object { $_ | ConvertFrom-Json } | Where-Object Event -eq 'result'
    }
    foreach ($local in $true,$false) {
        $results = @(RunFixture 'iris-terminal' 'USER' 'TSTART' $local @('W $TLEVEL','TCOMMIT','TSTART','TROLLBACK','TSTART'))
        if ($results.Count -ne 6) { throw ($results | ConvertTo-Json -Compress) }
        Assert (($results.TransactionLevel -join ',') -eq '1,1,0,1,0,1' -and $results[1].TerminalOutput -eq '1') "separate requests share the same transaction context (local=$local)"
        Assert ([IO.File]::ReadAllText((Join-Path $bin 'logout.txt')) -eq '1') 'closing requests rollback of open transactions before logout'
        $failure = RunFixture 'iris-terminal' 'USER' 'rollfail' $local
        Assert (!$failure.Success -and $failure.TransactionLevel -eq 0 -and $failure.Error.StartsWith('<ROLLFAIL> 85') -and
            $failure.Error.Contains('messages.log')) 'failed rollback at level zero preserves the IRIS error and warns about data integrity'
    }
    $result = RunFixture 'iris-terminal' '%SYS' 'write 1'
    Assert (!$result.Success -and $result.Error -match 'IRIS-Ziel') 'terminal rejects excluded targets before launch'
    $result = RunFixture 'database-inventory' '' ''
    Assert ($result.Success -and $result.IrisInstances[0].Namespaces -notcontains '%SYS') 'database checks still exclude system namespaces'
    $code = 'write "Grüße $namespace",!' + [Environment]::NewLine + 'write 1+2'
    $result = RunFixture 'iris-terminal' 'USER' $code
    Assert ($result.Success -and $result.TerminalOutput -ceq ($code + [Environment]::NewLine)) ("local input, Unicode and multiline output preserved: " + $result.Error)
    $result = RunFixture 'iris-terminal' 'AUTH' 'write $SYSTEM' $false
    Assert ($result.Success -and $result.TerminalOutput.Trim() -eq 'write $SYSTEM') ("remote prompt login and isolated output: " + $result.Error)
    $result = RunFixture 'iris-terminal' 'USER' 'W $ZV'
    Assert ($result.Success -and !$result.Error -and $result.TerminalOutput -ceq 'IRIS for Windows (x86-64) 2023.1.7') 'confirmed command with exit 1 shows only the version'
    $result = RunFixture 'iris-terminal' 'USER' 'incomplete'
    Assert (!$result.Success -and $result.Error -match 'Exitcode: 1') 'exit 1 without a completion marker remains an error'
    $result = RunFixture 'iris-terminal' 'USER' 'stderr'
    Assert (!$result.Success -and $result.Error -match 'diagnostic') 'exit 1 with diagnostics remains an error'
    $result = RunFixture 'iris-terminal' 'USER' 'otherExit'
    Assert (!$result.Success -and $result.Error -match 'Exitcode: 2') 'other exit codes remain errors'
    $result = RunFixture 'iris-terminal' 'USER' ('first' + [char]10 + 'fail')
    Assert (!$result.Success -and $result.TerminalOutput.Trim() -eq 'first' -and $result.Error -match '<UNDEFINED>' -and $result.Error -match 'diagnostic') 'partial output, exception and standard error survive together'
    $result = RunFixture 'iris-terminal' 'UNKNOWN' 'write 7'
    Assert (!$result.Success -and $result.Error -match 'registriert') 'unregistered targets fail before launch'
} finally {
    if ([IO.Path]::GetDirectoryName([IO.Path]::GetFullPath($fixture)) -eq [IO.Path]::GetFullPath($TestArtifactsRoot).TrimEnd('\')) {
        Remove-Item -LiteralPath $fixture -Recurse -Force
    }
}
