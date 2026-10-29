import L from "leaflet";

let map;
let routeLayer;
let pointAdded;
let previousRouteCoordinates = [];
let viewportPositioned = false;
let currentPositionMarker;

function showCurrentPosition(latitude, longitude) {
  if (currentPositionMarker) currentPositionMarker.remove();
  currentPositionMarker = L.circleMarker([latitude, longitude], {
    radius: 8,
    color: "#ffffff",
    weight: 3,
    fillColor: "#1688ff",
    fillOpacity: 1,
    bubblingMouseEvents: false
  }).addTo(map);
  currentPositionMarker.bindTooltip("Your current position");
}

export function mountMap(onPointAdded) {
  pointAdded = onPointAdded;
  if (map) return;

  map = L.map("route-map", { scrollWheelZoom: false }).setView([52.52, 13.405], 12);
  const container = map.getContainer();
  container.tabIndex = 0;
  container.addEventListener("keydown", (event) => {
    if (event.target === container && event.key === "Enter") {
      event.preventDefault();
      const center = map.getCenter();
      pointAdded(center.lat, center.lng);
    }
  });
  L.tileLayer("https://{s}.tile.openstreetmap.org/{z}/{x}/{y}.png", {
    maxZoom: 19,
    attribution: '&copy; <a href="https://www.openstreetmap.org/copyright">OpenStreetMap contributors</a>'
  }).addTo(map);
  map.on("click", (event) => pointAdded(event.latlng.lat, event.latlng.lng));
  routeLayer = L.layerGroup().addTo(map);
  previousRouteCoordinates = [];
  viewportPositioned = false;
  map.on("dragend zoomend", () => { viewportPositioned = true; });
  map.on("moveend", () => { viewportPositioned = true; });
  const refreshMapSize = () => window.setTimeout(() => map.invalidateSize(), 100);
  document.addEventListener("fullscreenchange", refreshMapSize);
  window.addEventListener("wayweatherfullscreenchange", refreshMapSize);
  window.setTimeout(() => map.invalidateSize(), 0);
  if (navigator.geolocation) {
    navigator.geolocation.getCurrentPosition(
      ({ coords }) => {
        if (!map || !routeLayer || routeLayer.getLayers().length > 0) return;
        showCurrentPosition(coords.latitude, coords.longitude);
        map.setView([coords.latitude, coords.longitude], 13);
        onPointAdded(coords.latitude, coords.longitude);
      },
      () => { /* Keep the default map view when the browser cannot provide a location. */ },
      { enableHighAccuracy: false, timeout: 8000, maximumAge: 300000 }
    );
  }
}

export function updateRoute(coordinates) {
  if (!map || !routeLayer) return;
  routeLayer.clearLayers();
  if (coordinates.length === 0) {
    previousRouteCoordinates = [];
    viewportPositioned = false;
    map.setView([52.52, 13.405], 12);
    return;
  }

  const points = coordinates.map(([longitude, latitude]) => [latitude, longitude]);
  const sameRoute = previousRouteCoordinates.length === coordinates.length
    && previousRouteCoordinates.every((point, index) => point[0] === coordinates[index][0] && point[1] === coordinates[index][1]);
  L.polyline(points, { color: "#167d73", weight: 4, opacity: 0.9 }).addTo(routeLayer);
  points.forEach(([latitude, longitude], index) => {
    const icon = L.divIcon({
      className: "route-marker",
      html: "<span>" + (index + 1) + "</span>",
      iconSize: [28, 28],
      iconAnchor: [14, 14]
    });
    L.marker([latitude, longitude], { icon, keyboard: true, title: "Route point " + (index + 1) }).addTo(routeLayer);
  });
  // Keep the current viewport while editing a route. Center a newly loaded route
  // once; subsequent edits must not undo the user's pan or zoom.
  if (points.length > 1 && !sameRoute && previousRouteCoordinates.length === 0 && !viewportPositioned) {
    map.fitBounds(points, { padding: [32, 32], maxZoom: 15 });
  }
  previousRouteCoordinates = coordinates.map((point) => Array.from(point));
}

