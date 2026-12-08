import { expect, test } from "@playwright/test";

const forecast = {
  id: "b2819d61-2284-4a4e-a279-0e895a72804b",
  totalDistanceKm: 4.2,
  durationSeconds: 3024,
  metadata: {
    provider: "Open-Meteo",
    model: "gfs_global",
    attribution: [
      "Open-Meteo", "NOAA GFS", "Copernicus DEM", "ECMWF Open Data", "IFS",
      "GEFS precipitation probability", "DWD ICON Seamless", "CC-BY-4.0", "Weather model: custom"
    ]
  },
  resultUrl: "/api/v1/route-forecasts/b2819d61-2284-4a4e-a279-0e895a72804b",
  meteogramUrl: "/api/v1/route-forecasts/b2819d61-2284-4a4e-a279-0e895a72804b/meteogram.svg",
  startMeteogramUrl: "/api/v1/route-forecasts/b2819d61-2284-4a4e-a279-0e895a72804b/start-meteogram.svg",
  destinationMeteogramUrl: "/api/v1/route-forecasts/b2819d61-2284-4a4e-a279-0e895a72804b/destination-meteogram.svg"
};

const chart = '<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 600 180"><rect width="600" height="180" fill="#fff"/><text x="20" y="40">Weather along the way</text></svg>';
const locationChart = '<svg xmlns="http://www.w3.org/2000/svg" width="900" height="1200" viewBox="0 0 1100 1140"><rect width="1100" height="1140" fill="#fff"/><text x="20" y="40">Location atmospheric forecast</text></svg>';
const transparentTile = Buffer.from(
  "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+/lXcAAAAASUVORK5CYII=",
  "base64"
);

async function mockTiles(page) {
  await page.route("https://**.tile.openstreetmap.org/**", (route) =>
    route.fulfill({ status: 200, contentType: "image/png", body: transparentTile }));
}

async function addTwoRoutePoints(page) {
  const map = await page.locator("#route-map").boundingBox();
  await page.mouse.click(map.x + 100, map.y + 100);
  await page.mouse.click(map.x + 235, map.y + 175);
  await expect(page.getByRole("list", { name: "Route points in travel order" }).getByRole("listitem")).toHaveCount(2);
}

async function routeMarkersInsideMap(page) {
  const map = await page.locator("#route-map").boundingBox();
  const markers = await page.locator("#route-map .leaflet-marker-icon").evaluateAll((elements) =>
    elements.map((element) => {
      const bounds = element.getBoundingClientRect();
      return { left: bounds.left, right: bounds.right, top: bounds.top, bottom: bounds.bottom };
    }));
  return markers.length >= 2 && markers.every((marker) =>
    marker.left >= map.x && marker.right <= map.x + map.width &&
    marker.top >= map.y && marker.bottom <= map.y + map.height);
}

async function expectRouteMarkersInsideMap(page) {
  await expect.poll(() => routeMarkersInsideMap(page)).toBe(true);
}

