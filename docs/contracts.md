# HTTP contracts and configuration

`Contracts.parseRequest maxVertices json` converts JSON to `Result<Domain.RouteRequest, Domain.AppError>` without network calls. `POST /api/v1/route-forecasts` calculates and stores a route forecast with surface weather and optional vertical profiles; `GET /api/v1/route-forecasts/{id}` retrieves it while active. `GET /health` reports host liveness only.

The complete wire contract is published as [OpenAPI 3.1](openapi.json). Integration tests submit its vertical-profile request example to the actual Giraffe host and validate the returned JSON shape and the documented JSON/SVG response media types.

The opt-in [live-provider smoke script](../scripts/live-provider-smoke.ps1) uses a departure two hours from current UTC time, exercises surface-only and vertical-profile POST/GET/SVG flows, and saves the returned charts under `artifacts/live-smoke`. Normal tests do not contact external providers.

## Request

```json
{
  "path": { "type": "LineString", "coordinates": [[11.0, 47.0], [12.0, 48.0]] },
  "departureTime": "2026-10-21T08:00:00+02:00",
  "averageSpeedKmh": 5.0,
  "includeVerticalProfile": true,
  "sampleCount": 91
}
```

The date is illustrative. The weather adapter validates coverage against the returned forecast series.

- `path`, `departureTime`, and `averageSpeedKmh` are required. An omitted `includeVerticalProfile` defaults to false.
- `sampleCount` is optional; when supplied it requests that exact number of evenly spaced weather samples, including both route endpoints, and must be between 2 and configured `MaxSamples`. Omitting it retains the normal distance/time-based sampling policy.
- When `includeVerticalProfile` is true, the API requests pressure-level weather and returns an altitude-resolved profile where available. If this optional provider data is unavailable, the surface forecast is retained, `verticalProfile` is null, and `verticalProfileUnavailable` is included in `qualityFlags`.
- Coordinates contain exactly two JSON numbers in **longitude, latitude** order. Altitude coordinates are deliberately unsupported in this ground-route contract; elevation will come from the provider.
- Longitude is within [-180, 180], latitude within [-90, 90]. Coordinates and speed must be finite. Average speed must be between 0.1 and 1000 km/h, inclusive.
- At least two geographically distinct positions are required. +180 and -180 on the same latitude denote the same point, as do different longitudes at a pole. Consecutive duplicates elsewhere are accepted for later route normalization.
- Departure uses `yyyy-MM-ddTHH:mm:ss`, optional 1–7 fractional digits, and either uppercase `Z` or an explicit `+HH:mm`/`-HH:mm` offset. Validation rejects impossible dates and normalizes to UTC.
- The vertex count is bounded before conversion. The separate [route calculation](routes.md) enforces sampling limits; the [weather adapter](weather.md) checks actual returned arrival coverage.
- JSON uses shared web defaults: camelCase output and case-insensitive property matching on input. Numeric strings are rejected. Unknown properties are ignored.

Malformed JSON and incompatible property types produce `MalformedJson`. Missing values or invalid domain values produce `Validation` with field-specific issues. Additional domain cases cover missing forecast coverage, provider failure, provider timeout, and unknown result IDs. HTTP failures use `application/problem+json` with `type`, `title`, `status`, `detail`, and an `errors` object for validation fields. Statuses are 400 for malformed JSON, 413 for oversized request bodies, 422 for validation or missing coverage, 429 for rate limiting, 404 for unknown/expired IDs, 502 for provider failures, and 504 for provider timeouts. Caller cancellation is propagated through the request token.

## Response types

`ForecastResponseDto` defines `id`, `resultUrl`, `totalDistanceKm`, `durationSeconds`, `samples`, `metadata`, `expiresAtUtc`, and three SVG URLs. `meteogramUrl` points to the route chart at `GET /api/v1/route-forecasts/{id}/meteogram.svg`; `startMeteogramUrl` and `destinationMeteogramUrl` point to endpoint charts at `/start-meteogram.svg` and `/destination-meteogram.svg`. Both endpoint charts use a fixed nine-day window. The window starts up to one day before departure, shifts as needed to include arrival, and stays within the configured provider horizon. Both charts mark departure and arrival when each lies inside the window and show both timestamps in the chart header. When `includeVerticalProfile` is true, they include pressure-level data available during that window; unavailable time ranges appear as gaps, and wholly unavailable optional profile data leaves the surface charts available. All SVG endpoints return `image/svg+xml`. Creation returns HTTP 201 and a `Location` header containing the retrieval URL. IDs are UUID strings. Timestamps serialize as ISO 8601 and are normalized to UTC.

