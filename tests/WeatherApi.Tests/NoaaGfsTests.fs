module WeatherApi.Tests.NoaaGfsTests

open System
open System.IO
open System.Net
open System.Net.Http
open System.Threading
open System.Threading.Tasks
open System.Web
open Microsoft.Extensions.Options
open Xunit
open WeatherApi
open WeatherApi.Domain
open WeatherApi.NoaaGfs

type private Handler(send: HttpRequestMessage -> Task<HttpResponseMessage>) =
    inherit HttpMessageHandler()
    override _.SendAsync(request, _) = send request

let private field category number level : Grib2.Field = {
    Discipline = 0
    ParameterCategory = category
    ParameterNumber = number
    ParameterName = "fixture"
    Units = ""
    LevelType = 100
    Level = float (level * 100)
    LevelDescription = "Isobaric surface"
    ReferenceTime = DateTime(2026, 11, 11, 0, 0, 0, DateTimeKind.Utc)
    ValidTime = DateTime(2026, 11, 11, 3, 0, 0, DateTimeKind.Utc)
    ForecastTime = 3
    Grid = { Ni = 1; Nj = 1; FirstLatitude = 0.0; FirstLongitude = 0.0; LastLatitude = 0.0; LastLongitude = 0.0; LatitudeIncrement = 1.0; LongitudeIncrement = 1.0; ScanMode = 0uy }
    Values = [| Some 1.0 |]
}

[<Fact>]
let ``NOAA GFS run candidates use six hour cycles with publication delay`` () =
    let now = DateTimeOffset(2026, 11, 11, 18, 0, 0, TimeSpan.Zero)
    let runs = candidateRuns now
    Assert.Equal(DateTimeOffset(2026, 11, 11, 6, 0, 0, TimeSpan.Zero), List.head runs)
    Assert.Equal(DateTimeOffset(2026, 11, 9, 6, 0, 0, TimeSpan.Zero), List.last runs)

[<Fact>]
let ``NOAA GFS forecast steps bracket a window at three hour cadence`` () =
    let run = DateTimeOffset(2026, 11, 11, 0, 0, 0, TimeSpan.Zero)
    match tryForecastSteps run (run.AddHours 1.0) (run.AddHours 7.0) with
    | Ok times -> Assert.Equal<DateTimeOffset list>([run; run.AddHours 3.0; run.AddHours 6.0; run.AddHours 9.0], times)
    | Error issue -> failwithf "Expected forecast coverage, got %A" issue

[<Fact>]
let ``NOAA NOMADS request selects required pressure fields and route region`` () =
    let run = DateTimeOffset(2026, 11, 11, 6, 0, 0, TimeSpan.Zero)
    let uri = requestUri run 3 (50.0, 53.0, 12.0, 16.0) "https://nomads.ncep.noaa.gov/cgi-bin/filter_gfs_0p25.pl"
    let query = HttpUtility.ParseQueryString(uri.Query)
    Assert.Equal("gfs.t06z.pgrb2.0p25.f003", query["file"])
    Assert.Equal("/gfs.20261111/06/atmos", query["dir"])
    Assert.Equal("12", query["leftlon"])
    Assert.Equal("16", query["rightlon"])
    Assert.Equal("on", query["var_TMP"])
    Assert.Equal("on", query["var_RH"])
    Assert.Equal("on", query["var_HGT"])
    Assert.Equal("on", query["lev_850_mb"])

[<Fact>]
let ``NOAA GFS field mapping selects supported isobaric variables`` () =
    let selected = selectPressureFields [field 0 0 850; field 1 1 850; field 2 2 850; field 2 3 850; field 3 5 850; field 6 1 850; field 0 0 400]
    Assert.Equal(6, selected.Count)
    Assert.True(selected.ContainsKey("TMP", 850))
    Assert.True(selected.ContainsKey("RH", 850))
    Assert.True(selected.ContainsKey("UGRD", 850))
    Assert.True(selected.ContainsKey("VGRD", 850))
    Assert.True(selected.ContainsKey("HGT", 850))
    Assert.True(selected.ContainsKey("TCDC", 850))

[<Fact>]
let ``captured NOAA GFS subregion decodes all requested pressure variables`` () =
    let fixture = Path.Combine(AppContext.BaseDirectory, "Fixtures", "noaa-gfs-subregion.grib2")
    let parsed =
        match File.ReadAllBytes fixture |> Grib2.parseBytes with
        | Ok value -> value
        | Error issue -> failwithf "Expected captured NOAA GRIB2 to decode, got %A" issue
    let fields = parsed.Messages |> List.collect _.Fields
    let selected = selectPressureFields fields

    Assert.Equal(36, selected.Count)
    Assert.True(selected.ContainsKey("TMP", 850))
    Assert.True(selected.ContainsKey("RH", 850))
    Assert.True(selected.ContainsKey("HGT", 850))
    let berlin: Domain.Position = { Latitude = 52.52; Longitude = 13.405 }
    let temperature = selected |> Map.tryFind ("TMP", 850)
    Assert.True(temperature |> Option.bind (Grib2.sampleBilinear berlin.Latitude berlin.Longitude) |> Option.isSome)

