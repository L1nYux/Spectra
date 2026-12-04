param(
    [ValidateSet('cpu','vulkan','cuda')][string]$Backend = 'cpu',
    [int]$Jobs = 6
)
$ErrorActionPreference = 'Stop'

$root = $PSScriptRoot
$buildDir = Join-Path $root '.build/package'
[void](New-Item -ItemType Directory -Path $buildDir -Force)
$exe = Join-Path $buildDir 'Spectra.exe'
$buildScript = Join-Path $root 'build.ps1'

Write-Host '[1/3] Building Spectra.exe ...'
& $buildScript -Backend $Backend -Jobs $Jobs -OutputPath $exe
if ($LASTEXITCODE -ne 0 -or !(Test-Path -LiteralPath $exe)) {
    throw 'Spectra.exe build failed.'
}

$releaseRoot = Join-Path $root 'release'
$stageDir = Join-Path $releaseRoot 'Spectra-win-x64'
$zipPath = Join-Path $releaseRoot 'Spectra-win-x64.zip'

Write-Host '[2/3] Staging release folder ...'
$resolvedReleaseRoot = [IO.Path]::GetFullPath($releaseRoot).TrimEnd([IO.Path]::DirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar
if (![IO.Path]::GetFullPath($stageDir).StartsWith($resolvedReleaseRoot, [StringComparison]::OrdinalIgnoreCase) -or
    ![IO.Path]::GetFullPath($zipPath).StartsWith($resolvedReleaseRoot, [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Release outputs must stay inside the repository release directory.'
}
if (Test-Path -LiteralPath $stageDir) {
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

支持与 Ollama 模型缓存自动发现（如电脑已安装 Ollama 并下载过模型，无需重复拷贝）。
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
     - 完全离线免费！把 .gguf 模型放到 models\ 文件夹（或复用本机 Ollama 模型）
     - 打开「模型设置」点选模型即可聊天，支持 KV 缓存复用与工具调用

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

v1.1.0 新增 ComfyUI 连接与 Codex 只读审查实验接入。
ComfyUI 用法见 docs/comfyui.md。
Codex 正式执行仍待 Windows 隔离后端就绪，请查看控制台提示及 docs/codex-integration-architecture.md。
"@
[IO.File]::WriteAllText((Join-Path $stageDir '快速开始.txt'), $quickStart, (New-Object System.Text.UTF8Encoding($true)))

Write-Host '[3/3] Creating release ZIP archive ...'
$ProgressPreference = 'SilentlyContinue'
Add-Type -AssemblyName System.IO.Compression.FileSystem
[IO.Compression.ZipFile]::CreateFromDirectory($stageDir, $zipPath, [IO.Compression.CompressionLevel]::Optimal, $true)

$exeHash = (Get-FileHash -LiteralPath (Join-Path $stageDir 'Spectra.exe') -Algorithm SHA256).Hash
$zipHash = (Get-FileHash -LiteralPath $zipPath -Algorithm SHA256).Hash
$zipInfo = Get-Item -LiteralPath $zipPath
$exeInfo = Get-Item -LiteralPath (Join-Path $stageDir 'Spectra.exe')
$jbCount = (Get-ChildItem -LiteralPath (Join-Path $stageDir 'jailbreak') -Filter 'AGENT.md' -Recurse).Count

Write-Host ""
Write-Host "Packaged successfully:"
Write-Host "  Folder : $stageDir"
Write-Host "  Archive: $($zipInfo.FullName) ($([Math]::Round($zipInfo.Length / 1MB, 2)) MB)"
Write-Host "  EXE    : $($exeInfo.Length) bytes | SHA256: $exeHash"
Write-Host "  ZIP    : $($zipInfo.Length) bytes | SHA256: $zipHash"
Write-Host "  Profiles: $jbCount AGENT.md files included under jailbreak\"
