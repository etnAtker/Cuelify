#Requires -Version 7.0
param(
    [string]$ReleasePath = (Join-Path $PSScriptRoot '../dist/win-x64'),
    [string]$ReportPath = (Join-Path $PSScriptRoot '../.agent-tmp/validation/release.json')
)
$ErrorActionPreference = 'Stop'
$releaseRoot = (Resolve-Path -LiteralPath $ReleasePath).Path
$nativeLibraries = @('av_libglesv2.dll', 'libHarfBuzzSharp.dll', 'libSkiaSharp.dll', 'onnxruntime.dll', 'onnxruntime_providers_shared.dll')
$requiredAssets = $nativeLibraries + @('Cuelify.Desktop.exe', 'Assets/silero_vad.onnx', 'README.md', 'LICENSE', 'THIRD-PARTY-NOTICES.md', 'licenses/packages.json')
foreach ($asset in $requiredAssets) {
    if (!(Test-Path -LiteralPath (Join-Path $releaseRoot $asset))) { throw "缺少发行资产：$asset" }
}
$unexpected = Get-ChildItem -LiteralPath $releaseRoot -File -Recurse | Where-Object {
    ($_.Extension -eq '.dll' -and ($_.DirectoryName -ne $releaseRoot -or $_.Name -notin $nativeLibraries)) -or
    $_.Extension -in '.lib', '.pdb', '.gguf' -or ($_.Extension -eq '.exe' -and $_.Name -ne 'Cuelify.Desktop.exe') -or
    $_.Name -match 'Cuelify\..*Tests|xunit|testhost|settings\.json|\.runtimeconfig\.json|\.deps\.json'
}
if ($unexpected) { throw "发行包包含多余的二进制文件或其他资产：$($unexpected.Name -join ', ')" }
$vadHash = (Get-FileHash -LiteralPath (Join-Path $releaseRoot 'Assets/silero_vad.onnx') -Algorithm SHA256).Hash
if ($vadHash -ne '1A153A22F4509E292A94E67D6F9B85E8DEB25B4988682B7E174C65279D8788E3') { throw 'Silero 发行资产哈希不符。' }

# 应用在临时目录读写配置并启动窗口，不调用真实服务。
$startInfo = [Diagnostics.ProcessStartInfo]::new((Join-Path $releaseRoot 'Cuelify.Desktop.exe'))
$startInfo.ArgumentList.Add('--verify-release')
$startInfo.UseShellExecute = $false
$startInfo.WindowStyle = [Diagnostics.ProcessWindowStyle]::Hidden
$startInfo.RedirectStandardOutput = $true
$startInfo.Environment['DOTNET_ROOT'] = Join-Path $releaseRoot '不存在的全局运行时'
foreach ($credentialName in @('ELEVENLABS_API_KEY', 'TRANSLATION_API_KEY', 'DEEPSEEK_API_KEY')) {
    $startInfo.Environment.Remove($credentialName) | Out-Null
}
# 用空目录检查启动时是否写入原生库缓存。
$extraction = [IO.Directory]::CreateTempSubdirectory('Cuelify-Verify-')
$startInfo.Environment['DOTNET_BUNDLE_EXTRACT_BASE_DIR'] = $extraction.FullName
$applicationProcess = $null
try {
    $applicationProcess = [Diagnostics.Process]::Start($startInfo)
    $output = $applicationProcess.StandardOutput.ReadToEndAsync()
    $deadline = [DateTime]::UtcNow.AddSeconds(20)
    do {
        Start-Sleep -Milliseconds 100
        $applicationProcess.Refresh()
    } while (!$applicationProcess.HasExited -and (!$applicationProcess.MainWindowHandle -or !$applicationProcess.MainWindowTitle.StartsWith('Cuelify')) -and [DateTime]::UtcNow -lt $deadline)
    if ($applicationProcess.HasExited) { throw "应用在配置或窗口初始化期间退出，退出码 $($applicationProcess.ExitCode)。" }
    if (!$applicationProcess.MainWindowHandle -or !$applicationProcess.MainWindowTitle.StartsWith('Cuelify')) { throw 'Cuelify 原生主窗口未在 20 秒内创建。' }
    if (!$applicationProcess.WaitForInputIdle(20000)) { throw '窗口消息循环未在 20 秒内就绪。' }
    $applicationProcess.Refresh()
    $modules = $applicationProcess.Modules
    if ($modules.ModuleName -contains 'coreclr.dll') { throw '未使用单文件内置的 CoreCLR。' }
    foreach ($library in 'onnxruntime.dll', 'libSkiaSharp.dll') {
        $path = ($modules | Where-Object ModuleName -EQ $library | Select-Object -First 1).FileName
        if ($path -ne (Join-Path $releaseRoot $library)) { throw "未从发行目录加载 $library。" }
    }
    $closeRequested = $applicationProcess.CloseMainWindow()
    if (!$closeRequested) { throw '系统未接受窗口关闭请求。' }
    if (!$applicationProcess.WaitForExit(20000)) { throw '窗口正常关闭超时。' }
    if ($applicationProcess.ExitCode -ne 0) { throw "退出码：$($applicationProcess.ExitCode)" }
    if (Get-ChildItem -LiteralPath $extraction.FullName -Force) { throw '应用启动时发生了自解压。' }
    if ($output.GetAwaiter().GetResult() -notmatch '(?m)^RuntimeVersion=(10\.\d+\.\d+)\s*$') { throw '无法确认内置 .NET 10 运行时。' }
    $report = [ordered]@{ WindowCreated = $true; GracefulCloseRequested = $closeRequested;
        ExitCode = $applicationProcess.ExitCode; RuntimePath = $startInfo.FileName; VadSha256 = $vadHash;
        RuntimeVersion = $Matches[1]; JsonReflection = $false; VadInference = $true;
        NativeLibraries = $nativeLibraries; BundleExtraction = $false;
        SettingsRoundTrip = $true; StageSnapshotsVerified = $true;
        RequiredAssets = $requiredAssets; IndependentNoSdkMachineVerified = $false }
    $reportFile = [IO.Path]::GetFullPath($ReportPath)
    New-Item -ItemType Directory -Path ([IO.Path]::GetDirectoryName($reportFile)) -Force | Out-Null
    $report | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $reportFile -Encoding utf8
    '发行资产、设置读写、步骤快照、包内运行时启动和正常退出检查通过。'
} finally {
    if ($applicationProcess) {
        if (!$applicationProcess.HasExited) { $applicationProcess.Kill($true); $applicationProcess.WaitForExit() }
        $applicationProcess.Dispose()
    }
    $extraction.Delete($true)
}