test("draws a route, submits it and displays its meteogram in both themes", async ({ page }) => {
  let submitted;
  await mockTiles(page);
  await page.route("**/api/v1/route-forecasts", async (route) => {
    submitted = route.request().postDataJSON();
    await route.fulfill({ status: 201, contentType: "application/json", body: JSON.stringify(forecast) });
  });
  await page.route("**/meteogram.svg", (route) =>
    route.fulfill({ status: 200, contentType: "image/svg+xml", body: chart }));
  await page.route("**/*-meteogram.svg", (route) =>
    route.fulfill({ status: 200, contentType: "image/svg+xml", body: chart }));

  await page.goto("/");
  await expect(page.getByRole("checkbox", { name: /Include atmospheric profile/ })).toBeChecked();
  await addTwoRoutePoints(page);
  const routePoints = page.getByRole("list", { name: "Route points in travel order" }).getByRole("listitem");
  const originalPoints = await routePoints.allInnerTexts();
  const routePath = page.locator("#route-map path.route-path");
  await page.getByRole("button", { name: "Reverse route direction" }).click();
  await expect(routePoints.nth(0)).toHaveText(originalPoints[1]);
  await expect(routePoints.nth(1)).toHaveText(originalPoints[0]);
  await page.getByLabel("Departure date & time").fill("2026-10-20T21:30");
  await page.getByLabel("Time zone").selectOption("utc");
  await page.getByLabel("Average speed").fill("4.5");
  const lightRouteColor = await routePath.evaluate((path) => getComputedStyle(path).stroke);
  await page.getByRole("button", { name: "Switch to dark theme" }).click();
  await expect(page.locator("html")).toHaveAttribute("data-theme", "dark");
  await expect.poll(() => routePath.evaluate((path) => getComputedStyle(path).stroke)).not.toBe(lightRouteColor);
  await page.getByRole("button", { name: /Get route forecast/ }).click();

  await expect(page.getByRole("heading", { name: "Weather along your route" })).toBeVisible();
  await expect(page.getByRole("link", { name: "View JSON" })).toHaveAttribute("href", /api\/v1\/route-forecasts/);
  await expect(page.getByRole("link", { name: "Open-Meteo", exact: true }))
    .toHaveAttribute("href", "https://open-meteo.com/");
  await expect(page.getByRole("link", { name: "NOAA GFS", exact: true }))
    .toHaveAttribute("href", "https://nomads.ncep.noaa.gov/");
  await expect(page.getByRole("link", { name: "Copernicus DEM", exact: true }))
    .toHaveAttribute("href", /dataspace\.copernicus\.eu/);
  await expect(page.getByRole("link", { name: "ECMWF Open Data", exact: true }))
    .toHaveAttribute("href", /ecmwf\.int/);
  await expect(page.getByRole("link", { name: "IFS", exact: true }))
    .toHaveAttribute("href", /ecmwf\.int/);
  await expect(page.getByRole("link", { name: "GEFS precipitation probability", exact: true }))
    .toHaveAttribute("href", "https://nomads.ncep.noaa.gov/");
  await expect(page.getByRole("link", { name: "DWD ICON Seamless", exact: true }))
    .toHaveAttribute("href", /open-meteo\.com\/en\/docs\/dwd-api/);
  await expect(page.getByRole("link", { name: "CC-BY-4.0", exact: true }))
    .toHaveAttribute("href", "https://creativecommons.org/licenses/by/4.0/");
  await expect(page.getByText("Weather model: custom", { exact: true })).toBeVisible();
  await expect(page.getByRole("link", { name: "Weather model: custom", exact: true })).toHaveCount(0);
  expect(await page.locator(".point-meteograms").evaluate((element) =>
    getComputedStyle(element).gridTemplateColumns.split(" ").length)).toBe(1);
  await expect(page.locator(".route-meteogram")).toBeVisible();
  await expect(page.getByRole("heading", { name: "Start location" })).toBeVisible();
  await expect(page.getByRole("heading", { name: "Destination" })).toBeVisible();
  await expect(page.locator(".point-meteogram")).toHaveCount(2);
  await expect.poll(() => page.locator(".route-meteogram").evaluate((image) => image.complete && image.naturalWidth > 0)).toBe(true);
  expect(submitted.path.type).toBe("LineString");
  expect(submitted.path.coordinates).toHaveLength(2);
  expect(submitted.path.coordinates.every((point) => Array.isArray(point) && point.length === 2)).toBe(true);
  for (const [index, label] of [originalPoints[1], originalPoints[0]].entries()) {
    const [latitude, longitude] = label.split(", ").map(Number);
    expect(submitted.path.coordinates[index][0]).toBeCloseTo(longitude, 4);
    expect(submitted.path.coordinates[index][1]).toBeCloseTo(latitude, 4);
  }
  expect(submitted.departureTime).toBe("2026-10-20T21:30:00Z");
  expect(submitted.averageSpeedKmh).toBe(4.5);
  expect(submitted.includeVerticalProfile).toBe(true);
  expect(submitted.sampleCount).toBe(91);
  await expect(page.locator(".route-length strong")).toContainText("km");

  await page.getByRole("button", { name: "Switch to light theme" }).click();
  await expect(page.locator("html")).toHaveAttribute("data-theme", "light");
  await page.reload();
  await expect(page.locator("html")).toHaveAttribute("data-theme", "light");
});

