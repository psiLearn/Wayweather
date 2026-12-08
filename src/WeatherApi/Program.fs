module WeatherApi.Program

open Giraffe
open System
open Microsoft.AspNetCore.Builder
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Options
open Microsoft.AspNetCore.Http.Features
open Microsoft.AspNetCore.Http
open System.Threading.Tasks
open System.Net.Http
open System.Diagnostics

let private configureWeatherProvider (services: IServiceCollection) =
    services.AddTransient<Weather.IWeatherProvider>(fun provider ->
        let options = provider.GetRequiredService<IOptions<WeatherApiOptions>>()
        let gate = provider.GetRequiredService<UpstreamGate>()
        let clients = provider.GetRequiredService<IHttpClientFactory>()
        let ecmwf () =
            let client = clients.CreateClient(typeof<EcmwfOpenData.EcmwfOpenDataWeatherProvider>.FullName)
            EcmwfOpenData.EcmwfOpenDataWeatherProvider(
                client,
                options,
                gate,
                provider.GetRequiredService<BoundedAsyncCache<Result<byte array, Domain.AppError>>>())
                :> Weather.IWeatherProvider
        let selectedProvider =
            match options.Value.WeatherService with
            | "OpenMeteo" ->
                let client = clients.CreateClient(typeof<Weather.OpenMeteoWeatherProvider>.FullName)
                let primary = ActivatorUtilities.CreateInstance<Weather.OpenMeteoWeatherProvider>(provider, client,
                    gate,
                    provider.GetRequiredService<BoundedAsyncCache<Result<string, Domain.AppError>>>()) :> Weather.IWeatherProvider
                if options.Value.EcmwfFallbackEnabled then Weather.EcmwfFallbackWeatherProvider(primary, ecmwf()) :> Weather.IWeatherProvider
                else primary
            | "EcmwfOpenData" -> ecmwf ()
            | service -> raise (InvalidOperationException($"Unsupported weather service selection: {service}."))
        let dwdFallback =
            if options.Value.DwdIconFallbackEnabled then
                let client = clients.CreateClient(typeof<Weather.OpenMeteoWeatherProvider>.FullName)
                Some(
                    Weather.OpenMeteoWeatherProvider(
                        client,
                        options,
                        gate,
                        provider.GetRequiredService<BoundedAsyncCache<Result<string, Domain.AppError>>>(),
                        "dwd_icon_seamless")
                    :> Weather.IWeatherProvider)
            else None
        let noaaFallback =
            if options.Value.NoaaGfsEnabled then
                let client = clients.CreateClient(typeof<NoaaGfs.NoaaGfsVerticalProvider>.FullName)
                Some(
                    NoaaGfs.NoaaGfsVerticalProvider(
                        client,
                        options,
                        gate,
                        provider.GetRequiredService<BoundedAsyncCache<Result<Map<string * int, Grib2.Field>, Domain.AppError>>>(),
                        provider.GetRequiredService<NoaaGfsRequestGate>())
                    :> Weather.IWeatherProvider)
            else None
        let verticalFallbacks =
            [ yield! dwdFallback |> Option.toList
              yield! noaaFallback |> Option.toList
              if options.Value.EcmwfVerticalFallbackEnabled && options.Value.WeatherService <> "EcmwfOpenData" then
                  yield ecmwf () ]
        Weather.VerticalFallbackWeatherProvider(
            selectedProvider,
            (dwdFallback |> Option.toList) @ (noaaFallback |> Option.toList),
            verticalFallbacks,
            options.Value.WeatherService <> "EcmwfOpenData")
            :> Weather.IWeatherProvider) |> ignore