[<Fact>]
let ``NOAA requests are spaced by the configured minimum interval`` () = task {
    let mutable now = DateTimeOffset(2026, 11, 11, 0, 0, 0, TimeSpan.Zero)
    let started = ResizeArray<DateTimeOffset>()
    let delay (duration: TimeSpan) (cancellationToken: CancellationToken) : Task =
        cancellationToken.ThrowIfCancellationRequested()
        now <- now.Add duration
        Task.CompletedTask
    let gate = NoaaGfsRequestGate(TimeSpan.FromSeconds 10.0, (fun () -> now), delay)
    let makeRequest () = gate.RunAsync(CancellationToken.None, fun () ->
        started.Add now
        Task.FromResult started.Count)

    let! _ = Task.WhenAll([| makeRequest (); makeRequest (); makeRequest () |])
    Assert.Equal(3, started.Count)
    Assert.Equal<TimeSpan list>(
        [TimeSpan.FromSeconds 10.0; TimeSpan.FromSeconds 10.0],
        started |> Seq.pairwise |> Seq.map (fun (previous, next) -> next - previous) |> Seq.toList)
}

[<Fact>]
let ``NOAA bounding box handles routes crossing the prime meridian`` () = task {
    let now = DateTimeOffset(2026, 11, 11, 18, 0, 0, TimeSpan.Zero)
    let run = candidateRuns now |> List.head
    let mutable currentTime = now
    let delay (duration: TimeSpan) (cancellationToken: CancellationToken) : Task =
        cancellationToken.ThrowIfCancellationRequested()
        currentTime <- currentTime.Add duration
        Task.CompletedTask
    let requestGate = NoaaGfsRequestGate(TimeSpan.FromSeconds 10.0, (fun () -> currentTime), delay)
    let requestedUris = ResizeArray<Uri>()
    use handler = new Handler(fun request ->
        requestedUris.Add request.RequestUri
        Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)))
    use client = new HttpClient(handler)
    let options = Options.Create(WeatherApiOptions(MaxRetryAttempts = 0))
    let cache = BoundedAsyncCache<Result<Map<string * int, Grib2.Field>, AppError>>(4, TimeSpan.FromMinutes 1.0, (fun () -> now), Result.isOk)
    let provider =
        NoaaGfsVerticalProvider(client, options, UpstreamGate 1, cache, requestGate, (fun () -> now))
    let route: Domain.TimedSample list = [
        { Position = { Latitude = 51.5; Longitude = -10.0 }
          Distance = 0.0<Domain.km>; TerrainElevation = None; ArrivalUtc = run }
        { Position = { Latitude = 51.5; Longitude = 20.0 }
          Distance = 100.0<Domain.km>; TerrainElevation = None; ArrivalUtc = run }
    ]

    match! (provider :> Weather.IWeatherVerticalWindowProvider).GetVerticalWindow(route, run, run, CancellationToken.None) with
    | Error(ProviderUnavailable _) -> ()
    | result -> failwithf "Expected the stubbed missing NOAA file response, got %A" result

    let query = HttpUtility.ParseQueryString((Seq.head requestedUris).Query)
    Assert.Equal("349", query["leftlon"])
    Assert.Equal("381", query["rightlon"])
}

[<Fact>]
let ``NOAA stops requesting forecast steps after the first upstream failure`` () = task {
    let now = DateTimeOffset(2026, 11, 11, 18, 0, 0, TimeSpan.Zero)
    let run = candidateRuns now |> List.head
    let mutable currentTime = now
    let delay (duration: TimeSpan) (cancellationToken: CancellationToken) : Task =
        cancellationToken.ThrowIfCancellationRequested()
        currentTime <- currentTime.Add duration
        Task.CompletedTask
    let requestGate = NoaaGfsRequestGate(TimeSpan.FromSeconds 10.0, (fun () -> currentTime), delay)
    let mutable requestCount = 0
    use handler = new Handler(fun _ ->
        requestCount <- requestCount + 1
        Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)))
    use client = new HttpClient(handler)
    let options = Options.Create(WeatherApiOptions(MaxRetryAttempts = 0))
    let cache = BoundedAsyncCache<Result<Map<string * int, Grib2.Field>, AppError>>(4, TimeSpan.FromMinutes 1.0, (fun () -> now), Result.isOk)
    let provider =
        NoaaGfsVerticalProvider(client, options, UpstreamGate 1, cache, requestGate, (fun () -> now))
    let route: Domain.TimedSample list = [
        { Position = { Latitude = 52.52; Longitude = 13.405 }
          Distance = 0.0<Domain.km>; TerrainElevation = None; ArrivalUtc = run }
    ]

    match! (provider :> Weather.IWeatherVerticalWindowProvider).GetVerticalWindow(route, run, run.AddHours 6.0, CancellationToken.None) with
    | Error(ProviderUnavailable _) -> ()
    | result -> failwithf "Expected the stubbed missing NOAA file response, got %A" result
    Assert.Equal(1, requestCount)
}

