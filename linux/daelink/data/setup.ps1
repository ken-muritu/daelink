<#
 Run ONCE on the Windows laptop you want to control, in PowerShell "Run as administrator".
   .\setup.ps1 -PublicKey "ssh-ed25519 AAAA... you@laptop"
   .\setup.ps1 -Undo
 What it changes (all reversible with -Undo):
   1. Installs + starts OpenSSH Server (starts at boot)
   2. Adds your public key; turns password login OFF only if a key was added
   3. Lets SSH (22) and Remote Desktop (3389) in ONLY from Tailscale addresses (100.64.0.0/10)
   4. Turns on Remote Desktop (needs Windows Pro/Enterprise; Home cannot host it)
   5. Stops sleep/lid-close sleep while on power
#>
param([string]$PublicKey,[switch]$Undo)
$ErrorActionPreference='Stop'
if(-not ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)){ throw 'Run this in PowerShell as administrator.' }
$tsRange='100.64.0.0/10'; $cfg="$env:ProgramData\ssh\sshd_config"

if($Undo){
  Remove-NetFirewallRule -Name 'OT-SSH-Tailscale','OT-RDP-Tailscale' -ErrorAction SilentlyContinue
  Set-ItemProperty 'HKLM:\System\CurrentControlSet\Control\Terminal Server' fDenyTSConnections 1
  Stop-Service sshd -ErrorAction SilentlyContinue; Set-Service sshd -StartupType Manual -ErrorAction SilentlyContinue
  Write-Host 'Undone: SSH stopped, RDP off, toolkit firewall rules removed. (Your keys and power settings were left alone.)'; return
}

# 1. OpenSSH server
if((Get-WindowsCapability -Online -Name 'OpenSSH.Server*').State -ne 'Installed'){ Write-Host 'Installing OpenSSH Server...'; Add-WindowsCapability -Online -Name 'OpenSSH.Server~~~~0.0.1.0' | Out-Null }
Set-Service sshd -StartupType Automatic; Start-Service sshd
if(-not (Get-Content $cfg -Raw)){ throw 'sshd_config missing' }

# 2. key
$isAdmin = (net localgroup administrators) -match ("(^|\\)"+[regex]::Escape($env:USERNAME)+"$")
$keyFile = if($isAdmin){ "$env:ProgramData\ssh\administrators_authorized_keys" } else { "$env:USERPROFILE\.ssh\authorized_keys" }
if($PublicKey){
  if($PublicKey -notmatch '^(ssh-ed25519|ssh-rsa|ecdsa-sha2-\S+) '){ throw 'That does not look like a public key (should start with ssh-ed25519).' }
  New-Item -ItemType Directory -Force (Split-Path $keyFile) | Out-Null
  if(-not (Test-Path $keyFile) -or -not (Select-String -Path $keyFile -SimpleMatch $PublicKey -Quiet)){ Add-Content $keyFile $PublicKey -Encoding ascii }
  if($isAdmin){ icacls $keyFile /inheritance:r /grant 'Administrators:F' /grant 'SYSTEM:F' | Out-Null } else { icacls $keyFile /inheritance:r /grant "$($env:USERNAME):F" /grant 'SYSTEM:F' | Out-Null }
  $t=Get-Content $cfg -Raw
  if($t -match '(?m)^\s*#?\s*PasswordAuthentication\s+\w+'){ $t=$t -replace '(?m)^\s*#?\s*PasswordAuthentication\s+\w+','PasswordAuthentication no' } else { $t+="`r`nPasswordAuthentication no`r`n" }
  Set-Content $cfg $t -Encoding ascii; Write-Host 'Key added. Password login for SSH is now OFF.'
} else { Write-Warning 'No -PublicKey given: password login left ON. Re-run with -PublicKey once you have a key (see GUIDE.md).' }
Restart-Service sshd

# 3. firewall: Tailscale only
Disable-NetFirewallRule -Name 'OpenSSH-Server-In-TCP' -ErrorAction SilentlyContinue
Remove-NetFirewallRule -Name 'OT-SSH-Tailscale','OT-RDP-Tailscale' -ErrorAction SilentlyContinue
New-NetFirewallRule -Name 'OT-SSH-Tailscale' -DisplayName 'SSH from Tailscale only' -Direction Inbound -Protocol TCP -LocalPort 22 -RemoteAddress $tsRange -Action Allow -Profile Any | Out-Null

# 4. Remote Desktop
if((Get-CimInstance Win32_OperatingSystem).Caption -match 'Home'){ Write-Warning 'Windows Home cannot host Remote Desktop. SSH will still work; use the terminal only (or upgrade to Pro).' }
else {
  Set-ItemProperty 'HKLM:\System\CurrentControlSet\Control\Terminal Server' fDenyTSConnections 0
  Disable-NetFirewallRule -DisplayGroup 'Remote Desktop' -ErrorAction SilentlyContinue
  New-NetFirewallRule -Name 'OT-RDP-Tailscale' -DisplayName 'RDP from Tailscale only' -Direction Inbound -Protocol TCP -LocalPort 3389 -RemoteAddress $tsRange -Action Allow -Profile Any | Out-Null
}

# 5. power (on AC): never sleep, lid close does nothing
powercfg /change standby-timeout-ac 0; powercfg /change hibernate-timeout-ac 0
powercfg /setacvalueindex SCHEME_CURRENT SUB_BUTTONS LIDACTION 0; powercfg /setactive SCHEME_CURRENT

# report
$ts="$env:ProgramFiles\Tailscale\tailscale.exe"
Write-Host "`nDONE. This laptop's name: $env:COMPUTERNAME   user: $env:USERNAME"
if(Test-Path $ts){ Write-Host ("Tailscale address: " + (& $ts ip -4)) } else { Write-Warning 'Tailscale is not installed yet: install it from tailscale.com/download and sign in, then run: tailscale ip -4' }
