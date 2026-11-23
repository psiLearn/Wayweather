namespace WeatherApi

open System
open System.Globalization
open System.Text.Json
open System.Text.Json.Serialization
open System.Text.RegularExpressions
open Domain

module Contracts =
    /// Explicit web defaults shared with Giraffe; missing values remain JSON null.
    let jsonOptions = JsonSerializerOptions(JsonSerializerDefaults.Web, NumberHandling = JsonNumberHandling.Strict)

    [<CLIMutable>]
    type PathDto = { Type: string; Coordinates: float array array }
    [<CLIMutable>]
    type ForecastRequestDto = {
        Path: PathDto
        DepartureTime: string
        AverageSpeedKmh: Nullable<float>
        IncludeVerticalProfile: bool
        SampleCount: Nullable<int>
    }
    [<CLIMutable>]
    type SurfaceWeatherDto = {
        TemperatureC: Nullable<float>
        ApparentTemperatureC: Nullable<float>
        PrecipitationMm: Nullable<float>
        SnowfallWaterEquivalentMm: Nullable<float>
        PrecipitationProbabilityPercent: Nullable<float>
        PrecipitationIntervalStartUtc: Nullable<DateTimeOffset>
        PrecipitationIntervalEndUtc: Nullable<DateTimeOffset>
        WindSpeedMs: Nullable<float>
        WindDirectionDegrees: Nullable<float>
        WindGustsMs: Nullable<float>
        WeatherCode: Nullable<int>
    }
    [<CLIMutable>]
    type VerticalWeatherDto = {
        AltitudeM: float
        PressureHpa: Nullable<float>
        TemperatureC: Nullable<float>
        RelativeHumidityPercent: Nullable<float>
        WindSpeedMs: Nullable<float>
        WindDirectionDegrees: Nullable<float>
        CloudCoverPercent: Nullable<float>
    }
    [<CLIMutable>]
    type SampleDto = {
        Latitude: float
        Longitude: float
        TerrainElevationM: Nullable<float>
        DistanceKm: float
        ArrivalUtc: DateTimeOffset
        Surface: SurfaceWeatherDto
        VerticalProfile: VerticalWeatherDto array
        QualityFlags: string array
    }
    [<CLIMutable>]
    type MetadataDto = {
        Provider: string
        Model: string
        RetrievedAtUtc: DateTimeOffset
        ModelRunUtc: Nullable<DateTimeOffset>
        ElevationSource: string
        HeightReference: string
        VerticalProfileHeightReference: string
        Attribution: string array
    }
    [<CLIMutable>]
    type ForecastResponseDto = {
        Id: Guid
        TotalDistanceKm: float
        DurationSeconds: float
        Samples: SampleDto array
        Metadata: MetadataDto
        ExpiresAtUtc: DateTimeOffset
        ResultUrl: string
        MeteogramUrl: string
        StartMeteogramUrl: string
        DestinationMeteogramUrl: string
    }

    let private tryDeparture value =
        let pattern = @"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:\.\d{1,7})?(?:Z|[+-]\d{2}:\d{2})$"
        if String.IsNullOrWhiteSpace value || not (Regex.IsMatch(value, pattern, RegexOptions.CultureInvariant)) then None
        else
            match DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None) with
            | true, departure -> Some(departure.ToUniversalTime())
            | _ -> None

    let private invalid field message =
        Error [{ Field = field; Message = message }]

    let private validateCoordinate index (coordinate: float array) =
        if isNull coordinate || coordinate.Length <> 2
           || not (Double.IsFinite coordinate[0] && Double.IsFinite coordinate[1])
           || abs coordinate[0] > 180.0 || abs coordinate[1] > 90.0 then
            invalid $"path.coordinates[{index}]" "Expected finite [longitude, latitude] within geographic bounds."
        else Ok { Longitude = coordinate[0]; Latitude = coordinate[1] }

    // +/-180 identify the same meridian; longitude is immaterial at the poles.
    let private distinctKey (position: Position) =
        let longitude =
            if abs position.Latitude = 90.0 then 0.0
            elif position.Longitude = 180.0 then -180.0
            else position.Longitude
        position.Latitude, longitude

    let private errors = function Ok _ -> [] | Error issues -> issues

    let private validateCoordinates maxVertices (coordinates: float array array) =
        if isNull coordinates || coordinates.Length < 2 then
            invalid "path.coordinates" "At least two positions are required."
        elif coordinates.Length > maxVertices then
            invalid "path.coordinates" "Route exceeds the configured vertex limit."
        else
            let results = coordinates |> Array.mapi validateCoordinate |> Array.toList
            let issues = results |> List.collect errors
            if not issues.IsEmpty then Error issues
            else
                let positions = results |> List.choose (function Ok position -> Some position | Error _ -> None)
                if (positions |> List.distinctBy distinctKey |> List.length) < 2 then
                    invalid "path.coordinates" "At least two distinct positions are required."
                else Ok positions

    let private validatePath maxVertices (path: PathDto) =
        if isNull (box path) then invalid "path" "A GeoJSON LineString is required."
        else
            let positions = validateCoordinates maxVertices path.Coordinates
            if path.Type <> "LineString" then
                Error ({ Field = "path.type"; Message = "Expected LineString." } :: errors positions)
            else positions

    let private minimumSpeedKmh = 0.1
    let private maximumSpeedKmh = 1000.0

    let private validateSpeed (speed: Nullable<float>) =
        if not speed.HasValue
           || not (Double.IsFinite speed.Value)
           || speed.Value < minimumSpeedKmh
           || speed.Value > maximumSpeedKmh then
            invalid "averageSpeedKmh" $"A finite speed from {minimumSpeedKmh} to {maximumSpeedKmh} km/h is required."
        else Ok (speed.Value * 1.0<km/h>)

    let private validateDeparture value =
        match tryDeparture value with
        | Some utc -> Ok utc
        | None -> invalid "departureTime" "Use an ISO 8601 timestamp with seconds and Z or an explicit offset."

    let validate (maxVertices: int) (dto: ForecastRequestDto) : Result<RouteRequest, AppError> =
        if isNull (box dto) then
            Error(Validation [{ Field = "request"; Message = "A request object is required." }])
        else
            let positions = validatePath maxVertices dto.Path
            let speed = validateSpeed dto.AverageSpeedKmh
            let departure = validateDeparture dto.DepartureTime
            match positions, speed, departure with
            | Ok route, Ok averageSpeed, Ok utc ->
                let sampleCount = if dto.SampleCount.HasValue then Some dto.SampleCount.Value else None
                Ok { Positions = route; DepartureUtc = utc; AverageSpeed = averageSpeed; IncludeVerticalProfile = dto.IncludeVerticalProfile; SampleCount = sampleCount }
            | _ -> Error(Validation(errors positions @ errors speed @ errors departure))

    let parseRequest maxVertices (json: string) =
        if isNull json then Error(MalformedJson "A JSON body is required.")
        else
            try JsonSerializer.Deserialize<ForecastRequestDto>(json, jsonOptions) |> validate maxVertices
            with :? JsonException -> Error(MalformedJson "The request body does not match the JSON contract.")

    let private nullable = function Some value -> Nullable value | None -> Nullable()

    let private qualityFlag = function
        | QualityFlag.MissingElevation -> "missingElevation"
        | QualityFlag.InterpolatedElevation -> "interpolatedElevation"
        | QualityFlag.MissingWeather -> "missingWeather"
        | QualityFlag.BelowTerrain -> "belowTerrain"
        | QualityFlag.OutsideVerticalCoverage -> "outsideVerticalCoverage"
        | QualityFlag.ApproximateHeightReference -> "approximateHeightReference"
        | QualityFlag.VerticalProfileUnavailable -> "verticalProfileUnavailable"

    let toResponse (forecast: Forecast) : ForecastResponseDto =
        {
            Id = forecast.Id
            TotalDistanceKm = float forecast.Distance
            DurationSeconds = float forecast.Duration
            Samples =
                forecast.Samples
                |> List.map (fun sample ->
                    {
                        Latitude = sample.RouteSample.Position.Latitude
                        Longitude = sample.RouteSample.Position.Longitude
                        TerrainElevationM = sample.RouteSample.TerrainElevation |> Option.map float |> nullable
                        DistanceKm = float sample.RouteSample.Distance
                        ArrivalUtc = sample.RouteSample.ArrivalUtc.ToUniversalTime()
                        Surface =
                            {
                                TemperatureC = nullable sample.Surface.TemperatureC
                                ApparentTemperatureC = nullable sample.Surface.ApparentTemperatureC
                                PrecipitationMm = nullable sample.Surface.PrecipitationMm
                                SnowfallWaterEquivalentMm = nullable sample.Surface.SnowfallWaterEquivalentMm
                                PrecipitationProbabilityPercent = nullable sample.Surface.PrecipitationProbabilityPercent
                                PrecipitationIntervalStartUtc = nullable sample.Surface.PrecipitationIntervalStartUtc
                                PrecipitationIntervalEndUtc = nullable sample.Surface.PrecipitationIntervalEndUtc
                                WindSpeedMs = sample.Surface.WindSpeed |> Option.map float |> nullable
                                WindDirectionDegrees = nullable sample.Surface.WindDirectionDegrees
                                WindGustsMs = sample.Surface.WindGusts |> Option.map float |> nullable
                                WeatherCode = sample.Surface.WeatherCode |> Option.map Nullable |> Option.defaultValue (Nullable())
                            }
                        VerticalProfile =
                            sample.VerticalProfile
                            |> Option.map (List.map (fun level ->
                                {
                                    AltitudeM = float level.Altitude
                                    PressureHpa = nullable level.PressureHpa
                                    TemperatureC = nullable level.TemperatureC
                                    RelativeHumidityPercent = nullable level.RelativeHumidityPercent
                                    WindSpeedMs = level.WindSpeed |> Option.map float |> nullable
                                    WindDirectionDegrees = nullable level.WindDirectionDegrees
                                    CloudCoverPercent = nullable level.CloudCoverPercent
                                }) >> List.toArray)
                            |> Option.defaultValue null
                        QualityFlags = sample.QualityFlags |> List.map qualityFlag |> List.toArray
                    })
                |> List.toArray
            Metadata =
                {
                    Provider = forecast.Metadata.Provider
                    Model = forecast.Metadata.Model
                    RetrievedAtUtc = forecast.Metadata.RetrievedAtUtc.ToUniversalTime()
                    ModelRunUtc = nullable (forecast.Metadata.ModelRunUtc |> Option.map _.ToUniversalTime())
                    ElevationSource = forecast.Metadata.ElevationSource
                    HeightReference = forecast.Metadata.HeightReference
                    VerticalProfileHeightReference = forecast.Metadata.VerticalProfileHeightReference |> Option.defaultValue null
                    Attribution = forecast.Metadata.Attribution |> List.toArray
                }
            ExpiresAtUtc = forecast.ExpiresAtUtc.ToUniversalTime()
            ResultUrl = $"/api/v1/route-forecasts/{forecast.Id:D}"
            MeteogramUrl = $"/api/v1/route-forecasts/{forecast.Id:D}/meteogram.svg"
            StartMeteogramUrl = $"/api/v1/route-forecasts/{forecast.Id:D}/start-meteogram.svg"
            DestinationMeteogramUrl = $"/api/v1/route-forecasts/{forecast.Id:D}/destination-meteogram.svg"
        }