`GET /api/v1/meteogram.svg` renders a standalone location forecast. Its optional query parameters are `latitude` (default `59.566`), `longitude` (default `10.876`), `width` (default `900`), `height` (default `300`), and `startTime` (default current UTC time). `startTime` accepts an ISO 8601 timestamp; an omitted offset means UTC. The chart window spans the configured `ForecastHorizonDays` and must fit within the current provider forecast horizon. Coordinates must be within latitude −90…90 and longitude −180…180; width must be 200…4000 and height 160…2000. The response is `image/svg+xml`. The API requests optional pressure-level data for the chart window; when usable data is available it renders an atmospheric cross-section, while profile failure leaves the surface chart available. The height default is retained for API compatibility, but a height near 1200 is recommended when displaying the complete atmospheric chart at full scale.

Each sample carries `latitude`, `longitude`, `terrainElevationM`, `distanceKm`, `arrivalUtc`, `surface`, `verticalProfile`, and `qualityFlags`. Missing numeric weather/elevation values serialize as JSON `null`, never zero. Route terrain requests use at most 100 evenly distributed route positions per provider request; values between requested positions are interpolated by route distance and marked `interpolatedElevation`. A null vertical profile means absent/unavailable; an empty array means no levels. When requested and available, `verticalProfile` contains values on a common 500 m altitude grid from 0 to 12,000 m. Each level includes `altitudeM`, nullable interpolated `pressureHpa`, temperature, relative humidity, wind speed/direction, and cloud cover; each measurement may be null where provider brackets are missing or outside coverage. `pressureHpa` is interpolated from the provider's pressure surfaces and geopotential-height brackets. Surface is an object whose individual measurements can be null. Quality flag wire names are `missingElevation`, `interpolatedElevation`, `missingWeather`, `belowTerrain`, `outsideVerticalCoverage`, `approximateHeightReference`, and `verticalProfileUnavailable`.

Units are explicit in property names: `C` for Celsius, `M` for metres, `Km` for kilometres, `Ms` for metres per second, `Mm` for millimetres, `Percent` for percentages, and `Degrees` for directions. `snowfallWaterEquivalentMm` is the snowfall amount expressed as water-equivalent millimetres; it can be null when a provider does not supply snowfall separately. `weatherCode` is a nullable WMO categorical code. Duration is seconds. Precipitation has nullable `precipitationIntervalStartUtc` and `precipitationIntervalEndUtc` fields so an accumulation retains its period. Mapping must supply both boundaries together when an accumulation is available.

Metadata contains provider/model, retrieval time, nullable model-run time, elevation source, terrain height reference, nullable `verticalProfileHeightReference`, and attribution strings. The latter identifies the approximate spherical-Earth conversion used for pressure geopotential heights. See [provider decisions](providers.md) and [vertical profiles](vertical-profiles.md) for interpretation. Domain types use F# options and units of measure; JSON DTOs use nullable values and plain numbers. Do not serialize domain types directly.

## Configuration

The host binds `WeatherApiOptions` from the `WeatherApi` configuration section and validates it on startup. Invalid settings are reported together with their configuration keys and constraints, for example `WeatherApi:MaxVertices must be at least 2.` Diagnostic messages do not echo configured values or credentials. Defaults are also listed in `src/WeatherApi/appsettings.json`.

