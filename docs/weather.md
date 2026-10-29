# Surface and vertical weather retrieval (steps 6 and 10)

`Weather.IWeatherProvider.GetSurface(samples, cancellationToken)` retrieves normalized surface series for timed route samples. `GetSurfaceWindow(samples, startUtc, endUtc, cancellationToken)` retrieves the endpoint time series used by the start and destination nine-day charts. The host registers a typed `OpenMeteoWeatherProvider`. The [forecast service](forecast-service.md) interpolates observations at route arrival times; the resulting surface profile is available through the [POST/GET forecast API](contracts.md).

## Requests and coverage

Requests use `ForecastBaseUrl`, `WeatherModel`, `ForecastBatchSize`, `ApiKey`, and the shared timeout limits. Batches run sequentially in input order. Empty input makes no request. Invalid settings or coordinates produce validation errors before network access.

`GetVertical(samples, cancellationToken)` is invoked only when the API request sets `includeVerticalProfile` to true. It requests the six provider-verified pressure levels documented in [vertical profiles](vertical-profiles.md), using the same model, sample order, time range, units, batching, and timeout rules. Missing pressure columns and null values are retained as gaps; malformed arrays or unsupported units fail the optional vertical fetch. The forecast service treats a vertical fetch failure as optional and preserves the successful surface result with `verticalProfileUnavailable` flags.

Route-weather batches request from the earliest arrival rounded down to the hour through one hour after the latest arrival's hour. Endpoint-window requests request the supplied UTC range rounded outward to complete forecast hours. Coordinates remain in input order. Requests specify UTC, Celsius, m/s, and mm. When every sample in a batch has terrain elevation, those heights are sent for downscaling. Otherwise the elevation parameter is omitted and the provider's default DEM applies to the entire batch; returned forecast elevation is preserved separately from route terrain.

The requested variables are temperature, apparent temperature, precipitation, precipitation probability, wind speed, direction, gusts, and the optional categorical WMO weather code. The selected model must support the requested variable names. GFS global is the verified default. Provider semantics for request time ranges, elevation downscaling, and hourly fields are documented in the [Open-Meteo API](https://open-meteo.com/en/docs/gfs-api).

A successful `SurfaceSeries` has a private representation and can only be created after validating arrival coverage. Its `Sample`, `Hours`, and `Metadata` members expose immutable domain values. Open-Meteo responses can use one-hour or three-hour cadence, depending on the model and requested range. A route sample needs either a temperature value exactly at arrival or two adjacent returned observations bracketing arrival. Null temperature at a required bracket or an arrival outside the returned series produces `MissingCoverage`. Values are never clamped or extrapolated.

This check uses actual response data rather than assuming a fixed model horizon. An upstream HTTP rejection, including a rejected date range, is `ProviderUnavailable`; the adapter does not guess its cause from an error string. It does not consult wall-clock time to classify historical fixtures or silently substitute an archive provider.

## Parsing and normalization

Single-location JSON objects and multiple-location arrays are accepted. Location count must match the request; supplied `location_id` values must match zero-based batch order. Responses without IDs rely on the provider's positional ordering. Returned grid coordinates do not replace requested route positions.

Timestamps must use ISO 8601 minute precision, a zero UTC offset, and an ordered sequence with one-hour or three-hour intervals. Arrays must align with those timestamps. An absent optional measurement column becomes `None` at each time; explicit null measurements remain `None`. Temperature is required. Missing units on a present column, unknown units, nonfinite values, malformed JSON, and incorrect shapes are provider errors.

Normalization supports Celsius/Fahrenheit, m/s/km/h/mph/knots, mm/inches, percentages, and degree directions. Output uses Celsius, m/s, mm, percent, and degrees. No wind or temporal interpolation occurs here. Precipitation retains the interval between the current and preceding returned observations (one or three hours); the first observation uses the preceding hour because no prior returned value is available. Absent precipitation has no interval. Probability remains an ensemble-derived value rather than a rainfall amount.

Metadata includes the configured model, retrieval UTC time, returned grid position, forecast elevation, and attribution. Model-run time remains `None` because these responses do not provide it. Forecast elevation describes the provider's downscaling elevation, not necessarily the native grid terrain. Attribution names GFS/GEFS for the verified default; alternative model configuration uses a generic model label and needs provider-specific attribution review.

## Failures and cancellation

Caller cancellation propagates as `OperationCanceledException`; request deadlines become `ProviderTimeout`. The token is passed to both sending and body reading. HTTP and transport failures become `ProviderUnavailable`. A failed batch aborts the operation without exposing partial success. Credentials and raw provider error bodies are not included in typed errors.

Timeouts apply per batch and cover concurrency-gate waiting, retries, response headers, and body reading. An overall operation deadline can be supplied through the caller token. Successful parsed batch responses use a bounded process-local TTL cache keyed by the complete request URI, model, and requested fields; failed HTTP, transport, or parsing results are not cached. Identical concurrent requests are coalesced. Transient HTTP 408, 429, and 5xx responses use bounded retries with `Retry-After` support, constrained by the per-batch deadline. A shared concurrency gate bounds upstream calls. The HTTP boundary maps typed provider failures to ProblemDetails.

## Verification

`dotnet test -c Release` runs the normal suite plus fixture-based weather tests. The saved surface and pressure-level fixtures are copied to the test output directory. Tests cover multiple and single locations, request coordinates and forecast range, ordering, missing optional columns, null temperature brackets, exact endpoint coverage, out-of-range arrivals, timestamp alignment, unit conversion, malformed response structure, cancellation, HTTP failure, cache reuse, empty input, vertical field selection and parsing, and host registration. No live calls or fixture refreshes are performed.
