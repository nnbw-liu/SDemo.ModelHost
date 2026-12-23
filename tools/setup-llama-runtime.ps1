param(
    # llama.cpp 官方 win-x64 OpenVINO 发行包目录（含 llama-server.exe / ggml-openvino.dll / OpenVINO 运行时）。
    [string]$OpenVinoPackage = "$env:USERPROFILE\Downloads\llama-b13435-bin-win-openvino-2026.5.1-x64",

    # 可选的 llama.cpp 官方 win-x64 Vulkan 发行包目录；提供时优先使用同 build 的 ggml-vulkan.dll。
    [string]$VulkanPackageDir = "",

    # 兼容旧布局的单独 ggml-vulkan.dll 路径。
    [string]$VulkanBackendDll = "",

    # 合并后的运行时目录（默认在 ModelHost 仓内，构建时随 Host/Manager 复制到输出 runtimes\ 下）。
    [string]$Destination = (Join-Path (Split-Path $PSScriptRoot -Parent) "runtimes\llama.cpp\win-x64-openvino-vulkan"),

    [switch]$Force
)

$ErrorActionPreference = "Stop"

if (-not (Test-Path -LiteralPath $OpenVinoPackage)) {
    throw "找不到 OpenVINO 发行包目录：$OpenVinoPackage"
}

$sourceServer = Join-Path $OpenVinoPackage "llama-server.exe"
if (-not (Test-Path -LiteralPath $sourceServer)) {
    throw "OpenVINO 发行包里没有 llama-server.exe：$OpenVinoPackage"
}

$resolvedVulkanDll = $null
if ($VulkanBackendDll) {
    if (-not (Test-Path -LiteralPath $VulkanBackendDll)) {
        throw "找不到 -VulkanBackendDll：$VulkanBackendDll"
    }
    $resolvedVulkanDll = (Resolve-Path -LiteralPath $VulkanBackendDll).Path
}
elseif ($VulkanPackageDir) {
    $candidate = Join-Path $VulkanPackageDir "ggml-vulkan.dll"
    if (-not (Test-Path -LiteralPath $candidate)) {
        throw "Vulkan 发行包里没有 ggml-vulkan.dll：$VulkanPackageDir"
    }
    $resolvedVulkanDll = (Resolve-Path -LiteralPath $candidate).Path
}
else {
    $candidates = @(
        "C:\SDemo\tools\llama-vulkan\ggml-vulkan.dll",
        (Join-Path $env:USERPROFILE "Downloads\llama-b13435-bin-win-vulkan-x64\ggml-vulkan.dll"),
        (Join-Path $env:USERPROFILE "Downloads\llama-b13435-bin-win-vulkan-x64\ggml-vulkan.dll")
    )
    $resolvedVulkanDll = $candidates | Where-Object { $_ -and (Test-Path -LiteralPath $_) } | Select-Object -First 1
    if (-not $resolvedVulkanDll) {
        throw "找不到 ggml-vulkan.dll。请用 -VulkanPackageDir 指向官方 Vulkan 发行包目录，或用 -VulkanBackendDll 指定 DLL。"
    }
}

Write-Host "OpenVINO 包：$OpenVinoPackage"
Write-Host "Vulkan 后端：$resolvedVulkanDll"
Write-Host "目标目录：$Destination"

if ((Test-Path -LiteralPath $Destination) -and $Force) {
    Remove-Item -LiteralPath $Destination -Recurse -Force
}

New-Item -ItemType Directory -Path $Destination -Force | Out-Null
Copy-Item -Path (Join-Path $OpenVinoPackage "*") -Destination $Destination -Recurse -Force
Copy-Item -LiteralPath $resolvedVulkanDll -Destination (Join-Path $Destination "ggml-vulkan.dll") -Force

$server = Join-Path $Destination "llama-server.exe"
Write-Host "验证设备列表..."
$devices = & $server --list-devices 2>&1 | Out-String
Write-Host $devices
if ($devices -notmatch "Vulkan" -or $devices -notmatch "OPENVINO") {
    throw "合并后的运行时未同时识别 Vulkan 与 OpenVINO 设备。"
}

Write-Host "完成：同一个 llama-server.exe 已同时暴露 Vulkan0 与 OPENVINO* 设备。"
Write-Host "提示：Vulkan 用 --device Vulkan0；OpenVINO 用 --device OPENVINO* 并以 GGML_OPENVINO_DEVICE=CPU|GPU|NPU 选择实际设备。"
