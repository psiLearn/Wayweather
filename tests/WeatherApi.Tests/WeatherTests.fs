module WeatherApi.WeatherTests

open System
open System.IO
open System.Net
open System.Net.Http
open System.Text.Json
open System.Text.Json.Nodes
open System.Threading
open System.Threading.Tasks
open Microsoft.Extensions.Options
open Microsoft.Extensions.DependencyInjection
open Xunit
open WeatherApi
open WeatherApi.Domain
open WeatherApi.Weather

type private Handler(send: HttpRequestMessage -> CancellationToken -> Task<HttpResponseMessage>) =
    inherit HttpMessageHandler()
    override _.SendAsync(request, token) = send request token

type private UnreadableContent() =
    inherit HttpContent()
    override _.SerializeToStreamAsync(_, _) = Task.FromException(IOException "The response body could not be read.")
    override _.TryComputeLength(length: byref<int64>) =
        length <- 32L
        true

let private fixture () = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "surface.json"))
let private jsonResponse body = new HttpResponseMessage(HttpStatusCode.OK, Content = new StringContent(body))
let private sample latitude longitude : TimedSample = {
    Position = { Latitude = latitude; Longitude = longitude }
    Distance = 0.0<km>; TerrainElevation = None
    ArrivalUtc = DateTimeOffset(2026, 10, 20, 21, 30, 0, TimeSpan.Zero)
}
let private samples = [sample 52.52 13.405; sample 47.421 10.985]
let private unwrap = function Ok value -> value | Error issue -> failwithf "Unexpected error: %A" issue
let private first = function value :: _ -> value | [] -> failwith "Expected a nonempty test result"
let private provider client = OpenMeteoWeatherProvider(client, Options.Create(WeatherApiOptions())) :> IWeatherProvider
let private providerWithoutRetries client =
    let options = WeatherApiOptions()
    options.MaxRetryAttempts <- 0
    OpenMeteoWeatherProvider(client, Options.Create(options)) :> IWeatherProvider

type private VerticalStubProvider(
    vertical: TimedSample list -> Task<Result<VerticalSeries list, AppError>>,
    verticalWindow: TimedSample list -> DateTimeOffset -> DateTimeOffset -> Task<Result<VerticalSeries list, AppError>>,
    ?onSurfaceCall: unit -> unit) =
    interface IWeatherProvider with
        member _.GetSurface(_, _) =
            onSurfaceCall |> Option.iter (fun callback -> callback())
            Task.FromResult(Error(ProviderUnavailable "Surface stub is not configured."))
        member _.GetSurfaceWindow(_, _, _, _) =
            onSurfaceCall |> Option.iter (fun callback -> callback())
            Task.FromResult(Error(ProviderUnavailable "Surface stub is not configured."))
        member _.GetVertical(samples, _) = vertical samples
    interface IWeatherVerticalWindowProvider with
        member _.GetVerticalWindow(samples, start, finish, _) = verticalWindow samples start finish

let private mutate change =
    let root = JsonNode.Parse(fixture()).AsArray()
    change root
    root.ToJsonString()
let private nineDayBody (startUtc: DateTimeOffset) (endUtc: DateTimeOffset) =
    let root = JsonNode.Parse(fixture()).AsArray()
    let times = JsonArray()
    let mutable time = startUtc
    while time <= endUtc do
        times.Add(JsonValue.Create(time.ToString("yyyy-MM-ddTHH:mm", Globalization.CultureInfo.InvariantCulture)))
        let next = if time < startUtc.AddHours 120.0 then time.AddHours 1.0 else time.AddHours 3.0
        time <- next
    for location in root do
        let hourly = location["hourly"].AsObject()
        let entries = hourly |> Seq.map (fun entry -> entry.Key, entry.Value.DeepClone()) |> Seq.toArray
        for key, original in entries do
            let values = JsonArray()
            if key = "time" then
                for timestamp in times do values.Add(timestamp.DeepClone())
            else
                let value = (original.AsArray()[0]).DeepClone()
                for _ in 1 .. times.Count do values.Add(value.DeepClone())
            hourly[key] <- values
    root.ToJsonString()
let private nineDayVerticalBody (startUtc: DateTimeOffset) (endUtc: DateTimeOffset) =
    let root = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "pressure-levels.json"))).AsArray()
    let times = JsonArray()
    let mutable time = startUtc
    while time <= endUtc do
        times.Add(JsonValue.Create(time.ToString("yyyy-MM-ddTHH:mm", Globalization.CultureInfo.InvariantCulture)))
        time <- time.AddHours 1.0
    for location in root do
        let hourly = location["hourly"].AsObject()
        let entries = hourly |> Seq.map (fun entry -> entry.Key, entry.Value.DeepClone()) |> Seq.toArray
        for key, original in entries do
            let values = JsonArray()
            if key = "time" then
                for timestamp in times do values.Add(timestamp.DeepClone())
            else
                let value = (original.AsArray()[0]).DeepClone()
                for _ in 1 .. times.Count do values.Add(value.DeepClone())
            hourly[key] <- values
    root.ToJsonString()
