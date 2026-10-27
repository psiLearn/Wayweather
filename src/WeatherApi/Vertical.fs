namespace WeatherApi

open System
open Domain
open Weather

/// Converts provider pressure surfaces to the documented above-ground route cross-section.
module Vertical =
    let earthRadiusM = 6_371_000.0
    let heightReference = "spherical-earth-msl (approximate; terrain origin assumed coincident)"
    let altitudeGridM = [0.0 .. 500.0 .. 12_000.0]

    type ResultAtArrival = {
        Profile: VerticalWeather list option
        QualityFlags: QualityFlag list
    }

    type private GridValue = {
        AltitudeM: float
        PressureHpa: float option
        TemperatureC: float option
        RelativeHumidityPercent: float option
        EastWindMs: float option
        NorthWindMs: float option
        CloudCoverPercent: float option
    }

    let geopotentialToGeometric (height: float) =
        if Double.IsFinite height && height >= 0.0 && height < earthRadiusM then
            let geometric = earthRadiusM * height / (earthRadiusM - height)
            if Double.IsFinite geometric then Some geometric else None
        else None

    let private windComponents (speed: float<m/s> option) (direction: float option) =
        match speed, direction with
        | Some speed, Some direction when speed >= 0.0<m/s> && Double.IsFinite direction && direction >= 0.0 && direction <= 360.0 ->
            let radians = direction * Math.PI / 180.0
            Some(-float speed * sin radians, -float speed * cos radians)
        | _ -> None

    let private interpolateScalar target (levels: PressureLevelWeather list) select terrain =
        let prepared =
            levels
            |> List.map (fun level ->
                let altitude = level.GeopotentialHeightM |> Option.bind geopotentialToGeometric
                let altitude = altitude |> Option.filter (fun value -> value > float terrain)
                altitude, select level)
        let exact =
            prepared
            |> List.tryPick (fun (altitude, value) ->
                match altitude, value with
                | Some height, Some number when abs (height - target) < 0.01 -> Some number
                | _ -> None)
        match exact with
        | Some value -> Some value
        | None ->
            prepared
            |> List.pairwise
            |> List.tryPick (fun ((leftHeight, leftValue), (rightHeight, rightValue)) ->
                match leftHeight, leftValue, rightHeight, rightValue with
                | Some low, Some a, Some high, Some b when low < target && target < high ->
                    let fraction = (target - low) / (high - low)
                    let value = a + (b - a) * fraction
                    if Double.IsFinite value then Some value else None
                | _ -> None)

    let private gridAt terrain (hour: HourlyVerticalWeather) =
        altitudeGridM
        |> List.map (fun altitude ->
            let components level = windComponents level.WindSpeed level.WindDirectionDegrees
            {
                AltitudeM = altitude
                PressureHpa =
                    interpolateScalar altitude hour.Levels (fun level -> Some(log(float level.PressureHpa))) terrain
                    |> Option.map exp
                TemperatureC = interpolateScalar altitude hour.Levels _.TemperatureC terrain
                RelativeHumidityPercent = interpolateScalar altitude hour.Levels _.RelativeHumidityPercent terrain
                EastWindMs = interpolateScalar altitude hour.Levels (fun level -> components level |> Option.map fst) terrain
                NorthWindMs = interpolateScalar altitude hour.Levels (fun level -> components level |> Option.map snd) terrain
                CloudCoverPercent = interpolateScalar altitude hour.Levels _.CloudCoverPercent terrain
            })

    let private scalarAt time select (hours: (DateTimeOffset * 'value) list) =
        match hours |> List.tryFind (fun (hourTime, _) -> hourTime = time) with
        | Some(_, value) -> select value
        | None ->
            match hours |> List.pairwise |> List.tryFind (fun ((before, _), (after, _)) -> before < time && time < after) with
            | Some((beforeTime, before), (afterTime, after)) ->
                match select before, select after with
                | Some left, Some right ->
                    let amount = (time - beforeTime).TotalSeconds / (afterTime - beforeTime).TotalSeconds
                    let value = left + (right - left) * amount
                    if Double.IsFinite value then Some value else None
                | _ -> None
            | None -> None

    let private profileAtArrival (sample: TimedSample) (series: VerticalSeries) =
        let terrain = sample.TerrainElevation
        match terrain with
        | None -> { Profile = None; QualityFlags = [MissingElevation; VerticalProfileUnavailable] }
        | Some terrain ->
            let hours = series.Hours
            let sampledHours = hours |> List.map (fun hour -> hour.TimeUtc, gridAt terrain hour)
            let atTime select =
                scalarAt sample.ArrivalUtc select sampledHours
            let eastAt altitude = atTime (List.tryFind (fun value -> value.AltitudeM = altitude) >> Option.bind _.EastWindMs)
            let northAt altitude = atTime (List.tryFind (fun value -> value.AltitudeM = altitude) >> Option.bind _.NorthWindMs)
            let interpolateField selector altitude =
                atTime (List.tryFind (fun value -> value.AltitudeM = altitude) >> Option.bind (selector))
            let profile =
                altitudeGridM
                |> List.map (fun altitude ->
                    let east = eastAt altitude
                    let north = northAt altitude
                    let windSpeed, windDirection =
                        match east, north with
                        | Some east, Some north ->
                            let speed = sqrt (east * east + north * north)
                            let direction =
                                if speed < 1e-9 then None
                                else Some((atan2 (-east) (-north) * 180.0 / Math.PI + 360.0) % 360.0)
                            Some(speed * 1.0<m/s>), direction
                        | _ -> None, None
                    {
                        Altitude = altitude * 1.0<m>
                        PressureHpa = interpolateField _.PressureHpa altitude
                        TemperatureC = interpolateField _.TemperatureC altitude
                        RelativeHumidityPercent = interpolateField _.RelativeHumidityPercent altitude
                        WindSpeed = windSpeed
                        WindDirectionDegrees = windDirection
                        CloudCoverPercent = interpolateField _.CloudCoverPercent altitude
                    })
            let hasTemperature = profile |> List.exists (fun level -> level.TemperatureC.IsSome)
            let hasData = profile |> List.exists (fun level ->
                level.TemperatureC.IsSome || level.RelativeHumidityPercent.IsSome
                || level.WindSpeed.IsSome || level.CloudCoverPercent.IsSome)
            let belowTerrain = altitudeGridM |> List.exists (fun altitude -> altitude <= float terrain)
            let outsideCoverage = profile |> List.exists (fun level -> float level.Altitude > float terrain && level.TemperatureC.IsNone)
            let coverageAboveTerrain =
                profile |> List.exists (fun level -> float level.Altitude > float terrain && level.TemperatureC.IsSome)
            let flags =
                [ if belowTerrain then yield BelowTerrain
                  if hasData then yield ApproximateHeightReference
                  if not coverageAboveTerrain || outsideCoverage then yield OutsideVerticalCoverage
                  if not hasData then yield VerticalProfileUnavailable ]
            { Profile = (if hasData then Some profile else None); QualityFlags = flags }

    /// Interpolates pressure levels vertically and in time without extrapolation.
    let atArrival (sample: TimedSample) (series: VerticalSeries) =
        profileAtArrival sample series
