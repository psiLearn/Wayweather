import L from "leaflet";

let map;
let routeLayer;
let pointAdded;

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
  window.setTimeout(() => map.invalidateSize(), 0);
}

export function updateRoute(coordinates) {
  if (!map || !routeLayer) return;
  routeLayer.clearLayers();
  if (coordinates.length === 0) return;

  const points = coordinates.map(([longitude, latitude]) => [latitude, longitude]);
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
  if (points.length > 1) map.fitBounds(points, { padding: [32, 32], maxZoom: 15 });
}
