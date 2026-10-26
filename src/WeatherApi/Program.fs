module WeatherApi.Program

open Giraffe
open Microsoft.AspNetCore.Builder
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Options

let createAppWithServices (args: string array) (configureServices: IServiceCollection -> unit) =
    let builder = WebApplication.CreateBuilder(args)
    builder.Services.AddGiraffe() |> ignore
    builder.Services.AddSingleton<IValidateOptions<WeatherApiOptions>, WeatherApiOptionsValidator>() |> ignore
    builder.Services.AddOptions<WeatherApiOptions>()
        .Bind(builder.Configuration.GetSection("WeatherApi"))
        .ValidateOnStart() |> ignore
    builder.Services.AddSingleton<Json.ISerializer>(
        Json.Serializer(Contracts.jsonOptions)) |> ignore
    builder.Services.AddHttpClient<Elevation.IElevationProvider, Elevation.OpenMeteoElevationProvider>(
        fun client -> client.Timeout <- System.Threading.Timeout.InfiniteTimeSpan) |> ignore
    builder.Services.AddHttpClient<Weather.IWeatherProvider, Weather.OpenMeteoWeatherProvider>(
        fun client -> client.Timeout <- System.Threading.Timeout.InfiniteTimeSpan) |> ignore
    builder.Services.AddSingleton<ForecastService.IClock, ForecastService.SystemClock>() |> ignore
    builder.Services.AddTransient<ForecastService.Environment>() |> ignore
    builder.Services.AddSingleton<IForecastStore, InMemoryForecastStore>() |> ignore
    configureServices builder.Services
    let app = builder.Build()
    app.UseGiraffe(choose [
        GET >=> route "/health" >=> json {| Status = "healthy" |}
        POST >=> route "/api/v1/route-forecasts" >=> HttpHandlers.createForecast
        GET >=> routef "/api/v1/route-forecasts/%s/meteogram.svg" HttpHandlers.getMeteogram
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

