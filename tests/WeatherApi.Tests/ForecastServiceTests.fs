module WeatherApi.ForecastServiceTests

open System
open System.Net
open System.Net.Http
open System.Threading
open System.Threading.Tasks
open Microsoft.Extensions.Options
open Xunit
open WeatherApi
open WeatherApi.Domain
open WeatherApi.ForecastService

type private Handler(send: HttpRequestMessage -> CancellationToken -> Task<HttpResponseMessage>) =
    inherit HttpMessageHandler()
    override _.SendAsync(request, token) = send request token

type private Clock(time: DateTimeOffset) =
    interface IClock with
        member _.UtcNow = time

type private Environment(options, elevation, weather, clock) =
    interface IProvideWeatherApiOptions with
        member _.WeatherApiOptions = options
    interface IProvideElevationProvider with
        member _.ElevationProvider = elevation
    interface IProvideWeatherProvider with
        member _.WeatherProvider = weather
    interface IProvideClock with
        member _.Clock = clock

type private ElevationProvider(run: TimedSample list -> CancellationToken -> Task<Result<Elevation.EnrichedSample list, AppError>>) =
    interface Elevation.IElevationProvider with
        member _.Enrich(samples, token) = run samples token

type private WeatherProvider(
    run: TimedSample list -> CancellationToken -> Task<Result<Weather.SurfaceSeries list, AppError>>,
    ?onFastVerticalWindow: unit -> unit,
    ?onSurfaceWindow: DateTimeOffset -> DateTimeOffset -> unit) =
    interface Weather.IWeatherProvider with
        member _.GetSurface(samples, token) = run samples token
        member _.GetSurfaceWindow(samples, start, finish, token) = task {
            onSurfaceWindow |> Option.iter (fun callback -> callback start finish)
            match! run samples token with
            | Error error -> return Error error
            | Ok series -> return Ok(series |> List.map (fun item -> ({ Position = item.Sample.Position; Hours = item.Hours; Metadata = item.Metadata }: Weather.LocationForecast)))
        }
        member _.GetVertical(_, _) = Task.FromResult(Error(ProviderUnavailable "vertical data unavailable"))
    interface Weather.IWeatherFastVerticalWindowProvider with
        member _.GetVerticalWindowFast(_, _, _, _) =
            onFastVerticalWindow |> Option.iter (fun callback -> callback())
            Task.FromResult(Error(ProviderUnavailable "fast vertical data unavailable"))

let private options = WeatherApiOptions()
let private clock = Clock(DateTimeOffset(2026, 10, 20, 21, 0, 0, TimeSpan.Zero)) :> IClock
let private request = {
    Positions = [
        { Latitude = 52.52; Longitude = 13.405 }
        { Latitude = 52.521; Longitude = 13.406 }
    ]
    DepartureUtc = DateTimeOffset(2026, 10, 20, 21, 30, 0, TimeSpan.Zero)
    AverageSpeed = 5.0<km/h>
    IncludeVerticalProfile = false
    SampleCount = None
}

let private enrichment (samples: TimedSample list) : Elevation.EnrichedSample list =
    let provenance: Elevation.Provenance = {
        Provider = "Open-Meteo"
        Dataset = "Copernicus DEM GLO-90"
        VerticalReference = "EGM2008"
        RetrievedAtUtc = clock.UtcNow
        Attribution = ["Open-Meteo"; "Copernicus DEM"]
    }
    samples |> List.map (fun sample -> ({
        Sample = { sample with TerrainElevation = Some(20.0<m>) }
        Provenance = provenance
        QualityFlags = []
    }: Elevation.EnrichedSample))
let private fixtureWeather samples token = task {
    let body = IO.File.ReadAllText(IO.Path.Combine(AppContext.BaseDirectory, "Fixtures", "surface.json"))
    use handler = new Handler(fun _ _ -> Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK, Content = new StringContent(body))))
    use client = new HttpClient(handler)
    let provider = Weather.OpenMeteoWeatherProvider(client, Options.Create(options)) :> Weather.IWeatherProvider
    return! provider.GetSurface(samples, token)
}

