namespace WeatherApi

open System
open System.Collections.Generic
open Microsoft.Extensions.Options
open Domain

type IForecastStore =
    abstract Add: Forecast -> unit
    abstract TryGet: Guid -> Forecast option

/// Process-local storage. Expired results are removed on access and before insertion;
/// when full, the result with the earliest expiry is evicted.
type InMemoryForecastStore(configured: IOptions<WeatherApiOptions>, clock: ForecastService.IClock) =
    let gate = obj ()
    let forecasts = Dictionary<Guid, Forecast>()
    let maximumCount = configured.Value.MaxStoredResults

    let removeExpired now =
        forecasts.Values
        |> Seq.filter (fun forecast -> forecast.ExpiresAtUtc <= now)
        |> Seq.map _.Id
        |> Seq.toArray
        |> Array.iter (fun id -> forecasts.Remove id |> ignore)

    interface IForecastStore with
        member _.Add(forecast) =
            lock gate (fun () ->
                let now = clock.UtcNow
                removeExpired now
                if forecasts.Count >= maximumCount then
                    let soonestToExpire =
                        forecasts.Values
                        |> Seq.fold (fun earliest forecast ->
                            match earliest with
                            | None -> Some forecast
                            | Some current when forecast.ExpiresAtUtc < current.ExpiresAtUtc -> Some forecast
                            | Some _ -> earliest) None
                    match soonestToExpire with
                    | Some oldest -> forecasts.Remove oldest.Id |> ignore
                    | None -> ()
                forecasts[forecast.Id] <- forecast)

        member _.TryGet(id) =
            lock gate (fun () ->
                let now = clock.UtcNow
                match forecasts.TryGetValue id with
                | true, forecast when forecast.ExpiresAtUtc > now -> Some forecast
                | true, _ -> forecasts.Remove id |> ignore; None
                | _ -> None)

module ForecastStore =
    let create (clock: ForecastService.IClock) (options: WeatherApiOptions) =
        InMemoryForecastStore(Microsoft.Extensions.Options.Options.Create options, clock) :> IForecastStore
