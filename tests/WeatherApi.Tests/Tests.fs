module Tests

open System.Net
open System.Net.Http
open System.Text.Json
open Xunit
open WeatherApi.Program

[<Theory>]
[<InlineData("/health", 200, "status", "healthy")>]
[<InlineData("/missing", 404, "error", "Not found")>]
let ``host serves health JSON and rejects unknown routes``
    (path: string)
    (statusCode: int)
    (propertyName: string)
    (expectedValue: string)
    =
    task {
        let app = createApp [| "--urls"; "http://127.0.0.1:0" |]
        use lifetime = app :> System.IAsyncDisposable
        do! app.StartAsync()

        use client = new HttpClient()
        use! response = client.GetAsync((app.Urls |> Seq.exactlyOne) + path)
        Assert.Equal(enum<HttpStatusCode> statusCode, response.StatusCode)
        Assert.Equal("application/json", response.Content.Headers.ContentType.MediaType)

        let! body = response.Content.ReadAsStringAsync()
        use document = JsonDocument.Parse(body)
        Assert.Equal(expectedValue, document.RootElement.GetProperty(propertyName).GetString())
    }
