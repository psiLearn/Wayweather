# WeatherApp

F# / Giraffe route weather API. The host, provider verification, contracts, timed route calculation, terrain elevation adapter, surface weather retrieval, interpolation, and forecast orchestration are complete; HTTP forecast endpoints are planned in [PLAN.md](PLAN.md). See [provider decisions](docs/providers.md), [contracts](docs/contracts.md), [route calculation](docs/routes.md), [terrain enrichment](docs/elevation.md), [surface weather](docs/weather.md), and [forecast orchestration](docs/forecast-service.md).

Requires .NET SDK 10.0.402 (or a later patch in that feature band, as configured in `global.json`).

```powershell
dotnet restore
dotnet build --no-restore
dotnet test --no-build
dotnet run --project src/WeatherApi --no-launch-profile -- --urls http://localhost:5080
```

`GET http://localhost:5080/health` returns HTTP 200 with `{"status":"healthy"}`. This endpoint checks that the host is running; it does not check external weather providers. Unknown routes return HTTP 404.

Logging is configured through `src/WeatherApi/appsettings.json` and standard ASP.NET Core configuration. Tests start the actual host on an ephemeral loopback port and do not call external services.