test("location meteogram page submits its controls and displays the SVG", async ({ page }) => {
  let imageRequest;
  await page.route("**/api/v1/meteogram.svg**", async (route) => {
    imageRequest = route.request().url();
    await new Promise((resolve) => setTimeout(resolve, 500));
    await route.fulfill({ status: 200, contentType: "image/svg+xml", body: locationChart });
  });

  await page.goto("/meteogram");
  await expect(page.getByRole("heading", { name: "Weather at a place." })).toBeVisible();
  await expect(page.getByLabel("Latitude")).toHaveValue("59.566");
  await expect(page.getByLabel("Longitude")).toHaveValue("10.876");
  await expect(page.getByLabel("Chart width")).toHaveValue("900");
  await expect(page.getByLabel("Chart height")).toHaveValue("1200");

  await page.getByLabel("Latitude").fill("47.421");
  await page.getByLabel("Longitude").fill("10.985");
  await page.getByLabel("Chart width").fill("720");
  await page.getByLabel("Chart height").fill("480");
  await page.getByLabel("Start time (UTC)").fill("2026-10-20T21:30");
  await page.getByRole("button", { name: "Get meteogram" }).click();

  await expect(page.getByRole("heading", { name: "Location meteogram" })).toBeVisible();
  await expect(page.getByRole("status")).toHaveText("Loading the surface forecast and atmospheric profile…");
  const image = page.getByRole("img", { name: "Weather meteogram for the selected location" });
  await expect(image).toBeVisible();
  await expect.poll(() => image.evaluate((element) => element.complete && element.naturalWidth > 0)).toBe(true);
  await expect.poll(() => image.evaluate((element) => element.naturalHeight)).toBe(1200);
  await expect(image).toHaveCSS("min-height", "520px");
  await expect(page.getByRole("status")).toBeHidden();
  const requestUrl = new URL(imageRequest);
  expect(requestUrl.pathname).toBe("/api/v1/meteogram.svg");
  expect(requestUrl.searchParams.get("latitude")).toBe("47.421");
  expect(requestUrl.searchParams.get("longitude")).toBe("10.985");
  expect(requestUrl.searchParams.get("width")).toBe("720");
  expect(requestUrl.searchParams.get("height")).toBe("480");
  expect(requestUrl.searchParams.get("startTime")).toBe("2026-10-20T21:30");

  await page.getByRole("link", { name: "Route planner" }).click();
  await expect(page.getByRole("heading", { name: /See the weather/ })).toBeVisible();
});

test("imports GPX routes, reports their length, and saves and reloads GeoJSON", async ({ page }, testInfo) => {
  await mockTiles(page);
  await page.goto("/");
  await expect(page.getByLabel("Import route file")).toBeVisible();
  await page.locator("#route-file").setInputFiles({
    name: "test-route.gpx",
    mimeType: "application/gpx+xml",
    buffer: Buffer.from(`<?xml version="1.0"?><gpx><trk><trkseg><trkpt lat="40.7128" lon="-74.0060"/><trkpt lat="40.7228" lon="-73.9960"/></trkseg></trk></gpx>`)
  });
  const points = page.getByRole("list", { name: "Route points in travel order" }).getByRole("listitem");
  await expect(points).toHaveCount(2);
  await expect(page.locator(".route-length strong")).toContainText("km");
  await expectRouteMarkersInsideMap(page);

  const mapBounds = await page.locator("#route-map").boundingBox();
  await page.mouse.move(mapBounds.x + mapBounds.width / 2, mapBounds.y + mapBounds.height / 2);
  await page.mouse.wheel(0, -900);
  await page.mouse.move(mapBounds.x + mapBounds.width / 2, mapBounds.y + mapBounds.height / 2);
  await page.mouse.down();
  await page.mouse.move(mapBounds.x + mapBounds.width / 2 + 260, mapBounds.y + mapBounds.height / 2 + 100, { steps: 5 });
  await page.mouse.up();
  await expect(points).toHaveCount(2);
  await expect.poll(() => routeMarkersInsideMap(page)).toBe(false);
  await page.getByRole("button", { name: "Fit route on map" }).click();
  await expectRouteMarkersInsideMap(page);

  const download = page.waitForEvent("download");
  await page.getByRole("button", { name: "Save" }).click();
  const savedRoute = await download;
  expect(savedRoute.suggestedFilename()).toBe("wayweather-route.geojson");
  const savedRoutePath = testInfo.outputPath(savedRoute.suggestedFilename());
  await savedRoute.saveAs(savedRoutePath);
  await page.getByRole("button", { name: "Clear" }).click();
  await page.locator("#route-file").setInputFiles(savedRoutePath);
  await expect(points).toHaveCount(2);
  await expect(points.nth(0)).toContainText("40.71280, -74.00600");
  await expectRouteMarkersInsideMap(page);
});

test("imports a GeoJSON LineString", async ({ page }) => {
  await mockTiles(page);
  await page.goto("/");
  await page.locator("#route-file").setInputFiles({
    name: "route.geojson",
    mimeType: "application/geo+json",
    buffer: Buffer.from(JSON.stringify({ type: "LineString", coordinates: [[13.405, 52.52], [13.415, 52.53]] }))
  });
  await expect(page.getByRole("list", { name: "Route points in travel order" }).getByRole("listitem")).toHaveCount(2);
});

