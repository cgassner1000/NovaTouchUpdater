. (Join-Path $PSScriptRoot '..\Shared\TestEnvironment.ps1')
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
function Assert($condition,$name) { if (!$condition) { throw $name }; Write-Host "PASS $name" }
$fixture = Join-Path $TestArtifactsRoot ('payment-' + [guid]::NewGuid().ToString('N'))
$root = Join-Path $fixture 'System32\config\systemprofile\AppData\Roaming\Novacom'
$restarts = [Collections.Generic.List[string]]::new()
$failRestart = $false
$serviceNames = 'Nt.Payment.108','Nt.Payment.109','Nt.Fiscal.1'
$rkImage = 'C:\novacom\novatouch\services\Nt.Payment\Nt.Payment.exe KT101'
function Get-ItemProperty($LiteralPath,$Name,$ErrorAction) {
    if ($Name -ne 'ImagePath') { throw 'Unexpected registry query' }
    $image = if ($LiteralPath -eq 'HKLM:\SYSTEM\CurrentControlSet\Services\Nt.Payment.RK101') {
        $script:rkImage
    } else { 'C:\Test\Nt.Payment.exe' }
    [pscustomobject]@{ ImagePath=$image }
}
function Get-Service($Name) {
    foreach ($n in $script:serviceNames) {
        $svc = [pscustomobject]@{Name=$n}
        $svc | Add-Member ScriptMethod WaitForStatus { param($state,$timeout)
            if ($state -ne 'Running' -or $timeout.TotalSeconds -ne 60) { throw 'Unexpected status check' }
        }
        $svc
    }
}
function Restart-Service($InputObject,$ErrorAction) {
    $script:restarts.Add($InputObject.Name)
    if ($script:failRestart) { throw 'restart failure' }
}
$source = [IO.File]::ReadAllText((Join-Path $TestScriptsRoot 'PaymentConfig.ps1')).Replace('$env:SystemRoot','$script:fixture')
. ([scriptblock]::Create($source))
$file = 'Nt.Payment.Provider.config.json'
$other = 'Nt.Payment.Service.config.json'
foreach ($name in 'Nt.Payment.108','Nt.Payment.109') {
    $dir = Join-Path $root $name
    [void][IO.Directory]::CreateDirectory($dir)
    [IO.File]::WriteAllText((Join-Path $dir $file),'{"pepper":{"terminalType":213,"merchantPassword":"private"}}')
    [IO.File]::WriteAllText((Join-Path $dir $other),('{"port":'+$name.Split('.')[-1]+'}'))
}
$list = InvokePaymentConfig payment-list
Assert ($list.PaymentTypes['Nt.Payment.108'] -eq '213' -and ($list | ConvertTo-Json) -notmatch 'private') 'inventory uses provider type instead of service suffix and excludes credentials'
Assert (($list.PaymentServices -join ',') -eq 'Nt.Payment.108,Nt.Payment.109') 'only installed payment services'
$path = Join-Path $root "Nt.Payment.108\$other"
$old = InvokePaymentConfig payment-read Nt.Payment.108 $other
Assert ([Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($old.PaymentContent)) -eq '{"port":108}') 'reads exact service file'
$hash = (Get-FileHash -LiteralPath $path).Hash
$content = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes('{"port":108,"new":true}'))
$existing = "$path.manual.bak"
[IO.File]::WriteAllText($existing,'manual')
$saved = InvokePaymentConfig payment-save Nt.Payment.108 $other $hash $content
Assert ($saved.Success -and !$saved.Message -and [IO.Directory]::GetFiles([IO.Path]::GetDirectoryName($path),'*.bak').Length -eq 1 -and
    [IO.File]::ReadAllText($existing) -eq 'manual') 'successful restart removes only its own backup'
Assert ((InvokePaymentConfig payment-read Nt.Payment.108 $other).PaymentContent -eq $content) 'new bytes saved'
Assert ([IO.File]::ReadAllText((Join-Path $root "Nt.Payment.109\$other")) -eq '{"port":109}') 'second port untouched'
Assert ([IO.File]::ReadAllText((Join-Path $root "Nt.Payment.108\$file")) -eq '{"pepper":{"terminalType":213,"merchantPassword":"private"}}') 'provider untouched'
$blocked = $false
try { InvokePaymentConfig payment-save Nt.Payment.108 $other $hash $old.PaymentContent } catch { $blocked = $true }
Assert ($blocked -and (InvokePaymentConfig payment-read Nt.Payment.108 $other).PaymentContent -eq $content) 'stale save rejected'
$blocked = $false
try { InvokePaymentConfig payment-save Nt.Payment.108 $other (Get-FileHash -LiteralPath $path).Hash $old.PaymentContent 'stale-provider' } catch { $blocked = $true }
Assert ($blocked -and (InvokePaymentConfig payment-read Nt.Payment.108 $other).PaymentContent -eq $content) 'provider change blocks a service-file write before restart'
$same = InvokePaymentConfig payment-save Nt.Payment.108 $other (Get-FileHash -LiteralPath $path).Hash $content
Assert (!$same.Changed -and ($restarts -join ',') -eq 'Nt.Payment.108') 'only changed files trigger a single targeted restart'
$failRestart = $true
$providerPath = Join-Path $root "Nt.Payment.109\$file"
$newProvider = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes('{"pepper":{"id":2}}'))
$failed = InvokePaymentConfig payment-save Nt.Payment.109 $file (Get-FileHash -LiteralPath $providerPath).Hash $newProvider
Assert (!$failed.Success -and $failed.Changed -and $failed.Error -eq 'restart failure' -and [IO.File]::Exists($failed.Message) -and
    $restarts[1] -eq 'Nt.Payment.109' -and (InvokePaymentConfig payment-read Nt.Payment.109 $file).PaymentContent -eq $newProvider) 'restart error preserves saved file and backup'
