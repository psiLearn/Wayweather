export async function createForecast(apiBaseUrl, coordinates, departureTime, averageSpeedKmh, includeVerticalProfile, sampleCount) {
  const apiRoot = apiBaseUrl.replace(/\/$/, "");
  const response = await fetch(apiRoot + "/api/v1/route-forecasts", {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify({
      path: {
        type: "LineString",
        coordinates: coordinates.map((position) => Array.from(position))
      },
      departureTime,
      averageSpeedKmh,
      includeVerticalProfile,
      sampleCount
    })
  });

  if (!response.ok) {
    let problem;
    try {
      problem = await response.json();
    } catch {
      throw new Error("Forecast request failed with HTTP " + response.status + ".");
    }

    const fieldErrors = Object.values(problem.errors ?? {}).flat().join(" ");
    throw new Error([problem.detail ?? problem.title, fieldErrors].filter(Boolean).join(" "));
  }

  const forecast = await response.json();
  const absoluteApiUrl = (path) => new URL(path, (apiRoot || window.location.origin) + "/").toString();
  return {
    Id: forecast.id,
    TotalDistanceKm: forecast.totalDistanceKm,
    DurationSeconds: forecast.durationSeconds,
    Provider: forecast.metadata.provider,
    Model: forecast.metadata.model,
    Attribution: (forecast.metadata.attribution ?? []).join(", "),
    ResultUrl: absoluteApiUrl(forecast.resultUrl),
    MeteogramUrl: absoluteApiUrl(forecast.meteogramUrl),
    StartMeteogramUrl: absoluteApiUrl(forecast.startMeteogramUrl),
    DestinationMeteogramUrl: absoluteApiUrl(forecast.destinationMeteogramUrl)
  };
}