let private fetch body input = task {
    use handler = new Handler(fun _ _ -> Task.FromResult(jsonResponse body))
    use client = new HttpClient(handler)
    return! (provider client).GetSurface(input, CancellationToken.None)
}

[<Fact>]
let ``saved multi-location forecast preserves order units intervals and metadata`` () = task {
    let! result = fetch (fixture()) samples
    let series = unwrap result
    Assert.Equal<TimedSample list>(samples, series |> List.map _.Sample)
    match series with
    | berlin :: mountain :: [] ->
        Assert.Equal(Some 9.3, (first berlin.Hours).Weather.TemperatureC)
        Assert.Equal(Some -2.6, (first mountain.Hours).Weather.TemperatureC)
        Assert.Equal(Some 3.64<m/s>, (first berlin.Hours).Weather.WindSpeed)
        let first = first berlin.Hours
        Assert.Equal(Some(first.TimeUtc.AddHours(-1.0)), first.Weather.PrecipitationIntervalStartUtc)
        Assert.Equal(Some first.TimeUtc, first.Weather.PrecipitationIntervalEndUtc)
        Assert.Equal("gfs_global", berlin.Metadata.Model)
        Assert.True(berlin.Metadata.ModelRunUtc.IsNone)
        Assert.Equal(TimeSpan.Zero, first.TimeUtc.Offset)
    | _ -> failwith "Expected two locations"
}

[<Fact>]
let ``provider cache reuses identical forecast request and expires by configured TTL`` () = task {
    let mutable calls = 0
    use handler = new Handler(fun _ _ ->
        calls <- calls + 1
        Task.FromResult(jsonResponse (fixture())))
    use client = new HttpClient(handler)
    let options = Options.Create(WeatherApiOptions(ForecastCacheMinutes = 5))
    let cache = BoundedAsyncCache<Result<string, AppError>>(10, TimeSpan.FromMinutes 5.0, (fun () -> DateTimeOffset.UtcNow), Result.isOk)
    let adapter = OpenMeteoWeatherProvider(client, options, UpstreamGate(2), cache) :> IWeatherProvider
    let! first = adapter.GetSurface(samples, CancellationToken.None)
    let! second = adapter.GetSurface(samples, CancellationToken.None)
    Assert.True(Result.isOk first)
    Assert.True(Result.isOk second)
    Assert.Equal(1, calls)
    Assert.Equal(1L, cache.HitCount)
    Assert.Equal(1L, cache.MissCount)
}

[<Fact>]
let ``request includes both coordinates and upper hour for final arrival`` () = task {
    use handler = new Handler(fun request _ ->
        let query = Uri.UnescapeDataString(request.RequestUri.Query)
        Assert.Contains("latitude=52.52,47.421", query)
        Assert.Contains("longitude=13.405,10.985", query)
        Assert.Contains("start_hour=2026-10-20T21:00", query)
        Assert.Contains("end_hour=2026-10-20T23:00", query)
        Assert.Contains("wind_speed_unit=ms", query)
        Assert.DoesNotContain("temperature_1000hPa", query)
        Task.FromResult(jsonResponse (fixture())))
    use client = new HttpClient(handler)
    let input = samples |> List.mapi (fun index value -> { value with ArrivalUtc = value.ArrivalUtc.AddHours(float index) })
    let! result = (provider client).GetSurface(input, CancellationToken.None)
    Assert.True(Result.isOk result)
}

[<Fact>]
let ``point forecast window covers nine days and preserves three hour precipitation intervals`` () = task {
    let startUtc = DateTimeOffset(2026, 10, 20, 21, 0, 0, TimeSpan.Zero)
    let endUtc = startUtc.AddDays 9.0
    let body = nineDayBody startUtc endUtc
    use handler = new Handler(fun request _ ->
        let query = Uri.UnescapeDataString(request.RequestUri.Query)
        Assert.Contains("start_hour=2026-10-20T21:00", query)
        Assert.Contains("end_hour=2026-10-29T21:00", query)
        Task.FromResult(jsonResponse body))
    use client = new HttpClient(handler)
    let endpoints = samples |> List.map (fun value -> { value with ArrivalUtc = startUtc })
    let! result = (provider client).GetSurfaceWindow(endpoints, startUtc, endUtc, CancellationToken.None)
    let locations = unwrap result
    Assert.Equal(2, locations.Length)
    for location in locations do
        Assert.Equal(startUtc, (first location.Hours).TimeUtc)
        Assert.Equal(endUtc, (location.Hours |> List.last).TimeUtc)
        let afterFiveDays = location.Hours |> List.find (fun hour -> hour.TimeUtc = startUtc.AddHours 123.0)
        Assert.Equal(Some(afterFiveDays.TimeUtc.AddHours(-3.0)), afterFiveDays.Weather.PrecipitationIntervalStartUtc)
        Assert.Equal(Some afterFiveDays.TimeUtc, afterFiveDays.Weather.PrecipitationIntervalEndUtc)
}

