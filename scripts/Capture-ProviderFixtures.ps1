# Opt-in live capture. Run from any directory; overwrites the recorded fixtures.
param([switch]$ValidateOnly)

$ErrorActionPreference = 'Stop'
$fixtureDirectory = Join-Path $PSScriptRoot '../tests/WeatherApi.Tests/Fixtures'
$model = 'gfs_global'
$locations = @(
    @{ name = 'Berlin'; latitude = 52.52; longitude = 13.405 },
    @{ name = 'Zugspitze area'; latitude = 47.421; longitude = 10.985 }
)
$forecastHours = 3
$culture = [Globalization.CultureInfo]::InvariantCulture
$latitudes = ($locations | ForEach-Object { $_.latitude.ToString($culture) }) -join ','
$longitudes = ($locations | ForEach-Object { $_.longitude.ToString($culture) }) -join ','
$coordinateQuery = "latitude=$latitudes&longitude=$longitudes"
$levels = @(1000, 925, 850, 700, 500, 300)
$surfaceUnits = [ordered]@{
    temperature_2m = '°C'; apparent_temperature = '°C'
    precipitation = 'mm'; precipitation_probability = '%'
    wind_speed_10m = 'm/s'; wind_direction_10m = '°'; wind_gusts_10m = 'm/s'
}
$pressureUnits = [ordered]@{
    temperature = '°C'; relative_humidity = '%'; wind_speed = 'm/s'
    wind_direction = '°'; geopotential_height = 'm'; cloud_cover = '%'
}
$verticalUnits = [ordered]@{}
foreach ($level in $levels) {
    foreach ($variable in $pressureUnits.Keys) {
        $verticalUnits["${variable}_${level}hPa"] = $pressureUnits[$variable]
    }
}
$forecastBase = "https://api.open-meteo.com/v1/forecast?${coordinateQuery}&models=$model&timezone=UTC&forecast_hours=$forecastHours&wind_speed_unit=ms&temperature_unit=celsius&precipitation_unit=mm"
$requests = @(
    @{ File = 'elevation.json'; Url = "https://api.open-meteo.com/v1/elevation?$coordinateQuery"; Units = @{} },
    @{ File = 'surface.json'; Url = $forecastBase + '&hourly=' + ($surfaceUnits.Keys -join ','); Units = $surfaceUnits },
    @{ File = 'pressure-levels.json'; Url = $forecastBase + '&hourly=' + ($verticalUnits.Keys -join ','); Units = $verticalUnits }
)

# Validate all responses before replacing fixture files.
$captures = foreach ($request in $requests) {
    $response = if ($ValidateOnly) {
        Get-Content -LiteralPath (Join-Path $fixtureDirectory $request.File) -Raw | ConvertFrom-Json
    } else {
        Invoke-RestMethod -Uri $request.Url -TimeoutSec 30
    }
    if ($request.File -eq 'elevation.json') {
        if ($response.elevation.Count -ne $locations.Count -or @($response.elevation | Where-Object { $null -eq $_ }).Count -gt 0) {
            throw 'Expected one elevation value per requested location.'
        }
    } else {
        if (@($response).Count -ne $locations.Count) { throw 'Forecast location count mismatch.' }
        foreach ($location in $response) {
            if ($location.utc_offset_seconds -ne 0 -or $location.hourly.time.Count -ne $forecastHours) {
                throw 'Forecast UTC offset or timestamp count mismatch.'
            }
            if ($location.hourly_units.time -cne 'iso8601') { throw 'Expected ISO 8601 time units.' }
            $previousTime = $null
            foreach ($timestamp in $location.hourly.time) {
                $time = [DateTimeOffset]::ParseExact($timestamp, 'yyyy-MM-ddTHH:mm', $culture, [Globalization.DateTimeStyles]::AssumeUniversal)
                if ($null -ne $previousTime -and ($time - $previousTime).TotalHours -ne 1) {
                    throw 'Forecast timestamps must be increasing at one-hour intervals.'
                }
                $previousTime = $time
            }
            foreach ($variable in $request.Units.Keys) {
                $values = @($location.hourly.$variable)
                if ($values.Count -ne $forecastHours -or @($values | Where-Object { $null -ne $_ }).Count -eq 0) {
                    throw "Missing forecast values for $variable."
                }
                if ($location.hourly_units.$variable -cne $request.Units[$variable]) {
                    throw "Unexpected units for $variable; expected $($request.Units[$variable])."
                }
            }
        }
    }
    @{ file = $request.File; url = $request.Url; capturedAtUtc = [DateTimeOffset]::UtcNow.ToString('o'); response = $response }
}

if ($ValidateOnly) {
    Write-Output 'Saved provider fixtures passed validation; no network requests or file changes.'
    return
}

New-Item -ItemType Directory -Path $fixtureDirectory -Force | Out-Null
foreach ($capture in $captures) {
    $capture.response | ConvertTo-Json -Depth 20 | Set-Content -LiteralPath (Join-Path $fixtureDirectory $capture.file) -Encoding utf8
}
$manifest = [ordered]@{
    model = $model
    locations = $locations
    pressureLevelsHpa = $levels
    sanitization = 'Public landmark coordinates; no credentials or personal route data. JSON formatting only; provider values retained.'
    captures = @($captures | ForEach-Object { @{ file = $_.file; url = $_.url; capturedAtUtc = $_.capturedAtUtc } })
}
$manifest | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath (Join-Path $fixtureDirectory 'manifest.json') -Encoding utf8
Write-Output 'Captured and validated elevation, surface, and pressure-level fixtures for two locations.'
