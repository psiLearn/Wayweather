namespace WeatherApi

open System
open System.IO
open System.Globalization
open System.Net.Http
open System.Threading
open System.Threading.Tasks
open Microsoft.Extensions.Options
open Domain

/// NOMADS asks automated GRIB-filter clients to leave time between requests.
type NoaaGfsRequestGate(minimumInterval: TimeSpan, utcNow: unit -> DateTimeOffset, delay: TimeSpan -> CancellationToken -> Task) =
    let semaphore = new SemaphoreSlim(1, 1)
    let mutable nextRequestUtc = DateTimeOffset.MinValue

    member _.RunAsync(cancellationToken: CancellationToken, action: unit -> Task<'value>) = task {
        do! semaphore.WaitAsync cancellationToken
        try
            let wait = nextRequestUtc - utcNow()
            if wait > TimeSpan.Zero then do! delay wait cancellationToken
            return! action ()
        finally
            nextRequestUtc <- utcNow().Add minimumInterval
            semaphore.Release() |> ignore
    }

    new () =
        NoaaGfsRequestGate(
            TimeSpan.FromSeconds 10.0,
            (fun () -> DateTimeOffset.UtcNow),
            (fun duration cancellationToken -> Task.Delay(duration, cancellationToken)))

module NoaaGfs =
    let forecastSteps = [ 0 .. 3 .. 384 ]
    let pressureLevelsHpa = [ 1000; 925; 850; 700; 500; 300 ]
    let private cacheKeyPrefix = "noaa-gfs-vertical|"

    let private invariant (value: float) = value.ToString("0.####", CultureInfo.InvariantCulture)

    let private floorCycle (time: DateTimeOffset) =
        let utc = time.ToUniversalTime()
        let cycleHour = utc.Hour - utc.Hour % 6
        DateTimeOffset(utc.Year, utc.Month, utc.Day, cycleHour, 0, 0, TimeSpan.Zero)

    let candidateRuns (nowUtc: DateTimeOffset) =
        let latest = floorCycle (nowUtc.AddHours(-8.0))
        [ 0 .. 8 ] |> List.map (fun age -> latest.AddHours(-6.0 * float age))

    let tryForecastSteps (run: DateTimeOffset) (start: DateTimeOffset) (finish: DateTimeOffset) =
        if finish < start then Error(Validation [{ Field = "forecastWindow"; Message = "Forecast window end must not precede its start." }])
        else
            let available = forecastSteps |> List.map (fun step -> run.AddHours(float step))
            let lower = available |> List.filter (fun time -> time <= start) |> List.tryLast
            let upper = available |> List.tryFind (fun time -> time >= finish)
            match lower, upper with
            | Some first, Some last -> available |> List.filter (fun time -> time >= first && time <= last) |> Ok
            | _ -> Error(MissingCoverage "NOAA GFS does not cover the requested atmospheric forecast window.")

    let private normalizedLongitude longitude = if longitude < 0.0 then longitude + 360.0 else longitude

    let private forecastFileName (run: DateTimeOffset) (forecastStep: int) =
        "gfs.t" + run.ToString("HH", CultureInfo.InvariantCulture) + "z.pgrb2.0p25.f"
        + forecastStep.ToString("000", CultureInfo.InvariantCulture)

    let private forecastDirectory (run: DateTimeOffset) =
        "/gfs." + run.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + "/"
        + run.ToString("HH", CultureInfo.InvariantCulture) + "/atmos"

    let private boundingBox (samples: TimedSample list) =
        match samples with
        | [] -> Error(Validation [{ Field = "samples"; Message = "Atmospheric forecast requires at least one position." }])
        | _ when (samples |> List.exists (fun sample ->
            not (Double.IsFinite sample.Position.Latitude && Double.IsFinite sample.Position.Longitude)
            || abs sample.Position.Latitude > 90.0 || abs sample.Position.Longitude > 180.0)) ->
            Error(Validation [{ Field = "samples"; Message = "Invalid NOAA GFS atmospheric forecast coordinates." }])
        | _ ->
            let longitudes = samples |> List.map (fun sample -> normalizedLongitude sample.Position.Longitude) |> List.sort |> List.toArray
            let gaps =
                Array.init longitudes.Length (fun index ->
                    let nextIndex = (index + 1) % longitudes.Length
                    let nextLongitude = if nextIndex = 0 then longitudes[0] + 360.0 else longitudes[nextIndex]
                    nextLongitude - longitudes[index], index)
            let _, largestGapIndex = Array.maxBy fst gaps
            let westIndex = (largestGapIndex + 1) % longitudes.Length
            let west = longitudes[westIndex]
            let eastAtGap = longitudes[largestGapIndex]
            let east = if eastAtGap < west then eastAtGap + 360.0 else eastAtGap
            if east - west > 180.0 then
                Error(MissingCoverage "NOAA GFS cannot subregion a route spanning the antimeridian.")
            else
                let south = samples |> List.map (fun sample -> sample.Position.Latitude) |> List.min
                let north = samples |> List.map (fun sample -> sample.Position.Latitude) |> List.max
                let paddedWest = west - 1.0
                let paddedEast = east + 1.0
                let paddedWest, paddedEast =
                    if paddedWest < 0.0 then paddedWest + 360.0, paddedEast + 360.0
                    else paddedWest, paddedEast
                Ok(max 0.0 (south - 1.0), min 90.0 (north + 1.0), paddedWest, paddedEast)

    let requestUri (run: DateTimeOffset) (forecastStep: int) ((south, north, west, east): float * float * float * float) (baseUrl: string) =
        let file = forecastFileName run forecastStep
        let parameters = [
            "file", file
            "subregion", "on"
            "leftlon", invariant west
            "rightlon", invariant east
            "bottomlat", invariant south
            "toplat", invariant north
            yield! ["TMP"; "RH"; "HGT"; "UGRD"; "VGRD"; "TCDC"] |> List.map (fun field -> "var_" + field, "on")
            yield! pressureLevelsHpa |> List.map (fun pressure -> $"lev_{pressure}_mb", "on")
            "dir", forecastDirectory run
        ]
        let builder = UriBuilder(baseUrl)
        builder.Query <- parameters |> List.map (fun (key, value) -> key + "=" + Uri.EscapeDataString value) |> String.concat "&"
        builder.Uri

    let private fieldParameter (field: Grib2.Field) =
        match field.Discipline, field.ParameterCategory, field.ParameterNumber with
        | 0, 0, 0 -> Some "TMP"
        | 0, 1, 1 -> Some "RH"
        | 0, 2, 2 -> Some "UGRD"
        | 0, 2, 3 -> Some "VGRD"
        | 0, 3, 5 -> Some "HGT"
        | 0, 6, 1 -> Some "TCDC"
        | _ -> None

    let selectPressureFields (fields: Grib2.Field list) =
        fields
        |> List.choose (fun field ->
            match fieldParameter field with
            | Some parameter when field.LevelType = 100 ->
                let pressure = int (Math.Round(field.Level / 100.0, MidpointRounding.AwayFromZero))
                if pressureLevelsHpa |> List.contains pressure then Some((parameter, pressure), field) else None
            | _ -> None)
        |> Map.ofList

    let private hourlyVertical (sample: TimedSample) (time: DateTimeOffset) (fields: Map<string * int, Grib2.Field>) : Weather.HourlyVerticalWeather =
        let sampled parameter pressure =
            fields
            |> Map.tryFind (parameter, pressure)
            |> Option.bind (Grib2.sampleBilinear sample.Position.Latitude sample.Position.Longitude)
        let levels: Weather.PressureLevelWeather list = pressureLevelsHpa |> List.map (fun pressure ->
            let temperature = sampled "TMP" pressure |> Option.map (fun kelvin -> kelvin - 273.15)
            let humidity = sampled "RH" pressure |> Option.filter (fun value -> value >= 0.0 && value <= 100.0)
            let eastWind = sampled "UGRD" pressure
            let northWind = sampled "VGRD" pressure
            let windSpeed, windDirection =
                match eastWind, northWind with
                | Some east, Some north ->
                    let speed = sqrt (east * east + north * north)
                    let direction = if speed < 1e-9 then None else Some((Math.Atan2(-east, -north) * 180.0 / Math.PI + 360.0) % 360.0)
                    Some(speed * 1.0<m/s>), direction
                | _ -> None, None
            { PressureHpa = pressure
              GeopotentialHeightM = sampled "HGT" pressure
              TemperatureC = temperature
              RelativeHumidityPercent = humidity
              WindSpeed = windSpeed
              WindDirectionDegrees = windDirection
              CloudCoverPercent = sampled "TCDC" pressure |> Option.filter (fun value -> value >= 0.0 && value <= 100.0) })
        { TimeUtc = time; Levels = levels }

    let rec private copyBoundedResponse (source: Stream) (destination: MemoryStream) (buffer: byte array) maxBytes total (ct: CancellationToken) = task {
        let remaining = maxBytes - total
        let requested = min buffer.Length (remaining + 1)
        let! count = source.ReadAsync(buffer.AsMemory(0, requested), ct)
        if count = 0 then return Ok(destination.ToArray())
        elif count > remaining then return Error(ProviderUnavailable "NOAA GFS response exceeded the configured size limit.")
        else
            do! destination.WriteAsync(buffer.AsMemory(0, count), ct)
            return! copyBoundedResponse source destination buffer maxBytes (total + count) ct
    }

    let private readBoundedResponse (content: HttpContent) maxBytes (ct: CancellationToken) = task {
        let! source = content.ReadAsStreamAsync ct
        use destination = new MemoryStream(min maxBytes 81920)
        let buffer = Array.zeroCreate<byte> 81920
        return! copyBoundedResponse source destination buffer maxBytes 0 ct
    }

    let rec private loadForecastSteps
        (load: DateTimeOffset -> Task<Result<Map<string * int, Grib2.Field>, AppError>>)
        (remaining: DateTimeOffset list)
        (accumulated: (DateTimeOffset * Map<string * int, Grib2.Field>) list) = task {
        match remaining with
        | [] -> return Ok(List.rev accumulated)
        | time :: rest ->
            match! load time with
            | Error issue -> return Error issue
            | Ok fields -> return! loadForecastSteps load rest ((time, fields) :: accumulated)
    }

    type NoaaGfsVerticalProvider(
        client: HttpClient,
        configured: IOptions<WeatherApiOptions>,
        sharedGate: UpstreamGate,
        sharedCache: BoundedAsyncCache<Result<Map<string * int, Grib2.Field>, AppError>>,
        requestGate: NoaaGfsRequestGate,
        utcNow: unit -> DateTimeOffset) =

        let options = configured.Value

        let retrieve (samples: TimedSample list) (start: DateTimeOffset) (finish: DateTimeOffset) (ct: CancellationToken) = task {
            ct.ThrowIfCancellationRequested()
            match boundingBox samples with
            | Error issue -> return Error issue
            | Ok region ->
                let selectRun =
                    candidateRuns (utcNow())
                    |> List.tryPick (fun run -> tryForecastSteps run start finish |> Result.toOption |> Option.map (fun times -> run, times))
                match selectRun with
                | None -> return Error(MissingCoverage "NOAA GFS has no published run covering the atmospheric forecast window.")
                | Some(run, times) ->
                    let load time = task {
                        let step = int (time - run).TotalHours
                        let uri = requestUri run step region options.NoaaGfsFilterUrl
                        let key = cacheKeyPrefix + uri.AbsoluteUri
                        let! cached = sharedCache.GetOrAdd(key, ct, fun token -> task {
                            try
                                let! response =
                                    Upstream.executeWithAttemptGate
                                        (fun attemptToken action -> requestGate.RunAsync(attemptToken, action))
                                        sharedGate options client
                                        (fun () -> new HttpRequestMessage(HttpMethod.Get, uri))
                                        (fun response deadlineToken -> task {
                                            if not response.IsSuccessStatusCode then
                                                return Error(ProviderUnavailable "NOAA NOMADS returned an unsuccessful GFS response.")
                                            else
                                                let! bytes = readBoundedResponse response.Content options.MaxProviderResponseBytes deadlineToken
                                                return bytes |> Result.bind (fun content ->
                                                    Grib2.parseBytes content
                                                    |> Result.map (fun file -> selectPressureFields (file.Messages |> List.collect _.Fields))
                                                    |> Result.mapError (fun _ -> ProviderUnavailable "NOAA GFS returned undecodable pressure-level GRIB2 data."))
                                        }) token
                                return response
                            with
                            | :? OperationCanceledException when token.IsCancellationRequested -> return raise (OperationCanceledException(token))
                            | :? OperationCanceledException -> return Error(ProviderTimeout "NOAA GFS request timed out.")
                            | :? TimeoutException -> return Error(ProviderTimeout "NOAA GFS request timed out.")
                            | :? HttpRequestException -> return Error(ProviderUnavailable "NOAA NOMADS could not be reached.") })
                        Telemetry.recordCache "noaa-gfs" (cached.Disposition <> CacheMiss)
                        return cached.Value
                    }
                    match! loadForecastSteps load times [] with
                    | Error issue -> return Error issue
                    | Ok data ->
                        let profiles = samples |> List.map (fun sample ->
                            let hours = data |> List.map (fun (time, fields) -> hourlyVertical sample time fields)
                            Weather.createVerticalSeries sample hours ["NOAA NOMADS"; "NOAA GFS"])
                        return profiles |> List.fold (fun state item ->
                            match state, item with
                            | Ok values, Ok value -> Ok(value :: values)
                            | Error issue, _ | _, Error issue -> Error issue) (Ok []) |> Result.map List.rev
        }

        let retrieveCached (samples: TimedSample list) (start: DateTimeOffset) (finish: DateTimeOffset) (ct: CancellationToken) = task {
            ct.ThrowIfCancellationRequested()
            match boundingBox samples with
            | Error issue -> return Error issue
            | Ok _ ->
                let selectedRun =
                    candidateRuns (utcNow())
                    |> List.tryPick (fun run -> tryForecastSteps run start finish |> Result.toOption |> Option.map (fun times -> run, times))
                match selectedRun with
                | None -> return Error(MissingCoverage "NOAA GFS has no published run covering the atmospheric forecast window.")
                | Some(run, times) ->
                    let cachedByTime =
                        times
                        |> List.map (fun time ->
                            let step = int (time - run).TotalHours
                            let fileName = forecastFileName run step
                            let directory = Uri.EscapeDataString(forecastDirectory run)
                            let cached =
                                sharedCache.GetCachedEntries(fun key ->
                                    key.StartsWith(cacheKeyPrefix, StringComparison.Ordinal)
                                    && key.Contains("file=" + fileName, StringComparison.Ordinal)
                                    && key.Contains("dir=" + directory, StringComparison.Ordinal))
                                |> List.choose (fun (_, result) -> Result.toOption result)
                            time, cached)
                    let wasCacheHit = cachedByTime |> List.exists (fun (_, fields) -> not fields.IsEmpty)
                    if wasCacheHit then Telemetry.recordCache "noaa-gfs" true
                    let profiles =
                        samples
                        |> List.map (fun sample ->
                            let hours =
                                cachedByTime
                                |> List.choose (fun (time, fieldMaps) ->
                                    fieldMaps
                                    |> List.tryPick (fun fields ->
                                        let hour = hourlyVertical sample time fields
                                        if hour.Levels |> List.exists (fun level -> level.TemperatureC.IsSome && level.GeopotentialHeightM.IsSome) then
                                            Some hour
                                        else None))
                            Weather.createVerticalSeries sample hours ["NOAA NOMADS"; "NOAA GFS"])
                    return profiles |> List.fold (fun state item ->
                        match state, item with
                        | Ok values, Ok value -> Ok(value :: values)
                        | Error issue, _ | _, Error issue -> Error issue) (Ok []) |> Result.map List.rev
        }

        let unavailable () = Task.FromResult(Error(ProviderUnavailable "NOAA GFS adapter supplies atmospheric profiles only."))

        interface Weather.IWeatherProvider with
            member _.GetSurface(_, ct) = ct.ThrowIfCancellationRequested(); unavailable ()
            member _.GetSurfaceWindow(_, _, _, ct) = ct.ThrowIfCancellationRequested(); Task.FromResult(Error(ProviderUnavailable "NOAA GFS adapter supplies atmospheric profiles only."))
            member _.GetVertical(samples, ct) = task {
                match samples with
                | [] -> return Ok []
                | _ ->
                    let start = samples |> List.minBy _.ArrivalUtc |> _.ArrivalUtc
                    let finish = samples |> List.maxBy _.ArrivalUtc |> _.ArrivalUtc
                    return! retrieve samples start finish ct
            }

        interface Weather.IWeatherVerticalWindowProvider with
            member _.GetVerticalWindow(samples, start, finish, ct) = retrieve samples start finish ct

        interface Weather.IWeatherCachedVerticalWindowProvider with
            member _.GetVerticalWindowCached(samples, start, finish, ct) = retrieveCached samples start finish ct

        interface Weather.IWeatherProviderIdentity with
            member _.Name = "NOAA GFS"

        new(client, configured, gate, cache, requestGate) =
            NoaaGfsVerticalProvider(client, configured, gate, cache, requestGate, fun () -> DateTimeOffset.UtcNow)

        new(client, configured, gate, cache) =
            NoaaGfsVerticalProvider(client, configured, gate, cache, NoaaGfsRequestGate(), fun () -> DateTimeOffset.UtcNow)
