namespace WeatherApi

open System
open System.Collections.Generic

/// Per-client fixed-window limit for forecast creation.
type ForecastRateLimiter(limit: int, clock: unit -> DateTimeOffset) =
    let gate = obj ()
    let windows = Dictionary<string, struct (DateTimeOffset * int)>()
    let maximumTrackedClients = 10_000

    member _.TryAcquire(clientKey: string) =
        lock gate (fun () ->
            let now = clock ()
            windows
            |> Seq.choose (fun item ->
                let struct (started, _) = item.Value
                if now - started >= TimeSpan.FromMinutes 1.0 then Some item.Key else None)
            |> Seq.toArray
            |> Array.iter (fun key -> windows.Remove key |> ignore)
            match windows.TryGetValue clientKey with
            | true, struct (started, count) when count < limit ->
                windows[clientKey] <- struct (started, count + 1)
                true
            | true, _ -> false
            | false, _ when windows.Count < maximumTrackedClients ->
                windows[clientKey] <- struct (now, 1)
                true
            | false, _ -> false)
