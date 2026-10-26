module WeatherApi.ResilienceTests

open System
open System.Net
open System.Net.Http
open System.Threading
open System.Threading.Tasks
open Xunit
open WeatherApi

type private MutableClock() =
    let mutable now = DateTimeOffset(2026, 10, 26, 12, 0, 0, TimeSpan.Zero)
    member _.Advance duration = now <- now.Add duration
    member _.Now = now

type private Handler(send: int -> HttpResponseMessage) =
    inherit HttpMessageHandler()
    let mutable calls = 0
    member _.Calls = calls
    override _.SendAsync(_, _) =
        calls <- calls + 1
        Task.FromResult(send calls)

[<Fact>]
let ``bounded cache expires entries and limits storage`` () = task {
    let clock = MutableClock()
    let cache = BoundedAsyncCache<int>(2, TimeSpan.FromMinutes 5.0, (fun () -> clock.Now), (fun _ -> true))
    let mutable calls = 0
    let factory _ = task { calls <- calls + 1; return calls }
    let! first = cache.GetOrAdd("a", CancellationToken.None, factory)
    let! cached = cache.GetOrAdd("a", CancellationToken.None, factory)
    Assert.Equal(1, first.Value)
    Assert.Equal(CacheMiss, first.Disposition)
    Assert.Equal(1, cached.Value)
    Assert.Equal(CacheHit, cached.Disposition)
    let! _ = cache.GetOrAdd("b", CancellationToken.None, factory)
    let! _ = cache.GetOrAdd("c", CancellationToken.None, factory)
    clock.Advance(TimeSpan.FromMinutes 6.0)
    let! refreshed = cache.GetOrAdd("a", CancellationToken.None, factory)
    Assert.Equal(4, refreshed.Value)
    Assert.Equal(CacheMiss, refreshed.Disposition)
    Assert.Equal(1L, cache.HitCount)
    Assert.Equal(4L, cache.MissCount)
}

[<Fact>]
let ``bounded cache coalesces identical in flight work and honors waiter cancellation`` () = task {
    let cache = BoundedAsyncCache<int>(4, TimeSpan.FromMinutes 1.0, (fun () -> DateTimeOffset.UtcNow), (fun _ -> true))
    let started = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
    let complete = TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously)
    let mutable calls = 0
    let factory _ =
        calls <- calls + 1
        started.TrySetResult() |> ignore
        complete.Task
    use cancelled = new CancellationTokenSource()
    let owner = cache.GetOrAdd("shared", CancellationToken.None, factory)
    do! started.Task
    let waiter = cache.GetOrAdd("shared", cancelled.Token, factory)
    cancelled.Cancel()
    let! _ = Assert.ThrowsAnyAsync<OperationCanceledException>(fun () -> waiter :> Task)
    complete.SetResult 7
    let! value = owner
    Assert.Equal(7, value.Value)
    Assert.Equal(1, calls)
}

[<Fact>]
let ``bounded cache does not cache result errors`` () = task {
    let cache = BoundedAsyncCache<Result<int, string>>(2, TimeSpan.FromMinutes 1.0, (fun () -> DateTimeOffset.UtcNow), Result.isOk)
    let mutable calls = 0
    let factory _ = task { calls <- calls + 1; return Error "temporary" }
    let! first = cache.GetOrAdd("failure", CancellationToken.None, factory)
    let! second = cache.GetOrAdd("failure", CancellationToken.None, factory)
    Assert.Equal(Error "temporary", first.Value)
    Assert.Equal(Error "temporary", second.Value)
    Assert.Equal(2, calls)
}

[<Fact>]
let ``upstream retries 429 after Retry-After and succeeds`` () = task {
    let handler = new Handler(fun call ->
        if call = 1 then
            let response = new HttpResponseMessage(enum<HttpStatusCode> 429)
            response.Headers.RetryAfter <- new Headers.RetryConditionHeaderValue(TimeSpan.FromMilliseconds 1.0)
            response
        else new HttpResponseMessage(HttpStatusCode.OK))
    use client = new HttpClient(handler)
    let gate = UpstreamGate(1)
    let options = WeatherApiOptions(MaxConcurrency = 1, MaxRetryAttempts = 2)
    let! status = Upstream.execute gate options client (fun () -> new HttpRequestMessage(HttpMethod.Get, "https://example.test"))
                    (fun response _ -> Task.FromResult response.StatusCode) CancellationToken.None
    Assert.Equal(HttpStatusCode.OK, status)
    Assert.Equal(2, handler.Calls)
}

[<Fact>]
let ``upstream does not retry client errors and exhausts transient retries`` () = task {
    let clientError = new Handler(fun _ -> new HttpResponseMessage(HttpStatusCode.BadRequest))
    use client = new HttpClient(clientError)
    let options = WeatherApiOptions(MaxConcurrency = 1, MaxRetryAttempts = 2)
    let gate = UpstreamGate(1)
    let! badRequest = Upstream.execute gate options client (fun () -> new HttpRequestMessage(HttpMethod.Get, "https://example.test"))
                        (fun response _ -> Task.FromResult response.StatusCode) CancellationToken.None
    Assert.Equal(1, clientError.Calls)
    Assert.Equal(HttpStatusCode.BadRequest, badRequest)

    let transient = new Handler(fun _ -> new HttpResponseMessage(HttpStatusCode.ServiceUnavailable))
    use transientClient = new HttpClient(transient)
    let! exhausted = Upstream.execute gate options transientClient (fun () -> new HttpRequestMessage(HttpMethod.Get, "https://example.test"))
                       (fun response _ -> Task.FromResult response.StatusCode) CancellationToken.None
    Assert.Equal(HttpStatusCode.ServiceUnavailable, exhausted)
    Assert.Equal(3, transient.Calls)
}

[<Fact>]
let ``upstream concurrency gate bounds active calls`` () = task {
    let options = WeatherApiOptions(MaxConcurrency = 1)
    let gate = UpstreamGate(1)
    do! gate.WaitAsync CancellationToken.None
    use cancellation = new CancellationTokenSource()
    let pending = gate.WaitAsync cancellation.Token
    cancellation.Cancel()
    let! _ = Assert.ThrowsAnyAsync<OperationCanceledException>(fun () -> pending)
    gate.Release()
}

[<Fact>]
let ``forecast rate limiter separates clients and releases expired windows`` () =
    let clock = MutableClock()
    let limiter = ForecastRateLimiter(1, fun () -> clock.Now)
    Assert.True(limiter.TryAcquire "client-a")
    Assert.False(limiter.TryAcquire "client-a")
    Assert.True(limiter.TryAcquire "client-b")
    clock.Advance(TimeSpan.FromMinutes 1.0)
    Assert.True(limiter.TryAcquire "client-a")
