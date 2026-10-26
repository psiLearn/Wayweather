# Terrain enrichment (step 5)

`Elevation.IElevationProvider.Enrich(samples, cancellationToken)` returns a task containing `Result<EnrichedSample list, AppError>`. The host registers `OpenMeteoElevationProvider` as a typed HttpClient adapter. It is ready for later forecast orchestration; no forecast HTTP endpoint is exposed yet.

## Behavior

- Input is an ordered list of `Domain.TimedSample` values, such as `Route.create` output.
- Requests use the configured elevation endpoint, API key, and batch size (1–100; default 100). Coordinates use invariant decimal formatting. Batches execute sequentially, preserving input order, including repeated positions.
- Empty input returns an empty successful result without an HTTP request. Invalid coordinates or batch/timeout settings produce a validation error.
- A successful response must contain an `elevation` array with exactly one number or null per requested position. Nonfinite numbers, numeric strings, incorrect shapes/counts, and malformed JSON are provider errors. Negative heights and zero are valid.
- Each enriched sample retains its position, distance, and arrival time. Existing elevation is replaced with the provider result. Null produces `None` and an explicit `MissingElevation` flag, never a zero-height fallback.
- Each sample includes Open-Meteo/Copernicus GLO-90 (2021) provenance, EGM2008 vertical reference, attribution, and a UTC retrieval timestamp shared within its batch. See [provider verification](providers.md) for dataset limitations. Custom URLs must serve this same Open-Meteo elevation contract and dataset; provenance is not inferred from arbitrary endpoints.
- Any failed batch returns an error for the entire call and prevents further requests. Partial accumulated samples are not returned as a successful result.

## Cancellation and errors

The caller token flows through request sending and body reading. Caller cancellation is propagated as `OperationCanceledException` with the caller token, including cancellation before work starts. It is not mapped to `ProviderTimeout`.

`RequestTimeoutSeconds` accepts 1–4,294,967 seconds, the whole-second range supported by the cancellation timer. Startup and adapter validation reject values outside this range before sending requests. It applies separately to each batch, including body reading. A deadline or HttpClient timeout yields `ProviderTimeout`; HTTP failures, malformed responses, and transport failures yield `ProviderUnavailable`. Provider response bodies and exception text are not copied into these error messages. The configured HttpClient has no independent timeout because the adapter owns the per-batch deadline. There is no overall multi-batch deadline yet; callers can impose one through their token.

Cache lifetimes, retries, and parallel request controls are reserved for step 11. This adapter performs sequential uncached requests. Do not log authenticated request URLs; API keys are query parameters required by the provider contract.

## Verification

`dotnet test` exercises fake HTTP handlers only: batching at 0/1/100/101 samples, outgoing coordinate values/order and sample alignment, missing/negative/zero heights, malformed JSON, count/type errors, nonfinite values, stopping on provider failure, cancellation and timeout during both request sending and response-body reading, supported/unsupported timeout boundaries, and dependency-injection registration. No live provider requests are made by these tests.
