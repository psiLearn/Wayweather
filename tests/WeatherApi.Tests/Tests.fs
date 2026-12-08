module Tests

open System
open System.Net
open System.Net.Http
open System.IO
open System.Threading
open System.Threading.Tasks
open System.Text.Json
open System.Text.Json.Nodes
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
    let mutable lastSamples = []
    member _.LastSamples = lastSamples
    interface Elevation.IElevationProvider with
        member _.Enrich(samples, _) = task {
            lastSamples <- samples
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

type private FixtureHandler(surfaceBody: string, verticalBody: string) =
    inherit HttpMessageHandler()
    override _.SendAsync(request, _) =
        let query = Uri.UnescapeDataString(request.RequestUri.Query)
        let body =
            if query.Contains("temperature_1000hPa", StringComparison.Ordinal) then
                let locations = JsonNode.Parse(verticalBody).AsArray()
                let requestedCount =
                    query.TrimStart('?').Split('&')
                    |> Array.tryPick (fun pair ->
                        let parts = pair.Split('=', 2)
                        if parts.Length = 2 && parts[0] = "latitude" then Some(parts[1].Split(',').Length) else None)
                    |> Option.defaultValue locations.Count
                while locations.Count > requestedCount do locations.RemoveAt(locations.Count - 1)
                locations.ToJsonString()
            else
                let parameter name =
                    query.TrimStart('?').Split('&')
                    |> Array.tryPick (fun pair ->
                        let parts = pair.Split('=', 2)
                        if parts.Length = 2 && parts[0] = name then Some parts[1] else None)
                match parameter "start_hour", parameter "end_hour" with
                | Some startValue, Some endValue ->
                    match DateTimeOffset.TryParseExact(startValue, "yyyy-MM-ddTHH:mm", Globalization.CultureInfo.InvariantCulture, Globalization.DateTimeStyles.AssumeUniversal),
                          DateTimeOffset.TryParseExact(endValue, "yyyy-MM-ddTHH:mm", Globalization.CultureInfo.InvariantCulture, Globalization.DateTimeStyles.AssumeUniversal) with
                    | (true, startUtc), (true, endUtc) ->
                        let times = JsonArray()
                        let mutable time = startUtc
                        while time <= endUtc do
                            times.Add(JsonValue.Create(time.ToString("yyyy-MM-ddTHH:mm", Globalization.CultureInfo.InvariantCulture)))
                            time <- time.AddHours 1.0
                        let locations = JsonNode.Parse(surfaceBody).AsArray()
                        let requestedCount = parameter "latitude" |> Option.map (fun value -> value.Split(',').Length) |> Option.defaultValue locations.Count
                        while locations.Count > requestedCount do locations.RemoveAt(locations.Count - 1)
                        for location in locations do
                            let hourly = location["hourly"].AsObject()
                            let entries = hourly |> Seq.map (fun entry -> entry.Key, entry.Value.DeepClone()) |> Seq.toArray
                            for key, original in entries do
                                let array = JsonArray()
                                if key = "time" then
                                    for timeNode in times do array.Add(timeNode.DeepClone())
                                else
                                    let value = if original.AsArray().Count > 0 then (original.AsArray()[0]).DeepClone() else null
                                    for _ in 1 .. times.Count do array.Add(if isNull value then null else value.DeepClone())
                                hourly[key] <- array
                        locations.ToJsonString()
                    | _ -> surfaceBody
                | _ -> surfaceBody
        Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK, Content = new StringContent(body)))

type private UnknownLengthContent(payload: byte array) =
    inherit HttpContent()
    override _.TryComputeLength(length: byref<int64>) =
        length <- 0L
        false
    override _.SerializeToStreamAsync(stream, _) = stream.WriteAsync(payload, 0, payload.Length)
    override _.SerializeToStreamAsync(stream, _, token) =
        task { do! stream.WriteAsync(payload.AsMemory(), token) }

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
            let surfaceBody = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "surface.json"))
            let verticalBody = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "pressure-levels.json"))
            let client = new HttpClient(new FixtureHandler(surfaceBody, verticalBody))
            Weather.OpenMeteoWeatherProvider(client, provider.GetRequiredService<IOptions<WeatherApiOptions>>()) :> Weather.IWeatherProvider) |> ignore)
    do! app.StartAsync()
    let client = new HttpClient(BaseAddress = Uri(app.Urls |> Seq.exactlyOne))
    return app, client
}

