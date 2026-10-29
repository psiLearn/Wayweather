module WeatherApi.ForecastStoreTests

open System
open Microsoft.Extensions.Options
open Xunit
open WeatherApi
open WeatherApi.Domain
open WeatherApi.ForecastService

type private MutableClock() =
    let mutable now = DateTimeOffset(2026, 10, 20, 21, 0, 0, TimeSpan.Zero)
    member _.Advance duration = now <- now.Add duration
    member _.Now = now
    interface IClock with member _.UtcNow = now

let private forecast id expiry : Forecast = {
    Id = id
    Distance = 0.0<km>
    Duration = 0.0<s>
    Samples = []
    StartPointForecast = { Position = { Latitude = 0.0; Longitude = 0.0 }; StartUtc = DateTimeOffset(2026, 10, 20, 21, 0, 0, TimeSpan.Zero); EndUtc = DateTimeOffset(2026, 10, 29, 21, 0, 0, TimeSpan.Zero); Samples = []; ArrivalUtc = None }
    DestinationPointForecast = { Position = { Latitude = 0.0; Longitude = 0.0 }; StartUtc = DateTimeOffset(2026, 10, 20, 21, 0, 0, TimeSpan.Zero); EndUtc = DateTimeOffset(2026, 10, 29, 21, 0, 0, TimeSpan.Zero); Samples = []; ArrivalUtc = None }
    Metadata = {
        Provider = "test"
        Model = "test"
        RetrievedAtUtc = DateTimeOffset(2026, 10, 20, 21, 0, 0, TimeSpan.Zero)
        ModelRunUtc = None
        ElevationSource = "test"
        HeightReference = "test"
        VerticalProfileHeightReference = None
        Attribution = []
    }
    ExpiresAtUtc = expiry
}

[<Fact>]
let ``store removes expired values and evicts the soonest expiry at capacity`` () =
    let options = WeatherApiOptions(MaxStoredResults = 2)
    let clock = MutableClock()
    let store = InMemoryForecastStore(Options.Create options, clock) :> IForecastStore
    let start = clock.Now
    let first = forecast (Guid.NewGuid()) (start.AddMinutes 5.0)
    let second = forecast (Guid.NewGuid()) (start.AddMinutes 10.0)
    let third = forecast (Guid.NewGuid()) (start.AddMinutes 20.0)

    store.Add first
    store.Add second
    store.Add third

    Assert.Equal(None, store.TryGet first.Id)
    Assert.Equal(Some second, store.TryGet second.Id)
    Assert.Equal(Some third, store.TryGet third.Id)

    clock.Advance(TimeSpan.FromMinutes 10.0)
    Assert.Equal(None, store.TryGet second.Id)
