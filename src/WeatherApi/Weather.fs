namespace WeatherApi

open System
open System.Collections.Generic
open System.Globalization
open System.IO
open System.Net.Http
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Microsoft.Extensions.Options
open Domain

module Weather =
    type HourlyWeather = { TimeUtc: DateTimeOffset; Weather: SurfaceWeather }
    type PressureLevelWeather = {
        PressureHpa: int
        GeopotentialHeightM: float option
        TemperatureC: float option
        RelativeHumidityPercent: float option
        WindSpeed: float<m/s> option
        WindDirectionDegrees: float option
        CloudCoverPercent: float option
    }
    type HourlyVerticalWeather = { TimeUtc: DateTimeOffset; Levels: PressureLevelWeather list }
    type Metadata = {
        Provider: string
        Model: string
        RetrievedAtUtc: DateTimeOffset
        ModelRunUtc: DateTimeOffset option
        GridPosition: Position
        ForecastElevation: float<m> option
        Attribution: string list
    }
    type LocationForecast = { Position: Position; Hours: HourlyWeather list; Metadata: Metadata }
    /// Only the provider parser can construct a series with verified arrival coverage.
    type SurfaceSeries = private {
        RouteSample: TimedSample
        Values: HourlyWeather list
        Source: Metadata
    } with
        member this.Sample = this.RouteSample
        member this.Hours = this.Values
        member this.Metadata = this.Source

    type VerticalSeries = private {
        RouteSample: TimedSample
        Values: HourlyVerticalWeather list
        SourceAttribution: string list
    } with
        member this.Sample = this.RouteSample
        member this.Hours = this.Values
        member this.Attribution = this.SourceAttribution

    let createVerticalSeries sample hours attribution =
        let times = hours |> List.map _.TimeUtc
        if times.IsEmpty || (times |> List.pairwise |> List.exists (fun (previous, next) -> previous >= next)) then
            Error(ProviderUnavailable "Atmospheric provider returned an empty or unordered time series.")
        else Ok { RouteSample = sample; Values = hours; SourceAttribution = attribution }

    type IWeatherProvider =
        abstract GetSurface: TimedSample list * CancellationToken -> Task<Result<SurfaceSeries list, AppError>>
        abstract GetSurfaceWindow: TimedSample list * DateTimeOffset * DateTimeOffset * CancellationToken -> Task<Result<LocationForecast list, AppError>>
        abstract GetVertical: TimedSample list * CancellationToken -> Task<Result<VerticalSeries list, AppError>>

    type IWeatherVerticalWindowProvider =
        abstract GetVerticalWindow: TimedSample list * DateTimeOffset * DateTimeOffset * CancellationToken -> Task<Result<VerticalSeries list, AppError>>

    /// Retrieves a chart window using only quick profile sources; partial coverage is acceptable.
    type IWeatherFastVerticalWindowProvider =
        abstract GetVerticalWindowFast: TimedSample list * DateTimeOffset * DateTimeOffset * CancellationToken -> Task<Result<VerticalSeries list, AppError>>

    /// Reads a vertical window from existing cache entries only and never performs network access.
    type IWeatherCachedVerticalWindowProvider =
        abstract GetVerticalWindowCached: TimedSample list * DateTimeOffset * DateTimeOffset * CancellationToken -> Task<Result<VerticalSeries list, AppError>>

    type IWeatherProviderSelection =
        abstract IsUsingEcmwfFallback: bool

    type IWeatherProviderIdentity =
        abstract Name: string

    /// Keeps one provider for the forecast after a transient primary-provider failure.
    type EcmwfFallbackWeatherProvider(primary: IWeatherProvider, fallback: IWeatherProvider) =
        let mutable fallbackSelected = 0

        let invoke (primaryCall: unit -> Task<Result<'value, AppError>>) (fallbackCall: unit -> Task<Result<'value, AppError>>) = task {
            if Threading.Volatile.Read(&fallbackSelected) = 1 then return! fallbackCall ()
            else
                match! primaryCall () with
                | Error(ProviderUnavailable _ | ProviderTimeout _) ->
                    Threading.Interlocked.Exchange(&fallbackSelected, 1) |> ignore
                    return! fallbackCall ()
                | result -> return result
        }

        interface IWeatherProvider with
            member _.GetSurface(samples, ct) =
                invoke (fun () -> primary.GetSurface(samples, ct)) (fun () -> fallback.GetSurface(samples, ct))
            member _.GetSurfaceWindow(samples, start, finish, ct) =
                invoke
                    (fun () -> primary.GetSurfaceWindow(samples, start, finish, ct))
                    (fun () -> fallback.GetSurfaceWindow(samples, start, finish, ct))
            member _.GetVertical(samples, ct) =
                primary.GetVertical(samples, ct)

        interface IWeatherVerticalWindowProvider with
            member _.GetVerticalWindow(samples, start, finish, ct) =
                let getWindow (provider: IWeatherProvider) =
                    match provider with
                    | :? IWeatherVerticalWindowProvider as windowProvider -> windowProvider.GetVerticalWindow(samples, start, finish, ct)
                    | _ -> Task.FromResult(Error(ProviderUnavailable "Weather provider does not supply vertical forecast windows."))
                getWindow primary

        interface IWeatherFastVerticalWindowProvider with
            member _.GetVerticalWindowFast(samples, start, finish, ct) =
                let getWindow (provider: IWeatherProvider) =
                    match provider with
                    | :? IWeatherVerticalWindowProvider as windowProvider -> windowProvider.GetVerticalWindow(samples, start, finish, ct)
                    | _ -> Task.FromResult(Error(ProviderUnavailable "Weather provider does not supply vertical forecast windows."))
                getWindow primary

        interface IWeatherProviderIdentity with
            member _.Name =
                match primary with
                | :? IWeatherProviderIdentity as identity -> identity.Name
                | _ -> primary.GetType().Name

        interface IWeatherProviderSelection with
            member _.IsUsingEcmwfFallback = Threading.Volatile.Read(&fallbackSelected) = 1

    /// Keeps atmospheric failover independent from the selected surface-weather provider.
    type VerticalFallbackWeatherProvider(
        primary: IWeatherProvider,
        fastFallbacks: IWeatherProvider list,
        fallbacks: IWeatherProvider list,
        usePrimaryForFastWindow: bool) =
        let isRecoverable = function
            | ProviderUnavailable _ | ProviderTimeout _ | MissingCoverage _ -> true
            | _ -> false

        let providers: IWeatherProvider list = primary :: fallbacks

        let hasUsableProfile (samples: TimedSample list) (series: VerticalSeries list) =
            samples.Length = series.Length
            && List.map (fun (item: VerticalSeries) -> item.Sample) series = samples
            && (series
                |> List.forall (fun (item: VerticalSeries) ->
                    item.Hours
                    |> List.exists (fun hour ->
                        hour.Levels
                        |> List.exists (fun level -> level.TemperatureC.IsSome && level.GeopotentialHeightM.IsSome))))

        let usableTimes (item: VerticalSeries) =
            item.Hours
            |> List.choose (fun hour ->
                if hour.Levels |> List.exists (fun level -> level.TemperatureC.IsSome && level.GeopotentialHeightM.IsSome) then
                    Some hour.TimeUtc
                else None)

        let hasArrivalCoverage (samples: TimedSample list) (series: VerticalSeries list) =
            List.zip samples series
            |> List.forall (fun ((sample: TimedSample), (item: VerticalSeries)) ->
                let times = usableTimes item
                let before = times |> List.filter (fun time -> time <= sample.ArrivalUtc) |> List.tryLast
                let after = times |> List.tryFind (fun time -> time >= sample.ArrivalUtc)
                before.IsSome && after.IsSome)

        let windowCoverageSpan (start: DateTimeOffset) (finish: DateTimeOffset) (series: VerticalSeries list) =
            let spans =
                series
                |> List.map (fun (item: VerticalSeries) ->
                    match usableTimes item |> List.tryHead, usableTimes item |> List.tryLast with
                    | Some first, Some last ->
                        let coveredStart = max start first
                        let coveredEnd = min finish last
                        max TimeSpan.Zero (coveredEnd - coveredStart)
                    | _ -> TimeSpan.Zero)
            match spans with [] -> TimeSpan.Zero | _ -> List.min spans

        let providerName (provider: IWeatherProvider) =
            match provider with
            | :? IWeatherProviderIdentity as identity -> identity.Name
            | _ -> provider.GetType().Name

        let measureProvider (provider: IWeatherProvider) (operation: unit -> Task<Result<'value, AppError>>) = task {
            let started = Diagnostics.Stopwatch.StartNew()
            try return! operation ()
            finally Telemetry.recordVerticalProviderDuration (providerName provider) started.Elapsed.TotalMilliseconds
        }

        let rec tryVertical (samples: TimedSample list) (ct: CancellationToken) (remaining: IWeatherProvider list) (lastFailure: AppError option) = task {
            match remaining with
            | [] -> return Error(defaultArg lastFailure (ProviderUnavailable "No atmospheric fallback provider is configured."))
            | provider :: rest ->
                match! measureProvider provider (fun () -> provider.GetVertical(samples, ct)) with
                | Ok values when hasUsableProfile samples values && hasArrivalCoverage samples values -> return Ok values
                | Ok _ -> return! tryVertical samples ct rest (Some(MissingCoverage "Atmospheric provider does not bracket every requested arrival."))
                | Error issue when isRecoverable issue -> return! tryVertical samples ct rest (Some issue)
                | Error issue -> return Error issue
        }

        let rec tryVerticalWindow (samples: TimedSample list) (start: DateTimeOffset) (finish: DateTimeOffset) (ct: CancellationToken) allowCacheOnly
            (remaining: IWeatherProvider list) (lastFailure: AppError option) (bestPartial: (TimeSpan * VerticalSeries list) option) = task {
            match remaining with
            | [] ->
                match bestPartial with
                | Some(_, values) -> return Ok values
                | None -> return Error(defaultArg lastFailure (ProviderUnavailable "No atmospheric fallback provider is configured."))
            | provider :: rest ->
                match allowCacheOnly, provider with
                | true, (:? IWeatherCachedVerticalWindowProvider as cachedProvider) ->
                    match! measureProvider provider (fun () -> cachedProvider.GetVerticalWindowCached(samples, start, finish, ct)) with
                    | Ok values when hasUsableProfile samples values ->
                        let span = windowCoverageSpan start finish values
                        if span >= finish - start then return Ok values
                        else
                            let best =
                                match bestPartial with
                                | Some(previousSpan, _) when previousSpan >= span -> bestPartial
                                | _ -> Some(span, values)
                            return! tryVerticalWindow samples start finish ct true rest lastFailure best
                    | Ok _ -> return! tryVerticalWindow samples start finish ct true rest (Some(MissingCoverage "Cached atmospheric data contains no usable temperature profile.")) bestPartial
                    | Error issue when isRecoverable issue -> return! tryVerticalWindow samples start finish ct true rest (Some issue) bestPartial
                    | Error issue -> return Error issue
                | _, (:? IWeatherVerticalWindowProvider as windowProvider) ->
                    match! measureProvider provider (fun () -> windowProvider.GetVerticalWindow(samples, start, finish, ct)) with
                    | Ok values when hasUsableProfile samples values ->
                        let span = windowCoverageSpan start finish values
                        if span >= finish - start then return Ok values
                        else
                            let best =
                                match bestPartial with
                                | Some(previousSpan, _) when previousSpan >= span -> bestPartial
                                | _ -> Some(span, values)
                            return! tryVerticalWindow samples start finish ct allowCacheOnly rest lastFailure best
                    | Ok _ -> return! tryVerticalWindow samples start finish ct allowCacheOnly rest (Some(MissingCoverage "Atmospheric provider returned no usable temperature profile.")) bestPartial
                    | Error issue when isRecoverable issue -> return! tryVerticalWindow samples start finish ct allowCacheOnly rest (Some issue) bestPartial
                    | Error issue -> return Error issue
                | _ -> return! tryVerticalWindow samples start finish ct allowCacheOnly rest lastFailure bestPartial
        }

        interface IWeatherProvider with
            member _.GetSurface(samples, ct) = primary.GetSurface(samples, ct)
            member _.GetSurfaceWindow(samples, start, finish, ct) = primary.GetSurfaceWindow(samples, start, finish, ct)
            member _.GetVertical(samples, ct) = tryVertical samples ct providers None

        interface IWeatherVerticalWindowProvider with
            member _.GetVerticalWindow(samples, start, finish, ct) = tryVerticalWindow samples start finish ct false providers None None

        interface IWeatherFastVerticalWindowProvider with
            member _.GetVerticalWindowFast(samples, start, finish, ct) =
                let fastProviders = if usePrimaryForFastWindow then primary :: fastFallbacks else fastFallbacks
                tryVerticalWindow samples start finish ct true fastProviders None None

        new(primary, fallbacks) = VerticalFallbackWeatherProvider(primary, [], fallbacks, true)
        new(primary, fastFallbacks, fallbacks) = VerticalFallbackWeatherProvider(primary, fastFallbacks, fallbacks, true)

        interface IWeatherProviderSelection with
            member _.IsUsingEcmwfFallback =
                match primary with
                | :? IWeatherProviderSelection as selection -> selection.IsUsingEcmwfFallback
                | _ -> false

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
        "temperature_2m"; "apparent_temperature"; "precipitation"; "snowfall"; "precipitation_probability"
        "wind_speed_10m"; "wind_direction_10m"; "wind_gusts_10m"; "weather_code"
    ]
    let private pressureLevels = [1000; 925; 850; 700; 500; 300]
    let private verticalFields =
        pressureLevels
        |> List.collect (fun level ->
            [ for name in ["temperature"; "relative_humidity"; "wind_speed"; "wind_direction"; "geopotential_height"; "cloud_cover"] do
                  yield $"{name}_{level}hPa" ])
    let private bad message = Error(ProviderUnavailable ("Weather response: " + message))
    let private unsuccessfulResponse (response: HttpResponseMessage) (ct: CancellationToken) = task {
        let maxDiagnosticBodyBytes = 4096L
        let! body =
            let content = response.Content
            if isNull content
               || not content.Headers.ContentLength.HasValue
               || content.Headers.ContentLength.Value > maxDiagnosticBodyBytes then
                Task.FromResult ""
            else task {
                try
                    return! content.ReadAsStringAsync(ct)
                with
                | :? OperationCanceledException -> return raise (OperationCanceledException(ct))
                | :? IOException
                | :? HttpRequestException -> return ""
            }
        let providerReason =
            try
                use document = JsonDocument.Parse body
                let root = document.RootElement
                if root.ValueKind = JsonValueKind.Object then
                    match root.TryGetProperty("reason") with
                    | true, reason when reason.ValueKind = JsonValueKind.String ->
                        let message = reason.GetString() |> Option.ofObj |> Option.map (String.filter (Char.IsControl >> not))
                        message
                    | _ -> None
                else None
            with :? JsonException -> None
        let providerReason =
            providerReason
            |> Option.map _.Trim()
            |> Option.filter (String.IsNullOrWhiteSpace >> not)
            |> Option.map (fun message -> if message.Length > 300 then message.Substring(0, 300) else message)
        let status = $"HTTP {int response.StatusCode} ({response.StatusCode})"
        let message =
            match providerReason with
            | Some reason -> $"Weather provider returned {status}: {reason}"
            | None -> $"Weather provider returned {status}."
        return Error(ProviderUnavailable message)
    }
    let private traverse parse values =
        List.fold (fun state value ->
            match state, parse value with
            | Ok accumulated, Ok parsed -> Ok(parsed :: accumulated)
            | Error issue, _ | _, Error issue -> Error issue) (Ok []) values
        |> Result.map List.rev

    let private lookup key (values: Dictionary<string, 'a>) =
        if isNull values then None
        else match values.TryGetValue key with true, value -> Some value | _ -> None

    let private unitConversions: Map<string * string, float -> float> =
        [ ("temperature_2m", "°C"), id
          ("temperature_2m", "°F"), (fun value -> (value - 32.0) / 1.8)
          ("apparent_temperature", "°C"), id
          ("apparent_temperature", "°F"), (fun value -> (value - 32.0) / 1.8)
          ("precipitation", "mm"), id
          ("precipitation", "inch"), (fun value -> value * 25.4)
          ("snowfall", "cm"), (fun value -> value * 10.0 / 7.0)
          ("snowfall", "inch"), (fun value -> value * 25.4 / 7.0)
          ("precipitation_probability", "%"), id
          ("wind_direction_10m", "°"), id
          ("weather_code", "wmo code"), id
          ("wind_speed_10m", "m/s"), id
          ("wind_speed_10m", "km/h"), (fun value -> value / 3.6)
          ("wind_speed_10m", "mph"), (fun value -> value * 0.44704)
          ("wind_speed_10m", "kn"), (fun value -> value * 1852.0 / 3600.0)
          ("wind_gusts_10m", "m/s"), id
          ("wind_gusts_10m", "km/h"), (fun value -> value / 3.6)
          ("wind_gusts_10m", "mph"), (fun value -> value * 0.44704)
          ("wind_gusts_10m", "kn"), (fun value -> value * 1852.0 / 3600.0) ]
        |> Map.ofList

    let private conversion field unitName =
        match Map.tryFind (field, unitName) unitConversions with
        | Some convert -> Ok convert
        | None -> bad ("Unsupported or missing units for " + field + ".")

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
                if times |> List.pairwise |> List.exists (fun (a, b) ->
                    let interval = b - a
                    interval <> TimeSpan.FromHours(1.0)
                    && interval <> TimeSpan.FromHours(3.0)
                    && interval <> TimeSpan.FromHours(6.0)) then
                    bad "Timestamps must be ordered at one-, three-, or six-hour intervals without gaps."
                else Ok times)
        | _ -> bad "Expected hourly ISO 8601 timestamps with zero UTC offset."

    let private makeHours (times: DateTimeOffset list) columns =
        let rows =
            columns |> List.fold (fun rows (field, values) ->
                List.map2 (fun row value -> Map.add field value row) rows values) (List.replicate times.Length Map.empty)
        List.map2 (fun ((index: int), (time: DateTimeOffset)) row ->
            let value field = Map.tryFind field row |> Option.flatten
            let precipitationIntervalStart =
                value "precipitation"
                |> Option.map (fun _ -> times |> List.tryItem (index - 1) |> Option.defaultValue (time.AddHours(-1.0)))
            { TimeUtc = time; Weather = {
                TemperatureC = value "temperature_2m"
                ApparentTemperatureC = value "apparent_temperature"
                PrecipitationMm = value "precipitation"
                SnowfallWaterEquivalentMm = value "snowfall"
                PrecipitationProbabilityPercent = value "precipitation_probability"
                PrecipitationIntervalStartUtc = precipitationIntervalStart
                PrecipitationIntervalEndUtc = value "precipitation" |> Option.map (fun _ -> time)
                WindSpeed = value "wind_speed_10m" |> Option.map (fun value -> value * 1.0<m/s>)
                WindDirectionDegrees = value "wind_direction_10m"
                WindGusts = value "wind_gusts_10m" |> Option.map (fun value -> value * 1.0<m/s>)
                WeatherCode = value "weather_code" |> Option.map int
            } }) (times |> List.indexed) rows

    let private covers arrival (hours: HourlyWeather list) =
        let present hour = hour.Weather.TemperatureC.IsSome
        (hours |> List.exists (fun hour -> hour.TimeUtc = arrival && present hour))
        || (hours |> List.pairwise |> List.exists (fun (a, b) -> a.TimeUtc < arrival && arrival < b.TimeUtc && present a && present b))

    let internal createSurfaceSeries (sample: TimedSample) (hours: HourlyWeather list) (metadata: Metadata) =
        if covers sample.ArrivalUtc hours then
            Ok { RouteSample = sample; Values = hours; Source = metadata }
        else
            Error(MissingCoverage "Weather does not bracket the sample arrival with available temperature values.")

    let private parseLocation model retrieved index (sample: TimedSample) dto =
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

    let private verticalConversion (field: string) (unitName: string) : Result<float -> float, AppError> =
        match field, unitName with
        | field, "°C" when field.StartsWith("temperature_") -> Ok id
        | field, "°F" when field.StartsWith("temperature_") -> Ok(fun value -> (value - 32.0) / 1.8)
        | field, "%" when field.StartsWith("relative_humidity_") || field.StartsWith("cloud_cover_") -> Ok id
        | field, "m/s" when field.StartsWith("wind_speed_") -> Ok id
        | field, "km/h" when field.StartsWith("wind_speed_") -> Ok(fun value -> value / 3.6)
        | field, "mph" when field.StartsWith("wind_speed_") -> Ok(fun value -> value * 0.44704)
        | field, "kn" when field.StartsWith("wind_speed_") -> Ok(fun value -> value * 1852.0 / 3600.0)
        | field, "°" when field.StartsWith("wind_direction_") -> Ok id
        | field, "m" when field.StartsWith("geopotential_height_") -> Ok id
        | _ -> bad ("Unsupported or missing units for " + field + ".")

    let private parseVerticalColumn (count: int) (dto: LocationDto) (field: string) =
        match lookup field dto.hourly with
        | None -> Ok(field, List.replicate count None)
        | Some values when values.ValueKind = JsonValueKind.Array && values.GetArrayLength() = count ->
            match lookup field dto.hourly_units with
            | None -> bad ("Missing units for " + field + ".")
            | Some unitName ->
                verticalConversion field unitName
                |> Result.bind (fun convert -> values.EnumerateArray() |> Seq.toList |> traverse (parseNumber convert))
                |> Result.bind (fun parsed ->
                    let inRange = function
                        | None -> true
                        | Some value when field.StartsWith("relative_humidity_") || field.StartsWith("cloud_cover_") -> value >= 0.0 && value <= 100.0
                        | Some value when field.StartsWith("wind_speed_") -> value >= 0.0
                        | Some value when field.StartsWith("wind_direction_") -> value >= 0.0 && value <= 360.0
                        | Some _ -> true
                    if parsed |> List.exists (inRange >> not) then bad ("Out-of-range measurement for " + field + ".")
                    else Ok(field, parsed))
        | _ -> bad ("Misaligned array for " + field + ".")

    let private makeVerticalHours (times: DateTimeOffset list) (columns: (string * float option list) list) =
        let rows =
            columns |> List.fold (fun rows (field, values) ->
                List.map2 (fun row value -> Map.add field value row) rows values) (List.replicate times.Length Map.empty)
        List.map2 (fun time row ->
            let value field = Map.tryFind field row |> Option.flatten
            { TimeUtc = time
              Levels =
                pressureLevels
                |> List.map (fun pressure ->
                    let key name = $"{name}_{pressure}hPa"
                    { PressureHpa = pressure
                      GeopotentialHeightM = value (key "geopotential_height")
                      TemperatureC = value (key "temperature")
                      RelativeHumidityPercent = value (key "relative_humidity")
                      WindSpeed = value (key "wind_speed") |> Option.map (fun speed -> speed * 1.0<m/s>)
                      WindDirectionDegrees = value (key "wind_direction")
                      CloudCoverPercent = value (key "cloud_cover") }) }) times rows

    let private atmosphericAttribution model =
        match model with
        | "gfs_global" -> ["Open-Meteo"; "NOAA GFS"]
        | "dwd_icon_seamless" -> ["Open-Meteo"; "DWD ICON Seamless"]
        | _ -> ["Open-Meteo"; model]

    let private parseVerticalLocation model index sample dto =
        if isNull (box dto) || not dto.latitude.HasValue || not dto.longitude.HasValue
           || not (Double.IsFinite dto.latitude.Value && Double.IsFinite dto.longitude.Value)
           || abs dto.latitude.Value > 90.0 || abs dto.longitude.Value > 180.0
           || (dto.location_id.HasValue && dto.location_id.Value <> index) then
            bad "Invalid vertical location metadata or location order."
        else
            parseTimes dto
            |> Result.bind (fun times ->
                verticalFields |> traverse (parseVerticalColumn times.Length dto)
                |> Result.map (makeVerticalHours times)
                |> Result.map (fun hours -> { RouteSample = sample; Values = hours; SourceAttribution = atmosphericAttribution model }))

    let private parseVerticalResponse model (samples: TimedSample list) body =
        try
            use document = JsonDocument.Parse(body: string)
            let locations =
                match document.RootElement.ValueKind with
                | JsonValueKind.Object -> [document.RootElement]
                | JsonValueKind.Array -> document.RootElement.EnumerateArray() |> Seq.toList
                | _ -> []
            if locations.Length <> samples.Length then bad "Vertical location count mismatch."
            else
                List.zip samples locations |> List.indexed
                |> traverse (fun (index, (sample, json)) ->
                    let dto = JsonSerializer.Deserialize<LocationDto>(json.GetRawText())
                    parseVerticalLocation model index sample dto)
        with :? JsonException -> bad "Malformed vertical JSON or incompatible property type."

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
    let private prepareBatch (samples: TimedSample list) =
        match samples with
        | [] -> Error(Validation [{ Field = "samples"; Message = "Weather batch must not be empty." }])
        | first :: rest ->
            let start = rest |> List.fold (fun earliest sample -> min earliest (floorHour sample.ArrivalUtc)) (floorHour first.ArrivalUtc)
            let last = rest |> List.fold (fun latest sample -> max latest (floorHour sample.ArrivalUtc)) (floorHour first.ArrivalUtc)
            if last > DateTimeOffset.MaxValue.AddHours(-1.0) then Error(MissingCoverage "Arrival cannot be bracketed within the supported timestamp range.")
            else Ok { Samples = samples; Start = start; End = last.AddHours(1.0) }

    let private prepareWindowBatches (options: WeatherApiOptions) (samples: TimedSample list) (start: DateTimeOffset) (finish: DateTimeOffset) =
        let startUtc = floorHour start
        let endUtc = floorHour finish
        match samples with
        | [] -> Error(Validation [{ Field = "samples"; Message = "Weather window must include at least one position." }])
        | _ when endUtc < startUtc -> Error(Validation [{ Field = "forecastWindow"; Message = "Forecast window end must not precede its start." }])
        | _ when endUtc - startUtc > TimeSpan.FromDays(float options.ForecastHorizonDays) ->
            Error(Validation [{ Field = "forecastWindow"; Message = $"Point forecast window cannot exceed {options.ForecastHorizonDays} days." }])
        | _ when endUtc > DateTimeOffset.MaxValue.AddHours(-1.0) -> Error(MissingCoverage "Forecast window exceeds the supported timestamp range.")
        | _ ->
            samples
            |> List.chunkBySize options.ForecastBatchSize
            |> List.map (fun batch -> { Samples = batch; Start = startUtc; End = endUtc })
            |> Ok

    let private coversWindow start finish (hours: HourlyWeather list) =
        match hours |> List.tryHead, hours |> List.tryLast with
        | Some first, Some last -> first.TimeUtc <= start && last.TimeUtc >= finish
        | _ -> false

    let private overlapsVerticalWindow start finish (hours: HourlyVerticalWeather list) =
        hours |> List.exists (fun hour -> hour.TimeUtc >= start && hour.TimeUtc <= finish)

    let private requestUri (options: WeatherApiOptions) model requestedFields batch =
        let numbers (select: TimedSample -> float) = batch.Samples |> List.map (fun sample -> (select sample).ToString("R", CultureInfo.InvariantCulture)) |> String.concat ","
        let elevations = batch.Samples |> List.choose _.TerrainElevation
        let parameters = [
            "latitude", numbers (fun sample -> sample.Position.Latitude)
            "longitude", numbers (fun sample -> sample.Position.Longitude)
            "models", model
            "hourly", String.concat "," requestedFields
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

    type OpenMeteoWeatherProvider(
        client: HttpClient,
        configured: IOptions<WeatherApiOptions>,
        sharedGate: UpstreamGate,
        sharedCache: BoundedAsyncCache<Result<string, AppError>>,
        model: string) =
        let options = configured.Value
        let activeGate = sharedGate
        let activeCache = sharedCache
        let fetchBatch requestedFields parse batch (ct: CancellationToken) = task {
            let uri = requestUri options model requestedFields batch
            let cacheKey =
                String.concat "|" ["weather"; model; String.concat "," requestedFields; uri.AbsoluteUri]
            let! cached: CacheValue<Result<string, AppError>> =
                activeCache.GetOrAdd(cacheKey, ct, fun token -> task {
                    try
                        let started = Diagnostics.Stopwatch.StartNew()
                        try
                            return! Upstream.execute activeGate options client
                                (fun () -> new HttpRequestMessage(HttpMethod.Get, uri))
                                (fun response deadlineToken -> task {
                                    if not response.IsSuccessStatusCode then
                                        return! unsuccessfulResponse response deadlineToken
                                    else
                                        let! body = response.Content.ReadAsStringAsync(deadlineToken)
                                        deadlineToken.ThrowIfCancellationRequested()
                                        match parse batch.Samples body with
                                        | Ok _ -> return Ok body
                                        | Error issue -> return Error issue
                                }) token
                        finally
                            Telemetry.providerDuration.Record started.Elapsed.TotalMilliseconds
                    with
                    | :? OperationCanceledException when ct.IsCancellationRequested -> return raise (OperationCanceledException(ct))
                    | :? OperationCanceledException -> return Error(ProviderTimeout "Weather provider request timed out.")
                    | :? TimeoutException -> return Error(ProviderTimeout "Weather provider request timed out.")
                    | :? HttpRequestException -> return Error(ProviderUnavailable "Weather provider could not be reached.") })
            Telemetry.recordCache "weather" (cached.Disposition <> CacheMiss)
            return cached.Value |> Result.bind (parse batch.Samples)
        }
        let rec fetchAll requestedFields parse batches (ct: CancellationToken) accumulated = task {
            ct.ThrowIfCancellationRequested()
            match batches with
            | [] -> return Ok(accumulated |> List.rev |> List.concat)
            | batch :: remaining ->
                match! fetchBatch requestedFields parse batch ct with
                | Error issue -> return Error issue
                | Ok values -> return! fetchAll requestedFields parse remaining ct (values :: accumulated)
        }
        new(client, configured) =
            OpenMeteoWeatherProvider(client, configured,
                UpstreamGate configured.Value.MaxConcurrency,
                BoundedAsyncCache<Result<string, AppError>>(configured.Value.MaxStoredResults, TimeSpan.FromMinutes(float configured.Value.ForecastCacheMinutes), (fun () -> DateTimeOffset.UtcNow), Result.isOk),
                configured.Value.WeatherModel)

        new(client, configured, sharedGate, sharedCache) =
            OpenMeteoWeatherProvider(client, configured, sharedGate, sharedCache, configured.Value.WeatherModel)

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
                    | Ok batches -> return! fetchAll fields (parseResponse model) batches ct []
            }
            member _.GetSurfaceWindow(samples, start, finish, ct) = task {
                ct.ThrowIfCancellationRequested()
                let issues = Configuration.validate options
                if not issues.IsEmpty then
                    return Error(Validation(issues |> List.map (fun message -> { Field = "weather"; Message = message })))
                elif samples |> List.exists (fun sample ->
                    not (Double.IsFinite sample.Position.Latitude && Double.IsFinite sample.Position.Longitude)
                    || abs sample.Position.Latitude > 90.0 || abs sample.Position.Longitude > 180.0
                    || (sample.TerrainElevation |> Option.exists (float >> Double.IsFinite >> not))) then
                    return Error(Validation [{ Field = "samples"; Message = "Invalid weather sample coordinates or elevation." }])
                else
                    match prepareWindowBatches options samples start finish with
                    | Error issue -> return Error issue
                    | Ok batches ->
                        match! fetchAll fields (parseResponse model) batches ct [] with
                        | Error issue -> return Error issue
                        | Ok series ->
                            let startUtc = floorHour start
                            let endUtc = floorHour finish
                            if series |> List.exists (fun item -> not (coversWindow startUtc endUtc item.Hours)) then
                                return Error(MissingCoverage "Weather provider did not cover the complete requested point forecast window.")
                            else
                                return Ok(series |> List.map (fun item -> { Position = item.Sample.Position; Hours = item.Hours; Metadata = item.Metadata }))
            }
            member _.GetVertical(samples, ct) = task {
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
                    | Ok batches -> return! fetchAll verticalFields (parseVerticalResponse model) batches ct []
            }

        interface IWeatherVerticalWindowProvider with
            member _.GetVerticalWindow(samples, start, finish, ct) = task {
                ct.ThrowIfCancellationRequested()
                let issues = Configuration.validate options
                if not issues.IsEmpty then
                    return Error(Validation(issues |> List.map (fun message -> { Field = "weather"; Message = message })))
                elif samples |> List.exists (fun sample ->
                    not (Double.IsFinite sample.Position.Latitude && Double.IsFinite sample.Position.Longitude)
                    || abs sample.Position.Latitude > 90.0 || abs sample.Position.Longitude > 180.0
                    || (sample.TerrainElevation |> Option.exists (float >> Double.IsFinite >> not))) then
                    return Error(Validation [{ Field = "samples"; Message = "Invalid weather sample coordinates or elevation." }])
                else
                    match prepareWindowBatches options samples start finish with
                    | Error issue -> return Error issue
                    | Ok batches ->
                        match! fetchAll verticalFields (parseVerticalResponse model) batches ct [] with
                        | Error issue -> return Error issue
                        | Ok series ->
                            let startUtc = floorHour start
                            let endUtc = floorHour finish
                            if series |> List.exists (fun item -> not (overlapsVerticalWindow startUtc endUtc item.Hours)) then
                                return Error(MissingCoverage "Weather provider returned no vertical data inside the requested forecast window.")
                            else
                                return Ok series
            }

        interface IWeatherProviderIdentity with
            member _.Name = "Open-Meteo/" + model
