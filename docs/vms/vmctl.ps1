# VM control service for the HP. Listens on the Tailscale address only; every request needs the token.
# GET /?t=TOKEN -> control page; /api/status, /api/open, /api/reconnect?vm=WVM1, /api/pause, /api/resume (all need t=TOKEN)
$dir="C:\Users\user\vm"; $port=8765
$token=(Get-Content "$dir\token.txt" -Raw).Trim()
$ip=(tailscale ip -4 2>$null | Select -First 1); if(-not $ip){ $ip="127.0.0.1" }
function L($m){ Add-Content "$dir\vmctl.log" ((Get-Date -f "MM-dd HH:mm:ss")+" "+$m) }
$vms=@(@{n="WVM4";ip="203.0.113.4"},@{n="WVM1";ip="203.0.113.1"},@{n="WVM2";ip="203.0.113.2"},@{n="WVM3";ip="203.0.113.3"})
function Status{
  $est=netstat -ano | Select-String "ESTABLISHED" | Select-String ":3389" | Out-String
  $o=@(); foreach($v in $vms){ $o+=@{name=$v.n;up=[bool]($est -match [regex]::Escape($v.ip));phone=(Test-Path "$dir\takeover-$($v.n)");ip=$v.ip;user="YOUR_VM_USER"} }
  $m=@(@{name="HP";ip=$ip;port=3390;user="YOUR_WINDOWS_USER";gfx="rfx"},@{name="Lenovo";ip="100.x.y.w";port=3389;user="YOUR_LINUX_USER"})
  @{vms=$o;machines=$m;paused=(Test-Path "$dir\paused");time=(Get-Date -f "HH:mm:ss")} | ConvertTo-Json -Compress -Depth 4
}
$page=@'
<!doctype html><meta name=viewport content="width=device-width,initial-scale=1"><title>VMs</title>
<link rel=manifest href="/manifest.json?t=__T__"><meta name=theme-color content="#0b1b33">
<style>body{margin:0;background:#0b1b33;color:#f4efe4;font:16px system-ui,sans-serif;padding:18px}
h1{font-size:20px;margin:0 0 14px}.g{display:grid;grid-template-columns:1fr 1fr;gap:10px}
.c{background:#13294a;border-radius:14px;padding:14px}.c b{display:block;font-size:18px}
.d{display:inline-block;width:10px;height:10px;border-radius:50%;background:#c0392b;margin-right:6px}.up .d{background:#2ecc71}
button{width:100%;border:0;border-radius:12px;padding:14px;font-size:16px;margin-top:8px;background:#c9a24b;color:#0b1b33;font-weight:600}
button.s{background:#2a4573;color:#f4efe4;padding:9px;font-size:14px}small{opacity:.7}</style>
<h1>Azure VMs</h1><div class=g id=g></div>
<button onclick="go('open')">Open all / reconnect missing</button>
<button class=s id=p onclick="go(P?'resume':'pause')"></button>
<p><small id=m></small></p>
<script>
const T="__T__";let P=false;
async function r(){try{const s=await (await fetch('/api/status?t='+T)).json();P=s.paused;
g.innerHTML=s.vms.map(v=>`<div class="c ${v.up?'up':''}"><b><span class=d></span>${v.name}</b><small>${v.phone?'on your phone':(v.up?'connected on HP':'down')}</small>`+(v.phone?`<button onclick="back('${v.name}')">Hand back to HP</button>`:`<button onclick="take('${v.name}','${v.ip}')">Control from phone</button><button class=s onclick="go('reconnect','&vm=${v.name}')">Reconnect on HP</button>`)+`</div>`).join('');
p.textContent=P?'Watchdog paused - tap to resume':'Watchdog on - tap to pause';m.textContent='updated '+s.time}catch(e){m.textContent='HP not reachable'}}
async function go(a,x=''){m.textContent='working...';await fetch('/api/'+a+'?t='+T+x).catch(()=>{});setTimeout(r,4000)}
async function take(n,ip){m.textContent='switching to phone...';await fetch('/api/takeover?t='+T+'&vm='+n).catch(()=>{});location.href='rdp://full%20address=s:'+ip+':3389&username=s:YOUR_VM_USER&screen%20mode%20id=i:2'}
async function back(n){m.textContent='handing back...';await fetch('/api/handback?t='+T+'&vm='+n).catch(()=>{});setTimeout(r,5000)}
r();setInterval(r,6000)
</script>
'@
$listener=New-Object System.Net.Sockets.TcpListener([System.Net.IPAddress]::Parse($ip),$port); $listener.Start(); L "listening $ip`:$port"
while($true){
  try{
    $c=$listener.AcceptTcpClient(); $c.ReceiveTimeout=3000; $c.SendTimeout=3000
    $st=$c.GetStream(); $buf=New-Object byte[] 4096; $n=$st.Read($buf,0,4096)
    $req=[Text.Encoding]::ASCII.GetString($buf,0,$n); $line=($req -split "`r`n")[0]
    $url=($line -split " ")[1]; $path=($url -split "\?")[0]; $q=@{}; if($url -match "\?"){ ($url -split "\?",2)[1] -split "&" | % { $kv=$_ -split "=",2; if($kv.Count -eq 2){ $q[$kv[0]]=$kv[1] } } }
    $code="200 OK"; $type="application/json"; $body="{}"
    if($q["t"] -ne $token){ $code="403 Forbidden"; $type="text/plain"; $body="no" }
    else{
      switch($path){
        "/"            { $type="text/html"; $body=$page.Replace("__T__",$token) }
        "/manifest.json" { $type="application/manifest+json"; $body='{"name":"Azure VMs","short_name":"VMs","display":"standalone","background_color":"#0b1b33","theme_color":"#0b1b33","start_url":"/?t='+$token+'","icons":[]}' }
        "/api/status"  { $body=Status }
        "/api/open"    { Start-Process powershell.exe -WindowStyle Hidden -ArgumentList "-NoProfile","-ExecutionPolicy","Bypass","-File","$dir\vm4.ps1"; L "open"; $body='{"ok":true}' }
        "/api/reconnect" { $v=$q["vm"]; if($v -match "^WVM[1-4]$"){ Start-Process powershell.exe -WindowStyle Hidden -ArgumentList "-NoProfile","-ExecutionPolicy","Bypass","-File","$dir\vm4.ps1","-Only",$v; L "reconnect $v"; $body='{"ok":true}' } else { $code="400 Bad Request"; $body='{"ok":false}' } }
        "/api/takeover" { $v=$q["vm"]; if($v -match "^WVM[1-4]$"){ New-Item "$dir\takeover-$v" -ItemType File -Force | Out-Null; L "takeover $v"; $body='{"ok":true}' } else { $code="400 Bad Request"; $body='{"ok":false}' } }
        "/api/handback" { $v=$q["vm"]; if($v -match "^WVM[1-4]$"){ Remove-Item "$dir\takeover-$v" -Force -EA SilentlyContinue; Start-Process powershell.exe -WindowStyle Hidden -ArgumentList "-NoProfile","-ExecutionPolicy","Bypass","-File","$dir\vm4.ps1","-Only",$v; L "handback $v"; $body='{"ok":true}' } else { $code="400 Bad Request"; $body='{"ok":false}' } }
        "/api/pause"   { New-Item "$dir\paused" -ItemType File -Force | Out-Null; L "pause"; $body='{"ok":true}' }
        "/api/resume"  { Remove-Item "$dir\paused" -Force -EA SilentlyContinue; L "resume"; $body='{"ok":true}' }
        default        { $code="404 Not Found"; $type="text/plain"; $body="?" }
      }
    }
    $b=[Text.Encoding]::UTF8.GetBytes($body)
    $h=[Text.Encoding]::ASCII.GetBytes("HTTP/1.1 $code`r`nContent-Type: $type; charset=utf-8`r`nContent-Length: $($b.Length)`r`nCache-Control: no-store`r`nConnection: close`r`n`r`n")
    $st.Write($h,0,$h.Length); $st.Write($b,0,$b.Length); $c.Close()
  }catch{ L "err $($_.Exception.Message)"; try{$c.Close()}catch{} }
}
