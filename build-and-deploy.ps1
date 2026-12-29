<#
    build-and-deploy.ps1 — CDL-GlassDock 一键编译 + 替换 + 重启

    工程    : 本文件所在目录（独立项目）
    运行    : <工程>\app\CDL-GlassDock.exe
    图标    : <工程>\app\icons\
    配置    : %LOCALAPPDATA%\CDL-GlassDock\layout.json（不随程序替换，不会被清）
#>
[CmdletBinding()]
param([switch]$SkipBuild, [switch]$NoStart)

$ErrorActionPreference = 'Stop'
$Root = $PSScriptRoot
$Out  = Join-Path $Root 'src\bin\Release\net48'
$App  = Join-Path $Root 'app'
$Exe  = 'CDL-GlassDock.exe'

Remove-Item Env:\DOTNET_STARTUP_HOOKS -ErrorAction SilentlyContinue

if (-not $SkipBuild) {
    Write-Host '[1/4] build' -ForegroundColor Cyan
    & dotnet build (Join-Path $Root 'src\CDL-GlassDock.csproj') -c Release -v m
    if ($LASTEXITCODE -ne 0) { throw 'build failed' }
}

Write-Host '[2/4] stop + swap' -ForegroundColor Cyan
Get-Process 'CDL-GlassDock' -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 600
New-Item -ItemType Directory -Force -Path $App | Out-Null
Copy-Item (Join-Path $Out $Exe) (Join-Path $App $Exe) -Force

if ($NoStart) { Write-Host 'deployed, not started' -ForegroundColor Yellow; return }

Write-Host '[3/4] start' -ForegroundColor Cyan
Start-Process (Join-Path $App $Exe) -WorkingDirectory $App
Start-Sleep -Seconds 3

Write-Host '[4/4] verify' -ForegroundColor Cyan
# 守护进程与主程序同名，取占用内存最大的那个当主程序
$ps = @(Get-Process 'CDL-GlassDock' -ErrorAction SilentlyContinue)
if ($ps.Count -eq 0) { throw 'CDL-GlassDock exited right after start, see %LOCALAPPDATA%\CDL-GlassDock\session.log' }
$main = $ps | Sort-Object WorkingSet64 -Descending | Select-Object -First 1
Write-Host ("OK pid=" + $main.Id + " mem=" + [math]::Round($main.WorkingSet64 / 1MB) + "MB  进程数=" + $ps.Count) -ForegroundColor Green

