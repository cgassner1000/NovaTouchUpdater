. (Join-Path $PSScriptRoot '..\Shared\TestEnvironment.ps1')
# Windows PowerShell 5.1; registry, services and remoting are mocked. No hosts are contacted.
$ErrorActionPreference = 'Stop'
$source = Get-Content -LiteralPath (Join-Path $TestScriptsRoot 'RemoteWorker.ps1') -Raw -Encoding UTF8
$tokens = $null; $parseErrors = $null
$ast = [Management.Automation.Language.Parser]::ParseInput($source, [ref]$tokens, [ref]$parseErrors)
if ($parseErrors.Count) { throw ($parseErrors | Out-String) }

# Exercise the real scan/result/error flow and software detection, replacing only
# service inventory and external dependencies. Return instead of exiting this test.
$inventory = $ast.Find({ param($node) $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq 'ReadInventory' }, $true)
$mockInventory = @'
function ReadInventory {
    if ($script:inventoryError) { throw $script:inventoryError }
    if ($script:noServices) { return }
    foreach ($kind in $script:serviceKinds) {
        [pscustomobject]@{ Name=('nt.' + $kind); Kind=$kind; ProductVersion='1.2.3.4'; FileVersion='1.2.3.4'; State='Running' }
    }
}
'@
$source = $source.Remove($inventory.Extent.StartOffset, $inventory.Extent.EndOffset - $inventory.Extent.StartOffset).Insert($inventory.Extent.StartOffset, $mockInventory)
$source = $source.Replace('$requestLine = [Console]::In.ReadLine()', '$requestLine = $script:requestJson').Replace('exit 0', 'return').Replace('exit 1', 'return')
$worker = [scriptblock]::Create([IO.File]::ReadAllText((Join-Path $TestScriptsRoot 'SoftwareDatabase.ps1')) + [Environment]::NewLine + $source)

$frameworkPath = 'HKLM:\SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full'
$framework32Path = 'HKLM:\SOFTWARE\WOW6432Node\Microsoft\NET Framework Setup\NDP\v4\Full'
$uninstallPath = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall'
$uninstall32Path = 'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall'

function Test-Path {
    param($LiteralPath, $ErrorAction)
    if ($LiteralPath -eq $script:unreadablePath) { throw 'Registry access denied (simulated)' }
    return $script:registry.ContainsKey($LiteralPath)
}
function Get-ItemProperty {
    param($LiteralPath, $ErrorAction)
    if (-not $script:registry.ContainsKey($LiteralPath)) { throw "Unexpected registry read: $LiteralPath" }
    return $script:registry[$LiteralPath]
}
function Get-ChildItem {
    param($LiteralPath, $ErrorAction)
    return $script:children[$LiteralPath]
}
function New-PSSessionOption { param($OpenTimeout, $OperationTimeout) return @{} }
function New-PSSession { param($ComputerName, $SessionOption, $ErrorAction) return [pscustomobject]@{ Id=1 } }
function Invoke-Command { param($Session, $ScriptBlock, $ErrorAction) & $ScriptBlock }
function Remove-PSSession { param($Session, $ErrorAction) $script:removed++ }
function Assert($condition, $message) { if (-not $condition) { throw $message } }

