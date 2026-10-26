namespace WeatherApi

open System
open System.Threading
open System.Threading.Tasks
open Microsoft.Extensions.Options
open Domain

module ForecastService =
    type IClock =
        abstract UtcNow: DateTimeOffset

    type IProvideClock =
        abstract Clock: IClock

    type IProvideWeatherApiOptions =
        abstract WeatherApiOptions: WeatherApiOptions

    type IProvideElevationProvider =
        abstract ElevationProvider: Elevation.IElevationProvider

    type IProvideWeatherProvider =
        abstract WeatherProvider: Weather.IWeatherProvider

    type SystemClock() =
        interface IClock with
            member _.UtcNow = DateTimeOffset.UtcNow

    /// The production environment groups the capabilities used by forecast creation.
    type Environment(
        configured: IOptions<WeatherApiOptions>,
        elevationProvider: Elevation.IElevationProvider,
        weatherProvider: Weather.IWeatherProvider,
        clock: IClock) =
        interface IProvideClock with
            member _.Clock = clock
        interface IProvideWeatherApiOptions with
            member _.WeatherApiOptions = configured.Value
        interface IProvideElevationProvider with
            member _.ElevationProvider = elevationProvider
        interface IProvideWeatherProvider with
            member _.WeatherProvider = weatherProvider

    let private validateProviderAlignment (enriched: Elevation.EnrichedSample list) (series: Weather.SurfaceSeries list) =
        if enriched.Length <> series.Length then
            Error(ProviderUnavailable "Weather provider returned a different number of samples than requested.")
        elif List.map (fun (item: Weather.SurfaceSeries) -> item.Sample) series
             <> List.map (fun (item: Elevation.EnrichedSample) -> item.Sample) enriched then
            Error(ProviderUnavailable "Weather provider changed the requested sample order or values.")
        else Ok()

    let private buildForecast (env: #IProvideClock) (options: WeatherApiOptions) (route: Route.TimedRoute)
        (enriched: Elevation.EnrichedSample list) (weather: Weather.SurfaceSeries list) =
        validateProviderAlignment enriched weather
        |> Result.bind (fun () ->
            let samples =
                List.zip enriched weather
                |> List.map (fun (elevation, series) ->
                    Interpolation.atArrival series
                    |> Result.map (fun interpolated -> {
                        RouteSample = elevation.Sample
                        Surface = interpolated.Weather
                        VerticalProfile = None
                        QualityFlags = List.distinct (elevation.QualityFlags @ interpolated.QualityFlags)
                    }))
            samples
            |> List.fold (fun state result ->
                match state, result with
                | Ok accumulated, Ok sample -> Ok(sample :: accumulated)
                | Error error, _ | _, Error error -> Error error) (Ok [])
            |> Result.map List.rev
            |> Result.bind (fun forecastSamples ->
                match enriched, weather with
                | firstElevation :: _, firstWeather :: _ ->
                    let elevation = firstElevation.Provenance
                    let source = firstWeather.Metadata
                    Ok {
                        Id = Guid.NewGuid()
                        Distance = route.TotalDistance
                        Duration = route.Duration
                        Samples = forecastSamples
                        Metadata = {
                            Provider = source.Provider
                            Model = source.Model
                            RetrievedAtUtc = source.RetrievedAtUtc
                            ModelRunUtc = source.ModelRunUtc
                            ElevationSource = elevation.Dataset
                            HeightReference = elevation.VerticalReference
                            Attribution = List.distinct (elevation.Attribution @ source.Attribution)
                        }
                        ExpiresAtUtc = env.Clock.UtcNow.AddMinutes(float options.ResultTtlMinutes)
                    }
                | _ -> Error(ProviderUnavailable "Providers returned no samples for a valid route.")))

    /// Creates a complete surface forecast using only provider-backed capabilities in env.
    let create<'env when 'env :> IProvideWeatherApiOptions and 'env :> IProvideElevationProvider and 'env :> IProvideWeatherProvider and 'env :> IProvideClock>
        (env: 'env) (request: RouteRequest) (cancellationToken: CancellationToken) = task {
        cancellationToken.ThrowIfCancellationRequested()
        let options = env.WeatherApiOptions
        match Configuration.validate options with
        | _ :: _ as issues ->
            return Error(Validation(issues |> List.map (fun message -> { Field = "configuration"; Message = message })))
        | [] ->
            if request.IncludeVerticalProfile then
                return Error(Validation [{ Field = "includeVerticalProfile"; Message = "Vertical weather profiles are not available yet." }])
            else
                match Route.create (Route.samplingOptions options) request with
                | Error issue -> return Error issue
                | Ok route ->
                    match! env.ElevationProvider.Enrich(route.Samples, cancellationToken) with
                    | Error issue -> return Error issue
                    | Ok enriched ->
                        cancellationToken.ThrowIfCancellationRequested()
                        match! env.WeatherProvider.GetSurface(enriched |> List.map _.Sample, cancellationToken) with
                        | Error issue -> return Error issue
                        | Ok weather ->
                            cancellationToken.ThrowIfCancellationRequested()
                            return buildForecast env options route enriched weather
    }
