module Tests

open System
open System.Net
open System.Net.Http
open System.IO
open System.Threading
open System.Threading.Tasks
open System.Text.Json
open System.Xml.Linq
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Options
open Xunit
open WeatherApi
open WeatherApi.Domain
open WeatherApi.ForecastService
open WeatherApi.Program

type private MutableClock(initial: DateTimeOffset) =
    let mutable now = initial
    member _.Advance duration = now <- now.Add duration
    interface IClock with member _.UtcNow = now

type private TestElevationProvider(failure: AppError option) =
    interface Elevation.IElevationProvider with
        member _.Enrich(samples, _) = task {
            match failure with
            | Some error -> return Error error
            | None ->
                let provenance: Elevation.Provenance = {
                    Provider = "test"
                    Dataset = "test elevation"
                    VerticalReference = "test datum"
                    RetrievedAtUtc = DateTimeOffset(2026, 10, 20, 21, 0, 0, TimeSpan.Zero)
                    Attribution = ["test"]
                }
                return Ok(samples |> List.map (fun sample -> {
                    Sample = { sample with TerrainElevation = Some(20.0<Domain.m>) }
                    Provenance = provenance
                    QualityFlags = []
                }))
        }

type private FixtureHandler(body: string) =
    inherit HttpMessageHandler()
    override _.SendAsync(_, _) =
        Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK, Content = new StringContent(body)))

type private BlockingElevationProvider(started: TaskCompletionSource<unit>, cancellationObserved: TaskCompletionSource<unit>) =
    interface Elevation.IElevationProvider with
        member _.Enrich(_, cancellationToken) = task {
            started.TrySetResult() |> ignore
            use _registration = cancellationToken.Register(fun () -> cancellationObserved.TrySetResult() |> ignore)
            do! Task.Delay(Timeout.Infinite, cancellationToken)
            return Error(ProviderUnavailable "The request should have been cancelled.")
        }

let private requestJson = """{"path":{"type":"LineString","coordinates":[[13.405,52.52],[13.406,52.521]]},"departureTime":"2026-10-20T21:30:00Z","averageSpeedKmh":5}"""

let private startForecastHost (clock: MutableClock) (elevationProvider: Elevation.IElevationProvider) = task {
    let app = createAppWithServices [| "--urls"; "http://127.0.0.1:0" |] (fun services ->
        services.AddSingleton<ForecastService.IClock>(clock) |> ignore
        services.AddSingleton<Elevation.IElevationProvider>(elevationProvider) |> ignore
        services.AddSingleton<Weather.IWeatherProvider>(fun provider ->
            let body = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "surface.json"))
            let client = new HttpClient(new FixtureHandler(body))
            Weather.OpenMeteoWeatherProvider(client, provider.GetRequiredService<IOptions<WeatherApiOptions>>()) :> Weather.IWeatherProvider) |> ignore)
    do! app.StartAsync()
    let client = new HttpClient(BaseAddress = Uri(app.Urls |> Seq.exactlyOne))
    return app, client
}

[<Theory>]
[<InlineData("/health", 200, "status", "healthy")>]
[<InlineData("/missing", 404, "error", "Not found")>]
let ``host serves health JSON and rejects unknown routes``
    (path: string)
    (statusCode: int)
    (propertyName: string)
    (expectedValue: string)
    =
    task {
        let app = createApp [| "--urls"; "http://127.0.0.1:0" |]
        use lifetime = app :> System.IAsyncDisposable
        do! app.StartAsync()

        use client = new HttpClient()
        use! response = client.GetAsync((app.Urls |> Seq.exactlyOne) + path)
        Assert.Equal(enum<HttpStatusCode> statusCode, response.StatusCode)
        Assert.Equal("application/json", response.Content.Headers.ContentType.MediaType)

        let! body = response.Content.ReadAsStringAsync()
        use document = JsonDocument.Parse(body)
        Assert.Equal(expectedValue, document.RootElement.GetProperty(propertyName).GetString())
    }

