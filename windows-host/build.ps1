$ErrorActionPreference = "Stop"
$csc = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
$srcDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$distDir = Join-Path (Split-Path -Parent $srcDir) "dist"
if (!(Test-Path $distDir)) { New-Item -ItemType Directory -Force -Path $distDir | Out-Null }
$outExe = Join-Path $distDir "ZeroDeskHost.exe"

$files = @(
    "Program.cs",
    "Config.cs",
    "Protocol.cs",
    "Crypto.cs",
    "ScreenCapture.cs",
    "H264Encoder.cs",
    "AudioCapture.cs",
    "InputInjector.cs",
    "NatTraversal.cs",
    "NetworkServer.cs",
    "QrGenerator.cs",
    "TrayUI.cs"
) | ForEach-Object { Join-Path $srcDir $_ }

Write-Host "Compilando ZeroDeskHost.exe..."
& $csc /target:winexe /unsafe /optimize+ /platform:x64 `
    /r:System.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll `
    /out:$outExe @files

if ($LASTEXITCODE -ne 0) {
    throw "Falha na compilação do ZeroDeskHost.exe"
}
$sizeKB = [math]::Round((Get-Item $outExe).Length / 1024, 1)
Write-Host "OK! ZeroDeskHost.exe compilado com sucesso ($sizeKB KB): $outExe"
