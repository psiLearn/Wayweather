# Route weather API implementation plan

## Goal and assumptions

Build an F# API with Giraffe that accepts an ordered geographic path, obtains terrain elevations, assigns arrival times using a constant average speed, retrieves weather along that timed path, and produces a meteogram.

Initial assumptions: the client supplies the complete route geometry; travel follows the ground; average speed is supplied in km/h; departure includes a UTC offset; breaks and slope-dependent speed are excluded. "3D weather" means atmospheric data at latitude, longitude, and altitude, evaluated at the estimated arrival time. Ground forecasts and an atmospheric cross-section are separate outputs.

## Data sources

- **Route:** accept a GeoJSON LineString first, then GPX import. GeoJSON coordinates are longitude, latitude. Optional later routing between waypoints should use an OSM-based routing provider; straight lines between waypoints are not road or hiking routes.
- **Terrain:** use Open-Meteo's elevation endpoint, backed by Copernicus GLO-90. Batch up to 100 positions per request. OSM `ele` tags are sparse feature metadata, not a continuous terrain model. Record source and vertical reference; do not silently combine GPS ellipsoid heights with terrain heights.
- **Weather:** use Open-Meteo surface variables for ground travel and the verified `gfs_global` model for pressure-level temperature, humidity, wind, geopotential height, and cloud cover. The [provider spike](docs/providers.md) records the saved response fixtures, coverage, units, height conventions, and tested levels.
- Include data attribution in responses and charts. The free Open-Meteo service is for non-commercial use and has usage limits; make provider URL, credentials, batching, and concurrency configurable.

## Processing pipeline

1. Validate at least two distinct positions, coordinate ranges, positive finite speed, departure offset, and request size. Proposed limits: 10,000 input vertices and 200 weather samples; reject requests exceeding configured limits rather than silently truncating them.
2. Calculate geodesic segment distances and cumulative route distance, preserving the supplied geometry. Remove consecutive duplicate positions. Handle longitude wrap at the antimeridian.
3. Assign arrival times using horizontal route distance:

   `arrival[i] = departureUtc + cumulativeDistanceKm[i] / averageSpeedKmh`

   This defines speed over horizontal path length. A later option can use terrain-adjusted distance. For example, 10 km at 5 km/h takes two hours.
4. Sample along the polyline, preserving endpoints. Proposed maximum gaps are 1 km and 15 minutes of travel; use whichever requires closer sampling. Include original vertices in distance calculation even when they are not weather query points.
5. Fetch terrain heights for sample positions. Keep missing heights explicit; never replace them with zero. Preserve elevation metadata and keep terrain and atmospheric heights separate.
6. Fetch weather for each sample's position and the forecast hours surrounding its arrival. Batch where supported, reuse cached requests, and limit concurrent calls. Confirm the complete journey lies within the selected model's available forecast horizon.
7. Interpolate instantaneous scalar variables in time. Interpolate wind as vector components, then recover speed and direction. Preserve precipitation accumulation intervals and categorical weather codes; do not interpolate them as continuous instantaneous quantities.
8. For the vertical cross-section, use geopotential heights to locate pressure levels above terrain. Interpolate supported variables between valid bracketing heights at each forecast time, then in time. Mask below-ground levels and return missing values outside coverage instead of extrapolating. Surface forecasts remain the source for near-ground travel; pressure-level data does not represent local terrain effects reliably.
9. Return the timed weather profile and render its meteogram from the same calculated data.

## API contract

Use POST for route-sized inputs. GET retrieves previously calculated results.

| Endpoint | Behavior |
| --- | --- |
| `POST /api/v1/route-forecasts` | Calculate and store a short-lived result; return JSON with an ID and retrieval URL (chart URL added with SVG support) |
| `GET /api/v1/route-forecasts/{id}` | Retrieve route positions, heights, arrival times, weather, and metadata |
| `GET /api/v1/route-forecasts/{id}/meteogram.svg` | Return an `image/svg+xml` meteogram |
| `GET /health` | Report service health |

Example request:

