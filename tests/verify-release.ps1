param(
    [Parameter(Mandatory)][string]$PackagePath,
    [string]$OutputDirectory = (Join-Path $PSScriptRoot ('../.build/release-checks/' + [guid]::NewGuid().ToString('N'))),
    [string]$ModelPath,
    [string]$ExpectedCommit,
    [switch]$RequireValidSignature,
    [switch]$RequireCloudflared,
    [switch]$GpuSmoke,
    [switch]$OllamaIsolation
)
$ErrorActionPreference = 'Stop'

$zip = Get-Item -LiteralPath $PackagePath
$out = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
[void](New-Item -ItemType Directory -Path $out -Force)
if (Get-ChildItem -LiteralPath $out -Force | Select-Object -First 1) {
    throw 'Use a fresh verification directory.'
}

$modelName = 'SmolLM2-135M-Instruct.Q4_K_M.gguf'
$modelSource = "https://huggingface.co/QuantFactory/SmolLM2-135M-Instruct-GGUF/resolve/a6b7826ed969c3926a98359e39912af137b464cb/$modelName"
$modelHash = '8030f04528538d47bda434f6f0bdf3952c40a58123e4d5e755332f23731a8684'
$report = [ordered]@{
    schemaVersion = 1
    result = 'failed'
    error = $null
    build = $null
    signature = $null
    archive = $zip.FullName
    extractedExe = $null
    model = [ordered]@{ source = $modelSource; sha256 = $modelHash }
    host = [ordered]@{
        windowsVersion = [Environment]::OSVersion.Version.ToString()
        processor = Get-ItemPropertyValue 'HKLM:\HARDWARE\DESCRIPTION\System\CentralProcessor\0' -Name ProcessorNameString
    }
    checks = [ordered]@{ integrity = 'pending'; startup = 'pending'; geminiUnpack = 'pending'; inference = 'pending'; gpuOffload = 'not_requested' }
}
if ($GpuSmoke) {
    $report.checks.startup = 'not_requested'
    $report.checks.geminiUnpack = 'not_requested'
    $report.checks.gpuOffload = 'pending'
}
if ($OllamaIsolation) { $report.checks.ollamaIsolation = 'pending' }

function Confirm-OllamaUnavailable {
    if (Get-Command ollama.exe -CommandType Application -ErrorAction SilentlyContinue) {
        throw 'Remove the Ollama executable directory from this verification shell PATH.'
    }
    if (Get-Process -Name '*ollama*' -ErrorAction SilentlyContinue) {
        throw 'An Ollama process is running. Use a Windows session without an active Ollama service.'
    }
    $endpoints = & "$env:WINDIR/System32/netstat.exe" -ano
    if ($LASTEXITCODE -ne 0) { throw 'Cannot verify Windows TCP listeners.' }
    if ($endpoints -match '^\s*TCP\s+\S+:11434\s+\S+\s+LISTENING\b') {
        throw 'An application is listening on the default Ollama TCP port 11434.'
    }
    foreach ($address in @([Net.IPAddress]::Loopback, [Net.IPAddress]::IPv6Loopback)) {
        $client = [Net.Sockets.TcpClient]::new($address.AddressFamily)
        try {
            $client.Connect($address, 11434)
            throw "The default Ollama port is reachable on $address."
        } catch [Net.Sockets.SocketException] {
            if ($_.Exception.SocketErrorCode -notin @('ConnectionRefused', 'AccessDenied')) { throw }
            Write-Host "PASS TCP 11434 is inaccessible on $address ($($_.Exception.SocketErrorCode))"
        } finally { $client.Dispose() }
    }
    Write-Host 'PASS Ollama is absent from the test PATH and visible process list'
}

function Confirm-BuildFile($File, $Recorded) {
    if ($File.Length -ne $Recorded.bytes -or (Get-FileHash -LiteralPath $File.FullName -Algorithm SHA256).Hash -ne $Recorded.sha256) {
        throw "Size or SHA-256 mismatch for $($File.FullName)"
    }
}

