# TIF編集 の配布物を dist\TifEdit に作る
$ErrorActionPreference = "Continue"
Set-Location $PSScriptRoot
$dotnet = Join-Path $env:USERPROFILE ".dotnet\dotnet.exe"
if (-not (Test-Path $dotnet)) { $dotnet = "dotnet" }

Write-Host "テスト実行..."
& $dotnet run --project tests\CoreTest -c Release -- "$PSScriptRoot\tests\samples"
if ($LASTEXITCODE -ne 0) { Write-Host "テストが失敗しました。配布物は作りません。" -ForegroundColor Red; exit 1 }

Write-Host "配布物を作成..."
if (Test-Path dist\TifEdit) { Remove-Item dist\TifEdit -Recurse -Force }
& $dotnet publish src\TifEdit -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true -p:DebugType=none -o dist\TifEdit
if ($LASTEXITCODE -ne 0) { Write-Host "ビルドに失敗しました。" -ForegroundColor Red; exit 1 }
Copy-Item docs\操作説明.md dist\TifEdit\ -Force

# 版番号は csproj の <Version> から取る
$version = ([xml](Get-Content src\TifEdit\TifEdit.csproj -Encoding UTF8)).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1

Write-Host "配布用 zip を作成..."
$zip = "dist\TifEdit-v$version.zip"
if (Test-Path $zip) { Remove-Item $zip -Force }
Compress-Archive -Path dist\TifEdit\* -DestinationPath $zip

Write-Host "インストーラーを作成..."
$iscc = @("$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe", "C:\Program Files (x86)\Inno Setup 6\ISCC.exe", "C:\Program Files\Inno Setup 6\ISCC.exe") |
    Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $iscc) { Write-Host "Inno Setup 6 が見つからないため、インストーラーは作りませんでした。" -ForegroundColor Yellow }
else {
    & $iscc /Q "/DAppVersion=$version" installer\setup.iss
    if ($LASTEXITCODE -ne 0) { Write-Host "インストーラーの作成に失敗しました。" -ForegroundColor Red; exit 1 }
}
Write-Host "完了: dist\TifEdit_Setup_$version.exe / $zip" -ForegroundColor Green
