# Execution is local on the operator PC. Only authenticated PS remoting actions run on hosts.
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)
[Console]::InputEncoding = [System.Text.UTF8Encoding]::new($false)

function Emit([object]$message) {
    # WinRM returns deserialized PSCustomObject results as well as hashtables.
    # Both carry the same JSON protocol; neither needs a dictionary conversion.
    [Console]::Out.WriteLine(($message | ConvertTo-Json -Compress -Depth 12))
    [Console]::Out.Flush()
}

function Progress([string]$phase, [string]$message, [Nullable[int]]$percent = $null, [Nullable[int]]$componentPercent = $null) {
    Emit @{ Event='progress'; Phase=$phase; Message=$message; ProgressPercent=$percent; ComponentProgressPercent=$componentPercent }
}

function TestLocalSession($session) {
    return $null -ne $session -and $null -ne $session.PSObject.Properties['NovaTouchLocal'] -and [bool]$session.NovaTouchLocal
}

function AssertLocalUpdateAccess {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = New-Object Security.Principal.WindowsPrincipal($identity)
    if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'Lokale Updates benötigen Administratorrechte. NovaTouchUpdater bitte als Administrator starten.' }
}

function InvokeWorkerCommand {
    [CmdletBinding()]
    param($Session, [scriptblock]$ScriptBlock, [object[]]$ArgumentList = @())
    if (TestLocalSession $Session) { & $ScriptBlock @ArgumentList }
    else { Invoke-Command -Session $Session -ScriptBlock $ScriptBlock -ArgumentList $ArgumentList -ErrorAction $ErrorActionPreference }
}

function NewRemotePackageStage($session) {
    InvokeWorkerCommand -Session $session -ScriptBlock {
        $base = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\')
        $path = Join-Path $base ('.ntu-' + [guid]::NewGuid().ToString('N'))
        [void][IO.Directory]::CreateDirectory($path)
        [pscustomobject]@{ Path=$path; Base=$base }
    }
}

