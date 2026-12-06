# SQL Server 2022 Developer (database engine, to restore Contoso V2) and Analysis Services in Tabular mode,
# one named instance QIS, installed by Chocolatey as in DbDataSync/DbDataKit (shared-ci.yml, job semantic-ssas),
# with the database engine added. Two attempts: the command as is, then the same command after freeing disk
# space, with the package version pinned.
. "$PSScriptRoot/common.ps1"

$params = '/FEATURES=SQLENGINE,AS /ASSERVERMODE=TABULAR /INSTANCENAME=QIS /ASSYSADMINACCOUNTS=BUILTIN\Administrators /SQLSYSADMINACCOUNTS=BUILTIN\Administrators /TCPENABLED=1 /BROWSERSVCSTARTUPTYPE=Automatic'
$pinned = '16.0.1000.20260902'

function Install-Attempt([int]$n, [string[]]$extra) {
    $log = Join-Path $env:RUNNER_TEMP "choco-$n.log"
    choco install sql-server-2022 -y --no-progress @extra --params "'$params'" *> $log
    $code = $LASTEXITCODE
    # Messages go to the host: the function's only output is the exit code.
    Write-Host "attempt ${n}: choco exit code $code"
    if ($code -ne 0) {
        Show-Log $log 40 | Write-Host
        Get-ChildItem 'C:\Program Files\Microsoft SQL Server\*\Setup Bootstrap\Log' -Recurse -Filter Summary.txt -ErrorAction SilentlyContinue |
            ForEach-Object { Write-Host "--- $($_.FullName)"; Show-Log $_.FullName 40 | Write-Host }
    }
    return [int]$code
}

$code = Install-Attempt 1 @()
if ($code -ne 0) {
    "freeing disk space before the second attempt"
    foreach ($dir in 'C:\Android', 'C:\hostedtoolcache\windows\go', 'C:\hostedtoolcache\windows\Ruby', 'C:\hostedtoolcache\windows\PyPy', 'C:\Program Files\dotnet\sdk\6.0*') {
        Remove-Item $dir -Recurse -Force -ErrorAction SilentlyContinue
    }
    $code = Install-Attempt 2 @('--version', $pinned, '--force')
}
if ($code -ne 0) {
    "INSTALL FAILED TWICE" | Out-File (Join-Path $env:RUNNER_TEMP 'install-failed.txt')
    throw "Analysis Services could not be installed in two attempts"
}
Get-Service 'MSSQL$QIS', 'MSOLAP$QIS', 'SQLBrowser' | Format-Table -AutoSize Name, Status, StartType
Set-Service SQLBrowser -StartupType Manual -ErrorAction SilentlyContinue
Start-Service SQLBrowser -ErrorAction SilentlyContinue

# A named instance is reached on the dynamic port it writes to msmdsrv.port.txt, or through SQL Browser.
$portFile = $null
for ($i = 0; $i -lt 18 -and -not $portFile; $i++) {
    $portFile = Get-ChildItem 'C:\Program Files\Microsoft SQL Server' -Recurse -Filter msmdsrv.port.txt -ErrorAction SilentlyContinue | Select-Object -First 1
    if (-not $portFile) { Start-Sleep -Seconds 5 }
}
if ($portFile) {
    $port = (Get-Content $portFile.FullName -Raw) -replace '\D', ''
    $server = "localhost:$port"
    "Analysis Services listens on port $port ($($portFile.FullName))"
} else {
    $proc = Get-Process msmdsrv -ErrorAction SilentlyContinue | Select-Object -First 1
    $listen = if ($proc) { Get-NetTCPConnection -OwningProcess $proc.Id -State Listen -ErrorAction SilentlyContinue | Where-Object LocalAddress -in '0.0.0.0', '::', '127.0.0.1', '::1' | Select-Object -First 1 } else { $null }
    if ($listen) {
        $server = "localhost:$($listen.LocalPort)"
        "no msmdsrv.port.txt; msmdsrv listens on port $($listen.LocalPort)"
    } else {
        $server = 'localhost\QIS'
        "no msmdsrv.port.txt; connecting by instance name through SQL Browser"
    }
}
"AS=Data Source=$server" | Out-File -Append -Encoding utf8 $env:GITHUB_ENV
"AS_SERVER=$server" | Out-File -Append -Encoding utf8 $env:GITHUB_ENV
"SQLCS=Data Source=localhost\QIS;Integrated Security=SSPI;Persist Security Info=false" | Out-File -Append -Encoding utf8 $env:GITHUB_ENV
