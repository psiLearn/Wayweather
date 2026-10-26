param(
    [switch] $RunLive,
    [string] $BaseUrl = "http://localhost:5080"
)

if (-not $RunLive) {
    throw "This script calls the configured public weather providers. Pass -RunLive to continue."
}

$ErrorActionPreference = "Stop"
$BaseUrl = $BaseUrl.TrimEnd('/')
$departure = [DateTimeOffset]::UtcNow.AddHours(2).ToString("yyyy-MM-ddTHH:mm:ssZ")
$repoRoot = Split-Path $PSScriptRoot -Parent
$outputDirectory = Join-Path $repoRoot "artifacts/live-smoke"
New-Item -ItemType Directory -Path $outputDirectory -Force | Out-Null

$health = Invoke-RestMethod -Uri "$BaseUrl/health" -Method Get
if ($health.status -ne "healthy") {
    throw "The API health endpoint did not return healthy."
}

foreach ($scenario in @(
    @{ Name = "surface"; IncludeVerticalProfile = $false },
    @{ Name = "vertical"; IncludeVerticalProfile = $true }
)) {
    $request = @{
        path = @{
            type = "LineString"
            coordinates = @(@(13.405, 52.52), @(13.406, 52.521))
        }
        departureTime = $departure
        averageSpeedKmh = 5
        includeVerticalProfile = $scenario.IncludeVerticalProfile
    } | ConvertTo-Json -Depth 8

    $created = Invoke-RestMethod -Uri "$BaseUrl/api/v1/route-forecasts" -Method Post -ContentType "application/json" -Body $request
    if (-not $created.id -or -not $created.resultUrl -or -not $created.meteogramUrl) {
        throw "The $($scenario.Name) forecast response is missing a resource URL or ID."
    }

    $retrieved = Invoke-RestMethod -Uri "$BaseUrl$($created.resultUrl)" -Method Get
    if ($retrieved.id -ne $created.id -or $retrieved.samples.Count -lt 2) {
        throw "The $($scenario.Name) forecast could not be retrieved correctly."
    }

    $chart = Invoke-WebRequest -Uri "$BaseUrl$($created.meteogramUrl)" -Method Get
    if ($chart.Headers["Content-Type"] -notlike "image/svg+xml*") {
        throw "The $($scenario.Name) meteogram endpoint did not return image/svg+xml."
    }
    [xml] $svg = $chart.Content
    if ($svg.DocumentElement.LocalName -ne "svg") {
        throw "The $($scenario.Name) meteogram response is not an SVG document."
    }

    $chartPath = Join-Path $outputDirectory "$($scenario.Name)-meteogram.svg"
    Set-Content -LiteralPath $chartPath -Value $chart.Content -Encoding utf8
    Write-Output "$($scenario.Name) forecast passed: $BaseUrl$($created.resultUrl)"
    Write-Output "SVG saved to $chartPath; provider attribution: $($retrieved.metadata.attribution -join ', ')"
}
