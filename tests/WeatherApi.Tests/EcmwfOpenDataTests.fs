module WeatherApi.Tests.EcmwfOpenDataTests

open System
open System.IO
open System.Net
open System.Net.Http
open System.Threading
open System.Threading.Tasks
open Microsoft.Extensions.Options
open Xunit
open WeatherApi
open WeatherApi.Domain
open WeatherApi.Weather
open WeatherApi.EcmwfOpenData

type private Handler(send: HttpRequestMessage -> Task<HttpResponseMessage>) =
    inherit HttpMessageHandler()
    override _.SendAsync(request, _) = send request

type private NonSeekableStream(payload: byte array) =
    inherit Stream()
    let mutable position = 0
    let mutable totalRead = 0

    member _.TotalRead = totalRead
    override _.CanRead = true
    override _.CanSeek = false
    override _.CanWrite = false
    override _.Length = raise (NotSupportedException())
    override _.Position with get () = raise (NotSupportedException()) and set _ = raise (NotSupportedException())
    override _.Flush() = ()
    override _.Read(buffer, offset, count) =
        let amount = min count (payload.Length - position)
        Array.Copy(payload, position, buffer, offset, amount)
        position <- position + amount
        totalRead <- totalRead + amount
        amount
    override _.ReadAsync(buffer: Memory<byte>, cancellationToken: CancellationToken) =
        cancellationToken.ThrowIfCancellationRequested()
        let amount = min buffer.Length (payload.Length - position)
        payload.AsMemory(position, amount).CopyTo buffer
        position <- position + amount
        totalRead <- totalRead + amount
        ValueTask<int>(amount)
    override _.Seek(_, _) = raise (NotSupportedException())
    override _.SetLength(_) = raise (NotSupportedException())
    override _.Write(_, _, _) = raise (NotSupportedException())

type private FailingProvider(issue: AppError) =
    interface IWeatherProvider with
        member _.GetSurface(_, _) = Task.FromResult(Error issue)
        member _.GetSurfaceWindow(_, _, _, _) = Task.FromResult(Error issue)
        member _.GetVertical(_, _) = Task.FromResult(Error issue)

let private grib = WeatherApi.Tests.Grib2Tests.Grib2Fixture.bytes
let private options () = WeatherApiOptions(MaxRetryAttempts = 0, MaxProviderResponseBytes = 4096)
let private run = DateTimeOffset(2026, 10, 30, 0, 0, 0, TimeSpan.Zero)
let private now = run.AddHours 14.0

let private sample arrival = {
    Position = { Latitude = 0.0; Longitude = 0.0 }
    Distance = 0.0<km>
    ArrivalUtc = arrival
    TerrainElevation = None
}

let private provider (handler: HttpMessageHandler) =
    let client = new HttpClient(handler)
    EcmwfOpenDataWeatherProvider(client, Options.Create(options()), UpstreamGate(4), fun () -> now) :> IWeatherProvider

[<Fact>]
let ``ECMWF index parser selects surface field byte ranges`` () =
    let index = """{"param":"t","levtype":"pl","_offset":0,"_length":40}
{"param":"2t","levtype":"sfc","_offset":129,"_length":456}"""
    Assert.Equal(Ok(Some { Offset = 129L; Length = 456L }), parseIndex "2t" index)
    Assert.Equal(Ok None, parseIndex "10u" index)

[<Fact>]
let ``ECMWF index parser rejects malformed and invalid byte ranges`` () =
    Assert.True(Result.isError (parseIndex "2t" "{malformed"))
    Assert.True(Result.isError (parseIndex "2t" """{"param":"2t","_offset":-1,"_length":2}"""))

[<Fact>]
let ``ECMWF precipitation uses the run baseline at step zero`` () =
    Assert.Equal(Some 1.25, intervalPrecipitationMm 0 0.00125 None)
    Assert.Equal(Some 0.5, intervalPrecipitationMm 3 0.0015 (Some 0.001))
    Assert.Equal(None, intervalPrecipitationMm 3 0.002 None)

[<Fact>]
let ``ECMWF CCSDS fixture decodes real temperature values and grid`` () =
    let path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "ecmwf-2t-20261029-12z-step6.grib2")
    match Grib2.parseBytes (File.ReadAllBytes path) with
    | Error issue -> failwithf "Expected the captured CCSDS/AEC field to decode, received %A" issue
    | Ok file ->
        let message = Assert.Single file.Messages
        let field = Assert.Single message.Fields
        Assert.Equal("K", field.Units)
        Assert.Equal(6, field.ForecastTime)
        Assert.Equal(1440, field.Grid.Ni)
        Assert.Equal(721, field.Grid.Nj)
        let berlinValue = Grib2.sampleBilinear 52.52 13.405 field
        Assert.True(berlinValue |> Option.exists (fun value -> value >= 180.0 && value <= 330.0))

