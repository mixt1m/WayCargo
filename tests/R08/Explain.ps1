# Run immediately after Scale.ps1, while the synthetic pickup window is open.
. "$PSScriptRoot/Environment.ps1"
$source = Get-Content -Raw -Encoding UTF8 src/Modules/Matching/WayCargo.Matching.Adapters/CandidateProjection.cs
$start = $source.IndexOf('WITH remaining AS NOT MATERIALIZED')
if ($start -lt 0) { throw 'Candidate query changed' }
$sql = $source.Substring($start, $source.IndexOf('"""', $start) - $start).Replace('{after}', '')
# First page. This is the deterministic synthetic two-stop route used by the replay.
$values = @{
    line = '''{"type":"MultiLineString","coordinates":[[[101,54],[101.2,54]]]}'''
    start = 'now()'
    end = "now()+interval '5 hours'"
    kg = 1000
    volume = 16
    short = 2000
    middle = 2000
    long = 4000
    min = 'NULL'
    max = 'NULL'
    count = 201
    probe = 804
}
foreach ($key in $values.Keys) { $sql = $sql.Replace("@$key", [string]$values[$key]) }
foreach ($meters in 25000,100000,500000) {
    $query = 'EXPLAIN (ANALYZE, BUFFERS) ' + $sql.Replace('@radius', [string]$meters)
    $query | docker exec -i (Invoke-R08Compose ps -q postgres) psql -U waycargo -d waycargo_scale_r08 -XAt -v ON_ERROR_STOP=1 |
        Set-Content -Encoding UTF8 "$r08/plan-$meters.txt"
    if ($LASTEXITCODE) { throw 'EXPLAIN failed' }
}
