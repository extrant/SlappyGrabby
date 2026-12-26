# 国服汉化版构建：source/ + 译文表 → source-cn/（生成的，不提交）→ cn/out/
#   pwsh cn/build.ps1              只构建，不改 source/ 里的任何文件
#   pwsh cn/build.ps1 -Out 文件夹   编到别处（游戏正从 cn/out 加载插件时用）
#   pwsh cn/build.ps1 -Update      同步上游之后先跑这个：把新文本收进译文表
param([switch]$Update, [string]$Dalamud = "$env:APPDATA\XIVLauncherCN\addon\Hooks\dev", [string]$Out = "$PSScriptRoot\out")
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$source = "$root\source"; $stage = "$root\source-cn"; $packs = "$Out-packs"; $strings = "$PSScriptRoot\strings"
function Invoke-Checked { param([scriptblock]$Run) & $Run; if($LASTEXITCODE) { throw "失败（$LASTEXITCODE）：$Run" } }

Invoke-Checked { dotnet build "$PSScriptRoot\Localizer" -c Release -v q -nologo }
$tool = "$PSScriptRoot\Localizer\bin\Release\net10.0\Localizer.exe"
if($Update) {
    Invoke-Checked { & $tool extract $source $strings }
    Invoke-Checked { & $tool fill $source $strings "$PSScriptRoot\通用词.tsv" }
    Invoke-Checked { & $tool stats $source $strings }
    return
}
if(-not (Test-Path "$Dalamud\Dalamud.dll")) { throw "没找到国服 Dalamud：$Dalamud" }

# 译好的源码
Invoke-Checked { & $tool apply $source $strings $stage }
Copy-Item "$source\GrabbySlappy.csproj", "$PSScriptRoot\GrabbySlappy.json" $stage -Force
foreach($folder in 'Ears', 'PropUi') { Copy-Item "$source\$folder" $stage -Recurse -Force }

# 上游仓库不带的音效、模型、道具包：从同版本官方包里取
$version = (Get-Content "$root\version.txt" -Raw).Trim()
$stamp = "$stage\assets.txt"
$hash = (Get-FileHash "$root\latest.zip").Hash
if(-not (Test-Path $stamp) -or (Get-Content $stamp -Raw).Trim() -ne $hash) {
    Invoke-Checked { & $tool assets "$root\latest.zip" $stage }
    Set-Content $stamp $hash
}

# 音效和 RP 道具不进安装包，各打成一个分包，进游戏后再下载
Copy-Item "$PSScriptRoot\分包\*.cs" $stage -Force
Invoke-Checked { & $tool packs $stage "$PSScriptRoot\分包\分包.json" "$PSScriptRoot\mirrors.json" $packs }
if(Test-Path "$Out\GrabbySlappy.RpProps.zip") { Remove-Item "$Out\GrabbySlappy.RpProps.zip" }   # 分包之前的版本留下的

$env:DALAMUD_HOME = $Dalamud
Invoke-Checked { dotnet build "$stage\GrabbySlappy.csproj" -c Release -p:Platform=x64 -v q -nologo -o $Out }
Write-Host "完成：$version → $Out（分包：$packs）"
