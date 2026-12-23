# Run after dotnet build FCG.Payments.sln. Uses only the local Docker Desktop engine.
$ErrorActionPreference = 'Stop'
$docker = @('--context', 'desktop-linux')
$endpoint = docker context inspect desktop-linux --format '{{.Endpoints.docker.Host}}'
if ($endpoint -ne 'npipe:////./pipe/dockerDesktopLinuxEngine') { throw 'Local Docker Desktop is required.' }
$oldPassword = $env:POSTGRES_PASSWORD
$oldPort = $env:FCG_PAY06_PORT
$container = $null
try {
    $env:POSTGRES_PASSWORD = [guid]::NewGuid().ToString('N')
    $container = docker @docker run --rm -d --tmpfs /var/lib/postgresql/data -p 127.0.0.1::5432 -e POSTGRES_PASSWORD -e POSTGRES_USER=pay06 -e POSTGRES_DB=pay06 postgres:16-alpine
    if ($LASTEXITCODE -ne 0 -or $container -notmatch '^[a-f0-9]{64}$') { throw 'PostgreSQL startup failed.' }
    $address = docker @docker port $container 5432/tcp
    if ($address -notmatch '^127\.0\.0\.1:(\d+)$') { throw 'Expected a loopback-only port.' }
    $env:FCG_PAY06_PORT = $Matches[1]
    $deadline = (Get-Date).AddSeconds(60)
    do {
        Start-Sleep -Milliseconds 500
        docker @docker exec $container pg_isready -h 127.0.0.1 -U pay06 -d pay06 -q
        if ((Get-Date) -gt $deadline) { throw 'PostgreSQL readiness timeout.' }
    } until ($LASTEXITCODE -eq 0)
    docker @docker exec $container psql -U pay06 -d pay06 -Atc 'select version()'
    if ($LASTEXITCODE -ne 0) { throw 'PostgreSQL query failed.' }
    $results = Join-Path "$PSScriptRoot/TestResults" ([guid]::NewGuid().ToString('N'))
    dotnet test "$PSScriptRoot/../../FCG.Payments.sln" --no-build -m:1 --logger 'console;verbosity=detailed' --logger trx --results-directory $results
    if ($LASTEXITCODE -ne 0) { throw 'Payments tests failed.' }

    # A successful VSTest exit alone does not detect skipped or undiscovered cases.
    $cases = @(foreach ($file in Get-ChildItem -LiteralPath $results -Filter '*.trx') {
        $report = [xml](Get-Content -LiteralPath $file.FullName -Raw)
        $report.TestRun.Results.UnitTestResult
    })
    $incomplete = @($cases | Where-Object { $_.outcome -ne 'Passed' })
    if ($incomplete.Count) { throw "Tests not passed: $($incomplete.testName -join ', ')" }
    if (!($cases.testName -like 'FCG.Payments.UnitTests.*')) { throw 'Missing unit tests.' }
    $postgres = @($cases.testName -like 'FCG.Payments.IntegrationTests.PostgresIdempotencyTests.*' | Sort-Object -Unique)
    $expected = @(Select-String -LiteralPath "$PSScriptRoot/PostgresIdempotencyTests.cs" -Pattern '^\s*\[PostgresFact\]')
    if (!$expected.Count -or $postgres.Count -ne $expected.Count) {
        throw "PostgreSQL coverage mismatch: passed $($postgres.Count), expected $($expected.Count)."
    }
    Write-Host "Passed $($cases.Count) tests including $($postgres.Count) PostgreSQL. TRX: $results"
}
finally {
    $env:POSTGRES_PASSWORD = $oldPassword
    $env:FCG_PAY06_PORT = $oldPort
    if ($container -match '^[a-f0-9]{64}$') {
        docker @docker stop --time 5 $container
        if ($LASTEXITCODE -ne 0) { throw "Failed to stop PAY-06 container $container" }
    }
}