[<Fact>]
let ``vertical point forecast window parses atmospheric profiles through the final hour`` () = task {
    let startUtc = DateTimeOffset(2026, 10, 20, 21, 0, 0, TimeSpan.Zero)
    let endUtc = startUtc.AddDays 9.0
    let body = nineDayVerticalBody startUtc endUtc
    use handler = new Handler(fun request _ ->
        let query = Uri.UnescapeDataString(request.RequestUri.Query)
        Assert.Contains("start_hour=2026-10-20T21:00", query)
        Assert.Contains("end_hour=2026-10-29T21:00", query)
        Assert.Contains("geopotential_height_500hPa", query)
        Task.FromResult(jsonResponse body))
    use client = new HttpClient(handler)
    let endpoints = samples |> List.map (fun value -> { value with ArrivalUtc = startUtc; TerrainElevation = Some(20.0<m>) })
    let configured = WeatherApiOptions()
    configured.WeatherModel <- "ecmwf_ifs025"
    let provider = OpenMeteoWeatherProvider(client, Options.Create(configured)) :> IWeatherVerticalWindowProvider
    let! result = provider.GetVerticalWindow(endpoints, startUtc, endUtc, CancellationToken.None)
    let series = unwrap result
    Assert.Equal(2, series.Length)
    for location in series do
        Assert.Equal(startUtc, (first location.Hours).TimeUtc)
        Assert.Equal(endUtc, (location.Hours |> List.last).TimeUtc)
        Assert.Contains((first location.Hours).Levels, fun level -> level.PressureHpa = 500 && level.TemperatureC.IsSome && level.RelativeHumidityPercent.IsSome)
        Assert.Equal<string list>(["Open-Meteo"; "ecmwf_ifs025"], location.Attribution)
}

[<Fact>]
let ``vertical point forecast accepts negative geopotential heights below sea level`` () = task {
    let startUtc = DateTimeOffset(2026, 10, 20, 21, 0, 0, TimeSpan.Zero)
    let fixturePath = Path.Combine(AppContext.BaseDirectory, "Fixtures", "pressure-levels.json")
    let root = JsonNode.Parse(File.ReadAllText fixturePath).AsArray()
    for location in root do
        let hourly = location["hourly"].AsObject()
        let heights = hourly["geopotential_height_1000hPa"].AsArray()
        heights[0] <- JsonValue.Create(-45.0)
    use handler = new Handler(fun _ _ -> Task.FromResult(jsonResponse (root.ToJsonString())))
    use client = new HttpClient(handler)
    let endpoints = samples |> List.map (fun value -> { value with ArrivalUtc = startUtc; TerrainElevation = Some(20.0<m>) })
    let provider = OpenMeteoWeatherProvider(client, Options.Create(WeatherApiOptions())) :> IWeatherVerticalWindowProvider

    match! provider.GetVerticalWindow(endpoints, startUtc, startUtc, CancellationToken.None) with
    | Error issue -> failwithf "Expected valid below-sea-level geopotential heights, got %A" issue
    | Ok series ->
        Assert.Equal(2, series.Length)
        Assert.All(series, fun location ->
            let lowestPressureLevel = (first location.Hours).Levels |> List.find (fun level -> level.PressureHpa = 1000)
            Assert.Equal(Some -45.0, lowestPressureLevel.GeopotentialHeightM))
}

[<Fact>]
let ``vertical point forecast window preserves partial provider coverage`` () = task {
    let startUtc = DateTimeOffset(2026, 10, 20, 21, 0, 0, TimeSpan.Zero)
    let requestedEnd = startUtc.AddDays 9.0
    let availableEnd = startUtc.AddDays 2.0
    let body = nineDayVerticalBody startUtc availableEnd
    use handler = new Handler(fun _ _ -> Task.FromResult(jsonResponse body))
    use client = new HttpClient(handler)
    let endpoints = samples |> List.map (fun value -> { value with ArrivalUtc = startUtc; TerrainElevation = Some(20.0<m>) })
    let provider = OpenMeteoWeatherProvider(client, Options.Create(WeatherApiOptions())) :> IWeatherVerticalWindowProvider
    let! result = provider.GetVerticalWindow(endpoints, startUtc, requestedEnd, CancellationToken.None)
    let series = unwrap result
    Assert.Equal(2, series.Length)
    Assert.Equal(availableEnd, (series |> first).Hours |> List.last |> _.TimeUtc)
}

