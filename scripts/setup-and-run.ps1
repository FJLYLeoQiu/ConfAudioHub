$ErrorActionPreference = "Stop"

Write-Host "=== ConfAudioHub 启动检查 ===" -ForegroundColor Cyan

# 1. 检查 .NET 8 SDK
if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    Write-Host "[错误] 未检测到 .NET SDK，请先安装 .NET 8 SDK: https://dotnet.microsoft.com/download/dotnet/8.0" -ForegroundColor Red
    exit 1
}

$sdkVersion = dotnet --version
Write-Host "[OK] 检测到 .NET SDK: $sdkVersion" -ForegroundColor Green

# 2. 检查是否安装了 VB-Cable 或其他虚拟音频设备
$virtualDevices = Get-PnpDevice -Class AudioEndpoint -Status OK -ErrorAction SilentlyContinue |
    Where-Object { $_.FriendlyName -match "CABLE|Virtual|VB-Audio" }

if ($virtualDevices) {
    Write-Host "[OK] 检测到以下虚拟声卡端点:" -ForegroundColor Green
    $virtualDevices | ForEach-Object { Write-Host "   - $($_.FriendlyName)" }
} else {
    Write-Host "[提示] 暂未检测到 VB-Cable 虚拟声卡。请安装 VB-Cable (及可选 VB-Cable A+B) 后再在控制台绑定虚拟端点。" -ForegroundColor Yellow
}

# 3. 还原并启动
$projPath = Join-Path $PSScriptRoot "..\src\ConfAudioHub\ConfAudioHub.csproj"
Write-Host "正在启动 ConfAudioHub..." -ForegroundColor Cyan
dotnet run --project $projPath