[<Fact>]
let ``endpoint charts use a nine-day window beginning before departure`` () = task {
    let mutable requestedWindow = None
    let elevation = ElevationProvider(fun samples _ -> Task.FromResult(Ok(enrichment samples))) :> Elevation.IElevationProvider
    let weather = WeatherProvider(
        fixtureWeather,
        onSurfaceWindow = (fun start finish -> requestedWindow <- Some(start, finish))) :> Weather.IWeatherProvider
    let env = Environment(options, elevation, weather, clock)
    let! result = ForecastService.create env request CancellationToken.None
    match result with
    | Error error -> failwithf "Unexpected error: %A" error
    | Ok _ ->
        match requestedWindow with
        | Some(start, finish) ->
            Assert.Equal(clock.UtcNow, start)
            Assert.Equal(start.AddDays 9.0, finish)
            Assert.True(start < request.DepartureUtc)
        | None -> failwith "Expected endpoint window request"
}

[<Fact>]
let ``service rejects a destination arrival beyond the forecast horizon before provider work`` () = task {
    let mutable elevationCalled = false
    let mutable weatherCalled = false
    let elevation = ElevationProvider(fun _ _ ->
        elevationCalled <- true
        Task.FromResult(Error(ProviderUnavailable "unexpected elevation request"))) :> Elevation.IElevationProvider
    let weather = WeatherProvider(fun _ _ ->
        weatherCalled <- true
        Task.FromResult(Error(ProviderUnavailable "unexpected weather request"))) :> Weather.IWeatherProvider
    let env = Environment(options, elevation, weather, clock)
    let departure = clock.UtcNow.AddDays(float options.ForecastHorizonDays).AddHours 1.0
    let! result = ForecastService.create env { request with DepartureUtc = departure } CancellationToken.None
    Assert.False elevationCalled
    Assert.False weatherCalled
    match result with
    | Error(Validation issues) ->
        let route = Route.create (Route.samplingOptions options) { request with DepartureUtc = departure } |> Result.toOption
        let horizonEnd = clock.UtcNow.AddDays(float options.ForecastHorizonDays)
        let expectedLatest =
            route
            |> Option.map (fun value -> horizonEnd - TimeSpan.FromSeconds(float value.Duration))
            |> Option.map (fun value -> value.ToString("yyyy-MM-dd HH:mm 'UTC'", Globalization.CultureInfo.InvariantCulture))
        Assert.Contains(issues, fun issue ->
            issue.Field = "departureTime"
            && (expectedLatest |> Option.exists (fun time -> issue.Message.Contains($"depart by {time}"))))
    | _ -> failwith "Expected destination horizon validation error"
}
[<Fact>]
let ``service enriches times interpolates weather and combines provenance`` () = task {
    let elevation = ElevationProvider(fun samples _ -> Task.FromResult(Ok(enrichment samples))) :> Elevation.IElevationProvider
    let weather = WeatherProvider(fixtureWeather) :> Weather.IWeatherProvider
    let env = Environment(options, elevation, weather, clock)
    let! result = ForecastService.create env request CancellationToken.None
    match result with
    | Error error -> failwithf "Unexpected error: %A" error
    | Ok forecast ->
        Assert.Equal(2, forecast.Samples.Length)
        Assert.True(forecast.Distance > 0.0<km>)
        Assert.True(forecast.Duration > 0.0<s>)
        Assert.True(forecast.Samples |> List.forall (fun sample -> sample.RouteSample.TerrainElevation = Some(20.0<m>)))
        Assert.True(forecast.Samples |> List.forall (fun sample -> sample.Surface.TemperatureC.IsSome))
        Assert.Equal("gfs_global", forecast.Metadata.Model)
        Assert.Equal("Copernicus DEM GLO-90", forecast.Metadata.ElevationSource)
        Assert.Equal(clock.UtcNow.AddMinutes(float options.ResultTtlMinutes), forecast.ExpiresAtUtc)
}

[<Fact>]
let ``service returns elevation failure without requesting weather`` () = task {
    let elevation = ElevationProvider(fun _ _ -> Task.FromResult(Error(ProviderUnavailable "elevation failed"))) :> Elevation.IElevationProvider
    let mutable weatherCalled = false
    let weather = WeatherProvider(fun _ _ ->
        weatherCalled <- true
        Task.FromResult(Error(ProviderUnavailable "unexpected weather request"))) :> Weather.IWeatherProvider
    let env = Environment(options, elevation, weather, clock)
    let! result = ForecastService.create env request CancellationToken.None
    Assert.False weatherCalled
    match result with Error(ProviderUnavailable "elevation failed") -> () | _ -> failwith "Expected elevation failure"
}

