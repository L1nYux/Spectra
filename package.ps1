param(
    [ValidateSet('cpu','vulkan','cuda')][string]$Backend = 'cpu',
    [int]$Jobs = 6,
    [string]$OutputDirectory = (Join-Path $PSScriptRoot 'release'),
    [string]$GeminiRuntimePath = (Join-Path $PSScriptRoot '.build/gemini-runtime.zip')
)
$ErrorActionPreference = 'Stop'

$root = $PSScriptRoot
$Backend = $Backend.ToLowerInvariant()
$commit = & git -C $root rev-parse --verify HEAD
if ($LASTEXITCODE -ne 0) { throw 'Cannot determine the Spectra source commit.' }
$sourceChanges = @(& git -C $root status --porcelain=v1 --untracked-files=all)
if ($LASTEXITCODE -ne 0) { throw 'Cannot determine the Spectra worktree status.' }
$buildDir = Join-Path $root ".build/package/$Backend"
[void](New-Item -ItemType Directory -Path $buildDir -Force)
$exe = Join-Path $buildDir 'Spectra.exe'
$buildScript = Join-Path $root 'build.ps1'

Write-Host '[1/3] Building Spectra.exe ...'
& $buildScript -Backend $Backend -Jobs $Jobs -OutputPath $exe -GeminiRuntimePath $GeminiRuntimePath
if ($LASTEXITCODE -ne 0 -or !(Test-Path -LiteralPath $exe)) {
    throw 'Spectra.exe build failed.'
}

$releaseRoot = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
$stageDir = Join-Path $releaseRoot 'Spectra-win-x64'
$zipPath = Join-Path $releaseRoot 'Spectra-win-x64.zip'

