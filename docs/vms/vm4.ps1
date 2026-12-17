# One tap / watchdog: connect any of the 4 VMs that are not connected, tile only the ones just launched.
# Flags in C:\Users\user\vm\ : paused (skip everything). Log: vm4.log. Use -Dry to only report.
param([switch]$Dry,[string]$Only="")
$dir="C:\Users\user\vm"
function L($m){ Add-Content "$dir\vm4.log" ((Get-Date -f "MM-dd HH:mm:ss")+" "+$m) }
if(Test-Path "$dir\paused"){ L "paused"; exit }
if(-not (Test-Connection 8.8.8.8 -Count 1 -Quiet)){ L "no internet, skip"; exit }
Add-Type -TypeDefinition @'
using System;using System.Runtime.InteropServices;using System.Text;using System.Collections.Generic;
public class W{
 public delegate bool CB(IntPtr h,IntPtr l);
 [DllImport("user32.dll")]public static extern bool EnumWindows(CB c,IntPtr l);
 [DllImport("user32.dll")]public static extern int GetWindowText(IntPtr h,StringBuilder s,int n);
 [DllImport("user32.dll")]public static extern bool IsWindowVisible(IntPtr h);
 [DllImport("user32.dll")]public static extern bool SetWindowPos(IntPtr h,IntPtr a,int x,int y,int w,int ht,uint f);
 [DllImport("user32.dll")]public static extern bool ShowWindow(IntPtr h,int c);
 [DllImport("user32.dll")]public static extern bool SetProcessDPIAware();
 public static IntPtr Find(string key){IntPtr r=IntPtr.Zero;EnumWindows((h,l)=>{if(!IsWindowVisible(h))return true;var s=new StringBuilder(256);GetWindowText(h,s,256);var t=s.ToString();if(t.Contains(key)&&t.Contains("Remote Desktop")){r=h;return false;}return true;},IntPtr.Zero);return r;}
}
'@
[W]::SetProcessDPIAware() | Out-Null
$vms = @(
 @{n="WVM4";ip="203.0.113.4";   q=0},
 @{n="WVM1";ip="203.0.113.1"; q=1},
 @{n="WVM2";ip="203.0.113.2";  q=2},
 @{n="WVM3";ip="203.0.113.3";q=3})
Add-Type -AssemblyName System.Windows.Forms
$wa=[System.Windows.Forms.Screen]::PrimaryScreen.WorkingArea
$w=[int]($wa.Width/2); $h=[int]($wa.Height/2)
$est = netstat -ano | Select-String "ESTABLISHED" | Select-String ":3389" | Out-String
$launched=@()
foreach($v in $vms){
  if($Only -and $v.n -ne $Only){ continue }
  $tf="$dir\takeover-$($v.n)"
  if(Test-Path $tf){
    if(((Get-Date)-(Get-Item $tf).LastWriteTime).TotalHours -lt 4 -and -not $Only){ continue }   # phone has this VM
    if(((Get-Date)-(Get-Item $tf).LastWriteTime).TotalHours -ge 4){ Remove-Item $tf -Force -EA SilentlyContinue; L "$($v.n) takeover expired" }
  }
  if($est -notmatch [regex]::Escape($v.ip)){
    L "$($v.n) down -> relaunch"; if($Dry){ "$($v.n) DOWN"; continue }
    $launched+=$v
    Get-CimInstance Win32_Process -Filter "Name='mstsc.exe'" | ? { $_.CommandLine -match [regex]::Escape($v.ip) } | % { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }
    Start-Process mstsc.exe -ArgumentList "/v:$($v.ip)","/w:1100","/h:660"
    Start-Sleep 2
  }
}
if($launched.Count -eq 0){ if($Dry){"all connected"}; exit }
Start-Sleep 8
foreach($v in $launched){
  $hw=[W]::Find($v.ip)
  if($hw -ne [IntPtr]::Zero){
    $x=$wa.X + ($v.q % 2)*$w; $y=$wa.Y + [int][math]::Floor($v.q/2)*$h
    [W]::ShowWindow($hw,9)|Out-Null
    [W]::SetWindowPos($hw,[IntPtr]::Zero,$x,$y,$w,$h,0x0040)|Out-Null
  }
}
