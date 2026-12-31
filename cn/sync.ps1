# 取上游源码到 upstream/（不提交）。版本记在 cn/upstream.json
#   pwsh cn/sync.ps1            按记下的那个提交
#   pwsh cn/sync.ps1 -Latest    换成上游最新的，并更新 upstream.json
param([switch]$Latest)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$to = "$root\upstream"; $file = "$PSScriptRoot\upstream.json"
$url = 'https://github.com/CandyAppleUwU/SlappyGrabby.git'
function Invoke-Checked { param([scriptblock]$Run) & $Run; if($LASTEXITCODE) { throw "失败（$LASTEXITCODE）：$Run" } }
$pin = Get-Content $file -Raw | ConvertFrom-Json
$commit = $pin.commit
if($Latest) {
    $commit = ((git ls-remote $url refs/heads/main) -split '\s')[0]
    if($commit -notmatch '^[0-9a-f]{40}$') { throw '问不到上游最新的提交' }
}
if(-not (Test-Path "$to\.git")) { Invoke-Checked { git init -q $to }; Invoke-Checked { git -C $to remote add origin $url } }
Invoke-Checked { git -C $to fetch -q --depth 1 origin $commit }
# 只有上游出了新版本才换：它每隔几小时还会提交一次下载统计
if($Latest) {
    $version = (git -C $to show FETCH_HEAD:version.txt).Trim()
    if($version -ne $pin.version) {
        [ordered]@{ commit = $commit; version = $version; revision = 0 } | ConvertTo-Json | Set-Content $file
        Write-Host "上游 $($pin.version) → $version"
    } elseif($commit -ne $pin.commit) {
        $commit = $pin.commit
        Invoke-Checked { git -C $to fetch -q --depth 1 origin $commit }
    }
}
Invoke-Checked { git -C $to -c advice.detachedHead=false checkout -q -f FETCH_HEAD }
Invoke-Checked { git -C $to submodule update -q --init --force --depth 1 }
Write-Host "上游 $((Get-Content "$to\version.txt" -Raw).Trim())（$($commit.Substring(0, 8))）"
