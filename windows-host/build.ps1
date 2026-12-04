$ErrorActionPreference = "Stop"
$csc = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
$srcDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$distDir = Join-Path (Split-Path -Parent $srcDir) "dist"
if (!(Test-Path $distDir)) { New-Item -ItemType Directory -Force -Path $distDir | Out-Null }
$outExe = Join-Path $distDir "ZeroDeskHost.exe"
$manifest = Join-Path $srcDir "app.manifest"
$iconFile = Join-Path $srcDir "zerodesk.ico"

# Inject version & assembly metadata from CI env var (e.g. ZERODESK_VERSION_NAME=1.1.2) if provided
if ($env:ZERODESK_VERSION_NAME) {
    $cleanVer = ($env:ZERODESK_VERSION_NAME -replace '^v', '').Trim()
    $numVer = ($cleanVer -replace '[^0-9.].*$', '')
    $parts = $numVer.Split('.')
    $maj = if ($parts.Length -ge 1 -and $parts[0]) { $parts[0] } else { "1" }
    $min = if ($parts.Length -ge 2 -and $parts[1]) { $parts[1] } else { "0" }
    $pat = if ($parts.Length -ge 3 -and $parts[2]) { $parts[2] } else { "0" }
    $asmVer = "$maj.$min.$pat.0"
    $bi = @"
using System.Reflection;

[assembly: AssemblyTitle("ZeroDesk Host")]
[assembly: AssemblyDescription("Controle Remoto Ultra-Rápido Bidirecional Sem VPN")]
[assembly: AssemblyProduct("ZeroDesk")]
[assembly: AssemblyCompany("Mark Martins (@MarkMartinns)")]
[assembly: AssemblyCopyright("Copyright (c) 2026 Mark Martins (@MarkMartinns)")]
[assembly: AssemblyVersion("$asmVer")]
[assembly: AssemblyFileVersion("$asmVer")]

namespace ZeroDeskHost
{
    public static class BuildInfo
    {
        public const string Version = "$cleanVer";
    }
}
"@
    [System.IO.File]::WriteAllText((Join-Path $srcDir "BuildInfo.cs"), $bi, (New-Object System.Text.UTF8Encoding($false)))
}

$files = @(
    "BuildInfo.cs",
    "Program.cs",
    "Config.cs",
    "Protocol.cs",
    "Crypto.cs",
    "ScreenCapture.cs",
    "H264Encoder.cs",
    "H264Decoder.cs",
    "AudioCapture.cs",
    "AudioOutPlayer.cs",
    "ClipboardHelper.cs",
    "InputInjector.cs",
    "NatTraversal.cs",
    "NetworkServer.cs",
    "HostUpdater.cs",
    "QrGenerator.cs",
    "RemoteViewerForm.cs",
    "TrayUI.cs",
    "ZeroDeskService.cs"
) | ForEach-Object { Join-Path $srcDir $_ }

Write-Host "Compilando ZeroDeskHost.exe..."
& $csc /target:winexe /unsafe /optimize+ /platform:x64 /win32manifest:$manifest /win32icon:$iconFile `
    /r:System.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll /r:System.ServiceProcess.dll `
    /out:$outExe @files

if ($LASTEXITCODE -ne 0) {
    throw "Falha na compilação do ZeroDeskHost.exe"
}
$sizeKB = [math]::Round((Get-Item $outExe).Length / 1024, 1)
Write-Host "OK! ZeroDeskHost.exe compilado com sucesso ($sizeKB KB): $outExe"
