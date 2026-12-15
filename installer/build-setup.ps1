# AppLock 安装包一键构建脚本
#
# 用法：
#   .\installer\build-setup.ps1
#
# 流程：
#   1. 发布三个项目到 publish\
#   2. 定位 ISCC.exe（优先系统安装，但缺中文语言包时回退到 NuGet 包 Tools.InnoSetup）
#   3. 编译 installer\AppLock.iss（用 -Version 覆盖 AppLock.iss 中的 AppVersion）
#
# 输出：installer\output\AppLock-Setup-<版本>.exe

param(
    [string]$Version = "1.0.0"
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root

# ───────── 1. 发布 ─────────
Write-Host "=== 1. 发布程序 ===" -ForegroundColor Cyan
& (Join-Path $PSScriptRoot "publish.ps1") -Version $Version
if ($LASTEXITCODE -ne 0) { throw "发布失败" }

# ───────── 2. 定位 ISCC.exe ─────────
Write-Host "`n=== 2. 定位 Inno Setup 编译器 ===" -ForegroundColor Cyan

$iscc = $null

# 2.1 系统安装
$systemPaths = @(
    "C:\Program Files (x86)\Inno Setup 6\ISCC.exe",
    "C:\Program Files\Inno Setup 6\ISCC.exe",
    "C:\Program Files (x86)\Inno Setup 7\ISCC.exe",
    "C:\Program Files\Inno Setup 7\ISCC.exe"
)
foreach ($p in $systemPaths) {
    if (Test-Path $p) { $iscc = $p; break }
}

# 2.1.1 部分环境（如 GitHub Actions runner 预装的英文版）不带中文语言包，
#       而 AppLock.iss 使用了 compiler:Languages\ChineseSimplified.isl，
#       缺文件会让 ISCC 直接报 "Couldn't open include file" 并退出，
#       因此这里提前探测，缺失则回退到自带语言包的 NuGet 版本。
if ($iscc) {
    $islPath = Join-Path (Split-Path $iscc -Parent) "Languages\ChineseSimplified.isl"
    if (-not (Test-Path $islPath)) {
        Write-Host "  系统 Inno Setup 缺少 Languages\ChineseSimplified.isl，改用 NuGet 版本" -ForegroundColor Yellow
        $iscc = $null
    }
}

# 2.2 NuGet 包 Tools.InnoSetup（无需联网安装 Inno Setup）
if (-not $iscc) {
    $nugetRoot = Join-Path $env:USERPROFILE ".nuget\packages\tools.innosetup"
    if (Test-Path $nugetRoot) {
        $candidate = Get-ChildItem $nugetRoot -Directory |
            Sort-Object Name -Descending |
            ForEach-Object { Join-Path $_.FullName "tools\ISCC.exe" } |
            Where-Object { Test-Path $_ } |
            Select-Object -First 1
        if ($candidate) { $iscc = $candidate }
    }
}

# 2.3 自动下载 NuGet 包
if (-not $iscc) {
    Write-Host "  未找到 ISCC.exe，尝试通过 NuGet 获取..." -ForegroundColor Yellow
    $toolDir = Join-Path $env:TEMP "applock-innosetup-tool"
    New-Item -ItemType Directory -Force -Path $toolDir | Out-Null

    $projContent = @'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net8.0</TargetFramework>
    <IncludeBuildOutput>false</IncludeBuildOutput>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Tools.InnoSetup" Version="7.1.1" GeneratePathProperty="true" />
  </ItemGroup>
</Project>
'@
    [System.IO.File]::WriteAllText((Join-Path $toolDir "tool.csproj"), $projContent,
        (New-Object System.Text.UTF8Encoding($false)))

    Push-Location $toolDir
    try {
        # dotnet 的警告会写到 stderr，这里不按错误处理，只看退出码
        $restoreOutput = & dotnet restore 2>&1
        if ($LASTEXITCODE -ne 0) {
            $restoreOutput | ForEach-Object { Write-Host "  $_" -ForegroundColor Red }
            throw "NuGet 包 Tools.InnoSetup 下载失败（dotnet restore 退出码 $LASTEXITCODE）"
        }
    }
    finally {
        Pop-Location
    }

    $nugetRoot = Join-Path $env:USERPROFILE ".nuget\packages\tools.innosetup"
    if (Test-Path $nugetRoot) {
        $candidate = Get-ChildItem $nugetRoot -Directory |
            Sort-Object Name -Descending |
            ForEach-Object { Join-Path $_.FullName "tools\ISCC.exe" } |
            Where-Object { Test-Path $_ } |
            Select-Object -First 1
        if ($candidate) { $iscc = $candidate }
    }
}

if (-not $iscc) {
    Write-Host "`n[错误] 找不到 ISCC.exe。" -ForegroundColor Red
    Write-Host "请安装 Inno Setup 6/7：https://jrsoftware.org/isdl.php" -ForegroundColor Yellow
    Write-Host "或确保 NuGet 可访问（脚本会自动下载 Tools.InnoSetup 包）。" -ForegroundColor Yellow
    exit 1
}

Write-Host "  ISCC: $iscc" -ForegroundColor Green

# ───────── 3. 编译安装包 ─────────
Write-Host "`n=== 3. 编译安装包 ===" -ForegroundColor Cyan

$issPath = Join-Path $PSScriptRoot "AppLock.iss"
Write-Host "  版本号：$Version" -ForegroundColor Green

# ISCC 会把警告写到 stderr，PowerShell 5.1 在 $ErrorActionPreference=Stop 下
# 会把它当成终止错误。这里临时放宽，改为检查退出码。
$prevEap = $ErrorActionPreference
$ErrorActionPreference = "Continue"
try {
    & $iscc $issPath "/DAppVersion=$Version" 2>&1 | ForEach-Object { Write-Host "  $_" }
    $isccExit = $LASTEXITCODE
}
finally {
    $ErrorActionPreference = $prevEap
}

if ($isccExit -ne 0) { throw "安装包编译失败（退出码 $isccExit）" }

# ───────── 4. 汇总 ─────────
$outputDir = Join-Path $PSScriptRoot "output"
$setup = Get-ChildItem $outputDir -Filter "AppLock-Setup-*.exe" |
    Sort-Object LastWriteTime -Descending |
    Select-Object -First 1

Write-Host "`n=== 构建完成 ===" -ForegroundColor Green
if ($setup) {
    Write-Host "安装包：$($setup.FullName)" -ForegroundColor Green
    Write-Host "大小：$([math]::Round($setup.Length / 1MB, 2)) MB" -ForegroundColor Green
}
