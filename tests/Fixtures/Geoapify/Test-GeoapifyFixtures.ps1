#Requires -Version 5.1
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Read-Fixture($Name) {
    $path = Join-Path (Join-Path $PSScriptRoot 'Synthetic') "$Name.json"
    Get-Content -LiteralPath $path -Raw -Encoding UTF8 | ConvertFrom-Json
}

function Assert-Scenario([bool]$Condition, [string]$Message) {
    if (-not $Condition) {
        throw $Message
    }
}

function Assert-Route($Route, [int]$StopCount) {
    Assert-Scenario ($Route.type -eq 'FeatureCollection' -and $Route.features.Count -eq 1) 'Expected one route feature.'
    $feature = $Route.features[0]
    $legCount = $StopCount - 1
    Assert-Scenario ($feature.geometry.type -eq 'MultiLineString') 'Expected MultiLineString.'
    Assert-Scenario ($feature.geometry.coordinates.Count -eq $legCount) 'Expected one line per stopover leg.'
    Assert-Scenario ($feature.properties.legs.Count -eq $legCount) 'Unexpected number of legs.'
    Assert-Scenario ($feature.properties.distance_units -eq 'meters' -and $feature.properties.mode -eq 'truck') 'Unexpected route units or mode.'
    foreach ($line in $feature.geometry.coordinates) {
        Assert-Scenario ($line.Count -ge 2) 'Expected at least two positions per line.'
        foreach ($position in $line) {
            # These synthetic longitudes exceed 90 so a swapped pair cannot pass.
            Assert-Scenario (
                $position.Count -eq 2 -and $position[0] -gt 90 -and $position[0] -le 180 -and
                $position[1] -ge -90 -and $position[1] -le 90
            ) 'Unexpected [longitude, latitude] position.'
        }
    }
}

function Read-MatrixCells($Matrix) {
    $cells = @{}
    foreach ($row in $Matrix.sources_to_targets) {
        foreach ($cell in $row) {
            $key = "$($cell.source_index):$($cell.target_index)"
            Assert-Scenario (
                $cell.source_index -in 0, 1 -and $cell.target_index -in 0, 1 -and -not $cells.ContainsKey($key)
            ) "Unexpected or duplicate cell ${key}."
            $cells.Add($key, $cell)
        }
    }

    return $cells
}

$autocomplete = (Read-Fixture 'autocomplete-poi').results[0]
Assert-Scenario ($autocomplete.result_type -eq 'amenity' -and $autocomplete.name) 'Expected an autocomplete POI.'
Write-Output 'PASS autocomplete POI'

$forward = (Read-Fixture 'geocode').results[0]
Assert-Scenario ($forward.result_type -eq 'building' -and $forward.lon -eq 101 -and $forward.lat -eq 54) 'Unexpected forward result.'
Assert-Scenario ($forward.rank.confidence -eq 1 -and $forward.rank.match_type -eq 'full_match' -and $forward.timezone.name) 'Expected rank and time zone.'
Write-Output 'PASS geocode rank and coordinates'

$reverse = (Read-Fixture 'reverse-inconsistent-region').results[0]
Assert-Scenario ($reverse.lat -eq $forward.lat -and $reverse.lon -eq $forward.lon -and $reverse.formatted -eq $forward.formatted) 'Expected identical point and address.'
Assert-Scenario ($reverse.county -ne $forward.county -and $reverse.state_code -ne $forward.state_code -and $reverse.place_id -ne $forward.place_id) 'Expected inconsistent administrative data and provider IDs.'
Write-Output 'PASS reverse administrative discrepancy'

$route2 = Read-Fixture 'routing-2-stops'
Assert-Route $route2 2
Assert-Scenario ($route2.features[0].properties.toll -eq $true -and $route2.features[0].properties.time -eq 1120.25) 'Expected toll and fractional seconds.'
Write-Output 'PASS routing with two stops'

$route4 = Read-Fixture 'routing-4-stops'
Assert-Route $route4 4
$routeProperties = $route4.features[0].properties
$legSum = ($routeProperties.legs | Measure-Object -Property distance -Sum).Sum
Assert-Scenario ($routeProperties.distance - $legSum -eq 1 -and $null -eq $routeProperties.PSObject.Properties['toll']) 'Expected a one-meter difference and unknown toll.'
$expectedLegEnds = @(@(101.1, 54.0), @(101.1, 54.1), @(101.2, 54.1))
for ($index = 0; $index -lt $expectedLegEnds.Count; $index++) {
    $actual = $route4.features[0].geometry.coordinates[$index][-1]
    $expected = $expectedLegEnds[$index]
    Assert-Scenario ($actual[0] -eq $expected[0] -and $actual[1] -eq $expected[1]) 'Unexpected stopover order.'
}
Write-Output 'PASS routing with four stops'

