module WeatherApi.Program

open Giraffe
open Microsoft.AspNetCore.Builder
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Options

let createApp (args: string array) =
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
    let app = builder.Build()
    app.UseGiraffe(choose [
        GET >=> route "/health" >=> json {| Status = "healthy" |}
        setStatusCode 404 >=> json {| Error = "Not found" |}
    ])
    app

[<EntryPoint>]
let main args =
    let app = createApp args
    app.Run()

    0 // Exit code

