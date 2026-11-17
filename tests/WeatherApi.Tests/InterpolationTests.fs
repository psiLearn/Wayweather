module WeatherApi.InterpolationTests

open System
open System.IO
open System.Net
open System.Net.Http
open System.Text.Json.Nodes
open System.Threading
open System.Threading.Tasks
open Microsoft.Extensions.Options
open Xunit
open WeatherApi
open WeatherApi.Domain
open WeatherApi.Weather

type private Handler(send: HttpRequestMessage -> CancellationToken -> Task<HttpResponseMessage>) =
    inherit HttpMessageHandler()
    override _.SendAsync(request, token) = send request token

let private fixture () = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "surface.json"))
let private response body = new HttpResponseMessage(HttpStatusCode.OK, Content = new StringContent(body))
let private arrival hour minute = DateTimeOffset(2026, 10, 20, hour, minute, 0, TimeSpan.Zero)
let private sample time = {
    Position = { Latitude = 52.52; Longitude = 13.405 }
    Distance = 0.0<km>; ArrivalUtc = time; TerrainElevation = None
}
let private mutate change =
    let root = JsonNode.Parse(fixture()).AsArray()
    change root.[0]
    let locations = JsonArray()
    locations.Add(root.[0].DeepClone())
    locations.ToJsonString()
let private interpolate (body: string) (time: DateTimeOffset) = task {
    let root = JsonNode.Parse(body).AsArray()
    let singleLocation = JsonArray()
    match root.Count with
    | 0 -> ()
    | _ -> singleLocation.Add(root.[0].DeepClone())
    use handler = new Handler(fun _ _ -> Task.FromResult(response (singleLocation.ToJsonString())))
    use client = new HttpClient(handler)
    let provider = OpenMeteoWeatherProvider(client, Options.Create(WeatherApiOptions())) :> IWeatherProvider
    let! result = provider.GetSurface([sample time], CancellationToken.None)
    match result with
    | Error error -> return Error error
    | Ok(series :: []) -> return Interpolation.atArrival series
    | Ok _ -> return failwith "Expected one weather series"
}

[<Fact>]
let ``scalar weather matches exact timestamps and interpolates midpoints`` () = task {
    let! exactResult = interpolate (fixture()) (arrival 21 0)
    let! midpointResult = interpolate (fixture()) (arrival 21 30)
    match exactResult, midpointResult with
    | Ok exact, Ok midpoint ->
        Assert.Equal(Some 9.3, exact.Weather.TemperatureC)
        Assert.InRange(midpoint.Weather.TemperatureC.Value, 9.349, 9.351)
        Assert.Equal(Some 6.5, midpoint.Weather.ApparentTemperatureC)
        Assert.Contains(MissingWeather, midpoint.QualityFlags)
    | _ -> failwithf "Expected both interpolated values, got %A and %A" exactResult midpointResult
}

[<Fact>]
let ``wind interpolates as vectors across north`` () = task {
    let body = mutate (fun node ->
        node.["hourly"].["wind_speed_10m"] <- JsonNode.Parse("[10,10,10]")
        node.["hourly"].["wind_direction_10m"] <- JsonNode.Parse("[359,1,1]"))
    let! result = interpolate body (arrival 21 30)
    match result with
    | Ok forecast ->
        Assert.InRange(float (forecast.Weather.WindSpeed.Value), 9.99, 10.01)
        let direction = forecast.Weather.WindDirectionDegrees.Value
        Assert.True(min direction (360.0 - direction) < 0.1)
    | Error error -> failwithf "Unexpected error: %A" error
}

[<Fact>]
let ``missing optional interpolation brackets produce a flagged gap`` () = task {
    let body = mutate (fun node ->
        node.["hourly"].["apparent_temperature"].[0] <- null
        node.["hourly"].["apparent_temperature"].[1] <- null)
    let! result = interpolate body (arrival 21 30)
    match result with
    | Ok forecast ->
        Assert.True(forecast.Weather.TemperatureC.IsSome)
        Assert.True(forecast.Weather.ApparentTemperatureC.IsNone)
        Assert.Contains(MissingWeather, forecast.QualityFlags)
    | Error error -> failwithf "Unexpected error: %A" error
}

[<Fact>]
let ``precipitation retains the hour interval containing arrival`` () = task {
    let body = mutate (fun node ->
        node.["hourly"]["precipitation"] <- JsonNode.Parse("[1,2,3]"))
    let! result = interpolate body (arrival 21 30)
    match result with
    | Ok forecast ->
        Assert.Equal(Some 2.0, forecast.Weather.PrecipitationMm)
        Assert.Equal(Some(arrival 21 0), forecast.Weather.PrecipitationIntervalStartUtc)
        Assert.Equal(Some(arrival 22 0), forecast.Weather.PrecipitationIntervalEndUtc)
    | Error error -> failwithf "Unexpected error: %A" error
}

[<Fact>]
let ``snowfall water equivalent follows its precipitation interval to route arrival`` () = task {
    let body = mutate (fun node ->
        node["hourly_units"]["snowfall"] <- JsonValue.Create("cm")
        node["hourly"]["snowfall"] <- JsonNode.Parse("[7,14,21]"))
    let! result = interpolate body (arrival 21 30)
    match result with
    | Ok forecast ->
        Assert.Equal(Some 20.0, forecast.Weather.SnowfallWaterEquivalentMm)
        Assert.Equal(Some(arrival 21 0), forecast.Weather.PrecipitationIntervalStartUtc)
        Assert.Equal(Some(arrival 22 0), forecast.Weather.PrecipitationIntervalEndUtc)
    | Error error -> failwithf "Unexpected error: %A" error
}

[<Fact>]
let ``missing precipitation at an exact interval boundary does not select the next interval`` () = task {
    let body = mutate (fun node ->
        node.["hourly"].["precipitation"].[1] <- null
        node.["hourly"].["precipitation"].[2] <- JsonValue.Create(3.0))
    let! result = interpolate body (arrival 22 0)
    match result with
    | Ok forecast ->
        Assert.True(forecast.Weather.PrecipitationMm.IsNone)
        Assert.True(forecast.Weather.PrecipitationIntervalStartUtc.IsNone)
        Assert.True(forecast.Weather.PrecipitationIntervalEndUtc.IsNone)
        Assert.Contains(MissingWeather, forecast.QualityFlags)
    | Error error -> failwithf "Unexpected error: %A" error
}

[<Fact>]
let ``categorical weather code chooses earlier hour on a tie`` () = task {
    let body = mutate (fun node ->
        node.["hourly_units"]["weather_code"] <- JsonValue.Create("wmo code")
        node.["hourly"]["weather_code"] <- JsonNode.Parse("[1,2,3]"))
    let! result = interpolate body (arrival 21 30)
    match result with
    | Ok forecast -> Assert.Equal(Some 1, forecast.Weather.WeatherCode)
    | Error error -> failwithf "Unexpected error: %A" error
}