export function locateMap() {
  if (!navigator.geolocation) return Promise.reject(new Error("This browser does not provide location access."));
  return new Promise((resolve, reject) => {
    navigator.geolocation.getCurrentPosition(
      ({ coords }) => {
        if (!map) {
          reject(new Error("The map is not ready yet."));
          return;
        }
        showCurrentPosition(coords.latitude, coords.longitude);
        map.setView([coords.latitude, coords.longitude], 13);
        resolve();
      },
      (error) => {
        const message = error.code === error.PERMISSION_DENIED
          ? "Location permission is blocked by your browser. Allow it in this site's settings (click the location or lock icon), then press My location again."
          : "Your current position is unavailable. Try again or check your device location settings.";
        reject(new Error(message));
      },
      { enableHighAccuracy: false, timeout: 8000, maximumAge: 300000 }
    );
  });
}

export function importRouteFile(input) {
  const file = input.files && input.files[0];
  if (!file) return Promise.reject(new Error("Choose a route file to import."));
  if (file.size > 5 * 1024 * 1024) return Promise.reject(new Error("Route files must be smaller than 5 MB."));
  return new Promise((resolve, reject) => {
    const reader = new FileReader();
    reader.onload = () => {
      try {
        const text = String(reader.result || "");
        const extension = file.name.toLowerCase().split(".").pop();
        let coordinates;
        if (extension === "gpx") {
          const document = new DOMParser().parseFromString(text, "application/xml");
          if (document.querySelector("parsererror")) throw new Error("The GPX file is not valid XML.");
          const trackPoints = Array.from(document.querySelectorAll("trkpt"));
          const routePoints = Array.from(document.querySelectorAll("rtept"));
          const waypoints = Array.from(document.querySelectorAll("wpt"));
          coordinates = (trackPoints.length ? trackPoints : routePoints.length ? routePoints : waypoints)
            .map((point) => [Number(point.getAttribute("lon")), Number(point.getAttribute("lat"))]);
        } else if (extension === "json" || extension === "geojson") {
          const geojson = JSON.parse(text);
          const line = geojson.type === "Feature" ? geojson.geometry : geojson;
          if (!line || line.type !== "LineString" || !Array.isArray(line.coordinates)) {
            throw new Error("Choose a GeoJSON LineString or a GPX track/route.");
          }
          coordinates = line.coordinates;
        } else {
          throw new Error("Choose a .gpx, .geojson, or .json route file.");
        }
        if (coordinates.length < 2 || coordinates.length > 10000 || coordinates.some((point) => !Array.isArray(point)
          || point.length < 2 || !Number.isFinite(point[0]) || !Number.isFinite(point[1])
          || Math.abs(point[0]) > 180 || Math.abs(point[1]) > 90)) {
          throw new Error("The route must contain 2 to 10,000 valid [longitude, latitude] points.");
        }
        resolve(coordinates.map(([longitude, latitude]) => [longitude, latitude]));
      } catch (error) {
        reject(error instanceof Error ? error : new Error("Could not import this route file."));
      } finally {
        input.value = "";
      }
    };
    reader.onerror = () => reject(new Error("Could not read this route file."));
    reader.readAsText(file);
  });
}

export function saveGeoJsonRoute(coordinates) {
  const route = {
    type: "Feature",
    properties: { name: "Wayweather route" },
    geometry: { type: "LineString", coordinates: coordinates.map((position) => Array.from(position)) }
  };
  const blob = new Blob([JSON.stringify(route, null, 2)], { type: "application/geo+json" });
  const url = URL.createObjectURL(blob);
  const link = document.createElement("a");
  link.href = url;
  link.download = "wayweather-route.geojson";
  link.click();
  URL.revokeObjectURL(url);
}