[<Fact>]
let ``POST creates a forecast that GET retrieves`` () = task {
    let clock = MutableClock(DateTimeOffset(2026, 10, 20, 21, 0, 0, TimeSpan.Zero))
    let! app, client = startForecastHost clock (TestElevationProvider(None) :> Elevation.IElevationProvider)
    use lifetime = app :> System.IAsyncDisposable
    use client = client
    use content = new StringContent(requestJson, System.Text.Encoding.UTF8, "application/json")
    use! created = client.PostAsync("/api/v1/route-forecasts", content)
    Assert.Equal(HttpStatusCode.Created, created.StatusCode)
    Assert.Equal("application/json", created.Content.Headers.ContentType.MediaType)
    Assert.NotNull created.Headers.Location
    let! body = created.Content.ReadAsStringAsync()
    use document = JsonDocument.Parse body
    let id = document.RootElement.GetProperty("id").GetString()
    Assert.Equal(created.Headers.Location.OriginalString, $"/api/v1/route-forecasts/{id}")
    Assert.Equal(created.Headers.Location.OriginalString, document.RootElement.GetProperty("resultUrl").GetString())
    let chartUrl = document.RootElement.GetProperty("meteogramUrl").GetString()
    Assert.Equal($"/api/v1/route-forecasts/{id}/meteogram.svg", chartUrl)
    use! retrieved = client.GetAsync created.Headers.Location
    Assert.Equal(HttpStatusCode.OK, retrieved.StatusCode)
    let! retrievedBody = retrieved.Content.ReadAsStringAsync()
    use retrievedDocument = JsonDocument.Parse retrievedBody
    Assert.Equal(id, retrievedDocument.RootElement.GetProperty("id").GetString())
    use! chart = client.GetAsync chartUrl
    Assert.Equal(HttpStatusCode.OK, chart.StatusCode)
    Assert.Equal("image/svg+xml", chart.Content.Headers.ContentType.MediaType)
    let! svg = chart.Content.ReadAsStringAsync()
    let chartDocument = XDocument.Parse svg
    Assert.Equal("svg", chartDocument.Root.Name.LocalName)
}

[<Fact>]
let ``forecast POST returns ProblemDetails for invalid requests`` () = task {
    let clock = MutableClock(DateTimeOffset(2026, 10, 20, 21, 0, 0, TimeSpan.Zero))
    let! app, client = startForecastHost clock (TestElevationProvider(None) :> Elevation.IElevationProvider)
    use lifetime = app :> System.IAsyncDisposable
    use client = client
    use content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json")
    use! response = client.PostAsync("/api/v1/route-forecasts", content)
    Assert.Equal(enum<HttpStatusCode> 422, response.StatusCode)
    Assert.Equal("application/problem+json", response.Content.Headers.ContentType.MediaType)
    let! body = response.Content.ReadAsStringAsync()
    use document = JsonDocument.Parse body
    Assert.Equal(422, document.RootElement.GetProperty("status").GetInt32())
    let mutable pathErrors = Unchecked.defaultof<JsonElement>
    Assert.True(document.RootElement.GetProperty("errors").TryGetProperty("path", &pathErrors))
}

[<Fact>]
let ``forecast POST maps malformed JSON to bad request`` () = task {
    let clock = MutableClock(DateTimeOffset(2026, 10, 20, 21, 0, 0, TimeSpan.Zero))
    let! app, client = startForecastHost clock (TestElevationProvider(None) :> Elevation.IElevationProvider)
    use lifetime = app :> System.IAsyncDisposable
    use client = client
    use content = new StringContent("{", System.Text.Encoding.UTF8, "application/json")
    use! response = client.PostAsync("/api/v1/route-forecasts", content)
    Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode)
    Assert.Equal("application/problem+json", response.Content.Headers.ContentType.MediaType)
}