test("map and meteogram controls enter and exit fullscreen", async ({ page }) => {
  await mockTiles(page);
  await page.route("**/api/v1/route-forecasts", (route) =>
    route.fulfill({ status: 201, contentType: "application/json", body: JSON.stringify(forecast) }));
  await page.route("**/meteogram.svg", (route) =>
    route.fulfill({ status: 200, contentType: "image/svg+xml", body: chart }));
  await page.route("**/*-meteogram.svg", (route) =>
    route.fulfill({ status: 200, contentType: "image/svg+xml", body: chart }));

  await page.goto("/");
  expect(await page.locator("body").evaluate((body) => getComputedStyle(body).fontFamily))
    .toBe("Arial, Helvetica, sans-serif");
  const mapFullscreenButton = page.getByRole("button", { name: "Toggle map fullscreen" });
  await mapFullscreenButton.click();
  await expect.poll(() => page.evaluate(() => document.fullscreenElement?.id ?? "")).toBe("map-card");
  const viewport = page.viewportSize();
  const mapBounds = await page.locator("#map-card").boundingBox();
  expect(mapBounds.width).toBeGreaterThanOrEqual(viewport.width);
  expect(mapBounds.height).toBeGreaterThanOrEqual(viewport.height);
  await mapFullscreenButton.click();
  await expect.poll(() => page.evaluate(() => document.fullscreenElement?.id ?? "")).toBe("");

  await addTwoRoutePoints(page);
  await page.getByRole("button", { name: /Get route forecast/ }).click();
  await expect(page.locator(".route-meteogram")).toBeVisible();
  const chartFullscreenButton = page.getByRole("button", { name: "Toggle meteogram fullscreen" });
  await chartFullscreenButton.click();
  await expect.poll(() => page.evaluate(() => document.fullscreenElement?.id ?? "")).toBe("meteogram-viewer");
  const chartBounds = await page.locator("#meteogram-viewer").boundingBox();
  expect(chartBounds.width).toBeGreaterThanOrEqual(viewport.width);
  expect(chartBounds.height).toBeGreaterThanOrEqual(viewport.height);
  await chartFullscreenButton.click();
  await expect.poll(() => page.evaluate(() => document.fullscreenElement?.id ?? "")).toBe("");

  for (const viewerId of ["start-meteogram-viewer", "destination-meteogram-viewer"]) {
    const pointFullscreenButton = page.locator(`#${viewerId}`).getByRole("button", { name: /Toggle .* meteogram fullscreen/ });
    await pointFullscreenButton.click();
    await expect.poll(() => page.evaluate(() => document.fullscreenElement?.id ?? "")).toBe(viewerId);
    const pointBounds = await page.locator(`#${viewerId}`).boundingBox();
    expect(pointBounds.width).toBeGreaterThanOrEqual(viewport.width);
    expect(pointBounds.height).toBeGreaterThanOrEqual(viewport.height);
    await pointFullscreenButton.click();
    await expect.poll(() => page.evaluate(() => document.fullscreenElement?.id ?? "")).toBe("");
  }
});

test("layout fits phone, tablet, and desktop widths without horizontal overflow", async ({ page }) => {
  await mockTiles(page);
  await page.goto("/");
  for (const width of [375, 768, 1440]) {
    await page.setViewportSize({ width, height: 900 });
    const dimensions = await page.evaluate(() => ({
      viewport: document.documentElement.clientWidth,
      content: document.documentElement.scrollWidth
    }));
    expect(dimensions.content, `horizontal overflow at ${width}px`).toBeLessThanOrEqual(dimensions.viewport);
    if (width === 375) {
      await expect(page.locator(".map-action-symbol").first()).toHaveCSS("display", "flex");
      await expect(page.getByRole("button", { name: "Fit route on map" })).toHaveAccessibleName("Fit route on map");
    }
  }
});

test("keyboard users can add a route point at the map center", async ({ page }) => {
  await mockTiles(page);
  await page.goto("/");
  const reverseButton = page.getByRole("button", { name: "Reverse route direction" });
  await expect(reverseButton).toBeDisabled();
  const map = page.locator("#route-map");
  await map.focus();
  await page.keyboard.press("Enter");
  await expect(page.getByRole("list", { name: "Route points in travel order" }).getByRole("listitem")).toHaveCount(1);
  await expect(reverseButton).toBeDisabled();
});