Write-Host '[2/3] Staging release folder ...'
$resolvedReleaseRoot = [IO.Path]::GetFullPath($releaseRoot).TrimEnd([IO.Path]::DirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar
if (![IO.Path]::GetFullPath($stageDir).StartsWith($resolvedReleaseRoot, [StringComparison]::OrdinalIgnoreCase) -or
    ![IO.Path]::GetFullPath($zipPath).StartsWith($resolvedReleaseRoot, [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Release outputs must stay inside the repository release directory.'
}
if (Test-Path -LiteralPath $stageDir) {
    if ((Get-Item -LiteralPath $stageDir).Attributes -band [IO.FileAttributes]::ReparsePoint) {
        throw 'The staging folder must be an ordinary directory.'
    }
    Remove-Item -LiteralPath $stageDir -Recurse -Force
}
if (Test-Path -LiteralPath $zipPath) {
    Remove-Item -LiteralPath $zipPath -Force
}
[void](New-Item -ItemType Directory -Path $stageDir -Force)

Copy-Item -LiteralPath $exe -Destination (Join-Path $stageDir 'Spectra.exe')

$jailbreakSrc = Join-Path $root 'jailbreak'
if (!(Test-Path -LiteralPath $jailbreakSrc)) {
    throw 'jailbreak directory is missing.'
}
Copy-Item -LiteralPath $jailbreakSrc -Destination (Join-Path $stageDir 'jailbreak') -Recurse -Force

$modelsDir = Join-Path $stageDir 'models'
[void](New-Item -ItemType Directory -Path $modelsDir -Force)
$modelsTip = @"
把任意下载好的 .gguf 模型文件放到这个文件夹里，
打开 Spectra → 「本地模式」→「模型设置」即可自动发现并选用。

如本机已有 Ollama 磁盘缓存，Spectra 也会读取其中的兼容 GGUF，无需启动 Ollama。
"@
[IO.File]::WriteAllText((Join-Path $modelsDir '把GGUF模型放这里即可自动识别.txt'), $modelsTip, (New-Object System.Text.UTF8Encoding($true)))

$readmeSrc = Join-Path $root 'README.md'
if (Test-Path -LiteralPath $readmeSrc) {
    Copy-Item -LiteralPath $readmeSrc -Destination (Join-Path $stageDir 'README.md')
}
$docsDir = Join-Path $stageDir 'docs'
[void](New-Item -ItemType Directory -Path $docsDir)
foreach ($name in @('comfyui.md','codex-integration-architecture.md')) {
    Copy-Item -LiteralPath (Join-Path $root ('docs/' + $name)) -Destination (Join-Path $docsDir $name)
}

$quickStart = @"
Spectra · 光谱工作台  快速上手指南
============================================================

1. 环境要求
   - Windows 10 / 11 (64 位)
   - 系统自带 .NET Framework 4.8（无需额外安装运行库）
   - 本地离线推理需要支持 AVX2 指令集的 CPU

2. 直接启动
   - 解压整个文件夹到任意位置（请保留同目录下的 jailbreak 文件夹）
   - 双击 Spectra.exe 即可打开使用

3. 三种模式怎么选？
   [本地模式] 翡翠绿
     - 把 .gguf 模型放到 models\ 文件夹，也可复用 Ollama 磁盘缓存中的兼容 GGUF
     - 打开「模型设置」点选模型即可聊天，支持 KV 缓存复用与工具调用
     - 内置 llama.cpp 引擎，无需 Ollama 程序、后台服务或 HTTP API

   [联网模式] 钴蓝色
     - 支持 OpenAI 兼容接口（DeepSeek / OpenAI / 中转站等）与 Anthropic Messages (Claude)
     - 支持拖拽或 Ctrl+V 粘贴图片、视频、音频、PDF，支持双模型同台对比

   [Gemini 网页] 琥珀金
     - 免自备域名！勾选「生成临时 HTTPS 地址」点击「保存并启动」
     - 把生成的 MCP URL 和授权 PIN 填入网页版 Gemini -> Settings -> Connected Apps -> Custom apps
     - 即可让网页版 Gemini 直接读取和受控修改你的本地工程目录

4. 常用快捷键
   - Ctrl + K         全局命令面板（搜对话 / 切模型 / 改外观 / 开审计）
   - Ctrl + N         新建对话
   - Ctrl + Shift + T 切换光学配色预设（白昼冷晶 / 暖白画册 / 深空黑曜 / 暖炭玄岩）
   - Alt + ↑ / ↓      在长对话消息间快速跳转

更多图文功能介绍请查看同目录下的 README.md。

v1.1.1 新增 ComfyUI 任务面板与连接诊断，并改进联网回复中断恢复、Gemini 文件恢复和工程范围校验。
在主窗口点击「诊断」检查连接，在「任务中心 → ComfyUI」查看已登记任务、预览和审批后保存输出。
ComfyUI 用法见 docs/comfyui.md。
Codex 实验功能需要支持 MXC 的 Windows 11、经过验收的 Codex 版本和 Spectra 私有登录。请查看控制台提示及 docs/codex-integration-architecture.md。
"@
[IO.File]::WriteAllText((Join-Path $stageDir '快速开始.txt'), $quickStart, (New-Object System.Text.UTF8Encoding($true)))

Write-Host '[3/3] Creating release ZIP archive ...'
$ProgressPreference = 'SilentlyContinue'
Add-Type -AssemblyName System.IO.Compression.FileSystem
[IO.Compression.ZipFile]::CreateFromDirectory($stageDir, $zipPath, [IO.Compression.CompressionLevel]::Optimal, $true)

$exeHash = (Get-FileHash -LiteralPath (Join-Path $stageDir 'Spectra.exe') -Algorithm SHA256).Hash.ToLowerInvariant()
$zipHash = (Get-FileHash -LiteralPath $zipPath -Algorithm SHA256).Hash.ToLowerInvariant()
$zipInfo = Get-Item -LiteralPath $zipPath
$exeInfo = Get-Item -LiteralPath (Join-Path $stageDir 'Spectra.exe')
$jbCount = (Get-ChildItem -LiteralPath (Join-Path $stageDir 'jailbreak') -Filter 'AGENT.md' -Recurse).Count
$manifest = [ordered]@{
    schemaVersion = 1
    sourceCommit = $commit
    worktreeDirty = $sourceChanges.Count -gt 0
    worktreeStatus = $sourceChanges
    backend = $Backend
    createdAtUtc = [DateTimeOffset]::UtcNow.ToString('o')
    zip = [ordered]@{ path = $zipInfo.Name; sha256 = $zipHash; bytes = $zipInfo.Length }
    exe = [ordered]@{ path = 'Spectra-win-x64/Spectra.exe'; sha256 = $exeHash; bytes = $exeInfo.Length }
}
$utf8 = New-Object System.Text.UTF8Encoding($false)
[IO.File]::WriteAllLines((Join-Path $releaseRoot 'SHA256SUMS.txt'), @(
    "$zipHash  $($manifest.zip.path)", "$exeHash  $($manifest.exe.path)"
), $utf8)
[IO.File]::WriteAllText((Join-Path $releaseRoot 'build-manifest.json'), ($manifest | ConvertTo-Json -Depth 5), $utf8)

Write-Host ""
Write-Host "Packaged successfully:"
Write-Host "  Folder : $stageDir"
Write-Host "  Archive: $($zipInfo.FullName) ($([Math]::Round($zipInfo.Length / 1MB, 2)) MB)"
Write-Host "  EXE    : $($exeInfo.Length) bytes | SHA256: $exeHash"
Write-Host "  ZIP    : $($zipInfo.Length) bytes | SHA256: $zipHash"
Write-Host "  Source : $commit | dirty=$($manifest.worktreeDirty) | $Backend"
Write-Host "  Profiles: $jbCount AGENT.md files included under jailbreak\"