[<Fact>]
let ``captured ECMWF surface fields decode the expected units and plausible values`` () =
    let fixtures = [
        "2t", "K", 180.0, 330.0
        "10u", "m s-1", -100.0, 100.0
        "10v", "m s-1", -100.0, 100.0
        "10fg", "m s-1", 0.0, 200.0
        "tp", "m", 0.0, 2.0
    ]
    for parameter, units, minimum, maximum in fixtures do
        let fileName = $"ecmwf-{parameter}-20261029-12z-step6.grib2"
        let path = Path.Combine(AppContext.BaseDirectory, "Fixtures", fileName)
        match Grib2.parseBytes (File.ReadAllBytes path) with
        | Error issue -> failwithf "Expected ECMWF %s to decode, received %A" parameter issue
        | Ok decoded ->
            let field = decoded.Messages |> List.collect _.Fields |> List.tryHead
            match field with
            | None -> failwithf "ECMWF %s field contained no GRIB2 values." parameter
            | Some value ->
                Assert.True(value.Units = units,
                            $"ECMWF {parameter} is GRIB parameter {value.ParameterCategory}-{value.ParameterNumber} with units '{value.Units}'.")
                let berlinValue = Grib2.sampleBilinear 52.52 13.405 value
                Assert.True(berlinValue |> Option.exists (fun item -> item >= minimum && item <= maximum),
                            $"ECMWF {parameter} sample was outside the expected range.")

[<Fact>]
let ``ECMWF provider samples a supported GRIB2 field and records model run`` () = task {
    let requests = ResizeArray<string>()
    use handler = new Handler(fun request -> task {
        requests.Add(request.RequestUri.AbsolutePath)
        if request.RequestUri.AbsolutePath.EndsWith(".index", StringComparison.Ordinal) then
            let line = $"{{\"param\":\"2t\",\"levtype\":\"sfc\",\"_offset\":0,\"_length\":{grib.Length}}}"
            return new HttpResponseMessage(HttpStatusCode.OK, Content = new StringContent(line))
        else
            let response = new HttpResponseMessage(HttpStatusCode.PartialContent, Content = new ByteArrayContent(grib))
            return response
    })
    let weather = provider handler
    let routeSample = sample (run.AddHours 1.5)
    let! result = weather.GetSurface([routeSample], CancellationToken.None)
    match result with
    | Error issue -> failwithf "Expected ECMWF surface data, got %A" issue
    | Ok [series] ->
        Assert.Equal(Some(280.0 - 273.15), (series.Hours |> List.head).Weather.TemperatureC)
        Assert.Equal("ECMWF Open Data", series.Metadata.Provider)
        Assert.Equal(Some run, series.Metadata.ModelRunUtc)
        Assert.Contains(requests, fun path -> path.Contains("/00z/ifs/0p25/oper/"))
    | Ok _ -> failwith "Expected one ECMWF series."
}

[<Fact>]
let ``ECMWF provider rejects timestamps outside all candidate runs without a request`` () = task {
    let mutable calls = 0
    use handler = new Handler(fun _ ->
        calls <- calls + 1
        Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)))
    let! result = (provider handler).GetSurface([sample (run.AddHours(-100.0))], CancellationToken.None)
    match result with
    | Error(MissingCoverage _) -> Assert.Equal(0, calls)
    | other -> failwithf "Expected explicit missing coverage, got %A" other
}

[<Fact>]
let ``ECMWF provider stops reading a chunked response at the configured limit`` () = task {
    let settings = options ()
    let streams = ResizeArray<NonSeekableStream>()
    use handler = new Handler(fun _ ->
        let stream = new NonSeekableStream(Array.zeroCreate<byte> (settings.MaxProviderResponseBytes * 2))
        streams.Add stream
        Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK, Content = new StreamContent(stream))))
    use client = new HttpClient(handler)
    let weather =
        new EcmwfOpenDataWeatherProvider(client, Options.Create(settings), UpstreamGate(4), fun () -> now)
        :> IWeatherProvider
    let! result = weather.GetSurface([sample (run.AddHours 1.5)], CancellationToken.None)
    match result with
    | Error(ProviderUnavailable _) -> ()
    | other -> failwithf "Expected an oversized response error, got %A" other
    Assert.NotEmpty streams
    Assert.All(streams, fun stream -> Assert.Equal(settings.MaxProviderResponseBytes + 1, stream.TotalRead))
}

[<Fact>]
let ``ECMWF provider falls back to an older published cycle`` () = task {
    let requests = ResizeArray<string>()
    use handler = new Handler(fun request -> task {
        let path = request.RequestUri.AbsolutePath
        requests.Add(path)
        if path.Contains("/20261030/00z/") then
            return new HttpResponseMessage(HttpStatusCode.NotFound)
        elif path.EndsWith(".index", StringComparison.Ordinal) then
            let line = $"{{\"param\":\"2t\",\"levtype\":\"sfc\",\"_offset\":0,\"_length\":{grib.Length}}}"
            return new HttpResponseMessage(HttpStatusCode.OK, Content = new StringContent(line))
        else return new HttpResponseMessage(HttpStatusCode.PartialContent, Content = new ByteArrayContent(grib))
    })
    let! result = (provider handler).GetSurface([sample (run.AddHours 1.5)], CancellationToken.None)
    match result with
    | Ok [series] -> Assert.Equal(Some(run.AddHours(-12.0)), series.Metadata.ModelRunUtc)
    | other -> failwithf "Expected the older published run, got %A" other
    Assert.Contains(requests, fun path -> path.Contains("/20261029/12z/"))
}

