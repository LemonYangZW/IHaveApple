# 打包 Windows 版（C# WinUI 3 + libmpv D3D11 硬解 + 纯 Go CENC 解密 ohgd，零 Python / 零 ffmpeg 依赖）
# 需要 .NET 9 SDK、Go 1.22+、pwsh，以及可选 Inno Setup 6.3+（ISCC）。
#
#   pwsh scripts/build-windows.ps1 -Version v0.2.0 -Mpv prototype/lib/libmpv-2.dll
#
# -SkipInstaller 可选：仅产出 dist/IHaveApple 目录，不调用 Inno Setup。
# -FrameworkDependent 可选：依赖系统已装 .NET 9 运行时，进一步缩小体积；默认自包含开箱即用。
param(
    [string]$Version = "dev",
    [Parameter(Mandatory)] [string]$Mpv,
    [string]$Ffmpeg = "",
    [string]$Iscc = "",
    [switch]$FrameworkDependent,
    [switch]$SkipInstaller
)
$ErrorActionPreference = "Stop"
$Root = Split-Path -Parent $PSScriptRoot
$Dist = Join-Path $Root "dist"
$Out  = Join-Path $Dist "IHaveApple"
$Mpv  = (Resolve-Path $Mpv).Path

function Find-Iscc([string]$Hint) {
    if ($Hint) {
        if (-not (Test-Path $Hint)) { throw "找不到 ISCC.exe：$Hint" }
        return (Resolve-Path $Hint).Path
    }
    $cmd = Get-Command iscc -ErrorAction SilentlyContinue
    if ($cmd) {
        if (-not (Test-Path (Join-Path (Split-Path $cmd.Source -Parent) "Languages"))) {
            $prefix = & scoop prefix inno-setup 2>$null
            if ($LASTEXITCODE -eq 0 -and $prefix -and (Test-Path (Join-Path $prefix "ISCC.exe"))) {
                return (Join-Path $prefix "ISCC.exe")
            }
        }
        return $cmd.Source
    }
    $x86 = [Environment]::GetFolderPath("ProgramFilesX86")
    $candidates = @(
        (Join-Path $x86 "Inno Setup 7\ISCC.exe"),
        (Join-Path $env:ProgramFiles "Inno Setup 7\ISCC.exe"),
        (Join-Path $x86 "Inno Setup 6\ISCC.exe"),
        (Join-Path $env:ProgramFiles "Inno Setup 6\ISCC.exe"),
        (Join-Path $env:LOCALAPPDATA "Programs\Inno Setup 6\ISCC.exe")
    )
    foreach ($path in $candidates) {
        if ($path -and (Test-Path $path)) { return $path }
    }
    throw "找不到 ISCC.exe：请安装 Inno Setup（scoop install extras/inno-setup），或传 -SkipInstaller"
}

if (Test-Path $Dist) { Remove-Item $Dist -Recurse -Force }
New-Item -ItemType Directory -Force $Out | Out-Null

Write-Host "== 1/4 发布 C# WinUI 3 播放器 =="
$Proj = Join-Path $Root "src/IHaveApple/IHaveApple.App/IHaveApple.App.csproj"
if ($FrameworkDependent) {
    dotnet publish $Proj -c Release -r win-x64 -p:Platform=x64 --self-contained false -o $Out
} else {
    # 自包含模式启用 .NET 9 IL Trimming（裁剪 Microsoft.Windows.SDK.NET 等 23MB+ 未使用投影）
    dotnet publish $Proj -c Release -r win-x64 -p:Platform=x64 --self-contained true -p:PublishTrimmed=true -p:TrimMode=partial -o $Out
}
if ($LASTEXITCODE -ne 0) { throw "dotnet publish 失败" }

# 写入版本号（供 UpdaterService 检查更新）
[IO.File]::WriteAllText((Join-Path $Out "version.txt"), $Version)

# 拷贝指定 libmpv-2.dll
$LibDir = Join-Path $Out "lib"
New-Item -ItemType Directory -Force $LibDir | Out-Null
Copy-Item $Mpv (Join-Path $LibDir "libmpv-2.dll") -Force

