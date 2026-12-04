$ErrorActionPreference = "Stop"
$csc = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
$srcDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$distDir = Join-Path (Split-Path -Parent $srcDir) "dist"
if (!(Test-Path $distDir)) { New-Item -ItemType Directory -Force -Path $distDir | Out-Null }
$outExe = Join-Path $distDir "ZeroDeskHost.exe"
$manifest = Join-Path $srcDir "app.manifest"
$iconFile = Join-Path $srcDir "zerodesk.ico"

# Inject version from CI env var (e.g. ZERODESK_VERSION_NAME=1.1.0) if provided
if ($env:ZERODESK_VERSION_NAME) {
    $cleanVer = ($env:ZERODESK_VERSION_NAME -replace '^v', '').Trim()
    $bi = "namespace ZeroDeskHost`r`n{`r`n    public static class BuildInfo`r`n    {`r`n        public const string Version = `"$cleanVer`";`r`n    }`r`n}`r`n"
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
    "InputInjector.cs",
    "NatTraversal.cs",
    "NetworkServer.cs",
    "HostUpdater.cs",
    "QrGenerator.cs",
    "RemoteViewerForm.cs",
    "TrayUI.cs"
) | ForEach-Object { Join-Path $srcDir $_ }

Write-Host "Compilando ZeroDeskHost.exe..."
& $csc /target:winexe /unsafe /optimize+ /platform:x64 /win32manifest:$manifest /win32icon:$iconFile `
    /r:System.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll `
    /out:$outExe @files

if ($LASTEXITCODE -ne 0) {
    throw "Falha na compilação do ZeroDeskHost.exe"
}
$sizeKB = [math]::Round((Get-Item $outExe).Length / 1024, 1)
Write-Host "OK! ZeroDeskHost.exe compilado com sucesso ($sizeKB KB): $outExe"