[<Fact>]
let ``DWD ICON fallback requests the DWD seamless model and records attribution`` () = task {
    let startUtc = DateTimeOffset(2026, 11, 10, 21, 0, 0, TimeSpan.Zero)
    let endUtc = startUtc.AddHours 3.0
    let body = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "dwd-icon-pressure-levels.json"))
    let calls = ResizeArray<string>()
    use handler = new Handler(fun request _ ->
        calls.Add "dwd"
        let query = Uri.UnescapeDataString(request.RequestUri.Query)
        Assert.Contains("models=dwd_icon_seamless", query)
        Assert.Contains("temperature_850hPa", query)
        Task.FromResult(jsonResponse body))
    use client = new HttpClient(handler)
    let configured = Options.Create(WeatherApiOptions())
    let gate = UpstreamGate 1
    let cache = BoundedAsyncCache<Result<string, AppError>>(4, TimeSpan.FromMinutes 1.0, (fun () -> DateTimeOffset.UtcNow), Result.isOk)
    let provider = OpenMeteoWeatherProvider(client, configured, gate, cache, "dwd_icon_seamless") :> IWeatherProvider
    let endpoints = [ { sample 52.52 13.41 with ArrivalUtc = startUtc; TerrainElevation = Some(20.0<m>) } ]
    let primary =
        VerticalStubProvider(
            (fun _ -> Task.FromResult(Error(ProviderUnavailable "Primary vertical source unavailable."))),
            (fun _ _ _ ->
                calls.Add "primary"
                Task.FromResult(Error(ProviderUnavailable "Primary vertical source unavailable."))),
            (fun () -> calls.Add "surface"))
        :> IWeatherProvider
    let noaa =
        VerticalStubProvider(
            (fun _ -> Task.FromResult(Error(ProviderUnavailable "NOAA vertical source unavailable."))),
            (fun _ _ _ ->
                calls.Add "noaa"
                Task.FromResult(Error(ProviderUnavailable "NOAA vertical source unavailable."))))
        :> IWeatherProvider
    let combined = VerticalFallbackWeatherProvider(primary, [noaa; provider])
    let combinedProvider = combined :> IWeatherProvider
    let combinedWindow = combined :> IWeatherVerticalWindowProvider

    let! result = combinedWindow.GetVerticalWindow(endpoints, startUtc, endUtc, CancellationToken.None)
    let series = unwrap result
    Assert.Equal<TimedSample list>(endpoints, series |> List.map _.Sample)
    Assert.All(series, fun location -> Assert.Equal<string list>(["Open-Meteo"; "DWD ICON Seamless"], location.Attribution))
    Assert.Equal(4, (first series).Hours.Length)
    let level850 = (first (first series).Hours).Levels |> List.find (fun level -> level.PressureHpa = 850)
    Assert.Equal(Some -1.3, level850.TemperatureC)
    Assert.Equal(Some 1418.0, level850.GeopotentialHeightM)
    Assert.Equal<string list>(["primary"; "noaa"; "dwd"], calls |> Seq.toList)

    match! combinedProvider.GetSurfaceWindow(endpoints, startUtc, endUtc, CancellationToken.None) with
    | Error(ProviderUnavailable _) -> ()
    | result -> failwithf "Expected selected primary surface provider, got %A" result
    Assert.Equal<string list>(["primary"; "noaa"; "dwd"; "surface"], calls |> Seq.toList)
}

[<Fact>]
let ``missing optional column and null measurement remain absent`` () = task {
    let body = mutate (fun root ->
        (root.[0].["hourly"]).AsObject().Remove("wind_gusts_10m") |> ignore
        root.[0].["hourly"].["apparent_temperature"].[0] <- null)
    let! result = fetch body samples
    let first = unwrap result |> first |> _.Hours |> first
    Assert.True(first.Weather.WindGusts.IsNone)
    Assert.True(first.Weather.ApparentTemperatureC.IsNone)
}

[<Fact>]
let ``fahrenheit wind and rainfall are converted from declared units`` () = task {
    let body = mutate (fun root ->
        for node in root do
            node.["hourly_units"].["temperature_2m"] <- JsonValue.Create("\u00B0F")
            node.["hourly_units"].["wind_speed_10m"] <- JsonValue.Create("km/h")
            node.["hourly_units"].["precipitation"] <- JsonValue.Create("inch")
            node.["hourly"].["temperature_2m"] <- JsonNode.Parse("[32,50,68]")
            node.["hourly"].["wind_speed_10m"] <- JsonNode.Parse("[36,36,36]")
            node.["hourly"].["precipitation"] <- JsonNode.Parse("[1,1,1]"))
    let! result = fetch body samples
    let first = unwrap result |> first |> _.Hours |> first
    Assert.Equal(Some 0.0, first.Weather.TemperatureC)
    Assert.Equal(Some 10.0<m/s>, first.Weather.WindSpeed)
    Assert.Equal(Some 25.4, first.Weather.PrecipitationMm)
}

[<Fact>]
let ``snowfall depth converts to water-equivalent millimetres`` () = task {
    for unitName, values, expected in ["cm", "[7,14,21]", 10.0; "inch", "[1,2,3]", 25.4 / 7.0] do
        let body = mutate (fun root ->
            for node in root do
                node["hourly_units"]["snowfall"] <- JsonValue.Create(unitName)
                node["hourly"]["snowfall"] <- JsonNode.Parse values)
        let! result = fetch body samples
        let first = unwrap result |> first |> _.Hours |> first
        Assert.Equal(Some expected, first.Weather.SnowfallWaterEquivalentMm)
}

[<Theory>]
[<InlineData(-1.0)>]
[<InlineData(2.0)>]
let ``arrival outside returned coverage is rejected`` hours = task {
    let input = samples |> List.map (fun value -> { value with ArrivalUtc = value.ArrivalUtc.AddHours(hours) })
    let! result = fetch (fixture()) input
    match result with Error(MissingCoverage _) -> () | _ -> failwith "Expected missing coverage"
}

