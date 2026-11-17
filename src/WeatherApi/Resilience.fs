namespace WeatherApi

open System
open System.Collections.Concurrent
open System.Diagnostics
open System.Net
open System.Net.Http
open System.Threading
open System.Threading.Tasks
open System.Collections.Generic
open Microsoft.Extensions.Options

/// Process-wide resource controls shared by the weather and elevation adapters.
type UpstreamGate(maxConcurrency: int) =
    let semaphore = new SemaphoreSlim(maxConcurrency, maxConcurrency)
    member _.WaitAsync(token: CancellationToken) = semaphore.WaitAsync token
    member _.Release() = semaphore.Release() |> ignore

type CacheDisposition = CacheHit | CacheMiss | Coalesced
type CacheValue<'value> = { Value: 'value; Disposition: CacheDisposition }

/// Bounded TTL cache with per-key in-flight task coalescing.
type BoundedAsyncCache<'value>(capacity: int, timeToLive: TimeSpan, clock: unit -> DateTimeOffset, shouldCache: 'value -> bool) =
    let gate = obj ()
    let values = ConcurrentDictionary<string, struct ('value * DateTimeOffset)>()
    let inFlight = ConcurrentDictionary<string, Lazy<Task<'value>>>()
    let mutable hits = 0L
    let mutable misses = 0L

    member _.HitCount = Interlocked.Read(&hits)
    member _.MissCount = Interlocked.Read(&misses)
    member _.EntryCount = values.Count

    /// Returns live cached entries without invoking a factory or populating missing keys.
    member _.GetCachedEntries(keyMatches: string -> bool) =
        let now = clock ()
        values
        |> Seq.choose (fun item ->
            let struct (value, expiresAt) = item.Value
            if expiresAt > now && keyMatches item.Key then
                Interlocked.Increment(&hits) |> ignore
                Some(item.Key, value)
            else None)
        |> Seq.toList

    member this.GetOrAdd(key: string, token: CancellationToken, factory: CancellationToken -> Task<'value>) = task {
        token.ThrowIfCancellationRequested()
        let now = clock ()
        match values.TryGetValue key with
        | true, struct (value, expiresAt) when expiresAt > now ->
            Interlocked.Increment(&hits) |> ignore
            return { Value = value; Disposition = CacheHit }
        | true, _ ->
            let mutable removed = Unchecked.defaultof<struct ('value * DateTimeOffset)>
            values.TryRemove(key, &removed) |> ignore
            return! this.GetOrAdd(key, token, factory)
        | _ ->
            let work = Lazy<Task<'value>>(Func<Task<'value>>(fun () -> factory token), LazyThreadSafetyMode.ExecutionAndPublication)
            let selected = inFlight.GetOrAdd(key, work)
            let ownsWork = obj.ReferenceEquals(work, selected)
            try
                let! result = selected.Value.WaitAsync token
                if ownsWork && shouldCache result then
                    lock gate (fun () ->
                        if not (values.ContainsKey key) then
                            if values.Count >= capacity then
                                values
                                |> Seq.sortBy (fun item -> let struct (_, expiry) = item.Value in expiry)
                                |> Seq.tryHead
                                |> Option.iter (fun item -> values.TryRemove item.Key |> ignore)
                            values[key] <- struct (result, (clock ()).Add timeToLive))
                let disposition = if ownsWork then CacheMiss else Coalesced
                match disposition with
                | CacheHit | Coalesced -> Interlocked.Increment(&hits) |> ignore
                | CacheMiss -> Interlocked.Increment(&misses) |> ignore
                return { Value = result; Disposition = disposition }
            finally
                if ownsWork then
                    let mutable removed = Unchecked.defaultof<Lazy<Task<'value>>>
                    inFlight.TryRemove(key, &removed) |> ignore
    }

module Upstream =
    let isRetryable status =
        status = HttpStatusCode.RequestTimeout
        || status = enum<HttpStatusCode> 429
        || int status >= 500

    let private retryDelay (response: HttpResponseMessage) attempt =
        match response.Headers.RetryAfter with
        | null -> TimeSpan.FromMilliseconds(float (200 * (1 <<< attempt)))
        | retryAfter when retryAfter.Delta.HasValue -> retryAfter.Delta.Value
        | retryAfter when retryAfter.Date.HasValue -> retryAfter.Date.Value - DateTimeOffset.UtcNow
        | _ -> TimeSpan.FromMilliseconds(float (200 * (1 <<< attempt)))

    type private SendFailure = CallerCancelled | DeadlineExpired | TransportFailure

    /// Retries transient HTTP failures and consumes the final response within one overall deadline.
    let executeWithAttemptGate
        (attemptGate: CancellationToken -> (unit -> Task<HttpResponseMessage>) -> Task<HttpResponseMessage>)
        (gate: UpstreamGate) (options: WeatherApiOptions) (client: HttpClient) (requestFactory: unit -> HttpRequestMessage)
        (consume: HttpResponseMessage -> CancellationToken -> Task<'value>) (callerToken: CancellationToken) : Task<'value> = task {
        use deadline = CancellationTokenSource.CreateLinkedTokenSource callerToken
        deadline.CancelAfter(TimeSpan.FromSeconds(float options.RequestTimeoutSeconds))
        let mutable attempt = 0
        let mutable result: HttpResponseMessage option = None
        let mutable failure: SendFailure option = None
        while result.IsNone && failure.IsNone && attempt <= options.MaxRetryAttempts do
            deadline.Token.ThrowIfCancellationRequested()
            let sendAttempt () = task {
                do! gate.WaitAsync deadline.Token
                try
                    use request = requestFactory ()
                    return! client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token)
                finally
                    gate.Release()
            }
            let! responseOrFailure = task {
                try
                    let! response = attemptGate deadline.Token sendAttempt
                    return Ok response
                with
                | :? HttpRequestException -> return Error TransportFailure
                | :? OperationCanceledException ->
                    if callerToken.IsCancellationRequested then return Error CallerCancelled
                    else return Error DeadlineExpired
            }
            match responseOrFailure with
            | Error CallerCancelled -> failure <- Some CallerCancelled
            | Error DeadlineExpired -> failure <- Some DeadlineExpired
            | Error TransportFailure when attempt < options.MaxRetryAttempts ->
                try
                    do! Task.Delay(TimeSpan.FromMilliseconds(float (200 * (1 <<< attempt))), deadline.Token)
                    attempt <- attempt + 1
                with :? OperationCanceledException ->
                    if callerToken.IsCancellationRequested then failure <- Some CallerCancelled
                    else failure <- Some DeadlineExpired
            | Error TransportFailure -> failure <- Some TransportFailure
            | Ok response when not response.IsSuccessStatusCode && isRetryable response.StatusCode && attempt < options.MaxRetryAttempts ->
                let delay = retryDelay response attempt
                response.Dispose()
                try
                    if delay > TimeSpan.Zero then do! Task.Delay(delay, deadline.Token)
                    attempt <- attempt + 1
                with :? OperationCanceledException ->
                    if callerToken.IsCancellationRequested then failure <- Some CallerCancelled
                    else failure <- Some DeadlineExpired
            | Ok response -> result <- Some response
        match failure, result with
        | Some CallerCancelled, _ -> return raise (OperationCanceledException(callerToken))
        | Some DeadlineExpired, _ -> return raise (TimeoutException("Upstream request deadline expired."))
        | Some TransportFailure, _ -> return raise (HttpRequestException("Upstream request failed after bounded retries."))
        | None, Some response ->
            use response = response
            return! consume response deadline.Token
        | None, None -> return raise (HttpRequestException("Upstream retry policy ended without a response."))
    }

    /// Executes every HTTP attempt through the shared concurrency gate without extra pacing.
    let execute (gate: UpstreamGate) (options: WeatherApiOptions) (client: HttpClient) (requestFactory: unit -> HttpRequestMessage)
        (consume: HttpResponseMessage -> CancellationToken -> Task<'value>) (callerToken: CancellationToken) : Task<'value> =
        executeWithAttemptGate (fun _ action -> action ()) gate options client requestFactory consume callerToken

module Telemetry =
    let private activitySource = new ActivitySource("WeatherApi")
    let private meter = new System.Diagnostics.Metrics.Meter("WeatherApi")
    let requestDuration = meter.CreateHistogram<double>("weatherapi.request.duration", "ms")
    let providerDuration = meter.CreateHistogram<double>("weatherapi.provider.duration", "ms")
    let verticalProviderDuration = meter.CreateHistogram<double>("weatherapi.vertical_provider.duration", "ms")
    let cacheHits = meter.CreateCounter<int64>("weatherapi.cache.hits")
    let cacheMisses = meter.CreateCounter<int64>("weatherapi.cache.misses")
    let failures = meter.CreateCounter<int64>("weatherapi.failures")

    let startRequest (correlationId: string) =
        let activity = activitySource.StartActivity("route-forecast.create")
        if not (isNull activity) then activity.SetTag("http.request_id", correlationId) |> ignore
        activity

    let recordCache (cacheName: string) (hit: bool) =
        if hit then cacheHits.Add(1L, KeyValuePair<string, obj>("cache", box cacheName))
        else cacheMisses.Add(1L, KeyValuePair<string, obj>("cache", box cacheName))

    let recordVerticalProviderDuration (providerName: string) (durationMs: float) =
        verticalProviderDuration.Record(durationMs, KeyValuePair<string, obj>("provider", box providerName))

    let recordFailure (providerName: string) = failures.Add(1L, KeyValuePair<string, obj>("provider", box providerName))
