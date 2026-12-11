param(
    [string]$Configuration = 'Release',
    [string]$Output = 'release'
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$project = Join-Path $root 'app\DeepSeekCHAN.App.csproj'
$target = Join-Path $root $Output
$stage = Join-Path $target 'DeepSeekCHAN-win-x64'

if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
New-Item -ItemType Directory -Force $stage | Out-Null

dotnet publish $project -c $Configuration -p:Platform=x64 -r win-x64 --self-contained true -o $stage

# 开源发布版不包含 O&O 的版权文件
$oo = Join-Path $stage 'Assets\OODefrag'
if (Test-Path $oo) {
    Get-ChildItem $oo -File | Where-Object { $_.Extension -in '.exe', '.dll', '.json' -and $_.Name -ne 'README.md' } | Remove-Item -Force
}

$zip = Join-Path $target ('DeepSeekCHAN-win-x64-' + (Get-Date -Format 'yyyyMMdd') + '.zip')
if (Test-Path $zip) { Remove-Item $zip -Force }
Compress-Archive -Path (Join-Path $stage '*') -DestinationPath $zip
Write-Host ('Release: ' + $zip)
