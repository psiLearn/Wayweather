# Surface forecast interpolation and orchestration (step 7)

`ForecastService.create env request cancellationToken` validates the configured request limits, creates a timed route, enriches its samples with terrain elevation, retrieves surface weather and returns a `Domain.Forecast`. The production `ForecastService.Environment` is composed by dependency injection. Its small provider and clock capabilities can be substituted independently in tests. The [HTTP API](contracts.md) stores successful forecasts in the bounded in-memory result store and maps typed failures to ProblemDetails.

## Interpolation rules

- Temperature, apparent temperature, precipitation probability, and wind gusts use linear interpolation between adjacent hourly values. An exact timestamp uses that observation as-is. A missing observation at either required bracket produces `None`; the service adds `MissingWeather`. Temperature is required to build a forecast sample, so missing temperature coverage is an error.
- Wind speed and direction are converted to east/north vector components using the meteorological direction convention (direction from which wind blows). The components are interpolated independently, then converted to speed and a normalized direction in [0°, 360°). A near-zero resulting speed has no direction. Missing speed or direction at either bracket leaves both interpolated values absent.
- The categorical WMO weather code is selected from the nearest forecast hour; a tie selects the earlier hour. A missing code at the selected hour remains absent and adds `MissingWeather`.
- Precipitation is an accumulation, not an instantaneous scalar. For a route arrival inside an hourly accumulation period, the period and amount are associated with that arrival and both interval boundaries remain on the sample. At a period end, the period just completed is selected. When multiple route samples refer to the same interval, consumers must treat them as one interval total rather than sum them as independent rainfall amounts.
- Values outside available brackets remain absent; the service does not extrapolate. The weather adapter already rejects arrivals without temperature coverage.

## Service behavior

The pipeline uses route output order and preserves the enriched sample on every result. It verifies that the weather provider returns one series for each requested sample in the same order. Elevation and weather provider failures stop the pipeline and propagate their typed `AppError`; partial forecasts are not returned. Cancellation flows to both providers and is checked between provider stages.

Requests with `includeVerticalProfile: true` receive a validation error until the pressure-level provider and interpolation are implemented in step 10. The service does not return an incomplete profile as if it had fulfilled that option.

Forecast metadata combines the selected model and retrieval metadata with elevation dataset, vertical reference, and attribution. Expiration uses the configured result TTL and an injectable UTC clock. Vertical profiles remain absent; pressure-level data is handled in step 10.

## Verification

`dotnet test -c Release` includes offline tests for exact timestamps, scalar midpoints, missing optional brackets, wind direction crossing 359°/1°, precipitation accumulation intervals, categorical nearest-time selection and ties, successful orchestration, configured expiry, cancellation, and elevation/weather error propagation.
