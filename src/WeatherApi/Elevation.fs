namespace WeatherApi

open System
open System.Globalization
open System.Net.Http
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Microsoft.Extensions.Options
open Domain

module Elevation =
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

    type OpenMeteoElevationProvider(client: HttpClient, configured: IOptions<WeatherApiOptions>) =
        let options = configured.Value

        let fetchBatch samples (cancellationToken: CancellationToken) = task {
            use deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
            deadline.CancelAfter(TimeSpan.FromSeconds(float options.RequestTimeoutSeconds))
            try
                use request = new HttpRequestMessage(HttpMethod.Get, requestUri options samples)
                use! response = client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token)
                if not response.IsSuccessStatusCode then return Error(unavailable ())
                else
                    let! body = response.Content.ReadAsStringAsync(deadline.Token)
                    deadline.Token.ThrowIfCancellationRequested()
                    return parseResponse samples.Length body
            with
            | :? OperationCanceledException when cancellationToken.IsCancellationRequested ->
                return raise (OperationCanceledException(cancellationToken))
            | :? OperationCanceledException -> return Error(ProviderTimeout "Elevation provider request timed out.")
            | :? HttpRequestException -> return Error(ProviderUnavailable "Elevation provider could not be reached.")
        }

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
                    for batch in List.chunkBySize options.ElevationBatchSize samples do
                        if failure.IsNone then
                            cancellationToken.ThrowIfCancellationRequested()
                            let! result = fetchBatch batch cancellationToken
                            match result with
                            | Error issue -> failure <- Some issue
                            | Ok elevations ->
                                let provenance = {
                                    Provider = "Open-Meteo"
                                    Dataset = "Copernicus DEM GLO-90 (2021)"
                                    VerticalReference = "EGM2008"
                                    RetrievedAtUtc = DateTimeOffset.UtcNow
                                    Attribution = [ "Open-Meteo"; "Copernicus DEM" ]
                                }
                                for sample, elevation in List.zip batch elevations do
                                    output.Add {
                                        Sample = { sample with TerrainElevation = elevation }
                                        Provenance = provenance
                                        QualityFlags = if elevation.IsNone then [MissingElevation] else []
                                    }
                    cancellationToken.ThrowIfCancellationRequested()
                    match failure with
                    | Some issue -> return Error issue
                    | None -> return Ok(List.ofSeq output)
            }
