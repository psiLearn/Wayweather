module WeatherApi.RouteTests

open System
open Xunit
open WeatherApi
open WeatherApi.Domain

let private point lat lon : Position = { Latitude = lat; Longitude = lon }
let private settings = Route.samplingOptions (WeatherApiOptions())
let private departure = DateTimeOffset(2026, 10, 21, 8, 0, 0, TimeSpan.FromHours 2.0)
let private request positions : RouteRequest = {
    Positions = positions; DepartureUtc = departure; AverageSpeed = 5.0<km/h>; IncludeVerticalProfile = false; SampleCount = None
}
let private unwrap = function Ok value -> value | Error error -> failwithf "Unexpected error: %A" error
let private assertError field = function
    | Error(Validation issues) -> Assert.Contains(issues, fun issue -> issue.Field = field)
    | result -> failwithf "Expected validation failure: %A" result

[<Fact>]
let ``one equatorial degree agrees with an independent WGS84 reference within spherical tolerance`` () =
    // WGS84 equatorial degree: 111.319490793 km. A sphere differs by about 0.112%.
    let actual = Route.distance (point 0.0 0.0) (point 0.0 1.0) |> float
    Assert.InRange(abs (actual - 111.319490793), 0.0, 0.13)

[<Fact>]
let ``timing ten kilometres at five kilometres per hour takes two hours`` () =
    // Independent construction: find a longitude spanning 10 km under the selected geometry.
    let longitude = 10.0 / float (Route.distance (point 0.0 0.0) (point 0.0 1.0))
    let route = Route.create settings (request [point 0.0 0.0; point 0.0 longitude]) |> unwrap
    Assert.InRange(abs (float route.TotalDistance - 10.0), 0.0, 1e-9)
    Assert.InRange(abs (float route.Duration - 7200.0), 0.0, 1e-6)
    Assert.Equal(departure.ToUniversalTime(), route.Samples.Head.ArrivalUtc)
    Assert.InRange(abs ((List.last route.Samples).ArrivalUtc - departure.AddHours(2.0)).TotalSeconds, 0.0, 1e-6)
    Assert.All(route.Samples, fun sample -> Assert.Equal(TimeSpan.Zero, sample.ArrivalUtc.Offset))

[<Fact>]
let ``sampling preserves endpoints and uses every bend in the route`` () =
    let a, b, c = point 0.0 0.0, point 0.0 0.02, point 0.02 0.02
    let route = Route.create settings (request [a; b; c]) |> unwrap
    Assert.Equal(a, route.Samples.Head.Position)
    Assert.Equal(c, (List.last route.Samples).Position)
    Assert.InRange(abs (float (route.TotalDistance - Route.distance a b - Route.distance b c)), 0.0, 1e-10)
    Assert.True(route.TotalDistance > Route.distance a c)
    Assert.All(route.Samples, fun sample ->
        Assert.True(abs sample.Position.Latitude < 1e-10 || abs (sample.Position.Longitude - 0.02) < 1e-10)
        Assert.True(sample.TerrainElevation.IsNone))

[<Theory>]
[<InlineData(1.0)>]
[<InlineData(20.0)>]
let ``distance and time gaps respect both configured bounds`` speed =
    let input = { request [point 0.0 0.0; point 0.0 0.05] with AverageSpeed = speed * 1.0<km/h> }
    let route = Route.create settings input |> unwrap
    for a, b in List.pairwise route.Samples do
        Assert.True(b.Distance > a.Distance)
        Assert.True(b.Distance - a.Distance <= settings.MaxDistance + 1e-10<km>)
        Assert.InRange((b.ArrivalUtc - a.ArrivalUtc).TotalMinutes, 0.0, 15.0 + 1e-8)

[<Fact>]
let ``consecutive duplicates do not change the profile`` () =
    let a, b = point 47.0 11.0, point 47.01 11.01
    let expected = Route.create settings (request [a; b]) |> unwrap
    let actual = Route.create settings (request [a; a; b; b]) |> unwrap
    Assert.Equal<Route.TimedRoute>(expected, actual)