# 深度裁剪 WindowsAppSDK 未使用的 AI/ML、WebView2、Widgets、Phone、RichEdit、编译期 winmd 及多余语言包
Write-Host "== 1.5/4 深度裁剪未使用运行时模块与语言包 =="
Get-ChildItem $Out -Recurse -File -Include "*.pdb","*.winmd" | Remove-Item -Force -ErrorAction SilentlyContinue
Get-ChildItem $Out -Recurse -File | Where-Object {
    $_.Name -match "^(onnxruntime|DirectML|Microsoft\.ML\.OnnxRuntime|Microsoft\.Windows\.AI|Microsoft\.Windows\.SemanticSearch|Microsoft\.Windows\.Vision|Microsoft\.Windows\.Internal\.Vision|Microsoft\.Windows\.Workloads|Microsoft\.Windows\.Private\.Workloads|workloads(\..+)?\.json|Microsoft\.Web\.WebView2|WebView2Loader|Microsoft\.Windows\.Widgets|Microsoft\.UI\.Xaml\.Phone|Microsoft\.Windows\.AppNotifications|Microsoft\.Windows\.PushNotifications|PushNotificationsLongRunningTask|Microsoft\.Windows\.BadgeNotifications|Microsoft\.Windows\.Media\.Capture|Microsoft\.Windows\.Storage\.Pickers|Microsoft\.Security\.Authentication\.OAuth|Microsoft\.Graphics\.Imaging|Microsoft\.UI\.Designer|System\.Numerics\.Tensors|WindowsAppSdk\.AppxDeploymentExtensions|WindowsAppRuntime\.DeploymentExtensions|RestartAgent)"
} | Remove-Item -Force -ErrorAction SilentlyContinue
if (Test-Path (Join-Path $Out "NpuDetect")) {
    Remove-Item (Join-Path $Out "NpuDetect") -Recurse -Force -ErrorAction SilentlyContinue
}
Get-ChildItem $Out -Directory | Where-Object {
    $_.Name -match "^[a-z]{2,3}(-[A-Za-z0-9]+)+$" -and $_.Name -notin @("zh-CN", "en-US")
} | Remove-Item -Recurse -Force -ErrorAction SilentlyContinue

Write-Host "== 2/4 编译纯 Go ohgd（内置 CENC-AES-CTR 解密，零 ffmpeg 依赖） =="
$Hgd = Join-Path $Out "hgd"
New-Item -ItemType Directory -Force $Hgd | Out-Null
Push-Location (Join-Path $Root "sdk/hgd")
try {
    go test ./...
    if ($LASTEXITCODE -ne 0) { throw "ohgd 单元测试失败" }
    go build -trimpath -ldflags "-s -w" -o (Join-Path $Hgd "ohgd.exe") .
    if ($LASTEXITCODE -ne 0) { throw "go build 失败" }
} finally { Pop-Location }
Copy-Item (Join-Path $Root "sdk/hgd/config.example.json") (Join-Path $Hgd "config.json")
$Cfg = Get-Content (Join-Path $Hgd "config.json") -Raw -Encoding UTF8 | ConvertFrom-Json
if ($Cfg.signer_url) {
    throw "打包版必须使用内置签名：请把 sdk/hgd/config.example.json 的 signer_url 留空（当前为 $($Cfg.signer_url)）"
}

Write-Host "== 3/4 汇总文档与许可 =="
if ($Ffmpeg -and (Test-Path $Ffmpeg)) {
    $FfDir = Join-Path $Out "ffmpeg"
    New-Item -ItemType Directory -Force $FfDir | Out-Null
    Copy-Item (Resolve-Path $Ffmpeg).Path (Join-Path $FfDir "ffmpeg.exe")
}
Copy-Item (Join-Path $Root "README.md") $Out
Copy-Item (Join-Path $Root "sdk/openhongguo/LICENSE") (Join-Path $Out "LICENSE-openhongguo.txt")

$TotalMB = [math]::Round(((Get-ChildItem $Out -Recurse -File | Measure-Object Length -Sum).Sum) / 1MB, 1)
Write-Host "发布目录总计：$Out（$TotalMB MB）"

if ($SkipInstaller) {
    Write-Host "已跳过 Inno Setup 打包（-SkipInstaller）"
    exit 0
}

Write-Host "== 4/4 生成安装包 =="
$Iscc = Find-Iscc $Iscc
$VerNum = $Version -replace '^[vV]', ''
if ($VerNum -notmatch '^\d+(\.\d+){0,3}$') { $VerNum = "0.0.0" }
$VerParts = @($VerNum -split '[.]')
while ($VerParts.Count -lt 4) { $VerParts += "0" }
$VerNum4 = $VerParts -join '.'
$Defines = @("/DAppVersion=$VerNum", "/DAppVersion4=$VerNum4", "/DAppTag=$Version")
$LangFile = Join-Path (Split-Path $Iscc -Parent) "Languages\ChineseSimplified.isl"
if (Test-Path $LangFile) {
    $Defines += "/DUseChinese"
} else {
    Write-Host "提示：当前 Inno Setup 没有中文语言文件，安装向导用英文"
}
& $Iscc @Defines (Join-Path $Root "packaging/IHaveApple.iss")
if ($LASTEXITCODE -ne 0) { throw "Inno Setup 失败" }

$Setup = Join-Path $Dist "IHaveApple-Setup-$Version-win64.exe"
if (-not (Test-Path $Setup)) { throw "没有生成安装包：$Setup" }
$Size = [math]::Round((Get-Item $Setup).Length / 1MB, 1)
Write-Host "完成：$Setup（$Size MB）"
