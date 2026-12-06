param(
    [Parameter(Mandatory)][string]$AppPath,
    [string]$OutputDirectory = (Join-Path $PSScriptRoot ('../.build/comfy-task-checks/' + [guid]::NewGuid().ToString('N'))),
    [string]$PythonPath = 'python',
    [string]$LiveUrl,
    [string]$DiagnosticModelPath
)
$ErrorActionPreference='Stop'
$output=$ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
[void](New-Item -ItemType Directory -Path $output -Force)
if(Get-ChildItem -LiteralPath $output -Force | Select-Object -First 1){throw 'Use a fresh ComfyUI verification directory.'}
$verify=Join-Path $PSScriptRoot 'verify.ps1'
$settings=@{AppPath=$AppPath;ScratchDirectory=$output}
if($LiveUrl) {
    & $verify @settings -ComfyTasksUrl $LiveUrl -ComfyTasksLive | Tee-Object -FilePath (Join-Path $output 'live.log')
    return
}

$fixture=Join-Path $PSScriptRoot 'comfy_fixture.py'
$processes=@()
try {
    $fixtureCount=if($DiagnosticModelPath){1}else{2}
    $urls=@(1..$fixtureCount | ForEach-Object {
        $portFile=Join-Path $output "port-$_.txt"
        $process=Start-Process -FilePath $PythonPath -ArgumentList @('-B',('"'+$fixture+'"'),('"'+$portFile+'"')) `
            -WindowStyle Hidden -PassThru -RedirectStandardError (Join-Path $output "fixture-$_.log")
        $processes+=$process
        $until=[DateTime]::UtcNow.AddSeconds(12)
        $port=0
        while(!$process.HasExited -and [DateTime]::UtcNow -lt $until) {
            if((Test-Path -LiteralPath $portFile) -and [int]::TryParse((Get-Content -LiteralPath $portFile -Raw),[ref]$port) -and $port -gt 0){break}
            Start-Sleep -Milliseconds 100
        }
        if(!$port){throw "ComfyUI fixture failed. See fixture-$_.log."}
        "http://127.0.0.1:$port"
    })
    if($DiagnosticModelPath) {
        & $verify @settings -ComfyTasksUrl $urls[0] -ModelPath $DiagnosticModelPath -ConnectionDiagnostics | Tee-Object -FilePath (Join-Path $output 'diagnostics.log')
    } else {
        & $verify @settings -ComfyTasksUrl $urls[0] -ComfyTasksAltUrl $urls[1] | Tee-Object -FilePath (Join-Path $output 'fixtures.log')
    }
} finally {
    foreach($process in $processes){
        if(!$process.HasExited){$process.Kill();[void]$process.WaitForExit(5000)}
        $process.Dispose()
    }
}
