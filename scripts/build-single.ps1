param(
    [string]$Configuration = 'Release',
    [string]$Output = 'release'
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$project = Join-Path $root 'app\DeepSeekCHAN.App.csproj'
$launcher = Join-Path $root 'tools\Launcher\Launcher.csproj'
$target = Join-Path $root $Output
$stage = Join-Path $target 'single-stage'

if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
New-Item -ItemType Directory -Force $stage | Out-Null

# 这个版本用于本地使用，保留 O&O Defrag 的 CLI/代理与许可备份。
dotnet publish $project -c $Configuration -p:Platform=x64 --self-contained true -o $stage

# WinUI 的 .xbf/.pri 不会随 dotnet publish 复制，从 Release 构建输出补齐。
$buildOut = Join-Path $root 'app/bin/win-x64/Release'
if (Test-Path $buildOut) {
    $needed = Get-ChildItem $buildOut -Recurse -File | Where-Object { $_.Extension -in '.xbf', '.pri' }
    foreach ($file in $needed) {
        $relative = $file.FullName.Substring($buildOut.Length + 1)
        $dest = Join-Path $stage $relative
        New-Item -ItemType Directory -Force (Split-Path $dest) | Out-Null
        Copy-Item $file.FullName $dest -Force
    }
}

$payload = Join-Path $root 'tools\Launcher\payload.zip'
if (Test-Path $payload) { Remove-Item $payload -Force }
Compress-Archive -Path (Join-Path $stage '*') -DestinationPath $payload -CompressionLevel Optimal

$single = Join-Path $target 'DeepSeekCHAN-win-x64-single.exe'
dotnet publish $launcher -c Release -o (Join-Path $target 'single-launcher')
Copy-Item (Join-Path $target 'single-launcher\DeepSeekCHAN-single.exe') $single -Force

$zipSize = (Get-Item $single).Length
Write-Host ('Single exe: ' + $single + '  (' + [math]::Round($zipSize / 1MB, 1) + ' MB)')