[<Fact>]
let development_cors_accepts_the_configured_client_origin () = task {
    let app =
        createApp [|
            "--environment"; "Development"
            "--urls"; "http://127.0.0.1:0"
            "--WeatherApi:AllowedOrigins:0=http://localhost:5173"
        |]
    use lifetime = app :> System.IAsyncDisposable
    do! app.StartAsync()
    use client = new HttpClient()
    use request = new HttpRequestMessage(HttpMethod.Options, (app.Urls |> Seq.exactlyOne) + "/api/v1/route-forecasts")
    request.Headers.Add("Origin", "http://localhost:5173")
    request.Headers.Add("Access-Control-Request-Method", "POST")
    use! response = client.SendAsync request
    Assert.Equal(HttpStatusCode.NoContent, response.StatusCode)
    Assert.Equal("http://localhost:5173", response.Headers.GetValues("Access-Control-Allow-Origin") |> Seq.exactlyOne)
}

let private property (name: string) (element: JsonElement) =
    let mutable value = Unchecked.defaultof<JsonElement>
    if element.ValueKind = JsonValueKind.Object && element.TryGetProperty(name, &value) then Some value else None

let private openApiSchema (document: JsonDocument) (name: string) : JsonElement =
    document.RootElement.GetProperty("components").GetProperty("schemas").GetProperty(name)

let private validateOpenApiSchema (document: JsonDocument) (schema: JsonElement) (value: JsonElement) =
    let rec validate (schema: JsonElement) (value: JsonElement) =
        match property "$ref" schema with
        | Some reference ->
            let schemaName = reference.GetString().Split('/') |> Array.last
            validate (openApiSchema document schemaName) value
        | None ->
            match property "oneOf" schema with
            | Some alternatives ->
                let matching = alternatives.EnumerateArray() |> Seq.tryFind (fun alternative -> schemaTypeMatches alternative value)
                Assert.True(matching.IsSome, "Value does not match any OpenAPI oneOf alternative.")
                matching |> Option.iter (fun alternative -> validate alternative value)
            | None ->
                match property "type" schema with
                | Some allowedTypes -> Assert.True(schemaTypeMatches schema value, $"Value kind {value.ValueKind} does not match the OpenAPI schema type {allowedTypes}.")
                | None -> ()
                match property "enum" schema with
                | Some allowedValues -> Assert.Contains(value.GetRawText(), allowedValues.EnumerateArray() |> Seq.map _.GetRawText())
                | None -> ()
                match property "required" schema, property "properties" schema with
                | Some required, Some properties when value.ValueKind = JsonValueKind.Object ->
                    for name in required.EnumerateArray() do
                        Assert.True((property (name.GetString()) value).IsSome, $"Required OpenAPI property '{name.GetString()}' is missing.")
                    for definition in properties.EnumerateObject() do
                        property definition.Name value |> Option.iter (validate definition.Value)
                | _ -> ()
                if value.ValueKind = JsonValueKind.Array then
                    match property "prefixItems" schema, property "items" schema with
                    | Some prefixItems, _ ->
                        let items = value.EnumerateArray() |> Seq.toArray
                        prefixItems.EnumerateArray()
                        |> Seq.iteri (fun index itemSchema -> if index < items.Length then validate itemSchema items[index])
                    | None, Some itemSchema -> value.EnumerateArray() |> Seq.iter (validate itemSchema)
                    | _ -> ()
    and schemaTypeMatches (schema: JsonElement) (value: JsonElement) =
        let expected =
            match property "type" schema with
            | Some value when value.ValueKind = JsonValueKind.String -> [value.GetString()]
            | Some value when value.ValueKind = JsonValueKind.Array -> value.EnumerateArray() |> Seq.map _.GetString() |> Seq.toList
            | _ -> []
        let actual =
            match value.ValueKind with
            | JsonValueKind.Object -> "object"
            | JsonValueKind.Array -> "array"
            | JsonValueKind.String -> "string"
            | JsonValueKind.Number when value.TryGetInt64() |> fst -> "integer"
            | JsonValueKind.Number -> "number"
            | JsonValueKind.True | JsonValueKind.False -> "boolean"
            | JsonValueKind.Null -> "null"
            | _ -> "undefined"
        expected.IsEmpty || expected |> List.contains actual || (actual = "integer" && expected |> List.contains "number")
    validate schema value

