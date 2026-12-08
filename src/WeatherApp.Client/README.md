# Wayweather client

This F# Fable/Elmish browser app draws a supplied route with a Leaflet map view implemented in F#. A small JavaScript adapter handles GPX/GeoJSON file parsing and downloads. The client submits routes to the Giraffe API and displays the returned SVG meteogram. The standalone location meteogram page accepts coordinates, chart dimensions, and a UTC start time.

## Run locally

For a containerized development environment, install Docker Desktop with its Linux container engine enabled, then run `docker compose up --build` from the repository root. The client compiles the F# app before starting Vite, then watches mounted source and generated modules for hot reload. Polling is enabled for Docker-mounted files. Open <http://localhost:5173>; the API is exposed at <http://localhost:5080>. Stop the services with `docker compose down`.

Install the .NET SDK configured by the repository's `global.json`, Node.js with npm, and Google Chrome (for the browser tests).

Start the API in one terminal from the repository root with dotnet run --project src/WeatherApi --urls http://localhost:5080.

Start the client in another terminal:

1. Change directory to src/WeatherApp.Client.
2. Run `npm install`.
3. Run `npm start` (Fable compiles the app before starting Vite and watches F# changes afterward).
4. Open <http://localhost:5173>.

Use **Location meteogram** in the navigation or open <http://localhost:5173/meteogram> to create a chart for one location. The page defaults are latitude `59.566`, longitude `10.876`, width `900`, height `1200`, and the current UTC time. The taller page default keeps the atmospheric cross-section readable; the API itself defaults to height `300` when the parameter is omitted.

The API development CORS policy allows the Vite client origins on port 5173. The API base URL defaults to http://localhost:5080 during Vite development.

## Configure and build

Set window.WEATHER_API_BASE in public/config.js to an absolute API origin when the UI and API use separate origins. Add that exact origin to the API's WeatherApi:AllowedOrigins configuration. For same-origin hosting, keep the value empty and configure the web server or reverse proxy to serve the Vite dist files and forward /api paths to Giraffe.

Run `npm test` for client adapter tests, `npm run test:e2e` for deterministic Chrome browser tests, and `npm run build` to compile the F# client with Fable and bundle it into `dist/`.

## Route and theme behavior

Click the map to add ordered route points, or focus the map and press Enter to add a point at its center. Scroll over the map to zoom in and out. **My location** places a blue current-position marker and centers the map when browser location access is available. Imported routes fit the map automatically; **Fit route** restores the full route after panning or zooming. Reverse swaps the route's travel direction before forecasting. Undo removes the most recent point; Clear removes the complete route. The map shows the estimated route length. Save downloads a GeoJSON Feature; Import accepts GPX tracks/routes and GeoJSON LineStrings/Features (2–10,000 points). Forecast requests ask the API for exactly 91 evenly spaced samples including both endpoints, so the meteogram's time/distance axis stays consistent regardless of route length. Terrain heights are requested at up to 100 evenly spaced positions and interpolated for any remaining route samples. The polyline uses the supplied geometry and is not snapped to a road or trail. Select a departure time, choose browser-local time or UTC, enter an average speed from 0.1 to 1000 km/h, and optionally request the atmospheric profile. Route and forecast inputs are locked while a request is in progress.

The atmospheric profile is requested by default and can be turned off before forecasting. When data is available, the meteogram shades humidity cells along a sky-blue-to-white-to-medium-gray transition (0%, 75%, and 100%) and overlays 20%, 40%, 60%, and 80% contours against a linear pressure axis, alongside temperature isotherms and height contours. If the optional pressure-level data is unavailable, the chart still shows the atmosphere panel with an availability message.

The layout adapts to phone, tablet, and desktop widths. Start and destination meteograms are stacked so each chart has the full available width. On phone-sized screens, map actions use symbols with accessible names and settings become a single column.

Local departures use the browser's IANA timezone and the UTC offset for the selected date, including daylight-saving changes. The request sends the normalized departure timestamp with a Z UTC suffix and GeoJSON coordinates in [longitude, latitude] order.

The color scheme initially follows the operating-system preference. The theme button switches between light and dark and persists the explicit choice in browser local storage. Standard OpenStreetMap tiles are filtered in dark mode; the map attribution control remains visible.

Use the **Map**, **Meteogram**, and each endpoint chart's **Fullscreen** control to maximize those views. The controls remain available while fullscreen; Escape also exits native browser fullscreen. Browsers without the Fullscreen API use a fixed full-window layout. The app and generated SVG use the same Arial/Helvetica system font stack so chart labels match the surrounding interface.

## External map service

Map tiles are requested from the OpenStreetMap tile service and attributed in the Leaflet map. Keep the visible attribution and follow the [OpenStreetMap tile usage policy](https://operations.osmfoundation.org/policies/tiles/). Weather and elevation source names link to their provider pages beside each forecast.

If browser location permission is available, the app starts the route at your current position and centers the map there. The **My location** control can recenter later and marks your position with a blue dot without adding a route point. If the browser blocks location access, allow it in the site settings and press **My location** again. Location is optional; when unavailable or denied, use the default map and add the first point manually.