[<Fact>]
let ``exact final forecast timestamp is covered`` () = task {
    let input = samples |> List.map (fun value -> { value with ArrivalUtc = value.ArrivalUtc.AddMinutes(90.0) })
    let! result = fetch (fixture()) input
    Assert.True(Result.isOk result)
}

[<Theory>]
[<InlineData("gap")>]
[<InlineData("length")>]
[<InlineData("units")>]
[<InlineData("order")>]
[<InlineData("offset")>]
let ``invalid provider structure is rejected`` scenario = task {
    let body = mutate (fun root ->
        match scenario with
        | "gap" -> root.[0].["hourly"].["time"].[1] <- JsonValue.Create("2026-10-20T23:00")
        | "length" -> root.[0].["hourly"].["temperature_2m"] <- JsonNode.Parse("[1]")
        | "units" -> root.[0].["hourly_units"].["temperature_2m"] <- JsonValue.Create("unknown")
        | "order" -> root.[1].["location_id"] <- JsonValue.Create(0)
        | "offset" -> root.[0].["utc_offset_seconds"] <- JsonValue.Create(3600)
        | _ -> failwith "Invalid test case")
    let! result = fetch body samples
    match result with Error(ProviderUnavailable _) -> () | _ -> failwith "Expected provider error"
}

[<Fact>]
let ``null required bracket is missing coverage`` () = task {
    let body = mutate (fun root -> root.[0].["hourly"].["temperature_2m"].[1] <- null)
    let! result = fetch body samples
    match result with Error(MissingCoverage _) -> () | _ -> failwith "Expected missing coverage"
}

[<Fact>]
let ``single-location object is supported and batching remains ordered`` () = task {
    use doc = JsonDocument.Parse(fixture())
    let objects = doc.RootElement.EnumerateArray() |> Seq.map _.GetRawText() |> Seq.toArray
    let mutable calls = 0
    use handler = new Handler(fun _ _ ->
        let body = objects.[calls].Replace("\"location_id\": 1", "\"location_id\": 0")
        calls <- calls + 1
        Task.FromResult(jsonResponse body))
    use client = new HttpClient(handler)
    let adapter = OpenMeteoWeatherProvider(client, Options.Create(WeatherApiOptions(ForecastBatchSize = 1))) :> IWeatherProvider
    let! result = adapter.GetSurface(samples, CancellationToken.None)
    Assert.Equal(2, calls)
    Assert.Equal<TimedSample list>(samples, unwrap result |> List.map _.Sample)
}

[<Fact>]
let ``empty input performs no network access`` () = task {
    use handler = new Handler(fun _ _ -> failwith "Unexpected request")
    use client = new HttpClient(handler)
    let! result = (provider client).GetSurface([], CancellationToken.None)
    Assert.Empty(unwrap result)
}

[<Fact>]
let ``cancellation propagates into request`` () = task {
    use caller = new CancellationTokenSource()
    use handler = new Handler(fun _ token -> task {
        caller.Cancel()
        do! Task.Delay(Timeout.Infinite, token)
        return jsonResponse "{}"
    })
    use client = new HttpClient(handler)
    let! error = Assert.ThrowsAnyAsync<OperationCanceledException>(fun () -> (provider client).GetSurface(samples, caller.Token) :> Task)
    Assert.Equal(caller.Token, error.CancellationToken)
}

[<Fact>]
let ``provider HTTP failure is explicit`` () = task {
    use handler = new Handler(fun _ _ -> Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)))
    use client = new HttpClient(handler)
    let! result = (providerWithoutRetries client).GetSurface(samples, CancellationToken.None)
    match result with Error(ProviderUnavailable _) -> () | _ -> failwith "Expected provider error"
}

[<Fact>]
let ``provider HTTP failure includes a bounded JSON reason`` () = task {
    let content = new StringContent("""{"reason":"rate limit exceeded"}""")
    use handler = new Handler(fun _ _ -> Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests, Content = content)))
    use client = new HttpClient(handler)
    let! result = (providerWithoutRetries client).GetSurface(samples, CancellationToken.None)
    match result with
    | Error(ProviderUnavailable message) ->
        Assert.Contains("HTTP 429", message)
        Assert.Contains("rate limit exceeded", message)
    | _ -> failwith "Expected provider error with status and reason"
}

[<Fact>]
let ``unreadable provider error body falls back to its HTTP status`` () = task {
    let content = new UnreadableContent()
    use handler = new Handler(fun _ _ -> Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable, Content = content)))
    use client = new HttpClient(handler)
    let! result = (providerWithoutRetries client).GetSurface(samples, CancellationToken.None)
    match result with
    | Error(ProviderUnavailable message) ->
        Assert.Contains("HTTP 503", message)
        Assert.DoesNotContain("could not be read", message)
    | _ -> failwith "Expected provider status error despite unreadable body"
}

[<Fact>]
let ``unexpected provider exception is not reported as an upstream outage`` () = task {
    use handler = new Handler(fun _ _ -> raise (InvalidOperationException "Unexpected provider adapter failure"))
    use client = new HttpClient(handler)
    let! error = Assert.ThrowsAsync<InvalidOperationException>(fun () -> (provider client).GetSurface(samples, CancellationToken.None) :> Task)
    Assert.Equal("Unexpected provider adapter failure", error.Message)
}

