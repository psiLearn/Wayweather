namespace WeatherApi

open System
open System.Globalization
open System.Net
open System.Net.Http
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Microsoft.Extensions.Options
open Domain

module Elevation =
    let private maximumCoordinatesPerRequest = 100

    type Provenance = {
        Provider: string
        Dataset: string
        VerticalReference: string
        RetrievedAtUtc: DateTimeOffset
        Attribution: string list
    }
    type EnrichedSample = {
        Sample: TimedSample
        Provenance: Provenance
        QualityFlags: QualityFlag list
    }
    type IElevationProvider =
        abstract Enrich: TimedSample list * CancellationToken -> Task<Result<EnrichedSample list, AppError>>

    let private unavailable () = ProviderUnavailable "Elevation provider returned an invalid or unsuccessful response."

    let private httpFailure (statusCode: HttpStatusCode) =
        if statusCode = enum<HttpStatusCode> 429 then
            ProviderUnavailable "Open-Meteo elevation service is rate limiting requests. Please wait a moment and retry."
        else
            unavailable ()

    let private parseResponse expectedCount (json: string) =
        try
            use document = JsonDocument.Parse json
            let mutable values = Unchecked.defaultof<JsonElement>
            if document.RootElement.ValueKind <> JsonValueKind.Object
               || not (document.RootElement.TryGetProperty("elevation", &values))
               || values.ValueKind <> JsonValueKind.Array || values.GetArrayLength() <> expectedCount then
                Error(unavailable ())
            else
                let parsed =
                    [ for value in values.EnumerateArray() do
                        let mutable number = 0.0
                        if value.ValueKind = JsonValueKind.Null then yield Ok None
                        elif value.ValueKind = JsonValueKind.Number && value.TryGetDouble(&number) && Double.IsFinite number then
                            yield Ok(Some(number * 1.0<m>))
                        else yield Error(unavailable ()) ]
                if parsed |> List.exists Result.isError then Error(unavailable ())
                else Ok(parsed |> List.choose (function Ok value -> Some value | _ -> None))
        with :? JsonException -> Error(unavailable ())

    let private requestUri (options: WeatherApiOptions) (samples: TimedSample list) =
        let coordinates (select: Position -> float) =
            samples |> List.map (fun sample -> (select sample.Position).ToString("R", CultureInfo.InvariantCulture)) |> String.concat ","
        let builder = UriBuilder(options.ElevationBaseUrl)
        let query =
            [
                "latitude=" + coordinates (fun position -> position.Latitude)
                "longitude=" + coordinates (fun position -> position.Longitude)
                if not (String.IsNullOrWhiteSpace options.ApiKey) then "apikey=" + Uri.EscapeDataString options.ApiKey
            ] |> String.concat "&"
        builder.Query <- if String.IsNullOrEmpty builder.Query then query else builder.Query.TrimStart('?') + "&" + query
        builder.Uri

    let private elevationSampleIndices sampleCount =
        if sampleCount <= maximumCoordinatesPerRequest then
            [ 0 .. sampleCount - 1 ]
        else
            [ 0 .. maximumCoordinatesPerRequest - 1 ]
            |> List.map (fun index ->
                float index * float (sampleCount - 1) / float (maximumCoordinatesPerRequest - 1)
                |> Math.Round
                |> int)

    let private interpolateElevation (samples: TimedSample array) (elevations: float<m> option array)
        (sampled: bool array) index =
        if sampled[index] then elevations[index]
        else
            let previousIndex = [ index - 1 .. -1 .. 0 ] |> List.tryFind (fun candidate -> sampled[candidate])
            let nextIndex = [ index + 1 .. samples.Length - 1 ] |> List.tryFind (fun candidate -> sampled[candidate])
            match previousIndex, nextIndex with
            | Some left, Some right ->
                match elevations[left], elevations[right] with
                | Some leftElevation, Some rightElevation ->
                    let distance = float (samples[right].Distance - samples[left].Distance)
                    if distance <= 0.0 then None
                    else
                        let fraction = float (samples[index].Distance - samples[left].Distance) / distance
                        Some((float leftElevation + (float rightElevation - float leftElevation) * fraction) * 1.0<m>)
                | _ -> None
            | _ -> None

    type OpenMeteoElevationProvider(client: HttpClient, configured: IOptions<WeatherApiOptions>, sharedGate: UpstreamGate, sharedCache: BoundedAsyncCache<Result<float<m> option list, AppError>>) =
        let options = configured.Value
        let activeGate = sharedGate
        let activeCache = sharedCache
        let fetchBatch samples (cancellationToken: CancellationToken) = task {
            let uri = requestUri options samples
            let cacheKey = "elevation|" + uri.AbsoluteUri
            let! cached: CacheValue<Result<float<m> option list, AppError>> =
                activeCache.GetOrAdd(cacheKey, cancellationToken, fun token -> task {
                    try
                        let started = Diagnostics.Stopwatch.StartNew()
                        try
                            return! Upstream.execute activeGate options client
                                (fun () -> new HttpRequestMessage(HttpMethod.Get, uri))
                                (fun response deadlineToken -> task {
                                    if not response.IsSuccessStatusCode then return Error(httpFailure response.StatusCode)
                                    else
                                        let! body = response.Content.ReadAsStringAsync(deadlineToken)
                                        return parseResponse samples.Length body
                                }) token
                        finally
                            Telemetry.providerDuration.Record started.Elapsed.TotalMilliseconds
                    with
                    | :? OperationCanceledException when cancellationToken.IsCancellationRequested -> return raise (OperationCanceledException(cancellationToken))
                    | :? OperationCanceledException -> return Error(ProviderTimeout "Elevation provider request timed out.")
                    | :? TimeoutException -> return Error(ProviderTimeout "Elevation provider request timed out.")
                    | :? HttpRequestException -> return Error(unavailable ()) })
            Telemetry.recordCache "elevation" (cached.Disposition <> CacheMiss)
            let result = cached.Value
            if Result.isError result then Telemetry.recordFailure "elevation"
            return result
        }

        new(client, configured) =
            OpenMeteoElevationProvider(client, configured,
                UpstreamGate configured.Value.MaxConcurrency,
                BoundedAsyncCache<Result<float<m> option list, AppError>>(configured.Value.MaxStoredResults, TimeSpan.FromMinutes(float configured.Value.ElevationCacheMinutes), (fun () -> DateTimeOffset.UtcNow), Result.isOk))

        interface IElevationProvider with
            member _.Enrich(samples, cancellationToken) = task {
                cancellationToken.ThrowIfCancellationRequested()
                if options.ElevationBatchSize < 1 || options.ElevationBatchSize > 100 || not (Configuration.validRequestTimeout options.RequestTimeoutSeconds) then
                    return Error(Validation [{ Field = "elevation"; Message = "Invalid elevation batch size or timeout." }])
                elif samples |> List.exists (fun sample ->
                    not (Double.IsFinite sample.Position.Latitude && Double.IsFinite sample.Position.Longitude)
                    || abs sample.Position.Latitude > 90.0 || abs sample.Position.Longitude > 180.0) then
                    return Error(Validation [{ Field = "path.coordinates"; Message = "Invalid elevation coordinates." }])
                else
                    let output = ResizeArray<EnrichedSample>()
                    let mutable failure = None
                    let sampleArray = samples |> List.toArray
                    let sampledIndices = elevationSampleIndices sampleArray.Length |> List.toArray
                    let requestedSamples = sampledIndices |> Array.map (fun index -> sampleArray[index]) |> Array.toList
                    let elevationValues = Array.create sampleArray.Length None
                    let sampled = Array.create sampleArray.Length false
                    let mutable requestedOffset = 0
                    for batch in List.chunkBySize options.ElevationBatchSize requestedSamples do
                        if failure.IsNone then
                            cancellationToken.ThrowIfCancellationRequested()
                            let! result = fetchBatch batch cancellationToken
                            match result with
                            | Error issue -> failure <- Some issue
                            | Ok values ->
                                for elevation in values do
                                    match sampledIndices |> Array.tryItem requestedOffset with
                                    | Some sampleIndex ->
                                        elevationValues[sampleIndex] <- elevation
                                        sampled[sampleIndex] <- true
                                        requestedOffset <- requestedOffset + 1
                                    | None -> failure <- Some(ProviderUnavailable "Elevation provider returned more values than requested.")
                    if failure.IsNone then
                        let provenance = {
                            Provider = "Open-Meteo"
                            Dataset = "Copernicus DEM GLO-90 (2021)"
                            VerticalReference = "EGM2008"
                            RetrievedAtUtc = DateTimeOffset.UtcNow
                            Attribution = [ "Open-Meteo"; "Copernicus DEM" ]
                        }
                        for index, sample in Array.indexed sampleArray do
                            let elevation = interpolateElevation sampleArray elevationValues sampled index
                            output.Add {
                                Sample = { sample with TerrainElevation = elevation }
                                Provenance = provenance
                                QualityFlags =
                                    if elevation.IsNone then [MissingElevation]
                                    elif sampled[index] then []
                                    else [InterpolatedElevation]
                            }
                    cancellationToken.ThrowIfCancellationRequested()
                    match failure with
                    | Some issue -> return Error issue
                    | None -> return Ok(List.ofSeq output)
            }
