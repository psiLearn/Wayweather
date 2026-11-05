# Provider verification and decisions

Verified on 2026-10-20. This records the step-2 integration spike. The [elevation adapter](elevation.md) is implemented in step 5; the [surface weather adapter](weather.md) is implemented in step 6; pressure-level retrieval and interpolation are implemented in step 10 and documented in [vertical profiles](vertical-profiles.md).

## Selected providers

Use Open-Meteo `/v1/elevation` for terrain and `/v1/forecast?models=gfs_global` for the initial surface and vertical weather implementation. Pin the requested model instead of relying on automatic model selection. This choice establishes a reproducible provider contract, not a claim of optimal local forecast accuracy.

Open-Meteo remains the default weather provider. With `WeatherApi:EcmwfFallbackEnabled` true (the default), a transient unavailable/timeout switches only the current forecast request to ECMWF. The API can also select ECMWF directly with `WeatherApi:WeatherService=EcmwfOpenData`. The provider is transient, so failover state does not leak across requests. The adapter reads ECMWF's public JSON-lines indexes and byte ranges, and its GRIB2 decoder handles CCSDS/AEC template 5.42 through the BSD-licensed Libaec binding to native libaec. Captured IFS fields verify 2 m temperature, 10 m u/v wind, 10 m gusts, and total precipitation. Pressure-level profiles and derived apparent temperature, precipitation probability, and WMO codes are unavailable. See ECMWF's [file naming and formats](https://confluence.ecmwf.int/spaces/DAC/pages/738041084/ECMWF+open+data+file+naming+and+formats), [field index and byte-range documentation](https://confluence.ecmwf.int/pages/viewpage.action?pageId=293724247), and [available forecast steps and parameters](https://www.ecmwf.int/en/forecasts/datasets/open-data). ECMWF Open Data is available under CC-BY-4.0 and requires attribution.

The elevation service uses Copernicus GLO-90 (2021 release), with 90 m resolution and at most 100 positions per request. Elevations are metres. [Elevation API documentation](https://open-meteo.com/en/docs/elevation-api).

Copernicus DEM uses EGM2008 heights and is a digital surface model: vegetation and structures can influence heights. It is not a surveyed trail surface. [Copernicus dataset description](https://dataspace.copernicus.eu/explore-data/data-collections/copernicus-contributing-missions/collections-description/COP-DEM).

GFS has global coverage and a documented forecast horizon up to 16 days; pressure fields have roughly 25 km resolution. Native time spacing becomes coarser later in the forecast. Hourly API output must not be interpreted as independent hourly model predictions. Precipitation is the preceding hour's accumulation; probability is an ensemble-derived product. Surface elevation is used for downscaling. [GFS documentation](https://open-meteo.com/en/docs/gfs-api).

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
