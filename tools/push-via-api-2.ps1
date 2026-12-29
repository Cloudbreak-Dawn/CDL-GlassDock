# 推送第二步：种子提交已存在，上传全部文件 -> 建树 -> 提交 -> 更新 main
$ErrorActionPreference = 'Stop'
Set-Location (Split-Path  -Parent)

$owner='Cloudbreak-Dawn'; $repo='CDL-GlassDock'; $branch='main'
$tmp = Join-Path $env:TEMP 'cdlpush'
New-Item -ItemType Directory -Force -Path $tmp | Out-Null

function WriteJson($obj,$name){
    $p = Join-Path $tmp $name
    [System.IO.File]::WriteAllText($p, ($obj | ConvertTo-Json -Depth 8 -Compress), [System.Text.UTF8Encoding]::new($false))
    return $p
}
function GhApi([string]$Method,[string]$Path,[string]$BodyFile){
    if($BodyFile){ $r = gh api --method $Method $Path --input $BodyFile 2>&1 } else { $r = gh api --method $Method $Path 2>&1 }
    if($LASTEXITCODE -ne 0){ throw "gh api $Method $Path 失败：$r" }
    return ($r | Out-String)
}

$refInfo = (gh api "repos/$owner/$repo/git/ref/heads/$branch" | Out-String | ConvertFrom-Json)
$parentSha = $refInfo.object.sha
Write-Host ("当前 $branch = " + $parentSha.Substring(0,8))

$files = @(git ls-files)
$entries = @(); $i = 0
foreach($f in $files){
    $i++
    $bytes = [System.IO.File]::ReadAllBytes((Join-Path (Get-Location) $f))
    $bf = WriteJson @{ content = [Convert]::ToBase64String($bytes); encoding = 'base64' } ("blob$i.json")
    $resp = GhApi -Method POST -Path "repos/$owner/$repo/git/blobs" -BodyFile $bf | ConvertFrom-Json
    $entries += [pscustomobject]@{ path = $f.Replace('\','/'); mode='100644'; type='blob'; sha=$resp.sha }
    Write-Host ("  [{0}/{1}] {2}" -f $i,$files.Count,$f)
}

$tree = GhApi -Method POST -Path "repos/$owner/$repo/git/trees" -BodyFile (WriteJson @{ tree = $entries } 'tree.json') | ConvertFrom-Json
Write-Host ("tree: " + $tree.sha)

$msg = (git log -1 --pretty=%B).Trim()
$localSha = (git rev-parse HEAD).Trim()
$commitBody = @{ message = "$msg`n`n本地对应提交: $localSha"; tree = $tree.sha; parents = @($parentSha) }
$commit = GhApi -Method POST -Path "repos/$owner/$repo/git/commits" -BodyFile (WriteJson $commitBody 'commit.json') | ConvertFrom-Json
Write-Host ("commit: " + $commit.sha)

$ref = GhApi -Method PATCH -Path "repos/$owner/$repo/git/refs/heads/$branch" -BodyFile (WriteJson @{ sha = $commit.sha; force = $true } 'ref.json') | ConvertFrom-Json
Write-Host ("ref 更新: " + $ref.ref + " -> " + $ref.object.sha.Substring(0,8))

GhApi -Method PATCH -Path "repos/$owner/$repo" -BodyFile (WriteJson @{ default_branch = $branch } 'def.json') | Out-Null
Write-Host '默认分支 = main'
Write-Host ("RESULT_URL=https://github.com/$owner/$repo")
Write-Host ("RESULT_SHA=" + $commit.sha)