let private configureRequestMiddleware (app: WebApplication) =
    app.Use(Func<HttpContext, RequestDelegate, Task>(fun context next -> task {
        let limit = context.RequestServices.GetRequiredService<IOptions<WeatherApiOptions>>().Value.MaxRequestBodyBytes
        let bodySizeFeature = context.Features.Get<IHttpMaxRequestBodySizeFeature>()
        if not (isNull bodySizeFeature) && not bodySizeFeature.IsReadOnly then
            let detectionAllowance = min 81920 (limit + 1)
            bodySizeFeature.MaxRequestBodySize <- Nullable(int64 (limit + detectionAllowance))
        context.Response.Headers["X-Correlation-ID"] <- context.TraceIdentifier
        if context.Request.Path = PathString("/api/v1/route-forecasts") then
            use activity = Telemetry.startRequest context.TraceIdentifier
            if not (isNull activity) then activity.SetTag("http.method", context.Request.Method) |> ignore
            let stopwatch = Diagnostics.Stopwatch.StartNew()
            try do! next.Invoke context
            finally Telemetry.requestDuration.Record stopwatch.Elapsed.TotalMilliseconds
        else
            do! next.Invoke context
    })) |> ignore

let createAppWithServices (args: string array) (configureServices: IServiceCollection -> unit) =
    let builder = WebApplication.CreateBuilder(args)
    builder.Services.AddGiraffe() |> ignore
    builder.Services.AddCors(fun options ->
        options.AddPolicy("BrowserClient", fun policy ->
            let origins =
                builder.Configuration.GetSection("WeatherApi:AllowedOrigins").GetChildren()
                |> Seq.map _.Value
                |> Seq.toArray
            if origins.Length > 0 then policy.WithOrigins(origins) |> ignore
            policy.AllowAnyHeader().AllowAnyMethod() |> ignore)) |> ignore
    builder.Services.AddSingleton<IValidateOptions<WeatherApiOptions>, WeatherApiOptionsValidator>() |> ignore
    builder.Services.AddOptions<WeatherApiOptions>()
        .Bind(builder.Configuration.GetSection("WeatherApi"))
        .ValidateOnStart() |> ignore
    builder.Services.AddSingleton<Json.ISerializer>(
        Json.Serializer(Contracts.jsonOptions)) |> ignore
    builder.Services.AddSingleton<UpstreamGate>(fun provider ->
        let options = provider.GetRequiredService<IOptions<WeatherApiOptions>>().Value
        UpstreamGate options.MaxConcurrency) |> ignore
    builder.Services.AddSingleton<NoaaGfsRequestGate>() |> ignore
    builder.Services.AddSingleton<BoundedAsyncCache<Result<float<Domain.m> option list, Domain.AppError>>>(fun provider ->
        let options = provider.GetRequiredService<IOptions<WeatherApiOptions>>().Value
        BoundedAsyncCache(options.MaxStoredResults, TimeSpan.FromMinutes(float options.ElevationCacheMinutes), (fun () -> DateTimeOffset.UtcNow), Result.isOk)) |> ignore
    builder.Services.AddSingleton<BoundedAsyncCache<Result<string, Domain.AppError>>>(fun provider ->
        let options = provider.GetRequiredService<IOptions<WeatherApiOptions>>().Value
        BoundedAsyncCache(options.MaxStoredResults, TimeSpan.FromMinutes(float options.ForecastCacheMinutes), (fun () -> DateTimeOffset.UtcNow), Result.isOk)) |> ignore
    builder.Services.AddSingleton<BoundedAsyncCache<Result<byte array, Domain.AppError>>>(fun provider ->
        let options = provider.GetRequiredService<IOptions<WeatherApiOptions>>().Value
        BoundedAsyncCache(min 32 options.MaxStoredResults, TimeSpan.FromMinutes(float options.ForecastCacheMinutes), (fun () -> DateTimeOffset.UtcNow), Result.isOk)) |> ignore
    builder.Services.AddSingleton<BoundedAsyncCache<Result<Map<string * int, Grib2.Field>, Domain.AppError>>>(fun provider ->
        let options = provider.GetRequiredService<IOptions<WeatherApiOptions>>().Value
        BoundedAsyncCache(options.NoaaGfsCacheEntries, TimeSpan.FromMinutes(float options.ForecastCacheMinutes), (fun () -> DateTimeOffset.UtcNow), Result.isOk)) |> ignore
    builder.Services.AddSingleton<ForecastRateLimiter>(fun provider ->
        let options = provider.GetRequiredService<IOptions<WeatherApiOptions>>().Value
        ForecastRateLimiter(options.MaxRequestsPerMinute, fun () -> DateTimeOffset.UtcNow)) |> ignore
    builder.Services.AddHttpClient<Elevation.OpenMeteoElevationProvider>(fun client -> client.Timeout <- System.Threading.Timeout.InfiniteTimeSpan) |> ignore
    builder.Services.AddTransient<Elevation.IElevationProvider>(fun provider ->
        let options = provider.GetRequiredService<IOptions<WeatherApiOptions>>()
        let client = provider.GetRequiredService<IHttpClientFactory>().CreateClient(typeof<Elevation.OpenMeteoElevationProvider>.FullName)
        ActivatorUtilities.CreateInstance<Elevation.OpenMeteoElevationProvider>(provider, client,
            provider.GetRequiredService<UpstreamGate>(),
            provider.GetRequiredService<BoundedAsyncCache<Result<float<Domain.m> option list, Domain.AppError>>>()) :> Elevation.IElevationProvider) |> ignore
    builder.Services.AddHttpClient<Weather.OpenMeteoWeatherProvider>(fun client -> client.Timeout <- System.Threading.Timeout.InfiniteTimeSpan) |> ignore
    builder.Services.AddHttpClient<EcmwfOpenData.EcmwfOpenDataWeatherProvider>(fun client -> client.Timeout <- System.Threading.Timeout.InfiniteTimeSpan) |> ignore
    builder.Services.AddHttpClient<NoaaGfs.NoaaGfsVerticalProvider>(fun client -> client.Timeout <- System.Threading.Timeout.InfiniteTimeSpan) |> ignore
    configureWeatherProvider builder.Services
    builder.Services.AddSingleton<ForecastService.IClock, ForecastService.SystemClock>() |> ignore
    builder.Services.AddTransient<ForecastService.Environment>() |> ignore
    builder.Services.AddSingleton<IForecastStore>(fun provider ->
        let options = provider.GetRequiredService<IOptions<WeatherApiOptions>>().Value
        ForecastStore.create (provider.GetRequiredService<ForecastService.IClock>()) options) |> ignore
    configureServices builder.Services
    let app = builder.Build()
    app.UseCors("BrowserClient") |> ignore
    configureRequestMiddleware app
    app.UseGiraffe(choose [
        GET >=> route "/health" >=> json {| Status = "healthy" |}
        GET >=> route "/api/v1/meteogram.svg" >=> (fun next context -> task {
            let remoteAddress = context.Connection.RemoteIpAddress |> Option.ofObj |> Option.map string |> Option.defaultValue "unknown"
            let limiter = context.RequestServices.GetRequiredService<ForecastRateLimiter>()
            if limiter.TryAcquire remoteAddress then return! HttpHandlers.getLocationMeteogram next context
            else return! HttpHandlers.rateLimitExceeded next context
        })
        POST >=> route "/api/v1/route-forecasts" >=> (fun next context -> task {
            let remoteAddress = context.Connection.RemoteIpAddress |> Option.ofObj |> Option.map string |> Option.defaultValue "unknown"
            let limiter = context.RequestServices.GetRequiredService<ForecastRateLimiter>()
            if limiter.TryAcquire remoteAddress then return! HttpHandlers.createForecast next context
            else return! HttpHandlers.rateLimitExceeded next context
        })
        GET >=> routef "/api/v1/route-forecasts/%s/meteogram.svg" HttpHandlers.getMeteogram
        GET >=> routef "/api/v1/route-forecasts/%s/start-meteogram.svg" HttpHandlers.getStartMeteogram
        GET >=> routef "/api/v1/route-forecasts/%s/destination-meteogram.svg" HttpHandlers.getDestinationMeteogram
        GET >=> routef "/api/v1/route-forecasts/%s" HttpHandlers.getForecast
        setStatusCode 404 >=> json {| Error = "Not found" |}
    ])
    app

let createApp args = createAppWithServices args ignore

[<EntryPoint>]
let main args =
    let app = createApp args
    app.Run()

    0 // Exit code

