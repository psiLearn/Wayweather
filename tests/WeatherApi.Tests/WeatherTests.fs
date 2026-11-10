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
    let provider = OpenMeteoWeatherProvider(client, Options.Create(WeatherApiOptions())) :> IWeatherVerticalWindowProvider
    let! result = provider.GetVerticalWindow(endpoints, startUtc, endUtc, CancellationToken.None)
    let series = unwrap result
    Assert.Equal(2, series.Length)
    for location in series do
        Assert.Equal(startUtc, (first location.Hours).TimeUtc)
        Assert.Equal(endUtc, (location.Hours |> List.last).TimeUtc)
        Assert.Contains((first location.Hours).Levels, fun level -> level.PressureHpa = 500 && level.TemperatureC.IsSome && level.RelativeHumidityPercent.IsSome)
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
    let! result = (provider client).GetSurface(samples, CancellationToken.None)
    match result with Error(ProviderUnavailable _) -> () | _ -> failwith "Expected provider error"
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
