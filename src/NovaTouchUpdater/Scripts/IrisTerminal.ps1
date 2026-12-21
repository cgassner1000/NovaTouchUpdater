# Runs inside the existing local or WinRM session. Resolve the executable on the
# destination and pass user input only to the ObjectScript interpreter.
function InvokeIrisTerminal {
    param([string]$Instance, [string]$Namespace, [string]$Code, [bool]$First)
    $ErrorActionPreference = 'Stop'
    if (!$Instance -or !$Namespace -or $Instance -match '["\x00-\x1f\\]' -or $Namespace -match '["\x00-\x1f\\]' -or
        $Instance.StartsWith('-') -or $Namespace.StartsWith('-') -or $Namespace.Contains('%')) { throw 'Ungültiges IRIS-Ziel.' }
    if ([string]::IsNullOrWhiteSpace($Code)) { throw 'ObjectScript-Befehl fehlt.' }
    # Split the markers so a terminal echo cannot be mistaken for executed code.
    $id = [guid]::NewGuid().ToString('N')
    $begin = $id + ':BEGIN'
    $ok = $id + ':OK'
    $failed = $id + ':ERROR'
    $utf8 = [Text.UTF8Encoding]::new($false)
    $commands = foreach ($line in ($Code -split '\r\n|\n|\r')) {
        if ([string]::IsNullOrWhiteSpace($line)) { continue }
        $encoded = [Convert]::ToBase64String($utf8.GetBytes($line))
        'xecute $zconvert($system.Encryption.Base64Decode("' + $encoded + '"),"I","UTF8")'
    }
    $scriptLine = 'try { if $zconvert($namespace,"U")="' + $Namespace.ToUpperInvariant() + '" { write "' + $id + '",":BEGIN" ' +
        ($commands -join ' ') + ' write "' + $id + '",":OK" } else { write "' + $id + '",":ERROR","Namespace stimmt nicht überein." } } ' +
        'catch ntuException { write "' + $id + '",":ERROR",ntuException.DisplayString() } write "' + $id + '",":LEVEL:",$tlevel,":END",!'
    if ($First) {
        $target = @(ReadSoftwareIrisInventory | Where-Object { !$_.Error -and $_.Name -eq $Instance -and $_.Namespaces -contains $Namespace })
        if ($target.Count -ne 1) { throw 'IRIS-Instanz oder Namespace nicht mehr eindeutig registriert. Ziele neu laden.' }
        $bin = Join-Path $target[0].Directory 'bin'
        $exe = Join-Path $bin 'irissession.exe'
        if (!(Test-Path -LiteralPath $exe -PathType Leaf)) { throw "IRIS-Terminal fehlt: $exe" }
        $process = [Diagnostics.Process]::new()
        $info = $process.StartInfo
        $info.FileName = $exe
        $info.WorkingDirectory = $bin
        $info.Arguments = '"' + $Instance + '" -U "' + $Namespace + '"'
        $info.UseShellExecute = $false
        $info.CreateNoWindow = $true
        $info.RedirectStandardInput = $info.RedirectStandardOutput = $info.RedirectStandardError = $true
        $info.StandardOutputEncoding = $info.StandardErrorEncoding = $utf8
        $global:NtuIrisSession = @{ Process=$process; Started=$false }
        $global:NtuIrisSession.Started = $process.Start()
        $errorBuffer = [char[]]::new(2048)
        $global:NtuIrisSession.ErrorBuffer = $errorBuffer
        $global:NtuIrisSession.ErrorRead = $process.StandardError.ReadAsync($errorBuffer,0,$errorBuffer.Length)
        $inputStream = $process.StandardInput.BaseStream
        function AnswerPrompt([string]$pattern, [string]$value) {
            $buffer = [char[]]::new(1024)
            $seen = ''
            $clock = [Diagnostics.Stopwatch]::StartNew()
            while ($seen -notmatch ($pattern + '\s*:\s*$')) {
                if ($seen -match '>\s*$' -or $clock.ElapsedMilliseconds -gt 10000) { throw 'IRIS-Anmeldeaufforderung fehlt.' }
                $read = $process.StandardOutput.ReadAsync($buffer,0,$buffer.Length)
                if (!$read.Wait(10000) -or !$read.Result) { throw 'IRIS-Anmeldeaufforderung fehlt.' }
                $seen += [string]::new($buffer,0,$read.Result)
            }
            $bytes = $utf8.GetBytes($value + [char]10)
            $inputStream.Write($bytes, 0, $bytes.Length)
            $inputStream.Flush()
        }
        # Never submit credentials as terminal commands on an OS-authenticated session.
        AnswerPrompt '(?:username|benutzername|benutzer)' '_SYSTEM'
        AnswerPrompt '(?:password|passwort|kennwort)' 'SYS'
    }
    # This runspace is private to one worker and one target. Never reconnect a lost transaction.
    $state = $global:NtuIrisSession
    if (!$state -or $state.Process.HasExited) { throw 'IRIS-Sitzung unterbrochen.' }
    $process = $state.Process
    $inputStream = $process.StandardInput.BaseStream
    $bytes = $utf8.GetBytes($scriptLine + [char]10)
    if (!$inputStream.WriteAsync($bytes,0,$bytes.Length).Wait(15000)) { throw 'Zeitüberschreitung bei der Übergabe an IRIS.' }
    $inputStream.Flush()

    $buffer = [char[]]::new(8192)
    $output = [Text.StringBuilder]::new()
    $level = $null
    $clock = [Diagnostics.Stopwatch]::StartNew()
    $timeout = $false
    while ($null -eq $level) {
        $remaining = 120000 - [int]$clock.ElapsedMilliseconds
        if ($remaining -le 0) { $timeout = $true; break }
        $read = $process.StandardOutput.ReadAsync($buffer,0,$buffer.Length)
        if (!$read.Wait($remaining)) { $timeout = $true; break }
        if (!$read.Result) { break }
        $offset = [Math]::Max(0,$output.Length - 80)
        [void]$output.Append($buffer,0,$read.Result)
        if ($output.ToString($offset,$output.Length-$offset) -match ($id + ':LEVEL:(\d+):END')) {
            $level = [int]$Matches[1]
        }
    }
    $text = $output.ToString()
    $errorText = ''
    if ($null -eq $level -and !$timeout) { [void]$process.WaitForExit(1000) }
    while ($state.ErrorRead.IsCompleted -and $state.ErrorRead.Result) {
        $errorText += [string]::new($state.ErrorBuffer,0,$state.ErrorRead.Result)
        $state.ErrorRead = $process.StandardError.ReadAsync($state.ErrorBuffer,0,$state.ErrorBuffer.Length)
    }
    if ($null -ne $level) { $text = $text.Substring(0,$text.IndexOf($id + ':LEVEL:', [StringComparison]::Ordinal)) }
    $start = $text.IndexOf($begin, [StringComparison]::Ordinal)
    if ($start -ge 0) { $text = $text.Substring($start + $begin.Length) }
    $failure = $text.IndexOf($failed, [StringComparison]::Ordinal)
    $end = $text.IndexOf($ok, [StringComparison]::Ordinal)
    if ($failure -ge 0) {
        $errorText = $text.Substring($failure + $failed.Length) + [Environment]::NewLine + $errorText
        $text = $text.Substring(0,$failure)
    } elseif ($end -ge 0) { $text = $text.Substring(0,$end) }
    if ($timeout) { $errorText += 'Zeitüberschreitung nach 120 Sekunden. Ausführungsstand prüfen.' }
    elseif ($null -eq $level) {
        $errorText += 'IRIS-Sitzung unerwartet beendet.'
        if ($process.HasExited) { $errorText += " IRIS-Exitcode: $($process.ExitCode)" }
    }
    elseif ($failure -lt 0 -and ($start -lt 0 -or $end -lt 0)) { $errorText += 'Keine Abschlussmeldung von IRIS.' }
    if ($start -lt 0) { $text = $text -replace '(?m)^SYS\r?$', '***' }
    if ($errorText -match '<ROLLFAIL>') {
        $errorText = $errorText.TrimEnd() + [Environment]::NewLine +
            'Rollback fehlgeschlagen. Änderungen können trotz $TLEVEL=0 bestehen bleiben. Daten und messages.log der betroffenen IRIS-Instanz prüfen.'
    }
    [pscustomobject]@{ Success=($failure -lt 0 -and !$errorText.Trim()); Output=$text; Error=$errorText.Trim(); Level=$level }
}

function CloseIrisTerminal {
    $state = Get-Variable NtuIrisSession -Scope Global -ValueOnly -ErrorAction SilentlyContinue
    if (!$state) { return }
    Remove-Variable NtuIrisSession -Scope Global
    $process = $state.Process
    try {
        if ($state.Started -and !$process.HasExited) {
            $process.StandardInput.WriteLine('trollback:$tlevel  halt')
            $process.StandardInput.Close()
            [void]$process.WaitForExit(3000)
        }
    } finally {
        if ($state.Started -and !$process.HasExited) { $process.Kill() }
        $process.Dispose()
    }
}