$failRestart = $false
foreach ($invalid in '..\bad.json','random.json') {
    $blocked = $false
    try { InvokePaymentConfig payment-read Nt.Payment.108 $invalid } catch { $blocked = $true }
    Assert $blocked 'unlisted path rejected'
}

function New-PSSessionOption { param($OpenTimeout,$OperationTimeout) @{} }
function New-PSSession { param($ComputerName,$Port,$SessionOption,$ErrorAction) [pscustomobject]@{Id=1} }
function Remove-PSSession { param($Session,$ErrorAction) }
function Invoke-Command { param($Session,$ScriptBlock,$ArgumentList,$ErrorAction) & $ScriptBlock @ArgumentList }
$worker = [IO.File]::ReadAllText((Join-Path $TestScriptsRoot 'RemoteWorker.ps1'))
$worker = $worker.Replace('[Console]::InputEncoding = [System.Text.UTF8Encoding]::new($false)', '')
$worker = [scriptblock]::Create($worker.Replace('$requestLine = [Console]::In.ReadLine()', '$requestLine = $script:requestJson').Replace('exit 0','return').Replace('exit 1','return'))
function RunPayment([string]$action,[bool]$local) {
    $script:requestJson = @{ Action=$action; Host='fixture.invalid'; LocalExecution=$local; Username=''; Password=''; UseSsl=$false
        PaymentService='Nt.Payment.108'; PaymentFile=$other; PaymentHash=(Get-FileHash -LiteralPath $path).Hash
        PaymentContent=$old.PaymentContent; PaymentProviderHash=(Get-FileHash -LiteralPath (Join-Path $root "Nt.Payment.108\$file")).Hash } | ConvertTo-Json -Compress
    $writer = [IO.StringWriter]::new()
    $original = [Console]::Out
    try { [Console]::SetOut($writer); & $worker } finally { [Console]::SetOut($original) }
    $writer.ToString().Trim() -split '\r?\n' | ForEach-Object { $_ | ConvertFrom-Json } | Where-Object Event -eq 'result'
}
foreach ($local in $true,$false) {
    $old.PaymentContent = if ($local) { $old.PaymentContent } else { $content }
    Assert ((RunPayment payment-list $local).PaymentServices.Count -eq 2) "worker lists both services local=$local"
    Assert ((RunPayment payment-save $local).Success) "worker saves one file local=$local"
    Assert ((RunPayment payment-read $local).PaymentContent -eq $old.PaymentContent) "worker reads exact bytes local=$local"
}
Assert (($restarts -join ',') -eq 'Nt.Payment.108,Nt.Payment.109,Nt.Payment.108,Nt.Payment.108') 'local and remote workers restart only selected service'
Assert ([IO.Directory]::GetFiles([IO.Path]::GetDirectoryName($path),'*.bak').Length -eq 1 -and
    [IO.File]::Exists($failed.Message)) 'local and remote saves leave no new backup after success and retain failed restart backup'

$serviceNames = @('Nt.Payment.RK101')
$correct = Join-Path $root 'Nt.Payment.KT101'
$decoy = Join-Path $root 'Nt.Payment.RK101'
foreach ($dir in $correct,$decoy) {
    [void][IO.Directory]::CreateDirectory($dir)
    foreach ($config in $file,$other) { [IO.File]::WriteAllText((Join-Path $dir $config),'{}') }
}
[IO.File]::WriteAllText((Join-Path $correct $file),'{"pepper":{"terminalType":108}}')
[IO.File]::WriteAllText((Join-Path $correct $other),'{"port":101}')
Assert ((RunPayment payment-list $false).PaymentTypes.'Nt.Payment.RK101' -eq '108') 'remote grouping uses KT101 provider for RK101 service'
foreach ($config in $file,$other) {
    $expected = Join-Path $correct $config
    $read = InvokePaymentConfig payment-read Nt.Payment.RK101 $config
    Assert ($read.PaymentContent -eq [Convert]::ToBase64String([IO.File]::ReadAllBytes($expected))) "reads $config from KT101"
    $new = if ($config -eq $file) { $newProvider } else { $content }
    $write = InvokePaymentConfig payment-save Nt.Payment.RK101 $config (Get-FileHash -LiteralPath $expected).Hash $new
    Assert ($write.Success -and $restarts[-1] -eq 'Nt.Payment.RK101' -and
        [Convert]::ToBase64String([IO.File]::ReadAllBytes($expected)) -eq $new -and
        [IO.File]::ReadAllText((Join-Path $decoy $config)) -eq '{}') "saves $config in KT101 and restarts RK101"
}
$rkImage = '"C:\Program Files\Novacom\Nt.Payment.exe" "KT101" --other'
Assert ((InvokePaymentConfig payment-read Nt.Payment.RK101 $other).PaymentContent -eq $content) 'quoted executable and quoted instance'
foreach ($bad in 'KT999','..\KT101') {
    $rkImage = "C:\Novacom\Nt.Payment.exe $bad"
    $blocked = $false
    try { InvokePaymentConfig payment-read Nt.Payment.RK101 $other } catch { $blocked = $true }
    Assert $blocked 'missing or unsafe instance never falls back to the service-name folder'
}