```json
{
  "path": {
    "type": "LineString",
    "coordinates": [[11.0, 47.5], [11.02, 47.51], [11.04, 47.52]]
  },
  "departureTime": "2026-10-21T08:00:00+02:00",
  "averageSpeedKmh": 5.0,
  "includeVerticalProfile": true
}
```

Each result contains total distance and duration; samples with latitude, longitude, terrain elevation, distance, UTC arrival, surface weather, and optional vertical levels; explicit units; provider/model and retrieval metadata; quality flags; attribution; and expiry time. The departure example is illustrative and must be replaced with a date within forecast coverage.

Use ProblemDetails errors: 400 for malformed requests, 422 for invalid route parameters or unsupported forecast coverage, 404 for expired/unknown IDs, 429 when the local request limit is exceeded, and 502/504 for upstream failure/timeout. Optional missing weather fields produce gaps and warnings; a complete upstream failure produces an error.

## Meteogram

Render aligned panels with arrival time on the horizontal axis and cumulative distance as secondary labels:

- Temperature and apparent temperature.
- Precipitation amount with its source accumulation period, plus probability when available.
- Wind speed, gusts, and direction arrows.
- Terrain elevation and optional atmospheric temperature/cloud cross-section with altitude on the vertical axis and terrain masked out.

Show units, departure, speed, model, and attribution. Display missing data as gaps. Explain that each time represents a different position along the journey. Use UTC internally and explicit timezone labels for presentation.

## F# structure

Target .NET 10 with a compatible stable Giraffe version, verified during scaffolding. Use ASP.NET Core hosting, dependency injection, typed HttpClient clients, cancellation, configuration, and structured logging.

```text
src/WeatherApi/
  Domain.fs           # Units, positions, timed samples, forecast types
  Contracts.fs        # JSON DTOs and validation
  Route.fs            # Distance, sampling, timing (pure functions)
  Elevation.fs        # Elevation provider adapter
  Weather.fs          # Weather provider adapter and normalization
  Interpolation.fs    # Temporal and vertical interpolation
  ForecastService.fs  # Pipeline orchestration
  Meteogram.fs        # SVG generation
  HttpHandlers.fs     # Giraffe handlers and error mapping
  Program.fs          # Host, services, middleware, routes
tests/WeatherApi.Tests/
```

Keep domain logic independent of HTTP; use F# units of measure internally and simple JSON DTOs at boundaries. Start with bounded in-memory result storage and a configurable TTL; restart loses saved results. Use a shared persistent store if deploying multiple instances. Cache elevation and forecasts separately, with forecast expiry tied to data freshness. Retry only transient upstream failures with bounded backoff and respect Retry-After.

## Delivery milestones and acceptance

1. **Provider spike and skeleton:** verify elevation batching, model pressure-level support, height conventions, units, forecast coverage, and Giraffe/.NET compatibility. Capture representative provider fixtures.
2. **Timed route:** implement validation, geodesic distances, sampling, and arrival times. Tests cover known distances, 10 km / 5 km/h = 2 hours, duplicates, invalid speed, timezone offsets, and antimeridian paths.
3. **Surface weather:** integrate elevation and surface forecasts, caching, cancellation, and errors. Fixture tests cover null fields, provider failures, time boundaries, accumulation semantics, and forecast horizon limits.
4. **3D atmosphere:** implement vertical profiles and interpolation. Test bracketing heights, below-ground masking, missing levels, and wind direction crossing north.
5. **Meteogram:** render SVG from the stored profile. Verify chart values match JSON, terrain masking and data gaps render correctly, and output includes units and attribution.
6. **API completion:** add OpenAPI documentation and integration tests for the POST-to-GET-to-SVG flow, expiry, resource limits, and upstream failures. Keep live provider checks opt-in; ordinary tests use recorded fixtures.

The first usable delivery is milestones 1–3 plus a surface meteogram. The complete requested scope includes the atmospheric cross-section and all six milestones.

## Step-by-step implementation checklist

Execute these steps in order. Each step should leave the solution buildable. Check off tasks when implemented and verified; this checklist does not indicate existing functionality.

### Step 1 — Create the solution and Giraffe host