test("starts the route at the browser's current position when available", async ({ page, context }) => {
  await context.grantPermissions(["geolocation"]);
  await context.setGeolocation({ latitude: 47.3769, longitude: 8.5417 });
  await mockTiles(page);
  await page.goto("/");

  const routePoints = page.getByRole("list", { name: "Route points in travel order" }).getByRole("listitem");
  await expect(routePoints).toHaveCount(1);
  await expect(routePoints.first()).toContainText("47.37690, 8.54170");
  await expect(page.locator(".route-marker")).toContainText("1");
});

test("keeps the default map usable when current location is denied", async ({ page, context }) => {
  await context.grantPermissions([]);
  await mockTiles(page);
  await page.goto("/");

  const routePoints = page.getByRole("list", { name: "Route points in travel order" }).getByRole("listitem");
  await expect(routePoints).toHaveCount(0);
  const map = await page.locator("#route-map").boundingBox();
  await page.mouse.click(map.x + 100, map.y + 100);
  await expect(routePoints).toHaveCount(1);
});

test("undo removes the most recently added route point", async ({ page }) => {
  await mockTiles(page);
  await page.goto("/");
  await addTwoRoutePoints(page);
  const routePoints = page.getByRole("list", { name: "Route points in travel order" }).getByRole("listitem");
  const mapMarkers = page.locator("#route-map .route-marker");
  const firstPoint = await routePoints.nth(0).innerText();
  const lastPoint = await routePoints.nth(1).innerText();
  expect(lastPoint).not.toBe(firstPoint);
  await expect(mapMarkers).toHaveCount(2);

  await page.getByRole("button", { name: "Undo" }).click();

  await expect(routePoints).toHaveCount(1);
  await expect(routePoints.nth(0)).toHaveText(firstPoint);
  await expect(mapMarkers).toHaveCount(1);
});

test("map controls stay aligned and above the map after zooming and dragging", async ({ page }) => {
  await mockTiles(page);
  await page.goto("/");
  await addTwoRoutePoints(page);

  const mapBounds = await page.locator("#route-map").boundingBox();
  const mapCenter = { x: mapBounds.x + mapBounds.width / 2, y: mapBounds.y + mapBounds.height / 2 };
  for (let index = 0; index < 3; index += 1) {
    await page.mouse.move(mapCenter.x, mapCenter.y);
    await page.mouse.wheel(0, -600);
  }
  for (let index = 0; index < 3; index += 1) {
    await page.mouse.move(mapCenter.x, mapCenter.y);
    await page.mouse.wheel(0, 600);
  }
  await page.mouse.move(mapCenter.x, mapCenter.y);
  await page.mouse.down();
  await page.mouse.move(mapCenter.x - 80, mapCenter.y + 50, { steps: 6 });
  await page.mouse.up();

  await expect(page.locator(".map-toolbar")).toBeVisible();
  await expect(page.locator(".route-length")).toBeVisible();
  await expect(page.locator(".map-hint")).toBeVisible();
  const controlStyles = await page.locator(".map-actions > button, .route-import-label .map-action").evaluateAll((controls) =>
    controls.map((control) => ({
      height: control.getBoundingClientRect().height,
      background: getComputedStyle(control).backgroundColor,
      border: getComputedStyle(control).borderColor
    })));
  expect(new Set(controlStyles.map((style) => style.height)).size).toBe(1);
  expect(new Set(controlStyles.map((style) => style.background)).size).toBe(1);
  expect(new Set(controlStyles.map((style) => style.border)).size).toBe(1);

  const viewportBeforeClear = await page.locator("#route-map .leaflet-map-pane").getAttribute("style");
  await page.getByRole("button", { name: "Clear" }).click();
  await expect(page.getByRole("list", { name: "Route points in travel order" }).getByRole("listitem")).toHaveCount(0);
  await expect(page.locator("#route-map .route-marker")).toHaveCount(0);
  await expect(page.locator("#route-map .leaflet-map-pane")).toHaveAttribute("style", viewportBeforeClear);
});

