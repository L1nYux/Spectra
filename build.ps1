param([string]$LlamaSource = (Join-Path $PSScriptRoot '.build/llama-sparse'), [int]$Jobs = 6,
      [string]$OutputPath = (Join-Path $PSScriptRoot 'Spectra.exe'),
      [ValidateSet('cpu','vulkan','cuda')][string]$Backend = 'cpu',
      [string]$CloudflaredPath = (Join-Path $PSScriptRoot '.build/cloudflared.exe'),
      [string]$GeminiRuntimePath = (Join-Path $PSScriptRoot '.build/gemini-runtime.zip'))
$ErrorActionPreference = 'Stop'
$commit = '171527522610996f5f0acf12334e185156ca8f44'
if (!(Test-Path -LiteralPath (Join-Path $LlamaSource 'include/llama.h'))) {
    throw 'llama.cpp v1.1.0 source is required. See README.md for the pinned source checkout.'
}
$LlamaSource = (Resolve-Path -LiteralPath $LlamaSource).Path
if (Test-Path -LiteralPath (Join-Path $LlamaSource '.git')) {
    $actual = & git -c "safe.directory=$($LlamaSource.Replace('\','/'))" -C $LlamaSource rev-parse HEAD
    if ($LASTEXITCODE -ne 0 -or $actual -ne $commit) { throw "Expected llama.cpp commit $commit" }
}
$Backend = $Backend.ToLowerInvariant()
$nativeBuild = Join-Path $PSScriptRoot $(if($Backend -eq 'cpu'){'.build/native'}else{".build/native-$Backend"})
& cmake -S (Join-Path $PSScriptRoot 'native') -B $nativeBuild -G Ninja -DCMAKE_BUILD_TYPE=Release "-DLLAMA_SOURCE=$LlamaSource" "-DL1NYUX_BACKEND=$Backend"
if ($LASTEXITCODE -ne 0) { throw 'Native engine configuration failed' }
& cmake --build $nativeBuild --target l1nyux-local --parallel $Jobs
if ($LASTEXITCODE -ne 0) { throw 'Native engine compilation failed' }
$worker = Join-Path $nativeBuild 'l1nyux-local.exe'
$license = Join-Path $LlamaSource 'LICENSE'
$jsonLicense = Join-Path $LlamaSource 'licenses/LICENSE-jsonhpp'
$httpLicense = Join-Path $LlamaSource 'vendor/cpp-httplib/LICENSE'
$gemini = [IO.Path]::GetFullPath($GeminiRuntimePath)
$style = Join-Path $PSScriptRoot 'gemini/workstyle.md'
$comfyTools = Join-Path $PSScriptRoot 'gemini/comfy_tools.json'
if (!(Test-Path -LiteralPath $gemini)) { throw 'Build the Gemini runtime ZIP as described in README.md.' }
$framework = Join-Path $env:WINDIR 'Microsoft.NET/Framework64/v4.0.30319'
$wpf = Join-Path $framework 'WPF'
$references = @('System.dll','System.Core.dll','System.Drawing.dll','System.IO.Compression.dll','System.IO.Compression.FileSystem.dll','System.Net.Http.dll','System.Security.dll','System.Web.Extensions.dll','System.Windows.Forms.dll','System.Xaml.dll') | ForEach-Object { '/r:' + (Join-Path $framework $_) }
$references += @('WindowsBase.dll','PresentationCore.dll','PresentationFramework.dll') | ForEach-Object { '/r:' + (Join-Path $wpf $_) }
$sources = @(Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot 'src') -Filter '*.cs' | ForEach-Object FullName)
$cloudflared = $CloudflaredPath
$cloudResource = @()
if ((Test-Path -LiteralPath $cloudflared) -and (Get-FileHash -LiteralPath $cloudflared -Algorithm SHA256).Hash -eq '555b46c85582461d189cac30d14ad05480d612613801be9f110b8ce08c5b2113') {
    $cloudLicense=Join-Path $PSScriptRoot '.build/cloudflared-LICENSE.txt'
    if(!(Test-Path -LiteralPath $cloudLicense)){throw 'Download the official cloudflared LICENSE before bundling the tunnel client.'}
    $cloudResource = @("/resource:$cloudflared,cloudflared.exe","/resource:$cloudLicense,cloudflared.LICENSE")
}
$output = [IO.Path]::GetFullPath($OutputPath)
$theme = Join-Path $PSScriptRoot 'src/Theme.xaml'
$icon = Join-Path $PSScriptRoot 'src/Harness.ico'
$manifest = Join-Path $PSScriptRoot 'src/Harness.manifest'
$backendDefine = '/define:L1NYUX_' + $Backend.ToUpperInvariant()
$cloudResource += "/resource:$comfyTools,ComfyTools.json"
& (Join-Path $framework 'csc.exe') /nologo /langversion:5 /target:winexe /platform:x64 /optimize+ /utf8output /codepage:65001 $backendDefine "/win32icon:$icon" "/win32manifest:$manifest" "/resource:$theme,Theme.xaml" "/resource:$worker,l1nyux-local.exe" "/resource:$license,llama.cpp.LICENSE" "/resource:$jsonLicense,json.hpp.LICENSE" "/resource:$httpLicense,cpp-httplib.LICENSE" "/resource:$gemini,GeminiRuntime.zip" "/resource:$style,GeminiWorkstyle.md" "/out:$output" @cloudResource @references @sources
if ($LASTEXITCODE -ne 0) { throw 'Compilation failed' }
Get-Item -LiteralPath $output | Select-Object FullName,Length
