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
