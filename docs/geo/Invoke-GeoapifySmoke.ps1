#Requires -Version 5.1
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidateSet('Autocomplete', 'Geocode', 'Reverse', 'Route2', 'Route4', 'Matrix', 'Matrix2', 'Tile', 'Border')]
    [string]$Case,

    [ValidateSet('truck', 'light_truck', 'medium_truck', 'heavy_truck', 'long_truck', 'truck_dangerous_goods')]
    [string]$TruckMode = 'truck',

    [switch]$Live,
    [switch]$Capture
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$hostName = 'api.geoapify.com'
$method = 'GET'
$body = $null
$moscow = '55.750541,37.617478'
$vladimir = '56.128889,40.40752'
$cheboksary = '56.139959,47.248099'
$kazan = '55.794648,49.111502'

switch ($Case) {
    'Autocomplete' {
        $path = '/v1/geocode/autocomplete'
        $query = [ordered]@{ text = 'Казань, Баум'; lang = 'ru'; limit = '5'; filter = 'countrycode:ru'; format = 'json' }
    }
    'Geocode' {
        $path = '/v1/geocode/search'
        $query = [ordered]@{ text = 'Казань, Баумана, 1'; lang = 'ru'; filter = 'countrycode:ru'; format = 'json' }
    }
    'Reverse' {
        $path = '/v1/geocode/reverse'
        $query = [ordered]@{ lat = '55.7954364'; lon = '49.1075254'; lang = 'ru'; format = 'json' }
    }
    { $_ -in 'Route2', 'Route4', 'Border' } {
        $path = '/v1/routing'
        $waypoints = switch ($Case) {
            'Route2' { "$moscow|$kazan" }
            'Route4' { "$moscow|$vladimir|$cheboksary|$kazan" }
            'Border' { "$moscow|43.115542,131.885494" }
        }
        $query = [ordered]@{
            waypoints = $waypoints
            mode = $TruckMode
            units = 'metric'
            lang = 'ru'
            type = 'balanced'
            traffic = 'free_flow'
            intermediate_waypoint_mode = 'stopover'
            optimize_stops = 'false'
            format = 'geojson'
        }
        if ($Case -eq 'Border') {
            $query.details = 'admin_areas'
        }
    }
    { $_ -in 'Matrix', 'Matrix2' } {
        $path = '/v1/routematrix'
        $method = 'POST'
        $query = [ordered]@{}
        $points = @(
            @{ location = @(37.617478, 55.750541) }
            @{ location = @(40.40752, 56.128889) }
            @{ location = @(47.248099, 56.139959) }
            @{ location = @(49.111502, 55.794648) }
        )
        if ($Case -eq 'Matrix2') {
            $points = $points[0..1]
        }
        $body = [ordered]@{
            mode = $TruckMode
            units = 'metric'
            traffic = 'free_flow'
            type = 'balanced'
            sources = $points
            targets = $points
        } | ConvertTo-Json -Depth 6 -Compress
    }
    'Tile' {
        $hostName = 'maps.geoapify.com'
        # Slippy Map XYZ tile containing the Kazan routing waypoint at zoom 14.
        $path = '/v1/tile/osm-bright/14/10427/5118.png'
        $query = [ordered]@{}
    }
}

$queryString = ($query.GetEnumerator() | ForEach-Object {
    "$($_.Key)=$([Uri]::EscapeDataString($_.Value))"
}) -join '&'
$uri = "https://$hostName$path"
if ($queryString) {
    $uri += "?$queryString"
}

if (-not $Live) {
    if ($Capture) {
        throw 'Capturing a response requires -Live.'
    }
    Write-Output "$method $uri"
    if ($body) {
        Write-Output $body
    }
    return
}

if ($Case -eq 'Tile' -and $Capture) {
    throw 'Tile smoke records response metadata only. Omit -Capture.'
}
$keyVariable = if ($Case -eq 'Tile') { 'GEOAPIFY_TILE_API_KEY' } else { 'Geoapify__ApiKey' }
$key = [Environment]::GetEnvironmentVariable($keyVariable)
if ([string]::IsNullOrWhiteSpace($key)) {
    throw "Set $keyVariable in the current process before using -Live."
}

$separator = if ($queryString) { '&' } else { '?' }
$request = @{
    Uri = "${uri}${separator}apiKey=$([Uri]::EscapeDataString($key))"
    Method = $method
    MaximumRedirection = 0
    TimeoutSec = 20
    UseBasicParsing = $true
    Verbose = $false
    Debug = $false
    ErrorAction = 'Stop'
}
if ($body) {
    $request.Body = $body
    $request.ContentType = 'application/json'
}

$requestedAt = [DateTimeOffset]::UtcNow.ToString('o')
try {
    $response = Invoke-WebRequest @request
} catch {
    # The original web exception can contain the URL with the credential.
    $httpResponse = $_.Exception.PSObject.Properties['Response']
    if ($null -ne $httpResponse -and $null -ne $httpResponse.Value) {
        $status = [int]$httpResponse.Value.StatusCode
        throw "Geoapify $Case returned HTTP $status."
    }
    throw "Geoapify $Case request failed before a usable response was available."
}

$contentType = [string]($response.Headers['Content-Type'] -join ',')
$bytes = $response.RawContentStream.ToArray()
if ($response.StatusCode -ne 200) {
    throw "Geoapify $Case returned HTTP $($response.StatusCode)."
}
if ($Case -eq 'Tile') {
    $pngSignature = '89504E470D0A1A0A'
    if ($contentType -notmatch '^image/png\b' -or $bytes.Length -lt 8 -or
        ([BitConverter]::ToString($bytes, 0, 8) -replace '-', '') -ne $pngSignature) {
        throw 'Expected an image/png response with a PNG signature.'
    }
} else {
    try {
        $null = [Text.Encoding]::UTF8.GetString($bytes).TrimStart([char]0xFEFF) | ConvertFrom-Json
    } catch {
        throw "Geoapify $Case returned invalid JSON."
    }
}

$capturePath = $null
if ($Capture) {
    $capturePath = Join-Path ([IO.Path]::GetTempPath()) "waycargo-geoapify-$Case-$([Guid]::NewGuid().ToString('N')).json"
    [IO.File]::WriteAllBytes($capturePath, $bytes)
}

[pscustomobject]@{
    Case = $Case
    RequestedAtUtc = $requestedAt
    Status = $response.StatusCode
    ContentType = $contentType
    Bytes = $bytes.Length
    CapturePath = $capturePath
}
