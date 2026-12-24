param(
    [Parameter(Mandatory)][string]$PublishDirectory,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [string]$Image = 'mcr.microsoft.com/dotnet/runtime:8.0',
    [string]$Assembly = 'Muonroi.Pdf.Benchmarks.dll',
    [ValidateRange(1,10000)][int]$Count = 80,
    [int[]]$Workers = @(1,4,8),
    [ValidateRange(1,100)][int]$Repeat = 1
)

$ErrorActionPreference = 'Stop'
$app = (Resolve-Path -LiteralPath $PublishDirectory).Path
New-Item -ItemType Directory -Force -Path $OutputDirectory | Out-Null
$dest = (Resolve-Path -LiteralPath $OutputDirectory).Path
if (!$Workers.Count -or @($Workers | Where-Object { $_ -lt 1 -or $_ -gt 64 -or $_ -gt $Count }).Count) {
    throw "Workers must be between 1 and the smaller of 64 and Count."
}
foreach ($trial in 1..$Repeat) {
    foreach ($rows in 8,160) {
        foreach ($worker in $Workers) {
            $id = "$rows-$worker"
            if ($Repeat -gt 1) { $id += "-$trial" }
            $json = docker run --rm --network none --cpus 4 --memory 1g --memory-swap 1g `
                --mount "type=bind,source=$app,target=/app,readonly" `
                --mount "type=bind,source=$dest,target=/results" `
                -e "PDF_SAMPLE=/results/$id.pdf" $Image dotnet "/app/$Assembly" --print-load $rows $worker $Count
            if ($LASTEXITCODE -ne 0) { throw "Container failed for $id" }
            $result = $json | ConvertFrom-Json
            if ($result.count -ne $Count -or $result.errors -ne 0 -or $result.rows -ne $rows -or $result.workers -ne $worker) {
                throw "Invalid workload report for $id"
            }
            $json | Set-Content -LiteralPath "$dest/$id.json" -Encoding Ascii
            $result | Select-Object rows,workers,count,errors,documentsPerSecond,medianMs,p95Ms,p99Ms,managedBytesPerRequest,peakWorkingSetBytes
        }
    }
}
