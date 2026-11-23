module WeatherApi.ClientPlannerTests

open WeatherApp.Client
open Xunit

[<Fact>]
let client_validates_route_point_count_and_coordinates () =
    Assert.Contains("Add at least two route points.", Planner.validateRoute [])
    Assert.Empty(Planner.validateRoute [
        { Latitude = 52.52; Longitude = 13.405 }
        { Latitude = 47.37; Longitude = 8.54 }
    ])
    Assert.Contains("Route points must have valid latitude and longitude values.", Planner.validateRoute [
        { Latitude = 91.0; Longitude = 13.405 }
        { Latitude = 47.37; Longitude = 8.54 }
    ])

[<Fact>]
let client_requires_two_distinct_route_points () =
    let point = { Latitude = 52.52; Longitude = 13.405 }
    Assert.Contains("Add at least two distinct route points.", Planner.validateRoute [point; point])

[<Fact>]
let client_undo_removes_only_the_last_route_point () =
    let first = { Latitude = 52.52; Longitude = 13.405 }
    let last = { Latitude = 47.37; Longitude = 8.54 }
    Assert.Equal<Position list>([first], Planner.removeLastPoint [first; last])
    Assert.Empty(Planner.removeLastPoint [first])
    Assert.Empty(Planner.removeLastPoint [])

[<Fact>]
let client_reverses_route_direction_without_changing_its_points () =
    let route = [
        { Latitude = 52.52; Longitude = 13.405 }
        { Latitude = 50.11; Longitude = 8.68 }
        { Latitude = 47.37; Longitude = 8.54 }
    ]
    Assert.Equal<Position list>([route[2]; route[1]; route[0]], Planner.reverseRoute route)
    Assert.Empty(Planner.reverseRoute [])
    Assert.Equal<Position list>([route[0]], Planner.reverseRoute [route[0]])

[<Fact>]
let client_converts_coordinates_to_geojson_longitude_latitude_order () =
    let coordinates =
        Planner.geoJsonCoordinates [
            { Latitude = 52.52; Longitude = 13.405 }
            { Latitude = 47.37; Longitude = 8.54 }
        ]
    Assert.Equal<float>([| 13.405; 52.52 |], coordinates[0])
    Assert.Equal<float>([| 8.54; 47.37 |], coordinates[1])

[<Fact>]
let client_calculates_route_length_across_all_segments () =
    let route = [
        { Latitude = 0.0; Longitude = 0.0 }
        { Latitude = 0.0; Longitude = 1.0 }
        { Latitude = 1.0; Longitude = 1.0 }
    ]
    Assert.InRange(Planner.routeLengthKm route, 222.0, 223.0)
    Assert.InRange(Planner.routeLengthKm [
        { Latitude = 0.0; Longitude = 179.99 }
        { Latitude = 0.0; Longitude = -179.99 }
    ], 2.22, 2.23)
    Assert.Equal(0.0, Planner.routeLengthKm [])

[<Theory>]
[<InlineData("5", 5.0)>]
[<InlineData("0.5", 0.5)>]
[<InlineData("0.1", 0.1)>]
[<InlineData("100", 100.0)>]
let client_accepts_positive_invariant_speed_values value expected =
    match Planner.trySpeed value with
    | Ok speed -> Assert.Equal(expected, speed)
    | Error error -> Assert.Fail(error)

[<Theory>]
[<InlineData("")>]
[<InlineData("0")>]
[<InlineData("-2")>]
[<InlineData("0.09")>]
[<InlineData("1000.1")>]
[<InlineData("NaN")>]
[<InlineData("Infinity")>]
let client_rejects_invalid_speed_values value =
    Assert.True((Planner.trySpeed value).IsError)

[<Theory>]
[<InlineData("2026-10-20T21:30", 120, "2026-10-20T19:30:00Z")>]
[<InlineData("2026-01-01T00:30", 60, "2025-12-31T23:30:00Z")>]
[<InlineData("2026-01-01T00:30", -300, "2026-01-01T05:30:00Z")>]
let client_normalizes_explicit_offset_to_utc localDateTime offset expected =
    Assert.Equal(Ok expected, Planner.toUtcIso localDateTime offset)

[<Theory>]
[<InlineData("2026-02-29T12:00", 0)>]
[<InlineData("2026-10-20T25:00", 0)>]
[<InlineData("2026-10-20T12:00", 900)>]
let client_rejects_invalid_departure_timestamps_and_offsets localDateTime offset =
    Assert.True((Planner.toUtcIso localDateTime offset).IsError)
