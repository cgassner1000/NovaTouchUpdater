function InvokePaymentConfig {
    param([string]$action, [string]$service, [string]$file, [string]$hash, [string]$content, [string]$providerHash)
    $ErrorActionPreference = 'Stop'
    $services = @(Get-Service -Name 'Nt.Payment*' | Where-Object {
        $_.Name -match '^Nt\.Payment(?:\.[^\\/:*?"<>|]+)?$' -and $_.Name -notmatch '[. ]$'
    } | Sort-Object Name)
    if ($action -eq 'payment-list') {
        return [pscustomobject]@{ Event='result'; Success=$true; PaymentServices=@($services | ForEach-Object Name) }
    }
    $target = @($services | Where-Object { $_.Name -eq $service })
    if ($target.Count -ne 1 -or $file -notin @('Nt.Payment.Provider.config.json','Nt.Payment.Service.config.json')) {
        throw 'Unbekannter Payment-Dienst oder Dateiname.'
    }
    $root = Join-Path $env:SystemRoot 'System32\config\systemprofile\AppData\Roaming\Novacom'
    $folder = Join-Path $root $service
    $path = Join-Path $folder $file
    foreach ($item in $root,$folder,$path) {
        if ([IO.File]::GetAttributes($item) -band [IO.FileAttributes]::ReparsePoint) {
            throw 'Verknüpfungen in der Payment-Konfiguration sind nicht zulässig.'
        }
    }
    if (([IO.FileInfo]$path).Length -gt 1MB) { throw 'Konfigurationsdatei größer als 1 MB.' }
    if ($action -eq 'payment-read') {
        return [pscustomobject]@{ Event='result'; Success=$true; PaymentContent=[Convert]::ToBase64String([IO.File]::ReadAllBytes($path)) }
    }
    if ($action -ne 'payment-save') { throw 'Unbekannte Aktion.' }
    $bytes = [Convert]::FromBase64String($content)
    if (!$bytes.Length -or $bytes.Length -gt 1MB) { throw 'Ungültige Dateigröße.' }
    $stamp = [guid]::NewGuid().ToString('N')
    $temp = "$path.$stamp.tmp"
    $backup = "$path.$stamp.bak"
    $stream = [IO.File]::Open($temp,'CreateNew','Write','None')
    try {
        $stream.Dispose()
        Set-Acl -LiteralPath $temp -AclObject (Get-Acl -LiteralPath $path)
        [IO.File]::WriteAllBytes($temp,$bytes)
        $current = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash
        if (!$current -or $current -ne $hash) { throw 'Datei wurde zwischenzeitlich geändert. Bitte neu laden.' }
        if ($providerHash) {
            $provider = Join-Path $folder 'Nt.Payment.Provider.config.json'
            if ((Get-FileHash -LiteralPath $provider -Algorithm SHA256).Hash -ne $providerHash) {
                throw 'Provider-Datei wurde zwischenzeitlich geändert. Bitte neu laden.'
            }
        }
        if ($current -eq (Get-FileHash -LiteralPath $temp -Algorithm SHA256).Hash) {
            return [pscustomobject]@{ Event='result'; Success=$true; Changed=$false }
        }
        [IO.File]::Replace($temp,$path,$backup)
    } finally {
        if ([IO.File]::Exists($temp)) { [IO.File]::Delete($temp) }
    }
    try {
        # Use the exact service object. Never restart other instances or force dependent services to stop.
        Restart-Service -InputObject $target[0] -ErrorAction Stop
        $target[0].WaitForStatus('Running', [TimeSpan]::FromSeconds(60))
    } catch {
        return [pscustomobject]@{ Event='result'; Success=$false; Changed=$true; Message=$backup; Error=$_.Exception.Message }
    }
    # Only remove the backup created by this request, after the service is running.
    $warning = ''
    try { [IO.File]::Delete($backup) }
    catch { $warning = "Dienst läuft. Sicherung konnte nicht gelöscht werden: $backup · $($_.Exception.Message)" }
    [pscustomobject]@{ Event='result'; Success=$true; Changed=$true; Message=$warning }
}
