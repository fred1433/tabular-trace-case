# Restores the pinned Contoso V2 backup into SQL Server and lets the Analysis Services service account read it.
. "$PSScriptRoot/common.ps1"

$work = $env:CASEDATA
New-Item -ItemType Directory -Force "$work\bak", "$work\db" | Out-Null
icacls $work /grant 'Everyone:(OI)(CI)F' /T /Q | Out-Null

$archive = python scripts/fetch.py contoso $env:DATASET "$work\archive"
if ($LASTEXITCODE -ne 0) { throw "fetch failed" }
Invoke-Logged 'extract-backup' { 7z x $archive "-o$work\bak" -y }
$bak = Get-ChildItem "$work\bak" -Recurse -Filter *.bak | Select-Object -First 1
if (-not $bak) { throw "no .bak in $archive" }
icacls $work /grant 'Everyone:(OI)(CI)F' /T /Q | Out-Null
"backup file: $($bak.Name), $([math]::Round($bak.Length / 1MB)) MB"

$master = "$env:SQLCS;Initial Catalog=master"
$list = Join-Path $env:RUNNER_TEMP 'filelist.csv'
Tool sql --sql $master --file sql/filelist.sql --var "BAK=$($bak.FullName)" --out $list
$moves = Import-Csv $list | ForEach-Object {
    $ext = switch ($_.Type) { 'D' { if ($_.FileId -eq '1') { '.mdf' } else { '.ndf' } } 'L' { '.ldf' } default { '' } }
    "MOVE N'$($_.LogicalName)' TO N'$work\db\$($_.LogicalName)$ext'"
}
$restore = Join-Path $env:RUNNER_TEMP 'restore.sql'
"RESTORE DATABASE [$env:SQLDB] FROM DISK = N'$($bak.FullName)' WITH REPLACE, $($moves -join ', ');" | Out-File -Encoding utf8 $restore
Tool sql --sql $master --file $restore
Remove-Item "$work\bak" -Recurse -Force

Tool sql --sql $master --file sql/grant.sql --var 'AS_ACCOUNT=NT Service\MSOLAP$QIS' --var "SQLDB=$env:SQLDB"
"restored $env:SQLDB and granted read access to NT Service\MSOLAP`$QIS"
