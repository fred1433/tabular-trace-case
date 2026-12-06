# Shared by the workflow steps. Nothing here prints a duration: logs of the tools are kept in files and
# shown only through Show-Log, which masks anything that looks like a time.
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

function Show-Log([string]$Path, [int]$Tail = 60) {
    if (-not (Test-Path $Path)) { return }
    Get-Content $Path -Tail $Tail | ForEach-Object {
        $_ -replace '\d+([.,]\d+)?\s*(ms|msec|milliseconds?|s|sec|secs|seconds?|minutes?|min)\b', '[time removed]' `
           -replace '\d{1,2}:\d{2}:\d{2}([.,]\d+)?', '[time removed]'
    }
}

function Invoke-Logged([string]$Name, [scriptblock]$Block) {
    $log = Join-Path $env:RUNNER_TEMP "$Name.log"
    & $Block *> $log
    $code = $LASTEXITCODE
    if ($code -ne 0) {
        "---- $Name failed with exit code $code; end of its log:"
        Show-Log $log
        throw "$Name failed ($code)"
    }
    "$Name ok"
}

function Tool { & $env:TOOL @args; if ($LASTEXITCODE -ne 0) { throw "tracecase $($args[0]) failed ($LASTEXITCODE)" } }