let private openApiResponse (document: JsonDocument) (path: string) (methodName: string) (statusCode: string) : JsonElement =
    document.RootElement.GetProperty("paths").GetProperty(path).GetProperty(methodName).GetProperty("responses").GetProperty(statusCode)

let private assertResponseDocumented (document: JsonDocument) (path: string) (methodName: string) (statusCode: string) (contentType: string) =
    let response = openApiResponse document path methodName statusCode
    let response =
        match property "$ref" response with
        | Some reference ->
            let responseName = reference.GetString().Split('/') |> Array.last
            document.RootElement.GetProperty("components").GetProperty("responses").GetProperty(responseName)
        | None -> response
    Assert.True((property "content" response |> Option.exists (fun content -> property contentType content |> Option.isSome)), $"{methodName.ToUpperInvariant()} {path} does not declare {statusCode} {contentType}.")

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
let ``OpenAPI examples and response schemas match the Giraffe endpoints`` () = task {
    let openApiPath = Path.Combine(AppContext.BaseDirectory, "docs", "openapi.json")
    use contract = JsonDocument.Parse(File.ReadAllText openApiPath)
    Assert.Equal("3.1.0", contract.RootElement.GetProperty("openapi").GetString())

    let routes = contract.RootElement.GetProperty("paths")
    let locationMeteogram = routes.GetProperty("/api/v1/meteogram.svg").GetProperty("get")
    let startTimeParameter =
        locationMeteogram.GetProperty("parameters").EnumerateArray()
        |> Seq.tryFind (fun parameter -> parameter.GetProperty("name").GetString() = "startTime")
    let startTimeSchema =
        match startTimeParameter with
        | Some parameter -> parameter.GetProperty("schema")
        | None ->
            Assert.Fail("The location meteogram contract must document startTime.")
            Unchecked.defaultof<JsonElement>
    let mutable timestampPattern = Unchecked.defaultof<JsonElement>
    Assert.True(startTimeSchema.TryGetProperty("pattern", &timestampPattern))
    let postRoute = routes.GetProperty("/api/v1/route-forecasts").GetProperty("post")
    let requestContent = postRoute.GetProperty("requestBody").GetProperty("content").GetProperty("application/json")
    let example = requestContent.GetProperty("examples").GetProperty("withVerticalProfile").GetProperty("value")
    validateOpenApiSchema contract (openApiSchema contract "ForecastRequest") example

    for status in ["400"; "413"; "422"; "429"; "502"; "504"] do
        assertResponseDocumented contract "/api/v1/route-forecasts" "post" status "application/problem+json"
    assertResponseDocumented contract "/health" "get" "200" "application/json"
    assertResponseDocumented contract "/api/v1/route-forecasts/{id}" "get" "200" "application/json"
    assertResponseDocumented contract "/api/v1/route-forecasts/{id}" "get" "404" "application/problem+json"
    assertResponseDocumented contract "/api/v1/route-forecasts/{id}/meteogram.svg" "get" "200" "image/svg+xml"
    assertResponseDocumented contract "/api/v1/route-forecasts/{id}/meteogram.svg" "get" "404" "application/problem+json"
    let locationMeteogramPath = "/api/v1/meteogram.svg"
    assertResponseDocumented contract locationMeteogramPath "get" "200" "image/svg+xml"
    assertResponseDocumented contract locationMeteogramPath "get" "422" "application/problem+json"
    assertResponseDocumented contract locationMeteogramPath "get" "429" "application/problem+json"
    for endpoint in ["start"; "destination"] do
        let path = $"/api/v1/route-forecasts/{{id}}/{endpoint}-meteogram.svg"
        assertResponseDocumented contract path "get" "200" "image/svg+xml"
        assertResponseDocumented contract path "get" "404" "application/problem+json"

    let clock = MutableClock(DateTimeOffset(2026, 10, 20, 21, 0, 0, TimeSpan.Zero))
    let! app, client = startForecastHost clock (TestElevationProvider(None) :> Elevation.IElevationProvider)
    use lifetime = app :> System.IAsyncDisposable
    use client = client
    use! health = client.GetAsync("/health")
    Assert.Equal(HttpStatusCode.OK, health.StatusCode)
    assertResponseDocumented contract "/health" "get" "200" health.Content.Headers.ContentType.MediaType
    use content = new StringContent(example.GetRawText(), System.Text.Encoding.UTF8, "application/json")
    use! created = client.PostAsync("/api/v1/route-forecasts", content)
    Assert.Equal(HttpStatusCode.Created, created.StatusCode)
    Assert.Equal("application/json", created.Content.Headers.ContentType.MediaType)
    assertResponseDocumented contract "/api/v1/route-forecasts" "post" "201" created.Content.Headers.ContentType.MediaType
    let! responseBody = created.Content.ReadAsStringAsync()
    use response = JsonDocument.Parse responseBody
    validateOpenApiSchema contract (openApiSchema contract "ForecastResponse") response.RootElement

    use! retrieved = client.GetAsync created.Headers.Location
    Assert.Equal(HttpStatusCode.OK, retrieved.StatusCode)
    assertResponseDocumented contract "/api/v1/route-forecasts/{id}" "get" "200" retrieved.Content.Headers.ContentType.MediaType
    let chartUrl = response.RootElement.GetProperty("meteogramUrl").GetString()
    use! chart = client.GetAsync chartUrl
    Assert.Equal("image/svg+xml", chart.Content.Headers.ContentType.MediaType)
    assertResponseDocumented contract "/api/v1/route-forecasts/{id}/meteogram.svg" "get" "200" chart.Content.Headers.ContentType.MediaType
    for endpoint in ["start"; "destination"] do
        let path = response.RootElement.GetProperty(endpoint + "MeteogramUrl").GetString()
        use! pointChart = client.GetAsync(path)
        Assert.Equal(HttpStatusCode.OK, pointChart.StatusCode)
        Assert.Equal("image/svg+xml", pointChart.Content.Headers.ContentType.MediaType)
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
    Assert.Equal($"/api/v1/route-forecasts/{id}/start-meteogram.svg", document.RootElement.GetProperty("startMeteogramUrl").GetString())
    Assert.Equal($"/api/v1/route-forecasts/{id}/destination-meteogram.svg", document.RootElement.GetProperty("destinationMeteogramUrl").GetString())
    let createdSample = document.RootElement.GetProperty("samples").[0]
    let verticalProfile = createdSample.GetProperty("verticalProfile")
    let verticalReference = document.RootElement.GetProperty("metadata").GetProperty("verticalProfileHeightReference")
    Assert.Equal(JsonValueKind.Null, verticalProfile.ValueKind)
    Assert.Equal(JsonValueKind.Null, verticalReference.ValueKind)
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
    for endpoint in ["start"; "destination"] do
        use! pointChart = client.GetAsync($"/api/v1/route-forecasts/{id}/{endpoint}-meteogram.svg")
        Assert.Equal(HttpStatusCode.OK, pointChart.StatusCode)
        let! pointSvg = pointChart.Content.ReadAsStringAsync()
        let pointDocument = XDocument.Parse pointSvg
        Assert.Equal("svg", pointDocument.Root.Name.LocalName)
        if endpoint = "destination" then
            Assert.Contains(pointDocument.Descendants(XName.Get("line", "http://www.w3.org/2000/svg")), fun line ->
                line.Attribute(XName.Get "data-series") |> Option.ofObj |> Option.exists (fun value -> value.Value = "destination-arrival"))
}