- [x] Check the installed SDK with `dotnet --list-sdks`; select .NET 10 and pin an installed compatible SDK in `global.json`.
- [x] Create the solution with `dotnet new sln -n WeatherApp`.
- [x] Create the API with `dotnet new web -lang F# -f net10.0 -o src/WeatherApi`.
- [x] Create the test project with `dotnet new xunit -lang F# -f net10.0 -o tests/WeatherApi.Tests`.
- [x] Add both projects to the solution and reference the API project from the test project.
- [x] Add a compatible stable Giraffe package to the API project and pin its version.
- [x] Configure `AddGiraffe`, `UseGiraffe`, JSON serialization, logging, and `GET /health` in `Program.fs`.
- [x] Run `dotnet build` and launch the API; verify `/health` returns HTTP 200.

**Done when:** a clean checkout restores and builds, and the Giraffe host answers a health request.

### Step 2 — Verify provider capabilities with small requests

- [x] Request elevation for two known positions and record the response, units, dataset, vertical reference, and batching constraints.
- [x] Request surface forecasts for the same positions and inspect timestamps, null values, precipitation intervals, and model metadata.
- [x] Select a weather model and request pressure-level temperature, humidity, wind, and geopotential height. Record supported levels and geographical/temporal coverage.
- [x] Confirm which vertical variables are actually available. Make cloud shading optional if the chosen model lacks pressure-level cloud data.
- [x] Save sanitized representative JSON responses under `tests/WeatherApi.Tests/Fixtures/` and record the provider decisions in `docs/providers.md`.
- [x] Define an explicit height conversion or documented approximation between terrain height and atmospheric geopotential height before comparing them.

Verification results and reproduction instructions: [docs/providers.md](docs/providers.md).

**Done when:** fixtures demonstrate that the selected provider can supply both surface and vertical data, and height conventions are documented.

### Step 3 — Define domain types, DTOs, and configuration

- [x] Add `Domain.fs` with units of measure for metres, kilometres, seconds, and speed; define route, timed sample, weather, metadata, and quality-flag types.
- [x] Add `Contracts.fs` with request/response DTOs. Specify JSON property names, nullable fields, timestamp format, and units explicitly.
- [x] Validate LineString geometry, finite coordinates, latitude/longitude bounds, distinct positions, positive finite speed, and a departure time containing an offset.
- [x] Define typed errors for validation, missing coverage, unavailable providers, timeout, and missing results.
- [x] Add configurable vertex/sample limits, sampling gaps, provider settings, request timeout, concurrency, cache lifetime, and result TTL.
- [x] Register F# source files in dependency order in the project file; keep `Program.fs` last.
- [x] Add contract tests for valid JSON, malformed geometry, missing offsets, invalid speed, and nullable response fields.

Contract details and configuration: [docs/contracts.md](docs/contracts.md).

**Done when:** an input can be converted into a validated domain request without making network calls.

### Step 4 — Calculate route distance and arrival times

- [x] Implement consecutive-duplicate removal and geodesic segment distance in `Route.fs`.
- [x] Build cumulative distances from every original segment; normalize longitude differences across the antimeridian.
- [x] Compute sample spacing as `min(1 km, speedKmh * 0.25 hours)`, using configurable values.
- [x] Interpolate sample positions along the supplied geometry, preserving the first and last positions and rejecting results above the configured sample cap.
- [x] Calculate each sample's arrival from cumulative distance and speed using UTC `DateTimeOffset` values. Reject unrepresentable durations.
- [x] Test distance against an independent known reference, endpoint preservation, duplicate points, antimeridian routes, offset conversion, and the two-hour timing example.

Calculation details and limitations: [docs/routes.md](docs/routes.md).

**Done when:** a route produces deterministic, ordered positions, distances, and arrival times without provider access.

### Step 5 — Implement terrain elevation enrichment

- [x] Add an elevation provider interface and a typed HttpClient adapter in `Elevation.fs`.
- [x] Split requests into supported batch sizes and preserve original sample order when combining responses.
- [x] Validate response lengths and values; represent missing elevation explicitly and attach provenance.
- [x] Pass cancellation tokens through every upstream call and distinguish timeouts from caller cancellation.
- [x] Test batching boundaries, response/sample alignment, missing values, malformed responses, and cancellation using a fake HTTP handler.

