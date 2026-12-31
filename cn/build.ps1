# 国服汉化版构建：上游源码 + 译文表 → upstream/source-cn/（生成的，不提交）→ cn/out/
#   pwsh cn/sync.ps1                取上游源码（版本记在 cn/upstream.json）
#   pwsh cn/build.ps1               构建
#   pwsh cn/build.ps1 -Out 文件夹    编到别处（游戏正从 cn/out 加载插件时用）
#   pwsh cn/build.ps1 -Update       只更新译文表和 待翻译.tsv：收下填好的译文，列出还没翻的
#   -Lenient                        自动发版用：译文有错的地方、对不上的补丁跳过，那几处显示英文，不中断构建
param([switch]$Update, [switch]$Lenient, [string]$Dalamud = $(if($env:DALAMUD_HOME) { $env:DALAMUD_HOME } else { "$env:APPDATA\XIVLauncherCN\addon\Hooks\dev" }), [string]$Out = "$PSScriptRoot\out")
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$upstream = "$root\upstream"; $source = "$upstream\source"; $stage = "$upstream\source-cn"; $packs = "$Out-packs"; $strings = "$PSScriptRoot\strings"; $todo = "$PSScriptRoot\待翻译.tsv"
function Invoke-Checked { param([scriptblock]$Run) & $Run; if($LASTEXITCODE) { throw "失败（$LASTEXITCODE）：$Run" } }
if(-not (Test-Path $source)) { throw '还没有上游源码，先运行 pwsh cn/sync.ps1' }

Invoke-Checked { dotnet build "$PSScriptRoot\Localizer" -c Release -v q -nologo }
$tool = "$PSScriptRoot\Localizer\bin\Release\net10.0\Localizer.exe"
if($Update) {
    Invoke-Checked { & $tool extract $source $strings }
    Invoke-Checked { & $tool fill $source $strings "$PSScriptRoot\通用词.tsv" }
    Invoke-Checked { & $tool take $source $strings $todo }
    Invoke-Checked { & $tool pending $source $strings $todo }
    Invoke-Checked { & $tool stats $source $strings }
    return
}
if(-not (Test-Path "$Dalamud\Dalamud.dll")) { throw "没找到国服 Dalamud：$Dalamud" }

# 译好的源码。.cs 以外的（csproj、图片、道具清单……）原样照抄
Invoke-Checked { & $tool apply $source $strings $stage $(if($Lenient) { 'lenient' } else { 'strict' }) }
Get-ChildItem $source -Directory | ForEach-Object { Copy-Item $_.FullName $stage -Recurse -Force }
Copy-Item "$source\GrabbySlappy.csproj", "$PSScriptRoot\GrabbySlappy.json" $stage -Force

# 上游仓库不带的音效、模型、图片：从同版本官方包里取
$stamp = "$stage\assets.txt"
$hash = (Get-FileHash "$upstream\latest.zip").Hash
if(-not (Test-Path $stamp) -or (Get-Content $stamp -Raw).Trim() -ne $hash) {
    foreach($old in 'Sounds', 'LeashFiles', 'HeartUi') { if(Test-Path "$stage\$old") { Remove-Item "$stage\$old" -Recurse } }
    Invoke-Checked { & $tool assets "$upstream\latest.zip" $stage }
    Set-Content $stamp $hash
}

# 版本号：上游的前三段 + 国服自己的修订号（同一个上游版本补了译文就加一）
$pin = Get-Content "$PSScriptRoot\upstream.json" -Raw | ConvertFrom-Json
$version = (($pin.version -split '\.')[0..2] -join '.') + ".$($pin.revision)"
$project = "$stage\GrabbySlappy.csproj"
$text = (Get-Content $project -Raw) -replace '<Version>[^<]*</Version>', "<Version>$version</Version>" -replace '<VersionComponents>\d</VersionComponents>', '<VersionComponents>4</VersionComponents>'
Set-Content $project $text -NoNewline

# 音效不进安装包，打成分包，进游戏后再下载。对应的补丁对不上时就照旧放进安装包
$skipped = @(Get-Content "$stage\跳过的补丁.txt")
Copy-Item "$PSScriptRoot\分包\*.cs" $stage -Force
if(Test-Path $packs) { Remove-Item "$packs\GrabbySlappy.*.zip" }
if($skipped -contains '音效分包') { Remove-Item "$stage\CnPacks.cs" } else {
    Invoke-Checked { & $tool packs $stage "$PSScriptRoot\分包\分包.json" "$PSScriptRoot\mirrors.json" $packs }
}

$env:DALAMUD_HOME = $Dalamud
Invoke-Checked { dotnet build $project -c Release -p:Platform=x64 -v q -nologo -o $Out }
Write-Host "完成：$version → $Out（分包：$packs）"
