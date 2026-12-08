namespace WeatherApi

open System
open System.Threading
open System.Threading.Tasks
open Microsoft.Extensions.Options
open Domain

module ForecastService =
    type private PointForecastWindow = {
        StartUtc: DateTimeOffset
        EndUtc: DateTimeOffset
    }

    type private EndpointForecasts = {
        Start: PointForecast
        Destination: PointForecast
    }

    type private ValidatedRouteRequest = {
        Options: WeatherApiOptions
        Route: Route.TimedRoute
        Window: PointForecastWindow
    }

    type LocationChart = {
        PointForecast: PointForecast
        Metadata: ProviderMetadata
    }

    let private floorHour (time: DateTimeOffset) =
        let utc = time.ToUniversalTime()
        DateTimeOffset(utc.Year, utc.Month, utc.Day, utc.Hour, 0, 0, TimeSpan.Zero)

    let private ceilHour (time: DateTimeOffset) =
        let roundedDown = floorHour time
        if roundedDown = time.ToUniversalTime() then roundedDown else roundedDown.AddHours 1.0

    let private pointForecastWindow (now: DateTimeOffset) (departure: DateTimeOffset) (arrival: DateTimeOffset) (horizonEnd: DateTimeOffset) =
        let currentHour = floorHour now
        let departureHour = floorHour departure
        if departureHour <= DateTimeOffset.MinValue.AddDays 1.0 then
            Error(MissingCoverage "The endpoint forecast window exceeds the supported timestamp range.")
        else
            let departureContextStart = departureHour.AddDays(-1.0)
            let arrivalContextStart = (ceilHour arrival).AddDays(-9.0)
            let latestWindowStart = horizonEnd.AddDays(-9.0)
            let startUtc = max currentHour (min latestWindowStart (max departureContextStart arrivalContextStart))
            let endUtc = startUtc.AddDays 9.0
            if endUtc > horizonEnd then
                Error(MissingCoverage "The provider forecast horizon cannot contain a nine-day endpoint window.")
            else
                Ok { StartUtc = startUtc; EndUtc = endUtc }

    let private latestDeparture (horizonEnd: DateTimeOffset) (duration: float<s>) =
        let duration = TimeSpan.FromSeconds(float duration)
        let availableTimeline = horizonEnd - DateTimeOffset.MinValue
        if duration > availableTimeline then None
        else Some(horizonEnd - duration)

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

    let private verticalProviderAligned (enriched: Elevation.EnrichedSample list) (series: Weather.VerticalSeries list) =
        enriched.Length = series.Length
        && List.map (fun (item: Weather.VerticalSeries) -> item.Sample) series
           = List.map (fun (item: Elevation.EnrichedSample) -> item.Sample) enriched

    let private attachPointProfiles (expected: TimedSample list) (series: Weather.VerticalSeries list) (endpoints: EndpointForecasts) =
        let expectedPositions = expected |> List.map _.Position
        let actualPositions = series |> List.map (fun item -> item.Sample.Position)
        if expected.Length <> 2 || series.Length <> 2 || expectedPositions <> actualPositions then
            endpoints
        else
            let attach (point: PointForecast) (profileSeries: Weather.VerticalSeries) : PointForecast =
                let samples =
                    point.Samples
                    |> List.map (fun sample ->
                        let result = Vertical.atArrival sample.RouteSample profileSeries
                        { sample with VerticalProfile = result.Profile; QualityFlags = List.distinct(sample.QualityFlags @ result.QualityFlags) })
                { point with Samples = samples }
            match series with
            | startProfile :: [destinationProfile] -> {
                Start = attach endpoints.Start startProfile
                Destination = attach endpoints.Destination destinationProfile
              }
            | _ -> endpoints

    let private createPointForecast (position: Position) elevation startUtc endUtc arrivalUtc (location: Weather.LocationForecast) =
        let samples =
            location.Hours
            |> List.map (fun hour ->
                let routeSample = {
                    Position = position
                    Distance = 0.0<km>
                    ArrivalUtc = hour.TimeUtc
                    TerrainElevation = elevation
                }
                {
                    RouteSample = routeSample
                    Surface = hour.Weather
                    VerticalProfile = None
                    QualityFlags = []
                })
        {
            Position = position
            StartUtc = startUtc
            EndUtc = endUtc
            Samples = samples
            ArrivalUtc = arrivalUtc
        }

    let private fetchLocationWindow (elevationProvider: Elevation.IElevationProvider) (weatherProvider: Weather.IWeatherProvider)
        (position: Position) (startUtc: DateTimeOffset) (endUtc: DateTimeOffset) (cancellationToken: CancellationToken) = task {
        let sample = { Position = position; Distance = 0.0<km>; ArrivalUtc = startUtc; TerrainElevation = None }
        match! elevationProvider.Enrich([sample], cancellationToken) with
        | Error issue -> return Error issue
        | Ok [ enriched ] when enriched.Sample.Position = position ->
            let windowSample = { enriched.Sample with ArrivalUtc = startUtc }
            match! weatherProvider.GetSurfaceWindow([windowSample], startUtc, endUtc, cancellationToken) with
            | Error issue -> return Error issue
            | Ok [ location ] when location.Position = position -> return Ok(enriched, location)
            | Ok _ -> return Error(ProviderUnavailable "Weather provider returned an unexpected location or number of forecasts.")
        | Ok _ -> return Error(ProviderUnavailable "Elevation provider returned an unexpected location or number of results.")
    }

    let private fetchLocationVerticalWindow (weatherProvider: Weather.IWeatherProvider) (sample: TimedSample)
        (startUtc: DateTimeOffset) (endUtc: DateTimeOffset) (cancellationToken: CancellationToken) = task {
        match weatherProvider with
        | :? Weather.IWeatherFastVerticalWindowProvider as provider ->
            match! provider.GetVerticalWindowFast([sample], startUtc, endUtc, cancellationToken) with
            | Ok profiles -> return Some profiles
            | Error _ -> return None
        | :? Weather.IWeatherVerticalWindowProvider as provider ->
            match! provider.GetVerticalWindow([sample], startUtc, endUtc, cancellationToken) with
            | Ok profiles -> return Some profiles
            | Error _ -> return None
        | _ -> return None
    }

    let private attachLocationProfile (position: Position) (profiles: Weather.VerticalSeries list) (point: PointForecast) =
        match profiles with
        | [profile] when profile.Sample.Position = position ->
            let samples =
                point.Samples
                |> List.map (fun sample ->
                    let result = Vertical.atArrival sample.RouteSample profile
                    { sample with VerticalProfile = result.Profile; QualityFlags = List.distinct(sample.QualityFlags @ result.QualityFlags) })
            { point with Samples = samples }, profile.Attribution
        | _ -> point, []

    /// Fetches the elevation and provider window for one location and assembles the chart data.
    let createLocationForecast<'env when 'env :> IProvideWeatherApiOptions and 'env :> IProvideElevationProvider and 'env :> IProvideWeatherProvider and 'env :> IProvideClock>
        (env: 'env) (position: Position) (startUtc: DateTimeOffset) (cancellationToken: CancellationToken) = task {
        let options = env.WeatherApiOptions
        match Configuration.validate options with
        | _ :: _ as issues ->
            return Error(Validation(issues |> List.map (fun message -> { Field = "configuration"; Message = message })))
        | [] when startUtc > DateTimeOffset.MaxValue.AddDays(-float options.ForecastHorizonDays) ->
            return Error(Validation [{ Field = "startTime"; Message = "is too late to fit the configured forecast window." }])
        | [] ->
            let endUtc = startUtc.AddDays(float options.ForecastHorizonDays)
            let now = env.Clock.UtcNow
            let earliestStart = floorHour now
            let latestEnd = floorHour (now.AddDays(float options.ForecastHorizonDays))
            if floorHour startUtc < earliestStart || floorHour endUtc > latestEnd then
                return Error(Validation [{ Field = "startTime"; Message = $"The complete {options.ForecastHorizonDays}-day chart window must fit within the current forecast horizon." }])
            else
                match! fetchLocationWindow env.ElevationProvider env.WeatherProvider position startUtc endUtc cancellationToken with
                | Error issue -> return Error issue
                | Ok (enriched, location) ->
                    let sample = { enriched.Sample with ArrivalUtc = startUtc }
                    let! vertical = fetchLocationVerticalWindow env.WeatherProvider sample startUtc endUtc cancellationToken
                    cancellationToken.ThrowIfCancellationRequested()
                    let point = createPointForecast position enriched.Sample.TerrainElevation startUtc endUtc None location
                    let point, verticalAttribution =
                        vertical
                        |> Option.map (fun profiles -> attachLocationProfile position profiles point)
                        |> Option.defaultValue (point, [])
                    let source = location.Metadata
                    let metadata = {
                        Provider = source.Provider
                        Model = source.Model
                        RetrievedAtUtc = source.RetrievedAtUtc
                        ModelRunUtc = source.ModelRunUtc
                        ElevationSource = enriched.Provenance.Dataset
                        HeightReference = enriched.Provenance.VerticalReference
                        VerticalProfileHeightReference = Some Vertical.heightReference
                        Attribution = List.distinct (enriched.Provenance.Attribution @ source.Attribution @ verticalAttribution)
                    }
                    return Ok { PointForecast = point; Metadata = metadata }
    }

    let private pointForecasts (route: Route.TimedRoute) (enriched: Elevation.EnrichedSample list)
        (window: PointForecastWindow) (locations: Weather.LocationForecast list) =
        match enriched, List.tryLast enriched, List.tryLast route.Samples, locations with
        | first :: _, Some enrichedDestination, Some destination, startLocation :: destinationLocation :: [] ->
            if startLocation.Position <> first.Sample.Position || destinationLocation.Position <> destination.Position then
                Error(ProviderUnavailable "Weather provider changed an endpoint position or order.")
            else
                Ok {
                    Start = createPointForecast first.Sample.Position first.Sample.TerrainElevation window.StartUtc window.EndUtc (Some destination.ArrivalUtc) startLocation
                    Destination = createPointForecast destination.Position enrichedDestination.Sample.TerrainElevation window.StartUtc window.EndUtc (Some destination.ArrivalUtc) destinationLocation
                }
        | _ -> Error(ProviderUnavailable "Weather provider returned an unexpected number of endpoint forecasts.")

    let private buildForecast (env: #IProvideClock) (options: WeatherApiOptions) (route: Route.TimedRoute)
        (enriched: Elevation.EnrichedSample list) (weather: Weather.SurfaceSeries list)
        (vertical: Weather.VerticalSeries list option) verticalRequested
        (startPointForecast: PointForecast) (destinationPointForecast: PointForecast) =
        validateProviderAlignment enriched weather
        |> Result.bind (fun () ->
            let samples =
                List.zip enriched weather
                |> List.map (fun (elevation, series) ->
                    Interpolation.atArrival series
                    |> Result.map (fun interpolated ->
                        let verticalResult: Vertical.ResultAtArrival =
                            match verticalRequested, vertical with
                            | false, _ -> { Profile = None; QualityFlags = [] }
                            | true, Some profiles ->
                                profiles
                                |> List.tryFind (fun profile -> profile.Sample = elevation.Sample)
                                |> Option.map (Vertical.atArrival elevation.Sample)
                                |> Option.defaultValue { Profile = None; QualityFlags = [VerticalProfileUnavailable] }
                            | true, None -> { Profile = None; QualityFlags = [VerticalProfileUnavailable] }
                        {
                            RouteSample = elevation.Sample
                            Surface = interpolated.Weather
                            VerticalProfile = verticalResult.Profile
                            QualityFlags = List.distinct (elevation.QualityFlags @ interpolated.QualityFlags @ verticalResult.QualityFlags)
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
                            VerticalProfileHeightReference = if verticalRequested then Some Vertical.heightReference else None
                            Attribution =
                                List.distinct (
                                    elevation.Attribution
                                    @ source.Attribution
                                    @ (vertical |> Option.defaultValue [] |> List.collect _.Attribution))
                        }
                        ExpiresAtUtc = env.Clock.UtcNow.AddMinutes(float options.ResultTtlMinutes)
                        StartPointForecast = startPointForecast
                        DestinationPointForecast = destinationPointForecast
                    }
                | _ -> Error(ProviderUnavailable "Providers returned no samples for a valid route.")))

    let private routePointForecastWindow (options: WeatherApiOptions) (now: DateTimeOffset) (request: RouteRequest)
        (route: Route.TimedRoute) (horizonEnd: DateTimeOffset) =
        match route.Samples |> List.tryLast with
        | None -> Error(ProviderUnavailable "The timed route did not include a destination sample.")
        | Some _ when request.DepartureUtc > DateTimeOffset.MaxValue.AddDays(-9.0) ->
            Error(MissingCoverage "The nine-day endpoint forecast window exceeds the supported timestamp range.")
        | Some destination when destination.ArrivalUtc > horizonEnd ->
            match latestDeparture horizonEnd route.Duration with
            | Some latest ->
                let latestText = latest.ToString("yyyy-MM-dd HH:mm 'UTC'", Globalization.CultureInfo.InvariantCulture)
                Error(Validation [ {
                    Field = "departureTime"
                    Message = $"Destination arrival exceeds the configured {options.ForecastHorizonDays}-day provider horizon. For this route, depart by {latestText}."
                } ])
            | None ->
                Error(Validation [ {
                    Field = "averageSpeedKmh"
                    Message = "The route duration exceeds the provider forecast horizon; no departure time fits this route."
                } ])
        | Some destination -> pointForecastWindow now request.DepartureUtc destination.ArrivalUtc horizonEnd

    let private validateRouteRequest<'env when 'env :> IProvideWeatherApiOptions and 'env :> IProvideClock>
        (env: 'env) (request: RouteRequest) =
        let options = env.WeatherApiOptions
        match Configuration.validate options with
        | _ :: _ as issues ->
            Error(Validation(issues |> List.map (fun message -> { Field = "configuration"; Message = message })))
        | [] ->
            match Route.create (Route.samplingOptions options) request with
            | Error issue -> Error issue
            | Ok route ->
                let horizonEnd = floorHour (env.Clock.UtcNow.AddDays(float options.ForecastHorizonDays))
                routePointForecastWindow options env.Clock.UtcNow request route horizonEnd
                |> Result.map (fun window -> { Options = options; Route = route; Window = window })

    let private loadBaseRouteData<'env when 'env :> IProvideElevationProvider and 'env :> IProvideWeatherProvider>
        (env: 'env) (route: Route.TimedRoute) (cancellationToken: CancellationToken) = task {
        match! env.ElevationProvider.Enrich(route.Samples, cancellationToken) with
        | Error issue -> return Error issue
        | Ok enriched ->
            cancellationToken.ThrowIfCancellationRequested()
            match! env.WeatherProvider.GetSurface(enriched |> List.map _.Sample, cancellationToken) with
            | Error issue -> return Error issue
            | Ok weather ->
                cancellationToken.ThrowIfCancellationRequested()
                return Ok(enriched, weather)
    }

    let private loadEndpointForecasts<'env when 'env :> IProvideWeatherProvider>
        (env: 'env) (route: Route.TimedRoute) (enriched: Elevation.EnrichedSample list)
        (window: PointForecastWindow) (cancellationToken: CancellationToken) = task {
        let endpoints =
            match enriched, List.tryLast route.Samples with
            | first :: _, Some destination -> [ first.Sample; destination ]
            | _ -> []
        let windowSamples = endpoints |> List.map (fun sample -> { sample with ArrivalUtc = window.StartUtc })
        match! env.WeatherProvider.GetSurfaceWindow(windowSamples, window.StartUtc, window.EndUtc, cancellationToken) with
        | Error issue -> return Error issue
        | Ok locations ->
            return pointForecasts route enriched window locations |> Result.map (fun forecasts -> windowSamples, forecasts)
    }

    let private loadEndpointProfiles<'env when 'env :> IProvideWeatherProvider>
        (env: 'env) (includeProfiles: bool) (windowSamples: TimedSample list) (window: PointForecastWindow)
        (endpoints: EndpointForecasts) (cancellationToken: CancellationToken) = task {
        if not includeProfiles then return endpoints
        else
            match env.WeatherProvider with
            | :? Weather.IWeatherFastVerticalWindowProvider as provider ->
                match! provider.GetVerticalWindowFast(windowSamples, window.StartUtc, window.EndUtc, cancellationToken) with
                | Ok profiles -> return attachPointProfiles windowSamples profiles endpoints
                | Error _ -> return endpoints
            | :? Weather.IWeatherVerticalWindowProvider as provider ->
                match! provider.GetVerticalWindow(windowSamples, window.StartUtc, window.EndUtc, cancellationToken) with
                | Ok profiles -> return attachPointProfiles windowSamples profiles endpoints
                | Error _ -> return endpoints
            | _ -> return endpoints
    }

    let private selectRouteWeather<'env when 'env :> IProvideWeatherProvider>
        (env: 'env) (enriched: Elevation.EnrichedSample list) (weather: Weather.SurfaceSeries list)
        (cancellationToken: CancellationToken) = task {
        let fallbackSelected =
            match env.WeatherProvider with
            | :? Weather.IWeatherProviderSelection as selection -> selection.IsUsingEcmwfFallback
            | _ -> false
        let routeWeatherUsesFallback = weather |> List.exists (fun series -> series.Metadata.Provider <> "ECMWF Open Data")
        if fallbackSelected && routeWeatherUsesFallback then
            return! env.WeatherProvider.GetSurface(enriched |> List.map _.Sample, cancellationToken)
        else return Ok weather
    }

    let private loadRouteProfiles<'env when 'env :> IProvideWeatherProvider>
        (env: 'env) (includeProfiles: bool) (enriched: Elevation.EnrichedSample list) (cancellationToken: CancellationToken) = task {
        if not includeProfiles then return None
        else
            match! env.WeatherProvider.GetVertical(enriched |> List.map _.Sample, cancellationToken) with
            | Error _ -> return None
            | Ok profiles when verticalProviderAligned enriched profiles -> return Some profiles
            | Ok _ -> return None
    }

    /// Creates a route forecast; unavailable optional vertical data is represented as gaps and quality flags.
    let create<'env when 'env :> IProvideWeatherApiOptions and 'env :> IProvideElevationProvider and 'env :> IProvideWeatherProvider and 'env :> IProvideClock>
        (env: 'env) (request: RouteRequest) (cancellationToken: CancellationToken) = task {
        cancellationToken.ThrowIfCancellationRequested()
        match validateRouteRequest env request with
        | Error issue -> return Error issue
        | Ok validated ->
            match! loadBaseRouteData env validated.Route cancellationToken with
            | Error issue -> return Error issue
            | Ok(enriched, weather) ->
                match! loadEndpointForecasts env validated.Route enriched validated.Window cancellationToken with
                | Error issue -> return Error issue
                | Ok(windowSamples, endpoints) ->
                    cancellationToken.ThrowIfCancellationRequested()
                    let! endpoints = loadEndpointProfiles env request.IncludeVerticalProfile windowSamples validated.Window endpoints cancellationToken
                    match! selectRouteWeather env enriched weather cancellationToken with
                    | Error issue -> return Error issue
                    | Ok forecastWeather ->
                        let! profiles = loadRouteProfiles env request.IncludeVerticalProfile enriched cancellationToken
                        return buildForecast env validated.Options validated.Route enriched forecastWeather profiles request.IncludeVerticalProfile endpoints.Start endpoints.Destination
    }
