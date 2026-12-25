# Checks of the shipped walletd/bytecoind without touching the user's wallets (throw-away folder in %TEMP%).
#   powershell -ExecutionPolicy Bypass -File tools\test-core.ps1 -Version 1.3.0 -OldNode <folder with the official 3.5.1 exe files> -CoreZip <the core archive pinned in Node.cs>
# 1. the same programs are in node\, the portable zip and the installer, with the hashes pinned in Node.cs
# 2. the wallet's own download installs a good archive and refuses a wrong archive or a wrong program
# 3. a wallet cache synchronised by 3.5.1 is continued by the new walletd and the other way round (mainnet, remote node)
# 4. the new bytecoind starts on mainnet with an empty folder and downloads blocks (peers outgoing only, loopback binds)
param([string]$Version = '1.3.0', [Parameter(Mandatory = $true)][string]$OldNode, [Parameter(Mandatory = $true)][string]$CoreZip, [int]$CommitWait = 150,
      [ValidateSet('all', 'download', 'cache', 'chain')][string]$Part = 'all')   # parts 2, 3 and 4 may run at the same time; part 1 always runs
$ErrorActionPreference = 'Stop'
[Console]::InputEncoding = New-Object Text.UTF8Encoding $false
Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
$g = Split-Path $PSScriptRoot; $T = Join-Path $env:TEMP ('bcnw-' + [guid]::NewGuid().ToString('N').Substring(0, 8)); New-Item -ItemType Directory $T | Out-Null
$fails = @(); $procs = @()
function Check($n, $ok, $i = '') { if ($ok) { "OK   $n  [$i]" } else { "FAIL $n  [$i]"; $script:fails += $n } }
function Sha($f) { (Get-FileHash $f -Algorithm SHA256).Hash.ToLower() }
function Rpc($port, $m) { (Invoke-RestMethod -Uri "http://127.0.0.1:$port/json_rpc" -Method Post -ContentType 'application/json' -Body "{`"jsonrpc`":`"2.0`",`"id`":1,`"method`":`"$m`",`"params`":{}}" -TimeoutSec 10).result }
function Free { $l = New-Object Net.Sockets.TcpListener ([Net.IPAddress]::Loopback), 0; $l.Start(); $p = $l.LocalEndpoint.Port; $l.Stop(); $p }
function Go($exe, $argv, $lines, $log) {
  $p = Start-Process -FilePath $exe -ArgumentList $argv -NoNewWindow -PassThru -RedirectStandardOutput "$T\$log.out" -RedirectStandardError "$T\$log.err" -RedirectStandardInput $(
    [IO.File]::WriteAllText("$T\$log.in", (($lines -join "`n") + "`n"), (New-Object Text.ASCIIEncoding)); "$T\$log.in")
  $script:procs += $p; $p
}
try {
  # 1
  $node = [IO.File]::ReadAllText("$g\src\Node.cs")
  $pin = @{ 'walletd.exe' = [regex]::Match($node, 'WalletdSha256 = "([0-9a-f]{64})"').Groups[1].Value; 'bytecoind.exe' = [regex]::Match($node, 'BytecoindSha256 = "([0-9a-f]{64})"').Groups[1].Value }
  $rel = "$g\release\BCNWallet-$Version"
  Expand-Archive "$rel-win-portable.zip" "$T\portable"
  $asm = [Reflection.Assembly]::Load([IO.File]::ReadAllBytes("$rel-setup.exe")); $st = $asm.GetManifestResourceStream('payload.zip')
  $fs = [IO.File]::Create("$T\payload.zip"); $st.CopyTo($fs); $fs.Close(); Expand-Archive "$T\payload.zip" "$T\payload"
  foreach ($n in 'walletd.exe', 'bytecoind.exe') {
    foreach ($w in "$g\node", "$T\portable\BCNWallet\node", "$T\payload\node") { Check "$n in $(($w -replace [regex]::Escape($T), '' -replace [regex]::Escape($g), ''))" ((Sha "$w\$n") -eq $pin[$n]) }
  }
  Check 'portable has the data folder, the installer has not' ((Test-Path "$T\portable\BCNWallet\data") -and -not (Test-Path "$T\payload\data"))
  Check 'program version' ((Get-Item "$T\portable\BCNWallet\BCNWallet.exe").VersionInfo.ProductVersion -eq $Version -and (Get-Item "$rel-setup.exe").VersionInfo.ProductVersion -eq $Version)

  if ($Part -in 'all', 'download') {
  # 2: the same sources, only the address points to a local server
  $port = Free; New-Item -ItemType Directory "$T\src", "$T\www", "$T\inst" | Out-Null; Copy-Item "$g\src\*.cs" "$T\src"
  Copy-Item $CoreZip "$T\www\good.zip"; $b = [IO.File]::ReadAllBytes($CoreZip); $b[5000] = $b[5000] -bxor 1; [IO.File]::WriteAllBytes("$T\www\badzip.zip", $b)
  Copy-Item $CoreZip "$T\www\badexe.zip"; $z = [IO.Compression.ZipFile]::Open("$T\www\badexe.zip", 'Update'); $e = $z.Entries | ? Name -eq 'bytecoind.exe'; $fn = $e.FullName; $e.Delete()
  $w = New-Object IO.StreamWriter $z.CreateEntry($fn).Open(); $w.Write('not bytecoind'); $w.Dispose(); $z.Dispose()
  $srv = Start-Job -ArgumentList $port, "$T\www" { param($port, $www) $h = New-Object Net.HttpListener; $h.Prefixes.Add("http://127.0.0.1:$port/"); $h.Start(); while ($true) { $c = $h.GetContext(); $d = [IO.File]::ReadAllBytes("$www$($c.Request.Url.LocalPath)"); $c.Response.ContentLength64 = $d.Length; $c.Response.OutputStream.Write($d, 0, $d.Length); $c.Response.Close() } }
  Start-Sleep 3
  $fw = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319"
  $refs = 'System.dll', 'System.Core.dll', 'System.Numerics.dll', 'System.Runtime.dll', 'System.Xaml.dll', 'System.Xml.dll', 'WPF\WindowsBase.dll', 'WPF\PresentationCore.dll', 'WPF\PresentationFramework.dll', 'System.Web.Extensions.dll', 'System.Management.dll', 'System.IO.Compression.dll', 'System.IO.Compression.FileSystem.dll', 'System.Windows.Forms.dll', 'System.Drawing.dll' | % { "/r:$fw\$_" }
  $refs += 'Windows.Foundation.winmd', 'Windows.Security.winmd', 'Windows.Storage.winmd' | % { "/r:$env:WINDIR\System32\WinMetadata\$_" }   # as in build.ps1
  $langs = Get-ChildItem "$g\src\lang\*.txt" | % { "/resource:$($_.FullName),BcnWallet.lang.$($_.Name)" }
  foreach ($case in 'badzip', 'badexe', 'good') {
    $t2 = [regex]::Replace($node, 'ZipUrl = "[^"]+"', "ZipUrl = `"http://127.0.0.1:$port/$case.zip`"")
    if ($case -eq 'badexe') { $t2 = [regex]::Replace($t2, 'ZipSha256 = "[^"]+"', "ZipSha256 = `"$(Sha "$T\www\badexe.zip")`"") }
    [IO.File]::WriteAllText("$T\src\Node.cs", $t2, (New-Object Text.UTF8Encoding $true))
    & "$fw\csc.exe" /nologo /target:library /codepage:65001 "/out:$T\$case.dll" $langs $refs (Get-ChildItem "$T\src\*.cs" | % FullName); if ($LASTEXITCODE) { throw 'compile' }
    [IO.File]::WriteAllText("$T\inst\walletd.exe", 'old walletd'); [IO.File]::WriteAllText("$T\inst\bytecoind.exe", 'old bytecoind')
    $nf = [Reflection.Assembly]::LoadFile("$T\$case.dll").GetType('BcnWallet.NodeFiles')
    $nf.GetField('dir', 'NonPublic,Static').SetValue($null, "$T\inst")
    $err = ''; try { $nf.GetMethod('Download').Invoke($null, @([Action[int]] { param($x) })) } catch { $err = $_.Exception.GetBaseException().Message }
    $kept = [IO.File]::ReadAllBytes("$T\inst\walletd.exe").Length -lt 100 -and [IO.File]::ReadAllBytes("$T\inst\bytecoind.exe").Length -lt 100
    if ($case -eq 'good') { Check 'good archive is installed' (-not $err -and (Sha "$T\inst\walletd.exe") -eq $pin['walletd.exe'] -and (Sha "$T\inst\bytecoind.exe") -eq $pin['bytecoind.exe']) $err }
    else { Check "$case refused, old programs kept" ($err -and $kept) $err.Substring(0, [Math]::Min(110, $err.Length)) }
    Check "$case leaves no partial files" (-not (Get-ChildItem "$T\inst\*.part"))
  }
  Stop-Job $srv; Remove-Job $srv -Force
  }

  if ($Part -in 'all', 'cache') {
  # 3
  $new = "$T\portable\BCNWallet\node"
  $mn = ((& "$new\walletd.exe" --create-mnemonic) | ? { $_.Trim().Split(' ').Count -ge 24 } | select -Last 1).Trim()
  New-Item -ItemType Directory "$T\w" | Out-Null; $ts = [DateTimeOffset]::UtcNow.AddHours(-12).ToUnixTimeSeconds(); $addr = @(); $first = $true
  foreach ($step in @('3.5.1', $OldNode), @('new after 3.5.1', $new), @('3.5.1 after new', $OldNode)) {
    $port = Free; $a = "--wallet-file=`"$T\w\t.wallet`" --data-folder=`"$T\w\data`" --walletd-bind-address=127.0.0.1:$port --bytecoind-remote-address=https://node.bytecoin.community:443"
    if ($first) { New-Item -ItemType Directory "$T\w\data" | Out-Null; $p = Go "$($step[1])\walletd.exe" "$a --create-wallet --launch-after-command --creation-timestamp=$ts" @($mn, '', 'pw-123', 'pw-123', '', '') "w$port" }
    else { $p = Go "$($step[1])\walletd.exe" $a @('pw-123', '', '') "w$port" }
    $s = $null; $start = $null; for ($i = 0; $i -lt 80 -and -not $p.HasExited; $i++) { Start-Sleep 2; try { $s = Rpc $port 'get_status'; if ($null -eq $start) { $start = $s.top_block_height }; if ($s.top_known_block_height -gt 3000000 -and $s.top_block_height -ge $s.top_known_block_height) { break } } catch {} }
    $ok = $s -and $s.top_known_block_height -gt 3000000 -and $s.top_block_height -ge $s.top_known_block_height
    Check "wallet cache: $($step[0]) synchronised" $ok "first answer at $start, now $($s.top_block_height)"
    if (-not $ok) { Get-Content "$T\w$port.out", "$T\w$port.err" -Tail 6 }
    if (-not $first) { Check "wallet cache: $($step[0]) did not start over" ($start -ge $prev) "previous program stopped at $prev" }
    $prev = $s.top_block_height; if ($ok) { $addr += (Rpc $port 'get_addresses').addresses[0] }; $first = $false
    if ($step[0] -ne '3.5.1 after new') { Start-Sleep $CommitWait }   # walletd 3.5.1 saves its cache every 111 s, a shorter run starts over (official build too)
    $p.Kill(); $null = $p.WaitForExit(8000)
  }
  Check 'the same address from both programs' ($addr.Count -eq 3 -and ($addr | select -Unique).Count -eq 1)
  }

  if ($Part -in 'all', 'chain') {
  # 4
  $new = "$T\portable\BCNWallet\node"
  $r = Free; $q = Free; New-Item -ItemType Directory "$T\chain" | Out-Null
  $p = Go "$new\bytecoind.exe" "--data-folder=`"$T\chain`" --bytecoind-bind-address=127.0.0.1:$r --p2p-bind-address=127.0.0.1:$q" @('') 'node'
  $s = $null; for ($i = 0; $i -lt 60 -and -not $p.HasExited; $i++) { Start-Sleep 3; try { $s = Rpc $r 'get_status'; if ($s.top_block_height -gt 2000) { break } } catch {} }
  Check 'new bytecoind synchronises mainnet from zero' ($s.top_block_height -gt 0 -and $s.outgoing_peer_count -gt 0 -and $s.top_known_block_height -gt 3600000) "height $($s.top_block_height), known $($s.top_known_block_height), peers $($s.outgoing_peer_count)"
  }
} catch { "ERROR $_"; $_.ScriptStackTrace; $fails += 'exception' }
finally {
  foreach ($p in $procs) { try { if (-not $p.HasExited) { $p.Kill(); $null = $p.WaitForExit(5000) } } catch {} }
  Get-Job | ? { $_.Command -like '*HttpListener*' } | Remove-Job -Force
  Start-Sleep 1; Remove-Item -Recurse -Force $T -ErrorAction SilentlyContinue
}
if ($fails.Count) { "RESULT: $($fails.Count) FAILED: $($fails -join '; ')"; exit 1 } else { 'RESULT: ALL OK' }