[<Fact>]
let ``dateline samples take the short arc and preserve original endpoint representations`` () =
    let a, b = point 0.0 179.99, point 0.0 -179.99
    let route = Route.create settings (request [a; b]) |> unwrap
    Assert.InRange(float route.TotalDistance, 2.22, 2.23)
    Assert.All(route.Samples, fun sample -> Assert.True(abs sample.Position.Longitude >= 179.989))
    Assert.Equal(a, route.Samples.Head.Position)
    Assert.Equal(b, (List.last route.Samples).Position)

[<Fact>]
let ``geographically equivalent duplicate meridians and poles are removed`` () =
    Route.create settings (request [point 0.0 180.0; point 0.0 -180.0]) |> assertError "path.coordinates"
    Route.create settings (request [point 90.0 0.0; point 90.0 120.0]) |> assertError "path.coordinates"

[<Fact>]
let ``closed routes retain the return leg`` () =
    let a, b = point 0.0 0.0, point 0.0 0.01
    let route = Route.create settings (request [a; b; a]) |> unwrap
    Assert.InRange(abs (float (route.TotalDistance - 2.0 * Route.distance a b)), 0.0, 1e-10)
    Assert.Equal(a, (List.last route.Samples).Position)

[<Fact>]
let ``short routes still contain both endpoints`` () =
    let route = Route.create settings (request [point 0.0 0.0; point 0.0 0.000001]) |> unwrap
    Assert.Equal(2, route.Samples.Length)

[<Fact>]
let ``sample count cap includes both endpoints`` () =
    let input = request [point 0.0 0.0; point 0.0 0.02]
    Route.create { settings with MaxSamples = 3 } input |> assertError "path.coordinates"
    let route = Route.create { settings with MaxSamples = 4 } input |> unwrap
    Assert.Equal(4, route.Samples.Length)

[<Fact>]
let ``requested sample count is exact when within configured cap`` () =
    let input = request [point 0.0 0.0; point 0.0 1.0]
    let route = Route.create settings { input with SampleCount = Some 25 } |> unwrap
    Assert.Equal(25, route.Samples.Length)
    Assert.Equal(0.0<km>, route.Samples.Head.Distance)
    Assert.Equal(route.TotalDistance, route.Samples |> List.last |> _.Distance)

[<Fact>]
let ``requested sample count outside configured limits is rejected`` () =
    let input = request [point 0.0 0.0; point 0.0 0.01]
    Route.create settings { input with SampleCount = Some 1 } |> assertError "sampleCount"
    Route.create { settings with MaxSamples = 10 } { input with SampleCount = Some 25 } |> assertError "sampleCount"

[<Fact>]
let ``timestamp overflow is returned as a typed error`` () =
    let input = { request [point 0.0 0.0; point 0.0 0.01] with DepartureUtc = DateTimeOffset.MaxValue.AddSeconds(-1.0) }
    Route.create settings input |> assertError "averageSpeedKmh"

[<Theory>]
[<InlineData(0.0)>]
[<InlineData(-1.0)>]
[<InlineData(Double.NaN)>]
[<InlineData(Double.PositiveInfinity)>]
let ``invalid speed is rejected even for directly constructed domain requests`` speed =
    Route.create settings { request [point 0.0 0.0; point 0.0 0.01] with AverageSpeed = speed * 1.0<km/h> }
    |> assertError "averageSpeedKmh"

[<Fact>]
let ``invalid geometry and sampling limits return errors`` () =
    Route.create settings (request [point 91.0 0.0; point 0.0 0.0]) |> assertError "path.coordinates"
    Route.create settings (request []) |> assertError "path.coordinates"
    Route.create { settings with MaxDistance = 0.0<km> } (request [point 0.0 0.0; point 0.0 0.01]) |> assertError "sampling"

[<Fact>]
let ``antipodal segments require a waypoint instead of choosing an arbitrary arc`` () =
    Route.create settings (request [point 0.0 0.0; point 0.0 180.0]) |> assertError "path.coordinates"

[<Fact>]
let ``repeated calculation is deterministic`` () =
    let input = request [point 47.0 11.0; point 47.01 11.02]
    Assert.Equal<Result<Route.TimedRoute, AppError>>(Route.create settings input, Route.create settings input)
