param(
    [string]$SensorApiUrl = "http://localhost:5001",
    [string]$NotificationServiceUrl = "http://localhost:5002",
    [string]$AuditServiceUrl = "http://localhost:5003",
    [string]$DashboardWebUrl = "http://localhost:5000"
)

$ErrorActionPreference = "Stop"

function Invoke-Step {
    param([string]$Name, [scriptblock]$Action)
    Write-Host "==> $Name" -ForegroundColor Cyan
    & $Action
}

Invoke-Step "1. Checking /health endpoints" {
    foreach ($url in @(
        "$SensorApiUrl/health",
        "$NotificationServiceUrl/health",
        "$AuditServiceUrl/health",
        "$DashboardWebUrl/health"
    )) {
        $resp = Invoke-RestMethod -Uri $url -Method Get -TimeoutSec 5
        Write-Host ("   OK {0} -> status={1}" -f $url, $resp.status) -ForegroundColor Green
    }
}

$sensorId = "smoke-" + ([Guid]::NewGuid().ToString("N").Substring(0, 8))

Invoke-Step "2. Registering temporary sensor '$sensorId'" {
    $body = @{
        id = $sensorId
        name = "Smoke Test Sensor"
        type = "Temperature"
        unit = "°C"
        location = "SmokeLab"
        alertThreshold = 30.0
    } | ConvertTo-Json

    $created = Invoke-RestMethod -Uri "$SensorApiUrl/sensors" -Method Post -ContentType "application/json" -Body $body
    Write-Host ("   Created sensor {0} (threshold={1})" -f $created.id, $created.alertThreshold) -ForegroundColor Green
}

Invoke-Step "3. Submitting normal and alert readings" {
    $normalBody = @{ value = 24.5 } | ConvertTo-Json
    $alertBody = @{ value = 39.8 } | ConvertTo-Json

    $r1 = Invoke-RestMethod -Uri "$SensorApiUrl/sensors/$sensorId/readings" -Method Post -ContentType "application/json" -Body $normalBody
    Start-Sleep -Milliseconds 150
    $r2 = Invoke-RestMethod -Uri "$SensorApiUrl/sensors/$sensorId/readings" -Method Post -ContentType "application/json" -Body $alertBody
    Write-Host ("   Queued Reading1={0}, Reading2={1}" -f $r1.readingId, $r2.readingId) -ForegroundColor Green
}

Invoke-Step "4. Waiting for MonitorWorker to process readings into PostgreSQL" {
    $processed = $false
    for ($i = 0; $i -lt 20; $i++) {
        try {
            $history = Invoke-RestMethod -Uri "$SensorApiUrl/sensors/$sensorId/readings?limit=10" -Method Get
            if ($history.totalCount -ge 2) {
                $latest = Invoke-RestMethod -Uri "$SensorApiUrl/sensors/$sensorId/readings/latest" -Method Get
                Write-Host ("   Latest value={0} {1}, status={2}" -f $latest.value, $latest.unit, $latest.alertStatus) -ForegroundColor Green
                $processed = $true
                break
            }
        }
        catch {
            # Reading not yet persisted; retry shortly.
        }
        Start-Sleep -Milliseconds 500
    }

    if (-not $processed) {
        throw "Timed out waiting for MonitorWorker to process readings for '$sensorId'."
    }
}

Invoke-Step "5. Verifying statistics and AuditService summary" {
    $stats = Invoke-RestMethod -Uri "$SensorApiUrl/sensors/$sensorId/stats" -Method Get
    $overview = Invoke-RestMethod -Uri "$SensorApiUrl/stats/overview" -Method Get
    $audit = Invoke-RestMethod -Uri "$AuditServiceUrl/audit/summary" -Method Get

    Write-Host ("   Sensor stats: total={0}, alerts={1}, avg={2}" -f $stats.totalReadings, $stats.alertCount, $stats.averageValue) -ForegroundColor Green
    Write-Host ("   Overview: sensors={0}, readings={1}, alerts={2}" -f $overview.totalSensors, $overview.totalReadings, $overview.totalAlerts) -ForegroundColor Green
    Write-Host ("   AuditService recorded total={0}" -f $audit.totalAlertsRecorded) -ForegroundColor Green
}

Write-Host "Smoke test completed successfully!" -ForegroundColor Green
