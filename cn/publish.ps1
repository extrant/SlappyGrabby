# 发版：先传音效分包，再传插件本体，最后写库链（repo.json、repo-mirror.json）。GitHub 自动流程用，要有 gh 和 GH_TOKEN
#   pwsh cn/publish.ps1 -DryRun   只写库链，不上传
param([string]$Repo = 'extrant/SlappyGrabby', [string]$Out = "$PSScriptRoot\out", [switch]$DryRun)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$stage = "$root\upstream\source-cn"
$mirror = 'https://gh-proxy.org/'
function Invoke-Checked { param([scriptblock]$Run) & $Run; if($LASTEXITCODE) { throw "失败（$LASTEXITCODE）：$Run" } }

$pin = Get-Content "$PSScriptRoot\upstream.json" -Raw | ConvertFrom-Json
$zip = "$Out\GrabbySlappy\latest.zip"
$made = Get-Content "$Out\GrabbySlappy\GrabbySlappy.json" -Raw | ConvertFrom-Json
$version = (($pin.version -split '\.')[0..2] -join '.') + ".$($pin.revision)"
if($made.AssemblyVersion -ne $version) { throw "编出来的是 $($made.AssemblyVersion)，应为 $version" }
$tag = "v$version"
$left = @(Get-Content "$PSScriptRoot\待翻译.tsv").Count - 1
$notes = @("国服汉化版，跟随上游 [$($pin.version)](https://github.com/CandyAppleUwU/SlappyGrabby/tree/$($pin.commit))。通过库链安装，不用手动下载。", '',
    $(if($left -gt 0) { "还有 $left 句没有翻译，暂时显示英文：[待翻译.tsv](https://github.com/$Repo/blob/cn/cn/待翻译.tsv)" } else { '界面文字已全部翻译。' }), '',
    '`source-cn.zip` 是这个版本译好的完整源码（GPL-3.0）。') -join "`n"

$count = 0
if(-not $DryRun) {
    # 分包按内容命名，已经在上面的不用再传；旧的留着，没更新插件的人还要用
    $have = @(gh release view packs --repo $Repo --json assets --jq '.assets[].name')
    if($LASTEXITCODE) { throw '看不到 packs 这个 Release' }
    foreach($pack in Get-ChildItem "$Out-packs\*.zip" -ErrorAction SilentlyContinue) {
        if($have -notcontains $pack.Name) { Invoke-Checked { gh release upload packs $pack.FullName --repo $Repo } ; Write-Host "已上传 $($pack.Name)" }
    }
    $code = "$Out\source-cn.zip"
    if(Test-Path $code) { Remove-Item $code }
    Compress-Archive (Get-ChildItem $stage -File | Where-Object Extension -In '.cs', '.csproj', '.json') $code
    gh release view $tag --repo $Repo *> $null
    if($LASTEXITCODE) { Invoke-Checked { gh release create $tag $zip $code --repo $Repo --target cn --latest --title $version --notes $notes } }
    else { Invoke-Checked { gh release upload $tag $zip $code --repo $Repo --clobber } }
    $count = [int](gh api --paginate "repos/$Repo/releases" --jq '.[].assets[] | select(.name == "latest.zip") | .download_count' | Measure-Object -Sum).Sum
}

$link = "https://github.com/$Repo/releases/download/$tag/latest.zip"
$raw = "https://raw.githubusercontent.com/$Repo/cn"
foreach($to in @{ File = 'repo.json'; By = '' }, @{ File = 'repo-mirror.json'; By = $mirror }) {
    $one = [ordered]@{}
    foreach($p in (Get-Content "$PSScriptRoot\GrabbySlappy.json" -Raw | ConvertFrom-Json).PSObject.Properties) { $one[$p.Name] = $p.Value }
    $one.IconUrl = "$($to.By)$raw/images/icon.png"
    $one.AssemblyVersion = $one.TestingAssemblyVersion = $version
    $one.TestingDalamudApiLevel = $one.DalamudApiLevel
    $one.IsTestingExclusive = $false
    $one.DownloadLinkInstall = $one.DownloadLinkUpdate = $one.DownloadLinkTesting = "$($to.By)$link"
    $one.LastUpdate = [DateTimeOffset]::UtcNow.ToUnixTimeSeconds()
    $one.DownloadCount = $count
    ConvertTo-Json @($one) -Depth 5 | Set-Content "$root\$($to.File)"
}
Write-Host "库链：$version"
