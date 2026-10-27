namespace WeatherApi

open System
open Domain

/// Horizontal great-circle geometry on a mean-radius spherical Earth.
module Route =
    let private earthRadiusKm = 6371.0088
    let private radians degrees = degrees * Math.PI / 180.0
    let private degrees radians = radians * 180.0 / Math.PI

    type SamplingOptions = {
        MaxVertices: int
        MaxSamples: int
        MaxDistance: float<km>
        MaxInterval: float<h>
    }
    type TimedRoute = {
        TotalDistance: float<km>
        Duration: float<s>
        Samples: TimedSample list
    }

    let samplingOptions (options: WeatherApiOptions) = {
        MaxVertices = options.MaxVertices
        MaxSamples = options.MaxSamples
        MaxDistance = options.MaxSampleDistanceKm * 1.0<km>
        MaxInterval = options.MaxSampleIntervalMinutes / 60.0 * 1.0<h>
    }

    let private error field message = Error(Validation [{ Field = field; Message = message }])
    let private positive value = Double.IsFinite value && value > 0.0
    let private validPosition (position: Position) =
        Double.IsFinite position.Latitude && Double.IsFinite position.Longitude
        && abs position.Latitude <= 90.0 && abs position.Longitude <= 180.0

    let private samePosition (a: Position) (b: Position) =
        a.Latitude = b.Latitude
        && (abs a.Latitude = 90.0 || a.Longitude = b.Longitude || abs (a.Longitude - b.Longitude) = 360.0)

    let private removeConsecutiveDuplicates positions =
        positions
        |> List.fold (fun kept position ->
            match kept with
            | previous :: _ when samePosition previous position -> kept
            | _ -> position :: kept) []
        |> List.rev

    let private longitudeDelta a b =
        let delta = b - a
        if delta > 180.0 then delta - 360.0
        elif delta < -180.0 then delta + 360.0
        else delta

    let private centralAngle (a: Position) (b: Position) =
        let lat1, lat2 = radians a.Latitude, radians b.Latitude
        let delta = radians (longitudeDelta a.Longitude b.Longitude)
        let x = cos lat2 * sin delta
        let y = cos lat1 * sin lat2 - sin lat1 * cos lat2 * cos delta
        let dot = sin lat1 * sin lat2 + cos lat1 * cos lat2 * cos delta
        atan2 (sqrt (x*x + y*y)) dot

    let distance (a: Position) (b: Position) : float<km> =
        centralAngle a b * earthRadiusKm * 1.0<km>

    let private interpolate (a: Position) (b: Position) angle fraction =
        if fraction <= 0.0 then a
        elif fraction >= 1.0 then b
        else
            let vector position =
                let lat, lon = radians position.Latitude, radians position.Longitude
                cos lat * cos lon, cos lat * sin lon, sin lat
            let ax, ay, az = vector a
            let bx, by, bz = vector b
            let left, right = sin ((1.0 - fraction) * angle) / sin angle, sin (fraction * angle) / sin angle
            let x, y, z = left*ax + right*bx, left*ay + right*by, left*az + right*bz
            { Latitude = degrees (atan2 z (sqrt (x*x + y*y))); Longitude = degrees (atan2 y x) }

    let private arrival (departure: DateTimeOffset) speed distance =
        let seconds = float (distance / speed) * 3600.0
        let utc = departure.ToUniversalTime()
        let remainingTicks = DateTimeOffset.MaxValue.Ticks - utc.Ticks
        if not (Double.IsFinite seconds) || seconds < 0.0 || seconds > float remainingTicks / float TimeSpan.TicksPerSecond then
            error "averageSpeedKmh" "Travel duration exceeds the supported timestamp range."
        else
            let ticks = Decimal.Round(decimal seconds * decimal TimeSpan.TicksPerSecond, 0, MidpointRounding.ToEven)
            if ticks > decimal remainingTicks then
                error "averageSpeedKmh" "Travel duration exceeds the supported timestamp range."
            else Ok(utc.AddTicks(int64 ticks))

    type private PreparedRoute = {
        Segments: (Position * Position) array
        Angles: float array
        CumulativeKm: float array
        TotalDistance: float<km>
    }

    let private prepareSegments positions =
        let segments = positions |> List.pairwise |> List.toArray
        let angles = segments |> Array.map (fun (a, b) -> centralAngle a b)
        // Antipodal endpoints do not uniquely determine a path; require an intermediate waypoint.
        if angles |> Array.exists (fun angle -> Math.PI - angle < 1e-10 || angle <= 0.0) then
            error "path.coordinates" "A segment is degenerate or antipodal; supply an intermediate waypoint."
        else
            let cumulative = angles |> Array.scan (fun total angle -> total + angle * earthRadiusKm) 0.0
            Ok {
                Segments = segments
                Angles = angles
                CumulativeKm = cumulative
                TotalDistance = Array.last cumulative * 1.0<km>
            }

    let private samplingIntervalCount (options: SamplingOptions) speed total requestedCount =
        match requestedCount with
        | Some count when count < 2 || count > options.MaxSamples ->
            error "sampleCount" $"Sample count must be between 2 and {options.MaxSamples}."
        | Some count -> Ok(count - 1)
        | None ->
            let spacing = min options.MaxDistance (speed * options.MaxInterval)
            let count = ceil (float (total / spacing)) |> max 1.0
            if not (Double.IsFinite count) || count > float (options.MaxSamples - 1) then
                error "path.coordinates" "Route sampling exceeds the configured sample limit."
            else Ok(int count)

    let private generateSamples (request: RouteRequest) (route: PreparedRoute) count =
        let firstPosition, lastPosition = List.head request.Positions, List.last request.Positions
        let mutable segmentIndex = 0
        let samples =
            [ for index in 0 .. count do
                let travelled =
                    if index = count then float route.TotalDistance
                    else float route.TotalDistance * float index / float count
                while segmentIndex < route.Segments.Length - 1 && route.CumulativeKm[segmentIndex + 1] < travelled do
                    segmentIndex <- segmentIndex + 1
                let a, b = route.Segments[segmentIndex]
                let fraction = (travelled - route.CumulativeKm[segmentIndex]) / (route.CumulativeKm[segmentIndex + 1] - route.CumulativeKm[segmentIndex])
                let position =
                    if index = 0 then firstPosition
                    elif index = count then lastPosition
                    else interpolate a b route.Angles[segmentIndex] fraction
                yield
                    arrival request.DepartureUtc request.AverageSpeed (travelled * 1.0<km>)
                    |> Result.map (fun time -> {
                        Position = position
                        Distance = travelled * 1.0<km>
                        ArrivalUtc = time
                        TerrainElevation = None
                    }) ]
        match samples |> List.tryPick (function Error issue -> Some issue | _ -> None) with
        | Some issue -> Error issue
        | None -> Ok(samples |> List.choose (function Ok value -> Some value | _ -> None))

    let private sample (options: SamplingOptions) (request: RouteRequest) positions =
        prepareSegments positions
        |> Result.bind (fun route ->
            samplingIntervalCount options request.AverageSpeed route.TotalDistance request.SampleCount
            |> Result.bind (fun count ->
                arrival request.DepartureUtc request.AverageSpeed route.TotalDistance
                |> Result.bind (fun endTime ->
                    generateSamples request route count
                    |> Result.map (fun samples -> {
                        TotalDistance = route.TotalDistance
                        Duration = (endTime - request.DepartureUtc.ToUniversalTime()).TotalSeconds * 1.0<s>
                        Samples = samples
                    }))))

    let create (options: SamplingOptions) (request: RouteRequest) : Result<TimedRoute, AppError> =
        if options.MaxVertices < 2 || options.MaxSamples < 2
           || not (positive (float options.MaxDistance) && positive (float options.MaxInterval)) then
            error "sampling" "Sampling limits must be positive and allow at least two vertices and samples."
        elif not (positive (float request.AverageSpeed)) then
            error "averageSpeedKmh" "A positive finite speed is required."
        elif isNull (box request.Positions) || request.Positions.Length < 2 || request.Positions.Length > options.MaxVertices then
            error "path.coordinates" "Route vertex count is outside the configured limits."
        elif request.Positions |> List.exists (validPosition >> not) then
            error "path.coordinates" "Coordinates must be finite and within geographic bounds."
        else
            let positions = removeConsecutiveDuplicates request.Positions
            if positions.Length < 2 then error "path.coordinates" "At least two distinct consecutive positions are required."
            else sample options request positions