test("locks route and form edits while a forecast request is in flight", async ({ page }) => {
  let requestCount = 0;
  let finishRequest;
  await mockTiles(page);
  await page.route("**/api/v1/route-forecasts", async (route) => {
    requestCount += 1;
    await new Promise((resolve) => { finishRequest = resolve; });
    await route.fulfill({ status: 201, contentType: "application/json", body: JSON.stringify(forecast) });
  });
  await page.route("**/meteogram.svg", (route) =>
    route.fulfill({ status: 200, contentType: "image/svg+xml", body: chart }));
  await page.route("**/*-meteogram.svg", (route) =>
    route.fulfill({ status: 200, contentType: "image/svg+xml", body: chart }));

  await page.goto("/");
  await addTwoRoutePoints(page);
  await page.getByRole("button", { name: /Get route forecast/ }).click();
  await expect.poll(() => requestCount).toBe(1);
  await expect(page.getByLabel("Average speed")).toBeDisabled();
  await expect(page.getByLabel("Departure date & time")).toBeDisabled();
  await expect(page.getByRole("checkbox")).toBeDisabled();
  await expect(page.getByRole("button", { name: "Undo" })).toBeDisabled();
  await expect(page.getByRole("button", { name: "Clear" })).toBeDisabled();
  await expect(page.locator("#route-map")).toHaveAttribute("aria-disabled", "true");
  await expect(page.getByRole("button", { name: /Preparing/ })).toBeDisabled();
  expect(requestCount).toBe(1);

  finishRequest();
  await expect(page.getByRole("heading", { name: "Weather along your route" })).toBeVisible();
  expect(requestCount).toBe(1);
});

test("retries when the meteogram has expired or is unavailable", async ({ page }) => {
  let forecastRequests = 0;
  let chartRequests = 0;
  await mockTiles(page);
  await page.route("**/api/v1/route-forecasts", (route) => {
    forecastRequests += 1;
    const refreshedForecast = forecastRequests === 1
      ? forecast
      : {
          ...forecast,
          id: "fresh-forecast",
          resultUrl: "/api/v1/route-forecasts/fresh-forecast",
          meteogramUrl: "/api/v1/route-forecasts/fresh-forecast/meteogram.svg"
        };
    return route.fulfill({ status: 201, contentType: "application/json", body: JSON.stringify(refreshedForecast) });
  });
  await page.route("**/meteogram.svg", (route) => {
    chartRequests += 1;
    if (chartRequests === 1) {
      return route.fulfill({ status: 404, contentType: "application/problem+json", body: "{}" });
    }
    return route.fulfill({ status: 200, contentType: "image/svg+xml", body: chart });
  });
  await page.route("**/*-meteogram.svg", (route) =>
    route.fulfill({ status: 200, contentType: "image/svg+xml", body: chart }));

  await page.goto("/");
  await addTwoRoutePoints(page);
  await page.getByRole("button", { name: /Get route forecast/ }).click();
  await expect(page.getByRole("alert")).toContainText("The meteogram could not be loaded");
  expect(forecastRequests).toBe(1);
  expect(chartRequests).toBe(1);

  await page.getByRole("button", { name: "Retry forecast" }).click();
  await expect.poll(() => forecastRequests).toBe(2);
  await expect.poll(() => chartRequests).toBe(2);
  await expect(page.getByRole("heading", { name: "Weather along your route" })).toBeVisible();
  await expect.poll(() => page.locator(".route-meteogram").evaluate((image) => image.complete && image.naturalWidth > 0)).toBe(true);
});

test("shows API validation errors accessibly and allows retry", async ({ page }) => {
  let requestCount = 0;
  await mockTiles(page);
  await page.route("**/api/v1/route-forecasts", (route) => {
    requestCount += 1;
    return route.fulfill({
      status: 422,
      contentType: "application/problem+json",
      body: JSON.stringify({
        title: "Request validation failed",
        detail: "One or more route fields are invalid.",
        errors: { departureTime: ["Forecast coverage is unavailable."] }
      })
    });
  });

  await page.goto("/");
  await addTwoRoutePoints(page);
  await page.getByLabel("Average speed").fill("1001");
  await expect(page.locator(".validation-summary")).toContainText("0.1 to 1000 km/h");
  await expect(page.getByRole("button", { name: /Get route forecast/ })).toBeDisabled();
  await page.getByLabel("Average speed").fill("5");
  await page.getByRole("button", { name: /Get route forecast/ }).click();
  await expect(page.getByRole("alert")).toContainText("Forecast coverage is unavailable.");
  await expect(page.getByRole("button", { name: "Retry forecast" })).toBeEnabled();
  await page.getByRole("button", { name: "Retry forecast" }).click();
  await expect.poll(() => requestCount).toBe(2);
  await expect(page.getByRole("alert")).toContainText("Forecast coverage is unavailable.");
});
