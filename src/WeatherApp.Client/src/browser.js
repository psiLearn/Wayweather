export function suggestedLocalDateTime() {
  const date = new Date(Date.now() + 2 * 60 * 60 * 1000);
  date.setMinutes(0, 0, 0);
  const pad = (value) => String(value).padStart(2, "0");
  return date.getFullYear() + "-" + pad(date.getMonth() + 1) + "-" + pad(date.getDate())
    + "T" + pad(date.getHours()) + ":" + pad(date.getMinutes());
}

export function localUtcOffsetMinutes(localDateTime) {
  return -new Date(localDateTime).getTimezoneOffset();
}

export function timeZoneName() {
  return Intl.DateTimeFormat().resolvedOptions().timeZone || "Local time";
}

export function initializeTheme() {
  const stored = localStorage.getItem("wayweather-theme");
  const theme = stored === "light" || stored === "dark"
    ? stored
    : (window.matchMedia("(prefers-color-scheme: dark)").matches ? "dark" : "light");
  document.documentElement.dataset.theme = theme;
  return theme;
}

export function setTheme(theme) {
  document.documentElement.dataset.theme = theme;
  localStorage.setItem("wayweather-theme", theme);
}

export function apiBaseUrl() {
  const configured = window.WEATHER_API_BASE;
  if (typeof configured === "string" && configured.trim()) return configured.trim();
  return window.location.port === "5173" ? "http://localhost:5080" : "";
}

export function currentPage() {
  return window.location.pathname.replace(/\/$/, "") || "/";
}

export function locationMeteogramValue(name) {
  const parameters = new URLSearchParams(window.location.search);
  const defaults = { latitude: "59.566", longitude: "10.876", width: "900", height: "1200" };
  if (parameters.has(name)) return parameters.get(name);
  if (name === "startTime") return new Date().toISOString().slice(0, 16);
  return defaults[name] ?? "";
}

export function hasLocationMeteogramRequest() {
  return new URLSearchParams(window.location.search).get("requested") === "1";
}

export function locationMeteogramUrl(baseUrl) {
  const apiRoot = baseUrl.replace(/\/$/, "");
  const url = new URL(apiRoot + "/api/v1/meteogram.svg", (apiRoot || window.location.origin) + "/");
  for (const name of ["latitude", "longitude", "width", "height", "startTime"]) {
    url.searchParams.set(name, locationMeteogramValue(name));
  }
  return url.toString();
}

export function showLocationMeteogramError() {
  hideLocationMeteogramLoading();
  const status = document.getElementById("location-meteogram-error");
  if (status) status.textContent = "The meteogram could not be loaded. Check the location and start time, then try again.";
}

export function hideLocationMeteogramLoading() {
  const status = document.getElementById("location-meteogram-loading");
  if (status) status.textContent = "";
}

export function currentPosition() {
  if (!navigator.geolocation) return Promise.resolve(null);
  return new Promise((resolve) => {
    navigator.geolocation.getCurrentPosition(
      ({ coords }) => resolve([coords.latitude, coords.longitude]),
      () => resolve(null),
      { enableHighAccuracy: false, timeout: 8000, maximumAge: 300000 }
    );
  });
}

export async function toggleFullscreen(elementId) {
  const element = document.getElementById(elementId);
  if (!element) return;

  const notifyLayoutChange = () => window.dispatchEvent(new Event("wayweatherfullscreenchange"));

  const isFullscreen = document.fullscreenElement === element;
  const isFallbackFullscreen = element.classList.contains("fullscreen-fallback");
  if (isFullscreen) {
    await document.exitFullscreen();
  } else if (isFallbackFullscreen) {
    element.classList.remove("fullscreen-fallback");
    notifyLayoutChange();
  } else if (element.requestFullscreen) {
    try {
      await element.requestFullscreen();
    } catch {
      element.classList.add("fullscreen-fallback");
      notifyLayoutChange();
    }
  } else {
    element.classList.add("fullscreen-fallback");
    notifyLayoutChange();
  }
}
