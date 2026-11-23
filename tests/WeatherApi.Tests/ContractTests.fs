module WeatherApi.ContractTests

open System
open System.Text.Json
open Xunit
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Options
open WeatherApi
open WeatherApi.Domain
open WeatherApi.Contracts

let private validJson = """{"path":{"type":"LineString","coordinates":[[11,47],[12,48]]},"departureTime":"2026-10-21T08:00:00+02:00","averageSpeedKmh":5,"includeVerticalProfile":true}"""

[<Fact>]
let ``valid request preserves coordinates and converts departure to UTC`` () =
    match parseRequest 10000 validJson with
    | Ok request ->
        Assert.Equal(11.0, request.Positions.Head.Longitude)
        Assert.Equal(47.0, request.Positions.Head.Latitude)
        Assert.Equal(DateTimeOffset(2026, 10, 21, 6, 0, 0, TimeSpan.Zero), request.DepartureUtc)
        Assert.Equal(5.0<km/h>, request.AverageSpeed)
        Assert.True(request.IncludeVerticalProfile)
    | Error error -> failwithf "Unexpected error: %A" error

[<Fact>]
let ``request accepts the maximum average speed`` () =
    let json = validJson.Replace("\"averageSpeedKmh\":5", "\"averageSpeedKmh\":1000")

    match parseRequest 10000 json with
    | Ok request -> Assert.Equal(1000.0<km/h>, request.AverageSpeed)
    | Error error -> failwithf "Unexpected error: %A" error

[<Theory>]
[<InlineData("LineString", "Point", "path.type")>]
[<InlineData("[[11,47],[12,48]]", "[[11],[12,48]]", "path.coordinates[0]")>]
[<InlineData("[[11,47],[12,48]]", "[[181,47],[12,48]]", "path.coordinates[0]")>]
[<InlineData("[[11,47],[12,48]]", "[[11,91],[12,48]]", "path.coordinates[0]")>]
[<InlineData("[[11,47],[12,48]]", "[[11,47],[11,47]]", "path.coordinates")>]
[<InlineData("[[11,47],[12,48]]", "[[180,47],[-180,47]]", "path.coordinates")>]
[<InlineData("[[11,47],[12,48]]", "[[11,90],[12,90]]", "path.coordinates")>]
[<InlineData("[[11,47],[12,48]]", "null", "path.coordinates")>]
[<InlineData("[[11,47],[12,48]]", "[null,[12,48]]", "path.coordinates[0]")>]
[<InlineData("2026-10-21T08:00:00+02:00", "2026-10-21T08:00:00", "departureTime")>]
[<InlineData("2026-10-21T08:00:00+02:00", "2026-02-30T08:00:00Z", "departureTime")>]
[<InlineData("\"averageSpeedKmh\":5", "\"averageSpeedKmh\":0", "averageSpeedKmh")>]
[<InlineData("\"averageSpeedKmh\":5", "\"averageSpeedKmh\":-5", "averageSpeedKmh")>]
[<InlineData("\"averageSpeedKmh\":5", "\"averageSpeedKmh\":1000.1", "averageSpeedKmh")>]
[<InlineData("\"averageSpeedKmh\":5", "\"averageSpeedKmh\":null", "averageSpeedKmh")>]
let ``invalid request reports the affected field`` (original: string) (replacement: string) (field: string) =
    match parseRequest 10000 (validJson.Replace(original, replacement)) with
    | Error(Validation issues) -> Assert.Contains(issues, fun issue -> issue.Field = field)
    | result -> failwithf "Expected validation error: %A" result

[<Theory>]
[<InlineData("{")>]
[<InlineData("[]")>]
[<InlineData("{\"path\":42}")>]
let ``malformed contract produces typed JSON error`` json =
    match parseRequest 10000 json with
    | Error(MalformedJson _) -> ()
    | result -> failwithf "Expected malformed JSON: %A" result

[<Theory>]
[<InlineData("null")>]
[<InlineData("{}")>]
let ``missing required values produce validation errors`` json =
    match parseRequest 10000 json with
    | Error(Validation _) -> ()
    | result -> failwithf "Expected validation error: %A" result

[<Fact>]
let ``vertex limit is enforced before conversion`` () =
    match parseRequest 1 validJson with
    | Error(Validation issues) -> Assert.Contains(issues, fun issue -> issue.Field = "path.coordinates")
    | result -> failwithf "Expected vertex limit error: %A" result

