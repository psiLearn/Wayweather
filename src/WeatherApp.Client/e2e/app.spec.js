import { expect, test } from "@playwright/test";

const forecast = {
  id: "b2819d61-2284-4a4e-a279-0e895a72804b",
  totalDistanceKm: 4.2,
  durationSeconds: 3024,
  metadata: {
    provider: "Open-Meteo",
    model: "gfs_global",
    attribution: ["Weather data provider"]
  },
  resultUrl: "/api/v1/route-forecasts/b2819d61-2284-4a4e-a279-0e895a72804b",
  meteogramUrl: "/api/v1/route-forecasts/b2819d61-2284-4a4e-a279-0e895a72804b/meteogram.svg"
};

const chart = '<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 600 180"><rect width="600" height="180" fill="#fff"/><text x="20" y="40">Weather along the way</text></svg>';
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

test("draws a route, submits it and displays its meteogram in both themes", async ({ page }) => {
  let submitted;
  await mockTiles(page);
  await page.route("**/api/v1/route-forecasts", async (route) => {
    submitted = route.request().postDataJSON();
    await route.fulfill({ status: 201, contentType: "application/json", body: JSON.stringify(forecast) });
  });
  await page.route("**/meteogram.svg", (route) =>
    route.fulfill({ status: 200, contentType: "image/svg+xml", body: chart }));

  await page.goto("/");
  await addTwoRoutePoints(page);
  await page.getByLabel("Departure date & time").fill("2026-10-20T21:30");
  await page.getByLabel("Time zone").selectOption("utc");
  await page.getByLabel("Average speed").fill("4.5");
  await page.getByRole("button", { name: "Switch to dark theme" }).click();
  await expect(page.locator("html")).toHaveAttribute("data-theme", "dark");
  await page.getByRole("button", { name: /Get route forecast/ }).click();

  await expect(page.getByRole("heading", { name: "Weather along your route" })).toBeVisible();
  await expect(page.getByRole("link", { name: "View JSON" })).toHaveAttribute("href", /api\/v1\/route-forecasts/);
  await expect(page.locator(".meteogram")).toBeVisible();
  await expect.poll(() => page.locator(".meteogram").evaluate((image) => image.complete && image.naturalWidth > 0)).toBe(true);
  expect(submitted.path.type).toBe("LineString");
  expect(submitted.path.coordinates).toHaveLength(2);
  expect(submitted.path.coordinates.every((point) => Array.isArray(point) && point.length === 2)).toBe(true);
  expect(submitted.departureTime).toBe("2026-10-20T21:30:00Z");
  expect(submitted.averageSpeedKmh).toBe(4.5);

  await page.getByRole("button", { name: "Switch to light theme" }).click();
  await expect(page.locator("html")).toHaveAttribute("data-theme", "light");
  await page.reload();
  await expect(page.locator("html")).toHaveAttribute("data-theme", "light");
});

test("keyboard users can add a route point at the map center", async ({ page }) => {
  await mockTiles(page);
  await page.goto("/");
  const map = page.locator("#route-map");
  await map.focus();
  await page.keyboard.press("Enter");
  await expect(page.getByRole("list", { name: "Route points in travel order" }).getByRole("listitem")).toHaveCount(1);
});

test("undo removes the most recently added route point", async ({ page }) => {
  await mockTiles(page);
  await page.goto("/");
  await addTwoRoutePoints(page);
  const routePoints = page.getByRole("list", { name: "Route points in travel order" }).getByRole("listitem");
  const firstPoint = await routePoints.nth(0).innerText();
  const lastPoint = await routePoints.nth(1).innerText();
  expect(lastPoint).not.toBe(firstPoint);

  await page.getByRole("button", { name: "Undo" }).click();

  await expect(routePoints).toHaveCount(1);
  await expect(routePoints.nth(0)).toHaveText(firstPoint);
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
  await expect.poll(() => page.locator(".meteogram").evaluate((image) => image.complete && image.naturalWidth > 0)).toBe(true);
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
  await page.getByLabel("Average speed").fill("101");
  await expect(page.getByRole("status")).toContainText("0.1 to 100 km/h");
  await expect(page.getByRole("button", { name: /Get route forecast/ })).toBeDisabled();
  await page.getByLabel("Average speed").fill("5");
  await page.getByRole("button", { name: /Get route forecast/ }).click();
  await expect(page.getByRole("alert")).toContainText("Forecast coverage is unavailable.");
  await expect(page.getByRole("button", { name: "Retry forecast" })).toBeEnabled();
  await page.getByRole("button", { name: "Retry forecast" }).click();
  await expect.poll(() => requestCount).toBe(2);
  await expect(page.getByRole("alert")).toContainText("Forecast coverage is unavailable.");
});