function Framework([long]$release, [switch]$Wow32) {
    $path = if ($Wow32) { $framework32Path } else { $frameworkPath }
    $script:registry[$path] = [pscustomobject]@{ Release=$release }
}
function Program([string]$name, [string]$version, [switch]$Wow32, [string]$InstallLocation='', [string]$DisplayIcon='') {
    $root = if ($Wow32) { $uninstall32Path } else { $uninstallPath }
    $path = $root + '\test-' + $script:registry.Count
    $program = [pscustomobject]@{ DisplayName=$name }
    if ($version) { $program | Add-Member DisplayVersion $version }
    if ($InstallLocation) { $program | Add-Member InstallLocation $InstallLocation }
    if ($DisplayIcon) { $program | Add-Member DisplayIcon $DisplayIcon }
    $script:registry[$path] = $program
    $script:children[$root] += [pscustomobject]@{ PSPath=$path }
}
function ScanCase($name, [scriptblock]$setup, $expectedFramework, $expectedPos, [bool]$success=$true, [string]$errorPattern='', [string[]]$expectedKinds=@('payment'), [hashtable]$expectedProgramVersions=@{}) {
    $script:registry = @{}
    $script:children = @{}
    foreach ($path in @($uninstallPath, $uninstall32Path)) {
        $script:registry[$path] = [pscustomobject]@{}
        $script:children[$path] = @()
    }
    $script:removed = 0
    $script:inventoryError = ''
    $script:noServices = $false
    $script:serviceKinds = @('payment')
    $script:unreadablePath = ''
    $script:requestJson = '{"Action":"scan","Host":"192.0.2.10","UseSsl":false,"Username":"","Password":"","DatabaseProviderDirectory":""}'
    & $setup
    $writer = [IO.StringWriter]::new()
    $original = [Console]::Out
    try { [Console]::SetOut($writer); & $worker }
    finally { [Console]::SetOut($original) }
    $events = @($writer.ToString() -split '\r?\n' | Where-Object { $_ } | ForEach-Object { $_ | ConvertFrom-Json })
    $results = @($events | Where-Object Event -eq 'result')
    Assert ($results.Count -eq 1) "$name must emit exactly one result"
    $result = $results[0]
    Assert ($result.Success -eq $success) "$name unexpected scan status: $($result | ConvertTo-Json -Compress)"
    if ($success) {
        Assert ($result.Rk -eq '' -and [bool]$result.RkHint -eq ($expectedPos -ne 'Nicht installiert')) "$name only POS hosts attempt the optional register lookup"
        Assert ((@($result.Services | ForEach-Object { $_.Kind } | Sort-Object) -join ',') -ceq (($expectedKinds | Sort-Object) -join ',')) "$name must preserve all installed services and allow absent ones"
        Assert ($null -eq $result.PSObject.Properties['Error'] -or [string]::IsNullOrWhiteSpace($result.Error)) "$name must not report missing optional services as an error"
    }
    if ($null -eq $expectedFramework) {
        Assert ($null -eq $result.PSObject.Properties['DotNet48Installed']) "$name must not report a failed registry read as a missing framework"
        Assert ($null -eq $result.PSObject.Properties['PosVersion']) "$name must not report an unreadable POS inventory as absent"
    } else {
        Assert ($result.DotNet48Installed -is [bool]) "$name framework status must be a JSON boolean"
        Assert ($result.DotNet48Installed -eq $expectedFramework) "$name incorrect .NET detection"
        Assert ($result.PosVersion -eq $expectedPos) "$name incorrect POS version: $($result.PosVersion)"
    }
    if ($errorPattern) { Assert ($result.Error -match $errorPattern) "$name missing scan error details" }
    foreach ($kind in $expectedProgramVersions.Keys) { Assert (@($result.InstalledPrograms | Where-Object { $_.Kind -eq $kind -and $_.Version -eq $expectedProgramVersions[$kind] }).Count -eq 1) "$name preserves the full installed $kind release version" }
    Assert ($script:removed -eq 1) "$name must close the remoting session"
    Write-Output "PASS $name"
}

ScanCase '4.8 and 64-bit POS' { Framework 528040; Program 'NovaTouch POS' '2.5.1234' } $true '2.5.1234'
ScanCase '4.8 OS-specific release' { Framework 528049 } $true 'Nicht installiert'
ScanCase '4.8.1 and 32-bit POS' { Framework 533320; Program 'NovaTouch POS' '2.5.5678' -Wow32 } $true '2.5.5678'
ScanCase 'below 4.8 threshold' { Framework 528039 } $false 'Nicht installiert'
ScanCase '4.7.2' { Framework 461808 } $false 'Nicht installiert'
ScanCase 'framework and POS absent' {} $false 'Nicht installiert'
ScanCase 'framework key without Release' { $script:registry[$frameworkPath] = [pscustomobject]@{} } $false 'Nicht installiert'
ScanCase 'framework in 32-bit registry' { Framework 528040 -Wow32 } $true 'Nicht installiert'
ScanCase 'POS without version' { Program 'NovaTouch POS' '' } $false 'Version unbekannt'
ScanCase 'case and whitespace in product name' { Program ' novatouch   pos ' '2.5.1' } $false '2.5.1'
ScanCase 'unrelated product is not POS' { Program 'NovaTouch POS Tools' '9.9'; Program 'Other POS' '1.0' } $false 'Nicht installiert'
ScanCase 'duplicate entries across registry views' { Program 'NovaTouch POS' '2.5.1'; Program 'NovaTouch POS' '2.5.1' -Wow32 } $false '2.5.1'
ScanCase 'different installed versions remain visible' { Program 'NovaTouch POS' '2.5.2'; Program 'NovaTouch POS' '2.5.1' -Wow32 } $false '2.5.1, 2.5.2'
ScanCase 'registry error remains unknown' { $script:unreadablePath = $uninstall32Path } $null $null $false 'Registry access denied'
ScanCase 'software results survive service read failure' { Framework 528040; Program 'NovaTouch POS' '2.5.1'; $script:inventoryError='Service inventory failed' } $true '2.5.1' $false 'Service inventory failed'
ScanCase 'software scan succeeds without payment and fiscal' { Framework 528040; $script:noServices=$true } $true 'Nicht installiert' -expectedKinds @()
ScanCase 'POS-only host succeeds without payment and fiscal' { Framework 528040; Program 'NovaTouch POS' '2.5.1'; $script:noServices=$true } $true '2.5.1' -expectedKinds @()
ScanCase 'payment-only host succeeds without fiscal' {} $false 'Nicht installiert'
ScanCase 'fiscal-only host succeeds without payment' { $script:serviceKinds=@('fiscal') } $false 'Nicht installiert' -expectedKinds @('fiscal')
ScanCase 'both service kinds remain visible' { $script:serviceKinds=@('payment','fiscal') } $false 'Nicht installiert' -expectedKinds @('payment','fiscal')
ScanCase 'server-suite-only host scans successfully' { $script:serviceKinds=@('serversuite') } $false 'Nicht installiert' -expectedKinds @('serversuite')

