param(
    [Parameter(Mandatory)][string]$PublishDirectory,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [string]$Image = 'mcr.microsoft.com/dotnet/runtime:8.0',
    [string]$Assembly = 'Muonroi.Pdf.Benchmarks.dll',
    [int]$Count = 80
)

$ErrorActionPreference = 'Stop'
$app = (Resolve-Path -LiteralPath $PublishDirectory).Path
New-Item -ItemType Directory -Force -Path $OutputDirectory | Out-Null
$dest = (Resolve-Path -LiteralPath $OutputDirectory).Path
foreach ($rows in 8,160) {
    foreach ($workers in 1,4,8) {
        $id = "$rows-$workers"
        $json = docker run --rm --network none --cpus 4 --memory 1g --memory-swap 1g `
            --mount "type=bind,source=$app,target=/app,readonly" `
            --mount "type=bind,source=$dest,target=/results" `
            -e "PDF_SAMPLE=/results/$id.pdf" $Image dotnet "/app/$Assembly" --print-load $rows $workers $Count
        if ($LASTEXITCODE -ne 0) { throw "Container failed for $id" }
        $result = $json | ConvertFrom-Json
        if ($result.count -ne $Count -or $result.errors -ne 0 -or $result.rows -ne $rows -or $result.workers -ne $workers) {
            throw "Invalid workload report for $id"
        }
        $json | Set-Content -LiteralPath "$dest/$id.json" -Encoding Ascii
        $result | Select-Object rows,workers,count,errors,documentsPerSecond,p95Ms
    }
}