[<Theory>]
[<InlineData(Double.NaN)>]
[<InlineData(Double.PositiveInfinity)>]
let ``direct DTO validation rejects nonfinite numbers`` value =
    let dto = JsonSerializer.Deserialize<ForecastRequestDto>(validJson, jsonOptions)
    match validate 10000 { dto with AverageSpeedKmh = Nullable value } with
    | Error(Validation _) -> ()
    | result -> failwithf "Expected speed error: %A" result
    dto.Path.Coordinates[0][0] <- value
    match validate 10000 dto with
    | Error(Validation _) -> ()
    | result -> failwithf "Expected coordinate error: %A" result

[<Fact>]
let ``nullable response fields serialize as null with camelCase names`` () =
    let sample: SampleDto = {
        Latitude = 47.0; Longitude = 11.0; TerrainElevationM = Nullable()
        DistanceKm = 0.0; ArrivalUtc = DateTimeOffset(2026, 10, 21, 6, 0, 0, TimeSpan.Zero)
        Surface = JsonSerializer.Deserialize<SurfaceWeatherDto>("{}", jsonOptions)
        VerticalProfile = null; QualityFlags = [| "missingElevation" |]
    }
    let json = JsonSerializer.Serialize(sample, jsonOptions)
    use document = JsonDocument.Parse json
    Assert.Equal(JsonValueKind.Null, document.RootElement.GetProperty("terrainElevationM").ValueKind)
    Assert.Equal(JsonValueKind.Null, document.RootElement.GetProperty("verticalProfile").ValueKind)
    Assert.Equal(JsonValueKind.Null, document.RootElement.GetProperty("surface").GetProperty("temperatureC").ValueKind)
    Assert.Equal(JsonValueKind.Null, document.RootElement.GetProperty("surface").GetProperty("snowfallWaterEquivalentMm").ValueKind)
    Assert.Equal(JsonValueKind.Null, document.RootElement.GetProperty("surface").GetProperty("weatherCode").ValueKind)
    Assert.Equal("2026-10-21T06:00:00+00:00", document.RootElement.GetProperty("arrivalUtc").GetString())
    let restored = JsonSerializer.Deserialize<SampleDto>(json, jsonOptions)
    Assert.False(restored.TerrainElevationM.HasValue)

[<Fact>]
let ``configuration defaults are valid and invalid limits are rejected`` () =
    let options = WeatherApiOptions()
    Assert.True(Configuration.isValid options)
    Assert.Equal(256, options.NoaaGfsCacheEntries)
    options.NoaaGfsCacheEntries <- 0
    Assert.False(Configuration.isValid options)
    options.NoaaGfsCacheEntries <- 256
    options.MaxSamples <- 1
    Assert.False(Configuration.isValid options)
    options.MaxSamples <- 200
    options.MaxStoredResults <- 0
    Assert.False(Configuration.isValid options)
    options.MaxStoredResults <- 1000
    options.ForecastBaseUrl <- "http://example.com"
    Assert.False(Configuration.isValid options)

[<Fact>]
let ``host binds configured limits`` () =
    task {
        let app = WeatherApi.Program.createApp [| "--WeatherApi:MaxVertices"; "42" |]
        use lifetime = app :> IAsyncDisposable
        let options = app.Services.GetRequiredService<IOptions<WeatherApiOptions>>().Value
        Assert.Equal(42, options.MaxVertices)
    }

[<Fact>]
let ``host selects ECMWF Open Data when configured`` () = task {
    let app = WeatherApi.Program.createApp [| "--WeatherApi:WeatherService"; "EcmwfOpenData" |]
    use lifetime = app :> IAsyncDisposable
    let selected = app.Services.GetRequiredService<Weather.IWeatherProvider>()
    Assert.IsType<Weather.VerticalFallbackWeatherProvider>(selected) |> ignore
    return ()
}

