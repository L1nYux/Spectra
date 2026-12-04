param([string]$ModelPath, [switch]$GeminiRuntime, [string]$AppPath,
      [switch]$Eval, [string]$PythonPath='python', [switch]$WorkspaceUI, [switch]$NativeTools, [switch]$PhaseThreeUI, [switch]$GeminiUnpack, [switch]$FeaturesUI,
      [switch]$ComfyUI, [string]$ScratchDirectory=([IO.Path]::GetTempPath()))
$ErrorActionPreference='Stop'
$project=Split-Path $PSScriptRoot
$run=Join-Path ([IO.Path]::GetFullPath($ScratchDirectory)) ('L1nyux-verify-'+[guid]::NewGuid().ToString('N'))
[void](New-Item -ItemType Directory -Path $run)
$defaultApp=if(Test-Path -LiteralPath (Join-Path $project 'Spectra.exe')){Join-Path $project 'Spectra.exe'}else{Join-Path $project 'L1nyux Harness.exe'}
$app=if($AppPath){(Resolve-Path -LiteralPath $AppPath).Path}else{$defaultApp}
Copy-Item -LiteralPath $app -Destination $run
$fw=Join-Path $env:WINDIR 'Microsoft.NET/Framework64/v4.0.30319'
$refs=@('System.dll','System.Core.dll','System.IO.Compression.dll','System.Net.Http.dll','System.Xaml.dll','System.Web.Extensions.dll') | ForEach-Object {'/r:'+(Join-Path $fw $_)}
$refs+=@('WindowsBase.dll','PresentationCore.dll','PresentationFramework.dll') | ForEach-Object {'/r:'+(Join-Path $fw ('WPF/'+$_))}
$test=Join-Path $run 'Verify.exe'
$manifest=Join-Path $project 'src/Harness.manifest'
$sources=@(Get-ChildItem -LiteralPath $PSScriptRoot -Filter '*Verify.cs' | ForEach-Object FullName)
& (Join-Path $fw 'csc.exe') /nologo /langversion:5 /codepage:65001 /utf8output /target:exe /platform:x64 "/win32manifest:$manifest" "/out:$test" "/r:$app" @refs @sources
if($LASTEXITCODE){throw 'Test compilation failed'}
if($ComfyUI){
    & $test comfy $run
}elseif($WorkspaceUI){
    & $test workspace-ui $run
}elseif($FeaturesUI){
    & $test features-ui $run
}elseif($Eval){
    & $PythonPath (Join-Path $PSScriptRoot 'evals/run_eval.py') --runner $test --output (Join-Path $project '.build/eval')
}elseif($GeminiUnpack){
    & $test gemini-unpack $run
}elseif($GeminiRuntime){
    $fixture=Join-Path $project ('.build/gemini-fixture-'+[guid]::NewGuid().ToString('N'))
    [void](New-Item -ItemType Directory -Path $fixture)
    & $test gemini $fixture
}elseif($PhaseThreeUI){ & $test phase-three-ui $run }
elseif($NativeTools){ & $test native-tools (Resolve-Path -LiteralPath $ModelPath).Path }
elseif($ModelPath){ & $test real (Resolve-Path -LiteralPath $ModelPath).Path }else{ & $test $run }
if($LASTEXITCODE){throw 'Verification failed'}
Write-Output $run