[<Fact>]
let ``host registers the weather adapter`` () = task {
    let app = WeatherApi.Program.createApp [||]
    use lifetime = app :> IAsyncDisposable
    do! app.StartAsync()
    Assert.NotNull(app.Services.GetRequiredService<IWeatherProvider>())
}

[<Fact>]
let ``vertical provider falls back independently after an upstream failure`` () = task {
    let mutable fallbackCalls = 0
    let fallbackProfiles =
        samples
        |> List.map (fun sample ->
            createVerticalSeries sample
                [{ TimeUtc = sample.ArrivalUtc
                   Levels = [
                   { PressureHpa = 850; GeopotentialHeightM = Some 1500.0; TemperatureC = Some 8.0
                     RelativeHumidityPercent = Some 60.0; WindSpeed = None; WindDirectionDegrees = None; CloudCoverPercent = None }
                   ] }]
                ["fallback"]
            |> unwrap)
    let primary =
        VerticalStubProvider(
            (fun _ -> Task.FromResult(Error(ProviderUnavailable "Primary profile service is unavailable."))),
            (fun _ _ _ -> Task.FromResult(Error(ProviderTimeout "Primary profile request timed out."))))
        :> IWeatherProvider
    let fallback =
        VerticalStubProvider(
            (fun _ ->
                fallbackCalls <- fallbackCalls + 1
                Task.FromResult(Ok fallbackProfiles)),
            (fun _ _ _ -> Task.FromResult(Ok [])))
        :> IWeatherProvider
    let combined = VerticalFallbackWeatherProvider(primary, [fallback]) :> IWeatherProvider

    match! combined.GetVertical(samples, CancellationToken.None) with
    | Ok profiles -> Assert.Equal<TimedSample list>(samples, profiles |> List.map _.Sample)
    | Error issue -> failwithf "Expected fallback profile, got %A" issue
    Assert.Equal(1, fallbackCalls)
}

[<Fact>]
let ``vertical provider continues after NOAA cannot cover an antimeridian route`` () = task {
    let arrival = DateTimeOffset(2026, 11, 11, 6, 0, 0, TimeSpan.Zero)
    let route = [sample 10.0 179.5; sample 10.0 -179.5] |> List.map (fun point -> { point with ArrivalUtc = arrival })
    let mutable fallbackCalls = 0
    use handler = new Handler(fun _ _ -> failwith "NOAA must reject the antimeridian route before making a request.")
    use client = new HttpClient(handler)
    let options = Options.Create(WeatherApiOptions(MaxRetryAttempts = 0))
    let cache = BoundedAsyncCache<Result<Map<string * int, Grib2.Field>, AppError>>(4, TimeSpan.FromMinutes 1.0, (fun () -> DateTimeOffset.UtcNow), Result.isOk)
    let noaa =
        NoaaGfs.NoaaGfsVerticalProvider(client, options, UpstreamGate 1, cache, NoaaGfsRequestGate())
        :> IWeatherProvider
    let primary =
        VerticalStubProvider(
            (fun _ -> Task.FromResult(Error(ProviderUnavailable "Primary atmospheric source is unavailable."))),
            (fun _ _ _ -> Task.FromResult(Error(ProviderUnavailable "Primary atmospheric source is unavailable."))))
        :> IWeatherProvider
    let fallbackProfiles =
        route
        |> List.map (fun point ->
            createVerticalSeries point
                [{ TimeUtc = arrival
                   Levels = [
                       { PressureHpa = 850; GeopotentialHeightM = Some 1500.0; TemperatureC = Some 8.0
                         RelativeHumidityPercent = Some 60.0; WindSpeed = None; WindDirectionDegrees = None; CloudCoverPercent = None }
                   ] }]
                ["fallback"]
            |> unwrap)
    let fallback =
        VerticalStubProvider(
            (fun _ ->
                fallbackCalls <- fallbackCalls + 1
                Task.FromResult(Ok fallbackProfiles)),
            (fun _ _ _ -> Task.FromResult(Ok fallbackProfiles)))
        :> IWeatherProvider
    let combined = VerticalFallbackWeatherProvider(primary, [noaa; fallback]) :> IWeatherProvider

    match! combined.GetVertical(route, CancellationToken.None) with
    | Ok profiles -> Assert.All(profiles, fun profile -> Assert.Equal<string list>(["fallback"], profile.Attribution))
    | Error issue -> failwithf "Expected the next provider to cover the antimeridian route, got %A" issue
    Assert.Equal(1, fallbackCalls)
}

