module WeatherApi.Tests.EcmwfOpenDataTests

open System
open System.IO
open System.Net
open System.Net.Http
open System.Text.Json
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

let private pressureGrib category parameter pressureHpa value =
    let bytes = Array.copy grib
    let mutable offset = 16
    let mutable productOffset = None
    let mutable representationOffset = None
    while offset + 5 <= bytes.Length - 4 do
        let length = int (System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(offset, 4)))
        if bytes[offset + 4] = 4uy then productOffset <- Some offset
        elif bytes[offset + 4] = 5uy then representationOffset <- Some offset
        offset <- offset + length
    match productOffset, representationOffset with
    | Some product, Some representation ->
        bytes[product + 9] <- byte category
        bytes[product + 10] <- byte parameter
        bytes[product + 22] <- 100uy
        bytes[product + 23] <- 0uy
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(product + 24, 4), uint32 (pressureHpa * 100))
        let reference = BitConverter.GetBytes(float32 value)
        if BitConverter.IsLittleEndian then Array.Reverse reference
        reference.CopyTo(bytes, representation + 11)
        bytes
    | _ -> failwith "Expected pressure-level sections in the GRIB fixture."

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
let ``ECMWF pressure index selects the requested parameter and pressure level`` () =
    let index = """{"param":"t","levtype":"pl","levelist":850,"_offset":0,"_length":40}
{"param":"t","levtype":"pl","levelist":"500","_offset":80,"_length":50}
{"param":"2t","levtype":"sfc","_offset":140,"_length":60}"""
    Assert.Equal(Ok(Some { Offset = 80L; Length = 50L }), parsePressureIndex "t" 500 index)
    Assert.Equal(Ok None, parsePressureIndex "t" 700 index)
    Assert.Equal(Ok None, parsePressureIndex "2t" 850 index)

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
let ``captured ECMWF pressure-level fields decode and sample real IFS data`` () =
    let fixtures = [
        "t", "K", 180.0, 330.0
        "r", "%", 0.0, 100.0
        "gh", "gpm", 0.0, 20000.0
        "u", "m s-1", -150.0, 150.0
        "v", "m s-1", -150.0, 150.0
    ]
    for parameter, units, minimum, maximum in fixtures do
        let path = Path.Combine(AppContext.BaseDirectory, "Fixtures", $"ecmwf-pressure-{parameter}-850-20261116-12z-step6.grib2")
        match Grib2.parseBytes (File.ReadAllBytes path) with
        | Error issue -> failwithf "Expected captured ECMWF pressure field %s to decode, received %A" parameter issue
        | Ok file ->
            let field = file.Messages |> List.collect _.Fields |> List.tryHead
            match field with
            | None -> failwithf "Captured ECMWF %s pressure field contained no decoded field." parameter
            | Some value ->
                Assert.Equal(100, value.LevelType)
                Assert.Equal(85000.0, value.Level)
                Assert.Equal(units, value.Units)
                let berlinValue = Grib2.sampleBilinear 52.52 13.405 value
                Assert.True(berlinValue |> Option.exists (fun item -> item >= minimum && item <= maximum),
                            $"Captured ECMWF {parameter} field had no plausible Berlin sample.")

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
let ``ECMWF provider keeps surface forecast when optional snowfall field cannot be fetched`` () = task {
    let snowfallOffset = int64 grib.Length + 100L
    let indexBody =
        [ $"{{\"param\":\"2t\",\"levtype\":\"sfc\",\"_offset\":0,\"_length\":{grib.Length}}}"
          $"{{\"param\":\"sf\",\"levtype\":\"sfc\",\"_offset\":{snowfallOffset},\"_length\":16}}" ]
        |> String.concat "\n"
    let mutable snowfallRequested = false
    use handler = new Handler(fun request -> task {
        if request.RequestUri.AbsolutePath.EndsWith(".index", StringComparison.Ordinal) then
            return new HttpResponseMessage(HttpStatusCode.OK, Content = new StringContent(indexBody))
        else
            let offset = request.Headers.Range.Ranges |> Seq.tryHead |> Option.bind (fun range -> if range.From.HasValue then Some range.From.Value else None)
            if offset = Some 0L then
                return new HttpResponseMessage(HttpStatusCode.PartialContent, Content = new ByteArrayContent(grib))
            else
                snowfallRequested <- true
                return new HttpResponseMessage(HttpStatusCode.NotFound)
    })
    let! result = (provider handler).GetSurface([sample (run.AddHours 1.5)], CancellationToken.None)

    match result with
    | Ok [series] ->
        Assert.True(snowfallRequested)
        Assert.True((series.Hours |> List.head).Weather.TemperatureC.IsSome)
        Assert.True((series.Hours |> List.head).Weather.SnowfallWaterEquivalentMm.IsNone)
    | Error issue -> failwithf "Expected surface weather without optional snowfall, got %A" issue
    | Ok _ -> failwith "Expected one ECMWF surface series."
}