[<Fact>]
let ``transient primary failure switches the rest of the provider session to ECMWF`` () = task {
    use handler = new Handler(fun request -> task {
        if request.RequestUri.AbsolutePath.EndsWith(".index", StringComparison.Ordinal) then
            let line = $"{{\"param\":\"2t\",\"levtype\":\"sfc\",\"_offset\":0,\"_length\":{grib.Length}}}"
            return new HttpResponseMessage(HttpStatusCode.OK, Content = new StringContent(line))
        else return new HttpResponseMessage(HttpStatusCode.PartialContent, Content = new ByteArrayContent(grib))
    })
    let fallback = provider handler
    let router = EcmwfFallbackWeatherProvider(FailingProvider(ProviderUnavailable "primary rate limited") :> IWeatherProvider, fallback)
    let selection = router :> IWeatherProviderSelection
    let selectedProvider = router :> IWeatherProvider
    let routeSample = sample (run.AddHours 1.5)
    let! surface = selectedProvider.GetSurface([routeSample], CancellationToken.None)
    match surface with
    | Ok [series] -> Assert.Equal("ECMWF Open Data", series.Metadata.Provider)
    | other -> failwithf "Expected ECMWF failover data, got %A" other
    Assert.True(selection.IsUsingEcmwfFallback)
    let independentRouter = EcmwfFallbackWeatherProvider(FailingProvider(ProviderUnavailable "not called") :> IWeatherProvider, fallback)
    Assert.False((independentRouter :> IWeatherProviderSelection).IsUsingEcmwfFallback)
    let! window = selectedProvider.GetSurfaceWindow([sample run], run, run.AddHours 3.0, CancellationToken.None)
    Assert.True(Result.isOk window)
}

[<Fact>]
let ``ECMWF provider window returns its three-hourly forecast samples`` () = task {
    use handler = new Handler(fun request -> task {
        if request.RequestUri.AbsolutePath.EndsWith(".index", StringComparison.Ordinal) then
            let line = $"{{\"param\":\"2t\",\"levtype\":\"sfc\",\"_offset\":0,\"_length\":{grib.Length}}}"
            return new HttpResponseMessage(HttpStatusCode.OK, Content = new StringContent(line))
        else return new HttpResponseMessage(HttpStatusCode.PartialContent, Content = new ByteArrayContent(grib))
    })
    let weather = provider handler
    let! result = weather.GetSurfaceWindow([sample run], run, run.AddHours 3.0, CancellationToken.None)
    match result with
    | Ok [forecast] ->
        Assert.Equal(2, forecast.Hours.Length)
        Assert.Equal(run, forecast.Hours.Head.TimeUtc)
        Assert.Equal(run.AddHours 3.0, forecast.Hours[1].TimeUtc)
    | other -> failwithf "Expected a two-step ECMWF window, got %A" other
}

[<Fact>]
let ``ECMWF provider reuses cached GRIB fields across route and endpoint requests`` () = task {
    let dataRequests = ResizeArray<string>()
    use handler = new Handler(fun request -> task {
        if request.RequestUri.AbsolutePath.EndsWith(".index", StringComparison.Ordinal) then
            let line = $"{{\"param\":\"2t\",\"levtype\":\"sfc\",\"_offset\":0,\"_length\":{grib.Length}}}"
            return new HttpResponseMessage(HttpStatusCode.OK, Content = new StringContent(line))
        else
            dataRequests.Add request.RequestUri.AbsolutePath
            return new HttpResponseMessage(HttpStatusCode.PartialContent, Content = new ByteArrayContent(grib))
    })
    let weather = provider handler
    let! route = weather.GetSurface([sample (run.AddHours 1.5)], CancellationToken.None)
    Assert.True(Result.isOk route)
    let requestsAfterRoute = dataRequests.Count
    let! endpoints = weather.GetSurfaceWindow([sample run], run, run.AddHours 3.0, CancellationToken.None)
    Assert.True(Result.isOk endpoints)
    Assert.Equal(requestsAfterRoute, dataRequests.Count)
}

[<Fact>]
let ``unknown weather service and invalid ECMWF URL are rejected`` () =
    let settings = options ()
    settings.WeatherService <- "unknown"
    settings.EcmwfOpenDataBaseUrl <- "http://example.test/data"
    let failures = Configuration.validate settings
    Assert.Contains("WeatherApi:WeatherService must be OpenMeteo or EcmwfOpenData.", failures)
    Assert.Contains("WeatherApi:EcmwfOpenDataBaseUrl must be an absolute HTTPS root URL without query, fragment, or embedded user credentials.", failures)