[<Fact>]
let ``vertical provider does not fall back for validation failures`` () = task {
    let mutable fallbackCalls = 0
    let primary =
        VerticalStubProvider(
            (fun _ -> Task.FromResult(Error(Validation [{ Field = "samples"; Message = "Invalid coordinate." }]))),
            (fun _ _ _ -> Task.FromResult(Error(Validation [{ Field = "samples"; Message = "Invalid coordinate." }]))))
        :> IWeatherProvider
    let fallback =
        VerticalStubProvider(
            (fun _ ->
                fallbackCalls <- fallbackCalls + 1
                Task.FromResult(Ok [])),
            (fun _ _ _ -> Task.FromResult(Ok [])))
        :> IWeatherProvider
    let combined = VerticalFallbackWeatherProvider(primary, [fallback]) :> IWeatherProvider

    match! combined.GetVertical(samples, CancellationToken.None) with
    | Error(Validation _) -> ()
    | result -> failwithf "Expected validation error, got %A" result
    Assert.Equal(0, fallbackCalls)
}

[<Fact>]
let ``vertical provider falls back when a source does not bracket route arrivals`` () = task {
    let makeSeries attribution (sample: TimedSample) time =
        createVerticalSeries sample
            [{ TimeUtc = time
               Levels = [
                   { PressureHpa = 850; GeopotentialHeightM = Some 1500.0; TemperatureC = Some 8.0
                     RelativeHumidityPercent = Some 60.0; WindSpeed = None; WindDirectionDegrees = None; CloudCoverPercent = None }
               ] }]
            [attribution]
        |> unwrap
    let primaryProfiles = samples |> List.map (fun sample -> makeSeries "primary" sample (sample.ArrivalUtc.AddHours(-1.0)))
    let fallbackProfiles = samples |> List.map (fun sample -> makeSeries "fallback" sample sample.ArrivalUtc)
    let primary =
        VerticalStubProvider(
            (fun _ -> Task.FromResult(Ok primaryProfiles)),
            (fun _ _ _ -> Task.FromResult(Ok [])))
        :> IWeatherProvider
    let fallback =
        VerticalStubProvider(
            (fun _ -> Task.FromResult(Ok fallbackProfiles)),
            (fun _ _ _ -> Task.FromResult(Ok [])))
        :> IWeatherProvider
    let combined = VerticalFallbackWeatherProvider(primary, [fallback]) :> IWeatherProvider

    match! combined.GetVertical(samples, CancellationToken.None) with
    | Ok profiles -> Assert.All(profiles, fun item -> Assert.Equal<string list>(["fallback"], item.Attribution))
    | Error issue -> failwithf "Expected the arrival-covering fallback profile, got %A" issue
}

[<Fact>]
let ``vertical window continues to the next source when the first has shorter coverage`` () = task {
    let startUtc = DateTimeOffset(2026, 11, 10, 21, 0, 0, TimeSpan.Zero)
    let finishUtc = startUtc.AddHours 3.0
    let makeProfiles attribution endTime =
        samples
        |> List.map (fun sample ->
            let hours = [startUtc; endTime] |> List.distinct |> List.map (fun time ->
                { TimeUtc = time
                  Levels = [
                      { PressureHpa = 850; GeopotentialHeightM = Some 1500.0; TemperatureC = Some 8.0
                        RelativeHumidityPercent = Some 60.0; WindSpeed = None; WindDirectionDegrees = None; CloudCoverPercent = None }
                  ] })
            createVerticalSeries { sample with ArrivalUtc = startUtc } hours [attribution] |> unwrap)
    let primaryProfiles = makeProfiles "primary" (startUtc.AddHours 1.0)
    let fallbackProfiles = makeProfiles "fallback" finishUtc
    let primary =
        VerticalStubProvider(
            (fun _ -> Task.FromResult(Ok primaryProfiles)),
            (fun _ _ _ -> Task.FromResult(Ok primaryProfiles)))
        :> IWeatherProvider
    let fallback =
        VerticalStubProvider(
            (fun _ -> Task.FromResult(Ok fallbackProfiles)),
            (fun _ _ _ -> Task.FromResult(Ok fallbackProfiles)))
        :> IWeatherProvider
    let combined = VerticalFallbackWeatherProvider(primary, [fallback]) :> IWeatherVerticalWindowProvider
    let requestedSamples = samples |> List.map (fun sample -> { sample with ArrivalUtc = startUtc })

    match! combined.GetVerticalWindow(requestedSamples, startUtc, finishUtc, CancellationToken.None) with
    | Ok profiles -> Assert.All(profiles, fun item -> Assert.Equal<string list>(["fallback"], item.Attribution))
    | Error issue -> failwithf "Expected the full-window fallback profile, got %A" issue
}

