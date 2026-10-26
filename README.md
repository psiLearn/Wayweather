# WeatherApp

F# / Giraffe route weather API. The initial host, provider verification, domain/JSON contracts, and timed route calculation are complete; weather integration is planned in [PLAN.md](PLAN.md). See [provider decisions](docs/providers.md), [contracts and configuration](docs/contracts.md), and [route calculation](docs/routes.md) for details. Forecast endpoints are not exposed yet.

Requires .NET SDK 10.0.402 (or a later patch in that feature band, as configured in `global.json`).

```powershell
dotnet restore
dotnet build --no-restore
dotnet test --no-build
dotnet run --project src/WeatherApi --no-launch-profile -- --urls http://localhost:5080
```

`GET http://localhost:5080/health` returns HTTP 200 with `{"status":"healthy"}`. This endpoint checks that the host is running; it does not check external weather providers. Unknown routes return HTTP 404.

Logging is configured through `src/WeatherApi/appsettings.json` and standard ASP.NET Core configuration. Tests start the actual host on an ephemeral loopback port and do not call external services.