[<Fact>]
let ``Open-Meteo with request-scoped ECMWF failover is the default`` () = task {
    let app = WeatherApi.Program.createApp [||]
    use lifetime = app :> IAsyncDisposable
    let selected = app.Services.GetRequiredService<Weather.IWeatherProvider>()
    Assert.IsType<Weather.VerticalFallbackWeatherProvider>(selected) |> ignore
    Assert.True(app.Services.GetRequiredService<IOptions<WeatherApiOptions>>().Value.EcmwfFallbackEnabled)
    Assert.True(app.Services.GetRequiredService<IOptions<WeatherApiOptions>>().Value.NoaaGfsEnabled)
    Assert.True(app.Services.GetRequiredService<IOptions<WeatherApiOptions>>().Value.DwdIconFallbackEnabled)
    Assert.True(app.Services.GetRequiredService<IOptions<WeatherApiOptions>>().Value.EcmwfVerticalFallbackEnabled)
    return ()
}

[<Fact>]
let ``DWD ICON atmospheric fallback can be disabled`` () = task {
    let app = WeatherApi.Program.createApp [| "--WeatherApi:DwdIconFallbackEnabled"; "false" |]
    use lifetime = app :> IAsyncDisposable
    let options = app.Services.GetRequiredService<IOptions<WeatherApiOptions>>().Value
    Assert.False(options.DwdIconFallbackEnabled)
    Assert.IsType<Weather.VerticalFallbackWeatherProvider>(app.Services.GetRequiredService<Weather.IWeatherProvider>()) |> ignore
    return ()
}

[<Fact>]
let ``direct ECMWF atmospheric fallback can be disabled`` () = task {
    let app = WeatherApi.Program.createApp [| "--WeatherApi:EcmwfVerticalFallbackEnabled"; "false" |]
    use lifetime = app :> IAsyncDisposable
    let options = app.Services.GetRequiredService<IOptions<WeatherApiOptions>>().Value
    Assert.False(options.EcmwfVerticalFallbackEnabled)
    Assert.IsType<Weather.VerticalFallbackWeatherProvider>(app.Services.GetRequiredService<Weather.IWeatherProvider>()) |> ignore
    return ()
}

[<Fact>]
let ``ECMWF failover can be disabled in configuration`` () = task {
    let app = WeatherApi.Program.createApp [| "--WeatherApi:EcmwfFallbackEnabled"; "false" |]
    use lifetime = app :> IAsyncDisposable
    let selected = app.Services.GetRequiredService<Weather.IWeatherProvider>()
    Assert.IsType<Weather.VerticalFallbackWeatherProvider>(selected) |> ignore
    return ()
}

[<Fact>]
let ``host rejects invalid configuration on startup`` () =
    task {
        let app = WeatherApi.Program.createApp [| "--WeatherApi:MaxVertices"; "1"; "--WeatherApi:MaxConcurrency"; "0"; "--urls"; "http://127.0.0.1:0" |]
        use lifetime = app :> IAsyncDisposable
        let! error = Assert.ThrowsAsync<OptionsValidationException>(Func<System.Threading.Tasks.Task>(fun () -> app.StartAsync()))
        Assert.Contains("WeatherApi:MaxVertices must be at least 2.", error.Failures)
        Assert.Contains("WeatherApi:MaxConcurrency must be positive.", error.Failures)
        return ()
    }

[<Fact>]
let ``request validation accumulates independent field errors`` () =
    let json = validJson.Replace("LineString", "Point").Replace("\"averageSpeedKmh\":5", "\"averageSpeedKmh\":0").Replace("2026-10-21T08:00:00+02:00", "invalid")
    match parseRequest 10000 json with
    | Error(Validation issues) ->
        Assert.Equal<string list>(["path.type"; "averageSpeedKmh"; "departureTime"], issues |> List.map _.Field)
    | result -> failwithf "Expected accumulated errors: %A" result

[<Fact>]
let ``configuration errors do not expose configured credentials`` () =
    let options = WeatherApiOptions()
    options.ForecastBaseUrl <- "https://user:secret@example.com/forecast"
    let failures = Configuration.validate options
    Assert.Equal<string list>(["WeatherApi:ForecastBaseUrl must be an absolute HTTPS URL without user credentials."], failures)

[<Theory>]
[<InlineData(8, false)>]
[<InlineData(9, true)>]
[<InlineData(14, true)>]
[<InlineData(15, false)>]
let ``forecast horizon accepts only supported nine to fourteen day values`` days expectedValid =
    let options = WeatherApiOptions()
    options.ForecastHorizonDays <- days
    Assert.Equal(expectedValid, Configuration.isValid options)
