namespace WeatherApi

open System
open System.Collections.Generic
open System.Globalization
open System.Net.Http
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Microsoft.Extensions.Options
open Domain

module Weather =
    type HourlyWeather = { TimeUtc: DateTimeOffset; Weather: SurfaceWeather }
    type Metadata = {
        Provider: string
        Model: string
        RetrievedAtUtc: DateTimeOffset
        ModelRunUtc: DateTimeOffset option
        GridPosition: Position
        ForecastElevation: float<m> option
        Attribution: string list
    }
    /// Only the provider parser can construct a series with verified arrival coverage.
    type SurfaceSeries = private {
        RouteSample: TimedSample
        Values: HourlyWeather list
        Source: Metadata
    } with
        member this.Sample = this.RouteSample
        member this.Hours = this.Values
        member this.Metadata = this.Source

    type IWeatherProvider =
        abstract GetSurface: TimedSample list * CancellationToken -> Task<Result<SurfaceSeries list, AppError>>

    [<CLIMutable>]
    type LocationDto = {
        latitude: Nullable<float>
        longitude: Nullable<float>
        elevation: Nullable<float>
        location_id: Nullable<int>
        utc_offset_seconds: Nullable<int>
        hourly_units: Dictionary<string, string>
        hourly: Dictionary<string, JsonElement>
    }

    let private fields = [
        "temperature_2m"; "apparent_temperature"; "precipitation"; "precipitation_probability"
        "wind_speed_10m"; "wind_direction_10m"; "wind_gusts_10m"; "weather_code"
    ]
    let private bad message = Error(ProviderUnavailable ("Weather response: " + message))
    let private traverse parse values =
        List.fold (fun state value ->
            match state, parse value with
            | Ok accumulated, Ok parsed -> Ok(parsed :: accumulated)
            | Error issue, _ | _, Error issue -> Error issue) (Ok []) values
        |> Result.map List.rev

    let private lookup key (values: Dictionary<string, 'a>) =
        if isNull values then None
        else match values.TryGetValue key with true, value -> Some value | _ -> None

    let private conversion field unitName =
        match field, unitName with
        | ("temperature_2m" | "apparent_temperature"), "°C" -> Ok id
        | ("temperature_2m" | "apparent_temperature"), "°F" -> Ok(fun value -> (value - 32.0) / 1.8)
        | "precipitation", "mm" -> Ok id
        | "precipitation", "inch" -> Ok(fun value -> value * 25.4)
        | "precipitation_probability", "%" | "wind_direction_10m", "°" -> Ok id
        | "weather_code", "wmo code" -> Ok id
        | ("wind_speed_10m" | "wind_gusts_10m"), "m/s" -> Ok id
        | ("wind_speed_10m" | "wind_gusts_10m"), "km/h" -> Ok(fun value -> value / 3.6)
        | ("wind_speed_10m" | "wind_gusts_10m"), "mph" -> Ok(fun value -> value * 0.44704)
        | ("wind_speed_10m" | "wind_gusts_10m"), "kn" -> Ok(fun value -> value * 1852.0 / 3600.0)
        | _ -> bad ("Unsupported or missing units for " + field + ".")

    let private parseNumber convert (value: JsonElement) =
        match value.ValueKind with
        | JsonValueKind.Null -> Ok None
        | JsonValueKind.Number ->
            match value.TryGetDouble() with
            | true, number when Double.IsFinite number && Double.IsFinite(convert number) -> Ok(Some(convert number))
            | _ -> bad "Nonfinite measurement."
        | _ -> bad "Expected a number or null."

    let private parseColumn count dto field =
        match lookup field dto.hourly with
        | None when field <> "temperature_2m" -> Ok(field, List.replicate count None)
        | None -> bad "Missing temperature series."
        | Some values when values.ValueKind = JsonValueKind.Array && values.GetArrayLength() = count ->
            match lookup field dto.hourly_units with
            | None -> bad ("Missing units for " + field + ".")
            | Some unitName ->
                conversion field unitName
                |> Result.bind (fun convert -> values.EnumerateArray() |> Seq.toList |> traverse (parseNumber convert))
                |> Result.bind (fun parsed ->
                    if field = "weather_code"
                       && (parsed |> List.exists (Option.exists (fun value -> value < 0.0 || value > 99.0 || floor value <> value))) then
                        bad "Invalid WMO weather code."
                    else Ok parsed)
                |> Result.map (fun values -> field, values)
        | _ -> bad ("Misaligned array for " + field + ".")

    let private parseTimes dto =
        match lookup "time" dto.hourly, lookup "time" dto.hourly_units with
        | Some values, Some "iso8601" when values.ValueKind = JsonValueKind.Array && dto.utc_offset_seconds.HasValue && dto.utc_offset_seconds.Value = 0 ->
            values.EnumerateArray() |> Seq.toList
            |> traverse (fun value ->
                match value.ValueKind with
                | JsonValueKind.String ->
                    match DateTimeOffset.TryParseExact(value.GetString(), "yyyy-MM-ddTHH:mm", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal) with
                    | true, time when time > DateTimeOffset.MinValue.AddHours(1.0) -> Ok(time.ToUniversalTime())
                    | _ -> bad "Invalid UTC timestamp."
                | _ -> bad "Invalid time array.")
            |> Result.bind (fun times ->
                if times |> List.pairwise |> List.exists (fun (a, b) -> b - a <> TimeSpan.FromHours(1.0)) then
                    bad "Timestamps must be ordered hourly without gaps."
                else Ok times)
        | _ -> bad "Expected hourly ISO 8601 timestamps with zero UTC offset."

    let private makeHours (times: DateTimeOffset list) columns =
        let rows =
            columns |> List.fold (fun rows (field, values) ->
                List.map2 (fun row value -> Map.add field value row) rows values) (List.replicate times.Length Map.empty)
        List.map2 (fun time row ->
            let value field = Map.tryFind field row |> Option.flatten
            { TimeUtc = time; Weather = {
                TemperatureC = value "temperature_2m"
                ApparentTemperatureC = value "apparent_temperature"
                PrecipitationMm = value "precipitation"
                PrecipitationProbabilityPercent = value "precipitation_probability"
                PrecipitationIntervalStartUtc = value "precipitation" |> Option.map (fun _ -> time.AddHours(-1.0))
                PrecipitationIntervalEndUtc = value "precipitation" |> Option.map (fun _ -> time)
                WindSpeed = value "wind_speed_10m" |> Option.map (fun value -> value * 1.0<m/s>)
                WindDirectionDegrees = value "wind_direction_10m"
                WindGusts = value "wind_gusts_10m" |> Option.map (fun value -> value * 1.0<m/s>)
                WeatherCode = value "weather_code" |> Option.map int
            } }) times rows

    let private covers arrival hours =
        let present hour = hour.Weather.TemperatureC.IsSome
        (hours |> List.exists (fun hour -> hour.TimeUtc = arrival && present hour))
        || (hours |> List.pairwise |> List.exists (fun (a, b) -> a.TimeUtc < arrival && arrival < b.TimeUtc && present a && present b))

    let private parseLocation model retrieved index sample dto =
        if isNull (box dto) || not dto.latitude.HasValue || not dto.longitude.HasValue
           || not (Double.IsFinite dto.latitude.Value && Double.IsFinite dto.longitude.Value)
           || abs dto.latitude.Value > 90.0 || abs dto.longitude.Value > 180.0
           || (dto.elevation.HasValue && not (Double.IsFinite dto.elevation.Value))
           || (dto.location_id.HasValue && dto.location_id.Value <> index) then
            bad "Invalid location metadata or location order."
        else
            parseTimes dto
            |> Result.bind (fun times ->
                fields |> traverse (parseColumn times.Length dto)
                |> Result.bind (fun columns ->
                    let hours = makeHours times columns
                    if not (covers sample.ArrivalUtc hours) then Error(MissingCoverage "Weather does not bracket the sample arrival with available temperature values.")
                    else Ok {
                        RouteSample = sample
                        Values = hours
                        Source = {
                            Provider = "Open-Meteo"; Model = model; RetrievedAtUtc = retrieved; ModelRunUtc = None
                            GridPosition = { Latitude = dto.latitude.Value; Longitude = dto.longitude.Value }
                            ForecastElevation = if dto.elevation.HasValue then Some(dto.elevation.Value * 1.0<m>) else None
                            Attribution =
                                if model = "gfs_global" then ["Open-Meteo"; "NOAA GFS"; "GEFS precipitation probability"]
                                else ["Open-Meteo"; "Weather model: " + model]
                        }
                    }))

    let private parseResponse model (samples: TimedSample list) body =
        try
            use document = JsonDocument.Parse(body: string)
            let locations =
                match document.RootElement.ValueKind with
                | JsonValueKind.Object -> [document.RootElement]
                | JsonValueKind.Array -> document.RootElement.EnumerateArray() |> Seq.toList
                | _ -> []
            if locations.Length <> samples.Length then bad "Location count mismatch."
            else
                let retrieved = DateTimeOffset.UtcNow
                List.zip samples locations |> List.indexed
                |> traverse (fun (index, (sample, json)) ->
                    let dto = JsonSerializer.Deserialize<LocationDto>(json.GetRawText())
                    parseLocation model retrieved index sample dto)
        with :? JsonException -> bad "Malformed JSON or incompatible property type."

    let private floorHour (time: DateTimeOffset) =
        let utc = time.ToUniversalTime()
        DateTimeOffset(utc.Year, utc.Month, utc.Day, utc.Hour, 0, 0, TimeSpan.Zero)

    type private Batch = { Samples: TimedSample list; Start: DateTimeOffset; End: DateTimeOffset }
    let private prepareBatch samples =
        match samples with
        | [] -> Error(Validation [{ Field = "samples"; Message = "Weather batch must not be empty." }])
        | first :: rest ->
            let start = rest |> List.fold (fun earliest sample -> min earliest (floorHour sample.ArrivalUtc)) (floorHour first.ArrivalUtc)
            let last = rest |> List.fold (fun latest sample -> max latest (floorHour sample.ArrivalUtc)) (floorHour first.ArrivalUtc)
            if last > DateTimeOffset.MaxValue.AddHours(-1.0) then Error(MissingCoverage "Arrival cannot be bracketed within the supported timestamp range.")
            else Ok { Samples = samples; Start = start; End = last.AddHours(1.0) }

    let private requestUri (options: WeatherApiOptions) batch =
        let numbers (select: TimedSample -> float) = batch.Samples |> List.map (fun sample -> (select sample).ToString("R", CultureInfo.InvariantCulture)) |> String.concat ","
        let elevations = batch.Samples |> List.choose _.TerrainElevation
        let parameters = [
            "latitude", numbers (fun sample -> sample.Position.Latitude)
            "longitude", numbers (fun sample -> sample.Position.Longitude)
            "models", options.WeatherModel
            "hourly", String.concat "," fields
            "timezone", "UTC"
            "temperature_unit", "celsius"
            "wind_speed_unit", "ms"
            "precipitation_unit", "mm"
            "start_hour", batch.Start.ToString("yyyy-MM-ddTHH:mm", CultureInfo.InvariantCulture)
            "end_hour", batch.End.ToString("yyyy-MM-ddTHH:mm", CultureInfo.InvariantCulture)
            if elevations.Length = batch.Samples.Length then
                "elevation", elevations |> List.map (fun height -> (float height).ToString("R", CultureInfo.InvariantCulture)) |> String.concat ","
            if not (String.IsNullOrWhiteSpace options.ApiKey) then "apikey", options.ApiKey
        ]
        let builder = UriBuilder(options.ForecastBaseUrl)
        builder.Query <- parameters |> List.map (fun (key, value) -> key + "=" + Uri.EscapeDataString value) |> String.concat "&"
        builder.Uri

    type OpenMeteoWeatherProvider(client: HttpClient, configured: IOptions<WeatherApiOptions>) =
        let options = configured.Value
        let fetchBatch batch (ct: CancellationToken) = task {
            use deadline = CancellationTokenSource.CreateLinkedTokenSource(ct)
            deadline.CancelAfter(TimeSpan.FromSeconds(float options.RequestTimeoutSeconds))
            try
                use request = new HttpRequestMessage(HttpMethod.Get, requestUri options batch)
                use! response = client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token)
                if not response.IsSuccessStatusCode then return Error(ProviderUnavailable "Weather provider returned an unsuccessful HTTP response.")
                else
                    let! body = response.Content.ReadAsStringAsync(deadline.Token)
                    deadline.Token.ThrowIfCancellationRequested()
                    return parseResponse options.WeatherModel batch.Samples body
            with
            | :? OperationCanceledException when ct.IsCancellationRequested -> return raise (OperationCanceledException(ct))
            | :? OperationCanceledException -> return Error(ProviderTimeout "Weather provider request timed out.")
            | :? HttpRequestException -> return Error(ProviderUnavailable "Weather provider could not be reached.")
        }
        let rec fetchAll batches (ct: CancellationToken) accumulated = task {
            ct.ThrowIfCancellationRequested()
            match batches with
            | [] -> return Ok(accumulated |> List.rev |> List.concat)
            | batch :: remaining ->
                match! fetchBatch batch ct with
                | Error issue -> return Error issue
                | Ok values -> return! fetchAll remaining ct (values :: accumulated)
        }
        interface IWeatherProvider with
            member _.GetSurface(samples, ct) = task {
                ct.ThrowIfCancellationRequested()
                let issues = Configuration.validate options
                if not issues.IsEmpty then return Error(Validation(issues |> List.map (fun message -> { Field = "weather"; Message = message })))
                elif samples |> List.exists (fun sample ->
                    not (Double.IsFinite sample.Position.Latitude && Double.IsFinite sample.Position.Longitude)
                    || abs sample.Position.Latitude > 90.0 || abs sample.Position.Longitude > 180.0
                    || (sample.TerrainElevation |> Option.exists (float >> Double.IsFinite >> not))) then
                    return Error(Validation [{ Field = "samples"; Message = "Invalid weather sample coordinates or elevation." }])
                else
                    match samples |> List.chunkBySize options.ForecastBatchSize |> traverse prepareBatch with
                    | Error issue -> return Error issue
                    | Ok batches -> return! fetchAll batches ct []
            }
