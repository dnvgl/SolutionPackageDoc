#requires -Version 7.4
<#
.SYNOPSIS
    Smoke test for sample 11. Exits non-zero on failure.

.DESCRIPTION
    Two users change the same order at the same time. User A adds lines and issues the invoice,
    while user B sets the shipping address and adds a delivery note. Each change is its own unit
    of work and Cosmos transaction. Two dispatcher nodes then deliver the events over HTTP.

    The assertion that matters: for every order, the consumer receives all eight events in
    commit order (OutboxSequence.ForKey), with no gaps, no interleaved transactions and no change
    after shipment. Duplicates are allowed (at-least-once) and reported.

    It does NOT start the Cosmos emulator. It probes for it and fails fast with a clear message.

.PARAMETER CosmosEndpoint
    The Cosmos account. Defaults to OUTBOX_SAMPLES_COSMOS, then to the local emulator.
#>
[CmdletBinding()]
param(
    [string] $CosmosEndpoint = ($env:OUTBOX_SAMPLES_COSMOS ?? 'https://localhost:8081/'),
    [int]    $ProducerPort = 5011,
    [int]    $ConsumerPort = 5012,
    [int]    $OrderCount = 10
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSCommandPath
$producerProject = Join-Path $root 'Producer'
$consumerProject = Join-Path $root 'Consumer'
$dispatcherProject = Join-Path $root 'Dispatcher'
$producer = "http://localhost:$ProducerPort"
$consumer = "http://localhost:$ConsumerPort"
$processes = @()
$logDirectory = Join-Path ([System.IO.Path]::GetTempPath()) "outbox-sample11-$PID"
$nodes = @('node-a', 'node-b')
$eventsPerOrder = 8
$transactionsPerOrder = 6

# The request bodies of the concurrent tracks. The EF round-trip assertions compare against them.
$linesBody = @{ lines = @(@{ sku = 'A-1'; qty = 2 }, @{ sku = 'B-2'; qty = 1 }) }
$invoiceBody = @{ amount = 120.50 }
$addressBody = @{ street = '1 Main St'; city = 'Oslo'; postalCode = '0150'; country = 'NO' }
$noteBody = @{ text = 'Leave at the reception' }

function Stop-Everything {
    foreach ($process in $processes) {
        if ($process -and -not $process.HasExited) {
            # `dotnet run` hosts the app in a child process: kill the whole tree so nothing keeps the port.
            try { $process.Kill($true) } catch { Write-Warning "Could not stop PID $($process.Id): $($_.Exception.Message)" }
            $process.WaitForExit(5000) | Out-Null
        }
    }
}

# A dispatcher left over from an earlier run would compete for the outbox and skew the per-node counts.
function Assert-NoSampleProcesses {
    $markers = @($producerProject, $consumerProject, $dispatcherProject,
        'Outbox.Samples.OrderedCosmosEf.Producer', 'Outbox.Samples.OrderedCosmosEf.Consumer', 'Outbox.Samples.OrderedCosmosEf.Dispatcher')
    $leftovers = @(Get-CimInstance Win32_Process | Where-Object {
        $commandLine = $_.CommandLine
        # Only dotnet hosts and the sample apps: a shell or IDE may mention a project path too.
        ($_.Name -eq 'dotnet.exe' -or $_.Name -like 'Outbox.Samples.OrderedCosmosEf.*') -and
            $_.ProcessId -ne $PID -and $commandLine -and
            @($markers | Where-Object { $commandLine.IndexOf($_, [System.StringComparison]::OrdinalIgnoreCase) -ge 0 }).Count -gt 0
    })
    if ($leftovers) {
        $list = ($leftovers | ForEach-Object { "PID $($_.ProcessId) ($($_.Name))" }) -join ', '
        throw "Processes of this sample are already running: $list. Stop them (for example Stop-Process -Id <PID>) and re-run."
    }
}

function Wait-ForHttp([string] $Url, [System.Diagnostics.Process] $Process, [string] $ErrorLog, [int] $TimeoutSeconds = 120) {
    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    while ((Get-Date) -lt $deadline) {
        if ($Process -and $Process.HasExited) {
            throw "The process serving $Url exited with code $($Process.ExitCode) before it was ready. See $ErrorLog."
        }
        try {
            Invoke-RestMethod -Uri $Url -TimeoutSec 2 -NoProxy | Out-Null
            return
        } catch {
            Start-Sleep -Milliseconds 500
        }
    }
    throw "Timed out waiting for $Url"
}

function Assert-PortFree([int] $Port, [string] $Role) {
    $listener = Get-NetTCPConnection -LocalPort $Port -State Listen -ErrorAction SilentlyContinue |
        Select-Object -First 1
    if ($listener) {
        $owner = (Get-Process -Id $listener.OwningProcess -ErrorAction SilentlyContinue).ProcessName
        throw "Port $Port ($Role) is already in use by process '$owner' (PID $($listener.OwningProcess)). Stop it, or pass a different port - see the parameters at the top of this script."
    }
}

# The library logs event 3101 "Outbox dispatcher {InstanceId} started ..." when the node's polling loop begins.
function Wait-ForDispatcherStart([string] $Node, [System.Diagnostics.Process] $Process, [string] $Log, [string] $ErrorLog, [int] $TimeoutSeconds = 60) {
    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    $pattern = "Outbox dispatcher $([regex]::Escape($Node)) started"
    while ((Get-Date) -lt $deadline) {
        if ($Process.HasExited) {
            throw "Dispatcher $Node exited with code $($Process.ExitCode) before it started. See $ErrorLog."
        }
        if ((Test-Path $Log) -and (Select-String -Path $Log -Pattern $pattern -Quiet)) { return }
        Start-Sleep -Milliseconds 500
    }
    throw "Timed out after $TimeoutSeconds seconds waiting for dispatcher $Node to start. See $Log and $ErrorLog."
}

# Polls until $Condition returns true, then returns the last value produced by $Produce.
function Wait-For([scriptblock] $Produce, [scriptblock] $Condition, [int] $TimeoutSeconds, [string] $Description) {
    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    do {
        $value = & $Produce
        if (& $Condition $value) { return $value }
        Start-Sleep -Seconds 1
    } while ((Get-Date) -lt $deadline)

    throw "Timed out after $TimeoutSeconds seconds waiting for $Description."
}

# The emulator answers the data plane with 401 when unauthenticated, which is itself proof that
# it is up. Treat any HTTP response as reachable; only a transport failure means "not running".
function Test-CosmosEmulator([string] $Endpoint) {
    try {
        Invoke-WebRequest -Uri $Endpoint -SkipCertificateCheck -NoProxy -TimeoutSec 5 | Out-Null
        return $true
    } catch {
        return $null -ne $_.Exception.Response
    }
}

# One Producer call. Returns the response body; throws on a non-2xx status, with the method, path, user and body.
function Invoke-Producer([string] $Method, [string] $Path, [string] $User, $Body) {
    $arguments = @{
        Method = $Method; Uri = "$producer$Path"; NoProxy = $true; SkipHttpErrorCheck = $true
        Headers = @{ 'X-User' = $User }; StatusCodeVariable = 'status'
    }
    if ($null -ne $Body) { $arguments.ContentType = 'application/json'; $arguments.Body = ($Body | ConvertTo-Json -Depth 5) }
    $response = Invoke-RestMethod @arguments
    if ($status -lt 200 -or $status -gt 299) { throw "$Method $Path as $User returned $status`: $($response | ConvertTo-Json -Compress)" }
    return $response
}

try {
    Assert-NoSampleProcesses
    Assert-PortFree $ProducerPort 'producer'
    Assert-PortFree $ConsumerPort 'consumer'

    # A dependency this script does NOT own: probe, never start or stop.
    Write-Host 'Checking the Cosmos emulator...' -ForegroundColor Cyan
    if (-not (Test-CosmosEmulator $CosmosEndpoint)) {
        throw @"
Cannot reach a Cosmos account at '$CosmosEndpoint'.

Start the Azure Cosmos DB Emulator in an ELEVATED PowerShell window - it requires administrator
rights and takes a minute or two to become ready:

    & 'C:\Program Files\Azure Cosmos DB Emulator\Microsoft.Azure.Cosmos.Emulator.exe' /NoExplorer /PartitionCount=10

/DisableRateLimiting is optional: this script provisions the container with 10000 RU/s.

Then re-run this script.
"@
    }

    # Build once, up front: two `dotnet run` invocations of the Dispatcher would race on its output.
    Write-Host 'Building...' -ForegroundColor Cyan
    foreach ($project in @($producerProject, $consumerProject, $dispatcherProject)) {
        dotnet build $project --nologo -v quiet | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "Failed to build $project." }
    }

    New-Item -ItemType Directory -Force -Path $logDirectory | Out-Null
    $cosmosEnvironment = @{ Cosmos__Endpoint = $CosmosEndpoint }

    Write-Host 'Starting consumer...' -ForegroundColor Cyan
    $consumerProcess = Start-Process dotnet -PassThru `
        -RedirectStandardOutput (Join-Path $logDirectory 'consumer.log') `
        -RedirectStandardError (Join-Path $logDirectory 'consumer.err.log') `
        -ArgumentList @('run', '--no-build', '--no-launch-profile', '--project', $consumerProject, '--urls', $consumer)
    $processes += $consumerProcess
    Wait-ForHttp "$consumer/health" $consumerProcess (Join-Path $logDirectory 'consumer.err.log')
    Invoke-RestMethod -Method Delete -NoProxy -Uri "$consumer/results" | Out-Null

    # ResetDatabase deletes database sales11 before the provisioner recreates it: a clean run.
    # 10000 RU/s: two dispatcher nodes polling plus 20 concurrent writers exceed the default 400 when
    # the emulator enforces rate limits.
    Write-Host 'Starting producer (resetting the database)...' -ForegroundColor Cyan
    $producerProcess = Start-Process dotnet -PassThru `
        -RedirectStandardOutput (Join-Path $logDirectory 'producer.log') `
        -RedirectStandardError (Join-Path $logDirectory 'producer.err.log') `
        -ArgumentList @('run', '--no-build', '--no-launch-profile', '--project', $producerProject, '--urls', $producer) `
        -Environment ($cosmosEnvironment + @{ Cosmos__ResetDatabase = 'true'; Cosmos__ProvisionedThroughput = '10000' })
    $processes += $producerProcess
    Wait-ForHttp "$producer/health" $producerProcess (Join-Path $logDirectory 'producer.err.log')

    # --no-launch-profile matters: otherwise the first profile's InstanceId (node-a) overrides ours.
    $nodeLogs = @{}
    $nodeProcesses = @{}
    foreach ($node in $nodes) {
        Write-Host "Starting dispatcher $node..." -ForegroundColor Cyan
        $nodeLogs[$node] = Join-Path $logDirectory "$node.log"
        $nodeProcesses[$node] = Start-Process dotnet -PassThru `
            -RedirectStandardOutput $nodeLogs[$node] `
            -RedirectStandardError (Join-Path $logDirectory "$node.err.log") `
            -ArgumentList @('run', '--no-build', '--no-launch-profile', '--project', $dispatcherProject) `
            -Environment ($cosmosEnvironment + @{
                Outbox__Dispatcher__InstanceId = $node
                Outbox__ConsumerEndpoint = "$consumer/events"
            })
        $processes += $nodeProcesses[$node]
    }

    # Both nodes must be polling before the first order: a late node would leave the work to the other.
    foreach ($node in $nodes) {
        Wait-ForDispatcherStart $node $nodeProcesses[$node] $nodeLogs[$node] (Join-Path $logDirectory "$node.err.log")
    }

    # -------------------------------------------------------------------------------------------
    # The scenario: user A places each order; then A's track and B's track run concurrently.
    # -------------------------------------------------------------------------------------------
    Write-Host ''
    Write-Host "Placing $OrderCount orders as alice..." -ForegroundColor Cyan
    $orderIds = 1..$OrderCount | ForEach-Object {
        (Invoke-Producer Post '/orders' 'alice' @{ customer = "customer-$_" }).orderId
    }

    Write-Host 'Running alice (lines, invoice) and bob (address, note) concurrently on every order...' -ForegroundColor Cyan
    $tracks = foreach ($id in $orderIds) { @{ OrderId = $id; Track = 'A' }; @{ OrderId = $id; Track = 'B' } }
    $failures = $tracks | ForEach-Object -ThrottleLimit 20 -Parallel {
        $base = "$($using:producer)/orders/$($_.OrderId)"
        $calls = if ($_.Track -eq 'A') {
            @(
                @{ Method = 'Post'; Uri = "$base/lines"; User = 'alice'; Body = $using:linesBody },
                @{ Method = 'Post'; Uri = "$base/invoice"; User = 'alice'; Body = $using:invoiceBody }
            )
        } else {
            @(
                @{ Method = 'Put'; Uri = "$base/shipping-address"; User = 'bob'; Body = $using:addressBody },
                @{ Method = 'Post'; Uri = "$base/delivery-notes"; User = 'bob'; Body = $using:noteBody }
            )
        }
        foreach ($call in $calls) {
            try {
                $response = Invoke-RestMethod -Method $call.Method -Uri $call.Uri -NoProxy -SkipHttpErrorCheck -StatusCodeVariable status `
                    -Headers @{ 'X-User' = $call.User } -ContentType 'application/json' -Body ($call.Body | ConvertTo-Json -Depth 5) `
                    -ErrorAction Stop
            } catch {
                "$($call.Method) $($call.Uri) as $($call.User) failed: $($_.Exception.Message)"
                break
            }
            if ($status -lt 200 -or $status -gt 299) {
                "$($call.Method) $($call.Uri) as $($call.User) returned $status`: $($response | ConvertTo-Json -Compress)"
                break
            }
        }
    }
    if ($failures) { throw "Concurrent changes failed:`n  $($failures -join "`n  ")" }

    Write-Host 'Shipping every order as alice...' -ForegroundColor Cyan
    foreach ($id in $orderIds) { Invoke-Producer Post "/orders/$id/ship" 'alice' $null | Out-Null }

    # -------------------------------------------------------------------------------------------
    # Assertions.
    # -------------------------------------------------------------------------------------------
    Write-Host 'Waiting for the consumer to receive every order...' -ForegroundColor Cyan
    $results = Wait-For `
        -Produce { Invoke-RestMethod -NoProxy -Uri "$consumer/results" } `
        -Condition { param($r) $r.completeOrders -ge $OrderCount } `
        -TimeoutSeconds 120 -Description "$OrderCount complete orders at the consumer"

    if ($results.violationCount -ne 0) {
        throw "Ordering violations:`n$(@($results.violations) + @($results.semanticViolations) | ConvertTo-Json -Depth 4)"
    }

    $totalEvents = 0
    foreach ($order in $results.orders) {
        if ($order.eventCount -ne $eventsPerOrder -or $order.transactionCount -ne $transactionsPerOrder) {
            throw "$($order.orderingKey) has $($order.eventCount) events in $($order.transactionCount) transactions; expected $eventsPerOrder in $transactionsPerOrder. Sequence: $($order.sequence -join ', ')"
        }
        $totalEvents += $order.eventCount
    }
    if ($results.orderCount -ne $OrderCount -or $totalEvents -ne $OrderCount * $eventsPerOrder) {
        throw "Expected $OrderCount orders and $($OrderCount * $eventsPerOrder) events; got $($results.orderCount) orders and $totalEvents events."
    }

    # Counting relies on "DNV.Outbox": "Debug" in the Dispatcher's appsettings.json, which logs one
    # "Delivered ..." line per delivery. Log output can lag the consumer, so poll briefly.
    $expectedDeliveries = $OrderCount * $eventsPerOrder
    $perNode = [ordered]@{}
    $deliveryDeadline = (Get-Date).AddSeconds(10)
    do {
        foreach ($node in $nodes) {
            $perNode[$node] = @(Select-String -Path $nodeLogs[$node] -Pattern 'Delivered [0-9a-f-]{36} to ').Count
        }
        $deliveredTotal = ($perNode.Values | Measure-Object -Sum).Sum
        if ($deliveredTotal -ge $expectedDeliveries) { break }
        Start-Sleep -Milliseconds 500
    } while ((Get-Date) -lt $deliveryDeadline)
    if ($deliveredTotal -lt $expectedDeliveries) {
        throw "The dispatcher logs show $deliveredTotal deliveries; expected at least $expectedDeliveries. Per node: $($perNode | ConvertTo-Json -Compress)"
    }
    $idle = @($perNode.Keys | Where-Object { $perNode[$_] -eq 0 })
    if ($idle) { throw "Dispatcher(s) $($idle -join ', ') delivered nothing; the work was not shared. Per node: $($perNode | ConvertTo-Json -Compress)" }

    # The EF round trip: documents written by the SDK batch read back through the EF model, with
    # the values this script sent.
    $expectedSkus = @($linesBody.lines | ForEach-Object { $_.sku } | Sort-Object) -join ','
    foreach ($id in $orderIds) {
        $order = (Invoke-Producer Get "/orders/$id" 'alice' $null).order
        $lines = @($order.lines)
        $notes = @($order.deliveryNotes)
        $problems = @(
            if ($order.status -ne 'Shipped') { "status is '$($order.status)', expected 'Shipped'" }
            if ((@($lines | ForEach-Object { $_.sku } | Sort-Object) -join ',') -ne $expectedSkus) { "line SKUs are '$(@($lines.sku) -join ',')', expected '$expectedSkus'" }
            if (@($lines | Where-Object { $_.addedBy -ne 'alice' }).Count -gt 0) { 'a line was not added by alice' }
            if (-not $order.invoice -or [decimal] $order.invoice.amount -ne [decimal] $invoiceBody.amount) { "invoice amount is '$($order.invoice.amount)', expected $($invoiceBody.amount)" }
            if (-not $order.shippingAddress -or $order.shippingAddress.city -ne $addressBody.city) { "shipping city is '$($order.shippingAddress.city)', expected '$($addressBody.city)'" }
            if ($order.shippingAddress.setBy -ne 'bob') { "shipping address set by '$($order.shippingAddress.setBy)', expected 'bob'" }
            if ($notes.Count -ne 1 -or $notes[0].text -ne $noteBody.text) { "delivery notes are '$(@($notes.text) -join '|')', expected '$($noteBody.text)'" }
            if ($notes.Count -eq 1 -and $notes[0].addedBy -ne 'bob') { "delivery note added by '$($notes[0].addedBy)', expected 'bob'" }
        )
        if ($problems) {
            throw "Order $id did not round-trip through EF: $($problems -join '; '). Order: $($order | ConvertTo-Json -Depth 5 -Compress)"
        }
    }

    $stats = Invoke-RestMethod -NoProxy -Uri "$producer/stats"
    if ($stats.commits -ne $OrderCount * $transactionsPerOrder) {
        throw "The producer reports $($stats.commits) commits; expected $($OrderCount * $transactionsPerOrder) ($transactionsPerOrder per order)."
    }

    Write-Host ''
    Write-Host "Orders:            $OrderCount, each $eventsPerOrder events in $transactionsPerOrder transactions, in order"
    Write-Host "Events received:   $($results.messages) ($($results.duplicates) duplicate(s) ignored)"
    Write-Host "Per node:          $(($perNode.GetEnumerator() | ForEach-Object { "$($_.Key)=$($_.Value)" }) -join ', ')"
    Write-Host "Producer commits:  $($stats.commits); conflict retries: etag=$($stats.etagConflicts), sequence=$($stats.sequenceConflicts) across $($stats.ordersWithRetries) order(s)"
    Write-Host "Example sequence:  $($results.orders[0].sequence -join ' > ')"
    Write-Host ''
    Write-Host 'PASS' -ForegroundColor Green
    exit 0
} catch {
    Write-Host ''
    Write-Host "FAIL: $($_.Exception.Message)" -ForegroundColor Red
    if (Test-Path $logDirectory) { Write-Host "Logs: $logDirectory (kept for diagnosis)" -ForegroundColor Yellow }
    $script:keepLogs = $true
    exit 1
} finally {
    Stop-Everything
    if (-not $script:keepLogs -and (Test-Path $logDirectory)) {
        Remove-Item -Recurse -Force $logDirectory -ErrorAction SilentlyContinue
    }
}