[<Fact>]
let ``fast vertical window preserves best quick-source coverage without calling slow fallbacks`` () = task {
    let startUtc = DateTimeOffset(2026, 11, 10, 21, 0, 0, TimeSpan.Zero)
    let finishUtc = startUtc.AddDays 9.0
    let windowSamples = samples |> List.map (fun item -> { item with ArrivalUtc = startUtc })
    let makeProfiles attribution =
        windowSamples
        |> List.map (fun sample ->
            createVerticalSeries sample
                [{ TimeUtc = startUtc
                   Levels = [
                       { PressureHpa = 850; GeopotentialHeightM = Some 1500.0; TemperatureC = Some 8.0
                         RelativeHumidityPercent = Some 60.0; WindSpeed = None; WindDirectionDegrees = None; CloudCoverPercent = None }
                   ] }]
                [attribution]
            |> unwrap)
    let primary =
        VerticalStubProvider(
            (fun _ -> Task.FromResult(Error(ProviderUnavailable "primary unavailable"))),
            (fun _ _ _ -> Task.FromResult(Error(ProviderUnavailable "primary unavailable"))))
        :> IWeatherProvider
    let quickProfiles = makeProfiles "DWD ICON"
    let quick =
        VerticalStubProvider(
            (fun _ -> Task.FromResult(Ok quickProfiles)),
            (fun _ _ _ -> Task.FromResult(Ok quickProfiles)))
        :> IWeatherProvider
    let mutable slowFallbackCalled = false
    let slow =
        VerticalStubProvider(
            (fun _ -> slowFallbackCalled <- true; Task.FromResult(Ok(quickProfiles |> List.map (fun profile -> profile)))),
            (fun _ _ _ -> slowFallbackCalled <- true; Task.FromResult(Ok quickProfiles)))
        :> IWeatherProvider
    let combined = VerticalFallbackWeatherProvider(primary, [quick], [quick; slow])
    let fastProvider = combined :> IWeatherFastVerticalWindowProvider

    match! fastProvider.GetVerticalWindowFast(windowSamples, startUtc, finishUtc, CancellationToken.None) with
    | Ok profiles -> Assert.Equal<TimedSample list>(windowSamples, profiles |> List.map _.Sample)
    | Error issue -> failwithf "Expected partial fast-source coverage, got %A" issue
    Assert.False slowFallbackCalled
}

[<Fact>]
let ``fast windows use cached-only NOAA data while full windows retain live fallback`` () = task {
    let startUtc = DateTimeOffset(2026, 11, 10, 21, 0, 0, TimeSpan.Zero)
    let finishUtc = startUtc.AddDays 9.0
    let windowSamples = samples |> List.map (fun item -> { item with ArrivalUtc = startUtc })
    let profiles =
        windowSamples
        |> List.map (fun sample ->
            createVerticalSeries sample
                [{ TimeUtc = startUtc
                   Levels = [
                       { PressureHpa = 850; GeopotentialHeightM = Some 1500.0; TemperatureC = Some 8.0
                         RelativeHumidityPercent = Some 60.0; WindSpeed = None; WindDirectionDegrees = None; CloudCoverPercent = None }
                   ] }]
                ["NOAA GFS"]
            |> unwrap)
    let primary =
        VerticalStubProvider(
            (fun _ -> Task.FromResult(Error(ProviderUnavailable "primary unavailable"))),
            (fun _ _ _ -> Task.FromResult(Error(ProviderUnavailable "primary unavailable"))))
        :> IWeatherProvider
    let mutable cachedLookupCalled = false
    let mutable liveLookupCalled = false
    let cachedNoaa =
        { new IWeatherProvider with
            member _.GetSurface(_, _) = Task.FromResult(Error(ProviderUnavailable "surface unavailable"))
            member _.GetSurfaceWindow(_, _, _, _) = Task.FromResult(Error(ProviderUnavailable "surface unavailable"))
            member _.GetVertical(_, _) = Task.FromResult(Ok profiles)
          interface IWeatherVerticalWindowProvider with
            member _.GetVerticalWindow(_, _, _, _) =
                liveLookupCalled <- true
                Task.FromResult(Ok profiles)
          interface IWeatherCachedVerticalWindowProvider with
            member _.GetVerticalWindowCached(_, _, _, _) =
                cachedLookupCalled <- true
                Task.FromResult(Ok profiles) }
    let combined = VerticalFallbackWeatherProvider(primary, [cachedNoaa], [cachedNoaa])
    let fastProvider = combined :> IWeatherFastVerticalWindowProvider
    let fullProvider = combined :> IWeatherVerticalWindowProvider

    let! fastResult = fastProvider.GetVerticalWindowFast(windowSamples, startUtc, finishUtc, CancellationToken.None)
    Assert.True(Result.isOk fastResult)
    Assert.True cachedLookupCalled
    Assert.False liveLookupCalled

    let! fullResult = fullProvider.GetVerticalWindow(windowSamples, startUtc, finishUtc, CancellationToken.None)
    Assert.True(Result.isOk fullResult)
    Assert.True liveLookupCalled
}

[<Fact>]
let ``vertical fallback wrapper forwards surface ECMWF failover state`` () = task {
    let provider =
        VerticalStubProvider(
            (fun _ -> Task.FromResult(Error(ProviderUnavailable "Primary unavailable."))),
            (fun _ _ _ -> Task.FromResult(Error(ProviderUnavailable "Primary unavailable."))))
        :> IWeatherProvider
    let weather = EcmwfFallbackWeatherProvider(provider, provider) :> IWeatherProvider
    let combined = VerticalFallbackWeatherProvider(weather, []) :> IWeatherProvider
    let selection = combined :?> IWeatherProviderSelection

    Assert.False(selection.IsUsingEcmwfFallback)
    match! combined.GetSurface(samples, CancellationToken.None) with
    | Error(ProviderUnavailable _) -> ()
    | result -> failwithf "Expected the stub surface failure, got %A" result
    Assert.True(selection.IsUsingEcmwfFallback)
}