[<Fact>]
let ``ECMWF provider maps snowfall water equivalent when the optional field is available`` () = task {
    let snowfall = pressureGrib 1 13 1 2.0
    let parsedSnowfall =
        match Grib2.parseBytes snowfall with
        | Ok file -> file.Messages |> List.collect _.Fields |> List.tryHead
        | Error _ -> None
    Assert.Equal(Some "kg/m^2", parsedSnowfall |> Option.map _.Units)
    let snowfallOffset = int64 grib.Length + 100L
    let indexBody =
        [ $"{{\"param\":\"2t\",\"levtype\":\"sfc\",\"_offset\":0,\"_length\":{grib.Length}}}"
          $"{{\"param\":\"sf\",\"levtype\":\"sfc\",\"_offset\":{snowfallOffset},\"_length\":{snowfall.Length}}}" ]
        |> String.concat "\n"
    let mutable snowfallRequested = false
    use handler = new Handler(fun request -> task {
        if request.RequestUri.AbsolutePath.EndsWith(".index", StringComparison.Ordinal) then
            return new HttpResponseMessage(HttpStatusCode.OK, Content = new StringContent(indexBody))
        else
            let offset = request.Headers.Range.Ranges |> Seq.tryHead |> Option.bind (fun range -> if range.From.HasValue then Some range.From.Value else None)
            if offset = Some snowfallOffset then snowfallRequested <- true
            let payload = if offset = Some 0L then grib else snowfall
            return new HttpResponseMessage(HttpStatusCode.PartialContent, Content = new ByteArrayContent(payload))
    })
    let! result = (provider handler).GetSurface([sample run], CancellationToken.None)

    match result with
    | Ok [series] ->
        Assert.True(snowfallRequested)
        Assert.Equal(Some 2.0, (series.Hours |> List.head).Weather.SnowfallWaterEquivalentMm)
    | Error issue -> failwithf "Expected ECMWF snowfall water-equivalent data, got %A" issue
    | Ok _ -> failwith "Expected one ECMWF surface series."
}

[<Fact>]
let ``ECMWF provider retrieves and samples direct pressure-level profiles`` () = task {
    let specs = [
        "t", 0, 0, "K", 280.0
        "r", 1, 1, "%", 60.0
        "gh", 3, 5, "gpm", 1500.0
        "u", 2, 2, "m s-1", 4.0
        "v", 2, 3, "m s-1", 3.0
    ]
    let fields =
        [ for level in [1000; 925; 850; 700; 500; 300] do
              for name, category, parameter, _, value in specs do
                  yield name, level, pressureGrib category parameter level value ]
        |> List.mapi (fun index (name, level, bytes) -> int64 (index * 10000), name, level, bytes)
    let indexBody =
        fields
        |> List.map (fun (offset, name, level, bytes) ->
            $"{{\"param\":\"{name}\",\"levtype\":\"pl\",\"levelist\":{level},\"_offset\":{offset},\"_length\":{bytes.Length}}}")
        |> String.concat "\n"
    use handler = new Handler(fun request -> task {
        if request.RequestUri.AbsolutePath.EndsWith(".index", StringComparison.Ordinal) then
            return new HttpResponseMessage(HttpStatusCode.OK, Content = new StringContent(indexBody))
        else
            let offset = request.Headers.Range.Ranges |> Seq.tryHead |> Option.bind (fun range -> if range.From.HasValue then Some range.From.Value else None)
            let payload = fields |> List.tryPick (fun (fieldOffset, _, _, bytes) -> if Some fieldOffset = offset then Some bytes else None)
            match payload with
            | Some bytes -> return new HttpResponseMessage(HttpStatusCode.PartialContent, Content = new ByteArrayContent(bytes))
            | None -> return new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable)
    })
    let weather = provider handler
    let! result = weather.GetVertical([sample (run.AddHours 1.5)], CancellationToken.None)
    match result with
    | Error issue -> failwithf "Expected direct ECMWF pressure-level data, got %A" issue
    | Ok [series] ->
        Assert.Equal<string list>(["ECMWF Open Data"; "IFS"; "CC-BY-4.0"], series.Attribution)
        let hour = series.Hours |> List.head
        let level = hour.Levels |> List.find (fun item -> item.PressureHpa = 850)
        Assert.Equal(Some(280.0 - 273.15), level.TemperatureC)
        Assert.Equal(Some 60.0, level.RelativeHumidityPercent)
        Assert.Equal(Some 1500.0, level.GeopotentialHeightM)
        Assert.Equal(Some 5.0<m/s>, level.WindSpeed)
        Assert.True(level.WindDirectionDegrees.IsSome)
    | Ok _ -> failwith "Expected one ECMWF vertical series."
}

