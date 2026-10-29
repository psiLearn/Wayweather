module WeatherApi.ElevationTests

open System
open System.Net
open System.Net.Http
open System.IO
open System.Globalization
open System.Threading
open System.Threading.Tasks
open Microsoft.Extensions.Options
open Microsoft.Extensions.DependencyInjection
open Xunit
open WeatherApi
open WeatherApi.Domain
open WeatherApi.Elevation

type private FakeHandler(send: HttpRequestMessage -> CancellationToken -> Task<HttpResponseMessage>) =
    inherit HttpMessageHandler()
    override _.SendAsync(request, token) = send request token

type private DelayedContent(onRead: unit -> unit) =
    inherit HttpContent()
    override _.TryComputeLength(length: byref<int64>) =
        length <- 0L
        false
    override _.SerializeToStreamAsync(_: Stream, _: TransportContext) =
        Task.FromException(InvalidOperationException("Expected cancellable body reading."))
    override _.SerializeToStreamAsync(_: Stream, _: TransportContext, token: CancellationToken) =
        onRead ()
        Task.Delay(Timeout.Infinite, token)

let private response body = new HttpResponseMessage(HttpStatusCode.OK, Content = new StringContent(body))
let private sample index : TimedSample = {
    Position = { Latitude = 47.0 + float index * 0.001; Longitude = 11.0 - float index * 0.002 }
    Distance = float index * 1.0<km>
    ArrivalUtc = DateTimeOffset(2026, 10, 26, 8, 0, 0, TimeSpan.Zero).AddMinutes(float index)
    TerrainElevation = None
}
let private expectedElevationIndices sampleCount =
    if sampleCount <= 100 then [ 0 .. sampleCount - 1 ]
    else
        [ 0 .. 99 ]
        |> List.map (fun index -> int (Math.Round(float index * float (sampleCount - 1) / 99.0)))
let private provider client options = OpenMeteoElevationProvider(client, Options.Create options) :> IElevationProvider
let private unwrap = function Ok value -> value | Error issue -> failwithf "Unexpected error: %A" issue

[<Theory>]
[<InlineData(0, 0)>]
[<InlineData(1, 1)>]
[<InlineData(100, 1)>]
[<InlineData(101, 1)>]
[<InlineData(200, 1)>]
let ``batches preserve all samples in original order`` count expectedCalls = task {
    let mutable calls = 0
    use handler = new FakeHandler(fun request token -> task {
        Assert.True(token.CanBeCanceled)
        let query = request.RequestUri.Query.TrimStart('?').Split('&')
        let latitudes = query |> Array.find (fun part -> part.StartsWith("latitude="))
        let length = latitudes.Substring(9).Split(',').Length
        Assert.InRange(length, 1, 100)
        let requestedIndices = expectedElevationIndices count |> List.toArray
        Assert.Equal(requestedIndices.Length, length)
        let readCoordinates key =
            let entry = query |> Array.find (fun part -> part.StartsWith(key + "="))
            Uri.UnescapeDataString(entry.Substring(key.Length + 1)).Split(',')
            |> Array.map (fun value -> Double.Parse(value, CultureInfo.InvariantCulture))
        let expected = requestedIndices |> Array.map (fun index -> (sample index).Position)
        Assert.Equal<float array>(expected |> Array.map _.Latitude, readCoordinates "latitude")
        Assert.Equal<float array>(expected |> Array.map _.Longitude, readCoordinates "longitude")
        let values = requestedIndices |> Array.map string |> String.concat ","
        calls <- calls + 1
        return response ($"{{\"elevation\":[{values}]}}")
    })
    use client = new HttpClient(handler)
    let input = [for i in 0 .. count - 1 -> sample i]
    let! result = (provider client (WeatherApiOptions())).Enrich(input, CancellationToken.None)
    let enriched = unwrap result
    Assert.Equal(expectedCalls, calls)
    Assert.Equal(count, enriched.Length)
    for index, item in List.indexed enriched do
        Assert.Equal<TimedSample>({ input[index] with TerrainElevation = Some(float index * 1.0<m>) }, item.Sample)
        Assert.Equal("EGM2008", item.Provenance.VerticalReference)
        if expectedElevationIndices count |> List.contains index then Assert.Empty(item.QualityFlags)
        else Assert.Equal<QualityFlag list>([InterpolatedElevation], item.QualityFlags)
}

[<Fact>]
let ``null elevations are flagged and negative elevations remain valid`` () = task {
    use handler = new FakeHandler(fun _ _ -> Task.FromResult(response "{\"elevation\":[null,-12.5,0]}"))
    use client = new HttpClient(handler)
    let! result = (provider client (WeatherApiOptions())).Enrich([sample 0; sample 1; sample 2], CancellationToken.None)
    let values = unwrap result
    Assert.True(values[0].Sample.TerrainElevation.IsNone)
    Assert.Equal<QualityFlag list>([MissingElevation], values[0].QualityFlags)
    Assert.Equal(Some -12.5<m>, values[1].Sample.TerrainElevation)
    Assert.Equal(Some 0.0<m>, values[2].Sample.TerrainElevation)
    Assert.Contains("Copernicus DEM", values[0].Provenance.Attribution)
}

[<Theory>]
[<InlineData("{")>]
[<InlineData("[]")>]
[<InlineData("{}")>]
[<InlineData("{\"elevation\":null}")>]
[<InlineData("{\"elevation\":[]}")>]
[<InlineData("{\"elevation\":[1,2]}")>]
[<InlineData("{\"elevation\":[\"12\"]}")>]
[<InlineData("{\"elevation\":[1e999]}")>]
let ``malformed provider data returns a typed error`` body = task {
    use handler = new FakeHandler(fun _ _ -> Task.FromResult(response body))
    use client = new HttpClient(handler)
    let! result = (provider client (WeatherApiOptions())).Enrich([sample 0], CancellationToken.None)
    match result with Error(ProviderUnavailable _) -> () | _ -> failwith "Expected provider failure"
}

