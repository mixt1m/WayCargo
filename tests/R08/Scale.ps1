# Requires a fresh waycargo_scale_r08 database and vhost, see docs/acceptance/scale-test.md.
. "$PSScriptRoot/Environment.ps1"
$env:WAYCARGO_API_TEST_POSTGRES = $env:WAYCARGO_TEST_POSTGRES.Replace('Database=waycargo;', 'Database=waycargo_scale_r08;')
$env:WAYCARGO_API_TEST_RABBITMQ = $env:WAYCARGO_TEST_RABBITMQ + 'waycargo_scale_r08'
$env:WAYCARGO_R08_SCALE = '1'
$results = Join-Path $r08 (Get-Date -Format 'yyyyMMdd-HHmmss')
$env:WAYCARGO_R08_RESULTS = (New-Item -ItemType Directory $results).FullName
Write-Output $results
$ids = Invoke-R08Compose ps -q postgres redis mongo rabbitmq s3
if ($ids.Count -ne 5) { throw 'Expected five R08 storage and broker containers' }
$stats = Start-Job -ArgumentList $results,($ids -join ',') -ScriptBlock {
    param($directory, $containers)
    $ids = $containers.Split(',')
    docker stats --format '{{json .}}' @ids | ForEach-Object {
        # Streaming docker stats also emits ANSI terminal controls on Windows.
        if ($_ -notmatch '(\{.*\})') { return }
        $json = $Matches[1] | ConvertFrom-Json
        [pscustomobject]@{
            utc = [DateTime]::UtcNow.ToString('o')
            service = $json.Name
            cpu = $json.CPUPerc
            memory = $json.MemUsage
            block = $json.BlockIO
        } | Export-Csv -NoTypeInformation -Append -Path "$directory/stats.csv"
    }
}
try {
    dotnet test tests/WayCargo.Platform.Tests -c Release --no-build --filter 'FullyQualifiedName~MixedScale' --logger trx --results-directory $results
    if ($LASTEXITCODE) { throw 'MixedScale failed' }
} finally {
    Stop-Job $stats
    Receive-Job $stats
    Remove-Job $stats
}