$matrix = Read-Fixture 'matrix-asymmetric'
Assert-Scenario ($matrix.sources.Count -eq 2 -and $matrix.targets.Count -eq 2) 'Expected a 2 by 2 matrix.'
Assert-Scenario ($matrix.sources[0].original_location[0] -eq 101 -and $matrix.targets[1].location[1] -eq 54) 'Unexpected matrix coordinate order.'
$cells = Read-MatrixCells $matrix
Assert-Scenario ($cells.Count -eq 4 -and $cells['0:1'].distance -eq 14100 -and $cells['1:0'].distance -eq 15200) 'Expected all four directed cells and unequal distances.'
Assert-Scenario ($cells['0:0'].distance -eq 0 -and $cells['1:1'].time -eq 0) 'Expected zero on the diagonal.'
Write-Output 'PASS directed asymmetric matrix'

$cells = Read-MatrixCells (Read-Fixture 'matrix-missing-cell')
Assert-Scenario (-not $cells.ContainsKey('0:1') -and $cells.ContainsKey('1:0')) 'Expected a missing cell only in one direction.'
Assert-Scenario ($null -eq $cells['1:0'].distance -and $null -eq $cells['1:0'].time) 'Expected null metrics for the opposite direction.'
Write-Output 'PASS missing cell and null metrics'

$errorResponse = Read-Fixture 'http-429'
Assert-Scenario ($errorResponse.status -eq 429 -and $errorResponse.headers.'Retry-After' -eq '2' -and $errorResponse.body.statusCode -eq 429) 'Expected HTTP 429 replay with Retry-After.'
Write-Output 'PASS HTTP 429 replay metadata'

$pointCount = 12000
$line = for ($index = 0; $index -lt $pointCount; $index++) {
    $longitude = [Math]::Round(101.0 + (0.2 * $index / ($pointCount - 1)), 7)
    ,@($longitude, 54.0)
}
$route2.features[0].geometry.coordinates = ,$line
$largeRoute = $route2 | ConvertTo-Json -Depth 12 -Compress | ConvertFrom-Json
Assert-Route $largeRoute 2
$largeLine = $largeRoute.features[0].geometry.coordinates[0]
Assert-Scenario ($largeLine.Count -eq $pointCount -and $largeLine[0][0] -eq 101 -and $largeLine[-1][0] -eq 101.2) 'Large geometry lost positions or endpoints.'
Write-Output 'PASS large geometry with 12000 positions'

$smokePath = Join-Path $PSScriptRoot '../../../docs/geo/Invoke-GeoapifySmoke.ps1'
$matrixRequest = & $smokePath -Case Matrix2
Assert-Scenario ($matrixRequest.Count -eq 2 -and $matrixRequest[0] -eq 'POST https://api.geoapify.com/v1/routematrix') 'Expected a dry Matrix POST without a key.'
$matrixBody = $matrixRequest[1] | ConvertFrom-Json
Assert-Scenario ($matrixBody.sources.Count -eq 2 -and $matrixBody.targets.Count -eq 2) 'Expected a 2 by 2 request.'
$matrixLocations = @(@(37.617478, 55.750541), @(40.40752, 56.128889))
for ($index = 0; $index -lt $matrixLocations.Count; $index++) {
    $expected = $matrixLocations[$index]
    foreach ($location in @($matrixBody.sources[$index].location, $matrixBody.targets[$index].location)) {
        Assert-Scenario ($location[0] -eq $expected[0] -and $location[1] -eq $expected[1]) 'Unexpected Matrix request order or coordinate order.'
    }
}
Write-Output 'PASS compact matrix dry request'

$tileRequest = & $smokePath -Case Tile
Assert-Scenario ($tileRequest -eq 'GET https://maps.geoapify.com/v1/tile/osm-bright/14/10427/5118.png') 'Expected the Kazan XYZ tile dry request.'
Write-Output 'PASS Kazan tile dry request'
