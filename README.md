# WeatherApp

## Local development

The quickest way to start both the API and web client is Docker Compose. Install Docker Desktop with its Linux container engine enabled, then run this from the repository root:

```powershell
docker compose up --build
```

Open the app at <http://localhost:5173>. The API is available at <http://localhost:5080>. Client source is mounted into the container for Fable/Vite hot reload. Stop the services with `docker compose down`.

For development without Docker, install the .NET SDK configured by `global.json` and Node.js with npm. Start the API in one terminal:

```powershell
dotnet restore
dotnet run --project src/WeatherApi --no-launch-profile -- --urls http://localhost:5080
```

Then start the client in another terminal:

```powershell
Set-Location src/WeatherApp.Client
npm install
npm start
```

Open <http://localhost:5173>. The F# Fable/Elmish app uses an F# Leaflet/OpenStreetMap map view, starts at the browser current position when available, supports scroll-wheel map zoom, GPX and GeoJSON import plus GeoJSON route export, reports route length, and lets you reverse or fit the route. Imports fit the map automatically. Phone-sized screens use compact, accessible map-action symbols. Forecasts use exactly 91 evenly spaced samples and display the API meteogram. The map and meteogram can each be expanded to fullscreen. The interface and chart share an Arial/Helvetica system font stack. The layout supports phone, tablet, and desktop widths. Browser-local time uses the offset for the selected date, including daylight-saving changes. The light/dark theme follows system preference until manually changed and remembers the selection. Development CORS allows the local Vite origins; deployment configuration and map attribution details are in the [client README](src/WeatherApp.Client/README.md).

## Raspberry Pi OS 64-bit deployment

On a Docker host with Buildx enabled, build ARM64 API and production client images and package them into a tar archive:

```powershell
./scripts/build-raspi64.ps1
```