Adapter behavior and verification: [docs/elevation.md](docs/elevation.md).

**Done when:** every timed route sample has either an attributed elevation or an explicit missing-elevation flag.

### Step 6 — Implement surface weather retrieval

- [x] Add weather provider interfaces and provider DTOs in `Weather.fs`.
- [x] Query temperature, apparent temperature, precipitation, precipitation probability, wind speed/direction, and gusts where supported.
- [x] Request sufficient surrounding forecast timestamps for every arrival, including interpolation at the last route point.
- [x] Normalize provider units and timestamps into domain types; retain accumulation periods and model metadata.
- [x] Reject journeys outside actual returned forecast coverage; do not silently clamp arrival times.
- [x] Test multiple-location responses, missing optional variables, timestamp alignment, unit conversion, and uncovered arrivals with saved fixtures.

Adapter behavior and verification: [docs/weather.md](docs/weather.md).

**Done when:** samples have normalized weather series covering their arrival times, or a clear coverage error.

### Step 7 — Match weather to the timed route

- [x] Implement scalar time interpolation in `Interpolation.fs`, including exact timestamp matches.
- [x] Convert wind direction and speed to vector components before interpolation, then convert back using the provider's meteorological direction convention.
- [x] Associate precipitation with its documented accumulation interval; retain that interval in the result and avoid presenting repeated samples as independent rainfall totals.
- [x] Select categorical values with a documented nearest-time rule and flag unavailable values.
- [x] Add `ForecastService.fs` to coordinate validation, sampling, elevation enrichment, weather retrieval, and interpolation.
- [x] Test scalar midpoint values, wind crossing 359°/1°, missing brackets, exact boundaries, and upstream error propagation.

Implementation details and verification: [docs/forecast-service.md](docs/forecast-service.md).

**Done when:** one service call produces a complete surface weather profile for a route and departure time.

### Step 8 — Expose and store forecast results

- [x] Add a bounded in-memory result store with opaque IDs, TTL expiry, and an injectable clock for tests.
- [x] Implement `POST /api/v1/route-forecasts` in `HttpHandlers.fs`; calculate synchronously, store the result, and return HTTP 201 with a `Location` header, result ID, and retrieval URLs.
- [x] Implement `GET /api/v1/route-forecasts/{id}` and return HTTP 404 for unknown or expired IDs.
- [x] Map typed failures to the ProblemDetails statuses defined above and propagate request cancellation.
- [x] Return a chart URL only once the SVG endpoint is implemented in the next step.
- [x] Add integration tests with fake providers for creation, retrieval, invalid input, expiry, and provider failures.

**Done when:** an HTTP client can create and retrieve a surface route forecast without live services during tests.

### Step 9 — Render the surface meteogram

- [x] Implement SVG generation in `Meteogram.fs` using the stored forecast result as the single data source.
- [x] Draw aligned temperature, precipitation, wind, and terrain panels with arrival-time and distance labels.
- [x] Handle constant-value ranges, missing data, short routes, and dense labels; escape all text included in SVG.
- [x] Implement `GET /api/v1/route-forecasts/{id}/meteogram.svg` with `image/svg+xml` content type.
- [x] Add units, model/source attribution, timezone, speed, and departure to the image.
- [x] Verify the SVG is well-formed and plotted values match the profile with automated tests.
- [x] Render a representative chart in headless Microsoft Edge and verify that legends and endpoint labels remain readable.

**Done when:** the API provides a usable surface meteogram for a timed route. This is the first usable release.

### Step 10 — Add the atmospheric vertical profile

- [x] Extend provider requests and domain responses with the pressure-level fields verified in step 2; fetch them only when `includeVerticalProfile` is true.
- [x] Choose and document a common altitude grid and height reference for cross-section output.
- [x] At each forecast time, mask below-terrain levels and interpolate valid bracketing levels onto the output grid; then interpolate in time to arrival.
- [x] Interpolate wind using vector components and preserve missing or unsupported levels without extrapolation.
- [x] Define partial-result behavior: if optional vertical data is unavailable, retain surface results with explicit warnings and gaps; never fabricate a vertical profile.
- [x] Add the altitude/temperature cross-section to the SVG, with terrain masking and optional cloud shading when supported.
- [x] Test vertical and temporal interpolation independently, height-reference conversion, below-ground masking, missing terrain, and surface-only requests.
- [x] Render a representative vertical-profile chart in headless Microsoft Edge and inspect cross-section, terrain mask, labels, and footer.

