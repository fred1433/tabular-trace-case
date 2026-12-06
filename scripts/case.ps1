# The case, phase by phase. Every output lands in $env:EVIDENCE (evidence/<commit sha>).
#   model      deploy "before", process, VPAX; deploy "after", process, VPAX; row counts
#   results    each filter context, for each variant of the measure, plus the SQL Server expected values
#   traces     one server trace per variant (xmSQL, plans, counts)
#   benchmark  DAX Studio dscmd benchmark, alternating the order of the variants, timing columns removed
#   explore    candidate expressions traced for exploration only (nothing kept)
param([Parameter(Mandatory)][ValidateSet('model', 'results', 'traces', 'benchmark', 'explore')][string]$Phase)
. "$PSScriptRoot/common.ps1"

$ev = $env:EVIDENCE
$sqlModelCs = "Data Source=localhost\\QIS;Initial Catalog=$env:SQLDB;Integrated Security=SSPI;Persist Security Info=false"
$sqlCs = "$env:SQLCS;Initial Catalog=$env:SQLDB"
$variants = [ordered]@{ original = '[Promo Sales (original)]'; rewritten = '[Promo Sales (rewritten)]'; rejected = '[Promo Sales (rejected)]' }

function Get-DaxStudio {
    $zip = python scripts/fetch.py daxstudio - "$env:CASEDATA\daxstudio-zip"
    if ($LASTEXITCODE -ne 0) { throw "fetch dax studio failed" }
    $dir = "$env:CASEDATA\daxstudio"
    if (-not (Test-Path $dir)) { Expand-Archive $zip -DestinationPath $dir }
    $exe = Get-ChildItem $dir -Recurse -Filter dscmd.exe | Select-Object -First 1
    if (-not $exe) { throw "dscmd.exe not found in the DAX Studio portable archive" }
    return $exe.FullName
}

function Get-Params {
    $p = Import-Csv "$ev\params.csv" | Select-Object -First 1
    return @('--var', "YEARS=$($p.YEARS)", '--var', "STORE_KEY=$($p.STORE_KEY)", '--var', "EMPTY_YEAR=$($p.EMPTY_YEAR)")
}

function Write-Query([string]$Template, [string]$Measure, [string]$Out) {
    $p = Import-Csv "$ev\params.csv" | Select-Object -First 1
    (Get-Content $Template -Raw).Replace('{{MEASURE}}', $Measure).Replace('{{YEARS}}', $p.YEARS).Replace('{{STORE_KEY}}', $p.STORE_KEY).Replace('{{EMPTY_YEAR}}', $p.EMPTY_YEAR) |
        Out-File -Encoding utf8 $Out
}