Copy the archive and Compose file directly to a Raspberry Pi running 64-bit Raspberry Pi OS with Docker Engine and the Compose plugin installed. From PowerShell in the repository root, create a destination directory and upload both files over SSH (replace `raspberrypi.local` and `pi` with your Pi's host name and login if needed):

```powershell
ssh pi@raspberrypi.local "mkdir -p ~/weatherapp"
scp artifacts/raspi64/weatherapp-raspi64.tar artifacts/raspi64/docker-compose.raspi.yml pi@raspberrypi.local:weatherapp/
```

On the Pi, load and start the images:

```sh
cd ~/weatherapp
docker load --input weatherapp-raspi64.tar
docker compose -f docker-compose.raspi.yml up -d
docker compose -f docker-compose.raspi.yml ps
```

Open `http://raspberrypi.local:8080` (or use the Pi's IP address). To deploy an update, rerun the build script on the host and repeat the `scp`, `docker load`, and `docker compose up -d` commands. The production client serves static files and proxies API requests on the same origin. The Pi Compose configuration disables ECMWF surface and atmospheric fallback because the current Libaec package does not include a Linux ARM64 native library; Open-Meteo remains selected, with NOAA and DWD atmospheric fallbacks still available. Enable ECMWF fallbacks only after supplying and testing an ARM64 libaec build. Forecast results are stored in memory and are cleared when the API container restarts.

F# / Giraffe route weather API. The host, provider verification, request contracts, timed route calculation, terrain elevation, surface and pressure-level weather retrieval, interpolation, forecast orchestration, POST/GET endpoints, and SVG meteograms are implemented. In addition to stored route charts, `GET /api/v1/meteogram.svg` renders a standalone location forecast. The API includes GRIB2 decoding for common templates and ECMWF CCSDS/AEC template 5.42, verified against captured ECMWF surface fields. Open-Meteo is the default provider, with request-scoped ECMWF Open Data failover for surface weather and independent atmospheric-profile fallbacks. Results are held in a bounded in-memory store. See [provider decisions](docs/providers.md), [HTTP/API contracts](docs/contracts.md), [meteogram](docs/meteogram.md), [vertical profiles](docs/vertical-profiles.md), [GRIB2 parsing](docs/grib2.md), [route calculation](docs/routes.md), [terrain enrichment](docs/elevation.md), [weather providers](docs/weather.md), and [forecast orchestration](docs/forecast-service.md).

The API requires .NET SDK 10.0.402 (or a later patch in that feature band, as configured in `global.json`). PowerShell is required for the optional live smoke script.

## Build and test the API

```powershell
dotnet restore
dotnet build --no-restore
dotnet test --no-build
```

The client checks are documented in [the client README](src/WeatherApp.Client/README.md).

`GET http://localhost:5080/health` returns HTTP 200 with `{"status":"healthy"}`. This endpoint checks that the host is running; it does not check external weather providers. Unknown routes return HTTP 404.

Create a forecast with `POST /api/v1/route-forecasts` using the request shown in [the API contract](docs/contracts.md). Set `includeVerticalProfile` to `true` to request pressure-level data and the atmospheric temperature cross-section; the web app enables this by default. A successful response is HTTP 201, includes a `Location` header and `resultUrl`, and can be retrieved with `GET /api/v1/route-forecasts/{id}`. Its `meteogramUrl` returns the route chart; `startMeteogramUrl` and `destinationMeteogramUrl` return endpoint charts with a fixed nine-day window. The window begins before departure when provider coverage allows, shifts to include arrival when possible, and stays within `WeatherApi:ForecastHorizonDays` (14 days by default). Both charts mark departure and arrival, and show both timestamps in the header. Atmospheric profiles appear where provider data is available; gaps indicate times outside pressure-level coverage. Route requests whose destination arrival exceeds the configured provider horizon are rejected with the latest valid departure time. Errors use `application/problem+json`; unavailable optional vertical data is reported with sample quality flags while surface results remain available. Forecasts expire after `WeatherApi:ResultTtlMinutes`; process restart clears them, and the store evicts the soonest-expiring live result when `WeatherApi:MaxStoredResults` is reached.

For a chart at a single location, use `GET /api/v1/meteogram.svg` with optional latitude, longitude, width, height, and UTC `startTime` query parameters. The defaults and accepted ranges are documented in [the API contract](docs/contracts.md); the [meteogram guide](docs/meteogram.md) describes the returned SVG dimensions and layout.

The route timing model assumes one constant `averageSpeedKmh` for the entire path; it does not account for stops, slope, or changing speed. Surface weather uses Open-Meteo by default and switches the current forecast request to ECMWF Open Data after a transient provider failure or timeout. Atmospheric profiles use Open-Meteo first, then DWD ICON Seamless, direct NOAA GFS, and direct ECMWF IFS for route-arrival coverage. Endpoint charts use Open-Meteo and DWD, then check NOAA's existing cache without making network requests; they return the best available profile with explicit gaps instead of waiting on slower global fallbacks. Their fixed nine-day window starts before departure where coverage allows and shifts to include arrival when possible. A cached route-region grid can serve an endpoint when it contains that position and the same model run/time steps. NOAA NOMADS requests remain spaced ten seconds apart; a nine-day NOAA window can take about twelve minutes, so NOAA is reserved for route arrivals when quicker sources cannot cover them. Decoded NOAA forecast fields are cached in a separate bounded cache (`WeatherApi__NoaaGfsCacheEntries`, default 256, maximum 512). Its capacity can retain 73 forecast steps for each of two endpoint regions and a route region; endpoint charts reuse matching cached NOAA fields when available but never fetch NOAA data just to fill the cache. Set `WeatherApi__NoaaGfsEnabled=false`, `WeatherApi__DwdIconFallbackEnabled=false`, or `WeatherApi__EcmwfVerticalFallbackEnabled=false` to disable profile fallbacks. DWD ICON uses the Open-Meteo forecast service, so it provides model diversity but not vendor failover from that service. Set `WeatherApi__WeatherService=EcmwfOpenData` to use ECMWF for surface weather, or `WeatherApi__EcmwfFallbackEnabled=false` to disable surface failover; atmospheric fallback selection remains independent. `WeatherApi:ForecastHorizonDays` defaults to 14 days and is configurable from 9 to 14 days. Terrain elevation continues to use Copernicus DEM GLO-90 with EGM2008 vertical reference. Forecast responses include provider attribution. See the versioned [OpenAPI contract](docs/openapi.json) and the detailed [provider notes](docs/providers.md).

You can override settings with environment variables, for example `$env:WeatherApi__MaxVertices = "5000"` or `$env:WeatherApi__ApiKey = "your-key"`; use local secrets for credentials and do not commit them. Defaults and supported limits are in [the API contract](docs/contracts.md).

To run an opt-in live-provider check after starting the API, use `./scripts/live-provider-smoke.ps1 -RunLive`. It selects a departure two hours from the current UTC time, creates both surface-only and vertical-profile forecasts, retrieves each result, checks the SVG response, and saves the charts under the ignored `artifacts/live-smoke` directory. The script makes real requests to the configured public providers; ordinary tests remain offline and deterministic.

Logging is configured through `src/WeatherApi/appsettings.json` and standard ASP.NET Core configuration. The host assigns `X-Correlation-ID`, records request/provider duration, cache hit/miss, and failure metrics through .NET `ActivitySource` and `Meter`, caps JSON bodies with `WeatherApi:MaxRequestBodyBytes`, and applies a per-IP fixed-window limit using `WeatherApi:MaxRequestsPerMinute`. `WeatherApi:MaxConcurrency` bounds simultaneous provider calls; bounded TTL caches coalesce identical requests and use separate elevation and forecast keys, caching successful parsed responses only. Transient provider failures receive bounded retries that respect `Retry-After`; each batch deadline covers gate waiting, retries, and response-body reading. All caches and forecast results are process-local; a multi-instance deployment needs shared storage and coordinated limits. Tests start the actual host on an ephemeral loopback port and do not call external services.