[<Fact>]
let ``GET meteogram uses documented defaults and returns requested dimensions`` () = task {
    let now = DateTimeOffset(2026, 10, 20, 21, 0, 0, TimeSpan.Zero)
    let clock = MutableClock now
    let elevation = TestElevationProvider(None)
    let! app, client = startForecastHost clock (elevation :> Elevation.IElevationProvider)
    use lifetime = app :> System.IAsyncDisposable
    use client = client
    use! response = client.GetAsync("/api/v1/meteogram.svg")
    let! svg = response.Content.ReadAsStringAsync()
    Assert.True(response.StatusCode = HttpStatusCode.OK, svg)
    Assert.Equal("image/svg+xml", response.Content.Headers.ContentType.MediaType)
    let document = XDocument.Parse svg
    let root = document.Root
    Assert.Equal("900", root.Attribute(XName.Get "width").Value)
    Assert.Equal("300", root.Attribute(XName.Get "height").Value)
    Assert.Equal("xMidYMid meet", root.Attribute(XName.Get "preserveAspectRatio").Value)
    Assert.Contains("Forecast window: 2026-10-20 21:00", root.Value)
    Assert.Contains("Atmosphere", root.Value)
    Assert.True(
        root.Descendants()
        |> Seq.exists (fun node ->
            node.Attribute(XName.Get "data-series")
            |> Option.ofObj
            |> Option.exists (fun value -> value.Value = "temperatureContour")),
        "The available pressure-level fixture should render temperature contours.")
    let sample = Assert.Single elevation.LastSamples
    Assert.Equal(59.566, sample.Position.Latitude)
    Assert.Equal(10.876, sample.Position.Longitude)
    Assert.Equal(now, sample.ArrivalUtc)
}