[<Fact>]
let ``NOAA cache retains decoded GRIB fields for repeated requests`` () = task {
    let fixture = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "noaa-gfs-subregion.grib2"))
    let fields =
        match Grib2.parseBytes fixture with
        | Ok file -> file.Messages |> List.collect _.Fields
        | Error issue -> failwithf "Expected captured NOAA fields, got %A" issue
    let field = fields |> List.tryHead |> Option.defaultWith (fun () -> failwith "Expected a captured field")
    let run = DateTimeOffset(field.ReferenceTime, TimeSpan.Zero)
    let validTime = DateTimeOffset(field.ValidTime, TimeSpan.Zero)
    let now = run.AddHours 12.0
    let mutable requestCount = 0
    use handler = new Handler(fun _ ->
        requestCount <- requestCount + 1
        Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK, Content = new ByteArrayContent(fixture))))
    use client = new HttpClient(handler)
    let options = Options.Create(WeatherApiOptions(MaxRetryAttempts = 0))
    let cache = BoundedAsyncCache<Result<Map<string * int, Grib2.Field>, AppError>>(128, TimeSpan.FromMinutes 30.0, (fun () -> now), Result.isOk)
    let provider = NoaaGfsVerticalProvider(client, options, UpstreamGate 1, cache, NoaaGfsRequestGate(), fun () -> now)
    let sample: Domain.TimedSample = {
        Position = { Latitude = 52.52; Longitude = 13.405 }
        Distance = 0.0<Domain.km>
        TerrainElevation = None
        ArrivalUtc = validTime
    }
    let destination = { sample with Position = { Latitude = 52.521; Longitude = 13.406 } }
    let windowProvider = provider :> Weather.IWeatherVerticalWindowProvider
    let cacheOnlyProvider = provider :> Weather.IWeatherCachedVerticalWindowProvider

    let! route = windowProvider.GetVerticalWindow([sample; destination], validTime, validTime, CancellationToken.None)
    let! cachedStart = cacheOnlyProvider.GetVerticalWindowCached([sample], validTime, validTime, CancellationToken.None)
    let! cachedDestination = cacheOnlyProvider.GetVerticalWindowCached([destination], validTime, validTime, CancellationToken.None)

    Assert.True(Result.isOk route)
    Assert.True(Result.isOk cachedStart)
    Assert.True(Result.isOk cachedDestination)
    Assert.Equal(1, requestCount)
    Assert.Equal(1, cache.EntryCount)
}

[<Fact>]
let ``NOAA pacing is applied to each retry attempt`` () = task {
    let mutable now = DateTimeOffset(2026, 11, 11, 0, 0, 0, TimeSpan.Zero)
    let started = ResizeArray<DateTimeOffset>()
    let delay (duration: TimeSpan) (cancellationToken: CancellationToken) : Task =
        cancellationToken.ThrowIfCancellationRequested()
        now <- now.Add duration
        Task.CompletedTask
    let requestGate = NoaaGfsRequestGate(TimeSpan.FromSeconds 10.0, (fun () -> now), delay)
    let mutable attempts = 0
    use handler = new Handler(fun _ ->
        attempts <- attempts + 1
        started.Add now
        let status = if attempts = 1 then HttpStatusCode.TooManyRequests else HttpStatusCode.OK
        Task.FromResult(new HttpResponseMessage(status, Content = new ByteArrayContent([| 1uy |]))))
    use client = new HttpClient(handler)
    let settings = WeatherApiOptions(MaxRetryAttempts = 1, RequestTimeoutSeconds = 5)

    let! status =
        Upstream.executeWithAttemptGate
            (fun token action -> requestGate.RunAsync(token, action))
            (UpstreamGate 1)
            settings
            client
            (fun () -> new HttpRequestMessage(HttpMethod.Get, "https://nomads.example.test/gfs"))
            (fun response _ -> Task.FromResult(response.StatusCode))
            CancellationToken.None

    Assert.Equal(HttpStatusCode.OK, status)
    Assert.Equal(2, attempts)
    Assert.Equal(TimeSpan.FromSeconds 10.0, started[1] - started[0])
}

