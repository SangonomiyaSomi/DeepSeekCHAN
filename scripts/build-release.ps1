param(
    [string]$Configuration = 'Release',
    [string]$Output = 'release'
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$project = Join-Path $root 'app\DeepSeekCHAN.App.csproj'
$target = Join-Path $root $Output
$stage = Join-Path $target 'DeepSeekCHAN'
$version = ([regex]::Match((Get-Content -LiteralPath $project -Raw), '<Version>\s*([^<]+?)\s*</Version>')).Groups[1].Value
if (-not $version) { throw '无法从 csproj 读取 Version' }

if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
New-Item -ItemType Directory -Force $stage | Out-Null

# 注意：不要额外传 -r，RID 已在 csproj 的 RuntimeIdentifiers 里；附加 -r 会导致 .xbf / .pri 不进入发布目录。
dotnet publish $project -c $Configuration -p:Platform=x64 --self-contained true -o $stage

# 开源发布版不包含 O&O 的版权文件
$oo = Join-Path $stage 'Assets\OODefrag'
if (Test-Path $oo) {
    Get-ChildItem $oo -File | Where-Object { $_.Extension -in '.exe', '.dll', '.json' -and $_.Name -ne 'README.md' } | Remove-Item -Force
}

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

$zip = Join-Path $target ('DeepSeekCHAN-' + $version + '.zip')
if (Test-Path $zip) { Remove-Item $zip -Force }
Compress-Archive -Path (Join-Path $stage '*') -DestinationPath $zip
Write-Host ('Release: ' + $zip)