**Done when:** requesting a vertical profile returns altitude-resolved weather and a matching cross-section without changing surface forecast semantics.

### Step 11 — Add resource controls and resilience

- [x] Cache elevation separately from forecasts; include coordinates, provider/model, variables, elevation settings, and time range in relevant cache keys.
- [x] Bound cache storage and upstream concurrency; coalesce identical concurrent requests where practical.
- [x] Add bounded retries for transient failures, honoring Retry-After and each provider batch deadline; do not retry validation errors.
- [x] Enforce request body limits, vertex/sample limits, and API rate limits before expensive provider work.
- [x] Record request duration, provider duration, cache hits, and failure counts with correlation IDs; avoid logging entire submitted routes.
- [x] Test retry exhaustion, upstream throttling, cache expiry, concurrency limits, and cancellation.

**Done when:** large or repeated requests cannot bypass configured bounds, and provider failures terminate predictably.

### Step 12 — Document and verify the complete API

- [x] Publish an OpenAPI contract for the Giraffe endpoints, including JSON examples, units, errors, nullable fields, and SVG responses; validate it against integration tests.
- [x] Add a README with SDK prerequisites, configuration, startup commands, a POST/GET/SVG walkthrough, assumptions, and provider attribution.
- [x] Add an opt-in live-provider smoke test using a departure time within current forecast coverage; keep normal tests deterministic and offline.
- [x] Run `dotnet build` and `dotnet test`, then manually inspect one surface-only chart and one vertical-profile chart.
- [x] Document in-memory storage loss on restart and the need for shared storage before multi-instance deployment.

**Done when:** a new developer can run the API and reproduce the full route-to-meteogram flow using the documentation, with all automated checks passing.

### Follow-up work after the complete API

- [ ] Add GPX upload with explicit handling of supplied elevations and timestamps.
- [ ] Add OSM-based routing between waypoints through a separate routing provider adapter.
- [ ] Add breaks, variable speed, or slope-aware travel times as explicit alternatives to the constant-speed model.
- [ ] Add persistent/shared storage or background jobs if measured route sizes and response times require them.

### Step 13 — Build a Fable route-planning web app

- [x] Add a separate Fable client project under `src/WeatherApp.Client/` using F# and Elmish; keep map and browser APIs behind small client-side adapters and keep API domain logic on the server.
- [x] Add an interactive Leaflet map with an OpenStreetMap tile layer and visible attribution. Let users click to add ordered route positions, show the route as a polyline, and provide undo-last-point and clear-route actions. Explain that the drawn line is the supplied path and is not automatically snapped to roads or trails.
- [x] Add form inputs for departure date/time, an explicit timezone or UTC offset, average speed in km/h, and whether to request the optional vertical profile. Validate required values and at least two distinct route positions before enabling submission.
- [x] Convert map positions to a GeoJSON `LineString` in `[longitude, latitude]` order and submit the existing `POST /api/v1/route-forecasts` contract. Make the API base URL configurable; support same-origin production hosting and configure development CORS for the client origin.
- [x] Represent the forecast workflow explicitly in Elmish state: editing, submitting, ready, and failed. Prevent duplicate submissions, show API validation/provider errors accessibly, and handle expired or unavailable forecast results with a retry path.
- [x] On success, display route summary and forecast metadata, show the returned SVG meteogram from `meteogramUrl`, and provide a link to retrieve the JSON result. Preserve the drawn route and form values while displaying the result.
- [x] Add a light/dark color scheme using shared CSS custom properties. Follow the operating-system preference by default, provide an accessible manual toggle, persist the user's choice, and verify map tiles/controls, form states, errors, and chart surroundings in both themes.
- [x] Add client tests for input validation, timezone-to-ISO conversion, GeoJSON coordinate order, Elmish state transitions, API success/error handling, and theme preference. Add browser-level checks for drawing/submitting a route and showing its meteogram, using deterministic API responses.
- [x] Update the README with client prerequisites, startup instructions for both API and UI, map/provider attribution, configuration, browser workflow, and theme behavior; document development CORS and production same-origin setup.

