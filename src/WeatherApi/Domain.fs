namespace WeatherApi

open System

module Domain =
    [<Measure>] type m
    [<Measure>] type km
    [<Measure>] type s
    [<Measure>] type h

    type Position = { Latitude: float; Longitude: float }
    type RouteRequest = {
        Positions: Position list
        DepartureUtc: DateTimeOffset
        AverageSpeed: float<km/h>
        IncludeVerticalProfile: bool
        SampleCount: int option
    }
    type QualityFlag = MissingElevation | InterpolatedElevation | MissingWeather | BelowTerrain | OutsideVerticalCoverage | ApproximateHeightReference | VerticalProfileUnavailable
    type TimedSample = {
        Position: Position
        Distance: float<km>
        ArrivalUtc: DateTimeOffset
        TerrainElevation: float<m> option
    }
    type SurfaceWeather = {
        TemperatureC: float option
        ApparentTemperatureC: float option
        PrecipitationMm: float option
        SnowfallWaterEquivalentMm: float option
        PrecipitationProbabilityPercent: float option
        PrecipitationIntervalStartUtc: DateTimeOffset option
        PrecipitationIntervalEndUtc: DateTimeOffset option
        WindSpeed: float<m/s> option
        WindDirectionDegrees: float option
        WindGusts: float<m/s> option
        WeatherCode: int option
    }
    type VerticalWeather = {
        Altitude: float<m>
        PressureHpa: float option
        TemperatureC: float option
        RelativeHumidityPercent: float option
        WindSpeed: float<m/s> option
        WindDirectionDegrees: float option
        CloudCoverPercent: float option
    }
    type ProviderMetadata = {
        Provider: string
        Model: string
        RetrievedAtUtc: DateTimeOffset
        ModelRunUtc: DateTimeOffset option
        ElevationSource: string
        HeightReference: string
        VerticalProfileHeightReference: string option
        Attribution: string list
    }
    type ForecastSample = {
        RouteSample: TimedSample
        Surface: SurfaceWeather
        VerticalProfile: VerticalWeather list option
        QualityFlags: QualityFlag list
    }
    type PointForecast = {
        Position: Position
        StartUtc: DateTimeOffset
        EndUtc: DateTimeOffset
        Samples: ForecastSample list
        ArrivalUtc: DateTimeOffset option
    }
    type Forecast = {
        Id: Guid
        Distance: float<km>
        Duration: float<s>
        Samples: ForecastSample list
        StartPointForecast: PointForecast
        DestinationPointForecast: PointForecast
        Metadata: ProviderMetadata
        ExpiresAtUtc: DateTimeOffset
    }
    type ValidationIssue = { Field: string; Message: string }
    type AppError =
        | MalformedJson of string
        | Validation of ValidationIssue list
        | MissingCoverage of string
        | ProviderUnavailable of string
        | ProviderTimeout of string
        | ResultNotFound of Guid