| Setting | Default | Constraint / purpose |
| --- | --- | --- |
| MaxVertices | 10000 | At least 2; input geometry limit |
| MaxSamples | 200 | At least 2; route sampling cap including endpoints |
| ForecastHorizonDays | 14 | 9–14; destination arrival must fit within this many days from current UTC time. The conservative application limit stays below the supported provider maxima. |
| MaxSampleDistanceKm | 1 | Positive finite distance |
| MaxSampleIntervalMinutes | 15 | Positive finite travel time |
| ElevationBaseUrl | https://api.open-meteo.com/v1/elevation | Absolute HTTPS URL without embedded user credentials |
| ForecastBaseUrl | https://api.open-meteo.com/v1/forecast | Absolute HTTPS URL without embedded user credentials |
| WeatherModel | gfs_global | Nonempty model selector |
| WeatherService | OpenMeteo | `OpenMeteo` or `EcmwfOpenData`; selects the weather provider for the API process |
| EcmwfFallbackEnabled | true | When enabled with `WeatherService=OpenMeteo`, switch the current forecast request to ECMWF after an upstream unavailable/timeout failure. |
| EcmwfVerticalFallbackEnabled | true | After NOAA and DWD, try direct ECMWF IFS pressure-level GRIB data if atmospheric coverage is still unavailable. This does not change the surface provider. |
| EcmwfOpenDataBaseUrl | https://data.ecmwf.int/ecpds/home/opendata | Absolute HTTPS root URL without query, fragment, or embedded user credentials |
| NoaaGfsEnabled | true | Try direct NOAA GFS pressure-level GRIB data if the primary atmospheric provider fails, has no coverage, or returns no usable profile. This fallback does not change the surface provider. |
| NoaaGfsFilterUrl | https://nomads.ncep.noaa.gov/cgi-bin/filter_gfs_0p25.pl | Absolute HTTPS NOAA NOMADS GRIB filter URL |
| DwdIconFallbackEnabled | true | After NOAA, try the DWD ICON Seamless model through the configured Open-Meteo forecast endpoint if atmospheric data are still unavailable. It does not change the surface provider. |
| ApiKey | empty | Optional; provide through secrets/environment configuration |
| ElevationBatchSize | 100 | 1–100 |
| ForecastBatchSize | 2 | Positive; conservatively matches verified batching |
| RequestTimeoutSeconds | 30 | 1–4,294,967 seconds; bounded by the cancellation timer |
| MaxConcurrency | 4 | Positive |
| MaxRequestBodyBytes | 1048576 | 1–16 MiB; maximum JSON request body in bytes |
| MaxProviderResponseBytes | 4194304 | 1–64 MiB; maximum downloaded weather/index field size |
| MaxRequestsPerMinute | 60 | Positive; fixed-window limit per client IP |
| MaxRetryAttempts | 2 | 0–10 retries for transient provider failures |
| ElevationCacheMinutes | 1440 | Positive |
| ForecastCacheMinutes | 30 | Positive |
| NoaaGfsCacheEntries | 256 | 1–512 decoded NOAA forecast files; sized for up to 73 time steps each across start, destination, and route regions |
| ResultTtlMinutes | 60 | Positive |
| MaxStoredResults | 1000 | Positive; maximum active in-memory forecast count |

For example, use `WeatherApi__MaxVertices=5000` or `WeatherApi__ApiKey` environment variables to override settings. Do not commit credentials. The host rejects request bodies exceeding `MaxRequestBodyBytes` (HTTP 413), limits requests per client IP (HTTP 429), and assigns an `X-Correlation-ID` to each request. Route parsing enforces vertex and sample bounds before provider work. The shared provider gate limits simultaneous upstream calls to `MaxConcurrency`. Provider data is held in separate bounded, process-local TTL caches: elevation keys include normalized provider URL, coordinates, and API key; forecast keys include URL, coordinates, model, variables, units, elevations, and hourly time range. Identical in-flight requests are coalesced. Transient HTTP 408, 429, and 5xx responses are retried at most `MaxRetryAttempts`, honoring `Retry-After` within each provider batch deadline; validation and other 4xx responses are not retried. Errors are not cached. The result store is process-local, bounded by `MaxStoredResults`, and expires results after `ResultTtlMinutes`; restart clears it and multiple instances need shared storage.

## Verification

The [meteogram](meteogram.md) guide describes route, endpoint, and standalone location charts. API tests cover the location endpoint's defaults, dimensions, ISO timestamp parsing, forecast-window validation, and aggregated parameter errors alongside route-chart rendering and response contracts.

Run `dotnet test`. Tests cover valid input, request and route bounds, configuration validation, HTTP rate limiting, cache expiry/capacity/coalescing/cancellation, upstream 429 and transient retries/exhaustion, concurrency-gate cancellation, provider failure mapping and cancellation, POST/GET/SVG integration, and weather interpolation/renderer output.
