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
Write-Host "完了: dist\TifEdit" -ForegroundColor Green