[<Fact>]
let ``GET meteogram reports malformed and out-of-range parameters together`` () = task {
    let clock = MutableClock(DateTimeOffset(2026, 10, 20, 21, 0, 0, TimeSpan.Zero))
    let! app, client = startForecastHost clock (TestElevationProvider(None) :> Elevation.IElevationProvider)
    use lifetime = app :> System.IAsyncDisposable
    use client = client
    use! response = client.GetAsync("/api/v1/meteogram.svg?latitude=bad&longitude=200&width=nope&height=20&startTime=not-a-date")
    Assert.Equal(enum<HttpStatusCode> 422, response.StatusCode)
    let! body = response.Content.ReadAsStringAsync()
    use document = JsonDocument.Parse body
    let errors = document.RootElement.GetProperty("errors")
    for field in ["latitude"; "longitude"; "width"; "height"; "startTime"] do
        let mutable fieldError = Unchecked.defaultof<JsonElement>
        Assert.True(errors.TryGetProperty(field, &fieldError), $"Expected a validation error for {field}.")
}

[<Fact>]
let ``GET meteogram accepts explicit parameters and ISO timestamps with offsets`` () = task {
    let clock = MutableClock(DateTimeOffset(2026, 10, 20, 21, 0, 0, TimeSpan.Zero))
    let elevation = TestElevationProvider(None)
    let! app, client = startForecastHost clock (elevation :> Elevation.IElevationProvider)
    use lifetime = app :> System.IAsyncDisposable
    use client = client
    use! accepted = client.GetAsync("/api/v1/meteogram.svg?latitude=47.421&longitude=10.985&width=720&height=480&startTime=2026-10-20T23%3A45%3A00%2B02%3A00")
    let! body = accepted.Content.ReadAsStringAsync()
    Assert.True(accepted.StatusCode = HttpStatusCode.OK, body)
    let sample = Assert.Single elevation.LastSamples
    let document = XDocument.Parse body
    Assert.Equal("720", document.Root.Attribute(XName.Get "width").Value)
    Assert.Equal("480", document.Root.Attribute(XName.Get "height").Value)
    Assert.Equal(47.421, sample.Position.Latitude)
    Assert.Equal(10.985, sample.Position.Longitude)
    Assert.Equal(DateTimeOffset(2026, 10, 20, 21, 45, 0, TimeSpan.Zero), sample.ArrivalUtc)
    use! noOffset = client.GetAsync("/api/v1/meteogram.svg?startTime=2026-10-20T21%3A00")
    Assert.Equal(HttpStatusCode.OK, noOffset.StatusCode)
    let noOffsetSample = Assert.Single elevation.LastSamples
    Assert.Equal(DateTimeOffset(2026, 10, 20, 21, 0, 0, TimeSpan.Zero), noOffsetSample.ArrivalUtc)
    use! rejected = client.GetAsync("/api/v1/meteogram.svg?startTime=October%2022%2C%202026")
    Assert.Equal(enum<HttpStatusCode> 422, rejected.StatusCode)
    use! outsideHorizon = client.GetAsync("/api/v1/meteogram.svg?startTime=2026-10-22T21%3A00%3A00Z")
    Assert.Equal(enum<HttpStatusCode> 422, outsideHorizon.StatusCode)
}

