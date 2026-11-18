namespace WeatherApi

open System
open System.IO
open System.Buffers
open System.Text
open System.Text.Json
open System.Threading.Tasks
open Giraffe
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Options
open Domain

module HttpHandlers =
    [<CLIMutable>]
    type Problem = {
        Type: string
        Title: string
        Status: int
        Detail: string
        Errors: System.Collections.Generic.Dictionary<string, string array>
    }

    let private writeProblem status title detail (issues: ValidationIssue list) : HttpHandler =
        fun _ context -> task {
            let errors = System.Collections.Generic.Dictionary<string, string array>()
            issues
            |> List.groupBy _.Field
            |> List.iter (fun (field, values) -> errors[field] <- values |> List.map _.Message |> List.toArray)
            let response = {
                Type = "about:blank"
                Title = title
                Status = status
                Detail = detail
                Errors = errors
            }
            context.Response.StatusCode <- status
            context.Response.ContentType <- "application/problem+json"
            do! context.Response.WriteAsync(JsonSerializer.Serialize(response, Contracts.jsonOptions), context.RequestAborted)
            return Some context
        }

    let private errorResponse = function
        | MalformedJson detail -> writeProblem StatusCodes.Status400BadRequest "Malformed request" detail []
        | Validation issues -> writeProblem StatusCodes.Status422UnprocessableEntity "Request validation failed" "One or more request fields are invalid." issues
        | MissingCoverage detail -> writeProblem StatusCodes.Status422UnprocessableEntity "Forecast coverage unavailable" detail []
        | ProviderUnavailable detail -> writeProblem StatusCodes.Status502BadGateway "Forecast provider unavailable" detail []
        | ProviderTimeout detail -> writeProblem StatusCodes.Status504GatewayTimeout "Forecast provider timed out" detail []
        | ResultNotFound _ -> writeProblem StatusCodes.Status404NotFound "Forecast not found" "The requested forecast does not exist or has expired." []

    let requestBodyTooLarge: HttpHandler =
        writeProblem StatusCodes.Status413PayloadTooLarge "Request body too large" "The JSON request body exceeds the configured byte limit." []

    let rateLimitExceeded: HttpHandler =
        writeProblem StatusCodes.Status429TooManyRequests "Rate limit exceeded" "The per-client forecast request limit has been reached." []

    let private readBoundedBody (stream: Stream) maximumBytes cancellationToken = task {
        let bufferSize = min 81920 (maximumBytes + 1)
        let buffer = ArrayPool<byte>.Shared.Rent bufferSize
        use body = new MemoryStream(min maximumBytes 81920)
        let mutable bytesRead = 0
        let mutable completed = false
        let mutable tooLarge = false
        try
            while not completed && not tooLarge do
                let remaining = maximumBytes + 1 - bytesRead
                let! read = stream.ReadAsync(buffer.AsMemory(0, min bufferSize remaining), cancellationToken)
                if read = 0 then completed <- true
                else
                    bytesRead <- bytesRead + read
                    if bytesRead > maximumBytes then tooLarge <- true
                    else body.Write(buffer, 0, read)
            if tooLarge then return Error ()
            else return Ok(Encoding.UTF8.GetString(body.ToArray()))
        finally
            ArrayPool<byte>.Shared.Return(buffer)
    }

    let createForecast: HttpHandler =
        fun next context -> task {
            let options = context.RequestServices.GetRequiredService<IOptions<WeatherApiOptions>>().Value
            if context.Request.ContentLength.HasValue && context.Request.ContentLength.Value > int64 options.MaxRequestBodyBytes then
                return! requestBodyTooLarge next context
            else
                match! readBoundedBody context.Request.Body options.MaxRequestBodyBytes context.RequestAborted with
                | Error () ->
                    return! requestBodyTooLarge next context
                | Ok body ->
                    match Contracts.parseRequest options.MaxVertices body with
                    | Error error -> return! errorResponse error next context
                    | Ok request ->
                        let environment = context.RequestServices.GetRequiredService<ForecastService.Environment>()
                        let store = context.RequestServices.GetRequiredService<IForecastStore>()
                        let! result = ForecastService.create environment request context.RequestAborted
                        match result with
                        | Error error ->
                            Telemetry.failures.Add(1L)
                            return! errorResponse error next context
                        | Ok forecast ->
                            store.Add forecast
                            let resultPath = $"/api/v1/route-forecasts/{forecast.Id:D}"
                            context.Response.Headers.Location <- resultPath
                            return! (setStatusCode StatusCodes.Status201Created >=> json (Contracts.toResponse forecast)) next context
        }

    let getForecast (id: string) : HttpHandler =
        fun next context -> task {
            match Guid.TryParse id with
            | false, _ -> return! errorResponse (ResultNotFound Guid.Empty) next context
            | true, forecastId ->
                let store = context.RequestServices.GetRequiredService<IForecastStore>()
                match store.TryGet forecastId with
                | None -> return! errorResponse (ResultNotFound forecastId) next context
                | Some forecast -> return! json (Contracts.toResponse forecast) next context
        }

    let private getSvg (render: Forecast -> string) (id: string) : HttpHandler =
        fun next context -> task {
            match Guid.TryParse id with
            | false, _ -> return! errorResponse (ResultNotFound Guid.Empty) next context
            | true, forecastId ->
                let store = context.RequestServices.GetRequiredService<IForecastStore>()
                match store.TryGet forecastId with
                | None -> return! errorResponse (ResultNotFound forecastId) next context
                | Some forecast ->
                    context.Response.ContentType <- "image/svg+xml; charset=utf-8"
                    do! context.Response.WriteAsync(render forecast, context.RequestAborted)
                    return Some context
        }

    let getMeteogram (id: string) : HttpHandler = getSvg Meteogram.render id
    let getStartMeteogram (id: string) : HttpHandler = getSvg (fun forecast -> Meteogram.renderPoint "Start" forecast forecast.StartPointForecast forecast.StartPointForecast.ArrivalUtc) id
    let getDestinationMeteogram (id: string) : HttpHandler = getSvg (fun forecast -> Meteogram.renderPoint "Destination" forecast forecast.DestinationPointForecast forecast.DestinationPointForecast.ArrivalUtc) id
