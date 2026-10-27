module WeatherApi.VerticalTests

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

type private FixtureHandler(body: string, inspect: HttpRequestMessage -> unit) =
    inherit HttpMessageHandler()
    override _.SendAsync(request, _) =
        inspect request
        Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK, Content = new StringContent(body)))

let private fixture () = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "pressure-levels.json"))
let private sample lat lon terrain : TimedSample = {
    Position = { Latitude = lat; Longitude = lon }
    Distance = 0.0<km>
    ArrivalUtc = DateTimeOffset(2026, 10, 20, 21, 30, 0, TimeSpan.Zero)
    TerrainElevation = terrain
}
let private locations = [sample 52.52 13.405 (Some 20.0<m>); sample 47.421 10.985 (Some 2924.0<m>)]
let private mutate change =
    let root = JsonNode.Parse(fixture()).AsArray()
    change root
    root.ToJsonString()

let private fetch body samples inspect = task {
    use handler = new FixtureHandler(body, inspect)
    use client = new HttpClient(handler)
    let provider = OpenMeteoWeatherProvider(client, Options.Create(WeatherApiOptions())) :> IWeatherProvider
    return! provider.GetVertical(samples, CancellationToken.None)
}

let private unwrap = function
    | Ok value -> value
    | Error error -> failwithf "Unexpected provider error: %A" error

[<Fact>]
let ``vertical request selects only verified pressure fields and parses the saved fixture`` () = task {
    let inspect (request: HttpRequestMessage) =
        let query = Uri.UnescapeDataString(request.RequestUri.Query)
        Assert.Contains("temperature_1000hPa", query)
        Assert.Contains("geopotential_height_300hPa", query)
        Assert.DoesNotContain("temperature_2m", query)
        Assert.Contains("timezone=UTC", query)
    let! result = fetch (fixture()) locations inspect
    match unwrap result with
    | berlin :: mountain :: [] ->
        let firstBerlin = berlin.Hours |> List.head
        Assert.Equal(6, firstBerlin.Levels.Length)
        let level1000 = firstBerlin.Levels |> List.head
        Assert.Equal(Some 105.0, level1000.GeopotentialHeightM)
        Assert.Equal(Some 8.9, level1000.TemperatureC)
        Assert.Equal(Some 6.18<m/s>, level1000.WindSpeed)
        Assert.Equal(Some 2924.0<m>, mountain.Sample.TerrainElevation)
    | _ -> failwith "Expected two ordered vertical series"
}

[<Fact>]
let ``vertical interpolation uses a common grid masks terrain and converts height reference`` () = task {
    let! result = fetch (fixture()) locations ignore
    match unwrap result with
    | berlin :: mountain :: [] ->
        let berlinResult = Vertical.atArrival berlin.Sample berlin
        let profile = berlinResult.Profile |> Option.defaultWith (fun () -> failwith "Expected Berlin profile")
        let at altitude = profile |> List.find (fun level -> float level.Altitude = altitude)
        Assert.True((at 0.0).TemperatureC.IsNone)
        Assert.InRange((at 500.0).TemperatureC.Value, 8.1, 8.5)
        Assert.InRange((at 500.0).PressureHpa.Value, 930.0, 970.0)
        Assert.True((at 1000.0).PressureHpa.Value < (at 500.0).PressureHpa.Value)
        Assert.True((at 12000.0).TemperatureC.IsNone)
        Assert.Contains(BelowTerrain, berlinResult.QualityFlags)
        Assert.Contains(ApproximateHeightReference, berlinResult.QualityFlags)

        let exactHourSample = { berlin.Sample with ArrivalUtc = DateTimeOffset(2026, 10, 20, 21, 0, 0, TimeSpan.Zero) }
        let exactHour = Vertical.atArrival exactHourSample berlin
        let exactHourProfile = exactHour.Profile |> Option.defaultWith (fun () -> failwith "Expected exact-hour profile")
        Assert.InRange((exactHourProfile |> List.find (fun level -> float level.Altitude = 500.0)).TemperatureC.Value, 8.1, 8.4)

        let mountainResult = Vertical.atArrival mountain.Sample mountain
        let highland = mountainResult.Profile |> Option.defaultWith (fun () -> failwith "Expected above-terrain profile")
        Assert.True(highland |> List.find (fun level -> float level.Altitude = 2500.0) |> _.TemperatureC |> Option.isNone)
        Assert.True(highland |> List.find (fun level -> float level.Altitude = 3500.0) |> _.TemperatureC |> Option.isSome)
        Assert.Contains(BelowTerrain, mountainResult.QualityFlags)
    | _ -> failwith "Expected two ordered vertical series"
}

[<Fact>]
let ``vertical interpolation preserves missing levels and does not extrapolate`` () = task {
    let body = mutate (fun root ->
        for location in root do
            location["hourly"]["temperature_925hPa"] <- JsonNode.Parse("[null,null,null]"))
    let! result = fetch body locations ignore
    match unwrap result with
    | berlin :: _ ->
        let resultAtArrival = Vertical.atArrival berlin.Sample berlin
        Assert.Contains(OutsideVerticalCoverage, resultAtArrival.QualityFlags)
        let available = resultAtArrival.Profile |> Option.defaultWith (fun () -> failwith "Expected profile above the missing pressure level")
        Assert.True(available |> List.find (fun level -> float level.Altitude = 1000.0) |> _.TemperatureC |> Option.isNone)
        Assert.True(available |> List.find (fun level -> float level.Altitude = 2000.0) |> _.TemperatureC |> Option.isSome)
        let noTerrain = { berlin.Sample with TerrainElevation = None }
        let absent = Vertical.atArrival noTerrain berlin
        Assert.True absent.Profile.IsNone
        Assert.Contains(MissingElevation, absent.QualityFlags)
    | _ -> failwith "Expected vertical series"
}

[<Fact>]
let ``vertical wind is interpolated as vectors across north`` () = task {
    let body = mutate (fun root ->
        for location in root do
            for pressure in ["1000"; "925"; "850"; "700"; "500"; "300"] do
                location["hourly"][$"wind_speed_{pressure}hPa"] <- JsonNode.Parse("[10,10,10]")
                location["hourly"][$"wind_direction_{pressure}hPa"] <- JsonNode.Parse("[359,1,1]"))
    let! result = fetch body locations ignore
    match unwrap result with
    | berlin :: _ ->
        let resultAtArrival = Vertical.atArrival berlin.Sample berlin
        let profile = resultAtArrival.Profile |> Option.defaultWith (fun () -> failwith "Expected wind profile")
        let level = profile |> List.find (fun level -> float level.Altitude = 500.0)
        Assert.InRange(float level.WindSpeed.Value, 9.99, 10.01)
        let direction = level.WindDirectionDegrees.Value
        Assert.True(min direction (360.0 - direction) < 0.1)
    | _ -> failwith "Expected vertical series"
}

[<Fact>]
let ``geopotential conversion rejects invalid heights and applies spherical correction`` () =
    Assert.True((Vertical.geopotentialToGeometric -1.0).IsNone)
    Assert.True((Vertical.geopotentialToGeometric Vertical.earthRadiusM).IsNone)
    Assert.InRange((Vertical.geopotentialToGeometric 10000.0).Value, 10015.0, 10017.0)
