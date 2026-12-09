# 用系统自带的 C# 编译器编出 dist\微信磨砂.exe。不需要另外安装 .NET。
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
Set-Location -LiteralPath $root
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path -LiteralPath $csc)) {
    Write-Error "找不到系统编译器：$csc"
}
$dist = Join-Path $root 'dist'
New-Item -ItemType Directory -Force -Path $dist | Out-Null
$name = -join @(
    [char]0x5FAE, [char]0x4FE1, [char]0x78E8, [char]0x7802, '.exe'
)
$out = Join-Path $dist $name
& $csc /nologo /t:winexe /optimize+ /codepage:65001 `
    "/win32manifest:$root\app.manifest" `
    "/out:$out" `
    /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Core.dll `
    "$root\Program.cs"
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
Copy-Item -LiteralPath (Join-Path $root 'app.config') -Destination ($out + '.config') -Force
Write-Host "已编出 $out"
