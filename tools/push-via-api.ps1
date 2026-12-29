# 用 GitHub REST API 推送（直连 git push 会被重置，改走 api.github.com）
# 空仓库不能直接建 blob，先提交一个种子文件，再把整棵树提交上去覆盖
$ErrorActionPreference = 'Stop'
Set-Location (Split-Path  -Parent)

$owner = 'Cloudbreak-Dawn'
$repo  = 'CDL-GlassDock'
$branch = 'main'
$tmp   = Join-Path $env:TEMP 'cdlpush'
New-Item -ItemType Directory -Force -Path $tmp | Out-Null

function WriteJson($obj, $name) {
    $p = Join-Path $tmp $name
    [System.IO.File]::WriteAllText($p, ($obj | ConvertTo-Json -Depth 8 -Compress), [System.Text.UTF8Encoding]::new($false))
    return $p
}

function GhApi {
    param([string]$Method, [string]$Path, [string]$BodyFile)
    if ($BodyFile) { $r = gh api --method $Method $Path --input $BodyFile 2>&1 }
    else           { $r = gh api --method $Method $Path 2>&1 }
    if ($LASTEXITCODE -ne 0) { throw "gh api $Method $Path 失败：$r" }
    return ($r | Out-String)
}

# 本地分支改名成 main，跟远端一致
$cur = git rev-parse --abbrev-ref HEAD
if ($cur -ne 'main') { git branch -m $cur main; Write-Host "本地分支 $cur -> main" }

# 1) 种子提交（空仓库的起手式）
$seed = @{
    message = 'seed: 初始化仓库'
    content = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes('seed'))
    branch  = $branch
} | ConvertTo-Json -Compress
$seedFile = WriteJson $seed 'seed.json'
$seedResp = GhApi -Method PUT -Path "repos/$owner/$repo/contents/.gitkeep" -BodyFile $seedFile | ConvertFrom-Json
$parentSha = $seedResp.commit.sha
Write-Host ("种子提交: " + $parentSha.Substring(0,8))

# 2) 逐个文件上传 blob
$files = @(git ls-files)
Write-Host ("文件数: " + $files.Count)
$entries = @()
$i = 0
foreach ($f in $files) {
    $i++
    $bytes = [System.IO.File]::ReadAllBytes((Join-Path (Get-Location) $f))
    $body = @{ content = [Convert]::ToBase64String($bytes); encoding = 'base64' }
    $bf = WriteJson $body ("blob" + $i + ".json")
    $resp = GhApi -Method POST -Path "repos/$owner/$repo/git/blobs" -BodyFile $bf | ConvertFrom-Json
    $entries += [pscustomobject]@{ path = $f.Replace('\','/'); mode = '100644'; type = 'blob'; sha = $resp.sha }
    Write-Host ("  [{0}/{1}] {2}" -f $i, $files.Count, $f)
}

# 3) 建树
$tree = GhApi -Method POST -Path "repos/$owner/$repo/git/trees" -BodyFile (WriteJson @{ tree = $entries } 'tree.json') | ConvertFrom-Json
Write-Host ("tree: " + $tree.sha)

# 4) 提交
$msg = (git log -1 --pretty=%B).Trim()
$localSha = (git rev-parse HEAD).Trim()
$commitBody = @{
    message = "$msg`n`n本地对应提交: $localSha"
    tree    = $tree.sha
    parents = @($parentSha)
}
$commit = GhApi -Method POST -Path "repos/$owner/$repo/git/commits" -BodyFile (WriteJson $commitBody 'commit.json') | ConvertFrom-Json
Write-Host ("commit: " + $commit.sha)

# 5) 更新分支引用
$ref = GhApi -Method PATCH -Path "repos/$owner/$repo/git/refs/heads/$branch" -BodyFile (WriteJson @{ sha = $commit.sha; force = $true } 'ref.json') | ConvertFrom-Json
Write-Host ("ref: " + $ref.ref + " -> " + $ref.object.sha.Substring(0,8))

# 6) 默认分支
GhApi -Method PATCH -Path "repos/$owner/$repo" -BodyFile (WriteJson @{ default_branch = $branch } 'def.json') | Out-Null
Write-Host '默认分支已设为 main'
Write-Host ("RESULT_URL=https://github.com/$owner/$repo")
Write-Host ("RESULT_SHA=" + $commit.sha)
