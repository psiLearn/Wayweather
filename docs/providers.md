# Provider verification and decisions

Reviewed on 2026-11-16. This records the step-2 integration spike and subsequent provider checks. The [elevation adapter](elevation.md) is implemented in step 5; the [surface weather adapter](weather.md) is implemented in step 6; pressure-level retrieval and interpolation are implemented in step 10 and documented in [vertical profiles](vertical-profiles.md).

## Selected providers

Use Open-Meteo `/v1/elevation` for terrain and `/v1/forecast?models=gfs_global` for the initial surface and vertical weather implementation. Pin the requested model instead of relying on automatic model selection. This choice establishes a reproducible provider contract, not a claim of optimal local forecast accuracy.

Open-Meteo remains the default weather provider. With `WeatherApi:EcmwfFallbackEnabled` true (the default), a transient unavailable/timeout switches only the current surface forecast request to ECMWF. The API can also select ECMWF directly with `WeatherApi:WeatherService=EcmwfOpenData`. The provider is transient, so failover state does not leak across requests. The adapter reads ECMWF's public JSON-lines indexes and byte ranges, and its GRIB2 decoder handles CCSDS/AEC template 5.42 through the BSD-licensed Libaec binding to native libaec. Captured IFS surface fields verify 2 m temperature, 10 m u/v wind, 10 m gusts, and total precipitation; indexed snowfall water-equivalent is also used when available. Pressure-level retrieval supports temperature, relative humidity, geopotential height, and wind from IFS Open Data. The ECMWF adapter does not provide apparent temperature, precipitation probability, or WMO codes. See ECMWF's [file naming and formats](https://confluence.ecmwf.int/spaces/DAC/pages/738041084/ECMWF+open+data+file+naming+and+formats), [field index and byte-range documentation](https://confluence.ecmwf.int/pages/viewpage.action?pageId=293724247), and [available forecast steps and parameters](https://www.ecmwf.int/en/forecasts/datasets/open-data). ECMWF lists global GRIB2 pressure-level fields, including temperature, relative humidity, geopotential height, and wind, at the available [pressure levels](https://confluence.ecmwf.int/spaces/DAC/pages/272310539/ECMWF+open+data+real-time+forecasts+from+IFS+and+AIFS). ECMWF Open Data is available under CC-BY-4.0 and requires attribution.

Atmospheric profiles for route arrival times use Open-Meteo's configured model first, then DWD ICON Seamless through Open-Meteo's forecast API, direct NOAA GFS GRIB2 through the NOMADS filter endpoint, and finally direct ECMWF IFS Open Data if earlier sources fail or return no usable profile. Nine-day endpoint charts use the configured primary provider and DWD, then inspect NOAA's cache without network access. They keep the best available partial profile with explicit gaps rather than waiting for slow NOAA or direct ECMWF fallbacks. Cached route-region fields can serve an endpoint when the grid includes that position and the same NOAA run and forecast time; endpoint charts never issue NOAA requests just to warm the cache. When ECMWF is selected for surface weather, the fast endpoint-chart path uses DWD plus this cache-only NOAA lookup. Configure `WeatherApi:NoaaGfsEnabled`, `WeatherApi:NoaaGfsFilterUrl`, `WeatherApi:NoaaGfsCacheEntries`, `WeatherApi:DwdIconFallbackEnabled`, and `WeatherApi:EcmwfVerticalFallbackEnabled`; all three fallback providers are enabled by default. The NOAA adapter requests temperature, relative humidity, geopotential height, U/V wind, and cloud cover at 1000, 925, 850, 700, 500, and 300 hPa on GFS's 0.25-degree grid. It uses 3-hour forecast steps through 384 hours, a one-degree padded route bounding box, bounded response reads, the shared concurrency gate, a separate bounded cache of decoded GRIB fields (256 entries by default, with a configurable maximum of 512), and a 10-second request gate as advised by NOMADS. A nine-day window spans 73 forecast steps at three-hour cadence, so 256 entries can retain the time-step fields for start, destination, and route regions. Matching cached fields can then be reused while recreating charts without extra NOAA requests. This is a separate data endpoint but the same GFS model already used by default through Open-Meteo. [NOAA NOMADS](https://nomads.ncep.noaa.gov/) publishes GFS 0.25-degree GRIB products and documents [GRIB filter access](https://nomads.ncep.noaa.gov/info.php?page=gribfilter).

The live NOAA smoke check used the published 2026-11-10 12Z GFS `f012` file for a small Berlin-area region. NOMADS returned 36 fields (six variables at six pressure levels), which decoded and sampled with the app's GRIB2 parser; the captured response is `tests/WeatherApi.Tests/Fixtures/noaa-gfs-subregion.grib2`. This verifies one cycle, forecast step, and region only. The filter handles one forecast file per request, so a long route window may require many calls; the required ten-second spacing can make this fallback slow. A single published file is not evidence that every forecast window or variable will be available.

DWD ICON Seamless is requested with `models=dwd_icon_seamless`. It is model-diverse from GFS, and the Open-Meteo service samples DWD pressure-level products into the app's existing JSON contract. Open-Meteo documents pressure-level temperature, humidity, wind, cloud cover, and geopotential height for its [DWD ICON API](https://open-meteo.com/en/docs/dwd-api); the current raw [DWD ICON-EU feed](https://opendata.dwd.de/weather/nwp/v1/m/icon-eu/) uses the triangular grid described in [DWD's GRIB notes](https://www.dwd.de/DE/leistungen/opendata/help/modelle/grib2_erlaeuterungen.pdf?__blob=publicationFile&v=1). This adapter keeps the app independent of that raw grid encoding. The DWD model is served by Open-Meteo's forecast API, however, so it does not provide vendor-level failover if that API itself is unavailable; direct NOAA and ECMWF provide the independent endpoints. DWD ICON coverage and forecast horizon vary by region and selected component, so the adapter accepts only returned times and never extrapolates. The live smoke fixture `tests/WeatherApi.Tests/Fixtures/dwd-icon-pressure-levels.json` records a 2026-11-10 Berlin response with all six pressure levels.

The final atmospheric fallback reads IFS pressure fields directly from ECMWF Open Data indexes and GRIB files. It requests temperature (`t`), relative humidity (`r`), geopotential height (`gh`), and U/V wind at the same six pressure levels, then bilinearly samples each regular global grid. ECMWF publishes steps every three hours through 144 hours and every six hours later on 00/12 UTC runs; returned fields are interpolated by the existing route forecast service, without extrapolation. Each field is retrieved as an indexed byte range and successful fields share the bounded GRIB cache. Captured 850 hPa fields for all five variables from the 2026-11-16 12Z run decode with the app's GRIB parser and are listed in `Fixtures/ecmwf-manifest.json`. This source is independent of Open-Meteo and NOAA endpoints, but request-heavy for long windows. `WeatherApi:EcmwfVerticalFallbackEnabled` disables it without changing surface selection. Output must retain ECMWF Open Data / IFS attribution under CC-BY-4.0.

The elevation service uses Copernicus GLO-90 (2021 release), with 90 m resolution and at most 100 positions per request. Elevations are metres. [Elevation API documentation](https://open-meteo.com/en/docs/elevation-api).

Copernicus DEM uses EGM2008 heights and is a digital surface model: vegetation and structures can influence heights. It is not a surveyed trail surface. [Copernicus dataset description](https://dataspace.copernicus.eu/explore-data/data-collections/copernicus-contributing-missions/collections-description/COP-DEM).

GFS has global coverage and a documented forecast horizon up to 16 days; pressure fields have roughly 25 km resolution. Native time spacing becomes coarser later in the forecast. Hourly API output must not be interpreted as independent hourly model predictions. Precipitation is the preceding hour's accumulation; probability is an ensemble-derived product. Surface elevation is used for downscaling. The application defaults to a conservative 14-day `WeatherApi:ForecastHorizonDays` and validates it between 9 and 14 days, below the documented maxima of the configured providers. Route destination arrivals beyond this limit are rejected before any provider requests. [GFS documentation](https://open-meteo.com/en/docs/gfs-api).

## Recorded live results

Fixtures are in `tests/WeatherApi.Tests/Fixtures/`. `manifest.json` records exact request URLs, UTC capture times, model selection, public landmark coordinates, and the tested pressure levels. Responses retain provider values and metadata; only JSON formatting changed. No credentials or personal routes were submitted.

| Requested position | Elevation returned | Forecast grid position returned |
| --- | --- | --- |
| Berlin: 52.52, 13.405 | 37 m | 52.54149, 13.359375 |
| Zugspitze area: 47.421, 10.985 | 2924 m | 47.386917, 11.015625 |

These are sampled coordinate elevations, not exact summit or city reference elevations. Preserve the requested route coordinates separately from the returned forecast grid coordinates.

- `elevation.json`: two ordered elevation values.
- `surface.json`: two location responses, each with three timestamps and temperature, apparent temperature, precipitation, precipitation probability, wind speed/direction, and gusts.
- `pressure-levels.json`: two locations, three timestamps, and temperature, relative humidity, wind speed/direction, geopotential height, and cloud cover at **1000, 925, 850, 700, 500, and 300 hPa**. These are the verified initial levels, not an exhaustive list of provider capabilities.

Both forecasts cover 2026-10-20 21:00â€“23:00 UTC. Timestamps lack a trailing `Z`, but `utc_offset_seconds` is zero and timezone is GMT. Parse them explicitly as UTC, never as local machine time. Returned units are Celsius, m/s, degrees, mm, percent, and metres as appropriate.

No null weather values occurred in these captures. That does not guarantee future availability: adapters must retain nullable values, validate array lengths, and avoid interpolation across missing brackets. Cloud data was present at every requested level; make shading optional when missing.

The mountain response contains an 850 hPa height of 1440 m despite terrain at 2924 m. Therefore non-null pressure data is not proof that a level is above ground. The renderer and interpolator must mask it.

Responses include grid coordinates, elevation, timezone, units, and generation duration, but no explicit model-run initialization timestamp. Record the requested `gfs_global` model and retrieval timestamp separately; `generationtime_ms` is processing duration, not forecast age. Probability provenance should remain identified as ensemble-derived rather than attributed solely to the deterministic model.

The three-hour request verifies near-term availability only. The full horizon is documented, not live-tested here. Check actual returned time coverage for each journey; no implicit extrapolation. Surface and vertical calls may cross a model update, so these fixtures do not establish run-level consistency.

## Height-reference decision

Keep three concepts distinct: terrain height above EGM2008, atmospheric geopotential height, and GPS ellipsoid altitude. The API's geopotential-height values are already in metres; do not divide them by gravity again.

For the initial cross-section, adopt an explicit spherical-Earth approximation:

```text
R = 6,371,000 metres
H = provider geopotential height in metres
z = R * H / (R - H)
```

Use `z` as approximate geometric altitude for vertical interpolation and compare it with the terrain elevation, treating their mean-sea-level origins as approximately coincident. Require finite values and `H < R`. At H = 3000 m, the correction is about 1.4 m; at H = 10000 m, about 15.7 m. The conversion form is described by [ECMWF](https://confluence.ecmwf.int/pages/viewpage.action?pageId=226496719); applying it here is our modeling approximation, not a provider guarantee of datum equivalence.

This does not perform an EGM2008 geoid transformation or account for latitude-dependent gravity. Record `heightReferenceApproximation = spherical-earth-msl` on derived profiles. Mask levels at or below terrain; if terrain is missing, do not claim a valid above-ground profile. Never mix GPS ellipsoid heights into this comparison without a geoid conversion. Mountain-scale weather and DEM uncertainties remain beyond this approximation.

## Reproduction and use

From the repository root, explicitly refresh the live fixtures with:

```powershell
./scripts/Capture-ProviderFixtures.ps1
```

This performs three public API calls and overwrites the four fixture/manifest files only after checking both locations, array lengths, exact expected units, valid UTC timestamps increasing at one-hour intervals, and at least one non-null value per requested series. Request coordinates and model selection are defined once and reused in the URLs and manifest. Forecast times and values change on refresh; review the results and update the observations above. Normal `dotnet test` does not run this script or access Open-Meteo. These are capture artifacts for later adapter tests, not production code or a guarantee of every forecast value.

Validate the saved response files against the script's current expectations without network access or overwriting files:

```powershell
./scripts/Capture-ProviderFixtures.ps1 -ValidateOnly
```

This checks response contents only; it does not verify manifest provenance or current provider availability.

Use separate provider limits for elevation and weather; the 100-coordinate elevation limit is not assumed to be a weather limit. Only two-location weather batching was exercised.

Credit Open-Meteo, NOAA GFS (and ensemble products where used), and Copernicus DEM in downstream output. The free API is restricted to non-commercial use; configure an appropriate paid endpoint for commercial deployment. Check current [terms](https://open-meteo.com/en/terms) and [attribution requirements](https://open-meteo.com/en/licence) before deployment.
