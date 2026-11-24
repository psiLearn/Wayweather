namespace WeatherApi

open System
open System.Globalization
open System.IO
open System.Net
open System.Net.Http
open System.Net.Http.Headers
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Microsoft.Extensions.Options
open Domain

module EcmwfOpenData =
    type ByteRange = { Offset: int64; Length: int64 }

    let forecastSteps = [ 0 .. 3 .. 144 ] @ [ 150 .. 6 .. 360 ]

    let intervalPrecipitationMm step current previous =
        match previous, step with
        | Some previousTotal, _ -> Some(max 0.0 ((current - previousTotal) * 1000.0))
        | None, 0 -> Some(max 0.0 (current * 1000.0))
        | None, _ -> None

    let selectRun (nowUtc: DateTimeOffset) =
        let safeCutoff = nowUtc.ToUniversalTime().AddHours(-8.0)
        let cycleHour = if safeCutoff.Hour >= 12 then 12 else 0
        DateTimeOffset(safeCutoff.Year, safeCutoff.Month, safeCutoff.Day, cycleHour, 0, 0, TimeSpan.Zero)

    let candidateRuns (nowUtc: DateTimeOffset) =
        let latest = selectRun nowUtc
        [ 0 .. 3 ] |> List.map (fun age -> latest.AddHours(-12.0 * float age))

    let private tryInt64 (element: JsonElement) (name: string) =
        match element.TryGetProperty name with
        | true, value -> match value.TryGetInt64() with true, number -> Some number | _ -> None
        | _ -> None

    let private tryString (element: JsonElement) (name: string) =
        match element.TryGetProperty name with
        | true, value when value.ValueKind = JsonValueKind.String -> value.GetString() |> Option.ofObj
        | _ -> None

    let private tryInt64OrString (element: JsonElement) (name: string) =
        match element.TryGetProperty name with
        | true, value when value.ValueKind = JsonValueKind.Number ->
            match value.TryGetInt64() with true, number -> Some number | _ -> None
        | true, value when value.ValueKind = JsonValueKind.String ->
            match Int64.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture) with
            | true, number -> Some number
            | _ -> None
        | _ -> None

    /// Reads ECMWF's JSON-lines index and returns the byte range for one named field.
    let parseIndex (parameter: string) (body: string) =
        if String.IsNullOrWhiteSpace body then Error(ProviderUnavailable "ECMWF returned an empty field index.")
        else
            let records = body.Split([| '\n'; '\r' |], StringSplitOptions.RemoveEmptyEntries)
            let readRecord (matched: ByteRange option, failure: AppError option) (line: string) =
                match failure with
                | Some _ -> matched, failure
                | None ->
                    try
                        use document = JsonDocument.Parse line
                        let record = document.RootElement
                        if record.ValueKind <> JsonValueKind.Object then
                            matched, Some(ProviderUnavailable "ECMWF returned an invalid field index record.")
                        elif tryString record "param" = Some parameter
                           && (tryString record "levtype" |> Option.forall (fun level -> level = "sfc")) then
                            match tryInt64 record "_offset", tryInt64 record "_length" with
                            | Some offset, Some length when offset >= 0L && length > 0L && offset <= Int64.MaxValue - length ->
                                Some { Offset = offset; Length = length }, None
                            | _ -> matched, Some(ProviderUnavailable "ECMWF index contained an invalid byte range.")
                        else matched, None
                    with :? JsonException -> matched, Some(ProviderUnavailable "ECMWF returned a malformed field index.")
            let matched, failure = records |> Array.fold readRecord (None, None)
            match failure, matched with
            | Some issue, _ -> Error issue
            | None, range -> Ok range

    /// Reads the JSON-lines index for a specific ECMWF pressure-level field.
    let parsePressureIndex (parameter: string) (pressureHpa: int) (body: string) =
        if String.IsNullOrWhiteSpace body then Error(ProviderUnavailable "ECMWF returned an empty field index.")
        else
            let records = body.Split([| '\n'; '\r' |], StringSplitOptions.RemoveEmptyEntries)
            let readRecord (matched: ByteRange option, failure: AppError option) (line: string) =
                match failure with
                | Some _ -> matched, failure
                | None ->
                    try
                        use document = JsonDocument.Parse line
                        let record = document.RootElement
                        if record.ValueKind <> JsonValueKind.Object then
                            matched, Some(ProviderUnavailable "ECMWF returned an invalid field index record.")
                        elif tryString record "param" = Some parameter
                             && tryString record "levtype" = Some "pl"
                             && tryInt64OrString record "levelist" = Some(int64 pressureHpa) then
                            match tryInt64 record "_offset", tryInt64 record "_length" with
                            | Some offset, Some length when offset >= 0L && length > 0L && offset <= Int64.MaxValue - length ->
                                Some { Offset = offset; Length = length }, None
                            | _ -> matched, Some(ProviderUnavailable "ECMWF index contained an invalid byte range.")
                        else matched, None
                    with :? JsonException -> matched, Some(ProviderUnavailable "ECMWF returned a malformed field index.")
            let matched, failure = records |> Array.fold readRecord (None, None)
            match failure, matched with
            | Some issue, _ -> Error issue
            | None, range -> Ok range

    let private validateSamples (samples: TimedSample list) =
        if samples |> List.exists (fun sample ->
            not (Double.IsFinite sample.Position.Latitude && Double.IsFinite sample.Position.Longitude)
            || abs sample.Position.Latitude > 90.0 || abs sample.Position.Longitude > 180.0) then
            Error(Validation [{ Field = "samples"; Message = "Invalid weather sample coordinates." }])
        else Ok()

    let private bracketedTimes (run: DateTimeOffset) start finish =
        if finish < start then Error(Validation [{ Field = "forecastWindow"; Message = "Forecast window end must not precede its start." }])
        else
            let available = forecastSteps |> List.map (fun step -> run.AddHours(float step))
            let lower = available |> List.filter (fun time -> time <= start) |> List.tryLast
            let upper = available |> List.tryFind (fun time -> time >= finish)
            match lower, upper with
            | Some first, Some last ->
                available |> List.filter (fun time -> time >= first && time <= last) |> Ok
            | _ -> Error(MissingCoverage "ECMWF Open Data does not cover the requested forecast time range.")

    let private seriesWindow start finish (hours: Weather.HourlyWeather list) =
        match hours |> List.tryHead, hours |> List.tryLast with
        | Some first, Some last -> first.TimeUtc <= start && last.TimeUtc >= finish
        | _ -> false

    let rec private copyBoundedResponse (source: Stream) (destination: MemoryStream) (buffer: byte array) maxBytes total (ct: CancellationToken) = task {
        let remaining = maxBytes - total
        let requested = min buffer.Length (remaining + 1)
        let! count = source.ReadAsync(buffer.AsMemory(0, requested), ct)
        if count = 0 then return Ok(destination.ToArray())
        elif count > remaining then
            return Error(ProviderUnavailable "ECMWF response exceeded the configured response size limit.")
        else
            do! destination.WriteAsync(buffer.AsMemory(0, count), ct)
            return! copyBoundedResponse source destination buffer maxBytes (total + count) ct
    }

    let private readBoundedResponse (content: HttpContent) maxBytes (ct: CancellationToken) =
        task {
            let! source = content.ReadAsStreamAsync ct
            use destination = new MemoryStream(min maxBytes 81920)
            let buffer = Array.zeroCreate<byte> 81920
            return! copyBoundedResponse source destination buffer maxBytes 0 ct
        }

    type private SampleForecast = {
        Sample: TimedSample
        Hours: Weather.HourlyWeather list
        Metadata: Weather.Metadata
    }

    type EcmwfOpenDataWeatherProvider(
        client: HttpClient,
        configured: IOptions<WeatherApiOptions>,
        gate: UpstreamGate,
        fieldCache: BoundedAsyncCache<Result<byte array, AppError>>,
        utcNow: unit -> DateTimeOffset
    ) =
        let options = configured.Value
        let root = options.EcmwfOpenDataBaseUrl.TrimEnd('/')
        let activeFieldCache = fieldCache

        let runDatePath (run: DateTimeOffset) = run.ToString("yyyyMMdd", CultureInfo.InvariantCulture)
        let runHourPath (run: DateTimeOffset) = run.ToString("HH", CultureInfo.InvariantCulture) + "z"
        let runStamp (run: DateTimeOffset) = run.ToString("yyyyMMddHH", CultureInfo.InvariantCulture) + "0000"

        let indexUri run step =
            let file = $"{runStamp run}-{step}h-oper-fc.index"
            Uri($"{root}/{runDatePath run}/{runHourPath run}/ifs/0p25/oper/{file}")

        let dataUri run step =
            let file = $"{runStamp run}-{step}h-oper-fc.grib2"
            Uri($"{root}/{runDatePath run}/{runHourPath run}/ifs/0p25/oper/{file}")

        let send (uri: Uri) (range: ByteRange option) (ct: CancellationToken) = task {
            try
                return! Upstream.execute gate options client
                    (fun () ->
                        let request = new HttpRequestMessage(HttpMethod.Get, uri)
                        range |> Option.iter (fun selected ->
                            request.Headers.Range <- RangeHeaderValue(selected.Offset, selected.Offset + selected.Length - 1L))
                        request)
                    (fun response deadlineToken -> task {
                        if not response.IsSuccessStatusCode then
                            return Error(ProviderUnavailable "ECMWF Open Data returned an unsuccessful HTTP response.")
                        elif range.IsSome && response.StatusCode <> HttpStatusCode.PartialContent then
                            return Error(ProviderUnavailable "ECMWF Open Data did not honor the requested GRIB2 byte range.")
                        elif response.Content.Headers.ContentLength.HasValue
                             && response.Content.Headers.ContentLength.Value > int64 options.MaxProviderResponseBytes then
                            return Error(ProviderUnavailable "ECMWF response exceeded the configured response size limit.")
                        else
                            let! boundedBytes = readBoundedResponse response.Content options.MaxProviderResponseBytes deadlineToken
                            deadlineToken.ThrowIfCancellationRequested()
                            match boundedBytes with
                            | Error issue -> return Error issue
                            | Ok bytes when range |> Option.exists (fun requested -> int64 bytes.Length <> requested.Length) ->
                                return Error(ProviderUnavailable "ECMWF returned a truncated GRIB2 byte range.")
                            | Ok bytes -> return Ok bytes
                    }) ct
            with
            | :? OperationCanceledException when ct.IsCancellationRequested -> return raise (OperationCanceledException(ct))
            | :? OperationCanceledException -> return Error(ProviderTimeout "ECMWF Open Data request timed out.")
            | :? TimeoutException -> return Error(ProviderTimeout "ECMWF Open Data request timed out.")
            | :? HttpRequestException -> return Error(ProviderUnavailable "ECMWF Open Data could not be reached.")
        }

        let rec loadFields index run step remaining values ct = task {
            match remaining with
            | [] -> return Ok values
            | parameter :: rest ->
                let skipOptionalSnowfall () = task {
                    Telemetry.recordFailure "ECMWF snowfall"
                    return! loadFields index run step rest (Map.add parameter None values) ct
                }
                match parseIndex parameter index with
                | Error issue -> return Error issue
                | Ok None when parameter = "2t" ->
                    return Error(ProviderUnavailable "ECMWF index omitted required 2 m temperature.")
                | Ok None -> return! loadFields index run step rest (Map.add parameter None values) ct
                | Ok(Some range) ->
                    let uri = dataUri run step
                    let key = $"ecmwf-field|{uri.AbsoluteUri}|{range.Offset}|{range.Length}"
                    let! cached = activeFieldCache.GetOrAdd(key, ct, fun token -> send uri (Some range) token)
                    Telemetry.recordCache "weather" (cached.Disposition <> CacheMiss)
                    match cached.Value with
                    | Error _ when parameter = "sf" -> return! skipOptionalSnowfall ()
                    | Error issue -> return Error issue
                    | Ok data ->
                        match Grib2.parseBytes data with
                        | Error _ when parameter = "sf" -> return! skipOptionalSnowfall ()
                        | Error _ -> return Error(ProviderUnavailable "ECMWF returned an undecodable GRIB2 field.")
                        | Ok file ->
                            match file.Messages |> List.collect _.Fields |> List.tryHead with
                            | None when parameter = "sf" -> return! skipOptionalSnowfall ()
                            | None -> return Error(ProviderUnavailable "ECMWF GRIB2 field contained no decoded values.")
                            | Some field when parameter = "2t" && field.Units <> "K" ->
                                return Error(ProviderUnavailable "ECMWF 2 m temperature field did not use kelvin units.")
                            | Some field when parameter = "tp" && field.Units <> "m" ->
                                return Error(ProviderUnavailable "ECMWF precipitation field did not use metre units.")
                            | Some field when parameter = "sf" && field.Units = "kg/m^2" ->
                                let normalized = {
                                    field with
                                        Units = "m"
                                        Values = field.Values |> Array.map (Option.map (fun value -> value / 1000.0))
                                }
                                return! loadFields index run step rest (Map.add parameter (Some normalized) values) ct
                            | Some field when parameter = "sf" && field.Units <> "m" -> return! skipOptionalSnowfall ()
                            | Some field -> return! loadFields index run step rest (Map.add parameter (Some field) values) ct
        }

        let loadStep run step ct = task {
            match! send (indexUri run step) None ct with
            | Error issue -> return Error issue
            | Ok bytes ->
                let index = System.Text.Encoding.UTF8.GetString bytes
                let parameters = ["2t"; "10u"; "10v"; "10fg"; "tp"; "sf"]
                return! loadFields index run step parameters Map.empty ct
        }

        let pressureLevels = [1000; 925; 850; 700; 500; 300]
        let pressureParameters = ["t", "K"; "r", "%"; "gh", "gpm"; "u", "m s-1"; "v", "m s-1"]
        let pressureUnitsMatch expected actual =
            actual = expected
            || (expected = "m s-1" && actual = "m/s")
            || (expected = "gpm" && actual = "m")

        let loadPressureStep run step ct = task {
            match! send (indexUri run step) None ct with
            | Error issue -> return Error issue
            | Ok bytes ->
                let index = System.Text.Encoding.UTF8.GetString bytes
                let fields = [ for level in pressureLevels do for parameter, units in pressureParameters do yield parameter, level, units ]
                let loadField (parameter, level, units) = task {
                    match parsePressureIndex parameter level index with
                    | Error issue -> return Error issue
                    | Ok None -> return Ok($"{parameter}_{level}", None)
                    | Ok(Some range) ->
                        let uri = dataUri run step
                        let key = $"ecmwf-pressure-field|{uri.AbsoluteUri}|{range.Offset}|{range.Length}"
                        let! cached = activeFieldCache.GetOrAdd(key, ct, fun token -> send uri (Some range) token)
                        Telemetry.recordCache "weather" (cached.Disposition <> CacheMiss)
                        match cached.Value with
                        | Error issue -> return Error issue
                        | Ok data ->
                            match Grib2.parseBytes data with
                            | Error _ -> return Error(ProviderUnavailable "ECMWF returned an undecodable pressure-level GRIB2 field.")
                            | Ok file ->
                                match file.Messages |> List.collect _.Fields |> List.tryHead with
                                | None -> return Error(ProviderUnavailable "ECMWF pressure-level GRIB2 field contained no decoded values.")
                                | Some field when not (pressureUnitsMatch units field.Units) ->
                                    return Error(ProviderUnavailable $"ECMWF {parameter} pressure-level field used unexpected units '{field.Units}'.")
                                | Some field when field.LevelType <> 100 || abs (field.Level - float (level * 100)) > 0.01 ->
                                    return Error(ProviderUnavailable "ECMWF pressure-level field did not match its indexed level.")
                                | Some field -> return Ok($"{parameter}_{level}", Some field)
                }
                let! results = fields |> List.map loadField |> List.toArray |> Task.WhenAll
                match results |> Array.tryPick (function Error issue -> Some issue | Ok _ -> None) with
                | Some issue -> return Error issue
                | None ->
                    let values = results |> Array.choose (function Ok(key, value) -> Some(key, value) | Error _ -> None) |> Map.ofArray
                    return Ok values
        }

        let rec loadPressureSteps run ct remaining accumulated = task {
            match remaining with
            | [] -> return Ok(Map.ofList accumulated)
            | step :: rest ->
                match! loadPressureStep run step ct with
                | Error issue -> return Error issue
                | Ok fields -> return! loadPressureSteps run ct rest ((step, fields) :: accumulated)
        }

        let rec findAvailableRun start finish (remaining: DateTimeOffset list) lastFailure ct = task {
            match remaining with
            | [] -> return Error(defaultArg lastFailure (ProviderUnavailable "No recent ECMWF Open Data forecast run is available."))
            | run :: rest ->
                match bracketedTimes run start finish with
                | Error issue ->
                    if rest.IsEmpty then return Error issue
                    else return! findAvailableRun start finish rest (Some issue) ct
                | Ok times ->
                    let probeStep = times |> List.last |> fun time -> int (time - run).TotalHours
                    match! send (indexUri run probeStep) None ct with
                    | Ok _ -> return Ok(run, times)
                    | Error((ProviderUnavailable _ | ProviderTimeout _) as issue) ->
                        if rest.IsEmpty then return Error issue
                        else return! findAvailableRun start finish rest (Some issue) ct
                    | Error issue -> return Error issue
        }

        let rec loadBatches run ct (batches: int list list) accumulated = task {
            match batches with
            | [] -> return Ok(Map.ofList accumulated)
            | batch :: remaining ->
                let! results = batch |> List.map (fun step -> loadStep run step ct) |> List.toArray |> Task.WhenAll
                match results |> Array.tryPick (function Error issue -> Some issue | Ok _ -> None) with
                | Some issue -> return Error issue
                | None ->
                    let loaded =
                        List.zip batch (Array.toList results)
                        |> List.choose (fun (step, result) -> result |> Result.toOption |> Option.map (fun fields -> step, fields))
                    return! loadBatches run ct remaining (loaded @ accumulated)
        }

        let retrieve (samples: TimedSample list) (start: DateTimeOffset) (finish: DateTimeOffset) (ct: CancellationToken) = task {
            ct.ThrowIfCancellationRequested()
            match validateSamples samples with
            | Error issue -> return Error issue
            | Ok () ->
                match! findAvailableRun start finish (candidateRuns (utcNow())) None ct with
                | Error issue -> return Error issue
                | Ok(run, times) ->
                    let outputSteps = times |> List.map (fun time -> int (time - run).TotalHours)
                    let precipitationStep = outputSteps |> List.tryHead |> Option.bind (fun first -> forecastSteps |> List.filter (fun step -> step < first) |> List.tryLast)
                    let steps = (precipitationStep |> Option.toList) @ outputSteps |> List.distinct
                    let batches = steps |> List.chunkBySize (max 1 options.MaxConcurrency)
                    let! loaded = loadBatches run ct batches []
                    match loaded with
                    | Error issue -> return Error issue
                    | Ok data ->
                        let retrieved = DateTimeOffset.UtcNow
                        let getField step name =
                            data |> Map.tryFind step |> Option.bind (Map.tryFind name) |> Option.flatten
                        let weatherAt (sample: TimedSample) (time: DateTimeOffset) : Weather.HourlyWeather =
                            let step = int (time - run).TotalHours
                            let temperature = getField step "2t" |> Option.bind (Grib2.sampleBilinear sample.Position.Latitude sample.Position.Longitude)
                            let windU = getField step "10u" |> Option.bind (Grib2.sampleBilinear sample.Position.Latitude sample.Position.Longitude)
                            let windV = getField step "10v" |> Option.bind (Grib2.sampleBilinear sample.Position.Latitude sample.Position.Longitude)
                            let gust = getField step "10fg" |> Option.bind (Grib2.sampleBilinear sample.Position.Latitude sample.Position.Longitude)
                            let previousStep = steps |> List.tryFindBack (fun candidate -> candidate < step)
                            let currentPrecipitation =
                                getField step "tp"
                                |> Option.bind (Grib2.sampleBilinear sample.Position.Latitude sample.Position.Longitude)
                            let currentSnowfall =
                                getField step "sf"
                                |> Option.bind (Grib2.sampleBilinear sample.Position.Latitude sample.Position.Longitude)
                            let previousPrecipitation =
                                previousStep
                                |> Option.bind (fun previous ->
                                    getField previous "tp"
                                    |> Option.bind (Grib2.sampleBilinear sample.Position.Latitude sample.Position.Longitude))
                            let previousSnowfall =
                                previousStep
                                |> Option.bind (fun previous ->
                                    getField previous "sf"
                                    |> Option.bind (Grib2.sampleBilinear sample.Position.Latitude sample.Position.Longitude))
                            let precipitation = currentPrecipitation |> Option.bind (fun current -> intervalPrecipitationMm step current previousPrecipitation)
                            let snowfall = currentSnowfall |> Option.bind (fun current -> intervalPrecipitationMm step current previousSnowfall)
                            let windSpeed =
                                match windU, windV with
                                | Some u, Some v ->
                                    let speed = sqrt (u * u + v * v)
                                    if Double.IsFinite speed then Some speed else None
                                | _ -> None
                            let windDirection =
                                match windU, windV with
                                | Some u, Some v when u * u + v * v > 1e-12 ->
                                    Some((Math.Atan2(-u, -v) * 180.0 / Math.PI + 360.0) % 360.0)
                                | _ -> None
                            let previousTime =
                                match previousStep, step with
                                | Some previous, _ -> Some(run.AddHours(float previous))
                                | None, 0 -> Some run
                                | _ -> None
                            { TimeUtc = time
                              Weather = {
                                  TemperatureC = temperature |> Option.map (fun kelvin -> kelvin - 273.15)
                                  ApparentTemperatureC = None
                                  PrecipitationMm = precipitation
                                  SnowfallWaterEquivalentMm = snowfall
                                  PrecipitationProbabilityPercent = None
                                  PrecipitationIntervalStartUtc = precipitation |> Option.bind (fun _ -> previousTime)
                                  PrecipitationIntervalEndUtc = precipitation |> Option.map (fun _ -> time)
                                  WindSpeed = windSpeed |> Option.map (fun speed -> speed * 1.0<m/s>)
                                  WindDirectionDegrees = windDirection
                                  WindGusts = gust |> Option.map (fun speed -> speed * 1.0<m/s>)
                                  WeatherCode = None
                              } }
                        let createHours sample = times |> List.map (weatherAt sample)
                        let createMetadata (sample: TimedSample) : Weather.Metadata = {
                            Provider = "ECMWF Open Data"
                            Model = "IFS 0.25° operational forecast"
                            RetrievedAtUtc = retrieved
                            ModelRunUtc = Some run
                            GridPosition = sample.Position
                            ForecastElevation = None
                            Attribution = ["ECMWF Open Data"; "IFS"; "CC-BY-4.0"]
                        }
                        return Ok(samples |> List.map (fun sample -> {
                            Sample = sample
                            Hours = createHours sample
                            Metadata = createMetadata sample
                        }))
        }

        let retrieveVertical (samples: TimedSample list) (start: DateTimeOffset) (finish: DateTimeOffset) (ct: CancellationToken) = task {
            ct.ThrowIfCancellationRequested()
            match validateSamples samples with
            | Error issue -> return Error issue
            | Ok () ->
                match! findAvailableRun start finish (candidateRuns (utcNow())) None ct with
                | Error issue -> return Error issue
                | Ok(run, times) ->
                    let steps = times |> List.map (fun time -> int (time - run).TotalHours)
                    match! loadPressureSteps run ct steps [] with
                    | Error issue -> return Error issue
                    | Ok data ->
                        let getField step name =
                            data |> Map.tryFind step |> Option.bind (Map.tryFind name) |> Option.flatten
                        let pressureLevelAt (sample: TimedSample) step pressure : Weather.PressureLevelWeather =
                            let value parameter =
                                getField step $"{parameter}_{pressure}"
                                |> Option.bind (Grib2.sampleBilinear sample.Position.Latitude sample.Position.Longitude)
                            let temperature = value "t" |> Option.map (fun kelvin -> kelvin - 273.15)
                            let humidity = value "r"
                            let height = value "gh"
                            let windU = value "u"
                            let windV = value "v"
                            let windSpeed, windDirection =
                                match windU, windV with
                                | Some u, Some v ->
                                    let speed = sqrt (u * u + v * v)
                                    let direction =
                                        if u * u + v * v <= 1e-12 then None
                                        else Some((Math.Atan2(-u, -v) * 180.0 / Math.PI + 360.0) % 360.0)
                                    (if Double.IsFinite speed then Some(speed * 1.0<m/s>) else None), direction
                                | _ -> None, None
                            { PressureHpa = pressure
                              GeopotentialHeightM = height
                              TemperatureC = temperature
                              RelativeHumidityPercent = humidity
                              WindSpeed = windSpeed
                              WindDirectionDegrees = windDirection
                              CloudCoverPercent = None }
                        let createSeries (sample: TimedSample) =
                            let hours =
                                times
                                |> List.map (fun time ->
                                    { TimeUtc = time
                                      Levels = pressureLevels |> List.map (pressureLevelAt sample (int (time - run).TotalHours)) }
                                    : Weather.HourlyVerticalWeather)
                            Weather.createVerticalSeries sample hours ["ECMWF Open Data"; "IFS"; "CC-BY-4.0"]
                        return samples |> List.map createSeries |> List.fold (fun state item ->
                            match state, item with
                            | Ok values, Ok value -> Ok(value :: values)
                            | Error issue, _ | _, Error issue -> Error issue) (Ok []) |> Result.map List.rev
        }

        interface Weather.IWeatherProvider with
            member _.GetSurface(samples, ct) = task {
                if samples.IsEmpty then return Ok []
                else
                    let start = samples |> List.minBy _.ArrivalUtc |> _.ArrivalUtc
                    let finish = samples |> List.maxBy _.ArrivalUtc |> _.ArrivalUtc
                    match! retrieve samples start finish ct with
                    | Error issue -> return Error issue
                    | Ok values ->
                        return values |> List.map (fun item ->
                            Weather.createSurfaceSeries item.Sample item.Hours item.Metadata)
                            |> List.fold (fun state value ->
                                match state, value with
                                | Ok items, Ok item -> Ok(item :: items)
                                | Error issue, _ | _, Error issue -> Error issue) (Ok [])
                            |> Result.map List.rev
            }
            member _.GetSurfaceWindow(samples, start, finish, ct) = task {
                if samples.IsEmpty then return Error(Validation [{ Field = "samples"; Message = "Weather window requires at least one position." }])
                elif finish - start > TimeSpan.FromDays(float options.ForecastHorizonDays) then
                    return Error(Validation [{ Field = "forecastWindow"; Message = $"Point forecast window cannot exceed {options.ForecastHorizonDays} days." }])
                else
                    match! retrieve samples start finish ct with
                    | Error issue -> return Error issue
                    | Ok values ->
                        let forecasts = values |> List.map (fun item ->
                            if seriesWindow start finish item.Hours then
                                Ok ({ Position = item.Sample.Position; Hours = item.Hours; Metadata = item.Metadata }: Weather.LocationForecast)
                            else Error(MissingCoverage "ECMWF forecast does not cover the complete endpoint window."))
                        return forecasts |> List.fold (fun state value ->
                            match state, value with
                            | Ok items, Ok item -> Ok(item :: items)
                            | Error issue, _ | _, Error issue -> Error issue) (Ok []) |> Result.map List.rev
            }
            member _.GetVertical(samples, ct) = task {
                match samples with
                | [] -> return Ok []
                | _ ->
                    let start = samples |> List.minBy _.ArrivalUtc |> _.ArrivalUtc
                    let finish = samples |> List.maxBy _.ArrivalUtc |> _.ArrivalUtc
                    return! retrieveVertical samples start finish ct
            }

        interface Weather.IWeatherVerticalWindowProvider with
            member _.GetVerticalWindow(samples, start, finish, ct) = task {
                ct.ThrowIfCancellationRequested()
                if samples.IsEmpty then
                    return Error(Validation [{ Field = "samples"; Message = "Atmospheric forecast window requires at least one position." }])
                elif finish - start > TimeSpan.FromDays(float options.ForecastHorizonDays) then
                    return Error(Validation [{ Field = "forecastWindow"; Message = $"Atmospheric forecast window cannot exceed {options.ForecastHorizonDays} days." }])
                else return! retrieveVertical samples start finish ct
            }

        interface Weather.IWeatherProviderIdentity with
            member _.Name = "ECMWF Open Data/IFS"

        new(client, configured, gate, fieldCache) =
            EcmwfOpenDataWeatherProvider(client, configured, gate, fieldCache, fun () -> DateTimeOffset.UtcNow)

        new(client, configured, gate, utcNow) =
            EcmwfOpenDataWeatherProvider(
                client,
                configured,
                gate,
                BoundedAsyncCache<Result<byte array, AppError>>(
                    min 32 configured.Value.MaxStoredResults,
                    TimeSpan.FromMinutes(float configured.Value.ForecastCacheMinutes),
                    (fun () -> DateTimeOffset.UtcNow),
                    Result.isOk),
                utcNow)

        new(client, configured, gate) =
            EcmwfOpenDataWeatherProvider(client, configured, gate, fun () -> DateTimeOffset.UtcNow)