**Done when:** a new user can draw an ordered route, enter departure time and constant speed, request a forecast, and view its meteogram in a responsive, accessible web app with working light and dark themes. Automated tests cover the client contract and the end-to-end browser flow without live weather-provider calls.

### Step 14 — Add independent atmospheric-profile fallbacks

- [x] Keep atmospheric provider selection independent of surface-weather selection and preserve the existing surface ECMWF failover behavior.
- [x] Try direct NOAA GFS GRIB2, DWD ICON Seamless through the configured Open-Meteo endpoint, then direct ECMWF IFS Open Data when earlier atmospheric sources fail or lack usable time coverage.
- [x] Use bounded reads, existing concurrency/cache controls, cancellation, explicit provider attribution, and no temporal extrapolation.
- [x] Add deterministic tests for pressure-level parsing, provider order, fallback coverage, and ECMWF index/range handling; capture representative NOAA, DWD, and ECMWF fields for decoder verification.
- [x] Document provider dependencies, limitations, attribution, and configuration; disable native-libaec-dependent ECMWF fallbacks in the Raspberry Pi Compose setup.
- [x] Run the Release test suite and validate the live ECMWF pressure-level field capture.

**Done when:** an unavailable or incomplete atmospheric source can fall back across different forecast models and services without changing surface-weather selection.

### Step 15 — Reduce meteogram generation latency

- [x] Keep nine-day endpoint atmospheric charts on the primary profile service and DWD, then try cache-only NOAA spatial reuse without network access; return the best partial coverage with explicit gaps instead of waiting on slow global fallbacks.
- [x] Use the full fallback chain for route arrival profiles, trying DWD before throttled NOAA and direct ECMWF.
- [x] Cache decoded NOAA GRIB fields separately from ECMWF byte-range data; default to 256 entries so 73 time steps for start, destination, and route regions can be reused during chart recreation, with a configurable maximum of 512.
- [x] Retain NOMADS' ten-second request spacing; keep variables and pressure levels bundled per forecast-hour file, and do not issue unsupported multi-hour or parallel fetches.
- [x] Document expected cold-cache latency, cache limits, fallback behavior, and the configuration needed to disable each provider.
- [x] Add timing metrics for each atmospheric fallback provider; keep live cold-versus-warm checks opt-in because they consume rate-limited provider quota.

**Done when:** optional endpoint charts cannot hold up route creation for a nine-day NOAA download, repeated NOAA requests reuse decoded fields, and route-arrival fallback behavior remains explicit and cancellable.

Recent client refinements:

- [x] Request exactly 91 evenly spaced route weather samples, including endpoints, so the meteogram time/distance axis uses a constant point count with fewer provider coordinates.
- [x] Display route length, save routes as GeoJSON, and import GPX tracks/routes or GeoJSON LineStrings/Features.
- [x] Adapt map controls, settings, route length, and layout for phone, tablet, and desktop widths.
- [x] Add enter/exit fullscreen controls for the map and meteogram, retain visible controls in fullscreen, and use the same system font stack for the app and generated SVG chart.
- [x] Start the local API and Fable/Vite client together with Docker Compose, with source-mounted client hot reload and documented local URLs.
- [x] Start route planning at the browser's current position when location is available, and preserve the manual-map fallback when unavailable or denied.
- [x] Plot the atmospheric cross-section with humidity contours, temperature and height contours, and pressure on a linear vertical axis.
- [x] Implement Leaflet map setup, route rendering, and location interactions in the F# `MapView` module; keep file parsing and download handling in a small JavaScript adapter.

## References

- Giraffe: https://giraffe.wiki/docs
- OSM elevation limitations: https://wiki.openstreetmap.org/wiki/Key:ele
- Elevation API: https://open-meteo.com/en/docs/elevation-api
- Forecast variables and pressure levels: https://open-meteo.com/en/docs
- Provider usage terms: https://open-meteo.com/en/terms
