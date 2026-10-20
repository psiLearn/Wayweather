module WeatherApi.Program

open System.Text.Json
open Giraffe
open Microsoft.AspNetCore.Builder
open Microsoft.Extensions.DependencyInjection

let createApp (args: string array) =
    let builder = WebApplication.CreateBuilder(args)
    builder.Services.AddGiraffe() |> ignore
    builder.Services.AddSingleton<Json.ISerializer>(
        Json.Serializer(JsonSerializerOptions(JsonSerializerDefaults.Web))) |> ignore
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

