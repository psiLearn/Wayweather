import assert from "node:assert/strict";
import test from "node:test";
import { createForecast } from "../src/api.js";
import { apiBaseUrl, initializeTheme, localUtcOffsetMinutes, setTheme } from "../src/browser.js";

test("forecast submission sends GeoJSON and maps the API response URLs", async () => {
  let sentUrl;
  let sentRequest;
  globalThis.fetch = async (url, request) => {
    sentUrl = url;
    sentRequest = request;
    return {
      ok: true,
      json: async () => ({
        id: "b2819d61-2284-4a4e-a279-0e895a72804b",
        totalDistanceKm: 12.5,
        durationSeconds: 9000,
        metadata: { provider: "Open-Meteo", model: "gfs_global", attribution: ["Weather source"] },
        resultUrl: "/api/v1/route-forecasts/b2819d61-2284-4a4e-a279-0e895a72804b",
        meteogramUrl: "/api/v1/route-forecasts/b2819d61-2284-4a4e-a279-0e895a72804b/meteogram.svg",
        startMeteogramUrl: "/api/v1/route-forecasts/b2819d61-2284-4a4e-a279-0e895a72804b/start-meteogram.svg",
        destinationMeteogramUrl: "/api/v1/route-forecasts/b2819d61-2284-4a4e-a279-0e895a72804b/destination-meteogram.svg"
      })
    };
  };

  const result = await createForecast(
    "http://localhost:5080",
    [new Float64Array([13.405, 52.52]), new Float64Array([13.406, 52.521])],
    "2026-10-20T19:30:00Z",
    5,
    true,
    91
  );

  assert.equal(sentUrl, "http://localhost:5080/api/v1/route-forecasts");
  assert.equal(sentRequest.method, "POST");
  assert.equal(sentRequest.headers["Content-Type"], "application/json");
  assert.deepEqual(JSON.parse(sentRequest.body), {
    path: { type: "LineString", coordinates: [[13.405, 52.52], [13.406, 52.521]] },
    departureTime: "2026-10-20T19:30:00Z",
    averageSpeedKmh: 5,
    includeVerticalProfile: true,
    sampleCount: 91
  });
  assert.equal(result.TotalDistanceKm, 12.5);
  assert.equal(result.Model, "gfs_global");
  assert.deepEqual(result.Attribution, ["Weather source"]);
  assert.equal(result.ResultUrl, "http://localhost:5080/api/v1/route-forecasts/b2819d61-2284-4a4e-a279-0e895a72804b");
  assert.equal(result.MeteogramUrl, "http://localhost:5080/api/v1/route-forecasts/b2819d61-2284-4a4e-a279-0e895a72804b/meteogram.svg");
  assert.equal(result.StartMeteogramUrl, "http://localhost:5080/api/v1/route-forecasts/b2819d61-2284-4a4e-a279-0e895a72804b/start-meteogram.svg");
  assert.equal(result.DestinationMeteogramUrl, "http://localhost:5080/api/v1/route-forecasts/b2819d61-2284-4a4e-a279-0e895a72804b/destination-meteogram.svg");
});

test("forecast submission surfaces API validation details", async () => {
  globalThis.fetch = async () => ({
    ok: false,
    status: 422,
    json: async () => ({
      title: "Request validation failed",
      detail: "One or more route fields are invalid.",
      errors: { averageSpeedKmh: ["A positive speed is required."] }
    })
  });
  await assert.rejects(
    createForecast("", [[13.405, 52.52]], "2026-10-20T19:30:00Z", 0, false),
    /One or more route fields are invalid.*A positive speed is required/
  );
});

test("theme follows system preference until the user stores a choice", () => {
  const storage = new Map();
  globalThis.localStorage = {
    getItem: (key) => storage.get(key) ?? null,
    setItem: (key, value) => storage.set(key, value)
  };
  globalThis.document = { documentElement: { dataset: {} } };
  globalThis.window = {
    matchMedia: () => ({ matches: true }),
    location: { port: "5173", origin: "http://localhost:5173" }
  };

  assert.equal(initializeTheme(), "dark");
  assert.equal(document.documentElement.dataset.theme, "dark");
  setTheme("light");
  assert.equal(storage.get("wayweather-theme"), "light");
  assert.equal(document.documentElement.dataset.theme, "light");
  assert.equal(initializeTheme(), "light");
});

test("departure input uses the browser offset at the selected date", () => {
  process.env.TZ = "Europe/Berlin";
  assert.equal(localUtcOffsetMinutes("2026-10-20T21:30"), 120);
  assert.equal(localUtcOffsetMinutes("2026-01-20T21:30"), 60);
});

test("API URL defaults to local development API and supports same-origin deployment", () => {
  globalThis.window = { location: { port: "5173", origin: "http://localhost:5173" } };
  assert.equal(apiBaseUrl(), "http://localhost:5080");
  globalThis.window.location.port = "";
  assert.equal(apiBaseUrl(), "");
  globalThis.window.WEATHER_API_BASE = "https://api.example.test";
  assert.equal(apiBaseUrl(), "https://api.example.test");
});