$versionFixture = [IO.Path]::GetFullPath((Join-Path $TestArtifactsRoot ('installed-msi-version-' + [guid]::NewGuid().ToString('N'))))
$versionBin = Join-Path $versionFixture 'bin'
[void][IO.Directory]::CreateDirectory($versionBin)
try {
    $versionDll = Join-Path $versionBin 'Nov.NT.Communication.Devices.dll'
    Add-Type -TypeDefinition 'using System.Reflection; [assembly: AssemblyFileVersion("2026.4.9800.12345")] public class InstalledReleaseFixture {}' -OutputAssembly $versionDll
    foreach ($file in @('Nov.WaWi.exe','Nov.Gutscheinverwaltung.exe','Nov.Oman.SOL.Config.exe')) { [IO.File]::Copy($versionDll, (Join-Path $versionBin $file)) }
    ScanCase 'POS table retains the three-part Windows version despite a four-part installed DLL' { Program 'NovaTouch POS' '2026.4.9800' -InstallLocation $versionFixture } $false '2026.4.9800'
    ScanCase 'display icon does not extend the three-part Windows version' { Program 'NovaTouch POS' '2026.4.9800' -DisplayIcon ('"' + (Join-Path $versionBin 'POS.exe') + '",0') } $false '2026.4.9800'
    ScanCase 'installed file release never replaces Windows inventory' { Program 'NovaTouch POS' '2026.4.9799' -InstallLocation $versionFixture } $false '2026.4.9799'
    ScanCase 'explicit four-part registry version remains intact' { Program 'NovaTouch POS' '2026.4.9800.12346' -InstallLocation $versionFixture } $false '2026.4.9800.12346'
    ScanCase 'all MSI products retain their three-part Windows inventory version' {
        Program 'NovaTouch Control' '2026.4.9800' -InstallLocation $versionFixture
        Program 'NovaTouch Voucher' '2026.4.9800' -InstallLocation $versionBin
        Program 'NovaTouch Orderman SOL' '2026.4.9800' -InstallLocation $versionFixture
    } $false 'Nicht installiert' -expectedProgramVersions @{ ntc='2026.4.9800'; ntv='2026.4.9800'; oman='2026.4.9800' }
} finally {
    if ($versionFixture.StartsWith([IO.Path]::GetFullPath($TestArtifactsRoot).TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase)) { Microsoft.PowerShell.Management\Remove-Item -LiteralPath $versionFixture -Recurse -Force }
}

# Exercise the real inventory function under a remote-style Continue preference.
# A provider access failure must throw instead of looking like an empty inventory.
$serviceReader = $inventory.Body.GetScriptBlock()
$serviceErrorPropagated = $false
try {
    & {
        $ErrorActionPreference = 'Continue'
        function Get-Service { [CmdletBinding()] param() Write-Error 'Simulated service provider access denied' }
        & $serviceReader
    }
}
catch { $serviceErrorPropagated = $_.Exception.Message -match 'Simulated service provider access denied' }
Assert $serviceErrorPropagated 'A service provider failure must not be treated as missing optional services'
Write-Output 'PASS real service inventory propagates provider errors'
