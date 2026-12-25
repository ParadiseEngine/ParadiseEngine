# Builds the Dawn that WebGPUSharp ships once more with DXC: webgpu_dawn.dll and the dxcompiler.dll it loads.
#
# WebGPUSharp's Windows library is built without DAWN_USE_BUILT_DXC, so its D3D12 backend can only compile HLSL
# with FXC: the use_dxc toggle is forced off and the library never looks for dxcompiler.dll. This script builds
# the same commit (tools/dawn/dawn.json) with the same options as that build
# (https://github.com/EmilSV/webgpu-dawn-build, build_dawn.ps1) plus DAWN_USE_BUILT_DXC, so the result exports
# the webgpu.h the bindings were generated from. It applies tools/dawn/patches/*.patch first, in name order: fixes
# from later Dawn that the pinned commit lacks, each saying in its head where it comes from and when to drop it.
#
#   pwsh tools/dawn/build-dawn-dxc.ps1 -Architecture x64 -Root C:\dw -Output out
#
# Needs git, CMake, Python 3 and Visual Studio's C++ tools with a Windows SDK; GitHub's Windows runners have them.
param(
    [string]$Architecture = 'x64',
    # Where Dawn is cloned and built. Short on purpose: DXC's tree is deep, and MSBuild stops at 260 characters.
    [string]$Root = 'C:\dw',
    [string]$Output = 'dawn-dxc'
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

function Invoke-Tool {
    param([string]$Tool, [string[]]$Arguments)
    Write-Host "> $Tool $($Arguments -join ' ')"
    & $Tool @Arguments
    if ($LASTEXITCODE -ne 0) { throw "$Tool exited with $LASTEXITCODE" }
}

$pin = Get-Content (Join-Path $PSScriptRoot 'dawn.json') -Raw | ConvertFrom-Json
$Output = [IO.Path]::GetFullPath($Output)
$source = Join-Path $Root 'dawn'
$build = Join-Path $Root "b-$Architecture"
New-Item -ItemType Directory -Force -Path $Root, $Output | Out-Null

# For every git this process starts, the dependency fetch's included, and for nothing else on the machine: long
# paths, and files as they are in the repository, so that the patches (LF) apply on Windows too.
$env:GIT_CONFIG_COUNT = '2'
$env:GIT_CONFIG_KEY_0 = 'core.longpaths'
$env:GIT_CONFIG_VALUE_0 = 'true'
$env:GIT_CONFIG_KEY_1 = 'core.autocrlf'
$env:GIT_CONFIG_VALUE_1 = 'false'

if (-not (Test-Path (Join-Path $source '.git'))) {
    Invoke-Tool git @('init', '--quiet', $source)
    Invoke-Tool git @('-C', $source, 'remote', 'add', 'origin', $pin.source)
}
# The commit is on a release branch (chromium/<number>), which the server hands out by ID.
Invoke-Tool git @('-C', $source, 'fetch', '--depth', '1', 'origin', $pin.commit)
Invoke-Tool git @('-C', $source, 'checkout', '--quiet', '--force', '--detach', 'FETCH_HEAD')

$patches = @(Get-ChildItem -Path (Join-Path $PSScriptRoot 'patches') -Filter '*.patch' -File -ErrorAction SilentlyContinue | Sort-Object Name)
foreach ($patch in $patches) {
    Invoke-Tool git @('-C', $source, 'apply', '--verbose', $patch.FullName)
}

# webgpu-dawn-build's options for Windows, and DAWN_USE_BUILT_DXC. DAWN_FETCH_DEPENDENCIES gets DXC's sources too.
$options = @(
    'DAWN_FETCH_DEPENDENCIES=ON',
    'CMAKE_BUILD_TYPE=Release',
    'CMAKE_POLICY_DEFAULT_CMP0091=NEW',
    'CMAKE_POLICY_DEFAULT_CMP0092=NEW',
    'CMAKE_MSVC_RUNTIME_LIBRARY=MultiThreaded',
    'ABSL_MSVC_STATIC_RUNTIME=ON',
    'DAWN_BUILD_SAMPLES=OFF',
    'DAWN_BUILD_TESTS=OFF',
    'DAWN_ENABLE_D3D12=ON',
    'DAWN_ENABLE_D3D11=ON',
    'DAWN_ENABLE_NULL=OFF',
    'DAWN_ENABLE_DESKTOP_GL=OFF',
    'DAWN_ENABLE_OPENGLES=OFF',
    'DAWN_ENABLE_VULKAN=ON',
    'DAWN_USE_GLFW=OFF',
    'DAWN_ENABLE_SPIRV_VALIDATION=OFF',
    'DAWN_DXC_ENABLE_ASSERTS_IN_NDEBUG=OFF',
    'DAWN_BUILD_MONOLITHIC_LIBRARY=SHARED',
    'TINT_BUILD_TESTS=OFF',
    'TINT_BUILD_SPV_READER=ON',
    'TINT_BUILD_SPV_WRITER=ON',
    'TINT_BUILD_CMD_TOOLS=ON',
    'DAWN_FORCE_SYSTEM_COMPONENT_LOAD=ON',
    'FORCE_SYSTEM_COMPONENT_LOAD=ON',
    'DAWN_USE_BUILT_DXC=ON'
)
$configure = @('-S', $source, '-B', $build, '-A', $Architecture) + ($options | ForEach-Object { "-D$_" })
Invoke-Tool cmake $configure
Invoke-Tool cmake @('--build', $build, '--config', 'Release', '--target', 'webgpu_dawn', 'dxcompiler', '--parallel')

# Both libraries land in <build>/Release; look for them rather than trust that, so a moved output fails by name.
$files = [ordered]@{}
foreach ($name in 'webgpu_dawn.dll', 'dxcompiler.dll') {
    $found = @(Get-ChildItem -Path $build -Recurse -Filter $name -File | Sort-Object LastWriteTime -Descending)
    if ($found.Count -eq 0) { throw "The build made no $name under $build" }
    Copy-Item $found[0].FullName (Join-Path $Output $name)
    $files[$name] = (Get-FileHash (Join-Path $Output $name) -Algorithm SHA256).Hash.ToLowerInvariant()
    Write-Host "$name from $($found[0].FullName): $($found[0].Length) bytes, sha256 $($files[$name])"
}
Copy-Item (Join-Path $build 'gen\include\dawn\webgpu.h') (Join-Path $Output 'webgpu.h')
Copy-Item (Join-Path $source 'LICENSE') (Join-Path $Output 'LICENSE.dawn.txt')
Copy-Item (Join-Path $source 'third_party\directx-shader-compiler\src\LICENSE.TXT') (Join-Path $Output 'LICENSE.dxc.txt')

[ordered]@{
    commit       = $pin.commit
    webgpuSharp  = $pin.webgpuSharp
    architecture = $Architecture
    options      = $options
    patches      = @($patches | ForEach-Object { $_.Name })
    sha256       = $files
} | ConvertTo-Json -Depth 4 | Set-Content (Join-Path $Output 'dawn-dxc.json')
Get-ChildItem $Output | Format-Table Name, Length
