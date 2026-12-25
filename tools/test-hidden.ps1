# Tests of the hidden-amounts engine (src\Hidden.cs + hlnative.dll) against the layer's test vectors.
#   powershell -ExecutionPolicy Bypass -File tools\test-hidden.ps1 -Vectors <hl-vectors.json> [-Live <layer api of the test network>]
param([Parameter(Mandatory = $true)][string]$Vectors, [string]$Live = '')
$ErrorActionPreference = 'Stop'
$g = Split-Path $PSScriptRoot
$fw = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319"
New-Item -ItemType Directory -Force "$g\obj" | Out-Null
$exe = "$g\obj\TestHidden-$PID.exe"
$refs = 'System.dll', 'System.Core.dll', 'System.Numerics.dll', 'System.Web.Extensions.dll' | ForEach-Object { "/r:$fw\$_" }
& "$fw\csc.exe" /nologo /target:exe /platform:x64 /optimize+ /codepage:65001 "/out:$exe" $refs "$g\tools\TestHidden.cs" "$g\src\Hidden.cs" "$g\src\BcnAddress.cs" "$g\src\Rpc.cs" "$g\src\L.cs"
if ($LASTEXITCODE) { throw 'build failed' }
$a = @("$g\hlnative.dll", (Resolve-Path $Vectors).Path); if ($Live) { $a += $Live }
& $exe $a
$rc = $LASTEXITCODE; Remove-Item $exe -ErrorAction SilentlyContinue
exit $rc
