# Dot-source from repository root in a disposable PowerShell process.
$ErrorActionPreference = 'Stop'
$r08 = Join-Path $env:TEMP waycargo-r08
[void][IO.Directory]::CreateDirectory($r08)
$settings = Join-Path $r08 synthetic.env
if (!(Test-Path $settings)) {
    $rng = [Security.Cryptography.RandomNumberGenerator]::Create()
    $bytes = New-Object byte[] 32
    foreach ($name in 'POSTGRES_PASSWORD','MONGO_PASSWORD','REDIS_PASSWORD','RABBITMQ_PASSWORD','S3_ACCESS_KEY','S3_SECRET_KEY','GRAFANA_ADMIN_PASSWORD','JWT_SIGNING_KEY') {
        $rng.GetBytes($bytes)
        $value = [BitConverter]::ToString($bytes).Replace('-', '').Substring(0,48)
        if ($name -eq 'JWT_SIGNING_KEY') { $value = [Convert]::ToBase64String($bytes) }
        Add-Content -Encoding ascii $settings "$name=$value"
    }
    $rng.Dispose()
}
foreach ($line in Get-Content $settings) {
    $name,$value = $line.Split('=',2)
    Set-Item "Env:$name" $value
}
$env:POSTGRES_CONNECTION_STRING = ''
$env:GIGACHAT_ENABLED = 'false'
$env:GIGACHAT_AUTHORIZATION_KEY = ''
$env:GEOAPIFY_API_KEY = 'synthetic-r08'
$env:GEOAPIFY_BUDGET_SCOPE = 'r08'
$env:GEOAPIFY_REQUESTS_PER_SECOND = '3'
$env:GEOAPIFY_DAILY_CREDIT_BUDGET = '1000'
$env:WAYCARGO_API_PORT = '55485'
$env:WAYCARGO_S3_PORT = '55484'
$env:WAYCARGO_GRAFANA_PORT = '55486'
$env:WAYCARGO_FRONTEND_PORT = '55487'
$env:WAYCARGO_MAIL_PORT = '55488'
$env:WAYCARGO_PUBLIC_URL = 'http://localhost:55487'
$env:WAYCARGO_FRONTEND_IMAGE = 'waycargo-r08-frontend:local'
$env:GEOAPIFY_TILES_KEY = ''
$env:S3_PUBLIC_URL = 'http://127.0.0.1:55484'
function Invoke-R08Compose {
    docker compose --env-file $settings -p waycargo-r08 -f compose.yaml -f docker/compose.test.yaml -f tests/R08/compose.yaml @args
    if ($LASTEXITCODE) { throw 'Compose failed' }
}
function Initialize-R08Tests {
    foreach ($hostName in 'waycargo_ab012','waycargo_a03','waycargo_scale_r08') {
        Invoke-R08Compose exec -T rabbitmq rabbitmqctl add_vhost $hostName
        Invoke-R08Compose exec -T rabbitmq rabbitmqctl set_permissions -p $hostName waycargo '.*' '.*' '.*'
    }
    foreach ($db in 'waycargo_tracking_tests','waycargo_scale_r08') {
        Invoke-R08Compose exec -T postgres createdb -U waycargo $db
        Invoke-R08Compose exec -T postgres psql -U waycargo -d $db -v ON_ERROR_STOP=1 -c 'CREATE EXTENSION IF NOT EXISTS postgis'
    }
}
$env:WAYCARGO_TEST_POSTGRES = "Host=127.0.0.1;Port=55480;Database=waycargo;Username=waycargo;Password=$env:POSTGRES_PASSWORD"
$env:WAYCARGO_FLEET_TEST_POSTGRES = $env:WAYCARGO_TRIPS_TEST_POSTGRES = $env:WAYCARGO_MATCHING_TEST_POSTGRES = $env:WAYCARGO_ROUTING_POSTGIS = $env:WAYCARGO_API_TEST_POSTGRES = $env:WAYCARGO_TEST_POSTGRES
$env:WAYCARGO_TRACKING_TEST_POSTGRES = $env:WAYCARGO_TEST_POSTGRES.Replace('Database=waycargo;', 'Database=waycargo_tracking_tests;')
$env:WAYCARGO_API_TEST_REDIS = $env:WAYCARGO_ROUTING_REDIS = "127.0.0.1:55482,password=$env:REDIS_PASSWORD"
$env:WAYCARGO_API_TEST_MONGO = $env:WAYCARGO_TEST_MONGO = "mongodb://waycargo:$env:MONGO_PASSWORD@127.0.0.1:55481/?authSource=admin"
$env:WAYCARGO_TEST_RABBITMQ = "amqp://waycargo:$env:RABBITMQ_PASSWORD@127.0.0.1:55483/"
$env:WAYCARGO_A03_TEST_RABBITMQ = $env:WAYCARGO_TEST_RABBITMQ + 'waycargo_a03'
$env:WAYCARGO_API_TEST_RABBITMQ = $env:WAYCARGO_TEST_RABBITMQ + 'waycargo_ab012'
$env:WAYCARGO_TEST_S3 = "http://$($env:S3_ACCESS_KEY):$env:S3_SECRET_KEY@127.0.0.1:55484"
$env:WAYCARGO_API_TEST_S3 = $env:S3_PUBLIC_URL
$env:WAYCARGO_API_TEST_S3_ACCESS_KEY = $env:S3_ACCESS_KEY
$env:WAYCARGO_API_TEST_S3_SECRET_KEY = $env:S3_SECRET_KEY
$env:WAYCARGO_A03_MONGO_CONTAINER = Invoke-R08Compose ps -q mongo
$env:WAYCARGO_A03_RABBIT_CONTAINER = Invoke-R08Compose ps -q rabbitmq