[<Fact>]
let ``service rejects an endpoint forecast window outside the timestamp range before provider work`` () = task {
    let mutable elevationCalled = false
    let mutable weatherCalled = false
    let elevation = ElevationProvider(fun _ _ ->
        elevationCalled <- true
        Task.FromResult(Error(ProviderUnavailable "unexpected elevation request"))) :> Elevation.IElevationProvider
    let weather = WeatherProvider(fun _ _ ->
        weatherCalled <- true
        Task.FromResult(Error(ProviderUnavailable "unexpected weather request"))) :> Weather.IWeatherProvider
    let env = Environment(options, elevation, weather, clock)
    let nearMaximumDeparture = DateTimeOffset.MaxValue.AddDays(-8.0)
    let! result = ForecastService.create env { request with DepartureUtc = nearMaximumDeparture } CancellationToken.None
    Assert.False elevationCalled
    Assert.False weatherCalled
    match result with
    | Error(MissingCoverage message) -> Assert.Contains("nine-day", message)
    | _ -> failwith "Expected a timestamp-range coverage error"
}

[<Fact>]
let ``service propagates weather provider failure`` () = task {
    let elevation = ElevationProvider(fun samples _ -> Task.FromResult(Ok(enrichment samples))) :> Elevation.IElevationProvider
    let weather = WeatherProvider(fun _ _ -> Task.FromResult(Error(ProviderTimeout "weather timed out"))) :> Weather.IWeatherProvider
    let env = Environment(options, elevation, weather, clock)
    let! result = ForecastService.create env request CancellationToken.None
    match result with Error(ProviderTimeout "weather timed out") -> () | _ -> failwith "Expected weather failure"
}

[<Fact>]
let ``service propagates cancellation before provider work`` () = task {
    let elevation = ElevationProvider(fun _ _ -> failwith "Unexpected elevation request") :> Elevation.IElevationProvider
    let weather = WeatherProvider(fun _ _ -> failwith "Unexpected weather request") :> Weather.IWeatherProvider
    let env = Environment(options, elevation, weather, clock)
    use cancellation = new CancellationTokenSource()
    cancellation.Cancel()
    let! error = Assert.ThrowsAnyAsync<OperationCanceledException>(fun () ->
        ForecastService.create env request cancellation.Token :> Task)
    Assert.Equal(cancellation.Token, error.CancellationToken)
}

[<Fact>]
let ``service retains surface data and adds a warning when vertical data is unavailable`` () = task {
    let elevation = ElevationProvider(fun samples _ -> Task.FromResult(Ok(enrichment samples))) :> Elevation.IElevationProvider
    let mutable fastEndpointProfileRequested = false
    let weather = WeatherProvider(fixtureWeather, onFastVerticalWindow = (fun () -> fastEndpointProfileRequested <- true)) :> Weather.IWeatherProvider
    let env = Environment(options, elevation, weather, clock)
    let request = { request with IncludeVerticalProfile = true }
    let! result = ForecastService.create env request CancellationToken.None
    match result with
    | Ok forecast ->
        Assert.True(forecast.Samples |> List.forall (fun sample -> sample.Surface.TemperatureC.IsSome && sample.VerticalProfile.IsNone))
        Assert.True(forecast.Samples |> List.forall (fun sample -> sample.QualityFlags |> List.contains VerticalProfileUnavailable))
        Assert.Equal(Some Vertical.heightReference, forecast.Metadata.VerticalProfileHeightReference)
        Assert.True fastEndpointProfileRequested
    | Error error -> failwithf "Expected partial surface result: %A" error
}

[<Fact>]
let ``surface-only forecast does not request pressure-level data`` () = task {
    let elevation = ElevationProvider(fun samples _ -> Task.FromResult(Ok(enrichment samples))) :> Elevation.IElevationProvider
    let mutable verticalRequested = false
    let weather =
        { new Weather.IWeatherProvider with
            member _.GetSurface(samples, token) = fixtureWeather samples token
            member _.GetSurfaceWindow(samples, _, _, token) = task {
                match! fixtureWeather samples token with
                | Error error -> return Error error
                | Ok series -> return Ok(series |> List.map (fun item -> ({ Position = item.Sample.Position; Hours = item.Hours; Metadata = item.Metadata }: Weather.LocationForecast)))
            }
            member _.GetVertical(_, _) =
                verticalRequested <- true
                Task.FromResult(Error(ProviderUnavailable "must not be called")) }
    let env = Environment(options, elevation, weather, clock)
    let! result = ForecastService.create env request CancellationToken.None
    Assert.True(Result.isOk result)
    Assert.False verticalRequested
}