[<Fact>]
let ``expired forecasts are returned as not found`` () = task {
    let clock = MutableClock(DateTimeOffset(2026, 10, 20, 21, 0, 0, TimeSpan.Zero))
    let! app, client = startForecastHost clock (TestElevationProvider(None) :> Elevation.IElevationProvider)
    use lifetime = app :> System.IAsyncDisposable
    use client = client
    use content = new StringContent(requestJson, System.Text.Encoding.UTF8, "application/json")
    use! created = client.PostAsync("/api/v1/route-forecasts", content)
    Assert.Equal(HttpStatusCode.Created, created.StatusCode)
    clock.Advance(TimeSpan.FromMinutes 61.0)
    use! retrieved = client.GetAsync created.Headers.Location
    Assert.Equal(enum<HttpStatusCode> 404, retrieved.StatusCode)
}

[<Fact>]
let ``unknown forecast IDs are returned as not found`` () = task {
    let clock = MutableClock(DateTimeOffset(2026, 10, 20, 21, 0, 0, TimeSpan.Zero))
    let! app, client = startForecastHost clock (TestElevationProvider(None) :> Elevation.IElevationProvider)
    use lifetime = app :> System.IAsyncDisposable
    use client = client
    use! response = client.GetAsync($"/api/v1/route-forecasts/{Guid.NewGuid():D}")
    Assert.Equal(HttpStatusCode.NotFound, response.StatusCode)
    Assert.Equal("application/problem+json", response.Content.Headers.ContentType.MediaType)
    use! chart = client.GetAsync($"/api/v1/route-forecasts/{Guid.NewGuid():D}/meteogram.svg")
    Assert.Equal(HttpStatusCode.NotFound, chart.StatusCode)
}

[<Fact>]
let ``provider failures map to a gateway ProblemDetails response`` () = task {
    let clock = MutableClock(DateTimeOffset(2026, 10, 20, 21, 0, 0, TimeSpan.Zero))
    let! app, client = startForecastHost clock (TestElevationProvider(Some(ProviderUnavailable "test provider failure")) :> Elevation.IElevationProvider)
    use lifetime = app :> System.IAsyncDisposable
    use client = client
    use content = new StringContent(requestJson, System.Text.Encoding.UTF8, "application/json")
    use! response = client.PostAsync("/api/v1/route-forecasts", content)
    Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode)
    Assert.Equal("application/problem+json", response.Content.Headers.ContentType.MediaType)
}

[<Fact>]
let ``provider timeouts map to gateway timeout ProblemDetails`` () = task {
    let clock = MutableClock(DateTimeOffset(2026, 10, 20, 21, 0, 0, TimeSpan.Zero))
    let! app, client = startForecastHost clock (TestElevationProvider(Some(ProviderTimeout "test provider timeout")) :> Elevation.IElevationProvider)
    use lifetime = app :> System.IAsyncDisposable
    use client = client
    use content = new StringContent(requestJson, System.Text.Encoding.UTF8, "application/json")
    use! response = client.PostAsync("/api/v1/route-forecasts", content)
    Assert.Equal(enum<HttpStatusCode> 504, response.StatusCode)
    Assert.Equal("application/problem+json", response.Content.Headers.ContentType.MediaType)
}

[<Fact>]
let ``HTTP request cancellation reaches the provider`` () = task {
    let clock = MutableClock(DateTimeOffset(2026, 10, 20, 21, 0, 0, TimeSpan.Zero))
    let started = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
    let cancellationObserved = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
    let provider = BlockingElevationProvider(started, cancellationObserved) :> Elevation.IElevationProvider
    let! app, client = startForecastHost clock provider
    use lifetime = app :> System.IAsyncDisposable
    use client = client
    use cancellation = new CancellationTokenSource()
    use content = new StringContent(requestJson, System.Text.Encoding.UTF8, "application/json")
    use request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/route-forecasts", Content = content)
    let pending = client.SendAsync(request, cancellation.Token)
    do! started.Task
    cancellation.Cancel()
    do! cancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds 5.0)
    let! _ = Assert.ThrowsAnyAsync<OperationCanceledException>(fun () -> pending :> Task)
    return ()
}