[<Fact>]
let ``ECMWF provider assembles a profile from captured live IFS pressure fields`` () = task {
    let capturedFields = [
        "t", 41134065L, "ecmwf-pressure-t-850-20261116-12z-step6.grib2"
        "r", 83193882L, "ecmwf-pressure-r-850-20261116-12z-step6.grib2"
        "gh", 30837432L, "ecmwf-pressure-gh-850-20261116-12z-step6.grib2"
        "u", 93882112L, "ecmwf-pressure-u-850-20261116-12z-step6.grib2"
        "v", 92726553L, "ecmwf-pressure-v-850-20261116-12z-step6.grib2"
    ]
    let indexed = capturedFields |> List.map (fun (parameter, offset, file) ->
        let path = Path.Combine(AppContext.BaseDirectory, "Fixtures", file)
        let length = FileInfo(path).Length
        parameter, offset, path, length)
    let indexLines = indexed |> List.map (fun (parameter, offset, _, length) ->
        let record = {| param = parameter; levtype = "pl"; levelist = "850"; _offset = offset; _length = length |}
        JsonSerializer.Serialize record)
    let indexBody = String.concat "\n" indexLines
    let capturedRun = DateTimeOffset(2026, 11, 16, 12, 0, 0, TimeSpan.Zero)
    let configured = WeatherApiOptions(MaxRetryAttempts = 0, MaxProviderResponseBytes = 1024 * 1024)
    let handler = new Handler(fun request -> task {
        if request.RequestUri.AbsolutePath.EndsWith(".index", StringComparison.Ordinal) then
            return new HttpResponseMessage(HttpStatusCode.OK, Content = new StringContent(indexBody))
        else
            let offset = request.Headers.Range.Ranges |> Seq.tryHead |> Option.bind (fun range -> if range.From.HasValue then Some range.From.Value else None)
            match indexed |> List.tryFind (fun (_, fieldOffset, _, _) -> Some fieldOffset = offset) with
            | Some(_, _, path, _) ->
                return new HttpResponseMessage(HttpStatusCode.PartialContent, Content = new ByteArrayContent(File.ReadAllBytes path))
            | None -> return new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable)
    })
    use client = new HttpClient(handler)
    let adapter: IWeatherProvider =
        EcmwfOpenDataWeatherProvider(client, Options.Create(configured), UpstreamGate(4), fun () -> capturedRun.AddHours 14.0)
        :> IWeatherProvider
    let routeSample = sample (capturedRun.AddHours 6.0)
    let! result = adapter.GetVertical([routeSample], CancellationToken.None)
    match result with
    | Error issue -> failwithf "Expected the captured ECMWF pressure profile, got %A" issue
    | Ok [series] ->
        Assert.Equal(routeSample, series.Sample)
        Assert.Equal<string list>(["ECMWF Open Data"; "IFS"; "CC-BY-4.0"], series.Attribution)
        let level = (series.Hours |> List.head).Levels |> List.find (fun item -> item.PressureHpa = 850)
        Assert.True(level.TemperatureC.IsSome && level.RelativeHumidityPercent.IsSome && level.GeopotentialHeightM.IsSome)
        Assert.True(level.WindSpeed.IsSome && level.WindDirectionDegrees.IsSome)
    | Ok _ -> failwith "Expected one ECMWF vertical series."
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
