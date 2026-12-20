#requires -Version 7.0
param(
    [ValidateSet('Verify','Start','Send','Inspect','Stop')][string]$Action = 'Verify',
    [ValidatePattern('^pay08[a-f0-9]{32}$')][string]$Project,
    [ValidateSet('approved','rejected','invalid')][string]$Kind = 'approved',
    [ValidatePattern('^[a-zA-Z0-9_-]+$')][string]$Tag = 'manual'
)
$ErrorActionPreference = 'Stop'
$context = 'desktop-linux'
$endpoint = docker context inspect $context --format '{{.Endpoints.docker.Host}}'
if ($endpoint -ne 'npipe:////./pipe/dockerDesktopLinuxEngine') { throw 'Local Docker Desktop required.' }
if ($Action -in 'Start','Verify') {
    if ($Project) { throw 'Start and Verify always create their own project.' }
    $Project = 'pay08' + [guid]::NewGuid().ToString('N')
} elseif (!$Project) { throw 'Specify -Project using the ID returned by Start.' }
$compose = @('--context', $context, 'compose', '-p', $Project, '-f', "$PSScriptRoot/compose.yaml")

function Invoke-LabCompose {
    docker @compose @args
    if ($LASTEXITCODE -ne 0) { throw "Compose failed: $args" }
}
function Confirm-Lab {
    $owner = docker --context $context network inspect "$($Project)_default" --format '{{.Internal}} {{index .Labels "fcg.pay08.owner"}} {{index .Labels "com.docker.compose.project"}}'
    if ($LASTEXITCODE -ne 0 -or $owner -ne "true payments-local-lab $Project") {
        throw 'Missing or unsafe PAY-08 network.'
    }
}
function Invoke-Emulator {
    $response = Invoke-LabCompose exec -T moto python /lab/emulator.py @args
    return ($response | ConvertFrom-Json)
}
function Get-LabData {
    $query = @'
SELECT json_build_object(
 'payments',(SELECT count(*) FROM "Payments"),
 'attempts',(SELECT count(*) FROM "PaymentAttempts"),
 'inbox',(SELECT json_agg("EventId") FROM "InboxMessages"),
 'outbox',(SELECT json_agg(json_build_object('id',"EventId",'tries',"Attempts",
 'sent',"PublishedAt",'body',"Payload"::json)) FROM "OutboxMessages"));
'@
    $response = Invoke-LabCompose exec -T db psql -U pay08 -d pay08 -At -c $query
    return ($response | ConvertFrom-Json)
}
function Start-Lab {
    $api = "$PSScriptRoot/../../src/FCG.Payments.Api"
    dotnet publish "$api/FCG.Payments.Api.csproj" -c Debug --no-restore -o "$api/bin/Pay08" -p:UseAppHost=false -m:1
    if ($LASTEXITCODE -ne 0) { throw 'Run dotnet restore FCG.Payments.sln first.' }
    Invoke-LabCompose up -d --wait --wait-timeout 80 db moto
    Confirm-Lab
    Invoke-Emulator provision | ConvertTo-Json
    Invoke-LabCompose up -d api
    $deadline = (Get-Date).AddSeconds(45)
    do {
        Start-Sleep -Milliseconds 500
        $logs = Invoke-LabCompose logs --no-color api
        if ($logs -match 'Application started') { return }
    } until ((Get-Date) -gt $deadline)
    throw 'PaymentsAPI startup timeout.'
}
function Test-LabFlow {
    # A missing local topic forces the real dispatcher to persist a failed attempt.
    Invoke-Emulator interrupt | Out-Null
    $approved = Invoke-Emulator send approved flow
    $deadline = (Get-Date).AddSeconds(35)
    do {
        Start-Sleep -Milliseconds 600
        $pending = (Get-LabData).outbox
        if ($pending -and $pending[0].tries -ge 1 -and !$pending[0].sent) {
            $failure = Invoke-LabCompose logs --no-color api | Select-String 'dispatch failed'
            if ($failure) { break }
        }
        if ((Get-Date) -gt $deadline) { throw 'No failed Outbox publication observed.' }
    } while ($true)
    Invoke-LabCompose stop api
    $pending = (Get-LabData).outbox[0]
    if ($pending.sent -or $pending.tries -lt 1) { throw 'Expected an unpublished event.' }
    Write-Host "Pending EventId=$($pending.id) Attempts=$($pending.tries) PublishedAt=null"
    Invoke-Emulator restore | Out-Null
    Invoke-LabCompose start api
    $duplicate = Invoke-Emulator send approved flow
    $rejected = Invoke-Emulator send rejected flow
    $invalid = Invoke-Emulator send invalid flow
    $result = Invoke-Emulator verify
    $data = Get-LabData
    $logs = Invoke-LabCompose logs --no-color api
    $invalidDeliveries = @($logs | Where-Object { $_ -match 'Invalid SQS OrderPlacedEvent retained' -and $_.Contains($invalid.eventId) })
    if ($invalidDeliveries.Count -ne 5 -or $result.invalid.eventId -ne $invalid.eventId -or
        $result.invalid.correlationId -ne $invalid.correlationId) { throw "DLQ mismatch, invalid receives=$($invalidDeliveries.Count)" }
    if ($data.payments -ne 2 -or $data.attempts -ne 2 -or $data.inbox.Count -ne 2 -or $data.outbox.Count -ne 2 -or
        $duplicate.eventId -ne $approved.eventId -or !($logs -match 'Outcome=DuplicateEvent')) { throw 'Duplicate handling mismatch.' }
    foreach ($event in @($approved, $rejected)) {
        $message = @($result.results | Where-Object orderId -eq $event.orderId)
        $row = @($data.outbox | Where-Object { $_.body.orderId -eq $event.orderId })
        $expected = if ($event.price -le 100) { 'Approved' } else { 'Rejected' }
        if ($message.Count -ne 1 -or $row.Count -ne 1 -or !$row[0].sent -or
            $data.inbox -notcontains $event.eventId -or $message[0].eventId -ne $row[0].id -or
            $message[0].correlationId -ne $event.correlationId -or $message[0].status -cne $expected -or
            [decimal]$message[0].amount -ne [decimal]$event.price -or $message[0].currency -ne $event.currency -or
            $message[0].userId -ne $event.userId -or $message[0].gameId -ne $event.gameId -or
            $message[0].version -ne 1 -or $message[0].paymentId -ne $row[0].body.paymentId) { throw "Contract mismatch: $expected" }
        if ($expected -eq 'Approved' -and ($row[0].id -ne $pending.id -or $row[0].tries -le $pending.tries)) {
            throw 'Outbox retry mismatch.'
        }
        Write-Host "$expected Input=$($event.eventId) Output=$($row[0].id) Correlation=$($event.correlationId) Attempts=$($row[0].tries) PublishedAt=$($row[0].sent)"
    }
    return "PASS raw camelCase, 2 payments, 2 attempts, 2 Inbox, 2 Outbox, duplicate recovered, DLQ=$($invalid.eventId) after 5 receives"
}
if ($Action -in 'Start','Verify') {
    Write-Host "Project=$Project"
    $keep = $false
    try {
        Start-Lab
        if ($Action -eq 'Start') { Write-Host "Ready: $Project" }
        if ($Action -eq 'Verify') { $summary = Test-LabFlow } else { $keep = $true }
    } catch {
        Invoke-LabCompose logs --tail 18 api
        throw
    } finally {
        if (!$keep) { Invoke-LabCompose down --volumes }
    }
    if ($Action -eq 'Verify') { Write-Host $summary }
} else {
    Confirm-Lab
    switch ($Action) {
        Send { Invoke-Emulator send $Kind $Tag | ConvertTo-Json }
        Inspect {
            Invoke-Emulator inspect | ConvertTo-Json -Depth 8
            Get-LabData | ConvertTo-Json -Depth 8
        }
        Stop { Invoke-LabCompose down --volumes }
    }
}
