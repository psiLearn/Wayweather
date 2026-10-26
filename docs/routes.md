# Route calculation (step 4)

`Route.create options request` returns `Result<Route.TimedRoute, Domain.AppError>` without HTTP, clocks, or provider access. Obtain immutable options using `Route.samplingOptions weatherApiOptions`. Results contain total horizontal distance, elapsed seconds, and ordered timed samples. Terrain elevations remain `None` in route output; pass the samples to the [elevation adapter](elevation.md) for enrichment.

## Geometry

Distances and interpolation use shortest great-circle arcs on a sphere of radius **6371.0088 km**. Longitude differences wrap across the antimeridian. This approximates WGS84 ellipsoidal geodesics; it excludes elevation, slope, road snapping, and breaks.

The independent distance test compares one equatorial degree with 111.319490793 km, derived from the WGS84 equatorial radius of 6378137 m documented by [GeographicLib](https://geographiclib.sourceforge.io/html/python/code.html). Its 0.13 km tolerance accommodates the spherical approximation for that reference case and is not a global accuracy guarantee.

Consecutive duplicates are removed for calculation, including equivalent +/-180 meridians and coincident poles. Non-consecutive returns and closed routes are retained. First and last samples preserve the client's exact endpoint representations.

Every nonzero original segment contributes to cumulative distance, including bends between samples. Samples lie on the original segment arcs. Retain the original geometry for display: joining reduced weather samples directly can cut across bends and must not be used to recalculate route length.

Antipodal or nearly antipodal endpoints (within 1e-10 radians of a half-circle) are rejected because the intended arc is ambiguous; provide an intermediate waypoint. Numerically degenerate segments are also rejected.

## Sampling

```text
maximumSpacingKm = min(maxDistanceKm, averageSpeedKmh * maxIntervalHours)
intervalCount = max(1, ceil(totalDistanceKm / maximumSpacingKm))
sampleCount = intervalCount + 1
```

Samples are distributed uniformly over cumulative distance, including both endpoints. Actual spacing can be smaller than the maximum. Defaults are 1 km, 15 minutes, 200 samples, and 10,000 input vertices. Short valid routes still have two samples. The sample cap is checked before allocating samples; results are never truncated.

## Timing and errors

Each arrival is departure UTC plus cumulative kilometres divided by speed, converted to seconds. Times round to the nearest .NET tick (100 ns, ties to even). The last arrival defines the returned duration. Extremely short or fast segments can share a rounded timestamp. Ten kilometres at five kilometres per hour takes two hours.

Invalid speed, coordinates, vertex/sample counts, settings, ambiguous segments, and unrepresentable arrival times produce typed `Validation` errors. Sampling limits are checked before timestamp range, so a very slow route can fail the sample cap first. Departure offsets normalize to UTC. No calculation depends on the current date or local timezone.

The standalone `Route.distance` helper expects valid coordinates; `Route.create` validates its input. Terrain enrichment is a separate adapter. The [weather adapter](weather.md) retrieves hourly series and checks arrival coverage, and the [forecast service](forecast-service.md) interpolates the series at each arrival. HTTP result retrieval is available through the [forecast API](contracts.md); chart rendering remains a later step.

## Verification

Run `dotnet test`. Route tests cover a reference distance, the two-hour timing example, bends, both sampling bounds, duplicates, closed routes, short routes, antimeridian crossings, equivalent pole/meridian points, endpoint preservation, sample caps, timestamp overflow, invalid inputs, antipodal segments, and deterministic results.
