$ErrorActionPreference = "Stop"
$Root = Split-Path -Parent $MyInvocation.MyCommand.Path
Set-Location $Root

Write-Host "=== [1/4] 运行全链路自研引擎测试与资源生成 ===" -ForegroundColor Cyan
dotnet run --project "$Root\tests\Rpdf.Tests\Rpdf.Tests.csproj" -c Release
if ($LASTEXITCODE -ne 0) {
    throw "Rpdf.Tests 验证未通过，中止打包。"
}

$PortableDir = Join-Path $Root "dist\Portable"
$SetupTmpDir = Join-Path $Root "dist\SetupTmp"
$PayloadZip = Join-Path $Root "src\Rpdf.Setup\payload.zip"
$SetupOutExe = Join-Path $Root "dist\RpdfSetup.exe"

foreach ($p in @($PortableDir, $SetupTmpDir, $PayloadZip, $SetupOutExe)) {
    if (Test-Path $p) { Remove-Item $p -Recurse -Force }
}
New-Item -ItemType Directory -Path $PortableDir -Force | Out-Null

Write-Host "`n=== [2/4] 发布 Rpdf 主程序便携单文件版 ===" -ForegroundColor Cyan
dotnet publish "$Root\src\Rpdf.App\Rpdf.App.csproj" -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:DebugType=none -o $PortableDir
if ($LASTEXITCODE -ne 0) {
    Write-Host "单文件 apphost 不可用，回退标准 Release 目录发布..." -ForegroundColor Yellow
    if (Test-Path $PortableDir) { Remove-Item $PortableDir -Recurse -Force }
    dotnet publish "$Root\src\Rpdf.App\Rpdf.App.csproj" -c Release -o $PortableDir
    if ($LASTEXITCODE -ne 0) { throw "Rpdf.App 发布失败。" }
}

Write-Host "`n=== [3/4] 压缩内嵌载荷 payload.zip ===" -ForegroundColor Cyan
Compress-Archive -Path "$PortableDir\*" -DestinationPath $PayloadZip -CompressionLevel Optimal -Force

Write-Host "`n=== [4/4] 发布独立单文件安装程序 RpdfSetup.exe ===" -ForegroundColor Cyan
dotnet publish "$Root\src\Rpdf.Setup\Rpdf.Setup.csproj" -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:DebugType=none -o $SetupTmpDir
if ($LASTEXITCODE -ne 0) {
    Write-Host "Setup 单文件 apphost 不可用，回退标准 Release 发布..." -ForegroundColor Yellow
    if (Test-Path $SetupTmpDir) { Remove-Item $SetupTmpDir -Recurse -Force }
    dotnet publish "$Root\src\Rpdf.Setup\Rpdf.Setup.csproj" -c Release -o $SetupTmpDir
    if ($LASTEXITCODE -ne 0) { throw "Rpdf.Setup 发布失败。" }
}

$BuiltSetup = Join-Path $SetupTmpDir "RpdfSetup.exe"
if (-not (Test-Path $BuiltSetup)) { throw "未找到构建生成的 RpdfSetup.exe。" }
Copy-Item $BuiltSetup $SetupOutExe -Force

# If fallback produced multi-file DLLs alongside RpdfSetup.exe, keep Setup folder or single file cleanly
$ExtraDlls = Get-ChildItem $SetupTmpDir -Filter "*.dll"
if ($ExtraDlls.Count -gt 0) {
    Copy-Item "$SetupTmpDir\*" (Join-Path $Root "dist") -Force
}

Remove-Item $SetupTmpDir -Recurse -Force
Remove-Item $PayloadZip -Force

$AppExe = Get-Item (Join-Path $PortableDir "Rpdf.exe")
$SetupExe = Get-Item $SetupOutExe
Write-Host "`n=== 构建与打包全部完成 ===" -ForegroundColor Green
Write-Host ("  便携主程序: {0} ({1:N0} KB)" -f $AppExe.FullName, ($AppExe.Length / 1KB))
Write-Host ("  安装程序包: {0} ({1:N0} KB)" -f $SetupExe.FullName, ($SetupExe.Length / 1KB))