$originalOllamaCache = $env:SPECTRA_OLLAMA_MODELS
$phase = 'integrity'
try {
    $manifest = Get-Content -LiteralPath (Join-Path $zip.DirectoryName 'build-manifest.json') -Raw | ConvertFrom-Json
    $report.build = $manifest
    if ($manifest.schemaVersion -ne 1 -or $manifest.sourceCommit -notmatch '^[a-f0-9]{40}$' -or
        $manifest.backend -notin @('cpu', 'vulkan', 'cuda') -or $manifest.zip.path -cne $zip.Name -or
        $manifest.exe.path -cne 'Spectra-win-x64/Spectra.exe') {
        throw 'Invalid build manifest for this package.'
    }
    if ($ExpectedCommit -and $manifest.sourceCommit -ne $ExpectedCommit) { throw 'Unexpected Spectra source commit.' }
    $sums = Get-Content -LiteralPath (Join-Path $zip.DirectoryName 'SHA256SUMS.txt')
    if ($sums.Count -ne 2 -or $sums[0] -cne "$($manifest.zip.sha256)  $($manifest.zip.path)" -or
        $sums[1] -cne "$($manifest.exe.sha256)  $($manifest.exe.path)") { throw 'SHA256SUMS.txt differs from the build manifest.' }
    Confirm-BuildFile $zip $manifest.zip

    $extract = Join-Path $out 'extracted'
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [IO.Compression.ZipFile]::ExtractToDirectory($zip.FullName, $extract)
    $app = Get-Item -LiteralPath (Join-Path $extract $manifest.exe.path)
    $report.extractedExe = $app.FullName
    Confirm-BuildFile $app $manifest.exe
    foreach ($path in @('README.md', '快速开始.txt', 'docs/comfyui.md', 'docs/codex-integration-architecture.md', 'models/把GGUF模型放这里即可自动识别.txt')) {
        if (!(Test-Path -LiteralPath (Join-Path $app.DirectoryName $path) -PathType Leaf)) { throw "Missing package file $path" }
    }
    if (!(Get-ChildItem -LiteralPath (Join-Path $app.DirectoryName 'jailbreak') -Recurse -File -Filter 'AGENT.md' | Select-Object -First 1)) {
        throw 'Missing packaged model profiles.'
    }
    $report.checks.integrity = 'passed'
    Write-Host "PASS ZIP and extracted EXE match the recorded SHA-256 values for $($manifest.sourceCommit) (dirty=$($manifest.worktreeDirty))"

    $phase = $null
    $signature = Get-AuthenticodeSignature -LiteralPath $app.FullName
    $report.signature = [ordered]@{
        status = [string]$signature.Status
        message = $signature.StatusMessage
        signerThumbprint = $signature.SignerCertificate.Thumbprint
        timestampThumbprint = $signature.TimeStamperCertificate.Thumbprint
    }
    Write-Host "Authenticode $($signature.Status)"
    if ($RequireValidSignature -and $signature.Status -ne 'Valid') { throw 'A trusted Authenticode signature is required.' }
    if ($GpuSmoke -and $manifest.backend -eq 'cpu') { throw 'GPU smoke requires a Vulkan or CUDA package.' }
    if ($OllamaIsolation) {
        $phase = 'ollamaIsolation'
        if ($GpuSmoke -or $manifest.backend -ne 'cpu') { throw 'Ollama isolation uses the CPU release package.' }
        Confirm-OllamaUnavailable
        $env:SPECTRA_OLLAMA_MODELS = Join-Path $out 'ollama-fixture'
    }

    $verify = Join-Path $PSScriptRoot 'verify.ps1'
    $verifyArgs = @{ AppPath = $app.FullName; ScratchDirectory = $out; LoadPackagedExe = $true }
    if (!$GpuSmoke) {
        $phase = 'startup'
        $startup = Join-Path $out 'startup-store'
        [void](New-Item -ItemType Directory -Path $startup)
        $process = Start-Process -FilePath $app.FullName -WorkingDirectory $app.DirectoryName -PassThru -WindowStyle Hidden `
            -ArgumentList @('--verify-startup', ('"' + $startup + '"')) -RedirectStandardError (Join-Path $out 'startup-error.log')
        try {
            if (!$process.WaitForExit(60000)) { $process.Kill(); $process.WaitForExit(); throw 'WPF startup timed out.' }
            if ($process.ExitCode -ne 0) { throw "WPF startup exited with code $($process.ExitCode)." }
        } finally { $process.Dispose() }
        $report.checks.startup = 'passed'
        Write-Host 'PASS extracted EXE rendered its WPF window and exited normally'

        $phase = 'geminiUnpack'
        $unpackOutput = @(& $verify @verifyArgs -GeminiUnpack | Tee-Object -FilePath (Join-Path $out 'gemini-unpack.log'))
        $unpackOutput | Write-Output
        $report.cloudflaredEmbedded = $unpackOutput -contains 'cloudflared=embedded'
        if ($RequireCloudflared -and !$report.cloudflaredEmbedded) { throw 'The packaged EXE is missing the bundled cloudflared client.' }
        $report.checks.geminiUnpack = 'passed'
    }

    $phase = 'inference'
    if (!$ModelPath) {
        $cache = Join-Path $PSScriptRoot '../.build/release-models'
        [void](New-Item -ItemType Directory -Path $cache -Force)
        $ModelPath = Join-Path $cache $modelName
        if (!(Test-Path -LiteralPath $ModelPath)) {
            $partial = "$ModelPath.$([guid]::NewGuid().ToString('N')).download"
            try {
                Invoke-WebRequest -UseBasicParsing -Uri $modelSource -OutFile $partial -TimeoutSec 240
                if ((Get-FileHash -LiteralPath $partial -Algorithm SHA256).Hash -ne $modelHash) { throw 'Downloaded GGUF SHA-256 mismatch.' }
                Move-Item -LiteralPath $partial -Destination $ModelPath -Force
            } finally {
                if (Test-Path -LiteralPath $partial) { Remove-Item -LiteralPath $partial }
            }
        }
    }
    if ((Get-FileHash -LiteralPath $ModelPath -Algorithm SHA256).Hash -ne $modelHash) { throw 'GGUF SHA-256 mismatch.' }
    Write-Host "PASS pinned GGUF SHA-256 $modelHash"
    $inferenceLog = Join-Path $out 'inference.log'
    $inferenceOutput = @(& $verify @verifyArgs -ReleaseBackend $manifest.backend -ModelPath $ModelPath -GpuSmoke:$GpuSmoke |
        Tee-Object -FilePath $inferenceLog)
    $inferenceOutput | Write-Output
    $report.checks.inference = 'passed'
    if ($OllamaIsolation) {
        $phase = 'ollamaIsolation'
        & $verify @verifyArgs -OllamaIsolation -ModelPath $ModelPath | Tee-Object -FilePath (Join-Path $out 'ollama-isolation.log')
        Confirm-OllamaUnavailable
        $report.checks.ollamaIsolation = 'passed'
    }
    if ($GpuSmoke) {
        $report.cloudflaredEmbedded = $inferenceOutput -contains 'cloudflared=embedded'
        $report.checks.gpuOffload = 'passed'
        $report.gpuEvidence = @($inferenceOutput | Where-Object { $_ -match 'using device|offloaded \d+/\d+ layers to GPU|compute buffer size' })
        $phase = $null
        if ($RequireCloudflared -and !$report.cloudflaredEmbedded) { throw 'The packaged EXE is missing the bundled cloudflared client.' }
    }
    $report.result = 'passed'
} catch {
    if ($GpuSmoke -and $phase -eq 'inference' -and $inferenceLog -and (Test-Path -LiteralPath $inferenceLog) -and
        (Select-String -LiteralPath $inferenceLog -SimpleMatch 'PASS real bundled GGUF inference streamed text with exact token counts' -Quiet)) {
        $report.checks.inference = 'passed'
        $phase = 'gpuOffload'
    }
    if ($phase) { $report.checks[$phase] = 'failed' }
    $report.error = $_.Exception.Message
    throw
} finally {
    if ($OllamaIsolation) { $env:SPECTRA_OLLAMA_MODELS = $originalOllamaCache }
    $report | ConvertTo-Json -Depth 7 | Set-Content -LiteralPath (Join-Path $out 'verification.json') -Encoding utf8
}
