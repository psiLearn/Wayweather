namespace WeatherApi

open System
open Domain
open Weather

module Interpolation =
    type ResultAtArrival = {
        Weather: SurfaceWeather
        QualityFlags: QualityFlag list
    }

    let private exact (time: DateTimeOffset) (hours: HourlyWeather list) =
        hours |> List.tryFind (fun hour -> hour.TimeUtc = time)

    let private bracket (time: DateTimeOffset) (hours: HourlyWeather list) =
        hours
        |> List.pairwise
        |> List.tryFind (fun (before, after) -> before.TimeUtc < time && time < after.TimeUtc)

    let private fraction time (before: HourlyWeather) (after: HourlyWeather) =
        let span = (after.TimeUtc - before.TimeUtc).TotalSeconds
        (time - before.TimeUtc).TotalSeconds / span

    let private interpolateValue (time: DateTimeOffset) (select: HourlyWeather -> float option) (hours: HourlyWeather list) =
        match exact time hours with
        | Some hour -> select hour
        | None ->
            match bracket time hours with
            | Some(before, after) ->
                match select before, select after with
                | Some left, Some right ->
                    let amount = fraction time before after
                    let value = left + (right - left) * amount
                    if Double.IsFinite value then Some value else None
                | _ -> None
            | None -> None

    let private vector (speed: float<m/s> option) (direction: float option) =
        match speed, direction with
        | Some speed, Some degrees when speed >= 0.0<m/s> && Double.IsFinite degrees ->
            let radians = degrees * Math.PI / 180.0
            Some(-float speed * sin radians, -float speed * cos radians)
        | _ -> None

    let private windAt (time: DateTimeOffset) (hours: HourlyWeather list) =
        let fromHour (hour: HourlyWeather) = vector hour.Weather.WindSpeed hour.Weather.WindDirectionDegrees
        let toWind (east, north) =
            let speed = sqrt (east * east + north * north)
            if not (Double.IsFinite speed) then None, None
            else
                let direction =
                    if speed < 1e-9 then None
                    else Some((atan2 (-east) (-north) * 180.0 / Math.PI + 360.0) % 360.0)
                Some(speed * 1.0<m/s>), direction
        match exact time hours with
        | Some hour ->
            match fromHour hour with
            | Some components -> toWind components
            | None -> None, None
        | None ->
            match bracket time hours with
            | Some(before, after) ->
                match fromHour before, fromHour after with
                | Some(leftEast, leftNorth), Some(rightEast, rightNorth) ->
                    let amount = fraction time before after
                    (leftEast + (rightEast - leftEast) * amount,
                     leftNorth + (rightNorth - leftNorth) * amount)
                    |> toWind
                | _ -> None, None
            | None -> None, None

    let private nearestCode (time: DateTimeOffset) (hours: HourlyWeather list) =
        hours
        |> List.fold (fun closest hour ->
            match closest with
            | None -> Some hour
            | Some current when abs (hour.TimeUtc - time).TotalSeconds < abs (current.TimeUtc - time).TotalSeconds -> Some hour
            | _ -> closest) None
        |> Option.bind (fun hour -> hour.Weather.WeatherCode)

    let private precipitationAt (time: DateTimeOffset) (hours: HourlyWeather list) =
        match hours |> List.tryFind (fun hour -> hour.TimeUtc = time) with
        | Some hour -> Some hour.Weather
        | None ->
            hours
            |> List.tryFind (fun hour ->
                hour.Weather.PrecipitationMm.IsSome
                && (hour.Weather.PrecipitationIntervalStartUtc |> Option.exists (fun start -> start <= time))
                && (hour.Weather.PrecipitationIntervalEndUtc |> Option.exists (fun finish -> time < finish)))
            |> Option.map _.Weather

    let atArrival (series: SurfaceSeries) : Result<ResultAtArrival, AppError> =
        let arrival = series.Sample.ArrivalUtc
        let hours = series.Hours
        let windSpeed, windDirection = windAt arrival hours
        let precipitation = precipitationAt arrival hours
        let weather = {
            TemperatureC = interpolateValue arrival _.Weather.TemperatureC hours
            ApparentTemperatureC = interpolateValue arrival _.Weather.ApparentTemperatureC hours
            PrecipitationMm = precipitation |> Option.bind _.PrecipitationMm
            SnowfallWaterEquivalentMm = precipitation |> Option.bind _.SnowfallWaterEquivalentMm
            PrecipitationProbabilityPercent = interpolateValue arrival _.Weather.PrecipitationProbabilityPercent hours
            PrecipitationIntervalStartUtc = precipitation |> Option.bind _.PrecipitationIntervalStartUtc
            PrecipitationIntervalEndUtc = precipitation |> Option.bind _.PrecipitationIntervalEndUtc
            WindSpeed = windSpeed
            WindDirectionDegrees = windDirection
            WindGusts = interpolateValue arrival (_.Weather.WindGusts >> Option.map float) hours |> Option.map (fun value -> value * 1.0<m/s>)
            WeatherCode = nearestCode arrival hours
        }
        let missingValue =
            [ weather.TemperatureC; weather.ApparentTemperatureC; weather.PrecipitationMm
              weather.PrecipitationProbabilityPercent; weather.WindSpeed |> Option.map float
              weather.WindGusts |> Option.map float; weather.WeatherCode |> Option.map float ]
            |> List.exists Option.isNone
        let missingDirection =
            match weather.WindSpeed, weather.WindDirectionDegrees with
            | Some speed, None when speed = 0.0<m/s> -> false
            | _, None -> true
            | _ -> false
        let missing = missingValue || missingDirection
        if weather.TemperatureC.IsNone then
            Error(MissingCoverage "Weather series does not contain values bracketing the sample arrival.")
        else
            Ok { Weather = weather; QualityFlags = if missing then [MissingWeather] else [] }
