# Tests how src\Hello.cs stores the password. Shows no Windows Hello prompt.
#   powershell -ExecutionPolicy Bypass -File tools\test-hello.ps1
$ErrorActionPreference = 'Stop'
$g = Split-Path $PSScriptRoot; $fw = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319"; $exe = "$g\obj\TestHello-$PID.exe"
New-Item -ItemType Directory -Force "$g\obj" | Out-Null
$refs = 'System.dll', 'System.Core.dll', 'System.Numerics.dll', 'System.Xaml.dll', 'System.Xml.dll', 'WPF\WindowsBase.dll', 'WPF\PresentationCore.dll', 'WPF\PresentationFramework.dll',
  'System.Web.Extensions.dll', 'System.Management.dll', 'System.IO.Compression.dll', 'System.IO.Compression.FileSystem.dll', 'System.Windows.Forms.dll', 'System.Drawing.dll', 'System.Runtime.dll' | ForEach-Object { "/r:$fw\$_" }
$refs += 'Windows.Foundation.winmd', 'Windows.Security.winmd', 'Windows.Storage.winmd' | ForEach-Object { "/r:$env:WINDIR\System32\WinMetadata\$_" }
$langs = Get-ChildItem "$g\src\lang\*.txt" | ForEach-Object { "/resource:$($_.FullName),BcnWallet.lang.$($_.Name)" }
& "$fw\csc.exe" /nologo /target:exe /platform:x64 /codepage:65001 /main:TestHello "/out:$exe" $refs $langs "$g\tools\TestHello.cs" (Get-ChildItem "$g\src\*.cs" | ForEach-Object FullName)
if ($LASTEXITCODE) { throw 'build failed' }
& $exe; $rc = $LASTEXITCODE; Remove-Item $exe -ErrorAction SilentlyContinue; exit $rc