function RemoveRemotePackageStage($session, $stage) {
    InvokeWorkerCommand -Session $session -ArgumentList ([string]$stage.Path), ([string]$stage.Base) -ScriptBlock {
        param([string]$path, [string]$base)
        $allowed = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\')
        $full = [IO.Path]::GetFullPath($path)
        if ($base -ine $allowed -or [IO.Path]::GetDirectoryName($full) -ine $allowed -or
            [IO.Path]::GetFileName($full) -notmatch '^\.ntu-[a-f0-9]{32}$') {
            throw 'Ungültiger temporärer Remote-Paketpfad.'
        }
        if (-not [IO.Directory]::Exists($full)) { return }
        if (([IO.File]::GetAttributes($full) -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
            throw 'Temporärer Remote-Paketpfad ist eine Verknüpfung.'
        }
        Remove-Item -LiteralPath $full -Recurse -Force -ErrorAction Stop
    } | Out-Null
}

function NewUploadPipeline($session, [string]$localFile, [string]$remoteFile) {
    $pipeline = [Management.Automation.PowerShell]::Create()
    try {
        [void]$pipeline.AddScript('$ProgressPreference = ''Continue''').AddStatement()
        [void]$pipeline.AddCommand('Copy-Item')
        [void]$pipeline.AddParameter('LiteralPath', $localFile)
        [void]$pipeline.AddParameter('Destination', $remoteFile)
        [void]$pipeline.AddParameter('ToSession', $session)
        [void]$pipeline.AddParameter('Force', $true)
        [void]$pipeline.AddParameter('ErrorAction', 'Stop')
        return $pipeline
    }
    catch { $pipeline.Dispose(); throw }
}

function CopyRemoteFileWithProgress($session, [string]$localFile, [string]$remoteFile, [string]$label) {
    if (TestLocalSession $session) {
        $sourcePath = [IO.Path]::GetFullPath($localFile)
        $targetPath = [IO.Path]::GetFullPath($remoteFile)
        if ($sourcePath.Equals($targetPath, [StringComparison]::OrdinalIgnoreCase)) { return }
        [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($targetPath))
        $source = [IO.File]::OpenRead($sourcePath)
        $target = $null
        try {
            $target = [IO.File]::Create($targetPath)
            $buffer = New-Object byte[] (1024 * 1024)
            $copied = 0L; $clock = [Diagnostics.Stopwatch]::StartNew()
            Progress 'Lokales Kopieren' "$label : $([IO.Path]::GetFileName($localFile))" 0
            while (($read = $source.Read($buffer, 0, $buffer.Length)) -gt 0) {
                $target.Write($buffer, 0, $read); $copied += $read
                if ($clock.ElapsedMilliseconds -ge 200) {
                    Progress 'Lokales Kopieren' "$label : $copied / $($source.Length) Bytes" ([int][Math]::Min(99, 100.0 * $copied / [Math]::Max(1, $source.Length)))
                    $clock.Restart()
                }
            }
        } finally { if ($null -ne $target) { $target.Dispose() }; $source.Dispose() }
        return
    }
    function PublishUploadProgress($pipeline, $state, [string]$message, [bool]$flush) {
        # Copy-Item reports progress after sending data blocks. Read its progress
        # stream without opening another remote session or changing the transfer.
        foreach ($record in $pipeline.Streams.Progress.ReadAll()) {
            if ($record.PercentComplete -ge 0) {
                $state.Pending = [Math]::Max($state.Pending, [Math]::Min(99, $record.PercentComplete))
            }
        }
        if ($state.Pending -gt $state.Published -and ($flush -or $state.Timer.ElapsedMilliseconds -ge 200)) {
            Progress 'Übertragung' $message $state.Pending
            $state.Published = $state.Pending
            $state.Timer.Restart()
        }
    }
    $message = "$label : $([IO.Path]::GetFileName($localFile)) wird hochgeladen nach $remoteFile"
    Progress 'Übertragung' $message 0
    $pipeline = $null
    $operation = $null
    $state = [pscustomobject]@{ Pending=0; Published=0; Timer=[Diagnostics.Stopwatch]::StartNew() }
    try {
        $pipeline = NewUploadPipeline $session $localFile $remoteFile
        $operation = $pipeline.BeginInvoke()
        while (-not $operation.IsCompleted) {
            PublishUploadProgress $pipeline $state $message $false
            [void]$operation.AsyncWaitHandle.WaitOne(100)
        }
        $null = $pipeline.EndInvoke($operation)
        if ($pipeline.HadErrors) { throw ($pipeline.Streams.Error | Out-String).Trim() }
        PublishUploadProgress $pipeline $state $message $true
        # 100% is emitted by the caller only after the remote SHA256 check.
        Progress 'Übertragung' ("$label : $([IO.Path]::GetFileName($localFile)) hochgeladen; Prüfsumme wird geprüft") 99
    }
    finally {
        if ($null -ne $pipeline) { $pipeline.Dispose() }
        if ($null -ne $operation) { $operation.AsyncWaitHandle.Close() }
    }
}

function GetUpdateTargets($request) {
    $targets=@{}
    foreach ($component in @(
        @{ Kind='payment'; Prefix='Payment'; Label='Payment' },
        @{ Kind='fiscal'; Prefix='Fiscal'; Label='Fiscal' },
        @{ Kind='serversuite'; Prefix='ServerSuite'; Label='Server-Suite' }
    )) {
        $zipProperty=$request.PSObject.Properties[$component.Prefix + 'Zip']
        if ($component.Kind -eq 'serversuite' -and $null -ne $request.PSObject.Properties['ServerSuiteSetup'] -and $request.ServerSuiteSetup) {
            $zipProperty=$request.PSObject.Properties['ServerSuiteSetup']
        }
        if ($null -eq $zipProperty -or [string]::IsNullOrWhiteSpace([string]$zipProperty.Value)) { continue }
        $versionProperty=$request.PSObject.Properties[$component.Prefix + 'Version']
        if ($null -eq $versionProperty -or [string]::IsNullOrWhiteSpace([string]$versionProperty.Value)) { throw "$($component.Label)-ZIP ausgewählt, aber Zielversion fehlt." }
        $targets[$component.Kind]=[string]$versionProperty.Value
    }
    if ($targets.Count -eq 0) { throw 'Kein Update-Paket ausgewählt.' }
    return $targets
}

function ReadInventory {
    function KitchenMonitorInfo([string]$appsDirectory) {
        $directory=[IO.Path]::Combine($appsDirectory,'nt3-kitchen-display')
        $info=[pscustomobject]@{Version='Nicht installiert';Directory=$directory;Error=''}
        try {
            try { $attributes=[IO.File]::GetAttributes($directory) }
            catch [IO.DirectoryNotFoundException] { return $info }
            catch [IO.FileNotFoundException] { return $info }
            $info.Version='Version unbekannt'
            if (($attributes -band [IO.FileAttributes]::Directory) -eq 0) { throw 'Der KSM-Pfad ist kein Ordner.' }
            $metadata=[IO.File]::ReadAllText([IO.Path]::Combine($directory,'version.json')) | ConvertFrom-Json -ErrorAction Stop
            if ($null -eq $metadata -or $metadata -is [array]) { throw 'Ungültige version.json.' }
            $version=$metadata.PSObject.Properties['version']
            if ($null -eq $version -or $version.Value -isnot [string] -or [string]::IsNullOrWhiteSpace($version.Value)) { throw 'Versionsangabe in version.json fehlt.' }
            $info.Version=$version.Value.Trim()
        } catch { $info.Version='Version unbekannt'; $info.Error=$_.Exception.Message }
        return $info
    }
    function OpenSuiteRegistry([string]$view) {
        [Microsoft.Win32.RegistryKey]::OpenBaseKey([Microsoft.Win32.RegistryHive]::LocalMachine, [Enum]::Parse([Microsoft.Win32.RegistryView],$view))
    }
    function SuiteDirectory([string]$exe) {
        # Used only for legacy services without an installation registry entry.
        if ($exe -notmatch '^[A-Za-z]:\\') { throw "Kein absoluter Windows-Dienstpfad: $exe" }
        $cursor = [IO.Path]::GetDirectoryName([IO.Path]::GetFullPath($exe))
        while ($cursor) {
            if ([IO.Path]::GetFileName($cursor.TrimEnd('\')) -ieq 'portable_python') {
                return [IO.Path]::Combine([IO.Path]::GetDirectoryName($cursor), 'apps\nt3-server-suite')
            }
            $cursor = [IO.Path]::GetDirectoryName($cursor.TrimEnd('\'))
        }
        throw "Kein Ordner portable_python im registrierten Dienst-EXE-Pfad: $exe"
    }
    function ServiceExecutable([string]$name) {
        $image=[Environment]::ExpandEnvironmentVariables([string](Get-ItemProperty -LiteralPath ('HKLM:\SYSTEM\CurrentControlSet\Services\'+$name) -Name ImagePath -ErrorAction Stop).ImagePath)
        if ($image -match '^\s*"([^"]+?\.exe)"' -or $image -match '^\s*(.+?\.exe)(?:\s|$)') { return $Matches[1] }
        throw "Executable-Pfad für $name nicht lesbar: $image"
    }
    $services = @(Get-Service -ErrorAction Stop | Where-Object {
        $_.Name -match '^nt\.(payment|fiscal)' -or $_.Name -match '^nt3_server_suite'
    })
    $registrations = @{}
    foreach ($view in $(if ([Environment]::Is64BitOperatingSystem) { @('Registry64','Registry32') } else { @('Registry32') })) {
        $registry=$null; $base=$null
        try {
            $registry=OpenSuiteRegistry $view
            $base=$registry.OpenSubKey('SOFTWARE\Novacom\novatouch3\server.suite',$false)
            if ($null -eq $base) { continue }
            foreach ($instance in $base.GetSubKeyNames()) {
                if (-not $instance -or $instance -match '["\r\n\x00\\/]') { throw 'Ungültiger Server-Suite-Instanzname in der Registry.' }
                $key=$base.OpenSubKey($instance,$false)
                try {
                    if ($null -eq $key) { throw "Server-Suite-Registry-Eintrag verschwunden: $instance" }
                    $root=[Environment]::ExpandEnvironmentVariables(([string]$key.GetValue('InstallDir','')).Trim().Trim('"'))
                    if ($root -notmatch '^[A-Za-z]:\\' -or $root -match '["\r\n\x00]') { throw "Ungültiger Registry-InstallDir für Server-Suite-Instanz '$instance': $root" }
                    $root=[IO.Path]::GetFullPath($root).TrimEnd('\')
                    if ($root.Length -le 3) { throw "Laufwerkswurzel ist kein Server-Suite-InstallDir: $instance" }
                    $name=if ($instance -ieq 'nt3_server_suite') { 'nt3_server_suite' } else { 'nt3_server_suite_'+$instance }
                    $version=([string]$key.GetValue('version','')).Trim()
                    if (-not $version) { $version='Version unbekannt' }
                    if ($registrations.ContainsKey($name)) {
                        if (-not $registrations[$name].RegistryInstallDir.Equals($root,[StringComparison]::OrdinalIgnoreCase)) { throw "Widersprüchliche Registry-InstallDir für '$name' in 32-/64-Bit-Registry." }
                        continue # The native 64-bit installer registration has precedence.
                    }
                    $registrations[$name]=[pscustomobject]@{ Name=$name; Kind='serversuite'; State='Dienst fehlt'; StartType='Automatic'; ServiceExists=$false;
                        ExePath=''; InstallDir=([IO.Path]::Combine($root,'apps\nt3-server-suite')); ProductVersion=$version; FileVersion='';
                        RegistryInstance=$instance; RegistryInstallDir=$root; RegistryView=$view }
                } finally { if ($null -ne $key) { $key.Dispose() } }
            }
        } finally { if ($null -ne $base) { $base.Dispose() }; if ($null -ne $registry) { $registry.Dispose() } }
    }
    $inventory = @()
    foreach ($svc in $services) {
        $kind = if ($svc.Name -match '^nt\.payment') { 'payment' }
            elseif ($svc.Name -match '^nt\.fiscal') { 'fiscal' } else { 'serversuite' }
        if ($kind -eq 'serversuite' -and $registrations.ContainsKey($svc.Name)) {
            $registration=$registrations[$svc.Name]
            # The installer's registry root is authoritative even if a partial
            # update left a broken/obsolete service ImagePath behind.
            try { $registration.ExePath=ServiceExecutable $svc.Name } catch { $registration.ExePath='' }
            $registration.State=[string]$svc.Status; $registration.StartType=[string]$svc.StartType; $registration.ServiceExists=$true
            continue
        }
        $exe=ServiceExecutable $svc.Name
        $installDir = [IO.Path]::GetDirectoryName($exe)
        if ($kind -eq 'serversuite') {
            $installDir = SuiteDirectory $exe
            $productVersion = 'Version unbekannt'
            # Never use the Python/service executable's version as a fallback.
            $fileVersion = ''
        } else {
            $version = (Get-Item -LiteralPath $exe -ErrorAction Stop).VersionInfo
            $productVersion = [string]$version.ProductVersion
            $fileVersion = [string]$version.FileVersion
        }
        $inventory += [pscustomobject]@{
            Name = $svc.Name
            Kind = $kind
            State = [string]$svc.Status
            StartType = [string]$svc.StartType
            ExePath = $exe
            InstallDir = $installDir
            ProductVersion = $productVersion
            FileVersion = $fileVersion
            ServiceExists = $true
            RegistryInstance = if ($kind -eq 'serversuite' -and $svc.Name -ieq 'nt3_server_suite') { 'nt3_server_suite' }
                elseif ($kind -eq 'serversuite' -and $svc.Name -imatch '^nt3_server_suite_(.+)$') { $Matches[1] } else { '' }
            RegistryInstallDir = ''
            RegistryView = if ([Environment]::Is64BitOperatingSystem) { 'Registry64' } else { 'Registry32' }
        }
    }
    $inventory += @($registrations.Values | Sort-Object Name)
    $kitchenMonitors=@{}
    foreach ($suite in @($inventory | Where-Object Kind -eq 'serversuite')) {
        $appsDirectory=[IO.Path]::GetDirectoryName([string]$suite.InstallDir)
        if (-not $kitchenMonitors.ContainsKey($appsDirectory)) { $kitchenMonitors[$appsDirectory]=KitchenMonitorInfo $appsDirectory }
        $ksm=$kitchenMonitors[$appsDirectory]
        $suite | Add-Member -NotePropertyName KsmVersion -NotePropertyValue $ksm.Version -Force
        $suite | Add-Member -NotePropertyName KsmInstallDir -NotePropertyValue $ksm.Directory -Force
        $suite | Add-Member -NotePropertyName KsmError -NotePropertyValue $ksm.Error -Force
    }
    return $inventory
}

function ReadSoftwareInventory {
    $release = 0L
    foreach ($path in @(
        'HKLM:\SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full',
        'HKLM:\SOFTWARE\WOW6432Node\Microsoft\NET Framework Setup\NDP\v4\Full'
    )) {
        if (-not (Test-Path -LiteralPath $path -ErrorAction Stop)) { continue }
        $framework = Get-ItemProperty -LiteralPath $path -ErrorAction Stop
        if ($null -ne $framework.PSObject.Properties['Release']) {
            $release = [Math]::Max($release, [long]$framework.Release)
        }
    }

    $posFound = $false
    $posVersions = @()
    $programs = @()
    $programNames = @{ 'NovaTouch POS'='pos'; 'NovaTouch Control'='ntc'; 'NovaTouch Voucher'='ntv'; 'NovaTouch Orderman SOL'='oman' }
    foreach ($path in @(
        'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall',
        'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall'
    )) {
        if (-not (Test-Path -LiteralPath $path -ErrorAction Stop)) { continue }
        foreach ($key in Get-ChildItem -LiteralPath $path -ErrorAction Stop) {
            $program = Get-ItemProperty -LiteralPath $key.PSPath -ErrorAction Stop
            if ($null -eq $program.PSObject.Properties['DisplayName']) { continue }
            $displayName = (([string]$program.DisplayName).Trim() -replace '\s+', ' ')
            if (-not $programNames.ContainsKey($displayName)) { continue }
            $kind = $programNames[$displayName]
            $version = if ($null -ne $program.PSObject.Properties['DisplayVersion']) { ([string]$program.DisplayVersion).Trim() } else { '' }
            $code = if ($null -ne $key.PSObject.Properties['PSChildName']) { [string]$key.PSChildName } else { '' }
            $location = if ($null -ne $program.PSObject.Properties['InstallLocation']) { [string]$program.InstallLocation } else { '' }
            $icon = if ($null -ne $program.PSObject.Properties['DisplayIcon']) { [string]$program.DisplayIcon } else { '' }
            $exe = ''
            if ($icon -match '^\s*"([^"]+\.exe)"' -or $icon -match '^\s*(.+?\.exe)(?:,\s*-?\d+)?\s*$') { $exe = [Environment]::ExpandEnvironmentVariables($Matches[1]) }
            $programs += [pscustomobject]@{ Kind=$kind; DisplayName=$displayName; Version=$version; ProductCode=$code; InstallLocation=$location; ExecutablePath=$exe }
            if ($kind -eq 'pos') { $posFound = $true; if ($version) { $posVersions += $version } }
        }
    }

    # Release >= 528040 means .NET Framework 4.8 or later, including 4.8.1.
    # Cache database availability during the same inventory connection. The UI
    # releases each MSI upload only after that target's own installation step.
    $hasIris = $false
    foreach ($view in $(if ([Environment]::Is64BitOperatingSystem) { @('Registry64','Registry32') } else { @('Registry32') })) {
        $registry = $null; $configurations = $null
        try {
            $registry = [Microsoft.Win32.RegistryKey]::OpenBaseKey([Microsoft.Win32.RegistryHive]::LocalMachine, [Enum]::Parse([Microsoft.Win32.RegistryView], $view))
            $configurations = $registry.OpenSubKey('SOFTWARE\InterSystems\IRIS\Configurations', $false)
            if ($null -ne $configurations -and $configurations.SubKeyCount -gt 0) { $hasIris = $true }
        } catch { if (-not $hasIris) { $hasIris = $null } }
        finally { if ($null -ne $configurations) { $configurations.Dispose() }; if ($null -ne $registry) { $registry.Dispose() } }
    }
    # Reading uninstall entries avoids Win32_Product and its MSI repair side effects.
    [pscustomobject]@{
        HasIrisInstances = $hasIris
        DotNet48Installed = ($release -ge 528040)
        PosVersion = if ($posVersions.Count -gt 0) { ($posVersions | Sort-Object -Unique) -join ', ' }
            elseif ($posFound) { 'Version unbekannt' } else { 'Nicht installiert' }
        NtcVersion = if (@($programs | Where-Object Kind -eq 'ntc').Count -eq 0) { 'Nicht installiert' }
            else { (@($programs | Where-Object Kind -eq 'ntc' | ForEach-Object { if ($_.Version) { $_.Version } else { 'Version unbekannt' } }) | Sort-Object -Unique) -join ', ' }
        InstalledPrograms = @($programs)
    }
}

function Normalize-Version([string]$version) {
    if ([string]::IsNullOrWhiteSpace($version)) { return '' }
    $m = [regex]::Match($version, '\d+(?:\.\d+){1,3}')
    if ($m.Success) { return $m.Value }
    return $version.Trim()
}
function IsTargetVersion($svc, [string]$expected) {
    if ([string]::IsNullOrWhiteSpace($expected)) { throw 'Zielversion fehlt.' }
    $target = Normalize-Version $expected
    # Suite ProductVersion comes exclusively from the registry; FileVersion stays
    # empty. Payment/fiscal still use EXE ProductVersion, then FileVersion.
    $installed = if (-not [string]::IsNullOrWhiteSpace([string]$svc.ProductVersion)) {
        [string]$svc.ProductVersion
    } else {
        [string]$svc.FileVersion
    }
    $installedVersion = Normalize-Version $installed
    if ($svc.Kind -eq 'serversuite' -and $target -match '^\d+\.\d+\.\d+$') {
        return ($installedVersion -match ('^' + [regex]::Escape($target) + '(?:\.\d+)?$'))
    }
    return ($target -eq $installedVersion)
}

function SelectUpdateServices($services, $targets, [bool]$forceUpdate) {
    $pending = @()
    foreach ($svc in $services) {
        if (-not $targets.ContainsKey($svc.Kind)) { continue }
        if (-not $forceUpdate -and (IsTargetVersion $svc $targets[$svc.Kind]) -and
            ($svc.Kind -ne 'serversuite' -or $svc.StartType -eq 'Disabled' -or $svc.State -eq 'Running')) { continue }
        $pending += $svc
    }
    # An instance already on target may share its directory with an older one.
    # Stop and verify ALL suite services whenever any suite instance needs update.
    # A service that failed to start may already report the target version.
    # Repair only that instance; a genuine version update still includes all
    # suite instances because their deployment directories can be shared.
    if (@($pending | Where-Object { $_.Kind -eq 'serversuite' -and ($forceUpdate -or -not (IsTargetVersion $_ $targets[$_.Kind])) }).Count -gt 0) {
        $pending = @($pending | Where-Object Kind -ne 'serversuite') + @($services | Where-Object Kind -eq 'serversuite')
    }
    $pending
}

$software = $null
$script:databaseUploadedKinds = @()
$completedServiceNames = @(); $after = @()
try {
    $requestLine = [Console]::In.ReadLine()
    if ([string]::IsNullOrWhiteSpace($requestLine)) { throw 'Keine Anforderung erhalten.' }
    $req = $requestLine | ConvertFrom-Json
    $localExecution = $null -ne $req.PSObject.Properties['LocalExecution'] -and [bool]$req.LocalExecution
    if ($req.Action -eq 'compile-software-packages' -and $localExecution -and
        $null -ne $req.PSObject.Properties['SoftwareCompilationChild'] -and [bool]$req.SoftwareCompilationChild) {
        Emit (CompileSoftwarePackages @($req.DatabaseTargets))
        exit 0
    }
    if ($req.Action -eq 'import-servicepacks') {
        AssertServicePackFiles @($req.ServicePackFiles)
        if ($localExecution) {
            Emit (ImportServicePacks @($req.ServicePackFiles) @($req.DatabaseTargets) ([string]$req.DatabaseProviderDirectory))
            exit 0
        }
    }
    if ($req.Action -in @('database-upload-plan','publish-msi-stream')) {
        if (-not $localExecution) { throw 'Interne Datenbank-Aktion nur auf dem ausführenden Rechner erlaubt.' }
        if ($req.Action -eq 'database-upload-plan') {
            $plan = @(GetSoftwareDatabaseRemotePlan @($req.MsiPackages) @($req.DatabaseTargets) ([string]$req.DatabaseProviderDirectory))
            Emit @{ Event='result'; Success=$true; DatabasePlan=$plan; Services=@() }
        } else { PublishStreamedSoftwarePackages @($req.MsiPackages) @($req.DatabasePlan) ([string]$req.DatabaseProviderDirectory) ([int]$req.DatabaseUploadParallelism) }
        exit 0
    }
    if ($req.Action -eq 'publish-msi-packages' -and $localExecution) {
        if ($null -eq $req.PSObject.Properties['DatabaseTargets'] -or @($req.DatabaseTargets).Count -eq 0) { throw 'Lokale IRIS-Konfiguration für zzzSoftware fehlt.' }
        if ($null -eq $req.PSObject.Properties['DatabaseProviderDirectory']) { throw 'Der mitgelieferte IRIS-Provider fehlt.' }
        $databaseParallelism = if ($null -ne $req.PSObject.Properties['DatabaseUploadParallelism']) { [int]$req.DatabaseUploadParallelism } else { 8 }
        PublishLocalIrisSoftwarePackages @($req.MsiPackages) @($req.DatabaseTargets) ([string]$req.DatabaseProviderDirectory) $databaseParallelism
        exit 0
    }
    if ($req.Action -eq 'publish-msi-packages' -and @($req.MsiPackages).Count -eq 0) { throw 'Keine MSI-Pakete für zzzSoftware ausgewählt.' }
    if ($req.Action -eq 'update' -and
        $null -ne $req.PSObject.Properties['MsiPackages'] -and @($req.MsiPackages).Count -gt 0 -and
        ($null -eq $req.PSObject.Properties['MsiPackage'] -or $null -eq $req.MsiPackage)) {
        throw 'MSI-Updates müssen einzeln als eigene Installationsschritte ausgeführt werden.'
    }
    if ($req.Action -eq 'stage-packages' -and -not $localExecution) { throw 'Die vollständige Paketbereitstellung ist nur für LOCALHOST vorgesehen.' }
    $requestedPath = if ($null -ne $req.PSObject.Properties['RemoteInstallPath']) { [string]$req.RemoteInstallPath } else { '' }
    $skipRemotePackageCopy = -not $localExecution -and $null -ne $req.PSObject.Properties['SkipRemotePackageCopy'] -and [bool]$req.SkipRemotePackageCopy
    $skipLocalPackageCopy = $localExecution -and ([string]::IsNullOrWhiteSpace($requestedPath) -or
        ($null -ne $req.PSObject.Properties['SkipLocalPackageCopy'] -and [bool]$req.SkipLocalPackageCopy))
    if (-not $localExecution -and $req.Action -eq 'publish-msi-packages') {
        $skipLocalPackageCopy = $skipRemotePackageCopy -or ($null -ne $req.PSObject.Properties['SkipLocalPackageCopy'] -and [bool]$req.SkipLocalPackageCopy)
    }
    $req | Add-Member -NotePropertyName SkipLocalPackageCopy -NotePropertyValue $skipLocalPackageCopy -Force
    if (-not $localExecution -and [string]::IsNullOrWhiteSpace($requestedPath)) {
        $req | Add-Member -NotePropertyName RemoteInstallPath -NotePropertyValue 'C:\install\Novacom' -Force
    }
    if ($req.Action -eq 'stage-packages' -and $skipLocalPackageCopy) {
        Emit @{ Event='result'; Success=$true; Changed=$false; Message='Lokale Paketquellen werden direkt verwendet; keine zusätzliche Kopie.'; Services=@() }
        exit 0
    }
    $sessionOptions = if ($localExecution) { $null } else { New-PSSessionOption -OpenTimeout 15000 -OperationTimeout 180000 }
    $sessionArgs = @{
        ComputerName = [string]$req.Host
        Port = 5985
        SessionOption = $sessionOptions
        ErrorAction = 'Stop'
    }
    if ([bool]$req.UseSsl) {
        $httpsPort = 5986
        if ($null -ne $req.PSObject.Properties['HttpsPort']) { $httpsPort = [int]$req.HttpsPort }
        if ($httpsPort -lt 1 -or $httpsPort -gt 65535) { throw 'HTTPS-Port muss zwischen 1 und 65535 liegen.' }
        $sessionArgs.UseSSL = $true
        $sessionArgs.Port = $httpsPort
    }
    if (-not [string]::IsNullOrWhiteSpace([string]$req.Username)) {
        $secure = ConvertTo-SecureString -String ([string]$req.Password) -AsPlainText -Force
        $sessionArgs.Credential = New-Object System.Management.Automation.PSCredential([string]$req.Username, $secure)
    }

    if (-not $localExecution) { Progress 'Verbindung' 'WinRM-Verbindung wird aufgebaut' }
    $session = $null
    $remotePackageStage = $null
    try {
        $session = if ($localExecution) { [pscustomobject]@{ NovaTouchLocal=$true } } else { New-PSSession @sessionArgs }
        if ($req.Action -eq 'collect-logs') { Emit (CollectHostLogs $req $session); exit 0 }
        if ($req.Action -in @('payment-list','payment-read','payment-save')) {
            $paymentArgs = @($req.Action,$req.PaymentService,$req.PaymentFile,$req.PaymentHash,$req.PaymentContent,$req.PaymentProviderHash)
            $response = InvokeWorkerCommand -Session $session -ScriptBlock ${function:InvokePaymentConfig} -ArgumentList $paymentArgs
            Emit $response
            exit 0
        }
        if ($req.Action -eq 'compile-software-packages') { Emit (InvokeSoftwareCompilation $req $session $PSCommandPath); exit 0 }
        if ($req.Action -eq 'import-servicepacks') { Emit (ImportRemoteServicePacks $req $session $PSCommandPath); exit 0 }
        if ($req.Action -in @('database-inventory','iris-terminal')) {
            $script = 'function ReadSoftwareIrisRegistrations {' + ${function:ReadSoftwareIrisRegistrations}.ToString() + '}; function ReadSoftwareIrisInventory {' + ${function:ReadSoftwareIrisInventory}.ToString() + '}; '
            if ($req.Action -eq 'iris-terminal') {
                $block = [scriptblock]::Create($script + '& {' + ${function:InvokeIrisTerminal}.ToString() + '} @args')
                $first = $true
                $code = $req.ObjectScript
                try {
                    while ($null -ne $code) {
                        $response = InvokeWorkerCommand -Session $session -ScriptBlock $block -ArgumentList $req.IrisInstance,$req.IrisNamespace,$code,$first -ErrorAction Stop
                        Emit @{ Event='result'; Success=$response.Success; TerminalOutput=$response.Output; Error=$response.Error; TransactionLevel=$response.Level; Services=@() }
                        if ($null -eq $response.Level) { break }
                        $first = $false
                        $next = [Console]::In.ReadLine()
                        if ($null -eq $next) { break }
                        $code = ($next | ConvertFrom-Json).ObjectScript
                    }
                } finally {
                    InvokeWorkerCommand -Session $session -ScriptBlock ${function:CloseIrisTerminal} -ErrorAction SilentlyContinue
                }
                exit 0
            }
            $script += 'ReadSoftwareIrisInventory'
            $instances = @(InvokeWorkerCommand -Session $session -ScriptBlock ([scriptblock]::Create($script)) -ErrorAction Stop)
            Emit @{ Event='result'; Success=$true; IrisInstances=$instances; Services=@(); Message='IRIS-Instanzen und Namespaces ermittelt.' }
            exit 0
        }
        if ($req.Action -eq 'publish-msi-packages') { Emit (PublishRemoteSoftwarePackages $req $session $PSCommandPath); exit 0 }
        if ($req.Action -eq 'probe') {
            Emit @{ Event='result'; Success=$true; Message=$(if ($localExecution) { 'Lokaler Zugriff bereit' } else { 'WinRM erreichbar und Anmeldung erfolgreich' }); Services=@() }
            exit 0
        }
        if ($req.Action -in @('check-upload-directory','clean-upload-directory')) {
            $clean=$req.Action -eq 'clean-upload-directory'
            $forUpdate=$null -ne $req.PSObject.Properties['CheckUpdateUpload'] -and [bool]$req.CheckUpdateUpload
            if ($forUpdate -and $skipRemotePackageCopy) {
                Emit @{ Event='result'; Success=$true; UploadRequired=$false; Changed=$false; Message='Temporäre Remote-Paketverwendung; Zielordner bleibt unberührt'; Services=@() }
                exit 0
            }
            if ($forUpdate) {
                $uploadRequired=$false
                if (-not [bool]$req.SkipZipTransfer) {
                    if ($req.PaymentZip -or $req.FiscalZip -or $req.ServerSuiteZip -or
                        ($null -ne $req.PSObject.Properties['ServerSuiteSetup'] -and $req.ServerSuiteSetup)) {
                        $inventory=@(InvokeWorkerCommand -Session $session -ScriptBlock ${function:ReadInventory} -ErrorAction Stop)
                        $checkTargets=GetUpdateTargets $req
                        $force=($null -ne $req.PSObject.Properties['ForceUpdate'] -and [bool]$req.ForceUpdate) -or
                            ($null -ne $req.PSObject.Properties['RetryUpdate'] -and [bool]$req.RetryUpdate)
                        $uploadRequired=@(SelectUpdateServices $inventory $checkTargets $force).Count -gt 0
                    }
                    if ($null -ne $req.PSObject.Properties['MsiPackages'] -and @($req.MsiPackages).Count -gt 0) {
                        $software = InvokeWorkerCommand -Session $session -ScriptBlock ${function:ReadSoftwareInventory} -ErrorAction Stop
                        foreach ($package in $req.MsiPackages) {
                            try { if ((GetMsiUpdateDecision @($software.InstalledPrograms) $package).Install) { $uploadRequired = $true } }
                            catch { Progress 'MSI-Vorprüfung' ($package.ProductName + ': ' + $_.Exception.Message + '. Wird im Update für diese Komponente gemeldet.') }
                        }
                    }
                }
                if (-not $uploadRequired) {
                    Emit @{ Event='result'; Success=$true; UploadRequired=$false; Changed=$false; Message='Kein Update-Upload erforderlich'; Services=@() }
                    exit 0
                }
            }
            $snapshot=''
            if ($null -ne $req.PSObject.Properties['ExpectedDirectorySnapshot']) { $snapshot=[string]$req.ExpectedDirectorySnapshot }
            Progress 'Uploadziel' $(if ($clean) { 'Bestätigten Uploadordner bereinigen' } else { 'Inhalt des Uploadordners prüfen' })
            $directory=InvokeWorkerCommand -Session $session -ArgumentList ([string]$req.RemoteInstallPath), $clean, $snapshot -ErrorAction Stop -ScriptBlock ${function:ManageUploadDirectory}
            Emit @{ Event='result'; Success=$true; UploadRequired=$true; UploadDirectory=$directory; Changed=$directory.Cleaned;
                Message=$(if ($clean) { 'Uploadordner bereinigt' } else { 'Uploadordner geprüft' }); Services=@() }
            exit 0
        }
        if ($req.Action -in @('transfer','stage-packages')) {
            $remotePath = [string]$req.RemoteInstallPath
            if ([string]::IsNullOrWhiteSpace($remotePath)) { throw 'RemoteInstallPath wurde nicht übergeben.' }
            $remoteInfo = InvokeWorkerCommand -Session $session -ArgumentList $remotePath -ErrorAction Stop -ScriptBlock {
                param([string]$dir)
                $computer = [Environment]::MachineName
                $account = [Security.Principal.WindowsIdentity]::GetCurrent().Name
                try {
                    if ($dir -notmatch '^[A-Za-z]:\\') { throw "Ungueltiger absoluter Windows-Zielpfad: $dir" }
                    $fullPath = [IO.Path]::GetFullPath($dir)
                    $driveRoot = [IO.Path]::GetPathRoot($fullPath)
                    if (-not [IO.Directory]::Exists($driveRoot)) { throw "Laufwerk nicht verfuegbar: $driveRoot" }
                    [void][IO.Directory]::CreateDirectory($fullPath)
                    if (-not [IO.Directory]::Exists($fullPath)) { throw "Zielordner konnte nicht erstellt werden: $fullPath" }
                    [pscustomobject]@{ ComputerName = $computer; Account = $account; Directory = $fullPath }
                }
                catch {
                    throw "Remote-Zielordner konnte nicht erstellt/verifiziert werden auf ${computer} (${account}), Pfad '${dir}': $($_.Exception.Message)"
                }
            }
            $remoteHost = [string]$remoteInfo.ComputerName
            $remotePath = [string]$remoteInfo.Directory
            $files = @($req.TransferFiles)
            if ($files.Count -eq 0) { throw 'Keine Dateien zur Übertragung angegeben.' }
            $copied = 0
            $verified = 0
            $readTransferHash = {
                param([string]$path, [bool]$required)
                if (-not [IO.File]::Exists($path)) {
                    if ($required) { throw "Datei fehlt nach der Übertragung: $path" }
                    return ''
                }
                $source = [IO.File]::OpenRead($path)
                $sha = [Security.Cryptography.SHA256]::Create()
                try { [BitConverter]::ToString($sha.ComputeHash($source)).Replace('-', '') }
                finally { $sha.Dispose(); $source.Dispose() }
            }
            foreach ($file in $files) {
                $localFile = [string]$file.LocalPath
                $expectedHash = [string]$file.Sha256
                if (-not (Test-Path -LiteralPath $localFile -PathType Leaf)) { throw "Lokale Datei fehlt auf dem Updater-PC: $localFile" }
                if ([string]::IsNullOrWhiteSpace($expectedHash)) { throw "SHA256-Pruefsumme fehlt fuer $localFile" }
                $relative = Split-Path -Path $localFile -Leaf
                if ($null -ne $file.PSObject.Properties['RelativePath'] -and -not [string]::IsNullOrWhiteSpace([string]$file.RelativePath)) { $relative = ([string]$file.RelativePath).Replace('/', '\') }
                if ([IO.Path]::IsPathRooted($relative) -or $relative.Contains(':')) { throw "Ungültiger Paketpfad: $relative" }
                $remoteFile = [IO.Path]::GetFullPath((Join-Path $remotePath $relative))
                if (-not $remoteFile.StartsWith($remotePath.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase)) { throw "Paketpfad verlässt den Zielordner: $relative" }
                $fileLabel = "Datei $($verified + 1)/$($files.Count)"
                Progress 'Übertragung' ("$fileLabel : Prüfe $([IO.Path]::GetFileName($localFile))") 0
                $remoteHash = InvokeWorkerCommand -Session $session -ArgumentList $remoteFile, $false -ErrorAction Stop -ScriptBlock $readTransferHash
                if ($remoteHash -ne $expectedHash) {
                    try {
                        InvokeWorkerCommand -Session $session -ArgumentList ([IO.Path]::GetDirectoryName($remoteFile)) -ScriptBlock { param($directory) [void][IO.Directory]::CreateDirectory($directory) } -ErrorAction Stop
                        CopyRemoteFileWithProgress $session $localFile $remoteFile $fileLabel
                    }
                    catch {
                        throw "Dateiübertragung fehlgeschlagen ($remoteHost; $remoteFile): $($_.Exception.Message)"
                    }
                    $remoteHash = InvokeWorkerCommand -Session $session -ArgumentList $remoteFile, $true -ErrorAction Stop -ScriptBlock $readTransferHash
                    if ($remoteHash -ne $expectedHash) { throw "SHA256-Pruefung nach der Übertragung fehlgeschlagen ($remoteHost; $remoteFile)" }
                    $copied++
                }
                $verified++
                Progress 'Übertragung' ("Datei verifiziert: $remoteHost : $remoteFile ($verified/$($files.Count) Dateien fertig)") 100
            }
            Emit @{ Event='result'; Success=$true; Message="$($files.Count) Datei(en) geprüft; $copied übertragen; keine Installation ausgeführt."; Changed=($copied -gt 0); Services=@() }
            exit 0
        }

        if ($req.Action -eq 'scan') {
            Progress 'Softwareprüfung' '.NET Framework 4.8 und NovaTouch POS werden geprüft'
            $software = InvokeWorkerCommand -Session $session -ScriptBlock ${function:ReadSoftwareInventory} -ErrorAction Stop
        }
        if ($req.Action -eq 'update' -and $null -ne $req.PSObject.Properties['MsiPackage'] -and $null -ne $req.MsiPackage) {
            if ($skipRemotePackageCopy) {
                $remotePackageStage = NewRemotePackageStage $session
                $req.RemoteInstallPath = [string]$remotePackageStage.Path
                $req.SkipZipTransfer = $false
                Progress 'Pakete vorbereiten' 'Remote-MSI nur temporär für die Installation bereitstellen; Zielordner bleibt unberührt'
            }
            Emit (InvokeMsiPackageUpdate $req $session)
            exit 0
        }
        Progress 'Versionen' 'Dienste und installierte Versionen werden ausgelesen'
        $services = @(InvokeWorkerCommand -Session $session -ScriptBlock ${function:ReadInventory} -ErrorAction Stop)
        if ($req.Action -eq 'scan') {
            $registers = InvokePosRegisterLookup $session $req $software.InstalledPrograms
            Emit @{ Event='result'; Success=$true; Message='Versionen und Software geprüft'; Services=$services;
                Rk=$registers.Rk; RkHint=$registers.RkHint;
                DotNet48Installed=$software.DotNet48Installed; PosVersion=$software.PosVersion; NtcVersion=$software.NtcVersion; InstalledPrograms=@($software.InstalledPrograms);
                HasIrisInstances=$(if ($null -ne $software.PSObject.Properties['HasIrisInstances']) { $software.HasIrisInstances } else { $null }) }
            exit 0
        }
        if ($req.Action -ne 'update') { throw ('Unbekannte Aktion: ' + $req.Action) }

        # Nur Komponenten mit explizit gewaehlter ZIP und Zielversion koennen aktualisiert werden.
        $targets = GetUpdateTargets $req

        # Force Update setzt ausschliesslich den IST-/Zielversionsvergleich ausser Kraft.
        # Komponenten ohne ausgewaehltes ZIP bleiben IMMER unangetastet.
        $forceUpdate = $false
        if ($null -ne $req.PSObject.Properties['ForceUpdate']) {
            $forceUpdate = [bool]$req.ForceUpdate
        }
        if ($forceUpdate) {
            Progress 'Force Update' 'Versionsvergleich übersprungen; nur ausgewählte Komponenten werden aktualisiert'
        }
        $retryUpdate = $null -ne $req.PSObject.Properties['RetryUpdate'] -and [bool]$req.RetryUpdate
        if ($retryUpdate) {
            Progress 'Wiederholung' 'Nur die fehlgeschlagene Komponente wird erneut vollständig installiert und verifiziert'
        }

        # Filter VOR ZIP-Uebertragung, Entpacken und jeglichem Dienst-Stopp.
        $pending = @(SelectUpdateServices $services $targets ($forceUpdate -or $retryUpdate))
        if ($null -ne $req.PSObject.Properties['CompletedServiceNames']) {
            $pending = @($pending | Where-Object { $_.Name -notin @($req.CompletedServiceNames) })
        }
        $suiteInstances = @($pending | Where-Object Kind -eq 'serversuite')
        if ($suiteInstances.Count -gt 0) {
            Progress 'Server-Suite-Instanzen' ("Alle $($suiteInstances.Count) erkannten Instanzen werden berücksichtigt.")
            foreach ($instance in $suiteInstances) {
                Progress 'Instanz vorgesehen' ("$($instance.Name): Dienst-EXE=$($instance.ExePath); Suite=$($instance.InstallDir)")
            }
        }
        if ($pending.Count -eq 0) {
            $noneInstalled = @($services | Where-Object { $targets.ContainsKey($_.Kind) }).Count -eq 0
            Emit @{ Event='result'; Success=$true; Message=$(if ($noneInstalled) { 'Keine ausgewählten Dienste installiert - übersprungen' } else { 'Bereits auf Zielversion' }); Services=$services; Changed=$false; Skipped=$noneInstalled }
            exit 0
        }
        if ($localExecution) { AssertLocalUpdateAccess }

        if ($skipRemotePackageCopy) {
            $remotePackageStage = NewRemotePackageStage $session
            $req.RemoteInstallPath = [string]$remotePackageStage.Path
            # Temporary packages take precedence over reuse of persistent client files.
            $req.SkipZipTransfer = $false
            Progress 'Pakete vorbereiten' 'Remote-Pakete nur temporär für die Installation bereitstellen; keine Kopie im eingestellten Zielverzeichnis'
        }

        if ($null -ne $req.PSObject.Properties['ServerSuiteSetup'] -and $req.ServerSuiteSetup) {
            if ($targets.Count -ne 1 -or $req.ServerSuiteZip) { throw 'Server-Suite-Setup muss als separate Komponente ausgeführt werden.' }
            $setupResult = InvokeServerSuiteSetupUpdate $req $session $pending $services
            Emit $setupResult
            if ($setupResult.Success) { exit 0 } else { exit 1 }
        }

        $skipZipTransfer = -not $localExecution -and [bool]$req.SkipZipTransfer
        if ($skipLocalPackageCopy) {
            Progress 'Paketquelle prüfen' 'Lokale ZIP-Quellen werden direkt geprüft; keine zusätzliche Paketkopie'
        } elseif ($skipZipTransfer) {
            Progress 'ZIP-Prüfung' 'Vorhandene ZIP-Dateien auf dem Host werden geprüft; Übertragung ist deaktiviert'
        } else {
            Progress 'Übertragung' 'ZIP-Dateien werden auf den Host übertragen und geprüft'
        }
        $remotePath = if ($skipLocalPackageCopy) { [IO.Path]::GetTempPath() } else { [string]$req.RemoteInstallPath }
        if ([string]::IsNullOrWhiteSpace($remotePath)) { throw 'RemoteInstallPath wurde nicht übergeben.' }

        # Verzeichnis im Dateisystem des Hosts der bestehenden WinRM-Session anlegen.
        # System.IO umgeht eine moegliche falsche Provider-/Test-Path-Aufloesung.
        $remoteInfo = InvokeWorkerCommand -Session $session -ArgumentList $remotePath -ErrorAction Stop -ScriptBlock {
            param([string]$dir)
            $computer = [Environment]::MachineName
            $account = [Security.Principal.WindowsIdentity]::GetCurrent().Name
            try {
                if ($dir -notmatch '^[A-Za-z]:\\') { throw "Ungueltiger absoluter Windows-Zielpfad: $dir" }
                $fullPath = [IO.Path]::GetFullPath($dir)
                $driveRoot = [IO.Path]::GetPathRoot($fullPath)
                if (-not [IO.Directory]::Exists($driveRoot)) {
                    throw "Laufwerk nicht verfuegbar: $driveRoot"
                }
                [void][IO.Directory]::CreateDirectory($fullPath)
                if (-not [IO.Directory]::Exists($fullPath)) {
                    throw "CreateDirectory lieferte keinen Fehler, aber der Ordner existiert nicht: $fullPath"
                }
                [pscustomobject]@{ ComputerName = $computer; Account = $account; Directory = $fullPath }
            }
            catch {
                throw "Remote-Ordner konnte nicht erstellt/verifiziert werden auf ${computer} (${account}), Pfad '${dir}': $($_.Exception.Message)"
            }
        }
        $remoteHost = [string]$remoteInfo.ComputerName
        $remotePath = [string]$remoteInfo.Directory
        if ($skipLocalPackageCopy) { Progress 'Pakete vorbereiten' 'Gewählte Quellen direkt verwenden; Archive werden temporär entpackt' }
        else { Progress 'Übertragung' ("Remote-Ordner vorhanden auf $remoteHost als $($remoteInfo.Account): $remotePath") }

        # Die exakten, auf dem Remote-Host verifizierten Pfade fuer das Entpacken merken.
        $remoteZipFiles = @{ payment = ''; fiscal = ''; serversuite = '' }
        $zipCount = @($pending | Select-Object -ExpandProperty Kind -Unique).Count
        $verifiedZips = 0
        foreach ($kind in @('payment','fiscal','serversuite')) {
            if (-not @($pending | Where-Object Kind -eq $kind).Count) { continue }
            $zip = if ($kind -eq 'payment') { [string]$req.PaymentZip } elseif ($kind -eq 'fiscal') { [string]$req.FiscalZip } else { [string]$req.ServerSuiteZip }
            $expectedHash = if ($kind -eq 'payment') { [string]$req.PaymentSha256 } elseif ($kind -eq 'fiscal') { [string]$req.FiscalSha256 } else { [string]$req.ServerSuiteSha256 }
            if (-not (Test-Path -LiteralPath $zip -PathType Leaf)) { throw "Lokale ZIP fehlt auf dem Updater-PC: $zip" }
            if ([string]::IsNullOrWhiteSpace($expectedHash)) { throw "Lokale SHA256-Pruefsumme fehlt fuer $kind" }
            $remoteFile = if ($skipLocalPackageCopy) { [IO.Path]::GetFullPath($zip) } else { Join-Path $remotePath (Split-Path -Path $zip -Leaf) }
            $fileLabel = "ZIP $($verifiedZips + 1)/$zipCount ($kind)"
            $checkPhase = if ($skipLocalPackageCopy) { 'Paketquelle prüfen' } else { 'Übertragung' }
            Progress $checkPhase ("$fileLabel : Prüfe $([IO.Path]::GetFileName($zip))") 0
            $remoteHash = InvokeWorkerCommand -Session $session -ArgumentList $remoteFile -ErrorAction Stop -ScriptBlock {
                param([string]$path)
                if (Test-Path -LiteralPath $path -PathType Leaf) {
                    (Get-FileHash -LiteralPath $path -Algorithm SHA256 -ErrorAction Stop).Hash
                } else { '' }
            }
            if ($remoteHash -ne $expectedHash) {
                if ($skipLocalPackageCopy) { throw "SHA256-Prüfung der lokalen ZIP-Quelle fehlgeschlagen: $remoteFile" }
                if ($skipZipTransfer) {
                    throw "ZIP-Übertragung deaktiviert: '$remoteFile' fehlt auf $remoteHost oder stimmt nicht mit der ausgewählten lokalen ZIP überein (SHA256)."
                }
                try {
                    CopyRemoteFileWithProgress $session $zip $remoteFile $fileLabel
                } catch {
                    throw "ZIP-Transfer fehlgeschlagen ($kind; $remoteHost; $remoteFile): $($_.Exception.Message)"
                }
                $remoteHash = InvokeWorkerCommand -Session $session -ArgumentList $remoteFile -ErrorAction Stop -ScriptBlock {
                    param([string]$path)
                    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) {
                        throw "ZIP fehlt auf $env:COMPUTERNAME nach Copy-Item: $path"
                    }
                    (Get-FileHash -LiteralPath $path -Algorithm SHA256 -ErrorAction Stop).Hash
                }
            }
            if ($remoteHash -ne $expectedHash) { throw "SHA256-Pruefung fehlgeschlagen ($remoteHost; $remoteFile)" }
            $remoteZipFiles[$kind] = [string]$remoteFile
            $verifiedMessage = if ($skipLocalPackageCopy) { "Lokale ZIP-Quelle verifiziert: $remoteFile" }
                elseif ($skipZipTransfer) { "Vorhandene ZIP verifiziert: $remoteHost : $remoteFile" } else { "ZIP verifiziert: $remoteHost : $remoteFile" }
            $verifiedZips++
            Progress 'ZIP-Prüfung' ($verifiedMessage + " ($verifiedZips/$zipCount ZIPs fertig)") 100
        }

        # Prepare and expand away from running services; only stop after successful extraction.
        Progress 'Archive entpacken' 'Archive werden geprüft und in ein temporäres Verzeichnis entpackt' 0
        $kindsCsv = (@($pending | Select-Object -ExpandProperty Kind -Unique) -join ',')
        # Kein Cast direkt in -ArgumentList: Windows PowerShell wertet
        # [string]$req.PaymentZip dort sonst als Stringdarstellung von $req aus.
        # Die Werte kommen direkt aus der erfolgreichen Remote-SHA256-Pruefung.
        $paymentRemoteZip = [string]$remoteZipFiles['payment']
        $fiscalRemoteZip = [string]$remoteZipFiles['fiscal']
        $serverSuiteRemoteZip = [string]$remoteZipFiles['serversuite']
        $stageArgs = @($remotePath, $kindsCsv, $paymentRemoteZip, $fiscalRemoteZip, $serverSuiteRemoteZip)
        $stage = InvokeWorkerCommand -Session $session -ArgumentList $stageArgs -ErrorAction Stop -ScriptBlock ${function:PrepareUpdatePackages} |
            ForEach-Object {
                if ($null -ne $_ -and $null -ne $_.PSObject.Properties['Event'] -and $_.Event -eq 'progress') {
                    Progress ([string]$_.Phase) ([string]$_.Message) $_.ProgressPercent
                } else { $_ }
            }

        $updateError = $null
        try {
            $pendingNames = (@($pending | ForEach-Object { [string]$_.Name }) -join ', ')
            Progress 'Update vorbereiten' ("Prüfe Dateien und Installationsziele für: " + $pendingNames)
            $wantedJson = ConvertTo-Json -InputObject @($pending) -Depth 12 -Compress
            $suiteTarget = if ($targets.ContainsKey('serversuite')) { [string]$targets.serversuite } else { '' }
            $allServicesJson = ConvertTo-Json -InputObject @($services) -Depth 12 -Compress
            $filesInstalled = [Collections.Generic.List[string]]::new()
            $installError = ''
            $installScript = 'param($wantedJson,$stageDir,$suiteTargetVersion,$allServicesJson); function StopServerSuiteProcesses {' + ${function:StopServerSuiteProcesses}.ToString() + '}; function InstallUpdatePackages {' + ${function:InstallUpdatePackages}.ToString() + '}; InstallUpdatePackages $wantedJson $stageDir $suiteTargetVersion $allServicesJson'
            try { InvokeWorkerCommand -Session $session -ArgumentList $wantedJson, $stage, $suiteTarget, $allServicesJson -ErrorAction Stop -ScriptBlock ([scriptblock]::Create($installScript)) |
                ForEach-Object {
                    if ($null -ne $_ -and $null -ne $_.PSObject.Properties['Event'] -and $_.Event -eq 'progress') {
                        Progress ([string]$_.Phase) ([string]$_.Message) $_.ProgressPercent
                    }
                    elseif ($null -ne $_ -and $null -ne $_.PSObject.Properties['Event'] -and $_.Event -eq 'service-files-installed') { $filesInstalled.Add([string]$_.Name) }
                } } catch { $installError = $_.Exception.Message }
            Progress 'Verifikation' 'Versionen und Dienststatus werden erneut kontrolliert'
            $after = @(InvokeWorkerCommand -Session $session -ScriptBlock ${function:ReadInventory} -ErrorAction Stop)
            $mistakes = @(); if ($installError) { $mistakes += $installError }
            foreach ($oldSvc in $pending) {
                if ($installError -and $oldSvc.Name -notin $filesInstalled) { continue }
                $previousErrors = $mistakes.Count
                $current = @($after | Where-Object Name -eq $oldSvc.Name | Select-Object -First 1)
                if ($current.Count -ne 1) { $mistakes += "Dienst verschwunden: $($oldSvc.Name)"; continue }
                if (-not (IsTargetVersion $current[0] $targets[$oldSvc.Kind])) {
                    if ($oldSvc.Kind -eq 'serversuite') {
                        $mistakes += "Falsche Version $($oldSvc.Name): Registry-Version=$($current[0].ProductVersion), erwartet $($targets[$oldSvc.Kind])"
                    } else {
                        $mistakes += "Falsche Version $($oldSvc.Name): Product=$($current[0].ProductVersion), File=$($current[0].FileVersion), erwartet $($targets[$oldSvc.Kind])"
                    }
                }
                if ($oldSvc.StartType -ne 'Disabled' -and $current[0].State -ne 'Running') {
                    $mistakes += "Dienst läuft nicht: $($oldSvc.Name)"
                }
                if ($oldSvc.Kind -eq 'serversuite' -and $mistakes.Count -eq $previousErrors) {
                    Progress 'Instanz geprüft' ("$($oldSvc.Name): Registry-Version=$($current[0].ProductVersion); Status=$($current[0].State); Suite=$($current[0].InstallDir)") ([int][Math]::Floor(100.0 * ($completedServiceNames.Count + 1) / [Math]::Max(1, $pending.Count)))
                }
                if ($mistakes.Count -eq $previousErrors) { $completedServiceNames += [string]$oldSvc.Name }
            }
            if ($mistakes.Count -gt 0) { throw ($mistakes -join ' | ') }
            Emit @{ Event='result'; Success=$true; Message=$(if ($forceUpdate) { 'Force Update installiert und verifiziert' } else { 'Update installiert und verifiziert' }); Services=$after; Changed=$true; CompletedServiceNames=$completedServiceNames }
        }
        catch { $updateError = $_.Exception.Message; throw }
        finally {
            InvokeWorkerCommand -Session $session -ArgumentList $stage, $remotePath -ScriptBlock ${function:RemoveUpdateStage} -ErrorAction SilentlyContinue | Out-Null
        }
    }
    finally {
        try {
            if ($null -ne $remotePackageStage) {
                try { RemoveRemotePackageStage $session $remotePackageStage }
                catch { Progress 'Temporäre Pakete' ('Aufräumen fehlgeschlagen: ' + $_.Exception.Message) }
            }
        }
        finally { if ($null -ne $session -and -not (TestLocalSession $session)) { Remove-PSSession -Session $session -ErrorAction SilentlyContinue } }
    }
}
catch {
    $errorText = $_.Exception.Message
    # Bei Remote-Fehlern nach Moeglichkeit die Skriptposition mitliefern.
    if ($_.InvocationInfo -and -not [string]::IsNullOrWhiteSpace([string]$_.InvocationInfo.PositionMessage)) {
        $position = ([string]$_.InvocationInfo.PositionMessage -replace '[\r\n]+', ' ').Trim()
        $errorText += " | Position: $position"
    }
    $result = @{ Event='result'; Success=$false; Message='Fehler'; Error=$errorText; Services=@($after); CompletedServiceNames=@($completedServiceNames); DatabaseUploadedKinds=@($script:databaseUploadedKinds) }
    if ($null -ne $software) {
        $result.DotNet48Installed = $software.DotNet48Installed
        $result.PosVersion = $software.PosVersion
        $result.NtcVersion = $software.NtcVersion
        $result.InstalledPrograms = @($software.InstalledPrograms)
    }
    Emit $result
    exit 1
}