switch ($Phase) {
    'model' {
        New-Item -ItemType Directory -Force "$ev\vpax" | Out-Null
        Tool info --as $env:AS --out "$ev\server.json"
        $dscmd = Get-DaxStudio
        foreach ($variant in 'before', 'after') {
            Tool tmsl --as $env:AS --file "model\$variant.tmsl.json" --var "DB=$env:DB" --var "SQL_CONNECTION=$sqlModelCs"
            Tool tmsl --as $env:AS --file 'model\refresh.tmsl.json' --var "DB=$env:DB"
            Invoke-Logged "vpax-$variant" { & $dscmd vpax "$ev\vpax\$variant.vpax" -s $env:AS_SERVER -d $env:DB }
            python scripts/vpax_columns.py "$ev\vpax\$variant.vpax" "$ev\vpax\${variant}_columns.csv" $(if ($env:EXPLORE -eq 'true') { '--describe' })
            if ($LASTEXITCODE -ne 0) { throw "vpax summary failed" }
        }
        Tool dax --as $env:AS --db $env:DB --file queries\rowcounts.dax --out "$ev\rowcounts_dax.csv"
        Tool sql --sql $sqlCs --file sql\rowcounts.sql --out "$ev\rowcounts_sql.csv"
        Tool sql --sql $sqlCs --file sql\params.sql --out "$ev\params.csv"
        Get-Content "$ev\rowcounts_dax.csv", "$ev\params.csv"
    }
    'results' {
        $params = Get-Params
        foreach ($ctx in Get-ChildItem queries\contexts -Filter *.dax) {
            $name = $ctx.BaseName
            $dir = "$ev\results\$name"
            New-Item -ItemType Directory -Force $dir | Out-Null
            foreach ($v in $variants.Keys) {
                Tool dax --as $env:AS --db $env:DB --file $ctx.FullName --var "MEASURE=$($variants[$v])" @params --out "$dir\$v.csv"
            }
            Tool sql --sql $sqlCs --file "sql\expected\$name.sql" @params --out "$dir\expected.csv"
        }
    }
    'traces' {
        $q = Join-Path $env:RUNNER_TEMP 'q'
        New-Item -ItemType Directory -Force $q | Out-Null
        foreach ($v in $variants.Keys) {
            Write-Query 'queries\contexts\c0_no_filter.dax' $variants[$v] "$q\$v.dax"
            # Extended Events to a file first (the way that delivered on the hosted runner), a live subscription as a fallback.
            $done = $false
            foreach ($mode in 'xevent', 'subscribe') {
                & $env:TOOL trace --as $env:AS --db $env:DB --file "$q\$v.dax" --out "$ev\trace\$v" --mode $mode --xel-folder "$env:CASEDATA\xe"
                if ($LASTEXITCODE -eq 0) { $done = $true; break }
                "trace of ${v} with mode ${mode}: no valid collection"
            }
            if (-not $done) { throw "invalid collection: no trace mode delivered the events for $v" }
        }
    }
    'benchmark' {
        $dscmd = Get-DaxStudio
        $q = Join-Path $env:RUNNER_TEMP 'q'
        $raw = Join-Path $env:RUNNER_TEMP 'raw-benchmark'
        New-Item -ItemType Directory -Force $q, $raw, "$ev\benchmark" | Out-Null
        foreach ($v in 'original', 'rewritten') { Write-Query 'queries\contexts\c0_no_filter.dax' $variants[$v] "$q\$v.dax" }
        # Same run, same machine; order alternated: original then rewritten, then rewritten then original.
        $plan = @(@('pass1', 'original'), @('pass1', 'rewritten'), @('pass2', 'rewritten'), @('pass2', 'original'))
        foreach ($step in $plan) {
            $name = "$($step[0])_$($step[1])"
            Invoke-Logged "benchmark-$name" { & $dscmd benchmark "$raw\$name.csv" -s $env:AS_SERVER -d $env:DB -f "$q\$($step[1]).dax" --cold 5 --warm 5 --silent }
            # dscmd may prefix the file name it was given: take the CSV it just wrote.
            $written = Get-ChildItem $raw -Filter *.csv | Sort-Object LastWriteTime -Descending | Select-Object -First 1
            if ($written -and $written.Name -ne "$name.csv") { Move-Item $written.FullName "$raw\$name.csv" -Force }
            if (-not (Test-Path "$raw\$name.csv")) {
                "dscmd wrote no file; its output:"
                Show-Log (Join-Path $env:RUNNER_TEMP "benchmark-$name.log") 80
                Get-ChildItem $raw | ForEach-Object { "in raw folder: $($_.Name)" }
                throw "benchmark $name produced no CSV"
            }
            python scripts/strip_benchmark.py "$raw\$name.csv" "$ev\benchmark\$name.csv"
            $code = $LASTEXITCODE
            Remove-Item "$raw\$name.csv" -Force
            if ($code -ne 0) { throw "benchmark ${name}: invalid collection or error ($code)" }
        }
        Remove-Item $raw -Recurse -Force
    }
    'explore' {
        $sqlOut = Join-Path $env:RUNNER_TEMP 'explore.csv'
        Tool sql --sql $sqlCs --file sql\explore.sql --out $sqlOut
        Get-Content $sqlOut
        foreach ($f in Get-ChildItem queries\explore -Filter *.dax) {
            $out = Join-Path $env:RUNNER_TEMP "explore-$($f.BaseName)"
            $ok = $false
            foreach ($mode in 'session', 'xevent', 'subscribe') {
                & $env:TOOL trace --as $env:AS --db $env:DB --file $f.FullName --out $out --mode $mode --xel-folder "$env:CASEDATA\xe"
                if ($LASTEXITCODE -eq 0) { $ok = $true; "mode $mode worked for $($f.BaseName)"; break }
                "mode $mode failed for $($f.BaseName)"
            }
            if (-not $ok) { continue }
            "---- xmSQL of $($f.BaseName)"
            Get-Content "$out\xmsql.txt" | Select-Object -First 60
        }
        foreach ($v in $variants.Keys) {
            if (-not (Test-Path "$ev\trace\$v\xmsql.txt")) { "no trace for $v"; continue }
            "---- xmSQL of $v"
            Get-Content "$ev\trace\$v\xmsql.txt" | Select-Object -First 80
            "---- physical plan of $v (first lines)"
            Get-Content "$ev\trace\$v\plan_physical.txt" | Select-Object -First 25
        }
        Get-Content "$ev\benchmark\pass1_original.csv", "$ev\benchmark\pass1_rewritten.csv" -ErrorAction SilentlyContinue
        Import-Csv "$ev\vpax\before_columns.csv" | Where-Object table -eq 'Sales' | Format-Table -AutoSize | Out-String -Width 250
        Import-Csv "$ev\vpax\after_columns.csv" | Where-Object table -eq 'Sales' | Format-Table -AutoSize | Out-String -Width 250
    }
}