[<Fact>]
let ``elevation rate limiting returns actionable provider error`` () = task {
    use handler = new FakeHandler(fun _ _ -> Task.FromResult(new HttpResponseMessage(enum<HttpStatusCode> 429)))
    use client = new HttpClient(handler)
    let options = WeatherApiOptions(MaxRetryAttempts = 0)
    let! result = (provider client options).Enrich([sample 0], CancellationToken.None)
    match result with
    | Error(ProviderUnavailable detail) ->
        Assert.Contains("rate limiting", detail)
        Assert.Contains("retry", detail)
    | _ -> failwith "Expected an actionable provider rate-limit error"
}

[<Fact>]
let ``unexpected provider exception is not reported as an upstream outage`` () = task {
    use handler = new FakeHandler(fun _ _ -> raise (InvalidOperationException "Unexpected elevation adapter failure"))
    use client = new HttpClient(handler)
    let! error = Assert.ThrowsAsync<InvalidOperationException>(fun () ->
        (provider client (WeatherApiOptions())).Enrich([sample 0], CancellationToken.None) :> Task)
    Assert.Equal("Unexpected elevation adapter failure", error.Message)
}

[<Fact>]
let ``failure stops later batches without returning partial results`` () = task {
    let mutable calls = 0
    use handler = new FakeHandler(fun _ _ ->
        calls <- calls + 1
        Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)))
    use client = new HttpClient(handler)
    let options = WeatherApiOptions(ElevationBatchSize = 1, MaxRetryAttempts = 0)
    let! result = (provider client options).Enrich([sample 0; sample 1], CancellationToken.None)
    Assert.Equal(1, calls)
    Assert.True(Result.isError result)
}

[<Fact>]
let ``caller cancellation is propagated rather than classified as timeout`` () = task {
    use caller = new CancellationTokenSource()
    use handler = new FakeHandler(fun _ token -> task {
        caller.Cancel()
        do! Task.Delay(Timeout.Infinite, token)
        return response "{}"
    })
    use client = new HttpClient(handler)
    let! error = Assert.ThrowsAnyAsync<OperationCanceledException>(fun () ->
        (provider client (WeatherApiOptions())).Enrich([sample 0], caller.Token) :> Task)
    Assert.Equal(caller.Token, error.CancellationToken)
}

[<Fact>]
let ``request deadline produces a typed timeout`` () = task {
    use handler = new FakeHandler(fun _ token -> task {
        do! Task.Delay(Timeout.Infinite, token)
        return response "{}"
    })
    use client = new HttpClient(handler)
    let! result = (provider client (WeatherApiOptions(RequestTimeoutSeconds = 1))).Enrich([sample 0], CancellationToken.None)
    match result with Error(ProviderTimeout _) -> () | _ -> failwith "Expected timeout"
}

[<Fact>]
let ``host resolves typed elevation provider without network access`` () = task {
    let app = WeatherApi.Program.createApp [||]
    use lifetime = app :> IAsyncDisposable
    Assert.NotNull(app.Services.GetRequiredService<IElevationProvider>())
}

[<Theory>]
[<InlineData(0)>]
[<InlineData(4294968)>]
[<InlineData(Int32.MaxValue)>]
let ``unsupported timeout is rejected before sending requests`` seconds = task {
    use handler = new FakeHandler(fun _ _ -> failwith "No request should be sent")
    use client = new HttpClient(handler)
    let options = WeatherApiOptions(RequestTimeoutSeconds = seconds)
    Assert.Contains(Configuration.validate options, fun failure -> failure.StartsWith("WeatherApi:RequestTimeoutSeconds "))
    let! result = (provider client options).Enrich([sample 0], CancellationToken.None)
    match result with Error(Validation _) -> () | _ -> failwith "Expected timeout validation error"
}

[<Theory>]
[<InlineData(1)>]
[<InlineData(4294967)>]
let ``supported timeout boundaries allow requests`` seconds = task {
    use handler = new FakeHandler(fun _ _ -> Task.FromResult(response "{\"elevation\":[12]}"))
    use client = new HttpClient(handler)
    let options = WeatherApiOptions(RequestTimeoutSeconds = seconds)
    Assert.True(Configuration.isValid options)
    let! result = (provider client options).Enrich([sample 0], CancellationToken.None)
    Assert.Equal(Some 12.0<m>, (unwrap result).Head.Sample.TerrainElevation)
}

[<Fact>]
let ``caller cancellation interrupts response body reading`` () = task {
    use caller = new CancellationTokenSource()
    use handler = new FakeHandler(fun _ _ ->
        Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK, Content = new DelayedContent(fun () -> caller.Cancel()))))
    use client = new HttpClient(handler)
    let! error = Assert.ThrowsAnyAsync<OperationCanceledException>(fun () ->
        (provider client (WeatherApiOptions())).Enrich([sample 0], caller.Token) :> Task)
    Assert.Equal(caller.Token, error.CancellationToken)
}

[<Fact>]
let ``request deadline includes response body reading`` () = task {
    let mutable readingBody = false
    use handler = new FakeHandler(fun _ _ ->
        Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK, Content = new DelayedContent(fun () -> readingBody <- true))))
    use client = new HttpClient(handler)
    let! result = (provider client (WeatherApiOptions(RequestTimeoutSeconds = 1))).Enrich([sample 0], CancellationToken.None)
    Assert.True(readingBody)
    match result with Error(ProviderTimeout _) -> () | _ -> failwith "Expected body-read timeout"
}
