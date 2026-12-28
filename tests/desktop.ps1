# Runs the built app's Remote Desktop logic (there is no Windows unit test project). Usage: tests/desktop.ps1 out/Daelink.exe
param([Parameter(Mandatory)][string]$Exe)
$ErrorActionPreference = 'Stop'
$asm = [Reflection.Assembly]::LoadFrom((Resolve-Path $Exe))
$laptops = $asm.GetType('Daelink.Laptops', $true)
$flags = [Reflection.BindingFlags]'NonPublic,Public,Static'

function Get-Rdp($sound, $mic, $headset) {
    $item = [Activator]::CreateInstance($asm.GetType('Daelink.Laptop', $true), $true)
    $item.Name = 'HP'; $item.User = 'ken'; $item.Host = '100.64.0.2'; $item.Sound = $sound; $item.Mic = $mic
    $laptops.GetMethod('RdpFile', $flags).Invoke($null, [object[]]@($item, 3390, $headset))
}
function Assert-Rdp($sound, $mic, $headset, $audio, $capture) {
    $rdp = Get-Rdp $sound $mic $headset
    if ($rdp -notmatch "audiomode:i:$audio`r" -or $rdp -notmatch "audiocapturemode:i:$capture`r") {
        throw "sound=$sound mic=$mic headset=$headset gave:`n$rdp"
    }
}
Assert-Rdp $null   $false $false 0 0
Assert-Rdp $null   $true  $false 0 1
Assert-Rdp $null   $true  $true  1 0
Assert-Rdp 'here'  $false $true  0 0
Assert-Rdp 'there' $true  $false 1 0

# The headset question must run and answer. A build runner has no Bluetooth, so it must say no.
$script = $laptops.GetField('HeadsetScript', $flags).GetRawConstantValue()
$said = powershell -NoProfile -EncodedCommand ([Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($script))) 2>$null
if ($env:CI -and ($said -join '') -ne 'bluetooth=0') { throw "headset question said: $said" }
$isAddress = $asm.GetType('Daelink.OtherPhones', $true).GetMethod('IsAddress', $flags)
foreach ($good in '100.64.0.5:5555', 'phone.local:37123') { if (-not $isAddress.Invoke($null, @($good))) { throw "address refused: $good" } }
foreach ($bad in '', '100.64.0.5', '-s:5555', 'a b:5555', 'host:0', 'host:70000') { if ($isAddress.Invoke($null, @($bad))) { throw "address accepted: $bad" } }
"Desktop logic OK ($said)"
