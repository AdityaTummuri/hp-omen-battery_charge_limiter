# Read-only check: tests whether this HP laptop exposes WMI 0x2B (GBCC) on Windows.
# Makes ZERO writes to firmware. Run in an elevated (Administrator) PowerShell.

$ErrorActionPreference = 'Stop'

Write-Host "=== HP WMI 0x2B Read-Only Probe ===" -ForegroundColor Cyan

$cs = Get-CimInstance Win32_ComputerSystem
$bb = Get-CimInstance Win32_BaseBoard
$bios = Get-CimInstance Win32_BIOS
Write-Host ("System : {0} {1}" -f $cs.Manufacturer, $cs.Model)
Write-Host ("Board  : {0} {1}" -f $bb.Manufacturer, $bb.Product)
Write-Host ("BIOS   : {0}" -f $bios.SMBIOSBIOSVersion)

$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
Write-Host ("Admin  : {0}" -f $isAdmin)
if (-not $isAdmin) {
    Write-Warning "Not running as Administrator! root\wmi usually denies access without elevation."
}

$inst = Get-WmiObject -Namespace 'root\wmi' -Class 'hpqBIntM' | Select-Object -First 1
if (-not $inst) {
    Write-Host "UNSUPPORTED: root\wmi:hpqBIntM has no instances." -ForegroundColor Red
    exit 1
}
Write-Host ("Instance: {0}" -f $inst.__PATH)

$inClass = [wmiclass]'root\wmi:hpqBDataIn'
$maxProp = ($inClass.Properties['hpqBData'].Qualifiers | Where-Object { $_.Name -eq 'MAX' }).Value
$bufLen = if ($maxProp) { [int]$maxProp } else { 4 }
Write-Host ("hpqBData bufLen: {0}" -f $bufLen)

function Invoke-GbccRead([uint32]$sizeVal) {
    $dataIn = $inClass.CreateInstance()
    $signProp = $dataIn.Properties['Sign']
    if ($signProp.Type -eq 'UInt32' -and -not $signProp.IsArray) {
        $dataIn.Sign = [uint32]0x55434553
    } else {
        $dataIn.Sign = [byte[]](0x53, 0x45, 0x43, 0x55) # "SECU"
    }
    $dataIn.Command = [uint32]1      # HPWMI_READ
    $dataIn.CommandType = [uint32]0x2B # HPWMI_BATTERY_CHARGE_MODE
    $dataIn.Size = $sizeVal
    $dataIn.hpqBData = New-Object byte[] $bufLen

    $params = $inst.GetMethodParameters('hpqBIOSInt4')
    $params['InData'] = $dataIn
    return $inst.InvokeMethod('hpqBIOSInt4', $params, $null)
}

$out = Invoke-GbccRead 4
$od = $out['OutData']
if ($od.rwReturnCode -eq 5) {
    Write-Host "Retrying read with Size=0 (INVALID_PARAMETERS fallback)..." -ForegroundColor Yellow
    $out = Invoke-GbccRead 0
    $od = $out['OutData']
}

$rc = [uint32]$od.rwReturnCode
if ($rc -ne 0) {
    Write-Host ("UNSUPPORTED: rwReturnCode = 0x{0:X}" -f $rc) -ForegroundColor Red
    exit 1
}

$raw = [byte]$od.Data[0]
$map = @{
    0 = 'auto'
    1 = 'charging'
    2 = 'discharging'
    3 = 'hold'
    4 = 'inhibit'
    5 = 'inhibit_variant'
    6 = 'inhibit_ship'
    255 = 'no_battery'
}
$mode = if ($map.ContainsKey([int]$raw)) { $map[[int]$raw] } else { "unknown(0x{0:X2})" -f $raw }

Write-Host ("SUPPORTED! raw_byte=0x{0:X2}, mode={1}" -f $raw, $mode) -ForegroundColor Green
Write-Host "You can now run build.bat and launch HpBatteryLimiter.exe."