[<Fact>]
let ``vertical profile request returns pressure cross section and matching SVG`` () = task {
    let clock = MutableClock(DateTimeOffset(2026, 10, 20, 21, 0, 0, TimeSpan.Zero))
    let! app, client = startForecastHost clock (TestElevationProvider(None) :> Elevation.IElevationProvider)
    use lifetime = app :> System.IAsyncDisposable
    use client = client
    let json = requestJson.Replace("\"averageSpeedKmh\":5", "\"averageSpeedKmh\":5,\"includeVerticalProfile\":true")
    use content = new StringContent(json, System.Text.Encoding.UTF8, "application/json")
    use! response = client.PostAsync("/api/v1/route-forecasts", content)
    Assert.Equal(HttpStatusCode.Created, response.StatusCode)
    let! body = response.Content.ReadAsStringAsync()
    use document = JsonDocument.Parse body
    let firstSample = document.RootElement.GetProperty("samples")[0]
    let profile = firstSample.GetProperty("verticalProfile")
    Assert.Equal(JsonValueKind.Array, profile.ValueKind)
    Assert.Equal(25, profile.GetArrayLength())
    Assert.True(profile[3].GetProperty("pressureHpa").GetDouble() > 0.0)
    Assert.Equal("spherical-earth-msl (approximate; terrain origin assumed coincident)",
        document.RootElement.GetProperty("metadata").GetProperty("verticalProfileHeightReference").GetString())
    Assert.Contains("approximateHeightReference", firstSample.GetProperty("qualityFlags").EnumerateArray() |> Seq.map _.GetString())
    let id = document.RootElement.GetProperty("id").GetString()
    use! chart = client.GetAsync($"/api/v1/route-forecasts/{id}/meteogram.svg")
    let! svg = chart.Content.ReadAsStringAsync()
    let chartDocument = XDocument.Parse svg
    Assert.Contains(chartDocument.Descendants(XName.Get("line", "http://www.w3.org/2000/svg")), fun contour ->
        match contour.Attribute(XName.Get "data-series") with
        | null -> false
        | attribute -> attribute.Value = "humidityContour")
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
let ``forecast POST rejects streamed bodies above configured limit`` () = task {
    let app = createApp [| "--urls"; "http://127.0.0.1:0" |]
    use lifetime = app :> System.IAsyncDisposable
    do! app.StartAsync()
    use client = new HttpClient(BaseAddress = Uri(app.Urls |> Seq.exactlyOne))
    use content = new UnknownLengthContent(Array.zeroCreate<byte> (1024 * 1024 + 1))
    use! response = client.PostAsync("/api/v1/route-forecasts", content)
    Assert.Equal(enum<HttpStatusCode> 413, response.StatusCode)
    Assert.Equal("application/problem+json", response.Content.Headers.ContentType.MediaType)
}

[<Fact>]
let ``forecast POST enforces configured per-client rate limit`` () = task {
    let app = createApp [| "--urls"; "http://127.0.0.1:0"; "--WeatherApi:MaxRequestsPerMinute"; "1" |]
    use lifetime = app :> System.IAsyncDisposable
    do! app.StartAsync()
    use client = new HttpClient(BaseAddress = Uri(app.Urls |> Seq.exactlyOne))
    use firstContent = new StringContent("{}", System.Text.Encoding.UTF8, "application/json")
    use! first = client.PostAsync("/api/v1/route-forecasts", firstContent)
    Assert.Equal(enum<HttpStatusCode> 422, first.StatusCode)
    use secondContent = new StringContent("{}", System.Text.Encoding.UTF8, "application/json")
    use! second = client.PostAsync("/api/v1/route-forecasts", secondContent)
    Assert.Equal(enum<HttpStatusCode> 429, second.StatusCode)
    Assert.Equal("application/problem+json", second.Content.Headers.ContentType.MediaType)
    use contract = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "docs", "openapi.json")))
    let! body = second.Content.ReadAsStringAsync()
    use problem = JsonDocument.Parse body
    validateOpenApiSchema contract (openApiSchema contract "ProblemDetails") problem.RootElement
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
