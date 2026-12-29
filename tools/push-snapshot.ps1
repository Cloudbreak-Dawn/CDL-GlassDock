# 把当前工作区整棵树作为一个「孤儿提交」推上去（不保留远端旧历史，适合脱敏后覆盖）
# 直连 git push 会被重置，所以走 api.github.com
[CmdletBinding()]
param(
    [string]$Owner  = 'Cloudbreak-Dawn',
    [string]$Repo   = 'CDL-GlassDock',
    [string]$Branch = 'main'
)
$ErrorActionPreference = 'Stop'
Set-Location (Split-Path $PSScriptRoot -Parent)

$tmp = Join-Path $env:TEMP 'cdlpush'
New-Item -ItemType Directory -Force -Path $tmp | Out-Null

function WriteJson($obj, $name) {
    $p = Join-Path $tmp $name
    [System.IO.File]::WriteAllText($p, ($obj | ConvertTo-Json -Depth 8 -Compress), [System.Text.UTF8Encoding]::new($false))
    return $p
}
function GhApi([string]$Method, [string]$Path, [string]$BodyFile) {
    if ($BodyFile) { $r = gh api --method $Method $Path --input $BodyFile 2>&1 } else { $r = gh api --method $Method $Path 2>&1 }
    if ($LASTEXITCODE -ne 0) { throw "gh api $Method $Path 失败：$r" }
    return ($r | Out-String)
}

$files = @(git ls-files)
Write-Host ("文件数: " + $files.Count)

# 空仓库：blob 接口会 409，先造一个种子提交把仓库"点着"
$hasRef = $true
try { gh api "repos/$Owner/$Repo/git/ref/heads/$Branch" 2>&1 | Out-Null; if ($LASTEXITCODE -ne 0) { $hasRef = $false } } catch { $hasRef = $false }
if (-not $hasRef) {
    Write-Host '仓库还是空的，先建种子提交…'
    $seedB64 = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes('seed'))
    gh api --method PUT "repos/$Owner/$Repo/contents/.gitkeep" `
        -f message='seed' -f content=$seedB64 -f branch=$Branch 2>&1 | Out-Null
    if ($LASTEXITCODE -ne 0) { throw '种子提交失败' }
}

$entries = @(); $i = 0
foreach ($f in $files) {
    $i++
    $bytes = [System.IO.File]::ReadAllBytes((Join-Path (Get-Location) $f))
    $bf = WriteJson @{ content = [Convert]::ToBase64String($bytes); encoding = 'base64' } ("blob$i.json")
    $resp = GhApi -Method POST -Path "repos/$Owner/$Repo/git/blobs" -BodyFile $bf | ConvertFrom-Json
    $entries += [pscustomobject]@{ path = $f.Replace('\','/'); mode = '100644'; type = 'blob'; sha = $resp.sha }
    Write-Host ("  [{0}/{1}] {2}" -f $i, $files.Count, $f)
}

$tree = GhApi -Method POST -Path "repos/$Owner/$Repo/git/trees" -BodyFile (WriteJson @{ tree = $entries } 'tree.json') | ConvertFrom-Json
Write-Host ("tree: " + $tree.sha)

$msg = (git log -1 --pretty=%B).Trim()
$localSha = (git rev-parse HEAD).Trim()
$commit = GhApi -Method POST -Path "repos/$Owner/$Repo/git/commits" `
    -BodyFile (WriteJson @{ message = "$msg`n`n本地对应提交: $localSha"; tree = $tree.sha; parents = @() } 'commit.json') |
    ConvertFrom-Json
Write-Host ("commit(孤儿根提交): " + $commit.sha)

$ref = GhApi -Method PATCH -Path "repos/$Owner/$Repo/git/refs/heads/$Branch" `
    -BodyFile (WriteJson @{ sha = $commit.sha; force = $true } 'ref.json') | ConvertFrom-Json
Write-Host ("ref: " + $ref.ref + " -> " + $ref.object.sha.Substring(0, 8))

# 默认分支确保是 $Branch
try { GhApi -Method PATCH -Path "repos/$Owner/$Repo" -BodyFile (WriteJson @{ default_branch = $Branch } 'def.json') | Out-Null } catch { }
Write-Host ("RESULT_URL=https://github.com/$Owner/$Repo")
Write-Host ("RESULT_SHA=" + $commit.sha)